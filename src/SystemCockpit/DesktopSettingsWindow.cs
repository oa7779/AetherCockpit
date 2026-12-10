using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SystemCockpit.Services;

namespace SystemCockpit;

internal sealed class DesktopSettingsWindow : Window
{
    private sealed record Choice(string Id, string Name);

    internal DesktopSettingsWindow(CockpitModel model, Action<CockpitSettings> save, Action network)
    {
        Title = DesktopText.Get("Desktop.Settings.Title");
        Width = 680;
        Height = 760;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(12, 9, 32));
        Foreground = Brushes.White;
        WindowAppearance.Apply(this);
        var modern = SkinCatalog.IsModern;
        Brush Accent() => modern ? (Brush)FindResource("ModernAccent") : Brushes.Turquoise;
        var panel = new StackPanel { Margin = new Thickness(20) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(new TextBlock { Text = DesktopText.Get("Desktop.Settings.Header"), FontSize = 23, Foreground = Accent() });
        panel.Children.Add(new TextBlock { Text = DesktopText.Get("Desktop.Settings.Copyright"), Margin = new Thickness(0, 8, 0, 16) });
        var ast = new Button { Content = "AST / ARIA – lokale Integration und Widerruf", Margin = new Thickness(0, 0, 0, 12) };
        ast.Click += (_, _) => new AstIntegrationWindow { Owner = this }.ShowDialog();
        panel.Children.Add(ast);
        panel.Children.Add(new TextBlock { Text = DesktopText.Get("Desktop.Settings.Appearance"), Foreground = Accent() });

        var skin = new ComboBox
        {
            ItemsSource = SkinCatalog.All,
            DisplayMemberPath = nameof(SkinInfo.Display),
            SelectedValuePath = nameof(SkinInfo.Id),
            SelectedValue = SkinCatalog.CanonicalId(model.Settings.Skin),
            Margin = new Thickness(0, 6, 0, 6)
        };
        panel.Children.Add(new TextBlock { Text = DesktopText.Get("Desktop.Settings.Skin"), Margin = new Thickness(0, 8, 0, 2) });
        panel.Children.Add(skin);
        panel.Children.Add(new TextBlock
        {
            Text = DesktopText.Get("Skin.WindowsModernDescription"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var presence = new ComboBox
        {
            Name = "PresencePresetSelector",
            ItemsSource = new[]
            {
                new Choice("core", "AETHER Core"),
                new Choice("aether-9000", "AETHER-9000 · geometrische Präsenz")
            },
            DisplayMemberPath = nameof(Choice.Name),
            SelectedValuePath = nameof(Choice.Id),
            SelectedValue = model.Settings.AetherPresencePreset,
            Margin = new Thickness(0, 6, 0, 6)
        };
        panel.Children.Add(new TextBlock { Text = "AETHER presence", Margin = new Thickness(0, 8, 0, 2) });
        panel.Children.Add(presence);
        panel.Children.Add(new TextBlock
        {
            Text = "Vektorbasierte, theme-aware Statusvisualisierung. AETHER-9000 ist ein eigenständiges geometrisches Preset.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var language = new ComboBox
        {
            ItemsSource = new[]
            {
                new Choice("de", DesktopText.Get("Language.German"))
            },
            DisplayMemberPath = nameof(Choice.Name),
            SelectedValuePath = nameof(Choice.Id),
            SelectedValue = "de",
            IsEnabled = false,
            Margin = new Thickness(0, 0, 0, 6)
        };
        panel.Children.Add(new TextBlock { Text = DesktopText.Get("Desktop.Settings.Language"), Margin = new Thickness(0, 8, 0, 2) });
        panel.Children.Add(language);
        panel.Children.Add(new TextBlock
        {
            Text = DesktopUiText.Get("Language.ReleaseNotice"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        panel.Children.Add(new TextBlock
        {
            Text = DesktopText.Get("Desktop.Settings.RestartNote"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        var preferenceStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(preferenceStatus);
        var storingPreferences = false;
        void StorePreferences()
        {
            if (storingPreferences || !IsLoaded || skin.SelectedValue is not string skinId ||
                language.SelectedValue is not string languageId || presence.SelectedValue is not string presencePreset) return;
            storingPreferences = true;
            try
            {
                var next = model.Settings with
                {
                    Skin = SkinCatalog.CanonicalId(skinId),
                    Language = languageId,
                    AetherPresencePreset = presencePreset
                };
                if (next.Skin == model.Settings.Skin && next.Language == model.Settings.Language &&
                    next.AetherPresencePreset == model.Settings.AetherPresencePreset) return;
                var restartRequired = next.Skin != model.Settings.Skin || next.Language != model.Settings.Language;
                save(next);
                if (model.Settings != next)
                {
                    preferenceStatus.Text = DesktopText.Get("Desktop.Settings.SaveFailed");
                    skin.SelectedValue = model.Settings.Skin;
                    language.SelectedValue = model.Settings.Language;
                    presence.SelectedValue = model.Settings.AetherPresencePreset;
                    return;
                }
                preferenceStatus.Text = DesktopText.Get("Desktop.Settings.PreferenceSaved");
                if (restartRequired && DesktopRestart.Confirm(this))
                    DesktopRestart.RestartIfConfirmed(true, DesktopRestart.RestartApplication);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
            {
                preferenceStatus.Text = DesktopText.Get("Desktop.Settings.SaveFailed") + " " + ex.Message;
                skin.SelectedValue = model.Settings.Skin;
                language.SelectedValue = model.Settings.Language;
                presence.SelectedValue = model.Settings.AetherPresencePreset;
            }
            finally { storingPreferences = false; }
        }
        skin.SelectionChanged += (_, _) => StorePreferences();
        language.SelectionChanged += (_, _) => StorePreferences();
        presence.SelectionChanged += (_, _) => StorePreferences();

        panel.Children.Add(new TextBlock { Text = DesktopText.Get("Desktop.Settings.DisplayMode"), Foreground = Accent() });
        var mode = new ComboBox { Name = "DisplayModeSelector", IsEnabled = !modern, ItemsSource = new[]
        {
            new Choice("auto", DesktopText.Get("Desktop.Settings.Auto")),
            new Choice("day", DesktopText.Get("Desktop.Settings.Day")),
            new Choice("night", DesktopText.Get("Desktop.Settings.Night"))
        }, DisplayMemberPath = nameof(Choice.Name), SelectedValuePath = nameof(Choice.Id),
            SelectedValue = model.Settings.DisplayMode, Margin = new Thickness(0, 6, 0, 12) };
        mode.SelectionChanged += (_, _) =>
        {
            if (modern) return;
            if (mode.SelectedValue is string value) save(model.Settings with { DisplayMode = value });
        };
        panel.Children.Add(mode);
        if (modern) panel.Children.Add(new TextBlock
        {
            Text = DesktopText.Get("Desktop.Settings.ModernDisplayMode"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "OPTIONALE WINDOWS-DESIGNPAKETE",
            Foreground = Accent(),
            Margin = new Thickness(0, 12, 0, 4)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Separater Designmanager für ausdrücklich ausgewählte Desktopkomponenten. " +
                "Vorschau und Export ändern keine Windows-Einstellungen.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        });
        var designs = new Button
        {
            Content = "AETHER-Designpakete öffnen",
            Style = (Style)FindResource("NeonButton"),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 8)
        };
        designs.Click += (_, _) =>
        {
            Hide();
            try
            {
                new AetherDesignPackagesWindow { Owner = this }.ShowDialog();
            }
            finally
            {
                Show();
                Activate();
            }
        };
        panel.Children.Add(designs);

        void Toggle(string title, bool value, Func<CockpitSettings, bool, CockpitSettings> update)
        {
            var box = new CheckBox { Content = title, IsChecked = value, Margin = new Thickness(0, 5, 0, 5) };
            box.Click += (_, _) => save(update(model.Settings, box.IsChecked == true));
            panel.Children.Add(box);
        }
        void OpacityControl(string title, double value, Func<CockpitSettings, double, CockpitSettings> update)
        {
            panel.Children.Add(new TextBlock
            {
                Text = title + " / " + DesktopText.Get("Desktop.Settings.Opacity"),
                Margin = new Thickness(0, 12, 0, 2)
            });
            var slider = new Slider { Minimum = 0.2, Maximum = 1, Value = value, TickFrequency = 0.05 };
            var label = new TextBlock { Text = value.ToString("P0") };
            slider.ValueChanged += (_, e) => { label.Text = e.NewValue.ToString("P0"); save(update(model.Settings, e.NewValue)); };
            panel.Children.Add(slider);
            panel.Children.Add(label);
        }
        OpacityControl(DesktopText.Get("Desktop.Settings.MainWindow"), model.Settings.AppOpacity,
            (s, v) => s with { AppOpacity = v });
        OpacityControl(DesktopText.Get("Desktop.Settings.XBar"), model.Settings.SidebarOpacity,
            (s, v) => s with { SidebarOpacity = v });
        OpacityControl(DesktopText.Get("Desktop.Settings.Gadgets"), model.Settings.GadgetOpacity, (s, v) => s with
        {
            GadgetOpacity = v, GadgetLayouts = s.GadgetLayouts.Select(layout => layout with { Opacity = v }).ToList()
        });
        Toggle(DesktopText.Get("Desktop.Settings.GadgetsEnabled"), model.Settings.GadgetsEnabled,
            (s, v) => s with { GadgetsEnabled = v });
        panel.Children.Add(new TextBlock
        {
            Text = "LOKALE SPRACHAUSGABE",
            Foreground = Accent(), Margin = new Thickness(0, 15, 0, 3)
        });
        var localGermanSpeech = new CheckBox
        {
            Name = "LocalGermanSpeechOptIn",
            Content = "Antworten mit einer installierten deutschen Windows-Stimme vorlesen (Fallback)",
            IsChecked = model.Settings.LocalGermanSpeechEnabled,
            Margin = new Thickness(0, 5, 0, 5)
        };
        localGermanSpeech.Click += (_, _) =>
            save(model.Settings with { LocalGermanSpeechEnabled = localGermanSpeech.IsChecked == true });
        panel.Children.Add(localGermanSpeech);
        panel.Children.Add(new TextBlock
        {
            Text = "Standardmäßig aus. Vorlesen startet nur nach Klick auf „Antwort vorlesen“; Text bleibt lokal und wird nicht an einen Cloud-Dienst übertragen.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
        });
        panel.Children.Add(new TextBlock
        {
            Text = DesktopText.Get("Desktop.Settings.BackgroundDescription"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 4)
        });
        Toggle(DesktopText.Get("Desktop.Settings.BackgroundDiagnostics"), model.Settings.BackgroundDiagnosticsEnabled,
            (s, v) => s with { BackgroundDiagnosticsEnabled = v });
        Toggle("Guardian-Wächter (30-Sekunden-Intervall, pausiert bei Vollbild und hoher Last)",
            model.Settings.GuardianWatcherEnabled, (s, v) => s with
            {
                GuardianWatcherEnabled = v,
                GuardianAetherRuntimeRecoveryEnabled = v && s.GuardianAetherRuntimeRecoveryEnabled,
                GuardianAetherServerRecoveryEnabled = v && s.GuardianAetherServerRecoveryEnabled
            });
        Toggle("AETHER-eigene Phi-Runtime nach Lease-Prüfung automatisch wiederherstellen",
            model.Settings.GuardianAetherRuntimeRecoveryEnabled,
            (s, v) => s with { GuardianAetherRuntimeRecoveryEnabled = v });
        Toggle("AETHER-Manager-Verbindung kontrolliert neu aufbauen",
            model.Settings.GuardianAetherServerRecoveryEnabled,
            (s, v) => s with { GuardianAetherServerRecoveryEnabled = v });
        panel.Children.Add(new TextBlock
        {
            Text = "Datenträgerüberwachung",
            Foreground = Accent(), Margin = new Thickness(0, 15, 0, 3)
        });
        var storageMonitoring = new ComboBox { Margin = new Thickness(0, 0, 0, 4) };
        storageMonitoring.Items.Add(new KeyValuePair<string, string>("automatic", "Automatisch"));
        storageMonitoring.Items.Add(new KeyValuePair<string, string>("internal", "Nur interne Massenspeicher"));
        storageMonitoring.Items.Add(new KeyValuePair<string, string>("disabled", "Deaktiviert"));
        storageMonitoring.DisplayMemberPath = "Value";
        storageMonitoring.SelectedValuePath = "Key";
        storageMonitoring.SelectedValue = model.Settings.StorageMonitoringMode;
        storageMonitoring.SelectionChanged += (_, _) =>
        {
            if (storageMonitoring.SelectedValue is string mode && mode != model.Settings.StorageMonitoringMode)
                save(model.Settings with { StorageMonitoringMode = mode });
        };
        panel.Children.Add(storageMonitoring);
        panel.Children.Add(new TextBlock
        {
            Text = "Optische Laufwerke und ungeeignete Wechselmedien werden nur passiv inventarisiert. " +
                "Der allgemeine Sensor- und PerfDisk-Pollpfad fragt diese Geräte nicht aktiv ab.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
        });
        panel.Children.Add(new TextBlock
        {
            Text = DesktopText.Get("Desktop.Settings.WidgetParameters"),
            Foreground = Accent(), Margin = new Thickness(0, 15, 0, 5)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Bildschirmschoner-Leistung",
            Foreground = Accent(), Margin = new Thickness(0, 15, 0, 3)
        });
        var screensaverMode = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        screensaverMode.Items.Add(new KeyValuePair<string, string>("automatic", "Automatisch"));
        screensaverMode.Items.Add(new KeyValuePair<string, string>("saving", "Energiesparend"));
        screensaverMode.Items.Add(new KeyValuePair<string, string>("balanced", "Ausgewogen"));
        screensaverMode.Items.Add(new KeyValuePair<string, string>("fluid", "Flüssig"));
        screensaverMode.DisplayMemberPath = "Value";
        screensaverMode.SelectedValuePath = "Key";
        screensaverMode.SelectedValue = model.Settings.ScreensaverPerformanceMode;
        screensaverMode.SelectionChanged += (_, _) =>
        {
            if (screensaverMode.SelectedValue is string mode && mode != model.Settings.ScreensaverPerformanceMode)
                save(model.Settings with { ScreensaverPerformanceMode = mode });
        };
        panel.Children.Add(screensaverMode);
        Toggle("Bildrate im Bildschirmschoner anzeigen (Diagnose)", model.Settings.ScreensaverShowFps,
            (s, v) => s with { ScreensaverShowFps = v });
        Toggle("Bildschirmschoner-Leistungsdiagnose protokollieren", model.Settings.ScreensaverLogPerformance,
            (s, v) => s with { ScreensaverLogPerformance = v });
        Toggle("Mehrmonitorbetrieb verwenden", model.Settings.ScreensaverMultiMonitor,
            (s, v) => s with { ScreensaverMultiMonitor = v });
        Toggle("Live-Systemdaten im Vollbild anzeigen", model.Settings.ScreensaverLiveSystemData,
            (s, v) => s with { ScreensaverLiveSystemData = v });
        Toggle("Animationen reduzieren", model.Settings.ScreensaverReduceAnimations,
            (s, v) => s with { ScreensaverReduceAnimations = v });
        panel.Children.Add(new TextBlock
        {
            Text = "Leistungsmodus",
            Foreground = Accent(), Margin = new Thickness(0, 15, 0, 3)
        });
        var performanceMode = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        performanceMode.Items.Add(new KeyValuePair<string, string>("automatic", "Automatisch"));
        performanceMode.Items.Add(new KeyValuePair<string, string>("manual", "Nur manuell"));
        performanceMode.Items.Add(new KeyValuePair<string, string>("disabled", "Deaktiviert"));
        performanceMode.DisplayMemberPath = "Value";
        performanceMode.SelectedValuePath = "Key";
        performanceMode.SelectedValue = model.Settings.PerformanceMode;
        performanceMode.SelectionChanged += (_, _) =>
        {
            if (performanceMode.SelectedValue is string mode && mode != model.Settings.PerformanceMode)
                save(model.Settings with { PerformanceMode = mode });
        };
        panel.Children.Add(performanceMode);
        Toggle("Vollbildanwendungen erkennen", model.Settings.PerformanceFullscreenDetection,
            (s, v) => s with { PerformanceFullscreenDetection = v });
        Toggle("Lokale Phi-Runtime im Leerlauf pausieren", model.Settings.PerformancePauseLocalAi,
            (s, v) => s with { PerformancePauseLocalAi = v });
        Toggle("Guardian-Tiefenprüfungen pausieren", model.Settings.PerformancePauseGuardianDeep,
            (s, v) => s with { PerformancePauseGuardianDeep = v });
        Toggle("Server-Synchronisation reduzieren", model.Settings.PerformanceReduceServerSync,
            (s, v) => s with { PerformanceReduceServerSync = v });
        Toggle("Animationen reduzieren", model.Settings.PerformanceReduceAnimations,
            (s, v) => s with { PerformanceReduceAnimations = v });
        Toggle("Nach Spielende verzögert fortsetzen", model.Settings.PerformanceDelayedResume,
            (s, v) => s with { PerformanceDelayedResume = v });
        var performanceApps = new TextBox
        {
            Text = string.Join(Environment.NewLine, model.Settings.PerformanceApplications),
            AcceptsReturn = true, Height = 70, Margin = new Thickness(0, 5, 0, 5)
        };
        panel.Children.Add(new TextBlock { Text = "Eigene Anwendungs-/Prozessnamen, eine pro Zeile" });
        panel.Children.Add(performanceApps);
        var performanceExclusions = new TextBox
        {
            Text = string.Join(Environment.NewLine, model.Settings.PerformanceExclusions),
            AcceptsReturn = true, Height = 70, Margin = new Thickness(0, 5, 0, 5)
        };
        panel.Children.Add(new TextBlock { Text = "Ausschlussliste, eine pro Zeile" });
        panel.Children.Add(performanceExclusions);
        var savePerformanceLists = new Button
        {
            Content = "Leistungsmodus-Listen speichern", Style = (Style)FindResource("NeonButton"),
            Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 8)
        };
        savePerformanceLists.Click += (_, _) => save(model.Settings with
        {
            PerformanceApplications = Lines(performanceApps.Text),
            PerformanceExclusions = Lines(performanceExclusions.Text)
        });
        panel.Children.Add(savePerformanceLists);
        Toggle(DesktopText.Get("Desktop.Settings.Cpu"), model.Settings.SidebarWidgetCpu, (s, v) => s with { SidebarWidgetCpu = v });
        Toggle(DesktopText.Get("Desktop.Settings.Memory"), model.Settings.SidebarWidgetMemory, (s, v) => s with { SidebarWidgetMemory = v });
        Toggle(DesktopText.Get("Desktop.Settings.Gpu"), model.Settings.SidebarWidgetGpu, (s, v) => s with { SidebarWidgetGpu = v });
        Toggle(DesktopText.Get("Desktop.Settings.Temperatures"), model.Settings.SidebarWidgetTemperatures,
            (s, v) => s with { SidebarWidgetTemperatures = v });
        Toggle(DesktopText.Get("Desktop.Settings.Network"), model.Settings.SidebarWidgetNetwork,
            (s, v) => s with { SidebarWidgetNetwork = v });
        Toggle(DesktopText.Get("Desktop.Settings.Drives"), model.Settings.SidebarWidgetDrives,
            (s, v) => s with { SidebarWidgetDrives = v });
        Toggle("Guardian", model.Settings.SidebarWidgetGuardian,
            (s, v) => s with { SidebarWidgetGuardian = v });
        Toggle("Leistungsmodus", model.Settings.SidebarWidgetPerformance,
            (s, v) => s with { SidebarWidgetPerformance = v });
        panel.Children.Add(new TextBlock
        {
            Text = DesktopText.Get("Desktop.Settings.GadgetHelp"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 10)
        });
        var button = new Button
        {
            Content = DesktopText.Get("Desktop.Settings.NetworkButton"),
            Style = (Style)FindResource("NeonButton"),
            Padding = new Thickness(10)
        };
        button.Click += (_, _) => network();
        panel.Children.Add(button);
        panel.Children.Add(new TextBlock
        {
            Text = DesktopText.Get("Desktop.Settings.ChangesSaved"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 10)
        });
    }

    private static List<string> Lines(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(128).ToList();
}
