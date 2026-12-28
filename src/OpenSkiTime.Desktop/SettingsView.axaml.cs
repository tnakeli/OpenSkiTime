using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
namespace OpenSkiTime.Desktop;

// The command can fail or be refused. Only the access actually in effect may change the check mark.
public sealed class AccessCheckBox : CheckBox
{
    protected override Type StyleKeyOverride => typeof(CheckBox);
    protected override void Toggle() { }
}

public sealed partial class SettingsView : UserControl
{
    private bool _openingSkiAlpPro;
    public SettingsView() => AvaloniaXamlLoader.Load(this);

    private async void UpdateFromSkiAlpPro_Click(object? sender, RoutedEventArgs e)
    {
        if (_openingSkiAlpPro || DataContext is not SettingsViewModel vm || TopLevel.GetTopLevel(this) is not Window owner) { return; }
        _openingSkiAlpPro = true;
        try
        {
            if (await vm.Views.Series.OpenSkiAlpProAsync() is { } import) { await new SkiAlpProImportDialog { DataContext = import }.ShowDialog(owner); }
        }
        finally { _openingSkiAlpPro = false; }
    }
}
