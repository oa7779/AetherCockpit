using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Automation;
using System.Windows.Shapes;
using System.Windows.Threading;
using SystemCockpit;
using SystemCockpit.Controls;
using SystemCockpit.Services;
using Path = System.IO.Path;

internal static class ModernDesktopTests
{
    internal static int Run()
    {
        var assertions = 0;
        void Check(bool value, string message)
        {
            assertions++;
            if (!value) throw new InvalidOperationException(message);
        }

        Check(new CockpitSettings().Skin == "retro-neon" && new CockpitSettings().Language == "de",
            "Existing installations retain the Retro Neon and German defaults");
        var emptySettings = System.Text.Json.JsonSerializer.Deserialize<CockpitSettings>("{}")!;
        Check(emptySettings.Skin == "retro-neon" && emptySettings.Language == "de",
            "Settings files from before appearance and language preferences migrate to existing defaults");
        var deferredEnglish = CockpitSettings.Upgrade(new CockpitSettings
        {
            Language = "en", Skin = "windows-modern", CpuWarningC = 83
        });
        Check(deferredEnglish.Language == "de" && deferredEnglish.Skin == "windows-modern" &&
            deferredEnglish.CpuWarningC == 83,
            "Previously saved English preferences migrate to supported German without changing other settings");
        var oldSettings = CockpitSettings.Upgrade(
            System.Text.Json.JsonSerializer.Deserialize<CockpitSettings>("{\"Skin\":\"fluent-26h2\"}")!);
        Check(oldSettings.Skin == "windows-modern" && oldSettings.Language == "de",
            "Legacy Fluent skin setting migrates without changing the existing language default");
        Check(SkinCatalog.Valid("windows-modern") && SkinCatalog.Valid("fluent-26h2") &&
            SkinCatalog.CanonicalId("fluent-26h2") == "windows-modern",
            "Windows Modern is selectable and the previous Fluent identifier remains loadable");
        Check(DesktopScreensaverPolicy.IsEnabled(new()) &&
            !DesktopScreensaverPolicy.IsEnabled(new() { Skin = "windows-modern" }),
            "Only Windows Modern disables the saver host and its live feed");
        Check(!DesktopScreensaverPolicy.ReadSafely(() => throw new UnauthorizedAccessException()) &&
            !DesktopScreensaverPolicy.ReadSafely(() => throw new System.Text.Json.JsonException()) &&
            !DesktopScreensaverPolicy.ReadSafely(() => throw new System.Security.SecurityException()) &&
            DesktopScreensaverPolicy.ReadSafely(() => new CockpitSettings()),
            "Saver settings failures stop the host; genuine absent settings retain the Neon default");
        try
        {
            new CockpitSettings { Language = "fr" }.Validate();
            throw new InvalidOperationException("Unsupported language was accepted.");
        }
        catch (ArgumentException) { assertions++; }

        Check(DesktopText.CatalogKeys.Count == DesktopText.CatalogKeys.Distinct(StringComparer.Ordinal).Count(),
            "Desktop resource catalog keys are unique");
        foreach (var language in new[] { "de", "en" })
            foreach (var key in DesktopText.CatalogKeys)
                Check(DesktopText.HasExplicitValue(key, language), $"Resource '{key}' has an explicit {language} value");
        Check(DesktopUiText.Keys.SequenceEqual(DesktopUiText.KeysForLanguage("en")),
            "Extended authored desktop catalogs have exactly matching named keys, with no silent English fallback");
        foreach (var key in DesktopUiText.Keys)
            foreach (var language in new[] { "de", "en" })
                Check(DesktopUiText.HasExplicitValue(key, language), $"Extended resource '{key}' is explicitly authored in {language}");

        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        var previousDefaultCulture = System.Globalization.CultureInfo.DefaultThreadCurrentCulture;
        var previousDefaultUiCulture = System.Globalization.CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            DesktopText.ConfigureSupportedUi("en");
            Check(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de",
                "Both desktop and saver startup gate unfinished English before any authored UI");
            DesktopText.Configure("en");
            var workflowTasks = TaskCatalog.All.Where(t => t.Command is null).ToArray();
            Check(workflowTasks.Length == 57 && workflowTasks.All(t =>
                    !string.IsNullOrWhiteSpace(t.TitleDisplay) && !string.IsNullOrWhiteSpace(t.EffectDisplay) &&
                    !string.IsNullOrWhiteSpace(t.StepsDisplay) && !string.IsNullOrWhiteSpace(t.CategoryDisplay) &&
                    !string.IsNullOrWhiteSpace(t.SurfaceDisplay) && !string.IsNullOrWhiteSpace(t.DestinationDisplay)),
                "Every English workflow has an explicit title, effect, instructions and route labels");
            Check(TaskCatalog.Search("connection problems").Any(t => t.Destination == "Netzwerk") &&
                TaskCatalog.Search("Sensorverläufe").Any(t => t.Destination == "Sensoren"),
                "English workflow search accepts English and original German terms with unchanged routes");
            Check(workflowTasks.Single(t => t.Destination == "Cleaner").StepsDisplay.Contains(
                    "Hidden checked files remain included", StringComparison.Ordinal) &&
                workflowTasks.Single(t => t.Destination == "Sensoren").StepsDisplay.Contains(
                    "temperature limits are not measurements", StringComparison.Ordinal),
                "English workflow instructions preserve deletion and sensor safety boundaries");
            var reportModel = new CockpitModel();
            reportModel.ApplyProbe(new("Test-CPU", "Test-GPU", "Board", "RAM", "Windows 11",
                [new("Original Device", "Original Value", "ok", "EXTERNAL OUTPUT / unveraendert")], []));
            var report = DiagnosticExport.Build(reportModel);
            Check(report.Contains("AETHER DIAGNOSTIC REPORT", StringComparison.Ordinal) &&
                report.Contains("== WINDOWS CHECKS ==", StringComparison.Ordinal) &&
                report.Contains("== SENSORS (CURRENT DISPLAY) ==", StringComparison.Ordinal) &&
                report.Contains("means no reading, not 0", StringComparison.Ordinal) &&
                report.Contains("not actual temperatures", StringComparison.Ordinal) &&
                DiagnosticExport.Redact(report).Contains("Computer: [RECHNER] / User: [BENUTZER]", StringComparison.Ordinal),
                "English diagnostic report preserves unavailable-sensor warnings and identity redaction");
            Check(report.Contains("[OK] Original Device: Original Value | EXTERNAL OUTPUT / unveraendert",
                StringComparison.Ordinal), "Localized report retains original check values and external output");
            Check(DesktopUiText.Get("Export.TextFilter") == "Text file (*.txt)|*.txt" &&
                DesktopUiText.Get("Export.SaveFailed") == "Report not saved",
                "English export dialog retains its text filter and error title");
            Check(DesktopUiText.Format("EventBrowser.Status", "Original/Channel", 4, 500, 7,
                    new DateTime(2026, 1, 2, 13, 14, 15)) ==
                    "Original/Channel / 4 events / up to 500 entries / 7 days / 13:14:15" &&
                DesktopUiText.Format("EventBrowser.Failed", "ORIGINAL ERROR") ==
                    "Event query failed: ORIGINAL ERROR",
                "English event status preserves the native channel, numbers, timestamp and original error");
            var duplicateReading = new SensorReading("/test", "Original Hardware", "Original Sensor", "Temperature", 42, "C");
            var (channels, sensorWarning) = SensorSemantics.MeasurementChannels(
                [duplicateReading, duplicateReading with { Value = 43 }]);
            Check(channels.Single().Value.Value is null &&
                sensorWarning.Contains("conflicting channels are unavailable", StringComparison.Ordinal),
                "English duplicate sensor warning preserves unavailable conflicting readings");
            Check(DesktopUiText.Format("Speed.Result", "fixture", "example.invalid", 1.0)
                    .Contains("no upload test and no plan or line guarantee", StringComparison.Ordinal) &&
                DesktopUiText.Format("Speed.Result", "fixture", "example.invalid", 1.0)
                    .Contains("one HTTPS connection", StringComparison.Ordinal),
                "English speed test result retains its single-connection and no-guarantee caveats");
            try
            {
                SpeedTest.DownloadAsync(0, CancellationToken.None).GetAwaiter().GetResult();
                throw new InvalidOperationException("Invalid speed test size was accepted.");
            }
            catch (ArgumentException ex)
            {
                Check(ex.Message == "Test size: 1 to 200 MiB.",
                    "English speed test validation rejects invalid size before network access");
            }
            var captureArgs = FrameTelemetry.CaptureArguments("Game.exe", 30, @"C:\fixture\frames.csv", "fixture-session");
            Check(captureArgs.SequenceEqual(["--process_name", "Game.exe", "--timed", "30",
                "--terminate_after_timed", "--output_file", @"C:\fixture\frames.csv", "--session_name", "fixture-session",
                "--no_console_stats", "--v2_metrics", "--no_track_input"]),
                "English frame capture preserves exact arguments");
            var frameFile = Path.GetTempFileName();
            try
            {
                File.WriteAllText(frameFile, "Application,CPUFrameTime\nOriginal.exe,16\n");
                var frame = FrameTelemetry.Read(frameFile).Single();
                Check(frame.Process == "Original.exe" && frame.Swapchain == "not reported" && frame.Frames == 1,
                    "English frame output preserves external process names and identifies an unreported swapchain");
                File.WriteAllText(frameFile, "Application,CPUFrameTime\nOriginal.exe,invalid\n");
                try
                {
                    FrameTelemetry.Read(frameFile);
                    throw new InvalidOperationException("Invalid frame time was accepted.");
                }
                catch (InvalidDataException ex)
                {
                    Check(ex.Message == "Invalid frame time on line 2.",
                        "English frame error identifies the actual invalid input line");
                }
                File.WriteAllText(frameFile,
                    """{"schema":1,"timestamp":"2026-01-01T00:00:00Z","CpuPercent":25,"MemoryPercent":50,"DownloadMbps":0,"UploadMbps":0,"Sensors":[]}""" + "\n" +
                    """{"schema":2}""" + "\n");
                var historyReport = HistoryReader.Read(frameFile, CancellationToken.None);
                Check(historyReport.Series.Single(series => series.Id == "native/cpu").Label == "Total CPU" &&
                    historyReport.Series.Single(series => series.Id == "native/ram").Label == "RAM usage" &&
                    historyReport.Issues.Single() == "Line 2: Unknown log schema." &&
                    historyReport.Series.Single(series => series.Id == "native/cpu").Summary.Contains("1 points", StringComparison.Ordinal),
                    "English history retains stable series IDs and reports malformed log lines");
                Check(HistoryReader.Compare(historyReport, new HistoryReport([], [])) == "No common measurement series.",
                    "English comparison reports no matching series without inventing measurements");
            }
            finally { File.Delete(frameFile); }
            Check(ManagerReportingService.NonApprovedStatus("pending").Contains("awaits manual approval", StringComparison.Ordinal) &&
                ManagerReportingService.NonApprovedStatus("revoked").Contains("revoked; no reports will be sent", StringComparison.Ordinal) &&
                ManagerReportingService.NonApprovedStatus("future-state").Contains("unknown device state (future-state)", StringComparison.Ordinal) &&
                ManagerReportingService.NonApprovedStatus(null).Contains("unknown device state (not reported)", StringComparison.Ordinal),
                "English management status distinguishes pending, revoked, and missing or unknown states");
            Check(DesktopUiText.Get("ManagerClient.InvalidUrl").Contains("HTTPS for network hosts", StringComparison.Ordinal) &&
                DesktopUiText.Get("ManagerClient.InvalidUrl").Contains("without a path or credentials", StringComparison.Ordinal) &&
                DesktopUiText.Format("ManagerClient.Failure", "ORIGINAL SERVER ERROR")
                    .Contains("ORIGINAL SERVER ERROR", StringComparison.Ordinal),
                "English management errors preserve HTTPS restrictions and original server failures");
            Check(DesktopUiText.Get("Package.ConsentDetails").Contains("--exact", StringComparison.Ordinal) &&
                DesktopUiText.Get("Package.ConsentDetails").Contains("licenses are accepted", StringComparison.Ordinal) &&
                DesktopUiText.Get("Package.UninstallPermanent").Contains("permanently", StringComparison.Ordinal) &&
                DesktopUiText.Get("Package.QueueIncomplete").Contains("partial actions may remain", StringComparison.Ordinal),
                "English package confirmations retain exact targeting, license acceptance, permanent removal and partial-change warnings");
            Check(DesktopUiText.Get("Package.QueueSummary").Contains("Not proof of functionality", StringComparison.Ordinal) &&
                DesktopUiText.Get("Package.Imported").Contains("Versions are not version locks", StringComparison.Ordinal) &&
                DesktopUiText.Format("Package.Target", "Original.Id", "Original Hardware / unveraendert", "Original.Source")
                    .Contains("Original Hardware / unveraendert", StringComparison.Ordinal),
                "Package wrappers preserve native identifiers/names and do not overstate success or imported versions");
            Check(DesktopUiText.Get("Center.ManagerConsent").Contains("only while AETHER is running", StringComparison.Ordinal) &&
                DesktopUiText.Get("Center.EnrollConsent").Contains("does not enable reports", StringComparison.Ordinal) &&
                DesktopUiText.Get("Main.SensorConsent").Contains("No automatic elevation", StringComparison.Ordinal) &&
                DesktopUiText.Get("Main.SensorConsent").Contains("driver blocks", StringComparison.Ordinal),
                "English management and sensor confirmations preserve separate opt-in, app lifetime and Windows protection boundaries");
            Check(AetherScreensaver.Program.ConfigurationMessage.Contains("Windows screensaver settings", StringComparison.Ordinal) &&
                DesktopUiText.Get("Saver.NoLive").Contains("CPU --", StringComparison.Ordinal) &&
                DesktopUiText.Get("Saver.NoLive").Contains("NO LIVE READINGS", StringComparison.Ordinal),
                "English saver configuration and disconnected presentation retain unavailable readings");
            Check(DesktopUiText.Get("FirstRun.Accept") == "I have read and accept the terms." &&
                EulaConsent.Text.Contains("Mandatory statutory rights", StringComparison.Ordinal) &&
                EulaConsent.Text.Contains(@"%LOCALAPPDATA%\AetherCockpit", StringComparison.Ordinal),
                "English first-run consent and EULA preserve statutory rights and the original data path");
            var commands = SystemActions.Catalog;
            Check(commands.Single(a => a.Id == "sfc-repair").Arguments.SequenceEqual(["/scannow"]) &&
                commands.Single(a => a.Id == "sfc-repair").Warning.Contains("Back up first", StringComparison.Ordinal) &&
                commands.Single(a => a.Id == "firmware").Arguments.SequenceEqual(["/r", "/fw", "/t", "30"]),
                "Action names and warnings are localized without altering executable arguments or restart delay");
            foreach (var tool in ManagedActionTools.All)
            {
                var canonical = AetherOperations.ManagedActionCatalog.Get(tool.Action.Id);
                Check(tool.Action.Script == canonical.Script && tool.Action.ChangesSystem == canonical.ChangesSystem &&
                    tool.Action.RequiredCommands.SequenceEqual(canonical.RequiredCommands),
                    $"Desktop localization preserves the executable definition of '{canonical.Id}'");
            }
            Check(ManagedActionTools.All.Single(t => t.Action.Id == "dism-repair").Risk.Contains(
                "Cancellation is not a rollback", StringComparison.Ordinal) &&
                NetworkMonitorWindow.ConsentText.Contains("128 bytes/packet", StringComparison.Ordinal) &&
                NetworkMonitorWindow.ConsentText.Contains("authorized interface", StringComparison.Ordinal),
                "English repair and capture warnings retain safety boundaries");
            var history = new OperationHistory();
            var job = history.Add("Synthetic");
            job.State = "LAEUFT";
            Check(job.State == "LAEUFT" && job.StateDisplay == "RUNNING",
                "Translated job display does not change the invariant job state used by eviction and execution");
            Check(new SensorReading("/test", "Original Hardware", "Original Sensor", "Temperature", null, "C").Display ==
                "Unavailable" && PacketFilter.Protocols[0] == "Alle" &&
                PacketFilter.Create("", "Alle", "", false, false).Matches(
                    new PacketSummary(DateTimeOffset.Now, "Original source", "Original destination", "TCP", 1, 2, 64, false, false)),
                "Unavailable readings remain unavailable and localized protocol options preserve filter identifiers");
            Check(DesktopUiText.Format("Job.Result", "EXTERNAL OUTPUT / unveraendert", "Synthetic",
                TimeSpan.FromSeconds(3)).Contains("EXTERNAL OUTPUT / unveraendert", StringComparison.Ordinal),
                "Localized console wrappers never replace or translate external command output");
            var diagnosticSnapshot = new WindowsDiagnosticSnapshot(
                "Fixture host", "Windows 11", "Fixture version", "Fixture build",
                [new("Application", "2026-01-01T00:00:00Z", 1000, 2,
                    "Original Provider", "EXTERNAL EVENT / unveraendert")],
                [new("Original Device", "Display", "", null, @"PCI\ORIGINAL")], [], [], []);
            var findings = DiagnosticAssistants.Analyze(diagnosticSnapshot).Findings;
            var applicationFinding = findings.Single(f => f.Agent == "Anwendungsereignisse");
            var deviceFinding = findings.Single(f => f.Agent == "Treiber und Geraete");
            Check(applicationFinding.AgentDisplay == "Application events" &&
                applicationFinding.Severity == "MITTEL" && applicationFinding.SeverityDisplay == "MEDIUM" &&
                applicationFinding.Evidence == "EXTERNAL EVENT / unveraendert" &&
                applicationFinding.Summary.Contains("Original Provider", StringComparison.Ordinal),
                "Diagnostic display resources preserve agent/severity codes, provider names and native event messages");
            Check(deviceFinding.Severity == "UNBEKANNT" && deviceFinding.SeverityDisplay == "UNKNOWN" &&
                deviceFinding.Recommendation.Contains("does not establish a fault-free condition", StringComparison.Ordinal) &&
                deviceFinding.Evidence.Contains(@"PCI\ORIGINAL", StringComparison.Ordinal),
                "English diagnostic findings never turn missing device status into healthy status");
            Check(BackgroundDiagnosticMonitor.IsActionable(applicationFinding) &&
                !BackgroundDiagnosticMonitor.IsActionable(deviceFinding) &&
                BackgroundDiagnosticMonitor.NotificationText([applicationFinding]).Contains(
                    "Repair requires approval", StringComparison.Ordinal),
                "Localized notifications retain the severity policy and explicit repair approval");
            var persistedFinding = System.Text.Json.JsonSerializer.Serialize(applicationFinding);
            Check(!persistedFinding.Contains("AgentDisplay", StringComparison.Ordinal) &&
                !persistedFinding.Contains("SeverityDisplay", StringComparison.Ordinal),
                "Localized display projections do not change the stored diagnostic finding contract");
            Check(DesktopUiText.Get("Help.SkinsBody").Contains("confirmed app restart", StringComparison.Ordinal) &&
                DesktopUiText.Get("Help.SchemaBody").Contains("reduced-motion", StringComparison.Ordinal) &&
                DiagnosticAssistants.CollectionScript.Contains("throw ($aetherEventLogError -f", StringComparison.Ordinal),
                "Authored help and collection failures reflect restart, motion and localization semantics");
            Check(DesktopUiText.Format("Cleaner.DeleteConsent", 3, 2.5, 1).Contains(
                    "No Recycle Bin and no undo", StringComparison.Ordinal) &&
                DesktopUiText.Get("Cleaner.DeleteConsent").Contains("hidden by the view filter", StringComparison.Ordinal) &&
                DesktopUiText.Get("Plan.RemoteConsent").Contains("No changes or WinRM setup", StringComparison.Ordinal) &&
                DesktopUiText.Get("Plan.NoRestoreConsent").Contains("not a file backup", StringComparison.Ordinal),
                "English cleanup, hidden selections, remote access and restore-point confirmations retain safety limits");
            Check(MaintenancePlans.Catalog.Count == 17 &&
                MaintenancePlans.Catalog.Single(a => a.Id == "diskScan").Description.Contains("online corrections", StringComparison.Ordinal) &&
                MaintenancePlans.Catalog.Single(a => a.Id == "diskScan").Script.Contains("/scan", StringComparison.Ordinal) &&
                MaintenancePlans.Template("Nur Diagnose").SequenceEqual(["inventory", "events", "startup", "componentAnalysis"]),
                "Localized maintenance descriptions preserve action IDs, native flags and invariant template selection");
            var systemAssistant = WindowsTroubleshootingAssistants.Get("system");
            Check(systemAssistant.Script.Contains("NO REPAIR", StringComparison.Ordinal) &&
                systemAssistant.Script.Contains("/verifyonly", StringComparison.Ordinal) &&
                !systemAssistant.Script.Contains("/scannow", StringComparison.Ordinal) &&
                WindowsTroubleshootingAssistants.Get("network").Script.Contains(
                    "Resolve-DnsName -Name 'www.microsoft.com'", StringComparison.Ordinal) &&
                DesktopScriptText.Preamble("Settings.Language").Contains("''de''", StringComparison.Ordinal),
                "Authored script headings use quoted named resources without modifying native output, diagnostic flags or DNS targets");
            var sensorChecks = SensorDiagnostics.Evaluate(
                [new("/fixture", "Original hardware", "Thermal Throttling", "Factor", 0, "")], new CockpitSettings());
            Check(sensorChecks.Count(c => c.Name.StartsWith("Throttling indicator", StringComparison.Ordinal)) == 1 &&
                sensorChecks.Single().State == "ok",
                "Localized sensor display does not create a duplicate unknown throttling finding by comparing translated names");
            try { DesktopUiText.Get("Missing.Deliberate.Test"); throw new InvalidOperationException("Missing resource silently fell back."); }
            catch (System.Resources.MissingManifestResourceException) { assertions++; }
            try { DesktopText.Get("Missing.Deliberate.Test"); throw new InvalidOperationException("Missing legacy resource silently fell back."); }
            catch (InvalidOperationException error) when (error.Message.StartsWith("Desktop resource", StringComparison.Ordinal))
            { assertions++; }
            Check(DesktopText.Get("Assistant.System.Name") == "Windows files and components" &&
                DesktopText.Get("Safety.RestartNow.Body").Contains("Restart AETHER now", StringComparison.Ordinal),
                "English assistant description and restart confirmation use authored resources");
            DesktopText.Configure("de");
            Check(EulaConsent.Text.StartsWith("ENDNUTZER-LIZENZVEREINBARUNG", StringComparison.Ordinal) &&
                SystemActions.Catalog.Single(a => a.Id == "sfc-repair").Warning == "Ändert/repariert geschützte Systemdateien. Vorher sichern.",
                "German defaults retain the existing EULA and repair warning");
            Check(TaskCatalog.All.Single(t => t.Title == "Aufträge und Ergebnisse lesen").Destination == "Auftraege" &&
                TaskCatalog.All.Single(t => t.Title == "Aufträge und Ergebnisse lesen").DestinationDisplay == "Aufträge",
                "German workflow labels preserve the compiled destination identifier");
            Check(DesktopText.Get("Assistant.System.Name") == "Windows-Dateien und Komponenten" &&
                DesktopText.Get("Safety.RestartNow.Body").Contains("AETHER jetzt neu starten", StringComparison.Ordinal),
                "German assistant description and restart confirmation use authored resources");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
            System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
            System.Globalization.CultureInfo.DefaultThreadCurrentCulture = previousDefaultCulture;
            System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = previousDefaultUiCulture;
        }

