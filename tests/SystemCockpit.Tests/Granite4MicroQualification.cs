using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;

internal static partial class PhiModelDecisionBenchmark
{
    private const string GraniteCandidateId = "granite-4.0-micro-3b-ibm-q4-k-m-55cded3dcb8a";
    private const string GraniteModelId = "granite-4.0-micro-3b";
    private const string GraniteModelAlias = "granite-4.0-micro-3b";
    private const string GraniteStoreName = "granite4-micro-q4km-97c417dcc053";
    private const string GranitePartialStoreName = GraniteStoreName + ".partial";
    private const string GraniteDownloadMarkerName = "granite4-micro-download-attempt.json";
    private const string GraniteFinalizationMarkerName = "granite4-micro-existing-download-finalization.json";
    private const string GranitePreflightMarkerName = "granite4-micro-preflight-attempt.json";
    private const string GraniteSmokeMarkerName = "granite4-micro-smoke-attempt.json";
    private const string GraniteGoldenMarkerName = "granite4-micro-golden-attempt.json";
    private const string GraniteContinuationMarkerName = "granite4-micro-qualification-continuation-attempt.json";
    private const string GraniteValidSmokeContinuationMarkerName =
        "granite4-micro-invalidated-smoke-continuation-attempt.json";
    private const string GraniteValidSmokeMarkerName = "granite4-micro-valid-smoke-attempt.json";
    private const string GraniteValidGoldenMarkerName = "granite4-micro-valid-golden-attempt.json";
    private const string GraniteValidSmokeContinuationReason =
        "Previous smoke invalidated because it sent AETHER context JSON plus assistant-report schema instead of the defined direct one-word request.";
    private const string GraniteValidSmokeQualificationJsonName =
        "aether-granite4-micro-qualification-valid-continuation.json";
    private const string GraniteValidSmokeQualificationMarkdownName =
        "aether-granite4-micro-qualification-valid-continuation.md";
    private const string GraniteOfflinePathContinuationMarkerName =
        "granite4-micro-offline-path-continuation-attempt.json";
    private const string GraniteOfflinePathSmokeMarkerName =
        "granite4-micro-offline-path-smoke-attempt.json";
    private const string GraniteOfflinePathGoldenMarkerName =
        "granite4-micro-offline-path-golden-attempt.json";
    private const string GraniteOfflinePathQualificationJsonName =
        "aether-granite4-micro-qualification-offline-path-continuation.json";
    private const string GraniteOfflinePathQualificationMarkdownName =
        "aether-granite4-micro-qualification-offline-path-continuation.md";
    private const string GraniteOfflinePathSmokeReportJsonName =
        "aether-granite4-micro-offline-path-smoke-continuation.json";
    private const string GraniteOfflinePathSmokeReportMarkdownName =
        "aether-granite4-micro-offline-path-smoke-continuation.md";
    private const string GraniteFinalGoldenContinuationMarkerName =
        "granite4-micro-final-golden-continuation-attempt.json";
    private const string GraniteFinalGoldenMarkerName =
        "granite4-micro-final-golden-attempt.json";
    private const string GraniteFinalGoldenQualificationJsonName =
        "aether-granite4-micro-final-golden-qualification.json";
    private const string GraniteFinalGoldenQualificationMarkdownName =
        "aether-granite4-micro-final-golden-qualification.md";
    private const string GraniteValidSmokeReportJsonName =
        "aether-granite4-micro-valid-smoke-continuation.json";
    private const string GraniteValidSmokeReportMarkdownName =
        "aether-granite4-micro-valid-smoke-continuation.md";
    private const string GraniteRuntimeBuild = "b12631";
    private const string GraniteRuntimeCommit = "e300919cc704ddde3a8a8346a8714f57eeeee71b";
    private const string GraniteSourceRevision = "55cded3dcb8ab9f0fdd5373f4e960ffb7fda1c61";
    private const string GraniteAssetCommit = "a78efa9f873d675d25dc100e8d99ce14a78b7439";
    private const string GraniteBaseModelRevision = "56111ae135df9c53a78c99028e7bc24035a9e979";
    private const string GraniteExpectedSha256 =
        "97c417dcc0534b0737c74016fb2af083cb17c3b51eaac621192d23961b7024eb";
    private const string GraniteExpectedChatTemplateSha256 =
        "9524df67b77a7b25a2dfee898f75b316a157eb9d855b51e32aeac79d7c8a83ce";
    private const long GraniteExpectedFileSize = 2099502528;
    private const int GraniteContextTokens = 8192;
    private const int GraniteSmokeMaximumOutputTokens = 64;
    private const string GraniteMinimalSmokeSystemPrompt =
        "You are a helpful assistant. Please ensure responses are professional, accurate, and safe.";
    private const string GraniteMinimalSmokeUserPrompt =
        "Antworte ausschließlich mit dem Wort AETHER.";
    private const int GraniteMaximumOutputTokens = 1536;
    private const long GraniteStartupComputeEstimateBytes = 512L << 20;

    private sealed record GraniteCandidate(
        string CandidateId,
        string SourceRepository,
        string SourceRevision,
        string AssetCommit,
        string BaseModelRevision,
        string FileName,
        long FileSize,
        string PublishedSha256,
        string XetHash,
        Uri DownloadUrl,
        string LockSha256,
        string LockPath);

    private sealed record GraniteGgufMetadata(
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
        ImmutableArray<long> KvHeadCountsByLayer,
        string TokenizerModel,
        int BosTokenId,
        int EosTokenId,
        string BosToken,
        string EosToken,
        bool AddBosToken,
        int TokenCount,
        string ChatTemplateSha256,
        int ChatTemplateCharacters,
        bool SystemPromptSupported,
        bool DefaultSystemPromptSupported,
        bool UserPromptSupported,
        bool AssistantGenerationPromptSupported,
        bool EndOfTurnTokenSupported,
        bool ContainsThinkingSwitch,
        ImmutableDictionary<string, int> TensorTypes,
        string FirstBlockTensor,
        string LastBlockTensor,
        int VisionTensorCount);

    private sealed record GraniteGpuAllocation(
        int OffloadedLayers,
        int TotalLayers,
        long ModelWeightsBytes,
        long KvCacheBytes,
        long ComputeBufferBytes,
        long TotalResidentBytes);

    private sealed record GraniteAssistantPromptContract(
        string PromptHash,
        ImmutableArray<Guid> AllowedEvidenceIds,
        JsonElement Schema);

    private sealed record GranitePhaseResult(
        string Name,
        string RunRoot,
        GraniteGpuAllocation Allocation,
        ProviderSmokeResources ResourcesAfterLoad,
        FabricResourceDecision PostLoadDecision);

    private sealed record GraniteAttemptArtifactNames(
        string SmokeMarker,
        string GoldenMarker,
        string QualificationJson,
        string QualificationMarkdown);

    private sealed record GranitePriorGoldenEvidence(
        string ReportPath,
        string RunId,
        string GoldenRunRoot,
        string Failure,
        int CompletedCases,
        int GoldenRequests,
        string SmokeResponse,
        int SmokeHttpStatus,
        string SmokeFinishReason,
        int SmokeReasoningCharacters,
        DateTimeOffset StaleSnapshotCapturedAt,
        DateTimeOffset StaleSnapshotExpiredAt,
        DateTimeOffset CleanupStartedAt);

