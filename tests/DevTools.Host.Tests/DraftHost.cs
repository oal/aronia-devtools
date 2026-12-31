using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace DevTools.Host.Tests;

/// <summary>
/// A made-up host that keeps drafts as a real one does, as far as saving needs: a revision for each field in each layer, one that says no to a revision of
/// another layer, answers kept by their key, and a changeset that can end at any time.
/// </summary>
internal sealed class DraftHost
{
    public const string Api = "/api/authoring/v1/";
    public static readonly Guid Spring = new("0195f3b0-1a2b-7c3d-8e4f-000000000001"), Autumn = new("0195f3b0-1a2b-7c3d-8e4f-000000000002");
    public static readonly Guid Live = new("0195f3a2-5b1c-7d2e-8f3a-000000000001"), Drafted = new("0195f3a2-5b1c-7d2e-8f3a-000000000002"), Other = new("0195f3a2-5b1c-7d2e-8f3a-000000000003");
    private static readonly string Article = Sample.TitledType("article", "page", "heading", Sample.Field("heading", "text", true), Sample.Field("summary", "text", true),
        Sample.Field("words", "number"), Sample.Field("author", "ref"), Sample.Field("a.b", "text"));

    internal sealed class Layer { public JsonObject Fields = []; public Dictionary<string, long> Changed = []; public long Revision; }
    internal sealed class Item { public Layer? Published, Shared; public Dictionary<Guid, Layer> Own = []; public long Last; public string[] Locales = ["en"]; }
    internal sealed record Call(string Method, string Path, JsonObject Body, string? Key, string? Token);
    internal sealed class Changeset { public string Title = "Spring", State = "open", Owner = "u1"; }

    public readonly Dictionary<Guid, Item> Items = [];
    public readonly Dictionary<Guid, Changeset> Changesets = new() { [Spring] = new(), [Autumn] = new() { Title = "Autumn" } };
    public readonly List<Call> Writes = [];
    public readonly List<string> Reads = [];
    private readonly Dictionary<string, (int Status, string Text)> _answers = [];
    public readonly FakeClock Clock = new(new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    public string Kind = "development", Url = "http://localhost:5000/", Without = "", UpdateEffect = "write";

    /// <summary>Looks at each write before it is carried out. Whatever it throws or gives is the answer, and then nothing is done.</summary>
    public Func<Call, HttpResponseMessage?>? Before;

    /// <summary>Whether the answer to this write is lost after it was carried out.</summary>
    public Func<Call, bool> Lose = _ => false;
    public Func<string, Task>? Reading;
    public Action<JsonObject>? Change;

    /// <summary>What every read answers as the author, as written.</summary>
    public string? Raw;

    public DraftHost()
    {
        Items[Live] = new() { Published = Of("Live", 10, 3), Last = 3 };
        Items[Other] = new() { Published = Of("Other", 20, 2), Last = 2 };
        Items[Drafted] = new() { Shared = Of("Drafted", 30, 7), Last = 7 };
    }

    public static Layer Of(string heading, int words, long revision) =>
        new() { Fields = new() { ["heading"] = heading, ["summary"] = null, ["words"] = words, ["author"] = null }, Revision = revision };

    public IReadOnlyList<Call> Named(string part) { lock (this) { return [.. Writes.Where(w => w.Path.Contains(part, StringComparison.Ordinal) || w.Method == part)]; } }
    public IReadOnlyList<Call> Saves => Named("PATCH");
    public IReadOnlyList<Call> Made => [.. Named("changesets").Where(w => w.Path == "changesets")];

    public async Task<Workspace> OpenAsync(string name = "main", Func<string, CancellationToken, Task<string?>>? renew = null, TimeSpan? timeout = null)
    {
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath[Api.Length..];
            if (request.Method == HttpMethod.Get)
            {
                lock (this) { Reads.Add(request.RequestUri.PathAndQuery[Api.Length..]); }
                if (Reading is { } wait) { await wait(request.RequestUri.PathAndQuery[Api.Length..]); }
                lock (this) { return Get(path, request.RequestUri); }
            }
            // A real answer never comes before the caller has begun to wait.
            await Task.Delay(1, CancellationToken.None);
            string? Header(string header) => request.Headers.TryGetValues(header, out var values) ? values.First() : null;
            var call = new Call(request.Method.Method, path, (JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!, Header("Idempotency-Key"), Header("Aronia-Confirm-Token"));
            lock (this)
            {
                Writes.Add(call);
                if (Before?.Invoke(call) is { } instead) { return instead; }
                var (status, text) = Write(call);
                if (Lose(call)) { throw new HttpRequestException("reset"); }
                return Reply.Json(text, status);
            }
        });
        var session = new HostSession(new Uri(Url), "tok", false, handler, renew, (_, _) => Task.CompletedTask, null, Clock.Read, timeout, () => Clock.Now - DateTimeOffset.UnixEpoch);
        return await Workspace.ConnectAsync(new EnvironmentRef(name, new Uri(Url), null, true), session, CancellationToken.None);
    }

