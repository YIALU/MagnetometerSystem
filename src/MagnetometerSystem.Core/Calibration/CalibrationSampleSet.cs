namespace MagnetometerSystem.Core.Calibration;

/// <summary>某一时刻的拟合样本：两组样本的副本，以及这一批的单位、通道数和代号。</summary>
/// <param name="First">第一组三轴样本（X、Y、Z）。</param>
/// <param name="Second">双三轴时的第二组样本；单三轴为空。</param>
/// <param name="Unit">样本的磁场单位。</param>
/// <param name="ChannelCount">每个读数取的通道数：单三轴 3，双三轴 6。</param>
/// <param name="Generation">这一批的代号。</param>
/// <param name="ManualPoints">这一批是手动逐点记录的（每个样本是一个稳定方位的均值）；连续采集、文件和会话为 false。</param>
public sealed record CalibrationSamples(List<double[]> First, List<double[]> Second, string Unit, int ChannelCount, long Generation,
    bool ManualPoints = false)
{
    /// <summary>与两组样本逐行对应的原点号（从 1 开始）。没有编号时按数据行顺序编号。</summary>
    public int[]? PointNumbers { get; init; }

    /// <summary>外部点号只标识原始行。遍历排好序的实际点号，不按最大编号分配或补造记录。</summary>
    internal static string DescribeExternalGaps(IEnumerable<int> sortedNumbers)
    {
        int previous = 0, gaps = 0;
        string first = "";
        foreach (int number in sortedNumbers)
        {
            if (previous > 0 && number - previous > 1)
            {
                if (++gaps == 1) first = $"{previous} 与 {number} 之间";
            }
            previous = number;
        }
        return gaps == 0 ? "" : $"外部点号有 {gaps} 处断档，首处在 {first}。仅核对文件中实际提供的记录，请确认是否漏测。";
    }

    /// <summary>拟合这一批时，每组剔除异常点后至少需要的有效样本数。</summary>
    public int MinValidSamples => OrthogonalityCalculator.MinSampleCountFor(ManualPoints);
}

/// <summary>手动点的一条记录：点号（从 0 开始）和该点第一组的均值样本。</summary>
public sealed record RecordedManualPoint(int Point, double[] Sample);

/// <summary>记录、重录或撤销一个手动点之后的结果。</summary>
/// <param name="Point">点号（从 0 开始）。</param>
/// <param name="Index">该点的样本在两组样本中的位置；撤销新增的点时是它原来的位置。</param>
/// <param name="Count">之后的样本数。</param>
/// <param name="Replaced">记录时：替换了该点原有的样本；撤销时：恢复了重录之前的样本。</param>
public sealed record ManualPointChange(int Point, int Index, int Count, bool Replaced);

/// <summary>
/// 正交度拟合的一批样本：第一组三轴、双三轴时的第二组，以及这一批的单位、通道数、来源和所用通道。
/// 每换一批（开始实时采集、导入文件或会话）代号加一；带旧代号的追加、记录、撤销和清空不再生效，
/// 迟到的读数回调和在途的计算据此发现样本已经换了。所有成员都可以从任意线程调用。
/// </summary>
public sealed class CalibrationSampleSet
{
    private readonly object _lock = new();
    private readonly List<double[]> _first = new();
    private readonly List<double[]> _second = new();
    private long _generation;
    private string _unit = "";
    private int _channelCount;
    private string _sourceKey = "";
    private int[]? _map;
    private bool _manualPoints;
    private int[]? _importedNumbers;

    // 手动逐点记录时：_points[i] 是两组第 i 个样本的点号；_history 供撤销，重录时带被替换的样本。
    private readonly List<int> _points = new();
    private readonly Stack<(int Point, double[]? First, double[]? Second)> _history = new();

    /// <summary>当前这一批的代号。</summary>
    public long Generation { get { lock (_lock) return _generation; } }

    /// <summary>样本的磁场单位；还没有样本来源时为空。</summary>
    public string Unit { get { lock (_lock) return _unit; } }

    /// <summary>每个读数取的通道数：单三轴 3，双三轴 6。</summary>
    public int ChannelCount { get { lock (_lock) return _channelCount; } }

    /// <summary>样本来自哪个来源（实时布局、会话或文件）；为空表示不记来源。</summary>
    public string SourceKey { get { lock (_lock) return _sourceKey; } }

    /// <summary>取样时用的通道索引（X、Y、Z[、X2、Y2、Z2]）；导入文件有自己的列映射，为 null。</summary>
    public IReadOnlyList<int>? Map { get { lock (_lock) return _map; } }

    /// <summary>这一批是否为手动逐点记录。随批次冻结，与界面当前选中的采集方式无关。</summary>
    public bool ManualPoints { get { lock (_lock) return _manualPoints; } }

    /// <summary>第一组的样本数。</summary>
    public int Count { get { lock (_lock) return _first.Count; } }

