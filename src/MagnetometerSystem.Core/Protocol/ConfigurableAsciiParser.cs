using System.Globalization;
using System.Text;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.Core.Protocol;

public class ConfigurableAsciiParser : IDataParser, IParserDiagnostics
{
    /// <summary>单行正文的上限；行尾不算在内，因此用 LF、CR 还是 CRLF 结束没有区别。</summary>
    private const int MaxLineLength = 131072;
    /// <summary>调用方一直不取数时，未处理数据的上限；正常每次收包后都会取尽，只剩不足一行。</summary>
    private const int MaxPendingBytes = 32 * MaxLineLength;
    // 留出一次 TCP 读取（16 KiB）的余量：最长的行跨块时也不必扩容。
    private readonly ParserBuffer _ringBuffer = new(MaxLineLength + 16 * 1024);
    private readonly byte _lineEnd;
    /// <summary>当前行已因超长（或缓冲溢出）丢弃开头：直到行尾的剩余字节都属于它，不能当成新的一行。</summary>
    private bool _discardingLine;
    /// <summary>缓冲区开头紧跟在行尾字节之后。按 CR 分行时，此处的 LF 才是 CRLF 的另一半。</summary>
    private bool _afterLineEnd;
    private readonly ProtocolConfig _config;
    private readonly AcquisitionClock _clock;
    private int _remainingHeaderLines;
    public long RejectedFrameCount { get; private set; }
    public string? LastError { get; private set; }
    public ParseRecordLog Records { get; } = new();

    public ConfigurableAsciiParser(ProtocolConfig config, AcquisitionClock? clock = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = ProtocolConfig.FromJson(config.ToJson())!;
        _config.Validate();
        _clock = clock ?? new AcquisitionClock();
        // CRLF 配置兼容只发送 LF 的旧设备；CR 单独分帧也可显式配置。
        _lineEnd = _config.AsciiLineEnding == "\r" ? (byte)'\r' : (byte)'\n';
        Reset();
    }

    public long ConsumedBytes => _ringBuffer.ConsumedBytes;
    public int ParsedFrameLength { get; private set; }
    private bool HasPairedLf => _lineEnd == '\r' && _afterLineEnd && _ringBuffer.Count > 0 && _ringBuffer.Peek(0) == '\n';
    public long IncompleteFrameOffset => ConsumedBytes + (HasPairedLf ? 1 : 0);

    public void Feed(byte[] data, int offset, int count) => Feed(data, offset, count, _clock.UtcNow);

    public void Feed(byte[] data, int offset, int count, DateTime receivedAtUtc)
    {
        // 只在调用方不取数时才会到达上限：丢弃旧数据，内存占用不超过上限加一次收包。
        if (_ringBuffer.Count > MaxPendingBytes)
        {
            _afterLineEnd = _ringBuffer.Peek(_ringBuffer.Count - 1) == _lineEnd;
            _discardingLine = !_afterLineEnd;
            _remainingHeaderLines = 0;
            Records.Skipped(_ringBuffer.Count, "接收缓冲区溢出，丢弃未处理的数据", offset: ConsumedBytes);
            _ringBuffer.Skip(_ringBuffer.Count);
            Reject("接收缓冲区溢出，已丢弃未处理的数据");
        }
        _ringBuffer.Append(data, offset, count, receivedAtUtc);
    }

