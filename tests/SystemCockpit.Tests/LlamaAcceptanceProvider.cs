using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AetherOperations.Intelligence;

internal sealed class LlamaAcceptanceProvider(HttpClient client, Uri endpoint,
    TimeSpan? firstTokenBudget = null, TimeSpan? generationBudget = null) : IAetherInferenceProvider
{
    internal const string Nemotron30BCandidateModelId = "nemotron-3-nano-30b-a3b-q4km";
    internal const string NemotronNano9BV2CandidateModelId = "nemotron-nano-9b-v2-q4km";
    internal const string NemotronNano12BV2CandidateModelId = "nemotron-nano-12b-v2-q4km";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static JsonSerializerOptions InstructionJsonOptions { get; } =
        new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
    public FabricProviderInfo Info { get; } =
        new(1, "aether.llama.acceptance", FabricProviderKind.OpenAiCompatible, FabricStatus.Ready,
            "Isolated llama.cpp acceptance", endpoint);
    public LlamaStreamObservation LastObservation { get; private set; } = new();

    internal static object CreateBody(string model, string system, string prompt, int maximumTokens,
        object? schema) => new
    {
        model,
        messages = new[] { new { role = "system", content = system }, new { role = "user", content = prompt } },
        stream = true,
        stream_options = new { include_usage = true },
        chat_template_kwargs = new { enable_thinking = false },
        reasoning_format = "deepseek",
        temperature = 0,
        top_k = 20,
        top_p = 0.95,
        min_p = 0,
        presence_penalty = 1.5,
        repeat_penalty = 1,
        repeat_last_n = 64,
        samplers = new[] { "penalties", "dry", "top_n_sigma", "top_k", "typ_p", "top_p", "min_p", "xtc", "temperature" },
        max_tokens = maximumTokens,
        response_format = schema is null ? null : new { type = "json_schema", schema }
    };

    public Task<FabricResponse> InferAsync(FabricModel model, FabricRequest request, CancellationToken token)
    {
        var instruction = AetherPromptRegistry.InstructionFor(request.Task, request.Prompt);
        var schema = AetherPromptRegistry.OllamaFormatFor(request.Task, request.Prompt);
        if (model.Id == Nemotron30BCandidateModelId && request.Task == AetherV2SemanticContract.Task)
            return CompleteNemotron30BAsync(model, request, instruction, schema, token);
        if (model.Id is NemotronNano9BV2CandidateModelId or NemotronNano12BV2CandidateModelId &&
            request.Task == AetherV2SemanticContract.Task)
            return CompleteNemotronNano9BV2Async(model, request, instruction, schema, token);
        return request.Task is AetherV2LanguageRenderingContract.Task or AetherV2SemanticContract.Task
            ? CompleteInstructionAsync(model, request, instruction, schema, token)
            : CompleteAsync(model, request, instruction, schema, token);
    }

    internal Task<FabricResponse> CompleteAsync(FabricModel model, FabricRequest request, string system,
        object? schema, CancellationToken token) =>
        CompleteCoreAsync(model, request, system, schema, token, qwenContract: true);

    internal Task<FabricResponse> CompleteMinistralAsync(FabricModel model, FabricRequest request,
        string system, object? schema, CancellationToken token) =>
        CompleteInstructionAsync(model, request, system, schema, token);

    internal Task<FabricResponse> CompleteInstructionAsync(FabricModel model, FabricRequest request,
        string system, object? schema, CancellationToken token) =>
        CompleteCoreAsync(model, request, system, schema, token, qwenContract: false);

    internal Task<FabricResponse> CompleteNemotron30BAsync(FabricModel model, FabricRequest request,
        string system, object? schema, CancellationToken token) =>
        CompleteCoreAsync(model, request, system, schema, token, qwenContract: false,
            nemotronNoThinking: true);

    internal Task<FabricResponse> CompleteNemotronNano9BV2Async(FabricModel model, FabricRequest request,
        string system, object? schema, CancellationToken token) =>
        CompleteCoreAsync(model, request, system, schema, token, qwenContract: false,
            nemotronNanoNoThinking: true);

    internal static object CreateMinistralBody(string model, string system, string prompt, int maximumTokens,
        object? schema) => CreateInstructionBody(model, system, prompt, maximumTokens, schema);

    internal static object CreateInstructionBody(string model, string system, string prompt, int maximumTokens,
        object? schema) => new
    {
        model,
        messages = new[] { new { role = "system", content = system }, new { role = "user", content = prompt } },
        stream = true,
        stream_options = new { include_usage = true },
        temperature = 0,
        top_k = 20,
        top_p = 0.95,
        min_p = 0,
        presence_penalty = 1.5,
        repeat_penalty = 1,
        repeat_last_n = 64,
        samplers = new[] { "penalties", "dry", "top_n_sigma", "top_k", "typ_p", "top_p", "min_p", "xtc", "temperature" },
        max_tokens = maximumTokens,
        response_format = schema is null ? null : new { type = "json_schema", schema }
    };

    internal static object CreateNemotron30BBody(string model, string system, string prompt, int maximumTokens,
        object? schema) => new
    {
        model,
        messages = new[] { new { role = "system", content = system }, new { role = "user", content = prompt } },
        stream = true,
        stream_options = new { include_usage = true },
        chat_template_kwargs = new { enable_thinking = false },
        reasoning_format = "deepseek",
        temperature = 0,
        top_k = 20,
        top_p = 0.95,
        min_p = 0,
        presence_penalty = 1.5,
        repeat_penalty = 1,
        repeat_last_n = 64,
        samplers = new[] { "penalties", "dry", "top_n_sigma", "top_k", "typ_p", "top_p", "min_p", "xtc", "temperature" },
        max_tokens = maximumTokens,
        response_format = schema is null ? null : new { type = "json_schema", schema }
    };

    internal static object CreateNemotronNano9BV2Body(string model, string system, string prompt, int maximumTokens,
        object? schema) => new
    {
        model,
        messages = new[]
        {
            new { role = "system", content = system + "\n/no_think" },
            new { role = "user", content = prompt }
        },
        stream = true,
        stream_options = new { include_usage = true },
        reasoning_format = "deepseek",
        temperature = 0,
        top_k = 20,
        top_p = 0.95,
        min_p = 0,
        presence_penalty = 1.5,
        repeat_penalty = 1,
        repeat_last_n = 64,
        samplers = new[] { "penalties", "dry", "top_n_sigma", "top_k", "typ_p", "top_p", "min_p", "xtc", "temperature" },
        max_tokens = maximumTokens,
        response_format = schema is null ? null : new { type = "json_schema", schema }
    };

    private async Task<FabricResponse> CompleteCoreAsync(FabricModel model, FabricRequest request, string system,
        object? schema, CancellationToken token, bool qwenContract, bool nemotronNoThinking = false,
        bool nemotronNanoNoThinking = false)
    {
        if (endpoint.Scheme != Uri.UriSchemeHttp || !endpoint.IsLoopback || endpoint.Port != LlamaAcceptanceRuntime.Port)
            throw new InvalidOperationException("The llama.cpp acceptance endpoint must be the fixed localhost port.");
        if (request.ModelId != model.Id || request.ContextTokens != 8192 ||
            (qwenContract || nemotronNoThinking || nemotronNanoNoThinking) && request.Think != false)
            throw new InvalidOperationException("The llama.cpp acceptance request violates its model, context or runtime contract.");
        var observation = LastObservation = new LlamaStreamObservation();
        using var providerDeadline = new CancellationTokenSource(firstTokenBudget ?? FabricRuntimeTimeouts.FirstToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, providerDeadline.Token);
        var phase = "FirstToken";
        var watch = Stopwatch.StartNew();
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "/v1/chat/completions"))
        {
            Content = JsonContent.Create(nemotronNanoNoThinking
                ? CreateNemotronNano9BV2Body(model.Id, system, request.Prompt, request.MaximumOutputTokens, schema)
                : nemotronNoThinking
                    ? CreateNemotron30BBody(model.Id, system, request.Prompt, request.MaximumOutputTokens, schema)
                : qwenContract
                    ? CreateBody(model.Id, system, request.Prompt, request.MaximumOutputTokens, schema)
                    : CreateInstructionBody(model.Id, system, request.Prompt, request.MaximumOutputTokens, schema),
                options: InstructionJsonOptions)
        };
        var visible = new StringBuilder();
        using var reasoningHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var visibleChunks = 0;
        var reasoningChunks = 0;
        var responseObserved = false;
        var firstSeconds = (double?)null;
        var firstVisibleWatch = (double?)null;
        var finalSeen = false;
        var doneSeen = false;
        var modelSeen = false;
        string? finishReason = null;
        int? inputTokens = null, outputTokens = null;
        double? promptSeconds = null, generationSeconds = null;
        try
        {
            observation.RequestSentAt = DateTimeOffset.UtcNow;
            request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.RequestSent, observation.RequestSentAt.Value);
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);
            observation.ResponseHeadersAt = DateTimeOffset.UtcNow;
            observation.HttpStatus = (int)response.StatusCode;
            request.ObserveProviderResponse?.Invoke(new((int)response.StatusCode, observation.ResponseHeadersAt.Value));
            if (!response.IsSuccessStatusCode)
                throw new LlamaHttpResponseException(response.StatusCode,
                    await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false),
                    response.ToString());
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
                throw new InvalidDataException("llama.cpp did not return an event stream.");
            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.ResponseBodyOpened, DateTimeOffset.UtcNow);
            using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
            while (await reader.ReadLineAsync(linked.Token).ConfigureAwait(false) is { } line)
            {
                if (line.Length > 65536) throw new InvalidDataException("The stream event exceeds its limit.");
                if (line.Length == 0 || line.StartsWith(':')) continue;
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    throw new InvalidDataException("Unexpected SSE field.");
                var data = line[5..].TrimStart();
                if (data == "[DONE]") { doneSeen = true; break; }
                observation.FirstStreamChunkAt ??= DateTimeOffset.UtcNow;
                observation.Chunks++;
                using var document = JsonDocument.Parse(data);
                var root = document.RootElement;
                if (root.TryGetProperty("model", out var returnedModel) && returnedModel.ValueKind == JsonValueKind.String)
                {
                    if (returnedModel.GetString() != model.Id)
                        throw new InvalidDataException("llama.cpp returned a different model identity.");
                    modelSeen = true;
                }
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    if (usage.TryGetProperty("prompt_tokens", out var input)) inputTokens = input.GetInt32();
                    if (usage.TryGetProperty("completion_tokens", out var output)) outputTokens = output.GetInt32();
                }
                if (root.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object)
                {
                    if (timings.TryGetProperty("prompt_ms", out var promptMs)) promptSeconds = promptMs.GetDouble() / 1000;
                    if (timings.TryGetProperty("predicted_ms", out var predictedMs)) generationSeconds = predictedMs.GetDouble() / 1000;
                }
                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Stream event has no choices array.");
                if (choices.GetArrayLength() > 1) throw new InvalidDataException("Unexpected multiple choices.");
                if (choices.GetArrayLength() == 0) continue;
                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                {
                    finishReason = reason.GetString();
                    finalSeen = true;
                }
                if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Stream event has no delta object.");
                var hasContent = delta.TryGetProperty("content", out var contentValue);
                if (hasContent) responseObserved = true;
                var content = hasContent && contentValue.ValueKind == JsonValueKind.String ? contentValue.GetString() : null;
                var hasReasoning = delta.TryGetProperty("reasoning_content", out var reasoningValue);
                if (!hasReasoning && !qwenContract)
                    hasReasoning = delta.TryGetProperty("reasoning", out reasoningValue);
                if (hasReasoning) observation.ReasoningFieldObserved = true;
                var reasoning = hasReasoning && reasoningValue.ValueKind == JsonValueKind.String ? reasoningValue.GetString() : null;
                if (!string.IsNullOrEmpty(reasoning))
                {
                    var bytes = Utf8.GetBytes(reasoning);
                    reasoningHash.AppendData(bytes);
                    observation.ReasoningCharacters += reasoning.Length;
                    observation.ReasoningBytes += bytes.Length;
                    observation.FirstReasoningAt ??= DateTimeOffset.UtcNow;
                    reasoningChunks++;
                }
                if (!string.IsNullOrEmpty(content))
                {
                    if (visible.Length + content.Length > 16384) throw new InvalidDataException("Visible response exceeds its limit.");
                    observation.FirstVisibleResponseAt ??= DateTimeOffset.UtcNow;
                    observation.VisibleResponseCharacters += content.Length;
                    observation.VisibleResponseBytes += Utf8.GetByteCount(content);
                    visibleChunks++;
                    if (firstSeconds is null)
                    {
                        firstSeconds = watch.Elapsed.TotalSeconds;
                        firstVisibleWatch = firstSeconds;
                        phase = "Generation";
                        providerDeadline.CancelAfter(generationBudget ?? FabricRuntimeTimeouts.Generation);
                        request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.FirstTokenReceived,
                            observation.FirstVisibleResponseAt.Value);
                    }
                    visible.Append(content);
                }
                request.ObserveStreamChunk?.Invoke(new(observation.Chunks, model.Id, content?.Length ?? 0,
                    finalSeen, finalSeen, finishReason, hasContent, content is null ? 0 : Utf8.GetByteCount(content),
                    hasReasoning, reasoning?.Length ?? 0, reasoning is null ? 0 : Utf8.GetByteCount(reasoning)));
            }
            if (!doneSeen || !finalSeen || !modelSeen || string.IsNullOrWhiteSpace(finishReason))
                throw new InvalidDataException("llama.cpp returned an incomplete stream.");
            observation.StreamCompletedAt = DateTimeOffset.UtcNow;
            request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.LastTokenReceived, observation.StreamCompletedAt.Value);
            request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.Completed, observation.StreamCompletedAt.Value);
            var text = visible.ToString();
            observation.VisibleResponseSha256 = text.Length == 0 ? null : Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(text))).ToLowerInvariant();
            observation.ReasoningSha256 = observation.ReasoningCharacters == 0 ? null : Convert.ToHexString(reasoningHash.GetHashAndReset()).ToLowerInvariant();
            observation.FinishReason = finishReason;
            observation.PromptTokens = inputTokens;
            observation.CompletionTokens = outputTokens;
            return new(model.Id, text, inputTokens, outputTokens,
                generationSeconds ?? (firstVisibleWatch is { } first ? watch.Elapsed.TotalSeconds - first : null),
                null, firstSeconds)
            {
                DoneReason = finishReason,
                PromptEvaluationSeconds = promptSeconds,
                TotalDurationSeconds = watch.Elapsed.TotalSeconds,
                StreamMetadata = new(responseObserved, visibleChunks, observation.VisibleResponseCharacters,
                    observation.VisibleResponseBytes, observation.VisibleResponseSha256, observation.FirstVisibleResponseAt,
                    observation.ReasoningFieldObserved, reasoningChunks, observation.ReasoningCharacters,
                    observation.ReasoningBytes, observation.ReasoningSha256, observation.FirstReasoningAt)
            };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && providerDeadline.IsCancellationRequested)
        {
            observation.TimeoutPhase = phase;
            throw new FabricRuntimeTimeoutException(phase);
        }
        finally
        {
            if (observation.ReasoningCharacters > 0 && observation.ReasoningSha256 is null)
                observation.ReasoningSha256 = Convert.ToHexString(reasoningHash.GetHashAndReset()).ToLowerInvariant();
            if (visible.Length > 0 && observation.VisibleResponseSha256 is null)
                observation.VisibleResponseSha256 = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(visible.ToString()))).ToLowerInvariant();
        }
    }
}

internal sealed class LlamaHttpResponseException(System.Net.HttpStatusCode status, string body, string headers)
    : HttpRequestException($"llama.cpp returned HTTP {(int)status}.", null, status)
{
    public string ResponseBody { get; } = body;
    public string ResponseHeaders { get; } = headers;
}

internal sealed class LlamaStreamObservation
{
    public DateTimeOffset? RequestSentAt { get; set; }
    public DateTimeOffset? ResponseHeadersAt { get; set; }
    public DateTimeOffset? FirstStreamChunkAt { get; set; }
    public DateTimeOffset? FirstReasoningAt { get; set; }
    public DateTimeOffset? FirstVisibleResponseAt { get; set; }
    public DateTimeOffset? StreamCompletedAt { get; set; }
    public int? HttpStatus { get; set; }
    public int Chunks { get; set; }
    public bool ReasoningFieldObserved { get; set; }
    public int ReasoningCharacters { get; set; }
    public int ReasoningBytes { get; set; }
    public string? ReasoningSha256 { get; set; }
    public int VisibleResponseCharacters { get; set; }
    public int VisibleResponseBytes { get; set; }
    public string? VisibleResponseSha256 { get; set; }
    public string? FinishReason { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public string? TimeoutPhase { get; set; }
}
