using System.Windows.Media;
using SystemCockpit.Services;

namespace AetherScreensaver;

internal enum SaverQuality { Saving, Balanced, Fluid }

internal sealed record SaverPerformanceProfile(SaverQuality Quality, int TargetFps,
    bool Animate, bool LiveData, TimeSpan LiveInterval)
{
    internal static SaverPerformanceProfile Resolve(CockpitSettings settings, int monitorCount) =>
        Resolve(settings, monitorCount, RenderCapability.Tier >> 16 < 2,
            System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus ==
                System.Windows.Forms.PowerLineStatus.Offline);

    internal static SaverPerformanceProfile Resolve(CockpitSettings settings, int monitorCount,
        bool softwareRendering, bool onBattery)
    {
        if (monitorCount < 1) throw new ArgumentOutOfRangeException(nameof(monitorCount));
        var quality = settings.ScreensaverPerformanceMode switch
        {
            "saving" => SaverQuality.Saving,
            "fluid" => SaverQuality.Fluid,
            "balanced" => SaverQuality.Balanced,
            _ => SaverQuality.Fluid
        };
        return ForQuality(quality, settings);
    }

    internal static SaverPerformanceProfile ForQuality(SaverQuality quality, CockpitSettings settings) =>
        quality switch
        {
            SaverQuality.Saving => new(quality, 15, false,
                true, TimeSpan.FromSeconds(5)),
            SaverQuality.Fluid => new(quality, 60, !settings.ScreensaverReduceAnimations,
                true, TimeSpan.FromMilliseconds(5000)),
            _ => new(quality, 30, !settings.ScreensaverReduceAnimations,
                true, TimeSpan.FromMilliseconds(2000))
        };

    internal SaverPerformanceProfile Downgrade(CockpitSettings settings) => this;
}
