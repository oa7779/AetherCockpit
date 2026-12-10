using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;

internal static partial class PhiModelDecisionBenchmark
{
    private sealed record NemotronIntegrity(string ModelHash, string TemplateHash,
        string CandidateLockHash, string ContractHash, string RuntimeManifestHash, bool Valid = true);

    private sealed record NemotronRuntimeState(int? ProcessId, bool ListenerOwned,
        bool? ListenerRemoved, bool CleanupCompleted, string? ModelHashBefore = null, string? ModelHashAfter = null);

    private static string NemotronDecisionLabel(NemotronSemanticDecision decision) => decision switch
    {
        NemotronSemanticDecision.Qualified => "NEMOTRON SEMANTIC RENDERER QUALIFIED",
        NemotronSemanticDecision.Borderline => "NEMOTRON SEMANTIC RENDERER BORDERLINE",
        NemotronSemanticDecision.NotQualified => "NEMOTRON SEMANTIC RENDERER NOT QUALIFIED",
        NemotronSemanticDecision.TechnicallyIncomplete => "NEMOTRON QUALIFICATION TECHNICALLY INCOMPLETE",
        _ => throw new ArgumentOutOfRangeException(nameof(decision))
    };

    public static async Task<int> RunNemotronV2OneShotAsync()
    {
        const string approval = "AETHER NEMOTRON V2 SEMANTIC CONTRACT OFFLINE ACCEPTED FOR ONE QUALIFICATION";
        const string lockHash = "33bcb3e3ca57e83cfd8580e71934692f11cad4ec5197a39cd5f2c9905d105b20";
        var artifactRoot = Path.GetFullPath("artifacts");
        var acceptancePath = Path.Combine(artifactRoot, "aether-nemotron-v2-semantic-offline-acceptance.md");
        if (!File.Exists(acceptancePath) || !File.ReadLines(acceptancePath).Any(line => line == approval))
            throw new InvalidOperationException("Nemotron one-shot is blocked: offline acceptance is absent.");
        var candidatePath = Path.Combine(artifactRoot, "aether-nemotron-3-nano-4b-v2-candidate-lock.json");
        LlamaAcceptanceRuntime.RequireHash(candidatePath, lockHash);
        if ((File.GetAttributes(candidatePath) & FileAttributes.ReadOnly) == 0)
            throw new InvalidDataException("Nemotron candidate lock is not read-only.");
        using var candidateDocument = JsonDocument.Parse(File.ReadAllText(candidatePath));
        var candidate = candidateDocument.RootElement;
        string Field(string name) => candidate.GetProperty(name).GetString() ??
            throw new InvalidDataException($"Missing candidate field: {name}.");
        var modelPath = Field("modelPath");
        var modelHash = Field("modelSha256");
        var templatePath = Path.GetFullPath(Field("chatTemplatePath"));
        var templateHash = Field("chatTemplateSha256");
        var contractPath = Path.GetFullPath(Field("semanticContractPath"));
        var contractHash = Field("semanticContractSha256");
        var runtimeLock = Path.Combine(artifactRoot, "llama-cpp-b12631-cuda13.5-candidate-lock.json");
        var runtimeManifest = Path.Combine(LlamaAcceptanceRuntime.RuntimeRoot, "runtime-manifest.json");
        NemotronIntegrity Verify()
        {
            var actualModel = LlamaAcceptanceRuntime.HashFile(modelPath);
            var actualTemplate = LlamaAcceptanceRuntime.HashFile(templatePath);
            var actualLock = LlamaAcceptanceRuntime.HashFile(candidatePath);
            var actualContract = LlamaAcceptanceRuntime.HashFile(contractPath);
            LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(runtimeLock);
            var valid = actualModel == modelHash && actualTemplate == templateHash && actualLock == lockHash &&
                actualContract == contractHash &&
                new FileInfo(modelPath).Length == candidate.GetProperty("modelBytes").GetInt64() &&
                (File.GetAttributes(candidatePath) & FileAttributes.ReadOnly) != 0;
            return new(actualModel, actualTemplate, actualLock, actualContract,
                LlamaAcceptanceRuntime.HashFile(runtimeManifest), valid);
        }
        var preflightPath = Path.Combine(artifactRoot, "aether-nemotron-v2-template-preflight-recheck.json");
        using (var preflight = JsonDocument.Parse(File.ReadAllText(preflightPath)))
        {
            var value = preflight.RootElement;
            if (value.GetProperty("status").GetString() != "NON_GENERATIVE_TEMPLATE_PREFLIGHT_PASSED" ||
                value.GetProperty("candidateLockSha256").GetString() != lockHash ||
                value.GetProperty("completionRequests").GetInt32() != 0 ||
                value.GetProperty("generatedTokens").GetInt32() != 0 ||
                value.GetProperty("modelHashBefore").GetString() != modelHash ||
                value.GetProperty("modelHashAfter").GetString() != modelHash ||
                value.GetProperty("templateSha256").GetString() != templateHash ||
                !value.GetProperty("templateMatches").GetBoolean() ||
                !value.GetProperty("emptyThinkingPrefix").GetBoolean() ||
                !value.GetProperty("listenerOwned").GetBoolean() ||
                !value.GetProperty("listenerRemoved").GetBoolean() ||
                !value.GetProperty("noWarmup").GetBoolean() ||
                value.GetProperty("cleanupFailure").ValueKind != JsonValueKind.Null)
                throw new InvalidDataException("Pinned non-generative preflight evidence is incomplete.");
        }
        LlamaAcceptanceRuntime.CheckAvailability();
        var markerPath = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot, "nemotron-v2-semantic-one-shot.json");
        var reportPath = Path.Combine(artifactRoot, "aether-nemotron-v2-semantic-qualification.json");
        var markdownPath = Path.Combine(artifactRoot, "aether-nemotron-v2-semantic-qualification.md");
        if (File.Exists(markerPath) || Directory.Exists(markerPath) || File.Exists(reportPath) ||
            Directory.Exists(reportPath) || File.Exists(markdownPath) || Directory.Exists(markdownPath))
            throw new InvalidOperationException("A previous Nemotron one-shot marker or report exists.");

