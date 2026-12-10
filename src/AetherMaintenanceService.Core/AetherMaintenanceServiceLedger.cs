using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using AetherOperations.Shared;

namespace AetherMaintenanceService.Core;

internal sealed record AetherMaintenanceServiceReplayEntry(
    Guid RequestId,
    Guid Nonce,
    DateTimeOffset ConsumedAtUtc);

internal sealed record AetherMaintenanceServiceAuditEntry(
    long Sequence,
    Guid RequestId,
    Guid CorrelationId,
    string ActionId,
    AetherMaintenanceWorkflowState State,
    DateTimeOffset TimestampUtc,
    string Result,
    string RuntimeState,
    int? RuntimeProcessId,
    string? ErrorCode,
    string PreviousHash,
    string Hash);

internal sealed record AetherMaintenanceServiceLedgerState(
    int SchemaVersion,
    string AnchorHash,
    string LastAuditHash,
    long LastAuditSequence,
    AetherMaintenanceServiceReplayEntry[] ReplayEntries,
    AetherMaintenanceServiceAuditEntry[] AuditEntries);

internal sealed record AetherMaintenanceIpcDiagnostic(
    DateTimeOffset TimestampUtc,
    string Phase,
    Guid? RequestId,
    Guid? CorrelationId,
    string? ActionId,
    int? ExpectedBytes,
    int? ProcessedBytes,
    string? ExceptionType,
    string? ErrorCode,
    string? CallerOperation = null,
    int? NativeErrorCode = null,
    int? PipeClientProcessId = null,
    bool? CallerProcessResolved = null);

internal sealed class AetherMaintenanceServiceLedger
{
    internal const int MaximumReplayEntries = 4096;
    internal const int MaximumAuditEntries = 2048;
    internal const int MaximumLedgerBytes = 4 * 1024 * 1024;
    internal static readonly TimeSpan ReplayRetention = TimeSpan.FromHours(24);
    internal static readonly TimeSpan AuditRetention = TimeSpan.FromDays(30);
    private const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    private readonly string _path;
    private readonly bool _secureDirectory;
    private readonly SemaphoreSlim _processLock = new(1, 1);
    private readonly object _diagnosticLock = new();

