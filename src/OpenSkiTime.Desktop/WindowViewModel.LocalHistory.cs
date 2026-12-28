using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;

namespace OpenSkiTime.Desktop;

public sealed partial class WindowViewModel
{
    private readonly object _localHistoryGate = new();
    private Task _localWrites = Task.CompletedTask;
    [ObservableProperty] private bool _localHistoryWarning;
    internal Task LocalHistorySaved { get { lock (_localHistoryGate) { return _localWrites; } } }

    // Desktop preferences and file actions have already succeeded when recorded. A problem with the
    // local journal must not prevent disabling access, stopping capture or saving a race. Client actions
    // claim their request ID before running instead. No setting value or path goes into the journal.
    internal void RecordDesktopAction(string name, SeriesDetails? series = null, CommandContext? request = null)
    {
        var context = (request ?? Views.Timing.Command()) with { Command = name };
        var history = new LocalCommandHistory(Views.AuditTrail._uiPreferences.LocalDirectory);
        lock (_localHistoryGate)
        {
            var previous = _localWrites;
            _localWrites = Task.Run(async () =>
            {
                await previous;
                try { await history.AppendAsync(context, RequestEvent.Committed, context.At, series?.Id, series?.Revision); }
                catch (Exception ex) when (ex is SeriesFileException or SeriesConflictException)
                {
                    Dispatcher.UIThread.Post(() => { if (!Views.Edits._disposed) { LocalHistoryWarning = true; } });
                }
            });
        }
    }

    internal void RecordFileChange(SeriesDetails? previous, SeriesDetails? next, CommandContext? create = null)
    {
        if (previous is not null) { RecordDesktopAction("series.close", previous); }
        if (next is not null) { RecordDesktopAction(create is null ? "series.open" : "series.create", next, create); }
    }
}
