using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SystemCockpit.Services;

internal enum AetherIntegrityResult
{
    Verified, Missing, HashMismatch, SizeMismatch, VersionMismatch, ManifestMismatch,
    Unreadable, NotConfigured, Deferred, Error
}

internal sealed record AetherComponentManifestEntry(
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
    ImmutableArray<string> Dependencies,
    string UpgradePolicy,
    string RollbackPolicy,
    string CleanupPolicy,
    bool LargeFile,
    string? ProductId = null,
    string? ServiceName = null,
    int? ProtocolVersion = null);

internal sealed record AetherComponentManifest(
    int SchemaVersion,
    string ProductVersion,
    string Architecture,
    string ReleaseChannel,
    string TrustMode,
    DateTimeOffset GeneratedAt,
    bool SignatureRequired,
    string Publisher,
    ImmutableArray<AetherComponentManifestEntry> Components);

internal sealed record AetherProgramManifestFile(
    string Path, long Length, string Sha256, bool Required, string? ComponentId = null);

internal sealed record AetherProgramFileManifest(
    int SchemaVersion,
    string ProductId,
    string ProductVersion,
    string FileVersion,
    string Architecture,
    DateTimeOffset GeneratedAtUtc,
    string ComponentManifestSha256,
    AetherProgramManifestFile[] Files);

internal sealed record AetherIntegrityArtifactResult(
    string ComponentId,
    string Path,
    string? ExpectedVersion,
    string? ActualVersion,
    long? ExpectedByteLength,
    long? ActualByteLength,
    string? ExpectedSha256,
    string? ActualSha256,
    bool Present,
    bool Readable,
    bool? Unchanged,
    DateTimeOffset CheckedAt,
    string Reason,
    AetherIntegrityResult Result,
    string? ErrorCode);

internal sealed record AetherIntegritySnapshot(
    DateTimeOffset CheckedAt,
    string? ManifestVersion,
    string? ManifestSha256,
    ImmutableArray<AetherIntegrityArtifactResult> Artifacts,
    AetherHealthClassification Classification,
    bool FullHashRequested);

internal sealed class AetherIntegrityVerifier
{
    internal const int MaximumManifestBytes = 262_144;
    internal const int MaximumComponents = 128;
    internal const int MaximumCacheEntries = 256;
    internal static readonly TimeSpan CacheMaximumAge = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private readonly string _applicationRoot;
    private readonly string _manifestPath;
    private readonly string _expectedManifestSha256;
    private readonly string? _qualifiedModelPath;
    private readonly string _settingsPath;
    private readonly Func<string, CancellationToken, Task<string>> _hashFile;
    private readonly Dictionary<string, CacheEntry> _hashCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _verifyGate = new(1, 1);

