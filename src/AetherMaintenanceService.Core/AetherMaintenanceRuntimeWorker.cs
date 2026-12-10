using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AetherMaintenanceService.Core;

internal sealed record AetherMaintenanceRuntimeWorkerHello(
    int ProtocolVersion,
    string Nonce,
    int ProcessId,
    string ProductVersion);

internal static class AetherMaintenanceRuntimeWorker
{
    private const byte HealthProbe = 1;
    private const byte HealthResponse = 2;
    private const int MaximumHelloBytes = 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    internal static async Task<int> RunAsync(string pipeName, string nonce,
        CancellationToken token)
    {
        if (!IsValidPipeName(pipeName) || !Guid.TryParseExact(nonce, "N", out _))
            return 64;

        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await pipe.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
            var executable = Environment.ProcessPath
                ?? throw new InvalidOperationException("Runtime worker executable path is unavailable.");
            var hello = new AetherMaintenanceRuntimeWorkerHello(1, nonce, Environment.ProcessId,
                FileVersionInfo.GetVersionInfo(executable).FileVersion ?? "unknown");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(hello, JsonOptions);
            if (bytes.Length is 0 or > MaximumHelloBytes)
                return 65;
            await WriteFrameAsync(pipe, bytes, token).ConfigureAwait(false);

            var request = new byte[1];
            var response = new byte[] { HealthResponse };
            while (!token.IsCancellationRequested)
            {
                var read = await pipe.ReadAsync(request, token).ConfigureAwait(false);
                if (read == 0) return 0;
                if (read != 1 || request[0] != HealthProbe) return 66;
                await pipe.WriteAsync(response, token).ConfigureAwait(false);
                await pipe.FlushAsync(token).ConfigureAwait(false);
            }
            return 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 67;
        }
        catch (TimeoutException)
        {
            return 67;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    internal static bool IsValidPipeName(string? value) =>
        value is { Length: > 32 and <= 80 } &&
        value.StartsWith("AetherRuntimeWorker-", StringComparison.Ordinal) &&
        Guid.TryParseExact(value.AsSpan("AetherRuntimeWorker-".Length), "N", out _);

    internal static async Task WriteFrameAsync(Stream stream, byte[] payload,
        CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    internal static async Task<byte[]> ReadFrameAsync(Stream stream, int maximumBytes,
        CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        await ReadExactlyAsync(stream, header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 || length > maximumBytes)
            throw new InvalidDataException("Runtime worker handshake exceeded its protocol limit.");
        var payload = new byte[length];
        await ReadExactlyAsync(stream, payload, token).ConfigureAwait(false);
        return payload;
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer,
        CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], token).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Runtime worker closed its handshake stream.");
            offset += read;
        }
    }
}
