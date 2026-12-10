using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SystemCockpit.Services;

internal sealed record AetherPerformanceState(bool Active, string Reason, DateTimeOffset ChangedAt,
    string ForegroundProcess, bool Manual);

internal sealed record AetherPerformanceSignals(bool? Fullscreen, bool? ListedApplication,
    bool? ExcludedApplication, double CpuPercent, double? GpuPercent, double MemoryUsedPercent);

internal sealed class PerformanceModeService
{
    private readonly Func<CockpitSettings> _settings;
    private readonly Action<AetherPerformanceState> _changed;
    private AetherPerformanceState _state = new(false, "AETHER arbeitet im Normalmodus.", DateTimeOffset.UtcNow, "", false);
    private bool _manual;
    private int _enterCandidates;
    private int _exitCandidates;
    private DateTimeOffset _lastChange;

    internal PerformanceModeService(Func<CockpitSettings> settings, Action<AetherPerformanceState> changed)
    {
        _settings = settings;
        _changed = changed;
    }

    internal AetherPerformanceState State => _state;
    internal void SetManual(bool active)
    {
        _manual = active;
        Transition(active, active ? "Manuell aktiviert" : "Manuelle Aktivierung beendet", manual: active);
    }

    internal AetherPerformanceState Observe(LiveSample sample)
    {
        var settings = _settings();
        if (settings.PerformanceMode == "disabled")
        {
            Transition(false, "Leistungsmodus deaktiviert");
            return _state;
        }
        if (settings.PerformanceMode == "manual" && !_manual)
        {
            Transition(false, "Nur manuelle Aktivierung");
            return _state;
        }
        var signals = ReadSignals(sample, settings);
        var workload = Evaluate(signals) &&
            (signals.ListedApplication == true || settings.PerformanceFullscreenDetection);
        ObserveDecision(workload, signals, settings);
        return _state;
    }

    internal static bool Evaluate(AetherPerformanceSignals signals) =>
        signals.ExcludedApplication == false &&
            (signals.ListedApplication == true ||
             signals.Fullscreen == true && (signals.CpuPercent >= 35 || signals.GpuPercent >= 35));

    private void ObserveDecision(bool workload, AetherPerformanceSignals signals, CockpitSettings settings)
    {
        if (_manual)
        {
            Transition(true, "Manuell aktiviert", manual: true);
            return;
        }
        if (workload)
        {
            _enterCandidates++;
            _exitCandidates = 0;
            if (_enterCandidates >= 3 && DateTimeOffset.UtcNow - _lastChange >= TimeSpan.FromSeconds(10))
                Transition(true, signals.ListedApplication == true
                    ? "Ausdrücklich ausgewählte Vollbild-/Leistungsanwendung"
                    : "Stabile Vollbild- und Lastsignale");
        }
        else
        {
            _exitCandidates++;
            _enterCandidates = 0;
            if (_exitCandidates >= 6 && DateTimeOffset.UtcNow - _lastChange >= TimeSpan.FromSeconds(20))
                Transition(false, "Last-/Vollbildsignale sind stabil abgeklungen");
        }
    }

    private void Transition(bool active, string reason, bool manual = false)
    {
        if (_state.Active == active && _state.Manual == manual && _state.Reason == reason) return;
        var process = ForegroundProcessName();
        _state = new(active, reason, DateTimeOffset.UtcNow, process, manual);
        _lastChange = _state.ChangedAt;
        _changed(_state);
    }

    private static AetherPerformanceSignals ReadSignals(LiveSample sample, CockpitSettings settings)
    {
        var fullscreen = IsForegroundFullscreen();
        var process = ForegroundProcessPath();
        var lower = process?.ToLowerInvariant();
        var listed = lower is null ? (bool?)null : settings.PerformanceApplications.Any(item =>
            Matches(lower, item));
        var excluded = lower is null ? (bool?)null : settings.PerformanceExclusions.Any(item =>
            Matches(lower, item));
        var memory = sample.MemoryTotalGb > 0 ? Math.Clamp(
            100 * sample.MemoryUsedGb / sample.MemoryTotalGb, 0, 100) : 0;
        var gpu = sample.Sensors.Where(sensor => sensor.Type == "Load" &&
            sensor.Hardware.Contains("GPU", StringComparison.OrdinalIgnoreCase)).Select(sensor => sensor.Value)
            .Where(value => value.HasValue).Select(value => value!.Value).DefaultIfEmpty().Max();
        return new(fullscreen, listed, excluded, sample.CpuPercent ?? 0, gpu >= 0 ? gpu : null, memory);
    }

    internal static bool Matches(string process, string entry)
    {
        var value = entry.Trim().ToLowerInvariant();
        if (value.Length == 0) return false;
        var normalizedProcess = process.Replace('/', '\\').ToLowerInvariant();
        if (value.Contains('\\') || value.Contains('/'))
        {
            var normalizedEntry = value.Replace('/', '\\');
            return normalizedProcess.Equals(normalizedEntry, StringComparison.Ordinal);
        }
        var executable = Path.GetFileName(normalizedProcess);
        return executable.Equals(value, StringComparison.Ordinal);
    }

    private static bool? IsForegroundFullscreen()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0 || !GetWindowRect(hwnd, out var rect)) return null;
        try
        {
            var screen = Screen.FromHandle(hwnd);
            return rect.Left <= screen.Bounds.Left && rect.Top <= screen.Bounds.Top &&
                rect.Right >= screen.Bounds.Right && rect.Bottom >= screen.Bounds.Bottom;
        }
        catch (Win32Exception) { return null; }
    }

    private static string ForegroundProcessName()
    {
        var path = ForegroundProcessPath();
        return path is null ? "" : Path.GetFileName(path);
    }

    private static string? ForegroundProcessPath()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out var pid) == 0 || pid <= 0) return null;
        try { using var process = Process.GetProcessById((int)pid); return process.MainModule?.FileName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
}
