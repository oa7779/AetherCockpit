namespace AetherScreensaver;

internal enum SaverScene
{
    Motherboard,
    WindowsPreview
}

internal sealed class SaverSceneOrchestrator
{
    private readonly int _monitorCount;

    internal TimeSpan Interval => TimeSpan.FromSeconds(_monitorCount == 1 ? 60 : 30);

    internal SaverSceneOrchestrator(int monitorCount)
    {
        if (monitorCount < 1) throw new ArgumentOutOfRangeException(nameof(monitorCount));
        _monitorCount = monitorCount;
    }

    internal SaverScene ForMonitor(int monitorIndex, TimeSpan elapsed)
    {
        if ((uint)monitorIndex >= (uint)_monitorCount)
            throw new ArgumentOutOfRangeException(nameof(monitorIndex));

        var phase = Math.Max(0, elapsed.Ticks) / Interval.Ticks;
        if (_monitorCount == 1)
            return phase % 2 == 0 ? SaverScene.Motherboard : SaverScene.WindowsPreview;

        var offset = _monitorCount % 2 == 0 ? 0 : (int)(phase / 2 % _monitorCount);
        var relative = (monitorIndex - offset + _monitorCount) % _monitorCount;
        var boardCount = _monitorCount / 2;
        var motherboard = relative % 2 == 0 && relative < boardCount * 2;
        if (phase % 2 != 0) motherboard = !motherboard;
        return motherboard ? SaverScene.Motherboard : SaverScene.WindowsPreview;
    }
}
