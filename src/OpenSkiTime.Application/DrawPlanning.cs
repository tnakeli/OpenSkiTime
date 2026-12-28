using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>Start-order preparation from saved competitors, points, categories and prior run evidence.</summary>
public static class DrawPlanning
{
    public static bool IsFlexible(CompetitionDetails competition, StartListDesk desk)
    {
        ArgumentNullException.ThrowIfNull(competition);
        ArgumentNullException.ThrowIfNull(desk);
        return competition.Values.RaceType != RaceType.Fis && desk.Revisions.All(x => x.Plan.Setup is not null);
    }

    public static bool IsRunAvailable(StartListDesk desk, int run)
    {
        ArgumentNullException.ThrowIfNull(desk);
        return run == 1 || desk.Revisions.Any(x => x.Plan.RunNumber == run)
            || desk.Revisions.Where(x => x.Plan.RunNumber == run - 1).GroupBy(x => x.Plan.Gender).Any(x => x.MaxBy(y => y.Revision)!.StartedAt is not null);
    }

    public static IReadOnlyList<(StartBlock Block, int Starters)> Blocks(IEnumerable<CompetitorDetails> entrants,
        CompetitorDeskDetails desk, IReadOnlyDictionary<Guid, string> classes, StartListRevision? saved, StartListRevision? source)
    {
        ArgumentNullException.ThrowIfNull(entrants);
        ArgumentNullException.ThrowIfNull(desk);
        ArgumentNullException.ThrowIfNull(classes);
        var blocks = new List<(StartBlock, int)>();
        var counts = entrants.Where(x => classes.ContainsKey(x.Id)).GroupBy(x => classes[x.Id]).ToDictionary(x => x.Key, x => x.Count(), StringComparer.OrdinalIgnoreCase);
        var template = saved?.Plan.Setup ?? (source?.Plan.Setup);
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (template is not null)
        {
            foreach (var block in template.Blocks)
            {
                var present = block.Classes.Where(counts.ContainsKey).ToArray();
                if (present.Length == 0 && saved is null) { continue; }
                var labels = present.Length == 0 ? block.Classes : present;
                blocks.Add((block with { Name = string.Join(" + ", labels), Classes = labels, Seed = saved is null ? "" : block.Seed },
                    present.Sum(x => counts[x])));
                foreach (var c in present) { covered.Add(c); }
            }
        }
        var order = desk.Categories.Select((x, i) => (x.Values.Label, i)).ToDictionary(x => x.Label, x => x.i, StringComparer.OrdinalIgnoreCase);
        foreach (var className in counts.Keys.Where(x => !covered.Contains(x)).OrderBy(x => order.GetValueOrDefault(x, int.MaxValue)).ThenBy(x => x, StringComparer.CurrentCulture))
        { blocks.Add((new(className, [className], new(), new(), ""), counts[className])); }
        return blocks;
    }

    // A FIS draw needs one gender. Names the entered competitors who do not fit the competition (or lack a gender).
    public static string MixedEntriesReason(CompetitionDetails competition, IReadOnlyList<CompetitorDetails> entrants)
    {
        ArgumentNullException.ThrowIfNull(competition);
        ArgumentNullException.ThrowIfNull(entrants);
        static string Names(IEnumerable<CompetitorDetails> rows)
        {
            var names = rows.Select(x => $"{x.Values.Surname} {x.Values.FirstName}".Trim()).OrderBy(x => x, StringComparer.CurrentCulture).ToArray();
            return string.Join(", ", names.Take(8)) + (names.Length > 8 ? $" and {names.Length - 8} more" : "");
        }
        var label = competition.Values.ShortLabel;
        var missing = entrants.Where(x => x.Values.Gender is null).ToArray();
        if (CompetitionGenderRule.Required(competition.Values.Calendar?.Gender) is { } required)
        {
            var wrong = entrants.Where(x => x.Values.Gender is { } g && g != required).ToArray();
            var parts = new List<string>();
            if (wrong.Length > 0)
            {
                parts.Add($"{label} is a {(required == Gender.Male ? "men's" : "women's")} competition, but {wrong.Length} entered competitor{(wrong.Length == 1 ? " is" : "s are")} "
                    + $"{GenderLabels.Format(wrong[0].Values.Gender)}: {Names(wrong)}.");
            }
            if (missing.Length > 0) { parts.Add($"No gender for: {Names(missing)}."); }
            return string.Join(" ", parts) + " Correct the entries or genders in Competitors, then draw; nobody has been filtered out.";
        }
        var counts = entrants.GroupBy(x => x.Values.Gender).OrderBy(x => x.Key)
            .Select(x => $"{x.Count()} {(x.Key is null ? "without gender" : GenderLabels.Format(x.Key))}");
        return $"FIS competitions must contain either Men or Women; {label} has {string.Join(" and ", counts)} entered. "
            + "Set the competition gender in Competitions or correct the entries in Competitors, then draw; nobody has been filtered out.";
    }

