using Avalonia.Controls;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    public bool CanAddTimingCompetitor => _timingList?.Plan.RunNumber == 1;
    public bool CanAddDrawCompetitor => DrawRun == 1 && CanEditStartList;

    internal Task ShowLateEntryAsync(Window owner, bool fromTiming) => GuardAsync(async () =>
    {
        var shown = fromTiming ? _timingList : DrawRevision;
        if (shown is null || shown.Plan.RunNumber != 1 || (!fromTiming && !CanAddDrawCompetitor)) { return; }
        var lists = await workspace.ReadStartListsAsync(shown.Plan.CompetitionId);
        var desk = await workspace.ReadCompetitorDeskAsync();
        if (lists.SeriesRevision != desk.Revision) { throw new SeriesConflictException(); }
        var list = lists.Revisions.Single(x => x.Id == shown.Id);
        var otherBibs = lists.Revisions.Where(x => x.Plan.RunNumber == 1 && x.Plan.Gender != list.Plan.Gender)
            .GroupBy(x => x.Plan.Gender).SelectMany(g => new[] { g.MaxBy(x => x.Revision), g.Where(x => x.ApprovedAt is not null).MaxBy(x => x.Revision) })
            .OfType<StartListRevision>().SelectMany(x => x.Plan.Entries).Select(x => x.Bib).ToArray();
        var downstream = lists.Revisions.Any(x => x.Plan.RunNumber > 1 && x.Plan.Gender == list.Plan.Gender);
        var dialog = new LateEntryDialog(list, desk, _fisList, otherBibs, TimingOperator, downstream,
            request => workspace.AddLateCompetitorAsync(request), Clock);
        var saved = await dialog.ShowDialog<DeskMutationResult<StartListRevision>?>(owner);
        if (saved is null) { return; }
        if (_current is not null) { _current = _current with { Revision = Math.Max(_current.Revision, saved.Revision) }; }
        if (_timingList?.Id == saved.Value.Id)
        {
            _timingList = saved.Value with { Plan = saved.Value.Plan with
            { Competition = saved.Value.Plan.Competition with { IntermediateCount = _timingList.Plan.Competition.IntermediateCount } } };
            RefreshTiming();
            PollLiveTiming();
        }
        if (!HasDeskDrafts) { await LoadCompetitorDeskAsync(); }
        if (!fromTiming) { await LoadDrawAsync(); }
        SetStatus(downstream ? "Competitor added. Recreate the affected later start lists before timing them." : "Competitor added to the start list.");
    });
}
