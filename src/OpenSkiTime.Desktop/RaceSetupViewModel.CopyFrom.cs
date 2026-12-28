using Avalonia.Controls;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

// Copy from another race: race parameters that are often the same in several races (jury, course setters, forerunners,
// course, gates, technical delegate, category rules) are copied from a race of this event file or of another one, after
// a preview of exactly the values that change.
public sealed partial class RaceSetupViewModel
{
    internal Task CopyFromAsync(Window owner, CopyTarget target) => Views.Window.GuardAsync(async () =>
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
                if (!Views.Competitions.IsCompetitionEditing || Views.Competitions._editingCompetitionId is not { } editing)
                { throw new DomainValidationException("Save the competition before copying from another race."); }
                targetId = editing; title = "Copy course and technical delegate";
                break;
            case CopyTarget.Organization or CopyTarget.Runs:
                if (_informationCompetition is not { } information || _informationKey != (workspace.FilePath, information.Id))
                { throw new DomainValidationException("Wait for race information to load."); }
                targetId = information.Id; title = target == CopyTarget.Organization ? "Copy organization" : "Copy run details";
                break;
            default:
                Views.Competitors.EnsureDeskClean();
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
        _ => RaceCopy.CategoryRules(source.CategoryRules, Views.Competitors.CategoryRules.Select(x => x.Values).OrderBy(x => x.DisplayOrder).ToArray()),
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
            new(new(Views.Competitions.CompetitionCourseName, x => Views.Competitions.CompetitionCourseName = x), new(Views.Competitions.CompetitionHomologation, x => Views.Competitions.CompetitionHomologation = x),
                new(Views.Competitions.CompetitionStartAltitude, x => Views.Competitions.CompetitionStartAltitude = RaceCopy.Number(x)),
                new(Views.Competitions.CompetitionFinishAltitude, x => Views.Competitions.CompetitionFinishAltitude = RaceCopy.Number(x)),
                new(Views.Competitions.CompetitionVerticalDrop, x => Views.Competitions.CompetitionVerticalDrop = RaceCopy.Number(x)),
                new(Views.Competitions.CompetitionCourseLength, x => Views.Competitions.CompetitionCourseLength = RaceCopy.Number(x))),
            new(new(Views.Competitions.CompetitionTdLastName, x => Views.Competitions.CompetitionTdLastName = x), new(Views.Competitions.CompetitionTdFirstName, x => Views.Competitions.CompetitionTdFirstName = x),
                new(Views.Competitions.CompetitionTdNation, x => Views.Competitions.CompetitionTdNation = x), new(Views.Competitions.CompetitionTdNumber, x => Views.Competitions.CompetitionTdNumber = x)));

    internal async Task ApplyCopyAsync(CopyTarget target, CopyFromViewModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!model.CanApply || model.Source is not { } source) { return; }
        var from = model.SelectedRace?.Competition.Values.ShortLabel ?? source.SeriesName;
        switch (target)
        {
            case CopyTarget.CategoryRules:
                await Views.Window.GuardAsync(async () =>
                {
                    Views.Competitors.EnsureDeskClean();
                    await Views.Timing.TimingListeningTask; // timing of the view just left has ended before this saves
                    var series = Views.Series.CurrentSeries ?? throw new SeriesFileException("Open an event series first.");
                    await workspace.ReplaceCategoryRulesAsync(source.CategoryRules, series.Revision, Views.Timing.Command());
                    await Views.Competitors.LoadCompetitorDeskAsync();
                    Views.Competitors.NewCategoryRule();
                    Views.Window.SetStatus($"Copied {source.CategoryRules.Count} category rules from {source.SeriesName}. Categories updated.");
                });
                break;
            case CopyTarget.CourseAndDelegate:
                model.Apply();
                Views.Window.SetStatus($"Copied course and technical delegate from {from}. Review them and save the competition.");
                break;
            default:
                // The editors save themselves (race information autosave), exactly as if typed.
                model.Apply();
                Views.Window.SetStatus($"Copied {(target == CopyTarget.Organization ? "organization" : "run details")} from {from}. {RaceInformationStatus}");
                break;
        }
    }
}
