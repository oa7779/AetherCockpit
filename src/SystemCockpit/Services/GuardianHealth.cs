using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace SystemCockpit.Services;

internal enum GuardianHealthArea
{
    Responsiveness, Memory, Disk, Network, DriversDevices, Services, Events, UpdatesRestart,
    Hardware, Applications, Aether
}

internal enum GuardianHealthState { Observed, Degraded, Unknown }
internal enum GuardianApplicationBlockState
{
    BriefBlockage, SustainedUnresponsive, RepeatedHang, Crash, LongOperationPossible, Undetermined
}

internal sealed record GuardianHealthFinding(GuardianHealthArea Area, GuardianHealthState State,
    string Summary, IReadOnlyList<string> Evidence);

internal sealed record GuardianApplicationBlockage(TimeSpan Duration, bool? WindowsNotResponding,
    double? CpuPercent, double? DiskMiBs, double? NetworkMiBs, int RepeatedHangEvents,
    int? HandleCount = null, int? ThreadCount = null, bool CrashReported = false);

internal sealed record GuardianBootEvent(DateTimeOffset Timestamp, string Provider, int Id, string? BootType = null);

internal sealed record GuardianBootState(DateTimeOffset CapturedAt, TimeSpan KernelUptime,
    DateTimeOffset? LastKernelStart, DateTimeOffset? LastShutdownMarker, string? BootTypeEvidence,
    int StandbyEntryEvents, int ResumeEvents, int UnexpectedShutdownEvents, bool? RestartPending,
    IReadOnlyList<string> RestartEvidence, IReadOnlyList<string> Issues)
{
    internal static GuardianBootState FromEvents(DateTimeOffset capturedAt, TimeSpan uptime,
        IReadOnlyList<GuardianBootEvent> events, bool? restartPending = null,
        IReadOnlyList<string>? restartEvidence = null, IReadOnlyList<string>? issues = null)
    {
        if (capturedAt == default || uptime < TimeSpan.Zero || events is null || events.Count > 512 ||
            events.Any(e => e is null || e.Timestamp == default || string.IsNullOrWhiteSpace(e.Provider) ||
                e.Provider.Length > 256 || e.Id < 0 || e.BootType?.Length > 128))
            throw new ArgumentException("Ungültige Windows-Startbelege.");
        var recent = events.Where(e => e.Timestamp <= capturedAt).OrderByDescending(e => e.Timestamp).ToArray();
        return new(capturedAt, uptime,
            recent.FirstOrDefault(e => e.Provider == "Microsoft-Windows-Kernel-General" && e.Id == 12)?.Timestamp,
            recent.FirstOrDefault(e => e.Provider == "Microsoft-Windows-Kernel-General" && e.Id == 13)?.Timestamp,
            recent.FirstOrDefault(e => e.Provider == "Microsoft-Windows-Kernel-Boot" && e.Id == 27)?.BootType,
            recent.Count(e => e.Provider == "Microsoft-Windows-Kernel-Power" && e.Id == 42),
            recent.Count(e => e.Provider == "Microsoft-Windows-Kernel-Power" && e.Id == 107) +
                recent.Count(e => e.Provider == "Microsoft-Windows-Power-Troubleshooter" && e.Id == 1),
            recent.Count(e => e.Provider == "Microsoft-Windows-Kernel-Power" && e.Id == 41) +
                recent.Count(e => e.Provider == "EventLog" && e.Id == 6008),
            restartPending, restartEvidence ?? [], issues ?? []);
    }

    internal static async Task<GuardianBootState> ReadAsync(CancellationToken token)
    {
        var capturedAt = DateTimeOffset.UtcNow;
        IReadOnlyList<GuardianBootEvent> events = [];
        var eventIssues = new List<string>();
        try { events = await Task.Run(() => ReadRecentEvents(token), token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or IOException or
            System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Trace.TraceError("Guardian Windows-Startprotokoll: {0}", ex);
            eventIssues.Add("Windows-Systemereignisse nicht lesbar: " + ex.GetType().Name);
        }
        var pending = ReadRestartPending(out var restartEvidence, out var issues);
        return FromEvents(capturedAt, TimeSpan.FromMilliseconds(Environment.TickCount64), events,
            pending, restartEvidence, eventIssues.Concat(issues).ToArray());
    }

    private static IReadOnlyList<GuardianBootEvent> ReadRecentEvents(CancellationToken token)
    {
        const string queryText = "*[System[(EventID=12 or EventID=13 or EventID=27 or EventID=42 or EventID=107 or EventID=1 or EventID=41 or EventID=6008)]]";
        var query = new EventLogQuery("System", PathType.LogName, queryText) { ReverseDirection = true };
        using var reader = new EventLogReader(query);
        var result = new List<GuardianBootEvent>();
        while (result.Count < 512)
        {
            token.ThrowIfCancellationRequested();
            using var record = reader.ReadEvent();
            if (record is null) break;
            if (record.TimeCreated is not { } time) continue;
            var provider = record.ProviderName ?? "Unbekannter Provider";
            string? bootType = null;
            if (provider == "Microsoft-Windows-Kernel-Boot" && record.Id == 27)
            {
                var xml = record.ToXml();
                if (xml.Length <= 131072)
                    bootType = ReadBootType(xml);
            }
            result.Add(new(new DateTimeOffset(time.ToUniversalTime()), provider, record.Id, bootType));
        }
        return result;
    }

    private static string? ReadBootType(string xml)
    {
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml), new System.Xml.XmlReaderSettings
        { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 131072 });
        var document = System.Xml.Linq.XDocument.Load(reader);
        return document.Descendants().Where(e => e.Name.LocalName == "Data" &&
                string.Equals((string?)e.Attribute("Name"), "BootType", StringComparison.Ordinal))
            .Select(e => e.Value).FirstOrDefault(value => value.Length <= 128);
    }

    private static bool? ReadRestartPending(out IReadOnlyList<string> evidence, out IReadOnlyList<string> issues)
    {
        var found = new List<string>();
        var errors = new List<string>();
        foreach (var (path, label) in new[]
        {
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", "Windows Update"),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending", "Component Based Servicing")
        })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(path, writable: false);
                if (key is not null) found.Add(label + ": Neustartmarker vorhanden");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceError("Guardian Neustartmarker {0}: {1}", label, ex);
                errors.Add(label + ": Quelle nicht lesbar (" + ex.GetType().Name + ")");
            }
        }
        evidence = found;
        issues = errors;
        return errors.Count > 0 ? null : found.Count > 0;
    }
}

