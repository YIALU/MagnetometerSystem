using MagnetometerSystem.Core.Acquisition;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using Dapper;
using MagnetometerSystem.App.Services;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.App.Views;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Communication;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Core.Services;
using MagnetometerSystem.Infrastructure.Configuration;
using MagnetometerSystem.Infrastructure.Database;
using MagnetometerSystem.Infrastructure.Export;
using MagnetometerSystem.Infrastructure.Update;
using Microsoft.Data.Sqlite;
using AppSettings = MagnetometerSystem.Infrastructure.Configuration.AppSettings;

namespace MagnetometerSystem.App.Tests;

/// <summary>命令目录的读取时机与失败保护、命令参数在写出前的核对，以及连接页分隔符。</summary>
public sealed class CommandPageTests
{
    private const string CatalogKey = "device.commandCatalog";

    [Fact]
    public Task CommandGroupDropdownTextHasTheSameInsetAsEditableDropdownsAndTextBoxes() => WpfTestHost.RunAsync(async () =>
    {
        using var log = new DeviceCommandViewModel(new DataBus(), new MemoryConfig());
        if (log.Groups.Count == 0) log.Groups.Add(new CommandGroup { Name = "基本命令" });
        log.SelectedGroup = log.Groups[0];
        var page = new DeviceCommandView { DataContext = log };
        // 连接页的串口、波特率是可编辑下拉框，各页的文本框与之同样缩进。
        var editable = new ComboBox { IsEditable = true, Text = "COM1", Width = 200 };
        var textBox = new TextBox { Text = "COM1", Width = 200 };
        var panel = new DockPanel();
        var others = new StackPanel { Width = 220 };
        others.Children.Add(editable); others.Children.Add(textBox);
        DockPanel.SetDock(others, Dock.Left);
        panel.Children.Add(others); panel.Children.Add(page);
        var window = new Window { Content = panel, Width = 1500, Height = 860, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            window.UpdateLayout(); await WpfTestHost.PumpAsync(); window.UpdateLayout();
            var group = Descendants<ComboBox>(page).Single(c => c.SelectedItem is CommandGroup);
            var shown = Descendants<TextBlock>(group).Single(t => t.Text == log.SelectedGroup.Name);
            var groupInset = shown.TranslatePoint(new Point(), group).X;
            var editor = (TextBox)editable.Template.FindName("PART_EditableTextBox", editable);
            var editableInset = editor.TranslatePoint(editor.GetRectFromCharacterIndex(0).TopLeft, editable).X;
            var textBoxInset = textBox.GetRectFromCharacterIndex(0).X;
            Assert.Equal(textBoxInset, editableInset, 1);
            Assert.Equal(editableInset, groupInset, 1);
        }
        finally { window.Close(); }
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    // ---- 03 命令目录 ----

    [Fact]
    public Task MigratedCustomGroupSurvivesFirstAddSaveAndRestart() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());

        // 与正式启动相同：先建界面，再初始化（迁移）数据库，最后标记就绪。
        await using (var app = await files.StartAsync())
        {
            Assert.Contains(app.Commands.Groups, g => g.Name == "Custom");
            await app.Commands.AddUserGroupAsync("New");
        }
        await using (var app = await files.StartAsync())
        {
            Assert.Equal(["Custom", "New"], app.Commands.Groups.Select(g => g.Name));
            Assert.Equal("PING", Assert.Single(app.Commands.Groups[0].Commands).Template);
        }
    });

    [Fact]
    public Task NoSavedCatalogUsesDefaultsAndAllowsEditing() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await using (var app = await files.StartAsync())
        {
            Assert.True(app.Commands.IsCatalogLoaded);
            Assert.Null(app.Commands.CatalogNotice);
            await app.Commands.AddUserGroupAsync("New");
        }
        await using (var app = await files.StartAsync())
            Assert.Equal(["基本命令", "采集控制", "New"], app.Commands.Groups.Select(g => g.Name));
    });

    [Fact]
    public Task ReadFailureBlocksSavingUntilReloadSucceeds() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync(failReads: true);
        var vm = app.Commands;
        var saved = await files.ReadRawCatalogAsync();

        Assert.False(vm.IsCatalogLoaded);
        Assert.Contains("读取", vm.CatalogNotice);
        Assert.False(vm.AddGroupCommand.CanExecute(null));
        Assert.False(vm.ImportCatalogCommand.CanExecute(null));
        Assert.False(vm.ExportCatalogCommand.CanExecute(null));
        Assert.DoesNotContain(vm.Groups, g => g.Name == "基本命令");
        await vm.AddUserGroupAsync("New"); // 绕过按钮也不能写
        Assert.Equal(saved, await files.ReadRawCatalogAsync());
        Assert.DoesNotContain(vm.Groups, g => g.Name == "New");

        // 再次失败仍然禁止；恢复读取后原目录还在，才允许新增。
        await vm.EnsureCatalogLoadedCommand.ExecuteAsync(null);
        Assert.False(vm.IsCatalogLoaded);
        app.Config.FailReads = false;
        await vm.EnsureCatalogLoadedCommand.ExecuteAsync(null);
        Assert.True(vm.IsCatalogLoaded);
        Assert.Null(vm.CatalogNotice);
        Assert.True(vm.AddGroupCommand.CanExecute(null));
        await vm.AddUserGroupAsync("New");
        Assert.Equal(["Custom", "New"], vm.Groups.Select(g => g.Name));
        // 已读入后重复读取不会丢掉内存中的编辑。
        await vm.EnsureCatalogLoadedCommand.ExecuteAsync(null);
        Assert.Equal(["Custom", "New"], vm.Groups.Select(g => g.Name));
    });

    [Theory]
    [InlineData("{broken")]
    [InlineData("{\"Groups\":null}")]
    [InlineData("{\"Groups\":[{\"Name\":\"Custom\",\"Commands\":null}]}")]
    [InlineData("{\"Groups\":[null]}")]
    public Task UnreadableCatalogTextIsKeptAsIs(string raw) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog(), raw);
        await using var app = await files.StartAsync();
        await app.Commands.AddUserGroupAsync("New");
        Assert.Equal(raw, await files.ReadRawCatalogAsync());
        Assert.False(app.Commands.IsCatalogLoaded);
    });

    [Theory]
    [InlineData("null")]
    [InlineData("{broken")]
    [InlineData("{\"Groups\":null}")]
    [InlineData("{\"Groups\":[null]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":null}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[null]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Parameters\":null}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Parameters\":[null]}]}]}")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"groups\":[]}")]
    [InlineData("{\"Name\":\"三轴\",\"Category\":1,\"Commands\":[]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\"}]}")]
    [InlineData("{\"Groups\":[{\"Name\":null,\"Commands\":[]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Template\":null}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Encoding\":99}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{}]}]}")] // 没有名称和内容的空壳
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\" \",\"Encoding\":1}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Encoding\":1,\"Parameters\":[{\"Key\":\"v\",\"Type\":4,\"DefaultValue\":\"1\"},{\"Key\":\"v\",\"Type\":4,\"DefaultValue\":\"2\"}]}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Checksum\":99}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Parameters\":[{\"Key\":null}]}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Parameters\":[{\"Key\":\"a\",\"DefaultValue\":null}]}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Parameters\":[{\"Key\":\"a\",\"Type\":99}]}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Parameters\":[{\"Key\":\"a\",\"Endian\":99}]}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Parameters\":[{\"Key\":\"a\",\"EnumMap\":[null]}]}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Parameters\":[{\"Key\":\"a\",\"EnumMap\":[{\"Label\":null}]}]}]}]}")]
    [InlineData("{\"Groups\":[{\"Name\":\"坏\",\"Commands\":[{\"Name\":\"A\",\"Parameters\":[{\"Key\":\"a\",\"Type\":3,\"EnumOptions\":[null]}]}]}]}")]
    public Task IncompleteImportLeavesMemoryAndDatabaseUntouched(string json) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        var saved = await files.ReadRawCatalogAsync();
        var import = files.WriteFile("import.json", json);

        Assert.NotNull(await Record.ExceptionAsync(() => app.Commands.ImportCatalogFileAsync(import)));
        Assert.Empty(app.Dialogs.Confirmations);
        Assert.Equal(["Custom"], app.Commands.Groups.Select(g => g.Name));
        Assert.Equal(saved, await files.ReadRawCatalogAsync());

        // 失败后继续新增，保存的仍是原目录加新组。
        await app.Commands.AddUserGroupAsync("New");
        await using var restarted = await files.StartAsync();
        Assert.Equal(["Custom", "New"], restarted.Commands.Groups.Select(g => g.Name));
    });

    [Fact]
    public Task CompleteImportReplacesUserGroupsAndSurvivesRestart() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        await app.Commands.ImportCatalogFileAsync(files.WriteFile("import.json",
            "{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"A\",\"Template\":\"A\"}]}]}"));
        await using var restarted = await files.StartAsync();
        Assert.Equal(["Imported"], restarted.Commands.Groups.Select(g => g.Name));
    });

    /// <summary>说明类文字写成 null 不影响发送：旧备份仍能导入。</summary>
    [Fact]
    public Task DescriptiveTextWrittenAsNull_DoesNotBlockAnImport() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        await app.Commands.ImportCatalogFileAsync(files.WriteFile("import.json",
            "{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"A\",\"Description\":null,\"ExpectedResponse\":null,\"Template\":\"A{v}\",\"AppendNewline\":false,"
            + "\"Parameters\":[{\"Key\":\"v\",\"Name\":null,\"Unit\":null,\"DefaultValue\":\"1\"}]}]}]}"));
        await using var restarted = await files.StartAsync();
        Assert.Equal(["Imported"], restarted.Commands.Groups.Select(g => g.Name));
        Assert.Equal("A1", restarted.Commands.PreviewText);
    });

    // ---- CTMBS 可选项：从导入文件到实际写出的字节（期望值手写，不经过构帧代码）----

    [Theory]
    [InlineData("{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"dat\",\"Encoding\":2,\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},{\"Name\":\"模式\",\"Key\":\"mode\",\"DefaultValue\":\"实时\",\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"历史\",\"Value\":5}]}]}]}]}", "GET /11+X1+dat+0 /http/1.1\n")]
    [InlineData("{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"dat\",\"Encoding\":2,\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},{\"Name\":\"模式\",\"Key\":\"mode\",\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"5\",\"Value\":5}]}]}]}]}", "GET /11+X1+dat+5 /http/1.1\n")]
    [InlineData("{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"stp\",\"Encoding\":2,\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X122PWZK0000\",\"EnumMap\":[{\"Label\":\"X122PWZK0000\",\"Value\":1}]}]}]}]}", "GET /19+X122PWZK0000+stp /http/1.1\n")] // 设备 ID 是文本，按原文发送
    [InlineData("{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"stp\",\"Encoding\":2,\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X122PWZK0000\",\"EnumMap\":[{\"Label\":\"X122PWZK0000\"}]}]}]}]}", "GET /19+X122PWZK0000+stp /http/1.1\n")]
    public Task ImportedCtmbsCommand_WritesTheseExactBytes(string json, string expected) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        await app.Commands.ImportCatalogFileAsync(files.WriteFile("import.json", json));
        await using var device = new RecordingConnection();
        app.Bus.PublishConnectionChanged(device);
        app.Commands.ResponseTimeoutMs = 1;
        app.Commands.SelectedCommand = app.Commands.Groups.Single().Commands.Single();
        await app.Commands.SendSelectedCommandCommand.ExecuteAsync(null);
        Assert.Equal(System.Text.Encoding.ASCII.GetBytes(expected), Assert.Single(device.Sent));
        app.Bus.PublishConnectionChanged(null);
    });

    [Theory]
    [InlineData("{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"dat\",\"Encoding\":2,\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},{\"Name\":\"模式\",\"Key\":\"mode\",\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"5\"}]}]}]}]}", "Value")]      // 没有写数值，不能当成 0
    [InlineData("{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"dat\",\"Encoding\":2,\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},{\"Name\":\"模式\",\"Key\":\"mode\",\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"5\",\"Value\":null}]}]}]}]}", "Value")]
    [InlineData("{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"dat\",\"Encoding\":2,\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},{\"Name\":\"模式\",\"Key\":\"mode\",\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"历史\",\"Value\":0},{\"Label\":\"历史\",\"Value\":5}]}]}]}]}", "重复")]
    [InlineData("{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"dat\",\"Encoding\":2,\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},{\"Name\":\"模式\",\"Key\":\"mode\",\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\" \",\"Value\":0}]}]}]}]}", "Label")]
    [InlineData("{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"dat\",\"Encoding\":2,\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},{\"Name\":\"模式\",\"Key\":\"mode\",\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"5\",\"Value\":0}]}]}]}]}", "“5”")]        // 选 5 却发 0
    public Task AmbiguousCtmbsChoices_AreRejectedWithTheirLocation(string json, string reason) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        var error = await Record.ExceptionAsync(() => app.Commands.ImportCatalogFileAsync(files.WriteFile("import.json", json)));
        Assert.NotNull(error);
        foreach (var part in new[] { "命令组“Imported”", "命令“Set”", "模式", "EnumMap", reason }) Assert.Contains(part, error.Message);
        Assert.Equal(["Custom"], app.Commands.Groups.Select(g => g.Name));
    });

    // ---- 导入与尚未完成的保存、另一个窗口的修改交错 ----

    /// <summary>本窗口的保存还没完成就导入，另一个窗口此时提交了新组：导入只替换用户当时看到的组，新组必须保留。</summary>
    [Theory]
    [InlineData("{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"A\",\"Template\":\"A\"}]}]}", new[] { "B", "Imported" })]
    [InlineData("{\"Groups\":[]}", new[] { "B" })]
    [InlineData("{\"Groups\":[{\"Id\":\"b\",\"Name\":\"B\",\"Commands\":[{\"Name\":\"X\",\"Template\":\"X\"}]}]}", new[] { "B", "B（本窗口）" })]
    public Task ImportQueuedBehindASave_KeepsGroupsAnotherWindowAdded(string json, string[] expected) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        app.Dialogs.ConfirmAnswer = true;
        var import = files.WriteFile("import.json", json);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Config.BeforeCatalogSave = busy.Task;
        var saving = app.Commands.AddUserGroupAsync("A");
        var importing = app.Commands.ImportCatalogFileAsync(import);

        var other = System.Text.Json.JsonSerializer.Deserialize<CommandCatalog>((await files.ReadRawCatalogAsync())!)!;
        other.Groups.Add(new() { Id = "b", Name = "B", Commands = [new() { Name = "FromOther", Template = "O" }] });
        await new AppConfigService(app.Database).SetAsync(CatalogKey, other);
        busy.SetResult();
        await Task.WhenAll(saving, importing);

        Assert.Equal(expected, app.Commands.Groups.Select(g => g.Name));
        Assert.Contains("另一个窗口", app.Commands.CatalogNotice);
        await using var restarted = await files.StartAsync();
        Assert.Equal(expected, restarted.Commands.Groups.Select(g => g.Name));
        Assert.Equal("FromOther", restarted.Commands.Groups[0].Commands.Single().Name);
    });

    /// <summary>退出要等导入结束，从读文件时算起；界面已释放时不再写库。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExitDuringAnImport_NeverWritesAfterTheWindowIsGone(bool disposeWithoutWaiting) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        var saved = await files.ReadRawCatalogAsync();
        // 前面的大段空白让读取和解析持续一段时间。
        var import = files.WriteFile("import.json", new string(' ', 8_000_000)
            + "{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"A\",\"Template\":\"A\"}]}]}");
        var importing = app.Commands.ImportCatalogFileAsync(import);
        if (disposeWithoutWaiting)
        {
            app.Commands.Dispose();
            await Record.ExceptionAsync(() => importing);
            Assert.Equal(saved, await files.ReadRawCatalogAsync());
            return;
        }
        await app.Commands.WaitForCatalogSavesAsync();
        Assert.True(importing.IsCompleted);
        Assert.Contains("Imported", await files.ReadRawCatalogAsync());
    });

    /// <summary>编辑 CTMBS 命令后直接确定：编码和写出的字节都不变。</summary>
    [Fact]
    public Task EditingACtmbsCommand_KeepsItsEncoding() => WpfTestHost.RunAsync(() =>
    {
        var command = new DeviceCommand
        {
            Name = "停止", Encoding = CommandEncoding.CtmbsRequest, Template = "stp",
            Parameters = [new() { Name = "设备ID", Key = "deviceId", DefaultValue = "X122PWZK0000" }],
        };
        var dialog = new MagnetometerSystem.App.Views.Dialogs.CommandEditDialog(command, "编辑命令")
        { WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
        dialog.ContentRendered += (_, _) => Descendants((DependencyObject)dialog).OfType<Button>().Single(b => Equals(b.Content, "确定"))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.True(dialog.ShowDialog());
        Assert.Equal(CommandEncoding.CtmbsRequest, command.Encoding);
        Assert.Equal("GET /19+X122PWZK0000+stp /http/1.1\n"u8.ToArray(),
            MagnetometerSystem.Core.Communication.Ctmbs3X2000FrameBuilder.BuildRequestBytes(command, new Dictionary<string, string>()));
        return Task.CompletedTask;
    });

    [Fact]
    public Task ImportThatCannotBeSaved_LeavesMemoryAndDatabaseUntouched() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        var saved = await files.ReadRawCatalogAsync();
        var import = files.WriteFile("import.json", "{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"A\",\"Template\":\"A\"}]}]}");
        app.Config.BeforeCatalogSave = Task.FromException(new SqliteException("SQLite Error 13: 'database or disk is full'.", 13));

        Assert.NotNull(await Record.ExceptionAsync(() => app.Commands.ImportCatalogFileAsync(import)));
        Assert.Equal(["Custom"], app.Commands.Groups.Select(g => g.Name));
        Assert.Equal(saved, await files.ReadRawCatalogAsync());

        app.Config.BeforeCatalogSave = Task.CompletedTask;
        await app.Commands.AddUserGroupAsync("New");
        await using var restarted = await files.StartAsync();
        Assert.Equal(["Custom", "New"], restarted.Commands.Groups.Select(g => g.Name));
    });

    /// <summary>导入正在保存时不能编辑：完成后整份替换，期间的修改会丢失。</summary>
    [Fact]
    public Task CatalogCannotBeEditedWhileAnImportIsBeingSaved() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        var import = files.WriteFile("import.json", "{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"A\",\"Template\":\"A\"}]}]}");
        var save = new TaskCompletionSource();
        app.Config.BeforeCatalogSave = save.Task;
        var importing = app.Commands.ImportCatalogFileAsync(import);

        Assert.False(app.Commands.AddGroupCommand.CanExecute(null));
        Assert.False(app.Commands.CanEditSelectedGroup);
        Assert.Equal(["Custom"], app.Commands.Groups.Select(g => g.Name));
        save.SetResult();
        await importing;
        Assert.True(app.Commands.AddGroupCommand.CanExecute(null));
        Assert.Equal(["Imported"], app.Commands.Groups.Select(g => g.Name));
    });

    /// <summary>显式的空目录要先确认；取消时什么都不变。</summary>
    [Theory]
    [InlineData("{\"Groups\":[]}", true)]
    [InlineData("{\"Groups\":[]}", false)]
    [InlineData("{\"Groups\":[{\"Name\":\"空\",\"Commands\":[]}]}", false)]
    public Task ImportWithoutAnyCommand_AsksBeforeClearing(string json, bool confirmed) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        app.Dialogs.OpenFilePath = files.WriteFile("import.json", json);
        app.Dialogs.ConfirmAnswer = confirmed;
        await app.Commands.ImportCatalogCommand.ExecuteAsync(null);

        Assert.Contains("1 条命令", Assert.Single(app.Dialogs.Confirmations).Message);
        Assert.Empty(app.Dialogs.Notifications);
        Assert.True(app.Commands.AddGroupCommand.CanExecute(null));
        string[] expected = confirmed ? [] : ["Custom"];
        Assert.Equal(expected, app.Commands.Groups.Select(g => g.Name));
        await using var restarted = await files.StartAsync();
        Assert.Equal(expected, restarted.Commands.Groups.Select(g => g.Name));
    });

    [Fact]
    public Task WrongFile_IsReportedWithoutAskingToClear() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        app.Dialogs.OpenFilePath = files.WriteFile("import.json", ProtocolConfig.CreateZdzC08().ToJson());
        await app.Commands.ImportCatalogCommand.ExecuteAsync(null);
        Assert.Empty(app.Dialogs.Confirmations);
        var message = Assert.Single(app.Dialogs.Notifications).Message;
        Assert.Contains("原有命令未改变", message);
        Assert.Contains("不是命令目录", message);
        Assert.Equal(["Custom"], app.Commands.Groups.Select(g => g.Name));
    });

    /// <summary>旧版本可能已把不合法的命令存进数据库：目录照常读入、不改写，只有这条命令不能发送。</summary>
    [Theory]
    [InlineData("\"Encoding\":1,\"FrameHeader\":\"AA 55\",\"Checksum\":99", "Checksum")]
    [InlineData("\"Encoding\":99", "Encoding")]
    [InlineData("\"Parameters\":null", "Parameters")]
    [InlineData("\"Parameters\":[null]", "Parameters")]
    [InlineData("\"Parameters\":[{\"Key\":\"a\",\"EnumOptions\":null}]", "EnumOptions")]
    [InlineData("\"Parameters\":[{\"Key\":null}]", "Key")]
    [InlineData("\"Parameters\":[{\"Key\":\"a\",\"EnumMap\":[null]}]", "EnumMap")]
    [InlineData("\"Encoding\":2,\"Template\":\"dat\",\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},{\"Key\":\"mode\",\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"5\"}]}]", "Value")]
    [InlineData("\"Encoding\":2,\"Template\":\"dat\",\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},{\"Key\":\"mode\",\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"5\",\"Value\":0},{\"Label\":\"5\",\"Value\":5}]}]", "重复")]
    [InlineData("\"Encoding\":1,\"Parameters\":[{\"Key\":\"v\",\"Type\":4,\"DefaultValue\":\"1\"},{\"Key\":\"v\",\"Type\":4,\"DefaultValue\":\"2\"}]", "重复")]
    [InlineData("\"Encoding\":1,\"Parameters\":[{\"Key\":\"a\",\"Type\":5,\"DefaultValue\":\"1\",\"Endian\":99}]", "Endian")]
    public Task InvalidCommandAlreadyInTheDatabase_OnlyBlocksThatCommand(string definition, string reason) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        var raw = "{\"Groups\":[{\"Id\":\"g\",\"Name\":\"Custom\",\"Commands\":[{\"Id\":\"b\",\"Name\":\"Bad\"," + definition
            + "},{\"Id\":\"p\",\"Name\":\"Ping\",\"Template\":\"PING\",\"AppendNewline\":false}]}]}";
        await files.CreateLegacyAsync(CustomCatalog(), raw);
        await using var app = await files.StartAsync();
        var vm = app.Commands;
        Assert.True(vm.IsCatalogLoaded);
        Assert.Equal(["Bad", "Ping"], Assert.Single(vm.Groups).Commands.Select(c => c.Name));

        await using var device = new RecordingConnection();
        app.Bus.PublishConnectionChanged(device);
        vm.ResponseTimeoutMs = 1;
        vm.SelectedCommand = vm.Groups[0].Commands[0];
        Assert.Contains(reason, vm.PreviewText);
        await vm.SendSelectedCommandCommand.ExecuteAsync(null);
        Assert.Empty(device.Sent);
        Assert.StartsWith("未发送", vm.WriteStatus);
        Assert.Contains(reason, vm.WriteStatus);
        vm.SelectedCommand = vm.Groups[0].Commands[1];
        await vm.SendSelectedCommandCommand.ExecuteAsync(null);
        Assert.Equal("PING"u8.ToArray(), Assert.Single(device.Sent));
        app.Bus.PublishConnectionChanged(null);

        // 继续编辑、保存后，那条命令仍在库中。
        await vm.AddUserGroupAsync("New");
        await using var restarted = await files.StartAsync();
        Assert.Equal(["Custom", "New"], restarted.Commands.Groups.Select(g => g.Name));
        Assert.Equal(["Bad", "Ping"], restarted.Commands.Groups[0].Commands.Select(c => c.Name));
        // 重新保存不能把它“修好”：例如没有写的数值存成 0。
        restarted.Commands.SelectedCommand = restarted.Commands.Groups[0].Commands[0];
        Assert.Contains(reason, restarted.Commands.PreviewText);
    });

    /// <summary>旧库中的 CTMBS 命令：只看选中的选项。标签与数值相等只是写法不同时，照 v0.6.44 发标签原文。</summary>
    [Theory]
    [InlineData(1, "0", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\"05\",\"Value\":5}", "GET /11+X1+dat+0 /http/1.1\n")]
    [InlineData(1, "05", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\"05\",\"Value\":5}", "GET /12+X1+dat+05 /http/1.1\n")]
    [InlineData(0, "0", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\"5.0\",\"Value\":5}", "GET /11+X1+dat+0 /http/1.1\n")]
    [InlineData(0, "5.0", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\"5.0\",\"Value\":5}", "GET /13+X1+dat+5.0 /http/1.1\n")]
    [InlineData(1, "0", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\"5\",\"Value\":0}", "GET /11+X1+dat+0 /http/1.1\n")]
    [InlineData(1, "0", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\"5\"}", "GET /11+X1+dat+0 /http/1.1\n")]
    [InlineData(1, "历史", "{\"Label\":\"历史\",\"Value\":5},{\"Label\":\"历史\",\"Value\":5}", "GET /11+X1+dat+5 /http/1.1\n")]
    [InlineData(1, "5", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\"5\",\"Value\":0}", null)]
    [InlineData(0, "5.00000000000000000000000000001", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\"5.00000000000000000000000000001\",\"Value\":5}", null)]
    [InlineData(1, "历史", "{\"Label\":\"历史\",\"Value\":0},{\"Label\":\"历史\",\"Value\":5}", null)]
    public Task SavedCtmbsCommand_IsCheckedOnlyForTheSelectedChoice(int type, string selected, string choices, string? expected) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog(), "{\"Groups\":[{\"Id\":\"g\",\"Name\":\"Custom\",\"Commands\":[{\"Id\":\"c\",\"Name\":\"Set\",\"Encoding\":2,\"Template\":\"dat\","
            + "\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},{\"Key\":\"mode\",\"Type\":" + type + ",\"DefaultValue\":\"0\",\"EnumMap\":[" + choices + "]}]}]}]}");
        await using var app = await files.StartAsync();
        await using var device = new RecordingConnection();
        app.Bus.PublishConnectionChanged(device);
        app.Commands.ResponseTimeoutMs = 1;
        app.Commands.SelectedCommand = app.Commands.Groups.Single().Commands.Single();
        app.Commands.CurrentParameters.Single(p => p.Definition.Key == "mode").Value = selected;
        await app.Commands.SendSelectedCommandCommand.ExecuteAsync(null);
        if (expected is null)
        {
            Assert.Empty(device.Sent);
            Assert.StartsWith("未发送", app.Commands.WriteStatus);
            Assert.Contains($"“{selected}”", app.Commands.WriteStatus);
        }
        else Assert.Equal(System.Text.Encoding.ASCII.GetBytes(expected), Assert.Single(device.Sent));
        app.Bus.PublishConnectionChanged(null);
    });

    /// <summary>导入时数值相等只是写法不同（05、5.0）的选项可以接受，发出的字节与旧版相同。</summary>
    [Fact]
    public Task ImportedChoicesThatOnlyDifferInNotation_AreAccepted() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        await app.Commands.ImportCatalogFileAsync(files.WriteFile("import.json",
            "{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"dat\",\"Encoding\":2,\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X1\"},"
            + "{\"Key\":\"mode\",\"DefaultValue\":\"05\",\"EnumMap\":[{\"Label\":\"05\",\"Value\":5},{\"Label\":\"5.0\",\"Value\":5}]}]}]}]}"));
        app.Commands.SelectedCommand = app.Commands.Groups.Single().Commands.Single();
        Assert.StartsWith("GET /12+X1+dat+05 /http/1.1", app.Commands.PreviewText);
    });

    /// <summary>旧库原文里命令或组没有 Id：每次读取生成的 Id 都不同，不能因此当成另一个窗口的修改而留下旧组。</summary>
    [Theory]
    [InlineData("{\"Groups\":[{\"Id\":\"g\",\"Name\":\"G\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"OLD\"}]}]}", true)]
    [InlineData("{\"Groups\":[{\"Id\":\"g\",\"Name\":\"G\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"OLD\"}]}]}", false)]
    [InlineData("{\"Groups\":[{\"Name\":\"G\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"OLD\"}]}]}", false)]
    public Task ImportOverASavedCatalogWithoutIds_ReplacesIt(string raw, bool clear) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog(), raw);
        await using var app = await files.StartAsync();
        app.Dialogs.ConfirmAnswer = true;
        await app.Commands.ImportCatalogFileAsync(files.WriteFile("import.json", clear ? "{\"Groups\":[]}"
            : "{\"Groups\":[{\"Id\":\"g\",\"Name\":\"G\",\"Commands\":[{\"Name\":\"Set\",\"Template\":\"NEW\"}]}]}"));

        string[] expected = clear ? [] : ["G:NEW"];
        Assert.Equal(expected, app.Commands.Groups.Select(g => $"{g.Name}:{g.Commands.Single().Template}"));
        Assert.Null(app.Commands.CatalogNotice);
        await using var restarted = await files.StartAsync();
        Assert.Equal(expected, restarted.Commands.Groups.Select(g => $"{g.Name}:{g.Commands.Single().Template}"));
    });

    /// <summary>导入开始时生成目录快照失败：仍能继续编辑、保存，退出不会一直等待。</summary>
    [Fact]
    public Task ImportThatFailsWhileTakingTheSnapshot_StillFinishes() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        var import = files.WriteFile("import.json", "{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"A\",\"Template\":\"A\"}]}]}");
        var parameter = new CommandParameter { Key = "a", Min = double.PositiveInfinity }; // JSON 不能表示
        app.Commands.SelectedGroup = app.Commands.Groups[0];
        app.Commands.Groups[0].Commands[0].Parameters.Add(parameter);

        Assert.NotNull(await Record.ExceptionAsync(() => app.Commands.ImportCatalogFileAsync(import)));
        Assert.True(app.Commands.CanEditSelectedGroup);
        await app.Commands.WaitForCatalogSavesAsync().WaitAsync(TimeSpan.FromSeconds(10));

        parameter.Min = null;
        await app.Commands.AddUserGroupAsync("New");
        await using var restarted = await files.StartAsync();
        Assert.Equal(["Custom", "New"], restarted.Commands.Groups.Select(g => g.Name));
    });

    /// <summary>编辑框的说明与所选编码一致：CTMBS 的模板是命令字，参数按顺序追加，行尾只有 \n。</summary>
    [Fact]
    public Task CommandEditorHints_MatchTheEncoding() => WpfTestHost.RunAsync(() =>
    {
        var ctmbs = new MagnetometerSystem.App.Views.Dialogs.CommandEditDialog(new DeviceCommand { Name = "停止", Encoding = CommandEncoding.CtmbsRequest, Template = "stp" }, "编辑命令");
        Assert.DoesNotContain("占位符 {key} 会", ctmbs.TemplateBox.ToolTip.ToString());
        Assert.Contains("命令字", ctmbs.TemplateBox.ToolTip.ToString());
        Assert.Equal("自动追加 \\n", ctmbs.AppendNewlineCheckBox.Content);
        ctmbs.AsciiRadio.IsChecked = true;
        Assert.Contains("占位符 {key} 会", ctmbs.TemplateBox.ToolTip.ToString());
        Assert.Equal("自动追加 \\r\\n", ctmbs.AppendNewlineCheckBox.Content);
        ctmbs.Close();
        return Task.CompletedTask;
    });

    /// <summary>写成 null 的命令没有内容可显示：不列出，其他命令照常使用，保存时也不删掉它。</summary>
    [Fact]
    public Task NullCommandInTheDatabase_DoesNotHideTheOthers() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog(), "{\"Groups\":[{\"Id\":\"g\",\"Name\":\"Custom\",\"Commands\":[null,{\"Id\":\"p\",\"Name\":\"Ping\",\"Template\":\"PING\"}]}]}");
        await using var app = await files.StartAsync();
        Assert.True(app.Commands.IsCatalogLoaded);
        app.Commands.SelectedGroup = app.Commands.Groups.Single();
        Assert.Equal(["Ping"], app.Commands.CurrentCommands.Select(c => c.Name));
        await app.Commands.AddUserGroupAsync("New");
        Assert.Contains("[null,", await files.ReadRawCatalogAsync());
    });

    /// <summary>协议 JSON 是命令的另一个入口：命令缺内容时协议仍可使用，只拦住这条命令。</summary>
    [Fact]
    public Task IncompleteCommandsInAProtocol_DoNotBreakTheCommandPage() => WpfTestHost.RunAsync(() =>
    {
        var protocol = ProtocolConfig.FromJson("""
            {"Name":"P","Commands":[null,{"Name":"空组","Commands":null},{"Name":"组","Commands":[null,
              {"Name":"Bad","Parameters":[{"Key":"a","EnumMap":[null]}]},{"Name":"NoParams","Parameters":null},{"Name":"Ping","Template":"PING","AppendNewline":false}]}]}
            """)!;
        using var vm = new DeviceCommandViewModel(new DataBus(), new MemoryConfig());
        vm.SetProtocolCommands(protocol.Commands);
        foreach (var group in vm.Groups.ToArray())
        {
            vm.SelectedGroup = group;
            foreach (var command in vm.CurrentCommands.ToArray()) vm.SelectedCommand = command;
        }
        Assert.Equal(["Bad", "NoParams", "Ping"], vm.CurrentCommands.Select(c => c.Name));
        Assert.Equal("PING", vm.PreviewText);
        return Task.CompletedTask;
    });

    // ---- 两个窗口同时编辑命令目录 ----

    [Fact]
    public Task TwoWindowsEditingTheCatalog_KeepBothSides() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var first = await files.StartAsync();
        await using var second = await files.StartAsync();

        await first.Commands.AddUserGroupAsync("A");
        Assert.Null(first.Commands.CatalogNotice);
        await second.Commands.AddUserGroupAsync("B");

        Assert.Equal(["Custom", "A", "B"], second.Commands.Groups.Select(g => g.Name));
        Assert.Equal("B", second.Commands.SelectedGroup?.Name);
        Assert.Contains("另一个窗口", second.Commands.CatalogNotice);
        await using (var restarted = await files.StartAsync())
            Assert.Equal(["Custom", "A", "B"], restarted.Commands.Groups.Select(g => g.Name));

        // 合并之后继续编辑不再提示；第一个窗口随后保存也不会盖掉 B。
        await second.Commands.AddUserGroupAsync("B2");
        Assert.Null(second.Commands.CatalogNotice);
        await first.Commands.AddUserGroupAsync("A2");
        await using (var restarted = await files.StartAsync())
            Assert.Equal(["Custom", "A", "B", "B2", "A2"], restarted.Commands.Groups.Select(g => g.Name));
    });

    [Fact]
    public Task TwoWindowsEditingTheSameGroup_KeepBothVersions() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var first = await files.StartAsync();
        await using var second = await files.StartAsync();

        first.Commands.Groups[0].Commands.Add(new() { Name = "FromFirst", Template = "1" });
        await first.Commands.AddUserGroupAsync("A");
        second.Commands.Groups[0].Commands.Add(new() { Name = "FromSecond", Template = "2" });
        await second.Commands.AddUserGroupAsync("B");

        await using var restarted = await files.StartAsync();
        var groups = restarted.Commands.Groups;
        Assert.Equal(["Custom", "A", "Custom（本窗口）", "B"], groups.Select(g => g.Name));
        Assert.Equal(["Ping", "FromFirst"], groups[0].Commands.Select(c => c.Name));
        Assert.Equal(["Ping", "FromSecond"], groups[2].Commands.Select(c => c.Name));
        Assert.Equal(4, groups.Select(g => g.Id).Distinct().Count());
    });

    /// <summary>旧版本软件整份写回，不检查；新版本随后保存时保留它写入的命令。</summary>
    [Fact]
    public Task CatalogWrittenByAnOlderVersion_IsKeptWhenImporting() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        var other = CustomCatalog();
        other.Groups[0] = System.Text.Json.JsonSerializer.Deserialize<CommandCatalog>((await files.ReadRawCatalogAsync())!)!.Groups[0];
        other.Groups.Add(new() { Name = "Old", Commands = [new() { Name = "O", Template = "O" }] });
        await new AppConfigService(app.Database).SetAsync(CatalogKey, other);

        await app.Commands.ImportCatalogFileAsync(files.WriteFile("import.json",
            "{\"Groups\":[{\"Name\":\"Imported\",\"Commands\":[{\"Name\":\"A\",\"Template\":\"A\"}]}]}"));

        // 导入本来就要替换 Custom，它在另一边也没有改过；Old 是另一边新增的，必须保留。
        await using var restarted = await files.StartAsync();
        Assert.Equal(["Old", "Imported"], restarted.Commands.Groups.Select(g => g.Name));
    });

    [Fact]
    public Task UnreadableCatalogWrittenElsewhere_IsNotOverwritten() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await files.CreateLegacyAsync(CustomCatalog());
        await using var app = await files.StartAsync();
        await new AppConfigService(app.Database).SetAsync(CatalogKey, new { Groups = (object?)null });
        var raw = await files.ReadRawCatalogAsync();

        await app.Commands.AddUserGroupAsync("New");

        Assert.Equal(raw, await files.ReadRawCatalogAsync());
        Assert.Equal(["Custom", "New"], app.Commands.Groups.Select(g => g.Name)); // 本窗口的编辑仍在
        Assert.Contains("没有保存", app.Commands.CatalogNotice);
    });

    [Fact]
    public Task SingleWindow_OverlappingSavesNeverReportAConflict() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await using var app = await files.StartAsync();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(i => app.Commands.AddUserGroupAsync($"G{i}")));
        Assert.Null(app.Commands.CatalogNotice);
        string[] expected = ["基本命令", "采集控制", "G0", "G1", "G2", "G3", "G4"];
        Assert.Equal(expected, app.Commands.Groups.Select(g => g.Name));
        await using var restarted = await files.StartAsync();
        Assert.Equal(expected, restarted.Commands.Groups.Select(g => g.Name));
    });

    [Fact]
    public Task Exit_WaitsForEveryCatalogChangeAlreadyMade() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await using var app = await files.StartAsync();
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Config.BeforeCatalogSave = busy.Task; // 数据库正忙：第一次保存在等，第二次还没有发出
        var first = app.Commands.AddUserGroupAsync("A");
        var second = app.Commands.AddUserGroupAsync("B");
        var exiting = App.PrepareForExitAsync(app.Main, app.Config);
        await Task.Delay(300);
        Assert.False(exiting.IsCompleted);
        busy.SetResult();
        await exiting;
        var saved = System.Text.Json.JsonSerializer.Deserialize<CommandCatalog>((await files.ReadRawCatalogAsync())!)!;
        Assert.Equal(["A", "B"], saved.Groups.Select(g => g.Name).TakeLast(2));
        await Task.WhenAll(first, second);
    });

    private static CommandCatalog CustomCatalog() => new()
    { Groups = [new() { Name = "Custom", Commands = [new() { Name = "Ping", Template = "PING" }] }] };

    // ---- 13 参数核对 ----

    [Theory]
    [InlineData("n/a")]
    [InlineData("0.09")]
    [InlineData("500.1")]
    [InlineData("1e999")]
    [InlineData("NaN")]
    [InlineData("")]
    public Task InvalidAsciiParameterIsRejectedInPreviewAndNeverWritten(string value) => WpfTestHost.RunAsync(async () =>
    {
        var bus = new DataBus(); await using var device = new RecordingConnection();
        using var vm = new DeviceCommandViewModel(bus, new MemoryConfig()) { ResponseTimeoutMs = 1 };
        bus.PublishConnectionChanged(device);
        vm.SelectedCommand = Find(CommandCatalog.CreateDefault().Groups, "设置采样率 (ASCII)");
        Assert.Single(vm.CurrentParameters).Value = value;
        await vm.SendSelectedCommandCommand.ExecuteAsync(null);
        Assert.Empty(device.Sent);
        foreach (var text in new[] { vm.PreviewText, vm.WriteStatus })
        {
            Assert.Contains("采样率", text);
            Assert.Contains("0.1 ~ 500", text);
        }
    });

    [Fact]
    public Task NonFiniteSensitivityIsNeverWritten() => WpfTestHost.RunAsync(async () =>
    {
        var bus = new DataBus(); await using var device = new RecordingConnection();
        using var vm = new DeviceCommandViewModel(bus, new MemoryConfig()) { ResponseTimeoutMs = 1 };
        bus.PublishConnectionChanged(device);
        vm.SelectedCommand = Find(ProtocolConfig.CreateZdzC08().Commands, "设置磁场灵敏度和零点");
        vm.CurrentParameters.Single(p => p.Definition.Key == "sensitivity").Value = "1e999";
        await vm.SendSelectedCommandCommand.ExecuteAsync(null);
        Assert.Empty(device.Sent);
        Assert.Contains("灵敏度", vm.PreviewText);
        Assert.Contains("灵敏度", vm.WriteStatus);
    });

    [Theory]
    [InlineData("0.1")]
    [InlineData("500")]
    public Task BoundaryValueIsWrittenByteForByteAsPreviewed(string value) => WpfTestHost.RunAsync(async () =>
    {
        var bus = new DataBus(); await using var device = new RecordingConnection();
        using var vm = new DeviceCommandViewModel(bus, new MemoryConfig()) { ResponseTimeoutMs = 1 };
        bus.PublishConnectionChanged(device);
        vm.SelectedCommand = Find(CommandCatalog.CreateDefault().Groups, "设置采样率 (ASCII)");
        Assert.Single(vm.CurrentParameters).Value = value;
        Assert.Equal($"SET_RATE {value}\\r\\n", vm.PreviewText);
        await vm.SendSelectedCommandCommand.ExecuteAsync(null);
        Assert.Equal(System.Text.Encoding.ASCII.GetBytes($"SET_RATE {value}\r\n"), Assert.Single(device.Sent));
    });

    [Fact]
    public Task ChangingNominalSampleRateNeverWritesToTheDevice() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await using var app = await files.StartAsync();
        await using var device = new RecordingConnection();
        app.Main.ConnectionVM.ProtocolConfig = ProtocolConfig.CreateZdzC08();
        app.Bus.PublishConnectionChanged(device);
        app.Main.ConnectionVM.SampleRate = 250;
        app.Main.ConnectionVM.SampleRate = 500;
        await WpfTestHost.PumpAsync();
        Assert.Empty(device.Sent);
        app.Bus.PublishConnectionChanged(null);
    });

    private static DeviceCommand Find(IEnumerable<CommandGroup> groups, string name) =>
        groups.SelectMany(g => g.Commands).Single(c => c.Name == name);

    // ---- 连接页 Tab 分隔符 ----

    [Fact]
    public Task DelimiterBoxCanSelectTabAndKeepsSavedValuesUntouched() => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await using var app = await files.StartAsync();
        var connection = app.Main.ConnectionVM;
        var view = new ConnectionView { DataContext = connection };
        var window = new Window { Content = view, Width = 1200, Height = 800, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show(); await WpfTestHost.PumpAsync();
            var box = Descendants(view).OfType<TextBox>()
                .Single(t => BindingOperations.GetBinding(t, TextBox.TextProperty)?.Path.Path == "ProtocolConfig.AsciiDelimiter");
            void Commit() => box.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            async Task Load(string delimiter)
            {
                connection.ProtocolConfig = new ProtocolConfig { AsciiDelimiter = delimiter };
                await WpfTestHost.PumpAsync();
            }

            box.Text = "\\t"; Commit();
            Assert.Equal("\t", connection.ProtocolConfig.AsciiDelimiter);
            foreach (var plain in new[] { ";", " ", "", "," })
            {
                box.Text = plain; Commit();
                Assert.Equal(plain, connection.ProtocolConfig.AsciiDelimiter);
            }

            // 已保存的配置只显示、不改写；两个字符的 \t 与真正的 Tab 能分辨。
            await Load("\t");
            Assert.Equal("Tab", box.Text);
            Assert.Equal("\t", connection.ProtocolConfig.AsciiDelimiter);
            await Load("\\t");
            Assert.Equal("\\t", box.Text);
            Assert.Equal("\\t", connection.ProtocolConfig.AsciiDelimiter);

            await Load(",");
            var button = Assert.IsType<Button>(view.FindName("UseTabDelimiterButton"));
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal("Tab", box.Text);
            Assert.Equal("\t", connection.ProtocolConfig.AsciiDelimiter);
            Assert.Equal("\t", ProtocolConfig.FromJson(connection.ProtocolConfig.ToJson())!.AsciiDelimiter);
        }
        finally { window.Close(); }
    });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    // ---- 夹具 ----

    /// <summary>真实临时 SQLite：旧位置 + 尚不存在的新位置，按正式初始化器迁移。</summary>
    private sealed class TempDatabase : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"command-page-{Guid.NewGuid():N}");
        private string Legacy => Path.Combine(_root, "legacy", "magnetometer.db");
        private string Target => Path.Combine(_root, "app", "data", "magnetometer.db");

        public async Task CreateLegacyAsync(CommandCatalog catalog, string? raw = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Legacy)!);
            var db = new DatabaseInitializer(Legacy); await db.InitializeAsync();
            await new AppConfigService(db).SetAsync(CatalogKey, catalog);
            if (raw != null)
            {
                using var conn = new SqliteConnection(db.ConnectionString);
                await conn.ExecuteAsync("UPDATE settings SET value = @raw WHERE key = @key", new { raw, key = CatalogKey });
            }
            SqliteConnection.ClearAllPools();
        }

        public string WriteFile(string name, string content)
        {
            var path = Path.Combine(_root, name);
            File.WriteAllText(path, content);
            return path;
        }

        public async Task<string?> ReadRawCatalogAsync()
        {
            using var conn = new SqliteConnection($"Data Source={Target}");
            return await conn.QueryFirstOrDefaultAsync<string>("SELECT value FROM settings WHERE key = @key", new { key = CatalogKey });
        }

        public async Task<RunningApp> StartAsync(bool failReads = false)
        {
            var app = new RunningApp(new DatabaseInitializer(Target, Legacy)) { Config = { FailReads = failReads } };
            await WpfTestHost.PumpAsync();
            await app.Database.InitializeAsync();
            app.Main.IsInitialized = true;
            await WpfTestHost.PumpAsync();
            return app;
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class RunningApp : IAsyncDisposable
    {
        private readonly SqliteStorageService _storage;
        private readonly HistoryPlaybackViewModel _history;
        private readonly RealtimeChartViewModel _chart;
        public DatabaseInitializer Database { get; }
        public FaultableConfig Config { get; }
        public DataBus Bus { get; } = new();
        public FakeDialogService Dialogs { get; } = new();
        public MainViewModel Main { get; }
        public DeviceCommandViewModel Commands => Main.DeviceCommandVM;

        public RunningApp(DatabaseInitializer db)
        {
            Database = db;
            Config = new FaultableConfig(new AppConfigService(db));
            _storage = new SqliteStorageService(db, Bus);
            var repo = new SqliteCalibrationRepository(db); var corrector = new OrthogonalityCorrector();
            _chart = new RealtimeChartViewModel(Bus);
            _history = new HistoryPlaybackViewModel(_storage, Bus, corrector, repo);
            var updates = new UpdateCoordinator(new GiteeUpdateService(new UpdateOptions { CurrentVersion = "1.0.0", PackageKind = AppPackageKind.Portable }),
                new MagnetometerSystem.Infrastructure.Services.UserPreferencesService(db));
            var engine = new AcquisitionEngine(Bus, _storage);
            Main = new MainViewModel(new ConnectionViewModel(new ConnectionFactory(), engine, repo), _chart,
                new SessionListViewModel(_storage, new CsvExporter(_storage), engine, corrector, repo), _history,
                new OrthogonalityCalibrationViewModel(new OrthogonalityCalculator(), repo, Bus, _storage), new SensorCalibrationViewModel(repo),
                new SettingsViewModel(Config, updates), new DeviceCommandViewModel(Bus, Config, Dialogs), Bus);
        }

        public ValueTask DisposeAsync()
        {
            Commands.Dispose(); _history.Dispose(); _chart.Dispose(); _storage.Dispose();
            SqliteConnection.ClearAllPools();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FaultableConfig(IAppConfigService inner) : IAppConfigService
    {
        public bool FailReads { get; set; }
        public Task BeforeCatalogSave { get; set; } = Task.CompletedTask;
        public Task<T?> GetAsync<T>(string key) => FailReads
            ? Task.FromException<T?>(new SqliteException("SQLite Error 14: 'unable to open database file'.", 14)) : inner.GetAsync<T>(key);
        public Task SetAsync<T>(string key, T value) => inner.SetAsync(key, value);
        public Task<string?> GetRawAsync(string key) => FailReads
            ? Task.FromException<string?>(new SqliteException("SQLite Error 14: 'unable to open database file'.", 14)) : inner.GetRawAsync(key);
        public async Task<bool> TrySetRawAsync(string key, string? expected, string json)
        {
            await BeforeCatalogSave;
            return await inner.TrySetRawAsync(key, expected, json);
        }
        public Task<AppSettings> LoadSettingsAsync() => inner.LoadSettingsAsync();
        public Task SaveSettingsAsync(AppSettings settings) => inner.SaveSettingsAsync(settings);
    }

    private sealed class MemoryConfig : IAppConfigService
    {
        public Task<T?> GetAsync<T>(string key) => Task.FromResult(default(T));
        public Task SetAsync<T>(string key, T value) => Task.CompletedTask;
        public Task<string?> GetRawAsync(string key) => Task.FromResult<string?>(null);
        public Task<bool> TrySetRawAsync(string key, string? expected, string json) => Task.FromResult(true);
        public Task<AppSettings> LoadSettingsAsync() => Task.FromResult(new AppSettings());
        public Task SaveSettingsAsync(AppSettings settings) => Task.CompletedTask;
    }

    private sealed class RecordingConnection : IDeviceConnection
    {
        public List<byte[]> Sent { get; } = [];
        public bool IsConnected => true;
        public ConnectionConfig Config { get; } = new();
        public event EventHandler<byte[]>? DataReceived { add { } remove { } }
        public event EventHandler<string>? ErrorOccurred { add { } remove { } }
        public event EventHandler<bool>? ConnectionStateChanged { add { } remove { } }
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task SendAsync(byte[] data, CancellationToken ct = default) { Sent.Add([.. data]); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // ---- 下拉参数的默认值与数字标签（PR #62 第三次复审）----

    private const string Dat5 = "GET /21+X122PWZK0000+dat+5 /http/1.1\n";
    private const string Dat05 = "GET /22+X122PWZK0000+dat+05 /http/1.1\n";
    private const string Dat0 = "GET /21+X122PWZK0000+dat+0 /http/1.1\n";

    /// <summary>只有一条命令的目录，从旧数据库载入或从文件导入。</summary>
    private static async Task<RunningApp> LoadSingleCommandAsync(TempDatabase files, bool import, string command)
    {
        var json = "{\"Groups\":[{\"Id\":\"g\",\"Name\":\"G\",\"Commands\":[{\"Id\":\"c\",\"Name\":\"Set\"," + command + "}]}]}";
        if (import) await files.CreateLegacyAsync(CustomCatalog());
        else await files.CreateLegacyAsync(CustomCatalog(), json);
        var app = await files.StartAsync();
        if (import) await app.Commands.ImportCatalogFileAsync(files.WriteFile("import.json", json));
        app.Commands.ResponseTimeoutMs = 1;
        app.Commands.SelectedCommand = app.Commands.Groups.Single().Commands.Single();
        return app;
    }

    private static string DatCommand(string mode) =>
        "\"Encoding\":2,\"Template\":\"dat\",\"Parameters\":[{\"Key\":\"deviceId\",\"DefaultValue\":\"X122PWZK0000\"},{\"Name\":\"模式\",\"Key\":\"mode\"," + mode + "}]";

    /// <summary>发送一次；reasons 为空时应写出 expected，否则不能写出任何字节，并说明原因。</summary>
    private static async Task SendAndCheckAsync(DeviceCommandViewModel vm, RecordingConnection device, string? expected, params string[] reasons)
    {
        device.Sent.Clear();
        await vm.SendSelectedCommandCommand.ExecuteAsync(null);
        if (expected is not null)
        {
            Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(Assert.Single(device.Sent)));
            return;
        }
        Assert.Empty(device.Sent);
        Assert.StartsWith("未发送", vm.WriteStatus);
        foreach (var reason in reasons)
        {
            Assert.Contains(reason, vm.WriteStatus);
            Assert.Contains(reason, vm.PreviewText);
        }
    }

    /// <summary>载入或导入后不碰下拉框直接发送：默认值按标签、再按唯一的数值找选项，找不到时不发送，不能换成第一项。</summary>
    [Theory]
    [InlineData("\"Type\":1,\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"05\",\"Value\":5}]", "05", Dat05)]
    [InlineData("\"Type\":1,\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"5\",\"Value\":5}]", "5", Dat5)]
    [InlineData("\"Type\":1,\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"0\",\"Value\":0},{\"Label\":\"05\",\"Value\":5}]", "05", Dat05)]
    [InlineData("\"Type\":1,\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"历史\",\"Value\":5}]", "历史", Dat5)]
    [InlineData("\"Type\":0,\"DefaultValue\":\"5.0\",\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"05\",\"Value\":5}]", "05", Dat05)]
    [InlineData("\"Type\":1,\"DefaultValue\":\"05\",\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"5\",\"Value\":5},{\"Label\":\"05\",\"Value\":5}]", "05", Dat05)]
    [InlineData("\"Type\":1,\"DefaultValue\":\"\",\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"05\",\"Value\":5}]", "实时", Dat0)]
    [InlineData("\"Type\":1,\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"05\",\"Value\":5}]", "实时", Dat0)]
    [InlineData("\"Type\":1,\"DefaultValue\":\"7\",\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"05\",\"Value\":5}]", null, null)]
    [InlineData("\"Type\":1,\"DefaultValue\":\"5\",\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"历史\",\"Value\":5},{\"Label\":\"05\",\"Value\":5}]", null, null)]
    [InlineData("\"Type\":1,\"DefaultValue\":\"历史\",\"EnumMap\":[{\"Label\":\"实时\",\"Value\":0},{\"Label\":\"05\",\"Value\":5}]", null, null)]
    [InlineData("\"Type\":3,\"DefaultValue\":\"5\",\"EnumOptions\":[\"0\",\"05\"]", null, null)]
    public Task DropdownDefault_IsNeverReplacedByTheFirstChoice(string mode, string? selected, string? expected) => WpfTestHost.RunAsync(async () =>
    {
        foreach (var import in new[] { false, true })
        {
            using var files = new TempDatabase();
            await using var app = await LoadSingleCommandAsync(files, import, DatCommand(mode));
            await using var device = new RecordingConnection();
            app.Bus.PublishConnectionChanged(device);
            var parameter = app.Commands.CurrentParameters.Single(p => p.Definition.Key == "mode");
            Assert.Equal(selected, parameter.Value);
            await SendAndCheckAsync(app.Commands, device, expected, "模式", "重新选择");
            // 选了之后可以正常发送。
            parameter.Value = parameter.Choices[0];
            await SendAndCheckAsync(app.Commands, device, Dat0);
            app.Bus.PublishConnectionChanged(null);
        }
    });

    /// <summary>按数值找选项时必须精确相等：很小的数不能当成 0，接近 5 的长小数不能当成 5。</summary>
    [Theory]
    [InlineData("1e-35", null)]
    [InlineData("1e-29", null)]
    [InlineData("1e-28", null)]
    [InlineData("1e-99", null)]
    [InlineData("0.00000000000000000000000000000000001", null)]
    [InlineData("5.00000000000000000000000000001", null)]
    [InlineData("4.99999999999999999999999999999999999", null)]
    [InlineData("5e0", null)]
    [InlineData("5", Dat5)]
    [InlineData("05", Dat5)]
    [InlineData("5.0", Dat5)]
    [InlineData("-3", "GET /22+X122PWZK0000+dat+-3 /http/1.1\n")]
    public Task DropdownDefault_MatchesOnlyExactlyEqualNumbers(string defaultValue, string? expected) => WpfTestHost.RunAsync(async () =>
    {
        const string choices = "{\"Label\":\"负三\",\"Value\":-3},{\"Label\":\"0\",\"Value\":0},{\"Label\":\"历史\",\"Value\":5}";
        foreach (var import in new[] { false, true })
        {
            using var files = new TempDatabase();
            await using var app = await LoadSingleCommandAsync(files, import, DatCommand("\"Type\":1,\"DefaultValue\":\"" + defaultValue + "\",\"EnumOptions\":[],\"EnumMap\":[" + choices + "]"));
            await using var device = new RecordingConnection();
            app.Bus.PublishConnectionChanged(device);
            await SendAndCheckAsync(app.Commands, device, expected, "模式", "重新选择");
            app.Bus.PublishConnectionChanged(null);
        }
    });

    /// <summary>ASCII 模板和二进制帧用同一条规则。</summary>
    [Theory]
    [InlineData("\"Encoding\":0,\"Template\":\"SET {v}\",\"AppendNewline\":false,\"Parameters\":[{\"Name\":\"模式\",\"Key\":\"v\",\"DefaultValue\":\"2\",\"EnumMap\":[{\"Label\":\"A\",\"Value\":1},{\"Label\":\"B\",\"Value\":2}]}]", "SET 2")]
    [InlineData("\"Encoding\":0,\"Template\":\"SET {v}\",\"AppendNewline\":false,\"Parameters\":[{\"Name\":\"模式\",\"Key\":\"v\",\"DefaultValue\":\"9\",\"EnumMap\":[{\"Label\":\"A\",\"Value\":1},{\"Label\":\"B\",\"Value\":2}]}]", null)]
    [InlineData("\"Encoding\":0,\"Template\":\"SET {v}\",\"AppendNewline\":false,\"Parameters\":[{\"Name\":\"模式\",\"Key\":\"v\",\"Type\":3,\"DefaultValue\":\"\",\"EnumOptions\":[\"ON\",\"OFF\"]}]", "SET ON")]
    [InlineData("\"Encoding\":0,\"Template\":\"SET {v}\",\"AppendNewline\":false,\"Parameters\":[{\"Name\":\"模式\",\"Key\":\"v\",\"Type\":3,\"DefaultValue\":\"AUTO\",\"EnumOptions\":[\"ON\",\"OFF\"]}]", null)]
    [InlineData("\"Encoding\":1,\"FrameHeader\":\"41\",\"Parameters\":[{\"Name\":\"模式\",\"Key\":\"v\",\"Type\":4,\"DefaultValue\":\"66\",\"EnumMap\":[{\"Label\":\"甲\",\"Value\":65},{\"Label\":\"乙\",\"Value\":66}]}]", "AB")]
    [InlineData("\"Encoding\":1,\"FrameHeader\":\"41\",\"Parameters\":[{\"Name\":\"模式\",\"Key\":\"v\",\"Type\":4,\"DefaultValue\":\"67\",\"EnumMap\":[{\"Label\":\"甲\",\"Value\":65},{\"Label\":\"乙\",\"Value\":66}]}]", null)]
    public Task DropdownDefault_FollowsTheSameRuleInEveryEncoding(string command, string? expected) => WpfTestHost.RunAsync(async () =>
    {
        foreach (var import in new[] { false, true })
        {
            using var files = new TempDatabase();
            await using var app = await LoadSingleCommandAsync(files, import, command);
            await using var device = new RecordingConnection();
            app.Bus.PublishConnectionChanged(device);
            await SendAndCheckAsync(app.Commands, device, expected, "模式", "重新选择");
            app.Bus.PublishConnectionChanged(null);
        }
    });

    /// <summary>旧库里的空白选项：选中它时不发送，不能换成默认值，也不能发它对应的数值。</summary>
    [Theory]
    [InlineData("", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\"\",\"Value\":5}")]
    [InlineData("", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\"\"}")]
    [InlineData(" ", "{\"Label\":\"0\",\"Value\":0},{\"Label\":\" \",\"Value\":5}")]
    public Task BlankChoice_IsNotSentAsTheDefault(string label, string choices) => WpfTestHost.RunAsync(async () =>
    {
        using var files = new TempDatabase();
        await using var app = await LoadSingleCommandAsync(files, false, DatCommand("\"Type\":1,\"DefaultValue\":\"0\",\"EnumMap\":[" + choices + "]"));
        await using var device = new RecordingConnection();
        app.Bus.PublishConnectionChanged(device);
        var parameter = app.Commands.CurrentParameters.Single(p => p.Definition.Key == "mode");
        await SendAndCheckAsync(app.Commands, device, Dat0);
        parameter.Value = label;
        await SendAndCheckAsync(app.Commands, device, null, "模式", "空白");
        parameter.Value = "0";
        await SendAndCheckAsync(app.Commands, device, Dat0);
        app.Bus.PublishConnectionChanged(null);
    });

    /// <summary>内置命令的下拉参数都写明了默认标签，不依赖“找不到就选第一项”。</summary>
    [Fact]
    public void BuiltInDropdowns_StartWithTheirDeclaredDefault()
    {
        var parameters = CommandCatalog.CreateDefault().Groups
            .Concat(ProtocolConfig.CreateZdzC08().Commands).Concat(ProtocolConfig.CreateZdzC08MagneticOnly().Commands)
            .Concat(ProtocolConfig.CreateCct5Gradiometer().Commands).Concat(ProtocolConfig.CreateCtmbs3X2000().Commands)
            .SelectMany(g => g.Commands).SelectMany(c => c.Parameters).Select(p => new CommandParameterBinding(p)).Where(b => b.IsChoice).ToArray();
        Assert.NotEmpty(parameters);
        Assert.All(parameters, b =>
        {
            Assert.Contains(b.Definition.DefaultValue, b.Choices);
            Assert.Equal(b.Definition.DefaultValue, b.Value);
        });
    }

    /// <summary>按原文发送的数字标签只接受普通写法；其他写法会多出一段或提前换行，不发送并说明是哪个字符。</summary>
    [Theory]
    [InlineData(1, "05", 5, Dat05, null)]
    [InlineData(0, "5.0", 5, "GET /23+X122PWZK0000+dat+5.0 /http/1.1\n", null)]
    [InlineData(1, "-3", -3, "GET /22+X122PWZK0000+dat+-3 /http/1.1\n", null)]
    [InlineData(1, "+5", 5, null, "第 1 个字符“+”")]
    [InlineData(2, "5e+0", 5, null, "第 2 个字符“e”")]
    [InlineData(0, "5\n", 5, null, "第 2 个字符换行（LF）")]
    [InlineData(0, "5\r\n", 5, null, "第 2 个字符回车（CR）")]
    [InlineData(0, " 5", 5, null, "第 1 个字符空格")]
    [InlineData(0, "5\t", 5, null, "第 2 个字符制表符")]
    [InlineData(0, "5.", 5, null, "第 2 个字符“.”")]
    [InlineData(2, "1e-35", 0, null, "第 2 个字符“e”")]
    public Task NumericLabel_IsSentAsWrittenOnlyInPlainNotation(int type, string label, long value, string? expected, string? reason) => WpfTestHost.RunAsync(async () =>
    {
        var choices = "{\"Label\":\"实时\",\"Value\":0},{\"Label\":" + System.Text.Json.JsonSerializer.Serialize(label) + ",\"Value\":" + value + "}";
        foreach (var import in new[] { false, true })
        {
            using var files = new TempDatabase();
            await using var app = await LoadSingleCommandAsync(files, import, DatCommand("\"Type\":" + type + ",\"DefaultValue\":\"实时\",\"EnumMap\":[" + choices + "]"));
            await using var device = new RecordingConnection();
            app.Bus.PublishConnectionChanged(device);
            await SendAndCheckAsync(app.Commands, device, Dat0);
            app.Commands.CurrentParameters.Single(p => p.Definition.Key == "mode").Value = label;
            await SendAndCheckAsync(app.Commands, device, expected, "模式", reason ?? "");
            app.Bus.PublishConnectionChanged(null);
        }
    });
}
