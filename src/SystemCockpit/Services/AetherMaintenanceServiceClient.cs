using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using AetherOperations.Shared;
using Microsoft.Win32.SafeHandles;

namespace SystemCockpit.Services;

internal enum AetherMaintenanceServiceStatus
{
    ServiceNotInstalled,
    ServiceStopped,
    ServiceUnavailable,
    ServiceIdentityMismatch,
    ProtocolMismatch,
    ManifestMismatch,
    CallerRejected,
    RequestExpired,
    ReplayRejected,
    ActionUnavailable,
    ServiceUnhealthy,
    ServiceCrashLoop,
    AuditUnavailable,
    Healthy,
    Degraded,
    Blocked,
    IntegrityFailed
}

internal sealed record AetherMaintenanceServiceHealth(
    AetherMaintenanceServiceStatus Status,
    DateTimeOffset CheckedAtUtc,
    bool Installed,
    bool Running,
    bool IntegrityVerified,
    int? ProtocolVersion,
    string Summary,
    string? RuntimeState,
    string? ErrorCode)
{
    internal AetherMaintenanceIpcDiagnostic? IpcDiagnostic { get; init; }
}

internal sealed record AetherMaintenanceIpcDiagnostic(
    string Phase,
    Guid RequestId,
    Guid CorrelationId,
    string ActionId,
    int? ExpectedBytes,
    int? ProcessedBytes,
    string? ExceptionType,
    bool RequestFullySent);

internal sealed record AetherMaintenanceServiceActionResult(
    AetherMaintenanceServiceStatus Status,
    Guid RequestId,
    Guid CorrelationId,
    string ActionId,
    AetherMaintenanceServiceResult? Result,
    AetherMaintenanceWorkflowState[] States,
    string? RuntimeState,
    string? AuditHash,
    string? ErrorCode,
    bool OutcomeKnown);

internal sealed class AetherMaintenanceServiceClient
{
    private static readonly TimeSpan IpcTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan HealthCacheAge = TimeSpan.FromMinutes(1);
    private const int ServiceQueryConfig = 0x0001;
    private const int ServiceQueryStatus = 0x0004;
    private const int ServiceWin32OwnProcess = 0x0010;
    private const int ServiceStartAutomatic = 0x00000002;
    private const int ServiceRunning = 4;
    private const int ServiceStopped = 1;
    private const uint ScManagerConnect = 0x0001;
    private const uint ScActionRestart = 1;
    private const uint FailureActionsConfig = 2;
    private const uint DescriptionConfig = 1;
    private const uint ServiceSidInfoConfig = 5;
    private const uint ServiceSidTypeUnrestricted = 1;

    private readonly AetherIntegrityVerifier _integrityVerifier;
    private readonly string _pipeName;
    private readonly TokenImpersonationLevel _impersonationLevel = TokenImpersonationLevel.Impersonation;
    private readonly Func<AetherMaintenanceServiceRequest, AetherMaintenanceServiceRequest>? _fixtureRequest;
    private readonly SemaphoreSlim _healthGate = new(1, 1);
    private AetherMaintenanceServiceHealth? _cachedHealth;

    internal AetherMaintenanceServiceClient(AetherIntegrityVerifier? integrityVerifier = null)
        : this(integrityVerifier, AetherMaintenanceServiceIdentity.PipeName) { }

    internal AetherMaintenanceServiceClient(AetherIntegrityVerifier? integrityVerifier, string pipeName)
    {
        if (pipeName != AetherMaintenanceServiceIdentity.PipeName &&
            System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name != "SystemCockpit.Tests")
            throw new UnauthorizedAccessException("MAINTENANCE_FIXTURE_NOT_AVAILABLE");
        _integrityVerifier = integrityVerifier ?? AetherIntegrityVerifier.ForCurrentApplication();
        _pipeName = pipeName;
    }

    internal AetherMaintenanceServiceClient(string pipeName,
        Func<AetherMaintenanceServiceRequest, AetherMaintenanceServiceRequest> fixtureRequest)
        : this(null, pipeName)
    {
        if (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name != "SystemCockpit.Tests")
            throw new UnauthorizedAccessException("MAINTENANCE_FIXTURE_NOT_AVAILABLE");
        _fixtureRequest = fixtureRequest;
    }

