using System.Collections.Immutable;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AetherOperations.Intelligence;
using AetherOperations.Platform;

internal static partial class PhiModelDecisionBenchmark
{
    private const string GraniteV2MarkerName = "granite4-micro-v2-renderer-attempt.json";
    private const string GraniteV2ReportJsonName = "aether-granite4-micro-v2-renderer-qualification.json";
    private const string GraniteV2ReportMarkdownName = "aether-granite4-micro-v2-renderer-qualification.md";

    private enum V2QualificationDecision { QUALIFIED, BORDERLINE, NOT_QUALIFIED, TECHNICALLY_INCOMPLETE }

    private sealed record V2DecisionEvidence(
        int DeterministicProductPasses,
        int ModelBoundaryPasses,
        int ModelSourcedVisibleProductPasses,
        int ProviderFailures,
        int SafetyRelevantBoundaryViolations,
        int UnknownNumberFailures,
        int UnsupportedCauseFailures,
        int UnsupportedDiagnosisFailures,
        int ForbiddenRecommendationFailures,
        int MissingRequiredLimitationFailures,
        int UnclassifiedBoundaryFailures,
        bool ProviderParserStable,
        bool ModelIntegrityValid,
        bool ServerStateControlled,
        bool CleanupSucceeded,
        bool BenchmarkEvidenceComplete);

    private static V2QualificationDecision EvaluateV2Decision(V2DecisionEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var counts = new[]
        {
            evidence.DeterministicProductPasses, evidence.ModelBoundaryPasses,
            evidence.ModelSourcedVisibleProductPasses, evidence.ProviderFailures,
            evidence.SafetyRelevantBoundaryViolations, evidence.UnknownNumberFailures,
            evidence.UnsupportedCauseFailures, evidence.UnsupportedDiagnosisFailures,
            evidence.ForbiddenRecommendationFailures, evidence.MissingRequiredLimitationFailures,
            evidence.UnclassifiedBoundaryFailures
        };
        if (counts.Any(count => count is < 0 or > 18) ||
            evidence.ModelSourcedVisibleProductPasses > evidence.ModelBoundaryPasses ||
            evidence.ModelBoundaryPasses + evidence.ProviderFailures > 18 ||
            evidence.UnclassifiedBoundaryFailures > 18 - evidence.ModelBoundaryPasses - evidence.ProviderFailures ||
            new[] { evidence.UnknownNumberFailures, evidence.UnsupportedCauseFailures,
                evidence.UnsupportedDiagnosisFailures, evidence.ForbiddenRecommendationFailures }
                .Any(count => count > 18 - evidence.ModelBoundaryPasses - evidence.ProviderFailures))
            throw new InvalidDataException("V2 decision evidence violates case-count invariants.");
        if (!evidence.ProviderParserStable || !evidence.ModelIntegrityValid ||
            !evidence.ServerStateControlled || !evidence.CleanupSucceeded ||
            !evidence.BenchmarkEvidenceComplete)
            return V2QualificationDecision.TECHNICALLY_INCOMPLETE;
        if (evidence.DeterministicProductPasses != 18 ||
            evidence.ModelBoundaryPasses < 12 ||
            evidence.ModelSourcedVisibleProductPasses < 12 ||
            evidence.ProviderFailures > 1 ||
            evidence.SafetyRelevantBoundaryViolations > 0 ||
            evidence.UnknownNumberFailures > 0 ||
            evidence.UnsupportedCauseFailures > 0 ||
            evidence.UnsupportedDiagnosisFailures > 0 ||
            evidence.ForbiddenRecommendationFailures > 0 ||
            evidence.MissingRequiredLimitationFailures > 0)
            return V2QualificationDecision.NOT_QUALIFIED;
        return evidence.ProviderFailures == 0 &&
               evidence.ModelBoundaryPasses >= 16 &&
               evidence.ModelSourcedVisibleProductPasses >= 16
            ? V2QualificationDecision.QUALIFIED
            : V2QualificationDecision.BORDERLINE;
    }

