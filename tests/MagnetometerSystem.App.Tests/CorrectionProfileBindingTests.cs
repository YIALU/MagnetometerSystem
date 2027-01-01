using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MagnetometerSystem.App.ViewModels;
using MagnetometerSystem.Core.Acquisition;
using MagnetometerSystem.Core.Calibration;
using MagnetometerSystem.Core.Models;
using MagnetometerSystem.Infrastructure.Export;

namespace MagnetometerSystem.App.Tests;

public class CorrectionProfileBindingTests
{
    // 使用与工作台和数据页相同的 ItemsSource / SelectedItem 双向绑定，由真实 STA 调度器处理换源。
    [Theory]
    [InlineData("live")]
    [InlineData("history")]
    [InlineData("batch")]
    public Task RefreshBoundComboBoxes_PreservesOnlyCompatibleSelections(string entry) =>
        WpfTestHost.RunAsync(async () =>
        {
            using var f = await CalibrationWizardTests.Fixture.CreateAsync();
            var engine = new AcquisitionEngine(f.Bus, f.Storage);
            var corrector = new OrthogonalityCorrector();
            var live = new ConnectionViewModel(new JointCorrectionWorkflowTests.FirstFrameFactory(), engine, f.Repository);
            using var history = new HistoryPlaybackViewModel(f.Storage, f.Bus, corrector, f.Repository);
            var batch = new SessionListViewModel(f.Storage, new CsvExporter(f.Storage), engine, corrector, f.Repository);
            var joint = JointCorrectionWorkflowTests.JointProfile();
            var a = new OrthogonalityParams { Unit = "nT", Name = "A" };
            var b = new OrthogonalityParams { Unit = "nT", Name = "B" };
            await f.Repository.SaveOrthogonalityProfileAsync(joint);
            await f.Repository.SaveOrthogonalityProfileAsync(a);
            await f.Repository.SaveOrthogonalityProfileAsync(b);

            (object, string, string, string, string, string, Func<Task>) source =
                entry switch
                {
                    "live" => (live, nameof(live.AvailableOrthogonalityProfiles), nameof(live.ActiveOrthogonalityProfile),
                        nameof(live.SecondOrthogonalityProfile), nameof(live.FirstOrthogonalityChannelsText),
                        nameof(live.SecondOrthogonalityChannelsText), () => live.LoadOrthogonalityProfilesCommand.ExecuteAsync(null)),
                    "history" => (history, nameof(history.AvailableProfiles), nameof(history.SelectedOrthogonalityProfile),
                        nameof(history.SelectedSecondProfile), nameof(history.FirstChannelIndices),
                        nameof(history.SecondChannelIndices), () => history.LoadOrthogonalityProfilesCommand.ExecuteAsync(null)),
                    _ => (batch, nameof(batch.AvailableProfiles), nameof(batch.SelectedCorrectionProfile),
                        nameof(batch.SelectedCorrectionProfileSecond), nameof(batch.FirstCorrectionChannels),
                        nameof(batch.SecondCorrectionChannels), () => batch.LoadCorrectionProfilesCommand.ExecuteAsync(null))
                };
            var (vm, items, first, second, axes1, axes2, refresh) = source;
            ComboBox Bind(string list, string selection)
            {
                var box = new ComboBox { DisplayMemberPath = nameof(OrthogonalityParams.ProfileDisplayName) };
                box.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(list));
                box.SetBinding(ComboBox.SelectedItemProperty, new Binding(selection));
                return box;
            }
            var one = Bind(items, first);
            var two = Bind(nameof(live.IndependentProfiles), second);
            var panel = new StackPanel { DataContext = vm, Children = { one, two } };
            var window = new Window
            {
                Content = panel, Width = 340, Height = 180, Left = -10000, Top = -10000,
                ShowInTaskbar = false, ShowActivated = false
            };
            static OrthogonalityParams Find(ComboBox box, string id) =>
                Assert.Single(box.Items.Cast<OrthogonalityParams>(), p => p.Id == id);
            object? Read(string name) => vm.GetType().GetProperty(name)!.GetValue(vm);
            async Task Reload()
            {
                await refresh();
                await WpfTestHost.PumpAsync();
                Assert.Same(Read(first), one.SelectedItem);
                Assert.Same(Read(second), two.SelectedItem);
                Assert.All(two.Items.Cast<OrthogonalityParams>(), p => Assert.Null(p.Joint));
            }
            try
            {
                window.Show();
                await Reload();
                one.SetCurrentValue(ComboBox.SelectedItemProperty, Find(one, a.Id));
                two.SetCurrentValue(ComboBox.SelectedItemProperty, Find(two, b.Id));
                await WpfTestHost.PumpAsync();
                Assert.Same(Find(one, a.Id), Read(first));
                Assert.Same(Find(two, b.Id), Read(second));
                vm.GetType().GetProperty(axes1)!.SetValue(vm, "0,2,4");
                vm.GetType().GetProperty(axes2)!.SetValue(vm, "1,3,5");
                b.Offset[0] = 9;
                await f.Repository.SaveOrthogonalityProfileAsync(b);
                await Reload();
                Assert.Same(Find(one, a.Id), one.SelectedItem);
                Assert.Same(Find(two, b.Id), two.SelectedItem);
                Assert.Equal(9, Find(two, b.Id).Offset[0]);
                Assert.Equal("0,2,4", Read(axes1));
                Assert.Equal("1,3,5", Read(axes2));

                one.SetCurrentValue(ComboBox.SelectedItemProperty, Find(one, joint.Id));
                await WpfTestHost.PumpAsync();
                await Reload();
                Assert.Same(Find(one, joint.Id), one.SelectedItem);
                Assert.Null(two.SelectedItem);
                await f.Repository.DeleteOrthogonalityProfileAsync(joint.Id);
                await Reload();
                Assert.Null(one.SelectedItem);
                Assert.Equal(2, two.Items.Count);
            }
            finally { window.Close(); }
        });
}
