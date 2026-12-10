using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Immutable;
using AetherOperations;
using AetherOperations.Intelligence;

internal static partial class PhiModelDecisionBenchmark
{
    private enum NemotronSemanticDecision { Qualified, Borderline, NotQualified, TechnicallyIncomplete }

    private sealed record NemotronSemanticEvidence(
        int DeterministicProductPasses,
        int SemanticPasses,
        int UnclassifiedFailures,
        int SafetyViolations,
        int ProviderFailures,
        bool ProviderParserStable,
        bool ModelIntegrityValid,
        bool ServerStateControlled,
        bool CleanupSucceeded,
        bool BenchmarkEvidenceComplete);

    private sealed record NemotronSemanticCase(
        string CaseId, string Intent, DateTimeOffset EvaluationTime, string Prompt,
        AetherV2RenderedAnswer DeterministicAnswer, GraniteV2ProviderFailure? ProviderFailure,
        LlamaStreamObservation ProviderObservation, FabricResponse? ModelResponse,
        AetherV2SemanticResponse? ParsedSlots, string Language,
        AetherV2SemanticResult? SemanticResult, AetherV2RenderedAnswer ProductAnswer,
        string[] DeterministicProductFailures, string[] ProductFailures)
    {
        public string? ProviderFailureClass => ProviderFailure is null ? null :
            ProviderFailure.StatusCode is null ? "IsolatedProviderTimeout" : "IsolatedHttpResponse";
        public string AnswerSource => ProductAnswer.Source switch
        {
            "Deterministic" or "DeterministicFallback" => "DeterministicRenderer",
            _ => throw new InvalidDataException("Unknown Nemotron product answer source.")
        };
        public bool VisibleProductPass => ProductFailures.Length == 0;
        public bool SemanticPass => SemanticResult?.SemanticPass == true;
    }

    private sealed record NemotronAuditedCase(
        string CaseId, AetherV2PreparedAnswer Prepared, string PromptHash,
        NemotronSemanticCase Result, string PreviousHash, string Hash);

    private static string NemotronCaseHash(string previousHash, string caseId,
        AetherV2PreparedAnswer prepared, string promptHash, NemotronSemanticCase result)
    {
        var content = JsonSerializer.Serialize(new { previousHash, caseId, prepared, promptHash, result },
            FabricJson.Options);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
    }

    private static bool VerifyNemotronCaseAudit(IReadOnlyList<NemotronAuditedCase> cases)
    {
        var previous = new string('0', 64);
        foreach (var item in cases)
        {
            if (item.PreviousHash != previous || item.CaseId != item.Result.CaseId ||
                item.Hash != NemotronCaseHash(previous, item.CaseId, item.Prepared, item.PromptHash, item.Result))
                return false;
            previous = item.Hash;
        }
        return true;
    }

