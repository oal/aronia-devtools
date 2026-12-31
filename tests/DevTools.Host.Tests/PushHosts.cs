#pragma warning disable xUnit1051
using System.Net;
using System.Text;
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace DevTools.Host.Tests;

/// <summary>A request as a host of a push got it.</summary>
internal sealed record PushSent(string Method, string Path, string? Bearer, string? Key, string? Token, bool DryRun, string Body);

/// <summary>The environment that a push comes from. Its feed has one item for each change, and a cursor is the place in it.</summary>
internal sealed class PushFrom
{
    public static readonly Guid Id = new("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90");
    private readonly Lock _lock = new();
    private readonly List<PushSent> _sent = [];
    public Guid? Database { get; set; } = Id;
    public string Name { get; set; } = "local";
    public string Schema { get; set; } = "sha256:one";
    public string Restored { get; set; } = "no";
    public bool Scrubbed { get; set; }
    public List<string> Items { get; } = [];
    public int PageSize { get; set; } = 2;
    /// <summary>Gives a first page without entries, as Aronia does when all of them come again later.</summary>
    public bool EmptyFirst { get; set; }
    public Dictionary<string, byte[]> Files { get; } = [];
    public string Bearer { get; set; } = "source-token";
    /// <summary>Changes a page's JSON. Gets the cursor it was asked for.</summary>
    public Func<string?, string, string> Page { get; set; } = (_, json) => json;
    /// <summary>Answers before the host does. Gets the path without the address of the API, and how many requests came.</summary>
    public Func<string, int, HttpResponseMessage?> First { get; set; } = (_, _) => null;
    public IReadOnlyList<PushSent> Sent { get { lock (_lock) { return [.. _sent]; } } }

    public string Add(string title, string? file = null, string type = "article", string state = "live", Guid? id = null, string? name = null, string? visibility = null)
    {
        var entry = id ?? Guid.NewGuid();
        var blobs = "";
        if (file is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(file);
            var sha = UploadHost.Hash(bytes);
            Files[sha] = bytes;
            blobs = $$""","blobs":[{"sha256":"{{sha}}","size":{{bytes.Length}},"mediaType":"text/plain","width":null,"height":null,"duration":null,"name":{{JsonEdit.Text(name ?? "a file.txt").GetRawText()}}}]""";
        }
        Items.Add($$"""{"entry":"{{entry}}","type":"{{type}}","site":"main","live":{{(state == "live" ? "true" : "false")}},"deleted":{{(state == "deleted" ? "true" : "false")}},"invariant":{"heading":{{JsonEdit.Text(title).GetRawText()}}}{{(visibility is null ? "" : $",\"visibility\":{visibility}")}}{{blobs}}}""");
        return entry.ToString();
    }

    public HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var path = request.RequestUri!.PathAndQuery["/api/authoring/v1/".Length..];
        int number;
        lock (_lock) { _sent.Add(new(request.Method.Method, path, request.Headers.Authorization?.Parameter, null, null, false, "")); number = _sent.Count; }
        if (First(path, number) is { } answer) { return answer; }
        if (request.Headers.Authorization?.Parameter != Bearer) { return Reply.Problem(401, "Who are you?"); }
        if (path == "status") { return Reply.Json(PushTo.Status(Database, Name, "staging", Restored)); }
        if (path.StartsWith("uploads/", StringComparison.Ordinal))
        {
            return Files.TryGetValue(path.Split('/')[1], out var bytes) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) } : Reply.Problem(404, "There is no such file.");
        }
        if (!path.StartsWith("sync/changes?", StringComparison.Ordinal)) { return Reply.Problem(404, "Nothing here."); }
        var since = UrlQuery.Value(request.RequestUri, "since");
        var at = since is null ? 0 : int.Parse(since.Split('.')[1], System.Globalization.CultureInfo.InvariantCulture);
        if (at > Items.Count) { return Reply.Json(UploadHost.Problem("usage", "badCursor", 400, "No such cursor."), 400); }
        var next = EmptyFirst && since is null ? at : Math.Min(Items.Count, at + PageSize);
        return Reply.Json(Page(since, $$"""{"environment":{"id":{{(Database is { } id ? $"\"{id}\"" : "null")}},"name":{{JsonEdit.Text(Name).GetRawText()}},"kind":"staging"},"schema":"{{Schema}}","since":{{Sample.Json(since)}},"items":[{{string.Join(",", Items[at..next])}}],"next":"1.{{next}}","more":{{(next < Items.Count ? "true" : "false")}},"scrubbed":{{(Scrubbed ? "true" : "false")}}}"""));
    }
}

