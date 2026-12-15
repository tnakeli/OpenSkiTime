using Avalonia.Controls;
using Avalonia.Interactivity;

namespace OpenSkiTime.Desktop;

public sealed partial class RaceOrganizationView : UserControl
{
    public RaceOrganizationView() => InitializeComponent();

    private void CopyFrom_Click(object? sender, RoutedEventArgs e) => CopyFromButton.Click(sender, e);
}
