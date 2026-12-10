using System.IO;
using System.Net;
using SystemCockpit.Services;

internal static class GuardianNetworkQualityTests
{
    private static int _assertions;

    private static void Check(bool value, string message)
    {
        _assertions++;
        if (!value) throw new InvalidOperationException("Guardian network quality: " + message);
    }

    internal static int Run()
    {
        _assertions = 0;
        var gateway = new IPAddress([192, 168, 1, 1]);
        var externalAddress = new IPAddress([203, 0, 113, 10]);
        var adapter = new GuardianNetworkAdapter("fixture", "Synthetic adapter", true, false,
            gateway, 1000, 1000);
        var dns = new GuardianNetworkDnsResult(GuardianNetworkQualityCore.ExternalProbeHost,
            GuardianNetworkAvailability.Available, 12, [externalAddress], "synthetic");
        var success = Probe(GuardianNetworkAvailability.Available, 4);
        var failed = Probe(GuardianNetworkAvailability.TimedOut, null);
        var skipped = Probe(GuardianNetworkAvailability.Skipped, null);
        var trafficUnavailable = new GuardianNetworkTrafficResult(
            GuardianNetworkAvailability.Unavailable, null, "not measured");

        Check(Classify([adapter], success, dns, success, null, null, trafficUnavailable) ==
            GuardianNetworkFaultDomain.Healthy, "successful standard probes classify healthy");
        Check(Classify([adapter], failed, dns, failed, null, null, trafficUnavailable) ==
            GuardianNetworkFaultDomain.Gateway, "gateway plus external failure classify gateway");
        Check(Classify([adapter], success, dns with
        {
            Availability = GuardianNetworkAvailability.Unavailable,
            Addresses = []
        }, skipped, null, null, trafficUnavailable) == GuardianNetworkFaultDomain.Dns,
            "gateway success and DNS failure classify DNS");
        Check(Classify([adapter], success, dns, success,
            dns with { Host = "target.invalid", Availability = GuardianNetworkAvailability.Unavailable, Addresses = [] },
            skipped, trafficUnavailable) == GuardianNetworkFaultDomain.TargetOnly,
            "an isolated optional target failure does not mask healthy standard probes");
        Check(Classify([adapter], success, dns, success,
            dns with { Host = "203.0.113.10", Availability = GuardianNetworkAvailability.Skipped },
            success, trafficUnavailable) == GuardianNetworkFaultDomain.Healthy,
            "a literal IP skips DNS without being misclassified as a target failure");
        Check(Classify([adapter], success, dns, success, null, null,
            new(GuardianNetworkAvailability.Available, 25, "synthetic"), null) == GuardianNetworkFaultDomain.Healthy,
            "high local traffic is not guessed from a universal default threshold");
        var relativeTraffic = new GuardianNetworkQualitySnapshot(DateTimeOffset.UnixEpoch,
            GuardianNetworkAvailability.Available, [adapter], success, dns, success, null, null,
            new(GuardianNetworkAvailability.Available, 25, "synthetic"),
            new(0, 0, 0)
            {
                LocalTrafficBaselineMegabitsPerSecond = 10,
                LocalTrafficBaselineSampleCount = 3
            }, GuardianNetworkFaultDomain.Unknown, "synthetic")
        { SelectedAdapterId = adapter.Id };
        Check(GuardianNetworkQualityCore.Classify(relativeTraffic, null) ==
            GuardianNetworkFaultDomain.HighLocalTraffic,
            "a qualified same-adapter baseline detects a twofold local traffic rise");
        Check(GuardianNetworkQualityCore.Classify(relativeTraffic with
        {
            BaselineComparison = relativeTraffic.BaselineComparison! with { LocalTrafficBaselineSampleCount = 2 }
        }, null) == GuardianNetworkFaultDomain.Healthy,
            "fewer than three prior traffic samples do not produce a baseline alert");
        Check(Classify([adapter with { IsVpn = true }], success, dns, failed, null, null, trafficUnavailable) ==
            GuardianNetworkFaultDomain.Vpn, "observed VPN plus external failure classify VPN");
        Check(Classify([adapter with { IsUp = false }], failed, dns, failed, null, null, trafficUnavailable) ==
            GuardianNetworkFaultDomain.Adapter, "only-down adapter observations classify adapter");
        Check(Classify([adapter], success, dns, success, null, null,
            new(GuardianNetworkAvailability.Available, 12.5, "synthetic")) ==
            GuardianNetworkFaultDomain.HighLocalTraffic, "traffic above threshold is classified only when observed");
        var unknownDns = dns with
        {
            Availability = GuardianNetworkAvailability.Unknown,
            Milliseconds = null,
            Addresses = []
        };
        var unknown = Probe(GuardianNetworkAvailability.Unknown, null);
        Check(Classify([adapter], unknown, unknownDns, unknown, null, null, trafficUnavailable) ==
            GuardianNetworkFaultDomain.Unknown, "unobserved values remain unknown rather than being inferred");
        var noBaselineValues = GuardianNetworkQualityCore.CreateBaseline(new(DateTimeOffset.UnixEpoch,
            GuardianNetworkAvailability.Unknown, [adapter], unknown, unknownDns, unknown,
            null, null, trafficUnavailable, null, GuardianNetworkFaultDomain.Unknown, "synthetic"));
        Check(noBaselineValues.GatewayPingMilliseconds is null &&
            noBaselineValues.ExternalPingMilliseconds is null &&
            noBaselineValues.ExternalDnsMilliseconds is null,
            "a baseline does not invent values for unavailable probes");

        var source = new SyntheticProbeSource(adapter, externalAddress);
        var core = new GuardianNetworkQualityCore(source);
        var baseline = new GuardianNetworkBaseline(2, 20, 10)
        { SelectedAdapterId = adapter.Id, SelectedGateway = gateway.ToString() };
        var measured = core.MeasureAsync(new(TimeSpan.FromMilliseconds(500), 50, "target.example"),
            baseline, CancellationToken.None).GetAwaiter().GetResult();
        Check(source.PingCount == 3, "one ping each for gateway, external and optional target");
        Check(source.ResolutionHosts.SequenceEqual([
            GuardianNetworkQualityCore.ExternalProbeHost, "target.example"
        ]), "only defined external and explicit target hostnames are resolved");
        Check(measured.GatewayPing.Milliseconds == 4 && measured.ExternalDns.Milliseconds is not null,
            "synthetic ping values and measured DNS duration are retained");
        Check(measured.BaselineComparison?.GatewayPingDeltaMilliseconds == 2 &&
            measured.BaselineComparison.ExternalPingDeltaMilliseconds == 5 &&
            measured.BaselineComparison.ExternalDnsDeltaMilliseconds ==
                measured.ExternalDns.Milliseconds!.Value - 10,
            "comparison reports deltas only for observed current and baseline values");
        var mismatchedBaseline = core.MeasureAsync(new(TimeSpan.FromMilliseconds(500), 50),
            baseline with { SelectedAdapterId = "different-adapter" }, CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(mismatchedBaseline.BaselineComparison is null,
            "a baseline from a different selected adapter is not reused");
        var mismatchedGateway = core.MeasureAsync(new(TimeSpan.FromMilliseconds(500), 50),
            baseline with { SelectedGateway = "192.168.1.254" }, CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(mismatchedGateway.BaselineComparison is null,
            "a baseline is not reused after the selected gateway changes on the same adapter");

        var timeoutSource = new SyntheticProbeSource(adapter, externalAddress) { DelayDns = true };
        var timedOut = new GuardianNetworkQualityCore(timeoutSource)
            .MeasureAsync(new(TimeSpan.FromMilliseconds(100), 50), token: CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(timedOut.ExternalDns.Availability == GuardianNetworkAvailability.TimedOut &&
            timedOut.ExternalDns.Milliseconds is not null,
            "DNS timeout is bounded and retains only observed elapsed time");
        Check(timedOut.ExternalPing.Availability == GuardianNetworkAvailability.Skipped,
            "external ping is skipped when DNS did not yield an address");
        var history = Enumerable.Range(1, 3).Select(index => new GuardianNetworkHistoryPoint(
            DateTimeOffset.UnixEpoch.AddMinutes(index * 15), adapter.Id, gateway.ToString(), false,
            GuardianNetworkAvailability.Available, GuardianNetworkAvailability.Available, index,
            GuardianNetworkAvailability.Available, 10 + index,
            GuardianNetworkAvailability.Available, 20 + index,
            GuardianNetworkAvailability.Skipped, null, GuardianNetworkAvailability.Skipped, null,
            GuardianNetworkAvailability.Available, 5 + index,
            GuardianNetworkFaultDomain.Healthy, "synthetic")).ToArray();
        var historyBaseline = GuardianNetworkQualityCore.CreateBaselineFromHistory(history, adapter.Id,
            gateway.ToString());
        Check(historyBaseline is { GatewayPingMilliseconds: 2, ExternalPingMilliseconds: 22,
                ExternalDnsMilliseconds: 12, LocalTrafficMegabitsPerSecond: 7,
                LocalTrafficSampleCount: 3, SelectedGateway: "192.168.1.1" },
            "long-term medians require and retain the exact adapter/gateway context");
        Check(GuardianNetworkQualityCore.CreateBaselineFromHistory(history, adapter.Id, "192.168.1.254") is null,
            "no historical baseline is borrowed from a different gateway");
        try
        {
            core.MeasureAsync(baseline: baseline with { LocalTrafficMegabitsPerSecond = double.NaN },
                token: CancellationToken.None).GetAwaiter().GetResult();
            throw new InvalidOperationException("Expected invalid baseline rejection.");
        }
        catch (InvalidDataException) { _assertions++; }
        return _assertions;
    }

    private static GuardianNetworkFaultDomain Classify(
        IReadOnlyList<GuardianNetworkAdapter> adapters,
        GuardianNetworkProbeResult gateway,
        GuardianNetworkDnsResult externalDns,
        GuardianNetworkProbeResult externalPing,
        GuardianNetworkDnsResult? targetDns,
        GuardianNetworkProbeResult? targetPing,
        GuardianNetworkTrafficResult traffic,
        double? threshold = 10)
    {
        var measurement = new GuardianNetworkQualitySnapshot(DateTimeOffset.UnixEpoch,
            GuardianNetworkAvailability.Available, adapters, gateway, externalDns, externalPing,
            targetDns, targetPing, traffic, null, GuardianNetworkFaultDomain.Unknown, "synthetic")
        { SelectedAdapterId = adapters.FirstOrDefault(adapter => adapter.IsUp && adapter.Gateway is not null)?.Id };
        return GuardianNetworkQualityCore.Classify(measurement, threshold);
    }

    private static GuardianNetworkProbeResult Probe(GuardianNetworkAvailability state, double? milliseconds) =>
        new(state, milliseconds, "synthetic");

    private sealed class SyntheticProbeSource(GuardianNetworkAdapter adapter, IPAddress resolvedAddress)
        : IGuardianNetworkProbeSource
    {
        internal int PingCount { get; private set; }
        internal bool DelayDns { get; init; }
        internal List<string> ResolutionHosts { get; } = [];

        public Task<IReadOnlyList<GuardianNetworkAdapter>> GetAdaptersAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<GuardianNetworkAdapter>>([
                adapter with { BytesReceived = (ulong)(1000 + PingCount * 100), BytesSent = 1000 }
            ]);
        }

        public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken token)
        {
            ResolutionHosts.Add(host);
            if (DelayDns) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [resolvedAddress];
        }

        public Task<GuardianNetworkProbeResult> PingAsync(IPAddress address, TimeSpan timeout, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            PingCount++;
            return Task.FromResult(Probe(GuardianNetworkAvailability.Available,
                address.Equals(adapter.Gateway) ? 4 : address.Equals(resolvedAddress) ? 25 : 30));
        }
    }
}
