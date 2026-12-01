using System.Net;
using System.Text.Json;
using FlaUI.Core.Definitions;
using OpenSkiTime.Tests.FullRace;
using Xunit;

namespace OpenSkiTime.Desktop.E2E;

public sealed class AnnouncementWindowTests
{
    [DesktopE2EFact]
    public void OperatorCanPostAndClearFromTiming()
    {
        var root = DemoVideoTests.DemoRoot();
        var race = new SyntheticRace(raceDate: DateOnly.FromDateTime(DateTime.Now));
        using var app = DesktopApp.Launch(root, local => File.WriteAllBytes(Path.Combine(local, "fis-points-list.zip"), race.PointsListArchive()));
        app.Maximize();
        var office = new RaceOffice(app, race);
        office.CreateSeries(Path.Combine(root, "Announcements.ost"));
        office.CreateCompetition();
        office.ImportCompetitors();
        office.DrawFirstRun();
        office.OpenRun("Timing", 1);
        office.ConnectSimulator();
        Assert.Null(app.TryByName("Announcements…"));

        app.Click("Live timing…");
        var panel = app.Retry(() => app.Automation.GetDesktop().FindFirstChild(app.By.ByName("OpenSkiTime · Live timing control panel")),
            TimeSpan.FromSeconds(30));
        DesktopApp.Invoke(panel.FindAllDescendants(app.By.ByName("Start").And(app.By.ByControlType(ControlType.Button)))[0]);
        var url = app.Retry(() => panel.FindAllDescendants(app.By.ByControlType(ControlType.Text))
            .Select(x => x.Name).FirstOrDefault(name => name.StartsWith("http://", StringComparison.Ordinal) && name.Contains("/r/", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(60));
        var publicUri = new Uri(url);
        var stateUri = new Uri(publicUri, $"/api/sessions/{publicUri.Segments[^1]}/state");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        string[] Announcements()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, stateUri);
            using var response = http.Send(request);
            if (response.StatusCode == HttpStatusCode.NotFound) { return []; }
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(response.Content.ReadAsStream());
            return document.RootElement.TryGetProperty("announcements", out var posts)
                ? posts.EnumerateArray().Select(p => p.GetProperty("text").GetString()!).ToArray() : [];
        }

        app.WaitUntil(() => app.TryByName("Announcements…") is { IsEnabled: true }, "announcements enabled after Local starts");
        DesktopApp.Invoke(app.ById("RaceAnnouncementsButton"));
        var dialog = app.Retry(() => app.Window.ModalWindows.FirstOrDefault(w => w.Title == "Race announcements"));
        const string first = "Inspection starts at 08:15";
        const string second = "Desk announcement log sentinel";
        void Post(string text)
        {
            app.SetText(app.ById("AnnouncementText", dialog), text);
            DesktopApp.Invoke(app.ById("PostAnnouncement", dialog));
            app.WaitUntil(() => Announcements().Contains(text), "published announcement");
        }
        Post(first);
        Post(second);
        Assert.Equal(new[] { second, first }, Announcements());
        var item = app.Retry(() => app.ById("ActiveAnnouncements", dialog).FindAllDescendants(app.By.ByControlType(ControlType.ListItem)).FirstOrDefault());
        item.Patterns.SelectionItem.Pattern.Select();
        DesktopApp.Invoke(app.ById("ClearSelectedAnnouncement", dialog));
        app.WaitUntil(() => Announcements().SequenceEqual(new[] { first }), "selected announcement cleared");
        DesktopApp.Invoke(app.ById("ClearAllAnnouncements", dialog));
        app.WaitUntil(() => Announcements().Length == 0, "all announcements cleared");

        foreach (var path in Directory.EnumerateFiles(app.LocalData, "*.log", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            Assert.DoesNotContain(second, reader.ReadToEnd(), StringComparison.Ordinal);
        }
    }
}
