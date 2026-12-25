namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>
/// 对时间敏感的用例：等其他用例并行跑完后逐个运行。Windows PowerShell 首次启动要从磁盘读入大量文件，
/// 与几十个写 SQLite 的用例同时进行时，实测要 16~33 秒才执行到脚本第一行（只用 0.9 秒 CPU），单独运行不到 1 秒；
/// 在那种负载下，等待上限量到的是磁盘排队，不是被测行为。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ExclusiveTests
{
    public const string Name = "独占运行";
}
