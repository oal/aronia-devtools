#pragma warning disable xUnit1051
using System.Text.Json.Nodes;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>
/// A real host keeps the shared fields and each language of an entry as parts, and a changeset can have some of them. For a part it hasn't, a read through it
/// gives default values, or what was last published, with no mark that says so. Each answer here was seen on a real host.
/// </summary>
public class SavingPartsTests
{
    private const string Api = "/api/authoring/v1/";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly Guid Id = new("0195f3a2-5b1c-7d2e-8f3a-000000000001"), Spring = new("0195f3b0-1a2b-7c3d-8e4f-000000000001");

    private sealed class Part
    {
        public JsonObject? Shared, Last, Own;
        public bool Live;
        public long OwnRevision;
        public JsonObject? Seen(bool changeset) => changeset ? Own ?? Last : Shared ?? Last;
        public bool Exists(bool changeset) => Live || (changeset ? Own : Shared) is not null;
    }

    /// <summary>One entry in parts, "" being the fields that every language shares.</summary>
    private sealed class PartsHost(bool languages)
    {
        public readonly Dictionary<string, Part> Parts = [];
        public readonly List<string> Writes = [];
        public string Url = "http://localhost:5000/", Kind = "development";
        private long _last = 5;

        private string[] Keys(string part) => part.Length > 0 ? ["heading", "lead"] : languages ? ["words"] : ["heading", "lead", "words"];
        private string PartOf(string key, string locale) => languages && key != "words" ? locale : "";

        public string Own(string part, string key) => Parts[part].Own![key]?.ToJsonString() ?? "null";

        public async Task<Workspace> OpenAsync()
        {
            var type = Sample.TitledType("note", "entry", "heading", Sample.Field("heading", "text", languages), Sample.Field("lead", "text", languages), Sample.Field("words", "number"));
            var handler = FakeHandler.ForAsync(async (request, ct) =>
            {
                var path = request.RequestUri!.AbsolutePath[Api.Length..];
                var body = request.Method == HttpMethod.Get ? null : (JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                return path switch
                {
                    "meta" => Reply.Json(Sample.Meta(environment: Kind)),
                    "schema" => Reply.Json(Sample.Schema(type)),
                    "sites" => Reply.Json(Sample.Sites("en,nb")),
                    "operations" => Reply.Json(Catalog),
                    "access" => Reply.Json("""{"scopes":["*"],"operations":["entries.find","entries.get","changesets.list","changesets.get","entries.update","changesets.create","changesets.addEntry"]}"""),
                    _ when path.EndsWith("/diff", StringComparison.Ordinal) => Reply.Json("""{"parts":[]}"""),
                    _ when body is not null => Write(path, body),
                    _ when path.StartsWith("changesets/", StringComparison.Ordinal) => Reply.Json(Changeset()),
                    _ => Reply.Json(View(UrlQuery.Value(request.RequestUri, "locale") ?? "en", UrlQuery.Value(request.RequestUri, "changeset") is not null).ToJsonString()),
                };
            });
            var session = new HostSession(new Uri(Url), "tok", false, handler, null, (_, _) => Task.CompletedTask);
            return await Workspace.ConnectAsync(new EnvironmentRef("main", new Uri(Url), null, true), session, None);
        }

        private IEnumerable<Part> Of(string locale) => new[] { "", locale }.Distinct().Select(p => Parts.GetValueOrDefault(p)).OfType<Part>();

        private JsonObject View(string locale, bool changeset)
        {
            var fields = new JsonObject();
            foreach (var part in new[] { "", locale }.Take(languages ? 2 : 1))
            {
                foreach (var key in Keys(part)) { fields[key] = Parts.GetValueOrDefault(part)?.Seen(changeset)?[key]?.DeepClone(); }
            }
            var live = Parts[""].Live && (!languages || Parts.GetValueOrDefault(locale)?.Live == true);
            return new JsonObject
            {
                ["id"] = Id, ["type"] = "note", ["locale"] = locale,
                ["sys"] = new JsonObject
                {
                    ["title"] = fields["heading"]?.DeepClone(), ["status"] = live ? "published" : "unpublished",
                    ["revision"] = Of(languages ? locale : "").Max(p => changeset ? p.Own is not null ? p.OwnRevision : p.Last is null ? 0 : 1 : 5),
                    ["locales"] = new JsonArray([.. Parts.Where(p => p.Key.Length > 0 && p.Value.Exists(changeset)).Select(p => (JsonNode)p.Key)]),
                },
                ["fields"] = fields,
            };
        }

        private string Changeset() => new JsonObject
        {
            ["id"] = Spring, ["title"] = "Spring", ["kind"] = "named", ["state"] = "open", ["owner"] = new JsonObject { ["kind"] = "user", ["id"] = "u1" }, ["updatedAt"] = "2026-03-01T10:00:00Z",
            ["entries"] = Parts.Values.All(p => p.Own is null) ? new JsonArray() : new JsonArray(new JsonObject
            {
                ["id"] = Id,
                ["parts"] = new JsonArray([.. Parts.Where(p => p.Value.Own is not null).Select(p => new JsonObject { ["locale"] = p.Key.Length == 0 ? null : p.Key, ["revision"] = p.Value.OwnRevision })]),
                ["changes"] = new JsonArray(),
            }),
        }.ToJsonString();

        private void Fork(Part part) => (part.Own, part.OwnRevision) = (part.Own ?? (JsonObject)(part.Live ? part.Last : part.Shared)!.DeepClone(), part.Own is null ? ++_last : part.OwnRevision);

        private HttpResponseMessage Write(string path, JsonObject body)
        {
            Writes.Add($"{path[..path.IndexOf('/', StringComparison.Ordinal)]} {body.ToJsonString()}");
            if (path.StartsWith("changesets/", StringComparison.Ordinal))
            {
                foreach (var name in body["parts"]!.AsArray().Select(p => (string)p!))
                {
                    if (name != "invariant" && !languages) { return Refuse("'note' has no localized fields, so its only part is \"invariant\"."); }
                    if (name != "invariant" && !Parts.ContainsKey(name)) { return Refuse($"The entry has no '{name}' variant."); }
                    Fork(Parts[name == "invariant" ? "" : name]);
                }
                return Reply.Json(Changeset());
            }
            foreach (var (key, value) in (JsonObject)body["set"]!)
            {
                var part = Parts[PartOf(key, (string)body["locale"]!)];
                Fork(part);
                (part.Own![key], part.OwnRevision) = (value?.DeepClone(), ++_last);
            }
            return Reply.Json("""{"warnings":[],"undo":null}""");
        }

        private static HttpResponseMessage Refuse(string detail) =>
            Reply.Json($$"""{"type":"urn:aronia:problem:x","title":"No","status":400,"code":"usage","reason":"badInput","detail":{{Sample.Json(detail)}}}""", 400);

        private static string One(string name, string effect, string method, string path, params string[] inputs) => new JsonObject
        {
            ["name"] = name, ["effect"] = effect, ["scope"] = "content:read", ["summary"] = "x", ["dryRun"] = effect != "read",
            ["http"] = new JsonObject { ["method"] = method, ["path"] = Api + path },
            ["input"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject(inputs.Select(i => KeyValuePair.Create(i, (JsonNode?)new JsonObject { ["type"] = "string" }))) },
        }.ToJsonString();

        private static string Catalog => $$"""{"items":[{{string.Join(",",
            One("entries.get", "read", "GET", "entries/{entry}", "entry", "changeset"), One("changesets.get", "read", "GET", "changesets/{changeset}", "changeset"),
            One("entries.update", "write", "PATCH", "entries/{entry}", "entry", "locale", "set", "baseRevision", "changeset"),
            One("changesets.create", "write", "POST", "changesets", "title"), One("changesets.addEntry", "write", "POST", "changesets/{changeset}/entries", "changeset", "entry", "parts"))}}],"next":null}""";
    }

