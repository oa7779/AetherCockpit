using System.IO;
using AetherOperations;

namespace SystemCockpit.Services;

internal sealed class WindowsDnsCacheClearHandler : IAetherManagedActionHandler
{
    internal sealed record DnsHealthEvidence(bool DefaultResolverSucceeded,
        bool ConfiguredResolverSucceeded, bool NeedsRepair);

    private readonly Func<CancellationToken, Task<DnsHealthEvidence>> _readHealth;
    private readonly Func<CancellationToken, Task<ManagedActionResult>> _clearCache;

    internal WindowsDnsCacheClearHandler()
        : this(ReadHealthAsync, ClearCacheAsync)
    {
    }

    internal WindowsDnsCacheClearHandler(
        Func<CancellationToken, Task<DnsHealthEvidence>> readHealth,
        Func<CancellationToken, Task<ManagedActionResult>> clearCache)
    {
        _readHealth = readHealth ?? throw new ArgumentNullException(nameof(readHealth));
        _clearCache = clearCache ?? throw new ArgumentNullException(nameof(clearCache));
    }

    public string ActionId => "network.dns-cache-clear";

    public async Task<AetherActionCheck> RecheckAsync(
        AetherManagedRepairContract contract, CancellationToken token)
    {
        var health = await _readHealth(token).ConfigureAwait(false);
        return new(health.NeedsRepair, health.NeedsRepair
            ? "DNS differential probe still confirms the cache-repair condition."
            : "DNS differential probe no longer confirms the cache-repair condition.");
    }

    public async Task ExecuteAsync(AetherManagedRepairContract contract, CancellationToken token)
    {
        var result = await _clearCache(token).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Truncated ||
            !result.Output.Contains("DNS-Cache geleert; erneute Diagnose erforderlich.",
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"DNS cache clear was not confirmed (exit={result.ExitCode}, truncated={result.Truncated}).");
    }

    public async Task<AetherActionCheck> VerifyAsync(
        AetherManagedRepairContract contract, CancellationToken token)
    {
        var health = await _readHealth(token).ConfigureAwait(false);
        var recovered = health.DefaultResolverSucceeded && health.ConfiguredResolverSucceeded;
        return new(recovered, recovered
            ? "DNS differential probe confirms the resolver failure is cleared."
            : "DNS differential probe did not confirm both default and configured resolver success after cache clear.");
    }

    public Task RollbackAsync(AetherManagedRepairContract contract, CancellationToken token) =>
        throw new InvalidOperationException("The Windows DNS client cache has no deterministic rollback.");

    public Task<AetherActionCheck> VerifyRollbackAsync(
        AetherManagedRepairContract contract, CancellationToken token) =>
        Task.FromResult(new AetherActionCheck(false,
            "The Windows DNS client cache has no deterministic rollback."));

    private static async Task<DnsHealthEvidence> ReadHealthAsync(CancellationToken token)
    {
        var result = await ManagedActionRunner.RunAsync(
            ManagedActionCatalog.Get("dns-health"), token).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.Truncated)
            throw new InvalidDataException(
                $"DNS differential probe was incomplete (exit={result.ExitCode}, truncated={result.Truncated}).");
        using var document = System.Text.Json.JsonDocument.Parse(result.Output);
        var root = document.RootElement;
        return new(root.GetProperty("defaultSucceeded").GetBoolean(),
            root.GetProperty("directSucceeded").GetBoolean(),
            root.GetProperty("needsRepair").GetBoolean());
    }

    private static Task<ManagedActionResult> ClearCacheAsync(CancellationToken token) =>
        ManagedActionRunner.RunAsync(ManagedActionCatalog.Get("dns-cache-clear"), token);
}
