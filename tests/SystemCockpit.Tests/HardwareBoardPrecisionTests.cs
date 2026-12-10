using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using SystemCockpit;
using SystemCockpit.Controls;
using SystemCockpit.Services;

internal static partial class HardwareBoardTests
{
    internal static int Ui(string? screenshot) => LegacyUi(screenshot);

    private static int PrecisionUi(string? screenshot)
    {
        var assertions = 0;
        void Check(bool value, string message)
        {
            assertions++;
            if (!value) throw new InvalidOperationException(message);
        }

        var model = new CockpitModel { MotionEnabled = false, CpuTemperature = "51 C (Test)" };
        model.Cards[0].Value = "42.0";
        model.Cards[1].Value = "35.0";
        model.Cards[2].Value = "--";
        model.Cards[3].Value = "12.5";
        var view = new HardwareBoardView { DataContext = model };
        var window = new Window
        {
            Content = view,
            Width = 1200,
            Height = 1080,
            Background = Brushes.Black,
            ShowInTaskbar = false
        };
        try
        {
            window.Show();
            view.Apply(Example);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var canvas = (Canvas)view.FindName("BoardCanvas");
            assertions += VerifyBoardGeometry(view);
            var pcb = canvas.Children.OfType<Border>().Single(border => Equals(border.Tag, "pcb-base"));
            Check(pcb.Width == 1220 && pcb.Height == 670,
                "The mainboard has a clear, controlled rectangular silhouette.");
            Check(canvas.Children.OfType<Rectangle>().Count(rectangle => Equals(rectangle.Tag, "ram-slot")) == 4 &&
                canvas.Children.OfType<Rectangle>().Count(rectangle => Equals(rectangle.Tag, "pcie-slot")) == 3 &&
                canvas.Children.OfType<Rectangle>().Any(rectangle => Equals(rectangle.Tag, "vrm-zone")),
                "The PCB visibly groups four DIMM banks, PCIe slots and a VRM zone.");
            var core = canvas.Children.OfType<Rectangle>().Single(rectangle => Equals(rectangle.Tag, "cpu-core"));
            Check(((SolidColorBrush)core.Fill).Color == AetherActivityPalette.CpuColor &&
                AetherActivityPalette.CpuColor == (Color)ColorConverter.ConvertFromString("#39FF68"),
                "The CPU core and board palette reuse the cockpit CPU green.");
            Check(!canvas.Children.OfType<UIElement>().Any(element => element.Effect is not null) &&
                !canvas.Children.OfType<Image>().Any(image => Equals(image.Tag, "board-neon-bloom")),
                "The mainboard has no broad blur bloom or effect layer.");
            Check(!canvas.Children.OfType<Canvas>().Any(item => Equals(item.Tag, "synthwave-ground")) &&
                !canvas.Children.OfType<Border>().Any(item =>
                    item.Tag is string tag && tag.StartsWith("modern-schema-card:", StringComparison.Ordinal)),
                "Both skins use the same PCB geometry rather than the old landscape or a separate card layout.");
            Check(((TextBlock)view.FindName("CpuLive")).Text == "42.0" &&
                ((TextBlock)view.FindName("DownloadLive")).Text == "12.5" &&
                ((TextBlock)view.FindName("GpuLive")).Text == "--",
                "Existing live readings remain visible without inventing unavailable GPU data.");

            var cpuButton = canvas.Children.OfType<Button>().Single(button => Equals(button.Tag, "cpu"));
            cpuButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(((ListBox)view.FindName("DeviceList")).Items.Count ==
                view.Groups.Single(group => group.Key == "cpu").Devices.Count,
                "Selecting a component zone preserves the existing hardware detail panel.");

            model.MotionEnabled = true;
            Check(view.SceneAnimating == SystemParameters.ClientAreaAnimation &&
                view.FlowAnimating == SystemParameters.ClientAreaAnimation,
                "The slow CPU pulse and selected data paths honor the AETHER/Windows motion settings.");
            if (SystemParameters.ClientAreaAnimation)
                Check(core.HasAnimatedProperties &&
                    canvas.Children.OfType<Polyline>().Where(line => line.Tag is string tag &&
                        tag.StartsWith("board-impulse:", StringComparison.Ordinal)).All(line => line.HasAnimatedProperties),
                    "Only the CPU core and three selected data traces receive animation clocks.");
            model.MotionEnabled = false;
            Check(!view.SceneAnimating && !view.FlowAnimating && !core.HasAnimatedProperties,
                "Reduced motion removes the CPU pulse and all trace clocks.");
            model.MotionEnabled = true;
            window.Hide();
            Check(!view.SceneAnimating && !view.FlowAnimating,
                "Hidden board stops its motion clocks.");
            window.Show();
            Check(view.SceneAnimating == SystemParameters.ClientAreaAnimation,
                "A visible board resumes only when motion is allowed.");

            var multiple = Enumerable.Range(0, 13).Select(index =>
                new BoardDevice("ssd" + index, "NVMe SSD " + index, "DiskDrive", index == 4 ? "Error" : "OK")).ToArray();
            model.MotionEnabled = false;
            view.Apply(Example with { Devices = multiple });
            Check(view.DriveCount == 13 && canvas.Children.OfType<Button>()
                .Count(button => button.Tag is string tag && tag.StartsWith("drive:", StringComparison.Ordinal)) == 13,
                "Each reported drive remains individually selectable.");
            view.UpdateLayout();
            Check(canvas.Children.OfType<Button>().Where(button => button.Tag is string tag &&
                    tag.StartsWith("drive:", StringComparison.Ordinal))
                .All(button => Canvas.GetLeft(button) + button.ActualWidth <= canvas.Width &&
                    Canvas.GetTop(button) + button.ActualHeight <= canvas.Height),
                "The storage inventory shelf expands without clipping its final drive.");

            var manyDevices = Enumerable.Range(0, 31).SelectMany(index => new[]
            {
                new BoardDevice("screen" + index, "Same Monitor", "Monitor", "OK", "", "Desktop aktiv", index == 30, true),
                new BoardDevice("endpoint" + index, "Same Speakers", "AudioEndpoint", "OK", "", "Bereit", index == 30, true)
            }).ToArray();
            view.Apply(Example with { Devices = manyDevices });
            Check(canvas.Children.OfType<Button>().Count(button => button.Tag is string tag &&
                    tag.StartsWith("device:", StringComparison.Ordinal)) == 62,
                "The peripheral inventory retains every Windows identity without overlapping the PCB.");

            view.Apply(Example with { Devices = Enumerable.Range(0, 100)
                .Select(index => new BoardDevice("large" + index, "NVMe SSD", "DiskDrive", "OK")).ToArray() });
            Check(view.DriveCount == 100 && Enumerable.Range(0, 100)
                .All(index => view.BoardSurface.Contains(HardwareBoardView.DriveSlot(index))),
                "The layout grows to contain every drive without a hidden device limit.");
            if (screenshot is not null)
            {
                view.Apply(IllustrationExample);
                ModuleTests.SaveScreenshot(view, screenshot);
            }
            return assertions;
        }
        finally
        {
            view.Shutdown();
            window.Close();
        }
    }