    private static JsonObject Text(string heading, string lead) => new() { ["heading"] = heading, ["lead"] = lead };
    private static JsonObject Words(int words) => new() { ["words"] = words };
    private static JsonObject All(string heading, string lead, int words) => new() { ["heading"] = heading, ["lead"] = lead, ["words"] = words };
    private static string? Shown(EntryDetail entry, string key) => entry.Fields.First(f => f.Key == key).Text;

    private static async Task<SaveOutcome> SaveAsync(Workspace w, EntryDetail read, string key, string json) =>
        await w.SaveAsync(await w.EditAsync(Spring, null, None), new(read, [new(key, json)]), None);

    [Fact(Timeout = 20000)]
    public async Task ADraftOfATypeWithoutLanguagesIsSaved()
    {
        var host = new PartsHost(false) { Parts = { [""] = new() { Shared = All("Theirs", "their lead", 1) } } };
        using var w = await host.OpenAsync();
        var saved = await SaveAsync(w, await w.GetAsync(Id, "en", None), "heading", "\"Mine\"");
        Assert.False(Assert.IsType<SaveOutcome.Saved>(saved).Entry!.FromSharedDraft);
        Assert.Equal(("\"Mine\"", "\"their lead\""), (host.Own("", "heading"), host.Own("", "lead")));
    }

