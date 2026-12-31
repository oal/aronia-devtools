using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace Aronia.DevTools.Demo;

// What a push gives in the demo, by where it goes and comes from:
//
//   local from staging       Two pages. One entry is left out because it was changed here, two files are missing, and all of it is published at once.
//                            One entry is only for members.
//                            The next check finds nothing new, and can send everything again.
//   staging from local       One page, which waits for approval. The next check says that it waits.
//   production from staging  The same, with the name typed. The answer to the end is lost, and "Ask again" gets it.
//   production from local    Refused: the host doesn't list local in Aronia:Sync:PushFrom.
//   any from production      Refused: another schema.
//   any from partner         Refused: its database was restored and isn't adopted.
//   partner from any         Refused: an older host, which takes no pushes.
//   any with staging         Refused until its database is adopted, as the demo starts with a restored one there.
//   any from archive         Doesn't answer. From guarded: the account may not.

/// <summary>Both sides of a push, as two hosts in memory. The program's own code reads and writes them.</summary>
public sealed class DemoPush(DemoWorkspace workspace, Func<string, string, CancellationToken, Task> ask, Func<DateTimeOffset>? now, DemoRestored restored) : IDisposable
{
    private readonly Lock _lock = new();
    private Task<IWorkspace>? _inner;

    /// <param name="closed">Told when the source is closed, for the checks.</param>
    public static ISource Source(EnvironmentRef environment, DemoContent content, Pace pace, DemoRestored restored, Action closed) =>
        MadeUp.Source(environment, new From(environment, content, (about, ct) => pace.Wait("push", about, ct), restored, closed));

    /// <summary>One host for as long as the workspace is open, which remembers what was pushed.</summary>
    private Task<IWorkspace> InnerAsync()
    {
        lock (_lock)
        {
            return _inner is { IsFaulted: false } known ? known
                : _inner = MadeUp.WorkspaceAsync(workspace.Environment, new To(workspace.Environment, workspace.EnvironmentKind, (about, ct) => ask("push", about, ct), restored), now, CancellationToken.None);
        }
    }

    public async Task<Review> CheckAsync(ISource source, PushChoice choice, CancellationToken ct, IProgress<string>? progress) =>
        await (await InnerAsync()).CheckPushAsync(source, choice, ct, progress);

