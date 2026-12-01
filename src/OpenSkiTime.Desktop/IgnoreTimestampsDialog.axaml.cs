using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace OpenSkiTime.Desktop;

internal sealed partial class IgnoreTimestampsDialog : Window
{
    public IgnoreTimestampsDialog(IReadOnlyList<TimingTimestampCell> cells, string operatorName)
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<ItemsControl>("IgnoreTimestampItems")!.ItemsSource = cells.Select(cell =>
            $"{cell.Position} · {cell.Time} · {cell.Review.Observation.Source} · {cell.Key}").ToArray();
        var operatorBox = this.FindControl<TextBox>("IgnoreTimestampOperator")!;
        operatorBox.Text = operatorName;
        Opened += (_, _) =>
        {
            var first = string.IsNullOrWhiteSpace(operatorBox.Text) ? operatorBox : this.FindControl<TextBox>("IgnoreTimestampReason")!;
            first.Focus();
        };
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();

    private void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        var operatorBox = this.FindControl<TextBox>("IgnoreTimestampOperator")!;
        var reasonBox = this.FindControl<TextBox>("IgnoreTimestampReason")!;
        if (operatorBox.Text is not { } operatorName || string.IsNullOrWhiteSpace(operatorName)
            || reasonBox.Text is not { } reason || string.IsNullOrWhiteSpace(reason))
        {
            this.FindControl<TextBlock>("IgnoreTimestampError")!.IsVisible = true;
            (string.IsNullOrWhiteSpace(operatorBox.Text) ? operatorBox : reasonBox).Focus();
            return;
        }
        Close((operatorName, reason));
    }
}
