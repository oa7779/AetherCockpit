using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Immutable;
using AetherOperations;

namespace SystemCockpit.Services;

internal enum AetherActionRisk { L0ReadOnly, L1SafeRepair, L2SystemChange, L3PrivilegedSecurity }
internal enum AetherApprovalSource { None, LocalUser, Server, Automated }
internal enum AetherAuditKind
{
    Observation, Diagnosis, RepairOffered, AutomaticRepair, UserAction, UserApproval, UserRejection, ApprovalBlocked,
    PrivilegedAction, Verification, Rollback, Restart
}
internal enum AetherRestartNeed { None, Recommended, Required }
internal enum AetherRestartChoice { RestartNow, Later, NotToday }

internal sealed record AetherManagedRepairContract(
    string ActionId,
    string Category,
    string Source,
    string Cause,
    string Diagnosis,
    AetherActionRisk Risk,
    ImmutableArray<string> Preconditions,
    bool RequiresAdmin,
    bool RequiresUserApproval,
    bool AutomaticallyAllowed,
    bool Reversible,
    string Execution,
    string Verification,
    string Rollback,
    bool AuditRequired,
    WindowsUpdateSelection? UpdateSelection);

internal sealed record AetherApprovalContext(
    AetherApprovalSource ApprovalSource,
    bool ElevationGranted,
    bool AutomaticRepairEnabled,
    bool ServerRequested);

internal sealed record AetherApprovalDecision(
    bool AllowedAutomatically,
    bool RequiresUserApproval,
    bool RequiresElevation,
    bool Forbidden,
    string Reason)
{
    internal bool CanExecute => !RequiresUserApproval && !RequiresElevation && !Forbidden;
}

internal sealed record AetherAuditEntry(
    int Sequence,
    DateTimeOffset At,
    AetherAuditKind Kind,
    string ActionId,
    string Source,
    string Detail,
    AetherActionRisk Risk,
    bool? Succeeded,
    string PreviousHash,
    string Hash);

internal static class AetherRepairCatalog
{
    private sealed record Definition(string Category, AetherActionRisk Risk,
        bool RequiresAdmin, bool RequiresUserApproval, bool AutomaticallyAllowed,
        bool Reversible, string Execution, string Verification, string Rollback,
        ImmutableArray<string> Preconditions);

