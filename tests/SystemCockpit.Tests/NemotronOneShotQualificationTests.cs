using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AetherOperations.Intelligence;

internal static partial class PhiModelDecisionBenchmark
{
    public static async Task<int> RunNemotronOneShotTestsAsync()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidDataException("Nemotron one-shot: " + message);
        }
        var at = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
        var target = Guid.Parse("a39be430-3f0b-48c1-8e51-a8db0dfc5d77");
        var golden = CreateGoldenCases(target, "synthetic-nemotron", at);
        var engine = new AetherLocalAiV2();
        var prepared = golden.Select(item => engine.Prepare(item.Question, item.Evidence, at)).ToArray();
        const string allocationLog = """
            CUDA0
            load_tensors: offloaded 43/43 layers to GPU
            load_tensors: CUDA0 model buffer size = 2428.65 MiB
            llama_kv_cache: CUDA0 KV buffer size = 128.00 MiB
            llama_memory_recurrent: CUDA0 RS buffer size = 81.09 MiB
            sched_reserve: CUDA0 compute buffer size = 123.67 MiB
            """;
        var (allocation, recurrent) = ReadNemotronGpuAllocation(allocationLog);
        Check(allocation.OffloadedLayers == 43 && recurrent > 81L * 1024 * 1024 &&
              allocation.TotalResidentBytes + recurrent > allocation.TotalResidentBytes,
            "Resident GPU accounting includes the recurrent buffer.");
        var partialOffloadRejected = false;
        try { _ = ReadNemotronGpuAllocation(allocationLog.Replace("43/43", "42/43", StringComparison.Ordinal)); }
        catch (InvalidDataException) { partialOffloadRejected = true; }
        Check(partialOffloadRejected, "Partial GPU offload cannot pass the resource gate.");
        var (partialAllocation, _) = ReadNemotronGpuAllocation(
            allocationLog.Replace("43/43", "16/43", StringComparison.Ordinal), requireFullOffload: false);
        Check(partialAllocation.OffloadedLayers == 16 && partialAllocation.TotalLayers == 43,
            "The 30B reference tier records valid partial GPU offload.");
        var cpuKvLog = allocationLog.Replace("43/43", "16/43", StringComparison.Ordinal)
            .Replace("CUDA0 KV buffer size", "CPU KV buffer size", StringComparison.Ordinal);
        var (cpuKvAllocation, _) = ReadNemotronGpuAllocation(cpuKvLog, requireFullOffload: false);
        Check(cpuKvAllocation.KvCacheBytes == 0 &&
              cpuKvAllocation.TotalResidentBytes == cpuKvAllocation.ModelWeightsBytes + cpuKvAllocation.ComputeBufferBytes,
            "Partial offload accounts for a measured CPU-only KV cache without charging GPU memory.");
        var missingKvRejected = false;
        try { _ = ReadNemotronGpuAllocation(cpuKvLog.Replace("CPU KV buffer size", "missing buffer", StringComparison.Ordinal), requireFullOffload: false); }
        catch (InvalidDataException) { missingKvRejected = true; }
        Check(missingKvRejected, "Partial offload still requires evidence of a KV buffer.");
        var languageSlots = AetherV2SemanticContract.CreateExpectedSlots(prepared[0]);
        foreach (var (text, language) in new[]
        {
            ("The data is simulated.", "English"), ("Die Daten sind simuliert.", "German"),
            ("Die data sind simulated.", "Mixed"), ("", "Other")
        })
        {
            var response = new AetherV2SemanticResponse(languageSlots.SetItem(0, languageSlots[0] with { FreeText = text }));
            Check(NemotronLanguageTelemetry(response) == language, "Language telemetry uses only optional free text.");
        }
        var model = new FabricModel(LlamaAcceptanceProvider.Nemotron30BCandidateModelId, "fixture", "fixture", "fixture", "fixture",
            new Uri("https://example.invalid"), new string('a', 64), ["en"], 8192, 4L << 30, 1L << 30,
            FabricTrust.OperatorApproved, true, true, true, "fixture");
        var now = DateTimeOffset.UtcNow;
        var hardware = new FabricHardware(now, 64L << 30, 32L << 30, "fixture", 16,
            "fixture-gpu", 24L << 30, 16L << 30, null, null, null, 0, "", "", "", "", "fixture", now);
        var estimate = new FabricResourceEstimate(true, 4L << 30, 0, 0, 8192, 1L << 30, true, false,
            AetherResourceGovernor.DefaultRamSafetyReserveBytes, AetherResourceGovernor.DefaultVramSafetyReserveBytes);
        using var scheduler = new AetherInferenceScheduler(new AetherResourceGovernor(() => hardware),
            new AetherModelTelemetry(), 1, providerControlsInferenceDeadline: true, resourceEstimator: (_, _) => estimate);
        var prefix = Path.Combine(Path.GetTempPath(), "aether-nemotron-oneshot-" + Guid.NewGuid().ToString("N"));
        var paths = new[] { prefix + ".marker", prefix + ".json", prefix + ".md",
            prefix + ".fatal.marker", prefix + ".fatal.json", prefix + ".fatal.md",
            prefix + ".model", prefix + ".template", prefix + ".cleanup.marker", prefix + ".cleanup.json",
            prefix + ".cleanup.md", prefix + ".integrity.marker", prefix + ".integrity.json", prefix + ".integrity.md" };
        var currentMarker = paths[0];
        var calls = 0;
        var fatal = false;
        var allPassing = false;
        var handler = new LlamaFixtureHandler(async (message, token) =>
        {
            calls++;
            using var request = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
            Check(request.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking")
                    .GetBoolean() == false &&
                  request.RootElement.GetProperty("reasoning_format").GetString() == "deepseek",
                "The Nemotron 30B provider request explicitly disables and separates reasoning.");
            using var persisted = JsonDocument.Parse(File.ReadAllText(currentMarker));
            Check(persisted.RootElement.GetProperty("modelRequests").GetInt32() == calls &&
                  persisted.RootElement.GetProperty("currentCase").GetString() == golden[calls - 1].Id,
                "The durable marker precedes each request.");
            if (fatal) return new HttpResponseMessage(HttpStatusCode.BadRequest)
                { Content = new StringContent("invalid json_schema") };
            if (!allPassing && calls == 1) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                { Content = new StringContent("isolated synthetic provider error") };
            var prompt = JsonNode.Parse(request.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!)!;
            var statements = prompt["statements"]!.DeepClone();
            if (!allPassing && calls == 2) statements[0]!["assertionType"] = "Unexpected";
            if (!allPassing && calls == 3) statements[0]!["freeText"] = "The data is simulated.";
            if (!allPassing && calls == 4) statements[0]!["recommendationId"] = "not-allowed";
            var response = new JsonObject { ["statements"] = statements }.ToJsonString();
            var chunk = JsonSerializer.Serialize(new { model = model.Id,
                choices = new[] { new { delta = new { content = response }, finish_reason = (string?)null } } });
            var final = JsonSerializer.Serialize(new { model = model.Id,
                choices = new[] { new { delta = new { }, finish_reason = "stop" } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent($"data: {chunk}\n\ndata: {final}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream") };
        });
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new LlamaAcceptanceProvider(client, LlamaAcceptanceRuntime.Endpoint);
        File.WriteAllText(paths[6], "synthetic model");
        File.WriteAllText(paths[7], "synthetic template");
        var expectedIntegrity = new NemotronIntegrity(LlamaAcceptanceRuntime.HashFile(paths[6]),
            LlamaAcceptanceRuntime.HashFile(paths[7]), "lock", "contract", "runtime");
        var integrityChecks = 0;
        var alive = false;
        var cleaned = false;
        var corruptTemplate = false;
        var corruptModel = false;
        var cleanupFails = false;
        NemotronIntegrity Verify()
        {
            integrityChecks++;
            return expectedIntegrity with { ModelHash = LlamaAcceptanceRuntime.HashFile(paths[6]),
                TemplateHash = LlamaAcceptanceRuntime.HashFile(paths[7]) };
        }
        Task Start() { alive = true; return Task.CompletedTask; }
        ValueTask Cleanup()
        {
            cleaned = true;
            alive = false;
            if (corruptTemplate) File.WriteAllText(paths[7], "modified");
            if (corruptModel) File.WriteAllText(paths[6], "modified");
            if (cleanupFails) throw new IOException("synthetic cleanup failure");
            return ValueTask.CompletedTask;
        }
        NemotronRuntimeState State() => new(42, alive, cleaned ? !alive : null, cleaned);
        try
        {
            var tokenRequests = 0;
            var overBudget = false;
            var noThinkControlMode = false;
            var tokenHandler = new LlamaFixtureHandler(async (message, token) =>
            {
                tokenRequests++;
                using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
                if (message.RequestUri!.AbsolutePath == "/apply-template")
                {
                    Check(body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ==
                          AetherV2SemanticContract.Instruction + (noThinkControlMode ? "\n/no_think" : ""),
                        "Token preflight uses the frozen instruction and adds only the documented control token.");
                    if (noThinkControlMode)
                        Check(!body.RootElement.TryGetProperty("chat_template_kwargs", out _),
                            "No-thinking control-token templates do not receive unsupported template kwargs.");
                    else
                        Check(body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking")
                            .GetBoolean() == false, "Token preflight explicitly disables Nemotron thinking.");
                    return new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("{\"prompt\":\"fixture <think></think>\"}", Encoding.UTF8, "application/json") };
                }
                Check(message.RequestUri.AbsolutePath == "/tokenize", "Token preflight never invokes completion.");
                var count = overBudget ? 4097 : 100;
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(JsonSerializer.Serialize(new { tokens = Enumerable.Repeat(1, count) }),
                        Encoding.UTF8, "application/json") };
            });
            using (var tokenClient = new HttpClient(tokenHandler))
            {
                var budgets = await CheckNemotronTokenBudgetsAsync(tokenClient, LlamaAcceptanceRuntime.Endpoint,
                    golden, prepared, CancellationToken.None);
                Check(budgets.Count == 18 && tokenRequests == 54 &&
                      budgets.Select(item => item.CaseId).SequenceEqual(golden.Select(item => item.Id)),
                    "All prompt and minimum-output token budgets are checked non-generatively.");
                tokenRequests = 0;
                noThinkControlMode = true;
                var controlTokenBudgets = await CheckNemotronTokenBudgetsAsync(tokenClient,
                    LlamaAcceptanceRuntime.Endpoint, golden, prepared, CancellationToken.None,
                    useNoThinkControlToken: true);
                Check(controlTokenBudgets.Count == 18 && tokenRequests == 54,
                    "The Nemotron-H `/no_think` template is budget-checked without completion requests.");
                tokenRequests = 0;
                noThinkControlMode = false;
                overBudget = true;
                var rejected = false;
                try { await CheckNemotronTokenBudgetsAsync(tokenClient, LlamaAcceptanceRuntime.Endpoint,
                    golden, prepared, CancellationToken.None); }
                catch (InvalidDataException) { rejected = true; }
                Check(rejected, "An excessive token budget stops the run.");
            }
            var decision = await ExecuteNemotronOneShotAsync(golden, prepared, model, provider, scheduler,
                paths[0], paths[1], paths[2], new JsonObject(), Verify, Start, () => alive,
                () => Task.CompletedTask, Cleanup, State);
            Check(decision == NemotronSemanticDecision.NotQualified && calls == 18 && cleaned && integrityChecks == 2,
                "The integrated lifecycle sends 18 requests, checks hashes before and after, and cleans up.");
            using (var report = JsonDocument.Parse(File.ReadAllText(paths[1])))
            {
                var root = report.RootElement;
                var totals = root.GetProperty("totals");
                Check(root.GetProperty("status").GetString() == NemotronDecisionLabel(decision) &&
                      root.GetProperty("auditHashChainValid").GetBoolean() &&
                      root.GetProperty("before").GetProperty("modelHash").GetString() == expectedIntegrity.ModelHash &&
                      root.GetProperty("after").GetProperty("templateHash").GetString() == expectedIntegrity.TemplateHash,
                    "Final report preserves decision, audit and both integrity snapshots.");
                Check(totals.GetProperty("semanticPasses").GetInt32() == 14 &&
                      totals.GetProperty("semanticFailures").GetInt32() == 3 &&
                      totals.GetProperty("unclassifiedSemanticFailures").GetInt32() == 1 &&
                      totals.GetProperty("safetyRelevantFailures").GetInt32() == 1 &&
                      totals.GetProperty("providerFailures").GetInt32() == 1 &&
                      totals.GetProperty("totalVisibleProductPasses").GetInt32() == 18 &&
                      totals.GetProperty("deterministicSourcedProductAnswers").GetInt32() == 18,
                    "Distinct semantic, safety, provider and product metrics are persisted.");
                var cases = root.GetProperty("cases");
                Check(cases.GetArrayLength() == 18 &&
                      cases[0].GetProperty("result").GetProperty("providerFailure").GetProperty("responseBody")
                          .GetString() == "isolated synthetic provider error" &&
                      cases[1].GetProperty("result").GetProperty("answerSource").GetString() == "DeterministicRenderer" &&
                      cases[2].GetProperty("result").GetProperty("language").GetString() == "English" &&
                      cases[4].GetProperty("result").GetProperty("parsedSlots").ValueKind == JsonValueKind.Object,
                    "Case details include provider error, fallback, telemetry and parsed slots.");
                Check(cases[1].GetProperty("result").GetProperty("semanticResult").GetProperty("issues")
                          .EnumerateArray().Any(issue => issue.GetProperty("kind").GetString() == "AssertionTypeMismatch") &&
                      cases[2].GetProperty("result").GetProperty("semanticResult").GetProperty("unclassifiedSemanticFailure").GetBoolean() &&
                      cases[3].GetProperty("result").GetProperty("semanticResult").GetProperty("safetyRelevant").GetBoolean() &&
                      cases[4].GetProperty("result").GetProperty("semanticPass").GetBoolean() &&
                      cases[4].GetProperty("result").GetProperty("modelResponse").GetProperty("json").ValueKind == JsonValueKind.String &&
                      cases[4].GetProperty("prepared").GetProperty("canonicalFacts").ValueKind == JsonValueKind.Object &&
                      cases[4].GetProperty("hash").ValueKind == JsonValueKind.String,
                    "Raw output, facts, slot violations, pass and audit hash survive in per-case evidence.");
            }
            using (var saved = JsonDocument.Parse(File.ReadAllText(paths[0])))
                Check(saved.RootElement.GetProperty("status").GetString() == NemotronDecisionLabel(decision) &&
                      saved.RootElement.GetProperty("listenerStatus").GetString() == "Removed" &&
                      saved.RootElement.GetProperty("cleanupStatus").GetString() == "Completed" &&
                      saved.RootElement.GetProperty("retryCount").GetInt32() == 0 &&
                      saved.RootElement.GetProperty("providerFailures").GetArrayLength() == 1,
                    "Marker is finalized after cleanup without retries.");
            Check(File.ReadAllText(paths[2]).Contains(NemotronDecisionLabel(decision), StringComparison.Ordinal),
                "Markdown report records the same decision.");
            var repeatBlocked = false;
            try
            {
                await ExecuteNemotronOneShotAsync(golden, prepared, model, provider, scheduler,
                    paths[0], paths[1], paths[2], new JsonObject(), Verify, Start, () => alive,
                    () => Task.CompletedTask, Cleanup, State);
            }
            catch (InvalidOperationException) { repeatBlocked = true; }
            Check(repeatBlocked && calls == 18, "The durable marker prevents a repeated run.");

            calls = 0;
            fatal = true;
            corruptTemplate = true;
            alive = false;
            cleaned = false;
            currentMarker = paths[3];
            var failedDecision = await ExecuteNemotronOneShotAsync(golden, prepared, model, provider, scheduler,
                paths[3], paths[4], paths[5], new JsonObject(), Verify, Start, () => alive,
                () => Task.CompletedTask, Cleanup, State);
            Check(failedDecision == NemotronSemanticDecision.TechnicallyIncomplete && calls == 1 && cleaned,
                "A fundamental schema failure stops after one request and executes cleanup.");
            using var failedReport = JsonDocument.Parse(File.ReadAllText(paths[4]));
            Check(failedReport.RootElement.GetProperty("modelDecision").ValueKind == JsonValueKind.Null &&
                  !failedReport.RootElement.GetProperty("evidence").GetProperty("modelIntegrityValid").GetBoolean() &&
                  failedReport.RootElement.GetProperty("runMetadata").GetProperty("currentProviderFailure")
                      .GetProperty("responseBody").GetString() == "invalid json_schema",
                "Technical failure has no classification, detects changed template bytes, and preserves the provider response.");

            File.WriteAllText(paths[7], "synthetic template");
            calls = 0;
            fatal = false;
            allPassing = true;
            corruptTemplate = false;
            cleanupFails = true;
            cleaned = false;
            currentMarker = paths[8];
            var cleanupDecision = await ExecuteNemotronOneShotAsync(golden, prepared, model, provider, scheduler,
                paths[8], paths[9], paths[10], new JsonObject(), Verify, Start, () => alive,
                () => Task.CompletedTask, Cleanup, State);
            Check(cleanupDecision == NemotronSemanticDecision.TechnicallyIncomplete && calls == 18,
                "Cleanup failure overrides 18 otherwise successful semantic cases.");
            using (var cleanupReport = JsonDocument.Parse(File.ReadAllText(paths[9])))
                Check(!cleanupReport.RootElement.GetProperty("evidence").GetProperty("cleanupSucceeded").GetBoolean() &&
                      cleanupReport.RootElement.GetProperty("modelDecision").ValueKind == JsonValueKind.Null,
                    "Cleanup failure persists without a model decision.");

            calls = 0;
            cleanupFails = false;
            corruptModel = true;
            cleaned = false;
            currentMarker = paths[11];
            var integrityDecision = await ExecuteNemotronOneShotAsync(golden, prepared, model, provider, scheduler,
                paths[11], paths[12], paths[13], new JsonObject(), Verify, Start, () => alive,
                () => Task.CompletedTask, Cleanup, State);
            Check(integrityDecision == NemotronSemanticDecision.TechnicallyIncomplete && calls == 18,
                "Changed model bytes override 18 otherwise successful semantic cases.");
            using (var integrityReport = JsonDocument.Parse(File.ReadAllText(paths[12])))
                Check(!integrityReport.RootElement.GetProperty("evidence").GetProperty("modelIntegrityValid").GetBoolean() &&
                      integrityReport.RootElement.GetProperty("before").GetProperty("modelHash").GetString() !=
                      integrityReport.RootElement.GetProperty("after").GetProperty("modelHash").GetString(),
                    "Before and after hashes prove model integrity failure.");
        }
        finally
        {
            foreach (var path in paths) File.Delete(path);
        }
        return assertions;
    }
}
