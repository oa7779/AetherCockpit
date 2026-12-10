using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using SystemCockpit.Services;

namespace SystemCockpit.Controls;

public sealed class VisualScanner : UserControl
{
    public static readonly DependencyProperty MotionEnabledProperty = DependencyProperty.Register(
        nameof(MotionEnabled), typeof(bool), typeof(VisualScanner),
        new PropertyMetadata(true, MotionChanged));

    private const double BeamWidth = 36;
    private const double BeamCoreOffset = 28;
    private const double ReverseCoreOffset = 8;
    private readonly Canvas _track = new() { Height = 20, ClipToBounds = true };
    private readonly Canvas _forward = new() { Width = BeamWidth, Height = 20 };
    private readonly Canvas _reverse = new() { Width = BeamWidth, Height = 20 };
    private readonly TranslateTransform _forwardTranslation = new();
    private readonly TranslateTransform _reverseTranslation = new();
    private Window? _hostWindow;
    private double _travel;
    private bool _shutdown;

    public bool MotionEnabled
    {
        get => (bool)GetValue(MotionEnabledProperty);
        set => SetValue(MotionEnabledProperty, value);
    }

    internal bool IsAnimating => _forwardTranslation.HasAnimatedProperties ||
        _reverseTranslation.HasAnimatedProperties || _forward.HasAnimatedProperties ||
        _reverse.HasAnimatedProperties;
    internal double TrackWidth => _track.ActualWidth;
    internal double BeamCorePosition => _forward.Opacity >= _reverse.Opacity
        ? Canvas.GetLeft(_forward) + _forwardTranslation.X + BeamCoreOffset
        : Canvas.GetLeft(_reverse) + _reverseTranslation.X + ReverseCoreOffset;

    public VisualScanner()
    {
        Height = 22;
        var frame = new Border
        {
            Height = 22,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Child = _track
        };
        Content = frame;
        _track.Children.Add(_forward);
        _track.Children.Add(_reverse);
        BuildBeam(_forward, reverse: false);
        BuildBeam(_reverse, reverse: true);
        _forward.RenderTransform = _forwardTranslation;
        _reverse.RenderTransform = _reverseTranslation;
        _reverse.Opacity = 0;
        _track.SizeChanged += (_, _) =>
        {
            RebuildTrack();
            UpdateBeamLayout();
            UpdateMotion();
        };
        Loaded += LoadedScanner;
        Unloaded += UnloadedScanner;
        IsVisibleChanged += (_, _) => UpdateMotion();
        AutomationProperties.SetName(this, "AETHER roter bidirektionaler Visual Scanner");
    }

    internal static bool AnimationAllowed(bool loaded, bool visible, bool motionEnabled,
        bool windowsAnimations, bool shutdown) =>
        loaded && visible && motionEnabled && windowsAnimations && !shutdown;

    private static void MotionChanged(DependencyObject target, DependencyPropertyChangedEventArgs args) =>
        ((VisualScanner)target).UpdateMotion();

