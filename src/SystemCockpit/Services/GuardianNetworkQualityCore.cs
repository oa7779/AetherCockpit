using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SystemCockpit.Services;

internal enum GuardianNetworkAvailability
{
    Unknown,
    Available,
    Unavailable,
    TimedOut,
    Failed,
    Skipped
}

internal enum GuardianNetworkFaultDomain
{
    Unknown,
    Healthy,
    Adapter,
    Gateway,
    Dns,
    Internet,
    TargetOnly,
    Vpn,
    HighLocalTraffic
}

internal sealed record GuardianNetworkAdapter(
    string Id,
    string Name,
    bool IsUp,
    bool IsVpn,
    IPAddress? Gateway,
    ulong? BytesReceived,
    ulong? BytesSent,
    long? LinkSpeedBitsPerSecond = null,
    string? Issue = null,
    IReadOnlyList<IPAddress>? Addresses = null);

internal sealed record GuardianNetworkProbeResult(
    GuardianNetworkAvailability Availability,
    double? Milliseconds,
    string Detail)
{
    internal bool Succeeded => Availability == GuardianNetworkAvailability.Available;
}

internal sealed record GuardianNetworkDnsResult(
    string Host,
    GuardianNetworkAvailability Availability,
    double? Milliseconds,
    IReadOnlyList<IPAddress> Addresses,
    string Detail)
{
    internal bool Succeeded => Availability == GuardianNetworkAvailability.Available && Addresses.Count > 0;
}

internal sealed record GuardianNetworkTrafficResult(
    GuardianNetworkAvailability Availability,
    double? MegabitsPerSecond,
    string Detail);

internal sealed record GuardianNetworkBaseline(
    double? GatewayPingMilliseconds,
    double? ExternalPingMilliseconds,
    double? ExternalDnsMilliseconds)
{
    public double? LocalTrafficMegabitsPerSecond { get; init; }
    public int LocalTrafficSampleCount { get; init; }
    public string? SelectedAdapterId { get; init; }
    public string? SelectedGateway { get; init; }
}

internal sealed record GuardianNetworkBaselineComparison(
    double? GatewayPingDeltaMilliseconds,
    double? ExternalPingDeltaMilliseconds,
    double? ExternalDnsDeltaMilliseconds)
{
    public double? LocalTrafficDeltaMegabitsPerSecond { get; init; }
    public double? LocalTrafficBaselineMegabitsPerSecond { get; init; }
    public int LocalTrafficBaselineSampleCount { get; init; }
}

internal sealed record GuardianNetworkQualitySnapshot(
    DateTimeOffset Timestamp,
    GuardianNetworkAvailability AdapterAvailability,
    IReadOnlyList<GuardianNetworkAdapter> Adapters,
    GuardianNetworkProbeResult GatewayPing,
    GuardianNetworkDnsResult ExternalDns,
    GuardianNetworkProbeResult ExternalPing,
    GuardianNetworkDnsResult? TargetDns,
    GuardianNetworkProbeResult? TargetPing,
    GuardianNetworkTrafficResult LocalTraffic,
    GuardianNetworkBaselineComparison? BaselineComparison,
    GuardianNetworkFaultDomain FaultDomain,
    string Assessment)
{
    public string? SelectedAdapterId { get; init; }
    public string? AdapterIssue { get; init; }
}

internal sealed record GuardianNetworkQualityOptions(
    TimeSpan ProbeTimeout,
    double? HighLocalTrafficThresholdMbps,
    string? SelectedTarget = null)
{
    internal static GuardianNetworkQualityOptions Default { get; } =
        new(TimeSpan.FromSeconds(2), null);
}

internal interface IGuardianNetworkProbeSource
{
    Task<IReadOnlyList<GuardianNetworkAdapter>> GetAdaptersAsync(CancellationToken token);
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken token);
    Task<GuardianNetworkProbeResult> PingAsync(IPAddress address, TimeSpan timeout, CancellationToken token);
}

