using System.Text.Json.Nodes;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace DevTools.Host.Tests;

/// <summary>
/// A made-up host that applies plans of <c>set</c> steps. It keeps each entry in parts, "" being the fields that every language shares, and shows and forks them
/// as a real one was seen to: a part that the changeset lacks is shown as published or else with no values, a step forks it from the shared draft, and a step that
/// gives what is shown changes nothing.
/// </summary>
internal sealed class FieldHost
{
    private const string Api = "/api/authoring/v1/";
    public static readonly Guid Spring = new("0195f3b0-1a2b-7c3d-8e4f-000000000001");
    private static readonly string[] Localized = ["heading", "lead"];
    private static readonly string Types = string.Join(",",
        Sample.TitledType("article", "page", "heading", Sample.Field("heading", "text", true), Sample.Field("lead", "text", true), Sample.Field("words", "number"), Sample.Field("author", "ref")),
        Sample.TitledType("note", "entry", "heading", Sample.Field("heading", "text"), Sample.Field("words", "number"), Sample.Field("author", "ref"), Sample.Field("more", "refs"),
            Sample.Field("tags", "list", item: """{"kind":"text"}"""), Sample.Field("body", "richText"), Sample.Field("data", "json"), Sample.Field("fixed", "text", readOnly: true), Sample.Field("a.b", "text")));

    internal sealed class Part
    {
        public JsonObject? Live, Shared;
        public long SharedRevision = 5;
        public readonly Dictionary<Guid, (JsonObject Fields, long Revision)> Own = [];
    }

    internal sealed class Item
    {
        public required string Type;
        public readonly Dictionary<string, Part> Parts = [];
        public string Leases = "[]";
        public bool Gone, TakenDown;
        public long Last = 10;
    }

    internal sealed record Call(string Method, string Path, bool Dry, JsonObject Body, string? Key, string? Token);
    internal sealed class Changeset { public string Title = "Spring", State = "open"; }