    /// <summary>换一批样本：两组样本、单位、通道数、来源、所用通道和是否手动逐点记录一起替换，返回新的代号。</summary>
    public long Replace(IEnumerable<double[]> first, IEnumerable<double[]> second, string unit, int channelCount,
        string sourceKey = "", IReadOnlyList<int>? map = null, bool manualPoints = false, int[]? pointNumbers = null)
    {
        lock (_lock)
        {
            _first.Clear();
            _second.Clear();
            _points.Clear();
            _history.Clear();
            _first.AddRange(first);
            _second.AddRange(second);
            _unit = unit;
            _channelCount = channelCount;
            _sourceKey = sourceKey;
            _map = map?.ToArray();
            _manualPoints = manualPoints;
            _importedNumbers = pointNumbers?.ToArray();
            return ++_generation;
        }
    }

    /// <summary>
    /// 向代号为 <paramref name="generation"/> 的这一批追加一个样本，双三轴同时追加第二组。
    /// 已经换了一批时不追加并返回 -1，否则返回追加后的样本数。
    /// </summary>
    public int TryAdd(long generation, double[] first, double[]? second = null)
    {
        lock (_lock)
        {
            if (generation != _generation) return -1;
            _first.Add(first);
            if (second != null) _second.Add(second);
            return _first.Count;
        }
    }

    /// <summary>
    /// 把一个手动点记到代号为 <paramref name="generation"/> 的这一批：该点还没有样本时追加，已有时替换两组样本。
    /// 已经换了一批时不记录并返回 null。
    /// </summary>
    public ManualPointChange? TryRecordPoint(long generation, int point, double[] first, double[]? second = null)
    {
        lock (_lock)
        {
            if (generation != _generation) return null;
            if (_channelCount == 6 && second == null)
                throw new ArgumentException("双探头必须在同一姿态同时记录两组三轴。");
            int index = _points.IndexOf(point);
            if (index < 0)
            {
                _points.Add(point);
                _first.Add(first);
                if (second != null) _second.Add(second);
                _history.Push((point, null, null));
                return new ManualPointChange(point, _first.Count - 1, _first.Count, false);
            }
            _history.Push((point, _first[index], second == null ? null : _second[index]));
            _first[index] = first;
            if (second != null) _second[index] = second;
            return new ManualPointChange(point, index, _first.Count, true);
        }
    }

    /// <summary>撤销最近一次记录：新增的点去掉，重录的点恢复原来的样本。已经换了一批或没有可撤销的记录时返回 null。</summary>
    public ManualPointChange? TryUndoPoint(long generation)
    {
        lock (_lock)
        {
            if (generation != _generation || !_history.TryPop(out var change)) return null;
            int index = _points.IndexOf(change.Point);
            if (change.First == null)
            {
                // 之后的记录都已撤销，这个点必然是最后加入的。
                _points.RemoveAt(index);
                _first.RemoveAt(index);
                if (_second.Count > index) _second.RemoveAt(index);
            }
            else
            {
                _first[index] = change.First;
                if (change.Second != null) _second[index] = change.Second;
            }
            return new ManualPointChange(change.Point, index, _first.Count, change.First != null);
        }
    }

    /// <summary>已记录的手动点，按首次记录的顺序；<paramref name="last"/> 是最近一次记录（且未撤销）的点号。</summary>
    public IReadOnlyList<RecordedManualPoint> ManualPointRecords(out int? last)
    {
        lock (_lock)
        {
            last = _history.TryPeek(out var change) ? change.Point : null;
            return _points.Select((point, i) => new RecordedManualPoint(point, _first[i])).ToArray();
        }
    }

    /// <summary>清空这一批的样本，单位与来源不变。返回清掉的样本数；已经换了一批时返回 -1。</summary>
    public int TryClear(long generation)
    {
        lock (_lock)
        {
            if (generation != _generation) return -1;
            int removed = _first.Count;
            _first.Clear();
            _second.Clear();
            _points.Clear();
            _history.Clear();
            _importedNumbers = null;
            return removed;
        }
    }

    /// <summary>作废当前这一批：清空样本并推进代号，在途的追加和计算都不再生效。</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _first.Clear();
            _second.Clear();
            _points.Clear();
            _history.Clear();
            _importedNumbers = null;
            _generation++;
        }
    }

    /// <summary>两组样本的副本连同单位、通道数和代号，在同一把锁内取得。</summary>
    public CalibrationSamples Snapshot()
    {
        lock (_lock) return new CalibrationSamples(_first.ToList(), _second.ToList(), _unit, _channelCount, _generation, _manualPoints)
        {
            PointNumbers = _manualPoints && _points.Count > 0
                ? _points.Select(p => p + 1).ToArray()
                : _importedNumbers?.ToArray()
        };
    }
}
