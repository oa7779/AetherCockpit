namespace SystemCockpit.Services;

internal enum AetherWorkPriority { Idle = 0, Low = 1, Normal = 2, High = 3, Critical = 4 }
internal enum AetherWorkChannel { Cpu, Io, Wmi, PowerShell, Network, Inference, FileSystem }

internal sealed class AetherWorkScheduler : IDisposable
{
    internal static AetherWorkScheduler Shared { get; } = new();
    private readonly Dictionary<AetherWorkChannel, SemaphoreSlim> _channels;
    private bool _performanceMode;
    private bool _disposed;

    internal AetherWorkScheduler()
    {
        _channels = new()
        {
            [AetherWorkChannel.Cpu] = new(2, 2),
            [AetherWorkChannel.Io] = new(3, 3),
            [AetherWorkChannel.Wmi] = new(1, 1),
            [AetherWorkChannel.PowerShell] = new(2, 2),
            [AetherWorkChannel.Network] = new(2, 2),
            [AetherWorkChannel.Inference] = new(1, 1),
            [AetherWorkChannel.FileSystem] = new(2, 2)
        };
    }

    internal void SetPerformanceMode(bool active) => Volatile.Write(ref _performanceMode, active);

    internal async Task<T> RunAsync<T>(AetherWorkPriority priority, AetherWorkChannel channel,
        Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Volatile.Read(ref _performanceMode) && priority is AetherWorkPriority.Idle or AetherWorkPriority.Low)
            throw new OperationCanceledException("Niedrig priorisierte Arbeit im Leistungsmodus pausiert.", token);
        var gate = _channels[channel];
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(priority == AetherWorkPriority.Critical
            ? TimeSpan.FromMinutes(3)
            : priority == AetherWorkPriority.High ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(90));
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            return await operation(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var channel in _channels.Values) channel.Dispose();
    }
}
