using AetherOperations.Intelligence;

namespace SystemCockpit.Services;

internal sealed record NemotronProductPresentation(
    string SemanticStatus,
    string AnswerSource,
    string? StatusNotice,
    string ModelStatus,
    AetherPresenceState PresenceState)
{
    internal string HeaderStatus => StatusNotice is null
        ? $"{SemanticStatus} · {AnswerSource}"
        : $"{SemanticStatus} · {StatusNotice}";

    internal static NemotronProductPresentation? From(FabricRunDiagnostics? run)
    {
        if (run is null || run.NemotronRuntimeStateAtRequest is null)
            return null;

        var attempted = run.NemotronRequestAttempts is > 0;
        var semanticPass = run.NemotronRuntimeStateAtRequest == "Ready" &&
            attempted && run.NemotronResponseReceived == true &&
            run.NemotronSemanticPass == true && run.NemotronFallbackUsed == false;
        if (semanticPass)
            return new("Semantik geprüft: Nemotron 30B-A3B · lokal",
                "Antwort formuliert: AETHER · deterministisch", null,
                "Semantic Renderer · Nemotron 30B-A3B",
                run.NemotronRuntimeState == "Ready"
                    ? AetherPresenceState.SemanticAccepted : AetherPresenceState.NemotronError);

        if (!attempted && run.NemotronRuntimeStateAtRequest == "Stopped")
            return new("Semantikprüfung: Nemotron nicht aktiv",
                "Antwort formuliert: AETHER · deterministisch", null,
                "AETHER · deterministische Analyse", AetherPresenceState.Deterministic);

        var semanticRejected = run.NemotronRuntimeStateAtRequest == "Ready" &&
            attempted && run.NemotronResponseReceived == true &&
            run.NemotronSemanticPass == false &&
            run.NemotronSemanticFailure == "SemanticValidationFailed" &&
            run.NemotronFallbackUsed == true;
        if (semanticRejected)
            return new("Nemotron-Beitrag wurde nicht übernommen.",
                "Antwort formuliert: AETHER · sichere lokale Analyse",
                null,
                "Semantic Renderer · Nemotron 30B-A3B · Beitrag verworfen", AetherPresenceState.Fallback);

        var detail = run.NemotronSemanticFailure switch
        {
            "SemanticValidationFailed" => "Die semantische Prüfung konnte nicht abgeschlossen werden.",
            "PreparationFailed" => "Der Antwortplan konnte nicht erstellt werden.",
            null => "Kein gültiges semantisches Ergebnis empfangen.",
            var failure => failure
        };
        var runtime = run.NemotronRuntimeState is { } state &&
            state is not ("Ready" or "Stopped")
                ? $"Runtime: {state}. " : "";
        return new("Semantikprüfung: nicht verfügbar",
            "Antwort formuliert: AETHER · sichere lokale Analyse",
            runtime + "Technischer Status: " + detail,
            "Semantic Renderer · Nemotron 30B-A3B · nicht verfügbar", AetherPresenceState.NemotronError);
    }
}
