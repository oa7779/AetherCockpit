using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AetherOperations.Intelligence;
using SystemCockpit.Services;

internal static class LocalOllamaRuntimeFixture
{
    internal static int Run()
    {
        var host = Environment.GetEnvironmentVariable(AetherLocalAiStoreContract.HostEnvironmentVariable);
        var store = Environment.GetEnvironmentVariable(AetherLocalAiStoreContract.EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(host) || !IPEndPoint.TryParse(host, out var endpoint) ||
            endpoint is null || !IPAddress.IsLoopback(endpoint.Address) ||
            string.IsNullOrWhiteSpace(store))
            return 2;
        var ownerPath = Path.Combine(Path.GetDirectoryName(store)!, AetherLocalAiStoreContract.OwnershipFileName);
        using var owner = JsonDocument.Parse(File.ReadAllText(ownerPath));
        var model = owner.RootElement.GetProperty("models").EnumerateArray().Single();
        var modelId = model.GetProperty("modelId").GetString()!;
        var digest = model.GetProperty("digest").GetString()!;
        Console.Out.Write(new string('O', 20_000));
        Console.Out.Flush();
        Console.Error.Write(new string('E', 20_000));
        Console.Error.WriteLine(" fixture OLLAMA_DEBUG=" +
            (Environment.GetEnvironmentVariable("OLLAMA_DEBUG") ?? "[unset]") +
            " OLLAMA_NUM_PARALLEL=" +
            (Environment.GetEnvironmentVariable("OLLAMA_NUM_PARALLEL") ?? "[unset]"));
        Console.Error.Flush();
        var listener = new TcpListener(endpoint.Address, endpoint.Port);
        listener.Start();
        while (true)
        {
            using var client = listener.AcceptTcpClient();
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var request = reader.ReadLine()?.Split(' ');
            if (request is not { Length: >= 2 }) return 3;
            string? header;
            while (!string.IsNullOrEmpty(header = reader.ReadLine())) { }
            var body = request[0] == "GET" && request[1] == "/api/version"
                ? "{\"version\":\"aether-runtime-fixture\"}"
                : request[0] == "GET" && request[1] == "/api/tags"
                    ? JsonSerializer.Serialize(new { models = new[] { new { name = modelId, digest = "sha256:" + digest } } })
                    : request[0] == "GET" && request[1] == "/api/ps"
                        ? JsonSerializer.Serialize(new { models = new[] { new { name = modelId, digest = "sha256:" + digest, size = 1L, size_vram = 0L } } })
                        : request[0] == "POST" && request[1] == "/api/generate"
                            ? Environment.GetEnvironmentVariable("AETHER_TEST_OLLAMA_GENERATE_ERROR") is { Length: > 0 } error
                                ? JsonSerializer.Serialize(new { error })
                                : JsonSerializer.Serialize(new { model = modelId, response = "", done = true })
                            : "{}";
            var bytes = Encoding.UTF8.GetBytes(body);
            var response = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
            stream.Write(response);
            stream.Write(bytes);
            stream.Flush();
        }
    }
}
