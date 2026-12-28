using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed partial class ControlChangeTests
{
    private byte[]? _cache;
    private byte[] _download = SyntheticList("12.34");

    private static byte[] SyntheticList(string value) => FisPointsListTests.Archive(
        "1\tAL\t990101\tSAMPLE\tTest\tM\t2005-02-03\tFIN\t\tTest club\t\tA\n" +
        "2\tAL\t990103\tSYNTHETIC\tNew\tW\t2005-03-03\tFIN\t\tTest club\t\tA\n",
        $"7\t465\t1\tSL\t{value}\t2\t\t2026-09-22\n" +
        "8\t465\t2\tGS\t45.67\t3\t\t2026-09-22\n");

    private async Task<(Guid Operation, ControlReply Page)> DownloadListAsync() => await Lookup("points.download",
        new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), date = "2026-09-24" });

    private async Task CheckFisPointsAsync()
    {
        var list = await DownloadListAsync();
        Assert.Null(_cache);
        await Change("points.store", new { request_id = Guid.NewGuid(), basis = list.Page.Basis, operation = list.Operation });
        var result = await Send("points.search", new { search = "synthetic" });
        Assert.Equal("990103", result.Result!.Value.GetProperty("rows")[0].GetProperty("code").GetString());
        var add = new { code = "990103" };
        await Change("points.add", new { request_id = Guid.NewGuid(), basis = await Basis("points.preview", add), add.code });
        var desk = await _workspace.ReadCompetitorDeskAsync();
        var athlete = desk.Competitors.Single(x => x.Values.FederationCode == add.code);
        Assert.Equal(45.67m, desk.FisPointsOf(athlete.Id)!.Gs);
        Assert.Equal(ControlErrors.Blocked, (await Send("points.preview", add)).Error?.Code);
        var original = await Basis("points.preview");
        _download = SyntheticList("23.45");
        list = await DownloadListAsync();
        var replacement = new { request_id = Guid.NewGuid(), basis = list.Page.Basis, operation = list.Operation };
        Assert.Equal(ControlErrors.Invalid, (await Send("points.store", replacement, replacement.request_id)).Error?.Code);
        await Change("points.replace", replacement with { request_id = Guid.NewGuid() });
        var update = new { request_id = Guid.NewGuid(), basis = original, reviewed = true };
        Assert.Equal(ControlErrors.Conflict, (await Send("points.apply", update, update.request_id)).Error?.Code);
        Assert.Null(_requests.First);
        var changes = await Send("points.preview");
        Assert.Equal(1, changes.Result!.Value.GetProperty("context").GetProperty("missingCodes").GetInt32());
        await Change("points.apply", update with { request_id = Guid.NewGuid(), basis = changes.Basis! });
        desk = await _workspace.ReadCompetitorDeskAsync();
        var updated = desk.Competitors.Single(x => x.Values.FederationCode == "990101");
        Assert.Equal(23.45m, desk.FisPointsOf(updated.Id)!.Sl);
        Assert.Equal("Test club", updated.Values.Club);
        Assert.Equal("1327", Assert.Single(desk.PointsLists!).Code);
    }

    [Fact]
    public async Task ReplacingAChangedPointsArchiveLapsesWithoutWriting()
    {
        _allow = true;
        _cache = SyntheticList("90.00");
        var list = await DownloadListAsync();
        var request = new { request_id = Guid.NewGuid(), basis = list.Page.Basis, operation = list.Operation };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("points.replace", request, request.request_id)).Error?.Code);
        var other = _cache = SyntheticList("11.11");
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
        Assert.Same(other, _cache);
    }

    [Fact]
    public void MissingPointsClearTheDisciplineButNotTheGeneralValueAndDuplicatesAreSkipped()
    {
        var id = Guid.NewGuid();
        var series = new SeriesDetails(Guid.NewGuid(), new("Test", "Slope", "Club", new(2026, 9, 24), new(2026, 9, 24), "FIN", "2026/27"), 1, []);
        var athlete = new CompetitorValues("SAMPLE", "", 2005, "990101", "FIN", null, Gender.Male);
        var desk = new CompetitorDeskDetails(series.Id, 1, [new(id, athlete with { FederationCode = "990102" }),
            new(Guid.NewGuid(), athlete), new(Guid.NewGuid(), athlete)], [], [],
            new Dictionary<Guid, CompetitorFisPoints> { [id] = new("1227", null, null, 65.00m, null, null, 30.00m) });
        var plan = FisPointsUpdate.Prepare(new(series, desk, [], [], null), FisPointsListReader.Read(_download), null);
        Assert.Equal(1, plan.DuplicateCodes);
        Assert.Equal(1, plan.MissingCodes);
        var row = Assert.Single(plan.Batch.Rows);
        Assert.Equal(id, row.CompetitorId);
        Assert.True(row.FisPointsSpecified);
        Assert.Null(row.FisPoints!.Sl);
        Assert.Equal(30.00m, row.FisPoints.All);
    }
}
