using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.AiControl;
using OpenSkiTime.Desktop;
using OpenSkiTime.LiveTiming.ControlPanel;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class ControlInventoryTests
{
    // Keep shrinking the remaining calls as late entries, timing, results and reports move into Application.
    // Inspect the built assemblies so a static import or a fully qualified method name cannot hide a new call.
    [Fact]
    public void RaceDecisionsAndDrawSeedsStayOutOfPresentationAndTransport()
    {
        Assert.Equal([
            "FisResultXml.Create", "FisResultXml.FileName",
            "FisStartOrder.DefaultLateBib", "FisStartOrder.DefaultLatePosition",
            "TimingReplay.HasInput", "TimingReplay.HasSourceTiming", "TimingReplay.HasTrainingInput",
            "TimingReplay.InputVersion", "TimingReplay.Restore", "TimingReplay.UsesTraining"
        ], RaceCalls(typeof(MainViewModel).Assembly));
        // ReadDispatcher creates a per-instance key to authenticate audit references.
        Assert.Equal(["RandomNumberGenerator.GetBytes", "TimingReplay.UsesTraining"], RaceCalls(typeof(ControlHost).Assembly));
    }

    private static string[] RaceCalls(Assembly assembly)
    {
        using var stream = File.OpenRead(assembly.Location);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var calls = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var handle in metadata.MemberReferences)
        {
            var member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference) { continue; }
            var type = metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)member.Parent).Name);
            var method = metadata.GetString(member.Name);
            if (type is "FisStartOrder" or "FlexStartOrder" or "TimingReplay" or "FisResultXml" or "Random" or "RandomNumberGenerator"
                || type == "RaceEnvironment" && method == "get_NewDrawSeed"
                || type == "TimingWorkspace" && method is "StartAsync" or "StopAsync" or "SelectRunAsync" or "HoldAllAsync"
                    or "FollowStartOrderAsync" or "ExpectAsync" or "ArmAsync" or "RetryStorage" or "RefreshIntermediateCountAsync"
                || type == "AuxiliaryTimingWorkspace" && method is "StartAsync" or "StopAsync" or "SwitchRunAsync"
                    or "RequestStop" or "StopAllAsync" or "RetryStorage")
            { calls.Add(type + "." + method); }
        }
        return [.. calls];
    }

    // Inspect the compiled properties so multiline attributes, partial classes and hand-written
    // commands (for example PDF rows) are checked in exactly the same way.
    private static IEnumerable<string> Commands(Assembly assembly) =>
        from type in assembly.GetTypes()
        from property in type.GetProperties(BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly |
            BindingFlags.Public | BindingFlags.NonPublic)
        where typeof(IRelayCommand).IsAssignableFrom(property.PropertyType)
        select type.Name + "." + property.Name;

    [Fact]
    public void EveryDesktopAndLivePanelCommandHasAnInventoryDecision()
    {
        var expected = Commands(typeof(MainViewModel).Assembly).Concat(Commands(typeof(PanelViewModel).Assembly)).ToList();
        var documented = new List<string>();
        var mapped = new HashSet<string>();
        var seen = new HashSet<string>();
        foreach (var line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "ai-control.md")))
        {
            if (!line.StartsWith("| ", StringComparison.Ordinal) || line.StartsWith("| Action |", StringComparison.Ordinal)) { continue; }
            var cells = line.Split('|', StringSplitOptions.TrimEntries);
            Assert.Equal(7, cells.Length);
            var action = cells[1].Trim('`');
            Assert.True(action.Length > 0 && seen.Add(action) && cells[2].Length > 0, line);
            if (!action.StartsWith("UI/", StringComparison.Ordinal)) { documented.Add(action); }
            var decision = cells[3].Trim('`');
            if (decision is "Milestone 6a" or "Milestone 6b" or "Milestone 6c" or "Milestone 6d") { continue; }
            if (decision.StartsWith("Excluded ", StringComparison.Ordinal))
            {
                Assert.True(decision[9..].Trim().Length > 5, line);
                continue;
            }
            var command = CommandCatalogue.Find(decision);
            Assert.True(command is not null, line);
            Assert.Equal(command.Risk.ToString(), cells[4]);
            var desktop = command.Name == "devices.configure" || command.Area == "timing" &&
                command.Risk == RiskClass.Change && !CommandCatalogue.IsTimingCorrection(command.Name) && command.Name != "timing.late-entry";
            Assert.Equal(command.Risk == RiskClass.Read ? "ControlReadTests" : desktop ? nameof(DesktopWorkflowTests) : "ControlChangeTests", cells[5]);
            mapped.Add(command.Name);
        }
        Assert.Equal(expected.Order(), documented.Order());
        Assert.Equal(CommandCatalogue.All.Select(x => x.Name).Order(), mapped.Order());
    }
}
