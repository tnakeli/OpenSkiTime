using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

/// <summary>One forerunner of a run: the recorded elapsed time, or the state when there is none (for example "DNF").</summary>
public sealed record ForerunnerTimeRow(string Letter, string Surname, string FirstName, long? Hundredths, string State)
{
    public string Time => Hundredths is null ? State : TimingTime.Format(Hundredths);
}

/// <summary>The forerunners of one run in their running order; the gender only when the run has separate start lists.</summary>
public sealed record ForerunnerRun(int Number, Gender? Gender, IReadOnlyList<ForerunnerTimeRow> Rows)
{
    public string Title => $"Run {Number}" + (Gender is { } gender ? " | " + GenderLabels.Format(gender) : "");
}

/// <summary>The printable forerunner times of every run of one competition. Read only: nothing is stored or published.</summary>
public sealed record ForerunnerTimesSheet(string Event, CompetitionValues Competition, IReadOnlyList<ForerunnerRun> Runs, DateTimeOffset GeneratedAt)
{
    public bool HasTimes => Runs.Any(run => run.Rows.Any(x => x.Hundredths is not null));

    /// <summary>Reads the saved timing of every run, whichever run is open or being timed.</summary>
    public static async Task<ForerunnerTimesSheet> ReadAsync(SeriesWorkspace workspace, Guid competitionId, ITimingDecoderFactory decoders,
        DateTimeOffset at, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var reading = await workspace.ReadRaceViewAsync(competitionId, RaceParts.Timing, decoders, ct);
        return FromRuns(reading.Race.Series, reading.Race.Competition, reading.Race.Information, reading.Runs, at);
    }

    public static ForerunnerTimesSheet FromRuns(SeriesDetails series, CompetitionDetails competition,
        RaceInformation? saved, IReadOnlyList<RunReportData> data, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(competition);
        var lists = data.ToLookup(x => x.List.Plan.RunNumber);
        var runs = new List<ForerunnerRun>();
        foreach (var number in Enumerable.Range(1, competition.Values.RunCount).Union(lists.Select(x => x.Key)).Order())
        {
            if (!lists.Contains(number))
            {
                // Not drawn yet: the forerunners already entered for the run.
                var entered = saved?.Runs.FirstOrDefault(x => x.Number == number)?.Forerunners ?? [];
                runs.Add(new(number, null, entered.Select(x => new ForerunnerTimeRow(x.Letter, x.Person.LastName, x.Person.FirstName, null, NotStarted)).ToArray()));
                continue;
            }
            foreach (var list in lists[number].OrderBy(x => x.List.Plan.Gender))
            {
                runs.Add(new(number, lists[number].Count() > 1 ? list.List.Plan.Gender : null, list.Timing.Forerunners.Select(Row).ToArray()));
            }
        }
        return new(series.Values.Name, competition.Values, runs, at);
    }

    private const string NotStarted = "Not started";

    private static ForerunnerTimeRow Row(TimingResult result) => new(result.ForerunnerLetter ?? "", result.Entry.Entrant.Athlete.Surname,
        result.Entry.Entrant.Athlete.FirstName, result.Status == TimingStatus.Finished ? result.Hundredths : null, result.Status switch
        {
            TimingStatus.Ready => NotStarted,
            TimingStatus.OnCourse => "On course",
            TimingStatus.Finished or TimingStatus.Review => "No time",
            _ => result.Status.ToString(),
        });
}