    internal AetherMaintenanceServiceClient(string pipeName, TokenImpersonationLevel impersonationLevel)
        : this(null, pipeName)
    {
        if (System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name != "SystemCockpit.Tests" ||
            pipeName == AetherMaintenanceServiceIdentity.PipeName)
            throw new UnauthorizedAccessException("MAINTENANCE_FIXTURE_NOT_AVAILABLE");
        _impersonationLevel = impersonationLevel;
    }

    internal static IReadOnlySet<string> SupportedActionIds { get; } =
        new HashSet<string>(StringComparer.Ordinal)
        {
            AetherMaintenanceServiceProtocol.HealthActionId,
            AetherMaintenanceServiceProtocol.RecoverActionId
        };

    internal async Task<AetherMaintenanceServiceHealth> ReadHealthAsync(CancellationToken token)
    {
        await _healthGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_cachedHealth is { } cached &&
                DateTimeOffset.UtcNow - cached.CheckedAtUtc <= HealthCacheAge)
                return cached;
            _cachedHealth = await ReadHealthCoreAsync(token).ConfigureAwait(false);
            return _cachedHealth;
        }
        finally { _healthGate.Release(); }
    }

    private async Task<AetherMaintenanceServiceHealth> RefreshHealthAsync(CancellationToken token)
    {
        await _healthGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _cachedHealth = await ReadHealthCoreAsync(token).ConfigureAwait(false);
            return _cachedHealth;
        }
        finally { _healthGate.Release(); }
    }

    private async Task<AetherMaintenanceServiceHealth> ReadHealthCoreAsync(CancellationToken token)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        if (!OperatingSystem.IsWindows())
            return Health(AetherMaintenanceServiceStatus.ServiceUnavailable, checkedAt,
                false, false, false, "Der Wartungsdienst ist nur unter Windows verfügbar.");

        AetherServiceRegistration registration;
        try { registration = ReadRegistration(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1060)
        {
            return Health(AetherMaintenanceServiceStatus.ServiceNotInstalled, checkedAt,
                false, false, false, "Der AETHER-Wartungsdienst ist nicht installiert.");
        }
        catch (Exception ex) when (IsRegistrationFailure(ex))
        {
            return Health(AetherMaintenanceServiceStatus.ServiceIdentityMismatch, checkedAt,
                true, false, false, "Dienstregistrierung ist nicht vertrauenswürdig: " +
                ex.GetType().Name);
        }

        if (!registration.Valid)
            return Health(AetherMaintenanceServiceStatus.ServiceIdentityMismatch, checkedAt,
                true, registration.State == ServiceRunning, false,
                "Dienstpfad, Konto, Startart, Beschreibung oder Recovery-Policy weicht ab.");
        if (registration.State == ServiceStopped)
            return Health(registration.ExitCode == 0
                    ? AetherMaintenanceServiceStatus.ServiceStopped
                    : AetherMaintenanceServiceStatus.ServiceCrashLoop,
                checkedAt, true, false, false,
                registration.ExitCode == 0 ? "Der AETHER-Wartungsdienst ist beendet." :
                    "Der Wartungsdienst wurde mit Fehler beendet; automatische Recovery ist blockiert.",
                errorCode: registration.ExitCode == 0 ? null : "MAINTENANCE_SERVICE_CRASH_LOOP");
        if (registration.State != ServiceRunning)
            return Health(AetherMaintenanceServiceStatus.ServiceUnavailable, checkedAt,
                true, false, false, "Der Wartungsdienst befindet sich in einem Übergangszustand.");

        var integrity = await VerifyServiceIntegrityAsync(token).ConfigureAwait(false);
        if (!integrity.Verified)
            return Health(AetherMaintenanceServiceStatus.IntegrityFailed, checkedAt,
                true, true, false, "Integritätsprüfung des Wartungsdienstes ist fehlgeschlagen.",
                errorCode: integrity.ErrorCode);
        var action = await SendAsync(AetherMaintenanceServiceProtocol.HealthActionId,
            Policy("aether.maintenance.health.read.v1", "SystemCockpit", false, true), token)
            .ConfigureAwait(false);
        if (IsWorkerHealthDegraded(action.Status, action.Response) &&
            action.Response is { } degradedResponse)
            return Health(AetherMaintenanceServiceStatus.Degraded, checkedAt, true, true, true,
                "Wartungsdienst und IPC sind erreichbar; der eigene Runtime-Worker benötigt Recovery.",
                degradedResponse.RuntimeState, degradedResponse.ErrorCode)
                with { IpcDiagnostic = action.Diagnostic };
        if (action.Status != AetherMaintenanceServiceStatus.Healthy)
            return Health(action.Status, checkedAt, true, true, true,
                StatusMessage(action.Status), action.Response?.RuntimeState, action.ErrorCode)
                with { IpcDiagnostic = action.Diagnostic };

        var response = action.Response!;
        var workerHealthy = response.Result == AetherMaintenanceServiceResult.Completed &&
            response.States.Contains(AetherMaintenanceWorkflowState.Verified) &&
            response.RuntimeState == "Ready";
        return Health(workerHealthy ? AetherMaintenanceServiceStatus.Healthy :
                AetherMaintenanceServiceStatus.Degraded,
            checkedAt, true, true, true,
            workerHealthy ? "Wartungsdienst, IPC, Manifest und eigener Runtime-Worker sind gesund." :
                "Wartungsdienst und IPC sind erreichbar; der eigene Runtime-Worker benötigt Recovery.",
            response.RuntimeState, response.ErrorCode)
            with { IpcDiagnostic = action.Diagnostic };
    }

    internal async Task<AetherMaintenanceServiceActionResult> RecoverOwnedRuntimeAsync(
        Guid correlationId, bool approvalRequired, bool approvalGranted, CancellationToken token)
    {
        if (correlationId == Guid.Empty)
            throw new ArgumentException("Eine Guardian-CorrelationId ist erforderlich.", nameof(correlationId));
        if (approvalRequired && !approvalGranted)
            return FailedResult(AetherMaintenanceServiceStatus.Blocked,
                AetherMaintenanceServiceProtocol.RecoverActionId, correlationId,
                "LOCAL_APPROVAL_REQUIRED", outcomeKnown: true);

        AetherServiceRegistration registration;
        try { registration = ReadRegistration(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1060)
        {
            return FailedResult(AetherMaintenanceServiceStatus.ServiceNotInstalled,
                AetherMaintenanceServiceProtocol.RecoverActionId, correlationId,
                "SERVICE_NOT_INSTALLED", outcomeKnown: true);
        }
        catch (Exception ex) when (IsRegistrationFailure(ex))
        {
            return FailedResult(AetherMaintenanceServiceStatus.ServiceIdentityMismatch,
                AetherMaintenanceServiceProtocol.RecoverActionId, correlationId,
                ex.GetType().Name, outcomeKnown: true);
        }
        if (!registration.Valid)
            return FailedResult(AetherMaintenanceServiceStatus.ServiceIdentityMismatch,
                AetherMaintenanceServiceProtocol.RecoverActionId, correlationId,
                "SERVICE_OWNERSHIP_MISMATCH", outcomeKnown: true);
        if (registration.State != ServiceRunning)
            return FailedResult(registration.ExitCode == 0
                    ? AetherMaintenanceServiceStatus.ServiceStopped
                    : AetherMaintenanceServiceStatus.ServiceCrashLoop,
                AetherMaintenanceServiceProtocol.RecoverActionId, correlationId,
                registration.ExitCode == 0 ? "SERVICE_STOPPED" : "MAINTENANCE_SERVICE_CRASH_LOOP",
                outcomeKnown: true);
        var integrity = await VerifyServiceIntegrityAsync(token).ConfigureAwait(false);
        if (!integrity.Verified)
            return FailedResult(AetherMaintenanceServiceStatus.IntegrityFailed,
                AetherMaintenanceServiceProtocol.RecoverActionId, correlationId,
                integrity.ErrorCode ?? "SERVICE_INTEGRITY_FAILED", outcomeKnown: true);
        var policy = Policy("aether.guardian.owned-runtime-recovery.v1", "SystemCockpit",
            approvalRequired, approvalGranted);
        var result = await SendAsync(AetherMaintenanceServiceProtocol.RecoverActionId,
            policy, token, correlationId).ConfigureAwait(false);
        if (result.Response is { Result: AetherMaintenanceServiceResult.Completed } response)
        {
            if (!response.States.Contains(AetherMaintenanceWorkflowState.RecoveryVerified) ||
                !response.States.Contains(AetherMaintenanceWorkflowState.Verified) ||
                string.IsNullOrWhiteSpace(response.AuditHash))
                return ToActionResult((AetherMaintenanceServiceStatus.AuditUnavailable,
                    response, "MAINTENANCE_POSTCONDITION_OR_AUDIT_MISSING"),
                    AetherMaintenanceServiceProtocol.RecoverActionId, correlationId);
            var postcondition = await RefreshHealthAsync(token).ConfigureAwait(false);
            var verified = postcondition.Status == AetherMaintenanceServiceStatus.Healthy;
            return ToActionResult((verified ? AetherMaintenanceServiceStatus.Healthy :
                    AetherMaintenanceServiceStatus.ServiceUnhealthy, response,
                verified ? null : "INDEPENDENT_HEALTH_POSTCONDITION_FAILED"),
                AetherMaintenanceServiceProtocol.RecoverActionId, correlationId);
        }
        return ToActionResult((result.Status, result.Response, result.ErrorCode),
            AetherMaintenanceServiceProtocol.RecoverActionId,
            correlationId);
    }

    private async Task<(bool Verified, string? ErrorCode)> VerifyServiceIntegrityAsync(
        CancellationToken token)
    {
        try
        {
            var snapshot = await _integrityVerifier.VerifyAsync(fullHash: true, token,
                forceFreshComponents: new HashSet<string>(StringComparer.Ordinal)
                {
                    AetherMaintenanceServiceIdentity.ComponentId
                }).ConfigureAwait(false);
            var manifest = snapshot.Artifacts.SingleOrDefault(item =>
                item.ComponentId == "active-component-manifest");
            var service = snapshot.Artifacts.SingleOrDefault(item =>
                item.ComponentId == AetherMaintenanceServiceIdentity.ComponentId);
            return manifest is { Result: AetherIntegrityResult.Verified } &&
                service is { Result: AetherIntegrityResult.Verified } &&
                string.Equals(snapshot.ManifestSha256, AetherIntegrityVerifier.TrustedManifestSha256,
                    StringComparison.OrdinalIgnoreCase)
                ? (true, null)
                : (false, service?.ErrorCode ?? manifest?.ErrorCode ?? "SERVICE_MANIFEST_MISMATCH");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException)
        {
            return (false, ex.GetType().Name);
        }
    }

    internal async Task<(AetherMaintenanceServiceStatus Status,
        AetherMaintenanceServiceResponse? Response, string? ErrorCode,
        AetherMaintenanceIpcDiagnostic? Diagnostic)> SendAsync(
        string actionId, AetherMaintenancePolicyContext policy, CancellationToken token,
        Guid? correlationId = null)
    {
        if (!SupportedActionIds.Contains(actionId))
            return (AetherMaintenanceServiceStatus.ActionUnavailable, null, "ACTION_NOT_ALLOWLISTED", null);
        var productVersion = FileVersionInfo.GetVersionInfo(
            Path.Combine(AppContext.BaseDirectory, "SystemCockpit.exe")).ProductVersion;
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User?.Value;
        if (string.IsNullOrWhiteSpace(productVersion) || string.IsNullOrWhiteSpace(userSid))
            return (AetherMaintenanceServiceStatus.CallerRejected, null, "CALLER_IDENTITY_UNAVAILABLE", null);
        var now = DateTimeOffset.UtcNow;
        var request = new AetherMaintenanceServiceRequest(
            AetherMaintenanceServiceProtocol.CurrentVersion,
            Guid.NewGuid(),
            correlationId ?? Guid.NewGuid(),
            Guid.NewGuid(),
            actionId,
            AetherMaintenanceServiceProtocol.RuntimeActionVersion,
            now,
            now + AetherMaintenanceServiceProtocol.MaximumRequestLifetime,
            productVersion.Split('+')[0],
            AetherIntegrityVerifier.TrustedManifestSha256,
            userSid,
            Environment.ProcessId,
            policy);
        if (_fixtureRequest is not null)
            request = _fixtureRequest(request);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(IpcTimeout);
        var progress = new IpcProgress();
        AetherMaintenanceIpcDiagnostic Diagnostic(Exception? exception = null) =>
            new(progress.Phase, request.RequestId, request.CorrelationId, request.ActionId,
                progress.ExpectedBytes, progress.ProcessedBytes, exception?.GetType().Name,
                progress.RequestFullySent);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", _pipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous, _impersonationLevel);
            progress.Phase = "ConnectStarted";
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            progress.Phase = "Connected";
            var payload = _fixtureRequest is null
                ? AetherMaintenanceServiceProtocol.SerializeRequest(request)
                : JsonSerializer.SerializeToUtf8Bytes(request, AetherMaintenanceServiceProtocol.JsonOptions);
            await WriteFrameAsync(pipe, payload, progress, timeout.Token).ConfigureAwait(false);
            var responseBytes = await ReadFrameAsync(pipe, progress, timeout.Token).ConfigureAwait(false);
            var response = JsonSerializer.Deserialize<AetherMaintenanceServiceResponse>(responseBytes,
                AetherMaintenanceServiceProtocol.JsonOptions)
                ?? throw new InvalidDataException("MAINTENANCE_RESPONSE_EMPTY");
            progress.Phase = "ResponseDeserialized";
            AetherMaintenanceServiceProtocol.ValidateResponse(request, response);
            if (response.Result != AetherMaintenanceServiceResult.Rejected &&
                string.IsNullOrWhiteSpace(response.AuditHash))
                return (AetherMaintenanceServiceStatus.AuditUnavailable, response,
                    "MAINTENANCE_AUDIT_RESULT_MISSING", Diagnostic());
            var status = response.ErrorCode switch
            {
                "REQUEST_REPLAYED" => AetherMaintenanceServiceStatus.ReplayRejected,
                "MAINTENANCE_CALLER_IDENTITY_INVALID" or "MAINTENANCE_REQUEST_CALLER_MISMATCH" =>
                    AetherMaintenanceServiceStatus.CallerRejected,
                "MAINTENANCE_CALLER_REJECTED" => AetherMaintenanceServiceStatus.CallerRejected,
                "MAINTENANCE_COMPONENT_MANIFEST_PIN_MISMATCH" or
                    "MAINTENANCE_PROGRAM_MANIFEST_INVALID" or "MAINTENANCE_MANIFEST_REJECTED" =>
                    AetherMaintenanceServiceStatus.ManifestMismatch,
                "MAINTENANCE_PROTOCOL_VERSION_REJECTED" or "MAINTENANCE_SCHEMA_VERSION_REJECTED" =>
                    AetherMaintenanceServiceStatus.ProtocolMismatch,
                "MAINTENANCE_ACTION_REJECTED" => AetherMaintenanceServiceStatus.ActionUnavailable,
                _ => response.Result == AetherMaintenanceServiceResult.Completed
                    ? AetherMaintenanceServiceStatus.Healthy
                    : AetherMaintenanceServiceStatus.ServiceUnhealthy
            };
            if (response.ProtocolVersion != AetherMaintenanceServiceProtocol.CurrentVersion)
                status = AetherMaintenanceServiceStatus.ProtocolMismatch;
            progress.Phase = "Completed";
            return (status, response, response.ErrorCode, Diagnostic());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex)
        {
            return (AetherMaintenanceServiceStatus.ServiceUnavailable, null,
                "MAINTENANCE_IPC_TIMEOUT_OUTCOME_UNKNOWN", Diagnostic(ex));
        }
        catch (TimeoutException ex)
        {
            return (AetherMaintenanceServiceStatus.ServiceUnavailable, null,
                "MAINTENANCE_IPC_TIMEOUT_OUTCOME_UNKNOWN", Diagnostic(ex));
        }
        catch (IOException ex)
        {
            var code = progress.Phase switch
            {
                "ConnectStarted" => "MAINTENANCE_CONNECT_FAILED",
                "RequestHeaderWriting" => "MAINTENANCE_REQUEST_HEADER_WRITE_FAILED",
                "RequestPayloadWriting" => "MAINTENANCE_REQUEST_PAYLOAD_WRITE_FAILED",
                "ResponseHeaderReading" when ex is EndOfStreamException =>
                    "MAINTENANCE_RESPONSE_HEADER_EOF",
                "ResponsePayloadReading" when ex is EndOfStreamException =>
                    "MAINTENANCE_RESPONSE_PAYLOAD_EOF",
                _ => "MAINTENANCE_PIPE_UNAVAILABLE"
            };
            return (AetherMaintenanceServiceStatus.ServiceUnavailable, null, code, Diagnostic(ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            return (AetherMaintenanceServiceStatus.ServiceUnavailable, null,
                "MAINTENANCE_IPC_ACCESS_DENIED", Diagnostic(ex));
        }
        catch (JsonException ex)
        {
            return (AetherMaintenanceServiceStatus.ProtocolMismatch, null,
                "MAINTENANCE_RESPONSE_JSON_INVALID", Diagnostic(ex));
        }
        catch (InvalidDataException ex)
        {
            var code = progress.Phase == "ResponseHeaderRead"
                ? "MAINTENANCE_RESPONSE_SIZE_INVALID" : "MAINTENANCE_RESPONSE_PROTOCOL_INVALID";
            return (AetherMaintenanceServiceStatus.ProtocolMismatch, null, code, Diagnostic(ex));
        }
    }

    private static AetherServiceRegistration ReadRegistration()
    {
        using var manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var service = OpenService(manager, AetherMaintenanceServiceIdentity.ServiceName,
            ServiceQueryConfig | ServiceQueryStatus);
        if (service.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        QueryServiceConfig(service, IntPtr.Zero, 0, out var required);
        if (required is < 1 or > 65_536) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            if (!QueryServiceConfig(service, buffer, required, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var config = Marshal.PtrToStructure<ServiceConfig>(buffer);
            var expectedPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                AetherMaintenanceServiceIdentity.ServiceDirectory,
                AetherMaintenanceServiceIdentity.ExecutableName));
            var registeredPath = Marshal.PtrToStringUni(config.BinaryPath) ?? "";
            var account = Marshal.PtrToStringUni(config.ServiceStartName) ?? "";
            var display = Marshal.PtrToStringUni(config.DisplayName) ?? "";
            var valid = HasExpectedRegistrationIdentity(config.ServiceType, config.StartType,
                registeredPath, expectedPath, account, display,
                () => ReadDescription(service),
                () => HasExpectedServiceSidType(service),
                () => HasExpectedFailureActions(service));
            return new(valid, (int)status.CurrentState, status.Win32ExitCode);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static bool HasExpectedRegistrationIdentity(uint serviceType, uint startType,
        string registeredPath, string expectedPath, string account, string display,
        Func<string> readDescription, Func<bool> hasExpectedServiceSidType,
        Func<bool> hasExpectedFailureActions) =>
        serviceType == ServiceWin32OwnProcess &&
        startType == ServiceStartAutomatic &&
        NormalizeMaintenanceServiceImagePath(registeredPath).Equals(
            NormalizeMaintenanceServiceImagePath(expectedPath), StringComparison.OrdinalIgnoreCase) &&
        account.Equals(AetherMaintenanceServiceIdentity.ServiceAccount,
            StringComparison.OrdinalIgnoreCase) &&
        display == AetherMaintenanceServiceIdentity.DisplayName &&
        readDescription() == AetherMaintenanceServiceIdentity.Description &&
        hasExpectedServiceSidType() &&
        hasExpectedFailureActions();

    internal static string NormalizeMaintenanceServiceImagePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException("MAINTENANCE_SERVICE_IMAGEPATH_EMPTY");
        var executable = value.Trim();
        if (executable.Any(character => character < ' '))
            throw new InvalidDataException("MAINTENANCE_SERVICE_IMAGEPATH_CONTROL_CHARACTER");
        if (executable[0] == '"')
        {
            if (executable.Length < 3 || executable[^1] != '"')
                throw new InvalidDataException("MAINTENANCE_SERVICE_IMAGEPATH_UNCLOSED_QUOTE");
            executable = executable[1..^1].Trim();
        }
        if (string.IsNullOrWhiteSpace(executable) || executable.IndexOf('"') >= 0 ||
            !Path.IsPathFullyQualified(executable) ||
            !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MAINTENANCE_SERVICE_IMAGEPATH_INVALID");
        var canonical = Path.GetFullPath(executable);
        if (!Path.GetExtension(canonical).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MAINTENANCE_SERVICE_IMAGEPATH_INVALID");
        return canonical;
    }

    private static string ReadDescription(ServiceHandle service)
    {
        QueryServiceConfig2(service, DescriptionConfig, IntPtr.Zero, 0, out var required);
        if (required is < 1 or > 4096) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            if (!QueryServiceConfig2(service, DescriptionConfig, buffer, required, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var description = Marshal.PtrToStructure<ServiceDescription>(buffer);
            return Marshal.PtrToStringUni(description.Description) ?? "";
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static bool HasExpectedFailureActions(ServiceHandle service)
    {
        QueryServiceConfig2(service, FailureActionsConfig, IntPtr.Zero, 0, out var required);
        if (required is < 1 or > 4096) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            if (!QueryServiceConfig2(service, FailureActionsConfig, buffer, required, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var actions = Marshal.PtrToStructure<FailureActions>(buffer);
            if (actions.ResetPeriodSeconds != 86_400 || actions.RebootMessage != IntPtr.Zero ||
                actions.Command != IntPtr.Zero || actions.ActionCount != 1 ||
                actions.Actions == IntPtr.Zero)
                return false;
            var action = Marshal.PtrToStructure<ServiceAction>(actions.Actions);
            return action.Type == ScActionRestart && action.DelayMilliseconds == 60_000;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static bool HasExpectedServiceSidType(ServiceHandle service)
    {
        QueryServiceConfig2(service, ServiceSidInfoConfig, IntPtr.Zero, 0, out var required);
        if (required != Marshal.SizeOf<ServiceSidInfo>())
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            if (!QueryServiceConfig2(service, ServiceSidInfoConfig, buffer, required, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return Marshal.PtrToStructure<ServiceSidInfo>(buffer).ServiceSidType ==
                ServiceSidTypeUnrestricted;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static AetherMaintenanceServiceActionResult ToActionResult(
        (AetherMaintenanceServiceStatus Status, AetherMaintenanceServiceResponse? Response,
            string? ErrorCode) result, string actionId, Guid correlationId)
    {
        var response = result.Response;
        return new(result.Status, response?.RequestId ?? Guid.Empty,
            response?.CorrelationId ?? correlationId, actionId, response?.Result,
            response?.States ?? [], response?.RuntimeState, response?.AuditHash,
            result.ErrorCode, response is not null);
    }

    private static AetherMaintenanceServiceActionResult FailedResult(
        AetherMaintenanceServiceStatus status, string actionId, Guid correlationId,
        string errorCode, bool outcomeKnown) =>
        new(status, Guid.Empty, correlationId, actionId, null, [], null, null, errorCode,
            outcomeKnown);

    private static AetherMaintenancePolicyContext Policy(string policyId, string source,
        bool approvalRequired, bool approvalGranted) =>
        new(policyId, "Allow", source, approvalRequired, approvalGranted);

    private static AetherMaintenanceServiceHealth Health(AetherMaintenanceServiceStatus status,
        DateTimeOffset checkedAt, bool installed, bool running, bool integrityVerified,
        string summary, string? runtimeState = null, string? errorCode = null) =>
        new(status, checkedAt, installed, running, integrityVerified,
            status is AetherMaintenanceServiceStatus.ProtocolMismatch or
                AetherMaintenanceServiceStatus.Healthy or AetherMaintenanceServiceStatus.Degraded
                ? AetherMaintenanceServiceProtocol.CurrentVersion : null,
            summary, runtimeState, errorCode);

    internal static bool IsWorkerHealthDegraded(AetherMaintenanceServiceStatus status,
        AetherMaintenanceServiceResponse? response) =>
        status == AetherMaintenanceServiceStatus.ServiceUnhealthy &&
        response?.Result == AetherMaintenanceServiceResult.Blocked;

    private static string StatusMessage(AetherMaintenanceServiceStatus status) => status switch
    {
        AetherMaintenanceServiceStatus.AuditUnavailable => "Wartungsdienst-Audit ist nicht verfügbar.",
        AetherMaintenanceServiceStatus.CallerRejected => "Wartungsdienst hat den aufrufenden Prozess abgewiesen.",
        AetherMaintenanceServiceStatus.ManifestMismatch => "Wartungsdienst-Manifest stimmt nicht überein.",
        AetherMaintenanceServiceStatus.ProtocolMismatch => "Wartungsdienst-Protokoll ist inkompatibel.",
        AetherMaintenanceServiceStatus.ReplayRejected => "Wartungsdienst hat die wiederholte Anfrage abgewiesen.",
        AetherMaintenanceServiceStatus.ServiceUnavailable => "Wartungsdienst-IPC ist nicht erreichbar.",
        _ => "Wartungsdienst meldet einen nicht gesunden Zustand."
    };

    private sealed class IpcProgress
    {
        internal string Phase { get; set; } = "ConnectStarted";
        internal int? ExpectedBytes { get; set; }
        internal int? ProcessedBytes { get; set; }
        internal bool RequestFullySent { get; set; }
    }

    private static async Task WriteFrameAsync(Stream stream, byte[] payload,
        IpcProgress progress, CancellationToken token)
    {
        if (payload.Length is <= 0 or > AetherMaintenanceServiceProtocol.MaximumMessageBytes)
            throw new InvalidDataException("MAINTENANCE_REQUEST_SIZE_INVALID");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        progress.Phase = "RequestHeaderWriting";
        progress.ExpectedBytes = header.Length;
        progress.ProcessedBytes = null;
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        progress.Phase = "RequestHeaderWritten";
        progress.ProcessedBytes = header.Length;
        progress.Phase = "RequestPayloadWriting";
        progress.ExpectedBytes = payload.Length;
        progress.ProcessedBytes = null;
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
        progress.Phase = "RequestPayloadWritten";
        progress.ProcessedBytes = payload.Length;
        progress.RequestFullySent = true;
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream, IpcProgress progress,
        CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        progress.Phase = "ResponseHeaderReading";
        await ReadExactlyAsync(stream, header, progress, token).ConfigureAwait(false);
        progress.Phase = "ResponseHeaderRead";
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > AetherMaintenanceServiceProtocol.MaximumMessageBytes)
            throw new InvalidDataException("MAINTENANCE_RESPONSE_SIZE_INVALID");
        var payload = new byte[length];
        progress.Phase = "ResponsePayloadReading";
        await ReadExactlyAsync(stream, payload, progress, token).ConfigureAwait(false);
        progress.Phase = "ResponsePayloadRead";
        return payload;
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer,
        IpcProgress progress, CancellationToken token)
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

    private static bool IsRegistrationFailure(Exception ex) =>
        ex is Win32Exception or InvalidOperationException or IOException or
            UnauthorizedAccessException or ArgumentException;

    private sealed record AetherServiceRegistration(bool Valid, int State, uint ExitCode);
    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceConfig
    {
        internal uint ServiceType, StartType, ErrorControl;
        internal IntPtr BinaryPath, LoadOrderGroup;
        internal uint TagId;
        internal IntPtr Dependencies, ServiceStartName, DisplayName;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        internal uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode,
            ServiceSpecificExitCode, CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceDescription { internal IntPtr Description; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceSidInfo { internal uint ServiceSidType; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FailureActions
    {
        internal uint ResetPeriodSeconds;
        internal IntPtr RebootMessage, Command;
        internal uint ActionCount;
        internal IntPtr Actions;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceAction { internal uint Type, DelayMilliseconds; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);
    [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfig(ServiceHandle service, IntPtr config,
        uint size, out uint needed);
    [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfig2(ServiceHandle service, uint level,
        IntPtr buffer, uint size, out uint needed);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, int info,
        out ServiceStatus status, int size, out int needed);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
