using Avalonia.Controls;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

// Copy from another race: race parameters that are often the same in several races (jury, course setters, forerunners,
// course, gates, technical delegate, category rules) are copied from a race of this event file or of another one, after
// a preview of exactly the values that change.
public sealed partial class MainViewModel
{
    internal Task CopyFromAsync(Window owner, CopyTarget target) => GuardAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(owner);
        var model = CreateCopyFromModel(target);
        var dialog = new CopyFromDialog(model);
        dialog.Opened += (_, _) => { if (model.ChoosesRace) { model.UseOpenSeriesCommand.Execute(null); } };
        if (await dialog.ShowDialog<bool>(owner)) { await ApplyCopyAsync(target, model); }
    });

    internal CopyFromViewModel CreateCopyFromModel(CopyTarget target)
    {
        if (!workspace.IsOpen) { throw new SeriesFileException("Open an event series first."); }
        Guid? targetId;
        string title;
        switch (target)
        {
            case CopyTarget.CourseAndDelegate:
                if (!IsCompetitionEditing || _editingCompetitionId is not { } editing)
                { throw new DomainValidationException("Save the competition before copying from another race."); }
                targetId = editing; title = "Copy course and technical delegate";
                break;
            case CopyTarget.Organization or CopyTarget.Runs:
                if (_informationCompetition is not { } information || _informationKey != (workspace.FilePath, information.Id))
                { throw new DomainValidationException("Wait for race information to load."); }
                targetId = information.Id; title = target == CopyTarget.Organization ? "Copy organization" : "Copy run details";
                break;
            default:
                EnsureDeskClean();
                targetId = null; title = "Copy category rules";
                break;
        }
        return new CopyFromViewModel(title, target != CopyTarget.CategoryRules, targetId,
            () => workspace.ReadOpenCopySourceAsync(), path => workspace.ReadCopySourceAsync(path), () => dialogs.ChooseOpenAsync(),
            (source, race) => CopyPreview(target, source, race)) { OpenFilePath = workspace.FilePath };
    }

    private IReadOnlyList<CopyField> CopyPreview(CopyTarget target, SeriesCopySource source, CopySourceRace? race) => target switch
    {
        CopyTarget.Organization => race is null ? [] : RaceCopy.Organization(race.Information,
            ResultsJury.Select(member => new CopyOfficial(member.Function, member.Values, person => SetOfficial(member, person))),
            ResultsRuns.Select(OrganizationInputs)),
        CopyTarget.Runs => race is null ? [] : RaceCopy.Runs(race.Information, ResultsRuns.Select(RunInputs)),
        CopyTarget.CourseAndDelegate => race is null ? [] : CourseAndDelegateCopy(race.Competition.Values),
        _ => RaceCopy.CategoryRules(source.CategoryRules, CategoryRules.Select(x => x.Values).OrderBy(x => x.DisplayOrder).ToArray()),
    };

    private static void SetOfficial(RacePersonEditor editor, FisPerson person)
    { editor.LastName = person.LastName; editor.FirstName = person.FirstName; editor.Nation = person.Nation; }

    private static CopyOrganization OrganizationInputs(RaceRunEditor run) =>
        new(run.Number, run.Setter.Values, person => SetOfficial(run.Setter, person),
            run.Forerunners.Select(x => x.Values).ToArray(), runners =>
            {
                run.SelectedForerunner = null;
                run.Forerunners.Clear();
                foreach (var runner in runners)
                {
                    run.Forerunners.Add(new() { Letter = runner.Letter, LastName = runner.Person.LastName,
                        FirstName = runner.Person.FirstName, Nation = runner.Person.Nation });
                }
            });

    private static CopyRun RunInputs(RaceRunEditor run) =>
        new(run.Number, new(run.StartTime, x => run.StartTime = x),
            new(run.Gates, x => run.Gates = RaceCopy.Number(x)), new(run.TurningGates, x => run.TurningGates = RaceCopy.Number(x)),
            new(new(run.Course, x => run.Course = x), new(run.Homologation, x => run.Homologation = x),
                new(run.StartAltitude, x => run.StartAltitude = RaceCopy.Number(x)),
                new(run.FinishAltitude, x => run.FinishAltitude = RaceCopy.Number(x)),
                new(run.Drop, x => run.Drop = RaceCopy.Number(x)), new(run.Length, x => run.Length = RaceCopy.Number(x))));

    private IReadOnlyList<CopyField> CourseAndDelegateCopy(CompetitionValues source) =>
        RaceCopy.CourseAndDelegate(source,
            new(new(CompetitionCourseName, x => CompetitionCourseName = x), new(CompetitionHomologation, x => CompetitionHomologation = x),
                new(CompetitionStartAltitude, x => CompetitionStartAltitude = RaceCopy.Number(x)),
                new(CompetitionFinishAltitude, x => CompetitionFinishAltitude = RaceCopy.Number(x)),
                new(CompetitionVerticalDrop, x => CompetitionVerticalDrop = RaceCopy.Number(x)),
                new(CompetitionCourseLength, x => CompetitionCourseLength = RaceCopy.Number(x))),
            new(new(CompetitionTdLastName, x => CompetitionTdLastName = x), new(CompetitionTdFirstName, x => CompetitionTdFirstName = x),
                new(CompetitionTdNation, x => CompetitionTdNation = x), new(CompetitionTdNumber, x => CompetitionTdNumber = x)));

    internal async Task ApplyCopyAsync(CopyTarget target, CopyFromViewModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!model.CanApply || model.Source is not { } source) { return; }
        var from = model.SelectedRace?.Competition.Values.ShortLabel ?? source.SeriesName;
        switch (target)
        {
            case CopyTarget.CategoryRules:
                await GuardAsync(async () =>
                {
                    EnsureDeskClean();
                    await TimingListeningTask; // timing of the view just left has ended before this saves
                    var series = CurrentSeries ?? throw new SeriesFileException("Open an event series first.");
                    await workspace.ReplaceCategoryRulesAsync(source.CategoryRules, series.Revision, Command());
                    await LoadCompetitorDeskAsync();
                    NewCategoryRule();
                    SetStatus($"Copied {source.CategoryRules.Count} category rules from {source.SeriesName}. Categories updated.");
                });
                break;
            case CopyTarget.CourseAndDelegate:
                model.Apply();
                SetStatus($"Copied course and technical delegate from {from}. Review them and save the competition.");
                break;
            default:
                // The editors save themselves (race information autosave), exactly as if typed.
                model.Apply();
                SetStatus($"Copied {(target == CopyTarget.Organization ? "organization" : "run details")} from {from}. {RaceInformationStatus}");
                break;
        }
    }
}