    private static readonly ImmutableDictionary<string, Definition> Definitions =
        new Dictionary<string, Definition>(StringComparer.Ordinal)
        {
            ["health.read"] = new("Health", AetherActionRisk.L0ReadOnly, false, false, true, true,
                "Vorhandene lokale Beobachtungen lesen.", "Snapshot-Zeitpunkt und Quelle prüfen.",
                "Keine Änderung erforderlich.", ["Lokaler Provider verfügbar."]),
            ["aether.runtime.restart"] = new("AETHER Runtime", AetherActionRisk.L1SafeRepair, false, false, true, true,
                "Nur den nachweislich AETHER-eigenen Runtimeprozess neu starten.",
                "Lease, Prozessbesitz, Loopback-Listener und Store erneut messen.",
                "Vorherigen AETHER-Runtimezustand wiederherstellen, sofern der Handler dies bestätigt.",
                ["Besitzer- und Leaseprüfung erfolgreich.", "Benutzer hat Guardian-Recovery aktiviert."]),
            ["aether.server.reconnect"] = new("AETHER Server", AetherActionRisk.L1SafeRepair, false, false, true, true,
                "Nur die bestehende AETHER-Serververbindung erneut aufbauen.",
                "Authentifizierten Status über den vorhandenen Managervertrag erneut prüfen.",
                "Keine Windows- oder Netzwerkparameter ändern; Verbindung geschlossen lassen.",
                ["Vorhandener Managervertrag ist konfiguriert.", "Benutzer hat Guardian-Recovery aktiviert."]),
            ["network.dns-cache-clear"] = new("Netzwerk", AetherActionRisk.L2SystemChange, false, true, false, false,
                "Den Windows-DNS-Clientcache über den festen Kataloghandler leeren.",
                "DNS-Probe erneut ausführen und Vorher-/Nachherzustand vergleichen.",
                "Cache wird durch erneute Auflösung neu aufgebaut.", ["DNS-Differentialdiagnose bestätigt."]),
            ["windows.update.install"] = new("Windows Update", AetherActionRisk.L3PrivilegedSecurity, true, true, false, false,
                "Nur ein exakt geprüfter Windows-Updatevertrag darf installieren.",
                "Updateinventar und Neustartmarker erneut lesen.", "Kein generischer Rollback verfügbar.",
                ["Exakte Update-ID, Revision und EULA-Prüfsumme freigegeben."]),
            ["driver.install"] = new("Treiber", AetherActionRisk.L3PrivilegedSecurity, true, true, false, false,
                "Nur ein explizit ausgewähltes, signiertes Treiberpaket darf installiert werden.",
                "PnP-Status und Treiberversion erneut lesen.", "Kein generischer Rollback verfügbar.",
                ["Paketmanifest und Herausgeberprüfung erfolgreich."]),
            ["windows.restart"] = new("Windows", AetherActionRisk.L3PrivilegedSecurity, true, true, false, false,
                "Windows nach ausdrücklicher lokaler Bestätigung neu starten.",
                "Neustartgrund vor dem Aufruf erneut verifizieren.", "Neustart ist nicht rückgängig zu machen.",
                ["AETHER-Aktionen abgeschlossen und Zustand persistiert."]),
            ["aether.install"] = new("AETHER Setup", AetherActionRisk.L3PrivilegedSecurity, true, true, false, true,
                "Nur den signierten AETHER-Setupvertrag ausführen.", "Installation mit Health Check verifizieren.",
                "Vorherige Installation über den vorhandenen Setup-Rollbackpfad wiederherstellen.",
                ["Manifest, Signatur und Zielversion geprüft."]),
            ["aether.upgrade"] = new("AETHER Setup", AetherActionRisk.L3PrivilegedSecurity, true, true, false, true,
                "Nur das signierte AETHER-Upgrade ausführen.", "Neue Version und Benutzerzustand verifizieren.",
                "Vorherige Programmdateien und Settingsbackup wiederherstellen.",
                ["Manifest, Signatur und Settingsbackup geprüft."]),
            ["aether.repair"] = new("AETHER Setup", AetherActionRisk.L3PrivilegedSecurity, true, true, false, true,
                "Nur die vorhandene AETHER-Reparatur ausführen.", "Komponentenmanifest und Health Snapshot prüfen.",
                "Vorherige versionierte Installation wiederherstellen.",
                ["Installationsidentität und Rollbackdaten geprüft."]),
            ["aether.uninstall"] = new("AETHER Setup", AetherActionRisk.L3PrivilegedSecurity, true, true, false, false,
                "Nur den registrierten AETHER-Uninstaller ausführen.", "Programmdateien und verwaltete Verknüpfungen prüfen.",
                "Deinstallation ist nicht automatisch umkehrbar.",
                ["Benutzerbestätigung und Datensicherung liegen vor."])
        }.ToImmutableDictionary(StringComparer.Ordinal);

    internal static AetherManagedRepairContract Create(string actionId, string source,
        string cause, string diagnosis, WindowsUpdateSelection? updateSelection = null)
    {
        if (!Definitions.TryGetValue(actionId, out var definition))
            throw new ArgumentException("Managed Action ist nicht im festen AETHER-Katalog.", nameof(actionId));
        if (string.IsNullOrWhiteSpace(source) || source.Length > 128 ||
            string.IsNullOrWhiteSpace(cause) || cause.Length > 2048 ||
            string.IsNullOrWhiteSpace(diagnosis) || diagnosis.Length > 2048)
            throw new ArgumentException("Managed Repair benötigt begrenzte Quellen- und Diagnosebelege.");
        if (actionId == "windows.update.install")
        {
            if (updateSelection is null || updateSelection.UpdateId == Guid.Empty ||
                updateSelection.Revision < 0 || !updateSelection.AcceptEula ||
                updateSelection.EulaHash is null || updateSelection.EulaHash.Length != 64 ||
                updateSelection.EulaHash.Any(character => !char.IsAsciiHexDigit(character)))
                throw new ArgumentException(
                    "Windows Update requires the exact locally approved ID, revision, and EULA hash.",
                    nameof(updateSelection));
        }
        else if (updateSelection is not null)
            throw new ArgumentException("Update selections are valid only for windows.update.install.",
                nameof(updateSelection));
        return new(actionId, definition.Category, source, cause, diagnosis, definition.Risk,
            definition.Preconditions, definition.RequiresAdmin, definition.RequiresUserApproval,
            definition.AutomaticallyAllowed, definition.Reversible, definition.Execution,
            definition.Verification, definition.Rollback, AuditRequired: true, updateSelection);
    }

