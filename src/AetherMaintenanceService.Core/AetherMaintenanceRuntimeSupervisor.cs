using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using AetherOperations.Shared;

namespace AetherMaintenanceService.Core;

internal sealed record AetherMaintenanceRuntimeSnapshot(
    bool Available,
    string State,
    int? ProcessId,
    string? ErrorCode);

internal sealed record AetherMaintenanceRuntimeRecovery(
    bool PreconditionPassed,
    bool Verified,
    bool RecoveryVerified,
    int? ProcessId,
    string? ErrorCode);

internal sealed class AetherMaintenanceRuntimeSupervisor : IAsyncDisposable
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);
    private readonly string _workerExecutable;
    private readonly SecurityIdentifier? _workerPipeSid;
    private readonly Func<string, CancellationToken, Task> _workerExecutableVerifier;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private NamedPipeServerStream? _pipe;
    private DateTime? _processStartUtc;
    private bool _disposed;

    internal AetherMaintenanceRuntimeSupervisor(string? workerExecutable = null,
        SecurityIdentifier? workerPipeSid = null,
        Func<string, CancellationToken, Task>? workerExecutableVerifier = null)
    {
        _workerExecutable = Path.GetFullPath(workerExecutable ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("Maintenance service executable path is unavailable."));
        if (!File.Exists(_workerExecutable))
            throw new FileNotFoundException("Maintenance runtime worker executable is missing.",
                _workerExecutable);
        _workerPipeSid = workerPipeSid;
        _workerExecutableVerifier = workerExecutableVerifier ??
            AetherMaintenanceCallerVerifier.VerifyServiceWorkerAsync;
    }

    internal async Task<AetherMaintenanceRuntimeSnapshot> ReadHealthAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await ProbeCoreAsync(token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task<AetherMaintenanceRuntimeRecovery> RecoverAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var before = await ProbeCoreAsync(token).ConfigureAwait(false);
            if (before.Available)
                return new(false, false, false, before.ProcessId, "PRECONDITION_HEALTHY");

            if (_process is not null)
            {
                if (!_process.HasExited &&
                    !TryValidateOwnedProcess(_process, _processStartUtc, out _))
                    return new(true, false, false, null, "OWNED_PROCESS_IDENTITY_UNCERTAIN");
                if (!_process.HasExited)
                    await StopProcessAsync(_process, token).ConfigureAwait(false);
                _process.Dispose();
                _process = null;
                _processStartUtc = null;
            }
            if (_pipe is not null)
            {
                await _pipe.DisposeAsync().ConfigureAwait(false);
                _pipe = null;
            }

            try
            {
                await StartWorkerCoreAsync(token).ConfigureAwait(false);
                var after = await ProbeCoreAsync(token).ConfigureAwait(false);
                return after.Available
                    ? new(true, true, true, after.ProcessId, null)
                    : await RecoverFailedStartAsync(after, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                var cleanup = await StopFailedWorkerAsync(token).ConfigureAwait(false);
                return new(true, false, cleanup,
                    _process is { HasExited: false } ? _process.Id : null,
                    cleanup ? ErrorCode(ex) : "RECOVERY_CLEANUP_FAILED");
            }
        }
        finally { _gate.Release(); }
    }

    internal async Task StartAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if ((await ProbeCoreAsync(token).ConfigureAwait(false)).Available) return;
            await StartWorkerCoreAsync(token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_pipe is not null)
            {
                await _pipe.DisposeAsync().ConfigureAwait(false);
                _pipe = null;
            }
            if (_process is not null)
            {
                if (TryValidateOwnedProcess(_process, _processStartUtc, out _))
                    await StopProcessAsync(_process, CancellationToken.None).ConfigureAwait(false);
                _process.Dispose();
                _process = null;
                _processStartUtc = null;
            }
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await StopAsync().ConfigureAwait(false);
        _disposed = true;
        _gate.Dispose();
    }

    private async Task<AetherMaintenanceRuntimeSnapshot> ProbeCoreAsync(CancellationToken token)
    {
        if (_process is null || _pipe is null)
            return new(false, "Unavailable", null, "RUNTIME_WORKER_NOT_RUNNING");
        if (!_pipe.IsConnected)
            return new(false, "Unavailable", null, "RUNTIME_WORKER_NOT_CONNECTED");
        if (!TryValidateOwnedProcess(_process, _processStartUtc, out var error))
            return new(false, "Unavailable", null, error ?? "RUNTIME_WORKER_IDENTITY_UNCERTAIN");
        try
        {
            await PingAsync(_pipe, token).ConfigureAwait(false);
            return new(true, "Ready", _process.Id, null);
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            if (token.IsCancellationRequested) throw;
            return new(false, "Unavailable", _process.HasExited ? null : _process.Id, ErrorCode(ex));
        }
    }

    private async Task StartWorkerCoreAsync(CancellationToken token)
    {
        if (_process is { HasExited: false })
            throw new InvalidOperationException("AETHER maintenance worker is already running.");
        _process?.Dispose();
        _process = null;
        _processStartUtc = null;
        await _workerExecutableVerifier(_workerExecutable, token).ConfigureAwait(false);

        var nonce = Guid.NewGuid().ToString("N");
        var pipeName = "AetherRuntimeWorker-" + Guid.NewGuid().ToString("N");
        var pipeSecurity = new PipeSecurity();
        pipeSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var serviceSid = _workerPipeSid ??
            new NTAccount("NT SERVICE", AetherMaintenanceServiceIdentity.ServiceName)
                .Translate(typeof(SecurityIdentifier)) as SecurityIdentifier
            ?? throw new UnauthorizedAccessException("Maintenance service SID could not be resolved.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        pipeSecurity.SetOwner(serviceSid);
        foreach (var sid in new[]
                 {
                     serviceSid,
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                     system
                 })
            pipeSecurity.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 128, 128, pipeSecurity);
        _pipe = pipe;

        var startInfo = new ProcessStartInfo
        {
            FileName = _workerExecutable,
            WorkingDirectory = Path.GetDirectoryName(_workerExecutable)!,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--runtime-worker");
        startInfo.ArgumentList.Add(pipeName);
        startInfo.ArgumentList.Add(nonce);
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("AETHER maintenance runtime worker did not start.");
        _process = process;
        _processStartUtc = process.StartTime.ToUniversalTime();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(StartupTimeout);
        try
        {
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            var helloBytes = await AetherMaintenanceRuntimeWorker.ReadFrameAsync(pipe, 1024,
                deadline.Token).ConfigureAwait(false);
            var hello = JsonSerializer.Deserialize<AetherMaintenanceRuntimeWorkerHello>(helloBytes,
                AetherMaintenanceServiceProtocol.JsonOptions)
                ?? throw new InvalidDataException("Runtime worker returned an empty handshake.");
            if (hello.ProtocolVersion != 1 || hello.Nonce != nonce ||
                hello.ProcessId != process.Id ||
                !TryValidateOwnedProcess(process, _processStartUtc, out _) ||
                !string.Equals(hello.ProductVersion, FileVersionInfo.GetVersionInfo(_workerExecutable).FileVersion,
                    StringComparison.Ordinal))
                throw new InvalidDataException("Runtime worker handshake did not match its owned process.");
            await PingAsync(pipe, deadline.Token).ConfigureAwait(false);
            await PingAsync(pipe, deadline.Token).ConfigureAwait(false);
        }
        catch
        {
            await StopFailedWorkerAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task PingAsync(Stream pipe, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ProbeTimeout);
        await pipe.WriteAsync(new byte[] { 1 }, deadline.Token).ConfigureAwait(false);
        await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
        var response = new byte[1];
        var read = await pipe.ReadAsync(response, deadline.Token).ConfigureAwait(false);
        if (read != 1 || response[0] != 2)
            throw new IOException("Runtime worker readiness probe did not respond.");
    }

    private async Task<AetherMaintenanceRuntimeRecovery> RecoverFailedStartAsync(
        AetherMaintenanceRuntimeSnapshot after, CancellationToken token)
    {
        var cleanupVerified = await StopFailedWorkerAsync(token).ConfigureAwait(false);
        return new(true, false, cleanupVerified, after.ProcessId,
            cleanupVerified ? "RUNTIME_WORKER_POSTCONDITION_FAILED" : "RECOVERY_CLEANUP_FAILED");
    }

    private async Task<bool> StopFailedWorkerAsync(CancellationToken token)
    {
        if (_pipe is not null)
        {
            await _pipe.DisposeAsync().ConfigureAwait(false);
            _pipe = null;
        }
        if (_process is null) return true;
        if (_process.HasExited)
        {
            _process.Dispose();
            _process = null;
            _processStartUtc = null;
            return true;
        }
        if (!TryValidateOwnedProcess(_process, _processStartUtc, out _))
            return false;
        try
        {
            await StopProcessAsync(_process, token).ConfigureAwait(false);
            var stopped = _process.HasExited;
            _process.Dispose();
            _process = null;
            _processStartUtc = null;
            return stopped;
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            return false;
        }
    }

    private static async Task StopProcessAsync(Process process, CancellationToken token)
    {
        if (process.HasExited) return;
        process.Kill(entireProcessTree: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ShutdownTimeout);
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        if (!process.HasExited)
            throw new TimeoutException("Maintenance runtime worker did not stop.");
    }

    private bool TryValidateOwnedProcess(Process process, DateTime? startTimeUtc,
        out string? error)
    {
        error = null;
        try
        {
            if (process.HasExited)
            {
                error = "RUNTIME_WORKER_EXITED";
                return false;
            }
            process.Refresh();
            var path = Path.GetFullPath(process.MainModule?.FileName
                ?? throw new InvalidDataException("Worker executable path is unavailable."));
            var startTime = process.StartTime.ToUniversalTime();
            if (!path.Equals(_workerExecutable, StringComparison.OrdinalIgnoreCase) ||
                startTimeUtc is null || startTime != startTimeUtc.Value)
            {
                error = "RUNTIME_WORKER_IDENTITY_MISMATCH";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            error = ErrorCode(ex);
            return false;
        }
    }

    private static bool IsExpectedFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            TimeoutException or System.ComponentModel.Win32Exception or JsonException or
            OperationCanceledException or ArgumentException or ObjectDisposedException;

    private static string ErrorCode(Exception ex) => ex switch
    {
        OperationCanceledException => "RUNTIME_OPERATION_CANCELED",
        TimeoutException => "RUNTIME_OPERATION_TIMEOUT",
        UnauthorizedAccessException => "RUNTIME_ACCESS_DENIED",
        InvalidDataException => "RUNTIME_WORKER_INVALID",
        _ => "RUNTIME_WORKER_UNAVAILABLE"
    };
}
