using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AetherOperations.Intelligence;

internal static partial class PhiModelDecisionBenchmark
{
    private static byte[] PreviouslyPinnedQwen4BManifest() => Encoding.UTF8.GetBytes("""{"schemaVersion":2,"mediaType":"application/vnd.docker.distribution.manifest.v2+json","config":{"mediaType":"application/vnd.docker.container.image.v1+json","digest":"sha256:788a4d94bc3f431ac0cd067005be4b838a09330427962952420b05d10ecf84db","size":177},"layers":[{"mediaType":"application/vnd.ollama.image.projector","digest":"sha256:e56a899b1540860385465756dd308c84417410b94dbc1c380adffd20a921ca60","size":675569120,"from":"mmproj.gguf"},{"mediaType":"application/vnd.ollama.image.model","digest":"sha256:a9d0a3e1d8c91732a3812becd31f8d4a8ff57414903f226306069f0437e2ac50","size":2648593216,"from":"model.gguf"},{"mediaType":"application/vnd.ollama.image.template","digest":"sha256:b507b9c2f6ca642bffcd06665ea7c91f235fd32daeefdf875a0f938db05fb315","size":13},{"mediaType":"application/vnd.ollama.image.license","digest":"sha256:50cbab8a892c5f2993b8c7351a99182507472def3b1374558308605d99b86b32","size":11343},{"mediaType":"application/vnd.ollama.image.params","digest":"sha256:9371364b27a52acac9d87f88bd93c9db1174d8d6ec57f6888925cdc1788871ff","size":65}],"runner":"llamacpp","format":"gguf"}""");

