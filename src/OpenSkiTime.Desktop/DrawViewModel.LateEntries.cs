using Avalonia.Controls;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class DrawViewModel
{
    public bool CanAddTimingCompetitor => Views.Timing._timingList?.Plan.RunNumber == 1;
    public bool CanAddDrawCompetitor => DrawRun == 1 && CanEditStartList;

    internal Task ShowLateEntryAsync(Window owner, bool fromTiming) => Views.Window.GuardAsync(async () =>
    {
        var shown = fromTiming ? Views.Timing._timingList : DrawRevision;
        if (shown is null || shown.Plan.RunNumber != 1 || (!fromTiming && !CanAddDrawCompetitor)) { return; }
        var lists = await workspace.ReadStartListsAsync(shown.Plan.CompetitionId);
        var desk = await workspace.ReadCompetitorDeskAsync();
        if (lists.SeriesRevision != desk.Revision) { throw new SeriesConflictException(); }
        var list = lists.Revisions.Single(x => x.Id == shown.Id);
        var otherBibs = lists.Revisions.Where(x => x.Plan.RunNumber == 1 && x.Plan.Gender != list.Plan.Gender)
            .GroupBy(x => x.Plan.Gender).SelectMany(g => new[] { g.MaxBy(x => x.Revision), g.Where(x => x.ApprovedAt is not null).MaxBy(x => x.Revision) })
            .OfType<StartListRevision>().SelectMany(x => x.Plan.Entries).Select(x => x.Bib).ToArray();
        var downstream = lists.Revisions.Any(x => x.Plan.RunNumber > 1 && x.Plan.Gender == list.Plan.Gender);
        var dialog = new LateEntryDialog(list, desk, Views.Competitors._fisList, otherBibs, Views.Timing.Operator, downstream,
            request => workspace.AddLateCompetitorAsync(request, Views.Timing.Command() with { Operator = request.Operator }), Views.Window.Clock);
        var saved = await dialog.ShowDialog<DeskMutationResult<StartListRevision>?>(owner);
        if (saved is null) { return; }
        if (Views.Timing._timingList?.Id == saved.Value.Id)
        {
            Views.Timing._timingList = saved.Value with { Plan = saved.Value.Plan with
            { Competition = saved.Value.Plan.Competition with { IntermediateCount = Views.Timing._timingList.Plan.Competition.IntermediateCount } } };
            Views.Timing.RefreshTiming();
            Views.Live.PollLiveTiming();
        }
        if (!Views.Competitors.HasDeskDrafts) { await Views.Competitors.LoadCompetitorDeskAsync(); }
        if (!fromTiming) { await LoadDrawAsync(); }
        Views.Window.SetStatus(downstream ? "Competitor added. Recreate the affected later start lists before timing them." : "Competitor added to the start list.");
    });
}
