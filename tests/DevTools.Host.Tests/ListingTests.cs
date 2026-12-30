#pragma warning disable xUnit1051
using System.Globalization;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class ListingTests
{
    private static readonly string[] ChangesetColumns =
        ["title", "state", "kind", "owner", "sites", "publishAt", "updatedAt", "createdAt", "publishedAt", "version", "id"];

    [Fact(Timeout = 20000)]
    public async Task ChangesetsListShowsFinishedAndNewestActivityAndPagesWithAfter()
    {
        var page1 = $$"""
            {
              "items": [
                {
                  "id": "{{PlaceSample.ChangesetId}}",
                  "title": "Spring campaign",
                  "kind": "named",
                  "state": "open",
                  "owner": { "kind": "user", "id": "u1", "client": "aronia-cli", "name": "Ada" },
                  "publishAt": "2027-03-08T07:00:00Z",
                  "version": 3,
                  "createdAt": "2026-01-01T10:00:00Z",
                  "updatedAt": "2026-01-02T10:00:00Z",
                  "publishedAt": null,
                  "sites": ["main", "docs"]
                },
                {
                  "id": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e02",
                  "title": "",
                  "kind": "agent",
                  "state": "published",
                  "owner": { "kind": "user", "id": "u2", "client": "Claude", "name": "Grace" },
                  "publishAt": null,
                  "version": 1,
                  "createdAt": "2025-12-01T10:00:00Z",
                  "updatedAt": "2025-12-02T10:00:00Z",
                  "publishedAt": "2025-12-03T10:00:00Z",
                  "sites": []
                }
              ],
              "next": "cursor-1"
            }
            """;
        var page2 = """
            {
              "items": [
                {
                  "id": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e03",
                  "title": "From a newer host",
                  "kind": "named",
                  "state": "frozen",
                  "owner": { "kind": "service", "id": "s1", "client": "deploy", "name": "Deployer" },
                  "publishAt": null,
                  "version": 1,
                  "createdAt": "2025-11-01T10:00:00Z",
                  "updatedAt": "2025-11-02T10:00:00Z",
                  "publishedAt": null,
                  "sites": ["main"]
                }
              ],
              "next": null
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/changesets")
            {
                return Reply.Json(UrlQuery.Value(request.RequestUri, "after") is null ? page1 : page2);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var first = await workspace.ListAsync("changesets", null, CancellationToken.None);
        Assert.Equal(ChangesetColumns, first.Columns.Select(c => c.Key));
        Assert.Equal(2, first.Records.Count);
        Assert.Equal(PlaceSample.ChangesetId, first.Records[0].Id);
        Assert.Equal("Spring campaign", PlaceSample.Cell(first, 0, "title").Text);
        Assert.Equal(("open", Tone.Plain), (PlaceSample.Cell(first, 0, "state").Text, PlaceSample.Cell(first, 0, "state").Tone));
        Assert.Equal("named", PlaceSample.Cell(first, 0, "kind").Text);
        Assert.Equal("Ada", PlaceSample.Cell(first, 0, "owner").Text);
        Assert.Equal("main, docs", PlaceSample.Cell(first, 0, "sites").Text);
        Assert.Equal("2027-03-08 07:00", PlaceSample.Cell(first, 0, "publishAt").Text);
        Assert.Equal(PlaceSample.Ticks("2027-03-08T07:00:00Z"), PlaceSample.Cell(first, 0, "publishAt").Number);
        Assert.Equal("3", PlaceSample.Cell(first, 0, "version").Text);
        Assert.Equal("Claude's changes for Grace", PlaceSample.Cell(first, 1, "title").Text);
        Assert.Equal(Tone.Good, PlaceSample.Cell(first, 1, "state").Tone);
        Assert.Equal("cursor-1", first.Next);
        Assert.Null(first.About);
        var listRequest = handler.Requests.First(r => r.PathAndQuery.StartsWith("/api/authoring/v1/changesets?", StringComparison.Ordinal));
        Assert.DoesNotContain("finished=", listRequest.PathAndQuery, StringComparison.Ordinal);
        Assert.DoesNotContain("after=", listRequest.PathAndQuery, StringComparison.Ordinal);
        Assert.Contains("limit=100", listRequest.PathAndQuery, StringComparison.Ordinal);

        var second = await workspace.ListAsync("changesets", first.Next, CancellationToken.None);
        Assert.Single(second.Records);
        Assert.Equal("frozen", PlaceSample.Cell(second, 0, "state").Text);
        Assert.Equal(Tone.Plain, PlaceSample.Cell(second, 0, "state").Tone);
        Assert.Equal("Deployer", PlaceSample.Cell(second, 0, "owner").Text);
        Assert.Null(second.Next);
        Assert.Contains(handler.Requests, r => r.PathAndQuery.Contains("after=cursor-1", StringComparison.Ordinal));
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task ChangesetDetailHasFactsEntriesTargetsAndAPagedDiff()
    {
        var changeset = $$"""
            {
              "id": "{{PlaceSample.ChangesetId}}",
              "title": "Spring campaign",
              "description": "Landing page and articles",
              "kind": "named",
              "state": "open",
              "owner": { "kind": "user", "id": "u1", "client": "aronia-cli", "name": "Ada" },
              "publishAt": "2027-03-08T07:00:00Z",
              "version": 4,
              "contentHash": "sha256:abc",
              "createdAt": "2026-01-01T10:00:00Z",
              "updatedAt": "2026-01-02T10:00:00Z",
              "publishedAt": null,
              "failure": null,
              "entries": [
                {
                  "id": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "The title",
                  "created": false,
                  "parts": [
                    {
                      "locale": "en",
                      "revision": 2,
                      "changedFields": ["heading", "summary"],
                      "conflicts": [{ "field": "heading", "theirs": "A", "mine": "B" }]
                    }
                  ],
                  "changes": []
                }
              ],
              "conflicts": 2,
              "review": {
                "requested": { "by": { "kind": "user", "id": "u2", "client": "aronia-cli", "name": "Grace" }, "at": "2026-01-03T10:00:00Z", "contentHash": "sha256:abc", "comment": "Please review" },
                "approvals": [],
                "rejected": null,
                "approved": false,
                "approvalStale": true,
                "approvalPath": "/admin/changesets/{{PlaceSample.ChangesetId}}"
              },
              "sites": ["main"]
            }
            """;
        var diffPage1 = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "contentHash": "sha256:abc",
              "entries": [
                {
                  "entry": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "The title",
                  "created": false,
                  "parts": [
                    {
                      "locale": "en",
                      "changes": [{ "path": "heading", "before": "Old", "after": "New", "component": null }],
                      "conflicts": [{ "field": "heading", "theirs": "Now", "mine": "New" }]
                    }
                  ],
                  "changes": [{ "kind": "move", "locale": null }]
                }
              ],
              "total": 3,
              "next": "diff-2",
              "state": "open",
              "review": { "requested": null, "approvals": [], "rejected": null, "approved": false, "approvalStale": false, "approvalPath": "/x" }
            }
            """;
        var diffPage2 = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "contentHash": "sha256:abc",
              "entries": [
                {
                  "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f99",
                  "type": "article",
                  "title": "Second entry",
                  "created": true,
                  "parts": [
                    {
                      "locale": null,
                      "changes": [{ "path": "heading", "before": null, "after": "Fresh", "component": null }],
                      "conflicts": []
                    }
                  ],
                  "changes": []
                }
              ],
              "total": 3,
              "next": null,
              "state": "open",
              "review": { "requested": null, "approvals": [], "rejected": null, "approved": false, "approvalStale": false, "approvalPath": "/x" }
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(changeset);
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/diff")
            {
                return Reply.Json(UrlQuery.Value(request.RequestUri, "cursor") is null ? diffPage1 : diffPage2);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        Assert.Equal(PlaceSample.ChangesetId, detail.Id);
        Assert.Equal("Spring campaign", detail.Title);
        Assert.Equal(("open", Tone.Plain), (detail.State?.Text, detail.State?.Tone));
        Assert.Equal("Ada", PlaceSample.Fact(detail, "Owner").Value.Text);
        Assert.Equal("main", PlaceSample.Fact(detail, "Sites").Value.Text);
        Assert.Equal("2027-03-08 07:00", PlaceSample.Fact(detail, "Schedule").Value.Text);
        Assert.Equal(PlaceSample.Ticks("2027-03-08T07:00:00Z"), PlaceSample.Fact(detail, "Schedule").Value.Number);
        Assert.Equal(PlaceSample.Ticks("2026-01-02T10:00:00Z"), PlaceSample.Fact(detail, "Updated").Value.Number);
        Assert.Equal(("approval stale", Tone.Attention), (PlaceSample.Fact(detail, "Review").Value.Text, PlaceSample.Fact(detail, "Review").Value.Tone));
        Assert.Equal("sha256:abc", PlaceSample.Fact(detail, "Content hash").Value.Text);
        Assert.Equal(("2", Tone.Attention), (PlaceSample.Fact(detail, "Conflicts").Value.Text, PlaceSample.Fact(detail, "Conflicts").Value.Tone));
        Assert.DoesNotContain(detail.Facts, f => f.Label == "State");
        Assert.Equal(["diff", "entries"], detail.Sections.Select(s => s.Key));
        Assert.Contains("\n  \"id\"", detail.Json, StringComparison.Ordinal);

        var entries = PlaceSample.Section<RecordsSection>(detail, "entries");
        Assert.Single(entries.Records);
        Assert.Equal(PlaceSample.EntryId, entries.Records[0].Id);
        var entryTitle = PlaceSample.Cell(entries, 0, "title");
        Assert.Equal("The title", entryTitle.Text);
        var entryTarget = Assert.IsType<EntryTarget>(entryTitle.Target);
        Assert.Equal(new EntryRef(Guid.Parse(PlaceSample.EntryId), "article", "The title"), entryTarget.Entry);
        Assert.Equal(PlaceSample.ChangesetId, entryTarget.Changeset);
        Assert.Equal("[en] heading, summary", PlaceSample.Cell(entries, 0, "fields").Text);
        Assert.Equal("1", PlaceSample.Cell(entries, 0, "conflicts").Text);

        var diff = PlaceSample.Section<ChangesSection>(detail, "diff");
        Assert.Equal("diff-2", diff.Next);
        Assert.Equal(3, diff.Total);
        var change = Assert.Single(diff.Changes);
        Assert.Equal("The title", change.Title);
        Assert.Equal(("move", Tone.Plain), (change.Action.Text, change.Action.Tone));
        var target = Assert.IsType<EntryTarget>(change.Target);
        Assert.Equal(new EntryRef(Guid.Parse(PlaceSample.EntryId), "article", "The title"), target.Entry);
        var field = Assert.Single(change.Fields);
        Assert.Equal(new FieldChange("[en] heading", "Old", "New"), field);
        var note = Assert.Single(change.Notes);
        Assert.Equal(Tone.Bad, note.Tone);
        Assert.Contains("conflict on heading", note.Text, StringComparison.Ordinal);
        Assert.Equal(2, handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/changesets/", StringComparison.Ordinal)));

        var more = await workspace.MoreAsync("changesets", PlaceSample.ChangesetId, "diff", diff.Next!, CancellationToken.None);
        var next = Assert.IsType<ChangesSection>(more);
        Assert.Equal("diff", next.Key);
        Assert.Null(next.Next);
        Assert.Equal(3, next.Total);
        var nextChange = Assert.Single(next.Changes);
        Assert.Equal("Second entry", nextChange.Title);
        Assert.Equal(("create", Tone.Good), (nextChange.Action.Text, nextChange.Action.Tone));
        Assert.Equal(new FieldChange("heading", null, "Fresh"), Assert.Single(nextChange.Fields));
        Assert.Contains(handler.Requests, r => r.PathAndQuery.Contains("/diff?", StringComparison.Ordinal) && r.PathAndQuery.Contains("cursor=diff-2", StringComparison.Ordinal));
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task SchemaListHasTypesAboutAndADestructivePlan()
    {
        var schema = """
            {
              "hash": "sha256:code",
              "applied": false,
              "appliedHash": "sha256:applied",
              "revision": 7,
              "manifest": {
                "formatVersion": 1,
                "sites": [],
                "types": [
                  {
                    "key": "article",
                    "name": "Article",
                    "label": "Article",
                    "kind": "page",
                    "titleField": "heading",
                    "description": "A story",
                    "fields": [
                      { "key": "slug", "kind": "slug", "localized": false, "required": true },
                      { "key": "heading", "kind": "text", "localized": true, "required": true, "description": "Heading text" }
                    ]
                  },
                  {
                    "key": "callout",
                    "name": "Callout",
                    "label": "Callout",
                    "kind": "component",
                    "fields": [
                      { "key": "text", "kind": "text", "localized": false, "required": false, "description": "The words" }
                    ]
                  }
                ],
                "enums": [],
                "objects": []
              }
            }
            """;
        var plan = """
            {
              "plan": {
                "fromHash": "sha256:applied",
                "toHash": "sha256:code",
                "steps": [
                  { "kind": "addField", "type": "article", "field": "summary", "description": "Add summary", "consumerSafe": true, "destructive": false, "supported": true },
                  { "kind": "prune", "type": "article", "field": "old", "description": "Remove old values", "consumerSafe": false, "destructive": true, "supported": true }
                ],
                "canApply": false,
                "hasDestructive": true,
                "consumerSafe": false
              },
              "upToDate": false,
              "planHash": "sha256:plan",
              "approved": false,
              "approvalPath": "/admin/schema/plans/sha256%3Aplan"
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/schema/plan")
            {
                return Reply.Json(plan);
            }
            return null;
        }, schema: schema);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var list = await workspace.ListAsync("schema", null, CancellationToken.None);
        Assert.Equal(["type", "label", "kind", "fields", "description"], list.Columns.Select(c => c.Key));
        Assert.Equal(2, list.Records.Count);
        Assert.Equal("article", list.Records[0].Id);
        Assert.Equal("Article", PlaceSample.Cell(list, 0, "label").Text);
        Assert.Equal("page", PlaceSample.Cell(list, 0, "kind").Text);
        Assert.Equal("2", PlaceSample.Cell(list, 0, "fields").Text);
        Assert.Equal("callout", list.Records[1].Id);
        Assert.Equal("A story", PlaceSample.Cell(list, 0, "description").Text);
        Assert.Null(list.Next);

        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal("schema", about.Id);
        Assert.Equal("Hash", about.Facts[0].Label);
        Assert.Equal("sha256:code", PlaceSample.Fact(about, "Hash").Value.Text);
        Assert.Equal("sha256:applied", PlaceSample.Fact(about, "Applied hash").Value.Text);
        Assert.Equal("7", PlaceSample.Fact(about, "Applied revision").Value.Text);
        Assert.Equal(("no", Tone.Attention), (PlaceSample.Fact(about, "Applied").Value.Text, PlaceSample.Fact(about, "Applied").Value.Tone));
        Assert.Equal(("no", Tone.Attention), (PlaceSample.Fact(about, "Matches code").Value.Text, PlaceSample.Fact(about, "Matches code").Value.Tone));
        Assert.Equal(("no", Tone.Attention), (PlaceSample.Fact(about, "Up to date").Value.Text, PlaceSample.Fact(about, "Up to date").Value.Tone));
        Assert.Equal("sha256:plan", PlaceSample.Fact(about, "Plan hash").Value.Text);
        Assert.Equal("2", PlaceSample.Fact(about, "Pending steps").Value.Text);
        Assert.Equal("plan pending", about.State?.Text);
        var pending = PlaceSample.Section<ChangesSection>(about, "plan");
        Assert.Equal(2, pending.Changes.Count);
        Assert.Equal(2, pending.Total);
        Assert.Equal("article.summary", pending.Changes[0].Title);
        Assert.Equal("addField", pending.Changes[0].Action.Text);
        Assert.Equal(new RecordTarget("schema", "article"), pending.Changes[0].Target);
        Assert.Contains(pending.Changes[0].Notes, n => n.Text == "Add summary");
        Assert.Equal("article.old", pending.Changes[1].Title);
        Assert.Equal(new RecordTarget("schema", "article"), pending.Changes[1].Target);
        Assert.Equal(("prune", Tone.Bad), (pending.Changes[1].Action.Text, pending.Changes[1].Action.Tone));
        Assert.Contains(pending.Changes[1].Notes, n => n.Text == "Remove old values");
        Assert.Contains(pending.Changes[1].Notes, n => n.Tone == Tone.Bad && n.Text == "Destructive: it removes stored data or widens who can read it.");
        Assert.Contains(pending.Changes[1].Notes, n => n.Tone == Tone.Attention && n.Text == "Breaking for consumers: front ends built against the previous manifest may stop working.");
        Assert.Contains(handler.Requests, r => r.PathAndQuery == "/api/authoring/v1/schema/plan");
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));

        var detail = await workspace.RecordAsync("schema", "article", CancellationToken.None);
        Assert.Equal("article", detail.Id);
        Assert.Equal("Article", detail.Title);
        Assert.Equal("page", detail.State?.Text);
        Assert.Equal("heading", PlaceSample.Fact(detail, "Title field").Value.Text);
        var fields = PlaceSample.Section<RecordsSection>(detail, "fields");
        Assert.Equal(["field", "kind", "required", "localized", "enum", "description"], fields.Columns.Select(c => c.Key));
        Assert.Equal(2, fields.Records.Count);
        Assert.Equal("slug", PlaceSample.Cell(fields, 0, "field").Text);
        Assert.Equal("true", PlaceSample.Cell(fields, 0, "required").Text);
        Assert.Equal("true", PlaceSample.Cell(fields, 1, "localized").Text);
        Assert.Equal("Heading text", PlaceSample.Cell(fields, 1, "description").Text);
        Assert.Contains("\n  \"key\": \"article\"", detail.Json, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task JobsListAboutRunsAndRunLog()
    {
        var jobs = $$"""
            {
              "items": [
                {
                  "name": "retention.prune",
                  "schedule": "30 3 * * *",
                  "description": "Removes old drafts",
                  "destructive": true,
                  "timeoutSeconds": 300,
                  "nextRunAt": "2027-03-09T03:30:00Z",
                  "lastRun": {
                    "id": "{{PlaceSample.RunId}}",
                    "job": "retention.prune",
                    "trigger": "schedule",
                    "state": "failed",
                    "attempts": 2,
                    "actor": { "kind": "system", "id": "system", "client": null, "origin": null },
                    "createdAt": "2027-03-08T03:30:00Z",
                    "startedAt": "2027-03-08T03:30:01Z",
                    "finishedAt": "2027-03-08T03:30:05Z",
                    "result": null,
                    "error": "boom",
                    "input": null,
                    "key": null,
                    "concurrencyKey": "retention.prune",
                    "notBefore": "2027-03-08T03:30:00Z"
                  },
                  "inputSchema": null,
                  "inputRequired": false
                },
                {
                  "name": "digest.send",
                  "schedule": null,
                  "description": "Sends the digest",
                  "destructive": false,
                  "timeoutSeconds": 60,
                  "nextRunAt": null,
                  "lastRun": null,
                  "inputSchema": null,
                  "inputRequired": true
                }
              ],
              "schedulerOn": false,
              "restored": true
            }
            """;
        var jobDetail = $$"""
            {
              "job": {{System.Text.Json.Nodes.JsonNode.Parse(jobs)!["items"]![0]!.ToJsonString()}},
              "runs": [
                {
                  "id": "{{PlaceSample.RunId}}",
                  "job": "retention.prune",
                  "trigger": "schedule",
                  "state": "failed",
                  "attempts": 2,
                  "actor": { "kind": "system", "id": "system", "client": null, "origin": null },
                  "createdAt": "2027-03-08T03:30:00Z",
                  "startedAt": "2027-03-08T03:30:01Z",
                  "finishedAt": "2027-03-08T03:30:05Z",
                  "result": null,
                  "error": "boom",
                  "input": null,
                  "key": null,
                  "concurrencyKey": "retention.prune",
                  "notBefore": "2027-03-08T03:30:00Z"
                }
              ]
            }
            """;
        var runDetail = $$"""
            {
              "id": "{{PlaceSample.RunId}}",
              "job": "retention.prune",
              "trigger": "manual",
              "state": "failed",
              "attempts": 2,
              "actor": { "kind": "user", "id": "u1", "client": "aronia-cli", "origin": null },
              "createdAt": "2027-03-08T03:30:00Z",
              "startedAt": "2027-03-08T03:30:01Z",
              "finishedAt": "2027-03-08T03:30:05Z",
              "result": { "deleted": 3 },
              "error": "boom",
              "input": { "dry": false },
              "key": null,
              "concurrencyKey": "retention.prune",
              "notBefore": "2027-03-08T03:30:00Z"
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/jobs")
            {
                return Reply.Json(jobs);
            }
            if (path == "/api/authoring/v1/jobs/retention.prune")
            {
                return Reply.Json(jobDetail);
            }
            if (path == $"/api/authoring/v1/jobs/runs/{PlaceSample.RunId}")
            {
                return Reply.Json(runDetail);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var list = await workspace.ListAsync("jobs", null, CancellationToken.None);
        Assert.Equal(["name", "schedule", "nextRunAt", "lastRunAt", "lastState", "destructive", "description"], list.Columns.Select(c => c.Key));
        Assert.Equal(2, list.Records.Count);
        Assert.Equal("retention.prune", list.Records[0].Id);
        Assert.Equal("30 3 * * *", PlaceSample.Cell(list, 0, "schedule").Text);
        Assert.Equal("2027-03-09 03:30", PlaceSample.Cell(list, 0, "nextRunAt").Text);
        Assert.Equal(PlaceSample.Ticks("2027-03-09T03:30:00Z"), PlaceSample.Cell(list, 0, "nextRunAt").Number);
        Assert.Equal(PlaceSample.Ticks("2027-03-08T03:30:05Z"), PlaceSample.Cell(list, 0, "lastRunAt").Number);
        Assert.Equal(("failed", Tone.Bad), (PlaceSample.Cell(list, 0, "lastState").Text, PlaceSample.Cell(list, 0, "lastState").Tone));
        Assert.Equal(("true", Tone.Attention), (PlaceSample.Cell(list, 0, "destructive").Text, PlaceSample.Cell(list, 0, "destructive").Tone));
        Assert.Equal("by hand", PlaceSample.Cell(list, 1, "schedule").Text);
        Assert.Equal("never", PlaceSample.Cell(list, 1, "lastState").Text);
        Assert.Null(list.Next);
        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal(("off", Tone.Plain), (PlaceSample.Fact(about, "Scheduler").Value.Text, PlaceSample.Fact(about, "Scheduler").Value.Tone));
        Assert.Equal(("yes", Tone.Attention), (PlaceSample.Fact(about, "Restored").Value.Text, PlaceSample.Fact(about, "Restored").Value.Tone));

        var detail = await workspace.RecordAsync("jobs", "retention.prune", CancellationToken.None);
        Assert.Equal("retention.prune", detail.Title);
        Assert.Equal(("failed", Tone.Bad), (detail.State?.Text, detail.State?.Tone));
        Assert.Equal("30 3 * * *", PlaceSample.Fact(detail, "Schedule").Value.Text);
        Assert.Equal("yes", PlaceSample.Fact(detail, "Destructive").Value.Text);
        Assert.Equal("no", PlaceSample.Fact(detail, "Input required").Value.Text);
        var runs = PlaceSample.Section<RecordsSection>(detail, "runs");
        Assert.Equal(["run", "state", "trigger", "attempts", "createdAt", "startedAt", "finishedAt", "error"], runs.Columns.Select(c => c.Key));
        Assert.Single(runs.Records);
        Assert.Equal("run:" + PlaceSample.RunId, runs.Records[0].Id);
        var runCell = PlaceSample.Cell(runs, 0, "run");
        Assert.Equal(PlaceSample.RunId, runCell.Text);
        Assert.Equal(new RecordTarget("jobs", "run:" + PlaceSample.RunId), runCell.Target);
        Assert.Equal(("failed", Tone.Bad), (PlaceSample.Cell(runs, 0, "state").Text, PlaceSample.Cell(runs, 0, "state").Tone));
        Assert.Equal("boom", PlaceSample.Cell(runs, 0, "error").Text);

        var run = await workspace.RecordAsync("jobs", "run:" + PlaceSample.RunId, CancellationToken.None);
        Assert.Equal(PlaceSample.RunId, run.Id);
        Assert.Equal("retention.prune", run.Title);
        Assert.Equal(("failed", Tone.Bad), (run.State?.Text, run.State?.Tone));
        Assert.Equal("manual", PlaceSample.Fact(run, "Trigger").Value.Text);
        Assert.Equal("u1", PlaceSample.Fact(run, "Actor").Value.Text);
        Assert.Equal("boom", PlaceSample.Fact(run, "Error").Value.Text);
        var log = PlaceSample.Section<TextSection>(run, "log");
        Assert.Contains("Error: boom", log.Text, StringComparison.Ordinal);
        Assert.Contains("Result:", log.Text, StringComparison.Ordinal);
        Assert.Contains("\"deleted\": 3", log.Text, StringComparison.Ordinal);
        Assert.Contains("Input:", log.Text, StringComparison.Ordinal);
        Assert.Contains("\"dry\": false", log.Text, StringComparison.Ordinal);
        Assert.Contains("\n  \"id\"", run.Json, StringComparison.Ordinal);
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task HandlersListDetailAndFailuresSection()
    {
        var handlers = $$"""
            {
              "items": [
                {
                  "name": "search.mirror",
                  "declared": true,
                  "description": "Mirrors published entries",
                  "events": ["entry.published", "entry.*"],
                  "sites": ["main"],
                  "types": ["article"],
                  "kinds": [],
                  "locales": [],
                  "onFailure": "park",
                  "startAt": null,
                  "maxAttempts": 5,
                  "timeoutSeconds": 30,
                  "runsWhenRestored": false,
                  "includeOwnEvents": false,
                  "cursor": "123.4",
                  "cursorUpdatedAt": "2026-01-02T10:00:00Z",
                  "pending": 12,
                  "oldestPendingAt": "2026-01-01T09:00:00Z",
                  "parked": 1,
                  "retrying": 2,
                  "replaying": 0,
                  "waitingOn": {
                    "handler": "search.mirror",
                    "event": "{{PlaceSample.EntryId}}",
                    "eventType": "entry.published",
                    "state": "retrying",
                    "attempts": 2,
                    "error": "timeout",
                    "firstFailedAt": "2026-01-02T09:00:00Z",
                    "lastFailedAt": "2026-01-02T09:30:00Z",
                    "nextAttemptAt": "2026-01-02T10:30:00Z",
                    "reason": null
                  }
                },
                {
                  "name": "old.handler",
                  "declared": false,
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
                  "parked": 0,
                  "retrying": 0,
                  "replaying": 0,
                  "waitingOn": null
                }
              ],
              "runnerOn": true,
              "restored": false
            }
            """;
        var failures = """
            {
              "items": [
                {
                  "handler": "search.mirror",
                  "event": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f93",
                  "eventType": "entry.published",
                  "state": "parked",
                  "attempts": 3,
                  "error": "boom",
                  "firstFailedAt": "2026-01-02T08:00:00Z",
                  "lastFailedAt": "2026-01-02T09:00:00Z",
                  "nextAttemptAt": null,
                  "reason": null
                },
                {
                  "handler": "search.mirror",
                  "event": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f94",
                  "eventType": "entry.unpublished",
                  "state": "replay",
                  "attempts": 0,
                  "error": "waiting for writeBusy",
                  "firstFailedAt": "2026-01-02T08:30:00Z",
                  "lastFailedAt": "2026-01-02T08:30:00Z",
                  "nextAttemptAt": "2026-01-02T09:30:00Z",
                  "reason": "writeBusy"
                }
              ]
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/handlers")
            {
                return Reply.Json(handlers);
            }
            if (path == "/api/authoring/v1/handlers/failures")
            {
                Assert.Equal("search.mirror", UrlQuery.Value(request.RequestUri, "handler"));
                Assert.Equal("1000", UrlQuery.Value(request.RequestUri, "limit"));
                return Reply.Json(failures);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var list = await workspace.ListAsync("handlers", null, CancellationToken.None);
        Assert.Equal(["name", "state", "events", "pending", "oldestPendingAt", "parked", "retrying", "replaying", "waitingOn", "cursorUpdatedAt"], list.Columns.Select(c => c.Key));
        Assert.Equal(2, list.Records.Count);
        Assert.Equal("retrying", PlaceSample.Cell(list, 0, "state").Text);
        Assert.Equal(Tone.Attention, PlaceSample.Cell(list, 0, "state").Tone);
        Assert.Equal("entry.published, entry.*", PlaceSample.Cell(list, 0, "events").Text);
        Assert.Equal("12", PlaceSample.Cell(list, 0, "pending").Text);
        Assert.Equal("1", PlaceSample.Cell(list, 0, "parked").Text);
        Assert.Equal("2", PlaceSample.Cell(list, 0, "retrying").Text);
        Assert.Contains("entry.published " + PlaceSample.EntryId, PlaceSample.Cell(list, 0, "waitingOn").Text, StringComparison.Ordinal);
        Assert.Contains("failed 2 time(s): timeout", PlaceSample.Cell(list, 0, "waitingOn").Text, StringComparison.Ordinal);
        Assert.Equal(("no longer declared", Tone.Attention), (PlaceSample.Cell(list, 1, "state").Text, PlaceSample.Cell(list, 1, "state").Tone));
        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal("on", PlaceSample.Fact(about, "Runner").Value.Text);
        Assert.Equal("no", PlaceSample.Fact(about, "Restored").Value.Text);
        Assert.Null(list.Next);

        var detail = await workspace.RecordAsync("handlers", "search.mirror", CancellationToken.None);
        Assert.Equal("search.mirror", detail.Id);
        Assert.Equal("search.mirror", detail.Title);
        Assert.Equal(("retrying", Tone.Attention), (detail.State?.Text, detail.State?.Tone));
        Assert.Equal("yes", PlaceSample.Fact(detail, "Declared").Value.Text);
        Assert.Equal("entry.published, entry.*", PlaceSample.Fact(detail, "Events").Value.Text);
        Assert.DoesNotContain(detail.Facts, f => f.Label is "Name" or "State");
        var labels = detail.Facts.Select(f => f.Label).ToList();
        Assert.True(labels.IndexOf("Waiting on") < labels.IndexOf("Pending"));
        Assert.True(labels.IndexOf("Pending") < labels.IndexOf("Oldest pending"));
        Assert.True(labels.IndexOf("Oldest pending") < labels.IndexOf("Parked"));
        Assert.True(labels.IndexOf("Parked") < labels.IndexOf("Retrying"));
        Assert.True(labels.IndexOf("Retrying") < labels.IndexOf("Timeout (s)"));
        Assert.True(labels.IndexOf("Timeout (s)") < labels.IndexOf("Cursor updated"));
        Assert.Equal("12", PlaceSample.Fact(detail, "Pending").Value.Text);
        Assert.Equal("main", PlaceSample.Fact(detail, "Sites").Value.Text);
        Assert.Equal("all", PlaceSample.Fact(detail, "Kinds").Value.Text);
        Assert.Equal("park", PlaceSample.Fact(detail, "On failure").Value.Text);
        Assert.Contains("timeout", PlaceSample.Fact(detail, "Waiting on").Value.Text, StringComparison.Ordinal);
        var section = PlaceSample.Section<RecordsSection>(detail, "failures");
        Assert.Equal(["event", "eventType", "state", "error", "attempts", "reason", "firstFailedAt", "lastFailedAt", "nextAttemptAt"], section.Columns.Select(c => c.Key));
        Assert.Equal(2, section.Records.Count);
        Assert.Equal(("parked", Tone.Attention), (PlaceSample.Cell(section, 0, "state").Text, PlaceSample.Cell(section, 0, "state").Tone));
        Assert.Equal(("boom", Tone.Bad), (PlaceSample.Cell(section, 0, "error").Text, PlaceSample.Cell(section, 0, "error").Tone));
        Assert.Equal("writeBusy", PlaceSample.Cell(section, 1, "reason").Text);
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task WebhooksListDetailDeliveriesAndNoSecretsOrPayloads()
    {
        var webhooks = $$"""
            {
              "items": [
                {
                  "id": "{{PlaceSample.WebhookId}}",
                  "name": "search",
                  "kind": "events",
                  "source": "api",
                  "url": "https://hooks.example.com/aronia",
                  "events": ["entry.published", "entry.unpublished"],
                  "sites": ["main"],
                  "types": ["article"],
                  "locales": ["en"],
                  "headers": ["X-Api-Key"],
                  "enabled": true,
                  "failures": 2,
                  "disabledReason": null,
                  "createdAt": "2026-01-01T10:00:00Z",
                  "updatedAt": "2026-01-02T10:00:00Z"
                },
                {
                  "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f95",
                  "name": "front-end",
                  "kind": "revalidate",
                  "source": "configuration",
                  "url": "https://www.example.com/__aronia/revalidate",
                  "events": [],
                  "sites": [],
                  "types": [],
                  "locales": [],
                  "headers": [],
                  "enabled": false,
                  "failures": 5,
                  "disabledReason": "3 failed attempts in a row",
                  "createdAt": "2026-01-01T10:00:00Z",
                  "updatedAt": "2026-01-02T10:00:00Z"
                }
              ]
            }
            """;
        var webhook = $$"""
            {
              "id": "{{PlaceSample.WebhookId}}",
              "name": "search",
              "kind": "events",
              "source": "api",
              "url": "https://hooks.example.com/aronia",
              "events": ["entry.published", "entry.unpublished"],
              "sites": ["main"],
              "types": ["article"],
              "locales": ["en"],
              "headers": ["X-Api-Key"],
              "enabled": true,
              "failures": 2,
              "disabledReason": null,
              "createdAt": "2026-01-01T10:00:00Z",
              "updatedAt": "2026-01-02T10:00:00Z",
              "include": "document",
              "where": null,
              "select": "title",
              "visibility": "public",
              "reader": { "kind": "user", "id": "u1", "client": "aronia-cli", "origin": null },
              "documentWarning": null,
              "documentWarningAt": null,
              "failingSince": "2026-01-02T09:00:00Z",
              "secret": "whsec_never_show_this"
            }
            """;
        var deliveries = $$"""
            {
              "items": [
                {
                  "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f96",
                  "webhook": "{{PlaceSample.WebhookId}}",
                  "messageId": "msg_1",
                  "eventId": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f97",
                  "type": "entry.published",
                  "state": "dead",
                  "attempts": 3,
                  "lastStatus": 500,
                  "lastResponse": "oops",
                  "lastError": "HTTP 500",
                  "createdAt": "2026-01-02T10:00:00Z",
                  "nextAttemptAt": "2026-01-02T10:05:00Z",
                  "deliveredAt": null,
                  "payload": { "private": "never ask for this" }
                },
                {
                  "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f98",
                  "webhook": "{{PlaceSample.WebhookId}}",
                  "messageId": "msg_2",
                  "eventId": null,
                  "type": "entry.unpublished",
                  "state": "paused-by-a-newer-host",
                  "attempts": 0,
                  "lastStatus": null,
                  "lastResponse": null,
                  "lastError": null,
                  "createdAt": "2026-01-02T10:01:00Z",
                  "nextAttemptAt": "2026-01-02T10:06:00Z",
                  "deliveredAt": null,
                  "payload": null
                }
              ]
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/webhooks")
            {
                return Reply.Json(webhooks);
            }
            if (path == $"/api/authoring/v1/webhooks/{PlaceSample.WebhookId}")
            {
                return Reply.Json(webhook);
            }
            if (path == $"/api/authoring/v1/webhooks/{PlaceSample.WebhookId}/deliveries")
            {
                Assert.Null(UrlQuery.Value(request.RequestUri, "payloads"));
                return Reply.Json(deliveries);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var list = await workspace.ListAsync("webhooks", null, CancellationToken.None);
        Assert.Equal(["name", "kind", "source", "url", "state", "failures", "events", "sites", "types", "locales", "disabledReason", "updatedAt", "id"],
            list.Columns.Select(c => c.Key));
        Assert.Equal(2, list.Records.Count);
        Assert.Equal(PlaceSample.WebhookId, list.Records[0].Id);
        Assert.Equal("search", PlaceSample.Cell(list, 0, "name").Text);
        Assert.Equal(("enabled", Tone.Good), (PlaceSample.Cell(list, 0, "state").Text, PlaceSample.Cell(list, 0, "state").Tone));
        Assert.Equal("entry.published, entry.unpublished", PlaceSample.Cell(list, 0, "events").Text);
        Assert.Equal(("disabled", Tone.Attention), (PlaceSample.Cell(list, 1, "state").Text, PlaceSample.Cell(list, 1, "state").Tone));
        Assert.Equal("3 failed attempts in a row", PlaceSample.Cell(list, 1, "disabledReason").Text);

        var detail = await workspace.RecordAsync("webhooks", PlaceSample.WebhookId, CancellationToken.None);
        Assert.Equal(PlaceSample.WebhookId, detail.Id);
        Assert.Equal("search", detail.Title);
        Assert.Equal(("enabled", Tone.Good), (detail.State?.Text, detail.State?.Tone));
        Assert.Equal("https://hooks.example.com/aronia", PlaceSample.Fact(detail, "URL").Value.Text);
        Assert.DoesNotContain(detail.Facts, f => f.Label is "Name" or "Enabled");
        Assert.Equal("X-Api-Key", PlaceSample.Fact(detail, "Headers").Value.Text);
        Assert.Equal("u1", PlaceSample.Fact(detail, "Reader").Value.Text);
        Assert.Equal("2", PlaceSample.Fact(detail, "Failures").Value.Text);
        Assert.DoesNotContain("whsec_never_show_this", detail.Json, StringComparison.Ordinal);
        Assert.DoesNotContain("never ask for this", detail.Json, StringComparison.Ordinal);
        Assert.Contains("\n  \"id\"", detail.Json, StringComparison.Ordinal);
        var deliveriesSection = PlaceSample.Section<RecordsSection>(detail, "deliveries");
        Assert.Equal(["id", "type", "state", "attempts", "lastStatus", "lastResponse", "lastError", "createdAt", "nextAttemptAt", "deliveredAt", "messageId", "eventId"],
            deliveriesSection.Columns.Select(c => c.Key));
        Assert.Equal(2, deliveriesSection.Records.Count);
        Assert.Equal(("dead", Tone.Bad), (PlaceSample.Cell(deliveriesSection, 0, "state").Text, PlaceSample.Cell(deliveriesSection, 0, "state").Tone));
        Assert.Equal(("HTTP 500", Tone.Bad), (PlaceSample.Cell(deliveriesSection, 0, "lastError").Text, PlaceSample.Cell(deliveriesSection, 0, "lastError").Tone));
        Assert.Equal(("paused-by-a-newer-host", Tone.Plain), (PlaceSample.Cell(deliveriesSection, 1, "state").Text, PlaceSample.Cell(deliveriesSection, 1, "state").Tone));
        Assert.Equal(2, handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/webhooks/", StringComparison.Ordinal)));
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task RedirectsListHasRowsTargetsAndPagesWithCursor()
    {
        var page1 = $$"""
            {
              "site": "main",
              "changeset": null,
              "items": [
                {
                  "origin": "manual",
                  "from": "/campaign",
                  "locale": "en",
                  "status": 302,
                  "to": { "entry": "{{PlaceSample.EntryId}}", "type": "page", "title": "Story", "url": "/news/story", "live": true },
                  "entry": {
                    "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f99",
                    "type": "redirect",
                    "locale": "en",
                    "title": "Campaign",
                    "status": "published",
                    "site": "main",
                    "url": "/campaign",
                    "locales": ["en"],
                    "parent": null,
                    "updatedAt": "2026-01-02T10:00:00Z"
                  },
                  "movedAt": null,
                  "expiresAt": null
                },
                {
                  "origin": "moved",
                  "from": "/news",
                  "locale": "en",
                  "status": 301,
                  "to": { "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f9a", "type": "page", "title": "News", "url": "/updates", "live": true },
                  "entry": null,
                  "movedAt": "2026-01-01T10:00:00Z",
                  "expiresAt": "2029-01-01T10:00:00Z"
                },
                {
                  "origin": "manual",
                  "from": "/closed",
                  "locale": null,
                  "status": 410,
                  "to": null,
                  "entry": {
                    "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f9b",
                    "type": "redirect",
                    "locale": null,
                    "title": "Closed",
                    "status": "deleted",
                    "site": "main",
                    "url": "/closed",
                    "locales": [],
                    "parent": null,
                    "updatedAt": "2026-01-02T10:00:00Z"
                  },
                  "movedAt": null,
                  "expiresAt": null
                }
              ],
              "next": "cursor-2"
            }
            """;
        var page2 = """
            {
              "site": "main",
              "changeset": null,
              "items": [
                {
                  "origin": "manual",
                  "from": "/shop/*",
                  "locale": "en",
                  "status": 301,
                  "to": { "entry": null, "type": null, "title": null, "url": "https://shop.example.org/", "live": null },
                  "entry": null,
                  "movedAt": null,
                  "expiresAt": null
                }
              ],
              "next": null
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/redirects")
            {
                return Reply.Json(UrlQuery.Value(request.RequestUri, "cursor") is null ? page1 : page2);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var list = await workspace.ListAsync("redirects", null, CancellationToken.None);
        Assert.Equal(["from", "to", "url", "status", "origin", "entryStatus", "entry", "locale", "expiresAt", "movedAt"], list.Columns.Select(c => c.Key));
        Assert.Equal(3, list.Records.Count);
        Assert.Null(list.Records[0].Id);
        Assert.Equal("/campaign", PlaceSample.Cell(list, 0, "from").Text);
        var to = PlaceSample.Cell(list, 0, "to");
        Assert.Equal("Story", to.Text);
        var target = Assert.IsType<EntryTarget>(to.Target);
        Assert.Equal(new EntryRef(Guid.Parse(PlaceSample.EntryId), "page", "Story"), target.Entry);
        Assert.Equal("en", target.Locale);
        Assert.Equal("/news/story", PlaceSample.Cell(list, 0, "url").Text);
        Assert.Equal(("302", 302d), (PlaceSample.Cell(list, 0, "status").Text, PlaceSample.Cell(list, 0, "status").Number));
        Assert.Equal("manual", PlaceSample.Cell(list, 0, "origin").Text);
        Assert.Equal(("published", Tone.Good), (PlaceSample.Cell(list, 0, "entryStatus").Text, PlaceSample.Cell(list, 0, "entryStatus").Tone));
        Assert.Equal("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f99", PlaceSample.Cell(list, 0, "entry").Text);

        Assert.Equal("News", PlaceSample.Cell(list, 1, "to").Text);
        Assert.IsType<EntryTarget>(PlaceSample.Cell(list, 1, "to").Target);
        Assert.Equal(("moved", Tone.Quiet), (PlaceSample.Cell(list, 1, "entryStatus").Text, PlaceSample.Cell(list, 1, "entryStatus").Tone));
        Assert.Equal("2029-01-01 10:00", PlaceSample.Cell(list, 1, "expiresAt").Text);
        Assert.Equal(PlaceSample.Ticks("2029-01-01T10:00:00Z"), PlaceSample.Cell(list, 1, "expiresAt").Number);

        var gone = PlaceSample.Cell(list, 2, "to");
        Assert.Equal("gone (410), no target", gone.Text);
        Assert.Null(gone.Target);
        Assert.Equal(Tone.Quiet, gone.Tone);
        Assert.Equal(("deleted", Tone.Bad), (PlaceSample.Cell(list, 2, "entryStatus").Text, PlaceSample.Cell(list, 2, "entryStatus").Tone));
        Assert.Equal("cursor-2", list.Next);
        var firstRequest = handler.Requests.First(r => r.PathAndQuery.StartsWith("/api/authoring/v1/redirects", StringComparison.Ordinal));
        Assert.Contains("limit=100", firstRequest.PathAndQuery, StringComparison.Ordinal);
        Assert.DoesNotContain("cursor=", firstRequest.PathAndQuery, StringComparison.Ordinal);

        var second = await workspace.ListAsync("redirects", list.Next, CancellationToken.None);
        Assert.Single(second.Records);
        Assert.Null(second.Next);
        Assert.Equal("https://shop.example.org/", PlaceSample.Cell(second, 0, "to").Text);
        Assert.Null(PlaceSample.Cell(second, 0, "to").Target);
        Assert.Equal("https://shop.example.org/", PlaceSample.Cell(second, 0, "url").Text);
        Assert.Contains(handler.Requests, r => r.PathAndQuery.Contains("cursor=cursor-2", StringComparison.Ordinal));
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task RedirectsOfSeveralSitesFollowEachOther()
    {
        var handler = PlaceSample.Host(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/api/authoring/v1/sites")
            {
                return Reply.Json("""{"items":[{"id":"main","label":"Example","locales":["en"]},{"id":"empty","locales":["en"]},{"id":"docs","label":"Docs","locales":["en"]}]}""");
            }
            if (uri.AbsolutePath != "/api/authoring/v1/redirects")
            {
                return null;
            }
            return Reply.Json((UrlQuery.Value(uri, "site"), UrlQuery.Value(uri, "cursor")) switch
            {
                ("main", null) => """{"items":[{"from":"/a","origin":"manual"}],"next":"more of main"}""",
                ("main", "more of main") => """{"items":[{"from":"/b","origin":"manual"}]}""",
                ("empty", null) => """{"items":[]}""",
                ("docs", null) => """{"items":[{"from":"/c","origin":"manual"}]}""",
                var other => throw new InvalidOperationException(other.ToString()),
            });
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var rows = new List<string>();
        string? next = null;
        do
        {
            var page = await workspace.ListAsync("redirects", next, CancellationToken.None);
            Assert.Equal(["from", "site"], page.Columns.Take(2).Select(c => c.Key));
            Assert.All(page.Records, r => Assert.Equal(page.Columns.Count, r.Cells.Count));
            rows.AddRange(page.Records.Select((_, i) => PlaceSample.Cell(page, i, "site").Text + PlaceSample.Cell(page, i, "from").Text));
            next = page.Next;
        }
        while (next is not null);

        Assert.Equal(["Example/a", "Example/b", "Docs/c"], rows);
    }

    [Fact(Timeout = 20000)]
    public async Task MissingOptionalPropertiesAndUnknownStatesAreNotErrors()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/changesets")
            {
                return Reply.Json("""{"items":[{"id":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","title":"T","state":"frozen"}]}""");
            }
            if (path == "/api/authoring/v1/jobs")
            {
                return Reply.Json("""{"items":[{"name":"minimal","lastRun":{"state":"paused"}}]}""");
            }
            if (path == "/api/authoring/v1/handlers")
            {
                return Reply.Json("""{"items":[{"name":"minimal","waitingOn":{"eventType":"entry.created","state":"held"}}]}""");
            }
            if (path == "/api/authoring/v1/handlers/failures")
            {
                return Reply.Json("""{"items":[{"state":"odd"}]}""");
            }
            if (path == "/api/authoring/v1/webhooks")
            {
                return Reply.Json("""{"items":[{"id":"w1","name":"hook"}]}""");
            }
            if (path == "/api/authoring/v1/webhooks/w1")
            {
                return Reply.Json("""{"id":"w1","name":"hook","headers":{"Authorization":"Bearer hidden"}}""");
            }
            if (path == "/api/authoring/v1/webhooks/w1/deliveries")
            {
                return Reply.Json("""{"items":[{"state":"odd"}]}""");
            }
            if (path == "/api/authoring/v1/redirects")
            {
                return Reply.Json("""{"items":[{"origin":"manual","from":"/a","entry":{"status":"archived"}}]}""");
            }
            if (path == "/api/authoring/v1/schema/plan")
            {
                return Reply.Json("{}");
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json("""{"hash":"h","applied":true,"appliedHash":"h","manifest":{"types":[{"key":"article","kind":"page"}]}}""");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var changesets = await workspace.ListAsync("changesets", null, CancellationToken.None);
        Assert.Equal("frozen", PlaceSample.Cell(changesets, 0, "state").Text);
        Assert.Equal(Tone.Plain, PlaceSample.Cell(changesets, 0, "state").Tone);
        Assert.Null(changesets.Next);

        var jobs = await workspace.ListAsync("jobs", null, CancellationToken.None);
        Assert.Equal("by hand", PlaceSample.Cell(jobs, 0, "schedule").Text);
        Assert.Equal("paused", PlaceSample.Cell(jobs, 0, "lastState").Text);
        Assert.Equal(Tone.Plain, PlaceSample.Cell(jobs, 0, "lastState").Tone);
        Assert.DoesNotContain(Assert.IsType<RecordDetail>(jobs.About).Facts, f => f.Label == "Scheduler");

        var handlers = await workspace.ListAsync("handlers", null, CancellationToken.None);
        Assert.Equal("held", PlaceSample.Cell(handlers, 0, "state").Text);
        Assert.Equal(Tone.Plain, PlaceSample.Cell(handlers, 0, "state").Tone);
        var handlerDetail = await workspace.RecordAsync("handlers", "minimal", CancellationToken.None);
        var failures = PlaceSample.Section<RecordsSection>(handlerDetail, "failures");
        Assert.Equal("odd", PlaceSample.Cell(failures, 0, "state").Text);
        Assert.Equal(Tone.Plain, PlaceSample.Cell(failures, 0, "state").Tone);

        var webhooks = await workspace.ListAsync("webhooks", null, CancellationToken.None);
        Assert.Equal("disabled", PlaceSample.Cell(webhooks, 0, "state").Text);
        var webhookDetail = await workspace.RecordAsync("webhooks", "w1", CancellationToken.None);
        Assert.Equal("Authorization", PlaceSample.Fact(webhookDetail, "Headers").Value.Text);
        Assert.DoesNotContain("Bearer hidden", webhookDetail.Json, StringComparison.Ordinal);
        var deliveries = PlaceSample.Section<RecordsSection>(webhookDetail, "deliveries");
        Assert.Equal("odd", PlaceSample.Cell(deliveries, 0, "state").Text);
        Assert.Equal(Tone.Plain, PlaceSample.Cell(deliveries, 0, "state").Tone);

        var redirects = await workspace.ListAsync("redirects", null, CancellationToken.None);
        Assert.Equal("archived", PlaceSample.Cell(redirects, 0, "entryStatus").Text);
        Assert.Equal(Tone.Plain, PlaceSample.Cell(redirects, 0, "entryStatus").Tone);
        Assert.Equal("gone (410), no target", PlaceSample.Cell(redirects, 0, "to").Text);

        var schema = await workspace.ListAsync("schema", null, CancellationToken.None);
        var schemaAbout = Assert.IsType<RecordDetail>(schema.About);
        Assert.Equal("applied", schemaAbout.State?.Text);
        Assert.DoesNotContain(schemaAbout.Facts, f => f.Label == "Up to date");
    }

    [Fact(Timeout = 20000)]
    public async Task NonPagedListingsReportNoNextPage()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path switch
            {
                "/api/authoring/v1/schema/plan" => Reply.Json("""{"plan":{"steps":[]},"upToDate":true}"""),
                "/api/authoring/v1/jobs" => Reply.Json("""{"items":[],"schedulerOn":true,"restored":false}"""),
                "/api/authoring/v1/handlers" => Reply.Json("""{"items":[],"runnerOn":false,"restored":false}"""),
                "/api/authoring/v1/webhooks" => Reply.Json("""{"items":[]}"""),
                _ => null,
            };
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        Assert.Null((await workspace.ListAsync("schema", null, CancellationToken.None)).Next);
        Assert.Null((await workspace.ListAsync("jobs", null, CancellationToken.None)).Next);
        Assert.Null((await workspace.ListAsync("handlers", null, CancellationToken.None)).Next);
        Assert.Null((await workspace.ListAsync("webhooks", null, CancellationToken.None)).Next);
    }

    [Fact(Timeout = 20000)]
    public async Task PublishedChangesetKeepsItsEntriesFromGetWhileDiffIsEmpty()
    {
        var changeset = $$"""
            {
              "id": "{{PlaceSample.ChangesetId}}",
              "title": "Already published",
              "kind": "named",
              "state": "published",
              "owner": { "kind": "user", "id": "u1", "client": "aronia-cli", "name": "Ada" },
              "publishAt": null,
              "version": 5,
              "contentHash": "sha256:p",
              "createdAt": "2026-01-01T10:00:00Z",
              "updatedAt": "2026-01-02T10:00:00Z",
              "publishedAt": "2026-01-02T10:00:00Z",
              "failure": null,
              "entries": [
                {
                  "id": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "The title",
                  "created": false,
                  "parts": [],
                  "changes": []
                }
              ],
              "conflicts": 0,
              "review": { "requested": null, "approvals": [], "rejected": null, "approved": false, "approvalStale": false, "approvalPath": "/x" },
              "sites": ["main"]
            }
            """;
        var compare = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "state": "published",
              "entries": [],
              "total": 0,
              "next": null,
              "publishedAt": "2026-01-02T10:00:00Z",
              "publishedBy": null,
              "visibility": "current"
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(changeset);
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/compare")
            {
                return Reply.Json(compare);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        Assert.Equal(("published", Tone.Good), (detail.State?.Text, detail.State?.Tone));
        Assert.Single(PlaceSample.Section<RecordsSection>(detail, "entries").Records);
        var diffSection = PlaceSample.Section<ChangesSection>(detail, "diff");
        Assert.Empty(diffSection.Changes);
        Assert.Equal(0, diffSection.Total);
        Assert.Null(diffSection.Next);
        Assert.Equal("No changes.", diffSection.Note);
        Assert.Contains(handler.Requests, r => r.PathAndQuery.Contains("/compare?", StringComparison.Ordinal) && r.PathAndQuery.Contains("limit=10", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.Contains("/diff", StringComparison.Ordinal));
    }

    [Fact(Timeout = 20000)]
    public async Task UnknownSchemaPlanStepIsShownAsItsOwnWord()
    {
        var schema = """{"hash":"h","applied":true,"appliedHash":"h","manifest":{"types":[{"key":"article","kind":"page","fields":[]}]}}""";
        var plan = """
            {
              "plan": { "steps": [{ "kind": "futureStep", "type": "article", "description": "From a newer host", "consumerSafe": true, "destructive": false, "supported": true }] },
              "upToDate": false
            }
            """;
        var handler = PlaceSample.Host(request =>
            request.RequestUri!.AbsolutePath == "/api/authoring/v1/schema/plan" ? Reply.Json(plan) : null, schema: schema);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var list = await workspace.ListAsync("schema", null, CancellationToken.None);
        var about = Assert.IsType<RecordDetail>(list.About);
        var pending = PlaceSample.Section<ChangesSection>(about, "plan");
        Assert.Equal("futureStep", Assert.Single(pending.Changes).Action.Text);
        Assert.Equal(Tone.Plain, pending.Changes[0].Action.Tone);
    }

    [Fact(Timeout = 20000)]
    public async Task RefusedRedirectsListKeepsTheHostsWords()
    {
        var handler = PlaceSample.Host(request =>
            request.RequestUri!.AbsolutePath == "/api/authoring/v1/redirects"
                ? PlaceSample.Refused("missingPermission", "Cannot read redirects", "Ask the owner")
                : null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.ListAsync("redirects", null, CancellationToken.None));
        Assert.Equal(Failure.Refused, error.Failure);
        Assert.Equal("Cannot read redirects", error.Message);
        Assert.Equal("Ask the owner", error.Hint);
    }

    [Fact(Timeout = 20000)]
    public async Task ChangesetSitesUseTheSiteLabelWhenTheHostGivesIt()
    {
        var sites = """{"items":[{"id":"main","label":"Main site","locales":["en"],"defaultLocale":"en","urlStrategy":"path","origin":null,"aliases":[],"indexable":true,"origins":{},"localeAliases":{}}]}""";
        var handler = PlaceSample.Host(request =>
            request.RequestUri!.AbsolutePath == "/api/authoring/v1/changesets"
                ? Reply.Json("""{"items":[{"id":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","title":"T","state":"open","sites":["main","other"]}],"next":null}""")
                : null, sites: sites);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var list = await workspace.ListAsync("changesets", null, CancellationToken.None);
        Assert.Equal("Main site, other", PlaceSample.Cell(list, 0, "sites").Text);
    }
}