        var selected = new CockpitSettings() with { Skin = "windows-modern", Language = "en" };
        var restartCalls = 0;
        DesktopRestart.RestartIfConfirmed(false, () => restartCalls++);
        Check(restartCalls == 0 && selected.Skin == "windows-modern" && selected.Language == "en",
            "Deferring restart keeps saved selections while leaving the running session unchanged");
        DesktopRestart.RestartIfConfirmed(true, () => restartCalls++);
        Check(restartCalls == 1, "Confirmed restart invokes exactly one restart action");
        var appHostRestart = DesktopRestart.ReplacementStartInfo(@"C:\AETHER\AetherCockpit.exe",
            [@"C:\AETHER\AetherCockpit.dll", "--tray"]);
        var frameworkRestart = DesktopRestart.ReplacementStartInfo(@"C:\Program Files\dotnet\dotnet.exe",
            [@"C:\AETHER\AetherCockpit.dll", "--tray"]);
        Check(appHostRestart.ArgumentList.SequenceEqual(["--tray"]) &&
            frameworkRestart.ArgumentList.SequenceEqual([@"C:\AETHER\AetherCockpit.dll", "--tray"]) &&
            !frameworkRestart.UseShellExecute,
            "Restart preserves startup flags and the assembly path when launched through dotnet, without shell interpretation");

