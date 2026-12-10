using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SystemCockpit.Services;

internal enum GuardianCaseSeverity { Informational, Low, Medium, High, Critical }
internal enum GuardianCaseState { Active, AutomaticallyResolved, ApprovalRequired, RestartPending, Closed }
internal enum GuardianActionId
{
    RestartAetherRuntime,
    ReconnectAetherServer,
    RebuildAetherCache,
    RerunNetworkDiagnostics,
    RecommendRestart,
    SuggestWindowsTroubleshooter,
    SuggestSfc,
    SuggestDism
}

internal sealed record GuardianCaseEvidence(DateTimeOffset ObservedAt, string Source, string Summary,
    IReadOnlyDictionary<string, string> Values);

internal sealed record GuardianCaseAction(Guid Id, GuardianActionId Action, string OccurrenceId,
    DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, bool Automatic, bool? Succeeded,
    string Result, int Attempt);

internal sealed record GuardianCase(
    string Id,
    string CorrelationKey,
    GuardianCaseState State,
    DateTimeOffset StartedAt,
    DateTimeOffset LastFindingAt,
    GuardianCaseSeverity Severity,
    IReadOnlyList<string> Components,
    string LastFinding,
    IReadOnlyList<GuardianCaseEvidence> Evidence,
    string? SuspectedCause,
    double? Confidence,
    IReadOnlyList<GuardianCaseAction> Actions,
    string? Effect,
    int Repeats,
    int Relapses,
    string? PendingDecision,
    string? AiSummary,
    DateTimeOffset? ClosedAt,
    string? Outcome,
    string LastOccurrenceId);

internal sealed record GuardianWatchRun(Guid Id, DateTimeOffset StartedAt, DateTimeOffset? EndedAt,
    string? EndReason, int SamplingIntervalSeconds = 30, int DeepProbeIntervalMinutes = 15);

internal sealed record GuardianWatchEvent(Guid RunId, DateTimeOffset At, string Kind, string Detail);

internal sealed record GuardianNetworkHistoryPoint(DateTimeOffset CapturedAt, string? AdapterId,
    string? Gateway, bool? Vpn, GuardianNetworkAvailability AdapterState,
    GuardianNetworkAvailability GatewayState, double? GatewayMilliseconds,
    GuardianNetworkAvailability DnsState, double? DnsMilliseconds,
    GuardianNetworkAvailability InternetState, double? InternetMilliseconds,
    GuardianNetworkAvailability TargetDnsState, double? TargetDnsMilliseconds,
    GuardianNetworkAvailability TargetState, double? TargetMilliseconds,
    GuardianNetworkAvailability TrafficState, double? TrafficMegabitsPerSecond,
    GuardianNetworkFaultDomain FaultDomain, string Assessment);

internal sealed record GuardianFindingObservation(string CorrelationKey, string OccurrenceId,
    DateTimeOffset ObservedAt, GuardianCaseSeverity Severity, IReadOnlyList<string> Components,
    string Summary, IReadOnlyList<GuardianCaseEvidence> Evidence, string? SuspectedCause, double? Confidence);

internal sealed record GuardianRuntimeRecoveryResult(int PreviousProcessId, int ProcessId, Uri Endpoint,
    string ApiVersion, string ModelId, string ModelDigest, string ModelState, bool ModelReady);

internal sealed class GuardianCaseStore
{
    private const int Schema = 1;
    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private const int MaximumCases = 512;
    private const int MaximumEvidencePerCase = 64;
    private const int MaximumActionsPerCase = 32;
    private const int MaximumRuns = 64;
    private const int MaximumWatchEvents = 256;
    private const int MaximumNetworkSamples = 2880;
    private static readonly TimeSpan ClosedRetention = TimeSpan.FromDays(90);
    private static readonly TimeSpan RelapseWindow = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Ledger? _ledger;

    internal GuardianCaseStore(string path) => _path = Path.GetFullPath(path);

    internal static GuardianCaseStore Default() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AetherCockpit", "Guardian", "cases.json"));

