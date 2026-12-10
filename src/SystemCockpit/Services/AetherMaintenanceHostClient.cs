using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using AetherOperations.Shared;

namespace SystemCockpit.Services;

internal sealed class AetherMaintenanceHostClient : IAetherWindowsRestartHandler
{
    private readonly AetherIntegrityVerifier _integrityVerifier;

    internal AetherMaintenanceHostClient(AetherIntegrityVerifier? integrityVerifier = null) =>
        _integrityVerifier = integrityVerifier ?? AetherIntegrityVerifier.ForCurrentApplication();

    public Task<bool> RequestRestartAsync(string reason, CancellationToken token) =>
        RequestWindowsRestartAsync(reason, token);

    private async Task<bool> RequestWindowsRestartAsync(string reason, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(reason) ||
            reason.Length > AetherMaintenanceProtocol.MaximumReasonLength ||
            reason.Any(char.IsControl))
            throw new ArgumentException("Neustartgrund muss begrenzt und ohne Steuerzeichen sein.",
                nameof(reason));

        var hostComponents = new[]
        {
            "aether-maintenance-host",
            "aether-maintenance-host-entry",
            "aether-maintenance-host-deps",
            "aether-maintenance-host-runtime",
            "aether-maintenance-shared-protocol"
        };
        var integrity = await _integrityVerifier.VerifyAsync(fullHash: false, token,
                forceFreshComponents: hostComponents.ToHashSet(StringComparer.Ordinal))
            .ConfigureAwait(false);
        var manifest = integrity.Artifacts.SingleOrDefault(item =>
            item.ComponentId == "active-component-manifest");
        if (manifest is null || manifest.Result != AetherIntegrityResult.Verified ||
            !string.Equals(integrity.ManifestSha256, AetherIntegrityVerifier.TrustedManifestSha256,
                StringComparison.OrdinalIgnoreCase) ||
            hostComponents.Any(componentId => integrity.Artifacts.SingleOrDefault(item =>
                item.ComponentId == componentId) is not { Result: AetherIntegrityResult.Verified }))
            throw new InvalidDataException(
                "MaintenanceHostTrustFailed: Manifest oder ein Host-Artefakt wurde nicht verifiziert.");

        var hostPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "AetherMaintenanceHost.exe"));
        var requestId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var request = new AetherMaintenanceRequest(
            AetherMaintenanceProtocol.CurrentVersion,
            requestId,
            Guid.NewGuid(),
            "windows.restart",
            AetherMaintenanceProtocol.RestartActionVersion,
            now,
            now + AetherMaintenanceProtocol.MaximumRequestLifetime,
            Guid.NewGuid(),
            integrity.ManifestVersion ??
                throw new InvalidDataException("Pinned maintenance manifest has no product version."),
            LocalApprovalPersisted: true,
            new AetherMaintenanceArguments(reason));
        var payload = AetherMaintenanceProtocol.SerializeRequest(request);
        var pipeId = Guid.NewGuid();
        var pipeName = "AetherMaintenance-" + pipeId.ToString("N");
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            AetherMaintenanceProtocol.MaximumMessageBytes,
            AetherMaintenanceProtocol.MaximumMessageBytes);
        using var pipeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var connected = pipe.WaitForConnectionAsync(pipeTimeout.Token);
        using var process = StartElevatedHost(hostPath, pipeId);
        if (process is null)
        {
            pipeTimeout.Cancel();
            return false;
        }

        await connected.ConfigureAwait(false);
        await WriteFrameAsync(pipe, payload, pipeTimeout.Token).ConfigureAwait(false);
        var responseBytes = await ReadFrameAsync(pipe, pipeTimeout.Token).ConfigureAwait(false);
        var response = JsonSerializer.Deserialize<AetherMaintenanceResponse>(responseBytes,
            AetherMaintenanceProtocol.JsonOptions) ??
            throw new InvalidDataException("Maintenance host returned an empty response.");
        ValidateResponse(request, response);
        await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15))
            .ConfigureAwait(false);

        return response.ResultClassification switch
        {
            AetherMaintenanceResultClassification.Scheduled => process.ExitCode == 0,
            AetherMaintenanceResultClassification.Cancelled when process.ExitCode == 2 => false,
            AetherMaintenanceResultClassification.Failed =>
                throw new InvalidOperationException(
                    $"AETHER Maintenance Host verification failed ({response.ErrorCode ?? "UnknownError"})."),
            _ => throw new InvalidDataException("Maintenance host returned an inconsistent result.")
        };
    }

    private static Process? StartElevatedHost(string hostPath, Guid pipeId)
    {
        var info = new ProcessStartInfo
        {
            FileName = hostPath,
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = AppContext.BaseDirectory
        };
        info.ArgumentList.Add("--pipe");
        info.ArgumentList.Add(pipeId.ToString("N"));
        try
        {
            return Process.Start(info) ??
                throw new InvalidOperationException("AETHER Maintenance Host could not be started.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return null;
        }
    }

    private static void ValidateResponse(AetherMaintenanceRequest request,
        AetherMaintenanceResponse response)
    {
        if (response.ProtocolVersion != AetherMaintenanceProtocol.CurrentVersion ||
            response.RequestId != request.RequestId ||
            response.CorrelationId != request.CorrelationId ||
            response.ActionId != request.ActionId ||
            response.StartedAt < request.RequestedAt ||
            response.CompletedAt < response.StartedAt ||
            !Enum.IsDefined(response.ResultClassification) ||
            !Enum.IsDefined(response.VerificationClassification) ||
            !Enum.IsDefined(response.RollbackClassification) ||
            string.IsNullOrWhiteSpace(response.RestartState) ||
            response.RestartState.Length > 128 ||
            response.ErrorCode is { Length: > 128 })
            throw new InvalidDataException("Maintenance host response failed correlation or schema validation.");
        if (response.ResultClassification == AetherMaintenanceResultClassification.Scheduled &&
            (response.VerificationClassification != AetherMaintenanceVerificationClassification.Verified ||
             response.RollbackClassification != AetherMaintenanceRollbackClassification.NotApplicable ||
             response.ErrorCode is not null || response.RestartState != "ScheduledWith60SecondDelay"))
            throw new InvalidDataException("Maintenance host did not verify the restart scheduling result.");
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        await ReadExactlyAsync(stream, header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > AetherMaintenanceProtocol.MaximumMessageBytes)
            throw new InvalidDataException("Maintenance response exceeds its protocol limit.");
        var payload = new byte[length];
        await ReadExactlyAsync(stream, payload, token).ConfigureAwait(false);
        return payload;
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] payload,
        CancellationToken token)
    {
        if (payload.Length is <= 0 or > AetherMaintenanceProtocol.MaximumMessageBytes)
            throw new InvalidDataException("Maintenance request exceeds its protocol limit.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer,
        CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("Maintenance host closed its response pipe.");
            offset += read;
        }
    }
}