    // One saved FIS points list for the entered competitors, or why the draw cannot use one. Competitors without saved
    // points (for example without a Code) draw without points.
    public static (FisPointsListInfo? List, string Issue) DrawPointsSource(CompetitorDeskDetails desk, IEnumerable<Guid> entrantIds)
    {
        ArgumentNullException.ThrowIfNull(desk);
        ArgumentNullException.ThrowIfNull(entrantIds);
        var lists = entrantIds.Select(desk.FisPointsOf).OfType<CompetitorFisPoints>()
            .GroupBy(x => x.ListCode, StringComparer.OrdinalIgnoreCase).OrderByDescending(x => x.Count()).ToArray();
        if (lists.Length == 0)
        { return (null, "No FIS points are saved for the entered competitors. In Competitors, open Update from FIS, choose Update from FIS list and Save."); }
        if (lists.Length > 1)
        {
            return (null, "The entered competitors have points from different FIS lists ("
                + string.Join(", ", lists.Select(x => $"{x.Key}: {x.Count()}")) + "). In Competitors, choose Update from FIS list and Save.");
        }
        return desk.PointsList(lists[0].Key) is { } list ? (list, string.Empty)
            : (null, $"FIS points list {lists[0].Key} is not saved in this series. In Competitors, choose Update from FIS list and Save.");
    }

    public static Dictionary<Guid, string> ResolveDrawClasses(CompetitorDeskDetails desk, IEnumerable<CompetitorDetails> entrants, out string issue)
    {
        ArgumentNullException.ThrowIfNull(desk);
        ArgumentNullException.ThrowIfNull(entrants);
        var classes = new Dictionary<Guid, string>();
        var bad = new List<string>();
        foreach (var entrant in entrants)
        {
            var label = desk.Categories.Count == 0 ? "All" : CategoryResolver.Resolve(entrant.Values, desk.Categories);
            if (label is CategoryResolver.Unclassified or "Ambiguous") { bad.Add($"{entrant.Values.Surname} {entrant.Values.FirstName} ({label.ToLowerInvariant()})".Trim()); }
            classes[entrant.Id] = label;
        }
        issue = bad.Count == 0 ? string.Empty
            : "Every starter needs exactly one class. Check the birth year, gender and category rules in Competitors for: "
                + string.Join(", ", bad.Order(StringComparer.CurrentCulture).Take(8)) + (bad.Count > 8 ? $" and {bad.Count - 8} more." : ".");
        return classes;
    }

    /// <summary>Allocate the actual seeds only at draw time. A block redraw keeps every other saved seed.</summary>
    public static StartListPlan Draw(CompetitionDetails competition, CompetitorDeskDetails desk, Gender? field,
        DrawOptions options, RaceEnvironment environment, StartOrderSetup? setup = null, int? redrawBlock = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (redrawBlock is { } number && (setup is null || number < 1 || number > setup.Blocks.Count))
        { throw new DomainValidationException("Choose a block from the current draw."); }
        if (setup is null) { return FirstRun(competition, desk, field, options, environment.NewDrawSeed()); }
        var blocks = setup.Blocks.ToArray();
        for (var i = 0; i < blocks.Length; i++)
        {
            if (redrawBlock is null || redrawBlock != i + 1 && blocks[i].Seed.Length == 0)
            { blocks[i] = blocks[i] with { Seed = environment.NewDrawSeed() }; }
        }
        // On a partial redraw, fill newly added classes first, just as on the original desktop.
        if (redrawBlock is { } selected)
        { blocks[selected - 1] = blocks[selected - 1] with { Seed = environment.NewDrawSeed() }; }
        return FirstRun(competition, desk, field, options, "", new(blocks));
    }

