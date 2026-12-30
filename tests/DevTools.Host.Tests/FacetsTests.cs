#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Xunit;

namespace DevTools.Host.Tests;

public class FacetsTests
{
    [Fact(Timeout = 20000)]
    public void NumberColumnGivesA24BinHistogram()
    {
        var column = new TestColumn("n", ColumnKind.Number, ["0", "10", null], numbers: [0, 10, double.NaN]);
        var facet = Facets.Of(column, [0, 1, 2]);
        Assert.NotNull(facet);
        Assert.True(facet!.Histogram);
        Assert.Equal(24, facet.Buckets.Count);
        Assert.Equal(2, facet.Buckets.Sum(b => b.Count));
        Assert.Equal(1, facet.Buckets[0].Count);
        Assert.Equal(1, facet.Buckets[23].Count);
        Assert.Equal("from 0", facet.Buckets[0].Label);
        Assert.Equal("n>=0", facet.Buckets[0].Term);
    }

    [Fact(Timeout = 20000)]
    public void DateColumnGivesADateHistogram()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var column = new TestColumn("day", ColumnKind.Date, ["2026-01-01", "2026-01-11"],
            numbers: [start.UtcTicks, start.AddDays(10).UtcTicks]);
        var facet = Facets.Of(column, [0, 1]);
        Assert.NotNull(facet);
        Assert.True(facet!.Histogram);
        Assert.Equal(24, facet.Buckets.Count);
        Assert.Equal(2, facet.Buckets.Sum(b => b.Count));
        Assert.Equal("from 2026-01-01", facet.Buckets[0].Label);
        Assert.Equal("day>=2026-01-01", facet.Buckets[0].Term);
        Assert.Equal("from 2026-01-10", facet.Buckets[23].Label);
    }

    [Fact(Timeout = 20000)]
    public void EmptyNumberColumnGivesAnEmptyHistogram()
    {
        var column = new TestColumn("n", ColumnKind.Number, [null], numbers: [double.NaN]);
        var facet = Facets.Of(column, [0]);
        Assert.NotNull(facet);
        Assert.True(facet!.Histogram);
        Assert.Empty(facet.Buckets);
    }

    [Fact(Timeout = 20000)]
    public void CategoryColumnGivesTheThreeCommonest()
    {
        var column = new TestColumn("status", ColumnKind.Status, ["published", "published", "changed", "draft", "draft", "draft", "in review", null],
            categories: ["published", "changed", "draft", "in review"], indices: [0, 0, 1, 2, 2, 2, 3, -1]);
        var facet = Facets.Of(column, [0, 1, 2, 3, 4, 5, 6, 7]);
        Assert.NotNull(facet);
        Assert.False(facet!.Histogram);
        Assert.Equal(["draft", "published", "changed"], facet.Buckets.Select(b => b.Label));
        Assert.Equal([3, 2, 1], facet.Buckets.Select(b => b.Count));
        Assert.Equal(["status:draft", "status:published", "status:changed"], facet.Buckets.Select(b => b.Term));
    }

    [Fact(Timeout = 20000)]
    public void CategoryWithASpaceIsQuotedInTheTerm()
    {
        var column = new TestColumn("status", ColumnKind.Enum, ["in review", "in review", "draft"],
            categories: ["in review", "draft"], indices: [0, 0, 1]);
        var facet = Facets.Of(column, [0, 1, 2]);
        Assert.NotNull(facet);
        Assert.Equal("status:\"in review\"", facet!.Buckets[0].Term);
    }

    [Fact(Timeout = 20000)]
    public void TooManyOrNoCategoriesGivesNull()
    {
        var many = new TestColumn("k", ColumnKind.Enum, ["x"], categories: Enumerable.Range(0, 1000).Select(i => "v" + i).ToArray(), indices: [0]);
        Assert.Null(Facets.Of(many, [0]));
        var none = new TestColumn("t", ColumnKind.Text, ["x"]);
        Assert.Null(Facets.Of(none, [0]));
    }
}
