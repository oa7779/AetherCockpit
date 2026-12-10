namespace AetherOperations.Intelligence;

public enum AetherHardwareTier
{
    Tier0Deterministic,
    Tier1SmallLocal,
    Tier2Local,
    Tier3AdvancedLocal
}

public sealed record AetherHardwareTierAssessment(
    AetherHardwareTier Tier,
    string Label,
    string Detail,
    bool MeasurementsComplete);

public static class AetherHardwareTiers
{
    private const long Gib = 1024L * 1024 * 1024;
    private const long RamReserveBytes = 8 * Gib;
    private const long VramReserveBytes = 2 * Gib;

    public static AetherHardwareTierAssessment Evaluate(AetherSetupHardware hardware)
    {
        ArgumentNullException.ThrowIfNull(hardware);
        if (!hardware.Is64BitOperatingSystem || hardware.WindowsVersion is null ||
            hardware.WindowsVersion < new Version(10, 0, 19045) ||
            string.IsNullOrWhiteSpace(hardware.CpuName) ||
            hardware.LogicalProcessors is null or <= 0 ||
            hardware.InstalledRamBytes is null or <= 0 ||
            hardware.AvailableRamBytes is null or < 0 ||
            hardware.Gpus.IsDefault ||
            hardware.Gpus.Any(gpu => string.IsNullOrWhiteSpace(gpu.Name)) ||
            hardware.FreeModelStoreBytes is null or < 0)
            return Result(AetherHardwareTier.Tier0Deterministic, false,
                "Hardwaremessungen oder unterstützte Systemvoraussetzungen fehlen. AETHER bleibt beim deterministischen Produktpfad.");

        if (hardware.InstalledRamBytes < 16 * Gib || hardware.AvailableRamBytes <= RamReserveBytes)
            return Result(AetherHardwareTier.Tier0Deterministic, true,
                "Nach der 8-GiB-RAM-Reserve ist kein belastbares lokales Modellbudget nachgewiesen.");

        var measuredDiscreteGpu = hardware.Gpus.Any(gpu =>
            gpu.DedicatedVramBytes is > 0 &&
            gpu.AvailableVramBytes is >= 0 &&
            !string.IsNullOrWhiteSpace(gpu.DriverVersion));

        if (hardware.InstalledRamBytes >= 32 * Gib &&
            hardware.AvailableRamBytes >= 16 * Gib &&
            hardware.Gpus.Any(gpu => HasGpuCapacity(gpu, 8 * Gib, 4 * Gib)))
            return Result(AetherHardwareTier.Tier3AdvancedLocal, true,
                "Mindestens 32 GiB RAM sowie mindestens 8 GiB dedizierter und 4 GiB verfügbarer VRAM gemessen. Keine Modellqualifikation abgeleitet.");

        if (hardware.InstalledRamBytes >= 24 * Gib && hardware.AvailableRamBytes > RamReserveBytes ||
            hardware.Gpus.Any(gpu => HasGpuCapacity(gpu, 4 * Gib, VramReserveBytes)))
            return Result(AetherHardwareTier.Tier2Local, true,
                "Erweiterte RAM- oder dedizierte VRAM-Kapazität gemessen. UMA/shared GPU memory wird nicht als zusätzlicher VRAM gezählt.");

        return Result(AetherHardwareTier.Tier1SmallLocal, true,
            measuredDiscreteGpu
                ? "Grundlegendes lokales Ressourcenprofil. Ein Modell benötigt weiterhin einen eigenen Katalog- und Peak-Ressourcennachweis."
                : "CPU-/iGPU-orientiertes Grundprofil. Shared GPU memory bleibt Teil des System-RAM-Budgets.");
    }

    private static bool HasGpuCapacity(AetherSetupGpu gpu, long totalRequired, long availableRequired) =>
        gpu.DedicatedVramBytes >= totalRequired &&
        gpu.AvailableVramBytes >= availableRequired &&
        !string.IsNullOrWhiteSpace(gpu.DriverVersion);

    private static AetherHardwareTierAssessment Result(
        AetherHardwareTier tier, bool measurementsComplete, string detail)
    {
        var label = tier switch
        {
            AetherHardwareTier.Tier0Deterministic => "Tier 0 · Deterministisch",
            AetherHardwareTier.Tier1SmallLocal => "Tier 1 · Small / CPU-iGPU",
            AetherHardwareTier.Tier2Local => "Tier 2 · Local",
            AetherHardwareTier.Tier3AdvancedLocal => "Tier 3 · Advanced",
            _ => throw new ArgumentOutOfRangeException(nameof(tier))
        };
        return new(tier, label, detail, measurementsComplete);
    }
}
