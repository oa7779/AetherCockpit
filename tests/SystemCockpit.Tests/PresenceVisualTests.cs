using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SystemCockpit;
using SystemCockpit.Controls;
using SystemCockpit.Services;

internal static class PresenceVisualTests
{
    internal static int Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var assertions = 0;
        var measurements = new List<object>();
        Check(AetherPresence.SpeechLevel(false, false, 0, true, 0) == 0 &&
            AetherPresence.SpeechLevel(true, true, .6, true, 0) == .6 &&
            AetherPresence.SpeechLevel(true, false, 0, false, 0) == .15 &&
            AetherPresence.SpeechLevel(true, false, 0, true, Math.PI / 6) >
                AetherPresence.SpeechLevel(true, false, 0, true, -Math.PI / 6),
            "Speech animation must use measured audio when available and a bounded playback-state pulse otherwise.");
        var actionsModel = new CockpitModel
        {
            Settings = new CockpitSettings { LocalGermanSpeechEnabled = true }
        };
        actionsModel.HasVisibleAnswer = true;
        Check(actionsModel.CanReadAnswer && !actionsModel.CanStopSpeech,
            "Presence must enable reading only when a visible answer and local voice are available.");
        actionsModel.SpeechBusy = true;
        Check(!actionsModel.CanReadAnswer && actionsModel.CanStopSpeech,
            "Presence must switch from read to stop while local speech is active or starting.");
        actionsModel.SpeechBusy = false;
        actionsModel.Settings = actionsModel.Settings with { LocalGermanSpeechEnabled = false };
        Check(!actionsModel.CanReadAnswer && !actionsModel.CanStopSpeech,
            "Presence must disable speech actions when local voice is disabled.");
        var sizes = new[] { (1280, 720), (1366, 768), (1600, 900), (1920, 1080), (2560, 1440), (3840, 2160) };
        foreach (var (pixelsWide, pixelsHigh) in sizes)
        foreach (var dpi in new[] { 1d, 1.25, 1.5, 2d })
        {
            var width = pixelsWide / dpi;
            var height = pixelsHigh / dpi;
            if (width < 1060 || height < 680) continue;
            foreach (var (skin, light) in pixelsWide == 3840
                ? dpi == 1d
                    ? new[] { ("retro-neon", (bool?)null), ("vista-aero", (bool?)null),
                        ("candy-gloss", (bool?)null), ("windows-modern", (bool?)true),
                        ("windows-modern", (bool?)false) }
                    : new[] { ("retro-neon", (bool?)null), ("windows-modern", (bool?)true),
                        ("windows-modern", (bool?)false) }
                : new[] { ("retro-neon", (bool?)null) })
            {
                SkinCatalog.Apply(Application.Current, skin, light);
                var settings = new CockpitSettings { Skin = skin, Language = "de", AetherPresencePreset = "aether-9000" };
                var window = new MainWindow(settings)
                {
                    Width = width, Height = height, WindowStyle = WindowStyle.None,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -10000, Top = -10000, ShowInTaskbar = false, ShowActivated = false
                };
                AetherNeonFrame.SetReducedMotion(window, true);
                try
                {
                    VisualTreeHelper.SetRootDpi(window, new DpiScale(dpi, dpi));
                    window.Show();
                    Pump(window);
                    foreach (var owner in Descendants(window).OfType<FrameworkElement>()
                        .Where(element => element.IsVisible && AetherNeonFrame.GetEnabled(element)))
                    {
                        var layer = AdornerLayer.GetAdornerLayer(owner);
                        var adorner = layer?.GetAdorners(owner)?.OfType<AetherNeonFrame.NeonAdorner>().SingleOrDefault();
                        Check(adorner is not null, $"{pixelsWide}x{pixelsHigh}/{dpi}: missing neon frame");
                        var ownerBounds = Bounds(owner, window);
                        var frameBounds = Bounds(adorner!, window);
                        Check(Math.Abs(ownerBounds.Left - frameBounds.Left) < 1 &&
                            Math.Abs(ownerBounds.Top - frameBounds.Top) < 1 &&
                            Math.Abs(ownerBounds.Width - frameBounds.Width) < 1 &&
                            Math.Abs(ownerBounds.Height - frameBounds.Height) < 1,
                            $"{pixelsWide}x{pixelsHigh}/{dpi}: neon frame is misaligned for {owner.GetType().Name} '{owner.Name}': {ownerBounds} vs {frameBounds}");
                    }
                    Layout();
                    var pages = (TabControl)window.FindName("Pages");
                    var panel = (Border)window.FindName("PresencePanel");
                    var mini = (Button)window.FindName("CompactPresenceButton");
                    var lens = (AetherPresence)window.FindName("PresenceLens");
                    var full = width >= 1600;
                    var side = width >= 1380;
                    Check((panel.Visibility == Visibility.Visible) == side &&
                        (mini.Visibility == Visibility.Visible) != side,
                        $"{pixelsWide}x{pixelsHigh}/{dpi}: wrong responsive presence mode");
                    Check(pages.ActualWidth >= 500 && pages.ActualHeight >= 180,
                        $"{pixelsWide}x{pixelsHigh}/{dpi}: main content too small");
                    if (side)
                    {
                        var mainBounds = Bounds(pages, window);
                        var panelBounds = Bounds(panel, window);
                        Check(mainBounds.Right <= panelBounds.Left + .5 &&
                            panelBounds.Right <= window.ActualWidth + .5,
                            $"{pixelsWide}x{pixelsHigh}/{dpi}: presence overlaps content");
                        Check(lens.ActualWidth >= (pixelsWide == 3840 ? 300 : full ? 180 : 90) &&
                            ((Button)window.FindName("PresenceLensButton")).Focusable,
                            $"{pixelsWide}x{pixelsHigh}/{dpi}: lens is too small or not keyboard accessible");
                    }
                    else Check(mini.IsVisible && mini.Focusable && mini.ActualWidth > 35,
                        $"{pixelsWide}x{pixelsHigh}/{dpi}: compact navigation is not usable");

                    var board = (HardwareBoardView)window.FindName("HardwareBoard");
                    pages.SelectedItem = pages.Items.Cast<TabItem>().Single(item => Equals(item.Tag, "Mainboard"));
                    board.Apply(HardwareBoardTests.IllustrationExample);
                    Layout();
                    var canvas = (Canvas)board.FindName("BoardCanvas");
                    var rim = canvas.Children.OfType<System.Windows.Shapes.Polyline>()
                        .Single(item => Equals(item.Tag, "board-neon-rim"));
                    if (!SkinCatalog.IsModern)
                    {
                        var bloom = canvas.Children.OfType<Image>().Single(item => Equals(item.Tag, "board-neon-bloom"));
                        Check(bloom.Opacity <= .25 &&
                            canvas.Children.OfType<System.Windows.Shapes.Polyline>()
                                .Where(item => Equals(item.Tag, "neon-halo:board-neon-rim"))
                                .All(item => item.Opacity <= .12),
                            $"{pixelsWide}x{pixelsHigh}/{dpi}: product board glow is too intense");
                    }
                    var boardBounds = Bounds(canvas, board);
                    Check(rim.Points.Count >= 4 && boardBounds.Width >= 900,
                        $"{pixelsWide}x{pixelsHigh}/{dpi}: shared board is too small for readable zoom");
                    if (pixelsWide == 3840)
                    {
                        Check(full && lens.ActualWidth >= 300 && boardBounds.Width >= 1200,
                            $"4K/{dpi}: full presence and board are not productively sized");
                        Check(((StackPanel)window.FindName("NavigationGroups")).ActualWidth >= 120,
                            $"4K/{dpi}: navigation is too narrow");
                    }
                    var suffix = $"{pixelsWide}x{pixelsHigh}-dpi{dpi * 100:0}-{skin}" +
                        (light is null ? "" : light.Value ? "-light" : "-dark");
                    Capture((Visual)window.Content, Path.Combine(directory, "board-" + suffix + ".png"), pixelsWide, pixelsHigh, dpi);

                    var button = (Button)window.FindName(side ? "PresenceLensButton" : "CompactPresenceButton");
                    var tooltip = button.ToolTip?.ToString() ?? "";
                    Check(button.IsTabStop && button.Focusable &&
                        tooltip.Contains("Lokale AETHER-KI", StringComparison.Ordinal) &&
                        tooltip.Contains("Klicken, um mit AETHER zu interagieren.", StringComparison.Ordinal),
                        $"{suffix}: Presence entry is not keyboard- or tooltip-accessible");
                    var menu = button.ContextMenu;
                    var menuLabels = menu?.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).ToArray() ?? [];
                    Check(new[] { "Nemotron starten", "Nemotron stoppen", "Aktuelle Antwort vorlesen",
                            "Sprachausgabe stoppen", "Modellstatus", "Lokale KI-Einstellungen",
                            "Presence-Einstellungen" }
                        .All(label => menuLabels.Contains(label, StringComparer.Ordinal)),
                        $"{suffix}: Presence context menu is missing a required action");
                    if (menu is not null)
                    {
                        menu.PlacementTarget = button;
                        menu.IsOpen = true;
                        Layout();
                        var readAnswer = menu.Items.OfType<MenuItem>()
                            .Single(item => Equals(item.Header, "Aktuelle Antwort vorlesen"));
                        var stopSpeech = menu.Items.OfType<MenuItem>()
                            .Single(item => Equals(item.Header, "Sprachausgabe stoppen"));
                        Check(!readAnswer.IsEnabled && !stopSpeech.IsEnabled,
                            $"{suffix}: speech context actions must start disabled without a visible answer or active playback");
                        menu.IsOpen = false;
                        window.Model.Settings = window.Model.Settings with { LocalGermanSpeechEnabled = true };
                        window.Model.HasVisibleAnswer = true;
                        menu.IsOpen = true;
                        Layout();
                        Check(readAnswer.IsEnabled && !stopSpeech.IsEnabled,
                            $"{suffix}: context menu did not enable reading for an available answer");
                        window.Model.SpeechBusy = true;
                        Layout();
                        Check(!readAnswer.IsEnabled && stopSpeech.IsEnabled,
                            $"{suffix}: context menu did not switch to the stop action during speech");
                        window.Model.SpeechBusy = false;
                        menu.IsOpen = false;
                        window.Model.HasVisibleAnswer = false;
                        window.Model.Settings = window.Model.Settings with { LocalGermanSpeechEnabled = false };
                    }
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Layout();
                    Check(pages.SelectedItem is TabItem { Tag: "IntelligenceFabric" },
                        $"{suffix}: presence did not navigate to Intelligence");
                    var intelligence = (IntelligenceFabricView)window.FindName("IntelligenceFabric");
                    var question = (TextBox)intelligence.FindName("Question");
                    Check(question.Focusable && question.IsFocused,
                        $"{suffix}: selecting Presence did not focus the AETHER question field");
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Layout();
                    Check(question.IsFocused,
                        $"{suffix}: activating the already-open Presence did not return focus to the question field");
                    window.Model.PresenceState = AetherPresenceState.Fallback;
                    Check(window.Model.PresenceStatus == "SICHERE AETHER-ANTWORT",
                        $"{suffix}: fallback status is not explicit");
                    window.Model.SpeechPlaying = true;
                    window.Model.SpeechMeterAvailable = true;
                    window.Model.SpeechAudioLevel = .6;
                    Layout();
                    Check(window.Model.PresenceStatus == "AETHER SPRICHT · SPRACHAUSGABE",
                        $"{suffix}: speech state is not visible");
                    Check(window.Model.SpeechStatus == "Windows · lokale deutsche Stimme · Wiedergabe läuft",
                        $"{suffix}: active Windows speech provider is not identified accurately");
                    Capture((Visual)window.Content, Path.Combine(directory, "presence-" + suffix + ".png"), pixelsWide, pixelsHigh, dpi);
                    window.Model.SpeechPlaying = false;
                    Check(window.Model.PresenceStatus == "SICHERE AETHER-ANTWORT",
                        $"{suffix}: speech stop lost the previous state");
                    var presenceStates = new[]
                    {
                        (AetherPresenceState.Deterministic, "SICHERE LOKALE ANALYSE"),
                        (AetherPresenceState.NemotronLoading, "NEMOTRON WIRD GELADEN"),
                        (AetherPresenceState.NemotronReady, "NEMOTRON BEREIT"),
                        (AetherPresenceState.Analyzing, "ANALYSE"),
                        (AetherPresenceState.NemotronChecking, "SEMANTIK WIRD GEPRÜFT"),
                        (AetherPresenceState.SemanticAccepted, "SEMANTIK AKZEPTIERT"),
                        (AetherPresenceState.Fallback, "SICHERE AETHER-ANTWORT"),
                        (AetherPresenceState.Stopping, "NEMOTRON WIRD BEENDET"),
                        (AetherPresenceState.NemotronError, "MODELLFEHLER")
                    };
                    foreach (var (state, expected) in presenceStates)
                    {
                        window.Model.PresenceState = state;
                        Check(window.Model.PresenceStatus == expected,
                            $"{suffix}: runtime state {state} is not exposed as {expected}");
                    }
                    window.Model.PresenceState = AetherPresenceState.Deterministic;
                    var originalTheme = PresenceDigest(lens);
                    SkinCatalog.Apply(Application.Current, skin == "retro-neon" ? "vista-aero" : "retro-neon", light);
                    Layout();
                    var switchedTheme = PresenceDigest(lens);
                    SkinCatalog.Apply(Application.Current, skin, light);
                    Layout();
                    Check(originalTheme != switchedTheme && PresenceDigest(lens) == originalTheme,
                        $"{suffix}: Presence did not follow and restore the active theme at runtime");
                    measurements.Add(new { pixelsWide, pixelsHigh, dpi, skin, light, width, height,
                        mainWidth = pages.ActualWidth, mainHeight = pages.ActualHeight,
                        presenceWidth = panel.ActualWidth, boardWidth = boardBounds.Width, full,
                        actualWindowWidth = window.ActualWidth, actualWindowHeight = window.ActualHeight });

                    void Layout()
                    {
                        Pump(window);
                        var root = (FrameworkElement)window.Content;
                        root.Measure(new Size(width, height));
                        root.Arrange(new Rect(0, 0, width, height));
                        var layoutScale = root.LayoutTransform is ScaleTransform transform ? transform.ScaleX : 1;
                        Check(Math.Abs(root.ActualWidth - (width - root.Margin.Left - root.Margin.Right) / layoutScale) < 1 &&
                            Math.Abs(root.ActualHeight - (height - root.Margin.Top - root.Margin.Bottom) / layoutScale) < 1,
                            $"Synthetic root size {pixelsWide}x{pixelsHigh}/{dpi} was not realized: {root.ActualWidth}x{root.ActualHeight}; window {window.ActualWidth}x{window.ActualHeight}.");
                    }
                }
                finally { window.Close(); Pump(window); }
            }
        }
        File.WriteAllText(Path.Combine(directory, "measurements.json"), JsonSerializer.Serialize(measurements,
            new JsonSerializerOptions { WriteIndented = true }));
        return assertions;

        void Check(bool value, string message)
        {
            assertions++;
            if (!value) throw new InvalidOperationException(message);
        }
    }

    private static Rect Bounds(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private static string PresenceDigest(AetherPresence presence)
    {
        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(presence.ActualWidth)),
            Math.Max(1, (int)Math.Ceiling(presence.ActualHeight)),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(presence);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void Pump(FrameworkElement element)
    {
        element.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        element.UpdateLayout();
    }

    private static void Capture(Visual visual, string path, int width, int height, double dpi)
    {
        var bitmap = new RenderTargetBitmap(width, height, dpi * 96, dpi * 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }
}
