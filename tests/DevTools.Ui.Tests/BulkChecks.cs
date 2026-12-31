using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;
using Xunit;
using static Aronia.DevTools.Checks.EditChecks;

namespace Aronia.DevTools.Checks;

/// <summary>Picking rows in the grid, and setting one field in the entries.</summary>
public class BulkChecks
{
    internal static BulkPane Bulk(Bed bed) => bed.Place.Bulk!;
    internal static ReviewedCall Call(Bed bed) => bed.Place.Reviewing;
    private static Tap Choice(Bed bed, string name) => bed.Window.Overlays.GetVisualDescendants().OfType<Tap>().First(t => Avalonia.Automation.AutomationProperties.GetName(t) == name);
    private static Guid[] Picked(Bed bed) => [.. bed.Grid.Picked().Select(bed.Place.Table!.Id)];
    private static string? Cell(Bed bed, Guid id, string key) { var t = bed.Place.Table!; return t.Columns.First(c => c.Key == key).Text(t.RowOf(id)!.Value); }

    internal static async Task List(Bed bed, string query = "article has:publishedOn")
    {
        await bed.Ready();
        Saves(bed).Surprises = false;
        await bed.Go(query);
        bed.Grid.Focus();
    }

    /// <summary>Picks the first rows and opens the pane on a field.</summary>
    internal static async Task Field(Bed bed, string key, int rows)
    {
        bed.Grid.Select(0);
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift, rows - 1);
        while (bed.Grid.SelectedColumn!.Key != key) { bed.Grid.Select(bed.Grid.Selected, bed.Grid.SelectedLane + 1, extend: true); }
        await bed.Press(PhysicalKey.F2);
        Assert.Equal(key, Bulk(bed).Field?.Key);
    }

    [Fact]
    public Task Entries_that_leave_the_list_are_no_longer_picked() => TestApp.Run(async bed =>
    {
        // What is changed isn't published any more.
        await List(bed, "article status:published");
        await Field(bed, "words", 3);
        await bed.Type("7");
        await bed.Press(PhysicalKey.Enter);
        await Agreed(bed);
        await bed.Press(PhysicalKey.Enter);
        await Done(bed);
        await bed.Until(() => !bed.Place.Busy && !bed.Grid.Picks, "the list");
        Assert.Contains("3 of the 3 picked entries aren't in this list now", bed.Texts(bed.Window));
        // The row that the grid is on now was never chosen for this.
        Assert.Null(bed.Find("Review the change"));
        Assert.Contains("words is set in 3 entries", bed.Texts(Bulk(bed)));
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal(1, bed.Pace.Count("check"));
    });

    internal static Task Reviewed(Bed bed) => bed.Until(() => Call(bed).Review is not null, "the review. The pane says: " + Bulk(bed).Said);
    internal static async Task Agreed(Bed bed) { await Reviewed(bed); await bed.Until(() => Call(bed).Review!.Agree is { Allowed: true, Opacity: 1 }, "the button"); }
    private static Task Done(Bed bed) => bed.Until(() => Bulk(bed).Said.Contains(" is set in "), "the end. The page says: " + Call(bed).Outcome?.Heading);

    [Fact]
    public Task With_the_keyboard_alone() => TestApp.Run(async bed =>
    {
        await List(bed);
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift, 3);
        Assert.StartsWith("4 of ", bed.Place.Summary);
        while (bed.Grid.SelectedColumn!.Key != "words") { await bed.Press(PhysicalKey.ArrowRight, Bed.Shift); }
        var ids = Picked(bed);
        await bed.Press(PhysicalKey.F2);
        Assert.Equal("words", Bulk(bed).Field?.Key);
        await bed.Type("7");
        await bed.Press(PhysicalKey.Enter);
        await Reviewed(bed);
        // Nothing is written before the review, which says that the call makes the changeset.
        Assert.Null(bed.Window.Changesets.Current);
        Assert.Contains($"In a new changeset, \"{EditTarget.NewTitle}\"", bed.Texts(Call(bed).Review!));
        // The key that went on to the review doesn't agree to it.
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal(Stage.Review, Call(bed).Stage);
        await Agreed(bed);
        await bed.Press(PhysicalKey.Enter);
        await Done(bed);
        await bed.Until(() => bed.Window.Changesets.CurrentName == EditTarget.NewTitle && !bed.Place.Busy && bed.Grid.PickedCount == 4, "the list");
        Assert.Equal($"words is set in 4 entries, in {EditTarget.NewTitle}.", Bulk(bed).Said);
        Assert.Equal(ids, Picked(bed));
        Assert.All(ids, id => Assert.Equal("7", Cell(bed, id, "words")));
        Assert.Equal("article has:publishedOn", bed.Line.Text.Trim());

        // The second one goes to the same changeset, and only refreshes the list.
        await Over(bed, "8");
        await bed.Press(PhysicalKey.Enter);
        await Agreed(bed);
        Assert.Contains($"In the changeset \"{EditTarget.NewTitle}\"", bed.Texts(Call(bed).Review!));
        await bed.Press(PhysicalKey.Enter);
        await Done(bed);
        await bed.Until(() => !bed.Place.Busy && Cell(bed, ids[0], "words") == "8", "the list");
        Assert.Equal(ids, Picked(bed));
        // Escape goes back to the grid, then closes the pane, and then clears the selection.
        await bed.Press(PhysicalKey.Escape);
        Assert.True(bed.Grid.IsFocused);
        await bed.Press(PhysicalKey.Escape);
        Assert.Null(bed.Place.Bulk);
        await bed.Press(PhysicalKey.Escape);
        Assert.False(bed.Grid.Picks);
    });

    [Theory]
    [InlineData(4, "kind"), InlineData(200, "kind"), InlineData(200, "words")]
    public Task The_review_sums_it_up_before_the_entries(int count, string field) => TestApp.Run(async bed =>
    {
        await List(bed);
        await Field(bed, field, count);
        Bulk(bed).Editor!.Text.Text = field == "kind" ? "guide" : "7";
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await Agreed(bed);
        var view = Call(bed).Review!;
        double At(string text) => view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().First(t => t.IsEffectivelyVisible && t.Text == text).TranslatePoint(new(0, 0), view)!.Value.Y;
        // All of it is in sight without scrolling, however many entries there are.
        double[] order = [At("Field"), At("New value"), At("Entries that change"), At("Values that are replaced"), At("Entries"), view.Agree.TranslatePoint(new(0, 0), view)!.Value.Y];
        Assert.Equal(order.Order(), order);
    });

    [Fact]
    public Task With_the_mouse_alone() => TestApp.Run(async bed =>
    {
        await List(bed);
        double Y(int row) => bed.Grid.Head + (row + .5) * bed.Grid.RowHeight;
        await bed.Drag(bed.Grid, new(80, Y(1)), new(80, Y(5)));
        Assert.Equal(5, bed.Grid.PickedCount);
        var ids = Picked(bed);
        await bed.Click(bed.Button("Set a field"));
        // The heading was under the pointer, and the person wants another field.
        await bed.Click(Bulk(bed).FieldChoice);
        await bed.Click(Choice(bed, "kind"));
        await bed.Click(bed.Button("kind: choose"));
        await bed.Click(Choice(bed, "guide"));
        await bed.Click(bed.Button("Review the change"));
        await Agreed(bed);
        await bed.Click(Call(bed).Review!.Agree);
        await Done(bed);
        await bed.Until(() => !bed.Place.Busy && bed.Grid.PickedCount == 5, "the list");
        Assert.All(ids, id => Assert.Equal("guide", Cell(bed, id, "kind")));
        await bed.Click(bed.Button("Clear the selection"));
        Assert.False(bed.Grid.Picks);
        await bed.Click(bed.Button("Close without"));
        Assert.Null(bed.Place.Bulk);
    });

    [Fact]
    public Task Rows_are_picked_one_by_one() => TestApp.Run(async bed =>
    {
        await List(bed);
        await bed.Press(PhysicalKey.Space, Bed.Ctrl);
        Assert.True(bed.Grid.Picks);
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        await bed.Press(PhysicalKey.Space, Bed.Ctrl);
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        Assert.Equal([0, 2], bed.Grid.Picked().Select(r => Enumerable.Range(0, 9).First(v => bed.Grid.EntryAt(v) == r)));
        // A range joins them.
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift, 2);
        Assert.Equal(5, bed.Grid.PickedCount);
        await bed.Press(PhysicalKey.ArrowUp);
        await bed.Press(PhysicalKey.Space, Bed.Ctrl);
        Assert.Equal(4, bed.Grid.PickedCount);
        Assert.Contains("4 rows picked", bed.Grid.Describe());
        // Ctrl and a click pick one row more. On a reference they follow it, as before.
        double Y(int row) => bed.Grid.Head + (row + .5) * bed.Grid.RowHeight;
        await bed.Click(bed.Grid, 80, Y(8), modifiers: Bed.Ctrl);
        Assert.Equal(5, bed.Grid.PickedCount);
        // A refresh keeps them, and another query doesn't.
        var ids = Picked(bed);
        await bed.Press(PhysicalKey.F5);
        await bed.Answered();
        Assert.Equal(ids, Picked(bed));
        // A click without a key picks that row alone.
        await bed.Click(bed.Grid, 80, Y(3));
        Assert.False(bed.Grid.Picks);
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift, 2);
        await bed.Go("article status:draft");
        Assert.False(bed.Grid.Picks);
    });

    [Fact]
    public Task Too_many_say_why_and_a_field_that_cant_be_set_does_too() => TestApp.Run(async bed =>
    {
        await List(bed, "article");
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift, 499);
        Assert.Equal("500 of 3,000 selected", bed.Place.Summary);
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift);
        Assert.Contains("At most 500 entries can be changed together, and 501 are chosen.", bed.Place.Summary);
        await bed.Press(PhysicalKey.F2);
        Assert.Null(bed.Place.Bulk);
        Assert.StartsWith("At most 500", bed.Window.Message);
        await bed.Press(PhysicalKey.ArrowUp, Bed.Shift);
        await bed.Press(PhysicalKey.F2);
        await bed.Click(Bulk(bed).FieldChoice);
        await bed.Click(Choice(bed, "body"));
        Assert.StartsWith("Rich text", bed.Window.Message);
        Assert.NotEqual("body", Bulk(bed).Field?.Key);
        await bed.Press(PhysicalKey.Escape);
        // The pane follows what is picked.
        await bed.Press(PhysicalKey.Escape);
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift);
        Assert.Contains("At most 500", bed.Texts(Bulk(bed)));
        Assert.Null(bed.Find("Review the change"));
    });

    [Fact]
    public Task An_untouched_value_is_no_null() => TestApp.Run(async bed =>
    {
        await List(bed);
        await Field(bed, "words", 3);
        await bed.Press(PhysicalKey.Enter);
        Assert.StartsWith("Write a value first", Bulk(bed).Said);
        Assert.Equal(0, bed.Pace.Count("check"));
        await bed.Click(bed.Button("Set words to null"));
        Assert.Contains("This takes the value away in 3 entries.", bed.Texts(Bulk(bed)));
        await bed.Press(PhysicalKey.Enter);
        await Reviewed(bed);
        // What isn't a number stays in the pane.
        await bed.Press(PhysicalKey.Escape);
        await bed.Type("seven");
        await bed.Press(PhysicalKey.Enter);
        Assert.Null(Call(bed).Review);
        Assert.NotEqual("", Bulk(bed).Editor!.Error);
        Assert.Equal(1, bed.Pace.Count("check"));
    });

    [Fact]
    public Task Entries_that_cant_be_part_are_taken_out_with_one_click() => TestApp.Run(async bed =>
    {
        await List(bed);
        await Field(bed, "words", 6);
        var ids = Picked(bed);
        Saves(bed).RefuseEntry = ids[2];
        await bed.Type("7");
        await bed.Press(PhysicalKey.Enter);
        await Reviewed(bed);
        Assert.False(Call(bed).Review!.Agree.IsVisible);
        Saves(bed).RefuseEntry = null;
        await bed.Click(bed.Button("Take it out and check again"));
        await Agreed(bed);
        Assert.Contains("Set words in 5 entries", bed.Texts(Call(bed).Review!));
        Assert.Equal(5, bed.Grid.PickedCount);
        await bed.Press(PhysicalKey.Enter);
        await Done(bed);
        await bed.Until(() => !bed.Place.Busy && bed.Grid.PickedCount == 5, "the list");
        Assert.NotEqual("7", Cell(bed, ids[2], "words"));
        Assert.Equal("7", Cell(bed, ids[3], "words"));
    });

    [Fact]
    public Task The_check_and_the_run_can_be_stopped() => TestApp.Run(async bed =>
    {
        await List(bed);
        await Field(bed, "words", 3);
        await bed.Type("7");
        bed.Pace.Hold.Add("check");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Pace.Held == 1, "the check");
        Assert.Contains("Reading 3 entries once more", bed.Texts(Bulk(bed)));
        // The button to stop has the keyboard.
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal((Stage.Input, "Stopped. Nothing was changed."), (Call(bed).Stage, Bulk(bed).Said));
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Settle();
        Assert.Null(Call(bed).Review);

        await bed.Press(PhysicalKey.Enter);
        await Agreed(bed);
        bed.Pace.Throw["run"] = new OperationCanceledException();
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Message.StartsWith("Stopped"), "the end");
        Assert.Equal("Stopped. Nothing was changed.", bed.Window.Message);
        // The review still holds.
        Assert.Equal(Stage.Review, Call(bed).Stage);
        bed.Pace.Throw.Clear();
        await Agreed(bed);
        await bed.Press(PhysicalKey.Enter);
        await Done(bed);
    });

    [Fact]
    public Task A_change_since_the_review_and_a_lost_answer() => TestApp.Run(async bed =>
    {
        await List(bed);
        await Field(bed, "words", 3);
        var ids = Picked(bed);
        await bed.Type("7");
        await bed.Press(PhysicalKey.Enter);
        await Agreed(bed);
        // A colleague has to have the changeset too.
        await bed.Press(PhysicalKey.Enter);
        await Done(bed);
        await bed.Until(() => !bed.Place.Busy && bed.Grid.PickedCount == 3, "the list");
        await Over(bed, "9");
        await bed.Press(PhysicalKey.Enter);
        await Agreed(bed);
        Saves(bed).Colleague(bed.Window.Changesets.Current!.Id, ids[1], "words", "555");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Call(bed).Outcome is not null, "the outcome");
        Assert.Contains("nothing was changed", Call(bed).Outcome!.Heading);
        await bed.Click(Call(bed).Outcome!.Again!);
        await bed.Until(() => Call(bed).Outcome?.Again?.Allowed == true, "the button");
        await bed.Click(Call(bed).Outcome!.Again!);
        await Agreed(bed);
        Assert.Contains(Call(bed).Review!.Review.Preview.Sections.OfType<ChangesSection>().Single().Changes, c => c.Fields[0].Published == "555");

        Saves(bed).LoseNext = true;
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Call(bed).Outcome is not null, "the outcome");
        Assert.Equal("It may have been carried out", Call(bed).Outcome!.Heading);
        // It can be left, and asked about later.
        await bed.Press(PhysicalKey.Escape);
        Assert.Equal("Set words in 3 entries", Call(bed).Unanswered);
        await bed.Click(bed.Button("Ask again"));
        await Done(bed);
        await bed.Until(() => !bed.Place.Busy && Cell(bed, ids[1], "words") == "9", "the list");
        Assert.Null(Call(bed).Unanswered);
    });

    [Fact]
    public Task Text_that_isnt_saved_is_asked_about() => TestApp.Run(async bed =>
    {
        await Open(bed);
        await Edit(bed, "words");
        await Over(bed, "44");
        bed.Grid.Focus();
        await Field(bed, "words", 3);
        await bed.Type("7");
        await bed.Press(PhysicalKey.Enter);
        Assert.EndsWith("has something in words that isn't saved.", Bulk(bed).Said);
        Assert.Equal(0, bed.Pace.Count("check"));
        await bed.Click(bed.Button("Leave it out"));
        await Reviewed(bed);
        Assert.Contains("Set words in 2 entries", bed.Texts(Call(bed).Review!));
        await bed.Press(PhysicalKey.Escape);
        await bed.Press(PhysicalKey.Escape);
        await Field(bed, "words", 3);
        await bed.Click(bed.Button("Review the change"));
        await bed.Click(bed.Button("Show it"));
        await Read(bed);
        Assert.Null(bed.Place.Bulk);
        Assert.Contains("Not saved: words", Bar(bed));
    });

    [Fact]
    public Task On_production_every_review_asks_for_the_name() => TestApp.Run(async bed =>
    {
        await List(bed);
        var last = Last(bed);
        await Field(bed, "words", 3);
        var ids = Picked(bed);
        await bed.Type("7");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Card(bed)?.Chosen is not null, "the card");
        await bed.Type("production");
        await Agree(bed);
        await Reviewed(bed);
        Assert.Equal(last.Id, bed.Window.Changesets.Current?.Id);
        // The name on the card was for the changeset. Nobody had seen the entries then.
        Assert.NotNull(Call(bed).Review!.Name_);
        Assert.False(Call(bed).Review!.Agree.Allowed);
        Call(bed).Review!.Name_!.Focus();
        await bed.Type("production");
        await Agreed(bed);
        // No key agrees to it.
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal(Stage.Review, Call(bed).Stage);
        await bed.Click(Call(bed).Review!.Agree);
        await Done(bed);
        await bed.Until(() => !bed.Place.Busy && bed.Grid.PickedCount == 3, "the list");
        Assert.All(ids, id => Assert.Equal("7", Cell(bed, id, "words")));

        // The next one has no card, and its review asks too.
        await Over(bed, "8");
        await bed.Press(PhysicalKey.Enter);
        await Reviewed(bed);
        Assert.Null(Card(bed));
        await bed.Until(() => Call(bed).Review!.Name_ is not null, "the name");
        Call(bed).Review!.Name_!.Focus();
        await bed.Type("production");
        await Agreed(bed);
        await bed.Click(Call(bed).Review!.Agree);
        await bed.Until(() => Call(bed).Stage == Stage.Input && !bed.Place.Busy && Cell(bed, ids[0], "words") == "8", "the list");
    }, environment: DemoEnvironments.Production);

    [Fact]
    public Task Another_choice_ends_a_check_and_a_review() => TestApp.Run(async bed =>
    {
        await List(bed);
        await Field(bed, "words", 3);
        await bed.Type("7");
        bed.Pace.Hold.Add("check");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Pace.Held == 1, "the check");
        bed.Grid.Focus();
        await bed.Press(PhysicalKey.ArrowDown, Bed.Shift);
        Assert.Equal(Stage.Input, Call(bed).Stage);
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await bed.Settle();
        Assert.Null(Call(bed).Review);
        // What is written stays with the pane, and goes with the type.
        Assert.Equal("7", Bulk(bed).Editor!.Text.Text);
        await bed.Press(PhysicalKey.F2);
        await bed.Press(PhysicalKey.Enter);
        await Reviewed(bed);
        bed.Window.Run("Go to author");
        await bed.Answered();
        Assert.Null(Call(bed).Review);
        Assert.Null(bed.Place.Bulk);
        Assert.True(bed.Line.IsEffectivelyVisible);
    });
}
