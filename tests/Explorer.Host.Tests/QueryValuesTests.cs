using Aronia.Explorer.Core;
using Xunit;

namespace Explorer.Host.Tests;

public class QueryValuesTests
{
    private static readonly Guid One = Guid.NewGuid(), Two = Guid.NewGuid();

    private sealed class RefColumn(string key, Guid?[] to) : Column(key, ColumnKind.Json)
    {
        public override Cell State(int row) => to[row] is null ? Cell.Null : Cell.Value;
        public override string? Text(int row) => to[row] is null ? null : "[]";
        public override IReadOnlyList<EntryRef> Refs(int row) => to[row] is { } id ? [new(id, "author", "Same name")] : [];
        public override int Compare(int a, int b) => 0;
    }

    private static TestTable Table() => TestTable.Of(["a", "b", "c", "d"],
        new TestColumn("place", ColumnKind.Text, ["Bergen, Norway", "Bergen", "Oslo, Norway", $"see {One}"]),
        new TestColumn("locales", ColumnKind.Id, ["en", "en, nb", "nb", null]),
        new TestColumn("rank", ColumnKind.Number, ["1", "1", "1", "0"], numbers: [1, 1, 1, 0]),
        new RefColumn("body", [One, Two, One, null]));

    [Theory]
    [InlineData("place:\"Bergen, Norway\"", new[] { 0 })]
    [InlineData("place:Bergen,Oslo", new[] { 0, 1, 2 })]
    [InlineData("place:\"Bergen, Norway\",Oslo", new[] { 0, 2 })]
    [InlineData("locales:\"en, nb\"", new[] { 1 })]
    [InlineData("place:,", new[] { 0, 1, 2, 3 })]
    [InlineData("place:\"\"", new[] { 0, 1, 2, 3 })]
    public void Quotes_keep_a_comma_in_a_value(string text, int[] rows)
    {
        var result = Query.Run(Table(), text);
        Assert.Null(result.Error);
        Assert.Equal(rows, result.Rows);
    }

    [Fact]
    public void An_id_finds_what_refers_to_it_or_mentions_it()
    {
        Assert.Equal([0, 2], Query.Run(Table(), $"body:{One}").Rows);
        Assert.Equal([0, 1, 2], Query.Run(Table(), $"body:{One},{Two}").Rows);
        Assert.Equal([1, 3], Query.Run(Table(), $"-body:{One}").Rows);
        Assert.Equal([3], Query.Run(Table(), $"place:{One}").Rows);
    }

    [Fact]
    public void Quoted_values_come_back_whole()
    {
        string[] names = ["Moe", "Ines Moe", "Moe,Ines", "Moe, Ines"];
        Assert.Equal(names, Query.Values(string.Join(',', names.Select(Query.Quoted))));
    }

    [Fact]
    public void The_first_error_is_kept() => Assert.Contains("'first'", Query.Run(Table(), "first:1 second:2").Error);

    [Fact]
    public void Equal_numbers_keep_the_tables_order()
    {
        Assert.Equal([3, 0, 1, 2], Query.Run(Table(), "sort:rank").Rows);
        var n = 500;
        var many = TestTable.Of([.. Enumerable.Range(0, n).Select(i => $"{i}")], new TestColumn("rank", ColumnKind.Number, [.. Enumerable.Range(0, n).Select(i => $"{i % 3}")], numbers: [.. Enumerable.Range(0, n).Select(i => (double)(i % 3))]));
        Assert.Equal(Enumerable.Range(0, n).OrderByDescending(i => i % 3).ThenBy(i => i), Query.Run(many, "sort:-rank").Rows);
    }
}
