using System.IO;
using System.Security.Principal;
using System.Text;
using AetherMaintenanceService.Core;
using AetherOperations.Shared;
using SystemCockpit.Services;

internal static class AetherMaintenanceServiceTests
{
    private static int _checks;

    private static void Check(bool value, string message)
    {
        _checks++;
        if (!value) throw new InvalidOperationException("Maintenance service: " + message);
    }

    internal static async Task<int> RunAsync()
    {
        _checks = 0;
        VerifyRegistrationImagePath();
        var now = DateTimeOffset.UtcNow;
        var request = Request(now, AetherMaintenanceServiceProtocol.HealthActionId);
        var payload = AetherMaintenanceServiceProtocol.SerializeRequest(request);
        Check(AetherMaintenanceServiceProtocol.DeserializeRequest(payload, now).RequestId ==
            request.RequestId, "versioned requests round-trip with correlation identity");
        Check(!AetherMaintenanceRuntimeWorker.IsValidPipeName("arbitrary-user-pipe") &&
            AetherMaintenanceRuntimeWorker.IsValidPipeName(
                "AetherRuntimeWorker-" + Guid.NewGuid().ToString("N")),
            "runtime worker accepts only its bounded per-run pipe name");
        var invalidActionRejected = false;
        try
        {
            AetherMaintenanceServiceProtocol.ValidateRequest(
                request with { ActionId = "windows.update.install" }, now);
        }
        catch (InvalidDataException) { invalidActionRejected = true; }
        Check(invalidActionRejected, "service protocol rejects actions outside its fixed allowlist");
        var invalidPolicyRejected = false;
        try
        {
            AetherMaintenanceServiceProtocol.ValidateRequest(request with
            {
                PolicyContext = request.PolicyContext with { Decision = "AllowWithoutPolicy" }
            }, now);
        }
        catch (InvalidDataException) { invalidPolicyRejected = true; }
        Check(invalidPolicyRejected, "service protocol rejects unrecognized approval-policy decisions");
        var invalidCallerRejected = false;
        try
        {
            AetherMaintenanceServiceProtocol.ValidateRequest(request with { CallerProcessId = 0 }, now);
        }
        catch (InvalidDataException) { invalidCallerRejected = true; }
        Check(invalidCallerRejected, "service protocol requires a bounded caller identity");
        var blockedHealth = new AetherMaintenanceServiceResponse(
            AetherMaintenanceServiceProtocol.CurrentVersion, Guid.NewGuid(), request.CorrelationId,
            AetherMaintenanceServiceProtocol.HealthActionId, now, now,
            AetherMaintenanceServiceResult.Blocked, [], "Unavailable", null, "WORKER_OFFLINE",
            new string('a', 64));
        Check(AetherMaintenanceServiceClient.IsWorkerHealthDegraded(
                AetherMaintenanceServiceStatus.ServiceUnhealthy, blockedHealth),
            "blocked health probe is exposed as an isolated runtime-worker degradation");
        Check(!AetherMaintenanceServiceClient.IsWorkerHealthDegraded(
                AetherMaintenanceServiceStatus.ServiceUnhealthy,
                blockedHealth with { Result = AetherMaintenanceServiceResult.Rejected }) &&
            !AetherMaintenanceServiceClient.IsWorkerHealthDegraded(
                AetherMaintenanceServiceStatus.Healthy, blockedHealth),
            "rejected requests and non-service failures cannot masquerade as worker degradation");

        var root = Path.Combine(Path.GetTempPath(), "AetherMaintenanceServiceTests-" +
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await VerifyReplayAuditAndRetentionAsync(root, now).ConfigureAwait(false);
            await VerifyRuntimeClosedLoopAsync().ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        return _checks;
    }

    private static void VerifyRegistrationImagePath()
    {
        const string observed = @"C:\Program Files\AETHER System Control\AetherMaintenanceService\AetherMaintenanceService.exe";
        const string account = @"NT SERVICE\AetherMaintenanceService";
        const string display = "AETHER Maintenance Service";
        const string description = "AETHER-owned, locally authenticated maintenance worker.";
        var visited = new List<string>();
        bool Registration(string actual, string expected = observed, uint type = 16,
            uint start = 2, string actualAccount = account, string actualDisplay = display,
            string actualDescription = description, bool sidMatches = true,
            bool recoveryMatches = true)
        {
            visited.Clear();
            return AetherMaintenanceServiceClient.HasExpectedRegistrationIdentity(
                type, start, actual, expected, actualAccount, actualDisplay,
                () => { visited.Add("description"); return actualDescription; },
                () => { visited.Add("sid"); return sidMatches; },
                () => { visited.Add("recovery"); return recoveryMatches; });
        }

        foreach (var (expected, actual) in new[]
        {
            ('"' + observed + '"', observed),
            (observed, '"' + observed + '"'),
            (observed, observed),
            ('"' + observed + '"', '"' + observed + '"'),
            (observed, "  \"" + observed + "\"  "),
            (observed, "  " + observed.ToLowerInvariant() + "  "),
            (observed, @"C:\Program Files\AETHER System Control\AetherMaintenanceService\.\AetherMaintenanceService.exe")
        })
        {
            Check(Registration(actual, expected),
                "quoted/unquoted SCM paths preserve the complete registration identity");
            Check(visited.SequenceEqual(new[] { "description", "sid", "recovery" }),
                "the real registration predicate reaches all later gates in order after ImagePath");
        }

        foreach (var invalid in new[]
        {
            observed.Replace("AetherMaintenanceService.exe", "Other.exe", StringComparison.Ordinal),
            @"C:\Other\AetherMaintenanceService.exe",
            '"' + observed + "\" --unexpected",
            observed + " --unexpected",
            observed + " --unexpected.exe",
            observed + " foreign text",
            '"' + observed,
            observed + '"',
            "\"\"" + observed + "\"\"",
            "",
            "   ",
            @"prefix\" + observed,
            observed + @"\Other.exe",
            @"C:\foreign\AetherMaintenanceService.exe",
            @"AetherMaintenanceService\AetherMaintenanceService.exe",
            @"C:AetherMaintenanceService.exe",
            observed.Replace("Control", "Con\ntrol", StringComparison.Ordinal)
        })
        {
            var rejected = false;
            try { rejected = !Registration(invalid); }
            catch (InvalidDataException) { rejected = true; }
            catch (ArgumentException) { rejected = true; }
            Check(rejected && visited.Count == 0,
                "invalid or foreign ImagePath fails before downstream identity gates: " + invalid);
        }

        Check(!Registration(observed, type: 32) && visited.Count == 0,
            "ServiceType remains mandatory before ImagePath");
        Check(!Registration(observed, start: 3) && visited.Count == 0,
            "StartType remains mandatory before ImagePath");
        Check(!Registration(observed, actualAccount: @"NT AUTHORITY\SYSTEM") &&
            visited.Count == 0, "ServiceAccount remains mandatory after ImagePath");
        Check(!Registration(observed, actualDisplay: "Other service") && visited.Count == 0,
            "DisplayName remains mandatory after ImagePath");
        Check(!Registration(observed, actualDescription: "Other description") &&
            visited.SequenceEqual(new[] { "description" }), "Description remains mandatory");
        Check(!Registration(observed, sidMatches: false) &&
            visited.SequenceEqual(new[] { "description", "sid" }), "ServiceSidType remains mandatory");
        Check(!Registration(observed, recoveryMatches: false) &&
            visited.SequenceEqual(new[] { "description", "sid", "recovery" }),
            "RecoveryPolicy remains mandatory");
    }

    private static async Task VerifyReplayAuditAndRetentionAsync(string root,
        DateTimeOffset now)
    {
        var ledgerPath = Path.Combine(root, "maintenance-ledger.json");
        var ledger = new AetherMaintenanceServiceLedger(ledgerPath, secureDirectory: false);
        var firstRequest = Request(now, AetherMaintenanceServiceProtocol.HealthActionId);
        Check(await ledger.TryBeginAsync(firstRequest, now, CancellationToken.None)
                .ConfigureAwait(false), "a new request is durably consumed");
        Check(!await ledger.TryBeginAsync(firstRequest, now, CancellationToken.None)
                .ConfigureAwait(false), "a repeated request is rejected by the durable replay ledger");
        var auditHash = await ledger.AppendAsync(firstRequest,
            AetherMaintenanceWorkflowState.Verified, now.AddSeconds(1), "Completed", "Ready",
            1234, null, CancellationToken.None).ConfigureAwait(false);
        var state = await ledger.ReadForTestAsync(CancellationToken.None).ConfigureAwait(false);
        Check(state.AuditEntries.Length == 2 && state.LastAuditHash == auditHash &&
            state.AuditEntries[0].Hash == state.AuditEntries[1].PreviousHash,
            "audit entries form a verifiable hash chain");

        var ledgerText = await File.ReadAllTextAsync(ledgerPath).ConfigureAwait(false);
        var tampered = ledgerText.Replace(auditHash, new string('0', 64), StringComparison.Ordinal);
        await File.WriteAllTextAsync(ledgerPath, tampered, Encoding.UTF8).ConfigureAwait(false);
        var tamperingRejected = false;
        try { await ledger.ReadForTestAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (InvalidDataException) { tamperingRejected = true; }
        Check(tamperingRejected, "ledger tampering is detected before use");

        var retentionPath = Path.Combine(root, "retention-ledger.json");
        var retentionLedger = new AetherMaintenanceServiceLedger(retentionPath,
            secureDirectory: false);
        var oldTime = now.AddDays(-AetherMaintenanceServiceLedger.AuditRetention.TotalDays - 1);
        var oldRequest = Request(oldTime, AetherMaintenanceServiceProtocol.HealthActionId);
        Check(await retentionLedger.TryBeginAsync(oldRequest, oldTime, CancellationToken.None)
                .ConfigureAwait(false), "old fixture request enters a separate ledger");
        await retentionLedger.AppendAsync(oldRequest, AetherMaintenanceWorkflowState.Completed,
            oldTime.AddSeconds(1), "Completed", "Ready", 1234, null, CancellationToken.None)
            .ConfigureAwait(false);
        var currentRequest = Request(now, AetherMaintenanceServiceProtocol.RecoverActionId);
        Check(await retentionLedger.TryBeginAsync(currentRequest, now, CancellationToken.None)
                .ConfigureAwait(false), "a current request remains admissible after retention");
        var retained = await retentionLedger.ReadForTestAsync(CancellationToken.None)
            .ConfigureAwait(false);
        Check(retained.AuditEntries.Length == 1 &&
            retained.AuditEntries[0].RequestId == currentRequest.RequestId &&
            retained.AnchorHash != new string('0', 64),
            "audit retention bounds history and preserves the chain anchor");
    }

    private static async Task VerifyRuntimeClosedLoopAsync()
    {
        // Environment.ProcessPath is dotnet.exe when this harness is launched as a DLL.
        var executable = Path.Combine(AppContext.BaseDirectory, "SystemCockpit.Tests.exe");
        using var identity = WindowsIdentity.GetCurrent();
        var currentUserSid = identity.User
            ?? throw new InvalidOperationException("Test user SID is unavailable.");
        var executableRejected = false;
        await using (var rejectedSupervisor = new AetherMaintenanceRuntimeSupervisor(executable,
                         currentUserSid, static (_, _) =>
                             Task.FromException(new InvalidDataException("fixture manifest failure"))))
        {
            try { await rejectedSupervisor.StartAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (InvalidDataException) { executableRejected = true; }
        }
        Check(executableRejected,
            "runtime executable verification fails closed before spawning an unpinned worker");

        await using var supervisor = new AetherMaintenanceRuntimeSupervisor(executable,
            currentUserSid, static (_, _) => Task.CompletedTask);
        await supervisor.StartAsync(CancellationToken.None).ConfigureAwait(false);
        var healthy = await supervisor.ReadHealthAsync(CancellationToken.None)
            .ConfigureAwait(false);
        Check(healthy.Available && healthy.ProcessId is > 0,
            "real isolated worker process reaches its verified ready state");

        using (var worker = System.Diagnostics.Process.GetProcessById(healthy.ProcessId!.Value))
        {
            worker.Kill(entireProcessTree: false);
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
        }

        var failed = await supervisor.ReadHealthAsync(CancellationToken.None)
            .ConfigureAwait(false);
        Check(!failed.Available, "killed owned worker is detected as unavailable");
        var recovery = await supervisor.RecoverAsync(CancellationToken.None).ConfigureAwait(false);
        var recovered = await supervisor.ReadHealthAsync(CancellationToken.None)
            .ConfigureAwait(false);
        Check(recovery.PreconditionPassed && recovery.Verified && recovery.RecoveryVerified &&
            recovered.Available && recovered.ProcessId is > 0 &&
            recovered.ProcessId != healthy.ProcessId,
            "owned worker failure is recovered and the postcondition is independently re-probed");

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var cancellationObserved = false;
        try { await supervisor.ReadHealthAsync(canceled.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { cancellationObserved = true; }
        Check(cancellationObserved &&
            (await supervisor.ReadHealthAsync(CancellationToken.None).ConfigureAwait(false)).Available,
            "cancellation is surfaced without terminating the subsequent health cycle");
    }

    private static AetherMaintenanceServiceRequest Request(DateTimeOffset now, string actionId)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new(AetherMaintenanceServiceProtocol.CurrentVersion, Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), actionId, AetherMaintenanceServiceProtocol.RuntimeActionVersion,
            now, now.AddMinutes(1), "0.8.0-beta.1",
            AetherMaintenanceService.Core.AetherMaintenanceServiceIdentity.TrustedManifestSha256,
            identity.User?.Value ?? throw new InvalidOperationException("Test caller SID is unavailable."),
            Environment.ProcessId,
            actionId == AetherMaintenanceServiceProtocol.HealthActionId
                ? new("aether.maintenance.health.read.v1", "Allow", "SystemCockpit", false, true)
                : new("aether.guardian.owned-runtime-recovery.v1", "Allow", "SystemCockpit", true, true));
    }
}