    internal static int GpuPresentation(string? screenshotPrefix) => LegacyGpuPresentation(screenshotPrefix);

    private static int PrecisionGpuPresentation(string? screenshotPrefix)
    {
        var assertions = 0;
        void Check(bool value, string message)
        {
            assertions++;
            if (!value) throw new InvalidOperationException(message);
        }

        var model = new CockpitModel { MotionEnabled = false };
        var view = new HardwareBoardView { DataContext = model };
        var window = new Window { Content = view, Width = 1600, Height = 900, ShowInTaskbar = false };
        try
        {
            window.Show();
            foreach (var day in new[] { false, true })
            {
                model.IsDaytime = day;
                view.Apply(IllustrationExample);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var canvas = (Canvas)view.FindName("BoardCanvas");
                Check(canvas.Children.OfType<Rectangle>().Any(rectangle => Equals(rectangle.Tag, "gpu-card")) &&
                    canvas.Children.OfType<Button>().Any(button => Equals(button.Tag, "gpu")),
                    "Detected GPU information is associated with its PCIe expansion zone.");
                Check(!canvas.Children.OfType<RotateTransform>().Any(transform => transform.HasAnimatedProperties) &&
                    !canvas.Children.OfType<UIElement>().Any(element => element.Effect is not null),
                    "Static GPU rendering does not start fan loops or broad glow effects.");
                if (screenshotPrefix is not null)
                    ModuleTests.SaveScreenshot(view, screenshotPrefix + (day ? "-day.png" : "-night.png"));
            }
            Check(HardwareBoardView.AnimationAllowed(true, true, true, true, false) &&
                !HardwareBoardView.AnimationAllowed(true, true, false, true, false) &&
                !HardwareBoardView.AnimationAllowed(true, false, true, true, false) &&
                !HardwareBoardView.AnimationAllowed(true, true, true, false, false) &&
                !HardwareBoardView.AnimationAllowed(true, true, true, true, true),
                "Board animation obeys global, Windows reduced-motion, visibility and shutdown gates.");
        }
        finally
        {
            view.Shutdown();
            window.Close();
        }
        return assertions;
    }

