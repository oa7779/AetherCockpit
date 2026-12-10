using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace SystemCockpit.Services;

public readonly record struct AetherWindowsDesignCapabilities(
    int WindowsBuild,
    bool Windows1125H2OrLater,
    bool WallpaperAvailable,
    bool ColorModeAvailable,
    bool ScreensaverInstalled,
    bool RollbackAvailable)
{
    public const int Windows1125H2Build = 26200;

    public bool Allows(AetherDesignComponent component)
    {
        if (component == AetherDesignComponent.None) return false;
        if (component.HasFlag(AetherDesignComponent.Wallpaper) && !WallpaperAvailable) return false;
        if (component.HasFlag(AetherDesignComponent.ColorMode) && !ColorModeAvailable) return false;
        return true;
    }

    internal static AetherWindowsDesignCapabilities FromBuild(int build, bool screensaverInstalled,
        bool wallpaperAvailable, bool colorModeAvailable)
    {
        var supported = build >= Windows1125H2Build;
        var wallpaper = supported && wallpaperAvailable;
        var color = supported && colorModeAvailable;
        return new(build, supported, wallpaper, color,
            screensaverInstalled, wallpaper || color);
    }
}

public static class WindowsDesignCapabilityDetector
{
    private const string CurrentVersionPath =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public static AetherWindowsDesignCapabilities Read() =>
        Read(isWindows: OperatingSystem.IsWindows(),
            build: Environment.OSVersion.Version.Build,
            appDirectory: AppContext.BaseDirectory,
            wallpaperAvailable: IsWallpaperReadable(),
            colorModeAvailable: IsColorModeReadable());

    internal static AetherWindowsDesignCapabilities Read(bool isWindows, int build,
        string appDirectory, bool wallpaperAvailable, bool colorModeAvailable)
    {
        if (isWindows)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(CurrentVersionPath, writable: false);
                if (key?.GetValue("CurrentBuildNumber") is string value &&
                    int.TryParse(value, out var registryBuild))
                    build = registryBuild;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                wallpaperAvailable = false;
                colorModeAvailable = false;
            }
        }

        var screensaver = File.Exists(Path.Combine(appDirectory, "AetherMainboard.scr"));
        return AetherWindowsDesignCapabilities.FromBuild(
            isWindows ? build : 0, screensaver, wallpaperAvailable, colorModeAvailable);
    }

    private static bool IsWallpaperReadable()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var buffer = new StringBuilder(260);
        return SystemParametersInfoW(SpiGetDesktopWallpaper, (uint)buffer.Capacity, buffer, 0);
    }

    private static bool IsColorModeReadable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            return OperatingSystem.IsWindows();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private const uint SpiGetDesktopWallpaper = 0x0073;
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", CharSet = CharSet.Unicode,
        SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint parameter,
        StringBuilder value, uint flags);
}
