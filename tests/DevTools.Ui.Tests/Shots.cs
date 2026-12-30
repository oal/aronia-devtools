using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>Pictures of the window with made-up content, in artifacts/shots, to be looked at.</summary>
public class Shots
{
    private static Settings Themed(bool dark, bool right = false) { var s = Settings.Load(null); s.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light; s.DrawerRight = right; return s; }

    [Theory]
    [InlineData(1440, 900, false), InlineData(1440, 900, true), InlineData(1024, 700, false), InlineData(2560, 1440, true)]
    public Task TheWindow(int width, int height, bool dark) => TestApp.Run(async bed =>
    {
        var end = $"-{width}{(dark ? "-dark" : "")}";
        await bed.Ready();
        await bed.Go("article status:changed words>1000 library sort:-words");
        await bed.Shot("grid" + end);
        bed.Grid.Select(3, 3);
        await bed.Press(PhysicalKey.Space);
        await bed.Until(() => bed.Drawer.Pane?.HistoryList.Children.Count > 0 || width < 1300 && bed.Drawer.Pane?.Detail is not null, "the entry");
        await bed.Shot("entry" + end);
        await bed.Press(PhysicalKey.Enter, Bed.Ctrl);
        await bed.Until(() => bed.Drawer.Trail.Count == 2 && bed.Drawer.Pane?.Detail is not null, "the reference");
        await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
        await bed.Until(() => bed.Drawer.Pane!.ReferenceList.Children.Count > 1, "what refers to it");
        await bed.Shot("trail" + end);
        await bed.Press(PhysicalKey.D, Bed.Ctrl | Bed.Shift);
        await bed.Shot("beside" + end);
        await bed.Press(PhysicalKey.L, Bed.Ctrl);
        await bed.Replace("article author:mo");
        await bed.Shot("typing" + end);
        await bed.Replace("article wrds>2");
        await bed.Shot("mistake" + end);
        await bed.Press(PhysicalKey.F1);
        await bed.Shot("shortcuts" + end);
        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        await bed.Shot("palette" + end);
        await bed.Press(PhysicalKey.Escape);
        await bed.Go("plantRecord");
        bed.Window.Run("Choose columns");
        await bed.Shot("columns" + end);
        await bed.Press(PhysicalKey.Escape);
        await bed.Go("event");
        await bed.Shot("empty" + end);
        await bed.Go("landingPage");
        await bed.Shot("scripts" + end);
        bed.Grid.Select(0, 0);
        if (!bed.Place.DrawerOpen) { await bed.Press(PhysicalKey.Space); }
        await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the page");
        await bed.Press(PhysicalKey.Digit1, Bed.Ctrl);
        await bed.Shot("components" + end);
        await bed.Go("recipe");
        await bed.Shot("unreadable" + end);
    }, settings: Themed(dark), size: (width, height));

