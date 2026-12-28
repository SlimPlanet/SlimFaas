namespace SlimData;

// Monotone queue under QueueGate. A later item with an earlier deadline
// outlives and dominates every larger deadline at the tail. Keep equal
// deadlines so removing one occurrence cannot hide another.
internal sealed class BatchDeadlines
{
    private readonly List<long> _values = [];
    private int _head;

    internal long? Earliest => _head < _values.Count ? _values[_head] : null;

    internal void Add(long deadline)
    {
        while (_values.Count > _head && _values[^1] > deadline)
            _values.RemoveAt(_values.Count - 1);
        _values.Add(deadline);
    }

    internal void Remove(long deadline)
    {
        if (deadline != Earliest) return;
        _head++;
        if (_head == _values.Count)
            Clear();
        else if (_head >= _values.Count - _head)
        {
            // Move at most one surviving value per consumed value, amortized.
            _values.RemoveRange(0, _head);
            _head = 0;
        }
    }

    internal void Clear()
    {
        _values.Clear();
        _head = 0;
    }
}
