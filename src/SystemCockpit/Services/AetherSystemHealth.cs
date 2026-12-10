using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AetherOperations;

namespace SystemCockpit.Services;

internal enum AetherHealthDomain { System, Windows, Network, Security, Aether, Connectivity }
internal enum AetherHealthAvailability { Available, Unknown, NotConfigured, Unavailable }
internal enum AetherHealthClassification
{
    Healthy, Information, Degraded, ActionRecommended, Repairable, UserApprovalRequired,
    RestartRequired, SecurityAttention, Critical
}
internal enum AetherWatchFrequency { Fast, Normal, Slow, EventDriven }
internal enum AetherHealthHistoryKind
{
    StateChanged, ProblemDetected, ProblemResolved, AutomaticRepair, UserAction,
    RestartRequired, SecurityEvent, ConnectivityChanged
}

internal sealed record AetherHealthObservation(
    string Key,
    AetherHealthDomain Domain,
    string Source,
    string Cause,
    AetherHealthAvailability Availability,
    AetherHealthClassification Classification,
    DateTimeOffset ObservedAt,
    string? Value = null,
    string? RecommendedAction = null,
    bool AutomaticallyRepairable = false,
    bool UserApprovalRequired = false);

internal sealed record AetherHealthHistoryEntry(DateTimeOffset At, AetherHealthHistoryKind Kind,
    string Key, string Summary, AetherHealthClassification Classification);
internal sealed record AetherProbeSnapshot(ProbeReport Report, DateTimeOffset CapturedAt);

internal sealed record AetherSystemHealthSnapshot(
    DateTimeOffset CapturedAt,
    ImmutableDictionary<string, AetherHealthObservation> Observations,
    AetherHealthClassification Classification,
    DateTimeOffset? LastSuccessfulHealthCycle,
    string? LastError,
    DateTimeOffset? NextPlannedCheck)
{
    internal static AetherSystemHealthSnapshot Empty(DateTimeOffset now)
    {
        var observations = new[]
        {
            Unknown("system.cpu", AetherHealthDomain.System, "CPU", now),
            Unknown("system.ram", AetherHealthDomain.System, "RAM", now),
            Unknown("system.gpu", AetherHealthDomain.System, "GPU", now),
            Unknown("system.storage", AetherHealthDomain.System, "Speicher", now),
            Unknown("system.temperature", AetherHealthDomain.System, "Temperatursensoren", now),
            Unknown("system.services", AetherHealthDomain.System, "Kritische Dienste", now),
            Unknown("system.processes", AetherHealthDomain.System, "Prozesszustände", now),
            Unknown("windows.updates", AetherHealthDomain.Windows, "Windows Update", now),
            Unknown("windows.restart", AetherHealthDomain.Windows, "Ausstehender Neustart", now),
            Unknown("windows.maintenance", AetherHealthDomain.Windows, "Wartungszustand", now),
            Unknown("network.adapters", AetherHealthDomain.Network, "Netzwerkadapter", now),
            Unknown("network.ip", AetherHealthDomain.Network, "IP-Konfiguration", now),
            Unknown("network.gateway", AetherHealthDomain.Network, "Gateway", now),
            Unknown("network.dns", AetherHealthDomain.Network, "DNS", now),
            Unknown("network.internet", AetherHealthDomain.Network, "Internet", now),
            Unknown("security.defender", AetherHealthDomain.Security, "Defender", now),
            Unknown("security.defender.management", AetherHealthDomain.Security, "Defender-Verwaltung", now),
            Unknown("security.firewall", AetherHealthDomain.Security, "Firewall", now),
            Unknown("security.threats", AetherHealthDomain.Security, "Bedrohungen", now),
            Unknown("security.threats.defender-source", AetherHealthDomain.Security, "Defender-Erkennungen", now),
            Unknown("security.threats.event-source", AetherHealthDomain.Security, "Windows-Security-Ereignisse", now),
            Unknown("security.intelligence", AetherHealthDomain.Security, "Security Intelligence", now),
            Unknown("security.scan", AetherHealthDomain.Security, "Letzter Defender-Scan", now),
            Unknown("aether.core", AetherHealthDomain.Aether, "AETHER Core", now),
            Unknown("aether.integrity", AetherHealthDomain.Aether, "AETHER-Integritätsprüfung", now),
            Unknown("aether.integrity.verifier", AetherHealthDomain.Aether, "AETHER-Komponentenmanifest", now),
            Unknown("aether.audit", AetherHealthDomain.Aether, "AETHER Audit", now),
            Unknown("aether.guardian", AetherHealthDomain.Aether, "Guardian", now),
            Unknown("aether.renderer", AetherHealthDomain.Aether, "Semantic Renderer", now),
            Unknown("aether.watch", AetherHealthDomain.Aether, "Watch-Service", now),
            Unknown("connectivity.aria", AetherHealthDomain.Connectivity, "ARIA", now, true),
            Unknown("connectivity.server", AetherHealthDomain.Connectivity, "AETHER Server", now, true),
            Unknown("connectivity.enterprise", AetherHealthDomain.Connectivity, "Unternehmen", now, true),
            Unknown("connectivity.microsoft365", AetherHealthDomain.Connectivity, "Microsoft 365", now, true),
            Unknown("connectivity.sharepoint", AetherHealthDomain.Connectivity, "SharePoint", now, true),
            Unknown("connectivity.vpn", AetherHealthDomain.Connectivity, "VPN-Transport", now),
            Unknown("connectivity.offline", AetherHealthDomain.Connectivity, "Offlinezustand", now)
        }.ToImmutableDictionary(item => item.Key, StringComparer.Ordinal);
        return new(now, observations, AetherHealthClassification.Information, null, null, null);
    }

    private static AetherHealthObservation Unknown(string key, AetherHealthDomain domain,
        string source, DateTimeOffset now, bool notConfigured = false) =>
        new(key, domain, source, notConfigured
            ? "NOT CONFIGURED – CONTRACT MISSING: Externer Vertrag ist nicht konfiguriert." :
            "Noch keine Messung verfügbar.",
            notConfigured ? AetherHealthAvailability.NotConfigured : AetherHealthAvailability.Unknown,
            AetherHealthClassification.Information, now);
}

internal interface IAetherSystemHealthProvider
{
    string Id { get; }
    AetherWatchFrequency Frequency { get; }
    TimeSpan Interval { get; }
    Task<IReadOnlyList<AetherHealthObservation>> ReadAsync(CancellationToken cancellationToken);
}

internal sealed class DelegateAetherSystemHealthProvider(
    string id, AetherWatchFrequency frequency, TimeSpan interval,
    Func<CancellationToken, Task<IReadOnlyList<AetherHealthObservation>>> read)
    : IAetherSystemHealthProvider
{
    public string Id { get; } = id;
    public AetherWatchFrequency Frequency { get; } = frequency;
    public TimeSpan Interval { get; } = interval;
    public Task<IReadOnlyList<AetherHealthObservation>> ReadAsync(CancellationToken cancellationToken) =>
        read(cancellationToken);
}

