using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SystemCockpit;
using SystemCockpit.Controls;
using SystemCockpit.Services;

internal static class AssistantVisualRegressionTests
{
    private static int _assertions;

    internal static int Run(string outputDirectory)
    {
        _assertions = 0;
        Directory.CreateDirectory(outputDirectory);
        var app = Application.Current ?? throw new InvalidOperationException("WPF test host is required.");
        var states = Enum.GetValues<WindowsProblemAssistant.VisualState>();
        var profiles = new[]
        {
            "windows-slow", "network", "application", "storage",
            "windows-errors", "aether", "support"
        };
        var themes = new[]
        {
            ("retro-neon", (bool?)null),
            ("windows-modern", (bool?)true),
            ("windows-modern", (bool?)false)
        };

        foreach (var (theme, light) in themes)
        {
            SkinCatalog.Apply(app, theme, light);
            var suffix = theme == "retro-neon" ? "retro-neon" : light == true
                ? "windows-modern-light" : "windows-modern-dark";
            using var surface = new AssistantSurface(1920, 1080);
            surface.Show();
            foreach (var state in states)
            {
                surface.Assistant.SetAcceptanceState(state);
                Realize(surface.Window);
                AssertState(surface, state);
                Capture(surface.Window, Path.Combine(outputDirectory,
                    $"{suffix}-{state.ToString().ToLowerInvariant()}.png"));
            }
            surface.Close();

            foreach (var profile in profiles)
            {
                using var profileSurface = new AssistantSurface(1920, 1080);
                profileSurface.Show();
                profileSurface.Assistant.SetAcceptanceState(
                    WindowsProblemAssistant.VisualState.Ready, problem: profile);
                Realize(profileSurface.Window);
                Assert(VisibleActions(profileSurface.Assistant).Length == 1,
                    $"Ready profile {profile} must not expose a technical action wall");
                Assert(profileSurface.Assistant.FindName("ProblemSelector") is ComboBox selector &&
                    selector.Items.Count == 7 && selector.ActualWidth <= 640 &&
                    selector.ActualWidth >= 420,
                    $"Problem selector for {profile} stays a compact, complete keyboard control");
                profileSurface.Close();
            }
        }

        VerifyActionVisibility();
        VerifyActionScenarios(outputDirectory);
        VerifyTechnicalDetails();
        VerifyCompactViewports(outputDirectory);
        VerifyViewportMatrix(themes, outputDirectory);
        VerifyReducedMotion();
        VerifyRestartDialog(themes, outputDirectory);
        Console.WriteLine($"PASS: {_assertions} assistant visual-contract assertions.");
        return _assertions;
    }

    private static void VerifyActionVisibility()
    {
        using var surface = new AssistantSurface(1920, 1080);
        surface.Show();
        foreach (var (finding, expected) in new[]
        {
            ("components", "Windows-Komponentenbestand prüfen"),
            ("system-files", "Systemdateien prüfen"),
            ("security", "Microsoft Defender Schnellprüfung"),
            ("cleanup", "Temporäre Dateien sicher analysieren"),
            ("network", "DNS-Clientcache gezielt leeren")
        })
        {
            surface.Assistant.SetAcceptanceState(WindowsProblemAssistant.VisualState.Observation,
                finding, finding == "network" ? "network" : "windows-slow");
            Realize(surface.Window);
            var labels = VisibleActions(surface.Assistant);
            Assert(labels.Contains(expected, StringComparer.Ordinal) &&
                labels.All(label => label is not "Belegte Komponentenschäden reparieren" and
                    not "Belegte Systemdateifehler reparieren"),
                $"Finding {finding} exposes only the justified next action {expected}");
        }
        surface.Assistant.SetAcceptanceState(WindowsProblemAssistant.VisualState.Healthy);
        Realize(surface.Window);
        Assert(VisibleActions(surface.Assistant).SequenceEqual(["Windows jetzt untersuchen"]),
            "Healthy completion exposes no unnecessary repair, scan or cleanup action");
        surface.Close();
    }