    /// <summary>What a colleague or another window saves.</summary>
    public void Edit(Guid id, Guid changeset, string key, JsonNode? value)
    {
        lock (this) { Put(Fork(Items[id], changeset), Items[id], key, value); }
    }

    /// <summary>Publishes it, or closes it without.</summary>
    public void End(Guid changeset, string state = "published")
    {
        lock (this)
        {
            Changesets[changeset].State = state;
            foreach (var item in Items.Values.Where(i => i.Own.ContainsKey(changeset)))
            {
                if (state == "published") { item.Published = item.Own[changeset]; }
                item.Own.Remove(changeset);
            }
        }
    }

    public static string Text(JsonNode? node) => node?.ToJsonString() ?? "null";
    public string Value(Guid id, Guid changeset, string key) { lock (this) { return Text(View(Items[id], changeset).Fields[key]); } }

    private static Layer View(Item item, Guid? changeset) =>
        changeset is { } c ? item.Own.GetValueOrDefault(c) ?? item.Published ?? new() { Fields = new() { ["heading"] = null, ["summary"] = null, ["words"] = null, ["author"] = null } } : item.Shared ?? item.Published!;

    private static Layer Fork(Item item, Guid changeset)
    {
        if (item.Own.TryGetValue(changeset, out var own)) { return own; }
        var from = item.Published ?? item.Shared!;
        return item.Own[changeset] = new() { Fields = (JsonObject)from.Fields.DeepClone(), Changed = new(from.Changed), Revision = ++item.Last };
    }

    private static void Put(Layer layer, Item item, string key, JsonNode? value)
    {
        (layer.Fields[key], layer.Revision) = (value?.DeepClone(), ++item.Last);
        layer.Changed[key] = layer.Revision;
    }

    private (int, string) Write(Call call)
    {
        if (call.Key is null) { return Problem(400, "badInput", "No key."); }
        if (_answers.TryGetValue(call.Key, out var kept)) { return kept; }
        // As the host does: the key first, and then the token.
        if (call.Token is not null) { return Problem(400, "badConfirmToken", "The confirm token is unknown."); }
        var answer = Carry(call);
        if (answer.Item1 < 300) { _answers[call.Key] = answer; }
        return answer;
    }

    private (int, string) Carry(Call call)
    {
        var parts = call.Path.Split('/');
        if (call.Method == "POST" && call.Path == "changesets")
        {
            var id = Guid.CreateVersion7();
            Changesets[id] = new() { Title = (string)call.Body["title"]! };
            return (201, Describe(id));
        }
        if (call.Method == "POST" && parts is ["changesets", var into, "entries"])
        {
            if (Changesets[Guid.Parse(into)].State != "open") { return Problem(409, "changesetNotOpen", "It isn't open."); }
            Fork(Items[Guid.Parse((string)call.Body["entry"]!)], Guid.Parse(into));
            return (200, Describe(Guid.Parse(into)));
        }
        if (call.Method != "PATCH" || parts is not ["entries", var entry]) { return Problem(404, "route", "No such route."); }
        var (item, changeset) = (Items[Guid.Parse(entry)], Guid.Parse((string)call.Body["changeset"]!));
        if (!Changesets.TryGetValue(changeset, out var target)) { return Problem(404, "changeset", "There is no such changeset."); }
        if (target.State is not ("open" or "in_review" or "approved")) { return Problem(409, "changesetNotOpen", "It isn't open."); }
        var shown = View(item, changeset);
        var set = ((JsonObject)call.Body["set"]!).Where(p => !JsonNode.DeepEquals(p.Value, shown.Fields[p.Key])).ToList();
        var seen = (long)call.Body["baseRevision"]!;
        if (set.FirstOrDefault(p => shown.Changed.GetValueOrDefault(p.Key) > seen).Key is { } key) { return Problem(409, "fieldConflict", $"'{key}' changed.", "/set/" + key); }
        if (set.Count > 0 && (seen > shown.Revision || seen < shown.Revision && item.Published?.Revision != seen && !shown.Changed.ContainsValue(seen))) { return Problem(409, "revisionMismatch", "Read in another view."); }
        var undo = new JsonObject();
        foreach (var (name, _) in set) { undo[name] = shown.Fields[name]?.DeepClone(); }
        if (set.Count > 0) { var own = Fork(item, changeset); foreach (var (name, value) in set) { Put(own, item, name, value); } }
        var after = View(item, changeset);
        var answer = new JsonObject
        {
            ["warnings"] = new JsonArray(new JsonObject { ["code"] = "tooShort", ["message"] = "The heading is short." }, new JsonObject { ["code"] = "invariantFields", ["message"] = "The locale 'en' was given." }),
            ["undo"] = set.Count == 0 ? null : new JsonObject
            {
                ["operation"] = "entries.update",
                ["input"] = new JsonObject { ["entry"] = entry, ["set"] = undo, ["baseRevision"] = after.Revision, ["locale"] = "en", ["changeset"] = changeset.ToString() },
            },
        };
        Change?.Invoke(answer);
        return (200, answer.ToJsonString());
    }

