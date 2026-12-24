namespace Aneiang.Yarp.Dashboard.Infrastructure.Plugin;

/// <summary>
/// Serializes plugin-binding mutations that compile and publish a gateway snapshot.
/// Registered as a singleton so the gate is scoped to the host lifetime rather than to a
/// static field on a controller type — the latter survives test hosts and cannot be faked.
/// </summary>
public sealed class PluginBindingPublishGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public Task WaitAsync(CancellationToken cancellationToken) =>
        _semaphore.WaitAsync(cancellationToken);

    public void Release() => _semaphore.Release();
}
