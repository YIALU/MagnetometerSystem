using System.Globalization;
using System.Text;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;

namespace MagnetometerSystem.Core.Protocol;

/// <summary>
/// ASCII 行协议解析器
/// 支持格式: 逗号/空格/制表符分隔的数值行，以 \n 或 \r\n 结尾
/// 示例: "12345.67,23456.78,34567.89\r\n"
/// </summary>
public class AsciiLineParser : IDataParser
{
    // 上限与 ConfigurableAsciiParser 相同：单行正文（不含 LF 或 CRLF 行尾），以及调用方一直不取数时未处理的数据。
    private const int MaxLineLength = 131072;
    private const int MaxPendingBytes = 32 * MaxLineLength;
    private readonly ParserBuffer _ringBuffer = new(MaxLineLength + 16 * 1024);
    /// <summary>当前行已因超长（或缓冲溢出）丢弃开头：直到行尾的剩余字节都属于它，不能当成新的一行。</summary>
    private bool _discardingLine;
    private readonly char[] _delimiters;
    private readonly Encoding _encoding;
    private int _expectedChannels;
    private readonly AcquisitionClock _clock;

    /// <summary>
    /// 创建 ASCII 行解析器
    /// </summary>
    /// <param name="expectedChannels">期望的通道数（0 = 自动检测）</param>
    /// <param name="delimiters">字段分隔符，默认为逗号、空格、制表符</param>
    /// <param name="encoding">字符编码，默认 ASCII</param>
    /// <param name="clock">给读数打时间的采集时钟，默认为系统时间</param>
    public AsciiLineParser(int expectedChannels = 0, char[]? delimiters = null, Encoding? encoding = null, AcquisitionClock? clock = null)
    {
        _expectedChannels = expectedChannels;
        _delimiters = delimiters ?? [',', ' ', '\t'];
        _encoding = encoding ?? Encoding.ASCII;
        _clock = clock ?? new AcquisitionClock();
    }

    public long ConsumedBytes => _ringBuffer.ConsumedBytes;

    public void Feed(byte[] data, int offset, int count) => Feed(data, offset, count, _clock.UtcNow);

    public void Feed(byte[] data, int offset, int count, DateTime receivedAtUtc)
    {
        // 只在调用方不取数时才会到达上限；正常每次收包后都会取尽，只剩不足一行。
        if (_ringBuffer.Count > MaxPendingBytes)
        {
            _discardingLine = _ringBuffer.Peek(_ringBuffer.Count - 1) != (byte)'\n';
            _ringBuffer.Skip(_ringBuffer.Count);
        }
        _ringBuffer.Append(data, offset, count, receivedAtUtc);
    }

    public bool TryParse(out MagnetometerReading? reading)
    {
        reading = null;
        // 空行、注释和无效行消费后继续找下一行：返回 false 表示数据不足，不能挡住已收到的行。
        while (true)
        {
            // 查找行尾 \n
            int newlinePos = _ringBuffer.IndexOf((byte)'\n');
            int length = newlinePos < 0 ? _ringBuffer.Count : newlinePos;
            // 末尾的 CR 是 CRLF 的一半，不算正文；LF 可能在下一包。
            int body = length > 0 && _ringBuffer.Peek(length - 1) == '\r' ? length - 1 : length;
            if (_discardingLine || body > MaxLineLength)
            {
                _ringBuffer.Skip(newlinePos < 0 ? length : newlinePos + 1);
                _discardingLine = newlinePos < 0;
                if (newlinePos < 0) return false;
                continue;
            }
            if (newlinePos < 0)
                return false;

            // 读取整行（含 \n）
            var lineBytes = _ringBuffer.ReadBytes(newlinePos + 1);
            var line = _encoding.GetString(lineBytes).Trim('\r', '\n', ' ');

            // 跳过空行和注释行（以 # 或 // 开头）
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#') || line.StartsWith("//"))
                continue;

            if (TryParseLine(line, out reading)) return true;
        }
    }

    private bool TryParseLine(string line, out MagnetometerReading? reading)
    {
        reading = null;

        // 分割字段
        var parts = line.Split(_delimiters, StringSplitOptions.RemoveEmptyEntries);

        // 尝试解析数值
        var values = new List<double>();
        foreach (var part in parts)
        {
            if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
            {
                values.Add(val);
            }
        }

        if (values.Count == 0)
            return false;

        // 自动检测通道数
        if (_expectedChannels == 0)
            _expectedChannels = values.Count;

        // 通道数不匹配时截取或补零
        var channelValues = new double[_expectedChannels];
        for (int i = 0; i < _expectedChannels; i++)
        {
            channelValues[i] = i < values.Count ? values[i] : 0;
        }

        reading = new MagnetometerReading
        {
            Timestamp = _ringBuffer.NextReadingTime(),
            ChannelValues = channelValues,
        };

        return true;
    }

    public void Reset()
    {
        _ringBuffer.Reset();
        _discardingLine = false;
    }
}
