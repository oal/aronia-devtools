using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>Content shown as a changeset has it: choosing one, leaving it, what is marked, and what happens when it ends.</summary>
public class ChangesetChecks
{
    private static readonly Guid First = DemoChangesets.IdOf(0), Third = DemoChangesets.IdOf(2);

    private static Changesets Changesets(Bed bed) => bed.Window.Changesets;
    private static DemoChangesets Demo(Bed bed) => ((DemoWorkspace)bed.Window.Workspace!).Changesets;
    private static Chooser Card(Bed bed) => bed.Window.Overlays.GetVisualDescendants().OfType<Chooser>().Single();
    private static Guid Selected(Bed bed) => bed.Place.Table!.Id(bed.Grid.SelectedEntry);
    private static string Line(Bed bed) => bed.Place.Summary;

    private static async Task Ready(Bed bed) { await bed.Ready(); await bed.Until(() => Changesets(bed).Can, "whether it can be done"); }

    private static async Task Open(Bed bed, string find = "")
    {
        await bed.Press(PhysicalKey.E, Bed.Ctrl);
        await bed.Until(() => Card(bed).Shown.Count > 1, "the changesets");
        if (find.Length > 0) { await bed.Type(find); }
    }

    private static async Task Use(Bed bed, Guid id)
    {
        Changesets(bed).Use(Demo(bed).List().Items.Single(c => c.Id == id));
        await Shown(bed);
    }

    private static Task Shown(Bed bed) => bed.Until(() => bed.Place.Table is not null && !bed.Place.Busy && Changesets(bed).Current is null or { Entries: not null }, "the content through it");

    /// <summary>The first row with this mark.</summary>
    private static int Marked(Bed bed, string mark) => Enumerable.Range(0, bed.Grid.Count).First(v => bed.Grid.Mark!(bed.Grid.EntryAt(v)).Text == mark);