internal static class AetherSystemHealthMapper
{
    internal static IReadOnlyList<AetherHealthObservation> FromRendererState(
        AetherPresenceState state, DateTimeOffset observedAt)
    {
        var (cause, classification, availability) = state switch
        {
            AetherPresenceState.NemotronError or AetherPresenceState.Error =>
                ("Semantic Renderer meldet einen Fehler.", AetherHealthClassification.Degraded,
                    AetherHealthAvailability.Available),
            AetherPresenceState.SemanticAccepted =>
                ("Lokaler Semantic Renderer hat die Antwortprüfung bestanden.",
                    AetherHealthClassification.Healthy, AetherHealthAvailability.Available),
            AetherPresenceState.Fallback =>
                ("Deterministische lokale Antwort aktiv; semantische Prüfung nicht bestätigt.",
                    AetherHealthClassification.Information, AetherHealthAvailability.Available),
            AetherPresenceState.Deterministic =>
                ("Deterministische lokale Analyse aktiv; kein LLM erforderlich.",
                    AetherHealthClassification.Information, AetherHealthAvailability.Available),
            AetherPresenceState.Offline =>
                ("Lokaler Semantic Renderer ist offline.", AetherHealthClassification.Information,
                    AetherHealthAvailability.Unavailable),
            _ =>
                ("Semantic Renderer Status: " + state, AetherHealthClassification.Information,
                    AetherHealthAvailability.Available)
        };
        return
        [
            new("aether.renderer", AetherHealthDomain.Aether, "AETHER Presence",
                cause, availability, classification, observedAt, state.ToString())
        ];
    }

    internal static IReadOnlyList<AetherHealthObservation> FromLiveSample(LiveSample? sample)
    {
        var now = DateTimeOffset.UtcNow;
        if (sample is null)
            return
            [
                Unknown("system.cpu", AetherHealthDomain.System, "Live-Metriken", now),
                Unknown("system.ram", AetherHealthDomain.System, "Live-Metriken", now),
                Unknown("system.gpu", AetherHealthDomain.System, "Hardware-Sensoren", now),
                Unknown("system.storage", AetherHealthDomain.System, "Volume-Probe", now),
                Unknown("system.temperature", AetherHealthDomain.System, "Temperatursensoren", now)
            ];
        if (now - sample.Timestamp > TimeSpan.FromSeconds(30))
            return
            [
                Unknown("system.cpu", AetherHealthDomain.System, "Veraltete Live-Metriken", sample.Timestamp),
                Unknown("system.ram", AetherHealthDomain.System, "Veraltete Live-Metriken", sample.Timestamp),
                Unknown("system.gpu", AetherHealthDomain.System, "Veraltete Hardware-Sensoren", sample.Timestamp),
                Unknown("system.storage", AetherHealthDomain.System, "Veraltete Volume-Probe", sample.Timestamp),
                Unknown("system.temperature", AetherHealthDomain.System, "Veraltete Temperatursensoren", sample.Timestamp)
            ];
        var observations = new List<AetherHealthObservation>
        {
            Metric("system.cpu", "CPU", sample.CpuPercent, "%", sample.Timestamp),
            Metric("system.ram", "RAM", sample.MemoryPercent, "%", sample.Timestamp),
            Metric("system.gpu", "GPU-Sensoren", Average(sample.Sensors.Where(IsGpuLoadSensor)), "%",
                sample.Timestamp),
            Metric("system.temperature", "Temperatursensoren",
                Average(sample.Sensors.Where(SensorSemantics.IsTemperatureLimit)), "°C", sample.Timestamp),
            FromChecks("system.storage", AetherHealthDomain.System, "Speicher",
                sample.Volumes, sample.Timestamp)
        };
        return observations;
    }

