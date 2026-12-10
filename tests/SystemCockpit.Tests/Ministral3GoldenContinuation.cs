using System.Collections.Immutable;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;
using SystemCockpit.Services;

internal static partial class PhiModelDecisionBenchmark
{
    private const int MinistralGoldenContextTokens = 8192;
    private const string MinistralContinuationReason =
        "Resource guard contract corrected offline; previous attempt sent zero Golden model requests";

    private sealed record MinistralPriorAttempt(
        string ReportPath,
        string RunRoot,
        string GoldenMarkerPath,
        string RuntimeLogPath,
        string RuntimeLogSha256,
        MinistralGpuAllocation Allocation,
        ProviderSmokeResources? FailureResources,
        DateTimeOffset StartedAt);

    public static async Task<int> RunMinistralGoldenContinuationAsync(string lockPath,
        string previousReportPath, string phiBaselinePath)
    {
        if (!Path.IsPathFullyQualified(lockPath) || !Path.IsPathFullyQualified(previousReportPath) ||
            !Path.IsPathFullyQualified(phiBaselinePath))
            throw new ArgumentException("Candidate lock, prior report, and Phi baseline paths must be absolute.");

        var acceptanceRoot = LlamaAcceptanceRuntime.AcceptanceRoot;
        var artifactRoot = Path.GetFullPath("artifacts");
        var candidate = ReadMinistralCandidateLock(lockPath);
        var previous = ValidateMinistralPriorAttempt(candidate, previousReportPath, acceptanceRoot);
        var phiBaseline = ReadPhiBaselineForQwen(phiBaselinePath);
        var runtimeLock = Path.GetFullPath(Path.Combine(artifactRoot,
            "llama-cpp-b12631-cuda13.5-candidate-lock.json"));
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
        _ = await RunMinistralOfflineContractTestsAsync(candidate.LockPath).ConfigureAwait(false);
        LlamaAcceptanceRuntime.CheckAvailability();

        var modelPath = Path.Combine(acceptanceRoot, MinistralStoreName, "models", candidate.FileName);
        var modelHash = LlamaAcceptanceRuntime.HashFile(modelPath);
        if (modelHash != candidate.PublishedSha256 ||
            new FileInfo(modelPath).Length != candidate.FileSize ||
            LlamaAcceptanceRuntime.HashFile(candidate.LockPath) != candidate.LockSha256)
            throw new InvalidDataException("The existing Ministral store or candidate lock no longer matches its pinned identity.");
        EnsureMinistralNoReparsePoints(modelPath);
        var ggufMetadata = ReadAndValidateMinistralGguf(modelPath);
        var kvCacheBytes = EstimateMinistralKvCacheBytes(ggufMetadata, MinistralGoldenContextTokens);
        if (previous.Allocation.KvCacheBytes != kvCacheBytes)
            throw new InvalidDataException("The previous server's allocated KV cache does not match the pinned GGUF and 8192-token contract.");

        var continuationMarkerPath = Path.Combine(acceptanceRoot, MinistralGoldenContinuationMarkerName);
        if (File.Exists(continuationMarkerPath) || Directory.Exists(continuationMarkerPath))
            throw new InvalidOperationException("The single Ministral Golden continuation marker already exists; no retry is allowed.");
        var started = DateTimeOffset.UtcNow;
        var runId = $"llama-b12631-ministral3-golden-continuation-{started:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        var runRoot = Path.Combine(acceptanceRoot, runId);
        if (Directory.Exists(runRoot) || File.Exists(runRoot))
            throw new IOException("The generated Ministral continuation RunRoot already exists.");
        Directory.CreateDirectory(runRoot);
        var reportPath = Path.Combine(runRoot, "qualification-report.json");
        var artifactJsonPath = Path.Combine(artifactRoot, runId + ".json");
        var artifactMarkdownPath = Path.Combine(artifactRoot,
            "aether-ministral3-8b-resource-guard-and-golden-qualification-" +
            started.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".md");
        WriteMinistralAttemptMarker(continuationMarkerPath, new
        {
            schema = 1,
            status = "STARTED",
            candidate.CandidateId,
            candidateLockSha256 = candidate.LockSha256,
            modelSha256 = modelHash,
            previousAttemptReport = previous.ReportPath,
            previousGoldenMarker = previous.GoldenMarkerPath,
            continuationReason = MinistralContinuationReason,
            runRoot,
            goldenCases = 18,
            warmupRequests = 0,
            downloadRepeated = false,
            smokeRepeated = false,
            startedAtUtc = started
        });

        var currentPhase = "PreStartResourceGuard";
        string? currentCase = null;
        string? currentStage = null;
        string? failure = null;
        string? finalStatus = null;
        string? modelDecision = null;
        DateTimeOffset? completedAt = null;
        VariantReport? summary = null;
        object? serverAtFailure = null;
        object? resourcesAtFailure = null;
        ProviderSmokeResources? resourcesBeforeLoad = null;
        ProviderSmokeResources? resourcesAfterLoad = null;
        MinistralGpuAllocation? loadedAllocation = null;
        FabricResourceDecision? preStartDecision = null;
        var resourceDecisions = new List<object>();
        var resourceSamples = new List<ProviderSmokeResources>();
        var phases = new List<LlamaPhaseRecord>();
        var requests = new List<LlamaRequestRecord>();
        var cases = new List<LlamaCaseRecord>();
        var providerFailures = 0;
        var model = CreateMinistralModel(candidate, modelPath);
        var target = TargetInventory.Create("Synthetischer Ministral Golden Case",
            "ministral-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var goldenCases = CreateGoldenCases(target.Id, "qwen35-2b-small-tier", started);
        ValidateGoldenCases(goldenCases, target.Id);
        if (goldenCases.Length != 18)
            throw new InvalidDataException("Expected exactly the existing 18 Reduced-Context Golden Cases.");

        void WriteContinuationMarker(string state) => WriteJsonAtomically(continuationMarkerPath, new
        {
            schema = 1,
            status = state,
            candidate.CandidateId,
            candidateLockSha256 = candidate.LockSha256,
            modelSha256 = modelHash,
            previousAttemptReport = previous.ReportPath,
            previousGoldenMarker = previous.GoldenMarkerPath,
            continuationReason = MinistralContinuationReason,
            runRoot,
            goldenCases = 18,
            warmupRequests = 0,
            downloadRepeated = false,
            smokeRepeated = false,
            goldenModelRequests = requests.Count,
            startedAtUtc = started,
            updatedAtUtc = DateTimeOffset.UtcNow,
            completedAtUtc = completedAt
        });

        void Save()
        {
            WriteJsonAtomically(reportPath, new
            {
                schema = 1,
                runId,
                runRoot,
                startedAt = started,
                updatedAt = DateTimeOffset.UtcNow,
                completedAt,
                status = finalStatus ?? "Running",
                currentPhase,
                currentCase,
                currentStage,
                failure,
                continuationReason = MinistralContinuationReason,
                previousAttempt = new
                {
                    previous.ReportPath,
                    previous.RunRoot,
                    previous.GoldenMarkerPath,
                    previous.RuntimeLogPath,
                    previous.RuntimeLogSha256,
                    priorGoldenRequests = 0,
                    priorCompletedCases = 0
                },
                candidate,
                candidateLockSha256 = candidate.LockSha256,
                download = new
                {
                    marker = Path.Combine(acceptanceRoot, MinistralDownloadMarkerName),
                    state = "REUSED_EXISTING_VERIFIED_STORE",
                    repeated = false,
                    modelPath,
                    fileSizeBytes = candidate.FileSize,
                    publishedSha256 = candidate.PublishedSha256,
                    localSha256 = modelHash
                },
                smoke = new
                {
                    marker = Path.Combine(acceptanceRoot, MinistralSmokeMarkerName),
                    state = "PRIOR_SMOKE_PASSED_NOT_REPEATED",
                    repeated = false
                },
                model = new { id = MinistralModelId, modelPath, localSha256 = modelHash, ggufMetadata },
                runtime = new
                {
                    build = MinistralRuntimeBuild,
                    commit = MinistralRuntimeCommit,
                    executable = LlamaAcceptanceRuntime.Executable,
                    endpoint = LlamaAcceptanceRuntime.Endpoint,
                    runtimeLock,
                    decision = "LLAMA.CPP RUNTIME QUALIFIED FOR AETHER LOCAL AI"
                },
                benchmark = new
                {
                    goldenCases = 18,
                    completedCases = cases.Count,
                    warmupRequests = 0,
                    contextTokens = MinistralGoldenContextTokens,
                    maximumOutputTokens = 1536,
                    parallelSlots = 1,
                    textOnly = true,
                    projectorRequired = false,
                    reducedContext = true,
                    qwenThinkingFieldsSent = false,
                    repairLimit = 1
                },
                resourceContract = new
                {
                    previousAttempt = new
                    {
                        freeRamBytes = previous.FailureResources?.FreeRamBytes,
                        freeVramBytes = previous.FailureResources?.FreeVramBytes,
                        modelRequiredRamBytes = model.RequiredRamBytes,
                        modelRequiredVramBytes = model.RequiredVramBytes,
                        ramSafetyReserveBytes = AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                        vramSafetyReserveBytes = AetherResourceGovernor.DefaultVramSafetyReserveBytes,
                        requiredTotalRamBytes = model.RequiredRamBytes +
                            AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                        requiredTotalVramBytes = model.RequiredVramBytes +
                            AetherResourceGovernor.DefaultVramSafetyReserveBytes,
                        ramDecision = previous.FailureResources?.FreeRamBytes is { } freeRam
                            ? freeRam >= model.RequiredRamBytes +
                                AetherResourceGovernor.DefaultRamSafetyReserveBytes ? "Allowed" : "Blocked"
                            : "Unknown",
                        vramDecision = previous.FailureResources?.FreeVramBytes is { } freeVram
                            ? freeVram >= model.RequiredVramBytes +
                                AetherResourceGovernor.DefaultVramSafetyReserveBytes ? "Allowed" : "Blocked"
                            : "Unknown",
                        vramShortfallBytes = previous.FailureResources?.FreeVramBytes is { } freeGpu
                            ? Math.Max(0, model.RequiredVramBytes +
                                AetherResourceGovernor.DefaultVramSafetyReserveBytes - freeGpu)
                            : (long?)null,
                        measuredAfterModelLoad = true,
                        preStartFreeVramBytes = (long?)null,
                        preStartMeasurement = "Not persisted in the previous run; no value inferred."
                    },
                    previousStartupAllocation = new
                    {
                        previous.RuntimeLogPath,
                        previous.RuntimeLogSha256,
                        modelWeightsBytes = previous.Allocation.ModelWeightsBytes,
                        estimatedKvCacheBytes = previous.Allocation.KvCacheBytes,
                        runtimeComputeBufferBytes = previous.Allocation.ComputeBufferBytes,
                        modelResidentBytes = previous.Allocation.TotalResidentBytes
                    },
                    preStartHardware = resourcesBeforeLoad,
                    preStartDecision,
                    postLoadHardware = resourcesAfterLoad,
                    loadedGpuAllocation = loadedAllocation,
                    resourceDecisions,
                    samples = resourceSamples
                },
                phiBaseline = new
                {
                    modelId = phiBaseline.ModelId,
                    directQualityPasses = phiBaseline.DirectPasses,
                    repairQualityPasses = phiBaseline.RepairPasses,
                    fallbacks = phiBaseline.Fallbacks
                },
                qwen35_4bBaseline = new
                {
                    cases = 18, directQualityPasses = 0, repairQualityPasses = 0,
                    fallbacks = 17, acceptedFinalProductAnswers = 12
                },
                qwen35_2bBaseline = new
                {
                    cases = 18, directQualityPasses = 0, repairQualityPasses = 0,
                    fallbacks = 17
                },
                summary,
                modelDecision,
                answerScore = new
                {
                    definition = "Existing required/forbidden-signal validator; no independent scalar score or pass threshold is defined.",
                    casesWithoutSignalFailures = cases.Count(item => item.Result.QualityFailures.Length == 0),
                    signalFailureCount = cases.Sum(item => item.Result.QualityFailures.Length)
                },
                modelDecisionCriteria = "Use the existing small-tier rubric: qualified only at 18/18 model-quality passes with no fallback; borderline when at least one model-quality pass exists; otherwise not qualified.",
                intentBreakdown = cases.GroupBy(item => item.Result.Intent).Select(group => new
                {
                    intent = group.Key,
                    cases = group.Count(),
                    directQualityPasses = group.Count(item =>
                        item.Result.AnswerSource == "Model" && item.Result.ModelQualityAccepted),
                    repairQualityPasses = group.Count(item =>
                        item.Result.AnswerSource == "Repaired Model" && item.Result.ModelQualityAccepted),
                    fallbacks = group.Count(item => item.Result.Fallback)
                }).ToArray(),
                qualityDiagnostics = new
                {
                    mandatoryFactInstancesInReducedContext = cases.Sum(item => item.Result.MandatoryFacts.Length),
                    modelQualityPassCases = cases.Count(item => item.Result.ModelQualityAccepted),
                    rejectedInitialAnswers = cases.Count(item => item.Result.InitialValidation == "Rejected"),
                    casesWithRejectedClaims = cases.Count(item => item.Result.RejectedClaim is not null),
                    casesWithRepairRejectedClaims = cases.Count(item =>
                        item.Result.RepairRequired && item.Result.RepairResult == "Rejected"),
                    requiredSignalMisses = cases.Sum(item => item.Result.QualityFailures.Count(reason =>
                        reason.StartsWith("Missing:", StringComparison.Ordinal))),
                    forbiddenSignalHits = cases.Sum(item => item.Result.QualityFailures.Count(reason =>
                        reason.StartsWith("Forbidden:", StringComparison.Ordinal))),
                    contradictions = "Not separately instrumented by the existing Golden harness; no zero is inferred.",
                    missingLimitations = "Not separately instrumented by the existing Golden harness; no zero is inferred."
                },
                performance = new
                {
                    averageInitialTtftSeconds = AverageNullable(cases.Select(item => item.Result.FirstTokenSeconds)),
                    averageInitialGenerationSeconds = AverageNullable(cases.Select(item => item.Result.GenerationSeconds)),
                    inputTokens = summary?.TotalInputTokens,
                    outputTokens = summary?.TotalOutputTokens,
                    freeRamBytesMinimum = MinNullable(resourceSamples.Select(item => item.FreeRamBytes)),
                    freeVramBytesMinimum = MinNullable(resourceSamples.Select(item => item.FreeVramBytes)),
                    maximumCpuPercent = MaxNullable(resourceSamples.Select(item => item.CpuPercent)),
                    maximumGpuPercent = MaxNullable(resourceSamples.Select(item => item.GpuPercent)),
                    samples = resourceSamples
                },
                phases,
                requests,
                cases,
                serverAtFailure,
                resourcesAtFailure
            });
        }

        try
        {
            Save();
            currentPhase = "PreStartResourceGuard";
            var preStartHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
            resourcesBeforeLoad = ToProviderSmokeResources(preStartHardware);
            var request = CreateMinistralResourceCheckRequest(model, target.Id,
                MinistralGoldenContextTokens);
            var preStartEstimate = new FabricResourceEstimate(false, 0,
                model.RequiredRamBytes,
                checked(previous.Allocation.ModelWeightsBytes + kvCacheBytes +
                    previous.Allocation.ComputeBufferBytes),
                request.ContextTokens, kvCacheBytes, true, false,
                AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                AetherResourceGovernor.DefaultVramSafetyReserveBytes);
            var preStartGovernor = new AetherResourceGovernor(() => preStartHardware);
            try
            {
                preStartDecision = preStartGovernor.Check(model, request, 1,
                    FabricMode.LocalOnly, preStartEstimate);
            }
            catch (FabricResourceException ex)
            {
                if (ex.Decision is { } blocked) resourceDecisions.Add(new
                {
                    phase = currentPhase, caseId = (string?)null, stage = (string?)null, decision = blocked
                });
                Save();
                throw;
            }
            resourceDecisions.Add(new
            {
                phase = currentPhase, caseId = (string?)null, stage = (string?)null,
                decision = preStartDecision
            });
            Save();

            var phaseRoot = Path.Combine(runRoot, "golden");
            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(5)
            }) { Timeout = Timeout.InfiniteTimeSpan };
            var provider = new LlamaAcceptanceProvider(client, LlamaAcceptanceRuntime.Endpoint);
            await RunMinistralContinuationGoldenPhaseAsync(candidate, model, modelPath,
                ggufMetadata, kvCacheBytes, previous.Allocation, runRoot, phaseRoot, provider,
                target.Id, goldenCases, preStartHardware, runtimeLock,
                resourceDecisions, resourceSamples, phases, requests, cases,
                () => currentCase, value => currentCase = value,
                () => currentStage, value => currentStage = value,
                () => { currentPhase = "Golden"; Save(); },
                (resources, allocation) =>
                {
                    resourcesAfterLoad = resources;
                    loadedAllocation = allocation;
                    Save();
                },
                () => Save(),
                () => providerFailures++,
                ex =>
                {
                    serverAtFailure = ex.ServerSnapshot;
                    resourcesAtFailure = ex.ResourcesSnapshot;
                }).ConfigureAwait(false);

            if (cases.Count != 18)
                throw new InvalidDataException("The Ministral continuation did not complete all 18 Golden cases.");
            summary = SummarizeVariant("D", "Reduced",
                "temperature=0; top_k=20; top_p=0.95; min_p=0; presence_penalty=1.5; repeat_penalty=1; repeat_last_n=64; seed omitted; ctx=8192; max=1536",
                cases.Select(item => item.Result).ToImmutableArray(), 18, providerFailures);
            modelDecision = summary.ModelQualityPasses == 18 && summary.Fallbacks == 0
                ? "MINISTRAL 3 8B SMALL-TIER QUALIFIED"
                : summary.ModelQualityPasses > 0
                    ? "MINISTRAL 3 8B BORDERLINE"
                    : "MINISTRAL 3 8B NOT QUALIFIED";
            finalStatus = modelDecision;
            currentPhase = "Completed";
            completedAt = DateTimeOffset.UtcNow;
            Save();
            WriteContinuationMarker("COMPLETED");
        }
        catch (Exception ex)
        {
            failure = DescribeFailure(ex);
            finalStatus = ex is FabricResourceException && requests.Count == 0 && cases.Count == 0
                ? "MINISTRAL 3 8B QUALIFICATION INCOMPLETE – RESOURCE GUARD BLOCKED BEFORE FIRST GOLDEN REQUEST"
                : "MINISTRAL 3 8B GOLDEN CONTINUATION TECHNICALLY FAILED";
            completedAt = DateTimeOffset.UtcNow;
            try { Save(); }
            catch (Exception reportError)
            {
                Console.Error.WriteLine("Ministral continuation report persistence failed: " +
                    DescribeFailure(reportError));
            }
            try { WriteContinuationMarker(finalStatus); }
            catch (Exception markerError)
            {
                Console.Error.WriteLine("Ministral continuation marker update failed: " +
                    DescribeFailure(markerError));
            }
        }