    public readonly Dictionary<Guid, Item> Items = [];
    public readonly Dictionary<Guid, Changeset> Changesets = new() { [Spring] = new() };
    public readonly List<Call> Calls = [];
    public readonly List<string> Reads = [];
    private readonly Dictionary<string, (int Status, string Text)> _answers = [];
    public readonly FakeClock Clock = new(new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    /// <summary>Entries of a site that lacks a language, which can't be asked for in it.</summary>
    public readonly Dictionary<Guid, string> Lacking = [];
    public string Kind = "development", Url = "http://localhost:5000/", Without = "", PlanEffect = "write", Withheld = "";

    /// <summary>A confirm token that it gives with a dry run, which this version of the host doesn't for a plan that only drafts.</summary>
    public string? Gives;
    public bool SaysDry = true, PlanDestructive;

    /// <summary>What it answers instead, before anything is done.</summary>
    public Func<Call, HttpResponseMessage?>? Before;
    public Func<Call, bool> Lose = _ => false;
    public Action<string>? Reading;
    public Action<JsonObject>? Answer;
    public Func<Task>? Waiting;

    /// <summary>Whether it asks to wait instead of answering this reading.</summary>
    public Func<bool>? Limit;

    public static Guid Id(int n) => new($"0195f3a2-5b1c-7d2e-8f3a-{n:x12}");

    /// <summary>A published note.</summary>
    public Item Note(int n, string heading, int? words = 1)
    {
        var item = Items[Id(n)] = new() { Type = "note" };
        item.Parts[""] = new() { Live = new() { ["heading"] = heading, ["words"] = words } };
        return item;
    }

    /// <summary>A published article in the languages given.</summary>
    public Item Article(int n, string heading, params string[] locales)
    {
        var item = Items[Id(n)] = new() { Type = "article" };
        item.Parts[""] = new() { Live = new() { ["words"] = 1 } };
        foreach (var locale in locales.DefaultIfEmpty("en")) { item.Parts[locale] = new() { Live = new() { ["heading"] = heading } }; }
        return item;
    }

    /// <summary>Makes it one that was never published.</summary>
    public static void Unpublish(Item item) { foreach (var part in item.Parts.Values) { (part.Shared, part.Live) = (part.Live, null); } }

    public IReadOnlyList<Call> Dry { get { lock (this) { return [.. Calls.Where(c => c.Dry)]; } } }
    public IReadOnlyList<Call> Real { get { lock (this) { return [.. Calls.Where(c => !c.Dry)]; } } }

    public void Put(int n, string key, JsonNode? value, Guid? changeset = null, string locale = "en")
    {
        lock (this) { Set(Items[Id(n)], changeset ?? Spring, key, value, locale); }
    }

    public string Value(int n, string key, Guid? changeset = null, string locale = "en") { lock (this) { return View(Items[Id(n)], changeset ?? Spring, locale)[key]?.ToJsonString() ?? "null"; } }

    public async Task<Workspace> OpenAsync(string name = "main")
    {
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath[Api.Length..];
            if (request.Method == HttpMethod.Get)
            {
                lock (this)
                {
                    Reads.Add(request.RequestUri.PathAndQuery[Api.Length..]);
                    Reading?.Invoke(request.RequestUri.PathAndQuery[Api.Length..]);
                    return Limit?.Invoke() == true
                        ? Reply.Json("""{"type":"urn:aronia:problem:rateLimited","status":429,"reason":"rateLimited","detail":"Wait."}""", 429) : Get(path, request.RequestUri);
                }
            }
            await Task.Delay(1, CancellationToken.None);
            string? Header(string header) => request.Headers.TryGetValues(header, out var values) ? values.First() : null;
            var dry = Header("Aronia-Dry-Run") == "true" && UrlQuery.Value(request.RequestUri, "dryRun") == "true";
            var call = new Call(request.Method.Method, path, dry, (JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!, Header("Idempotency-Key"), Header("Aronia-Confirm-Token"));
            lock (this)
            {
                Calls.Add(call);
                if (Before?.Invoke(call) is { } instead) { return instead; }
                var (status, text) = Write(call);
                if (Lose(call)) { throw new HttpRequestException("reset"); }
                return Reply.Json(text, status, dry && SaysDry ? Gives is null ? [("Aronia-Dry-Run", "true")] : [("Aronia-Dry-Run", "true"), ("Aronia-Confirm-Token", Gives)] : []);
            }
        });
        var session = new HostSession(new Uri(Url), "tok", false, handler, null, (_, _) => Waiting?.Invoke() ?? Task.CompletedTask, null, Clock.Read, null, () => Clock.Now - DateTimeOffset.UnixEpoch);
        return await Workspace.ConnectAsync(new EnvironmentRef(name, new Uri(Url), null, true), session, CancellationToken.None);
    }

    private static string PartOf(Item item, string key, string locale) => item.Type == "article" && Localized.Contains(key) ? locale : "";
    private static IEnumerable<string> PartsIn(Item item, string locale) => item.Type == "article" ? ["", locale] : [""];

    private static JsonObject View(Item item, Guid? changeset, string locale)
    {
        var fields = new JsonObject { ["heading"] = null, ["words"] = null, ["author"] = null };
        foreach (var name in PartsIn(item, locale))
        {
            if (!item.Parts.TryGetValue(name, out var part)) { continue; }
            var shown = changeset is { } c ? part.Own.TryGetValue(c, out var own) ? own.Fields : part.Live : part.Shared ?? part.Live;
            foreach (var (key, value) in shown ?? []) { fields[key] = value?.DeepClone(); }
        }
        return fields;
    }

    /// <summary>What a step does. Gives whether it changed anything.</summary>
    private static bool Set(Item item, Guid changeset, string key, JsonNode? value, string locale)
    {
        if (JsonNode.DeepEquals(View(item, changeset, locale)[key], value)) { return false; }
        var name = PartOf(item, key, locale);
        if (!item.Parts.TryGetValue(name, out var part)) { part = item.Parts[name] = new(); }
        var from = part.Own.TryGetValue(changeset, out var own) ? own.Fields : part.Live ?? part.Shared ?? [];
        var fields = (JsonObject)from.DeepClone();
        fields[key] = value?.DeepClone();
        part.Own[changeset] = (fields, ++item.Last);
        return true;
    }

