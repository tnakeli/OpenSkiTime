using Microsoft.Data.Sqlite;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed partial class ControlChangeTests
{
    private async Task CheckPdfCommandsAsync()
    {
        var path = Path.Combine(_root.FullName, "layout.pdf");
        await Change("pdf.preview", new { request_id = Guid.NewGuid(), basis = await Basis("pdf.status"), top = "18.5", path });
        Assert.True(File.Exists(path));
        Assert.Equal(15, (await _workspace.ReadPdfFactoryAsync()).Profile.TopMm);
        await Change("pdf.profile", new { request_id = Guid.NewGuid(), basis = await Basis("pdf.status"), top = "18.5",
            show_codes = true, background = path });
        var profile = (await _workspace.ReadPdfFactoryAsync()).Profile;
        Assert.True(profile.ShowCodesInNonFisReports);
        Assert.Equal(18.5m, profile.TopMm);
        Assert.Equal(await File.ReadAllBytesAsync(path), profile.TemplatePdf);
        var status = await Send("pdf.status");
        Assert.DoesNotContain(Convert.ToBase64String(profile.TemplatePdf!), status.Result!.Value.GetRawText(), StringComparison.Ordinal);

        const string competition = "Race1";
        var race = new { competition };
        var current = await Send("pdf.status", race);
        var entry = current.Result!.Value.GetProperty("reports").EnumerateArray().First(x =>
            x.GetProperty("id").GetString()!.Contains("/CompetitionEntries/", StringComparison.Ordinal));
        var report = entry.GetProperty("id").GetString()!;
        var output = Path.Combine(_root.FullName, entry.GetProperty("relativePath").GetString()!);
        var first = new { request_id = Guid.NewGuid(), basis = current.Basis, competition, report };
        await Change("pdf.generate", first);
        Assert.True(File.Exists(output));
        Assert.Equal(report, Assert.Single((await _workspace.ReadPdfFactoryAsync()).Reports).ReportId);
        var overwrite = first with { request_id = Guid.NewGuid(), basis = await Basis("pdf.status", race) };
        Assert.Equal(ControlErrors.Blocked, (await Send("pdf.generate", overwrite, overwrite.request_id)).Error?.Code);
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("pdf.regenerate", overwrite, overwrite.request_id)).Error?.Code);
        var original = await File.ReadAllBytesAsync(output);
        await File.AppendAllTextAsync(output, "external edit");
        var edited = await File.ReadAllBytesAsync(output);
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
        Assert.Equal(edited, await File.ReadAllBytesAsync(output));
        await Change("pdf.regenerate", overwrite with { request_id = Guid.NewGuid(), basis = await Basis("pdf.status", race) });
        Assert.NotEmpty(original);
        Assert.NotEqual(edited, await File.ReadAllBytesAsync(output));

        await Change("pdf.add", new { request_id = Guid.NewGuid(), basis = await Basis("pdf.status", race), competition,
            title = "Course", path });
        var custom = Assert.Single((await _workspace.ReadPdfFactoryAsync()).CustomPdfs);
        Assert.Equal(CustomPdfScope.Competition, custom.Scope);
        Assert.False(custom.Live);
        var edit = new { request_id = Guid.NewGuid(), basis = await Basis("pdf.status", race), competition, report = custom.ReportId };
        await Change("pdf.rename", new { edit.request_id, edit.basis, competition, edit.report, title = "Slalom map" });
        async Task<object> Selection() => new { request_id = Guid.NewGuid(), basis = await Basis("pdf.status", race), competition, edit.report };
        await Change("live.publish", await Selection());
        Assert.True(Assert.Single((await _workspace.ReadPdfFactoryAsync()).CustomPdfs).Live);
        await Change("live.withdraw", await Selection());
        Assert.False(Assert.Single((await _workspace.ReadPdfFactoryAsync()).CustomPdfs).Live);
        await Change("live.publish", await Selection());
        var replace = new { request_id = Guid.NewGuid(), basis = await Basis("pdf.status", race), competition, edit.report, path = output };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("pdf.replace", replace, replace.request_id)).Error?.Code);
        await File.AppendAllTextAsync(output, "changed");
        Assert.Equal(ControlErrors.Conflict, (await _requests.DecideAsync(_requests.First!.Key, true))!.Error?.Code);
        Assert.True(Assert.Single((await _workspace.ReadPdfFactoryAsync()).CustomPdfs).Live);
        await Change("pdf.replace", replace with { request_id = Guid.NewGuid(), basis = await Basis("pdf.status", race) });
        var replaced = Assert.Single((await _workspace.ReadPdfFactoryAsync()).CustomPdfs);
        Assert.False(replaced.Live);
        Assert.Equal("Slalom map", replaced.Title);
        Assert.Equal(CustomPdfRules.Sha256(await File.ReadAllBytesAsync(output)), replaced.Sha256);
        await Change("pdf.remove", await Selection());
        Assert.Empty((await _workspace.ReadPdfFactoryAsync()).CustomPdfs);
    }

    [Fact]
    public async Task APrintedFileWithNoReceiptCanOnlyBeRegisteredWithTheSameBytesEvenAfterReopen()
    {
        _allow = true;
        await Change("pdf.profile", new { request_id = Guid.NewGuid(), basis = await Basis("pdf.status"), top = "16" });
        var status = await Send("pdf.status");
        var entry = status.Result!.Value.GetProperty("reports")[0];
        var path = Path.Combine(_root.FullName, entry.GetProperty("relativePath").GetString()!);
        var args = new { request_id = Guid.NewGuid(), basis = status.Basis, report = entry.GetProperty("id").GetString() };
        await using (var sql = new SqliteConnection($"Data Source={FileName};Pooling=False"))
        {
            await sql.OpenAsync();
            await using var inject = sql.CreateCommand();
            inject.CommandText = "CREATE TRIGGER FailRecord BEFORE INSERT ON PdfFactory BEGIN SELECT RAISE(ABORT, 'Injected'); END;";
            await inject.ExecuteNonQueryAsync();
            var answer = await Send("pdf.generate", args, args.request_id);
            Assert.Equal(ControlErrors.Incomplete, answer.Error?.Code);
            Assert.True(File.Exists(path));
            Assert.Empty((await _workspace.ReadPdfFactoryAsync()).Reports);
            inject.CommandText = "DROP TRIGGER FailRecord";
            await inject.ExecuteNonQueryAsync();
        }
        await _workspace.OpenAsync(FileName);
        var bytes = await File.ReadAllBytesAsync(path);
        await File.AppendAllTextAsync(path, "changed");
        Assert.Equal(ControlErrors.Incomplete, (await Send("pdf.generate", args, args.request_id)).Error?.Code);
        Assert.Empty((await _workspace.ReadPdfFactoryAsync()).Reports);
        await File.WriteAllBytesAsync(path, bytes);
        var written = File.GetLastWriteTimeUtc(path);
        var lease = path + ".generation.lock";
        await File.WriteAllTextAsync(lease, "unrelated");
        Assert.Equal(ControlErrors.Incomplete, (await Send("pdf.generate", args, args.request_id)).Error?.Code);
        Assert.Equal("unrelated", await File.ReadAllTextAsync(lease));
        using (File.Open(lease, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(ControlErrors.Incomplete, (await Send("pdf.generate", args, args.request_id)).Error?.Code);
        }
        await Change("pdf.generate", args);
        Assert.False(File.Exists(lease));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Equal(args.report, Assert.Single((await _workspace.ReadPdfFactoryAsync()).Reports).ReportId);
    }
}