    internal static IReadOnlyList<AetherHealthObservation> FromProbeReport(
        ProbeReport? report, DateTimeOffset? capturedAt = null)
    {
        if (report is null)
            return [];
        var observedAt = capturedAt ?? DateTimeOffset.UtcNow;
        if (DateTimeOffset.UtcNow - observedAt > TimeSpan.FromMinutes(3))
            return
            [
                Unknown("windows.updates", AetherHealthDomain.Windows, "Veraltete WindowsProbe", observedAt),
                Unknown("windows.restart", AetherHealthDomain.Windows, "Veraltete WindowsProbe", observedAt),
                Unknown("windows.maintenance", AetherHealthDomain.Windows, "Veraltete WindowsProbe", observedAt),
                Unknown("security.defender", AetherHealthDomain.Security, "Veraltete WindowsProbe", observedAt),
                Unknown("security.firewall", AetherHealthDomain.Security, "Veraltete WindowsProbe", observedAt),
                Unknown("security.intelligence", AetherHealthDomain.Security, "Veraltete WindowsProbe", observedAt)
            ];
        var observations = new List<AetherHealthObservation>();
        foreach (var check in report.Checks)
        {
            var name = check.Name;
            if (name.Contains("Neustart", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Reboot", StringComparison.OrdinalIgnoreCase))
            {
                var pending = bool.TryParse(check.Value, out var value) && value;
                observations.Add(MapCheck("windows.restart", AetherHealthDomain.Windows, check,
                    pending ? AetherHealthClassification.RestartRequired : null, observedAt));
            }
            else if (name.Contains("Update", StringComparison.OrdinalIgnoreCase))
                observations.Add(MapCheck("windows.maintenance", AetherHealthDomain.Windows, check,
                    observedAt: observedAt));
        }
        return observations;
    }

    internal static IReadOnlyList<AetherHealthObservation> FromNetwork(
        GuardianNetworkQualitySnapshot? snapshot)
    {
        if (snapshot is null)
            return
            [
                Unknown("network.adapters", AetherHealthDomain.Network, "Guardian-Netzwerkprobe",
                    DateTimeOffset.UtcNow),
                Unknown("network.gateway", AetherHealthDomain.Network, "Guardian-Netzwerkprobe",
                    DateTimeOffset.UtcNow),
                Unknown("network.dns", AetherHealthDomain.Network, "Guardian-Netzwerkprobe",
                    DateTimeOffset.UtcNow),
                Unknown("network.internet", AetherHealthDomain.Network, "Guardian-Netzwerkprobe",
                    DateTimeOffset.UtcNow)
            ];
        var stale = DateTimeOffset.UtcNow - snapshot.Timestamp > TimeSpan.FromMinutes(20);
        var availability = stale ? AetherHealthAvailability.Unknown : AetherHealthAvailability.Available;
        var adapter = snapshot.Adapters.FirstOrDefault(item => item.Id == snapshot.SelectedAdapterId);
        return
        [
            new("network.adapters", AetherHealthDomain.Network, "Guardian-Netzwerkprobe",
                stale ? "Netzwerkprobe ist veraltet." : Bound(snapshot.Assessment, 2048), availability,
                NetworkClassification(snapshot.AdapterAvailability), snapshot.Timestamp,
                Bound(string.Join("; ", snapshot.Adapters.Take(32)
                    .Select(item => $"{item.Name}: {(item.IsUp ? "up" : "down")}")), 4096)),
            new("network.ip", AetherHealthDomain.Network, "Guardian-Netzwerkprobe",
                stale ? "Netzwerkprobe ist veraltet." : "Lokale Adapteradressen erfasst.",
                stale || adapter?.Addresses is not { Count: > 0 }
                    ? AetherHealthAvailability.Unknown : availability,
                AetherHealthClassification.Information, snapshot.Timestamp,
                Bound(string.Join(", ", adapter?.Addresses?.Take(32) ?? []), 4096)),
            new("network.gateway", AetherHealthDomain.Network, "Guardian-Netzwerkprobe",
                Bound(snapshot.GatewayPing.Detail, 2048), availability,
                NetworkClassification(snapshot.GatewayPing.Availability), snapshot.Timestamp,
                adapter?.Gateway?.ToString()),
            new("network.dns", AetherHealthDomain.Network, "Guardian-Netzwerkprobe",
                Bound(snapshot.ExternalDns.Detail, 2048), availability,
                NetworkClassification(snapshot.ExternalDns.Availability), snapshot.Timestamp,
                Bound(string.Join(", ", snapshot.ExternalDns.Addresses.Take(32)), 4096)),
            new("network.internet", AetherHealthDomain.Network, "Guardian-Netzwerkprobe",
                Bound(snapshot.ExternalPing.Detail, 2048), availability,
                snapshot.ExternalPing.Succeeded ? AetherHealthClassification.Healthy :
                    AetherHealthClassification.Information, snapshot.Timestamp,
                snapshot.ExternalPing.Milliseconds?.ToString("0.##", CultureInfo.InvariantCulture)),
            new("connectivity.offline", AetherHealthDomain.Connectivity, "Guardian-Netzwerkprobe",
                snapshot.ExternalPing.Succeeded ? "Internetprobe erreichbar." : "Offline oder externe Probe nicht erreichbar.",
                availability, snapshot.ExternalPing.Succeeded ? AetherHealthClassification.Healthy :
                    AetherHealthClassification.Information, snapshot.Timestamp,
                snapshot.ExternalPing.Succeeded ? "online" : "offline"),
            new("connectivity.vpn", AetherHealthDomain.Connectivity, "Guardian-Netzwerkprobe",
                stale ? "Netzwerkprobe ist veraltet." :
                    "Nur vorhandene VPN-Adapter erkannt; keine VPN-Profile oder Zugangsdaten geändert.",
                stale ? AetherHealthAvailability.Unknown : AetherHealthAvailability.Available,
                AetherHealthClassification.Information, snapshot.Timestamp,
                snapshot.Adapters.Any(item => item.IsVpn && item.IsUp) ? "vpn-adapter-up" :
                    snapshot.Adapters.Any(item => item.IsVpn) ? "vpn-adapter-down" : "no-vpn-adapter-detected")
        ];
    }

    internal static IReadOnlyList<AetherHealthObservation> FromGuardianObservations(
        IReadOnlyList<GuardianFindingObservation> observations)
    {
        var classification = observations.Count == 0
            ? AetherHealthClassification.Healthy
            : observations.MaxBy(item => (int)item.Severity)?.Severity switch
            {
                GuardianCaseSeverity.Critical => AetherHealthClassification.Critical,
                GuardianCaseSeverity.High => AetherHealthClassification.ActionRecommended,
                GuardianCaseSeverity.Medium => AetherHealthClassification.Degraded,
                _ => AetherHealthClassification.Information
            };
        var now = DateTimeOffset.UtcNow;
        var mapped = observations.Select(item => new AetherHealthObservation(
            BoundedKey("guardian." + item.CorrelationKey.Replace(':', '.')),
            AetherHealthDomain.Aether, "Guardian", Bound(item.Summary, 2048),
            AetherHealthAvailability.Available,
            item.Severity == GuardianCaseSeverity.Critical ? AetherHealthClassification.Critical :
                item.Severity == GuardianCaseSeverity.High ? AetherHealthClassification.ActionRecommended :
                item.Severity == GuardianCaseSeverity.Medium ? AetherHealthClassification.Degraded :
                AetherHealthClassification.Information,
            item.ObservedAt, Bound(item.CorrelationKey, 4096), "Guardian-Fall prüfen.")).ToList();
        var runtime = observations.FirstOrDefault(item =>
            item.CorrelationKey.StartsWith("aether-runtime:", StringComparison.Ordinal));
        if (runtime is not null)
        {
            var evidence = runtime.Evidence.LastOrDefault()?.Values;
            var storeVerified = evidence is not null &&
                evidence.TryGetValue("storeVerified", out var verified) &&
                bool.TryParse(verified, out var storeState) && storeState;
            var integrityClassification = storeVerified
                ? AetherHealthClassification.Degraded
                : AetherHealthClassification.SecurityAttention;
            mapped.Add(new("aether.integrity", AetherHealthDomain.Aether, "Guardian Runtime-Lease",
                runtime.Summary, AetherHealthAvailability.Available, integrityClassification,
                runtime.ObservedAt, runtime.CorrelationKey, "AETHER-Runtimeintegrität prüfen."));
            mapped.Add(new("aether.core", AetherHealthDomain.Aether, "Guardian Runtime-Lease",
                runtime.Summary, AetherHealthAvailability.Available, integrityClassification,
                runtime.ObservedAt, runtime.CorrelationKey));
        }
        mapped.Add(new("aether.guardian", AetherHealthDomain.Aether, "Guardian",
            observations.Count == 0 ? "Guardian-Prüfung ohne aktiven Befund." :
                $"{observations.Count} aktive Guardian-Beobachtung(en).",
            AetherHealthAvailability.Available, classification, now));
        return mapped;
    }

    internal static IReadOnlyList<AetherHealthObservation> FromIntegritySnapshot(
        AetherIntegritySnapshot? snapshot)
    {
        var now = DateTimeOffset.UtcNow;
        if (snapshot is null)
            return [Unknown("aether.integrity.verifier", AetherHealthDomain.Aether,
                "AETHER-Komponentenmanifest", now)];

        var observations = snapshot.Artifacts.Select(artifact =>
        {
            var classification = artifact.Result switch
            {
                AetherIntegrityResult.Verified => AetherHealthClassification.Healthy,
                AetherIntegrityResult.HashMismatch or AetherIntegrityResult.SizeMismatch or
                    AetherIntegrityResult.VersionMismatch or AetherIntegrityResult.ManifestMismatch =>
                    AetherHealthClassification.SecurityAttention,
                AetherIntegrityResult.Missing or AetherIntegrityResult.Unreadable or
                    AetherIntegrityResult.Error => AetherHealthClassification.Degraded,
                _ => AetherHealthClassification.Information
            };
            var approvalRequired = classification is AetherHealthClassification.SecurityAttention or
                AetherHealthClassification.Degraded;
            return new AetherHealthObservation(
                BoundedKey("aether.integrity." + artifact.ComponentId.Replace('-', '.')),
                AetherHealthDomain.Aether, "AetherIntegrityVerifier",
                Bound(artifact.Reason, 2048), AetherHealthAvailability.Available,
                classification, artifact.CheckedAt,
                $"{artifact.Result}; present={artifact.Present}; readable={artifact.Readable}",
                approvalRequired ? "Komponente nur nach lokaler Freigabe prüfen oder wiederherstellen." : null,
                AutomaticallyRepairable: false, UserApprovalRequired: approvalRequired);
        }).ToList();
        observations.Add(new("aether.integrity.verifier", AetherHealthDomain.Aether,
            "AetherIntegrityVerifier",
            $"Manifestprüfung {snapshot.ManifestVersion ?? "unbekannt"}; " +
            $"{snapshot.Artifacts.Count(item => item.Result == AetherIntegrityResult.Verified)} verifiziert, " +
            $"{snapshot.Artifacts.Count(item => item.Result != AetherIntegrityResult.Verified)} weitere Zustände.",
            AetherHealthAvailability.Available, snapshot.Classification, snapshot.CheckedAt,
            snapshot.ManifestSha256, snapshot.Classification is AetherHealthClassification.Healthy or
                AetherHealthClassification.Information ? null : "AETHER-Komponentenintegrität prüfen.",
            AutomaticallyRepairable: false,
            UserApprovalRequired: snapshot.Classification is AetherHealthClassification.SecurityAttention or
                AetherHealthClassification.Critical));
        return observations;
    }

    internal static async Task<IReadOnlyList<AetherHealthObservation>> ReadDriverInventoryAsync(
        CancellationToken token)
    {
        var action = ManagedActionCatalog.Get("pnp-inventory");
        var result = await ManagedActionRunner.RunAsync(action, token, 2_000_000).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Truncated)
            throw new InvalidDataException("PnP-Inventar unvollständig oder fehlgeschlagen.");
        return FromDriverInventoryJson(result.Output);
    }

    internal static IReadOnlyList<AetherHealthObservation> FromDriverInventoryJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("PnP-Inventar hat kein erwartetes Arrayformat.");
        var devices = root.EnumerateArray().ToArray();
        var problemCount = devices.Count(device =>
        {
            var status = device.TryGetProperty("Status", out var value) ? value.ToString() : "";
            var problem = device.TryGetProperty("Problem", out var problemValue) &&
                int.TryParse(problemValue.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
                ? code : 0;
            return problem != 0 || status.Length > 0 &&
                !status.Equals("OK", StringComparison.OrdinalIgnoreCase);
        });
        var now = DateTimeOffset.UtcNow;
        return
        [
            new("windows.drivers", AetherHealthDomain.Windows, "ManagedAction:pnp-inventory",
                problemCount == 0 ? "PnP-Geräteinventar ohne gemeldete Problemcodes." :
                    $"{problemCount} PnP-Geräte mit Status oder Problemcode prüfen.",
                AetherHealthAvailability.Available,
                problemCount == 0 ? AetherHealthClassification.Healthy :
                    AetherHealthClassification.ActionRecommended,
                now, $"{problemCount}/{devices.Length}", "Geräte-Manager und Treiberstatus prüfen.")
        ];
    }

    internal static async Task<IReadOnlyList<AetherHealthObservation>> ReadUpdateSearchAsync(
        CancellationToken token)
    {
        var action = ManagedActionCatalog.Get("windows-update-search");
        var result = await ManagedActionRunner.RunAsync(action, token, 2_000_000).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Truncated)
            throw new InvalidDataException("Windows-Update-Suche unvollständig oder fehlgeschlagen.");
        return FromUpdateSearchJson(result.Output);
    }

