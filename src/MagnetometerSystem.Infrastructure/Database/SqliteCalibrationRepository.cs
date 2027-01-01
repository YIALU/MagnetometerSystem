using System.Globalization;
using System.Text.Json;
using Dapper;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.Infrastructure.Database;

/// <summary>
/// 基于 SQLite + Dapper 的校正/校准配置持久化仓库实现
/// </summary>
public class SqliteCalibrationRepository : ICalibrationRepository
{
    private readonly DatabaseInitializer _dbInit;

    public SqliteCalibrationRepository(DatabaseInitializer dbInit)
    {
        _dbInit = dbInit;
    }

    /// <summary>与其他设置一样参加短写入轮次：数据库正忙时等到写入为止，仍写不进去才报原始错误。</summary>
    private Task WriteAsync(string sql, object row) =>
        _dbInit.WriteTurns.WriteShortAsync((conn, tx) => conn.ExecuteAsync(sql, row, tx));

    // === 正交度配置 ===

    public async Task SaveOrthogonalityProfileAsync(OrthogonalityParams profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        const string sql = """
            INSERT OR REPLACE INTO orthogonality_profiles
            (id, name, sensor_serial, created_at, unit, joint_json, fitted_probe,
             offset_x, offset_y, offset_z,
             m00, m01, m02, m10, m11, m12, m20, m21, m22,
             residual_mean, residual_std, sample_count, notes)
            VALUES
            (@Id, @Name, @SensorSerial, @CreatedAt, @Unit, @JointJson, @FittedProbe,
             @OffsetX, @OffsetY, @OffsetZ,
             @M00, @M01, @M02, @M10, @M11, @M12, @M20, @M21, @M22,
             @ResidualMean, @ResidualStd, @SampleCount, @Notes)
            """;

        var row = new
        {
            profile.Id,
            profile.Name,
            profile.SensorSerial,
            CreatedAt = profile.CreatedAt.ToString("O"),
            Unit = OrthogonalityParams.CanonicalUnit(profile.Unit),
            FittedProbe = profile.Probe?.ToString(),
            JointJson = profile.Joint == null ? null : JsonSerializer.Serialize(profile.Joint),
            OffsetX = profile.Offset[0],
            OffsetY = profile.Offset[1],
            OffsetZ = profile.Offset[2],
            M00 = profile.CompensationMatrix[0],
            M01 = profile.CompensationMatrix[1],
            M02 = profile.CompensationMatrix[2],
            M10 = profile.CompensationMatrix[3],
            M11 = profile.CompensationMatrix[4],
            M12 = profile.CompensationMatrix[5],
            M20 = profile.CompensationMatrix[6],
            M21 = profile.CompensationMatrix[7],
            M22 = profile.CompensationMatrix[8],
            profile.ResidualMean,
            profile.ResidualStd,
            profile.SampleCount,
            profile.Notes
        };

        await _dbInit.WriteTurns.WriteShortAsync(async (conn, tx) =>
        {
            // 与写入共用一个事务。即使旧窗口仍持有完好副本，也不能覆盖后来损坏的联合记录。
            const string existingSql = "SELECT * FROM orthogonality_profiles WHERE id = @Id AND joint_json IS NOT NULL";
            var existing = await conn.QueryFirstOrDefaultAsync(existingSql, new { row.Id }, tx);
            if (existing != null)
            {
                MapToOrthogonalityParams((object)existing);
                if (row.JointJson == null)
                    throw new InvalidDataException("不能将已保存的联合配置覆盖为独立配置。");
            }
            return await conn.ExecuteAsync(sql, row, tx);
        });
    }

    public async Task<IReadOnlyList<OrthogonalityParams>> GetOrthogonalityProfilesAsync(
        string? sensorSerial = null)
    {
        var sql = "SELECT * FROM orthogonality_profiles";
        if (sensorSerial != null)
            sql += " WHERE sensor_serial = @SensorSerial";
        sql += " ORDER BY created_at DESC";

        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);

