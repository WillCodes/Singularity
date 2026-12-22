using Singularity.Rendering;
using Vortice.Direct3D11;

namespace Singularity.BlackHole;

/// <summary>GPU time between Begin and End, known a few frames later, so reading it never waits.</summary>
sealed class GpuTimer(Gpu gpu) : IDisposable
{
    sealed record Slot(ID3D11Query Disjoint, ID3D11Query Start, ID3D11Query End) { public int Tag; }

    readonly Queue<Slot> _free = new(), _waiting = new();
    Slot? _open;

    public void Begin()
    {
        if (!_free.TryDequeue(out _open)) _open = new(Query(QueryType.TimestampDisjoint), Query(QueryType.Timestamp), Query(QueryType.Timestamp));
        gpu.Context.Begin(_open.Disjoint);
        gpu.Context.End(_open.Start);
    }

    /// <param name="tag">Handed back with the result.</param>
    public void End(int tag = 0)
    {
        if (_open is null) return;
        gpu.Context.End(_open.End);
        gpu.Context.End(_open.Disjoint);
        _open.Tag = tag;
        _waiting.Enqueue(_open);
        _open = null;
    }

    /// <summary>The oldest finished measurement.</summary>
    public bool TryRead(out double milliseconds, out int tag)
    {
        (milliseconds, tag) = (0, 0);
        while (_waiting.TryPeek(out var slot))
        {
            if (!gpu.Context.GetData(slot.Disjoint, AsyncGetDataFlags.DoNotFlush, out QueryDataTimestampDisjoint clock)
                || !gpu.Context.GetData(slot.Start, AsyncGetDataFlags.DoNotFlush, out ulong start)
                || !gpu.Context.GetData(slot.End, AsyncGetDataFlags.DoNotFlush, out ulong end)) return false;
            _free.Enqueue(_waiting.Dequeue());
            if (clock.Disjoint) continue; // The clock changed its speed on the way.
            (milliseconds, tag) = ((end - start) * 1000.0 / clock.Frequency, slot.Tag);
            return true;
        }
        return false;
    }

    ID3D11Query Query(QueryType type) => gpu.Device.CreateQuery(new QueryDescription(type));

    public void Dispose()
    {
        if (_open is not null) _free.Enqueue(_open);
        foreach (var s in _free.Concat(_waiting)) { s.Disjoint.Dispose(); s.Start.Dispose(); s.End.Dispose(); }
        _free.Clear(); _waiting.Clear();
        _open = null;
    }
}
