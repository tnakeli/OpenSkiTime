using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public sealed record CopyDifference(string Field, string Current, string New);

/// <summary>Apply the same preview as the open editors to a private draft. Saving never reads a newer source.</summary>
public sealed record SavedRaceCopy(IReadOnlyList<CopyDifference> Differences, CompetitionValues? Competition = null,
    RaceInformation? Information = null, IReadOnlyList<CategoryRuleValues>? Categories = null)
{
    private static CopyDifference[] Apply(IReadOnlyList<CopyField> fields)
    {
        foreach (var field in fields) { field.Apply(); }
        return fields.Select(x => new CopyDifference(x.Field, x.Current, x.New)).ToArray();
    }

    public static SavedRaceCopy Rules(IReadOnlyList<CategoryRuleValues> source, SeriesOverview target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        var existing = target.Desk.Categories.Select(x => x.Values).OrderBy(x => x.DisplayOrder).ToArray();
        var rules = source.Select(x => x.Validated(target.Series.Values.EndDate.Year)).ToArray();
        return new(Apply(RaceCopy.CategoryRules(rules, existing)), Categories: rules);
    }

    private static CopyInput<int?> Number(int? before, Action<int?> assign) => new(RaceCopy.Number(before), assign);

    public static SavedRaceCopy Course(CompetitionValues source, RaceSnapshot target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var values = target.Competition.Values;
        var series = target.Series.Values;
        var calendar = values.Calendar ?? new(FisSeason.FromSeries(series.Season, values.Date), series.Location, series.Nation, "", "");
        var original = calendar.TechnicalDelegate ?? new("", "", "", "");
        var td = original;
        var fields = RaceCopy.CourseAndDelegate(source,
            new(new(values.CourseName ?? "", x => values = values with { CourseName = x }),
                new(values.HomologationNumber ?? "", x => values = values with { HomologationNumber = x }),
                Number(values.StartAltitudeMeters, x => values = values with { StartAltitudeMeters = x }),
                Number(values.FinishAltitudeMeters, x => values = values with { FinishAltitudeMeters = x }),
                Number(values.VerticalDropMeters, x => values = values with { VerticalDropMeters = x }),
                Number(values.CourseLengthMeters, x => values = values with { CourseLengthMeters = x })),
            new(new(td.LastName, x => td = td with { LastName = x }), new(td.FirstName, x => td = td with { FirstName = x }),
                new(td.Nation, x => td = td with { Nation = x }), new(td.Number, x => td = td with { Number = x })));
        var changes = Apply(fields);
        if (td != original)
        {
            values = values with { Calendar = calendar with { TechnicalDelegate = td with { OriginalName = "" } } };
        }
        return new(changes, Competition: values.Validated());
    }

    public static SavedRaceCopy Race(CopyTarget part, RaceInformation source, RaceSnapshot target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var values = target.Information.WithRunsFor(target.Competition.Values);
        var runs = values.Runs.ToArray();
        var jury = values.Jury.ToDictionary(x => x.Function, x => x.Person);
        CopyRun Details(int i)
        {
            var run = runs[i];
            return new(run.Number, new(run.StartTime, x => runs[i] = runs[i] with { StartTime = x }),
                Number(run.Gates, x => runs[i] = runs[i] with { Gates = x }),
                Number(run.TurningGates, x => runs[i] = runs[i] with { TurningGates = x }),
                new(new(run.Course, x => runs[i] = runs[i] with { Course = x }),
                    new(run.Homologation, x => runs[i] = runs[i] with { Homologation = x }),
                    Number(run.StartAltitude, x => runs[i] = runs[i] with { StartAltitude = x }),
                    Number(run.FinishAltitude, x => runs[i] = runs[i] with { FinishAltitude = x }),
                    Number(run.Drop, x => runs[i] = runs[i] with { Drop = x }),
                    Number(run.Length, x => runs[i] = runs[i] with { Length = x })));
        }
        var fields = part switch
        {
            CopyTarget.Runs => RaceCopy.Runs(source, Enumerable.Range(0, runs.Length).Select(Details)),
            CopyTarget.Organization => RaceCopy.Organization(source,
                RaceInformation.JuryFunctions.Select(f => new CopyOfficial(f, jury.GetValueOrDefault(f) ?? new("", "", ""), x => jury[f] = x)),
                runs.Select((run, i) => new CopyOrganization(run.Number, run.CourseSetter, x => runs[i] = runs[i] with { CourseSetter = x },
                    run.Forerunners ?? [], x => runs[i] = runs[i] with { Forerunners = x.ToArray() }))),
            _ => throw new ArgumentOutOfRangeException(nameof(part))
        };
        var changes = Apply(fields);
        values = values with
        {
            Runs = runs,
            Jury = RaceInformation.JuryFunctions.Where(jury.ContainsKey).Select(f => new RaceOfficial(f, jury[f])).ToArray()
        };
        values.Validate(target.Competition.Values.RunCount);
        return new(changes, Information: values);
    }
}