    private void LoadedScanner(object sender, RoutedEventArgs e)
    {
        _shutdown = false;
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null) _hostWindow.StateChanged += HostWindowStateChanged;
        UpdateThemeFrame();
        SystemParameters.StaticPropertyChanged -= SystemMotionChanged;
        SystemParameters.StaticPropertyChanged += SystemMotionChanged;
        RebuildTrack();
        UpdateBeamLayout();
        UpdateMotion();
    }

    private void UnloadedScanner(object sender, RoutedEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= SystemMotionChanged;
        if (_hostWindow is not null) _hostWindow.StateChanged -= HostWindowStateChanged;
        _hostWindow = null;
        StopAnimations();
    }

    private void HostWindowStateChanged(object? sender, EventArgs e) => UpdateMotion();

    private void UpdateThemeFrame()
    {
        if (Content is not Border frame) return;
        frame.BorderBrush = TryFindResource("ModernBorder") as Brush ??
            TryFindResource("ButtonBorder") as Brush ??
            new SolidColorBrush(Color.FromRgb(50, 67, 55));
        frame.Background = TryFindResource("WindowBackdrop") as Brush ??
            new SolidColorBrush(Color.FromRgb(8, 9, 11));
    }

    private void SystemMotionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) UpdateMotion();
    }

    private void RebuildTrack()
    {
        if (_track.ActualWidth <= 0) return;
        for (var index = _track.Children.Count - 3; index >= 0; index--)
            _track.Children.RemoveAt(index);
        _track.Background = new SolidColorBrush(Color.FromRgb(17, 7, 10));
        var markerSpacing = Math.Max(12, _track.ActualWidth / 32);
        for (var x = markerSpacing / 2; x < _track.ActualWidth; x += markerSpacing)
        {
            var segment = new Rectangle
            {
                Width = Math.Min(6, markerSpacing / 2),
                Height = 2,
                Fill = new SolidColorBrush(Color.FromArgb(22, 255, 36, 63)),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(segment, x);
            Canvas.SetTop(segment, 9);
            _track.Children.Insert(0, segment);
        }
    }

    private void UpdateBeamLayout()
    {
        var width = _track.ActualWidth;
        _travel = Math.Max(0, width - BeamCoreOffset * 2);
        Canvas.SetLeft(_forward, 0);
        Canvas.SetLeft(_reverse, Math.Max(0, width - BeamWidth));
    }

    private static void BuildBeam(Canvas beam, bool reverse)
    {
        void AddSegment(double left, double width, double height, byte opacity)
        {
            if (reverse) left = BeamWidth - left - width;
            var segment = new Rectangle
            {
                Width = width,
                Height = height,
                Fill = new SolidColorBrush(Color.FromArgb(opacity, 255, 36, 63)),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(segment, left);
            Canvas.SetTop(segment, (20 - height) / 2);
            beam.Children.Add(segment);
        }

        AddSegment(15, 20, 16, 34);
        AddSegment(20, 12, 12, 68);
        AddSegment(24, 8, 9, 118);
        AddSegment(27, 5, 6, 190);
        AddSegment(26, 4, 14, 255);
    }

    private void UpdateMotion()
    {
        var visible = IsVisible && _hostWindow?.WindowState != WindowState.Minimized;
        if (!AnimationAllowed(IsLoaded, visible, MotionEnabled, SystemParameters.ClientAreaAnimation, _shutdown) ||
            _travel <= 0)
        {
            StopAnimations();
            SetStillPosition();
            return;
        }

        StopAnimations();
        Canvas.SetLeft(_forward, 0);
        Canvas.SetLeft(_reverse, Math.Max(0, _track.ActualWidth - BeamWidth));
        _forward.Opacity = .94;
        _reverse.Opacity = 0;
        StartSweep(TimeSpan.FromSeconds(2.1));
    }

    private void StartSweep(TimeSpan travel)
    {
        var pause = TimeSpan.FromMilliseconds(180);
        var fade = TimeSpan.FromMilliseconds(100);
        var turn = travel + pause;
        var returnEnd = turn + travel;
        var cycle = returnEnd + fade;

        var forward = new DoubleAnimationUsingKeyFrames
        {
            Duration = cycle,
            RepeatBehavior = RepeatBehavior.Forever
        };
        forward.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        forward.KeyFrames.Add(new EasingDoubleKeyFrame(_travel, KeyTime.FromTimeSpan(travel),
            new CubicEase { EasingMode = EasingMode.EaseInOut }));
        forward.KeyFrames.Add(new DiscreteDoubleKeyFrame(_travel, KeyTime.FromTimeSpan(turn)));
        forward.KeyFrames.Add(new DiscreteDoubleKeyFrame(_travel, KeyTime.FromTimeSpan(cycle)));
        _forwardTranslation.BeginAnimation(TranslateTransform.XProperty, forward);

        var reverse = new DoubleAnimationUsingKeyFrames
        {
            Duration = cycle,
            RepeatBehavior = RepeatBehavior.Forever
        };
        reverse.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        reverse.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(turn)));
        reverse.KeyFrames.Add(new EasingDoubleKeyFrame(-_travel, KeyTime.FromTimeSpan(returnEnd),
            new CubicEase { EasingMode = EasingMode.EaseInOut }));
        reverse.KeyFrames.Add(new DiscreteDoubleKeyFrame(-_travel, KeyTime.FromTimeSpan(cycle)));
        _reverseTranslation.BeginAnimation(TranslateTransform.XProperty, reverse);

        var forwardVisibility = new DoubleAnimationUsingKeyFrames
        {
            Duration = cycle,
            RepeatBehavior = RepeatBehavior.Forever
        };
        forwardVisibility.KeyFrames.Add(new DiscreteDoubleKeyFrame(.94, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        forwardVisibility.KeyFrames.Add(new DiscreteDoubleKeyFrame(.94, KeyTime.FromTimeSpan(travel)));
        forwardVisibility.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(turn)));
        forwardVisibility.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(cycle)));
        _forward.BeginAnimation(UIElement.OpacityProperty, forwardVisibility);

        var reverseVisibility = new DoubleAnimationUsingKeyFrames
        {
            Duration = cycle,
            RepeatBehavior = RepeatBehavior.Forever
        };
        reverseVisibility.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        reverseVisibility.KeyFrames.Add(new LinearDoubleKeyFrame(.94, KeyTime.FromTimeSpan(turn)));
        reverseVisibility.KeyFrames.Add(new DiscreteDoubleKeyFrame(.94, KeyTime.FromTimeSpan(returnEnd)));
        reverseVisibility.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(cycle)));
        _reverse.BeginAnimation(UIElement.OpacityProperty, reverseVisibility);
    }

    private void SetStillPosition()
    {
        var center = Math.Max(0, _track.ActualWidth / 2);
        Canvas.SetLeft(_forward, Math.Max(0, center - BeamCoreOffset));
        Canvas.SetLeft(_reverse, Math.Max(0, center - ReverseCoreOffset));
        _forwardTranslation.X = 0;
        _reverseTranslation.X = 0;
        _forward.Opacity = .94;
        _reverse.Opacity = 0;
    }

    private void StopAnimations()
    {
        _forwardTranslation.BeginAnimation(TranslateTransform.XProperty, null);
        _reverseTranslation.BeginAnimation(TranslateTransform.XProperty, null);
        _forward.BeginAnimation(UIElement.OpacityProperty, null);
        _reverse.BeginAnimation(UIElement.OpacityProperty, null);
        _forwardTranslation.X = 0;
        _reverseTranslation.X = 0;
        _shutdown = !IsLoaded;
    }
}