    private string Describe(Guid id)
    {
        var c = Changesets[id];
        return new JsonObject { ["id"] = id, ["title"] = c.Title, ["kind"] = "named", ["state"] = c.State, ["owner"] = new JsonObject { ["kind"] = "user", ["id"] = c.Owner, ["name"] = "Ada" }, ["updatedAt"] = "2026-03-01T10:00:00Z", ["entries"] = new JsonArray([.. Items.Where(i => i.Value.Own.ContainsKey(id)).Select(Part)]) }.ToJsonString();
    }

    private static JsonObject Part(KeyValuePair<Guid, Item> item) => new()
    {
        ["id"] = item.Key, ["changes"] = new JsonArray(),
        ["parts"] = new JsonArray([.. item.Value.Locales.Prepend(null).Select(l => new JsonObject { ["locale"] = l })]),
    };

    private static (int, string) Problem(int status, string reason, string detail, string pointer = "") =>
        (status, $$"""{"type":"urn:aronia:problem:x","title":"No","status":{{status}},"code":"x","reason":"{{reason}}","detail":{{Sample.Json(detail)}},"errors":[{"pointer":"{{pointer}}","code":"x","message":"changed"}]}""");

    private HttpResponseMessage Get(string path, Uri uri)
    {
        Guid? changeset = UrlQuery.Value(uri, "changeset") is { } text ? Guid.Parse(text) : null;
        HttpResponseMessage Gone() { var (status, body) = Problem(404, "changeset", "There is no such changeset."); return Reply.Json(body, status); }
        if (changeset is { } asked && !Changesets.ContainsKey(asked)) { return Gone(); }
        switch (path)
        {
            case "meta": return Reply.Json(Sample.Meta(environment: Kind));
            case "schema": return Reply.Json(Sample.Schema(Article));
            case "sites": return Reply.Json(Sample.Sites("en,nb"));
            case "operations": return Reply.Json(Catalog());
            case "access": return Reply.Json("""{"scopes":["*"],"operations":["entries.find","entries.get","changesets.list","changesets.get","entries.update","changesets.create","changesets.addEntry"]}""");
            case "changesets": return Reply.Json($$"""{"items":[{{string.Join(",", Changesets.Where(c => c.Value.State is not ("published" or "abandoned")).Select(c => Describe(c.Key)))}}],"next":null}""");
        }
        if (path.StartsWith("changesets/", StringComparison.Ordinal)) { return Guid.Parse(path[11..]) is var id && Changesets.ContainsKey(id) ? Reply.Json(Describe(id)) : Gone(); }
        if (path.EndsWith("/diff", StringComparison.Ordinal)) { return Reply.Json("""{"parts":[]}"""); }
        var item = Items[Guid.Parse(path["entries/".Length..])];
        var view = View(item, changeset);
        var drafted = changeset is { } c && item.Own.ContainsKey(c) || changeset is null && item.Shared is not null;
        return Reply.Json(new JsonObject
        {
            ["id"] = path["entries/".Length..], ["type"] = "article", ["locale"] = UrlQuery.Value(uri, "locale") ?? "en",
            ["sys"] = new JsonObject
            {
                ["title"] = "T", ["status"] = item.Published is null ? "unpublished" : drafted ? "changed" : "published", ["revision"] = view.Revision,
                ["locales"] = new JsonArray([.. (view.Revision == 0 ? [] : item.Locales).Select(l => (JsonNode)l)]),
            },
            ["fields"] = view.Fields.DeepClone(),
        }.ToJsonString().Replace("\"author\":null", $"\"author\":{Raw ?? "null"}", StringComparison.Ordinal));
    }

    private string Catalog()
    {
        string One(string name, string effect, string method, string path, params string[] inputs) => name == Without ? "" : new JsonObject
        {
            ["name"] = name, ["effect"] = effect, ["scope"] = "content:read", ["summary"] = "x", ["dryRun"] = effect != "read",
            ["http"] = new JsonObject { ["method"] = method, ["path"] = "/api/authoring/v1/" + path },
            ["input"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject(inputs.Where(i => i != Without).Select(i => KeyValuePair.Create(i, (JsonNode?)new JsonObject { ["type"] = "string" }))) },
        }.ToJsonString();
        var all = new[]
        {
            One("entries.find", "read", "GET", "entries", "changeset"), One("entries.get", "read", "GET", "entries/{entry}", "entry", "changeset"),
            One("changesets.list", "read", "GET", "changesets", "finished"), One("changesets.get", "read", "GET", "changesets/{changeset}", "changeset"),
            One("entries.update", UpdateEffect, "PATCH", "entries/{entry}", "entry", "locale", "set", "baseRevision", "changeset", "target"),
            One("changesets.create", "write", "POST", "changesets", "title"), One("changesets.addEntry", "write", "POST", "changesets/{changeset}/entries", "changeset", "entry", "parts"),
        };
        return $$"""{"items":[{{string.Join(",", all.Where(o => o.Length > 0))}}],"next":null}""";
    }
}
