using System.IO;
using System.Net;
using SystemCockpit;
using SystemCockpit.Services;

internal static class AetherSystemHealthTests
{
    private static int _checks;

    private static void Check(bool value, string message)
    {
        _checks++;
        if (!value) throw new InvalidOperationException("AETHER system health: " + message);
    }

    internal static async Task<int> RunAsync()
    {
        _checks = 0;
        var engine = new AetherHealthEngine();
        Check(engine.ClassifySystem([Fact(AetherHealthClassification.Healthy)]) ==
            AetherHealthClassification.Healthy, "fully healthy configured observations classify Healthy");
        Check(engine.ClassifySystem([Fact(AetherHealthClassification.Degraded,
                AetherHealthAvailability.Unavailable)]) == AetherHealthClassification.Degraded,
            "a single offline provider remains visible as degraded");
        Check(engine.ClassifySystem([
                Fact(AetherHealthClassification.Degraded),
                Fact(AetherHealthClassification.ActionRecommended)]) ==
            AetherHealthClassification.ActionRecommended, "the most severe of multiple degraded areas wins");
        Check(engine.ClassifySystem([
                Fact(AetherHealthClassification.Critical),
                Fact(AetherHealthClassification.Degraded)]) ==
            AetherHealthClassification.Critical, "Critical overrides lower severity");
        Check(engine.ClassifySystem([Fact(AetherHealthClassification.RestartRequired)]) ==
            AetherHealthClassification.RestartRequired, "pending restart is classified deterministically");
        Check(engine.ClassifySystem([Fact(AetherHealthClassification.SecurityAttention)]) ==
            AetherHealthClassification.SecurityAttention, "security attention is classified deterministically");
        Check(engine.ClassifySystem([
                Fact(AetherHealthClassification.Information, AetherHealthAvailability.NotConfigured),
                Fact(AetherHealthClassification.Degraded, AetherHealthAvailability.Unavailable)]) ==
            AetherHealthClassification.Degraded, "offline operation preserves local provider findings");
        Check(AetherSystemHealthSnapshot.Empty(DateTimeOffset.UtcNow).Observations
                .Where(pair => pair.Key.StartsWith("connectivity.", StringComparison.Ordinal))
                .All(pair => pair.Value.Availability is AetherHealthAvailability.NotConfigured or
                    AetherHealthAvailability.Unknown),
            "missing external contracts are explicitly unknown or not configured");
        var now = DateTimeOffset.UtcNow;
        var rendererOffline = AetherSystemHealthMapper.FromRendererState(AetherPresenceState.Offline, now);
        var rendererAccepted = AetherSystemHealthMapper.FromRendererState(AetherPresenceState.SemanticAccepted, now);
        Check(rendererOffline.Single().Availability == AetherHealthAvailability.Unavailable &&
            rendererAccepted.Single().Classification == AetherHealthClassification.Healthy,
            "semantic renderer state is published from the existing Presence state without another poller");
        var windows = AetherSystemHealthMapper.FromProbeReport(new ProbeReport("", "", "", "", "",
        [
            new Check("Neustart-Indikatoren", "True", "warning", "Windows meldet ausstehenden Neustart.")
        ], []));
        Check(windows.Single(item => item.Key == "windows.restart").Classification ==
            AetherHealthClassification.RestartRequired, "pending restart is mapped from the existing read-only probe");
        var defenderStatus = AetherSystemHealthMapper.FromDefenderStatusJson(
            $$"""{"serviceEnabled":true,"antivirusEnabled":true,"realTimeEnabled":true,"runningMode":"Normal","signatureVersion":"1.0","signatureUpdated":"{{now:O}}","quickScanEnd":"{{now:O}}","management":"PolicyPresent"}""",
            now);
        Check(defenderStatus.Single(item => item.Key == "security.defender").Classification ==
            AetherHealthClassification.Healthy &&
            defenderStatus.Single(item => item.Key == "security.defender.management").Value == "PolicyPresent",
            "Defender protection and managed-policy presence are reported separately");
        var disabledDefender = AetherSystemHealthMapper.FromDefenderStatusJson(
            $$"""{"serviceEnabled":true,"antivirusEnabled":true,"realTimeEnabled":false,"runningMode":"Normal","signatureVersion":"1.0","signatureUpdated":"{{now:O}}"}""",
            now);
        Check(disabledDefender.Single(item => item.Key == "security.defender").Classification ==
            AetherHealthClassification.SecurityAttention, "disabled real-time protection needs attention");
        var passiveDefender = AetherSystemHealthMapper.FromDefenderStatusJson(
            $$"""{"serviceEnabled":true,"antivirusEnabled":false,"realTimeEnabled":false,"runningMode":"Passive","signatureVersion":"1.0","signatureUpdated":"{{now:O}}"}""",
            now);
        Check(passiveDefender.Single(item => item.Key == "security.defender").Classification ==
            AetherHealthClassification.Information, "passive Defender mode is not falsely classified as unprotected");
        var staleSignatures = AetherSystemHealthMapper.FromDefenderStatusJson(
            $$"""{"serviceEnabled":true,"antivirusEnabled":true,"realTimeEnabled":true,"runningMode":"Normal","signatureVersion":"1.0","signatureUpdated":"{{now.AddDays(-4):O}}"}""",
            now);
        Check(staleSignatures.Single(item => item.Key == "security.intelligence").Classification ==
            AetherHealthClassification.SecurityAttention, "stale Defender intelligence is classified deterministically");
        var goodFirewall = AetherSystemHealthMapper.FromFirewallProfilesJson(
            """{"profiles":[{"name":"Domain","enabled":true,"defaultInboundAction":"Block","defaultOutboundAction":"Allow"}]}""", now);
        var weakFirewall = AetherSystemHealthMapper.FromFirewallProfilesJson(
            """{"profiles":[{"name":"Public","enabled":false,"defaultInboundAction":"Allow","defaultOutboundAction":"Allow"}]}""", now);
        Check(goodFirewall.Single().Classification == AetherHealthClassification.Healthy &&
            weakFirewall.Single().Classification == AetherHealthClassification.SecurityAttention,
            "firewall profiles classify disabled and permissive inbound policies");
        Check(AetherSystemHealthMapper.FromProbeReport(
                new ProbeReport("", "", "", "", "", [], []), DateTimeOffset.UtcNow.AddMinutes(-4))
                .All(item => item.Availability == AetherHealthAvailability.Unknown),
            "stale Windows probe data is not reported as current");

        var staleSample = new LiveSample(now.AddMinutes(-1), 10, 20, 1, 8,
            null, null, [], []);
        Check(AetherSystemHealthMapper.FromLiveSample(staleSample)
                .All(item => item.Availability == AetherHealthAvailability.Unknown),
            "stale live metrics remain unknown");
        var adapter = new GuardianNetworkAdapter("fixture", "Synthetic", true, false,
            IPAddress.Parse("192.0.2.1"), null, null, Addresses: [IPAddress.Parse("192.0.2.10")]);
        var network = new GuardianNetworkQualitySnapshot(now, GuardianNetworkAvailability.Available,
            [adapter], new(GuardianNetworkAvailability.Available, 1, "gateway available"),
            new("resolver.test", GuardianNetworkAvailability.Available, 1,
                [IPAddress.Parse("198.51.100.1")], "dns available"),
            new(GuardianNetworkAvailability.Unavailable, null, "external probe unavailable"),
            null, null, new(GuardianNetworkAvailability.Skipped, null, "not measured"),
            null, GuardianNetworkFaultDomain.Internet, "synthetic offline")
        { SelectedAdapterId = "fixture" };
        var networkFacts = AetherSystemHealthMapper.FromNetwork(network);
        Check(networkFacts.Single(item => item.Key == "network.ip").Value == "192.0.2.10" &&
            networkFacts.Single(item => item.Key == "connectivity.offline").Value == "offline",
            "network adapter addresses and offline status are represented without changing configuration");
        Check(engine.ClassifySystem(networkFacts) == AetherHealthClassification.Information,
            "expected offline operation does not itself become a system fault");

        var drivers = AetherSystemHealthMapper.FromDriverInventoryJson(
            """[{"Status":"OK","Problem":0},{"Status":"Error","Problem":22}]""");
        Check(drivers.Single().Classification == AetherHealthClassification.ActionRecommended &&
            drivers.Single().Value == "1/2", "PnP driver inventory reports read-only problem counts");
        var updateFacts = AetherSystemHealthMapper.FromUpdateSearchJson(
            """{"updates":[{"eulaText":"must-not-be-retained"}],"source":"Configured Windows Update/WSUS"}""");
        Check(updateFacts.Single().Classification == AetherHealthClassification.ActionRecommended &&
            !updateFacts.Single().Cause.Contains("must-not-be-retained", StringComparison.Ordinal) &&
            !updateFacts.Single().Value!.Contains("must-not-be-retained", StringComparison.Ordinal),
            "Windows Update search reports offers without retaining EULA text or installing updates");
        var noThreats = AetherSystemHealthMapper.FromDefenderThreatsJson(
            """{"count":0,"detections":[]}""");
        var detections = AetherSystemHealthMapper.FromDefenderThreatsJson(
            $$"""{"count":1,"detections":[{"threatId":"fixture-id","name":"fixture-only","at":"{{now:O}}","actionSucceeded":true}]}""");
        Check(noThreats.Single(item => item.Key == "security.threats").Classification ==
                AetherHealthClassification.Healthy &&
            detections.Single(item => item.Key == "security.threats").Classification ==
                AetherHealthClassification.SecurityAttention &&
            detections.Single(item => item.Key == "security.threats").UserApprovalRequired &&
            detections.All(item => !item.Cause.Contains("fixture-only", StringComparison.Ordinal)),
            "Defender detections raise attention without retaining threat names or acting autonomously");
        var correlated = AetherThreatCorrelation.Correlate(
        [
            new("Microsoft Defender", "same-id", "Example Threat", now, "Unbekannt",
                AetherHealthClassification.SecurityAttention),
            new("Windows Defender Operational Log", "same-id", "Example Threat", now.AddSeconds(10), "File",
                AetherHealthClassification.SecurityAttention),
            new("Windows Defender Operational Log", "other-id", "Other Threat", now, "Process",
                AetherHealthClassification.SecurityAttention)
        ]);
        Check(correlated.Count == 2 && correlated.Single(item => item.SignalCount == 2).Sources.Count == 2 &&
            correlated.SelectMany(item => item.Components).Contains("Datei"),
            "duplicate Defender and event detections correlate while retaining sources and components");
        var unavailableThreatSources = AetherThreatCorrelation.ToObservations([], "IOException", null);
        Check(unavailableThreatSources.Single(item => item.Key == "security.threats").Availability ==
            AetherHealthAvailability.Unavailable &&
            unavailableThreatSources.Single(item => item.Key == "security.threats.defender-source")
                .Classification == AetherHealthClassification.Degraded,
            "a failed threat provider is explicitly visible without inventing a detection");
        var runtimeFinding = new GuardianFindingObservation("aether-runtime:phi4-mini:3.8b",
            "runtime-fixture", now, GuardianCaseSeverity.High, ["AETHER Runtime"],
            "Runtime ownership evidence incomplete.",
            [new(now, "runtime", "Read-only runtime inspection",
                new Dictionary<string, string> { ["storeVerified"] = "false" })], null, 0.9);
        Check(AetherSystemHealthMapper.FromGuardianObservations([runtimeFinding])
                .Single(item => item.Key == "aether.integrity").Classification ==
            AetherHealthClassification.SecurityAttention,
            "failed AETHER runtime/store verification is surfaced as an integrity alert");

        var calls = 0;
        var resilientProvider = new FakeProvider("resilient", AetherWatchFrequency.Fast,
            TimeSpan.FromMilliseconds(20), _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    throw new InvalidOperationException("synthetic provider failure");
                return Task.FromResult<IReadOnlyList<AetherHealthObservation>>(
                    [Fact(AetherHealthClassification.Healthy, key: "resilient")]);
            });
        var isolatedProvider = new FakeProvider("isolated", AetherWatchFrequency.Normal,
            TimeSpan.FromMilliseconds(30), _ =>
                Task.FromException<IReadOnlyList<AetherHealthObservation>>(
                    new InvalidOperationException("independent synthetic failure")));
        var resilientWatch = new AetherSystemWatch([resilientProvider, isolatedProvider]);
        using (var cancellation = new CancellationTokenSource())
        {
            var run = resilientWatch.RunAsync(cancellation.Token);
            await WaitUntilAsync(() => Volatile.Read(ref calls) >= 2 &&
                resilientWatch.Current.LastError is not null, TimeSpan.FromSeconds(2));
            cancellation.Cancel();
            await run;
        }
        Check(resilientWatch.Current.Observations["resilient"].Classification ==
            AetherHealthClassification.Healthy && resilientWatch.Current.LastSuccessfulHealthCycle is not null,
            "provider exception is isolated and the watch continues");
        Check(resilientWatch.Current.LastError == "isolated: InvalidOperationException",
            "last provider failure remains visible until that provider recovers");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingProvider = new FakeProvider("blocking", AetherWatchFrequency.Normal,
            TimeSpan.FromHours(1), async token =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return [];
            });
        using (var cancellation = new CancellationTokenSource())
        {
            var run = new AetherSystemWatch([blockingProvider]).RunAsync(cancellation.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellation.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Check(true, "cancellation stops provider work and the scheduler");

        var consistentProvider = new FakeProvider("pair", AetherWatchFrequency.Fast,
            TimeSpan.FromMilliseconds(20), _ => Task.FromResult<IReadOnlyList<AetherHealthObservation>>(
            [
                Fact(AetherHealthClassification.Healthy, key: "pair.one"),
                Fact(AetherHealthClassification.Healthy, key: "pair.two")
            ]));
        var consistentWatch = new AetherSystemWatch([consistentProvider]);
        var observedSnapshot = new TaskCompletionSource<AetherSystemHealthSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        consistentWatch.SnapshotChanged += _ => throw new InvalidOperationException("synthetic UI subscriber failure");
        consistentWatch.SnapshotChanged += snapshot =>
        {
            if (snapshot.Observations.ContainsKey("pair.two"))
                observedSnapshot.TrySetResult(snapshot);
        };
        using (var cancellation = new CancellationTokenSource())
        {
            var run = consistentWatch.RunAsync(cancellation.Token);
            await observedSnapshot.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellation.Cancel();
            await run;
        }
        var snapshot = consistentWatch.Current;
        Check(snapshot.Observations.ContainsKey("pair.one") && snapshot.Observations.ContainsKey("pair.two") &&
            snapshot.LastSuccessfulHealthCycle is { } success && snapshot.CapturedAt >= success,
            "each provider cycle publishes an immutable, complete snapshot");
        Check(observedSnapshot.Task.IsCompletedSuccessfully,
            "snapshot subscriber failures are isolated from later subscribers and the watch");

        var eventWatch = new AetherSystemWatch([]);
        await eventWatch.PublishAsync([
            new("windows.restart", AetherHealthDomain.Windows, "WindowsProbe", "restart pending",
                AetherHealthAvailability.Available, AetherHealthClassification.RestartRequired, now),
            new("security.threats", AetherHealthDomain.Security, "Defender", "detection reported",
                AetherHealthAvailability.Available, AetherHealthClassification.SecurityAttention, now),
            new("connectivity.offline", AetherHealthDomain.Connectivity, "network", "offline",
                AetherHealthAvailability.Available, AetherHealthClassification.Information, now, "offline")
        ], CancellationToken.None);
        await eventWatch.RecordEventAsync(AetherHealthHistoryKind.AutomaticRepair, "repair",
            "repair completed", AetherHealthClassification.Healthy, now, CancellationToken.None);
        await eventWatch.RecordEventAsync(AetherHealthHistoryKind.UserAction, "user-action",
            "user action", AetherHealthClassification.Information, now, CancellationToken.None);
        Check(new[]
            {
                AetherHealthHistoryKind.RestartRequired,
                AetherHealthHistoryKind.SecurityEvent,
                AetherHealthHistoryKind.ConnectivityChanged,
                AetherHealthHistoryKind.AutomaticRepair,
                AetherHealthHistoryKind.UserAction
            }.All(kind => eventWatch.History.Any(entry => entry.Kind == kind)),
            "health history records restart, security, connectivity, repair, and user events");

        var historyWatch = new AetherSystemWatch([]);
        await historyWatch.RecordEventAsync(AetherHealthHistoryKind.StateChanged, "old", "old event",
            AetherHealthClassification.Information, now.AddDays(-31), CancellationToken.None);
        await historyWatch.RecordEventAsync(AetherHealthHistoryKind.SecurityEvent, "new", "current event",
            AetherHealthClassification.SecurityAttention, now, CancellationToken.None);
        Check(historyWatch.History.Count == 1 && historyWatch.History[0].Key == "new",
            "history retention removes entries older than 30 days");
        for (var index = 0; index < AetherSystemWatch.MaximumHistoryEntries + 1; index++)
            await historyWatch.RecordEventAsync(AetherHealthHistoryKind.UserAction, "bounded-" + index,
                "bounded history", AetherHealthClassification.Information, DateTimeOffset.UtcNow,
                CancellationToken.None);
        Check(historyWatch.History.Count == AetherSystemWatch.MaximumHistoryEntries,
            "history has a fixed entry cap");

        var path = Path.Combine(Path.GetTempPath(), "aether-health-" + Guid.NewGuid().ToString("N"),
            "history.json");
        try
        {
            var persistent = new AetherSystemWatch([], path);
            await persistent.RecordEventAsync(AetherHealthHistoryKind.RestartRequired, "restart",
                "restart pending", AetherHealthClassification.RestartRequired, DateTimeOffset.UtcNow,
                CancellationToken.None);
            var restored = new AetherSystemWatch([], path);
            Check(restored.History.Single().Kind == AetherHealthHistoryKind.RestartRequired,
                "bounded local history survives service recreation");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        return _checks;
    }

    private static AetherHealthObservation Fact(AetherHealthClassification classification,
        AetherHealthAvailability availability = AetherHealthAvailability.Available,
        string key = "test") =>
        new(key, AetherHealthDomain.System, "test-provider", "deterministic fixture",
            availability, classification, DateTimeOffset.UtcNow);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for health-watch test condition.");
            await Task.Delay(10);
        }
    }

    private sealed class FakeProvider(string id, AetherWatchFrequency frequency,
        TimeSpan interval, Func<CancellationToken, Task<IReadOnlyList<AetherHealthObservation>>> read)
        : IAetherSystemHealthProvider
    {
        public string Id { get; } = id;
        public AetherWatchFrequency Frequency { get; } = frequency;
        public TimeSpan Interval { get; } = interval;
        public Task<IReadOnlyList<AetherHealthObservation>> ReadAsync(CancellationToken cancellationToken) =>
            read(cancellationToken);
    }
}
