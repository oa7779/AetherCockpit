using System.IO;
using SystemCockpit.Services;

internal static class GuardianCasesTests
{
    private static int _checks;
    private static void Check(bool value, string message)
    { _checks++; if (!value) throw new InvalidOperationException("Guardian cases: " + message); }

    internal static async Task<int> RunAsync()
    {
        _checks = 0;
        var root = Path.Combine(Path.GetTempPath(), "AetherGuardianCaseTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "cases.json");
            var store = new GuardianCaseStore(path);
            var now = DateTimeOffset.UtcNow;
            var engine = new AetherHealthEngine();
            var critical = engine.Evaluate(AetherHealthTrigger.Guardian, Observation(now,
                "storage:disk", "critical-1") with { Severity = GuardianCaseSeverity.Critical },
                new CockpitSettings { GuardianAetherRuntimeRecoveryEnabled = true });
            Check(critical.Level == AetherHealthActionLevel.Critical && critical.Action is null,
                "health engine never self-heals a critical case");
            var ownedRuntime = engine.Evaluate(AetherHealthTrigger.HelpAlarm, Observation(now,
                "aether-runtime:phi4-mini:3.8b", "runtime-owned") with { Components = ["AETHER Ollama"] },
                new CockpitSettings { GuardianAetherRuntimeRecoveryEnabled = true });
            Check(ownedRuntime.Level == AetherHealthActionLevel.Automatic &&
                ownedRuntime.Action == GuardianActionId.RestartAetherRuntime,
                "health engine selects only the approved owned-runtime action");
            var maintenanceWorker = engine.Evaluate(AetherHealthTrigger.Guardian,
                Observation(now, "aether-maintenance-service:worker", "maintenance-worker:offline")
                    with { Components = ["AETHER Maintenance Service"] },
                new CockpitSettings { GuardianAetherRuntimeRecoveryEnabled = true });
            Check(maintenanceWorker.Level == AetherHealthActionLevel.Automatic &&
                maintenanceWorker.Action == GuardianActionId.RestartAetherRuntime,
                "maintenance worker maps to the guarded owned-runtime recovery action");
            var maintenanceWorkerApproval = engine.Evaluate(AetherHealthTrigger.Guardian,
                Observation(now, "aether-maintenance-service:worker", "maintenance-worker:offline")
                    with { Components = ["AETHER Maintenance Service"] }, new CockpitSettings());
            Check(maintenanceWorkerApproval.Level == AetherHealthActionLevel.UserDecision &&
                maintenanceWorkerApproval.Action == GuardianActionId.RestartAetherRuntime,
                "maintenance worker recovery still requires user approval when auto-recovery is disabled");
            using var scheduler = new AetherWorkScheduler();
            scheduler.SetPerformanceMode(true);
            var blocked = false;
            try
            {
                await scheduler.RunAsync(AetherWorkPriority.Low, AetherWorkChannel.FileSystem,
                    _ => Task.FromResult(true), CancellationToken.None);
            }
            catch (OperationCanceledException) { blocked = true; }
            Check(blocked && await scheduler.RunAsync(AetherWorkPriority.Critical, AetherWorkChannel.Inference,
                    _ => Task.FromResult(true), CancellationToken.None),
                "performance mode pauses low-priority work while critical alarm work remains admissible");
            var finding = Observation(now, "runtime:aether-ollama", "process-42-1");
            var created = await store.RecordFindingAsync(finding, CancellationToken.None);
            Check(created.Id.StartsWith("GDN-", StringComparison.Ordinal) &&
                created.State == GuardianCaseState.Active && created.Repeats == 0,
                "creates one stable, active case without treating its first finding as a recurrence");

            var repeatedPoll = await store.RecordFindingAsync(finding with
            {
                ObservedAt = now.AddSeconds(30),
                Evidence = [Evidence(now.AddSeconds(30), "runtime", "still stopped")]
            }, CancellationToken.None);
            Check(repeatedPoll.Id == created.Id && repeatedPoll.Repeats == 0 &&
                repeatedPoll.Evidence.Count == 2,
                "correlates duplicate polls without incrementing recurrence or losing evidence");

            var recurrence = await store.RecordFindingAsync(finding with
            {
                OccurrenceId = "process-43-1",
                ObservedAt = now.AddMinutes(2),
                Severity = GuardianCaseSeverity.High,
                Components = ["AETHER Ollama", "Phi"],
                Summary = "Second owned runtime interruption"
            }, CancellationToken.None);
            Check(recurrence.Id == created.Id && recurrence.Repeats == 1 &&
                recurrence.Severity == GuardianCaseSeverity.High && recurrence.Components.Count == 3,
                "updates severity and components while grouping a new occurrence into the open case");

            var action = new GuardianCaseAction(Guid.NewGuid(), GuardianActionId.RestartAetherRuntime,
                "process-43-1", now.AddMinutes(3), null, true, null,
                "Wiederherstellung läuft.", 1);
            await store.RecordActionAsync(created.Id, action, CancellationToken.None);
            await store.CompleteActionAsync(created.Id, action.Id, now.AddMinutes(4), true,
                "Runtime and Phi checks passed", "Wirkungskontrolle grün.", CancellationToken.None);
            var resolved = await store.SetStateAsync(created.Id, GuardianCaseState.AutomaticallyResolved,
                null, "AETHER-Runtime und Phi sind wieder bereit.", "Wirkungskontrolle grün.",
                now.AddMinutes(4), CancellationToken.None);
            Check(resolved.Actions.Count == 1 && resolved.ClosedAt == now.AddMinutes(4) &&
                resolved.Effect == "Wirkungskontrolle grün.",
                "persists the bounded action record, verified effect, and resolution");

            var relapse = await store.RecordFindingAsync(finding with
            {
                OccurrenceId = "process-44-1",
                ObservedAt = now.AddMinutes(8),
                Summary = "Runtime interruption returned"
            }, CancellationToken.None);
            Check(relapse.Id == created.Id && relapse.State == GuardianCaseState.Active &&
                relapse.Relapses == 1 && relapse.ClosedAt is null && relapse.Outcome is null,
                "reopens a recent relapse with the original case ID and preserves recurrence history");

            var run = await store.StartRunAsync(now.AddMinutes(9), CancellationToken.None);
            await store.EndRunAsync(run, now.AddMinutes(10), "shutdown", CancellationToken.None);
            var reopened = await new GuardianCaseStore(path).ReadCasesAsync(CancellationToken.None);
            Check(reopened.Count == 1 && reopened[0].Id == created.Id &&
                reopened[0].Relapses == 1 && reopened[0].Actions.Count == 1,
                "reloads case identity and action history across a store instance restart");
            Check(GuardianActionCatalog.All.Count == Enum.GetValues<GuardianActionId>().Length &&
                GuardianActionCatalog.All.All(contract => contract.MaximumAttempts > 0 &&
                    contract.Cooldown > TimeSpan.Zero && contract.Preconditions.Count > 0 &&
                    contract.Exclusions.Count > 0 && contract.Verification.Length > 0),
                "defines bounded preconditions, exclusions, retry policy, and verification for every fixed action");
            Check(GuardianActionCatalog.Get(GuardianActionId.SuggestSfc).AutomaticRelease == "Nie automatisch ausführen." &&
                GuardianActionCatalog.Get(GuardianActionId.RecommendRestart).Consent.Contains("Benutzer entscheidet", StringComparison.Ordinal),
                "keeps Windows repair commands and restarts outside automatic execution");
            var queue = new GuardianCaseDeliveryQueue(Path.Combine(root, "delivery-queue.bin"));
            await queue.EnqueueAsync(resolved, CancellationToken.None);
            await queue.EnqueueAsync(resolved, CancellationToken.None);
            var pending = await queue.PendingAsync(CancellationToken.None);
            Check(pending.Count == 1 && pending[0].CaseId == resolved.Id &&
                pending[0].Payload.Length < 128 * 1024,
                "offline escalation queue deduplicates stable cases and bounds its payload");
            await queue.MarkAttemptAsync(pending[0].DeliveryKey, false, CancellationToken.None);
            var retried = await queue.PendingAsync(CancellationToken.None);
            Check(retried[0].AttemptCount == 1 && retried[0].NextAttemptAt > DateTimeOffset.UtcNow,
                "offline escalation queue applies bounded exponential retry");
            await queue.MarkAttemptAsync(pending[0].DeliveryKey, true, CancellationToken.None);
            Check((await queue.PendingAsync(CancellationToken.None)).Count == 0,
                "server acknowledgement removes only the matching delivery");
            await WatchServiceAcceptanceAsync(root, now);
            await ManualApprovalAcceptanceAsync(root, now);
            var helpService = new AetherHelpService(
                new GuardianCaseStore(Path.Combine(root, "help-cases.json")),
                new GuardianCaseDeliveryQueue(Path.Combine(root, "help-delivery.bin")));
            var help = await helpService.CaptureAsync(AetherHelpCategory.SlowComputer,
                new CockpitSettings(), CancellationToken.None);
            Check(help.NeedsSupport && help.Case.State == GuardianCaseState.ApprovalRequired &&
                help.Case.CorrelationKey == "health:slow-help-request" &&
                help.Case.Evidence.Any(item => item.Source == "AETHER-Sofortaufnahme"),
                "AETHER Hilfe uses the shared case model and immediately captures bounded local evidence");
            return _checks;
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static GuardianFindingObservation Observation(DateTimeOffset at, string key, string occurrence) =>
        new(key, occurrence, at, GuardianCaseSeverity.Medium, ["AETHER Runtime"],
            "AETHER-owned process is not running.", [Evidence(at, "runtime", "owned process exited")],
            "AETHER runtime interruption", 0.9);

    private static GuardianCaseEvidence Evidence(DateTimeOffset at, string source, string summary) =>
        new(at, source, summary, new Dictionary<string, string> { ["scope"] = "AETHER-owned process" });

    private static async Task WatchServiceAcceptanceAsync(string root, DateTimeOffset now)
    {
        Check(!new GuardianWatchPauseSnapshot(false, false, false, false, false, false).IsPaused &&
            new GuardianWatchPauseSnapshot(true, false, false, false, false, false).IsPaused &&
            new GuardianWatchPauseSnapshot(false, true, false, false, false, false).IsPaused &&
            new GuardianWatchPauseSnapshot(false, false, true, false, false, false).IsPaused &&
            new GuardianWatchPauseSnapshot(false, false, false, true, false, false).IsPaused &&
            new GuardianWatchPauseSnapshot(false, false, false, false, false, true).IsPaused &&
            new GuardianWatchPauseSnapshot(false, false, false, null, false, false).IsPaused,
            "pauses for fullscreen, presentation, installation/update, high load, standby, and unknown load state");
        Check(!new GuardianWatchPauseSnapshot(false, false, false, false, false, false).IsPaused,
            "performance mode does not replace Guardian's critical 30-second observation with a global pause signal");
        var store = new GuardianCaseStore(Path.Combine(root, "watcher-cases.json"));
        var actionFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = 0;
        using var stop = new CancellationTokenSource();
        var watcher = new GuardianWatchService(store,
            () => new(false, false, false, false, false, false),
            _ => Task.FromResult<IReadOnlyList<GuardianFindingObservation>>(
                Interlocked.Increment(ref observed) == 1
                    ? [Observation(now, "aether-runtime:phi4-mini:3.8b", "owned-pid-7")]
                    : []),
            message =>
            {
                if (message.Contains("Maßnahme erfolgreich", StringComparison.Ordinal))
                    actionFinished.TrySetResult();
            },
            (action, incident, finding, token) =>
            {
                Check(action == GuardianActionId.RestartAetherRuntime &&
                    incident.CorrelationKey == finding.CorrelationKey && !token.IsCancellationRequested,
                    "routes only the catalogued AETHER-owned runtime recovery");
                return Task.FromResult(new GuardianRecoveryExecution(true,
                    "AETHER test runtime restored.", "Phi digest and resident check passed."));
            });
        watcher.Configure(new CockpitSettings
        {
            GuardianWatcherEnabled = true,
            GuardianAetherRuntimeRecoveryEnabled = true
        });
        var run = watcher.RunSupervisedAsync(stop.Token);
        try { await actionFinished.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { stop.Cancel(); }
        await run;
        var cases = await store.ReadCasesAsync(CancellationToken.None);
        var events = await store.ReadWatchEventsAsync(CancellationToken.None);
        var runs = await store.ReadWatchRunsAsync(CancellationToken.None);
        Check(cases.Count == 1 && cases[0].State == GuardianCaseState.AutomaticallyResolved &&
            cases[0].Actions.Single().Succeeded == true && cases[0].Effect == "Phi digest and resident check passed.",
            "watcher correlates the incident, journals the bounded recovery and closes only after verified effect");
        Check(runs is [{ EndedAt: not null, EndReason: "application-shutdown", SamplingIntervalSeconds: 30,
            DeepProbeIntervalMinutes: 15 }],
            "persists watcher start/end and the fixed resource-aware sampling contract");
        Check(events.Count == 0, "does not persist one noisy event per regular polling interval");
    }

    private static async Task ManualApprovalAcceptanceAsync(string root, DateTimeOffset now)
    {
        var store = new GuardianCaseStore(Path.Combine(root, "manual-approval-cases.json"));
        var finding = Observation(now, "aether-runtime:phi4-mini:3.8b", "manual-owned-pid-7");
        var incident = await store.RecordFindingAsync(finding, CancellationToken.None);
        await store.SetStateAsync(incident.Id, GuardianCaseState.ApprovalRequired,
            "Local user decision required.", null, null, now, CancellationToken.None);
        var calls = 0;
        var audit = new AetherAuditTrail();
        var watcher = new GuardianWatchService(store,
            () => new(false, false, false, false, false, false),
            _ => Task.FromResult<IReadOnlyList<GuardianFindingObservation>>([finding]),
            _ => { },
            (action, _, _, _) =>
            {
                Check(action == GuardianActionId.RestartAetherRuntime,
                    "manual approval selects only the verified AETHER-owned runtime action");
                calls++;
                return Task.FromResult(new GuardianRecoveryExecution(true,
                    "Owned runtime restored.", "Lease, model digest and resident state verified."));
            }, auditTrail: audit);
        watcher.Configure(new CockpitSettings
        {
            GuardianWatcherEnabled = true,
            GuardianAetherRuntimeRecoveryEnabled = false
        });
        await watcher.ApproveRecoveryAsync(incident.Id, CancellationToken.None);
        var resolved = (await store.ReadCasesAsync(CancellationToken.None)).Single();
        Check(calls == 1 && resolved.State == GuardianCaseState.AutomaticallyResolved &&
            resolved.Actions.Single() is { Automatic: false, Succeeded: true } &&
            audit.Entries.Any(item => item.Kind == AetherAuditKind.UserApproval) &&
            audit.Entries.Any(item => item.Kind == AetherAuditKind.UserAction) &&
            audit.Entries.Any(item => item.Kind == AetherAuditKind.Verification && item.Succeeded == true),
            "local approval rechecks the current finding, executes once, verifies and audits without auto-approval");
    }
}
