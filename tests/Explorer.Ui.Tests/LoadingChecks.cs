using Aronia.Explorer.Core;
using Aronia.Explorer.Demo;
using Avalonia.Input;
using Xunit;

namespace Aronia.Explorer.Checks;

/// <summary>Reading that takes minutes: what is asked for first, pauses, and entries that can't be read.</summary>
public class LoadingChecks
{
    private static async Task<DemoTable> Open(Bed bed, string type)
    {
        await bed.Ready();
        await bed.Go(type);
        await bed.Until(() => bed.Grid.Table?.Type.Key == type, type);
        return (DemoTable)bed.Place.Table!;
    }

    [Fact]
    public Task The_rows_on_the_screen_are_asked_for_first() => TestApp.Run(async bed =>
    {
        var table = await Open(bed, "article");
        table.Advance(3000, 0);
        await bed.Until(() => table.Preferred.Contains(0), "the first page");
        bed.Grid.Focus();
        // While the page moves, nothing is asked for.
        await bed.Press(PhysicalKey.PageDown);
        var before = table.Preferred;
        for (var i = 0; i < 10; i++) { bed.Grid.ScrollTo(0, 2000 + i * 500); Assert.Same(before, table.Preferred); }
        var top = bed.Grid.EntryAt((int)(bed.Grid.ScrollY / bed.Grid.RowHeight));
        await bed.Until(() => table.Preferred.Contains(top), "the page that is looked at");
        table.Advance(3000, table.Preferred.Count);
        Assert.Equal(Cell.Pending, table.Columns[3].State(0));
        Assert.NotEqual(Cell.Pending, table.Columns[3].State(top));
        // A new query shows other rows.
        await bed.Go("article sort:-updatedAt");
        var first = bed.Grid.EntryAt(0);
        await bed.Until(() => table.Preferred.Contains(first), "the rows of the new query");
        // What is read isn't asked for again.
        table.Advance(3000, 3000);
        await bed.Until(() => table.Loading.Complete && !bed.Place.Busy, "the end");
        var last = table.Preferred;
        bed.Grid.ScrollTo(0, 30_000);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        await bed.Settle();
        Assert.Same(last, table.Preferred);
    }, new HeldPace { Loads = false });

    [Fact]
    public Task A_pause_says_when_reading_goes_on() => TestApp.Run(async bed =>
    {
        var table = await Open(bed, "letter");
        table.Advance(5000, 1900);
        table.WaitUntil(DateTimeOffset.UtcNow.AddSeconds(20));
        await bed.Until(() => bed.Place.Summary.Contains("1,900 of 5,000 read, goes on in"), "the pause");
        var said = bed.Place.Summary;
        // Nothing comes from the host now, and the time still goes down.
        await bed.Until(() => bed.Place.Summary != said, "a second later");
        Assert.Matches(@"goes on in 1\d s$", bed.Place.Summary);
        table.WaitUntil(null);
        table.Advance(5000, 5000);
        await bed.Until(() => bed.Place.Summary == "5,000 entries", "the end");
    }, new HeldPace { Loads = false });

    [Fact]
    public Task Entries_that_cannot_be_read_are_counted_and_look_different() => TestApp.Run(async bed =>
    {
        await Open(bed, "recipe");
        await bed.Until(() => bed.Place.Summary == "240 entries, the fields of 5 couldn't be read", "the count");
        bed.Grid.Select(6, 2);
        Assert.EndsWith("minutes: couldn't be read", bed.Grid.Describe());
        await bed.Go("recipe minutes>100000");
        Assert.Equal("No entry matches", bed.Place.Notice!.Heading);
        Assert.Contains("5 entries are undecided because their fields couldn't be read", bed.Texts(bed.Place.Notice));
    });

    [Fact]
    public Task Types_without_a_count_get_one_from_their_table() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        Assert.Equal("", bed.Place.Types.CountOf("letter"));
        var table = await Open(bed, "letter");
        await bed.Until(() => bed.Place.Types.CountOf("letter") == "200+", "the first page");
        Assert.StartsWith("200 entries so far", bed.Place.Summary);
        table.Advance(5000, 5000);
        await bed.Until(() => bed.Place.Types.CountOf("letter") == "5,000", "the end");
    }, new HeldPace { Loads = false }, environments: null, uncounted: true);

    [Theory]
    [InlineData("[]", "[]"), InlineData("plain text", "plain text"), InlineData("[{\"cut", "[{\"cut")]
    public void Text_that_is_not_an_object_stays(string text, string shown) => Assert.Equal(shown == "[]" ? "none" : shown, Outline.Of(text));

    [Fact]
    public void Components_read_as_an_outline() => Assert.Equal("""
        linkList (a)
          links:
            link (b)
              to: article The night bakery
              text: One
              two
              wide: null
        -
          url: https://example.com
          tags: none
        (c)
          hidden: false
        """.ReplaceLineEndings("\n").Replace("text: One\n      two", "text:\n        One\n        two"), Outline.Of("""
        [{"key":"a","type":"linkList","sys":{"ref":null},"fields":{"links":[{"key":"b","type":"link","fields":{
          "to":{"id":"01950000-0000-7000-9000-000000000001","type":"article","sys":{"title":"The night bakery"}},
          "text":{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"One"}]},{"type":"paragraph","content":[{"type":"text","text":"two"}]}]},
          "wide":null}}]}},{"url":"https://example.com","tags":[]},{"key":"c","fields":{"hidden":false}}]
        """));
}
