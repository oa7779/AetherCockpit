using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;
using SystemCockpit.Services;

internal static class NemotronProductProviderTests
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }

    internal static async Task<int> RunAsync()
    {
        var assertions = 0;
        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidDataException("Nemotron product provider: " + message);
        }
        var model = new FabricModel(AetherV2ProductSemanticCheck.QualifiedModelId, "fixture", "Nemotron", "Q4_K_M",
            "fixture", new Uri("https://example.invalid"), AetherV2ProductSemanticCheck.QualifiedModelDigest,
            ["en"], 8192, 0, 0, FabricTrust.OperatorApproved, true, true, true, "fixture");
        var prompt = "{\"statements\":[],\"allowedRecommendationIds\":[]}";
        var request = new FabricRequest(1, Guid.NewGuid(), AetherV2SemanticContract.Task, "en", prompt,
            AetherV2SemanticContract.HashFor(prompt), model.Id, 8192, 4096, 120, DataClassification.Normal)
            { Think = false };
        var calls = 0;
        var owned = true;
        var complete = true;
        var returnedModel = model.Id;
        using var client = new HttpClient(new Handler(async (message, token) =>
        {
            calls++;
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
            Check(body.RootElement.GetProperty("model").GetString() == model.Id &&
                body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() == AetherV2SemanticContract.Instruction &&
                body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() == prompt &&
                body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean() == false &&
                body.RootElement.GetProperty("response_format").GetProperty("type").GetString() == "json_schema" &&
                body.RootElement.GetProperty("max_tokens").GetInt32() == 4096,
                "The qualified request body must be preserved.");
            var chunk = JsonSerializer.Serialize(new
            {
                model = returnedModel,
                choices = new[] { new { delta = new { content = "{\"statements\":[]}" }, finish_reason = (string?)null } }
            });
            var final = JsonSerializer.Serialize(new
            {
                model = returnedModel, choices = new[] { new { delta = new { }, finish_reason = "stop" } }
            });
            var content = $"data: {chunk}\n\ndata: {final}\n\n" + (complete ? "data: [DONE]\n\n" : "");
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(content, Encoding.UTF8, "text/event-stream") };
        })) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new NemotronProductProvider(client, new Uri("http://127.0.0.1:11973/"), () => owned);
        var response = await provider.InferAsync(model, request, CancellationToken.None);
        Check(calls == 1 && provider.RequestsSent == 1 && provider.ResponseReceived &&
            response.Json == "{\"statements\":[]}" && response.DoneReason == "stop",
            "One request returns the complete structured response.");

        owned = false;
        var failed = false;
        try { await provider.InferAsync(model, request, CancellationToken.None); }
        catch (InvalidOperationException) { failed = true; }
        Check(failed && calls == 1, "A foreign listener cannot receive a request.");

        owned = true;
        complete = false;
        failed = false;
        try { await provider.InferAsync(model, request, CancellationToken.None); }
        catch (InvalidDataException) { failed = true; }
        Check(failed && calls == 2, "A truncated stream is rejected without retry.");

        complete = true;
        returnedModel = "unqualified";
        failed = false;
        try { await provider.InferAsync(model, request, CancellationToken.None); }
        catch (InvalidDataException) { failed = true; }
        Check(failed && calls == 3, "A different server model identity is rejected.");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, port);
            using var accepted = await listener.AcceptTcpClientAsync();
            var clientPort = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
            Check(LocalOllamaRuntime.IsLoopbackConnectionOwnedBy(port, clientPort, Environment.ProcessId) &&
                !LocalOllamaRuntime.IsLoopbackConnectionOwnedBy(port, clientPort, int.MaxValue) &&
                !LocalOllamaRuntime.IsLoopbackConnectionOwnedBy(port, clientPort == 65535 ? clientPort - 1 : clientPort + 1,
                    Environment.ProcessId),
                "The connected socket must match the server PID and both ports.");
        }
        finally { listener.Stop(); }
        return assertions;
    }
}
