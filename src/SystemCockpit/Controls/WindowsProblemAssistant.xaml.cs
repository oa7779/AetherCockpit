using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AetherOperations;
using SystemCockpit.Services;

namespace SystemCockpit.Controls;

public partial class WindowsProblemAssistant : UserControl
{
    private enum AssistantOutcome
    {
        None,
        NoRelevantIssue,
        Resolved,
        ObservationRecommended,
        SupportRequired
    }
    internal enum VisualState
    {
        Ready,
        Running,
        StepRunning,
        Healthy,
        Fixed,
        Observation,
        Escalation,
        Cancelled,
        Error
    }
    private sealed record AssistantFinding(string Title, string Detail);
    private sealed record AssistantStep(string Title, string ActionId, string Success);
    private sealed record AssistantProfile(
        string Id, string Title, string Intro, string Help, string? InputLabel,
        string[] Tags, bool WindowsHealth, bool DeviceCheck, bool Cleanup,
        AssistantStep[] Steps);
    private static readonly AssistantProfile[] Profiles =
    [
        new("windows-slow", "Windows ist langsam oder reagiert nicht richtig",
            "AETHER beobachtet zuerst, ordnet die Befunde ein und schlägt nur nötige nächste Prüfungen vor. Es werden bei der Sofortdiagnose keine Windows-Einstellungen verändert.",
            "Die Sofortdiagnose verändert nichts. DISM- und SFC-Reparaturen erscheinen nur nach einem belegten Prüfbeleg; Neustart und Löschung benötigen immer eine bewusste Entscheidung.",
            null, ["Windows", "Leistung"], true, true, true,
            [
                new("CPU, Arbeitsspeicher und aktive Prozesse", "performance-snapshot", "Leistungsdaten gelesen."),
                new("Datenträger und Volumes", "storage-status", "Speicherstatus gelesen."),
                new("Netzwerkzustand", "network-status", "Netzwerkstatus gelesen."),
                new("Geräte und Fehlerstatus", "pnp-inventory", "Gerätefehlerstatus gelesen."),
                new("Dienste und Autostartkontext", "services-status", "Dienststatus gelesen."),
                new("System- und Anwendungsereignisse", "event-errors", "Begrenzte Fehlerereignisse gelesen.")
            ]),
        new("network", "Netzwerk funktioniert nicht",
            "AETHER trennt Adapter, IP, Gateway und DNS. Ein nicht erreichbarer Manager gilt dabei nicht automatisch als allgemeiner Netzfehler.",
            "Die Prüfung kontaktiert nur die vorhandene Standardroute und configured DNS-Server für begrenzte Erreichbarkeitstests. Es werden keine Adapter, IP-Einstellungen oder WLAN-Profile zurückgesetzt.",
            null, ["Windows", "Netzwerk"], false, false, false,
            [
                new("Netzwerkadapter und Linkstatus", "network-status", "Adapter, IP-Konfiguration, Gateway und Routen gelesen."),
                new("DNS-Resolver", "dns-health", "Standard- und konfigurierte DNS-Auflösung verglichen."),
                new("Aktuelle Netzwerkereignisse", "event-errors", "Begrenzte Windows-Ereignisse gelesen."),
                new("Dienste mit Netzwerkbezug", "services-status", "Lokaler Dienststatus gelesen; Netzwerkdienste werden nicht verändert."),
                new("Gerätestatus", "pnp-inventory", "Netzwerknahe Gerätefehler wurden in der Geräteinventur gesucht.")
            ]),
        new("application", "Programm startet nicht oder hängt",
            "AETHER prüft Prozess, Ressourcen, Dienste und Windows-Anwendungsereignisse. Fremde Prozesse werden nicht beendet.",
            "Geben Sie optional den sichtbaren Programmnamen ein. AETHER nutzt ihn nur zur Lesefilterung; Prozess-ID und Startzeit werden nicht als dauerhafte Identität angenommen.",
            "Programmname oder sichtbares Symptom (optional)", ["Windows", "Anwendung"], false, false, false,
            [
                new("Prozesse und Ressourcen", "performance-snapshot", "Aktive Prozesse und begrenzte Leistungsdaten gelesen."),
                new("Anwendungs- und Systemereignisse", "event-errors", "Absturz- und Anwendungsfehler des begrenzten Zeitfensters gelesen."),
                new("Dienste und Startmodi", "services-status", "Dienstabhängigkeiten können anhand des Status eingegrenzt werden."),
                new("Geräte- und Treiberstatus", "pnp-inventory", "Gerätefehler wurden getrennt vom Programmproblem gelesen."),
                new("Speicher- und Datenträgerstatus", "storage-status", "Speicherdruck und Datenträgerfehler wurden gelesen.")
            ]),
        new("storage", "Speicherplatz ist knapp",
            "AETHER ermittelt zuerst Volumes, freien Speicher und belegende bekannte Bereiche. Die sichere Dateianalyse bleibt ein eigener bestätigter Schritt.",
            "Es werden keine Benutzerdateien, unbekannten Fremdcaches oder aktuellen Daten gelöscht. Nur die vorhandene Cleaner-Vorschau mit konkreter Dateiauswahl darf nach Bestätigung fortfahren.",
            null, ["Windows", "Speicher"], false, false, true,
            [
                new("Laufwerke und freie Kapazität", "storage-status", "Datenträger und verbleibender Speicher gelesen."),
                new("Prozesse mit möglichem Speicherdruck", "performance-snapshot", "Begrenzte Prozesse und Ressourcen gelesen."),
                new("Speicherrelevante Ereignisse", "event-errors", "Begrenzte Systemereignisse gelesen."),
                new("AETHER- und Windows-Inventar", "inventory", "Bekannte lokale Kategorien ohne Dateilöschung inventarisiert.")
            ]),
        new("windows-errors", "Windows meldet Fehler",
            "AETHER korreliert begrenzte Ereignisse nach Quelle, Schweregrad und Wiederholung mit Geräten, Diensten und Komponentenstatus.",
            "Der Assistent behauptet aus einem Einzelereignis keine Ursache. DISM und SFC bleiben lesend, bis ein konkreter Prüfbeleg eine bestätigte Reparatur rechtfertigt.",
            null, ["Windows", "Ereignisse"], true, true, false,
            [
                new("System- und Anwendungsfehler", "event-errors", "Begrenztes Fehlerfenster gelesen."),
                new("Geräte und Problemcodes", "pnp-inventory", "Gerätefehlerstatus gelesen."),
                new("Dienste und Startmodi", "services-status", "Dienststatus gelesen."),
                new("Datenträger und Volumes", "storage-status", "Speicherstatus gelesen."),
                new("Leistungs- und Prozesskontext", "performance-snapshot", "Ressourcenkontext gelesen.")
            ]),
        new("aether", "AETHER funktioniert nicht richtig",
            "AETHER prüft seine lokalen Runtime-, Guardian-, Netzwerk- und Ereignisbelege. Windows-Schutz und lokale Funktionen werden dabei nicht abgeschaltet.",
            "Lokale AETHER-Logs und Identitäten werden nur begrenzt gelesen. Secrets, Tokens und vollständige Protokolle werden nicht in den normalen Assistentenstatus übernommen.",
            "Betroffene AETHER-Funktion (optional)", ["AETHER", "Support"], false, false, false,
            [
                new("AETHER-nahe Prozesse und Ressourcen", "performance-snapshot", "Lokaler Prozesskontext gelesen."),
                new("AETHER-nahe Dienste", "services-status", "Dienststatus gelesen."),
                new("Anwendungsereignisse", "event-errors", "Begrenzte AETHER-nahe Fehlerereignisse gelesen."),
                new("Lokale Netzwerkgrundlage", "network-status", "Allgemeine Netzwerkgrundlage gelesen; Managerstatus bleibt getrennt."),
                new("Schutz- und Runtime-Status", "defender-status", "Schutzstatus gelesen; keine Schutzfunktion verändert.")
            ]),
        new("support", "System für Support analysieren",
            "AETHER erzeugt aus bounded Windows-Befunden und bereits ausgeführten Schritten einen datensparsamen lokalen Supportfall.",
            "Der Fall enthält nur Problem, Systemstatus, relevante Ergebnisse und Wirkung. Eine Übertragung erfolgt nur nach Verbindung und Freigabe; Tokens und vollständige Logs bleiben ausgeschlossen.",
            "Kurze Problembeschreibung (optional)", ["Support", "Diagnose"], false, false, false,
            [
                new("Systeminventar", "inventory", "Begrenztes Systeminventar gelesen."),
                new("Prozess- und Ressourcenkontext", "performance-snapshot", "Leistungs- und Prozesskontext gelesen."),
                new("Speicherstatus", "storage-status", "Speicherstatus gelesen."),
                new("Netzwerkgrundlage", "network-status", "Netzwerkgrundlage gelesen."),
                new("Relevante Ereignisse", "event-errors", "Begrenzte Ereignisse gelesen."),
                new("Schutzstatus", "defender-status", "Schutzstatus ohne Änderung gelesen.")
            ])
    ];
    private readonly List<AssistantFinding> _findings = [];
    private CancellationTokenSource? _stop;
    private bool _busy;
    private readonly StringBuilder _technicalOutput = new();
    private bool _diagnosed;
    private bool _dismRepairRequired, _sfcRepairRequired, _deviceAttention, _restartRecommended;
    private bool _componentCheckRecommended;
    private bool _sfcCheckRecommended;
    private bool _dnsRepairRecommended;
    private bool _defenderCheckRecommended, _cleanupRecommended;
    private string _lastDismResult = "", _lastSfcResult = "";
    private Task _pending = Task.CompletedTask;
    internal Task PendingOperation => _pending;
    private AssistantOutcome _outcome;
    private AssistantProfile _profile = Profiles[0];

