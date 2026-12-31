using System.Diagnostics;
using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Automation;
using Avalonia.Headless;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>The pages in Content's sidebar.</summary>
public class PageChecks
{
    private static Settings Remembering(Uri? host = null) { var s = Settings.Load(null); s.Host(host ?? DemoEnvironments.Local).Pages = true; return s; }
    private static string Said(Bed bed) => AutomationProperties.GetName(bed.Place.Pages.Surface)!;
    private static IReadOnlyList<string> Rows(Bed bed) => bed.Place.Pages.Rows;
    private static int Asked(Bed bed, string about) => bed.Pace.Asked.Count(a => a == "pages:" + about);

    private static async Task Read(Bed bed) { await bed.Ready(); await bed.Until(() => !bed.Place.Pages.Reading, "the pages"); }

    /// <summary>Goes to the tree and opens the first site.</summary>
    private static async Task OpenMain(Bed bed)
    {
        await Read(bed);
        await bed.Press(PhysicalKey.P, Bed.Ctrl | Bed.Shift);
        await bed.Press(PhysicalKey.ArrowRight);
        await bed.Until(() => Rows(bed).Count > 2 && !bed.Place.Pages.Reading, "the first branch");
    }

    /// <summary>Pages with made-up ids that hold their level and place, so that a check can ask for any tree.</summary>
    private static PageNode Node(int level, int at, bool kids, string status = "published") => new(new Guid(level + 1, 0, 0, BitConverter.GetBytes((long)at)), $"Page {level}.{at}", "article", status, kids);

