namespace OpenSkiTime.Application;

public sealed record SetupItem(string Label, bool Given);

/// <summary>
/// The parameters Race setup counts on each tab, and whether each is given. FIS-only parameters (codex, category,
/// season, homologation, technical delegate) count only in a FIS race. Measured race-day facts (weather, temperatures)
/// and timing data are not parameters and are not counted.
/// </summary>
public static class RaceSetupChecklist
{
    public sealed record CompetitionFields(string ShortName, string EventName, string Date, string Location, string Nation,
        bool Fis, string Category, string Codex, string Season);

    public sealed record CourseFields(bool Fis, string Course, string Homologation, string StartAltitude, string FinishAltitude,
        string Drop, string Length, string TdSurname, string TdFirstName, string TdNation, string TdNumber);

    public sealed record RunPeople(int Number, string SetterSurname, int Forerunners);

    public sealed record RunCourse(int Number, string Gates, string TurningGates, string StartTime, string Course,
        string StartAltitude, string FinishAltitude, string Drop, string Length, string Homologation);

    private static bool Given(string? value) => !string.IsNullOrWhiteSpace(value);

    public static IReadOnlyList<SetupItem> Competition(CompetitionFields c)
    {
        ArgumentNullException.ThrowIfNull(c);
        List<SetupItem> items = [new("Short name", Given(c.ShortName)), new("Event name", Given(c.EventName)), new("Date", Given(c.Date)),
            new("Location", Given(c.Location)), new("Nation", Given(c.Nation))];
        if (c.Fis) { items.AddRange([new("FIS category", Given(c.Category)), new("FIS codex", Given(c.Codex)), new("FIS season", Given(c.Season))]); }
        return items;
    }

    public static IReadOnlyList<SetupItem> CourseAndDelegate(CourseFields c)
    {
        ArgumentNullException.ThrowIfNull(c);
        List<SetupItem> items = [new("Course", Given(c.Course)), new("Start altitude", Given(c.StartAltitude)),
            new("Finish altitude", Given(c.FinishAltitude)), new("Vertical drop", Given(c.Drop)), new("Course length", Given(c.Length))];
        if (c.Fis)
        {
            items.AddRange([new("Homologation", Given(c.Homologation)), new("TD surname", Given(c.TdSurname)), new("TD first name", Given(c.TdFirstName)),
                new("TD nation", Given(c.TdNation)), new("TD number", Given(c.TdNumber))]);
        }
        return items;
    }

    public static IReadOnlyList<SetupItem> Organization(IReadOnlyList<(string Function, string Surname)> jury, IReadOnlyList<RunPeople> runs)
    {
        ArgumentNullException.ThrowIfNull(jury); ArgumentNullException.ThrowIfNull(runs);
        return jury.Select(x => new SetupItem(x.Function, Given(x.Surname)))
            .Concat(runs.SelectMany(run => new SetupItem[]
            {
                new($"Run {run.Number} course setter", Given(run.SetterSurname)),
                new($"Run {run.Number} forerunners", run.Forerunners > 0),
            })).ToArray();
    }

    public static IReadOnlyList<SetupItem> Runs(IReadOnlyList<RunCourse> runs, bool fis)
    {
        ArgumentNullException.ThrowIfNull(runs);
        return runs.SelectMany(run =>
        {
            var label = $"Run {run.Number}";
            List<SetupItem> items = [new($"{label} start time", Given(run.StartTime)), new($"{label} gates", Given(run.Gates)),
                new($"{label} directions", Given(run.TurningGates)), new($"{label} course", Given(run.Course)),
                new($"{label} start altitude", Given(run.StartAltitude)), new($"{label} finish altitude", Given(run.FinishAltitude)),
                new($"{label} vertical drop", Given(run.Drop)), new($"{label} course length", Given(run.Length))];
            if (fis) { items.Add(new($"{label} homologation", Given(run.Homologation))); }
            return items;
        }).ToArray();
    }

    // The machine's timing report defaults: the two officials and the six standard equipment rows (brand and model).
    public static IReadOnlyList<SetupItem> TimingReport(string chiefSurname, string timekeeperSurname,
        IReadOnlyList<(string Label, string Brand, string Model)> equipment)
    {
        ArgumentNullException.ThrowIfNull(equipment);
        return new SetupItem[] { new("Chief of timing", Given(chiefSurname)), new("Timekeeper", Given(timekeeperSurname)) }
            .Concat(equipment.Select(x => new SetupItem(x.Label, Given(x.Brand) && Given(x.Model)))).ToArray();
    }
}