internal sealed record GuardianRestartEligibility(bool? UpdateActive, bool? InstallationActive,
    bool? BackupActive, bool? PresentationActive, bool? GameActive, bool? CriticalWorkActive,
    bool? LongCalculationActive)
{
    internal bool IsExplicitlyClear => new[]
        { UpdateActive, InstallationActive, BackupActive, PresentationActive, GameActive, CriticalWorkActive, LongCalculationActive }
        .All(value => value == false);
}

internal sealed record GuardianHealthInput(GuardianBootState Boot, IReadOnlyList<ResourcePoint> Resources,
    IReadOnlyList<ProcessRow> Processes, IReadOnlyList<TimelineEntry> Timeline);

internal sealed record GuardianHealthAssessment(DateTimeOffset AssessedAt, TimeSpan Uptime,
    DateTimeOffset? LastKernelStart, string BootEvidence, bool? RestartPending,
    IReadOnlyList<GuardianHealthFinding> Findings, IReadOnlyList<string> RepeatedApplications,
    bool RestartCandidate, bool RestartRecommendation, IReadOnlyList<string> RestartReasons,
    IReadOnlyList<string> Issues);

internal static class GuardianHealth
{
    private static readonly TimeSpan TrendMinimumSpan = TimeSpan.FromMinutes(10);