internal sealed class GuardianNetworkQualityCore
{
    internal const string ExternalProbeHost = "www.msftconnecttest.com";
    private static readonly TimeSpan MaximumProbeTimeout = TimeSpan.FromSeconds(5);
    private readonly IGuardianNetworkProbeSource _source;

    internal GuardianNetworkQualityCore() : this(new SystemGuardianNetworkProbeSource()) { }

    internal GuardianNetworkQualityCore(IGuardianNetworkProbeSource source) =>
        _source = source ?? throw new ArgumentNullException(nameof(source));

    internal async Task<GuardianNetworkQualitySnapshot> MeasureAsync(
        GuardianNetworkQualityOptions? options = null,
        GuardianNetworkBaseline? baseline = null,
        CancellationToken token = default)
    {
        options ??= GuardianNetworkQualityOptions.Default;
        ValidateOptions(options);
        if (baseline is not null) ValidateBaseline(baseline);
        token.ThrowIfCancellationRequested();
        var timestamp = DateTimeOffset.UtcNow;
        var trafficStart = Stopwatch.GetTimestamp();

        var adaptersBefore = await ExecuteBoundedAsync(
            cancellation => _source.GetAdaptersAsync(cancellation), options.ProbeTimeout, token);
        var adapterAvailability = adaptersBefore.Availability;
        var adapters = adaptersBefore.Value ?? [];
        var selectedAdapter = adapters.FirstOrDefault(adapter => adapter.IsUp && adapter.Gateway is
            { AddressFamily: AddressFamily.InterNetwork } address && !address.Equals(IPAddress.Any));
        var gateway = selectedAdapter?.Gateway;

        var gatewayPing = gateway is null
            ? MissingProbe(GuardianNetworkAvailability.Unavailable, "Kein IPv4-Standardgateway gemeldet.")
            : await PingBoundedAsync(gateway, options.ProbeTimeout, token);

        var externalDns = await ResolveBoundedAsync(ExternalProbeHost, options.ProbeTimeout, token);
        var externalPing = externalDns.Succeeded
            ? await PingBoundedAsync(externalDns.Addresses[0], options.ProbeTimeout, token)
            : MissingProbe(GuardianNetworkAvailability.Skipped, "Externe DNS-Auflösung lieferte keine Adresse; Ping ausgelassen.");

        GuardianNetworkDnsResult? targetDns = null;
        GuardianNetworkProbeResult? targetPing = null;
        if (!string.IsNullOrWhiteSpace(options.SelectedTarget))
        {
            targetDns = await ResolveBoundedAsync(options.SelectedTarget, options.ProbeTimeout, token);
            targetPing = targetDns.Succeeded
                ? await PingBoundedAsync(targetDns.Addresses[0], options.ProbeTimeout, token)
                : MissingProbe(GuardianNetworkAvailability.Skipped, "Ziel-DNS lieferte keine Adresse; Ping ausgelassen.");
        }

        var adaptersAfter = await ExecuteBoundedAsync(
            cancellation => _source.GetAdaptersAsync(cancellation), options.ProbeTimeout, token);
        var trafficEnd = Stopwatch.GetTimestamp();
        var traffic = MeasureTraffic(selectedAdapter?.Id, adapters, adaptersAfter.Value ?? [],
            Stopwatch.GetElapsedTime(trafficStart, trafficEnd).TotalSeconds);
        var applicableBaseline = baseline?.SelectedAdapterId is { } baselineAdapterId &&
            baselineAdapterId == selectedAdapter?.Id &&
            string.Equals(baseline.SelectedGateway, gateway?.ToString(), StringComparison.Ordinal)
            ? baseline : null;
        var comparison = Compare(applicableBaseline, gatewayPing, externalPing, externalDns, traffic);
        var adapterIssues = new[] { adaptersBefore, adaptersAfter }
            .Where(result => result.Availability != GuardianNetworkAvailability.Available)
            .Select(result => result.Detail);
        var adapterIssue = string.Join(" / ", adapterIssues);
        if (adapterIssue.Length > 4096) adapterIssue = adapterIssue[..4096];

        var preliminary = new GuardianNetworkQualitySnapshot(timestamp, adapterAvailability, adapters,
            gatewayPing, externalDns, externalPing, targetDns, targetPing, traffic, comparison,
            GuardianNetworkFaultDomain.Unknown, "Messwerte reichen nicht aus, um eine Fehlerdomäne festzulegen.")
        {
            SelectedAdapterId = selectedAdapter?.Id,
            AdapterIssue = adapterIssue.Length == 0 ? null : adapterIssue
        };
        var domain = Classify(preliminary, options.HighLocalTrafficThresholdMbps);
        return preliminary with
        {
            FaultDomain = domain,
            Assessment = Assessment(domain)
        };
    }

