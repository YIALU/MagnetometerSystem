using System.IO;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views.Dialogs;
using MagnetometerSystem.Core.Models;

namespace MagnetometerSystem.App.Tests;

public partial class ShutdownUpdateTests
{
    [Theory]
    [InlineData(",", ",", true)]
    [InlineData(" \t", @" \t", false)]
    [InlineData(@"\t", @"\\t", false)]
    public Task OfflineAsciiEditsUseActiveMappingsAndRoundTripDelimiter(string delimiter, string shown, bool oldSegments)
        => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true);
        var vm = fixture.Main.ConnectionVM;
        await vm.ConnectCommand.ExecuteAsync(null);
        fixture.Connection.Feed($"100{delimiter}2{delimiter}3\r\n");
        await vm.StopAcquisitionAsync();
        var model = new OfflineRestoreViewModel();
        await model.OpenAsync(vm.RawOpenLocation);
        var config = ProtocolConfig.CreateDefaultAsciiTriaxial();
        if (oldSegments) config.Segments = ProtocolConfig.CreateCct5Gradiometer().Segments;
        config.AsciiDelimiter = delimiter;
        model.ProtocolJson = config.ToJson();
        Assert.Equal(3, model.Fields.Count);
        Assert.Equal(shown, model.Delimiter);
        model.Fields[0].Scale = "0.1";
        await model.RestoreCommand.ExecuteAsync(null);
        Assert.Equal([10d, 2, 3], Assert.Single(model.Result!.Rows).Values);
        Assert.Equal(delimiter, ProtocolConfig.FromJson(model.Result.ProtocolJson)!.AsciiDelimiter);
    });

    [Fact]
    public Task RestoreWindowIsIndependentOfTheLiveProtocolAndDeletedSession() => WpfTestHost.RunAsync(async () =>
    {
        await using var fixture = await Fixture.CreateAsync(raw: true);
        var vm = fixture.Main.ConnectionVM;
        await vm.ConnectCommand.ExecuteAsync(null);
        fixture.Connection.Feed("00100.00,2,3\r\n100,,3\r\n");
        await vm.StopAcquisitionAsync();
        var session = Assert.Single(await fixture.Storage.GetSessionsAsync());
        var raw = vm.RawOpenLocation;
        var snapshot = File.ReadAllBytes(Path.Combine(raw, "protocol.json"));
        await fixture.Storage.DeleteSessionAsync(session.Id);

        var model = new OfflineRestoreViewModel();
        var window = new OfflineRestoreWindow(model);
        try
        {
            await model.OpenAsync(raw, session.Id);
            Assert.Equal(1, model.Result!.Valid);
            Assert.Equal(1, model.Result.Rejected);
            var config = ProtocolConfig.FromJson(model.ProtocolJson)!;
            config.FieldMappings[0].Scale = 0.1;
            model.ProtocolJson = config.ToJson();
            Assert.Null(model.Result);
            await model.RestoreCommand.ExecuteAsync(null);
            Assert.Equal(10, Assert.Single(model.Result!.Rows).Values[0]);
            Assert.Equal(snapshot, File.ReadAllBytes(Path.Combine(raw, "protocol.json")));
            Assert.Empty(await fixture.Storage.GetSessionsAsync());
            File.AppendAllText(Path.Combine(raw, "rx-0001.bin"), "4,5,6\n");
            await model.RestoreCommand.ExecuteAsync(null);
            Assert.Null(model.Result);
            Assert.Null(model.Report);
            Assert.Empty(model.Summary);
            Assert.Empty(model.Readings);
            Assert.Empty(model.Original);
            Assert.Empty(model.Hex);
            Assert.False(model.CanExport);
            Assert.Contains("已变化", model.Status);
            await model.OpenAsync(raw, Guid.NewGuid().ToString());
            Assert.Null(model.Result);
            Assert.Contains("编号", model.Status);
        }
        finally { window.Close(); }
    });
}
