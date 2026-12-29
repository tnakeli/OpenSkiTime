using System.Collections.Concurrent;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Diagnostics;

namespace OpenSkiTime.Desktop;

internal sealed class DesktopFailures : IDisposable
{
    private readonly string _directory;
    private readonly DesktopSession _session;
    private readonly ConcurrentDictionary<string, Occurrences> _counts = new(StringComparer.Ordinal);

    private sealed class Occurrences
    {
        private Guid _id;
        private int _count;
        private DateTimeOffset _first;
        private readonly Lock _gate = new();

        internal (int Count, bool Saved) Record(string directory, string origin, Exception error, string context)
        {
            lock (_gate)
            {
                var count = ++_count;
                var now = DateTimeOffset.Now;
                if (_id != Guid.Empty && now - _first < TimeSpan.FromMinutes(1) && Append(directory, count, now)) { return (count, true); }
                _first = now;
                _id = Guid.NewGuid();
                var saved = FailureReports.Save("Desktop", origin, error, $"Occurrence {count}\n" + context, now, directory, _id);
                return (count, saved);
            }
        }

        // Flush the occurrence before returning. A repeated error needs neither another stack nor a directory scan.
        private bool Append(string directory, int count, DateTimeOffset now)
        {
            try
            {
                var path = Path.Combine(directory, $"failure-{_id:N}.txt");
                if (((File.GetAttributes(directory) | File.GetAttributes(path)) & FileAttributes.ReparsePoint) != 0) { return false; }
                using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
                var line = System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"\nOccurrence {count} at {now:O}\n"));
                if (file.Length + line.Length > FailureReports.MaximumBytes) { return false; }
                file.Position = file.Length;
                file.Write(line);
                file.Flush(true);
                if (count % 60 == 0) { FailureReports.Prune(directory, now); }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }
    private readonly Queue<string> _history = new();
    private readonly List<IDisposable> _handlers = [];
    private readonly DispatcherTimer _heartbeat = new() { Interval = TimeSpan.FromSeconds(1) };
    private DesktopViewModels? _views;
    private SeriesWorkspace? _workspace;
    private string _snapshot = "";
    private string _lastDialog = "MainWindow";
    private bool _handling;
    private volatile bool _timingProblem;

