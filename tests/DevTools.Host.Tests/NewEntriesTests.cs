using System.Text.Json;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class NewEntriesTests
{
    private const string Manifest = """
        {"sites":[{"id":"main"},{"id":"docs"}],"types":[
          {"key":"article","kind":"page","route":{"tree":false},"allowedSites":["main"],"startingContent":{"body":{"$markdown":"Hello"}}},
          {"key":"landing","kind":"page","route":{"tree":true}},
          {"key":"news","kind":"page","route":{"tree":true},"childTypes":["landing"]},
          {"key":"leaf","kind":"page","route":{"tree":true},"leaf":true,"parentTypes":["news","landing"]},
          {"key":"author","kind":"entry","route":null},
          {"key":"settings","kind":"entry","singleton":true},
          {"key":"old","kind":"entry","retired":true},
          {"key":"image","kind":"asset"}]}
        """;

    [Theory]
    [InlineData("article", "main", "", false)]
    [InlineData("landing", "main,docs", "landing,news", false)]
    [InlineData("news", "main,docs", "landing", false)]
    [InlineData("leaf", "main,docs", "landing", true)]
    [InlineData("author", "", "", false)]
    [InlineData("settings", "main,docs", "", false)]
    [InlineData("image", "", "", false)]
    public void SaysWhereAnEntryCanBe(string key, string sites, string parents, bool required)
    {
        using var manifest = JsonDocument.Parse(Manifest);
        var made = NewEntries.Of(manifest.RootElement.GetProperty("types").EnumerateArray().First(t => t.GetProperty("key").GetString() == key), manifest.RootElement);
        Assert.Equal((sites, parents, required, (string?)null), (string.Join(',', made.Sites), string.Join(',', made.Parents), made.ParentRequired, made.WhyNot));
        Assert.Equal(key == "article" ? ["body"] : [], made.Starts);
    }

    [Fact]
    public void SaysWhyNoneCanBeMade()
    {
        using var manifest = JsonDocument.Parse(Manifest);
        Assert.Contains("retired", NewEntries.Of(manifest.RootElement.GetProperty("types").EnumerateArray().First(t => t.GetProperty("key").GetString() == "old"), manifest.RootElement).WhyNot);
    }
}