    private static void ValidatePinnedManifest(QwenCandidate candidate, byte[] bytes)
    {
        if (bytes.Length != candidate.ManifestSize ||
            !HashBytes(bytes).Equals(candidate.ManifestDigest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CANDIDATE IDENTITY MISMATCH: Manifestgröße oder Digest.");
        using var manifest = JsonDocument.Parse(bytes);
        ValidateQwenManifestDocument(manifest.RootElement, candidate);
    }

    private static void ValidatePinnedMetadata(QwenCandidate candidate, string models)
    {
        string Blob(string digest) => Path.Combine(models, "blobs", "sha256-" + digest);
        using var config = JsonDocument.Parse(File.ReadAllBytes(Blob(candidate.ConfigDigest)));
        var root = config.RootElement;
        if (root.GetProperty("model_format").GetString() != "gguf" ||
            root.GetProperty("model_family").GetString() != candidate.Architecture ||
            root.GetProperty("model_type").GetString() != candidate.ParameterClass ||
            root.GetProperty("file_type").GetString() != candidate.Quantization)
            throw new InvalidDataException("CANDIDATE IDENTITY MISMATCH: Konfiguration.");
        if (candidate.LicenseIdentity != "Apache-2.0")
            throw new InvalidDataException("CANDIDATE IDENTITY MISMATCH: Lizenzidentität.");
        var license = File.ReadAllText(Blob(candidate.Layer("license").Digest), Encoding.UTF8);
        if (!license.Contains("Apache License", StringComparison.Ordinal) ||
            !license.Contains("Version 2.0", StringComparison.Ordinal))
            throw new InvalidDataException("CANDIDATE IDENTITY MISMATCH: Lizenzlayer.");
        if (File.ReadAllText(Blob(candidate.Layer("template").Digest), Encoding.UTF8) != "{{ .Prompt }}")
            throw new InvalidDataException("CANDIDATE IDENTITY MISMATCH: Template.");
        var expectedParameters = """{"presence_penalty":1.5,"temperature":1,"top_k":20,"top_p":0.95}""";
        if (File.ReadAllText(Blob(candidate.Layer("parameters").Digest), Encoding.UTF8).TrimEnd('\r', '\n') != expectedParameters)
            throw new InvalidDataException("CANDIDATE IDENTITY MISMATCH: Parameterlayer.");
    }

    private static async Task DownloadPinnedStoreAsync(QwenCandidate candidate, byte[] manifest,
        string storeRoot, Func<QwenLayer, CancellationToken, Task<Stream>> openBlob,
        CancellationToken token, Func<CancellationToken, Task>? verifyTagBeforeCommit = null)
    {
        ValidatePinnedManifest(candidate, manifest);
        var parent = Path.GetDirectoryName(Path.GetFullPath(storeRoot)) ??
            throw new ArgumentException("Store parent is missing.", nameof(storeRoot));
        if (Path.GetFileName(storeRoot) != candidate.StoreRootName ||
            Directory.Exists(storeRoot) || File.Exists(storeRoot))
            throw new InvalidOperationException("The pinned candidate requires its own new store.");
        EnsureNoReparsePoints(Path.Combine(parent, ".reparse-check"));
        var staging = Path.Combine(parent, candidate.StoreRootName + ".partial");
        if (Directory.Exists(staging) || File.Exists(staging))
            throw new InvalidOperationException("A previous incomplete download exists; no retry is permitted.");
        Directory.CreateDirectory(staging);
        EnsureNoReparsePoints(Path.Combine(staging, "check"));
        var models = Path.Combine(staging, "models");
        var blobs = Path.Combine(models, "blobs");
        Directory.CreateDirectory(blobs);
        EnsureNoReparsePoints(Path.Combine(blobs, "check"));
        var all = candidate.Layers.Add(new("config", "application/vnd.docker.container.image.v1+json",
            candidate.ConfigDigest, candidate.ConfigSize));
        foreach (var layer in all)
        {
            token.ThrowIfCancellationRequested();
            await using var input = await openBlob(layer, token).ConfigureAwait(false);
            var path = Path.Combine(blobs, "sha256-" + layer.Digest);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[131072];
            long length = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                length = checked(length + count);
                if (length > layer.Size)
                    throw new InvalidDataException("Pinned blob exceeds its declared size: " + layer.Role);
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            if (length != layer.Size ||
                !Convert.ToHexString(hash.GetHashAndReset()).Equals(layer.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Pinned blob has the wrong size or digest: " + layer.Role);
            await output.FlushAsync(token).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
        }
        ValidatePinnedMetadata(candidate, models);
        if (verifyTagBeforeCommit is not null)
            await verifyTagBeforeCommit(token).ConfigureAwait(false);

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
        var legacy = JsonNode.Parse(manifest)!.AsObject();
        var layers = legacy["layers"]!.AsArray();
        layers.Add(JsonSerializer.SerializeToNode(new { mediaType = Qwen35ManifestListMediaType,
            digest = "sha256:" + indexDigest, size = index.Length }));
        layers.Add(JsonSerializer.SerializeToNode(new { mediaType = Qwen35ModelManifestMediaType,
            digest = "sha256:" + candidate.ManifestDigest, size = manifest.Length }));
        var indexPath = Path.Combine(models, "manifests-v2", "ollama.com", "library", "qwen3.5", candidate.RegistryTag);
        var legacyPath = Path.Combine(models, "manifests", "registry.ollama.ai", "library", "qwen3.5", candidate.RegistryTag);
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
        await File.WriteAllBytesAsync(indexPath, index, token).ConfigureAwait(false);
        await File.WriteAllTextAsync(legacyPath, legacy.ToJsonString(), token).ConfigureAwait(false);
        if (candidate != _qwenCandidate || !VerifyQwenLocalStore(models, out var verification) ||
            verification is null)
            throw new InvalidDataException("Pinned store did not pass the existing Qwen store verifier.");
        WriteJsonAtomically(Path.Combine(staging, AetherLocalAiStoreContract.OwnershipFileName), new
        {
            schema = 1,
            modelStorePath = Path.Combine(storeRoot, "models"),
            models = new[] { new { modelId = candidate.ModelId, digest = candidate.ManifestDigest } }
        });
        WriteJsonAtomically(Path.Combine(staging, candidate.ReportPrefix + "-store-qualified.json"), new
        {
            schema = 1, candidateId = candidate.CandidateId, manifestDigest = candidate.ManifestDigest,
            status = "Verified", verifiedAtUtc = DateTimeOffset.UtcNow
        });
        token.ThrowIfCancellationRequested();
        Directory.Move(staging, storeRoot);
    }

    private sealed class OwnedBlobStream(Stream stream, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => stream.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => stream.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            stream.ReadAsync(buffer, token);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { stream.Dispose(); response.Dispose(); }
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            response.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6Multicast ||
            address.IsIPv6SiteLocal || address.Equals(IPAddress.IPv6Any)) return false;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (bytes[0] & 0xfe) != 0xfc;
        return bytes[0] != 0 && bytes[0] != 10 && bytes[0] != 127 && bytes[0] < 224 &&
            !(bytes[0] == 169 && bytes[1] == 254) &&
            !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
            !(bytes[0] == 192 && bytes[1] == 168) &&
            !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
    }

    private static async Task<Stream> OpenPinnedQwenBlobAsync(QwenCandidate candidate,
        QwenLayer layer, CancellationToken token)
    {
        var uri = new Uri($"https://registry.ollama.ai/v2/{candidate.RegistryRepository}/blobs/sha256:{layer.Digest}");
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) ||
                uri.IsLoopback || uri.Port != 443 ||
                (await Dns.GetHostAddressesAsync(uri.DnsSafeHost, token).ConfigureAwait(false))
                    .Any(address => !IsPublicAddress(address)))
                throw new InvalidDataException("Pinned blob redirect is not a public HTTPS endpoint.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var response = await Qwen35RegistryClient.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null || redirects == 5)
                    throw new InvalidDataException("Pinned blob redirect is missing or exceeds the limit.");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                continue;
            }
            try
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } length && length != layer.Size)
                    throw new InvalidDataException("Pinned blob content length differs from the manifest.");
                return new OwnedBlobStream(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), response);
            }
            catch { response.Dispose(); throw; }
        }
        throw new InvalidDataException("Pinned blob redirect limit exceeded.");
    }

    public static async Task<int> RunQwen4BPinnedDownloadAsync(string reportPath)
    {
        var started = DateTimeOffset.UtcNow;
        var candidate = _qwenCandidate;
        if (candidate != Qwen4B) throw new InvalidOperationException("The selected candidate is not Qwen 4B.");
        ValidateOutputPath(reportPath);
        var acceptanceRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AETHER", "LocalAI.Acceptance");
        var storeRoot = Path.Combine(acceptanceRoot, candidate.StoreRootName);
        var attemptRoot = Path.GetDirectoryName(Path.GetFullPath(reportPath)) ??
            throw new ArgumentException("Download report parent is missing.", nameof(reportPath));
        if (Path.GetDirectoryName(attemptRoot) != acceptanceRoot ||
            !Path.GetFileName(attemptRoot).StartsWith(candidate.ReportPrefix + "-download-", StringComparison.Ordinal) ||
            Directory.Exists(attemptRoot) || Directory.Exists(storeRoot) || Directory.Exists(storeRoot + ".partial") ||
            File.Exists(Path.Combine(acceptanceRoot, candidate.PullMarkerName)))
            throw new InvalidOperationException("A fresh isolated 4B download and store root are required.");
        EnsureNoReparsePoints(Path.Combine(acceptanceRoot, ".reparse-check"));
        EnsureQwenNoExternalOllamaOrAetherRuntime(new Uri("http://127.0.0.1:11435/"), attemptRoot);
        if (new DriveInfo(Path.GetPathRoot(storeRoot)!).AvailableFreeSpace < candidate.PackageBytes + (128L << 20))
            throw new IOException("Insufficient disk space for the pinned candidate.");
        var failure = (string?)null;
        var attempted = false;
        var verified = false;
        try
        {
            var manifest = await ReadAndValidateQwenRegistryManifestAsync(CancellationToken.None).ConfigureAwait(false);
            Directory.CreateDirectory(attemptRoot);
            using (var marker = new FileStream(Path.Combine(acceptanceRoot, candidate.PullMarkerName),
                       FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(marker, new { candidate.ModelId, candidate.ManifestDigest, startedAt = started });
                marker.Flush(flushToDisk: true);
            }
            attempted = true;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            await DownloadPinnedStoreAsync(candidate, manifest, storeRoot,
                (layer, token) => OpenPinnedQwenBlobAsync(candidate, layer, token), timeout.Token,
                async token => { _ = await ReadAndValidateQwenRegistryManifestAsync(token).ConfigureAwait(false); })
                .ConfigureAwait(false);
            verified = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or SocketException or
            InvalidOperationException or UnauthorizedAccessException or OperationCanceledException or JsonException)
        {
            failure = DescribeFailure(ex);
            Console.Error.WriteLine("QWEN3.5 4B PINNED DOWNLOAD BLOCKED: " + failure);
        }
        WriteJsonAtomically(reportPath, new
        {
            status = verified ? "QWEN3.5 4B STORE QUALIFIED" : "QWEN3.5 4B TECHNICALLY BLOCKED",
            candidate, startedAt = started, completedAt = DateTimeOffset.UtcNow, attempted, failure,
            storeRoot, partialRoot = storeRoot + ".partial",
            modelStore = Path.Combine(storeRoot, "models")
        });
        return verified ? 0 : 1;
    }
}
