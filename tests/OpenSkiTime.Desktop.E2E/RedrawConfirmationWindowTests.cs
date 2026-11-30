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
}
