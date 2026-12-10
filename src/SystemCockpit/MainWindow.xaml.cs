using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using System.Globalization;
using System.Text;
using SystemCockpit.Services;

namespace SystemCockpit;

public partial class MainWindow : Window
{
    private readonly System.Windows.Threading.DispatcherTimer _astPulse = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly CockpitModel _model = new();
    private readonly NativeMetrics _metrics = new();
    private readonly DashboardMetrics _dashboardMetrics = new();
    private readonly HardwareSensors _sensors = new();
    private readonly WindowsProbe _probe = new();
    private readonly AetherSystemWatch _systemWatch;
    private readonly ManagerReportingService _managerReporting;
    private readonly BackgroundDiagnosticMonitor _backgroundDiagnostics;
    private readonly GuardianCaseStore _guardianCases = GuardianCaseStore.Default();
    private readonly AetherAuditTrail _auditTrail = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AetherCockpit", "Health", "audit.json"));
    private readonly AetherIntegrityVerifier _integrityVerifier =
        AetherIntegrityVerifier.ForCurrentApplication();
    private readonly AetherMaintenanceServiceClient _maintenanceServiceClient;
    private readonly AetherRestartCoordinator _restartCoordinator;
    private readonly GuardianNetworkQualityCore _guardianNetwork = new();
    private readonly GuardianWatchService _guardianWatcher;
    private readonly PerformanceModeService _performanceMode;
    private readonly CancellationTokenSource _stop = new();
    private readonly DisplayPulse _displayPulse;
    private readonly SemaphoreSlim _sensorGate = new(1);
    private readonly SemaphoreSlim _processRefresh = new(0, 1);
    private readonly LocalHistory _history = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AetherCockpit", "History"));
    private Task _samplingTask = Task.CompletedTask;
    private Task _probeTask = Task.CompletedTask;
    private Task _eventTask = Task.CompletedTask;
    private Task _boardFeedTask = Task.CompletedTask;
    private Task _presenceTierTask = Task.CompletedTask;
    private Task _managerReportingTask = Task.CompletedTask;
    private Task _backgroundDiagnosticsTask = Task.CompletedTask;
    private Task _guardianWatchTask = Task.CompletedTask;
    private Task _systemWatchTask = Task.CompletedTask;
    private Task _guardianCaseRefreshTask = Task.CompletedTask;
    private Task _currentProbe = Task.CompletedTask;
    private bool _sensorsEnabled, _recording, _allowClose, _closing;
    private DateTimeOffset _lastRecorded = DateTimeOffset.MinValue;
    private TempCleaner _cleaner = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp"));
    private CancellationTokenSource? _cleanupStop;
    private Task _cleanupTask = Task.CompletedTask;
    private string _bootTranscript = "";
    private bool _suppressSensorToggle;
    private bool? _motionBeforePerformance;
    private string? _configurationIssue;
    private SidebarWindow? _sidebar;
    private DesktopController? _desktop;
    private bool _exitRequested, _monitoringStarted;
    private readonly bool _syntheticWindow;
    private LiveSample? _lastLiveSample;
    private AetherProbeSnapshot? _lastProbeReport;
    private GuardianNetworkQualitySnapshot? _lastGuardianNetwork;
    private DateTimeOffset _lastGuardianNetworkProbeAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastGuardianHealthProbeAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastManagerServerProbeAt = DateTimeOffset.MinValue;
    private DateTimeOffset? _managerOutageStartedAt;
    private string? _lastSaverPerformanceReportId;
    internal CockpitModel Model => _model;
    internal AetherSystemHealthSnapshot SystemHealth => _systemWatch.Current;
    private void GuardianTransactionPersisted(GuardianTransaction tx)
    {
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(new Action(() => { if (!_exitRequested) Guardian.ObserveTransaction(tx); }));
    }

    private bool _restartPreparationHeld;

    private async Task<AetherActionCheck> PrepareForWindowsRestartAsync(CancellationToken token)
    {
        if (!_guardianWatcher.TryBeginRestartPreparation())
            return new(false, "Guardian-Recovery läuft bereits; Neustart wird bis zum Abschluss blockiert.");
        _restartPreparationHeld = true;
        var keepPreparation = false;
        try
        {
            var now = DateTimeOffset.UtcNow;
            await _systemWatch.RecordEventAsync(AetherHealthHistoryKind.RestartRequired,
                "windows.restart", "Lokal bestätigte Neustartvorbereitung gestartet.",
                AetherHealthClassification.RestartRequired, now, token).ConfigureAwait(false);
            var result = await Dispatcher.InvokeAsync(() =>
                IntelligenceFabric.PrepareForWindowsRestartAsync(token)).Task.Unwrap()
                .ConfigureAwait(false);
            keepPreparation = result.Passed;
            return result;
        }
        finally
        {
            if (!keepPreparation)
                await RestoreAfterCancelledWindowsRestartAsync(CancellationToken.None)
                    .ConfigureAwait(false);
        }
    }

    private async Task RestoreAfterCancelledWindowsRestartAsync(CancellationToken token)
    {
        try
        {
            if (_restartPreparationHeld)
                await Dispatcher.InvokeAsync(() =>
                    IntelligenceFabric.RestoreAfterCancelledWindowsRestartAsync(token)).Task.Unwrap()
                    .ConfigureAwait(false);
        }
        finally
        {
            if (_restartPreparationHeld)
            {
                _restartPreparationHeld = false;
                _guardianWatcher.EndRestartPreparation();
            }
        }
    }

    private void TogglePerformanceMode()
    {
        _performanceMode.SetManual(!_performanceMode.State.Manual);
    }

    public MainWindow() : this(null) { }

