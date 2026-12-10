using System.IO;
using System.Text.Json;

namespace SystemCockpit.Services;

internal sealed record ScreensaverPerformanceReport(
    string Id, DateTimeOffset ObservedAt, bool Resolved, string PreviousQuality,
    string Quality, double Fps, double P95Ms, double P99Ms, long PrivateBytes,
    int RenderTier, string Effect);

internal static class ScreensaverPerformanceJournal
{
    internal static string PathName => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AetherCockpit", "Screensaver", "performance-latest.json");

    internal static async Task WriteAsync(ScreensaverPerformanceReport report, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(PathName)!;
        Directory.CreateDirectory(directory);
        var temporary = PathName + "." + Environment.ProcessId + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(report), token).ConfigureAwait(false);
        File.Move(temporary, PathName, overwrite: true);
    }

    internal static ScreensaverPerformanceReport? Read()
    {
        if (!File.Exists(PathName)) return null;
        var json = File.ReadAllText(PathName);
        return JsonSerializer.Deserialize<ScreensaverPerformanceReport>(json);
    }
}