    internal static AetherApprovalDecision Decide(string actionId, AetherApprovalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!Definitions.TryGetValue(actionId, out var action))
            return new(false, false, false, true, "Unbekannte ActionId ist verboten.");

        var localApproval = context.ApprovalSource == AetherApprovalSource.LocalUser;
        if (action.Risk == AetherActionRisk.L0ReadOnly)
            return new(true, false, false, false, "Read-only-Beobachtung ist zulässig.");
        if (action.Risk == AetherActionRisk.L1SafeRepair)
        {
            if (action.AutomaticallyAllowed && action.Reversible &&
                (actionId is "aether.runtime.restart" or "aether.server.reconnect") &&
                context.AutomaticRepairEnabled && !context.ServerRequested)
                return new(true, false, false, false,
                    "Explizit aktivierte, reversible AETHER-eigene Maßnahme.");
            if (!localApproval)
                return new(false, true, false, false,
                    "Lokale Benutzerfreigabe erforderlich; Serveraufträge ersetzen sie nicht.");
        }
        if (action.RequiresUserApproval && !localApproval)
            return new(false, true, false, false,
                context.ServerRequested || context.ApprovalSource == AetherApprovalSource.Server
                    ? "Serverauftrag ersetzt keine lokale Benutzerfreigabe."
                    : "Lokale Benutzerfreigabe erforderlich.");
        if (action.RequiresAdmin && !context.ElevationGranted)
            return new(false, false, true, false, "UAC/Elevation erforderlich.");
        return new(false, false, false, false, "Lokale Freigabe und erforderliche Rechte liegen vor.");
    }
}

internal enum AetherManagedExecutionState
{
    ApprovalRequired, ElevationRequired, Forbidden, ConditionChanged,
    Completed, RolledBack, Failed
}

internal sealed record AetherActionCheck(bool Passed, string Detail);

internal sealed record AetherManagedExecutionResult(
    string ActionId,
    AetherManagedExecutionState State,
    string Detail,
    string? ErrorCode = null);

internal interface IAetherManagedActionHandler
{
    string ActionId { get; }
    Task<AetherActionCheck> RecheckAsync(AetherManagedRepairContract contract,
        CancellationToken token);
    Task ExecuteAsync(AetherManagedRepairContract contract, CancellationToken token);
    Task<AetherActionCheck> VerifyAsync(AetherManagedRepairContract contract,
        CancellationToken token);
    Task RollbackAsync(AetherManagedRepairContract contract, CancellationToken token);
    Task<AetherActionCheck> VerifyRollbackAsync(AetherManagedRepairContract contract,
        CancellationToken token);
}

internal sealed class AetherManagedActionCoordinator
{
    private readonly IReadOnlyDictionary<string, IAetherManagedActionHandler> _handlers;
    private readonly AetherAuditTrail _audit;