    internal static GuardianNetworkFaultDomain Classify(
        GuardianNetworkQualitySnapshot measurement,
        double? highLocalTrafficThresholdMbps)
    {
        ArgumentNullException.ThrowIfNull(measurement);
        if (highLocalTrafficThresholdMbps is { } configuredThreshold &&
            (!double.IsFinite(configuredThreshold) || configuredThreshold <= 0))
            throw new ArgumentOutOfRangeException(nameof(highLocalTrafficThresholdMbps));

        if (measurement.AdapterAvailability == GuardianNetworkAvailability.Available &&
            measurement.Adapters.Count > 0 && measurement.Adapters.All(adapter => !adapter.IsUp))
            return GuardianNetworkFaultDomain.Adapter;

        var vpnPresent = measurement.SelectedAdapterId is { } selectedId &&
            measurement.Adapters.Any(adapter => adapter.Id == selectedId && adapter.IsUp && adapter.IsVpn);
        var gatewayFailed = measurement.GatewayPing.Availability is
            GuardianNetworkAvailability.Unavailable or GuardianNetworkAvailability.TimedOut;
        var dnsFailed = measurement.ExternalDns.Availability is
            GuardianNetworkAvailability.Unavailable or GuardianNetworkAvailability.TimedOut;
        var externalFailed = measurement.ExternalPing.Availability is
            GuardianNetworkAvailability.Unavailable or GuardianNetworkAvailability.TimedOut;

        if (vpnPresent && (gatewayFailed || dnsFailed || externalFailed))
            return GuardianNetworkFaultDomain.Vpn;
        if (measurement.GatewayPing.Availability == GuardianNetworkAvailability.Available &&
            dnsFailed)
            return GuardianNetworkFaultDomain.Dns;
        if (gatewayFailed && externalFailed)
            return GuardianNetworkFaultDomain.Gateway;
        if (measurement.GatewayPing.Availability == GuardianNetworkAvailability.Available &&
            measurement.ExternalDns.Succeeded && externalFailed)
            return GuardianNetworkFaultDomain.Internet;

        var targetFailed = measurement.TargetDns?.Availability is
                GuardianNetworkAvailability.Unavailable or GuardianNetworkAvailability.TimedOut or GuardianNetworkAvailability.Failed ||
            measurement.TargetPing?.Availability is
                GuardianNetworkAvailability.Unavailable or GuardianNetworkAvailability.TimedOut or GuardianNetworkAvailability.Failed;
        if (measurement.ExternalPing.Succeeded && targetFailed)
            return GuardianNetworkFaultDomain.TargetOnly;

        if (measurement.LocalTraffic.Availability == GuardianNetworkAvailability.Available &&
            measurement.LocalTraffic.MegabitsPerSecond is { } traffic)
        {
            if (highLocalTrafficThresholdMbps is { } threshold && traffic >= threshold)
                return GuardianNetworkFaultDomain.HighLocalTraffic;
            if (highLocalTrafficThresholdMbps is null &&
                measurement.BaselineComparison is
                {
                    LocalTrafficBaselineMegabitsPerSecond: > 0,
                    LocalTrafficBaselineSampleCount: >= 3
                } baseline && traffic >= baseline.LocalTrafficBaselineMegabitsPerSecond!.Value * 2)
                return GuardianNetworkFaultDomain.HighLocalTraffic;
        }

        if (measurement.GatewayPing.Succeeded && measurement.ExternalPing.Succeeded && measurement.ExternalDns.Succeeded)
            return GuardianNetworkFaultDomain.Healthy;

        return GuardianNetworkFaultDomain.Unknown;
    }

