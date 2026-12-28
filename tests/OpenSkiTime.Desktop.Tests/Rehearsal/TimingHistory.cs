using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenSkiTime.Application;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

// The fixed recordings predate the receipts for operating the clock. Derive those from the recorded
// operator steps and the run on screen, independently of the command dispatcher and the journal.
internal sealed record ExpectedTimingAction(DateTimeOffset At, string Action, int? Position = null, int? Bib = null,
    Guid List = default, Guid Competition = default, int Run = 0, long Revision = 0)
{
    public static ExpectedTimingAction? Before(DesktopRaceDriver driver, RaceStep step)
    {
        var vm = driver.ViewModel;
        var at = step.Clock!.Value;
        ExpectedTimingAction? action = step switch
        {
            OpenTiming x when !vm.Navigation.IsTimingSection || vm.Timing.TimingCompetition?.Values.ShortLabel != x.Competition || vm.Timing.TimingRun != x.Run
                => new(at, "Open"),
            SetInput x when driver.Workspace.Timing!.IsHeld(DesktopRaceDriver.Channel(x.Position)) == x.On
                => new(at, x.On ? "Resume" : "Hold", DesktopRaceDriver.Channel(x.Position)),
            // "Next at start" is a queue edit, already covered by the original history.
            ExpectNext { Position: "finish" } x => new(at, "Expect", 1, x.Bib),
            _ => null
        };
        // Opening is logged before the listener can mark this run started.
        return action is null ? null : action with { Revision = driver.Workspace.Session.Series!.Revision };
    }

    public ExpectedTimingAction After(DesktopRaceDriver driver) => this with
    {
        List = driver.Workspace.Timing!.ListId!.Value,
        Competition = driver.ViewModel.Timing.TimingCompetition!.Id,
        Run = driver.ViewModel.Timing.TimingRun
    };

    public void Check((string Column, object? Value)[] receipt, (string Column, object? Value)[] change)
    {
        var command = "timing." + Action.ToLowerInvariant();
        var id = Assert.IsType<string>(receipt.Single(x => x.Column == "RequestId").Value);
        Assert.NotEqual(Guid.Empty, Guid.Parse(id));
        var at = At.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);
        var details = JsonSerializer.Serialize(new
        {
            change = command, list = List, action = Action, role = "A", Position, Bib, Enabled = (bool?)null, TimeTicks = (long?)null
        });
        (string, object?)[] expectedReceipt =
        [
            ("RequestId", id), ("Command", command), ("ContentHash", null), ("CompetitionId", Competition.ToString().ToUpperInvariant()),
            ("Run", (long)Run), ("Channel", "Desktop"), ("Client", null), ("ClientVersion", null), ("ConnectionId", null),
            ("Operator", DesktopRaceDriver.Operator), ("At", at)
        ];
        (string, object?)[] expectedChange =
        [
            ("RequestId", id), ("Event", "Committed"), ("At", at), ("Operator", DesktopRaceDriver.Operator), ("Revision", Revision),
            ("Reason", null), ("Step", null), ("Details", details), ("Result", null), ("SendKey", null)
        ];
        Assert.Equal(expectedReceipt, receipt);
        Assert.Equal(expectedChange, change[1..]);
    }
}

internal sealed partial class EventFileText
{
    // Compare every new receipt and change before giving the original rows their old numbers.
    // Random races, crash tests and the writer for future references always see the full history.
    public static EventFileText ReadFixedRace(byte[] file, IReadOnlyList<ExpectedTimingAction> actions)
        => RaceRecording.ReadDatabase(file, db =>
        {
            var tables = Tables(db, older: null);
            ref var receipts = ref tables[Array.FindIndex(tables, t => t.Name == "CommandReceipts")].Rows;
            ref var changes = ref tables[Array.FindIndex(tables, t => t.Name == "ChangeLog")].Rows;
            Assert.Equal(receipts.Length, changes.Length);
            var next = 0;
            for (var i = 0; i < changes.Length; i++)
            {
                var change = changes[i];
                Assert.Equal(("Id", (object?)(i + 1L)), change[0]);
                var command = (string)receipts[i].Single(x => x.Column == "Command").Value!;
                if (command is "timing.open" or "timing.hold" or "timing.resume" or "timing.expect")
                {
                    Assert.True(next < actions.Count, $"Unexpected {command} at change {i + 1}.");
                    actions[next++].Check(receipts[i], change);
                    continue;
                }
                change[0] = ("Id", i + 1L - next);
                changes[i - next] = change;
                receipts[i - next] = receipts[i];
            }
            Assert.Equal(actions.Count, next);
            changes = changes[..^next];
            receipts = receipts[..^next];
            return CompareWithOriginalReports(tables);
        });

    // The nightly schema 5 writer also fills and confirms a timing report after every FIS race.
    public static EventFileText ReadAgainstSchemaFive(byte[] file, byte[] older) =>
        RaceRecording.ReadDatabase(file, db => CompareWithOriginalReports(Tables(db, older)));

    private static EventFileText CompareWithOriginalReports((string Name, (string Column, object? Value)[][] Rows)[] tables)
    {
        foreach (var row in tables.Single(t => t.Name == "TimingReports").Rows)
        {
            var savedAt = Assert.IsType<string>(row.Single(x => x.Column == "SavedAt").Value);
            var index = Array.FindIndex(row, x => x.Column == "ValuesJson");
            row[index] = ("ValuesJson", CheckReportSources(Assert.IsType<string>(row[index].Value),
                DateTimeOffset.Parse(savedAt, CultureInfo.InvariantCulture)));
        }
        return FromTables(tables, version: null);
    }

    // The recorded operator fills the gaps in captured evidence, then reviews and saves in the same step.
    // Keep every original field, including SourceReference, for the exact comparison with the recording.
    internal static string CheckReportSources(string json, DateTimeOffset savedAt)
    {
        var draft = JsonNode.Parse(json)!;
        foreach (var sync in new[] { "Sync", "HandSync", "SyncCheckA", "SyncCheckB", "SyncCheckAStart", "SyncCheckBStart" })
        { Check(draft[sync]); }
        foreach (var run in draft["Runs"]!.AsArray())
        {
            foreach (var bib in new[] { run!["First"], run["Last"] })
            {
                Check(bib!["BStart"]); Check(bib["BFinish"]);
                Check(bib["HandStart"]); Check(bib["HandFinish"]);
            }
        }
        foreach (var association in draft["Associations"]!.AsArray()) { Check(association!["Stamp"]); }
        return draft.ToJsonString();

        void Check(JsonNode? stamp)
        {
            if (stamp is null) { return; }
            const string actor = DesktopRaceDriver.Operator;
            var reference = stamp["SourceReference"]!.GetValue<string>();
            var expected = reference == "manual"
                ? new ReportTimeSource(ReportTimeMethod.Operator, null, actor, actor, savedAt)
                : new ReportTimeSource(ReportTimeMethod.Captured, reference, "OpenSkiTime", actor, savedAt);
            Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expected), stamp["Source"]),
                $"Wrong report source at {stamp.GetPath()}. Expected {expected}, found {stamp["Source"]}.");
            stamp.AsObject().Remove("Source");
        }
    }
}