    internal static IReadOnlyList<AetherHealthObservation> FromUpdateSearchJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("updates", out var updates) || updates.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Windows-Update-Suche hat kein erwartetes Ergebnisformat.");
        var count = updates.GetArrayLength();
        var source = root.TryGetProperty("source", out var sourceValue) ? sourceValue.ToString() :
            "Konfigurierte Updatequelle";
        var now = DateTimeOffset.UtcNow;
        return
        [
            new("windows.updates", AetherHealthDomain.Windows, "ManagedAction:windows-update-search",
                count == 0 ? "Keine nicht installierten, sichtbaren Updates angeboten." :
                    $"{count} Update(s) zur manuellen Prüfung angeboten; es wurde nichts installiert.",
                AetherHealthAvailability.Available,
                count == 0 ? AetherHealthClassification.Healthy :
                    AetherHealthClassification.ActionRecommended,
                now, $"{count} angeboten · {source}",
                count == 0 ? null : "Angebote prüfen und Installation separat freigeben.")
        ];
    }

    internal static async Task<IReadOnlyList<AetherHealthObservation>> ReadDefenderThreatsAsync(
        CancellationToken token)
    {
        List<AetherThreatSignal> signals = [];
        string? defenderError = null;
        string? eventError = null;
        try
        {
            var result = await ManagedActionRunner.RunAsync(
                ManagedActionCatalog.Get("defender-threats"), token, 1_000_000).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.Truncated)
                throw new InvalidDataException("Defender-Bedrohungsabfrage unvollständig.");
            signals.AddRange(ParseDefenderThreatSignals(result.Output));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Trace.TraceError("AETHER Defender-Threat-Abfrage: {0}", ex);
            defenderError = ex.GetType().Name;
        }

        try
        {
            var result = await ManagedActionRunner.RunAsync(
                ManagedActionCatalog.Get("defender-security-events"), token, 1_000_000).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.Truncated)
                throw new InvalidDataException("Defender-Ereignisabfrage unvollständig.");
            signals.AddRange(ParseSecurityEventSignals(result.Output));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Trace.TraceError("AETHER Defender-Ereignisabfrage: {0}", ex);
            eventError = ex.GetType().Name;
        }
        return AetherThreatCorrelation.ToObservations(signals, defenderError, eventError);
    }

    internal static IReadOnlyList<AetherHealthObservation> FromDefenderThreatsJson(string json)
    {
        var signals = ParseDefenderThreatSignals(json);
        return AetherThreatCorrelation.ToObservations(signals);
    }

    internal static IReadOnlyList<AetherHealthObservation> FromDefenderStatusJson(
        string json, DateTimeOffset? capturedAt = null)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Defender-Status hat kein erwartetes Objektformat.");
        var now = capturedAt ?? DateTimeOffset.UtcNow;
        var serviceEnabled = ReadBoolean(root, "serviceEnabled");
        var antivirusEnabled = ReadBoolean(root, "antivirusEnabled");
        var realTimeEnabled = ReadBoolean(root, "realTimeEnabled");
        var runningMode = ReadString(root, "runningMode");
        var signatureVersion = ReadString(root, "signatureVersion");
        var signatureTimeText = ReadString(root, "signatureUpdated");
        var signatureTime = DateTimeOffset.TryParse(signatureTimeText, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var parsedSignature) ? parsedSignature : (DateTimeOffset?)null;
        var quickScan = ReadString(root, "quickScanEnd");
        var fullScan = ReadString(root, "fullScanEnd");
        var policyPresent = ReadString(root, "management") == "PolicyPresent";

        var passive = string.Equals(runningMode, "Passive", StringComparison.OrdinalIgnoreCase);
        var unavailable = serviceEnabled == false || antivirusEnabled is null || realTimeEnabled is null;
        var protectionIssue = !passive && (antivirusEnabled == false || realTimeEnabled == false);
        var status = unavailable
            ? new AetherHealthObservation("security.defender", AetherHealthDomain.Security,
                "ManagedAction:defender-status",
                "Defender-Schutzstatus ist nicht vollständig verfügbar; verwalteter oder alternativer Schutz ist möglich.",
                AetherHealthAvailability.Unavailable, AetherHealthClassification.Information, now,
                runningMode, "Schutzstatus und Verwaltung lokal prüfen.")
            : new AetherHealthObservation("security.defender", AetherHealthDomain.Security,
                "ManagedAction:defender-status",
                protectionIssue ? "Defender-Schutz oder Echtzeitschutz ist deaktiviert." :
                passive ? "Defender läuft im passiven, möglicherweise verwalteten Modus." :
                    "Defender-Dienst und Echtzeitschutz sind verfügbar.",
                AetherHealthAvailability.Available,
                protectionIssue ? AetherHealthClassification.SecurityAttention :
                    passive ? AetherHealthClassification.Information : AetherHealthClassification.Healthy,
                now, $"service={serviceEnabled}; antivirus={antivirusEnabled}; realtime={realTimeEnabled}; mode={Bound(runningMode, 64)}");
        var management = new AetherHealthObservation("security.defender.management",
            AetherHealthDomain.Security, "Defender-Policy-Prüfung",
            policyPresent ? "Lokale Defender-Richtlinienwerte erkannt; effektive Verwaltung nicht allein daraus abgeleitet." :
                "Keine lokale Defender-Richtlinie erkannt; Managementstatus bleibt teilweise unbekannt.",
            AetherHealthAvailability.Available, AetherHealthClassification.Information, now,
            policyPresent ? "PolicyPresent" : "NoPolicyDetected");
        var signatureStale = signatureTime is { } updated && now - updated > TimeSpan.FromDays(3);
        var signature = new AetherHealthObservation("security.intelligence", AetherHealthDomain.Security,
            "ManagedAction:defender-status",
            signatureTime is null ? "Signaturzeitpunkt nicht verfügbar." :
            signatureStale ? "Defender-Signaturen sind älter als drei Tage." :
                "Defender-Signaturzeitpunkt liegt innerhalb der dreitägigen Prüfschwelle.",
            signatureTime is null ? AetherHealthAvailability.Unknown : AetherHealthAvailability.Available,
            signatureStale ? AetherHealthClassification.SecurityAttention :
                signatureTime is null ? AetherHealthClassification.Information : AetherHealthClassification.Healthy,
            now, signatureTime is null ? signatureVersion :
                $"{signatureVersion} · {signatureTime:O}",
            signatureStale ? "Defender-Signaturstatus prüfen." : null);
        var lastScan = new[] { quickScan, fullScan }
            .Select(value => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var scanAt) ? scanAt : (DateTimeOffset?)null)
            .Where(value => value is not null).Max();
        var scan = new AetherHealthObservation("security.scan", AetherHealthDomain.Security,
            "ManagedAction:defender-status",
            lastScan is null ? "Kein letzter Defender-Scanzeitpunkt gemeldet; Scanergebnis nicht verfügbar." :
                "Letzter Scanzeitpunkt bekannt; ein Scanergebnis wird von dieser Schnittstelle nicht bestätigt.",
            lastScan is null ? AetherHealthAvailability.Unknown : AetherHealthAvailability.Available,
            AetherHealthClassification.Information, now, lastScan?.ToString("O", CultureInfo.InvariantCulture));
        return [status, management, signature, scan];
    }

    internal static IReadOnlyList<AetherHealthObservation> FromFirewallProfilesJson(
        string json, DateTimeOffset? capturedAt = null)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Firewallstatus hat kein erwartetes Profilformat.");
        var now = capturedAt ?? DateTimeOffset.UtcNow;
        var items = profiles.EnumerateArray().ToArray();
        if (items.Length == 0)
            return [new("security.firewall", AetherHealthDomain.Security,
                "ManagedAction:firewall-status", "Windows meldet keine Firewallprofile.",
                AetherHealthAvailability.Unavailable, AetherHealthClassification.Information, now)];
        var missing = items.Count(item => ReadBoolean(item, "enabled") is null);
        var disabled = items.Count(item => ReadBoolean(item, "enabled") == false);
        var inboundAllow = items.Count(item => string.Equals(ReadString(item, "defaultInboundAction"),
            "Allow", StringComparison.OrdinalIgnoreCase));
        var issue = disabled > 0 || inboundAllow > 0;
        var summaries = items.Take(8).Select(item =>
            $"{Bound(ReadString(item, "name"), 32)}: enabled={ReadBoolean(item, "enabled")}; " +
            $"inbound={Bound(ReadString(item, "defaultInboundAction"), 32)}; " +
            $"source={Bound(ReadString(item, "policyStoreSourceType"), 32)}").ToArray();
        return
        [
            new("security.firewall", AetherHealthDomain.Security, "ManagedAction:firewall-status",
                missing > 0 ? "Ein oder mehrere Firewallprofile sind unvollständig." :
                issue ? $"{disabled} deaktivierte Profile; {inboundAllow} Profile erlauben standardmäßig eingehenden Verkehr." :
                    $"{items.Length} Firewallprofile aktiv; keine geprüfte eingehende Allow-Abweichung.",
                missing == items.Length ? AetherHealthAvailability.Unknown : AetherHealthAvailability.Available,
                missing > 0 && !issue ? AetherHealthClassification.Information :
                    issue ? AetherHealthClassification.SecurityAttention : AetherHealthClassification.Healthy,
                now, Bound(string.Join(" | ", summaries), 4096),
                issue ? "Windows-Firewallprofile und verwaltete Richtlinien prüfen." : null)
        ];
    }

    internal static IReadOnlyList<AetherHealthObservation> FromSecurityEventsJson(
        string json, DateTimeOffset? capturedAt = null)
    {
        var signals = ParseSecurityEventSignals(json);
        return AetherThreatCorrelation.ToObservations(signals, eventError: null);
    }

    private static IReadOnlyList<AetherThreatSignal> ParseDefenderThreatSignals(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("count", out var countValue) ||
            !countValue.TryGetInt32(out var count) || count < 0 ||
            !root.TryGetProperty("detections", out var detections) ||
            detections.ValueKind != JsonValueKind.Array || count != detections.GetArrayLength())
            throw new InvalidDataException("Defender-Bedrohungsabfrage hat kein erwartetes Ergebnisformat.");
        var signals = new List<AetherThreatSignal>(count);
        foreach (var detection in detections.EnumerateArray())
        {
            var id = ReadString(detection, "threatId");
            var name = ReadString(detection, "name");
            var timeText = ReadString(detection, "at");
            if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(name) ||
                !DateTimeOffset.TryParse(timeText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var at))
                throw new InvalidDataException("Defender-Erkennung enthält keine stabile Identität oder Zeit.");
            signals.Add(new("Microsoft Defender", id, name, at, "Unbekannt",
                AetherHealthClassification.SecurityAttention));
        }
        return signals;
    }

    private static IReadOnlyList<AetherThreatSignal> ParseSecurityEventSignals(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Defender-Security-Ereignisse haben kein erwartetes Arrayformat.");
        var signals = new List<AetherThreatSignal>();
        foreach (var item in events.EnumerateArray())
        {
            var id = ReadString(item, "threatId");
            var name = ReadString(item, "name");
            var timeText = ReadString(item, "at");
            var component = ReadString(item, "component");
            var eventId = ReadString(item, "eventId");
            var recordId = ReadString(item, "recordId");
            if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(name))
                id = $"WindowsEvent:{eventId}:{recordId}";
            if (!DateTimeOffset.TryParse(timeText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var at))
                throw new InvalidDataException("Defender-Security-Ereignis enthält keine stabile Identität oder Zeit.");
            signals.Add(new("Windows Defender Operational Log", id, name, at,
                string.IsNullOrWhiteSpace(component) ? "Unbekannt" : component,
                AetherHealthClassification.SecurityAttention));
        }
        return signals;
    }

    private static string ReadString(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) &&
        value.ValueKind != JsonValueKind.Null ? value.ToString() : "";

    private static bool? ReadBoolean(JsonElement item, string property) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    internal static async Task<IReadOnlyList<AetherHealthObservation>> ReadDefenderStatusAsync(
        CancellationToken token)
    {
        var result = await ManagedActionRunner.RunAsync(
            ManagedActionCatalog.Get("defender-status"), token, 256_000).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Truncated)
            throw new InvalidDataException("Defenderstatus unvollständig oder fehlgeschlagen.");
        return FromDefenderStatusJson(result.Output);
    }

    internal static async Task<IReadOnlyList<AetherHealthObservation>> ReadFirewallProfilesAsync(
        CancellationToken token)
    {
        var result = await ManagedActionRunner.RunAsync(
            ManagedActionCatalog.Get("firewall-status"), token, 256_000).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Truncated)
            throw new InvalidDataException("Firewallstatus unvollständig oder fehlgeschlagen.");
        return FromFirewallProfilesJson(result.Output);
    }

    private static AetherHealthObservation FromChecks(string key, AetherHealthDomain domain,
        string source, IReadOnlyList<Check> checks, DateTimeOffset at)
    {
        if (checks.Count == 0)
            return Unknown(key, domain, source, at);
        var classification = checks.Select(ClassificationFor).MaxBy(item => (int)item);
        return new(key, domain, source, Bound(string.Join("; ", checks.Select(item => item.Detail)), 2048),
            AetherHealthAvailability.Available, classification, at,
            Bound(string.Join("; ", checks.Select(item => $"{item.Name}: {item.Value}")), 4096));
    }

    private static AetherHealthObservation MapCheck(string key, AetherHealthDomain domain,
        Check check, AetherHealthClassification? warningClassification = null,
        DateTimeOffset? observedAt = null)
    {
        var classification = ClassificationFor(check);
        if ((check.State.Equals("warning", StringComparison.OrdinalIgnoreCase) ||
             check.State.Equals("error", StringComparison.OrdinalIgnoreCase)) &&
            warningClassification is { } elevated)
            classification = elevated;
        var availability = check.State.Equals("unknown", StringComparison.OrdinalIgnoreCase)
            ? AetherHealthAvailability.Unknown : AetherHealthAvailability.Available;
        var cause = Bound(check.Detail, 2048);
        return new(key, domain, "WindowsProbe", cause, availability, classification,
            observedAt ?? DateTimeOffset.UtcNow,
            Bound(check.Value, 4096), classification is AetherHealthClassification.ActionRecommended or
                AetherHealthClassification.RestartRequired or AetherHealthClassification.SecurityAttention
                ? "Befund prüfen." : null);
    }

    private static AetherHealthClassification ClassificationFor(Check check) =>
        check.State.ToLowerInvariant() switch
        {
            "ok" => AetherHealthClassification.Healthy,
            "warning" => AetherHealthClassification.ActionRecommended,
            "error" => AetherHealthClassification.Degraded,
            "info" => AetherHealthClassification.Information,
            _ => AetherHealthClassification.Information
        };

    private static AetherHealthClassification NetworkClassification(GuardianNetworkAvailability availability) =>
        availability switch
        {
            GuardianNetworkAvailability.Available => AetherHealthClassification.Healthy,
            GuardianNetworkAvailability.Unknown or GuardianNetworkAvailability.Skipped =>
                AetherHealthClassification.Information,
            _ => AetherHealthClassification.Degraded
        };

    private static AetherHealthObservation Metric(string key, string source, double? value,
        string unit, DateTimeOffset at)
    {
        var usable = value is { } candidate && double.IsFinite(candidate);
        return
        new(key, AetherHealthDomain.System, "NativeMetrics/HardwareSensors",
            usable ? "Lokaler Messwert erfasst." : "Messwert nicht verfügbar.",
            usable ? AetherHealthAvailability.Available : AetherHealthAvailability.Unknown,
            AetherHealthClassification.Information, at,
            usable ? value!.Value.ToString("0.##", CultureInfo.InvariantCulture) + " " + unit : null);
    }

    private static AetherHealthObservation Unknown(string key, AetherHealthDomain domain,
        string source, DateTimeOffset at) =>
        new(key, domain, source, "Messwert nicht verfügbar.", AetherHealthAvailability.Unknown,
            AetherHealthClassification.Information, at);

    private static string Bound(string value, int maximumLength) =>
        value.Length <= maximumLength ? value : value[..maximumLength];

    private static string BoundedKey(string value)
    {
        const int maximumLength = 256;
        if (value.Length <= maximumLength)
            return value;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        return value[..(maximumLength - digest.Length - 1)] + "." + digest;
    }

    private static double? Average(IEnumerable<SensorReading> readings)
    {
        var values = readings.Where(item => item.Value is { } value && double.IsFinite(value))
            .Select(item => item.Value!.Value).ToArray();
        return values.Length == 0 ? null : values.Average();
    }

    private static bool IsGpuLoadSensor(SensorReading reading) =>
        (reading.Hardware.Contains("gpu", StringComparison.OrdinalIgnoreCase) ||
         reading.Hardware.Contains("graphics", StringComparison.OrdinalIgnoreCase)) &&
        (reading.Type.Contains("load", StringComparison.OrdinalIgnoreCase) ||
         reading.Name.Contains("load", StringComparison.OrdinalIgnoreCase));
}

