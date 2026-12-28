using System.Globalization;
using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

public sealed partial class ControlDispatcher
{
    private async Task<PreparedChange> PrepareRaceInformationAsync(Guid instance, ControlCommand command,
        CommandArguments args, CancellationToken ct)
    {
        var generation = workspace.Session.Generation;
        var name = args.Text("competition")!;
        var id = ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), name).Id;
        var race = await workspace.ReadRaceAsync(id, RaceParts.None, ct);
        var basis = new ReadBasis(instance, generation, race.Series.Id, race.Series.Revision, id);
        if (ReadQuery.Resolve(race.Series, name).Id != id || ReadQuery.Digest(basis) != args.Text("basis"))
        { throw ReadQuery.Conflict(); }

        var values = race.Information.WithRunsFor(race.Competition.Values);
        var number = args.Number("run");
        var share = args.Flag("share") == true;
        if (command.Name == "raceinfo.jury")
        {
            var function = args.Text("function")!;
            var previous = values.Jury.FirstOrDefault(x => x.Function == function)?.Person;
            var clear = args.Flag("clear") == true;
            if (clear && HasPerson(args)) { throw CommandArguments.Invalid("Clear the official or give their details."); }
            var person = clear ? new FisPerson("", "", "") : Person(args, previous);
            var members = values.Jury.Where(x => x.Function != function).Append(new(function, person));
            values = values with { Jury = members.OrderBy(x => Array.IndexOf(RaceInformation.JuryFunctions, x.Function)).ToArray() };
        }
        else
        {
            var run = values.Runs.FirstOrDefault(x => x.Number == number)
                ?? throw CommandArguments.Invalid("Choose a run of this race.");
            var edited = command.Name switch
            {
                "raceinfo.run" => RunDetails(args, run),
                "raceinfo.forerunner" => Forerunners(args, run, values),
                "weather.apply" => run with
                {
                    Weather = ForecastUpdate.Apply((changes() ?? throw ReadQuery.Conflict()).LookupItem<WeatherHour>(args), run.Weather ?? new())
                },
                _ => throw CommandArguments.Invalid("Unknown race information command.")
            };
            values = values with { Runs = values.Runs.Select(x => x.Number == number ? edited : x).ToArray() };
        }
        values.Validate(race.Competition.Values.RunCount);
        return new(new(generation, race.Series.Id, id, number), command.Risk, "Save race information",
            race.Competition.Values.ShortLabel, ReadQuery.Digest(new { basis, values, share }),
            new(EditorKind.RaceInformation, Competition: share ? null : id),
            (context, token) => workspace.SavePreparedRaceInformationAsync(id, values, race.Series.Revision, share, context, token));
    }

    private static bool HasPerson(CommandArguments args) =>
        args.Text("first_name") is not null || args.Text("surname") is not null || args.Text("nation") is not null;

    private static FisPerson Person(CommandArguments args, FisPerson? old) => new(
        args.Text("first_name")?.Trim() ?? old?.FirstName ?? "",
        args.Text("surname")?.Trim().ToUpperInvariant() ?? old?.LastName ?? "",
        args.Text("nation")?.Trim().ToUpperInvariant() ?? old?.Nation ?? "", old?.Number ?? "");

    private static RaceRunInformation Forerunners(CommandArguments args, RaceRunInformation run, RaceInformation information)
    {
        var rows = (run.Forerunners ?? []).ToList();
        var action = args.Text("action");
        if (action == "copy-first")
        {
            if (run.Number <= 1 || args.Text("letter") is not null || args.Number("position") is not null || HasPerson(args))
            { throw CommandArguments.Invalid("Give only the later run when copying forerunners."); }
            var first = information.Runs.FirstOrDefault(x => x.Number == 1)?.Forerunners;
            if (first is not { Count: > 0 }) { throw CommandArguments.Invalid("Run 1 has no forerunners to copy."); }
            return run with { Forerunners = first };
        }
        var letter = args.Text("letter")?.Trim().ToUpperInvariant() ?? throw CommandArguments.Invalid("Give the forerunner letter.");
        var index = rows.FindIndex(x => x.Letter.Equals(letter, StringComparison.OrdinalIgnoreCase));
        if (action == "add" && index >= 0) { throw CommandArguments.Invalid("This forerunner is already on the list."); }
        if (action != "add" && index < 0) { throw CommandArguments.Invalid("This forerunner is missing from the list."); }
        var previous = index < 0 ? null : rows[index];
        if (index >= 0) { rows.RemoveAt(index); }
        var position = args.Number("position");
        if (action == "remove")
        {
            if (position is not null || HasPerson(args)) { throw CommandArguments.Invalid("Give only the letter when removing a forerunner."); }
        }
        else
        {
            var insert = position - 1 ?? (index < 0 ? rows.Count : index);
            if (insert > rows.Count) { throw CommandArguments.Invalid("Position exceeds the length of the list."); }
            rows.Insert(insert, new(previous?.Letter ?? letter, Person(args, previous?.Person)));
        }
        return run with { Forerunners = rows };
    }

    private static RaceRunInformation RunDetails(CommandArguments args, RaceRunInformation run)
    {
        var clear = args.Text("clear");
        static ControlException Ambiguous() => CommandArguments.Invalid("Do not set and clear the same field.");
        string Text(string name, string saved)
        {
            var value = args.Text(name);
            if (name == clear) { return value is null ? "" : throw Ambiguous(); }
            return value?.Trim() ?? saved;
        }
        int? Number(string name, int? saved)
        {
            var value = args.Number(name);
            if (name == clear) { return value is null ? null : throw Ambiguous(); }
            return value ?? saved;
        }
        decimal? Temperature(string name, decimal? saved)
        {
            var value = args.Text(name);
            if (name == clear) { return value is null ? null : throw Ambiguous(); }
            if (value is null) { return saved; }
            return decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var temperature) ? temperature :
                throw CommandArguments.Invalid("Enter a temperature as decimal text, for example -1.5.");
        }
        var weather = run.Weather ?? new RaceWeather();
        var setter = run.CourseSetter;
        return run with
        {
            Gates = Number("gates", run.Gates), TurningGates = Number("turns", run.TurningGates),
            StartTime = Text("start_time", run.StartTime), Course = Text("course", run.Course),
            StartAltitude = Number("start_altitude", run.StartAltitude), FinishAltitude = Number("finish_altitude", run.FinishAltitude),
            Drop = Number("drop", run.Drop), Length = Number("length", run.Length), Homologation = Text("homologation", run.Homologation),
            CourseSetter = setter with
            {
                FirstName = Text("setter_first_name", setter.FirstName),
                LastName = Text("setter_surname", setter.LastName).ToUpperInvariant(),
                Nation = Text("setter_nation", setter.Nation).ToUpperInvariant()
            },
            Weather = weather with
            {
                Conditions = Text("conditions", weather.Conditions), Snow = Text("snow", weather.Snow),
                StartTemperature = Temperature("start_temperature", weather.StartTemperature),
                FinishTemperature = Temperature("finish_temperature", weather.FinishTemperature),
                UnlocatedTemperature = Temperature("air_temperature", weather.UnlocatedTemperature),
                Source = args.Text("air_temperature") is not null || clear == "air_temperature"
                    ? ForecastUpdate.ManualSource(weather.Source) : weather.Source
            }
        };
    }
}
