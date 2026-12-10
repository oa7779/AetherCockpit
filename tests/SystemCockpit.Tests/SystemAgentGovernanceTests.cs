using System.IO;
using System.Text.Json;
using AetherOperations;
using AetherOperations.Shared;
using SystemCockpit;
using SystemCockpit.Services;

internal static class SystemAgentGovernanceTests
{
    private static int _checks;

    private static void Check(bool value, string message)
    {
        _checks++;
        if (!value) throw new InvalidOperationException("System-agent governance: " + message);
    }

    internal static async Task<int> RunAsync()
    {
        _checks = 0;
        var now = DateTimeOffset.UtcNow;
        var managerNotConfigured = AetherConnectivityMapper.FromManagerProbe(
            new(false, false, false, null, "reporting disabled", now));
        var managerNeedsAuthentication = AetherConnectivityMapper.FromManagerProbe(
            new(true, false, false, null, "device token missing", now));
        var managerOffline = AetherConnectivityMapper.FromManagerProbe(
            new(true, false, true, null, "connection unavailable", now));
        var managerConnected = AetherConnectivityMapper.FromManagerProbe(
            new(true, true, false, "approved", "device approved", now));
        Check(managerNotConfigured.State == AetherConnectorState.NotConfigured &&
            managerNotConfigured.Detail.Contains("NOT CONFIGURED – CONTRACT MISSING", StringComparison.Ordinal),
            "missing Manager configuration is explicit, not treated as an error");
        Check(managerNeedsAuthentication.State == AetherConnectorState.AuthenticationRequired &&
            managerOffline.State == AetherConnectorState.Offline &&
            managerConnected.State == AetherConnectorState.Connected,
            "Manager states distinguish authentication, offline transport, and an approved connection");
        var aria = AetherConnectivityMapper.NotConfiguredHealth("connectivity.aria", "ARIA", now);
        var graph = AetherConnectivityMapper.NotConfiguredHealth("connectivity.sharepoint", "SharePoint", now);
        Check(aria.Availability == AetherHealthAvailability.NotConfigured &&
            graph.Availability == AetherHealthAvailability.NotConfigured &&
            aria.Classification == AetherHealthClassification.Information &&
            aria.Cause.Contains("CONTRACT MISSING", StringComparison.Ordinal),
            "ARIA and SharePoint remain explicitly not configured without real client contracts");
        var offlineTransport = AetherConnectionResolver.ResolveInternet(false, now);
        Check(offlineTransport.State == AetherTransportState.Offline &&
            offlineTransport.TransportId == "internet",
            "transport availability remains separate from business-service state");
        var dashboardModel = new CockpitModel();
        var dashboardSnapshot = AetherSystemHealthSnapshot.Empty(now) with
        {
            Classification = AetherHealthClassification.Healthy,
            LastSuccessfulHealthCycle = now,
            Observations = AetherSystemHealthSnapshot.Empty(now).Observations
                .SetItem("connectivity.offline", new("connectivity.offline", AetherHealthDomain.Connectivity,
                    "NetworkProbe", "No internet route", AetherHealthAvailability.Available,
                    AetherHealthClassification.Information, now, Value: "offline"))
                .SetItem("connectivity.aria", aria)
                .SetItem("connectivity.server", AetherConnectivityMapper.NotConfiguredHealth(
                    "connectivity.server", "AETHER Server", now))
        };
        dashboardModel.ApplySystemHealth(dashboardSnapshot);
        Check(dashboardModel.SystemHealthPresenceStatus == "SYSTEM STABIL · ÜBERWACHUNG AKTIV" &&
            dashboardModel.SystemHealthSummary.Contains("NETWORK: offline", StringComparison.Ordinal) &&
            dashboardModel.SystemHealthSummary.Contains(
                "ARIA: NOT CONFIGURED – CONTRACT MISSING", StringComparison.Ordinal),
            "dashboard and AETHER Presence reflect offline and unconfigured states from the canonical snapshot");
        dashboardModel.ApplySystemHealth(dashboardSnapshot with
        {
            Classification = AetherHealthClassification.Critical,
            Observations = dashboardSnapshot.Observations.SetItem("security.threats",
                new("security.threats", AetherHealthDomain.Security, "Defender",
                    "threat detected", AetherHealthAvailability.Available,
                    AetherHealthClassification.SecurityAttention, now))
        });
        Check(dashboardModel.SystemHealthPresenceStatus == "KRITISCH",
            "AETHER Presence gives critical health status precedence over lower-severity findings");
        dashboardModel.ApplySystemHealth(dashboardSnapshot with
        {
            Classification = AetherHealthClassification.SecurityAttention,
            Observations = dashboardSnapshot.Observations.SetItem("security.defender",
                new("security.defender", AetherHealthDomain.Security, "Defender",
                    "real-time protection disabled", AetherHealthAvailability.Available,
                    AetherHealthClassification.SecurityAttention, now))
        });
        Check(dashboardModel.SystemHealthPresenceStatus == "SICHERHEITSAUFMERKSAMKEIT",
            "AETHER Presence surfaces non-threat security findings without calling them detections");
        dashboardModel.ApplySystemHealth(dashboardSnapshot with
        {
            Classification = AetherHealthClassification.RestartRequired,
            Observations = dashboardSnapshot.Observations.SetItem("windows.restart",
                new("windows.restart", AetherHealthDomain.Windows, "WindowsProbe",
                    "pending restart", AetherHealthAvailability.Available,
                    AetherHealthClassification.RestartRequired, now))
        });
        Check(dashboardModel.SystemHealthPresenceStatus == "NEUSTART ERFORDERLICH",
            "AETHER Presence surfaces pending restart from the canonical snapshot");

        var noApproval = new AetherApprovalContext(AetherApprovalSource.None, false, false, false);
        var readOnly = AetherRepairCatalog.Decide("health.read", noApproval);
        Check(readOnly.AllowedAutomatically && readOnly.CanExecute,
            "L0 local read-only action is autonomous");

        var autoRepair = AetherRepairCatalog.Decide("aether.runtime.restart",
            noApproval with { AutomaticRepairEnabled = true });
        Check(autoRepair.AllowedAutomatically && autoRepair.CanExecute,
            "L1 reversible AETHER-owned repair requires local opt-in");
        var optedOutRepair = AetherRepairCatalog.Decide("aether.runtime.restart", noApproval);
        Check(optedOutRepair.RequiresUserApproval && !optedOutRepair.CanExecute,
            "L1 is blocked when local auto-repair is disabled");
        var serverRepair = AetherRepairCatalog.Decide("aether.runtime.restart",
            noApproval with { AutomaticRepairEnabled = true, ServerRequested = true });
        Check(serverRepair.RequiresUserApproval && !serverRepair.CanExecute,
            "a server order cannot authorize an L1 repair");

        var l2 = AetherRepairCatalog.Decide("network.dns-cache-clear", noApproval);
        Check(l2.RequiresUserApproval && !l2.RequiresElevation && !l2.CanExecute,
            "L2 blocks without local approval");
        var l2Approved = AetherRepairCatalog.Decide("network.dns-cache-clear",
            noApproval with { ApprovalSource = AetherApprovalSource.LocalUser });
        Check(l2Approved.CanExecute && !l2Approved.AllowedAutomatically,
            "L2 runs only after local user approval");
        var serverApproval = AetherRepairCatalog.Decide("network.dns-cache-clear",
            noApproval with { ApprovalSource = AetherApprovalSource.Server, ServerRequested = true });
        Check(serverApproval.RequiresUserApproval && !serverApproval.CanExecute,
            "server policy cannot substitute for local user approval");

        var l3 = AetherRepairCatalog.Decide("windows.restart",
            noApproval with { ApprovalSource = AetherApprovalSource.LocalUser });
        Check(l3.RequiresElevation && !l3.CanExecute,
            "L3 requires UAC/elevation in addition to approval");
        var l3Approved = AetherRepairCatalog.Decide("windows.restart",
            noApproval with { ApprovalSource = AetherApprovalSource.LocalUser, ElevationGranted = true });
        Check(l3Approved.CanExecute && !l3Approved.AllowedAutomatically,
            "L3 executes only after both local approval and elevation");
        var elevatedWithoutApproval = AetherRepairCatalog.Decide("windows.restart",
            noApproval with { ElevationGranted = true });
        Check(elevatedWithoutApproval.RequiresUserApproval && !elevatedWithoutApproval.CanExecute,
            "elevation without a separate local functional approval does not authorize L3");
        var restartContract = AetherRepairCatalog.Create("windows.restart", "Windows", "restart pending",
            "Windows reported an explicit pending restart.");
        Check(restartContract.Risk == AetherActionRisk.L3PrivilegedSecurity &&
            restartContract.RequiresAdmin && restartContract.RequiresUserApproval &&
            restartContract.AuditRequired && restartContract.Verification.Length > 0 &&
            restartContract.Rollback.Length > 0,
            "action risk is fixed in the catalog and contract includes verification, rollback, and audit");
        var unknown = AetherRepairCatalog.Decide("arbitrary.shell", noApproval);
        Check(unknown.Forbidden && !unknown.CanExecute, "unknown or AI-invented ActionIds are forbidden");

        var updateSelection = new WindowsUpdateSelection(
            Guid.Parse("11111111-2222-3333-4444-555555555555"), 9, new string('A', 64), true);
        var updateContract = AetherRepairCatalog.Create("windows.update.install", "Control Center",
            updateSelection.UpdateId.ToString("D"), "Locally reviewed exact update and EULA.",
            updateSelection);
        try
        {
            AetherRepairCatalog.Create("windows.update.install", "Control Center", "missing",
                "Missing exact update selection.");
            throw new InvalidOperationException("Windows Update contract accepted no selection.");
        }
        catch (ArgumentException) { _checks++; }
        var updateSearchCalls = 0;
        var updateInstallCalls = 0;
        var updateSearch = JsonSerializer.Serialize(new
        {
            resultCode = 2,
            serverSelection = 0,
            updates = new[] { new
            {
                updateId = updateSelection.UpdateId,
                revision = updateSelection.Revision,
                eulaHash = updateSelection.EulaHash
            } }
        });
        var updateResult = JsonSerializer.Serialize(new
        {
            updateId = updateSelection.UpdateId,
            revision = updateSelection.Revision,
            eulaHash = updateSelection.EulaHash,
            installResultCode = 2,
            installHResult = 0,
            installUpdateResultCode = 2,
            installUpdateHResult = 0,
            rebootRequired = true,
            rebootRequested = false
        });
        var updateHandler = new WindowsUpdateInstallHandler(
            (_, _) =>
            {
                updateSearchCalls++;
                return Task.FromResult(new ManagedActionResult(0, updateSearch, false));
            },
            (_, _) =>
            {
                updateInstallCalls++;
                return Task.FromResult(new ManagedActionResult(0, updateResult, false));
            });
        var updateCoordinator = new AetherManagedActionCoordinator(
            [updateHandler], new AetherAuditTrail());
        var serverUpdate = await updateCoordinator.ExecuteAsync(updateContract,
            new(AetherApprovalSource.Server, ElevationGranted: true,
                AutomaticRepairEnabled: false, ServerRequested: true), CancellationToken.None);
        Check(serverUpdate.State == AetherManagedExecutionState.ApprovalRequired &&
            updateSearchCalls == 0 && updateInstallCalls == 0,
            "server approval cannot authorize typed Windows Update installation even with elevation");
        var localUpdate = await updateCoordinator.ExecuteAsync(updateContract,
            new(AetherApprovalSource.LocalUser, ElevationGranted: true,
                AutomaticRepairEnabled: false, ServerRequested: false), CancellationToken.None);
        Check(localUpdate.State == AetherManagedExecutionState.Completed &&
            updateSearchCalls == 1 && updateInstallCalls == 1 &&
            localUpdate.Detail.Contains("rebootRequired=True", StringComparison.Ordinal),
            "locally approved update rechecks exact identity and EULA, installs once, and verifies reboot state");

        var dnsContract = AetherRepairCatalog.Create("network.dns-cache-clear", "test",
            "fixture DNS failure", "Synthetic read-only differential diagnosis.");
        var dnsProbeCount = 0;
        var productionHandler = new WindowsDnsCacheClearHandler(
            _ => Task.FromResult(++dnsProbeCount == 1
                ? new WindowsDnsCacheClearHandler.DnsHealthEvidence(false, true, true)
                : new WindowsDnsCacheClearHandler.DnsHealthEvidence(true, true, false)),
            _ => Task.FromResult(new ManagedActionResult(0,
                "DNS-Cache geleert; erneute Diagnose erforderlich.", false)));
        var productionAudit = new AetherAuditTrail();
        var productionRun = await new AetherManagedActionCoordinator(
                [productionHandler], productionAudit)
            .ExecuteAsync(dnsContract,
                noApproval with { ApprovalSource = AetherApprovalSource.LocalUser },
                CancellationToken.None);
        Check(productionRun.State == AetherManagedExecutionState.Completed &&
            dnsProbeCount == 2 &&
            productionAudit.Entries.Any(item => item.Kind == AetherAuditKind.UserApproval) &&
            productionAudit.Entries.Any(item => item.Kind == AetherAuditKind.Verification &&
                item.Succeeded == true),
            "production DNS handler rechecks local evidence, executes only after approval and verifies the result");

        var blockedHandler = new FakeActionHandler("network.dns-cache-clear");
        var blockedAudit = new AetherAuditTrail();
        var blockedCoordinator = new AetherManagedActionCoordinator([blockedHandler], blockedAudit);
        var blockedRun = await blockedCoordinator.ExecuteAsync(dnsContract, noApproval,
            CancellationToken.None);
        Check(blockedRun.State == AetherManagedExecutionState.ApprovalRequired &&
            blockedHandler.ExecuteCalls == 0 &&
            blockedAudit.Entries.Any(item => item.Kind == AetherAuditKind.ApprovalBlocked),
            "the productive action coordinator audits and blocks L2 without local approval");

        var approvedHandler = new FakeActionHandler("network.dns-cache-clear");
        var approvedAudit = new AetherAuditTrail();
        var approvedRun = await new AetherManagedActionCoordinator([approvedHandler], approvedAudit)
            .ExecuteAsync(dnsContract,
                noApproval with { ApprovalSource = AetherApprovalSource.LocalUser },
                CancellationToken.None);
        Check(approvedRun.State == AetherManagedExecutionState.Completed &&
            approvedHandler.ExecuteCalls == 1 &&
            approvedAudit.Entries.Any(item => item.Kind == AetherAuditKind.UserApproval) &&
            approvedAudit.Entries.Any(item => item.Kind == AetherAuditKind.Verification &&
                item.Succeeded == true),
            "locally approved execution rechecks, runs an allowlisted handler, verifies and audits");

        var rollbackHandler = new FakeActionHandler("network.dns-cache-clear")
            { VerificationPassed = false, RollbackVerificationPassed = true };
        var rollbackAudit = new AetherAuditTrail();
        var rollbackRun = await new AetherManagedActionCoordinator([rollbackHandler], rollbackAudit)
            .ExecuteAsync(dnsContract,
                noApproval with { ApprovalSource = AetherApprovalSource.LocalUser },
                CancellationToken.None);
        Check(rollbackRun.State == AetherManagedExecutionState.RolledBack &&
            rollbackHandler.RollbackCalls == 1 &&
            rollbackAudit.Entries.Any(item => item.Kind == AetherAuditKind.Rollback),
            "failed verification invokes and verifies the declared rollback path");

        var staleHandler = new FakeActionHandler("network.dns-cache-clear")
            { RecheckPassed = false };
        var staleRun = await new AetherManagedActionCoordinator([staleHandler], new AetherAuditTrail())
            .ExecuteAsync(dnsContract,
                noApproval with { ApprovalSource = AetherApprovalSource.LocalUser },
                CancellationToken.None);
        Check(staleRun.State == AetherManagedExecutionState.ConditionChanged &&
            staleHandler.ExecuteCalls == 0,
            "a resolved or changed problem is rechecked and never executed");

        var directory = Path.Combine(Path.GetTempPath(), "AetherAudit-" + Guid.NewGuid().ToString("N"));
        var auditPath = Path.Combine(directory, "audit.json");
        try
        {
            var audit = new AetherAuditTrail(auditPath);
            await audit.RecordAsync(AetherAuditKind.Diagnosis, "health.read", "test",
                "read-only measurement", AetherActionRisk.L0ReadOnly, true,
                DateTimeOffset.UtcNow.AddDays(-31), CancellationToken.None);
            await audit.RecordAsync(AetherAuditKind.UserApproval, "windows.restart", "Local UI",
                "explicit approval", AetherActionRisk.L3PrivilegedSecurity, true,
                DateTimeOffset.UtcNow, CancellationToken.None);
            var restored = new AetherAuditTrail(auditPath);
            Check(restored.Entries.Count == 1 &&
                restored.Entries[0].Kind == AetherAuditKind.UserApproval &&
                restored.Entries[0].Sequence == 0,
                "audit persists atomically and applies the 30-day retention window");
            var corrupt = JsonSerializer.Deserialize<AetherAuditEntry[]>(
                File.ReadAllText(auditPath), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            corrupt[0] = corrupt[0] with { Detail = "tampered" };
            File.WriteAllText(auditPath, JsonSerializer.Serialize(corrupt,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var damaged = new AetherAuditTrail(auditPath);
            Check(damaged.Error is not null && damaged.Entries.Count == 0,
                "audit hash tampering is rejected and exposed as a persistent audit error");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        var snapshot = AetherSystemHealthSnapshot.Empty(now) with
        {
            Observations = AetherSystemHealthSnapshot.Empty(now).Observations.SetItem(
                "windows.restart", new("windows.restart", AetherHealthDomain.Windows, "WindowsProbe",
                    "pending restart", AetherHealthAvailability.Available,
                    AetherHealthClassification.RestartRequired, now))
        };
        var fakeRestart = new FakeRestartHandler();
        var restartCoordinator = new AetherRestartCoordinator(fakeRestart);
        var restartState = restartCoordinator.Evaluate(snapshot);
        Check(restartState.Need == AetherRestartNeed.Required,
            "restart coordinator aggregates canonical restart observations");
        var restartAudit = new AetherAuditTrail();
        var declined = await restartCoordinator.RequestRestartAsync(restartState,
            AetherRestartChoice.Later, noApproval,
            restartAudit, CancellationToken.None);
        Check(!declined && fakeRestart.Calls == 0 &&
            restartAudit.Entries.Any(item => item.Kind == AetherAuditKind.UserRejection),
            "declined restart is audited and never invokes the restart path");
        try
        {
            await restartCoordinator.RequestRestartAsync(restartState, AetherRestartChoice.RestartNow,
                noApproval, restartAudit, CancellationToken.None);
            throw new InvalidOperationException("Restart without user approval was accepted.");
        }
        catch (UnauthorizedAccessException) { Check(true, "restart is blocked without approval and elevation"); }
        var restarted = await restartCoordinator.RequestRestartAsync(restartState,
            AetherRestartChoice.RestartNow,
            noApproval with { ApprovalSource = AetherApprovalSource.LocalUser },
            restartAudit, CancellationToken.None);
        Check(restarted && fakeRestart.Calls == 1 &&
            restartAudit.Entries.Any(item => item.Kind == AetherAuditKind.Restart &&
                item.Succeeded == true),
            "confirmed restart invokes only the elevation-gated host and audits the result");
        var blockedHandlerForPreparation = new FakeRestartHandler();
        var failedPreparationAudit = new AetherAuditTrail();
        var restoreAfterPreparationFailure = 0;
        var failedPreparationCoordinator = new AetherRestartCoordinator(
            blockedHandlerForPreparation,
            _ => Task.FromResult(new AetherActionCheck(false, "active AETHER operation")),
            _ => { restoreAfterPreparationFailure++; return Task.CompletedTask; });
        try
        {
            await failedPreparationCoordinator.RequestRestartAsync(restartState,
                AetherRestartChoice.RestartNow,
                noApproval with { ApprovalSource = AetherApprovalSource.LocalUser },
                failedPreparationAudit, CancellationToken.None);
            throw new InvalidOperationException("Restart with a failed preparation was accepted.");
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith(
            "Neustartvorbereitung blockiert:", StringComparison.Ordinal))
        {
            Check(blockedHandlerForPreparation.Calls == 0 && restoreAfterPreparationFailure == 1 &&
                failedPreparationAudit.Entries.Any(item => item.Kind == AetherAuditKind.Verification &&
                    item.Succeeded == false),
                "failed AETHER preparation is audited, restored, and blocks the host call");
        }
        var restoreAfterUacCancel = 0;
        var cancelledPreparationCoordinator = new AetherRestartCoordinator(
            new FakeRestartHandler { Accepted = false },
            _ => Task.FromResult(new AetherActionCheck(true, "fake preparation passed")),
            _ => { restoreAfterUacCancel++; return Task.CompletedTask; });
        var cancelledPreparation = await cancelledPreparationCoordinator.RequestRestartAsync(
            restartState, AetherRestartChoice.RestartNow,
            noApproval with { ApprovalSource = AetherApprovalSource.LocalUser },
            new AetherAuditTrail(), CancellationToken.None);
        Check(!cancelledPreparation && restoreAfterUacCancel == 1,
            "UAC or host cancellation restores prepared AETHER runtime state");
        var refusedRestart = new FakeRestartHandler { Accepted = false };
        var refusedAudit = new AetherAuditTrail();
        var refused = await new AetherRestartCoordinator(refusedRestart).RequestRestartAsync(
            restartState, AetherRestartChoice.RestartNow,
            noApproval with { ApprovalSource = AetherApprovalSource.LocalUser },
            refusedAudit, CancellationToken.None);
        Check(!refused && refusedRestart.Calls == 1 &&
            refusedAudit.Entries.Any(item => item.Kind == AetherAuditKind.UserRejection) &&
            !refusedAudit.Entries.Any(item => item.Kind == AetherAuditKind.Restart &&
                item.Succeeded == true),
            "declined UAC or host confirmation is audited and never reported as a scheduled restart");

        var maintenanceNow = DateTimeOffset.UtcNow;
        var maintenanceRequest = new AetherMaintenanceRequest(
            AetherMaintenanceProtocol.CurrentVersion, Guid.NewGuid(), Guid.NewGuid(),
            "windows.restart", AetherMaintenanceProtocol.RestartActionVersion,
            maintenanceNow, maintenanceNow + TimeSpan.FromMinutes(1), Guid.NewGuid(),
            "0.8.0-beta.1", LocalApprovalPersisted: true,
            new AetherMaintenanceArguments("Windows meldet einen ausstehenden Neustart."));
        var maintenanceBytes = AetherMaintenanceProtocol.SerializeRequest(maintenanceRequest);
        Check(AetherMaintenanceProtocol.DeserializeRequest(maintenanceBytes, maintenanceNow) ==
            maintenanceRequest,
            "the versioned maintenance protocol round-trips the exact typed, approved action");
        var commandInjection = JsonSerializer.SerializeToUtf8Bytes(maintenanceRequest with
        {
            ActionId = "cmd.exe"
        }, AetherMaintenanceProtocol.JsonOptions);
        Check(Throws<InvalidDataException>(() =>
                AetherMaintenanceProtocol.DeserializeRequest(commandInjection, maintenanceNow)),
            "unknown executable and shell actions fail the fixed restart allowlist");
        var pathInjection = System.Text.Encoding.UTF8.GetString(maintenanceBytes)
            .Replace("\"reason\":\"Windows meldet einen ausstehenden Neustart.\"",
                "\"reason\":\"safe\",\"path\":\"..\\\\outside.exe\"", StringComparison.Ordinal);
        Check(Throws<JsonException>(() => AetherMaintenanceProtocol.DeserializeRequest(
                System.Text.Encoding.UTF8.GetBytes(pathInjection), maintenanceNow)),
            "additional path fields and traversal data are rejected by the closed request schema");
        Check(Throws<InvalidDataException>(() =>
                AetherMaintenanceProtocol.DeserializeRequest(
                    JsonSerializer.SerializeToUtf8Bytes(maintenanceRequest with
                    { LocalApprovalPersisted = false }, AetherMaintenanceProtocol.JsonOptions),
                    maintenanceNow)),
            "the maintenance host protocol requires locally persisted user approval");
        Check(Throws<InvalidDataException>(() =>
                AetherMaintenanceProtocol.DeserializeRequest(maintenanceBytes,
                    maintenanceNow + TimeSpan.FromMinutes(3))),
            "expired requests cannot reach a maintenance action");

        var replayDirectory = Path.Combine(Path.GetTempPath(),
            "AetherMaintenanceReplay-" + Guid.NewGuid().ToString("N"));
        var replayPath = Path.Combine(replayDirectory, "consumed.json");
        try
        {
            var replay = new AetherMaintenanceReplayGuard(replayPath);
            Check(await replay.TryConsumeAsync(maintenanceRequest, maintenanceNow, CancellationToken.None),
                "the first valid maintenance request consumes a durable one-time replay entry");
            Check(!await new AetherMaintenanceReplayGuard(replayPath).TryConsumeAsync(
                    maintenanceRequest, maintenanceNow, CancellationToken.None),
                "a consumed request remains blocked across replay-guard instances");
            Check(!await replay.TryConsumeAsync(maintenanceRequest with
                { RequestId = Guid.NewGuid() }, maintenanceNow, CancellationToken.None),
                "a nonce cannot be reused under a different request identifier");
        }
        finally
        {
            if (Directory.Exists(replayDirectory)) Directory.Delete(replayDirectory, recursive: true);
        }
        return _checks;
    }

    private static bool Throws<TException>(Action action) where TException : Exception
    {
        try { action(); return false; }
        catch (TException) { return true; }
    }

    private sealed class FakeRestartHandler : IAetherWindowsRestartHandler
    {
        internal int Calls { get; private set; }
        internal string? Reason { get; private set; }
        internal bool Accepted { get; init; } = true;
        public Task<bool> RequestRestartAsync(string reason, CancellationToken token)
        { Calls++; Reason = reason; return Task.FromResult(Accepted); }
    }

    private sealed class FakeActionHandler(string actionId) : IAetherManagedActionHandler
    {
        internal bool RecheckPassed { get; init; } = true;
        internal bool VerificationPassed { get; init; } = true;
        internal bool RollbackVerificationPassed { get; init; } = true;
        internal int ExecuteCalls { get; private set; }
        internal int RollbackCalls { get; private set; }
        public string ActionId { get; } = actionId;
        public Task<AetherActionCheck> RecheckAsync(AetherManagedRepairContract contract,
            CancellationToken token) =>
            Task.FromResult(new AetherActionCheck(RecheckPassed, "fixture still present"));
        public Task ExecuteAsync(AetherManagedRepairContract contract, CancellationToken token)
        { ExecuteCalls++; return Task.CompletedTask; }
        public Task<AetherActionCheck> VerifyAsync(AetherManagedRepairContract contract,
            CancellationToken token) =>
            Task.FromResult(new AetherActionCheck(VerificationPassed, "fixture execution verified"));
        public Task RollbackAsync(AetherManagedRepairContract contract, CancellationToken token)
        { RollbackCalls++; return Task.CompletedTask; }
        public Task<AetherActionCheck> VerifyRollbackAsync(AetherManagedRepairContract contract,
            CancellationToken token) =>
            Task.FromResult(new AetherActionCheck(RollbackVerificationPassed, "fixture rollback verified"));
    }
}
