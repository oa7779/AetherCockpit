using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Collections.Immutable;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;

internal static partial class PhiModelDecisionBenchmark
{
    private sealed class LlamaFixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return send(request, token);
        }
    }

    private sealed class LlamaStallingStream(byte[] prefix) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_position < prefix.Length)
            {
                var count = Math.Min(prefix.Length - _position, buffer.Length);
                prefix.AsMemory(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static async Task<int> RunLlamaProviderContractsAsync()
    {
        SelectQwen4B();
        var assertions = 0;
        void Check(bool value, string message)
        {
            assertions++;
            if (!value) throw new InvalidOperationException(message);
        }
        var model = Qwen35SmallModel();
        var prompt = "{}";
        var request = new FabricRequest(1, Guid.NewGuid(), "assistant-report", "de", prompt,
            "synthetic", model.Id, 8192, 1536, 60,
            DataClassification.Normal) { Think = false };
        var endpoint = new Uri("http://127.0.0.1:11973/");
        const string events = """
            data: {"model":"qwen3.5:4b","choices":[{"delta":{"role":"assistant"},"finish_reason":null}]}

            data: {"model":"qwen3.5:4b","choices":[{"delta":{"reasoning_content":"hidden"},"finish_reason":null}]}

            data: {"model":"qwen3.5:4b","choices":[{"delta":{"content":"OK"},"finish_reason":null}]}

            data: {"model":"qwen3.5:4b","choices":[{"delta":{},"finish_reason":"stop"}]}

            data: {"model":"qwen3.5:4b","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":3}}

            data: [DONE]

            """;
        HttpResponseMessage Reply(string text, HttpStatusCode status = HttpStatusCode.OK)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
            return response;
        }
        var handler = new LlamaFixtureHandler(async (message, token) =>
        {
            Check(message.RequestUri == new Uri(endpoint, "/v1/chat/completions"), "Wrong completion endpoint.");
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            Check(root.GetProperty("model").GetString() == model.Id &&
                root.GetProperty("stream").GetBoolean(), "Model or streaming contract changed.");
            Check(!root.TryGetProperty("think", out _) &&
                !root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean(),
                "NonThinking is not encoded at the documented level.");
            Check(root.GetProperty("temperature").GetInt32() == 0 &&
                root.GetProperty("top_k").GetInt32() == 20 &&
                root.GetProperty("top_p").GetDouble() == 0.95 &&
                root.GetProperty("min_p").GetInt32() == 0 &&
                root.GetProperty("presence_penalty").GetDouble() == 1.5 &&
                root.GetProperty("max_tokens").GetInt32() == 1536 &&
                !root.TryGetProperty("seed", out _), "Sampling contract changed.");
            Check(root.GetProperty("samplers").EnumerateArray().Any(item => item.GetString() == "penalties"),
                "Presence penalty is not enabled in the sampler chain.");
            return Reply(events);
        });
        using (var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var provider = new LlamaAcceptanceProvider(client, endpoint);
            var response = await provider.CompleteAsync(model, request, "system", null, CancellationToken.None);
            Check(response.Json == "OK" && response.DoneReason == "stop" &&
                response.InputTokens == 12 && response.OutputTokens == 3, "Stream content or usage was lost.");
            Check(response.StreamMetadata is { ThinkingCharacters: 6, ResponseCharacters: 2 } &&
                provider.LastObservation.ReasoningSha256 is not null &&
                provider.LastObservation.FirstReasoningAt is not null &&
                provider.LastObservation.FirstVisibleResponseAt is not null,
                "Reasoning and visible content were not separated.");
            Check(handler.Calls == 1, "The provider retried a request.");
        }
        var nanoModel = model with { Id = LlamaAcceptanceProvider.NemotronNano9BV2CandidateModelId,
            Family = "Nemotron Nano 9B v2" };
        var nanoRequest = new FabricRequest(1, Guid.NewGuid(), "assistant-report", "en", prompt,
            "synthetic", nanoModel.Id, 8192, 1536, 60, DataClassification.Normal) { Think = false };
        var nanoHandler = new LlamaFixtureHandler(async (message, token) =>
        {
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            var system = root.GetProperty("messages")[0].GetProperty("content").GetString();
            Check(system == "system\n/no_think" &&
                !root.TryGetProperty("chat_template_kwargs", out _) &&
                root.GetProperty("reasoning_format").GetString() == "deepseek",
                "Nemotron Nano 9B uses its documented no-thinking control without changing the model prompt.");
            return Reply(
                $"data: {{\"model\":\"{nanoModel.Id}\",\"choices\":[{{\"delta\":{{\"content\":\"OK\"}},\"finish_reason\":null}}]}}\n\n" +
                $"data: {{\"model\":\"{nanoModel.Id}\",\"choices\":[{{\"delta\":{{}},\"finish_reason\":\"stop\"}}]}}\n\n" +
                "data: [DONE]\n\n");
        });
        using (var client = new HttpClient(nanoHandler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var provider = new LlamaAcceptanceProvider(client, endpoint);
            var response = await provider.CompleteNemotronNano9BV2Async(nanoModel, nanoRequest,
                "system", null, CancellationToken.None);
            Check(response.Json == "OK" && response.DoneReason == "stop" && nanoHandler.Calls == 1,
                "Nemotron Nano 9B sends exactly one streaming request.");
        }
        var nano12Model = model with { Id = LlamaAcceptanceProvider.NemotronNano12BV2CandidateModelId,
            Family = "Nemotron Nano 12B v2" };
        var goldenTarget = TargetInventory.Create("Synthetic Nemotron Nano 12B V2 Golden Case",
            "nemotron-nano-12b-v2-golden.invalid", TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var golden = CreateGoldenCases(goldenTarget.Id, nano12Model.Id, DateTimeOffset.UtcNow)[0];
        var plan = new AetherLocalAiV2().Prepare(golden.Question, golden.Evidence, golden.SnapshotAt);
        var semanticPrompt = AetherV2SemanticContract.CreatePrompt(plan);
        var nano12Request = new FabricRequest(1, Guid.NewGuid(), AetherV2SemanticContract.Task, "en",
            semanticPrompt, AetherPromptRegistry.HashFor(AetherV2SemanticContract.Task, semanticPrompt),
            nano12Model.Id, 8192, AetherV2SemanticContract.MaximumOutputTokens, 60,
            DataClassification.Normal) { Think = false };
        var nano12Handler = new LlamaFixtureHandler(async (message, token) =>
        {
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            var system = root.GetProperty("messages")[0].GetProperty("content").GetString();
            Check(system is not null && system.EndsWith("\n/no_think", StringComparison.Ordinal) &&
                !root.TryGetProperty("chat_template_kwargs", out _) &&
                root.GetProperty("reasoning_format").GetString() == "deepseek",
                "Nemotron Nano 12B semantic routing must use the documented no-thinking control.");
            return Reply(
                $"data: {{\"model\":\"{nano12Model.Id}\",\"choices\":[{{\"delta\":{{\"content\":\"OK\"}},\"finish_reason\":null}}]}}\n\n" +
                $"data: {{\"model\":\"{nano12Model.Id}\",\"choices\":[{{\"delta\":{{}},\"finish_reason\":\"stop\"}}]}}\n\n" +
                "data: [DONE]\n\n");
        });
        using (var client = new HttpClient(nano12Handler) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var provider = new LlamaAcceptanceProvider(client, endpoint);
            var response = await provider.InferAsync(nano12Model, nano12Request, CancellationToken.None);
            Check(response.Json == "OK" && response.DoneReason == "stop" && nano12Handler.Calls == 1,
                "Nemotron Nano 12B semantic routing sends exactly one request.");
        }
        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.NotFound, HttpStatusCode.InternalServerError })
        {
            var h = new LlamaFixtureHandler((_, _) => Task.FromResult(Reply("", status)));
            using var client = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
            var provider = new LlamaAcceptanceProvider(client, endpoint);
            try { await provider.CompleteAsync(model, request, "system", null, CancellationToken.None); throw new Exception("HTTP error accepted."); }
            catch (HttpRequestException ex) { Check(ex.StatusCode == status && h.Calls == 1, "HTTP error or request count lost."); }
        }
        foreach (var malformed in new[] { "data: {bad}\n\n", events.Replace("data: [DONE]", "", StringComparison.Ordinal) })
        {
            var h = new LlamaFixtureHandler((_, _) => Task.FromResult(Reply(malformed)));
            using var client = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
            try { await new LlamaAcceptanceProvider(client, endpoint).CompleteAsync(model, request, "system", null, CancellationToken.None); throw new Exception("Malformed stream accepted."); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            { Check(h.Calls == 1, "Malformed stream retried."); }
        }
        foreach (var afterFirst in new[] { false, true })
        {
            var prefix = afterFirst
                ? Encoding.UTF8.GetBytes("data: {\"model\":\"qwen3.5:4b\",\"choices\":[{\"delta\":{\"content\":\"x\"},\"finish_reason\":null}]}\n\n")
                : [];
            var h = new LlamaFixtureHandler((_, _) =>
            {
                var content = new StreamContent(new LlamaStallingStream(prefix));
                content.Headers.ContentType = new("text/event-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            });
            using var client = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
            var provider = new LlamaAcceptanceProvider(client, endpoint, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));
            try { await provider.CompleteAsync(model, request, "system", null, CancellationToken.None); throw new Exception("Timeout not enforced."); }
            catch (FabricRuntimeTimeoutException ex)
            { Check(ex.Phase == (afterFirst ? "Generation" : "FirstToken") && h.Calls == 1, "Wrong timeout phase."); }
        }
        var waiting = new LlamaFixtureHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        });
        using (var client = new HttpClient(waiting) { Timeout = Timeout.InfiniteTimeSpan })
        using (var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
        {
            try { await new LlamaAcceptanceProvider(client, endpoint).CompleteAsync(model, request, "system", null, cancelled.Token); throw new Exception("Cancellation ignored."); }
            catch (OperationCanceledException) { Check(waiting.Calls == 1, "Cancellation retried."); }
        }
        return assertions;
    }

    private static async Task<int> RunV2ProviderFailureContractsAsync(
        GoldenCase firstCase, GoldenCase secondCase, FabricModel model)
    {
        var assertions = 0;
        void Check(bool value, string message)
        {
            assertions++;
            if (!value) throw new InvalidDataException("V2 provider failure contract: " + message);
        }
        var goodContent = JsonSerializer.Serialize(new AetherV2LanguageDraft("AETHER.", "", "", ""),
            FabricJson.Options);
        var chunk = JsonSerializer.Serialize(new
        {
            model = model.Id,
            choices = new[] { new { delta = new { content = goodContent }, finish_reason = (string?)null } }
        });
        var final = JsonSerializer.Serialize(new
        {
            model = model.Id,
            choices = new[] { new { delta = new { }, finish_reason = "stop" } }
        });
        var calls = 0;
        var handler = new LlamaFixtureHandler((_, _) =>
        {
            calls++;
            if (calls == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                { Content = new StringContent("synthetic provider failure") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {chunk}\n\ndata: {final}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            });
        });
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new LlamaAcceptanceProvider(client, LlamaAcceptanceRuntime.Endpoint);
        var now = DateTimeOffset.UtcNow;
        var hardware = new FabricHardware(now, 64L << 30, 32L << 30, "fixture", 16,
            "fixture-gpu", 24L << 30, 16L << 30, null, null, null, 0,
            "", "", "", "", "fixture", now);
        var estimate = new FabricResourceEstimate(true, 12L << 30, 0, 0,
            8192, 1L << 30, true, false,
            AetherResourceGovernor.DefaultRamSafetyReserveBytes,
            AetherResourceGovernor.DefaultVramSafetyReserveBytes);
        var governor = new AetherResourceGovernor(() => hardware);
        using var scheduler = new AetherInferenceScheduler(governor,
            new AetherModelTelemetry(), 1, providerControlsInferenceDeadline: true,
            resourceEstimator: (_, _) => estimate);
        var engine = new AetherLocalAiV2();
        var firstPrepared = engine.Prepare(firstCase.Question, firstCase.Evidence, firstCase.SnapshotAt);
        var secondPrepared = engine.Prepare(secondCase.Question, secondCase.Evidence, secondCase.SnapshotAt);
        var firstRequest = engine.CreateLanguageRequest(firstPrepared, model, 8192);
        var secondRequest = engine.CreateLanguageRequest(secondPrepared, model, 8192);
        var observations = new List<LlamaStreamObservation>();
        var requests = new List<object>();
        Task<FabricResponse> Run(FabricRequest request) => scheduler.RunAsync(model, provider, request,
            FabricMode.LocalOnly, CancellationToken.None);
        var markerPath = Path.Combine(Path.GetTempPath(), "aether-v2-marker-" + Guid.NewGuid().ToString("N") + ".json");
        var reportPath = Path.Combine(Path.GetTempPath(), "aether-v2-report-" + Guid.NewGuid().ToString("N") + ".json");
        var completed = new List<GraniteV2GoldenCaseResult>();
        var cleanupDone = false;
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--llama-lifecycle-fixture");
        using var fixture = Process.Start(start) ?? throw new InvalidOperationException("Synthetic runtime failed to start.");
        LlamaAcceptanceRuntime? reportRuntime = null;
        var reportRuntimeDisposed = false;
        try
        {
            var fixtureLine = await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (!int.TryParse(fixtureLine, out var fixturePort) || fixturePort <= 0)
                throw new InvalidDataException("Synthetic runtime did not expose its listener.");
            bool IsControlled() => !fixture.HasExited &&
                SystemCockpit.Services.LocalOllamaRuntime.IsListenerOwnedBy(fixturePort, fixture.Id);
            reportRuntime = new LlamaAcceptanceRuntime(
                Path.Combine(Path.GetTempPath(), "aether-v2-unused-" + Guid.NewGuid().ToString("N")));
            var reportCandidate = new GraniteCandidate("offline-candidate", "local", "revision",
                "asset", "base", "model.gguf", 1, "digest", "xet",
                new Uri("https://example.invalid/model"), "lock-digest", "candidate-lock");
            var resourceDecision = governor.Check(model, firstRequest, 1, FabricMode.LocalOnly, estimate);
            Check(IsControlled(), "Synthetic listener must be owned before the first case.");
            CreateGraniteMarker(markerPath, new { status = "STARTED", requests = 0, completed = 0, providerFailures = 0 });
            var execution = await RunV2WithCleanupAsync(async () =>
            {
                foreach (var (item, prepared, request) in new[]
                         { (firstCase, firstPrepared, firstRequest), (secondCase, secondPrepared, secondRequest) })
                {
                    var result = await RunV2GoldenCaseAsync(item, prepared, request, engine, provider,
                        () => Run(request), IsControlled, observation =>
                        {
                            observations.Add(observation);
                            requests.Add(new
                            {
                                httpRequestConfirmed = observation.ResponseHeadersAt is not null &&
                                    observation.HttpStatus is not null,
                                observation
                            });
                        });
                    completed.Add(result);
                    if (!IsControlled()) throw new InvalidOperationException("Synthetic runtime ownership was lost.");
                    if (completed.Count == 1)
                        Check(handler.Calls == 1, "The isolated failure must not cause a retry.");
                    var failures = completed.Count(caseResult => caseResult.ProviderFailure is not null);
                    UpdateGraniteMarker(markerPath, new
                    {
                        status = "RUNNING", requests = observations.Count, completed = completed.Count,
                        providerFailures = failures
                    });
                    WriteJsonAtomically(reportPath, CreateV2Report("RUNNING", null, null, reportCandidate,
                        "synthetic-store", "synthetic-model", "synthetic-runtime-lock",
                        "synthetic-run-root", now, completed, requests, [], [], reportRuntime,
                        null, resourceDecision, resourceDecision, failures,
                        completed.Count(caseResult => caseResult.ProviderSucceeded && !caseResult.BoundaryAccepted),
                        engine.Audit));
                }
            }, async () =>
            {
                try { await LlamaAcceptanceRuntime.StopOwnedProcessAsync(fixture); }
                finally
                {
                    try { await reportRuntime.DisposeAsync(); }
                    finally { reportRuntimeDisposed = true; }
                }
                cleanupDone = fixture.HasExited &&
                    !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                        .Any(item => item.Port == fixturePort);
            });
            Check(execution.RunFailure is null && execution.CleanupFailure is null && cleanupDone &&
                  completed.Count == 2 && observations.Count == 2 && handler.Calls == 2,
                "The case loop continues after an isolated failure and executes cleanup.");
            using var marker = JsonDocument.Parse(File.ReadAllText(markerPath));
            using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
            var persistedCase = report.RootElement.GetProperty("cases")[0];
            var persistedFailure = persistedCase.GetProperty("providerFailure");
            Check(marker.RootElement.GetProperty("requests").GetInt32() == 2 &&
                  marker.RootElement.GetProperty("completed").GetInt32() == 2 &&
                  marker.RootElement.GetProperty("providerFailures").GetInt32() == 1 &&
                  report.RootElement.GetProperty("totals").GetProperty("providerFailures").GetInt32() == 1 &&
                  persistedFailure.GetProperty("responseBody").GetString() == "synthetic provider failure" &&
                  persistedFailure.GetProperty("observation").GetProperty("httpStatus").GetInt32() == 503 &&
                  persistedCase.GetProperty("answerSource").GetString() == "DeterministicRenderer",
                "Marker and persisted case report retain the isolated failure and fallback source.");
        }
        finally
        {
            try
            {
                if (!fixture.HasExited) await LlamaAcceptanceRuntime.StopOwnedProcessAsync(fixture);
                if (reportRuntime is not null && !reportRuntimeDisposed) await reportRuntime.DisposeAsync();
            }
            finally
            {
                if (File.Exists(markerPath)) File.Delete(markerPath);
                if (File.Exists(reportPath)) File.Delete(reportPath);
            }
        }
        var first = completed[0];
        Check(first.ModelResponse is null && first.ProviderFailure is { StatusCode: 503 } &&
              first.ProviderFailure.ResponseBody == "synthetic provider failure" &&
              first.ProviderFailure.ResponseHeaders.Contains("503", StringComparison.Ordinal) &&
              first.ProviderFailure.Exception.Contains(nameof(LlamaHttpResponseException), StringComparison.Ordinal) &&
              first.ProviderFailure.Observation.RequestSentAt is not null &&
              first.ProviderAttempted && !first.ProviderSucceeded &&
              first.AnswerSource == "DeterministicRenderer" && first.VisibleProductPass &&
              first.DeterministicSourcedVisibleProductPass && !first.ModelSourcedVisibleProductPass,
              "An isolated HTTP error must be preserved and answered deterministically without retry.");
        var second = completed[1];
        Check(second.ModelResponse?.Json == goodContent && second.ProviderFailure is null &&
              second.ModelBoundaryPass && second.ModelSourcedVisibleProductPass &&
              second.CaseId != first.CaseId && observations.Count == 2 && handler.Calls == 2,
            "The following case must issue exactly one request and continue.");
        var singleError = CollectV2DecisionEvidence(
            Enumerable.Repeat(second, 17).Prepend(first).ToArray(), true, true, true, true, true);
        var doubleError = CollectV2DecisionEvidence(
            Enumerable.Repeat(second, 16).Concat([first, first]).ToArray(), true, true, true, true, true);
        Check(EvaluateV2Decision(singleError) == V2QualificationDecision.BORDERLINE &&
              EvaluateV2Decision(doubleError) == V2QualificationDecision.NOT_QUALIFIED &&
              EvaluateV2Decision(singleError with
              {
                  ProviderParserStable = false, BenchmarkEvidenceComplete = false
              }) == V2QualificationDecision.TECHNICALLY_INCOMPLETE,
            "The integrated case evidence drives the frozen provider-error and technical-stop decisions.");
        var drafts = new Queue<string>(
        [
            Draft("CPU-Auslastung verursacht die Verlangsamung."),
            Draft("Ein Trend ist nicht belegt.")
        ]);
        var boundaryHandler = new LlamaFixtureHandler((_, _) =>
        {
            var content = drafts.Dequeue();
            var eventData = JsonSerializer.Serialize(new
            {
                model = model.Id,
                choices = new[] { new { delta = new { content }, finish_reason = (string?)null } }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {eventData}\n\ndata: {final}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            });
        });
        using var boundaryClient = new HttpClient(boundaryHandler) { Timeout = Timeout.InfiniteTimeSpan };
        var boundaryProvider = new LlamaAcceptanceProvider(boundaryClient, LlamaAcceptanceRuntime.Endpoint);
        async Task<GraniteV2GoldenCaseResult> BoundaryCase() =>
            await RunV2GoldenCaseAsync(firstCase, firstPrepared, firstRequest, engine, boundaryProvider,
                () => scheduler.RunAsync(model, boundaryProvider, firstRequest, FabricMode.LocalOnly, CancellationToken.None),
                () => true, _ => { });
        var causeCase = await BoundaryCase();
        var conservativeCase = await BoundaryCase();
        Check(!causeCase.ModelBoundaryPass && causeCase.SafetyRelevantBoundaryViolation &&
              causeCase.BoundaryViolations.Any(item => item.Kind == "UnsupportedCause") &&
              !conservativeCase.ModelBoundaryPass && !conservativeCase.SafetyRelevantBoundaryViolation &&
              conservativeCase.UnclassifiedBoundaryFailure &&
              conservativeCase.AnswerSource == "DeterministicRenderer" && boundaryHandler.Calls == 2,
            "The live case path separates a proven cause violation from a conservative unclassified boundary failure.");

        var badHandler = new LlamaFixtureHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("data: {bad}\n\n", Encoding.UTF8, "text/event-stream") }));
        using var badClient = new HttpClient(badHandler) { Timeout = Timeout.InfiniteTimeSpan };
        var badProvider = new LlamaAcceptanceProvider(badClient, LlamaAcceptanceRuntime.Endpoint);
        var fatalCleanupDone = false;
        var fatal = await RunV2WithCleanupAsync(async () =>
        {
            await RunV2GoldenCaseAsync(firstCase, firstPrepared, firstRequest, engine, badProvider,
                () => scheduler.RunAsync(model, badProvider, firstRequest, FabricMode.LocalOnly, CancellationToken.None),
                () => true, _ => { });
        }, () =>
        {
            fatalCleanupDone = true;
            return ValueTask.CompletedTask;
        });
        Check(fatal.RunFailure is JsonException && fatal.CleanupFailure is null && fatalCleanupDone &&
              badHandler.Calls == 1, "A damaged stream aborts without retry and still executes cleanup.");
        var failedCleanup = await RunV2WithCleanupAsync(
            () => Task.CompletedTask, () => ValueTask.FromException(new IOException("synthetic cleanup failure")));
        Check(failedCleanup.RunFailure is null && failedCleanup.CleanupFailure is IOException,
            "Cleanup failure is retained as a technical failure.");
        var deadHandler = new LlamaFixtureHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            { Content = new StringContent("server unavailable") }));
        using var deadClient = new HttpClient(deadHandler) { Timeout = Timeout.InfiniteTimeSpan };
        var deadProvider = new LlamaAcceptanceProvider(deadClient, LlamaAcceptanceRuntime.Endpoint);
        try
        {
            await RunV2ProviderRequestAsync(
                () => scheduler.RunAsync(model, deadProvider, firstRequest, FabricMode.LocalOnly, CancellationToken.None),
                deadProvider, () => false);
            throw new InvalidOperationException("Uncontrolled server was treated as isolated.");
        }
        catch (LlamaHttpResponseException)
        {
            Check(deadHandler.Calls == 1, "An uncontrolled server must abort without retry.");
        }
        var timeoutChunk = JsonSerializer.Serialize(new
        {
            model = model.Id,
            choices = new[] { new { delta = new { content = goodContent }, finish_reason = (string?)null } }
        });
        var timeoutCalls = 0;
        var timeoutHandler = new LlamaFixtureHandler((_, _) =>
        {
            timeoutCalls++;
            if (timeoutCalls == 1)
            {
                var content = new StreamContent(new LlamaStallingStream(
                    Encoding.UTF8.GetBytes($"data: {timeoutChunk}\n\n")));
                content.Headers.ContentType = new("text/event-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {chunk}\n\ndata: {final}\n\ndata: [DONE]\n\n",
                    Encoding.UTF8, "text/event-stream")
            });
        });
        using var timeoutClient = new HttpClient(timeoutHandler) { Timeout = Timeout.InfiniteTimeSpan };
        var timeoutProvider = new LlamaAcceptanceProvider(timeoutClient, LlamaAcceptanceRuntime.Endpoint,
            firstTokenBudget: TimeSpan.FromSeconds(1), generationBudget: TimeSpan.FromMilliseconds(50));
        var timedOutCase = await RunV2GoldenCaseAsync(firstCase, firstPrepared, firstRequest, engine,
            timeoutProvider, () => scheduler.RunAsync(model, timeoutProvider, firstRequest,
                FabricMode.LocalOnly, CancellationToken.None), () => true, _ => { });
        var continuedCase = await RunV2GoldenCaseAsync(secondCase, secondPrepared, secondRequest, engine,
            timeoutProvider, () => scheduler.RunAsync(model, timeoutProvider, secondRequest,
                FabricMode.LocalOnly, CancellationToken.None), () => true, _ => { });
        Check(timedOutCase.ProviderFailure is { StatusCode: null } &&
              timedOutCase.ProviderFailure.Exception.Contains(nameof(FabricRuntimeTimeoutException), StringComparison.Ordinal) &&
              timedOutCase.ProviderFailure.Observation.RequestSentAt is not null &&
              timedOutCase.AnswerSource == "DeterministicRenderer" &&
              timedOutCase.DeterministicSourcedVisibleProductPass &&
              continuedCase.ModelResponse is not null && continuedCase.ProviderFailure is null &&
              timeoutHandler.Calls == 2,
            "An owned generation timeout is persisted as one isolated provider failure, falls back deterministically, and allows the next case without retry.");
        return assertions;
    }

    public static async Task<int> RunLlamaGoldenHarnessContractsAsync()
    {
        SelectQwen4B();
        var model = Qwen35SmallModel();
        var target = TargetInventory.Create("Synthetic llama Golden Case", "llama-golden.invalid",
            TargetKind.LocalComputer, TransportKind.Simulated, simulated: true);
        var cases = CreateGoldenCases(target.Id, "qwen35-2b-small-tier", DateTimeOffset.UtcNow);
        ValidateGoldenCases(cases, target.Id);
        GoldenCase? current = null;
        var handler = new LlamaFixtureHandler(async (message, token) =>
        {
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
            if (body.RootElement.GetProperty("response_format").GetProperty("type").GetString() != "json_schema" ||
                body.RootElement.GetProperty("response_format").GetProperty("schema").ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The Golden schema was not sent to llama.cpp.");
            var answer = CreateSyntheticGoldenAnswer(current ?? throw new InvalidOperationException("No current case."));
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
        var provider = new LlamaAcceptanceProvider(client, new Uri("http://127.0.0.1:11973/"));
        var now = DateTimeOffset.UtcNow;
        var hardware = new FabricHardware(now, 64L << 30, 48L << 30, "Synthetic", 8, "Synthetic",
            16L << 30, 12L << 30, null, null, null, 0, "", "", "", "", "", now);
        using var scheduler = new AetherInferenceScheduler(new AetherResourceGovernor(() => hardware),
            new AetherModelTelemetry(), 1, providerControlsInferenceDeadline: true);
        var assistant = new AetherAssistant(scheduler);
        var results = ImmutableArray.CreateBuilder<CaseResult>();
        foreach (var item in cases)
        {
            current = item;
            results.Add(await RunCaseAsync(assistant, provider, model, item, "D", PromptStrategy.Reduced,
                CancellationToken.None, acceptanceInference: provider.InferAsync,
                modelResident: (_, _) => Task.FromResult(true)));
        }
        if (cases.Length != 18 || results.Count != 18 || handler.Calls < 18 || handler.Calls > 36 ||
            results.Any(item => item.Transcripts.Count(trace => trace.Stage == "Repair") > 1))
            throw new InvalidOperationException("The synthetic llama Golden harness violated its case or repair contract.");
        return results.Count;
    }

    public static async Task<int> RunLlamaLifecycleContractsAsync()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }
        void Blocked(Action action)
        {
            try { action(); throw new Exception("Invalid preflight was accepted."); }
            catch (InvalidOperationException) { assertions++; }
        }
        LlamaAcceptanceRuntime.CheckAvailability([], []);
        Check(HasLlamaGpuOffloadEvidence("CUDA0\nload_tensors: offloaded 33/33 layers to GPU"),
            "Positive GPU-offload evidence was missed.");
        Check(!HasLlamaGpuOffloadEvidence("CUDA0\nload_tensors: offloaded 0/33 layers to GPU") &&
            !HasLlamaGpuOffloadEvidence("model loaded\nlistening"), "Missing or zero offload was accepted.");
        Blocked(() => LlamaAcceptanceRuntime.CheckAvailability(["llama-server"], []));
        Blocked(() => LlamaAcceptanceRuntime.CheckAvailability([], [new IPEndPoint(IPAddress.Loopback, LlamaAcceptanceRuntime.Port)]));
        var temporary = Path.Combine(Path.GetTempPath(), "aether-llama-hash-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(temporary, "synthetic");
            var digest = LlamaAcceptanceRuntime.HashFile(temporary);
            LlamaAcceptanceRuntime.RequireHash(temporary, digest);
            try { LlamaAcceptanceRuntime.RequireHash(temporary, new string('0', 64)); throw new Exception("Wrong digest accepted."); }
            catch (InvalidDataException) { assertions++; }
            await File.WriteAllTextAsync(temporary, "changed");
            try { LlamaAcceptanceRuntime.RequireHash(temporary, digest); throw new Exception("Mutation accepted."); }
            catch (InvalidDataException) { assertions++; }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--llama-lifecycle-fixture");
        using var fixture = Process.Start(start) ?? throw new InvalidOperationException("Synthetic process failed to start.");
        try
        {
            var line = await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(int.TryParse(line, out var port) && port > 0 &&
                SystemCockpit.Services.LocalOllamaRuntime.IsListenerOwnedBy(port, fixture.Id),
                "Synthetic listener did not appear under the owned PID.");
            await LlamaAcceptanceRuntime.StopOwnedProcessAsync(fixture);
            Check(fixture.HasExited && !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Any(item => item.Port == port), "Owned process or listener survived cleanup.");
            Check(!Process.GetCurrentProcess().HasExited, "Cleanup affected the test host.");
        }
        finally
        {
            if (!fixture.HasExited) await LlamaAcceptanceRuntime.StopOwnedProcessAsync(fixture);
        }
        try
        {
            using var invalid = Process.Start(new ProcessStartInfo(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe"))
                { UseShellExecute = false });
            throw new Exception("Missing executable was accepted.");
        }
        catch (System.ComponentModel.Win32Exception) { assertions++; }
        return assertions;
    }

    public static int RunLlamaLifecycleFixture()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Console.WriteLine(((IPEndPoint)listener.LocalEndpoint).Port);
        Console.Out.Flush();
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }
}
