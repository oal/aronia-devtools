#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Xunit;

namespace DevTools.Host.Tests;

public class QueryTests
{
    private sealed record Fixture(TestTable Table, Dictionary<string, TestColumn> Columns);

    private static Fixture Make()
    {
        var numbers = new[]
        {
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks,
            new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks,
            new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks,
            new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks,
            double.NaN,
        };
        var columns = new[]
        {
            new TestColumn("name", ColumnKind.Text, ["Alpha", "Beta", "Gamma", "Harbour view", "Delta"]),
            new TestColumn("status", ColumnKind.Status, ["published", "changed", "draft", "published", "draft"],
                categories: ["published", "changed", "draft"], indices: [0, 1, 2, 0, 2]),
            new TestColumn("words", ColumnKind.Number, ["100", "1000", "300", "500", null],
                numbers: [100, 1000, 300, 500, double.NaN]),
            new TestColumn("kind", ColumnKind.Enum, ["news", "guide", "news", "guide", "news"],
                categories: ["news", "guide"], indices: [0, 1, 0, 1, 0]),
            new TestColumn("date", ColumnKind.Date, ["2026-01-01", "2026-06-01", "2026-03-01", "2025-01-01", null], numbers: numbers),
            new TestColumn("author", ColumnKind.Ref, ["Ada", "Bob", null, "Ada", null],
                categories: ["Ada", "Bob"], indices: [0, 1, -1, 0, -1]),
            new TestColumn("detail", ColumnKind.Text, ["a", "b", "c", "d", "e"],
                states: [Cell.Value, Cell.Pending, Cell.Value, Cell.Pending, Cell.Value]),
        };
        var titles = new[] { "Alpha", "Beta", "Gamma", "Harbour view", "Delta" };
        return new Fixture(TestTable.Of(titles, columns), columns.ToDictionary(c => c.Key));
    }

    private static void Run(Fixture f, string text, int[] rows, int? pending = null)
    {
        var result = Query.Run(f.Table, text);
        Assert.Null(result.Error);
        Assert.Equal(rows, result.Rows);
        if (pending is { } p)
        {
            Assert.Equal(p, result.Pending);
        }
    }

    [Fact(Timeout = 20000)]
    public void ComparisonOperators()
    {
        var f = Make();
        Run(f, "words>300", [1, 3]);
        Run(f, "words>=300", [1, 2, 3]);
        Run(f, "words<500", [0, 2]);
        Run(f, "words<=500", [0, 2, 3]);
        Run(f, "words=300", [2]);
        Run(f, "date>2026-02-01", [1, 2]);
        Run(f, "date<=2026-02-01", [0, 3]);
    }

    [Fact(Timeout = 20000)]
    public void CategoryAndTextOperators()
    {
        var f = Make();
        Run(f, "status:changed,draft", [1, 2, 4]);
        Run(f, "status=published", [0, 3]);
        Run(f, "kind:guide", [1, 3]);
        Run(f, "kind=news", [0, 2, 4]);
        Run(f, "author:Ada", [0, 3]);
        Run(f, "author=Bob", [1]);
        Run(f, "name:Gamma", [2]);
        Run(f, "harbour", [3]);
    }

    [Fact(Timeout = 20000)]
    public void NegationHasAndNo()
    {
        var f = Make();
        Run(f, "-harbour", [0, 1, 2, 4]);
        Run(f, "-status:published", [1, 2, 4]);
        Run(f, "-words>300", [0, 2, 4]);
        Run(f, "has:author", [0, 1, 3]);
        Run(f, "no:author", [2, 4]);
        Run(f, "-has:author", [2, 4]);
        Run(f, "has:words", [0, 1, 2, 3]);
        Run(f, "no:words", [4]);
    }

    [Fact(Timeout = 20000)]
    public void QuotedValuesAndWords()
    {
        var f = Make();
        Run(f, "status:\"draft\"", [2, 4]);
        Run(f, "\"Harbour view\"", [3]);
        var result = Query.Run(f.Table, "harbour \"view\" -beta");
        Assert.Equal(["harbour", "view"], result.Words);
        Assert.Equal([3], result.Rows);
        var negated = Query.Run(f.Table, "-harbour -beta");
        Assert.Empty(negated.Words);
        Assert.Equal([0, 2, 4], negated.Rows);
    }

