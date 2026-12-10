using System.Diagnostics;
using System.Text.Json;

namespace SystemCockpit.Services;

internal enum AetherHelpCategory
{
    Aether,
    Application,
    Network,
    SlowComputer,
    Printing,
    Other
}

internal sealed record AetherHelpResult(
    GuardianCase Case, bool NeedsSupport, string Message);

internal sealed class AetherHelpService
{
    private readonly NativeMetrics _metrics = new();
    private readonly GuardianCaseStore _cases;
    private readonly GuardianCaseDeliveryQueue _delivery;
    private readonly AetherHealthEngine _engine = new();

    internal AetherHelpService(GuardianCaseStore? cases = null,
        GuardianCaseDeliveryQueue? delivery = null)
    {
        _cases = cases ?? GuardianCaseStore.Default();
        _delivery = delivery ?? new();
    }

    internal async Task<AetherHelpResult> CaptureAsync(AetherHelpCategory category,
        CockpitSettings settings, CancellationToken token)
    {
        var at = DateTimeOffset.UtcNow;
        var snapshot = await AetherWorkScheduler.Shared.RunAsync(AetherWorkPriority.Critical,
            AetherWorkChannel.Cpu, active => Task.Run(_metrics.Read, active), token).ConfigureAwait(false);
        var processNames = Process.GetProcesses()
            .Select(process => process.ProcessName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Take(32)
            .ToArray();
        var existingCases = await _cases.ReadCasesAsync(token).ConfigureAwait(false);
        var evidence = new List<GuardianCaseEvidence>
        {
            new(at, "AETHER-Sofortaufnahme", "Lokaler Systemmesspunkt",
                new Dictionary<string, string>
                {
                    ["cpuPercent"] = snapshot.CpuPercent?.ToString() ?? "nicht verfügbar",
                    ["memoryPercent"] = snapshot.MemoryPercent.ToString(),
                    ["downloadMbps"] = snapshot.DownloadMbps?.ToString("0.##") ?? "nicht verfügbar",
                    ["uploadMbps"] = snapshot.UploadMbps?.ToString("0.##") ?? "nicht verfügbar",
                    ["processNames"] = JsonSerializer.Serialize(processNames),
                    ["volumes"] = snapshot.Volumes.Count.ToString()
                }),
            new(at, "AETHER-Sofortaufnahme", "Fallkontext und bestehende lokale Gesundheitsdaten",
                new Dictionary<string, string>
                {
                    ["category"] = category.ToString(),
                    ["machine"] = Environment.MachineName,
                    ["activeApplication"] = Process.GetCurrentProcess().ProcessName,
                    ["openGuardianCases"] = existingCases.Count(item =>
                        item.State is GuardianCaseState.Active or GuardianCaseState.ApprovalRequired or
                            GuardianCaseState.RestartPending).ToString(),
                    ["lastAetherAction"] = existingCases.SelectMany(item => item.Actions)
                        .OrderByDescending(action => action.CompletedAt)
                        .FirstOrDefault()?.Result ?? "keine",
                    ["scope"] = "AETHER misst lokal; keine vollständigen Logarchive"
                })
        };
        var key = category switch
        {
            AetherHelpCategory.Aether => "aether:help-request",
            AetherHelpCategory.Network => "network:help-request",
            AetherHelpCategory.SlowComputer => "health:slow-help-request",
            _ => "application:help-request"
        };
        var observation = new GuardianFindingObservation(key, "help-" + Guid.NewGuid().ToString("N"),
            at, GuardianCaseSeverity.Medium, CategoryComponents(category),
            Summary(category), evidence, null, null);
        var decision = _engine.Evaluate(AetherHealthTrigger.HelpAlarm, observation, settings);
        var incident = await _cases.RecordFindingAsync(decision.Observation, token).ConfigureAwait(false);
        incident = await _cases.SetStateAsync(incident.Id, GuardianCaseState.ApprovalRequired,
            "AETHER konnte das Problem nicht sicher einer autonomen AETHER-eigenen Maßnahme zuordnen. " +
            "Die Diagnose kann an die Administration eskaliert werden.",
            null, null, at, token).ConfigureAwait(false);
        await _delivery.EnqueueAsync(incident, token).ConfigureAwait(false);
        return new(incident, true,
            "Unterstützung wurde vorbereitet. Die begrenzte Diagnose ist lokal gespeichert und wird bei verfügbarer " +
            "AETHER-Managerverbindung mit Übertragungsbestätigung an die Administration gesendet.");
    }

    private static string Summary(AetherHelpCategory category) => category switch
    {
        AetherHelpCategory.Application => "Ein Programm funktioniert aus Benutzersicht nicht.",
        AetherHelpCategory.Network => "Internet oder Netzwerk benötigt Unterstützung.",
        AetherHelpCategory.SlowComputer => "Der Rechner wird als langsam wahrgenommen.",
        AetherHelpCategory.Printing => "Drucken funktioniert aus Benutzersicht nicht.",
        AetherHelpCategory.Aether => "AETHER selbst benötigt Unterstützung.",
        _ => "Der Benutzer hat eine Rechnerhilfe angefordert."
    };

    private static string[] CategoryComponents(AetherHelpCategory category) =>
        category == AetherHelpCategory.Aether ? ["AETHER"] :
        category == AetherHelpCategory.Network ? ["Netzwerk", "Windows"] :
        category == AetherHelpCategory.SlowComputer ? ["CPU", "RAM", "GPU", "Storage"] :
        category == AetherHelpCategory.Printing ? ["Druck", "Windows"] :
        ["Anwendung", "Windows"];
}
