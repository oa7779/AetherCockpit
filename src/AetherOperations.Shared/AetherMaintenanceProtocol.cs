using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AetherOperations.Shared;

internal sealed record AetherMaintenanceArguments(string Reason);

internal sealed record AetherMaintenanceRequest(
    int ProtocolVersion,
    Guid RequestId,
    Guid CorrelationId,
    string ActionId,
    int ActionVersion,
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt,
    Guid Nonce,
    string ExpectedManifestVersion,
    bool LocalApprovalPersisted,
    AetherMaintenanceArguments Arguments);

internal enum AetherMaintenanceResultClassification
{
    Rejected,
    Cancelled,
    Scheduled,
    Failed
}

internal enum AetherMaintenanceVerificationClassification
{
    NotRun,
    Verified,
    Failed
}

internal enum AetherMaintenanceRollbackClassification
{
    NotApplicable,
    NotRun,
    Completed,
    Failed
}

internal sealed record AetherMaintenanceResponse(
    int ProtocolVersion,
    Guid RequestId,
    Guid CorrelationId,
    string ActionId,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    AetherMaintenanceResultClassification ResultClassification,
    AetherMaintenanceVerificationClassification VerificationClassification,
    AetherMaintenanceRollbackClassification RollbackClassification,
    string? ErrorCode,
    string RestartState);

internal static class AetherMaintenanceProtocol
{
    internal const int CurrentVersion = 1;
    internal const int RestartActionVersion = 1;
    internal const int MaximumMessageBytes = 4096;
    internal const int MaximumReasonLength = 512;
    internal const int MaximumReplayEntries = 1024;
    internal static readonly TimeSpan MaximumRequestLifetime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan ReplayRetention = TimeSpan.FromHours(24);

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static byte[] SerializeRequest(AetherMaintenanceRequest request)
    {
        ValidateRequest(request, DateTimeOffset.UtcNow);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
        if (bytes.Length is 0 or > MaximumMessageBytes)
            throw new InvalidDataException("Wartungsanfrage überschreitet das Protokolllimit.");
        return bytes;
    }

    internal static AetherMaintenanceRequest DeserializeRequest(ReadOnlySpan<byte> bytes,
        DateTimeOffset now)
    {
        if (bytes.Length is 0 or > MaximumMessageBytes)
            throw new InvalidDataException("Wartungsanfrage überschreitet das Protokolllimit.");
        var request = JsonSerializer.Deserialize<AetherMaintenanceRequest>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Wartungsanfrage ist leer.");
        ValidateRequest(request, now);
        return request;
    }

    internal static void ValidateRequest(AetherMaintenanceRequest request, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        var arguments = request.Arguments;
        if (request.ProtocolVersion != CurrentVersion ||
            request.RequestId == Guid.Empty || request.CorrelationId == Guid.Empty ||
            request.Nonce == Guid.Empty || request.ActionId != "windows.restart" ||
            request.ActionVersion != RestartActionVersion ||
            request.RequestedAt.Offset != TimeSpan.Zero || request.ExpiresAt.Offset != TimeSpan.Zero ||
            request.RequestedAt > now + TimeSpan.FromSeconds(30) ||
            request.ExpiresAt <= now || request.ExpiresAt <= request.RequestedAt ||
            request.ExpiresAt - request.RequestedAt > MaximumRequestLifetime ||
            !request.LocalApprovalPersisted ||
            string.IsNullOrWhiteSpace(request.ExpectedManifestVersion) ||
            request.ExpectedManifestVersion.Length > 64 ||
            arguments is null || string.IsNullOrWhiteSpace(arguments.Reason) ||
            arguments.Reason.Length > MaximumReasonLength ||
            arguments.Reason.Any(char.IsControl))
            throw new InvalidDataException(
                "Wartungsanfrage verletzt Protokoll, Freigabe, Ablaufzeit oder Action-Allowlist.");
    }
}

internal sealed record AetherMaintenanceReplayEntry(
    Guid RequestId,
    Guid Nonce,
    DateTimeOffset ExpiresAt,
    DateTimeOffset ConsumedAt);

internal sealed class AetherMaintenanceReplayGuard
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    private readonly string _path;
    private readonly SemaphoreSlim _processLock = new(1, 1);

    internal AetherMaintenanceReplayGuard(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Replay storage path is required.", nameof(path));
        _path = Path.GetFullPath(path);
    }

    internal async Task<bool> TryConsumeAsync(AetherMaintenanceRequest request,
        DateTimeOffset now, CancellationToken token)
    {
        AetherMaintenanceProtocol.ValidateRequest(request, now);
        await _processLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(_path)
                ?? throw new InvalidDataException("Replay storage requires a parent directory.");
            EnsureDirectoryPath(directory);
            var lockPath = _path + ".lock";
            if (File.Exists(lockPath)) RejectReparsePoint(lockPath);
            await using var fileLock = new FileStream(lockPath, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough);
            RejectReparsePoint(lockPath);

            var entries = await ReadEntriesAsync(token).ConfigureAwait(false);
            var active = entries.Where(item => item.ConsumedAt >= now - AetherMaintenanceProtocol.ReplayRetention)
                .ToList();
            if (active.Any(item => item.RequestId == request.RequestId || item.Nonce == request.Nonce))
                return false;
            active.Add(new(request.RequestId, request.Nonce, request.ExpiresAt, now));
            if (active.Count > AetherMaintenanceProtocol.MaximumReplayEntries)
                active.RemoveRange(0, active.Count - AetherMaintenanceProtocol.MaximumReplayEntries);
            await WriteEntriesAsync(active, token).ConfigureAwait(false);
            return true;
        }
        finally { _processLock.Release(); }
    }

    private async Task<List<AetherMaintenanceReplayEntry>> ReadEntriesAsync(CancellationToken token)
    {
        if (!File.Exists(_path)) return [];
        RejectReparsePoint(_path);
        var info = new FileInfo(_path);
        if (info.Length > 131_072)
            throw new InvalidDataException("Maintenance replay ledger exceeds its storage limit.");
        await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var entries = await JsonSerializer.DeserializeAsync<AetherMaintenanceReplayEntry[]>(
            stream, JsonOptions, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Maintenance replay ledger is empty or invalid.");
        if (entries.Length > AetherMaintenanceProtocol.MaximumReplayEntries ||
            entries.Any(item => item.RequestId == Guid.Empty || item.Nonce == Guid.Empty ||
                item.ExpiresAt == default || item.ConsumedAt == default) ||
            entries.Select(item => item.RequestId).Distinct().Count() != entries.Length ||
            entries.Select(item => item.Nonce).Distinct().Count() != entries.Length)
            throw new InvalidDataException("Maintenance replay ledger violates its bounded schema.");
        return entries.ToList();
    }

    private async Task WriteEntriesAsync(List<AetherMaintenanceReplayEntry> entries,
        CancellationToken token)
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, entries, JsonOptions, token)
                    .ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(true);
            }
            File.Move(temporary, _path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void RejectReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Maintenance replay paths cannot be reparse points.");
    }

    private static void EnsureDirectoryPath(string directory)
    {
        var fullPath = Path.GetFullPath(directory);
        var root = Path.GetPathRoot(fullPath)
            ?? throw new InvalidDataException("Maintenance replay directory has no filesystem root.");
        var current = root;
        var relative = Path.GetRelativePath(root, fullPath);
        foreach (var segment in relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current))
                Directory.CreateDirectory(current);
            RejectReparsePoint(current);
        }
    }
}
