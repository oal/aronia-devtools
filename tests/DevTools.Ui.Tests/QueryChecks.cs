using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia.Headless;
using Avalonia.Input;
using Xunit;

namespace Aronia.DevTools.Checks;

public class QueryChecks
{
    [Fact]
    public Task Every_row_matches_the_query() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("article status:changed author:\"Ines Moe\" words>=1000 -kind:news no:hero sort:-updatedAt");
        var (t, g) = (bed.Place.Table!, bed.Grid);
        Column C(string k) => t.Columns.First(c => c.Key == k);
        Assert.True(g.Count > 0);
        for (var v = 0; v < g.Count; v++)
        {
            var r = g.EntryAt(v);
            Assert.Equal("changed", t.Status(r));
            Assert.Equal("Ines Moe", C("author").Text(r));
            Assert.True(C("words").Number(r) >= 1000);
            Assert.NotEqual("news", C("kind").Text(r));
            Assert.Equal(Cell.Null, C("hero").State(r));
            Assert.True(v == 0 || C("updatedAt").Number(g.EntryAt(v - 1)) >= C("updatedAt").Number(r));
        }
        Assert.Equal($"{g.Count:N0} of 3,000", bed.Place.Summary);
    });

    [Fact]
    public Task Tab_completes_types_fields_and_values() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Replace("docP");
        await bed.Press(PhysicalKey.Tab);
        Assert.Equal("docPage ", bed.Line.Text);
        await bed.Until(() => bed.Place.Table?.Type.Key == "docPage", "docPage");
        await bed.Type("auth");
        await bed.Press(PhysicalKey.Tab);
        Assert.Equal("docPage author:", bed.Line.Text);
        await bed.Type("ines m");
        // A space ends the word, so the value is completed from what was typed before it.
        await bed.Press(PhysicalKey.Backspace, times: 2);
        await bed.Press(PhysicalKey.Tab);
        Assert.StartsWith("docPage author:\"Ines ", bed.Line.Text);
        Assert.True(bed.Line.HasFocus);
    });

    [Fact]
    public Task A_list_quotes_each_value_by_itself() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Replace("article author:\"Ines Moe\",");
        await bed.Until(() => bed.Line.Suggestions.Count > 1, "suggestions");
        var second = bed.Line.Suggestions.First(s => s.Term.Contains(' ') && !s.Term.EndsWith(",\"Ines Moe\"")).Term;
        Assert.Matches("^author:\"Ines Moe\",\"[^\"]+\"$", second);
        var table = bed.Place.Table!;
        var one = Query.Run(table, "author:\"Ines Moe\"").Rows.Length;
        Assert.True(Query.Run(table, second).Rows.Length > one);
    });

    [Fact]
    public Task Arrows_choose_a_suggestion_and_Enter_takes_it() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Replace("article status:");
        var second = bed.Line.Suggestions[1].Term;
        await bed.Press(PhysicalKey.ArrowDown, times: 2);
        Assert.Equal(1, bed.Line.Chosen);
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal($"article {second} ", bed.Line.Text);
        Assert.True(bed.Line.HasFocus);
        await bed.Press(PhysicalKey.Enter);
        Assert.True(bed.Grid.IsFocused);
    });

    [Fact]
    public Task Completing_in_the_middle_keeps_what_follows() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Replace("article sta library");
        for (var i = 0; i < " library".Length; i++) { await bed.Press(PhysicalKey.ArrowLeft); }
        await bed.Press(PhysicalKey.Tab);
        Assert.Equal("article status: library", bed.Line.Text);
        await bed.Type("changed");
        Assert.Equal("article status:changed library", bed.Line.Text);
    });

    [Fact]
    public Task Up_recalls_earlier_queries_while_the_line_is_unedited() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        foreach (var q in (string[])["article words>3000", "tag garden"]) { await bed.Replace(q); await bed.Press(PhysicalKey.Enter); await bed.Until(() => !bed.Place.Busy, q); }
        await bed.Press(PhysicalKey.K, Bed.Ctrl);
        await bed.Press(PhysicalKey.A, Bed.Ctrl);
        await bed.Press(PhysicalKey.Delete);
        await bed.Press(PhysicalKey.ArrowUp);
        Assert.Equal("tag garden ", bed.Line.Text);
        await bed.Press(PhysicalKey.ArrowUp);
        Assert.Equal("article words>3000 ", bed.Line.Text);
        await bed.Press(PhysicalKey.ArrowDown);
        Assert.Equal("tag garden ", bed.Line.Text);
        await bed.Type("st");
        await bed.Press(PhysicalKey.ArrowUp);
        Assert.Equal("tag garden st", bed.Line.Text);
    });

    [Fact]
    public Task Shortcuts_move_between_the_line_and_the_grid() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        Assert.True(bed.Grid.IsFocused);
        await bed.Press(PhysicalKey.L, Bed.Ctrl);
        Assert.True(bed.Line.HasFocus);
        await bed.Press(PhysicalKey.Escape);
        Assert.True(bed.Grid.IsFocused);
        await bed.Press(PhysicalKey.K, Bed.Ctrl);
        Assert.True(bed.Line.HasFocus);
    });

    [Theory]
    [InlineData("article wrds>2", "article has no field 'wrds'")]
    [InlineData("article sort:-nothing", "article has no field 'nothing'")]
    [InlineData("article words>many", "'many' isn't a value words can be compared with")]
    [InlineData("artcle status:draft", "There is no type 'artcle'")]
    public Task Mistakes_are_named_and_the_rows_stay(string query, string problem) => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Go("article kind:guide");
        await bed.Press(PhysicalKey.L, Bed.Ctrl);
        await bed.Press(PhysicalKey.A, Bed.Ctrl);
        // At once, as when it is pasted. Typed, the half of it before the operator is a search that may be answered first, and has no rows.
        bed.Window.KeyTextInput(query);
        // The query is answered on another thread.
        await bed.Until(() => bed.Place.Summary.Contains(problem, StringComparison.Ordinal), "the problem");
        Assert.True(bed.Grid.Count > 0);
    });

    [Fact]
    public Task Half_a_type_is_no_mistake_while_it_is_typed() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Replace("land");
        Assert.DoesNotContain("no type", bed.Place.Summary);
        Assert.Equal("landingPage", bed.Line.Suggestions[0].Term);
    });

    [Fact]
    public void A_word_ends_at_a_space_that_is_not_in_quotes()
    {
        Assert.Equal((8, 25), Suggest.Word("article author:\"Ines Moe\" x", 20));
        Assert.Equal((8, 8), Suggest.Word("article ", 8));
    }

    [Fact]
    public async Task One_run_at_a_time_and_only_the_newest_question_waits()
    {
        var content = new DemoContent(3000);
        var table = new DemoTable(content["article"], content["article"].Info, null, int.MaxValue);
        table.Advance(3000, 3000);
        List<string> answered = [];
        await TestApp.Run(async bed =>
        {
            var runner = new Runner((q, a) => answered.Add(q.Text)) { Small = 0 };
            for (var i = 0; i <= 50; i++) { runner.Ask(new(table, $"words>{i}", new HashSet<string>(), false)); }
            await bed.Until(() => !runner.Busy, "the runs");
            Assert.Equal(1, runner.MostAtOnce);
            Assert.Equal(["words>50"], answered);
            // Newer data for the same line shows each time, but a new line does not wait for it.
            for (var i = 0; i < 5; i++) { runner.Ask(new(table, "words>50", new HashSet<string>(), true)); }
            runner.Ask(new(table, "words>60", new HashSet<string>(), false));
            await bed.Until(() => !runner.Busy, "the last run");
            Assert.Equal("words>60", answered[^1]);
            Assert.Equal(1, runner.MostAtOnce);
        });
    }
}
