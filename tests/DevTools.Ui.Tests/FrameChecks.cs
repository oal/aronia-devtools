using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

public class FrameChecks
{
    private static string? Heading(Bed bed) => (bed.Window.State as Notice)?.Heading;
    private static async Task Choose(Bed bed, string name) { await bed.Press(PhysicalKey.O, Bed.Ctrl); await bed.Type(name); await bed.Press(PhysicalKey.Enter); }

    private static DevToolsException MissingAdmin() =>
        new(Failure.Refused, "Admin rights are missing for local: 'jobs.list' needs the scope 'admin', which this token doesn't carry.") { NeedsAdmin = true };

    private sealed class RecordingEnvironments(IEnvironments inner) : IEnvironments
    {
        public List<(string Name, bool Admin)> SignIns { get; } = [];
        public Task<IReadOnlyList<EnvironmentRef>> ListAsync(string? projectFolder, CancellationToken ct) => inner.ListAsync(projectFolder, ct);
        public Task<IWorkspace> OpenAsync(EnvironmentRef environment, CancellationToken ct) => inner.OpenAsync(environment, ct);
        public Task SignInAsync(EnvironmentRef environment, bool admin, CancellationToken ct)
        {
            SignIns.Add((environment.Name, admin));
            return inner.SignInAsync(environment, admin, ct);
        }
    }

