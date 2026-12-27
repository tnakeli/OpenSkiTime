using Avalonia.Controls;
using Avalonia.Interactivity;

namespace OpenSkiTime.Desktop;

public sealed partial class RaceSetupView : UserControl
{
    public RaceSetupView() => InitializeComponent();

    private void CopyFrom_Click(object? sender, RoutedEventArgs e) => CopyFromButton.Click(sender, e);
}
