using System.Text.Json;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Cli;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Reporting;
using OpenSkiTime.Tests.Rehearsal;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed partial class ControlChangeTests : IAsyncLifetime
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("openskitime-change-");
    private readonly SeriesWorkspace _workspace;
    private int _drawSeeds;

    public ControlChangeTests()
    {
        _workspace = new(new SqliteSeriesFileStore(), new AlgeDecoderFactory(),
            RaceEnvironment.System with { NewDrawSeed = () => $"synthetic-{Interlocked.Increment(ref _drawSeeds)}" });
    }
    private readonly HashSet<string> _exercised = [];
    private ControlHost _host = null!;
    private ChangeRequests _requests = null!;
    private bool _allow;
    private bool _advanced;
    private readonly List<(ControlView View, Guid? Competition)> _views = [];
    private readonly List<CategoryRulePreset> _presets = [];
    private AutomaticBackupSettings _backup = new(false, "");
    private readonly TestWeather _weather = new();
    private const string SavedAccount = "synthetic-account";
    private static readonly TimingConnection s_mt1 = new(TimingSourceType.AlgeResults)
        { AlgeUsername = SavedAccount, AlgeDeviceId = "123" };
    private TimingRoleConfiguration _devices = new([new(TimingRole.Start, s_mt1, 0), new(TimingRole.Finish, s_mt1, 1)]);

    private sealed class TestWeather : IWeatherService
    {
        public int Searches;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<WeatherPlace>> SearchAsync(string location, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Searches);
            if (location == "fail") { throw new HttpRequestException("private response"); }
            if (location == "slow")
            {
                Started.TrySetResult();
                await Resume.Task.WaitAsync(ct);
            }
            return [new(location, 60.1m, 28.1m, "FIN", null, "Europe/Helsinki")];
        }

        public Task<IReadOnlyList<WeatherHour>> BrowseAsync(WeatherPlace place, DateOnly forecastDate, DateTimeOffset retrievedAt,
            CancellationToken ct = default) => Task.FromResult<IReadOnlyList<WeatherHour>>(
                [new(forecastDate.ToDateTime(new(12, 0)), place.Timezone, -3.2m, 71, "Synthetic", retrievedAt)]);
    }
    private ControlClient Client => new(_root.FullName, "mcp", "Synthetic", "1");
    private string FileName => Path.Combine(_root.FullName, "test.ost");

    public async ValueTask InitializeAsync()
    {
        var date = new DateOnly(2026, 12, 1);
        await _workspace.CreateAsync(FileName, new("Example", "Test", "Club", date, date, "FIN", "2026/27"));
        _requests = new(_workspace, () => !_skipApprovals, new LocalCommandHistory(_root.FullName));
        ChangeRequests? Access() => _allow ? _requests : null;
        var decoders = new AlgeDecoderFactory();
        var reads = new ReadDispatcher(_workspace, decoders, new SqliteAuditTrailReader(decoders), _ => new DesktopStatus { Live = _panel },
            ReportStatusService.GetStatus, Access, new ControlFiles(Path.Combine(_root.FullName, "settings"),
                () => _workspace.FilePath, () => _backup.Directory),
            new ControlPreferences(() => _backup,
                (before, after, _) => { Assert.Equal(_backup, before); _backup = after; return Task.CompletedTask; },
                () => Task.FromResult<IReadOnlyList<CategoryRulePreset>>(_presets),
                (before, after, _) =>
                {
                    Assert.Equal(CategoryRulePreset.Find(_presets, before.Name).Rules, before.Rules);
                    _presets.Remove(before);
                    _presets.Add(before with { Rules = after });
                    return Task.CompletedTask;
                }),
            new SkiAlpProControl(() => _advanced, decoders, SkiAlpProFileReader.ReadCheckedAsync, () => [],
                async (commit, context, ct) =>
                {
                    await _workspace.ApplySkiAlpProImportAsync(commit, context, ct);
                    await _workspace.OpenAsync(_workspace.FilePath!, ct);
                }), new ControlPoints(() => _cache, (_, _) => Task.FromResult(_download), (bytes, _, hash, _) =>
                {
                    if (FisPointsListReader.ArchiveId(_cache) != hash) { throw new SeriesConflictException(); }
                    _cache = bytes;
                    return Task.CompletedTask;
                }), new ControlDevices(() => _devices, (change, _) =>
                {
                    Assert.Same(_devices, change.Expected);
                    _devices = change.Settings;
                    return Task.CompletedTask;
                }, (account, _) =>
                {
                    Assert.Equal(SavedAccount, account);
                    return Task.FromResult<IReadOnlyList<AccountDevice>>([new("123", "Trainer", "MT1")]);
                }), new ControlReports("1.2.3", () => _reportSettings, (change, _) =>
                {
                    Assert.Equal(_reportSettings, change.Before);
                    _reportSettings = change.After;
                    return Task.CompletedTask;
                }, _ => Task.FromResult(new ReportCatalogue(TimingRulesTests.At,
                    [new(1, "Clock", "123", 2028, 1, "Synthetic", 1, "Timers", 4, null, true)])),
                (bytes, _) => Task.FromResult(new TimingImageText("Test", [new(System.Text.Encoding.UTF8.GetString(bytes), 0, 0, 1, 1)])),
                async (device, finish, ct) =>
                {
                    Assert.Equal(TimingSourceType.TimyUsb, device.Connection.Source);
                    if (_holdDeviceOpen is not null) { await _holdDeviceOpen(ct); }
                    await finish.WaitAsync(ct);
                    return [new("device:Timy:1", _reportDeviceTime!.Ticks, _reportDeviceTime.Precision, 0, "Test")];
                }), new QuestPdfRenderer());
        _host = new(_root.FullName, new ControlDispatcher(_workspace, reads, Access,
            (operation, ct) => operation.Execute(ct),
            (view, target, _) => { _views.Add((view, target.CompetitionId)); return Task.CompletedTask; }, _weather, _fis, _registrations,
            submissions: new((dispatch, token) => dispatch.SendAsync(_uploads, "synthetic", token),
                (id, token) => _uploads.PollAsync(id, "synthetic", token)), live: new(OperateLiveAsync)));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _requests.DisposeAsync();
        await _workspace.DisposeAsync();
        _root.Delete(true);
    }

    private Task<ControlReply> Send(string name, object? values = null, Guid? id = null) =>
        Client.SendAsync(null, new(id ?? Guid.NewGuid(), name, values is null ? null : JsonSerializer.SerializeToElement(values)),
            TestContext.Current.CancellationToken);

    private async Task<string> Basis(string name, object? args = null)
    {
        var read = await Send(name, args);
        Assert.True(read.Error is null, name + " " + read.Error);
        return read.Basis!;
    }

    private async Task<(Guid Operation, ControlReply Page)> Lookup(string name, object values)
    {
        _exercised.Add(name);
        var id = JsonSerializer.SerializeToElement(values).GetProperty("request_id").GetGuid();
        var started = await Send(name, values, id);
        Assert.True(started.Error is null, name + " " + started.Error);
        Assert.Equal(id, started.Result!.Value.GetProperty("operation").GetGuid());
        var answer = await Send("requests.wait", new { request_id = id, seconds = 5 }, id);
        Assert.True(answer.Error is null, name + " " + answer.Error);
        Assert.Equal("ready", answer.Result!.Value.GetProperty("state").GetString());
        Assert.Equal(RequestEvent.Committed, (await new LocalCommandHistory(_root.FullName).FindRequestAsync(id))!.Last);
        Assert.Equal("ready", (await Send(name, values, id)).Result!.Value.GetProperty("state").GetString());
        var page = await Send("lookups.show", new { operation = id });
        Assert.Null(page.Error);
        return (id, page);
    }

    private async Task<ControlReply> Change(string name, object values)
    {
        _exercised.Add(name);
        var id = JsonSerializer.SerializeToElement(values).GetProperty("request_id").GetGuid();
        var answer = await Send(name, values, id);
        if (CommandCatalogue.Find(name)!.Risk is RiskClass.Approval or RiskClass.ApprovalAlways)
        {
            Assert.True(answer.Error?.Code == ControlErrors.ApprovalRequired, name + " " + answer.Error);
            Assert.Equal(id, _requests.First!.RequestId);
            var pending = await Send("requests.wait", new { request_id = id }, id);
            Assert.Equal(ControlErrors.ApprovalRequired, pending.Error?.Code);
            answer = (await _requests.DecideAsync(_requests.First.Key, true))!;
        }
        Assert.True(answer.Error is null, name + " " + answer.Error);
        var local = await new LocalCommandHistory(_root.FullName).FindRequestAsync(id);
        var durable = local ?? (await _workspace.FindRequestAsync(id))!;
        Assert.Equal(RequestEvent.Committed, durable.Last);
        Assert.Equal(name, durable.Command);
        var repeated = await Send(name, values, id);
        var check = await Send("requests.wait", new { request_id = id }, id);
        Assert.Equal(answer.Result!.Value.GetRawText(), repeated.Result!.Value.GetRawText());
        Assert.Equal(answer.Result!.Value.GetRawText(), check.Result!.Value.GetRawText());
        return answer;
    }

    [Fact]
    public async Task EveryPreparationCommandGoesThroughThePipeAndHasExactlyOneDurableResult()
    {
        var series = _workspace.Session.Series!;
        var edit = new { request_id = Guid.NewGuid(), series = series.Id, basis = await Basis("series.show"), name = "North" };
        Assert.Equal(ControlErrors.Blocked, (await Send("series.edit", edit, edit.request_id)).Error?.Code);
        Assert.Equal("Example", (await _workspace.ReadAsync()).Values.Name);
        _allow = true;
        var settings = await Send("devices.list");
        Assert.DoesNotContain(SavedAccount, settings.Result!.Value.GetRawText(), StringComparison.Ordinal);
        var found = await Lookup("devices.fetch", new { request_id = Guid.NewGuid(), basis = settings.Basis, role = "Finish" });
        Assert.Contains("Trainer", found.Page.Result!.Value.GetRawText(), StringComparison.Ordinal);
        var rows = settings.Result.Value.GetProperty("assignments").GetRawText();
        await Change("devices.configure", new { request_id = Guid.NewGuid(), basis = settings.Basis, assignments = rows, start_ms = 80 });
        Assert.Equal(80, _devices.BackupWarnings.StartWarningMilliseconds);
        Assert.Equal(SavedAccount, _devices.Start!.Connection.AlgeUsername);
        var stale = new { request_id = Guid.NewGuid(), basis = settings.Basis, assignments = rows };
        Assert.Equal(ControlErrors.Conflict, (await Send("devices.configure", stale, stale.request_id)).Error?.Code);
        await Change("series.edit", edit);
        Assert.Equal("North", (await _workspace.ReadAsync()).Values.Name);
        await Change("competitions.save", new
        {
            request_id = Guid.NewGuid(), basis = await Basis("competitions.list"), name = "Race", label = "SL",
            date = "2026-12-01", discipline = "Slalom", type = "Fis", runs = 2, codex = "0034"
        });
        var race = new { competition = "SL" };
        await Change("competitions.save", new
        {
            request_id = Guid.NewGuid(), basis = await Basis("competitions.show", race), race.competition,
            course = "North slope", start_altitude = 400, finish_altitude = 220, drop = 180, td_surname = "Test"
        });
        var competition = (await _workspace.ReadAsync()).Competitions.Single();
        Assert.Equal("0034", competition.Values.FisCode);
        Assert.Equal("TEST", competition.Values.Calendar!.TechnicalDelegate!.LastName);
        await _workspace.ReloadAsync();
        await Change("app.navigate", new { request_id = Guid.NewGuid(), basis = await Basis("app.status"),
            view = "TimingReport", race.competition });
        Assert.Equal((ControlView.TimingReport, competition.Id), Assert.Single(_views));
        await Change("raceinfo.jury", new { request_id = Guid.NewGuid(), basis = await Basis("raceinfo.show", race),
            race.competition, function = "ChiefRace", first_name = "Synthetic", surname = "Example", nation = "fin" });
        await Change("raceinfo.run", new { request_id = Guid.NewGuid(), basis = await Basis("raceinfo.show", race),
            race.competition, run = 1, gates = 56, turns = 54, start_time = "10:00", start_temperature = "-1.50", setter_nation = "nor" });
        await Change("raceinfo.forerunner", new { request_id = Guid.NewGuid(), basis = await Basis("raceinfo.show", race),
            race.competition, run = 1, action = "add", letter = "a", surname = "First" });
        await Change("raceinfo.forerunner", new { request_id = Guid.NewGuid(), basis = await Basis("raceinfo.show", race),
            race.competition, run = 1, action = "add", letter = "B", position = 1 });
        var information = (await _workspace.ReadRaceInformationAsync(competition.Id))!.Values;
        Assert.Equal("EXAMPLE", information.Jury.Single(x => x.Function == "ChiefRace").Person.LastName);
        Assert.Equal("NOR", information.Runs[0].CourseSetter.Nation);
        Assert.Equal(54, information.Runs[0].TurningGates);
        Assert.Equal(-1.5m, information.Runs[0].Weather!.StartTemperature);
        var places = await Lookup("weather.places", new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), location = "Slope" });
        var hours = await Lookup("weather.hours", new { request_id = Guid.NewGuid(), basis = places.Page.Basis,
            operation = places.Operation, item = 1, date = "2026-12-01" });
        Assert.Equal("-3.2", hours.Page.Result!.Value.GetProperty("rows")[0].GetProperty("value").GetProperty("temperature").GetString());
        await Change("weather.apply", new { request_id = Guid.NewGuid(), basis = await Basis("raceinfo.show", race),
            race.competition, run = 1, operation = hours.Operation, item = 1 });
        var weather = (await _workspace.ReadRaceInformationAsync(competition.Id))!.Values.Runs[0].Weather!;
        Assert.Equal(-1.5m, weather.StartTemperature);
        Assert.Equal(-3.2m, weather.UnlocatedTemperature);
        Assert.Contains("Open-Meteo", weather.Source);
        Assert.Equal(1, _weather.Searches);
        Assert.Equal(["B", "A"], information.Runs[0].Forerunners!.Select(x => x.Letter));
        Assert.Empty(information.Runs[1].Forerunners!);
        await Change("raceinfo.forerunner", new { request_id = Guid.NewGuid(), basis = await Basis("raceinfo.show", race),
            race.competition, run = 2, action = "copy-first" });
        var copiedRunners = (await _workspace.ReadRaceInformationAsync(competition.Id))!.Values;
        Assert.Equal(["B", "A"], copiedRunners.Runs[1].Forerunners!.Select(x => x.Letter));
        await Change("raceinfo.forerunner", new { request_id = Guid.NewGuid(), basis = await Basis("raceinfo.show", race),
            race.competition, run = 1, action = "remove", letter = "A" });
        await Change("categories.save", new { request_id = Guid.NewGuid(), basis = await Basis("categories.list"),
            label = "Test", min_year = 2000, max_year = 2008, gender = "Female" });
        var category = (await _workspace.ReadCompetitorDeskAsync()).Categories.Single();
        await Change("categories.save", new { request_id = Guid.NewGuid(), basis = await Basis("categories.list"),
            id = category.Id, label = "Updated" });
        await Change("competitors.save", new { request_id = Guid.NewGuid(), basis = await Basis("series.show"),
            surname = "Test", first_name = "Synthetic", year = 2002, gender = "Female", club = "Club", race.competition, entered = true });
        var desk = await _workspace.ReadCompetitorDeskAsync();
        var athlete = desk.Competitors.Single();
        var id = athlete.Id;
        Assert.Equal("TEST", athlete.Values.Surname);
        Assert.Equal("Updated", CategoryResolver.Resolve(athlete.Values, desk.Categories));
        Assert.True(desk.Participations.Single().Participates);
        await Change("competitors.save", new { request_id = Guid.NewGuid(), basis = await Basis("competitors.show", new { id }),
            id, clear = "club", nation = "FIN" });
        var updated = (await _workspace.ReadCompetitorDeskAsync()).Competitors.Single();
        Assert.Equal(athlete.Values with { Nation = "FIN", Club = null }, updated.Values);
        await Change("competitors.remove", new { request_id = Guid.NewGuid(), basis = await Basis("competitors.show", new { id }), id });
        Assert.Empty((await _workspace.ReadCompetitorDeskAsync()).Competitors);
        await Change("categories.remove", new { request_id = Guid.NewGuid(), basis = await Basis("categories.list"), id = category.Id });
        Assert.Empty((await _workspace.ReadCompetitorDeskAsync()).Categories);
        await Change("categories.defaults", new { request_id = Guid.NewGuid(), basis = await Basis("categories.list") });
        await Change("categories.store", new { request_id = Guid.NewGuid(), basis = await Basis("categories.preset") });
        var savedRules = Assert.Single(_presets).Rules;
        Assert.NotEmpty(savedRules);
        await Change("categories.load", new { request_id = Guid.NewGuid(), basis = await Basis("categories.preset") });
        Assert.Equal(savedRules, (await _workspace.ReadCompetitorDeskAsync()).Categories.Select(x => x.Values));
        var rulesPath = Path.Combine(_root.FullName, "classes.ostrules");
        var exportRules = new { request_id = Guid.NewGuid(), basis = await Basis("categories.list"), path = rulesPath };
        await Change("categories.export", exportRules);
        Assert.Equal(savedRules, CategoryRuleFile.Read(await File.ReadAllBytesAsync(rulesPath), 2026));
        await Change("categories.replace", exportRules with { request_id = Guid.NewGuid() });
        var folder = _root.CreateSubdirectory("backups").FullName;
        await Change("backups.configure", new { request_id = Guid.NewGuid(), basis = await Basis("backups.settings"),
            enabled = true, directory = folder });
        Assert.Equal(new(true, folder), _backup);
        Assert.NotEmpty((await _workspace.ReadCompetitorDeskAsync()).Categories);
        var path = Path.Combine(_root.FullName, "entries.tsv");
        await File.WriteAllTextAsync(path, "Code\tSurname\tClub\n101\tSample\tClub");
        await Change("import.add", new { request_id = Guid.NewGuid(), basis = await Basis("import.preview", new { path }), path });
        await File.WriteAllTextAsync(path, "Code\tSurname\tClub\n101\t\tNew");
        await Change("import.apply", new { request_id = Guid.NewGuid(), basis = await Basis("import.preview", new { path }), path });
        var imported = (await _workspace.ReadCompetitorDeskAsync()).Competitors.Single();
        Assert.Equal("SAMPLE", imported.Values.Surname);
        Assert.Equal("New", imported.Values.Club);
        var protectedRace = new { request_id = Guid.NewGuid(), basis = await Basis("competitions.show", race), race.competition };
        Assert.Equal(ControlErrors.Invalid, (await Send("competitions.remove", protectedRace, protectedRace.request_id)).Error?.Code);
        Assert.Null(_requests.First);
        await Change("competitions.save", new
        {
            request_id = Guid.NewGuid(), basis = await Basis("competitions.list"), name = "Other", label = "SL2",
            date = "2026-12-01", discipline = "Slalom", type = "Fis", runs = 2, codex = "0035"
        });
        var other = new { competition = "SL2" };
        var source = (await Send("copy.sources")).Result!.Value.GetProperty("rows").EnumerateArray()
            .Single(x => x.GetProperty("shortLabel").GetString() == "SL").GetProperty("id").GetGuid();
        var options = new { part = "CourseAndDelegate", source_id = source, other.competition };
        var destination = (await _workspace.ReadRaceIndexAsync()).Competitions.Single(x => x.Values.ShortLabel == "SL2");
        using (LiveDestinationGuard.Publish(_workspace, destination.Id))
        {
            await Change("copy.apply", new { request_id = Guid.NewGuid(), basis = await Basis("copy.preview", options),
                options.part, options.source_id, options.competition });
        }
        var copied = (await _workspace.ReadRaceIndexAsync()).Competitions.Single(x => x.Values.ShortLabel == "SL2");
        Assert.False(LiveDestination.Changes(destination.Values, copied.Values));
        Assert.Equal("North slope", copied.Values.CourseName);
        Assert.Equal("TEST", copied.Values.Calendar!.TechnicalDelegate!.LastName);
        Assert.Equal("0035", copied.Values.FisCode);
        await Change("competitions.remove", new { request_id = Guid.NewGuid(), basis = await Basis("competitions.show", other), other.competition });
        Assert.Equal(competition.Id, Assert.Single((await _workspace.ReadAsync()).Competitions).Id);
        await _workspace.ReloadAsync();
        var backup = Path.Combine(_root.FullName, "copy.ost");
        await Change("series.backup", new { request_id = Guid.NewGuid(), series = series.Id, path = backup, basis = await Basis("app.status") });
        Assert.True(File.Exists(backup));
        await Change("series.close", new { request_id = Guid.NewGuid(), series = series.Id, basis = await Basis("app.status") });
        Assert.False(_workspace.IsOpen);
        var create = Guid.NewGuid();
        await Change("series.create", new { request_id = create, basis = await Basis("app.status"),
            path = Path.Combine(_root.FullName, "new.ost"), name = "New", location = "Place", organizer = "Club",
            nation = "FIN", season = "2026/27", start_date = "2026-12-01", end_date = "2026-12-02" });
        Assert.Equal("New", _workspace.Session.Series!.Values.Name);
        Assert.Equal(RequestEvent.Committed, (await _workspace.FindRequestAsync(create))!.Last);
        Assert.NotEmpty((await _workspace.ReadCompetitorDeskAsync()).Categories);
        _advanced = true;
        var fixture = SkiAlpProTestEvent.TwoRuns().Write(Path.Combine(_root.FullName, "source"));
        var testRace = new { path = fixture, scope = "Run2Times" };
        await Change("skialp.import", new { request_id = Guid.NewGuid(), basis = await Basis("skialp.preview", testRace),
            testRace.path, testRace.scope });
        var testId = Assert.Single(_workspace.Session.Series!.Competitions).Id;
        var history = await _workspace.ReadSkiAlpProReplacementAsync(testId);
        Assert.Equal(2, history.TimingSessions);
        var replacement = new { path = fixture, scope = "Competitors", competition = testId };
        await Change("skialp.import", new { request_id = Guid.NewGuid(), basis = await Basis("skialp.preview", replacement),
            replacement.competition, replacement.path, replacement.scope });
        Assert.Equal(0, (await _workspace.ReadSkiAlpProReplacementAsync(testId)).TimingSessions);
        Assert.Single(_root.GetFiles("*before-import*.ost"));
        await Change("series.open", new { request_id = Guid.NewGuid(), path = backup, basis = await Basis("app.status") });
        Assert.Equal(series.Id, _workspace.Session.Series!.Id);
        var old = Path.Combine(_root.FullName, "old.ost");
        var original = RaceRecording.Read("fis-slalom").EventFile;
        await File.WriteAllBytesAsync(old, original);
        var open = new { request_id = Guid.NewGuid(), path = old, basis = await Basis("app.status") };
        Assert.Equal(ControlErrors.Blocked, (await Send("series.open", open, open.request_id)).Error?.Code);
        Assert.Equal(original, await File.ReadAllBytesAsync(old));
        await Change("series.upgrade", open with { request_id = Guid.NewGuid() });
        Assert.Equal(old, _workspace.FilePath);
        Assert.False(await _workspace.RequiresUpgradeAsync(old));
        await CheckResultCommandsAsync();
        await CheckReportCommandsAsync();
        await _workspace.ReloadAsync();
        await CheckFisEventPreparationAsync();
        await CheckFissiRegistrationAsync();
        await CheckFisPointsAsync();
        await CheckStartListsAsync();
        await CheckPdfCommandsAsync();
        await CheckLiveCommandsAsync();
        await CheckForerunnerSheetAsync();
        await CheckTimingSheetsAsync();
        Assert.Equal(CommandCatalogue.All.Where(c => c.Risk != RiskClass.Read && c.Area != "timing")
            .Select(c => c.Name).Order(), _exercised.Where(name => !name.StartsWith("timing.", StringComparison.Ordinal)).Order());
    }

    [Fact]
    public async Task DiscardedLookupCannotBeReplayedAsASavedEventChange()
    {
        _allow = true;
        var place = new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), location = "Slope" };
        var (operation, _) = await Lookup("weather.places", place);
        await _workspace.OpenAsync(FileName);
        await _requests.ExpireAsync();

        var repeated = await Send("weather.places", place, operation);
        Assert.Equal(ControlErrors.Conflict, repeated.Error?.Code);
        Assert.Null(repeated.Result);
        var waited = await Send("requests.wait", new { request_id = operation, seconds = 0 }, operation);
        Assert.Equal(ControlErrors.Conflict, waited.Error?.Code);
        Assert.Equal(1, _weather.Searches);
    }

    [Fact]
    public async Task TurningOffAccessCancelsLookupsAndNeverRunsTheSameRequestAgain()
    {
        _allow = true;
        var place = new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), location = "slow" };
        Assert.Null((await Send("weather.places", place, place.request_id)).Error);
        await _weather.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await _requests.PauseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        _requests.Resume();
        Assert.Equal(ControlErrors.Conflict, (await Send("lookups.show", new { operation = place.request_id })).Error?.Code);
        Assert.Equal(ControlErrors.Failed, (await Send("weather.places", place, place.request_id)).Error?.Code);
        Assert.Equal(1, _weather.Searches);
    }

    [Fact]
    public async Task ABlockedOnlineLookupDoesNotHoldAdmissionOrSurviveAFileChange()
    {
        _allow = true;
        var place = new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), location = "slow" };
        var reply = await Send("weather.places", place, place.request_id);
        Assert.Equal("running", reply.Result!.Value.GetProperty("state").GetString());
        await _weather.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null((await Send("weather.places", place, place.request_id)).Error);
        var page = new { operation = place.request_id };
        Assert.Equal("running", (await Send("lookups.show", page)).Result!.Value.GetProperty("state").GetString());
        await Change("series.edit", new { request_id = Guid.NewGuid(), basis = await Basis("series.show"),
            series = _workspace.Session.Series!.Id, name = "Edited while waiting" });
        await _workspace.OpenAsync(FileName);
        _weather.Resume.TrySetResult();
        Assert.Equal(ControlErrors.Conflict, (await Send("lookups.show", page)).Error?.Code);
        Assert.Equal(1, _weather.Searches);
        var fail = new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), location = "fail" };
        await Send("weather.places", fail, fail.request_id);
        var failed = await Send("requests.wait", new { fail.request_id, seconds = 5 }, fail.request_id);
        Assert.Equal(ControlErrors.Failed, failed.Error?.Code);
        Assert.DoesNotContain("private response", failed.Error!.Message);
    }

    [Fact]
    public async Task SkiAlpProRequiresAdvancedModeAndRejectsAnAlteredCompanionFile()
    {
        _allow = true;
        var folder = Path.Combine(_root.FullName, "test-source");
        var fixture = SkiAlpProTestEvent.TwoRuns().Write(folder);
        var input = new { path = fixture, scope = "Run1Times" };
        Assert.Equal(ControlErrors.Blocked, (await Send("skialp.preview", input)).Error?.Code);
        _advanced = true;
        _workspace.Session.TimingVisible = true;
        Assert.Equal(ControlErrors.Blocked, (await Send("skialp.preview", input)).Error?.Code);
        _workspace.Session.TimingVisible = false;
        var preview = await Send("skialp.preview", input);
        Assert.Null(preview.Error);
        Assert.Equal(6, preview.Result!.Value.GetProperty("competitors").GetInt32());
        var request = new { request_id = Guid.NewGuid(), basis = preview.Basis, input.path, input.scope };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("skialp.import", request, request.request_id)).Error?.Code);
        var companion = Assert.Single(Directory.GetFiles(folder, "*Ex.scdb"));
        await File.AppendAllTextAsync(companion, "changed");
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
        Assert.Empty((await _workspace.ReadRaceIndexAsync()).Competitions);
    }

    [Fact]
    public async Task CopyingADelegateCannotChangeTheSeasonOfferedToLive()
    {
        _allow = true;
        var series = _workspace.Session.Series!;
        // The series label and the December race date disagree about the season.
        series = await _workspace.SaveSeriesAsync(series.Values with { Season = "2025/26" }, series.Revision);
        var target = new CompetitionValues("Target", "SL", series.Values.StartDate, Discipline.Slalom, RaceType.Fis, 2, 0, "0034");
        series = await _workspace.SaveCompetitionAsync(null, target, series.Revision);
        var race = Assert.Single(series.Competitions);
        series = await _workspace.SaveCompetitionAsync(null, target with
        {
            Name = "Source", ShortLabel = "SL2", FisCode = "0035",
            Calendar = new(2026, "Test", "FIN", "", "", new("Example", "Test", "FIN", "1"))
        }, series.Revision);
        var source = series.Competitions.Single(x => x.Id != race.Id);
        var options = new { part = "CourseAndDelegate", source_id = source.Id, competition = race.Id };
        var copy = new { request_id = Guid.NewGuid(), basis = await Basis("copy.preview", options),
            options.part, options.source_id, options.competition };
        await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
        await other.OpenAsync(FileName);
        using (LiveDestinationGuard.Publish(other, race.Id))
        {
            Assert.Equal(ControlErrors.Blocked, (await Send("copy.apply", copy, copy.request_id)).Error?.Code);
            Assert.Null(_requests.First);
        }
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("copy.apply", copy, copy.request_id)).Error?.Code);
        using (LiveDestinationGuard.Publish(other, race.Id))
        {
            Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
            Assert.Equal(target, (await other.ReadRaceIndexAsync()).Competitions.Single(x => x.Id == race.Id).Values);
        }
        await Change("copy.apply", copy with { request_id = Guid.NewGuid() });
        var saved = (await other.ReadRaceIndexAsync()).Competitions.Single(x => x.Id == race.Id).Values;
        Assert.Equal(2026, saved.Calendar!.Season);
        Assert.Equal("EXAMPLE", saved.Calendar.TechnicalDelegate!.LastName);
    }

    [Fact]
    public async Task RaceCopiesUseTheExactOtherFileAndLeaveUnrelatedSettingsUntouched()
    {
        _allow = true;
        var date = new DateOnly(2026, 12, 1);
        var path = Path.Combine(_root.FullName, "other.ost");
        var race = new CompetitionValues("First race", "GS", date, Discipline.GiantSlalom, RaceType.Fis, 1, 0, "0034");
        await using (var other = new SeriesWorkspace(new SqliteSeriesFileStore()))
        {
            var saved = await other.CreateAsync(path, new("Other", "Place", "Club", date, date, "FIN", "2026/27"));
            saved = await other.SaveCompetitionAsync(null, race, saved.Revision);
            var data = RaceInformation.Empty(race);
            var revision = await other.SaveRaceInformationAsync(saved.Competitions[0].Id, data with
            {
                Jury = [new("ChiefRace", new("Synthetic", "TEST", "FIN"))],
                Runs = [data.Runs[0] with { Gates = 40, CourseSetter = new("One", "SETTER", "FIN"),
                    Forerunners = [new("A", new("Two", "FIRST", "FIN"))], Weather = new("Snow") }]
            }, saved.Revision, TimingRulesTests.At);
            await other.ReplaceCategoryRulesAsync([new("Test", 2000, 2003, null, 0)], revision);
        }
        var bytes = await File.ReadAllBytesAsync(path);
        var current = await _workspace.SaveCompetitionAsync(null, race with { ShortLabel = "Target", RunCount = 2 },
            _workspace.Session.Series!.Revision);
        var id = current.Competitions[0].Id;
        var source = (await Send("copy.sources", new { path })).Result!.Value.GetProperty("rows")[0].GetProperty("id").GetGuid();
        foreach (var part in new[] { "Runs", "Organization" })
        {
            var inputs = new { path, source_id = source, competition = "Target", part };
            await Change("copy.apply", new { request_id = Guid.NewGuid(), basis = await Basis("copy.preview", inputs),
                inputs.path, inputs.source_id, inputs.competition, inputs.part });
        }
        var result = (await _workspace.ReadRaceInformationAsync(id))!.Values;
        Assert.Equal("TEST", result.Jury.Single(x => x.Function == "ChiefRace").Person.LastName);
        Assert.Equal(40, result.Runs[0].Gates);
        Assert.Equal("SETTER", result.Runs[0].CourseSetter.LastName);
        Assert.Equal("A", Assert.Single(result.Runs[0].Forerunners!).Letter);
        Assert.NotEqual("Snow", result.Runs[0].Weather?.Conditions);
        Assert.Null(result.Runs[1].Gates);
        var categories = new { request_id = Guid.NewGuid(), path, part = "CategoryRules",
            basis = await Basis("copy.preview", new { path, part = "CategoryRules" }) };
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("copy.apply", categories, categories.request_id)).Error?.Code);
        await using (var other = new SeriesWorkspace(new SqliteSeriesFileStore()))
        {
            var saved = await other.OpenAsync(path);
            await other.SaveSeriesAsync(saved.Values with { Name = "Updated" }, saved.Revision);
        }
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
        Assert.Empty((await _workspace.ReadCompetitorDeskAsync()).Categories);
        await Change("copy.apply", categories with { request_id = Guid.NewGuid(),
            basis = await Basis("copy.preview", new { path, part = "CategoryRules" }) });
        Assert.Equal("Test", Assert.Single((await _workspace.ReadCompetitorDeskAsync()).Categories).Values.Label);
    }

    [Fact]
    public async Task ChangedCategoryFilesCannotReplaceTheEventOrBeOverwrittenAfterReview()
    {
        _allow = true;
        var path = Path.Combine(_root.FullName, "transfer.ostrules");
        var first = CategoryRuleFile.Write([new("First", 2000, 2004, null, 0)], 2026);
        var second = CategoryRuleFile.Write([new("Second", 2001, 2005, Gender.Male, 1)], 2026);
        await File.WriteAllBytesAsync(path, first);
        var options = new { path, part = "CategoryRules" };
        var apply = new { request_id = Guid.NewGuid(), options.path, options.part, basis = await Basis("copy.preview", options) };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("copy.apply", apply, apply.request_id)).Error?.Code);
        await File.WriteAllBytesAsync(path, second);
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
        Assert.Empty((await _workspace.ReadCompetitorDeskAsync()).Categories);
        await Change("copy.apply", apply with { request_id = Guid.NewGuid(), basis = await Basis("copy.preview", options) });
        Assert.Equal("Second", Assert.Single((await _workspace.ReadCompetitorDeskAsync()).Categories).Values.Label);

        var replace = new { request_id = Guid.NewGuid(), path, basis = await Basis("categories.list") };
        using (var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var blocked = replace with { request_id = Guid.NewGuid() };
            Assert.Equal(ControlErrors.Blocked, (await Send("categories.replace", blocked, blocked.request_id)).Error?.Code);
        }
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("categories.replace", replace, replace.request_id)).Error?.Code);
        await File.WriteAllBytesAsync(path, first);
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
        Assert.Equal(first, await File.ReadAllBytesAsync(path));

        var retry = replace with { request_id = Guid.NewGuid() };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("categories.replace", retry, retry.request_id)).Error?.Code);
        using (var desktop = CategoryRuleFile.TryReserveDestination(path))
        {
            Assert.NotNull(desktop);
            Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
            Assert.Equal(first, await File.ReadAllBytesAsync(path));
        }
        await Change("categories.replace", replace with { request_id = Guid.NewGuid() });
        Assert.Equal(second, await File.ReadAllBytesAsync(path));
        Assert.False(File.Exists(path + ".lock"));
        var export = replace with { request_id = Guid.NewGuid(), path = Path.Combine(_root.FullName, "new.ostrules") };
        using var otherWindow = CategoryRuleFile.TryReserveDestination(export.path);
        Assert.NotNull(otherWindow);
        Assert.Equal(ControlErrors.Conflict, (await Send("categories.export", export, export.request_id)).Error?.Code);
        Assert.False(File.Exists(export.path));
    }

    [Fact]
    public async Task SettingsAndPresetsAreCheckedAgainBeforeApproval()
    {
        _allow = true;
        var backup = new { request_id = Guid.NewGuid(), basis = await Basis("backups.settings"),
            enabled = true, directory = _root.FullName };
        Assert.Equal(ControlErrors.Blocked, (await Send("backups.configure", backup, backup.request_id)).Error?.Code);
        var destination = _root.CreateSubdirectory("separate");
        var valid = backup with { directory = destination.FullName };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("backups.configure", valid, valid.request_id)).Error?.Code);
        destination.Delete();
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
        Assert.False(_backup.Enabled);
        _presets.Add(new(CategoryRulePreset.DefaultName, [new("Old", 2000, 2003, null, 0)]));
        var load = new { request_id = Guid.NewGuid(), basis = await Basis("categories.preset") };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("categories.load", load, load.request_id)).Error?.Code);
        _presets[0] = new(CategoryRulePreset.DefaultName, [new("Different", 2000, 2003, null, 0)]);
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
        Assert.Empty((await _workspace.ReadCompetitorDeskAsync()).Categories);
    }

    [Fact]
    public async Task NavigationCannotInterruptTimingOrCancelAnUnrelatedApproval()
    {
        _allow = true;
        var replace = new { request_id = Guid.NewGuid(), basis = await Basis("categories.list") };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("categories.defaults", replace, replace.request_id)).Error?.Code);
        var show = new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), view = "Competitors" };
        _workspace.Session.TimingVisible = true;
        Assert.Equal(ControlErrors.Blocked, (await Send("app.navigate", show, show.request_id)).Error?.Code);
        _workspace.Session.TimingVisible = false;
        var invalid = show with { view = "Timing" };
        Assert.Equal(ControlErrors.Invalid, (await Send("app.navigate", invalid, invalid.request_id)).Error?.Code);
        Assert.Empty(_views);
        await Change("app.navigate", show);
        Assert.Equal(ControlView.Competitors, Assert.Single(_views).View);
        Assert.Equal(replace.request_id, _requests.First!.RequestId);
    }

    [Fact]
    public Task ForerunnerChangesReachTheSelectedQueueAndCannotRemoveAnAssignedImpulse() => CheckForerunnerSheetAsync();

    private async Task CheckForerunnerSheetAsync()
    {
        _allow = true;
        var list = await TimingStorageTests.SeedAsync(_workspace, Path.Combine(_root.FullName, "timed.ost"), 1);
        var timing = _workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.FollowStartOrderAsync(true);
        var race = new { competition = list.Plan.Competition.ShortLabel };
        var source = new SimulatorTimingSource();
        await timing.StartAsync(source, new("Simulator", "Test", TimingRulesTests.Date, Simulation: true), "Test");
        try
        {
            await Change("raceinfo.forerunner", new { request_id = Guid.NewGuid(), basis = await Basis("raceinfo.show", race),
                race.competition, run = 1, action = "add", letter = "A" });
            var runner = Assert.Single(timing.Snapshot!.Forerunners);
            Assert.Equal("A", runner.ForerunnerLetter);
            Assert.Equal(runner.Bib, timing.ArmedStart);
            await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks);
            await TimingStorageTests.UntilAsync(() => timing.ArmedFinish == runner.Bib);
            var remove = new { request_id = Guid.NewGuid(), basis = await Basis("raceinfo.show", race),
                race.competition, run = 1, action = "remove", letter = "A" };
            Assert.Equal(ControlErrors.Invalid, (await Send("raceinfo.forerunner", remove, remove.request_id)).Error?.Code);
            Assert.Equal(runner.Bib, timing.ArmedFinish);
            var saved = (await _workspace.ReadRaceInformationAsync(list.Plan.CompetitionId))!.Values;
            Assert.Equal("A", Assert.Single(saved.Runs[0].Forerunners!).Letter);
            await source.PulseAndSaveAsync(1, TimeSpan.FromMinutes(721).Ticks, TestContext.Current.CancellationToken);
            var path = Path.Combine(_root.FullName, "forerunners.pdf");
            await Change("pdf.forerunners", new { request_id = Guid.NewGuid(), basis = await Basis("pdf.status", race),
                race.competition, path });
            Assert.True(File.Exists(path));
            Assert.True(timing.IsActive);
        }
        finally { await timing.StopAsync(); }
    }

    [Fact]
    public async Task RaceInformationCannotEraseAnotherEditorsWorkOrSaveInvalidGateCounts()
    {
        _allow = true;
        var initial = _workspace.Session.Series!;
        var saved = await _workspace.SaveCompetitionAsync(null, new("Race", "SL", initial.Values.StartDate,
            Discipline.Slalom, RaceType.Fis, 1, 0), initial.Revision);
        var race = saved.Competitions.Single();
        var basis = await Basis("raceinfo.show", new { competition = "SL" });
        var request = new { request_id = Guid.NewGuid(), basis, competition = "SL", run = 1, gates = 45, turns = 46 };
        Assert.Equal(ControlErrors.Invalid, (await Send("raceinfo.run", request, request.request_id)).Error?.Code);
        var valid = request with { turns = 43 };
        _workspace.Session.Edits.Replace([new(EditorKind.RaceInformation, Competition: race.Id)]);
        Assert.Equal(ControlErrors.Blocked, (await Send("raceinfo.run", valid, valid.request_id)).Error?.Code);
        Assert.Null(await _workspace.ReadRaceInformationAsync(race.Id));
        _workspace.Session.Edits.Replace([]);
        await Change("raceinfo.run", valid);
        var stale = valid with { gates = 47, request_id = Guid.NewGuid() };
        Assert.Equal(ControlErrors.Conflict, (await Send("raceinfo.run", stale, stale.request_id)).Error?.Code);
        Assert.Equal(45, (await _workspace.ReadRaceInformationAsync(race.Id))!.Values.Runs.Single().Gates);
    }

    [Theory]
    [InlineData("Code\tPoints\n101\t~")]
    [InlineData("Code\tPoints\n101\t10\n102\t20")]
    [InlineData("Code\tPoints\tUnknown\n101\t10\ttest")]
    [InlineData("Code\tPoints\tClub\n101\t10\tOther")]
    public async Task PointsImportsWithClearsNewRowsWarningsOrOtherChangesStillAskForApproval(string table)
    {
        _allow = true;
        var path = Path.Combine(_root.FullName, "points.tsv");
        await File.WriteAllTextAsync(path, "Code\tSurname\tPoints\n101\tExample\t42");
        await Change("import.add", new { request_id = Guid.NewGuid(), basis = await Basis("import.preview", new { path }), path });
        await File.WriteAllTextAsync(path, table);
        var request = new { request_id = Guid.NewGuid(), basis = await Basis("import.preview", new { path }), path, reviewed = true };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("import.apply", request, request.request_id)).Error?.Code);
        var desk = await _workspace.ReadCompetitorDeskAsync();
        Assert.Equal(42m, desk.FisPointsOf(Assert.Single(desk.Competitors).Id)!.All);
    }

    [Fact]
    public async Task ImportBindsTheExactBytesAndRequiresReviewBeforeExplicitClears()
    {
        _allow = true;
        var path = Path.Combine(_root.FullName, "table.tsv");
        await File.WriteAllTextAsync(path, "Code\tSurname\tClub\n101\tTest\tClub\n102\tOther\tClub");
        var sample = await Send("import.preview", new { path, limit = 1 });
        var cursor = sample.Result!.Value.GetProperty("next").GetString();
        Assert.NotNull(cursor);
        await Change("import.add", new { request_id = Guid.NewGuid(), basis = sample.Basis, path });
        Assert.Equal(ControlErrors.Conflict, (await Send("import.preview", new { path, limit = 1, cursor })).Error?.Code);
        const string clear = "Code\tClub\n101\t~";
        await File.WriteAllTextAsync(path, clear);
        var preview = await Send("import.preview", new { path });
        Assert.True(preview.Result!.Value.GetProperty("context").GetProperty("needsReview").GetBoolean());
        var request = new { request_id = Guid.NewGuid(), path, basis = preview.Basis, reviewed = false };
        Assert.Equal(ControlErrors.Blocked, (await Send("import.apply", request, request.request_id)).Error?.Code);
        var reviewed = request with { reviewed = true };
        Assert.Equal(ControlErrors.Blocked, (await Send("import.add", reviewed, request.request_id)).Error?.Code);
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("import.apply", reviewed, request.request_id)).Error?.Code);
        Assert.Contains("clears", _requests.First!.Preview, StringComparison.Ordinal);
        // Same rows and canonical source identity, different bytes. The old approval must lapse.
        await File.WriteAllTextAsync(path, clear.Replace("\n", "\r\n", StringComparison.Ordinal));
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First.Key, true))!.Error?.Code);
        Assert.All((await _workspace.ReadCompetitorDeskAsync()).Competitors, c => Assert.Equal("Club", c.Values.Club));
        var again = reviewed with { request_id = Guid.NewGuid() };
        Assert.Equal(ControlErrors.Conflict, (await Send("import.apply", again, again.request_id)).Error?.Code);
        await Change("import.apply", again with { basis = await Basis("import.preview", new { path }) });
        var saved = (await _workspace.ReadCompetitorDeskAsync()).Competitors;
        Assert.Null(saved.Single(x => x.Values.FederationCode == "101").Values.Club);
        Assert.Equal("Club", saved.Single(x => x.Values.FederationCode == "102").Values.Club);
        Assert.Equal(ControlErrors.Blocked, (await Send("import.preview",
            new { path = Path.Combine(_root.FullName, "settings", "entries.tsv") })).Error?.Code);
    }

    [Fact]
    public async Task CliAndStdioShareOneLiveEventAndCannotUseAnotherCompetitorsRead()
    {
        _allow = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        async Task<ControlReply> Cli(int expectedExitCode, params string[] args)
        {
            using var child = ControlProcess.Start(_root.FullName, args);
            var output = child.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = child.StandardError.ReadToEndAsync(timeout.Token);
            await child.WaitForExitAsync(timeout.Token);
            Assert.True(expectedExitCode == child.ExitCode, await errors + await output);
            return JsonSerializer.Deserialize(await output, ControlJson.Default.ControlReply)!;
        }
        var basis = (await Cli(0, "series", "show")).Basis!;
        await Cli(0, "competitors", "save", "--request-id", Guid.NewGuid().ToString(), "--basis", basis, "--surname", "First");
        var first = (await _workspace.ReadCompetitorDeskAsync()).Competitors.Single();
        await Cli(0, "competitors", "save", "--request-id", Guid.NewGuid().ToString(), "--basis",
            (await Cli(0, "series.show")).Basis!, "--surname", "Second");
        var second = (await _workspace.ReadCompetitorDeskAsync()).Competitors.Single(x => x.Id != first.Id);
        var original = await Cli(0, "competitors.show", "--id", first.Id.ToString());
        var request = Guid.NewGuid();
        using var mcp = ControlProcess.Start(_root.FullName, "mcp");
        try
        {
            async Task<JsonElement> Rpc(int id, string method, object parameters)
            {
                var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
                await mcp.StandardInput.WriteLineAsync(payload);
                var line = await mcp.StandardOutput.ReadLineAsync(timeout.Token);
                return JsonSerializer.Deserialize<JsonElement>(line!).GetProperty("result");
            }
            await Rpc(1, "initialize", new { protocolVersion = "2025-11-25", capabilities = new { },
                clientInfo = new { name = "Synthetic", version = "1" } });
            await mcp.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            async Task<ControlReply> Edit(int call, Guid athlete)
            {
                var result = await Rpc(call, "tools/call", new { name = "change_competitors",
                    arguments = new { id = athlete, basis = original.Basis, request_id = request, club = "New" } });
                return JsonSerializer.Deserialize(result.GetProperty("content")[0].GetProperty("text").GetString()!, ControlJson.Default.ControlReply)!;
            }
            Assert.Equal(ControlErrors.Conflict, (await Edit(2, second.Id)).Error?.Code);
            var changed = await Edit(3, first.Id);
            Assert.Null(changed.Error);
            Assert.True(JsonElement.DeepEquals(changed.Result!.Value,
                (await Cli(0, "requests.wait", "--request-id", request.ToString())).Result!.Value));
            var desk = await _workspace.ReadCompetitorDeskAsync();
            Assert.Equal("New", desk.Competitors.Single(x => x.Id == first.Id).Values.Club);
            Assert.Null(desk.Competitors.Single(x => x.Id == second.Id).Values.Club);
            var remove = Guid.NewGuid();
            var waiting = await Cli(4, "competitors.remove", "--id", first.Id.ToString(), "--basis",
                (await Cli(0, "competitors.show", "--id", first.Id.ToString())).Basis!, "--request-id", remove.ToString());
            Assert.Equal(ControlErrors.ApprovalRequired, waiting.Error?.Code);
            await _requests.DecideAsync(_requests.First!.Key, true);
            await Cli(0, "requests.wait", "--request-id", remove.ToString());
            Assert.Equal(second, (await _workspace.ReadCompetitorDeskAsync()).Competitors.Single());
            await Cli(0, "competitions.save", "--basis", (await Cli(0, "competitions.list")).Basis!, "--request-id", Guid.NewGuid().ToString(),
                "--name", "Synthetic", "--label", "Club", "--date", "2026-12-01", "--discipline", "Slalom", "--type", "Club", "--runs", "2");
            await Cli(0, "competitors.save", "--request-id", Guid.NewGuid().ToString(), "--id", second.Id.ToString(),
                "--basis", (await Cli(0, "competitors.show", "--id", second.Id.ToString())).Basis!,
                "--competition", "Club", "--entered", "true");
            var preview = await Cli(0, "startlists.preview", "--competition", "Club", "--run", "1");
            var draw = await Rpc(4, "tools/call", new { name = "prepare_start_list",
                arguments = new { request_id = Guid.NewGuid(), basis = preview.Basis, competition = "Club", run = 1 } });
            Assert.False(draw.TryGetProperty("isError", out var error) && error.GetBoolean(), draw.GetRawText());
            var list = await Cli(0, "startlists.show", "--competition", "Club", "--run", "1");
            Assert.Equal(second.Id, list.Result!.Value.GetProperty("rows")[0].GetProperty("competitorId").GetGuid());
            mcp.StandardInput.Close();
            await mcp.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, mcp.ExitCode);
        }
        finally { if (!mcp.HasExited) { mcp.Kill(); } }
    }

    [Fact]
    public async Task AnOldReadAnotherWindowAndAnotherCompetitorCannotAuthorizeAChange()
    {
        _allow = true;
        var initial = await Basis("series.show");
        await Change("competitors.save", new { request_id = Guid.NewGuid(), basis = initial, surname = "One" });
        var request = Guid.NewGuid();
        Assert.Equal(ControlErrors.Conflict, (await Send("competitors.save", new { request_id = request, basis = initial, surname = "Two" }, request)).Error?.Code);
        await Change("competitors.save", new { request_id = Guid.NewGuid(), basis = await Basis("series.show"), surname = "Two" });
        var rows = (await _workspace.ReadCompetitorDeskAsync()).Competitors;
        var basis = await Basis("competitors.show", new { id = rows[0].Id });
        var change = new { request_id = request, basis, id = rows[0].Id, club = "Club" };
        Assert.Equal(ControlErrors.Conflict, (await Send("competitors.save", change with { id = rows[1].Id }, request)).Error?.Code);
        Assert.Equal(ControlErrors.Invalid, (await Send("competitors.save", change)).Error?.Code);
        _workspace.Session.Edits.Replace([new(EditorKind.Competitor, rows[0].Id)]);
        Assert.Equal(ControlErrors.Blocked, (await Send("competitors.save", change, request)).Error?.Code);
        _workspace.Session.Edits.Replace([new(EditorKind.Competitor, rows[1].Id)]);
        await Change("competitors.save", change);
        var again = change with { request_id = Guid.NewGuid(), basis = await Basis("competitors.show", new { id = rows[0].Id }) };
        await _workspace.OpenAsync(FileName);
        Assert.Equal(ControlErrors.Conflict, (await Send("competitors.save", again, again.request_id)).Error?.Code);
        Assert.Null((await _workspace.ReadCompetitorDeskAsync()).Competitors.Single(x => x.Id == rows[1].Id).Values.Club);
    }
}
