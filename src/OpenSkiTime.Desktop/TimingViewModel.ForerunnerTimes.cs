using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Reporting;

namespace OpenSkiTime.Desktop;

public sealed partial class TimingViewModel
{
    // Every run of the timed competition on one sheet, opened in the PDF reader for printing. Reads only what is saved and
    // works away from the UI thread, so capture and the timing view go on meanwhile.
    [RelayCommand]
    private async Task PrintForerunnerTimesAsync()
    {
        if (TimingCompetition is not { } competition || workspace.FilePath is not { } file) { return; }
        try
        {
            var sheet = await Task.Run(() => ForerunnerTimesSheet.ReadAsync(workspace, competition.Id, new AlgeDecoderFactory(), Views.Window.Clock.GetLocalNow()));
            if (workspace.FilePath != file) { return; } // another series was opened meanwhile
            if (!sheet.HasTimes) { Views.Window.SetStatus($"{competition.Values.ShortLabel}: no forerunner has a recorded time yet."); return; }
            var path = Path.Combine(Path.GetTempPath(), "OpenSkiTime-ForerunnerTimes-" + Guid.NewGuid().ToString("N") + ".pdf");
            Views.PdfFactory._temporaryPdfs.Add(path);
            await Task.Run(() => File.WriteAllBytes(path, ForerunnerTimesPdf.Render(sheet)));
            if (workspace.FilePath != file) { return; }
            Views.PdfFactory._pdfOpener.Open(path);
            Views.Window.SetStatus($"{competition.Values.ShortLabel}: forerunner times opened for printing.");
        }
        catch (SeriesConflictException) { /* Another series was opened meanwhile: nothing to print. */ }
        catch (DomainValidationException ex) { Views.Window.SetStatus(ex.Message, true); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (workspace.FilePath != file) { return; }
            Trace.TraceError("Forerunner times could not be printed: {0}", ex.GetType().Name);
            Views.Window.SetStatus("Could not open the forerunner times. Check temporary folder permissions and the default PDF reader, then retry.", true);
        }
    }
}
