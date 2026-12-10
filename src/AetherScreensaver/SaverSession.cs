using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SystemCockpit.Services;
using Screen = System.Windows.Forms.Screen;

namespace AetherScreensaver;

internal sealed class SaverSession(Application app, SaverArguments arguments) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<SaverWindow> _windows = [];
    private readonly DispatcherTimer _input = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _sceneTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly Stopwatch _sceneClock = new();
    private Task _poll = Task.CompletedTask;
    private uint? _lastInput;
    private readonly long _started = Environment.TickCount64;
    private bool _stopping;
    private CockpitSettings _settings = CockpitSettings.Load();
    private SaverPerformanceProfile? _profile;
    private SaverPerformanceMonitor? _performanceMonitor;
    private Task _guardianTask = Task.CompletedTask;
    private Task _stopTask = Task.CompletedTask;
    private readonly SemaphoreSlim _guardianGate = new(1, 1);
    private FullscreenSnapshotSource? _standaloneSource;
    private SaverSceneOrchestrator? _sceneOrchestrator;
    private readonly bool _performanceProof =
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AETHER_SAVER_PROOF"));

    internal void Start()
    {
        if (!DesktopScreensaverPolicy.IsCurrentUserEnabled())
        {
            Trace.TraceInformation("AETHER screensaver stopped because Windows Modern is selected.");
            app.Shutdown();
            return;
        }
        if (arguments.Mode != SaverMode.Fullscreen)
            throw new InvalidOperationException("Der Vollbild-Sitzungsdienst startet keine Vorschau- oder Konfigurationsinstanz.");
        var proofSingleMonitor =
            Environment.GetEnvironmentVariable("AETHER_SAVER_PROOF_SINGLE") == "1";
        var screens = (_settings.ScreensaverMultiMonitor && !proofSingleMonitor ? Screen.AllScreens :
            [Screen.PrimaryScreen ?? throw new InvalidOperationException("Kein Bildschirm vorhanden.")])
            .OrderBy(screen => screen.Bounds.Left).ThenBy(screen => screen.Bounds.Top).ToArray();
        _profile = SaverPerformanceProfile.Resolve(_settings, screens.Length);
        _sceneOrchestrator = new SaverSceneOrchestrator(screens.Length);
        _sceneClock.Restart();
        for (var index = 0; index < screens.Length; index++)
        {
            var window = new SaverWindow(screens[index].Bounds, arguments.Parent, _profile, index == 0);
            _windows.Add(window);
            window.Closed += (_, _) => Stop();
            window.SetScene(_sceneOrchestrator.ForMonitor(index, TimeSpan.Zero), animate: false);
            window.Present(Empty, null, DesktopUiText.Get("Saver.Loading"));
            window.Show();
        }
        if (arguments.Mode != SaverMode.Preview)
        {
            Mouse.OverrideCursor = Cursors.None;
            SystemEvents.DisplaySettingsChanged += ScreensChanged;
        }
        _input.Tick += CheckInput;
        _input.Start();
        _sceneTimer.Tick += UpdateScenes;
        _sceneTimer.Start();
        AttachMonitors();
        _poll = _profile.LiveData ? PollAsync() : Task.CompletedTask;
        if (!_profile.LiveData)
            foreach (var window in _windows)
                window.Present(Empty, null, "AETHER GRAFIKMODUS / KEINE SYSTEMDATENABFRAGEN");
    }

    private void UpdateScenes(object? sender, EventArgs e)
    {
        if (_stopping || _sceneOrchestrator is null) return;
        var elapsed = _sceneClock.Elapsed;
        var frame = (long)(elapsed.TotalMilliseconds / 50);
        for (var index = 0; index < _windows.Count; index++)
        {
            _windows[index].SetScene(_sceneOrchestrator.ForMonitor(index, elapsed));
            _windows[index].SetMainframeFrame(frame);
        }
    }

    internal static BoardSnapshot Empty => new([], DesktopUiText.Get("Saver.HardwarePending"),
        DesktopUiText.Get("Saver.InternetUnknown"), []);

    internal static bool SameHardware(BoardSnapshot a, BoardSnapshot b) =>
        a.Board == b.Board && a.Internet == b.Internet && a.Devices.SequenceEqual(b.Devices) &&
        a.Warnings.SequenceEqual(b.Warnings);

    private async Task PollAsync()
    {
        BoardSnapshot hardware = Empty;
        while (!_stop.IsCancellationRequested)
        {
            if (!DesktopScreensaverPolicy.IsCurrentUserEnabled())
            {
                await app.Dispatcher.InvokeAsync(Stop);
                break;
            }
            BoardFeedFrame? frame = null;
            var status = DesktopUiText.Get("Saver.Disconnected");
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                frame = await BoardLiveFeed.ReadAsync(deadline.Token);
                if (!BoardLiveFeed.IsFresh(frame, DateTimeOffset.UtcNow))
                    throw new InvalidDataException("AETHER-Messwerte sind veraltet.");
                if (!SameHardware(hardware, frame.Hardware)) hardware = frame.Hardware;
                status = $"AETHER LOKAL VERBUNDEN / {frame.Timestamp.ToLocalTime():HH:mm:ss} / LUEFTER UND DATENFLUSS SYMBOLISCH";
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or
                OperationCanceledException or JsonException or InvalidOperationException)
            {
                Trace.TraceWarning("AETHER Bildschirmschoner-Livefeed: {0}", ex.Message);
                frame = null;
                status += " / " + (ex is OperationCanceledException ? DesktopUiText.Get("Saver.ConnectionUnavailable") : ex.Message);
            }
            if (frame is null)
            {
                try
                {
                    _standaloneSource ??= new();
                    frame = await _standaloneSource.ReadAsync(_stop.Token);
                    hardware = frame.Hardware;
                    status = $"AETHER VOLLBILD / lokale Daten {frame.Timestamp:HH:mm:ss}";
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                    System.ComponentModel.Win32Exception or JsonException or TimeoutException)
                {
                    Trace.TraceError("AETHER Bildschirmschoner-Hardware: {0}", ex);
                    hardware = Empty with { Warnings = [ex.Message] };
                    status += " / Hardware: " + ex.Message;
                }
            }
            if (_stop.IsCancellationRequested) break;
            if (!DesktopScreensaverPolicy.IsCurrentUserEnabled())
            {
                await app.Dispatcher.InvokeAsync(Stop);
                break;
            }
            await app.Dispatcher.InvokeAsync(() =>
            {
                if (!_stop.IsCancellationRequested)
                    foreach (var window in _windows)
                        window.Present(hardware, frame, status);
            });
            try { await Task.Delay(_profile!.LiveInterval, _stop.Token); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
        }
    }

    private void CheckInput(object? sender, EventArgs e)
    {
        if (arguments.Mode == SaverMode.Preview)
        {
            if (_windows.Any(window => !window.ResizePreview())) Stop();
            return;
        }
        if (_performanceProof) return;
        var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        if (!GetLastInputInfo(ref info))
        {
            Trace.TraceError("GetLastInputInfo fehlgeschlagen: {0}", Marshal.GetLastWin32Error());
            Stop();
            return;
        }
        if (Environment.TickCount64 - _started < 1200) { _lastInput = info.Time; return; }
        if (_lastInput is { } previous && info.Time != previous) Stop();
        _lastInput = info.Time;
    }

    private void ScreensChanged(object? sender, EventArgs e) => app.Dispatcher.BeginInvoke(Stop);

    private void AttachMonitors()
    {
        if (_profile is null) return;
        _performanceMonitor = new SaverPerformanceMonitor(_profile, _settings.ScreensaverLogPerformance);
        _performanceMonitor.Sampled += sample =>
        {
            if (!app.Dispatcher.HasShutdownStarted)
                app.Dispatcher.BeginInvoke(() =>
                {
                    foreach (var window in _windows)
                        window.UpdatePerformance(sample, _settings.ScreensaverShowFps);
                });
        };
        _performanceMonitor.BudgetExceeded += sample =>
            app.Dispatcher.BeginInvoke(() => _guardianTask =
                QueueGuardianAsync(() => RecordPerformanceBudgetAsync(sample)));
    }

    private async Task RecordPerformanceBudgetAsync(SaverPerformanceSample sample)
    {
        if (_stopping || _profile is null) return;
        try
        {
            var observed = DateTimeOffset.UtcNow;
            await ScreensaverPerformanceJournal.WriteAsync(new(
                "SCR-" + Guid.NewGuid().ToString("N").ToUpperInvariant(), observed, false, _profile.Quality.ToString(),
                _profile.Quality.ToString(), sample.Fps, sample.P95FrameMilliseconds,
                sample.P99FrameMilliseconds, sample.PrivateBytes, RenderCapability.Tier >> 16,
                "Vollständiger AETHER-Renderer beibehalten; Budgetüberschreitung zur technischen Profilierung gemeldet."),
                _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.Text.Json.JsonException)
        {
            Trace.TraceError("AETHER Bildschirmschoner-Leistungsfall konnte nicht gespeichert werden: {0}", ex);
        }
    }

    private async Task QueueGuardianAsync(Func<Task> operation)
    {
        try { await _guardianGate.WaitAsync(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
        try { await operation().ConfigureAwait(false); }
        finally { _guardianGate.Release(); }
    }

    private async void Stop()
    {
        if (_stopping) return;
        _stopTask = StopAsync();
        await _stopTask;
    }

    private async Task StopAsync()
    {
        _stopping = true;
        Trace.TraceInformation("AETHER Bildschirmschoner wird beendet.");
        _input.Stop();
        _sceneTimer.Stop();
        _stop.Cancel();
        await Task.WhenAll(_poll, _guardianTask);
        Trace.TraceInformation("AETHER Bildschirmschoner: Datenabfragen beendet.");
        foreach (var window in _windows) window.Close();
        app.Shutdown();
    }

    public void Dispose()
    {
        _stopping = true;
        _input.Stop();
        _sceneTimer.Stop();
        _sceneTimer.Tick -= UpdateScenes;
        SystemEvents.DisplaySettingsChanged -= ScreensChanged;
        Mouse.OverrideCursor = null;
        _stop.Cancel();
        _performanceMonitor?.Dispose();
        _standaloneSource?.Dispose();
        _standaloneSource = null;
        _performanceMonitor = null;
        foreach (var window in _windows.ToArray()) window.Close();
        _stop.Dispose();
        _guardianGate.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size, Time; }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLastInputInfo(ref LastInput info);
}