    internal static GuardianApplicationBlockState ClassifyApplicationBlockage(GuardianApplicationBlockage sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (sample.Duration < TimeSpan.Zero || sample.RepeatedHangEvents < 0 ||
            sample.HandleCount < 0 || sample.ThreadCount < 0 ||
            sample.CpuPercent is { } cpu && (!double.IsFinite(cpu) || cpu is < 0 or > 100) ||
            new[] { sample.DiskMiBs, sample.NetworkMiBs }.Any(value =>
                value is { } rate && (!double.IsFinite(rate) || rate < 0)))
            throw new ArgumentException("Ungültige Anwendungsblockade-Probe.");
        if (sample.CrashReported)
            return GuardianApplicationBlockState.Crash;
        if (sample.RepeatedHangEvents >= 2)
            return GuardianApplicationBlockState.RepeatedHang;
        if (sample.Duration < TimeSpan.FromSeconds(15))
            return GuardianApplicationBlockState.BriefBlockage;
        if (sample.WindowsNotResponding != true)
            return GuardianApplicationBlockState.Undetermined;
        if (sample.Duration >= TimeSpan.FromSeconds(60) && sample.CpuPercent is < 5 &&
            sample.DiskMiBs is < 0.1 && (sample.NetworkMiBs is null or < 0.1))
            return GuardianApplicationBlockState.SustainedUnresponsive;
        if (sample.CpuPercent >= 5 || sample.DiskMiBs >= 0.1 || sample.NetworkMiBs >= 0.1)
            return GuardianApplicationBlockState.LongOperationPossible;
        return GuardianApplicationBlockState.Undetermined;
    }

    internal static GuardianHealthAssessment Assess(GuardianHealthInput input, GuardianRestartEligibility eligibility)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(eligibility);
        if (input.Boot is null || input.Resources is null || input.Processes is null || input.Timeline is null ||
            input.Resources.Count > 120 || input.Processes.Count > ProcessHistory.Capacity ||
            input.Timeline.Count > IntelligenceModel.MaximumTimeline ||
            input.Processes.Any(p => p is null) || input.Timeline.Any(e => e is null))
            throw new ArgumentException("Guardian-Gesundheitsbelege fehlen oder überschreiten ihre Grenzen.");

        var findings = new List<GuardianHealthFinding>
        {
            new(GuardianHealthArea.Responsiveness, GuardianHealthState.Unknown,
                "Keine laufende Antwortzeitmessung; kurze UI-Blockaden werden nicht aus Ressourcenwerten abgeleitet.", []),
            new(GuardianHealthArea.Disk, GuardianHealthState.Unknown,
                "Keine ausreichend dichte Datenträgerwarteschlangen-Historie in diesem Guardian-Schnitt.", []),
            new(GuardianHealthArea.Network, GuardianHealthState.Unknown,
                "Netzwerkqualität wird getrennt und mit eigenen zeitlich begrenzten Proben bewertet.", []),
            new(GuardianHealthArea.DriversDevices, GuardianHealthState.Unknown,
                "Keine vollständige Treiber-/Geräte-Zeitreihe in dieser Langzeitprobe.", []),
            new(GuardianHealthArea.Services, GuardianHealthState.Unknown,
                "Keine vollständige Windows-Dienst-Zeitreihe in dieser Langzeitprobe.", []),
            new(GuardianHealthArea.Hardware, GuardianHealthState.Unknown,
                "Hardwarezustand ist aus dieser Langzeitprobe nicht ableitbar.", []),
            new(GuardianHealthArea.Aether, GuardianHealthState.Unknown,
                "AETHER-Komponentenstatus ist nicht Teil dieser Windows-Ressourcenprobe.", [])
        };