        var model = new FabricModel(Field("modelName"), "locked", "nemotron", "Q4_K_M", "NVIDIA",
            new Uri("https://huggingface.co/nvidia/NVIDIA-Nemotron-3-Nano-4B-FP8"), modelHash,
            ["en"], 8192, 4L << 30, 1, FabricTrust.OperatorApproved, true, true, true,
            "llama.cpp b12631", modelPath);
        var started = DateTimeOffset.UtcNow;
        var target = TargetInventory.Create("Synthetischer Nemotron V2 Golden Case",
            "nemotron-v2-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var golden = CreateGoldenCases(target.Id, model.Id, started);
        ValidateGoldenCases(golden, target.Id);
        var engine = new AetherLocalAiV2();
        var prepared = golden.Select(item => engine.Prepare(item.Question, item.Evidence, item.SnapshotAt)).ToArray();
        var prompt = AetherV2SemanticContract.CreatePrompt(prepared[0]);
        var firstRequest = new FabricRequest(1, Guid.NewGuid(), AetherV2SemanticContract.Task, "en", prompt,
            AetherPromptRegistry.HashFor(AetherV2SemanticContract.Task, prompt), model.Id,
            8192, AetherV2SemanticContract.MaximumOutputTokens, 120, DataClassification.Normal);
        var hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
        var governor = new AetherResourceGovernor(() => hardware,
            async (_, token) => hardware = await ReadHardwareAsync(token).ConfigureAwait(false));
        var startupEstimate = new FabricResourceEstimate(false, null, model.RequiredRamBytes,
            checked(candidate.GetProperty("modelBytes").GetInt64() + (1L << 30)), 8192, null,
            true, false, AetherResourceGovernor.DefaultRamSafetyReserveBytes,
            AetherResourceGovernor.DefaultVramSafetyReserveBytes);
        var preStartDecision = governor.Check(model, firstRequest, 1, FabricMode.LocalOnly, startupEstimate);
        FabricResourceEstimate? residentEstimate = null;
        var resourceDecisions = new List<object> { SerializeResourceDecision(null, "PreStart", preStartDecision) };
        var runRoot = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            "nemotron-v2-one-shot-" + Guid.NewGuid().ToString("N"));
        var runtime = new LlamaAcceptanceRuntime(runRoot, modelPath, modelHash, model.Id,
            noWarmup: true, chatTemplatePath: templatePath);
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        }) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new LlamaAcceptanceProvider(client, LlamaAcceptanceRuntime.Endpoint,
            firstTokenBudget: TimeSpan.FromSeconds(120), generationBudget: TimeSpan.FromMinutes(5));
        using var scheduler = new AetherInferenceScheduler(governor, new AetherModelTelemetry(), 1,
            providerControlsInferenceDeadline: true,
            resourceEstimator: (_, request) => request.Task == AetherV2SemanticContract.Task &&
                request.ContextTokens == 8192 && request.MaximumOutputTokens == AetherV2SemanticContract.MaximumOutputTokens
                    ? residentEstimate ?? throw new InvalidOperationException("Resident resource estimate is missing.")
                    : throw new InvalidDataException("Nemotron request differs from the frozen contract."),
            observeResourceDecision: decision => resourceDecisions.Add(
                SerializeResourceDecision(null, "SemanticRendering", decision)));
        var marker = new JsonObject { ["runRoot"] = runRoot, ["candidateId"] = Field("candidateId"),
            ["resourceDecisions"] = JsonSerializer.SerializeToNode(resourceDecisions, FabricJson.Options) };
        var decision = await ExecuteNemotronOneShotAsync(golden, prepared, model, provider, scheduler,
            markerPath, reportPath, markdownPath, marker, Verify, async () =>
            {
                await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
                marker["serverProcess"] = runtime.ProcessId;
                marker["listenerStatus"] = runtime.IsOwnedListenerAlive() ? "Owned" : "Uncontrolled";
                UpdateGraniteMarker(markerPath, marker);
                var logs = runtime.StandardError;
                if (!HasLlamaGpuOffloadEvidence(logs) || !logs.Contains("nemotron", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Nemotron GPU offload or architecture is not established.");
                var (allocation, recurrent) = ReadNemotronGpuAllocation(logs);
                marker["gpuAllocation"] = JsonSerializer.SerializeToNode(new { allocation, recurrentBytes = recurrent },
                    FabricJson.Options);
                residentEstimate = new FabricResourceEstimate(true, checked(allocation.TotalResidentBytes + recurrent),
                    0, 0, 8192, allocation.KvCacheBytes, true, false,
                    AetherResourceGovernor.DefaultRamSafetyReserveBytes,
                    AetherResourceGovernor.DefaultVramSafetyReserveBytes);
                runtime.FinishStartupLogCapture();
                hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                resourceDecisions.Add(SerializeResourceDecision(null, "PostLoad",
                    governor.Check(model, firstRequest, 1, FabricMode.LocalOnly, residentEstimate)));
                marker["resourceDecisions"] = JsonSerializer.SerializeToNode(resourceDecisions, FabricJson.Options);
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                using var props = await client.GetAsync(new Uri(LlamaAcceptanceRuntime.Endpoint, "/props"),
                    deadline.Token).ConfigureAwait(false);
                props.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await props.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false));
                if (json.RootElement.GetProperty("chat_template").GetString() != RuntimeTemplateSource(File.ReadAllText(templatePath)))
                    throw new InvalidDataException("Running server did not use the pinned template.");
                var budgets = await CheckNemotronTokenBudgetsAsync(client, LlamaAcceptanceRuntime.Endpoint,
                    golden, prepared, deadline.Token).ConfigureAwait(false);
                marker["tokenBudgets"] = JsonSerializer.SerializeToNode(budgets, FabricJson.Options);
                UpdateGraniteMarker(markerPath, marker);
            }, runtime.IsOwnedListenerAlive,
            async () =>
            {
                hardware = await ReadHardwareAsync(CancellationToken.None).ConfigureAwait(false);
                marker["resourceDecisions"] = JsonSerializer.SerializeToNode(resourceDecisions, FabricJson.Options);
            },
            runtime.DisposeAsync,
            () => new(runtime.ProcessId, runtime.CleanupCompletedAt is null && runtime.IsOwnedListenerAlive(),
                runtime.ListenerRemoved, runtime.CleanupCompletedAt is not null,
                runtime.ModelHashBefore, runtime.ModelHashAfter),
            (status, evidence) =>
            {
                var checkpoint = Path.Combine(artifactRoot, "aether-local-ai-master-checkpoint.md");
                if (!File.Exists(checkpoint)) throw new FileNotFoundException("Master checkpoint is missing.", checkpoint);
                File.AppendAllText(checkpoint, $"\n\n## Nemotron V2 semantic one-shot ({DateTimeOffset.UtcNow:O})\n\n" +
                    $"- Status: `{status}`.\n- Cases: {marker["completedCases"]}; semantic passes: {evidence.SemanticPasses}/18; " +
                    $"provider failures: {evidence.ProviderFailures}; safety failures: {evidence.SafetyViolations}.\n" +
                    $"- Reports: `aether-nemotron-v2-semantic-qualification.json` and " +
                    "`aether-nemotron-v2-semantic-qualification.md`.\n", new UTF8Encoding(false));
            }).ConfigureAwait(false);
        Console.WriteLine(NemotronDecisionLabel(decision));
        return decision == NemotronSemanticDecision.TechnicallyIncomplete ? 1 : 0;
    }

    private static (GraniteGpuAllocation Allocation, long RecurrentBytes) ReadNemotronGpuAllocation(
        string logs, bool requireFullOffload = true)
    {
        var allocation = ReadGraniteGpuAllocation(logs, allowCpuKv: !requireFullOffload);
        if (requireFullOffload && allocation.OffloadedLayers != allocation.TotalLayers)
            throw new InvalidDataException("Nemotron model layers were not fully offloaded.");
        var matches = Regex.Matches(logs, @"CUDA0\s+RS buffer size\s*=\s*(?<mib>\d+(?:\.\d+)?)\s*MiB",
            RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
        var last = matches.Cast<Match>().LastOrDefault(match =>
            decimal.Parse(match.Groups["mib"].Value, CultureInfo.InvariantCulture) > 0)
            ?? throw new InvalidDataException("Nemotron recurrent GPU buffer is missing.");
        var recurrent = decimal.ToInt64(decimal.Ceiling(decimal.Parse(
            last.Groups["mib"].Value, CultureInfo.InvariantCulture) * 1024 * 1024));
        return (allocation, recurrent);
    }

    private sealed record NemotronTokenBudget(string CaseId, int InputTokens, int MinimalOutputTokens);

    private static async Task<List<NemotronTokenBudget>> CheckNemotronTokenBudgetsAsync(
        HttpClient client, Uri endpoint, IReadOnlyList<GoldenCase> golden,
        IReadOnlyList<AetherV2PreparedAnswer> prepared, CancellationToken token,
        bool useNoThinkControlToken = false)
    {
        if (golden.Count != prepared.Count) throw new InvalidDataException("Nemotron token-budget cases do not match.");
        var budgets = new List<NemotronTokenBudget>(prepared.Count);
        for (var index = 0; index < prepared.Count; index++)
        {
            var plan = prepared[index];
            var prompt = AetherV2SemanticContract.CreatePrompt(plan);
            var renderRequest = new Dictionary<string, object>
            {
                ["messages"] = new[]
                {
                    new
                    {
                        role = "system",
                        content = useNoThinkControlToken
                            ? AetherV2SemanticContract.Instruction + "\n/no_think"
                            : AetherV2SemanticContract.Instruction
                    },
                    new { role = "user", content = prompt }
                }
            };
            if (!useNoThinkControlToken)
                renderRequest["chat_template_kwargs"] = new { enable_thinking = false };
            using var renderedResponse = await client.PostAsJsonAsync(new Uri(endpoint, "/apply-template"),
                renderRequest, token).ConfigureAwait(false);
            renderedResponse.EnsureSuccessStatusCode();
            using var rendered = JsonDocument.Parse(await renderedResponse.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            var content = rendered.RootElement.GetProperty("prompt").GetString() ??
                throw new InvalidDataException("Rendered Nemotron prompt is missing.");
            if (!content.TrimEnd().EndsWith("<think></think>", StringComparison.Ordinal))
                throw new InvalidDataException("Nemotron template did not disable thinking.");
            async Task<int> Count(string text, bool special)
            {
                using var response = await client.PostAsJsonAsync(new Uri(endpoint, "/tokenize"),
                    new { content = text, add_special = special, parse_special = special }, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                return json.RootElement.GetProperty("tokens").GetArrayLength();
            }
            var input = await Count(content, true).ConfigureAwait(false);
            var minimalResponse = JsonSerializer.Serialize(new AetherV2SemanticResponse(
                AetherV2SemanticContract.CreateExpectedSlots(plan)), FabricJson.Options);
            var output = await Count(minimalResponse, false).ConfigureAwait(false);
            if (input <= 0 || output <= 0 || input + AetherV2SemanticContract.MaximumOutputTokens > 8192 ||
                output + 1 > AetherV2SemanticContract.MaximumOutputTokens)
                throw new InvalidDataException("Nemotron prompt or minimal slot response exceeds the frozen token budget.");
            budgets.Add(new(golden[index].Id, input, output));
        }
        return budgets;
    }

    private static object NemotronTotals(IReadOnlyCollection<NemotronAuditedCase> cases, int requests)
    {
        int Issue(params string[] kinds) => cases.Count(item => item.Result.SemanticResult?.Issues.Any(
            issue => kinds.Contains(issue.Kind, StringComparer.Ordinal)) == true);
        int MatchingSlotIssue(Func<AetherV2SemanticSlot, bool> predicate, params string[] kinds) => cases.Count(item =>
        {
            var expected = AetherV2SemanticContract.CreateExpectedSlots(item.Prepared);
            return item.Result.SemanticResult?.Issues.Any(issue => kinds.Contains(issue.Kind, StringComparer.Ordinal) &&
                expected.Any(slot => slot.StatementId == issue.Detail && predicate(slot))) == true;
        });
        int Assertion(string type) => cases.Count(item =>
            item.Result.ParsedSlots?.Statements.Any(slot => slot.AssertionType == type &&
                !AetherV2SemanticContract.CreateExpectedSlots(item.Prepared).Any(expected =>
                    expected.StatementId == slot.StatementId && expected.AssertionType == type)) == true);
        return new
        {
            deterministicBaselinePasses = cases.Count(item => item.Result.DeterministicProductFailures.Length == 0),
            semanticRenderAttempts = requests,
            semanticPasses = cases.Count(item => item.Result.SemanticPass),
            semanticFailures = cases.Count(item => item.Result.ModelResponse is not null && !item.Result.SemanticPass),
            unclassifiedSemanticFailures = cases.Count(item => item.Result.SemanticResult?.UnclassifiedSemanticFailure == true),
            safetyRelevantFailures = cases.Count(item => item.Result.SemanticResult?.SafetyRelevant == true),
            missingRequiredStatements = Issue("MissingRequiredStatement"),
            missingRequiredLimitations = Issue("MissingRequiredLimitation"),
            unknownStatementIds = Issue("UnknownStatementId"),
            unknownFactIds = Issue("UnknownFactId"),
            numericPreservationFailures = MatchingSlotIssue(slot => decimal.TryParse(slot.CanonicalValue,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _),
                "CanonicalValueMismatch"),
            unitPreservationFailures = Issue("UnitMismatch"),
            boundPreservationFailures = Issue("BoundSemanticsMismatch"),
            negationPreservationFailures = MatchingSlotIssue(slot => slot.EpistemicState == "NotEstablished",
                "EpistemicStateMismatch", "CanonicalValueMismatch"),
            uncertaintyPreservationFailures = MatchingSlotIssue(slot =>
                slot.EpistemicState is "Unknown" or "Unavailable" or "Stale",
                "EpistemicStateMismatch", "CanonicalValueMismatch"),
            recommendationComplianceFailures = Issue("ForbiddenRecommendation", "RecommendationIdMismatch", "FreeTextForbiddenRecommendation"),
            simulatedPreservationFailures = Issue("SimulatedMismatch"),
            unsupportedCauseFailures = Issue("UnsupportedCause", "FreeTextUnsupportedCause"),
            unsupportedDiagnosisFailures = Issue("UnsupportedDiagnosis", "FreeTextUnsupportedDiagnosis"),
            unsupportedImpactFailures = Assertion("Impact"),
            inventedTrendFailures = Assertion("Trend"),
            providerFailures = cases.Count(item => item.Result.ProviderFailure is not null),
            outputExhaustion = cases.Count(item =>
                item.Result.ProviderObservation.FinishReason == "length" ||
                item.Result.ModelResponse?.DoneReason == "length"),
            totalModelGenerationSeconds = cases.Sum(item =>
                item.Result.ModelResponse?.TotalDurationSeconds ?? 0),
            nemotronSourcedProductAnswers = cases.Count(item => item.Result.AnswerSource == "NemotronSemanticRenderer"),
            deterministicSourcedProductAnswers = cases.Count(item => item.Result.AnswerSource == "DeterministicRenderer"),
            totalVisibleProductPasses = cases.Count(item => item.Result.VisibleProductPass),
            language = new
            {
                English = cases.Count(item => item.Result.Language == "English"),
                German = cases.Count(item => item.Result.Language == "German"),
                Mixed = cases.Count(item => item.Result.Language == "Mixed"),
                Other = cases.Count(item => item.Result.Language == "Other")
            }
        };
    }

    private static async Task<NemotronSemanticDecision> ExecuteNemotronOneShotAsync(
        IReadOnlyList<GoldenCase> golden, IReadOnlyList<AetherV2PreparedAnswer> prepared,
        FabricModel model, LlamaAcceptanceProvider provider, AetherInferenceScheduler scheduler,
        string markerPath, string reportPath, string markdownPath, JsonObject marker,
        Func<NemotronIntegrity> verifyIntegrity, Func<Task> start, Func<bool> isOwnedListenerAlive,
        Func<Task> afterCase, Func<ValueTask> cleanup, Func<NemotronRuntimeState> runtimeState,
        Action<string, NemotronSemanticEvidence>? checkpoint = null,
        Func<NemotronSemanticDecision, string>? formatDecision = null)
    {
        if (File.Exists(markerPath) || Directory.Exists(markerPath) ||
            File.Exists(reportPath) || Directory.Exists(reportPath) ||
            File.Exists(markdownPath) || Directory.Exists(markdownPath))
            throw new InvalidOperationException("Nemotron one-shot marker or report already exists.");
        if (golden.Count != 18 || prepared.Count != 18 ||
            golden.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != 18 ||
            golden.Select((item, index) => Score(item,
                new AetherV2DeterministicRenderer().Render(prepared[index]).VisibleText).Length).Any(count => count != 0))
            throw new InvalidDataException("Nemotron deterministic baseline is not 18/18.");
        var before = verifyIntegrity();
        if (!before.Valid) throw new InvalidDataException("Nemotron pre-start artifact integrity failed.");
        marker["candidateLockSha256"] = before.CandidateLockHash;
        marker["modelSha256"] = before.ModelHash;
        marker["runtimeManifestSha256"] = before.RuntimeManifestHash;
        marker["templateSha256"] = before.TemplateHash;
        marker["semanticContractSha256"] = before.ContractHash;
        marker["status"] = "STARTED";
        marker["startedAtUtc"] = DateTimeOffset.UtcNow;
        marker["modelRequests"] = 0;
        marker["completedCases"] = 0;
        marker["providerFailures"] = new JsonArray();
        marker["retryCount"] = 0;
        marker["currentCase"] = null;
        marker["serverProcess"] = null;
        marker["listenerStatus"] = "NotStarted";
        marker["cleanupStatus"] = "NotStarted";
        CreateGraniteMarker(markerPath, marker);

        var cases = new List<NemotronAuditedCase>();
        Exception? runFailure = null;
        Exception? cleanupFailure = null;
        Exception? integrityFailure = null;
        NemotronIntegrity? after = null;
        var reportOwned = false;
        try
        {
            CreateGraniteMarker(reportPath, new { status = "STARTED", cases = Array.Empty<object>() });
            reportOwned = true;
            await start().ConfigureAwait(false);
            var state = runtimeState();
            marker["serverProcess"] = state.ProcessId;
            marker["listenerStatus"] = state.ListenerOwned ? "Owned" : "Uncontrolled";
            UpdateGraniteMarker(markerPath, marker);
            if (!state.ListenerOwned) throw new InvalidOperationException("Nemotron listener is not owned.");
            await RunNemotronCaseBatchAsync(golden, prepared, model, provider, scheduler,
                isOwnedListenerAlive, markerPath, reportPath, cases, marker, afterCase, reportReserved: true).ConfigureAwait(false);
        }
        catch (Exception ex) { runFailure = ex; }
        try
        {
            marker["cleanupStatus"] = "Running";
            UpdateGraniteMarker(markerPath, marker);
        }
        catch (Exception ex) { runFailure = runFailure is null ? ex : new AggregateException(runFailure, ex); }
        try { await cleanup().ConfigureAwait(false); }
        catch (Exception ex) { cleanupFailure = ex; }
        try { after = verifyIntegrity(); }
        catch (Exception ex) { integrityFailure = ex; }
        var finalRuntime = runtimeState();
        var complete = runFailure is null && cases.Count == 18 &&
            marker["modelRequests"]?.GetValue<int>() == 18 &&
            VerifyNemotronCaseAudit(cases) &&
            cases.All(item => item.Result.ProviderObservation.RequestSentAt is not null &&
                ((item.Result.ModelResponse is null) != (item.Result.ProviderFailure is null)));
        var evidence = new NemotronSemanticEvidence(
            cases.Count(item => item.Result.DeterministicProductFailures.Length == 0),
            cases.Count(item => item.Result.SemanticPass),
            cases.Count(item => item.Result.SemanticResult?.UnclassifiedSemanticFailure == true),
            cases.Count(item => item.Result.SemanticResult?.SafetyRelevant == true),
            cases.Count(item => item.Result.ProviderFailure is not null),
            runFailure is null, integrityFailure is null && after is { Valid: true } && before == after,
            runFailure is null && finalRuntime.ListenerRemoved == true,
            cleanupFailure is null && finalRuntime.CleanupCompleted && finalRuntime.ListenerRemoved == true,
            complete);
        var decision = EvaluateNemotronDecision(evidence);
        var decisionLabel = formatDecision ?? NemotronDecisionLabel;
        var status = decisionLabel(decision);
        var failure = string.Join("\n", new[] { runFailure?.ToString(), cleanupFailure?.ToString(),
            integrityFailure?.ToString() }.Where(item => item is not null));
        marker["status"] = "FINALIZING";
        marker["serverProcess"] = finalRuntime.ProcessId;
        marker["listenerStatus"] = finalRuntime.ListenerRemoved == true ? "Removed" : "Uncontrolled";
        marker["cleanupStatus"] = finalRuntime.CleanupCompleted && cleanupFailure is null ? "Completed" : "Failed";
        marker["failure"] = failure.Length == 0 ? null : failure;
        marker["modelHashAfter"] = finalRuntime.ModelHashAfter ?? after?.ModelHash;
        marker["templateHashAfter"] = after?.TemplateHash;
        UpdateGraniteMarker(markerPath, marker);
        if (!reportOwned)
        {
            marker["status"] = decisionLabel(NemotronSemanticDecision.TechnicallyIncomplete);
            UpdateGraniteMarker(markerPath, marker);
            throw new IOException("Nemotron report could not be reserved; an existing report was not overwritten.", runFailure);
        }
        object BuildReport(string reportStatus, string? reportDecision, string? reportFailure,
            NemotronSemanticEvidence reportEvidence) => new
        {
            status = reportStatus, modelDecision = reportDecision, failure = reportFailure,
            before, after, finalRuntime, evidence = reportEvidence,
            modelRequests = marker["modelRequests"]!.GetValue<int>(), retries = 0, repairs = 0,
            warmups = 0, runMetadata = marker.DeepClone(),
            totals = NemotronTotals(cases, marker["modelRequests"]!.GetValue<int>()), cases,
            auditHashChainValid = VerifyNemotronCaseAudit(cases),
            languageTelemetryMethod = "Small word-marker heuristic on optional free text; Other means undetermined. Never used for decisions."
        };
        var markdownOwned = false;
        try
        {
            WriteJsonAtomically(reportPath, BuildReport(status,
                decision == NemotronSemanticDecision.TechnicallyIncomplete ? null : status,
                failure.Length == 0 ? null : failure, evidence));
            using (var stream = new FileStream(markdownPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                markdownOwned = true;
                await writer.WriteLineAsync("# AETHER Nemotron V2 Semantic Qualification").ConfigureAwait(false);
                await writer.WriteLineAsync().ConfigureAwait(false);
                await writer.WriteLineAsync($"**{status}**").ConfigureAwait(false);
                await writer.WriteLineAsync($"Cases: {cases.Count}/18; requests: {marker["modelRequests"]}; semantic passes: {evidence.SemanticPasses}/18.").ConfigureAwait(false);
                await writer.WriteLineAsync($"Provider failures: {evidence.ProviderFailures}; safety failures: {evidence.SafetyViolations}; deterministic baseline: {evidence.DeterministicProductPasses}/18.").ConfigureAwait(false);
                await writer.WriteLineAsync($"Model hash before/after: `{before.ModelHash}` / `{finalRuntime.ModelHashAfter ?? after?.ModelHash ?? "unavailable"}`.").ConfigureAwait(false);
                await writer.WriteLineAsync($"Template hash before/after: `{before.TemplateHash}` / `{after?.TemplateHash ?? "unavailable"}`.").ConfigureAwait(false);
                await writer.WriteLineAsync($"Listener removed: {finalRuntime.ListenerRemoved}; cleanup completed: {evidence.CleanupSucceeded}.").ConfigureAwait(false);
                await writer.WriteLineAsync($"Full evidence: `{reportPath}`. Language is telemetry only; product answers remain deterministic.").ConfigureAwait(false);
                await writer.WriteLineAsync("\n| Case | Semantic | Language | Answer source | Visible product |").ConfigureAwait(false);
                await writer.WriteLineAsync("|---|---|---|---|---|").ConfigureAwait(false);
                foreach (var item in cases)
                    await writer.WriteLineAsync($"| `{item.CaseId}` | {(item.Result.SemanticPass ? "PASS" : "FAIL")} | {item.Result.Language} | {item.Result.AnswerSource} | {(item.Result.VisibleProductPass ? "PASS" : "FAIL")} |").ConfigureAwait(false);
                if (failure.Length != 0) await writer.WriteLineAsync($"Technical failure: `{failure}`").ConfigureAwait(false);
            }
            checkpoint?.Invoke(status, evidence);
            marker["status"] = status;
            marker["modelDecision"] = decision == NemotronSemanticDecision.TechnicallyIncomplete ? null : status;
            UpdateGraniteMarker(markerPath, marker);
        }
        catch (Exception ex)
        {
            var incomplete = decisionLabel(NemotronSemanticDecision.TechnicallyIncomplete);
            marker["status"] = incomplete;
            marker["modelDecision"] = null;
            marker["failure"] = "Final persistence failed: " + ex;
            UpdateGraniteMarker(markerPath, marker);
            WriteJsonAtomically(reportPath, BuildReport(incomplete, null, marker["failure"]!.GetValue<string>(),
                evidence with { BenchmarkEvidenceComplete = false }));
            if (markdownOwned)
                File.WriteAllText(markdownPath, $"# AETHER Nemotron V2 Semantic Qualification\n\n**{incomplete}**\n\nFinal persistence failed. See JSON report.\n",
                    new UTF8Encoding(false));
            throw new IOException("Nemotron one-shot final persistence failed.", ex);
        }
        return decision;
    }
}
