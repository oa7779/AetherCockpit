using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AetherMaintenanceService.Core;
using SystemCockpit.Services;
using MaintenanceIdentity = AetherMaintenanceService.Core.AetherMaintenanceServiceIdentity;
using SharedMaintenanceIdentity = AetherOperations.Shared.AetherMaintenanceServiceIdentity;

internal static class AetherIntegrityTests
{
    private static int _checks;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static void Check(bool value, string message)
    {
        _checks++;
        if (!value) throw new InvalidOperationException("AETHER integrity: " + message);
    }

    private static bool RejectsNormalizedJson(byte[] bytes)
    {
        try
        {
            AetherProgramStartupHealthProbe.NormalizeUtf8JsonBytes(bytes);
            return false;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    internal static async Task<int> RunAsync()
    {
        _checks = 0;
        var root = Path.Combine(Path.GetTempPath(), "AetherIntegrity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var json = Encoding.UTF8.GetBytes("{\"schemaVersion\":1}");
            var bomJson = new byte[json.Length + 3];
            bomJson[0] = 0xEF;
            bomJson[1] = 0xBB;
            bomJson[2] = 0xBF;
            Array.Copy(json, 0, bomJson, 3, json.Length);
            Check(AetherProgramStartupHealthProbe.NormalizeUtf8JsonBytes(json).SequenceEqual(json),
                "startup health accepts UTF-8 JSON without a BOM");
            Check(AetherProgramStartupHealthProbe.NormalizeUtf8JsonBytes(bomJson).SequenceEqual(json),
                "startup health strips exactly one real UTF-8 BOM before deserialization");
            Check(RejectsNormalizedJson([0xFF, 0xFE, 0x7B, 0x00]),
                "startup health rejects UTF-16 LE BOM prefixes");
            Check(RejectsNormalizedJson([0xFE, 0xFF, 0x00, 0x7B]),
                "startup health rejects UTF-16 BE BOM prefixes");
            Check(RejectsNormalizedJson([0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, 0x7B]),
                "startup health rejects duplicate UTF-8 BOM prefixes");
            Check(RejectsNormalizedJson([0xEF, 0xBB, 0xBF]),
                "startup health rejects a BOM with no JSON data");

            var filePath = Path.Combine(root, "Nemotron", "candidate.json");
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var contents = "candidate";
            await File.WriteAllTextAsync(filePath, contents);
            var manifest = CreateManifest("Nemotron/candidate.json", contents, largeFile: false);
            var verifier = CreateVerifier(root, manifest);
            var first = await verifier.VerifyAsync(fullHash: false, CancellationToken.None);
            var artifact = first.Artifacts.Single(item => item.ComponentId == "fixture-core");
            Check(artifact.Result == AetherIntegrityResult.Verified && artifact.Present &&
                artifact.Readable && artifact.ActualSha256 == Sha256(contents),
                "pinned component manifest verifies a small application-relative artifact");

            var hashCalls = 0;
            var cachedVerifier = CreateVerifier(root, manifest, async (path, token) =>
            {
                Interlocked.Increment(ref hashCalls);
                await using var stream = File.OpenRead(path);
                return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
            });
            await cachedVerifier.VerifyAsync(fullHash: false, CancellationToken.None);
            var cached = await cachedVerifier.VerifyAsync(fullHash: false, CancellationToken.None);
            Check(hashCalls == 1 && cached.Artifacts.Single(item =>
                    item.ComponentId == "fixture-core").Unchanged == true,
                "an unchanged artifact reuses only the in-memory hash cache");

            await File.WriteAllTextAsync(filePath, "tamper!!!");
            var tampered = await CreateVerifier(root, manifest)
                .VerifyAsync(fullHash: false, CancellationToken.None);
            Check(tampered.Artifacts.Single(item => item.ComponentId == "fixture-core").Result ==
                AetherIntegrityResult.HashMismatch &&
                tampered.Classification == AetherHealthClassification.SecurityAttention,
                "same-size content tampering is detected and classified as security attention");

            var largeContents = "large-model-fixture";
            await File.WriteAllTextAsync(filePath, largeContents);
            var largeManifest = CreateManifest("Nemotron/candidate.json", largeContents, largeFile: true);
            var largeHashCalls = 0;
            var deferred = await CreateVerifier(root, largeManifest, (_, _) =>
            {
                Interlocked.Increment(ref largeHashCalls);
                return Task.FromResult(Sha256(largeContents));
            }).VerifyAsync(fullHash: false, CancellationToken.None);
            Check(largeHashCalls == 0 && deferred.Artifacts.Single(item =>
                    item.ComponentId == "fixture-core").Result == AetherIntegrityResult.Deferred,
                "routine watch defers full hashes for large files");

            var missingManifest = CreateManifest("Nemotron/missing.json", "expected", largeFile: false);
            var missing = await CreateVerifier(root, missingManifest)
                .VerifyAsync(fullHash: false, CancellationToken.None);
            Check(missing.Artifacts.Single(item => item.ComponentId == "fixture-core") is
                { Result: AetherIntegrityResult.Missing, Present: false, Readable: false },
                "missing required artifact is reported as missing rather than unreadable");

            var escapeManifest = CreateManifest("../outside.json", "expected", largeFile: false);
            var escaped = await CreateVerifier(root, escapeManifest)
                .VerifyAsync(fullHash: false, CancellationToken.None);
            Check(escaped.Artifacts.Single(item => item.ComponentId == "fixture-core").Result ==
                AetherIntegrityResult.ManifestMismatch,
                "manifest paths cannot escape the installation root");

            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
            await File.WriteAllBytesAsync(ManifestPath(root), bytes);
            var wrongPin = new AetherIntegrityVerifier(root, ManifestPath(root), new string('0', 64));
            var rejected = await wrongPin.VerifyAsync(fullHash: false, CancellationToken.None);
            Check(rejected.Classification == AetherHealthClassification.SecurityAttention &&
                rejected.Artifacts.Single().Result == AetherIntegrityResult.ManifestMismatch,
                "a component manifest without the compiled trust pin is rejected");

            var health = AetherSystemHealthMapper.FromIntegritySnapshot(first);
            Check(health.Any(item => item.Key == "aether.integrity.verifier" &&
                item.Classification == AetherHealthClassification.Healthy) &&
                health.All(item => !item.AutomaticallyRepairable),
                "integrity results enter the canonical health snapshot without autonomous repair");

            var executablePath = Path.Combine(root, "AetherMaintenanceHost.exe");
            File.Copy(typeof(AetherIntegrityVerifier).Assembly.Location, executablePath);
            var executable = new FileInfo(executablePath);
            var executableVersion = FileVersionInfo.GetVersionInfo(executablePath).FileVersion;
            var executableHash = await HashFileAsync(executablePath);
            var binaryComponent = new AetherComponentManifestEntry(
                "aether-maintenance-host", executableVersion, "x64", true, "AppRelative",
                "AetherMaintenanceHost.exe", executable.Length, executableHash, "FileVersion",
                false, "AETHER local development trust pin", "Application", "Machine", [],
                "PinnedReplacement", "RestorePreviousManifest",
                "RemoveOnlyWithVerifiedProductUninstall", false);
            var binaryManifest = manifest with { Components = [binaryComponent] };
            var binaryResult = await CreateVerifier(root, binaryManifest)
                .VerifyAsync(fullHash: false, CancellationToken.None);
            Check(binaryResult.Artifacts.Single(item =>
                    item.ComponentId == "aether-maintenance-host").Result == AetherIntegrityResult.Verified,
                "the maintenance-host manifest entry verifies exact executable size, file version and SHA-256");

            var wrongBinarySize = binaryManifest with
            {
                Components = [binaryComponent with { ByteLength = executable.Length + 1 }]
            };
            var wrongSize = await CreateVerifier(root, wrongBinarySize)
                .VerifyAsync(fullHash: false, CancellationToken.None);
            Check(wrongSize.Artifacts.Single(item =>
                    item.ComponentId == "aether-maintenance-host").Result == AetherIntegrityResult.SizeMismatch,
                "a maintenance-host size mismatch fails closed");

            var wrongBinaryVersion = binaryManifest with
            {
                Components = [binaryComponent with { Version = "0.0.0.0" }]
            };
            var wrongVersion = await CreateVerifier(root, wrongBinaryVersion)
                .VerifyAsync(fullHash: false, CancellationToken.None);
            Check(wrongVersion.Artifacts.Single(item =>
                    item.ComponentId == "aether-maintenance-host").Result == AetherIntegrityResult.VersionMismatch,
                "a maintenance-host file-version mismatch fails closed");

            var wrongPublisher = binaryManifest with
            {
                Components = [binaryComponent with { Publisher = "Unexpected Publisher" }]
            };
            var publisherRejected = await CreateVerifier(root, wrongPublisher)
                .VerifyAsync(fullHash: false, CancellationToken.None);
            Check(publisherRejected.Artifacts.Single(item =>
                    item.ComponentId == "active-component-manifest").Result ==
                AetherIntegrityResult.ManifestMismatch,
                "a maintenance-host publisher mismatch invalidates the pinned manifest contract");

            var missingSignature = binaryManifest with { SignatureRequired = true };
            var signatureRejected = await CreateVerifier(root, missingSignature)
                .VerifyAsync(fullHash: false, CancellationToken.None);
            Check(signatureRejected.Artifacts.Single(item =>
                    item.ComponentId == "active-component-manifest").Result ==
                AetherIntegrityResult.ManifestMismatch,
                "a required but unavailable release signature fails closed");

            var noReleaseFallback = binaryManifest with
            {
                ReleaseChannel = "stable",
                TrustMode = "SIGNED_RELEASE_TRUST",
                SignatureRequired = true
            };
            var releaseRejected = await CreateVerifier(root, noReleaseFallback)
                .VerifyAsync(fullHash: false, CancellationToken.None);
            Check(releaseRejected.Artifacts.Single(item =>
                    item.ComponentId == "active-component-manifest").Result ==
                AetherIntegrityResult.ManifestMismatch,
                "release trust never falls back to the development hash pin");

            var freshHashCalls = 0;
            var freshVerifier = CreateVerifier(root, binaryManifest, async (path, token) =>
            {
                Interlocked.Increment(ref freshHashCalls);
                await using var stream = File.OpenRead(path);
                return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
            });
            var hostId = new HashSet<string>(StringComparer.Ordinal) { "aether-maintenance-host" };
            await freshVerifier.VerifyAsync(false, CancellationToken.None, hostId);
            await freshVerifier.VerifyAsync(false, CancellationToken.None, hostId);
            Check(freshHashCalls == 2,
                "host trust hashes bypass the metadata cache before every elevation attempt");

            await VerifyProductManifestTrustAsync();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        return _checks;
    }

    private static async Task VerifyProductManifestTrustAsync()
    {
        const string historicalSharedAssemblySha256 =
            "ef84e16114a80b226206e5c3c1b712e0ff9084f6a5120ab001ffeaf38cd34117";
        const string historicalManifestSha256 =
            "f4d9f1031b50aaa3a8bef74b495c3fe2afa3a04431487c7ad05141e201685440";

        var repositoryRoot = FindRepositoryRoot();
        var sourceServiceDirectory = Path.Combine(repositoryRoot, "src",
            "AetherMaintenanceService", "bin", "Release", "net10.0-windows", "win-x64");
        var productRoot = Path.Combine(Path.GetTempPath(),
            "AetherProductManifestTrust-" + Guid.NewGuid().ToString("N"));
        var serviceDirectory = Path.Combine(productRoot,
            SharedMaintenanceIdentity.ServiceDirectory);
        var aetherDirectory = Path.Combine(productRoot, "Aether");
        Directory.CreateDirectory(serviceDirectory);
        Directory.CreateDirectory(aetherDirectory);

        try
        {
            var manifestBytes = await File.ReadAllBytesAsync(Path.Combine(repositoryRoot,
                "config", "aether-component-manifest.json")).ConfigureAwait(false);
            var manifestHash = Sha256(manifestBytes);
            Check(manifestHash == AetherIntegrityVerifier.TrustedManifestSha256 &&
                manifestHash == MaintenanceIdentity.TrustedManifestSha256,
                "production integrity and maintenance-service anchors match the active manifest bytes");

            var componentManifest = JsonSerializer.Deserialize<AetherComponentManifest>(
                manifestBytes, JsonOptions)
                ?? throw new InvalidDataException("Production component manifest is empty.");
            var sourceFiles = Directory.EnumerateFiles(sourceServiceDirectory, "*",
                SearchOption.AllDirectories).OrderBy(path => path, StringComparer.OrdinalIgnoreCase);
            var programFiles = new List<AetherMaintenanceProgramFile>();
            foreach (var sourcePath in sourceFiles)
            {
                var relativePath = Path.GetRelativePath(sourceServiceDirectory, sourcePath);
                var destinationPath = Path.Combine(serviceDirectory, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                File.Copy(sourcePath, destinationPath);
                var info = new FileInfo(destinationPath);
                programFiles.Add(new("AetherMaintenanceService/" +
                    relativePath.Replace('\\', '/'), info.Length,
                    await HashFileAsync(destinationPath).ConfigureAwait(false), true,
                    SharedMaintenanceIdentity.ComponentId));
            }

            var serviceExecutablePath = Path.Combine(serviceDirectory,
                SharedMaintenanceIdentity.ExecutableName);
            var serviceVersion = FileVersionInfo.GetVersionInfo(serviceExecutablePath);
            var programManifest = new AetherMaintenanceProgramManifest(1,
                SharedMaintenanceIdentity.ProductId, componentManifest.ProductVersion,
                serviceVersion.FileVersion
                    ?? throw new InvalidDataException("Maintenance service file version is unavailable."),
                "win-x64", manifestHash, programFiles.ToArray(), DateTimeOffset.UtcNow);
            await File.WriteAllBytesAsync(Path.Combine(aetherDirectory,
                    "component-manifest.json"), manifestBytes).ConfigureAwait(false);
            await File.WriteAllBytesAsync(Path.Combine(aetherDirectory,
                    "program-files-manifest.json"),
                JsonSerializer.SerializeToUtf8Bytes(programManifest, JsonOptions))
                .ConfigureAwait(false);
            File.Copy(Path.Combine(serviceDirectory, "AetherOperations.Shared.dll"),
                Path.Combine(productRoot, "AetherOperations.Shared.dll"));

            var settingsPath = Path.Combine(productRoot, "settings.json");
            var currentSnapshot = await new AetherIntegrityVerifier(productRoot,
                    Path.Combine(aetherDirectory, "component-manifest.json"),
                    AetherIntegrityVerifier.TrustedManifestSha256, settingsPath: settingsPath)
                .VerifyAsync(fullHash: true, CancellationToken.None).ConfigureAwait(false);
            Check(currentSnapshot.Artifacts.Single(item =>
                    item.ComponentId == "active-component-manifest").Result ==
                AetherIntegrityResult.Verified &&
                currentSnapshot.Artifacts.Single(item =>
                    item.ComponentId == SharedMaintenanceIdentity.ComponentId).Result ==
                AetherIntegrityResult.Verified,
                "integrity verifier accepts the current manifest and verified maintenance service");
            await AetherMaintenanceCallerVerifier.VerifyServiceWorkerAsync(serviceExecutablePath,
                CancellationToken.None).ConfigureAwait(false);
            Check(true, "maintenance caller verifier accepts the current manifest and service files");

            var wrongPinSnapshot = await new AetherIntegrityVerifier(productRoot,
                    Path.Combine(aetherDirectory, "component-manifest.json"), new string('0', 64),
                    settingsPath: settingsPath)
                .VerifyAsync(fullHash: false, CancellationToken.None).ConfigureAwait(false);
            Check(wrongPinSnapshot.Artifacts.Single().Result ==
                AetherIntegrityResult.ManifestMismatch,
                "integrity verifier rejects an incorrect compiled manifest pin");

            var currentSharedHash = componentManifest.Components.Single(component =>
                component.ComponentId == "aether-maintenance-shared-protocol").Sha256
                ?? throw new InvalidDataException("Shared protocol assembly hash is missing.");
            var historicalVersionBytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(manifestBytes)
                .Replace("\"productVersion\": \"0.9.0-beta.1\"",
                    "\"productVersion\": \"0.8.0-beta.1\"", StringComparison.Ordinal)
                .Replace("\"version\": \"0.9.0.1\"",
                    "\"version\": \"0.8.0.1\"", StringComparison.Ordinal));
            var oldManifestBytes = ReplaceSingle(historicalVersionBytes, currentSharedHash,
                historicalSharedAssemblySha256);
            foreach (var (componentId, historicalHash) in new[]
            {
                ("aether-maintenance-host",
                    "dd59d0960c8c27e6c938ae554f24c5b7647942479948f3312d1c4355019fddd9"),
                ("aether-maintenance-host-entry",
                    "ae84c4b242acef9b49179825ca51cd0352e86d95afc4cb796d801085c9f9d201"),
                ("aether-maintenance-host-deps",
                    "53b5b51103d241d447d09f30ac02ea7a96e6ff4064193cbd72870e0ed2b34ffa")
            })
            {
                var currentHash = componentManifest.Components.Single(component =>
                    component.ComponentId == componentId).Sha256
                    ?? throw new InvalidDataException("Historical fixture component pin is missing.");
                oldManifestBytes = ReplaceSingle(oldManifestBytes, currentHash, historicalHash);
            }
            var oldManifestText = Encoding.UTF8.GetString(oldManifestBytes);
            foreach (var (source, currentLength, currentHash, historicalLength, historicalHash) in new[]
            {
                ("Nemotron/candidate-lock.json", "519",
                    "f132feb7cd5b2ec7d67bce9058fd93a6c79bdbd56ccf9ac279391364e8f22942",
                    "3062", "03c9303d25e95d139faf14eacd15662cf07a12798b176ff8efd46aa40186eeec"),
                ("Nemotron/runtime-manifest.json", "9515",
                    "5a68699faaf3318b101f12fc23d437b6fd6a3b0c0af3a01124b838cc5c753aad",
                    "null", "e2a715f83bd1b749f9140aaa946828006ff66db8904147d2afd55f3c1ade5318")
            })
            {
                var current = $"\"source\": \"{source}\",\r\n      \"byteLength\": {currentLength},\r\n      \"sha256\": \"{currentHash}\"";
                var historical = $"\"source\": \"{source}\",\r\n      \"byteLength\": {historicalLength},\r\n      \"sha256\": \"{historicalHash}\"";
                var offset = oldManifestText.IndexOf(current, StringComparison.Ordinal);
                if (offset < 0 || oldManifestText.IndexOf(current, offset + current.Length, StringComparison.Ordinal) >= 0)
                    throw new InvalidDataException("Historical runtime fixture entry is missing or duplicated.");
                oldManifestText = oldManifestText.Remove(offset, current.Length).Insert(offset, historical);
            }
            oldManifestBytes = Encoding.UTF8.GetBytes(oldManifestText);
            Check(Sha256(oldManifestBytes) == historicalManifestSha256,
                "the historical pre-repin manifest is reconstructed exactly");
            await File.WriteAllBytesAsync(Path.Combine(aetherDirectory, "component-manifest.json"),
                oldManifestBytes).ConfigureAwait(false);
            var oldSnapshot = await new AetherIntegrityVerifier(productRoot,
                    Path.Combine(aetherDirectory, "component-manifest.json"),
                    AetherIntegrityVerifier.TrustedManifestSha256, settingsPath: settingsPath)
                .VerifyAsync(fullHash: false, CancellationToken.None).ConfigureAwait(false);
            Check(oldSnapshot.Artifacts.Single().Result == AetherIntegrityResult.ManifestMismatch &&
                await CallerRejectsManifestAsync(serviceExecutablePath,
                    "MAINTENANCE_COMPONENT_MANIFEST_PIN_MISMATCH").ConfigureAwait(false),
                "both trust paths reject the historical pre-repin manifest");

            var tamperedManifestBytes = manifestBytes.ToArray();
            tamperedManifestBytes[^1] = tamperedManifestBytes[^1] == (byte)'\n'
                ? (byte)' ' : (byte)(tamperedManifestBytes[^1] ^ 1);
            await File.WriteAllBytesAsync(Path.Combine(aetherDirectory, "component-manifest.json"),
                tamperedManifestBytes).ConfigureAwait(false);
            var tamperedSnapshot = await new AetherIntegrityVerifier(productRoot,
                    Path.Combine(aetherDirectory, "component-manifest.json"),
                    AetherIntegrityVerifier.TrustedManifestSha256, settingsPath: settingsPath)
                .VerifyAsync(fullHash: false, CancellationToken.None).ConfigureAwait(false);
            Check(tamperedSnapshot.Artifacts.Single().Result == AetherIntegrityResult.ManifestMismatch &&
                await CallerRejectsManifestAsync(serviceExecutablePath,
                    "MAINTENANCE_COMPONENT_MANIFEST_PIN_MISMATCH").ConfigureAwait(false),
                "both trust paths reject a tampered manifest");

            await File.WriteAllBytesAsync(Path.Combine(aetherDirectory, "component-manifest.json"),
                manifestBytes).ConfigureAwait(false);
            var sharedAssemblyPath = Path.Combine(serviceDirectory, "AetherOperations.Shared.dll");
            var sharedAssemblyBytes = await File.ReadAllBytesAsync(sharedAssemblyPath)
                .ConfigureAwait(false);
            sharedAssemblyBytes[^1] ^= 1;
            await File.WriteAllBytesAsync(sharedAssemblyPath, sharedAssemblyBytes)
                .ConfigureAwait(false);
            var sharedMismatchSnapshot = await new AetherIntegrityVerifier(productRoot,
                    Path.Combine(aetherDirectory, "component-manifest.json"),
                    AetherIntegrityVerifier.TrustedManifestSha256, settingsPath: settingsPath)
                .VerifyAsync(fullHash: true, CancellationToken.None).ConfigureAwait(false);
            Check(sharedMismatchSnapshot.Artifacts.Single(item =>
                    item.ComponentId == SharedMaintenanceIdentity.ComponentId).Result ==
                AetherIntegrityResult.HashMismatch &&
                await CallerRejectsManifestAsync(serviceExecutablePath,
                    "MAINTENANCE_SERVICE_COMPONENT_HASH_MISMATCH").ConfigureAwait(false),
                "both trust paths reject a maintenance-service Shared assembly hash mismatch");
        }
        finally
        {
            if (Directory.Exists(productRoot)) Directory.Delete(productRoot, recursive: true);
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "global.json")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Repository root was not found from the test output path.");
    }

    private static async Task<bool> CallerRejectsManifestAsync(string executablePath,
        string expectedError)
    {
        try
        {
            await AetherMaintenanceCallerVerifier.VerifyServiceWorkerAsync(executablePath,
                CancellationToken.None).ConfigureAwait(false);
            return false;
        }
        catch (InvalidDataException ex) when (ex.Message == expectedError)
        {
            return true;
        }
    }

    private static byte[] ReplaceSingle(byte[] source, string search, string replacement)
    {
        var searchBytes = Encoding.ASCII.GetBytes(search);
        var replacementBytes = Encoding.ASCII.GetBytes(replacement);
        if (searchBytes.Length != replacementBytes.Length)
            throw new InvalidOperationException("Trust fixture replacement changes the manifest length.");
        var match = -1;
        for (var index = 0; index <= source.Length - searchBytes.Length; index++)
        {
            if (!source.AsSpan(index, searchBytes.Length).SequenceEqual(searchBytes))
                continue;
            if (match >= 0)
                throw new InvalidOperationException("Trust fixture pin is not unique.");
            match = index;
        }
        if (match < 0)
            throw new InvalidOperationException("Trust fixture pin was not found.");
        var result = source.ToArray();
        replacementBytes.CopyTo(result.AsSpan(match));
        return result;
    }

    private static AetherComponentManifest CreateManifest(string source, string contents, bool largeFile)
    {
        var component = new AetherComponentManifestEntry(
            "fixture-core", null, "AnyCPU", true, "AppRelative", source,
            largeFile ? null : EncodingBytes(contents), Sha256(contents), null, false, null,
            "Application", "User", [], "PinnedReplacement", "RestorePreviousManifest",
            "RemoveOnlyWithVerifiedProductUninstall", largeFile);
        return new(1, "test", "x64", "local-development",
            "HASH_PINNED_DEVELOPMENT_TRUST", DateTimeOffset.UnixEpoch, false, "AETHER tests",
            [component]);
    }

    private static AetherIntegrityVerifier CreateVerifier(string root,
        AetherComponentManifest manifest,
        Func<string, CancellationToken, Task<string>>? hashFile = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ManifestPath(root))!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        File.WriteAllBytes(ManifestPath(root), bytes);
        return new(root, ManifestPath(root), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            hashFile: hashFile);
    }

    private static string ManifestPath(string root) =>
        Path.Combine(root, "Aether", "component-manifest.json");

    private static long EncodingBytes(string value) => System.Text.Encoding.UTF8.GetByteCount(value);

    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Sha256(byte[] value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private static async Task<string> HashFileAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
    }
}