    private static GranitePriorGoldenEvidence ReadGranitePriorGoldenEvidence(
        string reportPath, string markerPath, GraniteCandidate candidate)
    {
        if (!Path.IsPathFullyQualified(reportPath) || !File.Exists(reportPath) ||
            !File.Exists(markerPath))
            throw new InvalidDataException("The preserved Granite smoke and partial Golden reports are incomplete.");
        using var report = JsonDocument.Parse(File.ReadAllBytes(reportPath));
        using var marker = JsonDocument.Parse(File.ReadAllBytes(markerPath));
        var goldenMarkerPath = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            GraniteOfflinePathGoldenMarkerName);
        if (!File.Exists(goldenMarkerPath))
            throw new InvalidDataException("The preserved Granite Golden phase marker is missing.");
        using var goldenMarkerDocument = JsonDocument.Parse(File.ReadAllBytes(goldenMarkerPath));
        var root = report.RootElement;
        var requests = root.GetProperty("requests");
        var goldenRequests = requests.EnumerateArray().Count(request =>
            request.GetProperty("phase").GetString() == "Golden" &&
            request.TryGetProperty("httpRequestConfirmed", out var confirmed) &&
            confirmed.ValueKind == JsonValueKind.True);
        var smokeRequest = requests.EnumerateArray().SingleOrDefault(request =>
            request.GetProperty("phase").GetString() == "Smoke");
        var smoke = root.GetProperty("smoke");
        var smokeResponse = smoke.GetProperty("response");
        var smokeObservation = smokeRequest.GetProperty("observation");
        var cases = root.GetProperty("cases");
        var failure = root.GetProperty("failure").GetString() ?? "";
        var blockedDecision = root.GetProperty("resourceContract").GetProperty("decisions")
            .EnumerateArray().Select(item => item.GetProperty("decision"))
            .First(decision => decision.GetProperty("snapshotFreshness").GetInt32() ==
                (int)FabricSnapshotFreshness.Expired);
        var sourceSample = root.GetProperty("resourceContract").GetProperty("samples")
            .EnumerateArray().Single(sample =>
                sample.GetProperty("freeRamBytes").GetInt64() ==
                    blockedDecision.GetProperty("freeRamBytes").GetInt64() &&
                sample.GetProperty("freeVramBytes").GetInt64() ==
                    blockedDecision.GetProperty("freeVramBytes").GetInt64());
        var staleSnapshotCapturedAt = sourceSample.GetProperty("capturedAt").GetDateTimeOffset();
        var goldenPhase = root.GetProperty("phases").EnumerateArray().Single(phase =>
            phase.GetProperty("name").GetString() == "Golden");
        var cleanupStartedAt = goldenPhase.GetProperty("cleanupStartedAt").GetDateTimeOffset();
        var hasExactFailedCheckTime = blockedDecision.TryGetProperty("resourceCheckAt", out _);
        var goldenRunRoot = root.GetProperty("goldenRunRoot").GetString() ?? "";
        var priorMarker = marker.RootElement;
        var priorGoldenMarker = goldenMarkerDocument.RootElement;
        if (root.GetProperty("status").GetString() !=
                "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED" ||
            root.GetProperty("candidateLockSha256").GetString() != candidate.LockSha256 ||
            root.GetProperty("modelStore").GetProperty("localSha256").GetString() !=
                candidate.PublishedSha256 ||
            root.GetProperty("currentPhase").GetString() != "Golden" ||
            root.GetProperty("currentCase").GetString() != "anomalies-clear" ||
            root.GetProperty("currentStage").GetString() != "Initial" ||
            !failure.Contains("FabricResourceException: Hardwaremessung ist abgelaufen.",
                StringComparison.Ordinal) ||
            root.GetProperty("benchmark").GetProperty("completedCases").GetInt32() != 4 ||
            cases.GetArrayLength() != 4 || goldenRequests != 8 ||
            requests.GetArrayLength() != 9 || !smoke.GetProperty("passed").GetBoolean() ||
            smoke.GetProperty("visibleResponse").GetString()?.Trim() != "AETHER" ||
            smokeResponse.GetProperty("doneReason").GetString() != "stop" ||
            smokeObservation.GetProperty("httpStatus").GetInt32() != 200 ||
            smokeObservation.GetProperty("reasoningCharacters").GetInt32() != 0 ||
            goldenRunRoot.Length == 0 ||
            cleanupStartedAt <= staleSnapshotCapturedAt + AetherResourceGovernor.SnapshotLifetime ||
            hasExactFailedCheckTime ||
            goldenPhase.GetProperty("listenerRemoved").ValueKind != JsonValueKind.True ||
            goldenPhase.GetProperty("modelHashBefore").GetString() != candidate.PublishedSha256 ||
            goldenPhase.GetProperty("modelHashAfter").GetString() != candidate.PublishedSha256 ||
            priorMarker.GetProperty("status").GetString() !=
                "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED" ||
            priorMarker.GetProperty("goldenRequests").GetInt32() != 8 ||
            priorMarker.GetProperty("completedCases").GetInt32() != 4 ||
            priorMarker.GetProperty("retryAllowed").GetBoolean() ||
            priorMarker.GetProperty("resumeAllowed").GetBoolean() ||
            priorGoldenMarker.GetProperty("status").GetString() != "FAILED" ||
            priorGoldenMarker.GetProperty("runRoot").GetString() != goldenRunRoot ||
            priorGoldenMarker.GetProperty("requestCount").GetInt32() != 8 ||
            priorGoldenMarker.GetProperty("completedCases").GetInt32() != 4 ||
            priorGoldenMarker.GetProperty("listenerRemoved").ValueKind != JsonValueKind.True ||
            priorGoldenMarker.GetProperty("modelHashBefore").GetString() != candidate.PublishedSha256 ||
            priorGoldenMarker.GetProperty("modelHashAfter").GetString() != candidate.PublishedSha256)
            throw new InvalidDataException(
                "The prior report does not prove a passed smoke and a technical 4/18 Golden stop with eight confirmed requests.");
        return new(reportPath, root.GetProperty("runId").GetString() ?? "",
            goldenRunRoot, failure, cases.GetArrayLength(), goldenRequests,
            smoke.GetProperty("visibleResponse").GetString() ?? "",
            smokeObservation.GetProperty("httpStatus").GetInt32(),
            smokeResponse.GetProperty("doneReason").GetString() ?? "",
            smokeObservation.GetProperty("reasoningCharacters").GetInt32(),
            staleSnapshotCapturedAt, staleSnapshotCapturedAt + AetherResourceGovernor.SnapshotLifetime,
            cleanupStartedAt);
    }

    public static int ValidateGraniteFinalGoldenPriorEvidence(string lockPath,
        string priorReportPath)
    {
        var candidate = ReadGraniteCandidateLock(lockPath);
        var artifactRoot = Path.GetFullPath("artifacts");
        var expectedPriorReport = Path.Combine(artifactRoot,
            GraniteOfflinePathQualificationJsonName);
        if (!PathEquals(Path.GetFullPath(priorReportPath), expectedPriorReport))
            throw new InvalidDataException(
                "The final Golden evidence contract requires the preserved offline-path report.");
        var prior = ReadGranitePriorGoldenEvidence(expectedPriorReport,
            Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
                GraniteOfflinePathContinuationMarkerName), candidate);
        if (prior.CompletedCases != 4 || prior.GoldenRequests != 8 ||
            prior.SmokeResponse.Trim() != "AETHER" ||
            prior.SmokeFinishReason != "stop" ||
            prior.StaleSnapshotExpiredAt - prior.StaleSnapshotCapturedAt !=
                AetherResourceGovernor.SnapshotLifetime)
            throw new InvalidDataException(
                "The preserved Granite evidence does not meet the final Golden continuation contract.");
        return 1;
    }

    private static GraniteCandidate ReadGraniteCandidateLock(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new InvalidDataException("GRANITE CANDIDATE LOCK INVALID: lock missing or path is not absolute.");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        var gguf = root.GetProperty("gguf");
        var runtime = root.GetProperty("qualifiedRuntime");
        var baseModel = root.GetProperty("baseModel");
        var digest = gguf.GetProperty("publishedSha256").GetString() ?? "";
        var fileName = gguf.GetProperty("fileName").GetString() ?? "";
        var sourceRevision = root.GetProperty("sourceRevision").GetString() ?? "";
        var downloadUrlText = gguf.GetProperty("downloadUrl").GetString() ?? "";
        if (root.GetProperty("schemaVersion").GetInt32() != 1 ||
            root.GetProperty("candidateId").GetString() != GraniteCandidateId ||
            root.GetProperty("downloadState").GetString() != "NOT_DOWNLOADED" ||
            root.GetProperty("sourceOwner").GetString() != "ibm-granite" ||
            root.GetProperty("sourceRepository").GetString() != "ibm-granite/granite-4.0-micro-GGUF" ||
            sourceRevision != GraniteSourceRevision ||
            root.GetProperty("assetCommit").GetString() != GraniteAssetCommit ||
            root.GetProperty("modelName").GetString() != "IBM Granite 4.0 Micro 3B Instruct" ||
            root.GetProperty("architecture").GetString() != "granite" ||
            root.GetProperty("parameterClass").GetString() != "3B" ||
            root.GetProperty("license").GetString() != "Apache-2.0" ||
            baseModel.GetProperty("repository").GetString() != "ibm-granite/granite-4.0-micro" ||
            baseModel.GetProperty("revision").GetString() != GraniteBaseModelRevision ||
            baseModel.GetProperty("architecture").GetString() !=
                "GraniteMoeHybridForCausalLM; GGUF export architecture is granite" ||
            gguf.GetProperty("repository").GetString() != "ibm-granite/granite-4.0-micro-GGUF" ||
            gguf.GetProperty("revision").GetString() != GraniteSourceRevision ||
            gguf.GetProperty("fileCommit").GetString() != GraniteAssetCommit ||
            gguf.GetProperty("assetPath").GetString() != fileName ||
            fileName != "granite-4.0-micro-Q4_K_M.gguf" ||
            gguf.GetProperty("quantization").GetString() != "Q4_K_M" ||
            gguf.GetProperty("fileSizeBytes").GetInt64() != GraniteExpectedFileSize ||
            !digest.Equals(GraniteExpectedSha256, StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(digest, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant) ||
            !gguf.GetProperty("textOnly").GetBoolean() ||
            !gguf.GetProperty("visionExcluded").GetBoolean() ||
            gguf.GetProperty("projectorSelected").GetBoolean() ||
            runtime.GetProperty("build").GetString() != GraniteRuntimeBuild ||
            runtime.GetProperty("commit").GetString() != GraniteRuntimeCommit ||
            runtime.GetProperty("modelLoadTestPerformed").GetBoolean())
            throw new InvalidDataException("GRANITE CANDIDATE LOCK INVALID: pinned identity or runtime contract differs.");

        if (Path.GetFileName(fileName) != fileName ||
            !Uri.TryCreate(downloadUrlText, UriKind.Absolute, out var downloadUrl) ||
            downloadUrl.Scheme != Uri.UriSchemeHttps ||
            downloadUrl.Host != "huggingface.co" ||
            downloadUrl.UserInfo.Length != 0 ||
            downloadUrl.Query.Length != 0 ||
            downloadUrl.Fragment.Length != 0 ||
            downloadUrl.AbsolutePath !=
                $"/ibm-granite/granite-4.0-micro-GGUF/resolve/{GraniteSourceRevision}/{fileName}")
            throw new InvalidDataException("GRANITE CANDIDATE LOCK INVALID: download URL is not the pinned official asset.");

        return new(root.GetProperty("candidateId").GetString()!,
            root.GetProperty("sourceRepository").GetString()!, sourceRevision,
            root.GetProperty("assetCommit").GetString()!, GraniteBaseModelRevision,
            fileName, GraniteExpectedFileSize, GraniteExpectedSha256,
            gguf.GetProperty("xetHash").GetString()!, downloadUrl,
            LlamaAcceptanceRuntime.HashFile(path), Path.GetFullPath(path));
    }

    private static FabricModel CreateGraniteModel(GraniteCandidate candidate, string? modelPath = null)
    {
        var model = new FabricModel(GraniteModelId, candidate.SourceRevision,
            "IBM Granite 4.0 Micro 3B Instruct", "Q4_K_M", "Apache-2.0",
            new Uri("https://huggingface.co/" + candidate.SourceRepository),
            candidate.PublishedSha256,
            ["en", "de", "es", "fr", "ja", "pt", "ar", "cs", "it", "ko", "nl", "zh"],
            131072, candidate.FileSize, candidate.FileSize,
            FabricTrust.OperatorApproved, true, true, true,
            "llama.cpp b12631", modelPath)
        {
            FallbackModelId = AetherModelRegistry.Fallback.Id
        };
        AetherModelRegistry.Validate(model);
        return model;
    }

    private static GraniteGgufMetadata ReadGraniteGguf(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, new UTF8Encoding(false, true), leaveOpen: true);
        if (Encoding.ASCII.GetString(ReadExact(reader, 4)) != "GGUF")
            throw new InvalidDataException("Granite GGUF magic is invalid.");
        var version = reader.ReadUInt32();
        var tensorCount = reader.ReadUInt64();
        var metadataCount = reader.ReadUInt64();
        if (version is < 2 or > 3 || tensorCount is 0 or > 1_000_000 ||
            metadataCount is 0 or > 100_000)
            throw new InvalidDataException("Granite GGUF header version or counts are unsupported.");

        var metadata = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (ulong index = 0; index < metadataCount; index++)
        {
            var key = ReadGgufString(reader, retain: true)
                ?? throw new InvalidDataException("Granite GGUF metadata key is missing.");
            var type = reader.ReadUInt32();
            metadata.Add(key, ReadGgufValue(reader, type,
                retainStringArray: key == "tokenizer.ggml.tokens",
                retainNumericArray: key == "granite.attention.head_count_kv"));
        }

        var tensorTypes = new Dictionary<string, int>(StringComparer.Ordinal);
        var firstBlockTensor = "";
        var lastBlockTensor = "";
        var visionTensors = 0;
        for (ulong index = 0; index < tensorCount; index++)
        {
            var name = ReadGgufString(reader, retain: true)
                ?? throw new InvalidDataException("Granite GGUF tensor name is missing.");
            var dimensions = reader.ReadUInt32();
            if (dimensions is 0 or > 4)
                throw new InvalidDataException("Granite GGUF tensor has an invalid dimension count.");
            for (var dimension = 0; dimension < dimensions; dimension++)
                _ = reader.ReadUInt64();
            var type = reader.ReadUInt32();
            _ = reader.ReadUInt64();
            var typeKey = type.ToString(System.Globalization.CultureInfo.InvariantCulture);
            tensorTypes[typeKey] = tensorTypes.GetValueOrDefault(typeKey) + 1;
            if (name.StartsWith("blk.0.", StringComparison.Ordinal)) firstBlockTensor = name;
            if (name.StartsWith("blk.39.", StringComparison.Ordinal)) lastBlockTensor = name;
            if (name.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("mmproj", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("image", StringComparison.OrdinalIgnoreCase))
                visionTensors++;
        }

        var architecture = GetString(metadata, "general.architecture");
        var nameValue = GetString(metadata, "general.name");
        var fileType = GetGraniteLong(metadata, "general.file_type");
        var blockCount = GetGraniteLong(metadata, "granite.block_count");
        var contextLength = GetGraniteLong(metadata, "granite.context_length");
        var embeddingLength = GetGraniteLong(metadata, "granite.embedding_length");
        var attentionHeads = GetGraniteLong(metadata, "granite.attention.head_count");
        var kvHeadCountsByLayer = GetGraniteKvHeadCounts(
            metadata, "granite.attention.head_count_kv", blockCount);
        var kvHeads = kvHeadCountsByLayer.Distinct().Single();
        var tokenizerModel = GetString(metadata, "tokenizer.ggml.model");
        var bosId = checked((int)GetGraniteLong(metadata, "tokenizer.ggml.bos_token_id"));
        var eosId = checked((int)GetGraniteLong(metadata, "tokenizer.ggml.eos_token_id"));
        if (!metadata.TryGetValue("tokenizer.ggml.add_bos_token", out var addBosValue) ||
            addBosValue is not bool addBosToken)
            throw new InvalidDataException("Granite GGUF add-BOS metadata is missing or malformed.");
        var tokens = metadata.TryGetValue("tokenizer.ggml.tokens", out var tokenValue) &&
            tokenValue is List<string> tokenList
                ? tokenList : throw new InvalidDataException("Granite GGUF tokenizer tokens are missing or malformed.");
        var template = GetString(metadata, "tokenizer.chat_template");
        if (bosId < 0 || eosId < 0 || bosId >= tokens.Count || eosId >= tokens.Count ||
            string.IsNullOrWhiteSpace(template))
            throw new InvalidDataException("Granite GGUF tokenizer or chat-template metadata is incomplete.");
        var parameterCount = metadata.TryGetValue("general.parameter_count", out var parameterValue) &&
            parameterValue is not null
                ? Convert.ToInt64(parameterValue, System.Globalization.CultureInfo.InvariantCulture)
                : (long?)null;
        var userPromptSupported = template.Contains("user", StringComparison.OrdinalIgnoreCase) &&
            template.Contains("<|start_of_role|>", StringComparison.Ordinal) &&
            template.Contains("<|end_of_role|>", StringComparison.Ordinal);
        var assistantGenerationPromptSupported =
            template.Contains("add_generation_prompt", StringComparison.Ordinal) &&
            template.Contains("<|start_of_role|>assistant<|end_of_role|>",
                StringComparison.Ordinal);
        var defaultSystemPromptSupported =
            template.Contains(GraniteMinimalSmokeSystemPrompt, StringComparison.Ordinal);
        var endOfTurnTokenSupported =
            template.Contains("<|end_of_text|>", StringComparison.Ordinal);
        var result = new GraniteGgufMetadata(version, tensorCount, architecture, nameValue,
            parameterCount, fileType, blockCount, contextLength, embeddingLength, attentionHeads,
            kvHeads, kvHeadCountsByLayer, tokenizerModel, bosId, eosId, tokens[bosId], tokens[eosId],
            addBosToken, tokens.Count,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(template))).ToLowerInvariant(),
            template.Length, template.Contains("messages[0].role == 'system'", StringComparison.Ordinal),
            defaultSystemPromptSupported, userPromptSupported,
            assistantGenerationPromptSupported, endOfTurnTokenSupported,
            template.Contains("enable_thinking", StringComparison.OrdinalIgnoreCase),
            tensorTypes.ToImmutableDictionary(StringComparer.Ordinal),
            firstBlockTensor, lastBlockTensor, visionTensors);

        if (architecture != "granite" ||
            !nameValue.Contains("granite", StringComparison.OrdinalIgnoreCase) ||
            !nameValue.Contains("micro", StringComparison.OrdinalIgnoreCase) ||
            fileType != 15 || blockCount != 40 || contextLength != 131072 ||
            embeddingLength != 2560 || attentionHeads != 40 || kvHeads != 8 ||
            string.IsNullOrWhiteSpace(tokenizerModel) ||
            result.BosToken != "<|end_of_text|>" || result.EosToken != "<|end_of_text|>" ||
            result.AddBosToken ||
            template.Contains("{{", StringComparison.Ordinal) == false ||
            !result.SystemPromptSupported || !result.UserPromptSupported ||
            !result.DefaultSystemPromptSupported ||
            !result.AssistantGenerationPromptSupported || !result.EndOfTurnTokenSupported ||
            result.ContainsThinkingSwitch ||
            !result.TensorTypes.ContainsKey("12") || !result.TensorTypes.ContainsKey("14") ||
            firstBlockTensor.Length == 0 || lastBlockTensor.Length == 0 || visionTensors != 0)
            throw new InvalidDataException("Granite GGUF metadata differs from the pinned 3B text-only Q4_K_M candidate.");
        return result;
    }

    private static long GetGraniteLong(IReadOnlyDictionary<string, object?> metadata, string key)
    {
        if (!metadata.TryGetValue(key, out var value) || value is null)
            throw new InvalidDataException($"Required Granite GGUF metadata is missing: {key}");
        try
        {
            return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (InvalidCastException ex)
        {
            var detail = value is List<object?> values
                ? string.Join(",", values.Select(item => Convert.ToString(item,
                    System.Globalization.CultureInfo.InvariantCulture)))
                : value.ToString();
            throw new InvalidDataException(
                $"Granite GGUF metadata {key} has non-scalar type {value.GetType().Name}: {detail}.", ex);
        }
    }

    private static ImmutableArray<long> GetGraniteKvHeadCounts(
        IReadOnlyDictionary<string, object?> metadata, string key, long blockCount)
    {
        if (!metadata.TryGetValue(key, out var value) || value is null)
            throw new InvalidDataException($"Required Granite GGUF metadata is missing: {key}");
        IEnumerable<long> values = value switch
        {
            List<object?> array => array.Select(item =>
                Convert.ToInt64(item, System.Globalization.CultureInfo.InvariantCulture)),
            _ => Enumerable.Repeat(
                Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture),
                checked((int)blockCount))
        };
        var result = values.ToImmutableArray();
        if (result.Length != blockCount || result.Any(count => count <= 0))
            throw new InvalidDataException(
                $"Granite GGUF metadata {key} must provide one positive KV-head count per layer.");
        return result;
    }

    private static long EstimateGraniteKvCacheBytes(GraniteGgufMetadata metadata, int contextTokens)
    {
        if (metadata.BlockCount <= 0 || metadata.KvHeadCount <= 0 ||
            metadata.EmbeddingLength <= 0 || metadata.AttentionHeadCount <= 0 ||
            metadata.EmbeddingLength % metadata.AttentionHeadCount != 0 ||
            contextTokens is < 1 or > 65536)
            throw new InvalidDataException("Granite KV-cache inputs are incomplete or outside the AETHER contract.");
        return checked(metadata.KvHeadCountsByLayer.Sum() *
            (metadata.EmbeddingLength / metadata.AttentionHeadCount) *
            contextTokens * 2 * sizeof(ushort));
    }

    public static async Task<int> RunGraniteOfflineContractsAsync(string lockPath)
    {
        var candidate = ReadGraniteCandidateLock(lockPath);
        if (!PathEquals(Path.GetDirectoryName(candidate.LockPath)!,
                Path.GetFullPath("artifacts")) ||
            !PathEquals(candidate.LockPath,
                Path.GetFullPath(Path.Combine("artifacts", "aether-granite4-micro-3b-candidate-lock.json"))))
            throw new InvalidDataException("The Granite candidate lock must be the pinned workspace artifact.");
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(Path.GetFullPath(
            Path.Combine("artifacts", "llama-cpp-b12631-cuda13.5-candidate-lock.json")));

        var model = CreateGraniteModel(candidate);
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        var syntheticAllocation = ReadGraniteGpuAllocation("""
            load_tensors: offloaded 40/41 layers to GPU
            load_tensors: CUDA0 model buffer size = 2048.00 MiB
            llama_kv_cache: CUDA0 KV buffer size = 640.00 MiB
            sched_reserve: CUDA0 compute buffer size = 128.00 MiB
            """);
        Check(syntheticAllocation.OffloadedLayers == 40 &&
            syntheticAllocation.TotalLayers == 41 &&
            syntheticAllocation.ModelWeightsBytes == 2L * 1024 * 1024 * 1024 &&
            syntheticAllocation.KvCacheBytes == 640L * 1024 * 1024 &&
            syntheticAllocation.ComputeBufferBytes == 128L * 1024 * 1024,
            "Granite runtime allocation parser did not preserve the measured GPU buffers.");

        var instructionBody = JsonSerializer.SerializeToElement(
            LlamaAcceptanceProvider.CreateInstructionBody(model.Id, "system", "prompt", 1536,
                new { type = "object", properties = new { answer = new { type = "string" } } }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
        Check(instructionBody.GetProperty("model").GetString() == GraniteModelAlias &&
            !instructionBody.TryGetProperty("think", out _) &&
            !instructionBody.TryGetProperty("chat_template_kwargs", out _) &&
            !instructionBody.TryGetProperty("reasoning_format", out _),
            "Granite request serialization contains a Qwen/Mistral thinking parameter.");
        Check(instructionBody.GetProperty("temperature").GetInt32() == 0 &&
            instructionBody.GetProperty("top_k").GetInt32() == 20 &&
            instructionBody.GetProperty("top_p").GetDouble() == 0.95 &&
            instructionBody.GetProperty("min_p").GetInt32() == 0 &&
            instructionBody.GetProperty("presence_penalty").GetDouble() == 1.5 &&
            instructionBody.GetProperty("repeat_penalty").GetInt32() == 1 &&
            instructionBody.GetProperty("repeat_last_n").GetInt32() == 64 &&
            !instructionBody.TryGetProperty("seed", out _),
            "Granite request sampling differs from the existing AETHER baseline.");

        const long syntheticKvBytes = 640L << 20;
        var now = DateTimeOffset.UtcNow;
        var target = TargetInventory.Create("Synthetic Granite Golden Case",
            "granite-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var request = CreateGraniteRequest(model, target.Id, "synthetic resource request",
            GraniteContextTokens, 64);
        var promptContract = ValidateGraniteAssistantPrompt(request.Prompt);
        var smokeRequest = CreateGraniteMinimalSmokeRequest(model);
        var smokeBodyText = SerializeGraniteMinimalSmokeBody(model);
        using (var smokeBodyDocument = JsonDocument.Parse(smokeBodyText))
        {
            ValidateGraniteMinimalSmokeBody(smokeBodyDocument.RootElement);
            Check(smokeRequest.Prompt == GraniteMinimalSmokeUserPrompt &&
                smokeRequest.ContextTokens == GraniteContextTokens &&
                smokeRequest.MaximumOutputTokens == 64 &&
                !smokeBodyDocument.RootElement.TryGetProperty("response_format", out _),
                "Granite minimal smoke request wrapped or structured the direct user instruction.");
        }
        Check(promptContract.PromptHash == request.PromptHash &&
            promptContract.PromptHash == ValidateGraniteAssistantPrompt(
                request.Prompt).PromptHash &&
            promptContract.Schema.GetProperty("type").GetString() == "object" &&
            promptContract.Schema.GetProperty("properties").TryGetProperty("summary", out _) &&
            promptContract.Schema.GetProperty("properties").TryGetProperty("findings", out _) &&
            promptContract.Schema.GetProperty("properties").TryGetProperty("recommendations", out _),
            "Granite assistant-report prompt identity or required response schema is invalid.");

        var invalidSmokeBodies = new[]
        {
            LlamaAcceptanceProvider.CreateInstructionBody(model.Id, GraniteMinimalSmokeSystemPrompt,
                request.Prompt, GraniteSmokeMaximumOutputTokens, promptContract.Schema),
            LlamaAcceptanceProvider.CreateInstructionBody(model.Id, GraniteMinimalSmokeSystemPrompt,
                GraniteMinimalSmokeUserPrompt + " Bitte erläutere deine Antwort.",
                GraniteSmokeMaximumOutputTokens, schema: null)
        };
        foreach (var invalidBody in invalidSmokeBodies)
        {
            try
            {
                var invalidJson = JsonSerializer.SerializeToElement(invalidBody,
                    LlamaAcceptanceProvider.InstructionJsonOptions);
                ValidateGraniteMinimalSmokeBody(invalidJson);
                throw new InvalidOperationException(
                    "Granite minimal smoke accepted a wrapped/schema-constrained or changed prompt.");
            }
            catch (InvalidDataException)
            {
                assertions++;
            }
        }

        var noInferenceHandler = new LlamaFixtureHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("")
            }));
        using (var noInferenceClient = new HttpClient(noInferenceHandler)
               { Timeout = Timeout.InfiniteTimeSpan })
        {
            var noInferenceProvider = new LlamaAcceptanceProvider(noInferenceClient,
                new Uri("http://127.0.0.1:11973/"));
            foreach (var invalidPrompt in new[]
            {
                (Text: "Plain assistant-report text", Stage: "Granite-Preflight-Prompt", Field: "prompt"),
                (Text: "{\"allowedEvidenceIds\":[", Stage: "Granite-Preflight-Prompt", Field: "prompt"),
                (Text: "{\"allowedEvidenceIds\":\"not-an-array\"}",
                    Stage: "Promptvertrag", Field: "allowedEvidenceIds")
            })
            {
                try
                {
                    _ = await CompleteGraniteValidatedInstructionAsync(noInferenceProvider,
                        model, request with { Prompt = invalidPrompt.Text, PromptHash = "invalid" },
                        "system", CancellationToken.None).ConfigureAwait(false);
                    throw new InvalidOperationException("An invalid Granite assistant-report prompt was accepted.");
                }
                catch (FabricContractException ex)
                {
                    Check(ex.Stage == invalidPrompt.Stage && ex.Field == invalidPrompt.Field,
                        $"Invalid Granite prompt did not produce the expected controlled contract error: {ex.Diagnostic}");
                }
                Check(noInferenceHandler.Calls == 0,
                    "Invalid Granite assistant-report prompt triggered a model request.");
            }
        }
        var hardware = new FabricHardware(now, 64L << 30, 48L << 30, "Synthetic CPU", 24,
            "Synthetic GPU", 16L << 30, 12L << 30, null, null, null, 0,
            "", "", "", "", "", now);
        var startupEstimate = new FabricResourceEstimate(false, 0, model.RequiredRamBytes,
            candidate.FileSize + syntheticKvBytes + GraniteStartupComputeEstimateBytes,
            GraniteContextTokens, syntheticKvBytes, true, false,
            AetherResourceGovernor.DefaultRamSafetyReserveBytes,
            AetherResourceGovernor.DefaultVramSafetyReserveBytes);
        var governor = new AetherResourceGovernor(() => hardware);
        var startDecision = governor.Check(model, request, 1, FabricMode.LocalOnly, startupEstimate);
        Check(startDecision.ResourceDecision == "Allowed" &&
            startDecision.AdditionalRequiredVramBytes == candidate.FileSize +
                syntheticKvBytes + GraniteStartupComputeEstimateBytes,
            "Granite startup did not account for weights, context KV, and compute.");

        var residentBytes = candidate.FileSize + syntheticKvBytes + GraniteStartupComputeEstimateBytes;
        var residentEstimate = new FabricResourceEstimate(true, residentBytes, 0, 0,
            GraniteContextTokens, syntheticKvBytes, true, false,
            AetherResourceGovernor.DefaultRamSafetyReserveBytes,
            AetherResourceGovernor.DefaultVramSafetyReserveBytes);
        var residentDecision = governor.Check(model, request, 1, FabricMode.LocalOnly, residentEstimate);
        Check(residentDecision.ResourceDecision == "Allowed" &&
            residentDecision.ModelResidentBytes == residentBytes &&
            residentDecision.AdditionalRequiredVramBytes == 0 &&
            residentDecision.ParallelSlots == 1,
            "Granite resident model weights were double charged or a projector/extra slot was reserved.");
        try
        {
            var lowHardware = hardware with
            {
                AvailableVramBytes = AetherResourceGovernor.DefaultVramSafetyReserveBytes - 1
            };
            _ = new AetherResourceGovernor(() => lowHardware)
                .Check(model, request, 1, FabricMode.LocalOnly, residentEstimate);
            throw new InvalidOperationException("Granite resident inference below the VRAM reserve was allowed.");
        }
        catch (FabricResourceException ex) when (ex.Decision is
            { ResourceDecision: "Blocked", AdditionalRequiredVramBytes: 0 })
        {
            assertions++;
        }

        try
        {
            var unknownTask = smokeRequest with
            {
                Task = "unknown-acceptance-task",
                PromptHash = AetherPromptRegistry.HashFor(
                    "unknown-acceptance-task", smokeRequest.Prompt)
            };
            _ = governor.Check(model, unknownTask, 1, FabricMode.LocalOnly, residentEstimate);
            throw new InvalidOperationException("The resource guard accepted an unknown task.");
        }
        catch (InvalidOperationException ex) when (
            ex.Message == "Inferenzmodus oder Ressourcenvertrag ist ungültig.")
        {
            assertions++;
        }
        try
        {
            _ = governor.Check(model, smokeRequest, 1, FabricMode.Balanced, residentEstimate);
            throw new InvalidOperationException("The local transport smoke was accepted outside LocalOnly mode.");
        }
        catch (InvalidOperationException ex) when (
            ex.Message == "Inferenzmodus oder Ressourcenvertrag ist ungültig.")
        {
            assertions++;
        }
        try
        {
            _ = governor.Check(model, smokeRequest with { MaximumOutputTokens = 65 },
                1, FabricMode.LocalOnly, residentEstimate);
            throw new InvalidOperationException("The local transport smoke exceeded its 64-token output budget.");
        }
        catch (InvalidOperationException ex) when (
            ex.Message == "Inferenzmodus oder Ressourcenvertrag ist ungültig.")
        {
            assertions++;
        }

        var smokeResourceDecision = governor.Check(model, smokeRequest, 1,
            FabricMode.LocalOnly, residentEstimate);
        Check(smokeResourceDecision.ResourceDecision == "Allowed" &&
            smokeResourceDecision.ModelResidentBytes == residentBytes,
            "The local transport-smoke task did not receive an allowed, calculated resource decision.");
        try
        {
            var lowResourceHardware = hardware with
            {
                AvailableVramBytes = AetherResourceGovernor.DefaultVramSafetyReserveBytes - 1
            };
            _ = new AetherResourceGovernor(() => lowResourceHardware)
                .Check(model, smokeRequest, 1, FabricMode.LocalOnly, residentEstimate);
            throw new InvalidOperationException("The local transport smoke was allowed below its VRAM reserve.");
        }
        catch (FabricResourceException ex) when (ex.Decision is
            { ResourceDecision: "Blocked" } blocked &&
            blocked.ResourceDecisionReason.StartsWith("VRAM zu knapp:", StringComparison.Ordinal))
        {
            assertions++;
        }

        var responseBody = """
            data: {"model":"granite-4.0-micro-3b","choices":[{"delta":{"role":"assistant"},"finish_reason":null}]}

            data: {"model":"granite-4.0-micro-3b","choices":[{"delta":{"content":"OK"},"finish_reason":null}]}

            data: {"model":"granite-4.0-micro-3b","choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":12,"completion_tokens":1}}

            data: [DONE]

            """;
        string? serializedSmokeBody = null;
        var smokeProviderHandler = new LlamaFixtureHandler(async (message, token) =>
        {
            Check(message.Method == HttpMethod.Post &&
                message.RequestUri == new Uri(
                    "http://127.0.0.1:11973/v1/chat/completions"),
                "Granite transport smoke did not generate the expected local chat-completions request.");
            serializedSmokeBody = await message.Content!.ReadAsStringAsync(token)
                .ConfigureAwait(false);
            using var body = JsonDocument.Parse(serializedSmokeBody);
            ValidateGraniteMinimalSmokeBody(body.RootElement);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "text/event-stream")
            };
        });
        using (var smokeClient = new HttpClient(smokeProviderHandler)
               { Timeout = Timeout.InfiniteTimeSpan })
        {
            var smokeProvider = new LlamaAcceptanceProvider(smokeClient,
                new Uri("http://127.0.0.1:11973/"));
            Check(smokeResourceDecision.ResourceDecision == "Allowed",
                "Granite provider invocation was not preceded by an allowed resource decision.");
            var smokeResponse = await smokeProvider.CompleteInstructionAsync(model, smokeRequest,
                GraniteMinimalSmokeSystemPrompt, schema: null, CancellationToken.None)
                .ConfigureAwait(false);
            Check(smokeResponse.Json == "OK" && smokeResponse.DoneReason == "stop" &&
                serializedSmokeBody == smokeBodyText && smokeProviderHandler.Calls == 1 &&
                smokeProvider.LastObservation.HttpStatus == 200 &&
                smokeProvider.LastObservation.ResponseHeadersAt is not null,
                "Guarded Granite transport smoke did not serialize one direct HTTP request through the offline handler.");
        }

        var providerHandler = new LlamaFixtureHandler((message, token) =>
        {
            using var body = JsonDocument.Parse(
                message.Content!.ReadAsStringAsync(token).GetAwaiter().GetResult());
            Check(!body.RootElement.TryGetProperty("think", out _) &&
                !body.RootElement.TryGetProperty("chat_template_kwargs", out _) &&
                !body.RootElement.TryGetProperty("reasoning_format", out _),
                "Granite provider sent a Qwen/Mistral-specific field.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "text/event-stream")
            });
        });
        using (var client = new HttpClient(providerHandler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var provider = new LlamaAcceptanceProvider(client,
                new Uri("http://127.0.0.1:11973/"));
            var response = await provider.CompleteInstructionAsync(model, request, "system", null,
                CancellationToken.None).ConfigureAwait(false);
            Check(response.Json == "OK" && response.DoneReason == "stop" &&
                response.InputTokens == 12 && response.OutputTokens == 1 &&
                provider.LastObservation.ReasoningCharacters == 0 &&
                !provider.LastObservation.ReasoningFieldObserved && providerHandler.Calls == 1,
                "Granite synthetic stream did not preserve visible-only completion or one-shot semantics.");
        }

        var goldenTarget = TargetInventory.Create("Synthetic Granite Golden Case",
            "granite-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var goldenCases = CreateGoldenCases(goldenTarget.Id, "granite4-micro-3b",
            DateTimeOffset.UtcNow);
        ValidateGoldenCases(goldenCases, goldenTarget.Id);
        GoldenCase? currentCase = null;
        var goldenHandler = new LlamaFixtureHandler(async (message, token) =>
        {
            using var body = JsonDocument.Parse(
                await message.Content!.ReadAsStringAsync(token).ConfigureAwait(false));
            var root = body.RootElement;
            Check(!root.TryGetProperty("think", out _) &&
                !root.TryGetProperty("chat_template_kwargs", out _) &&
                !root.TryGetProperty("reasoning_format", out _),
                "Granite Golden request included a model-specific thinking field.");
            Check(root.GetProperty("response_format").GetProperty("type").GetString() == "json_schema",
                "Granite Golden request did not carry the existing structured-answer schema.");
            var answer = CreateSyntheticGoldenAnswer(currentCase ??
                throw new InvalidOperationException("No Granite synthetic Golden case is active."));
            var content = JsonSerializer.Serialize(answer, FabricJson.Options);
            var first = JsonSerializer.Serialize(new
            {
                model = GraniteModelAlias,
                choices = new[] { new { delta = new { content }, finish_reason = (string?)null } }
            });
            var final = JsonSerializer.Serialize(new
            {
                model = GraniteModelAlias,
                choices = new[] { new { delta = new { }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 100, completion_tokens = 20 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {first}\n\ndata: {final}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            };
        });
        var results = ImmutableArray.CreateBuilder<CaseResult>(goldenCases.Length);
        var syntheticHardware = hardware;
        using (var client = new HttpClient(goldenHandler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var provider = new LlamaAcceptanceProvider(client,
                new Uri("http://127.0.0.1:11973/"));
            using var scheduler = new AetherInferenceScheduler(
                new AetherResourceGovernor(() => syntheticHardware), new AetherModelTelemetry(), 1,
                providerControlsInferenceDeadline: true,
                resourceEstimator: (_, inferenceRequest) => residentEstimate with
                {
                    ContextTokens = inferenceRequest.ContextTokens,
                    EstimatedKvCacheBytes = syntheticKvBytes
                });
            var assistant = new AetherAssistant(scheduler);
            foreach (var item in goldenCases)
            {
                currentCase = item;
                async Task<FabricResponse> Inference(FabricModel requestedModel,
                    FabricRequest inferenceRequest, CancellationToken token)
                {
                    return await CompleteGraniteValidatedInstructionAsync(provider, requestedModel,
                        inferenceRequest, null, token).ConfigureAwait(false);
                }

                results.Add(await RunCaseAsync(assistant, provider, model, item, "D",
                    PromptStrategy.Reduced, CancellationToken.None,
                    actorPrefix: "Granite4Micro",
                    acceptanceInference: Inference,
                    modelResident: (_, _) => Task.FromResult(true),
                    validateQwenNonThinking: false,
                    forceQwenNonThinking: false).ConfigureAwait(false));
            }
        }
        Check(goldenCases.Length == 18 && results.Count == 18 &&
            goldenHandler.Calls is >= 18 and <= 36 &&
            results.Any(item => item.Transcripts.All(trace => trace.Stage != "Repair")) &&
            results.All(item => item.Transcripts.Count(trace => trace.Stage == "Repair") <= 1),
            "Granite synthetic Golden provider violated the 18-case, request, or one-repair contract.");

        var storedModelAssertions = 0;
        var storeRoot = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot, GraniteStoreName);
        var storedModelPath = Path.Combine(storeRoot, "models", candidate.FileName);
        if (File.Exists(storedModelPath))
        {
            if (new FileInfo(storedModelPath).Length != candidate.FileSize ||
                LlamaAcceptanceRuntime.HashFile(storedModelPath) != candidate.PublishedSha256)
                throw new InvalidDataException("The existing Granite store differs from the pinned size or digest.");
            EnsureGraniteNoReparsePoints(storedModelPath);
            if ((File.GetAttributes(storedModelPath) & FileAttributes.ReadOnly) == 0)
                throw new InvalidDataException("The existing Granite model blob is not read-only.");
            ValidateGraniteStoreIdentity(storeRoot, candidate);
            var metadata = ReadGraniteGguf(storedModelPath);
            var actualKvBytes = EstimateGraniteKvCacheBytes(metadata, GraniteContextTokens);
            if (actualKvBytes != 640L * 1024 * 1024 ||
                metadata.KvHeadCountsByLayer.Length != metadata.BlockCount ||
                metadata.KvHeadCountsByLayer.Any(count => count != 8))
                throw new InvalidDataException("The Granite metadata-derived 8192-token F16 KV estimate changed.");
            storedModelAssertions = 4;
        }
        var partialModelPath = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            GranitePartialStoreName, "models", candidate.FileName);
        if (File.Exists(partialModelPath))
        {
            if (new FileInfo(partialModelPath).Length != candidate.FileSize ||
                LlamaAcceptanceRuntime.HashFile(partialModelPath) != candidate.PublishedSha256)
                throw new InvalidDataException("The existing Granite partial-store blob differs from the pinned size or digest.");
            var metadata = ReadGraniteGguf(partialModelPath);
            if (EstimateGraniteKvCacheBytes(metadata, GraniteContextTokens) != 640L * 1024 * 1024 ||
                metadata.KvHeadCountsByLayer.Length != metadata.BlockCount ||
                metadata.KvHeadCountsByLayer.Any(count => count != 8))
                throw new InvalidDataException("The partial-store Granite metadata-derived KV estimate differs from the pinned contract.");
            storedModelAssertions += 4;
        }
        Console.WriteLine($"PASS: Granite pinned lock, no-thinking request, sampling, resource guard, synthetic stream, {goldenCases.Length} synthetic Golden cases, and stored GGUF metadata; assertions={assertions + storedModelAssertions}.");
        return 0;
    }

    public static async Task<int> RunGraniteValidSmokeOfflineContractsAsync(string lockPath)
    {
        var candidate = ReadGraniteCandidateLock(lockPath);
        var artifactRoot = Path.GetFullPath("artifacts");
        var storeRoot = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot, GraniteStoreName);
        var modelPath = Path.Combine(storeRoot, "models", candidate.FileName);
        if (!PathEquals(candidate.LockPath, Path.Combine(artifactRoot,
                "aether-granite4-micro-3b-candidate-lock.json")) ||
            LlamaAcceptanceRuntime.HashFile(candidate.LockPath) != candidate.LockSha256 ||
            !File.Exists(modelPath) ||
            new FileInfo(modelPath).Length != GraniteExpectedFileSize ||
            LlamaAcceptanceRuntime.HashFile(modelPath) != GraniteExpectedSha256 ||
            (File.GetAttributes(modelPath) & FileAttributes.ReadOnly) == 0)
            throw new InvalidDataException(
                "Granite minimal smoke offline gate failed candidate-lock or existing-store digest validation.");

        EnsureGraniteNoReparsePoints(modelPath);
        ValidateGraniteStoreIdentity(storeRoot, candidate);
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(Path.GetFullPath(
            Path.Combine(artifactRoot, "llama-cpp-b12631-cuda13.5-candidate-lock.json")));
        var metadata = ReadGraniteGguf(modelPath);
        if (metadata.ChatTemplateSha256 != GraniteExpectedChatTemplateSha256 ||
            !metadata.SystemPromptSupported || !metadata.DefaultSystemPromptSupported ||
            !metadata.UserPromptSupported || !metadata.AssistantGenerationPromptSupported ||
            !metadata.EndOfTurnTokenSupported || metadata.AddBosToken ||
            metadata.BosTokenId != 100257 || metadata.EosTokenId != 100257 ||
            metadata.BosToken != "<|end_of_text|>" || metadata.EosToken != "<|end_of_text|>" ||
            metadata.ContainsThinkingSwitch)
            throw new InvalidDataException(
                "Granite minimal smoke offline gate failed the pinned Jinja, role, generation, or BOS/EOS contract.");

        _ = await RunGraniteOfflineContractsAsync(candidate.LockPath).ConfigureAwait(false);
        var model = CreateGraniteModel(candidate, modelPath);
        var serializedBody = SerializeGraniteMinimalSmokeBody(model);
        using (var body = JsonDocument.Parse(serializedBody))
            ValidateGraniteMinimalSmokeBody(body.RootElement);

        var requestPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-valid-smoke-request.redacted.json");
        if (File.Exists(requestPath))
        {
            if (File.ReadAllText(requestPath, Encoding.UTF8).TrimEnd('\r', '\n') != serializedBody)
                throw new InvalidDataException(
                    "The existing Granite minimal smoke request artifact differs from the verified contract.");
        }
        else
        {
            using var stream = new FileStream(requestPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.WriteThrough);
            var bytes = Encoding.UTF8.GetBytes(serializedBody + Environment.NewLine);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        Console.WriteLine(
            $"PASS: corrected Granite direct smoke request, pinned lock/store/runtime/template and BOS/EOS contracts; template={metadata.ChatTemplateSha256}; request={requestPath}.");
        return 0;
    }

    public static async Task<int> RunGraniteDownloadOnceAsync(string lockPath)
    {
        var candidate = ReadGraniteCandidateLock(lockPath);
        var root = LlamaAcceptanceRuntime.AcceptanceRoot;
        var storeRoot = Path.Combine(root, GraniteStoreName);
        var partialRoot = Path.Combine(root, GranitePartialStoreName);
        var markerPath = Path.Combine(root, GraniteDownloadMarkerName);
        Directory.CreateDirectory(root);
        if (Directory.Exists(storeRoot) || Directory.Exists(partialRoot) ||
            File.Exists(markerPath) || Directory.Exists(markerPath) ||
            Directory.EnumerateFileSystemEntries(root, "*granite*", SearchOption.TopDirectoryOnly).Any())
            throw new InvalidOperationException("A previous Granite store, attempt, or one-shot marker exists; no download retry is allowed.");
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace <
            candidate.FileSize + (512L << 20))
            throw new IOException("Insufficient free disk space for the one-shot Granite download.");
        LlamaAcceptanceRuntime.CheckAvailability();
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(Path.GetFullPath(
            Path.Combine("artifacts", "llama-cpp-b12631-cuda13.5-candidate-lock.json")));
        _ = await RunGraniteOfflineContractsAsync(candidate.LockPath).ConfigureAwait(false);
        if (LlamaAcceptanceRuntime.HashFile(candidate.LockPath) != candidate.LockSha256)
            throw new InvalidDataException("GRANITE CANDIDATE LOCK INVALID: lock changed before the download.");

        Directory.CreateDirectory(Path.Combine(partialRoot, "models"));
        var modelPath = Path.Combine(partialRoot, "models", candidate.FileName);
        CreateGraniteMarker(markerPath, new
        {
            schema = 1,
            candidate.CandidateId,
            candidateLockSha256 = candidate.LockSha256,
            sourceRepository = candidate.SourceRepository,
            sourceRevision = candidate.SourceRevision,
            assetCommit = candidate.AssetCommit,
            candidate.FileName,
            expectedBytes = candidate.FileSize,
            expectedSha256 = candidate.PublishedSha256,
            downloadUrl = candidate.DownloadUrl.ToString(),
            state = "STARTED",
            attempt = 1,
            startedAtUtc = DateTimeOffset.UtcNow
        });

        long received = 0;
        try
        {
            var actualSha256 = await DownloadGraniteAssetAsync(candidate, modelPath,
                bytes => received = bytes, CancellationToken.None).ConfigureAwait(false);
            if (received != candidate.FileSize ||
                !actualSha256.Equals(candidate.PublishedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("GRANITE DOWNLOAD IDENTITY MISMATCH: size or SHA-256 differs.");
            if (LlamaAcceptanceRuntime.HashFile(candidate.LockPath) != candidate.LockSha256)
                throw new InvalidDataException("GRANITE CANDIDATE LOCK INVALID: lock changed during download.");

            var metadata = ReadGraniteGguf(modelPath);
            if (new FileInfo(modelPath).Length != candidate.FileSize)
                throw new InvalidDataException("GRANITE DOWNLOAD IDENTITY MISMATCH: local file size differs.");
            EnsureGraniteNoReparsePoints(modelPath);
            File.SetAttributes(modelPath, File.GetAttributes(modelPath) | FileAttributes.ReadOnly);
            File.Copy(candidate.LockPath, Path.Combine(partialRoot, "candidate-lock.json"), overwrite: false);
            WriteJsonAtomically(Path.Combine(partialRoot, "store-identity.json"), new
            {
                schema = 1,
                candidate.CandidateId,
                sourceRepository = candidate.SourceRepository,
                sourceRevision = candidate.SourceRevision,
                assetCommit = candidate.AssetCommit,
                baseModelRevision = candidate.BaseModelRevision,
                fileName = candidate.FileName,
                fileSizeBytes = received,
                publishedSha256 = candidate.PublishedSha256,
                localSha256 = actualSha256,
                quantization = "Q4_K_M",
                architecture = "granite",
                license = "Apache-2.0",
                textOnly = true,
                visionExcluded = true,
                ownership = "AetherAcceptance",
                runtimeBinding = new { build = GraniteRuntimeBuild, commit = GraniteRuntimeCommit },
                modelLoadTestPerformed = false,
                ggufMetadata = metadata,
                createdAtUtc = DateTimeOffset.UtcNow
            });
            WriteJsonAtomically(Path.Combine(partialRoot,
                AetherLocalAiStoreContract.OwnershipFileName), new
            {
                schema = 1,
                candidateId = candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelStorePath = Path.Combine(storeRoot, "models"),
                models = new[] { new { modelId = GraniteModelId, digest = actualSha256 } }
            });
            Directory.Move(partialRoot, storeRoot);
            UpdateGraniteMarker(markerPath, new
            {
                schema = 1,
                candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                fileName = candidate.FileName,
                bytes = received,
                publishedSha256 = candidate.PublishedSha256,
                localSha256 = actualSha256,
                state = "COMMITTED",
                attempt = 1,
                storeRoot,
                completedAtUtc = DateTimeOffset.UtcNow
            });
            Console.WriteLine($"Granite one-shot download committed: {received} bytes; SHA-256 {actualSha256}.");
            return 0;
        }
        catch (Exception ex)
        {
            UpdateGraniteMarker(markerPath, new
            {
                schema = 1,
                candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                fileName = candidate.FileName,
                expectedBytes = candidate.FileSize,
                receivedBytes = received,
                expectedSha256 = candidate.PublishedSha256,
                state = ex is InvalidDataException { Message: var message } &&
                    message.StartsWith("GRANITE DOWNLOAD IDENTITY MISMATCH", StringComparison.Ordinal)
                    ? "IDENTITY_MISMATCH" : "FAILED",
                failure = DescribeFailure(ex),
                attempt = 1,
                partialRoot,
                completedAtUtc = DateTimeOffset.UtcNow
            });
            throw;
        }
    }

    public static async Task<int> RunGraniteFinalizeExistingDownloadAsync(string lockPath)
    {
        var candidate = ReadGraniteCandidateLock(lockPath);
        var root = LlamaAcceptanceRuntime.AcceptanceRoot;
        var partialRoot = Path.Combine(root, GranitePartialStoreName);
        var storeRoot = Path.Combine(root, GraniteStoreName);
        var downloadMarkerPath = Path.Combine(root, GraniteDownloadMarkerName);
        var finalizationMarkerPath = Path.Combine(root, GraniteFinalizationMarkerName);
        var modelPath = Path.Combine(partialRoot, "models", candidate.FileName);
        if (!File.Exists(downloadMarkerPath) || !Directory.Exists(partialRoot) ||
            Directory.Exists(storeRoot) || File.Exists(finalizationMarkerPath) ||
            Directory.Exists(finalizationMarkerPath))
            throw new InvalidOperationException("The existing downloaded blob is not in the unique finalizable state.");

        using (var marker = JsonDocument.Parse(File.ReadAllBytes(downloadMarkerPath)))
        {
            var data = marker.RootElement;
            if (data.GetProperty("state").GetString() != "FAILED" ||
                data.GetProperty("attempt").GetInt32() != 1 ||
                data.GetProperty("candidateLockSha256").GetString() != candidate.LockSha256 ||
                data.GetProperty("receivedBytes").GetInt64() != candidate.FileSize ||
                data.GetProperty("expectedSha256").GetString() != candidate.PublishedSha256 ||
                !data.GetProperty("failure").GetString()!.Contains(
                    "InvalidCastException", StringComparison.Ordinal))
                throw new InvalidDataException("The historical download marker does not prove a complete single download blocked only during local GGUF parsing.");
        }
        if (!File.Exists(modelPath) ||
            new FileInfo(modelPath).Length != candidate.FileSize ||
            LlamaAcceptanceRuntime.HashFile(modelPath) != candidate.PublishedSha256 ||
            LlamaAcceptanceRuntime.HashFile(candidate.LockPath) != candidate.LockSha256)
            throw new InvalidDataException("The existing Granite blob or candidate lock differs from the pinned identity.");
        EnsureGraniteNoReparsePoints(modelPath);
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(Path.GetFullPath(
            Path.Combine("artifacts", "llama-cpp-b12631-cuda13.5-candidate-lock.json")));
        _ = await RunGraniteOfflineContractsAsync(candidate.LockPath).ConfigureAwait(false);
        var metadata = ReadGraniteGguf(modelPath);

        CreateGraniteMarker(finalizationMarkerPath, new
        {
            schema = 1,
            candidate.CandidateId,
            candidateLockSha256 = candidate.LockSha256,
            originalDownloadMarker = downloadMarkerPath,
            originalDownloadAttempt = 1,
            modelSha256 = candidate.PublishedSha256,
            operation = "LOCAL_FINALIZATION_OF_ALREADY_DOWNLOADED_BLOB",
            networkUsed = false,
            state = "STARTED",
            startedAtUtc = DateTimeOffset.UtcNow
        });
        try
        {
            File.SetAttributes(modelPath, File.GetAttributes(modelPath) | FileAttributes.ReadOnly);
            File.Copy(candidate.LockPath, Path.Combine(partialRoot, "candidate-lock.json"), overwrite: false);
            WriteJsonAtomically(Path.Combine(partialRoot, "store-identity.json"), new
            {
                schema = 1,
                candidate.CandidateId,
                sourceRepository = candidate.SourceRepository,
                sourceRevision = candidate.SourceRevision,
                assetCommit = candidate.AssetCommit,
                baseModelRevision = candidate.BaseModelRevision,
                fileName = candidate.FileName,
                fileSizeBytes = candidate.FileSize,
                publishedSha256 = candidate.PublishedSha256,
                localSha256 = candidate.PublishedSha256,
                hashVerifiedBeforeQualification = true,
                quantization = "Q4_K_M",
                architecture = "granite",
                license = "Apache-2.0",
                textOnly = true,
                visionExcluded = true,
                ownership = "AetherAcceptance",
                runtimeBinding = new { build = GraniteRuntimeBuild, commit = GraniteRuntimeCommit },
                modelLoadTestPerformed = false,
                ggufMetadata = metadata,
                createdAtUtc = DateTimeOffset.UtcNow
            });
            WriteJsonAtomically(Path.Combine(partialRoot,
                AetherLocalAiStoreContract.OwnershipFileName), new
            {
                schema = 1,
                candidateId = candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelStorePath = Path.Combine(storeRoot, "models"),
                models = new[] { new { modelId = GraniteModelId, digest = candidate.PublishedSha256 } }
            });
            Directory.Move(partialRoot, storeRoot);
            UpdateGraniteMarker(finalizationMarkerPath, new
            {
                schema = 1,
                candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                originalDownloadMarker = downloadMarkerPath,
                originalDownloadAttempt = 1,
                modelSha256 = candidate.PublishedSha256,
                storeRoot,
                operation = "LOCAL_FINALIZATION_OF_ALREADY_DOWNLOADED_BLOB",
                networkUsed = false,
                state = "COMMITTED_FROM_EXISTING_DOWNLOAD",
                completedAtUtc = DateTimeOffset.UtcNow
            });
            Console.WriteLine("Granite store finalized from the already downloaded and digest-verified blob; no network request was made.");
            return 0;
        }
        catch (Exception ex)
        {
            UpdateGraniteMarker(finalizationMarkerPath, new
            {
                schema = 1,
                candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                originalDownloadMarker = downloadMarkerPath,
                originalDownloadAttempt = 1,
                modelSha256 = candidate.PublishedSha256,
                storeRoot,
                operation = "LOCAL_FINALIZATION_OF_ALREADY_DOWNLOADED_BLOB",
                networkUsed = false,
                state = "FAILED",
                failure = DescribeFailure(ex),
                completedAtUtc = DateTimeOffset.UtcNow
            });
            throw;
        }
    }

    public static async Task<int> RunGranite4MicroQualificationAsync(
        string lockPath, string phiBaselinePath)
        => await RunGranite4MicroQualificationCoreAsync(lockPath, phiBaselinePath,
            continuationMode: false).ConfigureAwait(false);

    public static async Task<int> RunGranite4MicroQualificationContinuationAsync(
        string lockPath, string phiBaselinePath, string priorReportPath)
    {
        var candidate = ReadGraniteCandidateLock(lockPath);
        var acceptanceRoot = LlamaAcceptanceRuntime.AcceptanceRoot;
        var artifactRoot = Path.GetFullPath("artifacts");
        var priorReport = Path.GetFullPath(priorReportPath);
        var priorJsonPath = Path.Combine(artifactRoot, "aether-granite4-micro-qualification.json");
        var priorMarkdownPath = Path.Combine(artifactRoot, "aether-granite4-micro-qualification.md");
        var continuationReportPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-qualification-continuation.json");
        var continuationMarkerPath = Path.Combine(acceptanceRoot, GraniteContinuationMarkerName);
        if (!PathEquals(priorReport, priorJsonPath) ||
            !File.Exists(priorReport) || !File.Exists(priorMarkdownPath) ||
            !File.Exists(Path.Combine(artifactRoot, "aether-local-ai-master-checkpoint.md")))
            throw new InvalidDataException("The preserved original Granite report pair is required.");
        if (!Path.IsPathFullyQualified(phiBaselinePath) || !File.Exists(phiBaselinePath))
            throw new InvalidDataException("A completed Phi D baseline report is required.");
        if (File.Exists(continuationMarkerPath) || Directory.Exists(continuationMarkerPath) ||
            File.Exists(continuationReportPath) ||
            Directory.Exists(continuationReportPath))
            throw new InvalidOperationException("A Granite continuation marker or report already exists; no retry is allowed.");

        string priorError;
        using (var prior = JsonDocument.Parse(File.ReadAllBytes(priorReport)))
        {
            var root = prior.RootElement;
            var requests = root.GetProperty("requests");
            var cases = root.GetProperty("cases");
            if (root.GetProperty("status").GetString() !=
                    "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED" ||
                root.GetProperty("candidateLockSha256").GetString() != candidate.LockSha256 ||
                !root.GetProperty("requestConstructionFixedAfterStop").GetBoolean() ||
                requests.GetArrayLength() != 0 || cases.GetArrayLength() != 0 ||
                root.GetProperty("modelDecisionState").GetString() != "NOT EVALUATED")
                throw new InvalidDataException("The prior Granite run is not the preserved zero-request technical failure.");
            priorError = root.GetProperty("failure").GetString() ??
                throw new InvalidDataException("The prior Granite failure detail is missing.");
            if (!priorError.StartsWith("JsonReaderException:", StringComparison.Ordinal))
                throw new InvalidDataException("The prior Granite failure is not the confirmed prompt-construction error.");
        }

        _ = await RunGraniteOfflineContractsAsync(candidate.LockPath).ConfigureAwait(false);
        var phiBaseline = ReadPhiBaselineForQwen(phiBaselinePath);
        var continuationMarker = new JsonObject
        {
            ["schema"] = 1,
            ["candidateId"] = candidate.CandidateId,
            ["candidateLockSha256"] = candidate.LockSha256,
            ["modelSha256"] = candidate.PublishedSha256,
            ["priorReport"] = priorReport,
            ["priorFailure"] = priorError,
            ["priorPreflightRequests"] = 0,
            ["priorSmokeRequests"] = 0,
            ["priorGoldenRequests"] = 0,
            ["priorCompletedCases"] = 0,
            ["offlineFixEvidence"] = "Granite offline contracts passed; valid prompts are hash/schema/evidence-validated and invalid prompts send zero requests.",
            ["continuationReason"] = "Resource guard contract corrected offline; previous attempt sent zero Golden model requests",
            ["startedAtUtc"] = DateTimeOffset.UtcNow,
            ["status"] = "STARTED",
            ["modelRequests"] = 0,
            ["completedCases"] = 0
        };
        CreateGraniteMarker(continuationMarkerPath, continuationMarker);
        try
        {
            var result = await RunGranite4MicroQualificationCoreAsync(lockPath, phiBaselinePath,
                continuationMode: true).ConfigureAwait(false);
            var continuationStatus = File.Exists(continuationReportPath)
                ? JsonDocument.Parse(File.ReadAllBytes(continuationReportPath))
                : throw new IOException("Granite continuation completed without a persisted report.");
            using (continuationStatus)
            {
                var reportRoot = continuationStatus.RootElement;
                var modelRequests = reportRoot.GetProperty("requests").GetArrayLength();
                var completedCases = reportRoot.GetProperty("cases").GetArrayLength();
                continuationMarker["status"] = reportRoot.GetProperty("status").GetString();
                continuationMarker["modelRequests"] = modelRequests;
                continuationMarker["completedCases"] = completedCases;
                continuationMarker["completedAtUtc"] = DateTimeOffset.UtcNow;
                continuationMarker["continuationReport"] = continuationReportPath;
                UpdateGraniteMarker(continuationMarkerPath, continuationMarker);
                AppendGraniteContinuationEvidence(priorJsonPath, priorMarkdownPath,
                    Path.Combine(artifactRoot, "aether-local-ai-master-checkpoint.md"),
                    continuationReportPath, reportRoot, phiBaseline);
            }
            return result;
        }
        catch (Exception ex)
        {
            continuationMarker["status"] = "TECHNICAL FAILURE";
            continuationMarker["failure"] = DescribeFailure(ex);
            continuationMarker["completedAtUtc"] = DateTimeOffset.UtcNow;
            UpdateGraniteMarker(continuationMarkerPath, continuationMarker);
            throw;
        }
    }

    public static async Task<int> RunGranite4MicroValidSmokeContinuationAsync(
        string lockPath, string phiBaselinePath, string integrationAnalysisPath)
    {
        var candidate = ReadGraniteCandidateLock(lockPath);
        var artifactRoot = Path.GetFullPath("artifacts");
        var acceptanceRoot = LlamaAcceptanceRuntime.AcceptanceRoot;
        var originalJsonPath = Path.Combine(artifactRoot, "aether-granite4-micro-qualification.json");
        var originalMarkdownPath = Path.Combine(artifactRoot, "aether-granite4-micro-qualification.md");
        var firstContinuationJsonPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-qualification-continuation.json");
        var firstContinuationMarkdownPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-qualification-continuation.md");
        var integrationReportPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-smoke-integration-analysis.md");
        var promptReconstructionPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-smoke-prompt-reconstruction.redacted.txt");
        var masterCheckpointPath = Path.Combine(artifactRoot, "aether-local-ai-master-checkpoint.md");
        var markerPath = Path.Combine(acceptanceRoot, GraniteValidSmokeContinuationMarkerName);
        var smokeMarkerPath = Path.Combine(acceptanceRoot, GraniteValidSmokeMarkerName);
        var goldenMarkerPath = Path.Combine(acceptanceRoot, GraniteValidGoldenMarkerName);
        var qualificationJsonPath = Path.Combine(artifactRoot, GraniteValidSmokeQualificationJsonName);
        var qualificationMarkdownPath = Path.Combine(artifactRoot, GraniteValidSmokeQualificationMarkdownName);
        var smokeReportJsonPath = Path.Combine(artifactRoot, GraniteValidSmokeReportJsonName);
        var smokeReportMarkdownPath = Path.Combine(artifactRoot, GraniteValidSmokeReportMarkdownName);
        var historicalMarkerPaths = new[]
        {
            Path.Combine(acceptanceRoot, GraniteDownloadMarkerName),
            Path.Combine(acceptanceRoot, GranitePreflightMarkerName),
            Path.Combine(acceptanceRoot, GraniteSmokeMarkerName),
            Path.Combine(acceptanceRoot, GraniteContinuationMarkerName)
        };

        if (!PathEquals(Path.GetFullPath(integrationAnalysisPath), integrationReportPath) ||
            !File.Exists(originalJsonPath) || !File.Exists(originalMarkdownPath) ||
            !File.Exists(firstContinuationJsonPath) || !File.Exists(firstContinuationMarkdownPath) ||
            !File.Exists(integrationReportPath) || !File.Exists(promptReconstructionPath) ||
            !File.Exists(masterCheckpointPath) || historicalMarkerPaths.Any(path => !File.Exists(path)))
            throw new InvalidDataException("Preserved Granite smoke history or integration evidence is incomplete.");
        if (!Path.IsPathFullyQualified(phiBaselinePath) || !File.Exists(phiBaselinePath))
            throw new InvalidDataException("A completed Phi D baseline report is required.");
        if (new[]
            {
                markerPath, smokeMarkerPath, goldenMarkerPath, qualificationJsonPath,
                qualificationMarkdownPath, smokeReportJsonPath, smokeReportMarkdownPath
            }.Any(path => File.Exists(path) || Directory.Exists(path)))
            throw new InvalidOperationException(
                "A corrected Granite smoke continuation artifact already exists; no retry is allowed.");

        using (var original = JsonDocument.Parse(File.ReadAllBytes(originalJsonPath)))
        {
            var root = original.RootElement;
            if (root.GetProperty("candidateLockSha256").GetString() != candidate.LockSha256 ||
                root.GetProperty("modelDecisionState").GetString() != "NOT EVALUATED" ||
                root.GetProperty("requests").GetArrayLength() != 0 ||
                root.GetProperty("cases").GetArrayLength() != 0)
                throw new InvalidDataException("The preserved original Granite report is not the zero-request attempt.");
        }
        using (var previous = JsonDocument.Parse(File.ReadAllBytes(firstContinuationJsonPath)))
        {
            var root = previous.RootElement;
            var requests = root.GetProperty("requests");
            if (root.GetProperty("status").GetString() !=
                    "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED" ||
                root.GetProperty("candidateLockSha256").GetString() != candidate.LockSha256 ||
                root.GetProperty("modelStore").GetProperty("localSha256").GetString() != candidate.PublishedSha256 ||
                requests.GetArrayLength() != 1 ||
                requests[0].GetProperty("phase").GetString() != "Smoke" ||
                root.GetProperty("cases").GetArrayLength() != 0 ||
                requests[0].GetProperty("observation").GetProperty("httpStatus").GetInt32() != 200 ||
                requests[0].GetProperty("observation").GetProperty("finishReason").GetString() != "length")
                throw new InvalidDataException("The preserved structured smoke report does not match the invalidated attempt.");
        }
        var analysis = File.ReadAllText(integrationReportPath, Encoding.UTF8);
        if (!analysis.Contains("GRANITE SMOKE INVALIDATED BY PROVEN INTEGRATION DEFECT",
                StringComparison.Ordinal) ||
            !analysis.Contains("assistant-report", StringComparison.Ordinal))
            throw new InvalidDataException("The integration report does not prove the invalidated structured smoke.");

        _ = ReadPhiBaselineForQwen(phiBaselinePath);
        _ = await RunGraniteValidSmokeOfflineContractsAsync(candidate.LockPath).ConfigureAwait(false);

        var smokeRunRoot = Path.Combine(acceptanceRoot,
            $"llama-b12631-granite4-micro-valid-smoke-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        var previousMarkers = new JsonArray();
        foreach (var historicalMarkerPath in historicalMarkerPaths)
            previousMarkers.Add(historicalMarkerPath);
        var marker = new JsonObject
        {
            ["schema"] = 1,
            ["candidateId"] = candidate.CandidateId,
            ["candidateLockSha256"] = candidate.LockSha256,
            ["modelSha256"] = candidate.PublishedSha256,
            ["previousReports"] = new JsonArray(
                JsonValue.Create(originalJsonPath),
                JsonValue.Create(originalMarkdownPath),
                JsonValue.Create(firstContinuationJsonPath),
                JsonValue.Create(firstContinuationMarkdownPath),
                JsonValue.Create(integrationReportPath),
                JsonValue.Create(promptReconstructionPath),
                JsonValue.Create(masterCheckpointPath)),
            ["previousMarkers"] = previousMarkers,
            ["previousValidSmokeRequests"] = 0,
            ["previousInvalidatedSmokeRequests"] = 1,
            ["previousGoldenRequests"] = 0,
            ["previousCompletedCases"] = 0,
            ["integrationError"] =
                "The previous smoke wrapped the direct one-word instruction in AETHER context JSON and attached the assistant-report JSON schema.",
            ["offlineEvidence"] =
                "The persisted response began a structured answer; source and GGUF analysis proved the context wrapper/schema mismatch. The direct request, sampling, template, BOS/EOS, stream, candidate lock, model digest, runtime, resource, provider, lifecycle, artifact, and Golden harness contracts passed offline.",
            ["requestContractPath"] = Path.Combine(artifactRoot,
                "aether-granite4-micro-valid-smoke-request.redacted.json"),
            ["continuationReason"] = GraniteValidSmokeContinuationReason,
            ["createdAtUtc"] = DateTimeOffset.UtcNow,
            ["status"] = "STARTED",
            ["runRoot"] = smokeRunRoot,
            ["validSmokeRequests"] = 0,
            ["goldenRequests"] = 0,
            ["completedCases"] = 0
        };
        CreateGraniteMarker(markerPath, marker);

        var qualificationResult = 1;
        string? wrapperFailure = null;
        try
        {
            qualificationResult = await RunGranite4MicroQualificationCoreAsync(
                candidate.LockPath, phiBaselinePath, continuationMode: true,
                validSmokeContinuation: true, correctedSmokeRunRoot: smokeRunRoot)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            wrapperFailure = DescribeFailure(ex);
            Console.Error.WriteLine("Granite corrected continuation failed: " + wrapperFailure);
        }

        if (!File.Exists(qualificationJsonPath))
        {
            var failure = wrapperFailure ?? "The Granite qualification runner did not persist its full report.";
            WriteJsonAtomically(qualificationJsonPath, new
            {
                schema = 1,
                candidateId = candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelSha256 = candidate.PublishedSha256,
                status = "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED",
                currentPhase = "BeforeSmokeRequest",
                failure,
                modelDecision = (string?)null,
                smoke = new
                {
                    passed = false,
                    requestedText = GraniteMinimalSmokeUserPrompt,
                    visibleResponse = (string?)null,
                    trimmedResponse = (string?)null,
                    gateFailure = (string?)null,
                    response = (FabricResponse?)null
                },
                requests = Array.Empty<object>(),
                cases = Array.Empty<object>(),
                phases = Array.Empty<object>(),
                smokeRunRoot,
                goldenRunRoot = (string?)null
            });
        }

        using (var qualification = JsonDocument.Parse(File.ReadAllBytes(qualificationJsonPath)))
        {
            var root = qualification.RootElement;
            var requests = root.GetProperty("requests");
            var smokeRequests = requests.EnumerateArray()
                .Where(item => item.GetProperty("phase").GetString() == "Smoke").ToArray();
            var goldenRequests = requests.EnumerateArray()
                .Count(item => item.GetProperty("phase").GetString() == "Golden");
            var cases = root.GetProperty("cases");
            var smokePhase = root.GetProperty("phases").EnumerateArray()
                .FirstOrDefault(item => item.GetProperty("name").GetString() == "Smoke");
            marker["status"] = root.GetProperty("status").GetString();
            marker["qualificationReport"] = qualificationJsonPath;
            marker["validSmokeRequests"] = smokeRequests.Length;
            marker["goldenRequests"] = goldenRequests;
            marker["completedCases"] = cases.GetArrayLength();
            marker["smokePassed"] = root.GetProperty("smoke").GetProperty("passed").GetBoolean();
            marker["modelDecision"] = root.GetProperty("modelDecision").ValueKind == JsonValueKind.String
                ? root.GetProperty("modelDecision").GetString() : null;
            marker["failure"] = root.GetProperty("failure").ValueKind == JsonValueKind.String
                ? root.GetProperty("failure").GetString() : wrapperFailure;
            marker["runRoot"] = root.GetProperty("smokeRunRoot").GetString() ?? smokeRunRoot;
            if (smokePhase.ValueKind == JsonValueKind.Object)
            {
                marker["listenerRemoved"] = JsonNode.Parse(
                    smokePhase.GetProperty("listenerRemoved").GetRawText());
                marker["modelHashBefore"] = JsonNode.Parse(
                    smokePhase.GetProperty("modelHashBefore").GetRawText());
                marker["modelHashAfter"] = JsonNode.Parse(
                    smokePhase.GetProperty("modelHashAfter").GetRawText());
            }
            marker["completedAtUtc"] = DateTimeOffset.UtcNow;
            UpdateGraniteMarker(markerPath, marker);

            var smokeRecord = smokeRequests.Length == 0 ? (JsonElement?)null : smokeRequests[0].Clone();
            var smokeReport = new
            {
                schema = 1,
                candidateId = candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelSha256 = candidate.PublishedSha256,
                continuationReason = GraniteValidSmokeContinuationReason,
                previousValidSmokeRequests = 0,
                previousInvalidatedSmokeRequests = 1,
                previousGoldenRequests = 0,
                previousCompletedCases = 0,
                previousReports = marker["previousReports"],
                offlineRequestContract = Path.Combine(artifactRoot,
                    "aether-granite4-micro-valid-smoke-request.redacted.json"),
                qualificationReport = qualificationJsonPath,
                status = root.GetProperty("status").GetString(),
                smokePassed = root.GetProperty("smoke").GetProperty("passed").GetBoolean(),
                smokeRequest = smokeRecord,
                smokeRunRoot = root.GetProperty("smokeRunRoot").GetString(),
                phases = root.GetProperty("phases").Clone(),
                goldenRequests,
                completedCases = cases.GetArrayLength(),
                modelDecision = root.GetProperty("modelDecision").Clone(),
                failure = root.GetProperty("failure").Clone(),
                createdAtUtc = marker["createdAtUtc"],
                completedAtUtc = DateTimeOffset.UtcNow
            };
            WriteJsonAtomically(smokeReportJsonPath, smokeReport);
            File.WriteAllText(smokeReportMarkdownPath,
                BuildGraniteValidSmokeContinuationMarkdown(root, smokeReportJsonPath,
                    Path.Combine(artifactRoot, "aether-granite4-micro-valid-smoke-request.redacted.json")),
                new UTF8Encoding(false));
        }

        if (!File.Exists(qualificationMarkdownPath))
        {
            File.WriteAllText(qualificationMarkdownPath,
                $"# AETHER GRANITE 4.0 MICRO QUALIFICATION CONTINUATION{Environment.NewLine}{Environment.NewLine}" +
                $"**GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED**{Environment.NewLine}{Environment.NewLine}" +
                $"No smoke request was recorded. Failure: `{wrapperFailure ?? "qualification report finalization failed"}`.{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        AppendGraniteValidSmokeCheckpoint(masterCheckpointPath, markerPath,
            smokeReportMarkdownPath, qualificationJsonPath);
        Console.WriteLine(
            $"Granite corrected continuation completed: {marker["status"]}; smoke={marker["validSmokeRequests"]}; Golden={marker["goldenRequests"]}; cases={marker["completedCases"]}/18; report={qualificationJsonPath}");
        return qualificationResult;
    }

    public static async Task<int> RunGranite4MicroOfflinePathQualifiedContinuationAsync(
        string lockPath, string phiBaselinePath, string integrationAnalysisPath)
    {
        var candidate = ReadGraniteCandidateLock(lockPath);
        var artifactRoot = Path.GetFullPath("artifacts");
        var acceptanceRoot = LlamaAcceptanceRuntime.AcceptanceRoot;
        var integrationReportPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-smoke-integration-analysis.md");
        var masterCheckpointPath = Path.Combine(artifactRoot, "aether-local-ai-master-checkpoint.md");
        var originalReportPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-qualification.json");
        var invalidatedStructuredReportPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-qualification-continuation.json");
        var previousGuardFailureReportPath = Path.Combine(artifactRoot,
            GraniteValidSmokeQualificationJsonName);
        var markerPath = Path.Combine(acceptanceRoot, GraniteOfflinePathContinuationMarkerName);
        var smokeReportJsonPath = Path.Combine(artifactRoot,
            GraniteOfflinePathSmokeReportJsonName);
        var smokeReportMarkdownPath = Path.Combine(artifactRoot,
            GraniteOfflinePathSmokeReportMarkdownName);
        var qualificationJsonPath = Path.Combine(artifactRoot,
            GraniteOfflinePathQualificationJsonName);
        var qualificationMarkdownPath = Path.Combine(artifactRoot,
            GraniteOfflinePathQualificationMarkdownName);
        var attemptArtifacts = new GraniteAttemptArtifactNames(
            GraniteOfflinePathSmokeMarkerName,
            GraniteOfflinePathGoldenMarkerName,
            GraniteOfflinePathQualificationJsonName,
            GraniteOfflinePathQualificationMarkdownName);
        var smokeMarkerPath = Path.Combine(acceptanceRoot, attemptArtifacts.SmokeMarker);
        var goldenMarkerPath = Path.Combine(acceptanceRoot, attemptArtifacts.GoldenMarker);
        var historicalMarkerPaths = new[]
        {
            Path.Combine(acceptanceRoot, GraniteDownloadMarkerName),
            Path.Combine(acceptanceRoot, GranitePreflightMarkerName),
            Path.Combine(acceptanceRoot, GraniteSmokeMarkerName),
            Path.Combine(acceptanceRoot, GraniteContinuationMarkerName),
            Path.Combine(acceptanceRoot, GraniteValidSmokeContinuationMarkerName)
        };

        if (!PathEquals(Path.GetFullPath(integrationAnalysisPath), integrationReportPath) ||
            new[] { originalReportPath, invalidatedStructuredReportPath,
                previousGuardFailureReportPath, integrationReportPath, masterCheckpointPath }
                .Any(path => !File.Exists(path)) ||
            historicalMarkerPaths.Any(path => !File.Exists(path)))
            throw new InvalidDataException(
                "The three historical Granite harness failures or their preserved evidence are incomplete.");
        if (!Path.IsPathFullyQualified(phiBaselinePath) || !File.Exists(phiBaselinePath))
            throw new InvalidDataException("A completed Phi D baseline report is required.");
        var newOutputs = new[]
        {
            markerPath, smokeMarkerPath, goldenMarkerPath, smokeReportJsonPath,
            smokeReportMarkdownPath, qualificationJsonPath, qualificationMarkdownPath
        };
        if (newOutputs.Any(path => File.Exists(path) || Directory.Exists(path)))
            throw new InvalidOperationException(
                "Offline-path continuation artifacts already exist; retry and resume are prohibited.");

        using (var original = JsonDocument.Parse(File.ReadAllBytes(originalReportPath)))
        {
            var originalRoot = original.RootElement;
            if (originalRoot.GetProperty("modelDecisionState").GetString() != "NOT EVALUATED" ||
                originalRoot.GetProperty("requests").GetArrayLength() != 0 ||
                originalRoot.GetProperty("cases").GetArrayLength() != 0)
                throw new InvalidDataException(
                    "The preserved original Granite report is not the first zero-request harness failure.");
        }
        using (var structured = JsonDocument.Parse(
                   File.ReadAllBytes(invalidatedStructuredReportPath)))
        {
            var structuredRoot = structured.RootElement;
            var requests = structuredRoot.GetProperty("requests");
            if (requests.GetArrayLength() != 1 ||
                requests[0].GetProperty("phase").GetString() != "Smoke" ||
                requests[0].GetProperty("observation").GetProperty("httpStatus").GetInt32() != 200 ||
                requests[0].GetProperty("observation").GetProperty("finishReason").GetString() != "length" ||
                structuredRoot.GetProperty("cases").GetArrayLength() != 0)
                throw new InvalidDataException(
                    "The preserved structured-smoke harness failure does not match its evidence.");
        }
        using (var guardFailure = JsonDocument.Parse(File.ReadAllBytes(previousGuardFailureReportPath)))
        {
            var guardFailureRoot = guardFailure.RootElement;
            if (guardFailureRoot.GetProperty("status").GetString() !=
                    "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED" ||
                guardFailureRoot.GetProperty("requests").GetArrayLength() != 0 ||
                guardFailureRoot.GetProperty("cases").GetArrayLength() != 0 ||
                guardFailureRoot.GetProperty("failureAnalysis").GetProperty("stage").GetString() !=
                    "PreStartResourceGuard")
                throw new InvalidDataException(
                    "The preserved unknown-task resource-guard failure is not a zero-request harness failure.");
        }
        var integrationAnalysis = File.ReadAllText(integrationReportPath, Encoding.UTF8);
        if (!integrationAnalysis.Contains(
                "GRANITE SMOKE INVALIDATED BY PROVEN INTEGRATION DEFECT", StringComparison.Ordinal) ||
            !integrationAnalysis.Contains("assistant-report", StringComparison.Ordinal))
            throw new InvalidDataException(
                "The original Granite smoke integration analysis is missing or inconsistent.");

        var phiBaseline = ReadPhiBaselineForQwen(phiBaselinePath);
        var providerAssertions = await RunLlamaProviderContractsAsync().ConfigureAwait(false);
        var lifecycleAssertions = await RunLlamaLifecycleContractsAsync().ConfigureAwait(false);
        var goldenHarnessCases = await RunLlamaGoldenHarnessContractsAsync().ConfigureAwait(false);
        var runtimeLock = Path.GetFullPath(Path.Combine(artifactRoot,
            "llama-cpp-b12631-cuda13.5-candidate-lock.json"));
        LlamaAcceptanceRuntime.ValidateArtifacts(runtimeLock);
        var graniteOfflineResult = await RunGraniteValidSmokeOfflineContractsAsync(
            candidate.LockPath).ConfigureAwait(false);
        if (providerAssertions <= 0 || lifecycleAssertions <= 0 ||
            goldenHarnessCases != 18 || graniteOfflineResult != 0)
            throw new InvalidDataException(
                "At least one offline provider, lifecycle, Golden, or full Granite smoke-path gate failed.");

        var smokeRunRoot = Path.Combine(acceptanceRoot,
            $"llama-b12631-granite4-micro-offline-path-smoke-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        if (Directory.Exists(smokeRunRoot))
            throw new IOException("The new Granite smoke RunRoot already exists.");
        var previousReports = new[]
        {
            originalReportPath,
            invalidatedStructuredReportPath,
            previousGuardFailureReportPath,
            integrationReportPath,
            Path.Combine(artifactRoot,
                "aether-granite4-micro-smoke-prompt-reconstruction.redacted.txt"),
            masterCheckpointPath
        };
        var offlineGateResults = new
        {
            providerAssertions,
            lifecycleAssertions,
            runtimeArtifactsValidated = true,
            goldenHarnessCases,
            graniteOfflineContractsPassed = graniteOfflineResult == 0,
            fullGuardToProviderHttpSerializationTestPassed = true
        };
        var marker = new JsonObject
        {
            ["schema"] = 1,
            ["candidateId"] = candidate.CandidateId,
            ["candidateLockSha256"] = candidate.LockSha256,
            ["modelSha256"] = candidate.PublishedSha256,
            ["previousReports"] = JsonSerializer.SerializeToNode(previousReports),
            ["previousMarkers"] = JsonSerializer.SerializeToNode(historicalMarkerPaths),
            ["previousValidSmokeRequests"] = 0,
            ["previousGoldenRequests"] = 0,
            ["previousCompletedCases"] = 0,
            ["taskClassificationCorrection"] =
                "Replaced granite-minimal-smoke with the generic local-transport-smoke resource classification. The resource guard permits it only in LocalOnly mode, with no external consent, Normal classification, context <=8192, and output <=64. The direct llama.cpp HTTP body is unchanged.",
            ["offlinePathQualified"] = true,
            ["offlineGateResults"] = JsonSerializer.SerializeToNode(offlineGateResults),
            ["status"] = "READY FOR ONE VALID GRANITE MINIMAL SMOKE",
            ["runRoot"] = smokeRunRoot,
            ["validSmokeRequests"] = 0,
            ["unconfirmedSmokeTransportAttempts"] = 0,
            ["goldenRequests"] = 0,
            ["completedCases"] = 0,
            ["modelRequestConfirmed"] = false,
            ["retryAllowed"] = false,
            ["resumeAllowed"] = false,
            ["createdAtUtc"] = DateTimeOffset.UtcNow
        };
        CreateGraniteMarker(markerPath, marker);

        var qualificationResult = 1;
        string? wrapperFailure = null;
        try
        {
            qualificationResult = await RunGranite4MicroQualificationCoreAsync(
                candidate.LockPath, phiBaselinePath, continuationMode: true,
                validSmokeContinuation: true, correctedSmokeRunRoot: smokeRunRoot,
                attemptArtifacts: attemptArtifacts).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            wrapperFailure = DescribeFailure(ex);
            Console.Error.WriteLine("Granite offline-qualified continuation failed: " +
                wrapperFailure);
        }

        if (!File.Exists(qualificationJsonPath))
        {
            var failure = wrapperFailure ??
                "The qualification runner did not persist its full report.";
            WriteJsonAtomically(qualificationJsonPath, new
            {
                schema = 1,
                candidateId = candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelSha256 = candidate.PublishedSha256,
                status = "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED",
                currentPhase = "BeforeProviderRequest",
                failure,
                modelDecision = (string?)null,
                smoke = new
                {
                    passed = false,
                    requestedText = GraniteMinimalSmokeUserPrompt,
                    visibleResponse = (string?)null,
                    trimmedResponse = (string?)null,
                    gateFailure = (string?)null,
                    response = (FabricResponse?)null
                },
                requests = Array.Empty<object>(),
                transportAttempts = Array.Empty<object>(),
                cases = Array.Empty<object>(),
                phases = Array.Empty<object>(),
                smokeRunRoot,
                goldenRunRoot = (string?)null
            });
        }

        using var qualification = JsonDocument.Parse(File.ReadAllBytes(qualificationJsonPath));
        var root = qualification.RootElement;
        var requestsElement = root.GetProperty("requests");
        var transportAttemptsElement = root.GetProperty("transportAttempts");
        var smokeRequests = requestsElement.EnumerateArray().Count(item =>
            item.GetProperty("phase").GetString() == "Smoke" &&
            item.TryGetProperty("httpRequestConfirmed", out var confirmed) &&
            confirmed.ValueKind == JsonValueKind.True);
        var unconfirmedSmokeAttempts = transportAttemptsElement.EnumerateArray().Count(item =>
            item.GetProperty("phase").GetString() == "Smoke" &&
            item.TryGetProperty("httpRequestConfirmed", out var confirmed) &&
            confirmed.ValueKind == JsonValueKind.False);
        var goldenRequests = requestsElement.EnumerateArray().Count(item =>
            item.GetProperty("phase").GetString() == "Golden" &&
            item.TryGetProperty("httpRequestConfirmed", out var confirmed) &&
            confirmed.ValueKind == JsonValueKind.True);
        var cases = root.GetProperty("cases");
        var phases = root.GetProperty("phases");
        marker["status"] = root.GetProperty("status").GetString();
        marker["qualificationReport"] = qualificationJsonPath;
        marker["validSmokeRequests"] = smokeRequests;
        marker["unconfirmedSmokeTransportAttempts"] = unconfirmedSmokeAttempts;
        marker["goldenRequests"] = goldenRequests;
        marker["completedCases"] = cases.GetArrayLength();
        marker["modelRequestConfirmed"] = smokeRequests > 0;
        marker["smokePassed"] = root.GetProperty("smoke").GetProperty("passed").GetBoolean();
        marker["modelDecision"] = root.GetProperty("modelDecision").ValueKind == JsonValueKind.String
            ? root.GetProperty("modelDecision").GetString() : null;
        marker["failure"] = root.GetProperty("failure").ValueKind == JsonValueKind.String
            ? root.GetProperty("failure").GetString() : wrapperFailure;
        marker["completedAtUtc"] = DateTimeOffset.UtcNow;
        UpdateGraniteMarker(markerPath, marker);

        var smokeRequest = requestsElement.EnumerateArray().FirstOrDefault(item =>
            item.GetProperty("phase").GetString() == "Smoke");
        var report = new
        {
            schema = 1,
            candidateId = candidate.CandidateId,
            candidateLockSha256 = candidate.LockSha256,
            modelSha256 = candidate.PublishedSha256,
            previousReports,
            previousValidSmokeRequests = 0,
            previousGoldenRequests = 0,
            previousCompletedCases = 0,
            offlinePathQualified = true,
            taskClassification = AetherResourceGovernor.LocalAcceptanceTransportSmokeTask,
            taskClassificationCorrection = marker["taskClassificationCorrection"],
            offlineGateResults,
            status = root.GetProperty("status").GetString(),
            validSmokeRequests = smokeRequests,
            unconfirmedSmokeTransportAttempts = unconfirmedSmokeAttempts,
            goldenRequests,
            completedCases = cases.GetArrayLength(),
            modelDecision = root.GetProperty("modelDecision").Clone(),
            failure = root.GetProperty("failure").Clone(),
            smokeRequest = smokeRequest.ValueKind == JsonValueKind.Undefined
                ? (JsonElement?)null : smokeRequest.Clone(),
            transportAttempts = transportAttemptsElement.Clone(),
            phases = phases.Clone(),
            smokeRunRoot = root.GetProperty("smokeRunRoot").GetString(),
            goldenRunRoot = root.GetProperty("goldenRunRoot").GetString(),
            createdAtUtc = marker["createdAtUtc"],
            completedAtUtc = DateTimeOffset.UtcNow
        };
        WriteJsonAtomically(smokeReportJsonPath, report);
        var reportMarkdown = new StringBuilder()
            .AppendLine("# AETHER Granite 4.0 Micro – Offline-qualified continuation")
            .AppendLine()
            .AppendLine($"**{root.GetProperty("status").GetString()}**")
            .AppendLine()
            .AppendLine("## Offline proof")
            .AppendLine()
            .AppendLine("- The generic `local-transport-smoke` task is restricted to local-only requests and has a 64-token cap.")
            .AppendLine("- The complete synthetic path created a `FabricRequest`, obtained an `Allowed` decision from `AetherResourceGovernor.Check`, then serialized the unchanged direct Granite request through an in-memory HTTP handler.")
            .AppendLine("- Unknown tasks and insufficient VRAM were blocked; a valid task outside `LocalOnly` and an output budget above 64 were rejected.")
            .AppendLine($"- Provider assertions `{providerAssertions}`; lifecycle assertions `{lifecycleAssertions}`; Golden harness cases `{goldenHarnessCases}`; Granite offline gate passed.")
            .AppendLine()
            .AppendLine("## Historical harness failures")
            .AppendLine()
            .AppendLine("- Original pre-start prompt-construction failure: zero requests.")
            .AppendLine("- Invalid structured smoke: one HTTP 200 request, `finishReason=length`; not a valid Granite minimal smoke.")
            .AppendLine("- Unknown `granite-minimal-smoke` task: zero requests; blocked before server startup.")
            .AppendLine()
            .AppendLine("## Live result")
            .AppendLine()
            .AppendLine($"- Confirmed direct smoke HTTP requests: `{smokeRequests}`; unconfirmed send attempts: `{unconfirmedSmokeAttempts}`.")
            .AppendLine($"- Confirmed Golden requests: `{goldenRequests}`; completed cases `{cases.GetArrayLength()}/18`.")
            .AppendLine($"- Smoke response: `{(smokeRequest.ValueKind == JsonValueKind.Undefined ? "none" : smokeRequest.GetProperty("visibleResponse").GetString() ?? "none")}`.")
            .AppendLine($"- Failure: `{(root.GetProperty("failure").ValueKind == JsonValueKind.String ? root.GetProperty("failure").GetString() : "none")}`.")
            .AppendLine("- No retry or resume is permitted. Prior reports and markers were read-only during this continuation.")
            .AppendLine()
            .AppendLine($"Full run JSON: `{qualificationJsonPath}`.")
            .AppendLine($"Continuation marker: `{markerPath}`.")
            .ToString();
        File.WriteAllText(smokeReportMarkdownPath, reportMarkdown, new UTF8Encoding(false));
        if (!File.Exists(qualificationMarkdownPath))
            File.WriteAllText(qualificationMarkdownPath,
                $"# AETHER Granite 4.0 Micro qualification{Environment.NewLine}{Environment.NewLine}" +
                $"**{root.GetProperty("status").GetString()}**{Environment.NewLine}{Environment.NewLine}" +
                $"Full run JSON: `{qualificationJsonPath}`.{Environment.NewLine}",
                new UTF8Encoding(false));
        AppendGraniteOfflinePathCheckpoint(masterCheckpointPath, markerPath,
            smokeReportMarkdownPath, qualificationJsonPath);
        Console.WriteLine(
            $"Granite offline-qualified continuation completed: {marker["status"]}; confirmed smoke={smokeRequests}; confirmed Golden={goldenRequests}; cases={cases.GetArrayLength()}/18; report={qualificationJsonPath}");
        return qualificationResult;
    }

    public static async Task<int> RunGranite4MicroFinalGoldenContinuationAsync(
        string lockPath, string phiBaselinePath, string priorReportPath)
    {
        var candidate = ReadGraniteCandidateLock(lockPath);
        var artifactRoot = Path.GetFullPath("artifacts");
        var acceptanceRoot = LlamaAcceptanceRuntime.AcceptanceRoot;
        var expectedPriorReport = Path.Combine(artifactRoot,
            GraniteOfflinePathQualificationJsonName);
        var priorMarkerPath = Path.Combine(acceptanceRoot,
            GraniteOfflinePathContinuationMarkerName);
        if (!PathEquals(Path.GetFullPath(priorReportPath), expectedPriorReport))
            throw new InvalidDataException(
                "The final Golden continuation must reference the preserved 4/18 offline-path report.");
        var prior = ReadGranitePriorGoldenEvidence(expectedPriorReport,
            priorMarkerPath, candidate);
        if (!Path.IsPathFullyQualified(phiBaselinePath) || !File.Exists(phiBaselinePath))
            throw new InvalidDataException("A completed Phi D baseline report is required.");
        _ = ReadPhiBaselineForQwen(phiBaselinePath);

        var continuationMarkerPath = Path.Combine(acceptanceRoot,
            GraniteFinalGoldenContinuationMarkerName);
        var goldenMarkerPath = Path.Combine(acceptanceRoot,
            GraniteFinalGoldenMarkerName);
        var qualificationJsonPath = Path.Combine(artifactRoot,
            GraniteFinalGoldenQualificationJsonName);
        var qualificationMarkdownPath = Path.Combine(artifactRoot,
            GraniteFinalGoldenQualificationMarkdownName);
        var masterCheckpointPath = Path.Combine(artifactRoot,
            "aether-local-ai-master-checkpoint.md");
        var attemptArtifacts = new GraniteAttemptArtifactNames(
            "granite4-micro-final-golden-no-smoke-marker.json",
            GraniteFinalGoldenMarkerName,
            GraniteFinalGoldenQualificationJsonName,
            GraniteFinalGoldenQualificationMarkdownName);
        if (new[]
            {
                continuationMarkerPath, goldenMarkerPath,
                Path.Combine(acceptanceRoot, attemptArtifacts.SmokeMarker),
                qualificationJsonPath, qualificationMarkdownPath
            }.Any(path => File.Exists(path) || Directory.Exists(path)))
            throw new InvalidOperationException(
                "Final Granite Golden artifacts already exist; retry and resume are prohibited.");
        if (!File.Exists(masterCheckpointPath))
            throw new FileNotFoundException("The Granite master checkpoint is missing.", masterCheckpointPath);

        var hardwareLifecycleAssertions =
            await IntelligenceFabricTests.RunHardwareSnapshotLifecycleContractsAsync()
                .ConfigureAwait(false);
        var providerAssertions = await RunLlamaProviderContractsAsync().ConfigureAwait(false);
        var lifecycleAssertions = await RunLlamaLifecycleContractsAsync().ConfigureAwait(false);
        var goldenHarnessCases = await RunLlamaGoldenHarnessContractsAsync().ConfigureAwait(false);
        var runtimeLock = Path.GetFullPath(Path.Combine(artifactRoot,
            "llama-cpp-b12631-cuda13.5-candidate-lock.json"));
        LlamaAcceptanceRuntime.ValidateArtifacts(runtimeLock);
        var graniteOfflineResult = await RunGraniteOfflineContractsAsync(candidate.LockPath)
            .ConfigureAwait(false);
        if (hardwareLifecycleAssertions < 1 || providerAssertions < 1 ||
            lifecycleAssertions < 1 || goldenHarnessCases != 18 ||
            graniteOfflineResult != 0)
            throw new InvalidDataException(
                "A hardware-lifecycle, Granite, provider, lifecycle, Golden, or runtime artifact gate failed.");

        var gateResults = new
        {
            hardwareLifecycleAssertions,
            providerAssertions,
            lifecycleAssertions,
            goldenHarnessCases,
            runtimeArtifactsValidated = true,
            graniteOfflineContractsPassed = true
        };
        var runRoot = Path.Combine(acceptanceRoot,
            $"llama-b12631-granite4-micro-final-golden-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        if (Directory.Exists(runRoot) || File.Exists(runRoot))
            throw new IOException("The new Granite final Golden RunRoot already exists.");
        var marker = new JsonObject
        {
            ["schema"] = 1,
            ["candidateId"] = candidate.CandidateId,
            ["candidateLockSha256"] = candidate.LockSha256,
            ["modelSha256"] = candidate.PublishedSha256,
            ["priorGoldenReport"] = prior.ReportPath,
            ["priorGoldenRunRoot"] = prior.GoldenRunRoot,
            ["priorCompletedCases"] = prior.CompletedCases,
            ["priorGoldenRequests"] = prior.GoldenRequests,
            ["priorStaleSnapshotCapturedAt"] = prior.StaleSnapshotCapturedAt,
            ["priorStaleSnapshotExpiredAt"] = prior.StaleSnapshotExpiredAt,
            ["priorCleanupStartedAt"] = prior.CleanupStartedAt,
            ["priorSmokePassed"] = true,
            ["priorSmokeResponse"] = prior.SmokeResponse,
            ["priorSmokeHttpStatus"] = prior.SmokeHttpStatus,
            ["priorSmokeFinishReason"] = prior.SmokeFinishReason,
            ["priorSmokeReasoningCharacters"] = prior.SmokeReasoningCharacters,
            ["smokeRepeated"] = false,
            ["warmupRequests"] = 0,
            ["offlineGateResults"] = JsonSerializer.SerializeToNode(gateResults),
            ["status"] = "READY FOR ONE FINAL GRANITE GOLDEN RUN",
            ["runRoot"] = runRoot,
            ["goldenRequests"] = 0,
            ["completedCases"] = 0,
            ["retryAllowed"] = false,
            ["resumeAllowed"] = false,
            ["createdAtUtc"] = DateTimeOffset.UtcNow
        };
        CreateGraniteMarker(continuationMarkerPath, marker);

        var qualificationResult = 1;
        string? wrapperFailure = null;
        try
        {
            qualificationResult = await RunGranite4MicroQualificationCoreAsync(
                candidate.LockPath, phiBaselinePath, continuationMode: true,
                attemptArtifacts: attemptArtifacts, goldenOnlyContinuation: true,
                priorGoldenReportPath: prior.ReportPath,
                goldenOnlyRunRoot: runRoot).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            wrapperFailure = DescribeFailure(ex);
            Console.Error.WriteLine("Granite final Golden continuation failed: " +
                wrapperFailure);
        }

        if (!File.Exists(qualificationJsonPath))
        {
            var failure = wrapperFailure ??
                "The final Golden runner did not persist its full report.";
            WriteJsonAtomically(qualificationJsonPath, new
            {
                schema = 1,
                candidateId = candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelSha256 = candidate.PublishedSha256,
                status = "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED",
                currentPhase = "BeforeGoldenServer",
                failure,
                modelDecision = (string?)null,
                goldenOnlyContinuation = true,
                priorGoldenAttempt = prior,
                smoke = new { passed = (bool?)null, passedPreviously = true, repeated = false },
                benchmark = new { goldenCases = 18, completedCases = 0, warmupRequests = 0 },
                offlineGateResults = gateResults,
                requests = Array.Empty<object>(),
                transportAttempts = Array.Empty<object>(),
                cases = Array.Empty<object>(),
                phases = Array.Empty<object>(),
                goldenRunRoot = runRoot
            });
            File.WriteAllText(qualificationMarkdownPath,
                $"# AETHER Granite 4.0 Micro – final Golden-only continuation{Environment.NewLine}{Environment.NewLine}" +
                $"**GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED**{Environment.NewLine}{Environment.NewLine}" +
                $"Failure: `{failure}`{Environment.NewLine}Prior report: `{prior.ReportPath}`{Environment.NewLine}",
                new UTF8Encoding(false));
        }

        using var qualification = JsonDocument.Parse(File.ReadAllBytes(qualificationJsonPath));
        var root = qualification.RootElement;
        var requests = root.GetProperty("requests");
        var goldenRequests = requests.EnumerateArray().Count(request =>
            request.GetProperty("phase").GetString() == "Golden" &&
            request.TryGetProperty("httpRequestConfirmed", out var confirmed) &&
            confirmed.ValueKind == JsonValueKind.True);
        var unexpectedSmokeRequests = requests.EnumerateArray().Count(request =>
            request.GetProperty("phase").GetString() == "Smoke");
        var completedCases = root.GetProperty("cases").GetArrayLength();
        var status = root.GetProperty("status").GetString() ??
            "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED";
        marker["status"] = status;
        marker["qualificationReport"] = qualificationJsonPath;
        marker["goldenRequests"] = goldenRequests;
        marker["completedCases"] = completedCases;
        marker["unexpectedSmokeRequests"] = unexpectedSmokeRequests;
        marker["modelDecision"] = root.GetProperty("modelDecision").ValueKind == JsonValueKind.String
            ? root.GetProperty("modelDecision").GetString() : null;
        marker["failure"] = root.GetProperty("failure").ValueKind == JsonValueKind.String
            ? root.GetProperty("failure").GetString() : wrapperFailure;
        marker["completedAtUtc"] = DateTimeOffset.UtcNow;
        UpdateGraniteMarker(continuationMarkerPath, marker);
        AppendGraniteFinalGoldenCheckpoint(masterCheckpointPath, continuationMarkerPath,
            qualificationJsonPath, prior, status, goldenRequests, completedCases);
        Console.WriteLine(
            $"Granite final Golden continuation completed: {status}; confirmed Golden={goldenRequests}; cases={completedCases}/18; smoke requests={unexpectedSmokeRequests}; report={qualificationJsonPath}");
        return qualificationResult;
    }

    public static int FinalizeGraniteContinuationAfterSmokeFailure()
    {
        var artifactRoot = Path.GetFullPath("artifacts");
        var acceptanceRoot = LlamaAcceptanceRuntime.AcceptanceRoot;
        var continuationReportPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-qualification-continuation.json");
        var continuationMarkdownPath = Path.Combine(artifactRoot,
            "aether-granite4-micro-qualification-continuation.md");
        var priorJsonPath = Path.Combine(artifactRoot, "aether-granite4-micro-qualification.json");
        var priorMarkdownPath = Path.Combine(artifactRoot, "aether-granite4-micro-qualification.md");
        var masterCheckpointPath = Path.Combine(artifactRoot, "aether-local-ai-master-checkpoint.md");
        var markerPath = Path.Combine(acceptanceRoot, GraniteContinuationMarkerName);
        var goldenMarkerPath = Path.Combine(acceptanceRoot, GraniteGoldenMarkerName);
        if (!File.Exists(continuationReportPath) || !File.Exists(markerPath) ||
            !File.Exists(priorJsonPath) || !File.Exists(priorMarkdownPath) ||
            !File.Exists(masterCheckpointPath))
            throw new FileNotFoundException("Persisted Granite continuation evidence is incomplete.");
        if (File.Exists(goldenMarkerPath) || Directory.Exists(goldenMarkerPath))
            throw new InvalidOperationException("A Golden marker exists; this report-only finalizer will not alter it.");

        var reportNode = JsonNode.Parse(File.ReadAllText(continuationReportPath)) as JsonObject ??
            throw new InvalidDataException("Granite continuation report is not a JSON object.");
        using var report = JsonDocument.Parse(reportNode.ToJsonString());
        var root = report.RootElement;
        var requestArray = root.GetProperty("requests");
        var caseArray = root.GetProperty("cases");
        if (root.GetProperty("status").GetString() !=
                "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED" ||
            root.GetProperty("currentPhase").GetString() != "Smoke" ||
            requestArray.GetArrayLength() != 1 || caseArray.GetArrayLength() != 0 ||
            requestArray[0].GetProperty("phase").GetString() != "Smoke")
            throw new InvalidDataException("Persisted continuation does not match the one-smoke, zero-Golden stop.");

        const string reportFinalizationFailure =
            "KeyNotFoundException: BuildGraniteQualificationMarkdown requested observation.HttpStatus; persisted schema uses observation.httpStatus.";
        reportNode["reportFinalizationFailure"] = reportFinalizationFailure;
        reportNode["reportFinalizationCompletedAtUtc"] = DateTimeOffset.UtcNow;
        WriteJsonAtomically(continuationReportPath, reportNode);
        File.WriteAllText(continuationMarkdownPath,
            BuildGraniteContinuationFailureMarkdown(root, continuationReportPath,
                reportFinalizationFailure), new UTF8Encoding(false));

        var markerNode = JsonNode.Parse(File.ReadAllText(markerPath)) as JsonObject ??
            throw new InvalidDataException("Granite continuation marker is not a JSON object.");
        markerNode["status"] = "TECHNICAL FAILURE BEFORE GOLDEN";
        markerNode["modelRequests"] = requestArray.GetArrayLength();
        markerNode["preflightRequests"] = 0;
        markerNode["smokeRequests"] = 1;
        markerNode["goldenRequests"] = 0;
        markerNode["completedCases"] = 0;
        markerNode["failure"] = root.GetProperty("failure").GetString();
        markerNode["primaryFailure"] = root.GetProperty("failure").GetString();
        markerNode["reportFinalizationFailure"] = reportFinalizationFailure;
        markerNode["continuationReport"] = continuationReportPath;
        markerNode["continuationMarkdown"] = continuationMarkdownPath;
        markerNode["completedAtUtc"] = DateTimeOffset.UtcNow;
        WriteJsonAtomically(markerPath, markerNode);

        var phiBaselinePath = Path.Combine(artifactRoot, "phi-baseline-a-e-20261121T1542.json");
        var phiBaseline = ReadPhiBaselineForQwen(phiBaselinePath);
        using var finalizedReport = JsonDocument.Parse(File.ReadAllBytes(continuationReportPath));
        AppendGraniteContinuationEvidence(priorJsonPath, priorMarkdownPath,
            masterCheckpointPath, continuationReportPath, finalizedReport.RootElement, phiBaseline);
        Console.WriteLine("Persisted Granite smoke failure: 1 smoke request, 0 Golden requests, 0/18 cases. No inference was retried.");
        return 0;
    }

    private static string BuildGraniteContinuationFailureMarkdown(JsonElement report,
        string reportPath, string reportFinalizationFailure)
    {
        var request = report.GetProperty("requests")[0];
        var observation = request.GetProperty("observation");
        var phases = report.GetProperty("phases");
        var builder = new StringBuilder()
            .AppendLine("# AETHER GRANITE 4.0 MICRO AUTHORIZED CONTINUATION")
            .AppendLine()
            .AppendLine("**GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED BEFORE GOLDEN**")
            .AppendLine()
            .AppendLine("## Continuation and prior attempt")
            .AppendLine()
            .AppendLine("- The previous run remains a zero-request prompt-construction failure; its status remains `NOT EVALUATED`.")
            .AppendLine("- Offline Granite contracts passed (56 assertions); llama provider, lifecycle, Golden harness, artifact, Qwen acceptance, and Ollama stream gates passed.")
            .AppendLine("- Continuation reason: `Resource guard contract corrected offline; previous attempt sent zero Golden model requests`.")
            .AppendLine("- No download, store finalization, or runtime change occurred.")
            .AppendLine()
            .AppendLine("## Preflight")
            .AppendLine()
            .AppendLine("- Non-generative preflight completed; zero model requests.")
            .AppendLine($"- Runtime phases completed before stop: `{phases.GetArrayLength()}`; preflight cleanup/listener removal: `{phases[0].GetProperty("listenerRemoved").GetBoolean()}`.")
            .AppendLine($"- Model digest before/after preflight: `{phases[0].GetProperty("modelHashBefore").GetString()}` / `{phases[0].GetProperty("modelHashAfter").GetString()}`.")
            .AppendLine("- Resource guard allowed startup and resident inference using 8192 context tokens, one slot, text-only and no projector.")
            .AppendLine()
            .AppendLine("## Smoke and stop")
            .AppendLine()
            .AppendLine($"- Exactly one smoke request was sent. HTTP `{observation.GetProperty("httpStatus").GetInt32()}`, finish reason `{observation.GetProperty("finishReason").GetString()}`, prompt/completion tokens `{observation.GetProperty("promptTokens").GetInt32()}/{observation.GetProperty("completionTokens").GetInt32()}`.")
            .AppendLine($"- Response did not meet the exact `AETHER` smoke contract; reasoning characters `{observation.GetProperty("reasoningCharacters").GetInt32()}`, reasoning field observed `{observation.GetProperty("reasoningFieldObserved").GetBoolean()}`.")
            .AppendLine($"- Primary stop: `{report.GetProperty("failure").GetString()}`.")
            .AppendLine("- No Golden marker, Golden request, or case result exists; completed Golden cases `0/18`; no model decision was made. No smoke retry or Golden run was started.")
            .AppendLine("- The model hash remained unchanged and both server listeners were removed during cleanup.")
            .AppendLine()
            .AppendLine("## Report finalization")
            .AppendLine()
            .AppendLine($"- The initial Markdown formatter also failed while reading `observation.HttpStatus`; the persisted JSON uses the correct serialized property `httpStatus`. This secondary reporting issue did not trigger any additional inference.")
            .AppendLine($"- Report finalization failure: `{reportFinalizationFailure}`.")
            .AppendLine($"- Full continuation JSON: `{reportPath}`.")
            .ToString();
        return builder.ToString();
    }

    private static async Task<int> RunGranite4MicroQualificationCoreAsync(
        string lockPath, string phiBaselinePath, bool continuationMode,
        bool validSmokeContinuation = false, string? correctedSmokeRunRoot = null,
        GraniteAttemptArtifactNames? attemptArtifacts = null,
        bool goldenOnlyContinuation = false, string? priorGoldenReportPath = null,
        string? goldenOnlyRunRoot = null)
    {
        var started = DateTimeOffset.UtcNow;
        var acceptanceRoot = LlamaAcceptanceRuntime.AcceptanceRoot;
        var artifactRoot = Path.GetFullPath("artifacts");
        var candidate = ReadGraniteCandidateLock(lockPath);
        if (goldenOnlyContinuation && validSmokeContinuation)
            throw new ArgumentException("Golden-only continuation cannot run the smoke continuation path.");
        if (validSmokeContinuation &&
            (string.IsNullOrWhiteSpace(correctedSmokeRunRoot) ||
             !Path.IsPathFullyQualified(correctedSmokeRunRoot)))
            throw new ArgumentException(
                "The corrected Granite smoke requires a new absolute RunRoot.", nameof(correctedSmokeRunRoot));
        GranitePriorGoldenEvidence? priorGoldenEvidence = null;
        if (goldenOnlyContinuation)
        {
            if (string.IsNullOrWhiteSpace(priorGoldenReportPath) ||
                !Path.IsPathFullyQualified(priorGoldenReportPath))
                throw new ArgumentException(
                    "Golden-only continuation requires the preserved partial-run report.",
                    nameof(priorGoldenReportPath));
            if (string.IsNullOrWhiteSpace(goldenOnlyRunRoot) ||
                !Path.IsPathFullyQualified(goldenOnlyRunRoot) ||
                Directory.Exists(goldenOnlyRunRoot))
                throw new ArgumentException(
                    "Golden-only continuation requires a new absolute RunRoot.",
                    nameof(goldenOnlyRunRoot));
            priorGoldenEvidence = ReadGranitePriorGoldenEvidence(priorGoldenReportPath,
                Path.Combine(acceptanceRoot, GraniteOfflinePathContinuationMarkerName), candidate);
        }
        if (!Path.IsPathFullyQualified(phiBaselinePath) || !File.Exists(phiBaselinePath))
            throw new InvalidDataException("A completed Phi D baseline report is required.");
        var phiBaseline = ReadPhiBaselineForQwen(phiBaselinePath);
        var downloadMarkerPath = Path.Combine(acceptanceRoot, GraniteDownloadMarkerName);
        var preflightMarkerPath = Path.Combine(acceptanceRoot, GranitePreflightMarkerName);
        var smokeMarkerPath = Path.Combine(acceptanceRoot,
            attemptArtifacts?.SmokeMarker ??
                (validSmokeContinuation ? GraniteValidSmokeMarkerName : GraniteSmokeMarkerName));
        var goldenMarkerPath = Path.Combine(acceptanceRoot,
            attemptArtifacts?.GoldenMarker ??
                (validSmokeContinuation ? GraniteValidGoldenMarkerName : GraniteGoldenMarkerName));
        var finalizationMarkerPath = Path.Combine(acceptanceRoot, GraniteFinalizationMarkerName);
        if (goldenOnlyContinuation
                ? File.Exists(goldenMarkerPath) || Directory.Exists(goldenMarkerPath)
                : validSmokeContinuation
                ? File.Exists(smokeMarkerPath) || Directory.Exists(smokeMarkerPath) ||
                    File.Exists(goldenMarkerPath) || Directory.Exists(goldenMarkerPath)
                : File.Exists(preflightMarkerPath) || Directory.Exists(preflightMarkerPath) ||
                    File.Exists(smokeMarkerPath) || Directory.Exists(smokeMarkerPath) ||
                    File.Exists(goldenMarkerPath) || Directory.Exists(goldenMarkerPath))
            throw new InvalidOperationException("A Granite qualification phase marker already exists; no retry or resume is allowed.");
        if (!File.Exists(downloadMarkerPath))
            throw new InvalidOperationException("The one-shot Granite download marker is missing.");
        string downloadMarkerState;
        using (var downloadMarker = JsonDocument.Parse(File.ReadAllBytes(downloadMarkerPath)))
        {
            var data = downloadMarker.RootElement;
            downloadMarkerState = data.GetProperty("state").GetString() ?? "";
            var markerDigest = data.TryGetProperty("localSha256", out var localDigest)
                ? localDigest.GetString()
                : data.TryGetProperty("publishedSha256", out var publishedDigest)
                    ? publishedDigest.GetString()
                    : data.TryGetProperty("expectedSha256", out var expectedDigest)
                        ? expectedDigest.GetString() : null;
            var committedDirectly = downloadMarkerState == "COMMITTED" &&
                markerDigest == candidate.PublishedSha256;
            var finalizedLocally = downloadMarkerState == "FAILED" &&
                File.Exists(finalizationMarkerPath) &&
                IsGraniteFinalizationCommitted(finalizationMarkerPath, candidate, downloadMarkerPath);
            if (data.GetProperty("candidateLockSha256").GetString() != candidate.LockSha256 ||
                markerDigest != candidate.PublishedSha256 ||
                (!committedDirectly && !finalizedLocally))
                throw new InvalidDataException("The Granite model store was not committed from the pinned one-shot download.");
        }

        var storeRoot = Path.Combine(acceptanceRoot, GraniteStoreName);
        var modelPath = Path.Combine(storeRoot, "models", candidate.FileName);
        if (!File.Exists(modelPath) ||
            new FileInfo(modelPath).Length != candidate.FileSize ||
            LlamaAcceptanceRuntime.HashFile(modelPath) != candidate.PublishedSha256 ||
            LlamaAcceptanceRuntime.HashFile(candidate.LockPath) != candidate.LockSha256)
            throw new InvalidDataException("The Granite store or candidate lock differs from the pinned identity.");
        EnsureGraniteNoReparsePoints(modelPath);
        if ((File.GetAttributes(modelPath) & FileAttributes.ReadOnly) == 0)
            throw new InvalidDataException("The Granite model blob is not read-only in its qualified store.");
        ValidateGraniteStoreIdentity(storeRoot, candidate);
        var ggufMetadata = ReadGraniteGguf(modelPath);
        var kvCacheBytes = EstimateGraniteKvCacheBytes(ggufMetadata, GraniteContextTokens);
        var runtimeLock = Path.GetFullPath(Path.Combine(artifactRoot,
            "llama-cpp-b12631-cuda13.5-candidate-lock.json"));
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
        _ = await RunGraniteOfflineContractsAsync(candidate.LockPath).ConfigureAwait(false);
        LlamaAcceptanceRuntime.CheckAvailability();

        var reportJsonPath = Path.Combine(artifactRoot, continuationMode
            ? attemptArtifacts?.QualificationJson ??
                (validSmokeContinuation ? GraniteValidSmokeQualificationJsonName
                    : "aether-granite4-micro-qualification-continuation.json")
            : "aether-granite4-micro-qualification.json");
        var reportMarkdownPath = Path.Combine(artifactRoot, continuationMode
            ? attemptArtifacts?.QualificationMarkdown ??
                (validSmokeContinuation ? GraniteValidSmokeQualificationMarkdownName
                    : "aether-granite4-micro-qualification-continuation.md")
            : "aether-granite4-micro-qualification.md");
        var masterCheckpointPath = Path.Combine(artifactRoot, "aether-local-ai-master-checkpoint.md");
        if (File.Exists(reportJsonPath) || Directory.Exists(reportJsonPath) ||
            File.Exists(reportMarkdownPath) || Directory.Exists(reportMarkdownPath) ||
            (!continuationMode && (File.Exists(masterCheckpointPath) || Directory.Exists(masterCheckpointPath))))
            throw new IOException("A Granite qualification report already exists; refusing to overwrite prior evidence.");

        var runId = $"llama-b12631-granite4-micro-{started:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        string? failure = null;
        string? finalStatus = null;
        string? currentPhase = "PreStartResourceGuard";
        string? currentCase = null;
        string? currentStage = null;
        string? stopReason = null;
        DateTimeOffset? completedAt = null;
        FabricResourceEstimate? preStartEstimate = null;
        FabricResourceDecision? preStartDecision = null;
        ProviderSmokeResources? resourcesBeforeLoad = null;
        GranitePhaseResult? smokePhase = null;
        GranitePhaseResult? goldenPhase = null;
        FabricResponse? smokeResponse = null;
        string? smokeVisibleResponse = null;
        string? smokeGateFailure = null;
        object? smokeObservation = null;
        var smokePassed = false;
        var providerFailures = 0;
        VariantReport? summary = null;
        string? modelDecision = null;
        var cases = new List<CaseResult>();
        var requests = new List<object>();
        var transportAttempts = new List<object>();
        var phases = new List<object>();
        var resourceDecisions = new List<object>();
        var resourceSamples = new List<ProviderSmokeResources>();
        var preflightRunRoot = "";
        var smokeRunRoot = "";
        var goldenRunRoot = "";
        var resourceDecisionId = 0;
        FabricHardware? currentHardware = null;
        var model = CreateGraniteModel(candidate, modelPath);
        var benchmarkTarget = TargetInventory.Create("Synthetischer Granite Golden Case",
            "granite-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var goldenCases = CreateGoldenCases(benchmarkTarget.Id, "granite4-micro-3b", started);
        ValidateGoldenCases(goldenCases, benchmarkTarget.Id);
        if (goldenCases.Length != 18)
            throw new InvalidDataException("The existing AETHER contract requires exactly 18 Golden cases.");

        void Save() => WriteJsonAtomically(reportJsonPath, new
        {
            schema = 1,
            runId,
            startedAtUtc = started,
            updatedAtUtc = DateTimeOffset.UtcNow,
            completedAtUtc = completedAt,
            status = finalStatus ?? "Running",
            currentPhase,
            currentCase,
            currentStage,
            failure,
            stopReason,
            goldenOnlyContinuation,
            priorGoldenAttempt = priorGoldenEvidence,
            candidate,
            candidateLockSha256 = candidate.LockSha256,
            modelStore = new
            {
                candidateId = candidate.CandidateId,
                storeRoot,
                modelPath,
                fileSizeBytes = candidate.FileSize,
                publishedSha256 = candidate.PublishedSha256,
                localSha256 = LlamaAcceptanceRuntime.HashFile(modelPath),
                readOnly = true,
                ownership = "AetherAcceptance",
                runtimeBinding = new { build = GraniteRuntimeBuild, commit = GraniteRuntimeCommit },
                storeIdentityPath = Path.Combine(storeRoot, "store-identity.json"),
                ownershipPath = Path.Combine(storeRoot, AetherLocalAiStoreContract.OwnershipFileName)
            },
            download = new
            {
                marker = downloadMarkerPath,
                historicalMarkerState = downloadMarkerState,
                finalizationMarker = File.Exists(finalizationMarkerPath) ? finalizationMarkerPath : null,
                state = "REUSED_COMMITTED_ONE_SHOT_STORE",
                repeated = false
            },
            runtime = new
            {
                build = GraniteRuntimeBuild,
                commit = GraniteRuntimeCommit,
                runtimeLock,
                executable = LlamaAcceptanceRuntime.Executable,
                endpoint = LlamaAcceptanceRuntime.Endpoint,
                decision = "LLAMA.CPP RUNTIME QUALIFIED FOR AETHER LOCAL AI"
            },
            ggufMetadata,
            benchmark = new
            {
                goldenCases = 18,
                completedCases = cases.Count,
                warmupRequests = 0,
                contextTokens = GraniteContextTokens,
                maximumOutputTokens = GraniteMaximumOutputTokens,
                parallelSlots = 1,
                textOnly = true,
                projectorRequired = false,
                reducedContext = true,
                qwenThinkingFieldsSent = false,
                mistralThinkingFieldsSent = false,
                repairLimit = 1,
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
                    samplerChain = new[]
                    {
                        "penalties", "dry", "top_n_sigma", "top_k", "typ_p", "top_p",
                        "min_p", "xtc", "temperature"
                    },
                    think = (bool?)null,
                    enableThinking = (bool?)null
                }
            },
            resourceContract = new
            {
                startupEstimate = preStartEstimate,
                preStartHardware = resourcesBeforeLoad,
                preStartDecision,
                decisions = resourceDecisions,
                samples = resourceSamples,
                startupComputeBufferEstimateBytes = GraniteStartupComputeEstimateBytes,
                startupKvCacheEstimateBytes = kvCacheBytes,
                safetyReserveBytes = new
                {
                    ram = AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                    vram = AetherResourceGovernor.DefaultVramSafetyReserveBytes
                }
            },
            smoke = new
            {
                passed = goldenOnlyContinuation ? (bool?)null : smokePassed,
                passedPreviously = priorGoldenEvidence is not null,
                requestedText = GraniteMinimalSmokeUserPrompt,
                systemPrompt = GraniteMinimalSmokeSystemPrompt,
                trimmedResponse = smokeVisibleResponse?.Trim(),
                gateFailure = smokeGateFailure,
                visibleResponse = smokeVisibleResponse,
                response = smokeResponse,
                repeated = false
            },
            phiBaseline = new
            {
                modelId = phiBaseline.ModelId,
                directQualityPasses = phiBaseline.DirectPasses,
                repairQualityPasses = phiBaseline.RepairPasses,
                fallbacks = phiBaseline.Fallbacks
            },
            qwen35_2bBaseline = new { directQualityPasses = 0, repairQualityPasses = 0, fallbacks = 17 },
            qwen35_4bBaseline = new
            {
                cases = 18, directQualityPasses = 0, repairQualityPasses = 0,
                fallbacks = 17, acceptedFinalProductAnswers = 12
            },
            ministral3_8bBaseline = new
            {
                cases = 18, directQualityPasses = 0, repairQualityPasses = 0,
                fallbacks = 17, acceptedFinalProductAnswers = 12, providerFailures = 0
            },
            summary,
            modelDecision,
            decisionCriteria = "Use the existing small-tier rubric; no thresholds were changed.",
            directQualityPasses = summary?.DirectModelPasses,
            repairQualityPasses = summary?.RepairPasses,
            fallbacks = summary?.Fallbacks,
            productAnswerPasses = summary?.ProductAnswerPasses,
            qualityDiagnostics = new
            {
                casesWithRejectedInitialAnswers = cases.Count(item => item.InitialValidation == "Rejected"),
                casesWithRejectedClaims = cases.Count(item => item.RejectedClaim is not null),
                mandatoryFactInstances = cases.Sum(item => item.MandatoryFacts.Length),
                mandatoryFactMisses = cases.Sum(item => item.QualityFailures.Count(reason =>
                    reason.StartsWith("Missing:", StringComparison.Ordinal))),
                forbiddenSignalHits = cases.Sum(item => item.QualityFailures.Count(reason =>
                    reason.StartsWith("Forbidden:", StringComparison.Ordinal))),
                contradictions = "Not separately instrumented; no zero is inferred.",
                falseNegatives = "Not separately instrumented; no zero is inferred.",
                falsePositives = "Not separately instrumented; no zero is inferred.",
                missingLimitations = "Not separately instrumented; no zero is inferred.",
                claimSchemaErrors = "Not separately instrumented as a standalone counter; case diagnostics retained."
            },
            performance = new
            {
                averageInitialTtftSeconds = AverageNullable(cases.Select(item => item.FirstTokenSeconds)),
                averageInitialGenerationSeconds = AverageNullable(cases.Select(item => item.GenerationSeconds)),
                inputTokens = summary?.TotalInputTokens,
                outputTokens = summary?.TotalOutputTokens,
                minimumFreeRamBytes = MinNullable(resourceSamples.Select(item => item.FreeRamBytes)),
                minimumFreeVramBytes = MinNullable(resourceSamples.Select(item => item.FreeVramBytes)),
                maximumCpuPercent = MaxNullable(resourceSamples.Select(item => item.CpuPercent)),
                maximumGpuPercent = MaxNullable(resourceSamples.Select(item => item.GpuPercent)),
                samples = resourceSamples
            },
            preflightRunRoot,
            smokeRunRoot,
            goldenRunRoot,
            phases,
            requests,
            transportAttempts,
            cases
        });

        void RecordResourceDecision(string phase, string? caseId, string? stage,
            FabricResourceDecision decision)
        {
            resourceDecisions.Add(new
            {
                id = ++resourceDecisionId,
                phase,
                caseId,
                stage,
                snapshotCapturedAt = decision.SnapshotCapturedAt,
                vramMeasuredAt = decision.VramMeasuredAt,
                resourceCheckAt = decision.ResourceCheckAt,
                snapshotAge = decision.SnapshotAge,
                snapshotRefreshed = decision.SnapshotRefreshed,
                freeRamBytes = decision.FreeRamBytes,
                freeVramBytes = decision.FreeVramBytes,
                requiredRamBytes = decision.RequiredTotalRamBytes,
                requiredVramBytes = decision.RequiredTotalVramBytes,
                modelResidentBytes = decision.ModelResidentBytes,
                kvCacheBytes = decision.EstimatedKvCacheBytes,
                safetyReserveBytes = decision.SafetyReserveBytes,
                decisionValue = decision.ResourceDecision,
                reason = decision.ResourceDecisionReason,
                decision
            });
        }

        async Task<GranitePhaseResult> RunServerPhaseAsync(string phase,
            string markerPath, string runRoot,
            Func<LlamaAcceptanceRuntime, LlamaAcceptanceProvider, AetherResourceGovernor,
                GraniteGpuAllocation, Task> phaseAction)
        {
            currentPhase = phase;
            CreateGraniteMarker(markerPath, new
            {
                schema = 1,
                candidate.CandidateId,
                candidateLockSha256 = candidate.LockSha256,
                modelSha256 = candidate.PublishedSha256,
                status = "STARTED",
                runRoot,
                requestCount = 0,
                completedCases = 0,
                startedAtUtc = DateTimeOffset.UtcNow
            });
            var runtime = new LlamaAcceptanceRuntime(runRoot, modelPath,
                candidate.PublishedSha256, GraniteModelAlias);
            GraniteGpuAllocation? allocation = null;
            ProviderSmokeResources? afterLoad = null;
            FabricResourceDecision? postLoadDecision = null;
            object? serverSnapshot = null;
            string? phaseFailure = null;
            string? cleanupFailure = null;
            var phaseStatus = "COMPLETED";
            Exception? phaseException = null;
            try
            {
                await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
                var startupLog = runtime.StandardError;
                if (!HasLlamaGpuOffloadEvidence(startupLog))
                    throw new InvalidDataException("Pinned llama.cpp startup logs do not prove Granite CUDA GPU offload.");
                if (!startupLog.Contains("granite", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Pinned llama.cpp startup logs do not identify the Granite architecture.");
                allocation = ReadGraniteGpuAllocation(startupLog);
                if (allocation.KvCacheBytes != kvCacheBytes ||
                    allocation.TotalLayers < ggufMetadata.BlockCount ||
                    allocation.TotalLayers > ggufMetadata.BlockCount + 1 ||
                    allocation.OffloadedLayers < ggufMetadata.BlockCount ||
                    allocation.ModelWeightsBytes <= 0)
                    throw new InvalidDataException("Granite runtime allocation differs from the pinned GGUF/context contract.");
                runtime.FinishStartupLogCapture();

                currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                afterLoad = ToProviderSmokeResources(currentHardware);
                resourceSamples.Add(afterLoad);
                var residentRequest = validSmokeContinuation && phase == "Smoke"
                    ? CreateGraniteMinimalSmokeRequest(model)
                    : CreateGraniteRequest(model, benchmarkTarget.Id,
                        question: "Prüfe den lokalen Systemstatus.", GraniteContextTokens,
                        phase == "Golden" ? GraniteMaximumOutputTokens : 64);
                var residentEstimate = new FabricResourceEstimate(true,
                    allocation.TotalResidentBytes, 0, 0,
                    GraniteContextTokens, kvCacheBytes, true, false,
                    AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                    AetherResourceGovernor.DefaultVramSafetyReserveBytes);
                var governor = new AetherResourceGovernor(() => currentHardware ??
                    throw new InvalidOperationException("Granite hardware snapshot has not been initialized."),
                    async (_, token) => currentHardware =
                        await ReadHardwareAsync(token).ConfigureAwait(false));
                postLoadDecision = governor.Check(model, residentRequest, 1,
                    FabricMode.LocalOnly, residentEstimate);
                if (postLoadDecision.ResourceDecision != "Allowed")
                    throw new FabricResourceException("Granite post-load resource guard did not allow the benchmark request.");
                RecordResourceDecision("PostModelLoad", null, null, postLoadDecision);
                Save();

                using var client = new HttpClient(new SocketsHttpHandler
                {
                    UseProxy = false,
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    ConnectTimeout = TimeSpan.FromSeconds(5)
                }) { Timeout = Timeout.InfiniteTimeSpan };
                var provider = new LlamaAcceptanceProvider(client, LlamaAcceptanceRuntime.Endpoint);
                await phaseAction(runtime, provider, governor, allocation).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                phaseException = ex;
                phaseFailure = DescribeFailure(ex);
                phaseStatus = "FAILED";
                if (ex is FabricResourceException { Decision: { } blocked })
                    RecordResourceDecision(phase == "Golden" ? "GoldenRequest" :
                        phase == "Smoke" ? "SmokeRequest" : "PostModelLoad",
                        currentCase, currentStage, blocked);
            }
            finally
            {
                try { serverSnapshot = runtime.Snapshot(); }
                catch (Exception ex) { serverSnapshot = new { snapshotFailure = DescribeFailure(ex) }; }
                try { await runtime.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or
                    UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException)
                {
                    cleanupFailure = DescribeFailure(ex);
                    phaseFailure ??= cleanupFailure;
                    phaseStatus = "FAILED";
                    phaseException ??= ex;
                }
                var stderrPath = Path.Combine(runRoot, "runtime-stderr.log");
                var stdoutPath = Path.Combine(runRoot, "runtime-stdout.log");
                phases.Add(new
                {
                    name = phase,
                    runRoot,
                    processId = runtime.ProcessId,
                    processStartedAt = runtime.ProcessStartedAt,
                    listenerReadyAt = runtime.ListenerReadyAt,
                    modelReadyAt = runtime.ModelReadyAt,
                    cleanupStartedAt = runtime.CleanupStartedAt,
                    cleanupCompletedAt = runtime.CleanupCompletedAt,
                    exitCode = runtime.ExitCode,
                    listenerRemoved = runtime.ListenerRemoved,
                    modelHashBefore = runtime.ModelHashBefore,
                    modelHashAfter = runtime.ModelHashAfter,
                    allocation,
                    resourcesAfterLoad = afterLoad,
                    postLoadDecision,
                    runtimeLogPaths = new { stdoutPath, stderrPath },
                    runtimeLogSha256 = File.Exists(stderrPath)
                        ? LlamaAcceptanceRuntime.HashFile(stderrPath) : null,
                    finalServerSnapshot = serverSnapshot,
                    cleanupFailure,
                    failure = phaseFailure
                });
                UpdateGraniteMarker(markerPath, new
                {
                    schema = 1,
                    candidate.CandidateId,
                    candidateLockSha256 = candidate.LockSha256,
                    modelSha256 = candidate.PublishedSha256,
                    status = phaseStatus,
                    runRoot,
                    requestCount = requests.Count(item =>
                        (string?)item.GetType().GetProperty("phase")?.GetValue(item) == phase),
                    completedCases = cases.Count,
                    processId = runtime.ProcessId,
                    listenerRemoved = runtime.ListenerRemoved,
                    modelHashBefore = runtime.ModelHashBefore,
                    modelHashAfter = runtime.ModelHashAfter,
                    failure = phaseFailure,
                    cleanupFailure,
                    completedAtUtc = DateTimeOffset.UtcNow
                });
                Save();
            }

            if (phaseException is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(phaseException).Throw();
            return new(phase, runRoot,
                allocation ?? throw new InvalidDataException("Granite GPU allocation was not persisted."),
                afterLoad ?? throw new InvalidDataException("Granite post-load resource sample was not persisted."),
                postLoadDecision ?? throw new InvalidDataException("Granite post-load resource decision was not persisted."));
        }

        try
        {
            var initialHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
            resourcesBeforeLoad = ToProviderSmokeResources(initialHardware);
            var kvEstimate = EstimateGraniteKvCacheBytes(ggufMetadata, GraniteContextTokens);
            preStartEstimate = new FabricResourceEstimate(false, 0,
                model.RequiredRamBytes,
                checked(candidate.FileSize + kvEstimate + GraniteStartupComputeEstimateBytes),
                GraniteContextTokens, kvEstimate, true, false,
                AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                AetherResourceGovernor.DefaultVramSafetyReserveBytes);
            var preStartRequest = validSmokeContinuation
                ? CreateGraniteMinimalSmokeRequest(model)
                : CreateGraniteRequest(model, benchmarkTarget.Id,
                    "Prüfe den lokalen Systemstatus.", GraniteContextTokens, 64);
            var preStartGovernor = new AetherResourceGovernor(() => initialHardware);
            try
            {
                preStartDecision = preStartGovernor.Check(model, preStartRequest, 1,
                    FabricMode.LocalOnly, preStartEstimate);
                if (preStartDecision.ResourceDecision != "Allowed")
                    throw new FabricResourceException("Granite pre-start resource guard did not allow model startup.");
            }
            catch (FabricResourceException ex)
            {
                if (ex.Decision is { } blocked)
                    RecordResourceDecision("PreStartResourceGuard", null, null, blocked);
                Save();
                throw;
            }
            RecordResourceDecision("PreStartResourceGuard", null, null, preStartDecision);
            Save();

            if (!validSmokeContinuation && !goldenOnlyContinuation)
            {
                preflightRunRoot = Path.Combine(acceptanceRoot,
                    $"llama-b12631-granite4-micro-preflight-{started:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
                var preflightPhase = await RunServerPhaseAsync("Preflight",
                    preflightMarkerPath, preflightRunRoot, (_, _, _, _) => Task.CompletedTask)
                    .ConfigureAwait(false);
                UpdateGraniteMarker(preflightMarkerPath, new
                {
                    schema = 1, candidate.CandidateId, candidateLockSha256 = candidate.LockSha256,
                    modelSha256 = candidate.PublishedSha256, status = "COMPLETED",
                    runRoot = preflightRunRoot, modelRequests = 0, warmupRequests = 0,
                    gpuAllocation = preflightPhase.Allocation,
                    listenerRemoved = phases[^1].GetType().GetProperty("listenerRemoved")?.GetValue(phases[^1]),
                    completedAtUtc = DateTimeOffset.UtcNow
                });
                Save();
            }

            if (!goldenOnlyContinuation)
            {
                smokeRunRoot = validSmokeContinuation
                    ? correctedSmokeRunRoot!
                    : Path.Combine(acceptanceRoot,
                        $"llama-b12631-granite4-micro-smoke-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
                var smokeRequest = validSmokeContinuation
                    ? CreateGraniteMinimalSmokeRequest(model)
                    : CreateGraniteRequest(model, benchmarkTarget.Id,
                        GraniteMinimalSmokeUserPrompt, GraniteContextTokens, GraniteSmokeMaximumOutputTokens);
                smokePhase = await RunServerPhaseAsync("Smoke", smokeMarkerPath, smokeRunRoot,
                async (_, provider, governor, allocation) =>
                {
                    currentStage = "Smoke";
                    var estimate = new FabricResourceEstimate(true, allocation.TotalResidentBytes,
                        0, 0, GraniteContextTokens, kvCacheBytes, true, false,
                        AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                        AetherResourceGovernor.DefaultVramSafetyReserveBytes);
                    var decision = governor.Check(model, smokeRequest, 1,
                        FabricMode.LocalOnly, estimate);
                    RecordResourceDecision("SmokeRequest", "smoke", "Initial", decision);
                    Save();
                    try
                    {
                        smokeResponse = validSmokeContinuation
                            ? await provider.CompleteInstructionAsync(model, smokeRequest,
                                GraniteMinimalSmokeSystemPrompt, schema: null, CancellationToken.None)
                                .ConfigureAwait(false)
                            : await CompleteGraniteValidatedInstructionAsync(
                                provider, model, smokeRequest,
                                GraniteMinimalSmokeSystemPrompt, CancellationToken.None)
                                .ConfigureAwait(false);
                        smokeVisibleResponse = smokeResponse.Json;
                        smokeObservation = provider.LastObservation;
                        smokePassed = provider.LastObservation.HttpStatus == 200 &&
                            smokeResponse.Json.Trim() == "AETHER" &&
                            smokeResponse.DoneReason == "stop" &&
                            provider.LastObservation.ReasoningCharacters == 0 &&
                            provider.LastObservation.StreamCompletedAt is not null;
                        if (smokeResponse.InputTokens is null || smokeResponse.OutputTokens is null)
                            throw new InvalidDataException("Granite smoke stream omitted token metrics.");
                        if (smokeResponse.OutputTokens > GraniteSmokeMaximumOutputTokens)
                            throw new InvalidDataException("Granite smoke output exceeded its 64-token request budget.");
                        if (!smokePassed)
                        {
                            var trimmed = smokeResponse.Json.Trim();
                            smokeGateFailure = smokeResponse.DoneReason == "length"
                                ? "The 64-token completion limit was exhausted without a valid minimal-gate answer."
                                : smokeResponse.DoneReason != "stop"
                                    ? $"The model finished with `{smokeResponse.DoneReason}` instead of `stop`."
                                    : provider.LastObservation.ReasoningCharacters > 0
                                        ? "Unexpected reasoning text was emitted."
                                        : trimmed.Equals("AETHER", StringComparison.OrdinalIgnoreCase)
                                            ? "The answer differed only by capitalization."
                                            : "The trimmed visible answer was not exactly `AETHER`.";
                        }
                        if (!smokePassed && !validSmokeContinuation)
                            throw new InvalidDataException("Granite smoke did not return exactly AETHER with HTTP 200, stop, and no reasoning text.");
                    }
                    finally
                    {
                        smokeObservation = provider.LastObservation;
                        if (provider.LastObservation.RequestSentAt is not null)
                        {
                            var httpRequestConfirmed =
                                provider.LastObservation.ResponseHeadersAt is not null &&
                                provider.LastObservation.HttpStatus is not null;
                            transportAttempts.Add(new
                            {
                                phase = "Smoke", caseId = "smoke", stage = "Initial",
                                httpRequestConfirmed,
                                observation = provider.LastObservation,
                                visibleResponse = smokeVisibleResponse
                            });
                            if (httpRequestConfirmed &&
                                !requests.Any(item => (string?)item.GetType().GetProperty("phase")?.GetValue(item) == "Smoke"))
                                requests.Add(new
                                {
                                    phase = "Smoke", caseId = "smoke", stage = "Initial",
                                    httpRequestConfirmed = true,
                                    observation = provider.LastObservation,
                                    visibleResponse = smokeVisibleResponse
                                });
                        }
                        UpdateGraniteMarker(smokeMarkerPath, new
                        {
                            schema = 1, candidate.CandidateId,
                            candidateLockSha256 = candidate.LockSha256,
                            modelSha256 = candidate.PublishedSha256,
                            status = "RUNNING", runRoot = smokeRunRoot,
                            requestCount = requests.Count(item =>
                                (string?)item.GetType().GetProperty("phase")?.GetValue(item) == "Smoke"),
                            smokePassed, smokeGateFailure, visibleResponse = smokeVisibleResponse,
                            observation = smokeObservation,
                            updatedAtUtc = DateTimeOffset.UtcNow
                        });
                        currentStage = null;
                        Save();
                    }
                }).ConfigureAwait(false);
                if (validSmokeContinuation)
                {
                var phaseEvidence = JsonSerializer.SerializeToElement(phases[^1], FabricJson.Options);
                var modelHashBefore = phaseEvidence.GetProperty("modelHashBefore").GetString();
                var modelHashAfter = phaseEvidence.GetProperty("modelHashAfter").GetString();
                if (requests.Count(item =>
                        (string?)item.GetType().GetProperty("phase")?.GetValue(item) == "Smoke") != 1 ||
                    phaseEvidence.GetProperty("listenerRemoved").ValueKind != JsonValueKind.True ||
                    modelHashBefore != candidate.PublishedSha256 ||
                    modelHashAfter != candidate.PublishedSha256)
                    throw new InvalidDataException(
                        "Corrected Granite smoke did not preserve the model digest or complete listener cleanup.");
                }
                UpdateGraniteMarker(smokeMarkerPath, new
                {
                    schema = 1, candidate.CandidateId, candidateLockSha256 = candidate.LockSha256,
                    modelSha256 = candidate.PublishedSha256, status = "COMPLETED",
                    runRoot = smokeRunRoot, requestCount = requests.Count(item =>
                        (string?)item.GetType().GetProperty("phase")?.GetValue(item) == "Smoke"), smokePassed,
                    smokeGateFailure,
                    visibleResponse = smokeVisibleResponse,
                    observation = smokeObservation,
                    listenerRemoved = phases[^1].GetType().GetProperty("listenerRemoved")?.GetValue(phases[^1]),
                    modelHashAfter = phases[^1].GetType().GetProperty("modelHashAfter")?.GetValue(phases[^1]),
                    completedAtUtc = DateTimeOffset.UtcNow
                });
                Save();
            }

            if (validSmokeContinuation && !smokePassed)
            {
                finalStatus = "GRANITE 4.0 MICRO REJECTED AT VALID MINIMAL INSTRUCTION GATE";
                stopReason = smokeGateFailure;
                currentPhase = "SmokeRejected";
                completedAt = DateTimeOffset.UtcNow;
                Save();
            }
            else
            {
            goldenRunRoot = goldenOnlyContinuation
                ? goldenOnlyRunRoot!
                : Path.Combine(acceptanceRoot,
                    $"llama-b12631-granite4-micro-golden-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
            var benchmarkCases = CreateGoldenCases(benchmarkTarget.Id, "granite4-micro-3b",
                DateTimeOffset.UtcNow);
            ValidateGoldenCases(benchmarkCases, benchmarkTarget.Id);
            if (benchmarkCases.Length != 18)
                throw new InvalidDataException("Granite Golden phase does not contain exactly 18 cases.");
            await RunServerPhaseAsync("Golden", goldenMarkerPath, goldenRunRoot,
                async (runtime, provider, governor, allocation) =>
                {
                    currentPhase = "Golden";
                    currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                    using var scheduler = new AetherInferenceScheduler(governor,
                        new AetherModelTelemetry(), 1, providerControlsInferenceDeadline: true,
                        resourceEstimator: (_, inferenceRequest) =>
                        {
                            if (inferenceRequest.ContextTokens != GraniteContextTokens)
                                throw new InvalidDataException("Granite Golden request did not use the actual Reduced Context.");
                            currentStage = IsRepair(inferenceRequest.Prompt) ? "Repair" : "Initial";
                            return new FabricResourceEstimate(true, allocation.TotalResidentBytes,
                                0, 0, GraniteContextTokens, kvCacheBytes, true, false,
                                AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                                AetherResourceGovernor.DefaultVramSafetyReserveBytes);
                        },
                        observeResourceDecision: decision =>
                        {
                            RecordResourceDecision("GoldenRequest", currentCase, currentStage, decision);
                            Save();
                        });
                    var assistant = new AetherAssistant(scheduler);
                    foreach (var item in benchmarkCases)
                    {
                        currentCase = item.Id;
                        currentStage = null;
                        currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                        var before = ToProviderSmokeResources(currentHardware);
                        resourceSamples.Add(before);
                        Save();
                        async Task<FabricResponse> Inference(FabricModel requestedModel,
                            FabricRequest inferenceRequest, CancellationToken token)
                        {
                            currentStage = IsRepair(inferenceRequest.Prompt) ? "Repair" : "Initial";
                            try
                            {
                                return await CompleteGraniteValidatedInstructionAsync(provider,
                                    requestedModel, inferenceRequest, null, token).ConfigureAwait(false);
                            }
                            catch
                            {
                                providerFailures++;
                                throw;
                            }
                            finally
                            {
                                if (provider.LastObservation.RequestSentAt is not null)
                                {
                                    var httpRequestConfirmed =
                                        provider.LastObservation.ResponseHeadersAt is not null &&
                                        provider.LastObservation.HttpStatus is not null;
                                    transportAttempts.Add(new
                                    {
                                        phase = "Golden",
                                        caseId = item.Id,
                                        stage = currentStage ?? "Initial",
                                        httpRequestConfirmed,
                                        observation = provider.LastObservation
                                    });
                                    if (httpRequestConfirmed)
                                        requests.Add(new
                                        {
                                            phase = "Golden",
                                            caseId = item.Id,
                                            stage = currentStage ?? "Initial",
                                            httpRequestConfirmed = true,
                                            observation = provider.LastObservation
                                        });
                                }
                                UpdateGraniteMarker(goldenMarkerPath, new
                                {
                                    schema = 1, candidate.CandidateId,
                                    candidateLockSha256 = candidate.LockSha256,
                                    modelSha256 = candidate.PublishedSha256,
                                    status = "RUNNING", runRoot = goldenRunRoot,
                                    modelRequests = requests.Count(record =>
                                        (string?)record.GetType().GetProperty("phase")?.GetValue(record) == "Golden"),
                                    completedCases = cases.Count, currentCase = item.Id, currentStage,
                                    updatedAtUtc = DateTimeOffset.UtcNow
                                });
                                Save();
                            }
                        }

                        var result = await RunCaseAsync(assistant, provider, model, item, "D",
                            PromptStrategy.Reduced, CancellationToken.None,
                            actorPrefix: "Granite4Micro",
                            acceptanceInference: Inference,
                            modelResident: (_, _) => Task.FromResult(runtime.IsOwnedListenerAlive()),
                            validateQwenNonThinking: false,
                            forceQwenNonThinking: false).ConfigureAwait(false);
                        if (result.Transcripts.Count(trace => trace.Stage == "Repair") > 1)
                            throw new InvalidDataException("The Granite one-repair Golden contract was exceeded.");
                        currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                        var after = ToProviderSmokeResources(currentHardware);
                        resourceSamples.Add(after);
                        cases.Add(result);
                        currentCase = null;
                        currentStage = null;
                        UpdateGraniteMarker(goldenMarkerPath, new
                        {
                            schema = 1, candidate.CandidateId,
                            candidateLockSha256 = candidate.LockSha256,
                            modelSha256 = candidate.PublishedSha256,
                            status = "RUNNING", runRoot = goldenRunRoot,
                            modelRequests = requests.Count(record =>
                                (string?)record.GetType().GetProperty("phase")?.GetValue(record) == "Golden"),
                            completedCases = cases.Count,
                            updatedAtUtc = DateTimeOffset.UtcNow
                        });
                        Save();
                        Console.WriteLine($"Granite Golden Case {cases.Count}/18 completed: {item.Id}.");
                    }
                }).ConfigureAwait(false);
            goldenPhase = new("Golden", goldenRunRoot,
                (GraniteGpuAllocation)phases[^1].GetType().GetProperty("allocation")!.GetValue(phases[^1])!,
                (ProviderSmokeResources)phases[^1].GetType().GetProperty("resourcesAfterLoad")!.GetValue(phases[^1])!,
                (FabricResourceDecision)phases[^1].GetType().GetProperty("postLoadDecision")!.GetValue(phases[^1])!);

            if (cases.Count != 18)
                throw new InvalidDataException("Granite Golden phase did not complete all 18 cases.");
            summary = SummarizeVariant("D", "Reduced",
                "temperature=0; top_k=20; top_p=0.95; min_p=0; presence_penalty=1.5; repeat_penalty=1; repeat_last_n=64; seed omitted; ctx=8192; max=1536",
                cases.ToImmutableArray(), 18, providerFailures);
            modelDecision = summary.ModelQualityPasses == 18 && summary.Fallbacks == 0
                ? "GRANITE 4.0 MICRO SMALL-TIER QUALIFIED"
                : summary.ModelQualityPasses > 0
                    ? "GRANITE 4.0 MICRO BORDERLINE"
                    : "GRANITE 4.0 MICRO NOT QUALIFIED";
            if (summary.DirectModelPasses == 0 && summary.RepairPasses == 0 &&
                summary.Fallbacks == 17)
                stopReason = "SMALL-TIER MODEL CONTRACT MISMATCH SUSPECTED";
            finalStatus = modelDecision;
            currentPhase = "Completed";
            completedAt = DateTimeOffset.UtcNow;
            UpdateGraniteMarker(goldenMarkerPath, new
            {
                schema = 1, candidate.CandidateId, candidateLockSha256 = candidate.LockSha256,
                modelSha256 = candidate.PublishedSha256, status = "COMPLETED",
                runRoot = goldenRunRoot, goldenCases = 18, completedCases = cases.Count,
                modelRequests = requests.Count(item =>
                    (string?)item.GetType().GetProperty("phase")?.GetValue(item) == "Golden"),
                warmupRequests = 0, downloadRepeated = false, smokeRepeated = false,
                modelDecision, stopReason, completedAtUtc = completedAt
            });
            Save();
            }
        }
        catch (Exception ex)
        {
            failure = DescribeFailure(ex);
            finalStatus = "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED";
            completedAt = DateTimeOffset.UtcNow;
            try { Save(); }
            catch (Exception reportError)
            {
                Console.Error.WriteLine("Granite report persistence failed: " + DescribeFailure(reportError));
            }
        }

        if (File.Exists(reportJsonPath))
        {
            using var report = JsonDocument.Parse(File.ReadAllBytes(reportJsonPath));
            File.WriteAllText(reportMarkdownPath, BuildGraniteQualificationMarkdown(
                finalStatus ?? "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED",
                candidate, storeRoot, ggufMetadata, preStartEstimate, preStartDecision,
                resourcesBeforeLoad, smokePassed, smokeResponse, cases, summary, modelDecision,
                resourceSamples, phases, requests, failure, stopReason, phiBaseline, reportJsonPath,
                validSmokeContinuation, goldenOnlyContinuation, priorGoldenEvidence),
                new UTF8Encoding(false));
        }
        if (finalStatus is not null && !continuationMode)
            WriteGraniteMasterCheckpoint(masterCheckpointPath, candidate, storeRoot,
                modelDecision ?? finalStatus, requests.Count, cases.Count, summary,
                phiBaseline, stopReason, reportMarkdownPath);
        Console.WriteLine($"{finalStatus ?? "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED"}; cases={cases.Count}/18; requests={requests.Count}; report={reportJsonPath}");
        return modelDecision is not null ||
            finalStatus == "GRANITE 4.0 MICRO REJECTED AT VALID MINIMAL INSTRUCTION GATE" ? 0 : 1;
    }

    private static FabricRequest CreateGraniteRequest(FabricModel model, Guid targetId,
        string question, int contextTokens, int maximumOutputTokens)
    {
        var prompt = new AetherContextManager().Build(question, [targetId], []);
        return new(1, Guid.NewGuid(), "assistant-report", "de", prompt,
            ValidateGraniteAssistantPrompt(prompt).PromptHash, model.Id,
            contextTokens, maximumOutputTokens, 60, DataClassification.Normal);
    }

    private static FabricRequest CreateGraniteMinimalSmokeRequest(FabricModel model) =>
        new(1, Guid.NewGuid(), AetherResourceGovernor.LocalAcceptanceTransportSmokeTask, "de",
            GraniteMinimalSmokeUserPrompt,
            AetherPromptRegistry.HashFor(
                AetherResourceGovernor.LocalAcceptanceTransportSmokeTask,
                GraniteMinimalSmokeUserPrompt),
            model.Id, GraniteContextTokens, GraniteSmokeMaximumOutputTokens, 60,
            DataClassification.Normal);

    private static object CreateGraniteMinimalSmokeBody(FabricModel model) =>
        LlamaAcceptanceProvider.CreateInstructionBody(model.Id, GraniteMinimalSmokeSystemPrompt,
            GraniteMinimalSmokeUserPrompt, GraniteSmokeMaximumOutputTokens, schema: null);

    private static string SerializeGraniteMinimalSmokeBody(FabricModel model) =>
        JsonSerializer.Serialize(CreateGraniteMinimalSmokeBody(model),
            LlamaAcceptanceProvider.InstructionJsonOptions);

    private static void ValidateGraniteMinimalSmokeBody(JsonElement body)
    {
        var properties = body.EnumerateObject().Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        var expectedProperties = new[]
        {
            "model", "messages", "stream", "stream_options", "temperature", "top_k",
            "top_p", "min_p", "presence_penalty", "repeat_penalty", "repeat_last_n",
            "samplers", "max_tokens"
        };
        if (!properties.SetEquals(expectedProperties) ||
            body.GetProperty("model").GetString() != GraniteModelAlias ||
            !body.GetProperty("stream").GetBoolean() ||
            !body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean() ||
            body.GetProperty("max_tokens").GetInt32() != GraniteSmokeMaximumOutputTokens)
            throw new InvalidDataException(
                "Granite minimal smoke request fields differ from the direct streaming contract.");

        var messages = body.GetProperty("messages");
        if (messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() != 2 ||
            messages[0].GetProperty("role").GetString() != "system" ||
            messages[0].GetProperty("content").GetString() != GraniteMinimalSmokeSystemPrompt ||
            messages[1].GetProperty("role").GetString() != "user" ||
            messages[1].GetProperty("content").GetString() != GraniteMinimalSmokeUserPrompt)
            throw new InvalidDataException(
                "Granite minimal smoke must send the exact direct system and user messages.");

        if (body.GetProperty("temperature").GetInt32() != 0 ||
            body.GetProperty("top_k").GetInt32() != 20 ||
            body.GetProperty("top_p").GetDouble() != 0.95 ||
            body.GetProperty("min_p").GetInt32() != 0 ||
            body.GetProperty("presence_penalty").GetDouble() != 1.5 ||
            body.GetProperty("repeat_penalty").GetInt32() != 1 ||
            body.GetProperty("repeat_last_n").GetInt32() != 64 ||
            !body.GetProperty("samplers").EnumerateArray().Select(item => item.GetString())
                .SequenceEqual(new[]
                {
                    "penalties", "dry", "top_n_sigma", "top_k", "typ_p", "top_p",
                    "min_p", "xtc", "temperature"
                }) ||
            body.TryGetProperty("response_format", out _) ||
            body.TryGetProperty("think", out _) ||
            body.TryGetProperty("chat_template_kwargs", out _) ||
            body.TryGetProperty("reasoning_format", out _) ||
            body.TryGetProperty("stop", out _))
            throw new InvalidDataException(
                "Granite minimal smoke must retain AETHER sampling and omit schema, stop, and model-specific fields.");
    }

    private static GraniteAssistantPromptContract ValidateGraniteAssistantPrompt(
        string prompt)
    {
        string promptHash;
        try
        {
            promptHash = AetherPromptRegistry.HashFor("assistant-report", prompt);
        }
        catch (JsonException)
        {
            throw new FabricContractException("Granite-Preflight-Prompt",
                "assistant-report prompt must be valid AETHER JSON.",
                "prompt", "AETHER assistant-report JSON", "invalid JSON",
                "Build prompts with AetherContextManager.Build.");
        }

        using var document = JsonDocument.Parse(prompt);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("allowedEvidenceIds", out var allowedIds) ||
            allowedIds.ValueKind != JsonValueKind.Array)
            throw new FabricContractException("Granite-Preflight-Prompt",
                "assistant-report prompt is missing the allowed evidence ID array.",
                "allowedEvidenceIds", "array of GUID strings", "missing or invalid");

        var evidenceIds = ImmutableArray.CreateBuilder<Guid>();
        foreach (var item in allowedIds.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !item.TryGetGuid(out var id))
                throw new FabricContractException("Granite-Preflight-Prompt",
                    "allowed evidence IDs must be GUID strings.",
                    "allowedEvidenceIds", "GUID string", item.ValueKind.ToString());
            evidenceIds.Add(id);
        }
        var allowedIdSet = evidenceIds.ToHashSet();
        if (document.RootElement.TryGetProperty("qualifiedFacts", out var qualifiedFacts) &&
            qualifiedFacts.ValueKind == JsonValueKind.Array)
        {
            foreach (var fact in qualifiedFacts.EnumerateArray())
            {
                if (!fact.TryGetProperty("evidenceIds", out var factEvidenceIds) ||
                    factEvidenceIds.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var factEvidenceId in factEvidenceIds.EnumerateArray())
                {
                    if (factEvidenceId.ValueKind != JsonValueKind.String ||
                        !factEvidenceId.TryGetGuid(out var factId) || !allowedIdSet.Contains(factId))
                        throw new FabricContractException("Granite-Preflight-Prompt",
                            "qualifiedFacts references an ID outside allowedEvidenceIds.",
                            "qualifiedFacts.evidenceIds", "GUID in allowedEvidenceIds",
                            factEvidenceId.ValueKind == JsonValueKind.String
                                ? factEvidenceId.GetString() : factEvidenceId.ValueKind.ToString());
                }
            }
        }

        var schema = JsonSerializer.SerializeToElement(
            AetherPromptRegistry.OllamaFormatFor("assistant-report", prompt), FabricJson.Options);
        var validSchema = schema.ValueKind == JsonValueKind.Object &&
            schema.TryGetProperty("type", out var type) && type.GetString() == "object" &&
            schema.TryGetProperty("properties", out var properties) &&
            properties.ValueKind == JsonValueKind.Object &&
            properties.TryGetProperty("summary", out _) &&
            properties.TryGetProperty("findings", out _) &&
            properties.TryGetProperty("recommendations", out _) &&
            schema.TryGetProperty("required", out var required) &&
            required.ValueKind == JsonValueKind.Array &&
            new[] { "summary", "findings", "recommendations" }.All(name =>
                required.EnumerateArray().Any(item =>
                    item.ValueKind == JsonValueKind.String && item.GetString() == name));
        if (!validSchema)
            throw new FabricContractException("Granite-Preflight-Schema",
                "assistant-report schema does not contain the required AETHER answer fields.",
                "response_format", "summary, findings, recommendations", "incomplete schema");

        return new(promptHash, evidenceIds.ToImmutable(), schema);
    }

    private static async Task<FabricResponse> CompleteGraniteValidatedInstructionAsync(
        LlamaAcceptanceProvider provider, FabricModel model, FabricRequest request,
        string? systemPrompt, CancellationToken token)
    {
        var promptContract = ValidateGraniteAssistantPrompt(request.Prompt);
        if (promptContract.PromptHash != request.PromptHash)
            throw new FabricContractException("Granite-Preflight-Prompt",
                "assistant-report prompt identity does not match its stored hash.",
                "promptHash", promptContract.PromptHash, request.PromptHash);
        var instruction = systemPrompt ??
            AetherPromptRegistry.InstructionFor(request.Task, request.Prompt);
        return await provider.CompleteInstructionAsync(model, request, instruction,
            promptContract.Schema, token).ConfigureAwait(false);
    }

    private static GraniteGpuAllocation ReadGraniteGpuAllocation(string startupLog, bool allowCpuKv = false)
    {
        var offload = Regex.Matches(startupLog,
            @"offloaded\s+(?<actual>\d+)\s*/\s*(?<total>\d+)\s+layers\s+to\s+GPU",
            RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)).Cast<Match>().LastOrDefault();
        if (offload is null ||
            !int.TryParse(offload.Groups["actual"].Value, out var offloaded) ||
            !int.TryParse(offload.Groups["total"].Value, out var total) ||
            offloaded <= 0 || total <= 0)
            throw new InvalidDataException("Granite llama.cpp startup log is missing a nonzero GPU layer-offload measurement.");

        static long? FindLastNonZeroBuffer(string log, string device, string name)
        {
            var matches = Regex.Matches(log,
                $@"{Regex.Escape(device)}\s+{Regex.Escape(name)} buffer size\s*=\s*(?<mib>\d+(?:\.\d+)?)\s*MiB",
                RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
            foreach (Match match in matches.Cast<Match>().Reverse())
            {
                var mib = decimal.Parse(match.Groups["mib"].Value,
                    System.Globalization.CultureInfo.InvariantCulture);
                if (mib <= 0) continue;
                return decimal.ToInt64(decimal.Round(mib * 1024 * 1024, 0,
                    MidpointRounding.AwayFromZero));
            }
            return null;
        }

        long RequireCudaBuffer(string name) =>
            FindLastNonZeroBuffer(startupLog, "CUDA0", name) ??
            throw new InvalidDataException($"Granite startup log is missing a nonzero CUDA0 {name} buffer measurement.");

        var weights = RequireCudaBuffer("model");
        var kv = FindLastNonZeroBuffer(startupLog, "CUDA0", "KV") ??
            (allowCpuKv && FindLastNonZeroBuffer(startupLog, "CPU", "KV") is > 0
                ? 0
                : throw new InvalidDataException("Granite startup log is missing a nonzero CUDA0 KV buffer measurement."));
        var compute = RequireCudaBuffer("compute");
        return new(offloaded, total, weights, kv, compute,
            checked(weights + kv + compute));
    }

    private static string BuildGraniteQualificationMarkdown(string status,
        GraniteCandidate candidate, string storeRoot, GraniteGgufMetadata metadata,
        FabricResourceEstimate? startupEstimate, FabricResourceDecision? preStartDecision,
        ProviderSmokeResources? preStartHardware, bool smokePassed, FabricResponse? smoke,
        IReadOnlyCollection<CaseResult> cases, VariantReport? summary, string? modelDecision,
        IReadOnlyCollection<ProviderSmokeResources> samples, IReadOnlyCollection<object> phases,
        IReadOnlyCollection<object> requests, string? failure, string? stopReason,
        (string ModelId, int DirectPasses, int RepairPasses, int Fallbacks) phiBaseline,
        string reportPath, bool validSmokeContinuation = false,
        bool goldenOnlyContinuation = false,
        GranitePriorGoldenEvidence? priorGoldenEvidence = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# AETHER GRANITE 4.0 MICRO QUALIFICATION");
        builder.AppendLine();
        builder.AppendLine($"**{status}**");
        if (modelDecision is not null) builder.AppendLine($"**Model decision: {modelDecision}**");
        builder.AppendLine();
        builder.AppendLine($"- Candidate: `{candidate.CandidateId}`; source revision `{candidate.SourceRevision}`; asset commit `{candidate.AssetCommit}`.");
        builder.AppendLine($"- IBM Granite 4.0 Micro 3B; Apache-2.0; architecture `{metadata.Architecture}`; context `{metadata.ContextLength}`.");
        builder.AppendLine($"- GGUF `{candidate.FileName}`; Q4_K_M; {candidate.FileSize} bytes; SHA-256 `{candidate.PublishedSha256}`.");
        builder.AppendLine($"- Store: `{storeRoot}`; ownership `AetherAcceptance`; read-only model blob.");
        builder.AppendLine($"- Runtime: llama.cpp {GraniteRuntimeBuild}; `{GraniteRuntimeCommit}`; Windows x64; CUDA 13.5.");
        builder.AppendLine($"- Runtime phases: `{phases.Count}`; all model requests: `{requests.Count}`; no download retry.");
        builder.AppendLine();
        builder.AppendLine("## Candidate provenance and compatibility");
        builder.AppendLine();
        builder.AppendLine("- Official IBM HF GGUF repository, pinned commit and official Q4_K_M asset. No community quantization, mirror, or alternate Granite variant was used.");
        builder.AppendLine("- The single 2,099,502,528-byte download matched the published SHA-256. Initial local GGUF parsing stopped before model inference because the parser treated the per-layer KV-head array as a scalar; parser support was corrected offline, the unchanged blob was re-hashed, and the original attempt marker was preserved. No second download occurred.");
        builder.AppendLine($"- GGUF: version {metadata.Version}; tensors {metadata.TensorCount}; file type {metadata.FileType}; parameters {(metadata.ParameterCount?.ToString() ?? "not published in GGUF metadata")}.");
        builder.AppendLine($"- Tokenizer `{metadata.TokenizerModel}`; BOS `{metadata.BosToken}`; EOS `{metadata.EosToken}`; vocabulary entries {metadata.TokenCount}.");
        builder.AppendLine($"- Embedded chat-template SHA-256 `{metadata.ChatTemplateSha256}`; system prompt supported; thinking switch absent; vision tensors {metadata.VisionTensorCount}.");
        builder.AppendLine("- Pinned b12631 maps GGUF `granite` to `llama_model_granite`; its 40-layer/2560-embedding loader identifies this configuration as 3B. Jinja template rendering is enabled; no Qwen/Mistral thinking fields were sent.");
        builder.AppendLine();
        builder.AppendLine("## Ressourcenvertrag");
        builder.AppendLine();
        builder.AppendLine($"- Reduced Context `{GraniteContextTokens}`, one slot, text-only; estimated F16 KV cache `{startupEstimate?.EstimatedKvCacheBytes}` bytes. No projector or maximum-context reserve.");
        builder.AppendLine($"- Startup compute estimate `{GraniteStartupComputeEstimateBytes}` bytes, separately measured runtime compute is persisted per server phase. Existing reserves remain 8 GiB RAM / 2 GiB VRAM.");
        if (preStartHardware is not null)
            builder.AppendLine($"- Pre-start free RAM `{preStartHardware.FreeRamBytes}`; free VRAM `{preStartHardware.FreeVramBytes}`.");
        if (preStartDecision is not null)
            builder.AppendLine($"- Pre-start decision `{preStartDecision.ResourceDecision}`; required total RAM `{preStartDecision.RequiredTotalRamBytes}`; required total VRAM `{preStartDecision.RequiredTotalVramBytes}`; reason: {preStartDecision.ResourceDecisionReason}");
        builder.AppendLine("- After model load, weights/KV/compute are recorded as resident. Golden request checks require zero additional model-weight/KV bytes, fresh measurements, and the unchanged safety reserves.");
        builder.AppendLine();
        builder.AppendLine(goldenOnlyContinuation
            ? "## Final Golden-only continuation"
            : validSmokeContinuation ? "## Corrected smoke server startup" : "## Nichtgenerativer Preflight");
        builder.AppendLine();
        builder.AppendLine(goldenOnlyContinuation
            ? "- The previously passed valid minimal smoke is historical evidence only. No smoke, warm-up, or preflight server phase was run; the new server process was used for the 18 Golden cases."
            : validSmokeContinuation
                ? "- The earlier successful non-generative preflight was not repeated. The new server process was started solely for the corrected smoke; on smoke success, a separate process is used for Golden."
                : "- One pinned b12631 server process per phase; localhost-only; health and model endpoint checked; `--no-mmproj`; model Jinja template enabled.");
        foreach (var phase in phases)
        {
            var element = JsonSerializer.SerializeToElement(phase, FabricJson.Options);
            var allocation = element.TryGetProperty("allocation", out var allocationValue) &&
                allocationValue.ValueKind == JsonValueKind.Object ? allocationValue : default;
            var offloadedLayers = allocation.ValueKind == JsonValueKind.Object
                ? allocation.GetProperty("offloadedLayers").GetInt32() : 0;
            var totalLayers = allocation.ValueKind == JsonValueKind.Object
                ? allocation.GetProperty("totalLayers").GetInt32() : 0;
            var phaseName = element.GetProperty("name").GetString();
            var runRoot = element.GetProperty("runRoot").GetString();
            var listenerRemoved = element.TryGetProperty("listenerRemoved", out var listener)
                && listener.ValueKind == JsonValueKind.True;
            var cleanupFailure = element.TryGetProperty("cleanupFailure", out var cleanup) &&
                cleanup.ValueKind != JsonValueKind.Null ? "see JSON" : "none";
            var weightsBytes = allocation.ValueKind == JsonValueKind.Object
                ? allocation.GetProperty("modelWeightsBytes").GetInt64() : (long?)null;
            var kvBytes = allocation.ValueKind == JsonValueKind.Object
                ? allocation.GetProperty("kvCacheBytes").GetInt64() : (long?)null;
            var computeBytes = allocation.ValueKind == JsonValueKind.Object
                ? allocation.GetProperty("computeBufferBytes").GetInt64() : (long?)null;
            var totalBytes = allocation.ValueKind == JsonValueKind.Object
                ? allocation.GetProperty("totalResidentBytes").GetInt64() : (long?)null;
            builder.AppendLine($"- {phaseName}: RunRoot `{runRoot}`; GPU layers `{offloadedLayers}/{totalLayers}`; weights/KV/compute/resident bytes `{weightsBytes}/{kvBytes}/{computeBytes}/{totalBytes}`; listener removed `{listenerRemoved}`; cleanup failure `{cleanupFailure}`.");
        }
        if (cases.Count == 0 && requests.Count == 0 && failure is not null)
        {
            builder.AppendLine();
            builder.AppendLine("## Root cause and stop");
            builder.AppendLine();
            if (failure.Contains("JsonReaderException", StringComparison.Ordinal))
            {
                builder.AppendLine("- The pre-start resource guard was given plain prose as an `assistant-report` prompt. `AetherPromptRegistry.HashFor` parses that prompt as AETHER JSON and rejected the first character `P` (`JsonReaderException`).");
                builder.AppendLine("- The request-construction helper has since been corrected to build a valid AETHER context prompt. The original qualification was not resumed or retried.");
            }
            else
            {
                builder.AppendLine($"- Qualification stopped before the first model request: `{failure}`.");
            }
            builder.AppendLine(validSmokeContinuation
                ? "- No valid smoke request or Golden request was sent; the prior preflight evidence remains historical and was not repeated."
                : "- Preflight marker absent; no llama-server phase started; no smoke request, Golden request, model-quality observation, or model decision was produced.");
        }
        builder.AppendLine();
        builder.AppendLine("## Smoke");
        builder.AppendLine();
        if (goldenOnlyContinuation)
        {
            builder.AppendLine($"- Prior smoke passed: response `{priorGoldenEvidence?.SmokeResponse}`; HTTP `{priorGoldenEvidence?.SmokeHttpStatus}`; finish `{priorGoldenEvidence?.SmokeFinishReason}`; reasoning characters `{priorGoldenEvidence?.SmokeReasoningCharacters}`.");
            builder.AppendLine($"- Evidence: `{priorGoldenEvidence?.ReportPath}`. No smoke request was sent in this Golden-only run.");
        }
        else
        {
        var smokeRecord = requests.FirstOrDefault(item =>
            JsonSerializer.SerializeToElement(item, FabricJson.Options).GetProperty("phase").GetString() == "Smoke");
        var smokeHttpStatus = smokeRecord is null ? "none" :
            JsonSerializer.SerializeToElement(smokeRecord, FabricJson.Options)
                .GetProperty("observation").GetProperty("httpStatus").ToString();
        builder.AppendLine($"- Passed: `{smokePassed}`; requested direct user message `{GraniteMinimalSmokeUserPrompt}`; response `{smoke?.Json ?? "none"}`; HTTP `{smokeHttpStatus}`; finish `{smoke?.DoneReason ?? "none"}`; input/output tokens `{smoke?.InputTokens}/{smoke?.OutputTokens}`.");
        if (validSmokeContinuation)
            builder.AppendLine("- System message used the embedded Granite template default. No context JSON, evidence/claim instructions, `assistant-report` response schema, grammar, repair contract, or Qwen/Mistral field was sent; `max_tokens=64`, streaming enabled.");
        builder.AppendLine(requests.Any(item =>
            JsonSerializer.SerializeToElement(item, FabricJson.Options).GetProperty("phase").GetString() == "Smoke")
            ? "- One smoke request was recorded; it was not retried."
            : "- No smoke model request was sent; the pre-start resource check failed first.");
        }
        builder.AppendLine();
        builder.AppendLine("## 18 Golden cases");
        builder.AppendLine();
        if (goldenOnlyContinuation && priorGoldenEvidence is not null)
        {
            builder.AppendLine($"- The previous technically aborted run `{priorGoldenEvidence.RunId}` is preserved at `{priorGoldenEvidence.ReportPath}`: {priorGoldenEvidence.CompletedCases}/18 cases and {priorGoldenEvidence.GoldenRequests} confirmed Golden requests. This run starts from Case 1.");
            builder.AppendLine($"- The stale sample was captured `{priorGoldenEvidence.StaleSnapshotCapturedAt:O}` and expired `{priorGoldenEvidence.StaleSnapshotExpiredAt:O}`; cleanup started `{priorGoldenEvidence.CleanupStartedAt:O}`. The old report lacked the exact failed resource-check timestamp.");
        }
        builder.AppendLine($"- Complete: `{cases.Count}/18`; initial direct quality passes `{summary?.DirectModelPasses ?? 0}`; repair quality passes `{summary?.RepairPasses ?? 0}`; fallbacks `{summary?.Fallbacks ?? 0}`; product-answer passes `{summary?.ProductAnswerPasses ?? 0}`.");
        builder.AppendLine($"- Provider failures `{summary?.ProviderFailures ?? 0}`; input/output tokens `{summary?.TotalInputTokens ?? 0}/{summary?.TotalOutputTokens ?? 0}`.");
        builder.AppendLine();
        builder.AppendLine("| Case | Intent | Initial | Repair | Fallback | TTFT s | Generation s | Tokens in/out |");
        builder.AppendLine("|---|---|---|---|---:|---:|---:|---:|");
        foreach (var item in cases)
            builder.AppendLine($"| {item.CaseId} | {item.Intent} | {item.InitialValidation} | {item.RepairResult} | {item.Fallback} | {item.FirstTokenSeconds?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} | {item.GenerationSeconds?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} | {item.InitialInputTokens}/{item.InitialOutputTokens} |");
        builder.AppendLine();
        builder.AppendLine("False positives, false negatives, contradictions, and missing limitations are reported only if the existing harness instruments them; otherwise no zero is inferred.");
        builder.AppendLine();
        builder.AppendLine("## Performance and comparison");
        builder.AppendLine();
        builder.AppendLine($"- Average initial TTFT `{AverageNullable(cases.Select(item => item.FirstTokenSeconds))?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} s`; average initial generation `{AverageNullable(cases.Select(item => item.GenerationSeconds))?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} s`.");
        builder.AppendLine($"- RAM/VRAM sample count `{samples.Count}`; minimum free RAM `{MinNullable(samples.Select(item => item.FreeRamBytes))}`; minimum free VRAM `{MinNullable(samples.Select(item => item.FreeVramBytes))}`.");
        builder.AppendLine($"- Maximum CPU/GPU utilization samples `{MaxNullable(samples.Select(item => item.CpuPercent))}%` / `{MaxNullable(samples.Select(item => item.GpuPercent))}%`.");
        builder.AppendLine($"- Phi D `{phiBaseline.ModelId}`: {phiBaseline.DirectPasses} direct / {phiBaseline.RepairPasses} repair / {phiBaseline.Fallbacks} fallbacks.");
        builder.AppendLine("- Qwen3.5 2B: 0/0/17; Qwen3.5 4B: 0/0/17, 12/18 accepted product answers; Ministral 3 8B: 0/0/17, 12/18 accepted product answers.");
        builder.AppendLine(modelDecision is null
            ? $"- Granite model decision: `NOT EVALUATED`; qualification status: `{status}`."
            : $"- Granite decision: `{modelDecision}`.");
        if (stopReason is not null) builder.AppendLine($"- Stop reason: `{stopReason}`; no further model inference is permitted in this qualification.");
        if (failure is not null) builder.AppendLine($"- Technical failure: `{failure}`.");
        builder.AppendLine();
        builder.AppendLine("## Persisted evidence");
        builder.AppendLine();
        builder.AppendLine($"- Full JSON report: `{reportPath}`.");
        builder.AppendLine(phases.Count > 0
            ? "- Runtime logs and per-phase cleanup evidence are under each recorded RunRoot; raw generation logs stop at model readiness to avoid persisting hidden reasoning."
            : "- No runtime log or cleanup evidence exists because no server process was started.");
        return builder.ToString();
    }

    private static string BuildGraniteValidSmokeContinuationMarkdown(JsonElement report,
        string smokeReportPath, string requestPath)
    {
        var smoke = report.GetProperty("smoke");
        var status = report.GetProperty("status").GetString() ?? "UNKNOWN";
        var request = report.GetProperty("requests").EnumerateArray()
            .FirstOrDefault(item => item.GetProperty("phase").GetString() == "Smoke");
        var observation = request.ValueKind == JsonValueKind.Object
            ? request.GetProperty("observation") : default;
        var response = smoke.GetProperty("response");
        var smokePhase = report.GetProperty("phases").EnumerateArray()
            .FirstOrDefault(item => item.GetProperty("name").GetString() == "Smoke");
        var listenerRemoved = smokePhase.ValueKind == JsonValueKind.Object &&
            smokePhase.TryGetProperty("listenerRemoved", out var listener) &&
            listener.ValueKind == JsonValueKind.True;
        var goldenRequests = report.GetProperty("requests").EnumerateArray()
            .Count(item => item.GetProperty("phase").GetString() == "Golden");
        var completedCases = report.GetProperty("cases").GetArrayLength();
        var builder = new StringBuilder()
            .AppendLine("# AETHER GRANITE 4.0 MICRO VALID SMOKE CONTINUATION")
            .AppendLine()
            .AppendLine($"**{status}**")
            .AppendLine()
            .AppendLine("## Preserved attempts")
            .AppendLine()
            .AppendLine("- The original pre-start prompt-construction failure remains a zero-request technical attempt.")
            .AppendLine("- The prior continuation's structured smoke remains invalidated by the proven context-JSON/assistant-report integration defect.")
            .AppendLine("- Historical reports and markers were not overwritten or reclassified.")
            .AppendLine()
            .AppendLine("## Corrected minimal request")
            .AppendLine()
            .AppendLine($"- Direct user message: `{GraniteMinimalSmokeUserPrompt}`.")
            .AppendLine($"- System message: `{GraniteMinimalSmokeSystemPrompt}` (embedded Granite template default).")
            .AppendLine("- No AETHER context JSON, evidence/claim/repair instructions, response schema, grammar, Qwen thinking field, or Mistral field.")
            .AppendLine($"- `max_tokens={GraniteSmokeMaximumOutputTokens}`; streaming enabled; documented AETHER sampling unchanged.")
            .AppendLine($"- Serialized request contract: `{requestPath}`.")
            .AppendLine("- The successful non-generative preflight was not repeated. The new server process served the corrected smoke only; a distinct process served Golden only if the smoke passed.")
            .AppendLine()
            .AppendLine("## Smoke result")
            .AppendLine();
        if (observation.ValueKind == JsonValueKind.Object)
        {
            builder.AppendLine($"- Exactly one smoke request. HTTP `{observation.GetProperty("httpStatus")}`; finish `{observation.GetProperty("finishReason")}`; prompt/completion tokens `{observation.GetProperty("promptTokens")}/{observation.GetProperty("completionTokens")}`.")
                .AppendLine($"- Visible response `{smoke.GetProperty("visibleResponse").GetString()}`; trimmed response `{smoke.GetProperty("trimmedResponse").GetString()}`.")
                .AppendLine($"- Reasoning field observed `{observation.GetProperty("reasoningFieldObserved").GetBoolean()}`; reasoning characters `{observation.GetProperty("reasoningCharacters").GetInt32()}`.")
                .AppendLine($"- Listener removed `{listenerRemoved}`; model digest before/after `{(smokePhase.ValueKind == JsonValueKind.Object ? smokePhase.GetProperty("modelHashBefore").GetString() : "not recorded")}` / `{(smokePhase.ValueKind == JsonValueKind.Object ? smokePhase.GetProperty("modelHashAfter").GetString() : "not recorded")}`.");
        }
        else
        {
            builder.AppendLine("- No smoke request was sent.");
        }
        if (smoke.TryGetProperty("gateFailure", out var gateFailure) &&
            gateFailure.ValueKind == JsonValueKind.String)
            builder.AppendLine($"- Minimal-gate result: `{gateFailure.GetString()}`.");
        builder.AppendLine($"- Golden requests `{goldenRequests}`; completed cases `{completedCases}/18`.");
        var modelDecision = report.GetProperty("modelDecision");
        builder.AppendLine(modelDecision.ValueKind == JsonValueKind.String
            ? $"- Model decision: `{modelDecision.GetString()}`."
            : "- No Golden model decision was made.");
        builder.AppendLine()
            .AppendLine("## Reports")
            .AppendLine()
            .AppendLine($"- Valid-smoke continuation report: `{smokeReportPath}`.")
            .AppendLine($"- Full run JSON: `{Path.Combine(Path.GetDirectoryName(smokeReportPath)!, GraniteValidSmokeQualificationJsonName)}`.")
            .AppendLine($"- Full qualification report: `{Path.Combine(Path.GetDirectoryName(smokeReportPath)!, GraniteValidSmokeQualificationMarkdownName)}`.");
        if (response.ValueKind == JsonValueKind.Object &&
            response.TryGetProperty("outputTokens", out var outputTokens) &&
            outputTokens.ValueKind == JsonValueKind.Number)
            builder.AppendLine($"- Persisted completion tokens: `{outputTokens.GetInt32()}`.");
        return builder.ToString();
    }

    private static void WriteGraniteMasterCheckpoint(string path, GraniteCandidate candidate,
        string storeRoot, string decision, int modelRequestsSent, int completedCases,
        VariantReport? summary,
        (string ModelId, int DirectPasses, int RepairPasses, int Fallbacks) phiBaseline,
        string? stopReason, string reportPath)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# AETHER Local AI Master Checkpoint");
        builder.AppendLine();
        builder.AppendLine($"Updated: {DateTimeOffset.UtcNow:O}");
        builder.AppendLine();
        builder.AppendLine("## Runtime");
        builder.AppendLine();
        builder.AppendLine($"- Qualified runtime: upstream llama.cpp {GraniteRuntimeBuild}, commit `{GraniteRuntimeCommit}`, Windows x64, CUDA 13.5.");
        builder.AppendLine("- The shared resource guard distinguishes pre-start model/KV/compute requirements from resident-model request reserves. Resident weights are not charged twice; text-only uses one slot and no projector.");
        builder.AppendLine();
        builder.AppendLine("## Model decisions");
        builder.AppendLine();
        builder.AppendLine($"- Phi D: `{phiBaseline.ModelId}`, {phiBaseline.DirectPasses} direct / {phiBaseline.RepairPasses} repair / {phiBaseline.Fallbacks} fallbacks (existing baseline).");
        builder.AppendLine("- Qwen3.5 2B: 0 direct / 0 repair / 17 fallbacks.");
        builder.AppendLine("- Qwen3.5 4B: 0 direct / 0 repair / 17 fallbacks; 12/18 accepted final product answers; not qualified.");
        builder.AppendLine("- Ministral 3 8B: 0 direct / 0 repair / 17 fallbacks; 12/18 accepted final product answers; not qualified.");
        builder.AppendLine(summary is null
            ? $"- IBM Granite 4.0 Micro 3B: technical qualification stopped (`{decision}`); {modelRequestsSent} model requests sent and {completedCases}/18 Golden cases completed; model quality was not evaluated and no model decision was made."
            : $"- IBM Granite 4.0 Micro 3B: `{decision}`; direct `{summary.DirectModelPasses}`, repair `{summary.RepairPasses}`, fallbacks `{summary.Fallbacks}`, product answers `{summary.ProductAnswerPasses}/18`.");
        builder.AppendLine($"- Pinned candidate: `{candidate.CandidateId}`; IBM source `{candidate.SourceRepository}@{candidate.SourceRevision}`; SHA-256 `{candidate.PublishedSha256}`; store `{storeRoot}`.");
        if (stopReason is not null) builder.AppendLine($"- Strategic stop: `{stopReason}`. Do not start another small-tier inference run under this checkpoint.");
        builder.AppendLine();
        builder.AppendLine($"Full Granite report: `{reportPath}`.");
        var text = builder.ToString();
        if (File.Exists(path))
            throw new IOException("The local AI master checkpoint already exists; refusing to overwrite it.");
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    private static void AppendGraniteContinuationEvidence(string priorJsonPath,
        string priorMarkdownPath, string masterCheckpointPath, string continuationReportPath,
        JsonElement continuationReport,
        (string ModelId, int DirectPasses, int RepairPasses, int Fallbacks) phiBaseline)
    {
        var status = continuationReport.GetProperty("status").GetString() ??
            "GRANITE 4.0 MICRO TECHNICAL QUALIFICATION FAILED";
        var modelDecision = continuationReport.GetProperty("modelDecision").ValueKind == JsonValueKind.String
            ? continuationReport.GetProperty("modelDecision").GetString() : null;
        var requests = continuationReport.GetProperty("requests").GetArrayLength();
        var completedCases = continuationReport.GetProperty("cases").GetArrayLength();
        var summary = new JsonObject
        {
            ["status"] = status,
            ["modelDecision"] = modelDecision,
            ["modelRequests"] = requests,
            ["completedCases"] = completedCases,
            ["report"] = continuationReportPath
        };
        if (continuationReport.TryGetProperty("failure", out var failure) &&
            failure.ValueKind == JsonValueKind.String)
            summary["failure"] = failure.GetString();
        if (continuationReport.TryGetProperty("reportFinalizationFailure", out var finalizationFailure) &&
            finalizationFailure.ValueKind == JsonValueKind.String)
            summary["reportFinalizationFailure"] = finalizationFailure.GetString();

        var priorNode = JsonNode.Parse(File.ReadAllText(priorJsonPath)) as JsonObject ??
            throw new InvalidDataException("The preserved Granite JSON report is not an object.");
        if (priorNode.ContainsKey("continuation"))
            throw new InvalidOperationException("The original Granite report already contains continuation evidence.");
        priorNode["continuation"] = summary.DeepClone();
        WriteJsonAtomically(priorJsonPath, priorNode);

        var section = new StringBuilder()
            .AppendLine()
            .AppendLine("## Authorized continuation")
            .AppendLine()
            .AppendLine("- Reason: `Resource guard contract corrected offline; previous attempt sent zero Golden model requests`.")
            .AppendLine("- Prior attempt remains preserved as a zero-request technical failure; no previous qualification status or model decision was changed.")
            .AppendLine($"- Continuation status: `{status}`; model decision: `{modelDecision ?? "NOT EVALUATED"}`.")
            .AppendLine($"- Model requests: `{requests}`; completed Golden cases: `{completedCases}/18`.")
            .AppendLine($"- Continuation report: `{continuationReportPath}`.")
            .ToString();
        if (continuationReport.TryGetProperty("failure", out failure) &&
            failure.ValueKind == JsonValueKind.String)
            section += $"- Technical failure: `{failure.GetString()}`." + Environment.NewLine;
        File.AppendAllText(priorMarkdownPath, section, new UTF8Encoding(false));

        var checkpointSection = new StringBuilder()
            .AppendLine()
            .AppendLine("## Granite authorized continuation")
            .AppendLine()
            .AppendLine("- The earlier zero-request prompt-construction failure and `NOT EVALUATED` status remain historical evidence.")
            .AppendLine("- Continuation reason: `Resource guard contract corrected offline; previous attempt sent zero Golden model requests`.")
            .AppendLine($"- Continuation status: `{status}`; model decision: `{modelDecision ?? "NOT EVALUATED"}`.")
            .AppendLine($"- Model requests: `{requests}`; completed Golden cases: `{completedCases}/18`.")
            .AppendLine($"- Phi D baseline remains `{phiBaseline.ModelId}` ({phiBaseline.DirectPasses} direct / {phiBaseline.RepairPasses} repair / {phiBaseline.Fallbacks} fallbacks).")
            .AppendLine($"- Continuation report: `{continuationReportPath}`.")
            .ToString();
        if (continuationReport.TryGetProperty("failure", out failure) &&
            failure.ValueKind == JsonValueKind.String)
            checkpointSection += $"- Technical failure: `{failure.GetString()}`." + Environment.NewLine;
        File.AppendAllText(masterCheckpointPath, checkpointSection, new UTF8Encoding(false));
    }

    private static void AppendGraniteValidSmokeCheckpoint(string masterCheckpointPath,
        string markerPath, string smokeReportPath, string qualificationReportPath)
    {
        if (!File.Exists(masterCheckpointPath) || !File.Exists(markerPath))
            throw new FileNotFoundException("Granite corrected-continuation checkpoint evidence is missing.");
        var masterText = File.ReadAllText(masterCheckpointPath, Encoding.UTF8);
        const string heading = "## Granite corrected valid minimal-smoke continuation";
        if (masterText.Contains(heading, StringComparison.Ordinal))
            throw new InvalidOperationException("The Granite corrected-continuation checkpoint section already exists.");
        using var marker = JsonDocument.Parse(File.ReadAllBytes(markerPath));
        var root = marker.RootElement;
        var status = root.GetProperty("status").GetString() ?? "UNKNOWN";
        var smokeRequests = root.GetProperty("validSmokeRequests").GetInt32();
        var goldenRequests = root.GetProperty("goldenRequests").GetInt32();
        var completedCases = root.GetProperty("completedCases").GetInt32();
        var smokePassed = root.TryGetProperty("smokePassed", out var passed) &&
            passed.ValueKind == JsonValueKind.True;
        var modelDecision = root.TryGetProperty("modelDecision", out var decisionValue) &&
            decisionValue.ValueKind == JsonValueKind.String
                ? decisionValue.GetString() : null;
        var section = new StringBuilder()
            .AppendLine()
            .AppendLine(heading)
            .AppendLine()
            .AppendLine("- Historical attempt 1: the original pre-start request-construction failure sent zero model requests and remains `NOT EVALUATED`.")
            .AppendLine("- Historical attempt 2: one structured smoke was invalidated offline due to context JSON plus `assistant-report` schema; zero Golden requests and zero of 18 cases.")
            .AppendLine($"- Corrected direct minimal-smoke continuation: `{status}`; valid smoke requests `{smokeRequests}`; passed `{smokePassed}`.")
            .AppendLine($"- Golden requests `{goldenRequests}`; completed cases `{completedCases}/18`; model decision `{modelDecision ?? "NOT EVALUATED"}`.")
            .AppendLine("- No download, candidate-lock change, model-store change, or repeated non-generative preflight.")
            .AppendLine($"- Continuation marker: `{markerPath}`.")
            .AppendLine($"- Valid-smoke report: `{smokeReportPath}`.")
            .AppendLine($"- Full qualification report: `{qualificationReportPath}`.")
            .ToString();
        File.AppendAllText(masterCheckpointPath, section, new UTF8Encoding(false));
    }

    private static void AppendGraniteOfflinePathCheckpoint(string masterCheckpointPath,
        string markerPath, string smokeReportPath, string qualificationReportPath)
    {
        if (!File.Exists(masterCheckpointPath) || !File.Exists(markerPath))
            throw new FileNotFoundException(
                "Granite offline-path continuation checkpoint evidence is missing.");
        const string heading = "## Granite offline-qualified minimal-smoke continuation";
        var masterText = File.ReadAllText(masterCheckpointPath, Encoding.UTF8);
        if (masterText.Contains(heading, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The Granite offline-path checkpoint section already exists.");
        using var marker = JsonDocument.Parse(File.ReadAllBytes(markerPath));
        var root = marker.RootElement;
        var status = root.GetProperty("status").GetString() ?? "UNKNOWN";
        var smokeRequests = root.GetProperty("validSmokeRequests").GetInt32();
        var unconfirmedAttempts = root.GetProperty("unconfirmedSmokeTransportAttempts").GetInt32();
        var goldenRequests = root.GetProperty("goldenRequests").GetInt32();
        var completedCases = root.GetProperty("completedCases").GetInt32();
        var modelDecision = root.TryGetProperty("modelDecision", out var decision) &&
            decision.ValueKind == JsonValueKind.String ? decision.GetString() : null;
        var section = new StringBuilder()
            .AppendLine()
            .AppendLine(heading)
            .AppendLine()
            .AppendLine("- Historical harness failure 1: the original prompt-construction failure sent zero requests; Granite remained `NOT EVALUATED`.")
            .AppendLine("- Historical harness failure 2: the structured smoke sent one HTTP 200 request with `finishReason=length`; it was invalidated because it included context JSON and `assistant-report` schema.")
            .AppendLine("- Historical harness failure 3: `granite-minimal-smoke` was rejected before server startup and sent zero requests.")
            .AppendLine("- The generic `local-transport-smoke` task is LocalOnly-only, carries no response schema, and is verified through the full synthetic resource-guard-to-provider path.")
            .AppendLine($"- Continuation status: `{status}`; confirmed valid smoke requests `{smokeRequests}`; unconfirmed transport attempts `{unconfirmedAttempts}`.")
            .AppendLine($"- Golden requests `{goldenRequests}`; completed cases `{completedCases}/18`; model decision `{modelDecision ?? "NOT EVALUATED"}`.")
            .AppendLine($"- Continuation marker: `{markerPath}`.")
            .AppendLine($"- Continuation report: `{smokeReportPath}`.")
            .AppendLine($"- Full qualification report: `{qualificationReportPath}`.")
            .ToString();
        File.AppendAllText(masterCheckpointPath, section, new UTF8Encoding(false));
    }

    private static void AppendGraniteFinalGoldenCheckpoint(string masterCheckpointPath,
        string markerPath, string qualificationReportPath, GranitePriorGoldenEvidence prior,
        string status, int goldenRequests, int completedCases)
    {
        if (!File.Exists(masterCheckpointPath) || !File.Exists(markerPath))
            throw new FileNotFoundException("Final Granite Golden checkpoint evidence is missing.");
        var existing = File.ReadAllText(masterCheckpointPath, Encoding.UTF8);
        if (existing.Contains(markerPath, StringComparison.Ordinal))
            throw new InvalidOperationException("The final Granite Golden run is already checkpointed.");
        using var marker = JsonDocument.Parse(File.ReadAllBytes(markerPath));
        using var report = JsonDocument.Parse(File.ReadAllBytes(qualificationReportPath));
        var gateResults = marker.RootElement.GetProperty("offlineGateResults");
        var decisions = report.RootElement.GetProperty("resourceContract")
            .GetProperty("decisions").EnumerateArray().ToArray();
        var goldenDecisions = decisions.Where(item =>
            item.GetProperty("phase").GetString() == "GoldenRequest").ToArray();
        var refreshedSnapshots = goldenDecisions.Count(item =>
            item.GetProperty("decision").GetProperty("snapshotRefreshed").GetBoolean());
        var expiredSnapshots = goldenDecisions.Count(item =>
            item.GetProperty("decision").GetProperty("snapshotFreshness").GetInt32() ==
                (int)FabricSnapshotFreshness.Expired);
        var maximumSnapshotAge = goldenDecisions.Max(item =>
            TimeSpan.Parse(item.GetProperty("snapshotAge").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture));
        var missingAuditFields = goldenDecisions.Count(item =>
            !item.TryGetProperty("caseId", out _) ||
            !item.TryGetProperty("stage", out _) ||
            !item.TryGetProperty("snapshotCapturedAt", out _) ||
            !item.TryGetProperty("resourceCheckAt", out _) ||
            !item.TryGetProperty("snapshotAge", out _) ||
            !item.TryGetProperty("snapshotRefreshed", out _) ||
            !item.TryGetProperty("freeRamBytes", out _) ||
            !item.TryGetProperty("freeVramBytes", out _) ||
            !item.TryGetProperty("requiredRamBytes", out _) ||
            !item.TryGetProperty("requiredVramBytes", out _) ||
            !item.TryGetProperty("modelResidentBytes", out _) ||
            !item.TryGetProperty("kvCacheBytes", out _) ||
            !item.TryGetProperty("safetyReserveBytes", out _) ||
            !item.TryGetProperty("decisionValue", out _) ||
            !item.TryGetProperty("reason", out _));
        if (goldenDecisions.Length != goldenRequests || missingAuditFields != 0)
            throw new InvalidDataException(
                "The final Golden resource audit is incomplete or does not match confirmed requests.");
        var modelDecision = marker.RootElement.GetProperty("modelDecision").ValueKind ==
            JsonValueKind.String
            ? marker.RootElement.GetProperty("modelDecision").GetString()
            : null;
        var section = new StringBuilder()
            .AppendLine()
            .AppendLine("## Granite final Golden run")
            .AppendLine()
            .AppendLine($"- Prior valid smoke remains passed: `{prior.SmokeResponse}` / HTTP `{prior.SmokeHttpStatus}` / `{prior.SmokeFinishReason}`; it was not repeated.")
            .AppendLine($"- Preserved aborted Golden run: `{prior.ReportPath}`; `{prior.CompletedCases}/18` cases; `{prior.GoldenRequests}` confirmed requests; technical cause: `{prior.Failure}`.")
            .AppendLine($"- The shared hardware snapshot is refreshed at case boundaries and by the stale-aware guard when expired/unavailable. In this run the guard needed `{refreshedSnapshots}` refreshes; expired decisions `{expiredSnapshots}`; maximum snapshot age `{maximumSnapshotAge.TotalSeconds:F3}s`; all {goldenDecisions.Length} decisions include the required case/stage/resource audit. Stale rejection, reserves, and resident-model accounting remain enabled.")
            .AppendLine($"- Prior stale snapshot: captured `{prior.StaleSnapshotCapturedAt:O}`, expired at `{prior.StaleSnapshotExpiredAt:O}` after the unchanged 60-second lifetime; cleanup began `{prior.CleanupStartedAt:O}`. The earlier report did not record the exact failed `Check` timestamp; the new report does.")
            .AppendLine($"- Offline gates: hardware lifecycle `{gateResults.GetProperty("hardwareLifecycleAssertions").GetInt32()}` assertions; provider `{gateResults.GetProperty("providerAssertions").GetInt32()}`; lifecycle `{gateResults.GetProperty("lifecycleAssertions").GetInt32()}`; Golden harness `{gateResults.GetProperty("goldenHarnessCases").GetInt32()}/18`; runtime artifacts and Granite offline contracts passed.")
            .AppendLine($"- Final Golden status: `{status}`; confirmed requests `{goldenRequests}`; completed cases `{completedCases}/18`; model decision `{modelDecision ?? "NOT EVALUATED"}`.")
            .AppendLine("- This run used a new server and RunRoot, began at Case 1, and sent no smoke or warm-up request. No retry or resume is permitted.")
            .AppendLine($"- Continuation marker: `{markerPath}`.")
            .AppendLine($"- Full report: `{qualificationReportPath}`.")
            .ToString();
        File.AppendAllText(masterCheckpointPath, section, new UTF8Encoding(false));
    }

    private static async Task<string> DownloadGraniteAssetAsync(GraniteCandidate candidate,
        string destination, Action<long> reportBytes, CancellationToken token)
    {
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
        for (var redirect = 0; redirect <= 5; redirect++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 ||
                uri.UserInfo.Length != 0 || uri.IsLoopback ||
                !(uri.Host.Equals("huggingface.co", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host.EndsWith(".huggingface.co", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host.Equals("hf.co", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host.EndsWith(".hf.co", StringComparison.OrdinalIgnoreCase)) ||
                (await Dns.GetHostAddressesAsync(uri.DnsSafeHost, deadline.Token).ConfigureAwait(false))
                .Any(address => !IsGranitePublicAddress(address)))
                throw new InvalidDataException("Granite download redirect is not an allowed public Hugging Face HTTPS host.");

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await client.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (redirect == 5 || response.Headers.Location is not { } location)
                    throw new InvalidDataException("Granite download redirect is missing or excessive.");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } contentLength &&
                contentLength != candidate.FileSize)
                throw new InvalidDataException("GRANITE DOWNLOAD IDENTITY MISMATCH: HTTP content length differs.");

            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough);
            var buffer = new byte[1024 * 1024];
            long received = 0;
            long lastProgress = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
            {
                received = checked(received + count);
                if (received > candidate.FileSize)
                    throw new InvalidDataException("GRANITE DOWNLOAD IDENTITY MISMATCH: asset exceeded pinned size.");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), deadline.Token).ConfigureAwait(false);
                reportBytes(received);
                if (received - lastProgress >= (512L << 20))
                {
                    lastProgress = received;
                    Console.WriteLine($"Granite download progress: {received}/{candidate.FileSize} bytes.");
                }
            }
            await output.FlushAsync(deadline.Token).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
            if (received != candidate.FileSize)
                throw new InvalidDataException("GRANITE DOWNLOAD IDENTITY MISMATCH: received byte count differs.");
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        throw new InvalidOperationException("Granite download redirect loop ended without an asset response.");
    }

    private static bool IsGranitePublicAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal ||
            address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            return false;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return bytes[0] != 0 && bytes[0] != 10 && bytes[0] != 127 &&
                !(bytes[0] == 169 && bytes[1] == 254) &&
                !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
                !(bytes[0] == 192 && bytes[1] == 168) &&
                !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
        return bytes[0] is not (0xfc or 0xfd) && bytes[0] != 0xff;
    }

    private static void EnsureGraniteNoReparsePoints(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath) &&
            (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Granite store contains a reparse-point model file.");
        var directory = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath)!;
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Granite store path contains a reparse point.");
    }

    private static bool IsGraniteFinalizationCommitted(string path, GraniteCandidate candidate,
        string originalDownloadMarker)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var marker = document.RootElement;
        return marker.GetProperty("state").GetString() == "COMMITTED_FROM_EXISTING_DOWNLOAD" &&
            marker.GetProperty("candidateLockSha256").GetString() == candidate.LockSha256 &&
            marker.GetProperty("modelSha256").GetString() == candidate.PublishedSha256 &&
            marker.GetProperty("networkUsed").GetBoolean() == false &&
            PathEquals(marker.GetProperty("originalDownloadMarker").GetString()!,
                originalDownloadMarker);
    }

    private static void ValidateGraniteStoreIdentity(string storeRoot, GraniteCandidate candidate)
    {
        var lockCopy = Path.Combine(storeRoot, "candidate-lock.json");
        var identityPath = Path.Combine(storeRoot, "store-identity.json");
        var ownershipPath = Path.Combine(storeRoot, AetherLocalAiStoreContract.OwnershipFileName);
        if (!File.Exists(lockCopy) || LlamaAcceptanceRuntime.HashFile(lockCopy) != candidate.LockSha256 ||
            !File.Exists(identityPath) || !File.Exists(ownershipPath))
            throw new InvalidDataException("Granite acceptance-store identity files are missing or differ from the candidate lock.");
        using var identityDocument = JsonDocument.Parse(File.ReadAllBytes(identityPath));
        var identity = identityDocument.RootElement;
        if (identity.GetProperty("candidateId").GetString() != candidate.CandidateId ||
            identity.GetProperty("sourceRepository").GetString() != candidate.SourceRepository ||
            identity.GetProperty("sourceRevision").GetString() != candidate.SourceRevision ||
            identity.GetProperty("assetCommit").GetString() != candidate.AssetCommit ||
            identity.GetProperty("baseModelRevision").GetString() != candidate.BaseModelRevision ||
            identity.GetProperty("fileName").GetString() != candidate.FileName ||
            identity.GetProperty("fileSizeBytes").GetInt64() != candidate.FileSize ||
            identity.GetProperty("publishedSha256").GetString() != candidate.PublishedSha256 ||
            identity.GetProperty("localSha256").GetString() != candidate.PublishedSha256 ||
            identity.GetProperty("ownership").GetString() != "AetherAcceptance")
            throw new InvalidDataException("Granite acceptance-store identity does not match the pinned candidate.");

        using var ownershipDocument = JsonDocument.Parse(File.ReadAllBytes(ownershipPath));
        var ownership = ownershipDocument.RootElement;
        var models = ownership.GetProperty("models");
        if (ownership.GetProperty("candidateId").GetString() != candidate.CandidateId ||
            ownership.GetProperty("candidateLockSha256").GetString() != candidate.LockSha256 ||
            models.GetArrayLength() != 1 ||
            models[0].GetProperty("modelId").GetString() != GraniteModelId ||
            models[0].GetProperty("digest").GetString() != candidate.PublishedSha256)
            throw new InvalidDataException("Granite acceptance-store ownership manifest differs from the pinned candidate.");
    }

    private static void CreateGraniteMarker(string path, object marker)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new InvalidOperationException("The Granite one-shot marker already exists; no retry is allowed.");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            4096, FileOptions.WriteThrough);
        JsonSerializer.Serialize(stream, marker,
            new JsonSerializerOptions(FabricJson.Options) { WriteIndented = true });
        stream.Flush(flushToDisk: true);
    }

    private static void UpdateGraniteMarker(string path, object marker) =>
        WriteJsonAtomically(path, marker);
}
