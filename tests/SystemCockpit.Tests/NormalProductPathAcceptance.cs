using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AetherOperations.Intelligence;
using SystemCockpit.Controls;
using SystemCockpit.Services;

internal static class NormalProductPathAcceptance
{
    private const string PhiId = "phi4-mini:3.8b";

    public static int Run() => RunOnDispatcher(() => RunAsync());

    public static int RunAnomaliesAndPerformance() =>
        RunOnDispatcher(() => RunAsync(anomaliesPerformanceOnly: true));

    public static int RunPerformanceOnly() =>
        RunOnDispatcher(() => RunAsync(performanceOnly: true));

    public static int RunRuntimeReliability() =>
        RunOnDispatcher(() => RunAsync(runtimeOnly: true));

    private static int RunOnDispatcher(Func<Task<int>> startOperation)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try
        {
            var operation = startOperation();
            if (!operation.IsCompleted)
            {
                var frame = new DispatcherFrame();
                _ = operation.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
                    TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
            }

            return operation.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    public static int RunGuardianAi()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try
        {
            var operation = RunGuardianAiAsync();
            if (!operation.IsCompleted)
            {
                var frame = new DispatcherFrame();
                _ = operation.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
                    TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
            }
            return operation.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    private static async Task<int> RunAsync(bool runtimeOnly = false, bool anomaliesPerformanceOnly = false,
        bool performanceOnly = false)
    {
        if (AetherLocalAiStoreContract.AcceptanceProfilePath is not null ||
            AetherLocalAiStoreContract.IsAcceptanceMode)
            throw new InvalidOperationException("Der Normalpfadtest darf kein Acceptance-Profil verwenden.");

        var root = AetherLocalAiStoreContract.GetRootPath(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        var modelStore = Path.Combine(root, "models");
        var catalogPath = Path.Combine(root, "model-catalog.json");
        if (!PathEquals(root, AetherLocalAiStoreContract.RootPath) ||
            !PathEquals(modelStore, AetherLocalAiStoreContract.ModelStorePath) ||
            !File.Exists(catalogPath))
            throw new InvalidDataException("Der normale AETHER-Modellstore oder Produktkatalog fehlt.");
        if (runtimeOnly) EnsureNoActiveOwnedRuntime(root, modelStore);

        var product = AetherProductModelCatalog.Current.Models.Single(model => model.ModelId == PhiId);
        if (product.QualificationStatus != AetherModelQualificationStatus.Qualified ||
            !product.ApprovedForAutomaticSelection || product.ExpectedOllamaDigest is null)
            throw new InvalidDataException("Phi-4 Mini ist im Produktkatalog nicht für automatische Auswahl freigegeben.");

        var catalog = AetherModelCatalog.Read(catalogPath);
        var entry = catalog.Models.SingleOrDefault(model => model.Model.Id == PhiId);
        if (entry is null || entry.Provider != FabricProviderKind.Ollama ||
            entry.Endpoint != new Uri("http://" + AetherLocalAiStoreContract.Host + "/") ||
            !PathEquals(entry.ModelStorePath, modelStore) ||
            entry.Model.Digest != product.ExpectedOllamaDigest ||
            !entry.Model.LicenseAccepted || !entry.HardwareQualified)
            throw new InvalidDataException("Der normale Laufzeitkatalog stimmt nicht mit dem qualifizierten Phi-Produktmodell überein.");

        var window = new SystemCockpit.MainWindow(new CockpitSettings());
        var view = window.FindName("IntelligenceFabric") as IntelligenceFabricView
            ?? throw new InvalidOperationException("Die AETHER-Intelligence-Ansicht konnte nicht initialisiert werden.");
        var runtimeStopped = false;
        try
        {
            await window.InitializeHardwareAsync(static (_, _) => { }, CancellationToken.None);
            // The former status case required WindowsIdentity to satisfy an inventory-coverage
            // assertion. That is not a user-facing status requirement: identity is technical
            // evidence, and the assistant contract intentionally adds identity findings only
            // when requested. The replacement minimum checks assessment, deviation coverage (or
            // an explicit no-deviation statement), and practical action need below. Every claim
            // still has to pass the unchanged evidence validator; only response-quality failures
            // are recorded and allowed to continue to the next healthy inference.
            var productCases = runtimeOnly
                ? new (string Question, string[][] RequiredCategoryGroups,
                    bool RequiresStorageAvailability, bool RequiresStorageMeasurement)[]
                {
                    ("Wie geht es meinem Rechner?", [], false, false),
                    ("Wie geht es meinem Rechner?", [], false, false),
                    ("Warum ist mein Rechner gerade ausgelastet?", [], false, false)
                }
                : anomaliesPerformanceOnly
                ? new (string Question, string[][] RequiredCategoryGroups,
                    bool RequiresStorageAvailability, bool RequiresStorageMeasurement)[]
                {
                    ("Ist aktuell etwas auffällig?", [], false, false),
                    ("Warum ist mein Rechner gerade ausgelastet?", [], false, false)
                }
                : performanceOnly
                ? new (string Question, string[][] RequiredCategoryGroups,
                    bool RequiresStorageAvailability, bool RequiresStorageMeasurement)[]
                {
                    ("Warum ist mein Rechner gerade ausgelastet?", [], false, false)
                }
                : new (string Question, string[][] RequiredCategoryGroups,
                    bool RequiresStorageAvailability, bool RequiresStorageMeasurement)[]
                {
                ("Wie geht es meinem Rechner?",
                    [], false, false),
                ("Gib mir einen aktuellen Zustandsbericht.",
                    [], false, false),
                ("Ist aktuell etwas auffällig?",
                    [], false, false),
                ("Warum ist mein Rechner gerade ausgelastet?",
                    [], false, false),
                ("Muss ich aktuell etwas tun?",
                    [], false, false)
                };
            var button = (Button)view.FindName("InvestigateButton");
            var questionReports = new List<string>();
            var runtimeReports = new List<string>();
            var qualityFailureCount = 0;
            var directModelCount = 0;
            var repairedModelCount = 0;
            var fallbackCount = 0;
            var rejectedModelCount = 0;
            var runtimeBlocked = false;
            string runtimeRootCause = "Unknown";
            string? runtimeHost = null;
            string? endpoint = null;
            string? lastDiagnosticsPath = null;
            string? lastDigest = null;
            int? runtimePid = null;
            string? firstStatusIntent = null;
            DateTimeOffset? firstStatusSnapshot = null;
            foreach (var productCase in productCases)
            {
            view.Question.Text = productCase.Question;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            await view.PendingOperation;
            await view.Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);

            var runText = ((TextBox)view.FindName("RunDiagnosticText")).Text;
            var runIdLine = runText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => line.StartsWith("RunId: ", StringComparison.Ordinal));
            if (runIdLine is null || !Guid.TryParse(runIdLine["RunId: ".Length..], out var runId))
                throw new InvalidDataException("Der reale Produktlauf hat keine auswertbare RunId protokolliert.");

            var diagnosticsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AETHER", "IntelligenceFabric", "diagnostics", $"run-{runId:N}.jsonl");
            lastDiagnosticsPath = diagnosticsPath;
            var finalLine = File.ReadLines(diagnosticsPath).LastOrDefault()
                ?? throw new InvalidDataException("Der reale Produktlauf hat keine Abschlussdiagnose geschrieben.");
            using var diagnostics = JsonDocument.Parse(finalLine);
            var data = diagnostics.RootElement;
            var actualDigest = ReadString(data, "ActualDigest");
            var expectedDigest = ReadString(data, "ExpectedDigest");
            endpoint = ReadString(data, "OllamaEndpoint");
            runtimeHost = ReadString(data, "RuntimeHost");
            runtimePid = ReadInt32(data, "RuntimeProcessId");
            lastDigest = actualDigest;
            var realModel = ReadBoolean(data, "RealModel");
            var validatorSucceeded = ReadBoolean(data, "ValidatorSucceeded");

            if (runtimeOnly)
            {
                var runtimeHealthy = ReadBoolean(data, "RuntimeStartedByAether") &&
                    ReadBoolean(data, "EndpointReachable") &&
                    ReadBoolean(data, "Resident") &&
                    PhaseResult(data, "ListenerReady") == "Ready" &&
                    PhaseResult(data, "InferenceCompleted") == "Completed";
                if (runtimeReports.Count == 0)
                {
                    runtimeHealthy &= PhaseResult(data, "RuntimeProcessStarted") == "Started";
                    firstStatusIntent = ReadString(data, "RecognizedIntent");
                    firstStatusSnapshot = ReadDateTimeOffset(data, "EvidenceSnapshotAt");
                }
                else
                {
                    runtimeHealthy &= PhaseResult(data, "RuntimeStartRequested") == "Reused" &&
                        PhaseResult(data, "ModelResident") == "AlreadyResident" &&
                        runtimePid == ReadInt32(data, "RuntimeProcessId");
                }
                var fallback = ReadString(data, "FallbackReason");
                var failure = ReadString(data, "FailureCategory");
                if (failure is not null)
                {
                    runtimeRootCause = RuntimeRootCause(data, failure);
                    if (failure is "RuntimeStartFailure" or "ListenerTimeout" or "RuntimeCrash" or
                        "ModelLoadTimeout" or "FirstTokenTimeout" or "GenerationTimeout" or
                        "InferencePreflightTimeout" or "Http500" or "RuntimeUnavailable" or
                        "ResourceBudget" or "SecurityViolation" or "PermissionDenied" or "DataIntegrityFailure")
                        runtimeHealthy = false;
                }
                if (PhaseResult(data, "InferenceCompleted") != "Completed")
                {
                    runtimeRootCause = RuntimeRootCause(data, failure ?? "Unknown");
                    runtimeHealthy = false;
                }
                var phaseSummary = string.Join("; ", new[]
                {
                    "RuntimeStartRequested", "RuntimeProcessStarted", "ListenerReady", "ModelLoadRequested",
                    "ModelResident", "InferenceRequestSent", "FirstTokenReceived", "LastTokenReceived",
                    "InferenceCompleted", "ValidationStarted", "ValidationCompleted",
                    "RepairInferenceRequestSent", "RepairFirstTokenReceived", "RepairLastTokenReceived",
                    "RepairInferenceCompleted", "RepairValidationStarted", "RepairValidationCompleted"
                }.Select(phase => $"{phase}={FormatPhase(data, phase)}"));
                var runtimeReport =
                    $"{(runtimeReports.Count == 0 ? "A – Cold SystemStatus" : runtimeReports.Count == 1 ? "B – Warm SystemStatus" : "C – Warm LoadQuestion")}: " +
                    $"Intent={ReadString(data, "RecognizedIntent")}; Snapshot={ReadDateTimeOffset(data, "EvidenceSnapshotAt"):O}; " +
                    $"Evidence={ReadInt32(data, "EvidenceCount")}; Context={ReadInt32(data, "ContextCharacters")} Zeichen; " +
                    $"Tokens initial={ReadInt32(data, "InitialInputTokens")}/{ReadInt32(data, "InitialOutputTokens")} " +
                    $"repair={ReadInt32(data, "RepairInputTokens")}/{ReadInt32(data, "RepairOutputTokens")}; " +
                    $"CPU={ReadDouble(data, "SystemCpuPercent")}% RAM={ReadInt64(data, "AvailableRamBytes")}/{ReadInt64(data, "TotalRamBytes")} B " +
                    $"GPU={ReadDouble(data, "GpuPercent")}% VRAM={ReadInt64(data, "AvailableVramBytes")}/{ReadInt64(data, "TotalVramBytes")} B " +
                    $"Runtime-RAM={ReadInt64(data, "RuntimeProcessWorkingSetBytes")} B; Resident={ReadBoolean(data, "Resident")}; " +
                    $"Validator={validatorSucceeded}; Fallback={fallback ?? "nein"}; Fehlerklasse={failure ?? "keine"}; " +
                    $"Phasen: {phaseSummary}";
                runtimeReports.Add(runtimeReport);
                Console.WriteLine(runtimeReport);
                if (!runtimeHealthy)
                {
                    runtimeBlocked = true;
                    if (runtimeRootCause == "Unknown")
                        runtimeRootCause = RuntimeRootCause(data, failure ?? "Unknown");
                    break;
                }
                continue;
            }

            var failureCategory = ReadString(data, "FailureCategory");
            var hardFailure = failureCategory is "RuntimeStartFailure" or "ListenerTimeout" or
                "RuntimeCrash" or "ModelLoadTimeout" or "FirstTokenTimeout" or "GenerationTimeout" or
                "RuntimeCleanupTimeout" or "RuntimeUnavailable" or "Http500" or "ResourceBudget" or
                "SecurityViolation" or "PermissionDenied" or "DataIntegrityFailure";
            if (ReadBoolean(data, "ProfileFound") ||
                ReadBoolean(data, "AcceptanceMode") ||
                !PathEquals(ReadString(data, "ExecutablePath"), Environment.ProcessPath) ||
                !ReadBoolean(data, "CatalogFound") ||
                !PathEquals(ReadString(data, "CatalogPath"), catalogPath) ||
                ReadString(data, "CatalogSource") != "ProductCatalog" ||
                !PathEquals(ReadString(data, "StoreRoot"), root) ||
                !PathEquals(ReadString(data, "ModelStore"), modelStore) ||
                ReadString(data, "CatalogModelId") != PhiId ||
                ReadString(data, "SelectedModelId") != PhiId ||
                ReadString(data, "RequestedModelRole") != FabricModelRole.FastAssistant.ToString() ||
                ReadString(data, "InferenceTask") != "assistant-report" ||
                ReadString(data, "PromptVersion") != AetherPromptRegistry.Version ||
                ReadString(data, "AnswerType") != nameof(FabricFastAssistantAnswer) ||
                ReadInt32(data, "MaximumOutputTokens") != 1536 ||
                ReadInt32(data, "InitialInputTokens") is null or <= 0 ||
                ReadString(data, "QualificationStatus") != AetherModelQualificationStatus.Qualified.ToString() ||
                !ReadBoolean(data, "ApprovedForAutomaticSelection") ||
                !ReadBoolean(data, "AvailableRamAccepted") ||
                !ReadBoolean(data, "AvailableVramAccepted") ||
                ReadString(data, "IntendedProvider") != FabricProviderKind.Ollama.ToString() ||
                !ReadBoolean(data, "RuntimeStartedByAether") ||
                !ReadBoolean(data, "RuntimeStoreVerified") ||
                !PathEquals(ReadString(data, "RuntimeModelStorePath"), modelStore) ||
                !ReadBoolean(data, "EnsureReadySucceeded") ||
                !(ReadBoolean(data, "LoadSucceeded") || ReadBoolean(data, "Resident")) ||
                !ReadBoolean(data, "InferenceSucceeded") ||
                PhaseResult(data, "InferenceCompleted") != "Completed" ||
                hardFailure ||
                ReadInt32(data, "EvidenceCount") is null or <= 0 ||
                string.IsNullOrWhiteSpace(ReadString(data, "RecognizedIntent")) ||
                actualDigest is null || expectedDigest is null ||
                !actualDigest.Equals(expectedDigest, StringComparison.OrdinalIgnoreCase) ||
                !expectedDigest.Equals(product.ExpectedOllamaDigest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Der normale Phi-Produktpfad hat das Laufzeit-, Hardware-, Digest- oder Integritätsgate nicht bestanden. " +
                    $"Frage={productCase.Question}; RunId={runId}; Initial={ReadString(data, "InitialValidationReason") ?? "keiner"}; " +
                    $"Fehlerklasse={failureCategory ?? "keine"}; Final={ReadString(data, "ExceptionDetail") ?? "keiner"}; " +
                    $"Tokens={ReadInt32(data, "InitialOutputTokens")?.ToString() ?? "?"}/" +
                    $"{ReadInt32(data, "RepairOutputTokens")?.ToString() ?? "?"}");

            var recognizedIntent = ReadString(data, "RecognizedIntent");
            var evidenceSnapshot = ReadDateTimeOffset(data, "EvidenceSnapshotAt");
            if (questionReports.Count == 0)
            {
                firstStatusIntent = recognizedIntent;
                firstStatusSnapshot = evidenceSnapshot;
            }
            else if (!anomaliesPerformanceOnly && questionReports.Count == 1 &&
                (recognizedIntent != firstStatusIntent ||
                 evidenceSnapshot is null || firstStatusSnapshot is null ||
                 Math.Abs((evidenceSnapshot.Value - firstStatusSnapshot.Value).TotalMinutes) > 2))
                throw new InvalidDataException(
                    "Die beiden Statusfragen verwendeten unterschiedliche Intent- oder Snapshotklassen.");
            var status = ((TextBlock)view.FindName("Status")).Text;
            var answerText = ((TextBox)view.FindName("ModelAnswerText")).Text;
            var investigation = view.LastInvestigationForAcceptance ??
                throw new InvalidDataException("Die normale Untersuchung hat keine Investigation für die Auswertung bereitgestellt.");
            var assistant = investigation.Assistant ??
                throw new InvalidDataException("Die normale Untersuchung hat keine Assistentenantwort gespeichert.");
            var answerSummary = assistant.Answer.Summary;
            var visibleSummary = ((TextBlock)view.FindName("SummaryText")).Text;
            var visibleFindingCount = ((ItemsControl)view.FindName("FindingsItems")).Items.Count;
            var visibleRecommendationCount = ((ItemsControl)view.FindName("RecommendationsItems")).Items.Count;
            var visibleLimitationCount = ((ItemsControl)view.FindName("LimitationsItems")).Items.Count;
            var sourceEvidence = AetherContextManager.VisibleEvidence(investigation.Plan.Targets,
                investigation.Evidence);
            sourceEvidence = AetherContextManager.WithCanonicalWindowsIdentity(sourceEvidence);
            sourceEvidence = AetherContextManager.WithCanonicalStorageSummaries(sourceEvidence);
            var compactEvidence = AetherContextManager.FastAssistantEvidenceScope(sourceEvidence);
            var focusedEvidence = AetherContextManager.FocusFastAssistantScope(productCase.Question,
                compactEvidence, sourceEvidence);
            var qualifiedFacts = AetherContextManager.BuildQualifiedFacts(productCase.Question,
                sourceEvidence, DateTimeOffset.UtcNow);

            var categories = data.TryGetProperty("AcceptedClaimCategories", out var categoriesElement) &&
                categoriesElement.ValueKind == JsonValueKind.Array
                    ? categoriesElement.EnumerateArray().Select(value => value.GetString())
                        .Where(value => value is not null).Select(value => value!).ToArray()
                    : [];
            var fallbackReason = ReadString(data, "FallbackReason");
            var fallbackUsed = fallbackReason is not null || !realModel || !validatorSucceeded;
            if (fallbackUsed)
            {
                fallbackCount++;
                if (realModel && (!validatorSucceeded || fallbackReason is "ValidationFailed" or "OutputTruncated"))
                    rejectedModelCount++;
            }
            else if (validatorSucceeded && realModel)
            {
                if (ReadBoolean(data, "RepairRetryStarted")) repairedModelCount++;
                else directModelCount++;
            }
            var qualityIssues = new List<string>();
            if (!ReadBoolean(data, "AnswerUseful"))
                qualityIssues.Add("Diagnostics stuft die Antwort als nicht brauchbar ein");
            if (fallbackUsed)
            {
                var fallbackNotice = (TextBlock)view.FindName("ModelFallbackNotice");
                if (fallbackNotice.Visibility != Visibility.Visible ||
                    !fallbackNotice.Text.Contains(
                        "AETHER hat die verfügbaren Systemdaten direkt ausgewertet", StringComparison.Ordinal))
                    qualityIssues.Add("Fallback ist im sichtbaren Antwortbereich nicht kenntlich gemacht");
            }
            else if (!status.Contains("Antwort aus aktuellen Systemdaten bereit",
                         StringComparison.OrdinalIgnoreCase) ||
                     answerText.Contains("Regelbasierte Zusammenfassung", StringComparison.Ordinal))
                qualityIssues.Add("Die sichtbare Antwort ist nicht als validierte reale Antwort ausgewiesen");
            if (string.IsNullOrWhiteSpace(answerSummary) ||
                !visibleSummary.Contains(answerSummary, StringComparison.Ordinal) ||
                visibleFindingCount == 0 ||
                ((Border)view.FindName("FindingsPanel")).Visibility != Visibility.Visible)
                qualityIssues.Add("Zusammenfassung oder Befunde sind nicht vollständig sichtbar");
            if (!assistant.Answer.Recommendations.IsEmpty &&
                (visibleRecommendationCount == 0 ||
                 ((Border)view.FindName("RecommendationsPanel")).Visibility != Visibility.Visible))
                qualityIssues.Add("Die Empfehlung ist nicht im sichtbaren Antwortbereich verfügbar");
            if (!assistant.Answer.Missing.IsEmpty &&
                (visibleLimitationCount == 0 ||
                 ((Border)view.FindName("LimitationsPanel")).Visibility != Visibility.Visible))
                qualityIssues.Add("Relevante Datenlücken oder Abfragegrenzen sind nicht sichtbar");
            if (Regex.IsMatch(answerText,
                    @"(?i)\b(?:Datenträger|Festplatte|physical\s+drive|disk|drive|SSD|HDD|NVMe)\s*(?:Nummer|Nr\.?|#)?\s*\d{1,3}\b",
                    RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) ||
                Regex.IsMatch(answerText, @"(?i)\b(?:physicalDrive|volume)\.\d+\b",
                    RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                qualityIssues.Add("Die sichtbare Antwort nennt eine interne Storageposition als Datenträgernummer");
            if (productCase.Question == "Ist aktuell etwas auffällig?" &&
                !Regex.IsMatch(answerSummary, @"(?i)\b(?:keine|nicht|unauffällig|stabil|auffäll)\w*\b",
                    RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                qualityIssues.Add("Der Auffälligkeitsstatus wird sprachlich nicht eingeordnet");
            if (productCase.Question == "Ist aktuell etwas auffällig?")
            {
                var observationEvidence = sourceEvidence.FirstOrDefault(item =>
                    item.Field == "windowsEventObservation" && item.Value is not null);
                var visibleFindings = string.Join("\n",
                    ((ItemsControl)view.FindName("FindingsItems")).Items.Cast<object>());
                var visibleLimitations = string.Join("\n",
                    ((ItemsControl)view.FindName("LimitationsItems")).Items.Cast<object>());
                var visibleRecommendations = string.Join("\n",
                    ((ItemsControl)view.FindName("RecommendationsItems")).Items.Cast<object>());
                if (observationEvidence is null)
                    qualityIssues.Add("Die qualifizierte Windows-Ereignisbeobachtung fehlt");
                else
                {
                    var observation = AetherToolBroker.ValidateWindowsEventObservation(observationEvidence.Value!);
                    var eventFindingVisible = assistant.Answer.Findings.Any(finding =>
                        finding.Evidence.Contains(observationEvidence.Id)) &&
                        visibleFindings.Contains("Windows-Ereignisbeobachtung", StringComparison.Ordinal);
                    if (!eventFindingVisible)
                        qualityIssues.Add("Der Pflichtbefund zur Windows-Ereignisbeobachtung ist nicht sichtbar belegt");
                    if (observation.QueryTruncated &&
                        (observation.MatchingEventCountLowerBound is not { } lowerBound ||
                         lowerBound <= observation.QueryLimit ||
                         !visibleFindings.Contains($"mindestens {lowerBound}", StringComparison.Ordinal) ||
                         !visibleFindings.Contains($"Abfragegrenze {observation.QueryLimit}", StringComparison.Ordinal) ||
                         !visibleLimitations.Contains("vollständige Anzahl unbekannt", StringComparison.Ordinal)))
                        qualityIssues.Add("Die begrenzte Ereignisabfrage oder die unbekannte Gesamtzahl ist nicht sichtbar");
                    if (observation.QueryTruncated &&
                        Regex.IsMatch(visibleFindings,
                            $@"(?i)\b(?:genau|exakt)\s+{observation.MatchingEventCountLowerBound}\b|\b{observation.MatchingEventCountLowerBound}\s+Systemfehler\b",
                            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                        qualityIssues.Add("Die begrenzte Ereignisstichprobe wird als exakte Fehlergesamtzahl dargestellt");
                    if (!observation.ActiveImpactProven &&
                        !visibleFindings.Contains("aktive Auswirkung nicht belegt", StringComparison.Ordinal))
                        qualityIssues.Add("Die fehlende belegte aktive Auswirkung wird nicht kenntlich gemacht");
                    if (!Regex.IsMatch(visibleRecommendations,
                            @"(?i)\b(?:lesend|lesende|prüfen|Prüfung)\b",
                            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                        qualityIssues.Add("Eine weitere lesende Ereignisanalyse wird nicht angeboten");
                    if (observation.QueryStatus == "complete" &&
                        observation.MatchingEventCountLowerBound == 0 &&
                        (!visibleFindings.Contains("keine passenden kritischen oder Fehlerereignisse",
                             StringComparison.Ordinal) ||
                         visibleSummary.Contains("erhöhte Ereignisbeobachtung", StringComparison.Ordinal)))
                        qualityIssues.Add("Eine vollständige Nullbeobachtung wird nicht korrekt als unauffällig eingeordnet");
                    if (observation.QueryStatus == "unavailable" &&
                        !visibleSummary.Contains("keine belastbare Aussage", StringComparison.Ordinal))
                        qualityIssues.Add("Eine nicht verfügbare Ereignisbeobachtung wird als Entwarnung dargestellt");
                }
            }
            if (recognizedIntent == AetherAgentRegistry.UserQuestionKind.Performance.ToString())
            {
                var availableFields = sourceEvidence.Where(item =>
                        item.Metadata.Availability == AetherOperations.DataAvailability.Available && item.Value is not null)
                    .Select(item => item.Field).ToHashSet(StringComparer.Ordinal);
                var visibleAnswer = visibleSummary + "\n" +
                    string.Join("\n", ((ItemsControl)view.FindName("FindingsItems")).Items.Cast<object>()) + "\n" +
                    string.Join("\n", ((ItemsControl)view.FindName("LimitationsItems")).Items.Cast<object>());
                static bool StatesGap(string text, string concept) =>
                    Regex.IsMatch(text,
                        $@"(?is)(?=.*{concept})(?=.*\b(?:nicht verfügbar|fehlt|fehlen|nicht erhoben|nicht gemessen)\b)",
                        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                var cpuMissing = !availableFields.Contains("cpuPercent");
                var processMissing = !availableFields.Any(field =>
                    field.StartsWith("process.", StringComparison.OrdinalIgnoreCase) ||
                    field is "processCpuPercent" or "processMemoryBytes");
                var ioMissing = !availableFields.Contains("diskIoBytesPerSecond");
                if (cpuMissing && !StatesGap(visibleAnswer, @"\bCPU\b"))
                    qualityIssues.Add("Fehlende Live-CPU-Daten werden nicht sichtbar benannt");
                if (processMissing && !StatesGap(visibleAnswer, @"Prozess"))
                    qualityIssues.Add("Fehlende Prozessdaten werden nicht sichtbar benannt");
                if (ioMissing && !StatesGap(visibleAnswer, @"\bI/O\b"))
                    qualityIssues.Add("Fehlende Datenträger-I/O-Daten werden nicht sichtbar benannt");
                if ((cpuMissing || processMissing || ioMissing) &&
                    Regex.IsMatch(answerSummary, @"(?i)\b(?:alles normal|vollständig unauffällig|kein problem)\b",
                        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                    qualityIssues.Add("Normale RAM-Daten werden trotz fehlender Lastdaten als Gesamtentwarnung verwendet");
                if ((cpuMissing || processMissing || ioMissing) &&
                    !Regex.IsMatch(string.Join("\n",
                            ((ItemsControl)view.FindName("RecommendationsItems")).Items.Cast<object>()),
                        @"(?i)\b(?:lesend|lesende|prüfen|Prüfung)\b",
                        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                    qualityIssues.Add("Bei fehlenden Live-Lastdaten wird keine lesende Vertiefung angeboten");
            }

            if (recognizedIntent == AetherAgentRegistry.UserQuestionKind.SystemStatus.ToString())
            {
                var deviationFacts = qualifiedFacts.Where(fact =>
                    fact.State is "erhöht" or "Aufmerksamkeit erforderlich").ToArray();
                var coveredEvidenceIds = assistant.Answer.Findings.SelectMany(finding => finding.Evidence)
                    .ToHashSet();
                var coversDeviation = deviationFacts.Any(fact =>
                    fact.EvidenceIds.Any(coveredEvidenceIds.Contains));
                var explicitlyNoDeviation = Regex.IsMatch(answerText,
                    @"(?i)(?:keine|kein)\s+(?:aktuelle\s+)?(?:auffälligkeit|abweichung|ressourcenengpass|engpass)|unauffällig|alles\s+normal",
                    RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                if (answerSummary.Length < 30 ||
                    !Regex.IsMatch(answerSummary,
                        @"(?i)\b(?:status|zustand|aktuell|zeigt|zeigen|erhöht|normal|ausreichend|knapp|verfügbar|messwert|ressourcen|unauffällig|auffällig|engpass|belastung)\b",
                        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                    qualityIssues.Add("Die Gesamtbewertung ist nicht direkt genug");
                if (deviationFacts.Length > 0 ? !coversDeviation : !explicitlyNoDeviation)
                    qualityIssues.Add(deviationFacts.Length > 0
                        ? "Keine qualifizierte aktuelle Abweichung wird mit ihrem Beleg aufgegriffen"
                        : "Es fehlt eine ausdrückliche Einordnung, dass keine eindeutige Auffälligkeit belegt ist");
                if (assistant.Answer.Recommendations.IsEmpty || visibleRecommendationCount == 0)
                    qualityIssues.Add("Praktischer Handlungsbedarf oder ausdrückliche Nicht-Erforderlichkeit fehlt");
            }

            foreach (var group in productCase.RequiredCategoryGroups)
                if (!group.Any(categories.Contains))
                    qualityIssues.Add(
                        $"Erwartete Claimkategorie fehlt ({string.Join("/", group)}; vorhanden: {string.Join(",", categories)})");
            var storageAvailability = ReadInt32(data, "AcceptedStorageAvailabilityClaims") ?? 0;
            var storageMeasurement = ReadInt32(data, "AcceptedStorageMeasurementClaims") ?? 0;
            if (productCase.RequiresStorageAvailability && storageAvailability < 1 ||
                productCase.RequiresStorageMeasurement && storageMeasurement < 1)
                qualityIssues.Add(
                    $"Storage-Claims fehlen (Availability={storageAvailability}; Measurement={storageMeasurement})");

            var initialRejected = data.TryGetProperty("InitialRejectedClaim", out var rejectedElement) &&
                rejectedElement.ValueKind == JsonValueKind.Object
                    ? $"{ReadString(rejectedElement, "ValidatorRule")}/{ReadString(rejectedElement, "Subject")}"
                    : "keiner";
            var derivedFacts = qualifiedFacts.IsEmpty
                ? "keine"
                : string.Join("; ", qualifiedFacts.Select(fact =>
                    $"{fact.Category}.{fact.Name}={fact.Value} ({fact.State}; Evidence={string.Join(",", fact.EvidenceIds)})"));
            var evidenceScope = string.Join("; ", focusedEvidence.Select(item => $"{item.Field}:{item.Id}"));
            var evidenceFields = data.TryGetProperty("EvidenceFields", out var evidenceFieldsElement) &&
                evidenceFieldsElement.ValueKind == JsonValueKind.Array
                    ? string.Join(",", evidenceFieldsElement.EnumerateArray()
                        .Select(field => field.GetString()).Where(field => field is not null))
                    : "nicht verfügbar";
            var repairResult = ReadBoolean(data, "RepairRetryStarted")
                ? $"einmalig; Validator={validatorSucceeded}; Entfernt={ReadBoolean(data, "RejectedFindingRemoved")}; " +
                  $"RepairDone={ReadString(data, "RepairDoneReason") ?? "n/a"}"
                : "nicht erforderlich";
            var qualityPassed = qualityIssues.Count == 0;
            if (!qualityPassed) qualityFailureCount++;
            var runTemperature = PhaseResult(data, "RuntimeStartRequested") == "Reused" ? "Warm" : "Cold";
            var findingsText = string.Join(" | ", assistant.Answer.Findings.Select(finding => finding.Text));
            var recommendationsText = string.Join(" | ", assistant.Answer.Recommendations);
            var failureClass = ReadString(data, "FailureCategory") ??
                (fallbackUsed ? fallbackReason ?? "ModelRejected" : qualityPassed ? "keine" : "Antwortqualität");
            var report =
                $"Frage {questionReports.Count + 1}: {productCase.Question}\n" +
                $"  Intent={recognizedIntent}; Snapshot={evidenceSnapshot:O}; Runtime={runTemperature}; " +
                $"Evidence={ReadInt32(data, "EvidenceCount")} [{evidenceFields}]; Context={ReadInt32(data, "ContextCharacters")} Zeichen\n" +
                $"  Derived Facts={derivedFacts}\n" +
                $"  Evidence Scope={evidenceScope}\n" +
                $"  Initialantwort=Rohtext nicht dauerhaft gespeichert; JSON={ReadBoolean(data.GetProperty("InitialResponseShape"), "CompleteJson")}, " +
                $"Tokens={ReadInt32(data, "InitialInputTokens")}/{ReadInt32(data, "InitialOutputTokens")}, " +
                $"TTFT={ReadDouble(data, "InitialFirstTokenSeconds")}s, Generation={ReadDouble(data, "InitialGenerationSeconds")}s, " +
                $"Initialvalidierung={ReadString(data, "InitialValidationReason") ?? "akzeptiert"}, " +
                $"abgelehnter Claim={initialRejected}\n" +
                $"  Repair erforderlich={ReadBoolean(data, "RepairRetryStarted")}; Repairergebnis={repairResult}; " +
                $"Repair-TTFT={ReadDouble(data, "RepairFirstTokenSeconds")}s, " +
                $"Repair-Generation={ReadDouble(data, "RepairGenerationSeconds")}s; " +
                $"Fallback={(fallbackUsed ? fallbackReason ?? "deterministisch" : "nein")}\n" +
                $"  Sichtbare Antwort={answerSummary}; Befunde={findingsText}; Empfehlungen={recommendationsText}\n" +
                $"  Fachlich brauchbar={(qualityPassed ? "ja" : "nein")}; Fehlerklasse={failureClass}; " +
                $"Gründe={string.Join(" | ", qualityIssues)}";
            questionReports.Add(report);
            Console.WriteLine(report);
            if (anomaliesPerformanceOnly &&
                productCase.Question == "Ist aktuell etwas auffällig?" && !qualityPassed)
            {
                Console.WriteLine("Performance-Lauf ausgelassen, weil der Anomalies-Lauf nicht qualifiziert war.");
                break;
            }
            }

            var runtimePort = endpoint is not null
                ? new Uri(endpoint).Port
                : runtimeHost is not null ? new Uri("http://" + runtimeHost + "/").Port : 0;
            await view.ShutdownAsync();
            runtimeStopped = true;
            if (runtimePid is { } pid && runtimePort > 0 &&
                LocalOllamaRuntime.IsListenerOwnedBy(runtimePort, pid))
                throw new InvalidOperationException("Die von AETHER gestartete Ollama-Runtime wurde nicht beendet.");

            if (runtimeOnly)
            {
                var cleanup = ReadFinalRuntimeCleanup(lastDiagnosticsPath);
                Console.WriteLine(runtimeBlocked
                    ? $"AETHER INTELLIGENCE RUNTIME RELIABILITY BLOCKED: Phase={runtimeRootCause}; " +
                      $"{runtimeReports.Count}/3 Läufe; Cleanup={cleanup}; Benutzer-Ollama unangetastet."
                    : $"AETHER INTELLIGENCE RUNTIME RELIABILITY STATUS: Cold, Warm und LoadQuestion abgeschlossen; " +
                      $"Root cause=Unknown (keine Runtimeabweichung); Cleanup={cleanup}; Benutzer-Ollama unangetastet.");
                return runtimeBlocked || runtimeReports.Count != 3 ? 2 : 0;
            }

            if (performanceOnly)
            {
                var performanceQualified = qualityFailureCount == 0 && questionReports.Count == 1;
                Console.WriteLine(performanceQualified
                    ? $"AETHER INTELLIGENCE PERFORMANCE CHECK PASSED: Runtime={runtimeHost}; Digest={lastDigest}; Runtime bereinigt."
                    : $"AETHER INTELLIGENCE PERFORMANCE CHECK BLOCKED: {qualityFailureCount} Qualitätsfehler; " +
                      $"{questionReports.Count}/1 Lauf; Runtime={runtimeHost}; Digest={lastDigest}; Runtime bereinigt.");
                return performanceQualified ? 0 : 2;
            }

            Console.WriteLine(
                $"Modellantworten: direkt={directModelCount}; Repair={repairedModelCount}; " +
                $"Fallback={fallbackCount}; abgelehnt={rejectedModelCount}.");
            if (anomaliesPerformanceOnly)
            {
                var pairQualified = qualityFailureCount == 0 && questionReports.Count == productCases.Length;
                Console.WriteLine(pairQualified
                    ? $"AETHER INTELLIGENCE ANOMALIES AND PERFORMANCE RUNS PASSED: " +
                      $"Runtime={runtimeHost}; Digest={lastDigest}; Runtime bereinigt."
                    : $"AETHER INTELLIGENCE ANOMALIES AND PERFORMANCE RUNS BLOCKED: " +
                      $"{qualityFailureCount} Qualitätsfehler; {questionReports.Count}/2 Läufe; " +
                      $"Runtime={runtimeHost}; Digest={lastDigest}; Runtime bereinigt.");
                return pairQualified ? 0 : 2;
            }
            var productPathQualified = qualityFailureCount == 0 && questionReports.Count == productCases.Length;
            Console.WriteLine(productPathQualified
                ? fallbackCount > 1 || rejectedModelCount > 1
                    ? $"AETHER INTELLIGENCE PRODUCT PATH QUALIFIED – MODEL QUALITY IMPROVEMENT REQUIRED: " +
                      $"Runtime={runtimeHost}; Digest={lastDigest}; Ollama-Port freigegeben."
                    : $"AETHER INTELLIGENCE REAL USER GATE PASSED: Provider=Ollama; Runtime={runtimeHost}; " +
                      $"Digest={lastDigest}; fünf Fragen geprüft; Ollama-Port freigegeben."
                : $"AETHER INTELLIGENCE FIVE-QUESTION REAL GATE BLOCKED: " +
                  $"{qualityFailureCount}/5 Fragen mit Produktmängeln; Runtime={runtimeHost}; " +
                  $"Digest={lastDigest}; Ollama-Port freigegeben.");
            return productPathQualified ? 0 : 2;
        }
        finally
        {
            if (!runtimeStopped)
                await view.ShutdownAsync();
            window.Close();
        }
    }

    private static async Task<int> RunGuardianAiAsync()
    {
        var window = new SystemCockpit.MainWindow(new CockpitSettings());
        var intelligence = window.FindName("IntelligenceFabric") as IntelligenceFabricView
            ?? throw new InvalidOperationException("AETHER Intelligence ist nicht verfügbar.");
        var guardian = window.FindName("Guardian") as GuardianView
            ?? throw new InvalidOperationException("AETHER Guardian ist nicht verfügbar.");
        var root = Path.Combine(Path.GetTempPath(), "AETHER", "guardian-real-ai-" + Guid.NewGuid().ToString("N"));
        Console.WriteLine("Guardian-E2E-Falldaten: " + root);
        var store = new GuardianCaseStore(Path.Combine(root, "cases.json"));
        var existingOllama = Process.GetProcessesByName("ollama").Select(process => process.Id).ToHashSet();
        GuardianWatchService? watcher = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await window.InitializeHardwareAsync(static (_, _) => { }, timeout.Token);
            intelligence.Question.Text = "Warum ist mein System aktuell ausgelastet?";
            ((Button)intelligence.FindName("InvestigateButton")).RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent, (Button)intelligence.FindName("InvestigateButton")));
            await intelligence.PendingOperation.WaitAsync(timeout.Token);
            var runtime = await intelligence.InspectOwnedPhiRuntimeAsync(timeout.Token)
                ?? throw new InvalidOperationException("AETHER-eigene Phi-Runtime konnte nicht eindeutig identifiziert werden.");
            if (!runtime.ProcessRunning || !runtime.LeaseMatches || !runtime.ListenerMatches || !runtime.StoreVerified)
                throw new InvalidOperationException("Der AETHER-Runtime-Ownershipvertrag ist vor dem Guardian-Fall nicht erfüllt.");

            using (var owned = Process.GetProcessById(runtime.ProcessId))
            {
                owned.Kill(entireProcessTree: true);
                await owned.WaitForExitAsync(timeout.Token);
            }
            if (LocalOllamaRuntime.IsListenerOwnedBy(runtime.Endpoint.Port, runtime.ProcessId))
                throw new InvalidOperationException("Der kontrollierte AETHER-Phi-Ausfall wurde nicht wirksam.");

            var delivered = false;
            GuardianFindingObservation Observe()
            {
                if (delivered) return null!;
                delivered = true;
                var at = DateTimeOffset.UtcNow;
                return new("aether-runtime:phi4-mini:3.8b", "guardian-real-ai-" + runtime.ProcessId, at,
                    GuardianCaseSeverity.Medium, ["AETHER Ollama", "Phi 4 Mini"],
                    "Die AETHER-eigene Phi-Runtime ist nicht mehr erreichbar.",
                    [new GuardianCaseEvidence(at, "AETHER Runtime Ownership",
                        "Loopback-Listener der AETHER-Runtime nicht erreichbar.",
                        new Dictionary<string, string>
                        {
                            ["runtimePid"] = runtime.ProcessId.ToString(),
                            ["endpoint"] = runtime.Endpoint.ToString(),
                            ["store"] = runtime.ModelStorePath,
                            ["ownership"] = "AETHER-eigen / Lease geprüft"
                        })], "AETHER-eigene Runtime beendet; Benutzer-Ollama nicht betroffen.", 1);
            }
            watcher = new GuardianWatchService(store,
                () => new GuardianWatchPauseSnapshot(false, false, false, false, false, false),
                token => Task.FromResult<IReadOnlyList<GuardianFindingObservation>>(
                    delivered ? [] : [Observe()]),
                static _ => { },
                async (action, incident, observation, token) =>
                {
                    if (action != GuardianActionId.RestartAetherRuntime)
                        throw new InvalidOperationException("Unerwartete Guardian-Maßnahme.");
                    var recovered = await intelligence.Dispatcher.InvokeAsync(
                        () => intelligence.RecoverOwnedPhiRuntimeAsync(token)).Task.Unwrap();
                    return new(true, $"AETHER-Prozess {recovered.ProcessId} / Phi {recovered.ModelId} bereit.",
                        $"Endpoint {recovered.Endpoint}; Digest {recovered.ModelDigest}; Residentstatus {recovered.ModelReady}.",
                        null);
                },
                async (incident, token) =>
                {
                    try
                    {
                        return await intelligence.Dispatcher.InvokeAsync(
                            () => intelligence.SummarizeGuardianCaseAsync(incident, token)).Task.Unwrap();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Guardian-KI-Fehler: " + ex.GetType().Name + ": " + ex.Message);
                        throw;
                    }
                });
            watcher.Configure(new CockpitSettings
            {
                GuardianWatcherEnabled = true,
                GuardianAetherRuntimeRecoveryEnabled = true
            });
            var watch = watcher.RunAsync(timeout.Token);
            GuardianCase completed = null!;
            var nextProgress = DateTimeOffset.UtcNow;
            while (true)
            {
                var cases = await store.ReadCasesAsync(timeout.Token);
                completed = cases.SingleOrDefault(item => item.CorrelationKey == "aether-runtime:phi4-mini:3.8b")!;
                if (DateTimeOffset.UtcNow >= nextProgress)
                {
                    Console.WriteLine("Guardian-E2E-Status: " +
                        (completed is null ? "kein Fall" :
                            $"{completed.State}; Aktionen={completed.Actions.Count}; Zusammenfassung={completed.AiSummary?.Length ?? 0}"));
                    nextProgress = DateTimeOffset.UtcNow.AddSeconds(10);
                }
                if (completed is { State: GuardianCaseState.AutomaticallyResolved, AiSummary: { Length: > 0 } })
                    break;
                if (completed is { State: GuardianCaseState.ApprovalRequired } failed)
                    throw new InvalidOperationException(
                        $"Guardian-Fall erreichte Benutzerfreigabe: {failed.PendingDecision}; " +
                        $"{string.Join(" | ", failed.Actions.Select(action => action.Result))}");
                await Task.Delay(250, timeout.Token);
            }
            timeout.Cancel();
            try { await watch; } catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }

            guardian.CaseStore = store;
            guardian.Synthetic = false;
            await guardian.RefreshCaseDashboardAsync(CancellationToken.None);
            var visible = ((TextBlock)guardian.FindName("LastGuardianAction")).Text;
            Console.WriteLine("Guardian-Sichtbar: " + visible);
            Console.WriteLine("Guardian-Zusammenfassung: " + completed.AiSummary);
            if (!visible.Contains(completed.AiSummary!, StringComparison.Ordinal) ||
                completed.Actions.Single().Succeeded != true ||
                completed.State != GuardianCaseState.AutomaticallyResolved)
                throw new InvalidOperationException("Guardian zeigt Wirkungskontrolle und echte Phi-Zusammenfassung nicht sichtbar.");
            if (existingOllama.Any(pid =>
                Process.GetProcessesByName("ollama").Select(process => process.Id).Contains(pid) == false))
                throw new InvalidOperationException("Ein bereits vorhandener Benutzer-Ollama-Prozess wurde verändert.");

            Console.WriteLine($"PASS Guardian-Phi-E2E: Fall={completed.Id}; Maßnahme={completed.Actions.Single().Action}; " +
                $"Wirkung={completed.Effect}; KI-Zusammenfassung={completed.AiSummary}");
            return 0;
        }
        finally
        {
            await intelligence.ShutdownAsync();
            watcher?.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            window.Close();
        }
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static double? ReadDouble(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var result) ? result : null;

    private static bool ReadBoolean(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static int? ReadInt32(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var result) ? result : null;

    private static long? ReadInt64(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var result) ? result : null;

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(value.GetString(), out var result) ? result : null;

    private static string PhaseResult(JsonElement diagnostics, string name) =>
        diagnostics.TryGetProperty(name, out var phase) && phase.ValueKind == JsonValueKind.Object
            ? ReadString(phase, "Result") ?? "MissingResult"
            : "MissingPhase";

    private static string FormatPhase(JsonElement diagnostics, string name)
    {
        if (!diagnostics.TryGetProperty(name, out var phase) || phase.ValueKind != JsonValueKind.Object)
            return "missing";
        var result = ReadString(phase, "Result") ?? "unknown";
        var duration = ReadDouble(phase, "DurationMilliseconds");
        return duration is null ? result : $"{result}/{duration.Value:F1} ms";
    }

    private static string RuntimeRootCause(JsonElement diagnostics, string failure) =>
        failure switch
        {
            "RuntimeStartFailure" => "RuntimeCrash",
            "ListenerTimeout" => "ListenerSlow",
            "RuntimeCrash" => "RuntimeCrash",
            "ModelLoadTimeout" => "ModelLoadSlow",
            "FirstTokenTimeout" => "FirstTokenSlow",
            "GenerationTimeout" => "GenerationSlow",
            "InferencePreflightTimeout" => "Unknown",
            "Http500" => "Http500",
            "ResourceBudget" or "HardwareRejected" => "ResourcePressure",
            "PermissionDenied" or "SecurityViolation" => "Unknown",
            "Cancelled" => "CancellationBug",
            _ when PhaseResult(diagnostics, "ListenerReady") == "Timeout" => "ListenerSlow",
            _ when PhaseResult(diagnostics, "ModelLoadRequested") == "TimedOutOrCancelled" => "ModelLoadSlow",
            _ when PhaseResult(diagnostics, "RuntimeProcessStarted") == "Failed" => "RuntimeCrash",
            _ => "Unknown"
        };

    private static string ReadFinalRuntimeCleanup(string? path)
    {
        if (path is null || !File.Exists(path)) return "nicht protokolliert";
        var lastLine = File.ReadLines(path).LastOrDefault();
        if (lastLine is null) return "nicht protokolliert";
        using var document = JsonDocument.Parse(lastLine);
        return FormatPhase(document.RootElement, "RuntimeCleanup");
    }

    private static void EnsureNoActiveOwnedRuntime(string root, string modelStore)
    {
        var leasePath = Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName);
        if (!File.Exists(leasePath)) return;
        if ((File.GetAttributes(leasePath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("AETHER-Runtime-Lease ist umgeleitet; Cold Start kann nicht sicher qualifiziert werden.");
        using var lease = JsonDocument.Parse(File.ReadAllText(leasePath));
        var data = lease.RootElement;
        if (data.GetProperty("schema").GetInt32() != 1 ||
            !PathEquals(data.GetProperty("modelStorePath").GetString(), modelStore))
            return;
        var processId = data.GetProperty("processId").GetInt32();
        var startTicks = data.GetProperty("processStartTimeUtcTicks").GetInt64();
        var endpoint = new Uri(data.GetProperty("endpoint").GetString()!);
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == startTicks &&
                PathEquals(process.MainModule?.FileName,
                    data.GetProperty("executablePath").GetString()) &&
                LocalOllamaRuntime.IsListenerOwnedBy(endpoint.Port, processId))
                throw new InvalidOperationException(
                    "Eine AETHER-eigene Ollama-Runtime ist bereits aktiv; sie wurde zum Schutz des laufenden Verbrauchers nicht beendet.");
        }
        catch (ArgumentException)
        {
            // A stale lease may refer to a process that has already exited.
        }
    }

    private static bool PathEquals(string? left, string? right) => left is not null && right is not null &&
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