        var memory = MemoryTrend(input.Resources);
        findings.Add(memory);
        var processGrowth = ProcessMemoryGrowth(input.Processes, input.Boot.CapturedAt);
        if (processGrowth.Count > 0)
            findings.Add(new(GuardianHealthArea.Memory, GuardianHealthState.Degraded,
                $"{processGrowth.Count} Prozess(e) mit anhaltendem Speicherwachstum gegenüber eigener lokaler Baseline. Kein Leaknachweis.",
                processGrowth));
        var applicationGroups = RepeatedApplicationIncidents(input.Timeline, input.Boot.CapturedAt);
        var applicationCrashes = RecentApplicationCrashes(input.Timeline, input.Boot.CapturedAt);
        var applicationBlocks = ApplicationBlockages(input.Processes, input.Timeline, input.Boot.CapturedAt);
        var applicationIncidents = applicationGroups.Concat(applicationCrashes).Concat(applicationBlocks).Take(32).ToArray();
        var degradedApplication = applicationGroups.Count > 0 || applicationCrashes.Count > 0 ||
            applicationBlocks.Any(item => item.Contains("/ SustainedUnresponsive", StringComparison.Ordinal) ||
                item.Contains("/ RepeatedHang", StringComparison.Ordinal) ||
                item.Contains("/ Crash", StringComparison.Ordinal));
        findings.Add(degradedApplication
            ? new(GuardianHealthArea.Applications, GuardianHealthState.Degraded,
                $"{applicationIncidents.Length} Anwendungsauffälligkeit(en) zu einem Fallbereich korreliert.", applicationIncidents)
            : applicationIncidents.Length > 0
                ? new(GuardianHealthArea.Applications, GuardianHealthState.Observed,
                    "Aktive UI-Blockaden werden beobachtet; die Belege reichen nicht für einen Hänge-/Absturzbefund.", applicationIncidents)
                : new(GuardianHealthArea.Applications, GuardianHealthState.Unknown,
                    "Keine aktuellen Fenster-/Ressourcenblockaden oder wiederholten Anwendungsereignisse belegt; fehlende Ereignisse sind kein Stabilitätsnachweis.", []));

        var systemFailures = input.Timeline.Where(e => e.Occurred <= input.Boot.CapturedAt &&
                input.Boot.CapturedAt - e.Occurred <= TimeSpan.FromDays(7) &&
                e.Category is "ServiceFailure" or "DeviceError" or "WindowsError")
            .GroupBy(e => e.Category + "/" + (e.Event?.Provider ?? e.Title) + "/" + e.Event?.EventId, StringComparer.Ordinal)
            .Where(group => group.Count() >= 2).Select(group => group.Key).Take(16).ToArray();
        findings.Add(systemFailures.Length == 0
            ? new(GuardianHealthArea.Events, GuardianHealthState.Unknown,
                "Keine wiederholte System-/Treiber-/Dienstsignatur in den verfügbaren Ereignissen belegt.", [])
            : new(GuardianHealthArea.Events, GuardianHealthState.Degraded,
                $"{systemFailures.Length} wiederholte Windows-Ereignissignatur(en) innerhalb der verfügbaren sieben Tage.", systemFailures));

        var restartState = input.Boot.RestartPending switch
        {
            true => new GuardianHealthFinding(GuardianHealthArea.UpdatesRestart, GuardianHealthState.Degraded,
                "Windows meldet einen ausstehenden Neustartmarker.", input.Boot.RestartEvidence),
            false => new GuardianHealthFinding(GuardianHealthArea.UpdatesRestart, GuardianHealthState.Observed,
                "Die abgefragten Windows-Update-/CBS-Neustartmarker wurden nicht gefunden; andere Update-/Treiberquellen sind nicht ausgeschlossen.", []),
            _ => new GuardianHealthFinding(GuardianHealthArea.UpdatesRestart, GuardianHealthState.Unknown,
                "Neustartstatus ist nicht vollständig lesbar.", input.Boot.Issues)
        };
        findings.Add(restartState);