    [Fact]
    public Task The_first_start_offers_the_environments() => TestApp.Run(async bed =>
    {
        await bed.Until(() => bed.Window.State is not null, "the list");
        Assert.Contains("staging.example.com", bed.Texts(bed.Window));
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "staging");
        Assert.Equal(DemoEnvironments.Staging.AbsoluteUri, bed.Window.Settings.Environment);
    }, environment: new Uri("https://unknown.example.com"));

    [Fact]
    public Task Production_says_so_at_all_times() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        Assert.NotNull(bed.Find("Environment: production, production"));
        Assert.Equal("article - production - Aronia DevTools", bed.Window.Title);
        await bed.Press(PhysicalKey.B, Bed.Ctrl);
        Assert.NotNull(bed.Find("Environment: production, production"));
        await Choose(bed, "local");
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "local", "local");
        Assert.Contains("local, development", Avalonia.Automation.AutomationProperties.GetName(bed.Button("Environment"))!);
    }, environment: DemoEnvironments.Production);

    [Fact]
    public Task A_restored_database_is_told_of_in_every_place_and_leads_to_Sync() => TestApp.Run(async bed =>
    {
        const string text = "This database was restored from production. Jobs, webhooks and email are off until it is adopted.";
        await bed.Ready();
        foreach (var go in (Func<Task>[])[() => Task.CompletedTask, () => bed.Open("Jobs"), () => bed.Operations(), () => bed.Press(PhysicalKey.P, Bed.Alt)])
        {
            await go();
            Assert.Contains(text, bed.Texts(bed.Window));
            Assert.Equal(text + " Show it in Sync", Avalonia.Automation.AutomationProperties.GetName(bed.Button(text)));
        }
        // A list that has a record open tells of the database again.
        await bed.Click(bed.Button(text));
        await bed.Until(() => bed.Window.Place is ListingPlace { Listing.Key: "sync", Reading: false }, "Sync");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        Assert.False(bed.List.Drawer.OnAbout);
        bed.Window.Run("Show where the database came from");
        await bed.Settle();
        Assert.True(bed.List.Drawer.OnAbout);
        await Choose(bed, "local");
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "local", "local");
        Assert.Null(bed.Find("This database was restored"));
    }, environment: DemoEnvironments.Staging);

    [Fact]
    public Task A_database_of_the_hosts_own_has_no_strip_and_asks_for_nothing() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        bed.Window.Written();
        await bed.Settle();
        Assert.Null(bed.Find("This database was restored"));
        Assert.DoesNotContain(bed.Window.Commands, c => c.Title == "Show where the database came from" && c.CanRun);
        Assert.Equal(0, bed.Pace.Count("status"));
    });

    [Fact]
    public Task A_restored_production_host_isnt_said_to_have_anything_off()
    {
        var pace = new HeldPace();
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            var strip = Avalonia.Automation.AutomationProperties.GetName(bed.Button("This database was restored"))!;
            Assert.Contains("isn't adopted yet. Jobs, webhooks and email stay on, since this is a production host.", strip);
            Assert.DoesNotContain("off", strip);
        }, pace, environment: DemoEnvironments.Production, environments: new DemoEnvironments(pace, 3000) { RestoredAt = DemoEnvironments.Production });
    }

    [Fact]
    public Task Signing_in_waits_can_be_cancelled_and_then_opens() => TestApp.Run(async bed =>
    {
        bed.Pace.Hold.Add("signin");
        await bed.Until(() => Heading(bed) == "You are not signed in to partner", "the question");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Heading(bed) == "Signing in to partner", "the wait");
        await bed.Click(bed.Button("Cancel"));
        Assert.Contains("not signed in", bed.Texts(bed.Window));
        // The browser comes back after all, which must not open anything now.
        bed.Pace.Release();
        await Task.Delay(30);
        await bed.Settle();
        Assert.Null(bed.Window.Workspace);

        bed.Pace.Hold.Clear();
        await bed.Type("partner");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Workspace is not null || Heading(bed)?.StartsWith("You are") == true, "partner");
        if (bed.Window.Workspace is null) { await bed.Click(bed.Button("Sign in")); }
        await bed.Ready();
    }, environment: DemoEnvironments.Partner);

    [Fact]
    public Task Ordinary_sign_in_never_asks_for_admin_rights()
    {
        var pace = new HeldPace();
        var environments = new RecordingEnvironments(new DemoEnvironments(pace, 3000, false));
        return TestApp.Run(async bed =>
        {
            await bed.Until(() => Heading(bed) == "You are not signed in to partner", "the question");
            Assert.False(bed.Window.Overlays.Open);
            await bed.Click(bed.Button("Sign in"));
            await bed.Until(() => environments.SignIns.Count == 1, "the sign-in");
            Assert.Equal([("partner", false)], environments.SignIns);
            Assert.False(bed.Window.Overlays.Open);
            await bed.Ready();
        }, pace, environment: DemoEnvironments.Partner, environments: environments);
    }

    [Fact]
    public Task Needs_admin_offers_sign_in_and_asks_before_it_starts()
    {
        var pace = new HeldPace();
        pace.Throw["listing"] = MissingAdmin();
        var environments = new RecordingEnvironments(new DemoEnvironments(pace, 3000, false));
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await bed.Open("Jobs");
            Assert.Equal("Jobs can't be read", bed.List.Notice!.Heading);
            Assert.Contains("Admin rights are missing", bed.Texts(bed.List.Notice));
            Assert.DoesNotContain("aronia login --admin", bed.Texts(bed.List.Notice));
            Assert.Contains(bed.Window.Commands, c => c.Title == "Sign in with admin rights" && c.CanRun);
            await bed.Click(bed.Button("Sign in with admin rights"));
            Assert.True(bed.Window.Overlays.Open);
            var question = bed.Texts(bed.Window.Overlays);
            Assert.Contains("The token can manage users, tokens, webhooks and jobs", question);
            Assert.Contains("aronia CLI on this machine gets the same rights", question);
            Assert.Empty(environments.SignIns);
            await bed.Click(bed.Button("Cancel"));
            await bed.Settle();
            Assert.False(bed.Window.Overlays.Open);
            Assert.Empty(environments.SignIns);
            Assert.Equal("jobs", bed.List.Listing.Key);
            await bed.Click(bed.Button("Sign in with admin rights"));
            pace.Throw.Clear();
            await bed.Click(bed.Button("Continue"));
            await bed.Until(() => environments.SignIns.Count == 1, "the sign-in");
            Assert.Equal([("local", true)], environments.SignIns);
            await bed.Until(() => bed.Window.Workspace is not null && bed.Window.Place is ListingPlace { Listing.Key: "jobs", Reading: false } && bed.List.Table is not null, "jobs again");
            Assert.Equal("jobs", bed.List.Listing.Key);
        }, pace, environments: environments);
    }

    [Fact]
    public Task An_environment_chosen_during_the_sign_in_opens_at_its_own_place()
    {
        var pace = new HeldPace();
        pace.Hold.Add("signin");
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await bed.Go("author");
            bed.Window.Run("Sign in with admin rights");
            await bed.Settle();
            await bed.Click(bed.Button("Continue"));
            await bed.Until(() => pace.Held == 1, "the browser");
            await Choose(bed, "staging");
            await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "staging");
            await bed.Ready();
            Assert.DoesNotContain("author", bed.Line.Text ?? "");
        }, pace);
    }

    [Fact]
    public Task Admin_sign_in_reopens_the_same_place_and_record()
    {
        var pace = new HeldPace();
        var environments = new RecordingEnvironments(new DemoEnvironments(pace, 3000, false));
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await bed.Open("Changesets");
            await bed.Press(PhysicalKey.ArrowDown);
            await bed.Record();
            var id = bed.List.Drawer.Current!.Id;
            Assert.NotNull(id);
            Assert.Contains(bed.Window.Commands, c => c.Title == "Sign in with admin rights" && c.CanRun);
            bed.Window.Run("Sign in with admin rights");
            await bed.Settle();
            Assert.True(bed.Window.Overlays.Open);
            await bed.Click(bed.Button("Continue"));
            await bed.Until(() => environments.SignIns.Count == 1, "the sign-in");
            Assert.Equal([("local", true)], environments.SignIns);
            await bed.Until(() => bed.Window.Place is ListingPlace { Listing.Key: "changesets", Reading: false } && ((ListingPlace)bed.Window.Place).Drawer.Current?.Id == id && ((ListingPlace)bed.Window.Place).Drawer.Pane?.Detail is not null, "the same record");
            Assert.Equal(id, bed.List.Drawer.Current!.Id);
        }, pace, environments: environments);
    }

    [Theory]
    [InlineData("archive", "archive can't be reached", "No answer from old.example.net.")]
    [InlineData("guarded", "guarded refused access", "Ask an administrator")]
    public Task Failures_say_what_happened(string name, string heading, string text) => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Choose(bed, name);
        await bed.Until(() => Heading(bed) == heading, heading);
        Assert.Contains(text, bed.Texts(bed.Window));
        Assert.Null(bed.Window.Workspace);
        Assert.Equal(0, bed.Grid.Count);
        var asked = bed.Pace.Count("open");
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => bed.Pace.Count("open") == asked + 1 && Heading(bed) == heading, "another try");
        await bed.Click(bed.Button("Other environments"));
        await bed.Type("local");
        await bed.Press(PhysicalKey.Enter);
        await bed.Ready();
    });

    [Fact]
    public Task Switching_while_loading_drops_the_first_environment() => TestApp.Run(async bed =>
    {
        // Production answers after staging was chosen, and its table after that.
        await bed.Until(() => bed.Pace.Held == 1, "production to be asked");
        Assert.Equal("Connecting to production", Heading(bed));
        await Choose(bed, "staging");
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "staging");
        bed.Pace.Release();
        await Task.Delay(30);
        await bed.Settle();
        Assert.Equal("staging", bed.Window.Workspace!.Environment.Name);
        Assert.DoesNotContain("production", bed.Window.Title);
    }, new HeldPace { Hold = { "open:production" } }, environment: DemoEnvironments.Production);

    [Fact]
    public Task Switching_while_a_table_is_read_drops_the_table() => TestApp.Run(async bed =>
    {
        await bed.Until(() => bed.Pace.Held == 1, "the table to be asked for");
        Assert.Equal("Reading article", bed.Place.Summary);
        var first = (DemoWorkspace)bed.Window.Workspace!;
        bed.Pace.Hold.Clear();
        await Choose(bed, "staging");
        await bed.Ready();
        await bed.Go("tag");
        bed.Pace.Release();
        await Task.Delay(30);
        await bed.Settle();
        Assert.True(first.Closed);
        Assert.Equal("tag", bed.Grid.Table!.Type.Key);
        Assert.Equal("tag", bed.Place.Table!.Type.Key);
    }, new HeldPace { Hold = { "table:article" } });

    [Fact]
    public Task A_table_that_fails_can_be_tried_again() => TestApp.Run(async bed =>
    {
        bed.Pace.Throw["table"] = new DevToolsException(Failure.Refused, "You may not read articles.", "Ask for access.");
        await bed.Until(() => bed.Place.Notice?.Heading == "article can't be read", "the failure");
        Assert.Contains("Ask for access.", bed.Texts(bed.Place.Notice!));
        bed.Pace.Throw.Clear();
        await bed.Click(bed.Button("Try again"));
        await bed.Ready();
        bed.Pace.Throw["table"] = new DevToolsException(Failure.NotSignedIn, "The sign-in ran out.");
        bed.Place.Go("tag");
        await bed.Until(() => Heading(bed) == "You are not signed in to local", "the question");
    });

    [Fact]
    public Task The_sidebar_opens_types_and_can_be_hidden() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("article status:draft");
        await bed.Click(bed.Place.Types.Row("tag")!);
        await bed.Until(() => bed.Place.Table?.Type.Key == "tag", "tag");
        Assert.Equal("tag ", bed.Line.Text);
        Assert.True(bed.Grid.IsFocused);
        Assert.True(bed.Place.Types.Row("tag")!.On);
        await bed.Press(PhysicalKey.B, Bed.Ctrl);
        Assert.False(bed.Place.Types.IsEffectivelyVisible);
        Assert.False(bed.Window.Settings.Sidebar);
        await bed.Press(PhysicalKey.B, Bed.Ctrl);
        Assert.True(bed.Place.Types.IsEffectivelyVisible);
    });

    [Fact]
    public Task The_palette_runs_commands_and_goes_to_types() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        await bed.Type("go red");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Place.Table?.Type.Key == "redirect", "redirect");
        Assert.True(bed.Grid.IsFocused);
        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        await bed.Type("theme: dark");
        await bed.Press(PhysicalKey.Enter);
        Assert.True(Ui.Dark);
        Assert.False(bed.Window.Overlays.Open);
        await bed.Press(PhysicalKey.F6);
        Assert.Equal((false, ThemeChoice.Light), (Ui.Dark, bed.Window.Settings.Theme));
        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        await bed.Press(PhysicalKey.Escape);
        Assert.True(bed.Grid.IsFocused);
    });

    [Fact]
    public Task Shortcuts_are_shown_from_the_commands() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        // The headless platform gives the symbol without Shift, unlike a real one.
        Avalonia.Headless.HeadlessWindowExtensions.KeyPress(bed.Window, Key.OemQuestion, Bed.Shift, PhysicalKey.Slash, "?");
        await bed.Settle();
        Assert.True(bed.Window.Overlays.Open);
        var texts = bed.Texts(bed.Window.Overlays);
        foreach (var c in bed.Window.Commands.Where(c => c.Keys is not null)) { Assert.Contains(c.Title, texts); }
        await bed.Press(PhysicalKey.Escape);
        // In the query line it is a letter like any other.
        await bed.Press(PhysicalKey.L, Bed.Ctrl);
        await bed.Press(PhysicalKey.Slash, Bed.Shift);
        Assert.False(bed.Window.Overlays.Open);
        await bed.Press(PhysicalKey.F1);
        Assert.True(bed.Window.Overlays.Open);
    });

    [Fact]
    public Task No_shortcut_means_two_things() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.Space);
        await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the entry");
        var keys = bed.Window.Commands.Where(c => c.CanRun && c.Keys is not null).SelectMany(c => c.Keys!.Split(", ")).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
    });

    [Fact]
    public Task Everything_with_a_click_has_a_name() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.Space);
        await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the entry");
        foreach (var t in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(bed.Window).OfType<Tap>()) { Assert.False(string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(t))); }
        // Tab goes through all of it and never gets stuck.
        var seen = new HashSet<IInputElement>();
        for (var i = 0; i < 40; i++) { await bed.Press(PhysicalKey.Tab); if (bed.Window.FocusManager!.GetFocusedElement() is { } f) { seen.Add(f); } }
        Assert.True(seen.Count > 15);
    });

    [Fact]
    public async Task What_a_person_set_is_there_the_next_time()
    {
        var folder = Directory.CreateTempSubdirectory("devtools-");
        var file = Path.Combine(folder.FullName, "settings.json");
        try
        {
            await TestApp.Run(async bed =>
            {
                await bed.Ready();
                await bed.Replace("article words>2000");
                await bed.Press(PhysicalKey.Enter);
                bed.Grid.Select(0, 2);
                await bed.Press(PhysicalKey.H, Bed.Ctrl | Bed.Shift);
                await bed.Press(PhysicalKey.B, Bed.Ctrl);
                await bed.Press(PhysicalKey.Space);
                await bed.Press(PhysicalKey.F6);
            }, settings: Settings.Load(file), environment: DemoEnvironments.Production);
            var again = Settings.Load(file);
            Assert.Equal((false, true), (again.Sidebar, again.Drawer));
            Assert.NotEqual(ThemeChoice.System, again.Theme);
            await TestApp.Run(async bed =>
            {
                await bed.Ready();
                Assert.Equal("production", bed.Window.Workspace!.Environment.Name);
                Assert.Equal("article words>2000 ", bed.Line.Text);
                Assert.DoesNotContain("kind", bed.Grid.Shown);
                Assert.True(bed.Place.DrawerOpen);
                await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the entry in the drawer");
            }, settings: again);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(""), InlineData("{"), InlineData("null"), InlineData("[1]")]
    [InlineData("""{"width":-5,"height":1e999,"theme":77,"hosts":{"https://x.example.com/":null}}""")]
    [InlineData("""{"width":-5,"theme":77,"hosts":{"https://x.example.com/":{"recent":null,"columns":{"a":[null,{"key":"b","width":-1}]}}}}""")]
    public void A_broken_file_gives_the_defaults(string text)
    {
        var folder = Directory.CreateTempSubdirectory("devtools-");
        try
        {
            var file = Path.Combine(folder.FullName, "settings.json");
            File.WriteAllText(file, text);
            var s = Settings.Load(file);
            Assert.Equal((1440, 900, ThemeChoice.System), (s.Width, s.Height, s.Theme));
            s.Host(new("https://x.example.com/")).Recent.Add("a");
            s.Flush();
            Assert.Equal(["a"], Settings.Load(file).Host(new("https://x.example.com/")).Recent);
            // A folder that can't be written is no error either.
            var nowhere = Settings.Load(Path.Combine(file, "inside", "settings.json"));
            nowhere.Flush();
        }
        finally { folder.Delete(true); }
    }

    [Theory, InlineData(false), InlineData(true)]
    public Task Text_has_enough_contrast(bool dark) => TestApp.Run(async bed =>
    {
        await bed.Settle();
        Ui.SetDark(dark);
        static double Light(Avalonia.Media.Color c) { static double L(byte b) { var v = b / 255.0; return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4); } return .2126 * L(c.R) + .7152 * L(c.G) + .0722 * L(c.B); }
        static double Ratio(Avalonia.Media.SolidColorBrush a, Avalonia.Media.SolidColorBrush b) { var (x, y) = (Light(a.Color), Light(b.Color)); return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05); }
        foreach (var ground in (Avalonia.Media.SolidColorBrush[])[Ui.Surface, Ui.Raised, Ui.Soft, Ui.Hover])
        {
            foreach (var ink in (Avalonia.Media.SolidColorBrush[])[Ui.Ink, Ui.Ink2, Ui.Ink3, Ui.Accent, Ui.Good, Ui.Warn, Ui.Bad]) { Assert.True(Ratio(ink, ground) >= 4.5, $"{ink.Color} on {ground.Color}: {Ratio(ink, ground):0.00}"); }
        }
        Assert.True(Ratio(Ui.OnAccent, Ui.Accent) >= 4.5 && Ratio(Ui.Bad, Ui.BadSoft) >= 4.5 && Ratio(Ui.Ink3, Ui.BadSoft) >= 4.5 && Ratio(Ui.Ink, Ui.Match) >= 4.5 && Ratio(Ui.SoftInk, Ui.Soft) >= 4.5);
    });
}
