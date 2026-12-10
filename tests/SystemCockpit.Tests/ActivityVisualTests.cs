using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Shapes;
using SystemCockpit.Controls;
using SystemCockpit.Services;

internal static class ActivityVisualTests
{
    internal static int Run()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }

        Check(Enum.GetNames<AetherActivityState>().SequenceEqual(new[]
        {
            "Idle", "Thinking", "InspectingSystem", "ReadingData", "ScanningHardware",
            "ScanningNetwork", "SearchingKnowledge", "Diagnosing", "Planning", "ApplyingChange",
            "Downloading", "Installing", "StartingService", "StoppingService", "Verifying",
            "Repairing", "WaitingForUser", "Completed", "Warning", "Failed"
        }), "The shared activity model exposes the complete required semantic state set");
        Check(AetherActivityPalette.CpuBrush.Color == AetherActivityPalette.CpuColor &&
            AetherActivityPalette.For(AetherActivityState.Completed) == AetherActivityPalette.CpuBrush &&
            AetherActivityPalette.For(AetherActivityState.Failed) == AetherActivityPalette.ErrorBrush,
            "Activity outcomes use the shared semantic theme palette");

        Check(OperationsHub.ActivityFor("Netzwerkstatus") == AetherActivityState.ScanningNetwork &&
            OperationsHub.ActivityFor("Gerätediagnose") == AetherActivityState.ScanningHardware &&
            OperationsHub.ActivityFor("Wartungsplan") == AetherActivityState.Planning &&
            OperationsHub.ActivityFor("WinSAT-Messung") == AetherActivityState.InspectingSystem &&
            OperationsHub.ActivityFor("Wartungsvorschau") == AetherActivityState.ReadingData,
            "OperationsHub maps real task labels to shared activity semantics");

        Check(AetherActivityVisual.AnimationAllowed(true, true, true, true, false) &&
            !AetherActivityVisual.AnimationAllowed(true, true, false, true, false) &&
            !AetherActivityVisual.AnimationAllowed(true, false, true, true, false) &&
            !AetherActivityVisual.AnimationAllowed(true, true, true, false, false) &&
            !AetherActivityVisual.AnimationAllowed(true, true, true, true, true),
            "Activity motion respects reduced-motion, visibility, Windows, and shutdown gates");
        Check(AetherPresence.AnimationAllowed(true, true, true, true, false) &&
            !AetherPresence.AnimationAllowed(true, true, false, true, false) &&
            !AetherPresence.AnimationAllowed(true, false, true, true, false) &&
            !AetherPresence.AnimationAllowed(true, true, true, false, false) &&
            !AetherPresence.AnimationAllowed(true, true, true, true, true),
            "Presence motion respects reduced-motion, visibility, Windows, and shutdown gates");
        Check(VisualScanner.AnimationAllowed(true, true, true, true, false) &&
            !VisualScanner.AnimationAllowed(true, true, false, true, false) &&
            !VisualScanner.AnimationAllowed(true, false, true, true, false) &&
            !VisualScanner.AnimationAllowed(true, true, true, false, false) &&
            !VisualScanner.AnimationAllowed(true, true, true, true, true),
            "Scanner motion respects the same animation lifecycle gates");
        return assertions;
    }

    internal static int Ui()
    {
        var assertions = Run();
        _ = Application.Current ?? new Application();
        var visual = new AetherActivityVisual
        {
            State = AetherActivityState.ReadingData,
            MotionEnabled = false
        };
        var presence = new AetherPresence
        {
            State = AetherActivityState.Idle,
            Preset = "aether-9000",
            MotionEnabled = false,
            Width = 70,
            Height = 70
        };
        var scanner = new VisualScanner
        {
            MotionEnabled = false
        };
        var panel = new StackPanel();
        panel.Children.Add(visual);
        panel.Children.Add(presence);
        panel.Children.Add(scanner);
        var window = new Window
        {
            Content = panel,
            Width = 540,
            Height = 220,
            ShowInTaskbar = false
        };

        try
        {
            window.Show();
            Pump(DispatcherPriority.ApplicationIdle);
            CheckUi(visual.IsLoaded && presence.IsLoaded && scanner.IsLoaded,
                "Activity, presence, and scanner visuals load in their host window");
            CheckUi(!visual.IsAnimating && !presence.IsAnimating && !scanner.IsAnimating,
                "Reduced motion and waiting states remain static");
            CheckUi(AutomationName(visual).Contains("AETHER-Aktivität", StringComparison.Ordinal),
                "Activity state has an accessible status label");
            CheckUi(AutomationName(presence).Contains("AETHER presence", StringComparison.Ordinal),
                "The reusable presence visual has an accessible state label");
            CheckUi(scanner.TrackWidth > 400 && HasOnlyRedScannerLights(scanner),
                "The scanner stretches to its available width and renders no non-red light");

            if (SystemParameters.ClientAreaAnimation)
            {
                visual.MotionEnabled = true;
                visual.State = AetherActivityState.ScanningHardware;
                presence.State = AetherActivityState.ScanningHardware;
                presence.MotionEnabled = true;
                scanner.MotionEnabled = true;
                Pump(DispatcherPriority.ApplicationIdle);
                CheckUi(visual.IsAnimating && presence.IsAnimating && scanner.IsAnimating,
                    "Activity, presence, and scanner animate only while visible and motion is allowed");

                visual.MotionEnabled = false;
                presence.MotionEnabled = false;
                scanner.MotionEnabled = false;
                CheckUi(!visual.IsAnimating && !presence.IsAnimating && !scanner.IsAnimating,
                    "Disabling AETHER motion stops active activity, presence, and scanner clocks");

                scanner.MotionEnabled = true;
                var positions = new List<double>();
                var sampleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
                sampleTimer.Tick += (_, _) => positions.Add(scanner.BeamCorePosition);
                sampleTimer.Start();
                PumpFor(TimeSpan.FromSeconds(9));
                sampleTimer.Stop();
                var low = positions.Min();
                var high = positions.Max();
                var directionChanges = CountDirectionChanges(positions);
                CheckUi(scanner.IsAnimating && low < 48 && high > scanner.TrackWidth - 48 &&
                    directionChanges >= 3 && HasOnlyRedScannerLights(scanner),
                    "The red beam completes repeated full-width left-right-left runs without changing color");

                var previousWidth = scanner.TrackWidth;
                window.Width = 900;
                Pump(DispatcherPriority.ApplicationIdle);
                CheckUi(scanner.TrackWidth > previousWidth + 200 && scanner.IsAnimating,
                    "The scan travel range follows live layout resizing");
            }
        }
        finally
        {
            window.Close();
        }
        return assertions;

        void CheckUi(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }
    }

    private static string AutomationName(DependencyObject element) =>
        System.Windows.Automation.AutomationProperties.GetName(element);

    private static bool HasOnlyRedScannerLights(VisualScanner scanner) =>
        Descendants(scanner).OfType<Rectangle>()
            .Select(rectangle => rectangle.Fill)
            .OfType<SolidColorBrush>()
            .All(brush => brush.Color.R >= brush.Color.G && brush.Color.R >= brush.Color.B &&
                brush.Color != AetherActivityPalette.CpuColor);

    private static int CountDirectionChanges(IReadOnlyList<double> positions)
    {
        var direction = 0;
        var changes = 0;
        for (var index = 1; index < positions.Count; index++)
        {
            var delta = positions[index] - positions[index - 1];
            if (Math.Abs(delta) < .5) continue;
            var next = Math.Sign(delta);
            if (direction != 0 && next != direction) changes++;
            direction = next;
        }
        return changes;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        if (root is not Visual && root is not System.Windows.Media.Media3D.Visual3D) yield break;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void Pump(DispatcherPriority priority) =>
        Dispatcher.CurrentDispatcher.Invoke(() => { }, priority);

    private static void PumpFor(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
