using System.Net;
using System.Net.Http;
using System.Text;
using SystemCockpit.Services;

internal static class ManagerReportingRecoveryTests
{
    private static int _checks;
    private static void Check(bool value, string message)
    { _checks++; if (!value) throw new InvalidOperationException("Guardian AETHER-Server: " + message); }

    internal static int Run()
    {
        _checks = 0;
        var handlersCreated = 0;
        var requests = new List<(Uri? Uri, string? Authorization)>();
        using (var service = new ManagerReportingService(_ => { },
                   _ => Task.FromResult<string?>("fixture-device-token"),
                   () =>
                   {
                       handlersCreated++;
                       return new StatusHandler(request =>
                       {
                           requests.Add((request.RequestUri, request.Headers.Authorization?.ToString()));
                           return new HttpResponseMessage(HttpStatusCode.OK)
                           {
                               Content = new StringContent(
                                   "{\"id\":\"11111111-1111-1111-1111-111111111111\",\"machineName\":\"fixture\",\"cockpitVersion\":\"1\",\"state\":\"approved\",\"enrolledAt\":\"2026-01-01T00:00:00Z\",\"lastReportAt\":null}",
                                   Encoding.UTF8, "application/json")
                           };
                       });
                   }))
        {
            service.Configure(new CockpitSettings
            {
                ManagerClientMode = true,
                ManagerReportingEnabled = true,
                ManagerServerUrl = "https://manager.aether.invalid/"
            });
            var result = service.ReconnectAetherServerAsync(CancellationToken.None).GetAwaiter().GetResult();
            Check(result.Connected && result.ServerState == "approved",
                "rebuilds the dedicated AETHER HTTP client and verifies an authenticated approved server status");
            Check(handlersCreated == 2 && requests.Count == 1 &&
                requests[0].Uri == new Uri("https://manager.aether.invalid/api/v1/device") &&
                requests[0].Authorization == "Bearer fixture-device-token",
                "limits reconnection to the configured AETHER device endpoint and protected device token");
        }

        using (var disabled = new ManagerReportingService(_ => { },
                   _ => Task.FromResult<string?>("fixture-device-token"),
                   () => new StatusHandler(_ => throw new InvalidOperationException("Disabled manager must not send HTTP."))))
        {
            var result = disabled.ReconnectAetherServerAsync(CancellationToken.None).GetAwaiter().GetResult();
            Check(!result.Connected && result.ServerState is null,
                "does not connect when AETHER Manager reporting is not explicitly enabled");
        }
        return _checks;
    }

    private sealed class StatusHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }
}
