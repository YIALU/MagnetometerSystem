using MagnetometerSystem.Infrastructure.Database;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

/// <summary>
/// 删除或移动测试数据库之前释放连接池占用的文件。各测试类并行运行，只能清理自己的数据库：
/// <see cref="SqliteConnection.ClearAllPools"/> 会释放别的测试刚取出、正在打开的连接（ObjectDisposedException）。
/// </summary>
internal static class TestPools
{
    public static void Clear(params string[] databasePaths)
    {
        foreach (var path in databasePaths)
        {
            // 连接池按连接串区分：正式代码在初始化前后各用一种，测试直接打开时用最后一种。
            var beforeInitialized = new DatabaseInitializer(path).ConnectionString;
            var initialized = new SqliteConnectionStringBuilder(beforeInitialized) { Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
            foreach (var text in new[] { beforeInitialized, initialized, $"Data Source={path}" })
            {
                using var connection = new SqliteConnection(text);
                SqliteConnection.ClearPool(connection);
            }
        }
    }
}
