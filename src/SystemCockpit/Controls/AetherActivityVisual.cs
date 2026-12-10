using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using SystemCockpit.Services;

namespace SystemCockpit.Controls;

public sealed class AetherActivityVisual : UserControl
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(AetherActivityState), typeof(AetherActivityVisual),
        new PropertyMetadata(AetherActivityState.Idle, StateChanged));
    public static readonly DependencyProperty MotionEnabledProperty = DependencyProperty.Register(
        nameof(MotionEnabled), typeof(bool), typeof(AetherActivityVisual),
        new PropertyMetadata(true, MotionChanged));

    private readonly Canvas _diagram = new() { Width = 76, Height = 42, ClipToBounds = true };
    private readonly Ellipse _signal = new() { Width = 8, Height = 8 };
    private readonly TranslateTransform _signalTranslation = new();
    private readonly TextBlock _title = new() { FontFamily = new FontFamily("Consolas"), FontSize = 9, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _subTitle = new() { FontFamily = new FontFamily("Consolas"), FontSize = 8, Opacity = .72 };
    private Window? _hostWindow;
    private bool _shutdown;

    public AetherActivityState State
    {
        get => (AetherActivityState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public bool MotionEnabled
    {
        get => (bool)GetValue(MotionEnabledProperty);
        set => SetValue(MotionEnabledProperty, value);
    }

    internal bool IsAnimating => _signalTranslation.HasAnimatedProperties || _signal.HasAnimatedProperties;

    public AetherActivityVisual()
    {
        var content = new Grid { Margin = new Thickness(5, 2, 6, 2) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        content.ColumnDefinitions.Add(new ColumnDefinition());
        content.Children.Add(_diagram);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0) };
        Grid.SetColumn(text, 1);
        text.Children.Add(_title);
        text.Children.Add(_subTitle);
        content.Children.Add(text);

        Content = new Border
        {
            MinHeight = 48,
            Background = AetherActivityPalette.SurfaceBrush,
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 75, 120, 83)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = content
        };
        AutomationProperties.SetName(this, "AETHER-Aktivität");
        Loaded += LoadedVisual;
        Unloaded += UnloadedVisual;
        IsVisibleChanged += (_, _) => UpdateMotion();
        RenderState();
    }

    internal static bool AnimationAllowed(bool loaded, bool visible, bool motionEnabled,
        bool windowsAnimations, bool shutdown) =>
        loaded && visible && motionEnabled && windowsAnimations && !shutdown;

    private static void StateChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var visual = (AetherActivityVisual)target;
        visual.RenderState();
        visual.UpdateMotion();
    }

    private static void MotionChanged(DependencyObject target, DependencyPropertyChangedEventArgs args) =>
        ((AetherActivityVisual)target).UpdateMotion();

    private void LoadedVisual(object sender, RoutedEventArgs e)
    {
        _shutdown = false;
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null) _hostWindow.StateChanged += HostWindowStateChanged;
        UpdateThemeBorder();
        SystemParameters.StaticPropertyChanged -= SystemMotionChanged;
        SystemParameters.StaticPropertyChanged += SystemMotionChanged;
        UpdateMotion();
    }

    private void UnloadedVisual(object sender, RoutedEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= SystemMotionChanged;
        if (_hostWindow is not null) _hostWindow.StateChanged -= HostWindowStateChanged;
        _hostWindow = null;
        StopMotion();
    }

    private void HostWindowStateChanged(object? sender, EventArgs e) => UpdateMotion();

    private void UpdateThemeBorder()
    {
        if (Content is not Border frame) return;
        frame.BorderBrush = TryFindResource("ModernBorder") as Brush ??
            TryFindResource("ButtonBorder") as Brush ??
            new SolidColorBrush(Color.FromArgb(110, 75, 120, 83));
    }

    private void SystemMotionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) UpdateMotion();
    }

    private void RenderState()
    {
        var accent = State is AetherActivityState.Warning or AetherActivityState.WaitingForUser or
            AetherActivityState.Failed or AetherActivityState.Completed
            ? AetherActivityPalette.For(State)
            : SkinCatalog.IsModern && TryFindResource("ModernAccent") is Brush themeAccent
                ? themeAccent : AetherActivityPalette.For(State);
        _diagram.Children.Clear();
        _diagram.Children.Add(new Polyline
        {
            Points = new PointCollection([new(5, 21), new(20, 21), new(29, 10), new(48, 10),
                new(58, 21), new(70, 21)]),
            Stroke = new SolidColorBrush(Color.FromArgb(95, 98, 137, 102)),
            StrokeThickness = 1,
            IsHitTestVisible = false
        });

        if (State is AetherActivityState.ReadingData or AetherActivityState.SearchingKnowledge)
        {
            for (var index = 0; index < 3; index++)
                AddLine(14, 12 + index * 9, 56 - index * 5, 12 + index * 9, accent, .62);
            AddRect(9, 8, 4, 27, accent, .65);
        }
        else if (State == AetherActivityState.ScanningNetwork)
        {
            AddLine(17, 21, 38, 9, accent, .65);
            AddLine(17, 21, 38, 33, accent, .65);
            AddLine(38, 9, 61, 21, accent, .65);
            AddLine(38, 33, 61, 21, accent, .65);
            foreach (var point in new[] { new Point(14, 18), new Point(35, 6), new Point(58, 18), new Point(35, 30) })
                AddEllipse(point.X, point.Y, 6, 6, accent, .8);
        }
        else if (State is AetherActivityState.ApplyingChange or AetherActivityState.Verifying or
            AetherActivityState.Repairing or AetherActivityState.Installing)
        {
            AddLine(12, 21, 65, 21, accent, .5);
            for (var index = 0; index < 4; index++)
                AddRect(10 + index * 17, 15, 8, 12, accent, index == 0 ? .9 : .4);
        }
        else
        {
            AddRect(27, 8, 22, 26, accent, .25);
            AddRect(31, 12, 14, 18, accent, .58);
            AddLine(19, 21, 27, 21, accent, .65);
            AddLine(49, 21, 59, 21, accent, .65);
        }

        var status = Label(State);
        _title.Text = status;
        _title.Foreground = accent;
        _subTitle.Text = IsEnglish()
            ? State is AetherActivityState.Idle ? "WAITING FOR TASK" : "CONTEXTUAL ACTIVITY"
            : State is AetherActivityState.Idle ? "BEREIT FÜR VORGANG" : "KONTEXTAKTIVITÄT";
        _subTitle.Foreground = new SolidColorBrush(Color.FromArgb(190, 185, 202, 189));
        _signal.Fill = accent;
        _signal.Stroke = accent;
        _signal.StrokeThickness = 1;
        _signal.IsHitTestVisible = false;
        _signal.RenderTransform = _signalTranslation;
        Canvas.SetTop(_signal, 17);
        _diagram.Children.Add(_signal);
        AutomationProperties.SetName(this, "AETHER-Aktivität: " + status);
    }

    private void UpdateMotion()
    {
        var visible = IsVisible && _hostWindow?.WindowState != WindowState.Minimized;
        if (!AnimationAllowed(IsLoaded, visible, MotionEnabled, SystemParameters.ClientAreaAnimation, _shutdown))
        {
            StopMotion();
            return;
        }

        StopMotion();
        if (State is AetherActivityState.Idle or AetherActivityState.WaitingForUser) return;
        if (State is AetherActivityState.Completed or AetherActivityState.Warning or AetherActivityState.Failed)
        {
            var pulse = new DoubleAnimation(.35, 1, TimeSpan.FromMilliseconds(220))
            {
                AutoReverse = State == AetherActivityState.Failed,
                RepeatBehavior = State == AetherActivityState.Failed ? new RepeatBehavior(2) : new RepeatBehavior(1),
                FillBehavior = FillBehavior.Stop
            };
            pulse.Completed += (_, _) => _signal.BeginAnimation(UIElement.OpacityProperty, null);
            _signal.BeginAnimation(UIElement.OpacityProperty, pulse);
            return;
        }

        var duration = State is AetherActivityState.ScanningHardware or AetherActivityState.ScanningNetwork
            ? TimeSpan.FromSeconds(1.7) : TimeSpan.FromSeconds(2.6);
        _signalTranslation.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(-32, 29, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        });
    }

    private void StopMotion()
    {
        _signalTranslation.BeginAnimation(TranslateTransform.XProperty, null);
        _signal.BeginAnimation(UIElement.OpacityProperty, null);
        _signal.Opacity = 1;
        _shutdown = !IsLoaded;
    }

    private void AddLine(double x1, double y1, double x2, double y2, Brush brush, double opacity)
    {
        _diagram.Children.Add(new Line
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke = brush, StrokeThickness = 1, Opacity = opacity, IsHitTestVisible = false
        });
    }

    private void AddRect(double x, double y, double width, double height, Brush brush, double opacity)
    {
        var rectangle = new Rectangle
        {
            Width = width, Height = height, Fill = brush, Opacity = opacity, IsHitTestVisible = false
        };
        Canvas.SetLeft(rectangle, x);
        Canvas.SetTop(rectangle, y);
        _diagram.Children.Add(rectangle);
    }

    private void AddEllipse(double x, double y, double width, double height, Brush brush, double opacity)
    {
        var ellipse = new Ellipse
        {
            Width = width, Height = height, Fill = brush, Opacity = opacity, IsHitTestVisible = false
        };
        Canvas.SetLeft(ellipse, x);
        Canvas.SetTop(ellipse, y);
        _diagram.Children.Add(ellipse);
    }

    private static string Label(AetherActivityState state)
    {
        var english = IsEnglish();
        return state switch
        {
            AetherActivityState.Idle => english ? "READY" : "BEREIT",
            AetherActivityState.Thinking => english ? "THINKING" : "DENKT",
            AetherActivityState.InspectingSystem => english ? "INSPECTING SYSTEM" : "SYSTEMPRÜFUNG",
            AetherActivityState.ReadingData => english ? "READING DATA" : "DATEN LESEN",
            AetherActivityState.ScanningHardware => english ? "SCANNING HARDWARE" : "HARDWARESCAN",
            AetherActivityState.ScanningNetwork => english ? "SCANNING NETWORK" : "NETZWERKSCAN",
            AetherActivityState.SearchingKnowledge => english ? "SEARCHING KNOWLEDGE" : "WISSENSSUCHE",
            AetherActivityState.Diagnosing => english ? "DIAGNOSING" : "DIAGNOSE",
            AetherActivityState.Planning => english ? "PLANNING" : "PLANUNG",
            AetherActivityState.ApplyingChange => english ? "APPLYING CHANGE" : "ÄNDERUNG",
            AetherActivityState.Downloading => english ? "DOWNLOADING" : "DOWNLOAD",
            AetherActivityState.Installing => english ? "INSTALLING" : "INSTALLATION",
            AetherActivityState.StartingService => english ? "STARTING SERVICE" : "DIENSTSTART",
            AetherActivityState.StoppingService => english ? "STOPPING SERVICE" : "DIENSTSTOPP",
            AetherActivityState.Verifying => english ? "VERIFYING" : "PRÜFUNG",
            AetherActivityState.Repairing => english ? "REPAIRING" : "REPARATUR",
            AetherActivityState.WaitingForUser => english ? "WAITING FOR YOU" : "WARTET AUF SIE",
            AetherActivityState.Completed => english ? "COMPLETED" : "ABGESCHLOSSEN",
            AetherActivityState.Warning => english ? "WARNING" : "WARNUNG",
            AetherActivityState.Failed => english ? "FAILED" : "FEHLGESCHLAGEN",
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
    }

    private static bool IsEnglish() =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
}
