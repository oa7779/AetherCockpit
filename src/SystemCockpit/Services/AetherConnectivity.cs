namespace SystemCockpit.Services;

internal enum AetherConnectorState
{
    NotConfigured, Offline, Connecting, Connected, AuthenticationRequired, Degraded, Error
}

internal enum AetherTransportState { NotConfigured, Offline, Available, Error }

internal sealed record AetherBusinessConnection(
    string ConnectorId,
    AetherConnectorState State,
    string Detail,
    DateTimeOffset CheckedAt,
    string? ServerState = null);

internal sealed record AetherTransportConnection(
    string TransportId,
    AetherTransportState State,
    string Detail,
    DateTimeOffset CheckedAt);

internal interface IAetherBusinessConnector
{
    Task<AetherBusinessConnection> ProbeAsync(CancellationToken token);
}

internal static class AetherConnectionResolver
{
    internal static AetherTransportConnection ResolveInternet(bool? reachable, DateTimeOffset at) =>
        reachable switch
        {
            true => new("internet", AetherTransportState.Available,
                "Lokale Erreichbarkeitsprobe erfolgreich.", at),
            false => new("internet", AetherTransportState.Offline,
                "Internet-Transport nicht erreichbar; Geschäftsdienste bleiben separat bewertet.", at),
            null => new("internet", AetherTransportState.Error,
                "Internet-Transportstatus unbekannt; es wird kein Connectorstatus abgeleitet.", at)
        };
}

internal static class AetherConnectivityMapper
{
    internal static AetherBusinessConnection FromManagerProbe(ManagerConnectionProbeResult probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var state = !probe.Enabled ? AetherConnectorState.NotConfigured :
            probe.ConnectionFailure ? AetherConnectorState.Offline :
            !probe.Reachable ? AetherConnectorState.AuthenticationRequired :
            probe.ServerState is null ? AetherConnectorState.Degraded :
            probe.ServerState.Equals("approved", StringComparison.OrdinalIgnoreCase)
                ? AetherConnectorState.Connected : AetherConnectorState.AuthenticationRequired;
        var detail = state == AetherConnectorState.NotConfigured
            ? "NOT CONFIGURED – CONTRACT MISSING: AETHER Manager-Reporting ist deaktiviert."
            : Bound(probe.Detail, 2048);
        return new("aether-manager", state, detail, probe.CheckedAt, probe.ServerState);
    }

    internal static AetherBusinessConnection NotConfigured(string connectorId, DateTimeOffset at) =>
        new(connectorId, AetherConnectorState.NotConfigured,
            "NOT CONFIGURED – CONTRACT MISSING: Es ist kein realer Connectorvertrag vorhanden.", at);

    internal static AetherHealthObservation ToHealth(AetherBusinessConnection connection,
        string key, string displayName)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var (availability, classification) = connection.State switch
        {
            AetherConnectorState.NotConfigured =>
                (AetherHealthAvailability.NotConfigured, AetherHealthClassification.Information),
            AetherConnectorState.Offline =>
                (AetherHealthAvailability.Unavailable, AetherHealthClassification.Degraded),
            AetherConnectorState.Connecting =>
                (AetherHealthAvailability.Unknown, AetherHealthClassification.Information),
            AetherConnectorState.Connected =>
                (AetherHealthAvailability.Available, AetherHealthClassification.Healthy),
            AetherConnectorState.AuthenticationRequired =>
                (AetherHealthAvailability.Available, AetherHealthClassification.ActionRecommended),
            AetherConnectorState.Degraded or AetherConnectorState.Error =>
                (AetherHealthAvailability.Unavailable, AetherHealthClassification.Degraded),
            _ => throw new ArgumentOutOfRangeException(nameof(connection))
        };
        return new(key, AetherHealthDomain.Connectivity, displayName,
            Bound(connection.Detail, 2048), availability, classification, connection.CheckedAt,
            connection.State.ToString() + (connection.ServerState is null ? "" : ":" + connection.ServerState),
            connection.State == AetherConnectorState.AuthenticationRequired
                ? "Connector authentifizieren oder lokal freigeben." : null);
    }

    internal static AetherHealthObservation NotConfiguredHealth(string key, string displayName,
        DateTimeOffset at) =>
        new(key, AetherHealthDomain.Connectivity, displayName,
            "NOT CONFIGURED – CONTRACT MISSING: Kein realer lokaler Vertrag ist eingerichtet.",
            AetherHealthAvailability.NotConfigured, AetherHealthClassification.Information, at,
            "NotConfigured");

    private static string Bound(string value, int maximumLength) =>
        value.Length <= maximumLength ? value : value[..maximumLength];
}
