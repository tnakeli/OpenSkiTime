using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

/// <summary>A test import replaces history. The desktop reopens the file after the transaction.</summary>
public sealed class SkiAlpProControl(Func<bool> advanced, ITimingDecoderFactory decoders,
    Func<string, Action<string>, CancellationToken, Task<SkiAlpProRace>> read,
    Func<IReadOnlyList<FisPointsListInfo>> knownLists,
    Func<SkiAlpProCommit, CommandContext, CancellationToken, Task> save)
{
    private sealed record Preview(ReadBasis Basis, string Event, string Path, SkiAlpProRace Race, SkiAlpProScope Scope,
        SkiAlpProCommit Commit, SkiAlpProReplacement? Replacement);

    private void Check(SeriesWorkspace workspace)
    {
        if (!advanced()) { throw new ControlException(ControlErrors.Blocked, "Ski-Alp-Pro test imports require advanced mode."); }
        if (!workspace.CanSwitchFileFromClient)
        { throw new ControlException(ControlErrors.Blocked, "Leave Timing before reviewing a test import."); }
    }

    private async Task<Preview> ReadAsync(Guid instance, CommandArguments args, SeriesWorkspace workspace, ControlFiles files,
        CancellationToken ct)
    {
        Check(workspace);
        var generation = workspace.Session.Generation;
        var path = files.CheckPath(args.Text("path")!, ControlFileKind.SkiAlpPro);
        // The reader can open a second file beside the one the operator chose.
        var race = await read(path, p => files.CheckPath(p, ControlFileKind.SkiAlpPro), ct);
        var view = await workspace.ReadOverviewAsync(ct: ct);
        var series = view.Series;
        var target = args.Text("competition") is { } name ? ReadQuery.Resolve(series, name) : null;
        if (target is not null && args.Text("codex") is not null)
        { throw CommandArguments.Invalid("Give a codex only for a new competition."); }
        var scope = Enum.Parse<SkiAlpProScope>(args.Text("scope")!);
        var replacement = target is null ? null : await workspace.ReadSkiAlpProReplacementAsync(target.Id, ct);
        var request = new SkiAlpProImportRequest(race, scope, series, view.Desk, target?.Id, args.Text("codex") ?? race.Codex,
            knownLists(), workspace.Session.Operator, workspace.Environment.Clock.GetLocalNow());
        var commit = SkiAlpProImport.Build(request, decoders, workspace.Environment.NewId) with { ReviewedReplacement = replacement };
        if (generation != workspace.Session.Generation) { throw ReadQuery.Conflict(); }
        // IDs and the time of this preview are private. Compare all inputs, then save the original prepared import.
        var evidence = ReadQuery.Digest(new
        {
            path, race.FileName, race.FileHash, race.TimesFileName, race.TimesFileHash, scope, request.NewCodex,
            request.Operator, request.KnownLists, replacement, commit.Competition, commit.Notices
        });
        return new(new(instance, generation, series.Id, series.Revision, target?.Id, Evidence: evidence),
            series.Values.Name, path, race, scope, commit, replacement);
    }

    internal async Task<ControlReply> PreviewAsync(ReadQuery query, SeriesWorkspace workspace, ControlFiles files, CancellationToken ct)
    {
        Preview preview;
        try { preview = await ReadAsync(query.Basis.Instance, query.Args, workspace, files, ct); }
        catch (DomainValidationException ex) { throw CommandArguments.Invalid(ex.Message); }
        query.Basis = preview.Basis;
        var race = preview.Race;
        var commit = preview.Commit;
        return query.Answer(new
        {
            preview.Event, race.FileName, race.TimesFileName, race.Date, race.Title, race.Discipline, race.Codex,
            preview.Scope, available = SkiAlpProImport.AvailableScopes(race),
            target = commit.Competition.ShortLabel, commit.IsNewCompetition,
            competitors = commit.Athletes.Count, entered = commit.Athletes.Count(x => x.Entered),
            runs = race.Runs.Select(SkiAlpProRunStatistics.Of), commit.Notices, preview.Replacement
        });
    }

    internal async Task<PreparedChange> PrepareAsync(Guid instance, ControlCommand command, CommandArguments args,
        SeriesWorkspace workspace, ControlFiles files, CancellationToken ct)
    {
        var proposal = await ReadAsync(instance, args, workspace, files, ct);
        var hash = ReadQuery.Digest(proposal.Basis);
        if (args.Text("basis") != hash) { throw ReadQuery.Conflict(); }
        var commit = proposal.Commit;
        var race = proposal.Race;
        var description = $"{proposal.Event} · {commit.Competition.ShortLabel} · {SkiAlpProImport.ScopeLabel(proposal.Scope)} · " +
            $"{commit.Athletes.Count} competitors · {proposal.Path}" + (race.TimesFileName is null ? "" : $" + {race.TimesFileName}");
        if (proposal.Replacement is { } old)
        {
            description += $" · Back up the event, then replace {old.Entries} entries, {old.StartLists} lists, " +
                $"{old.TimingSessions} timing sessions, {old.RawPackets} inputs, {old.TimingChanges} corrections, " +
                $"{old.ApprovedResults} approved results and {old.TimingReports} report records.";
            if (old.DeviceSessions > 0) { description += " Includes timing from real devices."; }
        }
        var target = new CommandTarget(proposal.Basis.Generation, commit.SeriesId, proposal.Basis.Competition);
        var change = new PreparedChange(target, command.Risk, commit.IsNewCompetition ? "Create a test race" : "Replace all race data with test data",
            description, hash, new(EditorKind.Import), async (context, token) =>
            {
                Check(workspace);
                if (context.Operator != commit.Operator || workspace.Session.Edits.Blocking(null) is not null)
                { throw new SeriesConflictException(); }
                await save(commit, context, token);
            });
        return commit.IsNewCompetition ? change : LiveDestinationGuard.Protect(workspace, change, commit.CompetitionId);
    }
}