internal sealed class AetherSystemWatch
{
    internal static readonly TimeSpan HistoryRetention = TimeSpan.FromDays(30);
    internal const int MaximumHistoryEntries = 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _sync = new();
    private readonly IReadOnlyList<IAetherSystemHealthProvider> _providers;
    private readonly string? _historyPath;
    private readonly AetherHealthEngine _engine;
    private readonly List<AetherHealthHistoryEntry> _history = [];
    private readonly Dictionary<string, string> _providerErrors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _activeProviders = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _historyGate = new(1, 1);
    private string? _historyError;
    private AetherSystemHealthSnapshot _snapshot;
    private int _running;
    internal event Action<AetherSystemHealthSnapshot>? SnapshotChanged;

    internal AetherSystemWatch(IEnumerable<IAetherSystemHealthProvider> providers,
        string? historyPath = null, AetherHealthEngine? engine = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.ToArray();
        if (_providers.Any(provider => provider is null || string.IsNullOrWhiteSpace(provider.Id) ||
            (provider.Frequency != AetherWatchFrequency.EventDriven && provider.Interval <= TimeSpan.Zero)))
            throw new ArgumentException("Watch-Provider benötigen eine ID und ein positives Intervall.", nameof(providers));
        if (_providers.Select(provider => provider.Id).Distinct(StringComparer.Ordinal).Count() != _providers.Count)
            throw new ArgumentException("Watch-Provider-IDs müssen eindeutig sein.", nameof(providers));
        _historyPath = historyPath is null ? null : Path.GetFullPath(historyPath);
        _engine = engine ?? new AetherHealthEngine();
        _snapshot = AetherSystemHealthSnapshot.Empty(DateTimeOffset.UtcNow);
        LoadHistory();
    }