    // DispatcherTimer runs through a dispatcher operation whose exception can be stored in its task.
    // Handle a synchronous tick here so reporting never depends on garbage collection.
    internal static EventHandler TimerTick(Action tick, DesktopFailures? failures = null,
        [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        long retryAfter = 0;
        return (_, _) =>
        {
            if (Environment.TickCount64 < retryAfter) { return; }
            try { tick(); }
            catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
            {
                if ((failures ?? App.Failures) is not { } target) { throw; }
                target.Report(error, "Timer " + caller);
                // Back off only this failed refresh. Device readers, writers and other timers continue.
                retryAfter = Environment.TickCount64 + 1000;
            }
        };
    }

    internal static async Task ObserveAsync(Task task, DesktopFailures? failures = null,
        [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) when (task.IsCanceled) { }
        catch (Exception error) when (error is not OutOfMemoryException and not AccessViolationException)
        {
            (failures ?? App.Failures)?.Report(error, "Background task " + caller);
        }
    }

    private readonly string _startupNotice;

    internal DesktopFailures(string directory)
    {
        _directory = directory;
        _session = new(directory);
        _startupNotice = _session.Start(DateTimeOffset.Now);
    }

    internal void Attach(DesktopViewModels views, SeriesWorkspace workspace)
    {
        _views = views;
        _workspace = workspace;
        views.AuditTrail.FailureNotice = _startupNotice;
        views.Navigation.PropertyChanged += SectionChanged;
        _handlers.Add(InputElement.PointerPressedEvent.AddClassHandler<TopLevel>((_, e) => Inspect(e.Source), RoutingStrategies.Tunnel, true));
        _handlers.Add(InputElement.KeyDownEvent.AddClassHandler<TopLevel>((_, e) => Inspect(e.Source), RoutingStrategies.Tunnel, true));
        _handlers.Add(Button.ClickEvent.AddClassHandler<Button>((button, _) => Inspect(button), RoutingStrategies.Bubble, true));
        Dispatcher.UIThread.UnhandledException += OnDispatcherError;
        _heartbeat.Tick += TimerTick(Snapshot, this);
        _heartbeat.Start();
        Record("View " + views.Navigation.ActiveSection);
    }

    private void SectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActiveSection)) { Record("View " + _views?.Navigation.ActiveSection); }
    }

    private void Inspect(object? source)
    {
        if (source is not Avalonia.Visual visual) { return; }
        var controls = visual.GetSelfAndVisualAncestors().OfType<Control>().ToArray();
        var target = controls.OfType<ComboBox>().FirstOrDefault() ?? controls
            .FirstOrDefault(c => c is ComboBox or Button or DataGrid or TabControl or ListBox || c.Name is { Length: > 0 } name && !name.StartsWith("PART_", StringComparison.Ordinal));
        if (target is null) { return; }
        if (TopLevel.GetTopLevel(target) is Window window) { _lastDialog = window.GetType().Name; }
        var id = target.Name is { Length: > 0 and <= 80 } key && key.All(x => char.IsAsciiLetterOrDigit(x) || x == '_') ? key : "(unnamed)";
        Record($"{_lastDialog} {target.GetType().Name} {id}");
    }

    private void Record(string action)
    {
        if (_history.Count == 24) { _history.Dequeue(); }
        _history.Enqueue(action);
        Snapshot();
    }

    private void Snapshot()
    {
        if (_workspace is not { } workspace || _views is not { } views) { return; }
        var primary = workspace.Timing;
        var active = primary?.IsActive == true;
        var faulted = primary?.Fault is not null;
        static string Sources(IEnumerable<CaptureOptions> options) => string.Join(", ", options.Select(option =>
            TimingSourceTypes.Parse(option.Device)?.ToString() ?? (option.Simulation ? "Simulation" : "Other")));
        var summary = $"View {views.Navigation.ActiveSection} · window {_lastDialog} · series {views.Series.CurrentSeries?.Id}\n" +
            $"A active={active} pending={primary?.Pending ?? 0} sources={Sources(primary?.ActiveCaptureOptions ?? [])}\n";
        foreach (var role in Enum.GetValues<AuxiliaryTimingRole>())
        {
            var state = workspace.Auxiliary?.State(role);
            active |= state?.IsActive == true;
            faulted |= state?.Fault is not null;
            summary += $"{role} active={state?.IsActive == true} pending={state?.Pending ?? 0} sources={Sources(state?.AllOptions ?? [])}\n";
        }
        _timingProblem = faulted;
        Volatile.Write(ref _snapshot, summary + string.Join("\n", _history));
        _session.Heartbeat(DateTimeOffset.Now, active);
    }

    private void OnDispatcherError(object? sender, DispatcherUnhandledExceptionEventArgs args)
    {
        if (_handling || args.Exception is OutOfMemoryException or AccessViolationException) { return; }
        _handling = true;
        try
        {
            Report(args.Exception, "UI");
            args.Handled = true;
        }
        finally { _handling = false; }
    }

    internal void Report(Exception error, string origin)
    {
        try
        {
            var fingerprint = $"{origin} {error.GetType().FullName} {error.TargetSite?.DeclaringType?.FullName} {error.TargetSite?.Name}";
            var occurrences = _counts.GetOrAdd(fingerprint, static _ => new());
            if (Dispatcher.UIThread.CheckAccess())
            {
                try { Snapshot(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* Use the last good snapshot. */ }
            }
            var (count, saved) = occurrences.Record(_directory, origin, error, Volatile.Read(ref _snapshot));
            if (origin == "Unhandled exception") { return; }
            var action = _timingProblem || error is IOException or SeriesFileException
                ? "Check timing reception and saving. Compare device memory with saved impulses. "
                : "Check the current action and reopen the view. ";
            var notice = $"{origin} error ({count}). " + action +
                (saved ? "A local report is available." : "Could not save a report. Check the diagnostics folder.");
            Dispatcher.UIThread.Post(() =>
            {
                if (_views is { } views) { views.AuditTrail.FailureNotice = notice; }
            });
        }
#pragma warning disable CA1031 // A reporting failure must never replace the original exception.
        catch (Exception) { }
#pragma warning restore CA1031
    }

    public void Dispose()
    {
        Dispatcher.UIThread.UnhandledException -= OnDispatcherError;
        _heartbeat.Stop();
        foreach (var handler in _handlers) { handler.Dispose(); }
        if (_views is { } views) { views.Navigation.PropertyChanged -= SectionChanged; }
        _views = null;
        _workspace = null;
        _session.End();
    }
}