    internal static StartListPlan FirstRun(CompetitionDetails competition, CompetitorDeskDetails desk, Gender? field,
        DrawOptions options, string seed, StartOrderSetup? setup = null)
    {
        ArgumentNullException.ThrowIfNull(competition);
        ArgumentNullException.ThrowIfNull(desk);
        var ids = desk.Participations.Where(x => x.CompetitionId == competition.Id && x.Participates).Select(x => x.CompetitorId).ToHashSet();
        var discipline = CompetitorFisPoints.DisciplineCode(competition.Values.Discipline);
        if (setup is null)
        {
            var (points, problem) = DrawPointsSource(desk, ids);
            if (points is null) { throw new DomainValidationException(problem); }
            var entered = desk.Competitors.Where(x => ids.Contains(x.Id)).ToArray();
            if (field is null) { throw new DomainValidationException(MixedEntriesReason(competition, entered)); }
            return FisStartOrder.FirstRun(competition.Id, competition.Values, field.Value, entered.Select(x =>
                new DrawEntrant(x.Id, x.Values, desk.FisPointsOf(x.Id)?.For(discipline))).ToArray(), points.ToSource(), options, seed);
        }
        var starters = desk.Competitors.Where(x => ids.Contains(x.Id) && (field is null || x.Values.Gender == field)).ToArray();
        var classes = ResolveDrawClasses(desk, starters, out var issue);
        if (issue.Length > 0) { throw new DomainValidationException(issue); }
        var entrants = starters.Select(x => new DrawEntrant(x.Id, x.Values, desk.FisPointsOf(x.Id)?.For(discipline), classes[x.Id])).ToArray();
        var listCode = entrants.Where(x => x.Points is not null).Select(x => desk.FisPointsOf(x.CompetitorId)!.ListCode)
            .GroupBy(x => x, StringComparer.OrdinalIgnoreCase).OrderByDescending(x => x.Count()).FirstOrDefault()?.Key;
        var list = listCode is null ? null : desk.PointsList(listCode);
        if (setup.UsesPoints && list is null && entrants.Any(x => x.Points is not null))
        { throw new DomainValidationException("No points are saved for the starters. Enter Points in Competitors, or use Update from FIS list, then Save."); }
        return FlexStartOrder.FirstRun(competition.Id, competition.Values, field, entrants, list?.ToSource() ?? PointsListSource.None, options, setup);
    }

    public static LaterRunMoveReplay LaterRun(StartListRevision source, StartListRevision? old, IReadOnlyList<RunFinish> results,
        int reverseCount, StartOrderSetup? setup = null)
    {
        var plan = setup is null ? FisStartOrder.SecondRun(source, results, reverseCount) : FlexStartOrder.LaterRun(source, results, setup);
        return old is null ? new(plan, [], []) : LaterRunSource.ReplayMoves(plan, old.Plan);
    }

    public static SaveStartList Edit(StartListRevision list, StartListChange change, long revision, string user,
        string reason, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(reason);
        var plan = change.Kind == StartListChangeKind.Move ? FisStartOrder.ApplyNewMove(list.Plan, change) : FisStartOrder.Apply(list.Plan, change);
        return new(plan, revision, user, reason.Length > 200 ? reason[..200] : reason, change.Jury?.At ?? at, list.SourceTimingVersion);
    }

    public static IReadOnlySet<Guid> EqualPoints(StartListPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.RunNumber != 1) { return new HashSet<Guid>(); }
        return plan.Setup is not { } setup ? FisStartOrder.EqualPointsCompetitors(plan.Entries)
            : plan.Entries.GroupBy(x => x.Entrant.Class, StringComparer.OrdinalIgnoreCase)
                .Where(g => setup.BlockOf(g.Key)?.FirstRun.Kind == FirstRunKind.ByPoints)
                .SelectMany(g => FisStartOrder.EqualPointsCompetitors(g)).ToHashSet();
    }

    public static IReadOnlyList<int>? SkippedBibs(string text) => FisStartOrder.ParseBibList(text) is { Count: > 0 } bibs ? bibs : null;

    public static (int Automatic, int First, int Last) BibRange(int next, int start, int count, IReadOnlyCollection<int> skipped)
    {
        var bibs = FisStartOrder.Bibs(start, skipped, count);
        return (FisStartOrder.Bibs(next, skipped, 1)[0], bibs[0], bibs[^1]);
    }

    public static StartListChange AssignBibs(int firstBib, string skippedText)
    {
        ArgumentNullException.ThrowIfNull(skippedText);
        var skipped = SkippedBibs(skippedText);
        var reason = $"Bibs assigned from {firstBib}" + (skipped is null ? "" : $", skipping {skippedText.Trim()}");
        if (reason.Length > 200) { reason = reason[..197] + "..."; }
        return new(StartListChangeKind.AssignBibs, reason, FirstBib: firstBib, SkippedBibs: skipped);
    }

    public static string Reason(int run, StartListRevision? old) => old?.SourceNeedsRebuild == true
        ? $"Recreate Run {run} after audited late entry" : run == 1 ? "Draw" : $"Run {run} start order";
}
