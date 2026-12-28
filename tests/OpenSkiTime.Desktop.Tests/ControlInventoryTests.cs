using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.AiControl;
using OpenSkiTime.Desktop;
using OpenSkiTime.LiveTiming.ControlPanel;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class ControlInventoryTests
{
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
            if (decision is "Milestone 3a" or "Milestone 3b" or "Milestone 4" or "Milestone 5b" or
                "Milestone 6a" or "Milestone 6b" or "Milestone 6c" or "Milestone 6d") { continue; }
            if (decision.StartsWith("Excluded ", StringComparison.Ordinal))
            {
                Assert.True(decision[9..].Trim().Length > 5, line);
                continue;
            }
            var command = CommandCatalogue.Find(decision);
            Assert.True(command is not null, line);
            Assert.Equal(command.Risk.ToString(), cells[4]);
            Assert.Equal(command.Risk == RiskClass.Read ? "ControlReadTests" : "ControlChangeTests", cells[5]);
            mapped.Add(command.Name);
        }
        Assert.Equal(expected.Order(), documented.Order());
        Assert.Equal(CommandCatalogue.All.Select(x => x.Name).Order(), mapped.Order());
    }
}
