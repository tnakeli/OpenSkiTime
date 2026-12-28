using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenSkiTime.Application;

namespace OpenSkiTime.Desktop;

// "Copy from…" buttons name their CopyTarget in Tag; the click opens the copy dialog for the view's MainViewModel.
internal static class CopyFromButton
{
    public static async void Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } button || !Enum.TryParse<CopyTarget>(tag, out var target)) { return; }
        if (TopLevel.GetTopLevel(button) is not Window owner || owner.DataContext is not DesktopViewModels vm) { return; }
        await vm.RaceSetup.CopyFromAsync(owner, target);
    }
}
