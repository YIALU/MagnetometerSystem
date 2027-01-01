using System.Globalization;
using System.Text.Json;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using Microsoft.Data.Sqlite;

namespace MagnetometerSystem.Infrastructure.Tests;

public sealed class JointCorrectionPersistenceTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"joint-tests-{Guid.NewGuid():N}");
    private string DbPath => Path.Combine(_directory, "temporary.db");
    private DatabaseInitializer _db = null!;

    public async Task InitializeAsync()
    {
        _db = new DatabaseInitializer(DbPath);
        await _db.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        TestPools.Clear(DbPath);
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }

    private static CalibrationSamples Synthetic()
    {
        var samples = new CalibrationSamples([], [], "uT", 6, 1, ManualPoints: true);
        for (int i = 0; i < 48; i++)
        {
            var z = 1 - 2 * (i + .5) / 48;
            var angle = i * Math.PI * (3 - Math.Sqrt(5));
            var x = Math.Sqrt(1 - z * z) * Math.Cos(angle);
            var y = Math.Sqrt(1 - z * z) * Math.Sin(angle);
            samples.First.Add([51 * x + 1, 49 * y - 2, 50 * z + 3]);
            samples.Second.Add([50 * y - 2, -51 * x + 1, 49 * z - 1]);
        }
        return samples;
    }

    [Fact]
    public async Task FitAndReopenOneProfile_YieldsIdenticalDisplayBatchAndCsv()
    {
        var samples = Synthetic();
        var result = DualProbeCalculator.Calculate(samples, 50);
        Assert.True(result.BatchPassed, result.ErrorMessage);
        var profile = result.First.Parameters;
        profile.Joint = result.Alignment;
        profile.Name = "paired";
        await new SqliteCalibrationRepository(_db).SaveOrthogonalityProfileAsync(profile);
        var snapshot = new OrthogonalityCorrectionSnapshot(profile, null, [3, 5, 2], [6, 1, 4]);
        TestPools.Clear(DbPath);

        var reopened = new DatabaseInitializer(DbPath);
        await reopened.InitializeAsync();
        var repository = new SqliteCalibrationRepository(reopened);
        var loaded = Assert.Single(await repository.GetOrthogonalityProfilesAsync());
        var byId = await repository.GetOrthogonalityProfileAsync(loaded.Id);
        Assert.NotNull(byId?.Joint);
        Assert.Equal(profile.Joint!.Rotation, byId.Joint.Rotation);
        Assert.Equal(profile.Joint.Translation, byId.Joint.Translation);
        Assert.Equal(profile.Joint.Second.Offset, byId.Joint.Second.Offset);
        Assert.Equal(profile.Joint.Second.CompensationMatrix, byId.Joint.Second.CompensationMatrix);
        Assert.Equal(50, byId.Joint.ReferenceField);
        var exported = JsonSerializer.Deserialize<OrthogonalityParams>(OrthogonalityProfileExporter.BuildJson(loaded))!;
        var restored = new OrthogonalityCorrectionSnapshot(exported, null, [3, 5, 2], [6, 1, 4]);
        Assert.Equal(snapshot.VersionId, restored.VersionId);
        var csv = OrthogonalityProfileExporter.BuildCsv(loaded).Split(Environment.NewLine);
        var headers = csv[0].Split(',');
        var values = csv[1].Split(',');
        Assert.Equal(headers.Length, values.Length);
        double Field(string key) => double.Parse(values[Array.IndexOf(headers, key)], CultureInfo.InvariantCulture);
        Assert.Equal(50, Field("reference_field"));
        Assert.Equal(byId.Joint.Rotation[1], Field("r01"));
        Assert.Equal(byId.Joint.Translation[2], Field("tz"));
        Assert.Equal(byId.Joint.Second.CompensationMatrix[4], Field("probe2_m11"));

        using var storage = new SqliteStorageService(reopened, new DataBus());
        string[] units = ["°C", "uT", "uT", "uT", "uT", "uT", "uT"];
        var id = await storage.StartSessionAsync("synthetic", new SensorConfig
        {
            Type = SensorType.Generic, ChannelCountOverride = 7,
            ChannelNamesOverride = ["Temp", "Y2", "Z1", "X1", "Z2", "Y1", "X2"],
            ChannelUnitsOverride = units
        }, new ConnectionConfig());
        var a = samples.First[10];
        var b = samples.Second[10];
        double[] raw = [25, b[1], a[2], a[0], b[2], a[1], b[0]];
        await storage.SaveReadingsAsync([new MagnetometerReading
        {
            SessionId = id, Timestamp = DateTime.UtcNow, ChannelValues = raw.ToArray()
        }]);
        await storage.EndSessionAsync(id);
        var stored = Assert.Single(await storage.GetReadingsAsync(id));
        var corrector = new OrthogonalityCorrector();
        var live = new AcquisitionDisplay(correct: true, first: loaded, firstChannels: "3,5,2", secondChannels: "6,1,4")
            .Apply(corrector, stored, units);
        var output = live.ChannelValues;
        Assert.Equal(25, output[0]);
        Assert.Equal(output[3], output[6], 8);
        Assert.Equal(output[5], output[1], 8);
        Assert.Equal(output[2], output[4], 8);
        Assert.Equal(raw, live.OriginalChannelValues);

        var corrected = await restored.ApplyBatchAsync(corrector, [stored]);
        await storage.SaveCorrectedReadingsAsync(corrected);
        await storage.SaveCorrectedReadingsAsync(corrected);
        Assert.Equal(output, Assert.Single(await storage.GetCorrectedReadingsAsync(id)).CorrectedValues);
        Assert.Equal(raw, Assert.Single(await storage.GetReadingsAsync(id)).ChannelValues);
        var path = Path.Combine(_directory, "both.csv");
        await new CsvExporter(storage).ExportAsync(id, path, new ExportOptions
        {
            Source = ExportDataSource.RawAndCorrected, CorrectionProfileId = snapshot.VersionId
        });
        var line = (await File.ReadAllLinesAsync(path))[1];
        var fields = line.Split(',');
        for (int i = 0; i < raw.Length; i++)
        {
            Assert.Equal(raw[i], double.Parse(fields[2 * i + 1], CultureInfo.InvariantCulture));
            Assert.Equal(output[i], double.Parse(fields[2 * i + 2], CultureInfo.InvariantCulture));
        }
        Assert.EndsWith("\"" + snapshot.VersionId + "\"", line);
    }

    [Fact]
    public async Task MissingSecondMatrixInStorageCannotFallBackToIdentity()
    {
        var repository = new SqliteCalibrationRepository(_db);
        var result = DualProbeCalculator.Calculate(Synthetic());
        Assert.True(result.BatchPassed, result.ErrorMessage);
        var profile = result.First.Parameters;
        profile.Joint = result.Alignment;
        await repository.SaveOrthogonalityProfileAsync(profile);
        using var connection = new SqliteConnection(_db.ConnectionString);
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE orthogonality_profiles SET joint_json = json_remove(joint_json, '$.Second.CompensationMatrix')";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => repository.GetOrthogonalityProfileAsync(profile.Id));
    }

    [Fact]
    public async Task CorruptJointRows_LeaveHealthyProfilesUsableAndNeverBecomeIndependent()
    {
        var repository = new SqliteCalibrationRepository(_db);
        var fit = DualProbeCalculator.Calculate(Synthetic());
        Assert.True(fit.BatchPassed);
        var paired = fit.First.Parameters;
        paired.Joint = fit.Alignment;
        await repository.SaveOrthogonalityProfileAsync(paired);
        var legacy = new OrthogonalityParams { Unit = "nT", Offset = [1, 2, 3] };
        await repository.SaveOrthogonalityProfileAsync(legacy);
        using var connection = new SqliteConnection(_db.ConnectionString);
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        string[] damage = ["'{'", "json_remove(joint_json, '$.Second.Offset')",
            "json_set(joint_json, '$.Rotation[0]', 12)", "json_set(joint_json, '$.MaximumNt', 40)", "x'1234'",
            @"replace(joint_json, json_extract(joint_json, '$.Second.Id'), '\uD800')"];
        for (int i = 0; i < damage.Length; i++)
        {
            var id = $"invalid-{i}";
            await repository.SaveOrthogonalityProfileAsync(new OrthogonalityParams
            {
                Id = id, Name = id, SensorSerial = "B", Unit = paired.Unit, SampleCount = 48, Joint = paired.Joint
            });
            command.CommandText = $"UPDATE orthogonality_profiles SET joint_json = {damage[i]} WHERE id = $id";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var profiles = await repository.GetOrthogonalityProfilesAsync();
        Assert.Equal(damage.Length + 2, profiles.Count);
        Assert.Equal(2, profiles.Count(p => p.LoadError == null));
        Assert.Equal([3d, 3, 3], profiles.Single(p => p.Id == legacy.Id).Apply(4, 5, 6));
        Assert.Equal(paired.Joint!.Rotation, profiles.Single(p => p.Id == paired.Id).Joint!.Rotation);
        var damaged = await repository.GetOrthogonalityProfilesAsync("B");
        Assert.Equal(damage.Length, damaged.Count);
        foreach (var row in damaged)
        {
            Assert.NotNull(row.LoadError);
            Assert.Contains("损坏", row.ProfileDisplayName);
            Assert.Contains(row.Id, row.ProfileDisplayName);
            await Assert.ThrowsAsync<InvalidDataException>(() => repository.GetOrthogonalityProfileAsync(row.Id));
            Assert.Throws<ArgumentException>(() => row.Apply(4, 5, 6));
            Assert.Throws<ArgumentException>(() => row.CopyForCorrection().ValidateUnit("uT"));
            Assert.Throws<ArgumentException>(() => new OrthogonalityCorrectionSnapshot(row, null, [0, 1, 2]));
            Assert.Throws<ArgumentException>(() => OrthogonalityProfileExporter.BuildJson(row));
            Assert.Throws<ArgumentException>(() => OrthogonalityProfileExporter.BuildCsv(row));
            await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveOrthogonalityProfileAsync(row));
        }
    }

    [Fact]
    public async Task DamagedJointCannotBeOverwrittenByAStaleCopyOrAnIndependentProfile()
    {
        var repository = new SqliteCalibrationRepository(_db);
        var fit = DualProbeCalculator.Calculate(Synthetic());
        var paired = fit.First.Parameters;
        paired.Joint = fit.Alignment;
        await repository.SaveOrthogonalityProfileAsync(paired);
        paired.Name = "updated";
        await repository.SaveOrthogonalityProfileAsync(paired);
        var unrelated = new OrthogonalityParams { Id = paired.Id, Unit = "uT" };
        await Assert.ThrowsAsync<InvalidDataException>(() => repository.SaveOrthogonalityProfileAsync(unrelated));
        var existing = Assert.Single(await repository.GetOrthogonalityProfilesAsync());
        Assert.NotNull(existing.Joint);
        Assert.Equal("updated", existing.Name);
        using var connection = new SqliteConnection(_db.ConnectionString);
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE orthogonality_profiles SET joint_json = '{'";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => repository.SaveOrthogonalityProfileAsync(paired));
        await Assert.ThrowsAsync<InvalidDataException>(() => repository.SaveOrthogonalityProfileAsync(unrelated));
        command.CommandText = "SELECT name || joint_json FROM orthogonality_profiles";
        Assert.Equal("updated{", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task IndependentProbeIdentityIsStoredSeparatelyFromItsNameAndUnknownValuesRequireManualMapping()
    {
        var repository = new SqliteCalibrationRepository(_db);
        foreach (var identity in Enum.GetValues<FittedProbe>())
        {
            var profile = new OrthogonalityParams { Unit = "nT", Name = "same", Probe = identity };
            await repository.SaveOrthogonalityProfileAsync(profile);
            var loaded = await new SqliteCalibrationRepository(_db).GetOrthogonalityProfileAsync(profile.Id);
            Assert.Equal(identity, loaded!.Probe);
            Assert.Null(loaded.Joint);
        }
        using var connection = new SqliteConnection(_db.ConnectionString);
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE orthogonality_profiles SET fitted_probe='unknown'";
        await command.ExecuteNonQueryAsync();
        Assert.All(await repository.GetOrthogonalityProfilesAsync(), p => Assert.Equal(FittedProbe.Manual, p.Probe));
    }

    [Fact]
    public async Task OldSchemaMigratesWithoutInventingSecondProbeAndRejectedPairCannotReplaceIt()
    {
        var repository = new SqliteCalibrationRepository(_db);
        var legacy = new OrthogonalityParams { Unit = "nT", Offset = [1, 2, 3] };
        await repository.SaveOrthogonalityProfileAsync(legacy);
        using (var connection = new SqliteConnection(_db.ConnectionString))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE orthogonality_profiles DROP COLUMN joint_json; ALTER TABLE orthogonality_profiles DROP COLUMN fitted_probe;";
            await command.ExecuteNonQueryAsync();
        }
        await _db.InitializeAsync();
        await _db.InitializeAsync();
        var samples = Synthetic();
        samples.Second[3][0] += 500;
        var fit = DualProbeCalculator.Calculate(samples, 50);
        Assert.True(fit.ValidPassed, fit.ErrorMessage);
        Assert.False(fit.BatchPassed);
        var rejected = fit.First.Parameters;
        rejected.Id = legacy.Id;
        rejected.Joint = fit.Alignment;
        await Assert.ThrowsAsync<ArgumentException>(() => repository.SaveOrthogonalityProfileAsync(rejected));
        Assert.Throws<ArgumentException>(() => OrthogonalityProfileExporter.BuildJson(rejected));
        var existing = Assert.Single(await repository.GetOrthogonalityProfilesAsync());
        Assert.Null(existing.Joint);
        Assert.Null(existing.Probe);
        Assert.Equal(legacy.Offset, existing.Offset);
        Assert.DoesNotContain("Joint", OrthogonalityProfileExporter.BuildJson(existing));
    }
}