    internal static GuardianNetworkBaseline CreateBaseline(GuardianNetworkQualitySnapshot measurement)
    {
        Validate(measurement);
        return new(AvailableValue(measurement.GatewayPing),
            AvailableValue(measurement.ExternalPing),
            measurement.ExternalDns.Succeeded ? measurement.ExternalDns.Milliseconds : null)
        {
            LocalTrafficMegabitsPerSecond = measurement.LocalTraffic.Availability == GuardianNetworkAvailability.Available &&
                measurement.SelectedAdapterId is not null ? measurement.LocalTraffic.MegabitsPerSecond : null,
            LocalTrafficSampleCount = measurement.LocalTraffic.Availability == GuardianNetworkAvailability.Available &&
                measurement.SelectedAdapterId is not null ? 1 : 0,
            SelectedAdapterId = measurement.SelectedAdapterId,
            SelectedGateway = measurement.SelectedAdapterId is { } adapterId
                ? measurement.Adapters.FirstOrDefault(adapter => adapter.Id == adapterId)?.Gateway?.ToString()
                : null
        };
    }

    internal static GuardianNetworkBaseline? CreateBaselineFromHistory(
        IReadOnlyList<GuardianNetworkHistoryPoint> history, string adapterId, string gateway)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (history.Count > 2880 || string.IsNullOrWhiteSpace(adapterId) || adapterId.Length > 1024 ||
            string.IsNullOrWhiteSpace(gateway) || gateway.Length > 64)
            throw new ArgumentException("Ungültiger Guardian-Netzwerk-Baselinekontext.");
        var context = history.Where(sample => sample.AdapterId == adapterId &&
                string.Equals(sample.Gateway, gateway, StringComparison.Ordinal))
            .OrderBy(sample => sample.CapturedAt).TakeLast(32).ToArray();
        if (context.Length == 0) return null;
        static double? Median(IEnumerable<double?> values)
        {
            var sorted = values.Where(value => value is { } number && double.IsFinite(number) && number >= 0)
                .Select(value => value!.Value).Order().ToArray();
            return sorted.Length == 0 ? null : sorted[sorted.Length / 2];
        }
        var trafficSamples = context.Where(sample => sample.TrafficState == GuardianNetworkAvailability.Available)
            .Select(sample => sample.TrafficMegabitsPerSecond).ToArray();
        var trafficMedian = trafficSamples.Length >= 3 ? Median(trafficSamples) : null;
        return new(
            Median(context.Where(sample => sample.GatewayState == GuardianNetworkAvailability.Available)
                .Select(sample => sample.GatewayMilliseconds)),
            Median(context.Where(sample => sample.InternetState == GuardianNetworkAvailability.Available)
                .Select(sample => sample.InternetMilliseconds)),
            Median(context.Where(sample => sample.DnsState == GuardianNetworkAvailability.Available)
                .Select(sample => sample.DnsMilliseconds))
        )
        {
            LocalTrafficMegabitsPerSecond = trafficMedian,
            LocalTrafficSampleCount = trafficMedian is null ? 0 : Math.Min(32, trafficSamples.Length),
            SelectedAdapterId = adapterId,
            SelectedGateway = gateway
        };
    }

    internal static void Validate(GuardianNetworkQualitySnapshot measurement)
    {
        ArgumentNullException.ThrowIfNull(measurement);
        static bool ValidTime(double? value) => value is null || double.IsFinite(value.Value) && value.Value >= 0;
        static bool ValidDelta(double? value) => value is null || double.IsFinite(value.Value);
        static bool ValidProbe(GuardianNetworkProbeResult? value) => value is not null &&
            Enum.IsDefined(value.Availability) && ValidTime(value.Milliseconds) &&
            value.Detail is not null && value.Detail.Length <= 4096;
        static bool ValidDns(GuardianNetworkDnsResult? value) => value is not null &&
            Enum.IsDefined(value.Availability) && ValidTime(value.Milliseconds) &&
            value.Host is { Length: > 0 and <= 253 } && value.Addresses is not null &&
            value.Addresses.Count <= 32 && value.Addresses.All(address => address is not null) &&
            value.Detail is not null && value.Detail.Length <= 4096;
        if (measurement.Timestamp == default || !Enum.IsDefined(measurement.AdapterAvailability) ||
            measurement.Adapters is null || measurement.Adapters.Count > 64 ||
            measurement.Adapters.Any(adapter => adapter is null || string.IsNullOrWhiteSpace(adapter.Id) ||
                adapter.Id.Length > 1024 || string.IsNullOrWhiteSpace(adapter.Name) || adapter.Name.Length > 1024 ||
                adapter.LinkSpeedBitsPerSecond is < 0 || adapter.Issue?.Length > 4096 ||
                adapter.Gateway is { AddressFamily: not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) }) ||
            measurement.SelectedAdapterId is { Length: > 1024 } || measurement.AdapterIssue?.Length > 4096 ||
            measurement.SelectedAdapterId is { } selected && !measurement.Adapters.Any(adapter => adapter.Id == selected) ||
            !ValidProbe(measurement.GatewayPing) || !ValidDns(measurement.ExternalDns) ||
            !ValidProbe(measurement.ExternalPing) || measurement.TargetDns is not null && !ValidDns(measurement.TargetDns) ||
            measurement.TargetPing is not null && !ValidProbe(measurement.TargetPing) ||
            measurement.LocalTraffic is null || !Enum.IsDefined(measurement.LocalTraffic.Availability) ||
            !ValidTime(measurement.LocalTraffic.MegabitsPerSecond) ||
            measurement.LocalTraffic.Detail is null || measurement.LocalTraffic.Detail.Length > 4096 ||
            measurement.BaselineComparison is { } comparison &&
                (!ValidDelta(comparison.GatewayPingDeltaMilliseconds) || !ValidDelta(comparison.ExternalPingDeltaMilliseconds) ||
                 !ValidDelta(comparison.ExternalDnsDeltaMilliseconds) || !ValidDelta(comparison.LocalTrafficDeltaMegabitsPerSecond) ||
                 !ValidTime(comparison.LocalTrafficBaselineMegabitsPerSecond) ||
                 comparison.LocalTrafficBaselineSampleCount is < 0 or > 32 ||
                 comparison.LocalTrafficBaselineSampleCount > 0 && comparison.LocalTrafficBaselineMegabitsPerSecond is null) ||
            !Enum.IsDefined(measurement.FaultDomain) || measurement.Assessment is null || measurement.Assessment.Length > 4096)
            throw new InvalidDataException("Guardian-Netzwerkprobe verletzt ihren Datenvertrag.");
    }

    private static void ValidateBaseline(GuardianNetworkBaseline baseline)
    {
        static bool Valid(double? value) => value is null || double.IsFinite(value.Value) && value.Value >= 0;
        if (!Valid(baseline.GatewayPingMilliseconds) || !Valid(baseline.ExternalPingMilliseconds) ||
            !Valid(baseline.ExternalDnsMilliseconds) || !Valid(baseline.LocalTrafficMegabitsPerSecond) ||
            baseline.LocalTrafficSampleCount is < 0 or > 32 ||
            baseline.SelectedAdapterId is { Length: > 1024 } ||
            baseline.SelectedGateway is { Length: > 64 } ||
            baseline.LocalTrafficSampleCount > 0 &&
                (baseline.LocalTrafficMegabitsPerSecond is null || baseline.SelectedAdapterId is null ||
                 baseline.SelectedGateway is null) ||
            baseline.LocalTrafficSampleCount == 0 && baseline.LocalTrafficMegabitsPerSecond is not null)
            throw new InvalidDataException("Guardian-Netzwerkbaseline verletzt ihren Datenvertrag.");
    }

    private async Task<GuardianNetworkDnsResult> ResolveBoundedAsync(
        string host,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (IPAddress.TryParse(host, out var address))
            return new(host, GuardianNetworkAvailability.Skipped, null, [address],
                "Ziel ist bereits eine IP-Adresse; keine DNS-Abfrage durchgeführt.");

        var result = await ExecuteBoundedAsync(
            cancellation => _source.ResolveAsync(host, cancellation), timeout, token);
        var addresses = result.Value ?? [];
        var availability = result.Availability == GuardianNetworkAvailability.Available && addresses.Length == 0
            ? GuardianNetworkAvailability.Unavailable
            : result.Availability;
        return new(host, availability, result.Milliseconds, addresses,
            addresses.Length == 0 && availability == GuardianNetworkAvailability.Unavailable
                ? "DNS-Auflösung lieferte keine Adressen."
                : result.Detail);
    }

    private async Task<GuardianNetworkProbeResult> PingBoundedAsync(
        IPAddress address,
        TimeSpan timeout,
        CancellationToken token)
    {
        var result = await ExecuteBoundedAsync(
            cancellation => _source.PingAsync(address, timeout, cancellation), timeout, token);
        return result.Value is not null
            ? result.Value
            : new(result.Availability, null, result.Detail);
    }

    private static async Task<BoundedResult<T>> ExecuteBoundedAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        TimeSpan timeout,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        var timer = Stopwatch.StartNew();
        try
        {
            var value = await operation(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            timer.Stop();
            return new(value, GuardianNetworkAvailability.Available, timer.Elapsed.TotalMilliseconds, "Probe abgeschlossen.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            timer.Stop();
            return new(default, GuardianNetworkAvailability.TimedOut, timer.Elapsed.TotalMilliseconds,
                $"Probe überschritt das Zeitlimit von {timeout.TotalMilliseconds:0} ms.");
        }
        catch (Exception ex) when (ex is NetworkInformationException or PingException or SocketException or
            InvalidOperationException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            timer.Stop();
            return new(default, GuardianNetworkAvailability.Failed, timer.Elapsed.TotalMilliseconds,
                $"Probe nicht verfügbar: {ex.Message}");
        }
    }

    private static GuardianNetworkTrafficResult MeasureTraffic(
        string? selectedAdapterId,
        IReadOnlyList<GuardianNetworkAdapter> before,
        IReadOnlyList<GuardianNetworkAdapter> after,
        double elapsedSeconds)
    {
        if (selectedAdapterId is null || !double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0)
            return new(GuardianNetworkAvailability.Unavailable, null,
                "Ausgewählter Gatewayadapter, Zähler oder gültiges Messintervall nicht verfügbar.");
        var previous = before.Where(adapter => adapter.IsUp && adapter.Id == selectedAdapterId)
            .ToDictionary(adapter => adapter.Id, StringComparer.Ordinal);
        var bytes = 0d;
        var observed = 0;
        foreach (var adapter in after.Where(adapter => adapter.IsUp && adapter.Id == selectedAdapterId))
        {
            if (!previous.TryGetValue(adapter.Id, out var old)) continue;
            if (adapter.BytesReceived is { } received && old.BytesReceived is { } oldReceived && received >= oldReceived)
            {
                bytes += received - oldReceived;
                observed++;
            }
            if (adapter.BytesSent is { } sent && old.BytesSent is { } oldSent && sent >= oldSent)
            {
                bytes += sent - oldSent;
                observed++;
            }
        }
        if (observed == 0)
            return new(GuardianNetworkAvailability.Unavailable, null,
                "Keine monotonen Bytes-Zählerpaare für den ausgewählten Gatewayadapter verfügbar.");
        var rate = bytes * 8d / elapsedSeconds / 1_000_000d;
        return new(GuardianNetworkAvailability.Available, rate,
            $"Gemittelter Empfangs-/Sendezählerdurchsatz des ausgewählten Gatewayadapters über {elapsedSeconds:0.000} s.");
    }

    private static GuardianNetworkBaselineComparison? Compare(
        GuardianNetworkBaseline? baseline,
        GuardianNetworkProbeResult gateway,
        GuardianNetworkProbeResult external,
        GuardianNetworkDnsResult dns,
        GuardianNetworkTrafficResult traffic)
    {
        if (baseline is null) return null;
        return new(Delta(gateway.Milliseconds, baseline.GatewayPingMilliseconds, gateway.Succeeded),
            Delta(external.Milliseconds, baseline.ExternalPingMilliseconds, external.Succeeded),
            Delta(dns.Milliseconds, baseline.ExternalDnsMilliseconds, dns.Succeeded))
        { LocalTrafficDeltaMegabitsPerSecond = Delta(traffic.MegabitsPerSecond,
            baseline.LocalTrafficMegabitsPerSecond, traffic.Availability == GuardianNetworkAvailability.Available),
            LocalTrafficBaselineMegabitsPerSecond = baseline.LocalTrafficMegabitsPerSecond,
            LocalTrafficBaselineSampleCount = baseline.LocalTrafficSampleCount };
    }

    private static double? Delta(double? current, double? baseline, bool available) =>
        available && current is not null && baseline is not null ? current.Value - baseline.Value : null;

    private static double? AvailableValue(GuardianNetworkProbeResult result) =>
        result.Succeeded ? result.Milliseconds : null;

    private static GuardianNetworkProbeResult MissingProbe(GuardianNetworkAvailability state, string detail) =>
        new(state, null, detail);

    private static string Assessment(GuardianNetworkFaultDomain domain) => domain switch
    {
        GuardianNetworkFaultDomain.Healthy => "Externe DNS- und ICMP-Probe waren erfolgreich; Gateway-Messwert bleibt separat zu bewerten. Keine allgemeine Verfügbarkeitsgarantie.",
        GuardianNetworkFaultDomain.Adapter => "Es wurde kein aktiver Netzwerkadapter beobachtet.",
        GuardianNetworkFaultDomain.Gateway => "Gateway- und externe ICMP-Probe fehlgeschlagen; Fehlerdomäne Gateway ist eine begrenzte Indikation.",
        GuardianNetworkFaultDomain.Dns => "Gateway antwortet, aber die externe DNS-Auflösung ist fehlgeschlagen.",
        GuardianNetworkFaultDomain.Internet => "Gateway und DNS sind verfügbar, die externe ICMP-Probe ist fehlgeschlagen.",
        GuardianNetworkFaultDomain.TargetOnly => "Standardproben sind erfolgreich, nur das optionale Ziel ist fehlgeschlagen.",
        GuardianNetworkFaultDomain.Vpn => "Bei aktiv beobachtetem VPN-Adapter sind eine oder mehrere Erreichbarkeitsproben fehlgeschlagen.",
        GuardianNetworkFaultDomain.HighLocalTraffic => "Gemessener lokaler Netzwerkdurchsatz überschreitet den konfigurierten Schwellenwert oder liegt mindestens doppelt so hoch wie die qualifizierte eigene Baseline.",
        _ => "Messwerte reichen nicht aus, um eine Fehlerdomäne festzulegen."
    };

    private static void ValidateOptions(GuardianNetworkQualityOptions options)
    {
        if (options.ProbeTimeout < TimeSpan.FromMilliseconds(100) || options.ProbeTimeout > MaximumProbeTimeout)
            throw new ArgumentOutOfRangeException(nameof(options), "Probe-Zeitlimit muss zwischen 100 ms und 5 s liegen.");
        if (options.HighLocalTrafficThresholdMbps is { } threshold &&
            (!double.IsFinite(threshold) || threshold <= 0))
            throw new ArgumentOutOfRangeException(nameof(options), "Lokaler Durchsatzschwellenwert muss positiv und endlich sein.");
        if (options.SelectedTarget is { Length: > 253 } ||
            options.SelectedTarget is { Length: > 0 } target &&
            !IPAddress.TryParse(target, out _) && Uri.CheckHostName(target) == UriHostNameType.Unknown)
            throw new ArgumentException("Optionales Ziel muss eine gültige IP-Adresse oder ein Hostname sein.", nameof(options));
    }

    private sealed record BoundedResult<T>(
        T? Value,
        GuardianNetworkAvailability Availability,
        double? Milliseconds,
        string Detail);
}

