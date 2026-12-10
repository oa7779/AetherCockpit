using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using AetherOperations.Intelligence;

internal static partial class PhiModelDecisionBenchmark
{
    private sealed record QwenBlobEvidence(string Role, long ExpectedSize, long ActualSize,
        string ExpectedSha256, string ActualSha256);

    private static async Task<ImmutableArray<QwenBlobEvidence>> CommitPinnedPartialAsync(
        QwenCandidate candidate, byte[] manifest, string storeRoot, Action beforeCommit,
        CancellationToken token)
    {
        ValidatePinnedManifest(candidate, manifest);
        var staging = storeRoot + ".partial";
        var models = Path.Combine(staging, "models");
        var blobs = Path.Combine(models, "blobs");
        if (Path.GetFileName(storeRoot) != candidate.StoreRootName ||
            Directory.Exists(storeRoot) || File.Exists(storeRoot) || !Directory.Exists(blobs))
            throw new InvalidDataException("A fresh final store and an existing partial store are required.");
        EnsureNoReparsePoints(Path.Combine(blobs, ".reparse-check"));
        if (!Directory.EnumerateFileSystemEntries(staging).SequenceEqual([models], StringComparer.OrdinalIgnoreCase) ||
            !Directory.EnumerateFileSystemEntries(models).SequenceEqual([blobs], StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The partial store has unexpected files or directories.");
        var expected = candidate.Layers.Add(new("config", "application/vnd.docker.container.image.v1+json",
            candidate.ConfigDigest, candidate.ConfigSize));
        var expectedPaths = expected.Select(layer => Path.Combine(blobs, "sha256-" + layer.Digest))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!expectedPaths.SetEquals(Directory.EnumerateFileSystemEntries(blobs)))
            throw new InvalidDataException("The partial store does not contain exactly the pinned blobs.");

        var openBlobs = new List<FileStream>();
        try
        {
            var evidence = ImmutableArray.CreateBuilder<QwenBlobEvidence>();
            foreach (var layer in expected)
            {
                var path = Path.Combine(blobs, "sha256-" + layer.Digest);
                EnsureNoReparsePoints(path);
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
                openBlobs.Add(stream);
                var actualSize = stream.Length;
                var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)).ToLowerInvariant();
                evidence.Add(new(layer.Role, layer.Size, actualSize, layer.Digest, digest));
                if (actualSize != layer.Size || !string.Equals(digest, layer.Digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("QWEN3.5 4B PINNED DOWNLOAD INCOMPLETE: " + layer.Role);
            }
            if (evidence.Sum(item => item.ActualSize) != candidate.PackageBytes)
                throw new InvalidDataException("Pinned package size mismatch.");
            ValidatePinnedMetadata(candidate, models);
            beforeCommit();
            if (Directory.Exists(storeRoot) || File.Exists(storeRoot))
                throw new InvalidDataException("The final store appeared before commit.");

            var index = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 2,
                mediaType = Qwen35ManifestListMediaType,
                manifests = new[] { new {
                    mediaType = Qwen35ModelManifestMediaType, digest = "sha256:" + candidate.ManifestDigest,
                    runner = "llamacpp", format = "gguf"
                } }
            });
            var indexDigest = HashBytes(index);
            await File.WriteAllBytesAsync(Path.Combine(blobs, "sha256-" + candidate.ManifestDigest), manifest, token).ConfigureAwait(false);
            await File.WriteAllBytesAsync(Path.Combine(blobs, "sha256-" + indexDigest), index, token).ConfigureAwait(false);
            var indexPath = Path.Combine(models, "manifests-v2", "ollama.com", "library", "qwen3.5", candidate.RegistryTag);
            var manifestPath = Path.Combine(models, "manifests", "registry.ollama.ai", "library", "qwen3.5", candidate.RegistryTag);
            Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
            await File.WriteAllBytesAsync(indexPath, index, token).ConfigureAwait(false);
            await File.WriteAllBytesAsync(manifestPath, manifest, token).ConfigureAwait(false);
            if (candidate != _qwenCandidate || !VerifyQwenLocalStore(models, out var verification) ||
                verification is null)
                throw new InvalidDataException("The recovered store failed the existing Qwen verifier.");
            WriteJsonAtomically(Path.Combine(staging, AetherLocalAiStoreContract.OwnershipFileName), new
            {
                schema = 1, modelStorePath = Path.Combine(storeRoot, "models"),
                models = new[] { new { modelId = candidate.ModelId, digest = candidate.ManifestDigest } }
            });
            beforeCommit();
            token.ThrowIfCancellationRequested();
            foreach (var stream in openBlobs) await stream.DisposeAsync().ConfigureAwait(false);
            openBlobs.Clear();
            Directory.Move(staging, storeRoot);
            if (!VerifyQwenLocalStore(Path.Combine(storeRoot, "models"), out var finalVerification) ||
                finalVerification is null)
                throw new InvalidDataException("The committed store failed final verification.");
            WriteJsonAtomically(Path.Combine(storeRoot, candidate.ReportPrefix + "-store-qualified.json"), new
            {
                schema = 1, candidateId = candidate.CandidateId, manifestDigest = candidate.ManifestDigest,
                status = "Verified", verifiedAtUtc = DateTimeOffset.UtcNow, recovery = "offline-partial-verification"
            });
            return evidence.ToImmutable();
        }
        finally
        {
            foreach (var stream in openBlobs) await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static async Task<int> RunQwen4BOfflinePartialCommitAsync(string reportPath)
    {
        var candidate = _qwenCandidate;
        if (candidate != Qwen4B) throw new InvalidOperationException("The selected candidate is not Qwen 4B.");
        ValidateOutputPath(reportPath);
        var acceptanceRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AETHER", "LocalAI.Acceptance");
        var storeRoot = Path.Combine(acceptanceRoot, candidate.StoreRootName);
        var reportRoot = Path.GetDirectoryName(Path.GetFullPath(reportPath)) ??
            throw new ArgumentException("Store qualification report parent is missing.", nameof(reportPath));
        if (!string.Equals(Path.GetDirectoryName(reportRoot), acceptanceRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(reportRoot).StartsWith("qwen35-4b-store-qualification-", StringComparison.Ordinal) ||
            Directory.Exists(reportRoot))
            throw new InvalidOperationException("A new isolated store qualification report root is required.");
        var marker = Path.Combine(acceptanceRoot, candidate.PullMarkerName);
        EnsureNoReparsePoints(marker);
        using (var document = JsonDocument.Parse(File.ReadAllBytes(marker)))
        {
            var root = document.RootElement;
            if (root.GetProperty("ModelId").GetString() != candidate.ModelId ||
                root.GetProperty("ManifestDigest").GetString() != candidate.ManifestDigest)
                throw new InvalidDataException("The historical one-shot marker does not identify this candidate.");
        }
        var started = DateTimeOffset.UtcNow;
        void CheckProcesses() => EnsureQwenNoExternalOllamaOrAetherRuntime(
            new Uri("http://127.0.0.1:11435/"), reportRoot);
        try
        {
            CheckProcesses();
            var evidence = await CommitPinnedPartialAsync(candidate, PreviouslyPinnedQwen4BManifest(),
                storeRoot, CheckProcesses, CancellationToken.None).ConfigureAwait(false);
            var owner = Path.Combine(storeRoot, AetherLocalAiStoreContract.OwnershipFileName);
            WriteJsonAtomically(reportPath, new
            {
                status = "QWEN3.5 4B STORE QUALIFIED", candidate, startedAt = started,
                completedAt = DateTimeOffset.UtcNow, originalDownloadRunId = "qwen35-4b-download-20261122-53d0c834",
                originalPullMarker = marker,
                originalFailure = "Download completed to partial store; qualification failed before commit because of an Acceptance validator defect.",
                validatorDefect = "Acceptance validator rejected the parameter-layer LF",
                offlineValidatorFixed = true, offlineReverified = true, secondDownload = false,
                additionalNetworkTransfer = false, storeRoot, modelStore = Path.Combine(storeRoot, "models"),
                storeIdentity = HashFile(owner), storeCreatedAtUtc = Directory.GetCreationTimeUtc(storeRoot),
                manifestSize = candidate.ManifestSize, manifestDigest = candidate.ManifestDigest, blobs = evidence
            });
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or
            UnauthorizedAccessException or JsonException)
        {
            var status = Directory.Exists(storeRoot)
                ? "QWEN3.5 4B STORE COMMIT OR REPORT FAILED"
                : ex is InvalidDataException
                    ? "QWEN3.5 4B PINNED DOWNLOAD INCOMPLETE"
                    : "QWEN3.5 4B STORE QUALIFICATION FAILED";
            WriteJsonAtomically(reportPath, new
            {
                status, candidateId = candidate.CandidateId,
                startedAt = started, completedAt = DateTimeOffset.UtcNow, failure = DescribeFailure(ex),
                originalPullMarker = marker, secondDownload = false, additionalNetworkTransfer = false,
                storeRoot, partialRoot = storeRoot + ".partial"
            });
            Console.Error.WriteLine(status + ": " + DescribeFailure(ex));
            return 1;
        }
    }
}
