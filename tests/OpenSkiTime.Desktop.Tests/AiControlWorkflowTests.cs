using System.IO.Pipes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task AiControlRequiresOptInAndDisablingItRemovesTheListenerAndLocalConsent()
    {
        var root = AuditFolder();
        try
        {
            var preferences = new UiPreferencesStore(root);
            preferences.SaveTimingDetails(true);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            MainViewModel WindowModel() => new(workspace, new AuditFileDialogs(), recentSeriesStore: new(root),
                timingPreferencesStore: new(root), reportDefaultsStore: new(root), uiPreferencesStore: preferences);
            using (var vm = WindowModel())
            {
                vm.LoadUiPreferences();
                Assert.False(vm.AiControlEnabled);
                Assert.False(Directory.Exists(InstanceRecord.Folder(root)));
                var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
                window.Show();
                try
                {
                    vm.SelectedSettingsTab = Array.IndexOf(MainWindow.SettingsTabs, "AI control");
                    await vm.ShowSettingsCommand.ExecuteAsync(null);
                    window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                    var button = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "ToggleAiControlButton");
                    Assert.True(button.IsEffectivelyVisible);
                    Assert.Same(vm.ToggleAiControlCommand, button.Command);
                    await vm.ToggleAiControlCommand.ExecuteAsync(null);
                    Assert.True(vm.AiControlEnabled);
                    var record = Assert.Single(InstanceRecord.ReadAll(root));
                    Assert.Contains(record.Instance.ToString(), vm.AiControlInstance, StringComparison.Ordinal);
                    Assert.True(preferences.Load().AiControl);
                    await using var client = new NamedPipeClientStream(".", record.Pipe, PipeDirection.InOut,
                        PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await client.ConnectAsync(timeout.Token);
                    var wire = new MessageChannel(client);
                    var json = ControlJson.Default;
                    await wire.WriteAsync(new(record.Protocol, record.Instance, ControlProtocol.Build, "cli", "test", "1"),
                        json.ControlHello, 4096, timeout.Token);
                    var welcome = await wire.ReadAsync(json.ControlWelcome, 4096, TimeSpan.FromSeconds(3), timeout.Token);
                    Assert.Null(welcome!.Error);
                    await wire.WriteAsync(new(Guid.NewGuid(), "app.status"), json.ControlRequest, 4096, timeout.Token);
                    var reply = await wire.ReadAsync(json.ControlReply, 4096, TimeSpan.FromSeconds(3), timeout.Token);
                    Assert.Equal(record.Instance, reply!.Result!.Value.GetProperty("instance").GetGuid());
                }
                finally { window.Close(); }
            }
            Assert.Empty(InstanceRecord.ReadAll(root));
            using var reopened = WindowModel();
            reopened.LoadUiPreferences();
            Assert.True(reopened.AiControlEnabled);
            await reopened.ToggleAiControlCommand.ExecuteAsync(null);
            Assert.False(reopened.AiControlEnabled);
            Assert.Empty(InstanceRecord.ReadAll(root));
            Assert.False(preferences.Load().AiControl);
            Assert.True(preferences.Load().TimingDetails);
            using var last = WindowModel();
            last.LoadUiPreferences();
            Assert.False(last.AiControlEnabled);
        }
        finally { Directory.Delete(root, true); }
    }
}
