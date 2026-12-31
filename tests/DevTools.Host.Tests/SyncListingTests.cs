#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class SyncListingTests
{
    private const string DatabaseId = "0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e02";
    private const string PendingId = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c000000";
    private const string PushId = "push:0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e02";

    private static string Operation(string name, string path, string effect = "read") =>
        "{\"name\":" + Sample.Json(name) + ",\"effect\":" + Sample.Json(effect) + ",\"scope\":\"content:read\",\"summary\":\"x\",\"dryRun\":"
        + (effect == "read" ? "false" : "true") + ",\"http\":{\"method\":" + Sample.Json(effect == "read" ? "GET" : "POST")
        + ",\"path\":\"/api/authoring/v1/" + path + "\"},\"input\":{\"type\":\"object\",\"properties\":{}}}";

    private static string Operations(params string[] names)
    {
        var all = names.Select(n => n switch
        {
            "sync.sources" => Operation(n, "sync/sources"),
            "sync.pull" => Operation(n, "sync/pull", "write"),
            "sync.fetchFiles" => Operation(n, "sync/files", "write"),
            "environment.adopt" => Operation(n, "environment/adopt", "write"),
            _ => throw new ArgumentOutOfRangeException(nameof(names)),
        });
        return "{\"items\":[" + string.Join(",", all) + "],\"next\":null}";
    }

    private static string Access(params string[] names) =>
        "{\"scopes\":[\"*\"],\"operations\":[" + string.Join(",", names.Select(Sample.Json)) + "]}";

    private static string Status(string restored = "no", bool? identityRestored = false, bool? outboundOn = true,
        string name = "local", string kind = "development", string configuredName = "local", string configuredKind = "development",
        string consumers = "[]") =>
        $$"""
        {
          "environment": {{Sample.Json(configuredKind)}},
          "roles": ["web", "worker"],
          "scheduler": { "on": true, "jobs": true },
          "schema": { "hash": "sha256:h", "applied": true, "pending": false },
          "consumers": {{consumers}},
          "restored": {{Sample.Json(restored)}},
          "identity": {
            "id": "{{DatabaseId}}",
            "name": {{Sample.Json(name)}},
            "kind": {{Sample.Json(kind)}},
            "createdAt": "2026-01-01T00:00:00Z",
            "adoptedAt": null,
            "configuredName": {{Sample.Json(configuredName)}},
            "configuredKind": {{Sample.Json(configuredKind)}},
            "restored": {{(identityRestored is null ? "null" : identityRestored.Value ? "true" : "false")}},
            "outboundOn": {{(outboundOn is null ? "null" : outboundOn.Value ? "true" : "false")}},
            "adoptedFrom": null,
            "quieted": null
          },
          "addresses": { "shared": [], "reserved": [] },
          "connections": null,
          "storage": { "provider": "sqlite", "findings": [] },
          "redirects": [],
          "redirectsTruncated": false
        }
        """;

    private static string Sources(string items, string configured = "[]") =>
        $$"""{"items":{{items}},"configured":{{configured}}}""";

    private static string Array(params string[] items) => "[" + string.Join(",", items) + "]";

    private static string Source(string name, string direction, string? environment, string? pending = null,
        bool caughtUp = false, string? lastSyncedAt = "2026-01-02T10:00:00Z", string? lastPublishedAt = null)
    {
        var env = environment is null ? "null" : environment;
        return "{\"name\":" + Sample.Json(name) + ",\"direction\":" + Sample.Json(direction) + ",\"environment\":" + env
            + ",\"cursor\":\"812.4410\",\"pendingChangeset\":" + Sample.Json(pending) + ",\"caughtUp\":" + (caughtUp ? "true" : "false")
            + ",\"lastSyncedAt\":" + Sample.Json(lastSyncedAt) + ",\"lastPublishedAt\":" + Sample.Json(lastPublishedAt) + "}";
    }

    private static string Environment(string id, string name, string kind) =>
        "{\"id\":" + Sample.Json(id) + ",\"name\":" + Sample.Json(name) + ",\"kind\":" + Sample.Json(kind) + "}";

    private static FakeHost Host(string sources, string? status = null, string[]? operations = null,
        string? meta = null) => Host(sources, () => status ?? Status(), operations, meta);

    private static FakeHost Host(string sources, Func<string> status, string[]? operations = null,
        string? meta = null)
    {
        var ops = operations ?? ["sync.sources", "sync.pull", "sync.fetchFiles", "environment.adopt"];
        return new FakeHost(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                return Reply.Json(Operations([.. ops]));
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json(Access([.. ops]));
            }
            if (path == "/api/authoring/v1/sync/sources")
            {
                return Reply.Json(sources);
            }
            if (path == "/api/authoring/v1/status")
            {
                return Reply.Json(status());
            }
            return null;
        }, meta: meta);
    }

    private sealed class FakeHost : IDisposable
    {
        public FakeHost(Func<HttpRequestMessage, HttpResponseMessage?> handle, string? meta)
        {
            Handler = PlaceSample.Host(handle, meta: meta);
        }
        public FakeHandler Handler { get; }
        public void Dispose() { }
    }

    [Fact(Timeout = 20000)]
    public async Task ListingsDoesNotWaitForTheNetwork()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                await gate.Task.WaitAsync(ct);
                return Reply.Json("""{"items":[],"next":null}""");
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json("""{"scopes":[],"operations":[]}""");
            }
            if (path == "/api/authoring/v1/meta")
            {
                return Reply.Json(PlaceSample.Meta());
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json(Sample.Schema(Sample.Type("article", "entry", Sample.Field("heading", "text"))));
            }
            if (path == "/api/authoring/v1/sites")
            {
                return Reply.Json(Sample.Sites("en,nb"));
            }
            return Reply.Problem(404, "not found");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        try
        {
            var listings = await Task.Run(() => workspace.Listings).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Contains(listings, l => l.Key == "sync");
            Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith("/api/authoring/v1/operations", StringComparison.Ordinal));
            Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith("/api/authoring/v1/access", StringComparison.Ordinal));
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact(Timeout = 20000)]
    public async Task AHostWithoutSyncSourcesGivesANotFoundThatSaysSo()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/sync/sources")
            {
                return Reply.Problem(404, "not found");
            }
            if (path == "/api/authoring/v1/status")
            {
                return Reply.Json(Status());
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.ListAsync("sync", null, CancellationToken.None));
        Assert.Equal(Failure.NotFound, error.Failure);
        Assert.Contains("sync.sources", error.Message, StringComparison.Ordinal);
        Assert.Contains("A newer version of Aronia can.", error.Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task SyncListShowsBothDirectionsStatesTimesAndWaitingChangeset()
    {
        var sources = Sources(Array(
            Source("staging", "pull", Environment("0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "staging", "staging"),
                caughtUp: true, lastSyncedAt: "2026-01-02T10:00:00Z", lastPublishedAt: "2026-01-01T09:30:00Z"),
            Source("production", "push", Environment(DatabaseId, "production", "production"),
                pending: PendingId, caughtUp: true, lastSyncedAt: "2026-01-03T11:00:00Z")
        ), "[\"staging\"]");
        var host = Host(sources, Status());
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);

        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        Assert.Equal(["environment", "how", "state", "lastSyncedAt", "lastPublishedAt", "changeset"], list.Columns.Select(c => c.Key));
        Assert.Equal(2, list.Records.Count);
        Assert.Equal("staging", list.Records[0].Id);
        Assert.Equal("staging", PlaceSample.Cell(list, 0, "environment").Text);
        Assert.Equal("pulled from here", PlaceSample.Cell(list, 0, "how").Text);
        Assert.Equal(("up to date", Tone.Good), (PlaceSample.Cell(list, 0, "state").Text, PlaceSample.Cell(list, 0, "state").Tone));
        Assert.Equal("2026-01-02 10:00", PlaceSample.Cell(list, 0, "lastSyncedAt").Text);
        Assert.Equal(PlaceSample.Ticks("2026-01-02T10:00:00Z"), PlaceSample.Cell(list, 0, "lastSyncedAt").Number);
        Assert.Equal("2026-01-01 09:30", PlaceSample.Cell(list, 0, "lastPublishedAt").Text);
        Assert.Null(PlaceSample.Cell(list, 0, "changeset").Text);

        Assert.Equal("production", PlaceSample.Cell(list, 1, "environment").Text);
        Assert.Equal("pushes to here", PlaceSample.Cell(list, 1, "how").Text);
        Assert.Equal(("waits for approval", Tone.Attention), (PlaceSample.Cell(list, 1, "state").Text, PlaceSample.Cell(list, 1, "state").Tone));
        Assert.Equal(PendingId, PlaceSample.Cell(list, 1, "changeset").Text);
        Assert.Equal(new RecordTarget("changesets", PendingId), PlaceSample.Cell(list, 1, "changeset").Target);
        Assert.Null(PlaceSample.Cell(list, 1, "lastPublishedAt").Text);

        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal("This database is local's own", about.Title);
        Assert.Equal(("not restored", Tone.Good), (about.State?.Text, about.State?.Tone));
        Assert.Equal("local (development)", PlaceSample.Fact(about, "Database from").Value.Text);
        Assert.Equal("local (development)", PlaceSample.Fact(about, "This host").Value.Text);
        Assert.Equal(DatabaseId, PlaceSample.Fact(about, "Database id").Value.Text);
        Assert.Equal("no", PlaceSample.Fact(about, "Restored").Value.Text);
        Assert.DoesNotContain(about.Facts, f => f.Label == "Waiting work");
        var waiting = PlaceSample.Section<RecordsSection>(about, "work");
        Assert.Equal("Work that waits", waiting.Title);
        Assert.Equal("No work waits.", waiting.Note);
        Assert.Contains("Fetch files", string.Join(", ", about.Actions.Select(a => a.Label)), StringComparison.Ordinal);
        Assert.All(host.Handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task StateFollowsPendingChangesetCaughtUpAndLastSyncedAt()
    {
        var sources = Sources(Array(
            Source("waiting", "pull", Environment(DatabaseId, "production", "production"), pending: PendingId, caughtUp: true),
            Source("changeset", "pull", Environment(DatabaseId, "production", "production"), pending: PendingId, caughtUp: false),
            Source("unfinished", "pull", Environment(DatabaseId, "production", "production"), pending: null, caughtUp: false),
            // An earlier pull was published, and the changeset of the latest was abandoned.
            Source("abandoned", "pull", Environment(DatabaseId, "production", "production"), pending: null, caughtUp: false, lastPublishedAt: "2026-01-01T10:00:00Z"),
            // Aronia forgets that it was caught up when the changeset is published.
            Source("published", "push", Environment(DatabaseId, "production", "production"), pending: null, caughtUp: false, lastPublishedAt: "2026-01-02T10:00:01Z"),
            Source("never", "pull", Environment(DatabaseId, "production", "production"), pending: null, caughtUp: false, lastSyncedAt: null),
            Source("done", "pull", Environment(DatabaseId, "production", "production"), pending: null, caughtUp: true)
        ));
        var host = Host(sources);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        Assert.Equal(
            ["waits for approval", "in a changeset", "not finished", "not finished", "published", "never", "up to date"],
            Enumerable.Range(0, 7).Select(i => PlaceSample.Cell(list, i, "state").Text));
        Assert.Equal(Tone.Attention, PlaceSample.Cell(list, 0, "state").Tone);
        Assert.Equal(Tone.Attention, PlaceSample.Cell(list, 1, "state").Tone);
        Assert.Equal(Tone.Attention, PlaceSample.Cell(list, 2, "state").Tone);
        Assert.Equal(Tone.Attention, PlaceSample.Cell(list, 3, "state").Tone);
        Assert.Equal(Tone.Good, PlaceSample.Cell(list, 4, "state").Tone);
        Assert.Equal(Tone.Quiet, PlaceSample.Cell(list, 5, "state").Tone);
        Assert.Equal(Tone.Good, PlaceSample.Cell(list, 6, "state").Tone);
        Assert.Equal("published", (await workspace.RecordAsync("sync", "published", CancellationToken.None)).State?.Text);
    }

    [Fact(Timeout = 20000)]
    public async Task ConfiguredSourcesWithoutARowAreShownAsNeverAndCanBeOpened()
    {
        var sources = Sources(Array(
            Source("staging", "pull", Environment(DatabaseId, "staging", "staging"), caughtUp: true)
        ), "[\"archive\",\"staging\"]");
        var host = Host(sources);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);

        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        Assert.Equal(2, list.Records.Count);
        Assert.Equal("staging", PlaceSample.Cell(list, 0, "environment").Text);
        Assert.Equal("archive", PlaceSample.Cell(list, 1, "environment").Text);
        Assert.Equal("archive", list.Records[1].Id);
        Assert.Equal("pulled from here", PlaceSample.Cell(list, 1, "how").Text);
        Assert.Equal(("never", Tone.Quiet), (PlaceSample.Cell(list, 1, "state").Text, PlaceSample.Cell(list, 1, "state").Tone));
        Assert.Null(PlaceSample.Cell(list, 1, "lastSyncedAt").Text);
        Assert.Null(PlaceSample.Cell(list, 1, "lastPublishedAt").Text);
        Assert.Null(PlaceSample.Cell(list, 1, "changeset").Text);

        var record = await workspace.RecordAsync("sync", "archive", CancellationToken.None);
        Assert.Equal("archive", record.Id);
        Assert.Equal("archive", record.Title);
        Assert.Equal(("never", Tone.Quiet), (record.State?.Text, record.State?.Tone));
        var pull = Assert.Single(record.Actions, a => a.Label == "Pull from here");
        var action = Assert.IsType<OperationAction>(pull);
        Assert.Equal("sync.pull", action.Call.Operation);
        Assert.Equal("""{"source":"archive"}""", action.Call.Json);
    }

    [Fact(Timeout = 20000)]
    public async Task PushSourcesShowTheEnvironmentNameKeepTheHostNameAndHaveNoActions()
    {
        var sources = Sources(Array(
            Source("staging", "pull", Environment(DatabaseId, "staging", "staging"), caughtUp: true),
            Source(PushId, "push", Environment(DatabaseId, "local", "development"), pending: PendingId, caughtUp: true)
        ));
        var host = Host(sources);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);

        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        Assert.Equal("local", PlaceSample.Cell(list, 1, "environment").Text);
        Assert.Equal(PushId, list.Records[1].Id);
        Assert.Equal("pushes to here", PlaceSample.Cell(list, 1, "how").Text);
        Assert.Equal("waits for approval", PlaceSample.Cell(list, 1, "state").Text);

        var record = await workspace.RecordAsync("sync", PushId, CancellationToken.None);
        Assert.Equal(PushId, record.Id);
        Assert.Equal("local", record.Title);
        Assert.Equal("pushes to here", PlaceSample.Fact(record, "Direction").Value.Text);
        Assert.Empty(record.Actions);
    }

    [Fact(Timeout = 20000)]
    public async Task PullSourcesOfferPullAndFetchFiles()
    {
        var sources = Sources(Array(
            Source("staging", "pull", Environment(DatabaseId, "staging", "staging"), caughtUp: true)
        ));
        var host = Host(sources);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var record = await workspace.RecordAsync("sync", "staging", CancellationToken.None);
        Assert.Equal(["Pull from here", "Fetch files from here"], record.Actions.Select(a => a.Label));
        Assert.Equal("sync.pull", Assert.IsType<OperationAction>(record.Actions[0]).Call.Operation);
        Assert.Equal("""{"source":"staging"}""", Assert.IsType<OperationAction>(record.Actions[0]).Call.Json);
        Assert.Equal("sync.fetchFiles", Assert.IsType<OperationAction>(record.Actions[1]).Call.Operation);
        Assert.Equal("""{"source":"staging"}""", Assert.IsType<OperationAction>(record.Actions[1]).Call.Json);
        Assert.All(host.Handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task ARestoredDatabaseCostsOneMoreRequestForItsName()
    {
        var normal = Host(Sources("[]"), Status());
        using (var workspace = await Sample.OpenWorkspaceAsync(normal.Handler))
        {
            Assert.False(workspace.Restored);
            Assert.Null(workspace.RestoredFrom);
            Assert.DoesNotContain(normal.Handler.Requests, r => r.PathAndQuery == "/api/authoring/v1/status");
        }

        var restored = Host(Sources("[]"),
            Status(restored: "restored", identityRestored: true, outboundOn: false,
                name: "production", kind: "production", configuredName: "staging", configuredKind: "staging"),
            meta: PlaceSample.Meta(restored: true));
        using (var workspace = await Sample.OpenWorkspaceAsync(restored.Handler))
        {
            Assert.True(workspace.Restored);
            Assert.Equal("production", workspace.RestoredFrom);
            Assert.Equal("production", workspace.RestoredFromKind);
            Assert.Equal(1, restored.Handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/status"));
        }
        Assert.All(restored.Handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task ARestoredSyncingHostNamesWhereItCameFromAndWhatIsOff()
    {
        var host = Host(Sources("[]", """["archive"]"""),
            Status(restored: "restored", identityRestored: true, outboundOn: false,
                name: "production", kind: "production", configuredName: "staging", configuredKind: "staging"),
            meta: PlaceSample.Meta(restored: true));
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal("This database came from production", about.Title);
        Assert.Equal(("restored", Tone.Attention), (about.State?.Text, about.State?.Tone));
        Assert.Equal("yes", PlaceSample.Fact(about, "Restored").Value.Text);
        Assert.Equal(Tone.Attention, PlaceSample.Fact(about, "Restored").Value.Tone);
        Assert.Equal("production (production)", PlaceSample.Fact(about, "Database from").Value.Text);
        Assert.Equal("staging (staging)", PlaceSample.Fact(about, "This host").Value.Text);
        Assert.Equal("Jobs, webhooks, email, embeddings and pulls are off until the database is adopted.",
            PlaceSample.Fact(about, "Off until adopted").Value.Text);
        Assert.Equal([("Adopt database", null), ("Pull", "Pulling is off until the database is adopted."), ("Fetch files", "Fetching files is off until the database is adopted."), ("Push to another environment", "Pushing is off until the database is adopted.")],
            about.Actions.Select(a => (a.Label, a.Off)));
        var record = await workspace.RecordAsync("sync", "archive", CancellationToken.None);
        Assert.Equal([("Pull from here", "Pulling is off until the database is adopted."), ("Fetch files from here", "Fetching files is off until the database is adopted.")],
            record.Actions.Select(a => (a.Label, a.Off)));
        var adopt = Assert.IsType<OperationAction>(about.Actions[0]);
        Assert.Equal("environment.adopt", adopt.Call.Operation);
        Assert.Equal("{}", adopt.Call.Json);
    }

    [Fact(Timeout = 20000)]
    public async Task AProductionHostRestoredKeepsOutboundWorkOn()
    {
        var host = Host(Sources("[]"),
            Status(restored: "restoredOutboundOn", identityRestored: true, outboundOn: true,
                name: "production", kind: "production", configuredName: "production", configuredKind: "production"),
            meta: PlaceSample.Meta(restored: true));
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal("This database came from production", about.Title);
        Assert.Equal("restored, outbound on", about.State?.Text);
        Assert.Equal("Outbound work stays on, as a production host's policy keeps it on.", PlaceSample.Fact(about, "Off until adopted").Value.Text);
        Assert.Equal([("Adopt database", null), ("Pull", null), ("Fetch files", null), ("Push to another environment", "Pushing is off until the database is adopted.")], about.Actions.Select(a => (a.Label, a.Off)));
        Assert.DoesNotContain("adopt", PlaceSample.Fact(about, "Files at a source").Value.Text, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task WhetherItIsRestoredIsReadAgainAndAnAnswerThatDoesNotSayChangesNothing()
    {
        var restored = Status(restored: "restored", identityRestored: true, outboundOn: false, name: "production", kind: "production", configuredName: "staging", configuredKind: "staging");
        var answer = restored;
        var host = Host(Sources("[]"), () => answer, meta: PlaceSample.Meta(restored: true));
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        Assert.Equal((true, "production"), (workspace.Restored, workspace.RestoredFrom));

        answer = """{"environment":"staging","restored":"notChecked"}""";
        await workspace.ReadRestoredAsync(CancellationToken.None);
        Assert.Equal((true, "production"), (workspace.Restored, workspace.RestoredFrom));

        answer = Status();
        await workspace.ReadRestoredAsync(CancellationToken.None);
        Assert.Equal((false, null, null), (workspace.Restored, workspace.RestoredFrom, workspace.RestoredFromKind));

        // The list asks the same question.
        answer = restored;
        await workspace.ListAsync("sync", null, CancellationToken.None);
        Assert.Equal((true, "production"), (workspace.Restored, workspace.RestoredFrom));
        Assert.All(host.Handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task AnOlderAnswerThatComesLateDoesNotUndoANewerOne()
    {
        var restored = Status(restored: "restored", identityRestored: true, outboundOn: false, name: "production", kind: "production");
        var host = Host(Sources("[]"), restored, meta: PlaceSample.Meta(restored: true));
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var (older, newer) = (workspace.AskRestored(), workspace.AskRestored());
        using var own = System.Text.Json.JsonDocument.Parse(Status());
        using var copy = System.Text.Json.JsonDocument.Parse(restored);
        workspace.LearnRestored(newer, own.RootElement);
        workspace.LearnRestored(older, copy.RootElement);
        Assert.False(workspace.Restored);
    }

    [Fact(Timeout = 20000)]
    public async Task TheSyncAboutSaysWhatTheHostDoesNotSayInsteadOfZero()
    {
        var host = Host("""{"configured":[]}""",
            """{"environment":"test","roles":["web"],"scheduler":{"on":true,"jobs":true},"schema":{"hash":"h","applied":true,"pending":false},"restored":"notChecked"}""");
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal("Sync", about.Title);
        Assert.Equal("Not known", PlaceSample.Fact(about, "Restored").Value.Text);
        Assert.Equal("Not known", PlaceSample.Fact(about, "Database from").Value.Text);
        Assert.Equal("Not known", PlaceSample.Fact(about, "This host").Value.Text);
        Assert.Equal("Not known", PlaceSample.Fact(about, "Database id").Value.Text);
        Assert.Equal("Not known", PlaceSample.Fact(about, "Off until adopted").Value.Text);
        Assert.All(about.Facts, f => Assert.NotEqual("0", f.Value.Text));
        var waiting = PlaceSample.Section<RecordsSection>(about, "work");
        Assert.Equal("Work that waits", waiting.Title);
        Assert.Empty(waiting.Records);
        Assert.Equal("The host doesn't say.", waiting.Note);
    }

    [Fact(Timeout = 20000)]
    public async Task WorkThatWaitsListsSystemStatusConsumersAndCapsAtTenThousand()
    {
        var consumers = """
            [
              { "name": "webhook-dispatcher", "pending": 12, "oldestPendingAt": "2026-01-02T10:00:00Z", "updatedAt": "2026-01-02T11:00:00Z" },
              { "name": "search-indexer", "pending": 10000, "oldestPendingAt": null, "updatedAt": "2026-01-02T11:00:00Z" }
            ]
            """;
        var host = Host(Sources("[]"), Status(consumers: consumers));
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal("This database is local's own", about.Title);
        Assert.DoesNotContain(about.Facts, f => f.Label == "Waiting work");
        var waiting = PlaceSample.Section<RecordsSection>(about, "work");
        Assert.Equal("Work that waits", waiting.Title);
        Assert.Equal(["name", "pending", "oldestPendingAt"], waiting.Columns.Select(c => c.Key));
        Assert.Equal(2, waiting.Records.Count);
        Assert.Equal("webhook-dispatcher", PlaceSample.Cell(waiting, 0, "name").Text);
        Assert.Equal("12", PlaceSample.Cell(waiting, 0, "pending").Text);
        Assert.Equal(12d, PlaceSample.Cell(waiting, 0, "pending").Number);
        Assert.Equal("2026-01-02 10:00", PlaceSample.Cell(waiting, 0, "oldestPendingAt").Text);
        Assert.Equal("search-indexer", PlaceSample.Cell(waiting, 1, "name").Text);
        Assert.Equal("10,000 or more", PlaceSample.Cell(waiting, 1, "pending").Text);
        Assert.Null(PlaceSample.Cell(waiting, 1, "oldestPendingAt").Text);
    }
}