    internal AetherMaintenanceServiceLedger(string path, bool secureDirectory = true)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A service ledger path is required.", nameof(path));
        _path = Path.GetFullPath(path);
        _secureDirectory = secureDirectory;
    }

    internal async Task<bool> TryBeginAsync(AetherMaintenanceServiceRequest request,
        DateTimeOffset now, CancellationToken token)
    {
        AetherMaintenanceServiceProtocol.ValidateRequest(request, now);
        await _processLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var fileLock = await AcquireLockAsync(token).ConfigureAwait(false);
            var state = await ReadStateAsync(token).ConfigureAwait(false);
            var replay = state.ReplayEntries
                .Where(entry => entry.ConsumedAtUtc >= now - ReplayRetention)
                .ToList();
            if (replay.Any(entry => entry.RequestId == request.RequestId ||
                                    entry.Nonce == request.Nonce))
                return false;
            if (replay.Count >= MaximumReplayEntries)
                throw new InvalidDataException("MAINTENANCE_REPLAY_LEDGER_FULL");
            replay.Add(new(request.RequestId, request.Nonce, now));

            var next = AppendAudit(state, request, AetherMaintenanceWorkflowState.Detected,
                now, "DurablyConsumed", "NotStarted", null, null);
            next = next with { ReplayEntries = replay.ToArray() };
            await WriteStateAsync(next, token).ConfigureAwait(false);
            return true;
        }
        finally { _processLock.Release(); }
    }

    internal async Task<string> AppendAsync(AetherMaintenanceServiceRequest request,
        AetherMaintenanceWorkflowState workflowState, DateTimeOffset now, string result,
        string runtimeState, int? runtimeProcessId, string? errorCode, CancellationToken token)
    {
        await _processLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var fileLock = await AcquireLockAsync(token).ConfigureAwait(false);
            var state = await ReadStateAsync(token).ConfigureAwait(false);
            var next = AppendAudit(state, request, workflowState, now, result, runtimeState,
                runtimeProcessId, errorCode);
            await WriteStateAsync(next, token).ConfigureAwait(false);
            return next.LastAuditHash;
        }
        finally { _processLock.Release(); }
    }

    internal async Task<AetherMaintenanceServiceLedgerState> ReadForTestAsync(
        CancellationToken token)
    {
        await _processLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var fileLock = await AcquireLockAsync(token).ConfigureAwait(false);
            return await ReadStateAsync(token).ConfigureAwait(false);
        }
        finally { _processLock.Release(); }
    }

    internal bool TryWriteDiagnostic(AetherMaintenanceIpcDiagnostic diagnostic,
        out string? failureCode)
    {
        lock (_diagnosticLock)
        {
            string? temporary = null;
            string? error = null;
            try
            {
                var directory = Path.GetDirectoryName(_path)
                    ?? throw new InvalidDataException("Maintenance diagnostics require a parent directory.");
                if (_secureDirectory) ValidateDiagnosticAncestors(directory);
                EnsureDirectory(directory);
                var path = Path.Combine(directory, "maintenance-ipc-diagnostics.json");
                RejectReparsePoint(path, allowMissing: true);
                if (_secureDirectory && File.Exists(path)) ValidateDiagnosticFile(path);
                AetherMaintenanceIpcDiagnostic[] previous = [];
                if (File.Exists(path))
                {
                    if (new FileInfo(path).Length is <= 0 or > 65536)
                        throw new InvalidDataException("Maintenance diagnostics exceed the storage limit.");
                    previous = JsonSerializer.Deserialize<AetherMaintenanceIpcDiagnostic[]>(
                        File.ReadAllBytes(path), JsonOptions)
                        ?? throw new InvalidDataException("Maintenance diagnostics are invalid.");
                    if (previous.Length > 64)
                        throw new InvalidDataException("Maintenance diagnostics exceed the entry limit.");
                }
                var bytes = JsonSerializer.SerializeToUtf8Bytes(
                    previous.Append(diagnostic).TakeLast(64).ToArray(), JsonOptions);
                if (bytes.Length > 65536)
                    throw new InvalidDataException("Maintenance diagnostics exceed the storage limit.");
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                           FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
                temporary = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                InvalidDataException or System.Security.SecurityException or
                System.ComponentModel.Win32Exception or JsonException or ArgumentException or
                InvalidOperationException)
            {
                error = "MAINTENANCE_DIAGNOSTIC_" + ex.GetType().Name.ToUpperInvariant();
            }
            if (temporary is not null && File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    error = (error ?? "MAINTENANCE_DIAGNOSTIC_CLEANUP") + "_CLEANUP_FAILED";
                }
            }
            failureCode = error;
            return error is null;
        }
    }

    private static void ValidateDiagnosticAncestors(string directory)
    {
        var parent = Path.GetDirectoryName(directory)
            ?? throw new InvalidDataException("Maintenance diagnostics require a protected parent.");
        if (!Directory.Exists(parent))
            throw new InvalidDataException("MAINTENANCE_DIAGNOSTIC_PARENT_NOT_PROVISIONED");

        var serviceSid = new NTAccount("NT SERVICE", AetherMaintenanceServiceIdentity.ServiceName)
            .Translate(typeof(SecurityIdentifier)) as SecurityIdentifier
            ?? throw new UnauthorizedAccessException("Maintenance service SID could not be resolved.");
        var trusted = new HashSet<SecurityIdentifier>
        {
            serviceSid,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        const FileSystemRights writeRights = FileSystemRights.WriteData |
            FileSystemRights.AppendData | FileSystemRights.WriteAttributes |
            FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership;
        foreach (var path in Directory.Exists(directory) ? new[] { parent, directory } : new[] { parent })
        {
            RejectReparsePoint(path);
            var security = new DirectoryInfo(path).GetAccessControl();
            if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
                !trusted.Contains(owner))
                throw new UnauthorizedAccessException("MAINTENANCE_DIAGNOSTIC_OWNER_UNTRUSTED");
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType == AccessControlType.Allow &&
                    (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                    (path == directory || (rule.FileSystemRights & writeRights) != 0) &&
                    rule.IdentityReference is SecurityIdentifier sid && !trusted.Contains(sid))
                    throw new UnauthorizedAccessException("MAINTENANCE_DIAGNOSTIC_ACL_UNTRUSTED");
            }
        }
    }

    private static void ValidateDiagnosticFile(string path)
    {
        var serviceSid = new NTAccount("NT SERVICE", AetherMaintenanceServiceIdentity.ServiceName)
            .Translate(typeof(SecurityIdentifier)) as SecurityIdentifier
            ?? throw new UnauthorizedAccessException("Maintenance service SID could not be resolved.");
        var trusted = new HashSet<SecurityIdentifier>
        {
            serviceSid,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        var security = new FileInfo(path).GetAccessControl();
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !trusted.Contains(owner))
            throw new UnauthorizedAccessException("MAINTENANCE_DIAGNOSTIC_OWNER_UNTRUSTED");
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                rule.IdentityReference is SecurityIdentifier sid && !trusted.Contains(sid))
                throw new UnauthorizedAccessException("MAINTENANCE_DIAGNOSTIC_ACL_UNTRUSTED");
        }
    }

    private AetherMaintenanceServiceLedgerState AppendAudit(
        AetherMaintenanceServiceLedgerState state, AetherMaintenanceServiceRequest request,
        AetherMaintenanceWorkflowState workflowState, DateTimeOffset now, string result,
        string runtimeState, int? runtimeProcessId, string? errorCode)
    {
        if (now.Offset != TimeSpan.Zero || string.IsNullOrWhiteSpace(result) ||
            result.Length > 64 || string.IsNullOrWhiteSpace(runtimeState) ||
            runtimeState.Length > 64 || errorCode is { Length: > 128 })
            throw new InvalidDataException("Maintenance audit entry violates its bounded schema.");

        var entries = state.AuditEntries
            .Where(entry => entry.TimestampUtc >= now - AuditRetention)
            .ToList();
        var anchor = state.AnchorHash;
        if (entries.Count < state.AuditEntries.Length)
            anchor = entries.Count == 0
                ? state.LastAuditHash
                : state.AuditEntries[state.AuditEntries.Length - entries.Count - 1].Hash;
        var previousHash = entries.Count > 0 ? entries[^1].Hash : anchor;
        var unsigned = new AetherMaintenanceServiceAuditEntry(
            state.LastAuditSequence + 1,
            request.RequestId, request.CorrelationId, request.ActionId, workflowState, now,
            result, runtimeState, runtimeProcessId, errorCode, previousHash, string.Empty);
        var entry = unsigned with { Hash = Hash(unsigned) };
        entries.Add(entry);
        if (entries.Count > MaximumAuditEntries)
        {
            var removeCount = entries.Count - MaximumAuditEntries;
            anchor = entries[removeCount - 1].Hash;
            entries.RemoveRange(0, removeCount);
        }
        return state with
        {
            AnchorHash = anchor,
            LastAuditHash = entry.Hash,
            LastAuditSequence = entry.Sequence,
            AuditEntries = entries.ToArray()
        };
    }

    private async Task<FileStream> AcquireLockAsync(CancellationToken token)
    {
        var directory = Path.GetDirectoryName(_path)
            ?? throw new InvalidDataException("Maintenance ledger requires a parent directory.");
        EnsureDirectory(directory);
        var lockPath = _path + ".lock";
        RejectReparsePoint(lockPath, allowMissing: true);
        try
        {
            return await Task.Run(() => new FileStream(lockPath, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough), token)
                .ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new IOException("Maintenance ledger is already locked or unavailable.", ex);
        }
    }

    private async Task<AetherMaintenanceServiceLedgerState> ReadStateAsync(
        CancellationToken token)
    {
        if (!File.Exists(_path))
            return new(1, GenesisHash, GenesisHash, 0, [], []);
        RejectReparsePoint(_path);
        var file = new FileInfo(_path);
        if (file.Length is <= 0 or > MaximumLedgerBytes)
            throw new InvalidDataException("Maintenance ledger is empty or oversized.");
        await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var state = await JsonSerializer.DeserializeAsync<AetherMaintenanceServiceLedgerState>(
            stream, JsonOptions, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Maintenance ledger schema is invalid.");
        ValidateState(state);
        return state;
    }

    private async Task WriteStateAsync(AetherMaintenanceServiceLedgerState state,
        CancellationToken token)
    {
        var directory = Path.GetDirectoryName(_path)!;
        var temporary = Path.Combine(directory, Path.GetFileName(_path) + "." +
            Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
            if (bytes.Length is <= 0 or > MaximumLedgerBytes)
                throw new InvalidDataException("Maintenance ledger exceeds its storage limit.");
            await using (var stream = new FileStream(temporary, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(_path)) RejectReparsePoint(_path);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private void EnsureDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        var fullPath = Path.GetFullPath(directory);
        var root = Path.GetPathRoot(fullPath)
            ?? throw new InvalidDataException("Maintenance ledger directory has no root.");
        var current = root;
        foreach (var segment in Path.GetRelativePath(root, fullPath).Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            RejectReparsePoint(current);
        }
        if (!_secureDirectory) return;

        var serviceSid = new NTAccount("NT SERVICE", AetherMaintenanceServiceIdentity.ServiceName)
            .Translate(typeof(SecurityIdentifier)) as SecurityIdentifier
            ?? throw new UnauthorizedAccessException("Maintenance service SID could not be resolved.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(serviceSid);
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[]
                 {
                     serviceSid,
                     system,
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
                 })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(fullPath).SetAccessControl(security);
    }

    private static void ValidateState(AetherMaintenanceServiceLedgerState state)
    {
        if (state.SchemaVersion != 1 || state.LastAuditSequence < 0 ||
            !IsSha256(state.AnchorHash) ||
            !IsSha256(state.LastAuditHash) || state.ReplayEntries is null ||
            state.AuditEntries is null ||
            state.ReplayEntries.Length > MaximumReplayEntries ||
            state.AuditEntries.Length > MaximumAuditEntries ||
            state.ReplayEntries.Any(item => item.RequestId == Guid.Empty ||
                item.Nonce == Guid.Empty || item.ConsumedAtUtc.Offset != TimeSpan.Zero) ||
            state.ReplayEntries.Select(item => item.RequestId).Distinct().Count() !=
                state.ReplayEntries.Length ||
            state.ReplayEntries.Select(item => item.Nonce).Distinct().Count() !=
                state.ReplayEntries.Length)
            throw new InvalidDataException("Maintenance ledger violates its bounded schema.");

        var previous = state.AnchorHash;
        long sequence = 0;
        foreach (var entry in state.AuditEntries)
        {
            if (entry.Sequence <= sequence || entry.RequestId == Guid.Empty ||
                entry.CorrelationId == Guid.Empty || entry.TimestampUtc.Offset != TimeSpan.Zero ||
                entry.Sequence > state.LastAuditSequence ||
                string.IsNullOrWhiteSpace(entry.ActionId) || entry.ActionId.Length > 64 ||
                string.IsNullOrWhiteSpace(entry.Result) || entry.Result.Length > 64 ||
                string.IsNullOrWhiteSpace(entry.RuntimeState) || entry.RuntimeState.Length > 64 ||
                entry.ErrorCode is { Length: > 128 } ||
                !Enum.IsDefined(entry.State) || !IsSha256(entry.Hash) ||
                !entry.PreviousHash.Equals(previous, StringComparison.Ordinal) ||
                !Hash(entry with { Hash = string.Empty })
                    .Equals(entry.Hash, StringComparison.Ordinal))
                throw new InvalidDataException("Maintenance audit chain is invalid.");
            previous = entry.Hash;
            sequence = entry.Sequence;
        }
        if (state.AuditEntries.Length == 0 &&
            !state.LastAuditHash.Equals(state.AnchorHash, StringComparison.Ordinal))
            throw new InvalidDataException("Maintenance ledger without audit entries has an invalid anchor.");
        if (state.AuditEntries.Length > 0 &&
            state.AuditEntries[^1].Sequence != state.LastAuditSequence)
            throw new InvalidDataException("Maintenance ledger sequence does not match its audit head.");
        if (!state.LastAuditHash.Equals(previous, StringComparison.Ordinal))
            throw new InvalidDataException("Maintenance ledger head does not match the audit chain.");
    }

    private static string Hash(AetherMaintenanceServiceAuditEntry entry)
    {
        var canonical = entry with { Hash = string.Empty };
        return Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(canonical, JsonOptions))).ToLowerInvariant();
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static void RejectReparsePoint(string path, bool allowMissing = false)
    {
        if (allowMissing && !File.Exists(path)) return;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Maintenance ledger paths cannot be reparse points.");
    }
}
