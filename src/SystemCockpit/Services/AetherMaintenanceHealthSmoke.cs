using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SystemCockpit.Services;

internal static class AetherMaintenanceHealthSmoke
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    internal static bool IsRequested(string[] args) =>
        Array.Exists(args, arg => arg.Equals("--maintenance-health-smoke",
            StringComparison.OrdinalIgnoreCase));

    internal static async Task<int> RunAsync()
    {
        var checkedAtUtc = DateTimeOffset.UtcNow;
        AetherMaintenanceServiceHealth health;
        try
        {
            health = await new AetherMaintenanceServiceClient().ReadHealthAsync(
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException)
        {
            health = new(AetherMaintenanceServiceStatus.ServiceUnavailable, checkedAtUtc,
                false, false, false, null,
                "Der produktive Wartungsdienst-Health-Smoke konnte nicht ausgeführt werden.",
                null, ex.GetType().Name);
        }

        var result = new
        {
            schemaVersion = 1,
            action = "maintenance-health-read",
            status = health.Status.ToString(),
            checkedAtUtc = health.CheckedAtUtc,
            installed = health.Installed,
            running = health.Running,
            integrityVerified = health.IntegrityVerified,
            protocolVersion = health.ProtocolVersion,
            runtimeState = health.RuntimeState,
            errorCode = health.ErrorCode,
            ipcDiagnostic = health.IpcDiagnostic,
            summary = health.Summary
        };
        var json = JsonSerializer.Serialize(result, JsonOptions);
        var outputDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AetherCockpit");
        Directory.CreateDirectory(outputDirectory);
        var outputPath = Path.Combine(outputDirectory, "maintenance-health-smoke.json");
        var temporaryPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllTextAsync(temporaryPath, json).ConfigureAwait(false);
        if (File.Exists(outputPath))
            File.Delete(outputPath);
        File.Move(temporaryPath, outputPath);
        Console.WriteLine(json);

        return health.Status == AetherMaintenanceServiceStatus.Healthy ? 0 : 1;
    }
}
