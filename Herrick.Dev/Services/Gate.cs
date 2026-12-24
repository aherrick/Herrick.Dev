namespace Herrick.Dev.Services;

/// <summary>Lets one in at a time. Whoever is in leaves by disposing of the result.</summary>
public sealed class Gate
{
    readonly SemaphoreSlim semaphore = new(1, 1);

    public async Task<IDisposable> Enter(CancellationToken ct)
    {
        await semaphore.WaitAsync(ct);
        return new Exit(semaphore);
    }

    sealed class Exit(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }
}