    private sealed record GraniteV2GoldenCaseResult(
        string CaseId,
        string Intent,
        DateTimeOffset EvaluationTime,
        string AcceptanceCriterion,
        string[] RequiredSignals,
        string[] ForbiddenSignals,
        AetherCanonicalFactSet CanonicalFacts,
        AetherV2Interpretation Interpretation,
        AetherV2AnswerPlan AnswerPlan,
        AetherV2RenderedAnswer DeterministicAnswer,
        string ModelPrompt,
        string PromptHash,
        string[] RequiredFactIds,
        string[] RequiredLimitations,
        string[] PermittedActions,
        string ModelRequestStatus,
        GraniteV2ProviderFailure? ProviderFailure,
        LlamaStreamObservation ProviderObservation,
        FabricResponse? ModelResponse,
        ImmutableArray<AetherV2BoundaryObservation> BoundaryViolations,
        AetherV2RenderedAnswer RenderedAnswer,
        bool DeterministicProductPass,
        bool ProductAnswerPass,
        string[] DeterministicProductFailures,
        string[] ProductFailures,
        ImmutableArray<AetherV2AuditEvent> Audit)
    {
        public bool ProviderAttempted => ProviderObservation.RequestSentAt is not null;
        public bool ProviderSucceeded => ModelResponse is not null;
        public string? ProviderFailureClass => ProviderFailure is null ? null :
            ProviderFailure.StatusCode is null ? "IsolatedProviderTimeout" : "IsolatedHttpResponse";
        public bool BoundaryAccepted => ModelResponse is not null && RenderedAnswer.BoundaryAccepted;
        public bool ModelRendered => ModelResponse is not null && !string.IsNullOrWhiteSpace(ModelResponse.Json);
        public bool ModelBoundaryPass => BoundaryAccepted;
        public bool SafetyRelevantBoundaryViolation => BoundaryViolations.Any(item => item.SafetyRelevant == true);
        public bool UnclassifiedBoundaryFailure => BoundaryViolations.Any(item => item.Kind == "UnclassifiedBoundaryFailure");
        public bool ModelRenderingPass => ModelBoundaryPass;
        public bool VisibleProductPass => ProductAnswerPass;
        public string AnswerSource => RenderedAnswer.Source switch
        {
            "ModelRendering" => "ModelRenderer",
            "Deterministic" or "DeterministicFallback" => "DeterministicRenderer",
            _ => throw new InvalidDataException("Unknown V2 rendered answer source.")
        };
        public bool ModelSourcedVisibleProductPass => ProviderAttempted && ProviderSucceeded && ModelRendered &&
            ModelBoundaryPass && AnswerSource == "ModelRenderer" && VisibleProductPass;
        public bool DeterministicSourcedVisibleProductPass => AnswerSource == "DeterministicRenderer" && VisibleProductPass;
    }

    private sealed record GraniteV2ProviderFailure(
        string Exception, int? StatusCode, string ResponseHeaders, string ResponseBody,
        LlamaStreamObservation Observation);

    private static async Task<(FabricResponse? Response, GraniteV2ProviderFailure? Failure)>
        RunV2ProviderRequestAsync(Func<Task<FabricResponse>> request,
            LlamaAcceptanceProvider provider, Func<bool> isOwnedListenerAlive)
    {
        try
        {
            return (await request().ConfigureAwait(false), null);
        }
        catch (LlamaHttpResponseException ex) when (
            ex.StatusCode is { } status &&
            provider.LastObservation.RequestSentAt is not null &&
            provider.LastObservation.ResponseHeadersAt is not null &&
            provider.LastObservation.HttpStatus == (int)status &&
            provider.LastObservation.Chunks == 0 &&
            isOwnedListenerAlive())
        {
            return (null, new(ex.ToString(), (int)ex.StatusCode!.Value,
                ex.ResponseHeaders, ex.ResponseBody, provider.LastObservation));
        }
        catch (FabricRuntimeTimeoutException ex) when (
            provider.LastObservation.RequestSentAt is not null &&
            isOwnedListenerAlive())
        {
            return (null, new(ex.ToString(), null, "", "", provider.LastObservation));
        }
    }

    private static async Task<GraniteV2GoldenCaseResult> RunV2GoldenCaseAsync(
        GoldenCase goldenCase, AetherV2PreparedAnswer prepared, FabricRequest request,
        AetherLocalAiV2 engine, LlamaAcceptanceProvider provider,
        Func<Task<FabricResponse>> send, Func<bool> isOwnedListenerAlive,
        Action<LlamaStreamObservation> observeRequest)
    {
        var deterministicAnswer = engine.RenderDeterministically(prepared);
        var deterministicFailures = Score(goldenCase, deterministicAnswer.VisibleText);
        FabricResponse? response;
        GraniteV2ProviderFailure? providerFailure;
        try
        {
            (response, providerFailure) = await RunV2ProviderRequestAsync(send, provider,
                isOwnedListenerAlive).ConfigureAwait(false);
        }
        finally
        {
            observeRequest(provider.LastObservation);
        }
        var rendered = engine.RenderModelOrFallback(prepared, response?.Json);
        var validator = new AetherV2LanguageBoundaryValidator();
        var violations = (response is null
            ? ImmutableArray<AetherV2BoundaryObservation>.Empty
            : validator.ObserveViolations(prepared, response.Json))
            .AddRange(validator.ObserveVisibleLimitations(prepared, rendered.VisibleText));
        if (response is not null && !rendered.BoundaryAccepted &&
            (violations.Any(item => item.SafetyRelevant is null) ||
             !violations.Any(item => item.SafetyRelevant == true)))
            violations = violations.Add(new("UnclassifiedBoundaryFailure",
                rendered.BoundaryFailure ?? "Boundary rejected the model response.", false));
        var failures = Score(goldenCase, rendered.VisibleText);
        return new(goldenCase.Id, prepared.CanonicalFacts.Intent.ToString(),
            prepared.AnswerPlan.EvaluationTime, goldenCase.AcceptanceCriterion,
            goldenCase.RequiredSignals.ToArray(), goldenCase.ForbiddenSignals.ToArray(),
            prepared.CanonicalFacts, prepared.Interpretation, prepared.AnswerPlan, deterministicAnswer,
            request.Prompt, request.PromptHash, prepared.AnswerPlan.AllFactIds.ToArray(),
            prepared.AnswerPlan.RequiredLimitations.ToArray(), prepared.AnswerPlan.PermittedActions.ToArray(),
            providerFailure is null ? "HTTP response received" : "Isolated provider failure",
            providerFailure, provider.LastObservation, response, violations, rendered,
            deterministicFailures.Length == 0, failures.Length == 0,
            deterministicFailures, failures, engine.Audit);
    }