        var app = Application.Current ?? throw new InvalidOperationException("WPF application host is missing.");
        var light = new ResourceDictionary { Source = SkinCatalog.Source("windows-modern", true) };
        var dark = new ResourceDictionary { Source = SkinCatalog.Source("windows-modern", false) };
        Check(((SolidColorBrush)light["WindowBackdrop"]).Color != ((SolidColorBrush)dark["WindowBackdrop"]).Color &&
            light["SceneBackdrop"] is Brush && dark["SceneBackdrop"] is Brush &&
            light["ModernAccent"] is Brush && dark["ModernAccent"] is Brush,
            "Both Windows Modern palettes provide a neutral window, scene, and accent brush set");
        var controls = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SystemCockpit;component/Controls/WindowsModernControls.xaml")
        };
        Check(controls["NeonButton"] is Style && controls["NeonTextBox"] is Style &&
            controls["NeonDataGrid"] is Style && controls["NeonCheckBox"] is Style &&
            controls["NeonTabItem"] is Style,
            "Windows Modern provides neutral equivalents for the cockpit's shared control styles");

        SkinCatalog.Apply(app, "windows-modern", true);
        Check(SkinCatalog.IsModern && app.Resources["NeonButton"] is Style &&
            app.Resources["ModernTextPrimary"] is Brush,
            "Applying Windows Modern loads its control set and light palette before windows are created");
        Check(!DesktopScreensaverPolicy.LiveFeedEnabled &&
            BoardLiveFeed.ServeAsync(new CockpitModel
            {
                Settings = new CockpitSettings { Skin = "retro-neon" }
            }, app.Dispatcher, CancellationToken.None).IsCompletedSuccessfully,
            "Active Windows Modern creates no saver feed or hardware probe, even with a pending Neon preference");
        SkinCatalog.Apply(app, "retro-neon");
        Check(!SkinCatalog.IsModern && new CockpitSettings().Skin == "retro-neon" &&
            DesktopScreensaverPolicy.LiveFeedEnabled,
            "Retro Neon remains the default; a saved preference does not change active-session feed policy");
        return assertions;
    }

    internal static int UiSmoke(string? screenshotDirectory)
    {
        var assertions = Run();
        var app = Application.Current ?? throw new InvalidOperationException("WPF application host is missing.");
        DesktopText.ConfigureSupportedUi("de");
        ModernWindowAppearance.Enable();
        var output = string.IsNullOrWhiteSpace(screenshotDirectory)
            ? Environment.GetEnvironmentVariable("AETHER_SCREENSHOT_DIR") : screenshotDirectory;
        var outputDirectory = string.IsNullOrWhiteSpace(output) ? null : Path.GetFullPath(output);
        if (outputDirectory is not null) Directory.CreateDirectory(outputDirectory);
        else Console.WriteLine("SCREENSHOT: skipped; set AETHER_SCREENSHOT_DIR to capture synthetic Windows Modern views.");
        void CheckUi(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }
        var operations = new OperationsHub();
        try
        {
            var templates = (ComboBox)operations.FindName("Templates");
            var repair = (ComboBoxItem)templates.Items[1];
            CheckUi(Equals(repair.Tag, "Windows reparieren") && Equals(repair.Content, DesktopUiText.Get("Ui.RepairTemplate")) &&
                MaintenancePlans.Template((string)repair.Tag).Contains("repairImage"),
                "Localized maintenance template captions retain invariant dispatch identifiers");
            operations.OpenWindowsAssistants();
            var selectedTab = (TabItem)((TabControl)operations.FindName("Tabs")).SelectedItem;
            CheckUi(Equals(selectedTab.Tag, "Windows-Assistenten") && Equals(selectedTab.Header, DesktopUiText.Get("Layout.AssistantsTab")),
                "German Modern assistant navigation uses invariant tab tags");
        }
        finally { operations.Shutdown(); }

        foreach (var (isLight, modeName) in new[] { (true, "light"), (false, "dark") })
        {
            SkinCatalog.Apply(app, "windows-modern", isLight);
            var expectedPalette = new ResourceDictionary { Source = SkinCatalog.Source("windows-modern", isLight) };
            CheckUi(((SolidColorBrush)app.Resources["WindowBackdrop"]).Color ==
                ((SolidColorBrush)expectedPalette["WindowBackdrop"]).Color,
                "Windows Modern palette is active for smoke rendering");
            var model = new CockpitModel
            {
                Settings = new CockpitSettings { Skin = "windows-modern", Language = "de" },
                MotionEnabled = true
            };
            var board = new HardwareBoardView { DataContext = model };
            board.Apply(HardwareBoardTests.IllustrationExample);
            var canvas = (Canvas)board.FindName("BoardCanvas");
            CheckUi(canvas.Children.OfType<Polyline>().Any(item => Equals(item.Tag, "board-neon-rim")) &&
                canvas.Children.OfType<Button>().Count(item => item.Tag is string tag &&
                    board.Groups.Any(group => group.Key == tag)) == 10,
                "Windows Modern uses the shared projected mainboard and all ten clickable device zones");
            CheckUi(canvas.Children.OfType<Canvas>().Any(item => Equals(item.Tag, "synthwave-ground")) &&
                ((TextBlock)board.FindName("BoardTitleText")).Text == DesktopText.Get("Board.SystemSchemaTitle"),
                "Windows Modern keeps the shared landscape and localized title");
            var flows = canvas.Children.OfType<Polyline>()
                .Where(item => item.StrokeDashArray.Count > 0)
                .ToArray();
            CheckUi(flows.Length > 0 && canvas.Children.OfType<Polygon>()
                .Any(item => Equals(item.Tag, "cpu")),
                "Windows Modern retains projected CPU geometry and symbolic data flow");
            HardwareBoardTests.VerifyBoardGeometry(board);
            CheckUi(HardwareBoardView.AnimationAllowed(true, true, true, true, false) &&
                !HardwareBoardView.AnimationAllowed(true, true, false, true, false) &&
                !HardwareBoardView.AnimationAllowed(true, true, true, false, false) &&
                !HardwareBoardView.AnimationAllowed(true, false, true, true, false) &&
                !HardwareBoardView.AnimationAllowed(true, true, true, true, true),
                "Modern schema animation obeys global, Windows reduced-motion, visibility, and shutdown gates");

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.Children.Add(board);
            var caption = new TextBlock
            {
                Text = "SYNTHETISCHE TESTDATEN / keine Hardwareabfrage",
                Margin = new Thickness(12),
                Foreground = (Brush)app.Resources["ModernTextSecondary"]
            };
            Grid.SetRow(caption, 1);
            root.Children.Add(caption);
            var window = new Window
            {
                Title = "AETHER / Windows Modern " + modeName,
                Width = 1280,
                Height = 820,
                Content = root,
                WindowStartupLocation = WindowStartupLocation.CenterScreen
            };
            try
            {
                window.Show();
                ModernWindowAppearance.Apply(window);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var zoom = (ComboBox)board.FindName("BoardZoom");
                var details = (Border)board.FindName("DeviceDetails");
                CheckUi(ReferenceEquals(details.BorderBrush, app.Resources["ModernBorder"]) &&
                    ReferenceEquals(zoom.Background, app.Resources["ModernInput"]) &&
                    zoom.Template.FindName("Frame", zoom) is Border zoomFrame &&
                    ReferenceEquals(zoomFrame.Background, app.Resources["ModernInput"]),
                    "Schema detail border and closed ComboBox template use actual Modern semantic brushes");
                zoom.IsDropDownOpen = true;
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                CheckUi(zoom.Template.FindName("PopupFrame", zoom) is Border popupFrame &&
                    ReferenceEquals(popupFrame.Background, app.Resources["ModernInput"]),
                    "Modern ComboBox popup has a semantic background rather than the native white template");
                zoom.IsDropDownOpen = false;
                CheckUi(zoom.Items.Cast<ComboBoxItem>().All(item =>
                    ReferenceEquals(item.Foreground, app.Resources["ModernTextPrimary"]) &&
                    new[] { "ModernInput", "ModernSelection", "ModernHover" }.Any(key =>
                        ReferenceEquals(item.Background, app.Resources[key]))),
                    "Modern popup items retain neutral normal, selected and highlighted colors");
                zoom.IsEnabled = false;
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                CheckUi(ReferenceEquals(zoom.Foreground, app.Resources["ModernTextDisabled"]) &&
                    zoom.Template.FindName("Frame", zoom) is Border disabledFrame &&
                    ReferenceEquals(disabledFrame.Background, app.Resources["ModernDisabledBackground"]),
                    "Disabled Modern ComboBox uses readable semantic disabled colors");
                CheckUi(zoom.Template.FindName("PART_EditableTextBox", zoom) is TextBox disabledEditor &&
                    ReferenceEquals(disabledEditor.Foreground, app.Resources["ModernTextDisabled"]) &&
                    ReferenceEquals(disabledEditor.Background, app.Resources["ModernDisabledBackground"]),
                    "Disabled Modern ComboBox editor uses the same semantic disabled pair as its frame");
                zoom.IsEnabled = true;
                CheckUi(Contrast((SolidColorBrush)app.Resources["ModernTextPrimary"],
                    (SolidColorBrush)app.Resources["ModernInput"]) >= 4.5,
                    "Modern input/text palette meets 4.5:1 contrast in both light and dark mode");
                CheckUi(Contrast((SolidColorBrush)app.Resources["ModernTextDisabled"],
                    (SolidColorBrush)app.Resources["ModernDisabledBackground"]) >= 4.5,
                    "Modern disabled input/text palette meets 4.5:1 contrast in both light and dark mode");
                CaptureMajorSurfaces(modeName, model);
                CheckUi(!SystemParameters.ClientAreaAnimation ||
                    board.SceneAnimating && board.FlowAnimating && flows.All(item => item.HasAnimatedProperties),
                    "Enabled board data-flow animates only when Windows motion is permitted");
                var saved = false;
                var settingsWindow = new DesktopSettingsWindow(model, settings => { saved = true; model.Settings = settings; }, () => { });
                CheckUi(settingsWindow.Title == DesktopText.Get("Desktop.Settings.Title") && !saved,
                    "Desktop settings title follows the selected language without saving user settings");
                settingsWindow.Close();
                var readOnlyModel = new CockpitModel { Settings = new CockpitSettings { Skin = "windows-modern", Language = "de" } };
                using var watch = new NetworkWatch(() => readOnlyModel.Settings, _ => { });
                var network = new NetworkMonitorWindow(watch, readOnlyModel,
                    _ => throw new InvalidOperationException("Smoke windows must not save user settings."));
                var firstRun = new FirstRunWindow();
                var gauge = new NeonGauge { Width = 120, Height = 120, Level = 42 };
                var led = new LedDisplay { Width = 180, Height = 36, Text = "42.0 %" };
                var pie = new DrivePie { Width = 90, Height = 90, FreePercent = null };
                var instrumentPanel = new StackPanel();
                instrumentPanel.Children.Add(gauge); instrumentPanel.Children.Add(led); instrumentPanel.Children.Add(pie);
                var disabledInput = new TextBox { Name = "SyntheticDisabledInput", Text = "Nicht verfügbar", IsEnabled = false };
                instrumentPanel.Children.Add(disabledInput);
                var syntheticHistory = new SensorChartHistory();
                var syntheticTime = new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
                syntheticHistory.Add(syntheticTime, SensorChartTests.Readings());
                syntheticHistory.Add(syntheticTime.AddSeconds(2), SensorChartTests.Readings(42));
                var sensorPlot = new SensorPlot
                {
                    Width = 310,
                    Group = syntheticHistory.Groups.First()
                };
                instrumentPanel.Children.Add(sensorPlot);
                var instruments = new Window { Content = instrumentPanel, Width = 320, Height = 320 };
                var saveAttempts = 0;
                var desktopSettings = new DesktopSettingsWindow(model, _ => saveAttempts++, () => { });
                try
                {
                    network.Show(); firstRun.Show(); instruments.Show(); desktopSettings.Show();
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    var featureSettingsModel = new CockpitModel
                    {
                        Settings = new CockpitSettings { Skin = "windows-modern" }
                    };
                    var featurePreferenceSaves = 0;
                    var featureSettings = new DesktopSettingsWindow(featureSettingsModel, settings =>
                    {
                        featurePreferenceSaves++;
                        featureSettingsModel.Settings = settings;
                    }, () => { });
                    try
                    {
                        featureSettings.Show();
                        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                        var presence = VisualElements(featureSettings).OfType<ComboBox>()
                            .Single(item => item.Name == "PresencePresetSelector");
                        var speech = VisualElements(featureSettings).OfType<CheckBox>()
                            .Single(item => item.Name == "LocalGermanSpeechOptIn");
                        CheckUi(Equals(presence.SelectedValue, "core") && !Equals(speech.IsChecked, true),
                            "Presence defaults to the core preset and local German speech is opt-in in the visible settings UI");
                        presence.SelectedValue = "aether-9000";
                        speech.IsChecked = true;
                        speech.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        CheckUi(featurePreferenceSaves == 2 &&
                            featureSettingsModel.Settings.AetherPresencePreset == "aether-9000" &&
                            featureSettingsModel.Settings.LocalGermanSpeechEnabled,
                            "The selected presence preset and explicit speech opt-in are persisted from settings controls");
                    }
                    finally { featureSettings.Close(); }
                    CheckUi(ReferenceEquals(disabledInput.Foreground, app.Resources["ModernTextDisabled"]) &&
                        ReferenceEquals(disabledInput.Background, app.Resources["ModernDisabledBackground"]),
                        "Standalone disabled text inputs use the semantic disabled pair");
                    disabledInput.IsEnabled = true;
                    CheckUi(ReferenceEquals(disabledInput.Foreground, app.Resources["ModernTextPrimary"]) &&
                        ReferenceEquals(disabledInput.Background, app.Resources["ModernInput"]),
                        "Re-enabling a text input restores the semantic enabled pair");
                    disabledInput.IsEnabled = false;
                    CheckUi(ReferenceEquals(disabledInput.Foreground, app.Resources["ModernTextDisabled"]) &&
                        ReferenceEquals(disabledInput.Background, app.Resources["ModernDisabledBackground"]),
                        "Disabling a text input restores the semantic disabled pair");
                    instruments.UpdateLayout();
                    foreach (var custom in new FrameworkElement[] { gauge, led, pie, sensorPlot })
                    {
                        var drawing = VisualTreeHelper.GetDrawing(custom);
                        CheckUi(drawing is not null && DrawingBrushes(drawing).All(brush =>
                            brush is SolidColorBrush solid &&
                            new[] { "ModernAccent", "ModernBorder", "ModernSelection", "ModernTextPrimary",
                                "ModernTextSecondary", "SceneBackdrop", "ModernWarning" }.Any(key =>
                                    solid.Color == ((SolidColorBrush)app.Resources[key]).Color)),
                            $"Modern {modeName} actual {custom.GetType().Name} drawing contains only semantic neutral/accent brushes");
                    }
                    CheckUi(VisualTreeHelper.GetDrawing(sensorPlot) is DrawingGroup plotDrawing &&
                        DrawingBrushes(plotDrawing).OfType<SolidColorBrush>().Any(brush =>
                            brush.Color == ((SolidColorBrush)app.Resources["SceneBackdrop"]).Color),
                        "Actual SensorPlot drawing paints the palette scene background");
                    CheckUi(network.Title == DesktopUiText.Get("Network.Title") &&
                        firstRun.Title == DesktopUiText.Get("FirstRun.Title") &&
                        ((CheckBox)firstRun.FindName("AcceptCheck")).Content as string == DesktopUiText.Get("FirstRun.Accept") &&
                        ((TextBox)firstRun.FindName("EulaText")).Text == EulaConsent.Text,
                        "German Modern network and first-run windows use authored titles, consent and license text");
                    CheckUi(ReferenceEquals(gauge.Accent, app.Resources["ModernAccent"]) &&
                        ReferenceEquals(led.Accent, app.Resources["ModernTextPrimary"]) &&
                        ReferenceEquals(pie.UsedBrush, app.Resources["ModernAccent"]) && pie.FreePercent is null,
                        "Custom-drawn gauges, numeric displays and unknown drive pies use the neutral modern palette without invented readings");
                    var preferences = ((StackPanel)((ScrollViewer)desktopSettings.Content).Content).Children
                        .OfType<ComboBox>().ToArray();
                    var languagePreference = preferences.Single(item => item.Items.Count == 1 &&
                        item.SelectedValue as string == "de");
                    CheckUi(!languagePreference.IsEnabled && saveAttempts == 0,
                        "Only supported German is visible; opening settings never writes preferences");
                    preferences[0].SelectedValue = "retro-neon";
                    CheckUi(saveAttempts == 1 && preferences[0].SelectedValue as string == "windows-modern" &&
                        model.Settings.Language == "de" && SkinCatalog.IsModern &&
                        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de",
                        "A failed skin save resets once without restart prompts or changing active German Modern");
                }
                finally { network.Close(); firstRun.Close(); instruments.Close(); desktopSettings.Close(); }
                if (outputDirectory is not null)
                {
                    var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
                    var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
                    var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(window);
                    var path = Path.Combine(outputDirectory, $"windows-modern-{modeName}-system-schema.png");
                    using var stream = File.Create(path);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    encoder.Save(stream);
                    Console.WriteLine($"SCREENSHOT: {path}");
                }
                window.Hide();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                CheckUi(!board.SceneAnimating && !board.FlowAnimating && flows.All(item => !item.HasAnimatedProperties),
                    "Hiding the modern schema pauses its animation");
                window.Show();
                model.MotionEnabled = false;
                CheckUi(!board.SceneAnimating && !board.FlowAnimating && flows.All(item => !item.HasAnimatedProperties),
                    "Turning off the global animation toggle stops modern schema animation");
            }
            finally
            {
                board.Shutdown();
                window.Close();
            }
        }
        SkinCatalog.Apply(app, "retro-neon");
        DesktopText.Configure("de");
        var originalChartBackground = new SolidColorBrush(Color.FromRgb(10, 7, 23));
        var originalChartBorder = Brushes.MediumPurple;
        var originalGridStroke = Brushes.Purple;
        var originalTraceStroke = Brushes.Turquoise;
        var cyclingCanvas = new Canvas { Name = "PaletteCycleCanvas", Tag = "chart-canvas",
            Width = 280, Height = 56, Background = originalChartBackground };
        var cyclingGrid = new System.Windows.Shapes.Line { X2 = 280, Y1 = 28, Y2 = 28, Stroke = originalGridStroke };
        var cyclingTrace = new System.Windows.Shapes.Polyline { Stroke = originalTraceStroke, StrokeThickness = 2,
            Points = new PointCollection([new Point(0, 40), new Point(280, 10)]) };
        var cyclingHalo = new System.Windows.Shapes.Polyline { Stroke = originalTraceStroke, StrokeThickness = 7,
            Opacity = .12, Points = cyclingTrace.Points };
        cyclingCanvas.Children.Add(cyclingGrid); cyclingCanvas.Children.Add(cyclingHalo); cyclingCanvas.Children.Add(cyclingTrace);
        var cyclingPanel = new Border { Tag = "chart-panel", Background = originalChartBackground,
            BorderBrush = originalChartBorder, Child = new Viewbox { Child = cyclingCanvas } };
        var cyclingWindow = new Window { Width = 400, Height = 200, Content = cyclingPanel };
        try
        {
            cyclingWindow.Show();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            foreach (var lightMode in new[] { true, false, true })
            {
                SkinCatalog.Apply(app, "windows-modern", lightMode);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                CheckUi(ReferenceEquals(cyclingCanvas.Background, app.Resources["SceneBackdrop"]) &&
                    ReferenceEquals(cyclingPanel.Background, app.Resources["GlossPanel"]) &&
                    ReferenceEquals(cyclingPanel.BorderBrush, app.Resources["ModernBorder"]) &&
                    ReferenceEquals(cyclingGrid.Stroke, app.Resources["ModernBorder"]) &&
                    ReferenceEquals(cyclingTrace.Stroke, app.Resources["ModernAccent"]) &&
                    cyclingHalo.Visibility == Visibility.Collapsed,
                    "Live code-created chart under Viewbox repaints across Modern light/dark/light palette cycles");
                var bitmap = new RenderTargetBitmap(280, 56, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(cyclingCanvas);
                var pixel = new byte[4];
                bitmap.CopyPixels(new Int32Rect(10, 5, 1, 1), pixel, 4, 0);
                var expected = ((SolidColorBrush)app.Resources["SceneBackdrop"]).Color;
                CheckUi(pixel[0] == expected.B && pixel[1] == expected.G && pixel[2] == expected.R && pixel[3] == 255,
                    "Actual chart background pixels match the current Modern palette");
            }
            SkinCatalog.Apply(app, "retro-neon");
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            CheckUi(ReferenceEquals(cyclingCanvas.Background, originalChartBackground) &&
                ReferenceEquals(cyclingPanel.Background, originalChartBackground) &&
                ReferenceEquals(cyclingPanel.BorderBrush, originalChartBorder) &&
                ReferenceEquals(cyclingGrid.Stroke, originalGridStroke) &&
                ReferenceEquals(cyclingTrace.Stroke, originalTraceStroke) && cyclingHalo.Visibility == Visibility.Visible,
                "Switching a live chart back to Neon restores exact original background/border/trace/grid/halo state");
        }
        finally { cyclingWindow.Close(); SkinCatalog.Apply(app, "retro-neon"); }
        var neonModel = new CockpitModel { Settings = new CockpitSettings(), MotionEnabled = false };
        var neonBoard = new HardwareBoardView { DataContext = neonModel };
        neonBoard.Apply(HardwareBoardTests.IllustrationExample);
        var neonCanvas = (Canvas)neonBoard.FindName("BoardCanvas");
        CheckUi(neonCanvas.Children.OfType<Polyline>().Any(item => Equals(item.Tag, "board-neon-rim")) &&
            neonCanvas.Children.OfType<Canvas>().Any(item => Equals(item.Tag, "synthwave-ground")) &&
            !neonCanvas.Children.OfType<Border>().Any(item =>
                item.Tag is string tag && tag.StartsWith("modern-schema-card:", StringComparison.Ordinal)) &&
            !neonBoard.SceneAnimating && DesktopScreensaverPolicy.LiveFeedEnabled &&
            DesktopScreensaverPolicy.IsEnabled(neonModel.Settings),
            "Retro Neon shares the projected PCB geometry, honors stopped motion and preserves saver eligibility");
        neonBoard.Shutdown();
        var neonSidebar = new SidebarWindow(neonModel, neonModel.Settings,
            _ => throw new InvalidOperationException("Neon regression must not save settings."), synthetic: true);
        var neonMain = new MainWindow(neonModel.Settings);
        var neonBoot = new BootWindow();
        try
        {
            neonSidebar.Show(); neonMain.Show(); neonBoot.Show();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            CheckUi(neonMain.FindName("CockpitDetails") is null &&
                ((DataGrid)neonMain.FindName("DashboardProcesses")).IsVisible,
                "Neon cockpit shows its original panels without an enclosing detail expander");
            var neonPanels = VisualElements(neonSidebar).OfType<Border>().Where(item => Equals(item.Tag, "chart-panel")).ToArray();
            CheckUi(neonPanels.Length > 0 && neonPanels.All(item =>
                item.Background is SolidColorBrush brush && brush.Color == (Color)ColorConverter.ConvertFromString("#60152239")),
                "Neon xBar retains its exact original translucent chart-panel color");
            CheckUi(VisualElements(neonMain).OfType<Canvas>().Where(item => Equals(item.Tag, "chart-canvas")).Any(item =>
                item.Background is SolidColorBrush brush && brush.Color == (Color)ColorConverter.ConvertFromString("#0A0717")) &&
                ((TextBlock)neonMain.FindName("NeonDesignTagline")).Visibility == Visibility.Visible &&
                VisualElements(neonMain).OfType<TextBlock>().Any(item => item.Text == "Systemübersicht" && item.FontFamily.Source == "Consolas"),
                "Neon dashboard preserves its original chart background, decorative tagline and monospaced heading");
            CheckUi(((FrameworkElement)neonBoot.FindName("PerspectiveDecoration")).Visibility == Visibility.Visible &&
                ((ProgressBar)neonBoot.FindName("BootProgress")).Background is SolidColorBrush bootTrack &&
                bootTrack.Color == (Color)ColorConverter.ConvertFromString("#38204E"),
                "Neon boot preserves the perspective decoration and purple progress track");
        }
        finally { neonSidebar.Close(); neonMain.Close(); neonBoot.CloseAfterStartup(); }
        return assertions;

        void CaptureMajorSurfaces(string modeName, CockpitModel model)
        {
            void NoSave(CockpitSettings _) => throw new InvalidOperationException("Synthetic UI must not write settings.");
            var main = new MainWindow(model.Settings) { Width = 1440, Height = 960 };
            var control = new ControlCenterWindow(model) { Width = 1320, Height = 900 };
            var desktop = new DesktopSettingsWindow(model, NoSave, () => { });
            var sidebar = new SidebarWindow(model, model.Settings, NoSave, synthetic: true);
            var gadget = new GadgetWindow("CPU", model.DetailGraphs[0], "MetricTemplate",
                new GadgetLayout("CPU", 0, 0, 1), _ => throw new InvalidOperationException("Synthetic gadget must not write."),
                _ => throw new InvalidOperationException("Synthetic gadget failure."), synthetic: true);
            var boot = new BootWindow();
            var firstRun = new FirstRunWindow();
            var confirmation = new ActionConfirmationWindow(DesktopUiText.Get("Center.CommandTitle"),
                DesktopUiText.Get("Safety.ExplorerRestart"));
            var restartDecision = new AssistantRestartWindow(
                "Kontrollierter Neustartgrund: belegter Windows-Zustand, keine Sofortaktion.");
            try
            {
                Capture(main, "dashboard-navigation");
                main.Show();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                CheckUi(main.FindName("CockpitDetails") is null && main.FindName("CockpitOverview") is null &&
                    ((DataGrid)main.FindName("DashboardProcesses")).IsVisible &&
                    ((ItemsControl)main.FindName("CockpitCoreOverview")).IsVisible,
                    $"Modern {modeName} cockpit shows original panels without a summary or enclosing detail expander");
                var navigationExpanders = VisualElements(main).OfType<Expander>().ToArray();
                var expandedStates = navigationExpanders.Select(expander => expander.IsExpanded).ToArray();
                foreach (var expander in navigationExpanders) expander.IsExpanded = true;
                main.UpdateLayout();
                var navigationButtons = VisualElements(main).OfType<Button>()
                    .Where(button => button.Tag is string tag &&
                        tag is "Cockpit" or "Taskmanager" or "SystemIntelligence" or
                            "IntelligenceFabric" or "Guardian" or "VirtualMachines" or
                            "HardwareIntelligence" or "Mainboard" or "Sensoren" or "Laufwerke" or
                            "Messauswertung" or "Diagnose" or "Sicherheit" or "Ereignisse" or
                            "WindowsProblemAssistant" or "Cleaner" or "Operations" or
                            "Superadmin" or "CentralAdministration" or "Hilfe")
                    .ToArray();
                CheckUi(navigationButtons.Length >= 19 &&
                    navigationButtons.All(button => button.ActualWidth >= 120 &&
                        button.ActualHeight >= 30 &&
                        !string.IsNullOrWhiteSpace(button.Content?.ToString())),
                    $"Modern {modeName} navigation exposes 19 complete, minimum-size entries");
                for (var index = 0; index < navigationExpanders.Length; index++)
                    navigationExpanders[index].IsExpanded = expandedStates[index];
                main.UpdateLayout();
                var pages = (TabControl)main.FindName("Pages");
                pages.SelectedItem = pages.Items.Cast<TabItem>().Single(tab => Equals(tab.Tag, "Superadmin"));
                Capture(main, "superadmin");
                var workbench = (AdminWorkbench)main.FindName("Workbench");
                CheckUi(VisualElements(workbench).OfType<TextBlock>().All(text => text.FontFamily.Source == "Segoe UI"),
                    "Realized nested AdminWorkbench uses Segoe UI headings and body text");
                var restorePreview = VisualElements(workbench).OfType<Button>().First();
                restorePreview.IsEnabled = false;
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                CheckUi(ReferenceEquals(restorePreview.Foreground, app.Resources["ModernTextDisabled"]) &&
                    restorePreview.Template.FindName("Frame", restorePreview) is Border restoreFrame &&
                    ReferenceEquals(restoreFrame.Background, app.Resources["ModernDisabledBackground"]),
                    "Disabled nested admin button uses a readable neutral disabled frame and foreground");
                CheckUi(VisualElements(restorePreview).OfType<TextBlock>().All(text =>
                    ReferenceEquals(text.Foreground, app.Resources["ModernTextDisabled"])),
                    "Actual disabled admin button caption inherits the disabled text palette");
                restorePreview.IsEnabled = true;
                foreach (var route in pages.Items.Cast<TabItem>()
                    .Where(tab => !Equals(tab.Tag, "Cockpit") && !Equals(tab.Tag, "Superadmin"))
                    .Select(tab => tab.Tag?.ToString()).Where(value => value is not null).ToArray())
                {
                    pages.SelectedItem = pages.Items.Cast<TabItem>().Single(tab => Equals(tab.Tag, route));
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    CheckUi(pages.SelectedItem is TabItem selected &&
                        selected.Content is not null &&
                        selected.Header is not null &&
                        main.ActualWidth >= main.MinWidth &&
                        main.ActualHeight >= main.MinHeight &&
                        main.FindName("PageTitle") is TextBlock pageTitle &&
                        !string.IsNullOrWhiteSpace(pageTitle.Text) &&
                        (route == "Cockpit" || !pageTitle.Text.Contains("Systemübersicht",
                            StringComparison.Ordinal)),
                        $"Main route {route} has visible, bounded human-facing content");
                }
                foreach (var scale in new[] { 1.0, 1.25, 1.5, 2.0 })
                {
                    VisualTreeHelper.SetRootDpi(main, new DpiScale(scale, scale));
                    pages.SelectedItem = pages.Items.Cast<TabItem>()
                        .Single(tab => Equals(tab.Tag, "CentralAdministration"));
                    main.UpdateLayout();
                    CheckUi(Math.Abs(VisualTreeHelper.GetDpi(main).DpiScaleX - scale) < .001 &&
                        main.ActualWidth >= main.MinWidth && main.ActualHeight >= main.MinHeight &&
                        VisualElements(main).OfType<Button>().All(button =>
                            !button.IsVisible || button.ActualHeight >= 24),
                        $"Major window layout remains visible at {scale * 100:0}% DPI");
                    Capture(main, $"central-administration-dpi-{scale * 100:0}");
                    pages.SelectedItem = pages.Items.Cast<TabItem>()
                        .Single(tab => Equals(tab.Tag, "Operations"));
                    var scaledOperations = (OperationsHub)main.FindName("Operations");
                    scaledOperations.OpenWindowsProblemAssistant("windows-slow");
                    main.UpdateLayout();
                    Capture(main, $"windows-assistant-dpi-{scale * 100:0}");
                    CheckUi(VisualElements(scaledOperations).OfType<WindowsProblemAssistant>()
                        .Single().FindName("ProblemSelector") is ComboBox selector &&
                        selector.IsEnabled && selector.ActualWidth > 0 &&
                        VisualElements(scaledOperations).OfType<Button>().All(button =>
                            !button.IsVisible || button.ActualHeight >= 24),
                        $"Problem assistant keeps its entry and actions usable at {scale * 100:0}% DPI");
                }
                VisualTreeHelper.SetRootDpi(main, new DpiScale(1, 1));
                foreach (var (width, height) in new[] { (1920, 1080), (2560, 1440), (3840, 2160) })
                    foreach (var scale in new[] { 1.0, 2.0 })
                    {
                        main.Width = width;
                        main.Height = height;
                        VisualTreeHelper.SetRootDpi(main, new DpiScale(scale, scale));
                        foreach (var expander in VisualElements(main).OfType<Expander>())
                            expander.IsExpanded = true;
                        main.UpdateLayout();
                        var visibleNav = VisualElements(main).OfType<Button>()
                            .Where(button => button.Tag is string &&
                                button.Visibility == Visibility.Visible).ToArray();
                        CheckUi(visibleNav.Length >= 19 &&
                            visibleNav.All(button => button.ActualWidth >= 120 &&
                                button.ActualHeight >= 30 &&
                                button.ActualWidth <= 212),
                            $"Navigation remains complete and bounded at {width}x{height} / {scale * 100:0}%");
                    }
                main.Width = 1440;
                main.Height = 960;
                VisualTreeHelper.SetRootDpi(main, new DpiScale(1, 1));
                main.UpdateLayout();
                pages.SelectedItem = pages.Items.Cast<TabItem>()
                    .Single(tab => Equals(tab.Tag, "CentralAdministration"));
                main.UpdateLayout();
                var central = (CentralAdministrationView)main.FindName("CentralAdministration");
                var discoveryButton = VisualElements(central).OfType<Button>()
                    .Single(button => button.Content?.ToString() == "Manager im Netzwerk suchen");
                CheckUi(discoveryButton.Focusable && discoveryButton.TabIndex == 1 &&
                    VisualElements(central).OfType<TextBox>().All(text =>
                        !text.IsVisible ||
                        !string.IsNullOrWhiteSpace(AutomationProperties.GetName(text)) ||
                        string.IsNullOrWhiteSpace(text.Text)),
                    "Central Administration defines explicit keyboard order and names visible user-entry fields");
                pages.SelectedItem = pages.Items.Cast<TabItem>()
                    .Single(tab => Equals(tab.Tag, "CentralAdministration"));
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Capture(main, "central-administration");
                var centralTexts = VisualElements(central).OfType<TextBlock>().Select(text => text.Text).ToArray();
                CheckUi(centralTexts.Contains("Zentralverwaltung") &&
                    centralTexts.Contains("Dieser Rechner ist mit keiner AETHER-Zentralverwaltung verbunden.") &&
                    VisualElements(central).OfType<Button>().Any(button =>
                        button.Content?.ToString() == "Manager im Netzwerk suchen") &&
                    VisualElements(central).OfType<Button>().Any(button =>
                        button.Content?.ToString() == "Verbindung prüfen"),
                    "Central Administration is directly discoverable with clear disconnected state, discovery and manual-check actions");
                CheckUi(VisualElements(central).OfType<PasswordBox>()
                    .Single(box => box.Name == "EnrollmentCode").Password.Length == 0 &&
                    VisualElements(central).OfType<Expander>().Any(expander =>
                        expander.Header?.ToString() == "? Hilfe"),
                    "Enrollment secret is empty and contextual help is separate from technical details");
                pages.SelectedItem = pages.Items.Cast<TabItem>().Single(tab => Equals(tab.Tag, "Operations"));
                var operations = (OperationsHub)main.FindName("Operations");
                operations.OpenWindowsProblemAssistant();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                CheckUi(pages.SelectedItem is TabItem page &&
                    Equals(page.Tag, "Operations") &&
                    operations.FindName("Tabs") is TabControl operationTabs &&
                    operationTabs.SelectedItem is TabItem operationTab &&
                    Equals(operationTab.Tag, "WindowsProblemAssistant"),
                    "Operations page and problem-assistant tab are selected together");
                Capture(main, "windows-slow-assistant");
                var assistant = VisualElements(operations).OfType<WindowsProblemAssistant>().Single();
                var startButton = (Button)assistant.FindName("StartButton");
                CheckUi(startButton.Content?.ToString() == "Windows jetzt untersuchen",
                    "Windows slow assistant labels its primary read-only diagnosis action");
                CheckUi(startButton.Visibility == Visibility.Visible &&
                    startButton.ActualWidth > 0 && startButton.ActualHeight >= 24,
                    "Windows slow assistant renders its primary read-only diagnosis action");
                CheckUi(startButton.Foreground is SolidColorBrush primaryForeground &&
                    RealizedBackground(startButton) is SolidColorBrush primaryBackground &&
                    Contrast(primaryForeground, primaryBackground) >= 4.5,
                    "Windows slow assistant primary action meets semantic text contrast on the realized button surface");
                CheckUi(VisualElements(assistant).OfType<Button>().All(button =>
                            button.Content?.ToString() is not "Windows-Komponenten reparieren"),
                    "Windows slow assistant does not expose an unjustified repair action");
                CheckUi(VisualElements(assistant).OfType<TextBlock>().Any(text =>
                            text.Text.Contains("keine Windows-Einstellungen verändert",
                                StringComparison.OrdinalIgnoreCase)),
                    "Windows slow assistant explains that initial diagnosis is read-only");
                var problemSelector = VisualElements(assistant).OfType<ComboBox>()
                    .Single(combo => combo.Name == "ProblemSelector");
                CheckUi(problemSelector.Items.Count == 7,
                    "Problem assistant exposes seven human problem categories");
                CheckUi(VisualElements(assistant).OfType<TextBlock>().Any(text =>
                        text.Text == "Windows ist langsam oder reagiert nicht richtig"),
                    "Problem assistant opens with the familiar slow-Windows workflow");
                CheckUi(problemSelector.Focusable && problemSelector.TabIndex == 1,
                    "Problem assistant exposes a keyboard-ordered problem entry point");
                foreach (var problem in new[] { "network", "application", "storage",
                             "windows-errors", "aether", "support" })
                {
                    operations.OpenWindowsProblemAssistant(problem);
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    CheckUi(problemSelector.SelectedItem is not null &&
                        VisualElements(assistant).OfType<TextBlock>().Any(text =>
                            text.Text is "Netzwerk funktioniert nicht" or
                                "Programm startet nicht oder hängt" or
                                "Speicherplatz ist knapp" or
                                "Windows meldet Fehler" or
                                "AETHER funktioniert nicht richtig" or
                                "System für Support analysieren"),
                        $"Problem assistant route {problem} opens a distinct human workflow");
                }
                operations.OpenWindowsProblemAssistant("windows-slow");
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var tabs = (TabControl)control.FindName("Modules");
                tabs.SelectedItem = tabs.Items.Cast<TabItem>().Single(tab => Equals(tab.Tag, "Einstellungen"));
                Capture(control, "control-center-settings");
                tabs.SelectedItem = tabs.Items.Cast<TabItem>().Single(tab => Equals(tab.Tag, "Wartung"));
                Capture(control, "control-center-admin");
                Capture(desktop, "desktop-settings");
                CheckUi(VisualElements(desktop).OfType<ComboBox>().Single(item => item.Name == "DisplayModeSelector").IsEnabled == false &&
                    VisualElements(desktop).OfType<TextBlock>().Any(item => item.Text == DesktopText.Get("Desktop.Settings.ModernDisplayMode")),
                    "Modern day/night preference is disabled with an explanation, not an ignored enabled input");
                Capture(sidebar, "xbar");
                Capture(gadget, "gadget");
                boot.Report("SYNTHETISCHE VORSCHAU / keine Hardwareabfrage", 65);
                Capture(boot, "boot");
                CheckUi(((FrameworkElement)boot.FindName("PerspectiveDecoration")).Visibility == Visibility.Collapsed &&
                    ((FrameworkElement)boot.FindName("Sweep")).Visibility == Visibility.Collapsed &&
                    boot.FindName("BootProgress") is ProgressBar progress &&
                    ReferenceEquals(progress.Background, app.Resources["ModernSelection"]) &&
                    progress.Template.FindName("PART_Track", progress) is Border track &&
                    ReferenceEquals(track.Background, app.Resources["ModernSelection"]),
                    "Modern boot hides the perspective grid and sweep and paints a neutral progress track");
                Capture(firstRun, "first-run");
                Capture(confirmation, "action-confirmation");
                CheckUi(!confirmation.Confirm.IsEnabled && confirmation.Consent.IsChecked != true,
                    "Synthetic action preview remains unapproved and executes nothing");
                Capture(restartDecision, "assistant-restart-decision");
                var restartButtons = VisualElements(restartDecision).OfType<Button>().ToArray();
                CheckUi(restartButtons.Select(button => button.Content?.ToString()).SequenceEqual(
                        ["Jetzt neu starten", "Später", "Assistent abschließen"]) &&
                    restartButtons.Single(button => button.IsDefault).Content?.ToString() == "Später" &&
                    restartButtons.Single(button => button.IsCancel).Content?.ToString() == "Später",
                    "Assistant restart decision has three explicit outcomes and a safe default/Escape action");
            }
            finally
            {
                main.Close(); control.Close(); desktop.Close(); sidebar.Close(); gadget.Close();
                boot.CloseAfterStartup(); firstRun.Close(); confirmation.Close(); restartDecision.Close();
            }

            void Capture(Window surface, string name)
            {
                surface.Show();
                ModernWindowAppearance.Apply(surface);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                surface.UpdateLayout();
                var elements = VisualElements(surface).ToArray();
                if (name == "control-center-admin")
                {
                    var heading = (TextBlock)control.FindName("CommandCatalogHeading");
                    foreach (var (textName, resource) in new[]
                    {
                        ("CommandCatalogHeading", "ModernTextPrimary"),
                        ("CommandCatalogNotice", "ModernTextPrimary"),
                        ("CommandDescription", "ModernTextPrimary"),
                        ("CommandWhenUseful", "ModernTextPrimary"),
                        ("ModeHint", "ModernTextSecondary"), ("OsCompat", "ModernTextSecondary"),
                        ("CommandRisk", "ModernWarning"), ("CommandImpact", "ModernWarning"),
                        ("CommandCaution", "ModernWarning"), ("Status", "ModernWarning")
                    })
                    {
                        var body = (TextBlock)control.FindName(textName);
                        var backdrop = RealizedBackground(body);
                        CheckUi(ReferenceEquals(body.Foreground, app.Resources[resource]) &&
                            body.Foreground is SolidColorBrush foreground && backdrop is SolidColorBrush background &&
                            Contrast(foreground, background) >= 4.5,
                            $"Modern {modeName} catalog text {textName} must use {resource} with >=4.5 contrast on its realized ancestor: " +
                            $"foreground={DescribeBrush(body.Foreground)}, background={DescribeBrush(backdrop)}, {DescribeVisual(body)}");
                    }
                    var catalog = (ListBox)control.FindName("CommandList");
                    var splitter = (GridSplitter)control.FindName("TerminalSplitter");
                    CheckUi(ReferenceEquals(heading.Foreground, app.Resources["ModernTextPrimary"]) &&
                        heading.FontFamily.Source == "Segoe UI",
                        $"Modern {modeName} actual maintenance catalog heading is neutral Segoe UI");
                    CheckUi(ReferenceEquals(catalog.Background, app.Resources["SceneBackdrop"]) &&
                        ReferenceEquals(catalog.Foreground, app.Resources["ModernTextPrimary"]) &&
                        ReferenceEquals(catalog.BorderBrush, app.Resources["ModernBorder"]) &&
                        ReferenceEquals(splitter.Background, app.Resources["ModernBorder"]),
                        $"Modern {modeName} actual command catalog background/text/border and terminal splitter are neutral");
                    var categories = VisualElements(catalog).OfType<TextBlock>()
                        .Where(text => Equals(text.Tag, "modern-catalog-category")).ToArray();
                    CheckUi(categories.Length > 0 && categories.All(text =>
                        ReferenceEquals(text.Foreground, app.Resources["ModernTextSecondary"])),
                        $"Modern {modeName} realized command catalog category labels use semantic secondary text");
                    var commandButtons = VisualElements(catalog).OfType<Button>().ToArray();
                    CheckUi(commandButtons.Length > 0 && commandButtons.All(button =>
                        ReferenceEquals(button.Foreground, app.Resources["ModernTextPrimary"]) &&
                        button.Template.FindName("Frame", button) is Border frame &&
                        ReferenceEquals(frame.Background, app.Resources["GlossButton"])),
                        $"Modern {modeName} actual command catalog buttons use neutral template frames and text");
                    var terminalHeading = (TextBlock)control.FindName("TerminalHeading");
                    var crt = (CheckBox)control.FindName("CrtEffects");
                    CheckUi(terminalHeading.Text == DesktopUiText.Get("Terminal.ModernHeading") &&
                        ReferenceEquals(terminalHeading.Foreground, app.Resources["ModernTextPrimary"]) &&
                        !crt.IsEnabled && crt.IsChecked == false && crt.Visibility == Visibility.Collapsed &&
                        ((Grid)control.FindName("TerminalDecorations")).Visibility == Visibility.Collapsed,
                        $"Modern {modeName} actual terminal has neutral title and no enabled CRT control or decorations");
                }
                var chartCanvases = elements.OfType<Canvas>().Where(item => Equals(item.Tag, "chart-canvas")).ToArray();
                var chartPanels = elements.OfType<Border>().Where(item => Equals(item.Tag, "chart-panel")).ToArray();
                if (name is "dashboard-details" or "xbar" or "gadget")
                    CheckUi(chartCanvases.Length > 0 && chartPanels.Length > 0,
                        $"Modern {modeName} {name} assertions inspect actual realized chart canvases and panels");
                foreach (var chart in chartCanvases)
                {
                    CheckUi(ReferenceEquals(chart.Background, app.Resources["SceneBackdrop"]),
                        $"Modern {modeName} {name} chart canvas paints the semantic scene background, " +
                        $"actual={DescribeBrush(chart.Background)}, {DescribeVisual(chart)}");
                    CheckUi(chart.Children.OfType<System.Windows.Shapes.Line>().All(line =>
                        ReferenceEquals(line.Stroke, app.Resources["ModernBorder"])) &&
                        chart.Children.OfType<System.Windows.Shapes.Polyline>().Where(line => line.Visibility == Visibility.Visible)
                            .All(line => ReferenceEquals(line.Stroke, app.Resources["ModernAccent"]) && line.StrokeThickness <= 2),
                        $"Modern {modeName} {name} actual chart gridlines and single traces use neutral border/accent without halo duplicates");
                }
                foreach (var panel in chartPanels)
                    CheckUi(ReferenceEquals(panel.Background, app.Resources["GlossPanel"]) &&
                        ReferenceEquals(panel.BorderBrush, app.Resources["ModernBorder"]),
                        $"Modern {modeName} {name} actual chart panel uses neutral surface/border, " +
                        $"background={DescribeBrush(panel.Background)}, border={DescribeBrush(panel.BorderBrush)}");
                CheckUi(elements.OfType<TextBlock>().Where(text => text.IsVisible).All(text =>
                    text.FontFamily.Source == "Segoe UI" && text.Text != "NEON WAVE / GLASS CONTROL"),
                    $"Modern {modeName} {name} visible authored headings/body use Segoe UI and omit the neon design tagline");
                CheckUi(elements.All(element => element.Effect is null &&
                    !FrameGlow.GetVisible(element) && !FrameGlow.GetEnabled(element) && !AetherNeonFrame.GetEnabled(element)),
                    $"Modern {modeName} {name} contains no neon glow effects");
                CheckUi(ReferenceEquals(surface.Foreground, app.Resources["ModernTextPrimary"]) &&
                    ReferenceEquals(surface.Background, app.Resources["WindowBackdrop"]),
                    $"Modern {modeName} {name} uses semantic window/text palette");
                foreach (var text in elements.OfType<TextBox>())
                {
                    var foregroundKey = text.IsEnabled ? "ModernTextPrimary" : "ModernTextDisabled";
                    var backgroundKey = text.IsEnabled ? "ModernInput" : "ModernDisabledBackground";
                    CheckUi(ReferenceEquals(text.Foreground, app.Resources[foregroundKey]) &&
                        ReferenceEquals(text.Background, app.Resources[backgroundKey]) &&
                        text.Foreground is SolidColorBrush foreground && text.Background is SolidColorBrush background &&
                        Contrast(foreground, background) >= 4.5,
                        $"Modern {modeName} {name} text inputs retain semantic contrast: " +
                        $"type={text.GetType().FullName}, name={text.Name}, enabled={text.IsEnabled}, visible={text.IsVisible}, " +
                        $"templatedParent={text.TemplatedParent?.GetType().FullName}, " +
                        $"foreground={DescribeBrush(text.Foreground)}, background={DescribeBrush(text.Background)}, " +
                        $"expected={foregroundKey}/{backgroundKey}");
                }
                if (outputDirectory is not null)
                {
                    var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(surface.ActualWidth)),
                        Math.Max(1, (int)Math.Ceiling(surface.ActualHeight)), 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(surface);
                    var path = Path.Combine(outputDirectory, $"windows-modern-{modeName}-{name}.png");
                    using var stream = File.Create(path);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap)); encoder.Save(stream);
                    Console.WriteLine($"SCREENSHOT: {path}");
                }
                surface.Hide();
            }
        }
    }

    private static IEnumerable<FrameworkElement> VisualElements(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is FrameworkElement element) yield return element;
            foreach (var descendant in VisualElements(child)) yield return descendant;
        }
    }
    private static string DescribeBrush(Brush brush) =>
        brush is SolidColorBrush solid ? $"{solid.Color} (opacity={solid.Opacity})" : brush?.ToString() ?? "<null>";

    private static Brush RealizedBackground(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            Brush? brush = parent switch
            {
                Panel panel => panel.Background,
                Border border => border.Background,
                Control control => control.Background,
                _ => null
            };
            if (brush is SolidColorBrush { Color.A: 255, Opacity: 1 }) return brush;
        }
        throw new InvalidOperationException("No opaque realized ancestor background for catalog text.");
    }

    private static string DescribeVisual(FrameworkElement element)
    {
        var parents = new List<string>();
        for (DependencyObject? parent = element; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            parents.Add(parent is FrameworkElement framework
                ? $"{framework.GetType().Name}(name={framework.Name},tag={framework.Tag},template={framework.TemplatedParent?.GetType().Name ?? "<none>"})"
                : parent.GetType().Name);
        return string.Join(" <- ", parents);
    }

    private static IEnumerable<Brush> DrawingBrushes(Drawing drawing)
    {
        if (drawing is DrawingGroup group)
            foreach (var child in group.Children)
                foreach (var brush in DrawingBrushes(child)) yield return brush;
        if (drawing is GeometryDrawing geometry)
        {
            if (geometry.Brush is not null) yield return geometry.Brush;
            if (geometry.Pen?.Brush is not null) yield return geometry.Pen.Brush;
        }
        if (drawing is GlyphRunDrawing glyph && glyph.ForegroundBrush is not null)
            yield return glyph.ForegroundBrush;
    }

        private static double Contrast(SolidColorBrush foreground, SolidColorBrush background)
        {
            static double Luminance(Color color)
            {
                static double Channel(byte value)
                {
                    var v = value / 255d;
                    return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
                }
                return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
            }
            var a = Luminance(foreground.Color);
            var b = Luminance(background.Color);
            return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }
}
