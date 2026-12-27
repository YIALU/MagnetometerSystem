using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>给用户看的数据库错误说明。</summary>
public static class DatabaseErrorText
{
    private const string Busy = "数据库正被其他程序占用，请稍后重试。";

    /// <summary>
    /// 数据库被占用时换成中文说明，并把原始错误写入日志；其他错误保留原始信息，方便排查。
    /// </summary>
    public static string Describe(Exception error)
    {
        if (IsBusy(error)) Trace.TraceWarning($"数据库被占用，操作没有完成: {error}");
        return Text(error);
    }

    public static bool IsBusy(Exception error) => error is SqliteException sqlite && SqliteStorageService.IsBusy(sqlite);

    /// <summary>失败的根本原因是数据库被占用时返回那个错误（可能包在“尚未全部保存”等错误里面），否则为 null。</summary>
    public static Exception? FindBusy(Exception? error)
    {
        while (error != null && !IsBusy(error)) error = error.InnerException;
        return error;
    }

    /// <summary>与 <see cref="Describe"/> 相同但不写日志，用于调用方已记录原始错误的地方。</summary>
    internal static string Text(Exception error)
    {
        if (IsBusy(error)) return Busy;
        return error is SqliteException { SqliteErrorCode: 13 }
            ? $"数据库空间不足，请不要关闭软件，腾出空间后点“重试写入”。{error.Message}"
            : error.Message;
    }
}
