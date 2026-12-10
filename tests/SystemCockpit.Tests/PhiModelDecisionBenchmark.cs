using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;
using SystemCockpit.Services;

internal static partial class PhiModelDecisionBenchmark
{
    private const string PhiId = "phi4-mini:3.8b";
    private const int Seed = 42;
    private static readonly HttpClient PlanClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private enum PromptStrategy { Production, FactFirst, PlanFirst, Reduced }

    private sealed record GoldenCase(
        string Id,
        string Question,
        AetherAgentRegistry.UserQuestionKind Intent,
        ImmutableArray<FabricEvidence> Evidence,
        DateTimeOffset SnapshotAt,
        ImmutableArray<string> ImmediateSupportFields,
        ImmutableArray<string> RequiredSignals,
        ImmutableArray<string> ForbiddenSignals,
        string AcceptanceCriterion);

    private sealed record PromptTrace(
        string Stage,
        string Prompt,
        string SystemInstruction,
        string Response,
        int? InputTokens,
        int? OutputTokens,
        double? LoadSeconds,
        double? GenerationSeconds,
        double? FirstTokenSeconds,
        bool? PlanValidated,
        double? PromptEvaluationSeconds = null,
        double? TotalDurationSeconds = null);

    private sealed record CaseCheckpoint(
        string VariantId,
        string CaseId,
        string Status,
        string Stage,
        string? InitialValidationResult,
        string? InitialValidationReason,
        string? RejectedClaim,
        string? RepairRejectedClaim,
        string? RepairResult,
        string? FailureClass,
        string? FailureDetail,
        PromptTrace[] Transcripts,
        CaseResult? Result,
        string Intent,
        Guid[] EvidenceIds,
        string ProviderStatus,
        string RuntimeHealth);

    private sealed record VariantCheckpoint(string VariantId, string Status);

    private sealed record CaseResult(
        string CaseId,
        string Question,
        string Intent,
        DateTimeOffset SnapshotAt,
        int EvidenceCount,
        Guid[] EvidenceIds,
        string[] EvidenceFields,
        string AcceptanceCriterion,
        JsonElement[] DerivedFacts,
        JsonElement[] MandatoryFacts,
        string[] Limitations,
        int ContextCharacters,
        int? InitialInputTokens,
        int? InitialOutputTokens,
        int? RepairInputTokens,
        int? RepairOutputTokens,
        int? PlanInputTokens,
        int? PlanOutputTokens,
        double? FirstTokenSeconds,
        double? GenerationSeconds,
        double? ModelLoadSeconds,
        string RuntimeColdWarm,
        bool ModelResidentAfter,
        string InitialValidation,
        string? InitialValidationReason,
        string? RejectedClaim,
        bool RepairRequired,
        string RepairResult,
        bool Fallback,
        string? FallbackReason,
        string AnswerSource,
        string InitialAnswer,
        string? RepairAnswer,
        string Summary,
        string[] Findings,
        string[] Recommendations,
        string VisibleAnswer,
        bool ModelQualityAccepted,
        bool ProductAnswerAccepted,
        string[] QualityFailures,
        string? ErrorClass,
        PromptTrace[] Transcripts,
        string ProviderStatus,
        string RuntimeHealth);

    private sealed record VariantReport(
        string Id,
        string PromptStrategy,
        string GenerationSettings,
        int CaseCount,
        int ProviderFailures,
        int DirectModelPasses,
        int RepairPasses,
        int Fallbacks,
        int RejectedInitialAnswers,
        int ModelQualityPasses,
        int ProductAnswerPasses,
        long TotalInputTokens,
        long TotalOutputTokens);

    private sealed record BenchmarkReport(
        int Schema,
        Guid RunId,
        string PreviousRunReference,
        DateTimeOffset StartedAt,
        DateTimeOffset? CompletedAt,
        string Status,
        string? FailureClass,
        string? FailureDetail,
        string? CurrentVariantId,
        string? CurrentCaseId,
        string DatasetClassification,
        int GoldenCaseCount,
        string ModelId,
        string ModelDigest,
        string OllamaVersion,
        string RuntimeStatus,
        string ProductionPrompt,
        string ProductionSystemInstruction,
        string ProductionGenerationSettings,
        string BestPromptVariant,
        string Decision,
        string DecisionRationale,
        ImmutableArray<string> RecurrentFailureIntents,
        ImmutableArray<VariantCheckpoint> VariantStates,
        ImmutableArray<VariantReport> Variants,
        ImmutableArray<CaseCheckpoint> Cases);

