using System.Diagnostics;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;
using System.Text.Json.Serialization;
using AetherOperations.Shared;

namespace AetherMaintenanceService.Core;

internal sealed record AetherMaintenanceCaller(
    int ProcessId,
    string UserSid,
    string ProductVersion,
    string ComponentManifestSha256);

internal sealed record AetherMaintenanceComponent(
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
    string[]? Dependencies = null,
    string? UpgradePolicy = null,
    string? RollbackPolicy = null,
    string? CleanupPolicy = null,
    bool LargeFile = false,
    string? ProductId = null,
    string? ServiceName = null,
    int? ProtocolVersion = null);

internal sealed record AetherMaintenanceComponentManifest(
    int SchemaVersion,
    string ProductVersion,
    string Architecture,
    string ReleaseChannel,
    string TrustMode,
    DateTimeOffset GeneratedAt,
    bool SignatureRequired,
    string Publisher,
    AetherMaintenanceComponent[] Components);

internal sealed record AetherMaintenanceProgramFile(
    string Path,
    long Length,
    string Sha256,
    bool Required,
    string? ComponentId = null);

internal sealed record AetherMaintenanceProgramManifest(
    int SchemaVersion,
    string ProductId,
    string ProductVersion,
    string FileVersion,
    string Architecture,
    string ComponentManifestSha256,
    AetherMaintenanceProgramFile[] Files,
    DateTimeOffset GeneratedAtUtc);

internal static class AetherMaintenanceCallerVerifier
{
    private const int MaximumManifestBytes = 262_144;
    private const int MaximumProgramManifestBytes = 8 * 1024 * 1024;
    private const int MaximumProgramFiles = 15_000;
    private const string ProductId = "7B0C30A1-7DB4-45B7-A872-F94664465F40";
    private const string ProductName = "AETHER System Control";
    private const string CompanyName = "Olaf Weins";
    private const string TrustPublisher = "AETHER local development trust pin";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    internal static async Task<AetherMaintenanceCaller> VerifyAsync(
        NamedPipeServerStream pipe, AetherMaintenanceServiceRequest request,
        CancellationToken token) =>
        await VerifyAsync(pipe, request, token, null, null).ConfigureAwait(false);

    internal static async Task<AetherMaintenanceCaller> VerifyAsync(
        NamedPipeServerStream pipe, AetherMaintenanceServiceRequest request,
        CancellationToken token, Action<string>? phase, Action<int>? pipeClientPid) =>
        await VerifyCoreAsync(pipe, request, token, phase, pipeClientPid, false).ConfigureAwait(false);

    internal static async Task<AetherMaintenanceCaller> VerifyFixtureAsync(
        NamedPipeServerStream pipe, AetherMaintenanceServiceRequest request,
        CancellationToken token, Action<string>? phase, Action<int>? pipeClientPid)
    {
        if (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name != "SystemCockpit.Tests")
            throw new UnauthorizedAccessException("MAINTENANCE_FIXTURE_NOT_AVAILABLE");
        return await VerifyCoreAsync(pipe, request, token, phase, pipeClientPid, true).ConfigureAwait(false);
    }