    /// <summary>Runs a review of <see cref="CheckAsync"/>. Null when it is of another operation.</summary>
    public Task<Outcome>? RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress) => review.Push is null ? null : SendAsync(review, typedName, ct, progress);

    private async Task<Outcome> SendAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress) => await (await InnerAsync()).RunAsync(review, typedName, ct, progress);

    public void Dispose()
    {
        lock (_lock)
        {
            if (_inner is { IsCompletedSuccessfully: true } inner) { inner.Result.Dispose(); }
            _inner = null;
        }
    }

    private const string Schema = "sha256:demo", Api = "/api/authoring/v1/";

    /// <summary>A database's id, which is the same however the environment is opened.</summary>
    private static Guid Database(EnvironmentRef environment) => new(SHA256.HashData(Encoding.UTF8.GetBytes(environment.Url.AbsoluteUri))[..16]);

    private static string Text(string? text) => text is null ? "null" : JsonEdit.Text(text).GetRawText();

    private static HttpResponseMessage Json(string json, int status = 200, bool dry = false)
    {
        var answer = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (dry) { answer.Headers.Add("Aronia-Dry-Run", "true"); }
        return answer;
    }

    private static HttpResponseMessage Problem(int status, string code, string reason, string detail, string? hint = null) =>
        Json($$"""{"type":"urn:aronia:problem:{{code}}","status":{{status}},"code":"{{code}}","reason":"{{reason}}","detail":{{Text(detail)}},"hint":{{Text(hint)}}}""", status);

    private static HttpResponseMessage Status(EnvironmentRef environment, string kind, DemoRestored copy)
    {
        var restored = copy.Is || environment.Url == DemoEnvironments.Partner;
        return Json($$"""{"environment":"{{kind}}","restored":"{{(restored ? "restored" : "no")}}","identity":{"id":"{{Database(environment)}}","name":{{Text(environment.Name)}},"kind":"{{kind}}","restored":{{(restored ? "true" : "false")}} } }""");
    }

    /// <summary>The environment that is read: its status, its changes in pages, and its files.</summary>
    private sealed class From : HttpMessageHandler
    {
        private readonly EnvironmentRef _environment;
        private readonly Func<string, CancellationToken, Task> _wait;
        private readonly List<string> _items = [];
        private readonly Dictionary<string, byte[]> _files = [];
        private readonly string _kind;
        private const int Page = 6;
        private readonly DemoRestored _restored;
        private readonly Action _closed;
        private int _ended;

        public From(EnvironmentRef environment, DemoContent content, Func<string, CancellationToken, Task> wait, DemoRestored restored, Action closed)
        {
            _closed = closed;
            (_restored, _environment, _wait, _kind) = (restored, environment, wait, environment.Url == DemoEnvironments.Local ? "development" : environment.Url == DemoEnvironments.Production ? "production" : "staging");
            var articles = content["article"];
            var count = Math.Min(articles.Count, _kind == "development" ? 4 : 9);
            for (var row = 0; row < count; row++)
            {
                var (live, deleted, blobs) = (row % 5 != 3, row == 8, "");
                if (_kind == "staging" && row is 1 or 2)
                {
                    var bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat($"A made-up picture, number {row}. ", 4_000 * row)));
                    var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    _files[sha] = bytes;
                    blobs = $$""","blobs":[{"sha256":"{{sha}}","size":{{bytes.Length}},"mediaType":"image/png","name":"picture-{{row}}.png"}]""";
                }
                _items.Add($$"""{"entry":"{{articles.Id(row)}}","type":"article","site":"main","live":{{(live && !deleted ? "true" : "false")}},"deleted":{{(deleted ? "true" : "false")}},"invariant":{"heading":{{Text(articles.Title(row))}}}{{(row == 5 ? ",\"visibility\":[[\"members\"]]" : "")}}{{blobs}}}""");
            }
        }

        protected override void Dispose(bool disposing) { base.Dispose(disposing); if (Interlocked.Exchange(ref _ended, 1) == 0) { _closed(); } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery[Api.Length..];
            await _wait(path, cancellationToken);
            if (path == "status") { return Status(_environment, _kind, _restored); }
            if (path.StartsWith("uploads/", StringComparison.Ordinal))
            {
                return _files.TryGetValue(path.Split('/')[1], out var bytes) ? new() { Content = new ByteArrayContent(bytes) } : Problem(404, "not_found", "blob", "There is no such file.");
            }
            var since = path.Split("&since=") is [_, var cursor] ? Uri.UnescapeDataString(cursor) : null;
            var at = since is null ? 0 : Math.Min(int.Parse(since.Split('.')[1], System.Globalization.CultureInfo.InvariantCulture), _items.Count);
            var next = Math.Min(at + Page, _items.Count);
            return Json($$"""{"environment":{"id":"{{Database(_environment)}}","name":{{Text(_environment.Name)}},"kind":"{{_kind}}"},"schema":"{{(_kind == "production" ? "sha256:older" : Schema)}}","since":{{Text(since)}},"items":[{{string.Join(",", _items[at..next])}}],"next":"1.{{next}}","more":{{(next < _items.Count ? "true" : "false")}},"scrubbed":false}""");
        }
    }

    /// <summary>The environment that is written to. It takes a page only when it goes on from the one before, and publishes nothing before the end.</summary>
    private sealed class To(EnvironmentRef environment, string kind, Func<string, CancellationToken, Task> wait, DemoRestored restored) : HttpMessageHandler
    {
        private const string Change = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e07";
        private readonly Lock _lock = new();
        private readonly Dictionary<string, string> _answers = [];
        private readonly HashSet<string> _files = [];
        private readonly Dictionary<Guid, (string Name, string? Cursor, string? State)> _sources = [];
        private int _lost;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery[Api.Length..].Split('?')[0];
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            // A check lets a sign-in end this way, and it is answered as a host does.
            try { await wait(path, cancellationToken); }
            catch (DevToolsException e) when (e.Failure == Failure.NotSignedIn) { return Problem(401, "unauthenticated", "token", e.Message); }
            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.First() : null;
            lock (_lock)
            {
                if (Header("Idempotency-Key") is not { } key) { return path == "sync/push" ? Push(body, true) : Read(path); }
                var answer = _answers.TryGetValue(key, out var before) ? Json(before) : path == "uploads" ? Upload(body) : Push(body, false);
                if (answer.IsSuccessStatusCode) { _answers[key] = answer.Content.ReadAsStringAsync(CancellationToken.None).GetAwaiter().GetResult(); }
                // The end is carried out, and its answer gets lost with the one that asks for it again at once.
                return kind == "production" && Encoding.UTF8.GetString(body).Contains("\"finish\":true", StringComparison.Ordinal) && _lost++ < 2
                    ? throw new HttpRequestException("The connection broke.") : answer;
            }
        }

        private HttpResponseMessage Read(string path) => path switch
        {
            "meta" => Json($$"""{"version":"0.1.0","environment":"{{kind}}","actor":{"kind":"user","id":"u1","name":"Ines Moe"},"scopes":[],"permissions":[]}"""),
            "schema" => Json("""{"hash":"x","applied":true,"manifest":{"formatVersion":1,"sites":[],"types":[{"key":"article","name":"Article","label":"Article","kind":"entry","titleField":"heading","fields":[]}],"enums":[],"objects":[]}}"""),
            "sites" => Json("""{"items":[]}"""),
            "access" => Json("""{"actor":{"kind":"user","id":"u1","name":"Ines Moe"},"scopes":["content:read","content:write","content:publish"],"permissions":["content.read","content.write","content.publish"],"operations":["sync.push","uploads.create"]}"""),
            "operations" => Json($$"""{"items":[{{Operation("uploads.create", "uploads")}}{{(environment.Url == DemoEnvironments.Partner ? "" : "," + Operation("sync.push", "sync/push"))}}],"next":null}"""),
            "status" => environment.Url == DemoEnvironments.Partner ? Problem(404, "not_found", "route", "Nothing here.") : Status(environment, kind, restored),
            "sync/sources" => Json($$"""{"items":[{{string.Join(",", _sources.Select(s => $$"""{"name":"push:{{s.Key}}","direction":"push","environment":{"id":"{{s.Key}}","name":{{Text(s.Value.Name)}},"kind":""},"cursor":{{Text(s.Value.Cursor)}},"pendingChangeset":{{(s.Value.State is null ? "null" : $"\"{Change}\"")}},"caughtUp":false}"""))}}],"configured":[]}"""),
            "changesets/" + Change when _sources.Values.FirstOrDefault(s => s.State is not null) is { State: { } state } source => Json($$"""{"id":"{{Change}}","title":{{Text("Sync from " + source.Name)}},"state":"{{state}}"}"""),
            _ when path.StartsWith("uploads/", StringComparison.Ordinal) && _files.Contains(path[8..]) => Json(Blob(path[8..], 1)),
            _ => Problem(404, "not_found", path.StartsWith("uploads/", StringComparison.Ordinal) ? "blob" : "route", "Nothing here."),
        };

        private static string Operation(string name, string path) =>
            $$"""{"name":"{{name}}","effect":"write","scope":"content:write","summary":"","idempotent":false,"dryRun":true,"http":{"method":"POST","path":"{{Api}}{{path}}","successStatus":200},"input":{"type":"object","additionalProperties":false},"permissions":[],"destructive":false,"longRunning":false,"noAgents":false,"examples":[]}""";

        private static string Blob(string sha, long size) => $$"""{"sha256":"{{sha}}","size":{{size}},"mediaType":"image/png","name":"picture.png"}""";

        private HttpResponseMessage Upload(ReadOnlySpan<byte> body)
        {
            var file = body[(body.IndexOf("\r\n\r\n"u8) + 4)..body.LastIndexOf("\r\n--"u8)];
            var sha = Convert.ToHexStringLower(SHA256.HashData(file));
            _files.Add(sha);
            return Json($$"""{"blob":{{Blob(sha, file.Length)}},"created":true}""", 201);
        }

        private HttpResponseMessage Push(byte[] body, bool dry)
        {
            using var input = JsonDocument.Parse(body);
            var changes = input.RootElement.GetProperty("changes");
            bool Is(string name) => input.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
            string? Of(JsonElement of, string name) => of.TryGetProperty(name, out var value) ? value.GetString() : null;
            var from = changes.GetProperty("environment");
            var (id, name) = (from.GetProperty("id").GetGuid(), Of(from, "name") ?? "");
            if (kind == "production" && Of(from, "kind") == "development")
            {
                return Problem(403, "refused", "syncPushNotAccepted", $"This environment takes no pushes from '{name}': Aronia:Sync:PushFrom doesn't list it.",
                    "To take them, add the sender's name to the list Aronia:Sync:PushFrom in this environment's configuration, and restart it.");
            }
            var known = _sources.GetValueOrDefault(id, (Name: name, Cursor: null, State: null));
            HttpResponseMessage Said(string step, string applied = "", string conflicts = "", bool more = false, string missing = "null", string? approval = null) =>
                Json($$"""{"source":"push:{{id}}","step":"{{step}}","changeset":{{(known.State is null && step != "published" ? "null" : $"\"{Change}\"")}},"applied":[{{applied}}],"conflicts":[{{conflicts}}],"more":{{(more ? "true" : "false")}},"cursor":{{Text(known.Cursor)}},"approvalPath":{{Text(approval)}},"missingBlobs":{{missing}},"dryRun":{{(dry ? "true" : "false")}}}""", dry: dry);
            void Keep() { if (!dry) { _sources[id] = known; } }
            const string approve = "/admin/changesets/" + Change;
            if (Is("finish"))
            {
                if (known.State is null) { return Said("upToDate"); }
                if (kind == "development")
                {
                    known.State = null;
                    Keep();
                    return Said("published");
                }
                known.State = "in_review";
                Keep();
                return Said("awaitingApproval", approval: approve);
            }
            if (known.State == "in_review") { return Said("awaitingApproval", approval: approve); }
            if (Of(changes, "schema") != Schema) { return Problem(409, "conflict", "schemaMismatch", "The two environments run different schemas, so their content doesn't fit.", "Deploy the same version of the site to both, and push again."); }
            if (!Is("reset") && Of(changes, "since") != known.Cursor) { return Problem(409, "conflict", "revisionMismatch", "The page doesn't go on from the last one."); }
            var (applied, conflicts, missing) = (new List<string>(), new List<string>(), new List<string>());
            foreach (var item in changes.GetProperty("items").EnumerateArray())
            {
                var entry = Of(item, "entry");
                var heading = item.GetProperty("invariant").GetProperty("heading").GetRawText();
                // The first article of all is the one that was changed here.
                if (kind == "development" && Of(changes, "since") is null && conflicts.Count == 0 && applied.Count == 0 && !Is("theirs"))
                {
                    conflicts.Add($$"""{"entry":"{{entry}}","type":"article","reason":"changedHere","detail":"The heading was changed here since the last push."}""");
                    continue;
                }
                applied.Add($$"""{"index":{{applied.Count}},"action":"upsert","entry":"{{entry}}","type":"article","title":{{heading}},"outcome":"updated"}""");
                foreach (var blob in item.TryGetProperty("blobs", out var blobs) ? blobs.EnumerateArray().ToList() : [])
                {
                    if (Of(blob, "sha256") is { } sha && !_files.Contains(sha)) { missing.Add($$"""{"sha256":"{{sha}}","asset":"{{entry}}","name":{{Text(Of(blob, "name"))}}}"""); }
                }
            }
            if (missing.Count > 0) { return Said("missingBlobs", conflicts: string.Join(",", conflicts), more: true, missing: $"[{string.Join(",", missing)}]"); }
            if (!dry)
            {
                known = (known.Name, Of(changes, "next"), applied.Count > 0 ? "open" : known.State);
                Keep();
            }
            return Said("pushed", string.Join(",", applied), string.Join(",", conflicts), more: true);
        }
    }
}
