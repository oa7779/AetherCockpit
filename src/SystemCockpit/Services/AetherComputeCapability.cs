namespace SystemCockpit.Services;

internal sealed record AetherComputeCapability(
    bool NpuIdentityDetected,
    bool NpuExecutionQualified,
    string PreferredExecution,
    string Fallback,
    string Detail);

internal sealed class AetherComputeCapabilityDetector
{
    private readonly HardwareIntelligenceReader _hardware = new();

    internal async Task<AetherComputeCapability> ReadAsync(CancellationToken token)
    {
        var npu = await _hardware.ReadAsync(HardwareClass.Npu, token).ConfigureAwait(false);
        bool identity = npu.Any(component =>
            component.Facts.Any(fact => fact.Name.Contains("NPU", StringComparison.OrdinalIgnoreCase) &&
                fact.Observation.HasValue));
        return new(identity, false, "CPU/GPU existing qualified path", "Phi/Ollama bleibt unverändert",
            identity
                ? "NPU-Geräteidentität erkannt. Execution Provider, Operatorabdeckung, Modellformat und produktiver Korrektheitslauf sind nicht qualifiziert; keine NPU-Optimierung behauptet."
                : "Keine eigenständig bestätigte NPU-Geräteidentität. Phi nutzt den bestehenden qualifizierten CPU/GPU-Ollama-Pfad.");
    }
}
