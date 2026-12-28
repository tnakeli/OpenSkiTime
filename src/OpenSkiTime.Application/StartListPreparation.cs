using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public sealed record StartListOptions(int Run, Gender? Field = null, int? FirstGroup = null, int? FirstBib = null,
    string? Skip = null, int? ReverseCount = null, IReadOnlyList<StartBlock>? Blocks = null,
    int? RedrawBlock = null, string? ClassifiedResults = null);

/// <summary>Validate the inputs before asking for approval. Only saving the accepted proposal draws random numbers.</summary>
public sealed record StartListPreparation(CompetitionDetails Competition, StartListRevision? Current, StartListRevision? Source,
    StartListPlan Checked, int? RedrawBlock, IReadOnlyList<string> LostMoves, string? TimingVersion)
{
    public static void CheckOtherField(StartListPlan plan, Gender other, IEnumerable<int> reserved)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(reserved);
        if (plan.Gender is null or Gender.Other || other == Gender.Other)
        { throw new DomainValidationException("A start list for all genders cannot be combined with separate Men and Women lists in one competition."); }
        var bibs = reserved.ToHashSet();
        if (plan.Entries.Any(x => bibs.Contains(x.Bib)))
        { throw new DomainValidationException("These bibs are already used by the other field in this competition. Choose a different first bib in Draw settings."); }
    }

    public static void CheckUnlocked(RaceSnapshot race, int run, Gender? field, StartListRevision? current)
    {
        ArgumentNullException.ThrowIfNull(race);
        if (run < 1 || run > race.Competition.Values.RunCount)
        { throw new DomainValidationException("Choose a run of this competition."); }
        if (current?.StartedAt is not null || race.CurrentLists.Any(x => x.Plan.RunNumber == run && x.HasCapture) ||
            current?.SourceNeedsRebuild != true && race.CurrentLists.Any(x => x.Plan.Gender == field && x.Plan.RunNumber > run))
        { throw new DomainValidationException("Timing or a later start list has locked this run."); }
    }

    public static StartListPreparation Prepare(RaceReading reading, ITimingDecoderFactory decoders, StartListOptions options)
    {
        ArgumentNullException.ThrowIfNull(reading);
        ArgumentNullException.ThrowIfNull(options);
        var race = reading.Race;
        var competition = race.Competition;
        var desk = race.Desk;
        var run = options.Run;
        var flex = DrawPlanning.IsFlexible(competition, race.StartLists);
        var entered = desk.Participations.Where(x => x.CompetitionId == competition.Id && x.Participates).Select(x => x.CompetitorId).ToHashSet();
        var entrants = desk.Competitors.Where(x => entered.Contains(x.Id)).ToArray();
        var field = options.Field;
        if (!flex)
        {
            if (field is not null || options.Blocks is not null || options.RedrawBlock is not null)
            { throw new DomainValidationException("A FIS draw uses the full competition and has no class blocks."); }
            var genders = entrants.Select(x => x.Values.Gender).Distinct().ToArray();
            if (genders.Length != 1 || genders[0] is not (Gender.Male or Gender.Female))
            { throw new DomainValidationException(DrawPlanning.MixedEntriesReason(competition, entrants)); }
            field = genders[0];
        }
        else if (options.FirstGroup is not null || options.ReverseCount is not null)
        { throw new DomainValidationException("Choose first groups and reversal within each Club block."); }

        var current = race.CurrentLists.SingleOrDefault(x => x.Plan.RunNumber == run && x.Plan.Gender == field);
        var source = race.CurrentLists.SingleOrDefault(x => x.Plan.RunNumber == run - 1 && x.Plan.Gender == field);
        CheckUnlocked(race, run, field, current);
        if (run == 1 && (options.ReverseCount is not null || options.ClassifiedResults is not null) ||
            run > 1 && (options.FirstGroup is not null || options.FirstBib is not null || options.Skip is not null || options.RedrawBlock is not null))
        { throw new DomainValidationException("Use draw and bib settings for Run 1 and results settings for later runs."); }
        if (run > 1 && (source is null || source.SourceNeedsRebuild || current is null && source.StartedAt is null))
        { throw new DomainValidationException("Prepare and start the previous run of this field first."); }
        if (current?.Plan.Changes?.Any(x => x.Kind == StartListChangeKind.AddLateEntry) == true)
        { throw new DomainValidationException("This list has recorded late entries and cannot be replaced."); }
        StartOrderSetup? setup = null;
        if (flex)
        {
            var starters = entrants.Where(x => field is null || x.Values.Gender == field).ToArray();
            var classes = source is null ? DrawPlanning.ResolveDrawClasses(desk, starters, out _)
                : source.Plan.Entries.ToDictionary(x => x.Entrant.CompetitorId, x => x.Entrant.Class);
            var defaults = DrawPlanning.Blocks(starters, desk, classes, current, source).Select(x => x.Block).ToArray();
            if (options.RedrawBlock is { } block && (current?.Plan.Setup is null || block < 1 || block > defaults.Length ||
                options.Blocks is not null || options.FirstBib is not null || options.Skip is not null ||
                defaults.Any(x => x.Seed.Length == 0) || defaults.Length != current.Plan.Setup.Blocks.Count))
            { throw new DomainValidationException("Choose one saved Run 1 block without changing other draw settings."); }
            if (options.Blocks is { } configured)
            {
                var wanted = defaults.SelectMany(x => x.Classes).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!wanted.SetEquals(configured.SelectMany(x => x.Classes)))
                { throw new DomainValidationException("Use every class from this field in exactly one block."); }
            }
            setup = new((options.Blocks ?? defaults).Select((b, i) => b with
            {
                // A fixed validation value checks ranges and class coverage without consuming a race seed.
                Seed = run == 1 ? options.RedrawBlock is { } selected && selected != i + 1 ? b.Seed : "validation" : ""
            }).ToArray());
        }
        if (run == 1)
        {
            var bibs = current?.Plan.Changes?.LastOrDefault(x => x.Kind == StartListChangeKind.AssignBibs);
            var skip = options.Skip is { } text ? DrawPlanning.AssignBibs(1, text).SkippedBibs :
                bibs is null ? current?.Plan.Options.SkippedBibs : bibs.SkippedBibs;
            var draw = new DrawOptions(options.FirstGroup ?? current?.Plan.Options.FirstGroup ?? 15, 30,
                options.FirstBib ?? bibs?.FirstBib ?? current?.Plan.Options.FirstBib ?? 1, skip);
            var checkedPlan = DrawPlanning.FirstRun(competition, desk, field, draw, "validation", setup);
            foreach (var other in race.StartLists.Revisions.Where(x => x.Plan.RunNumber == 1 && x.Plan.Gender != field)
                .GroupBy(x => x.Plan.Gender))
            {
                var latest = other.MaxBy(x => x.Revision)!;
                var approved = other.Where(x => x.ApprovedAt is not null).MaxBy(x => x.Revision);
                var reserved = latest.Plan.Entries.Concat(approved?.Plan.Entries ?? []).Select(x => x.Bib);
                CheckOtherField(checkedPlan, other.Key ?? Gender.Other, reserved);
            }
            var lost = (current?.Plan.Changes ?? []).Where(x => x.Kind == StartListChangeKind.Move)
                .Select(x => $"Bib {current!.Plan.Entries.First(e => e.Entrant.CompetitorId == x.CompetitorId).Bib} to position {x.ToPosition}").ToArray();
            return new(competition, current, null, checkedPlan, options.RedrawBlock, lost, null);
        }

        var previous = reading.Runs.Single(x => x.List.Id == source!.Id);
        var captured = TimingReplay.HasSourceTiming(previous.Source, decoders);
        var usesResults = setup is null || setup.UsesResults(run);
        if (captured && options.ClassifiedResults is not null)
        { throw new DomainValidationException("This run has timing data. External results cannot replace it."); }
        if (captured && !previous.Timing.Complete && usesResults)
        { throw new DomainValidationException(LaterRunSource.Incomplete(previous.Timing, run - 1, run).Message); }
        if (!usesResults && options.ClassifiedResults is not null)
        { throw new DomainValidationException("These blocks use start order. Omit external results."); }
        var measured = captured && previous.Timing.Complete;
        IReadOnlyList<RunFinish> results = measured ? previous.Timing.ToRunFinishes()
            : options.ClassifiedResults is { } input ? RunResultInput.ParseTsv(input, source!, setup)
            : usesResults ? current?.Plan.SourceResults ?? [] : [];
        var reversal = options.ReverseCount ?? current?.Plan.Options.ReverseCount ?? source!.Plan.Options.ReverseCount;
        var replay = DrawPlanning.LaterRun(source!, current, results, reversal, setup);
        return new(competition, current, source, replay.Plan, null, replay.Unreplayable,
            measured ? TimingReplay.InputVersion(previous.Source) : null);
    }

    public SaveStartList Materialize(CompetitorDeskDetails desk, RaceEnvironment environment, string user)
    {
        ArgumentNullException.ThrowIfNull(desk);
        ArgumentNullException.ThrowIfNull(environment);
        var plan = Checked;
        if (plan.RunNumber == 1)
        {
            plan = DrawPlanning.Draw(Competition, desk, plan.Gender, plan.Options, environment, plan.Setup, RedrawBlock);
        }
        return new(plan, desk.Revision, user, DrawPlanning.Reason(plan.RunNumber, Current), environment.Clock.GetUtcNow(), TimingVersion);
    }
}
