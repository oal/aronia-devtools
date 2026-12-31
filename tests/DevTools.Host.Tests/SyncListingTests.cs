#pragma warning disable xUnit1051
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class SyncListingTests
{
    private const string DatabaseId = "0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e02";
    private const string PendingId = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c000000";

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
        string name = "local", string kind = "development", string configuredName = "local", string configuredKind = "development") =>
        $$"""
        {
          "environment": {{Sample.Json(configuredKind)}},
          "roles": ["web", "worker"],
          "scheduler": { "on": true, "jobs": true },
          "schema": { "hash": "sha256:h", "applied": true, "pending": false },
          "consumers": [],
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

    private static FakeHost Host(string sources, string status = "", string[]? operations = null,
        string? meta = null, Func<HttpRequestMessage, HttpResponseMessage?>? extra = null)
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
                return Reply.Json(status.Length == 0 ? Status() : status);
            }
            return extra?.Invoke(request);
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
    public async Task SyncListShowsBothDirectionsStatesTimesAndWaitingChangeset()
    {
        var sources = Sources($$"""
            [
              {
                "name": "staging", "direction": "pull",
                "environment": { "id": "0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "name": "staging", "kind": "staging" },
                "cursor": "812.4410", "pendingChangeset": null, "caughtUp": false,
                "lastSyncedAt": "2026-01-02T10:00:00Z", "lastPublishedAt": "2026-01-01T09:30:00Z"
              },
              {
                "name": "production", "direction": "push",
                "environment": { "id": "{{DatabaseId}}", "name": "production", "kind": "production" },
                "cursor": "1200.44", "pendingChangeset": "{{PendingId}}", "caughtUp": true,
                "lastSyncedAt": "2026-01-03T11:00:00Z", "lastPublishedAt": null
              }
            ]
            """, "[\"staging\"]");
        var host = Host(sources, Status());
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);

        Assert.Contains(workspace.Listings, l => l.Key == "sync");
        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        Assert.Equal(["name", "direction", "state", "lastSyncedAt", "lastPublishedAt", "pendingChangeset"], list.Columns.Select(c => c.Key));
        Assert.Equal(2, list.Records.Count);
        Assert.Equal("staging", list.Records[0].Id);
        Assert.Equal("pulled from here", PlaceSample.Cell(list, 0, "direction").Text);
        Assert.Equal(("up to date", Tone.Good), (PlaceSample.Cell(list, 0, "state").Text, PlaceSample.Cell(list, 0, "state").Tone));
        Assert.Equal("2026-01-02 10:00", PlaceSample.Cell(list, 0, "lastSyncedAt").Text);
        Assert.Equal(PlaceSample.Ticks("2026-01-02T10:00:00Z"), PlaceSample.Cell(list, 0, "lastSyncedAt").Number);
        Assert.Equal("2026-01-01 09:30", PlaceSample.Cell(list, 0, "lastPublishedAt").Text);
        Assert.Null(PlaceSample.Cell(list, 0, "pendingChangeset").Text);

        Assert.Equal("pushes to here", PlaceSample.Cell(list, 1, "direction").Text);
        Assert.Equal(("waiting for approval", Tone.Attention), (PlaceSample.Cell(list, 1, "state").Text, PlaceSample.Cell(list, 1, "state").Tone));
        Assert.Equal(PendingId, PlaceSample.Cell(list, 1, "pendingChangeset").Text);
        Assert.Equal(new RecordTarget("changesets", PendingId), PlaceSample.Cell(list, 1, "pendingChangeset").Target);
        Assert.Null(PlaceSample.Cell(list, 1, "lastPublishedAt").Text);

        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal(("not restored", Tone.Good), (about.State?.Text, about.State?.Tone));
        Assert.Equal("local (development)", PlaceSample.Fact(about, "Database from").Value.Text);
        Assert.Equal("local (development)", PlaceSample.Fact(about, "This host").Value.Text);
        Assert.Equal(DatabaseId, PlaceSample.Fact(about, "Database id").Value.Text);
        Assert.Equal("no", PlaceSample.Fact(about, "Restored").Value.Text);
        Assert.Equal("1 pending: production", PlaceSample.Fact(about, "Waiting work").Value.Text);
        Assert.Equal(Tone.Attention, PlaceSample.Fact(about, "Waiting work").Value.Tone);
        Assert.Equal("staging", PlaceSample.Fact(about, "Configured sources").Value.Text);
        Assert.Contains("Fetch files", actionsText(about), StringComparison.Ordinal);
        Assert.All(host.Handler.Requests, r => Assert.Equal("GET", r.Method));
        static string actionsText(RecordDetail detail) => string.Join(", ", detail.Actions.Select(a => a.Label));
    }

    [Fact(Timeout = 20000)]
    public async Task AChangesetBeingWrittenShowsAsInAChangeset()
    {
        var sources = Sources($$"""
            [{"name": "staging", "direction": "pull", "environment": null, "cursor": "1.1",
              "pendingChangeset": "{{PendingId}}", "caughtUp": false, "lastSyncedAt": null, "lastPublishedAt": null}]
            """);
        var host = Host(sources);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        Assert.Equal(("in a changeset", Tone.Attention), (PlaceSample.Cell(list, 0, "state").Text, PlaceSample.Cell(list, 0, "state").Tone));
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
    public async Task AHostWithoutSyncSourcesInItsCatalogDoesNotGetThePlace()
    {
        var without = Host(Sources("[]"), operations: ["sync.pull", "sync.fetchFiles"]);
        using (var workspace = await Sample.OpenWorkspaceAsync(without.Handler))
        {
            Assert.DoesNotContain(workspace.Listings, l => l.Key == "sync");
            var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.ListAsync("sync", null, CancellationToken.None));
            Assert.Equal(Failure.NotFound, error.Failure);
        }

        var with = Host(Sources("[]"));
        using var withWorkspace = await Sample.OpenWorkspaceAsync(with.Handler);
        Assert.Contains(withWorkspace.Listings, l => l.Key == "sync");
    }

    [Fact(Timeout = 20000)]
    public async Task TheSyncAboutSaysWhatTheHostDoesNotSayInsteadOfZero()
    {
        var host = Host("""{"configured":[]}""",
            """{"environment":"test","roles":["web"],"scheduler":{"on":true,"jobs":true},"schema":{"hash":"h","applied":true,"pending":false},"consumers":[],"restored":"notChecked"}""");
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal("Not known", PlaceSample.Fact(about, "Restored").Value.Text);
        Assert.Equal("Not known", PlaceSample.Fact(about, "Database from").Value.Text);
        Assert.Equal("Not known", PlaceSample.Fact(about, "This host").Value.Text);
        Assert.Equal("Not known", PlaceSample.Fact(about, "Database id").Value.Text);
        Assert.Equal("Not known", PlaceSample.Fact(about, "Waiting work").Value.Text);
        Assert.Equal("None", PlaceSample.Fact(about, "Configured sources").Value.Text);
        Assert.All(about.Facts, f => Assert.NotEqual("0", f.Value.Text));
    }

    [Fact(Timeout = 20000)]
    public async Task ARestoredSyncingHostSaysWhatIsOffAndOffersAdopt()
    {
        var host = Host(Sources("[]"),
            Status(restored: "restored", identityRestored: true, outboundOn: false,
                name: "production", kind: "production", configuredName: "staging", configuredKind: "staging"),
            meta: PlaceSample.Meta(restored: true));
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var list = await workspace.ListAsync("sync", null, CancellationToken.None);
        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal(("restored", Tone.Attention), (about.State?.Text, about.State?.Tone));
        Assert.Equal("yes", PlaceSample.Fact(about, "Restored").Value.Text);
        Assert.Equal(Tone.Attention, PlaceSample.Fact(about, "Restored").Value.Tone);
        Assert.Equal("production (production)", PlaceSample.Fact(about, "Database from").Value.Text);
        Assert.Equal("staging (staging)", PlaceSample.Fact(about, "This host").Value.Text);
        Assert.Equal("Jobs, webhooks, email and other outbound work are off until the database is adopted.",
            PlaceSample.Fact(about, "Off until adopted").Value.Text);
        Assert.Equal(["Adopt database"], about.Actions.Select(a => a.Label));
        var adopt = Assert.IsType<OperationAction>(Assert.Single(about.Actions));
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
        Assert.Equal("restored, outbound on", about.State?.Text);
        Assert.Equal("Outbound work stays on, as a production host's policy keeps it on.", PlaceSample.Fact(about, "Off until adopted").Value.Text);
        Assert.Equal(["Adopt database"], about.Actions.Select(a => a.Label));
    }

    [Fact(Timeout = 20000)]
    public async Task ASyncSourceOffersPullAndFetchFiles()
    {
        var sources = Sources($$"""
            [{"name": "staging", "direction": "pull", "environment": {"id": "0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "name": "staging", "kind": "staging"},
              "cursor": "812.4410", "pendingChangeset": null, "caughtUp": false,
              "lastSyncedAt": "2026-01-02T10:00:00Z", "lastPublishedAt": null}]
            """, "[\"staging\"]");
        var host = Host(sources);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var detail = await workspace.RecordAsync("sync", "staging", CancellationToken.None);
        Assert.Equal("staging", detail.Title);
        Assert.Equal("pulled from here", PlaceSample.Fact(detail, "Direction").Value.Text);
        Assert.Equal("staging (staging)", PlaceSample.Fact(detail, "Environment").Value.Text);
        Assert.Equal("812.4410", PlaceSample.Fact(detail, "Cursor").Value.Text);
        Assert.Equal("None", PlaceSample.Fact(detail, "Pending changeset").Value.Text);
        Assert.Equal(["Pull from here", "Fetch files from here"], detail.Actions.Select(a => a.Label));
        Assert.Equal("sync.pull", Assert.IsType<OperationAction>(detail.Actions[0]).Call.Operation);
        Assert.Equal("""{"source":"staging"}""", Assert.IsType<OperationAction>(detail.Actions[0]).Call.Json);
        Assert.Equal("sync.fetchFiles", Assert.IsType<OperationAction>(detail.Actions[1]).Call.Operation);
        Assert.All(host.Handler.Requests, r => Assert.Equal("GET", r.Method));
    }
}
