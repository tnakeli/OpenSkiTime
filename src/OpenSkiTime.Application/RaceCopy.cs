using System.Globalization;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

public enum CopyTarget { CourseAndDelegate, Organization, Runs, CategoryRules }

/// <summary>One value a copy would change: shown in the preview, applied only when the operator accepts the preview.</summary>
public sealed record CopyField(string Field, string Current, string New, Action Apply);

/// <summary>The current text can be an incomplete draft. Only the validated source supplies a new value.</summary>
public sealed record CopyInput<T>(string Current, Action<T> Set);
public sealed record CopyOfficial(string Function, FisPerson Current, Action<FisPerson> Set);
public sealed record CopyOrganization(int Number, FisPerson Setter, Action<FisPerson> SetSetter,
    IReadOnlyList<RaceForerunner> Forerunners, Action<IReadOnlyList<RaceForerunner>> SetForerunners);
public sealed record CopyCourse(CopyInput<string> Course, CopyInput<string> Homologation,
    CopyInput<int?> Start, CopyInput<int?> Finish, CopyInput<int?> Drop, CopyInput<int?> Length);
public sealed record CopyDelegateFields(CopyInput<string> Surname, CopyInput<string> FirstName, CopyInput<string> Nation, CopyInput<string> Number);
public sealed record CopyRun(int Number, CopyInput<string> StartTime, CopyInput<int?> Gates, CopyInput<int?> TurningGates, CopyCourse Course);

/// <summary>One field list for the open editors and the saved race. Never copy a run missing from the source.</summary>
public static class RaceCopy
{
    public static string Person(FisPerson person)
    {
        ArgumentNullException.ThrowIfNull(person);
        var name = $"{person.LastName} {person.FirstName}".Trim();
        return person.Nation.Length == 0 ? name : $"{name} ({person.Nation})".Trim();
    }

    public static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static string Forerunners(IEnumerable<RaceForerunner> runners)
        => string.Join("; ", runners.Select(x => (x.Letter + " " + Person(x.Person)).Trim()));

    public static IReadOnlyList<CopyField> Organization(RaceInformation source, IEnumerable<CopyOfficial> jury,
        IEnumerable<CopyOrganization> runs)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(jury); ArgumentNullException.ThrowIfNull(runs);
        var fields = new List<CopyField>();
        foreach (var member in jury.Where(x => x.Function != "TechnicalDelegate"))
        {
            var person = source.Jury.FirstOrDefault(x => x.Function == member.Function)?.Person ?? new("", "", "");
            fields.Add(new(RaceInformation.JuryFunctionLabel(member.Function), Person(member.Current), Person(person), () => member.Set(person)));
        }
        foreach (var run in runs)
        {
            if (source.Runs.FirstOrDefault(x => x.Number == run.Number) is not { } from) { continue; }
            fields.Add(new($"Run {run.Number} course setter", Person(run.Setter), Person(from.CourseSetter), () => run.SetSetter(from.CourseSetter)));
            var runners = from.Forerunners ?? [];
            fields.Add(new($"Run {run.Number} forerunners", Forerunners(run.Forerunners), Forerunners(runners), () => run.SetForerunners(runners)));
        }
        return fields.Where(x => x.Current != x.New).ToArray();
    }

    private static CopyField Text(string label, CopyInput<string> input, string value) =>
        new(label, input.Current, value, () => input.Set(value));
    private static CopyField MetreOrCount(string label, CopyInput<int?> input, int? value) =>
        new(label, input.Current, Number(value), () => input.Set(value));

    public static IReadOnlyList<CopyField> Runs(RaceInformation source, IEnumerable<CopyRun> runs)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(runs);
        var fields = new List<CopyField>();
        foreach (var run in runs)
        {
            if (source.Runs.FirstOrDefault(x => x.Number == run.Number) is not { } from) { continue; }
            var prefix = $"Run {run.Number} ";
            fields.Add(Text(prefix + "start time", run.StartTime, from.StartTime));
            fields.Add(MetreOrCount(prefix + "gates", run.Gates, from.Gates));
            fields.Add(MetreOrCount(prefix + "directions", run.TurningGates, from.TurningGates));
            fields.Add(Text(prefix + "course", run.Course.Course, from.Course));
            fields.Add(Text(prefix + "homologation", run.Course.Homologation, from.Homologation));
            fields.Add(MetreOrCount(prefix + "start altitude", run.Course.Start, from.StartAltitude));
            fields.Add(MetreOrCount(prefix + "finish altitude", run.Course.Finish, from.FinishAltitude));
            fields.Add(MetreOrCount(prefix + "vertical drop", run.Course.Drop, from.Drop));
            fields.Add(MetreOrCount(prefix + "course length", run.Course.Length, from.Length));
        }
        return fields.Where(x => x.Current.Trim() != x.New).ToArray();
    }

    public static IReadOnlyList<CopyField> CourseAndDelegate(CompetitionValues source, CopyCourse course, CopyDelegateFields member)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(course); ArgumentNullException.ThrowIfNull(member);
        var td = source.Calendar?.TechnicalDelegate;
        CopyField[] fields =
        [
            Text("Course", course.Course, source.CourseName ?? ""),
            Text("Homologation", course.Homologation, source.HomologationNumber ?? ""),
            MetreOrCount("Start altitude", course.Start, source.StartAltitudeMeters),
            MetreOrCount("Finish altitude", course.Finish, source.FinishAltitudeMeters),
            MetreOrCount("Vertical drop", course.Drop, source.VerticalDropMeters),
            MetreOrCount("Course length", course.Length, source.CourseLengthMeters),
            Text("TD surname", member.Surname, td?.LastName ?? ""),
            Text("TD first name", member.FirstName, td?.FirstName ?? ""),
            Text("TD nation", member.Nation, td?.Nation ?? ""),
            Text("TD number", member.Number, td?.Number ?? "")
        ];
        return fields.Where(x => x.Current.Trim() != x.New).ToArray();
    }

    public static string Rule(CategoryRuleValues rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return $"{rule.BirthYearMin.ToString(CultureInfo.InvariantCulture)}–{rule.BirthYearMax.ToString(CultureInfo.InvariantCulture)}"
            + (rule.Gender is { } gender ? " · " + gender : "");
    }

    // Category rules are replaced as a whole; the preview lists each category as it is and as it will be.
    public static IReadOnlyList<CopyField> CategoryRules(IReadOnlyList<CategoryRuleValues> source, IReadOnlyList<CategoryRuleValues> current)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(current);
        if (source.Count == current.Count && source.ToHashSet().SetEquals(current)) { return []; }
        // Show the saved order too, including a change that keeps the same relative position.
        static Dictionary<string, string> Entries(IReadOnlyList<CategoryRuleValues> rules) =>
            rules.ToDictionary(x => x.Label, x => $"{Rule(x)} · Order {x.DisplayOrder.ToString(CultureInfo.InvariantCulture)}", StringComparer.Ordinal);
        var before = Entries(current);
        var after = Entries(source);
        return after.Keys.Union(before.Keys, StringComparer.Ordinal).Select(label =>
            new CopyField(label, before.GetValueOrDefault(label, ""), after.GetValueOrDefault(label, ""), () => { })).ToArray();
    }
}