    private static Item Copy(Item item)
    {
        var copy = new Item { Type = item.Type, Last = item.Last, Gone = item.Gone, TakenDown = item.TakenDown };
        foreach (var (name, part) in item.Parts)
        {
            var other = copy.Parts[name] = new() { Live = part.Live, Shared = part.Shared, SharedRevision = part.SharedRevision };
            foreach (var (id, own) in part.Own) { other.Own[id] = own; }
        }
        return copy;
    }

    private (int, string) Write(Call call)
    {
        if (call.Dry) { return Carry(call); }
        if (call.Key is null) { return Problem(400, "badInput", "No key."); }
        if (_answers.TryGetValue(call.Key, out var kept)) { return kept; }
        if (call.Token != Gives) { return Problem(400, "badConfirmToken", "The confirm token is unknown."); }
        var answer = Carry(call);
        if (answer.Item1 < 300) { _answers[call.Key] = answer; }
        return answer;
    }

    private (int, string) Carry(Call call)
    {
        if (call.Path == "changesets") { return (201, Describe(Make((string)call.Body["title"]!))); }
        if (call.Method == "PATCH")
        {
            var (entry, into) = (Items[Guid.Parse(call.Path["entries/".Length..])], Guid.Parse((string)call.Body["changeset"]!));
            foreach (var (key, value) in (JsonObject)call.Body["set"]!) { Set(entry, into, key, value, (string?)call.Body["locale"] ?? "en"); }
            return (200, """{"warnings":[],"undo":null}""");
        }
        if (call.Path != "plans/apply") { return Problem(404, "route", "No such route."); }
        var plan = (JsonObject)call.Body["plan"]!;
        var named = (string?)plan["changeset"]!["id"];
        if (named is not null && !Changesets.ContainsKey(Guid.Parse(named))) { return Problem(404, "changeset", "There is no such changeset."); }
        if (named is not null && Changesets[Guid.Parse(named)].State != "open") { return Problem(409, "changesetNotOpen", "It isn't open."); }
        var changeset = named is null ? Guid.CreateVersion7() : Guid.Parse(named);
        // All or nothing: it goes on a copy, which is kept when every step was taken.
        var copies = new Dictionary<Guid, Item>();
        var steps = new JsonArray();
        foreach (var (node, index) in plan["steps"]!.AsArray().Select((s, i) => ((JsonObject)s!, i)))
        {
            var id = Guid.Parse((string)node["set"]!);
            (int, string) No(int status, string reason, string text, string pointer = "") => Problem(status, reason, $"Step {index} (set '{id}'): {text}", pointer);
            if (!Items.TryGetValue(id, out var item) || item.Gone) { return No(404, "entry", $"There is no entry '{id}'."); }
            if (item.TakenDown) { return No(400, "badInput", "The changeset deletes the entry, so it can't also draft it."); }
            item = copies[id] = Copy(item);
            var changed = false;
            foreach (var (key, value) in (JsonObject)node["fields"]!)
            {
                if (key == "words" && value?.GetValueKind() == System.Text.Json.JsonValueKind.Number && (double)value < 0) { return No(422, "fieldInvalid", "The input is invalid.", $"/plan/steps/{index}/fields/words"); }
                changed |= Set(item, changeset, key, value, (string?)node["locale"] ?? "en");
            }
            steps.Add(new JsonObject { ["index"] = index, ["action"] = "set", ["entry"] = id, ["outcome"] = changed ? "updated" : "unchanged" });
        }
        var warnings = new JsonArray();
        if (steps.Count > 0) { warnings.Add(new JsonObject { ["code"] = "tooShort", ["path"] = "/steps/0/fields/heading", ["message"] = $"Step 0 (set '{steps[0]!["entry"]}'): The heading is short." }); }
        if (!call.Dry)
        {
            foreach (var (id, item) in copies) { Items[id] = item; }
            if (named is null) { Changesets[changeset] = new() { Title = (string)plan["changeset"]!["title"]! }; }
        }
        var answer = new JsonObject { ["changeset"] = changeset, ["steps"] = steps, ["published"] = false, ["dryRun"] = call.Dry, ["warnings"] = warnings };
        Answer?.Invoke(answer);
        return (200, answer.ToJsonString());
    }

