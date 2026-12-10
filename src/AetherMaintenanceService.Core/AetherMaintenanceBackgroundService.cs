using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using AetherOperations.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AetherMaintenanceService.Core;

internal sealed class AetherMaintenanceBackgroundService(
    ILogger<AetherMaintenanceBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan HealthInterval = TimeSpan.FromSeconds(30);
    private const int MaximumResponseBytes = AetherMaintenanceServiceProtocol.MaximumMessageBytes;
    private AetherMaintenanceRuntimeSupervisor? _runtime;
    private AetherMaintenanceServiceLedger? _ledger;
    private string? _lastDiagnosticFailure;
    private Func<NamedPipeServerStream, AetherMaintenanceServiceRequest, CancellationToken,
        Action<string>, Action<int>, Task<AetherMaintenanceCaller>>? _fixtureVerifier;
    private Action<string>? _fixturePhase;

    internal async Task HandleFixtureAsync(NamedPipeServerStream pipe,
        AetherMaintenanceServiceLedger ledger, AetherMaintenanceRuntimeSupervisor runtime,
        Func<NamedPipeServerStream, AetherMaintenanceServiceRequest, CancellationToken,
            Action<string>, Action<int>, Task<AetherMaintenanceCaller>> verifier, CancellationToken token,
        Action<string>? phase = null)
    {
        if (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name != "SystemCockpit.Tests")
            throw new UnauthorizedAccessException("MAINTENANCE_FIXTURE_NOT_AVAILABLE");
        _ledger = ledger;
        _runtime = runtime;
        _fixtureVerifier = verifier;
        _fixturePhase = phase;
        await HandlePipeRequestAsync(pipe, token).ConfigureAwait(false);
    }

    internal string? LastDiagnosticFailureForTest => _lastDiagnosticFailure;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Maintenance service executable path is unavailable.");
        _runtime = new AetherMaintenanceRuntimeSupervisor(executable);
        _ledger = new AetherMaintenanceServiceLedger(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            AetherOperations.Shared.AetherMaintenanceServiceIdentity.LedgerRelativePath));

        try
        {
            try
            {
                await _runtime.StartAsync(stoppingToken).ConfigureAwait(false);
                logger.LogInformation("AETHER maintenance runtime worker started.");
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                logger.LogError(ex, "AETHER maintenance runtime worker startup failed.");
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var monitor = MonitorRuntimeAsync(linked.Token);
            var pipe = ServePipeAsync(linked.Token);
            try
            {
                var first = await Task.WhenAny(monitor, pipe).ConfigureAwait(false);
                linked.Cancel();
                try { await first.ConfigureAwait(false); }
                finally { await Task.WhenAll(monitor, pipe).ConfigureAwait(false); }
            }
            finally
            {
                linked.Cancel();
            }
        }
        finally
        {
            await _runtime.DisposeAsync().ConfigureAwait(false);
            _runtime = null;
        }
    }

    private async Task MonitorRuntimeAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(HealthInterval);
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            try
            {
                var health = await _runtime!.ReadHealthAsync(token).ConfigureAwait(false);
                if (health.Available) continue;
                var request = CreateInternalRecoveryRequest();
                var response = await ExecuteActionAsync(request, token).ConfigureAwait(false);
                if (response.Result != AetherMaintenanceServiceResult.Completed)
                    logger.LogWarning("AETHER runtime recovery did not complete: {ErrorCode}",
                        response.ErrorCode);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                logger.LogError(ex, "AETHER maintenance health cycle failed; the service remains active.");
            }
        }
    }

    private async Task ServePipeAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await using var pipe = CreateServicePipe();
            try
            {
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(RequestTimeout);
                await HandlePipeRequestAsync(pipe, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                var diagnostic = new AetherMaintenanceIpcDiagnostic(DateTimeOffset.UtcNow,
                    "ConnectionFailed", null, null, null, null, null, ex.GetType().Name,
                    "MAINTENANCE_CONNECTION_FAILED");
                if (!_ledger!.TryWriteDiagnostic(diagnostic, out var diagnosticFailure))
                    _lastDiagnosticFailure = $"{diagnosticFailure}_{ex.GetType().Name}";
            }
        }
    }

    private async Task HandlePipeRequestAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        var progress = new ServiceProgress(_ledger!, code => _lastDiagnosticFailure = code,
            _fixturePhase);
        AetherMaintenanceServiceRequest? request = null;
        var responseStarted = false;
        progress.Record("ConnectionAccepted");
        try
        {
            var payload = await ReadFrameAsync(pipe, AetherMaintenanceServiceProtocol.MaximumMessageBytes,
                progress, token).ConfigureAwait(false);
            request = JsonSerializer.Deserialize<AetherMaintenanceServiceRequest>(payload,
                AetherMaintenanceServiceProtocol.JsonOptions)
                ?? throw new InvalidDataException("MAINTENANCE_REQUEST_EMPTY");
            progress.Request = request;
            progress.Record("RequestDeserialized");
            if (request.ProtocolVersion != AetherMaintenanceServiceProtocol.CurrentVersion)
                throw new InvalidDataException("MAINTENANCE_PROTOCOL_VERSION_REJECTED");
            progress.Record("ProtocolVerified");
            if (request.ActionVersion != AetherMaintenanceServiceProtocol.RuntimeActionVersion)
                throw new InvalidDataException("MAINTENANCE_SCHEMA_VERSION_REJECTED");
            progress.Record("SchemaVerified");
            if (request.ActionId is not (AetherMaintenanceServiceProtocol.HealthActionId or
                AetherMaintenanceServiceProtocol.RecoverActionId))
                throw new InvalidDataException("MAINTENANCE_ACTION_REJECTED");
            AetherMaintenanceServiceProtocol.ValidateRequest(request, DateTimeOffset.UtcNow);
            progress.Record("RequestValidated");
            if (_fixtureVerifier is null)
                await AetherMaintenanceCallerVerifier.VerifyAsync(pipe, request, token,
                    progress.RecordVerifierPhase, progress.SetPipeClientProcessId).ConfigureAwait(false);
            else
                await _fixtureVerifier(pipe, request, token,
                    progress.RecordVerifierPhase, progress.SetPipeClientProcessId).ConfigureAwait(false);
            progress.RequireAvailable();
            var response = await ExecuteActionAsync(request, token, progress).ConfigureAwait(false);
            AetherMaintenanceServiceProtocol.ValidateResponse(request, response);
            progress.Record("ResponseCreated");
            progress.RequireAvailable();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(response,
                AetherMaintenanceServiceProtocol.JsonOptions);
            if (bytes.Length is <= 0 or > MaximumResponseBytes)
                throw new InvalidDataException("MAINTENANCE_RESPONSE_SIZE_INVALID");
            responseStarted = true;
            await WriteFrameAsync(pipe, bytes, progress, token).ConfigureAwait(false);
            progress.Record("Completed");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            progress.RecordFailure("MAINTENANCE_REQUEST_CANCELED", nameof(OperationCanceledException));
            throw;
        }
        catch (Exception ex)
        {
            var failedPhase = progress.Phase;
            var contractCode = ex is InvalidDataException or UnauthorizedAccessException
                ? SafeContractDiagnostic(ex, failedPhase) : null;
            var win32 = ex as Win32Exception ?? ex.InnerException as Win32Exception;
            progress.RecordFailure(contractCode ?? "MAINTENANCE_INTERNAL_ERROR", ex.GetType().Name,
                win32?.NativeErrorCode);
            if (!responseStarted && request is not null && CanReply(request) &&
                (!progress.DispatchStarted || request.ActionId == AetherMaintenanceServiceProtocol.HealthActionId))
            {
                var code = contractCode switch
                {
                    "MAINTENANCE_PROTOCOL_VERSION_REJECTED" => "MAINTENANCE_PROTOCOL_VERSION_REJECTED",
                    "MAINTENANCE_SCHEMA_VERSION_REJECTED" => "MAINTENANCE_SCHEMA_VERSION_REJECTED",
                    "MAINTENANCE_ACTION_REJECTED" => "MAINTENANCE_ACTION_REJECTED",
                    null => "MAINTENANCE_INTERNAL_ERROR",
                    _ when failedPhase == "CallerVerified" => "MAINTENANCE_MANIFEST_REJECTED",
                    _ when failedPhase == "RequestValidated" => "MAINTENANCE_CALLER_REJECTED",
                    _ => "MAINTENANCE_REQUEST_REJECTED"
                };
                if (!progress.Available)
                    code = "MAINTENANCE_DIAGNOSTIC_UNAVAILABLE_" + ex.GetType().Name.ToUpperInvariant();
                var response = RejectedResponse(request, code);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(response,
                    AetherMaintenanceServiceProtocol.JsonOptions);
                try
                {
                    await WriteFrameAsync(pipe, bytes, progress, token).ConfigureAwait(false);
                    progress.Record("Completed");
                }
                catch (Exception responseException) when (
                    IsExpectedFailure(responseException) || responseException is InvalidDataException)
                {
                    progress.RecordFailure("MAINTENANCE_FAILURE_RESPONSE_WRITE_FAILED",
                        responseException.GetType().Name);
                }
            }
        }
    }

    private async Task<AetherMaintenanceServiceResponse> ExecuteActionAsync(
        AetherMaintenanceServiceRequest request, CancellationToken token,
        ServiceProgress? progress = null)
    {
        var now = DateTimeOffset.UtcNow;
        if (!await _ledger!.TryBeginAsync(request, now, token).ConfigureAwait(false))
        {
            progress?.Record("ReplayRejected");
            return RejectedReplayResponse(request);
        }
        progress?.Record("ReplayVerified");
        progress?.RequireAvailable();
        progress?.Record("DispatchStarted");
        progress?.RequireAvailable();

        var states = new List<AetherMaintenanceWorkflowState>
        {
            AetherMaintenanceWorkflowState.Detected,
            AetherMaintenanceWorkflowState.Classified,
            AetherMaintenanceWorkflowState.PolicyEvaluated,
            AetherMaintenanceWorkflowState.ActionPrepared,
            AetherMaintenanceWorkflowState.ApprovalEvaluated,
            AetherMaintenanceWorkflowState.Submitted,
            AetherMaintenanceWorkflowState.Accepted
        };
        var started = now;
        string runtimeState = "NotStarted";
        int? processId = null;
        string? errorCode = null;
        var result = AetherMaintenanceServiceResult.Completed;
        var auditHash = string.Empty;

        foreach (var state in states.Skip(1))
            auditHash = await AppendAuditAsync(request, state, "Accepted", runtimeState,
                processId, null, token).ConfigureAwait(false);
        var auditedCount = states.Count;

        states.Add(AetherMaintenanceWorkflowState.Executing);
        auditHash = await AppendAuditAsync(request, AetherMaintenanceWorkflowState.Executing,
            "Executing", runtimeState, processId, null, token).ConfigureAwait(false);
        auditedCount = states.Count;
        try
        {
            if (request.ActionId == AetherMaintenanceServiceProtocol.HealthActionId)
            {
                var snapshot = await _runtime!.ReadHealthAsync(token).ConfigureAwait(false);
                runtimeState = snapshot.State;
                processId = snapshot.ProcessId;
                errorCode = snapshot.ErrorCode;
                states.Add(AetherMaintenanceWorkflowState.Verifying);
                states.Add(snapshot.Available
                    ? AetherMaintenanceWorkflowState.Verified
                    : AetherMaintenanceWorkflowState.VerificationFailed);
                result = snapshot.Available
                    ? AetherMaintenanceServiceResult.Completed
                    : AetherMaintenanceServiceResult.Blocked;
            }
            else if (request.ActionId == AetherMaintenanceServiceProtocol.RecoverActionId)
            {
                var before = await _runtime!.ReadHealthAsync(token).ConfigureAwait(false);
                runtimeState = before.State;
                processId = before.ProcessId;
                if (before.Available)
                {
                    states.Add(AetherMaintenanceWorkflowState.PreconditionFailed);
                    result = AetherMaintenanceServiceResult.Blocked;
                    errorCode = "RUNTIME_ALREADY_HEALTHY";
                }
                else
                {
                    states.Add(AetherMaintenanceWorkflowState.RecoveryStarted);
                    auditHash = await AppendAuditAsync(request,
                        AetherMaintenanceWorkflowState.RecoveryStarted, "RecoveryStarted",
                        runtimeState, processId, before.ErrorCode, token).ConfigureAwait(false);
                    auditedCount = states.Count;
                    var recovery = await _runtime.RecoverAsync(token).ConfigureAwait(false);
                    processId = recovery.ProcessId;
                    runtimeState = recovery.Verified ? "Ready" : "Unavailable";
                    errorCode = recovery.ErrorCode;
                    states.Add(recovery.Verified
                        ? AetherMaintenanceWorkflowState.RecoveryVerified
                        : AetherMaintenanceWorkflowState.RecoveryFailed);
                    states.Add(AetherMaintenanceWorkflowState.Verifying);
                    states.Add(recovery.Verified
                        ? AetherMaintenanceWorkflowState.Verified
                        : AetherMaintenanceWorkflowState.VerificationFailed);
                    result = recovery.Verified
                        ? AetherMaintenanceServiceResult.Completed
                        : AetherMaintenanceServiceResult.Failed;
                }
            }
            else
            {
                states.Add(AetherMaintenanceWorkflowState.Rejected);
                result = AetherMaintenanceServiceResult.Rejected;
                errorCode = "ACTION_NOT_ALLOWLISTED";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            states.Add(AetherMaintenanceWorkflowState.TimedOut);
            result = AetherMaintenanceServiceResult.Failed;
            errorCode = "MAINTENANCE_ACTION_CANCELED";
        }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            states.Add(AetherMaintenanceWorkflowState.ExecutionFailed);
            result = AetherMaintenanceServiceResult.Failed;
            errorCode = SafeErrorCode(ex);
            progress?.RecordFailure("MAINTENANCE_ACTION_FAILED", ex.GetType().Name);
            try { logger.LogError(ex, "AETHER maintenance action {ActionId} failed.", request.ActionId); }
            catch (Exception logException)
            {
                _lastDiagnosticFailure = "MAINTENANCE_LOGGING_FAILED_" + ex.GetType().Name +
                    "_" + logException.GetType().Name;
            }
        }

        states.Add(AetherMaintenanceWorkflowState.Completed);
        foreach (var state in states.Skip(auditedCount))
            auditHash = await AppendAuditAsync(request, state, result.ToString(), runtimeState,
                processId, errorCode, token).ConfigureAwait(false);

        var response = new AetherMaintenanceServiceResponse(
            AetherMaintenanceServiceProtocol.CurrentVersion,
            request.RequestId,
            request.CorrelationId,
            request.ActionId,
            started,
            DateTimeOffset.UtcNow,
            result,
            states.ToArray(),
            runtimeState,
            processId,
            errorCode,
            auditHash);
        AetherMaintenanceServiceProtocol.ValidateResponse(request, response);
        return response;
    }

    private Task<string> AppendAuditAsync(AetherMaintenanceServiceRequest request,
        AetherMaintenanceWorkflowState state, string result, string runtimeState,
        int? processId, string? errorCode, CancellationToken token) =>
        _ledger!.AppendAsync(request, state, DateTimeOffset.UtcNow, result, runtimeState,
            processId, errorCode, token);

    private static AetherMaintenanceServiceResponse RejectedReplayResponse(
        AetherMaintenanceServiceRequest request)
    {
        var now = DateTimeOffset.UtcNow;
        return new(AetherMaintenanceServiceProtocol.CurrentVersion, request.RequestId,
            request.CorrelationId, request.ActionId, now, now,
            AetherMaintenanceServiceResult.Rejected,
            [AetherMaintenanceWorkflowState.Rejected], "NotStarted", null,
            "REQUEST_REPLAYED", null);
    }

    private static bool CanReply(AetherMaintenanceServiceRequest request) =>
        request.RequestId != Guid.Empty && request.CorrelationId != Guid.Empty &&
        request.ActionId is { Length: > 0 and <= 64 } &&
        request.ActionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') &&
        request.RequestedAtUtc <= DateTimeOffset.UtcNow;

    private static string? SafeContractDiagnostic(Exception ex, string phase) => ex.Message switch
    {
        "MAINTENANCE_PROTOCOL_VERSION_REJECTED" or "MAINTENANCE_SCHEMA_VERSION_REJECTED" or
        "MAINTENANCE_ACTION_REJECTED" or
        "MAINTENANCE_CALLER_PID_UNAVAILABLE" or "MAINTENANCE_CALLER_IDENTITY_INVALID" or
        "MAINTENANCE_REQUEST_CALLER_MISMATCH" or "MAINTENANCE_CALLER_EXITED" or
        "MAINTENANCE_CALLER_TOKEN_MISMATCH" or "MAINTENANCE_CALLER_PATH_UNAVAILABLE" or
        "MAINTENANCE_CALLER_PATH_MISMATCH" or "MAINTENANCE_COMPONENT_MANIFEST_PIN_MISMATCH" or
        "MAINTENANCE_COMPONENT_MANIFEST_INVALID" or "MAINTENANCE_PROGRAM_MANIFEST_INVALID" or
        "MAINTENANCE_CALLER_PROCESS_CHANGED" or "MAINTENANCE_CALLER_VERSION_MISMATCH" or
        "MAINTENANCE_COMPONENT_MANIFEST_SCHEMA_INVALID" or "MAINTENANCE_SERVICE_COMPONENT_CONTRACT_INVALID" or
        "MAINTENANCE_PROGRAM_MANIFEST_SCHEMA_INVALID" or "MAINTENANCE_SERVICE_COMPONENT_FILE_NOT_PINNED" or
        "MAINTENANCE_SERVICE_UNMANIFESTED_FILE" or "MAINTENANCE_SERVICE_COMPONENT_SIZE_MISMATCH" or
        "MAINTENANCE_SERVICE_COMPONENT_HASH_MISMATCH" or "MAINTENANCE_SERVICE_PRODUCT_IDENTITY_MISMATCH" or
        "MAINTENANCE_CALLER_FILE_NOT_PINNED" or "MAINTENANCE_CALLER_FILE_SIZE_MISMATCH" or
        "MAINTENANCE_CALLER_FILE_HASH_MISMATCH" or "MAINTENANCE_CALLER_PROCESS_IMAGE_MISMATCH" or
        "MAINTENANCE_IDENTITY_FILE_SIZE_INVALID" or "MAINTENANCE_CALLER_TOKEN_UNAVAILABLE" or
        "MAINTENANCE_IDENTITY_PATH_OUTSIDE_ROOT" or "MAINTENANCE_IDENTITY_REPARSE_POINT" => ex.Message,
        _ when phase == "SchemaVerified" && ex is InvalidDataException =>
            "MAINTENANCE_REQUEST_CONTRACT_INVALID",
        _ => null
    };

    private static AetherMaintenanceServiceResponse RejectedResponse(
        AetherMaintenanceServiceRequest request, string code)
    {
        var now = DateTimeOffset.UtcNow;
        return new(AetherMaintenanceServiceProtocol.CurrentVersion, request.RequestId,
            request.CorrelationId, request.ActionId, now, now,
            AetherMaintenanceServiceResult.Rejected,
            [AetherMaintenanceWorkflowState.Rejected], "NotStarted", null, code, null);
    }

    private sealed class ServiceProgress(AetherMaintenanceServiceLedger ledger, Action<string> fallback,
        Action<string>? fixturePhase)
    {
        private string? _writeFailure;
        internal string Phase { get; private set; } = "ConnectionAccepted";
        internal AetherMaintenanceServiceRequest? Request { get; set; }
        internal int? ExpectedBytes { get; set; }
        internal int? ProcessedBytes { get; set; }
        internal string? CallerOperation { get; private set; }
        internal int? PipeClientProcessId { get; private set; }
        internal bool? CallerProcessResolved { get; private set; }
        internal bool Available { get; private set; } = true;
        internal bool DispatchStarted { get; private set; }

        internal void Record(string phase)
        {
            if (phase == "DispatchStarted") DispatchStarted = true;
            Write(phase, null, null);
            fixturePhase?.Invoke(phase);
        }

        internal void RequireAvailable()
        {
            if (!Available) throw new IOException("MAINTENANCE_DIAGNOSTICS_UNAVAILABLE");
        }

        internal void RecordVerifierPhase(string phase)
        {
            if (phase == "CallerProcessResolved")
            {
                CallerProcessResolved = true;
                fixturePhase?.Invoke(phase);
                return;
            }
            const string prefix = "CallerOperation.";
            if (phase.StartsWith(prefix, StringComparison.Ordinal))
            {
                CallerOperation = phase[prefix.Length..];
                fixturePhase?.Invoke(phase);
                return;
            }
            CallerOperation = null;
            Record(phase);
        }

        internal void SetPipeClientProcessId(int processId)
        {
            PipeClientProcessId = processId;
            CallerProcessResolved = false;
        }

        internal void RecordFailure(string code, string exceptionType, int? nativeErrorCode = null) =>
            Write(Phase, code, exceptionType, nativeErrorCode);

        private void Write(string phase, string? code, string? exceptionType, int? nativeErrorCode = null)
        {
            Phase = phase;
            if (!Available)
            {
                if (exceptionType is not null)
                    fallback($"{_writeFailure}_{exceptionType.ToUpperInvariant()}");
                return;
            }
            var action = Request?.ActionId is AetherMaintenanceServiceProtocol.HealthActionId or
                AetherMaintenanceServiceProtocol.RecoverActionId ? Request.ActionId : null;
            var diagnostic = new AetherMaintenanceIpcDiagnostic(DateTimeOffset.UtcNow, phase,
                Request?.RequestId, Request?.CorrelationId, action, ExpectedBytes, ProcessedBytes,
                exceptionType, code, CallerOperation, nativeErrorCode,
                PipeClientProcessId, CallerProcessResolved);
            if (!ledger.TryWriteDiagnostic(diagnostic, out var failureCode))
            {
                Available = false;
                _writeFailure = failureCode;
                fallback($"{failureCode}_{exceptionType ?? "NONE"}");
            }
        }
    }

    private static AetherMaintenanceServiceRequest CreateInternalRecoveryRequest()
    {
        var now = DateTimeOffset.UtcNow;
        return new(AetherMaintenanceServiceProtocol.CurrentVersion, Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), AetherMaintenanceServiceProtocol.RecoverActionId,
            AetherMaintenanceServiceProtocol.RuntimeActionVersion, now,
            now + AetherMaintenanceServiceProtocol.MaximumRequestLifetime,
            FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).ProductVersion
                ?? throw new InvalidDataException("Maintenance service product version is missing."),
            AetherMaintenanceServiceIdentity.TrustedManifestSha256,
            WindowsIdentity.GetCurrent().User?.Value ??
                throw new UnauthorizedAccessException("Maintenance service SID is unavailable."),
            Environment.ProcessId,
            new("aether.guardian.owned-runtime-recovery.v1", "Allow", "MaintenanceService",
                ApprovalRequired: false, ApprovalGranted: false));
    }

    private static NamedPipeServerStream CreateServicePipe()
    {
        var pipeSecurity = new PipeSecurity();
        pipeSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var serviceSid = new NTAccount("NT SERVICE", AetherMaintenanceServiceIdentity.ServiceName)
            .Translate(typeof(SecurityIdentifier)) as SecurityIdentifier
            ?? throw new UnauthorizedAccessException("Maintenance service SID could not be resolved.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        pipeSecurity.SetOwner(serviceSid);
        foreach (var sid in new[]
                 {
                     serviceSid,
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                     system,
                     users
                 })
            pipeSecurity.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(AetherMaintenanceServiceIdentity.ServicePipeName,
            PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough, 4096, 4096, pipeSecurity);
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream, int maximumBytes,
        ServiceProgress progress, CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        progress.Record("RequestHeaderReading");
        await ReadExactlyAsync(stream, header, progress, token).ConfigureAwait(false);
        progress.Record("RequestHeaderRead");
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 || length > maximumBytes)
            throw new InvalidDataException("MAINTENANCE_FRAME_SIZE_INVALID");
        var payload = new byte[length];
        progress.Record("RequestPayloadReading");
        await ReadExactlyAsync(stream, payload, progress, token).ConfigureAwait(false);
        progress.Record("RequestPayloadRead");
        return payload;
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] payload,
        ServiceProgress progress, CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        progress.ExpectedBytes = header.Length;
        progress.ProcessedBytes = null;
        progress.Record("ResponseHeaderWriting");
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        progress.ProcessedBytes = header.Length;
        progress.Record("ResponseHeaderWritten");
        progress.ExpectedBytes = payload.Length;
        progress.ProcessedBytes = null;
        progress.Record("ResponsePayloadWriting");
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
        progress.ProcessedBytes = payload.Length;
        progress.Record("ResponsePayloadWritten");
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer,
        ServiceProgress progress, CancellationToken token)
    {
        var offset = 0;
        progress.ExpectedBytes = buffer.Length;
        progress.ProcessedBytes = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..], token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("MAINTENANCE_PIPE_CLOSED");
            offset += read;
            progress.ProcessedBytes = offset;
        }
    }

    private static bool IsExpectedFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            TimeoutException or System.ComponentModel.Win32Exception or JsonException or
            OperationCanceledException or ArgumentException or ObjectDisposedException or
            System.Security.SecurityException or System.Security.Cryptography.CryptographicException;

    private static string SafeErrorCode(Exception ex) => ex switch
    {
        InvalidDataException data => data.Message,
        UnauthorizedAccessException => "MAINTENANCE_ACCESS_DENIED",
        TimeoutException => "MAINTENANCE_TIMEOUT",
        OperationCanceledException => "MAINTENANCE_ACTION_CANCELED",
        _ => "MAINTENANCE_ACTION_FAILED"
    };
}