    internal AetherSystemHealthSnapshot Current => Volatile.Read(ref _snapshot);

    internal IReadOnlyList<AetherHealthHistoryEntry> History
    {
        get { lock (_sync) return _history.ToArray(); }
    }

    internal Task PublishAsync(IReadOnlyList<AetherHealthObservation> observations,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(observations);
        token.ThrowIfCancellationRequested();
        return ApplyAsync(observations, DateTimeOffset.UtcNow, token);
    }

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("AetherSystemWatch läuft bereits.");
        var running = new Dictionary<string, Task>(StringComparer.Ordinal);
        var scheduledProviders = _providers.Where(provider =>
            provider.Frequency != AetherWatchFrequency.EventDriven).ToArray();
        var startedAt = DateTimeOffset.UtcNow;
        var slowProviderIndex = 0;
        var nextDue = scheduledProviders.ToDictionary(provider => provider.Id, provider =>
        {
            if (provider.Frequency != AetherWatchFrequency.Slow)
                return startedAt;
            return startedAt + TimeSpan.FromMinutes(1 + 2 * slowProviderIndex++);
        }, StringComparer.Ordinal);
        var tick = scheduledProviders
            .Select(provider => provider.Interval).DefaultIfEmpty(TimeSpan.FromSeconds(30)).Min();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var provider in scheduledProviders.Where(provider =>
                             now >= nextDue[provider.Id] && !_activeProviders.ContainsKey(provider.Id)))
                {
                    if (!_activeProviders.TryAdd(provider.Id, 0))
                        continue;
                    nextDue[provider.Id] = now + provider.Interval;
                    running[provider.Id] = CaptureProviderAsync(provider, cancellationToken);
                }

                var next = nextDue.Where(pair => !_activeProviders.ContainsKey(pair.Key))
                    .Select(pair => pair.Value).DefaultIfEmpty(now + tick).Min();
                var delay = next <= now ? tick : next - now;
                var delayTask = Task.Delay(delay, cancellationToken);
                if (running.Count == 0)
                    await delayTask.ConfigureAwait(false);
                else
                {
                    var completed = await Task.WhenAny(running.Values.Append(delayTask)).ConfigureAwait(false);
                    if (completed == delayTask)
                        await delayTask.ConfigureAwait(false);
                    else
                    {
                        var finished = running.Where(pair => pair.Value == completed).Select(pair => pair.Key).ToArray();
                        foreach (var id in finished)
                        {
                            await running[id].ConfigureAwait(false);
                            running.Remove(id);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            try { await Task.WhenAll(running.Values).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            Interlocked.Exchange(ref _running, 0);
        }
    }

    internal async Task SignalEventAsync(string providerId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = _providers.SingleOrDefault(item => item.Id == providerId &&
            item.Frequency == AetherWatchFrequency.EventDriven);
        if (provider is null)
            throw new ArgumentException("Event-Provider nicht registriert.", nameof(providerId));
        if (!_activeProviders.TryAdd(provider.Id, 0))
            return;
        await CaptureProviderAsync(provider, cancellationToken).ConfigureAwait(false);
    }

    internal async Task RecordEventAsync(AetherHealthHistoryKind kind, string key, string summary,
        AetherHealthClassification classification, DateTimeOffset at, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256 ||
            string.IsNullOrWhiteSpace(summary) || summary.Length > 2048)
            throw new ArgumentException("Health-History-Einträge benötigen Schlüssel und Zusammenfassung.");
        await AppendHistoryAsync(new(at, kind, key, summary, classification), token).ConfigureAwait(false);
    }

    private async Task CaptureProviderAsync(IAetherSystemHealthProvider provider, CancellationToken token)
    {
        try
        {
            var observations = await provider.ReadAsync(token).ConfigureAwait(false);
            if (observations is null || observations.Any(item => item is null ||
                string.IsNullOrWhiteSpace(item.Key) || string.IsNullOrWhiteSpace(item.Source) ||
                string.IsNullOrWhiteSpace(item.Cause) || item.ObservedAt == default))
                throw new InvalidDataException($"Health-Provider {provider.Id} lieferte ungültige Beobachtungen.");
            await ApplyAsync(observations, DateTimeOffset.UtcNow, token, providerId: provider.Id)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Trace.TraceError("AETHER Health-Provider {0}: {1}", provider.Id, ex);
            var error = $"{provider.Id}: {ex.GetType().Name}";
            var now = DateTimeOffset.UtcNow;
            var unavailable = new AetherHealthObservation(provider.Id, AetherHealthDomain.Aether,
                provider.Id, error, AetherHealthAvailability.Unavailable,
                AetherHealthClassification.Degraded, now, RecommendedAction: "Provider prüfen.");
            await ApplyAsync([unavailable], now, token, error, provider.Id).ConfigureAwait(false);
        }
        finally
        {
            _activeProviders.TryRemove(provider.Id, out _);
        }
    }

    private async Task ApplyAsync(IReadOnlyList<AetherHealthObservation> observations,
        DateTimeOffset at, CancellationToken token, string? error = null, string? providerId = null)
    {
        List<AetherHealthHistoryEntry> additions = [];
        if (observations.Any(observation => observation is null ||
            string.IsNullOrWhiteSpace(observation.Key) || observation.Key.Length > 256 ||
            string.IsNullOrWhiteSpace(observation.Source) || observation.Source.Length > 128 ||
            string.IsNullOrWhiteSpace(observation.Cause) || observation.Cause.Length > 2048 ||
            observation.Value?.Length > 4096 || observation.RecommendedAction?.Length > 512 ||
            observation.ObservedAt == default))
            throw new InvalidDataException("Health-Provider lieferte ungültige oder übergroße Beobachtungen.");
        lock (_sync)
        {
            var current = _snapshot;
            if (providerId is not null)
            {
                if (error is null)
                    _providerErrors.Remove(providerId);
                else
                    _providerErrors[providerId] = error;
            }
            var updated = current.Observations;
            foreach (var observation in observations)
            {
                updated.TryGetValue(observation.Key, out var previous);
                updated = updated.SetItem(observation.Key, observation);
                if (previous is null || previous.Classification != observation.Classification ||
                    previous.Availability != observation.Availability ||
                    (observation.Domain == AetherHealthDomain.Connectivity ||
                     observation.Key is "network.adapters" or "network.ip") &&
                    previous.Value != observation.Value)
                {
                    var kind = HistoryKind(observation, previous);
                    additions.Add(new(observation.ObservedAt, kind, observation.Key,
                        observation.Cause, observation.Classification));
                }
            }
            var watchError = _providerErrors.Values.FirstOrDefault() ?? _historyError;
            var watchClassification = watchError is null
                ? AetherHealthClassification.Healthy : AetherHealthClassification.Degraded;
            var watchObservation = new AetherHealthObservation("aether.watch",
                AetherHealthDomain.Aether, nameof(AetherSystemWatch),
                watchError is null ? "Watch-Cycle aktiv." : "Mindestens ein Provider meldet einen Fehler.",
                AetherHealthAvailability.Available, watchClassification, at, watchError,
                watchError is null ? null : "Fehlerhaften Provider prüfen.");
            updated = updated.SetItem(watchObservation.Key, watchObservation);
            Volatile.Write(ref _snapshot, current with
            {
                CapturedAt = at,
                Observations = updated,
                Classification = _engine.ClassifySystem(updated.Values),
                LastSuccessfulHealthCycle = providerId is null || error is null
                    ? at : current.LastSuccessfulHealthCycle,
                LastError = watchError,
                NextPlannedCheck = NextCheckAt(at)
            });
            if (current.Observations.TryGetValue("aether.watch", out var previousWatch) &&
                previousWatch.Classification != watchObservation.Classification)
                additions.Add(new(at, AetherHealthHistoryKind.StateChanged, "aether.watch",
                    watchObservation.Cause, watchObservation.Classification));
            foreach (var entry in additions)
                AddHistoryCore(entry);
        }
        NotifySnapshotChanged(Current);
        if (_historyPath is not null && additions.Count > 0)
        {
            var historySaved = false;
            try
            {
                await PersistHistoryAsync(token).ConfigureAwait(false);
                historySaved = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Trace.TraceError("AETHER Health-History konnte nicht gespeichert werden: {0}", ex);
                lock (_sync)
                {
                    _historyError = "Health-History: " + ex.GetType().Name;
                    RefreshWatchStatusCore(DateTimeOffset.UtcNow);
                }
            }
            if (historySaved)
            {
                lock (_sync)
                {
                    _historyError = null;
                    RefreshWatchStatusCore(DateTimeOffset.UtcNow);
                }
            }
        }
    }

    private void RefreshWatchStatusCore(DateTimeOffset at)
    {
        var error = _providerErrors.Values.FirstOrDefault() ?? _historyError;
        var classification = error is null
            ? AetherHealthClassification.Healthy : AetherHealthClassification.Degraded;
        var watch = new AetherHealthObservation("aether.watch", AetherHealthDomain.Aether,
            nameof(AetherSystemWatch),
            error is null ? "Watch-Cycle aktiv." :
                "Mindestens ein Provider oder der History-Speicher meldet einen Fehler.",
            AetherHealthAvailability.Available, classification, at, error,
            error is null ? null : "Fehlerhafte Quelle prüfen.");
        var observations = _snapshot.Observations.SetItem(watch.Key, watch);
        Volatile.Write(ref _snapshot, _snapshot with
        {
            Observations = observations,
            Classification = _engine.ClassifySystem(observations.Values),
            LastError = error
        });
        NotifySnapshotChanged(_snapshot);
    }

    private void NotifySnapshotChanged(AetherSystemHealthSnapshot snapshot)
    {
        var handlers = SnapshotChanged?.GetInvocationList();
        if (handlers is null) return;
        foreach (var handler in handlers.Cast<Action<AetherSystemHealthSnapshot>>())
        {
            try { handler(snapshot); }
            catch (Exception ex) { Trace.TraceError("AETHER Health-Snapshot-Abonnent fehlgeschlagen: {0}", ex); }
        }
    }

    private static AetherHealthHistoryKind HistoryKind(AetherHealthObservation observation,
        AetherHealthObservation? previous)
    {
        if (observation.Classification == AetherHealthClassification.RestartRequired)
            return AetherHealthHistoryKind.RestartRequired;
        if (observation.Domain == AetherHealthDomain.Security &&
            observation.Classification != AetherHealthClassification.Healthy)
            return AetherHealthHistoryKind.SecurityEvent;
        if (observation.Domain == AetherHealthDomain.Connectivity ||
            observation.Key is "network.adapters" or "network.ip")
            return AetherHealthHistoryKind.ConnectivityChanged;
        if (observation.Classification == AetherHealthClassification.Healthy &&
            previous is not null && previous.Classification != AetherHealthClassification.Healthy)
            return AetherHealthHistoryKind.ProblemResolved;
        if (previous is null || previous.Classification == AetherHealthClassification.Healthy)
            return AetherHealthHistoryKind.ProblemDetected;
        return AetherHealthHistoryKind.StateChanged;
    }

    private DateTimeOffset? NextCheckAt(DateTimeOffset now)
    {
        var intervals = _providers.Where(provider => provider.Frequency != AetherWatchFrequency.EventDriven)
            .Select(provider => provider.Interval);
        return intervals.Any() ? now + intervals.Min() : null;
    }

    private void AddHistoryCore(AetherHealthHistoryEntry entry)
    {
        _history.Add(entry);
        var cutoff = DateTimeOffset.UtcNow - HistoryRetention;
        _history.RemoveAll(item => item.At < cutoff);
        if (_history.Count > MaximumHistoryEntries)
            _history.RemoveRange(0, _history.Count - MaximumHistoryEntries);
    }

    private async Task AppendHistoryAsync(AetherHealthHistoryEntry entry, CancellationToken token)
    {
        lock (_sync) AddHistoryCore(entry);
        if (_historyPath is not null)
        {
            try { await PersistHistoryAsync(token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                lock (_sync)
                {
                    _historyError = "Health-History: " + ex.GetType().Name;
                    RefreshWatchStatusCore(DateTimeOffset.UtcNow);
                }
                throw;
            }
        }
    }

    private async Task PersistHistoryAsync(CancellationToken token)
    {
        await _historyGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            AetherHealthHistoryEntry[] history;
            lock (_sync) history = _history.ToArray();
            var historyPath = _historyPath ??
                throw new InvalidOperationException("Health-History ist nicht konfiguriert.");
            var directory = Path.GetDirectoryName(historyPath);
            if (string.IsNullOrWhiteSpace(directory))
                throw new IOException("Health-History-Pfad hat kein Verzeichnis.");
            Directory.CreateDirectory(directory);
            var temporaryPath = historyPath + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(history, JsonOptions), token)
                    .ConfigureAwait(false);
                File.Move(temporaryPath, historyPath, overwrite: true);
            }
            catch
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
                throw;
            }
        }
        finally { _historyGate.Release(); }
    }

    private void LoadHistory()
    {
        if (_historyPath is null || !File.Exists(_historyPath))
            return;
        try
        {
            var file = new FileInfo(_historyPath);
            if (file.Length > 4_194_304)
                throw new InvalidDataException("Health-History überschreitet das Größenlimit.");
            var history = JsonSerializer.Deserialize<AetherHealthHistoryEntry[]>(
                File.ReadAllText(_historyPath), JsonOptions) ?? [];
            var cutoff = DateTimeOffset.UtcNow - HistoryRetention;
            foreach (var entry in history.Where(entry => entry.At >= cutoff)
                         .TakeLast(MaximumHistoryEntries))
                _history.Add(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Trace.TraceError("AETHER Health-History konnte nicht geladen werden: {0}", ex);
            _historyError = "Health-History: " + ex.GetType().Name;
            Volatile.Write(ref _snapshot,
                _snapshot with { LastError = _historyError });
        }
    }
}
