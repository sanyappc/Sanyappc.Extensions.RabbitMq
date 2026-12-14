namespace Sanyappc.Extensions.RabbitMq.Tests;

internal sealed class Hold
{
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int entryCount;

    public int EntryCount => Volatile.Read(ref entryCount);

    public Task EnterAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref entryCount);
        entered.TrySetResult();

        return released.Task.WaitAsync(cancellationToken);
    }

    public Task WaitForEntryAsync(TimeSpan patience, CancellationToken cancellationToken) => entered.Task.WaitAsync(patience, cancellationToken);

    public void Release() => released.TrySetResult();
}