    public Guid Make(string title) { var id = Guid.CreateVersion7(); Changesets[id] = new() { Title = title }; return id; }

    private static (int, string) Problem(int status, string reason, string detail, string pointer = "") =>
        (status, $$"""{"type":"urn:aronia:problem:x","title":"No","status":{{status}},"code":"x","reason":"{{reason}}","detail":{{Sample.Json(detail)}},"errors":[{{(pointer.Length == 0 ? "" : $$"""{"pointer":"{{pointer}}","code":"x","message":"must be at least 0"}""")}}]}""");

    private string Describe(Guid id) => new JsonObject
    {
        ["id"] = id, ["title"] = Changesets[id].Title, ["kind"] = "named", ["state"] = Changesets[id].State, ["owner"] = new JsonObject { ["kind"] = "user", ["id"] = "u1", ["name"] = "Ada" },
        ["updatedAt"] = "2026-03-01T10:00:00Z",
        ["entries"] = new JsonArray([.. Items.Where(i => i.Value.Parts.Values.Any(p => p.Own.ContainsKey(id))).Select(i => new JsonObject
        {
            ["id"] = i.Key, ["changes"] = new JsonArray(),
            ["parts"] = new JsonArray([.. i.Value.Parts.Where(p => p.Value.Own.ContainsKey(id)).Select(p => new JsonObject { ["locale"] = p.Key.Length == 0 ? null : p.Key, ["revision"] = p.Value.Own[id].Revision })]),
        })]),
    }.ToJsonString();

    private JsonObject Entry(Guid id, Item item, Guid? changeset, string locale)
    {
        var (languages, live) = (item.Type == "article", PartsIn(item, locale).All(p => item.Parts.GetValueOrDefault(p)?.Live is not null));
        var fields = View(item, changeset, locale);
        var drafted = PartsIn(item, locale).Select(p => item.Parts.GetValueOrDefault(p)).OfType<Part>().Any(p => changeset is { } c ? p.Own.ContainsKey(c) : p.Shared is not null);
        return new JsonObject
        {
            ["id"] = id, ["type"] = item.Type, ["locale"] = languages ? locale : null,
            ["sys"] = new JsonObject
            {
                ["title"] = fields["heading"]?.DeepClone(), ["status"] = !live ? "unpublished" : drafted ? "changed" : "published",
                ["revision"] = PartsIn(item, locale).Select(p => item.Parts.GetValueOrDefault(p)).OfType<Part>().Max(p => changeset is { } c ? p.Own.TryGetValue(c, out var own) ? own.Revision : p.Live is null ? 0 : 1 : p.Shared is null ? 1 : p.SharedRevision),
                ["locales"] = new JsonArray([.. item.Parts.Where(p => p.Key.Length > 0 && (p.Value.Live is not null || (changeset is { } c ? p.Value.Own.ContainsKey(c) : p.Value.Shared is not null))).Select(p => (JsonNode)p.Key)]),
                ["leases"] = JsonNode.Parse(item.Leases),
            },
            ["fields"] = fields, ["withheld"] = Withheld.Length == 0 ? new JsonArray() : new JsonArray(Withheld),
        };
    }