    public WindowsProblemAssistant()
    {
        InitializeComponent();
        ProblemSelector.ItemsSource = Profiles;
        ProblemSelector.DisplayMemberPath = nameof(AssistantProfile.Title);
        ProblemSelector.SelectedIndex = 0;
        Loaded += async (_, _) => await CheckPostRestartAsync();
    }

    internal void SelectProblem(string? id)
    {
        var profile = Profiles.FirstOrDefault(item =>
            item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        ProblemSelector.SelectedItem = profile ?? Profiles[0];
        if (ProblemSelector.SelectedItem is AssistantProfile selected &&
            selected.Id == _profile.Id)
            ResetDisplay();
    }

    private void TechnicalDetailsChanged(object sender, RoutedEventArgs e)
    {
        TechnicalViewport.Visibility = TechnicalDetails.IsExpanded
            ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetAcceptanceState(VisualState state, string finding = "none",
        string problem = "windows-slow")
    {
        SelectProblem(problem);
        ResetDisplay();
        _technicalOutput.Clear();
        TechnicalConsole.Text = "";
        TechnicalDetails.IsExpanded = false;
        TechnicalViewport.Visibility = Visibility.Collapsed;
        switch (state)
        {
            case VisualState.Ready:
                return;
            case VisualState.Running:
                SetRunningState("Read-only-Diagnose läuft", 2, "AETHER sammelt begrenzte Systembelege.");
                AddFinding("Bereit", "Keine Änderung wurde ausgeführt.");
                WriteStatus("Diagnose gestartet. AETHER liest begrenzte Systembelege.");
                return;
            case VisualState.StepRunning:
                SetRunningState("Schritt 3 von 6 – Netzwerkzustand", 2,
                    "AETHER wartet auf den Windows-eigenen Prüfvorgang.");
                AddFinding("CPU, Arbeitsspeicher und aktive Prozesse", "Leistungsdaten gelesen.");
                AddFinding("Datenträger und Volumes", "Speicherstatus gelesen.");
                WriteStatus("PRÜFUNG 3/6 · Netzwerkzustand");
                WriteTechnical("{ Adapter: 'Ethernet', Status: 'Up', Routes: [...] }");
                return;
            case VisualState.Healthy:
                SetCompletedState(AssistantOutcome.NoRelevantIssue,
                    "Keine relevante Störung gefunden",
                    "Sofortdiagnose abgeschlossen. Keine Änderung wurde ausgeführt.",
                    "Keine eindeutige Reparatur wurde abgeleitet.");
                AddSixAcceptanceFindings();
                return;
            case VisualState.Fixed:
                SetCompletedState(AssistantOutcome.Resolved, "Problem behoben",
                    "Maßnahme und nachfolgende Wirkungskontrolle abgeschlossen.",
                    "Der vorherige Prüfbeleg besteht nicht mehr.");
                AddSixAcceptanceFindings();
                AddFinding("Wirkungskontrolle", "Vorheriger Befund nicht mehr vorhanden.");
                return;
            case VisualState.Observation:
                SetCompletedState(AssistantOutcome.ObservationRecommended,
                    "Weitere Beobachtung empfohlen",
                    "Diagnose abgeschlossen; ein begründeter Folgeschritt wurde erkannt.",
                    "AETHER empfiehlt einen begründeten nächsten Schritt, aber keine automatische Reparatur.");
                AddSixAcceptanceFindings();
                ApplyAcceptanceFinding(finding);
                ApplyDecisionState();
                return;
            case VisualState.Escalation:
                SetCompletedState(AssistantOutcome.SupportRequired, "Unterstützung erforderlich",
                    "Die Ursache konnte nicht sicher lokal abgeschlossen werden.",
                    "Belege wurden dokumentiert und können nach Freigabe eskaliert werden.");
                AddSixAcceptanceFindings();
                AddFinding("Offener Befund", "Keine sichere lokale Maßnahme verfügbar.");
                return;
            case VisualState.Cancelled:
                _outcome = AssistantOutcome.None;
                _diagnosed = false;
                StepLabel.Text = "Diagnose sicher abgebrochen";
                Progress.IsIndeterminate = false;
                Progress.Value = 2;
                ProgressDetail.Text = "Bereits gelesene Ergebnisse bleiben sichtbar.";
                Footer.Text = "Es wurde keine Windows-Änderung ausgeführt.";
                AddFinding("Abbruch", "Laufende Prüfung sicher beendet.");
                WriteStatus("ABBRUCH · Keine Windows-Änderung wurde ausgeführt.");
                return;
            case VisualState.Error:
                _outcome = AssistantOutcome.SupportRequired;
                _diagnosed = false;
                ShowOutcome();
                StepLabel.Text = "Prüfung nicht bestätigt";
                Progress.IsIndeterminate = false;
                Progress.Value = 0;
                ProgressDetail.Text = "AETHER erhielt keinen bestätigten Befund.";
                Footer.Text = "Technische Details prüfen oder Unterstützung anfordern.";
                AddFinding("Fehler", "Keine Änderung wurde ausgeführt.");
                WriteStatus("FEHLER · Der Prüfvorgang lieferte keinen bestätigten Befund.");
                WriteTechnical("TimeoutException: controlled acceptance state");
                return;
        }
    }

    internal void SetAcceptanceScenario(string scenario)
    {
        switch (scenario)
        {
            case "dism-healthy":
                SetAcceptanceState(VisualState.Healthy);
                AddFinding("DISM CheckHealth", "Keine gespeicherte Komponentenschädigung.");
                return;
            case "dism-repair-success":
                SetAcceptanceState(VisualState.Fixed, "components");
                WriteTechnical("DISM RestoreHealth completed; CheckHealth reports no corruption.");
                return;
            case "dism-repair-no-effect":
                SetAcceptanceState(VisualState.Observation, "components");
                _dismRepairRequired = true;
                _outcome = AssistantOutcome.SupportRequired;
                ShowOutcome();
                AddFinding("DISM Wirkungskontrolle", "Prüfbefund blieb bestehen; keine Heilung bestätigen.");
                ApplyDecisionState();
                return;
            case "dism-tool-error":
            case "dism-rights-missing":
                SetAcceptanceState(VisualState.Error);
                Footer.Text = scenario == "dism-rights-missing"
                    ? "Erhöhte Rechte fehlen. Keine DISM-Änderung wurde ausgeführt."
                    : "DISM lieferte kein bestätigtes Ergebnis. Keine Änderung wurde ausgeführt.";
                return;
            case "dism-cancelled":
            case "defender-cancelled":
                SetAcceptanceState(VisualState.Cancelled);
                StepLabel.Text = scenario.StartsWith("dism", StringComparison.Ordinal)
                    ? "DISM-Prüfung sicher abgebrochen"
                    : "Microsoft Defender Prüfung sicher abgebrochen";
                return;
            case "dism-restart-required":
                SetAcceptanceState(VisualState.Observation, "components");
                _restartRecommended = true;
                AddFinding("Neustartbedarf", "Windows meldet einen begründeten Neustartbedarf.");
                ApplyDecisionState();
                return;
            case "defender-ready":
                SetAcceptanceState(VisualState.Healthy);
                _defenderCheckRecommended = true;
                ApplyDecisionState();
                return;
            case "defender-running":
                SetAcceptanceState(VisualState.StepRunning);
                StepLabel.Text = "Microsoft Defender Schnellprüfung läuft";
                ProgressDetail.Text = "Windows Defender führt die bestätigte Prüfung aus.";
                WriteStatus("Defender-Prüfung läuft; kein Malware-Ausschluss wird behauptet.");
                return;
            case "defender-no-finding":
                SetAcceptanceState(VisualState.Observation, "security");
                AddFinding("Microsoft Defender", "Schnellprüfung beendet; kein Fund im begrenzten Scan.");
                return;
            case "defender-finding":
                SetAcceptanceState(VisualState.Escalation);
                AddFinding("Microsoft Defender", "Bedrohung oder Handlungsbedarf gemeldet; Ergebnis und Windows-Sicherheitsverlauf prüfen.");
                return;
            case "defender-error":
                SetAcceptanceState(VisualState.Error);
                Footer.Text = "Defender-Prüfung nicht bestätigt. Keine Aussage über Malware getroffen.";
                return;
            case "cleanup-none":
                SetAcceptanceState(VisualState.Healthy, problem: "storage");
                AddFinding("Sichere Temp-Dateien", "Keine geeigneten AETHER- oder Temp-Kandidaten gefunden.");
                return;
            case "cleanup-candidates":
                SetAcceptanceState(VisualState.Observation, "cleanup", "storage");
                AddFinding("Sichere Temp-Dateien", "3 Kandidaten / 42 MiB in der Vorschau.");
                return;
            case "cleanup-partial":
            case "cleanup-error":
                SetAcceptanceState(VisualState.Observation, "cleanup", "storage");
                AddFinding("Bereinigung", scenario == "cleanup-partial"
                    ? "2 von 3 ausgewählten Dateien gelöscht; eine Datei war gesperrt."
                    : "Keine ausgewählte Datei gelöscht; Fehler wurden dokumentiert.");
                return;
            case "cleanup-complete":
                SetAcceptanceState(VisualState.Fixed, problem: "storage");
                AddFinding("Bereinigung", "Alle ausgewählten Dateien gelöscht; Speicherwirkung bestätigt.");
                return;
            case "cleanup-locked":
                SetAcceptanceState(VisualState.Error);
                AddFinding("Bereinigung", "Datei gesperrt; keine Datei verändert.");
                return;
            default:
                throw new ArgumentException("Unknown assistant acceptance scenario.", nameof(scenario));
        }
    }

    private void SetRunningState(string step, double value, string detail)
    {
        _busy = true;
        StartButton.Visibility = Visibility.Collapsed;
        StartButton.Focusable = false;
        CancelButton.Visibility = Visibility.Visible;
        CancelButton.IsEnabled = true;
        CancelButton.Focusable = true;
        StepLabel.Text = step;
        Progress.IsIndeterminate = false;
        Progress.Value = value;
        ProgressDetail.Text = detail;
        Footer.Text = "Laufende Prüfung; keine Systemänderung.";
        SetActionButtons(false);
    }

    private void SetCompletedState(AssistantOutcome outcome, string label, string progress, string footer)
    {
        _busy = false;
        _diagnosed = true;
        _outcome = outcome;
        Progress.IsIndeterminate = false;
        Progress.Value = Progress.Maximum;
        StepLabel.Text = "Diagnose abgeschlossen";
        ProgressDetail.Text = progress;
        Footer.Text = footer;
        StartButton.Visibility = Visibility.Visible;
        StartButton.Focusable = true;
        CancelButton.Visibility = Visibility.Collapsed;
        CancelButton.Focusable = false;
        CancelButton.IsEnabled = false;
        WriteStatus(label);
        ShowOutcome();
    }

    private void AddSixAcceptanceFindings()
    {
        foreach (var step in _profile.Steps.Take(6))
            AddFinding(step.Title, step.Success);
    }

    private void ApplyAcceptanceFinding(string finding)
    {
        switch (finding)
        {
            case "components":
                _componentCheckRecommended = true;
                break;
            case "system-files":
                _sfcCheckRecommended = true;
                break;
            case "security":
                _defenderCheckRecommended = true;
                break;
            case "cleanup":
                _cleanupRecommended = true;
                break;
            case "network":
                _dnsRepairRecommended = true;
                break;
            case "device":
                _deviceAttention = true;
                break;
        }
    }

    private void ProblemChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_busy || ProblemSelector.SelectedItem is not AssistantProfile profile) return;
        _profile = profile;
        TitleText.Text = profile.Title;
        IntroText.Text = profile.Intro;
        HelpText.Text = profile.Help + " Reparatur, Neustart und Löschung werden niemals automatisch gestartet.";
        ContextLabel.Text = profile.InputLabel ?? "";
        ContextPanel.Visibility = string.IsNullOrWhiteSpace(profile.InputLabel)
            ? Visibility.Collapsed : Visibility.Visible;
        StartButton.Content = profile.Id == "support" ? "Supportfall analysieren"
            : profile.Id == "windows-slow" ? "Windows jetzt untersuchen" : "Problem jetzt untersuchen";
        ResetDisplay();
    }