    internal AetherIntegrityVerifier(string applicationRoot, string manifestPath,
        string expectedManifestSha256, string? qualifiedModelPath = null, string? settingsPath = null,
        Func<string, CancellationToken, Task<string>>? hashFile = null)
    {
        if (string.IsNullOrWhiteSpace(applicationRoot))
            throw new ArgumentException("An application root is required.", nameof(applicationRoot));
        if (string.IsNullOrWhiteSpace(manifestPath))
            throw new ArgumentException("A component manifest path is required.", nameof(manifestPath));
        if (!IsSha256(expectedManifestSha256))
            throw new ArgumentException("A pinned component manifest SHA-256 is required.",
                nameof(expectedManifestSha256));
        _applicationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(applicationRoot));
        _manifestPath = Path.GetFullPath(manifestPath);
        _expectedManifestSha256 = expectedManifestSha256;
        _qualifiedModelPath = qualifiedModelPath is null ? null : Path.GetFullPath(qualifiedModelPath);
        _settingsPath = Path.GetFullPath(settingsPath ?? CockpitSettings.PathName);
        _hashFile = hashFile ?? HashFileAsync;
    }

    internal static AetherIntegrityVerifier ForCurrentApplication() =>
        new(AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "Aether", "component-manifest.json"),
            TrustedManifestSha256,
            NemotronProductRuntime.QualifiedModelPath,
            CockpitSettings.PathName);

    internal const string TrustedManifestSha256 =
        "300a72f915ec2e4fde1b9eb07c253a2a98c54d0ea0a6303e6c96b428d69530bf";

    internal async Task<AetherIntegritySnapshot> VerifyAsync(bool fullHash,
        CancellationToken token, IReadOnlySet<string>? forceFreshComponents = null)
    {
        await _verifyGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            byte[] manifestBytes;
            try
            {
                var info = new FileInfo(_manifestPath);
                if (!info.Exists)
                    return FailureSnapshot(now, AetherIntegrityResult.Missing,
                        "Aktives Komponentenmanifest fehlt.", "ManifestMissing");
                if (info.Length > MaximumManifestBytes)
                    return FailureSnapshot(now, AetherIntegrityResult.ManifestMismatch,
                        "Aktives Komponentenmanifest überschreitet das Größenlimit.", "ManifestTooLarge");
                RejectReparsePoint(_manifestPath);
                manifestBytes = await File.ReadAllBytesAsync(_manifestPath, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException)
            {
                return FailureSnapshot(now, AetherIntegrityResult.Unreadable,
                    "Aktives Komponentenmanifest ist nicht lesbar.", ex.GetType().Name);
            }

            var manifestHash = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();
            if (!manifestHash.Equals(_expectedManifestSha256, StringComparison.OrdinalIgnoreCase))
                return FailureSnapshot(now, AetherIntegrityResult.ManifestMismatch,
                    "Manifest-Hash stimmt nicht mit dem im Client gepinnten Vertrauensanker überein.",
                    "ManifestHashMismatch", manifestHash);

            AetherComponentManifest manifest;
            try
            {
                var parsed = JsonSerializer.Deserialize<AetherComponentManifest>(manifestBytes, JsonOptions);
                ValidateManifest(parsed);
                manifest = parsed ?? throw new InvalidDataException("Component manifest is empty.");
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
            {
                return FailureSnapshot(now, AetherIntegrityResult.ManifestMismatch,
                    "Komponentenmanifest ist ungültig.", ex.GetType().Name, manifestHash);
            }

            var artifacts = ImmutableArray.CreateBuilder<AetherIntegrityArtifactResult>();
            artifacts.Add(new("active-component-manifest", DisplayPath(_manifestPath),
                manifest.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                manifest.SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                null, manifestBytes.LongLength, _expectedManifestSha256, manifestHash, true, true,
                true, now, "Manifest ist an den im Client gepinnten SHA-256-Vertrauensanker gebunden.",
                AetherIntegrityResult.Verified, null));

            foreach (var component in manifest.Components)
            {
                token.ThrowIfCancellationRequested();
                artifacts.Add(await VerifyComponentAsync(component, manifest, manifestHash, fullHash,
                    forceFreshComponents?.Contains(component.ComponentId) == true, now, token)
                    .ConfigureAwait(false));
            }

            var results = artifacts.ToImmutable();
            return new(now, manifest.ProductVersion, manifestHash, results,
                Classify(results), fullHash);
        }
        finally { _verifyGate.Release(); }
    }

    private async Task<AetherIntegrityArtifactResult> VerifyComponentAsync(
        AetherComponentManifestEntry component, AetherComponentManifest manifest,
        string manifestSha256, bool fullHash, bool forceFreshHash, DateTimeOffset checkedAt,
        CancellationToken token)
    {
        if (component.ComponentId == AetherOperations.Shared.AetherMaintenanceServiceIdentity.ComponentId)
            return await VerifyMaintenanceServiceAsync(component, manifest, manifestSha256, checkedAt,
                token).ConfigureAwait(false);
        if (component.SourceType == "NotConfigured")
            return Make(component, component.Source, null, null, null, null, false, false,
                null, "Kein realer Vertrag oder optionales Artefakt ist konfiguriert.",
                AetherIntegrityResult.NotConfigured, null, checkedAt);

        string path;
        switch (component.SourceType)
        {
            case "AppRelative":
                try { path = ResolveAppRelative(component.Source); }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or NotSupportedException)
                {
                    return Make(component, component.Source, null, null, component.ByteLength, null,
                        false, false, null, "Manifestpfad liegt außerhalb des Installationsroots.",
                        AetherIntegrityResult.ManifestMismatch, ex.GetType().Name, checkedAt);
                }
                break;
            case "QualifiedModel":
                if (_qualifiedModelPath is null)
                    return Make(component, "UserModelStore/<qualified-model>", component.Version, null,
                        component.ByteLength, null, false, false, null,
                        "Qualifizierter Modellpfad ist nicht konfiguriert.",
                        AetherIntegrityResult.NotConfigured, null, checkedAt);
                var acceptedModelPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AETHER", "LocalAI.Acceptance", "nemotron-3-nano-30b-a3b-v2-candidate",
                    "models", "NVIDIA-Nemotron-3-Nano-30B-A3B-Q4_K_M.gguf");
                if (!Path.GetFullPath(acceptedModelPath).Equals(_qualifiedModelPath,
                    StringComparison.OrdinalIgnoreCase))
                    return Make(component, "UserModelStore/<qualified-model>", component.Version, null,
                        component.ByteLength, null, false, false, null,
                        "Der konfigurierte Modellpfad stimmt nicht mit dem gepinnten Produktpfad überein.",
                        AetherIntegrityResult.ManifestMismatch, "ModelPathMismatch", checkedAt);
                path = _qualifiedModelPath;
                break;
            case "UserSettings":
                return await VerifySettingsAsync(component, checkedAt, token).ConfigureAwait(false);
            default:
                return Make(component, component.Source, component.Version, null, component.ByteLength,
                    null, false, false, null, "Unbekannter SourceType im Komponentenmanifest.",
                    AetherIntegrityResult.ManifestMismatch, "UnknownSourceType", checkedAt);
        }

        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists)
                return Make(component, DisplayPath(path), component.Version, null, component.ByteLength,
                    null, false, false, false, "Komponentenartefakt fehlt.",
                    component.Required ? AetherIntegrityResult.Missing : AetherIntegrityResult.NotConfigured,
                    component.Required ? "FileMissing" : null, checkedAt);
            RejectReparsePath(path);
            info.Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException)
        {
            return Make(component, DisplayPath(path), component.Version, null, component.ByteLength,
                null, true, false, null, "Komponentenpfad ist nicht lesbar oder verweist auf einen Reparsepunkt.",
                AetherIntegrityResult.Unreadable, ex.GetType().Name, checkedAt);
        }

        var actualBytes = info.Length;
        string? actualVersion;
        try { actualVersion = await ReadVersionAsync(component, path, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidDataException or ArgumentException)
        {
            return Make(component, DisplayPath(path), component.Version, null, component.ByteLength,
                actualBytes, true, false, null, "Komponentenversion konnte nicht gelesen werden.",
                AetherIntegrityResult.Unreadable, ex.GetType().Name, checkedAt);
        }
        var unchanged = false;
        if (component.ByteLength is { } expectedBytes && actualBytes != expectedBytes)
            return Make(component, DisplayPath(path), component.Version, actualVersion, expectedBytes,
                actualBytes, true, true, false, "Dateigröße weicht vom aktiven Komponentenmanifest ab.",
                AetherIntegrityResult.SizeMismatch, "SizeMismatch", checkedAt);
        if (component.Version is not null && actualVersion is not null &&
            !component.Version.Equals(actualVersion, StringComparison.Ordinal))
            return Make(component, DisplayPath(path), component.Version, actualVersion, component.ByteLength,
                actualBytes, true, true, false, "Version weicht vom aktiven Komponentenmanifest ab.",
                AetherIntegrityResult.VersionMismatch, "VersionMismatch", checkedAt);
        if (component.Version is not null && actualVersion is null && component.VersionField is not null)
            return Make(component, DisplayPath(path), component.Version, null, component.ByteLength,
                actualBytes, true, false, null, "Erwartete Versionsangabe konnte nicht gelesen werden.",
                AetherIntegrityResult.Unreadable, "VersionUnreadable", checkedAt);

        var cacheKey = CacheKey(component.ComponentId, path);
        var binding = Binding(component, manifest, info, actualVersion);
        lock (_hashCache)
        {
            if (!forceFreshHash && _hashCache.TryGetValue(cacheKey, out var cached))
            {
                if (cached.Binding == binding && checkedAt - cached.CheckedAt <= CacheMaximumAge)
                {
                    unchanged = true;
                    return Make(component, DisplayPath(path), component.Version, actualVersion,
                        component.ByteLength, actualBytes, true, true, true,
                        "Vollhash aus dem speicherinternen Cache; Pfad, Größe, Änderungszeit, Manifest und erwarteter Hash sind unverändert.",
                        cached.ActualSha256.Equals(component.Sha256, StringComparison.OrdinalIgnoreCase)
                            ? AetherIntegrityResult.Verified : AetherIntegrityResult.HashMismatch,
                        cached.ActualSha256.Equals(component.Sha256, StringComparison.OrdinalIgnoreCase)
                            ? null : "HashMismatch", checkedAt, cached.ActualSha256);
                }
                _hashCache.Remove(cacheKey);
            }
        }

        if (component.Sha256 is null)
            return Make(component, DisplayPath(path), component.Version, actualVersion, component.ByteLength,
                actualBytes, true, true, unchanged, "Datei ist vorhanden; Manifest enthält keinen Hashanker.",
                AetherIntegrityResult.ManifestMismatch, "ExpectedHashMissing", checkedAt);

        if (component.LargeFile && !fullHash)
            return Make(component, DisplayPath(path), component.Version, actualVersion, component.ByteLength,
                actualBytes, true, true, null,
                "Metadaten geprüft; vollständiger Hash ist auf Anforderung oder vor Nutzung erforderlich.",
                AetherIntegrityResult.Deferred, null, checkedAt);

        try
        {
            RejectReparsePath(path);
            var actualHash = await _hashFile(path, token).ConfigureAwait(false);
            var afterHash = new FileInfo(path);
            if (!afterHash.Exists || afterHash.Length != info.Length ||
                afterHash.LastWriteTimeUtc != info.LastWriteTimeUtc)
                return Make(component, DisplayPath(path), component.Version, actualVersion,
                    component.ByteLength, afterHash.Exists ? afterHash.Length : null,
                    afterHash.Exists, true, false,
                    "Artefakt änderte sich während der Hashprüfung.",
                    AetherIntegrityResult.Error, "ChangedDuringHash", checkedAt, actualHash);

            if (IsSha256(actualHash))
            {
                lock (_hashCache)
                {
                    _hashCache[cacheKey] = new(binding, actualHash.ToLowerInvariant(), checkedAt);
                    TrimCache();
                }
            }
            var matches = actualHash.Equals(component.Sha256, StringComparison.OrdinalIgnoreCase);
            return Make(component, DisplayPath(path), component.Version, actualVersion,
                component.ByteLength, actualBytes, true, true, true,
                matches ? "Vollständiger SHA-256 stimmt mit dem aktiven Manifest überein." :
                    "Vollständiger SHA-256 weicht vom aktiven Manifest ab.",
                matches ? AetherIntegrityResult.Verified : AetherIntegrityResult.HashMismatch,
                matches ? null : "HashMismatch", checkedAt, actualHash);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or CryptographicException)
        {
            return Make(component, DisplayPath(path), component.Version, actualVersion,
                component.ByteLength, actualBytes, true, false, null,
                "Komponentenartefakt konnte nicht vollständig gehasht werden.",
                AetherIntegrityResult.Unreadable, ex.GetType().Name, checkedAt);
        }
    }

    private async Task<AetherIntegrityArtifactResult> VerifySettingsAsync(
        AetherComponentManifestEntry component, DateTimeOffset checkedAt, CancellationToken token)
    {
        if (!File.Exists(_settingsPath))
            return Make(component, "UserSettings/settings.json", component.Version, null,
                null, null, false, true, true,
                "Keine persistierten Benutzereinstellungen; AETHER-Defaults sind aktiv.",
                AetherIntegrityResult.NotConfigured, null, checkedAt);
        try
        {
            RejectReparsePath(_settingsPath);
            var info = new FileInfo(_settingsPath);
            if (info.Length > 1_048_576)
                return Make(component, "UserSettings/settings.json", component.Version, null,
                    null, info.Length, true, false, null, "Settingsdatei überschreitet das Größenlimit.",
                    AetherIntegrityResult.Error, "SettingsTooLarge", checkedAt);
            var bytes = await File.ReadAllBytesAsync(_settingsPath, token).ConfigureAwait(false);
            var settings = JsonSerializer.Deserialize<CockpitSettings>(bytes, JsonOptions)
                ?? throw new InvalidDataException("Settingsdatei ist leer.");
            settings.Validate();
            var actualVersion = settings.ConfigurationSchemaVersion.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var result = component.Version is null || component.Version == actualVersion
                ? AetherIntegrityResult.Verified : AetherIntegrityResult.VersionMismatch;
            return Make(component, "UserSettings/settings.json", component.Version, actualVersion,
                component.ByteLength, bytes.LongLength, true, true, true,
                result == AetherIntegrityResult.Verified
                    ? "Sicherheitsrelevante Benutzereinstellungen entsprechen einem unterstützten Schema."
                    : "Settings-Schema weicht von der aktiven Manifestversion ab.",
                result, result == AetherIntegrityResult.Verified ? null : "SettingsVersionMismatch",
                checkedAt, actualHash);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidDataException or ArgumentException)
        {
            return Make(component, "UserSettings/settings.json", component.Version, null,
                null, null, true, false, null, "Sicherheitsrelevante AETHER-Einstellungen sind ungültig.",
                AetherIntegrityResult.Unreadable, ex.GetType().Name, checkedAt);
        }
    }

    private async Task<AetherIntegrityArtifactResult> VerifyMaintenanceServiceAsync(
        AetherComponentManifestEntry component, AetherComponentManifest manifest,
        string manifestSha256, DateTimeOffset checkedAt, CancellationToken token)
    {
        var relativeExecutable = AetherOperations.Shared.AetherMaintenanceServiceIdentity.ServiceDirectory +
            "/" + AetherOperations.Shared.AetherMaintenanceServiceIdentity.ExecutableName;
        var displayPath = DisplayPath(ResolveAppRelative(relativeExecutable));
        AetherIntegrityArtifactResult Fail(AetherIntegrityResult result, string reason,
            string errorCode, long? actualLength = null, string? actualHash = null) =>
            new(component.ComponentId, displayPath, component.Version, null, null, actualLength,
                null, actualHash, actualLength is not null, actualLength is not null, false,
                checkedAt, reason, result, errorCode);

        if (!component.Required || component.SourceType != "AppRelative" ||
            !component.Source.Equals(relativeExecutable, StringComparison.OrdinalIgnoreCase) ||
            component.InstallRoot != "Application" || component.PrivilegeLevel != "Machine" ||
            component.SignatureRequired || component.ProductId !=
                AetherOperations.Shared.AetherMaintenanceServiceIdentity.ProductId ||
            component.ServiceName != AetherOperations.Shared.AetherMaintenanceServiceIdentity.ServiceName ||
            component.ProtocolVersion != AetherOperations.Shared.AetherMaintenanceServiceIdentity.ProtocolVersion ||
            component.VersionField != "FileVersion" || component.Version is null ||
            component.ByteLength is not null || component.Sha256 is not null)
            return Fail(AetherIntegrityResult.ManifestMismatch,
                "Wartungsdienst-Komponenteneintrag entspricht nicht dem kanonischen Identitätsvertrag.",
                "MaintenanceServiceComponentMismatch");

        var programManifestPath = Path.Combine(_applicationRoot, "Aether", "program-files-manifest.json");
        try
        {
            RejectReparsePath(programManifestPath);
            var manifestInfo = new FileInfo(programManifestPath);
            if (!manifestInfo.Exists || manifestInfo.Length is <= 0 or > 8 * 1024 * 1024)
                return Fail(AetherIntegrityResult.Missing,
                    "Programmdateimanifest fehlt oder überschreitet das Größenlimit.",
                    "ProgramManifestMissing");
            var bytes = await File.ReadAllBytesAsync(programManifestPath, token).ConfigureAwait(false);
            var program = JsonSerializer.Deserialize<AetherProgramFileManifest>(bytes, JsonOptions)
                ?? throw new InvalidDataException("Programmdateimanifest ist leer.");
            if (program.SchemaVersion != 1 ||
                program.ProductId != AetherOperations.Shared.AetherMaintenanceServiceIdentity.ProductId ||
                program.ProductVersion != manifest.ProductVersion ||
                program.Architecture != "win-x64" || program.GeneratedAtUtc == default ||
                !program.ComponentManifestSha256.Equals(manifestSha256, StringComparison.OrdinalIgnoreCase) ||
                program.Files is null or { Length: < 5 or > 15_000 })
                return Fail(AetherIntegrityResult.ManifestMismatch,
                    "Programmdateimanifest ist nicht an das aktive Komponentenmanifest gebunden.",
                    "ProgramManifestMismatch");

            var serviceFiles = program.Files.Where(file => file.ComponentId ==
                AetherOperations.Shared.AetherMaintenanceServiceIdentity.ComponentId).ToArray();
            var servicePrefix = AetherOperations.Shared.AetherMaintenanceServiceIdentity.ServiceDirectory + "/";
            if (serviceFiles.Length < 5 || serviceFiles.Any(file => !file.Required ||
                    !file.Path.StartsWith(servicePrefix, StringComparison.OrdinalIgnoreCase) ||
                    file.Length < 0 || !IsSha256(file.Sha256)) ||
                serviceFiles.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
                    serviceFiles.Length)
                return Fail(AetherIntegrityResult.ManifestMismatch,
                    "Programmdateimanifest enthält keine vollständige Wartungsdienst-Dateiliste.",
                    "MaintenanceServiceFileListInvalid");
            var requiredNames = new[]
            {
                AetherOperations.Shared.AetherMaintenanceServiceIdentity.ExecutableName,
                "AetherMaintenanceService.dll", "AetherMaintenanceService.deps.json",
                "AetherMaintenanceService.runtimeconfig.json", "AetherOperations.Shared.dll"
            };
            foreach (var name in requiredNames)
                if (!serviceFiles.Any(file => file.Path.Equals(servicePrefix + name,
                        StringComparison.OrdinalIgnoreCase)))
                    return Fail(AetherIntegrityResult.ManifestMismatch,
                        "Erforderliche Wartungsdienstdatei ist nicht im Programmdateimanifest gebunden.",
                        "MaintenanceServiceFileNotPinned");

            var serviceDirectory = ResolveAppRelative(
                AetherOperations.Shared.AetherMaintenanceServiceIdentity.ServiceDirectory);
            RejectDirectoryReparsePath(serviceDirectory);
            var expectedPaths = serviceFiles.Select(file => Path.GetFullPath(Path.Combine(
                    _applicationRoot, file.Path.Replace('/', Path.DirectorySeparatorChar))))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var actualPaths = Directory.EnumerateFiles(serviceDirectory, "*", SearchOption.AllDirectories)
                .Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!actualPaths.SetEquals(expectedPaths))
                return Fail(AetherIntegrityResult.ManifestMismatch,
                    "Wartungsdienstordner enthält nicht manifestierte oder fehlende Dateien.",
                    "MaintenanceServiceFileSetMismatch");

            string? executableHash = null;
            long? executableLength = null;
            foreach (var file in serviceFiles)
            {
                token.ThrowIfCancellationRequested();
                var path = ResolveAppRelative(file.Path);
                RejectReparsePath(path);
                var info = new FileInfo(path);
                if (!info.Exists || info.Length != file.Length)
                    return Fail(AetherIntegrityResult.SizeMismatch,
                        "Wartungsdienstdatei fehlt oder ihre Bytezahl weicht vom Programmdateimanifest ab.",
                        "MaintenanceServiceSizeMismatch", info.Exists ? info.Length : null);
                var hash = await _hashFile(path, token).ConfigureAwait(false);
                if (!hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                    return Fail(AetherIntegrityResult.HashMismatch,
                        "Wartungsdienstdatei weicht vom Programmdateimanifest ab.",
                        "MaintenanceServiceHashMismatch", info.Length, hash);
                if (!file.Path.Equals(servicePrefix +
                        AetherOperations.Shared.AetherMaintenanceServiceIdentity.ExecutableName,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                executableHash = hash;
                executableLength = info.Length;
                var version = FileVersionInfo.GetVersionInfo(path);
                if (version.ProductName != AetherOperations.Shared.AetherMaintenanceServiceIdentity.ProductName ||
                    version.CompanyName != AetherOperations.Shared.AetherMaintenanceServiceIdentity.CompanyName ||
                    version.FileVersion != component.Version ||
                    version.ProductVersion is null ||
                    !(version.ProductVersion == manifest.ProductVersion ||
                      version.ProductVersion.StartsWith(manifest.ProductVersion + "+",
                          StringComparison.Ordinal)))
                    return Fail(AetherIntegrityResult.VersionMismatch,
                        "Produkt- oder Dateiversion der Wartungsdienst-EXE stimmt nicht.",
                        "MaintenanceServiceVersionMismatch", info.Length, hash);
            }
            return new(component.ComponentId, displayPath, component.Version, component.Version,
                executableLength, executableLength, executableHash, executableHash, true, true, true,
                checkedAt, "Wartungsdienstdateien, Produktidentität, Protokoll und Manifestbindung sind geprüft.",
                AetherIntegrityResult.Verified, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidDataException or ArgumentException or NotSupportedException)
        {
            return Fail(AetherIntegrityResult.Unreadable,
                "Wartungsdienstintegrität konnte nicht vollständig geprüft werden.",
                ex.GetType().Name);
        }
    }

    private async Task<string?> ReadVersionAsync(AetherComponentManifestEntry component,
        string path, CancellationToken token)
    {
        if (component.VersionField is null) return null;
        if (component.VersionField is "FileVersion" or "ProductVersion")
        {
            token.ThrowIfCancellationRequested();
            var version = FileVersionInfo.GetVersionInfo(path);
            return component.VersionField == "FileVersion"
                ? version.FileVersion : version.ProductVersion;
        }
        if (new FileInfo(path).Length > MaximumManifestBytes) return null;
        var json = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var current = document.RootElement;
        foreach (var part in component.VersionField.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
                return null;
        }
        return current.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? current.ToString() : null;
    }

    private string ResolveAppRelative(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath) ||
            relativePath.StartsWith("\\\\", StringComparison.Ordinal) ||
            relativePath.Contains(':') || relativePath.Any(char.IsControl))
            throw new InvalidDataException("Component path must be a relative application path.");
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        var path = Path.GetFullPath(Path.Combine(_applicationRoot, normalized));
        var rootPrefix = _applicationRoot + Path.DirectorySeparatorChar;
        if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Component path escapes the application root.");
        return path;
    }

    private void RejectReparsePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (Directory.Exists(fullPath))
            throw new InvalidDataException("A component must resolve to a file.");
        RejectReparsePoint(fullPath);
        var cursor = Path.GetDirectoryName(fullPath);
        var root = Path.GetPathRoot(fullPath);
        while (!string.IsNullOrEmpty(cursor) && cursor != root)
        {
            if (Directory.Exists(cursor)) RejectReparsePoint(cursor);
            cursor = Path.GetDirectoryName(cursor);
        }
    }

    private static void RejectDirectoryReparsePath(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Wartungsdienstpfad enthält einen Reparsepunkt.");
            var parent = Path.GetDirectoryName(current);
            if (parent == current) break;
            current = parent;
        }
    }

    private static void RejectReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Reparse-point component paths are not trusted.");
    }

    private static string Binding(AetherComponentManifestEntry component,
        AetherComponentManifest manifest, FileInfo info, string? actualVersion) =>
        string.Join("|", Path.GetFullPath(info.FullName), info.Length,
            info.LastWriteTimeUtc.Ticks, manifest.SchemaVersion, manifest.ProductVersion,
            component.ComponentId, component.Sha256, actualVersion);

    private static string CacheKey(string componentId, string path) =>
        componentId + "|" + Path.GetFullPath(path);

    private void TrimCache()
    {
        if (_hashCache.Count <= MaximumCacheEntries) return;
        foreach (var key in _hashCache.OrderBy(pair => pair.Value.CheckedAt)
            .Take(_hashCache.Count - MaximumCacheEntries).Select(pair => pair.Key).ToArray())
            _hashCache.Remove(key);
    }

    private static AetherIntegrityArtifactResult Make(AetherComponentManifestEntry component,
        string path, string? actualVersion, string? actualVersionOverride,
        long? expectedBytes, long? actualBytes, bool present, bool readable, bool? unchanged,
        string reason, AetherIntegrityResult result, string? errorCode, DateTimeOffset checkedAt,
        string? actualHash = null) =>
        new(component.ComponentId, path, component.Version,
            actualVersionOverride, expectedBytes, actualBytes,
            component.Sha256, actualHash, present, readable, unchanged, checkedAt,
            reason, result, errorCode);

    private static AetherIntegritySnapshot FailureSnapshot(DateTimeOffset checkedAt,
        AetherIntegrityResult result, string reason, string? errorCode, string? actualManifestHash = null)
    {
        var item = new AetherIntegrityArtifactResult("active-component-manifest",
            "Aether/component-manifest.json", null, null, null, null, TrustedManifestSha256,
            actualManifestHash, result != AetherIntegrityResult.Missing,
            result != AetherIntegrityResult.Unreadable, false, checkedAt, reason, result, errorCode);
        return new(checkedAt, null, actualManifestHash, [item],
            Classify([item]), false);
    }

    private static void ValidateManifest(AetherComponentManifest? manifest)
    {
        if (manifest is null || manifest.SchemaVersion != 1 ||
            string.IsNullOrWhiteSpace(manifest.ProductVersion) ||
            manifest.Architecture != "x64" ||
            manifest.ReleaseChannel != "local-development" ||
            manifest.TrustMode != "HASH_PINNED_DEVELOPMENT_TRUST" ||
            manifest.SignatureRequired || string.IsNullOrWhiteSpace(manifest.Publisher) ||
            manifest.Components.IsDefault ||
            manifest.Components.Length is 0 or > MaximumComponents ||
            manifest.GeneratedAt == default ||
            manifest.Components.Any(component => component is null ||
                string.IsNullOrWhiteSpace(component.ComponentId) || component.ComponentId.Length > 128 ||
                string.IsNullOrWhiteSpace(component.Architecture) || component.Architecture.Length > 32 ||
                string.IsNullOrWhiteSpace(component.SourceType) || component.SourceType.Length > 32 ||
                component.Source is null || component.Source.Length > 1024 ||
                component.Dependencies.IsDefault || component.Dependencies.Length > MaximumComponents ||
                string.IsNullOrWhiteSpace(component.InstallRoot) ||
                string.IsNullOrWhiteSpace(component.PrivilegeLevel) ||
                string.IsNullOrWhiteSpace(component.UpgradePolicy) ||
                string.IsNullOrWhiteSpace(component.RollbackPolicy) ||
                string.IsNullOrWhiteSpace(component.CleanupPolicy) ||
                component.Sha256 is not null && !IsSha256(component.Sha256) ||
                component.ByteLength is < 0))
            throw new InvalidDataException("Component manifest violates its bounded development-trust schema.");
        if (manifest.Components.Select(item => item.ComponentId)
                .Distinct(StringComparer.Ordinal).Count() != manifest.Components.Length)
            throw new InvalidDataException("Component IDs must be unique.");
        var ids = manifest.Components.Select(item => item.ComponentId).ToHashSet(StringComparer.Ordinal);
        if (manifest.Components.Any(item => item.Dependencies.Any(dependency => !ids.Contains(dependency))))
            throw new InvalidDataException("Component dependency references an unknown ID.");
        var host = manifest.Components.SingleOrDefault(item =>
            item.ComponentId == "aether-maintenance-host");
        if (host is not null && (host.SourceType != "AppRelative" ||
            host.Source != "AetherMaintenanceHost.exe" || host.VersionField != "FileVersion" ||
            !host.Required || host.LargeFile || host.ByteLength is null ||
            host.Sha256 is null || host.SignatureRequired ||
            host.Publisher != "AETHER local development trust pin" ||
            host.InstallRoot != "Application" || host.PrivilegeLevel != "Machine"))
            throw new InvalidDataException("Maintenance host must use its pinned development-trust entry.");
    }

    private static AetherHealthClassification Classify(
        IEnumerable<AetherIntegrityArtifactResult> artifacts)
    {
        var results = artifacts.Select(item => item.Result).ToArray();
        if (results.Any(item => item is AetherIntegrityResult.ManifestMismatch or
            AetherIntegrityResult.HashMismatch or AetherIntegrityResult.SizeMismatch or
            AetherIntegrityResult.VersionMismatch))
            return AetherHealthClassification.SecurityAttention;
        if (results.Any(item => item is AetherIntegrityResult.Missing or
            AetherIntegrityResult.Unreadable or AetherIntegrityResult.Error))
            return AetherHealthClassification.Degraded;
        if (results.Any(item => item == AetherIntegrityResult.Deferred))
            return AetherHealthClassification.Information;
        return results.All(item => item is AetherIntegrityResult.Verified or AetherIntegrityResult.NotConfigured)
            ? AetherHealthClassification.Healthy
            : AetherHealthClassification.Information;
    }

    private static string DisplayPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (fullPath.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
            return "<user-profile>/" + Path.GetRelativePath(profile, fullPath).Replace('\\', '/');
        return fullPath;
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            hash.AppendData(buffer, 0, read);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private sealed record CacheEntry(string Binding, string ActualSha256, DateTimeOffset CheckedAt);
}
