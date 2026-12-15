using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace OpenSkiTime.Desktop;

// Returns true when the operator applied the previewed changes; the caller applies them (CopyFromViewModel.Apply).
public sealed partial class CopyFromDialog : Window
{
    public CopyFromDialog() => AvaloniaXamlLoader.Load(this);

    internal CopyFromDialog(CopyFromViewModel model) : this() => DataContext = model;

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    private void Apply_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CopyFromViewModel { CanApply: true, IsBusy: false }) { Close(true); }
    }
}
