using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;
using SystemCockpit.Services;

internal static class OllamaStreamContractTests
{
    private static readonly FabricModel Model = AetherModelRegistry.Fallback with
    {
        Id = "fixture:1",
        Revision = "fixture-only",
        RequiredRamBytes = 1 << 20,
        Trust = FabricTrust.OperatorApproved
    };

    private static readonly string Prompt = new AetherContextManager().Build(
        "Fasse den synthetischen Testkontext zusammen.",
        [TargetInventory.Create("Synthetischer Streamtest", "stream-test.invalid",
            TargetKind.LocalComputer, TransportKind.Simulated, simulated: true).Id], []);

    private static readonly FabricRequest Request = new(1, Guid.NewGuid(), "assistant-report", "de",
        Prompt, AetherPromptRegistry.HashFor("assistant-report", Prompt),
        Model.Id, 8192, 1536, 60, DataClassification.Sensitive);

    internal static string CompactJsonLinesForFixture(string response)
    {
        var prefixLength = 0;
        if (response.StartsWith("STATUS ", StringComparison.Ordinal))
        {
            var newline = response.IndexOf('\n');
            if (newline < 0) return response;
            prefixLength = newline + 1;
        }
        var output = new List<string>();
        var pending = new StringBuilder();
        foreach (var rawLine in response[prefixLength..].Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0 && pending.Length == 0) continue;
            if (pending.Length > 0) pending.Append('\n');
            pending.Append(line);
            try
            {
                using var document = JsonDocument.Parse(pending.ToString());
                output.Add(JsonSerializer.Serialize(document.RootElement));
                pending.Clear();
            }
            catch (JsonException)
            {
            }
        }
        return pending.Length == 0
            ? response[..prefixLength] + string.Join("\n", output)
            : response;
    }

    internal static async Task<int> Run()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        await InventoryResponseContractsAsync(Check);

        const string minimalPrompt = "Antworte ausschließlich mit dem Wort AETHER.";
        const string minimalSystem = "Gib eine kurze Textantwort. Verwende keine Werkzeuge.";
        var minimalRequest = Request with
        {
            Task = "provider-smoke",
            Prompt = minimalPrompt,
            PromptHash = AetherOperations.Platform.PlatformJson.TextHash(
                "provider-smoke/v1\n" + minimalPrompt),
            ContextTokens = 512,
            MaximumOutputTokens = 8,
            Classification = DataClassification.Normal
        };
        await WithProviderAsync(
            """{"model":"fixture:1","response":"AETHER","done":true,"done_reason":"stop","eval_count":1}""",
            false,
            async provider =>
            {
                await provider.CheckModelAsync(Model, CancellationToken.None);
                var responseObservations = new List<FabricProviderResponseObservation>();
                var streamChunks = new List<FabricInferenceStreamChunk>();
                var observedRequest = minimalRequest with
                {
                    ObserveProviderResponse = responseObservations.Add,
                    ObserveStreamChunk = streamChunks.Add
                };
                var response = await provider.InferDiagnosticAsync(Model, observedRequest, minimalSystem,
                    OllamaDiagnosticFormatMode.None, CancellationToken.None, inventoryAlreadyVerified: true);
                Check(response.Json.Contains("AETHER", StringComparison.Ordinal) &&
                    response.FirstTokenSeconds is >= 0 &&
                    provider.LastInferenceRequestDiagnostic is
                        { Path: "/api/generate", FormatMode: "None", FormatSha256: null,
                            MaximumOutputTokens: 8 } &&
                    provider.LastInventory is { Reachable: true, Found: true },
                    "The minimal provider request did not preserve the no-format streaming contract.");
                Check(responseObservations is [{ StatusCode: 200 }] &&
                    responseObservations[0].ReceivedAt <= DateTimeOffset.UtcNow &&
                    streamChunks is [{ ChunkIndex: 1, ModelId: "fixture:1", ResponseCharacters: 6,
                        DoneFieldObserved: true, Done: true, DoneReason: "stop" }],
                    "Provider HTTP status or final-chunk metadata was not observed exactly.");
            },
            inspectRequest: (endpoint, requestBody) =>
            {
                using var document = JsonDocument.Parse(requestBody!);
                var root = document.RootElement;
                Check(!root.TryGetProperty("format", out _) &&
                    root.GetProperty("stream").GetBoolean() &&
                    root.GetProperty("model").GetString() == Model.Id &&
                    root.GetProperty("prompt").GetString() == minimalPrompt &&
                    root.GetProperty("system").GetString() == minimalSystem &&
                    root.GetProperty("options").GetProperty("num_predict").GetInt32() == 8,
                    "The minimal provider request included a format/schema or exceeded the output contract.");
            });

        const string privateThinking = "synthetic private thought";
        var generateChunks = new List<FabricInferenceStreamChunk>();
        await WithProviderAsync(
            "{\"model\":\"fixture:1\",\"thinking\":\"synthetic private \",\"response\":\"\",\"done\":false}\n" +
            "{\"model\":\"fixture:1\",\"thinking\":\"thought\",\"response\":\"AETHER\",\"done\":true," +
            "\"done_reason\":\"stop\",\"eval_count\":7}",
            false,
            async provider =>
            {
                await provider.CheckModelAsync(Model, CancellationToken.None);
                var response = await provider.InferDiagnosticAsync(Model, minimalRequest with
                {
                    Think = false,
                    OllamaEndpoint = FabricOllamaEndpoint.Generate,
                    MaximumOutputTokens = 32,
                    ObserveStreamChunk = generateChunks.Add
                }, minimalSystem, OllamaDiagnosticFormatMode.None, CancellationToken.None,
                    inventoryAlreadyVerified: true);
                var metadata = response.StreamMetadata;
                var serialized = JsonSerializer.Serialize(new { response, generateChunks });
                Check(response.Json == "AETHER" && response.OutputTokens == 7 &&
                    provider.LastInferenceRequestDiagnostic is
                        { Path: "/api/generate", Think: false, MaximumOutputTokens: 32 } &&
                    metadata is
                    {
                        ResponseFieldObserved: true, ResponseChunkCount: 1,
                        ResponseCharacters: 6, ResponseBytes: 6,
                        ThinkingFieldObserved: true, ThinkingChunkCount: 2,
                        ThinkingCharacters: > 0
                    } &&
                    metadata.ThinkingCharacters == privateThinking.Length &&
                    metadata.ThinkingBytes == privateThinking.Length &&
                    metadata.ThinkingSha256 == Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(privateThinking)))
                        .ToLowerInvariant() &&
                    metadata.FirstThinkingAt is not null && metadata.FirstResponseAt is not null &&
                    generateChunks.Count == 2 &&
                    !serialized.Contains(privateThinking, StringComparison.Ordinal),
                    "Generate thinking was not separated, hashed, and kept out of persisted diagnostics.");
            },
            inspectRequest: (line, requestBody) =>
            {
                using var document = JsonDocument.Parse(requestBody!);
                var root = document.RootElement;
                Check(line?.Contains("POST /api/generate", StringComparison.Ordinal) == true &&
                    root.GetProperty("think").ValueKind == JsonValueKind.False &&
                    root.GetProperty("stream").GetBoolean() &&
                    root.GetProperty("options").GetProperty("num_predict").GetInt32() == 32,
                    "Generate did not send top-level think=false with the bounded output budget.");
            });

        var chatChunks = new List<FabricInferenceStreamChunk>();
        await WithProviderAsync(
            "{\"model\":\"fixture:1\",\"message\":{\"role\":\"assistant\"," +
            "\"thinking\":\"draft\",\"content\":\"\"},\"done\":false}\n" +
            "{\"model\":\"fixture:1\",\"message\":{\"role\":\"assistant\"," +
            "\"thinking\":null,\"content\":\"AETHER\"},\"done\":true," +
            "\"done_reason\":\"stop\",\"eval_count\":6}",
            false,
            async provider =>
            {
                await provider.CheckModelAsync(Model, CancellationToken.None);
                var response = await provider.InferDiagnosticAsync(Model, minimalRequest with
                {
                    Think = false,
                    OllamaEndpoint = FabricOllamaEndpoint.Chat,
                    MaximumOutputTokens = 32,
                    ObserveStreamChunk = chatChunks.Add
                }, minimalSystem, OllamaDiagnosticFormatMode.None, CancellationToken.None,
                    inventoryAlreadyVerified: true);
                Check(response.Json == "AETHER" && response.OutputTokens == 6 &&
                    provider.LastInferenceRequestDiagnostic is
                        { Path: "/api/chat", Think: false } &&
                    response.StreamMetadata is
                    {
                        ResponseFieldObserved: true, ResponseCharacters: 6,
                        ThinkingFieldObserved: true, ThinkingCharacters: 5,
                        ThinkingSha256: not null
                    } &&
                    chatChunks is
                    [
                        { ThinkingFieldObserved: true, ThinkingCharacters: 5, ResponseFieldObserved: true },
                        { ThinkingFieldObserved: true, ThinkingCharacters: 0, ResponseCharacters: 6 }
                    ],
                    "Chat message.content/message.thinking fields were not parsed independently.");
            },
            inspectRequest: (line, requestBody) =>
            {
                using var document = JsonDocument.Parse(requestBody!);
                var root = document.RootElement;
                Check(line?.Contains("POST /api/chat", StringComparison.Ordinal) == true &&
                    root.GetProperty("think").ValueKind == JsonValueKind.False &&
                    root.GetProperty("messages").GetArrayLength() == 2 &&
                    !root.TryGetProperty("prompt", out _) &&
                    !root.TryGetProperty("system", out _),
                    "Chat did not serialize its endpoint-specific request shape.");
            });

        await WithProviderAsync(
            """{"model":"fixture:1","response":"AETHER","done":true,"done_reason":"stop"}""",
            false,
            async provider =>
            {
                await provider.CheckModelAsync(Model, CancellationToken.None);
                var milestones = new List<FabricInferenceMilestone>();
                var deadlines = new System.Collections.Concurrent.ConcurrentQueue<FabricDeadlineObservation>();
                var readyRequest = minimalRequest with
                {
                    ObserveInferenceMilestone = (milestone, _) => milestones.Add(milestone),
                    ObserveDeadline = deadlines.Enqueue
                };
                var response = await provider.InferDiagnosticAsync(Model, readyRequest, minimalSystem,
                    OllamaDiagnosticFormatMode.None, CancellationToken.None,
                    inventoryAlreadyVerified: true, coldLoadTimeout: TimeSpan.FromSeconds(2),
                    waitForModelReady: async token =>
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100), token);
                        return DateTimeOffset.UtcNow;
                    });
                Check(response.Json.Contains("AETHER", StringComparison.Ordinal) &&
                    milestones.IndexOf(FabricInferenceMilestone.ModelReady) >= 0 &&
                    milestones.IndexOf(FabricInferenceMilestone.ModelReady) <
                    milestones.IndexOf(FabricInferenceMilestone.FirstTokenReceived),
                    "The acceptance-only cold-load path did not start first-token timing after observed readiness.");
                var observed = deadlines.ToArray();
                Check(observed is [
                    { Source: "Provider", Phase: "ColdLoad", CancelledAt: null },
                    { Source: "Provider", Phase: "FirstTokenAfterReady", CancelledAt: null },
                    { Source: "Provider", Phase: "Generation", CancelledAt: null }
                    ] && observed[0].DeadlineAt > observed[1].StartedAt &&
                    observed[1].BudgetMilliseconds == 10000,
                    "The provider did not record the actual cold-load and resident deadline handoff.");
            },
            inspectRequest: (_, requestBody) =>
            {
                using var document = JsonDocument.Parse(requestBody!);
                Check(!document.RootElement.EnumerateObject()
                    .Any(property => property.Name == "format"),
                    "The acceptance-only cold-load path unexpectedly sent a format field.");
            },
            responseDelay: TimeSpan.FromMilliseconds(200));

        await WithProviderAsync(
            """{"model":"fixture:1","response":"AETHER","done":true,"done_reason":"stop"}""",
            false,
            async provider =>
            {
                await provider.CheckModelAsync(Model, CancellationToken.None);
                var deadlines = new System.Collections.Concurrent.ConcurrentQueue<FabricDeadlineObservation>();
                var statuses = new List<FabricProviderResponseObservation>();
                FabricRuntimeTimeoutException? failure = null;
                try
                {
                    await provider.InferDiagnosticAsync(Model, minimalRequest with
                    {
                        ObserveDeadline = deadlines.Enqueue,
                        ObserveProviderResponse = statuses.Add
                    }, minimalSystem, OllamaDiagnosticFormatMode.None, CancellationToken.None,
                        inventoryAlreadyVerified: true, coldLoadTimeout: TimeSpan.FromSeconds(2),
                        waitForModelReady: async token =>
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(50), token);
                            return DateTimeOffset.UtcNow;
                        }, firstTokenTimeoutForTesting: TimeSpan.FromMilliseconds(100));
                }
                catch (FabricRuntimeTimeoutException ex) { failure = ex; }
                var observed = deadlines.ToArray();
                Check(failure?.Phase == "FirstTokenAfterReady" && statuses.Count == 0 &&
                    observed is [
                        { Phase: "ColdLoad", CancelledAt: null },
                        { Phase: "FirstTokenAfterReady", CancelledAt: null },
                        { Phase: "FirstTokenAfterReady", CancelledAt: not null,
                            OuterCancellationRequested: false, ProviderCancellationRequested: true }
                    ] && observed[2].StartedAt == observed[1].StartedAt &&
                    observed[2].DeadlineAt == observed[1].DeadlineAt &&
                    observed[2].CancelledAt >= observed[1].StartedAt,
                    "A delayed HTTP header did not record the resident first-token timer cancellation.");
            },
            responseHeaderDelay: TimeSpan.FromMilliseconds(350),
            expectClientDisconnect: true);

        var readinessUnobserved = false;
        await WithProviderAsync(
            """{"model":"fixture:1","response":"AETHER","done":true,"done_reason":"stop"}""",
            false,
            async provider =>
            {
                await provider.CheckModelAsync(Model, CancellationToken.None);
                var response = await provider.InferDiagnosticAsync(Model, minimalRequest,
                    minimalSystem, OllamaDiagnosticFormatMode.None, CancellationToken.None,
                    inventoryAlreadyVerified: true, coldLoadTimeout: TimeSpan.FromSeconds(2),
                    waitForModelReady: async token =>
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                        return DateTimeOffset.UtcNow;
                    });
                readinessUnobserved = response.Json == "AETHER" &&
                    response.ModelReadinessObservationFailureType is null;
            });
        Check(readinessUnobserved,
            "A completed valid stream was blocked because model residency was not observed.");

        await WithProviderAsync(
            """{"model":"fixture:1","thinking":"synthetic-private-thinking","response":"{}","done":true,"done_reason":"stop"}""",
            false,
            async provider =>
            {
                var response = await PhiModelDecisionBenchmark.InferQwenGoldenRequestAsync(provider,
                    Model, Request with { Think = false }, CancellationToken.None,
                    coldLoadBudget: TimeSpan.FromSeconds(2),
                    readiness: async token =>
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                        return DateTimeOffset.UtcNow;
                    });
                Check(response.Json == "{}" &&
                    response.StreamMetadata is { ThinkingFieldObserved: true, ThinkingCharacters: > 0 } &&
                    !JsonSerializer.Serialize(response.StreamMetadata).Contains(
                        "synthetic-private-thinking", StringComparison.Ordinal),
                    "The Qwen golden stream did not separate thinking metadata from content.");
            },
            inspectRequest: (line, body) =>
            {
                using var document = JsonDocument.Parse(body!);
                var root = document.RootElement;
                Check(line?.Contains("POST /api/generate", StringComparison.Ordinal) == true &&
                    root.GetProperty("think").ValueKind == JsonValueKind.False &&
                    !root.GetProperty("options").TryGetProperty("think", out _) &&
                    root.TryGetProperty("format", out _),
                    "The Qwen golden request did not send top-level think=false with the answer schema.");
            });

        var successfulProgress = new PhiModelDecisionBenchmark.ProviderSmokeProgress();
        foreach (var phase in new[] { "RuntimeStart", "Inventory", "ModelLoad", "Tokenize",
                     "StreamCompletion", "RuntimeCleanup" })
        {
            successfulProgress.Begin(phase);
            successfulProgress.Complete(phase);
        }
        successfulProgress.CompleteRun();
        var successfulSnapshot = successfulProgress.Snapshot();
        Check(PhiModelDecisionBenchmark.GetProviderSmokeStatus(null, null, cleanupVerified: true) ==
                "PROVIDER SMOKE QUALIFIED" &&
            successfulSnapshot.CurrentPhase == "Completed" &&
            successfulSnapshot.LastCompletedPhase == "RuntimeCleanup" &&
            successfulSnapshot.FailurePhase is null && successfulSnapshot.FailureClass is null &&
            successfulSnapshot.Failure is null,
            "A successful provider report retained failure state or lost its completed phase.");

        var modelLoadFailure = new OllamaStreamException(OllamaStreamFailureKind.ProviderServerError,
            null, "model load failed", OllamaProviderErrorKind.ModelLoadFailed);
        var modelLoadProgress = new PhiModelDecisionBenchmark.ProviderSmokeProgress();
        modelLoadProgress.Begin("Inventory");
        modelLoadProgress.Complete("Inventory");
        modelLoadProgress.Begin("ModelLoad");
        var modelLoadPhase = PhiModelDecisionBenchmark.ResolveProviderSmokeFailurePhase(
            modelLoadFailure, "ModelLoadFailed", modelLoadProgress.CurrentPhase!);
        modelLoadProgress.Fail(modelLoadPhase, "ModelLoadFailed", modelLoadFailure.Message);
        var modelLoadSnapshot = modelLoadProgress.Snapshot();
        Check(modelLoadSnapshot.FailurePhase == "ModelLoad" &&
            modelLoadSnapshot.LastCompletedPhase == "Inventory" &&
            modelLoadSnapshot.Failure is not null,
            "A model-load failure did not preserve the preceding completed phase.");

        var tokenizerFailure = new OllamaStreamException(OllamaStreamFailureKind.ProviderServerError,
            null, "tokenizer timed out", OllamaProviderErrorKind.TokenizerTimeout);
        var tokenizerProgress = new PhiModelDecisionBenchmark.ProviderSmokeProgress();
        tokenizerProgress.Begin("Inventory");
        tokenizerProgress.Complete("Inventory");
        tokenizerProgress.Begin("ModelLoad");
        var tokenizerClass = PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(tokenizerFailure);
        var tokenizerPhase = PhiModelDecisionBenchmark.ResolveProviderSmokeFailurePhase(
            tokenizerFailure, tokenizerClass, tokenizerProgress.CurrentPhase);
        tokenizerProgress.Fail(tokenizerPhase, tokenizerClass, tokenizerFailure.Message);
        var tokenizerSnapshot = tokenizerProgress.Snapshot();
        Check(tokenizerSnapshot.FailurePhase == "Tokenize" &&
            tokenizerSnapshot.LastCompletedPhase == "Inventory",
            "A tokenizer failure was not separated from model loading.");

        var streamCompletionFailure = new OllamaStreamException(
            OllamaStreamFailureKind.IncompleteStream, null);
        var streamProgress = new PhiModelDecisionBenchmark.ProviderSmokeProgress();
        streamProgress.Begin("Tokenize");
        streamProgress.Complete("Tokenize");
        streamProgress.Begin("StreamCompletion");
        var streamClass = PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(
            streamCompletionFailure);
        var streamPhase = PhiModelDecisionBenchmark.ResolveProviderSmokeFailurePhase(
            streamCompletionFailure, streamClass, streamProgress.CurrentPhase);
        streamProgress.Fail(streamPhase, streamClass, streamCompletionFailure.Message);
        var streamSnapshot = streamProgress.Snapshot();
        Check(streamSnapshot.FailurePhase == "StreamCompletion" &&
            streamSnapshot.LastCompletedPhase == "Tokenize",
            "A stream-completion failure did not preserve the last completed tokenizer phase.");

        var cleanupProgress = new PhiModelDecisionBenchmark.ProviderSmokeProgress();
        cleanupProgress.Begin("StreamCompletion");
        cleanupProgress.Complete("StreamCompletion");
        cleanupProgress.Begin("RuntimeCleanup");
        cleanupProgress.Fail("RuntimeCleanup", "UnknownInfrastructureFailure",
            "synthetic cleanup failure");
        var cleanupSnapshot = cleanupProgress.Snapshot();
        Check(cleanupSnapshot.FailurePhase == "RuntimeCleanup" &&
            cleanupSnapshot.LastCompletedPhase == "StreamCompletion" &&
            cleanupSnapshot.Failure == "synthetic cleanup failure",
            "A cleanup failure was not reported independently from the completed stream.");

        var observedChunks = new List<FabricInferenceStreamChunk>();
        var observedResponses = new List<FabricProviderResponseObservation>();
        await SuccessAsync(
            "{\"model\":\"fixture:1\",\"created_at\":\"2026-01-01T00:00:00Z\",\"response\":\"Grüße \",\"done\":false}\n" +
            "{\"model\":\"fixture:1\",\"response\":\"AETHER\",\"done\":true,\"done_reason\":\"stop\"," +
            "\"total_duration\":500000000,\"load_duration\":10000000,\"prompt_eval_count\":11," +
            "\"prompt_eval_duration\":100000000,\"eval_count\":2,\"eval_duration\":250000000}",
            (response, milestones) =>
            {
                Check(response.Json == "Grüße AETHER", "Normal NDJSON chunks did not preserve UTF-8 content.");
                Check(response.ModelId == Model.Id && response.DoneReason == "stop",
                    "Normal final chunk did not preserve model identity and done reason.");
                Check(response.InputTokens == 11 && response.OutputTokens == 2 &&
                    response.PromptEvaluationSeconds == 0.1 && response.GenerationSeconds == 0.25 &&
                    response.LoadSeconds == 0.01 && response.TotalDurationSeconds == 0.5,
                    "Final chunk metrics were not converted from nanoseconds.");
                Check(milestones.Count(item => item == FabricInferenceMilestone.FirstTokenReceived) == 1 &&
                    milestones.Contains(FabricInferenceMilestone.Completed),
                    "First token or completion milestones were not recorded exactly once.");
            }, observeProviderResponse: observedResponses.Add, observeStreamChunk: observedChunks.Add);
        Check(observedResponses is [{ StatusCode: 200 }] &&
            observedChunks is
            [
                { ChunkIndex: 1, ResponseCharacters: 6, DoneFieldObserved: true, Done: false },
                { ChunkIndex: 2, ResponseCharacters: 6, DoneFieldObserved: true, Done: true, DoneReason: "stop" }
            ],
            "Multi-chunk stream observations did not preserve chunk order and done metadata.");
        await MissingModelOnIntermediateChunk_UsesRequestModel(Check);

        await SuccessAsync(
            "{\"response\":\"part\",\"done\":false}\n" +
            "{\"response\":\"\",\"done\":true,\"model\":\"fixture:1\",\"eval_count\":1}",
            (response, _) => Check(response.Json == "part" && response.OutputTokens == 1,
                "A model reported only in the final chunk was rejected."));

        await SuccessAsync(
            "{\"done\":true,\"prompt_eval_count\":4,\"eval_count\":0,\"total_duration\":1000000}",
            (response, milestones) =>
            {
                Check(response.Json.Length == 0 && response.InputTokens == 4 &&
                    response.OutputTokens == 0 && response.GenerationSeconds is null,
                    "A final metadata-only chunk was not accepted or missing metrics were fabricated.");
                Check(!milestones.Contains(FabricInferenceMilestone.FirstTokenReceived) &&
                    !milestones.Contains(FabricInferenceMilestone.LastTokenReceived),
                    "Metadata-only chunks emitted token milestones.");
            });

        await SuccessAsync(
            """{"model":"fixture:1","created_at":null,"response":null,"thinking":null,"done":true,"done_reason":null,"eval_count":null}""",
            (response, _) =>
            {
                Check(response.Json.Length == 0 && response.OutputTokens is null &&
                    response.DoneReason is null &&
                    response.StreamMetadata is
                    {
                        ResponseFieldObserved: true, ResponseCharacters: 0,
                        ResponseSha256: null, ThinkingFieldObserved: true,
                        ThinkingCharacters: 0, ThinkingSha256: null
                    },
                    "Nullable optional response fields were rejected or fabricated as content.");
            });

        await SuccessAsync(
            "{\"model\":\"fixture:1\",\"response\":\"\",\"done\":false}\n" +
            "{\"model\":\"fixture:1\",\"response\":\"x\",\"done\":false}\n" +
            "{\"model\":\"fixture:1\",\"response\":\"\",\"done\":true}",
            (response, milestones) =>
            {
                Check(response.Json == "x", "Empty response chunks changed the generated text.");
                Check(milestones.Count(item => item == FabricInferenceMilestone.FirstTokenReceived) == 1,
                    "An empty response chunk emitted FirstTokenReceived.");
            });

        var errorMilestones = new List<FabricInferenceMilestone>();
        var providerError = await FailureAsync(
            "{\"response\":\"ä\",\"error\":\"model load failed\"}", errorMilestones);
        Check(providerError.FailureKind == OllamaStreamFailureKind.ProviderServerError &&
            providerError.ProviderErrorKind == OllamaProviderErrorKind.ModelLoadFailed &&
            providerError.ProviderErrorMessage == "model load failed",
            "An Ollama error chunk was not classified before content processing.");
        Check(PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(providerError) == "ModelLoadFailed",
            "The minimal provider smoke did not classify an Ollama model-load failure.");
        Check(providerError.ChunkDiagnostic is
            { JsonParseable: true, ErrorPresent: true, ModelPresent: false } errorDiagnostic &&
            errorDiagnostic.ByteLength > errorDiagnostic.CharacterLength &&
            errorDiagnostic.Sha256.Length == 64 &&
            !providerError.Message.Contains("ä", StringComparison.Ordinal),
            "Provider error diagnostics were not bounded and data-sparse.");
        Check(!errorMilestones.Contains(FabricInferenceMilestone.FirstTokenReceived),
            "An error chunk emitted FirstTokenReceived.");
        var runnerConnectionFailure = await FailureAsync(
            """{"error":"Post \"http://127.0.0.1:9689/tokenize\": dial tcp 127.0.0.1:9689: connectex: connection refused"}""");
        Check(runnerConnectionFailure.ProviderErrorKind == OllamaProviderErrorKind.RunnerConnectionRefused &&
            runnerConnectionFailure.ProviderErrorMessage?.Contains("dial tcp", StringComparison.Ordinal) == true,
            "An internal Ollama runner connection refusal was not classified precisely.");
        Check(PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(runnerConnectionFailure) ==
                "RunnerConnectionRefused",
            "The minimal provider smoke did not preserve the runner-refused failure class.");
        var runnerReset = await FailureAsync(
            """{"error":"Post \"http://127.0.0.1:9689/tokenize\": read tcp 127.0.0.1:50000->127.0.0.1:9689: connection reset by peer"}""");
        Check(runnerReset.ProviderErrorKind == OllamaProviderErrorKind.RunnerConnectionReset,
            "An internal Ollama runner connection reset was not distinguished.");
        Check(PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(runnerReset) ==
                "RunnerConnectionReset",
            "The minimal provider smoke did not preserve the runner-reset failure class.");
        var tokenizerTimeout = await FailureAsync(
            """{"error":"Post \"http://127.0.0.1:9689/tokenize\": context deadline exceeded"}""");
        Check(tokenizerTimeout.ProviderErrorKind == OllamaProviderErrorKind.TokenizerTimeout,
            "An internal tokenizer timeout was not distinguished.");
        Check(PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(tokenizerTimeout) ==
                "TokenizerTimeout",
            "The minimal provider smoke did not distinguish a tokenizer timeout.");
        var tokenizerProtocol = await FailureAsync(
            """{"error":"Post \"http://127.0.0.1:9689/tokenize\": invalid response protocol"}""");
        Check(tokenizerProtocol.ProviderErrorKind == OllamaProviderErrorKind.TokenizerProtocolError,
            "An internal tokenizer protocol failure was not distinguished.");
        Check(PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(tokenizerProtocol) ==
                "TokenizerProtocolError",
            "The minimal provider smoke did not classify an invalid tokenizer protocol.");
        var tokenizerClientFailure = await FailureAsync(
            """{"error":"Post \"http://127.0.0.1:9689/tokenize\": dial tcp 127.0.0.1:9689: connectex"}""");
        Check(tokenizerClientFailure.ProviderErrorKind == OllamaProviderErrorKind.OllamaRunnerClientFailure,
            "An unqualified internal tokenizer client failure was overclassified.");
        using (var listenState = JsonDocument.Parse("2"))
        using (var otherState = JsonDocument.Parse("5"))
        using (var textualListenState = JsonDocument.Parse("\"Listen\""))
        {
            Check(PhiModelDecisionBenchmark.IsListeningState(listenState.RootElement) &&
                PhiModelDecisionBenchmark.IsListeningState(textualListenState.RootElement) &&
                !PhiModelDecisionBenchmark.IsListeningState(otherState.RootElement),
                "Numeric TCP listener states were not interpreted precisely.");
        }
        Check(await PhiModelDecisionBenchmark.ProbeRunnerHealthAsync(null, null) ==
            "NotApplicableNoRunnerPort",
            "Runner health was reported as failed when no runner port was discovered.");
        var genericRunnerFailure = new OllamaStreamException(
            OllamaStreamFailureKind.ProviderServerError, null,
            "Post http://127.0.0.1:9689/tokenize failed",
            OllamaProviderErrorKind.OllamaRunnerClientFailure);
        using (var notListening = JsonDocument.Parse(
                   """{"runnerProcesses":[{"Name":"llama-server.exe"}],"listeners":[]}"""))
        using (var exited = JsonDocument.Parse("""{"runnerProcesses":[],"listeners":[]}"""))
        {
            Check(PhiModelDecisionBenchmark.ClassifyRunnerFailure(genericRunnerFailure,
                    notListening.RootElement, null, "NotListening") == "RunnerNotListening",
                "A live runner without a listening port was not classified precisely.");
            var exitedClass = PhiModelDecisionBenchmark.ClassifyRunnerFailure(genericRunnerFailure,
                exited.RootElement,
                new LocalOllamaRuntimeOutput("", "runner process exited with code 1",
                    true, false, false, null, null), "NotListening");
            Check(exitedClass == "RunnerExited" &&
                PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(genericRunnerFailure,
                    exitedClass) == "RunnerExited",
                "An observed runner exit was not distinguished from a generic client failure.");
            Check(PhiModelDecisionBenchmark.ClassifyRunnerFailure(genericRunnerFailure,
                    notListening.RootElement, null, "Failed:HTTP500") == "RunnerHealthFailed",
                "A failed runner health response was not classified.");
        }

        var httpResourceFailure = await HttpFailureAsync(500,
            """{"error":"failed to allocate CUDA memory for runner"}""");
        Check(httpResourceFailure.Diagnostic.FailureKind == OllamaProviderErrorKind.RuntimeResourceFailure &&
            httpResourceFailure.Diagnostic.Method == "POST" &&
            httpResourceFailure.Diagnostic.Path == "/api/generate" &&
            httpResourceFailure.Diagnostic.StatusCode == 500,
            "An Ollama HTTP 500 resource error lost its phase or classification.");
        Check(PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(httpResourceFailure) ==
                "RuntimeResourceFailure",
            "The minimal provider smoke did not classify a measured runtime resource failure.");
        Check(httpResourceFailure.Diagnostic.BodyPresent &&
            httpResourceFailure.Diagnostic.PropertyNames.Contains("error", StringComparer.Ordinal) &&
            httpResourceFailure.Diagnostic.ErrorText?.Contains("CUDA", StringComparison.Ordinal) == true &&
            httpResourceFailure.Diagnostic.CapturedBodySha256.Length == 64,
            "The bounded Ollama HTTP error body was not diagnosed.");

        var contextFailure = await HttpFailureAsync(400,
            """{"error":"input exceeds the context length"}""");
        Check(contextFailure.Diagnostic.FailureKind == OllamaProviderErrorKind.ContextLimitExceeded,
            $"An Ollama context-window error was not distinguished from a generic 400 " +
            $"(kind={contextFailure.Diagnostic.FailureKind}, error={contextFailure.Diagnostic.ErrorText}, " +
            $"truncated={contextFailure.Diagnostic.BodyTruncated}).");
        var unavailableModel = await HttpFailureAsync(404,
            """{"error":"model not found"}""");
        Check(unavailableModel.Diagnostic.FailureKind == OllamaProviderErrorKind.ModelUnavailable,
            "An unavailable Ollama model was not distinguished.");
        var loadFailure = await HttpFailureAsync(500,
            """{"error":"failed to load model"}""");
        Check(loadFailure.Diagnostic.FailureKind == OllamaProviderErrorKind.ModelLoadFailed,
            "An Ollama model-load failure was not distinguished.");
        var invalidRequest = await HttpFailureAsync(400,
            """{"error":"invalid format schema"}""");
        Check(invalidRequest.Diagnostic.FailureKind == OllamaProviderErrorKind.InvalidRequest,
            "An invalid Ollama request or schema was not distinguished.");
        var unknownInternal = await HttpFailureAsync(500,
            """{"error":"unexpected backend failure"}""");
        Check(unknownInternal.Diagnostic.FailureKind == OllamaProviderErrorKind.OllamaInternalServerError,
            "An unclassified Ollama HTTP 500 was not reported as an internal server error.");
        Check(PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(unknownInternal) ==
                "ProviderServerError",
            "The minimal provider smoke did not classify a generic Ollama HTTP 500.");
        var oversizedError = await HttpFailureAsync(500,
            "{\"error\":\"" + new string('x', 20_000) + "\"}");
        Check(oversizedError.Diagnostic.BodyTruncated &&
            oversizedError.Diagnostic.CapturedBodyLength == 16 * 1024 &&
            oversizedError.Diagnostic.ErrorText is null,
            "An oversized Ollama HTTP error body was not bounded.");

        foreach (var formatMode in Enum.GetValues<OllamaDiagnosticFormatMode>())
        {
            await WithProviderAsync(
                "{\"model\":\"fixture:1\",\"response\":\"OK\",\"done\":true,\"prompt_eval_count\":3,\"eval_count\":1}",
                false,
                async provider =>
                {
                    var response = await provider.InferDiagnosticAsync(Model, Request,
                        "Antworte kurz mit OK.", formatMode, CancellationToken.None);
                    Check(response.Json == "OK" && provider.LastInferenceRequestDiagnostic is
                        { Method: "POST", Path: "/api/generate", ContentType: "application/json; charset=utf-8",
                            Streaming: true, ModelId: "fixture:1", InputTokens: 3 },
                        $"Diagnostic request metadata was incomplete for {formatMode}.");
                },
                inspectRequest: (_, requestBody) =>
                {
                    using var document = JsonDocument.Parse(requestBody!);
                    var root = document.RootElement;
                    var hasFormat = root.TryGetProperty("format", out var format);
                    Check(hasFormat == (formatMode != OllamaDiagnosticFormatMode.None),
                        $"Diagnostic format mode {formatMode} did not match the serialized request.");
                    if (formatMode == OllamaDiagnosticFormatMode.Json)
                        Check(format.ValueKind == JsonValueKind.String && format.GetString() == "json",
                            "The JSON-object diagnostic mode did not send format=json.");
                    if (formatMode == OllamaDiagnosticFormatMode.AetherSchema)
                        Check(format.ValueKind == JsonValueKind.Object &&
                            format.GetProperty("type").GetString() == "object",
                            "The AETHER-schema diagnostic mode did not send the current schema.");
                });
        }

        var malformed = await FailureAsync("{not-json}\n");
        Check(malformed.FailureKind == OllamaStreamFailureKind.MalformedStreamChunk &&
            malformed.ChunkDiagnostic is { JsonParseable: false, ChunkIndex: 1 },
            "Invalid JSON was not classified as MalformedStreamChunk.");

        var incompleteChunks = new List<FabricInferenceStreamChunk>();
        var incomplete = await FailureAsync(
            "{\"model\":\"fixture:1\",\"response\":\"partial\",\"done\":false}\n",
            streamChunks: incompleteChunks);
        Check(incomplete.FailureKind == OllamaStreamFailureKind.IncompleteStream &&
            incomplete.ChunkDiagnostic is { ResponseLength: 7, ModelPresent: true },
            "A valid stream ending without done=true was not classified as IncompleteStream.");
        Check(incompleteChunks is
            [{ ResponseCharacters: 7, DoneFieldObserved: true, Done: false }],
            "An incomplete stream did not retain the final observed chunk metadata.");
        Check(PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(incomplete) == "IncompleteStream",
            "The minimal provider smoke did not preserve the incomplete-stream failure class.");

        var missingDoneChunks = new List<FabricInferenceStreamChunk>();
        var missingDone = await FailureAsync(
            "{\"model\":\"fixture:1\",\"response\":\"partial\"}\n",
            streamChunks: missingDoneChunks);
        Check(missingDone.FailureKind == OllamaStreamFailureKind.IncompleteStream &&
            missingDoneChunks is
            [{ ResponseCharacters: 7, DoneFieldObserved: false, Done: null }],
            "A stream missing its done field was not distinguished from done=false.");

        var mismatch = await FailureAsync(
            "{\"model\":\"other:1\",\"response\":\"x\",\"done\":true}");
        Check(mismatch.FailureKind == OllamaStreamFailureKind.ModelIdentityMismatch,
            "An explicitly mismatched model identity was accepted.");
        Check(PhiModelDecisionBenchmark.ClassifyProviderSmokeFailure(mismatch) == "ModelIdentityMismatch",
            "The minimal provider smoke did not preserve the model-identity failure class.");

        await SuccessAsync(
            "{\"future_metadata\":1}\n{\"model\":\"fixture:1\",\"response\":\"ok\",\"done\":true}",
            (response, _) => Check(response.Json == "ok",
                "A bounded unknown chunk prevented subsequent stream progress."));

        var unsupported = await FailureAsync(
            "{\"future_a\":1}\n{\"future_b\":2}\n{\"future_c\":3}\n");
        Check(unsupported.FailureKind == OllamaStreamFailureKind.UnsupportedStreamChunk &&
            unsupported.ChunkDiagnostic is { ChunkIndex: 3, PropertyNames: ["future_c"] },
            "Repeated unknown chunks without progress were not bounded and classified.");
        var metadataOnly = await FailureAsync(
            "{\"model\":\"fixture:1\"}\n{\"model\":\"fixture:1\"}\n{\"model\":\"fixture:1\"}");
        Check(metadataOnly.FailureKind == OllamaStreamFailureKind.UnsupportedStreamChunk,
            "Repeated model-only chunks were incorrectly treated as stream progress.");

        await SuccessAsync(
            "\uFEFF{\"response\":\"Grüße\",\"done\":true}",
            (response, milestones) =>
            {
                Check(response.Json == "Grüße", "A BOM or final line without newline was not handled.");
                Check(milestones.Contains(FabricInferenceMilestone.FirstTokenReceived),
                    "UTF-8 response text did not establish the first-token milestone.");
            }, fragmentResponse: true);

        var invalidMetric = await FailureAsync(
            "{\"response\":\"ok\",\"done\":true,\"eval_count\":-1}");
        Check(invalidMetric.FailureKind == OllamaStreamFailureKind.MalformedStreamChunk,
            "An invalid optional statistic was accepted as a final metric.");

        var reportDirectory = Path.Combine(Path.GetTempPath(), "Aether.PhiPartialReport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, "report.json");
        try
        {
            PhiModelDecisionBenchmark.WriteJsonAtomically(reportPath, new { Status = "Running", Case = "NotStarted" });
            PhiModelDecisionBenchmark.WriteJsonAtomically(reportPath,
                new { Status = "AbortedProvider", Case = "ProviderFailed" });
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
            Check(report.RootElement.GetProperty("status").GetString() == "AbortedProvider" &&
                report.RootElement.GetProperty("case").GetString() == "ProviderFailed",
                "Atomic report replacement did not preserve the latest partial status.");
            Check(!Directory.EnumerateFiles(reportDirectory, "*.tmp").Any(),
                "Atomic partial report left a temporary file.");
        }
        finally
        {
            if (Directory.Exists(reportDirectory)) Directory.Delete(reportDirectory, recursive: true);
        }

        return assertions;
    }

    private static async Task InventoryResponseContractsAsync(Action<bool, string> check)
    {
        await WithInventoryResponseAsync("/api/version",
            Encoding.UTF8.GetBytes("""{"version":"0.40.15"}"""), "application/json; charset=utf-8",
            200, null, async provider =>
            {
                var version = await provider.ReadOllamaVersionAsync(CancellationToken.None);
                check(version == "0.40.15", "The Ollama version inventory did not read the version field.");
                check(provider.LastInventoryResponseDiagnostic is
                    { StatusCode: 200, Utf8Valid: true, JsonParseable: true, TopLevelObject: true,
                        FirstNonWhitespaceCodePoint: '{' } diagnostic &&
                    diagnostic.BodySha256.Length == 64 &&
                    diagnostic.PropertyNames.Contains("version", StringComparer.Ordinal),
                    "A valid version response did not retain bounded HTTP/JSON metadata.");
            });

        var validTags = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            models = new[] { new { name = Model.Id, digest = "sha256:" + Model.Digest } }
        }));
        await WithInventoryResponseAsync("/api/tags", validTags, "application/json", 200, null,
            async provider =>
            {
                await provider.CheckModelAsync(Model, CancellationToken.None);
                check(provider.LastInventory is { Reachable: true, Found: true } &&
                    provider.LastInventoryResponseDiagnostic is { TopLevelObject: true } diagnostic &&
                    diagnostic.PropertyNames.Contains("models", StringComparer.Ordinal),
                    "A valid tags inventory did not confirm the registered model.");
            });

        await ExpectInventoryFailureAsync("/api/tags", """{"not_models":[]}""", "application/json",
            200, null, OllamaInventoryFailureKind.InvalidInventoryContract, check);
        await ExpectInventoryFailureAsync("/api/version", "A", null, 200, null,
            OllamaInventoryFailureKind.InvalidInventoryResponse, check);
        await ExpectInventoryFailureAsync("/api/version", "A", "text/plain", 200, null,
            OllamaInventoryFailureKind.UnexpectedInventoryContentType, check);
        await ExpectInventoryFailureAsync("/api/version", "<html>gateway</html>", "text/html", 200, null,
            OllamaInventoryFailureKind.UnexpectedInventoryHtmlResponse, check);
        await ExpectInventoryFailureAsync("/api/version", "{}", "application/xml", 200, null,
            OllamaInventoryFailureKind.UnsupportedInventoryContentType, check);
        await ExpectInventoryFailureAsync("/api/version", "{", "application/json", 200, null,
            OllamaInventoryFailureKind.MalformedInventoryResponse, check);
        await ExpectInventoryFailureAsync("/api/version", "", "application/json", 200, null,
            OllamaInventoryFailureKind.EmptyInventoryResponse, check);

        foreach (var (status, kind) in new[]
        {
            (401, OllamaInventoryFailureKind.InventoryAccessDenied),
            (403, OllamaInventoryFailureKind.InventoryAccessDenied),
            (404, OllamaInventoryFailureKind.InventoryEndpointNotFound),
            (409, OllamaInventoryFailureKind.InventoryConflict),
            (429, OllamaInventoryFailureKind.InventoryRateLimited),
            (500, OllamaInventoryFailureKind.InventoryServerError)
        })
            await ExpectInventoryFailureAsync("/api/version", """{"error":"unavailable"}""",
                "application/json", status, null, kind, check);

        await ExpectInventoryFailureAsync("/api/version", "starting", "text/plain", 503, null,
            OllamaInventoryFailureKind.InventoryEndpointNotReady, check);
        await ExpectInventoryFailureAsync("/api/version", "redirect", "text/plain", 302,
            "/api/tags", OllamaInventoryFailureKind.UnexpectedInventoryRedirect, check);

        await WithInventoryResponseAsync("/api/version",
            [0x7B, 0x22, 0x76, 0x22, 0x3A, 0x22, 0xC3, 0x28, 0x22, 0x7D],
            "application/json", 200, null, async provider =>
            {
                try
                {
                    await provider.ReadOllamaVersionAsync(CancellationToken.None);
                    check(false, "Invalid UTF-8 was accepted as an Ollama inventory response.");
                }
                catch (OllamaInventoryException ex)
                {
                    check(ex.FailureKind == OllamaInventoryFailureKind.MalformedInventoryResponse &&
                        !ex.Diagnostic.Utf8Valid,
                        "Invalid UTF-8 was not classified using response metadata.");
                }
            });

        var oversized = Encoding.UTF8.GetBytes("{\"version\":\"" + new string('x', 1024 * 1024) + "\"}");
        await WithInventoryResponseAsync("/api/version", oversized, "application/json", 200, null,
            async provider =>
            {
                try
                {
                    await provider.ReadOllamaVersionAsync(CancellationToken.None);
                    check(false, "An oversized inventory response was accepted.");
                }
                catch (OllamaInventoryException ex)
                {
                    check(ex.FailureKind == OllamaInventoryFailureKind.InventoryResponseTooLarge &&
                        ex.Diagnostic.BodyTruncated && ex.Diagnostic.BytesRead <= 1024 * 1024 + 1 &&
                        !ex.Message.Contains(new string('x', 32), StringComparison.Ordinal),
                        "An oversized body exceeded its capture limit or exposed response text.");
                }
            });

        await WithInventoryResponseAsync("/api/tags", Encoding.UTF8.GetBytes("A"),
            "text/plain", 200, null, async provider =>
            {
                var inspection = await provider.InspectTagsResponseOnceAsync(CancellationToken.None);
                check(inspection.Classification == OllamaInventoryFailureKind.UnexpectedInventoryContentType.ToString() &&
                    inspection.CharactersExamined <= 256 && inspection.Diagnostic.BytesRead <= 256,
                    "The optional second tags inspection exceeded its bounded diagnostic contract.");
            });
    }

    private static async Task ExpectInventoryFailureAsync(string path, string body, string? contentType,
        int statusCode, string? location, OllamaInventoryFailureKind expected,
        Action<bool, string> check) =>
        await WithInventoryResponseAsync(path, Encoding.UTF8.GetBytes(body), contentType, statusCode,
            location, async provider =>
            {
                try
                {
                    if (path == "/api/tags")
                        await provider.CheckModelAsync(Model, CancellationToken.None);
                    else
                        await provider.ReadOllamaVersionAsync(CancellationToken.None);
                    check(false, $"Inventory response {statusCode} {contentType} was accepted.");
                }
                catch (OllamaInventoryException ex)
                {
                    check(ex.FailureKind == expected,
                        $"Inventory response {statusCode} {contentType} was classified as {ex.FailureKind}, expected {expected}.");
                }
            });

    private static async Task WithInventoryResponseAsync(string path, byte[] responseBody,
        string? contentType, int statusCode, string? location, Func<CompatibleInferenceProvider, Task> test)
    {
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var serving = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(stop.Token);
            await using var network = client.GetStream();
            using var reader = new StreamReader(network, Encoding.ASCII, false, 4096, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(stop.Token);
            string? line;
            while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(stop.Token))) { }
            var reasonPhrase = statusCode switch
            {
                200 => "OK",
                302 => "Found",
                401 => "Unauthorized",
                403 => "Forbidden",
                404 => "Not Found",
                409 => "Conflict",
                429 => "Too Many Requests",
                500 => "Internal Server Error",
                503 => "Service Unavailable",
                _ => "Fixture Response"
            };
            var headers = new StringBuilder().Append($"HTTP/1.1 {statusCode} {reasonPhrase}\r\n");
            if (contentType is not null) headers.Append($"Content-Type: {contentType}\r\n");
            if (location is not null) headers.Append($"Location: {location}\r\n");
            headers.Append($"Content-Length: {responseBody.Length}\r\nConnection: close\r\n\r\n");
            await network.WriteAsync(Encoding.ASCII.GetBytes(headers.ToString()), stop.Token);
            await network.WriteAsync(responseBody, stop.Token);
            if (requestLine is null || !requestLine.Contains(path, StringComparison.Ordinal))
                throw new IOException("Inventory fixture received an unexpected request path.");
        }, stop.Token);

        try
        {
            using var provider = new CompatibleInferenceProvider("ollama-inventory-contract-fixture",
                FabricProviderKind.Ollama, endpoint);
            await test(provider);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            try { await serving; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private static Task MissingModelOnIntermediateChunk_UsesRequestModel(Action<bool, string> check) =>
        SuccessAsync(
            "{\"model\":\"fixture:1\",\"response\":\"A\",\"done\":false}\n" +
            "{\"response\":\"ETHER\",\"done\":false}\n" +
            "{\"response\":\"\",\"done\":true,\"eval_count\":2}",
            (response, milestones) =>
            {
                check(response.Json == "AETHER" && response.OutputTokens == 2,
                    "A later chunk without model did not use the requested model identity.");
                check(milestones.Count(item => item == FabricInferenceMilestone.FirstTokenReceived) == 1,
                    "The missing-model regression emitted an incorrect first-token count.");
            });

    private static async Task SuccessAsync(string streamBody,
        Action<FabricResponse, List<FabricInferenceMilestone>> validate, bool fragmentResponse = false,
        Action<FabricProviderResponseObservation>? observeProviderResponse = null,
        Action<FabricInferenceStreamChunk>? observeStreamChunk = null)
    {
        await WithProviderAsync(streamBody, fragmentResponse, async provider =>
        {
            var milestones = new List<FabricInferenceMilestone>();
            var response = await provider.InferAsync(Model, Request with
            {
                ObserveInferenceMilestone = (milestone, _) => milestones.Add(milestone),
                ObserveProviderResponse = observeProviderResponse,
                ObserveStreamChunk = observeStreamChunk
            }, CancellationToken.None);
            validate(response, milestones);
        });
    }

    private static async Task<OllamaStreamException> FailureAsync(string streamBody,
        List<FabricInferenceMilestone>? milestones = null,
        List<FabricInferenceStreamChunk>? streamChunks = null)
    {
        OllamaStreamException? failure = null;
        await WithProviderAsync(streamBody, false, async provider =>
        {
            try
            {
                await provider.InferAsync(Model, Request with
                {
                    ObserveInferenceMilestone = milestones is null
                        ? null
                        : (milestone, _) => milestones.Add(milestone),
                    ObserveStreamChunk = streamChunks is null ? null : streamChunks.Add
                }, CancellationToken.None);
            }
            catch (OllamaStreamException ex)
            {
                failure = ex;
            }
        });
        return failure ?? throw new InvalidOperationException("Expected a typed Ollama stream failure.");
    }

    private static async Task WithProviderAsync(string streamBody, bool fragmentResponse,
        Func<CompatibleInferenceProvider, Task> test, int inferenceStatusCode = 200,
        Action<string?, string?>? inspectRequest = null, TimeSpan? responseDelay = null,
        TimeSpan? responseHeaderDelay = null, bool expectClientDisconnect = false)
    {
        using var stop = new CancellationTokenSource();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var tags = JsonSerializer.Serialize(new
        {
            models = new[] { new { name = Model.Id, digest = "sha256:" + Model.Digest } }
        });
        var serving = Task.Run(async () =>
        {
            for (var index = 0; index < 2; index++)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                await using var network = client.GetStream();
                using var reader = new StreamReader(network, Encoding.ASCII, false, 4096, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(stop.Token);
                var contentLength = 0;
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(stop.Token)))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        contentLength = int.Parse(line.Split(':')[1].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                }
                string? requestBody = null;
                if (contentLength > 0)
                {
                    var body = new char[contentLength];
                    if (await reader.ReadBlockAsync(body.AsMemory(), stop.Token) != contentLength)
                        throw new IOException("Fixture request body was truncated.");
                    requestBody = new string(body);
                }
                var responseText = index == 0 ? tags : streamBody;
                var responseBytes = Encoding.UTF8.GetBytes(responseText);
                var statusCode = index == 0 ? 200 : inferenceStatusCode;
                var reasonPhrase = statusCode switch
                {
                    200 => "OK",
                    400 => "Bad Request",
                    404 => "Not Found",
                    422 => "Unprocessable Entity",
                    500 => "Internal Server Error",
                    _ => "Provider Error"
                };
                var contentType = index == 0 || statusCode != 200
                    ? "application/json" : "application/x-ndjson";
                if (index == 1 && responseHeaderDelay is { } headerDelay)
                    await Task.Delay(headerDelay, stop.Token);
                try
                {
                    await network.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {statusCode} {reasonPhrase}\r\nContent-Type: {contentType}\r\nContent-Length: {responseBytes.Length}\r\nConnection: close\r\n\r\n"),
                        stop.Token);
                    if (index == 1 && responseDelay is { } delay)
                        await Task.Delay(delay, stop.Token);
                    if (index == 1 && fragmentResponse)
                    {
                        for (var offset = 0; offset < responseBytes.Length; offset++)
                        {
                            await network.WriteAsync(responseBytes.AsMemory(offset, 1), stop.Token);
                            await network.FlushAsync(stop.Token);
                        }
                    }
                    else
                    {
                        await network.WriteAsync(responseBytes, stop.Token);
                    }
                }
                catch (IOException) when (index == 1 && expectClientDisconnect) { }
                if (requestLine is null) throw new IOException("Fixture received an empty HTTP request.");
                if (index == 1) inspectRequest?.Invoke(requestLine, requestBody);
            }
        }, stop.Token);

        try
        {
            using var provider = new CompatibleInferenceProvider("ollama-stream-contract-fixture",
                FabricProviderKind.Ollama, endpoint);
            await test(provider);
            await serving.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            try { await serving; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private static async Task<OllamaHttpException> HttpFailureAsync(int statusCode, string body)
    {
        OllamaHttpException? failure = null;
        await WithProviderAsync(body, false, async provider =>
        {
            try { await provider.InferAsync(Model, Request, CancellationToken.None); }
            catch (OllamaHttpException ex) { failure = ex; }
        }, statusCode);
        return failure ?? throw new InvalidOperationException("Expected a typed Ollama HTTP failure.");
    }
}