    private HttpResponseMessage Get(string path, Uri uri)
    {
        Guid? changeset = UrlQuery.Value(uri, "changeset") is { } text ? Guid.Parse(text) : null;
        HttpResponseMessage Not(string what) { var (status, body) = Problem(404, what, $"There is no such {what}."); return Reply.Json(body, status); }
        if (changeset is { } asked && !Changesets.ContainsKey(asked)) { return Not("changeset"); }
        switch (path)
        {
            case "meta": return Reply.Json(Sample.Meta(environment: Kind));
            case "schema": return Reply.Json(Sample.Schema(Types));
            case "sites": return Reply.Json(Sample.Sites("en,nb"));
            case "operations": return Reply.Json(Catalog());
            case "access": return Reply.Json("""{"scopes":["*"],"operations":["entries.find","entries.get","changesets.list","changesets.get","entries.update","changesets.create","changesets.addEntry","plans.apply"]}""");
            case "changesets": return Reply.Json($$"""{"items":[{{string.Join(",", Changesets.Where(c => c.Value.State is not ("published" or "abandoned")).Select(c => Describe(c.Key)))}}],"next":null}""");
            case "entries":
                var locale = UrlQuery.Value(uri, "locale") ?? "en";
                return Reply.Json(Sample.Find([.. Items.Where(i => !i.Value.Gone && i.Value.Type == UrlQuery.Value(uri, "type")).Take(100).Select(i =>
                {
                    var view = Entry(i.Key, i.Value, changeset, locale);
                    return Sample.Summary(i.Key, i.Value.Type, (string?)view["sys"]!["title"], (string)view["sys"]!["status"]!, locale: locale, fields: view["fields"]!.ToJsonString());
                })]));
        }
        if (path.StartsWith("changesets/", StringComparison.Ordinal)) { return Guid.Parse(path[11..]) is var id && Changesets.ContainsKey(id) ? Reply.Json(Describe(id)) : Not("changeset"); }
        var parts = path.Split('/');
        if (!Items.TryGetValue(Guid.Parse(parts[1]), out var item) || item.Gone) { return Not("entry"); }
        if (Lacking.TryGetValue(Guid.Parse(parts[1]), out var lacks) && UrlQuery.Value(uri, "locale") == lacks)
        {
            var (status, body) = Problem(400, "badInput", $"The locale '{lacks}' isn't one of the entry's site locales.");
            return Reply.Json(body, status);
        }
        if (parts is [_, _, "diff"])
        {
            var changes = item.Parts.Values.Where(p => p is { Live: not null, Shared: not null }).SelectMany(p => p.Shared!.Where(f => !JsonNode.DeepEquals(f.Value, p.Live![f.Key]))
                .Select(f => (JsonNode)new JsonObject { ["path"] = f.Key, ["before"] = p.Live![f.Key]?.DeepClone(), ["after"] = f.Value?.DeepClone() }));
            return Reply.Json(new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["changes"] = new JsonArray([.. changes]) }) }.ToJsonString());
        }
        return Reply.Json(Entry(Guid.Parse(parts[1]), item, changeset, UrlQuery.Value(uri, "locale") ?? "en").ToJsonString());
    }

    private string Catalog()
    {
        string One(string name, string effect, string method, string path, params string[] inputs) => name == Without ? "" : new JsonObject
        {
            ["name"] = name, ["effect"] = effect, ["scope"] = "content:read", ["summary"] = "x", ["dryRun"] = effect != "read", ["destructive"] = name == "plans.apply" && PlanDestructive,
            ["http"] = new JsonObject { ["method"] = method, ["path"] = Api + path },
            ["input"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject(inputs.Select(i => KeyValuePair.Create(i, (JsonNode?)new JsonObject { ["type"] = "string" }))) },
        }.ToJsonString();
        var all = new[]
        {
            One("entries.find", "read", "GET", "entries", "changeset"), One("entries.get", "read", "GET", "entries/{entry}", "entry", "changeset"),
            One("changesets.list", "read", "GET", "changesets", "finished"), One("changesets.get", "read", "GET", "changesets/{changeset}", "changeset"),
            One("entries.update", "write", "PATCH", "entries/{entry}", "entry", "locale", "set", "baseRevision", "changeset", "target"),
            One("changesets.create", "write", "POST", "changesets", "title"), One("changesets.addEntry", "write", "POST", "changesets/{changeset}/entries", "changeset", "entry", "parts"),
            One("plans.apply", PlanEffect, "POST", "plans/apply", "plan"),
        };
        return $$"""{"items":[{{string.Join(",", all.Where(o => o.Length > 0))}}],"next":null}""";
    }
}