/// <summary>The environment that takes a push, as Aronia does it: one changeset, a cursor, answers kept by their keys, and nothing published before the end.</summary>
internal sealed class PushTo
{
    public const string Change = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
    private readonly Lock _lock = new();
    private readonly List<PushSent> _sent = [];
    private readonly Dictionary<string, string> _keys = [];
    public Guid? Database { get; set; } = new Guid("0195f3a2-0000-7d2e-8f3a-4b5c6d7e8f90");
    public string Kind { get; set; } = "development";
    public string Schema { get; set; } = "sha256:one";
    public string Restored { get; set; } = "no";
    public bool Accepts { get; set; } = true;
    /// <summary>Whether the person may publish, and what the answer of <c>access</c> says of it.</summary>
    public bool MayPublish { get; set; } = true;
    public string Access { get; set; } = "\"permissions\":[\"content.read\",\"content.write\",\"content.publish\"],\"publishApproval\":null,\"sites\":[],\"unsited\":[]";
    public string Bearer { get; set; } = "target-token";
    public string? Cursor { get; set; }
    /// <summary>The state of the changeset of a push, or null when there is none.</summary>
    public string? Pending { get; set; }
    public string PendingTitle { get; set; } = "Sync from local";
    /// <summary>The entries that were changed here.</summary>
    public HashSet<string> Changed { get; } = [];
    public HashSet<string> Invalid { get; } = [];
    /// <summary>The entries that are the same here, which the host neither writes nor names.</summary>
    public HashSet<string> Same { get; } = [];
    public Dictionary<string, byte[]> Files { get; } = [];
    /// <summary>Entries in the changeset, and those that are published.</summary>
    public List<string> Written { get; } = [];
    public List<string> Published { get; } = [];
    public string? ConfirmToken { get; set; }
    public Func<string, string> Catalog { get; set; } = t => t;
    /// <summary>Changes the answer to a push, dry or not. Gets how many real ones came.</summary>
    public Func<string, int, bool, string> Rewrite { get; set; } = (json, _, _) => json;
    /// <summary>Whether the answer to a real call is lost after the host has done it. Gets how many real calls came, uploads included.</summary>
    public Func<int, bool> Lose { get; set; } = _ => false;
    /// <summary>Whether a real call is lost before the host gets it.</summary>
    public Func<int, bool> LoseBefore { get; set; } = _ => false;
    /// <summary>Answers before the host does.</summary>
    public Func<PushSent, int, HttpResponseMessage?> First { get; set; } = (_, _) => null;
    /// <summary>Whether a dry run doesn't say that it was one.</summary>
    public bool Silent { get; set; }
    public IReadOnlyList<PushSent> Sent { get { lock (_lock) { return [.. _sent]; } } }
    public IReadOnlyList<PushSent> Real => [.. Sent.Where(s => s is { Method: "POST", DryRun: false })];
    public IReadOnlyList<PushSent> Pushes => [.. Real.Where(s => s.Path == "sync/push")];
    public IReadOnlyList<PushSent> Uploads => [.. Real.Where(s => s.Path == "uploads")];

