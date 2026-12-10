using System.Windows.Media;

namespace SystemCockpit.Services;

public enum AetherActivityState
{
    Idle,
    Thinking,
    InspectingSystem,
    ReadingData,
    ScanningHardware,
    ScanningNetwork,
    SearchingKnowledge,
    Diagnosing,
    Planning,
    ApplyingChange,
    Downloading,
    Installing,
    StartingService,
    StoppingService,
    Verifying,
    Repairing,
    WaitingForUser,
    Completed,
    Warning,
    Failed
}

public enum AetherPresenceState
{
    Offline,
    Deterministic,
    Loading,
    Ready,
    Analyzing,
    SemanticRendering,
    NemotronLoading,
    NemotronReady,
    NemotronChecking,
    SemanticAccepted,
    NemotronError,
    Stopping,
    Speaking,
    Fallback,
    Warning,
    Error
}

public static class AetherActivityPalette
{
    public const string CpuHex = "#39FF68";
    public const string CyanHex = "#24FFE3";
    public const string ScannerRedHex = "#FF243F";
    public const string WarningHex = "#FFCE54";
    public const string ErrorHex = "#FF576E";

    public static readonly Color CpuColor = Color.FromRgb(0x39, 0xFF, 0x68);
    public static readonly Color CyanColor = Color.FromRgb(0x24, 0xFF, 0xE3);
    public static readonly Color ScannerRedColor = Color.FromRgb(0xFF, 0x24, 0x3F);
    public static readonly SolidColorBrush CpuBrush = Frozen(CpuColor);
    public static readonly SolidColorBrush CyanBrush = Frozen(CyanColor);
    public static readonly SolidColorBrush ScannerRedBrush = Frozen(ScannerRedColor);
    public static readonly SolidColorBrush WarningBrush = Frozen(Color.FromRgb(0xFF, 0xCE, 0x54));
    public static readonly SolidColorBrush ErrorBrush = Frozen(Color.FromRgb(0xFF, 0x57, 0x6E));
    public static readonly SolidColorBrush SurfaceBrush = Frozen(Color.FromRgb(0x08, 0x12, 0x0E));

    public static SolidColorBrush For(AetherActivityState state) => state switch
    {
        AetherActivityState.Warning or AetherActivityState.WaitingForUser => WarningBrush,
        AetherActivityState.Failed => ErrorBrush,
        AetherActivityState.Completed => CpuBrush,
        _ => CyanBrush
    };

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
