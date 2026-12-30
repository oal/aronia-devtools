using System.Diagnostics;
using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>The lists beside content: changesets, the schema, jobs and the others, which one place draws.</summary>
public class RecordChecks
{
    private static async Task Start(Bed bed, string listing) { await bed.Ready(); await bed.Open(listing); }
    private static string Cell(Bed bed, int view, int column) => bed.List.Table!.Columns[column].Text(bed.List.Grid.EntryAt(view)) ?? "";
    private static string Read(Bed bed) => bed.Texts(bed.List.Drawer);

    // Going between the places.

    [Fact]
    public Task Places_are_reached_by_mouse_shortcut_and_palette_and_keep_their_state() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("article status:draft");
        bed.Grid.Select(12, 2);
        var scrolled = bed.Grid.ScrollY;
        await bed.Open("Changesets");
        Assert.Equal("Changesets - local - Aronia DevTools", bed.Window.Title);
        Assert.False(bed.Place.View.IsVisible);
        Assert.False(bed.Place.Types.IsEffectivelyVisible);
        Assert.True(bed.List.Grid.IsFocused);
        await bed.Press(PhysicalKey.ArrowDown, times: 3);
        await bed.Record();
        var chosen = bed.List.Drawer.Current;
        await bed.Press(PhysicalKey.Digit4, Bed.Alt);
        await bed.Until(() => bed.List is { Reading: false, Listing.Key: "jobs" }, "jobs");
        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        await bed.Type("go to chang");
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal((2, chosen), (bed.List.Grid.Selected, bed.List.Drawer.Current));
        Assert.Equal(1, bed.Pace.Asked.Count(a => a == "listing:changesets"));
        await bed.Press(PhysicalKey.Digit1, Bed.Alt);
        Assert.Same(bed.Place, bed.Window.Place);
        Assert.True(bed.Grid.IsFocused);
        Assert.Equal(("article status:draft ", 12, 2, scrolled), (bed.Line.Text, bed.Grid.Selected, bed.Grid.SelectedLane, bed.Grid.ScrollY));
        // The types are commands everywhere.
        await bed.Open("Jobs");
        await bed.Press(PhysicalKey.P, Bed.Ctrl);
        await bed.Type("go to tag");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Place.Table?.Type.Key == "tag" && !bed.Place.Busy, "the tags");
        Assert.Same(bed.Place, bed.Window.Place);
    });

    [Fact]
    public Task A_narrow_window_folds_the_places_into_a_menu() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.Tab);
        await bed.Open("Webhooks");
        Assert.Equal("webhooks", bed.List.Listing.Key);
        Assert.NotNull(bed.Find("Places: Webhooks"));
        bed.Window.Width = 1440;
        await bed.Settle(6);
        Assert.True(bed.Button("Webhooks").On);
    }, size: (760, 480));

    [Fact]
    public Task A_list_nobody_opens_asks_for_nothing_and_one_that_is_open_opens_in_the_next_environment() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        Assert.Equal(0, bed.Pace.Count("listing"));
        await bed.Open("Changesets");
        var before = bed.List;
        var tables = bed.Pace.Count("table");
        await bed.Press(PhysicalKey.O, Bed.Ctrl);
        await bed.Type("production");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "production" && bed.Window.Place is ListingPlace { Reading: false, Table: not null }, "production");
        Assert.NotSame(before, bed.List);
        Assert.Null(before.Table);
        Assert.Equal(tables, bed.Pace.Count("table"));
        Assert.NotNull(bed.Find("Environment: production, production"));
        Assert.Equal("Changesets - production - Aronia DevTools", bed.Window.Title);
    });

    // The list.

    [Fact]
    public Task The_filter_finds_in_every_cell_and_columns_sort() => TestApp.Run(async bed =>
    {
        await Start(bed, "Schema");
        await bed.Press(PhysicalKey.K, Bed.Ctrl);
        await bed.Type("asset IMA");
        Assert.Equal(1, bed.List.Grid.Count);
        Assert.Equal("1 of 13 in all", bed.List.Summary);
        await bed.Press(PhysicalKey.Enter);
        Assert.True(bed.List.Grid.IsFocused);
        bed.Window.Run("Clear the filter");
        await bed.Settle();
        Assert.Equal(13, bed.List.Grid.Count);
        var g = bed.List.Grid;
        List<double> Fields() => [.. Enumerable.Range(0, g.Count).Select(v => bed.List.Table!.Columns[2].Number(g.EntryAt(v)))];
        await bed.Click(g, g.LeftOf("fields") + 30, 12);
        Assert.Equal(Fields().OrderDescending(), Fields());
        await bed.Click(g, g.LeftOf("fields") + 30, 12);
        Assert.Equal(Fields().Order(), Fields());
        await bed.Click(g, g.LeftOf("fields") + 30, 12);
        Assert.Null(g.SortedBy.Column);
        await bed.Press(PhysicalKey.L, Bed.Ctrl);
        await bed.Type("nothing has this");
        Assert.Equal("Nothing matches", bed.List.Notice!.Heading);
        await bed.Click(bed.Button("Clear the filter"));
        Assert.Null(bed.List.Notice);
    });

    [Fact]
    public Task Pages_come_near_the_end_and_the_line_says_whether_there_are_more() => TestApp.Run(async bed =>
    {
        await Start(bed, "Changesets");
        Assert.Equal("60 read so far, there are more", bed.List.Summary);
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        var chosen = bed.List.Drawer.Current;
        bed.Pace.Hold.Add("listing");
        bed.List.Grid.ScrollTo(0, 300);
        await bed.Until(() => bed.Pace.Held == 1, "the next page");
        // One page at a time, however much the person scrolls.
        bed.List.Grid.ScrollTo(0, 100_000);
        await bed.Settle();
        Assert.Equal(1, bed.Pace.Held);
        Assert.Contains("reading more", bed.List.Summary);
        var y = bed.List.Grid.ScrollY;
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Until(() => bed.List.Grid.Count == 120, "120 changesets");
        Assert.Equal((y, chosen), (bed.List.Grid.ScrollY, bed.List.Drawer.Current));
        while (bed.List.Table!.Count < 312) { var n = bed.List.Table.Count; bed.List.Grid.ScrollTo(0, 100_000); await bed.Until(() => bed.List.Table.Count > n, "more"); }
        await bed.Until(() => !bed.List.Reading, "the end");
        Assert.Equal("312 in all", bed.List.Summary);
        Assert.Null(bed.Find("Read more"));
    });

    [Fact]
    public Task A_filter_reads_more_only_when_asked() => TestApp.Run(async bed =>
    {
        await Start(bed, "Changesets");
        await bed.Press(PhysicalKey.L, Bed.Ctrl);
        await bed.Type("cs-1100");
        Assert.Equal("0 of 60 read so far, there are more", bed.List.Summary);
        Assert.Equal("Nothing matches so far", bed.List.Notice!.Heading);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await bed.Settle();
        Assert.Equal(1, bed.Pace.Count("listing"));
        await bed.Press(PhysicalKey.M, Bed.Ctrl);
        await bed.Until(() => bed.List.Grid.Count > 0, "a match");
        Assert.Contains("of 120 read so far, there are more", bed.List.Summary);
        Assert.Equal(2, bed.Pace.Count("listing"));
    });

    [Fact]
    public Task A_page_that_fails_leaves_the_others_and_can_be_tried_again() => TestApp.Run(async bed =>
    {
        await Start(bed, "Changesets");
        bed.Pace.Throw["listing"] = new DevToolsException(Failure.Unreachable, "The host went away.");
        bed.List.Grid.ScrollTo(0, 100_000);
        await bed.Until(() => bed.List.Summary.Contains("the next ones can't be read: The host went away."), "the failure");
        var asked = bed.Pace.Count("listing");
        bed.List.Grid.ScrollTo(0, 0);
        bed.List.Grid.ScrollTo(0, 100_000);
        await bed.Settle();
        Assert.Equal(asked, bed.Pace.Count("listing"));
        bed.Pace.Throw.Clear();
        await bed.Click(bed.Button("Read more"));
        await bed.Until(() => bed.List.Table!.Count == 120, "the page");
    });

    [Fact]
    public Task Refresh_keeps_the_place_and_reads_as_far_as_the_person_has_come() => TestApp.Run(async bed =>
    {
        await Start(bed, "Changesets");
        await bed.Press(PhysicalKey.End, Bed.Ctrl);
        await bed.Until(() => bed.List.Table!.Count == 120, "two pages");
        await bed.Record();
        var (id, y) = (bed.List.Drawer.Current!.Id, bed.List.Grid.ScrollY);
        bed.Pace.Asked.Clear();
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => bed.Window.Message == "Refreshed" && !bed.List.Reading, "the refresh");
        await bed.Until(() => bed.Pace.Count("record") == 1, "the record again");
        Assert.InRange(bed.Pace.Count("listing"), 1, 2);
        Assert.Equal(("cs-1059", y), (id, bed.List.Grid.ScrollY));
        Assert.Equal(id, bed.List.Table![bed.List.Grid.SelectedEntry].Id);
        bed.Pace.Throw["listing"] = new DevToolsException(Failure.Unreachable, "The host went away.");
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => bed.Window.Message == "Not refreshed: The host went away.", "the failure");
        Assert.True(bed.List.Grid.Count >= 60);
    });

    [Fact]
    public Task Failures_empty_lists_and_a_lost_sign_in_are_told() => TestApp.Run(async bed =>
    {
        await Start(bed, "Jobs");
        Assert.Equal("Jobs can't be read", bed.List.Notice!.Heading);
        Assert.Contains("Ask an administrator", bed.Texts(bed.List.Notice));
        await bed.Open("Webhooks");
        Assert.Equal("There are no webhooks", bed.List.Notice!.Heading);
        Assert.Equal("0 in all", bed.List.Summary);
        await bed.Open("Changesets");
        bed.Pace.Throw["record"] = new DevToolsException(Failure.NotSignedIn, "The sign-in ran out.");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Until(() => (bed.Window.State as Notice)?.Heading == "You are not signed in to staging", "the question");
        Assert.False(bed.Window.Places.Count > 1);
        bed.Pace.Throw.Clear();
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => bed.Window.Place is ListingPlace { Reading: false, Table: not null }, "the same list");
        Assert.Equal("changesets", bed.List.Listing.Key);
    }, environment: DemoEnvironments.Staging);

    [Fact]
    public Task A_late_answer_never_shows_in_another_environment_or_for_another_record() => TestApp.Run(async bed =>
    {
        await Start(bed, "Changesets");
        bed.Pace.Hold.Add("record:cs-1000");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Until(() => bed.Pace.Held == 1, "the first to be asked for");
        // What the list knows shows at once.
        Assert.Contains("conflicts", Read(bed));
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        bed.Pace.Release();
        await Task.Delay(30, TestContext.Current.CancellationToken);
        await bed.Settle();
        Assert.Equal("cs-1001", bed.List.Drawer.Pane!.Detail!.Id);
        bed.Pace.Hold.Add("listing:jobs");
        await bed.Press(PhysicalKey.Digit4, Bed.Alt);
        await bed.Until(() => bed.Pace.Held == 1, "the jobs to be asked for");
        Assert.Equal("Reading jobs", bed.List.Summary);
        await bed.Press(PhysicalKey.O, Bed.Ctrl);
        await bed.Type("staging");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "staging");
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Until(() => bed.Window.Place is ListingPlace { Notice: not null }, "the refusal");
        Assert.Null(bed.List.Table);
    });

    // The record.

    [Fact]
    public Task The_list_is_told_of_until_a_record_is_chosen() => TestApp.Run(async bed =>
    {
        await Start(bed, "Schema");
        Assert.Equal(-1, bed.List.Grid.Selected);
        Assert.Contains("The schema has a plan that waits", Read(bed));
        Assert.Contains("3 types change, and one change loses data", Read(bed));
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        Assert.DoesNotContain("The schema has a plan", Read(bed));
        await bed.Press(PhysicalKey.Digit0, Bed.Ctrl);
        Assert.Equal(-1, bed.List.Grid.Selected);
        Assert.Contains("The schema has a plan that waits", Read(bed));
        // The same keys as in Content.
        await bed.Press(PhysicalKey.Space);
        Assert.False(bed.Window.Settings.Records.Open);
        await bed.Press(PhysicalKey.Enter);
        Assert.True(bed.Window.Settings.Records.Open);
        await bed.Press(PhysicalKey.Enter);
        Assert.True(bed.List.Drawer.IsKeyboardFocusWithin);
        await bed.Press(PhysicalKey.Escape);
        Assert.True(bed.List.Grid.IsFocused);
        await bed.Press(PhysicalKey.Escape);
        Assert.False(bed.Window.Settings.Records.Open);
        Assert.False(bed.Window.Settings.Drawer);
    });

    [Fact]
    public Task A_change_shows_both_values_conflicts_and_only_the_part_that_changed() => TestApp.Run(async bed =>
    {
        await Start(bed, "Changesets");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        await bed.Press(PhysicalKey.F8);
        Assert.Contains("Conflict in heading", Read(bed));
        var texts = bed.Sheet.Shown.Select(bed.Texts).ToList();
        var body = texts.First(t => t.StartsWith("body\n"));
        Assert.Contains("before\n", body);
        Assert.Contains("after\n", body);
        var full = ((ChangesSection)bed.List.Drawer.Pane!.Detail!.Sections[0]).Changes[0].Fields[1].Draft!;
        Assert.DoesNotContain(full, body);
        var more = bed.Button("Show the whole text");
        more.BringIntoView();
        await bed.Settle();
        await bed.Click(more);
        Assert.Contains(bed.Sheet.Shown.SelectMany(c => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(c)).OfType<SelectableTextBlock>(), t => t.Inlines?.Text == full);
        await bed.Press(PhysicalKey.Digit2, Bed.Ctrl);
        Assert.Equal(bed.List.Drawer.Pane.Detail.Json, bed.List.Drawer.Pane.Json.Text);
        Assert.True(bed.List.Drawer.Pane.Json.Surface.IsFocused);
    });

    [Theory]
    [InlineData("the old harbour", "the new harbour", "the [old] harbour", "the [new] harbour")]
    [InlineData("", "all of it", "", "[all of it]")]
    [InlineData("same", "same", "same", "same")]
    [InlineData("open from ten to six on weekdays", "open from twelve to five on weekdays", "open from [ten] to [six] on weekdays", "open from [twelve] to [five] on weekdays")]
    [InlineData("1,240 words by 2026-11-02", "1,238 words by 2027-01-02", "[1,240] words by [2026-11-02]", "[1,238] words by [2027-01-02]")]
    [InlineData("harbour", "harbours", "[harbour]", "[harbours]")]
    [InlineData("a b c d", "b c d e", "[a ]b c d", "b c d[ e]")]
    [InlineData("smile 🎶", "smile 🎵", "smile [🎶]", "smile [🎵]")]
    public void Words_that_differ_are_marked(string before, string after, string marked, string markedAfter)
    {
        var (a, b) = TextDiff.Of(before, after);
        Assert.Equal((marked, markedAfter), (Marked(before, a), Marked(after, b)));
        static string Marked(string text, List<Stretch> parts) => string.Concat(parts.Select(p => p.Changed ? $"[{text[p.From..p.To]}]" : text[p.From..p.To]));
    }

    [Fact]
    public void Any_two_texts_give_stretches_that_cover_them_and_agree()
    {
        var r = new Random(3);
        for (var n = 0; n < 3000; n++)
        {
            string Make() => string.Concat(Enumerable.Range(0, r.Next(14)).Select(_ => new[] { "a", "bc", " ", " ", ".", "🎶", "\n", "d1" }[r.Next(8)]));
            var (x, y) = (Make(), Make());
            var (a, b) = TextDiff.Of(x, y);
            foreach (var (text, parts) in new[] { (x, a), (y, b) })
            {
                var at = 0;
                foreach (var p in parts) { Assert.Equal(at, p.From); Assert.True(p.To > p.From); at = p.To; }
                Assert.Equal(text.Length, at);
            }
            Assert.Equal(string.Concat(a.Where(p => !p.Changed).Select(p => x[p.From..p.To])), string.Concat(b.Where(p => !p.Changed).Select(p => y[p.From..p.To])));
        }
        // Large texts with nothing in common take no time either.
        var watch = Stopwatch.StartNew();
        TextDiff.Of(string.Concat(Enumerable.Range(0, 90_000).Select(i => i * 7 % 13 + " ")), string.Concat(Enumerable.Range(0, 90_000).Select(i => (char)('a' + i % 26) + " ")));
        Assert.True(watch.ElapsedMilliseconds < 1000, $"{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void A_text_in_pieces_has_every_line_once()
    {
        foreach (var text in new[] { "", "one", "one\n", "\n\n\n", "a\r\nb\r\n", string.Concat(Enumerable.Range(0, 500).Select(i => $"line {i}\n")), new string('x', 9_001) + "\nend" })
        {
            var parts = RecordPane.Pieces(text).ToList();
            Assert.All(parts, p => Assert.True(p.To - p.From <= 4000));
            Assert.Equal(text.ReplaceLineEndings("").Length, parts.Sum(p => text[p.From..p.To].ReplaceLineEndings("").Length));
        }
    }

    [Fact]
    public Task A_long_changeset_has_controls_only_near_the_screen_and_reads_on() => TestApp.Run(async bed =>
    {
        await Start(bed, "Changesets");
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        await bed.Record();
        Assert.Contains("40 of 1,240", Read(bed));
        Assert.InRange(bed.Sheet.Live, 5, 60);
        bed.Sheet.ScrollTo(1e9);
        await bed.Settle();
        // The review comes after the changes, and scrolling to it doesn't read all of them.
        Assert.Contains("asked for review", string.Join('\n', bed.Sheet.Shown.OfType<RecordRows>().SelectMany(x => x.Records).SelectMany(x => x.Cells).Select(c => c.Text)));
        Assert.Equal(0, bed.Pace.Count("more"));
        var more = bed.Button("Read more, 1,200 left");
        more.BringIntoView();
        await bed.Settle();
        var (top, at) = (bed.Sheet.Top, bed.Sheet.Blocks.Count);
        await bed.Click(more);
        await bed.Until(() => bed.Sheet.Blocks.Count > at + 20, "the next changes");
        Assert.Equal(top, bed.Sheet.Top);
        Assert.InRange(bed.Sheet.Live, 5, 60);
        bed.Sheet.ScrollTo(0);
        await bed.Settle();
        Assert.Contains("80 of 1,240", Read(bed));
    });

    [Fact]
    public Task Notes_of_sections_logs_and_values_nobody_knows() => TestApp.Run(async bed =>
    {
        await Start(bed, "Handlers");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        // A section that couldn't be read has a sign, a colour and a place in what F8 goes through. An empty one has none of it.
        TextBlock Note(string text) => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(bed.Sheet).OfType<SelectableTextBlock>().Single(t => t.Text == text);
        Assert.Equal(Ui.Ink2, Note("No failures.").Foreground);
        Assert.DoesNotContain(bed.Sheet.Blocks, b => b.Marked);
        bed.List.Grid.Select(4);
        await bed.Until(() => bed.List.Drawer.Pane!.Detail?.Title == "TellTheEditors", "the handler whose failures can't be read");
        bed.Sheet.ScrollTo(1e9);
        await bed.Settle();
        var failed = Note("The host took too long to answer. Refresh to try again.");
        Assert.Equal(Ui.Bad, failed.Foreground);
        Assert.Contains(((Panel)failed.Parent!).Children, c => c is Viewbox);
        Assert.Single(bed.Sheet.Blocks, b => b.Marked);
        await bed.Open("Jobs");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        var log = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(bed.Sheet).OfType<SelectableTextBlock>().First(t => t.Text?.Contains("batch 1:") == true);
        Assert.Equal(Ui.Mono, log.FontFamily);
        await bed.Click(bed.Button("Copy Log"));
        Assert.Contains("batch 50:", bed.Clipboard);
        Assert.DoesNotContain("batch 51:", bed.Clipboard);
        bed.Pace.Throw["more"] = new DevToolsException(Failure.Unreachable, "The host went away.");
        await bed.Until(() => { bed.Sheet.ScrollTo(1e9); return bed.Find("Read more: Log") is not null; }, "the end of the log");
        await bed.Click(bed.Button("Read more: Log"));
        await bed.Until(() => bed.Find("Try again: Log") is not null, "the failure");
        bed.Pace.Throw.Clear();
        await bed.Click(bed.Button("Try again: Log"));
        await bed.Until(() => bed.Pace.Count("more") == 2, "another try");
    });

    [Fact]
    public Task A_plan_is_a_list_of_steps_and_plain_notes_ask_for_nothing() => TestApp.Run(async bed =>
    {
        await Start(bed, "Schema");
        var plan = (ChangesSection)bed.List.Drawer.Pane!.Detail!.Sections[0];
        Assert.All(plan.Changes, c => Assert.Empty(c.Fields));
        bed.Sheet.ScrollTo(300);
        await bed.Settle();
        double Left(string text) => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(bed.Sheet).OfType<TextBlock>().First(t => t.Text == text).TranslatePoint(default, bed.Sheet)!.Value.X;
        Assert.Equal(Left("article.lead"), Left("recipe.servings"));
        Assert.Contains("3 need attention", Read(bed));
        // One conflict, one warning, and "Also: unpublish", which is only told.
        await bed.Open("Changesets");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        Assert.Contains("2 need attention", Read(bed));
        Assert.Equal(2, bed.Sheet.Blocks.Count(b => b.Marked));
    });

    [Fact]
    public Task A_run_is_asked_for_by_one_id_and_copied_by_its_own() => TestApp.Run(async bed =>
    {
        await Start(bed, "Jobs");
        bed.List.Drawer.Follow(new RecordTarget("jobs", "run:b1"), null);
        await bed.Until(() => bed.List.Drawer.Pane is { Detail.Id: "b1" }, "the run");
        Assert.Contains("publish-scheduled", Read(bed));
        await bed.Click(bed.Button("Copy id"));
        Assert.Equal("b1", bed.Clipboard);
        await bed.Press(PhysicalKey.F5);
        await bed.Until(() => bed.Pace.Asked.Count(a => a == "record:run:b1") == 2, "the run once more");
        // It is still there, and About behind it.
        Assert.Equal((1, "b1"), (bed.List.Drawer.At, bed.List.Drawer.Pane!.Detail!.Id));
        await bed.Press(PhysicalKey.ArrowLeft, Bed.Alt);
        Assert.Contains("The scheduler runs", Read(bed));
    });

    [Fact]
    public Task A_row_with_columns_left_out_opens_to_all_of_them() => TestApp.Run(async bed =>
    {
        await Start(bed, "Handlers");
        bed.List.Grid.Select(2);
        await bed.Record();
        bed.Sheet.ScrollTo(1e9);
        await bed.Settle();
        Assert.Contains("3 more columns in an opened row", Read(bed));
        var rows = bed.Sheet.Shown.OfType<RecordRows>().Single();
        rows.Focus();
        await bed.Press(PhysicalKey.Space);
        Assert.Equal(0, rows.Opened);
        Assert.Contains("lastFailedAt 2026-12-28", Avalonia.Automation.AutomationProperties.GetName(rows));
    });

    [Fact]
    public void Columns_that_cannot_be_read_are_left_out_and_links_stay()
    {
        RecordColumn[] columns = [new("name", ColumnKind.Text), new("reason", ColumnKind.Text), new("at", ColumnKind.Date), new("until", ColumnKind.Date), new("job", ColumnKind.Ref)];
        Value date = new("2026-12-29 14:20");
        var fit = new RowColumns(columns, [new(null, [new(new string('a', 60)), new(null), date, date, new("job-1", Target: new RecordTarget("jobs", "job-1"))])]);
        Assert.Equal(0, fit.LeftOut(900));
        Assert.All(fit.Fit(900), w => Assert.True(w > 0));
        // The one without values goes first, and the last date after it.
        Assert.Equal([1], Gone(410));
        Assert.Equal([1, 3], Gone(300));
        // The dates that stay are whole.
        Assert.True(fit.Fit(300)[2] >= 16 * 7.2);
        // Whatever the width, the name and the link stay.
        Assert.Equal([1, 2, 3], Gone(60));
        int[] Gone(double width) { var w = fit.Fit(width); return [.. Enumerable.Range(0, w.Length).Where(i => w[i] == 0)]; }
    }

    // Links.

    [Fact]
    public Task An_entry_opens_in_Contents_drawer_and_Back_returns() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("tag");
        await Start(bed, "Changesets");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        await bed.Press(PhysicalKey.F8);
        var target = (EntryTarget)((ChangesSection)bed.List.Drawer.Pane!.Detail!.Sections[0]).Changes[0].Target!;
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Place == bed.Place && bed.Drawer.Pane?.Detail is not null, "the entry");
        Assert.Equal((target.Entry.Id, "en"), (bed.Drawer.Pane!.Detail!.Id, bed.Drawer.Pane.Detail.Locale));
        Assert.Equal("tag ", bed.Line.Text);
        Assert.Contains("Entry, opened from Changesets", bed.Texts(bed.Drawer));
        // Newer rows in the grid leave it there.
        bed.Place.Refresh();
        await bed.Until(() => bed.Window.Message == "Refreshed", "the refresh");
        Assert.Equal(target.Entry.Id, bed.Drawer.Current!.Id);
        // Back goes along the entry's own trail first.
        bed.Drawer.Follow(new(bed.Place.Table!.Id(3), "tag", "A tag"));
        await bed.Settle();
        await bed.Press(PhysicalKey.ArrowLeft, Bed.Alt);
        Assert.Same(bed.Place, bed.Window.Place);
        await bed.Press(PhysicalKey.ArrowLeft, Bed.Alt);
        Assert.Equal("changesets", bed.List.Listing.Key);
        Assert.Equal("cs-1000", bed.List.Drawer.Current!.Id);
        Assert.True(bed.Sheet.IsKeyboardFocusWithin);
        Assert.Null(bed.Find("Back to the place before"));
        // Choosing a row in Content ends the visit.
        await bed.Press(PhysicalKey.Digit1, Bed.Alt);
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Until(() => bed.Drawer.Current?.Type == "tag" && bed.Drawer.Pane?.Detail is not null, "the grid's own entry");
        Assert.DoesNotContain("opened from", bed.Texts(bed.Drawer));
    });

    [Fact]
    public Task An_entry_opens_although_Content_was_never_there() => TestApp.Run(async bed =>
    {
        await Start(bed, "Redirects");
        await bed.Press(PhysicalKey.O, Bed.Ctrl);
        await bed.Type("production");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "production" && bed.Window.Place is ListingPlace { Reading: false, Table: not null }, "production");
        // A row without a detail shows its own cells whole.
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Until(() => bed.List.Drawer.Pane?.Detail is not null, "the row");
        Assert.Contains(Cell(bed, 0, 0), Read(bed));
        Assert.Equal(0, bed.Pace.Count("record"));
        var g = bed.List.Grid;
        await bed.Click(g, g.LeftOf("to") + 20, 40, times: 2);
        await bed.Until(() => bed.Window.Place == bed.Place && bed.Drawer.Pane?.Detail is not null, "the entry");
        await bed.Until(() => bed.Place.Table is not null && !bed.Place.Busy, "the grid");
        Assert.Single(bed.Drawer.Trail);
        Assert.Contains("Entry, opened from Redirects", bed.Texts(bed.Drawer));
        await bed.Click(bed.Button("Back to the place before"));
        Assert.Equal("redirects", bed.List.Listing.Key);
    });

    [Fact]
    public Task A_record_opens_in_the_trail_and_can_be_shown_in_its_own_list() => TestApp.Run(async bed =>
    {
        await Start(bed, "Webhooks");
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        await bed.Press(PhysicalKey.Enter);
        var rows = Assert.IsType<RecordRows>(bed.Window.FocusManager!.GetFocusedElement());
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        Assert.Equal(2, rows.Selected);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.List.Drawer is { At: 1, Pane.Detail: not null }, "the job");
        Assert.Equal("jobs", bed.List.Drawer.Current!.Listing);
        Assert.Equal(0, bed.List.Grid.Selected);
        await bed.Press(PhysicalKey.ArrowLeft, Bed.Alt);
        Assert.Equal((0, "webhook-0"), (bed.List.Drawer.At, bed.List.Drawer.Current!.Id));
        Assert.Same(rows, bed.Window.FocusManager.GetFocusedElement());
        await bed.Press(PhysicalKey.ArrowRight, Bed.Alt);
        await bed.Click(bed.Button("Show in its list"));
        await bed.Until(() => bed.Window.Place is ListingPlace { Listing.Key: "jobs", Reading: false, Drawer: { Current.Id: not null, Pane.Detail: not null } }, "the jobs");
        Assert.Equal("job-2333", bed.List.Drawer.Current!.Id);
        await bed.Press(PhysicalKey.ArrowLeft, Bed.Alt);
        Assert.Equal("webhooks", bed.List.Listing.Key);
    });

    [Fact]
    public Task A_row_whose_texts_are_cut_opens() => TestApp.Run(async bed =>
    {
        await Start(bed, "Webhooks");
        bed.List.Grid.Select(1);
        await bed.Record();
        await bed.Press(PhysicalKey.Enter);
        var rows = (RecordRows)bed.Window.FocusManager!.GetFocusedElement()!;
        var tall = rows.Bounds.Height;
        await bed.Press(PhysicalKey.Space);
        Assert.Equal(0, rows.Opened);
        Assert.True(rows.Bounds.Height > tall + 40);
        await bed.Press(PhysicalKey.C, Bed.Ctrl);
        Assert.Contains("</body></html>", bed.Clipboard);
        await bed.Press(PhysicalKey.Space);
        Assert.Equal(tall, rows.Bounds.Height);
    });

    // The frame's promises hold here too.

    [Theory, InlineData("Changesets"), InlineData("Schema"), InlineData("Jobs"), InlineData("Webhooks")]
    public Task Shortcuts_mean_one_thing_and_everything_has_a_name(string listing) => TestApp.Run(async bed =>
    {
        await Start(bed, listing);
        await bed.Press(PhysicalKey.ArrowDown);
        await bed.Record();
        var keys = bed.Window.Commands.Where(c => c.CanRun && c.Keys is not null).SelectMany(c => c.Keys!.Split(", ")).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        foreach (var t in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(bed.Window).OfType<Tap>()) { Assert.False(string.IsNullOrWhiteSpace(Avalonia.Automation.AutomationProperties.GetName(t))); }
        Assert.StartsWith(bed.List.Table!.Title(0) + ", row 1 of ", bed.List.Grid.Describe());
        // Down goes through the whole page and stops at its end.
        await bed.Press(PhysicalKey.Enter);
        await bed.Press(PhysicalKey.ArrowDown, times: 400);
        Assert.True(bed.List.Drawer.IsKeyboardFocusWithin);
        var top = bed.Sheet.Top;
        await bed.Press(PhysicalKey.End, Bed.Ctrl);
        Assert.True(bed.Sheet.Top - top is >= 0 and <= 3, $"Down stopped at block {top}, and the end is at {bed.Sheet.Top}. The focus is on {Avalonia.Automation.AutomationProperties.GetName((Control)bed.Window.FocusManager!.GetFocusedElement()!)}");
        await bed.Press(PhysicalKey.F1);
        Assert.Contains("Next change that needs attention", bed.Texts(bed.Window.Overlays));
    });

    [Fact]
    public Task A_page_of_thousands_of_blocks_opens_at_once() => TestApp.Run(async bed =>
    {
        await Start(bed, "Jobs");
        var sheet = new Sheet();
        var window = new Window { Width = 600, Height = 700, Content = sheet };
        window.Show();
        sheet.Set(Enumerable.Range(0, 100_000).Select(i => new Block(30, (_, _) => new Border { Height = 20 + i % 5 * 10 })));
        await bed.Settle();
        Assert.InRange(sheet.Live, 10, 120);
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 100; i++) { sheet.ScrollTo(i * 30_000); sheet.UpdateLayout(); }
        Assert.True(watch.ElapsedMilliseconds < 2000, $"{watch.ElapsedMilliseconds} ms");
        // Up from the end comes to the start, whatever the heights were guessed to be.
        sheet.ScrollTo(3000);
        sheet.UpdateLayout();
        for (var i = 0; i < 400 && sheet.Top > 0; i++) { sheet.ScrollBy(-60); sheet.UpdateLayout(); }
        Assert.Equal(0, sheet.Top);
        window.Close();
    });
}
