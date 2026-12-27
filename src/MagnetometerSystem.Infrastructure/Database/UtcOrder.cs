namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>
/// 把按时间文本顺序读到的读数编号排成（UTC 时刻，编号）顺序。同一种写法（偏移相同）的文本本来就按时间先后，
/// 因此读到的内容是几段各自有序的序列交错在一起，通常只有两三段：逐条接到合适的段后面，最后合并，不必整体排序。
/// 写法再杂也只是段数变多，结果不变。合并时逐块释放各段。
/// </summary>
internal sealed class UtcOrder
{
    private const int CancelCheckInterval = 4096;
    private const int MaxBlock = 65_536;

    private sealed class Run
    {
        private readonly List<(long Ticks, long Id)[]?> _blocks = [];
        private int _lastCount, _block, _next;
        public (long Ticks, long Id) Last { get; private set; }

        public void Add((long Ticks, long Id) key)
        {
            if (_blocks.Count == 0 || _lastCount == _blocks[^1]!.Length)
            {
                // 从小块开始：写法很杂时段数多而每段很短。
                _blocks.Add(new (long, long)[_blocks.Count == 0 ? 16 : Math.Min(MaxBlock, _blocks[^1]!.Length * 4)]);
                _lastCount = 0;
            }
            _blocks[^1]![_lastCount++] = Last = key;
        }

        public bool TryTake(out (long Ticks, long Id) key)
        {
            key = default;
            if (_block == _blocks.Count) return false;
            var block = _blocks[_block]!;
            key = block[_next++];
            if (_next == (_block == _blocks.Count - 1 ? _lastCount : block.Length))
            {
                _blocks[_block++] = null;
                _next = 0;
            }
            return true;
        }
    }

    /// <summary>各段按末尾从晚到早排列。</summary>
    private readonly List<Run> _runs = [];

    public int Count { get; private set; }

    public void Add(long ticks, long id)
    {
        var key = (ticks, id);
        // 接到末尾不晚于它的第一段；它前面各段的末尾都更晚，所以排列不变。没有这样的段时新开一段，放在最后。
        int low = 0, high = _runs.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (_runs[middle].Last.CompareTo(key) <= 0) high = middle; else low = middle + 1;
        }
        if (low == _runs.Count) _runs.Add(new Run());
        _runs[low].Add(key);
        Count++;
    }

    /// <summary>取出排好的编号；只能调用一次。</summary>
    public long[] TakeIds(CancellationToken ct)
    {
        var ids = new long[Count];
        var heads = new PriorityQueue<Run, (long Ticks, long Id)>();
        foreach (var run in _runs)
            if (run.TryTake(out var first)) heads.Enqueue(run, first);
        for (int i = 0; heads.TryDequeue(out var run, out var key); i++)
        {
            if (i % CancelCheckInterval == 0) ct.ThrowIfCancellationRequested();
            ids[i] = key.Id;
            if (run.TryTake(out var next)) heads.Enqueue(run, next);
        }
        return ids;
    }
}
