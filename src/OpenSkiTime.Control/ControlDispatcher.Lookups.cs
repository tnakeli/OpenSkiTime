using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

public sealed partial class ControlDispatcher
{
    private async Task<OnlineQuery> PrepareLookupAsync(ControlHello client, ControlCommand command, ControlRequest request,
        ChangeRequests coordinator, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        if (reads.CaptureNeedsStorage())
        { throw new ControlException(ControlErrors.Blocked, "Timing is waiting for storage. Check app.status."); }
        var generation = workspace.Session.Generation;
        var series = workspace.Session.Series;
        if (command.Name is "report.receipt" or "report.device")
        { return await reads.PrepareEvidenceAsync(client.Instance, command, args, ct); }
        if (command.Name == "devices.fetch") { return reads.Devices.Fetch(client, workspace, args); }
        if (command.Area == "fis" && command.Name != "fis.submission")
        { return await PrepareFisLookupAsync(client.Instance, command, args, coordinator, ct); }
        if (command.Name == "fissi.preview")
        { return await PrepareRegistrationLookupAsync(client.Instance, args, ct); }
        var basis = new ReadBasis(client.Instance, generation, series?.Id, series?.Revision,
            Evidence: args.Id("operation") is { } operation ? ReadQuery.Digest(operation) : null);
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        var target = new CommandTarget(generation, series?.Id ?? Guid.Empty);
        if (command.Name == "report.homologations") { return reads.Reports.RefreshCatalogue(target); }
        if (command.Name == "fis.submission")
        {
            if (submissions is null) { throw new ControlException(ControlErrors.Blocked, "FIS submission checks are unavailable."); }
            var id = args.Id("submission")!.Value;
            return new(target, async token =>
            {
                var response = (await submissions.Status(id, token)).Submission;
                if (response.Uuid != id) { throw ReadQuery.Conflict(); }
                return new LookupRows<FisSubmissionFile>(response.Files,
                    new { response.Uuid, response.IsTest, response.Summary }, file => new { file.FileName, file.Status, file.RaceCodex });
            });
        }
        if (command.Name == "points.download") { return reads.Points.Download(target, args); }
        var clock = workspace.Environment.Clock;
        if (weather is null) { throw new ControlException(ControlErrors.Blocked, "Weather service is unavailable."); }
        if (command.Name == "weather.places")
        {
            var location = args.Text("location")!;
            if (location.Length > 160) { throw CommandArguments.Invalid("Choose a shorter location name."); }
            return new(target, async token => new LookupRows<WeatherPlace>(await weather.SearchAsync(location, token)));
        }
        var place = coordinator.LookupItem<WeatherPlace>(args);
        var date = args.Date("date") ?? DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        return new(target, async token =>
            new LookupRows<WeatherHour>(await weather.BrowseAsync(place, date, clock.GetUtcNow(), token),
                new { place.Name, date, source = "Open-Meteo (CC BY 4.0)" }));
    }
}
