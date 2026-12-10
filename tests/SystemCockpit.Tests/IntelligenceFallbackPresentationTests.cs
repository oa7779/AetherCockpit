using System.Collections.Immutable;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;
using SystemCockpit.Controls;

internal static class IntelligenceFallbackPresentationTests
{
    private static int _assertions;

    public static int Run()
    {
        _assertions = 0;
        VerifyNemotronProductPresentation();
        var view = new IntelligenceFabricView();
        var window = new Window
        {
            Width = 980,
            Height = 820,
            Content = view,
            ShowInTaskbar = false
        };
        window.Show();
        window.UpdateLayout();
        try
        {
            view.RegisterModelCatalog(new(AetherModelCatalog.SetupContractSchema,
                AetherModelRegistry.CurrentCatalogVersion, []));
            view.Refresh();
            var noModelStatus = ((TextBlock)view.FindName("AutomaticModelStatus")).Text;
            Check(noModelStatus.Contains("Lokale KI nicht verfügbar", StringComparison.Ordinal) &&
                noModelStatus.Contains("kein Sprachmodell", StringComparison.Ordinal) &&
                noModelStatus.Contains("Manuelle Systemfunktionen bleiben verfügbar", StringComparison.Ordinal) &&
                noModelStatus.Contains("KI-Provider", StringComparison.Ordinal),
                "A model-free package must explain the reduced mode and continued manual operation in German.");
            var target = TargetInventory.Create("Fallback fixture", Environment.MachineName,
                TargetKind.LocalComputer, TransportKind.Local);
            var principal = new PlatformPrincipal("fallback-presentation-fixture",
                PlatformRole.Support, [target.Id]);
            var now = DateTimeOffset.UtcNow;
            var truncatedObservation = new FabricWindowsEventObservation("truncated",
                now.AddHours(-24), now, 128, 129, true, 128, 2,
                [new("System", "Netwaw20", 5010, 2, "WindowsError",
                    now.AddHours(-4), now.AddMinutes(-20), 128)],
                false, false, "beobachten");
            var eventEvidence = Evidence(target.Id, principal.Id, "windowsEventObservation",
                JsonSerializer.Serialize(truncatedObservation, FabricJson.Options), now);
            var eventEvidenceSet = ImmutableArray.Create(eventEvidence);
            var anomalyAnswer = AetherAnswerValidator.Deterministic(
                "Ist aktuell etwas auffällig?", eventEvidenceSet);
            var proposal = new FabricProposal(1, "inventory-review", "inventory.basic", [target.Id],
                ImmutableDictionary<string, JsonElement>.Empty);
            var plan = new AetherPlanner(principal).Create(proposal, [], []);

            FabricInvestigation Investigation(FabricAssistantAnswer answer,
                FabricAssistantResult assistant, ImmutableArray<FabricEvidence> evidence) =>
                new(Guid.NewGuid(), principal.Id, assistant.ModelId, assistant.PromptHash,
                    [new(target.Id, false, DataAvailability.Available,
                        ImmutableDictionary<string, PlatformFact>.Empty)],
                    evidence, plan, "Synthetic fallback presentation fixture", [], now)
                { Assistant = assistant with { Answer = answer } };

            FabricAssistantResult Assistant(FabricAssistantAnswer answer, bool modelAttempted,
                bool inferenceSucceeded, bool realModel, string? fallbackReason,
                string validator = "Deterministic fixture") =>
                new(answer, "phi4-mini:3.8b", "aether.deterministic", "local",
                    new string('a', 64), 100, 2249, 171, 10, 1, null, null, 0, 0,
                    realModel, validator)
                {
                    AnswerValidated = false,
                    ModelAttempted = modelAttempted,
                    ModelInferenceSucceeded = inferenceSucceeded,
                    DeterministicFallback = true,
                    AttemptedModelId = modelAttempted ? "phi4-mini:3.8b" : null,
                    FallbackReason = fallbackReason
                };

            void Present(FabricAssistantAnswer answer, FabricAssistantResult assistant,
                ImmutableArray<FabricEvidence> evidence, bool statusView = true)
            {
                view.PresentInvestigation(Investigation(answer, assistant, evidence), statusView);
                window.UpdateLayout();
            }

            void CheckSharedAnswer(FabricAssistantAnswer answer, bool hasLimitations)
            {
                var summary = ((TextBlock)view.FindName("SummaryText")).Text;
                var findings = (ItemsControl)view.FindName("FindingsItems");
                var recommendations = (ItemsControl)view.FindName("RecommendationsItems");
                Check(!string.IsNullOrWhiteSpace(summary) &&
                    findings.Items.Count == answer.Findings.Length &&
                    recommendations.Items.Count == answer.Recommendations.Length,
                    "Fallback did not populate the shared summary, findings, and recommendation areas.");
                Check(!findings.Items.Cast<object>().Any(item =>
                        item.ToString()?.Contains(summary, StringComparison.Ordinal) == true) &&
                    !recommendations.Items.Cast<object>().Any(item =>
                        string.Equals(item.ToString(), summary, StringComparison.Ordinal)),
                    "The primary summary was duplicated as a finding or recommendation.");
                Check(((Border)view.FindName("FindingsPanel")).Visibility == Visibility.Visible &&
                    (answer.Recommendations.IsEmpty ||
                     ((Border)view.FindName("RecommendationsPanel")).Visibility == Visibility.Visible),
                    "A useful fallback finding or recommendation was hidden.");
                var limitationsPanel = (Border)view.FindName("LimitationsPanel");
                var limitations = (ItemsControl)view.FindName("LimitationsItems");
                Check(hasLimitations
                        ? limitationsPanel.Visibility == Visibility.Visible && limitations.Items.Count > 0
                        : limitationsPanel.Visibility == Visibility.Collapsed && limitations.Items.Count == 0,
                    "Fallback limitations did not match the available data-gap contract.");
                Check(!((Expander)view.FindName("EvidenceExpander")).IsExpanded &&
                    !((Expander)view.FindName("TechnicalDetailsExpander")).IsExpanded,
                    "Evidence or technical details were expanded by default.");
                var visibleText = summary + "\n" +
                    string.Join("\n", findings.Items.Cast<object>()) + "\n" +
                    string.Join("\n", recommendations.Items.Cast<object>()) + "\n" +
                    string.Join("\n", limitations.Items.Cast<object>());
                Check(!System.Text.RegularExpressions.Regex.IsMatch(visibleText,
                        @"(?i)\b(?:ValidatorRejected|EvidenceScope|RepairRetry|SchemaFailure)\b",
                        System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                        TimeSpan.FromMilliseconds(100)),
                    "An internal validation or repair term appeared in the primary answer.");
            }

            var modelRejected = Assistant(anomalyAnswer, true, true, true, "ValidationFailed");
            Present(anomalyAnswer, modelRejected, eventEvidenceSet);
            CheckSharedAnswer(anomalyAnswer, true);
            var summaryText = ((TextBlock)view.FindName("SummaryText")).Text;
            var findingText = ((ItemsControl)view.FindName("FindingsItems")).Items[0].ToString()!;
            var limitationText = ((ItemsControl)view.FindName("LimitationsItems")).Items
                .Cast<object>().Single().ToString()!;
            var fallbackNotice = (TextBlock)view.FindName("ModelFallbackNotice");
            Check(summaryText.Contains("Windows-Systemprotokoll", StringComparison.Ordinal) &&
                findingText.Contains("mindestens 129", StringComparison.Ordinal) &&
                findingText.Contains("Abfragegrenze 128", StringComparison.Ordinal) &&
                findingText.Contains("aktive Auswirkung nicht belegt", StringComparison.Ordinal) &&
                limitationText.Contains("vollständige Anzahl unbekannt", StringComparison.Ordinal),
                "The bounded Anomalies observation was not fully represented in visible answer fields.");
            Check(fallbackNotice.Visibility == Visibility.Visible &&
                fallbackNotice.Text ==
                "AETHER hat die verfügbaren Systemdaten direkt ausgewertet, weil die lokale KI-Antwort den Belegvertrag nicht erfüllt hat.",
                "Rejected-model fallback was not identified in a secondary user-facing notice.");
            var findingBlock = FindTextBlock((ItemsControl)view.FindName("FindingsItems"),
                text => text.Contains("mindestens 129", StringComparison.Ordinal));
            Check(findingBlock is { TextWrapping: TextWrapping.Wrap } &&
                findingBlock.ActualHeight > findingBlock.FontSize,
                "The visible Anomalies finding was clipped instead of wrapping.");

            var acceptedModel = modelRejected with
            {
                AnswerValidated = true,
                DeterministicFallback = false,
                FallbackReason = null
            };
            Present(anomalyAnswer, acceptedModel, eventEvidenceSet);
            CheckSharedAnswer(anomalyAnswer, true);
            Check(((TextBlock)view.FindName("ModelFallbackNotice")).Visibility == Visibility.Collapsed,
                "A directly accepted model answer was incorrectly labeled as fallback.");

            var repairedModelAccepted = acceptedModel with { Validator = "Repaired model fixture" };
            Present(anomalyAnswer, repairedModelAccepted, eventEvidenceSet);
            CheckSharedAnswer(anomalyAnswer, true);
            Check(((TextBlock)view.FindName("SummaryText")).Text == summaryText,
                "A repaired model answer used a different primary answer presentation.");

            var repairedModelRejected = modelRejected with { Validator = "Repair rejected fixture" };
            Present(anomalyAnswer, repairedModelRejected, eventEvidenceSet);
            CheckSharedAnswer(anomalyAnswer, true);
            Check(((TextBlock)view.FindName("ModelFallbackNotice")).Visibility == Visibility.Visible &&
                ((TextBlock)view.FindName("SummaryText")).Text == summaryText,
                "Repair rejection did not use the same complete deterministic fallback presentation.");

            var timeoutFallback = Assistant(anomalyAnswer, true, false, false, "RuntimeTimeout");
            Present(anomalyAnswer, timeoutFallback, eventEvidenceSet);
            CheckSharedAnswer(anomalyAnswer, true);
            Check(((TextBlock)view.FindName("ModelFallbackNotice")).Text.Contains(
                    "keine verwendbare lokale KI-Antwort", StringComparison.Ordinal),
                "Runtime-timeout fallback claimed that a model answer failed evidence validation.");

            var noEvents = truncatedObservation with
            {
                QueryStatus = "complete",
                MatchingEventCountLowerBound = 0,
                QueryTruncated = false,
                MaximumRepetitionLowerBound = null,
                HighestSeverityLevel = null,
                EventGroups = [],
                State = "normal"
            };
            var noEventEvidence = Evidence(target.Id, principal.Id, "windowsEventObservation",
                JsonSerializer.Serialize(noEvents, FabricJson.Options), now);
            var noEventEvidenceSet = ImmutableArray.Create(noEventEvidence);
            var noEventAnswer = AetherAnswerValidator.Deterministic(
                "Ist aktuell etwas auffällig?", noEventEvidenceSet);
            Present(noEventAnswer, Assistant(noEventAnswer, false, false, false, null),
                noEventEvidenceSet);
            CheckSharedAnswer(noEventAnswer, false);
            Check(((TextBlock)view.FindName("SummaryText")).Text.Contains(
                    "keine passenden kritischen oder Fehlerereignisse", StringComparison.Ordinal) &&
                !((TextBlock)view.FindName("SummaryText")).Text.Contains(
                    "erhöhte Ereignisbeobachtung", StringComparison.Ordinal),
                "A complete zero-event observation was presented as an anomaly.");

            var cpuUnavailable = Evidence(target.Id, principal.Id, "cpuPercent", null, now,
                DataAvailability.Unavailable, "Prozent");
            var performanceEvidence = ImmutableArray.Create(cpuUnavailable,
                Evidence(target.Id, principal.Id, "memoryTotalBytes", "17179869184", now, unit: "Bytes"),
                Evidence(target.Id, principal.Id, "memoryAvailableBytes", "8589934592", now, unit: "Bytes"));
            var performanceAnswer = AetherAnswerValidator.Deterministic(
                "Warum ist mein Rechner gerade ausgelastet?", performanceEvidence);
            Present(performanceAnswer, Assistant(performanceAnswer, false, false, false, null),
                performanceEvidence, false);
            CheckSharedAnswer(performanceAnswer, true);
            Check(((TextBlock)view.FindName("SummaryText")).Text.Contains(
                    "CPU-Lastdaten fehlen", StringComparison.Ordinal) &&
                ((ItemsControl)view.FindName("LimitationsItems")).Items.Cast<object>()
                    .Any(item => item.ToString()!.Contains("CPU-Auslastung", StringComparison.Ordinal)) &&
                ((ItemsControl)view.FindName("LimitationsItems")).Items.Cast<object>()
                    .Any(item => item.ToString()!.Contains("Einzelprozessdaten", StringComparison.Ordinal)) &&
                ((ItemsControl)view.FindName("LimitationsItems")).Items.Cast<object>()
                    .Any(item => item.ToString()!.Contains("Datenträger-I/O", StringComparison.Ordinal)) &&
                ((ItemsControl)view.FindName("RecommendationsItems")).Items.Cast<object>()
                    .Any(item => item.ToString()!.Contains("lesende Prüfung", StringComparison.Ordinal)),
                "Performance fallback hid missing live-load data or failed to offer a read-only follow-up.");

            var actionObservation = truncatedObservation with
            {
                QueryStatus = "complete",
                MatchingEventCountLowerBound = 2,
                QueryTruncated = false,
                MaximumRepetitionLowerBound = 2,
                EventGroups = [truncatedObservation.EventGroups[0] with { Count = 2 }],
                State = "beobachten"
            };
            var actionEvidence = Evidence(target.Id, principal.Id, "windowsEventObservation",
                JsonSerializer.Serialize(actionObservation, FabricJson.Options), now);
            var actionEvidenceSet = ImmutableArray.Create(actionEvidence);
            var actionAnswer = AetherAnswerValidator.Deterministic(
                "Muss ich aktuell etwas tun?", actionEvidenceSet);
            Present(actionAnswer, Assistant(actionAnswer, false, false, false, null),
                actionEvidenceSet);
            CheckSharedAnswer(actionAnswer, false);
            Check(((TextBlock)view.FindName("SummaryText")).Text.Contains(
                    "nicht für einen sofortigen Eingriff", StringComparison.Ordinal) &&
                ((ItemsControl)view.FindName("RecommendationsItems")).Items.Cast<object>()
                    .Any(item => item.ToString()!.Contains("lesende AETHER-Prüfung", StringComparison.Ordinal)),
                "Action-needed fallback escalated a watch state or omitted its read-only next step.");

            return _assertions;
        }
        finally
        {
            view.ShutdownAsync().GetAwaiter().GetResult();
            window.Close();
        }
    }

