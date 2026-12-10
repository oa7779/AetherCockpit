using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SystemCockpit.Services;

internal static class AetherProgramStartupHealthProbe
{
    private const int MaximumManifestBytes = 8 * 1024 * 1024;
    private const int MaximumManifestFiles = 15000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };

    internal static bool IsRequested(string[] args) =>
        args.Length > 0 && args[0] == "--aether-start-health-probe";

    internal static async Task<int> RunAsync(string[] args)
    {
        string? resultPath = args.Length > 1 ? args[1] : null;
        var rollbackId = args.Length > 2 ? args[2] : string.Empty;
        var nonce = args.Length > 3 ? args[3] : string.Empty;
        var expectedProductVersion = args.Length > 4 ? args[4] : string.Empty;
        var expectedFileVersion = args.Length > 5 ? args[5] : string.Empty;
        var completedAtUtc = DateTimeOffset.UtcNow;
        string reason;
        string productVersion = string.Empty;
        string fileVersion = string.Empty;
        var resultPathValidated = false;
        var success = false;
        try
        {
            if (args.Length != 6 || !IsToken(rollbackId) || !IsToken(nonce))
                throw new InvalidDataException("AETHER health-probe arguments are invalid.");
            ValidateResultPath(resultPath!, rollbackId);
            resultPathValidated = true;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
            var applicationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            RejectReparsePoint(applicationRoot);
            var executablePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("The AETHER executable path is unavailable.");
            var executableInfo = FileVersionInfo.GetVersionInfo(executablePath);
            var assemblyInfo = FileVersionInfo.GetVersionInfo(Path.Combine(applicationRoot, "SystemCockpit.dll"));
            var executableProductVersion = executableInfo.ProductVersion ?? string.Empty;
            fileVersion = executableInfo.FileVersion ?? string.Empty;
            if (executableInfo.ProductName != "AETHER System Control" ||
                executableInfo.CompanyName != "Olaf Weins" ||
                assemblyInfo.ProductName != "AETHER System Control" ||
                assemblyInfo.CompanyName != "Olaf Weins" ||
                !(executableProductVersion == expectedProductVersion ||
                  executableProductVersion.StartsWith(expectedProductVersion + "+", StringComparison.Ordinal)) ||
                fileVersion != expectedFileVersion)
                throw new InvalidDataException("AETHER executable identity or version does not match the upgrade.");

            var manifestPath = Path.Combine(applicationRoot, "Aether", "program-files-manifest.json");
            RejectPathChain(applicationRoot, manifestPath);
            var manifestInfo = new FileInfo(manifestPath);
            if (!manifestInfo.Exists || manifestInfo.Length > MaximumManifestBytes)
                throw new InvalidDataException("AETHER program-file manifest is missing or oversized.");
            var manifestBytes = await File.ReadAllBytesAsync(manifestPath, timeout.Token).ConfigureAwait(false);
            var normalizedManifestBytes = NormalizeUtf8JsonBytes(manifestBytes);
            var manifest = JsonSerializer.Deserialize<ProgramManifest>(normalizedManifestBytes, JsonOptions)
                ?? throw new InvalidDataException("AETHER program-file manifest is empty.");
            if (manifest.SchemaVersion != 1 ||
                manifest.ProductId != "7B0C30A1-7DB4-45B7-A872-F94664465F40" ||
                manifest.ProductVersion != expectedProductVersion ||
                manifest.FileVersion != expectedFileVersion ||
                manifest.Architecture != "win-x64" ||
                manifest.ComponentManifestSha256 != AetherIntegrityVerifier.TrustedManifestSha256 ||
                manifest.Files is null || manifest.Files.Length is < 2 or > MaximumManifestFiles)
                throw new InvalidDataException("AETHER program-file manifest identity is invalid.");
            productVersion = manifest.ProductVersion;
            if (!manifest.Files.Any(file => file.Required && file.Path == "SystemCockpit.exe") ||
                !manifest.Files.Any(file => file.Required && file.Path == "SystemCockpit.dll"))
                throw new InvalidDataException("AETHER program-file manifest omits a required startup file.");

            var totalBytes = 0L;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in manifest.Files)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (entry.Path is null || entry.Sha256 is null || !paths.Add(entry.Path) ||
                    entry.Length < 0 || !IsSha256(entry.Sha256))
                    throw new InvalidDataException($"AETHER program-file entry is invalid: {entry.Path}");
                var path = ResolveContainedPath(applicationRoot, entry.Path);
                if (!entry.Required)
                    continue;
                totalBytes = checked(totalBytes + entry.Length);
                if (totalBytes > 2L * 1024 * 1024 * 1024)
                    throw new InvalidDataException("AETHER program-file manifest exceeds the size limit.");
                if (!File.Exists(path))
                {
                    if (entry.Required)
                        throw new FileNotFoundException($"Required AETHER program file is missing: {entry.Path}");
                    continue;
                }

                RejectReparsePoint(path);
                var info = new FileInfo(path);
                if (info.Length != entry.Length)
                    throw new InvalidDataException($"AETHER program-file size mismatch: {entry.Path}");
                var hash = await HashFileAsync(path, timeout.Token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(hash), Convert.FromHexString(entry.Sha256)))
                    throw new InvalidDataException($"AETHER program-file hash mismatch: {entry.Path}");
            }

            var componentManifestPath = Path.Combine(applicationRoot, "Aether", "component-manifest.json");
            RejectPathChain(applicationRoot, componentManifestPath);
            var componentHash = await HashFileAsync(componentManifestPath, timeout.Token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(componentHash),
                Convert.FromHexString(AetherIntegrityVerifier.TrustedManifestSha256)))
                throw new InvalidDataException("AETHER component manifest trust pin does not match.");

            var settingsPath = CockpitSettings.PathName;
            if (File.Exists(settingsPath))
            {
                RejectPathChain(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), settingsPath);
                var settingsInfo = new FileInfo(settingsPath);
                if (settingsInfo.Length > 1024 * 1024)
                    throw new InvalidDataException("AETHER settings file exceeds the health-probe limit.");
                using var settings = JsonDocument.Parse(await File.ReadAllBytesAsync(settingsPath, timeout.Token)
                    .ConfigureAwait(false));
                if (settings.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("AETHER settings are not a JSON object.");
            }
            reason = "AETHER product identity, required package files, integrity pin and settings passed.";
            success = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidDataException or JsonException or ArgumentException or NotSupportedException or
            OperationCanceledException or OverflowException or System.ComponentModel.Win32Exception)
        {
            reason = ex is OperationCanceledException
                ? "AETHER startup health probe exceeded its 180-second limit."
                : ex.Message;
        }

        completedAtUtc = DateTimeOffset.UtcNow;
        var result = new ProbeResult(1, rollbackId, nonce, success, reason, productVersion, fileVersion, completedAtUtc);
        try
        {
            if (resultPath is null || !resultPathValidated)
                return 1;
            var temporary = resultPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, result, JsonOptions).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(resultPath))
                RejectReparsePoint(resultPath);
            File.Move(temporary, resultPath);
            return success ? 0 : 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Trace.TraceError("AETHER health-probe result could not be written: {0}", ex);
            return 1;
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            hash.AppendData(buffer, 0, read);
            token.ThrowIfCancellationRequested();
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static string ResolveContainedPath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Contains(':') || relative.Contains('\\') ||
            relative.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException($"AETHER program-file path is unsafe: {relative}");
        var resolved = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = root + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"AETHER program-file path escapes the application root: {relative}");
        RejectPathChain(root, resolved);
        return resolved;
    }

    private static void ValidateResultPath(string resultPath, string rollbackId)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var expectedParent = Path.GetFullPath(Path.Combine(localAppData, ".AetherUpdateRollback", rollbackId));
        var result = Path.GetFullPath(resultPath);
        if (!IsToken(rollbackId) || !Path.GetFileName(result).Equals("startup-health.json", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetDirectoryName(result)!.Equals(expectedParent, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("AETHER health-probe result path is outside the rollback staging directory.");
        RejectPathChain(localAppData, expectedParent);
    }

    private static void RejectReparsePoint(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"AETHER health-probe refuses reparse points: {path}");
    }

    private static void RejectPathChain(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(fullRoot, fullPath);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative))
            throw new InvalidDataException("AETHER health-probe path escaped its validated root.");
        RejectReparsePoint(fullRoot);
        var current = fullRoot;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if (File.Exists(current) || Directory.Exists(current))
                RejectReparsePoint(current);
        }
    }

    private static bool IsToken(string value) =>
        value.Length == 32 && value.All(character => char.IsAsciiHexDigit(character));

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(character => char.IsAsciiHexDigit(character));

    internal static byte[] NormalizeUtf8JsonBytes(byte[] bytes)
    {
        if (bytes.Length >= 2 &&
            ((bytes[0] == 0xFF && bytes[1] == 0xFE) ||
             (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            throw new InvalidDataException("AETHER JSON manifest uses an unsupported UTF-16 encoding.");
        if (bytes.Length >= 3 &&
            bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            if (bytes.Length >= 6 &&
                bytes[3] == 0xEF && bytes[4] == 0xBB && bytes[5] == 0xBF)
                throw new InvalidDataException("AETHER JSON manifest contains a duplicate UTF-8 BOM.");
            var normalized = new byte[bytes.Length - 3];
            Array.Copy(bytes, 3, normalized, 0, normalized.Length);
            if (normalized.Length == 0)
                throw new InvalidDataException("AETHER JSON manifest contains no JSON data.");
            return normalized;
        }
        if (bytes.Length >= 1 &&
            (bytes[0] == 0xEF || bytes[0] == 0xFF || bytes[0] == 0xFE))
            throw new InvalidDataException("AETHER JSON manifest has an invalid byte prefix.");
        return bytes;
    }

    private sealed record ProgramManifest(
        int SchemaVersion,
        string ProductId,
        string ProductVersion,
        string FileVersion,
        string Architecture,
        DateTimeOffset GeneratedAtUtc,
        string ComponentManifestSha256,
        ProgramFile[]? Files);

    private sealed record ProgramFile(string Path, long Length, string Sha256, bool Required, string? ComponentId);

    private sealed record ProbeResult(
        int SchemaVersion,
        string RollbackId,
        string Nonce,
        bool Success,
        string Reason,
        string ProductVersion,
        string FileVersion,
        DateTimeOffset CompletedAtUtc);
}
