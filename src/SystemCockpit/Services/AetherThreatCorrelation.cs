namespace SystemCockpit.Services;

internal sealed record AetherThreatSignal(
    string Source,
    string? ThreatId,
    string? ThreatName,
    DateTimeOffset ObservedAt,
    string Component,
    AetherHealthClassification Classification);

internal sealed record AetherCorrelatedThreat(
    DateTimeOffset ObservedAt,
    IReadOnlyList<string> Sources,
    IReadOnlyList<string> Components,
    AetherHealthClassification Classification,
    int SignalCount);

internal static class AetherThreatCorrelation
{
    internal static IReadOnlyList<AetherCorrelatedThreat> Correlate(
        IReadOnlyList<AetherThreatSignal> signals)
    {
        ArgumentNullException.ThrowIfNull(signals);
        if (signals.Count > 1000 || signals.Any(signal => signal is null ||
            string.IsNullOrWhiteSpace(signal.Source) || signal.Source.Length > 128 ||
            signal.ObservedAt == default || string.IsNullOrWhiteSpace(signal.Component) ||
            signal.Component.Length > 64 ||
            signal.ThreatId?.Length > 256 || signal.ThreatName?.Length > 256))
            throw new ArgumentException("Threat-Signale sind ungültig oder überschreiten das Budget.", nameof(signals));

        var groups = new List<List<AetherThreatSignal>>();
        foreach (var signal in signals.OrderBy(item => item.ObservedAt))
        {
            var group = groups.FirstOrDefault(items => items.Any(existing => Matches(existing, signal)));
            if (group is null)
                groups.Add([signal]);
            else
                group.Add(signal);
        }

        return groups.Select(group => new AetherCorrelatedThreat(
                group.Max(item => item.ObservedAt),
                group.Select(item => item.Source).Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal).ToArray(),
                group.Select(item => NormalizeComponent(item.Component))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                group.MaxBy(item => (int)item.Classification)!.Classification,
                group.Count))
            .OrderBy(item => item.ObservedAt)
            .ToArray();
    }

    internal static IReadOnlyList<AetherHealthObservation> ToObservations(
        IReadOnlyList<AetherThreatSignal> signals, string? defenderError = null,
        string? eventError = null)
    {
        var correlated = Correlate(signals);
        var providerError = defenderError is not null || eventError is not null;
        var at = correlated.Count == 0 ? DateTimeOffset.UtcNow :
            correlated.Max(item => item.ObservedAt);
        var sourceNames = correlated.SelectMany(item => item.Sources)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(8).ToArray();
        var components = correlated.SelectMany(item => item.Components)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(8).ToArray();
        var sourceText = sourceNames.Length == 0 ? "keine Quelle verfügbar" : string.Join(", ", sourceNames);
        var componentText = components.Length == 0 ? "keine Komponente erfasst" : string.Join(", ", components);
        var hasEvidence = correlated.Count > 0;
        var cause = hasEvidence
            ? $"{correlated.Count} eindeutige Erkennung(en) aus {signals.Count} Quellmeldung(en); Komponenten: {componentText}."
            : providerError
                ? "Keine Erkennungen bestätigt; mindestens eine lokale Sicherheitsquelle ist nicht verfügbar."
                : "Keine Defender- oder Windows-Security-Erkennungen im begrenzten Abfragefenster.";
        var availability = providerError && !hasEvidence
            ? AetherHealthAvailability.Unavailable : AetherHealthAvailability.Available;
        var classification = hasEvidence ? AetherHealthClassification.SecurityAttention :
            providerError ? AetherHealthClassification.Degraded :
            AetherHealthClassification.Healthy;

        return
        [
            new("security.threats", AetherHealthDomain.Security,
                sourceNames.Length == 0 ? "Defender / Windows Security" : string.Join(" + ", sourceNames),
                cause, availability, classification, at,
                $"unique={correlated.Count}; sources={sourceText}; components={componentText}",
                hasEvidence ? "Erkennungsdetails manuell in Windows-Sicherheit prüfen." : null,
                AutomaticallyRepairable: false, UserApprovalRequired: hasEvidence),
            new("security.threats.defender-source", AetherHealthDomain.Security,
                "Microsoft Defender", defenderError is null
                    ? "Defender-Abfrage verfügbar." : "Defender-Abfrage fehlgeschlagen: " + defenderError,
                defenderError is null ? AetherHealthAvailability.Available :
                    AetherHealthAvailability.Unavailable,
                defenderError is null ? AetherHealthClassification.Information :
                    AetherHealthClassification.Degraded, at),
            new("security.threats.event-source", AetherHealthDomain.Security,
                "Windows Defender Operational Log", eventError is null
                    ? "Ereignisabfrage verfügbar." : "Ereignisabfrage fehlgeschlagen: " + eventError,
                eventError is null ? AetherHealthAvailability.Available :
                    AetherHealthAvailability.Unavailable,
                eventError is null ? AetherHealthClassification.Information :
                    AetherHealthClassification.Degraded, at)
        ];
    }

    internal static string NormalizeComponent(string component)
    {
        if (component.Contains("file", StringComparison.OrdinalIgnoreCase) ||
            component.Contains("resource", StringComparison.OrdinalIgnoreCase))
            return "Datei";
        if (component.Contains("process", StringComparison.OrdinalIgnoreCase))
            return "Prozess";
        if (component.Contains("service", StringComparison.OrdinalIgnoreCase))
            return "Dienst";
        if (component.Contains("network", StringComparison.OrdinalIgnoreCase))
            return "Netzwerk";
        return "Unbekannt";
    }

    private static bool Matches(AetherThreatSignal left, AetherThreatSignal right)
    {
        if (!string.IsNullOrWhiteSpace(left.ThreatId) && !string.IsNullOrWhiteSpace(right.ThreatId) &&
            string.Equals(left.ThreatId, right.ThreatId, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.IsNullOrWhiteSpace(left.ThreatName) || string.IsNullOrWhiteSpace(right.ThreatName) ||
            !string.Equals(NormalizeName(left.ThreatName), NormalizeName(right.ThreatName),
                StringComparison.Ordinal) ||
            NormalizeComponent(left.Component) != "Unbekannt" &&
            NormalizeComponent(right.Component) != "Unbekannt" &&
            NormalizeComponent(left.Component) != NormalizeComponent(right.Component))
            return false;
        return (left.ObservedAt - right.ObservedAt).Duration() <= TimeSpan.FromMinutes(5);
    }

    private static string NormalizeName(string value) =>
        string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToUpperInvariant();
}
