using System.Text.Json;
using System.Text.Json.Serialization;

namespace AetherOperations.Shared;

internal sealed record AetherMaintenanceServiceRequest(
    int ProtocolVersion,
    Guid RequestId,
    Guid CorrelationId,
    Guid Nonce,
    string ActionId,
    int ActionVersion,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string ExpectedProductVersion,
    string ExpectedManifestSha256,
    string CallerUserSid,
    int CallerProcessId,
    AetherMaintenancePolicyContext PolicyContext);

internal sealed record AetherMaintenancePolicyContext(
    string PolicyId,
    string Decision,
    string Source,
    bool ApprovalRequired,
    bool ApprovalGranted);

internal enum AetherMaintenanceWorkflowState
{
    Detected,
    Classified,
    PolicyEvaluated,
    ActionPrepared,
    ApprovalEvaluated,
    Submitted,
    Accepted,
    Executing,
    Verifying,
    Verified,
    Completed,
    Rejected,
    PreconditionFailed,
    ExecutionFailed,
    VerificationFailed,
    RecoveryStarted,
    RecoveryVerified,
    RecoveryFailed,
    TimedOut,
    Canceled
}

internal enum AetherMaintenanceServiceResult
{
    Completed,
    Blocked,
    Rejected,
    Failed
}

internal sealed record AetherMaintenanceServiceResponse(
    int ProtocolVersion,
    Guid RequestId,
    Guid CorrelationId,
    string ActionId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    AetherMaintenanceServiceResult Result,
    AetherMaintenanceWorkflowState[] States,
    string RuntimeState,
    int? RuntimeProcessId,
    string? ErrorCode,
    string? AuditHash);

internal static class AetherMaintenanceServiceProtocol
{
    internal const int CurrentVersion = 1;
    internal const int RuntimeActionVersion = 1;
    internal const int MaximumMessageBytes = 4096;
    internal const int MaximumWorkflowStates = 24;
    internal const string HealthActionId = "aether.runtime.health";
    internal const string RecoverActionId = "aether.runtime.recover";
    internal static readonly TimeSpan MaximumRequestLifetime = TimeSpan.FromMinutes(2);

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static byte[] SerializeRequest(AetherMaintenanceServiceRequest request)
    {
        ValidateRequest(request, DateTimeOffset.UtcNow);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
        if (bytes.Length is 0 or > MaximumMessageBytes)
            throw new InvalidDataException("Maintenance request exceeds the protocol size limit.");
        return bytes;
    }

    internal static AetherMaintenanceServiceRequest DeserializeRequest(
        ReadOnlySpan<byte> bytes, DateTimeOffset now)
    {
        if (bytes.Length is 0 or > MaximumMessageBytes)
            throw new InvalidDataException("Maintenance request exceeds the protocol size limit.");
        var request = JsonSerializer.Deserialize<AetherMaintenanceServiceRequest>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Maintenance request is empty.");
        ValidateRequest(request, now);
        return request;
    }

    internal static void ValidateRequest(AetherMaintenanceServiceRequest request,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ProtocolVersion != CurrentVersion ||
            request.RequestId == Guid.Empty || request.CorrelationId == Guid.Empty ||
            request.Nonce == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.CallerUserSid) || request.CallerUserSid.Length > 184 ||
            request.CallerProcessId <= 0 ||
            request.PolicyContext is null ||
            string.IsNullOrWhiteSpace(request.PolicyContext.PolicyId) ||
            request.PolicyContext.PolicyId.Length > 128 ||
            string.IsNullOrWhiteSpace(request.PolicyContext.Decision) ||
            request.PolicyContext.Decision.Length > 32 ||
            string.IsNullOrWhiteSpace(request.PolicyContext.Source) ||
            request.PolicyContext.Source.Length > 32 ||
            request.ActionId is not (HealthActionId or RecoverActionId) ||
            request.ActionVersion != RuntimeActionVersion ||
            request.RequestedAtUtc.Offset != TimeSpan.Zero ||
            request.ExpiresAtUtc.Offset != TimeSpan.Zero ||
            request.RequestedAtUtc > now + TimeSpan.FromSeconds(30) ||
            request.ExpiresAtUtc <= now ||
            request.ExpiresAtUtc <= request.RequestedAtUtc ||
            request.ExpiresAtUtc - request.RequestedAtUtc > MaximumRequestLifetime ||
            string.IsNullOrWhiteSpace(request.ExpectedProductVersion) ||
            request.ExpectedProductVersion.Length > 64 ||
            !IsSha256(request.ExpectedManifestSha256))
            throw new InvalidDataException(
                "Maintenance request violates the version, identity, action, or expiry contract.");
        var expectedPolicy = request.ActionId == HealthActionId
            ? "aether.maintenance.health.read.v1"
            : "aether.guardian.owned-runtime-recovery.v1";
        var allowedSources = request.ActionId == HealthActionId
            ? new[] { "SystemCockpit" }
            : new[] { "SystemCockpit", "MaintenanceService" };
        if (request.PolicyContext.PolicyId != expectedPolicy ||
            request.PolicyContext.Decision != "Allow" ||
            !allowedSources.Contains(request.PolicyContext.Source, StringComparer.Ordinal) ||
            request.ActionId == HealthActionId &&
                (request.PolicyContext.ApprovalRequired || !request.PolicyContext.ApprovalGranted) ||
            request.ActionId == RecoverActionId && request.PolicyContext.Source == "SystemCockpit" &&
                request.PolicyContext.ApprovalRequired && !request.PolicyContext.ApprovalGranted ||
            request.PolicyContext.Source == "MaintenanceService" &&
                (request.ActionId != RecoverActionId || request.PolicyContext.ApprovalRequired ||
                 request.PolicyContext.ApprovalGranted))
            throw new InvalidDataException("Maintenance request violates its approval-policy contract.");
    }

    internal static void ValidateResponse(AetherMaintenanceServiceRequest request,
        AetherMaintenanceServiceResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.ProtocolVersion != CurrentVersion ||
            response.RequestId != request.RequestId ||
            response.CorrelationId != request.CorrelationId ||
            response.ActionId != request.ActionId ||
            response.StartedAtUtc < request.RequestedAtUtc ||
            response.CompletedAtUtc < response.StartedAtUtc ||
            !Enum.IsDefined(response.Result) ||
            response.States is null ||
            response.States.Length is 0 or > MaximumWorkflowStates ||
            response.States.Any(state => !Enum.IsDefined(state)) ||
            string.IsNullOrWhiteSpace(response.RuntimeState) ||
            response.RuntimeState.Length > 64 ||
            response.RuntimeProcessId is <= 0 ||
            response.ErrorCode is { Length: > 128 } ||
            response.AuditHash is { } hash && !IsSha256(hash))
            throw new InvalidDataException(
                "Maintenance response violates correlation or bounded-schema validation.");
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