    internal MainWindow(CockpitSettings? syntheticSettings)
    {
        _syntheticWindow = syntheticSettings is not null;
        InitializeComponent();
        _systemWatch = new AetherSystemWatch(
        [
            new DelegateAetherSystemHealthProvider("live-system", AetherWatchFrequency.Fast,
                TimeSpan.FromSeconds(2), _ =>
                    Task.FromResult(AetherSystemHealthMapper.FromLiveSample(Volatile.Read(ref _lastLiveSample)))),
            new DelegateAetherSystemHealthProvider("semantic-renderer", AetherWatchFrequency.Normal,
                TimeSpan.FromSeconds(30), _ =>
                    Task.FromResult(AetherSystemHealthMapper.FromRendererState(_model.PresenceState,
                        DateTimeOffset.UtcNow))),
            new DelegateAetherSystemHealthProvider("aria-integration", AetherWatchFrequency.Normal,
                TimeSpan.FromSeconds(10), _ =>
                    Task.FromResult<IReadOnlyList<AetherHealthObservation>>(
                    [AetherConnectivityMapper.ToHealth(AetherAriaIntegration.Current.Connection,
                        "connectivity.aria", "ARIA")])),
            new DelegateAetherSystemHealthProvider("windows-security", AetherWatchFrequency.Normal,
                TimeSpan.FromMinutes(1), _ =>
                {
                    var probe = Volatile.Read(ref _lastProbeReport);
                    return Task.FromResult(AetherSystemHealthMapper.FromProbeReport(
                        probe?.Report, probe?.CapturedAt));
                }),
            new DelegateAetherSystemHealthProvider("network-health", AetherWatchFrequency.Normal,
                TimeSpan.FromSeconds(30), _ =>
                    Task.FromResult(AetherSystemHealthMapper.FromNetwork(Volatile.Read(ref _lastGuardianNetwork)))),
            new DelegateAetherSystemHealthProvider("audit-health", AetherWatchFrequency.Normal,
                TimeSpan.FromMinutes(1), _ =>
                {
                    var error = _auditTrail.Error;
                    return Task.FromResult<IReadOnlyList<AetherHealthObservation>>(
                    [
                        new("aether.audit", AetherHealthDomain.Aether, nameof(AetherAuditTrail),
                            error ?? "Lokaler Audit-Trail verfügbar.",
                            error is null ? AetherHealthAvailability.Available : AetherHealthAvailability.Unavailable,
                            error is null ? AetherHealthClassification.Healthy : AetherHealthClassification.Degraded,
                            DateTimeOffset.UtcNow, error)
                    ]);
                }),
            new DelegateAetherSystemHealthProvider("component-integrity", AetherWatchFrequency.Normal,
                TimeSpan.FromHours(6), async token =>
                    AetherSystemHealthMapper.FromIntegritySnapshot(
                        await _integrityVerifier.VerifyAsync(fullHash: false, token).ConfigureAwait(false))),
            new DelegateAetherSystemHealthProvider("defender-status", AetherWatchFrequency.Slow,
                TimeSpan.FromMinutes(15), AetherSystemHealthMapper.ReadDefenderStatusAsync),
            new DelegateAetherSystemHealthProvider("firewall-profiles", AetherWatchFrequency.Normal,
                TimeSpan.FromMinutes(5), AetherSystemHealthMapper.ReadFirewallProfilesAsync),
            new DelegateAetherSystemHealthProvider("driver-inventory", AetherWatchFrequency.Slow,
                TimeSpan.FromMinutes(15), AetherSystemHealthMapper.ReadDriverInventoryAsync),
            new DelegateAetherSystemHealthProvider("windows-update-search", AetherWatchFrequency.Slow,
                TimeSpan.FromMinutes(30), AetherSystemHealthMapper.ReadUpdateSearchAsync),
            new DelegateAetherSystemHealthProvider("defender-threats", AetherWatchFrequency.Slow,
                TimeSpan.FromMinutes(15), AetherSystemHealthMapper.ReadDefenderThreatsAsync)
        ], Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AetherCockpit", "Health", "history.json"));
        _restartCoordinator = new AetherRestartCoordinator(
            new AetherMaintenanceHostClient(_integrityVerifier),
            PrepareForWindowsRestartAsync, RestoreAfterCancelledWindowsRestartAsync);
        _systemWatch.SnapshotChanged += snapshot =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(new Action(() => _model.ApplySystemHealth(snapshot)));
        };
        _model.ApplySystemHealth(_systemWatch.Current);
        SizeChanged += (_, _) => UpdatePresenceLayout();
        IntelligenceFabric.RefreshHardwareSample = ReadIntelligenceSampleAsync;
        IntelligenceFabric.DiagnosticNavigationRequested += SelectPage;
        HardwareIntelligence.Synthetic = syntheticSettings is not null;
        ProcessCenter.Synthetic = syntheticSettings is not null;
        SystemIntelligence.Synthetic = syntheticSettings is not null;
        Guardian.Synthetic = syntheticSettings is not null;
        Guardian.CaseStore = _guardianCases;
        Guardian.Capture = SystemIntelligence.CaptureForGuardianAsync;
        Guardian.Timeline = () => SystemIntelligence.Engine.Timeline;
        Guardian.ProcessHistory = () => ProcessCenter.History;
        Guardian.ResourceHistory = () => SystemIntelligence.Engine.Resources;
        Guardian.Recordings = () => SystemIntelligence.Recordings;
        Guardian.Configuration = () => GuardianConfiguration.Capture(_model.Settings, SystemIntelligence.Engine.Rules,
            SystemIntelligence.GuardianPreferences, TaskCenterPreferences.Load());
        Guardian.ConfigurationAction = new(() => Dispatcher.Invoke(Guardian.Configuration),
            (data, token) => Dispatcher.InvokeAsync(async () =>
            {
                var settings = GuardianConfiguration.Merge(_model.Settings, data);
                settings.Save(); _model.Settings = settings;
                data.Views.Save();
                await SystemIntelligence.RestoreGuardianConfigurationAsync(data, token);
                var saved = GuardianConfiguration.Capture(CockpitSettings.Load(), data.Rules, data.Intelligence, TaskCenterPreferences.Load());
                if (GuardianConfiguration.Serialize(saved) != GuardianConfiguration.Serialize(data))
                    throw new IOException("Gespeicherte AETHER-Konfiguration stimmt nicht mit dem freigegebenen Inhalt überein.");
            }).Task.Unwrap());
        Guardian.Mark = SystemIntelligence.Engine.Add;
        ProcessCenter.TraceContext = identity => GuardianTraceProjection.ProcessContext(identity, Guardian.Artifacts);
        if (syntheticSettings is null) GuardianCore.TransactionPersisted += GuardianTransactionPersisted;
        SystemIntelligence.GuardianArtifacts = () => Guardian.Artifacts;
        SystemIntelligence.RefreshGuardian = Guardian.RefreshIndexAsync;
        SystemIntelligence.HardwareSnapshot = () => HardwareIntelligence.Snapshot;
        SystemIntelligence.ProcessHistory = () => ProcessCenter.History;
        SystemIntelligence.NotificationRequested += message => { _model.Footer = message; _desktop?.NotifyDiagnostics(message); };
        ProcessCenter.ActionObserved += result => SystemIntelligence.Engine.Mark(
            result.State == ProcessActionState.Exited ? "ProcessConfirmedEnd" : "ProcessAction",
            result.Identity + " / " + result.State, result.Message, DateTimeOffset.UtcNow, "process:" + result.Identity);
        SystemIntelligence.NavigationRequested += entity =>
        {
            if (entity.Kind == IntelligenceKind.Guardian)
            { SelectPage("Guardian"); Guardian.QuickAction(entity.Id); }
            else if (entity.Kind == IntelligenceKind.Process && entity.Id.StartsWith("process:", StringComparison.Ordinal))
            {
                SelectPage("Taskmanager");
                ProcessCenter.QuickAction("process-id:" + entity.Id[8..]);
            }
            else if (entity.Kind == IntelligenceKind.Event && entity.Fields.TryGetValue("channel", out var channel) &&
                long.TryParse(entity.Fields.GetValueOrDefault("recordId"), out var recordId))
            {
                SelectPage("Ereignisse");
                _ = EmbeddedEvents.NavigateToAsync(channel, recordId, entity.Metadata.Timestamp);
            }
            else if (entity.Kind == IntelligenceKind.Hardware && entity.Id.StartsWith("hardware:", StringComparison.Ordinal) &&
                HardwareIntelligence.SelectExisting(entity.Id[9..])) SelectPage("HardwareIntelligence");
            else if (entity.Kind == IntelligenceKind.Service)
            { SelectPage("Superadmin"); Workbench.SelectArea("services"); }
            else _model.Footer = "Quelle und genaue Identität stehen im Intelligence-Inspektor; keine heuristische Navigation.";
        };
        ProcessCenter.HardwareSnapshot = () => HardwareIntelligence.Snapshot;
        HardwareIntelligence.ProcessLinksRequested += component =>
        {
            SelectPage("Taskmanager");
            ProcessCenter.Reverse(component);
        };
        ProcessCenter.AttachDashboard(DashboardProcesses);
        ProcessCenter.RefreshRequested += () =>
        {
            if (_processRefresh.CurrentCount == 0) _processRefresh.Release();
            _model.Footer = "Prozessaktion abgeschlossen; gemeinsame Erfassung zur Aktualisierung angefordert.";
        };
        InitializeNavigation();
        _displayPulse = new DisplayPulse(Dispatcher, _model, day => DisplayTime.Apply(this, day));
        _managerReporting = new ManagerReportingService(status =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_closing)
                        _model.Footer = status;
                });
        });
        _maintenanceServiceClient = new AetherMaintenanceServiceClient(_integrityVerifier);
        _backgroundDiagnostics = new BackgroundDiagnosticMonitor(message =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() =>
                {
                    if (_closing) return;
                    _model.Footer = message;
                    _desktop?.NotifyDiagnostics(message);
                });
        }, status =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_closing) _model.Footer = status;
                });
        });
        _guardianWatcher = new GuardianWatchService(_guardianCases, ReadGuardianPauseState,
            ObserveGuardianAsync, message =>
            {
                if (!Dispatcher.HasShutdownStarted)
                    Dispatcher.BeginInvoke(() => GuardianStatusChanged(message));
            }, ExecuteGuardianRecoveryAsync, (incident, token) =>
                Dispatcher.InvokeAsync(() => IntelligenceFabric.SummarizeGuardianCaseAsync(incident, token))
                    .Task.Unwrap(),
            (incident, token) => _managerReporting.QueueHealthCaseAsync(incident, token),
            RecordGuardianWatchEventAsync, _auditTrail);
        Guardian.ApproveRecovery = (incidentId, token) =>
            _guardianWatcher.ApproveRecoveryAsync(incidentId, token);
        Guardian.ReadMaintenanceServiceHealth = _maintenanceServiceClient.ReadHealthAsync;
        _performanceMode = new PerformanceModeService(() => _model.Settings, PerformanceModeChanged);
        DataContext = _model;
        var productVersion = FileVersionInfo.GetVersionInfo(typeof(MainWindow).Assembly.Location).ProductVersion;
        BuildVersion.Text = $"AETHER {productVersion?.Split('+')[0] ?? "Version nicht verfügbar"} / Windows x64";
        if (SkinCatalog.IsModern) NeonDesignTagline.Visibility = Visibility.Collapsed;
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CockpitModel.CleanupFilter))
                Dispatcher.BeginInvoke(UpdateCleanupSelection);
            if (e.PropertyName == nameof(CockpitModel.Settings))
            {
                _backgroundDiagnostics.Configure(_model.Settings.BackgroundDiagnosticsEnabled);
                _guardianWatcher.Configure(_model.Settings);
            }
        };
        // Startpunkt des Navigationsverlaufs; spaetere Events deduplizieren sich selbst.
        _trail.Visit("Cockpit");
        RefreshHelp();
        Operations.CleanerRequested += (_, _) => SelectPage("Cleaner");
        Operations.PageContextChanged += (_, context) =>
        {
            if (Pages.SelectedItem is not TabItem { Tag: "Operations" }) return;
            PageTitle.Text = context;
            Title = $"AETHER | {context} | Olaf Weins";
            NavTrail.Text = $"WARTUNG  \u25B8  {context.ToUpperInvariant()}";
        };
        Operations.EscalationRequested += (_, incident) =>
            _ = _managerReporting.QueueHealthCaseAsync(incident, _stop.Token);
        Operations.RestartRequested += async (_, _) =>
        {
            Guardian.ShowRestartRecommendation(
                "AETHER hat nach der Windows-Prüfung einen Neustart als möglichen letzten Schritt empfohlen. " +
                "Keine automatische Neustartaktion wurde ausgeführt.");
            var decision = new AssistantRestartWindow(
                "AETHER empfiehlt aufgrund des geprüften Windows-Zustands einen Neustart. " +
                "Speichern Sie zuerst alle offenen Dokumente und schließen Sie wichtige Anwendungen.")
            {
                Owner = this
            };
            decision.ShowDialog();
            if (decision.Decision == AssistantRestartDecision.CloseAssistant)
            {
                SelectPage("Cockpit");
                return;
            }
            var restartState = _restartCoordinator.Evaluate(_systemWatch.Current);
            if (restartState.Need != AetherRestartNeed.Required)
                restartState = new(AetherRestartNeed.Required,
                    ["Explizite Neustartanforderung des Benutzers aus dem Wartungsbereich."],
                    DateTimeOffset.UtcNow);
            var localApproval = new AetherApprovalContext(AetherApprovalSource.LocalUser,
                ElevationGranted: false, AutomaticRepairEnabled: false, ServerRequested: false);
            if (decision.Decision == AssistantRestartDecision.Later)
            {
                await _restartCoordinator.RequestRestartAsync(restartState, AetherRestartChoice.Later,
                    localApproval, _auditTrail, _stop.Token);
                return;
            }
            bool scheduled;
            try
            {
                scheduled = await _restartCoordinator.RequestRestartAsync(restartState,
                    AetherRestartChoice.RestartNow, localApproval, _auditTrail, _stop.Token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                InvalidOperationException or Win32Exception or TimeoutException)
            {
                ReportError("Assistent / Neustart", ex);
                MessageBox.Show(this, "Der Neustartauftrag konnte nicht bestätigt werden. " +
                    "Prüfen Sie den Windows-Neustartstatus, bevor Sie erneut handeln.",
                    "Neustartstatus unbestätigt", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!scheduled)
            {
                _model.Footer = "Neustartfreigabe abgelehnt oder UAC abgebrochen; Windows bleibt unverändert.";
                return;
            }
            try
            {
                var marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AetherCockpit", "assistant-restart-pending.json");
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                await File.WriteAllTextAsync(marker,
                    System.Text.Json.JsonSerializer.Serialize(new { Schema = 1, RequestedAt = DateTimeOffset.UtcNow,
                        Assistant = "windows-slow" }), CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                InvalidOperationException or System.Text.Json.JsonException)
            {
                ReportError("Assistent / Neustartmarker", ex);
                MessageBox.Show(this, "Der Neustart ist bereits geplant, aber der lokale Marker konnte " +
                    "nicht gespeichert werden.", "Neustartmarker nicht gespeichert",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        using var identity = WindowsIdentity.GetCurrent();
        _model.AccessStatus = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            ? "Zugriff / Administratorrechte" : "Zugriff / Standardbenutzer";
        try
        {
            _model.Settings = syntheticSettings ?? CockpitSettings.Load();
            var optionalWarnings = _model.Settings.OptionalFileWarnings();
            if (optionalWarnings.Count > 0)
            {
                _configurationIssue = string.Join("\n", optionalWarnings);
                _model.Footer = _configurationIssue;
            }
            if (syntheticSettings is null) LoadCacheTargets(0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            _configurationIssue = ex.Message;
            ReportError("Einstellungen/Cache-Katalog", ex);
            MessageBox.Show(this, ex.Message, DesktopUiText.Get("Main.ConfigurationUnreadable"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Loaded += (_, _) =>
        {
            if (syntheticSettings is not null) return;
            _astPulse.Tick += (_, _) => AetherAriaIntegration.Current.Poll(ReadAstSnapshot);
            AetherAriaIntegration.Current.Poll(ReadAstSnapshot);
            _astPulse.Start();
            _displayPulse.Start();
            StartBackgroundServices();
            _presenceTierTask = ReadPresenceTierAsync(_stop.Token);
        };
        IsVisibleChanged += (_, _) => { if (syntheticSettings is null && IsVisible && IsLoaded) _displayPulse.Start(); else _displayPulse.Stop(); };
        if (syntheticSettings is not null)
        {
            _allowClose = true;
            Operations.Shutdown();
            foreach (var board in SyntheticDescendants(this).OfType<Controls.HardwareBoardView>()) board.Shutdown();
        }
        Closed += (_, _) => { _astPulse.Stop(); _displayPulse.Dispose(); };
        Closing += OnClosing;
    }

    private object ReadAstSnapshot(string capability) => capability switch
    {
        "health.read" => new { status = _model.SystemHealthPresenceStatus, capturedAt = DateTimeOffset.UtcNow },
        "system.read" => new { status = _model.SystemHealthPresenceStatus, performance = _model.PerformanceBarStatus },
        "guardian.read" => new { status = _model.GuardianBarStatus },
        "intelligence.read" => new
        {
            status = _model.PresenceSemanticStatus,
            localModelControlAvailable = _model.CanStartNemotron || _model.CanStopNemotron
        },
        "capabilities.read" => new
        {
            version = FileVersionInfo.GetVersionInfo(typeof(MainWindow).Assembly.Location).ProductVersion?.Split('+')[0],
            capabilities = AetherAriaProtocol.Capabilities, readOnly = true, localOnly = true
        },
        _ => throw new InvalidDataException("AST-Lesefaehigkeit nicht freigegeben.")
    };

    private static IEnumerable<DependencyObject> SyntheticDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in SyntheticDescendants(child)) yield return descendant;
        }
    }

    internal void StartBackgroundServices()
    {
        if (_monitoringStarted) return;
        _monitoringStarted = true;
        SystemIntelligence.EnsureInitialized();
        _samplingTask = SampleLoopAsync();
        _probeTask = ProbeLoopAsync();
        _eventTask = EventLoopAsync();
        _boardFeedTask = BoardLiveFeed.ServeAsync(_model, Dispatcher, _stop.Token);
        _managerReporting.Configure(_model.Settings);
        _managerReportingTask = _managerReporting.RunAsync(_stop.Token);
        _systemWatchTask = _systemWatch.RunAsync(_stop.Token);
        _backgroundDiagnostics.Configure(_model.Settings.BackgroundDiagnosticsEnabled);
        _backgroundDiagnosticsTask = _backgroundDiagnostics.RunAsync(_stop.Token);
        _guardianWatcher.Configure(_model.Settings);
        _guardianWatchTask = _guardianWatcher.RunSupervisedAsync(_stop.Token);
    }

    internal bool ManagerDeviceTokenAvailable => _managerReporting.HasDeviceToken;

    internal Task<EnrollmentResult> EnrollManagerAsync(string serverUrl, string code, CancellationToken cancellationToken) =>
        _managerReporting.EnrollAsync(serverUrl, code, cancellationToken);
    internal Task<ManagerConnectionProbeResult> ProbeManagerEnrollmentAsync(
        string serverUrl, CancellationToken cancellationToken) =>
        _managerReporting.ProbeEnrollmentAsync(serverUrl, cancellationToken);
    internal Task<bool> ProbeManagerEndpointAsync(string serverUrl, CancellationToken cancellationToken) =>
        _managerReporting.ProbePublicEndpointAsync(serverUrl, cancellationToken);
    internal Task DisconnectManagerAsync(CancellationToken cancellationToken) =>
        _managerReporting.DisconnectAsync(cancellationToken);

    internal void UpdateManagerReportingSettings(CockpitSettings settings)
    {
        _model.Settings = settings;
        _managerReporting.Configure(settings);
    }

    private void GuardianStatusChanged(string message)
    {
        if (_closing) return;
        _model.GuardianBarStatus = message;
        Guardian.SetWatcherStatus(message);
        if (_guardianCaseRefreshTask.IsCompleted)
            _guardianCaseRefreshTask = RefreshGuardianCaseDashboardAsync();
    }

    private async Task RecordGuardianWatchEventAsync(string kind, string detail, CancellationToken token)
    {
        try
        {
            await _systemWatch.RecordEventAsync(AetherHealthHistoryKind.StateChanged,
                "windows.power-mode", kind + ": " + detail,
                AetherHealthClassification.Information, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Text.Json.JsonException)
        {
            Trace.TraceError("Windows Power-Event konnte nicht in Health-History gespeichert werden: {0}", ex);
        }
    }

    private void PerformanceModeChanged(AetherPerformanceState state)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing) return;
            _model.Footer = state.Active
                ? "Leistungsmodus aktiv – AETHER arbeitet mit reduziertem Ressourcenbedarf. " + state.Reason
                : "Leistungsmodus beendet – AETHER nimmt Hintergrundarbeit gestuft wieder auf.";
            _model.PerformanceBarStatus = state.Active ? "Aktiv · reduzierte AETHER-Last" : "Normalmodus";
            if (state.Active && _model.Settings.PerformanceReduceAnimations)
            {
                _motionBeforePerformance ??= _model.MotionEnabled;
                _model.MotionEnabled = false;
            }
            else if (_motionBeforePerformance is { } previous)
            {
                _model.MotionEnabled = previous;
                _motionBeforePerformance = null;
            }
            _guardianWatcher.Configure(_model.Settings);
            AetherWorkScheduler.Shared.SetPerformanceMode(state.Active);
            _managerReporting.SetPerformanceMode(state.Active);
            _backgroundDiagnostics.Configure(!state.Active && _model.Settings.BackgroundDiagnosticsEnabled);
            if (state.Active && _model.Settings.PerformancePauseLocalAi)
                _ = IntelligenceFabric.ApplyPerformanceModeAsync(true, _stop.Token);
        });
    }

    private async Task RefreshGuardianCaseDashboardAsync()
    {
        try { await Guardian.RefreshCaseDashboardAsync(_stop.Token); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            Trace.TraceError("Guardian-Fallübersicht konnte nicht aktualisiert werden: {0}", ex);
            if (!_closing)
                Guardian.SetWatcherStatus("Guardian-Fallübersicht konnte nicht geladen werden: " + ex.GetType().Name);
        }
    }

    private GuardianWatchPauseSnapshot ReadGuardianPauseState()
    {
        var sample = Volatile.Read(ref _lastLiveSample);
        var fresh = sample is not null && DateTimeOffset.UtcNow - sample.Timestamp <= TimeSpan.FromSeconds(15);
        return GuardianWatchService.ReadWindowsPauseState(sample?.CpuPercent, sample?.MemoryPercent,
            fresh, IntelligenceFabric.IsBusy, suspended: false);
    }

    private async Task<IReadOnlyList<GuardianFindingObservation>> ObserveGuardianAsync(CancellationToken token)
    {
        var saverReport = ScreensaverPerformanceJournal.Read();
        var saverReportKey = saverReport is null ? null : saverReport.Id + ":" + saverReport.Resolved;
        if (saverReport is not null && saverReportKey != _lastSaverPerformanceReportId)
        {
            _lastSaverPerformanceReportId = saverReportKey;
            if (!saverReport.Resolved)
                _ = await _guardianCases.RecordFindingAsync(new GuardianFindingObservation(
                    "screensaver:render-budget", saverReport.Id, saverReport.ObservedAt,
                    GuardianCaseSeverity.Medium, ["AETHER Bildschirmschoner"],
                    $"AETHER-Vollbild überschritt sein gemessenes Framebudget ({saverReport.P99Ms:0.0} ms p99).",
                    [new GuardianCaseEvidence(saverReport.ObservedAt, "AETHER Bildschirmschoner",
                        "Nur das eigene Bildschirmschoner-Profil wurde reduziert.",
                        new Dictionary<string, string>
                        {
                            ["previousQuality"] = saverReport.PreviousQuality,
                            ["quality"] = saverReport.Quality,
                            ["fps"] = saverReport.Fps.ToString("0.0", CultureInfo.InvariantCulture),
                            ["p95Ms"] = saverReport.P95Ms.ToString("0.0", CultureInfo.InvariantCulture),
                            ["p99Ms"] = saverReport.P99Ms.ToString("0.0", CultureInfo.InvariantCulture),
                            ["privateBytes"] = saverReport.PrivateBytes.ToString(CultureInfo.InvariantCulture),
                            ["renderTier"] = saverReport.RenderTier.ToString(CultureInfo.InvariantCulture)
                        })],
                    "Lokale Framebudget-Verletzung.", 0.9), token);
            else
                await _guardianCases.CloseRecoveredCasesAsync("screensaver:render-budget",
                    DateTimeOffset.UtcNow, "AETHER-Bildschirmschoner wieder im Framebudget.",
                    saverReport.Effect, token);
        }
        var runtime = await Dispatcher.InvokeAsync(() => IntelligenceFabric.InspectOwnedPhiRuntimeAsync(token))
            .Task.Unwrap().ConfigureAwait(false);
        var observations = new List<GuardianFindingObservation>();
        if (runtime is not null && !(runtime.ProcessRunning && runtime.LeaseMatches &&
            runtime.ListenerMatches && runtime.StoreVerified))
        {
        var now = DateTimeOffset.UtcNow;
        var occurrence = $"{runtime.ProcessId}:{runtime.StartedAt?.UtcTicks ?? 0}:{runtime.Issue ?? "runtime-unverified"}";
        var summary = runtime.ProcessRunning
            ? "AETHER-Phi-Runtime läuft, aber Lease, Store oder Loopback-Prozesszuordnung ist nicht vollständig bestätigt."
            : "Die nachweislich AETHER-eigene Phi-Runtime ist beendet.";
        var evidence = new GuardianCaseEvidence(now, "AETHER Runtime Lease",
            "Runtimebesitz, Prozess, Loopback-Port und Modellstore wurden geprüft.",
            new Dictionary<string, string>
            {
                ["processId"] = runtime.ProcessId.ToString(CultureInfo.InvariantCulture),
                ["processRunning"] = runtime.ProcessRunning.ToString(),
                ["leaseMatches"] = runtime.LeaseMatches.ToString(),
                ["listenerMatches"] = runtime.ListenerMatches.ToString(),
                ["storeVerified"] = runtime.StoreVerified.ToString(),
                ["portOccupied"] = runtime.PortOccupied.ToString(),
                ["endpoint"] = runtime.Endpoint.ToString(),
                ["issue"] = runtime.Issue ?? "nicht verfügbar"
            });
            observations.Add(new GuardianFindingObservation("aether-runtime:phi4-mini:3.8b", occurrence, now,
                GuardianCaseSeverity.High, ["AETHER Ollama", "Phi"], summary, [evidence],
                runtime.Issue, runtime.LeaseMatches ? 0.95 : 0.25));
        }

        var maintenanceHealth = await _maintenanceServiceClient.ReadHealthAsync(token)
            .ConfigureAwait(false);
        if (maintenanceHealth.Installed &&
            maintenanceHealth.Status == AetherMaintenanceServiceStatus.Degraded)
        {
            var observedAt = maintenanceHealth.CheckedAtUtc;
            observations.Add(new GuardianFindingObservation(
                "aether-maintenance-service:worker",
                "maintenance-worker:" + (maintenanceHealth.RuntimeState ?? "unavailable") + ":" +
                    (maintenanceHealth.ErrorCode ?? "unknown"),
                observedAt, GuardianCaseSeverity.Medium,
                ["AETHER Maintenance Service"],
                "Der AETHER-Wartungsdienst ist erreichbar, aber sein eigener isolierter Runtime-Worker ist nicht gesund.",
                [new GuardianCaseEvidence(observedAt, "AETHER Maintenance Service",
                    maintenanceHealth.Summary,
                    new Dictionary<string, string>
                    {
                        ["serviceStatus"] = maintenanceHealth.Status.ToString(),
                        ["runtimeState"] = maintenanceHealth.RuntimeState ?? "unknown",
                        ["errorCode"] = maintenanceHealth.ErrorCode ?? "none",
                        ["protocolVersion"] = maintenanceHealth.ProtocolVersion?.ToString(
                            CultureInfo.InvariantCulture) ?? "unknown"
                    })], maintenanceHealth.ErrorCode, 0.9));
        }
        else if (maintenanceHealth.Installed &&
                 maintenanceHealth.Status == AetherMaintenanceServiceStatus.Healthy)
        {
            await _guardianCases.CloseRecoveredCasesAsync("aether-maintenance-service:worker",
                maintenanceHealth.CheckedAtUtc, "Der isolierte AETHER-Wartungsdienst-Worker ist wieder gesund.",
                "Guardian hat den typisierten Maintenance-Service-IPC verwendet und den Health-Postcondition erneut geprüft.",
                token).ConfigureAwait(false);
        }

        var timestamp = DateTimeOffset.UtcNow;
        var allowDeepGuardianProbe = !_performanceMode.State.Active ||
            !_model.Settings.PerformancePauseGuardianDeep;
        if (allowDeepGuardianProbe &&
            timestamp - _lastGuardianNetworkProbeAt >= GuardianWatchService.DeepProbeInterval)
        {
            var settings = _model.Settings;
            var targetHost = settings.ManagerClientMode && settings.ManagerReportingEnabled &&
                Uri.TryCreate(settings.ManagerServerUrl, UriKind.Absolute, out var serverUri)
                ? serverUri.Host : null;
            var history = await _guardianCases.ReadNetworkHistoryAsync(token).ConfigureAwait(false);
            var previous = history.LastOrDefault(sample => sample.AdapterId is not null && sample.Gateway is not null);
            var baseline = previous is null ? null :
                GuardianNetworkQualityCore.CreateBaselineFromHistory(history, previous.AdapterId!, previous.Gateway!);
            _lastGuardianNetwork = await _guardianNetwork.MeasureAsync(
                new(TimeSpan.FromSeconds(2), null, targetHost), baseline, token).ConfigureAwait(false);
            _lastGuardianNetworkProbeAt = _lastGuardianNetwork.Timestamp;
            var point = ToNetworkHistoryPoint(_lastGuardianNetwork);
            await _guardianCases.RecordNetworkSampleAsync(point, token).ConfigureAwait(false);
            var snapshot = _lastGuardianNetwork;
            if (snapshot.FaultDomain is not (GuardianNetworkFaultDomain.Healthy or GuardianNetworkFaultDomain.Unknown))
            {
                var adapterId = snapshot.SelectedAdapterId ?? "unknown-adapter";
                var gateway = snapshot.Adapters.FirstOrDefault(adapter => adapter.Id == snapshot.SelectedAdapterId)
                    ?.Gateway?.ToString() ?? "unknown-gateway";
                var key = $"network:{adapterId}:{gateway}:{snapshot.FaultDomain}";
                observations.Add(new GuardianFindingObservation(key, "ongoing-network-degradation",
                    snapshot.Timestamp,
                    snapshot.FaultDomain is GuardianNetworkFaultDomain.Adapter or GuardianNetworkFaultDomain.Gateway or
                        GuardianNetworkFaultDomain.Internet ? GuardianCaseSeverity.High : GuardianCaseSeverity.Medium,
                    ["Netzwerk", adapterId], snapshot.Assessment,
                    [NetworkEvidence(snapshot)], "Netzwerkfehlerdomäne " + snapshot.FaultDomain, 0.8));
            }
            else if (snapshot.FaultDomain == GuardianNetworkFaultDomain.Healthy &&
                snapshot.SelectedAdapterId is { } selectedAdapter &&
                snapshot.Adapters.FirstOrDefault(adapter => adapter.Id == selectedAdapter)?.Gateway is { } gatewayAddress)
            {
                await _guardianCases.CloseRecoveredCasesAsync($"network:{selectedAdapter}:{gatewayAddress}:",
                    snapshot.Timestamp, "Standardproben wieder verfügbar.",
                    "Gateway, DNS und externe Zielprobe sind wieder erreichbar; Guardian änderte keine Netzwerkeinstellungen.",
                    token).ConfigureAwait(false);
            }
        }

        if (allowDeepGuardianProbe &&
            timestamp - _lastGuardianHealthProbeAt >= GuardianWatchService.DeepProbeInterval)
        {
            await ObserveGuardianHealthAsync(timestamp, token).ConfigureAwait(false);
            _lastGuardianHealthProbeAt = timestamp;
        }

        var managerSettings = _model.Settings;
        if (managerSettings.ManagerClientMode && managerSettings.ManagerReportingEnabled &&
            timestamp - _lastManagerServerProbeAt >= TimeSpan.FromMinutes(5))
        {
            _lastManagerServerProbeAt = timestamp;
            var network = _lastGuardianNetwork;
            var localNetworkHealthy = network is not null &&
                timestamp - network.Timestamp <= GuardianWatchService.DeepProbeInterval &&
                network.GatewayPing.Succeeded && network.ExternalDns.Succeeded && network.ExternalPing.Succeeded &&
                network.FaultDomain is GuardianNetworkFaultDomain.Healthy or GuardianNetworkFaultDomain.TargetOnly;
            if (localNetworkHealthy)
            {
                var serverConnection = await _managerReporting.ProbeAsync(token).ConfigureAwait(false);
                await _systemWatch.PublishAsync(
                    [AetherConnectivityMapper.ToHealth(serverConnection,
                        "connectivity.server", "AETHER Server")], token).ConfigureAwait(false);
                if (serverConnection.State == AetherConnectorState.Offline && network is not null)
                {
                    _managerOutageStartedAt ??= serverConnection.CheckedAt;
                    var evidence = NetworkEvidence(network) with
                    {
                        Source = "AETHER Manager HTTP",
                        Summary = serverConnection.Detail,
                        Values = new Dictionary<string, string>(NetworkEvidence(network).Values)
                        {
                            ["serverHost"] = Uri.TryCreate(managerSettings.ManagerServerUrl, UriKind.Absolute, out var uri)
                                ? uri.Host : "unavailable",
                            ["serverFailure"] = "true"
                        }
                    };
                    observations.Add(new GuardianFindingObservation("aether-server:manager",
                        "manager-outage:" + _managerOutageStartedAt.Value.UtcTicks.ToString(CultureInfo.InvariantCulture),
                        serverConnection.CheckedAt, GuardianCaseSeverity.High, ["AETHER Manager", "HTTPS-Verbindung"],
                        "Lokales Netzwerk, Gateway, DNS und Internet sind verfügbar; nur der konfigurierte AETHER-Manager antwortet nicht.",
                        [evidence], serverConnection.Detail, 0.95));
                }
                else if (serverConnection.State == AetherConnectorState.Connected)
                {
                    _managerOutageStartedAt = null;
                    await _guardianCases.CloseRecoveredCasesAsync("aether-server:manager",
                        serverConnection.CheckedAt, "AETHER-Manager antwortet wieder.",
                        "Authentifizierter Gerätestatus erfolgreich; keine Windows- oder Netzwerkeinstellungen verändert.",
                        token).ConfigureAwait(false);
                }
            }
        }
        await _systemWatch.PublishAsync(AetherSystemHealthMapper.FromGuardianObservations(observations),
            token).ConfigureAwait(false);
        return observations;
    }

    private async Task ObserveGuardianHealthAsync(DateTimeOffset observedAt, CancellationToken token)
    {
        var boot = await GuardianBootState.ReadAsync(token).ConfigureAwait(false);
        var source = await Dispatcher.InvokeAsync(() => new GuardianHealthInput(
            boot,
            SystemIntelligence.Engine.Resources.TakeLast(120).ToArray(),
            ProcessCenter.History.Rows.Values.ToArray(),
            SystemIntelligence.Engine.Timeline.TakeLast(IntelligenceModel.MaximumTimeline).ToArray()))
            .Task.ConfigureAwait(false);
        var assessment = GuardianHealth.Assess(source,
            new GuardianRestartEligibility(null, null, null, null, null, null, null));
        foreach (var finding in assessment.Findings)
        {
            var correlationKey = "health:" + finding.Area;
            if (finding.State == GuardianHealthState.Unknown)
                continue;
            if (finding.State != GuardianHealthState.Degraded)
            {
                await _guardianCases.CloseRecoveredCasesAsync(correlationKey, observedAt,
                    "Die aktuelle Langzeitprobe bestätigt diese Auffälligkeit nicht mehr.",
                    finding.Summary, token).ConfigureAwait(false);
                continue;
            }

            var occurrence = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(finding.Area + "|" + finding.Summary + "|" +
                    string.Join("|", finding.Evidence))))[..24];
            var evidence = new GuardianCaseEvidence(observedAt, "Guardian Langzeitprobe",
                finding.Summary, new Dictionary<string, string>
                {
                    ["area"] = finding.Area.ToString(),
                    ["state"] = finding.State.ToString(),
                    ["uptime"] = assessment.Uptime.ToString("c", CultureInfo.InvariantCulture),
                    ["lastKernelStart"] = assessment.LastKernelStart?.ToString("O", CultureInfo.InvariantCulture) ?? "unbekannt",
                    ["restartPending"] = assessment.RestartPending?.ToString() ?? "unbekannt",
                    ["technicalEvidence"] = string.Join("; ", finding.Evidence.Take(16))
                });
            await _guardianCases.RecordFindingAsync(new GuardianFindingObservation(correlationKey,
                occurrence, observedAt, finding.Area is GuardianHealthArea.Applications or GuardianHealthArea.Events
                    ? GuardianCaseSeverity.High : GuardianCaseSeverity.Medium,
                ["Windows", finding.Area.ToString()], finding.Summary, [evidence],
                "Guardian korreliert lokale Befunde; eine Ursache ist damit nicht bewiesen.", null), token)
                .ConfigureAwait(false);
        }

        const string restartKey = "health:restart-recommendation";
        if (assessment.RestartCandidate)
        {
            var summary = "Mehrere unabhängige Langzeitbefunde und die Betriebszeit rechtfertigen eine manuelle Neustartprüfung.";
            var decision = "Benutzerentscheidung erforderlich: Jetzt neu starten, später erinnern, heute Nacht erinnern oder bis zum nächsten Problem zurückstellen. Vorher Update, Installation, Sicherung, Präsentation, Spiel, kritische Arbeit und lange Berechnung ausschließen. Guardian startet Windows niemals selbst.";
            var evidence = new GuardianCaseEvidence(observedAt, "Guardian Neustartprüfung",
                string.Join("; ", assessment.RestartReasons.Take(16)),
                new Dictionary<string, string>
                {
                    ["uptime"] = assessment.Uptime.ToString("c", CultureInfo.InvariantCulture),
                    ["restartPending"] = assessment.RestartPending?.ToString() ?? "unbekannt",
                    ["recommendation"] = assessment.RestartRecommendation.ToString()
                });
            var incident = await _guardianCases.RecordFindingAsync(new GuardianFindingObservation(restartKey,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes(string.Join("|", assessment.RestartReasons))))[..24],
                observedAt, GuardianCaseSeverity.Medium, ["Windows", "Neustart"],
                summary, [evidence], null, null), token).ConfigureAwait(false);
            await _guardianCases.SetStateAsync(incident.Id, GuardianCaseState.ApprovalRequired,
                decision, null, "Keine Neustartaktion ausgeführt.", observedAt, token).ConfigureAwait(false);
        }
        else
        {
            var restartInputs = assessment.Findings.Where(finding => finding.Area is
                GuardianHealthArea.Memory or GuardianHealthArea.Applications or GuardianHealthArea.Events or
                GuardianHealthArea.UpdatesRestart).ToArray();
            if (restartInputs.All(finding => finding.State != GuardianHealthState.Unknown))
                await _guardianCases.CloseRecoveredCasesAsync(restartKey, observedAt,
                    "Mehrere unabhängige Neustartsignale liegen aktuell nicht mehr gemeinsam vor.",
                    "Guardian hat keinen Neustart ausgeführt.", token).ConfigureAwait(false);
        }
    }

    private async Task<GuardianRecoveryExecution> ExecuteGuardianRecoveryAsync(GuardianActionId action,
        GuardianCase incident, GuardianFindingObservation observation, CancellationToken token)
    {
        switch (action)
        {
            case GuardianActionId.RestartAetherRuntime:
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(90));
                if (observation.CorrelationKey == "aether-maintenance-service:worker")
                {
                    var correlationId = GuardianMaintenanceCorrelationId(incident.Id);
                    var result = await _maintenanceServiceClient.RecoverOwnedRuntimeAsync(
                        correlationId,
                        approvalRequired: incident.State == GuardianCaseState.ApprovalRequired,
                        approvalGranted: incident.State == GuardianCaseState.ApprovalRequired,
                        token: deadline.Token).ConfigureAwait(false);
                    return await RecordGuardianRecoveryAsync(action, new(
                        result.Status == AetherMaintenanceServiceStatus.Healthy,
                        $"Wartungsdienst-Worker: {result.Status}; Ergebnis {result.Result?.ToString() ?? "unbekannt"}.",
                        $"Anfrage {result.RequestId:N}, Korrelation {result.CorrelationId:N}; " +
                        $"Audit {result.AuditHash ?? "nicht verfügbar"}; " +
                        $"unabhängiger Health-Status {(result.Status == AetherMaintenanceServiceStatus.Healthy ? "bestätigt" : "nicht bestätigt")}.",
                        result.Status == AetherMaintenanceServiceStatus.Healthy
                            ? null : "Wartungsdienststatus prüfen; bei Wiederholung an Benutzer eskalieren."),
                        token).ConfigureAwait(false);
                }
                var recovery = await Dispatcher.InvokeAsync(() =>
                    IntelligenceFabric.RecoverOwnedPhiRuntimeAsync(deadline.Token)).Task.Unwrap()
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
                return await RecordGuardianRecoveryAsync(action, new(true,
                    $"AETHER-Prozess {recovery.ProcessId} gestartet; Phi {recovery.ModelId} / {recovery.ModelDigest} bereit.",
                    $"Loopback-API {recovery.ApiVersion}, Runtime-Lease, Store-Digest und Phi-Residentstatus geprüft.",
                    null), token).ConfigureAwait(false);
            }
            case GuardianActionId.ReconnectAetherServer:
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var recovery = await _managerReporting.ReconnectAetherServerAsync(deadline.Token).ConfigureAwait(false);
                return await RecordGuardianRecoveryAsync(action, new(recovery.Connected, recovery.Detail,
                    recovery.Connected ? "Authentifizierter AETHER-Gerätestatus erfolgreich." :
                        "AETHER-Serverstatus nicht freigegeben oder nicht erreichbar.",
                    recovery.Connected ? null : "AETHER-Serverstatus prüfen; bei Wiederholung an Benutzer eskalieren."),
                    token).ConfigureAwait(false);
            }
            default:
                throw new InvalidOperationException("Guardian-Aktion ist nicht für automatische Ausführung freigegeben.");
        }
    }

    private static Guid GuardianMaintenanceCorrelationId(string incidentId)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(incidentId));
        return new Guid(digest.AsSpan(0, 16));
    }

    private async Task<GuardianRecoveryExecution> RecordGuardianRecoveryAsync(
        GuardianActionId action, GuardianRecoveryExecution execution, CancellationToken token)
    {
        if (execution.Succeeded)
        {
            try
            {
                await _systemWatch.RecordEventAsync(AetherHealthHistoryKind.AutomaticRepair,
                    "guardian." + action, "Freigegebene AETHER-Wiederherstellung erfolgreich.",
                    AetherHealthClassification.Healthy, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                System.Text.Json.JsonException)
            {
                Trace.TraceError("Guardian-Recovery-History konnte nicht gespeichert werden: {0}", ex);
            }
        }
        return execution;
    }

    private static GuardianNetworkHistoryPoint ToNetworkHistoryPoint(GuardianNetworkQualitySnapshot snapshot)
    {
        var adapter = snapshot.Adapters.FirstOrDefault(item => item.Id == snapshot.SelectedAdapterId);
        return new(snapshot.Timestamp, snapshot.SelectedAdapterId, adapter?.Gateway?.ToString(), adapter?.IsVpn,
            snapshot.AdapterAvailability, snapshot.GatewayPing.Availability, snapshot.GatewayPing.Milliseconds,
            snapshot.ExternalDns.Availability, snapshot.ExternalDns.Milliseconds,
            snapshot.ExternalPing.Availability, snapshot.ExternalPing.Milliseconds,
            snapshot.TargetDns?.Availability ?? GuardianNetworkAvailability.Skipped,
            snapshot.TargetDns?.Milliseconds, snapshot.TargetPing?.Availability ?? GuardianNetworkAvailability.Skipped,
            snapshot.TargetPing?.Milliseconds, snapshot.LocalTraffic.Availability,
            snapshot.LocalTraffic.MegabitsPerSecond, snapshot.FaultDomain, snapshot.Assessment);
    }

    private static GuardianCaseEvidence NetworkEvidence(GuardianNetworkQualitySnapshot snapshot)
    {
        var adapter = snapshot.Adapters.FirstOrDefault(item => item.Id == snapshot.SelectedAdapterId);
        var values = new Dictionary<string, string>
        {
            ["adapterId"] = snapshot.SelectedAdapterId ?? "unavailable",
            ["gateway"] = adapter?.Gateway?.ToString() ?? "unavailable",
            ["adapterState"] = snapshot.AdapterAvailability.ToString(),
            ["gatewayState"] = snapshot.GatewayPing.Availability.ToString(),
            ["gatewayMs"] = snapshot.GatewayPing.Milliseconds?.ToString("R", CultureInfo.InvariantCulture) ?? "unavailable",
            ["dnsState"] = snapshot.ExternalDns.Availability.ToString(),
            ["dnsMs"] = snapshot.ExternalDns.Milliseconds?.ToString("R", CultureInfo.InvariantCulture) ?? "unavailable",
            ["internetState"] = snapshot.ExternalPing.Availability.ToString(),
            ["internetMs"] = snapshot.ExternalPing.Milliseconds?.ToString("R", CultureInfo.InvariantCulture) ?? "unavailable",
            ["targetState"] = snapshot.TargetPing?.Availability.ToString() ?? "not-probed",
            ["targetMs"] = snapshot.TargetPing?.Milliseconds?.ToString("R", CultureInfo.InvariantCulture) ?? "unavailable",
            ["trafficState"] = snapshot.LocalTraffic.Availability.ToString(),
            ["trafficMbps"] = snapshot.LocalTraffic.MegabitsPerSecond?.ToString("R", CultureInfo.InvariantCulture) ?? "unavailable",
            ["faultDomain"] = snapshot.FaultDomain.ToString()
        };
        return new(snapshot.Timestamp, "Guardian network probes", snapshot.Assessment, values);
    }

    internal void InitializeDesktop(bool logon)
    {
        _desktop = new DesktopController(this, _model, SaveDesktopSettings, RequestExit,
            () => Operations.OpenWindowsAssistants(), TogglePerformanceMode);
        if (logon) _desktop.StartLogonCapture();
    }

    internal void OpenDesktopSettings() => _desktop?.OpenSettings();
    private void DisplaySettingsClicked(object sender, RoutedEventArgs e) => OpenDesktopSettings();
    internal void OpenNetworkMonitor() => _desktop?.OpenNetwork();

    private void SaveDesktopSettings(CockpitSettings settings)
    {
        try { settings.Save(); _model.Settings = settings; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ReportError("Desktop-Einstellungen nicht gespeichert", ex);
            MessageBox.Show(ex.Message, DesktopUiText.Get("Main.SettingsNotSaved"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal void RequestExit()
    {
        _exitRequested = true;
        Close();
    }

    public async Task<bool> InitializeHardwareAsync(Action<string, int> report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        report(DesktopUiText.Get(SkinCatalog.IsModern ? "Boot.ModernResourcesLoaded" : "Boot.ResourcesLoaded"), 8);
        report(_configurationIssue is null ? DesktopUiText.Get("Boot.SettingsLoaded") :
            DesktopUiText.Format("Boot.ConfigurationWarning", _configurationIssue), 12);
        report(DesktopUiText.Get("Boot.NativeBaseline"), 17);
        var sample = await Task.Run(_metrics.Read, token);
        report(DesktopUiText.Format("Boot.Memory", sample.MemoryTotalGb, sample.Volumes.Count), 22);
        report("[INIT] LibreHardwareMonitor / CPU, GPU, RAM, Mainboard, Controller, Storage", 25);
        report(DesktopUiText.Get("Boot.DriverNotice"), 25);
        var warnings = _configurationIssue is not null;
        await _sensorGate.WaitAsync(token);
        try
        {
            try
            {
                var readings = await Task.Run(() => { _sensors.Open(); return _sensors.Read(); }, token);
                token.ThrowIfCancellationRequested();
                _sensorsEnabled = true;
                _suppressSensorToggle = true;
                try { SensorToggle.IsChecked = true; }
                finally { _suppressSensorToggle = false; }
                var gpu = CockpitModel.SelectGpu(readings);
                report(gpu.Count > 0 ? DesktopUiText.Format("Boot.Gpu", gpu[0].Hardware, gpu.Count) : DesktopUiText.Get("Boot.NoGpu"), 45);
                var lineDelay = TimeSpan.FromMilliseconds(Math.Min(24, 3600d / Math.Max(1, readings.Count)));
                foreach (var reading in readings)
                {
                    report($"[{(SensorSemantics.IsTemperatureLimit(reading) ? DesktopUiText.Get("Boot.Limit") : "SENSOR")} / {(reading.Value is null ? "UNAVAILABLE" : "OK")}] {reading.Hardware} / {reading.Name} = {reading.Display}", 50);
                    // Pace already collected results for a readable CRT sequence, not simulated sensor work.
                    await Task.Delay(lineDelay, token);
                }
                warnings |= gpu.Count == 0 || CockpitModel.FindGpu(gpu, "Load", "GPU Core")?.Value is null;
                report(DesktopUiText.Format("Boot.SensorResult", readings.Count(s => s.Value is not null), readings.Count), 60);
                sample = sample with { Sensors = readings };
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                warnings = true;
                _sensorsEnabled = false;
                await Task.Run(_sensors.Dispose);
                report(DesktopUiText.Format("Boot.SensorFailed", ex.Message), 60);
                sample = sample with { SensorError = ex.Message };
                ReportError("Boot / Hardware-Sensoren", ex);
            }
        }
        finally { _sensorGate.Release(); }
        Volatile.Write(ref _lastLiveSample, sample);
        _model.Apply(sample, _sensorsEnabled);
        var performance = _performanceMode.Observe(sample);
        if (performance.Active)
            await Task.Delay(250, _stop.Token);
        HardwareIntelligence.UpdateSensors(sample.Sensors, sample.Timestamp, _sensorsEnabled, sample.SensorError);
        HardwareIntelligence.UpdateSensors(sample.Sensors, sample.Timestamp, _sensorsEnabled, sample.SensorError);
        report(DesktopUiText.Get("Boot.PerformanceInit"), 65);
        try
        {
            var detail = await Task.Run(() => _dashboardMetrics.Read(token), token);
            _model.ApplyDashboard(detail, sample);
            ProcessCenter.Apply(detail);
            SystemIntelligence.Apply(detail, sample);
            IntelligenceFabric.ApplyLive(sample);
            report(DesktopUiText.Get("Boot.PerformanceBaseline"), 72);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NetworkInformationException)
        {
            warnings = true;
            _model.DashboardFailed(ex.Message);
            report($"[WARN] Performance: {ex.Message}", 72);
            ReportError("Boot / Performance", ex);
        }
        var headers = Pages.Items.Cast<TabItem>().Select(t => t.Header?.ToString() ?? "").ToArray();
        foreach (var header in headers)
        {
            report($"[MODULE / LOADED] {header}", 80);
            await Task.Delay(70, token);
        }
        foreach (var module in new[] { "SMART", DesktopUiText.Get("Module.Netzwerk"), DesktopUiText.Get("Module.Pakete"),
            DesktopUiText.Format("Boot.Commands", AdminCommandCatalog.All.Count), DesktopUiText.Get("Module.Autostart"),
            DesktopUiText.Get("Module.Spuren"), "Logs / Gaming", DesktopUiText.Get("Module.Einstellungen"), DesktopUiText.Get("Module.Schluessel") })
            report(DesktopUiText.Format("Boot.OnDemand", module), 88);
        report(DesktopUiText.Format("Boot.Tools", DesktopUiText.Get(File.Exists(SmartService.DetectExecutable()) ? "Common.Present" : "Common.Missing"),
            DesktopUiText.Get(File.Exists(FrameTelemetry.DetectExecutable()) ? "Common.Present" : "Common.Missing")), 92);
        report(DesktopUiText.Get("Boot.Scheduled"), 95);
        report(DesktopUiText.Get("Boot.Privacy"), 97);
        return warnings;
    }

    public void SetBootTranscript(string transcript) => _bootTranscript = transcript;

    public async Task ReleaseBeforeStartupAsync()
    {
        _stop.Cancel();
        HardwareBoard.Shutdown();
        await HardwareIntelligence.ShutdownAsync();
        await ProcessCenter.ShutdownAsync();
        await AdminPlatform.ShutdownAsync();
        await IntelligenceFabric.ShutdownAsync();
        GuardianCore.TransactionPersisted -= GuardianTransactionPersisted;
        await Guardian.ShutdownAsync();
        await SystemIntelligence.ShutdownAsync();
        await Task.WhenAll(_samplingTask, _probeTask, _eventTask, _boardFeedTask, _managerReportingTask, _presenceTierTask,
            _backgroundDiagnosticsTask,
            _systemWatchTask, _currentProbe, _cleanupTask, HardwareBoard.Pending);
        _managerReporting.Dispose();
        _backgroundDiagnostics.Dispose();
        if (_desktop is not null)
        {
            await _desktop.StopAsync();
            _desktop.Dispose();
            _desktop = null;
        }
        await _sensorGate.WaitAsync();
        try { await Task.Run(_sensors.Dispose); }
        finally { _sensorGate.Release(); }
        _sensorGate.Dispose();
        _processRefresh.Dispose();
        _stop.Dispose();
        _allowClose = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var before = TaskbarIdentity.Capture(this);
            var after = TaskbarIdentity.EnsureWindowIdentity(this);
            if (!_syntheticWindow)
            {
                TaskbarIdentity.WriteDiagnostic(before with { Stage = "Before" });
                TaskbarIdentity.WriteDiagnostic(after with { Stage = "After" });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or
            Win32Exception or InvalidOperationException or InvalidDataException)
        {
            ReportError("Taskleistenidentität", ex);
        }
        var result = WindowAppearance.DarkCaption(this);
        if (result != 0)
            ReportError("Dunkle Windows-Titelleiste", new Win32Exception(result));
    }

    private async Task SampleLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await _sensorGate.WaitAsync(_stop.Token);
                    LiveSample sample;
                    try
                    {
                        sample = await Task.Run(() =>
                        {
                            var live = _metrics.Read();
                            if (_performanceMode.State.Active)
                                return live with { Sensors = [], SensorError = "Leistungsmodus: Sensorerfassung pausiert." };
                            try { return live with { Sensors = _sensors.Read() }; }
                            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
                            {
                                Trace.TraceError("Hardware-Sensoren: {0}", ex);
                                return live with { SensorError = ex.Message };
                            }
                        }, _stop.Token);
                    }
                    finally { _sensorGate.Release(); }
                    Volatile.Write(ref _lastLiveSample, sample);
                    var performance = _performanceMode.Observe(sample);
                    _model.Apply(sample, _sensorsEnabled);
                    try
                    {
                        if (!performance.Active)
                        {
                            var detail = await Task.Run(() => _dashboardMetrics.Read(_stop.Token), _stop.Token);
                            _model.ApplyDashboard(detail, sample);
                            ProcessCenter.Apply(detail);
                            SystemIntelligence.Apply(detail, sample);
                            IntelligenceFabric.ApplyLive(sample);
                        }
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NetworkInformationException)
                    {
                        _model.DashboardFailed(ex.Message);
                        ProcessCenter.Failed(ex.Message);
                        ReportError("Dashboard-Messung", ex);
                    }
                    if (!performance.Active && _recording &&
                        (sample.Timestamp - _lastRecorded).TotalSeconds >= _model.Settings.RecordIntervalSeconds)
                    {
                        try
                        {
                            await Task.Run(() => _history.Append(sample), _stop.Token);
                            _lastRecorded = sample.Timestamp;
                            _model.HistoryStatus = DesktopUiText.Format("Main.HistoryActive", sample.Timestamp, _history.DirectoryPath);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            _recording = false;
                            HistoryToggle.IsChecked = false;
                            ReportError("Aufzeichnung gestoppt", ex);
                            _model.HistoryStatus = $"Aufzeichnung gestoppt: {ex.Message}";
                        }
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    _model.MeasurementFailed(ex.Message);
                    _model.DashboardFailed(ex.Message);
                    ReportError("Live-Messung", ex);
                }
                await _processRefresh.WaitAsync(_performanceMode.State.Active
                    ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(2), _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task<LiveSample> ReadIntelligenceSampleAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var existing = Volatile.Read(ref _lastLiveSample);
        if (existing is not null)
            return existing;
        var sample = await Task.Run(_metrics.Read, token);
        Volatile.Write(ref _lastLiveSample, sample);
        return sample;
    }

    private async Task ProbeLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await RefreshProbeAsync();
                await SystemIntelligence.ObserveAsync();
                await Task.Delay(_performanceMode.State.Active ? TimeSpan.FromMinutes(3) :
                    TimeSpan.FromSeconds(60), _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task EventLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var events = await EventMonitor.ReadAsync(_stop.Token);
                    _model.ApplyEvents(events);
                    SystemIntelligence.ApplyEvents(events);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or TimeoutException or System.Text.Json.JsonException or System.Xml.XmlException or IOException)
                {
                    _model.EventsFailed(ex.Message);
                    ReportError("Ereignismonitor", ex);
                }
                await Task.Delay(_performanceMode.State.Active ? TimeSpan.FromMinutes(1) :
                    TimeSpan.FromSeconds(15), _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private Task RefreshProbeAsync()
    {
        if (!_currentProbe.IsCompleted) return _currentProbe;
        _currentProbe = RunProbeAsync();
        return _currentProbe;
    }

    private async Task RunProbeAsync()
    {
        _model.CanRefresh = false;
        _model.ProbeStatus = DesktopUiText.Get("Main.ProbeReading");
        try
        {
            var report = await _probe.ReadAsync(_stop.Token);
            Volatile.Write(ref _lastProbeReport, new AetherProbeSnapshot(report, DateTimeOffset.UtcNow));
            _model.ApplyProbe(report);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.Text.Json.JsonException or System.Xml.XmlException or Win32Exception or IOException)
        {
            _model.ProbeFailed(ex.Message);
            ReportError("Windows-Status", ex);
        }
        finally { _model.CanRefresh = !_closing; }
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e) => await RefreshProbeAsync();

    private void ResetStatisticsClicked(object sender, RoutedEventArgs e) => _model.ResetStatistics();
    private void PauseStatisticsClicked(object sender, RoutedEventArgs e)
    {
        _model.RecordStatistics = !_model.RecordStatistics;
        _model.SessionStatus = DesktopUiText.Get(_model.RecordStatistics ? "Main.SessionResumed" : "Main.SessionPaused");
    }

    public static string CsvCell(string value)
    {
        if (value.TrimStart().StartsWith('=') || value.TrimStart().StartsWith('+') ||
            value.TrimStart().StartsWith('-') || value.TrimStart().StartsWith('@')) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private void ExportStatisticsClicked(object sender, RoutedEventArgs e)
    {
        var snapshot = _model.StatisticsView.Cast<Statistic>().ToArray();
        if (snapshot.Length == 0) { _model.Footer = DesktopUiText.Get("Main.StatisticsEmpty"); return; }
        var dialog = new SaveFileDialog
        {
            Filter = "CSV-Auswertung (*.csv)|*.csv", FileName = $"Aether-session-{DateTime.Now:yyyyMMdd-HHmmss}.csv"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var lines = new List<string> { "Hardware,Sensor,Unit,Count,Min,Max,Average" };
            lines.AddRange(snapshot.Select(s => string.Join(",",
                CsvCell(s.Hardware), CsvCell(s.Name), CsvCell(s.Unit),
                s.Count.ToString(CultureInfo.InvariantCulture), s.Minimum.ToString("R", CultureInfo.InvariantCulture),
                s.Maximum.ToString("R", CultureInfo.InvariantCulture), s.Average.ToString("R", CultureInfo.InvariantCulture))));
            File.WriteAllLines(dialog.FileName, lines, new UTF8Encoding(true));
            _model.Footer = DesktopUiText.Format("Main.StatisticsSaved", snapshot.Length, dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportError("CSV-Export", ex);
            MessageBox.Show(this, ex.Message, "Export fehlgeschlagen", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportSensorsClicked(object sender, RoutedEventArgs e)
    {
        var snapshot = _model.SensorView.Cast<SensorReading>().ToArray();
        if (snapshot.Length == 0) { _model.Footer = DesktopUiText.Get("Main.SensorsEmpty"); return; }
        var dialog = new SaveFileDialog { Filter = "Sensor-Snapshot (*.csv)|*.csv", FileName = "Aether-Sensor-Snapshot.csv" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var time = _model.LastSampleAt;
            var lines = new List<string> { "Timestamp,Id,Hardware,Name,Type,Unit,Value,Meaning" };
            lines.AddRange(snapshot.Select(s => string.Join(",", CsvCell(time.ToString("O", CultureInfo.InvariantCulture)),
                CsvCell(s.Id), CsvCell(s.Hardware), CsvCell(s.Name), CsvCell(s.Type), CsvCell(s.Unit),
                s.Value is { } v && double.IsFinite(v) ? v.ToString("R", CultureInfo.InvariantCulture) : "",
                CsvCell(SensorSemantics.IsTemperatureLimit(s) ? "Grenzwert / kein Messwert" : "Messkanal / Lücke ist unbekannt"))));
            File.WriteAllLines(dialog.FileName, lines, new UTF8Encoding(true));
            _model.Footer = DesktopUiText.Format("Main.SensorsSaved", snapshot.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportError("Sensor-Snapshot", ex);
            MessageBox.Show(this, ex.Message, DesktopUiText.Get("Main.SnapshotFailed"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenToolClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tool }) return;
        if (tool == "taskmgr") { SelectPage("Taskmanager"); return; }
        if (tool == "events") { SelectPage("Ereignisse"); return; }
        if (tool is "updates" or "network")
        {
            SelectPage("Superadmin");
            Workbench.SelectArea(tool == "updates" ? "updates" : "adapters");
            return;
        }
        if (tool == "startup") { OpenControlCenterModule("Autostart"); return; }
        if (tool == "xbar") { ToggleSidebar(); return; }
        if (tool == "godmode") { OpenAllTasks(); return; }
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var (file, arguments) = tool switch
        {
            "devices" => (Path.Combine(system, "devmgmt.msc"), ""),
            "disks" => (Path.Combine(system, "diskmgmt.msc"), ""),
            "tasks" => (Path.Combine(system, "taskschd.msc"), ""),
            "services" => (Path.Combine(system, "services.msc"), ""),
            "security" => ("windowsdefender:", ""),
            "startup" => ("ms-settings:startupapps", ""),
            "updates" => ("ms-settings:windowsupdate", ""),
            "network" => ("ms-settings:network", ""),
            _ => throw new InvalidOperationException("Unbekanntes Systemwerkzeug.")
        };
        try
        {
            using var process = Process.Start(new ProcessStartInfo { FileName = file, Arguments = arguments, UseShellExecute = true });
            _model.Footer = $"Windows-Werkzeug geöffnet: {tool}";
        }

        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ReportError("Systemwerkzeug", ex);
            MessageBox.Show(this, ex.Message, DesktopUiText.Get("Main.ToolFailed"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SelectPage(string route) => Pages.SelectedItem = Pages.Items.Cast<TabItem>().Single(t => Equals(t.Tag, route));

    private void TaskCenterClicked(object sender, RoutedEventArgs e) => OpenTaskCenter();

    internal void OpenTaskCenter()
    {
        var window = new TaskCenterWindow(_model.Processes.ToArray(), SystemIntelligence.SearchTasks()) { Owner = this };
        if (window.ShowDialog() != true || window.SelectedTask is not { } task) return;
        if (task.QuickAction is { } quick)
        {
            if (quick.StartsWith("problem-assistant:", StringComparison.Ordinal))
            {
                SelectPage("Operations");
                Operations.OpenWindowsProblemAssistant(quick[18..]);
                return;
            }
            if (quick == "windows-slow-assistant")
            {
                SelectPage("Operations");
                Operations.OpenWindowsProblemAssistant();
                return;
            }
            if (quick == "aether-help")
            {
                new AetherHelpWindow { Owner = this }.Show();
                return;
            }
            SelectPage(task.Destination);
            if (quick == "services") Workbench.SelectArea("services");
            else if (task.Destination == "SystemIntelligence") SystemIntelligence.QuickAction(quick);
            else if (task.Destination == "Guardian") Guardian.QuickAction(quick);
            else if (quick == "hardware-report") HardwareIntelligence.RequestExport();
            else ProcessCenter.QuickAction(quick);
            return;
        }
        if (task.Surface == "Systemkontrolle")
        {
            OpenControlCenterModule(task.Destination);
            if (task.Command is not null) _controlCenter?.FocusCatalogCommand(task.Command);
        }
        else if (task.Destination == "Netzwerkbeobachtung") OpenNetworkMonitor();
        else if (task.Destination == "Desktop-Einstellungen") OpenDesktopSettings();
        else if (task.Destination == "Speicheranalyse") OpenStorageAnalysis();
        else SelectPage(task.Destination);
    }

    private StorageAnalysisWindow? _storageAnalysis;
    private void StorageAnalysisClicked(object sender, RoutedEventArgs e) => OpenStorageAnalysis();
    private void OpenStorageAnalysis()
    {
        if (_storageAnalysis is null)
        {
            _storageAnalysis = new StorageAnalysisWindow { Owner = this };
            _storageAnalysis.Closed += (_, _) => _storageAnalysis = null;
        }
        WindowActivation.Show(_storageAnalysis);
    }

    private void HelpSearchChanged(object sender, TextChangedEventArgs e) => RefreshHelp();

    private void RefreshHelp()
    {
        if (HelpList is null) return;
        var topics = HelpCatalog.Search(HelpSearch.Text);
        HelpList.ItemsSource = topics;
        if (topics.Count > 0) HelpList.SelectedIndex = 0;
        else
        {
            HelpTitle.Text = DesktopUiText.Get("Main.HelpEmptyTitle");
            HelpBody.Text = DesktopUiText.Get("Main.HelpEmptyBody");
        }
    }

    private void HelpSelected(object sender, SelectionChangedEventArgs e)
    {
        if (HelpList.SelectedItem is not HelpTopic topic) return;
        HelpTitle.Text = $"{topic.Module} / {topic.Title}";
        HelpBody.Text = topic.Body;
    }

    private async void MemoryDiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        OpenControlCenterClicked(sender, e);
        if (_controlCenter is null) return;
        // Liest nur vorhandene Ergebnisse; ein neuer RAM-Test wird nie automatisch gestartet.
        await _controlCenter.DisplayReadOnlyAsync("Windows-Speicherdiagnose / vorhandene Ergebnisse", token =>
            CommandRunner.PowerShellAsync(
                "$events = Get-WinEvent -FilterHashtable @{LogName='System';ProviderName='Microsoft-Windows-MemoryDiagnostics-Results'} -MaxEvents 20 -ErrorAction SilentlyContinue; " +
                "if(-not $events){'Keine Ergebnisse der Windows-Speicherdiagnose im System-Ereignislog gefunden.'; " +
                "'Neuen RAM-Test selbst planen: mdsched.exe starten (verlangt einen Neustart). AETHER startet ihn nicht automatisch.'} " +
                "else{$events | Format-List TimeCreated,Id,Message}", token));
    }

    private void ExportDiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        var preview = new ExportPreviewWindow(DiagnosticExport.Build(_model)) { Owner = this };
        if (preview.ShowDialog() == true && preview.SavedPath is { } path)
            _model.Footer = DesktopUiText.Format("Main.DiagnosticSaved", path);
    }

    private InventoryWindow? _inventory;
    private void InventoryClicked(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if (_inventory is not null) { _inventory.Activate(); return; }
        _inventory = new InventoryWindow { Owner = this };
        _inventory.Closed += (_, _) => _inventory = null;
        _inventory.Show();
    }

    public const string GodModeClsid = "{ED7BA470-8E54-465E-825C-99712043E26C}";

    public static bool GodModeAvailable()
    {
        using var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\" + GodModeClsid);
        return key is not null;
    }

    // GodMode ("Alle Aufgaben") existiert nicht auf jedem Windows-Build; neuere Builds
    // haben die CLSID entfernt. Dann wird ehrlich die vollstaendige klassische
    // Systemsteuerung geöffnet statt eines leeren Ordners oder einer Fehlermeldung.
    private void OpenAllTasks()
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        try
        {
            if (GodModeAvailable())
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AetherCockpit", "GodMode." + GodModeClsid);
                Directory.CreateDirectory(folder);
                using var process = Process.Start(new ProcessStartInfo
                    { FileName = explorer, Arguments = "\"" + folder + "\"", UseShellExecute = true });
                _model.Footer = "Ansicht „Alle Aufgaben“ geöffnet.";
                return;
            }
            using var fallback = Process.Start(new ProcessStartInfo
                { FileName = explorer, Arguments = "shell:::{21EC2020-3AEA-1069-A2DD-08002B30309D}", UseShellExecute = true });
            _model.Footer = "Die Ansicht „Alle Aufgaben“ ist in diesem Windows-Build nicht verfügbar. " +
                "Stattdessen geöffnet: Alle Systemsteuerungselemente. Verwaltungskonsolen stehen daneben als eigene Schaltflächen bereit.";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            ReportError("Systemsteuerung / Alle Aufgaben", ex);
            MessageBox.Show(this, ex.Message, DesktopUiText.Get("Main.ViewFailed"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ToggleSidebar()
    {
        if (_closing) return;
        if (_sidebar is not null) { _sidebar.Close(); return; }
        _sidebar = new SidebarWindow(_model, _model.Settings, SaveSidebarSettings);
        _sidebar.Closed += (_, _) => { _sidebar = null; if (!_closing) _model.Footer = "AETHER xBar geschlossen."; };
        _sidebar.Show();
        _model.Footer = DesktopUiText.Get("Main.XbarActive");
    }

    private void SaveSidebarSettings(CockpitSettings settings)
    {
        try
        {
            settings.Save();
            _model.Settings = settings;
            _model.Footer = DesktopUiText.Get("Main.XbarSaved");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ReportError("AETHER xBar-Einstellungen konnten nicht gespeichert werden", ex);
            throw;
        }
    }

    private void ManagementClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string area }) return;
        SelectPage("Superadmin");
        Workbench.SelectArea(area);
    }

    private async void SensorReportClicked(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        OpenControlCenterClicked(sender, e);
        if (_controlCenter is null) return;
        await _controlCenter.DisplayReadOnlyAsync("Hardwareprovider / CPU-Diagnose", async token =>
        {
            await _sensorGate.WaitAsync(token);
            try { return await Task.Run(_sensors.Report, token); }
            finally { _sensorGate.Release(); }
        });
    }

    private void ProcessDetailsClicked(object sender, RoutedEventArgs e)
    {
        if (!_closing) ProcessCenter.ShowSelectedDetails();
    }

    private async void ScanCleanupClicked(object sender, RoutedEventArgs e)
    {
        if (!_model.CanClean || _closing) return;
        _cleanupTask = ScanCleanupAsync();
        await _cleanupTask;
    }

    private async Task ScanCleanupAsync()
    {
        _model.CanClean = false;
        _model.CleanupFiles.Clear();
        _cleanupStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _model.CleanupStatus = DesktopUiText.Format("Cleaner.PreviewRunning", _cleaner.Root);
        try
        {
            if (CacheTargets.SelectedItem is not CacheTarget target)
                throw new IOException(DesktopUiText.Get("Cleaner.SelectCategory"));
            _cleaner = new TempCleaner(target.Path);
            if (target.Level >= 2 && MessageBox.Show(this, DesktopUiText.Format("Cleaner.PreviewConsent", target.Name, target.Risk),
                DesktopUiText.Get("Cleaner.PreviewTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                _model.CleanupStatus = DesktopUiText.Get("Cleaner.PreviewDeclined");
                return;
            }
            var scan = await Task.Run(() => _cleaner.Scan(_cleanupStop.Token));
            foreach (var file in scan.Files) _model.CleanupFiles.Add(file);
            _model.CleanupStatus = CacheCatalog.Assess(target, scan.Files.Count, scan.Files.Sum(f => f.Bytes)) + "\n" +
                DesktopUiText.Get("Cleaner.PreviewComplete") + IssueSummary(scan.Issues);
            UpdateCleanupSelection();
        }
        catch (OperationCanceledException)
        {
            _model.CleanupStatus = DesktopUiText.Get("Cleaner.PreviewCanceled");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _model.CleanupStatus = DesktopUiText.Format("Cleaner.PreviewFailed", ex.Message);
            ReportError("Cleaner-Vorschau", ex);
        }
        finally
        {
            _cleanupStop.Dispose();
            _cleanupStop = null;
            _model.CanClean = !_closing;
            UpdateCleanupSelection();
        }
    }

    private async void DeleteCleanupClicked(object sender, RoutedEventArgs e)
    {
        if (!_model.CanClean || _closing) return;
        var selected = _model.CleanupFiles.Where(f => f.Selected).ToList();
        if (selected.Count == 0)
        {
            _model.CleanupStatus = DesktopUiText.Get("Cleaner.NoneSelected");
            return;
        }
        if (MessageBox.Show(this,
            DesktopUiText.Format("Cleaner.DeleteConsent", selected.Count, selected.Sum(f => f.Bytes) / 1048576d,
                selected.Count(f => !_model.CleanupView.Contains(f))),
            DesktopUiText.Get("Cleaner.DeleteTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _cleanupTask = DeleteCleanupAsync(selected);
        await _cleanupTask;
    }

    private async Task DeleteCleanupAsync(List<CleanupCandidate> selected)
    {
        _model.CanClean = false;
        _cleanupStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        try
        {
            var result = await GuardianInvocation.RunAsync("Dateivorschau: ausdrücklich ausgewählte temporäre Dateien löschen",
                token => Task.Run(() => _cleaner.DeleteSelected(selected, token), token), _cleanupStop.Token);
            _model.CleanupFiles.Clear();
            _model.CleanupStatus = DesktopUiText.Format("Cleaner.Deleted",
                DesktopUiText.Get(result.Cancelled ? "Cleaner.Canceled" : "Cleaner.Completed"),
                result.Deleted, result.Bytes / 1048576d) + IssueSummary(result.Issues);
            Operations.RecordCleanupEffect(_model.CleanupStatus);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _model.CleanupFiles.Clear();
            _model.CleanupStatus = DesktopUiText.Format("Cleaner.DeleteFailed", ex.Message);
            ReportError("Cleaner", ex);
        }
        finally
        {
            _cleanupStop.Dispose();
            _cleanupStop = null;
            _model.CanClean = !_closing;
        }
    }

    private static string IssueSummary(List<string> issues) => issues.Count == 0 ? DesktopUiText.Get("Cleaner.NoAccessErrors")
        : DesktopUiText.Format("Cleaner.IssueCount", issues.Count) + string.Join("\n", issues.Take(10)) +
          (issues.Count > 10 ? DesktopUiText.Get("Cleaner.IssueLimit") : "");

    private void CancelCleanupClicked(object sender, RoutedEventArgs e) => _cleanupStop?.Cancel();

    private void CleanupChecked(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(UpdateCleanupSelection);
    private void UpdateCleanupSelection()
    {
        if (CleanupSelectionStatus is null) return;
        var selected = _model.CleanupFiles.Where(f => f.Selected).ToList();
        var hidden = selected.Count(f => !_model.CleanupView.Contains(f));
        CleanupSelectionStatus.Text = DesktopUiText.Format("Cleaner.Selection", selected.Count, _model.CleanupFiles.Count,
            selected.Sum(f => f.Bytes) / 1048576d, hidden);
        if (selected.Count > 0 && _model.CleanupStatus == DesktopUiText.Get("Cleaner.NoneSelected"))
            _model.CleanupStatus = DesktopUiText.Get("Cleaner.SelectionReady");
    }
    private void CleanupSelectionClicked(object sender, RoutedEventArgs e)
    {
        if (!_model.CanClean || _closing || sender is not Button { Tag: string mode }) return;
        if (mode == "rows")
            foreach (var file in CleanupGrid.SelectedItems.Cast<CleanupCandidate>()) file.Selected = true;
        else if (mode == "visible")
            foreach (var file in _model.CleanupView.Cast<CleanupCandidate>()) file.Selected = true;
        else
            foreach (var file in _model.CleanupFiles) file.Selected = mode == "all";
        UpdateCleanupSelection();
    }

    private void LoadCacheTargets(int level)
    {
        CacheTargets.ItemsSource = CacheCatalog.Discover().Where(t => t.Level <= level).ToList();
        CacheTargets.SelectedIndex = 0;
    }

    private void CacheLevelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !_model.CanClean) return;
        try { LoadCacheTargets(CacheLevel.SelectedIndex); _model.CleanupFiles.Clear(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportError("Cache-Katalog", ex);
            _model.CleanupStatus = DesktopUiText.Format("Main.CacheUnreadable", ex.Message);
        }
    }

    private void CacheTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        _model.CleanupFiles.Clear();
        CleanupGrid?.UnselectAll();
    }

    private ControlCenterWindow? _controlCenter;
    private void OpenControlCenterClicked(object sender, RoutedEventArgs e)
    {
        if (_controlCenter is null)
        {
            _controlCenter = new ControlCenterWindow(_model)
            {
                Owner = this,
                ManagedActionCoordinator = new AetherManagedActionCoordinator(
                    [new WindowsDnsCacheClearHandler(), new WindowsUpdateInstallHandler()], _auditTrail)
            };
            _controlCenter.SetBootTranscript(_bootTranscript);
            _controlCenter.Closed += (_, _) => _controlCenter = null;
            _controlCenter.Show();
        }
        else _controlCenter.Activate();
    }

    private void OpenWindowsAssistantsClicked(object sender, RoutedEventArgs e)
    {
        SelectPage("Operations");
        Operations.OpenWindowsAssistants();
    }

    // Direktsprung in ein Systemkontroll-Modul: ein Klick statt Fenster öffnen und Registerkarte suchen.
    private void OpenControlCenterModule(string module)
    {
        OpenControlCenterClicked(this, new RoutedEventArgs());
        _controlCenter?.SelectModule(module);
    }

    private void ControlCenterNavigate(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string module }) OpenControlCenterModule(module);
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string header }) return;
        if (header == "WindowsProblemAssistant")
        {
            SelectPage("Operations");
            Operations.OpenWindowsProblemAssistant();
            return;
        }
        SelectPage(header);
    }

    private readonly NavigationTrail _trail = new();
    private bool _trailNavigating;

    private void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        // Innere Listen/Tabs blubbern SelectionChanged hoch; nur echte Seitenwechsel zaehlen.
        if (!ReferenceEquals(e.Source, Pages) || Pages.SelectedItem is not TabItem { Tag: string route, Header: string header }) return;
        if (!_trailNavigating) _trail.Visit(route);
        if (route == "Mainboard") HardwareBoard.EnsureLoaded();
        if (NavTrail is null) return;
        NavTrail.Text = $"{UpdateNavigation(route).ToUpperInvariant()}  \u25B8  {header.ToUpperInvariant()}";
        PageTitle.Text = route == "Operations" ? "Rechnerproblem untersuchen" : header;
        Title = route == "Cockpit"
            ? "AETHER | Systemübersicht | Olaf Weins"
            : $"AETHER | {PageTitle.Text} | Olaf Weins";
        NavBack.IsEnabled = _trail.CanBack;
        NavForward.IsEnabled = _trail.CanForward;
    }

    private void TrailGo(string? header)
    {
        if (header is null || _closing) return;
        _trailNavigating = true;
        try { SelectPage(header); }
        finally { _trailNavigating = false; }
        NavBack.IsEnabled = _trail.CanBack;
        NavForward.IsEnabled = _trail.CanForward;
    }

    private void NavBackClicked(object sender, RoutedEventArgs e) => TrailGo(_trail.Back());
    private void NavForwardClicked(object sender, RoutedEventArgs e) => TrailGo(_trail.Forward());
    private void NavHomeClicked(object sender, RoutedEventArgs e) => SelectPage("Cockpit");
    private void NavHelpClicked(object sender, RoutedEventArgs e) => SelectPage("Hilfe");

    private void UpdatePresenceLayout()
    {
        if (PresencePanel is null) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var large = ActualWidth * dpi.DpiScaleX >= 3000;
        var full = ActualWidth >= 1600;
        var compact = !full && ActualWidth >= 1380;
        SidebarColumn.Width = new GridLength(large ? 250 : 212);
        foreach (var item in _navigation) item.Button.FontSize = large ? 14 : 11;
        System.Windows.Documents.TextElement.SetFontSize(PresencePanel, large ? 15 : 12);
        PresencePanel.Visibility = full || compact ? Visibility.Visible : Visibility.Collapsed;
        CompactPresenceButton.Visibility = full || compact ? Visibility.Collapsed : Visibility.Visible;
        PresenceColumn.Width = new GridLength(full ? large ? 420 : 270 : compact ? 145 : 0);
        PresenceLens.Width = PresenceLens.Height = full ? large ? 310 : 190 : 100;
        PresenceDetails.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ReadPresenceTierAsync(CancellationToken token)
    {
        try
        {
            var hardware = await new AetherLocalAiSetup.AetherSetupHardwareProbe().ReadAsync(token);
            var tier = AetherOperations.Intelligence.AetherHardwareTiers.Evaluate(hardware);
            _model.PresenceHardwareTier = !tier.MeasurementsComplete ? "Nicht vollständig ermittelt" :
                tier.Tier == AetherOperations.Intelligence.AetherHardwareTier.Tier3AdvancedLocal
                    ? $"High-End Local AI · {tier.Label}" : tier.Label;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.ComponentModel.Win32Exception or TimeoutException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("AETHER Hardware-Tier: {0}", ex);
            _model.PresenceHardwareTier = "Nicht verfügbar";
        }
    }

    private void PresenceOpenClicked(object sender, RoutedEventArgs e)
    {
        SelectPage("IntelligenceFabric");
        IntelligenceFabric.FocusAssistant();
    }

    private void PresenceReadClicked(object sender, RoutedEventArgs e)
    {
        SelectPage("IntelligenceFabric");
        IntelligenceFabric.ReadCurrentAnswer();
    }

    private void PresenceStopClicked(object sender, RoutedEventArgs e) => IntelligenceFabric.StopSpeech();

    private void PresenceNemotronStartClicked(object sender, RoutedEventArgs e)
    {
        SelectPage("IntelligenceFabric");
        IntelligenceFabric.StartNemotron();
    }

    private void PresenceNemotronStopClicked(object sender, RoutedEventArgs e) => IntelligenceFabric.StopNemotron();

    private void PresenceModelClicked(object sender, RoutedEventArgs e)
    {
        SelectPage("IntelligenceFabric");
        IntelligenceFabric.ShowModelStatus();
    }

    private void PresenceSetupClicked(object sender, RoutedEventArgs e)
    {
        SelectPage("IntelligenceFabric");
        IntelligenceFabric.OpenLocalAiSetup();
    }

    protected override void OnPreviewMouseDown(System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton == System.Windows.Input.MouseButton.XButton1) { TrailGo(_trail.Back()); e.Handled = true; }
        else if (e.ChangedButton == System.Windows.Input.MouseButton.XButton2) { TrailGo(_trail.Forward()); e.Handled = true; }
        base.OnPreviewMouseDown(e);
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.K &&
            e.KeyboardDevice.Modifiers == System.Windows.Input.ModifierKeys.Control)
        {
            OpenTaskCenter();
            e.Handled = true;
        }
        // Alt+Pfeil links/rechts navigiert wie im Browser; Alt liefert Key.System mit SystemKey.
        if (e.Key == System.Windows.Input.Key.System &&
            e.KeyboardDevice.Modifiers == System.Windows.Input.ModifierKeys.Alt)
        {
            if (e.SystemKey == System.Windows.Input.Key.Left) { TrailGo(_trail.Back()); e.Handled = true; }
            else if (e.SystemKey == System.Windows.Input.Key.Right) { TrailGo(_trail.Forward()); e.Handled = true; }
        }
        base.OnPreviewKeyDown(e);
    }

    private async void SensorsChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _closing || _suppressSensorToggle) return;
        var enabled = SensorToggle.IsChecked == true;
        if (enabled)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            var answer = MessageBox.Show(this,
                DesktopUiText.Format("Main.SensorConsent", DesktopUiText.Get(admin ? "Main.SensorAdmin" : "Main.SensorNoAdmin")),
                DesktopUiText.Get("Main.SensorConsentTitle"), MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                SensorToggle.IsChecked = false;
                return;
            }
        }
        SensorToggle.IsEnabled = false;
        try
        {
            await _sensorGate.WaitAsync(_stop.Token);
            try
            {
                await Task.Run(() =>
                {
                    if (enabled) _sensors.Open();
                    else _sensors.Dispose();
                }, _stop.Token);
                _sensorsEnabled = enabled;
                _model.SensorStatus = DesktopUiText.Get(enabled ? "Main.SensorInitializing" : "Main.SensorOff");
            }
            finally { _sensorGate.Release(); }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _sensorsEnabled = false;
            SensorToggle.IsChecked = false;
            ReportError("Sensorzugriff", ex);
            _model.SensorStatus = DesktopUiText.Format("Main.SensorFailed", ex.Message);
        }
        finally { SensorToggle.IsEnabled = !_closing; }
    }

    private void HistoryChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _closing) return;
        _recording = HistoryToggle.IsChecked == true;
        _lastRecorded = DateTimeOffset.MinValue;
        _model.HistoryStatus = _recording ? DesktopUiText.Format("Main.HistoryEnabled", _history.DirectoryPath)
            : DesktopUiText.Get("Main.HistoryOff");
    }

    private void OpenHistoryClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_history.DirectoryPath);
            Process.Start(new ProcessStartInfo { FileName = _history.DirectoryPath, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            ReportError("Datenordner", ex);
            MessageBox.Show(this, ex.Message, DesktopUiText.Get("Main.DataFolderFailed"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ReportError(string source, Exception ex)
    {
        _model.Footer = $"{DateTimeOffset.Now:HH:mm:ss} | {source}: {ex.Message}";
        Trace.TraceError("{0}: {1}", source, ex);
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_desktop is not null && !_exitRequested)
        {
            Hide();
            return;
        }
        if (_closing) return;
        _closing = true;
        IsEnabled = false;
        _sidebar?.Close();
        _inventory?.Close();
        var controlCenter = _controlCenter;
        controlCenter?.Close();
        var storageAnalysis = _storageAnalysis;
        if (storageAnalysis is not null) await storageAnalysis.ShutdownAsync();
        storageAnalysis?.Close();
        _model.CanRefresh = false;
        SensorToggle.IsEnabled = false;
        HistoryToggle.IsEnabled = false;
        _stop.Cancel();
        if (_desktop is not null)
        {
            await _desktop.StopAsync();
            _desktop.Dispose();
            _desktop = null;
        }
        Workbench.Cancel();
        EmbeddedEvents.Shutdown();
        Operations.Shutdown();
        HardwareBoard.Shutdown();
        await ProcessCenter.ShutdownAsync();
        GuardianCore.TransactionPersisted -= GuardianTransactionPersisted;
        await IntelligenceFabric.ShutdownAsync();
        await Guardian.ShutdownAsync();
        await SystemIntelligence.ShutdownAsync();
        await HardwareIntelligence.ShutdownAsync();
        await Task.WhenAll(_samplingTask, _probeTask, _eventTask, _boardFeedTask, _managerReportingTask, _presenceTierTask,
            _backgroundDiagnosticsTask,
            _guardianWatchTask, _systemWatchTask, _guardianCaseRefreshTask, _currentProbe, _cleanupTask);
        _managerReporting.Dispose();
        _backgroundDiagnostics.Dispose();
        _guardianWatcher.Dispose();
        await Task.WhenAll(Workbench.Pending, EmbeddedEvents.Pending, Operations.Pending, HardwareBoard.Pending);
        if (controlCenter is not null) await controlCenter.PendingOperations;
        await _sensorGate.WaitAsync();
        try { await Task.Run(_sensors.Dispose); }
        finally { _sensorGate.Release(); }
        _sensorGate.Dispose();
        _processRefresh.Dispose();
        _stop.Dispose();
        _allowClose = true;
        await Dispatcher.InvokeAsync(Close);
    }
}