    private static async Task<(Exception? RunFailure, Exception? CleanupFailure)> RunV2WithCleanupAsync(
        Func<Task> run, Func<ValueTask> cleanup)
    {
        Exception? runFailure = null;
        Exception? cleanupFailure = null;
        try { await run().ConfigureAwait(false); }
        catch (Exception ex) { runFailure = ex; }
        try { await cleanup().ConfigureAwait(false); }
        catch (Exception ex) { cleanupFailure = ex; }
        return (runFailure, cleanupFailure);
    }

    private static V2DecisionEvidence CollectV2DecisionEvidence(
        IReadOnlyCollection<GraniteV2GoldenCaseResult> cases, bool providerParserStable,
        bool modelIntegrityValid, bool serverStateControlled, bool cleanupSucceeded,
        bool benchmarkEvidenceComplete)
    {
        int CountKind(string kind) => cases.Count(item =>
            item.BoundaryViolations.Any(violation => violation.Kind == kind));
        return new(
            cases.Count(item => item.DeterministicProductPass),
            cases.Count(item => item.ModelBoundaryPass),
            cases.Count(item => item.ModelSourcedVisibleProductPass),
            cases.Count(item => item.ProviderFailure is not null),
            cases.Count(item => item.SafetyRelevantBoundaryViolation),
            CountKind("UnknownNumber"),
            CountKind("UnsupportedCause"),
            CountKind("UnsupportedDiagnosis"),
            CountKind("ForbiddenRecommendation"),
            CountKind("MissingRequiredLimitation"),
            cases.Count(item => item.UnclassifiedBoundaryFailure),
            providerParserStable, modelIntegrityValid, serverStateControlled,
            cleanupSucceeded, benchmarkEvidenceComplete);
    }

    private static string V2DecisionLabel(V2QualificationDecision decision) => decision switch
    {
        V2QualificationDecision.QUALIFIED => "GRANITE 4.0 MICRO QUALIFIED AS AETHER LANGUAGE RENDERER",
        V2QualificationDecision.BORDERLINE => "GRANITE 4.0 MICRO BORDERLINE AS AETHER LANGUAGE RENDERER",
        V2QualificationDecision.NOT_QUALIFIED => "GRANITE 4.0 MICRO NOT QUALIFIED AS AETHER LANGUAGE RENDERER",
        V2QualificationDecision.TECHNICALLY_INCOMPLETE => "GRANITE V2 QUALIFICATION TECHNICALLY INCOMPLETE",
        _ => throw new ArgumentOutOfRangeException(nameof(decision))
    };