    internal static void RenderProfile(string isolate)
    {
        if (isolate is not ("" or "no-rays" or "verify" or "4k"))
            throw new ArgumentException("Render profile mode must be no-rays, verify or 4k.");
        var view = new HardwareBoardView { DataContext = new CockpitModel { MotionEnabled = true } };
        var window = new Window
        {
            Content = view,
            Width = isolate == "4k" ? 3840 : 1280,
            Height = isolate == "4k" ? 2160 : 720,
            ShowInTaskbar = false
        };
        try
        {
            window.Show();
            view.Apply(IllustrationExample);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var canvas = (Canvas)view.FindName("BoardCanvas");
            var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var wait = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (_, _) => { timer.Stop(); wait.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(wait);
            Console.WriteLine($"BOARD RENDER: {canvas.Width:F0}x{canvas.Height:F0}; " +
                $"CPU={(process.TotalProcessorTime - cpu).TotalMilliseconds:F0}ms/3s; " +
                $"effects={canvas.Children.OfType<UIElement>().Count(element => element.Effect is not null)}; " +
                $"animated-traces={canvas.Children.OfType<Polyline>().Count(line => line.HasAnimatedProperties)}");
            VerifyBoardGeometry(view);
        }
        finally
        {
            view.Shutdown();
            window.Close();
        }
    }

    internal static int VerifyBoardGeometry(HardwareBoardView view)
    {
        view.UpdateLayout();
        var canvas = (Canvas)view.FindName("BoardCanvas");
        if (!canvas.Children.OfType<Polyline>().Any(item => Equals(item.Tag, "board-neon-rim")) ||
            canvas.Children.OfType<Border>().Any(item => Equals(item.Tag, "pcb-base")))
            throw new InvalidOperationException("The shared projected mainboard is missing.");
        var zones = canvas.Children.OfType<Button>().Where(button => button.Tag is string tag &&
            view.Groups.Any(group => group.Key == tag)).ToArray();
        if (zones.Length != 10 || zones.Any(button => Canvas.GetLeft(button) < 0 ||
                Canvas.GetTop(button) < 0 || Canvas.GetLeft(button) + button.Width > canvas.Width ||
                Canvas.GetTop(button) + button.Height > canvas.Height))
            throw new InvalidOperationException("Every hardware category must have one bounded, clickable callout.");
        return 2;
    }
}
