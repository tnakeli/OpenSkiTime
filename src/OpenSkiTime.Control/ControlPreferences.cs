using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.AiControl;

/// <summary>Only these local settings are shared. There is no generic key or file access.</summary>
public sealed class ControlPreferences(Func<AutomaticBackupSettings> backup,
    Func<AutomaticBackupSettings, AutomaticBackupSettings, CancellationToken, Task> saveBackup,
    Func<Task<IReadOnlyList<CategoryRulePreset>>> presets,
    Func<CategoryRulePreset, IReadOnlyList<CategoryRuleValues>, CancellationToken, Task> savePreset)
{
    internal AutomaticBackupSettings ReadBackup()
    {
        try { return backup(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { throw new ControlException(ControlErrors.Blocked, "Check the local backup settings in OpenSkiTime."); }
    }

    internal async Task<IReadOnlyList<CategoryRulePreset>> ReadPresetsAsync()
    {
        try { return await presets(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { throw new ControlException(ControlErrors.Blocked, "Check the saved category rules in OpenSkiTime."); }
    }

    internal Task SaveBackupAsync(AutomaticBackupSettings before, AutomaticBackupSettings after, CancellationToken ct) =>
        saveBackup(before, after, ct);

    internal async Task<CategoryRulePreset> ReadPresetAsync(CommandArguments args) =>
        CategoryRulePreset.Find(await ReadPresetsAsync(), args.Text("name") ?? CategoryRulePreset.DefaultName);

    internal Task SavePresetAsync(CategoryRulePreset before, IReadOnlyList<CategoryRuleValues> after, CancellationToken ct) =>
        savePreset(before, after, ct);
}

public sealed partial class ReadDispatcher
{
    private async Task<ControlReply> PresetAsync(ReadQuery query, CancellationToken ct)
    {
        var series = await workspace.ReadRaceIndexAsync(ct);
        var preset = await Preferences.ReadPresetAsync(query.Args);
        query.Basis = query.Basis with { Series = series.Id, SeriesRevision = series.Revision, Evidence = ReadQuery.Digest(preset) };
        return query.Answer(preset.Rules);
    }
}

public sealed partial class ControlDispatcher
{
    private async Task<PreparedChange> PreparePreferenceAsync(ControlHello client, ControlCommand command,
        ControlRequest request, CancellationToken ct)
    {
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        if (reads.CaptureNeedsStorage())
        { throw new ControlException(ControlErrors.Blocked, "Timing is waiting for storage. Check app.status."); }
        var generation = workspace.Session.Generation;
        var preferences = reads.Preferences;
        if (command.Name == "backups.configure")
        {
            var current = workspace.Session.Series;
            var before = preferences.ReadBackup();
            var basis = new ReadBasis(client.Instance, generation, current?.Id, current?.Revision, Evidence: ReadQuery.Digest(before));
            if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
            var directory = args.Text("directory");
            var enabled = args.Flag("enabled") ?? before.Enabled;
            var after = new AutomaticBackupSettings(enabled, directory is null ? before.Directory : reads.Files.CheckBackupFolder(directory));
            if (before == after) { throw CommandArguments.Invalid("Choose a different folder or backup setting."); }
            static string Describe(AutomaticBackupSettings value) => (value.Enabled ? "On" : "Off") + " · " + value.Directory;
            return new(new(generation, current?.Id ?? Guid.Empty), command.Risk, "Change automatic backups on this computer",
                $"{Describe(before)} → {Describe(after)}", ReadQuery.Digest(new { basis, after }), new(EditorKind.Backup),
                (_, token) =>
                {
                    if (directory is not null && reads.Files.CheckBackupFolder(directory) != after.Directory) { throw ReadQuery.Conflict(); }
                    return preferences.SaveBackupAsync(before, after, token);
                });
        }

        var view = await workspace.ReadOverviewAsync(ct: ct);
        var series = view.Series;
        var preset = await preferences.ReadPresetAsync(args);
        var source = new ReadBasis(client.Instance, generation, series.Id, series.Revision, Evidence: ReadQuery.Digest(preset));
        if (args.Text("basis") != ReadQuery.Digest(source)) { throw ReadQuery.Conflict(); }
        var store = command.Name == "categories.store";
        var existing = view.Desk.Categories.Select(x => x.Values).ToArray();
        var rules = store ? existing : preset.Rules;
        if (rules.Count == 0)
        { throw CommandArguments.Invalid(store ? "Add categories first." : "Choose a saved set from categories.presets."); }
        if (!store)
        {
            foreach (var rule in rules) { rule.Validated(series.Values.EndDate.Year); }
        }
        var title = store ? "Save reusable categories on this computer" : "Replace all event categories";
        var preview = $"{series.Values.Name} · Set '{preset.Name}' · {(store ? preset.Rules.Count : existing.Length)} → {rules.Count} categories";
        return new(new(generation, series.Id), command.Risk, title, preview, ReadQuery.Digest(new { source, rules }),
            new(EditorKind.Categories), async (context, token) =>
            {
                if (store)
                {
                    var current = await workspace.ReadRaceIndexAsync(token);
                    if (current.Id != series.Id || current.Revision != series.Revision) { throw ReadQuery.Conflict(); }
                    await preferences.SavePresetAsync(preset, rules, token);
                }
                else { await workspace.ReplaceCategoryRulesAsync(rules, series.Revision, context, token); }
            });
    }
}
