using Aronia.Explorer.Core;
using Aronia.Explorer.Demo;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Input;
using Xunit;

namespace Aronia.Explorer.Checks;

public class GridChecks
{
    private static double Row(int n) => GridSurface.HeaderSize + GridSurface.FacetSize + n * GridSurface.RowSize + 10;

    [Fact]
    public Task Keys_and_clicks_move_the_selection() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        var g = bed.Grid;
        await bed.Click(g, 100, Row(1));
        Assert.Equal((1, 0), (g.Selected, g.SelectedLane));
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Press(PhysicalKey.ArrowRight);
        Assert.Equal((2, 1), (g.Selected, g.SelectedLane));
        await bed.Press(PhysicalKey.End, Bed.Ctrl);
        Assert.Equal(2999, g.Selected);
        Assert.True(Math.Abs(g.ScrollY - g.MaxY) < 13);
        await bed.Press(PhysicalKey.End);
        Assert.Equal("id", g.SelectedColumn!.Key);
        Assert.True(g.ScrollX > 0 && g.LeftOf("id") + g.WidthOf("id") <= g.Bounds.Width);
        await bed.Press(PhysicalKey.Home, Bed.Ctrl);
        await bed.Press(PhysicalKey.Home);
        Assert.Equal((0, 0), (g.Selected, g.SelectedLane));
        await bed.Press(PhysicalKey.PageDown);
        Assert.True(g.Selected > 10);
    });

    [Fact]
    public Task A_header_sorts_turns_and_lets_go() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        var g = bed.Grid;
        async Task Header() { await bed.Click(g, g.LeftOf("words") + 40, 12); await bed.Answered(); }
        await Header();
        Assert.Contains("sort:-words", bed.Line.Text);
        Assert.True(g.SortedBy.Descending);
        await Header();
        Assert.Contains("sort:words", bed.Line.Text);
        await Header();
        Assert.DoesNotContain("sort", bed.Line.Text);
        g.Select(0, 1);
        await bed.Press(PhysicalKey.S, Bed.Ctrl | Bed.Shift);
        Assert.Contains("sort:-status", bed.Line.Text);
    });

    [Fact]
    public Task A_value_under_a_header_filters_and_a_second_click_stops_it() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        var g = bed.Grid;
        await bed.Click(g, g.LeftOf("status") + 20, GridSurface.HeaderSize + 8);
        await bed.Answered();
        Assert.Contains("status:published", bed.Line.Text);
        Assert.InRange(g.Count, 1800, 2200);
        await bed.Click(g, g.LeftOf("status") + 20, GridSurface.HeaderSize + 8);
        await bed.Answered();
        Assert.Equal(3000, g.Count);
        await bed.Click(g, g.LeftOf("words") + 50, GridSurface.HeaderSize + 30);
        await bed.Answered();
        Assert.Contains("words>=", bed.Line.Text);
    });

    [Fact]
    public Task Columns_resize_fit_hide_and_move_and_are_kept_per_type() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        var g = bed.Grid;
        var edge = g.WidthOf("heading");
        await bed.Drag(g, new(edge, 12), new(edge - 90, 12));
        Assert.InRange(g.WidthOf("heading"), edge - 95, edge - 85);
        await bed.Click(g, g.WidthOf("heading"), 12, times: 2);
        Assert.True(g.WidthOf("heading") > edge);

        // A drag of the header moves it, and doesn't sort.
        await bed.Drag(g, new(g.LeftOf("words") + 20, 12), new(g.LeftOf("status") + 5, 12));
        Assert.Equal(["heading", "words", "status"], g.Shown.Take(3));
        Assert.DoesNotContain("sort", bed.Line.Text);
        g.Select(0, 1);
        await bed.Press(PhysicalKey.ArrowRight, Bed.Ctrl | Bed.Shift);
        Assert.Equal(["heading", "status", "words"], g.Shown.Take(3));
        await bed.Press(PhysicalKey.H, Bed.Ctrl | Bed.Shift);
        Assert.DoesNotContain("words", g.Shown);
        Assert.Contains("1 hidden", bed.Texts(bed.Window));

        await bed.Go("tag");
        Assert.Equal("label", g.Shown.First());
        await bed.Go("article words>3000");
        Assert.DoesNotContain("words", g.Shown);
        Assert.True(g.WidthOf("heading") > edge);
        Assert.True(g.Count is > 0 and < 3000);

        await bed.Press(PhysicalKey.C, Bed.Ctrl | Bed.Shift);
        await bed.Click(bed.Button("words"));
        Assert.Contains("words", g.Shown);
        await bed.Click(bed.Button("Reset"));
        await bed.Press(PhysicalKey.Escape);
        Assert.Equal(edge, g.WidthOf("heading"));
        Assert.Empty(bed.Window.Settings.Host(DemoEnvironments.Local).Columns);
    });

    [Fact]
    public Task The_column_list_moves_with_keys_and_hides_empty_ones() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("plantRecord");
        var before = bed.Grid.Shown.Count();
        await bed.Press(PhysicalKey.C, Bed.Ctrl | Bed.Shift);
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Press(PhysicalKey.ArrowDown, Bed.Alt);
        Assert.Equal("status", bed.Grid.Shown.ElementAt(2));
        await bed.Press(PhysicalKey.Space);
        Assert.DoesNotContain("status", bed.Grid.Shown);
        await bed.Click(bed.Button("Hide empty ones"));
        Assert.True(bed.Grid.Shown.Count() < before - 5);
        Assert.DoesNotContain("status", bed.Grid.Shown);
        Assert.Contains("leafHeight", bed.Grid.Shown);
    });

    [Fact]
    public Task The_header_menu_works_from_a_right_click() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Click(bed.Grid, bed.Grid.LeftOf("hero") + 20, 12, button: MouseButton.Right);
        await bed.Click(bed.Button("Only entries without one"));
        Assert.Contains("no:hero", bed.Line.Text);
        await bed.Click(bed.Grid, bed.Grid.LeftOf("kind") + 20, 12, button: MouseButton.Right);
        await bed.Press(PhysicalKey.ArrowUp, times: 2);
        await bed.Press(PhysicalKey.Enter);
        Assert.DoesNotContain("kind", bed.Grid.Shown);
    });

    [Fact]
    public Task Copy_gives_a_cell_or_rows_with_tabs() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        var (g, t) = (bed.Grid, bed.Place.Table!);
        g.Select(3, 0);
        g.Focus();
        await bed.Press(PhysicalKey.C, Bed.Ctrl);
        Assert.Equal(t.Title(g.EntryAt(3)), bed.Clipboard);
        Assert.Equal("Copied heading", bed.Window.Message);
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift, 2);
        Assert.Equal(3, g.PickedCount);
        await bed.Press(PhysicalKey.C, Bed.Ctrl);
        var lines = bed.Clipboard!.Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.Equal(string.Join('\t', g.Shown), lines[0]);
        Assert.StartsWith(t.Title(g.EntryAt(5)) + "\t", lines[3]);
        await bed.Drag(g, new(60, Row(1)), new(60, Row(6)));
        Assert.Equal(6, g.PickedCount);
    });

    [Fact]
    public Task Rows_that_arrive_move_neither_the_selection_nor_the_page() => TestApp.Run(async bed =>
    {
        await bed.Until(() => bed.Pace.Tables.Count == 1, "the table");
        var table = bed.Pace.Tables[0];
        table.Advance(1500, 1500);
        await bed.Go("article sort:-updatedAt");
        var g = bed.Grid;
        g.Focus();
        await bed.Press(PhysicalKey.PageDown, times: 5);
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift, 3);
        var (entry, place) = (g.SelectedEntry, g.Selected * g.RowHeight - g.ScrollY);
        var picked = Enumerable.Range(g.Selected - 3, 4).Select(g.EntryAt).Order().ToList();
        table.Advance(3000, 1500);
        await bed.Until(() => g.Count == 3000, "the new rows");
        Assert.Equal(entry, g.SelectedEntry);
        Assert.Equal(place, g.Selected * g.RowHeight - g.ScrollY, 1);
        // Rows that came in between the picked ones are not picked.
        Assert.Equal(4, g.PickedCount);
        await bed.Press(PhysicalKey.C, Bed.Ctrl);
        Assert.Equal(picked.Select(table.Title).Order(), bed.Clipboard!.Split('\n').Skip(1).Select(l => l.Split('\t')[0]).Order());
        Assert.Equal("Copied 4 rows", bed.Window.Message);
    }, new HeldPace { Loads = false });

    [Fact]
    public Task Until_a_person_moves_the_newest_rows_come_in_at_the_top() => TestApp.Run(async bed =>
    {
        await bed.Until(() => bed.Pace.Tables.Count == 1, "the table");
        await bed.Go("article sort:-updatedAt");
        bed.Pace.Tables[0].Advance(3000, 0);
        await bed.Until(() => bed.Grid.Count == 3000, "the rows");
        Assert.Equal((0, 0.0), (bed.Grid.Selected, bed.Grid.ScrollY));
        // The wheel is a move too.
        bed.Pace.Tables[0].Advance(1000, 0);
        await bed.Until(() => bed.Grid.Count == 1000, "fewer rows");
        var p = bed.Grid.TranslatePoint(new(200, 300), bed.Window)!.Value;
        Avalonia.Headless.HeadlessWindowExtensions.MouseWheel(bed.Window, p, new(0, -5));
        await bed.Settle();
        var top = bed.Grid.EntryAt((int)(bed.Grid.ScrollY / bed.Grid.RowHeight));
        bed.Pace.Tables[0].Advance(3000, 0);
        await bed.Until(() => bed.Grid.Count == 3000, "the rows again");
        Assert.Equal(top, bed.Grid.EntryAt((int)(bed.Grid.ScrollY / bed.Grid.RowHeight)));
    }, new HeldPace { Loads = false });

    [Fact]
    public Task The_line_says_how_far_the_loading_has_come() => TestApp.Run(async bed =>
    {
        await bed.Until(() => bed.Pace.Tables.Count == 1, "the table");
        var table = bed.Pace.Tables[0];
        table.Advance(400, 360);
        await bed.Go("article words>300");
        Assert.Matches(@"^\d+ of 400, still listing, 3,000 expected, still reading fields, 360 done, 40 undecided$", bed.Place.Summary);
        await bed.Go("article sort:-words");
        Assert.Contains("the order by words isn't final", bed.Place.Summary);
        table.Advance(3000, 3000);
        await bed.Until(() => bed.Place.Summary == "3,000 entries", "the end");
        await bed.Go("tag words>1");
        Assert.Contains("tag has no field 'words'", bed.Place.Summary);
        bed.Pace.Tables[1].Fail(new ExplorerException(Failure.Unreachable, "The connection was lost."));
        await bed.Go("tag");
        Assert.Contains("stopped after 0 with their fields: The connection was lost.", bed.Place.Summary);
    }, new HeldPace { Loads = false });

    [Fact]
    public Task No_match_says_what_is_undecided() => TestApp.Run(async bed =>
    {
        await bed.Until(() => bed.Pace.Tables.Count == 1, "the table");
        await bed.Go("article words>99999");
        Assert.Equal("No match so far", bed.Place.Notice!.Heading);
        Assert.Contains("200 entries are undecided", bed.Texts(bed.Place.Notice));
        bed.Pace.Tables[0].Advance(3000, 3000);
        await bed.Until(() => bed.Place.Notice?.Heading == "No entry matches", "the end");
        await bed.Click(bed.Button("Clear the filters"));
        Assert.Null(bed.Place.Notice);
        await bed.Go("event");
        await bed.Until(() => bed.Place.Notice?.Heading == "There are no entries of type event", "the empty type");
    }, new HeldPace { Loads = false });

    [Theory]
    [InlineData(false, "only the first 20,000 of 25,000 are read", "25,000"), InlineData(true, "only the first 20,000 are read", "20,000+")]
    public Task Truncated_tables_say_so(bool uncounted, string said, string count) => TestApp.Run(async bed =>
    {
        await bed.Ready();
        Assert.Contains(said, bed.Place.Summary);
        Assert.Equal(count, bed.Place.Types.CountOf("article"));
    }, environment: DemoEnvironments.Staging, environments: new DemoEnvironments(new HeldPace(), 25_000, uncounted));

    [Fact]
    public Task A_narrow_grid_has_room_beside_the_pinned_column() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        Assert.True(bed.Grid.Bounds.Width < 380);
        Assert.True(bed.Grid.LeftOf("status") < bed.Grid.Bounds.Width - 100);
        bed.Window.Width = 1440;
        await bed.Until(() => bed.Grid.WidthOf(bed.Grid.Table!.Columns[0].Key) == 380, "its usual width");
    }, settings: new Settings { Drawer = true, DrawerRight = true }, size: (1024, 700));

    [Fact]
    public Task Refresh_asks_once_at_a_time() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        bed.Pace.Hold.Add("refresh");
        await bed.Press(PhysicalKey.F5);
        await bed.Press(PhysicalKey.R, Bed.Ctrl);
        Assert.Equal(1, bed.Pace.Count("refresh"));
        Assert.Contains("refreshing", bed.Place.Summary);
        bed.Pace.Release();
        await bed.Until(() => bed.Window.Message == "Refreshed", "the refresh");
        bed.Pace.Hold.Clear();
        bed.Pace.Throw["refresh"] = new ExplorerException(Failure.Unreachable, "No answer.");
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => bed.Window.Message == "Not refreshed: No answer.", "the failure");
        Assert.Equal(3000, bed.Grid.Count);
    });

    [Fact]
    public Task A_screen_reader_gets_the_selected_cell() => TestApp.Run(async bed =>
    {
        await bed.Until(() => bed.Pace.Tables.Count == 1, "the table");
        bed.Pace.Tables[0].Advance(200, 1);
        await bed.Go("article");
        var peer = ControlAutomationPeer.CreatePeerForElement(bed.Grid);
        var value = peer.GetProvider<IValueProvider>()!;
        List<string?> heard = [];
        peer.PropertyChanged += (_, e) => heard.Add(e.NewValue as string);
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.ArrowRight, times: 2);
        Assert.EndsWith("row 1 of 200, kind: " + bed.Grid.SelectedColumn!.Text(0), value.Value);
        await bed.Press(PhysicalKey.ArrowDown);
        Assert.EndsWith("row 2 of 200, kind: not read yet", value.Value);
        Assert.Equal(value.Value, heard[^1]);
        Assert.Equal("Entries", peer.GetName());
    }, new HeldPace { Loads = false });
}
