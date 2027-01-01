using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Protocol;

namespace MagnetometerSystem.Core.Acquisition;

/// <summary>冻结协议身份、按通道序号排列的名称和单位，以及各通道对应的源字段位置。</summary>
public sealed class AcquisitionChannelLayout(ProtocolConfig protocol)
{
    private readonly (string, ProtocolCategory, ParserKind) _protocol = (protocol.Id, protocol.Category, protocol.ParserKind);
    private readonly string[] _names = protocol.DerivedChannelNames.ToArray();
    private readonly string[] _units = protocol.DerivedChannelUnits.ToArray();
    // 即使用户沿用相同的名称和协议 ID，交换数据段或修改字段偏移也会改变手工确认的映射。
    private readonly (int, int)[] _fields = protocol.Category == ProtocolCategory.Binary && protocol.UsesSegments
        ? protocol.Segments.Select(s => (s.Type == SegmentType.DataField ? s.ChannelIndex : -1, s.ByteCount)).ToArray()
        : protocol.FieldMappings.OrderBy(f => f.ChannelIndex).Select(f => (f.ChannelIndex, f.ByteOffset)).ToArray();

    public bool Matches(AcquisitionChannelLayout? other) =>
        other != null && _protocol == other._protocol && _fields.AsSpan().SequenceEqual(other._fields)
        && _names.AsSpan().SequenceEqual(other._names) && _units.AsSpan().SequenceEqual(other._units);

    public (int[]? First, int[]? Second) SuggestCorrection(OrthogonalityParams? first, OrthogonalityParams? second) =>
        FittingChannelMap.SuggestCorrection(_names, _units, first, second);
}

/// <summary>界面在更改选项时创建。所有可变参数都在交给采集线程之前复制。</summary>
public sealed class AcquisitionDisplay(bool hex = false, bool correct = false, OrthogonalityParams? first = null,
    OrthogonalityParams? second = null, string firstChannels = "", string secondChannels = "",
    AcquisitionChannelLayout? jointLayout = null)
{
    private readonly OrthogonalityParams? _first = first?.CopyForCorrection(), _second = second?.CopyForCorrection();
    private AcquisitionChannelLayout? _boundLayout = jointLayout;
    internal bool Hex { get; } = hex;

    /// <summary>无界面调用可以只传手工索引。在首次装入会话时固定布局，即使该会话最终没有有效帧。</summary>
    internal void BindSession(Lazy<AcquisitionChannelLayout> layout)
    {
        if (correct && _first != null)
            Interlocked.CompareExchange(ref _boundLayout, layout.Value, null);
    }

    internal bool MatchesSession(Lazy<AcquisitionChannelLayout> layout) =>
        !correct || _first == null || layout.Value.Matches(_boundLayout);

    internal MagnetometerReading Apply(OrthogonalityCorrector corrector, MagnetometerReading raw, string[] units)
    {
        if (!correct) return raw;
        if (_first == null) throw new ArgumentException("请选择第一组改正参数");
        var a = Select(firstChannels, _first);
        var secondProfile = _first.Joint?.Second ?? _second;
        var b = secondProfile == null ? null : Select(secondChannels, secondProfile);
        return corrector.ApplyToReading(_first, _second, raw, a, b);

        int[] Select(string text, OrthogonalityParams profile)
        {
            var parts = text.Split([',', '，', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || parts.Any(x => !int.TryParse(x, out _)))
                throw new ArgumentException("请明确填写三个通道索引，例如 0,1,2");
            var indices = parts.Select(int.Parse).ToArray();
            if (indices.Distinct().Count() != 3 || indices.Any(i => i < 0 || i >= raw.ChannelValues.Length))
                throw new ArgumentException("改正通道索引必须唯一且在当前通道范围内");
            var selected = indices.Select(i => OrthogonalityParams.CanonicalUnit(i < units.Length ? units[i] : "")).ToArray();
            if (selected.Distinct().Count() != 1 || string.IsNullOrEmpty(selected[0]))
                throw new ArgumentException("改正的三个通道必须具有相同磁场单位，不能包含温度或其他辅助通道");
            profile.ValidateUnit(selected[0]);
            return indices;
        }
    }
}

public sealed record AcquisitionDiagnostics(string[] Blocks, ParseRecord[] Records, long Dropped);

/// <summary>与接收队列、保存缓冲独立。界面只取走有界的诊断副本，取走后再更新列表。</summary>
internal sealed class AcquisitionPreview
{
    private const int Limit = ParseRecordLog.DefaultCapacity;
    private readonly Queue<string> _blocks = new();
    private readonly LinkedList<ParseRecord> _records = new();
    private long _dropped, _parserDropped;

    public void Append(byte[] data, bool hex, ParseRecordLog? log)
    {
        string preview = hex ? BitConverter.ToString(data).Replace('-', ' ') : System.Text.Encoding.ASCII.GetString(data);
        var records = log?.Drain();
        lock (_blocks)
        {
            if (_blocks.Count == Limit) _blocks.Dequeue();
            _blocks.Enqueue(preview);
            _parserDropped = log?.DroppedCount ?? 0;
            if (records == null) return;
            foreach (var record in records)
            {
                if (_records.Last is { } last && last.Value.CanMerge(record))
                    last.Value = last.Value.Merge(record);
                else
                {
                    AddRecord(record);
                }
            }
        }
    }

    public void IncompleteFrame(long segment, long bytes)
    {
        var now = DateTime.Now;
        lock (_blocks) AddRecord(new(ParseOutcome.Rejected, now, now, 1, bytes,
            $"第 {segment} 段结束，残帧 {bytes} 字节", null));
    }

    private void AddRecord(ParseRecord record)
    {
        if (_records.Count == Limit) { _records.RemoveFirst(); _dropped++; }
        _records.AddLast(record);
    }

    public AcquisitionDiagnostics Drain()
    {
        lock (_blocks)
        {
            var result = new AcquisitionDiagnostics(_blocks.ToArray(), _records.ToArray(), _dropped + _parserDropped);
            _blocks.Clear();
            _records.Clear();
            return result;
        }
    }
}