    private void ResetDisplay()
    {
        SetActivity(AetherActivityState.Idle);
        _findings.Clear();
        Findings.ItemsSource = null;
        _technicalOutput.Clear();
        TechnicalConsole.Text = "";
        ConsoleOutput.Clear();
        WriteStatus("BEREIT · Diagnose startet erst nach Ihrer Auswahl. Es werden zunächst keine Windows-Einstellungen verändert.");
        _diagnosed = false;
        _outcome = AssistantOutcome.None;
        _dismRepairRequired = _sfcRepairRequired = _deviceAttention = _restartRecommended =
            _componentCheckRecommended = _sfcCheckRecommended = _dnsRepairRecommended =
            _defenderCheckRecommended = _cleanupRecommended = false;
        _lastDismResult = _lastSfcResult = "";
        EmptyState.Text = "Noch keine Diagnose. Wählen Sie die passende Prüfung, um zu beginnen.";
        EmptyState.Visibility = Visibility.Visible;
        StepLabel.Text = "Schritt 0 – Bereit für die Sofortdiagnose";
        Progress.Maximum = _profile.Steps.Length;
        Progress.Value = 0;
        ProgressDetail.Text = "AETHER liest nur die für dieses Problem benötigten begrenzten Daten.";
        Footer.Text = "Keine Systemänderung. Ergebnis, Rechtebedarf und möglicher nächster Schritt werden nach jedem Prüfschritt angezeigt.";
        OutcomeBorder.Visibility = Visibility.Collapsed;
        TechnicalDetails.IsExpanded = false;
        TechnicalViewport.Visibility = Visibility.Collapsed;
        SetActionButtons(false);
        CancelButton.IsEnabled = false;
        CancelButton.Focusable = false;
        StartButton.Visibility = Visibility.Visible;
        StartButton.Focusable = true;
        CancelButton.Visibility = Visibility.Collapsed;
    }

