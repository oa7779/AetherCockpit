using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static partial class PhiModelDecisionBenchmark
{
    public static async Task<int> RunQwenPinnedDownloadTestsAsync()
    {
        var assertions = 0;
        void Check(bool value, string message)
        {
            assertions++;
            if (!value) throw new InvalidOperationException(message);
        }
        void Reject(Action action, string message)
        {
            try { action(); }
            catch (InvalidDataException) { Check(true, message); return; }
            throw new InvalidOperationException(message);
        }
        Check(Qwen2B.ModelId == "qwen3.5:2b" &&
            Qwen2B.ManifestDigest == "0689d44085e06d165161a8a9a1731344278cfb5aade63a3c3dbdb48ab54b130a" &&
            Qwen2B.PackageBytes == 2683396812, "2B identity changed.");
        Check(Qwen4B.ModelId == "qwen3.5:4b" && Qwen4B.Architecture == "qwen35" &&
            Qwen4B.ParameterClass == "4.2B" && Qwen4B.Quantization == "Q4_K_M" &&
            Qwen4B.PackageBytes == Qwen4B.ConfigSize + Qwen4B.Layers.Sum(layer => layer.Size) &&
            Qwen4B.Layer("parameters").Digest == Qwen2B.Layer("parameters").Digest,
            "4B candidate or shared parameter layer is invalid.");
        var known4BManifest = PreviouslyPinnedQwen4BManifest();
        ValidatePinnedManifest(Qwen4B, known4BManifest);
        Check(true, "Previously recorded official 4B manifest was rejected.");

        var temporary = Path.Combine(Path.GetTempPath(), "AetherQwenPinned-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            int number = 0;
            (QwenCandidate Candidate, byte[] Manifest, Dictionary<string, byte[]> Blobs, string Root) Fixture(
                string architecture = "qwen35", string quantization = "Q4_K_M", string license = "Apache License Version 2.0")
            {
                var blobs = new Dictionary<string, byte[]>();
                QwenLayer Make(string role, string mediaType, string content)
                {
                    var bytes = Encoding.UTF8.GetBytes(content);
                    var digest = HashBytes(bytes);
                    blobs.Add(digest, bytes);
                    return new(role, mediaType, digest, bytes.Length);
                }
                var config = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    model_format = "gguf", model_family = architecture, model_type = "4.2B",
                    file_type = quantization
                }));
                var configDigest = HashBytes(config);
                blobs.Add(configDigest, config);
                var layers = ImmutableArray.Create(
                    Make("projector", "application/vnd.ollama.image.projector", "projector"),
                    Make("model", "application/vnd.ollama.image.model", "model"),
                    Make("template", "application/vnd.ollama.image.template", "{{ .Prompt }}"),
                    Make("license", "application/vnd.ollama.image.license", license),
                    Make("parameters", "application/vnd.ollama.image.params",
                        """{"presence_penalty":1.5,"temperature":1,"top_k":20,"top_p":0.95}""" + "\n"));
                var manifest = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schemaVersion = 2, mediaType = Qwen35ModelManifestMediaType, runner = "llamacpp", format = "gguf",
                    config = new { mediaType = "application/vnd.docker.container.image.v1+json",
                        digest = "sha256:" + configDigest, size = config.Length },
                    layers = layers.Select(layer => new { mediaType = layer.MediaType,
                        digest = "sha256:" + layer.Digest, size = layer.Size }).ToArray()
                });
                var name = "fixture-" + ++number;
                var candidate = Qwen4B with
                {
                    StoreRootName = name, ConfigDigest = configDigest, ConfigSize = config.Length,
                    Layers = layers, PackageBytes = config.Length + layers.Sum(layer => layer.Size),
                    ManifestDigest = HashBytes(manifest), ManifestSize = manifest.Length
                };
                return (candidate, manifest, blobs, Path.Combine(temporary, name));
            }

            var good = Fixture();
            ValidatePinnedManifest(good.Candidate, good.Manifest);
            Check(true, "Valid candidate rejected.");
            Reject(() => ValidatePinnedManifest(good.Candidate with { ManifestDigest = new string('0', 64) }, good.Manifest),
                "Wrong digest was accepted.");
            Reject(() => ValidatePinnedManifest(good.Candidate, [.. good.Manifest, 32]),
                "A mutated tag manifest was accepted.");
            foreach (var key in new[] { "digest", "size", "mediaType" })
            {
                var changed = JsonNode.Parse(good.Manifest)!.AsObject();
                var first = changed["layers"]!.AsArray()[0]!.AsObject();
                first[key] = key switch { "digest" => "sha256:" + new string('0', 64),
                    "size" => JsonValue.Create(999), _ => "invalid/type" };
                var bytes = Encoding.UTF8.GetBytes(changed.ToJsonString());
                var altered = good.Candidate with { ManifestDigest = HashBytes(bytes), ManifestSize = bytes.Length };
                Reject(() => ValidatePinnedManifest(altered, bytes), "Invalid layer " + key + " was accepted.");
            }

            async Task Exercise((QwenCandidate Candidate, byte[] Manifest, Dictionary<string, byte[]> Blobs, string Root) fixture,
                string mode, bool success)
            {
                var opened = 0;
                var previousCandidate = _qwenCandidate;
                try
                {
                    _qwenCandidate = fixture.Candidate;
                    await DownloadPinnedStoreAsync(fixture.Candidate, fixture.Manifest, fixture.Root,
                        (layer, _) =>
                        {
                            Check(!Directory.Exists(fixture.Root), "Partial store was visible before commit.");
                            opened++;
                            if (mode == "incomplete" && opened == 2) throw new IOException("Synthetic interrupted download.");
                            var bytes = fixture.Blobs[layer.Digest];
                            if (mode == "corrupt" && opened == 1) bytes = [.. bytes[..^1], (byte)'!'];
                            return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
                        }, CancellationToken.None,
                        mode == "tag-mutated" ? _ => Task.FromException(
                            new InvalidDataException("CANDIDATE IDENTITY MISMATCH")) : null).ConfigureAwait(false);
                    if (!success) throw new InvalidOperationException("Invalid download succeeded: " + mode);
                }
                catch (Exception ex) when (!success && ex is IOException or InvalidDataException)
                {
                    Check(!Directory.Exists(fixture.Root), "Failed download committed a store.");
                    return;
                }
                finally { _qwenCandidate = previousCandidate; }
                Check(Directory.Exists(fixture.Root) &&
                    !Directory.Exists(fixture.Root + ".partial"), "Valid store was not atomically committed.");
                using var owner = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixture.Root,
                    AetherOperations.Intelligence.AetherLocalAiStoreContract.OwnershipFileName)));
                Check(owner.RootElement.GetProperty("modelStorePath").GetString() == Path.Combine(fixture.Root, "models") &&
                    owner.RootElement.GetProperty("models")[0].GetProperty("digest").GetString() == fixture.Candidate.ManifestDigest,
                    "Committed ownership does not match the candidate.");
            }
            await Exercise(good, "success", true).ConfigureAwait(false);
            await Exercise(Fixture(), "corrupt", false).ConfigureAwait(false);
            await Exercise(Fixture(), "incomplete", false).ConfigureAwait(false);
            await Exercise(Fixture(), "tag-mutated", false).ConfigureAwait(false);
            await Exercise(Fixture(architecture: "wrong"), "architecture", false).ConfigureAwait(false);
            await Exercise(Fixture(quantization: "wrong"), "quantization", false).ConfigureAwait(false);
            await Exercise(Fixture(license: "wrong"), "license", false).ConfigureAwait(false);

            async Task Recover(string mode)
            {
                var fixture = mode == "metadata" ? Fixture(architecture: "wrong") : Fixture();
                var partial = fixture.Root + ".partial";
                var blobPath = Path.Combine(partial, "models", "blobs");
                Directory.CreateDirectory(blobPath);
                foreach (var (digest, content) in fixture.Blobs)
                    File.WriteAllBytes(Path.Combine(blobPath, "sha256-" + digest), content);
                var modelPath = Path.Combine(blobPath, "sha256-" + fixture.Candidate.Layer("model").Digest);
                if (mode == "digest") File.WriteAllText(modelPath, "MODEL");
                if (mode == "size") File.WriteAllText(modelPath, "corrupted");
                if (mode == "missing") File.Delete(modelPath);
                if (mode == "extra") File.WriteAllText(Path.Combine(blobPath, "unexpected"), "extra");
                var before = Directory.EnumerateFiles(blobPath)
                    .ToDictionary(path => path, path => HashFile(path));
                var previous = _qwenCandidate;
                _qwenCandidate = fixture.Candidate;
                try
                {
                    if (mode != "success")
                    {
                        try
                        {
                            await CommitPinnedPartialAsync(fixture.Candidate, fixture.Manifest, fixture.Root,
                                () => { }, CancellationToken.None).ConfigureAwait(false);
                            throw new InvalidOperationException("Corrupted staged blob was committed.");
                        }
                        catch (InvalidDataException)
                        {
                            Check(!Directory.Exists(fixture.Root) &&
                                Directory.EnumerateFileSystemEntries(partial).Count() == 1 &&
                                Directory.EnumerateFileSystemEntries(Path.Combine(partial, "models")).Count() == 1 &&
                                before.Count == Directory.EnumerateFiles(blobPath).Count() &&
                                Directory.EnumerateFiles(blobPath).All(path =>
                                    before.TryGetValue(path, out var hash) && hash == HashFile(path)),
                                "Failed verification modified or committed the partial store.");
                        }
                    }
                    else
                    {
                        var evidence = await CommitPinnedPartialAsync(fixture.Candidate, fixture.Manifest,
                            fixture.Root, () => { }, CancellationToken.None).ConfigureAwait(false);
                        var storedManifest = File.ReadAllBytes(Path.Combine(fixture.Root, "models", "manifests",
                            "registry.ollama.ai", "library", "qwen3.5", fixture.Candidate.RegistryTag));
                        Check(evidence.Length == fixture.Blobs.Count &&
                            evidence.All(item => item.ExpectedSize == item.ActualSize &&
                                item.ExpectedSha256 == item.ActualSha256) &&
                            fixture.Manifest.SequenceEqual(storedManifest),
                            "Recovered store did not preserve the exact manifest and blob identities.");
                        Check(!Directory.Exists(partial) && Directory.Exists(fixture.Root),
                            "Recovered store was not atomically committed.");
                    }
                }
                finally { _qwenCandidate = previous; }
            }
            foreach (var mode in new[] { "digest", "size", "missing", "extra", "metadata", "success" })
                await Recover(mode).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }
        return assertions;
    }
}
