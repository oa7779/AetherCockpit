using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;
using SystemCockpit.Services;

internal static partial class PhiModelDecisionBenchmark
{
    private const string MinistralCandidateId = "ministral-3-8b-instruct-2512-mistralai-q4-k-m";
    private const string MinistralModelId = "ministral-3-8b-instruct-2512";
    private const string MinistralStoreName = "ministral3-8b-q4km-65457cc28fafb221";
    private const string MinistralDownloadMarkerName = "ministral-3-8b-download-attempt.json";
    private const string MinistralSmokeMarkerName = "ministral-3-8b-smoke-attempt.json";
    private const string MinistralGoldenMarkerName = "ministral-3-8b-golden-attempt.json";
    private const string MinistralGoldenContinuationMarkerName = "ministral-3-8b-golden-continuation-attempt.json";
    private const string MinistralRuntimeAlias = "ministral-3-8b-instruct-2512";
    private const string MinistralRuntimeBuild = "b12631";
    private const string MinistralRuntimeCommit = "e300919cc704ddde3a8a8346a8714f57eeeee71b";
    private const string MinistralExpectedArchitecture = "mistral3";
    private const int MinistralExpectedFileType = 15;
    private const long MinistralExpectedBytes = 5198911904;
    private const string MinistralExpectedSha256 =
        "33e7a72cf5e6e2cfc2f2847075acc013d68bba023e35310cef86b5cf8fdca761";

    private sealed record MinistralCandidate(
        string CandidateId, string ModelName, string SourceRepository, string SourceRevision,
        string License, string GgufRepository, string GgufRevision, string FileName,
        long FileSize, string PublishedSha256, Uri DownloadUrl, string RuntimeBuild,
        string RuntimeCommit, string LockSha256, string LockPath);

    private sealed record GgufArrayInfo(uint ElementType, ulong Count);
    private sealed record MinistralGpuAllocation(
        long ModelWeightsBytes,
        long KvCacheBytes,
        long ComputeBufferBytes,
        long TotalResidentBytes);
    private sealed class ResourceContractProvider : IAetherInferenceProvider
    {
        internal int Calls { get; private set; }
        public FabricProviderInfo Info { get; } = new(1, "ministral-resource-contract",
            FabricProviderKind.Mock, FabricStatus.Ready, "Synthetic resource contract provider.");

        public Task<FabricResponse> InferAsync(FabricModel model, FabricRequest request,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(new FabricResponse(model.Id, "{}", 1, 1, 0, null, 0));
        }
    }

    private sealed record MinistralGgufMetadata(
        uint Version,
        ulong TensorCount,
        string Architecture,
        string Name,
        long? ParameterCount,
        long FileType,
        long BlockCount,
        long ContextLength,
        long EmbeddingLength,
        long AttentionHeadCount,
        long KvHeadCount,
        string TokenizerModel,
        int BosTokenId,
        int EosTokenId,
        string BosToken,
        string EosToken,
        int TokenCount,
        string? ThinkTokenId,
        string? EndThinkTokenId,
        int ChatTemplateCharacters,
        string ChatTemplateSha256,
        bool SystemPromptSupported,
        bool ContainsThinkingSwitch,
        ImmutableDictionary<string, int> TensorTypes,
        string FirstBlockTensor,
        string LastBlockTensor,
        int VisionTensorCount);

