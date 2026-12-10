using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Windows.Forms;
using Microsoft.Win32;
using AetherOperations.Intelligence;

namespace SystemCockpit.Services;

internal sealed record GuardianRecoveryExecution(bool Succeeded, string Result, string Effect,
    string? PendingDecision = null);

internal sealed record GuardianWatchPauseSnapshot(bool? Fullscreen, bool? Presentation,
    bool? InstallationOrUpdate, bool? HighSystemLoad, bool? AetherWork, bool? Suspended)
{
    internal bool IsPaused => new[]
        { Fullscreen, Presentation, InstallationOrUpdate, HighSystemLoad, AetherWork, Suspended }
        .Any(value => value != false);

    internal string Reason => string.Join(", ", new[]
    {
        Fullscreen == true ? "Vollbild" : null,
        Presentation == true ? "Präsentation" : null,
        InstallationOrUpdate == true ? "Installation/Update" : null,
        HighSystemLoad == true ? "hohe Systemlast" : null,
        AetherWork == true ? "AETHER-Berechnung" : null,
        Suspended == true ? "Standby" : null,
        new[] { Fullscreen, Presentation, InstallationOrUpdate, HighSystemLoad, AetherWork, Suspended }
            .Any(value => value is null) ? "Zustand nicht sicher messbar" : null
    }.Where(value => value is not null));
}

internal sealed class GuardianWatchService
{
    internal static readonly TimeSpan SamplingInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan DeepProbeInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaximumBackoff = TimeSpan.FromMinutes(5);
    private static readonly string[] InstallationProcesses =
        ["msiexec", "trustedinstaller", "tiworker", "mousocoreworker", "usoclient", "windowsupdatebox", "winget"];

