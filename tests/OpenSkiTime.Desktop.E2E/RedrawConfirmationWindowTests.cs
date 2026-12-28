using FlaUI.Core.Definitions;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Tests;
using OpenSkiTime.Tests.FullRace;
using Xunit;

namespace OpenSkiTime.Desktop.E2E;

public sealed class RedrawConfirmationWindowTests
{
    // Draw again replaces a saved Run 1 list, so the real window asks first: cancelling keeps the saved list,
    // confirming saves a new revision. The first Draw runs without a prompt.
    [DesktopE2EFact]
    public void DrawAgainAsksForConfirmationInTheRealWindow()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-e2e", Guid.NewGuid().ToString("N"));
        var race = new SyntheticRace();
        var file = Path.Combine(root, "Synthetic Redraw Cup 2026.ost");
        using var app = DesktopApp.Launch(root, local => File.WriteAllBytes(Path.Combine(local, "fis-points-list.zip"), race.PointsListArchive()));
        var office = new RaceOffice(app, race);
        try
        {
            office.CreateSeries(file);
            office.CreateCompetition();
            office.ImportCompetitors();
            office.DrawFirstRun();
            Assert.Empty(app.Window.ModalWindows);
            var drawn = SeriesFileEvidence.StartOrder(file, 1);
            var revision = SeriesFileEvidence.LatestRevision(file, 1);
            Assert.Equal(SyntheticRace.AthleteCount, drawn.Count);

            // Cancel: the dialog explains the effects and the saved list stays as it was.
            app.Click("Draw again");
            var dialog = app.Retry(() => app.Window.ModalWindows.FirstOrDefault(x => x.Title == "Draw again"));
            Assert.NotNull(app.TryByName("Draw again replaces the saved Run 1 start list with a new draw. Bibs and the start order will change, and all recorded moves and bib changes are lost.", scope: dialog));
            app.Click("Keep start list", dialog);
            app.WaitUntil(() => app.Window.ModalWindows.Length == 0, "redraw dialog closed");
            Assert.Equal(revision, SeriesFileEvidence.LatestRevision(file, 1));
            Assert.Equal(drawn, SeriesFileEvidence.StartOrder(file, 1));

            // Confirm: a new revision is saved.
            app.Click("Draw again");
            dialog = app.Retry(() => app.Window.ModalWindows.FirstOrDefault(x => x.Title == "Draw again"));
            app.Click("Draw again", dialog);
            app.WaitUntil(() => app.Window.ModalWindows.Length == 0 && SeriesFileEvidence.LatestRevision(file, 1) == revision + 1,
                "new revision saved", TimeSpan.FromSeconds(30));
        }
        catch
        {
            File.WriteAllText(FullRaceWindowTests.Output("uia-failure-redraw.txt"), app.Tree());
            app.Screenshot(FullRaceWindowTests.Output("steps"), "redraw-failure.png");
            throw;
        }
    }

    private const string BlockMessage = "Draw block again replaces the selected block with a new draw. Bibs and the start order of that block will change, and all recorded moves and bib changes are lost.";

    // Club flexible race: the first Draw is unprompted; Draw block again asks once, cancel keeps the saved list and
    // every block order, confirm saves a new revision and redraws only the selected block.
    [DesktopE2EFact]
    public async Task DrawBlockAgainAsksOnceInTheRealWindow()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-e2e", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(root, "Synthetic Club Redraw 2026.ost");
        await CreateClubRaceAsync(file);
        using var app = DesktopApp.Launch(root);
        var office = new RaceOffice(app, new SyntheticRace());
        try
        {
            office.OpenSeries(file);
            office.OpenRun("Start lists", 1, "TR");
            app.Click("Draw");
            app.WaitUntil(() => app.TryByName("Start list ready") is not null, "draw saved", TimeSpan.FromSeconds(30));
            Assert.Empty(app.Window.ModalWindows);
            var drawn = SeriesFileEvidence.StartOrder(file, 1);
            var revision = SeriesFileEvidence.LatestRevision(file, 1);
            Assert.Equal(12, drawn.Count);

            ExpandSetup(app);
            SelectBlock(app, 0);
            // The button reads "Draw #1 again" for the selected block; it is found by its name.
            DesktopApp.Invoke(app.ById("DrawBlockAgainButton"));
            var dialog = app.Retry(() => app.Window.ModalWindows.FirstOrDefault(x => x.Title == "Draw block again"));
            Assert.NotNull(app.TryByName(BlockMessage, scope: dialog));
            app.Click("Keep start list", dialog);
            app.WaitUntil(() => app.Window.ModalWindows.Length == 0, "block redraw dialog closed");
            Assert.Equal(revision, SeriesFileEvidence.LatestRevision(file, 1));
            Assert.Equal(drawn, SeriesFileEvidence.StartOrder(file, 1));

            DesktopApp.Invoke(app.ById("DrawBlockAgainButton"));
            dialog = app.Retry(() => app.Window.ModalWindows.FirstOrDefault(x => x.Title == "Draw block again"));
            app.Click("Draw block again", dialog);
            app.WaitUntil(() => app.Window.ModalWindows.Length == 0 && SeriesFileEvidence.LatestRevision(file, 1) == revision + 1,
                "new revision saved", TimeSpan.FromSeconds(30));
            Assert.Empty(app.Window.ModalWindows); // a single prompt: the full draw path does not ask again
            var redrawn = SeriesFileEvidence.StartOrder(file, 1);
            // The first block (class N10, six racers) is drawn again; the second block (positions 7-12) keeps its order and bibs.
            Assert.All(drawn, x => Assert.NotEmpty(x.Code));
            Assert.Equal(SecondBlock(drawn), SecondBlock(redrawn));
        }
        catch
        {
            File.WriteAllText(FullRaceWindowTests.Output("uia-failure-redraw-block.txt"), app.Tree());
            app.Screenshot(FullRaceWindowTests.Output("steps"), "redraw-block-failure.png");
            throw;
        }
    }

    // A started run stays locked: the window offers neither redraw and no confirmation dialog opens.
    [DesktopE2EFact]
    public async Task StartedRunRefusesRedrawWithoutAConfirmationDialog()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-e2e", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(root, "Synthetic Club Locked 2026.ost");
        await CreateClubRaceAsync(file);
        using (var first = DesktopApp.Launch(root))
        {
            var drawer = new RaceOffice(first, new SyntheticRace());
            drawer.OpenSeries(file);
            drawer.OpenRun("Start lists", 1, "TR");
            first.Click("Draw");
            first.WaitUntil(() => first.TryByName("Start list ready") is not null, "draw saved", TimeSpan.FromSeconds(30));
        }
        await using (var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory()))
        {
            var series = await workspace.OpenAsync(file);
            var list = (await workspace.ReadStartListsAsync(series.Competitions[0].Id)).Revisions.Single();
            await workspace.MarkRunStartedAsync(list.Id, (await workspace.ReadAsync()).Revision, "Starter", DateTimeOffset.UtcNow);
        }
        var revision = SeriesFileEvidence.LatestRevision(file, 1);
        var order = SeriesFileEvidence.StartOrder(file, 1);

        using var app = DesktopApp.Launch(root);
        var office = new RaceOffice(app, new SyntheticRace());
        try
        {
            office.OpenSeries(file);
            office.OpenRun("Start lists", 1, "TR");
            app.WaitUntil(() => app.TryByName("Run started") is not null, "started run shown");
            var again = app.Retry(() => app.Window.FindAllDescendants(app.By.ByName("Draw again").And(app.By.ByControlType(ControlType.Button))).FirstOrDefault());
            Assert.True(again.IsEnabled); // the button stays active and reports why the run is locked
            DesktopApp.Invoke(again);
            app.WaitUntil(() => app.TryByName("Run 1 has started. Its starting order is locked.") is not null, "locked reason shown");
            Assert.Empty(app.Window.ModalWindows);
            ExpandSetup(app);
            Assert.False(app.ById("DrawBlockAgainButton").IsEnabled);
            Assert.Equal(revision, SeriesFileEvidence.LatestRevision(file, 1));
            Assert.Equal(order, SeriesFileEvidence.StartOrder(file, 1));
        }
        catch
        {
            File.WriteAllText(FullRaceWindowTests.Output("uia-failure-redraw-locked.txt"), app.Tree());
            app.Screenshot(FullRaceWindowTests.Output("steps"), "redraw-locked-failure.png");
            throw;
        }
    }

    // The setup expander collapses once a list is saved; open it so the block grid and button are reachable.
    private static void ExpandSetup(DesktopApp app)
    {
        if (app.Window.FindFirstDescendant(app.By.ByAutomationId("DrawSetupGrid")) is { IsOffscreen: false }) { return; }
        DesktopApp.Invoke(app.ByName("Start order · first run"));
        app.Retry(() => app.Window.FindFirstDescendant(app.By.ByAutomationId("DrawSetupGrid")) is { IsOffscreen: false } g ? g : null);
    }

    private static void SelectBlock(DesktopApp app, int index)
    {
        var row = app.Retry(() => app.ById("DrawSetupGrid").FindAllDescendants(app.By.ByControlType(ControlType.DataItem)).ElementAtOrDefault(index));
        if (row.Patterns.SelectionItem.IsSupported) { row.Patterns.SelectionItem.Pattern.Select(); } else { DesktopApp.Invoke(row); }
    }

    private static List<(int Position, int Bib, string Code)> SecondBlock(IReadOnlyList<(int Position, int Bib, string Code)> order)
        => [.. order.Where(x => x.Position > 6)];

    private static async Task CreateClubRaceAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var date = new DateOnly(2026, 11, 7);
        await using var setup = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var series = await setup.CreateAsync(path, new("Synthetic Club Redraw", "Test", "Club", date, date, "FIN", "2026/27"));
        series = await setup.SaveCompetitionAsync(null, new("Training race", "TR", date, Discipline.GiantSlalom, RaceType.Club, 2, 0), series.Revision);
        var competition = series.Competitions[0];
        var revision = (await setup.SaveCategoryRuleAsync(null, new("N10", 2016, 2016, Gender.Female, 0), series.Revision)).Revision;
        revision = (await setup.SaveCategoryRuleAsync(null, new("M10", 2016, 2016, Gender.Male, 1), revision)).Revision;
        for (var i = 0; i < 12; i++)
        {
            var athlete = new CompetitorValues("RACER" + i, "Young", 2016, "SYN" + (100 + i), null, "Club", i % 2 == 0 ? Gender.Female : Gender.Male);
            revision = (await setup.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision)).Revision;
        }
    }
}