    private static async Task Read(Bed bed) { if (!bed.Place.DrawerOpen) { await bed.Press(PhysicalKey.Space); } await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the entry"); }

    [Fact]
    public Task It_is_chosen_with_the_keyboard_and_the_header_names_it() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        Assert.NotNull(bed.Find("Changeset: none"));
        var outside = bed.Place.Table;
        await Open(bed, "harbour");
        var name = Card(bed).Shown[0].Text;
        Assert.StartsWith("Fix the harbour series", name, StringComparison.Ordinal);
        await bed.Press(PhysicalKey.Enter);
        await Shown(bed);
        Assert.Equal(name, Changesets(bed).CurrentName);
        Assert.NotNull(bed.Find($"Changeset: {name}, "));
        Assert.Contains(name, bed.Window.Title, StringComparison.Ordinal);
        Assert.StartsWith($"3,000 entries as {name} has them", Line(bed), StringComparison.Ordinal);
        Assert.NotSame(outside, bed.Place.Table);
        Assert.DoesNotContain("diting", bed.Texts(bed.Window), StringComparison.Ordinal);
        // It is named in the other places too.
        await bed.Open("Jobs");
        Assert.NotNull(bed.Find($"Changeset: {name}, "));

        await bed.Press(PhysicalKey.E, Bed.Ctrl | Bed.Shift);
        await Shown(bed);
        Assert.Null(Changesets(bed).Current);
        Assert.NotNull(bed.Find("Changeset: none"));
        Assert.Same(outside, bed.Place.Table);
        Assert.DoesNotContain("has them", Line(bed), StringComparison.Ordinal);
    });

    [Fact]
    public Task It_is_chosen_and_left_with_one_click_and_from_the_palette() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        await bed.Click(bed.Button("Changeset: none"));
        await bed.Until(() => Card(bed).Shown.Count > 1, "the changesets");
        await bed.Click(bed.Button("Winter opening hours"));
        await Shown(bed);
        Assert.Equal(First, Changesets(bed).Current!.Id);
        await bed.Click(bed.Button("Leave the changeset"));
        await Shown(bed);
        Assert.Null(Changesets(bed).Current);
        Assert.True(bed.Grid.IsFocused);

        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        await bed.Type("changeset has it");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Card(bed).Shown.Count > 1, "the changesets");
        await bed.Press(PhysicalKey.Enter);
        await Shown(bed);
        Assert.NotNull(Changesets(bed).Current);
        // The card offers to leave it first.
        await Open(bed);
        Assert.StartsWith("Leave ", Card(bed).Shown[0].Text, StringComparison.Ordinal);
        await bed.Press(PhysicalKey.Enter);
        await Shown(bed);
        Assert.Null(Changesets(bed).Current);
    });

    [Fact]
    public Task Query_place_and_trail_stay_when_the_view_changes() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        await bed.Go("article words>300 sort:-words");
        bed.Grid.Select(600, 4);
        await Read(bed);
        await bed.Until(() => bed.Drawer.Pane!.Detail!.Id == Selected(bed), "the selected entry");
        var author = bed.Drawer.Pane!.Detail!.Fields.First(f => f.Refs.Count > 0).Refs[0];
        bed.Drawer.Follow(author);
        await bed.Until(() => bed.Drawer.Trail.Count == 2 && bed.Drawer.Pane?.Detail is not null, "the reference");
        bed.Grid.ScrollTo(120, bed.Grid.ScrollY + 66);
        await bed.Settle();
        var before = (Selected(bed), bed.Grid.SelectedLane, bed.Grid.ScrollX, bed.Grid.ScrollY, bed.Line.Text, bed.Drawer.Trail.Count);
        foreach (var id in (Guid?[])[First, Third, null])
        {
            if (id is { } through) { await Use(bed, through); } else { Changesets(bed).Leave(); await Shown(bed); }
            await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the entry again");
            Assert.Equal(before, (Selected(bed), bed.Grid.SelectedLane, bed.Grid.ScrollX, bed.Grid.ScrollY, bed.Line.Text, bed.Drawer.Trail.Count));
            Assert.Equal(author.Id, bed.Drawer.Current!.Id);
        }
    });

    /// <summary>The title that the query finds is only in the changeset.</summary>
    [Fact]
    public Task An_entry_that_isnt_in_the_other_view_gives_way_to_the_first_row() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        await Use(bed, First);
        await bed.Go("article winter");
        bed.Grid.Select(Marked(bed, "changed here"));
        await Read(bed);
        Changesets(bed).Leave();
        await Shown(bed);
        await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "an entry");
        Assert.Equal("article winter", bed.Line.Text.Trim());
        Assert.Equal((0, Selected(bed)), (bed.Grid.Selected, bed.Drawer.Current!.Id));
    });

    [Fact]
    public Task Marks_say_what_the_changeset_has_and_what_is_only_a_shared_draft() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        Assert.Null(bed.Grid.Mark);
        await Use(bed, First);
        await bed.Go("article ");
        bed.Grid.Select(Marked(bed, "changed here"));
        await Read(bed);
        Assert.EndsWith(" this winter", bed.Drawer.Pane!.Detail!.Title, StringComparison.Ordinal);
        Assert.Contains("changed here", bed.Texts(bed.Drawer), StringComparison.Ordinal);
        Assert.Contains("changed here", bed.Grid.Describe(), StringComparison.Ordinal);
        Assert.DoesNotContain("shared draft", bed.Texts(bed.Drawer), StringComparison.Ordinal);

        bed.Grid.Select(Marked(bed, "shared draft"));
        // It is said before the host has answered, while the grid's cells are shown.
        Assert.Contains("These are the values of the shared draft.", bed.Texts(bed.Drawer), StringComparison.Ordinal);
        await bed.Until(() => bed.Drawer.Pane?.Detail is { FromSharedDraft: true }, "the shared draft");
        Assert.Contains("These are the values of the shared draft.", bed.Texts(bed.Drawer), StringComparison.Ordinal);

        bed.Grid.Select(Marked(bed, "unpublished here"));
        await bed.Until(() => bed.Drawer.Pane?.Detail?.Id == Selected(bed), "the entry");
        Assert.Contains("Publishing the changeset unpublishes this entry.", bed.Texts(bed.Drawer), StringComparison.Ordinal);
    });

    [Fact]
    public Task A_late_answer_of_another_changeset_type_or_language_isnt_shown() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        bed.Pace.Hold.UnionWith(["table:article@0", "changeset:" + First]);
        Changesets(bed).Use(Demo(bed).Get(First) with { Entries = null });
        await bed.Until(() => bed.Pace.Held == 2, "both questions");
        Assert.StartsWith("Reading article as Winter opening hours has them", Line(bed), StringComparison.Ordinal);
        await Use(bed, Third);
        var table = bed.Place.Table;
        bed.Pace.Release();
        await bed.Settle(8);
        Assert.Same(table, bed.Place.Table);
        Assert.Equal(Third, Changesets(bed).Current!.Id);
        Assert.Contains($"as {Changesets(bed).CurrentName} has them", Line(bed), StringComparison.Ordinal);

        // The type changes while the first changeset is read, and then the changeset is left.
        Changesets(bed).Use(Demo(bed).Get(First));
        await bed.Until(() => bed.Pace.Held > 0, "the question");
        bed.Place.Go("author");
        await bed.Until(() => bed.Place.Table?.Type.Key == "author", "authors");
        Changesets(bed).Leave();
        await Shown(bed);
        bed.Pace.Release();
        await bed.Settle(8);
        Assert.Equal("author", bed.Place.Table!.Type.Key);
        Assert.Null(Changesets(bed).Current);
        Assert.DoesNotContain("has them", Line(bed), StringComparison.Ordinal);

        // Another environment.
        Changesets(bed).Use(Demo(bed).Get(First));
        await bed.Until(() => bed.Pace.Held > 0, "the question");
        bed.Window.Open(new("production", DemoEnvironments.Production, "example", true));
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "production" && bed.Place.Table is not null && !bed.Place.Busy, "production");
        bed.Pace.Release();
        await bed.Settle(8);
        Assert.Null(Changesets(bed).Current);
        Assert.Null(Changesets(bed).Told);
        Assert.Null(bed.Grid.Mark);
    }, pace: new());

    [Fact]
    public Task A_late_entry_of_another_changeset_isnt_shown() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        await Use(bed, First);
        bed.Grid.Select(Marked(bed, "changed here"));
        var id = Selected(bed);
        bed.Pace.Hold.Add($"entry:{id}@0");
        await bed.Press(PhysicalKey.Space);
        await bed.Until(() => bed.Pace.Held == 1, "the question");
        Changesets(bed).Leave();
        await Shown(bed);
        await bed.Until(() => bed.Drawer.Pane?.Detail?.Id == id, "the entry");
        var title = bed.Drawer.Pane!.Detail!.Title;
        bed.Pace.Release();
        await bed.Settle(8);
        Assert.DoesNotContain("this winter", title, StringComparison.Ordinal);
        Assert.Equal(title, bed.Drawer.Pane!.Detail!.Title);
        // Nor is it kept for the next time.
        Assert.Equal(title, bed.Place.Known(id)!.Title);
    });

    [Theory, InlineData("published", "has been published"), InlineData("abandoned", "has been closed"), InlineData(null, "is no longer there")]
    public Task One_that_ends_is_said_and_the_place_stays(string? state, string said) => TestApp.Run(async bed =>
    {
        await Ready(bed);
        await Use(bed, First);
        await bed.Go("article words>300");
        bed.Grid.Select(500);
        await bed.Settle();
        var (before, top) = ((Selected(bed), bed.Line.Text), bed.Grid.ScrollY);
        Assert.True(bed.Grid.InSight);
        var refreshed = bed.Pace.Count("refresh");
        Demo(bed).Since[First] = state;
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => Changesets(bed).Current is null && !bed.Place.Busy && bed.Place.Table is not null, "the end");
        Assert.Equal($"Winter opening hours {said}, so content is shown without a changeset again.", Changesets(bed).Told);
        Assert.Contains(said, bed.Texts(bed.Window), StringComparison.Ordinal);
        Assert.Equal(before, (Selected(bed), bed.Line.Text));
        // The message takes room above the list, whose last row is the selected one. It moves up by that much, and no further.
        Assert.True(bed.Grid.InSight);
        Assert.InRange(bed.Grid.ScrollY - top, 1, 2 * bed.Grid.RowHeight);
        Assert.NotNull(bed.Find("Changeset: none"));
        // It stays until the person closes it.
        await bed.Rest(200);
        Assert.NotNull(Changesets(bed).Told);
        await bed.Click(bed.Button("Close the message"));
        Assert.DoesNotContain(said, bed.Texts(bed.Window), StringComparison.Ordinal);
    });

    /// <summary>What it published is in content now, so the list from before is read again.</summary>
    [Fact]
    public Task The_list_from_before_is_refreshed_after_it_ended_but_not_after_it_was_left() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        await Use(bed, First);
        Changesets(bed).Leave();
        await Shown(bed);
        Assert.Equal(0, bed.Pace.Count("refresh"));
        await Use(bed, First);
        Demo(bed).Since[First] = "published";
        Changesets(bed).Check(TimeSpan.Zero);
        await bed.Until(() => Changesets(bed).Current is null && !bed.Place.Busy && bed.Pace.Count("refresh") == 1, "the refresh");
    });

    [Fact]
    public Task One_that_is_gone_is_noticed_when_an_entry_or_a_type_is_read() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        foreach (var read in (Func<Task>[])[() => bed.Press(PhysicalKey.Space), () => { bed.Place.Go("author"); return Task.CompletedTask; }])
        {
            Demo(bed).Since.Clear();
            await Use(bed, First);
            Demo(bed).Since[First] = null;
            await read();
            await bed.Until(() => Changesets(bed).Current is null && !bed.Place.Busy && bed.Place.Table is not null, "the end");
            Assert.Contains("is no longer there", Changesets(bed).Told, StringComparison.Ordinal);
        }
        Assert.Equal("author", bed.Place.Table!.Type.Key);
    });

    /// <summary>The state is read again when the window gets the focus, but not each time, and never by a clock.</summary>
    [Fact]
    public Task Its_state_isnt_asked_for_all_the_time() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        await Use(bed, First);
        var asked = bed.Pace.Count("changeset");
        Assert.Equal(1, asked);
        for (var i = 0; i < 5; i++) { Changesets(bed).Check(Aronia.DevTools.Changesets.Fresh); }
        await bed.Rest(300);
        Assert.Equal(asked, bed.Pace.Count("changeset"));
        Changesets(bed).Check(TimeSpan.Zero);
        Changesets(bed).Check(TimeSpan.Zero);
        await bed.Until(() => bed.Pace.Count("changeset") == asked + 1, "one question");
    });

    [Fact]
    public async Task The_last_one_is_remembered_and_only_suggested()
    {
        var settings = Settings.Load(null);
        await TestApp.Run(async bed =>
        {
            await Ready(bed);
            await Use(bed, Third);
        }, settings: settings);
        await TestApp.Run(async bed =>
        {
            await Ready(bed);
            Assert.Null(Changesets(bed).Current);
            Assert.Equal(0, bed.Pace.Count("changeset"));
            Assert.Equal(0, bed.Pace.Count("changesets"));
            await Open(bed);
            Assert.Equal([("used here last", Aronia.DevTools.Changesets.Name(DemoChangesets.TitleOf(2))), ("aronia cs use", Aronia.DevTools.Changesets.Name(DemoChangesets.TitleOf(7)))], Card(bed).Shown.Take(2).Select(c => (c.Note, c.Text)));
        }, settings: settings);
        // Another host has none of it.
        Assert.Null(settings.Host(DemoEnvironments.Production).Changeset);
    }

    [Fact]
    public Task Signing_in_again_goes_on_in_the_same_changeset() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        await Use(bed, First);
        bed.Window.SignedOut(new DevToolsException(Failure.NotSignedIn, "The sign-in ran out."));
        await bed.Settle();
        Assert.Null(Changesets(bed).Current);
        bed.Window.SignIn();
        await Ready(bed);
        await Shown(bed);
        Assert.Equal(First, Changesets(bed).Current!.Id);
        Assert.Contains("has them", Line(bed), StringComparison.Ordinal);
    });

    [Fact]
    public Task An_older_host_gets_a_sentence_and_no_control() => TestApp.Run(async bed =>
    {
        await bed.Until(() => bed.Window.State is Notice, "the question to sign in");
        bed.Window.SignIn();
        await bed.Ready();
        await bed.Settle(6);
        Assert.Null(bed.Find("Changeset: "));
        await bed.Press(PhysicalKey.E, Bed.Ctrl);
        await bed.Until(() => Changesets(bed).Told is not null, "the sentence");
        Assert.Contains("This host can't show content as a changeset has it. A newer version of Aronia can.", bed.Texts(bed.Window), StringComparison.Ordinal);
        Assert.False(bed.Window.Overlays.Open);
        Assert.Equal(0, bed.Pace.Count("changesets"));
    }, environment: DemoEnvironments.Partner);

    [Fact]
    public Task Equal_long_and_broken_titles_can_be_told_apart() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        await Open(bed);
        var shown = Card(bed).Shown;
        Assert.All(shown, c => Assert.DoesNotContain('\n', c.Text));
        Assert.All(shown, c => Assert.True(c.Text.Length <= 60, c.Text));
        var twins = shown.GroupBy(c => c.Text).Single(g => g.Count() == 2).ToList();
        Assert.NotEqual(twins[0].Detail!.Split(',')[0], twins[1].Detail!.Split(',')[0]);
        Assert.StartsWith("id …", twins[0].Detail, StringComparison.Ordinal);
        // The part that is cut off is found too.
        await bed.Type("article by article");
        Assert.EndsWith("…", Card(bed).Shown.Single().Text, StringComparison.Ordinal);
        await bed.Press(PhysicalKey.Escape);
        await Use(bed, DemoChangesets.IdOf(8));
        Assert.Contains(bed.Window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Front page for the holidays and the first w…" || t.Text?.StartsWith("Front page for the holidays and", StringComparison.Ordinal) == true);
    });

    [Fact]
    public Task A_list_that_cant_be_read_says_so_and_can_be_tried_again() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        bed.Pace.Throw["changesets"] = new DevToolsException(Failure.Unreachable, "No answer from the host.");
        await bed.Press(PhysicalKey.E, Bed.Ctrl);
        await bed.Until(() => Card(bed).Shown.Count == 1, "the failure");
        Assert.Contains("The changesets couldn't be read: No answer from the host.", bed.Texts(bed.Window.Overlays), StringComparison.Ordinal);
        bed.Pace.Throw.Clear();
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Card(bed).Shown.Count > 5, "the changesets");
        Assert.DoesNotContain("couldn't", bed.Texts(bed.Window.Overlays), StringComparison.Ordinal);
    });

    [Fact]
    public Task When_its_entries_cant_be_read_the_line_says_that_none_is_marked() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        bed.Pace.Throw["changeset"] = new DevToolsException(Failure.Unreachable, "No answer from the host.");
        Changesets(bed).Use(Demo(bed).List().Items[0]);
        await bed.Until(() => bed.Place.Table is not null && !bed.Place.Busy && Changesets(bed).Unmarked, "the failure");
        Assert.Contains("its own entries aren't marked", Line(bed), StringComparison.Ordinal);
        bed.Pace.Throw.Clear();
        await bed.Press(PhysicalKey.F5);
        await Shown(bed);
        Assert.DoesNotContain("marked", Line(bed), StringComparison.Ordinal);
    });

    [Fact]
    public Task An_entry_in_the_list_of_changesets_opens_as_that_changeset_has_it() => TestApp.Run(async bed =>
    {
        await Ready(bed);
        var (type, row) = DemoListings.Changed(0, 0);
        var id = Demo(bed).View(First).Parts.Keys.First();
        bed.Window.Follow(new EntryTarget(new EntryRef(id, type, null), "en", First.ToString()), null);
        await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the entry");
        Assert.EndsWith(" this winter", bed.Drawer.Pane!.Detail!.Title, StringComparison.Ordinal);
        Assert.Contains("as the changeset has it", bed.Drawer.Heading, StringComparison.Ordinal);
        Assert.Null(Changesets(bed).Current);
    });

    [Theory, InlineData(760), InlineData(1280)]
    public Task The_top_bar_has_room_for_it(int width) => TestApp.Run(async bed =>
    {
        await Ready(bed);
        await Use(bed, DemoChangesets.IdOf(9));
        var names = new[] { "Environment", "Changeset", "Leave the changeset", "Run a command", "Keyboard shortcuts" };
        var at = names.Select(n => bed.Button(n)).Select(t => (From: t.TranslatePoint(default, bed.Window)!.Value.X, t.Bounds.Width)).ToList();
        for (var i = 1; i < at.Count; i++) { Assert.True(at[i - 1].From + at[i - 1].Width <= at[i].From, $"{names[i - 1]} covers {names[i]}"); }
        Assert.True(at[^1].From + at[^1].Width <= width);
        var place = bed.Find("Places: ") ?? bed.Button("Content");
        Assert.True(place.TranslatePoint(default, bed.Window)!.Value.X >= at[2].From + at[2].Width);
        Assert.True(place.TranslatePoint(new(place.Bounds.Width, 0), bed.Window)!.Value.X <= at[3].From, "The places have no room");
    }, size: (width, 700));
}