    internal async Task<IReadOnlyList<GuardianCase>> ReadCasesAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return (await LoadCoreAsync(token).ConfigureAwait(false)).Cases.ToArray(); }
        finally { _gate.Release(); }
    }

    internal async Task<GuardianCase> RecordFindingAsync(GuardianFindingObservation observation,
        CancellationToken token)
    {
        ValidateObservation(observation);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ledger = await LoadCoreAsync(token).ConfigureAwait(false);
            var cases = ledger.Cases.ToList();
            var activeIndex = cases.FindLastIndex(item => item.CorrelationKey == observation.CorrelationKey &&
                item.State is GuardianCaseState.Active or GuardianCaseState.ApprovalRequired or GuardianCaseState.RestartPending);
            if (activeIndex >= 0)
            {
                var existing = cases[activeIndex];
                var repeated = existing.LastOccurrenceId != observation.OccurrenceId;
                var updated = existing with
                {
                    LastFindingAt = observation.ObservedAt,
                    Severity = (GuardianCaseSeverity)Math.Max((int)existing.Severity, (int)observation.Severity),
                    Components = Merge(existing.Components, observation.Components, 32),
                    LastFinding = observation.Summary,
                    Evidence = MergeEvidence(existing.Evidence, observation.Evidence),
                    SuspectedCause = observation.SuspectedCause ?? existing.SuspectedCause,
                    Confidence = observation.Confidence ?? existing.Confidence,
                    Repeats = existing.Repeats + (repeated ? 1 : 0),
                    LastOccurrenceId = observation.OccurrenceId
                };
                cases[activeIndex] = updated;
                await SaveCoreAsync(ledger with { Cases = Compact(cases, observation.ObservedAt) }, token).ConfigureAwait(false);
                return updated;
            }

            var previousIndex = cases.FindLastIndex(item => item.CorrelationKey == observation.CorrelationKey &&
                item.ClosedAt is { } closedAt && observation.ObservedAt - closedAt <= RelapseWindow);
            GuardianCase created;
            if (previousIndex >= 0)
            {
                var previous = cases[previousIndex];
                created = previous with
                {
                    State = GuardianCaseState.Active,
                    LastFindingAt = observation.ObservedAt,
                    Severity = observation.Severity,
                    Components = observation.Components.ToArray(),
                    LastFinding = observation.Summary,
                    Evidence = observation.Evidence.TakeLast(MaximumEvidencePerCase).ToArray(),
                    SuspectedCause = observation.SuspectedCause,
                    Confidence = observation.Confidence,
                    Actions = previous.Actions,
                    Effect = null,
                    Repeats = previous.Repeats + 1,
                    Relapses = previous.Relapses + 1,
                    PendingDecision = null,
                    ClosedAt = null,
                    Outcome = null,
                    AiSummary = null,
                    LastOccurrenceId = observation.OccurrenceId
                };
                cases[previousIndex] = created;
            }
            else
            {
                created = new("GDN-" + Guid.NewGuid().ToString("N").ToUpperInvariant(),
                    observation.CorrelationKey, GuardianCaseState.Active, observation.ObservedAt,
                    observation.ObservedAt, observation.Severity, observation.Components.ToArray(),
                    observation.Summary, observation.Evidence.TakeLast(MaximumEvidencePerCase).ToArray(),
                    observation.SuspectedCause, observation.Confidence, [], null, 0, 0, null,
                    null, null, null, observation.OccurrenceId);
                cases.Add(created);
            }
            await SaveCoreAsync(ledger with { Cases = Compact(cases, observation.ObservedAt) }, token).ConfigureAwait(false);
            return created;
        }
        finally { _gate.Release(); }
    }

    internal async Task<GuardianCase> RecordActionAsync(string caseId, GuardianCaseAction action,
        CancellationToken token)
    {
        ValidateAction(action);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ledger = await LoadCoreAsync(token).ConfigureAwait(false);
            var cases = ledger.Cases.ToList();
            var index = cases.FindIndex(item => item.Id == caseId);
            if (index < 0) throw new KeyNotFoundException("Guardian-Fall wurde nicht gefunden.");
            var existing = cases[index];
            if (existing.Actions.Count >= MaximumActionsPerCase)
                throw new InvalidOperationException("Das Maßnahmenjournal dieses Guardian-Falls ist ausgeschöpft.");
            if (existing.Actions.Any(item => item.Id == action.Id ||
                item.Action == action.Action && item.OccurrenceId == action.OccurrenceId))
                throw new InvalidOperationException("Diese Guardian-Maßnahme wurde für denselben Vorfall bereits begonnen.");
            var updated = existing with { Actions = existing.Actions.Append(action).ToArray() };
            cases[index] = updated;
            await SaveCoreAsync(ledger with { Cases = Compact(cases, DateTimeOffset.UtcNow) }, token).ConfigureAwait(false);
            return updated;
        }
        finally { _gate.Release(); }
    }

    internal async Task<GuardianCase> CompleteActionAsync(string caseId, Guid actionId,
        DateTimeOffset completedAt, bool succeeded, string result, string? effect, CancellationToken token)
    {
        if (actionId == Guid.Empty || completedAt == default || string.IsNullOrWhiteSpace(result) ||
            result.Length > 2048 || effect?.Length > 2048)
            throw new ArgumentException("Ungültiger Guardian-Maßnahmenabschluss.");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ledger = await LoadCoreAsync(token).ConfigureAwait(false);
            var cases = ledger.Cases.ToList();
            var caseIndex = cases.FindIndex(item => item.Id == caseId);
            if (caseIndex < 0) throw new KeyNotFoundException("Guardian-Fall wurde nicht gefunden.");
            var existing = cases[caseIndex];
            var actions = existing.Actions.ToArray();
            var actionIndex = Array.FindIndex(actions, item => item.Id == actionId);
            if (actionIndex < 0) throw new KeyNotFoundException("Guardian-Maßnahme wurde nicht gefunden.");
            var action = actions[actionIndex];
            if (action.CompletedAt is not null || completedAt < action.StartedAt)
                throw new InvalidOperationException("Guardian-Maßnahme ist bereits abgeschlossen oder die Zeitfolge ist ungültig.");
            actions[actionIndex] = action with
            {
                CompletedAt = completedAt,
                Succeeded = succeeded,
                Result = result
            };
            var updated = existing with { Actions = actions, Effect = effect ?? existing.Effect };
            cases[caseIndex] = updated;
            await SaveCoreAsync(ledger with { Cases = Compact(cases, completedAt) }, token).ConfigureAwait(false);
            return updated;
        }
        finally { _gate.Release(); }
    }

    internal async Task<GuardianCase> SetAiSummaryAsync(string caseId, string summary, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(summary) || summary.Length > 4096)
            throw new ArgumentException("Ungültige Guardian-KI-Zusammenfassung.");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ledger = await LoadCoreAsync(token).ConfigureAwait(false);
            var cases = ledger.Cases.ToList();
            var index = cases.FindIndex(item => item.Id == caseId);
            if (index < 0) throw new KeyNotFoundException("Guardian-Fall wurde nicht gefunden.");
            var updated = cases[index] with { AiSummary = summary };
            cases[index] = updated;
            await SaveCoreAsync(ledger with { Cases = Compact(cases, DateTimeOffset.UtcNow) }, token).ConfigureAwait(false);
            return updated;
        }
        finally { _gate.Release(); }
    }

    internal async Task<GuardianCase> SetStateAsync(string caseId, GuardianCaseState state,
        string? pendingDecision, string? outcome, string? effect, DateTimeOffset changedAt,
        CancellationToken token)
    {
        if (!Enum.IsDefined(state) || pendingDecision?.Length > 512 || outcome?.Length > 2048 || effect?.Length > 2048 ||
            changedAt == default)
            throw new ArgumentException("Ungültiger Guardian-Fallabschluss.");
        if (state == GuardianCaseState.ApprovalRequired && string.IsNullOrWhiteSpace(pendingDecision))
            throw new ArgumentException("Ein Freigabefall benötigt eine ausstehende Entscheidung.", nameof(pendingDecision));
        if ((state is GuardianCaseState.AutomaticallyResolved or GuardianCaseState.Closed) &&
            string.IsNullOrWhiteSpace(outcome))
            throw new ArgumentException("Ein abgeschlossener Guardian-Fall benötigt ein Ergebnis.", nameof(outcome));
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ledger = await LoadCoreAsync(token).ConfigureAwait(false);
            var cases = ledger.Cases.ToList();
            var index = cases.FindIndex(item => item.Id == caseId);
            if (index < 0) throw new KeyNotFoundException("Guardian-Fall wurde nicht gefunden.");
            var existing = cases[index];
            DateTimeOffset? closedAt = state is GuardianCaseState.AutomaticallyResolved or GuardianCaseState.Closed
                ? changedAt : null;
            var updated = existing with
            {
                State = state,
                PendingDecision = pendingDecision,
                Outcome = outcome,
                Effect = effect,
                ClosedAt = closedAt
            };
            cases[index] = updated;
            await SaveCoreAsync(ledger with { Cases = Compact(cases, changedAt) }, token).ConfigureAwait(false);
            return updated;
        }
        finally { _gate.Release(); }
    }

    internal async Task<int> CloseRecoveredCasesAsync(string correlationPrefix, DateTimeOffset closedAt,
        string outcome, string effect, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(correlationPrefix) || correlationPrefix.Length > 160 ||
            closedAt == default || string.IsNullOrWhiteSpace(outcome) || outcome.Length > 2048 ||
            string.IsNullOrWhiteSpace(effect) || effect.Length > 2048)
            throw new ArgumentException("Ungültiger Guardian-Wirkungsnachweis.");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ledger = await LoadCoreAsync(token).ConfigureAwait(false);
            var cases = ledger.Cases.ToArray();
            var closed = 0;
            for (var index = 0; index < cases.Length; index++)
            {
                var existing = cases[index];
                if (existing.ClosedAt is not null ||
                    !existing.CorrelationKey.StartsWith(correlationPrefix, StringComparison.Ordinal))
                    continue;
                cases[index] = existing with
                {
                    State = GuardianCaseState.Closed,
                    PendingDecision = null,
                    ClosedAt = closedAt,
                    Outcome = outcome,
                    Effect = effect
                };
                closed++;
            }
            if (closed > 0)
                await SaveCoreAsync(ledger with { Cases = Compact(cases, closedAt) }, token).ConfigureAwait(false);
            return closed;
        }
        finally { _gate.Release(); }
    }

    internal async Task<Guid> StartRunAsync(DateTimeOffset startedAt, CancellationToken token)
    {
        if (startedAt == default) throw new ArgumentException("Ungültiger Wächterstart.", nameof(startedAt));
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ledger = await LoadCoreAsync(token).ConfigureAwait(false);
            var runs = ledger.Runs.Select(run => run.EndedAt is null
                ? run with { EndedAt = startedAt, EndReason = "previous-instance-terminated" }
                : run).ToArray();
            var run = new GuardianWatchRun(Guid.NewGuid(), startedAt, null, null);
            await SaveCoreAsync(ledger with { Runs = runs.Append(run).TakeLast(MaximumRuns).ToArray() }, token).ConfigureAwait(false);
            return run.Id;
        }
        finally { _gate.Release(); }
    }

    internal async Task EndRunAsync(Guid runId, DateTimeOffset endedAt, string endReason,
        CancellationToken token)
    {
        if (runId == Guid.Empty || endedAt == default || string.IsNullOrWhiteSpace(endReason) || endReason.Length > 256)
            throw new ArgumentException("Ungültiger Wächterabschluss.");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ledger = await LoadCoreAsync(token).ConfigureAwait(false);
            var runs = ledger.Runs.ToArray();
            var index = Array.FindIndex(runs, run => run.Id == runId);
            if (index < 0) throw new KeyNotFoundException("Guardian-Wächterlauf wurde nicht gefunden.");
            if (runs[index].EndedAt is not null) throw new InvalidOperationException("Guardian-Wächterlauf wurde bereits beendet.");
            if (endedAt < runs[index].StartedAt) throw new ArgumentException("Wächterende liegt vor dem Start.", nameof(endedAt));
            runs[index] = runs[index] with { EndedAt = endedAt, EndReason = endReason };
            await SaveCoreAsync(ledger with { Runs = runs }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task RecordWatchEventAsync(GuardianWatchEvent watchEvent, CancellationToken token)
    {
        if (watchEvent is null || watchEvent.RunId == Guid.Empty || watchEvent.At == default ||
            string.IsNullOrWhiteSpace(watchEvent.Kind) || watchEvent.Kind.Length > 64 ||
            watchEvent.Kind.Any(char.IsControl) || string.IsNullOrWhiteSpace(watchEvent.Detail) ||
            watchEvent.Detail.Length > 512 || watchEvent.Detail.Any(char.IsControl))
            throw new ArgumentException("Ungültiger Guardian-Wächterbeleg.", nameof(watchEvent));
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ledger = await LoadCoreAsync(token).ConfigureAwait(false);
            if (ledger.Runs.All(run => run.Id != watchEvent.RunId))
                throw new KeyNotFoundException("Guardian-Wächterlauf wurde nicht gefunden.");
            await SaveCoreAsync(ledger with { Events = (ledger.Events ?? []).Append(watchEvent).TakeLast(MaximumWatchEvents).ToArray() },
                token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task<IReadOnlyList<GuardianWatchEvent>> ReadWatchEventsAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return (await LoadCoreAsync(token).ConfigureAwait(false)).Events?.ToArray() ?? []; }
        finally { _gate.Release(); }
    }

    internal async Task<IReadOnlyList<GuardianWatchRun>> ReadWatchRunsAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return (await LoadCoreAsync(token).ConfigureAwait(false)).Runs.ToArray(); }
        finally { _gate.Release(); }
    }

    internal async Task RecordNetworkSampleAsync(GuardianNetworkHistoryPoint sample, CancellationToken token)
    {
        ValidateNetworkSample(sample);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ledger = await LoadCoreAsync(token).ConfigureAwait(false);
            await SaveCoreAsync(ledger with
            {
                NetworkHistory = (ledger.NetworkHistory ?? []).Append(sample).TakeLast(MaximumNetworkSamples).ToArray()
            }, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task<IReadOnlyList<GuardianNetworkHistoryPoint>> ReadNetworkHistoryAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return (await LoadCoreAsync(token).ConfigureAwait(false)).NetworkHistory?.ToArray() ?? []; }
        finally { _gate.Release(); }
    }

    private async Task<Ledger> LoadCoreAsync(CancellationToken token)
    {
        if (_ledger is not null) return _ledger;
        if (!File.Exists(_path))
            return _ledger = new([], [], [], []);
        var info = new FileInfo(_path);
        if (info.Length > MaximumFileBytes)
            throw new InvalidDataException("Guardian-Fallarchiv überschreitet das Größenlimit.");
        await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var saved = await JsonSerializer.DeserializeAsync<Ledger>(stream, JsonOptions, token)
            .ConfigureAwait(false) ?? throw new InvalidDataException("Guardian-Fallarchiv ist leer oder ungültig.");
        saved = saved with { Events = saved.Events ?? [], NetworkHistory = saved.NetworkHistory ?? [] };
        ValidateLedger(saved);
        return _ledger = saved;
    }

    private async Task SaveCoreAsync(Ledger ledger, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var compacted = new Ledger(Compact(ledger.Cases, now), ledger.Runs.TakeLast(MaximumRuns).ToArray(),
            (ledger.Events ?? []).Where(item => now - item.At <= TimeSpan.FromDays(30))
                .TakeLast(MaximumWatchEvents).ToArray(),
            (ledger.NetworkHistory ?? []).Where(item => now - item.CapturedAt <= TimeSpan.FromDays(30))
                .TakeLast(MaximumNetworkSamples).ToArray());
        ValidateLedger(compacted);
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, compacted, JsonOptions, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
                if (stream.Length > MaximumFileBytes)
                    throw new InvalidDataException("Guardian-Fallarchiv überschreitet das Größenlimit.");
            }
            File.Move(temporary, _path, overwrite: true);
            _ledger = compacted;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static IReadOnlyList<GuardianCase> Compact(IEnumerable<GuardianCase> cases, DateTimeOffset now)
    {
        var all = cases.Select(item => item with
        {
            Components = item.Components.Take(32).ToArray(),
            Evidence = item.Evidence.TakeLast(MaximumEvidencePerCase).ToArray(),
            Actions = item.Actions.TakeLast(MaximumActionsPerCase).ToArray()
        }).ToArray();
        var retained = all.Where(item => item.ClosedAt is null || now - item.ClosedAt <= ClosedRetention)
            .OrderByDescending(item => item.LastFindingAt)
            .ToArray();
        var active = retained.Where(item => item.ClosedAt is null).ToArray();
        if (active.Length > MaximumCases)
            throw new InvalidOperationException("Zu viele offene Guardian-Fälle; kein aktiver Fall wurde verworfen.");
        return active.Concat(retained.Where(item => item.ClosedAt is not null)
            .Take(MaximumCases - active.Length)).OrderBy(item => item.StartedAt).ToArray();
    }

    private static IReadOnlyList<string> Merge(IReadOnlyList<string> first, IReadOnlyList<string> second, int maximum) =>
        first.Concat(second).Distinct(StringComparer.Ordinal).Take(maximum).ToArray();

    private static IReadOnlyList<GuardianCaseEvidence> MergeEvidence(IReadOnlyList<GuardianCaseEvidence> first,
        IReadOnlyList<GuardianCaseEvidence> second) =>
        first.Concat(second).DistinctBy(item => EvidenceKey(item)).TakeLast(MaximumEvidencePerCase).ToArray();

    private static string EvidenceKey(GuardianCaseEvidence evidence) =>
        evidence.ObservedAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0" +
        evidence.Source + "\0" + evidence.Summary;

    private static void ValidateObservation(GuardianFindingObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (string.IsNullOrWhiteSpace(observation.CorrelationKey) || observation.CorrelationKey.Length > 160 ||
            observation.CorrelationKey.Any(char.IsControl) || string.IsNullOrWhiteSpace(observation.OccurrenceId) ||
            observation.OccurrenceId.Length > 160 || observation.OccurrenceId.Any(char.IsControl) ||
            observation.ObservedAt == default || !Enum.IsDefined(observation.Severity) ||
            string.IsNullOrWhiteSpace(observation.Summary) || observation.Summary.Length > 2048 ||
            observation.Components is null || observation.Components.Count is < 1 or > 32 ||
            observation.Components.Any(item => string.IsNullOrWhiteSpace(item) || item.Length > 128 ||
                item.Any(char.IsControl)) || observation.Evidence is null || observation.Evidence.Count > 64 ||
            observation.SuspectedCause?.Length > 2048 ||
            observation.Confidence is { } confidence && (!double.IsFinite(confidence) || confidence is < 0 or > 1))
            throw new ArgumentException("Ungültige Guardian-Fallbeobachtung.", nameof(observation));
        foreach (var evidence in observation.Evidence) ValidateEvidence(evidence);
    }

    private static void ValidateEvidence(GuardianCaseEvidence evidence)
    {
        if (evidence is null || evidence.ObservedAt == default || string.IsNullOrWhiteSpace(evidence.Source) ||
            evidence.Source.Length > 128 || evidence.Source.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(evidence.Summary) || evidence.Summary.Length > 2048 ||
            evidence.Values is null || evidence.Values.Count > 32 ||
            evidence.Values.Any(item => string.IsNullOrWhiteSpace(item.Key) || item.Key.Length > 128 ||
                item.Key.Any(char.IsControl) || item.Value is null || item.Value.Length > 1024 ||
                item.Value.Any(char.IsControl)))
            throw new ArgumentException("Ungültiger Guardian-Technikbeleg.", nameof(evidence));
    }

    private static void ValidateAction(GuardianCaseAction action)
    {
        if (action is null || action.Id == Guid.Empty || !Enum.IsDefined(action.Action) ||
            string.IsNullOrWhiteSpace(action.OccurrenceId) || action.OccurrenceId.Length > 160 ||
            action.OccurrenceId.Any(char.IsControl) || action.StartedAt == default ||
            action.CompletedAt is { } completed && completed < action.StartedAt ||
            action.CompletedAt is null && action.Succeeded is not null ||
            action.CompletedAt is not null && action.Succeeded is null ||
            string.IsNullOrWhiteSpace(action.Result) || action.Result.Length > 2048 || action.Attempt is < 1 or > 32)
            throw new ArgumentException("Ungültiger Guardian-Maßnahmenbeleg.", nameof(action));
    }

    private static void ValidateLedger(Ledger ledger)
    {
        if (ledger.Schema != Schema || ledger.Cases is null || ledger.Runs is null || ledger.Events is null ||
            ledger.NetworkHistory is null ||
            ledger.Cases.Count > MaximumCases || ledger.Runs.Count > MaximumRuns ||
            ledger.Events.Count > MaximumWatchEvents || ledger.NetworkHistory.Count > MaximumNetworkSamples ||
            ledger.Cases.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id) ||
                item.Id.Length > 64 || string.IsNullOrWhiteSpace(item.CorrelationKey) ||
                !Enum.IsDefined(item.State) || !Enum.IsDefined(item.Severity) ||
                item.StartedAt == default || item.LastFindingAt < item.StartedAt ||
                item.Components is null || item.Components.Count > 32 ||
                item.Evidence is null || item.Evidence.Count > MaximumEvidencePerCase ||
                item.Actions is null || item.Actions.Count > MaximumActionsPerCase ||
                item.Repeats < 0 || item.Relapses < 0 ||
                item.Confidence is { } confidence && (!double.IsFinite(confidence) || confidence is < 0 or > 1)) ||
            ledger.Cases.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != ledger.Cases.Count ||
            ledger.Runs.Any(run => run is null || run.Id == Guid.Empty || run.StartedAt == default ||
                run.EndedAt is { } ended && ended < run.StartedAt || run.EndReason?.Length > 256 ||
                run.SamplingIntervalSeconds is < 5 or > 3600 || run.DeepProbeIntervalMinutes is < 1 or > 1440) ||
            ledger.Events.Any(item => item is null || item.RunId == Guid.Empty || item.At == default ||
                string.IsNullOrWhiteSpace(item.Kind) || item.Kind.Length > 64 ||
                string.IsNullOrWhiteSpace(item.Detail) || item.Detail.Length > 512) ||
            ledger.NetworkHistory.Any(sample => !IsValidNetworkSample(sample)))
            throw new InvalidDataException("Guardian-Fallarchiv enthält ungültige oder inkonsistente Daten.");
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            MaxDepth = 24,
            WriteIndented = false
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private sealed record Ledger(IReadOnlyList<GuardianCase> Cases, IReadOnlyList<GuardianWatchRun> Runs,
        IReadOnlyList<GuardianWatchEvent>? Events = null,
        IReadOnlyList<GuardianNetworkHistoryPoint>? NetworkHistory = null)
    {
        public int Schema { get; init; } = GuardianCaseStore.Schema;
    }

    private static void ValidateNetworkSample(GuardianNetworkHistoryPoint sample)
    {
        if (!IsValidNetworkSample(sample))
            throw new ArgumentException("Ungültige Guardian-Netzwerk-Zeitreihe.", nameof(sample));
    }

    private static bool IsValidNetworkSample(GuardianNetworkHistoryPoint sample)
    {
        static bool ValidValue(double? value) => value is null || double.IsFinite(value.Value) && value.Value >= 0;
        return sample is not null && sample.CapturedAt != default &&
            (sample.AdapterId is null || sample.AdapterId.Length <= 1024) &&
            (sample.Gateway is null || sample.Gateway.Length <= 64) &&
            Enum.IsDefined(sample.AdapterState) && Enum.IsDefined(sample.GatewayState) &&
            Enum.IsDefined(sample.DnsState) && Enum.IsDefined(sample.InternetState) &&
            Enum.IsDefined(sample.TargetDnsState) && Enum.IsDefined(sample.TargetState) &&
            Enum.IsDefined(sample.TrafficState) && Enum.IsDefined(sample.FaultDomain) &&
            ValidValue(sample.GatewayMilliseconds) && ValidValue(sample.DnsMilliseconds) &&
            ValidValue(sample.InternetMilliseconds) && ValidValue(sample.TargetDnsMilliseconds) &&
            ValidValue(sample.TargetMilliseconds) && ValidValue(sample.TrafficMegabitsPerSecond) &&
            !string.IsNullOrWhiteSpace(sample.Assessment) && sample.Assessment.Length <= 4096;
    }

}