internal sealed class SystemGuardianNetworkProbeSource : IGuardianNetworkProbeSource
{
    public Task<IReadOnlyList<GuardianNetworkAdapter>> GetAdaptersAsync(CancellationToken token) =>
        Task.Run<IReadOnlyList<GuardianNetworkAdapter>>(() =>
        {
            token.ThrowIfCancellationRequested();
            var result = NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(network =>
            {
                IPInterfaceStatistics? statistics = null;
                string? issue = null;
                try { statistics = network.GetIPStatistics(); }
                catch (NetworkInformationException ex)
                {
                    Trace.TraceError("Guardian Netzwerkadapter {0}: {1}", network.Name, ex);
                    issue = "Adapterzähler nicht lesbar: " + ex.Message;
                }
                var properties = network.GetIPProperties();
                var gateway = properties.GatewayAddresses
                    .Select(entry => entry.Address)
                    .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork &&
                        !address.Equals(IPAddress.Any));
                return new GuardianNetworkAdapter(network.Id, network.Name,
                    network.OperationalStatus == OperationalStatus.Up, IsVpn(network),
                    gateway,
                    statistics is null ? null : Counter(statistics.BytesReceived),
                    statistics is null ? null : Counter(statistics.BytesSent),
                    network.Speed >= 0 ? network.Speed : null,
                    issue,
                    properties.UnicastAddresses.Select(entry => entry.Address).ToArray());
            }).ToArray();
            token.ThrowIfCancellationRequested();
            return result;
        }, token);

    private static ulong? Counter(long value) => value >= 0 ? (ulong)value : null;

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken token) =>
        Dns.GetHostAddressesAsync(host, token);

    public async Task<GuardianNetworkProbeResult> PingAsync(
        IPAddress address,
        TimeSpan timeout,
        CancellationToken token)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(address, timeout, cancellationToken: token).ConfigureAwait(false);
        return reply.Status == IPStatus.Success
            ? new(GuardianNetworkAvailability.Available, reply.RoundtripTime, $"ICMP reply from {reply.Address}.")
            : new(reply.Status == IPStatus.TimedOut
                    ? GuardianNetworkAvailability.TimedOut
                    : GuardianNetworkAvailability.Unavailable,
                null, $"ICMP status: {reply.Status}.");
    }

    private static bool IsVpn(NetworkInterface network)
    {
        if (network.NetworkInterfaceType == NetworkInterfaceType.Tunnel) return true;
        var identity = network.Name + " " + network.Description;
        return new[] { "vpn", "wireguard", "openvpn", "tailscale", "zerotier", "wintun", "tap-" }
            .Any(token => identity.Contains(token, StringComparison.OrdinalIgnoreCase));
    }
}