    [Theory(Timeout = 20000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASharedFieldIsSavedFromALanguageThatTheEntryLacks(bool here)
    {
        var host = new PartsHost(true) { Parts = { [""] = new() { Shared = Words(1) }, ["en"] = new() { Shared = Text("Theirs", "their lead") } } };
        if (!here)
        {
            // Elsewhere the entry is in the changeset by a review.
            (host.Url, host.Kind) = ("https://cms.example.com/", "staging");
            (host.Parts[""].Own, host.Parts[""].OwnRevision) = (Words(1), 6);
        }
        using var w = await host.OpenAsync();
        var saved = Assert.IsType<SaveOutcome.Saved>(await SaveAsync(w, await w.GetAsync(Id, "nb", None), "words", "2"));
        Assert.Equal("2", Shown(saved.Entry!, "words"));
        Assert.Equal("2", host.Own("", "words"));
        // Its other language wasn't asked for, so it stays where it is.
        Assert.Null(host.Parts["en"].Own);
    }

    /// <summary>The changeset shows what was last published, and a save starts from the shared draft. So the person must see that one.</summary>
    [Theory(Timeout = 20000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnpublishedEntryIsShownAsItsSharedDraft(bool languages)
    {
        var host = new PartsHost(languages);
        if (languages)
        {
            host.Parts[""] = new() { Last = Words(1), Shared = Words(1) };
            host.Parts["en"] = new() { Last = Text("Old", "old lead"), Shared = Text("Theirs", "their lead") };
        }
        else { host.Parts[""] = new() { Last = All("Old", "old lead", 1), Shared = All("Theirs", "their lead", 1) }; }
        using var w = await host.OpenAsync();
        var read = await w.GetAsync(Id, "en", None, Spring);
        Assert.Equal((true, "Theirs", "their lead"), (read.FromSharedDraft, Shown(read, "heading"), Shown(read, "lead")));
        Assert.IsType<SaveOutcome.Saved>(await SaveAsync(w, read, "heading", "\"Mine\""));
        // Once the changeset has it, what it has is shown.
        var now = await w.GetAsync(Id, "en", None, Spring);
        Assert.Equal((false, "Mine", "their lead"), (now.FromSharedDraft, Shown(now, "heading"), Shown(now, "lead")));
    }

    /// <summary>An agent that sets a heading takes only that language into its changeset. The shared fields then read as empty there.</summary>
    [Fact(Timeout = 20000)]
    public async Task APartThatTheChangesetLacksIsNotShownAsEmpty()
    {
        var host = new PartsHost(true) { Parts = { [""] = new() { Shared = Words(41) }, ["en"] = new() { Shared = Text("Old", "lead"), Own = Text("The agent's", "lead"), OwnRevision = 6 } } };
        using var w = await host.OpenAsync();
        var read = await w.GetAsync(Id, "en", None, Spring);
        Assert.Equal((false, "The agent's", "41"), (read.FromSharedDraft, Shown(read, "heading"), Shown(read, "words")));
        Assert.IsType<SaveOutcome.Saved>(await SaveAsync(w, read, "heading", "\"Mine\""));
        Assert.Single(host.Writes);
        // The number changes in the shared draft after it was read, and a save would start from there.
        host.Parts[""].Shared = Words(42);
        Assert.Equal(["words"], Assert.IsType<SaveOutcome.Conflict>(await SaveAsync(w, read, "words", "7")).Keys);
    }

    [Fact(Timeout = 20000)]
    public async Task ALanguageThatTheChangesetLacksIsNotShownAsEmpty()
    {
        var host = new PartsHost(true) { Parts = { [""] = new() { Shared = Words(1), Own = Words(5), OwnRevision = 6 }, ["en"] = new() { Shared = Text("Theirs", "their lead") } } };
        using var w = await host.OpenAsync();
        var read = await w.GetAsync(Id, "en", None, Spring);
        Assert.Equal((true, "Theirs"), (read.FromSharedDraft, Shown(read, "heading")));
        Assert.IsType<SaveOutcome.Saved>(await SaveAsync(w, read, "heading", "\"Mine\""));
        Assert.Equal(("\"Mine\"", "\"their lead\"", "5"), (host.Own("en", "heading"), host.Own("en", "lead"), host.Own("", "words")));
    }

    [Fact(Timeout = 20000)]
    public async Task ADraftLanguageOfAPublishedEntryIsAdded()
    {
        var host = new PartsHost(true) { Parts = { [""] = new() { Last = Words(1), Live = true }, ["en"] = new() { Last = Text("Live", "lead"), Live = true }, ["nb"] = new() { Shared = Text("Utkast", "ingress") } } };
        using var w = await host.OpenAsync();
        var read = await w.GetAsync(Id, "nb", None, Spring);
        Assert.Equal((true, "Utkast", "1"), (read.FromSharedDraft, Shown(read, "heading"), Shown(read, "words")));
        Assert.IsType<SaveOutcome.Saved>(await SaveAsync(w, read, "heading", "\"Mitt\""));
        Assert.Equal(("\"Mitt\"", "\"ingress\""), (host.Own("nb", "heading"), host.Own("nb", "lead")));
    }
}
