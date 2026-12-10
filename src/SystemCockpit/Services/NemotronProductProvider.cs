using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AetherOperations.Intelligence;

namespace SystemCockpit.Services;

internal sealed class NemotronProductProvider(HttpClient client, Uri endpoint, Func<bool> ownsListener)
    : IAetherInferenceProvider
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public FabricProviderInfo Info { get; } =
        new(1, "aether.nemotron.product", FabricProviderKind.OpenAiCompatible, FabricStatus.Ready,
            "Lokaler Nemotron Semantic Renderer", endpoint);
    internal int RequestsSent { get; private set; }
    internal bool ResponseReceived { get; private set; }

    public async Task<FabricResponse> InferAsync(FabricModel model, FabricRequest request, CancellationToken token)
    {
        if (endpoint.Scheme != Uri.UriSchemeHttp || !endpoint.IsLoopback ||
            model.Id != AetherV2ProductSemanticCheck.QualifiedModelId || request.ModelId != model.Id ||
            request.Task != AetherV2SemanticContract.Task || request.ContextTokens != 8192 ||
            request.MaximumOutputTokens != AetherV2SemanticContract.MaximumOutputTokens || request.Think != false)
            throw new InvalidOperationException("Der Nemotron-Produktrequest verletzt den qualifizierten Vertrag.");
        if (!ownsListener())
            throw new InvalidOperationException("Der Nemotron-Listener gehört nicht zur aktiven AETHER-Runtime.");

        var body = new
        {
            model = model.Id,
            messages = new[]
            {
                new { role = "system", content = AetherV2SemanticContract.Instruction },
                new { role = "user", content = request.Prompt }
            },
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
            max_tokens = request.MaximumOutputTokens,
            response_format = new { type = "json_schema", schema = AetherV2SemanticContract.Schema }
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "/v1/chat/completions"))
        {
            Content = JsonContent.Create(body)
        };
        var watch = Stopwatch.StartNew();
        var phase = "FirstToken";
        try
        {
            request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.RequestSent, DateTimeOffset.UtcNow);
            RequestsSent++;
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            ResponseReceived = true;
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
                throw new InvalidDataException("Nemotron lieferte keinen Ereignisstream.");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
            var content = new StringBuilder();
            bool done = false, final = false, modelSeen = false;
            string? finish = null;
            int? inputTokens = null, outputTokens = null;
            double? firstToken = null;
            while (await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false) is { } line)
            {
                if (line.Length > 65536) throw new InvalidDataException("Nemotron-Streamereignis zu groß.");
                if (line.Length == 0 || line.StartsWith(':')) continue;
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    throw new InvalidDataException("Unbekanntes Nemotron-Streamfeld.");
                var data = line[5..].TrimStart();
                if (data == "[DONE]") { done = true; break; }
                using var document = JsonDocument.Parse(data);
                var root = document.RootElement;
                if (root.TryGetProperty("model", out var returnedModel) && returnedModel.ValueKind == JsonValueKind.String)
                {
                    if (returnedModel.GetString() != model.Id)
                        throw new InvalidDataException("Der Server meldet ein anderes Modell.");
                    modelSeen = true;
                }
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    if (usage.TryGetProperty("prompt_tokens", out var input)) inputTokens = input.GetInt32();
                    if (usage.TryGetProperty("completion_tokens", out var output)) outputTokens = output.GetInt32();
                }
                if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
                    choices.GetArrayLength() > 1)
                    throw new InvalidDataException("Ungültige Nemotron-Streamauswahl.");
                if (choices.GetArrayLength() == 0) continue;
                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                { finish = reason.GetString(); final = true; }
                if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Nemotron-Streamdelta fehlt.");
                if (!delta.TryGetProperty("content", out var text) || text.ValueKind != JsonValueKind.String) continue;
                var chunk = text.GetString() ?? "";
                if (content.Length + chunk.Length > 16384) throw new InvalidDataException("Nemotron-Ausgabe zu groß.");
                if (chunk.Length > 0 && firstToken is null)
                {
                    firstToken = watch.Elapsed.TotalSeconds;
                    phase = "Generation";
                    deadline.CancelAfter(TimeSpan.FromMinutes(5));
                    request.ObserveInferenceMilestone?.Invoke(FabricInferenceMilestone.FirstTokenReceived, DateTimeOffset.UtcNow);
                }
                content.Append(chunk);
            }
            if (!done || !final || !modelSeen || !ownsListener())
                throw new InvalidDataException("Der Nemotron-Stream oder die Listenerownership ist unvollständig.");
            return new(model.Id, content.ToString(), inputTokens, outputTokens,
                firstToken is { } first ? watch.Elapsed.TotalSeconds - first : null, null, firstToken)
                { DoneReason = finish };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new FabricRuntimeTimeoutException(phase);
        }
    }
}
