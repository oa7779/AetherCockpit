using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.Json;
using AetherOperations.Shared;
using System.Windows.Forms;

internal sealed record MaintenanceManifest(
    int SchemaVersion,
    string ProductVersion,
    string Architecture,
    string ReleaseChannel,
    string TrustMode,
    DateTimeOffset GeneratedAt,
    bool SignatureRequired,
    string Publisher,
    MaintenanceComponent[] Components);

internal sealed record MaintenanceComponent(
    string ComponentId,
    string? Version,
    string Architecture,
    bool Required,
    string SourceType,
    string Source,
    long? ByteLength,
    string? Sha256,
    string? VersionField,
    bool SignatureRequired,
    string? Publisher,
    string InstallRoot,
    string PrivilegeLevel,
    string[] Dependencies,
    string UpgradePolicy,
    string RollbackPolicy,
    string CleanupPolicy,
    bool LargeFile);

internal static class Program
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 2 || args[0] != "--pipe" ||
                !Guid.TryParseExact(args[1], "N", out var pipeId) || pipeId == Guid.Empty)
                throw new InvalidDataException("Ungültiger Wartungskanal.");
            return RunAsync("AetherMaintenance-" + pipeId.ToString("N")).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException or
            InvalidDataException or IOException or UnauthorizedAccessException or
            InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception or
            CryptographicException)
        {
            MessageBox.Show("Wartungsaktion wurde nicht ausgeführt.\n\n" + SafeErrorCode(ex),
                "AETHER / Wartungsfehler", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static async Task<int> RunAsync(string pipeName)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        var payload = await ReadFrameAsync(pipe, timeout.Token).ConfigureAwait(false);
        var request = AetherMaintenanceProtocol.DeserializeRequest(payload, DateTimeOffset.UtcNow);
        var started = DateTimeOffset.UtcNow;
        AetherMaintenanceResponse response;
        try
        {
            await VerifyHostIdentityAsync(request, timeout.Token).ConfigureAwait(false);
            var replayDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "AetherCockpit", "Maintenance");
            SecureReplayDirectory(replayDirectory);
            var replayPath = Path.Combine(replayDirectory, "consumed-requests.json");
            var replay = new AetherMaintenanceReplayGuard(replayPath);
            if (!await replay.TryConsumeAsync(request, DateTimeOffset.UtcNow, timeout.Token)
                    .ConfigureAwait(false))
                throw new InvalidDataException("MaintenanceRequestReplay");

            var prompt = $"AETHER fordert einen Windows-Neustart an.\n\n" +
                $"Grund: {request.Arguments.Reason}\n\n" +
                "Die lokale Freigabe wurde bereits protokolliert. Windows-UAC hat diesen Prozess " +
                "separat erhöht. Nach Bestätigung wird der Neustart mit 60 Sekunden Vorlauf geplant. " +
                "Jetzt fortfahren?";
            var accepted = MessageBox.Show(prompt, "AETHER / Wartung bestätigen",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) ==
                DialogResult.Yes;
            response = accepted
                ? await ScheduleRestartAsync(request, started, timeout.Token).ConfigureAwait(false)
                : CreateResponse(request, started, AetherMaintenanceResultClassification.Cancelled,
                    AetherMaintenanceVerificationClassification.NotRun, "UserDeclined",
                    "NotScheduled");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException or
            InvalidDataException or IOException or UnauthorizedAccessException or
            InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception or
            CryptographicException)
        {
            response = CreateResponse(request, started, AetherMaintenanceResultClassification.Failed,
                AetherMaintenanceVerificationClassification.Failed, SafeErrorCode(ex),
                "NotScheduled");
        }
        await WriteFrameAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(response,
            AetherMaintenanceProtocol.JsonOptions), timeout.Token).ConfigureAwait(false);
        return response.ResultClassification == AetherMaintenanceResultClassification.Scheduled ? 0 :
            response.ResultClassification == AetherMaintenanceResultClassification.Cancelled ? 2 : 1;
    }

    private static async Task<MaintenanceManifest> VerifyHostIdentityAsync(
        AetherMaintenanceRequest request, CancellationToken token)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var hostPath = Path.GetFullPath(Environment.ProcessPath ??
            throw new InvalidDataException("MaintenanceHostPathUnavailable"));
        var expectedHostPath = Path.GetFullPath(Path.Combine(root, "AetherMaintenanceHost.exe"));
        if (!hostPath.Equals(expectedHostPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MaintenanceHostPathMismatch");
        RejectReparsePath(hostPath);

        var manifestPath = Path.GetFullPath(Path.Combine(root, "Aether", "component-manifest.json"));
        if (!manifestPath.StartsWith(root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ComponentManifestPathMismatch");
        RejectReparsePath(manifestPath);
        var manifestInfo = new FileInfo(manifestPath);
        if (!manifestInfo.Exists || manifestInfo.Length > AetherIntegrityManifestLimit)
            throw new InvalidDataException("ComponentManifestMissingOrTooLarge");
        var manifestBytes = await File.ReadAllBytesAsync(manifestPath, token).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize<MaintenanceManifest>(manifestBytes,
                ManifestJsonOptions) ??
            throw new InvalidDataException("ComponentManifestInvalid");
        ValidateManifestShape(manifest, request);
        if (manifest.SignatureRequired ||
            manifest.TrustMode != "HASH_PINNED_DEVELOPMENT_TRUST" ||
            manifest.ReleaseChannel != "local-development")
            throw new InvalidDataException("RELEASE_SIGNATURE_REQUIRED");
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["aether-maintenance-host"] = hostPath,
            ["aether-maintenance-host-entry"] = Assembly.GetExecutingAssembly().Location,
            ["aether-maintenance-host-deps"] = Path.Combine(root, "AetherMaintenanceHost.deps.json"),
            ["aether-maintenance-host-runtime"] = Path.Combine(root, "AetherMaintenanceHost.runtimeconfig.json"),
            ["aether-maintenance-shared-protocol"] = typeof(AetherMaintenanceProtocol).Assembly.Location
        };
        foreach (var (componentId, path) in files)
        {
            var component = manifest.Components.SingleOrDefault(item => item.ComponentId == componentId)
                ?? throw new InvalidDataException("MaintenanceHostComponentNotBound");
            if (component.SourceType != "AppRelative" ||
                !component.Source.Equals(Path.GetFileName(path), StringComparison.Ordinal) ||
                !Path.GetFullPath(Path.Combine(root, component.Source)).Equals(
                    Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
                component.InstallRoot != "Application" || component.PrivilegeLevel != "Machine" ||
                !component.Required || component.LargeFile || component.ByteLength is null ||
                string.IsNullOrWhiteSpace(component.Sha256) || component.SignatureRequired)
                throw new InvalidDataException("MaintenanceHostManifestEntryInvalid");
            if (component.Publisher != "AETHER local development trust pin" ||
                component.VersionField is not null and not "FileVersion" ||
                component.VersionField == "FileVersion" && string.IsNullOrWhiteSpace(component.Version))
                throw new InvalidDataException("MaintenanceHostManifestIdentityInvalid");
            RejectReparsePath(path);
            var file = new FileInfo(path);
            if (!file.Exists || file.Length != component.ByteLength.Value)
                throw new InvalidDataException("MaintenanceHostSizeMismatch");
            if (component.VersionField is not null &&
                !string.Equals(component.Version,
                    FileVersionInfo.GetVersionInfo(path).FileVersion, StringComparison.Ordinal))
                throw new InvalidDataException("MaintenanceHostVersionMismatch");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token)
                .ConfigureAwait(false)).ToLowerInvariant();
            if (!hash.Equals(component.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MaintenanceHostHashMismatch");
        }
        return manifest;
    }

    private static void ValidateManifestShape(MaintenanceManifest manifest,
        AetherMaintenanceRequest request)
    {
        if (manifest.SchemaVersion != 1 || string.IsNullOrWhiteSpace(manifest.ProductVersion) ||
            manifest.ProductVersion != request.ExpectedManifestVersion ||
            manifest.Architecture != "x64" || manifest.GeneratedAt == default ||
            manifest.Publisher != "AETHER local development trust pin" ||
            manifest.Components is null || manifest.Components.Length is 0 or > 128 ||
            manifest.Components.Any(component => component is null ||
                string.IsNullOrWhiteSpace(component.ComponentId) ||
                string.IsNullOrWhiteSpace(component.Architecture) ||
                string.IsNullOrWhiteSpace(component.SourceType) ||
                component.Source is null || component.Source.Length > 1024 ||
                component.Dependencies is null || component.Dependencies.Length > 128 ||
                string.IsNullOrWhiteSpace(component.InstallRoot) ||
                string.IsNullOrWhiteSpace(component.PrivilegeLevel) ||
                string.IsNullOrWhiteSpace(component.UpgradePolicy) ||
                string.IsNullOrWhiteSpace(component.RollbackPolicy) ||
                string.IsNullOrWhiteSpace(component.CleanupPolicy)) ||
            manifest.Components.Select(item => item.ComponentId)
                .Distinct(StringComparer.Ordinal).Count() != manifest.Components.Length)
            throw new InvalidDataException("ComponentManifestSchemaInvalid");
        var ids = manifest.Components.Select(item => item.ComponentId)
            .ToHashSet(StringComparer.Ordinal);
        if (manifest.Components.Any(item => item.Dependencies.Any(id => !ids.Contains(id))))
            throw new InvalidDataException("ComponentManifestDependencyInvalid");
    }

    private static async Task<AetherMaintenanceResponse> ScheduleRestartAsync(
        AetherMaintenanceRequest request, DateTimeOffset started, CancellationToken token)
    {
        var shutdown = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "shutdown.exe");
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = shutdown,
            Arguments = "/r /t 60 /d p:4:1 /c \"AETHER System Control: approved restart\"",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("WindowsRestartLaunchFailed");
        await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(10), token)
            .ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("WindowsRestartNotScheduled");
        return CreateResponse(request, started, AetherMaintenanceResultClassification.Scheduled,
            AetherMaintenanceVerificationClassification.Verified, null, "ScheduledWith60SecondDelay");
    }

    private static AetherMaintenanceResponse CreateResponse(AetherMaintenanceRequest request,
        DateTimeOffset started, AetherMaintenanceResultClassification result,
        AetherMaintenanceVerificationClassification verification, string? errorCode,
        string restartState) =>
        new(AetherMaintenanceProtocol.CurrentVersion, request.RequestId, request.CorrelationId,
            request.ActionId, started, DateTimeOffset.UtcNow, result, verification,
            AetherMaintenanceRollbackClassification.NotApplicable, errorCode, restartState);

    private static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        await ReadExactlyAsync(stream, header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > AetherMaintenanceProtocol.MaximumMessageBytes)
            throw new InvalidDataException("MaintenanceFrameSizeInvalid");
        var payload = new byte[length];
        await ReadExactlyAsync(stream, payload, token).ConfigureAwait(false);
        return payload;
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] payload,
        CancellationToken token)
    {
        if (payload.Length is <= 0 or > AetherMaintenanceProtocol.MaximumMessageBytes)
            throw new InvalidDataException("MaintenanceFrameSizeInvalid");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer,
        CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("MaintenancePipeClosed");
            offset += read;
        }
    }

    private static void RejectReparsePath(string path)
    {
        var full = Path.GetFullPath(path);
        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("MaintenancePathReparsePoint");
        var cursor = Path.GetDirectoryName(full);
        var root = Path.GetPathRoot(full);
        while (!string.IsNullOrEmpty(cursor) && !string.Equals(cursor, root,
            StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(cursor) &&
                (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("MaintenanceParentReparsePoint");
            cursor = Path.GetDirectoryName(cursor);
        }
    }

    private static void SecureReplayDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        RejectReparsePath(directory);
        var access = new DirectorySecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        access.SetOwner(administrators);
        access.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
            inheritance, PropagationFlags.None, AccessControlType.Allow));
        access.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl,
            inheritance, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(access);
    }

    private static string SafeErrorCode(Exception exception) => exception switch
    {
        InvalidDataException data => data.Message,
        FileNotFoundException => "RequiredMaintenanceFileMissing",
        UnauthorizedAccessException => "MaintenanceAccessDenied",
        TimeoutException => "MaintenanceTimeout",
        System.ComponentModel.Win32Exception => "MaintenanceWindowsApiFailure",
        IOException => "MaintenanceIoFailure",
        CryptographicException => "MaintenanceCryptographicFailure",
        JsonException => "MaintenanceProtocolInvalid",
        _ => "MaintenanceActionFailed"
    };

    private const int AetherIntegrityManifestLimit = 262_144;
}