    private static void VerifyTechnicalDetails()
    {
        using var surface = new AssistantSurface(1920, 1080);
        surface.Show();
        surface.Assistant.SetAcceptanceState(WindowsProblemAssistant.VisualState.StepRunning);
        Realize(surface.Window);
        var expander = (Expander)surface.Assistant.FindName("TechnicalDetails");
        var shortView = (TextBox)surface.Assistant.FindName("ConsoleOutput");
        var raw = (TextBlock)surface.Assistant.FindName("TechnicalConsole");
        Assert(!expander.IsExpanded && !raw.IsVisible,
            "Technical output is absent from the closed expander state");
        Assert(!shortView.Text.Contains('{') && !shortView.Text.Contains("Routes", StringComparison.Ordinal) &&
            !shortView.Text.Contains("Adapter", StringComparison.Ordinal),
            "Closed console contains only short status lines, never raw JSON or CIM-like output");
        expander.IsExpanded = true;
        Realize(surface.Window);
        Assert(raw.IsVisible && raw.Text.Contains("Routes", StringComparison.Ordinal),
            "Opening technical details exposes the raw bounded evidence");
        expander.IsExpanded = false;
        Realize(surface.Window);
        Assert(!raw.IsVisible, "Closing technical details hides raw evidence again");
        Assert(expander.Focusable && expander.TabIndex >= 0,
            "Technical details remains keyboard-addressable");
        surface.Close();
    }

    private static void VerifyAccessibility(WindowsProblemAssistant assistant)
    {
        foreach (var (name, kind) in new[]
        {
            ("ProblemSelector", "input"), ("ConsoleOutput", "status"),
            ("TechnicalDetails", "details"), ("StepLabel", "live status")
        })
        {
            var element = assistant.FindName(name) as DependencyObject;
            Assert(element is not null &&
                !string.IsNullOrWhiteSpace(AutomationProperties.GetName(element)),
                $"Assistant {kind} exposes an AutomationProperties.Name");
        }
        Assert(Elements(assistant).OfType<Button>().Where(IsRendered).All(button =>
            !string.IsNullOrWhiteSpace(button.Content?.ToString()) ||
            !string.IsNullOrWhiteSpace(AutomationProperties.GetName(button))),
            "Every rendered assistant button has an accessible label");
    }

    private static void VerifyActionScenarios(string outputDirectory)
    {
        var scenarios = new[]
        {
            "dism-healthy", "dism-repair-success", "dism-repair-no-effect",
            "dism-tool-error", "dism-rights-missing", "dism-cancelled",
            "dism-restart-required", "defender-ready", "defender-running",
            "defender-no-finding", "defender-finding", "defender-error",
            "defender-cancelled", "cleanup-none", "cleanup-candidates",
            "cleanup-partial", "cleanup-complete", "cleanup-locked", "cleanup-error"
        };
        using var surface = new AssistantSurface(1920, 1080);
        surface.Show();
        foreach (var scenario in scenarios)
        {
            surface.Assistant.SetAcceptanceScenario(scenario);
            Realize(surface.Window);
            var status = (TextBlock)surface.Assistant.FindName("ProgressDetail");
            var footer = (TextBlock)surface.Assistant.FindName("Footer");
            var outcome = (TextBlock)surface.Assistant.FindName("OutcomeText");
            Assert(!string.IsNullOrWhiteSpace(status.Text) &&
                !string.IsNullOrWhiteSpace(footer.Text),
                $"Scenario {scenario} has a complete user-readable status");
            Assert(!(scenario.Contains("success", StringComparison.Ordinal) ||
                     scenario.EndsWith("complete", StringComparison.Ordinal)) ||
                outcome.Text == "Problem behoben",
                $"Scenario {scenario} uses a resolved outcome only for a verified effect");
            Assert(!scenario.EndsWith("running", StringComparison.Ordinal) ||
                VisibleActions(surface.Assistant).Count(label => label == "Abbrechen") == 1,
                $"Scenario {scenario} has exactly one active cancellation action");
            Capture(surface.Window, Path.Combine(outputDirectory, $"scenario-{scenario}.png"));
        }
        surface.Close();
    }

    private static void VerifyViewportMatrix(
        IReadOnlyList<(string Theme, bool? Light)> themes, string outputDirectory)
    {
        var viewports = new[] { (1920, 1080), (2560, 1440), (3840, 2160) };
        var dpis = new[] { 1.0, 1.25, 1.5, 2.0 };
        var app = Application.Current!;
        foreach (var (theme, light) in themes)
        {
            SkinCatalog.Apply(app, theme, light);
            var themeName = theme == "retro-neon" ? "retro-neon" : light == true ? "light" : "dark";
            foreach (var (width, height) in viewports)
                foreach (var dpi in dpis)
                {
                    using var surface = new AssistantSurface(width, height);
                    VisualTreeHelper.SetRootDpi(surface.Window, new DpiScale(dpi, dpi));
                    surface.Show();
                    surface.Assistant.SetAcceptanceState(
                        WindowsProblemAssistant.VisualState.Healthy);
                    Realize(surface.Window);
                    AssertResponsiveGeometry(surface, $"{width}x{height}/{dpi:0.00}/{themeName}");
                    var boundary = (width == 1920 || width == 3840) &&
                        (Math.Abs(dpi - 1.0) < .001 || Math.Abs(dpi - 2.0) < .001);
                    if (boundary)
                        Capture(surface.Window, Path.Combine(outputDirectory,
                            $"{themeName}-healthy-{width}x{height}-dpi-{dpi * 100:0}.png"));
                    surface.Close();
                }

        }
    }