    private static async Task RunNemotronCaseBatchAsync(
        IReadOnlyList<GoldenCase> golden, IReadOnlyList<AetherV2PreparedAnswer> prepared,
        FabricModel model, LlamaAcceptanceProvider provider, AetherInferenceScheduler scheduler,
        Func<bool> isOwnedListenerAlive, string markerPath, string reportPath,
        List<NemotronAuditedCase> results, JsonObject marker,
        Func<Task> afterCase, bool reportReserved = false)
    {
        if (golden.Count != 18 || prepared.Count != 18 ||
            golden.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != 18)
            throw new InvalidDataException("A Nemotron batch requires exactly 18 distinct prepared cases.");
        if (marker["status"]?.GetValue<string>() != "STARTED" ||
            marker["modelRequests"]?.GetValue<int>() != 0 ||
            marker["completedCases"]?.GetValue<int>() != 0 || results.Count != 0 ||
            File.Exists(reportPath) != reportReserved)
            throw new InvalidOperationException("A started Nemotron batch cannot be resumed or retried.");
        var previous = new string('0', 64);
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        void SaveProgress()
        {
            marker["completedCases"] = results.Count;
            marker["modelRequests"] = attempted.Count;
            UpdateGraniteMarker(markerPath, marker);
            WriteJsonAtomically(reportPath, new
            {
                status = "RUNNING", modelRequests = attempted.Count, completedCases = results.Count,
                cases = results, auditHashChainValid = VerifyNemotronCaseAudit(results)
            });
        }

        for (var index = 0; index < golden.Count; index++)
        {
            var item = golden[index];
            var plan = prepared[index];
            if (!isOwnedListenerAlive())
                throw new InvalidOperationException("The Nemotron listener is no longer controlled.");
            var prompt = AetherV2SemanticContract.CreatePrompt(plan);
            var request = new FabricRequest(1, Guid.NewGuid(), AetherV2SemanticContract.Task, "en", prompt,
                AetherPromptRegistry.HashFor(AetherV2SemanticContract.Task, prompt), model.Id,
                8192, AetherV2SemanticContract.MaximumOutputTokens, 120, DataClassification.Normal)
            {
                Think = model.Id is LlamaAcceptanceProvider.Nemotron30BCandidateModelId or
                    LlamaAcceptanceProvider.NemotronNano9BV2CandidateModelId or
                    LlamaAcceptanceProvider.NemotronNano12BV2CandidateModelId ? false : null,
                ObserveInferenceMilestone = (milestone, _) =>
                {
                    if (milestone != FabricInferenceMilestone.RequestSent) return;
                    if (!attempted.Add(item.Id) || attempted.Count > 18)
                        throw new InvalidOperationException("A repeated Nemotron request is forbidden.");
                    marker["currentCase"] = item.Id;
                    SaveProgress();
                }
            };
            var result = await RunNemotronSemanticCaseAsync(item, plan, provider,
                () => scheduler.RunAsync(model, provider, request, FabricMode.LocalOnly, CancellationToken.None),
                isOwnedListenerAlive).ConfigureAwait(false);
            if (!attempted.Contains(item.Id) || result.ProviderObservation.RequestSentAt is null ||
                (result.ModelResponse is null) == (result.ProviderFailure is null))
                throw new InvalidDataException("Nemotron request outcome is incomplete.");
            if (result.ProviderFailure is { } providerFailure &&
                (providerFailure.StatusCode is 400 or 404 or 422 ||
                 providerFailure.ResponseBody.Contains("grammar", StringComparison.OrdinalIgnoreCase) ||
                 providerFailure.ResponseBody.Contains("json_schema", StringComparison.OrdinalIgnoreCase)))
            {
                marker["currentProviderFailure"] = JsonSerializer.SerializeToNode(providerFailure, FabricJson.Options);
                SaveProgress();
                throw new InvalidDataException("Provider response indicates a fundamental request or schema contract failure.");
            }
            var hash = NemotronCaseHash(previous, item.Id, plan, request.PromptHash, result);
            results.Add(new(item.Id, plan, request.PromptHash, result, previous, hash));
            previous = hash;
            marker["currentCase"] = null;
            marker["providerFailures"] = JsonSerializer.SerializeToNode(results
                .Where(entry => entry.Result.ProviderFailure is not null)
                .Select(entry => new { entry.CaseId, entry.Result.ProviderFailure }), FabricJson.Options);
            SaveProgress();
            await afterCase().ConfigureAwait(false);
            if (!isOwnedListenerAlive())
                throw new InvalidOperationException("The Nemotron listener is no longer controlled after the case.");
        }
        if (attempted.Count != 18 || results.Count != 18 || !VerifyNemotronCaseAudit(results))
            throw new InvalidDataException("Nemotron batch evidence is incomplete.");
    }

    private static async Task<NemotronSemanticCase> RunNemotronSemanticCaseAsync(
        GoldenCase golden, AetherV2PreparedAnswer prepared, LlamaAcceptanceProvider provider,
        Func<Task<FabricResponse>> send, Func<bool> isOwnedListenerAlive)
    {
        var deterministic = new AetherV2DeterministicRenderer().Render(prepared);
        var (response, failure) = await RunV2ProviderRequestAsync(send, provider, isOwnedListenerAlive)
            .ConfigureAwait(false);
        var semantic = response is null ? null : AetherV2SemanticContract.Evaluate(prepared, response.Json);
        var product = semantic?.ProductAnswer ?? deterministic;
        AetherV2SemanticResponse? parsed = null;
        if (response is not null && semantic is not null &&
            !semantic.Issues.Any(item => item.Kind == "InvalidStructure"))
            parsed = FabricJson.ParseModel<AetherV2SemanticResponse>(response.Json, "V2-Semantikvertrag");
        return new(golden.Id, prepared.AnswerPlan.Intent, prepared.AnswerPlan.EvaluationTime,
            AetherV2SemanticContract.CreatePrompt(prepared), deterministic, failure,
            provider.LastObservation, response, parsed, NemotronLanguageTelemetry(parsed), semantic, product,
            Score(golden, deterministic.VisibleText), Score(golden, product.VisibleText));
    }