    private static async Task<AetherMaintenanceCaller> VerifyCoreAsync(
        NamedPipeServerStream pipe, AetherMaintenanceServiceRequest request,
        CancellationToken token, Action<string>? phase, Action<int>? pipeClientPid, bool fixture)
    {
        phase?.Invoke("CallerOperation.GetNamedPipeClientProcessId");
        if (!OperatingSystem.IsWindows())
            throw new UnauthorizedAccessException("MAINTENANCE_CALLER_PID_UNAVAILABLE");
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var nativePid))
            throw new UnauthorizedAccessException("MAINTENANCE_CALLER_PID_UNAVAILABLE",
                new Win32Exception(Marshal.GetLastWin32Error()));
        if (nativePid is 0 or > int.MaxValue)
            throw new UnauthorizedAccessException("MAINTENANCE_CALLER_PID_UNAVAILABLE");
        pipeClientPid?.Invoke((int)nativePid);

        string? userSid = null;
        var authenticated = false;
        phase?.Invoke("CallerOperation.PipeRunAsClient");
        pipe.RunAsClient(() =>
        {
            phase?.Invoke("CallerOperation.PipeClientWindowsIdentityGetCurrent");
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            phase?.Invoke("CallerOperation.PipeClientIdentityUserRead");
            userSid = identity.User?.Value;
            phase?.Invoke("CallerOperation.PipeClientIdentityAuthenticationRead");
            authenticated = identity.IsAuthenticated && !identity.IsAnonymous &&
                !identity.IsSystem && !string.IsNullOrWhiteSpace(userSid);
            phase?.Invoke("CallerOperation.PipeRunAsClientRevert");
        });
        if (!authenticated || userSid is null)
            throw new UnauthorizedAccessException("MAINTENANCE_CALLER_IDENTITY_INVALID");
        if (request.CallerProcessId != (int)nativePid ||
            !string.Equals(request.CallerUserSid, userSid, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("MAINTENANCE_REQUEST_CALLER_MISMATCH");

        phase?.Invoke("CallerOperation.ProcessGetById");
        using var callerProcess = Process.GetProcessById((int)nativePid);
        phase?.Invoke("CallerProcessResolved");
        DateTime callerStartTimeUtc = default;
        string? callerPath = null;
        phase?.Invoke("CallerOperation.ProcessIdentityImpersonation");
        pipe.RunAsClient(() =>
        {
            phase?.Invoke("CallerOperation.ProcessRefresh");
            callerProcess.Refresh();
            phase?.Invoke("CallerOperation.ProcessHasExited");
            if (callerProcess.HasExited)
                throw new UnauthorizedAccessException("MAINTENANCE_CALLER_EXITED");
            phase?.Invoke("CallerOperation.ProcessStartTime");
            callerStartTimeUtc = callerProcess.StartTime.ToUniversalTime();
            if (!string.Equals(GetProcessUserSid(callerProcess, phase), userSid, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("MAINTENANCE_CALLER_TOKEN_MISMATCH");
        });
        phase?.Invoke("CallerVerified");
        phase?.Invoke("CallerOperation.ProcessPathImpersonation");
        pipe.RunAsClient(() =>
        {
            phase?.Invoke("CallerOperation.ProcessMainModulePath");
            callerPath = Path.GetFullPath(callerProcess.MainModule?.FileName
                ?? throw new UnauthorizedAccessException("MAINTENANCE_CALLER_PATH_UNAVAILABLE"));
        });
        if (callerPath is null)
            throw new UnauthorizedAccessException("MAINTENANCE_CALLER_PATH_UNAVAILABLE");
        phase?.Invoke("CallerOperation.ProductPathAndReparseCheck");
        var applicationRoot = fixture ? Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) :
            GetProductRoot(Environment.ProcessPath
                ?? throw new InvalidOperationException("Maintenance service executable path unavailable."));
        RejectReparsePoint(applicationRoot);
        var expectedCallerPath = Path.GetFullPath(Path.Combine(applicationRoot, "SystemCockpit.exe"));
        if (!callerPath.Equals(expectedCallerPath, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("MAINTENANCE_CALLER_PATH_MISMATCH");
        RejectReparsePoint(callerPath);

        phase?.Invoke("CallerOperation.ComponentManifestPathCheck");
        var componentManifestPath = Path.Combine(applicationRoot, "Aether", "component-manifest.json");
        RejectContainedPath(applicationRoot, componentManifestPath);
        phase?.Invoke("CallerOperation.ComponentManifestRead");
        var componentManifestBytes = await ReadBoundedAsync(componentManifestPath,
            MaximumManifestBytes, token).ConfigureAwait(false);
        var componentManifestHash = Sha256(componentManifestBytes);
        if (!componentManifestHash.Equals(request.ExpectedManifestSha256,
                StringComparison.OrdinalIgnoreCase) ||
            !componentManifestHash.Equals(AetherMaintenanceServiceIdentity.TrustedManifestSha256,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MAINTENANCE_COMPONENT_MANIFEST_PIN_MISMATCH");

        var componentManifest = JsonSerializer.Deserialize<AetherMaintenanceComponentManifest>(
            componentManifestBytes, JsonOptions)
            ?? throw new InvalidDataException("MAINTENANCE_COMPONENT_MANIFEST_INVALID");
        ValidateComponentManifest(componentManifest, request.ExpectedProductVersion);

        phase?.Invoke("CallerOperation.ProgramManifestPathCheck");
        var programManifestPath = Path.Combine(applicationRoot, "Aether", "program-files-manifest.json");
        RejectContainedPath(applicationRoot, programManifestPath);
        phase?.Invoke("CallerOperation.ProgramManifestRead");
        var programManifestBytes = await ReadBoundedAsync(programManifestPath,
            MaximumProgramManifestBytes, token).ConfigureAwait(false);
        var programManifest = JsonSerializer.Deserialize<AetherMaintenanceProgramManifest>(
            programManifestBytes, JsonOptions)
            ?? throw new InvalidDataException("MAINTENANCE_PROGRAM_MANIFEST_INVALID");
        ValidateProgramManifest(programManifest, request.ExpectedProductVersion, componentManifestHash);
        phase?.Invoke("CallerOperation.ServiceComponentsVerify");
        await VerifyServiceComponentsAsync(applicationRoot, componentManifest, programManifest, token)
            .ConfigureAwait(false);
        phase?.Invoke("CallerOperation.CallerFilesVerify");
        await VerifyCallerFilesAsync(applicationRoot, callerProcess, pipe, programManifest, phase, token)
            .ConfigureAwait(false);
        phase?.Invoke("CallerOperation.ProcessRevalidationRefresh");
        callerProcess.Refresh();
        phase?.Invoke("CallerOperation.ProcessRevalidationHasExited");
        if (callerProcess.HasExited)
            throw new UnauthorizedAccessException("MAINTENANCE_CALLER_PROCESS_CHANGED");
        phase?.Invoke("CallerOperation.ProcessRevalidationStartTime");
        if (callerProcess.StartTime.ToUniversalTime() != callerStartTimeUtc)
            throw new UnauthorizedAccessException("MAINTENANCE_CALLER_PROCESS_CHANGED");

        phase?.Invoke("CallerOperation.ExecutableVersionRead");
        var executable = FileVersionInfo.GetVersionInfo(callerPath);
        if (executable.ProductName != (fixture ? "SystemCockpit.Tests" : ProductName) ||
            executable.CompanyName != (fixture ? "SystemCockpit.Tests" : CompanyName) ||
            executable.ProductVersion is null ||
            !(executable.ProductVersion == request.ExpectedProductVersion ||
              executable.ProductVersion.StartsWith(request.ExpectedProductVersion + "+",
                  StringComparison.Ordinal)) ||
            executable.FileVersion != programManifest.FileVersion)
            throw new InvalidDataException("MAINTENANCE_CALLER_VERSION_MISMATCH");

        phase?.Invoke("ManifestVerified");
        return new((int)nativePid, userSid, programManifest.ProductVersion, componentManifestHash);
    }

    internal static async Task VerifyServiceWorkerAsync(string executablePath,
        CancellationToken token)
    {
        var fullExecutablePath = Path.GetFullPath(executablePath);
        var root = GetProductRoot(fullExecutablePath);
        RejectContainedPath(root, fullExecutablePath);
        var manifestPath = Path.Combine(root, "Aether", "component-manifest.json");
        RejectContainedPath(root, manifestPath);
        var manifestBytes = await ReadBoundedAsync(manifestPath, MaximumManifestBytes, token)
            .ConfigureAwait(false);
        var hash = Sha256(manifestBytes);
        if (!hash.Equals(AetherMaintenanceServiceIdentity.TrustedManifestSha256,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MAINTENANCE_COMPONENT_MANIFEST_PIN_MISMATCH");
        var manifest = JsonSerializer.Deserialize<AetherMaintenanceComponentManifest>(
            manifestBytes, JsonOptions)
            ?? throw new InvalidDataException("MAINTENANCE_COMPONENT_MANIFEST_INVALID");
        ValidateComponentManifest(manifest, manifest.ProductVersion);
        var programManifestPath = Path.Combine(root, "Aether", "program-files-manifest.json");
        RejectContainedPath(root, programManifestPath);
        var programManifestBytes = await ReadBoundedAsync(programManifestPath,
            MaximumProgramManifestBytes, token).ConfigureAwait(false);
        var programManifest = JsonSerializer.Deserialize<AetherMaintenanceProgramManifest>(
            programManifestBytes, JsonOptions)
            ?? throw new InvalidDataException("MAINTENANCE_PROGRAM_MANIFEST_INVALID");
        ValidateProgramManifest(programManifest, manifest.ProductVersion, hash);
        await VerifyServiceComponentsAsync(root, manifest, programManifest, token)
            .ConfigureAwait(false);
    }

    private static void ValidateComponentManifest(AetherMaintenanceComponentManifest manifest,
        string expectedProductVersion)
    {
        if (manifest.SchemaVersion != 1 || manifest.ProductVersion != expectedProductVersion ||
            manifest.Architecture != "x64" || manifest.ReleaseChannel != "local-development" ||
            manifest.TrustMode != "HASH_PINNED_DEVELOPMENT_TRUST" || manifest.GeneratedAt == default ||
            manifest.SignatureRequired || manifest.Publisher != TrustPublisher ||
            manifest.Components is null || manifest.Components.Length is 0 or > 128 ||
            manifest.Components.Any(component => component is null ||
                string.IsNullOrWhiteSpace(component.ComponentId) ||
                string.IsNullOrWhiteSpace(component.SourceType) ||
                component.Source is null || component.Source.Length > 1024) ||
            manifest.Components.Select(component => component.ComponentId)
                .Distinct(StringComparer.Ordinal).Count() != manifest.Components.Length ||
            manifest.Components.Count(component => component.ComponentId ==
                AetherOperations.Shared.AetherMaintenanceServiceIdentity.ComponentId) != 1)
            throw new InvalidDataException("MAINTENANCE_COMPONENT_MANIFEST_SCHEMA_INVALID");
        var service = manifest.Components.Single(component => component.ComponentId ==
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.ComponentId);
        var expectedSource = Path.Combine(
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.ServiceDirectory,
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.ExecutableName).Replace('\\', '/');
        if (!service.Required || service.SourceType != "AppRelative" ||
            service.Source != expectedSource || service.InstallRoot != "Application" ||
            service.PrivilegeLevel != "Machine" || service.SignatureRequired ||
            service.ProductId != AetherOperations.Shared.AetherMaintenanceServiceIdentity.ProductId ||
            service.ServiceName != AetherOperations.Shared.AetherMaintenanceServiceIdentity.ServiceName ||
            service.ProtocolVersion != AetherMaintenanceServiceProtocol.CurrentVersion)
            throw new InvalidDataException("MAINTENANCE_SERVICE_COMPONENT_CONTRACT_INVALID");
    }

    private static void ValidateProgramManifest(AetherMaintenanceProgramManifest manifest,
        string expectedProductVersion, string componentManifestHash)
    {
        if (manifest.SchemaVersion != 1 || manifest.ProductId != ProductId ||
            manifest.ProductVersion != expectedProductVersion ||
            manifest.Architecture != "win-x64" ||
            !manifest.ComponentManifestSha256.Equals(componentManifestHash,
                StringComparison.OrdinalIgnoreCase) ||
            manifest.GeneratedAtUtc == default ||
            manifest.Files is null || manifest.Files.Length is < 2 or > MaximumProgramFiles ||
            manifest.Files.Any(file => file is null || file.Path is null ||
                file.Length < 0 || !IsSha256(file.Sha256) ||
                Path.IsPathRooted(file.Path) || file.Path.Contains(':') ||
                file.Path.Split(['/', '\\']).Any(part => part is "" or "." or "..")) ||
            manifest.Files.Select(file => file.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.Files.Length)
            throw new InvalidDataException("MAINTENANCE_PROGRAM_MANIFEST_SCHEMA_INVALID");
    }

    private static async Task VerifyServiceComponentsAsync(string root,
        AetherMaintenanceComponentManifest manifest,
        AetherMaintenanceProgramManifest programManifest, CancellationToken token)
    {
        var component = manifest.Components.Single(item => item.ComponentId ==
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.ComponentId);
        var files = programManifest.Files.Where(file => file.ComponentId ==
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.ComponentId).ToArray();
        var serviceRelativeDirectory =
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.ServiceDirectory.Replace('\\', '/') + "/";
        var requiredNames = new[]
        {
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.ExecutableName,
            "AetherMaintenanceService.dll",
            "AetherMaintenanceService.deps.json",
            "AetherMaintenanceService.runtimeconfig.json",
            "AetherOperations.Shared.dll"
        };
        if (!component.Required || component.SourceType != "AppRelative" ||
            component.InstallRoot != "Application" || component.PrivilegeLevel != "Machine" ||
            component.SignatureRequired || component.ByteLength is not null ||
            component.Sha256 is not null || component.VersionField != "FileVersion" ||
            files.Length < requiredNames.Length || files.Any(file => !file.Required ||
                !file.Path.StartsWith(serviceRelativeDirectory, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("MAINTENANCE_SERVICE_COMPONENT_CONTRACT_INVALID");
        foreach (var name in requiredNames)
        {
            if (!files.Any(file => file.Path.Equals(serviceRelativeDirectory + name,
                    StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("MAINTENANCE_SERVICE_COMPONENT_FILE_NOT_PINNED");
        }

        var serviceDirectory = Path.Combine(root,
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.ServiceDirectory);
        RejectContainedPath(root, serviceDirectory);
        var expected = files.Select(file => Path.GetFullPath(Path.Combine(root,
                file.Path.Replace('/', Path.DirectorySeparatorChar))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actual = Directory.EnumerateFiles(serviceDirectory, "*", SearchOption.AllDirectories)
            .Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actual.SetEquals(expected))
            throw new InvalidDataException("MAINTENANCE_SERVICE_UNMANIFESTED_FILE");

        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(Path.Combine(root,
                file.Path.Replace('/', Path.DirectorySeparatorChar)));
            RejectContainedPath(root, path);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != file.Length)
                throw new InvalidDataException("MAINTENANCE_SERVICE_COMPONENT_SIZE_MISMATCH");
            var actualHash = await HashFileAsync(path, token).ConfigureAwait(false);
            if (!actualHash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MAINTENANCE_SERVICE_COMPONENT_HASH_MISMATCH");
            if (file.Path.Equals(serviceRelativeDirectory +
                    AetherOperations.Shared.AetherMaintenanceServiceIdentity.ExecutableName,
                    StringComparison.OrdinalIgnoreCase))
            {
                var version = FileVersionInfo.GetVersionInfo(path);
                if (version.ProductName != AetherOperations.Shared.AetherMaintenanceServiceIdentity.ProductName ||
                    version.CompanyName != AetherOperations.Shared.AetherMaintenanceServiceIdentity.CompanyName ||
                    version.ProductVersion is null ||
                    !(version.ProductVersion == manifest.ProductVersion ||
                      version.ProductVersion.StartsWith(manifest.ProductVersion + "+",
                          StringComparison.Ordinal)) ||
                    version.FileVersion != component.Version)
                    throw new InvalidDataException("MAINTENANCE_SERVICE_PRODUCT_IDENTITY_MISMATCH");
            }
        }
    }

    private static async Task VerifyCallerFilesAsync(string root, Process callerProcess,
        NamedPipeServerStream pipe, AetherMaintenanceProgramManifest manifest,
        Action<string>? phase, CancellationToken token)
    {
        var requiredFiles = new[] { "SystemCockpit.exe", "SystemCockpit.dll" };
        foreach (var relativePath in requiredFiles)
        {
            token.ThrowIfCancellationRequested();
            var entry = manifest.Files.SingleOrDefault(item =>
                item.Path.Equals(relativePath, StringComparison.OrdinalIgnoreCase));
            if (entry is null || !entry.Required)
                throw new InvalidDataException("MAINTENANCE_CALLER_FILE_NOT_PINNED");
            var path = Path.GetFullPath(Path.Combine(root, relativePath));
            RejectContainedPath(root, path);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != entry.Length)
                throw new InvalidDataException("MAINTENANCE_CALLER_FILE_SIZE_MISMATCH");
            var actualHash = await HashFileAsync(path, token).ConfigureAwait(false);
            if (!actualHash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MAINTENANCE_CALLER_FILE_HASH_MISMATCH");
            if (relativePath.Equals("SystemCockpit.exe", StringComparison.OrdinalIgnoreCase))
            {
                string? imagePath = null;
                phase?.Invoke("CallerOperation.ProcessImageRevalidationImpersonation");
                pipe.RunAsClient(() => imagePath = callerProcess.MainModule?.FileName);
                if (string.IsNullOrEmpty(imagePath) ||
                    !Path.GetFullPath(imagePath).Equals(path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("MAINTENANCE_CALLER_PROCESS_IMAGE_MISMATCH");
            }
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(string path, long maximumBytes,
        CancellationToken token)
    {
        RejectReparsePoint(path);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 0 || info.Length > maximumBytes ||
            info.Length > int.MaxValue)
            throw new InvalidDataException("MAINTENANCE_IDENTITY_FILE_SIZE_INVALID");
        return await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)
            .ConfigureAwait(false)).ToLowerInvariant();
    }

    private static string? GetProcessUserSid(Process process, Action<string>? phase)
    {
        phase?.Invoke("CallerOperation.ProcessHandle");
        var processHandle = process.Handle;
        phase?.Invoke("CallerOperation.OpenProcessToken");
        if (!OpenProcessToken(processHandle, TokenQuery | TokenDuplicate, out var token))
            throw new UnauthorizedAccessException("MAINTENANCE_CALLER_TOKEN_UNAVAILABLE",
                new Win32Exception(Marshal.GetLastWin32Error()));
        using (token)
        {
            phase?.Invoke("CallerOperation.ProcessTokenWindowsIdentityCreate");
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            phase?.Invoke("CallerOperation.ProcessTokenIdentityUserRead");
            return identity.User?.Value;
        }
    }

    private static string GetProductRoot(string serviceExecutablePath)
    {
        var executable = Path.GetFullPath(serviceExecutablePath);
        var serviceDirectory = Path.GetDirectoryName(executable)
            ?? throw new InvalidDataException("MAINTENANCE_SERVICE_ROOT_UNAVAILABLE");
        var productRoot = Path.GetDirectoryName(serviceDirectory)
            ?? throw new InvalidDataException("MAINTENANCE_PRODUCT_ROOT_UNAVAILABLE");
        var expectedExecutable = Path.GetFullPath(Path.Combine(productRoot,
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.ServiceDirectory,
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.ExecutableName));
        if (!executable.Equals(expectedExecutable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MAINTENANCE_SERVICE_EXECUTABLE_PATH_MISMATCH");
        return Path.TrimEndingDirectorySeparator(productRoot);
    }

    private static void RejectContainedPath(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.GetFullPath(path);
        if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MAINTENANCE_IDENTITY_PATH_OUTSIDE_ROOT");
        RejectReparsePoint(fullPath);
        var cursor = Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrEmpty(cursor) &&
               cursor.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) &&
               !cursor.Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            RejectReparsePoint(cursor);
            cursor = Path.GetDirectoryName(cursor);
        }
        RejectReparsePoint(fullRoot);
    }

    private static void RejectReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("MAINTENANCE_IDENTITY_REPARSE_POINT");
    }

    private static string Sha256(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(
        SafePipeHandle pipe, out uint clientProcessId);

    private const uint TokenQuery = 0x0008;
    private const uint TokenDuplicate = 0x0002;

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle, uint desiredAccess, out SafeAccessTokenHandle token);
}
