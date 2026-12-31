#pragma warning disable xUnit1051
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class FieldValuesTests
{
    private const string EntryId = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";
    private const string OtherId = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91";

    private static FieldInfo Info(string kind, string? itemKind = null, params string[] choices) => new("value", kind, false, false)
    {
        Editor = FieldValues.EditorOf(kind, itemKind),
        Many = kind is "list" or "refs",
        ItemKind = itemKind,
        Choices = [.. choices.Select(c => new Choice(c, JsonEdit.Text(c).GetRawText()))],
    };

    private static DetailField Detail(FieldInfo field, string? raw) => new(field.Key, ColumnKind.Json, null, [])
    {
        Raw = raw,
        Markdown = field.Kind == "richText" && raw is not null ? FieldValues.MarkdownFor(raw) : null,
    };

    private static string Doc(string content) => """{"type":"doc","attrs":{"schemaVersion":1},"content":""" + content + "}";

    // The schema mapping.

    [Theory(Timeout = 20000)]
    [InlineData("text", null, InputKind.Text)]
    [InlineData("slug", null, InputKind.Text)]
    [InlineData("number", null, InputKind.Number)]
    [InlineData("decimal", null, InputKind.Number)]
    [InlineData("boolean", null, InputKind.Switch)]
    [InlineData("enum", null, InputKind.Choice)]
    [InlineData("date", null, InputKind.Time)]
    [InlineData("time", null, InputKind.Time)]
    [InlineData("instant", null, InputKind.Time)]
    [InlineData("richText", null, InputKind.Text)]
    [InlineData("json", null, InputKind.Json)]
    [InlineData("object", null, InputKind.Json)]
    [InlineData("objects", null, InputKind.Json)]
    [InlineData("component", null, InputKind.Json)]
    [InlineData("components", null, InputKind.Json)]
    [InlineData("link", null, InputKind.Json)]
    [InlineData("geo", null, InputKind.Json)]
    [InlineData("ref", null, InputKind.Entry)]
    [InlineData("refs", null, InputKind.Entry)]
    [InlineData("asset", null, InputKind.Entry)]
    [InlineData("blob", null, InputKind.File)]
    [InlineData("futureKind", null, InputKind.Json)]
    [InlineData("list", "text", InputKind.Text)]
    [InlineData("list", "number", InputKind.Number)]
    [InlineData("list", "boolean", InputKind.Switch)]
    [InlineData("list", "enum", InputKind.Choice)]
    [InlineData("list", "date", InputKind.Time)]
    [InlineData("list", "futureKind", InputKind.Json)]
    public void EditorFollowsTheTableAndUnknownKindsAreJson(string kind, string? itemKind, InputKind expected)
    {
        Assert.Equal(expected, FieldValues.EditorOf(kind, itemKind));
    }

    [Fact(Timeout = 20000)]
    public async Task WorkspaceDescribesTargetsChoicesAndWhyAFieldIsReadOnly()
    {
        var schema = Sample.Type("article", "entry",
            Sample.Field("heading", "text"),
            Sample.Field("author", "ref", targets: """["author"]"""),
            Sample.Field("tags", "refs", targets: """["tag"]"""),
            Sample.Field("tone", "enum", enumName: "Tone"),
            Sample.Field("scores", "list", item: """{"kind":"number","format":"int32"}"""),
            Sample.Field("tones", "list", item: """{"kind":"enum","enum":"Tone"}"""),
            Sample.Field("hero", "asset", targets: """["image"]"""),
            Sample.Field("file", "blob"),
            Sample.Field("marked", "text", readOnly: true),
            Sample.Field("old", "text", retired: true),
            Sample.Field("future", "futureKind"))
            .Replace("\"fields\":[", "\"computed\":[{\"key\":\"readingMinutes\",\"kind\":\"number\"}],\"fields\":[", StringComparison.Ordinal);
        var handler = Sample.Host(schema);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var fields = workspace.Types.Single().Fields.ToDictionary(f => f.Key);
        Assert.Equal(InputKind.Text, fields["heading"].Editor);
        Assert.Equal(InputKind.Entry, fields["author"].Editor);
        Assert.Equal(["author"], fields["author"].Targets);
        Assert.Equal(InputKind.Entry, fields["tags"].Editor);
        Assert.True(fields["tags"].Many);
        Assert.Equal(["tag"], fields["tags"].Targets);
        Assert.Equal(InputKind.Choice, fields["tone"].Editor);
        Assert.Equal(["note", "tip"], fields["tone"].Choices.Select(c => c.Text));
        Assert.Equal(InputKind.Integer, fields["scores"].Editor);
        Assert.True(fields["scores"].Many);
        Assert.Equal("number", fields["scores"].ItemKind);
        Assert.Equal(InputKind.Choice, fields["tones"].Editor);
        Assert.Equal(["note", "tip"], fields["tones"].Choices.Select(c => c.Text));
        Assert.Equal(InputKind.File, fields["file"].Editor);
        Assert.NotNull(fields["file"].ReadOnly);
        Assert.Equal("The model marks this field as read-only.", fields["marked"].ReadOnly);
        Assert.Equal("This field is retired, so it is read-only.", fields["old"].ReadOnly);
        Assert.Equal(InputKind.Json, fields["future"].Editor);
        Assert.Null(fields["future"].ReadOnly);
        Assert.Contains(fields.Keys, k => k == "readingMinutes");
        Assert.Equal(InputKind.Number, fields["readingMinutes"].Editor);
        Assert.Equal("Computed values are read-only.", fields["readingMinutes"].ReadOnly);
        Assert.Null(fields["heading"].ReadOnly);
    }

    [Fact(Timeout = 20000)]
    public void SystemRowsAreReadOnlyAndTooLongTextIsReadOnly()
    {
        Assert.Equal("The address is set by the page's route.", FieldValues.ReadOnlyReason("url"));
        Assert.Equal("The place is changed by moving the page.", FieldValues.ReadOnlyReason("place"));
        Assert.Equal("Who may read it is changed with its own operation.", FieldValues.ReadOnlyReason("visibility"));
        Assert.Contains("end time", FieldValues.ReadOnlyReason("publishUntil")!, StringComparison.Ordinal);
        Assert.Contains("end time", FieldValues.ReadOnlyReason("endTime")!, StringComparison.Ordinal);
        Assert.Null(FieldValues.ReadOnlyReason("text"));

        var atLimit = JsonEdit.Text(new string('a', FieldValues.MaxTextLength)).GetRawText();
        var over = JsonEdit.Text(new string('a', FieldValues.MaxTextLength + 1)).GetRawText();
        Assert.Null(FieldValues.TooLongToEdit(atLimit, "text"));
        Assert.Contains("200,000", FieldValues.TooLongToEdit(over, "text")!, StringComparison.Ordinal);
    }

    // One value per kind, there and back.

    public static TheoryData<string, string, string> Scalars => new()
    {
        { "text", "\"Hello\"", "Hello" },
        { "slug", "\"about_us--2\"", "about_us--2" },
        { "number", "123456789012345678901234567890", "123456789012345678901234567890" },
        { "number", "1e3", "1e3" },
        { "decimal", "\"19.9900000000000000000000000001\"", "19.9900000000000000000000000001" },
        { "boolean", "true", "true" },
        { "enum", "\"tip\"", "tip" },
        { "date", "\"2027-03-01\"", "2027-03-01" },
        { "time", "\"09:30:00\"", "09:30:00" },
        { "instant", "\"2027-03-01T09:30:00Z\"", "2027-03-01T09:30:00Z" },
        { "ref", "{\"id\":\"" + EntryId + "\",\"type\":\"author\",\"sys\":{\"title\":\"Ada\"}}", EntryId },
        { "asset", "\"" + EntryId + "\"", EntryId },
        { "refs", "[\"" + EntryId + "\",{\"id\":\"" + OtherId + "\",\"type\":\"tag\"}]", EntryId + ", " + OtherId },
    };

    [Theory(Timeout = 20000)]
    [MemberData(nameof(Scalars))]
    public void EachScalarKindOpensAsTextAndIsUnchanged(string kind, string raw, string expectedText)
    {
        var field = Info(kind);
        var detail = Detail(field, raw);
        var text = FieldValues.Text(field, raw);
        Assert.Equal(expectedText, text);
        Assert.False(FieldValues.Changed(field, detail, text));
        Assert.True(FieldValues.TryRead(field, detail, text, out var json, out var error), error);
        if (kind is "ref" or "asset")
        {
            Assert.Equal(JsonEdit.Text(EntryId).GetRawText(), json);
        }
        else if (kind == "refs")
        {
            Assert.Equal("[\"" + EntryId + "\",\"" + OtherId + "\"]", json);
        }
        else
        {
            Assert.Equal(raw, json);
        }
    }

    [Fact(Timeout = 20000)]
    public void EmptyTextIsAnEmptyStringAndNullIsSeparate()
    {
        var field = Info("text");
        var empty = Detail(field, "\"\"");
        Assert.Equal("", FieldValues.Text(field, "\"\""));
        Assert.False(FieldValues.Changed(field, empty, ""));
        Assert.True(FieldValues.TryRead(field, empty, "", out var json, out var error), error);
        Assert.Equal("\"\"", json);

        var nothing = Detail(field, "null");
        Assert.Null(FieldValues.Text(field, "null"));
        Assert.False(FieldValues.Changed(field, nothing, null));
        Assert.True(FieldValues.TryRead(field, nothing, null, out json, out error), error);
        Assert.Equal("null", json);
        Assert.True(FieldValues.Changed(field, nothing, ""));
        Assert.True(FieldValues.Changed(field, empty, null));

        // Every kind keeps null as the separate choice.
        foreach (var kind in (string[])["text", "slug", "number", "decimal", "boolean", "enum", "date", "time", "instant", "ref", "refs", "asset", "json", "object", "link", "geo", "richText"])
        {
            var info = Info(kind);
            Assert.Null(FieldValues.Text(info, "null"));
            Assert.False(FieldValues.Changed(info, Detail(info, "null"), null));
            Assert.True(FieldValues.TryRead(info, null, FieldValues.EditedAsJson(info, Detail(info, "null")), out var nullJson, out _));
            Assert.Equal("null", nullJson);
        }
    }

    [Theory(Timeout = 20000)]
    [InlineData("number", "1e3", "1e3")]
    [InlineData("number", "-0.000000000000000000000000000001", "-0.000000000000000000000000000001")]
    [InlineData("decimal", " 123456789012345678901234567890.1200 ", "\"123456789012345678901234567890.1200\"")]
    [InlineData("time", "09:30", "\"09:30:00\"")]
    [InlineData("time", "09:30:00.5", "\"09:30:00.5\"")]
    [InlineData("instant", "2027-03-01T10:30:00+01:00", "\"2027-03-01T09:30:00Z\"")]
    [InlineData("instant", "2027-03-01T09:30:00.5Z", "\"2027-03-01T09:30:00.5Z\"")]
    [InlineData("text", "", "\"\"")]
    public void CommonTextFormsBecomeTheHostsJsonAndKeepDigits(string kind, string text, string expected)
    {
        var field = Info(kind);
        var detail = Detail(field, "null");
        Assert.True(FieldValues.TryRead(field, detail, text, out var json, out var error), error);
        Assert.Equal(expected, json);
    }

    [Theory(Timeout = 20000)]
    [InlineData("number", "x")]
    [InlineData("number", "01")]
    [InlineData("number", "")]
    [InlineData("number", "1e999")]
    [InlineData("decimal", "1e3")]
    [InlineData("decimal", "01")]
    [InlineData("decimal", ".5")]
    [InlineData("decimal", "5.")]
    [InlineData("decimal", "")]
    [InlineData("boolean", "yes")]
    [InlineData("boolean", "")]
    [InlineData("date", "2027-02-30")]
    [InlineData("date", "2027-3-1")]
    [InlineData("time", "25:00")]
    [InlineData("time", "9:30")]
    [InlineData("instant", "2027-03-01T09:30:00")]
    [InlineData("instant", "2027-03-01")]
    [InlineData("ref", "not-an-id")]
    [InlineData("ref", "")]
    [InlineData("refs", "not-an-id")]
    public void TextThatCantBeTheKindIsRefusedWithASentence(string kind, string text)
    {
        var field = Info(kind);
        var detail = Detail(field, "null");
        Assert.False(FieldValues.TryRead(field, detail, text, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact(Timeout = 20000)]
    public void LoneSurrogateInTypedTextIsRefused()
    {
        var field = Info("text");
        Assert.False(FieldValues.TryRead(field, "a\uD800b", false, out _, out var error));
        Assert.Contains("surrogate", error, StringComparison.OrdinalIgnoreCase);
    }

    // Lists of scalars.

    [Fact(Timeout = 20000)]
    public void ListsGoThroughOneItemAtATime()
    {
        AssertList("text", "[\"one\",\"two\"]", ["one", "two"], "changed");
        AssertList("number", "[1,123456789012345678901234567890]", ["1", "123456789012345678901234567890"], "2");
        AssertList("boolean", "[true,false]", ["true", "false"], "false");
        AssertList("enum", "[\"note\",\"tip\"]", ["note", "tip"], "tip");
        AssertList("date", "[\"2027-03-01\"]", ["2027-03-01"], "2027-03-02");
        AssertList("time", "[\"09:30:00\"]", ["09:30:00"], "10:00:00");
        AssertList("instant", "[\"2027-03-01T09:30:00Z\"]", ["2027-03-01T09:30:00Z"], "2027-03-01T10:30:00Z");
    }

    private static void AssertList(string itemKind, string raw, IReadOnlyList<string> texts, string changedOne)
    {
        var field = Info("list", itemKind);
        Assert.True(field.Many);
        Assert.Equal(FieldValues.EditorOf(itemKind), field.Editor);
        Assert.Equal(texts, FieldValues.ItemTexts(field, raw));
        Assert.False(FieldValues.ChangedItems(field, raw, texts));
        Assert.True(FieldValues.TryReadItems(field, texts, out var json, out var error), error);
        Assert.Equal(raw, json);
        var changed = texts.ToList();
        changed[0] = changedOne;
        Assert.True(FieldValues.ChangedItems(field, raw, changed));
    }

    [Fact(Timeout = 20000)]
    public void ListItemsCantBeNullAndBadItemsAreRefused()
    {
        var field = Info("list", "number");
        Assert.False(FieldValues.TryReadItems(field, ["1", null], out _, out var error));
        Assert.Contains("null", error, StringComparison.OrdinalIgnoreCase);
        Assert.False(FieldValues.TryReadItems(field, ["1", "x"], out _, out error));
        Assert.Contains("number", error, StringComparison.OrdinalIgnoreCase);
        Assert.True(FieldValues.TryReadItems(field, [], out var json, out _));
        Assert.Equal("[]", json);
        Assert.False(FieldValues.ChangedItems(field, "[]", []));
    }

    // JSON edited by hand.

    [Fact(Timeout = 20000)]
    public void JsonGivenByHandRefusesDuplicatesHalfSurrogatesAndTooDeepNesting()
    {
        Assert.False(FieldValues.TryReadJson("""{"a":1,"a":2}""", out _, out var duplicate));
        Assert.Contains("a", duplicate, StringComparison.Ordinal);
        Assert.Contains("Duplicate", duplicate, StringComparison.OrdinalIgnoreCase);
        Assert.False(FieldValues.TryReadJson("""{"a":{"b":1,"b":2}}""", out _, out duplicate));
        Assert.Contains("Duplicate", duplicate, StringComparison.OrdinalIgnoreCase);
        Assert.False(FieldValues.TryReadJson("\"\\uD800\"", out _, out var surrogate));
        Assert.Contains("surrogate", surrogate, StringComparison.OrdinalIgnoreCase);
        Assert.False(FieldValues.TryReadJson("""{"\uD800":1}""", out _, out surrogate));
        Assert.Contains("surrogate", surrogate, StringComparison.OrdinalIgnoreCase);
        Assert.False(FieldValues.TryReadJson("\"a\uDC00b\"", out _, out surrogate));
        Assert.Contains("surrogate", surrogate, StringComparison.OrdinalIgnoreCase);
        var deep = new string('[', FieldValues.MaxJsonDepth + 1) + new string(']', FieldValues.MaxJsonDepth + 1);
        Assert.False(FieldValues.TryReadJson(deep, out _, out var nesting));
        Assert.Contains("depth", nesting, StringComparison.OrdinalIgnoreCase);
        Assert.False(FieldValues.TryReadJson("", out _, out _));
        Assert.True(FieldValues.TryReadJson("""{"a":[1,2]}""", out var value, out _));
        Assert.Equal(JsonValueKind.Object, value.ValueKind);
    }

    [Fact(Timeout = 20000)]
    public void JsonKindsKeepDigitsAndCheckOnlyTheirOuterShape()
    {
        var json = Info("json");
        const string raw = """{"big":123456789012345678901234567890,"text":"Hei","list":[1,2]}""";
        Assert.Equal(raw, FieldValues.Text(json, raw));
        Assert.False(FieldValues.Changed(json, Detail(json, raw), raw));
        Assert.True(FieldValues.TryRead(json, Detail(json, raw), raw, out var kept, out var error), error);
        Assert.Equal(raw, kept);

        var obj = Info("object");
        Assert.True(FieldValues.TryRead(obj, Detail(obj, "{}"), """{"a":1}""", out _, out _));
        Assert.False(FieldValues.TryRead(obj, Detail(obj, "{}"), "[1]", out _, out var shape));
        Assert.Contains("object", shape, StringComparison.OrdinalIgnoreCase);

        var objects = Info("objects");
        Assert.False(FieldValues.TryRead(objects, Detail(objects, "[]"), "{}", out _, out _));
        var link = Info("link");
        Assert.False(FieldValues.TryRead(link, Detail(link, "{}"), "\"x\"", out _, out _));
        var geo = Info("geo");
        Assert.False(FieldValues.TryRead(geo, Detail(geo, "{}"), "[]", out _, out _));
        var blob = Info("blob");
        Assert.False(FieldValues.Changed(blob, Detail(blob, "{}"), "{}"));
        // What the host adds to a file isn't a change, and another file or name is.
        var file = """{"sha256":"ab","name":"a.png","focalPoint":null,"mediaType":"image/png","size":3,"url":"/files/ab"}""";
        Assert.False(FieldValues.Changed(blob, file, """{"sha256":"ab","name":"a.png"}""", true));
        Assert.True(FieldValues.Changed(blob, file, """{"sha256":"cd","name":"a.png"}""", true));
        Assert.True(FieldValues.Changed(blob, file, """{"sha256":"ab","name":"b.png"}""", true));
        Assert.True(FieldValues.Changed(blob, file, """{"sha256":"ab","name":"a.png","focalPoint":{"x":0,"y":1}}""", true));
        var unknown = new FieldInfo("value", "futureKind", false, false) { Editor = InputKind.Json };
        Assert.True(FieldValues.TryRead(unknown, Detail(unknown, "{}"), """{"anything":[1]}""", out _, out _));
        Assert.False(FieldValues.Changed(unknown, Detail(unknown, "{}"), "{}"));

        // Reformatting JSON is not a change, but a different number is.
        Assert.False(FieldValues.Changed(json, Detail(json, raw), "{\"big\":123456789012345678901234567890,\"text\":\"Hei\",\"list\":[1,2]}"));
        Assert.True(FieldValues.Changed(json, Detail(json, raw), """{"big":123456789012345678901234567891,"text":"Hei","list":[1,2]}"""));

        // A key with a dot inside a JSON value is an ordinary property; only a patch path treats it as a path.
        var dotted = Info("json");
        Assert.False(FieldValues.Changed(dotted, Detail(dotted, """{"a.b":1}"""), """{"a.b":1}"""));
    }

    [Fact(Timeout = 20000)]
    public void RichTextJsonFallbackIsStrictAndUnchangedWhenUntouched()
    {
        var field = Info("richText");
        var raw = Doc("""[{"type":"paragraph","content":[{"type":"text","text":"Hi","marks":[{"type":"underline"}]}]}]""");
        var detail = Detail(field, raw);
        Assert.Null(detail.Markdown!.Text);
        Assert.NotNull(detail.Markdown.Reason);
        Assert.True(FieldValues.EditedAsJson(field, detail));
        Assert.False(FieldValues.Changed(field, detail, raw));
        Assert.True(FieldValues.Changed(field, detail, raw.Replace("Hi", "Hello", StringComparison.Ordinal)));
        Assert.False(FieldValues.TryRead(field, detail, """{"type":"doc","type":"doc"}""", out _, out var duplicate));
        Assert.Contains("Duplicate", duplicate, StringComparison.OrdinalIgnoreCase);
        Assert.False(FieldValues.TryRead(field, detail, """{"type":"paragraph"}""", out _, out var shape));
        Assert.Contains("doc", shape, StringComparison.OrdinalIgnoreCase);
    }

    // Rich text and Markdown.

    [Fact(Timeout = 20000)]
    public void RichTextThatMarkdownCanSayIsEditedAsMarkdown()
    {
        var field = Info("richText");
        var raw = Doc("""
            [{"type":"paragraph","content":[
                {"type":"text","text":"Read the "},
                {"type":"text","text":"guide","marks":[{"type":"link","attrs":{"kind":"internal","ref":{"id":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","type":"article","sys":{"title":"Guide","url":"/guide","locale":"en"}},"url":"/guide"}}]},
                {"type":"text","text":" first."}
            ]}]
            """);
        var detail = Detail(field, raw);
        Assert.Null(detail.Markdown!.Reason);
        Assert.Equal($"Read the [guide](aronia:{EntryId}) first.", detail.Markdown.Text);
        Assert.False(FieldValues.EditedAsJson(field, detail));
        var text = FieldValues.Text(field, raw);
        Assert.Equal(detail.Markdown.Text, text);
        Assert.False(FieldValues.Changed(field, detail, text));
        Assert.True(FieldValues.TryRead(field, detail, text, out var json, out var error), error);
        Assert.Contains("\"type\":\"doc\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"url\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("sys", json, StringComparison.OrdinalIgnoreCase);
        Assert.True(FieldValues.Changed(field, detail, $"Read the [guide](aronia:{OtherId}) first."));
    }

    [Fact(Timeout = 20000)]
    public void EmptyRichTextIsEmptyMarkdownNotNoMarkdown()
    {
        var field = Info("richText");
        var raw = Doc("[]");
        var detail = Detail(field, raw);
        Assert.Equal("", detail.Markdown!.Text);
        Assert.Null(detail.Markdown.Reason);
        Assert.False(FieldValues.Changed(field, detail, ""));
        Assert.True(FieldValues.TryRead(field, detail, "", out var json, out var error), error);
        Assert.Equal(raw, json);

        var nothing = Detail(field, "null");
        Assert.Null(nothing.Markdown);
        Assert.False(FieldValues.EditedAsJson(field, nothing));
        Assert.False(FieldValues.Changed(field, nothing, null));
        Assert.True(FieldValues.Changed(field, nothing, "Hello"));
        Assert.True(FieldValues.TryRead(field, nothing, "Hello", out var fromNull, out error), error);
        Assert.Contains("\"Hello\"", fromNull, StringComparison.Ordinal);
    }

    [Theory(Timeout = 20000)]
    [InlineData("""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"underline"}]}]}]}""", "underline")]
    [InlineData("""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"heading","attrs":{"level":2,"id":"intro"},"content":[{"type":"text","text":"x"}]}]}""", "heading ids")]
    [InlineData("""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableHeader","attrs":{"colspan":2},"content":[{"type":"paragraph"}]}]}]}]}""", "table")]
    [InlineData("""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"link","attrs":{"kind":"external","href":"https://example.com","newTab":true}}]}]}]}""", "new tab")]
    [InlineData("""{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"component","attrs":{"componentType":"callout","ref":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","fields":{"tone":"tip"}}}]}""", "components")]
    public void RichTextThatMarkdownCantSayIsJsonWithAReason(string raw, string expected)
    {
        var field = Info("richText");
        var detail = Detail(field, raw);
        Assert.Null(detail.Markdown!.Text);
        Assert.Contains(expected, detail.Markdown.Reason!, StringComparison.OrdinalIgnoreCase);
        Assert.True(FieldValues.EditedAsJson(field, detail));
        Assert.False(FieldValues.Changed(field, detail, raw));
    }

    [Fact(Timeout = 20000)]
    public async Task EmbeddedComponentThatMarkdownCanSayRoundTripsAndHostSysIsIgnored()
    {
        var field = Info("richText");
        var raw = Doc("""
            [{"type":"component","attrs":{"key":"tip1","componentType":"callout","sys":{"ref":null},"fields":{"tone":"tip","title":"Read this"}}}]
            """);
        var detail = Detail(field, raw);
        Assert.Null(detail.Markdown!.Reason);
        Assert.Equal(":::callout{#tip1 tone=tip title=\"Read this\"}\n:::", detail.Markdown.Text);
        Assert.False(FieldValues.Changed(field, detail, detail.Markdown.Text));
        Assert.True(FieldValues.TryRead(field, detail, detail.Markdown.Text, out var json, out var error), error);
        Assert.Contains("\"componentType\":\"callout\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"sys\"", json, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public void RichTextOverTheMarkdownLimitFallsBackWithAReason()
    {
        var field = Info("richText");
        var text = string.Concat(Enumerable.Repeat("word ", 40_001));
        var raw = Doc("[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"" + text + "\"}]}]");
        var detail = Detail(field, raw);
        Assert.Null(detail.Markdown!.Text);
        Assert.Contains("200,000", detail.Markdown.Reason!, StringComparison.Ordinal);
        Assert.Contains("200,000", FieldValues.TooLongToEdit(raw, "richText")!, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public void RichTextThatIsNotADocumentIsJsonWithAReason()
    {
        var field = Info("richText");
        var text = Detail(field, "\"just text\"");
        Assert.Null(text.Markdown!.Text);
        Assert.Contains("rich-text document", text.Markdown.Reason!, StringComparison.OrdinalIgnoreCase);
        Assert.Null(FieldValues.MarkdownFor("null"));
        Assert.NotNull(FieldValues.MarkdownFor("{broken")!.Reason);
    }

    // The host's answer and the contract.

    [Fact(Timeout = 20000)]
    public async Task DetailFieldsCarryTheHostsRawJsonAndOnlyRichTextGetsMarkdown()
    {
        var id = Guid.NewGuid();
        var schema = Sample.Type("article", "entry",
            Sample.Field("heading", "text"),
            Sample.Field("count", "number"),
            Sample.Field("body", "richText"),
            Sample.Field("note", "text"),
            Sample.Field("missing", "text"),
            Sample.Field("sections", "components"));
        var body = Doc("[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"Read the \"},{\"type\":\"text\",\"text\":\"guide\",\"marks\":[{\"type\":\"link\",\"attrs\":{\"kind\":\"internal\",\"ref\":{\"id\":\"" + EntryId + "\",\"type\":\"article\",\"sys\":{\"title\":\"Guide\",\"url\":\"/guide\",\"locale\":\"en\"}},\"url\":\"/guide\"}}]},{\"type\":\"text\",\"text\":\" first.\"}]}]");
        var fields = "{\"heading\":\"Hei \\\"there\\\"\",\"count\":123456789012345678901234567890,\"body\":" + body
            + ",\"note\":null,\"sections\":[{\"key\":\"s1\",\"type\":\"callout\",\"fields\":{}}]}";
        var handler = Sample.Host(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/entries/{id}") { return Reply.Json(Sample.Entry(id, "article", fields, status: "draft")); }
            if (path == $"/api/authoring/v1/entries/{id}/diff") { return Reply.Json("""{"parts":[]}"""); }
            return Reply.Problem(404, "not found");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.GetAsync(id, "en", CancellationToken.None);
        var byKey = detail.Fields.ToDictionary(f => f.Key);

        Assert.Equal("\"Hei \\\"there\\\"\"", byKey["heading"].Raw);
        Assert.Equal("123456789012345678901234567890", byKey["count"].Raw);
        Assert.Equal(body, byKey["body"].Raw);
        Assert.Equal("Read the [guide](aronia:" + EntryId + ") first.", byKey["body"].Markdown!.Text);
        Assert.Null(byKey["body"].Markdown!.Reason);
        Assert.Equal("null", byKey["note"].Raw);
        Assert.Null(byKey["note"].Text);
        Assert.Null(byKey["note"].Markdown);
        Assert.Null(byKey["missing"].Raw);
        Assert.Equal("""[{"key":"s1","type":"callout","fields":{}}]""", byKey["sections"].Raw);
        Assert.Null(byKey["sections"].Markdown);
        Assert.Null(byKey["heading"].Markdown);
    }

    [Fact(Timeout = 20000)]
    public async Task TableTypeHasTheSameEditorsAndComputedFieldsAreNotColumns()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"))
            .Replace("\"fields\":[", "\"computed\":[{\"key\":\"readingMinutes\",\"kind\":\"number\"}],\"fields\":[", StringComparison.Ordinal);
        var handler = Sample.Host(schema, request =>
            request.RequestUri!.AbsolutePath == "/api/authoring/v1/entries" ? Reply.Json(Sample.Find()) : null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        Assert.Equal(["heading", "readingMinutes"], table.Type.Fields.Select(f => f.Key));
        Assert.Equal("Computed values are read-only.", table.Type.Fields[1].ReadOnly);
        Assert.DoesNotContain(table.Columns, c => c.Key == "readingMinutes");
    }

    [Fact(Timeout = 20000)]
    public void ASixteenMegabyteTextKeepsEveryCharacter()
    {
        var field = Info("text");
        var text = new string('a', 16 * 1024 * 1024);
        var raw = JsonEdit.Text(text).GetRawText();
        var detail = Detail(field, raw);
        Assert.Equal(text, FieldValues.Text(field, raw));
        Assert.False(FieldValues.Changed(field, detail, text));
    }

    /// <summary>The host may write a value in a way that this wouldn't.</summary>
    [Theory(Timeout = 20000)]
    [InlineData("instant", "\"2027-03-01T10:30:00.000+01:00\"")]
    [InlineData("time", "\"09:30\"")]
    [InlineData("date", "\"soon\"")]
    [InlineData("number", "1.0")]
    [InlineData("decimal", "\"01.50\"")]
    [InlineData("json", "{ \"a\": 1, \"a\": 2 }")]
    public void AValueThatNobodyTouchedIsNoChange(string kind, string raw)
    {
        var field = Info(kind);
        Assert.False(FieldValues.Changed(field, Detail(field, raw), FieldValues.Text(field, raw)));
        var list = Info("list", kind);
        Assert.False(FieldValues.ChangedItems(list, $"[{raw}]", FieldValues.ItemTexts(list, $"[{raw}]")));
    }

    [Fact(Timeout = 20000)]
    public void WhatMarkdownWouldLoseIsSaidWithItsLine()
    {
        Assert.Empty(FieldValues.MarkdownNotes("# Hello\n\nSome **bold** text and [a link](https://example.com)."));
        var notes = FieldValues.MarkdownNotes("Hello\n\n![A cat](https://example.com/cat.png)\n\n[x](javascript:alert)");
        Assert.Contains(notes, n => n.StartsWith("Line 3: An image is left out", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.StartsWith("Line 5: A link with an unsafe address", StringComparison.Ordinal));
    }

    // A key with a dot.

    [Fact(Timeout = 20000)]
    public async Task FieldKeyWithADotFromAHostIsNeverWrittenAsATopLevelPatchKey()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("a.b", "text"), Sample.Field("heading", "text"));
        var handler = Sample.Host(schema);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var fields = workspace.Types.Single().Fields;
        Assert.Equal(["a.b", "heading"], fields.Select(f => f.Key));
        Assert.False(FieldValues.IsPatchKey(fields[0].Key));
        Assert.Throws<ArgumentException>(() => FieldValues.PatchKey(fields[0].Key));
        Assert.Equal("heading", FieldValues.PatchKey(fields[1].Key));
    }

    [Fact(Timeout = 20000)]
    public void AFieldKeyWithADotCantBeWrittenAsATopLevelPatchKey()
    {
        // Aronia's model generator only accepts field keys of ^[a-z][A-Za-z0-9]{0,63}$ and
        // Drafts.Parse reads a dot as the next path segment, with no escape.
        Assert.True(FieldValues.IsPatchKey("heading"));
        Assert.True(FieldValues.IsPatchKey("aB9"));
        Assert.False(FieldValues.IsPatchKey("a.b"));
        Assert.False(FieldValues.IsPatchKey("a[k:x]"));
        Assert.False(FieldValues.IsPatchKey("A"));
        Assert.False(FieldValues.IsPatchKey(""));
        Assert.False(FieldValues.IsPatchKey(new string('a', 65)));
        Assert.Equal("heading", FieldValues.PatchKey("heading"));
        var error = Assert.Throws<ArgumentException>(() => FieldValues.PatchKey("a.b"));
        Assert.Contains("a.b", error.Message, StringComparison.Ordinal);
        Assert.Contains("path", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
