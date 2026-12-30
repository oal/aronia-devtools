using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class AnswersTests
{
    private static RecordDetail Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Answers.Read("things.do", document.RootElement);
    }

    [Fact]
    public void SingleValuesAreFactsAndAnObjectIsASection()
    {
        var detail = Read("""{"name":"A","count":3,"on":true,"createdAt":"2026-01-01T00:00:00Z","none":null,"nested":{"deep":"x"}}""");
        Assert.Equal("things.do", detail.Title);
        Assert.Equal(["name", "count", "on", "createdAt"], detail.Facts.Select(f => f.Label));
        Assert.Equal((3d, "yes"), (detail.Facts[1].Value.Number, detail.Facts[2].Value.Text));
        Assert.Equal(PlaceSample.Ticks("2026-01-01T00:00:00Z"), detail.Facts[3].Value.Number);
        Assert.Equal("nested", Assert.Single(detail.Sections).Title);
        Assert.Contains("\"deep\": \"x\"", detail.Json, StringComparison.Ordinal);
    }

    [Fact]
    public void WarningsComeFirstThenChangesThenItems()
    {
        var detail = Read("""
            {"items":[{"id":"1","n":2},{"id":"2","on":false}],"total":9,
             "changes":[{"path":"heading","before":"A","after":"B"},{"path":"words","before":null,"after":4},{"title":"Page","action":"move"}],
             "warnings":[{"code":"leasedBy","path":"/heading","message":"Ada is editing it"}, "Plain"]}
            """);
        Assert.Equal(["warnings", "changes", "items"], detail.Sections.Select(s => s.Key));

        var warnings = PlaceSample.Section<RecordsSection>(detail, "warnings");
        Assert.Equal(new Value("Ada is editing it", double.NaN, Tone.Attention), PlaceSample.Cell(warnings, 0, "message"));
        Assert.Equal("Plain", PlaceSample.Cell(warnings, 1, "value").Text);

        var changes = PlaceSample.Section<ChangesSection>(detail, "changes").Changes;
        Assert.Equal([new FieldChange("heading", "A", "B"), new FieldChange("words", null, "4")], changes[0].Fields);
        Assert.Equal(("Page", "move"), (changes[1].Title, changes[1].Action.Text));

        var items = PlaceSample.Section<RecordsSection>(detail, "items");
        Assert.Equal([("id", ColumnKind.Text), ("n", ColumnKind.Number), ("on", ColumnKind.Boolean)], items.Columns.Select(c => (c.Key, c.Kind)));
        Assert.Null(PlaceSample.Cell(items, 1, "n").Text);
        Assert.Equal("no", PlaceSample.Cell(items, 1, "on").Text);
        Assert.Equal(9, items.Total);
        Assert.Null(items.Note);
        Assert.All(items.Records, r => Assert.Null(r.Id));
    }

    [Fact]
    public void AnAnswerWithMoreSaysSo()
    {
        var more = PlaceSample.Section<RecordsSection>(Read("""{"items":[{"id":"1"}],"next":"c2"}"""), "items");
        Assert.Contains("more", more.Note, StringComparison.Ordinal);
        Assert.Null(more.Next);
        Assert.Null(PlaceSample.Section<RecordsSection>(Read("""{"items":[{"id":"1"}],"next":null}"""), "items").Note);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("""{"items":[],"changes":[],"warnings":[]}""")]
    [InlineData("""{"items":[1,null,[2],{"a":1,"a":2}],"changes":[1,null,{}],"warnings":"none"}""")]
    [InlineData("""{"title":"\ud800","items":[{"a":"\ud800"}]}""")]
    public void NoAnswerIsLost(string json) => Assert.NotEmpty(Read(json).Json);

    [Fact]
    public void EveryListAndObjectIsShownUnderItsName()
    {
        using var json = System.Text.Json.JsonDocument.Parse("""
            {"changeset":{"title":"Winter","state":"published","failure":null,"sites":["main"],"review":{"approved":false}},"unpublished":[],
             "entries":[{"entry":"e1","type":"article","published":[{"locale":"en","number":3},{"locale":"nb","number":1}],"unpublished":[],"routes":[{"site":"main","locale":"en","path":"/winter"}]}],"dryRun":true}
            """);
        var detail = Answers.Read("changesets.publish", json.RootElement);

        Assert.Equal(["changeset", "entries"], detail.Sections.Select(s => s.Key));
        var changeset = Assert.IsType<RecordsSection>(detail.Sections[0]);
        Assert.Equal(["title: Winter", "state: published", "sites: main"], changeset.Records.Select(r => $"{r.Cells[0].Text}: {r.Cells[1].Text}"));
        var entries = Assert.IsType<RecordsSection>(detail.Sections[1]);
        Assert.Equal(["entry", "type", "published", "routes"], entries.Columns.Select(c => c.Key));
        Assert.Equal(["e1", "article", "en, nb", "/winter"], Assert.Single(entries.Records).Cells.Select(c => c.Text));
        Assert.Equal(["dryRun"], detail.Facts.Select(f => f.Label));
    }
}