    private static FabricEvidence Evidence(Guid target, string actor, string field, string? value,
        DateTimeOffset at, DataAvailability availability = DataAvailability.Available, string unit = "") =>
        new(Guid.NewGuid(), target, field, value, unit,
            new SourceMetadata("Synthetic fallback presentation fixture", SourceType.Direct, at,
                DataConfidence.ProviderReported, availability), actor, false);

    private static void VerifyNemotronProductPresentation()
    {
        var stopped = new AetherOperations.Intelligence.FabricRunDiagnostics
        {
                NemotronRuntimeStateAtRequest = "Stopped",
                NemotronRuntimeState = "Stopped",
                NemotronRequestAttempts = 0,
                NemotronResponseReceived = false,
                NemotronFallbackUsed = true
        };
        var noModel = SystemCockpit.Services.NemotronProductPresentation.From(stopped);
        Check(noModel is
                {
                    SemanticStatus: "Semantikprüfung: Nemotron nicht aktiv",
                    AnswerSource: "Antwort formuliert: AETHER · deterministisch",
                    StatusNotice: null
                }, "A stopped Nemotron runtime must leave the deterministic answer available.");

        var accepted = new AetherOperations.Intelligence.FabricRunDiagnostics
        {
                NemotronRuntimeStateAtRequest = "Ready",
                NemotronRuntimeState = "Ready",
                NemotronRequestAttempts = 1,
                NemotronResponseReceived = true,
                NemotronSemanticPass = true,
                NemotronFallbackUsed = false,
                FallbackReason = "LegacyProviderFallback"
        };
        var pass = SystemCockpit.Services.NemotronProductPresentation.From(accepted);
        Check(pass is
                {
                    SemanticStatus: "Semantik geprüft: Nemotron 30B-A3B · lokal",
                    AnswerSource: "Antwort formuliert: AETHER · deterministisch",
                    StatusNotice: null,
                    HeaderStatus: not null
                }, "A persisted semantic pass must never produce a local-AI-unavailable warning.");
        Check(pass!.HeaderStatus == "Semantik geprüft: Nemotron 30B-A3B · lokal · Antwort formuliert: AETHER · deterministisch" &&
                !pass.HeaderStatus.Contains("Lokale KI", StringComparison.OrdinalIgnoreCase),
                "The semantic-pass header must use only persisted product-path results.");

        var rejected = new AetherOperations.Intelligence.FabricRunDiagnostics
        {
                NemotronRuntimeStateAtRequest = "Ready",
                NemotronRuntimeState = "Ready",
                NemotronRequestAttempts = 1,
                NemotronResponseReceived = true,
                NemotronSemanticPass = false,
                NemotronSemanticFailure = "SemanticValidationFailed",
                NemotronFallbackUsed = true
        };
        var fail = SystemCockpit.Services.NemotronProductPresentation.From(rejected);
        Check(fail is
                {
                    SemanticStatus: "Nemotron-Beitrag wurde nicht übernommen.",
                    AnswerSource: "Antwort formuliert: AETHER · sichere lokale Analyse",
                    StatusNotice: null
                }, "A semantic boundary rejection must be distinguished from provider unavailability.");

        var providerError = new AetherOperations.Intelligence.FabricRunDiagnostics
        {
                NemotronRuntimeStateAtRequest = "Ready",
                NemotronRuntimeState = "Ready",
                NemotronRequestAttempts = 1,
                NemotronResponseReceived = false,
                NemotronSemanticFailure = "Der lokale Semantic Renderer konnte nicht antworten: HttpRequestException",
                NemotronFallbackUsed = true
        };
        var error = SystemCockpit.Services.NemotronProductPresentation.From(providerError);
        Check(error is
                {
                    SemanticStatus: "Semantikprüfung: nicht verfügbar",
                    StatusNotice: "Technischer Status: Der lokale Semantic Renderer konnte nicht antworten: HttpRequestException",
                    PresenceState: SystemCockpit.Services.AetherPresenceState.NemotronError
                }, "A provider failure must be shown as a concise technical status.");

        var runtimeLoss = new AetherOperations.Intelligence.FabricRunDiagnostics
        {
            NemotronRuntimeStateAtRequest = "Ready",
            NemotronRuntimeState = "ListenerLost",
            NemotronRequestAttempts = 1,
            NemotronResponseReceived = false,
            NemotronSemanticFailure = providerError.NemotronSemanticFailure,
            NemotronFallbackUsed = true
        };
        var lost = SystemCockpit.Services.NemotronProductPresentation.From(runtimeLoss);
        Check(lost?.StatusNotice?.Contains("Runtime: ListenerLost.", StringComparison.Ordinal) == true &&
                lost.StatusNotice.Contains("HttpRequestException", StringComparison.Ordinal),
                "Runtime loss during a request must retain both the runtime state and technical failure.");
    }

    private static TextBlock? FindTextBlock(DependencyObject root, Func<string, bool> matches)
    {
        if (root is TextBlock block && matches(block.Text)) return block;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindTextBlock(VisualTreeHelper.GetChild(root, index), matches) is { } child)
                return child;
        return null;
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
        _assertions++;
    }
}