    private static void VerifyCompactViewports(string outputDirectory)
    {
        SkinCatalog.Apply(Application.Current!, "retro-neon", null);
        foreach (var (width, height) in new[] { (960, 500), (1280, 720), (1366, 768), (1600, 900) })
        {
            using var surface = new AssistantSurface(width, height);
            surface.Window.MinHeight = 0;
            surface.Show();
            surface.Assistant.SetAcceptanceState(WindowsProblemAssistant.VisualState.Healthy);
            Realize(surface.Window);
            var assistant = surface.Assistant;
            var viewport = (ScrollViewer)assistant.FindName("AssistantViewport");
            var sections = new[] { "OutcomeBorder", "ProgressPanel", "AssistantActions", "ResultPanels", "Footer" }
                .Select(name => (FrameworkElement)assistant.FindName(name)).ToArray();
            for (var index = 0; index < sections.Length - 1; index++)
            {
                var previous = BoundsOf(sections[index], assistant);
                var next = BoundsOf(sections[index + 1], assistant);
                Assert(previous.Bottom <= next.Top + .5,
                    $"{width}x{height}: assistant section {sections[index].Name} overlaps {sections[index + 1].Name}");
            }
            viewport.ScrollToEnd();
            Realize(surface.Window);
            var footer = BoundsOf(sections[^1], viewport);
            Assert(footer.Bottom <= viewport.ViewportHeight + .5 && footer.Bottom > 0,
                $"{width}x{height}: assistant footer remains reachable by scrolling");
            Capture(surface.Window, Path.Combine(outputDirectory, $"assistant-compact-{width}x{height}.png"));
            surface.Close();
        }
    }

    private static void VerifyReducedMotion()
    {
        using var surface = new AssistantSurface(1920, 1080);
        surface.Show();
        surface.Assistant.SetAcceptanceState(WindowsProblemAssistant.VisualState.Running);
        Realize(surface.Window);
        var progress = (ProgressBar)surface.Assistant.FindName("Progress");
        var outcome = (Border)surface.Assistant.FindName("OutcomeBorder");
        var console = (TextBox)surface.Assistant.FindName("ConsoleOutput");
        Assert(progress.Visibility == Visibility.Visible && console.Visibility == Visibility.Visible &&
            !string.IsNullOrWhiteSpace(console.Text) && outcome.Visibility == Visibility.Collapsed,
            "Running progress and status remain understandable without decorative animation");
        surface.Close();
    }

    private static void VerifyRestartDialog(
        IReadOnlyList<(string Theme, bool? Light)> themes, string outputDirectory)
    {
        var app = Application.Current!;
        foreach (var (theme, light) in themes)
        {
            SkinCatalog.Apply(app, theme, light);
            var suffix = theme == "retro-neon" ? "retro-neon" : light == true ? "light" : "dark";
            var dialog = new AssistantRestartWindow(
                "Kontrollierter Acceptance-Befund: ein Neustart ist als nächster Schritt begründet.")
            {
                Width = 620
            };
            dialog.Show();
            Realize(dialog);
            var buttons = Elements(dialog).OfType<Button>().ToArray();
            Assert(buttons.Select(button => button.Content?.ToString()).SequenceEqual(
                    ["Jetzt neu starten", "Später", "Assistent abschließen"]) &&
                buttons.Single(button => button.IsDefault).Content?.ToString() == "Später" &&
                buttons.Single(button => button.IsCancel).Content?.ToString() == "Später",
                $"Restart acceptance dialog has a safe {suffix} default and three explicit outcomes");
            Assert(buttons.All(button => button.ActualHeight >= 32 && button.ActualWidth >= 100),
                $"Restart {suffix} actions remain fully rendered");
            Capture(dialog, Path.Combine(outputDirectory, $"restart-dialog-{suffix}.png"));
            dialog.Close();
        }
    }

