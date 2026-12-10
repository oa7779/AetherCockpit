using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media;

namespace AetherScreensaver;

internal sealed record SaverPerformanceSample(double Fps, double P95FrameMilliseconds,
    double P99FrameMilliseconds,
    double ProcessCpuPercent, long WorkingSetBytes, long PrivateBytes, int Handles, int Threads,
    int Generation0, int Generation1, int Generation2, SaverQuality Quality, int RenderTier);

internal sealed class SaverPerformanceMonitor : IDisposable
{
    private readonly List<double> _frames = new(256);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Process _process = Process.GetCurrentProcess();
    private TimeSpan _previous;
    private long _lastReport;
    private TimeSpan _cpu;
    private int _violations;
    private bool _disposed;
    private SaverPerformanceProfile _profile;
    private readonly string? _proofPath;

    internal event Action<SaverPerformanceSample>? Sampled;
    internal event Action<SaverPerformanceSample>? BudgetExceeded;
    internal event Action<string>? Diagnostics;

    internal void UpdateProfile(SaverPerformanceProfile profile)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _violations = 0;
        _frames.Clear();
    }

    internal SaverPerformanceMonitor(SaverPerformanceProfile profile, bool logDiagnostics)
    {
        _profile = profile;
        _proofPath = ReadProofPath();
        _cpu = _process.TotalProcessorTime;
        if (logDiagnostics)
            Diagnostics += message => Trace.TraceInformation("AETHER Bildschirmschoner-Leistung: {0}", message);
        CompositionTarget.Rendering += Rendering;
    }

    private void Rendering(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (_previous != TimeSpan.Zero && now > _previous)
        {
            var elapsed = (now - _previous).TotalMilliseconds;
            if (elapsed > 0 && elapsed < 1000)
                _frames.Add(elapsed);
        }
        _previous = now;
        var nowMilliseconds = _clock.ElapsedMilliseconds;
        var reportDuration = nowMilliseconds - _lastReport;
        if (reportDuration < 5000) return;
        _lastReport = nowMilliseconds;

        _process.Refresh();
        var cpu = _process.TotalProcessorTime;
        var cpuMs = (cpu - _cpu).TotalMilliseconds;
        _cpu = cpu;
        var duration = Math.Max(1, reportDuration);
        var sorted = _frames.Order().ToArray();
        var p95 = sorted.Length == 0 ? 0 : sorted[(int)Math.Ceiling((sorted.Length - 1) * .95)];
        var p99 = sorted.Length == 0 ? 0 : sorted[(int)Math.Ceiling((sorted.Length - 1) * .99)];
        var fps = sorted.Length == 0 ? 0 : 1000 / Math.Max(.01, _frames.Average());
        var sample = new SaverPerformanceSample(fps, p95, p99,
            100 * cpuMs / duration / Math.Max(1, Environment.ProcessorCount),
            _process.WorkingSet64, _process.PrivateMemorySize64, _process.HandleCount, _process.Threads.Count,
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), _profile.Quality,
            RenderCapability.Tier >> 16);
        _frames.Clear();
        Sampled?.Invoke(sample);
        if (_proofPath is not null)
            File.AppendAllText(_proofPath, JsonSerializer.Serialize(sample) + Environment.NewLine);
        Diagnostics?.Invoke($"{sample.Quality}: {sample.Fps:0.0} fps, p95 {sample.P95FrameMilliseconds:0.0} ms, " +
            $"p99 {sample.P99FrameMilliseconds:0.0} ms, " +
            $"{sample.ProcessCpuPercent:0.0}% CPU, {sample.PrivateBytes / 1048576d:0.0} MiB privat, " +
            $"{sample.Handles} Handles, {sample.Threads} Threads.");
        var budget = 1000d / _profile.TargetFps;
        if (p95 > budget * 2.25)
            _violations++;
        else
            _violations = Math.Max(0, _violations - 1);
        if (_violations >= 4)
        {
            _violations = 0;
            BudgetExceeded?.Invoke(sample);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CompositionTarget.Rendering -= Rendering;
        _process.Dispose();
        _frames.Clear();
    }

    private static string? ReadProofPath()
    {
        var path = Environment.GetEnvironmentVariable("AETHER_SAVER_PROOF");
        if (string.IsNullOrWhiteSpace(path)) return null;
        var full = Path.GetFullPath(path);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        if (!full.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(full).StartsWith("AetherSaverProof-", StringComparison.Ordinal))
            throw new InvalidOperationException("Leistungsnachweisdatei muss im temporären AETHER-Prüfbereich liegen.");
        return full;
    }
}
