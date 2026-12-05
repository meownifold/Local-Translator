namespace LocalTranslator.Service;

internal sealed class SingleInstanceLock : IDisposable
{
    private readonly Mutex _mutex;
    private SingleInstanceLock(Mutex mutex) => _mutex = mutex;

    public static SingleInstanceLock? TryAcquire()
    {
        var mutex = new Mutex(initiallyOwned: false, "Global\\LocalTranslator.Service.Singleton.v1", out var created);
        if (!created) { mutex.Dispose(); return null; }
        return new SingleInstanceLock(mutex);
    }

    public void Dispose() => _mutex.Dispose();
}