    [Theory]
    [InlineData(1440, 900, false), InlineData(1440, 900, true), InlineData(1024, 700, false), InlineData(1024, 700, true), InlineData(760, 480, false)]
    public Task TheLists(int width, int height, bool dark) => TestApp.Run(async bed =>
    {
        var end = $"-{width}{(dark ? "-dark" : "")}";
        async Task Detail(int row) { bed.List.Grid.Focus(); bed.List.Grid.Select(row); await bed.Record(); }
        await bed.Ready();
        await bed.Open("Changesets");
        await bed.Shot("list-changesets" + end);
        await Detail(0);
        await bed.Shot("list-changeset" + end);
        await bed.Press(PhysicalKey.F8);
        await bed.Shot("list-conflict" + end);
        bed.Sheet.ScrollTo(bed.Sheet.Blocks.Last(b => b.Marked));
        bed.Sheet.ScrollBy(-260);
        await bed.Shot("list-locales" + end);
        bed.Sheet.ScrollTo(0);
        await bed.Press(PhysicalKey.F8);
        await bed.Press(PhysicalKey.D, Bed.Ctrl | Bed.Shift);
        await bed.Shot("list-below" + end);
        await bed.Press(PhysicalKey.D, Bed.Ctrl | Bed.Shift);
        await bed.Press(PhysicalKey.Digit2, Bed.Ctrl);
        await bed.Shot("list-json" + end);
        await bed.Press(PhysicalKey.Digit1, Bed.Ctrl);
        await bed.Press(PhysicalKey.L, Bed.Ctrl);
        await bed.Type("harbour");
        await bed.Shot("list-filter" + end);
        await bed.Open("Schema");
        await bed.Shot("list-schema" + end);
        bed.Sheet.ScrollTo(300);
        await bed.Shot("list-plan" + end);
        await Detail(3);
        await bed.Shot("list-type" + end);
        await bed.Open("Jobs");
        await bed.Shot("list-jobs" + end);
        bed.List.Drawer.Follow(new RecordTarget("jobs", "run:b1"), null);
        await bed.Until(() => bed.List.Drawer.Pane is { Detail.Id: "b1" }, "the run");
        await bed.Shot("list-run" + end);
        await Detail(6);
        await bed.Shot("list-job" + end);
        await bed.Open("Handlers");
        await bed.Shot("list-handlers" + end);
        await Detail(2);
        await bed.Shot("list-handler" + end);
        bed.Sheet.ScrollTo(1e9);
        await bed.Shot("list-handler-end" + end);
        await Detail(4);
        bed.Sheet.ScrollTo(1e9);
        await bed.Shot("list-section-failed" + end);
        await bed.Open("Webhooks");
        await Detail(1);
        await bed.Press(PhysicalKey.Enter);
        await bed.Press(PhysicalKey.Space);
        await bed.Shot("list-webhook" + end);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.List.Drawer is { At: 1, Pane.Detail: not null }, "the job");
        await bed.Shot("list-trail" + end);
        await bed.Open("Redirects");
        await bed.Shot("list-redirects" + end);
        await bed.Press(PhysicalKey.F1);
        await bed.Shot("list-shortcuts" + end);
        await bed.Press(PhysicalKey.Escape);
        await bed.Open("Changesets");
        bed.Window.Run("Clear the filter");
        await Detail(0);
        await bed.Press(PhysicalKey.F8);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Place == bed.Place && bed.Drawer.Pane?.Detail is not null, "the entry");
        await bed.Shot("list-visit" + end);
    }, settings: Themed(dark), environment: width == 1440 ? DemoEnvironments.Local : DemoEnvironments.Production, size: (width, height));

    [Theory, InlineData(false), InlineData(true)]
    public Task AdminSignIn(bool dark)
    {
        var pace = new HeldPace();
        pace.Throw["listing"] = new DevToolsException(Failure.Refused,
            "Admin rights are missing for production: 'jobs.list' needs the scope 'admin', which this token doesn't carry.") { NeedsAdmin = true };
        return TestApp.Run(async bed =>
        {
            var end = dark ? "-1440-dark" : "-1440";
            await bed.Ready();
            await bed.Open("Jobs");
            await bed.Shot("admin-button" + end);
            await bed.Click(bed.Button("Sign in with admin rights"));
            await bed.Shot("admin-question" + end);
        }, pace, Themed(dark), DemoEnvironments.Production, size: (1440, 900));
    }

    [Fact]
    public Task ListsThatFail() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Open("Jobs");
        await bed.Shot("list-refused-1440");
        await bed.Open("Webhooks");
        await bed.Shot("list-empty-1440");
        await bed.Open("Changesets");
        await bed.Press(PhysicalKey.L, Bed.Ctrl);
        await bed.Type("cs-1100");
        await bed.Shot("list-no-match-1440");
    }, settings: Themed(false), environment: DemoEnvironments.Staging);

    [Theory, InlineData(false), InlineData(true)]
    public Task Loading(bool dark) => TestApp.Run(async bed =>
    {
        var end = dark ? "-1440-dark" : "-1440";
        await bed.Until(() => bed.Pace.Tables.Count == 1, "the table");
        await bed.Replace("article words>1000 sort:-words");
        bed.Pace.Tables[0].Advance(1800, 14);
        await bed.Settle();
        await bed.Press(PhysicalKey.Escape);
        await bed.Go("article");
        await bed.Shot("loading" + end);
        await bed.Go("letter");
        var letters = bed.Pace.Tables[1];
        letters.Advance(5000, 1900);
        letters.WaitUntil(DateTimeOffset.UtcNow.AddSeconds(20));
        await bed.Until(() => bed.Place.Summary.Contains("goes on in"), "the pause");
        await bed.Shot("waiting" + end);
    }, new HeldPace { Loads = false }, Themed(dark));

    [Theory, InlineData(false), InlineData(true)]
    public Task Environments(bool dark) => TestApp.Run(async bed =>
    {
        var end = dark ? "-1440-dark" : "-1440";
        await bed.Until(() => bed.Pace.Held == 1, "connecting");
        await bed.Shot("connecting" + end);
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Ready();
        await bed.Shot("production" + end);
        await bed.Press(PhysicalKey.O, Bed.Ctrl);
        await bed.Shot("environments" + end);
        foreach (var (type, name) in ((string, string)[])[("partner", "not-signed-in"), ("archive", "unreachable"), ("guarded", "refused")]) { await Fail(type, name); }
        async Task Fail(string type, string name)
        {
            bed.Window.ChooseEnvironment();
            await bed.Settle();
            await bed.Type(type);
            await bed.Press(PhysicalKey.Enter);
            await bed.Until(() => bed.Window.State is Notice { Heading: var h } && !h.StartsWith("Connecting"), name);
            await bed.Shot(name + end);
        }
    }, new HeldPace { Hold = { "open:production" } }, Themed(dark), DemoEnvironments.Production);

    [Theory, InlineData(false), InlineData(true)]
    public Task FindEntry(bool dark)
    {
        var end = dark ? "-1440-dark" : "-1440";
        var mode = "results";
        var env = new FindEnvironments((text, type, after, ct) => mode switch
        {
            "results" => Task.FromResult(new FoundEntries([
                FindEnvironments.Entry(FindEnvironments.One, "Harbour lights", locale: "en", status: "published", url: "/articles/harbour-lights", snippet: "The harbour lights shine over the water on a clear evening."),
                FindEnvironments.Entry(FindEnvironments.Two, "Havnen om natten", locale: "nb", status: "changed", url: "/nyheter/havnen-om-natten", snippet: "Om natten ligger havnen stille og mørk."),
                FindEnvironments.Entry(FindEnvironments.Three, "Ada Lind", type: "author", locale: "en", status: "draft", url: null, snippet: "Ada writes about the harbour and the people who work there."),
            ], null)),
            "empty" => Task.FromResult(new FoundEntries([], null)),
            _ => Task.FromException<FoundEntries>(new DevToolsException(Failure.Refused, "The host couldn't search: the search index isn't built yet.", "Run the search indexer, or try again in a moment.")),
        });
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await bed.Press(PhysicalKey.F, Bed.Ctrl);
            var overlay = bed.Window.Overlays.GetVisualDescendants().OfType<FindEntry>().Single();
            await bed.Type("harbour");
            await bed.Until(() => overlay.Entries.Count == 3, "the results");
            await bed.Shot("find-results" + end);
            mode = "empty";
            await bed.Press(PhysicalKey.A, Bed.Ctrl);
            await bed.Type("nothing like this");
            await bed.Until(() => overlay.Message == "No entry matches.", "nothing found");
            await bed.Shot("find-empty" + end);
            mode = "fail";
            await bed.Press(PhysicalKey.A, Bed.Ctrl);
            await bed.Type("broken");
            await bed.Until(() => overlay.Message.Contains("search index", StringComparison.Ordinal), "the failure");
            await bed.Shot("find-failure" + end);
        }, settings: Themed(dark), environment: FindEnvironments.Url, size: (1440, 900), environments: env);
    }
}