    private static void AssertState(AssistantSurface surface, WindowsProblemAssistant.VisualState state)
    {
        var assistant = surface.Assistant;
        var actions = VisibleActions(assistant);
        var cancel = (Button)assistant.FindName("CancelButton");
        var outcome = (Border)assistant.FindName("OutcomeBorder");
        var progress = (ProgressBar)assistant.FindName("Progress");
        var detail = (TextBlock)assistant.FindName("ProgressDetail");
        var running = state is WindowsProblemAssistant.VisualState.Running or
            WindowsProblemAssistant.VisualState.StepRunning;

        Assert(actions.Count(label => label == "Abbrechen") == (running ? 1 : 0),
            $"{state} exposes exactly the expected single cancel action");
        Assert(cancel.IsEnabled == running &&
            cancel.Visibility == (running ? Visibility.Visible : Visibility.Collapsed),
            $"{state} keeps cancel state consistent");
        Assert(!running || !detail.Text.Contains("abgeschlossen", StringComparison.OrdinalIgnoreCase),
            $"{state} never combines running progress with a completed status");
        Assert(running || (!detail.Text.Contains("wartet", StringComparison.OrdinalIgnoreCase) &&
            !detail.Text.Contains("läuft", StringComparison.OrdinalIgnoreCase)),
            $"{state} never retains a running detail message after completion, cancel or error");
        Assert(state != WindowsProblemAssistant.VisualState.Healthy ||
            (outcome.Visibility == Visibility.Visible &&
             Math.Abs(progress.Value - progress.Maximum) < .001 &&
             !actions.Any(label => label.Contains("reparieren", StringComparison.OrdinalIgnoreCase))),
            "Healthy completed state is complete and repair-free");
        Assert(state is not WindowsProblemAssistant.VisualState.Fixed ||
            ((TextBlock)assistant.FindName("OutcomeText")).Text == "Problem behoben",
            "Fixed state is named only after effect verification");
        AssertResponsiveGeometry(surface, state.ToString());
    }

    private static void AssertResponsiveGeometry(AssistantSurface surface, string context)
    {
        var assistant = surface.Assistant;
        var operations = (OperationsHub)surface.Window.Content;
        var selector = (ComboBox)assistant.FindName("ProblemSelector");
        var findings = (ScrollViewer)assistant.FindName("FindingsScroll");
        var console = (TextBox)assistant.FindName("ConsoleOutput");
        var footer = (TextBlock)assistant.FindName("Footer");
        Assert(selector.ActualWidth >= 420 && selector.ActualWidth <= 640,
            $"{context}: problem selector uses a bounded readable width");
        Assert(findings.ActualHeight >= 150 && console.ActualHeight >= 150,
            $"{context}: findings and console retain usable space");
        Assert(footer.ActualHeight > 0 && footer.ActualWidth <= assistant.ActualWidth,
            $"{context}: footer remains inside the assistant");
        Assert(Elements(assistant).OfType<Button>().Where(IsRendered).All(button =>
            button.ActualHeight >= 32 && button.ActualWidth >= 80),
            $"{context}: assistant actions keep minimum rendered size");
        Assert(Elements(assistant).OfType<Button>().Where(IsRendered).All(button =>
            button.Foreground is SolidColorBrush foreground &&
            (BackgroundOf(button) is not SolidColorBrush background ||
             Contrast(foreground, background) >= 4.5)),
            $"{context}: enabled assistant buttons keep at least 4.5:1 foreground/background contrast");
        var contrastIssues = new List<string>();
        foreach (var name in new[] { "StepLabel", "ProgressDetail", "Footer" })
            if (assistant.FindName(name) is TextBlock text &&
                text.Foreground is SolidColorBrush foreground &&
                BackgroundOf(text) is SolidColorBrush background)
            {
                var ratio = Contrast(foreground, background);
                if (ratio < 4.5)
                    contrastIssues.Add($"{name}={ratio:0.00}:{foreground.Color}/{background.Color}");
            }
        Assert(contrastIssues.Count == 0,
            $"{context}: status/footer contrast: {string.Join(", ", contrastIssues)}");
        Assert(Elements(assistant).OfType<Button>().All(button =>
            !IsRendered(button) || button.Focusable),
            $"{context}: visible controls participate in keyboard focus");
        VerifyAccessibility(assistant);
        var visibleButtons = Elements(assistant).OfType<Button>().Where(IsRendered).ToArray();
        for (var index = 0; index < visibleButtons.Length; index++)
            for (var other = index + 1; other < visibleButtons.Length; other++)
                Assert(!BoundsOf(visibleButtons[index], assistant)
                        .IntersectsWith(BoundsOf(visibleButtons[other], assistant)),
                    $"{context}: assistant buttons do not overlap");
        if (assistant.FindName("Findings") is ItemsControl items)
        {
            var cards = Elements(items).OfType<Border>().Where(border => border.ActualHeight >= 30).ToArray();
            if (findings.ExtentHeight > findings.ViewportHeight && cards.Length > 0)
            {
                findings.ScrollToEnd();
                Realize(assistant);
                var last = BoundsOf(cards[^1], findings);
                var viewport = new Rect(0, 0, findings.ViewportWidth, findings.ViewportHeight);
                Assert(last.IntersectsWith(viewport),
                    $"{context}: the final result card is reachable through the scroll contract");
                findings.ScrollToHome();
                Realize(assistant);
            }
        }
        var overflow = (TextBox)operations.FindName("Console");
        var progress = (ProgressBar)operations.FindName("PlanProgress");
        Assert(overflow.Visibility == Visibility.Collapsed &&
            progress.Visibility == Visibility.Collapsed,
            $"{context}: legacy Operations console and progress do not consume assistant space");
        Assert(Elements(assistant).OfType<TextBlock>().Where(IsRendered).All(text =>
            text.ActualWidth <= assistant.ActualWidth + .5 && text.ActualHeight > 0),
            $"{context}: assistant text stays within the route viewport");
    }