    private async Task CheckPostRestartAsync()
    {
        var marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AetherCockpit", "assistant-restart-pending.json");
        if (!File.Exists(marker)) return;
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(marker));
            if (!document.RootElement.TryGetProperty("Assistant", out var assistant) ||
                assistant.GetString() != "windows-slow")
                return;
            Footer.Text = "Neustart wurde erkannt. AETHER empfiehlt eine neue lesende Prüfung, bevor der Assistent abgeschlossen wird.";
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Footer.Text = "Der Assistenten-Neustartstatus ist nicht lesbar; kein automatischer Neustart wird durchgeführt.";
        }
    }

    private async void StartClicked(object sender, RoutedEventArgs e)
    {
        _pending = RunDiagnosisAsync();
        await _pending;
    }

    internal async Task RunDiagnosisAsync()
    {
        if (!Begin()) return;
        _findings.Clear();
        Findings.ItemsSource = null;
        EmptyState.Text = "AETHER analysiert Windows …";
        EmptyState.Visibility = Visibility.Visible;
        ConsoleOutput.Clear();
        _technicalOutput.Clear();
        TechnicalConsole.Text = "";
        try
        {
            for (var index = 0; index < _profile.Steps.Length; index++)
            {
                var step = _profile.Steps[index];
                await RunStepAsync(index + 1, step.Title, ManagedActionCatalog.Get(step.ActionId),
                    step.Success, _stop!.Token);
            }
            _diagnosed = true;
            SetActivity(AetherActivityState.Completed);
            StepLabel.Text = "Diagnose abgeschlossen";
            _outcome = ChooseOutcome();
            ShowOutcome();
            ApplyDecisionState();
            ProgressDetail.Text = "Sofortdiagnose abgeschlossen. Keine Änderung wurde ausgeführt.";
            Footer.Text = _findings.All(item => !item.Detail.Contains("fehlgeschlagen", StringComparison.OrdinalIgnoreCase))
                ? _profile.WindowsHealth
                    ? "Keine eindeutige Reparatur wurde abgeleitet. Optional können nun Windows-Komponentenbestand und Systemdateien lesend geprüft werden."
                    : "Die begrenzte Analyse ist abgeschlossen. Nur vorhandene und begründete Folgeschritte sind aktiviert."
                : "Mindestens eine Prüfung war unvollständig. Technische Details prüfen und nur einen begründeten nächsten Schritt wählen.";
            await RecordCaseAsync("Diagnose abgeschlossen", CancellationToken.None);
            var marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AetherCockpit", "assistant-restart-pending.json");
            if (_profile.Id == "windows-slow" && File.Exists(marker)) File.Delete(marker);
        }
        catch (OperationCanceledException)
        {
            SetActivity(AetherActivityState.Warning);
            StepLabel.Text = "Diagnose sicher abgebrochen";
            ProgressDetail.Text = "Diagnose sicher abgebrochen. Bereits gelesene Ergebnisse bleiben sichtbar.";
            Footer.Text = "Es wurde keine Windows-Änderung ausgeführt.";
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            SetActivity(AetherActivityState.Failed);
            StepLabel.Text = "Diagnose nicht bestätigt";
            ProgressDetail.Text = "Diagnose konnte nicht vollständig abgeschlossen werden.";
            WriteStatus("FEHLER · " + FriendlyError(ex));
            WriteTechnical(ex.ToString());
            Footer.Text = "Keine Änderung wurde ausgeführt. Eingeschränkte Ergebnisse bleiben sichtbar.";
        }
        finally { End(); }
    }

    private async void DismClicked(object sender, RoutedEventArgs e) =>
        await RunCheckAsync("Windows-Komponentenbestand", ManagedActionCatalog.Get("dism-scan"),
            "Die Prüfung liest den DISM-Gesundheitsstatus. Sie repariert Windows nicht.");

    private async void SfcClicked(object sender, RoutedEventArgs e) =>
        await RunCheckAsync("Systemdateiprüfung", ManagedActionCatalog.Get("sfc-verify"),
            "Die Prüfung liest die Integrität geschützter Systemdateien. Sie repariert Dateien nicht.");

    private async void DismRepairClicked(object sender, RoutedEventArgs e)
    {
        if (!_dismRepairRequired) return;
        await RunChangingAsync("Windows-Komponentenreparatur", ManagedActionCatalog.Get("dism-repair"),
            "AETHER hat einen belegten DISM-Prüfbefund. RestoreHealth kann Windows-Komponenten aus der konfigurierten Windows-Quelle ersetzen und Netzwerk sowie Neustartbedarf verursachen.",
            async () =>
            {
                await RunCheckAsync("Wirkungskontrolle Windows-Komponenten", ManagedActionCatalog.Get("dism-check"),
                    "Die Komponenten werden nach der Reparatur erneut geprüft.", nested: true);
                if (_dismRepairRequired)
                    throw new InvalidOperationException(
                        "Der Komponentenbefund blieb nach der Reparatur bestehen; keine Heilung bestätigen.");
            });
    }

    private async void SfcRepairClicked(object sender, RoutedEventArgs e)
    {
        if (!_sfcRepairRequired) return;
        await RunChangingAsync("Systemdateireparatur", ManagedActionCatalog.Get("sfc-repair"),
            "AETHER hat einen belegten SFC-Prüfbefund. Die Reparatur ersetzt geschützte Systemdateien aus vorhandenen Windows-Komponenten.",
            async () =>
            {
                await RunCheckAsync("Wirkungskontrolle Systemdateien", ManagedActionCatalog.Get("sfc-verify"),
                    "Die Systemdateiintegrität wird nach der Reparatur erneut geprüft.", nested: true);
                if (_sfcRepairRequired)
                    throw new InvalidOperationException(
                        "Der Systemdateibefund blieb nach der Reparatur bestehen; keine Heilung bestätigen.");
            });
    }

    private async void DeviceClicked(object sender, RoutedEventArgs e) =>
        await RunCheckAsync("Geräte und Treiber", ManagedActionCatalog.Get("driver-versions"),
            "AETHER liest installierte Treiber und Versionen. Es installiert oder ersetzt keine Treiber.");

    private async void DefenderClicked(object sender, RoutedEventArgs e) =>
        await RunChangingAsync("Microsoft Defender Schnellprüfung",
            ManagedActionCatalog.Get("defender-quick-scan"),
            "Microsoft Defender kann erkannte Bedrohungen entsprechend der vorhandenen Windows-Sicherheitsrichtlinie behandeln. Dies ist kein Nachweis, dass keine Schadsoftware vorhanden ist.");

    private async void DnsRepairClicked(object sender, RoutedEventArgs e)
    {
        if (!_dnsRepairRecommended) return;
        await RunChangingAsync("DNS-Clientcache leeren",
            ManagedActionCatalog.Get("dns-cache-clear"),
            "AETHER hat einen belegten Vergleichsbefund: Die konfigurierte DNS-Auflösung funktioniert, während der Standardresolver fehlschlägt. Nur der lokale DNS-Clientcache wird geleert; Adapter und IP-Konfiguration bleiben unverändert.",
            async () =>
            {
                await RunCheckAsync("DNS-Wirkungskontrolle",
                    ManagedActionCatalog.Get("dns-health"),
                    "AETHER wiederholt den begrenzten DNS-Vergleich.", nested: true);
                if (_dnsRepairRecommended)
                    throw new InvalidOperationException(
                        "Der DNS-Befund blieb nach dem Cacheleeren bestehen; keine Heilung bestätigen.");
            });
    }

    private async void CleanupClicked(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this),
                "AETHER öffnet die sichere Temp-Analyse. Es wird noch nichts gelöscht; erst in der Dateivorschau können konkrete Dateien bestätigt werden.",
                "Temporäre Dateien analysieren", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        CleanupRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RestartClicked(object sender, RoutedEventArgs e)
    {
        if (!_restartRecommended)
        {
            Footer.Text = "Es ist derzeit kein belegter Neustartbedarf vorhanden.";
            return;
        }
        RestartRequested?.Invoke(this, EventArgs.Empty);
    }

    internal void RecordCleanupEffect(string result)
    {
        AddFinding("Temporäre Dateien", result);
        Footer.Text = "Bereinigung abgeschlossen. Speicherwirkung und verbleibende Hinweise wurden aus dem Cleaner übernommen.";
        _ = RecordCaseAsync("Temp-Bereinigung mit bestätigter Dateiauswahl", CancellationToken.None);
    }

    internal event EventHandler? CleanupRequested;
    internal event EventHandler? RestartRequested;
    internal event EventHandler<GuardianCase>? EscalationRequested;

    private async Task RunCheckAsync(string title, ManagedAction action, string explanation, bool nested = false)
    {
        if (!_diagnosed || MessageBox.Show(Window.GetWindow(this),
                explanation + "\n\nJetzt ausführen?", title, MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        if (!nested && !Begin()) return;
        SetActivity(AetherActivityState.Verifying);
        try
        {
            Progress.IsIndeterminate = true;
            StepLabel.Text = title + " – wird geprüft";
            ProgressDetail.Text = "AETHER wartet auf den Windows-eigenen Prüfvorgang.";
            WriteStatus($"PRÜFUNG · {title}");
            var result = await ManagedActionRunner.RunAsync(action, _stop!.Token);
            var ok = result.ExitCode == 0 && !result.Truncated;
            SetActivity(ok ? AetherActivityState.Completed : AetherActivityState.Warning);
            AddFinding(title, ok ? "Prüfung abgeschlossen; technischer Befund in der Konsole." :
                "Prüfung nicht vollständig abgeschlossen.");
            WriteTechnical(result.Output);
            if (action.Id is "dism-check" or "dism-scan")
            {
                _lastDismResult = result.Output;
                _dismRepairRequired = DetectComponentRepairNeed(result.Output);
            }
            if (action.Id == "sfc-verify")
            {
                _lastSfcResult = result.Output;
                _sfcRepairRequired = DetectSfcRepairNeed(result.Output);
            }
            _restartRecommended |= DetectRestartNeed(result.Output);
            Footer.Text = ok
                ? $"{title} abgeschlossen. Ein Exitcode beweist allein keine Reparatur; AETHER bietet deshalb keinen automatischen Erfolg oder Neustart an."
                : $"{title} nicht vollständig bestätigt. Es wurde keine Reparatur ausgeführt.";
            StepLabel.Text = ok ? title + " – abgeschlossen" : title + " – nicht bestätigt";
            ProgressDetail.Text = ok
                ? "Lesender Prüfvorgang beendet. Ergebnis und begründete Folgeschritte sind sichtbar."
                : "Der Prüfvorgang war unvollständig; technische Details prüfen.";
            if (!ok && nested)
                throw new InvalidOperationException($"{title} wurde bei der Wirkungskontrolle nicht bestätigt.");
            await RecordCaseAsync(title, CancellationToken.None);
            ApplyDecisionState();
        }
        catch (OperationCanceledException)
        {
            SetActivity(AetherActivityState.Warning);
            StepLabel.Text = title + " – sicher abgebrochen";
            ProgressDetail.Text = "Der laufende Vorgang wurde beendet; keine Reparatur wurde ausgeführt.";
            Footer.Text = $"{title} abgebrochen. Keine Reparatur wurde ausgeführt.";
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            SetActivity(AetherActivityState.Failed);
            StepLabel.Text = title + " – nicht bestätigt";
            ProgressDetail.Text = "Kein bestätigtes Prüfergebnis; keine Reparatur wurde ausgeführt.";
            Footer.Text = $"{title} fehlgeschlagen. Keine Reparatur wurde ausgeführt.";
            WriteStatus("FEHLER · " + FriendlyError(ex));
            WriteTechnical(ex.ToString());
            if (nested) throw;
        }
        finally
        {
            Progress.IsIndeterminate = false;
            if (!nested) End();
        }
    }

    private async Task RunChangingAsync(string title, ManagedAction action, string explanation,
        Func<Task>? verify = null)
    {
        if (!action.ChangesSystem || MessageBox.Show(Window.GetWindow(this),
                explanation + "\n\nEs erfolgt eine Systemänderung mit dokumentiertem Katalogvertrag. Fortfahren?",
                title + " bestätigen", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        if (!Begin()) return;
        SetActivity(AetherActivityState.ApplyingChange);
        try
        {
            Progress.IsIndeterminate = true;
            StepLabel.Text = title + " – wird ausgeführt";
            ProgressDetail.Text = "AETHER führt ausschließlich die bestätigte Maßnahmeninstanz aus.";
            WriteStatus($"MASSNAHME · {title}");
            var result = await ManagedActionRunner.RunAsync(action, _stop!.Token);
            WriteTechnical(result.Output);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"{title} wurde nicht bestätigt; Exitcode {result.ExitCode}.");
            _restartRecommended |= DetectRestartNeed(result.Output);
            Footer.Text = title + " abgeschlossen. Wirkung wird jetzt erneut geprüft …";
            if (verify is not null)
            {
                await verify();
                _outcome = AssistantOutcome.Resolved;
                AddFinding(title, "Maßnahme und anschließende Wirkungskontrolle wurden bestätigt.");
                Footer.Text = title + " abgeschlossen und durch erneute Prüfung bestätigt.";
            }
            else
            {
                _outcome = AssistantOutcome.ObservationRecommended;
                AddFinding(title, "Durchlauf beendet. Das Ergebnis ist keine Aussage, dass Malware oder eine Ursache vollständig ausgeschlossen ist.");
                Footer.Text = title +
                    " abgeschlossen. Rückgabe und technische Details prüfen; daraus folgt kein vollständiger Ausschluss.";
            }
            StepLabel.Text = title + " – abgeschlossen";
            SetActivity(AetherActivityState.Completed);
            ProgressDetail.Text = verify is null
                ? "Vorgang beendet; das Ergebnis ist vorläufig."
                : "Wirkung durch erneute Prüfung bestätigt.";
            ShowOutcome();
            await RecordCaseAsync(title + (verify is null
                ? " abgeschlossen; Ergebnis vorläufig"
                : " mit Wirkungskontrolle"), CancellationToken.None);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            SetActivity(ex is OperationCanceledException ? AetherActivityState.Warning : AetherActivityState.Failed);
            StepLabel.Text = title + " – Wirkung nicht bestätigt";
            ProgressDetail.Text = "AETHER meldet keine Scheinheilung; technischen Befund prüfen.";
            Footer.Text = title + " nicht bestätigt. Keine Scheinheilung gemeldet.";
            WriteStatus("FEHLER · " + FriendlyError(ex));
            WriteTechnical(ex.ToString());
        }
        finally
        {
            Progress.IsIndeterminate = false;
            End();
        }
    }

    private async Task RunStepAsync(int step, string title, ManagedAction action, string success,
        CancellationToken token)
    {
        SetActivity(action.Id switch
        {
            "pnp-inventory" => AetherActivityState.ScanningHardware,
            "network-status" or "dns-health" => AetherActivityState.ScanningNetwork,
            "performance-snapshot" => AetherActivityState.InspectingSystem,
            "event-errors" or "storage-status" => AetherActivityState.ReadingData,
            _ => AetherActivityState.Diagnosing
        });
        StepLabel.Text = $"Schritt {step} von {_profile.Steps.Length} – {title}";
        Progress.Value = step - 1;
        ProgressDetail.Text = $"AETHER liest {title.ToLowerInvariant()} …";
        WriteStatus($"PRÜFUNG {step}/{_profile.Steps.Length} · {title}");
        var result = await ManagedActionRunner.RunAsync(action, token, 32768);
        var ok = result.ExitCode == 0;
        AddFinding(title, ok ? InterpretFinding(action.Id, result.Output, success) :
            "Prüfung fehlgeschlagen; kein Befund erfunden.");
        WriteTechnical(result.Output.Length == 0 ? "(keine Ausgabe)" : result.Output);
        if (action.Id == "pnp-inventory")
            _deviceAttention = Regex.Matches(result.Output, @"(?im)^Problem\s*:\s*(.+?)\s*$")
                .Cast<Match>().Any(match => !string.IsNullOrWhiteSpace(match.Groups[1].Value) &&
                    !match.Groups[1].Value.Equals("0", StringComparison.Ordinal));
        if (action.Id == "event-errors")
        {
            _componentCheckRecommended = ContainsAny(result.Output, "CBS", "DISM", "component store");
            _sfcCheckRecommended = ContainsAny(result.Output, "system file", "systemdatei", "SFC",
                "integrity violation");
            _defenderCheckRecommended = ContainsAny(result.Output, "Defender", "Malware", "Schadsoftware",
                "Antivirus");
        }
        if (action.Id == "storage-status")
            _cleanupRecommended = false;
        if (action.Id == "dns-health")
            _dnsRepairRecommended =
                result.Output.Contains("\"needsRepair\":true", StringComparison.OrdinalIgnoreCase);
        Progress.Value = step;
        ProgressDetail.Text = ok ? $"{title}: bestätigt." : $"{title}: nicht vollständig verfügbar.";
    }

    private string InterpretFinding(string actionId, string output, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(ContextInput.Text) &&
            actionId is "performance-snapshot" or "event-errors")
        {
            var query = ContextInput.Text.Trim();
            var present = output.Contains(query, StringComparison.OrdinalIgnoreCase);
            return present
                ? $"{fallback} Der eingegebene Begriff „{query}“ ist in den begrenzten Befunden enthalten; dies ist noch kein Ursachenbeleg."
                : $"{fallback} Der eingegebene Begriff „{query}“ wurde im begrenzten Befund nicht gefunden.";
        }
        if (actionId == "network-status")
        {
            var hasUp = Regex.IsMatch(output, @"(?im)\bUp\b");
            var hasGateway = Regex.IsMatch(output, @"IPv[46]DefaultGateway|0\.0\.0\.0|::/0", RegexOptions.IgnoreCase);
            return hasUp && hasGateway
                ? "Aktive Adapter und Gateway-Konfiguration wurden gelesen. Eine funktionierende Managerverbindung folgt daraus nicht."
                : "Adapter, IP oder Gateway liefern keinen vollständigen Verbindungsbefund. Konfiguration und technische Details prüfen.";
        }
        if (actionId == "dns-health")
        {
            return output.Contains("\"needsRepair\":true", StringComparison.OrdinalIgnoreCase)
                ? "Der Standardresolver war fehlerhaft, während ein konfigurierter DNS-Server erfolgreich antwortete. Eine gezielte DNS-Cachefreigabe kann später sinnvoll sein."
                : "Keine eindeutige DNS-Resolverabweichung im begrenzten Test erkannt.";
        }
        if (actionId == "storage-status")
        {
            return output.Contains("No outputs", StringComparison.OrdinalIgnoreCase)
                ? "Kein lesbarer Volumebefund; Ursache und Berechtigungen prüfen."
                : fallback + " Konkrete Löschmengen entstehen erst in der sicheren Dateivorschau.";
        }
        if (actionId == "event-errors")
        {
            var none = output.Contains("keine passenden Ereignisse", StringComparison.OrdinalIgnoreCase);
            return none ? "Im begrenzten Sieben-Tage-Fenster wurden keine passenden System-/Anwendungsfehler gefunden."
                : "Begrenzte Fehlerereignisse wurden gefunden. Zeit, Quelle und Wiederholung müssen vor einer Ursachenannahme geprüft werden.";
        }
        return fallback;
    }

    private bool Begin()
    {
        if (_busy) return false;
        SetActivity(AetherActivityState.Diagnosing);
        _busy = true;
        _stop = new(TimeSpan.FromMinutes(10));
        ProblemSelector.IsEnabled = false;
        ContextInput.IsEnabled = false;
        StartButton.IsEnabled = false;
        StartButton.Visibility = Visibility.Collapsed;
        StartButton.Focusable = false;
        DismButton.IsEnabled = false;
        SfcButton.IsEnabled = false;
        DnsRepairButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        CancelButton.Visibility = Visibility.Visible;
        CancelButton.Focusable = true;
        SetActionButtons(false);
        return true;
    }

    private void SetActivity(AetherActivityState state)
    {
        ActivityVisual.State = state;
        if (DataContext is CockpitModel model) model.ActivityState = state;
    }

    private void End()
    {
        _busy = false;
        _stop?.Dispose();
        _stop = null;
        ProblemSelector.IsEnabled = true;
        ContextInput.IsEnabled = true;
        StartButton.IsEnabled = true;
        StartButton.Visibility = Visibility.Visible;
        StartButton.Focusable = true;
        ApplyDecisionState();
        CancelButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Collapsed;
        CancelButton.Focusable = false;
    }

    private void CancelClicked(object sender, RoutedEventArgs e) => _stop?.Cancel();

    private void AddFinding(string title, string detail)
    {
        _findings.Add(new(title, detail));
        Findings.ItemsSource = _findings.ToArray();
        EmptyState.Visibility = _findings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void WriteStatus(string text)
    {
        var shortOutput = text.Trim().Replace("\r", " ").Replace("\n", " ");
        if (shortOutput.Length > 180) shortOutput = shortOutput[..177] + "…";
        if (string.IsNullOrWhiteSpace(shortOutput)) return;
        ConsoleOutput.AppendText(shortOutput + Environment.NewLine + Environment.NewLine);
        ConsoleOutput.ScrollToEnd();
    }

    private void WriteTechnical(string text)
    {
        var clean = text.Trim();
        if (string.IsNullOrWhiteSpace(clean)) clean = "(keine technische Ausgabe)";
        _technicalOutput.AppendLine(clean).AppendLine();
        TechnicalConsole.Text = _technicalOutput.ToString();
    }

    private async Task RecordCaseAsync(string result, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var evidence = _findings.TakeLast(16).Select(item =>
            new GuardianCaseEvidence(now, _profile.Title + " / Assistent", item.Title,
                new Dictionary<string, string> { ["result"] = item.Detail })).ToArray();
        var store = GuardianCaseStore.Default();
        var occurrence = _profile.Id + "-" + Guid.NewGuid().ToString("N");
        var incident = await store.RecordFindingAsync(new GuardianFindingObservation(
            "assisted:" + _profile.Id, occurrence, now, GuardianCaseSeverity.Low,
            _profile.Tags, $"Assistent „{_profile.Title}“ wurde abgeschlossen.",
            evidence, "Keine Ursache erfunden; Diagnoseresultate sind vorläufig.", null), token);
        var unresolved = _outcome == AssistantOutcome.SupportRequired ||
            _findings.Any(item =>
            item.Detail.Contains("fehlgeschlagen", StringComparison.OrdinalIgnoreCase) ||
            item.Detail.Contains("nicht vollständig", StringComparison.OrdinalIgnoreCase)) ||
            _dismRepairRequired || _sfcRepairRequired;
        var completed = await store.SetStateAsync(incident.Id,
            unresolved ? GuardianCaseState.ApprovalRequired : GuardianCaseState.Closed,
            unresolved
                ? "AETHER konnte die Ursache nicht sicher lokal abschließen. Belege und Wirkung im Fall prüfen."
                : null,
            unresolved ? null : result,
            "Diagnose beendet; Änderungen und Wirkung sind einzeln dokumentiert.",
            now, token);
        if (unresolved) EscalationRequested?.Invoke(this, completed);
    }

    private static bool IsExpected(Exception ex) => ex is IOException or UnauthorizedAccessException or
        InvalidOperationException or ArgumentException or TimeoutException or
        System.ComponentModel.Win32Exception or JsonException;

    private static string FriendlyError(Exception ex) => ex switch
    {
        TimeoutException => "Die Windows-Prüfung überschritt das sichere Zeitlimit.",
        UnauthorizedAccessException => "Die erforderlichen Rechte fehlen; keine Änderung wurde ausgeführt.",
        _ => "Die Prüfung lieferte keinen bestätigten Befund: " + ex.Message
    };

    private void ApplyDecisionState()
    {
        DismButton.IsEnabled = _diagnosed && _profile.WindowsHealth && _componentCheckRecommended;
        DismButton.Visibility = DismButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        DismRepairButton.IsEnabled = _profile.WindowsHealth && _dismRepairRequired;
        DismRepairButton.Visibility = DismRepairButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        SfcButton.IsEnabled = _diagnosed && _profile.WindowsHealth && _sfcCheckRecommended;
        SfcButton.Visibility = SfcButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        SfcRepairButton.IsEnabled = _profile.WindowsHealth && _sfcRepairRequired;
        SfcRepairButton.Visibility = SfcRepairButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        DeviceButton.IsEnabled = _diagnosed && _profile.DeviceCheck && _deviceAttention;
        DeviceButton.Visibility = DeviceButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        DnsRepairButton.IsEnabled = _diagnosed && _profile.Id == "network" && _dnsRepairRecommended;
        DnsRepairButton.Visibility = DnsRepairButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        DefenderButton.IsEnabled = _diagnosed && _defenderCheckRecommended;
        DefenderButton.Visibility = DefenderButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        CleanupButton.IsEnabled = _diagnosed && _profile.Cleanup && _cleanupRecommended;
        CleanupButton.Visibility = CleanupButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        RestartButton.IsEnabled = _restartRecommended;
        RestartButton.Visibility = RestartButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in new[] { DismButton, DismRepairButton, SfcButton, SfcRepairButton,
                     DeviceButton, DnsRepairButton, DefenderButton, CleanupButton, RestartButton })
            button.Focusable = button.IsEnabled && button.Visibility == Visibility.Visible;
        if (_diagnosed)
            Footer.Text = _dismRepairRequired
                ? "AETHER fand einen belegten Windows-Komponentenbefund. DISM-Reparatur ist jetzt als einzeln bestätigte Maßnahme verfügbar."
                : _sfcRepairRequired
                    ? "AETHER fand einen belegten Systemdateibefund. SFC-Reparatur ist jetzt als einzeln bestätigte Maßnahme verfügbar."
                    : _profile.Id == "support"
                        ? "Der datensparsame lokale Supportfall ist vorbereitet. Übertragung ist nur nach freigegebener Zentralverwaltung möglich."
                        : "Keine automatische Reparatur wurde abgeleitet. Nur begründete Folgeschritte sind aktiviert.";
    }

    private void SetActionButtons(bool enabled)
    {
        DismButton.IsEnabled = enabled && _profile.WindowsHealth && _componentCheckRecommended;
        DismRepairButton.IsEnabled = enabled && _profile.WindowsHealth && _dismRepairRequired;
        SfcButton.IsEnabled = enabled && _profile.WindowsHealth && _sfcCheckRecommended;
        SfcRepairButton.IsEnabled = enabled && _profile.WindowsHealth && _sfcRepairRequired;
        DeviceButton.IsEnabled = enabled && _profile.DeviceCheck && _deviceAttention;
        DnsRepairButton.IsEnabled = enabled && _profile.Id == "network" && _dnsRepairRecommended;
        DefenderButton.IsEnabled = enabled && _diagnosed && _defenderCheckRecommended;
        CleanupButton.IsEnabled = enabled && _profile.Cleanup && _diagnosed && _cleanupRecommended;
        RestartButton.IsEnabled = enabled && _restartRecommended;
        foreach (var button in new[] { DismButton, DismRepairButton, SfcButton, SfcRepairButton,
                     DeviceButton, DnsRepairButton, DefenderButton, CleanupButton, RestartButton })
        {
            button.Visibility = Visibility.Collapsed;
            button.Focusable = false;
        }
    }

    private AssistantOutcome ChooseOutcome()
    {
        if (_dismRepairRequired || _sfcRepairRequired || _deviceAttention || _restartRecommended)
            return AssistantOutcome.ObservationRecommended;
        if (_findings.Any(item => item.Detail.Contains("fehlgeschlagen", StringComparison.OrdinalIgnoreCase)))
            return AssistantOutcome.SupportRequired;
        return AssistantOutcome.NoRelevantIssue;
    }

    private void ShowOutcome()
    {
        OutcomeBorder.Visibility = _outcome == AssistantOutcome.None ? Visibility.Collapsed : Visibility.Visible;
        OutcomeText.Text = _outcome switch
        {
            AssistantOutcome.NoRelevantIssue => "Keine relevante Störung gefunden",
            AssistantOutcome.Resolved => "Problem behoben",
            AssistantOutcome.ObservationRecommended => "Weitere Beobachtung empfohlen",
            AssistantOutcome.SupportRequired => "Unterstützung erforderlich",
            _ => ""
        };
        var (background, border, foreground) = _outcome switch
        {
            AssistantOutcome.NoRelevantIssue or AssistantOutcome.Resolved =>
                ("#20342C", "#39FF68", "#7BFFA6"),
            AssistantOutcome.ObservationRecommended =>
                ("#3A2F16", "#FFCE54", "#FFE6A3"),
            AssistantOutcome.SupportRequired =>
                ("#3A161A", "#FF667A", "#FFD7DE"),
            _ => ("#20342C", "#39FF68", "#7BFFA6")
        };
        OutcomeBorder.Background = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(background));
        OutcomeBorder.BorderBrush = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(border));
        OutcomeText.Foreground = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(foreground));
    }

    internal static bool DetectComponentRepairNeed(string output) =>
        ContainsAny(output, "component store corruption", "komponentenbeschädigung", "repairable",
            "reparatur erforderlich", "corruption detected");

    internal static bool DetectSfcRepairNeed(string output) =>
        ContainsAny(output, "found corrupt files", "beschädigte dateien", "not repair", "nicht reparier");

    internal static bool DetectRestartNeed(string output) =>
        ContainsAny(output, "reboot required", "neustart erforderlich", "3010");

    private static bool ContainsAny(string text, params string[] values) =>
        values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));
}