    internal AetherManagedActionCoordinator(IEnumerable<IAetherManagedActionHandler> handlers,
        AetherAuditTrail audit)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        var registered = handlers.ToArray();
        if (registered.Any(handler => handler is null || string.IsNullOrWhiteSpace(handler.ActionId) ||
            handler.ActionId.Length > 128))
            throw new ArgumentException("Managed Action Handler benötigt eine begrenzte ActionId.",
                nameof(handlers));
        if (registered.Select(handler => handler.ActionId).Distinct(StringComparer.Ordinal).Count() !=
            registered.Length)
            throw new ArgumentException("Managed Action Handler-IDs müssen eindeutig sein.",
                nameof(handlers));
        _handlers = registered.ToDictionary(handler => handler.ActionId, StringComparer.Ordinal);
    }

    internal async Task<AetherManagedExecutionResult> ExecuteAsync(
        AetherManagedRepairContract contract, AetherApprovalContext approval,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(approval);
        var canonical = AetherRepairCatalog.Create(contract.ActionId, contract.Source,
            contract.Cause, contract.Diagnosis, contract.UpdateSelection);
        if (contract != canonical)
            throw new InvalidDataException("Managed Action Vertrag weicht vom festen Katalog ab.");
        if (!_handlers.TryGetValue(contract.ActionId, out var handler))
            throw new InvalidOperationException("Für diese ActionId ist kein Produkt-Handler registriert.");

        await _audit.RecordAsync(AetherAuditKind.Diagnosis, contract.ActionId, contract.Source,
            contract.Diagnosis, contract.Risk, true, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        await _audit.RecordAsync(AetherAuditKind.RepairOffered, contract.ActionId, contract.Source,
            contract.Cause, contract.Risk, null, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        var decision = AetherRepairCatalog.Decide(contract.ActionId, approval);
        if (decision.Forbidden)
        {
            await RecordBlockedAsync(contract, decision.Reason, token).ConfigureAwait(false);
            return new(contract.ActionId, AetherManagedExecutionState.Forbidden, decision.Reason);
        }
        if (decision.RequiresUserApproval)
        {
            await RecordBlockedAsync(contract, decision.Reason, token).ConfigureAwait(false);
            return new(contract.ActionId, AetherManagedExecutionState.ApprovalRequired, decision.Reason);
        }
        if (decision.RequiresElevation)
        {
            await RecordBlockedAsync(contract, decision.Reason, token).ConfigureAwait(false);
            return new(contract.ActionId, AetherManagedExecutionState.ElevationRequired, decision.Reason);
        }
        if (!decision.CanExecute)
            throw new InvalidOperationException("Approval Policy hat keinen ausführbaren Zustand geliefert.");

        if (approval.ApprovalSource == AetherApprovalSource.LocalUser)
            await _audit.RecordAsync(AetherAuditKind.UserApproval, contract.ActionId, contract.Source,
                "Lokale Freigabe für den konkreten Katalogvertrag.", contract.Risk, true,
                DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        await _audit.RecordAsync(decision.AllowedAutomatically
                ? AetherAuditKind.AutomaticRepair : AetherAuditKind.PrivilegedAction,
            contract.ActionId, contract.Source, contract.Execution, contract.Risk, null,
            DateTimeOffset.UtcNow, token).ConfigureAwait(false);

        var recheck = await handler.RecheckAsync(contract, token).ConfigureAwait(false);
        ValidateCheck(recheck);
        await RecordVerificationAsync(contract, "Vorbedingung: " + recheck.Detail,
            recheck.Passed, token).ConfigureAwait(false);
        if (!recheck.Passed)
            return new(contract.ActionId, AetherManagedExecutionState.ConditionChanged,
                "Befund hat sich vor Ausführung geändert; keine Aktion ausgeführt.");

        try
        {
            await handler.ExecuteAsync(contract, token).ConfigureAwait(false);
            var verification = await handler.VerifyAsync(contract, token).ConfigureAwait(false);
            ValidateCheck(verification);
            await RecordVerificationAsync(contract, verification.Detail,
                verification.Passed, token).ConfigureAwait(false);
            if (verification.Passed)
                return new(contract.ActionId, AetherManagedExecutionState.Completed,
                    verification.Detail);
            return await RollbackAsync(contract, handler,
                "Nachprüfung fehlgeschlagen: " + verification.Detail, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (contract.Reversible)
                await RollbackAsync(contract, handler, "Aktion abgebrochen.", CancellationToken.None)
                    .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (IsHandlerFailure(ex))
        {
            await RecordVerificationAsync(contract,
                "Handlerfehler: " + ex.GetType().Name, false, CancellationToken.None)
                .ConfigureAwait(false);
            if (contract.Reversible)
                return await RollbackAsync(contract, handler,
                    "Aktion fehlgeschlagen: " + ex.GetType().Name, CancellationToken.None)
                    .ConfigureAwait(false);
            return new(contract.ActionId, AetherManagedExecutionState.Failed,
                "Aktion fehlgeschlagen; kein automatischer Rollbackvertrag vorhanden.",
                ex.GetType().Name);
        }
    }

    private async Task<AetherManagedExecutionResult> RollbackAsync(
        AetherManagedRepairContract contract, IAetherManagedActionHandler handler,
        string cause, CancellationToken token)
    {
        await _audit.RecordAsync(AetherAuditKind.Rollback, contract.ActionId, contract.Source,
            cause, contract.Risk, null, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        try
        {
            await handler.RollbackAsync(contract, token).ConfigureAwait(false);
            var verification = await handler.VerifyRollbackAsync(contract, token).ConfigureAwait(false);
            ValidateCheck(verification);
            await RecordVerificationAsync(contract,
                "Rollback-Nachprüfung: " + verification.Detail, verification.Passed, token)
                .ConfigureAwait(false);
            return verification.Passed
                ? new(contract.ActionId, AetherManagedExecutionState.RolledBack, verification.Detail)
                : new(contract.ActionId, AetherManagedExecutionState.Failed,
                    "Rollback ausgeführt, aber nicht verifiziert: " + verification.Detail,
                    "RollbackVerificationFailed");
        }
        catch (Exception ex) when (IsHandlerFailure(ex))
        {
            await _audit.RecordAsync(AetherAuditKind.Verification, contract.ActionId, contract.Source,
                "Rollback fehlgeschlagen: " + ex.GetType().Name, contract.Risk, false,
                DateTimeOffset.UtcNow, token).ConfigureAwait(false);
            return new(contract.ActionId, AetherManagedExecutionState.Failed,
                "Rollback konnte nicht abgeschlossen und verifiziert werden.", ex.GetType().Name);
        }
    }

    private Task RecordBlockedAsync(AetherManagedRepairContract contract, string reason,
        CancellationToken token) =>
        _audit.RecordAsync(AetherAuditKind.ApprovalBlocked, contract.ActionId, contract.Source,
            reason, contract.Risk, false, DateTimeOffset.UtcNow, token);

    private Task RecordVerificationAsync(AetherManagedRepairContract contract, string detail,
        bool succeeded, CancellationToken token) =>
        _audit.RecordAsync(AetherAuditKind.Verification, contract.ActionId, contract.Source,
            detail, contract.Risk, succeeded, DateTimeOffset.UtcNow, token);

    private static void ValidateCheck(AetherActionCheck? check)
    {
        if (check is null || string.IsNullOrWhiteSpace(check.Detail) || check.Detail.Length > 2048)
            throw new InvalidDataException("Action Handler lieferte keinen gültigen Prüfbeleg.");
    }

    private static bool IsHandlerFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidOperationException or
            TimeoutException or System.ComponentModel.Win32Exception or CryptographicException or
            JsonException;
}

internal sealed class AetherAuditTrail
{
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    internal const int MaximumEntries = 4096;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _sync = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly string? _path;
    private readonly List<AetherAuditEntry> _entries = [];
    internal string? Error { get; private set; }

    internal AetherAuditTrail(string? path = null)
    {
        _path = path is null ? null : Path.GetFullPath(path);
        try { Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Error = "AETHER Audit: " + ex.GetType().Name;
            Trace.TraceError("AETHER Audit konnte nicht geladen werden: {0}", ex);
        }
    }

    internal IReadOnlyList<AetherAuditEntry> Entries
    {
        get { lock (_sync) return _entries.ToArray(); }
    }

    internal async Task RecordAsync(AetherAuditKind kind, string actionId, string source,
        string detail, AetherActionRisk risk, bool? succeeded, DateTimeOffset at,
        CancellationToken token)
    {
        if (!Enum.IsDefined(kind) || !Enum.IsDefined(risk) || at == default ||
            string.IsNullOrWhiteSpace(actionId) || actionId.Length > 128 ||
            string.IsNullOrWhiteSpace(source) || source.Length > 128 ||
            string.IsNullOrWhiteSpace(detail) || detail.Length > 2048)
            throw new ArgumentException("Auditbeleg ist ungültig oder überschreitet das Speicherbudget.");
        if (Error is not null)
            throw new InvalidDataException("AETHER Audit ist fehlerhaft; keine neue Aktion wird ohne Audit ausgeführt.");
        await _writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                var previous = _entries.LastOrDefault()?.Hash ?? "";
                var entry = new AetherAuditEntry(_entries.Count, at, kind, actionId, source,
                    detail, risk, succeeded, previous, "");
                _entries.Add(entry with { Hash = Hash(entry) });
                TrimCore(DateTimeOffset.UtcNow - Retention);
            }
            if (_path is not null)
                await PersistAsync(token).ConfigureAwait(false);
            Error = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Error = "AETHER Audit: " + ex.GetType().Name;
            throw;
        }
        finally { _writeGate.Release(); }
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        var info = new FileInfo(_path);
        if (info.Length > 4_194_304)
            throw new InvalidDataException("AETHER Audit überschreitet das Größenlimit.");
        var entries = JsonSerializer.Deserialize<AetherAuditEntry[]>(File.ReadAllText(_path), JsonOptions)
            ?? throw new InvalidDataException("AETHER Auditdatei ist leer.");
        if (entries.Length > MaximumEntries)
            throw new InvalidDataException("AETHER Audit überschreitet das Eintragslimit.");
        var previous = "";
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            if (entry.Sequence != index || entry.PreviousHash != previous || entry.Hash != Hash(entry) ||
                entry.At == default || !Enum.IsDefined(entry.Kind) || !Enum.IsDefined(entry.Risk) ||
                string.IsNullOrWhiteSpace(entry.ActionId) || string.IsNullOrWhiteSpace(entry.Source) ||
                string.IsNullOrWhiteSpace(entry.Detail))
                throw new InvalidDataException("AETHER Audit-Hashkette ist beschädigt.");
            previous = entry.Hash;
        }
        lock (_sync)
        {
            _entries.AddRange(entries.Where(item => item.At >= DateTimeOffset.UtcNow - Retention));
            TrimCore(DateTimeOffset.UtcNow - Retention);
        }
    }

    private async Task PersistAsync(CancellationToken token)
    {
        AetherAuditEntry[] entries;
        lock (_sync) entries = _entries.ToArray();
        var path = _path ?? throw new InvalidOperationException("AETHER Auditpfad ist nicht konfiguriert.");
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory))
            throw new IOException("AETHER Auditpfad hat kein Verzeichnis.");
        Directory.CreateDirectory(directory);
        var temporary = path + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(entries, JsonOptions);
            if (bytes.Length > 4_194_304)
                throw new InvalidDataException("AETHER Audit überschreitet das Dateigrößenlimit.");
            await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private void TrimCore(DateTimeOffset cutoff)
    {
        _entries.RemoveAll(item => item.At < cutoff);
        if (_entries.Count > MaximumEntries)
            _entries.RemoveRange(0, _entries.Count - MaximumEntries);
        for (var index = 0; index < _entries.Count; index++)
        {
            var previous = index == 0 ? "" : _entries[index - 1].Hash;
            var entry = _entries[index] with { Sequence = index, PreviousHash = previous, Hash = "" };
            _entries[index] = entry with { Hash = Hash(entry) };
        }
    }

    private static string Hash(AetherAuditEntry entry) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            entry with { Hash = "" }, JsonOptions)));
}