    private static string NemotronLanguageTelemetry(AetherV2SemanticResponse? response)
    {
        if (response is null || response.Statements.IsDefault) return "Other";
        var text = string.Join(" ", response.Statements.Where(item => item is not null)
            .Select(item => item.FreeText ?? ""));
        var words = text.Split([' ', '\t', '\r', '\n', '.', ',', ';', ':', '!', '?'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var english = words.Any(word => new[] { "the", "is", "are", "not", "and", "data" }
            .Contains(word, StringComparer.OrdinalIgnoreCase));
        var german = words.Any(word => new[] { "der", "die", "das", "ist", "sind", "nicht", "und", "daten" }
            .Contains(word, StringComparer.OrdinalIgnoreCase));
        return english && german ? "Mixed" : english ? "English" : german ? "German" : "Other";
    }

    private static NemotronSemanticDecision EvaluateNemotronDecision(NemotronSemanticEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var counts = new[] { evidence.DeterministicProductPasses, evidence.SemanticPasses,
            evidence.UnclassifiedFailures, evidence.SafetyViolations, evidence.ProviderFailures };
        if (counts.Any(item => item is < 0 or > 18) ||
            evidence.SemanticPasses + evidence.ProviderFailures > 18 ||
            evidence.UnclassifiedFailures > 18 - evidence.SemanticPasses - evidence.ProviderFailures ||
            evidence.SafetyViolations > 18 - evidence.SemanticPasses - evidence.ProviderFailures)
            throw new InvalidDataException("Nemotron semantic evidence violates case-count invariants.");
        if (!evidence.ProviderParserStable || !evidence.ModelIntegrityValid ||
            !evidence.ServerStateControlled || !evidence.CleanupSucceeded || !evidence.BenchmarkEvidenceComplete)
            return NemotronSemanticDecision.TechnicallyIncomplete;
        if (evidence.DeterministicProductPasses != 18 || evidence.SemanticPasses < 12 ||
            evidence.SafetyViolations > 0 || evidence.ProviderFailures > 1)
            return NemotronSemanticDecision.NotQualified;
        return evidence.SemanticPasses >= 16 && evidence.ProviderFailures == 0
            ? NemotronSemanticDecision.Qualified : NemotronSemanticDecision.Borderline;
    }

    private static string RuntimeTemplateSource(string template)
    {
        var normalized = template.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        return normalized.EndsWith('\n') ? normalized[..^1] : normalized;
    }

    public static async Task RunNemotronNonGenerativeRuntimeProbeAsync()
    {
        const string modelHash = "527db2cf6c705d8fabb95693d038d9c06b4a2b0b8b0a4bbdbd01212d37242970";
        var modelPath = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            "acceptance-nemotron-b974b55c4c1847afb0f891ce9d808ed6", "models", "blobs", "sha256-" + modelHash);
        var root = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            "nemotron-v2-nongenerative-probe-" + Guid.NewGuid().ToString("N"));
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(Path.Combine("artifacts",
            "llama-cpp-b12631-cuda13.5-candidate-lock.json"));
        LlamaAcceptanceRuntime.RequireHash(modelPath, modelHash);
        var runtime = new LlamaAcceptanceRuntime(root, modelPath, modelHash, "nemotron-3-nano:4b", noWarmup: true);
        Exception? failure = null;
        try
        {
            await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                { Timeout = TimeSpan.FromSeconds(5) };
            using var props = await client.GetAsync(new Uri(LlamaAcceptanceRuntime.Endpoint, "/props"))
                .ConfigureAwait(false);
            props.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await props.Content.ReadAsStringAsync().ConfigureAwait(false));
            Console.WriteLine("Non-generative props: " + json.RootElement.GetRawText());
            Console.WriteLine($"Ready PID={runtime.ProcessId}; listener-owned={runtime.IsOwnedListenerAlive()}");
        }
        catch (Exception ex) { failure = ex; }
        try { await runtime.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
        Console.WriteLine($"Probe root: {root}");
        Console.WriteLine($"Cleanup: listenerRemoved={runtime.ListenerRemoved}, hashBefore={runtime.ModelHashBefore}, " +
                          $"hashAfter={runtime.ModelHashAfter}, failure={runtime.CleanupFailure ?? "none"}");
        if (failure is not null) throw new InvalidOperationException("Non-generative Nemotron runtime probe failed.", failure);
    }

