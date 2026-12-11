namespace argus.Server.OperationalHealth;

/// <summary>
/// Fixed-size process-local queue. Producers never wait: a full queue drops
/// the newest item and the drop is visible to the slice worker as a gap.
/// </summary>
public sealed class BoundedTelemetryQueue<T>
{
    private readonly Queue<T> _items = new();
    private readonly int _capacity;
    private readonly object _gate = new();

    public BoundedTelemetryQueue(int capacity)
    {
        if (capacity is < 1 or > 100_000)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _capacity = capacity;
    }

    public long Dropped { get; private set; }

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

    public bool TryEnqueue(T item)
    {
        lock (_gate)
        {
            if (_items.Count >= _capacity)
            {
                Dropped++;
                return false;
            }

            _items.Enqueue(item);

            return true;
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