    public static string Status(Guid? id, string name, string kind, string restored) =>
        $$"""{"environment":"{{kind}}","restored":"{{restored}}","identity":{{(id is null ? "null" : $$"""{"id":"{{id}}","name":{{JsonEdit.Text(name).GetRawText()}},"kind":"{{kind}}","configuredName":"x","configuredKind":"{{kind}}","restored":{{(restored == "restored" ? "true" : "false")}}}""")}}}""";

    private const string Operation = """{"name":"sync.push","effect":"write","scope":"content:write","summary":"Receive a page.","idempotent":false,"dryRun":true,"http":{"method":"POST","path":"/api/authoring/v1/sync/push","successStatus":200},"input":{"type":"object","additionalProperties":false},"permissions":["content.write"],"destructive":false,"longRunning":false,"noAgents":false,"examples":[]}""";

    public async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
        var path = request.RequestUri!.PathAndQuery["/api/authoring/v1/".Length..].Replace("?dryRun=true", "", StringComparison.Ordinal);
        var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        var sent = new PushSent(request.Method.Method, path, request.Headers.Authorization?.Parameter, Header("Idempotency-Key"), Header("Aronia-Confirm-Token"), Header("Aronia-Dry-Run") is not null, Encoding.UTF8.GetString(bytes));
        lock (_lock)
        {
            _sent.Add(sent);
            var number = _sent.Count(s => s is { Method: "POST", DryRun: false });
            var real = sent is { Method: "POST", DryRun: false };
            if (real && LoseBefore(number)) { throw new HttpRequestException("reset"); }
            if (First(sent, number) is { } first) { return first; }
            if (sent.Bearer != Bearer) { return Reply.Problem(401, "Who are you?"); }
            var answer = Do(sent, bytes, number);
            return real && Lose(number) ? throw new HttpRequestException("reset") : answer;
        }
    }

    private HttpResponseMessage Do(PushSent sent, byte[] bytes, int number)
    {
        if (sent.Method == "POST")
        {
            if (sent.Key is { } key && _keys.TryGetValue(key, out var before)) { return Reply.Json(before, 200, ("Aronia-Repeated", "true")); }
            if (sent.Path == "uploads")
            {
                var body = bytes.AsSpan();
                var file = body[(body.IndexOf("\r\n\r\n"u8) + 4)..body.LastIndexOf("\r\n--"u8)].ToArray();
                var sha = UploadHost.Hash(file);
                Files[sha] = file;
                return Reply.Json(_keys[sent.Key!] = $$"""{"blob":{{Blob(sha)}},"created":true}""", 201);
            }
            using var input = JsonDocument.Parse(bytes);
            var (json, status) = Push(input.RootElement, sent.DryRun);
            if (status != 200) { return Reply.Json(json, status); }
            json = Rewrite(json, number, sent.DryRun);
            if (!sent.DryRun) { _keys[sent.Key!] = json; return Reply.Json(json); }
            return Silent ? Reply.Json(json) : ConfirmToken is null ? Reply.Json(json, 200, ("Aronia-Dry-Run", "true")) : Reply.Json(json, 200, ("Aronia-Dry-Run", "true"), ("Aronia-Confirm-Token", ConfirmToken));
        }
        if (sent.Path.StartsWith("uploads/", StringComparison.Ordinal))
        {
            var sha = sent.Path.Split('/')[1];
            return Files.ContainsKey(sha) ? Reply.Json(Blob(sha)) : Reply.Json(UploadHost.Problem("notFound", "blob", 404, "There is no such file."), 404);
        }
        return sent.Path.Split('?')[0] switch
        {
            "meta" => Reply.Json(Sample.Meta(environment: Kind)),
            "schema" => Reply.Json(Sample.Schema(Sample.TitledType("article", "entry", "heading", Sample.Field("heading", "text")))),
            "sites" => Reply.Json(Sample.Sites("en,nb")),
            "operations" => Reply.Json(Catalog(OperationFixture.OperationsPage().Replace("{\"items\":[", "{\"items\":[" + Operation + ",", StringComparison.Ordinal))),
            "access" => Reply.Json(OperationFixture.Access.Replace("\"access.mine\"", "\"access.mine\",\"sync.push\"", StringComparison.Ordinal)[..^1] + "," + Access + "}"),
            "status" => Reply.Json(Status(Database, "main", Kind, Restored)),
            "sync/sources" => Reply.Json($$"""{"items":[{{(Cursor is null && Pending is null ? "" : $$"""{"name":"push:{{PushFrom.Id}}","direction":"push","environment":{"id":"{{PushFrom.Id}}","name":"local","kind":"staging"},"cursor":{{Sample.Json(Cursor)}},"pendingChangeset":{{(Pending is null ? "null" : $"\"{Change}\"")}},"caughtUp":false}""")}}],"configured":[]}"""),
            "changesets/" + Change when Pending is not null => Reply.Json($$"""{"id":"{{Change}}","title":{{JsonEdit.Text(PendingTitle).GetRawText()}},"state":"{{Pending}}","kind":"sync"}"""),
            _ => Reply.Json(UploadHost.Problem("notFound", "route", 404, "Nothing here."), 404),
        };
    }

    private string Blob(string sha) => $$"""{"sha256":"{{sha}}","size":{{Files[sha].Length}},"mediaType":"text/plain","name":"kept.txt"}""";

    private static (string, int) Conflict(string reason, string detail) => (UploadHost.Problem("conflict", reason, 409, detail), 409);

    private string Result(string step, string applied = "", string conflicts = "", bool more = false, string? missing = null, bool dry = false, string? approval = null) =>
        $$"""{"source":"push:x","step":"{{step}}","changeset":{{(Pending is null && step != "published" ? "null" : $"\"{Change}\"")}},"applied":[{{applied}}],"conflicts":[{{conflicts}}],"more":{{(more ? "true" : "false")}},"cursor":{{Sample.Json(Cursor)}},"approvalPath":{{Sample.Json(approval)}},"missingBlobs":{{(missing is null ? "null" : $"[{missing}]")}},"dryRun":{{(dry ? "true" : "false")}}}""";

    private (string Json, int Status) Push(JsonElement input, bool dry)
    {
        var changes = input.GetProperty("changes");
        bool Is(string name) => input.TryGetProperty(name, out var value) && value.GetBoolean();
        if (!Accepts) { return (UploadHost.Problem("refused", "syncPushNotAccepted", 403, "This environment takes no pushes from here.")[..^1] + ",\"hint\":\"Add the sender's name to Aronia:Sync:PushFrom.\"}", 403); }
        if (Is("finish"))
        {
            switch (Pending)
            {
                case null: return (Result("upToDate", dry: dry), 200);
                case "open" when Written.Where(Invalid.Contains).ToList() is { Count: > 0 } bad:
                    if (!dry) { Written.RemoveAll(Invalid.Contains); }
                    return (Result("pushed", conflicts: string.Join(",", bad.Select(b => $$"""{"entry":"{{b}}","type":"article","reason":"invalid","detail":"The heading is missing."}""")), more: true, dry: dry), 200);
                case "open" when Kind == "development" && MayPublish:
                    if (!dry) { Published.AddRange(Written); Written.Clear(); Pending = null; }
                    return (Result("published", dry: dry), 200);
                default:
                    if (!dry) { Pending = "in_review"; }
                    return (Result("awaitingApproval", dry: dry, approval: "/admin/approve/" + Change), 200);
            }
        }
        if (Pending is not null and not "open") { return (Result("awaitingApproval", dry: dry, approval: "/admin/approve/" + Change), 200); }
        if (changes.GetProperty("schema").GetString() != Schema) { return Conflict("schemaMismatch", "The two run different schemas."); }
        if (!Is("reset") && changes.GetProperty("since").GetString() != Cursor) { return Conflict("revisionMismatch", "The page doesn't go on from here."); }
        var (applied, conflicts, missing) = (new List<string>(), new List<string>(), new List<string>());
        foreach (var item in changes.GetProperty("items").EnumerateArray())
        {
            var id = item.GetProperty("entry").GetString()!;
            if (Changed.Contains(id) && !Is("theirs")) { conflicts.Add($$"""{"entry":"{{id}}","type":"article","reason":"changedHere","detail":"The heading was changed here."}"""); continue; }
            if (Same.Contains(id)) { continue; }
            applied.Add(id);
            if (item.TryGetProperty("blobs", out var blobs))
            {
                missing.AddRange(blobs.EnumerateArray().Where(b => !Files.ContainsKey(b.GetProperty("sha256").GetString()!)).Select(b => $$"""{"sha256":"{{b.GetProperty("sha256").GetString()}}","asset":"{{id}}","name":"x"}"""));
            }
        }
        var left = string.Join(",", conflicts);
        if (missing.Count > 0) { return (Result("missingBlobs", conflicts: left, more: true, missing: string.Join(",", missing), dry: dry), 200); }
        if (!dry)
        {
            Written.AddRange(applied);
            Cursor = changes.GetProperty("next").GetString();
            if (applied.Count > 0) { Pending = "open"; }
        }
        if (applied.Count == 0 && conflicts.Count == 0 && Pending is null && !changes.GetProperty("more").GetBoolean()) { return (Result("upToDate", more: false, dry: dry), 200); }
        return (Result("pushed", string.Join(",", applied.Select((a, i) => $$"""{"index":{{i}},"action":"upsert","entry":"{{a}}","type":"article","title":"As here","outcome":"created"}""")), left, more: true, dry: dry), 200);
    }
}