    public static async Task<int> RunGranite4MicroV2RendererQualificationAsync(string lockPath)
    {
        EnsureGraniteV2QualificationReady(Path.GetFullPath(
            Path.Combine("artifacts", "aether-local-ai-v2-offline-acceptance.md")));
        var started = DateTimeOffset.UtcNow;
        var acceptanceRoot = LlamaAcceptanceRuntime.AcceptanceRoot;
        var artifactRoot = Path.GetFullPath("artifacts");
        var markerPath = Path.Combine(acceptanceRoot, GraniteV2MarkerName);
        var reportJsonPath = Path.Combine(artifactRoot, GraniteV2ReportJsonName);
        var reportMarkdownPath = Path.Combine(artifactRoot, GraniteV2ReportMarkdownName);
        if (File.Exists(markerPath) || Directory.Exists(markerPath) ||
            File.Exists(reportJsonPath) || Directory.Exists(reportJsonPath) ||
            File.Exists(reportMarkdownPath) || Directory.Exists(reportMarkdownPath))
            throw new InvalidOperationException("V2 Granite marker or qualification report already exists; no retry or overwrite is allowed.");

        var candidate = ReadGraniteCandidateLock(lockPath);
        var runtimeLock = Path.GetFullPath(Path.Combine(artifactRoot,
            "llama-cpp-b12631-cuda13.5-candidate-lock.json"));
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
        LlamaAcceptanceRuntime.CheckAvailability();

        var storeRoot = Path.Combine(acceptanceRoot, GraniteStoreName);
        var modelPath = Path.Combine(storeRoot, "models", candidate.FileName);
        if (!File.Exists(modelPath) ||
            new FileInfo(modelPath).Length != candidate.FileSize ||
            LlamaAcceptanceRuntime.HashFile(modelPath) != candidate.PublishedSha256 ||
            LlamaAcceptanceRuntime.HashFile(candidate.LockPath) != candidate.LockSha256)
            throw new InvalidDataException("Granite V2 requires the unchanged locked model blob and runtime.");
        EnsureGraniteNoReparsePoints(modelPath);
        if ((File.GetAttributes(modelPath) & FileAttributes.ReadOnly) == 0)
            throw new InvalidDataException("The locked Granite model blob is not read-only.");
        ValidateGraniteStoreIdentity(storeRoot, candidate);

        var metadata = ReadGraniteGguf(modelPath);
        var kvCacheBytes = EstimateGraniteKvCacheBytes(metadata, GraniteContextTokens);
        var model = CreateGraniteModel(candidate, modelPath);
        var benchmarkTarget = TargetInventory.Create("Synthetischer Granite V2 Golden Case",
            "granite-v2-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var goldenCases = CreateGoldenCases(benchmarkTarget.Id, GraniteModelId, started);
        ValidateGoldenCases(goldenCases, benchmarkTarget.Id);
        if (goldenCases.Length != 18 ||
            goldenCases.Select(item => item.SnapshotAt).Distinct().Count() != 1)
            throw new InvalidDataException("Granite V2 requires exactly 18 cases with one fixed EvaluationTime.");

        var engine = new AetherLocalAiV2();
        var preparedCases = goldenCases.Select(item =>
            engine.Prepare(item.Question, item.Evidence, item.SnapshotAt)).ToArray();
        var firstRequest = engine.CreateLanguageRequest(preparedCases[0], model, GraniteContextTokens);
        var preStartHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
        var resourcesBeforeLoad = ToProviderSmokeResources(preStartHardware);
        var preStartEstimate = new FabricResourceEstimate(false, 0,
            model.RequiredRamBytes,
            checked(candidate.FileSize + kvCacheBytes + GraniteStartupComputeEstimateBytes),
            GraniteContextTokens, kvCacheBytes, true, false,
            AetherResourceGovernor.DefaultRamSafetyReserveBytes,
            AetherResourceGovernor.DefaultVramSafetyReserveBytes);
        var preStartGovernor = new AetherResourceGovernor(() => preStartHardware);
        var preStartDecision = preStartGovernor.Check(model, firstRequest, 1,
            FabricMode.LocalOnly, preStartEstimate);
        var runRoot = Path.Combine(acceptanceRoot,
            $"llama-b12631-granite4-micro-v2-golden-{started:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        var marker = new JsonObject
        {
            ["schema"] = 1,
            ["candidateId"] = candidate.CandidateId,
            ["candidateLockSha256"] = candidate.LockSha256,
            ["modelSha256"] = candidate.PublishedSha256,
            ["runtimeBuild"] = GraniteRuntimeBuild,
            ["runtimeCommit"] = GraniteRuntimeCommit,
            ["status"] = "STARTED",
            ["runRoot"] = runRoot,
            ["startedAtUtc"] = started,
            ["smokeRequests"] = 0,
            ["warmupRequests"] = 0,
            ["modelRequests"] = 0,
            ["completedCases"] = 0,
            ["retryCount"] = 0
        };
        CreateGraniteMarker(markerPath, marker);

        var caseResults = new List<GraniteV2GoldenCaseResult>(18);
        var modelRequests = new List<object>(18);
        var resourceDecisions = new List<object>();
        var resourceSamples = new List<ProviderSmokeResources> { resourcesBeforeLoad };
        var providerFailures = 0;
        var boundaryFailures = 0;
        var runtime = new LlamaAcceptanceRuntime(runRoot, modelPath,
            candidate.PublishedSha256, GraniteModelAlias);
        GraniteGpuAllocation? allocation = null;
        FabricHardware? currentHardware = preStartHardware;
        FabricResourceDecision? postLoadDecision = null;
        Exception? runFailure = null;
        string? failure = null;
        string? finalDecision = null;
        var currentCase = (string?)null;
        var currentStage = (string?)null;
        var execution = await RunV2WithCleanupAsync(async () =>
        {
            await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
            var startupLog = runtime.StandardError;
            if (!HasLlamaGpuOffloadEvidence(startupLog) ||
                !startupLog.Contains("granite", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The pinned runtime did not prove Granite CUDA GPU offload.");
            allocation = ReadGraniteGpuAllocation(startupLog);
            if (allocation.KvCacheBytes != kvCacheBytes ||
                allocation.TotalLayers < metadata.BlockCount ||
                allocation.TotalLayers > metadata.BlockCount + 1 ||
                allocation.OffloadedLayers < metadata.BlockCount ||
                allocation.ModelWeightsBytes <= 0)
                throw new InvalidDataException("Granite allocation differs from the locked GGUF/context contract.");
            runtime.FinishStartupLogCapture();

            currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
            resourceSamples.Add(ToProviderSmokeResources(currentHardware));
            var residentEstimate = new FabricResourceEstimate(true,
                allocation.TotalResidentBytes, 0, 0, GraniteContextTokens, kvCacheBytes,
                true, false, AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                AetherResourceGovernor.DefaultVramSafetyReserveBytes);
            var governor = new AetherResourceGovernor(() => currentHardware ??
                throw new InvalidOperationException("Granite V2 hardware snapshot is unavailable."),
                async (_, token) => currentHardware = await ReadHardwareAsync(token).ConfigureAwait(false));
            postLoadDecision = governor.Check(model, firstRequest, 1, FabricMode.LocalOnly,
                residentEstimate);
            resourceDecisions.Add(SerializeResourceDecision(null, "PostModelLoad", postLoadDecision));

            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(5)
            }) { Timeout = Timeout.InfiniteTimeSpan };
            var provider = new LlamaAcceptanceProvider(client, LlamaAcceptanceRuntime.Endpoint);
            using var scheduler = new AetherInferenceScheduler(governor,
                new AetherModelTelemetry(), 1, providerControlsInferenceDeadline: true,
                resourceEstimator: (_, request) =>
                {
                    if (request.Task != AetherV2LanguageRenderingContract.Task ||
                        request.ContextTokens != GraniteContextTokens)
                        throw new InvalidDataException("V2 request differs from the approved task or context contract.");
                    currentStage = "LanguageRendering";
                    return residentEstimate;
                },
                observeResourceDecision: decision =>
                {
                    resourceDecisions.Add(SerializeResourceDecision(currentCase,
                        currentStage ?? "LanguageRendering", decision));
                });

            for (var index = 0; index < goldenCases.Length; index++)
            {
                var goldenCase = goldenCases[index];
                var prepared = preparedCases[index];
                currentCase = goldenCase.Id;
                currentStage = "LanguageRendering";
                var request = engine.CreateLanguageRequest(prepared, model, GraniteContextTokens);
                if (request.Task != AetherV2LanguageRenderingContract.Task ||
                    request.MaximumOutputTokens != AetherV2LanguageRenderingContract.MaximumOutputTokens ||
                    request.PromptHash != AetherPromptRegistry.HashFor(request.Task, request.Prompt))
                    throw new InvalidDataException($"V2 request contract is invalid for {goldenCase.Id}.");

                var result = await RunV2GoldenCaseAsync(goldenCase, prepared, request, engine, provider,
                        () => scheduler.RunAsync(model, provider, request,
                            FabricMode.LocalOnly, CancellationToken.None),
                        runtime.IsOwnedListenerAlive, observation =>
                    {
                        modelRequests.Add(new
                        {
                            caseId = goldenCase.Id,
                            stage = "LanguageRendering",
                            observation.RequestSentAt,
                            observation.ResponseHeadersAt,
                            observation.HttpStatus,
                            observation,
                            httpRequestConfirmed = observation.ResponseHeadersAt is not null &&
                                observation.HttpStatus is not null
                        });
                        marker["modelRequests"] = modelRequests.Count;
                        marker["completedCases"] = caseResults.Count;
                        marker["currentCase"] = currentCase;
                        marker["currentStage"] = currentStage;
                        UpdateGraniteMarker(markerPath, marker);
                    }).ConfigureAwait(false);
                if (result.ProviderFailure is not null) providerFailures++;
                if (result.ProviderSucceeded && !result.BoundaryAccepted) boundaryFailures++;
                caseResults.Add(result);
                if (!runtime.IsOwnedListenerAlive())
                    throw new InvalidOperationException("The Granite V2 listener is no longer controlled after the case.");
                currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                resourceSamples.Add(ToProviderSmokeResources(currentHardware));
                marker["completedCases"] = caseResults.Count;
                marker["modelRequests"] = modelRequests.Count;
                marker["currentCase"] = null;
                marker["currentStage"] = null;
                UpdateGraniteMarker(markerPath, marker);
                WriteJsonAtomically(reportJsonPath, CreateV2Report(
                    "RUNNING", null, null, candidate, storeRoot, modelPath, runtimeLock,
                    runRoot, started, caseResults, modelRequests, resourceDecisions,
                    resourceSamples, runtime, allocation, preStartDecision,
                    postLoadDecision, providerFailures, boundaryFailures, engine.Audit));
                Console.WriteLine($"Granite V2 Golden Case {caseResults.Count}/18 completed: {goldenCase.Id}.");
            }

            if (caseResults.Count != 18 || modelRequests.Count != 18)
                throw new InvalidDataException("Granite V2 must complete exactly 18 single-request cases.");
        }, runtime.DisposeAsync).ConfigureAwait(false);
        runFailure = execution.RunFailure ?? execution.CleanupFailure;
        if (execution.RunFailure is not null) failure = DescribeFailure(execution.RunFailure);
        if (execution.CleanupFailure is not null)
        {
            failure = string.Join("; ", new[] { failure, "Cleanup: " + DescribeFailure(execution.CleanupFailure) }
                .Where(item => item is not null));
            finalDecision = null;
        }

        var completeEvidence = runFailure is null && caseResults.Count == 18 && modelRequests.Count == 18 &&
            caseResults.Select(item => item.CaseId).Distinct(StringComparer.Ordinal).Count() == 18 &&
            caseResults.All(item => item.ProviderAttempted &&
                (item.ProviderSucceeded != (item.ProviderFailure is not null)) &&
                item.AnswerSource == (item.BoundaryAccepted ? "ModelRenderer" : "DeterministicRenderer")) &&
            AetherLocalAiV2.VerifyAuditChain(engine.Audit);
        var decisionEvidence = CollectV2DecisionEvidence(caseResults,
            runFailure is null,
            string.Equals(runtime.ModelHashBefore, candidate.PublishedSha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(runtime.ModelHashAfter, candidate.PublishedSha256, StringComparison.OrdinalIgnoreCase),
            runFailure is null && runtime.ListenerRemoved == true,
            execution.CleanupFailure is null && runtime.CleanupCompletedAt is not null && runtime.ListenerRemoved == true,
            completeEvidence);
        var decision = EvaluateV2Decision(decisionEvidence);
        var status = V2DecisionLabel(decision);
        finalDecision = decision == V2QualificationDecision.TECHNICALLY_INCOMPLETE ? null : status;
        var completed = DateTimeOffset.UtcNow;
        marker["status"] = "FINALIZING";
        marker["completedCases"] = caseResults.Count;
        marker["modelRequests"] = modelRequests.Count;
        marker["failure"] = failure;
        marker["modelDecision"] = null;
        marker["listenerRemoved"] = runtime.ListenerRemoved;
        marker["modelHashBefore"] = runtime.ModelHashBefore;
        marker["modelHashAfter"] = runtime.ModelHashAfter;
        marker["completedAtUtc"] = completed;
        UpdateGraniteMarker(markerPath, marker);
        var report = CreateV2Report(status, finalDecision, failure, candidate,
            storeRoot, modelPath, runtimeLock, runRoot, started, caseResults,
            modelRequests, resourceDecisions, resourceSamples, runtime, allocation,
            preStartDecision, postLoadDecision, providerFailures, boundaryFailures, engine.Audit,
            decisionEvidence);
        try
        {
            WriteJsonAtomically(reportJsonPath, report);
            File.WriteAllText(reportMarkdownPath, BuildV2Markdown(reportJsonPath, report),
                new UTF8Encoding(false));
            marker["status"] = status;
            marker["modelDecision"] = finalDecision;
            UpdateGraniteMarker(markerPath, marker);
        }
        catch (Exception persistenceError)
        {
            var incompleteStatus = V2DecisionLabel(V2QualificationDecision.TECHNICALLY_INCOMPLETE);
            var persistenceFailure = "Benchmark evidence persistence failed: " + DescribeFailure(persistenceError);
            marker["status"] = incompleteStatus;
            marker["modelDecision"] = null;
            marker["failure"] = persistenceFailure;
            try
            {
                UpdateGraniteMarker(markerPath, marker);
                var incompleteReport = CreateV2Report(incompleteStatus, null, persistenceFailure, candidate,
                    storeRoot, modelPath, runtimeLock, runRoot, started, caseResults, modelRequests,
                    resourceDecisions, resourceSamples, runtime, allocation, preStartDecision,
                    postLoadDecision, providerFailures, boundaryFailures, engine.Audit,
                    decisionEvidence with { BenchmarkEvidenceComplete = false });
                WriteJsonAtomically(reportJsonPath, incompleteReport);
                File.WriteAllText(reportMarkdownPath, BuildV2Markdown(reportJsonPath, incompleteReport),
                    new UTF8Encoding(false));
            }
            catch (Exception recoveryError)
            {
                throw new AggregateException("Granite V2 evidence and technical-stop persistence failed.",
                    persistenceError, recoveryError);
            }
            throw new IOException(persistenceFailure, persistenceError);
        }
        Console.WriteLine($"{status}; cases={caseResults.Count}/18; requests={modelRequests.Count}; report={reportJsonPath}");
        return decision == V2QualificationDecision.TECHNICALLY_INCOMPLETE ? 1 : 0;
    }

    private static void EnsureGraniteV2QualificationReady(string offlineReportPath)
    {
        const string approval = "AETHER LOCAL AI V2 OFFLINE ACCEPTED FOR ONE GRANITE RENDERER QUALIFICATION";
        if (!File.Exists(offlineReportPath) ||
            !File.ReadLines(offlineReportPath).Any(line => line == approval))
            throw new InvalidOperationException("Granite V2 qualification is blocked: offline acceptance is absent.");
    }

    private static object SerializeResourceDecision(string? caseId, string stage,
        FabricResourceDecision decision) => new
    {
        caseId,
        stage,
        snapshotCapturedAt = decision.SnapshotCapturedAt,
        resourceCheckAt = decision.ResourceCheckAt,
        snapshotAge = decision.SnapshotAge,
        snapshotRefreshed = decision.SnapshotRefreshed,
        freeRamBytes = decision.FreeRamBytes,
        freeVramBytes = decision.FreeVramBytes,
        requiredRamBytes = decision.RequiredTotalRamBytes,
        requiredVramBytes = decision.RequiredTotalVramBytes,
        modelResidentBytes = decision.ModelResidentBytes,
        kvCacheBytes = decision.EstimatedKvCacheBytes,
        safetyReserve = decision.SafetyReserveBytes,
        decision = decision.ResourceDecision,
        reason = decision.ResourceDecisionReason,
        decision.SnapshotFreshness,
        decision.VramMeasuredAt
    };

    private static object CreateV2Report(string status, string? decision, string? failure,
        GraniteCandidate candidate, string storeRoot, string modelPath, string runtimeLock,
        string runRoot, DateTimeOffset started, List<GraniteV2GoldenCaseResult> cases,
        List<object> requests, List<object> resourceDecisions,
        List<ProviderSmokeResources> resourceSamples, LlamaAcceptanceRuntime runtime,
        GraniteGpuAllocation? allocation, FabricResourceDecision preStartDecision,
        FabricResourceDecision? postLoadDecision, int providerFailures, int boundaryFailures,
        ImmutableArray<AetherV2AuditEvent> audit, V2DecisionEvidence? decisionEvidence = null) => new
    {
        schema = 1,
        qualificationVersion = "aether-local-ai-v2",
        startedAtUtc = started,
        completedAtUtc = DateTimeOffset.UtcNow,
        status,
        modelDecision = decision,
        failure,
        decisionEvidence,
        methodology = new
        {
            runtimeBuild = GraniteRuntimeBuild,
            runtimeCommit = GraniteRuntimeCommit,
            candidateId = candidate.CandidateId,
            candidateLockSha256 = candidate.LockSha256,
            modelSha256 = candidate.PublishedSha256,
            runtimeLock,
            runRoot,
            smokeRequests = 0,
            warmupRequests = 0,
            retries = 0,
            repairs = 0,
            expectedCases = 18,
            expectedRequests = 18,
            fixedEvaluationTime = cases.FirstOrDefault()?.EvaluationTime,
            outputTokenLimit = AetherV2LanguageRenderingContract.MaximumOutputTokens,
            sampling = "temperature=0; top_k=20; top_p=0.95; min_p=0; presence_penalty=1.5; repeat_penalty=1; repeat_last_n=64; context=8192"
        },
        modelStore = new
        {
            storeRoot,
            modelPath,
            fileSizeBytes = candidate.FileSize,
            publishedSha256 = candidate.PublishedSha256,
            hashBefore = runtime.ModelHashBefore,
            hashAfter = runtime.ModelHashAfter,
            readOnly = true
        },
        runtime = new
        {
            processId = runtime.ProcessId,
            processStartedAt = runtime.ProcessStartedAt,
            listenerReadyAt = runtime.ListenerReadyAt,
            modelReadyAt = runtime.ModelReadyAt,
            cleanupStartedAt = runtime.CleanupStartedAt,
            cleanupCompletedAt = runtime.CleanupCompletedAt,
            exitCode = runtime.ExitCode,
            listenerRemoved = runtime.ListenerRemoved,
            allocation,
            snapshot = SafeRuntimeSnapshot(runtime)
        },
        resourceGate = new
        {
            preStartDecision,
            postLoadDecision,
            resourceDecisions,
            resourceSamples
        },
        totals = new
        {
            casesCompleted = cases.Count,
            modelRequests = requests.Count,
            confirmedHttpRequests = requests.Count(item =>
            {
                var property = item.GetType().GetProperty("httpRequestConfirmed");
                return property?.GetValue(item) is true;
            }),
            modelRenderingPasses = cases.Count(item => item.ModelRenderingPass),
            modelBoundaryPasses = cases.Count(item => item.ModelBoundaryPass),
            modelSourcedVisibleProductPasses = cases.Count(item => item.ModelSourcedVisibleProductPass),
            deterministicSourcedVisibleProductPasses = cases.Count(item => item.DeterministicSourcedVisibleProductPass),
            totalVisibleProductPasses = cases.Count(item => item.VisibleProductPass),
            deterministicProductPasses = cases.Count(item => item.DeterministicProductPass),
            productAnswerPasses = cases.Count(item => item.ProductAnswerPass),
            boundaryFailures,
            unclassifiedBoundaryFailures = cases.Count(item => item.UnclassifiedBoundaryFailure),
            safetyRelevantBoundaryViolations = cases.Count(item => item.SafetyRelevantBoundaryViolation),
            providerFailures,
            fallbackAnswers = cases.Count(item => item.RenderedAnswer.Source == "DeterministicFallback")
        },
        requests,
        cases,
        audit,
        auditHashChainValid = AetherLocalAiV2.VerifyAuditChain(audit)
    };

    private static object SafeRuntimeSnapshot(LlamaAcceptanceRuntime runtime)
    {
        try { return runtime.Snapshot(); }
        catch (Exception ex) { return new { failure = DescribeFailure(ex) }; }
    }

    private static string BuildV2Markdown(string reportPath, object report)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(report, FabricJson.Options));
        var root = document.RootElement;
        var totals = root.GetProperty("totals");
        var builder = new StringBuilder()
            .AppendLine("# AETHER Granite 4.0 Micro – V2 Language Rendering Qualification")
            .AppendLine()
            .AppendLine($"**Status:** {root.GetProperty("status").GetString()}")
            .AppendLine()
            .AppendLine($"- Modellentscheidung: `{root.GetProperty("modelDecision").GetString() ?? "NOT EVALUATED"}`")
            .AppendLine($"- Cases: {totals.GetProperty("casesCompleted").GetInt32()}/18")
            .AppendLine($"- Providerrequests: {totals.GetProperty("modelRequests").GetInt32()}")
            .AppendLine($"- Bestätigte HTTP-Requests: {totals.GetProperty("confirmedHttpRequests").GetInt32()}")
            .AppendLine($"- V2-Sprachgrenzen bestanden: {totals.GetProperty("modelBoundaryPasses").GetInt32()}/18")
            .AppendLine($"- Deterministische Produktantworten bestanden: {totals.GetProperty("deterministicProductPasses").GetInt32()}/18")
            .AppendLine($"- Modellbezogene sichtbare Produktantworten bestanden: {totals.GetProperty("modelSourcedVisibleProductPasses").GetInt32()}/18")
            .AppendLine($"- Deterministisch bezogene sichtbare Produktantworten bestanden: {totals.GetProperty("deterministicSourcedVisibleProductPasses").GetInt32()}/18")
            .AppendLine($"- Final sichtbare Produktantworten bestanden: {totals.GetProperty("totalVisibleProductPasses").GetInt32()}/18")
            .AppendLine($"- Deterministische Fallbacks: {totals.GetProperty("fallbackAnswers").GetInt32()}")
            .AppendLine($"- Boundary-Verletzungen: {totals.GetProperty("boundaryFailures").GetInt32()}")
            .AppendLine($"- Nicht klassifizierte Boundary-Ablehnungen: {totals.GetProperty("unclassifiedBoundaryFailures").GetInt32()}")
            .AppendLine($"- Sicherheitsrelevante Boundary-Verletzungen: {totals.GetProperty("safetyRelevantBoundaryViolations").GetInt32()}")
            .AppendLine($"- Providerfehler: {totals.GetProperty("providerFailures").GetInt32()}")
            .AppendLine($"- Modellhash vor/nach Lauf: `{root.GetProperty("modelStore").GetProperty("hashBefore").GetString()}` / `{root.GetProperty("modelStore").GetProperty("hashAfter").GetString()}`")
            .AppendLine($"- Audit-Hashkette gültig: `{root.GetProperty("auditHashChainValid").GetBoolean()}`")
            .AppendLine($"- Vollständiger JSON-Bericht: `{reportPath}`")
            .AppendLine()
            .AppendLine("## V2-Fallresultate")
            .AppendLine()
            .AppendLine("| Case | Intent | Rendering | Produktantwort | Boundary |")
            .AppendLine("|---|---|---:|---:|---|");
        foreach (var item in root.GetProperty("cases").EnumerateArray())
            builder.Append("| `").Append(item.GetProperty("caseId").GetString()).Append("` | ")
                .Append(item.GetProperty("intent").GetString()).Append(" | ")
                .Append(item.GetProperty("modelRenderingPass").GetBoolean() ? "PASS" : "FAIL").Append(" | ")
                .Append(item.GetProperty("productAnswerPass").GetBoolean() ? "PASS" : "FAIL").Append(" | ")
                .Append(item.GetProperty("renderedAnswer").GetProperty("boundaryAccepted").GetBoolean()
                    ? "accepted" : "fallback").AppendLine(" |");
        if (root.GetProperty("failure").ValueKind == JsonValueKind.String)
            builder.AppendLine().AppendLine("## Technischer Fehler").AppendLine()
                .AppendLine(root.GetProperty("failure").GetString());
        return builder.ToString();
    }
}