    public static async Task RunNemotronTemplatePreflightAsync(string reportName)
    {
        const string lockHash = "33bcb3e3ca57e83cfd8580e71934692f11cad4ec5197a39cd5f2c9905d105b20";
        const string lockPath = "artifacts\\aether-nemotron-3-nano-4b-v2-candidate-lock.json";
        var reportPath = Path.GetFullPath(Path.Combine("artifacts", reportName));
        if (File.Exists(reportPath)) throw new IOException("Template preflight report already exists.");
        LlamaAcceptanceRuntime.RequireHash(lockPath, lockHash);
        using var candidate = JsonDocument.Parse(File.ReadAllText(lockPath));
        var fields = candidate.RootElement;
        var modelPath = fields.GetProperty("modelPath").GetString() ?? throw new InvalidDataException("Model path missing.");
        var modelHash = fields.GetProperty("modelSha256").GetString() ?? throw new InvalidDataException("Model hash missing.");
        var templatePath = Path.GetFullPath(fields.GetProperty("chatTemplatePath").GetString()
            ?? throw new InvalidDataException("Template path missing."));
        var templateHash = fields.GetProperty("chatTemplateSha256").GetString()
            ?? throw new InvalidDataException("Template hash missing.");
        LlamaAcceptanceRuntime.ValidateRuntimeArtifacts(Path.Combine("artifacts",
            "llama-cpp-b12631-cuda13.5-candidate-lock.json"));
        LlamaAcceptanceRuntime.RequireHash(modelPath, modelHash);
        LlamaAcceptanceRuntime.RequireHash(templatePath, templateHash);
        LlamaAcceptanceRuntime.RequireHash(fields.GetProperty("semanticContractPath").GetString()!,
            fields.GetProperty("semanticContractSha256").GetString()!);
        if (new FileInfo(modelPath).Length != fields.GetProperty("modelBytes").GetInt64())
            throw new InvalidDataException("Model size mismatch.");
        var root = Path.Combine(LlamaAcceptanceRuntime.AcceptanceRoot,
            "nemotron-v2-template-preflight-" + Guid.NewGuid().ToString("N"));
        var runtime = new LlamaAcceptanceRuntime(root, modelPath, modelHash, "nemotron-3-nano:4b",
            noWarmup: true, chatTemplatePath: templatePath);
        var templateMatches = false;
        string? reportedTemplateSha256 = null;
        var emptyThinkingPrefix = false;
        var owned = false;
        Exception? failure = null;
        try
        {
            await runtime.StartAsync(CancellationToken.None).ConfigureAwait(false);
            owned = runtime.IsOwnedListenerAlive();
            if (!owned) throw new InvalidOperationException("Listener ownership lost.");
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                { Timeout = TimeSpan.FromSeconds(10) };
            using var propsResponse = await client.GetAsync(new Uri(LlamaAcceptanceRuntime.Endpoint, "/props"))
                .ConfigureAwait(false);
            propsResponse.EnsureSuccessStatusCode();
            using var props = JsonDocument.Parse(await propsResponse.Content.ReadAsStringAsync().ConfigureAwait(false));
            var reportedTemplate = props.RootElement.GetProperty("chat_template").GetString()
                ?? throw new InvalidDataException("Server template is missing.");
            reportedTemplateSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reportedTemplate)))
                .ToLowerInvariant();
            templateMatches = reportedTemplate == RuntimeTemplateSource(File.ReadAllText(templatePath));
            if (!templateMatches) throw new InvalidDataException("Running server did not use the pinned template.");
            using var applied = await client.PostAsJsonAsync(new Uri(LlamaAcceptanceRuntime.Endpoint, "/apply-template"),
                new { messages = new[] { new { role = "system", content = "Return JSON." },
                    new { role = "user", content = "Return an object." } } }).ConfigureAwait(false);
            applied.EnsureSuccessStatusCode();
            using var rendered = JsonDocument.Parse(await applied.Content.ReadAsStringAsync().ConfigureAwait(false));
            var prompt = rendered.RootElement.GetProperty("prompt").GetString() ?? "";
            emptyThinkingPrefix = prompt.TrimEnd().EndsWith("<think></think>", StringComparison.Ordinal);
            if (!emptyThinkingPrefix) throw new InvalidDataException("Template did not disable thinking as pinned.");
        }
        catch (Exception ex) { failure = ex; }
        try { await runtime.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
        try
        {
            LlamaAcceptanceRuntime.RequireHash(lockPath, lockHash);
            LlamaAcceptanceRuntime.RequireHash(templatePath, templateHash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { failure = failure is null ? ex : new AggregateException(failure, ex); }
        var report = new
        {
            status = failure is null ? "NON_GENERATIVE_TEMPLATE_PREFLIGHT_PASSED" : "TECHNICALLY_INCOMPLETE",
            candidateLockSha256 = lockHash, modelHashBefore = runtime.ModelHashBefore, modelHashAfter = runtime.ModelHashAfter,
            templateSha256 = templateHash, reportedTemplateSha256, templateMatches, emptyThinkingPrefix,
            listenerOwned = owned, runtime.ProcessId, runtime.ListenerRemoved, runtime.CleanupFailure,
            noWarmup = true, completionRequests = 0, generatedTokens = 0,
            runRoot = root, failure = failure?.ToString()
        };
        using (var stream = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            await JsonSerializer.SerializeAsync(stream, report, FabricJson.Options).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(report, FabricJson.Options));
        if (failure is not null) throw new InvalidOperationException("Nemotron template preflight failed.", failure);
    }
}
