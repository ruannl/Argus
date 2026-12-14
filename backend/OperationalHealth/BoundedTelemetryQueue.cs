namespace argus.Server.OperationalHealth;

/// <summary>
/// Fixed-size process-local queue. Producers never wait: a full queue drops
/// the newest item and the drop is visible to the slice worker as a gap.
/// </summary>
public sealed class BoundedTelemetryQueue<T>
{
    private readonly Queue<T> _items;
    private readonly int _capacity;
    private readonly object _gate = new();
    private long _dropped;
    private int _interrupted;
    private bool _carryBoundaryLoss;

    public BoundedTelemetryQueue(int capacity)
    {
        if (capacity is < 1 or > 100_000)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _capacity = capacity;
        _items = new Queue<T>(capacity);
    }

    public long Dropped => Interlocked.Read(ref _dropped);

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    public bool TryEnqueue(T item) => TryEnqueue(() => item);

    internal bool TryEnqueue(Func<T> create)
    {
        if (!Monitor.TryEnter(_gate))
        {
            return Drop();
        }

        try
        {
            if (_items.Count == _capacity)
            {
                return Drop();
            }

            _items.Enqueue(create());

            return true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    private bool Drop()
    {
        Interlocked.Increment(ref _dropped);
        MarkInterrupted();

        return false;
    }

    // Loss is control state, not another item competing for the last slot.
    // A failed flush or skipped interval carries forward to the next seal.
    public void MarkInterrupted() => Interlocked.Exchange(ref _interrupted, 1);

    internal DateTimeOffset BeginCoverage(Func<DateTimeOffset> cutoff)
    {
        lock (_gate)
        {
            _items.Clear();
            MarkInterrupted();
            return cutoff();
        }
    }

    internal (DateTimeOffset End, T[] Items, string Disposition) SealWindow(DateTimeOffset start,
                                                                            Func<DateTimeOffset> cutoff,
                                                                            Func<T, DateTimeOffset> observedAt)
    {
        lock (_gate)
        {
            // Stamp enqueues under this same gate. A successful enqueue after
            // this snapshot cannot have been stamped before it by a waiting writer.
            DateTimeOffset end = cutoff();
            if (end <= start)
            {
                return (end, [], OperationalHealthNames.DispositionPartial);
            }

            bool loss = Interlocked.Exchange(ref _interrupted, 0) != 0;
            bool partial = loss || _carryBoundaryLoss;
            // A drop concurrent with sealing or within the same clock tick
            // can belong on either side. Never report either side as quiet.
            _carryBoundaryLoss = loss;
            var retained = new List<T>(_items.Count);
            int count = _items.Count;
            for (int index = 0; index < count; index++)
            {
                T item = _items.Dequeue();
                DateTimeOffset at = observedAt(item);
                if (at >= end)
                {
                    _items.Enqueue(item);
                }
                else if (at >= start)
                {
                    retained.Add(item);
                }
                else
                {
                    partial = true;
                }
            }

            return (end, retained.ToArray(), partial ? OperationalHealthNames.DispositionPartial : OperationalHealthNames.DispositionComplete);
        }
    }

    public (IReadOnlyList<T> Items, string Disposition) DrainSlice(int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        lock (_gate)
        {
            IReadOnlyList<T> items = Drain(maximum);
            bool interrupted = Interlocked.Exchange(ref _interrupted, 0) != 0;
            bool backlog = _items.Count != 0;
            if (backlog)
            {
                MarkInterrupted();
            }

            return (items, interrupted || backlog ? OperationalHealthNames.DispositionPartial : OperationalHealthNames.DispositionComplete);
        }
    }

    public IReadOnlyList<T> Drain(int maximum)
    {
        if (maximum < 1)
        {
            return [];
        }

        lock (_gate)
        {
            int count = Math.Min(maximum, _items.Count);
            var drained = new List<T>(count);
            for (int index = 0; index < count; index++)
            {
                drained.Add(_items.Dequeue());
            }

            return drained;
        }
    }
}