internal sealed record AetherRestartSnapshot(
    AetherRestartNeed Need,
    IReadOnlyList<string> Reasons,
    DateTimeOffset EvaluatedAt);

internal interface IAetherWindowsRestartHandler
{
    Task<bool> RequestRestartAsync(string reason, CancellationToken token);
}

internal sealed class AetherRestartCoordinator
{
    private readonly IAetherWindowsRestartHandler _restartHandler;
    private readonly Func<CancellationToken, Task<AetherActionCheck>> _prepare;
    private readonly Func<CancellationToken, Task> _restore;

    internal AetherRestartCoordinator(IAetherWindowsRestartHandler restartHandler,
        Func<CancellationToken, Task<AetherActionCheck>>? prepare = null,
        Func<CancellationToken, Task>? restore = null)
    {
        _restartHandler = restartHandler ?? throw new ArgumentNullException(nameof(restartHandler));
        _prepare = prepare ?? (_ => Task.FromResult(new AetherActionCheck(true,
            "Fake restart has no application preparation.")));
        _restore = restore ?? (_ => Task.CompletedTask);
    }

    internal AetherRestartSnapshot Evaluate(AetherSystemHealthSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var restart = snapshot.Observations.GetValueOrDefault("windows.restart");
        var reasons = snapshot.Observations.Values
            .Where(item => item.Classification == AetherHealthClassification.RestartRequired)
            .Select(item => $"{item.Source}: {item.Cause}")
            .Distinct(StringComparer.Ordinal).Take(32).ToArray();
        var need = restart?.Classification == AetherHealthClassification.RestartRequired ||
            reasons.Length > 0 ? AetherRestartNeed.Required :
            snapshot.Observations.Values.Any(item =>
                item.Key == "windows.updates" &&
                item.Classification == AetherHealthClassification.ActionRecommended)
                ? AetherRestartNeed.Recommended : AetherRestartNeed.None;
        return new(need, reasons, DateTimeOffset.UtcNow);
    }

