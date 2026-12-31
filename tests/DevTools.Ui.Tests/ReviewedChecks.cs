using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Input;
using Xunit;
using static Aronia.DevTools.Checks.EditChecks;

namespace Aronia.DevTools.Checks;

/// <summary>Reviews inside the list of content, when something else happens between the button and the answer.</summary>
public class ReviewedChecks
{
    private static NewPage Form(Bed bed) => NewChecks.Form(bed);
    private static BulkPane Bulk(Bed bed) => bed.Place.Bulk!;
    private static ReviewedCall Call(Bed bed) => bed.Place.Reviewing;
    private static int Asked(Bed bed, string what) => bed.Pace.Asked.Count(a => a == what);
    private static string? Cell(Bed bed, int row, string key) => bed.Place.Table!.Columns.First(c => c.Key == key).Text(row);
    private static string Heading(Bed bed) => Form(bed).Editor("heading")!.Text.Text ?? "";

    private static async Task Begin(Bed bed, string text)
    {
        await NewChecks.List(bed);
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        await bed.Type(text);
    }

    private static async Task Lose(Bed bed)
    {
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await NewChecks.Agreed(bed);
        bed.Pace.Throw["run:entries.create"] = new InvalidOperationException("The connection closed.");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Call(bed).Outcome is not null, "the outcome");
        bed.Pace.Throw.Clear();
        await bed.Press(PhysicalKey.Escape);
    }

    [Fact]
    public Task Ask_again_asks_for_what_was_sent_and_not_for_a_later_review() => TestApp.Run(async bed =>
    {
        await BulkChecks.List(bed);
        await BulkChecks.Field(bed, "words", 3);
        var rows = bed.Grid.Picked();
        await bed.Type("7");
        await bed.Press(PhysicalKey.Enter);
        await BulkChecks.Agreed(bed);
        Saves(bed).LoseNext = true;
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Call(bed).Outcome is not null, "the outcome");
        await bed.Press(PhysicalKey.Escape);
        Bulk(bed).Editor!.Text.Text = "8";
        await bed.Click(bed.Button("Review the change"));
        await bed.Until(() => Call(bed).Review is not null, "the second review");
        // It is looked at, and not agreed to.
        await bed.Press(PhysicalKey.Escape);
        var runs = Asked(bed, "run:plans.apply");
        await bed.Click(bed.Button("Ask again"));
        await bed.Until(() => Asked(bed, "run:plans.apply") > runs && Call(bed).Stage == Stage.Input && !bed.Place.Busy, "the answer");
        await bed.Until(() => Cell(bed, bed.Grid.Picked()[0], "words") is "7" or "8", "the list");
        Assert.Equal("7", Cell(bed, bed.Grid.Picked()[0], "words"));
        Assert.Equal(rows.Length, bed.Grid.PickedCount);
        Assert.Null(Call(bed).Unanswered);
    });

    [Fact]
    public Task Signing_in_again_does_not_forget_that_an_answer_was_lost() => TestApp.Run(async bed =>
    {
        await Begin(bed, "Lanterns");
        await Lose(bed);
        Assert.NotNull(Call(bed).Unanswered);
        bed.Window.SignIn();
        await bed.Until(() => bed.Window.Workspace is not null && bed.Place.Table is not null && !bed.Place.Busy, "the same host");
        await bed.Press(PhysicalKey.N, Bed.Ctrl);
        Assert.Equal("Lanterns", Heading(bed));
        await bed.Press(PhysicalKey.S, Bed.Ctrl);
        await NewChecks.Agreed(bed);
        Assert.Contains("had no answer, and may have been carried out", bed.Texts(Call(bed).Review!));
    });

    /// <summary>The connection breaks after the call has gone.</summary>
    private sealed class Breaks : HeldPace
    {
        public override async Task Wait(string what, string about, CancellationToken ct)
        {
            await base.Wait(what, about, ct);
            if ((what, about) == ("run", "entries.create")) { throw new InvalidOperationException("The connection closed."); }
        }
    }

    [Fact]
    public Task The_name_on_production_is_for_the_review_that_was_shown() => TestApp.Run(async bed =>
    {
        await BulkChecks.List(bed);
        var last = Last(bed);
        await BulkChecks.Field(bed, "words", 3);
        var changed = bed.Place.Table!.Id(bed.Grid.Picked()[1]);
        await bed.Type("7");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Card(bed)?.Chosen is not null, "the card");
        await bed.Type("production");
        await Agree(bed);
        await BulkChecks.Agreed(bed);
        Saves(bed).Colleague(last.Id, changed, "words", "555");
        await bed.Click(Call(bed).Review!.Agree);
        await bed.Until(() => Call(bed).Outcome?.Again?.Allowed == true, "the change");
        await bed.Click(Call(bed).Outcome!.Again!);
        await BulkChecks.Reviewed(bed);
        // It shows something else now.
        Assert.NotNull(Call(bed).Review!.Name_);
        Assert.False(Call(bed).Review!.Agree.Allowed);
    }, environment: DemoEnvironments.Production);

    /// <summary>Shows the first rows of a table in another order or number, as newer data does.</summary>
    private static void Newer(Bed bed, params int[] rows) =>
        bed.Grid.Show(bed.Place.Table!, null, new(new(rows, [], null, false, null, 0, 0), new Facet?[bed.Place.Table!.Columns.Count], new bool[bed.Place.Table!.Columns.Count]), keep: true);

    [Theory]
    [InlineData(new[] { 10, 11, 12 }, new[] { 20, 21, 12 })]
    [InlineData(new[] { 10, 11, 12 }, new[] { 10, 20, 21, 22 })]
    [InlineData(new[] { 10, 11, 12, 13 }, new[] { 10, 20, 12, 13, 11 })]
    [InlineData(new[] { 10, 11, 12, 13 }, new[] { 13, 20, 21, 10, 11 })]
    [InlineData(new[] { 10, 11, 12, 13 }, new[] { 10, 20, 11, 30, 31 })]
    public Task Newer_rows_are_never_picked(int[] before, int[] after) => TestApp.Run(async bed =>
    {
        await BulkChecks.List(bed, "article");
        Newer(bed, before);
        bed.Grid.Select(0);
        bed.Grid.Select(before.Length - 1, extend: true);
        Newer(bed, after);
        Assert.Empty(bed.Grid.Picks ? bed.Grid.Picked().Except(before) : []);
        Assert.Equal(before.Intersect(after).Order(), bed.Grid.Picks ? bed.Grid.Picked().Order() : before.Intersect(after).Order());
    });

    [Fact]
    public Task Rows_that_come_back_do_not_undo_what_the_person_picks() => TestApp.Run(async bed =>
    {
        await BulkChecks.List(bed, "article");
        bed.Grid.Toggle(1);
        bed.Grid.Toggle(3);
        bed.Grid.Toggle(400);
        var last = Last(bed);
        var before = bed.Pace.Tables.Count;
        ((Parts)bed.Pace).Slow = true;
        bed.Window.Changesets.Use(last);
        await bed.Until(() => bed.Pace.Tables.Count > before, "the table");
        var table = bed.Pace.Tables[^1];
        await bed.Until(() => bed.Grid.Table == table && bed.Grid.PickedCount == 2, "the first rows");
        bed.Grid.Toggle(3);
        bed.Grid.Toggle(5);
        var mine = bed.Grid.Picked();
        table.Advance(table.Total, table.Total);
        await bed.Until(() => table.Loading.Complete && !bed.Place.Busy, "the rest");
        await bed.Rest(200);
        Assert.Equal(mine, bed.Grid.Picked());
    }, pace: new Parts());

    /// <summary>The second table comes a part at a time.</summary>
    private sealed class Parts : HeldPace
    {
        public bool Slow { get; set; }

        public override Task Load(DemoTable table, bool slow, CancellationToken ct)
        {
            Tables.Add(table);
            var all = Slow ? 100 : table.Total;
            table.Advance(all, all);
            return Task.CompletedTask;
        }
    }
}
