using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using AetherOperations.Platform;

namespace AetherOperations.Intelligence;

public sealed record AetherV2AcceptedSemanticSlots(
    Guid InvestigationId, DateTimeOffset CheckedAt, string ModelId, string PromptHash,
    AetherV2SemanticResponse Response);

public sealed record AetherV2ProductSemanticCheckResult(
    bool SemanticPass, AetherV2RenderedAnswer ProductAnswer,
    AetherV2SemanticResult? Evaluation, string? ProviderFailure);

public sealed class AetherV2ProductSemanticCheck(
    IAetherInferenceProvider provider, FabricModel model, AetherEvidenceStore store)
{
    public const string QualifiedModelId = "nemotron-3-nano-30b-a3b-q4km";
    public const string QualifiedModelDigest = "0f111a0d49777a2a0178758b1aee14e5365c495987499401ef3ebe87754322a8";

    // The caller must establish runtime integrity, readiness and listener ownership before invoking this check.
    public async Task<AetherV2ProductSemanticCheckResult> CheckAsync(
        Guid investigationId, AetherV2PreparedAnswer prepared,
        Action? validating, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(prepared);
        if (investigationId == Guid.Empty)
            throw new ArgumentException("Untersuchungsidentität fehlt.", nameof(investigationId));
        if (model.Id != QualifiedModelId ||
            !string.Equals(model.Digest, QualifiedModelDigest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Das Modell ist nicht der qualifizierte Nemotron-Semantic-Renderer.");

        var prompt = AetherV2SemanticContract.CreatePrompt(prepared);
        var promptHash = AetherV2SemanticContract.HashFor(prompt);
        var request = new FabricRequest(1, Guid.NewGuid(), AetherV2SemanticContract.Task, "en",
            prompt, promptHash, model.Id, 8192, AetherV2SemanticContract.MaximumOutputTokens, 120,
            DataClassification.Normal) { Think = false };
        FabricResponse response;
        try
        {
            response = await provider.InferAsync(model, request, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or JsonException)
        {
            token.ThrowIfCancellationRequested();
            Trace.TraceError("AETHER Semantic Renderer: {0}", ex);
            return ProviderFailed(prepared, "Der lokale Semantic Renderer konnte nicht antworten: " + ex.GetType().Name);
        }
        token.ThrowIfCancellationRequested();
        if (response.ModelId != model.Id || response.DoneReason != "stop")
        {
            const string failure = "Die Semantic-Renderer-Antwort ist unvollständig oder stammt von einem anderen Modell.";
            Trace.TraceError("AETHER Semantic Renderer: {0}", failure);
            return ProviderFailed(prepared, failure);
        }
        validating?.Invoke();
        var evaluation = AetherV2SemanticContract.Evaluate(prepared, response.Json);
        if (evaluation.SemanticPass)
        {
            var slots = FabricJson.ParseModel<AetherV2SemanticResponse>(response.Json, "V2-Semantikvertrag");
            token.ThrowIfCancellationRequested();
            store.Save("semantic", investigationId,
                new AetherV2AcceptedSemanticSlots(investigationId, DateTimeOffset.UtcNow, model.Id, promptHash, slots));
        }
        return new(evaluation.SemanticPass, evaluation.ProductAnswer, evaluation, null);
    }

    private static AetherV2ProductSemanticCheckResult ProviderFailed(AetherV2PreparedAnswer prepared, string failure) =>
        new(false, new AetherV2DeterministicRenderer().Render(prepared), null, failure);
}
