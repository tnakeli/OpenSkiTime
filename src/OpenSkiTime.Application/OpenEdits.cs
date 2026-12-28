namespace OpenSkiTime.Application;

public enum EditorKind { Series, Competition, Competitor, Categories, Import, StartList, RaceInformation, TimingReport, Devices, Dialog, Backup, Timing, Pdf, Live }

/// <summary>Identifies a saved item or a new row. Never includes what the operator is typing.</summary>
public sealed record OpenEdit(EditorKind Kind, Guid? Item = null, Guid? Competition = null);

/// <summary>Immutable snapshots published by the views. Workers never call back into a view.</summary>
public sealed class OpenEdits
{
    private OpenEdit[] _current = [];

    public IReadOnlyList<EditorKind> Kinds => Volatile.Read(ref _current).Select(e => e.Kind).Distinct().ToArray();

    public void Replace(IEnumerable<OpenEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        Volatile.Write(ref _current, edits.Distinct().ToArray());
    }

    public OpenEdit? Blocking(OpenEdit? target, bool navigation = false)
    {
        foreach (var edit in Volatile.Read(ref _current))
        {
            if (navigation || target is null || edit.Kind == EditorKind.Dialog) { return edit; }
            if (edit.Competition is { } race && target.Competition is { } other && race != other &&
                edit.Kind != EditorKind.Competitor && target.Kind != EditorKind.Competitor) { continue; }
            if (edit.Kind == target.Kind && (edit.Item is null || target.Item is null || edit.Item == target.Item)) { return edit; }
            if (edit.Kind == EditorKind.Competition || target.Kind == EditorKind.Competition) { return edit; }
            if (edit.Kind == EditorKind.Import || target.Kind == EditorKind.Import) { return edit; }
            if (edit.Kind is EditorKind.Categories or EditorKind.Competitor or EditorKind.StartList &&
                target.Kind is EditorKind.Categories or EditorKind.Competitor or EditorKind.StartList &&
                edit.Kind != target.Kind) { return edit; }
        }
        return null;
    }
}
