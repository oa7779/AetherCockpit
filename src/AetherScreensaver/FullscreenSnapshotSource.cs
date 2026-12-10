using System.Diagnostics;
using SystemCockpit;
using SystemCockpit.Services;

namespace AetherScreensaver;

internal sealed class FullscreenSnapshotSource : IDisposable
{
    private readonly NativeMetrics _metrics = new();
    private readonly HardwareSensors _sensors = new();
    private BoardSnapshot _hardware = SaverSession.Empty;
    private DateTimeOffset _hardwareRefreshedAt = DateTimeOffset.MinValue;
    private bool _opened;

    internal async Task<BoardFeedFrame> ReadAsync(CancellationToken token)
    {
        if (!_opened)
        {
            await Task.Run(_sensors.Open, token).ConfigureAwait(false);
            _opened = true;
        }
        if (DateTimeOffset.UtcNow - _hardwareRefreshedAt >= TimeSpan.FromMinutes(1))
        {
            _hardware = await HardwareTopology.ReadAsync(token).ConfigureAwait(false);
            _hardwareRefreshedAt = DateTimeOffset.UtcNow;
        }
        var (sample, sensors) = await Task.Run(() =>
        {
            var live = _metrics.Read();
            var values = _sensors.Read();
            return (live, values);
        }, token).ConfigureAwait(false);
        var cpu = sample.CpuPercent?.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) ?? "--";
        var gpu = sensors.Where(IsGpuLoad).Select(s => s.Value).Where(v => v.HasValue)
            .Select(v => v!.Value).ToArray();
        var cpuTemperature = SensorText(sensors, "CPU", "Temperature");
        return new BoardFeedFrame(DateTimeOffset.UtcNow, _hardware, cpu, sample.MemoryPercent.ToString("0.0",
                System.Globalization.CultureInfo.InvariantCulture), gpu.Length > 0 ? gpu.Max().ToString("0.0",
                System.Globalization.CultureInfo.InvariantCulture) : "--",
            (sample.DownloadMbps ?? 0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            sample.UploadMbps, cpuTemperature, true, sensors.ToArray(), "auto");
    }

    private static bool IsGpuLoad(SensorReading sensor) =>
        sensor.Type == "Load" && sensor.Hardware.Contains("GPU", StringComparison.OrdinalIgnoreCase);

    private static string SensorText(IReadOnlyList<SensorReading> sensors, string hardware, string type) =>
        sensors.FirstOrDefault(sensor =>
            sensor.Type == type && sensor.Hardware.Contains(hardware, StringComparison.OrdinalIgnoreCase) &&
            sensor.Value.HasValue)?.Display ?? "--";

    public void Dispose() => _sensors.Dispose();
}