    private readonly GuardianCaseStore _store;
    private readonly AetherHealthEngine _healthEngine = new();
    private readonly Func<GuardianWatchPauseSnapshot> _readPause;
    private readonly Func<CancellationToken, Task<IReadOnlyList<GuardianFindingObservation>>> _observe;
    private readonly Func<GuardianActionId, GuardianCase, GuardianFindingObservation, CancellationToken,
        Task<GuardianRecoveryExecution>>? _executeRecovery;
    private readonly Func<GuardianCase, CancellationToken, Task<string>>? _summarize;
    private readonly Func<GuardianCase, CancellationToken, Task>? _escalate;
    private readonly Func<string, string, CancellationToken, Task>? _recordSystemWatchEvent;
    private readonly Action<string> _statusChanged;
    private readonly AetherAuditTrail? _auditTrail;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Channel<PowerTransition> _powerTransitions = Channel.CreateBounded<PowerTransition>(
        new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });
    private CockpitSettings _settings = new();
    private bool _suspended;
    private bool _restartPreparation;
    private int _activeRecoveryCount;
    private Guid? _runId;
    private string? _lastPauseReason;
    private bool _disposed;

    internal GuardianWatchService(GuardianCaseStore store, Func<GuardianWatchPauseSnapshot> readPause,
        Func<CancellationToken, Task<IReadOnlyList<GuardianFindingObservation>>> observe,
        Action<string> statusChanged,
        Func<GuardianActionId, GuardianCase, GuardianFindingObservation, CancellationToken,
            Task<GuardianRecoveryExecution>>? executeRecovery = null,
        Func<GuardianCase, CancellationToken, Task<string>>? summarize = null,
        Func<GuardianCase, CancellationToken, Task>? escalate = null,
        Func<string, string, CancellationToken, Task>? recordSystemWatchEvent = null,
        AetherAuditTrail? auditTrail = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _readPause = readPause ?? throw new ArgumentNullException(nameof(readPause));
        _observe = observe ?? throw new ArgumentNullException(nameof(observe));
        _statusChanged = statusChanged ?? throw new ArgumentNullException(nameof(statusChanged));
        _executeRecovery = executeRecovery;
        _summarize = summarize;
        _escalate = escalate;
        _recordSystemWatchEvent = recordSystemWatchEvent;
        _auditTrail = auditTrail;
    }

    internal void Configure(CockpitSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _settings = settings;
            Wake();
        }
    }

    internal async Task RunSupervisedAsync(CancellationToken stoppingToken)
    {
        var consecutiveFailures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(stoppingToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsRecoverableFailure(ex) && !stoppingToken.IsCancellationRequested)
            {
                consecutiveFailures = Math.Min(consecutiveFailures + 1, 8);
                var backoff = TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, consecutiveFailures - 1),
                    MaximumBackoff.TotalSeconds));
                Trace.TraceError("Guardian-Wächter wird nach einem Laufzeitfehler kontrolliert neu gestartet: {0}", ex);
                _statusChanged("Guardian-Wächter wird nach einem Fehler kontrolliert neu gestartet.");
                await Task.Delay(backoff, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    internal async Task RunAsync(CancellationToken stoppingToken)
    {
        SystemEvents.PowerModeChanged += PowerModeChanged;
        Trace.TraceInformation("AETHER Guardian-Wächter gestartet; Messintervall {0}s, Tiefenintervall {1}min.",
            (int)SamplingInterval.TotalSeconds, (int)DeepProbeInterval.TotalMinutes);
        _statusChanged(CurrentSettings().GuardianWatcherEnabled
            ? "Guardian-Wächter gestartet; erste Messung wird vorbereitet."
            : "Guardian-Wächter deaktiviert; keine Beobachtung oder automatische Maßnahme.");
        var consecutiveFailures = 0;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var settings = CurrentSettings();
                if (!settings.GuardianWatcherEnabled)
                {
                    var wasRunning = _runId is not null;
                    await EndRunAsync("disabled").ConfigureAwait(false);
                    if (wasRunning)
                        _statusChanged("Guardian-Wächter deaktiviert; keine Beobachtung oder automatische Maßnahme.");
                    await WaitAsync(SamplingInterval, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                _runId ??= await _store.StartRunAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false);
                await ProcessPowerTransitionsAsync(stoppingToken).ConfigureAwait(false);
                var pause = _readPause();
                if (_suspended && pause.Suspended == false)
                    pause = pause with { Suspended = true };
                if (pause.IsPaused)
                {
                    if (!string.Equals(_lastPauseReason, pause.Reason, StringComparison.Ordinal))
                    {
                        await RecordEventAsync("paused", pause.Reason, stoppingToken).ConfigureAwait(false);
                        _lastPauseReason = pause.Reason;
                    }
                    _statusChanged("Guardian pausiert: " + pause.Reason);
                    consecutiveFailures = 0;
                    await WaitAsync(SamplingInterval, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    var observations = await _observe(stoppingToken).ConfigureAwait(false);
                    foreach (var observation in observations)
                    {
                        var decision = _healthEngine.Evaluate(AetherHealthTrigger.Guardian, observation, settings);
                        var incident = await _store.RecordFindingAsync(decision.Observation, stoppingToken).ConfigureAwait(false);
                        await TryRecoverAsync(incident, decision, settings, stoppingToken).ConfigureAwait(false);
                    }
                    if (_lastPauseReason is not null)
                    {
                        await RecordEventAsync("resumed", "Beobachtung nach sicherer Pause fortgesetzt.", stoppingToken)
                            .ConfigureAwait(false);
                        _lastPauseReason = null;
                    }
                    _statusChanged("Guardian aktiv · nächste Messung in 30 Sekunden.");
                    consecutiveFailures = 0;
                }
                catch (Exception ex) when (IsRecoverableFailure(ex))
                {
                    consecutiveFailures = Math.Min(consecutiveFailures + 1, 8);
                    var backoff = TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, consecutiveFailures - 1),
                        MaximumBackoff.TotalSeconds));
                    Trace.TraceError("Guardian-Wächterprobe fehlgeschlagen; Wiederanlauf in {0}s: {1}",
                        backoff.TotalSeconds, ex);
                    _statusChanged("Guardian-Probe fehlgeschlagen; kontrollierter Wiederanlauf in " +
                        backoff.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " Sekunden.");
                    await RecordEventBestEffortAsync("probe-error", ex.GetType().Name, stoppingToken).ConfigureAwait(false);
                    await WaitAsync(backoff, stoppingToken).ConfigureAwait(false);
                    continue;
                }
                await WaitAsync(SamplingInterval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            SystemEvents.PowerModeChanged -= PowerModeChanged;
            await EndRunAsync(stoppingToken.IsCancellationRequested ? "application-shutdown" : "stopped")
                .ConfigureAwait(false);
            Trace.TraceInformation("AETHER Guardian-Wächter beendet.");
        }
    }

    internal static GuardianWatchPauseSnapshot ReadWindowsPauseState(double? cpuPercent,
        double? memoryPercent, bool? sampleFresh, bool aetherWorkActive, bool suspended)
    {
        var foreground = ReadFullscreenState();
        var notificationState = SHQueryUserNotificationState(out var state) == 0 ? state : (int?)null;
        bool? presentation = notificationState is null ? null : notificationState is 2 or 4;
        bool? fullscreen = foreground is null || notificationState is null
            ? null
            : foreground.Value || notificationState == 3;
        var installation = ReadInstallationState();
        bool? highLoad = sampleFresh == true && cpuPercent is { } cpu && memoryPercent is { } memory
            ? cpu >= 85 || memory >= 95
            : null;
        return new(fullscreen, presentation, installation, highLoad, aetherWorkActive, suspended);
    }

    internal void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _wake.Dispose();
    }

    private CockpitSettings CurrentSettings()
    {
        lock (_sync) return _settings;
    }

    private void PowerModeChanged(object? sender, PowerModeChangedEventArgs args)
    {
        var transition = args.Mode switch
        {
            PowerModes.Suspend => new PowerTransition("suspend", "Windows meldet Eintritt in Standby.", true),
            PowerModes.Resume => new PowerTransition("resume", "Windows meldet Resume aus Standby/Ruhezustand.", false),
            _ => null
        };
        if (transition is null) return;
        _powerTransitions.Writer.TryWrite(transition);
        lock (_sync)
            if (!_disposed)
                Wake();
    }

    private async Task ProcessPowerTransitionsAsync(CancellationToken token)
    {
        while (_powerTransitions.Reader.TryRead(out var transition))
        {
            _suspended = transition.Suspended;
            if (_runId is { } runId)
                await _store.RecordWatchEventAsync(new(runId, DateTimeOffset.UtcNow,
                    transition.Kind, transition.Detail), token).ConfigureAwait(false);
            if (_recordSystemWatchEvent is not null)
                await _recordSystemWatchEvent(transition.Kind, transition.Detail, token).ConfigureAwait(false);
            if (!transition.Suspended)
                _lastPauseReason = null;
        }
    }

    private async Task RecordEventAsync(string kind, string detail, CancellationToken token)
    {
        if (_runId is { } runId)
            await _store.RecordWatchEventAsync(new(runId, DateTimeOffset.UtcNow, kind, detail), token)
                .ConfigureAwait(false);
    }

    internal async Task ApproveRecoveryAsync(string incidentId, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(incidentId) || incidentId.Length > 128)
            throw new ArgumentException("Guardian-Fall-ID ist ungültig.", nameof(incidentId));
        if (_executeRecovery is null)
            throw new InvalidOperationException("Kein produktiver Guardian-Recovery-Handler ist verbunden.");
        var incident = (await _store.ReadCasesAsync(token).ConfigureAwait(false))
            .SingleOrDefault(item => item.Id == incidentId)
            ?? throw new InvalidOperationException("Guardian-Fall existiert nicht mehr.");
        if (incident.State != GuardianCaseState.ApprovalRequired)
            throw new InvalidOperationException("Guardian-Fall wartet nicht auf eine Freigabe.");
        var action = incident.CorrelationKey.StartsWith("aether-runtime:", StringComparison.Ordinal) ||
            incident.CorrelationKey == "aether-maintenance-service:worker"
            ? GuardianActionId.RestartAetherRuntime
            : incident.CorrelationKey == "aether-server:manager"
                ? GuardianActionId.ReconnectAetherServer
                : throw new InvalidOperationException("Für diesen Guardian-Fall ist keine lokale Repair-Action freigegeben.");

        var current = (await _observe(token).ConfigureAwait(false))
            .SingleOrDefault(item => item.CorrelationKey == incident.CorrelationKey);
        if (current is null)
        {
            if (_auditTrail is not null)
                await _auditTrail.RecordAsync(AetherAuditKind.Verification,
                    action == GuardianActionId.RestartAetherRuntime
                        ? "aether.runtime.restart" : "aether.server.reconnect",
                    "Guardian", "Frische lokale Probe meldet den Freigabebefund nicht mehr.",
                    AetherActionRisk.L1SafeRepair, true, DateTimeOffset.UtcNow, token)
                    .ConfigureAwait(false);
            await _store.SetStateAsync(incident.Id, GuardianCaseState.Closed,
                "Frische lokale Probe bestätigt, dass der Befund nicht mehr besteht; keine Maßnahme ausgeführt.",
                null, "Keine Änderung ausgeführt.", DateTimeOffset.UtcNow, token).ConfigureAwait(false);
            return;
        }
        if (current.OccurrenceId != incident.LastOccurrenceId)
        {
            await _store.RecordFindingAsync(current, token).ConfigureAwait(false);
            throw new InvalidOperationException(
                "Der Vorfall hat sich seit der Anzeige geändert. Den aktualisierten Befund erneut prüfen.");
        }

        var settings = CurrentSettings();
        if (!settings.GuardianWatcherEnabled)
            throw new InvalidOperationException("Guardian ist deaktiviert; keine Repair-Freigabe ausgeführt.");
        var decision = _healthEngine.Evaluate(AetherHealthTrigger.Guardian, current, settings);
        if (decision.Action != action)
            throw new InvalidOperationException("Aktuelle Diagnose erfüllt nicht mehr den freigegebenen Repair-Vertrag.");
        var actionId = action == GuardianActionId.RestartAetherRuntime
            ? "aether.runtime.restart" : "aether.server.reconnect";
        var approval = AetherRepairCatalog.Decide(actionId,
            new(AetherApprovalSource.LocalUser, false, false, ServerRequested: false));
        if (!approval.CanExecute)
            throw new UnauthorizedAccessException(approval.Reason);
        await TryRecoverAsync(incident, decision, settings, token, userApproved: true)
            .ConfigureAwait(false);
    }

    private async Task TryRecoverAsync(GuardianCase incident, AetherHealthDecision decision,
        CockpitSettings settings, CancellationToken token, bool userApproved = false)
    {
        var observation = decision.Observation;
        var action = decision.Action;
        if (action is null || _executeRecovery is null ||
            incident.State == GuardianCaseState.RestartPending ||
            incident.State == GuardianCaseState.ApprovalRequired && !userApproved)
            return;

        var contract = GuardianActionCatalog.Get(action.Value);
        var governanceActionId = action.Value == GuardianActionId.RestartAetherRuntime
            ? "aether.runtime.restart" : "aether.server.reconnect";
        var governance = AetherRepairCatalog.Create(governanceActionId, "Guardian",
            observation.CorrelationKey, observation.Summary);
        if (decision.Level == AetherHealthActionLevel.UserDecision && !userApproved)
        {
            if (_auditTrail is not null)
                await _auditTrail.RecordAsync(AetherAuditKind.RepairOffered, governanceActionId, "Guardian",
                    decision.Reason, governance.Risk, false, DateTimeOffset.UtcNow, token)
                    .ConfigureAwait(false);
            await _store.SetStateAsync(incident.Id, GuardianCaseState.ApprovalRequired,
                $"Automatische Freigabe für „{contract.Title}“ ist ausgeschaltet. {decision.Reason}", null, null,
                DateTimeOffset.UtcNow, token).ConfigureAwait(false);
            return;
        }

        var sameOccurrence = incident.Actions.Where(item => item.Action == action.Value &&
            item.OccurrenceId == observation.OccurrenceId).ToArray();
        if (sameOccurrence.Length >= contract.MaximumAttempts)
        {
            var previous = sameOccurrence[^1];
            var state = previous.Succeeded == true ? GuardianCaseState.AutomaticallyResolved :
                GuardianCaseState.ApprovalRequired;
            var pendingDecision = state == GuardianCaseState.ApprovalRequired
                ? "Der freigegebene Wiederherstellungsversuch ist fehlgeschlagen oder ohne Abschlussbeleg geblieben."
                : null;
            await _store.SetStateAsync(incident.Id, state, pendingDecision,
                previous.Succeeded == true ? previous.Result : null,
                previous.Succeeded == true ? incident.Effect : null, DateTimeOffset.UtcNow, token)
                .ConfigureAwait(false);
            return;
        }
        if (incident.Actions.Any(item => item.Action == action.Value &&
            DateTimeOffset.UtcNow - item.StartedAt < contract.Cooldown))
            return;

        if (!TryEnterRecovery()) return;
        try
        {
        var attempt = sameOccurrence.Length + 1;
        var actionId = Guid.NewGuid();
        var startedAt = DateTimeOffset.UtcNow;
        if (_auditTrail is not null)
        {
            if (userApproved)
                await _auditTrail.RecordAsync(AetherAuditKind.UserApproval, governance.ActionId,
                    governance.Source, "Lokale Freigabe für den konkreten AETHER-Recovery-Vertrag.",
                    governance.Risk, true, startedAt, token).ConfigureAwait(false);
            await _auditTrail.RecordAsync(userApproved ? AetherAuditKind.UserAction :
                    AetherAuditKind.AutomaticRepair, governance.ActionId,
                governance.Source, (userApproved ? "Lokal freigegebene" : "Reversible") +
                    " AETHER-Recovery gestartet: " + governance.Diagnosis,
                governance.Risk, null, startedAt, token).ConfigureAwait(false);
        }
        await _store.RecordActionAsync(incident.Id, new(actionId, action.Value, observation.OccurrenceId,
            startedAt, null, !userApproved, null, "Freigegebene Guardian-Maßnahme gestartet.", attempt), token)
            .ConfigureAwait(false);
        GuardianRecoveryExecution execution;
        try
        {
            execution = await _executeRecovery(action.Value, incident, observation, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsRecoverableFailure(ex) ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            Trace.TraceError("Guardian-Maßnahme {0} fehlgeschlagen: {1}", contract.Id, ex);
            execution = new(false, "Maßnahme fehlgeschlagen (" + ex.GetType().Name + ").",
                "Wirkung nicht bestätigt.",
                "Fehlerursache prüfen; keine weitere automatische Wiederholung.");
        }

        await _store.CompleteActionAsync(incident.Id, actionId, DateTimeOffset.UtcNow,
            execution.Succeeded, execution.Result, execution.Effect, token).ConfigureAwait(false);
        if (_auditTrail is not null)
            await _auditTrail.RecordAsync(AetherAuditKind.Verification, governance.ActionId,
                governance.Source, execution.Effect, governance.Risk, execution.Succeeded,
                DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        var resolved = await _store.SetStateAsync(incident.Id,
            execution.Succeeded ? GuardianCaseState.AutomaticallyResolved : GuardianCaseState.ApprovalRequired,
            execution.Succeeded ? null : execution.PendingDecision ?? "Wiederherstellung manuell prüfen.",
            execution.Succeeded ? execution.Result : null, execution.Effect,
            DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        var summarySucceeded = false;
        if (_summarize is not null)
        {
            try
            {
                var summary = await _summarize(resolved, token).ConfigureAwait(false);
                await _store.SetAiSummaryAsync(resolved.Id, summary, token).ConfigureAwait(false);
                resolved = resolved with { AiSummary = summary };
                summarySucceeded = true;
            }
            catch (Exception ex) when (IsRecoverableFailure(ex) || ex is FabricResourceException or FabricContractException)
            {
                Trace.TraceWarning("Guardian-KI-Zusammenfassung fehlgeschlagen: {0}", ex);
            }
        }
        if (_escalate is not null &&
            (!execution.Succeeded || resolved.Severity is GuardianCaseSeverity.High or GuardianCaseSeverity.Critical ||
             resolved.State == GuardianCaseState.ApprovalRequired))
        {
            try { await _escalate(resolved, token).ConfigureAwait(false); }
            catch (Exception ex) when (IsRecoverableFailure(ex))
            {
                Trace.TraceWarning("Guardian-Falleskalation lokal zwischengespeichert/erneut versuchen: {0}", ex);
            }
        }
        _statusChanged(execution.Succeeded
            ? summarySucceeded
                ? "Guardian: AETHER-Maßnahme erfolgreich; Wirkungskontrolle und lokale Phi-Zusammenfassung bestätigt."
                : "Guardian: AETHER-Maßnahme erfolgreich; Wirkung bestätigt. KI-Zusammenfassung konnte nicht erstellt werden."
            : "Guardian: AETHER-Maßnahme fehlgeschlagen; Benutzerentscheidung erforderlich.");
        }
        finally { ExitRecovery(); }
    }

    private async Task RecordEventBestEffortAsync(string kind, string detail, CancellationToken token)
    {
        try { await RecordEventAsync(kind, detail, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.TraceError("Guardian-Wächterbeleg konnte nicht gespeichert werden: {0}", ex);
        }
    }

    private async Task EndRunAsync(string reason)
    {
        if (_runId is not { } runId) return;
        _runId = null;
        await _store.EndRunAsync(runId, DateTimeOffset.UtcNow, reason, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task WaitAsync(TimeSpan interval, CancellationToken token)
    {
        try { await _wake.WaitAsync(interval, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
    }

    private static bool IsRecoverableFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.ComponentModel.Win32Exception or TimeoutException or System.Net.Http.HttpRequestException or
            System.Text.Json.JsonException or LocalOllamaRuntimeException;

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    internal bool TryBeginRestartPreparation()
    {
        lock (_sync)
        {
            if (_restartPreparation || _activeRecoveryCount != 0) return false;
            _restartPreparation = true;
            return true;
        }
    }

    internal void EndRestartPreparation()
    {
        lock (_sync) _restartPreparation = false;
    }

    private bool TryEnterRecovery()
    {
        lock (_sync)
        {
            if (_restartPreparation) return false;
            _activeRecoveryCount++;
            return true;
        }
    }

    private void ExitRecovery()
    {
        lock (_sync) _activeRecoveryCount--;
    }

    private static bool? ReadInstallationState()
    {
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning("Guardian-Installationspause nicht messbar: {0}", ex.GetType().Name);
            return null;
        }
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (InstallationProcesses.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase))
                        return true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Trace.TraceWarning("Guardian-Prozessstatus nicht messbar: {0}", ex.GetType().Name);
                    return null;
                }
            }
            return false;
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static bool? ReadFullscreenState()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || !GetWindowRect(window, out var rectangle)) return null;
        try
        {
            var screen = Screen.FromHandle(window);
            var bounds = screen.Bounds;
            return rectangle.Left <= bounds.Left && rectangle.Top <= bounds.Top &&
                rectangle.Right >= bounds.Right && rectangle.Bottom >= bounds.Bottom;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            Trace.TraceWarning("Guardian-Vollbildstatus nicht messbar: {0}", ex.GetType().Name);
            return null;
        }
    }

    private sealed record PowerTransition(string Kind, string Detail, bool Suspended);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);
}
