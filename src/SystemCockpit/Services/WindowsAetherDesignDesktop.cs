using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace SystemCockpit.Services;

internal sealed record AetherWindowsDesktopState(string? WallpaperPath, int? AppsUseLightTheme,
    int? SystemUsesLightTheme);
internal sealed record AetherWindowsDesktopCheckpoint(AetherDesignComponent Components,
    AetherWindowsDesktopState PriorState);

internal sealed class WindowsAetherDesignDesktop : IAetherDesignDesktop<AetherWindowsDesktopState>
{
    private const string PersonalizePath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string DesktopPath = @"Control Panel\Desktop";
    private const uint SetDesktopWallpaper = 20;
    private const uint UpdateIniFile = 0x01;
    private const uint SendChange = 0x02;
    private const int MaxWallpaperBytes = 8 * 1024 * 1024;
    private static readonly string WallpaperDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AetherCockpit", "DesignPackages");
    private static readonly string CheckpointPath = Path.Combine(WallpaperDirectory, "pending-checkpoint.json");
    private readonly AetherWindowsDesignCapabilities _capabilities;
    internal static bool HasPendingCheckpoint => File.Exists(CheckpointPath);

    internal WindowsAetherDesignDesktop(AetherWindowsDesignCapabilities? capabilities = null)
    {
        _capabilities = capabilities ?? WindowsDesignCapabilityDetector.Read();
    }

    internal AetherWindowsDesignCapabilities Capabilities => _capabilities;

