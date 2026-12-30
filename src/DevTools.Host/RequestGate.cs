namespace Aronia.DevTools.Host;

/// <summary>
/// Bounded request slots with two priorities. A waiting person's request is granted before
/// any background request, and background requests never take all the slots.
/// </summary>
internal sealed class RequestGate(int max, int maxBackground)
{
    private readonly object _lock = new();
    private readonly LinkedList<Waiter> _people = new();
    private readonly LinkedList<Waiter> _background = new();
    private int _active;
    private int _activeBackground;

    private sealed class Waiter
    {
        public TaskCompletionSource Lease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node;
        public bool Granted;
        public bool Cancelled;
    }

    private sealed class Lease(RequestGate gate, bool background) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release(background);
            }
        }
    }

    public async Task<IDisposable> AcquireAsync(bool background, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (_lock)
        {
            if (CanStart(background))
            {
                Take(background);
                return new Lease(this, background);
            }
            waiter = new Waiter();
            waiter.Node = (background ? _background : _people).AddLast(waiter);
        }

        using var registration = ct.Register(() =>
        {
            lock (_lock)
            {
                if (waiter.Granted || waiter.Cancelled)
                {
                    return;
                }
                waiter.Cancelled = true;
                (background ? _background : _people).Remove(waiter.Node!);
            }
            waiter.Lease.TrySetCanceled(ct);
        });
        await waiter.Lease.Task.ConfigureAwait(false);
        return new Lease(this, background);
    }

    private bool CanStart(bool background) =>
        background
            ? _people.Count == 0 && _active < max && _activeBackground < maxBackground
            : _active < max;

    private void Take(bool background)
    {
        _active++;
        if (background)
        {
            _activeBackground++;
        }
    }

    private void Release(bool background)
    {
        lock (_lock)
        {
            _active--;
            if (background)
            {
                _activeBackground--;
            }
            Grant();
        }
    }

    private void Grant()
    {
        while (_people.Count > 0 && _active < max)
        {
            var waiter = _people.First!.Value;
            _people.RemoveFirst();
            waiter.Granted = true;
            Take(background: false);
            waiter.Lease.TrySetResult();
        }
        while (_people.Count == 0 && _background.Count > 0 && _active < max && _activeBackground < maxBackground)
        {
            var waiter = _background.First!.Value;
            _background.RemoveFirst();
            waiter.Granted = true;
            Take(background: true);
            waiter.Lease.TrySetResult();
        }
    }
}
