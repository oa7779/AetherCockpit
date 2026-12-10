using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AetherOperations;
using AetherOperations.Intelligence;
using AetherOperations.Platform;
using SystemCockpit.Services;

internal static class OllamaInventorySmoke
{
    private const string ModelId = "phi4-mini:3.8b";

    private sealed record SmokeReport(
        string Status,
        string Scope,
        string? Failure,
        string? OllamaVersion,
        OllamaInventoryResponseDiagnostic? VersionResponse,
        OllamaInventoryResponseDiagnostic? TagsResponse,
        OllamaInventoryBodyInspection? OptionalTagsInspection,
        bool RuntimeStartedByAether,
        int? RuntimeProcessId,
        bool CleanupVerified);

    public static async Task<int> RunAsync()
    {
        if (AetherLocalAiStoreContract.IsAcceptanceMode ||
            AetherLocalAiStoreContract.AcceptanceProfilePath is not null)
            throw new InvalidOperationException("Der Ollama-Inventory-Smoke darf kein isoliertes Acceptance-Profil verwenden.");

        var root = AetherLocalAiStoreContract.RootPath;
        var catalogPath = AetherLocalAiStoreContract.CatalogPath;
        if (!Directory.Exists(root) || !Directory.Exists(AetherLocalAiStoreContract.ModelStorePath) ||
            !File.Exists(catalogPath))
            throw new InvalidDataException("Der bestehende AETHER-Modellstore oder Produktkatalog fehlt.");
        EnsureNoActiveRuntimeLease(root);

        var product = AetherProductModelCatalog.Current.Models.Single(item => item.ModelId == ModelId);
        if (product.QualificationStatus != AetherModelQualificationStatus.Qualified ||
            !product.ApprovedForAutomaticSelection || product.ExpectedOllamaDigest is null)
            throw new InvalidDataException("Phi-4 Mini ist nicht als qualifiziertes Produktmodell freigegeben.");

        var catalog = AetherModelCatalog.Read(catalogPath);
        var entry = catalog.Models.SingleOrDefault(item => item.Model.Id == ModelId);
        if (entry is null || entry.Provider != FabricProviderKind.Ollama ||
            !PathEquals(entry.ModelStorePath, AetherLocalAiStoreContract.ModelStorePath) ||
            entry.Model.Digest != product.ExpectedOllamaDigest ||
            !entry.Model.Offline || !entry.Model.LicenseAccepted || !entry.HardwareQualified)
            throw new InvalidDataException("Der Inventory-Smoke-Katalog stimmt nicht mit dem qualifizierten Produktmodell überein.");

        var endpoint = entry.Endpoint;
        CompatibleInferenceProvider.ValidateEndpoint(endpoint, external: false);
        var runtime = new LocalOllamaRuntime(endpoint, root, AetherOllamaExecutable.Find,
            AetherOllamaExecutable.ReadSignatureAsync);
        var diagnostics = new FabricRunDiagnostics();
        using var bootstrap = new CompatibleInferenceProvider("aether.ollama-inventory.bootstrap",
            FabricProviderKind.Ollama, endpoint);
        Uri? actualEndpoint = null;
        int? processId = null;
        string? version = null;
        OllamaInventoryResponseDiagnostic? versionResponse = null;
        OllamaInventoryResponseDiagnostic? tagsResponse = null;
        OllamaInventoryBodyInspection? optionalInspection = null;
        string? failure = null;
        var cleanupVerified = false;

        try
        {
            actualEndpoint = await runtime.EnsureAvailableAsync(bootstrap, entry.Model, diagnostics,
                CancellationToken.None).ConfigureAwait(false);
            if (diagnostics.RuntimeStartedByAether != true ||
                diagnostics.RuntimeStoreVerified != true ||
                diagnostics.RuntimeProcessId is not { } pid ||
                !LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, pid))
                throw new InvalidDataException("Der Inventory-Smoke besitzt keinen eindeutigen AETHER-Runtime-Lease.");
            processId = pid;

            using var provider = new CompatibleInferenceProvider("aether.ollama-inventory",
                FabricProviderKind.Ollama, actualEndpoint,
                runtimePolicy: new(TimeSpan.FromSeconds(catalog.KeepAliveSeconds)));
            version = await provider.ReadOllamaVersionAsync(CancellationToken.None).ConfigureAwait(false);
            versionResponse = provider.LastInventoryResponseDiagnostic;
            try
            {
                await provider.CheckModelAsync(entry.Model, CancellationToken.None).ConfigureAwait(false);
                tagsResponse = provider.LastInventoryResponseDiagnostic;
                if (provider.LastInventory is not { Reachable: true, Found: true })
                    throw new InvalidDataException("Der freigegebene Modell-Digest wurde im Ollama-Inventar nicht bestätigt.");
            }
            catch (OllamaInventoryException ex)
            {
                tagsResponse = ex.Diagnostic;
                if (ex.FailureKind is OllamaInventoryFailureKind.InvalidInventoryResponse or
                    OllamaInventoryFailureKind.MalformedInventoryResponse or
                    OllamaInventoryFailureKind.UnexpectedInventoryContentType or
                    OllamaInventoryFailureKind.UnexpectedInventoryHtmlResponse or
                    OllamaInventoryFailureKind.UnsupportedInventoryContentType)
                {
                    optionalInspection = await provider.InspectTagsResponseOnceAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }
                throw;
            }
            catch
            {
                tagsResponse = provider.LastInventoryResponseDiagnostic;
                throw;
            }
        }
        catch (Exception ex)
        {
            failure = $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            try
            {
                await LocalOllamaRuntime.StopOwnedAsync(diagnostics).ConfigureAwait(false);
            }
            catch (Exception cleanupError)
            {
                failure = failure is null
                    ? $"CleanupFailure: {cleanupError.GetType().Name}: {cleanupError.Message}"
                    : $"{failure}; CleanupFailure: {cleanupError.GetType().Name}: {cleanupError.Message}";
            }

            var leasePath = Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName);
            var listenerStopped = actualEndpoint is null || processId is null ||
                !LocalOllamaRuntime.IsListenerOwnedBy(actualEndpoint.Port, processId.Value);
            var processStopped = true;
            if (processId is { } pid)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    processStopped = process.HasExited;
                }
                catch (ArgumentException) { }
            }
            cleanupVerified = !File.Exists(leasePath) && listenerStopped && processStopped;
            if (!cleanupVerified)
                failure = failure is null
                    ? "CleanupVerificationFailure: AETHER lease, listener or process remains."
                    : $"{failure}; CleanupVerificationFailure: AETHER lease, listener or process remains.";
        }

        var report = new SmokeReport(
            failure is null ? "PASSED" : "BLOCKED",
            "GET /api/version and GET /api/tags only; no model load or inference",
            failure, version, versionResponse, tagsResponse, optionalInspection,
            diagnostics.RuntimeStartedByAether == true, processId, cleanupVerified);
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return failure is null ? 0 : 1;
    }

    private static void EnsureNoActiveRuntimeLease(string root)
    {
        var leasePath = Path.Combine(root, AetherLocalAiStoreContract.RuntimeLeaseFileName);
        if (File.Exists(leasePath))
            throw new InvalidOperationException("Vor dem Inventory-Smoke ist bereits ein AETHER-Runtime-Lease aktiv.");
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
