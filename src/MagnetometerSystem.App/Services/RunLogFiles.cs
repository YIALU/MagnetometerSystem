using System.IO;
using System.Text;
using Serilog.Sinks.File;

namespace MagnetometerSystem.App.Services;

/// <summary>按打开顺序记下本次运行写过的日志文件。文件日期来自电脑时钟，调过时钟后不能据此判断。</summary>
internal sealed class RunLogFiles : FileLifecycleHooks
{
    private readonly List<string> _paths = [];

    public IReadOnlyList<string> Paths { get { lock (_paths) return _paths.ToArray(); } }

    public override Stream OnFileOpened(string path, Stream underlyingStream, Encoding encoding)
    {
        lock (_paths)
        {
            _paths.Remove(path);
            _paths.Add(path);
        }
        return underlyingStream;
    }
}
