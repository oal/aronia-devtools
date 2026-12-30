#pragma warning disable xUnit1051
using System.Text.Json.Nodes;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class FormTests
{
    private const string EntryId = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";

    private static async Task<Operation> OperationAsync(string name)
    {
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                return Reply.Json(OperationFixture.OperationsPage());
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json(OperationFixture.Access);
            }
            return Reply.Problem(404, "not found");
        });
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler, null, (_, _) => Task.CompletedTask);
        return (await new OperationCatalog(session).GetAsync(name, CancellationToken.None)).Operation;
    }

    [Fact(Timeout = 20000)]
    public async Task KeepsLeftOutNullAndValueApart()
    {
        var create = await OperationAsync("entries.create");
        var form = new Form(create, """{"type":"article","id":null}""");

        Assert.Equal(FormState.Value, form.Get("type").State);
        Assert.Equal("article", form.Get("type").Value.GetString());
        Assert.Equal(FormState.Null, form.Get("id").State);
        Assert.True(form.Get("id").IsNull);
        Assert.Equal(FormState.Absent, form.Get("site").State);
        Assert.False(form.Has("site"));
        Assert.True(form.Has("id"));
        Assert.Equal("""{"type":"article","id":null}""", form.Json);
        Assert.Empty(form.Errors);

        form.SetText("site", "main");
        Assert.Equal(FormState.Value, form.Get("site").State);
        Assert.Equal("main", form.Get("site").Value.GetString());

        form.SetNull("fields");
        Assert.Equal(FormState.Null, form.Get("fields").State);

        form.Remove("id");
        Assert.Equal(FormState.Absent, form.Get("id").State);
        Assert.Equal("""{"type":"article","site":"main","fields":null}""", form.Json);
    }

    [Fact(Timeout = 20000)]
    public async Task KeepsPropertiesItDoesNotKnow()
    {
        var create = await OperationAsync("entries.create");
        var form = new Form(create, """{"type":"article","custom":{"x":1},"site":"main","mystery":null}""");

        Assert.Equal("""{"type":"article","site":"main","custom":{"x":1},"mystery":null}""", form.Json);
        Assert.Equal(FormState.Value, form.Get("custom").State);
        Assert.Equal(FormState.Null, form.Get("mystery").State);

        form.SetText("site", "other");
        Assert.Equal("""{"type":"article","site":"other","custom":{"x":1},"mystery":null}""", form.Json);
        Assert.Empty(form.Errors);
    }

    [Fact(Timeout = 20000)]
    public async Task JsonIsStableForTheSameValuesInAnyOrder()
    {
        var find = await OperationAsync("entries.find");
        var first = new Form(find, """{"limit":10,"q":"spring","type":["article"]}""");
        var second = new Form(find, """{"type":["article"],"q":"spring","limit":10}""");
        Assert.Equal(first.Json, second.Json);
        Assert.Equal("""{"type":["article"],"q":"spring","limit":10}""", first.Json);

        var setA = new Form(find);
        setA.Set("limit", "10");
        setA.SetText("q", "spring");
        setA.Set("type", """["article"]""");
        var setB = new Form(find);
        setB.Set("type", """["article"]""");
        setB.SetText("q", "spring");
        setB.Set("limit", "10");
        Assert.Equal(setA.Json, setB.Json);
        Assert.Equal(first.Json, setA.Json);
        Assert.Equal(setA.Json, setA.ToJson());
    }

    [Fact(Timeout = 20000)]
    public async Task ReportsMissingRequiredInputsWithPointers()
    {
        var create = await OperationAsync("entries.create");
        var empty = new Form(create, "{}");
        var missing = Assert.Single(empty.Errors);
        Assert.Equal("/type", missing.Pointer);
        Assert.Contains("required", missing.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(empty.IsValid);

        var plans = await OperationAsync("plans.apply");
        var noPlan = new Form(plans, "{}");
        Assert.Contains(noPlan.Errors, e => e.Pointer == "/plan");

        var nested = new Form(plans, """{"plan":{"changeset":{}}}""");
        Assert.Contains(nested.Errors, e => e.Pointer == "/plan/changeset/title");
        Assert.DoesNotContain(nested.Errors, e => e.Pointer == "/plan");

        var update = await OperationAsync("entries.update");
        var missingInItems = new Form(update, $$"""{"entry":"{{EntryId}}","ops":[{}]}""");
        Assert.Contains(missingInItems.Errors, e => e.Pointer == "/ops/0/op");
        Assert.Contains(missingInItems.Errors, e => e.Pointer == "/ops/0/path");
        Assert.DoesNotContain(missingInItems.Errors, e => e.Pointer == "/entry");
    }

    [Fact(Timeout = 20000)]
    public async Task ReportsUnreadableValuesWithPointers()
    {
        var create = await OperationAsync("entries.create");
        Assert.Contains(new Form(create, """{"type":123}""").Errors, e => e.Pointer == "/type");
        Assert.Contains(new Form(create, """{"type":null}""").Errors, e => e.Pointer == "/type");
        Assert.Contains(new Form(create, """{"type":"article","id":{"x":1}}""").Errors, e => e.Pointer == "/id");
        Assert.DoesNotContain(new Form(create, """{"type":"article","id":null}""").Errors, e => e.Pointer == "/id");

        var find = await OperationAsync("entries.find");
        Assert.Contains(new Form(find, """{"limit":"ten"}""").Errors, e => e.Pointer == "/limit");
        Assert.Contains(new Form(find, """{"limit":1.5}""").Errors, e => e.Pointer == "/limit");
        Assert.Contains(new Form(find, """{"deleted":"yes"}""").Errors, e => e.Pointer == "/deleted");
        Assert.Contains(new Form(find, """{"type":"article"}""").Errors, e => e.Pointer == "/type");
        Assert.Empty(new Form(find, """{"limit":10,"deleted":true}""").Errors);

        var bots = await OperationAsync("statistics.bots");
        Assert.Contains(new Form(bots, """{"days":14}""").Errors, e => e.Pointer == "/days");
        Assert.Contains(new Form(bots, """{"days":14}""").Errors, e => e.Message.Contains("7", StringComparison.Ordinal));
        Assert.Empty(new Form(bots, """{"days":7}""").Errors);
        Assert.Empty(new Form(bots, """{"days":null}""").Errors);

        var redirects = await OperationAsync("redirects.list");
        Assert.Empty(new Form(redirects, """{"origin":"manual"}""").Errors);
        Assert.Contains(new Form(redirects, """{"origin":"other"}""").Errors, e => e.Pointer == "/origin");

        var plans = await OperationAsync("plans.apply");
        Assert.Contains(new Form(plans, """{"plan":"text"}""").Errors, e => e.Pointer == "/plan");

        var update = await OperationAsync("entries.update");
        var wrongItems = new Form(update, $$"""{"entry":"{{EntryId}}","ops":[{"op":"bogus","path":"sections"}]}""");
        Assert.Contains(wrongItems.Errors, e => e.Pointer == "/ops/0/op");
        Assert.Contains(new Form(update, $$"""{"entry":"{{EntryId}}","unset":[1]}""").Errors, e => e.Pointer == "/unset/0");
    }

    [Fact(Timeout = 20000)]
    public async Task FindsTheInputForAPointerOrTheNearestParent()
    {
        var update = await OperationAsync("entries.update");
        var form = new Form(update);
        Assert.Equal("op", form.Find("/ops/0/op")?.Key);
        Assert.Equal(InputKind.Choice, form.Find("/ops/0/op")?.Kind);
        Assert.Equal("ops", form.Find("/ops/0/missing")?.Key);
        Assert.Equal("ops", form.Find("/ops")?.Key);
        Assert.Equal("set", form.Find("/set/heading")?.Key);
        Assert.Equal("entry", form.Find("entry")?.Key);
        Assert.Equal("entry", form.Find("/entry")?.Key);
        Assert.Null(form.Find("/nope"));
        Assert.Null(form.Find(""));
        Assert.Equal("op", form.InputAt("/ops/0/op")?.Key);

        var plans = await OperationAsync("plans.apply");
        var planForm = new Form(plans);
        Assert.Equal("title", planForm.Find("/plan/changeset/title")?.Key);
        Assert.Equal("changeset", planForm.Find("/plan/changeset/missing")?.Key);
        Assert.Equal("publishedAt", planForm.Find("/plan/steps/0/publishedAt")?.Key);

        var tree = await OperationAsync("example.tree");
        var treeForm = new Form(tree);
        Assert.Equal("child", treeForm.Find("/root/child")?.Key);
        Assert.Equal(InputKind.Json, treeForm.Find("/root/child")?.Kind);

        var escaped = new Form(new Operation("example.escape", "", Effect.Read,
            [new Input("a/b", InputKind.Text, false), new Input("c~d", InputKind.Text, false)]));
        Assert.Equal("a/b", escaped.Find("/a~1b")?.Key);
        Assert.Equal("c~d", escaped.Find("/c~0d")?.Key);
    }

    [Fact(Timeout = 20000)]
    public async Task ReadingAndSettingJsonTextReportsWhatItCannotRead()
    {
        var create = await OperationAsync("entries.create");
        var bad = new Form(create, "{bad");
        Assert.Contains(bad.Errors, e => e.Pointer == "" && e.Message.Contains("readable", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("{}", bad.Json);

        var notObject = new Form(create, "[]");
        Assert.Contains(notObject.Errors, e => e.Pointer == "" && e.Message.Contains("object", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("{}", notObject.Json);

        var find = await OperationAsync("entries.find");
        var form = new Form(find, """{"limit":5}""");
        Assert.False(form.Set("limit", "{bad"));
        Assert.Equal(5, form.Get("limit").Value.GetInt64());
        Assert.Contains(form.Errors, e => e.Pointer == "/limit");
        Assert.False(form.IsValid);

        Assert.True(form.Set("limit", "10"));
        Assert.Equal(10, form.Get("limit").Value.GetInt64());
        Assert.DoesNotContain(form.Errors, e => e.Pointer == "/limit");
        Assert.True(form.Set("limit", "null"));
        Assert.True(form.Get("limit").IsNull);
        Assert.True(form.Set("limit", "   "));
        Assert.True(form.Get("limit").IsAbsent);

        form.SetText("q", "hello \"world\"");
        form.SetNull("site");
        form.Set("unknown", """{"kept":true}""");
        Assert.Equal("""{"site":null,"q":"hello \"world\"","unknown":{"kept":true}}""", form.Json);
    }

    [Fact(Timeout = 20000)]
    public async Task JsonToFormToJsonHasNoLoss()
    {
        var update = await OperationAsync("entries.update");
        var start = $$"""
            {
              "entry": "{{EntryId}}",
              "locale": "en",
              "set": { "heading": "Hello", "nested": { "a": [1, 2] } },
              "unset": ["summary"],
              "ops": [{ "op": "insert", "path": "sections", "value": { "type": "hero" } }],
              "baseRevision": 3,
              "changeset": null,
              "target": "shared",
              "unknown": { "kept": true }
            }
            """;
        var form = new Form(update, start);
        Assert.Empty(form.Errors);
        var once = form.Json;
        Assert.Equal("""{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","locale":"en","set":{"heading":"Hello","nested":{"a":[1,2]}},"unset":["summary"],"ops":[{"op":"insert","path":"sections","value":{"type":"hero"}}],"baseRevision":3,"changeset":null,"target":"shared","unknown":{"kept":true}}""", once);

        var again = new Form(update, once);
        Assert.Empty(again.Errors);
        Assert.Equal(once, again.Json);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(start), JsonNode.Parse(once)));
    }
}
