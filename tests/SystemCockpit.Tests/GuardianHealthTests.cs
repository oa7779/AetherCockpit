using AetherOperations;
using SystemCockpit.Services;

internal static class GuardianHealthTests
{
    private static int _checks;
    private static void Check(bool value, string message)
    { _checks++; if (!value) throw new InvalidOperationException("Guardian health: " + message); }

    internal static int Run()
    {
        _checks = 0;
        var now = DateTimeOffset.UtcNow;
        var events = new[]
        {
            new GuardianBootEvent(now.AddDays(-3), "Microsoft-Windows-Kernel-General", 12),
            new GuardianBootEvent(now.AddDays(-3).AddMinutes(-2), "Microsoft-Windows-Kernel-General", 13),
            new GuardianBootEvent(now.AddDays(-2), "Microsoft-Windows-Kernel-Power", 42),
            new GuardianBootEvent(now.AddDays(-2).AddMinutes(30), "Microsoft-Windows-Kernel-Power", 107),
            new GuardianBootEvent(now.AddDays(-1), "Microsoft-Windows-Kernel-Power", 41),
            new GuardianBootEvent(now.AddHours(-2), "Microsoft-Windows-Kernel-Boot", 27, "0x1")
        };
        var boot = GuardianBootState.FromEvents(now, TimeSpan.FromDays(3), events, false);
        Check(boot.LastKernelStart == now.AddDays(-3) && boot.BootTypeEvidence == "0x1",
            "retains actual event evidence without interpreting fast-startup marker");
        Check(boot.StandbyEntryEvents == 1 && boot.ResumeEvents == 1 && boot.UnexpectedShutdownEvents == 1,
            "reports observed power transitions and unexpected-shutdown markers");
        Check(boot.RestartPending == false, "records explicit negative restart-marker result");

        var noBlockers = new GuardianRestartEligibility(false, false, false, false, false, false, false);
        var unknownBlockers = new GuardianRestartEligibility(false, false, false, false, false, false, null);
        var baselineInput = new GuardianHealthInput(boot with { RestartPending = false },
            MemorySamples(now, 4096, 4096), [], []);
        var baseline = GuardianHealth.Assess(baselineInput, noBlockers);
        Check(!baseline.RestartRecommendation, "long uptime and a boot event without current symptoms never recommend restart");
        Check(baseline.Findings.Single(f => f.Area == GuardianHealthArea.Memory).State == GuardianHealthState.Observed,
            "stable memory is evaluated against the local sample baseline");
        Check(baseline.Findings.Any(f => f.Area == GuardianHealthArea.Network && f.State == GuardianHealthState.Unknown),
            "unmeasured network state remains unknown");

        var shortHistory = GuardianHealth.Assess(baselineInput with
        { Resources = MemorySamples(now, 4096, 500).Take(4).ToArray() }, noBlockers);
        Check(shortHistory.Findings.Single(f => f.Area == GuardianHealthArea.Memory).State == GuardianHealthState.Unknown,
            "insufficient history is not treated as a memory fault");

        var hangs = new[]
        {
            Event("hang-1", now.AddHours(-2), "ApplicationHang", "AetherTest.exe"),
            Event("hang-2", now.AddHours(-1), "ApplicationHang", "AetherTest.exe")
        };
        var degraded = GuardianHealth.Assess(baselineInput with { Resources = MemorySamples(now, 4096, 800), Timeline = hangs }, noBlockers);
        Check(degraded.Findings.Single(f => f.Area == GuardianHealthArea.Memory).State == GuardianHealthState.Degraded,
            "sustained available-memory decline is detected relative to the local baseline");
        Check(degraded.RepeatedApplications.Count == 1 && degraded.RepeatedApplications[0].Contains("2 Vorfälle", StringComparison.Ordinal),
            "repeated hangs for one application are grouped into one case");
        Check(degraded.RestartRecommendation && degraded.RestartReasons.Count >= 2,
            "restart suggestion requires long uptime plus multiple independent degraded areas");
        var blocked = GuardianHealth.Assess(baselineInput with { Resources = MemorySamples(now, 4096, 800), Timeline = hangs }, unknownBlockers);
        Check(!blocked.RestartRecommendation, "unknown user work state blocks preventive restart suggestion");
        Check(!GuardianHealth.Assess(baselineInput with { Resources = MemorySamples(now, 4096, 800) },
            noBlockers).RestartRecommendation, "one symptom alone does not recommend restart");
        Check(GuardianHealth.ClassifyApplicationBlockage(new(TimeSpan.FromSeconds(4), true, 0, 0, 0, 1)) ==
            GuardianApplicationBlockState.BriefBlockage, "brief UI block is not treated as an application failure");
        Check(GuardianHealth.ClassifyApplicationBlockage(new(TimeSpan.FromMinutes(2), true, 0, 0, 0, 0,
            HandleCount: 40, ThreadCount: 8)) ==
            GuardianApplicationBlockState.SustainedUnresponsive, "persistent nonresponsive state needs long duration and low activity evidence");
        Check(GuardianHealth.ClassifyApplicationBlockage(new(TimeSpan.FromMinutes(2), true, 0, 0, 0, 2,
            HandleCount: 40, ThreadCount: 8)) == GuardianApplicationBlockState.RepeatedHang,
            "repeated hang events are distinct from a single sustained nonresponsive interval");
        Check(GuardianHealth.ClassifyApplicationBlockage(new(TimeSpan.Zero, null, null, null, null, 0,
            CrashReported: true)) == GuardianApplicationBlockState.Crash,
            "crash reports remain distinct from live UI blockage");
        Check(GuardianHealth.ClassifyApplicationBlockage(new(TimeSpan.FromMinutes(2), true, 70, 5, 0, 0)) ==
            GuardianApplicationBlockState.LongOperationPossible, "active work is not misclassified as a hang");
        Check(GuardianHealth.ClassifyApplicationBlockage(new(TimeSpan.FromMinutes(2), null, null, null, null, 0)) ==
            GuardianApplicationBlockState.Undetermined, "missing window/resource evidence remains unknown");
        var hangingProcess = new ProcessRow(new ProcessMetric("AetherTest.exe", 77, 0, 512, 8, 40,
            0, 0, "Lesbar", 77)
        {
            ObservedAt = now.AddSeconds(-70),
            WindowsNotResponding = true
        });
        foreach (var time in new[] { now.AddSeconds(-70), now.AddSeconds(-35), now.AddSeconds(-1) })
            hangingProcess.Update(hangingProcess.Current with { ObservedAt = time }, false);
        var liveHang = GuardianHealth.Assess(baselineInput with { Processes = [hangingProcess] }, noBlockers);
        var applicationFinding = liveHang.Findings.Single(finding => finding.Area == GuardianHealthArea.Applications);
        Check(applicationFinding.State == GuardianHealthState.Degraded &&
            applicationFinding.Evidence.Any(evidence => evidence.Contains("SustainedUnresponsive", StringComparison.Ordinal) &&
                evidence.Contains("Handles 40", StringComparison.Ordinal) &&
                evidence.Contains("Threads 8", StringComparison.Ordinal) &&
                evidence.Contains("Netzwerk unbekannt", StringComparison.Ordinal)),
            "joins a sustained Windows nonresponse with duration, CPU, memory, handles, threads, disk, and explicit unknown network evidence");
        var singleCrash = GuardianHealth.Assess(baselineInput with
        { Timeline = [Event("crash-1", now.AddMinutes(-2), "ApplicationCrash", "AetherTest.exe")] }, noBlockers);
        Check(singleCrash.Findings.Single(finding => finding.Area == GuardianHealthArea.Applications).State ==
            GuardianHealthState.Degraded, "a single recent Windows crash is retained as an application finding");
        return _checks;
    }

    private static IReadOnlyList<ResourcePoint> MemorySamples(DateTimeOffset now, double baseline, double recent) =>
        Enumerable.Range(0, 12).Select(index => new ResourcePoint(now.AddMinutes(-22 + index * 2),
            20, 50, null, null, null) { AvailableMemoryMb = index < 6 ? baseline : recent }).ToArray();

    private static TimelineEntry Event(string id, DateTimeOffset time, string category, string app) =>
        new(id, time, time, category, app, "event:" + id,
            IntelligenceModel.Metadata("Synthetic Windows event", time), "Synthetic fixture",
            new("Application", id == "hang-1" ? 1 : 2, "Application Hang", 1002, app));
}