        var rows = await conn.QueryAsync(sql, new { SensorSerial = sensorSerial });
        return rows.Select(MapListedProfile).OrderByDescending(p => p.CreatedAt.ToUniversalTime()).ToList().AsReadOnly();
    }

    public async Task<OrthogonalityParams?> GetOrthogonalityProfileAsync(string id)
    {
        const string sql = "SELECT * FROM orthogonality_profiles WHERE id = @Id";

        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);

        var row = await conn.QueryFirstOrDefaultAsync(sql, new { Id = id });
        return row != null ? MapToOrthogonalityParams(row) : null;
    }

    public async Task DeleteOrthogonalityProfileAsync(string id)
    {
        const string sql = "DELETE FROM orthogonality_profiles WHERE id = @Id";

        await WriteAsync(sql, new { Id = id });
    }

    // === 通用校准配置 ===

    public async Task SaveCalibrationProfileAsync(CalibrationParams profile)
    {
        const string sql = """
            INSERT OR REPLACE INTO calibration_profiles
            (id, name, sensor_type, sensor_serial, created_at,
             offset_values, gain_values, notes)
            VALUES
            (@Id, @Name, @SensorType, @SensorSerial, @CreatedAt,
             @OffsetValues, @GainValues, @Notes)
            """;

        await WriteAsync(sql, new
        {
            profile.Id,
            profile.Name,
            SensorType = profile.SensorType.ToString(),
            profile.SensorSerial,
            CreatedAt = profile.CreatedAt.ToString("O"),
            OffsetValues = JsonSerializer.Serialize(profile.OffsetValues),
            GainValues = JsonSerializer.Serialize(profile.GainValues),
            profile.Notes
        });
    }

    public async Task<IReadOnlyList<CalibrationParams>> GetCalibrationProfilesAsync(
        SensorType? sensorType = null)
    {
        var sql = "SELECT * FROM calibration_profiles";
        if (sensorType != null)
            sql += " WHERE sensor_type = @SensorType";
        sql += " ORDER BY created_at DESC";

        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);

        var rows = await conn.QueryAsync(sql,
            new { SensorType = sensorType?.ToString() });
        return rows.Select(MapToCalibrationParams).OrderByDescending(p => p.CreatedAt.ToUniversalTime()).ToList().AsReadOnly();
    }

    public async Task DeleteCalibrationProfileAsync(string id)
    {
        const string sql = "DELETE FROM calibration_profiles WHERE id = @Id";

        await WriteAsync(sql, new { Id = id });
    }

    // === 私有映射方法 ===

    // 列表只隔离单条联合配置的解析、校验错误。数据库查询失败仍交给调用方报告。
    private static OrthogonalityParams MapListedProfile(dynamic row)
    {
        try { return MapToOrthogonalityParams((object)row); }
        catch (InvalidDataException ex)
        {
            return new OrthogonalityParams
            {
                Id = (string)row.id,
                Name = (string)row.name,
                SensorSerial = row.sensor_serial as string,
                CreatedAt = DateTime.Parse((string)row.created_at, null, DateTimeStyles.RoundtripKind),
                Unit = row.unit as string ?? "",
                Offset = [], CompensationMatrix = [],
                LoadError = $"联合配置损坏，不能应用或导出。{ex.Message}"
            };
        }
    }

    private static OrthogonalityParams MapToOrthogonalityParams(dynamic row)
    {
        var profile = new OrthogonalityParams
        {
            Id = (string)row.id,
            Name = (string)row.name,
            SensorSerial = row.sensor_serial as string,
            CreatedAt = DateTime.Parse((string)row.created_at, null, DateTimeStyles.RoundtripKind),
            Unit = row.unit as string ?? "",
            Probe = (object?)row.fitted_probe switch
            {
                null => null,
                nameof(FittedProbe.Single) => FittedProbe.Single,
                nameof(FittedProbe.Probe1) => FittedProbe.Probe1,
                nameof(FittedProbe.Probe2) => FittedProbe.Probe2,
                _ => FittedProbe.Manual
            },
            Offset = [(double)row.offset_x, (double)row.offset_y, (double)row.offset_z],
            CompensationMatrix =
            [
                (double)row.m00, (double)row.m01, (double)row.m02,
                (double)row.m10, (double)row.m11, (double)row.m12,
                (double)row.m20, (double)row.m21, (double)row.m22
            ],
            ResidualMean = row.residual_mean as double?,
            ResidualStd = row.residual_std as double?,
            SampleCount = (int?)(row.sample_count as long?),
            Notes = row.notes as string
        };
        try
        {
            profile.Joint = ReadJoint((object?)row.joint_json);
            if (profile.Joint != null) profile.Validate();
            return profile;
        }
        // JsonElement.GetString 遇到不完整的 UTF-16 转义会抛 InvalidOperationException。
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("联合参数 JSON 格式或字段无效。", ex);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    private static JointAlignment? ReadJoint(object? value)
    {
        if (value == null) return null;
        if (value is not string json) throw new InvalidDataException("联合参数记录格式无效。");
        // 单组参数为旧配置保留了默认零偏移和单位矩阵。缺字段的联合配置不能借用这些默认值。
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(nameof(JointAlignment.Second), out var second)
            || second.ValueKind != JsonValueKind.Object
            || !second.TryGetProperty(nameof(OrthogonalityParams.Offset), out _)
            || !second.TryGetProperty(nameof(OrthogonalityParams.CompensationMatrix), out _)
            || !second.TryGetProperty(nameof(OrthogonalityParams.Id), out var id)
            || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))
            throw new InvalidDataException("联合配置缺少探头 2 的参数，请重新拟合。");
        return root.Deserialize<JointAlignment>() ?? throw new InvalidDataException("联合正交度参数缺失。");
    }

    private static CalibrationParams MapToCalibrationParams(dynamic row)
    {
        return new CalibrationParams
        {
            Id = (string)row.id,
            Name = (string)row.name,
            SensorType = Enum.Parse<SensorType>((string)row.sensor_type),
            SensorSerial = row.sensor_serial as string,
            CreatedAt = DateTime.Parse((string)row.created_at, null, DateTimeStyles.RoundtripKind),
            OffsetValues = JsonSerializer.Deserialize<double[]>((string)row.offset_values) ?? [],
            GainValues = JsonSerializer.Deserialize<double[]>((string)row.gain_values) ?? [],
            Notes = row.notes as string
        };
    }

    // === 正交度校准记录 ===

    public async Task<int> SaveOrthogonalityCalibrationAsync(OrthogonalityCalibrationRecord record)
    {
        const string sql = """
            INSERT INTO orthogonality_calibrations
            (device_id, session_id, matrix_json, created_at, operator, notes)
            VALUES (@DeviceId, @SessionId, @MatrixJson, @CreatedAt, @Operator, @Notes);
            SELECT last_insert_rowid();
            """;

        var row = new
        {
            record.DeviceId,
            record.SessionId,
            record.MatrixJson,
            CreatedAt = record.CreatedAt.ToString("O"),
            record.Operator,
            record.Notes
        };
        return await _dbInit.WriteTurns.WriteShortAsync((conn, tx) => conn.ExecuteScalarAsync<int>(sql, row, tx));
    }

    public async Task<List<OrthogonalityCalibrationRecord>> GetOrthogonalityHistoryAsync(string deviceId)
    {
        const string sql = """
            SELECT * FROM orthogonality_calibrations
            WHERE device_id = @DeviceId
            ORDER BY created_at DESC
            """;

        using var conn = SqliteConnections.Open(_dbInit.ConnectionString);

        var rows = await conn.QueryAsync(sql, new { DeviceId = deviceId });
        return rows.Select(MapToOrthogonalityRecord).OrderByDescending(r => r.CreatedAt.ToUniversalTime()).ToList();
    }

    private static OrthogonalityCalibrationRecord MapToOrthogonalityRecord(dynamic row)
    {
        return new OrthogonalityCalibrationRecord
        {
            Id = (int)(long)row.id,
            DeviceId = (string)row.device_id,
            SessionId = (string)row.session_id,
            MatrixJson = (string)row.matrix_json,
            CreatedAt = DateTime.Parse((string)row.created_at, null, DateTimeStyles.RoundtripKind),
            Operator = row.@operator as string,
            Notes = row.notes as string
        };
    }
}
