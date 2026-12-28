using System.IO.Pipes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
    public async Task AiControlApprovalLeavesKeysWithTheEditorAndDisablingChangesLapsesTheRequest()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            var preferences = new UiPreferencesStore(root);
            preferences.SaveAiControl(true);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 10, 3);
            var series = await workspace.CreateAsync(Path.Combine(root, "race.ost"), new("Test", "Test", "Test", date, date, "FIN", "2026/27"));
            using var vm = new MainViewModel(workspace, new AuditFileDialogs(), uiPreferencesStore: preferences,
                recentSeriesStore: new(root), backupPreferencesStore: new(root));
            vm.LoadUiPreferences();
            Assert.True(vm.AiControlEnabled);
            Assert.Null(vm.Requests);
            await vm.ToggleAiChangesCommand.ExecuteAsync(null);
            Assert.True(preferences.Load().AiChanges);
            Assert.False(preferences.Load().SkipAiApprovals);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
            window.Show();
            try
            {
                var editor = window.FindControl<TextBox>("SeriesStartDateInput")!;
                Assert.True(editor.Focus());
                var record = Assert.Single(InstanceRecord.ReadAll(root));
                var hello = new ControlHello(record.Protocol, record.Instance, ControlProtocol.Build, "cli", "Client", "1");
                var id = Guid.NewGuid();
                var reply = await vm.Requests!.SubmitAsync(hello, new(id, "test.edit", System.Text.Json.JsonSerializer.SerializeToElement(new { series.Id })),
                    _ => Task.FromResult(new PreparedChange(new(workspace.Session.Generation, series.Id), RiskClass.Approval,
                        "Test change", "Test preview", "one", new(EditorKind.Series), (_, _) => throw new InvalidOperationException())));
                Assert.Equal(ControlErrors.ApprovalRequired, reply.Error!.Code);
                vm.RefreshApproval();
                window.UpdateLayout();
                var card = vm.Approval!;
                Assert.True(editor.IsFocused);
                foreach (var name in new[] { "ApproveRequestButton", "RejectRequestButton" })
                {
                    var button = window.FindControl<Button>(name)!;
                    Assert.True(button.IsEffectivelyVisible);
                    Assert.False(button.Focusable);
                    Assert.False(button.IsTabStop);
                    Assert.Same(card, button.CommandParameter);
                }
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                Assert.Same(card, vm.Approval);
                Assert.Equal(RequestEvent.ApprovalAsked, (await workspace.FindRequestAsync(id))!.Last);
                await vm.ToggleAiApprovalsCommand.ExecuteAsync(null);
                Assert.True(preferences.Load().SkipAiApprovals);
                Assert.Same(card, vm.Requests.First);
                await vm.ToggleAiChangesCommand.ExecuteAsync(null);
                Assert.Null(vm.Approval);
                Assert.Null(vm.Requests);
                Assert.True(vm.AiControlEnabled);
                Assert.False(preferences.Load().SkipAiApprovals);
                Assert.Equal(RequestEvent.Lapsed, (await workspace.FindRequestAsync(id))!.Last);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlDoesNotSaveConsentWhenTheDiscoveryFolderIsBlocked()
    {
        var root = AuditFolder();
        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(InstanceRecord.Folder(root), "Unavailable");
            var preferences = new UiPreferencesStore(root);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new MainViewModel(workspace, new AuditFileDialogs(), uiPreferencesStore: preferences);
            await vm.ToggleAiControlCommand.ExecuteAsync(null);
            Assert.False(vm.AiControlEnabled);
            Assert.False(preferences.Load().AiControl);
            Assert.Contains("Could not start", vm.AiControlStatus, StringComparison.Ordinal);
            File.Delete(InstanceRecord.Folder(root));
            await vm.ToggleAiControlCommand.ExecuteAsync(null);
            Assert.True(vm.AiControlEnabled);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task AiControlRequiresOptInAndDisablingItRemovesTheListenerAndLocalConsent()
    {
        var root = AuditFolder();
        try
        {
            var preferences = new UiPreferencesStore(root);
            preferences.SaveTimingDetails(true);
            var catalog = new FakeDeviceCatalog();
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            MainViewModel WindowModel() => new(workspace, new AuditFileDialogs(), recentSeriesStore: new(root),
                timingPreferencesStore: new(root), reportDefaultsStore: new(root), uiPreferencesStore: preferences, deviceCatalog: catalog);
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
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    async Task<System.Text.Json.JsonElement> Read(string name)
                    {
                        await using var client = new NamedPipeClientStream(".", record.Pipe, PipeDirection.InOut,
                            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                        await client.ConnectAsync(timeout.Token);
                        var wire = new MessageChannel(client);
                        var json = ControlJson.Default;
                        await wire.WriteAsync(new(record.Protocol, record.Instance, ControlProtocol.Build, "cli", "test", "1"),
                            json.ControlHello, 4096, timeout.Token);
                        var welcome = await wire.ReadAsync(json.ControlWelcome, 4096, TimeSpan.FromSeconds(3), timeout.Token);
                        Assert.Null(welcome!.Error);
                        await wire.WriteAsync(new(Guid.NewGuid(), name), json.ControlRequest, 4096, timeout.Token);
                        var reply = await wire.ReadAsync(json.ControlReply, 4096, TimeSpan.FromSeconds(3), timeout.Token);
                        Assert.Null(reply!.Error);
                        return reply.Result!.Value;
                    }
                    var alge = new TimingConnection(TimingSourceType.AlgeResults) { AlgeUsername = "Synthetic account", AlgeDeviceId = "4711" };
                    new TimingPreferencesStore(root).Save(new([new(TimingRole.Start, alge, 0), new(TimingRole.Finish, alge, 1)]));
                    var settings = Path.Combine(root, "timing-roles.json");
                    var before = File.ReadAllBytes(settings);
                    Assert.Equal(record.Instance, (await Read("app.status")).GetProperty("instance").GetGuid());
                    var savedDevices = await Read("devices.list");
                    Assert.Equal("COM3", savedDevices.GetProperty("ports")[0].GetString());
                    catalog.Ports.Clear();
                    Assert.Empty((await Read("devices.list")).GetProperty("ports").EnumerateArray());
                    var devices = savedDevices.GetProperty("devices");
                    Assert.Equal(2, devices.GetArrayLength());
                    Assert.DoesNotContain("Synthetic account", devices.GetRawText(), StringComparison.Ordinal);
                    Assert.DoesNotContain("4711", devices.GetRawText(), StringComparison.Ordinal);
                    Assert.False(devices[0].GetProperty("receiving").GetBoolean());
                    Assert.Equal(before, File.ReadAllBytes(settings));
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