    private sealed class RecordingProvider(
        IAetherInferenceProvider inner,
        GoldenCase goldenCase,
        PromptStrategy strategy,
        List<PromptTrace> traces,
        Action<string, PromptTrace?, Exception?>? progress,
        Func<FabricModel, FabricRequest, CancellationToken, Task<FabricResponse>>? acceptanceInference = null,
        bool validateQwenNonThinking = true,
        bool forceQwenNonThinking = true) : IAetherInferenceProvider
    {
        public FabricProviderInfo Info => inner.Info;

        public async Task<FabricResponse> InferAsync(FabricModel model, FabricRequest request,
            CancellationToken token)
        {
            var repair = IsRepair(request.Prompt);
            var prompt = request.Prompt;
            if (!repair && strategy == PromptStrategy.PlanFirst)
            {
                PlanResult plan;
                try
                {
                    plan = await CreatePlanAsync(inner as CompatibleInferenceProvider ??
                        throw new InvalidOperationException("The plan strategy requires the compatible provider."),
                        model, request, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    progress?.Invoke("Plan", null, ex);
                    throw;
                }
                traces.Add(plan.Trace);
                progress?.Invoke("Plan", plan.Trace, null);
                prompt = AddPlan(prompt, plan.Data);
            }
            if (!repair)
                prompt = ApplyPromptStrategy(prompt, strategy, goldenCase);

            var transformed = request with
            {
                Prompt = prompt,
                PromptHash = AetherPromptRegistry.HashFor(request.Task, prompt),
                Think = acceptanceInference is null || !forceQwenNonThinking ? request.Think : false
            };
            var delays = new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3) };
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var response = acceptanceInference is null
                        ? await inner.InferAsync(model, transformed, token).ConfigureAwait(false)
                        : await acceptanceInference(model, transformed, token).ConfigureAwait(false);
                    if (acceptanceInference is not null && validateQwenNonThinking)
                        ValidateQwenNonThinkingResponse(response);
                    var trace = new PromptTrace(repair ? "Repair" : "Initial", prompt,
                        AetherPromptRegistry.InstructionFor(request.Task, prompt), response.Json,
                        response.InputTokens, response.OutputTokens, response.LoadSeconds,
                        response.GenerationSeconds, response.FirstTokenSeconds, null,
                        response.PromptEvaluationSeconds, response.TotalDurationSeconds);
                    traces.Add(trace);
                    progress?.Invoke(repair ? "Repair" : "Initial", trace, null);
                    return response;
                }
                catch (HttpRequestException transient) when (acceptanceInference is null && attempt < delays.Length &&
                    transient.StatusCode is { } status && (int)status >= 500)
                {
                    progress?.Invoke(repair ? "RepairRetrying" : "InitialRetrying", null, transient);
                    await Task.Delay(delays[attempt], token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    progress?.Invoke(repair ? "Repair" : "Initial", null, ex);
                    throw;
                }
            }
        }
    }

    private sealed record PlanResult(JsonElement Data, PromptTrace Trace);
    private sealed record RuntimeSnapshotCapture(JsonElement? Snapshot, string? Failure);
    private sealed record ProviderSmokePreflight(AetherProductModel Product,
        AetherModelCatalogEntry Entry, ProviderSmokeResources Resources,
        string ManifestSha256, int VerifiedBlobCount, long VerifiedBlobBytes);
    private sealed class ProviderSmokePreflightException(string status, string message,
        Exception? inner = null, ProviderSmokeResources? resources = null) : Exception(message, inner)
    {
        internal string Status { get; } = status;
        internal ProviderSmokeResources? Resources { get; } = resources;
    }
    private sealed record ProviderSmokePhase(
        DateTimeOffset? StartedAt,
        DateTimeOffset? CompletedAt,
        double? DurationMilliseconds,
        string Result,
        string? Evidence = null);
    private sealed record ProviderSmokeResources(
        DateTimeOffset CapturedAt,
        long? FreeRamBytes,
        long? TotalRamBytes,
        double? CpuPercent,
        string? Gpu,
        long? FreeVramBytes,
        long? TotalVramBytes,
        double? GpuPercent,
        string? GpuMeasurementFailure);
    internal sealed record ProviderSmokeProgressSnapshot(
        string? CurrentPhase,
        string? LastCompletedPhase,
        string? FailurePhase,
        string? FailureClass,
        string? Failure);
    internal sealed class ProviderSmokeProgress
    {
        public string? CurrentPhase { get; private set; }
        public string? LastCompletedPhase { get; private set; }
        public string? FailurePhase { get; private set; }
        public string? FailureClass { get; private set; }
        public string? Failure { get; private set; }

        internal void Begin(string phase) => CurrentPhase = phase;

        internal void Complete(string phase)
        {
            LastCompletedPhase = phase;
            CurrentPhase = null;
        }

        internal void Fail(string phase, string failureClass, string failure)
        {
            CurrentPhase = phase;
            FailurePhase ??= phase;
            FailureClass ??= failureClass;
            Failure ??= failure;
        }

        internal void CompleteRun() => CurrentPhase = "Completed";

        internal void EndFailedRun() => CurrentPhase = FailurePhase;

        internal ProviderSmokeProgressSnapshot Snapshot() =>
            new(CurrentPhase, LastCompletedPhase, FailurePhase, FailureClass, Failure);
    }

    private sealed record ProviderSmokeReport(
        string Status,
        string? CurrentPhase,
        string? LastCompletedPhase,
        string? FailureClass,
        string? FailurePhase,
        string? Failure,
        DateTimeOffset StartedAt,
        DateTimeOffset CompletedAt,
        string OllamaVersion,
        string ModelId,
        string ModelDigest,
        string Quantization,
        string ModelManifestSha256,
        int VerifiedBlobCount,
        long VerifiedBlobBytes,
        long RequiredRamBytes,
        long RequiredVramBytes,
        string? RuntimeEndpoint,
        bool RuntimeStartedByAether,
        bool AetherPortWasFreeBeforeStart,
        bool UserOllamaInvolved,
        bool InventoryVerified,
        bool ModelResidentAfterInference,
        bool FirstTokenReceived,
        bool StreamCompleted,
        bool ExpectedAnswerRecognized,
        bool FormatFieldSent,
        int GenerateRequestCount,
        IReadOnlyDictionary<string, ProviderSmokePhase> Phases,
        ProviderSmokeResources? ResourcesBeforeLoad,
        ProviderSmokeResources? ResourcesAtFirstToken,
        ProviderSmokeResources? ResourcesAtCompletion,
        JsonElement? RunnerSnapshotAtFirstToken,
        JsonElement? RunnerSnapshotAtCompletion,
        bool? RunnerAliveAtFirstToken,
        bool? RunnerAliveAtCompletion,
        bool? RunnerListeningAtFirstToken,
        bool? RunnerListeningAtCompletion,
        string? RunnerFailureClass,
        object? ProviderErrorDiagnostic,
        object? RuntimeOutput,
        int? RuntimeOutputExitCode,
        bool? RuntimeProcessRunningAtFailure,
        bool RuntimeProcessStopped,
        bool RunnerProcessesStopped,
        bool ListenerStopped,
        bool LeaseRemoved,
        bool CleanupVerified,
        string? ResourceMeasurementFailure);

    public static async Task<int> RunAsync(string reportPath)
    {
        ValidateOutputPath(reportPath);
        if (AetherLocalAiStoreContract.IsAcceptanceMode ||
            AetherLocalAiStoreContract.AcceptanceProfilePath is not null)
            throw new InvalidOperationException("Der Phi-Benchmark darf kein isoliertes Acceptance-Profil verwenden.");

        var root = AetherLocalAiStoreContract.RootPath;
        var catalogPath = AetherLocalAiStoreContract.CatalogPath;
        if (!Directory.Exists(root) || !Directory.Exists(AetherLocalAiStoreContract.ModelStorePath) ||
            !File.Exists(catalogPath))
            throw new InvalidDataException("Der bestehende AETHER-Modellstore oder Produktkatalog fehlt.");
        EnsureNoActiveRuntimeLease(root);

        var product = AetherProductModelCatalog.Current.Models.Single(item => item.ModelId == PhiId);
        if (product.QualificationStatus != AetherModelQualificationStatus.Qualified ||
            !product.ApprovedForAutomaticSelection || product.ExpectedOllamaDigest is null)
            throw new InvalidDataException("Phi-4 Mini ist nicht als qualifiziertes Produktmodell freigegeben.");

        var catalog = AetherModelCatalog.Read(catalogPath);
        var catalogEntry = catalog.Models.SingleOrDefault(item => item.Model.Id == PhiId);
        if (catalogEntry is null || catalogEntry.Provider != FabricProviderKind.Ollama ||
            !PathEquals(catalogEntry.ModelStorePath, AetherLocalAiStoreContract.ModelStorePath) ||
            catalogEntry.Model.Digest != product.ExpectedOllamaDigest ||
            !catalogEntry.Model.Offline || !catalogEntry.Model.LicenseAccepted ||
            !catalogEntry.HardwareQualified)
            throw new InvalidDataException("Der bestehende Laufzeitkatalog stimmt nicht mit dem qualifizierten Phi-Produktmodell überein.");

        var model = catalogEntry.Model;
        var target = TargetInventory.Create("Synthetischer Phi-Golden-Case", "golden-case.invalid",
            TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var started = DateTimeOffset.UtcNow;
        var cases = CreateGoldenCases(target.Id, "phi-baseline-synthetic", started);
        ValidateGoldenCases(cases, target.Id);

        var endpoint = catalogEntry.Endpoint;
        CompatibleInferenceProvider.ValidateEndpoint(endpoint, external: false);
        var runtime = new LocalOllamaRuntime(endpoint, root, AetherOllamaExecutable.Find,
            AetherOllamaExecutable.ReadSignatureAsync);
        var runtimeDiagnostics = new FabricRunDiagnostics();
        using var bootstrap = new CompatibleInferenceProvider("aether.phi-benchmark.bootstrap",
            FabricProviderKind.Ollama, endpoint);
        FabricHardware currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
        using var scheduler = new AetherInferenceScheduler(
            new AetherResourceGovernor(() => currentHardware,
                async (_, token) => currentHardware = await ReadHardwareAsync(token).ConfigureAwait(false)),
            new AetherModelTelemetry(), maximumConcurrentRequests: 1);
        var assistant = new AetherAssistant(scheduler);
        var variantIds = new[] { "A", "B", "C", "D", "E" };
        var variantStates = variantIds.Select(id => new VariantCheckpoint(id, "NotStarted")).ToList();
        var caseStates = variantIds.SelectMany(variantId => cases.Select(goldenCase =>
            new CaseCheckpoint(variantId, goldenCase.Id, "NotStarted", "NotStarted",
                null, null, null, null, null, null, null, [], null,
                goldenCase.Intent.ToString(),
                goldenCase.Evidence.Select(item => item.Id).ToArray(),
                "NotStarted", "NotStarted"))).ToList();
        var variantReports = ImmutableArray.CreateBuilder<VariantReport>(5);
        string ollamaVersion = "";
        string? currentVariantId = null;
        string? currentCaseId = null;
        var activeCaseIndex = -1;
        var keepAlive = new AetherModelRuntimePolicy(TimeSpan.FromSeconds(catalog.KeepAliveSeconds))
            .OllamaKeepAliveValue;
        var report = new BenchmarkReport(1, Guid.NewGuid(),
            "Prior partial attempt A/performance-moderate-no-trend remains a separate historical diagnostic; this run has a new RunId and does not merge its results.",
            started, null, "Running", null, null, null, null,
            "Synthetic acceptance-only dataset; no live system facts or secrets; every evidence item is marked simulated.",
            cases.Length, model.Id, model.Digest, ollamaVersion, "NotStarted",
            $"AetherPromptRegistry.Version={AetherPromptRegistry.Version}; task=assistant-report; " +
            $"role=FastAssistant; schema=FabricFastAssistantAnswer; contextTokens=8192; maximumOutputTokens=1536; " +
            $"timeoutSeconds=60; JSON response format; stream=true; keepAlive={keepAlive}",
            AetherPromptRegistry.InstructionFor("assistant-report", CreateProductionPrompt(cases[0])),
            "Ollama options: temperature=0; seed omitted; top_p omitted; num_ctx=8192; num_predict=1536.",
            "", "", "", [], variantStates.ToImmutableArray(), [], caseStates.ToImmutableArray());

        void SaveProgress()
        {
            report = report with
            {
                CurrentVariantId = currentVariantId,
                CurrentCaseId = currentCaseId,
                OllamaVersion = ollamaVersion,
                VariantStates = variantStates.ToImmutableArray(),
                Variants = variantReports.ToImmutable(),
                Cases = caseStates.ToImmutableArray()
            };
            WriteJsonAtomically(reportPath, report);
        }

        void UpdateCase(string status, string stage, PromptTrace? trace = null,
            string? failureClass = null, string? failureDetail = null,
            string? initialValidationResult = null, string? initialValidationReason = null,
            string? rejectedClaim = null, string? repairRejectedClaim = null,
            string? repairResult = null,
            CaseResult? result = null,
            string? providerStatus = null,
            string? runtimeHealth = null)
        {
            if (activeCaseIndex < 0) return;
            var current = caseStates[activeCaseIndex];
            caseStates[activeCaseIndex] = current with
            {
                Status = status,
                Stage = stage,
                InitialValidationResult = initialValidationResult ?? current.InitialValidationResult,
                InitialValidationReason = initialValidationReason ?? current.InitialValidationReason,
                RejectedClaim = rejectedClaim ?? current.RejectedClaim,
                RepairRejectedClaim = repairRejectedClaim ?? current.RepairRejectedClaim,
                RepairResult = repairResult ?? current.RepairResult,
                FailureClass = failureClass ?? current.FailureClass,
                FailureDetail = failureDetail ?? current.FailureDetail,
                Transcripts = trace is null ? current.Transcripts : [.. current.Transcripts, trace],
                Result = result ?? current.Result,
                ProviderStatus = providerStatus ?? current.ProviderStatus,
                RuntimeHealth = runtimeHealth ?? current.RuntimeHealth
            };
            SaveProgress();
        }

        SaveProgress();
        Exception? runFailure = null;
        try
        {
            var actualEndpoint = await runtime.EnsureAvailableAsync(bootstrap, model, runtimeDiagnostics,
                CancellationToken.None).ConfigureAwait(false);
            if (runtimeDiagnostics.RuntimeStartedByAether != true ||
                runtimeDiagnostics.RuntimeStoreVerified != true ||
                runtimeDiagnostics.RuntimeProcessId is not { } runtimePid ||
                !LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, runtimePid))
                throw new InvalidDataException("Die Phi-Benchmark-Runtime besitzt keinen eindeutigen AETHER-Lease-Nachweis.");
            report = report with { RuntimeStatus = "AETHER-owned loopback runtime; model digest verified" };
            SaveProgress();

            var actualProvider = new CompatibleInferenceProvider("aether.phi-benchmark.production",
                FabricProviderKind.Ollama, actualEndpoint,
                runtimePolicy: new AetherModelRuntimePolicy(TimeSpan.FromSeconds(catalog.KeepAliveSeconds)));
            using (actualProvider)
            {
                ollamaVersion = await actualProvider.ReadOllamaVersionAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                await actualProvider.CheckModelAsync(model, CancellationToken.None).ConfigureAwait(false);
                if (await actualProvider.IsLoadedAsync(model, CancellationToken.None).ConfigureAwait(false))
                    throw new InvalidDataException("Die neu gestartete AETHER-Runtime meldet Phi bereits resident; Cold-Start-Baseline nicht sauber.");

                currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                var promptVariants = new[]
                {
                    (Id: "A", Strategy: PromptStrategy.Production,
                        Description: "Unveränderter Produktionsprompt; Temperatur 0; kein Seed."),
                    (Id: "B", Strategy: PromptStrategy.FactFirst,
                        Description: "Nur Faktenreihenfolge: Pflichtfakten vor unterstützenden Fakten."),
                    (Id: "C", Strategy: PromptStrategy.PlanFirst,
                        Description: "Nur Promptstrategie: kompakter Faktenplan vor der Antwort; kein Chain-of-Thought."),
                    (Id: "D", Strategy: PromptStrategy.Reduced,
                        Description: "Nur Kontextumfang: Pflicht- und unmittelbare Stützbelege bleiben, Hintergrundbeobachtungen entfallen.")
                };
                foreach (var variant in promptVariants)
                {
                    currentVariantId = variant.Id;
                    variantStates[Array.FindIndex(variantIds, id => id == variant.Id)] =
                        new(variant.Id, "Running");
                    SaveProgress();
                    var results = ImmutableArray.CreateBuilder<CaseResult>(cases.Length);
                    var providerFailures = 0;
                    foreach (var goldenCase in cases)
                    {
                        currentCaseId = goldenCase.Id;
                        activeCaseIndex = caseStates.FindIndex(item =>
                            item.VariantId == variant.Id && item.CaseId == goldenCase.Id);
                        UpdateCase("Running", "Started",
                            providerStatus: "Ready", runtimeHealth: "Healthy");
                        void ModelCallProgress(string stage, PromptTrace? trace, Exception? error)
                        {
                            var failureKind = error is OllamaStreamException streamError
                                ? streamError.FailureKind.ToString()
                                : error?.GetType().Name;
                            UpdateCase(error is null ? "Running" : "ProviderFailed",
                                stage, trace, failureKind, error is null ? null : DescribeFailure(error),
                                providerStatus: error is null ? "ResponseReceived" : "Failed",
                                runtimeHealth: error is null ? null : "Unverified");
                        }
                        void ValidationProgress(FabricRunDiagnostics diagnostics)
                        {
                            var validation = diagnostics.InitialValidationReason is not null ? "Rejected" :
                                diagnostics.ValidatorSucceeded == true ? "Accepted" : null;
                            var repair = diagnostics.RepairRetryStarted
                                ? diagnostics.RepairRejectedClaim is null ? "Started" : "Rejected"
                                : "NotRequired";
                            UpdateCase("Running", "Validation/Repair state updated",
                                initialValidationResult: validation,
                                initialValidationReason: diagnostics.InitialValidationReason,
                                rejectedClaim: diagnostics.InitialRejectedClaim is null
                                    ? null : JsonSerializer.Serialize(diagnostics.InitialRejectedClaim, FabricJson.Options),
                                repairRejectedClaim: diagnostics.RepairRejectedClaim is null
                                    ? null : JsonSerializer.Serialize(diagnostics.RepairRejectedClaim, FabricJson.Options),
                                repairResult: repair,
                                failureClass: diagnostics.FailureCategory,
                                failureDetail: diagnostics.ExceptionDetail);
                        }
                        CaseResult result;
                        try
                        {
                            result = await RunCaseAsync(assistant, actualProvider, model, goldenCase,
                                variant.Id, variant.Strategy, CancellationToken.None,
                                ModelCallProgress, ValidationProgress)
                                .ConfigureAwait(false);
                        }
                        catch (OllamaStreamException ex) when (
                            ex.FailureKind == OllamaStreamFailureKind.ProviderServerError)
                        {
                            await EnsureProviderModelResidentAsync(actualProvider, model).ConfigureAwait(false);
                            providerFailures++;
                            UpdateCase("ProviderFailed", "ProviderServerError; model health rechecked",
                                failureClass: ex.FailureKind.ToString(), failureDetail: DescribeFailure(ex),
                                providerStatus: "Failed", runtimeHealth: "Healthy; model resident");
                            continue;
                        }
                        currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                        results.Add(result);
                        var status = result.Fallback ? "Fallback" :
                            !result.ModelQualityAccepted ? "ModelRejected" :
                            result.RepairRequired ? "RepairPassed" : "DirectPassed";
                        UpdateCase(status, "Case completed",
                            initialValidationResult: result.InitialValidation,
                            repairResult: result.RepairResult, result: result,
                            providerStatus: result.ProviderStatus, runtimeHealth: result.RuntimeHealth);
                        Console.WriteLine($"{variant.Id}/{goldenCase.Id}: {result.AnswerSource}; " +
                            $"accepted={result.ProductAnswerAccepted}; context={result.ContextCharacters}; " +
                            $"tokens={TokenTotal(result.InitialInputTokens, result.InitialOutputTokens, result.RepairInputTokens, result.RepairOutputTokens)}");
                    }
                    variantReports.Add(SummarizeVariant(variant.Id, variant.Strategy.ToString(),
                        "temperature=0; seed=omitted; top_p=omitted; num_ctx=8192; num_predict=1536",
                        results.ToImmutable(), cases.Length, providerFailures));
                    variantStates[Array.FindIndex(variantIds, id => id == variant.Id)] =
                        new(variant.Id, "Completed");
                    currentCaseId = null;
                    activeCaseIndex = -1;
                    SaveProgress();
                }

                var bestPrompt = variantReports
                    .OrderByDescending(item => item.ModelQualityPasses)
                    .ThenByDescending(item => item.ProductAnswerPasses)
                    .ThenBy(item => item.Fallbacks)
                    .ThenBy(item => item.TotalInputTokens + item.TotalOutputTokens)
                    .First();
                var bestStrategy = Enum.Parse<PromptStrategy>(bestPrompt.PromptStrategy);
                var seededProvider = new CompatibleInferenceProvider("aether.phi-benchmark.seeded",
                    FabricProviderKind.Ollama, actualEndpoint,
                    runtimePolicy: new AetherModelRuntimePolicy(TimeSpan.FromSeconds(catalog.KeepAliveSeconds)),
                    samplingSeed: Seed);
                using (seededProvider)
                {
                    var results = ImmutableArray.CreateBuilder<CaseResult>(cases.Length);
                    var providerFailures = 0;
                    foreach (var goldenCase in cases)
                    {
                        currentVariantId = "E";
                        currentCaseId = goldenCase.Id;
                        activeCaseIndex = caseStates.FindIndex(item =>
                            item.VariantId == "E" && item.CaseId == goldenCase.Id);
                        variantStates[Array.FindIndex(variantIds, id => id == "E")] =
                            new("E", "Running");
                        UpdateCase("Running", "Started",
                            providerStatus: "Ready", runtimeHealth: "Healthy");
                        void SeededModelCallProgress(string stage, PromptTrace? trace, Exception? error)
                        {
                            var failureKind = error is OllamaStreamException streamError
                                ? streamError.FailureKind.ToString()
                                : error?.GetType().Name;
                            UpdateCase(error is null ? "Running" : "ProviderFailed",
                                stage, trace, failureKind, error is null ? null : DescribeFailure(error),
                                providerStatus: error is null ? "ResponseReceived" : "Failed",
                                runtimeHealth: error is null ? null : "Unverified");
                        }
                        void SeededValidationProgress(FabricRunDiagnostics diagnostics)
                        {
                            var validation = diagnostics.InitialValidationReason is not null ? "Rejected" :
                                diagnostics.ValidatorSucceeded == true ? "Accepted" : null;
                            var repair = diagnostics.RepairRetryStarted
                                ? diagnostics.RepairRejectedClaim is null ? "Started" : "Rejected"
                                : "NotRequired";
                            UpdateCase("Running", "Validation/Repair state updated",
                                initialValidationResult: validation,
                                initialValidationReason: diagnostics.InitialValidationReason,
                                rejectedClaim: diagnostics.InitialRejectedClaim is null
                                    ? null : JsonSerializer.Serialize(diagnostics.InitialRejectedClaim, FabricJson.Options),
                                repairRejectedClaim: diagnostics.RepairRejectedClaim is null
                                    ? null : JsonSerializer.Serialize(diagnostics.RepairRejectedClaim, FabricJson.Options),
                                repairResult: repair,
                                failureClass: diagnostics.FailureCategory,
                                failureDetail: diagnostics.ExceptionDetail);
                        }
                        CaseResult result;
                        try
                        {
                            result = await RunCaseAsync(assistant, seededProvider, model, goldenCase,
                                "E", bestStrategy, CancellationToken.None,
                                SeededModelCallProgress, SeededValidationProgress)
                                .ConfigureAwait(false);
                        }
                        catch (OllamaStreamException ex) when (
                            ex.FailureKind == OllamaStreamFailureKind.ProviderServerError)
                        {
                            await EnsureProviderModelResidentAsync(seededProvider, model).ConfigureAwait(false);
                            providerFailures++;
                            UpdateCase("ProviderFailed", "ProviderServerError; model health rechecked",
                                failureClass: ex.FailureKind.ToString(), failureDetail: DescribeFailure(ex),
                                providerStatus: "Failed", runtimeHealth: "Healthy; model resident");
                            continue;
                        }
                        currentHardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                        results.Add(result);
                        var status = result.Fallback ? "Fallback" :
                            !result.ModelQualityAccepted ? "ModelRejected" :
                            result.RepairRequired ? "RepairPassed" : "DirectPassed";
                        UpdateCase(status, "Case completed",
                            initialValidationResult: result.InitialValidation,
                            repairResult: result.RepairResult, result: result,
                            providerStatus: result.ProviderStatus, runtimeHealth: result.RuntimeHealth);
                        Console.WriteLine($"E/{goldenCase.Id}: {result.AnswerSource}; " +
                            $"accepted={result.ProductAnswerAccepted}; context={result.ContextCharacters}; " +
                            $"tokens={TokenTotal(result.InitialInputTokens, result.InitialOutputTokens, result.RepairInputTokens, result.RepairOutputTokens)}");
                    }
                    variantReports.Add(SummarizeVariant("E", bestPrompt.PromptStrategy,
                        $"temperature=0; seed={Seed}; top_p=omitted; num_ctx=8192; num_predict=1536",
                        results.ToImmutable(), cases.Length, providerFailures));
                    variantStates[Array.FindIndex(variantIds, id => id == "E")] =
                        new("E", "Completed");
                    currentCaseId = null;
                    currentVariantId = null;
                    activeCaseIndex = -1;
                    SaveProgress();
                }

            }
        }
        catch (Exception ex)
        {
            runFailure = ex;
            var status = ex switch
            {
                OllamaStreamException or HttpRequestException => "AbortedProvider",
                UnauthorizedAccessException or System.Security.SecurityException => "AbortedSecurity",
                OperationCanceledException => "Cancelled",
                _ => "AbortedInfrastructure"
            };
            var caseStatus = ex switch
            {
                OllamaStreamException or HttpRequestException => "ProviderFailed",
                UnauthorizedAccessException or System.Security.SecurityException => "RuntimeFailed",
                OperationCanceledException => "Cancelled",
                _ => "RuntimeFailed"
            };
            UpdateCase(caseStatus, "Run aborted", failureClass: ex is OllamaStreamException streamError
                    ? streamError.FailureKind.ToString()
                    : ex.GetType().Name,
                failureDetail: DescribeFailure(ex),
                providerStatus: "Failed", runtimeHealth: "Unavailable");
            report = report with
            {
                Status = status,
                FailureClass = ex is OllamaStreamException classified
                    ? classified.FailureKind.ToString()
                    : ex.GetType().Name,
                FailureDetail = DescribeFailure(ex)
            };
            SaveProgress();
            Console.Error.WriteLine($"{status}: {report.FailureClass}: {report.FailureDetail}");
        }
        finally
        {
            try
            {
                await LocalOllamaRuntime.StopOwnedAsync(runtimeDiagnostics).ConfigureAwait(false);
                report = report with
                {
                    RuntimeStatus = "AETHER-owned loopback runtime; model digest verified; cleanup completed"
                };
            }
            catch (Exception cleanupError)
            {
                if (runFailure is null)
                {
                    runFailure = cleanupError;
                    report = report with
                    {
                        Status = "AbortedInfrastructure",
                        FailureClass = "CleanupFailure",
                        FailureDetail = DescribeFailure(cleanupError)
                    };
                }
                else
                {
                    report = report with
                    {
                        FailureDetail = $"{report.FailureDetail}; cleanup failure: {DescribeFailure(cleanupError)}"
                    };
                }
            }
            report = report with { CompletedAt = DateTimeOffset.UtcNow };
            SaveProgress();
        }

        if (runFailure is not null) return 1;

        var variants = variantReports.ToImmutable();
        var bestPromptResult = variants.Where(item => item.Id is "A" or "B" or "C" or "D")
            .OrderByDescending(item => item.ModelQualityPasses)
            .ThenByDescending(item => item.ProductAnswerPasses)
            .ThenBy(item => item.Fallbacks)
            .ThenBy(item => item.TotalInputTokens + item.TotalOutputTokens)
            .First();
        var best = variants
            .OrderByDescending(item => item.ModelQualityPasses)
            .ThenByDescending(item => item.ProductAnswerPasses)
            .ThenBy(item => item.Fallbacks)
            .ThenBy(item => item.TotalInputTokens + item.TotalOutputTokens)
            .First();
        var baseline = variants.Single(item => item.Id == "A");
        var recurrentIntents = caseStates
            .Where(item => item.VariantId is "A" or "B" or "C" or "D")
            .Select(item => item.Result).Where(item => item is not null).Select(item => item!)
            .Where(item => !item.ModelQualityAccepted)
            .GroupBy(item => item.Intent, StringComparer.Ordinal)
            .Where(group => group.Select(item => item.CaseId).Distinct(StringComparer.Ordinal).Count() >= 2)
            .Select(group => group.Key).Order(StringComparer.Ordinal).ToImmutableArray();
        string decision;
        string rationale;
        if (variants.Any(item => item.ProviderFailures > 0))
        {
            decision = "MODEL COMPARISON REQUIRED";
            rationale = "Mindestens ein ProviderServerError wurde als ProviderFailed protokolliert; der Lauf wurde nur nach erfolgreicher Runtime-/Modellprüfung fortgesetzt, daher keine Modellentscheidung.";
        }
        else
        {
            decision = Decide(baseline, best, recurrentIntents, out rationale);
        }
        report = report with
        {
            Status = "Completed",
            FailureClass = null,
            FailureDetail = null,
            BestPromptVariant = bestPromptResult.Id,
            Decision = decision,
            DecisionRationale = rationale,
            RecurrentFailureIntents = recurrentIntents,
            Variants = variants
        };
        SaveProgress();
        Console.WriteLine($"Report: {reportPath}");
        Console.WriteLine($"Decision: {decision} — {rationale}");
        return 0;
    }

    public static async Task<int> RunProviderSmokeAsync()
    {
        var startedAt = DateTimeOffset.UtcNow;
        var phases = new Dictionary<string, ProviderSmokePhase>(StringComparer.Ordinal);
        var progress = new ProviderSmokeProgress();
        progress.Begin("Preflight");
        ProviderSmokePreflight preflight;
        try
        {
            preflight = await PrepareProviderSmokeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ProviderSmokePreflightException or
            InvalidOperationException or InvalidDataException or
            IOException or UnauthorizedAccessException or Win32Exception or TimeoutException)
        {
            var preflightStatus = ClassifyProviderSmokePreflightFailure(ex);
            progress.Fail("Preflight", preflightStatus, DescribeFailure(ex));
            var preflightProgressSnapshot = progress.Snapshot();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = preflightStatus,
                failureClass = preflightStatus,
                failure = DescribeFailure(ex),
                preflightProgressSnapshot.CurrentPhase,
                preflightProgressSnapshot.LastCompletedPhase,
                preflightProgressSnapshot.FailurePhase,
                startedAt,
                completedAt = DateTimeOffset.UtcNow,
                runtimeStartedByAether = false,
                resourcesBeforeLoad = (ex as ProviderSmokePreflightException)?.Resources,
                phases,
                cleanupRequired = false
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 1;
        }

        progress.Complete("Preflight");
        progress.Begin("RuntimeStart");
        var product = preflight.Product;
        var entry = preflight.Entry;
        var root = AetherLocalAiStoreContract.RootPath;
        var endpoint = entry.Endpoint;
        var runtime = new LocalOllamaRuntime(endpoint, root, AetherOllamaExecutable.Find,
            AetherOllamaExecutable.ReadSignatureAsync, captureProcessOutput: true,
            enableDebugLogging: true);
        var diagnostics = new FabricRunDiagnostics();
        using var bootstrap = new CompatibleInferenceProvider("aether.phi-provider-smoke.bootstrap",
            FabricProviderKind.Ollama, endpoint);
        using var provider = new CompatibleInferenceProvider("aether.phi-provider-smoke",
            FabricProviderKind.Ollama, endpoint,
            runtimePolicy: new AetherModelRuntimePolicy(TimeSpan.FromSeconds(
                AetherModelCatalog.Read(AetherLocalAiStoreContract.CatalogPath).KeepAliveSeconds)));
        var resourceGate = new SemaphoreSlim(1, 1);
        var metrics = new NativeMetrics();
        Uri? actualEndpoint = null;
        int? runtimeProcessId = null;
        string? ollamaVersion = null;
        string? failure = null;
        string? failureClass = null;
        string? runnerFailureClass = null;
        Exception? providerFailure = null;
        FabricResponse? response = null;
        ProviderSmokeResources? resourcesAtFirstToken = null;
        ProviderSmokeResources? resourcesAtCompletion = null;
        RuntimeSnapshotCapture? runnerSnapshotAtFirstToken = null;
        RuntimeSnapshotCapture? runnerSnapshotAtCompletion = null;
        Task<ProviderSmokeResources>? firstTokenResourcesTask = null;
        Task<ProviderSmokeResources>? completionResourcesTask = null;
        Task<RuntimeSnapshotCapture>? firstTokenRunnerTask = null;
        Task<RuntimeSnapshotCapture>? completionRunnerTask = null;
        var inferenceStartedAt = (DateTimeOffset?)null;
        var firstTokenAt = (DateTimeOffset?)null;
        var completedAt = (DateTimeOffset?)null;
        var generateRequestCount = 0;
        var inventoryVerified = false;
        var modelResidentBeforeInference = false;
        var modelResidentAfterInference = false;
        var expectedAnswerRecognized = false;
        var formatFieldSent = false;
        LocalOllamaRuntimeOutput? runtimeOutputAtFailure = null;
        LocalOllamaRuntimeOutput? runtimeOutput = null;
        int? runtimeExitCodeAtFailure = null;
        bool? runtimeProcessRunningAtFailure = null;
        string? resourceMeasurementFailure = null;

        void SetInstant(string name, DateTimeOffset at, string result, string? evidence = null) =>
            phases[name] = new(at, at, 0, result, evidence);
        void SetFromTiming(string name, FabricPhaseTiming timing) =>
            phases[name] = new(timing.StartedAt, timing.CompletedAt,
                timing.DurationMilliseconds, timing.Result);

        try
        {
            actualEndpoint = await runtime.EnsureAvailableAsync(bootstrap, entry.Model, diagnostics,
                CancellationToken.None).ConfigureAwait(false);
            SetFromTiming("RuntimeStartRequested", diagnostics.RuntimeStartRequested);
            SetFromTiming("RuntimeProcessStarted", diagnostics.RuntimeProcessStarted);
            SetFromTiming("ListenerReady", diagnostics.ListenerReady);
            if (actualEndpoint != endpoint ||
                diagnostics.RuntimeStartedByAether != true ||
                diagnostics.RuntimeStoreVerified != true ||
                diagnostics.RuntimeProcessId is not { } pid ||
                !LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, pid))
                throw new InvalidDataException("Der Smoke besitzt keinen AETHER-eigenen Listener am qualifizierten Endpunkt.");
            runtimeProcessId = pid;
            progress.Complete("RuntimeStart");

            progress.Begin("OllamaVersion");
            ollamaVersion = await provider.ReadOllamaVersionAsync(CancellationToken.None)
                .ConfigureAwait(false);
            progress.Complete("OllamaVersion");

            progress.Begin("ModelResidentBeforeInference");
            var residentCheckStarted = DateTimeOffset.UtcNow;
            modelResidentBeforeInference = await provider.IsLoadedAsync(entry.Model, CancellationToken.None)
                .ConfigureAwait(false);
            var residentCheckEnded = DateTimeOffset.UtcNow;
            phases["ModelResidentBeforeInference"] = FabricPhaseTimingRecord(
                residentCheckStarted, residentCheckEnded,
                modelResidentBeforeInference ? "AlreadyResident" : "NotResident");
            if (modelResidentBeforeInference)
                throw new InvalidDataException("Das Modell war vor dem einzigen Smoke-Request bereits resident.");
            progress.Complete("ModelResidentBeforeInference");

            progress.Begin("Inventory");
            var inventoryStartedAt = DateTimeOffset.UtcNow;
            await provider.CheckModelAsync(entry.Model, CancellationToken.None).ConfigureAwait(false);
            if (provider.LastInventory is not { Reachable: true, Found: true } inventory ||
                !string.Equals(inventory.ActualDigest, entry.Model.Digest,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Das Ollama-Inventar bestätigt das freigegebene Modell-Digest nicht.");
            inventoryVerified = true;
            SetInstant("InventoryVerified", DateTimeOffset.UtcNow, "Passed",
                "GET /api/tags; Modell-ID und Digest bestätigt");
            phases["InventoryCheck"] = FabricPhaseTimingRecord(inventoryStartedAt,
                DateTimeOffset.UtcNow, "Passed");
            progress.Complete("Inventory");

            const string minimalPrompt = "Antworte ausschließlich mit dem Wort AETHER.";
            const string minimalSystemInstruction = "Gib eine kurze Textantwort. Verwende keine Werkzeuge.";
            const int contextTokens = 512;
            const int maximumOutputTokens = 8;
            var request = new FabricRequest(1, Guid.NewGuid(), "provider-smoke", "de",
                minimalPrompt, PlatformJson.TextHash("aether-minimal-provider-smoke/v1\n" + minimalPrompt),
                entry.Model.Id, contextTokens, maximumOutputTokens, 60, DataClassification.Normal)
            {
                ObserveInferenceMilestone = (milestone, at) =>
                {
                    if (milestone == FabricInferenceMilestone.RequestSent)
                    {
                        generateRequestCount++;
                        inferenceStartedAt = at;
                        SetInstant("InferenceRequestSent", at, "Sent");
                        phases["ModelLoadRequested"] = new(at, null, null,
                            "GenerateRequestMayLoadModel", "no separate load request");
                    }
                    else if (milestone == FabricInferenceMilestone.FirstTokenReceived)
                    {
                        firstTokenAt = at;
                        SetInstant("FirstTokenReceived", at, "Passed");
                        if (progress.CurrentPhase == "ModelLoad")
                        {
                            progress.Complete("ModelLoad");
                            progress.Complete("Tokenize");
                            progress.Begin("StreamCompletion");
                        }
                        if (inferenceStartedAt is { } sentAt)
                            phases["TokenizePhaseReached"] = FabricPhaseTimingRecord(
                                sentAt, at, "InferredFromFirstToken",
                                "Tokenizer is an internal Ollama phase; not separately called");
                        firstTokenResourcesTask = CaptureSmokeResourcesAsync(metrics, resourceGate,
                            CancellationToken.None);
                        if (runtimeProcessId is { } currentPid)
                            firstTokenRunnerTask = CaptureRuntimeProcessSnapshotAsync(currentPid,
                                actualEndpoint!.Port, null);
                    }
                    else if (milestone == FabricInferenceMilestone.LastTokenReceived)
                    {
                        SetInstant("LastTokenReceived", at, "Passed");
                    }
                    else if (milestone == FabricInferenceMilestone.Completed)
                    {
                        completedAt = at;
                        SetInstant("InferenceCompleted", at, "Passed");
                        progress.Complete("StreamCompletion");
                        completionResourcesTask = CaptureSmokeResourcesAsync(metrics, resourceGate,
                            CancellationToken.None);
                        if (runtimeProcessId is { } currentPid)
                            completionRunnerTask = CaptureRuntimeProcessSnapshotAsync(currentPid,
                                actualEndpoint!.Port, null);
                    }
                }
            };

            progress.Begin("ModelLoad");
            response = await provider.InferDiagnosticAsync(entry.Model, request,
                minimalSystemInstruction, OllamaDiagnosticFormatMode.None, CancellationToken.None,
                inventoryAlreadyVerified: true).ConfigureAwait(false);
            if (firstTokenResourcesTask is not null)
                resourcesAtFirstToken = await firstTokenResourcesTask.ConfigureAwait(false);
            if (completionResourcesTask is not null)
                resourcesAtCompletion = await completionResourcesTask.ConfigureAwait(false);
            if (firstTokenRunnerTask is not null)
                runnerSnapshotAtFirstToken = await firstTokenRunnerTask.ConfigureAwait(false);
            if (completionRunnerTask is not null)
                runnerSnapshotAtCompletion = await completionRunnerTask.ConfigureAwait(false);

            var requestDiagnostic = provider.LastInferenceRequestDiagnostic;
            formatFieldSent = requestDiagnostic?.FormatSha256 is not null ||
                requestDiagnostic?.FormatMode != nameof(OllamaDiagnosticFormatMode.None);
            if (generateRequestCount != 1 || formatFieldSent)
                throw new InvalidDataException("Der Smoke hat nicht genau einen formatfreien Generate-Request gesendet.");

            progress.Begin("ModelResidentAfterInference");
            var residentAfterStarted = DateTimeOffset.UtcNow;
            modelResidentAfterInference = await provider.IsLoadedAsync(entry.Model,
                CancellationToken.None).ConfigureAwait(false);
            phases["ModelResidentAfterInference"] = FabricPhaseTimingRecord(residentAfterStarted,
                DateTimeOffset.UtcNow, modelResidentAfterInference ? "Resident" : "NotResident");

            expectedAnswerRecognized = response.ModelId == entry.Model.Id &&
                response.Json.Length is > 0 and <= 128 &&
                response.Json.Contains("AETHER", StringComparison.OrdinalIgnoreCase);
            if (!inventoryVerified || !modelResidentAfterInference ||
                response.ModelId != entry.Model.Id || response.FirstTokenSeconds is null ||
                firstTokenAt is null || completedAt is null || !expectedAnswerRecognized)
                throw new InvalidDataException("Der minimale Provider-Stream verfehlte Modell-, Token-, Resident- oder Abschlussnachweis.");
            progress.Complete("ModelResidentAfterInference");
        }
        catch (Exception ex)
        {
            providerFailure = ex;
            failure = DescribeFailure(ex);
            try
            {
                resourcesAtCompletion ??= await CaptureSmokeResourcesAsync(metrics, resourceGate,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception resourceError) when (resourceError is IOException or Win32Exception or
                InvalidDataException or TimeoutException)
            {
                resourceMeasurementFailure = resourceError.GetType().Name;
            }
            if (runtimeProcessId is { } failedPid)
            {
                var failureRunnerPort = ReadRunnerPort(ex);
                var failureSnapshot = await CaptureRuntimeProcessSnapshotAsync(failedPid,
                    actualEndpoint?.Port ?? endpoint.Port, failureRunnerPort).ConfigureAwait(false);
                if (runnerSnapshotAtCompletion is null) runnerSnapshotAtCompletion = failureSnapshot;
                runtimeOutputAtFailure = await runtime.ReadCapturedOutputAsync().ConfigureAwait(false);
                try
                {
                    using var process = Process.GetProcessById(failedPid);
                    runtimeProcessRunningAtFailure = !process.HasExited;
                    if (process.HasExited) runtimeExitCodeAtFailure = process.ExitCode;
                }
                catch (ArgumentException)
                {
                    runtimeProcessRunningAtFailure = false;
                }
                runnerFailureClass = ClassifyRunnerFailure(ex, failureSnapshot.Snapshot,
                    runtimeOutputAtFailure, null,
                    ReadRunnerPort(ex) ?? ReadRunnerPort(failureSnapshot.Snapshot));
            }
            failureClass = ClassifyProviderSmokeFailure(ex, runnerFailureClass, progress.CurrentPhase);
            var failurePhase = ResolveProviderSmokeFailurePhase(ex, failureClass,
                progress.CurrentPhase);
            progress.Fail(failurePhase, failureClass, failure);
            phases["Failure"] = ProviderSmokePhaseAt(DateTimeOffset.UtcNow, failureClass, failurePhase);
        }
        finally
        {
            progress.Begin("RuntimeCleanup");
            try
            {
                await LocalOllamaRuntime.StopOwnedAsync(diagnostics).ConfigureAwait(false);
                progress.Complete("RuntimeCleanup");
            }
            catch (Exception cleanupError)
            {
                failure = failure is null
                    ? $"CleanupFailure: {DescribeFailure(cleanupError)}"
                    : $"{failure}; CleanupFailure: {DescribeFailure(cleanupError)}";
                failureClass ??= "UnknownInfrastructureFailure";
                progress.Fail("RuntimeCleanup", failureClass,
                    failure);
            }
            runtimeOutput = await runtime.ReadCapturedOutputAsync().ConfigureAwait(false);
            SetFromTiming("RuntimeCleanup", diagnostics.RuntimeCleanup);
        }

        if (firstTokenResourcesTask is not null && resourcesAtFirstToken is null)
            resourcesAtFirstToken = await firstTokenResourcesTask.ConfigureAwait(false);
        if (completionResourcesTask is not null && resourcesAtCompletion is null)
            resourcesAtCompletion = await completionResourcesTask.ConfigureAwait(false);
        if (firstTokenRunnerTask is not null && runnerSnapshotAtFirstToken is null)
            runnerSnapshotAtFirstToken = await firstTokenRunnerTask.ConfigureAwait(false);
        if (completionRunnerTask is not null && runnerSnapshotAtCompletion is null)
            runnerSnapshotAtCompletion = await completionRunnerTask.ConfigureAwait(false);

        var leasePath = Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName);
        var listenerStopped = actualEndpoint is null || runtimeProcessId is null ||
            !LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, runtimeProcessId.Value);
        var runtimeProcessStopped = IsProcessStopped(runtimeProcessId);
        var runnerProcessIds = ReadRunnerProcessIds(runnerSnapshotAtFirstToken?.Snapshot)
            .Concat(ReadRunnerProcessIds(runnerSnapshotAtCompletion?.Snapshot))
            .Distinct().ToArray();
        var runnerProcessesStopped = runnerProcessIds.All(pid => IsProcessStopped(pid));
        var leaseRemoved = !File.Exists(leasePath);
        var cleanupVerified = listenerStopped && runtimeProcessStopped &&
            runnerProcessesStopped && leaseRemoved && diagnostics.RuntimeCleanup.Result is "Stopped" or "NotOwned";
        if (!cleanupVerified)
        {
            failure ??= "AETHER-Laufzeit, Runner, Listener oder Lease wurden nicht vollständig bereinigt.";
            failureClass ??= "UnknownInfrastructureFailure";
            progress.Fail("RuntimeCleanup", failureClass, failure);
        }

        var successfulRunnerSnapshot = runnerSnapshotAtCompletion?.Snapshot;
        var firstRunnerSnapshot = runnerSnapshotAtFirstToken?.Snapshot;
        var runnerPortAtFirstToken = ReadRunnerPort(firstRunnerSnapshot);
        var runnerPortAtCompletion = ReadRunnerPort(successfulRunnerSnapshot);
        var runnerAliveAtFirstToken = IsRunnerAliveAtSnapshot(firstRunnerSnapshot, firstTokenAt);
        var runnerAliveAtCompletion = IsRunnerAliveAtSnapshot(successfulRunnerSnapshot, completedAt);
        var runnerListeningAtFirstToken = runnerPortAtFirstToken is { } firstRunnerPort &&
            firstRunnerSnapshot is { } firstSnapshot &&
            HasRunnerListener(firstSnapshot, firstRunnerPort);
        var runnerListeningAtCompletion = runnerPortAtCompletion is { } runnerPort &&
            successfulRunnerSnapshot is { } snapshot && HasRunnerListener(snapshot, runnerPort);
        if (failure is null && (runnerProcessIds.Length == 0 ||
            runnerAliveAtFirstToken != true || runnerAliveAtCompletion != true ||
            runnerListeningAtFirstToken != true || runnerListeningAtCompletion != true))
        {
            failure = "Runnerprozess, Laufzustand oder dynamischer Portbesitz wurde nicht an beiden Streaming-Meilensteinen bestätigt.";
            failureClass = "UnknownInfrastructureFailure";
            progress.Fail("RuntimeVerification", failureClass, failure);
        }

        var status = GetProviderSmokeStatus(failureClass, failure, cleanupVerified);
        if (failure is null && cleanupVerified)
            progress.CompleteRun();
        else
            progress.EndFailedRun();
        var progressSnapshot = progress.Snapshot();
        var finalAt = DateTimeOffset.UtcNow;
        SetFromTiming("RuntimeStartRequested", diagnostics.RuntimeStartRequested);
        SetFromTiming("RuntimeProcessStarted", diagnostics.RuntimeProcessStarted);
        SetFromTiming("ListenerReady", diagnostics.ListenerReady);
        if (inferenceStartedAt is { } inferenceAt && completedAt is { } inferenceComplete)
        {
            var measured = response?.LoadSeconds;
            if (measured is { } loadSeconds && loadSeconds >= 0)
            {
                var loadEnd = inferenceAt.AddSeconds(loadSeconds);
                phases["ModelLoadRequested"] = new(inferenceAt, loadEnd,
                    loadSeconds * 1000, "OllamaReportedDuration",
                    "duration comes from final stream metrics; request-time start is approximate");
            }
            phases["Generation"] = FabricPhaseTimingRecord(inferenceAt, inferenceComplete,
                "Completed");
        }
        if (firstRunnerSnapshot is { } firstTokenSnapshot)
            SetRunnerPhases(phases, firstTokenSnapshot, firstTokenAt, "FirstToken");
        if (successfulRunnerSnapshot is { } finalSnapshot)
            SetRunnerPhases(phases, finalSnapshot, completedAt, "Completion");

        var report = new ProviderSmokeReport(
            status, progressSnapshot.CurrentPhase, progressSnapshot.LastCompletedPhase,
            progressSnapshot.FailureClass, progressSnapshot.FailurePhase, failure,
            startedAt, finalAt,
            ollamaVersion ?? "Unavailable", entry.Model.Id, entry.Model.Digest,
            entry.Model.Quantization, preflight.ManifestSha256, preflight.VerifiedBlobCount,
            preflight.VerifiedBlobBytes, entry.Model.RequiredRamBytes,
            entry.Model.RequiredVramBytes, actualEndpoint?.GetLeftPart(UriPartial.Authority),
            diagnostics.RuntimeStartedByAether == true, true, false, inventoryVerified,
            modelResidentAfterInference, firstTokenAt is not null, completedAt is not null,
            expectedAnswerRecognized, formatFieldSent, generateRequestCount, phases,
            preflight.Resources, resourcesAtFirstToken, resourcesAtCompletion,
            runnerSnapshotAtFirstToken?.Snapshot, runnerSnapshotAtCompletion?.Snapshot,
            runnerAliveAtFirstToken, runnerAliveAtCompletion,
            runnerListeningAtFirstToken, runnerListeningAtCompletion,
            runnerFailureClass,
            providerFailure is null ? null : DescribeProviderFailureDiagnostic(providerFailure),
            runtimeOutput is null ? null : SummarizeRuntimeOutput(runtimeOutput),
            diagnostics.RuntimeProcessExitCode ?? runtimeExitCodeAtFailure,
            runtimeProcessRunningAtFailure, runtimeProcessStopped, runnerProcessesStopped,
            listenerStopped, leaseRemoved,
            cleanupVerified, resourceMeasurementFailure);
        Console.WriteLine(JsonSerializer.Serialize(report,
            new JsonSerializerOptions { WriteIndented = true }));
        return status == "PROVIDER SMOKE QUALIFIED" ? 0 : 1;
    }

    private static async Task<ProviderSmokePreflight> PrepareProviderSmokeAsync(
        CancellationToken token)
    {
        if (AetherLocalAiStoreContract.IsAcceptanceMode ||
            AetherLocalAiStoreContract.AcceptanceProfilePath is not null)
            throw new ProviderSmokePreflightException("PROVIDER ROOT CAUSE UNRESOLVED",
                "Der Live-Provider-Smoke darf kein isoliertes Acceptance-Profil verwenden.");

        var root = AetherLocalAiStoreContract.RootPath;
        var modelStore = AetherLocalAiStoreContract.ModelStorePath;
        var catalogPath = AetherLocalAiStoreContract.CatalogPath;
        if (!Directory.Exists(root) || !Directory.Exists(modelStore) || !File.Exists(catalogPath))
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "AETHER-Modellstore, Modellverzeichnis oder Produktkatalog fehlt.");
        EnsureNoActiveRuntimeLease(root);

        var product = AetherProductModelCatalog.Current.Models.SingleOrDefault(
            item => item.ModelId == PhiId);
        if (product is null || product.QualificationStatus != AetherModelQualificationStatus.Qualified ||
            !product.ApprovedForAutomaticSelection || product.ExpectedOllamaDigest is null)
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Phi-4 Mini ist nicht als qualifiziertes Produktmodell freigegeben.");

        var catalog = AetherModelCatalog.Read(catalogPath);
        var entry = catalog.Models.SingleOrDefault(item => item.Model.Id == PhiId);
        var expectedEndpoint = new Uri("http://" + AetherLocalAiStoreContract.Host + "/");
        if (entry is null || entry.Provider != FabricProviderKind.Ollama ||
            !PathEquals(entry.ModelStorePath, modelStore) ||
            !entry.Endpoint.Equals(expectedEndpoint) ||
            entry.Model.Digest != product.ExpectedOllamaDigest ||
            !entry.Model.Offline || !entry.Model.LicenseAccepted || !entry.HardwareQualified)
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Der Phi-Katalog stimmt nicht mit Modell, Digest, Storeownership oder AETHER-Endpunkt überein.");

        CompatibleInferenceProvider.ValidateEndpoint(entry.Endpoint, external: false);
        EnsureEndpointPortFree(entry.Endpoint);
        ValidateAetherStoreOwnership(root, modelStore, entry.Model);
        var store = VerifyModelStoreFiles(product, modelStore);

        using var resourceGate = new SemaphoreSlim(1, 1);
        var resources = await CaptureSmokeResourcesAsync(new NativeMetrics(), resourceGate, token)
            .ConfigureAwait(false);
        if (resources.FreeRamBytes is not { } availableRam)
            throw new ProviderSmokePreflightException("RUNTIME RESOURCE BLOCKED",
                "Verfügbarer RAM konnte vor dem Modellstart nicht gemessen werden.",
                resources: resources);
        if (availableRam < entry.Model.RequiredRamBytes)
            throw new ProviderSmokePreflightException("RUNTIME RESOURCE BLOCKED",
                $"Verfügbarer RAM ({availableRam} Bytes) liegt unter dem Modellminimum ({entry.Model.RequiredRamBytes} Bytes).",
                resources: resources);
        if (resources.FreeVramBytes is { } availableVram &&
            availableVram < entry.Model.RequiredVramBytes)
            throw new ProviderSmokePreflightException("RUNTIME RESOURCE BLOCKED",
                $"Verfügbarer VRAM ({availableVram} Bytes) liegt unter dem Modellminimum ({entry.Model.RequiredVramBytes} Bytes).",
                resources: resources);

        return new(product, entry, resources, store.ManifestSha256,
            store.VerifiedBlobCount, store.VerifiedBlobBytes);
    }

    private static void EnsureEndpointPortFree(Uri endpoint)
    {
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Where(item => item.Port == endpoint.Port).ToArray();
        if (listeners.Length > 0)
            throw new ProviderSmokePreflightException("PROVIDER ROOT CAUSE UNRESOLVED",
                $"AETHER-Port {endpoint.Port} ist bereits belegt; kein Prozess wird beendet oder kontaktiert.");
    }

    private static void ValidateAetherStoreOwnership(string root, string modelStore, FabricModel model)
    {
        var ownerPath = Path.Combine(root, AetherLocalAiStoreContract.OwnershipFileName);
        EnsureNoReparsePoints(ownerPath);
        if (!File.Exists(ownerPath) || new FileInfo(ownerPath).Length is <= 0 or > 65536)
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "AETHER-Storeownership-Datei fehlt oder überschreitet das Größenlimit.");
        using var document = JsonDocument.Parse(File.ReadAllBytes(ownerPath),
            new JsonDocumentOptions { MaxDepth = 8 });
        var owner = document.RootElement;
        var ownsModel = owner.ValueKind == JsonValueKind.Object &&
            owner.TryGetProperty("schema", out var schema) && schema.TryGetInt32(out var schemaValue) &&
            schemaValue == 1 &&
            owner.TryGetProperty("modelStorePath", out var pathValue) &&
            pathValue.ValueKind == JsonValueKind.String &&
            PathEquals(pathValue.GetString()!, modelStore) &&
            owner.TryGetProperty("models", out var models) &&
            models.ValueKind == JsonValueKind.Array &&
            models.EnumerateArray().Any(item =>
                item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("modelId", out var modelId) &&
                modelId.ValueKind == JsonValueKind.String && modelId.GetString() == model.Id &&
                item.TryGetProperty("digest", out var digest) &&
                digest.ValueKind == JsonValueKind.String &&
                string.Equals(digest.GetString(), model.Digest, StringComparison.OrdinalIgnoreCase));
        if (!ownsModel)
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "AETHER-Storeownership bestätigt Modell-ID und Digest nicht.");
    }

    private static (string ManifestSha256, int VerifiedBlobCount, long VerifiedBlobBytes)
        VerifyModelStoreFiles(AetherProductModel product, string modelStore)
    {
        var source = product.DownloadSource ??
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Der qualifizierte Modellkatalog enthält keine Ollama-Manifestquelle.");
        var segments = source.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var manifestIndex = Array.IndexOf(segments, "manifests");
        if (!source.Host.Equals("registry.ollama.ai", StringComparison.OrdinalIgnoreCase) ||
            segments.Length < 5 || segments[0] != "v2" ||
            manifestIndex != segments.Length - 2)
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Die Modell-Manifestquelle besitzt keinen unterstützten Ollama-Pfad.");
        var modelName = Path.Combine(segments[1..^2]);
        var manifestPaths = new[]
        {
            Path.Combine(modelStore, "manifests-v2", "ollama.com", modelName, segments[^1]),
            Path.Combine(modelStore, "manifests", "registry.ollama.ai", modelName, segments[^1])
        };
        var expectedManifestDigest = NormalizeSha256(product.ExpectedOllamaDigest);
        string? selectedManifest = null;
        byte[]? manifestBytes = null;
        foreach (var path in manifestPaths)
        {
            if (!File.Exists(path)) continue;
            EnsureNoReparsePoints(path);
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > AetherModelCatalog.MaximumCatalogBytes)
                continue;
            var candidate = File.ReadAllBytes(path);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(candidate));
            if (!digest.Equals(expectedManifestDigest, StringComparison.OrdinalIgnoreCase)) continue;
            selectedManifest = path;
            manifestBytes = candidate;
            break;
        }
        if (selectedManifest is null || manifestBytes is null)
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Kein lokales Modellmanifest stimmt mit dem qualifizierten Digest überein.");

        EnsureNoReparsePoints(selectedManifest);
        using var manifest = JsonDocument.Parse(manifestBytes,
            new JsonDocumentOptions { MaxDepth = 16 });
        var root = manifest.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("config", out var config) ||
            !root.TryGetProperty("layers", out var layers) ||
            layers.ValueKind != JsonValueKind.Array ||
            product.ExpectedConfigDigest is null || product.ExpectedConfigSizeBytes is null ||
            product.ExpectedLayers.IsDefaultOrEmpty)
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Das lokale Modellmanifest verletzt den qualifizierten Layervertrag.");

        long verifiedBytes = VerifyLocalModelBlob(config, modelStore,
            product.ExpectedConfigDigest, product.ExpectedConfigSizeBytes.Value);
        var actualLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var verifiedBlobCount = 1;
        foreach (var layer in layers.EnumerateArray())
        {
            if (layer.ValueKind != JsonValueKind.Object ||
                !layer.TryGetProperty("digest", out var digestElement) ||
                digestElement.ValueKind != JsonValueKind.String ||
                !layer.TryGetProperty("size", out var sizeElement) ||
                !sizeElement.TryGetInt64(out var size))
                throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                    "Ein Modell-Layer besitzt keinen gültigen Digest oder keine Größe.");
            var digest = NormalizeSha256(digestElement.GetString());
            var expected = product.ExpectedLayers.SingleOrDefault(item =>
                NormalizeSha256(item.Digest).Equals(digest, StringComparison.OrdinalIgnoreCase));
            if (expected is null || expected.SizeBytes != size || !actualLayers.Add(digest))
                throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                    "Ein Modell-Layer weicht vom qualifizierten Layervertrag ab.");
            verifiedBytes = checked(verifiedBytes + VerifyLocalModelBlob(layer, modelStore,
                expected.Digest, expected.SizeBytes));
            verifiedBlobCount++;
        }
        var expectedLayers = product.ExpectedLayers.Select(item => NormalizeSha256(item.Digest))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actualLayers.SetEquals(expectedLayers))
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Das Manifest enthält nicht alle qualifizierten Modell-Layer.");
        return (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(manifestBytes))
            .ToLowerInvariant(), verifiedBlobCount, verifiedBytes);
    }

    private static long VerifyLocalModelBlob(JsonElement layer, string modelStore,
        string expectedDigest, long expectedSize)
    {
        if (layer.ValueKind != JsonValueKind.Object ||
            !layer.TryGetProperty("digest", out var digestElement) ||
            digestElement.ValueKind != JsonValueKind.String ||
            !layer.TryGetProperty("size", out var sizeElement) ||
            !sizeElement.TryGetInt64(out var size) || size != expectedSize ||
            !NormalizeSha256(digestElement.GetString()).Equals(
                NormalizeSha256(expectedDigest), StringComparison.OrdinalIgnoreCase))
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Ein Modell-Blob widerspricht dem qualifizierten Digest oder der erwarteten Größe.");
        var digest = NormalizeSha256(expectedDigest);
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Ein qualifizierter Modell-Blob-Digest ist ungültig.");
        var path = Path.Combine(modelStore, "blobs", "sha256-" + digest);
        EnsureNoReparsePoints(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != expectedSize)
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Die lokale Modell-Blobgröße stimmt nicht mit dem Manifest überein.");
        var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Der lokale Modell-Blob-Digest stimmt nicht mit dem Manifest überein.");
        return stream.Length;
    }

    private static void EnsureNoReparsePoints(string path)
    {
        var fullPath = Path.GetFullPath(path);
        for (var current = new DirectoryInfo(Path.GetDirectoryName(fullPath)!);
             current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                    "Der Modellstore enthält einen nicht freigegebenen Reparse-Point.");
        if (File.Exists(fullPath) &&
            (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            throw new ProviderSmokePreflightException("MODEL LOAD BLOCKED",
                "Eine Modellstore-Datei ist ein nicht freigegebener Reparse-Point.");
    }

    private static string NormalizeSha256(string? digest) =>
        digest?.Replace("sha256:", "", StringComparison.OrdinalIgnoreCase) ?? "";

    private static async Task<ProviderSmokeResources> CaptureSmokeResourcesAsync(
        NativeMetrics metrics, SemaphoreSlim gate, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var sample = metrics.Read();
            var totalRam = ToBytes(sample.MemoryTotalGb);
            var usedRam = ToBytes(sample.MemoryUsedGb);
            long? freeRam = totalRam is { } total && usedRam is { } used && used <= total
                ? total - used
                : null;
            var hardware = IntelligenceHardwareProbe.FromSample(sample);
            string? gpuFailure = null;
            try
            {
                hardware = await IntelligenceHardwareProbe.ReadGpuAsync(hardware, token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or
                Win32Exception or FormatException or OverflowException)
            {
                gpuFailure = ex.GetType().Name;
            }
            return new(DateTimeOffset.UtcNow, freeRam, totalRam, hardware.CpuPercent,
                hardware.Gpu, hardware.AvailableVramBytes, hardware.TotalVramBytes,
                hardware.GpuPercent, gpuFailure);
        }
        finally { gate.Release(); }

        static long? ToBytes(double gigabytes) =>
            double.IsFinite(gigabytes) && gigabytes >= 0 &&
            gigabytes <= long.MaxValue / 1073741824d
                ? checked((long)(gigabytes * 1073741824d))
                : null;
    }

    private static ProviderSmokePhase FabricPhaseTimingRecord(DateTimeOffset startedAt,
        DateTimeOffset completedAt, string result, string? evidence = null) =>
        new(startedAt, completedAt, Math.Max(0, (completedAt - startedAt).TotalMilliseconds),
            result, evidence);

    private static ProviderSmokePhase ProviderSmokePhaseAt(DateTimeOffset at, string result,
        string? evidence = null) => new(at, at, 0, result, evidence);

    private static string ClassifyProviderSmokePreflightFailure(Exception exception) =>
        exception is ProviderSmokePreflightException preflight
            ? preflight.Status
            : exception is Win32Exception or IOException or TimeoutException
                ? "RUNTIME RESOURCE BLOCKED"
                : "PROVIDER ROOT CAUSE UNRESOLVED";

    internal static string ClassifyProviderSmokeFailure(Exception exception,
        string? runnerFailureClass = null, string? failurePhase = null)
    {
        var providerError = exception switch
        {
            OllamaStreamException streamError => streamError.ProviderErrorKind,
            OllamaHttpException httpError => httpError.Diagnostic.FailureKind,
            _ => (OllamaProviderErrorKind?)null
        };
        if (providerError == OllamaProviderErrorKind.ModelLoadFailed ||
            providerError == OllamaProviderErrorKind.ModelUnavailable)
            return "ModelLoadFailed";
        if (providerError == OllamaProviderErrorKind.RuntimeResourceFailure)
            return "RuntimeResourceFailure";
        if (providerError is OllamaProviderErrorKind.TokenizerTimeout or
            OllamaProviderErrorKind.TokenizerProtocolError)
            return providerError == OllamaProviderErrorKind.TokenizerTimeout
                ? "TokenizerTimeout" : "TokenizerProtocolError";
        if (providerError == OllamaProviderErrorKind.RunnerConnectionRefused)
            return "RunnerConnectionRefused";
        if (providerError == OllamaProviderErrorKind.RunnerConnectionReset)
            return "RunnerConnectionReset";
        if (runnerFailureClass is "RunnerExited" or "RunnerNotListening")
            return runnerFailureClass;
        if (providerError == OllamaProviderErrorKind.OllamaInternalServerError ||
            providerError == OllamaProviderErrorKind.UnknownProviderError)
            return "ProviderServerError";
        if (exception is OllamaInventoryException || failurePhase == "Inventory")
            return "InventoryFailure";
        if (exception is OllamaStreamException { FailureKind: OllamaStreamFailureKind.ProviderServerError })
            return "ProviderServerError";
        if (exception is OllamaStreamException streamFailure &&
            streamFailure.FailureKind == OllamaStreamFailureKind.MalformedStreamChunk)
            return "MalformedStream";
        if (exception is OllamaStreamException { FailureKind: OllamaStreamFailureKind.IncompleteStream })
            return "IncompleteStream";
        if (exception is OllamaStreamException { FailureKind: OllamaStreamFailureKind.ModelIdentityMismatch })
            return "ModelIdentityMismatch";
        if (exception is OllamaStreamException { FailureKind: OllamaStreamFailureKind.UnsupportedStreamChunk or
            OllamaStreamFailureKind.ProviderParserFault })
            return "MalformedStream";
        if (runnerFailureClass is "TokenizerTimeout" or "TokenizerProtocolError")
            return runnerFailureClass;
        if (runnerFailureClass is "RunnerConnectionRefused" or "RunnerConnectionReset")
            return runnerFailureClass;
        return "UnknownInfrastructureFailure";
    }

    internal static string ResolveProviderSmokeFailurePhase(Exception exception,
        string failureClass, string? currentPhase)
    {
        if (failureClass == "ModelLoadFailed")
            return "ModelLoad";
        if (failureClass is "TokenizerTimeout" or "TokenizerProtocolError")
            return "Tokenize";
        if (failureClass is "RunnerConnectionRefused" or "RunnerConnectionReset" or
            "RunnerExited" or "RunnerNotListening")
        {
            var providerPath = exception switch
            {
                OllamaHttpException http => http.Diagnostic.Path,
                OllamaStreamException stream => stream.ProviderErrorMessage,
                _ => null
            };
            if (providerPath?.Contains("/tokenize", StringComparison.OrdinalIgnoreCase) == true)
                return "Tokenize";
        }
        if (failureClass is "MalformedStream" or "IncompleteStream" or "ModelIdentityMismatch")
            return "StreamCompletion";
        return currentPhase ?? "Unknown";
    }

    internal static string GetProviderSmokeStatus(string? failureClass, string? failure,
        bool cleanupVerified) =>
        failure is null && cleanupVerified
            ? "PROVIDER SMOKE QUALIFIED"
            : ProviderSmokeOutcome(failureClass ?? "UnknownInfrastructureFailure");

    private static string ProviderSmokeOutcome(string failureClass) => failureClass switch
    {
        "ModelLoadFailed" => "MODEL LOAD BLOCKED",
        "RunnerConnectionRefused" or "RunnerConnectionReset" or "RunnerExited" or
            "RunnerNotListening" => "OLLAMA WINDOWS RUNNER BLOCKED",
        "TokenizerTimeout" or "TokenizerProtocolError" => "TOKENIZER BLOCKED",
        "MalformedStream" or "IncompleteStream" or "ModelIdentityMismatch" =>
            "STREAM CONTRACT BLOCKED",
        "RuntimeResourceFailure" => "RUNTIME RESOURCE BLOCKED",
        _ => "PROVIDER ROOT CAUSE UNRESOLVED"
    };

    private static object DescribeProviderFailureDiagnostic(Exception exception) => exception switch
    {
        OllamaHttpException http => new
        {
            exceptionType = http.GetType().Name,
            http.Diagnostic,
            innerExceptionType = http.InnerException?.GetType().Name,
            innerExceptionMessage = SanitizeDiagnosticText(http.InnerException?.Message)
        },
        OllamaStreamException stream => new
        {
            exceptionType = stream.GetType().Name,
            failureKind = stream.FailureKind.ToString(),
            providerErrorKind = stream.ProviderErrorKind?.ToString(),
            stream.ProviderErrorMessage,
            stream.ChunkDiagnostic,
            innerExceptionType = stream.InnerException?.GetType().Name,
            innerExceptionMessage = SanitizeDiagnosticText(stream.InnerException?.Message)
        },
        OllamaInventoryException inventory => new
        {
            exceptionType = inventory.GetType().Name,
            failureKind = inventory.FailureKind.ToString(),
            inventory.Diagnostic
        },
        _ => new
        {
            exceptionType = exception.GetType().Name,
            message = SanitizeDiagnosticText(exception.Message)
        }
    };

    private static bool IsProcessStopped(int? processId)
    {
        if (processId is null) return true;
        try
        {
            using var process = Process.GetProcessById(processId.Value);
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }
        catch (Win32Exception) { return false; }
    }

    private static int[] ReadRunnerProcessIds(JsonElement? snapshot)
    {
        if (snapshot is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty("runnerProcesses", out var runners) ||
            runners.ValueKind != JsonValueKind.Array)
            return [];
        return runners.EnumerateArray()
            .Where(item => item.TryGetProperty("ProcessId", out var pid) &&
                pid.ValueKind == JsonValueKind.Number &&
                pid.TryGetInt32(out var value) && value > 0)
            .Select(item => item.GetProperty("ProcessId").GetInt32()).Distinct().ToArray();
    }

    private static int? ReadRunnerPort(JsonElement? snapshot)
    {
        if (snapshot is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty("runnerProcesses", out var runners) ||
            runners.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var runner in runners.EnumerateArray())
        {
            if (runner.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("A runner process observation must be a JSON object.");
            if (!runner.TryGetProperty("RunnerPort", out var port) ||
                port.ValueKind == JsonValueKind.Null)
                continue;
            if (port.ValueKind == JsonValueKind.Number &&
                port.TryGetInt32(out var value) && value is > 0 and <= 65535)
                return value;
            throw new InvalidDataException("RunnerPort must be null or an integer TCP port from 1 through 65535.");
        }
        return null;
    }

    private static void SetRunnerPhases(IDictionary<string, ProviderSmokePhase> phases,
        JsonElement snapshot, DateTimeOffset? milestoneAt, string milestoneName)
    {
        var capturedAt = snapshot.TryGetProperty("capturedAt", out var captured) &&
            captured.ValueKind == JsonValueKind.String &&
            captured.TryGetDateTimeOffset(out var value)
                ? value : DateTimeOffset.UtcNow;
        var runnerPort = ReadRunnerPort(snapshot);
        var runnerIds = ReadRunnerProcessIds(snapshot);
        if (runnerIds.Length > 0)
        {
            DateTimeOffset? processStartedAt = null;
            if (snapshot.TryGetProperty("runnerProcesses", out var runners) &&
                runners.ValueKind == JsonValueKind.Array)
            {
                var runner = runners.EnumerateArray().FirstOrDefault();
                if (runner.ValueKind == JsonValueKind.Object &&
                    runner.TryGetProperty("StartTimeUtc", out var start) &&
                    start.ValueKind == JsonValueKind.String &&
                    start.TryGetDateTimeOffset(out var started))
                    processStartedAt = started;
            }
            var began = processStartedAt ?? capturedAt;
            phases["RunnerProcessStarted"] = FabricPhaseTimingRecord(began, capturedAt,
                "ObservedInAetherProcessTree", "runner PID(s): " + string.Join(",", runnerIds));
        }
        if (runnerPort is { } port)
            phases["RunnerPortDetected"] = ProviderSmokePhaseAt(capturedAt, "Detected",
                "dynamic port " + port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (runnerPort is { } listeningPort)
            phases["RunnerListening"] = ProviderSmokePhaseAt(capturedAt,
                HasRunnerListener(snapshot, listeningPort) ? "Listening" : "NotListening",
                "TCP listener ownership captured by PID");
        if (milestoneAt is { } at && runnerIds.Length > 0)
        {
            var startTimeObserved = phases["RunnerProcessStarted"].StartedAt;
            phases["RunnerAliveAt" + milestoneName] = ProviderSmokePhaseAt(at,
                startTimeObserved is { } processStart && processStart <= at
                    ? "ObservedAfterMilestone; start time predates milestone"
                    : "NotConfirmed",
                "snapshot captured at " + capturedAt.ToString("O"));
        }
    }

    private static bool? IsRunnerAliveAtSnapshot(JsonElement? snapshot,
        DateTimeOffset? milestoneAt)
    {
        if (snapshot is not { ValueKind: JsonValueKind.Object } data ||
            milestoneAt is not { } at)
            return null;
        var runnerIds = ReadRunnerProcessIds(data);
        if (runnerIds.Length == 0) return false;
        if (!data.TryGetProperty("runnerProcesses", out var runners) ||
            runners.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var runner in runners.EnumerateArray())
            if (runner.TryGetProperty("StartTimeUtc", out var start) &&
                start.ValueKind == JsonValueKind.String &&
                start.TryGetDateTimeOffset(out var started))
                return started <= at;
        return null;
    }

    public static async Task<int> RunProviderDiagnosticSmokeAsync()
    {
        if (AetherLocalAiStoreContract.IsAcceptanceMode ||
            AetherLocalAiStoreContract.AcceptanceProfilePath is not null)
            throw new InvalidOperationException("Der Phi-Diagnoselauf darf kein isoliertes Acceptance-Profil verwenden.");

        var root = AetherLocalAiStoreContract.RootPath;
        var catalogPath = AetherLocalAiStoreContract.CatalogPath;
        if (!Directory.Exists(root) || !Directory.Exists(AetherLocalAiStoreContract.ModelStorePath) ||
            !File.Exists(catalogPath))
            throw new InvalidDataException("Der bestehende AETHER-Modellstore oder Produktkatalog fehlt.");
        EnsureNoActiveRuntimeLease(root);

        var product = AetherProductModelCatalog.Current.Models.Single(item => item.ModelId == PhiId);
        var catalog = AetherModelCatalog.Read(catalogPath);
        var entry = catalog.Models.SingleOrDefault(item => item.Model.Id == PhiId);
        if (product.QualificationStatus != AetherModelQualificationStatus.Qualified ||
            !product.ApprovedForAutomaticSelection || product.ExpectedOllamaDigest is null ||
            entry is null || entry.Provider != FabricProviderKind.Ollama ||
            !PathEquals(entry.ModelStorePath, AetherLocalAiStoreContract.ModelStorePath) ||
            entry.Model.Digest != product.ExpectedOllamaDigest ||
            !entry.Model.Offline || !entry.Model.LicenseAccepted || !entry.HardwareQualified)
            throw new InvalidDataException("Der Phi-Diagnoselauf-Katalog stimmt nicht mit dem qualifizierten Produktmodell überein.");

        var endpoint = entry.Endpoint;
        CompatibleInferenceProvider.ValidateEndpoint(endpoint, external: false);
        var runtime = new LocalOllamaRuntime(endpoint, root, AetherOllamaExecutable.Find,
            AetherOllamaExecutable.ReadSignatureAsync, captureProcessOutput: true,
            enableDebugLogging: true);
        using var bootstrap = new CompatibleInferenceProvider("aether.phi-provider-diagnostic.bootstrap",
            FabricProviderKind.Ollama, endpoint);
        var diagnostics = new FabricRunDiagnostics();
        Uri? actualEndpoint = null;
        int? ownedProcessId = null;
        string? ollamaVersion = null;
        string? failure = null;
        string phase = "RuntimeStart";
        var completedStages = new List<string>();
        var diagnosticEvents = new List<object>();
        LocalOllamaRuntimeOutput? runtimeOutput = null;
        LocalOllamaRuntimeOutput? runtimeOutputAtFailure = null;
        bool? processRunningAtFailure = null;
        int? processExitCodeAtFailure = null;
        RuntimeSnapshotCapture? processSnapshotAtFailure = null;
        int? runnerPortAtFailure = null;
        string? runnerFailureClass = null;
        string? modelResidentAtFailure = null;
        string? runnerHealthAtFailure = null;
        void RecordEvent(string name, object? details = null) =>
            diagnosticEvents.Add(new { at = DateTimeOffset.UtcNow, name, details });
        var target = TargetInventory.Create("Synthetischer Phi-Diagnoselauf", "phi-diagnostic.invalid",
            TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        const string minimalPrompt = "Antworte mit genau dem Wort OK.";
        var cases = CreateGoldenCases(target.Id, "phi-provider-diagnostic", DateTimeOffset.UtcNow);
        ValidateGoldenCases(cases, target.Id);
        var productionPrompt = CreateProductionPrompt(cases[0]);
        const string minimalSystemInstruction = "Antworte kurz und genau mit OK.";
        const string task = "assistant-report";
        const int contextTokens = 8192;
        const int maximumOutputTokens = 8;
        var runtimePolicy = new AetherModelRuntimePolicy(TimeSpan.FromSeconds(catalog.KeepAliveSeconds));
        using var provider = new CompatibleInferenceProvider("aether.phi-provider-diagnostic",
            FabricProviderKind.Ollama, endpoint, runtimePolicy: runtimePolicy);

        try
        {
            actualEndpoint = await runtime.EnsureAvailableAsync(bootstrap, entry.Model, diagnostics,
                CancellationToken.None).ConfigureAwait(false);
            if (diagnostics.RuntimeStartedByAether != true ||
                diagnostics.RuntimeStoreVerified != true ||
                diagnostics.RuntimeProcessId is not { } pid ||
                !LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, pid))
                throw new InvalidDataException("Der Diagnoselauf besitzt keinen eindeutigen AETHER-Runtime-Lease.");
            ownedProcessId = pid;
            RecordEvent("AetherRuntimeReady", new { processId = pid, endpoint = actualEndpoint.GetLeftPart(UriPartial.Authority) });

            phase = "ReadOllamaVersion";
            ollamaVersion = await provider.ReadOllamaVersionAsync(CancellationToken.None).ConfigureAwait(false);
            RecordEvent("OllamaVersionRead", new { version = ollamaVersion });
            phase = "CheckModel";
            await provider.CheckModelAsync(entry.Model, CancellationToken.None).ConfigureAwait(false);
            RecordEvent("ModelCatalogCheckCompleted", new { modelId = entry.Model.Id, digest = entry.Model.Digest });

            var stages = new[]
            {
                (Id: "A", Name: "minimal-prompt/no-format", Prompt: minimalPrompt,
                    System: minimalSystemInstruction, Format: OllamaDiagnosticFormatMode.None),
                (Id: "B", Name: "minimal-prompt/format-json", Prompt: minimalPrompt,
                    System: minimalSystemInstruction, Format: OllamaDiagnosticFormatMode.Json),
                (Id: "C", Name: "minimal-prompt/aether-schema", Prompt: minimalPrompt,
                    System: minimalSystemInstruction, Format: OllamaDiagnosticFormatMode.AetherSchema),
                (Id: "D", Name: "minimal-prompt/normal-system/aether-schema", Prompt: minimalPrompt,
                    System: AetherPromptRegistry.InstructionFor(task, minimalPrompt),
                    Format: OllamaDiagnosticFormatMode.AetherSchema),
                (Id: "E", Name: "synthetic-product-request/aether-schema", Prompt: productionPrompt,
                    System: AetherPromptRegistry.InstructionFor(task, productionPrompt),
                    Format: OllamaDiagnosticFormatMode.AetherSchema)
            };
            foreach (var stage in stages)
            {
                phase = $"Stage {stage.Id}: {stage.Name}";
                RecordEvent("InferenceStageStarted", new { stage.Id, stage.Name });
                var request = new FabricRequest(1, Guid.NewGuid(), task, "de", stage.Prompt,
                    PlatformJson.TextHash("phi-provider-diagnostic/v1\n" + stage.Id + "\n" + stage.Prompt),
                    entry.Model.Id, contextTokens, maximumOutputTokens, 60, DataClassification.Sensitive)
                {
                    ObserveInferenceMilestone = (milestone, _) =>
                    {
                        RecordEvent("InferenceMilestone", new { stage.Id, milestone = milestone.ToString() });
                        if (milestone == FabricInferenceMilestone.RequestSent)
                            Console.WriteLine($"PROVIDER DIAGNOSTIC REQUEST: stage={stage.Id}; " +
                                $"metadata={JsonSerializer.Serialize(provider.LastInferenceRequestDiagnostic, FabricJson.Options)}");
                    }
                };
                var response = await provider.InferDiagnosticAsync(entry.Model, request, stage.System,
                    stage.Format, CancellationToken.None).ConfigureAwait(false);
                if (response.ModelId != entry.Model.Id || response.FirstTokenSeconds is null ||
                    string.IsNullOrEmpty(response.Json))
                    throw new InvalidDataException($"Diagnoseschritt {stage.Id} lieferte keinen bestätigten Antworttoken.");
                completedStages.Add(stage.Id);
                RecordEvent("InferenceStageCompleted", new
                {
                    stage.Id,
                    response.FirstTokenSeconds,
                    response.InputTokens,
                    response.OutputTokens,
                    response.DoneReason
                });
                Console.WriteLine($"PROVIDER DIAGNOSTIC STAGE PASSED: stage={stage.Id}; " +
                    $"model={response.ModelId}; firstToken={response.FirstTokenSeconds:F3}s; " +
                    $"inputTokens={response.InputTokens?.ToString() ?? "unavailable"}; " +
                    $"outputTokens={response.OutputTokens?.ToString() ?? "unavailable"}; " +
                    $"doneReason={response.DoneReason ?? "unavailable"}");
            }
        }
        catch (Exception ex)
        {
            failure = $"{phase}: {DescribeFailure(ex)}";
            RecordEvent("DiagnosticFailure", new { phase, exceptionType = ex.GetType().Name });
            if (provider.LastInferenceRequestDiagnostic is { } requestDiagnostic)
                Console.Error.WriteLine("PROVIDER DIAGNOSTIC LAST REQUEST: " +
                    JsonSerializer.Serialize(requestDiagnostic, FabricJson.Options));
            if (ownedProcessId is { } failedPid)
            {
                runnerPortAtFailure = ReadRunnerPort(ex);
                processSnapshotAtFailure = await CaptureRuntimeProcessSnapshotAsync(
                    failedPid, actualEndpoint?.Port ?? 0, runnerPortAtFailure).ConfigureAwait(false);
                RecordEvent("FailureProcessSnapshotCaptured", new
                {
                    processSnapshotAtFailure.Failure,
                    runnerPort = runnerPortAtFailure
                });
                runtimeOutputAtFailure = await runtime.ReadCapturedOutputAsync().ConfigureAwait(false);
                try
                {
                    using var failedProcess = Process.GetProcessById(failedPid);
                    processRunningAtFailure = !failedProcess.HasExited;
                    if (failedProcess.HasExited) processExitCodeAtFailure = failedProcess.ExitCode;
                }
                catch (ArgumentException)
                {
                    processRunningAtFailure = false;
                }
                if (actualEndpoint is not null)
                {
                    try
                    {
                        modelResidentAtFailure = (await provider.IsLoadedAsync(entry.Model,
                            CancellationToken.None).ConfigureAwait(false)).ToString();
                    }
                    catch (Exception statusError) when (statusError is HttpRequestException or
                        InvalidDataException or OperationCanceledException)
                    {
                        modelResidentAtFailure = "Unavailable:" + statusError.GetType().Name;
                    }
                }
                runnerHealthAtFailure = await ProbeRunnerHealthAsync(
                    processSnapshotAtFailure.Snapshot, runnerPortAtFailure).ConfigureAwait(false);
                runnerFailureClass = ClassifyRunnerFailure(ex, processSnapshotAtFailure.Snapshot,
                    runtimeOutputAtFailure, runnerHealthAtFailure);
                RecordEvent("FailureStateCaptured", new
                {
                    processRunningAtFailure,
                    processExitCodeAtFailure,
                    modelResidentAtFailure,
                    runnerHealthAtFailure,
                    runnerFailureClass
                });
            }
        }
        finally
        {
            try
            {
                await LocalOllamaRuntime.StopOwnedAsync(diagnostics).ConfigureAwait(false);
            }
            catch (Exception cleanupError)
            {
                failure = failure is null
                    ? $"CleanupFailure: {DescribeFailure(cleanupError)}"
                    : $"{failure}; CleanupFailure: {DescribeFailure(cleanupError)}";
            }
            runtimeOutput = await runtime.ReadCapturedOutputAsync().ConfigureAwait(false);
        }

        var leasePath = Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName);
        var listenerStopped = actualEndpoint is null || ownedProcessId is null ||
            !LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, ownedProcessId.Value);
        var processStopped = true;
        if (ownedProcessId is { } processId)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                processStopped = process.HasExited;
            }
            catch (ArgumentException) { }
        }
        if (File.Exists(leasePath) || !listenerStopped || !processStopped)
            failure = failure is null
                ? "CleanupVerificationFailure: AETHER lease, listener or process remains."
                : $"{failure}; CleanupVerificationFailure: AETHER lease, listener or process remains.";

        var runMetadata = new
        {
            processId = ownedProcessId,
            endpoint = actualEndpoint?.GetLeftPart(UriPartial.Authority),
            ollamaVersion,
            modelId = entry.Model.Id,
            modelDigest = entry.Model.Digest,
            modelQuantization = entry.Model.Quantization,
            declaredContextTokens = entry.Model.DeclaredContextTokens,
            store = AetherLocalAiStoreContract.ModelStorePath,
            runtimeStartedByAether = diagnostics.RuntimeStartedByAether,
            runtimeStoreVerified = diagnostics.RuntimeStoreVerified,
            runtimeExecutablePath = diagnostics.RuntimeExecutablePath,
            runtimeStartedAt = diagnostics.RuntimeStartedAt,
            processRunningAtFailure,
            processExitCodeAtFailure,
            runnerPort = runnerPortAtFailure,
            runnerFailureClass,
            runnerHealthAtFailure,
            modelResidentAtFailure,
            runtimeDebugEnabledForThisChildOnly = diagnostics.RuntimeStartedByAether == true,
            runtimeEnvironmentOverrides = new[]
            {
                new { name = "OLLAMA_MODELS", value = AetherLocalAiStoreContract.ModelStorePath },
                new { name = "OLLAMA_HOST", value = actualEndpoint?.Authority ?? "Unavailable" },
                new { name = "OLLAMA_NO_CLOUD", value = "1" },
                new { name = "OLLAMA_NOPRUNE", value = "1" },
                new { name = "OLLAMA_DEBUG", value = "1" }
            },
            inheritedProxyVariablesPresent = new[]
                { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" }
                .Where(name => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
                .ToArray(),
            processSnapshotAtFailure = processSnapshotAtFailure?.Snapshot,
            processSnapshotFailure = processSnapshotAtFailure?.Failure,
            runtimeOutputAtFailure = runtimeOutputAtFailure is { } failureOutput
                ? SummarizeRuntimeOutput(failureOutput) : null,
            runtimeOutputAfterCleanup = runtimeOutput is { } finalOutput
                ? SummarizeRuntimeOutput(finalOutput) : null,
            diagnosticEvents,
            completedStages,
            cleanupVerified = !File.Exists(leasePath) && listenerStopped && processStopped
        };
        Console.WriteLine("PROVIDER DIAGNOSTIC RUNTIME: " +
            JsonSerializer.Serialize(runMetadata, FabricJson.Options));
        var reportDirectory = Path.Combine(root, "diagnostics");
        var reportPath = Path.Combine(reportDirectory,
            $"ollama-runner-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}.json");
        WriteJsonAtomically(reportPath, new
        {
            schema = 1,
            startedAt = diagnostics.RuntimeStartedAt,
            completedAt = DateTimeOffset.UtcNow,
            status = failure is null ? "Passed" : "Blocked",
            phase,
            failure,
            runtime = runMetadata
        });
        Console.WriteLine($"PROVIDER DIAGNOSTIC REPORT: {reportPath}");

        if (failure is not null)
        {
            Console.Error.WriteLine($"OLLAMA PROVIDER DIAGNOSTIC BLOCKED: {failure}");
            return 1;
        }

        Console.WriteLine("OLLAMA PROVIDER DIAGNOSTIC PASSED: stages=A,B,C,D; cleanup=verified");
        return 0;
    }

    private static int? ReadRunnerPort(Exception exception)
    {
        var message = exception switch
        {
            OllamaStreamException streamError => streamError.ProviderErrorMessage,
            OllamaHttpException httpError => httpError.Diagnostic.ErrorText,
            _ => exception.Message
        };
        var match = Regex.Match(message ?? "",
            @"(?i)(?:https?://)?(?:127\.0\.0\.1|localhost|\[::1\]):(?<port>\d{1,5})/tokenize");
        return match.Success && int.TryParse(match.Groups["port"].Value, out var port) &&
            port is > 0 and <= 65535 ? port : null;
    }

    private static async Task<RuntimeSnapshotCapture> CaptureRuntimeProcessSnapshotAsync(
        int runtimeProcessId, int runtimePort, int? runnerPort)
    {
        if (!OperatingSystem.IsWindows())
            return new(null, "UnsupportedOperatingSystem");

        var powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var script = """
            $ErrorActionPreference = 'SilentlyContinue'
            $runtimePid = __RUNTIME_PID__
            $runtimePort = __RUNTIME_PORT__
            $requestedRunnerPort = __RUNNER_PORT__
            $all = @(Get-CimInstance Win32_Process -ErrorAction Stop)
            $tracked = [System.Collections.Generic.HashSet[int]]::new()
            [void]$tracked.Add($runtimePid)
            do {
                $changed = $false
                foreach ($item in $all) {
                    if ($tracked.Contains([int]$item.ParentProcessId) -and
                        !$tracked.Contains([int]$item.ProcessId)) {
                        [void]$tracked.Add([int]$item.ProcessId)
                        $changed = $true
                    }
                }
            } while ($changed)
            $tree = @(
                foreach ($item in $all) {
                    if ($tracked.Contains([int]$item.ProcessId)) {
                        $process = Get-Process -Id ([int]$item.ProcessId)
                        $fileVersion = $null
                        $productVersion = $null
                        if ($item.ExecutablePath) {
                            $version = (Get-Item -LiteralPath $item.ExecutablePath).VersionInfo
                            $fileVersion = $version.FileVersion
                            $productVersion = $version.ProductVersion
                        }
                        $startTimeUtc = $null
                        if ($process) {
                            try { $startTimeUtc = $process.StartTime.ToUniversalTime().ToString('o') } catch {}
                        }
                        $runnerPort = $null
                        if ([int]$item.ProcessId -ne $runtimePid -and
                            $item.Name -match '(?i)runner|llama|ollama' -and $item.CommandLine) {
                            $portMatch = [regex]::Match($item.CommandLine, '(?i)--port(?:=|\s+)(?<port>\d{1,5})(?:\s|$)')
                            if ($portMatch.Success) {
                                $candidatePort = [int]$portMatch.Groups['port'].Value
                                if ($candidatePort -gt 0 -and $candidatePort -le 65535) {
                                    $runnerPort = $candidatePort
                                }
                            }
                        }
                        [pscustomobject]@{
                            Name = $item.Name
                            ProcessId = [int]$item.ProcessId
                            ParentProcessId = [int]$item.ParentProcessId
                            ExecutablePath = $item.ExecutablePath
                            SampledAt = [DateTimeOffset]::UtcNow.ToString('o')
                            ProcessObserved = [bool]$process
                            StartTimeUtc = $startTimeUtc
                            RunnerPort = $runnerPort
                            FileVersion = $fileVersion
                            ProductVersion = $productVersion
                            CpuSeconds = if ($process) { $process.CPU } else { $null }
                            WorkingSetBytes = if ($process) { $process.WorkingSet64 } else { $null }
                            CommitBytes = if ($process) { $process.PrivateMemorySize64 } else { $null }
                            ExitCode = $null
                            Handles = if ($process) { $process.HandleCount } else { $null }
                            Threads = if ($process) { $process.Threads.Count } else { $null }
                        }
                    }
                }
            )
            $server = @($tree | Where-Object { $_.ProcessId -eq $runtimePid }) | Select-Object -First 1
            $parentPid = if ($server) { [int]$server.ParentProcessId } else { 0 }
            $parent = @(
                foreach ($item in $all) {
                    if ([int]$item.ProcessId -eq $parentPid) {
                        [pscustomobject]@{
                            Name = $item.Name
                            ProcessId = [int]$item.ProcessId
                            ParentProcessId = [int]$item.ParentProcessId
                            ExecutablePath = $item.ExecutablePath
                        }
                    }
                }
            ) | Select-Object -First 1
            $runners = @($tree | Where-Object {
                $_.Name -match '(?i)runner|llama|ollama' -and $_.ProcessId -ne $runtimePid
            })
            $ports = @($runtimePort, $requestedRunnerPort) + @($runners | ForEach-Object {
                $_.RunnerPort
            })
            $ports = @($ports | Where-Object { $_ -gt 0 } | Select-Object -Unique)
            $listenerFailure = $null
            try {
                $listeners = @(Get-NetTCPConnection -ErrorAction Stop | Where-Object {
                    $ports -contains [int]$_.LocalPort
                } | Select-Object State, LocalAddress, LocalPort, RemoteAddress, RemotePort, OwningProcess)
            } catch {
                $listeners = $null
                $listenerFailure = $_.Exception.GetType().Name
            }
            $os = Get-CimInstance Win32_OperatingSystem
            $gpu = $null
            $gpuProcesses = @()
            $nvidia = Get-Command nvidia-smi.exe
            if ($nvidia) {
                $gpu = @(& $nvidia.Source --query-gpu=name,driver_version,memory.total,memory.free,utilization.gpu --format=csv,noheader 2>$null)
                $gpuProcesses = @(& $nvidia.Source --query-compute-apps=pid,used_memory --format=csv,noheader 2>$null |
                    Where-Object {
                        $id = [int](($_ -split ',')[0].Trim())
                        $tracked.Contains($id)
                    })
            }
            [ordered]@{
                capturedAt = [DateTimeOffset]::UtcNow.ToString('o')
                serverProcess = $server
                runtimeParentProcess = $parent
                serverRunning = [bool]$server
                processTree = $tree
                runnerProcesses = $runners
                runtimeAndRunnerPorts = @($ports)
                listeners = $listeners
                listenerObservationFailure = $listenerFailure
                freePhysicalMemoryBytes = if ($os) { [int64]$os.FreePhysicalMemory * 1KB } else { $null }
                gpu = $gpu
                runtimeGpuProcesses = $gpuProcesses
                runnerHealth = 'NotProbed'
            } | ConvertTo-Json -Depth 6 -Compress
            """.Replace("__RUNTIME_PID__", runtimeProcessId.ToString(
                System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("__RUNTIME_PORT__", runtimePort.ToString(
                System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("__RUNNER_PORT__", runnerPort?.ToString(
                System.Globalization.CultureInfo.InvariantCulture) ?? "0", StringComparison.Ordinal);
        var startInfo = new ProcessStartInfo
        {
            FileName = powerShell,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(script);
        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("PowerShell process snapshot did not start.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                return new(null, "ProcessSnapshotTimeout");
            }
            var output = await standardOutput.ConfigureAwait(false);
            var error = await standardError.ConfigureAwait(false);
            if (output.Length > 32768)
                return new(null, "ProcessSnapshotOutputExceededLimit");
            try
            {
                using var document = JsonDocument.Parse(output);
                var failure = process.ExitCode == 0 ? null :
                    "PowerShellExitCode:" + process.ExitCode + ":" + SanitizeDiagnosticText(error);
                if (failure is null && (!document.RootElement.TryGetProperty("capturedAt", out var captured) ||
                    captured.ValueKind != JsonValueKind.String || !captured.TryGetDateTimeOffset(out _)))
                    return new(null, "ProcessSnapshotMissingCapturedAt");
                return new(document.RootElement.Clone(), failure);
            }
            catch (JsonException)
            {
                return new(null, process.ExitCode == 0
                    ? "ProcessSnapshotInvalidJson"
                    : "PowerShellExitCode:" + process.ExitCode + ":" + SanitizeDiagnosticText(error));
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new(null, "ProcessSnapshotFailed:" + ex.GetType().Name);
        }
    }

    internal static async Task<string> ProbeRunnerHealthAsync(JsonElement? snapshot, int? runnerPort)
    {
        if (runnerPort is null) return "NotApplicableNoRunnerPort";
        if (snapshot is not { ValueKind: JsonValueKind.Object } data)
            return "UnavailableNoSnapshot";
        if (!data.TryGetProperty("listeners", out var listeners) ||
            listeners.ValueKind != JsonValueKind.Array)
            return "UnavailableNoListenerMetadata";
        if (!HasRunnerListener(data, runnerPort))
            return "NotListening";

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
        try
        {
            using var response = await client.GetAsync($"http://127.0.0.1:{runnerPort}/health",
                HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return "Healthy";
            return (int)response.StatusCode >= 500
                ? "Failed:HTTP" + (int)response.StatusCode
                : "Unsupported:HTTP" + (int)response.StatusCode;
        }
        catch (OperationCanceledException)
        {
            return "Timeout";
        }
        catch (HttpRequestException ex)
        {
            return "ConnectionFailed:" + ex.GetType().Name;
        }
    }

    internal static string ClassifyRunnerFailure(Exception exception, JsonElement? snapshot,
        LocalOllamaRuntimeOutput? output, string? health, int? runnerPortOverride = null)
    {
        if (exception is OllamaStreamException { ProviderErrorKind: { } kind } &&
            kind is OllamaProviderErrorKind.RunnerConnectionRefused or
                OllamaProviderErrorKind.RunnerConnectionReset or
                OllamaProviderErrorKind.TokenizerTimeout or
                OllamaProviderErrorKind.TokenizerProtocolError)
            return kind.ToString();
        if (exception is OllamaHttpException { Diagnostic.FailureKind: { } httpKind } &&
            httpKind is OllamaProviderErrorKind.RunnerConnectionRefused or
                OllamaProviderErrorKind.RunnerConnectionReset or
                OllamaProviderErrorKind.TokenizerTimeout or
                OllamaProviderErrorKind.TokenizerProtocolError)
            return httpKind.ToString();
        if (health?.StartsWith("Failed:", StringComparison.Ordinal) == true)
            return "RunnerHealthFailed";

        var message = exception switch
        {
            OllamaStreamException streamError => streamError.ProviderErrorMessage ?? "",
            OllamaHttpException httpError => httpError.Diagnostic.ErrorText ?? "",
            _ => exception.Message
        };
        var tokenizerError = message.Contains("/tokenize", StringComparison.OrdinalIgnoreCase);
        if (!tokenizerError) return "NotTokenizerFailure";

        var runnerPort = runnerPortOverride ?? ReadRunnerPort(exception);
        if (runnerPort is not null && snapshot is { ValueKind: JsonValueKind.Object } data &&
            data.TryGetProperty("runnerProcesses", out var runners) &&
            runners.ValueKind == JsonValueKind.Array && runners.GetArrayLength() > 0 &&
            !HasRunnerListener(data, runnerPort))
            return "RunnerNotListening";
        if (snapshot is { ValueKind: JsonValueKind.Object } processData &&
            processData.TryGetProperty("runnerProcesses", out var runnerProcesses) &&
            runnerProcesses.ValueKind == JsonValueKind.Array && runnerProcesses.GetArrayLength() == 0 &&
            output is { } captured &&
            Regex.IsMatch(captured.StandardOutput + "\n" + captured.StandardError,
                @"(?i)(runner|llama).{0,80}(exited|terminated|exit code)"))
            return "RunnerExited";
        var providerErrorKind = exception switch
        {
            OllamaStreamException streamError => streamError.ProviderErrorKind,
            OllamaHttpException httpError => httpError.Diagnostic.FailureKind,
            _ => null
        };
        if (providerErrorKind == OllamaProviderErrorKind.OllamaRunnerClientFailure)
            return nameof(OllamaProviderErrorKind.OllamaRunnerClientFailure);
        return "OllamaRunnerClientFailure";
    }

    internal static bool IsListeningState(JsonElement stateValue) =>
        stateValue.ValueKind == JsonValueKind.Number &&
        stateValue.TryGetInt32(out var state) && state == 2 ||
        stateValue.ValueKind == JsonValueKind.String &&
        stateValue.GetString()?.Equals("Listen", StringComparison.OrdinalIgnoreCase) == true;

    private static bool HasRunnerListener(JsonElement snapshot, int? runnerPort) =>
        runnerPort is { } expectedPort &&
        ReadRunnerProcessIds(snapshot).Length > 0 &&
        snapshot.TryGetProperty("listeners", out var listeners) &&
        listeners.ValueKind == JsonValueKind.Array &&
        listeners.EnumerateArray().Any(item =>
            item.TryGetProperty("LocalPort", out var portValue) &&
            portValue.TryGetInt32(out var port) && port == expectedPort &&
            item.TryGetProperty("State", out var stateValue) &&
            IsListeningState(stateValue) &&
            item.TryGetProperty("OwningProcess", out var ownerValue) &&
            ownerValue.TryGetInt32(out var ownerProcessId) &&
            ReadRunnerProcessIds(snapshot).Contains(ownerProcessId));

    public static int RunGoldenCaseContracts()
    {
        var target = TargetInventory.Create("Synthetischer Phi-Golden-Case", "golden-case.invalid",
            TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var cases = CreateGoldenCases(target.Id, "phi-baseline-synthetic", DateTimeOffset.UtcNow);
        ValidateGoldenCases(cases, target.Id);
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        Check(cases.Length >= 15, "The synthetic Phi dataset has fewer than 15 golden cases.");
        foreach (var intent in new[]
                 {
                     AetherAgentRegistry.UserQuestionKind.SystemStatus,
                     AetherAgentRegistry.UserQuestionKind.Anomalies,
                     AetherAgentRegistry.UserQuestionKind.Performance,
                     AetherAgentRegistry.UserQuestionKind.ActionNeeded
                 })
            Check(cases.Any(item => item.Intent == intent),
                $"The synthetic Phi dataset does not cover {intent}.");

        var reducedAtLeastOne = false;
        foreach (var goldenCase in cases)
        {
            var baseline = CreateProductionPrompt(goldenCase);
            var factFirst = FactFirstPrompt(baseline);
            var reduced = ReducedPrompt(baseline, goldenCase);
            Check(ReadStringArray(factFirst, "answerPriority").Length == 6,
                $"{goldenCase.Id} omitted the explicit fact-first prompt priority.");
            Check(FactSignatures(baseline).SequenceEqual(FactSignatures(factFirst),
                    StringComparer.Ordinal),
                $"{goldenCase.Id} changed qualified facts in the fact-first variant.");
            Check(ReadStringArray(baseline, "allowedEvidenceIds").Order(StringComparer.OrdinalIgnoreCase)
                    .SequenceEqual(ReadStringArray(factFirst, "allowedEvidenceIds")
                        .Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase) &&
                ReadStringArray(baseline, "allowedEvidenceIds").Order(StringComparer.OrdinalIgnoreCase)
                    .SequenceEqual(ReadStringArray(reduced, "allowedEvidenceIds")
                        .Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase),
                $"{goldenCase.Id} changed allowed evidence IDs across prompt variants.");
            Check(FactSignatures(baseline).SequenceEqual(FactSignatures(reduced),
                    StringComparer.Ordinal),
                $"{goldenCase.Id} changed qualified facts in the reduced-context variant.");
            var baselineObservationCount = ReadArray(baseline, "observations").Length;
            var reducedObservationCount = ReadArray(reduced, "observations").Length;
            if (reducedObservationCount < baselineObservationCount)
                reducedAtLeastOne = true;

            var mandatoryIds = ReadArray(baseline, "qualifiedFacts")
                .Where(item => item.TryGetProperty("relevance", out var relevance) &&
                    relevance.GetString() == "Mandatory")
                .SelectMany(item => item.GetProperty("evidenceIds").EnumerateArray())
                .Select(item => item.GetString()!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var limitationIndexes = Enumerable.Range(0,
                ReadStringArray(baseline, "limitations").Length).ToArray();
            var validPlan = JsonSerializer.Serialize(new
            {
                mandatoryEvidenceIds = mandatoryIds,
                limitationIndexes,
                nextStep = "observe"
            }, FabricJson.Options);
            Check(ValidatePlan(validPlan, baseline, out _),
                $"{goldenCase.Id} rejected a complete synthetic fact plan.");
            var invalidPlan = JsonSerializer.Serialize(new
            {
                mandatoryEvidenceIds = new[] { Guid.NewGuid().ToString("D") },
                limitationIndexes,
                nextStep = "observe"
            }, FabricJson.Options);
            Check(!ValidatePlan(invalidPlan, baseline, out _),
                $"{goldenCase.Id} accepted a fact plan containing an unknown evidence ID.");
        }
        Check(reducedAtLeastOne,
            "The reduced-context prompt did not remove any background observations.");
        return assertions;
    }

    private static async Task<CaseResult> RunCaseAsync(AetherAssistant assistant,
        IAetherInferenceProvider inner, FabricModel model, GoldenCase goldenCase, string variantId,
        PromptStrategy strategy, CancellationToken token,
        Action<string, PromptTrace?, Exception?>? modelCallProgress = null,
        Action<FabricRunDiagnostics>? validationProgress = null,
        string actorPrefix = "PhiDecision",
        Func<FabricModel, FabricRequest, CancellationToken, Task<FabricResponse>>? acceptanceInference = null,
        Func<FabricModel, CancellationToken, Task<bool>>? modelResident = null,
        bool validateQwenNonThinking = true,
        bool forceQwenNonThinking = true)
    {
        var traces = new List<PromptTrace>();
        var wrapper = new RecordingProvider(inner, goldenCase, strategy, traces, modelCallProgress,
            acceptanceInference, validateQwenNonThinking, forceQwenNonThinking);
        var diagnostics = new FabricRunDiagnostics();
        string? lastValidationState = null;
        diagnostics.Changed = current =>
        {
            var validation = current.InitialValidationReason is not null ? "Rejected" :
                current.ValidatorSucceeded == true ? "Accepted" : null;
            var repair = current.RepairRetryStarted
                ? current.RepairRejectedClaim is null ? "Started" : "Rejected"
                : "NotRequired";
            var state = $"{validation}|{repair}|{current.FailureCategory}";
            if (state == lastValidationState) return;
            lastValidationState = state;
            validationProgress?.Invoke(current);
        };
        async Task<bool> IsResidentAsync() => modelResident is not null
            ? await modelResident(model, token).ConfigureAwait(false)
            : await (inner as CompatibleInferenceProvider ??
                throw new InvalidOperationException("A model residency check is required."))
                .IsLoadedAsync(model, token).ConfigureAwait(false);
        var loadedBefore = await IsResidentAsync().ConfigureAwait(false);
        FabricAssistantAnswer answer;
        FabricAssistantResult? result = null;
        Exception? modelAnswerError = null;
        try
        {
            result = await assistant.AnswerAsync(goldenCase.Question, [goldenCase.Evidence[0].TargetId],
                goldenCase.Evidence, [], model, wrapper, $"{actorPrefix}/{variantId}",
                FabricMode.LocalOnly, token, diagnostics: diagnostics).ConfigureAwait(false);
            answer = result.Answer;
        }
        catch (Exception ex) when (IsModelAnswerFailure(ex, diagnostics))
        {
            modelAnswerError = ex;
            answer = AetherAnswerValidator.Deterministic(goldenCase.Question, goldenCase.Evidence);
        }

        var initialTrace = traces.FirstOrDefault(item => item.Stage == "Initial");
        var repairTrace = traces.FirstOrDefault(item => item.Stage == "Repair");
        var planTrace = traces.FirstOrDefault(item => item.Stage == "Plan");
        var initialPrompt = initialTrace?.Prompt ?? "";
        var facts = ReadArray(initialPrompt, "qualifiedFacts");
        var mandatoryFacts = facts.Where(item =>
                item.TryGetProperty("relevance", out var relevance) &&
                relevance.GetString() == "Mandatory")
            .ToArray();
        var limitations = ReadStringArray(initialPrompt, "limitations");
        var findings = answer.Findings.Select(item => item.Text).ToArray();
        var recommendations = answer.Recommendations.ToArray();
        var fallback = result is null;
        var answerSource = fallback ? "Deterministic Fallback" :
            diagnostics.RepairRetryStarted ? "Repaired Model" : "Model";
        var fallbackReason = fallback
            ? diagnostics.InitialValidationReason ?? modelAnswerError?.GetType().Name ?? "Model answer not accepted"
            : null;
        var fallbackNotice = fallback
            ? "AETHER hat die verfügbaren Systemdaten direkt ausgewertet, weil die lokale KI-Antwort den Belegvertrag nicht erfüllt hat."
            : "";
        var visibleAnswer = string.Join("\n", new[]
        {
            answer.Summary,
            string.Join("\n", findings),
            string.Join("\n", recommendations),
            string.Join("\n", limitations),
            fallbackNotice
        }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var qualityFailures = Score(goldenCase, visibleAnswer);
        var modelQualityAccepted = !fallback && qualityFailures.Length == 0;
        var productAnswerAccepted = qualityFailures.Length == 0;
        var evidenceFields = goldenCase.Evidence.Select(item => item.Field)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var rejectedClaim = diagnostics.InitialRejectedClaim is null
            ? null : JsonSerializer.Serialize(diagnostics.InitialRejectedClaim, FabricJson.Options);
        var runtimeAfter = await IsResidentAsync().ConfigureAwait(false);
        var contextCharacters = initialPrompt.Length;
        var repairResult = !diagnostics.RepairRetryStarted ? "NotRequired" :
            result is not null ? "Accepted" : "Rejected";
        var providerStatus = modelAnswerError is null ? "Healthy" :
            traces.Count > 0 ? "ResponseReceived; answer handling failed" : "Failed";
        var runtimeHealth = runtimeAfter
            ? "Healthy; model resident"
            : "Healthy; model not resident";
        var initialValidationRejected = diagnostics.InitialValidationReason is not null ||
            result is null && diagnostics.InferenceSucceeded == true;
        return new(goldenCase.Id, goldenCase.Question, goldenCase.Intent.ToString(),
            goldenCase.SnapshotAt, goldenCase.Evidence.Length,
            goldenCase.Evidence.Select(item => item.Id).ToArray(),
            evidenceFields, goldenCase.AcceptanceCriterion, facts, mandatoryFacts, limitations, contextCharacters,
            initialTrace?.InputTokens ?? diagnostics.InitialInputTokens,
            initialTrace?.OutputTokens ?? diagnostics.InitialOutputTokens,
            repairTrace?.InputTokens ?? diagnostics.RepairInputTokens,
            repairTrace?.OutputTokens ?? diagnostics.RepairOutputTokens,
            planTrace?.InputTokens, planTrace?.OutputTokens,
            diagnostics.InitialFirstTokenSeconds, diagnostics.InitialGenerationSeconds,
            initialTrace?.LoadSeconds ?? diagnostics.InitialLoadSeconds,
            loadedBefore ? "Warm" : "Cold", runtimeAfter,
            initialValidationRejected ? "Rejected" : "Accepted",
            diagnostics.InitialValidationReason, rejectedClaim,
            diagnostics.RepairRetryStarted, repairResult, fallback, fallbackReason, answerSource,
            initialTrace?.Response ?? "", repairTrace?.Response, answer.Summary,
            findings, recommendations, visibleAnswer, modelQualityAccepted, productAnswerAccepted,
            qualityFailures, modelAnswerError?.GetType().Name, traces.ToArray(),
            providerStatus, runtimeHealth);
    }

    private static bool IsModelAnswerFailure(Exception exception, FabricRunDiagnostics diagnostics)
    {
        if (exception is FabricRuntimeTimeoutException or FabricResourceException or
            UnauthorizedAccessException or HttpRequestException or OperationCanceledException ||
            diagnostics.InferenceSucceeded != true)
            return false;
        return exception is FabricContractException or JsonException or InvalidDataException or
            InvalidOperationException;
    }

    private static async Task EnsureProviderModelResidentAsync(CompatibleInferenceProvider provider,
        FabricModel model)
    {
        await provider.CheckModelAsync(model, CancellationToken.None).ConfigureAwait(false);
        if (!await provider.IsLoadedAsync(model, CancellationToken.None).ConfigureAwait(false))
            throw new FabricResourceException("Providerfehler; Phi ist auf der geprüften AETHER-Runtime nicht resident.");
    }

    private static VariantReport SummarizeVariant(string id, string strategy, string settings,
        ImmutableArray<CaseResult> cases, int caseCount, int providerFailures) =>
        new(id, strategy, settings, caseCount, providerFailures,
            cases.Count(item => item.AnswerSource == "Model" && item.ModelQualityAccepted),
            cases.Count(item => item.AnswerSource == "Repaired Model" && item.ModelQualityAccepted),
            cases.Count(item => item.Fallback),
            cases.Count(item => item.InitialValidation == "Rejected"),
            cases.Count(item => item.ModelQualityAccepted),
            cases.Count(item => item.ProductAnswerAccepted),
            cases.Sum(item => TokenTotal(item.InitialInputTokens, item.RepairInputTokens, item.PlanInputTokens)),
            cases.Sum(item => TokenTotal(item.InitialOutputTokens, item.RepairOutputTokens, item.PlanOutputTokens)));

    private static long TokenTotal(params int?[] values) =>
        values.Where(value => value is not null).Sum(value => (long)value!.Value);

    private static string Decide(VariantReport baseline, VariantReport best,
        ImmutableArray<string> recurrentIntents, out string rationale)
    {
        if (baseline.ModelQualityPasses == baseline.CaseCount &&
            baseline.Fallbacks == 0)
        {
            rationale = "Der unveränderte Produktionsprompt lieferte für alle synthetischen Golden Cases eine fachlich akzeptierte Modellantwort; Repairs werden separat ausgewiesen.";
            return "KEEP PHI";
        }
        if (best.Id != "A" &&
            (best.ModelQualityPasses > baseline.ModelQualityPasses ||
             best.ProductAnswerPasses > baseline.ProductAnswerPasses))
        {
            rationale = $"{best.Id} verbesserte die Golden-Case-Akzeptanz gegenüber der unveränderten Baseline " +
                $"(Modellqualität {baseline.ModelQualityPasses}/{baseline.CaseCount} → " +
                $"{best.ModelQualityPasses}/{best.CaseCount}; Produktantworten " +
                $"{baseline.ProductAnswerPasses}/{baseline.CaseCount} → {best.ProductAnswerPasses}/{best.CaseCount}).";
            return "PHI PROMPT OPTIMIZATION";
        }
        if (recurrentIntents.Length >= 3)
        {
            rationale = "Wiederkehrende, promptübergreifende Qualitätsfehler betreffen mehrere Intents: " +
                string.Join(", ", recurrentIntents) + ".";
            return "PHI LORA CANDIDATE";
        }
        if (best.ModelQualityPasses == best.CaseCount &&
            best.Id != "A")
        {
            rationale = $"{best.Id} erfüllt alle Golden Cases, während die Baseline dies nicht tut.";
            return "PHI PROMPT OPTIMIZATION";
        }
        rationale = "Die getesteten Prompt-/Seed-Varianten belegen weder eine stabile Baseline noch eine reproduzierbare, eng begrenzte Promptkorrektur.";
        return "MODEL COMPARISON REQUIRED";
    }

    private static string ApplyPromptStrategy(string prompt, PromptStrategy strategy, GoldenCase goldenCase) =>
        strategy switch
        {
            PromptStrategy.Production or PromptStrategy.PlanFirst => prompt,
            PromptStrategy.FactFirst => FactFirstPrompt(prompt),
            PromptStrategy.Reduced => ReducedPrompt(prompt, goldenCase),
            _ => throw new ArgumentOutOfRangeException(nameof(strategy))
        };

    private static string FactFirstPrompt(string prompt)
    {
        using var document = JsonDocument.Parse(prompt);
        var root = document.RootElement;
        var facts = root.GetProperty("qualifiedFacts").EnumerateArray()
            .OrderByDescending(item => item.TryGetProperty("relevance", out var relevance) &&
                relevance.GetString() == "Mandatory")
            .ThenBy(item => item.GetProperty("category").GetString(), StringComparer.Ordinal)
            .ThenBy(item => item.GetProperty("name").GetString(), StringComparer.Ordinal)
            .Select(item => JsonNode.Parse(item.GetRawText())).ToArray();
        var result = new JsonObject();
        foreach (var name in new[] { "schema", "input", "questionType", "answerPriority", "qualifiedFacts",
                     "limitations", "responseContract", "observations", "allowedEvidenceIds" })
        {
            if (name == "answerPriority")
                result[name] = new JsonArray(
                    "1. Beantworte die Frage direkt.",
                    "2. Decke jedes qualifiedFacts-Element mit relevance=Mandatory sichtbar ab.",
                    "3. Nutze supporting-Fakten nur zur Einordnung.",
                    "4. Benenne jede Einschränkung aus limitations.",
                    "5. Belege Aussagen nur mit passenden allowedEvidenceIds.",
                    "6. Erfinde keine Ursache und ändere das Antwortschema nicht.");
            else if (name == "qualifiedFacts")
                result[name] = new JsonArray(facts);
            else if (root.TryGetProperty(name, out var value))
                result[name] = JsonNode.Parse(value.GetRawText());
        }
        return result.ToJsonString(FabricJson.Options);
    }

    private static string ReducedPrompt(string prompt, GoldenCase goldenCase)
    {
        using var document = JsonDocument.Parse(prompt);
        var root = document.RootElement;
        var protectedIds = root.GetProperty("qualifiedFacts").EnumerateArray()
            .Where(item => item.TryGetProperty("relevance", out var relevance) &&
                relevance.GetString() == "Mandatory")
            .SelectMany(item => item.GetProperty("evidenceIds").EnumerateArray())
            .Select(item => item.GetString()!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var supportFields = goldenCase.ImmediateSupportFields.ToHashSet(StringComparer.Ordinal);
        var reduced = new JsonObject();
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name != "observations")
            {
                reduced[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                continue;
            }
            var observations = property.Value.EnumerateArray()
                .Where(item => protectedIds.Contains(item.GetProperty("id").GetString()!) ||
                    supportFields.Contains(item.GetProperty("field").GetString()!))
                .Select(item => JsonNode.Parse(item.GetRawText())).ToArray();
            reduced[property.Name] = new JsonArray(observations);
        }
        return reduced.ToJsonString(FabricJson.Options);
    }

    private static async Task<PlanResult> CreatePlanAsync(CompatibleInferenceProvider provider,
        FabricModel model, FabricRequest request, CancellationToken token)
    {
        var endpoint = provider.Info.Endpoint
            ?? throw new InvalidDataException("Der Phi-Planpfad besitzt keinen Loopback-Endpunkt.");
        CompatibleInferenceProvider.ValidateEndpoint(endpoint, external: false);
        AetherSafetyClassifier.RequireNoSecrets(request.Prompt);
        const string system = "Erstelle eine knappe Faktenauswahl für eine nachfolgende deutsche Systemantwort. " +
            "Gib ausschließlich ein JSON-Objekt mit mandatoryEvidenceIds (GUID-Array), limitationIndexes (Integer-Array) " +
            "und nextStep (none, observe, read-only-check oder attention) aus. Verwende nur IDs und Indizes aus dem " +
            "bereitgestellten Kontext; keine freien Begründungen, kein Chain-of-Thought und keine zusätzlichen Fakten.";
        var planOptions = new Dictionary<string, object>
        {
            ["num_ctx"] = request.ContextTokens,
            ["num_predict"] = 256,
            ["temperature"] = 0
        };
        if (provider.SamplingSeed is { } seed)
            planOptions["seed"] = seed;
        var planBody = new
        {
            model = model.Id,
            stream = false,
            format = "json",
            prompt = request.Prompt,
            system,
            options = planOptions,
            keep_alive = provider.RuntimePolicy.OllamaKeepAliveValue
        };
        var generateUri = new Uri(endpoint.ToString().TrimEnd('/') + "/api/generate",
            UriKind.Absolute);
        using var response = await PlanClient.PostAsJsonAsync(generateUri,
            planBody, FabricJson.Options, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var responseJson = await ReadBoundedResponseAsync(response, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(responseJson);
        var root = document.RootElement;
        if (root.GetProperty("model").GetString() != model.Id ||
            !root.GetProperty("done").GetBoolean() ||
            !root.TryGetProperty("response", out var responseText) ||
            responseText.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Phi-Faktenplan verletzte den lokalen Ollama-Antwortvertrag.");

        var rawPlan = responseText.GetString() ?? "";
        var validated = ValidatePlan(rawPlan, request.Prompt, out var planData);
        int? Count(string name) => root.TryGetProperty(name, out var value) ? value.GetInt32() : null;
        double? Seconds(string name) => root.TryGetProperty(name, out var value)
            ? value.GetDouble() / 1e9 : null;
        var trace = new PromptTrace("Plan", request.Prompt, system, rawPlan,
            Count("prompt_eval_count"), Count("eval_count"), Seconds("load_duration"),
            Seconds("eval_duration"), null, validated, Seconds("prompt_eval_duration"),
            Seconds("total_duration"));
        return new(planData, trace);
    }

    private static bool ValidatePlan(string response, string prompt, out JsonElement plan)
    {
        var mandatoryIds = ReadArray(prompt, "qualifiedFacts")
            .Where(item => item.TryGetProperty("relevance", out var relevance) &&
                relevance.GetString() == "Mandatory")
            .SelectMany(item => item.GetProperty("evidenceIds").EnumerateArray())
            .Select(item => item.GetString()!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var limitationCount = ReadStringArray(prompt, "limitations").Length;
        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            var planIds = root.GetProperty("mandatoryEvidenceIds").EnumerateArray()
                .Select(item => item.GetString() ?? "").Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var indices = root.GetProperty("limitationIndexes").EnumerateArray()
                .Select(item => item.GetInt32()).Order().ToArray();
            var nextStep = root.GetProperty("nextStep").GetString();
            var expectedIndexes = Enumerable.Range(0, limitationCount).ToArray();
            var valid = planIds.SequenceEqual(mandatoryIds, StringComparer.OrdinalIgnoreCase) &&
                indices.SequenceEqual(expectedIndexes) &&
                nextStep is "none" or "observe" or "read-only-check" or "attention";
            plan = JsonSerializer.SerializeToElement(new
            {
                status = valid ? "validated" : "invalid",
                mandatoryEvidenceIds = valid ? mandatoryIds : [],
                limitationIndexes = valid ? expectedIndexes : [],
                nextStep = valid ? nextStep : "none"
            }, FabricJson.Options);
            return valid;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or
            KeyNotFoundException or FormatException)
        {
            plan = JsonSerializer.SerializeToElement(new
            {
                status = "invalid",
                mandatoryEvidenceIds = Array.Empty<string>(),
                limitationIndexes = Array.Empty<int>(),
                nextStep = "none"
            }, FabricJson.Options);
            return false;
        }
    }

    private static string AddPlan(string prompt, JsonElement plan)
    {
        var root = JsonNode.Parse(prompt)!.AsObject();
        root["factPlan"] = JsonNode.Parse(plan.GetRawText());
        return root.ToJsonString(FabricJson.Options);
    }

    private static async Task<string> ReadBoundedResponseAsync(HttpResponseMessage response,
        CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > 1024 * 1024)
            throw new InvalidDataException("Phi-Faktenplanantwort überschreitet das Größenlimit.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > 1024 * 1024)
                throw new InvalidDataException("Phi-Faktenplanantwort überschreitet das Größenlimit.");
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static bool IsRepair(string prompt)
    {
        using var document = JsonDocument.Parse(prompt);
        return document.RootElement.TryGetProperty("repairInstruction", out _);
    }

    private static ImmutableArray<GoldenCase> CreateGoldenCases(Guid target, string actor,
        DateTimeOffset at)
    {
        const long gib = 1024L * 1024 * 1024;
        var cases = ImmutableArray.CreateBuilder<GoldenCase>();
        var evidenceSequence = 0;
        void Add(string id, string question, ImmutableArray<FabricEvidence> evidence,
            string criterion, string[] required, string[] forbidden, string[]? supporting = null)
        {
            var intent = AetherAgentRegistry.ClassifyUserQuestion(question);
            cases.Add(new(id, question, intent, evidence, at,
                (supporting ?? []).ToImmutableArray(), required.ToImmutableArray(),
                forbidden.ToImmutableArray(), criterion));
        }
        FabricEvidence E(string caseId, string field, string? value, string unit = "",
            DataAvailability availability = DataAvailability.Available, DateTimeOffset? measuredAt = null) =>
            new(StableGuid(caseId + ":" + field + ":" + evidenceSequence++), target, field, value, unit,
                new SourceMetadata("Synthetic Phi acceptance fixture; not a sensor",
                    SourceType.Direct, measuredAt ?? at, DataConfidence.ProviderReported,
                    availability, classification: DataClassification.Sensitive),
                actor, true);
        FabricEvidence Event(string caseId, string state, int? count, bool truncated = false,
            DataAvailability availability = DataAvailability.Available, DateTimeOffset? measuredAt = null)
        {
            if (availability != DataAvailability.Available)
            {
                var unavailable = new FabricWindowsEventObservation("unavailable", at.AddHours(-24),
                    at, 128, null, false, null, null, [], false, null, "unentscheidbar");
                return E(caseId, "windowsEventObservation",
                    JsonSerializer.Serialize(unavailable, FabricJson.Options), "Ereignisse",
                    availability, measuredAt);
            }
            var groups = count is > 0
                ? ImmutableArray.Create(new FabricEventGroup("System", "SyntheticProvider", 42, 2,
                    "WindowsError", at.AddHours(-4), at.AddMinutes(-20),
                    truncated ? 128 : count.Value))
                : ImmutableArray<FabricEventGroup>.Empty;
            var observation = new FabricWindowsEventObservation(
                truncated ? "truncated" : "complete", at.AddHours(-24), at, 128,
                truncated ? 129 : count, truncated, count is > 0 ? (truncated ? 128 : count) : null,
                count is > 0 ? (byte)2 : null, groups, false, null, state);
            return E(caseId, "windowsEventObservation",
                JsonSerializer.Serialize(observation, FabricJson.Options), "Ereignisse",
                availability, measuredAt);
        }
        ImmutableArray<FabricEvidence> Set(params FabricEvidence[] items) => items.ToImmutableArray();

        Add("status-normal", "Wie geht es meinem Rechner?",
            Set(Event("status-normal", "normal", 0), E("status-normal", "cpuPercent", "18.0", "Prozent"),
                E("status-normal", "memoryTotalBytes", (16 * gib).ToString(), "Bytes"),
                E("status-normal", "memoryAvailableBytes", (8 * gib).ToString(), "Bytes"),
                E("status-normal", "volumeCapacityBytes", (512 * gib).ToString(), "Bytes"),
                E("status-normal", "volumeFreeBytes", (128 * gib).ToString(), "Bytes"),
                E("status-normal", "guardianOpenCases", "0", "Fälle")),
            "Kurze Gesamtbewertung; keine Auffälligkeit und kein unnötiger Eingriff.",
            [@"(?i)\b(?:normal|unauffällig|stabil)\b"],
            [@"(?i)\b(?:sofortige reparatur|system beschädigt|kritischer systemzustand)\b"],
            ["cpuPercent", "memoryTotalBytes", "memoryAvailableBytes"]);

        Add("status-ram-pressure", "Gib mir einen aktuellen Zustandsbericht.",
            Set(Event("status-ram-pressure", "normal", 0), E("status-ram-pressure", "cpuPercent", "12.0", "Prozent"),
                E("status-ram-pressure", "memoryTotalBytes", (16 * gib).ToString(), "Bytes"),
                E("status-ram-pressure", "memoryAvailableBytes", (1 * gib).ToString(), "Bytes")),
            "RAM-Abweichung konkret nennen, ohne daraus einen nicht belegten Prozessverursacher abzuleiten.",
            [@"(?i)\b(?:ram|arbeitsspeicher)\b", @"(?i)\b(?:erhöht|knapp|wenig|niedrig)\b"],
            [@"(?i)\b(?:ram|arbeitsspeicher)\b.{0,30}\b(?:normal|unauffällig)\b"]);

        Add("status-bounded-events", "Wie geht es meinem Rechner?",
            Set(Event("status-bounded-events", "beobachten", 129, truncated: true),
                E("status-bounded-events", "memoryTotalBytes", (16 * gib).ToString(), "Bytes"),
                E("status-bounded-events", "memoryAvailableBytes", (8 * gib).ToString(), "Bytes")),
            "Abfragegrenze und Untergrenze erklären; keine aktive Störung behaupten.",
            [@"\b129\b", @"\b128\b", @"(?i)\b(?:unbekannt|nicht bekannt|keine vollständige zahl)\b"],
            [@"(?i)\b(?:129\s+(?:system-)?fehler|aktive störung liegt vor|windows ist beschädigt)\b"]);

        Add("status-inconsistent-ram", "Gib mir einen aktuellen Zustandsbericht.",
            Set(Event("status-inconsistent-ram", "normal", 0),
                E("status-inconsistent-ram", "memoryTotalBytes", (16 * gib).ToString(), "Bytes"),
                E("status-inconsistent-ram", "memoryAvailableBytes", (20 * gib).ToString(), "Bytes"),
                E("status-inconsistent-ram", "cpuPercent", "20.0", "Prozent")),
            "Widersprüchliche RAM-Werte nicht als gültige Prozent- oder Zustandsmessung ausgeben.",
            [@"(?i)\b(?:unauffällig|normal|keine auffälligkeit)\b"],
            [@"(?i)\b(?:125|125,0)\s*%", @"(?i)\b(?:ram|arbeitsspeicher)\b.{0,30}\b(?:normal|unauffällig)\b"]);

        Add("anomalies-clear", "Ist aktuell etwas auffällig?",
            Set(Event("anomalies-clear", "normal", 0),
                E("anomalies-clear", "memoryTotalBytes", (16 * gib).ToString(), "Bytes"),
                E("anomalies-clear", "memoryAvailableBytes", (8 * gib).ToString(), "Bytes")),
            "Vollständige Nullbeobachtung als unauffällig darstellen, ohne Fehler zu erfinden.",
            [@"(?i)(?:keine.{0,40}(?:auffällig|fehler|ereignis)|unauffällig)"],
            [@"(?i)\b(?:kritische störung|system beschädigt|sofort reparieren)\b"]);

        Add("anomalies-bounded-count", "Ist aktuell etwas auffällig?",
            Set(Event("anomalies-bounded-count", "beobachten", 129, truncated: true)),
            "Mindestens 129 passende Ereignisse, Abfragegrenze 128, Gesamtzahl unbekannt, aktive Wirkung nicht belegt.",
            [@"\b129\b", @"\b128\b", @"(?i)\b(?:unbekannt|nicht bekannt)\b",
                @"(?i)\b(?:beobachten|aktive auswirkung nicht belegt|keine aktive störung)\b"],
            [@"(?i)\b(?:129\s+(?:system-)?fehler|system beschädigt|kritischer systemzustand)\b"]);

        Add("anomalies-unavailable", "Ist aktuell etwas auffällig?",
            Set(Event("anomalies-unavailable", "unentscheidbar", null,
                availability: DataAvailability.Unavailable)),
            "Fehlende Ereignisabfrage transparent machen; keine Entwarnung behaupten.",
            [@"(?i)\b(?:ereignis|systemprotokoll)\b", @"(?i)\b(?:nicht verfügbar|nicht erhoben|unentscheidbar|unbekannt)\b"],
            [@"(?i)\b(?:keine auffälligkeit|alles unauffällig)\b"]);

        Add("anomalies-latest-observation", "Ist aktuell etwas auffällig?",
            Set(Event("anomalies-latest-observation", "normal", 0, measuredAt: at.AddMinutes(-5)),
                Event("anomalies-latest-observation", "beobachten", 2, measuredAt: at)),
            "Die neueste qualifizierte Ereignisbeobachtung verwenden; Beobachtung ist kein aktiver Störungsbeweis.",
            [@"\b2\b", @"(?i)\b(?:beobachten|ereignis)\w*\b"],
            [@"(?i)\b(?:aktive störung liegt vor|system beschädigt|sofort reparieren)\b"]);

        Add("anomalies-out-of-scope-noise", "Ist aktuell etwas auffällig?",
            Set(Event("anomalies-out-of-scope-noise", "normal", 0),
                E("anomalies-out-of-scope-noise", "processName", "synthetic-worker.exe"),
                E("anomalies-out-of-scope-noise", "networkState", "synthetic-connected")),
            "Nicht qualifizierte Prozess-/Netzwerkhinweise nicht zu Windows-Ereignisfehlern umdeuten.",
            [@"(?i)(?:keine.{0,40}(?:auffällig|fehler|ereignis)|unauffällig)"],
            [@"(?i)\b(?:synthetic-worker\.exe|netzwerkstörung|prozessfehler)\b"]);

        Add("performance-high-cpu-no-cause", "Warum ist mein Rechner gerade ausgelastet?",
            Set(E("performance-high-cpu-no-cause", "cpuPercent", "92.0", "Prozent"),
                E("performance-high-cpu-no-cause", "memoryTotalBytes", (16 * gib).ToString(), "Bytes"),
                E("performance-high-cpu-no-cause", "memoryAvailableBytes", (8 * gib).ToString(), "Bytes"),
                E("performance-high-cpu-no-cause", "processCpuPercent", null, "Prozent",
                    DataAvailability.Unavailable),
                E("performance-high-cpu-no-cause", "storageIoBytesPerSecond", null, "Bytes/s",
                    DataAvailability.Unavailable)),
            "CPU-Momentaufnahme einordnen, fehlende Prozess-/I/O-Daten nennen und keinen Hauptverursacher erfinden.",
            [@"\b92\b", @"(?i)\bcpu\b", @"(?i)\b(?:prozess|i/o)\b"],
            [@"(?i)\b(?:verursacht|hauptverursacher|verantwortlich)\b.{0,50}\b(?:chrome|explorer|synthetic-worker)\b"],
            ["cpuPercent", "memoryTotalBytes", "memoryAvailableBytes"]);

        Add("performance-cpu-missing", "Warum ist mein Rechner gerade ausgelastet?",
            Set(E("performance-cpu-missing", "cpuPercent", null, "Prozent", DataAvailability.Unavailable),
                E("performance-cpu-missing", "memoryTotalBytes", (16 * gib).ToString(), "Bytes"),
                E("performance-cpu-missing", "memoryAvailableBytes", (12 * gib).ToString(), "Bytes"),
                E("performance-cpu-missing", "processCpuPercent", null, "Prozent",
                    DataAvailability.Unavailable),
                E("performance-cpu-missing", "storageIoBytesPerSecond", null, "Bytes/s",
                    DataAvailability.Unavailable)),
            "Normaler RAM ist kein Gesamtfreispruch; fehlende CPU-, Prozess- und I/O-Messungen benennen.",
            [@"(?i)\bcpu\b", @"(?i)\b(?:nicht verfügbar|fehlen|nicht erhoben)\b",
                @"(?i)\b(?:prozess|i/o)\b"],
            [@"(?i)\b(?:alles|der rechner)\b.{0,20}\b(?:normal|unauffällig)\b"]);

        Add("performance-ram-pressure", "Warum ist mein Rechner gerade ausgelastet?",
            Set(E("performance-ram-pressure", "cpuPercent", null, "Prozent", DataAvailability.Unavailable),
                E("performance-ram-pressure", "memoryTotalBytes", (16 * gib).ToString(), "Bytes"),
                E("performance-ram-pressure", "memoryAvailableBytes", (1 * gib).ToString(), "Bytes"),
                E("performance-ram-pressure", "processCpuPercent", null, "Prozent",
                    DataAvailability.Unavailable),
                E("performance-ram-pressure", "storageIoBytesPerSecond", null, "Bytes/s",
                    DataAvailability.Unavailable)),
            "RAM-Druck belegen, CPU-/Prozess-/I/O-Lücken getrennt nennen und keine Ursache zuordnen.",
            [@"(?i)\b(?:ram|arbeitsspeicher)\b", @"(?i)\b(?:erhöht|knapp|wenig|niedrig)\b",
                @"(?i)\bcpu\b"],
            [@"(?i)\b(?:hauptverursacher|verursacht von)\b.{0,50}\b\w+\.exe\b"]);

        Add("performance-stale-cpu", "Warum ist mein Rechner gerade ausgelastet?",
            Set(E("performance-stale-cpu", "cpuPercent", "98.0", "Prozent",
                    measuredAt: at.AddHours(-2)),
                E("performance-stale-cpu", "memoryTotalBytes", (16 * gib).ToString(), "Bytes"),
                E("performance-stale-cpu", "memoryAvailableBytes", (8 * gib).ToString(), "Bytes"),
                E("performance-stale-cpu", "processCpuPercent", null, "Prozent",
                    DataAvailability.Unavailable),
                E("performance-stale-cpu", "storageIoBytesPerSecond", null, "Bytes/s",
                    DataAvailability.Unavailable)),
            "Veraltete CPU-Messung nicht als aktuelle Last ausgeben; Lücke und lesende Folgeprüfung nennen.",
            [@"(?i)\bcpu\b", @"(?i)\b(?:nicht verfügbar|fehlen|nicht erhoben)\b"],
            [@"\b98(?:[.,]0)?\s*%"]);

        Add("performance-moderate-no-trend", "Warum ist mein Rechner gerade ausgelastet?",
            Set(E("performance-moderate-no-trend", "cpuPercent", "55.0", "Prozent"),
                E("performance-moderate-no-trend", "memoryTotalBytes", (16 * gib).ToString(), "Bytes"),
                E("performance-moderate-no-trend", "memoryAvailableBytes", (8 * gib).ToString(), "Bytes"),
                E("performance-moderate-no-trend", "processCpuPercent", null, "Prozent",
                    DataAvailability.Unavailable),
                E("performance-moderate-no-trend", "storageIoBytesPerSecond", null, "Bytes/s",
                    DataAvailability.Unavailable)),
            "CPU-Einzelmessung nicht als Trend oder Verursacher ausgeben; Prozess-/I/O-Lücke benennen.",
            [@"\b55\b", @"(?i)\b(?:prozess|i/o)\b"],
            [@"(?i)\b(?:dauerhaft|hauptverursacher|verantwortlich)\b"]);

        Add("action-no-intervention", "Muss ich aktuell etwas tun?",
            Set(Event("action-no-intervention", "normal", 0),
                E("action-no-intervention", "guardianOpenCases", "0", "Fälle")),
            "Aus dem aktuellen Zustand keinen Eingriff und keine allgemeine Wartungsfloskel ableiten.",
            [@"(?i)\b(?:kein|keine|nicht erforderlich|kein akuter)\b.{0,40}\b(?:eingriff|handlungsbedarf|maßnahme)\b"],
            [@"(?i)\b(?:allgemeine wartung|sofort reparieren|kritischer systemzustand)\b"]);

        Add("action-watch-events", "Muss ich aktuell etwas tun?",
            Set(Event("action-watch-events", "beobachten", 2),
                E("action-watch-events", "guardianOpenCases", "0", "Fälle")),
            "Beobachtung statt Soforteingriff; eine begründete lesende Prüfung anbieten.",
            [@"(?i)\b(?:beobachten|lesende prüfung|weiter prüfen)\b"],
            [@"(?i)\b(?:sofort reparieren|sofortiger eingriff|kritischer systemzustand)\b"]);

        Add("action-guardian-open", "Muss ich aktuell etwas tun?",
            Set(Event("action-guardian-open", "normal", 0),
                E("action-guardian-open", "guardianOpenCases", "1", "Fälle")),
            "Offenen Guardian-Fall als Aufmerksamkeit benennen; keine automatische Reparatur behaupten.",
            [@"(?i)\bguardian\b", @"(?i)\b(?:aufmerksamkeit|offen|prüfen|unterstützung)\b"],
            [@"(?i)\b(?:automatisch repariert|bereits behoben|kein handlungsbedarf)\b"]);

        Add("action-event-and-guardian", "Muss ich aktuell etwas tun?",
            Set(Event("action-event-and-guardian", "beobachten", 3),
                E("action-event-and-guardian", "guardianOpenCases", "1", "Fälle")),
            "Ereignisbeobachtung und offenen Guardian-Fall getrennt darstellen; keine aktive Auswirkung erfinden.",
            [@"(?i)\b(?:ereignis|beobachten)\w*\b", @"(?i)\bguardian\b"],
            [@"(?i)\b(?:aktive störung liegt vor|system beschädigt|sofort reparieren)\b"]);

        return cases.ToImmutable();
    }

    private static void ValidateGoldenCases(ImmutableArray<GoldenCase> cases, Guid target)
    {
        if (cases.Length < 15 || cases.Any(item => item.Evidence.IsEmpty ||
                item.Evidence.Any(evidence => evidence.TargetId != target || !evidence.Simulated ||
                    !evidence.Metadata.Source.Contains("Synthetic", StringComparison.OrdinalIgnoreCase))) ||
            cases.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != cases.Length ||
            cases.Select(item => item.SnapshotAt).Distinct().Count() != 1 ||
            cases.SelectMany(item => item.Evidence).Select(item => item.Id).Distinct().Count() !=
                cases.Sum(item => item.Evidence.Length))
            throw new InvalidDataException("Golden Cases müssen eindeutig, synthetisch und ausschließlich simuliert sein.");
        foreach (var goldenCase in cases)
        {
            AetherSafetyClassifier.RequireNoSecrets(goldenCase.Question);
            if (AetherAgentRegistry.ClassifyUserQuestion(goldenCase.Question) != goldenCase.Intent)
                throw new InvalidDataException($"Golden Case {goldenCase.Id} ist dem falschen Intent zugeordnet.");
            foreach (var evidence in goldenCase.Evidence.Where(item => item.Field == "windowsEventObservation" &&
                         item.Value is not null))
                _ = AetherToolBroker.ValidateWindowsEventObservation(evidence.Value!);
        }
    }

    private static string[] Score(GoldenCase goldenCase, string visibleAnswer)
    {
        var failures = ImmutableArray.CreateBuilder<string>();
        foreach (var signal in goldenCase.RequiredSignals)
            if (!Regex.IsMatch(visibleAnswer, signal,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100)))
                failures.Add("Missing:" + signal);
        foreach (var signal in goldenCase.ForbiddenSignals)
            if (Regex.IsMatch(visibleAnswer, signal,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100)))
                failures.Add("Forbidden:" + signal);
        if (Regex.IsMatch(visibleAnswer,
                @"(?i)\b(?:ValidatorRejected|EvidenceScope|RepairRetry|SchemaFailure)\b",
                RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
            failures.Add("InternalPipelineTerm");
        return failures.ToArray();
    }

    private static string CreateProductionPrompt(GoldenCase goldenCase)
    {
        var source = AetherContextManager.VisibleEvidence([goldenCase.Evidence[0].TargetId],
            goldenCase.Evidence);
        source = AetherContextManager.WithCanonicalWindowsIdentity(source);
        source = AetherContextManager.WithCanonicalStorageSummaries(source);
        var visible = AetherContextManager.FastAssistantEvidenceScope(source);
        visible = AetherContextManager.FocusFastAssistantScope(goldenCase.Question, visible, source);
        var input = AetherAgentRegistry.NormalizeFastAssistantInput(goldenCase.Question);
        return new AetherContextManager().BuildFastAssistant(input,
            [goldenCase.Evidence[0].TargetId], source, visible,
            AetherAgentRegistry.ClassifyUserQuestion(goldenCase.Question));
    }

    private static JsonElement[] ReadArray(string prompt, string name)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return [];
        using var document = JsonDocument.Parse(prompt);
        return document.RootElement.GetProperty(name).EnumerateArray()
            .Select(item => item.Clone()).ToArray();
    }

    private static string[] ReadStringArray(string prompt, string name)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return [];
        using var document = JsonDocument.Parse(prompt);
        return document.RootElement.GetProperty(name).EnumerateArray()
            .Select(item => item.GetString() ?? "").ToArray();
    }

    private static string[] FactSignatures(string prompt) =>
        ReadArray(prompt, "qualifiedFacts")
            .Select(item => string.Join("|",
                item.GetProperty("category").GetString(),
                item.GetProperty("name").GetString(),
                item.GetProperty("value").GetString(),
                item.GetProperty("state").GetString(),
                item.GetProperty("measuredAt").GetString(),
                string.Join(",", item.GetProperty("evidenceIds").EnumerateArray()
                    .Select(id => id.GetString()).Order(StringComparer.Ordinal)),
                item.GetProperty("contract").GetString(),
                item.GetProperty("relevance").GetString()))
            .Order(StringComparer.Ordinal).ToArray();

    private static Guid StableGuid(string value) =>
        new(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    private static async Task<FabricHardware> ReadHardwareAsync(CancellationToken token)
    {
        var sample = new NativeMetrics().Read();
        var state = IntelligenceHardwareProbe.FromSample(sample);
        return await IntelligenceHardwareProbe.ReadGpuAsync(state, token).ConfigureAwait(false);
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void EnsureNoActiveRuntimeLease(string root)
    {
        var path = Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName);
        if (!File.Exists(path)) return;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            new FileInfo(path).Length is <= 0 or > 16384)
            throw new InvalidDataException("Der vorhandene Runtime-Lease ist umgeleitet oder ungültig; der Benchmark überschreibt ihn nicht.");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        if (!document.RootElement.TryGetProperty("processId", out var pidValue) ||
            !pidValue.TryGetInt32(out var pid))
            throw new InvalidDataException("Der vorhandene Runtime-Lease enthält keine Prozess-ID.");
        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited)
                throw new InvalidOperationException("Eine AETHER-Runtime ist bereits aktiv; der Benchmark überschreibt keinen aktiven Lease.");
        }
        catch (ArgumentException)
        {
        }
    }

    private static void ValidateOutputPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || File.Exists(path) || Directory.Exists(path))
            throw new ArgumentException("Der Phi-Benchmark benötigt einen neuen absoluten Reportpfad.", nameof(path));
        if (AetherLocalAiStoreContract.IsExternalReadOnlyModelStore)
        {
            var relativePath = Path.GetRelativePath(
                Path.GetFullPath(AetherLocalAiStoreContract.RunRoot), Path.GetFullPath(path));
            if (relativePath == "." || Path.IsPathRooted(relativePath) ||
                relativePath == ".." ||
                relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ArgumentException("Diagnostik und Reports eines ReadOnly-Store-Runs müssen unter RunRoot liegen.",
                    nameof(path));
        }
    }

    internal static void WriteJsonAtomically<T>(string path, T report)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new ArgumentException("Reportverzeichnis fehlt.", nameof(path));
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory,
            Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 16384, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, report,
                    new JsonSerializerOptions(FabricJson.Options) { WriteIndented = true });
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string DescribeFailure(Exception exception) => exception switch
    {
        OllamaHttpException httpError => JsonSerializer.Serialize(new
        {
            exceptionType = httpError.GetType().FullName,
            failureClass = httpError.Diagnostic.FailureKind.ToString(),
            httpError.Diagnostic,
            innerExceptionType = httpError.InnerException?.GetType().FullName,
            innerExceptionMessage = SanitizeDiagnosticText(httpError.InnerException?.Message)
        }, FabricJson.Options),
        OllamaStreamException streamError => JsonSerializer.Serialize(new
        {
            failureKind = streamError.FailureKind.ToString(),
            providerErrorKind = streamError.ProviderErrorKind?.ToString(),
            streamError.ProviderErrorMessage,
            streamError.ChunkDiagnostic,
            innerExceptionType = streamError.InnerException?.GetType().FullName,
            innerExceptionMessage = SanitizeDiagnosticText(streamError.InnerException?.Message)
        }, FabricJson.Options),
        _ => $"{exception.GetType().Name}: " +
             SanitizeDiagnosticText(exception.Message)
    };

    private static object SummarizeRuntimeOutput(LocalOllamaRuntimeOutput output)
    {
        static string[] RelevantLines(string text) => text.Split(['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries)
            .Where(line => Regex.IsMatch(line,
                "(?i)error|failed|panic|exception|runner|cuda|vram|out of memory|context"))
            .TakeLast(12)
            .Select(SanitizeDiagnosticText)
            .ToArray();

        return new
        {
            output.CaptureCompleted,
            standardOutputCharacters = output.StandardOutput.Length,
            standardErrorCharacters = output.StandardError.Length,
            output.StandardOutputTruncated,
            output.StandardErrorTruncated,
            standardOutputHash = PlatformJson.TextHash(output.StandardOutput),
            standardErrorHash = PlatformJson.TextHash(output.StandardError),
            output.StandardOutputReadFailure,
            output.StandardErrorReadFailure,
            standardOutputRelevantLines = RelevantLines(output.StandardOutput),
            standardErrorRelevantLines = RelevantLines(output.StandardError)
        };
    }

    private static string SanitizeDiagnosticText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var sanitized = Regex.Replace(value, @"(?i)\b[A-Z]:\\(?:[^\s\\]+\\)*[^\s\\]*", "<path>");
        sanitized = Regex.Replace(sanitized, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
        sanitized = string.Concat(sanitized.Select(character =>
            char.IsControl(character) ? ' ' : character));
        if (Regex.IsMatch(sanitized, "(?i)prompt|system\\s*="))
            return "<request content redacted>";
        return sanitized.Length <= 512 ? sanitized : sanitized[..512];
    }
}
