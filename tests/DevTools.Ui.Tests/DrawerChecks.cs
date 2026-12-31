using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;

namespace Aronia.DevTools.Checks;

public class DrawerChecks
{
    private static Task Read(Bed bed) => bed.Until(() => bed.Drawer.Pane?.Detail is not null, "the entry");

    [Fact]
    public Task Space_and_Enter_open_it_and_Escape_goes_back_out() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.Space);
        Assert.True(bed.Place.DrawerOpen);
        Assert.True(bed.Grid.IsFocused);
        await Read(bed);
        await bed.Press(PhysicalKey.Space);
        Assert.False(bed.Place.DrawerOpen);
        await bed.Press(PhysicalKey.Enter);
        await Read(bed);
        await bed.Press(PhysicalKey.Enter);
        Assert.True(bed.Drawer.IsKeyboardFocusWithin);
        await bed.Press(PhysicalKey.Escape);
        Assert.True(bed.Grid.IsFocused);
        await bed.Press(PhysicalKey.Escape);
        Assert.False(bed.Place.DrawerOpen);
    });

    /// <summary>Both panes make their rows again while the pointer rests on one with a tip.</summary>
    [Theory, InlineData("plantRecord"), InlineData("Changesets")]
    public Task A_tip_shows_and_goes_with_its_control(string where) => TestApp.Run(async bed =>
    {
        var content = where == "plantRecord";
        await bed.Ready();
        if (content) { await bed.Go(where + " "); await bed.Press(PhysicalKey.Space); } else { await bed.Open(where); await bed.Press(PhysicalKey.ArrowDown); }
        IEnumerable<Control> Rows() => content ? bed.Drawer.Pane!.Rows : bed.Sheet.Shown;
        Task Shown() => content ? Read(bed) : bed.Record();
        string? Tip() => bed.Window.GetVisualDescendants().OfType<ToolTip>().SingleOrDefault()?.Content as string;
        Control Tipped() => Rows().SelectMany(r => r.GetVisualDescendants()).OfType<TextBlock>().First(t => ToolTip.GetTip(t) is not null);
        await Shown();
        Tipped().BringIntoView();
        await bed.Settle();

        // It waits to show, and its control goes.
        var first = Tipped();
        await bed.Hover(first);
        Assert.True(first.IsPointerOver);
        Assert.Null(Tip());
        await bed.Press(PhysicalKey.ArrowDown);
        await Shown();
        Assert.False(first.IsAttachedToVisualTree());
        await bed.Rest(ToolTip.GetShowDelay(first) + 200);
        Assert.False(ToolTip.GetIsOpen(first));

        // It shows, and its control goes.
        Tipped().BringIntoView();
        await bed.Settle();
        var second = Tipped();
        bed.Window.MouseMove(new(700, 10));
        await bed.Hover(second);
        await bed.Until(() => Tip() is not null, "the tip");
        Assert.Equal(ToolTip.GetTip(second), Tip());
        await bed.Press(PhysicalKey.ArrowDown);
        await Shown();
        Assert.False(second.IsAttachedToVisualTree());
        Assert.NotEqual(ToolTip.GetTip(second), Tip() ?? "");
    });

    [Fact]
    public Task Moving_fast_asks_only_for_where_it_ends() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        var before = bed.Pace.Count("entry");
        for (var i = 0; i < 12; i++) { bed.Window.Focus(); bed.Grid.Focus(); await bed.Press(PhysicalKey.ArrowDown); }
        await Read(bed);
        Assert.InRange(bed.Pace.Count("entry") - before, 1, 3);
        Assert.Equal(bed.Place.Table!.Id(bed.Grid.SelectedEntry), bed.Drawer.Pane!.Detail!.Id);
    });

    [Fact]
    public Task A_late_answer_for_another_row_is_never_shown() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        var t = bed.Place.Table!;
        Guid At(int v) => t.Id(bed.Grid.EntryAt(v));
        var (first, second) = (At(0), At(1));
        foreach (var what in (string[])["entry", "references", "history"]) { bed.Pace.Hold.Add($"{what}:{first}"); }
        await bed.Press(PhysicalKey.Space);
        await bed.Until(() => bed.Pace.Held == 1, "the first entry to be asked for");
        // The grid's own values show at once, under the right title.
        Assert.Contains(t.Title(bed.Grid.EntryAt(0)), bed.Texts(bed.Drawer.Pane!));
        await bed.Press(PhysicalKey.ArrowDown);
        await Read(bed);
        Assert.Equal(second, bed.Drawer.Pane!.Detail!.Id);
        bed.Pace.Release();
        await Task.Delay(30);
        await bed.Settle();
        Assert.Equal(second, bed.Drawer.Pane!.Detail!.Id);
        Assert.Contains(second.ToString(), bed.Drawer.Pane.Json.Text);
    });

    [Fact]
    public Task Late_references_and_history_are_dropped_too() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("author");
        var first = bed.Place.Table!.Id(bed.Grid.EntryAt(0));
        bed.Pace.Hold.Add($"references:{first}");
        bed.Pace.Hold.Add($"history:{first}");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await bed.Until(() => bed.Pace.Held == 2, "both to be asked for");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Until(() => bed.Drawer.Pane!.HistoryList.Children.Count > 1 && bed.Drawer.Pane.ReferenceList.Children.Count > 1, "the second author's");
        var shown = bed.Texts(bed.Drawer.Pane!);
        bed.Pace.Release();
        await Task.Delay(30);
        await bed.Settle();
        Assert.Equal(shown, bed.Texts(bed.Drawer.Pane!));
    });

    [Fact]
    public Task Following_extends_the_trail_and_leaves_the_grid_alone() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("article has:author has:tags status:published");
        var (query, row) = (bed.Line.Text, bed.Grid.SelectedEntry);
        await bed.Press(PhysicalKey.Escape);
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        var author = bed.Place.Table!.Columns.First(c => c.Key == "author").Refs(row)[0];
        await bed.Click(bed.Button($"Follow to {author.Title}"));
        await Read(bed);
        Assert.Equal(author.Id, bed.Drawer.Pane!.Detail!.Id);
        Assert.Equal(2, bed.Drawer.Trail.Count);
        Assert.Equal((query, row), (bed.Line.Text, bed.Grid.SelectedEntry));
        // There is room for both, side by side.
        Assert.Equal(2, bed.Drawer.Beside);

        await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
        await bed.Until(() => bed.Drawer.Pane!.ReferenceList.Children.Count > 1, "the references");
        // The first stop shows them all in the grid, and the next one is the first of them.
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Drawer.Trail.Count == 3, "the third step");
        await bed.Press(PhysicalKey.ArrowLeft, Bed.Alt, 2);
        Assert.Equal(0, bed.Drawer.At);
        await bed.Press(PhysicalKey.ArrowRight, Bed.Alt);
        Assert.Equal((1, 3), (bed.Drawer.At, bed.Drawer.Trail.Count));

        // A new selection starts over.
        bed.Grid.Select(bed.Grid.Selected + 1);
        await Read(bed);
        Assert.Single(bed.Drawer.Trail);
    });

    [Fact]
    public Task Each_pane_has_a_tab_of_its_own() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("article has:author status:published");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        var author = bed.Place.Table!.Columns.First(c => c.Key == "author").Refs(bed.Grid.SelectedEntry)[0];
        Tap Head(EntryPane pane, string name) => pane.GetVisualDescendants().OfType<Tap>().Single(t => Avalonia.Automation.AutomationProperties.GetName(t) == name);
        await bed.Click(bed.Button($"Follow to {author.Title}"));
        await Read(bed);
        var (left, right) = (bed.Drawer.Root!, bed.Drawer.Pane!);
        Assert.Equal(2, bed.Drawer.Beside);

        // A click in one leaves the other.
        await bed.Click(Head(left, "JSON"));
        Assert.Equal((Tab.Json, Tab.Fields), (left.Tab, right.Tab));
        Assert.True(left.Json.IsAttachedToVisualTree());
        Assert.False(right.Json.IsAttachedToVisualTree());
        await bed.Click(Head(right, "History"));
        Assert.Equal((Tab.Json, Tab.History), (left.Tab, right.Tab));

        // The keys are for the pane with the focus.
        await bed.Click(Head(left, "JSON"));
        await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
        Assert.Equal((Tab.References, Tab.History), (left.Tab, right.Tab));
        Assert.True(left.IsKeyboardFocusWithin);

        // Along the trail and back each has the tab it had.
        await bed.Press(PhysicalKey.ArrowLeft, Bed.Alt);
        await bed.Press(PhysicalKey.ArrowRight, Bed.Alt);
        Assert.Equal((Tab.References, Tab.History), (left.Tab, right.Tab));

        // The first keeps its tab for the next entry, and what is followed starts on the fields.
        await bed.Click(Head(left, "Fields"));
        await bed.Click(Head(left, "JSON"));
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.ArrowDown);
        await Read(bed);
        Assert.Single(bed.Drawer.Trail);
        Assert.Equal(Tab.Json, bed.Drawer.Pane!.Tab);
        bed.Drawer.Follow(author);
        await Read(bed);
        Assert.Equal((Tab.Json, Tab.Fields), (bed.Drawer.Root!.Tab, bed.Drawer.Pane!.Tab));
    });

    private static Preview Shown(Bed bed) => bed.Drawer.Pane!.Previews.Single();

    [Theory, InlineData(false), InlineData(true)]
    public Task An_image_shows_its_preview(bool dark) => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("image");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        await bed.Until(() => Shown(bed).Picture is not null, "the preview");
        Control Drawn() => bed.Drawer.Pane!.GetVisualDescendants().OfType<Control>().Single(c => Avalonia.Automation.AutomationProperties.GetName(c) == "Preview of blob");
        // As wide as the file's own shape allows, whatever shape the small one has.
        Assert.Equal(1600 / 1067.0, Drawn().Bounds.Width / Drawn().Bounds.Height, 1);
        // What was read stays when the rows are made again, and is on the screen once.
        bed.Drawer.Pane!.Marked();
        await bed.Settle();
        Drawn();
        Assert.Equal(1, bed.Pace.Count("picture"));
        await bed.Shot($"image{(dark ? "-dark" : "")}", "drawer");
    }, settings: Look(dark));

    private static Settings Look(bool dark) { var s = Settings.Load(null); s.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light; return s; }

    [Fact]
    public Task Previews_are_asked_for_where_the_selection_rests_and_only_for_the_fields() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        // Narrow panes have tabs.
        bed.Window.Settings.DrawerRight = true;
        await bed.Go("image");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        await bed.Until(() => Shown(bed).Picture is not null, "the first preview");
        for (var i = 0; i < 12; i++) { await bed.Press(PhysicalKey.ArrowDown); }
        await Read(bed);
        await bed.Until(() => Shown(bed).Picture is not null, "the last preview");
        Assert.InRange(bed.Pace.Count("picture"), 2, 4);

        await bed.Press(PhysicalKey.Digit2, Bed.Ctrl);
        var before = bed.Pace.Count("picture");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.ArrowDown);
        await Read(bed);
        await bed.Rest(300);
        Assert.Equal(before, bed.Pace.Count("picture"));
        await bed.Press(PhysicalKey.Digit1, Bed.Ctrl);
        await bed.Until(() => Shown(bed).Picture is not null, "the preview of the fields");
    });

    [Fact]
    public Task Discarding_another_file_brings_the_preview() => TestApp.Run(async bed =>
    {
        await EditChecks.Open(bed, "image status:published");
        await EditChecks.Edit(bed, "blob");
        var pane = bed.Drawer.Pane!;
        pane.Editor!.Text.Text = $$"""{"sha256":"{{new string('a', 64)}}","name":"another.png"}""";
        await bed.Settle();
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.ArrowDown);
        await Read(bed);
        await bed.Press(PhysicalKey.ArrowUp);
        await Read(bed);
        await bed.Rest(200);
        // The host's file isn't what is written here.
        Assert.Empty(pane.Previews);
        await bed.Click(bed.Button("Discard blob"));
        await bed.Until(() => Shown(bed).Picture is not null, "the preview");
    });

    [Theory, InlineData(641, 10), InlineData(10, 8193)]
    public Task A_picture_that_isnt_small_is_never_drawn(int width, int height) => TestApp.Run(async _ =>
    {
        // A few bytes can hold a picture that takes all the memory there is.
        using var large = new SkiaSharp.SKBitmap(width, height);
        using var data = large.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var preview = new Preview(new(new('a', 64), "image/png", width, height));
        await preview.LoadAsync((_, _) => Task.FromResult(data.ToArray()), CancellationToken.None);
        Assert.Null(preview.Picture);
        Assert.Contains("larger than was asked for", preview.Problem);
    });

    [Fact]
    public Task Only_the_file_that_the_entry_has_now_keeps_a_preview() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        bed.Pace.Hold.Add("picture");
        await bed.Go("image");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the first to be asked for");
        var (pane, first) = (bed.Drawer.Pane!, Shown(bed));
        void Replace(char c) => pane.Learn(pane.Detail! with { Fields = [.. pane.Detail.Fields.Select(f => f.Key != "blob" ? f : f with { Raw = $$"""{"sha256":"{{new string(c, 64)}}"}""" })] });
        Replace('b');
        await bed.Until(() => bed.Pace.Held == 2, "the second to be asked for");
        var second = Shown(bed);
        Replace('c');
        await bed.Until(() => bed.Pace.Held == 3, "the third to be asked for");
        // The one that was replaced isn't asked for again.
        Assert.Equal(3, bed.Pace.Count("picture"));
        bed.Pace.Release();
        await bed.Until(() => Shown(bed).Picture is not null, "the preview");
        Assert.Null(first.Picture);
        Assert.Null(second.Picture);
    });

    [Fact]
    public Task An_entry_that_cant_be_read_again_leaves_no_preview_waiting() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        bed.Pace.Throw["picture"] = new DevToolsException(Failure.Refused, "This host renders no transforms.");
        await bed.Go("image");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        await bed.Until(() => Shown(bed).Problem is not null, "the failure");
        bed.Pace.Throw["entry"] = new DevToolsException(Failure.Unreachable, "No answer.");
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => bed.Texts(bed.Drawer).Contains("No answer."), "the entry's failure");
        Assert.Contains("The preview wasn't read", bed.Texts(bed.Drawer));
        bed.Pace.Throw.Clear();
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => bed.Drawer.Pane?.Previews.SingleOrDefault()?.Picture is not null, "the preview after another refresh");
    });

    [Fact]
    public Task A_pane_that_isnt_shown_waits_with_its_preview() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("image");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await bed.Press(PhysicalKey.D, Bed.Ctrl | Bed.Shift);
        await Read(bed);
        var t = bed.Place.Table!;
        var other = bed.Grid.EntryAt(1);
        bed.Drawer.Follow(new EntryRef(t.Id(other), "image", t.Title(other)));
        await Read(bed);
        Assert.Equal(1, bed.Drawer.Beside);
        await bed.Until(() => Shown(bed).Picture is not null, "the preview");
        var before = bed.Pace.Count("picture");
        bed.Drawer.Reread();
        await bed.Until(() => bed.Drawer.Root!.Detail is not null && bed.Drawer.Pane!.Previews.SingleOrDefault()?.Picture is not null, "the trail again");
        await bed.Rest(100);
        Assert.Equal(before + 1, bed.Pace.Count("picture"));
        await bed.Press(PhysicalKey.ArrowLeft, Bed.Alt);
        await bed.Until(() => Shown(bed).Picture is not null, "the preview of the first");
    });

    [Fact]
    public Task A_late_or_failed_preview_harms_nothing() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        bed.Pace.Hold.Add("picture");
        await bed.Go("image");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the first to be asked for");
        var first = Shown(bed);
        bed.Pace.Hold.Clear();
        bed.Pace.Throw["picture"] = new DevToolsException(Failure.Refused, "This host renders no transforms.");
        await bed.Press(PhysicalKey.ArrowDown);
        await Read(bed);
        await bed.Until(() => bed.Texts(bed.Drawer).Contains("The preview couldn't be read. This host renders no transforms."), "the failure");
        bed.Pace.Release();
        await bed.Rest(50);
        Assert.Null(first.Picture);
        // What is known of the file is there all the same, and a refresh asks again.
        Assert.Contains("focalPoint", bed.Texts(bed.Drawer));
        bed.Pace.Throw.Clear();
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => bed.Drawer.Pane?.Previews.SingleOrDefault()?.Picture is not null, "the preview after a refresh");
        Assert.DoesNotContain("couldn't be read", bed.Texts(bed.Drawer));
    });

    [Fact]
    public Task A_reference_in_the_grid_is_followed_in_the_drawer() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("article has:author");
        var g = bed.Grid;
        await bed.Click(g, g.LeftOf("author") + 20, 90, times: 2);
        await Read(bed);
        Assert.Equal("author", bed.Drawer.Current!.Type);
        Assert.StartsWith("article", bed.Line.Text);
        g.Focus();
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Press(PhysicalKey.Enter, Bed.Ctrl);
        Assert.Equal(2, bed.Drawer.Trail.Count);
    });

    [Fact]
    public Task Show_in_grid_makes_it_the_query() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("author sort:name");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        var id = bed.Drawer.Current!.Id;
        await bed.Until(() => bed.Find("Show the ") is not null, "the references");
        await bed.Click(bed.Button("Show the "));
        await bed.Until(() => bed.Place.Table?.Type.Key != "author" && !bed.Place.Busy && bed.Grid.Count > 0, "the referring entries");
        var column = bed.Place.Table!.Columns.First(c => c.Key == "author");
        for (var v = 0; v < bed.Grid.Count; v++) { Assert.Equal(id, column.Refs(bed.Grid.EntryAt(v))[0].Id); }
        Assert.Equal($"article author:{id}", bed.Line.Text.Trim());
        await bed.Go($"author id:{id}");
        await Read(bed);
        await bed.Go("author");
        await Read(bed);
        await bed.Press(PhysicalKey.G, Bed.Ctrl);
        await bed.Until(() => bed.Grid.Count == 1, "the one entry");
    });

    [Fact]
    public Task Draft_changes_show_both_values() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("article status:changed");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        var change = bed.Drawer.Pane!.Detail!.Changes.First(c => c.Key == "words");
        var field = bed.Drawer.Pane.Rows.Select(bed.Texts).First(t => t.StartsWith("words\n"));
        Assert.Equal($"words\ndraft\n{change.Draft}\npublished\n{change.Published}", field);
    });

    [Fact]
    public Task Json_can_be_selected_and_copied() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        var json = bed.Drawer.Pane!.Json;
        await bed.Click(bed.Button("Copy the JSON"));
        Assert.Equal(bed.Drawer.Pane.Detail!.Json, bed.Clipboard);
        await bed.Press(PhysicalKey.Digit2, Bed.Ctrl);
        Assert.True(json.Surface.IsFocused);
        await bed.Drag(json.Surface, new(16, 14), new(200, 50));
        Assert.StartsWith("{", json.Selected);
        await bed.Press(PhysicalKey.C, Bed.Ctrl);
        Assert.Equal(json.Selected, bed.Clipboard);
        await bed.Press(PhysicalKey.A, Bed.Ctrl);
        Assert.Equal(json.Text, json.Selected);
    });

    [Fact]
    public Task Its_side_and_size_are_remembered() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.Space);
        var s = bed.Window.Settings;
        var at = bed.Drawer.TranslatePoint(new(300, 1), bed.Place.View)!.Value;
        await bed.Drag(bed.Place.View, at, at - new Point(0, 60));
        Assert.InRange(s.DrawerHeight, 375, 385);
        await bed.Press(PhysicalKey.D, Bed.Ctrl | Bed.Shift);
        Assert.True(s.DrawerRight && s.Drawer);
        Assert.True(bed.Drawer.Bounds.Height > 500 && bed.Drawer.Bounds.Width < 500);
        Assert.Equal(1, bed.Drawer.Beside);
    });

    [Fact]
    public Task Actions_copy_the_id_and_the_reference() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        await bed.Until(() => bed.Find("Open its page") is not null, "the page action");
        var d = bed.Drawer.Pane!.Detail!;
        await bed.Click(bed.Button("Copy id"));
        Assert.Equal(d.Id.ToString(), bed.Clipboard);
        await bed.Click(bed.Button("Copy ref"));
        Assert.Equal($"{d.Id}:{d.Locale}", bed.Clipboard);
        await bed.Go("tag");
        await Read(bed);
        Assert.Null(bed.Find("Open its page"));
    });

    [Fact]
    public Task A_failure_shows_in_the_drawer_and_the_next_entry_works() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        var first = bed.Place.Table!.Id(bed.Grid.EntryAt(0));
        bed.Pace.Throw[$"entry:{first}"] = new DevToolsException(Failure.NotFound, "The entry is gone.");
        await bed.Press(PhysicalKey.Space);
        await bed.Until(() => bed.Texts(bed.Drawer).Contains("The entry is gone."), "the failure");
        await bed.Press(PhysicalKey.ArrowDown);
        await Read(bed);
        Assert.DoesNotContain("The entry is gone.", bed.Texts(bed.Drawer));
    });

    [Fact]
    public Task A_long_text_is_cut_until_it_is_asked_for() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        var t = bed.Place.Table!;
        var row = Enumerable.Range(1, 200).First(r => r % 11 == 0 && r % 23 != 0);
        await bed.Go($"article id:{t.Id(row)}");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.Space);
        await Read(bed);
        var body = bed.Drawer.Pane!.Detail!.Fields.First(f => f.Key == "body").Text!;
        Assert.DoesNotContain(body, bed.Texts(bed.Drawer.Pane));
        var more = bed.Button("Show the whole text");
        more.BringIntoView();
        await bed.Settle();
        await bed.Click(more);
        Assert.Null(bed.Drawer.Pane.Editor);
        Assert.Contains(body, bed.Texts(bed.Drawer.Pane));
    });
}