    [Fact]
    public Task The_tab_is_remembered_for_each_host_and_reads_only_when_it_is_shown() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        Assert.True(bed.Place.Types.IsEffectivelyVisible);
        await bed.Click(bed.Button("Pages"));
        Assert.True(bed.Place.Pages.IsEffectivelyVisible);
        Assert.False(bed.Place.Types.IsEffectivelyVisible);
        Assert.True(bed.Window.Settings.Host(DemoEnvironments.Local).Pages);
        Assert.False(bed.Window.Settings.Host(DemoEnvironments.Production).Pages);
        // The sites are known, and their pages aren't asked for before one is opened.
        Assert.Equal(["Main, site, closed", "Docs, site, closed"], Rows(bed));
        Assert.Equal(0, bed.Pace.Count("pages"));
        await bed.Press(PhysicalKey.ArrowLeft);
        await bed.Click(bed.Button("Types"));
        Assert.False(bed.Window.Settings.Host(DemoEnvironments.Local).Pages);
    });

    [Fact]
    public Task What_was_remembered_is_shown_at_the_start() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        Assert.True(bed.Place.Pages.IsEffectivelyVisible);
    }, settings: Remembering());

    [Fact]
    public Task The_keys_of_a_tree() => TestApp.Run(async bed =>
    {
        await OpenMain(bed);
        Assert.Equal("Main, site, open, level 1, 1 of 2", Said(bed));
        Assert.Equal(1, Asked(bed, "main"));
        await bed.Press(PhysicalKey.ArrowRight);
        Assert.Equal(1, bed.Place.Pages.At);
        Assert.Contains(", level 2, 1 of 200 so far", Said(bed), StringComparison.Ordinal);
        await bed.Press(PhysicalKey.ArrowRight);
        await bed.Until(() => Said(bed).Contains(", open", StringComparison.Ordinal) && !bed.Place.Pages.Reading, "its own branch");
        await bed.Press(PhysicalKey.ArrowRight);
        Assert.Contains(", level 3, 1 of 5", Said(bed), StringComparison.Ordinal);
        await bed.Press(PhysicalKey.ArrowDown);
        Assert.Equal(3, bed.Place.Pages.At);
        await bed.Press(PhysicalKey.ArrowUp, times: 2);
        Assert.Equal(1, bed.Place.Pages.At);
        await bed.Press(PhysicalKey.ArrowDown);
        // Left goes to the page above, then closes it, and then goes to the site.
        await bed.Press(PhysicalKey.ArrowLeft);
        Assert.Equal(1, bed.Place.Pages.At);
        var open = Rows(bed).Count;
        await bed.Press(PhysicalKey.ArrowLeft);
        Assert.Equal(open - 5, Rows(bed).Count);
        await bed.Press(PhysicalKey.ArrowLeft);
        Assert.Equal(0, bed.Place.Pages.At);
        await bed.Press(PhysicalKey.End);
        Assert.StartsWith("Docs, site", Said(bed), StringComparison.Ordinal);
        await bed.Press(PhysicalKey.Home);
        Assert.StartsWith("Main, site", Said(bed), StringComparison.Ordinal);
        await bed.Press(PhysicalKey.Escape);
        Assert.True(bed.Grid.IsFocused);
    });

    [Fact]
    public Task A_row_reads_more_and_the_keyboard_goes_on_with_the_new_ones() => TestApp.Run(async bed =>
    {
        await OpenMain(bed);
        Assert.Equal("Read more, 200 so far", Rows(bed)[201]);
        await bed.Press(PhysicalKey.End);
        await bed.Press(PhysicalKey.ArrowUp);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Rows(bed).Count == 232 && !bed.Place.Pages.Reading, "the rest");
        Assert.Equal(201, bed.Place.Pages.At);
        Assert.Contains(", 201 of 230", Said(bed), StringComparison.Ordinal);
        Assert.Equal(2, Asked(bed, "main"));
    });

    [Fact]
    public Task A_page_opens_in_the_drawer_and_is_marked() => TestApp.Run(async bed =>
    {
        await OpenMain(bed);
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        var title = Rows(bed)[2].Split(',')[0];
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Drawer.Pane?.Detail?.Title == title, "the page");
        Assert.True(bed.Place.Pages.Surface.IsFocused);
        Assert.EndsWith(", in the drawer", Said(bed), StringComparison.Ordinal);
        Assert.Contains("opened from the pages", bed.Texts(bed.Drawer));
        // Once more goes into it.
        await bed.Press(PhysicalKey.Enter);
        Assert.True(bed.Drawer.IsKeyboardFocusWithin);

        // A click on another title opens that one, and a click on an arrow only its branch.
        var pages = bed.Place.Pages;
        var (first, arrow) = (pages.MiddleOf(1), pages.ArrowOf(1));
        await bed.Click(pages.Surface, arrow.X, arrow.Y);
        await bed.Until(() => Rows(bed)[1].EndsWith("open", StringComparison.Ordinal) && !pages.Reading, "the branch");
        Assert.Equal(title, bed.Drawer.Pane!.Detail!.Title);
        await bed.Click(pages.Surface, first.X, first.Y);
        await bed.Until(() => bed.Drawer.Pane?.Detail?.Title == Rows(bed)[1].Split(',')[0], "the other page");
        await bed.Press(PhysicalKey.Escape);
        await bed.Press(PhysicalKey.Escape);
        Assert.False(bed.Place.DrawerOpen);
        await bed.Press(PhysicalKey.P, Bed.Ctrl | Bed.Shift);
        Assert.DoesNotContain("in the drawer", Said(bed));
    });

    [Fact]
    public Task A_branch_that_failed_says_so_in_its_own_row_and_can_be_tried_again()
    {
        var pace = new HeldPace { Throw = { ["pages:main"] = new DevToolsException(Failure.Unreachable, "No answer from localhost.") } };
        return TestApp.Run(async bed =>
        {
            await Read(bed);
            await bed.Press(PhysicalKey.P, Bed.Ctrl | Bed.Shift);
            await bed.Press(PhysicalKey.ArrowRight);
            await bed.Until(() => Rows(bed).Count == 3, "the failure");
            Assert.Equal(["Main, site, open", "No answer from localhost. Try again", "Docs, site, closed"], Rows(bed));
            pace.Throw.Clear();
            await bed.Press(PhysicalKey.ArrowRight);
            await bed.Press(PhysicalKey.Enter);
            await bed.Until(() => Rows(bed).Count > 200, "the pages");
            // An old branch is kept when it can't be read again.
            pace.Throw["pages:main"] = new DevToolsException(Failure.Unreachable, "No answer from localhost.");
            await bed.Press(PhysicalKey.F5);
            await bed.Until(() => Rows(bed).Any(r => r.StartsWith("Not read again, so these are from before.", StringComparison.Ordinal)), "the word that they are old");
            Assert.True(Rows(bed).Count > 200);
        }, pace, settings: Remembering());
    }

    [Fact]
    public Task A_site_without_pages_and_a_host_without_the_tree_say_so() => TestApp.Run(async bed =>
    {
        await Read(bed);
        var pages = bed.Place.Pages;
        pages.Enter([new("empty", "Empty")], (site, _, _, _, _) => Task.FromResult(new PageBranch([], null)));
        await bed.Until(() => !pages.Reading, "the answer");
        // The only site is open from the start.
        Assert.Equal(["Empty, site, open", "This site has no pages"], pages.Rows);
        pages.Enter([new("main", "Main")], (_, _, _, _, _) => throw new DevToolsException(Failure.NotFound, "This host can't show a page tree.", "A newer version of Aronia can."));
        await bed.Until(() => !pages.Reading, "the answer");
        Assert.Equal("This host can't show a page tree. A newer version of Aronia can. Try again", pages.Rows[1]);
        pages.Enter([], (_, _, _, _, _) => throw new InvalidOperationException());
        Assert.Empty(pages.Rows);
        Assert.Equal("This host has no sites", Said(bed));
    }, settings: Remembering());

    [Fact]
    public Task Another_changeset_shows_its_own_pages_and_late_answers_are_dropped()
    {
        var pace = new HeldPace();
        return TestApp.Run(async bed =>
        {
            await OpenMain(bed);
            await bed.Press(PhysicalKey.ArrowDown);
            await bed.Press(PhysicalKey.ArrowRight);
            await bed.Until(() => !bed.Place.Pages.Reading && Rows(bed)[1].EndsWith("open", StringComparison.Ordinal), "the second branch");
            var (first, before) = (Rows(bed)[1], Rows(bed).Count);
            await bed.Until(() => bed.Window.Changesets.Can, "whether it can be done");
            var demo = ((DemoWorkspace)bed.Window.Workspace!).Changesets;
            pace.Hold.Add("pages:main");
            await bed.Press(PhysicalKey.F5);
            await bed.Until(() => pace.Held > 0, "the refresh");
            // The answer of the view before comes only after the switch.
            bed.Window.Changesets.Use(demo.List().Items.Single(c => c.Id == DemoChangesets.IdOf(0)));
            await bed.Until(() => pace.Held > 1, "the pages through it");
            Assert.Equal(["Main, site, open", "Reading", "Docs, site, closed"], Rows(bed));
            pace.Hold.Clear();
            pace.Release();
            await bed.Until(() => !bed.Place.Pages.Reading && Rows(bed).Count > 3, "the pages through it");
            Assert.StartsWith("New page in the changeset", Rows(bed)[1], StringComparison.Ordinal);
            // What was open is open again, and the keyboard is where it was.
            Assert.Equal((first, 2, before), (Rows(bed)[2], bed.Place.Pages.At, Rows(bed).Count));
            bed.Window.Run("Leave the changeset");
            await bed.Until(() => !bed.Place.Pages.Reading && Rows(bed).Count > 3 && Rows(bed)[1] == first, "the pages without it");
        }, pace);
    }

    [Fact]
    public Task What_is_open_stays_open_after_a_refresh_where_it_still_exists() => TestApp.Run(async bed =>
    {
        await Read(bed);
        var pages = bed.Place.Pages;
        var gone = false;
        List<string?> asked = [];
        pages.Enter([new("main", "Main")], (_, parent, after, _, _) =>
        {
            lock (asked) { asked.Add(after); }
            if (parent is not null) { return Task.FromResult(new PageBranch([Node(1, 0, false), Node(1, 1, false)], null)); }
            var from = after is null ? 0 : int.Parse(after);
            var all = Enumerable.Range(0, 450).Where(i => !gone || i != 1).Select(i => Node(0, i, i < 3)).ToList();
            return Task.FromResult(new PageBranch([.. all.Skip(from).Take(200)], from + 200 < all.Count ? $"{from + 200}" : null));
        });
        await bed.Until(() => !pages.Reading, "the first pages");
        pages.Surface.Focus();
        await bed.Press(PhysicalKey.End);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => !pages.Reading && pages.Rows.Count == 402, "more pages");
        await bed.Press(PhysicalKey.Home);
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        await bed.Press(PhysicalKey.ArrowRight);
        await bed.Until(() => !pages.Reading, "the one that goes away");
        await bed.Press(PhysicalKey.ArrowDown, times: 3);
        await bed.Press(PhysicalKey.ArrowRight);
        await bed.Until(() => !pages.Reading, "the one that stays");
        Assert.Equal("Page 0.2, article, open", pages.Rows[pages.At]);
        Assert.Equal(406, pages.Rows.Count);

        gone = true;
        lock (asked) { asked.Clear(); }
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => !pages.Reading, "the refresh");
        // As far as it was read, and no further.
        Assert.Equal(404, pages.Rows.Count);
        Assert.Equal("Page 0.2, article, open", pages.Rows[pages.At]);
        lock (asked) { Assert.Equal([null, null, null, "200"], asked.Order()); }
    }, settings: Remembering());

    [Fact]
    public Task A_save_changes_the_row_without_asking_again() => TestApp.Run(async bed =>
    {
        await OpenMain(bed);
        var count = bed.Pace.Count("pages");
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the page");
        bed.Place.Pages.Learn(bed.Drawer.Pane!.Detail! with { Title = "Another title", Status = "changed" });
        Assert.Equal("Another title, article, changed", Rows(bed)[2]);
        bed.Place.Pages.Learn(bed.Drawer.Pane!.Detail! with { Title = "En annen tittel", Locale = "nb" });
        Assert.Equal("Another title, article, changed", Rows(bed)[2]);
        Assert.Equal(count, bed.Pace.Count("pages"));
    });

    [Fact]
    public Task A_sign_in_that_ran_out_asks_the_person()
    {
        var pace = new HeldPace { Throw = { ["pages:main"] = new DevToolsException(Failure.NotSignedIn, "The sign-in has ended.") } };
        return TestApp.Run(async bed =>
        {
            await Read(bed);
            await bed.Press(PhysicalKey.P, Bed.Ctrl | Bed.Shift);
            await bed.Press(PhysicalKey.ArrowRight);
            await bed.Until(() => (bed.Window.State as Notice)?.Heading == "You are not signed in to local", "the question");
        }, pace, settings: Remembering());
    }

    [Fact]
    public Task Five_thousand_pages_and_twenty_levels_stay_quick() => TestApp.Run(async bed =>
    {
        await Read(bed);
        var pages = bed.Place.Pages;
        var ui = Environment.CurrentManagedThreadId;
        var onUi = 0;
        pages.Enter([new("main", "Main")], (_, parent, after, _, _) =>
        {
            if (Environment.CurrentManagedThreadId == ui) { onUi++; }
            var level = parent is { } p ? BitConverter.ToInt32(p.ToByteArray(), 0) : 0;
            if (level > 0) { return Task.FromResult(new PageBranch([Node(level, 0, level < 19)], null)); }
            var from = after is null ? 0 : int.Parse(after);
            return Task.FromResult(new PageBranch([.. Enumerable.Range(from, 200).Select(i => Node(0, i, i == 0, i % 3 == 0 ? "changed" : "published"))], from + 200 < 5000 ? $"{from + 200}" : null));
        });
        await bed.Until(() => !pages.Reading, "the first pages");
        pages.Surface.Focus();
        while (pages.Rows[^1].StartsWith("Read more", StringComparison.Ordinal))
        {
            await bed.Press(PhysicalKey.End);
            await bed.Press(PhysicalKey.Enter);
            await bed.Until(() => !pages.Reading, "more pages");
        }
        Assert.Equal(5001, pages.Rows.Count);
        await bed.Press(PhysicalKey.Home);
        for (var level = 0; level < 20; level++)
        {
            await bed.Press(PhysicalKey.ArrowRight);
            await bed.Until(() => !pages.Reading, $"level {level}");
            if (pages.Rows[pages.At].EndsWith("open", StringComparison.Ordinal)) { await bed.Press(PhysicalKey.ArrowRight); }
        }
        Assert.Equal("Page 19.0, article, level 21, 1 of 1", Said(bed));
        Assert.Equal(5020, pages.Rows.Count);
        // One control for all of them, and texts only for what was in sight.
        Assert.Equal(2, pages.Children.Count);
        Assert.Empty(Avalonia.VisualTree.VisualExtensions.GetVisualChildren(pages.Surface));
        await bed.Press(PhysicalKey.PageDown, times: 40);
        Assert.InRange(pages.Kept, 1, 300);
        Assert.Equal(0, onUi);
        // A step costs what it does in a short tree. The window draws a frame for each, which is most of it.
        var many = Steps(PhysicalKey.ArrowDown);
        pages.Enter([new("main", "Main")], (_, _, _, _, _) => Task.FromResult(new PageBranch([.. Enumerable.Range(0, 150).Select(i => Node(0, i, false, i % 3 == 0 ? "changed" : "published"))], null)));
        await bed.Until(() => !pages.Reading, "the short tree");
        Steps(PhysicalKey.ArrowDown);
        var few = Steps(PhysicalKey.ArrowUp);
        Assert.True(many < few * 2 + 100, $"100 steps took {many} ms, and {few} ms in a short tree");
        long Steps(PhysicalKey key) { var watch = Stopwatch.StartNew(); for (var i = 0; i < 100; i++) { bed.Window.KeyPressQwerty(key, RawInputModifiers.None); } return watch.ElapsedMilliseconds; }
    }, settings: Remembering());
}
