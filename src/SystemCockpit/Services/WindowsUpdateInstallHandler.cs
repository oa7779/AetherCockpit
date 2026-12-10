using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.Json;
using AetherOperations;

namespace SystemCockpit.Services;

internal sealed class WindowsUpdateInstallHandler : IAetherManagedActionHandler
{
    private readonly Func<WindowsUpdateSelection, CancellationToken, Task<ManagedActionResult>> _search;
    private readonly Func<WindowsUpdateSelection, CancellationToken, Task<ManagedActionResult>> _install;
    private readonly ConcurrentDictionary<string, ManagedActionResult> _results = new(StringComparer.Ordinal);

    internal WindowsUpdateInstallHandler()
        : this(SearchAsync, InstallAsync)
    {
    }

    internal WindowsUpdateInstallHandler(
        Func<WindowsUpdateSelection, CancellationToken, Task<ManagedActionResult>> search,
        Func<WindowsUpdateSelection, CancellationToken, Task<ManagedActionResult>> install)
    {
        _search = search ?? throw new ArgumentNullException(nameof(search));
        _install = install ?? throw new ArgumentNullException(nameof(install));
    }

    public string ActionId => "windows.update.install";

    public async Task<AetherActionCheck> RecheckAsync(
        AetherManagedRepairContract contract, CancellationToken token)
    {
        var selection = RequireSelection(contract);
        var result = await _search(selection, token).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Truncated)
            throw new InvalidDataException(
                $"Windows Update recheck incomplete (exit={result.ExitCode}, truncated={result.Truncated}).");
        using var document = JsonDocument.Parse(result.Output);
        var root = document.RootElement;
        if (!root.TryGetProperty("resultCode", out var resultCode) || resultCode.GetInt32() != 2 ||
            !root.TryGetProperty("serverSelection", out var serverSelection) || serverSelection.GetInt32() != 0 ||
            !root.TryGetProperty("updates", out var updates) || updates.ValueKind != JsonValueKind.Array)
            return new(false, "Configured Windows Update source did not return a complete update inventory.");
        var matches = updates.EnumerateArray().Count(item =>
            item.TryGetProperty("updateId", out var updateId) && updateId.TryGetGuid(out var id) &&
            id == selection.UpdateId &&
            item.TryGetProperty("revision", out var revision) && revision.TryGetInt32(out var number) &&
            number == selection.Revision &&
            item.TryGetProperty("eulaHash", out var eulaHash) &&
            string.Equals(eulaHash.GetString(), selection.EulaHash, StringComparison.OrdinalIgnoreCase));
        return new(matches == 1, matches == 1
            ? "Exact update ID, revision, and EULA hash remain offered by the configured source."
            : "Exact reviewed update identity is no longer uniquely offered; no installation occurred.");
    }

    public async Task ExecuteAsync(AetherManagedRepairContract contract, CancellationToken token)
    {
        var selection = RequireSelection(contract);
        var result = await _install(selection, token).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Truncated)
            throw new InvalidOperationException(
                $"Windows Update installation was not complete (exit={result.ExitCode}, truncated={result.Truncated}).");
        if (!_results.TryAdd(Key(selection), result))
            throw new InvalidOperationException("An identical Windows Update action is already being verified.");
    }

    public Task<AetherActionCheck> VerifyAsync(
        AetherManagedRepairContract contract, CancellationToken token)
    {
        var selection = RequireSelection(contract);
        if (!_results.TryRemove(Key(selection), out var result))
            return Task.FromResult(new AetherActionCheck(false,
                "No matching completed Windows Update result is available for verification."));
        using var document = JsonDocument.Parse(result.Output);
        var root = document.RootElement;
        var matches = TryGuid(root, "updateId", out var updateId) && updateId == selection.UpdateId &&
            TryInt32(root, "revision", out var revision) && revision == selection.Revision &&
            TryString(root, "eulaHash", out var eulaHash) &&
            string.Equals(eulaHash, selection.EulaHash, StringComparison.OrdinalIgnoreCase) &&
            TryInt32(root, "installResultCode", out var installCode) && installCode == 2 &&
            TryInt32(root, "installHResult", out var installHResult) && installHResult == 0 &&
            TryInt32(root, "installUpdateResultCode", out var itemCode) && itemCode == 2 &&
            TryInt32(root, "installUpdateHResult", out var itemHResult) && itemHResult == 0 &&
            root.TryGetProperty("rebootRequested", out var rebootRequested) &&
            rebootRequested.ValueKind == JsonValueKind.False;
        var rebootRequired = root.TryGetProperty("rebootRequired", out var reboot) &&
            reboot.ValueKind == JsonValueKind.True;
        return Task.FromResult(new AetherActionCheck(matches,
            matches
                ? $"Exact update installation verified; rebootRequired={rebootRequired}."
                : "Windows Update result did not match the approved identity or successful installation codes."));
    }

    public Task RollbackAsync(AetherManagedRepairContract contract, CancellationToken token) =>
        throw new InvalidOperationException("Windows Update does not provide a generic automatic rollback.");

    public Task<AetherActionCheck> VerifyRollbackAsync(
        AetherManagedRepairContract contract, CancellationToken token) =>
        Task.FromResult(new AetherActionCheck(false,
            "Windows Update does not provide a generic automatic rollback."));

    private static WindowsUpdateSelection RequireSelection(AetherManagedRepairContract contract) =>
        contract.UpdateSelection ??
        throw new InvalidDataException("Exact local Windows Update selection is missing.");

    private static string Key(WindowsUpdateSelection selection) =>
        $"{selection.UpdateId:D}:{selection.Revision.ToString(CultureInfo.InvariantCulture)}:{selection.EulaHash.ToUpperInvariant()}";

    private static bool TryGuid(JsonElement root, string name, out Guid value)
    {
        value = default;
        return root.TryGetProperty(name, out var item) && item.TryGetGuid(out value);
    }

    private static bool TryInt32(JsonElement root, string name, out int value)
    {
        value = default;
        return root.TryGetProperty(name, out var item) && item.TryGetInt32(out value);
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = "";
        if (!root.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.String)
            return false;
        value = item.GetString() ?? "";
        return true;
    }

    private static Task<ManagedActionResult> SearchAsync(
        WindowsUpdateSelection selection, CancellationToken token) =>
        ManagedActionRunner.RunAsync(ManagedActionCatalog.Get("windows-update-search"), token);

    private static Task<ManagedActionResult> InstallAsync(
        WindowsUpdateSelection selection, CancellationToken token) =>
        ManagedActionRunner.RunUpdateAsync(selection, token);
}