        var restartSignals = findings.Where(f => f.State == GuardianHealthState.Degraded &&
                f.Area is GuardianHealthArea.Memory or GuardianHealthArea.Applications or GuardianHealthArea.Events or GuardianHealthArea.UpdatesRestart)
            .Select(f => f.Area).Distinct().ToArray();
        var restartReasons = new List<string>();
        if (input.Boot.KernelUptime >= TimeSpan.FromDays(1))
            restartReasons.Add("Längere Windows-Kernel-Betriebszeit als Kontext; für sich allein kein Fehler.");
        restartReasons.AddRange(findings.Where(f => f.State == GuardianHealthState.Degraded &&
            f.Area is GuardianHealthArea.Memory or GuardianHealthArea.Applications or GuardianHealthArea.Events or GuardianHealthArea.UpdatesRestart)
            .Select(f => f.Summary));
        var candidate = input.Boot.KernelUptime >= TimeSpan.FromDays(1) && restartSignals.Length >= 2;
        var recommend = candidate && eligibility.IsExplicitlyClear;
        var issues = input.Boot.Issues.ToList();
        return new(input.Boot.CapturedAt, input.Boot.KernelUptime, input.Boot.LastKernelStart,
            input.Boot.BootTypeEvidence ?? "Bootmodus nicht aus dem Ereignis belegt; Schnellstartstatus nicht geraten.",
            input.Boot.RestartPending, findings, applicationGroups, candidate, recommend, restartReasons, issues);
    }

    private static GuardianHealthFinding MemoryTrend(IReadOnlyList<ResourcePoint> samples)
    {
        var valid = samples.Where(s => s.AvailableMemoryMb is { } value && double.IsFinite(value) && value >= 0)
            .OrderBy(s => s.Timestamp).ToArray();
        if (valid.Length < 8 || valid[^1].Timestamp - valid[0].Timestamp < TrendMinimumSpan)
            return new(GuardianHealthArea.Memory, GuardianHealthState.Unknown,
                "Für eine belastbare RAM-Entwicklung werden mindestens acht gültige Proben über zehn Minuten benötigt.", []);
        var split = valid.Length / 2;
        var baseline = Median(valid.Take(split).Select(s => s.AvailableMemoryMb!.Value));
        var recentRows = valid.Skip(Math.Max(split, valid.Length * 3 / 4)).ToArray();
        var recent = Median(recentRows.Select(s => s.AvailableMemoryMb!.Value));
        var drop = baseline - recent;
        var sustainedLow = recentRows.Length >= 3 && recentRows.All(s => s.AvailableMemoryMb <= baseline * 0.75) && drop >= 256;
        return sustainedLow
            ? new(GuardianHealthArea.Memory, GuardianHealthState.Degraded,
                $"Verfügbarer RAM liegt in den letzten Proben deutlich unter der lokalen Anfangsbaseline ({baseline:0} → {recent:0} MiB). Das ist ein Trendhinweis, kein Leaknachweis.",
                [$"{valid.Length} Proben / {(valid[^1].Timestamp - valid[0].Timestamp).TotalMinutes:0} min"])
            : new(GuardianHealthArea.Memory, GuardianHealthState.Observed,
                $"Kein anhaltender Rückgang des verfügbaren RAM gegenüber der lokalen Baseline erkannt ({baseline:0} → {recent:0} MiB).",
                [$"{valid.Length} Proben / {(valid[^1].Timestamp - valid[0].Timestamp).TotalMinutes:0} min"]);
    }

    private static IReadOnlyList<string> RepeatedApplicationIncidents(IReadOnlyList<TimelineEntry> timeline, DateTimeOffset now) =>
        timeline.Where(e => e.Category is "ApplicationCrash" or "ApplicationHang" &&
                e.Occurred <= now && now - e.Occurred <= TimeSpan.FromDays(7))
            .GroupBy(e => e.Category + "/" + (e.Event?.Subject ?? e.Title), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() >= 2)
            .OrderByDescending(group => group.Max(e => e.Occurred))
            .Take(16)
            .Select(group => $"{group.Key} / {group.Count()} Vorfälle / {group.Min(e => e.Occurred):O} bis {group.Max(e => e.Occurred):O}")
            .ToArray();

    private static IReadOnlyList<string> RecentApplicationCrashes(IReadOnlyList<TimelineEntry> timeline, DateTimeOffset now) =>
        timeline.Where(e => e.Category == "ApplicationCrash" &&
                e.Occurred <= now && now - e.Occurred <= TimeSpan.FromDays(7))
            .GroupBy(e => e.Event?.Subject ?? e.Title, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Max(e => e.Occurred))
            .Take(16)
            .Select(group => $"{group.Key} / Crash / {group.Count()} Ereignis(se) / letzter {group.Max(e => e.Occurred):O}")
            .ToArray();

    private static IReadOnlyList<string> ApplicationBlockages(IReadOnlyList<ProcessRow> processes,
        IReadOnlyList<TimelineEntry> timeline, DateTimeOffset now)
    {
        var result = new List<string>();
        foreach (var row in processes.Where(row => !row.Ended))
        {
            var samples = row.Samples.ToArray();
            if (samples.Length == 0) continue;
            var latest = samples[^1];
            var appName = Path.GetFileNameWithoutExtension(row.Current.Name);
            var matchingEvents = timeline.Where(entry => entry.Occurred <= now &&
                now - entry.Occurred <= TimeSpan.FromDays(7) &&
                string.Equals(Path.GetFileNameWithoutExtension(entry.Event?.Subject ?? entry.Title),
                    appName, StringComparison.OrdinalIgnoreCase)).ToArray();
            var crashReported = matchingEvents.Any(entry => entry.Category == "ApplicationCrash");
            var repeatedHangs = matchingEvents.Count(entry => entry.Category == "ApplicationHang");
            var ongoing = latest.WindowsNotResponding == true && !latest.Gap &&
                now - latest.Timestamp <= TimeSpan.FromSeconds(10);
            if (!ongoing && !crashReported && repeatedHangs < 2) continue;

            var duration = TimeSpan.Zero;
            if (ongoing)
            {
                var start = latest.Timestamp;
                for (var index = samples.Length - 1; index >= 0; index--)
                {
                    if (samples[index].Gap || samples[index].WindowsNotResponding != true) break;
                    start = samples[index].Timestamp;
                }
                duration = now - start;
            }
            double? diskRate = latest.ReadMiBs.HasValue || latest.WriteMiBs.HasValue
                ? (latest.ReadMiBs ?? 0) + (latest.WriteMiBs ?? 0) : null;
            var classification = ClassifyApplicationBlockage(new GuardianApplicationBlockage(duration,
                ongoing ? true : null, row.Current.CpuPercent, diskRate, null, repeatedHangs,
                latest.HandleCount, latest.ThreadCount, crashReported));
            if (classification is GuardianApplicationBlockState.BriefBlockage or GuardianApplicationBlockState.Undetermined)
                continue;
            result.Add($"{appName} / {classification} / Dauer {duration.TotalSeconds:0}s / " +
                $"CPU {FormatMetric(row.Current.CpuPercent, "%")} / RAM {FormatMetric(latest.MemoryMb, "MiB")} / " +
                $"Handles {latest.HandleCount?.ToString() ?? "unbekannt"} / Threads {latest.ThreadCount?.ToString() ?? "unbekannt"} / " +
                $"Datenträger {FormatMetric(diskRate, "MiB/s")} / Netzwerk unbekannt / Hangereignisse {repeatedHangs}");
        }
        return result.Take(16).ToArray();
    }

    private static string FormatMetric(double? value, string unit) =>
        value is { } number && double.IsFinite(number)
            ? number.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " " + unit
            : "unbekannt";

    private static IReadOnlyList<string> ProcessMemoryGrowth(IReadOnlyList<ProcessRow> processes, DateTimeOffset now) =>
        processes.Where(row => !row.Ended)
            .Select(row =>
            {
                var samples = row.Samples.Where(sample => !sample.Gap && sample.Timestamp <= now &&
                        now - sample.Timestamp <= TimeSpan.FromDays(7) &&
                        sample.MemoryMb is { } memory && double.IsFinite(memory) && memory >= 0)
                    .OrderBy(sample => sample.Timestamp).ToArray();
                if (samples.Length < 8 || samples[^1].Timestamp - samples[0].Timestamp < TrendMinimumSpan)
                    return null;
                var quarter = Math.Max(2, samples.Length / 4);
                var baseline = Median(samples.Take(quarter).Select(sample => sample.MemoryMb!.Value));
                var recent = Median(samples.TakeLast(quarter).Select(sample => sample.MemoryMb!.Value));
                return recent - baseline >= 256 && recent >= Math.Max(512, baseline * 1.5)
                    ? $"{row.Current.Name} / {row.Identity} / {baseline:0} → {recent:0} MiB in {(samples[^1].Timestamp - samples[0].Timestamp).TotalMinutes:0} min"
                    : null;
            })
            .OfType<string>()
            .Take(16)
            .ToArray();

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        if (ordered.Length == 0) throw new ArgumentException("Median benötigt mindestens einen Wert.");
        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 0 ? (ordered[middle - 1] + ordered[middle]) / 2 : ordered[middle];
    }
}