    internal async Task<bool> RequestRestartAsync(AetherRestartSnapshot state,
        AetherRestartChoice choice, AetherApprovalContext approval,
        AetherAuditTrail audit, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(audit);
        if (choice != AetherRestartChoice.RestartNow)
        {
            await audit.RecordAsync(AetherAuditKind.UserRejection,
                "windows.restart", "Local UI", choice.ToString(), AetherActionRisk.L3PrivilegedSecurity,
                false, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
            return false;
        }
        if (state.Need != AetherRestartNeed.Required)
            throw new InvalidOperationException("Neustart nur bei bestätigtem Neustartgrund anbieten.");
        var decision = AetherRepairCatalog.Decide("windows.restart", approval);
        if (decision.Forbidden || decision.RequiresUserApproval ||
            approval.ApprovalSource != AetherApprovalSource.LocalUser || !decision.RequiresElevation)
            throw new UnauthorizedAccessException(decision.Reason);
        await audit.RecordAsync(AetherAuditKind.UserApproval, "windows.restart", "Local UI",
            "Explizite lokale Neustartbestätigung.", AetherActionRisk.L3PrivilegedSecurity,
            true, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        var preparation = await _prepare(token).ConfigureAwait(false);
        if (preparation is null || string.IsNullOrWhiteSpace(preparation.Detail) ||
            preparation.Detail.Length > 2048)
            throw new InvalidDataException("Neustartvorbereitung lieferte keinen gültigen Prüfbeleg.");
        await audit.RecordAsync(AetherAuditKind.Verification, "windows.restart", "AETHER",
            "Vorbereitung: " + preparation.Detail, AetherActionRisk.L3PrivilegedSecurity,
            preparation.Passed, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        if (!preparation.Passed)
        {
            await _restore(token).ConfigureAwait(false);
            throw new InvalidOperationException("Neustartvorbereitung blockiert: " + preparation.Detail);
        }
        var reason = string.Join("; ", state.Reasons.Take(8))
            .Where(character => !char.IsControl(character)).Take(512).ToArray();
        if (reason.Length == 0)
        {
            await _restore(CancellationToken.None).ConfigureAwait(false);
            throw new InvalidDataException("Neustart benötigt mindestens einen belegten Grund.");
        }
        bool scheduled;
        var restoreRequired = true;
        try
        {
            await audit.RecordAsync(AetherAuditKind.PrivilegedAction, "windows.restart",
                "AETHER Maintenance Host",
                "UAC-geschützte, fest allowlistete Neustartanfrage wird gestartet.",
                AetherActionRisk.L3PrivilegedSecurity, null, DateTimeOffset.UtcNow, token)
                .ConfigureAwait(false);
            scheduled = await _restartHandler.RequestRestartAsync(new string(reason), token)
                .ConfigureAwait(false);
            restoreRequired = !scheduled;
        }
        finally
        {
            if (restoreRequired)
                await _restore(CancellationToken.None).ConfigureAwait(false);
        }
        if (!scheduled)
        {
            await audit.RecordAsync(AetherAuditKind.UserRejection, "windows.restart", "AETHER Maintenance Host",
                "UAC oder die separate Neustartbestätigung wurde abgelehnt.",
                AetherActionRisk.L3PrivilegedSecurity, false, DateTimeOffset.UtcNow, token)
                .ConfigureAwait(false);
            return false;
        }
        await audit.RecordAsync(AetherAuditKind.Restart, "windows.restart", "AETHER Maintenance Host",
            "Der freigegebene Windows-Neustart wurde mit Vorlauf geplant.",
            AetherActionRisk.L3PrivilegedSecurity, true, DateTimeOffset.UtcNow, token)
            .ConfigureAwait(false);
        return true;
    }
}
