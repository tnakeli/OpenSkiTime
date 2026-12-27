using Avalonia.Controls;

namespace OpenSkiTime.Desktop;

/// <summary>
/// The content column of a form view: left aligned and at most <c>ContentMaxWidth</c> wide, or <c>WideContentMaxWidth</c>
/// with <see cref="IsWide"/> (settings, whose timing device rows need the room). Every card, grid and
/// action bar of the view goes inside one PageColumn, so they all share the same left and right edge.
/// See "UI guidelines" in AGENTS.md.
/// </summary>
public class PageColumn : Grid
{
    private readonly ColumnDefinition _content = new(1, GridUnitType.Star);
    private IDisposable _maximum;
    private bool _isWide;

    public PageColumn()
    {
        _maximum = BindMaximum("ContentMaxWidth");
        ColumnDefinitions.Add(_content);
        ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
    }

    public bool IsWide
    {
        get => _isWide;
        set
        {
            if (_isWide == value) { return; }
            _isWide = value;
            _maximum.Dispose();
            _maximum = BindMaximum(value ? "WideContentMaxWidth" : "ContentMaxWidth");
        }
    }

    private IDisposable BindMaximum(string token) => _content.Bind(ColumnDefinition.MaxWidthProperty, this.GetResourceObservable(token));
}