/// <summary>Both of them, and the workspace that pushes.</summary>
internal sealed class PushRig : IDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public PushFrom From { get; } = new();
    public PushTo To { get; } = new();
    public FakeClock Clock { get; } = new(Start);
    public Said Told { get; } = new();
    public SourceFeed Source { get; }
    public Workspace Workspace { get; }
    public Func<string, CancellationToken, Task<string?>> RenewSource { get; set; } = (_, _) => Task.FromResult<string?>(null);
    public Func<string, CancellationToken, Task<string?>> RenewTarget { get; set; } = (_, _) => Task.FromResult<string?>(null);

    public PushRig(string kind = "development", string from = "https://staging.example.com/", string to = "http://localhost:5000/", int mostPageBytes = SourceFeed.MostPageBytes, HttpMessageHandler? source = null)
    {
        To.Kind = kind;
        Source = new SourceFeed(new EnvironmentRef("staging", new Uri(from), null, true), From.Bearer, false, source ?? new FakeHandler((r, _) => From.Answer(r)), (t, ct) => RenewSource(t, ct),
            (_, _) => Task.CompletedTask, null, mostPageBytes);
        var session = new HostSession(new Uri(to), To.Bearer, false, FakeHandler.ForAsync(To.AnswerAsync), (t, ct) => RenewTarget(t, ct), (_, _) => Task.CompletedTask, null, Clock.Read);
        Workspace = Workspace.ConnectAsync(new EnvironmentRef("main", new Uri(to), null, true), session, default).GetAwaiter().GetResult();
    }

    public Task<Review> CheckAsync(bool theirs = false, bool reset = false, CancellationToken ct = default) => Workspace.CheckPushAsync(Source, new(theirs, reset), ct, Told);
    public Task<Outcome> RunAsync(Review review, string? typed = null, CancellationToken ct = default) => Workspace.RunAsync(review, typed, ct, Told);
    public async Task<Outcome> PushAsync() => await RunAsync(await CheckAsync());
    public void Dispose() { Workspace.Dispose(); Source.Dispose(); }

    public sealed class Said : IProgress<string>
    {
        public readonly List<string> All = [];
        public Action<string>? Then;
        public void Report(string value) { lock (All) { All.Add(value); } Then?.Invoke(value); }
    }
}