    private static MinistralCandidate ReadMinistralCandidateLock(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new InvalidDataException("MINISTRAL CANDIDATE LOCK INVALID: lock missing or path is not absolute.");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        var model = root.GetProperty("model");
        var gguf = root.GetProperty("gguf");
        var runtime = root.GetProperty("qualifiedRuntime");
        var publishedDigest = gguf.GetProperty("publishedDigest");
        var sampling = root.GetProperty("samplingBaseline").GetProperty("values");
        var digest = publishedDigest.GetProperty("value").GetString() ?? "";
        var expectedUrl = gguf.GetProperty("downloadUrl").GetString() ?? "";
        var expectedFile = gguf.GetProperty("fileName").GetString() ?? "";

        if (root.GetProperty("schemaVersion").GetInt32() != 1 ||
            root.GetProperty("candidateId").GetString() != MinistralCandidateId ||
            root.GetProperty("decision").GetString() != "MINISTRAL 3 8B DOWNLOAD READY" ||
            root.GetProperty("downloadState").GetString() != "NOT_DOWNLOADED" ||
            !root.GetProperty("requiresSeparateOneShotDownload").GetBoolean() ||
            model.GetProperty("modelName").GetString() != "Ministral 3 8B Instruct 2512" ||
            model.GetProperty("sourceOwner").GetString() != "mistralai" ||
            model.GetProperty("sourceRepository").GetString() != "mistralai/Ministral-3-8B-Instruct-2512" ||
            model.GetProperty("sourceRevision").GetString() != "dbbffa0e94ae56df366d47433d1d07ec036dc30d" ||
            model.GetProperty("sourceCommit").GetString() != "dbbffa0e94ae56df366d47433d1d07ec036dc30d" ||
            model.GetProperty("license").GetString() != "Apache-2.0" ||
            gguf.GetProperty("sourceOwner").GetString() != "mistralai" ||
            gguf.GetProperty("sourceRepository").GetString() != "mistralai/Ministral-3-8B-Instruct-2512-GGUF" ||
            gguf.GetProperty("revision").GetString() != "65457cc28fafb2210c8fb885a068b107e8d7fab3" ||
            gguf.GetProperty("sourceCommit").GetString() != "65457cc28fafb2210c8fb885a068b107e8d7fab3" ||
            gguf.GetProperty("quantization").GetString() != "Q4_K_M" ||
            expectedFile != "Ministral-3-8B-Instruct-2512-Q4_K_M.gguf" ||
            gguf.GetProperty("fileSizeBytes").GetInt64() != MinistralExpectedBytes ||
            publishedDigest.GetProperty("algorithm").GetString() != "SHA-256" ||
            !digest.Equals(MinistralExpectedSha256, StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(digest, "^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant) ||
            !gguf.GetProperty("textOnly").GetBoolean() ||
            !gguf.GetProperty("visionExcluded").GetBoolean() ||
            gguf.GetProperty("mmprojSelected").GetBoolean() ||
            runtime.GetProperty("qualifiedRuntimeBuild").GetString() != MinistralRuntimeBuild ||
            runtime.GetProperty("qualifiedRuntimeCommit").GetString() != MinistralRuntimeCommit ||
            runtime.GetProperty("platform").GetString() != "Windows x64" ||
            runtime.GetProperty("cuda").GetString() != "13.5" ||
            sampling.GetProperty("temperature").GetProperty("aetherValue").GetDouble() != 0 ||
            sampling.GetProperty("topK").GetProperty("aetherValue").GetInt32() != 20 ||
            sampling.GetProperty("presencePenalty").GetProperty("aetherValue").GetDouble() != 1.5)
            throw new InvalidDataException("MINISTRAL CANDIDATE LOCK INVALID: identity or runtime contract differs.");

        if (Path.GetFileName(expectedFile) != expectedFile ||
            !Uri.TryCreate(expectedUrl, UriKind.Absolute, out var downloadUrl) ||
            downloadUrl.Host != "huggingface.co" ||
            downloadUrl.Scheme != Uri.UriSchemeHttps || downloadUrl.UserInfo.Length != 0 ||
            downloadUrl.Query.Length != 0 || downloadUrl.Fragment.Length != 0 ||
            !downloadUrl.AbsolutePath.Contains(
                "/mistralai/Ministral-3-8B-Instruct-2512-GGUF/resolve/" +
                "65457cc28fafb2210c8fb885a068b107e8d7fab3/", StringComparison.Ordinal) ||
            !downloadUrl.AbsolutePath.EndsWith(expectedFile, StringComparison.Ordinal) ||
            !string.Equals(gguf.GetProperty("downloadUrlSource").GetString(),
                "Download link shown on the official pinned asset page", StringComparison.Ordinal))
            throw new InvalidDataException("MINISTRAL CANDIDATE LOCK INVALID: unsafe filename or download URL.");

        return new(MinistralCandidateId, model.GetProperty("modelName").GetString()!,
            model.GetProperty("sourceRepository").GetString()!, model.GetProperty("sourceRevision").GetString()!,
            model.GetProperty("license").GetString()!, gguf.GetProperty("sourceRepository").GetString()!,
            gguf.GetProperty("revision").GetString()!, expectedFile, MinistralExpectedBytes,
            MinistralExpectedSha256, downloadUrl, MinistralRuntimeBuild, MinistralRuntimeCommit,
            LlamaAcceptanceRuntime.HashFile(path), Path.GetFullPath(path));
    }

    private static FabricModel CreateMinistralModel(MinistralCandidate candidate, string? modelPath = null)
    {
        var model = new FabricModel(MinistralModelId, candidate.GgufRevision,
            "Ministral 3 8B Instruct 2512", "Q4_K_M", candidate.License,
            new Uri("https://huggingface.co/mistralai/Ministral-3-8B-Instruct-2512-GGUF"),
            candidate.PublishedSha256,
            ["de", "en", "fr", "es", "it", "pt", "nl", "zh", "ja", "ko", "ar"],
            262144, 8L << 30, 6L << 30, FabricTrust.OperatorApproved, true, true, true,
            "llama.cpp b12631", modelPath)
        {
            FallbackModelId = AetherModelRegistry.Fallback.Id
        };
        AetherModelRegistry.Validate(model);
        return model;
    }

    public static async Task<int> RunMinistralOfflineContractTestsAsync(string lockPath)
    {
        var candidate = ReadMinistralCandidateLock(lockPath);
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(
            Path.GetFullPath(Path.Combine("artifacts", "llama-cpp-b12631-cuda13.5-candidate-lock.json")));
        var assertions = await RunMinistralProviderContractsAsync(candidate).ConfigureAwait(false);
        var goldenCases = await RunMinistralGoldenHarnessContractsAsync(candidate).ConfigureAwait(false);
        var resourceAssertions = await RunMinistralResourceGuardContracts(candidate).ConfigureAwait(false);
        var storedModelAssertions = 0;
        var storedModelPath = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            MinistralStoreName, "models", candidate.FileName);
        if (File.Exists(storedModelPath))
        {
            if (new FileInfo(storedModelPath).Length != candidate.FileSize)
                throw new InvalidDataException("The existing Ministral store size differs from the candidate lock.");
            var storedMetadata = ReadAndValidateMinistralGguf(storedModelPath);
            if (EstimateMinistralKvCacheBytes(storedMetadata, MinistralGoldenContextTokens) !=
                    1088L * 1024 * 1024 || storedMetadata.VisionTensorCount != 0)
                throw new InvalidDataException("The stored text-only model metadata does not match the Reduced-Context resource estimate.");
            storedModelAssertions = 3;
        }
        Console.WriteLine($"PASS: Ministral candidate lock, adapter, sampling, stream, timeout, resources, stored-model metadata, and {goldenCases} synthetic Golden cases; assertions={assertions + resourceAssertions + storedModelAssertions}.");
        return 0;
    }

    private static async Task<int> RunMinistralResourceGuardContracts(MinistralCandidate candidate)
    {
        var model = CreateMinistralModel(candidate);
        var context = 8192;
        var kvBytes = EstimateMinistralKvCacheBytes(34, 8, 4096, 32, context);
        var modelWeights = 4662L * 1024 * 1024;
        var compute = 125L * 1024 * 1024;
        var now = DateTimeOffset.UtcNow;
        var target = TargetInventory.Create("Resource contract target",
            "resource-contract.invalid", TargetKind.LocalComputer, TransportKind.Simulated,
            simulated: true);
        var prompt = new AetherContextManager().Build("resource-contract", [target.Id], []);
        var request = new FabricRequest(1, Guid.NewGuid(), "assistant-report", "de",
            prompt, AetherPromptRegistry.HashFor("assistant-report", prompt),
            model.Id, context, 64, 60, DataClassification.Normal);
        var assertions = 0;

        FabricResourceDecision Check(FabricHardware hardware, FabricResourceEstimate estimate)
        {
            var governor = new AetherResourceGovernor(() => hardware);
            return governor.Check(model, request, 1, FabricMode.LocalOnly, estimate);
        }

        var loadEstimate = new FabricResourceEstimate(false, 0, model.RequiredRamBytes,
            modelWeights + kvBytes + compute, context, kvBytes, true, false,
            AetherResourceGovernor.DefaultRamSafetyReserveBytes,
            AetherResourceGovernor.DefaultVramSafetyReserveBytes);
        var sufficient = Check(new(now, 64L << 30, 48L << 30, "Synthetic CPU", 8,
            "Synthetic GPU", 16L << 30, 14L << 30, null, null, null, 0,
            "", "", "", "", "", now), loadEstimate);
        if (sufficient.ResourceDecision != "Allowed")
            throw new InvalidOperationException("Unloaded model with sufficient total resources was blocked.");
        assertions++;

        var requiredLoadVram = sufficient.RequiredTotalVramBytes;
        var insufficientLoad = loadEstimate with { AdditionalRequiredRamBytes = 0 };
        try
        {
            _ = Check(new(now, 64L << 30, 48L << 30, "Synthetic CPU", 8,
                "Synthetic GPU", 16L << 30, requiredLoadVram - 1, null, null, null, 0,
                "", "", "", "", "", now), insufficientLoad);
            throw new InvalidOperationException("Unloaded model below its VRAM requirement was allowed.");
        }
        catch (FabricResourceException ex) when (ex.Decision is { ResourceDecision: "Blocked" } blocked &&
            blocked.FreeVramBytes == requiredLoadVram - 1 &&
            blocked.RequiredTotalVramBytes == requiredLoadVram)
        { assertions++; }
        try
        {
            _ = Check(new(now, 64L << 30,
                loadEstimate.AdditionalRequiredRamBytes +
                    loadEstimate.RamSafetyReserveBytes - 1,
                "Synthetic CPU", 8, "Synthetic GPU", 16L << 30, 14L << 30,
                null, null, null, 0, "", "", "", "", "", now), loadEstimate);
            throw new InvalidOperationException("Unloaded model below its RAM requirement was allowed.");
        }
        catch (FabricResourceException ex) when (ex.Decision is { ResourceDecision: "Blocked" } blocked &&
            blocked.FreeRamBytes == loadEstimate.AdditionalRequiredRamBytes +
                loadEstimate.RamSafetyReserveBytes - 1)
        { assertions++; }

        var residentEstimate = loadEstimate with
        {
            ModelResident = true,
            ModelResidentBytes = modelWeights + kvBytes + compute,
            AdditionalRequiredRamBytes = 0,
            AdditionalRequiredVramBytes = 0
        };
        var residentHardware = new FabricHardware(now, 64L << 30, 48L << 30, "Synthetic CPU", 8,
            "Synthetic GPU", 16L << 30, 6536822784L, null, null, null, 0,
            "", "", "", "", "", now);
        var residentDecision = Check(residentHardware, residentEstimate);
        if (residentDecision.ResourceDecision != "Allowed" ||
            residentDecision.RequiredTotalVramBytes != AetherResourceGovernor.DefaultVramSafetyReserveBytes ||
            residentDecision.AdditionalRequiredVramBytes != 0 ||
            residentDecision.EstimatedKvCacheBytes != kvBytes)
            throw new InvalidOperationException("Resident model weights or KV cache were charged again as additional VRAM.");
        assertions++;

        try
        {
            _ = Check(residentHardware with
            {
                AvailableVramBytes = AetherResourceGovernor.DefaultVramSafetyReserveBytes - 1
            }, residentEstimate);
            throw new InvalidOperationException("Resident-model request below the safety reserve was allowed.");
        }
        catch (FabricResourceException ex) when (ex.Decision is { ResourceDecision: "Blocked" } blocked &&
            blocked.AdditionalRequiredVramBytes == 0 &&
            blocked.RequiredTotalVramBytes == AetherResourceGovernor.DefaultVramSafetyReserveBytes)
        { assertions++; }

        if (!residentEstimate.TextOnly || residentEstimate.ProjectorRequired ||
            residentDecision.AdditionalRequiredVramBytes != 0)
            throw new InvalidOperationException("Text-only inference acquired an unrequested projector allocation.");
        assertions++;

        var halfContext = EstimateMinistralKvCacheBytes(34, 8, 4096, 32, context / 2);
        if (kvBytes != 1088L * 1024 * 1024 || halfContext * 2 != kvBytes ||
            residentDecision.ContextTokens != context || context >= model.DeclaredContextTokens)
            throw new InvalidOperationException("KV cache used the maximum model context instead of Reduced Context.");
        assertions++;

        var singleSlot = Check(residentHardware, residentEstimate);
        if (singleSlot.ParallelSlots != 1 ||
            singleSlot.RequiredTotalVramBytes != AetherResourceGovernor.DefaultVramSafetyReserveBytes)
            throw new InvalidOperationException("Resource estimate reserved more than the single configured slot.");
        assertions++;

        try
        {
            _ = Check(residentHardware with
            {
                AvailableVramBytes = null,
                VramMeasuredAt = null
            }, residentEstimate);
            throw new InvalidOperationException("Missing VRAM telemetry was treated as available.");
        }
        catch (FabricResourceException ex) when (ex.Decision is { ResourceDecision: "Blocked" } blocked &&
            blocked.FreeVramBytes is null && blocked.ResourceDecisionReason.Contains("VRAM-Messwert fehlt", StringComparison.Ordinal))
        { assertions++; }

        var exactBoundaryHardware = residentHardware with
        {
            AvailableVramBytes = residentEstimate.VramSafetyReserveBytes
        };
        if (Check(exactBoundaryHardware, residentEstimate).ResourceDecision != "Allowed")
            throw new InvalidOperationException("Exact safety-reserve boundary was rejected.");
        assertions++;
        try
        {
            _ = Check(exactBoundaryHardware with
            {
                AvailableVramBytes = residentEstimate.VramSafetyReserveBytes - 1
            }, residentEstimate);
            throw new InvalidOperationException("One byte below the safety-reserve boundary was allowed.");
        }
        catch (FabricResourceException ex) when (ex.Decision is { ResourceDecision: "Blocked" } blocked &&
            blocked.FreeVramBytes == residentEstimate.VramSafetyReserveBytes - 1)
        { assertions++; }

        var startupLog = """
            load_tensors: offloaded 35/35 layers to GPU
            load_tensors: CUDA0 model buffer size = 0.00 MiB
            load_tensors: CUDA0 model buffer size = 4662.05 MiB
            llama_kv_cache: CUDA0 KV buffer size = 1088.00 MiB
            sched_reserve: CUDA0 compute buffer size = 124.02 MiB
            """;
        var allocation = ReadMinistralGpuAllocation(startupLog);
        if (allocation.KvCacheBytes != kvBytes ||
            allocation.TotalResidentBytes != allocation.ModelWeightsBytes +
                allocation.KvCacheBytes + allocation.ComputeBufferBytes)
            throw new InvalidOperationException("llama.cpp allocation log parsing or KV math changed.");
        assertions++;
        try
        {
            _ = ReadMinistralGpuAllocation("load_tensors: offloaded 35/35 layers to GPU");
            throw new InvalidOperationException("Missing GPU allocation telemetry was accepted.");
        }
        catch (InvalidDataException)
        { assertions++; }

        var allowedProvider = new ResourceContractProvider();
        using (var scheduler = new AetherInferenceScheduler(
            new AetherResourceGovernor(() => residentHardware), new AetherModelTelemetry(), 1,
            providerControlsInferenceDeadline: false,
            resourceEstimator: (_, request) => residentEstimate with
                { ContextTokens = request.ContextTokens }))
        {
            _ = await scheduler.RunAsync(model, allowedProvider, request, FabricMode.LocalOnly,
                CancellationToken.None).ConfigureAwait(false);
        }
        if (allowedProvider.Calls != 1)
            throw new InvalidOperationException("A resident model was blocked despite sufficient additional reserve.");
        assertions++;

        var blockedProvider = new ResourceContractProvider();
        using (var scheduler = new AetherInferenceScheduler(
            new AetherResourceGovernor(() => residentHardware with
                { AvailableVramBytes = AetherResourceGovernor.DefaultVramSafetyReserveBytes - 1 }),
            new AetherModelTelemetry(), 1, providerControlsInferenceDeadline: false,
            resourceEstimator: (_, request) => residentEstimate with
                { ContextTokens = request.ContextTokens }))
        {
            try
            {
                _ = await scheduler.RunAsync(model, blockedProvider, request, FabricMode.LocalOnly,
                    CancellationToken.None).ConfigureAwait(false);
                throw new InvalidOperationException("A resident-model request below reserve reached its provider.");
            }
            catch (FabricResourceException ex) when (ex.Decision is { ResourceDecision: "Blocked" })
            { assertions++; }
        }
        if (blockedProvider.Calls != 0)
            throw new InvalidOperationException("The scheduler sent a blocked resource request to the provider.");

        return assertions;
    }

    private static async Task<int> RunMinistralProviderContractsAsync(MinistralCandidate candidate)
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        var model = CreateMinistralModel(candidate);
        var endpoint = new Uri($"http://127.0.0.1:{LlamaAcceptanceRuntime.Port}/");
        var request = new FabricRequest(1, Guid.NewGuid(), "assistant-report", "de", "Antworte AETHER.",
            "synthetic", model.Id, 8192, 64, 60, DataClassification.Normal);
        const string events = """
            data: {"model":"ministral-3-8b-instruct-2512","choices":[{"delta":{"role":"assistant"},"finish_reason":null}]}

            data: {"model":"ministral-3-8b-instruct-2512","choices":[{"delta":{"reasoning":"hidden"},"finish_reason":null}]}

            data: {"model":"ministral-3-8b-instruct-2512","choices":[{"delta":{"content":"AETHER"},"finish_reason":null}]}

            data: {"model":"ministral-3-8b-instruct-2512","choices":[{"delta":{},"finish_reason":"stop"}]}

            data: {"model":"ministral-3-8b-instruct-2512","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":3}}

            data: [DONE]

            """;

        static HttpResponseMessage Reply(string text, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };

        var handler = new LlamaFixtureHandler(async (message, token) =>
        {
            Check(message.RequestUri == new Uri(endpoint, "/v1/chat/completions"), "Wrong Ministral completion endpoint.");
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token).ConfigureAwait(false));
            var root = body.RootElement;
            Check(root.GetProperty("model").GetString() == model.Id &&
                root.GetProperty("stream").GetBoolean(), "Ministral model or streaming contract changed.");
            Check(!root.TryGetProperty("think", out _) &&
                !root.TryGetProperty("chat_template_kwargs", out _) &&
                !root.TryGetProperty("reasoning_format", out _) &&
                !root.TryGetProperty("enable_thinking", out _),
                "A Qwen-specific thinking setting was serialized for Ministral.");
            Check(root.GetProperty("temperature").GetInt32() == 0 &&
                root.GetProperty("top_k").GetInt32() == 20 &&
                root.GetProperty("top_p").GetDouble() == 0.95 &&
                root.GetProperty("min_p").GetInt32() == 0 &&
                root.GetProperty("presence_penalty").GetDouble() == 1.5 &&
                root.GetProperty("repeat_penalty").GetInt32() == 1 &&
                root.GetProperty("repeat_last_n").GetInt32() == 64 &&
                root.GetProperty("max_tokens").GetInt32() == 64 &&
                !root.TryGetProperty("seed", out _), "Ministral sampling contract changed.");
            Check(root.GetProperty("samplers").EnumerateArray().Any(item => item.GetString() == "penalties"),
                "Presence penalty is not enabled in the sampler chain.");
            return Reply(events);
        });

        using (var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var provider = new LlamaAcceptanceProvider(client, endpoint);
            var response = await provider.CompleteMinistralAsync(model, request, "system", null,
                CancellationToken.None).ConfigureAwait(false);
            Check(response.Json == "AETHER" && response.DoneReason == "stop" &&
                response.InputTokens == 12 && response.OutputTokens == 3,
                "Ministral stream text, finish reason, or usage was lost.");
            Check(response.StreamMetadata is { ThinkingCharacters: 6, ResponseCharacters: 6 } &&
                provider.LastObservation.ReasoningSha256 is not null &&
                provider.LastObservation.FirstReasoningAt is not null &&
                provider.LastObservation.FirstVisibleResponseAt is not null,
                "Ministral reasoning metadata and visible content were not separated.");
            Check(handler.Calls == 1, "The Ministral adapter retried a request.");
        }

        var errorHandler = new LlamaFixtureHandler((_, _) =>
            Task.FromResult(Reply("", HttpStatusCode.InternalServerError)));
        using (var client = new HttpClient(errorHandler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            try
            {
                await new LlamaAcceptanceProvider(client, endpoint).CompleteMinistralAsync(model, request,
                    "system", null, CancellationToken.None).ConfigureAwait(false);
                throw new InvalidOperationException("Ministral HTTP error was accepted.");
            }
            catch (HttpRequestException ex)
            {
                Check(ex.StatusCode == HttpStatusCode.InternalServerError && errorHandler.Calls == 1,
                    "Ministral HTTP error was retried or misclassified.");
            }
        }

        foreach (var afterFirst in new[] { false, true })
        {
            var prefix = afterFirst
                ? Encoding.UTF8.GetBytes("data: {\"model\":\"ministral-3-8b-instruct-2512\",\"choices\":[{\"delta\":{\"content\":\"x\"},\"finish_reason\":null}]}\n\n")
                : [];
            var timeoutHandler = new LlamaFixtureHandler((_, _) =>
            {
                var content = new StreamContent(new LlamaStallingStream(prefix));
                content.Headers.ContentType = new("text/event-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            });
            using var client = new HttpClient(timeoutHandler) { Timeout = Timeout.InfiniteTimeSpan };
            try
            {
                await new LlamaAcceptanceProvider(client, endpoint, TimeSpan.FromMilliseconds(50),
                    TimeSpan.FromMilliseconds(50)).CompleteMinistralAsync(model, request, "system", null,
                    CancellationToken.None).ConfigureAwait(false);
                throw new InvalidOperationException("Ministral timeout was not enforced.");
            }
            catch (FabricRuntimeTimeoutException ex)
            {
                Check(ex.Phase == (afterFirst ? "Generation" : "FirstToken") && timeoutHandler.Calls == 1,
                    "Ministral timeout phase was misclassified or retried.");
            }
        }

        return assertions;
    }

    private static async Task<int> RunMinistralGoldenHarnessContractsAsync(MinistralCandidate candidate)
    {
        var model = CreateMinistralModel(candidate);
        var target = TargetInventory.Create("Synthetischer Ministral Golden Case",
            "ministral-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var started = DateTimeOffset.UtcNow;
        var cases = CreateGoldenCases(target.Id, "qwen35-2b-small-tier", started);
        ValidateGoldenCases(cases, target.Id);
        GoldenCase? current = null;
        var endpoint = new Uri($"http://127.0.0.1:{LlamaAcceptanceRuntime.Port}/");
        var handler = new LlamaFixtureHandler(async (message, token) =>
        {
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token).ConfigureAwait(false));
            var request = body.RootElement;
            if (request.GetProperty("response_format").GetProperty("type").GetString() != "json_schema" ||
                request.GetProperty("response_format").GetProperty("schema").ValueKind != JsonValueKind.Object ||
                request.TryGetProperty("chat_template_kwargs", out _) ||
                request.TryGetProperty("reasoning_format", out _) ||
                request.TryGetProperty("enable_thinking", out _))
                throw new InvalidDataException("Ministral Golden request violated the JSON-schema or no-Qwen-fields contract.");
            var answer = CreateSyntheticGoldenAnswer(current ??
                throw new InvalidOperationException("No current Ministral Golden case."));
            var content = JsonSerializer.Serialize(answer, FabricJson.Options);
            var chunk = JsonSerializer.Serialize(new
            {
                model = model.Id,
                choices = new[] { new { delta = new { content }, finish_reason = (string?)null } }
            });
            var final = JsonSerializer.Serialize(new
            {
                model = model.Id,
                choices = new[] { new { delta = new { }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 100, completion_tokens = 20 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {chunk}\n\ndata: {final}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        });
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new LlamaAcceptanceProvider(client, endpoint);
        var hardware = new FabricHardware(started, 64L << 30, 48L << 30, "Synthetic", 8,
            "Synthetic", 16L << 30, 14L << 30, null, null, null, 0, "", "", "", "", "", started);
        using var scheduler = new AetherInferenceScheduler(new AetherResourceGovernor(() => hardware),
            new AetherModelTelemetry(), 1, providerControlsInferenceDeadline: true);
        var assistant = new AetherAssistant(scheduler);
        var results = ImmutableArray.CreateBuilder<CaseResult>();
        foreach (var goldenCase in cases)
        {
            current = goldenCase;
            async Task<FabricResponse> Infer(FabricModel requestedModel, FabricRequest request,
                CancellationToken token) =>
                await provider.CompleteMinistralAsync(requestedModel, request,
                    AetherPromptRegistry.InstructionFor(request.Task, request.Prompt),
                    AetherPromptRegistry.OllamaFormatFor(request.Task, request.Prompt), token)
                    .ConfigureAwait(false);

            results.Add(await RunCaseAsync(assistant, provider, model, goldenCase, "D",
                PromptStrategy.Reduced, CancellationToken.None,
                acceptanceInference: Infer,
                modelResident: (_, _) => Task.FromResult(true),
                validateQwenNonThinking: false,
                forceQwenNonThinking: false).ConfigureAwait(false));
        }
        if (cases.Length != 18 || results.Count != 18 || handler.Calls < 18 || handler.Calls > 36 ||
            results.Any(item => item.Transcripts.Count(trace => trace.Stage == "Repair") > 1))
            throw new InvalidOperationException("The synthetic Ministral Golden harness violated its 18-case, request, or repair contract.");
        return results.Count;
    }

    private static void WriteMinistralAttemptMarker(string path, object marker)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new InvalidOperationException("The one-shot Ministral attempt marker already exists.");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, marker,
                    new JsonSerializerOptions(FabricJson.Options) { WriteIndented = true });
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void EnsureMinistralNoReparsePoints(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath) &&
            (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The Ministral candidate contains a reparse point.");
        var directoryPath = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath)!;
        for (var current = new DirectoryInfo(directoryPath);
             current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The Ministral candidate path contains a reparse point.");
    }

    private static async Task DownloadMinistralOnceAsync(MinistralCandidate candidate,
        string acceptanceRoot, string stagingRoot, CancellationToken token)
    {
        var markerPath = Path.Combine(acceptanceRoot, MinistralDownloadMarkerName);
        var finalRoot = Path.Combine(acceptanceRoot, MinistralStoreName);
        var modelDirectory = Path.Combine(stagingRoot, "models");
        var modelPath = Path.Combine(modelDirectory, candidate.FileName);
        var free = new DriveInfo(Path.GetPathRoot(stagingRoot)!).AvailableFreeSpace;
        if (free < candidate.FileSize + (512L << 20))
            throw new IOException("Insufficient disk space for the one-shot Ministral download.");
        if (Directory.Exists(stagingRoot) || File.Exists(stagingRoot) ||
            Directory.Exists(finalRoot) || File.Exists(finalRoot) ||
            File.Exists(markerPath) || Directory.Exists(markerPath))
            throw new InvalidOperationException("A previous Ministral store, partial download, or one-shot marker exists.");
        EnsureMinistralNoReparsePoints(acceptanceRoot);
        Directory.CreateDirectory(modelDirectory);
        EnsureMinistralNoReparsePoints(stagingRoot);
        EnsureMinistralNoReparsePoints(modelDirectory);
        WriteMinistralAttemptMarker(markerPath, new
        {
            schema = 1,
            candidate.CandidateId,
            candidateLockSha256 = candidate.LockSha256,
            candidate.GgufRepository,
            candidate.GgufRevision,
            candidate.FileName,
            expectedBytes = candidate.FileSize,
            expectedSha256 = candidate.PublishedSha256,
            downloadUrl = candidate.DownloadUrl.ToString(),
            state = "STARTED",
            startedAtUtc = DateTimeOffset.UtcNow
        });

        long received = 0;
        var lastProgress = 0L;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(30)
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(90));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var uri = candidate.DownloadUrl;
        try
        {
            for (var redirect = 0; redirect <= 5; redirect++)
            {
                if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 ||
                    !string.IsNullOrEmpty(uri.UserInfo) || uri.IsLoopback ||
                    (await Dns.GetHostAddressesAsync(uri.DnsSafeHost, deadline.Token).ConfigureAwait(false))
                    .Any(address => !IsPublicAddress(address)))
                    throw new InvalidDataException("The pinned Ministral download redirect is not public HTTPS.");
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await client.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    if (redirect == 5 || response.Headers.Location is not { } location)
                        throw new InvalidDataException("The pinned Ministral download redirect is missing or excessive.");
                    uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is { } contentLength &&
                    contentLength != candidate.FileSize)
                    throw new InvalidDataException("MINISTRAL DOWNLOAD IDENTITY MISMATCH: HTTP content length differs.");
                await using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                await using var output = new FileStream(modelPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough);
                var buffer = new byte[1024 * 1024];
                int count;
                while ((count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
                {
                    received = checked(received + count);
                    if (received > candidate.FileSize)
                        throw new InvalidDataException("MINISTRAL DOWNLOAD IDENTITY MISMATCH: asset exceeded the pinned size.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), deadline.Token).ConfigureAwait(false);
                    if (received - lastProgress >= (512L << 20))
                    {
                        lastProgress = received;
                        Console.WriteLine($"Ministral download progress: {received}/{candidate.FileSize} bytes.");
                    }
                }
                await output.FlushAsync(deadline.Token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
                break;
            }

            var actualSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (received != candidate.FileSize ||
                !actualSha256.Equals(candidate.PublishedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MINISTRAL DOWNLOAD IDENTITY MISMATCH: size or SHA-256 differs.");
            if (LlamaAcceptanceRuntime.HashFile(candidate.LockPath) != candidate.LockSha256)
                throw new InvalidDataException("MINISTRAL CANDIDATE LOCK INVALID: lock changed during download.");

            var metadata = ReadAndValidateMinistralGguf(modelPath);
            EnsureMinistralNoReparsePoints(modelPath);
            File.Copy(candidate.LockPath, Path.Combine(stagingRoot, "candidate-lock.json"), overwrite: false);
            WriteJsonAtomically(Path.Combine(stagingRoot, "store-identity.json"), new
            {
                schema = 1,
                candidate.CandidateId,
                sourceRepository = candidate.SourceRepository,
                sourceRevision = candidate.SourceRevision,
                ggufRepository = candidate.GgufRepository,
                ggufRevision = candidate.GgufRevision,
                candidate.FileName,
                fileSizeBytes = received,
                publishedSha256 = candidate.PublishedSha256,
                locallyVerifiedSha256 = actualSha256,
                runtimeBuild = candidate.RuntimeBuild,
                runtimeCommit = candidate.RuntimeCommit,
                textOnly = true,
                visionExcluded = true,
                ggufMetadata = metadata,
                qualifiedAtUtc = DateTimeOffset.UtcNow
            });
            WriteJsonAtomically(Path.Combine(stagingRoot, AetherLocalAiStoreContract.OwnershipFileName), new
            {
                schema = 1,
                candidateId = candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelStorePath = Path.Combine(finalRoot, "models"),
                models = new[] { new { modelId = MinistralModelId, digest = actualSha256 } }
            });
            Directory.Move(stagingRoot, finalRoot);
            WriteJsonAtomically(markerPath, new
            {
                schema = 1,
                candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                fileName = candidate.FileName,
                bytes = received,
                sha256 = actualSha256,
                state = "COMMITTED",
                completedAtUtc = DateTimeOffset.UtcNow,
                storeRoot = finalRoot
            });
        }
        catch (Exception ex)
        {
            WriteJsonAtomically(markerPath, new
            {
                schema = 1,
                candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                candidate.FileName,
                expectedBytes = candidate.FileSize,
                receivedBytes = received,
                expectedSha256 = candidate.PublishedSha256,
                state = ex is InvalidDataException { Message: var message } &&
                    message.StartsWith("MINISTRAL DOWNLOAD IDENTITY MISMATCH", StringComparison.Ordinal)
                    ? "IDENTITY_MISMATCH" : "FAILED",
                failure = DescribeFailure(ex),
                completedAtUtc = DateTimeOffset.UtcNow,
                partialRoot = stagingRoot
            });
            throw;
        }
    }

    private static MinistralGgufMetadata ReadAndValidateMinistralGguf(string path)
    {
        try { return ReadAndValidateMinistralGgufCore(path); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or
            OverflowException or ArgumentException)
        {
            if (ex is InvalidDataException { Message: var message } &&
                message.StartsWith("MINISTRAL 3 8B RUNTIME COMPATIBILITY FAILED", StringComparison.Ordinal))
                throw;
            throw new InvalidDataException(
                "MINISTRAL 3 8B RUNTIME COMPATIBILITY FAILED: GGUF metadata could not be validated.", ex);
        }
    }

    private static MinistralGgufMetadata ReadAndValidateMinistralGgufCore(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, new UTF8Encoding(false, true), leaveOpen: true);
        if (Encoding.ASCII.GetString(ReadExact(reader, 4)) != "GGUF")
            throw new InvalidDataException("MINISTRAL GGUF metadata check failed: magic is not GGUF.");
        var version = reader.ReadUInt32();
        var tensorCount = reader.ReadUInt64();
        var metadataCount = reader.ReadUInt64();
        if (version is < 2 or > 3 || tensorCount is 0 or > 1_000_000 ||
            metadataCount is 0 or > 100_000)
            throw new InvalidDataException("MINISTRAL GGUF metadata check failed: unsupported header counts or version.");

        var metadata = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (ulong index = 0; index < metadataCount; index++)
        {
            var key = ReadGgufString(reader, retain: true) ??
                throw new InvalidDataException("GGUF metadata key missing.");
            var type = reader.ReadUInt32();
            metadata.Add(key, ReadGgufValue(reader, type,
                retainStringArray: key == "tokenizer.ggml.tokens"));
        }

        var types = new Dictionary<string, int>(StringComparer.Ordinal);
        var firstBlockTensor = "";
        var lastBlockTensor = "";
        var visionTensors = 0;
        for (ulong index = 0; index < tensorCount; index++)
        {
            var name = ReadGgufString(reader, retain: true) ??
                throw new InvalidDataException("GGUF tensor name missing.");
            var dimensions = reader.ReadUInt32();
            if (dimensions is 0 or > 4)
                throw new InvalidDataException("GGUF tensor has an invalid dimension count.");
            for (var dimension = 0; dimension < dimensions; dimension++)
                _ = reader.ReadUInt64();
            var tensorType = reader.ReadUInt32();
            _ = reader.ReadUInt64();
            var key = tensorType.ToString(System.Globalization.CultureInfo.InvariantCulture);
            types[key] = types.GetValueOrDefault(key) + 1;
            if (name.StartsWith("blk.0.", StringComparison.Ordinal)) firstBlockTensor = name;
            if (name.StartsWith("blk.33.", StringComparison.Ordinal)) lastBlockTensor = name;
            if (name.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("mmproj", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("image", StringComparison.OrdinalIgnoreCase))
                visionTensors++;
        }

        var architecture = GetString(metadata, "general.architecture");
        var modelName = GetString(metadata, "general.name");
        var fileType = GetLong(metadata, "general.file_type");
        var blockCount = GetLong(metadata, "mistral3.block_count");
        var contextLength = GetLong(metadata, "mistral3.context_length");
        var embeddingLength = GetLong(metadata, "mistral3.embedding_length");
        var attentionHeads = GetLong(metadata, "mistral3.attention.head_count");
        var kvHeads = GetLong(metadata, "mistral3.attention.head_count_kv");
        var tokenizerModel = GetString(metadata, "tokenizer.ggml.model");
        var bosId = checked((int)GetLong(metadata, "tokenizer.ggml.bos_token_id"));
        var eosId = checked((int)GetLong(metadata, "tokenizer.ggml.eos_token_id"));
        var tokens = metadata.TryGetValue("tokenizer.ggml.tokens", out var tokenValue) &&
            tokenValue is List<string> tokenList
                ? tokenList : throw new InvalidDataException("GGUF tokenizer tokens are missing or malformed.");
        var template = GetString(metadata, "tokenizer.chat_template");
        if (bosId < 0 || eosId < 0 || bosId >= tokens.Count || eosId >= tokens.Count ||
            string.IsNullOrWhiteSpace(template))
            throw new InvalidDataException("GGUF tokenizer or chat-template metadata is incomplete.");
        var parameterCount = metadata.TryGetValue("general.parameter_count", out var parameters) &&
            parameters is not null ? Convert.ToInt64(parameters, System.Globalization.CultureInfo.InvariantCulture) : (long?)null;
        var thinkId = tokens.IndexOf("[THINK]");
        var endThinkId = tokens.IndexOf("[/THINK]");
        var templateBytes = Encoding.UTF8.GetBytes(template);
        var result = new MinistralGgufMetadata(version, tensorCount, architecture, modelName,
            parameterCount, fileType, blockCount, contextLength, embeddingLength, attentionHeads,
            kvHeads, tokenizerModel,
            bosId, eosId, tokens[bosId], tokens[eosId], tokens.Count,
            thinkId < 0 ? null : thinkId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            endThinkId < 0 ? null : endThinkId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            template.Length, Convert.ToHexString(SHA256.HashData(templateBytes)).ToLowerInvariant(),
            template.Contains("system", StringComparison.OrdinalIgnoreCase),
            template.Contains("enable_thinking", StringComparison.OrdinalIgnoreCase),
            types.ToImmutableDictionary(StringComparer.Ordinal), firstBlockTensor, lastBlockTensor,
            visionTensors);

        if (architecture != MinistralExpectedArchitecture ||
            !modelName.Contains("ministral", StringComparison.OrdinalIgnoreCase) ||
            !modelName.Contains("8b", StringComparison.OrdinalIgnoreCase) ||
            parameterCount is < 8_000_000_000 or > 9_000_000_000 ||
            fileType != MinistralExpectedFileType || blockCount != 34 ||
            contextLength != 262144 || embeddingLength != 4096 || attentionHeads != 32 ||
            kvHeads != 8 || embeddingLength % attentionHeads != 0 ||
            string.IsNullOrWhiteSpace(tokenizerModel) ||
            result.BosToken != "<s>" || result.EosToken != "</s>" ||
            !template.Contains("{{", StringComparison.Ordinal) ||
            !template.Contains("bos_token", StringComparison.Ordinal) ||
            !result.SystemPromptSupported || result.ContainsThinkingSwitch ||
            !types.ContainsKey("12") || !types.ContainsKey("14") ||
            firstBlockTensor.Length == 0 || lastBlockTensor.Length == 0 || visionTensors != 0)
            throw new InvalidDataException("MINISTRAL 3 8B RUNTIME COMPATIBILITY FAILED: GGUF metadata differs from the locked text candidate.");
        return result;
    }

    private static byte[] ReadExact(BinaryReader reader, int count)
    {
        var bytes = reader.ReadBytes(count);
        if (bytes.Length != count) throw new EndOfStreamException("Truncated GGUF metadata.");
        return bytes;
    }

    private static string? ReadGgufString(BinaryReader reader, bool retain)
    {
        var length = reader.ReadUInt64();
        if (length > 64 * 1024 * 1024 || length > (ulong)(reader.BaseStream.Length - reader.BaseStream.Position))
            throw new InvalidDataException("GGUF metadata string length is invalid.");
        if (!retain)
        {
            reader.BaseStream.Seek(checked((long)length), SeekOrigin.Current);
            return null;
        }
        return new UTF8Encoding(false, true).GetString(ReadExact(reader, checked((int)length)));
    }

    private static object? ReadGgufValue(BinaryReader reader, uint type, bool retainStringArray,
        bool retainNumericArray = false)
    {
        return type switch
        {
            0 => reader.ReadByte(),
            1 => reader.ReadSByte(),
            2 => reader.ReadUInt16(),
            3 => reader.ReadInt16(),
            4 => reader.ReadUInt32(),
            5 => reader.ReadInt32(),
            6 => reader.ReadSingle(),
            7 => reader.ReadByte() != 0,
            8 => ReadGgufString(reader, retain: true),
            9 => ReadGgufArray(reader, retainStringArray, retainNumericArray),
            10 => reader.ReadUInt64(),
            11 => reader.ReadInt64(),
            12 => reader.ReadDouble(),
            _ => throw new InvalidDataException($"Unsupported GGUF metadata value type {type}.")
        };
    }

    private static object ReadGgufArray(BinaryReader reader, bool retainStrings,
        bool retainNumericArray = false)
    {
        var elementType = reader.ReadUInt32();
        var count = reader.ReadUInt64();
        if (count > 2_000_000)
            throw new InvalidDataException("GGUF metadata array is too large.");
        if (elementType == 8 && retainStrings)
        {
            var values = new List<string>(checked((int)count));
            for (ulong index = 0; index < count; index++)
                values.Add(ReadGgufString(reader, retain: true) ?? "");
            return values;
        }
        if (retainNumericArray && elementType != 8)
        {
            var values = new List<object?>(checked((int)count));
            for (ulong index = 0; index < count; index++)
                values.Add(ReadGgufValue(reader, elementType, retainStringArray: false));
            return values;
        }
        for (ulong index = 0; index < count; index++)
            _ = ReadGgufValue(reader, elementType, retainStringArray: false);
        return new GgufArrayInfo(elementType, count);
    }

    private static string GetString(IReadOnlyDictionary<string, object?> metadata, string key) =>
        metadata.TryGetValue(key, out var value) && value is string text
            ? text : throw new InvalidDataException($"Required GGUF metadata is missing: {key}");

    private static long GetLong(IReadOnlyDictionary<string, object?> metadata, string key) =>
        metadata.TryGetValue(key, out var value) && value is not null
            ? Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)
            : throw new InvalidDataException($"Required GGUF metadata is missing: {key}");

    private static long EstimateMinistralKvCacheBytes(MinistralGgufMetadata metadata, int contextTokens) =>
        EstimateMinistralKvCacheBytes(metadata.BlockCount, metadata.KvHeadCount,
            metadata.EmbeddingLength, metadata.AttentionHeadCount, contextTokens);

    private static long EstimateMinistralKvCacheBytes(long blockCount, long kvHeadCount,
        long embeddingLength, long attentionHeadCount, int contextTokens)
    {
        if (blockCount <= 0 || kvHeadCount <= 0 || attentionHeadCount <= 0 ||
            embeddingLength <= 0 || embeddingLength % attentionHeadCount != 0 ||
            contextTokens is < 1 or > 65536)
            throw new InvalidDataException("Ministral KV-cache inputs are incomplete or outside the AETHER context contract.");
        var headDimension = embeddingLength / attentionHeadCount;
        return checked(blockCount * kvHeadCount * headDimension * contextTokens * 2 * sizeof(ushort));
    }

    private static MinistralGpuAllocation ReadMinistralGpuAllocation(string startupLog)
    {
        static long ReadLastNonZeroBuffer(string log, string name)
        {
            var matches = Regex.Matches(log,
                $@"CUDA0\s+{Regex.Escape(name)} buffer size\s*=\s*(?<mib>\d+(?:\.\d+)?)\s*MiB",
                RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
            foreach (Match match in matches.Cast<Match>().Reverse())
            {
                var mib = decimal.Parse(match.Groups["mib"].Value,
                    System.Globalization.CultureInfo.InvariantCulture);
                if (mib <= 0) continue;
                var bytes = decimal.Round(mib * 1024 * 1024, 0,
                    MidpointRounding.AwayFromZero);
                return decimal.ToInt64(bytes);
            }
            throw new InvalidDataException($"llama.cpp startup log is missing a nonzero CUDA0 {name} buffer measurement.");
        }

        var weights = ReadLastNonZeroBuffer(startupLog, "model");
        var kvCache = ReadLastNonZeroBuffer(startupLog, "KV");
        var compute = ReadLastNonZeroBuffer(startupLog, "compute");
        return new(weights, kvCache, compute, checked(weights + kvCache + compute));
    }

    public static async Task<int> RunMinistral3QualificationAsync(string lockPath, string phiBaselinePath)
    {
        var started = DateTimeOffset.UtcNow;
        var acceptanceRoot = LlamaAcceptanceRuntime.AcceptanceRoot;
        var artifactRoot = Path.GetFullPath("artifacts");
        MinistralCandidate? candidate = null;
        string? runRoot = null;
        var currentPhase = "CandidateLock";
        string? currentCase = null;
        string? currentStage = null;
        string? failure = null;
        string? finalStatus = null;
        DateTimeOffset? completedAt = null;
        string? runtimeDecision = null;
        string? modelDecision = null;
        string? localSha256 = null;
        string? modelPath = null;
        MinistralGgufMetadata? ggufMetadata = null;
        VariantReport? summary = null;
        var phases = new List<LlamaPhaseRecord>();
        var requests = new List<LlamaRequestRecord>();
        var cases = new List<LlamaCaseRecord>();
        var resourceSamples = new List<ProviderSmokeResources>();
        object? serverAtFailure = null;
        object? resourcesAtFailure = null;
        var providerFailures = 0;
        (string ModelId, int DirectPasses, int RepairPasses, int Fallbacks) phiBaseline = default;
        var reportPath = "";
        var phaseReportPath = "";
        static double? Average(IEnumerable<double?> values)
        {
            var available = values.Where(value => value is not null).Select(value => value!.Value).ToArray();
            return available.Length == 0 ? null : available.Average();
        }

        void Save() => WriteJsonAtomically(reportPath, new
        {
            schema = 1,
            runId = runRoot is null ? null : Path.GetFileName(runRoot),
            runRoot,
            startedAt = started,
            updatedAt = DateTimeOffset.UtcNow,
            completedAt,
            status = finalStatus ?? "Running",
            currentPhase,
            currentCase,
            currentStage,
            failure,
            candidate,
            candidateLockSha256 = candidate?.LockSha256,
            download = candidate is null ? null : new
            {
                marker = Path.Combine(acceptanceRoot, MinistralDownloadMarkerName),
                storePath = Path.Combine(acceptanceRoot, MinistralStoreName),
                fileName = candidate.FileName,
                expectedBytes = candidate.FileSize,
                publishedSha256 = candidate.PublishedSha256,
                localSha256,
                state = localSha256 is not null ? "Verified" :
                    File.Exists(Path.Combine(acceptanceRoot, MinistralDownloadMarkerName))
                        ? "Attempted" : "NotAttempted"
            },
            model = new
            {
                id = MinistralModelId,
                modelPath,
                localSha256,
                ggufMetadata
            },
            runtime = new
            {
                build = MinistralRuntimeBuild,
                commit = MinistralRuntimeCommit,
                executable = LlamaAcceptanceRuntime.Executable,
                lockPath = Path.GetFullPath(Path.Combine("artifacts",
                    "llama-cpp-b12631-cuda13.5-candidate-lock.json")),
                endpoint = LlamaAcceptanceRuntime.Endpoint,
                decision = runtimeDecision
            },
            nonThinking = new
            {
                qwenFieldsSent = false,
                chatTemplateKwargsSent = false,
                reasoningFormatSent = false,
                separateReasoningContentCaptured = true,
                enableThinkingParameter = (string?)null
            },
            sampling = new
            {
                temperature = 0,
                topK = 20,
                topP = 0.95,
                minP = 0,
                presencePenalty = 1.5,
                repeatPenalty = 1,
                repeatLastN = 64,
                seed = (int?)null,
                contextTokens = 8192,
                maximumOutputTokens = 1536
            },
            phiBaseline,
            qwen35_4bBaseline = new
            {
                cases = 18, directQualityPasses = 0, repairQualityPasses = 0,
                fallbacks = 17, acceptedFinalProductAnswers = 12
            },
            qwen35_2bBaseline = new
            {
                cases = 18, directQualityPasses = 0, repairQualityPasses = 0, fallbacks = 17
            },
            goldenCaseCount = cases.Count == 0 ? 18 : cases.Count,
            completedCases = cases.Count,
            summary,
            modelDecision,
            modelDecisionCriteria = "Use the existing llama.cpp small-tier rubric: qualified only at 18/18 model-quality passes with no fallback; borderline when at least one model-quality pass exists; otherwise not qualified.",
            intentBreakdown = cases.GroupBy(item => item.Result.Intent).Select(group => new
            {
                intent = group.Key,
                cases = group.Count(),
                directQualityPasses = group.Count(item => item.Result.AnswerSource == "Model" && item.Result.ModelQualityAccepted),
                repairQualityPasses = group.Count(item => item.Result.AnswerSource == "Repaired Model" && item.Result.ModelQualityAccepted),
                fallbacks = group.Count(item => item.Result.Fallback)
            }).ToArray(),
            qualityDiagnostics = new
            {
                mandatoryFactInstancesInReducedContext = cases.Sum(item => item.Result.MandatoryFacts.Length),
                modelQualityPassCases = cases.Count(item => item.Result.ModelQualityAccepted),
                rejectedInitialAnswers = cases.Count(item => item.Result.InitialValidation == "Rejected"),
                casesWithRejectedClaims = cases.Count(item => item.Result.RejectedClaim is not null),
                casesWithRepairRejectedClaims = cases.Count(item => item.Result.RepairRequired && item.Result.RepairResult == "Rejected"),
                requiredSignalMisses = cases.Sum(item => item.Result.QualityFailures.Count(reason =>
                    reason.StartsWith("Missing:", StringComparison.Ordinal))),
                forbiddenSignalHits = cases.Sum(item => item.Result.QualityFailures.Count(reason =>
                    reason.StartsWith("Forbidden:", StringComparison.Ordinal))),
                contradictions = "Not separately instrumented by the existing Golden harness; no zero is inferred.",
                missingLimitations = "Not separately instrumented by the existing Golden harness; no zero is inferred."
            },
            performance = new
            {
                averageInitialTtftSeconds = Average(cases.Select(item => item.Result.FirstTokenSeconds)),
                averageInitialGenerationSeconds = Average(cases.Select(item => item.Result.GenerationSeconds)),
                inputTokens = summary?.TotalInputTokens,
                outputTokens = summary?.TotalOutputTokens,
                resources = new
                {
                    gpu = resourceSamples.LastOrDefault()?.Gpu,
                    minimumFreeRamBytes = resourceSamples.Where(item => item.FreeRamBytes is not null)
                        .Select(item => item.FreeRamBytes!.Value).DefaultIfEmpty().Min(),
                    minimumFreeVramBytes = resourceSamples.Where(item => item.FreeVramBytes is not null)
                        .Select(item => item.FreeVramBytes!.Value).DefaultIfEmpty().Min(),
                    maximumCpuPercent = resourceSamples.Where(item => item.CpuPercent is not null)
                        .Select(item => item.CpuPercent!.Value).DefaultIfEmpty().Max(),
                    maximumGpuPercent = resourceSamples.Where(item => item.GpuPercent is not null)
                        .Select(item => item.GpuPercent!.Value).DefaultIfEmpty().Max(),
                    samples = resourceSamples
                }
            },
            phases,
            requests,
            cases,
            serverAtFailure,
            resourcesAtFailure
        });

        try
        {
            candidate = ReadMinistralCandidateLock(lockPath);
            currentPhase = "PhiBaseline";
            if (!Path.IsPathFullyQualified(phiBaselinePath) || !File.Exists(phiBaselinePath))
                throw new InvalidDataException("A completed Phi D baseline report is required.");
            phiBaseline = ReadPhiBaselineForQwen(phiBaselinePath);
            currentPhase = "PreDownloadGates";
            var runtimeLock = Path.GetFullPath(Path.Combine("artifacts",
                "llama-cpp-b12631-cuda13.5-candidate-lock.json"));
            LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
            await RunMinistralOfflineContractTestsAsync(candidate.LockPath).ConfigureAwait(false);
            LlamaAcceptanceRuntime.CheckAvailability();

            var candidateEntries = Directory.EnumerateFileSystemEntries(acceptanceRoot,
                "*ministral*", SearchOption.TopDirectoryOnly).ToArray();
            if (candidateEntries.Length != 0 ||
                Directory.Exists(Path.Combine(acceptanceRoot, MinistralStoreName)) ||
                Directory.Exists(Path.Combine(acceptanceRoot, MinistralStoreName + ".partial")) ||
                File.Exists(Path.Combine(acceptanceRoot, MinistralDownloadMarkerName)) ||
                File.Exists(Path.Combine(acceptanceRoot, MinistralSmokeMarkerName)) ||
                File.Exists(Path.Combine(acceptanceRoot, MinistralGoldenMarkerName)))
                throw new InvalidOperationException("A prior Ministral artifact or one-shot marker exists; no attempt is allowed.");
            currentPhase = "PreDownloadGates";
            if (!PathEquals(Path.GetDirectoryName(candidate.LockPath)!, artifactRoot))
                throw new InvalidDataException("The candidate lock must come from this workspace's artifacts directory.");
            EnsureMinistralNoReparsePoints(acceptanceRoot);
            if (new DriveInfo(Path.GetPathRoot(acceptanceRoot)!).AvailableFreeSpace <
                candidate.FileSize + (512L << 20))
                throw new IOException("Insufficient free space on the candidate-store volume.");

            runRoot = Path.Combine(acceptanceRoot,
                $"llama-b12631-ministral3-{started:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
            if (Directory.Exists(runRoot) || File.Exists(runRoot))
                throw new IOException("A generated Ministral RunRoot already exists.");
            Directory.CreateDirectory(runRoot);
            phaseReportPath = Path.Combine(runRoot, "qualification-report.json");
            reportPath = phaseReportPath;
            Save();

            currentPhase = "Download";
            await DownloadMinistralOnceAsync(candidate, acceptanceRoot,
                Path.Combine(acceptanceRoot, MinistralStoreName + ".partial"),
                CancellationToken.None).ConfigureAwait(false);
            modelPath = Path.Combine(acceptanceRoot, MinistralStoreName, "models", candidate.FileName);
            localSha256 = LlamaAcceptanceRuntime.HashFile(modelPath);
            if (!localSha256.Equals(candidate.PublishedSha256, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(modelPath).Length != candidate.FileSize)
                throw new InvalidDataException("MINISTRAL DOWNLOAD IDENTITY MISMATCH: committed store differs from the candidate lock.");
            ggufMetadata = ReadAndValidateMinistralGguf(modelPath);
            if (LlamaAcceptanceRuntime.HashFile(candidate.LockPath) != candidate.LockSha256)
                throw new InvalidDataException("MINISTRAL CANDIDATE LOCK INVALID: lock changed after download.");
            Save();

            currentPhase = "OfflineGates";
            _ = await RunMinistralOfflineContractTestsAsync(candidate.LockPath).ConfigureAwait(false);
            finalStatus = "OFFLINE GATES PASSED";
            Save();

            var model = CreateMinistralModel(candidate, modelPath);
            var target = TargetInventory.Create("Synthetischer Ministral Golden Case",
                "ministral-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
            var goldenCases = CreateGoldenCases(target.Id, "qwen35-2b-small-tier", started);
            ValidateGoldenCases(goldenCases, target.Id);
            if (goldenCases.Length != 18)
                throw new InvalidDataException("Expected exactly the existing 18 Reduced-Context Golden Cases.");
            var metrics = new NativeMetrics();
            using var resourceGate = new SemaphoreSlim(1, 1);
            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(5)
            }) { Timeout = Timeout.InfiniteTimeSpan };
            var provider = new LlamaAcceptanceProvider(client, LlamaAcceptanceRuntime.Endpoint);

            async Task RunPhaseAsync(string name, Func<LlamaAcceptanceRuntime, Task> work)
            {
                currentPhase = name;
                finalStatus = null;
                Save();
                LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
                var runtime = new LlamaAcceptanceRuntime(Path.Combine(runRoot, name), modelPath,
                    candidate.PublishedSha256, MinistralRuntimeAlias);
                Exception? original = null;
                object? lastSnapshot = null;
                try
                {
                    await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
                    if (!HasLlamaGpuOffloadEvidence(runtime.StandardError))
                        throw new InvalidDataException("CUDA backend and GPU offload were not observed in the Ministral startup log.");
                    runtime.FinishStartupLogCapture();
                    await work(runtime).ConfigureAwait(false);
                    lastSnapshot = runtime.Snapshot();
                    if (!runtime.IsOwnedListenerAlive())
                        throw new InvalidOperationException("The owned Ministral llama-server or listener was lost.");
                }
                catch (Exception ex)
                {
                    original = ex;
                    try { lastSnapshot = runtime.Snapshot(); }
                    catch (Exception diagnosticError) when (diagnosticError is InvalidOperationException or Win32Exception)
                    { lastSnapshot = new { snapshotFailure = diagnosticError.ToString() }; }
                    serverAtFailure = lastSnapshot;
                    try
                    {
                        resourcesAtFailure = await CaptureSmokeResourcesAsync(metrics, resourceGate,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception diagnosticError) when (diagnosticError is IOException or InvalidOperationException or Win32Exception)
                    { resourcesAtFailure = new { snapshotFailure = diagnosticError.ToString() }; }
                    throw;
                }
                finally
                {
                    string? cleanupError = null;
                    try { await runtime.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
                        Win32Exception or TimeoutException)
                    {
                        cleanupError = ex.ToString();
                        if (original is null) failure = cleanupError;
                    }
                    phases.Add(new(name, Path.Combine(runRoot, name), runtime.ProcessId, runtime.ProcessStartedAt,
                        runtime.ListenerReadyAt, runtime.ModelReadyAt, runtime.CleanupStartedAt,
                        runtime.CleanupCompletedAt, runtime.ExitCode, runtime.ListenerRemoved,
                        runtime.ModelHashBefore, runtime.ModelHashAfter, cleanupError ?? runtime.CleanupFailure,
                        lastSnapshot, original?.ToString()));
                    Save();
                    if (original is null && cleanupError is not null)
                        throw new InvalidOperationException("Ministral llama-server cleanup failed: " + cleanupError);
                }
            }

            currentPhase = "Preflight";
            await RunPhaseAsync("preflight", _ => Task.CompletedTask).ConfigureAwait(false);

            currentPhase = "Smoke";
            var smokeMarkerPath = Path.Combine(acceptanceRoot, MinistralSmokeMarkerName);
            WriteMinistralAttemptMarker(smokeMarkerPath, new
            {
                schema = 1,
                candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelSha256 = localSha256,
                requestCount = 1,
                prompt = "Antworte ausschließlich mit dem Wort AETHER.",
                startedAtUtc = DateTimeOffset.UtcNow
            });
            await RunPhaseAsync("smoke", async _ =>
            {
                currentCase = "smoke";
                currentStage = "Initial";
                var prompt = "Antworte ausschließlich mit dem Wort AETHER.";
                var request = new FabricRequest(1, Guid.NewGuid(), "assistant-report", "de", prompt,
                    "ministral-smoke", model.Id, 8192, 64, 60, DataClassification.Normal);
                FabricResponse response;
                try
                {
                    response = await provider.CompleteMinistralAsync(model, request, "", null,
                        CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    requests.Add(new(requests.Count + 1, currentCase, currentStage, provider.LastObservation));
                    Save();
                }
                if (provider.LastObservation.HttpStatus != 200 ||
                    response.InputTokens is null || response.OutputTokens is null ||
                    !string.Equals(response.DoneReason, "stop", StringComparison.Ordinal) ||
                    !string.Equals(response.Json.Trim(), "AETHER", StringComparison.OrdinalIgnoreCase) ||
                    provider.LastObservation.ReasoningCharacters != 0)
                    throw new InvalidDataException("Ministral smoke failed its HTTP, response, finish, usage, or reasoning contract.");
                currentCase = null;
                currentStage = null;
                Save();
            }).ConfigureAwait(false);
            WriteJsonAtomically(smokeMarkerPath, new
            {
                schema = 1,
                candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelSha256 = localSha256,
                requestCount = requests.Count(item => item.CaseId == "smoke"),
                status = "COMPLETED",
                completedAtUtc = DateTimeOffset.UtcNow
            });

            currentPhase = "Golden";
            var goldenMarkerPath = Path.Combine(acceptanceRoot, MinistralGoldenMarkerName);
            WriteMinistralAttemptMarker(goldenMarkerPath, new
            {
                schema = 1,
                candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelSha256 = localSha256,
                goldenCases = 18,
                warmupRequests = 0,
                startedAtUtc = DateTimeOffset.UtcNow
            });
            await RunPhaseAsync("golden", async runtime =>
            {
                var hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                using var scheduler = new AetherInferenceScheduler(
                    new AetherResourceGovernor(() => hardware,
                        async (_, token) => hardware = await ReadHardwareAsync(token).ConfigureAwait(false)),
                    new AetherModelTelemetry(), 1, providerControlsInferenceDeadline: true);
                var assistant = new AetherAssistant(scheduler);
                foreach (var goldenCase in goldenCases)
                {
                    currentCase = goldenCase.Id;
                    var before = await CaptureSmokeResourcesAsync(metrics, resourceGate,
                        CancellationToken.None).ConfigureAwait(false);
                    resourceSamples.Add(before);
                    Save();
                    async Task<FabricResponse> Inference(FabricModel requestedModel, FabricRequest request,
                        CancellationToken token)
                    {
                        currentStage = IsRepair(request.Prompt) ? "Repair" : "Initial";
                        try
                        {
                            return await provider.CompleteMinistralAsync(requestedModel, request,
                                AetherPromptRegistry.InstructionFor(request.Task, request.Prompt),
                                AetherPromptRegistry.OllamaFormatFor(request.Task, request.Prompt), token)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            requests.Add(new(requests.Count + 1, goldenCase.Id, currentStage, provider.LastObservation));
                            Save();
                        }
                    }
                    var result = await RunCaseAsync(assistant, provider, model, goldenCase, "D",
                        PromptStrategy.Reduced, CancellationToken.None,
                        actorPrefix: "Ministral3",
                        acceptanceInference: Inference,
                        modelResident: (_, _) => Task.FromResult(runtime.IsOwnedListenerAlive()),
                        validateQwenNonThinking: false,
                        forceQwenNonThinking: false).ConfigureAwait(false);
                    if (result.Transcripts.Count(trace => trace.Stage == "Repair") > 1)
                        throw new InvalidDataException("The one-repair Golden contract was exceeded.");
                    var after = await CaptureSmokeResourcesAsync(metrics, resourceGate,
                        CancellationToken.None).ConfigureAwait(false);
                    resourceSamples.Add(after);
                    cases.Add(new(goldenCase.Id, result, before, after, runtime.Snapshot()));
                    currentCase = null;
                    currentStage = null;
                    Save();
                    hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);

            if (cases.Count != 18)
                throw new InvalidDataException("Ministral Golden run did not complete all 18 cases.");
            summary = SummarizeVariant("D", "Reduced",
                "temperature=0; top_k=20; top_p=0.95; min_p=0; presence_penalty=1.5; repeat_penalty=1; repeat_last_n=64; seed omitted; ctx=8192; max=1536",
                cases.Select(item => item.Result).ToImmutableArray(), 18, providerFailures);
            modelDecision = summary.ModelQualityPasses == 18 && summary.Fallbacks == 0
                ? "MINISTRAL 3 8B SMALL-TIER QUALIFIED"
                : summary.ModelQualityPasses > 0 ? "MINISTRAL 3 8B BORDERLINE"
                : "MINISTRAL 3 8B NOT QUALIFIED";
            runtimeDecision = "LLAMA.CPP RUNTIME QUALIFIED FOR AETHER LOCAL AI";
            finalStatus = modelDecision;
            currentPhase = "Completed";
            WriteJsonAtomically(smokeMarkerPath, new
            {
                schema = 1, candidate.CandidateId, candidateLockSha256 = candidate.LockSha256,
                modelSha256 = localSha256, requestCount = 1, status = "COMPLETED",
                completedAtUtc = DateTimeOffset.UtcNow
            });
            WriteJsonAtomically(goldenMarkerPath, new
            {
                schema = 1, candidate.CandidateId, candidateLockSha256 = candidate.LockSha256,
                modelSha256 = localSha256, goldenCases = 18, completedCases = cases.Count,
                requestCount = requests.Count(item => item.CaseId != "smoke"),
                status = "COMPLETED", completedAtUtc = DateTimeOffset.UtcNow
            });
            completedAt = DateTimeOffset.UtcNow;
            Save();
        }
        catch (Exception ex)
        {
            failure = DescribeFailure(ex);
            finalStatus = currentPhase == "CandidateLock"
                ? "MINISTRAL CANDIDATE LOCK INVALID"
                : ex is InvalidDataException { Message: var message } &&
                    message.StartsWith("MINISTRAL CANDIDATE LOCK INVALID", StringComparison.Ordinal)
                ? "MINISTRAL CANDIDATE LOCK INVALID"
                : ex is InvalidDataException identityMismatch &&
                    identityMismatch.Message.StartsWith("MINISTRAL DOWNLOAD IDENTITY MISMATCH", StringComparison.Ordinal)
                ? "MINISTRAL DOWNLOAD IDENTITY MISMATCH"
                : currentPhase == "Preflight" ||
                    ex is InvalidDataException compatibilityFailure &&
                    compatibilityFailure.Message.StartsWith("MINISTRAL 3 8B RUNTIME COMPATIBILITY FAILED", StringComparison.Ordinal)
                ? "MINISTRAL 3 8B RUNTIME COMPATIBILITY FAILED"
                : "MINISTRAL 3 8B QUALIFICATION TECHNICALLY FAILED";
            completedAt = DateTimeOffset.UtcNow;
            if (candidate is not null && runRoot is null)
            {
                runRoot = Path.Combine(acceptanceRoot,
                    $"llama-b12631-ministral3-blocked-{started:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(runRoot);
                phaseReportPath = Path.Combine(runRoot, "qualification-report.json");
                reportPath = phaseReportPath;
            }
            if (reportPath.Length != 0)
            {
                try { Save(); }
                catch (Exception reportError)
                {
                    Console.Error.WriteLine("Ministral report persistence failed: " + DescribeFailure(reportError));
                }
            }
        }

        if (reportPath.Length != 0 && File.Exists(reportPath))
        {
            var artifactJson = Path.Combine(artifactRoot, "aether-ministral3-8b-qualification.json");
            using var finalReport = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            WriteJsonAtomically(artifactJson, finalReport.RootElement);
            var artifactMarkdown = Path.Combine(artifactRoot, "aether-ministral3-8b-qualification-report.md");
            File.WriteAllText(artifactMarkdown, BuildMinistralQualificationMarkdown(
                finalStatus ?? "MINISTRAL 3 8B QUALIFICATION TECHNICALLY FAILED",
                runRoot, candidate, localSha256, ggufMetadata, summary, modelDecision,
                cases.Select(item => item.Result).ToImmutableArray(), phiBaseline,
                File.Exists(Path.Combine(acceptanceRoot, MinistralDownloadMarkerName)),
                failure, requests, phases), new UTF8Encoding(false));
        }
        Console.WriteLine($"{finalStatus ?? "MINISTRAL 3 8B QUALIFICATION TECHNICALLY FAILED"}; cases={cases.Count}/18; report={reportPath}");
        return modelDecision is not null ? 0 : 1;
    }

    private static string BuildMinistralQualificationMarkdown(string status, string? runRoot,
        MinistralCandidate? candidate, string? localSha256, MinistralGgufMetadata? metadata,
        VariantReport? summary, string? modelDecision, ImmutableArray<CaseResult> results,
        (string ModelId, int DirectPasses, int RepairPasses, int Fallbacks) phiBaseline,
        bool downloadAttempted,
        string? failure, IReadOnlyCollection<LlamaRequestRecord> requests,
        IReadOnlyCollection<LlamaPhaseRecord> phases)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# AETHER Ministral 3 8B Qualification Report");
        builder.AppendLine();
        builder.AppendLine("## Decision");
        builder.AppendLine();
        builder.AppendLine($"**{status}**");
        if (modelDecision is not null) builder.AppendLine($"**Model decision: {modelDecision}**");
        builder.AppendLine();
        builder.AppendLine($"- RunRoot: `{runRoot ?? "not created"}`");
        builder.AppendLine($"- Candidate: `{candidate?.CandidateId ?? "invalid lock"}`");
        builder.AppendLine($"- Download attempts: `{(downloadAttempted ? 1 : 0)}` (one-shot marker is persisted under LocalAI.Acceptance)");
        builder.AppendLine($"- Runtime: `llama.cpp {MinistralRuntimeBuild}` / `{MinistralRuntimeCommit}`; Windows x64, CUDA 13.5");
        builder.AppendLine($"- Published SHA-256: `{candidate?.PublishedSha256 ?? "not available"}`");
        builder.AppendLine($"- Locally verified SHA-256: `{localSha256 ?? "not verified"}`");
        builder.AppendLine($"- Requests: `{requests.Count}`; Golden cases: `{results.Length}/18`");
        if (failure is not null) builder.AppendLine($"- Failure: `{failure}`");
        builder.AppendLine();
        if (metadata is not null)
        {
            builder.AppendLine("## Verified GGUF metadata");
            builder.AppendLine();
            builder.AppendLine($"- Version `{metadata.Version}`, architecture `{metadata.Architecture}`, name `{metadata.Name}`");
            builder.AppendLine($"- Tensor count `{metadata.TensorCount}`, file type `{metadata.FileType}` (Q4_K_M)");
            builder.AppendLine($"- Parameters `{metadata.ParameterCount}`, blocks `{metadata.BlockCount}`, context `{metadata.ContextLength}`, KV heads `{metadata.KvHeadCount}`");
            builder.AppendLine($"- Tokenizer `{metadata.TokenizerModel}`; {metadata.TokenCount} tokens; BOS `{metadata.BosToken}` / EOS `{metadata.EosToken}`");
            builder.AppendLine($"- Embedded chat template `{metadata.ChatTemplateCharacters}` chars, SHA-256 `{metadata.ChatTemplateSha256}`; system prompt supported: `{metadata.SystemPromptSupported}`");
            builder.AppendLine($"- Vision tensors: `{metadata.VisionTensorCount}`; separate projectors were not selected.");
            builder.AppendLine();
        }
        if (summary is not null)
        {
            builder.AppendLine("## Golden results");
            builder.AppendLine();
            builder.AppendLine($"- Direct quality passes: `{summary.DirectModelPasses}`; repair quality passes: `{summary.RepairPasses}`; fallbacks: `{summary.Fallbacks}`");
            builder.AppendLine($"- Initial validation rejections: `{summary.RejectedInitialAnswers}`; model-quality passes: `{summary.ModelQualityPasses}/18`; product-answer passes: `{summary.ProductAnswerPasses}/18`");
            builder.AppendLine($"- Tokens: `{summary.TotalInputTokens}` input, `{summary.TotalOutputTokens}` output.");
            builder.AppendLine($"- Existing Phi D comparison: `{phiBaseline.ModelId}`, direct `{phiBaseline.DirectPasses}`, repair `{phiBaseline.RepairPasses}`, fallbacks `{phiBaseline.Fallbacks}`.");
            builder.AppendLine("- Qwen3.5 4B reference: 0 direct / 0 repair quality passes, 17 fallbacks, 12/18 accepted final product answers. Qwen3.5 2B: 0 / 0 / 17.");
            builder.AppendLine("- Contradictions and missing limitations are not separately instrumented by the existing harness; no zero values are inferred.");
            builder.AppendLine("- Required-signal misses and forbidden-signal hits are stored per case as quality failures; these are benchmark signal proxies, not separately adjudicated false-negative/false-positive labels.");
            builder.AppendLine();
        }
        if (results.Length > 0)
        {
            builder.AppendLine("## Per-case summary");
            builder.AppendLine();
            builder.AppendLine("| Case | Intent | Initial | Repair | Fallback | TTFT (s) | Generation (s) | Input / output tokens |");
            builder.AppendLine("|---|---|---|---|---:|---:|---:|---:|");
            foreach (var item in results)
                builder.AppendLine($"| {item.CaseId} | {item.Intent} | {item.InitialValidation} | {item.RepairResult} | {item.Fallback} | {item.FirstTokenSeconds?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} | {item.GenerationSeconds?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} | {item.InitialInputTokens}/{item.InitialOutputTokens} |");
            builder.AppendLine();
        }
        builder.AppendLine("## Phases and cleanup");
        builder.AppendLine();
        foreach (var phase in phases)
            builder.AppendLine($"- `{phase.Name}`: PID `{phase.ProcessId}`, listener removed `{phase.ListenerRemoved}`, exit `{phase.ExitCode}`, model hash before/after `{phase.ModelHashBefore}` / `{phase.ModelHashAfter}`, cleanup failure `{phase.CleanupFailure ?? "none"}`.");
        builder.AppendLine();
        builder.AppendLine("The complete streamed request observations, per-case records, resource samples, and phase data are in [aether-ministral3-8b-qualification.json](./aether-ministral3-8b-qualification.json).");
        return builder.ToString();
    }
}
