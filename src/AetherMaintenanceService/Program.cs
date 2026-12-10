using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using AetherMaintenanceService.Core;

namespace AetherMaintenanceService;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--runtime-worker")
            return await AetherMaintenanceRuntimeWorker.RunAsync(args[1], args[2],
                CancellationToken.None).ConfigureAwait(false);
        if (args.Length != 0)
            return 64;

        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(options =>
            options.ServiceName = AetherMaintenanceServiceIdentity.ServiceName);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole();
        builder.Services.AddHostedService<AetherMaintenanceBackgroundService>();
        await builder.Build().RunAsync().ConfigureAwait(false);
        return 0;
    }
}