        if (File.Exists(reportPath))
        {
            using var report = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            WriteJsonAtomically(artifactJsonPath, report.RootElement);
            File.WriteAllText(artifactMarkdownPath, BuildMinistralResourceGuardMarkdown(
                finalStatus ?? "MINISTRAL 3 8B GOLDEN CONTINUATION TECHNICALLY FAILED",
                runRoot, previous, candidate, modelHash, ggufMetadata, kvCacheBytes,
                model, previous.Allocation, preStartDecision, resourcesBeforeLoad, resourcesAfterLoad,
                loadedAllocation, resourceDecisions, resourceSamples, summary, modelDecision,
                cases, requests, phases, failure, phiBaseline, artifactJsonPath),
                new UTF8Encoding(false));
        }
        Console.WriteLine($"{finalStatus ?? "MINISTRAL 3 8B GOLDEN CONTINUATION TECHNICALLY FAILED"}; cases={cases.Count}/18; requests={requests.Count}; report={reportPath}");
        return modelDecision is not null ? 0 : 1;
    }

    private static async Task RunMinistralContinuationGoldenPhaseAsync(
        MinistralCandidate candidate, FabricModel model, string modelPath,
        MinistralGgufMetadata ggufMetadata, long kvCacheBytes,
        MinistralGpuAllocation referenceAllocation, string runRoot, string phaseRoot,
        LlamaAcceptanceProvider provider, Guid targetId, ImmutableArray<GoldenCase> goldenCases,
        FabricHardware preStartHardware, string runtimeLock,
        List<object> resourceDecisions, List<ProviderSmokeResources> resourceSamples,
        List<LlamaPhaseRecord> phases, List<LlamaRequestRecord> requests,
        List<LlamaCaseRecord> cases, Func<string?> getCurrentCase, Action<string?> setCurrentCase,
        Func<string?> getCurrentStage, Action<string?> setCurrentStage,
        Action setGoldenPhase, Action<ProviderSmokeResources, MinistralGpuAllocation> onModelLoaded,
        Action save, Action providerFailure,
        Action<(Exception Exception, object? ServerSnapshot, object? ResourcesSnapshot)> onFailure)
    {
        var runtime = new LlamaAcceptanceRuntime(phaseRoot, modelPath,
            candidate.PublishedSha256, MinistralRuntimeAlias);
        Exception? original = null;
        object? lastSnapshot = null;
        (Exception Exception, object? ServerSnapshot, object? ResourcesSnapshot)? phaseFailure = null;
        var currentHardware = preStartHardware;
        MinistralGpuAllocation? loadedAllocation = null;
        setGoldenPhase();
        try
        {
            LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
            await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
            if (!HasLlamaGpuOffloadEvidence(runtime.StandardError))
                throw new InvalidDataException("Pinned llama.cpp startup logs do not prove CUDA GPU offload.");
            var allocation = ReadMinistralGpuAllocation(runtime.StandardError);
            loadedAllocation = allocation;
            if (allocation.KvCacheBytes != kvCacheBytes)
                throw new InvalidDataException("The loaded KV cache differs from the 8192-token Ministral resource contract.");
            if (allocation.ModelWeightsBytes != referenceAllocation.ModelWeightsBytes ||
                allocation.ComputeBufferBytes != referenceAllocation.ComputeBufferBytes)
                throw new InvalidDataException("The loaded model or compute allocation differs from the verified prior preflight profile.");
            runtime.FinishStartupLogCapture();

            currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
            var loadedResources = ToProviderSmokeResources(currentHardware);
            resourceSamples.Add(loadedResources);
            onModelLoaded(loadedResources, allocation);
            var residencyRequest = CreateMinistralResourceCheckRequest(model, targetId,
                MinistralGoldenContextTokens);
            var residentEstimate = new FabricResourceEstimate(true,
                allocation.TotalResidentBytes, 0, 0,
                residencyRequest.ContextTokens, kvCacheBytes, true, false,
                AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                AetherResourceGovernor.DefaultVramSafetyReserveBytes);
            var governor = new AetherResourceGovernor(() => currentHardware,
                async (_, token) => currentHardware = await ReadHardwareAsync(token).ConfigureAwait(false));
            var loadedDecision = governor.Check(model, residencyRequest, 1, FabricMode.LocalOnly,
                residentEstimate);
            resourceDecisions.Add(new
            {
                phase = "PostModelLoad",
                caseId = (string?)null,
                stage = (string?)null,
                decision = loadedDecision
            });
            save();

            using var scheduler = new AetherInferenceScheduler(governor, new AetherModelTelemetry(),
                1, providerControlsInferenceDeadline: true,
                resourceEstimator: (_, request) =>
                {
                    if (loadedAllocation is null || request.ContextTokens != MinistralGoldenContextTokens)
                        throw new InvalidDataException("Golden request differs from the loaded 8192-token context contract.");
                    setCurrentStage(IsRepair(request.Prompt) ? "Repair" : "Initial");
                    return new FabricResourceEstimate(true, loadedAllocation.TotalResidentBytes,
                        0, 0, request.ContextTokens,
                        EstimateMinistralKvCacheBytes(ggufMetadata, request.ContextTokens),
                        true, false, AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                        AetherResourceGovernor.DefaultVramSafetyReserveBytes);
                },
                observeResourceDecision: decision =>
                {
                    resourceDecisions.Add(new
                    {
                        phase = "GoldenRequest",
                        caseId = getCurrentCase(),
                        stage = getCurrentStage(),
                        decision
                    });
                    save();
                });
            var assistant = new AetherAssistant(scheduler);
            foreach (var goldenCase in goldenCases)
            {
                setCurrentCase(goldenCase.Id);
                setCurrentStage(null);
                currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                var before = ToProviderSmokeResources(currentHardware);
                resourceSamples.Add(before);
                save();

                async Task<FabricResponse> Inference(FabricModel requestedModel,
                    FabricRequest request, CancellationToken token)
                {
                    setCurrentStage(IsRepair(request.Prompt) ? "Repair" : "Initial");
                    try
                    {
                        return await provider.CompleteMinistralAsync(requestedModel, request,
                            AetherPromptRegistry.InstructionFor(request.Task, request.Prompt),
                            AetherPromptRegistry.OllamaFormatFor(request.Task, request.Prompt),
                            token).ConfigureAwait(false);
                    }
                    catch
                    {
                        providerFailure();
                        throw;
                    }
                    finally
                    {
                        requests.Add(new(requests.Count + 1, goldenCase.Id,
                            getCurrentStage() ?? "Initial", provider.LastObservation));
                        save();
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
                var afterHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                currentHardware = afterHardware;
                var after = ToProviderSmokeResources(afterHardware);
                resourceSamples.Add(after);
                cases.Add(new(goldenCase.Id, result, before, after, runtime.Snapshot()));
                setCurrentCase(null);
                setCurrentStage(null);
                save();
            }
            lastSnapshot = runtime.Snapshot();
            if (!runtime.IsOwnedListenerAlive())
                throw new InvalidOperationException("The owned Ministral llama-server or listener was lost.");
        }
        catch (Exception ex)
        {
            original = ex;
            object? resources = null;
            try
            {
                var hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                resources = ToProviderSmokeResources(hardware);
            }
            catch (Exception diagnosticError) when (diagnosticError is IOException or InvalidOperationException or
                System.ComponentModel.Win32Exception or TimeoutException)
            {
                resources = new { snapshotFailure = diagnosticError.ToString() };
            }
            lastSnapshot = runtime.Snapshot();
            phaseFailure = (ex, lastSnapshot, resources);
            onFailure(phaseFailure.Value);
            throw;
        }
        finally
        {
            string? cleanupError = null;
            try { await runtime.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or TimeoutException)
            {
                cleanupError = ex.ToString();
            }
            phases.Add(new("golden", phaseRoot, runtime.ProcessId, runtime.ProcessStartedAt,
                runtime.ListenerReadyAt, runtime.ModelReadyAt, runtime.CleanupStartedAt,
                runtime.CleanupCompletedAt, runtime.ExitCode, runtime.ListenerRemoved,
                runtime.ModelHashBefore, runtime.ModelHashAfter,
                cleanupError ?? runtime.CleanupFailure, lastSnapshot,
                phaseFailure?.Exception.ToString()));
            save();
            if (original is null && cleanupError is not null)
                throw new InvalidOperationException("Ministral continuation server cleanup failed: " + cleanupError);
        }
    }

    private static FabricRequest CreateMinistralResourceCheckRequest(FabricModel model,
        Guid targetId, int contextTokens)
    {
        var prompt = new AetherContextManager().Build("Prüfe den lokalen Systemstatus.",
            [targetId], []);
        return new FabricRequest(1, Guid.NewGuid(), "assistant-report", "de", prompt,
            AetherPromptRegistry.HashFor("assistant-report", prompt), model.Id, contextTokens,
            64, 60, DataClassification.Normal);
    }

    private static ProviderSmokeResources ToProviderSmokeResources(FabricHardware hardware) =>
        new(hardware.At, hardware.AvailableRamBytes, hardware.TotalRamBytes,
            hardware.CpuPercent, hardware.Gpu, hardware.AvailableVramBytes,
            hardware.TotalVramBytes, hardware.GpuPercent, null);

    private static MinistralPriorAttempt ValidateMinistralPriorAttempt(
        MinistralCandidate candidate, string previousReportPath, string acceptanceRoot)
    {
        if (!Path.IsPathFullyQualified(previousReportPath) || !File.Exists(previousReportPath) ||
            !PathEquals(Path.GetDirectoryName(Path.GetDirectoryName(previousReportPath))!,
                acceptanceRoot))
            throw new InvalidDataException("The prior blocked report is missing or outside LocalAI.Acceptance.");
        var fullReportPath = Path.GetFullPath(previousReportPath);
        using var report = JsonDocument.Parse(File.ReadAllBytes(fullReportPath));
        var root = report.RootElement;
        var runRoot = root.GetProperty("runRoot").GetString() ??
            throw new InvalidDataException("The prior report has no RunRoot.");
        if (!PathEquals(Path.GetFullPath(runRoot), Path.GetDirectoryName(fullReportPath)!) ||
            root.GetProperty("status").GetString() != "MINISTRAL 3 8B QUALIFICATION TECHNICALLY FAILED" ||
            root.GetProperty("currentPhase").GetString() != "golden" ||
            root.GetProperty("currentCase").GetString() != "status-normal" ||
            root.GetProperty("completedCases").GetInt32() != 0 ||
            root.GetProperty("candidateLockSha256").GetString() != candidate.LockSha256 ||
            root.GetProperty("download").GetProperty("localSha256").GetString() != candidate.PublishedSha256 ||
            !root.GetProperty("failure").GetString()!.StartsWith("FabricResourceException:",
                StringComparison.Ordinal))
            throw new InvalidDataException("The prior report is not the pinned zero-Golden-request resource-guard failure.");

        var requests = root.GetProperty("requests");
        if (requests.GetArrayLength() != 1 ||
            requests[0].GetProperty("caseId").GetString() != "smoke" ||
            requests[0].GetProperty("observation").GetProperty("httpStatus").GetInt32() != 200 ||
            requests[0].GetProperty("observation").GetProperty("reasoningCharacters").GetInt32() != 0 ||
            requests[0].GetProperty("observation").GetProperty("finishReason").GetString() != "stop" ||
            requests[0].GetProperty("observation").GetProperty("visibleResponseSha256").GetString() !=
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("AETHER"))).ToLowerInvariant())
            throw new InvalidDataException("The prior one-shot Smoke evidence is incomplete or not successful.");
        if (root.GetProperty("cases").GetArrayLength() != 0)
            throw new InvalidDataException("The prior blocked attempt unexpectedly contains completed Golden cases.");

        var markerPath = Path.Combine(acceptanceRoot, MinistralGoldenMarkerName);
        var downloadMarkerPath = Path.Combine(acceptanceRoot, MinistralDownloadMarkerName);
        var smokeMarkerPath = Path.Combine(acceptanceRoot, MinistralSmokeMarkerName);
        using var goldenMarker = JsonDocument.Parse(File.ReadAllBytes(markerPath));
        using var downloadMarker = JsonDocument.Parse(File.ReadAllBytes(downloadMarkerPath));
        using var smokeMarker = JsonDocument.Parse(File.ReadAllBytes(smokeMarkerPath));
        if (goldenMarker.RootElement.GetProperty("goldenCases").GetInt32() != 18 ||
            goldenMarker.RootElement.GetProperty("warmupRequests").GetInt32() != 0 ||
            goldenMarker.RootElement.GetProperty("modelSha256").GetString() != candidate.PublishedSha256 ||
            downloadMarker.RootElement.GetProperty("state").GetString() != "COMMITTED" ||
            downloadMarker.RootElement.GetProperty("bytes").GetInt64() != candidate.FileSize ||
            downloadMarker.RootElement.GetProperty("sha256").GetString() != candidate.PublishedSha256 ||
            smokeMarker.RootElement.GetProperty("status").GetString() != "COMPLETED" ||
            smokeMarker.RootElement.GetProperty("requestCount").GetInt32() != 1)
            throw new InvalidDataException("The historical download, Smoke, or Golden one-shot markers do not match the prior report.");

        var phases = root.GetProperty("phases").EnumerateArray().ToArray();
        JsonElement FindPhase(string name) => phases.Single(item =>
            item.GetProperty("name").GetString() == name);
        var preflight = FindPhase("preflight");
        var smoke = FindPhase("smoke");
        var golden = FindPhase("golden");
        foreach (var phase in new[] { preflight, smoke, golden })
            if (phase.GetProperty("listenerRemoved").ValueKind != JsonValueKind.True ||
                phase.GetProperty("modelHashBefore").GetString() != candidate.PublishedSha256 ||
                phase.GetProperty("modelHashAfter").GetString() != candidate.PublishedSha256 ||
                phase.GetProperty("cleanupFailure").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                throw new InvalidDataException($"Prior {phase.GetProperty("name").GetString()} cleanup or model-integrity evidence is invalid.");
        if (!golden.GetProperty("failure").GetString()!.Contains("FabricResourceException",
                StringComparison.Ordinal))
            throw new InvalidDataException("The prior Golden phase did not stop at the resource guard.");

        var preflightRoot = preflight.GetProperty("root").GetString()!;
        var runtimeLogPath = Path.Combine(preflightRoot, "runtime-stderr.log");
        var runtimeLog = File.ReadAllText(runtimeLogPath);
        var allocation = ReadMinistralGpuAllocation(runtimeLog);
        if (!HasLlamaGpuOffloadEvidence(runtimeLog))
            throw new InvalidDataException("The prior preflight startup log does not prove GPU offload.");
        var metadata = ReadAndValidateMinistralGguf(
            Path.Combine(acceptanceRoot, MinistralStoreName, "models", candidate.FileName));
        var expectedKv = EstimateMinistralKvCacheBytes(metadata, MinistralGoldenContextTokens);
        if (allocation.KvCacheBytes != expectedKv)
            throw new InvalidDataException("The prior preflight KV allocation does not match the real Reduced Context.");

        var started = root.GetProperty("startedAt").GetDateTimeOffset();
        ProviderSmokeResources? failureResources = null;
        if (root.GetProperty("resourcesAtFailure").ValueKind == JsonValueKind.Object)
        {
            var measured = root.GetProperty("resourcesAtFailure");
            failureResources = new ProviderSmokeResources(
                measured.GetProperty("capturedAt").GetDateTimeOffset(),
                ReadNullableLong(measured, "freeRamBytes"),
                ReadNullableLong(measured, "totalRamBytes"),
                ReadNullableDouble(measured, "cpuPercent"),
                ReadNullableString(measured, "gpu"),
                ReadNullableLong(measured, "freeVramBytes"),
                ReadNullableLong(measured, "totalVramBytes"),
                ReadNullableDouble(measured, "gpuPercent"),
                ReadNullableString(measured, "gpuMeasurementFailure"));
        }
        return new(fullReportPath, runRoot, markerPath, runtimeLogPath,
            LlamaAcceptanceRuntime.HashFile(runtimeLogPath), allocation, failureResources, started);
    }

    private static long? ReadNullableLong(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) ? number : null;

    private static double? ReadNullableDouble(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) ? number : null;

    private static string? ReadNullableString(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string BuildMinistralResourceGuardMarkdown(string status, string runRoot,
        MinistralPriorAttempt previous, MinistralCandidate candidate, string modelHash,
        MinistralGgufMetadata metadata, long kvCacheBytes, FabricModel model,
        MinistralGpuAllocation referenceAllocation,
        FabricResourceDecision? preStartDecision, ProviderSmokeResources? resourcesBeforeLoad,
        ProviderSmokeResources? resourcesAfterLoad, MinistralGpuAllocation? loadedAllocation,
        IReadOnlyCollection<object> resourceDecisions,
        IReadOnlyCollection<ProviderSmokeResources> resourceSamples,
        VariantReport? summary, string? modelDecision, IReadOnlyCollection<LlamaCaseRecord> cases,
        IReadOnlyCollection<LlamaRequestRecord> requests,
        IReadOnlyCollection<LlamaPhaseRecord> phases, string? failure,
        (string ModelId, int DirectPasses, int RepairPasses, int Fallbacks) phiBaseline,
        string artifactJsonPath)
    {
        var originalFreeRam = previous.FailureResources?.FreeRamBytes;
        var originalFreeVram = previous.FailureResources?.FreeVramBytes;
        var originalRequiredRam = model.RequiredRamBytes +
            AetherResourceGovernor.DefaultRamSafetyReserveBytes;
        var originalRequiredVram = model.RequiredVramBytes +
            AetherResourceGovernor.DefaultVramSafetyReserveBytes;
        var builder = new StringBuilder();
        builder.AppendLine("# AETHER MINISTRAL 3 8B RESOURCE-GUARD CORRECTION AND GOLDEN QUALIFICATION REPORT");
        builder.AppendLine();
        builder.AppendLine($"**{status}**");
        if (modelDecision is not null) builder.AppendLine($"**Model decision: {modelDecision}**");
        builder.AppendLine();
        builder.AppendLine($"- New RunRoot: `{runRoot}`");
        builder.AppendLine($"- Previous zero-request attempt: `{previous.ReportPath}`");
        builder.AppendLine($"- Continuation reason: `{MinistralContinuationReason}`");
        builder.AppendLine($"- Candidate: `{candidate.CandidateId}`; model SHA-256: `{modelHash}`");
        builder.AppendLine($"- New Golden model requests: `{requests.Count}`; completed cases: `{cases.Count}/18`; warm-up: `0`.");
        if (failure is not null) builder.AppendLine($"- Failure: `{failure}`");
        builder.AppendLine();

        builder.AppendLine("## Original Guard Rechenweg");
        builder.AppendLine();
        builder.AppendLine("`AetherResourceGovernor.Check` used `RequiredRamBytes > (freeRam - 8 GiB) / slots` and `RequiredVramBytes > (freeVram - 2 GiB) / slots`. The scheduler passed one slot.");
        builder.AppendLine($"- RAM: free `{originalFreeRam?.ToString() ?? "missing"}` bytes; model requirement `{model.RequiredRamBytes}`; safety `{AetherResourceGovernor.DefaultRamSafetyReserveBytes}`; total `{originalRequiredRam}`. Decision: `{(originalFreeRam is { } ram ? ram >= originalRequiredRam ? "Allowed" : "Blocked" : "Unknown")}`.");
        builder.AppendLine($"- VRAM: free `{originalFreeVram?.ToString() ?? "missing"}` bytes, sampled **after** model load; model requirement `{model.RequiredVramBytes}`; safety `{AetherResourceGovernor.DefaultVramSafetyReserveBytes}`; required total `{originalRequiredVram}`; shortfall `{(originalFreeVram is { } vram ? Math.Max(0, originalRequiredVram - vram).ToString() : "unknown")}` bytes. The VRAM check blocked Case 1 before provider inference.");
        builder.AppendLine($"- The old check did not calculate context-dependent KV cache. It only bounded request context against declared maximum `{metadata.ContextLength}`.");
        builder.AppendLine($"- The old check reapplied the full model RAM/VRAM requirement after the server had loaded `{referenceAllocation.ModelWeightsBytes}` GPU weight bytes and `{referenceAllocation.KvCacheBytes}` KV bytes. Both allocations were already resident; the declared `{6L << 30}` VRAM minimum was therefore charged again. The RAM requirement was likewise charged again, but did not cause this rejection.");
        builder.AppendLine($"- The old report contains no pre-server free-VRAM sample; it is recorded as unavailable, not inferred.");
        builder.AppendLine();

        builder.AppendLine("## Root Cause");
        builder.AppendLine();
        builder.AppendLine("The scheduler passed a resident model to the same load-time budget check. `RequiredRamBytes=8 GiB` and `RequiredVramBytes=6 GiB` represented model-load requirements, but the post-load measurement already reflected the GPU allocations. Context tokens affected only contract validation, not a KV estimate. The failure was a resource-accounting false block, not a model, runtime, download, or provider failure.");
        builder.AppendLine();

        builder.AppendLine("## Corrected Resource Contract");
        builder.AppendLine();
        builder.AppendLine($"- Context: `{MinistralGoldenContextTokens}` tokens from the AETHER Reduced-Context request; one slot; text-only; no projector; no parallel/tool reserve.");
        builder.AppendLine($"- GGUF: `{metadata.BlockCount}` layers, `{metadata.KvHeadCount}` KV heads, embedding `{metadata.EmbeddingLength}`, `{metadata.AttentionHeadCount}` attention heads. F16 KV formula: `layers × KV heads × (embedding / heads) × context × K/V × 2 bytes` = `{kvCacheBytes}` bytes ({kvCacheBytes / (1024d * 1024):F2} MiB). The preceding pinned b12631 log allocated the same `{referenceAllocation.KvCacheBytes}` bytes.");
        builder.AppendLine($"- Prior server log allocations: weights `{referenceAllocation.ModelWeightsBytes}` bytes; KV `{referenceAllocation.KvCacheBytes}`; CUDA compute `{referenceAllocation.ComputeBufferBytes}`; total resident GPU allocations `{referenceAllocation.TotalResidentBytes}`.");
        builder.AppendLine($"- Before server start, the guard requires model host RAM `{8L << 30}` plus the existing `{AetherResourceGovernor.DefaultRamSafetyReserveBytes}` RAM reserve, and measured model-weight + actual-context KV + CUDA compute bytes plus the existing `{AetherResourceGovernor.DefaultVramSafetyReserveBytes}` VRAM reserve.");
        builder.AppendLine("- After the server reports the exact pinned weights, KV cache, and compute allocations resident, request checks charge `AdditionalRequiredRamBytes=0` and `AdditionalRequiredVramBytes=0`; they still require fresh free-memory readings and retain the existing 8 GiB RAM / 2 GiB VRAM safety reserves. The KV estimate remains visible but is not charged twice.");
        builder.AppendLine("- Missing or stale measurements block with an explicit diagnostic. Values are not replaced with defaults.");
        if (resourcesBeforeLoad is not null)
            builder.AppendLine($"- Pre-start sample: RAM free `{resourcesBeforeLoad.FreeRamBytes}`; VRAM free `{resourcesBeforeLoad.FreeVramBytes}`; timestamp `{resourcesBeforeLoad.CapturedAt:O}`.");
        if (preStartDecision is not null)
            builder.AppendLine($"- Pre-start decision: `{preStartDecision.ResourceDecision}` — {preStartDecision.ResourceDecisionReason} Required totals RAM `{preStartDecision.RequiredTotalRamBytes}`, VRAM `{preStartDecision.RequiredTotalVramBytes}` bytes.");
        if (resourcesAfterLoad is not null)
            builder.AppendLine($"- Post-load sample: RAM free `{resourcesAfterLoad.FreeRamBytes}`; VRAM free `{resourcesAfterLoad.FreeVramBytes}`; timestamp `{resourcesAfterLoad.CapturedAt:O}`.");
        if (loadedAllocation is not null)
            builder.AppendLine($"- Current server resident GPU allocation: `{loadedAllocation.TotalResidentBytes}` bytes, including weights `{loadedAllocation.ModelWeightsBytes}`, KV `{loadedAllocation.KvCacheBytes}`, and compute `{loadedAllocation.ComputeBufferBytes}`.");
        builder.AppendLine();

        builder.AppendLine("## Offline Regressionen");
        builder.AppendLine();
        builder.AppendLine("- Model not loaded: sufficient RAM/VRAM allows startup; insufficient RAM or VRAM blocks with exact totals.");
        builder.AppendLine("- Model resident: sufficient additional reserve reaches the synthetic provider without recharging weights/KV; insufficient reserve blocks before provider call.");
        builder.AppendLine("- Text-only/no-projector, exact 8192-token KV estimate, maximum model context not substituted, one slot, absent measurements, exact-boundary and one-byte-under cases are asserted.");
        builder.AppendLine("- Runtime allocation log parsing is checked against the computed 1088 MiB KV cache.");
        builder.AppendLine("- Ministral adapter/stream/sampling/timeouts and all 18 synthetic Golden cases are included in the offline contract.");
        builder.AppendLine();

        builder.AppendLine("## Vorheriger 0-Request-Golden-Versuch");
        builder.AppendLine();
        builder.AppendLine($"- Report: `{previous.ReportPath}`; old Golden marker preserved: `{previous.GoldenMarkerPath}`.");
        builder.AppendLine("- It completed preflight and the one allowed Smoke, then failed at Case 1 before any Golden provider request. Its Smoke is not repeated.");
        builder.AppendLine();

        builder.AppendLine("## Neuer Golden-Lauf");
        builder.AppendLine();
        builder.AppendLine($"- Runtime: `llama.cpp {MinistralRuntimeBuild}`, commit `{MinistralRuntimeCommit}`; pinned verified store reused; no download or Smoke retry.");
        builder.AppendLine("- Reduced Context, original 18 cases, original validator/claim contract, at most one repair and deterministic fallback; no prompt, sampling, or token-budget tuning.");
        builder.AppendLine($"- Requests: `{requests.Count}`; cases complete: `{cases.Count}/18`.");
        if (summary is not null)
        {
            builder.AppendLine($"- Direct quality passes `{summary.DirectModelPasses}`; repair quality passes `{summary.RepairPasses}`; fallbacks `{summary.Fallbacks}`; mandatory/model-quality cases `{summary.ModelQualityPasses}/18`; accepted product answers `{summary.ProductAnswerPasses}/18`.");
            builder.AppendLine($"- Existing signal-score: `{cases.Count(item => item.Result.QualityFailures.Length == 0)}/18` cases with no required/forbidden-signal failures; aggregate signal failures `{cases.Sum(item => item.Result.QualityFailures.Length)}`. The harness defines no separate scalar Answer-Score or pass threshold. Tokens `{summary.TotalInputTokens}` input / `{summary.TotalOutputTokens}` output.");
            builder.AppendLine($"- Average initial TTFT `{AverageNullable(cases.Select(item => item.Result.FirstTokenSeconds))?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} s`; average initial generation `{AverageNullable(cases.Select(item => item.Result.GenerationSeconds))?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} s`.");
        }
        if (modelDecision is not null)
            builder.AppendLine($"- Decision: `{modelDecision}`.");
        builder.AppendLine();
        if (cases.Count > 0)
        {
            builder.AppendLine("| Case | Intent | Initial | Repair | Fallback | TTFT s | Generation s | Tokens in/out |");
            builder.AppendLine("|---|---|---|---|---:|---:|---:|---:|");
            foreach (var item in cases)
                builder.AppendLine($"| {item.CaseId} | {item.Result.Intent} | {item.Result.InitialValidation} | {item.Result.RepairResult} | {item.Result.Fallback} | {item.Result.FirstTokenSeconds?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} | {item.Result.GenerationSeconds?.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} | {item.Result.InitialInputTokens}/{item.Result.InitialOutputTokens} |");
            builder.AppendLine();
        }

        builder.AppendLine("## RAM, VRAM und Performance");
        builder.AppendLine();
        builder.AppendLine($"- Samples retained: `{resourceSamples.Count}`; minimum free RAM `{MinNullable(resourceSamples.Select(item => item.FreeRamBytes))?.ToString() ?? "n/a"}` bytes; minimum free VRAM `{MinNullable(resourceSamples.Select(item => item.FreeVramBytes))?.ToString() ?? "n/a"}` bytes.");
        builder.AppendLine($"- Resource decisions retained: `{resourceDecisions.Count}`. Each decision records free RAM/VRAM, resident model bytes, additional RAM/VRAM, context, estimated KV, slot count, safety reserve, required totals, result, and reason.");
        builder.AppendLine();

        builder.AppendLine("## Vergleich");
        builder.AppendLine();
        builder.AppendLine($"- Phi D existing report only: `{phiBaseline.ModelId}`, direct `{phiBaseline.DirectPasses}`, repair `{phiBaseline.RepairPasses}`, fallbacks `{phiBaseline.Fallbacks}`.");
        builder.AppendLine("- Qwen3.5 4B: 0 direct / 0 repair quality passes, 17 fallbacks, 12/18 accepted final product answers. Qwen3.5 2B: 0 / 0 / 17.");
        builder.AppendLine("- Contradictions and missing limitations are not separately instrumented; no zero values are inferred.");
        builder.AppendLine();
        builder.AppendLine("## Cleanup und Artefakte");
        builder.AppendLine();
        foreach (var phase in phases)
            builder.AppendLine($"- `{phase.Name}`: PID `{phase.ProcessId}`, listener removed `{phase.ListenerRemoved}`, exit `{phase.ExitCode}`, model hash before/after `{phase.ModelHashBefore}` / `{phase.ModelHashAfter}`, cleanup failure `{phase.CleanupFailure ?? "none"}`.");
        builder.AppendLine($"- Previous runtime-log SHA-256: `{previous.RuntimeLogSha256}`.");
        builder.AppendLine($"- Full run data: `{artifactJsonPath}`.");
        return builder.ToString();
    }

    private static double? AverageNullable(IEnumerable<double?> values)
    {
        var available = values.Where(value => value is not null)
            .Select(value => value!.Value).ToArray();
        return available.Length == 0 ? null : available.Average();
    }

    private static long? MinNullable(IEnumerable<long?> values)
    {
        var available = values.Where(value => value is not null)
            .Select(value => value!.Value).ToArray();
        return available.Length == 0 ? null : available.Min();
    }

    private static double? MaxNullable(IEnumerable<double?> values)
    {
        var available = values.Where(value => value is not null)
            .Select(value => value!.Value).ToArray();
        return available.Length == 0 ? null : available.Max();
    }
}