    public bool TryParse(out MagnetometerReading? reading)
    {
        reading = null;
        while (true)
        {
            int end = _ringBuffer.IndexOf(_lineEnd);
            if (_discardingLine)
            {
                int rest = end < 0 ? _ringBuffer.Count : end + 1;
                Records.Skipped(rest, "超长行的剩余部分，丢弃", offset: ConsumedBytes);
                _ringBuffer.Skip(rest);
                if (end < 0) return false;
                _discardingLine = false;
                _afterLineEnd = true;
                continue;
            }
            // 行尾未到时按已收到的长度判断，与整行一次收到时的结论相同，因此结果不受拆块方式影响。
            if (BodyLength(end) > MaxLineLength)
            {
                RejectOversizedLine(end);
                continue;
            }
            if (end < 0) return false;
            var bytes = _ringBuffer.ReadBytes(end + 1);
            _afterLineEnd = true;
            var line = Encoding.ASCII.GetString(bytes).Trim('\r', '\n', ' ');
            if (_remainingHeaderLines > 0) { _remainingHeaderLines--; Records.Skipped(bytes.Length, "跳过表头行", offset: ConsumedBytes - bytes.Length); continue; }
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#') || line.StartsWith("//")) { Records.Skipped(bytes.Length, "跳过空行 / 注释行", offset: ConsumedBytes - bytes.Length); continue; }
            var parts = SplitColumns(line);
            var values = new double[_config.FieldMappings.Count > 0 ? _config.FieldMappings.Count : parts.Length];
            string? problem = values.Length > 0 ? null : "没有可解析的字段";
            if (_config.FieldMappings.Count > 0)
            {
                foreach (var field in _config.FieldMappings)
                {
                    if (field.ByteOffset >= parts.Length) { problem = $"缺少列号 {field.ByteOffset}（本行只有 {parts.Length} 列，列号从 0 开始）"; break; }
                    if (string.IsNullOrWhiteSpace(parts[field.ByteOffset])) { problem = $"列号 {field.ByteOffset} 为空（列号从 0 开始）"; break; }
                    if (!TryValue(parts[field.ByteOffset], out var raw)) { problem = $"列号 {field.ByteOffset} 的“{Clip(parts[field.ByteOffset])}”不是有限数值"; break; }
                    var value = raw * field.Scale + field.Offset;
                    if (!double.IsFinite(value)) { problem = $"通道 {field.ChannelIndex} 缩放后不是有限数值"; break; }
                    values[field.ChannelIndex] = value;
                }
            }
            else
            {
                for (int i = 0; i < parts.Length && problem == null; i++)
                    if (!TryValue(parts[i], out values[i])) problem = $"列号 {i} 的“{Clip(parts[i])}”不是有限数值";
            }
            if (problem != null)
            {
                Reject($"ASCII 报文{problem}，整帧已丢弃");
                Records.Rejected(bytes.Length, problem, bytes, hex: false, offset: ConsumedBytes - bytes.Length);
                continue;
            }
            ParsedFrameLength = bytes.Length;
            Records.Accepted(ParsedFrameLength, values.Length, bytes, hex: false);
            reading = new MagnetometerReading { Timestamp = _ringBuffer.NextReadingTime(), ChannelValues = values };
            return true;
        }
    }

    /// <summary>
    /// 当前行已收到的正文长度，<paramref name="end"/> 为行尾位置，未到时为负。CRLF 的另一个字节不算正文：
    /// 按 LF 分行时是末尾的 CR（LF 可能在下一包，此时末尾的 CR 也先不计），按 CR 分行时是紧跟在上一行行尾 CR 之后的 LF。
    /// </summary>
    private int BodyLength(int end)
    {
        int length = end < 0 ? _ringBuffer.Count : end;
        if (length == 0) return 0;
        bool paired = _lineEnd == '\n' ? _ringBuffer.Peek(length - 1) == '\r' : HasPairedLf;
        return paired ? length - 1 : length;
    }

    /// <summary>
    /// 按列号映射（固定列）时，Tab 和逗号之间的空字段必须占位，否则后面的列会左移到错误的通道。
    /// 空格对齐的输出没有空字段可言，连续空白仍算一个分隔；分隔符留空时只有逗号能表示空列。
    /// </summary>
    private string[] SplitColumns(string line)
    {
        var delimiter = _config.AsciiDelimiter;
        bool fixedColumns = _config.FieldMappings.Count > 0;
        if (string.IsNullOrEmpty(delimiter))
            return fixedColumns && line.Contains(',')
                ? SplitCommaAndWhitespace(line)
                : line.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (delimiter.All(char.IsWhiteSpace) && !(fixedColumns && delimiter == "\t"))
            return line.Split(delimiter.ToCharArray(), StringSplitOptions.RemoveEmptyEntries);
        return line.Split(delimiter, StringSplitOptions.None);
    }

    private static string[] SplitCommaAndWhitespace(string line)
    {
        var columns = new List<string>();
        foreach (var cell in line.Split(','))
        {
            var tokens = cell.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) columns.Add("");
            else columns.AddRange(tokens);
        }
        return columns.ToArray();
    }

    private static bool TryValue(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    private void Reject(string message) { RejectedFrameCount++; LastError = message; }

    /// <summary>超长行只计一次异常；行尾未到时先丢弃已收到的部分，其余部分到达后继续丢弃。</summary>
    private void RejectOversizedLine(int end)
    {
        if (_remainingHeaderLines > 0) _remainingHeaderLines--;
        int length = end < 0 ? _ringBuffer.Count : end + 1;
        var preview = new byte[256];
        for (int i = 0; i < preview.Length; i++) preview[i] = _ringBuffer.Peek(i);
        var problem = $"单行超过 {MaxLineLength} 字节";
        Reject($"ASCII 报文{problem}，整行已丢弃");
        Records.Rejected(length, problem, preview, hex: false, offset: ConsumedBytes);
        _ringBuffer.Skip(length);
        _discardingLine = end < 0;
        _afterLineEnd = !_discardingLine;
    }
    private static string Clip(string text) => text.Length <= 16 ? text : text[..16] + "…";
    public void Reset()
    {
        _ringBuffer.Reset();
        _discardingLine = false;
        _afterLineEnd = false;
        _remainingHeaderLines = Math.Max(_config.AsciiSkipLines, _config.AsciiHasHeader ? 1 : 0);
    }
}
