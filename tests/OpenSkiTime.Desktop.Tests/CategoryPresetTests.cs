using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task CategoryRulesFileAppliesOnlyReviewedRulesAndLeavesLocalSetsAlone()
    {
        var root = Directory.CreateTempSubdirectory("ost-category-file-");
        try
        {
            var local = root.FullName;
            var path = Path.Combine(local, "race.ost");
            var file = Path.Combine(local, "FAM.ostrules");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Synthetic event", "Test", "Club", new(2026, 12, 1), new(2026, 12, 1), "FIN", "2026/27"));
            var junior = new CategoryRuleValues("Junior", 2009, 2010, Gender.Female, 1);
            var fam = new CategoryRuleValues("N16–29", 1998, 2011, Gender.Female, 2);
            var saved = await workspace.SaveCategoryRuleAsync(null, junior, series.Revision);
            await workspace.SaveDeskRowAsync(null, new("SYNTHETIC", "Racer", 2009, null, "FIN", "Club", Gender.Female), null, false, null, saved.Revision);
            var store = new CategoryRulePresetStore(local);
            await store.SaveAsync([junior], "FAM");
            var dialogs = new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak", ExportPath = file };
            using var vm = new DesktopViewModels(workspace, dialogs, categoryRulePresetStore: store, recentSeriesStore: new(local), fisStore: new(local));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
            var desk = vm.Competitors;
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
            window.Show();
            try
            {
                Assert.Same(desk.SaveCategoryRulesFileCommand, window.FindControl<Button>("SaveCategoryRulesFileButton")!.Command);
                Assert.Same(desk.LoadCategoryRulesFileCommand, window.FindControl<Button>("LoadCategoryRulesFileButton")!.Command);
                desk.CategoryPresetName = "Junior";
                await desk.SaveCategoryRulesFileCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.Equal("Junior.ostrules", dialogs.CategoryFileName);
                var original = await File.ReadAllBytesAsync(file);
                Assert.Equal(junior, Assert.Single(CategoryRuleFile.Read(original, 2026)));
                Assert.DoesNotContain("SYNTHETIC", await File.ReadAllTextAsync(file), StringComparison.OrdinalIgnoreCase);
                dialogs.ExportPath = path;
                await desk.SaveCategoryRulesFileCommand.ExecuteAsync(null);
                Assert.True(vm.Window.IsError);
                dialogs.ExportPath = file;
                await File.WriteAllTextAsync(file, "previous");
                await desk.SaveCategoryRulesFileCommand.ExecuteAsync(null); // cancel replacement
                Assert.Equal("previous", await File.ReadAllTextAsync(file));
                dialogs.ConfirmRulesFile = async name =>
                {
                    Assert.Equal("FAM.ostrules", name);
                    await File.WriteAllTextAsync(file, "modified"); // same length as the file shown for confirmation
                    return true;
                };
                await desk.SaveCategoryRulesFileCommand.ExecuteAsync(null);
                Assert.True(vm.Window.IsError);
                Assert.Equal("modified", await File.ReadAllTextAsync(file));
                dialogs.ConfirmRulesFile = _ => Task.FromResult(true);
                using (var otherWindow = CategoryRuleFile.TryReserveDestination(file))
                {
                    Assert.NotNull(otherWindow);
                    await desk.SaveCategoryRulesFileCommand.ExecuteAsync(null);
                    Assert.True(vm.Window.IsError);
                    Assert.Equal("modified", await File.ReadAllTextAsync(file));
                }
                await desk.SaveCategoryRulesFileCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.False(File.Exists(file + ".lock"));
                Assert.Equal(original, await File.ReadAllBytesAsync(file));
                var revision = (await workspace.ReadAsync()).Revision;
                await File.WriteAllTextAsync(file, "{}");
                await desk.LoadCategoryRulesFileCommand.ExecuteAsync(null);
                Assert.True(vm.Window.IsError);
                await File.WriteAllBytesAsync(file, CategoryRuleFile.Write([fam], 2026));
                await desk.LoadCategoryRulesFileCommand.ExecuteAsync(null); // cancel
                Assert.Equal(revision, (await workspace.ReadAsync()).Revision);
                desk.CategoryLabel = "Draft";
                await desk.LoadCategoryRulesFileCommand.ExecuteAsync(null);
                Assert.True(vm.Window.IsError);
                Assert.Equal("Draft", desk.CategoryLabel);
                desk.NewCategoryRuleCommand.Execute(null);
                dialogs.ReviewRules = async preview =>
                {
                    Assert.True(preview.CanApply);
                    dialogs.RulesPickerFailure = new IOException("Choose a local file.");
                    await preview.ChooseOtherFileCommand.ExecuteAsync(null);
                    Assert.Equal("Choose a local file.", preview.Status);
                    Assert.Null(preview.Source);
                    Assert.Empty(preview.Changes);
                    Assert.False(preview.CanApply);
                    dialogs.RulesPickerFailure = null;
                    await preview.ChooseOtherFileCommand.ExecuteAsync(null);
                    Assert.True(preview.CanApply);
                    Assert.Contains(preview.Changes, x => x.Field == junior.Label && x.New.Length == 0);
                    Assert.Contains(preview.Changes, x => x.Field == fam.Label && x.New.Contains("1998", StringComparison.Ordinal));
                    await File.WriteAllBytesAsync(file, original); // The accepted preview wins even if the file changes.
                    return true;
                };
                await desk.LoadCategoryRulesFileCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.Equal(fam.Label, Assert.Single(desk.VisibleCompetitors, x => !x.IsPlaceholder).Category);
                Assert.Equal(fam, Assert.Single((await workspace.ReadCompetitorDeskAsync()).Categories).Values);
                Assert.Equal(junior, Assert.Single(await store.LoadAsync("FAM")));
                Assert.Equal("FAM", desk.CategoryPresetName);
            }
            finally { window.Close(); }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task NamedCategoryPresetsPreserveLegacyRulesAndRejectStaleOrDamagedCopies()
    {
        var root = Directory.CreateTempSubdirectory("ost-category-");
        try
        {
            var file = Path.Combine(root.FullName, "category-rules.json");
            CategoryRuleValues[] legacy = [new("Original", 2000, 2002, null, 0)];
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { Version = 1, Rules = legacy }));
            var store = new CategoryRulePresetStore(root.FullName);
            Assert.Equal(legacy, await store.LoadAsync());
            CategoryRuleValues[] other = [new("Open", 1998, 2011, Gender.Female, 1)];
            await store.SaveAsync(other, " FAM ");
            var another = new CategoryRulePresetStore(root.FullName);
            await another.SaveAsync(legacy, "ES-Alppi");
            await store.SaveAsync(legacy, "fam", other);
            await Assert.ThrowsAsync<SeriesConflictException>(() => another.SaveAsync(other, "FAM", other));
            await Assert.ThrowsAsync<DomainValidationException>(() => another.SaveAsync(other, " "));
            await Assert.ThrowsAsync<DomainValidationException>(() => another.SaveAsync([null!], "Broken"));
            await Assert.ThrowsAsync<DomainValidationException>(() => another.LoadAsync("Unknown"));
            Assert.Equal(["ES-Alppi", "FAM", "Saved rules"], (await another.ReadAsync()).Select(x => x.Name));
            Assert.Equal(legacy, await another.LoadAsync("FAM"));
            Assert.Equal(legacy, await another.LoadAsync());
            var damaged = JsonSerializer.Serialize(new { Version = 2, Sets = new[]
                { new CategoryRulePreset("FAM", legacy), new CategoryRulePreset("fam", other) } });
            await File.WriteAllTextAsync(file, damaged);
            await Assert.ThrowsAsync<DomainValidationException>(() => store.SaveAsync(legacy, "Junior"));
            Assert.Equal(damaged, await File.ReadAllTextAsync(file));
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task CategoryPresetPickerKeepsOverlappingClassesSeparateAndConfirmsReplacement()
    {
        var root = Directory.CreateTempSubdirectory("ost-category-");
        try
        {
            var local = root.FullName;
            var path = Path.Combine(local, "race.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Test", "Test", "Club", new(2026, 12, 1), new(2026, 12, 1), "FIN", "2026/27"));
            var junior = await workspace.SaveCategoryRuleAsync(null, new("Junior", 2009, 2010, Gender.Female, 0), series.Revision);
            await workspace.SaveDeskRowAsync(null, new("TEST", "Racer", 2009, null, "FIN", "Club", Gender.Female), null, false, null, junior.Revision);
            var store = new CategoryRulePresetStore(local);
            await store.SaveAsync([new("N16-29", 1998, 2011, Gender.Female, 0)], "FAM");
            var dialogs = new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" };
            using var vm = new DesktopViewModels(workspace, dialogs, categoryRulePresetStore: store, recentSeriesStore: new(local), fisStore: new(local));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Navigation.ShowCompetitorsCommand.ExecuteAsync(null);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800, WindowState = WindowState.Normal };
            window.Show();
            try
            {
                var desk = vm.Competitors;
                window.FindControl<Expander>("CategoryRulesSection")!.IsExpanded = true;
                await WaitTimingAsync(vm, () => desk.CategoryPresetNames.Contains("FAM"));
                var picker = window.FindControl<ComboBox>("CategoryPresetPicker")!;
                picker.Text = "ES-Alppi";
                await desk.SaveCategoryRulesPresetCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                Assert.Equal("Junior", Assert.Single(await store.LoadAsync("ES-Alppi")).Label);
                string Category() => Assert.Single(desk.VisibleCompetitors, x => !x.IsPlaceholder).Category;
                ChooseInOpenList(window, picker, "FAM");
                Assert.Equal("Junior", Category());
                string? asked = null;
                dialogs.ConfirmReplaceCategoryPreset = name => { asked = name; return Task.FromResult(false); };
                await desk.SaveCategoryRulesPresetCommand.ExecuteAsync(null);
                Assert.Equal("FAM", asked);
                await desk.LoadCategoryRulesPresetCommand.ExecuteAsync(null);
                Assert.Equal("N16-29", Category());
                ChooseInOpenList(window, picker, "ES-Alppi");
                await desk.LoadCategoryRulesPresetCommand.ExecuteAsync(null);
                Assert.Equal("Junior", Category());
                Assert.Equal("Junior", Assert.Single((await workspace.ReadCompetitorDeskAsync()).Categories).Values.Label);
                ChooseInOpenList(window, picker, "FAM");
                desk.CategoryLabel = "Unsaved";
                await desk.LoadCategoryRulesPresetCommand.ExecuteAsync(null);
                Assert.True(vm.Window.IsError);
                Assert.Equal("Unsaved", desk.CategoryLabel);
                Assert.Equal("Junior", Category());
                desk.NewCategoryRuleCommand.Execute(null);
                dialogs.ConfirmReplaceCategoryPreset = _ => Task.FromResult(true);
                await desk.SaveCategoryRulesPresetCommand.ExecuteAsync(null);
                Assert.Equal("Junior", Assert.Single(await store.LoadAsync("FAM")).Label);
            }
            finally { window.Close(); }
        }
        finally { root.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("cli")]
    [InlineData("mcp")]
    public async Task CategoryPresetAndFileRoundTripViaCliAndMcpRequiresApproval(string channel)
    {
        var root = Directory.CreateTempSubdirectory("ost-category-");
        try
        {
            var local = Path.Combine(root.FullName, "local");
            var path = Path.Combine(root.FullName, "test.ost");
            var preferences = new UiPreferencesStore(local);
            preferences.SaveAiControl(true, true);
            var store = new CategoryRulePresetStore(local);
            await store.SaveAsync([new("Junior", 2009, 2010, null, 0)], "ES-Alppi");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Test", "Test", "Club", new(2026, 12, 1), new(2026, 12, 1), "FIN", "2026/27"));
            await workspace.SaveCategoryRuleAsync(null, new("Open", 1998, 2011, null, 0), series.Revision);
            using var vm = new DesktopViewModels(workspace, new AuditFileDialogs { OpenPath = path }, uiPreferencesStore: preferences,
                categoryRulePresetStore: store, recentSeriesStore: new(local), backupPreferencesStore: new(local), fisStore: new(local));
            vm.AuditTrail.LoadUiPreferences();
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await using var client = new RaceClient(local, channel);
            await client.InitializeAsync();
            async Task Copy(string command, string name)
            {
                var read = await client.CallAsync("categories.preset", new { name });
                var args = new { request_id = Guid.NewGuid(), name, basis = read.Basis };
                await client.CallAsync(command, args with { request_id = Guid.NewGuid(), name = "Another" }, expectedError: ControlErrors.Conflict);
                await client.CallAsync(command, args, expectApproval: true);
                vm.Control.RefreshApproval();
                Assert.Contains(name, vm.Control.Approval!.Preview, StringComparison.Ordinal);
                await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
                await client.CallAsync("requests.wait", new { args.request_id, seconds = 10 });
            }
            await Copy("categories.store", "FAM");
            var file = Path.Combine(root.FullName, "FAM.ostrules");
            var export = new { request_id = Guid.NewGuid(), path = file, basis = (await client.CallAsync("categories.list", new { })).Basis };
            await client.CallAsync("categories.export", export);
            Assert.Equal("Open", Assert.Single(CategoryRuleFile.Read(await File.ReadAllBytesAsync(file), 2026)).Label);
            await client.CallAsync("categories.export", export with { request_id = Guid.NewGuid() }, expectedError: ControlErrors.Blocked);
            var replace = export with { request_id = Guid.NewGuid() };
            await client.CallAsync("categories.replace", replace, expectApproval: true);
            vm.Control.RefreshApproval();
            await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
            await client.CallAsync("requests.wait", new { replace.request_id, seconds = 10 });
            var names = await client.CallAsync("categories.presets", new { });
            Assert.Equal(["ES-Alppi", "FAM"], names.Result!.Value.EnumerateArray().Select(x => x.GetString()));
            await Copy("categories.load", "ES-Alppi");
            Assert.Equal("Junior", Assert.Single((await workspace.ReadCompetitorDeskAsync()).Categories).Values.Label);
            Assert.Equal("Open", Assert.Single(await store.LoadAsync("FAM")).Label);
            var preview = await client.CallAsync("copy.preview", new { part = "CategoryRules", path = file });
            var apply = new { request_id = Guid.NewGuid(), part = "CategoryRules", path = file, basis = preview.Basis };
            await client.CallAsync("copy.apply", apply, expectApproval: true);
            vm.Control.RefreshApproval();
            Assert.Contains("FAM.ostrules", vm.Control.Approval!.Preview, StringComparison.Ordinal);
            await vm.Control.ApproveRequestCommand.ExecuteAsync(vm.Control.Approval);
            await client.CallAsync("requests.wait", new { apply.request_id, seconds = 10 });
            Assert.Equal("Open", Assert.Single((await workspace.ReadCompetitorDeskAsync()).Categories).Values.Label);
            await vm.Window.PrepareWindowCloseAsync();
        }
        finally { root.Delete(true); }
    }
}
