using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SystemCockpit.Services;

internal sealed record GuardianCaseDelivery(
    string CaseId, string DeliveryKey, DateTimeOffset QueuedAt, int AttemptCount,
    DateTimeOffset? LastAttemptAt, DateTimeOffset? NextAttemptAt, string Category,
    string Severity, string Payload);

internal sealed class GuardianCaseDeliveryQueue
{
    private const int MaximumPending = 256;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly byte[] Entropy =
        SHA256.HashData(Encoding.UTF8.GetBytes("AETHER Guardian delivery queue v1"));
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal GuardianCaseDeliveryQueue(string? path = null)
    {
        _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AetherCockpit", "Guardian", "delivery-queue.bin");
    }

    internal async Task EnqueueAsync(GuardianCase incident, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(incident);
        var key = incident.Id + ":" + incident.LastOccurrenceId;
        var now = DateTimeOffset.UtcNow;
        var payload = JsonSerializer.Serialize(new
        {
            schema = 1,
            caseId = incident.Id,
            correlationKey = incident.CorrelationKey,
            state = incident.State.ToString(),
            severity = incident.Severity.ToString(),
            category = Category(incident),
            occurredAt = incident.LastFindingAt,
            incident.Components,
            symptom = incident.LastFinding,
            evidence = incident.Evidence.TakeLast(32),
            actions = incident.Actions.TakeLast(16),
            incident.Effect,
            incident.AiSummary,
            pendingDecision = incident.PendingDecision,
            privacy = "Technischer Minimalumfang; Secrets und unbeschränkte Rohlogs ausgeschlossen."
        }, Json);

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = await ReadCoreAsync(token).ConfigureAwait(false);
            if (queue.Any(item => item.DeliveryKey == key)) return;
            queue.Add(new(incident.Id, key, now, 0, null, now, Category(incident),
                incident.Severity.ToString(), payload));
            if (queue.Count > MaximumPending)
                throw new InvalidOperationException("Offline-Eskalationsqueue ist voll; kein Fall wurde gelöscht oder ersetzt.");
            await WriteCoreAsync(queue, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task<IReadOnlyList<GuardianCaseDelivery>> PendingAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return (await ReadCoreAsync(token).ConfigureAwait(false)).ToArray(); }
        finally { _gate.Release(); }
    }

    internal async Task MarkAttemptAsync(string deliveryKey, bool acknowledged, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = await ReadCoreAsync(token).ConfigureAwait(false);
            var index = queue.FindIndex(item => item.DeliveryKey == deliveryKey);
            if (index < 0) return;
            if (acknowledged)
            {
                queue.RemoveAt(index);
            }
            else
            {
                var item = queue[index];
                var attempts = item.AttemptCount + 1;
                var minutes = Math.Min(60, Math.Pow(2, Math.Min(attempts, 6)));
                var now = DateTimeOffset.UtcNow;
                queue[index] = item with
                {
                    AttemptCount = attempts,
                    LastAttemptAt = now,
                    NextAttemptAt = now.AddMinutes(minutes)
                };
            }
            await WriteCoreAsync(queue, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<List<GuardianCaseDelivery>> ReadCoreAsync(CancellationToken token)
    {
        if (!File.Exists(_path)) return [];
        var encrypted = await File.ReadAllBytesAsync(_path, token).ConfigureAwait(false);
        if (encrypted.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Offline-Eskalationsqueue überschreitet das Größenlimit.");
        var clear = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
        return JsonSerializer.Deserialize<List<GuardianCaseDelivery>>(clear, Json) ?? [];
    }

    private async Task WriteCoreAsync(List<GuardianCaseDelivery> queue, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var clear = JsonSerializer.SerializeToUtf8Bytes(queue, Json);
        if (clear.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Offline-Eskalationsqueue überschreitet das Größenlimit.");
        var encrypted = ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, encrypted, token).ConfigureAwait(false);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string Category(GuardianCase incident) =>
        incident.CorrelationKey.StartsWith("aether-", StringComparison.Ordinal) ? "AETHER" :
        incident.CorrelationKey.StartsWith("network", StringComparison.Ordinal) ? "Netzwerk" :
        incident.CorrelationKey.StartsWith("storage", StringComparison.Ordinal) ? "Storage" :
        incident.CorrelationKey.StartsWith("local-ai", StringComparison.Ordinal) ? "Local AI" :
        "Windows";
}