    public AetherWindowsDesktopState Capture(AetherDesignComponent components)
    {
        ValidateComponents(components);
        DemandCapabilities(components);
        string? wallpaper = null;
        int? appsTheme = null;
        int? systemTheme = null;

        if (components.HasFlag(AetherDesignComponent.Wallpaper))
        {
            using var key = Registry.CurrentUser.OpenSubKey(DesktopPath, writable: false);
            wallpaper = key?.GetValue("Wallpaper", "") as string
                ?? throw new InvalidDataException("Der bisherige Desktophintergrund ist kein lesbarer Pfad.");
        }

        if (components.HasFlag(AetherDesignComponent.ColorMode))
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizePath, writable: false);
            if (key is not null)
            {
                appsTheme = ReadDword(key, "AppsUseLightTheme");
                systemTheme = ReadDword(key, "SystemUsesLightTheme");
            }
        }

        var state = new AetherWindowsDesktopState(wallpaper, appsTheme, systemTheme);
        SaveCheckpoint(new(components, state));
        return state;
    }

    public void Apply(AetherDesignChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var components = (change.WallpaperPng.HasValue ? AetherDesignComponent.Wallpaper : AetherDesignComponent.None) |
            (change.ColorMode.HasValue ? AetherDesignComponent.ColorMode : AetherDesignComponent.None);
        DemandCapabilities(components);
        if (change.WallpaperPng is { } wallpaper)
            SetWallpaper(WriteWallpaper(wallpaper.Span));
        if (change.ColorMode is { } colorMode)
            SetColorMode(colorMode);
    }

    public void Restore(AetherDesignComponent components, AetherWindowsDesktopState priorState)
    {
        ArgumentNullException.ThrowIfNull(priorState);
        ValidateComponents(components);
        if (components.HasFlag(AetherDesignComponent.Wallpaper))
            SetWallpaper(priorState.WallpaperPath ?? "");
        if (components.HasFlag(AetherDesignComponent.ColorMode))
        {
            RestoreDword("AppsUseLightTheme", priorState.AppsUseLightTheme);
            RestoreDword("SystemUsesLightTheme", priorState.SystemUsesLightTheme);
            VerifyColorMode(priorState.AppsUseLightTheme, priorState.SystemUsesLightTheme);
            BroadcastThemeChange();
        }
        if (HasPendingCheckpoint) File.Delete(CheckpointPath);
    }

    internal bool RestorePendingCheckpoint()
    {
        if (!HasPendingCheckpoint) return false;
        var checkpoint = ReadCheckpoint();
        Restore(checkpoint.Components, checkpoint.PriorState);
        return true;
    }

    internal void DiscardPendingCheckpoint()
    {
        if (!HasPendingCheckpoint)
            throw new InvalidOperationException("Kein gespeicherter Desktop-Rückweg vorhanden.");
        ReadCheckpoint();
        File.Delete(CheckpointPath);
    }

    private static void SaveCheckpoint(AetherWindowsDesktopCheckpoint checkpoint)
    {
        if (HasPendingCheckpoint)
            throw new InvalidOperationException("Ein früherer Desktop-Rückweg muss zuerst wiederhergestellt werden.");
        Directory.CreateDirectory(WallpaperDirectory);
        string temporaryPath = CheckpointPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(checkpoint);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, CheckpointPath);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static AetherWindowsDesktopCheckpoint ReadCheckpoint()
    {
        var info = new FileInfo(CheckpointPath);
        if (info.Length is <= 0 or > 65536)
            throw new InvalidDataException("Der gespeicherte Desktop-Rückweg hat eine ungültige Größe.");
        var checkpoint = JsonSerializer.Deserialize<AetherWindowsDesktopCheckpoint>(File.ReadAllBytes(CheckpointPath))
            ?? throw new InvalidDataException("Der gespeicherte Desktop-Rückweg ist leer.");
        ValidateComponents(checkpoint.Components);
        var state = checkpoint.PriorState ?? throw new InvalidDataException("Der gespeicherte Desktopzustand fehlt.");
        if (checkpoint.Components.HasFlag(AetherDesignComponent.Wallpaper) &&
                (state.WallpaperPath is null || state.WallpaperPath.Length > 32768 ||
                 state.WallpaperPath.Length > 0 && !Path.IsPathRooted(state.WallpaperPath)) ||
            !checkpoint.Components.HasFlag(AetherDesignComponent.Wallpaper) && state.WallpaperPath is not null ||
            !checkpoint.Components.HasFlag(AetherDesignComponent.ColorMode) &&
                (state.AppsUseLightTheme is not null || state.SystemUsesLightTheme is not null))
            throw new InvalidDataException("Der gespeicherte Desktop-Rückweg enthält ungültige Komponentenwerte.");
        return checkpoint;
    }

    private static void SetColorMode(AetherDesignColorMode mode)
    {
        using var key = Registry.CurrentUser.CreateSubKey(PersonalizePath, writable: true)
            ?? throw new IOException("Windows-Personalisierungseinstellungen können nicht geöffnet werden.");
        int value = mode == AetherDesignColorMode.Light ? 1 : 0;
        key.SetValue("AppsUseLightTheme", value, RegistryValueKind.DWord);
        key.SetValue("SystemUsesLightTheme", value, RegistryValueKind.DWord);
        if (ReadDword(key, "AppsUseLightTheme") != value ||
            ReadDword(key, "SystemUsesLightTheme") != value)
            throw new IOException("Windows hat den angeforderten Farbmodus nicht übernommen.");
        BroadcastThemeChange();
    }

    private static void RestoreDword(string name, int? value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(PersonalizePath, writable: true)
            ?? throw new IOException("Windows-Personalisierungseinstellungen können nicht geöffnet werden.");
        if (value is { } existing)
            key.SetValue(name, existing, RegistryValueKind.DWord);
        else
            key.DeleteValue(name, throwOnMissingValue: false);
    }

    private static void VerifyColorMode(int? appsTheme, int? systemTheme)
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizePath, writable: false)
            ?? throw new IOException("Windows-Personalisierungseinstellungen konnten nach der Wiederherstellung nicht gelesen werden.");
        if (ReadDword(key, "AppsUseLightTheme") != appsTheme ||
            ReadDword(key, "SystemUsesLightTheme") != systemTheme)
            throw new IOException("Windows hat den wiederhergestellten Farbmodus nicht übernommen.");
    }

    private static int? ReadDword(RegistryKey key, string name)
    {
        if (key.GetValue(name) is null) return null;
        if (key.GetValueKind(name) != RegistryValueKind.DWord)
            throw new InvalidDataException($"Windows-Personalisierungswert {name} hat einen unerwarteten Typ.");
        return (int)key.GetValue(name)!;
    }

    private static string WriteWallpaper(ReadOnlySpan<byte> png)
    {
        if (png.IsEmpty || png.Length > MaxWallpaperBytes)
            throw new InvalidDataException("Das ausgewählte Wallpaper hat eine ungültige Größe.");
        Directory.CreateDirectory(WallpaperDirectory);
        var digest = Convert.ToHexString(SHA256.HashData(png));
        var path = Path.Combine(WallpaperDirectory, digest + ".png");
        if (File.Exists(path))
        {
            using var existing = File.OpenRead(path);
            if (existing.Length > MaxWallpaperBytes ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(existing), Convert.FromHexString(digest)))
                throw new InvalidDataException("Vorhandene Wallpaperdatei stimmt nicht mit ihrer Inhaltsidentität überein.");
        }
        else
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(png);
            stream.Flush(flushToDisk: true);
        }
        return path;
    }

    private static void SetWallpaper(string path)
    {
        if (!SystemParametersInfo(SetDesktopWallpaper, 0, path, UpdateIniFile | SendChange))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Der Windows-Desktophintergrund konnte nicht gesetzt werden.");
        using var key = Registry.CurrentUser.OpenSubKey(DesktopPath, writable: false);
        var applied = key?.GetValue("Wallpaper", "") as string ?? "";
        if (!string.Equals(applied, path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Windows hat den angeforderten Desktophintergrund nicht übernommen.");
    }

    private static void BroadcastThemeChange()
    {
        if (SendMessageTimeout(new IntPtr(0xffff), 0x001A, IntPtr.Zero, "ImmersiveColorSet",
                0x0002, 2000, out _) == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Die Windows-Farbmodusänderung konnte nicht bekannt gemacht werden.");
    }

    private static void ValidateComponents(AetherDesignComponent components)
    {
        if (components == AetherDesignComponent.None ||
            (components & ~(AetherDesignComponent.Wallpaper | AetherDesignComponent.ColorMode)) != 0)
            throw new ArgumentOutOfRangeException(nameof(components));
    }

    private void DemandCapabilities(AetherDesignComponent components)
    {
        if (!_capabilities.Windows1125H2OrLater)
            throw new NotSupportedException(
                $"Die AETHER-Personalisierung erfordert Windows 11 25H2 oder höher; erkannt wurde Build {_capabilities.WindowsBuild}.");
        if (!_capabilities.Allows(components))
            throw new NotSupportedException("Die ausgewählte Windows-Personalisierungsfunktion ist auf diesem System nicht verfügbar.");
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", CharSet = CharSet.Unicode,
        SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, string value, uint flags);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode,
        SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam,
        string lParam, uint flags, uint timeout, out IntPtr result);
}
