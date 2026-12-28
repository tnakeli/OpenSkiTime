using CommunityToolkit.Mvvm.ComponentModel;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class CompetitionEntryChoice(CompetitionDetails competition, bool participates, int? importedBib)
    : ObservableObject
{
    public Guid CompetitionId => competition.Id;
    public string Label => competition.Values.ShortLabel;
    public int? ImportedBib { get; private set; } = importedBib;
    public bool SavedParticipation { get; private set; } = participates;
    public bool IsChanged => IsParticipating != SavedParticipation;
    [ObservableProperty] private bool _isParticipating = participates;
    [ObservableProperty] private bool _isSaving;

    public void MarkSaved()
    {
        SavedParticipation = IsParticipating;
        OnPropertyChanged(nameof(IsChanged));
    }

    internal void ResetOriginal(bool entered, int? bib)
    {
        SavedParticipation = entered;
        ImportedBib = bib;
        OnPropertyChanged(nameof(ImportedBib));
        OnPropertyChanged(nameof(IsChanged));
    }
    public void Restore() => IsParticipating = SavedParticipation;
    partial void OnIsParticipatingChanged(bool value) => OnPropertyChanged(nameof(IsChanged));
}
