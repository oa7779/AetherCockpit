using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using SystemCockpit.Services;

namespace SystemCockpit.Controls;

public sealed class AetherPresence : FrameworkElement
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(AetherActivityState), typeof(AetherPresence),
        new FrameworkPropertyMetadata(AetherActivityState.Idle, FrameworkPropertyMetadataOptions.AffectsRender,
            PresenceChanged));
    public static readonly DependencyProperty PresetProperty = DependencyProperty.Register(
        nameof(Preset), typeof(string), typeof(AetherPresence),
        new FrameworkPropertyMetadata("core", FrameworkPropertyMetadataOptions.AffectsRender,
            PresenceChanged, CoercePreset));
    public static readonly DependencyProperty MotionEnabledProperty = DependencyProperty.Register(
        nameof(MotionEnabled), typeof(bool), typeof(AetherPresence),
        new PropertyMetadata(true, MotionChanged));
    public static readonly DependencyProperty PresenceStateProperty = DependencyProperty.Register(
        nameof(PresenceState), typeof(AetherPresenceState), typeof(AetherPresence),
        new FrameworkPropertyMetadata(AetherPresenceState.Deterministic,
            FrameworkPropertyMetadataOptions.AffectsRender, PresenceChanged));
    public static readonly DependencyProperty SpeakingProperty = DependencyProperty.Register(
        nameof(Speaking), typeof(bool), typeof(AetherPresence),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, PresenceChanged));
    public static readonly DependencyProperty AudioLevelProperty = DependencyProperty.Register(
        nameof(AudioLevel), typeof(double), typeof(AetherPresence),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender, PresenceChanged));
    public static readonly DependencyProperty AudioMeterAvailableProperty = DependencyProperty.Register(
        nameof(AudioMeterAvailable), typeof(bool), typeof(AetherPresence),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, PresenceChanged));
    public static readonly DependencyProperty SystemHealthStatusProperty = DependencyProperty.Register(
        nameof(SystemHealthStatus), typeof(string), typeof(AetherPresence),
        new FrameworkPropertyMetadata("Überwachung wird vorbereitet.",
            FrameworkPropertyMetadataOptions.AffectsRender, PresenceChanged));

    private Window? _hostWindow;
    private bool _shutdown;
    private bool _renderSubscribed;
    private long _lastFrame;

    public AetherActivityState State
    {
        get => (AetherActivityState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public string Preset
    {
        get => (string)GetValue(PresetProperty);
        set => SetValue(PresetProperty, value);
    }

    public bool MotionEnabled
    {
        get => (bool)GetValue(MotionEnabledProperty);
        set => SetValue(MotionEnabledProperty, value);
    }

    public AetherPresenceState PresenceState
    {
        get => (AetherPresenceState)GetValue(PresenceStateProperty);
        set => SetValue(PresenceStateProperty, value);
    }

    public bool Speaking
    {
        get => (bool)GetValue(SpeakingProperty);
        set => SetValue(SpeakingProperty, value);
    }

    public double AudioLevel
    {
        get => (double)GetValue(AudioLevelProperty);
        set => SetValue(AudioLevelProperty, value);
    }

    public bool AudioMeterAvailable
    {
        get => (bool)GetValue(AudioMeterAvailableProperty);
        set => SetValue(AudioMeterAvailableProperty, value);
    }

    public string SystemHealthStatus
    {
        get => (string)GetValue(SystemHealthStatusProperty);
        set => SetValue(SystemHealthStatusProperty, value);
    }

    internal bool IsAnimating => _renderSubscribed;

    public AetherPresence()
    {
        MinWidth = 24;
        MinHeight = 24;
        AutomationProperties.SetName(this, "AETHER presence: ready");
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateMotion();
    }

    internal static bool AnimationAllowed(bool loaded, bool visible, bool motionEnabled,
        bool windowsAnimations, bool shutdown) =>
        loaded && visible && motionEnabled && windowsAnimations && !shutdown;

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var scale = size * .5;
        var current = Speaking ? AetherPresenceState.Speaking : PresenceState;
        var accent = PresenceState switch
        {
            AetherPresenceState.Warning or AetherPresenceState.Fallback =>
                AetherActivityPalette.WarningBrush.Color,
            AetherPresenceState.Error or AetherPresenceState.NemotronError =>
                AetherActivityPalette.WarningBrush.Color,
            _ => ThemeAccent()
        };
        var accentBrush = new SolidColorBrush(accent);
        var phase = MotionEnabled && _renderSubscribed
            ? Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency
            : 0;
        var level = SpeechLevel(Speaking, AudioMeterAvailable, AudioLevel, _renderSubscribed, phase);
        var analyzing = current == AetherPresenceState.Analyzing;
        var loading = current is AetherPresenceState.Loading or AetherPresenceState.NemotronLoading;
        var accepted = current == AetherPresenceState.SemanticAccepted;
        var pulse = analyzing ? .5 + .18 * Math.Sin(phase * 1.15) :
            loading ? .5 + .35 * Math.Sin(phase * .55) :
            accepted ? .7 + .3 * Math.Sin(phase * 9) : 0;
        var brightness = current switch
        {
            AetherPresenceState.Offline => .18,
            AetherPresenceState.Deterministic => .34,
            AetherPresenceState.Analyzing => .62 + pulse * .18,
            AetherPresenceState.NemotronLoading or AetherPresenceState.Loading => .48 + pulse * .22,
            AetherPresenceState.NemotronError or AetherPresenceState.Error => .52,
            AetherPresenceState.Fallback => .72,
            _ => .86
        };
        brightness = Math.Min(1, brightness + level * .2);
        var focus = new Point(center.X, center.Y);
        if (loading || analyzing)
        {
            focus.X += scale * .045 * Math.Sin(phase * (loading ? .55 : .35));
            focus.Y += scale * .035 * Math.Cos(phase * (loading ? .42 : .29));
        }

        drawing.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)(26 + brightness * 35), 255, 24, 38)),
            null, center, scale * .99, scale * .99);
        drawing.DrawEllipse(new SolidColorBrush(Color.FromArgb(95, accent.R, accent.G, accent.B)),
            null, center, scale * .96, scale * .96);
        var housing = new RadialGradientBrush
        {
            GradientOrigin = new Point(.34, .27),
            GradientStops =
            [
                new GradientStop(Color.FromRgb(174, 182, 198), 0),
                new GradientStop(Color.FromRgb(72, 78, 91), .28),
                new GradientStop(Color.FromRgb(24, 28, 37), .72),
                new GradientStop(Color.FromRgb(5, 7, 13), 1)
            ]
        };
        drawing.DrawEllipse(housing, new Pen(accentBrush, Math.Max(1, scale * .026)),
            center, scale * .91, scale * .91);
        drawing.DrawEllipse(new SolidColorBrush(Color.FromRgb(18, 21, 29)),
            new Pen(new SolidColorBrush(Color.FromRgb(151, 158, 170)), Math.Max(1, scale * .018)),
            center, scale * .82, scale * .82);

        var longMarkPen = new Pen(new SolidColorBrush(Color.FromArgb(175, 197, 205, 218)),
            Math.Max(.7, scale * .006));
        var shortMarkPen = new Pen(new SolidColorBrush(Color.FromArgb(88, 197, 205, 218)),
            Math.Max(.7, scale * .006));
        for (var index = 0; index < 48; index++)
        {
            var angle = Math.PI * 2 * index / 48;
            var longMark = index % 4 == 0;
            var inner = scale * (longMark ? .84 : .865);
            var outer = scale * .89;
            drawing.DrawLine(longMark ? longMarkPen : shortMarkPen,
                new Point(center.X + Math.Cos(angle) * inner, center.Y + Math.Sin(angle) * inner),
                new Point(center.X + Math.Cos(angle) * outer, center.Y + Math.Sin(angle) * outer));
        }

        drawing.DrawEllipse(new SolidColorBrush(Color.FromRgb(3, 5, 10)),
            new Pen(new SolidColorBrush(Color.FromRgb(68, 75, 88)), Math.Max(1, scale * .025)),
            center, scale * .77, scale * .77);
        var glass = new RadialGradientBrush
        {
            GradientOrigin = new Point(.37, .30),
            GradientStops =
            [
                new GradientStop(Color.FromRgb((byte)(255 * brightness), 76, 62), 0),
                new GradientStop(Color.FromRgb((byte)(206 * brightness), 21, 32), .22),
                new GradientStop(Color.FromRgb((byte)(125 * brightness), 5, 18), .52),
                new GradientStop(Color.FromRgb(36, 1, 9), .82),
                new GradientStop(Color.FromRgb(8, 1, 6), 1)
            ]
        };
        var aperture = scale * (.70 + level * .035 + (loading ? pulse * .018 : 0));
        drawing.DrawEllipse(glass, new Pen(new SolidColorBrush(Color.FromRgb(88, 30, 43)),
            Math.Max(1, scale * .024)), center, aperture, aperture);
        drawing.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)(18 + brightness * 26), 255, 18, 32)),
            null, center, aperture * .71, aperture * .71);
        drawing.DrawEllipse(new SolidColorBrush(Color.FromArgb(38, 255, 34, 44)),
            new Pen(new SolidColorBrush(Color.FromArgb(105, 231, 82, 91)), Math.Max(1, scale * .012)),
            center, aperture * .48, aperture * .48);
        var coreSize = scale * (.075 + level * .035 + (accepted ? pulse * .025 : 0));
        drawing.DrawEllipse(new SolidColorBrush(Color.FromRgb((byte)(245 * brightness), 54, 51)),
            null, focus, coreSize, coreSize);
        drawing.DrawEllipse(new SolidColorBrush(Color.FromArgb(135, 255, 233, 226)), null,
            new Point(center.X - scale * .22, center.Y - scale * .27), scale * .18, scale * .052);
        drawing.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(85, 255, 235, 230)),
                Math.Max(1, scale * .008)),
            new Point(center.X - scale * .32, center.Y - scale * .15),
            new Point(center.X - scale * .17, center.Y - scale * .24));
        if (Preset == "aether-9000")
            drawing.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 66, 64)),
                Math.Max(1, scale * .012)), new Point(center.X - scale * .4, center.Y + scale * .3),
                new Point(center.X + scale * .4, center.Y + scale * .3));
        if (current is AetherPresenceState.Loading or AetherPresenceState.Analyzing or AetherPresenceState.SemanticRendering
            or AetherPresenceState.NemotronLoading or AetherPresenceState.NemotronChecking or AetherPresenceState.Stopping)
        {
            var orbitPen = new Pen(accentBrush, Math.Max(1, scale * .018))
                { DashStyle = new DashStyle([2, 6], phase * (current == AetherPresenceState.Stopping ? 1 : 2)) };
            drawing.DrawEllipse(null, orbitPen, center, scale * .965, scale * .965);
        }
        else
        {
            drawing.DrawEllipse(null, new Pen(accentBrush, Math.Max(1, scale * .014)),
                center, scale * .965, scale * .965);
        }
        if (Speaking)
            for (var index = 0; index < 7; index++)
            {
                var height = scale * (.035 + level * .22 * (1 - Math.Abs(index - 3) / 5d));
                var x = center.X + (index - 3) * scale * .10;
                drawing.DrawLine(new Pen(accentBrush, Math.Max(1, scale * .025)),
                    new Point(x, center.Y + scale * .71 - height),
                    new Point(x, center.Y + scale * .71 + height));
            }
        AutomationProperties.SetName(this, "AETHER presence: " + current);
        AutomationProperties.SetHelpText(this, SystemHealthStatus);
    }

    internal static double SpeechLevel(bool speaking, bool meterAvailable, double audioLevel, bool animated,
        double phase)
    {
        if (!speaking) return 0;
        if (meterAvailable && double.IsFinite(audioLevel)) return Math.Clamp(audioLevel, 0, 1);
        return animated ? .15 + .1 * Math.Sin(phase * 3) : .15;
    }

    private static object CoercePreset(DependencyObject target, object value)
    {
        if (value is not string preset || preset is not ("core" or "aether-9000"))
            throw new ArgumentException("AETHER presence preset must be 'core' or 'aether-9000'.", nameof(value));
        return preset;
    }

    private static void PresenceChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var presence = (AetherPresence)target;
        presence.InvalidateVisual();
        presence.UpdateMotion();
    }

    private static void MotionChanged(DependencyObject target, DependencyPropertyChangedEventArgs args) =>
        ((AetherPresence)target).UpdateMotion();

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _shutdown = false;
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow is not null) _hostWindow.StateChanged += HostWindowStateChanged;
        SkinCatalog.ThemeChanged += ThemeChanged;
        SystemParameters.StaticPropertyChanged += SystemMotionChanged;
        UpdateMotion();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        SkinCatalog.ThemeChanged -= ThemeChanged;
        SystemParameters.StaticPropertyChanged -= SystemMotionChanged;
        if (_hostWindow is not null) _hostWindow.StateChanged -= HostWindowStateChanged;
        _hostWindow = null;
        _shutdown = true;
        UpdateMotion();
    }

    private void UpdateMotion()
    {
        var visible = IsVisible && _hostWindow?.WindowState != WindowState.Minimized;
        var enabled = AnimationAllowed(IsLoaded, visible, MotionEnabled,
            SystemParameters.ClientAreaAnimation, _shutdown);
        if (enabled == _renderSubscribed) return;
        _renderSubscribed = enabled;
        if (enabled) CompositionTarget.Rendering += OnRendering;
        else CompositionTarget.Rendering -= OnRendering;
        InvalidateVisual();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        if (now - _lastFrame < Stopwatch.Frequency / 30) return;
        _lastFrame = now;
        InvalidateVisual();
    }

    private void ThemeChanged(object? sender, EventArgs e) => InvalidateVisual();

    private void HostWindowStateChanged(object? sender, EventArgs e) => UpdateMotion();

    private void SystemMotionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) UpdateMotion();
    }

    private Color ThemeAccent() =>
        TryFindResource("ModernAccent") is SolidColorBrush accent
            ? accent.Color : AetherActivityPalette.CyanColor;
}
