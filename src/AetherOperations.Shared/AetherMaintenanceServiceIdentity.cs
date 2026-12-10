namespace AetherOperations.Shared;

internal static class AetherMaintenanceServiceIdentity
{
    internal const string ProductId = "7B0C30A1-7DB4-45B7-A872-F94664465F40";
    internal const string ComponentId = "aether-maintenance-service";
    internal const string ServiceName = "AetherMaintenanceService";
    internal const string DisplayName = "AETHER Maintenance Service";
    internal const string Description = "AETHER-owned, locally authenticated maintenance worker.";
    internal const string ProductName = "AETHER Maintenance Service";
    internal const string CompanyName = "Olaf Weins";
    internal const string ServiceDirectory = "AetherMaintenanceService";
    internal const string ExecutableName = "AetherMaintenanceService.exe";
    internal const string ServiceAccount = @"NT SERVICE\AetherMaintenanceService";
    internal const string StartType = "Automatic";
    internal const string RecoveryPolicyId = "restart-once-60s-reset-24h";
    internal const string PipeName = "AetherMaintenanceService-v1";
    internal const string LedgerRelativePath =
        @"AetherCockpit\MaintenanceService\maintenance-ledger.json";
    internal const int ProtocolVersion = AetherMaintenanceServiceProtocol.CurrentVersion;
}