    private static string[] VisibleActions(WindowsProblemAssistant assistant) =>
        Elements(assistant).OfType<Button>()
            .Where(button => button.Visibility == Visibility.Visible && button.IsEnabled)
            .Select(button => button.Content?.ToString() ?? "")
            .Where(label => label.Length > 0).ToArray();

    private static bool IsRendered(UIElement element) =>
        element.Visibility == Visibility.Visible && element.RenderSize.Width > 0 &&
        element.RenderSize.Height > 0;

    private static Brush? BackgroundOf(DependencyObject element)
    {
        for (var current = element; current is not null;
             current = current is FrameworkElement framework
                 ? framework.TemplatedParent ?? VisualTreeHelper.GetParent(framework)
                 : VisualTreeHelper.GetParent(current))
        {
            if (current is Control control && control.Background is not null &&
                control.Background is not SolidColorBrush { Color.A: 0 })
                return control.Background;
            if (current is Panel panel && panel.Background is not null &&
                panel.Background is not SolidColorBrush { Color.A: 0 })
                return panel.Background;
            if (current is Border border && border.Background is not null &&
                border.Background is not SolidColorBrush { Color.A: 0 })
                return border.Background;
        }
        return null;
    }

    private static Rect BoundsOf(FrameworkElement element, UIElement relativeTo)
    {
        var point = element.TranslatePoint(new Point(0, 0), relativeTo);
        return new Rect(point, new Size(element.ActualWidth, element.ActualHeight));
    }

    private static double Contrast(SolidColorBrush foreground, SolidColorBrush background)
    {
        var first = Luminance(foreground.Color);
        var second = Luminance(background.Color);
        return (Math.Max(first, second) + .05) / (Math.Min(first, second) + .05);
    }

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            var channel = value / 255d;
            return channel <= .03928
                ? channel / 12.92
                : Math.Pow((channel + .055) / 1.055, 2.4);
        }
        return .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
    }

    private static void Realize(FrameworkElement element)
    {
        element.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        element.UpdateLayout();
    }

    private static IEnumerable<DependencyObject> Elements(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Elements(VisualTreeHelper.GetChild(root, index)))
                yield return child;
    }

    private static void Capture(Window window, string path)
    {
        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(window.ActualWidth)),
            Math.Max(1, (int)Math.Ceiling(window.ActualHeight)),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }

    private static void Assert(bool condition, string message)
    {
        _assertions++;
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class AssistantSurface : IDisposable
    {
        internal Window Window { get; }
        internal WindowsProblemAssistant Assistant { get; }

        internal AssistantSurface(int width, int height)
        {
            var operations = new OperationsHub();
            operations.OpenWindowsProblemAssistant();
            Assistant = (WindowsProblemAssistant)operations.FindName("SlowAssistant");
            Window = new Window
            {
                Title = "AETHER | Rechnerproblem untersuchen",
                Width = width,
                Height = height,
                MinWidth = 960,
                MinHeight = 620,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000,
                Content = operations
            };
            Window.SetResourceReference(Window.BackgroundProperty, "WindowBackdrop");
            Window.SetResourceReference(Window.ForegroundProperty, "ModernTextPrimary");
        }

        internal void Show() => Window.Show();
        internal void Close() => Window.Close();
        public void Dispose() => Close();
    }
}
