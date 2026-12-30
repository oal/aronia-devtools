#pragma warning disable xUnit1051
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class DetailActionsTests
{
    private const string EntryId = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";
    private const string ChangesetId = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
    private const string WebhookId = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f92";
    private const string RunId = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f93";
    private const string JobName = "demo.report";
    private const string HandlerName = "search.mirror";

    private static readonly string[] AllOperations =
    [
        "entries.update", "entries.publish", "entries.unpublish", "entries.duplicate", "entries.delete", "entries.restore",
        "changesets.publish", "changesets.schedule", "changesets.unschedule", "changesets.requestReview", "changesets.validate", "changesets.abandon",
        "jobs.run", "webhooks.test", "webhooks.update", "webhooks.delete",
        "handlers.replay", "handlers.skip", "handlers.forget", "schema.apply",
    ];

    private static readonly string AccessAll = AccessOf(AllOperations);

    private static string AccessOf(params string[] operations) =>
        "{\"scopes\":[\"*\"],\"operations\":[" + string.Join(",", operations.Select(Sample.Json)) + "]}";

    private static FakeHandler Host(Func<HttpRequestMessage, HttpResponseMessage?> handle, string? access = null,
        string? operations = null, string? meta = null) =>
        PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                return Reply.Json(operations ?? OperationFixture.OperationsPage());
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json(access ?? AccessAll);
            }
            return handle(request);
        }, meta: meta);

    private static string OperationsWithout(params string[] names)
    {
        var page = JsonNode.Parse(OperationFixture.OperationsPage())!.AsObject();
        var items = page["items"]!.AsArray();
        foreach (var item in items.ToList())
        {
            if (item is not null && (string?)item["name"] is { } name && names.Contains(name))
            {
                items.Remove(item);
            }
        }
        return page.ToJsonString();
    }

    private static string EntryAnswer(string status, string? locale = "en", long? revision = 12) =>
        "{\"id\":\"" + EntryId + "\",\"type\":\"article\",\"locale\":" + (locale is null ? "null" : Sample.Json(locale))
        + ",\"sys\":{\"site\":\"main\",\"status\":" + Sample.Json(status) + ",\"title\":\"Title\",\"url\":\"/x\","
        + "\"locales\":[\"en\",\"nb\"],\"version\":null,\"revision\":"
        + (revision is { } value ? value.ToString(CultureInfo.InvariantCulture) : "null")
        + ",\"createdAt\":\"2026-01-01T00:00:00Z\",\"updatedAt\":\"2026-01-01T00:00:00Z\","
        + "\"publishedAt\":null,\"firstPublishedAt\":null,\"parent\":null},\"fields\":{}}";

    private const string EmptyDiff = """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","type":"article","from":"published","to":"draft","parts":[]}""";
    private const string EmptyCompare = """{"entries":[],"total":0,"next":null,"state":"published"}""";

    private static string ChangesetAnswer(string state, long? version = 4, string id = ChangesetId,
        string approvalPath = "/admin/changesets/" + ChangesetId, bool approved = false) =>
        $$"""
        {
          "id": {{Sample.Json(id)}},
          "title": "Spring campaign",
          "kind": "named",
          "state": {{Sample.Json(state)}},
          "owner": { "kind": "user", "id": "u1", "client": "aronia-cli", "name": "Ada" },
          "publishAt": null,
          "version": {{(version is { } value ? value.ToString(CultureInfo.InvariantCulture) : "null")}},
          "contentHash": "sha256:abc",
          "createdAt": "2026-01-01T10:00:00Z",
          "updatedAt": "2026-01-02T10:00:00Z",
          "publishedAt": null,
          "failure": null,
          "entries": [],
          "conflicts": 0,
          "review": {
            "requested": null,
            "approvals": [],
            "rejected": null,
            "approved": {{(approved ? "true" : "false")}},
            "approvalStale": false,
            "approvalPath": {{Sample.Json(approvalPath)}}
          },
          "sites": ["main"]
        }
        """;

    private static string JobAnswer(string name = JobName) =>
        $$"""
        {
          "job": {
            "name": {{Sample.Json(name)}},
            "schedule": null,
            "description": "Writes a report.",
            "destructive": false,
            "timeoutSeconds": 300,
            "nextRunAt": null,
            "lastRun": null,
            "inputSchema": null,
            "inputRequired": false
          },
          "runs": []
        }
        """;

    private static string RunAnswer() =>
        $$"""
        {
          "id": "{{RunId}}",
          "job": "{{JobName}}",
          "trigger": "manual",
          "state": "succeeded",
          "attempts": 1,
          "actor": null,
          "createdAt": "2026-01-01T00:00:00Z",
          "startedAt": null,
          "finishedAt": null,
          "result": null,
          "error": null,
          "input": null,
          "key": null,
          "concurrencyKey": "",
          "notBefore": "2026-01-01T00:00:00Z"
        }
        """;

    private static string WebhookAnswer(string id = WebhookId) =>
        $$"""
        {
          "id": {{Sample.Json(id)}},
          "name": "search",
          "kind": "events",
          "source": "api",
          "url": "https://hooks.example.com/aronia",
          "events": ["entry.published"],
          "sites": [],
          "types": [],
          "locales": [],
          "headers": [],
          "enabled": true,
          "failures": 0,
          "disabledReason": null,
          "createdAt": "2026-01-01T10:00:00Z",
          "updatedAt": "2026-01-02T10:00:00Z",
          "include": null,
          "where": null,
          "select": null,
          "visibility": null,
          "reader": null,
          "documentWarning": null,
          "documentWarningAt": null,
          "failingSince": null
        }
        """;

    private static string HandlerAnswer(string name = HandlerName, bool declared = true, int parked = 0, bool waiting = false)
    {
        var waitingOn = waiting
            ? "{\"handler\":" + Sample.Json(name) + ",\"event\":\"" + EntryId + "\",\"eventType\":\"entry.published\",\"state\":\"retrying\","
              + "\"attempts\":2,\"error\":\"timeout\",\"firstFailedAt\":\"2026-01-02T09:00:00Z\","
              + "\"lastFailedAt\":\"2026-01-02T09:30:00Z\",\"nextAttemptAt\":\"2026-01-02T10:30:00Z\",\"reason\":null}"
            : "null";
        return $$"""
        {
          "items": [
            {
              "name": {{Sample.Json(name)}},
              "declared": {{(declared ? "true" : "false")}},
              "description": null,
              "events": [],
              "sites": [],
              "types": [],
              "kinds": [],
              "locales": [],
              "onFailure": null,
              "startAt": null,
              "maxAttempts": null,
              "timeoutSeconds": null,
              "runsWhenRestored": false,
              "includeOwnEvents": false,
              "cursor": "1.1",
              "cursorUpdatedAt": null,
              "pending": 0,
              "oldestPendingAt": null,
              "parked": {{parked.ToString(CultureInfo.InvariantCulture)}},
              "retrying": {{(waiting ? "1" : "0")}},
              "replaying": 0,
              "waitingOn": {{waitingOn}}
            }
          ],
          "runnerOn": true,
          "restored": false
        }
        """;
    }

    private static string PlanAnswer(bool destructive = false, bool approved = false, bool upToDate = false,
        string? planHash = "sha256:abc", string? approvalPath = "/admin/schema/plans/sha256%3Aabc")
    {
        var steps = upToDate ? "" : $$"""
            { "kind": "{{(destructive ? "prune" : "addField")}}", "type": "article", "field": "summary",
              "description": "Change", "consumerSafe": true, "destructive": {{(destructive ? "true" : "false")}}, "supported": true }
            """;
        return $$"""
        {
          "plan": {
            "fromHash": "sha256:applied",
            "toHash": "sha256:code",
            "steps": [{{steps}}],
            "canApply": {{(destructive ? "false" : "true")}},
            "hasDestructive": {{(destructive ? "true" : "false")}},
            "consumerSafe": true
          },
          "upToDate": {{(upToDate ? "true" : "false")}},
          "planHash": {{Sample.Json(planHash)}},
          "approved": {{(approved ? "true" : "false")}},
          "approvalPath": {{Sample.Json(approvalPath)}}
        }
        """;
    }

    private static async Task<IReadOnlyList<DetailAction>> EntryActionsAsync(string status, string? locale = "en",
        long? revision = 12, string? access = null, string? operations = null)
    {
        var handler = Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/entries/{EntryId}")
            {
                return Reply.Json(EntryAnswer(status, locale, revision));
            }
            if (path == $"/api/authoring/v1/entries/{EntryId}/diff")
            {
                return Reply.Json(EmptyDiff);
            }
            return null;
        }, access: access, operations: operations);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        return (await workspace.GetAsync(Guid.Parse(EntryId), locale, CancellationToken.None)).Actions;
    }

    private static async Task<IReadOnlyList<DetailAction>> ChangesetActionsAsync(string state, long? version = 4,
        string approvalPath = "/admin/changesets/" + ChangesetId, string id = ChangesetId, string? access = null,
        string? operations = null, string? meta = null)
    {
        var handler = Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var root = $"/api/authoring/v1/changesets/{Uri.EscapeDataString(id)}";
            if (path == root)
            {
                return Reply.Json(ChangesetAnswer(state, version, id, approvalPath));
            }
            if (path == root + "/diff")
            {
                return Reply.Json(EmptyDiff);
            }
            if (path == root + "/compare")
            {
                return Reply.Json(EmptyCompare);
            }
            return null;
        }, access: access, operations: operations, meta: meta);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        return (await workspace.RecordAsync("changesets", id, CancellationToken.None)).Actions;
    }

    private static async Task<IReadOnlyList<DetailAction>> JobActionsAsync(string? access = null, string name = JobName)
    {
        var handler = Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/jobs/{Uri.EscapeDataString(name)}")
            {
                return Reply.Json(JobAnswer(name));
            }
            if (path == $"/api/authoring/v1/jobs/runs/{RunId}")
            {
                return Reply.Json(RunAnswer());
            }
            return null;
        }, access: access);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        return (await workspace.RecordAsync("jobs", name, CancellationToken.None)).Actions;
    }

    private static async Task<IReadOnlyList<DetailAction>> RunActionsAsync()
    {
        var handler = Host(request =>
            request.RequestUri!.AbsolutePath == $"/api/authoring/v1/jobs/runs/{RunId}" ? Reply.Json(RunAnswer()) : null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        return (await workspace.RecordAsync("jobs", "run:" + RunId, CancellationToken.None)).Actions;
    }

    private static async Task<IReadOnlyList<DetailAction>> WebhookActionsAsync(string? access = null)
    {
        var handler = Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/webhooks/{WebhookId}")
            {
                return Reply.Json(WebhookAnswer());
            }
            if (path == $"/api/authoring/v1/webhooks/{WebhookId}/deliveries")
            {
                return Reply.Json("""{"items":[]}""");
            }
            return null;
        }, access: access);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        return (await workspace.RecordAsync("webhooks", WebhookId, CancellationToken.None)).Actions;
    }

    private static async Task<IReadOnlyList<DetailAction>> HandlerActionsAsync(bool declared = true, int parked = 0,
        bool waiting = false, string name = HandlerName)
    {
        var handler = Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/handlers")
            {
                return Reply.Json(HandlerAnswer(name, declared, parked, waiting));
            }
            if (path == "/api/authoring/v1/handlers/failures")
            {
                return Reply.Json("""{"items":[]}""");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        return (await workspace.RecordAsync("handlers", name, CancellationToken.None)).Actions;
    }

    private static async Task<IReadOnlyList<DetailAction>> SchemaActionsAsync(string plan, string? access = null,
        string? operations = null, string? meta = null)
    {
        var handler = Host(request =>
            request.RequestUri!.AbsolutePath == "/api/authoring/v1/schema/plan" ? Reply.Json(plan) : null,
            access: access, operations: operations, meta: meta);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var list = await workspace.ListAsync("schema", null, CancellationToken.None);
        return Assert.IsType<RecordDetail>(list.About).Actions;
    }

    private static OperationAction Op(IReadOnlyList<DetailAction> actions, string operation) =>
        Assert.Single(actions.OfType<OperationAction>(), a => a.Call.Operation == operation);

    private static void IsCall(OperationAction action, string label, string json)
    {
        Assert.Equal(label, action.Label);
        Assert.Equal(json, action.Call.Json);
    }

    [Fact(Timeout = 20000)]
    public async Task AnEntryOffersWhatItsStatusAllows()
    {
        var published = await EntryActionsAsync("published");
        Assert.Equal(["Update", "Unpublish", "Duplicate", "Delete"], published.Select(a => a.Label));
        IsCall(Op(published, "entries.update"), "Update",
            """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","locale":"en","baseRevision":12}""");
        IsCall(Op(published, "entries.unpublish"), "Unpublish", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"}""");
        IsCall(Op(published, "entries.duplicate"), "Duplicate", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"}""");
        IsCall(Op(published, "entries.delete"), "Delete", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"}""");

        var changed = await EntryActionsAsync("changed");
        Assert.Equal(["Update", "Publish", "Unpublish", "Duplicate", "Delete"], changed.Select(a => a.Label));
        IsCall(Op(changed, "entries.publish"), "Publish", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"}""");
        IsCall(Op(changed, "entries.unpublish"), "Unpublish", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"}""");

        var draft = await EntryActionsAsync("draft");
        Assert.Equal(["Update", "Publish", "Duplicate", "Delete"], draft.Select(a => a.Label));

        var deleted = await EntryActionsAsync("deleted");
        Assert.Equal(["Restore"], deleted.Select(a => a.Label));
        IsCall(Op(deleted, "entries.restore"), "Restore", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90"}""");
    }

    [Fact(Timeout = 20000)]
    public async Task AnEntrysUpdateLeavesOutAMissingLocaleAndRevision()
    {
        var noLocale = await EntryActionsAsync("draft", locale: null);
        IsCall(Op(noLocale, "entries.update"), "Update",
            """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","baseRevision":12}""");

        var noRevision = await EntryActionsAsync("draft", revision: null);
        IsCall(Op(noRevision, "entries.update"), "Update",
            """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","locale":"en"}""");
    }

    [Fact(Timeout = 20000)]
    public async Task AChangesetOffersTheActionsOfItsState()
    {
        var open = await ChangesetActionsAsync("open");
        Assert.Equal(["Publish", "Schedule", "Request review", "Validate", "Abandon"], open.Select(a => a.Label));
        IsCall(Op(open, "changesets.publish"), "Publish", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","version":4}""");
        IsCall(Op(open, "changesets.schedule"), "Schedule", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","version":4}""");
        IsCall(Op(open, "changesets.requestReview"), "Request review", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","version":4}""");
        IsCall(Op(open, "changesets.validate"), "Validate", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01"}""");
        IsCall(Op(open, "changesets.abandon"), "Abandon", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","version":4}""");
        Assert.Empty(open.OfType<PageAction>());

        var inReview = await ChangesetActionsAsync("in_review");
        Assert.Equal(["Publish", "Schedule", "Approve in admin", "Validate", "Abandon"], inReview.Select(a => a.Label));
        var page = Assert.Single(inReview.OfType<PageAction>());
        Assert.Equal(new Uri("https://example.com/admin/changesets/" + ChangesetId), page.Page);
        IsCall(Op(inReview, "changesets.publish"), "Publish", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","version":4}""");

        var approved = await ChangesetActionsAsync("approved");
        Assert.Equal(["Publish", "Schedule", "Validate", "Abandon"], approved.Select(a => a.Label));
        Assert.Empty(approved.OfType<PageAction>());

        var scheduled = await ChangesetActionsAsync("scheduled");
        Assert.Equal(["Unschedule", "Validate"], scheduled.Select(a => a.Label));
        IsCall(Op(scheduled, "changesets.unschedule"), "Unschedule", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","version":4}""");

        var failed = await ChangesetActionsAsync("failed");
        Assert.Equal(["Unschedule", "Validate", "Abandon"], failed.Select(a => a.Label));

        Assert.Empty(await ChangesetActionsAsync("published"));
        Assert.Empty(await ChangesetActionsAsync("abandoned"));
    }

    [Fact(Timeout = 20000)]
    public async Task AChangesetWaitingForApprovalOffersItsAdminPageOnlyWhenItIsOnTheHost()
    {
        Assert.StartsWith("https://example.com/", (await ChangesetActionsAsync("in_review")).OfType<PageAction>().Single().Page.AbsoluteUri);

        foreach (var foreign in new[]
        {
            "https://elsewhere.example.com/admin/changesets/x",
            "http://example.com/admin/changesets/x",
            "https://example.com.evil.test/admin/changesets/x",
            "javascript:alert(1)",
            "",
        })
        {
            var actions = await ChangesetActionsAsync("in_review", approvalPath: foreign);
            Assert.Empty(actions.OfType<PageAction>());
            Assert.Contains(actions, a => a is OperationAction { Call.Operation: "changesets.publish" });
        }
    }

    [Fact(Timeout = 20000)]
    public async Task AJobOffersRunNowAndARunOffersNothing()
    {
        var job = await JobActionsAsync();
        var run = Assert.Single(job);
        Assert.Equal("Run now", run.Label);
        var action = Assert.IsType<OperationAction>(run);
        Assert.Equal("jobs.run", action.Call.Operation);
        Assert.Equal("""{"job":"demo.report"}""", action.Call.Json);

        Assert.Empty(await RunActionsAsync());
    }

    [Fact(Timeout = 20000)]
    public async Task AWebhookOffersTestUpdateAndDelete()
    {
        var actions = await WebhookActionsAsync();
        Assert.Equal(["Send test", "Update", "Delete"], actions.Select(a => a.Label));
        IsCall(Op(actions, "webhooks.test"), "Send test", """{"webhook":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f92"}""");
        IsCall(Op(actions, "webhooks.update"), "Update", """{"webhook":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f92"}""");
        IsCall(Op(actions, "webhooks.delete"), "Delete", """{"webhook":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f92"}""");
    }

    [Fact(Timeout = 20000)]
    public async Task AnEventHandlerOffersWhatItsStateAllows()
    {
        var active = await HandlerActionsAsync(declared: true, parked: 2, waiting: true);
        Assert.Equal(["Replay", "Skip event"], active.Select(a => a.Label));
        IsCall(Op(active, "handlers.replay"), "Replay", """{"handler":"search.mirror"}""");
        IsCall(Op(active, "handlers.skip"), "Skip event", """{"handler":"search.mirror"}""");

        Assert.Empty(await HandlerActionsAsync(declared: true, parked: 0, waiting: false));

        var removed = await HandlerActionsAsync(declared: false, parked: 0, waiting: false);
        var forget = Assert.Single(removed);
        IsCall(Assert.IsType<OperationAction>(forget), "Forget", """{"handler":"search.mirror"}""");
    }

    [Fact(Timeout = 20000)]
    public async Task TheSchemaOffersApplyOrItsApprovalPage()
    {
        var apply = await SchemaActionsAsync(PlanAnswer());
        var action = Assert.IsType<OperationAction>(Assert.Single(apply));
        IsCall(action, "Apply plan", """{"plan":"sha256:abc"}""");
        Assert.Equal("schema.apply", action.Call.Operation);

        var needsApproval = await SchemaActionsAsync(PlanAnswer(destructive: true));
        var page = Assert.IsType<PageAction>(Assert.Single(needsApproval));
        Assert.Equal("Approve plan", page.Label);
        Assert.Equal(new Uri("https://example.com/admin/schema/plans/sha256%3Aabc"), page.Page);
        Assert.Empty(needsApproval.OfType<OperationAction>());

        var approved = await SchemaActionsAsync(PlanAnswer(destructive: true, approved: true));
        IsCall(Assert.IsType<OperationAction>(Assert.Single(approved)), "Apply plan", """{"plan":"sha256:abc"}""");

        var development = await SchemaActionsAsync(PlanAnswer(destructive: true), meta: Sample.Meta(environment: "development"));
        IsCall(Assert.IsType<OperationAction>(Assert.Single(development)), "Apply plan", """{"plan":"sha256:abc"}""");

        Assert.Empty(await SchemaActionsAsync(PlanAnswer(upToDate: true)));
        Assert.Empty(await SchemaActionsAsync(PlanAnswer(destructive: true, approvalPath: "https://elsewhere.example.com/admin/schema/plans/x")));
    }

    [Fact(Timeout = 20000)]
    public async Task OperationsThePersonMayNotRunOrTheHostLacksAreNotOffered()
    {
        var published = await EntryActionsAsync("published", access: AccessOf("entries.update", "entries.duplicate"));
        Assert.Equal(["Update", "Duplicate"], published.Select(a => a.Label));

        var lacking = await EntryActionsAsync("changed", operations: OperationsWithout("entries.unpublish", "entries.duplicate"));
        Assert.Equal(["Update", "Publish", "Delete"], lacking.Select(a => a.Label));

        var changeset = await ChangesetActionsAsync("open", access: AccessOf("changesets.publish", "changesets.validate"));
        Assert.Equal(["Publish", "Validate"], changeset.Select(a => a.Label));

        var job = await JobActionsAsync(access: AccessOf("entries.update"));
        Assert.Empty(job);

        var webhook = await WebhookActionsAsync(access: AccessOf("webhooks.update"));
        Assert.Equal(["Update"], webhook.Select(a => a.Label));

        var schema = await SchemaActionsAsync(PlanAnswer(), access: AccessOf("entries.update"));
        Assert.Empty(schema);
    }

    [Fact(Timeout = 20000)]
    public async Task ACatalogThatCannotBeReadLeavesTheDetailWithoutButtons()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                return Reply.Problem(500, "catalog down");
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json(AccessAll);
            }
            if (path == $"/api/authoring/v1/entries/{EntryId}")
            {
                return Reply.Json(EntryAnswer("changed"));
            }
            if (path == $"/api/authoring/v1/entries/{EntryId}/diff")
            {
                return Reply.Json(EmptyDiff);
            }
            if (path == $"/api/authoring/v1/changesets/{ChangesetId}")
            {
                return Reply.Json(ChangesetAnswer("open"));
            }
            if (path == $"/api/authoring/v1/changesets/{ChangesetId}/diff")
            {
                return Reply.Json(EmptyDiff);
            }
            if (path == "/api/authoring/v1/schema/plan")
            {
                return Reply.Json(PlanAnswer());
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var entry = await workspace.GetAsync(Guid.Parse(EntryId), "en", CancellationToken.None);
        Assert.Equal("changed", entry.Status);
        Assert.Equal("Title", entry.Title);
        Assert.Empty(entry.Actions);

        var changeset = await workspace.RecordAsync("changesets", ChangesetId, CancellationToken.None);
        Assert.Equal("Spring campaign", changeset.Title);
        Assert.Empty(changeset.Actions);

        var schema = await workspace.ListAsync("schema", null, CancellationToken.None);
        Assert.Empty(Assert.IsType<RecordDetail>(schema.About).Actions);
    }

    [Fact(Timeout = 20000)]
    public async Task AnEntrysDetailReadsTheCatalogOnceForManyDetails()
    {
        var handler = Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/entries/{EntryId}")
            {
                return Reply.Json(EntryAnswer("changed"));
            }
            if (path == $"/api/authoring/v1/entries/{EntryId}/diff")
            {
                return Reply.Json(EmptyDiff);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        for (var i = 0; i < 5; i++)
        {
            var detail = await workspace.GetAsync(Guid.Parse(EntryId), "en", CancellationToken.None);
            Assert.NotEmpty(detail.Actions);
        }
        Assert.Equal(1, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/operations"));
        Assert.Equal(1, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/access"));
    }

    [Fact(Timeout = 20000)]
    public async Task TheCatalogIsStartedBesideTheDetailsOwnRequests()
    {
        var catalogSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothSeen = 0;
        bool catalogBeforeEntry = false;
        var handler = FakeHandler.ForAsync(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path is "/api/authoring/v1/operations" or "/api/authoring/v1/access")
            {
                if (Interlocked.Increment(ref bothSeen) == 2)
                {
                    catalogSeen.TrySetResult();
                }
                return Reply.Json(path.EndsWith("/operations", StringComparison.Ordinal) ? OperationFixture.OperationsPage() : AccessAll);
            }
            if (path == $"/api/authoring/v1/entries/{EntryId}")
            {
                var seen = await Task.WhenAny(catalogSeen.Task, Task.Delay(2000));
                catalogBeforeEntry = ReferenceEquals(seen, catalogSeen.Task);
                return Reply.Json(EntryAnswer("changed"));
            }
            if (path == $"/api/authoring/v1/entries/{EntryId}/diff")
            {
                return Reply.Json(EmptyDiff);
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
        var detail = await workspace.GetAsync(Guid.Parse(EntryId), "en", CancellationToken.None);
        Assert.NotEmpty(detail.Actions);
        Assert.True(catalogBeforeEntry);
    }

    [Fact(Timeout = 20000)]
    public async Task IdsAreWrittenAsJsonAndNotJoinedIntoIt()
    {
        const string oddId = "hook\"quote\\slash";
        var handler = Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/api/authoring/v1/webhooks/", StringComparison.Ordinal)
                && path.EndsWith("/deliveries", StringComparison.Ordinal))
            {
                return Reply.Json("""{"items":[]}""");
            }
            if (path.StartsWith("/api/authoring/v1/webhooks/", StringComparison.Ordinal))
            {
                return Reply.Json(WebhookAnswer(oddId));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("webhooks", oddId, CancellationToken.None);
        var actions = detail.Actions;
        Assert.Equal(3, actions.Count);
        IsCall(Op(actions, "webhooks.test"), "Send test", """{"webhook":"hook\"quote\\slash"}""");
        IsCall(Op(actions, "webhooks.update"), "Update", """{"webhook":"hook\"quote\\slash"}""");
        IsCall(Op(actions, "webhooks.delete"), "Delete", """{"webhook":"hook\"quote\\slash"}""");
    }

    [Fact(Timeout = 20000)]
    public async Task EveryFilledInPropertyExistsInTheOperationFixture()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "operations.json")));
        var properties = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var operation in fixture.RootElement.GetProperty("operations").EnumerateArray())
        {
            var name = operation.GetProperty("name").GetString()!;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (operation.TryGetProperty("input", out var input)
                && input.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in props.EnumerateObject())
                {
                    keys.Add(property.Name);
                }
            }
            properties[name] = keys;
        }

        var all = new List<DetailAction>();
        all.AddRange(await EntryActionsAsync("published"));
        all.AddRange(await EntryActionsAsync("changed"));
        all.AddRange(await EntryActionsAsync("draft", locale: null));
        all.AddRange(await EntryActionsAsync("deleted"));
        foreach (var state in new[] { "open", "in_review", "approved", "scheduled", "failed" })
        {
            all.AddRange(await ChangesetActionsAsync(state));
        }
        all.AddRange(await JobActionsAsync());
        all.AddRange(await WebhookActionsAsync());
        all.AddRange(await HandlerActionsAsync(declared: true, parked: 1, waiting: true));
        all.AddRange(await HandlerActionsAsync(declared: false));
        all.AddRange(await SchemaActionsAsync(PlanAnswer(destructive: true, approved: true)));

        var calls = all.OfType<OperationAction>().ToList();
        Assert.NotEmpty(calls);
        foreach (var call in calls)
        {
            Assert.True(properties.TryGetValue(call.Call.Operation, out var keys), $"No operation '{call.Call.Operation}' in operations.json.");
            using var input = JsonDocument.Parse(call.Call.Json);
            foreach (var property in input.RootElement.EnumerateObject())
            {
                Assert.True(keys!.Contains(property.Name),
                    $"'{property.Name}' is not an input of '{call.Call.Operation}' in operations.json.");
            }
        }
    }
}
