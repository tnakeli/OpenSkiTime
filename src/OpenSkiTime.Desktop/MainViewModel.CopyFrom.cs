using System.Globalization;
using Avalonia.Controls;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public enum CopyTarget { CourseAndDelegate, Organization, Runs, CategoryRules }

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
        CopyTarget.Organization => race is null ? [] : RaceCopy.Organization(race.Information, ResultsJury, ResultsRuns),
        CopyTarget.Runs => race is null ? [] : RaceCopy.Runs(race.Information, ResultsRuns),
        CopyTarget.CourseAndDelegate => race is null ? [] : CourseAndDelegateCopy(race.Competition.Values),
        _ => RaceCopy.CategoryRules(source.CategoryRules, CategoryRules.Select(x => x.Values).OrderBy(x => x.DisplayOrder).ToArray()),
    };

    private CopyField[] CourseAndDelegateCopy(CompetitionValues source)
    {
        static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
        var td = source.Calendar?.TechnicalDelegate;
        var fields = new List<CopyField>();
        void Add(string label, string current, string value, Action<string> set) => fields.Add(new(label, current, value, () => set(value)));
        Add("Course", CompetitionCourseName, source.CourseName ?? "", x => CompetitionCourseName = x);
        Add("Homologation", CompetitionHomologation, source.HomologationNumber ?? "", x => CompetitionHomologation = x);
        Add("Start altitude", CompetitionStartAltitude, Number(source.StartAltitudeMeters), x => CompetitionStartAltitude = x);
        Add("Finish altitude", CompetitionFinishAltitude, Number(source.FinishAltitudeMeters), x => CompetitionFinishAltitude = x);
        Add("Vertical drop", CompetitionVerticalDrop, Number(source.VerticalDropMeters), x => CompetitionVerticalDrop = x);
        Add("Course length", CompetitionCourseLength, Number(source.CourseLengthMeters), x => CompetitionCourseLength = x);
        Add("TD surname", CompetitionTdLastName, td?.LastName ?? "", x => CompetitionTdLastName = x);
        Add("TD first name", CompetitionTdFirstName, td?.FirstName ?? "", x => CompetitionTdFirstName = x);
        Add("TD nation", CompetitionTdNation, td?.Nation ?? "", x => CompetitionTdNation = x);
        Add("TD number", CompetitionTdNumber, td?.Number ?? "", x => CompetitionTdNumber = x);
        return fields.Where(x => x.Current.Trim() != x.New).ToArray();
    }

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
                    var series = _current ?? throw new SeriesFileException("Open an event series first.");
                    var revision = await workspace.ReplaceCategoryRulesAsync(source.CategoryRules, series.Revision);
                    _current = series with { Revision = revision };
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
