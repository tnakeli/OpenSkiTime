using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class RaceSetupViewModel
{
    internal sealed record InformationBasis(int Revision, CompetitionValues Competition, RaceInformation Values);
    internal readonly Dictionary<(string?, Guid), InformationBasis> _informationBasis = [];
    private bool _mergingInformation;

    // Called both on the next change notification and immediately before autosave. The latter must
    // also catch an outside write that landed during the debounce interval. Keep the editor instances,
    // including incomplete text which cannot yet be converted to a RaceInformation.
    internal void MergeInformation(CompetitionDetails race, SavedRaceInformation? saved)
    {
        if (_informationKey is not { } key || key.Item2 != race.Id || !_informationBasis.TryGetValue(key, out var basis)) { return; }
        var revision = saved?.Revision ?? 0;
        if (revision < basis.Revision || (basis.Revision == revision && basis.Competition == race.Values)) { return; }
        var next = (saved?.Values ?? RaceInformation.Empty(race.Values)).WithCompetitionCourse(race.Values).WithRunsFor(race.Values);
        var pending = _pendingInformation.ContainsKey(key) || _informationErrors.ContainsKey(key);
        _mergingInformation = true;
        StopInformationTracking();
        try
        {
            _informationCompetition = race;
            _informationBasis[key] = new(revision, race.Values, next);
            _legacyDelegates[key] = Person(next, "TechnicalDelegate");
            Views.Results.ResultsCategory = race.Values.Calendar?.Category ?? next.Category;
            RaceInformationSource = next.Source;
            foreach (var member in ResultsJury)
            {
                MergePerson(member.Label, member, Person(basis.Values, member.Function), Person(next, member.Function));
            }
            foreach (var run in next.Runs)
            {
                var editor = ResultsRuns.FirstOrDefault(x => x.Number == run.Number);
                var original = basis.Values.Runs.FirstOrDefault(x => x.Number == run.Number);
                if (editor is null) { ResultsRuns.Add(new(run)); }
                else if (original is not null) { MergeRun(editor, original, run); }
            }
            foreach (var editor in ResultsRuns.Where(x => next.Runs.All(r => r.Number != x.Number)).ToArray())
            {
                if (pending)
                {
                    Views.Edits.Conflict(editor.Label, "Open run details", "Run removed", () =>
                    {
                        ResultsRuns.Remove(editor);
                        QueueInformationSave();
                    }, canKeep: false);
                }
                else { ResultsRuns.Remove(editor); }
            }
        }
        finally { _mergingInformation = false; TrackInformationEditors(); }
        if (pending) { QueueInformationSave(); }
        if (Views.Edits.HasEditConflict) { RaceInformationStatus = "Resolve conflicting edits before saving."; }
        UpdateSetupProgress();

        static FisPerson Person(RaceInformation information, string function) =>
            information.Jury.FirstOrDefault(x => x.Function == function)?.Person ?? new("", "", "");
    }

    private void MergeInformationField(string label, string before, string draft, string after, Action<string> assign)
    {
        if (before == after || after == draft) { return; }
        if (draft == before) { assign(after); }
        else { Views.Edits.Conflict(label, draft, after, () => assign(after)); }
    }

    private void MergePerson(string label, RacePersonEditor editor, FisPerson before, FisPerson after)
    {
        MergeInformationField($"{label} · Surname", before.LastName, editor.LastName, after.LastName, x => editor.LastName = x);
        MergeInformationField($"{label} · First name", before.FirstName, editor.FirstName, after.FirstName, x => editor.FirstName = x);
        MergeInformationField($"{label} · Nation", before.Nation, editor.Nation, after.Nation, x => editor.Nation = x);
    }

    private void MergeRun(RaceRunEditor editor, RaceRunInformation before, RaceRunInformation after)
    {
        var a = new RaceRunEditor(before);
        var b = new RaceRunEditor(after);
        void Field(string name, string old, string mine, string saved, Action<string> assign) =>
            MergeInformationField($"{editor.Label} · {name}", old, mine, saved, assign);
        MergePerson($"{editor.Label} course setter", editor.Setter, before.CourseSetter, after.CourseSetter);
        Field("Gates", a.Gates, editor.Gates, b.Gates, x => editor.Gates = x);
        Field("Directions", a.TurningGates, editor.TurningGates, b.TurningGates, x => editor.TurningGates = x);
        Field("Start time", a.StartTime, editor.StartTime, b.StartTime, x => editor.StartTime = x);
        Field("Course", a.Course, editor.Course, b.Course, x => editor.Course = x);
        Field("Start altitude", a.StartAltitude, editor.StartAltitude, b.StartAltitude, x => editor.StartAltitude = x);
        Field("Finish altitude", a.FinishAltitude, editor.FinishAltitude, b.FinishAltitude, x => editor.FinishAltitude = x);
        Field("Drop", a.Drop, editor.Drop, b.Drop, x => editor.Drop = x);
        Field("Length", a.Length, editor.Length, b.Length, x => editor.Length = x);
        Field("Homologation", a.Homologation, editor.Homologation, b.Homologation, x => editor.Homologation = x);
        Field("Conditions", a.Conditions, editor.Conditions, b.Conditions, x => editor.Conditions = x);
        Field("Snow", a.Snow, editor.Snow, b.Snow, x => editor.Snow = x);
        Field("Start temperature", a.StartTemperature, editor.StartTemperature, b.StartTemperature, x => editor.StartTemperature = x);
        Field("Finish temperature", a.FinishTemperature, editor.FinishTemperature, b.FinishTemperature, x => editor.FinishTemperature = x);
        Field("Air temperature", a.UnlocatedTemperature, editor.UnlocatedTemperature, b.UnlocatedTemperature, x => editor.UnlocatedTemperature = x);
        Field("Weather source", a.WeatherSource, editor.WeatherSource, b.WeatherSource, x => editor.WeatherSource = x);

        // A position in this list has no stable ID. A change to the order and a change to the
        // corresponding people must be decided as a unit.
        var old = before.Forerunners ?? [];
        var saved = after.Forerunners ?? [];
        var mine = editor.Forerunners.Select(x => x.Values).ToArray();
        if (saved.SequenceEqual(old) || saved.SequenceEqual(mine)) { return; }
        void Replace()
        {
            editor.Forerunners.Clear();
            foreach (var row in b.Forerunners) { editor.Forerunners.Add(row); }
        }
        if (old.SequenceEqual(mine)) { Replace(); }
        else { Views.Edits.Conflict($"{editor.Label} · Forerunners", DescribeForerunners(mine), DescribeForerunners(saved), Replace); }
    }

    internal static string DescribeForerunners(IEnumerable<RaceForerunner> list) => string.Join(", ",
        list.Select(x => $"{x.Letter} {x.Person.LastName} {x.Person.FirstName} {x.Person.Nation}".Trim()));
}
