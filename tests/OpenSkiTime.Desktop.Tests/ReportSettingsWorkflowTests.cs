using System.Net;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    // About is always the last tab.
    private static readonly string[] s_reportSettingsTabs = ["API keys", "Timing devices", "Timing report", "Live timing", "Backups", "AI control", "About"];
    private static readonly string[] s_reportSettingsCalls = ["equipment", "upload", "upload"];
    [Fact]
    public void CloudDeviceCannotBeReusedAsAnIndependentTimingSystem()
    {
        var date = new DateOnly(2026, 10, 3);
        var left = new CaptureOptions("MT1 · ALGE Results", "synthetic A", date,
            StartDeviceId: "100", FinishDeviceId: "101");
        var right = new CaptureOptions("MT1 · ALGE Results", "synthetic B", date,
            StartDeviceId: "200", FinishDeviceId: "100");
        Assert.True(TimingViewModel.SameLocalTimingEndpoint(left, right));
        Assert.True(TimingViewModel.SameLocalTimingEndpoint(right, left));
        Assert.False(TimingViewModel.SameLocalTimingEndpoint(left, right with { FinishDeviceId = "201" }));
    }

    [Fact]
    public void EditingSerialPreservesHomologationEvidenceWhileChangingIdentityRequiresNewLookup()
    {
        var device = new TimingReportDevice("Synthetic", "Timer", "123", "SYN.1")
            { ValidUntilSeason = 2028, HomologationRetrievedAt = DateTimeOffset.UnixEpoch };
        var editor = new TimingReportDeviceEditor("A", 1);
        editor.Load(device); editor.Serial = "456";
        Assert.Equal(2028, editor.Values.ValidUntilSeason);
        Assert.Equal(DateTimeOffset.UnixEpoch, editor.Values.HomologationRetrievedAt);
        editor.Homologation = "SYN.2";
        Assert.Null(editor.Values.ValidUntilSeason); Assert.Null(editor.Values.HomologationRetrievedAt);
        editor.Load(device); editor.Model = "Other timer";
        Assert.Null(editor.Values.ValidUntilSeason);
        editor.Load(device); editor.Brand = "Other maker";
        Assert.Null(editor.Values.ValidUntilSeason);
    }
    [AvaloniaFact]
    public void EquipmentRowsOfferBrandsOfTheirTypeAndThenOnlyThatBrandsModels()
    {
        FisTimingDevice Device(int id, string model, string code, string company, int category, bool valid = true)
            => new(id, model, code, 2031, id, company, category, category switch { 1 => "Timer", 10 => "Start gate", 15 => "Start door", _ => "Photo cell" }, null, null, valid);
        var retrieved = new DateTimeOffset(2026, 10, 5, 15, 21, 0, TimeSpan.Zero);
        var catalogue = new[] { Device(1, "Synthetic Timer 2", "SYA.002", "SYNTH A", 1), Device(2, "Synthetic Timer 1", "SYA.001", "SYNTH A", 1),
            Device(3, "Other Timer", "SYB.001", "SYNTH B", 1), Device(4, "Synthetic Gate", "SYA.G1", "SYNTH A", 10),
            Device(5, "Synthetic Door", "SYC.D1", "SYNTH C", 15), Device(6, "Synthetic Cell", "SYA.C1", "SYNTH A", 20),
            Device(7, "Synthetic Timer 0", "SYA.000", "SYNTH A", 1, valid: false) };
        var timer = new TimingReportDeviceEditor("Timer A", 1);
        var gate = new TimingReportDeviceEditor("Start gate", 10, 15);
        timer.SetCatalogue(catalogue, retrieved); gate.SetCatalogue(catalogue, retrieved);
        Assert.Equal(["SYNTH A", "SYNTH B"], timer.BrandChoices);
        Assert.Equal(["SYNTH A", "SYNTH C"], gate.BrandChoices);

        // The real Settings view, on its Timing report tab, with only the equipment rows bound.
        var window = new Window { Width = 1200, Height = 800, Content = new SettingsView { DataContext = new { ReportDefaultDevices = new[] { timer }, SelectedSettingsTab = 2 } } };
        window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
        var grid = window.GetVisualDescendants().OfType<DataGrid>().Single(x => x.Name == "ReportEquipmentDefaultsGrid");
        try
        {
            var brandBox = grid.GetVisualDescendants().OfType<ComboBox>().Single(x => x.Name == "ReportEquipmentBrandBox");
            var modelBox = grid.GetVisualDescendants().OfType<ComboBox>().Single(x => x.Name == "ReportEquipmentModelBox");
            timer.Serial = "SERIAL-1";
            ChooseInOpenList(window, brandBox, "SYNTH A");
            Assert.Equal("SYNTH A", timer.Brand);
            // Only the chosen brand's timers, valid models first.
            Assert.Equal(["Synthetic Timer 1", "Synthetic Timer 2", "Synthetic Timer 0"], modelBox.Items.Cast<TimingDeviceModelChoice>().Select(x => x.Device.Name));
            ChooseInOpenList(window, modelBox, timer.ModelChoices[1]);
            Assert.Equal(new TimingReportDevice("SYNTH A", "Synthetic Timer 2", "SERIAL-1", "SYA.002") { ValidUntilSeason = 2031, HomologationRetrievedAt = retrieved }, timer.Values);
            Assert.Equal("Synthetic Timer 2", modelBox.Text);
            Assert.Equal("2031", timer.Validity);

            // Typing a model by hand keeps it as manual, unverified equipment.
            modelBox.Text = "Hand-entered timer"; Dispatcher.UIThread.RunJobs();
            Assert.Equal("Hand-entered timer", timer.Model);
            Assert.Equal("Manual / unverified", timer.Validity);
            timer.Brand = "";
            Dispatcher.UIThread.RunJobs();
            ChooseInOpenList(window, modelBox, timer.ModelChoices.Single(x => x.Device.CompanyName == "SYNTH B"));
            Assert.Equal("SYNTH B", timer.Brand);
            Assert.Equal("Other Timer", timer.Model);
            Assert.Single(timer.ModelChoices);
        }
        finally { window.Close(); }

        // A brand that is only part of a catalogue maker's name still narrows the models; no brand lists them all.
        timer.Brand = "synth b";
        Assert.Equal(["Other Timer"], timer.ModelChoices.Select(x => x.Device.Name));
        timer.Brand = "";
        Assert.Equal(4, timer.ModelChoices.Count);
        gate.Brand = "SYNTH C";
        Assert.Equal(["Synthetic Door"], gate.ModelChoices.Select(x => x.Device.Name));
    }

    [Theory]
    [InlineData("Timy 2/3 · USB", "Timy USB A", "Timy 2/3 · USB", "Timy USB B", false)]
    [InlineData("Timy 2/3 · USB", "Timy USB A", "Timy 2/3 · USB", "Timy USB A", true)]
    [InlineData("Timy 2/3 · USB", "Timy USB", "Timy 2/3 · USB", "Timy USB B", true)]
    [InlineData("MT1 · USB / serial", "COM3", "MT1 · USB / serial", "com3", true)]
    [InlineData("MT1 · USB / serial", "COM3", "MT1 · USB / serial", "COM4", false)]
    public void DeviceOwnershipDetectionWorksInBothConnectionOrders(string leftSource, string leftEndpoint,
        string rightSource, string rightEndpoint, bool same)
    {
        var date = new DateOnly(2026, 10, 3);
        var left = new CaptureOptions(leftSource, leftEndpoint, date, 0, 1, false, "test");
        var right = new CaptureOptions(rightSource, rightEndpoint, date, 0, 1, false, "test");
        Assert.Equal(same, TimingViewModel.SameLocalTimingEndpoint(left, right));
        Assert.Equal(same, TimingViewModel.SameLocalTimingEndpoint(right, left));
    }
    [AvaloniaFact]
    public async Task SettingsTabsSaveDefaultsAndTheApiKeyServesEquipmentWhileTheMemberTokenServesBothXmlArtifacts()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-settings", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var calls = new List<string>();
            using var handler = new ReportSettingsHandler(request =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    Assert.Equal("synthetic-shared-key", Assert.Single(request.Headers.GetValues("X-Api-Key")));
                    calls.Add("equipment");
                    return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new[] {
                        new FisTimingDevice(1, "Synthetic Timer", "SYN.001T.26", 2030, 1, "SYNTHETIC", 1, "Timer", 10000, null, true) })) };
                }
                Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
                Assert.Equal("synthetic-member-token", request.Headers.Authorization.Parameter);
                Assert.False(request.Headers.Contains("X-Api-Key"));
                calls.Add("upload");
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new {
                    uuid = Guid.NewGuid(), testMode = true, outcome = "success",
                    summary = new { total = 1, accepted = 0, processed = 1, rejected = 0, isComplete = true },
                    files = new[] { new { fileName = "FIN9991.xml", status = "processed", comments = "Synthetic" } }
                }), Encoding.UTF8, "application/json") };
            });
            using var http = new HttpClient(handler);
            var credentials = new ReportSettingsCredential(); var memberCredentials = new ReportSettingsCredential();
            var defaults = new TimingReportDefaultsStore(root);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, credentials, memberCredentials), informationHttp: http, submissionHttp: http,
                reportDefaultsStore: defaults, timingDeviceCache: new FisTimingDeviceCache(root), recentSeriesStore: new(root));
            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1100, Height = 900 };
            window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            var tabs = window.GetVisualDescendants().OfType<TabControl>().Single();
            Assert.Equal(s_reportSettingsTabs, tabs.Items.OfType<TabItem>().Select(x => x.Header!.ToString()).ToArray());
            // The Settings menu lists the same tabs in the same order, and About opens the last one.
            Assert.Equal(s_reportSettingsTabs, MainWindow.SettingsTabs);
            Assert.Equal(SettingsViewModel.AboutSettingsTab, s_reportSettingsTabs.Length - 1);
            var keyBox = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "FisApiKeyInputBox");
            keyBox.Focus(); window.KeyTextInput("synthetic-shared-key"); Dispatcher.UIThread.RunJobs();
            Assert.Equal("synthetic-shared-key", vm.Competitors.FisApiKeyInput);
            PressSettingsControl(window, window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Save key")));
            Assert.Equal("synthetic-shared-key", credentials.Read()); Assert.Equal("", vm.Competitors.FisApiKeyInput);
            // The FIS Member Section token is a separate credential: saving it never touches the public API key.
            Assert.Null(memberCredentials.Read());
            var tokenBox = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "FisMemberTokenInputBox");
            tokenBox.Focus(); window.KeyTextInput("synthetic-member-token"); Dispatcher.UIThread.RunJobs();
            PressSettingsControl(window, window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Save token")));
            Assert.Equal("synthetic-member-token", memberCredentials.Read()); Assert.Equal("", vm.Competitors.FisMemberTokenInput);
            Assert.Equal("synthetic-shared-key", credentials.Read());
            await vm.Settings.RefreshTimingDeviceHomologationsCommand.ExecuteAsync(null);
            vm.Settings.ReportDefaultDevices[0].Brand = "SYNTHETIC";
            vm.Settings.ReportDefaultDevices[0].SelectedModel = Assert.Single(vm.Settings.ReportDefaultDevices[0].ModelChoices);
            Assert.Equal("SYN.001T.26", vm.Settings.ReportDefaultDevices[0].Homologation);
            tabs.SelectedIndex = 2; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.Contains(window.GetVisualDescendants().OfType<DataGrid>(), x => x.Name == "ReportEquipmentDefaultsGrid" && x.IsEffectivelyVisible);
            vm.Settings.ReportDefaultChief.LastName = "synthetic chief"; vm.Settings.ReportDefaultChief.Nation = "fin";
            vm.Settings.ReportDefaultTimekeeper.LastName = "synthetic timekeeper";
            PressSettingsControl(window, window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Save report defaults")));
            Assert.Equal("SYNTHETIC CHIEF", defaults.Load().ChiefOfTiming.LastName);
            Assert.Equal("FIN", vm.Settings.ReportDefaults.ChiefOfTiming.Nation);
            Assert.Equal("SYN.001T.26", defaults.Load().TimerA.Homologation);
            Assert.Equal(2030, defaults.Load().TimerA.ValidUntilSeason);
            Assert.NotNull(defaults.Load().TimerA.HomologationRetrievedAt);
            var approval = new ApprovedResult(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), null,
                "synthetic", DateTimeOffset.UnixEpoch, "Synthetic", "FIN9991.xml", Encoding.UTF8.GetBytes("<Synthetic />"), 1m, 1m);
            var results = await vm.Results.UploadApprovedFisArtifactTestAsync(new(approval.Id, approval.XmlFileName, approval.Xml));
            Assert.Equal(1, results.Submission.Summary.Processed);
            await vm.Results.UploadApprovedFisArtifactTestAsync(new(Guid.NewGuid(), "FIN9991.timing.xml", Encoding.UTF8.GetBytes("<Synthetic />")));
            Assert.Equal(s_reportSettingsCalls, calls);
            tabs.SelectedIndex = 1; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Add B Clock") && x.IsEffectivelyVisible);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Connect backup"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<DataGrid>(), x => x.Name == "ReportEquipmentDefaultsGrid" && x.IsEffectivelyVisible);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Save report defaults") && x.IsEffectivelyVisible);
            window.Close();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task XmlSubmissionNeedsTheMemberTokenAndNeverSendsThePublicApiKey()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-settings-token", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var requests = 0;
            using var handler = new ReportSettingsHandler(_ => { requests++; return new(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"message\":\"Unauthenticated.\"}") }; });
            using var http = new HttpClient(handler);
            var credentials = new ReportSettingsCredential(); credentials.Save("synthetic-public-key");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, credentials, new ReportSettingsCredential()), informationHttp: http, submissionHttp: http,
                reportDefaultsStore: new TimingReportDefaultsStore(root), timingDeviceCache: new FisTimingDeviceCache(root), recentSeriesStore: new(root));
            var artifact = new ApprovedFisXmlArtifact(Guid.NewGuid(), "FIN9991.xml", Encoding.UTF8.GetBytes("<Synthetic />"));
            // Only the public API key is saved: nothing may be sent.
            var missing = await Assert.ThrowsAsync<DomainValidationException>(() => vm.Results.UploadApprovedFisArtifactTestAsync(artifact));
            Assert.Contains("personal access token", missing.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, requests);
            // A rejected token explains that the public API key does not serve submissions.
            vm.Competitors.FisMemberTokenInput = "  synthetic-member-token  ";
            vm.Competitors.SaveFisMemberTokenCommand.Execute(null);
            var rejected = await Assert.ThrowsAsync<FisSubmissionException>(() => vm.Results.UploadApprovedFisArtifactTestAsync(artifact));
            Assert.Equal(1, requests);
            Assert.Contains("personal access token", rejected.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("public API key", rejected.Message, StringComparison.Ordinal);
            vm.Competitors.RemoveFisMemberTokenCommand.Execute(null);
            Assert.Equal("Not configured", vm.Competitors.FisMemberTokenStatus);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void DefaultsAndCatalogueReopenOfflineAndInvalidReplacementPreservesDisk()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-settings-files", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new TimingReportDefaultsStore(root);
            var saved = store.Save(new() { ChiefOfTiming = new("Test", "racer", "fin"),
                TimerA = new("Synthetic", "Timer", "123", "SYN.1") { ValidUntilSeason = 2028, HomologationRetrievedAt = DateTimeOffset.UnixEpoch } });
            Assert.Equal("RACER", new TimingReportDefaultsStore(root).Load().ChiefOfTiming.LastName);
            Assert.Equal(2028, new TimingReportDefaultsStore(root).Load().TimerA.ValidUntilSeason);
            Assert.Equal(DateTimeOffset.UnixEpoch, new TimingReportDefaultsStore(root).Load().TimerA.HomologationRetrievedAt);
            var report = new TimingReportDraft { Defaults = saved };
            store.Save(saved with { ChiefOfTiming = new("Other", "official", "swe") });
            Assert.Equal("RACER", report.Defaults.ChiefOfTiming.LastName);
            Assert.Throws<DomainValidationException>(() => store.Save(saved with { ChiefOfTiming = new(Nation: "invalid") }));
            Assert.Equal("OFFICIAL", store.Load().ChiefOfTiming.LastName);
            var cache = new FisTimingDeviceCache(root);
            var device = new FisTimingDevice(1, "Timer", "SYN.1", 2025, 1, "Synthetic", 1, "Timer", 10000, null, false);
            cache.Save(new(DateTimeOffset.UnixEpoch, [device]));
            Assert.Throws<DomainValidationException>(() => cache.Save(new(DateTimeOffset.UnixEpoch, [device, device])));
            Assert.Equal(device, Assert.Single(new FisTimingDeviceCache(root).Load()!.Devices));
            var timing = new TimingPreferencesStore(root);
            var backup = new TimingConnection(TimingSourceType.Mt1Serial) { Port = "COM9" };
            timing.Save(new TimingRoleConfiguration([new(TimingRole.BackupStart, backup, 0), new(TimingRole.BackupFinish, backup, 1)])
            { BackupWarnings = new(3, 12, 9) });
            Assert.Equal(new BackupClockWarnings(3, 12, 9), new TimingPreferencesStore(root).Load()!.BackupWarnings);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task AboutAndLiveTimingTabsShowVersionLinksAndSavePublisherKeyPerServer()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-about-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root));
            var stores = new Dictionary<string, ReportSettingsCredential>();
            vm.Settings.LiveCredentialStore = target => stores.TryGetValue(target, out var store) ? store : stores[target] = new();
            Assert.Equal(ProductInfo.DisplayName + " · FIS rules 2026-27", vm.Window.WindowTitle);
            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1100, Height = 900 };
            window.Show();
            var tabs = window.GetVisualDescendants().OfType<TabControl>().Single();
            tabs.SelectedIndex = SettingsViewModel.AboutSettingsTab; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.Equal("OpenSkiTime", window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "AboutProductText").Text);
            Assert.Contains("Version " + ProductInfo.Version, window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "AboutVersionText").Text, StringComparison.Ordinal);
            var links = window.GetVisualDescendants().OfType<HyperlinkButton>().Where(x => x.NavigateUri is not null).Select(x => x.NavigateUri!.ToString()).ToArray();
            foreach (var url in new[] { ProductInfo.RepositoryUrl, ProductInfo.LicenseUrl, ProductInfo.ThirdPartyNoticesUrl, ProductInfo.IssuesUrl, ProductInfo.SecurityReportUrl, ProductInfo.PrivacyUrl, ProductInfo.WebsiteUrl })
            { Assert.Contains(url, links); }
            tabs.SelectedIndex = 3; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.Equal("No publisher key saved for this server.", vm.Settings.LivePublisherKeyStatus);
            const string syntheticValue = "ost_pk_synthetic-publisher-key-0123456789";
            vm.Settings.LivePublisherKeyInput = syntheticValue;
            PressSettingsControl(window, window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Save key")));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage); Assert.Equal("", vm.Settings.LivePublisherKeyInput);
            Assert.Equal(syntheticValue, stores["OpenSkiTime.LiveTiming.PublisherKey:https://live.openskiti.me"].Read());
            // Keys belong to one server origin: another server shows none until its own key is saved.
            vm.Live.LiveCloudEndpoint = "https://self-hosted.example.invalid/";
            Assert.Equal("No publisher key saved for this server.", vm.Settings.LivePublisherKeyStatus);
            vm.Live.LiveCloudEndpoint = "https://LIVE.openskiti.me";
            Assert.Equal("Publisher key saved for this server and Windows user.", vm.Settings.LivePublisherKeyStatus);
            PressSettingsControl(window, window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Remove key")));
            Assert.Null(stores["OpenSkiTime.LiveTiming.PublisherKey:https://live.openskiti.me"].Read());
            window.Close();
        }
        finally { Directory.Delete(root, true); }
    }
    [AvaloniaFact]
    public async Task LiveTimingTabSavesRaceRadioProviderKeysInTheCredentialStore()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-radio-keys-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = "", OpenPath = "", BackupPath = "" },
                fisStore: new FisLocalStore(root, new ReportSettingsCredential()), recentSeriesStore: new(root));
            var stores = new Dictionary<string, ReportSettingsCredential>();
            vm.Settings.LiveCredentialStore = target => stores.TryGetValue(target, out var store) ? store : stores[target] = new();
            vm.Navigation.ShowSettingsCommand.Execute(null);
            var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1100, Height = 900 };
            window.Show();
            var tabs = window.GetVisualDescendants().OfType<TabControl>().Single();
            tabs.SelectedIndex = 3; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.Equal("OpenAI", vm.Settings.LiveRadioKeyProvider!.Label);
            Assert.Equal("No OpenAI key saved.", vm.Settings.LiveRadioKeyStatus);
            vm.Settings.LiveRadioKeyInput = "short";
            PressSettingsControl(window, window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Save radio key")));
            Assert.True(vm.Window.IsError);
            vm.Settings.LiveRadioKeyProvider = vm.Settings.LiveRadioKeyChoices.Single(x => x.Provider == "azure");
            vm.Settings.LiveRadioKeyInput = "synthetic-azure-speech-key-0123456789";
            PressSettingsControl(window, window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Save radio key")));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage); Assert.Equal("", vm.Settings.LiveRadioKeyInput);
            Assert.Equal("synthetic-azure-speech-key-0123456789", stores["OpenSkiTime.LiveTiming.Radio:azure"].Read());
            Assert.Equal("Azure AI Speech key saved for this Windows user.", vm.Settings.LiveRadioKeyStatus);
            Assert.False(stores.ContainsKey("OpenSkiTime.LiveTiming.Radio:openai") && stores["OpenSkiTime.LiveTiming.Radio:openai"].Exists());
            PressSettingsControl(window, window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Remove radio key")));
            Assert.Null(stores["OpenSkiTime.LiveTiming.Radio:azure"].Read());
            window.Close();
        }
        finally { Directory.Delete(root, true); }
    }
    private sealed class ReportSettingsCredential : ICredentialStore
    {
        private string? _key;
        public bool Exists() => _key is not null;
        public string? Read() => _key;
        public void Save(string key) => _key = key;
        public void Remove() => _key = null;
    }
    private sealed class ReportSettingsHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response(request)); }
}
