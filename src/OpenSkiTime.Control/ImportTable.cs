using System.Text;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

internal static class ImportTable
{
    private sealed record Table(FilePreview File, ReadBasis Basis, ImportPreview Preview, bool HasClears)
    {
        public bool NeedsReview => HasClears || Preview.Warnings.Count != 0 ||
            Preview.Rows.Any(x => x.Warnings.Count != 0 || x.ReviewNotes.Count != 0);
    }

    private static async Task<Table> ReadAsync(Guid instance, CommandArguments args, SeriesWorkspace workspace,
        ControlFiles files, CancellationToken ct)
    {
        var generation = workspace.Session.Generation;
        FilePreview file;
        string text;
        try
        {
            file = await files.PreviewAsync(args.Text("path")!, ControlFileKind.TabSeparated, source: true, ct);
            var bytes = await files.ReadAsync(file, ControlFiles.TableByteLimit, ct);
            var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            text = new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException) { throw CommandArguments.Invalid("Save this table as UTF-8."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new ControlException(ControlErrors.Blocked, "Cannot read this local table. Check access and close other writers."); }

        var view = await workspace.ReadOverviewAsync(ct: ct);
        var series = view.Series;
        var competition = args.Text("competition") is { } name ? ReadQuery.Resolve(series, name).Id : (Guid?)null;
        var table = TsvExchange.Parse(text);
        if (table.Count > 5001 || table.Any(row => row.Length > 256))
        { throw CommandArguments.Invalid("Split the table into parts of at most 5,000 competitors and 256 columns."); }
        var clears = table.Skip(1).Any(row => row.Any(cell => cell.Trim() == "~"));
        var preview = TsvExchange.Preview(text, series, view.Desk, competition);
        if (workspace.Session.Generation != generation) { throw ReadQuery.Conflict(); }
        var basis = new ReadBasis(instance, generation, series.Id, series.Revision, competition,
            Evidence: ReadQuery.Digest(new { file.Path, file.ContentHash, preview }));
        return new(file, basis, preview, clears);
    }

    public static async Task<ControlReply> PreviewAsync(ReadQuery query, SeriesWorkspace workspace, ControlFiles files,
        CancellationToken ct)
    {
        Table table;
        try { table = await ReadAsync(query.Basis.Instance, query.Args, workspace, files, ct); }
        catch (DomainValidationException ex) { throw CommandArguments.Invalid(ex.Message); }
        query.Basis = table.Basis;
        var preview = table.Preview;
        return query.Page(preview.Rows.Select(row => new
        {
            row.SourceRow, row.CompetitorId, row.IsNew, row.Values, row.Entries, row.ChangedFields, row.Points,
            row.PointsSpecified, row.Warnings, row.ReviewNotes
        }), new
        {
            preview.SeriesId, table.Basis.Competition, preview.Warnings, table.NeedsReview, table.HasClears,
            additions = preview.Rows.Count(x => x.IsNew), matches = preview.Rows.Count(x => !x.IsNew)
        });
    }

    public static async Task<PreparedChange> PrepareAsync(Guid instance, ControlCommand command, CommandArguments args,
        SeriesWorkspace workspace, ControlFiles files, CancellationToken ct)
    {
        var table = await ReadAsync(instance, args, workspace, files, ct);
        var fingerprint = ReadQuery.Digest(table.Basis);
        if (args.Text("basis") != fingerprint) { throw ReadQuery.Conflict(); }
        var preview = table.Preview;
        var matched = preview.Rows.Count(x => !x.IsNew);
        if (command.Name == "import.add" && matched != 0)
        { throw new ControlException(ControlErrors.Blocked, "This table matches saved competitors. Review it and use import.apply."); }
        if (table.NeedsReview && args.Flag("reviewed") != true)
        { throw new ControlException(ControlErrors.Blocked, "Review the full preview, including warnings, matches and clears, before applying."); }

        var commit = new ImportCommit(preview.SeriesId, preview.Revision, preview.SourceHash, preview.Rows.Select(x =>
            new ImportCommitRow(x.CompetitorId, x.Values, x.Entries, x.Points, x.PointsSpecified)).ToArray());
        var changed = preview.Rows.Where(x => !x.IsNew).SelectMany(x => x.ChangedFields).Distinct().Order(StringComparer.Ordinal).ToArray();
        // Keep the approval route for MCP. Only the exact preview can establish a routine points update.
        var pointsOnly = command.Name == "import.apply" && !table.NeedsReview && matched == preview.Rows.Count &&
            changed is ["Points"] && preview.Rows.All(x => x.Entries.Count == 0 && (!x.PointsSpecified || x.Points is not null));
        var summary = $"{Path.GetFileName(table.File.Path)} · {preview.Rows.Count - matched} new · {matched} matched" +
            (matched == 0 ? "" : $" · Changed fields: {string.Join(", ", changed)}") +
            (table.HasClears ? " · Includes explicit clears" : "") +
            $" · {preview.Rows.Count(x => x.Warnings.Count > 0)} uncertain matches";
        return new(new(table.Basis.Generation, preview.SeriesId, table.Basis.Competition), pointsOnly ? RiskClass.Change : command.Risk,
            "Import competitors", summary, fingerprint, new(EditorKind.Import), async (context, token) =>
            {
                try { await files.RecheckAsync(table.File, token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ControlException)
                { throw new SeriesConflictException(); }
                // Apply the already reviewed, immutable rows. Never parse the path again here.
                await workspace.ApplyImportAsync(commit, context, token);
            });
    }
}
