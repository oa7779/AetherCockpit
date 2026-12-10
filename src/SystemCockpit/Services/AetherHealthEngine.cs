using System.Collections.Immutable;

namespace SystemCockpit.Services;

internal enum AetherHealthTrigger
{
    Guardian,
    Maintenance,
    HelpAlarm
}

internal enum AetherHealthActionLevel
{
    Observe,
    Automatic,
    UserDecision,
    Administrative,
    Critical
}

internal sealed record AetherHealthDecision(
    AetherHealthActionLevel Level,
    GuardianFindingObservation Observation,
    GuardianActionId? Action,
    string Reason);

internal sealed class AetherHealthEngine
{
    private static readonly ImmutableArray<string> SelfHealingKeys =
        ["aether-runtime:phi4-mini:3.8b", "aether-server:manager",
            "aether-maintenance-service:worker"];

    internal AetherHealthDecision Evaluate(AetherHealthTrigger trigger,
        GuardianFindingObservation observation, CockpitSettings settings)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = observation with
        {
            Summary = observation.Summary.Trim(),
            Components = observation.Components.Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToArray(),
            Evidence = observation.Evidence.TakeLast(64).ToArray()
        };
        if (string.IsNullOrWhiteSpace(normalized.Summary))
            throw new ArgumentException("Health-Beobachtung benötigt eine zusammenhängende Aussage.");

        if (normalized.Severity == GuardianCaseSeverity.Critical)
            return new(AetherHealthActionLevel.Critical, normalized, null,
                "Kritischer Fall: keine autonome Reparatur; Belege sichern und eskalieren.");
        if (!SelfHealingKeys.Contains(normalized.CorrelationKey, StringComparer.Ordinal))
            return new(ActionLevel(normalized.Severity, trigger), normalized, null,
                "Kein freigegebener autonomer AETHER-Recovery-Vertrag für diesen Fall.");

        var action = normalized.CorrelationKey is "aether-runtime:phi4-mini:3.8b" or
            "aether-maintenance-service:worker"
            ? GuardianActionId.RestartAetherRuntime
            : GuardianActionId.ReconnectAetherServer;
        bool enabled = action == GuardianActionId.RestartAetherRuntime
            ? settings.GuardianAetherRuntimeRecoveryEnabled
            : settings.GuardianAetherServerRecoveryEnabled;
        var actionId = action == GuardianActionId.RestartAetherRuntime
            ? "aether.runtime.restart" : "aether.server.reconnect";
        var approval = AetherRepairCatalog.Decide(actionId,
            new(AetherApprovalSource.None, false, enabled, ServerRequested: false));
        if (!approval.AllowedAutomatically)
            return new(AetherHealthActionLevel.UserDecision, normalized, action,
                approval.Reason);
        return new(AetherHealthActionLevel.Automatic, normalized, action,
            approval.Reason + " Besitzer-, Lease- und Wirkungsprüfung bleiben erforderlich.");
    }

    internal AetherHealthDecision EvaluateMaintenance(GuardianArtifact maintenance,
        CockpitSettings settings)
    {
        ArgumentNullException.ThrowIfNull(maintenance);
        var observation = new GuardianFindingObservation(
            "maintenance:" + maintenance.Id.ToString("N"),
            "maintenance-" + maintenance.Id.ToString("N"), DateTimeOffset.UtcNow,
            GuardianCaseSeverity.Medium, ["AETHER Wartung"], maintenance.Summary,
            [new(DateTimeOffset.UtcNow, "AETHER Wartung", maintenance.Name,
                new Dictionary<string, string>
                {
                    ["kind"] = maintenance.Kind.ToString(),
                    ["pinned"] = maintenance.Pinned.ToString()
                })], null, null);
        return Evaluate(AetherHealthTrigger.Maintenance, observation, settings);
    }

    internal AetherHealthClassification ClassifySystem(
        IEnumerable<AetherHealthObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        var configured = observations.Where(item =>
            item.Availability is AetherHealthAvailability.Available or AetherHealthAvailability.Unavailable)
            .Select(item => item.Classification).ToArray();
        if (configured.Length == 0)
            return AetherHealthClassification.Information;
        foreach (var classification in new[]
        {
            AetherHealthClassification.Critical,
            AetherHealthClassification.SecurityAttention,
            AetherHealthClassification.RestartRequired,
            AetherHealthClassification.UserApprovalRequired,
            AetherHealthClassification.Repairable,
            AetherHealthClassification.ActionRecommended,
            AetherHealthClassification.Degraded
        })
            if (configured.Contains(classification))
                return classification;
        return configured.All(item => item == AetherHealthClassification.Healthy)
            ? AetherHealthClassification.Healthy
            : AetherHealthClassification.Information;
    }

    private static AetherHealthActionLevel ActionLevel(GuardianCaseSeverity severity,
        AetherHealthTrigger trigger) => trigger == AetherHealthTrigger.Maintenance &&
            severity != GuardianCaseSeverity.Critical
            ? AetherHealthActionLevel.UserDecision
            : severity switch
        {
            GuardianCaseSeverity.High when trigger == AetherHealthTrigger.HelpAlarm =>
                AetherHealthActionLevel.Administrative,
            GuardianCaseSeverity.High => AetherHealthActionLevel.UserDecision,
            GuardianCaseSeverity.Medium => AetherHealthActionLevel.Observe,
            _ => AetherHealthActionLevel.Observe
        };
}