    [Fact(Timeout = 20000)]
    public void SortsWithNullsLast()
    {
        var f = Make();
        var asc = Query.Run(f.Table, "sort:words");
        Assert.Null(asc.Error);
        Assert.Equal([0, 2, 3, 1, 4], asc.Rows);
        Assert.Equal("words", asc.Sort!.Key);
        Assert.False(asc.Descending);
        var desc = Query.Run(f.Table, "sort:-words");
        Assert.True(desc.Descending);
        Assert.Equal([1, 3, 2, 0, 4], desc.Rows);
        var dates = Query.Run(f.Table, "sort:date");
        Assert.Equal([3, 0, 2, 1, 4], dates.Rows);
        var datesDesc = Query.Run(f.Table, "sort:-date");
        Assert.Equal([1, 2, 0, 3, 4], datesDesc.Rows);
        var names = Query.Run(f.Table, "sort:name");
        Assert.Equal([0, 1, 4, 2, 3], names.Rows);
        var namesDesc = Query.Run(f.Table, "sort:-name");
        Assert.Equal([3, 2, 4, 1, 0], namesDesc.Rows);
    }

    [Fact(Timeout = 20000)]
    public void PendingRowsAreExcludedAndCounted()
    {
        var f = Make();
        Run(f, "detail:a", [0], pending: 2);
        Run(f, "detail:z", [], pending: 2);
        var all = Query.Run(f.Table, "");
        Assert.Equal([0, 1, 2, 3, 4], all.Rows);
        Assert.Equal(0, all.Pending);
        var hasDetail = Query.Run(f.Table, "has:detail");
        Assert.Equal([0, 2, 4], hasDetail.Rows);
        Assert.Equal(2, hasDetail.Pending);
    }

    [Fact(Timeout = 20000)]
    public void UnknownFieldAndBadValueAreErrors()
    {
        var f = Make();
        var unknown = Query.Run(f.Table, "nope:x");
        Assert.NotNull(unknown.Error);
        Assert.Contains("article has no field 'nope'", unknown.Error);
        var unknownSort = Query.Run(f.Table, "sort:nope");
        Assert.NotNull(unknownSort.Error);
        Assert.Contains("article has no field 'nope'", unknownSort.Error);
        Assert.Null(unknownSort.Sort);
        var bad = Query.Run(f.Table, "words>abc");
        Assert.NotNull(bad.Error);
        Assert.Contains("'abc' isn't a value words can be compared with", bad.Error);
        var unknownHas = Query.Run(f.Table, "has:nope");
        Assert.NotNull(unknownHas.Error);
        Assert.Contains("article has no field 'nope'", unknownHas.Error);
        var unknownNo = Query.Run(f.Table, "no:nope");
        Assert.NotNull(unknownNo.Error);
        Assert.Contains("article has no field 'nope'", unknownNo.Error);
    }

    [Fact(Timeout = 20000)]
    public void SplitKeepsQuotesAndWithReplacesAField()
    {
        Assert.Equal(["a", "\"b c\"", "d"], Query.Split("a \"b c\" d"));
        Assert.Equal("harbour status:draft", Query.With("status:changed harbour", "status", "status:draft"));
        Assert.Equal("harbour", Query.With("status:changed harbour", "status", null));
        Assert.Equal("status:changed -tag:x", Query.With("status:changed -tag:x", "tag", null));
    }

    [Fact(Timeout = 20000)]
    public void QueryOver20000Rows()
    {
        const int n = 20000;
        var titles = new string[n];
        var texts = new string?[n];
        var indices = new int[n];
        var numbers = new double[n];
        var expected = 0;
        for (var i = 0; i < n; i++)
        {
            titles[i] = "Row " + i;
            var bucket = i % 3;
            texts[i] = bucket == 0 ? "published" : bucket == 1 ? "changed" : "draft";
            indices[i] = bucket;
            numbers[i] = i;
            if (bucket == 0 && i >= 1000)
            {
                expected++;
            }
        }
        var table = TestTable.Of(titles,
            new TestColumn("status", ColumnKind.Status, texts, categories: ["published", "changed", "draft"], indices: indices),
            new TestColumn("words", ColumnKind.Number, texts, numbers: numbers));
        var result = Query.Run(table, "status:published words>=1000 sort:-words");
        Assert.Null(result.Error);
        Assert.Equal(expected, result.Rows.Length);
        Assert.Equal(19998, result.Rows[0]);
    }
}
