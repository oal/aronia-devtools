#pragma warning disable xUnit1051
using System.Text;
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class ListingShapeTests
{
    private static string JsonString(string value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStringValue(value);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string OpenChangeset(string entries = "[]", string state = "open") => $$"""
        {
          "id": "{{PlaceSample.ChangesetId}}",
          "title": "Draft",
          "kind": "named",
          "state": "{{state}}",
          "owner": { "kind": "user", "id": "u1", "client": "aronia-cli", "name": "Ada" },
          "version": 2,
          "contentHash": "sha256:h",
          "createdAt": "2026-01-01T10:00:00Z",
          "updatedAt": "2026-01-02T10:00:00Z",
          "publishedAt": null,
          "entries": {{entries}},
          "conflicts": 0,
          "review": {}
        }
        """;

    [Fact(Timeout = 20000)]
    public async Task AFailedLaterChangesetDiffPageThrows()
    {
        var page1 = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "contentHash": "sha256:h",
              "entries": [
                {
                  "entry": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "The title",
                  "created": false,
                  "parts": [{ "locale": "en", "changes": [{ "path": "heading", "before": "A", "after": "B" }], "conflicts": [] }],
                  "changes": []
                }
              ],
              "total": 2,
              "next": "diff-2"
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(OpenChangeset());
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/diff")
            {
                return UrlQuery.Value(request.RequestUri, "cursor") is null
                    ? Reply.Json(page1)
                    : PlaceSample.Refused("missingPermission", "The later page could not be read", "Try again later");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        var diff = PlaceSample.Section<ChangesSection>(detail, "diff");
        Assert.Equal("diff-2", diff.Next);
        Assert.Null(diff.Note);

        var error = await Assert.ThrowsAsync<DevToolsException>(() =>
            workspace.MoreAsync("changesets", PlaceSample.ChangesetId, "diff", diff.Next!, CancellationToken.None));
        Assert.Equal(Failure.Refused, error.Failure);
        Assert.Equal("The later page could not be read", error.Message);
    }

    [Fact(Timeout = 20000)]
    public async Task AFailedLaterPublishedComparePageThrows()
    {
        var version = "0195f3c4-7d8e-7f90-8a1b-2c3d4e5f7a01";
        var compare = $$"""
            {
              "changeset": "{{PlaceSample.ChangesetId}}",
              "state": "published",
              "entries": [
                {
                  "entry": "{{PlaceSample.EntryId}}",
                  "type": "article",
                  "title": "The title",
                  "kind": "changed",
                  "parts": [{ "locale": "en", "before": null, "after": "{{version}}", "current": "{{version}}" }],
                  "pages": [],
                  "changedAgain": null,
                  "beforeMissing": false
                }
              ],
              "total": 2,
              "next": "compare-2"
            }
            """;
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(OpenChangeset(state: "published"));
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/compare")
            {
                return UrlQuery.Value(request.RequestUri, "cursor") is null
                    ? Reply.Json(compare)
                    : PlaceSample.Refused("missingPermission", "The later page could not be read", "Try again later");
            }
            if (path == $"/api/authoring/v1/entries/{PlaceSample.EntryId}/versions/{version}")
            {
                return Reply.Json(PlaceSample.Version(PlaceSample.EntryId, version, """{"heading":"Fresh"}"""));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        var diff = PlaceSample.Section<ChangesSection>(detail, "diff");
        Assert.Equal("compare:compare-2", diff.Next);

        var error = await Assert.ThrowsAsync<DevToolsException>(() =>
            workspace.MoreAsync("changesets", PlaceSample.ChangesetId, "diff", diff.Next!, CancellationToken.None));
        Assert.Equal(Failure.Refused, error.Failure);
        Assert.Equal("The later page could not be read", error.Message);
    }

    [Fact(Timeout = 20000)]
    public async Task SchemaPlanKeepsDescriptionsAffectedCountsAndTypeTargets()
    {
        var schema = """{"hash":"h","applied":false,"appliedHash":"h","manifest":{"types":[{"key":"article","kind":"page","fields":[]}]}}""";
        var plan = """
            {
              "plan": {
                "steps": [
                  { "kind": "addField", "type": "article", "field": "summary", "description": "Adds the summary field", "consumerSafe": true, "destructive": false, "supported": true, "affectedCount": 12 },
                  { "kind": "prune", "type": "article", "field": "old", "description": "Removes values of old", "consumerSafe": false, "destructive": true, "supported": true, "affectedCount": 1234 },
                  { "kind": "unsupported", "type": "article", "field": "weird", "description": "A step the code can't plan", "consumerSafe": false, "destructive": false, "supported": false },
                  { "kind": "addSite", "site": "docs", "description": "Adds the docs site", "consumerSafe": true, "destructive": false, "supported": true }
                ]
              },
              "upToDate": false
            }
            """;
        var handler = PlaceSample.Host(request =>
            request.RequestUri!.AbsolutePath == "/api/authoring/v1/schema/plan" ? Reply.Json(plan) : null, schema: schema);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var list = await workspace.ListAsync("schema", null, CancellationToken.None);
        var about = Assert.IsType<RecordDetail>(list.About);
        var section = PlaceSample.Section<ChangesSection>(about, "plan");
        Assert.Equal(4, section.Changes.Count);
        Assert.Equal(new RecordTarget("schema", "article"), section.Changes[0].Target);
        Assert.Contains(section.Changes[0].Notes, n => n.Text == "Adds the summary field");
        Assert.Contains(section.Changes[0].Notes, n => n.Text == "12 entries affected");
        Assert.DoesNotContain(section.Changes[0].Notes, n => n.Tone is Tone.Bad or Tone.Attention);

        Assert.Equal(new RecordTarget("schema", "article"), section.Changes[1].Target);
        Assert.Contains(section.Changes[1].Notes, n => n.Text == "Removes values of old");
        Assert.Contains(section.Changes[1].Notes, n => n.Text == "1,234 entries affected");
        Assert.Contains(section.Changes[1].Notes, n => n.Tone == Tone.Bad && n.Text == "Destructive: it removes stored data or widens who can read it.");
        Assert.Contains(section.Changes[1].Notes, n => n.Tone == Tone.Attention && n.Text == "Breaking for consumers: front ends built against the previous manifest may stop working.");

        Assert.Equal(("unsupported", Tone.Bad), (section.Changes[2].Action.Text, section.Changes[2].Action.Tone));
        Assert.Contains(section.Changes[2].Notes, n => n.Text == "A step the code can't plan");
        Assert.DoesNotContain(section.Changes[2].Notes, n => n.Text == "Unsupported: it can't be applied automatically.");

        Assert.Null(section.Changes[3].Target);
        Assert.Contains(section.Changes[3].Notes, n => n.Text == "Adds the docs site");
    }

    [Fact(Timeout = 20000)]
    public async Task NullFactsAreLeftOutAndEmptyFiltersMeanAll()
    {
        var handlers = """
            {
              "items": [
                {
                  "name": "h1",
                  "declared": true,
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
                  "cursor": null,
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
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/schema/plan")
            {
                return Reply.Json("""{"plan":{"steps":[]},"upToDate":true}""");
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json("""{"hash":"h","applied":true,"manifest":{"types":[{"key":"article","kind":"page"}]}}""");
            }
            if (path == "/api/authoring/v1/handlers")
            {
                return Reply.Json(handlers);
            }
            if (path == "/api/authoring/v1/handlers/failures")
            {
                return Reply.Json("""{"items":[]}""");
            }
            if (path == "/api/authoring/v1/webhooks/w1")
            {
                return Reply.Json("""{"id":"w1","name":"Hook","kind":"events","source":"api","url":"https://hooks.example.com/","events":[],"sites":[],"types":[],"locales":[],"headers":[],"enabled":true,"failures":0,"disabledReason":null}""");
            }
            if (path == "/api/authoring/v1/webhooks/w1/deliveries")
            {
                return Reply.Json("""{"items":[]}""");
            }
            if (path == "/api/authoring/v1/changesets")
            {
                return Reply.Json("""{"items":[{"id":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","title":"Only title","state":"open"}],"next":null}""");
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json("""{"id":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","title":"Only title","state":"open","entries":[],"review":{}}""");
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/diff")
            {
                return Reply.Json("""{"entries":[],"total":0,"next":null}""");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var schema = await workspace.ListAsync("schema", null, CancellationToken.None);
        var schemaAbout = Assert.IsType<RecordDetail>(schema.About);
        Assert.DoesNotContain(schemaAbout.Facts, f => f.Label is "Applied hash" or "Applied revision" or "Plan hash" or "Plan approved" or "Retired");
        Assert.All(schemaAbout.Facts, f => Assert.False(string.IsNullOrEmpty(f.Value.Text)));

        var handlerDetail = await workspace.RecordAsync("handlers", "h1", CancellationToken.None);
        Assert.Equal(("up to date", Tone.Good), (handlerDetail.State?.Text, handlerDetail.State?.Tone));
        Assert.DoesNotContain(handlerDetail.Facts, f => f.Label is "Name" or "State" or "Waiting on" or "Oldest pending" or "Description" or "Cursor" or "Cursor updated");
        Assert.Equal("all", PlaceSample.Fact(handlerDetail, "Sites").Value.Text);
        Assert.Equal("all", PlaceSample.Fact(handlerDetail, "Types").Value.Text);
        Assert.Equal("all", PlaceSample.Fact(handlerDetail, "Kinds").Value.Text);
        Assert.Equal("all", PlaceSample.Fact(handlerDetail, "Locales").Value.Text);
        Assert.DoesNotContain(handlerDetail.Facts, f => f.Label == "Events");
        Assert.All(handlerDetail.Facts, f => Assert.False(string.IsNullOrEmpty(f.Value.Text)));
        var failures = PlaceSample.Section<RecordsSection>(handlerDetail, "failures");
        Assert.Equal("No failures.", failures.Note);
        Assert.Equal(Tone.Quiet, failures.NoteTone);

        var webhook = await workspace.RecordAsync("webhooks", "w1", CancellationToken.None);
        Assert.DoesNotContain(webhook.Facts, f => f.Label is "Name" or "Enabled" or "Events" or "Headers" or "Reader" or "Include" or "Select" or "Visibility" or "Created" or "Updated" or "Failing since" or "Document warning" or "Disabled reason");
        Assert.Equal("all", PlaceSample.Fact(webhook, "Sites").Value.Text);
        Assert.Equal("all", PlaceSample.Fact(webhook, "Types").Value.Text);
        Assert.Equal("all", PlaceSample.Fact(webhook, "Locales").Value.Text);
        Assert.All(webhook.Facts, f => Assert.False(string.IsNullOrEmpty(f.Value.Text)));
        var deliveries = PlaceSample.Section<RecordsSection>(webhook, "deliveries");
        Assert.Equal("No deliveries.", deliveries.Note);
        Assert.Equal(Tone.Quiet, deliveries.NoteTone);

        var changeset = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        Assert.DoesNotContain(changeset.Facts, f => f.Label == "State");
        Assert.All(changeset.Facts, f => Assert.False(string.IsNullOrEmpty(f.Value.Text)));
    }

    [Fact(Timeout = 20000)]
    public async Task HandlerStateUsesPendingAndCountsShowThousandsSeparators()
    {
        var handlers = """
            {
              "items": [
                { "name": "up", "declared": true, "pending": 0, "parked": 0, "retrying": 0, "replaying": 0 },
                { "name": "behind", "declared": true, "pending": 2345, "parked": 1234, "retrying": 0, "replaying": 0 },
                { "name": "waiting", "declared": true, "pending": 10, "parked": 0, "retrying": 0, "replaying": 0,
                  "waitingOn": { "eventType": "entry.created", "state": "parked", "attempts": 2, "error": "boom" } },
                { "name": "gone", "declared": false, "pending": 0, "parked": 0, "retrying": 0, "replaying": 0 }
              ],
              "runnerOn": true,
              "restored": false
            }
            """;
        var handler = PlaceSample.Host(request =>
            request.RequestUri!.AbsolutePath == "/api/authoring/v1/handlers" ? Reply.Json(handlers) : null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var list = await workspace.ListAsync("handlers", null, CancellationToken.None);
        Assert.Equal(4, list.Records.Count);
        Assert.Equal(("up to date", Tone.Good), (PlaceSample.Cell(list, 0, "state").Text, PlaceSample.Cell(list, 0, "state").Tone));
        Assert.Equal(("behind", Tone.Attention), (PlaceSample.Cell(list, 1, "state").Text, PlaceSample.Cell(list, 1, "state").Tone));
        Assert.Equal("2,345", PlaceSample.Cell(list, 1, "pending").Text);
        Assert.Equal(2345d, PlaceSample.Cell(list, 1, "pending").Number);
        Assert.Equal("1,234", PlaceSample.Cell(list, 1, "parked").Text);
        Assert.Equal(1234d, PlaceSample.Cell(list, 1, "parked").Number);
        Assert.Equal(("parked", Tone.Attention), (PlaceSample.Cell(list, 2, "state").Text, PlaceSample.Cell(list, 2, "state").Tone));
        Assert.Equal(("no longer declared", Tone.Attention), (PlaceSample.Cell(list, 3, "state").Text, PlaceSample.Cell(list, 3, "state").Tone));
    }

    [Fact(Timeout = 20000)]
    public async Task CountsHaveSeparatorsButVersionsRevisionsAndStatusCodesDoNot()
    {
        var count = RecordReader.Count(1234);
        Assert.Equal(("1,234", 1234d), (count.Text, count.Number));
        var number = RecordReader.Number(1234);
        Assert.Equal(("1234", 1234d), (number.Text, number.Number));
        var schema = """{"hash":"h","applied":true,"appliedHash":"h","revision":1234,"manifest":{"types":[{"key":"article","kind":"page","fields":[]}]}}""";
        var plan = """{"plan":{"steps":[]},"upToDate":true}""";
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/schema/plan")
            {
                return Reply.Json(plan);
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json(schema);
            }
            if (path == "/api/authoring/v1/changesets")
            {
                return Reply.Json("""{"items":[{"id":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","title":"Big","state":"open","version":12345}],"next":null}""");
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json("""{"id":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","title":"Big","state":"open","version":12345,"conflicts":1234,"entries":[],"review":{}}""");
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/diff")
            {
                return Reply.Json("""{"entries":[],"total":0,"next":null}""");
            }
            if (path == "/api/authoring/v1/redirects")
            {
                return Reply.Json("""{"site":"main","changeset":null,"items":[{"origin":"manual","from":"/a","status":410,"to":null}],"next":null}""");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var schemaList = await workspace.ListAsync("schema", null, CancellationToken.None);
        var schemaAbout = Assert.IsType<RecordDetail>(schemaList.About);
        Assert.Equal("1234", PlaceSample.Fact(schemaAbout, "Applied revision").Value.Text);
        Assert.Equal(1234d, PlaceSample.Fact(schemaAbout, "Applied revision").Value.Number);

        var changesets = await workspace.ListAsync("changesets", null, CancellationToken.None);
        Assert.Equal(("12345", 12345d), (PlaceSample.Cell(changesets, 0, "version").Text, PlaceSample.Cell(changesets, 0, "version").Number));
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        Assert.Equal("1,234", PlaceSample.Fact(detail, "Conflicts").Value.Text);
        Assert.Equal(1234d, PlaceSample.Fact(detail, "Conflicts").Value.Number);
        Assert.Equal("12345", PlaceSample.Fact(detail, "Version").Value.Text);

        var redirects = await workspace.ListAsync("redirects", null, CancellationToken.None);
        Assert.Equal("410", PlaceSample.Cell(redirects, 0, "status").Text);
    }

    [Fact(Timeout = 20000)]
    public async Task WaitingOnShowsItsFirstLineInListAndFactAndTheFullErrorInASection()
    {
        const string error = "System.IO.IOException: The disk is full.\n   at Example.Site.HandleAsync(AssetCreated e, CancellationToken ct)\n   at Aronia.Events.Dispatcher.RunAsync()";
        var handlers = $$"""
            {
              "items": [
                {
                  "name": "h1",
                  "declared": true,
                  "pending": 3,
                  "parked": 0,
                  "retrying": 1,
                  "replaying": 0,
                  "waitingOn": {
                    "handler": "h1",
                    "event": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f93",
                    "eventType": "asset.created",
                    "state": "retrying",
                    "attempts": 5,
                    "error": {{JsonString(error)}},
                    "firstFailedAt": "2026-01-02T08:00:00Z",
                    "lastFailedAt": "2026-01-02T09:00:00Z",
                    "nextAttemptAt": null,
                    "reason": null
                  }
                }
              ],
              "runnerOn": true,
              "restored": false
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
                return Reply.Json("""{"items":[]}""");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var list = await workspace.ListAsync("handlers", null, CancellationToken.None);
        var cell = PlaceSample.Cell(list, 0, "waitingOn").Text!;
        Assert.Contains("System.IO.IOException: The disk is full.", cell, StringComparison.Ordinal);
        Assert.DoesNotContain("HandleAsync", cell, StringComparison.Ordinal);
        Assert.DoesNotContain("Dispatcher", cell, StringComparison.Ordinal);

        var detail = await workspace.RecordAsync("handlers", "h1", CancellationToken.None);
        var waiting = PlaceSample.Fact(detail, "Waiting on").Value.Text!;
        Assert.Contains("System.IO.IOException: The disk is full.", waiting, StringComparison.Ordinal);
        Assert.DoesNotContain("HandleAsync", waiting, StringComparison.Ordinal);
        Assert.DoesNotContain(detail.Facts, f => f.Value.Text?.Contains("HandleAsync", StringComparison.Ordinal) == true);
        var section = PlaceSample.Section<TextSection>(detail, "error");
        Assert.Contains("System.IO.IOException: The disk is full.", section.Text, StringComparison.Ordinal);
        Assert.Contains("at Example.Site.HandleAsync", section.Text, StringComparison.Ordinal);
        Assert.Contains("at Aronia.Events.Dispatcher.RunAsync()", section.Text, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public void SyncListingKeepsTheHostsShapeAndSaysWhenAValueIsMissing()
    {
        var sources = """
            {
              "items": [
                { "name": "staging", "direction": "pull", "environment": null, "cursor": "1.1",
                  "pendingChangeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c000000", "caughtUp": true,
                  "lastSyncedAt": "2026-01-02T10:00:00Z", "lastPublishedAt": null },
                { "name": "push:0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e02", "direction": "push",
                  "environment": { "id": "0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e02", "name": "local", "kind": "development" },
                  "cursor": null, "pendingChangeset": null, "caughtUp": false, "lastSyncedAt": null, "lastPublishedAt": null }
              ],
              "configured": ["staging"]
            }
            """;
        var status = """
            {
              "environment": "staging",
              "restored": "restored",
              "consumers": [],
              "identity": {
                "id": "0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e02", "name": "production", "kind": "production",
                "configuredName": "staging", "configuredKind": "staging", "restored": true, "outboundOn": false
              }
            }
            """;
        using var sourcesDocument = JsonDocument.Parse(sources);
        using var statusDocument = JsonDocument.Parse(status);
        var list = SyncListing.Read(sourcesDocument.RootElement, statusDocument.RootElement);
        Assert.Equal(["environment", "how", "state", "lastSyncedAt", "lastPublishedAt", "changeset"], list.Columns.Select(c => c.Key));
        Assert.Equal(2, list.Records.Count);
        Assert.Equal(("pulled from here", "waits for approval"), (PlaceSample.Cell(list, 0, "how").Text, PlaceSample.Cell(list, 0, "state").Text));
        Assert.Equal("push:0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e02", list.Records[1].Id);
        Assert.Equal("local", PlaceSample.Cell(list, 1, "environment").Text);
        Assert.Equal("pushes to here", PlaceSample.Cell(list, 1, "how").Text);
        Assert.Equal(("never", Tone.Quiet), (PlaceSample.Cell(list, 1, "state").Text, PlaceSample.Cell(list, 1, "state").Tone));
        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal("This database came from production", about.Title);
        Assert.Equal("yes", PlaceSample.Fact(about, "Restored").Value.Text);
        Assert.Equal("production (production)", PlaceSample.Fact(about, "Database from").Value.Text);
        Assert.Equal("staging (staging)", PlaceSample.Fact(about, "This host").Value.Text);
        Assert.Equal("0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e02", PlaceSample.Fact(about, "Database id").Value.Text);
        Assert.Equal("Jobs, webhooks, email, embeddings and pulls are off until the database is adopted.",
            PlaceSample.Fact(about, "Off until adopted").Value.Text);
        Assert.All(about.Facts, f => Assert.False(string.IsNullOrEmpty(f.Value.Text)));
        var waiting = PlaceSample.Section<RecordsSection>(about, "work");
        Assert.Equal("Work that waits", waiting.Title);
        Assert.Equal("No work waits.", waiting.Note);
    }

    [Fact(Timeout = 20000)]
    public void SyncListingWithoutAnIdentitySaysNotKnownAndNeverZero()
    {
        using var sourcesDocument = JsonDocument.Parse("""{"configured":[]}""");
        using var statusDocument = JsonDocument.Parse("""{"restored":"notChecked"}""");
        var list = SyncListing.Read(sourcesDocument.RootElement, statusDocument.RootElement);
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
        Assert.Equal("The host doesn't say.", waiting.Note);
    }

    [Fact(Timeout = 20000)]
    public async Task ConflictNotesQuoteOnlyAShortStartWithoutSplittingASurrogatePair()
    {
        var theirs = new string('a', 59) + "😀" + new string('b', 30);
        var mine = new string('c', 80);
        var diff = "{\"changeset\":\"" + PlaceSample.ChangesetId + "\",\"contentHash\":\"sha256:h\",\"entries\":["
            + "{\"entry\":\"" + PlaceSample.EntryId + "\",\"type\":\"article\",\"title\":\"The title\",\"created\":false,\"parts\":[{"
            + "\"locale\":\"en\",\"changes\":[],\"conflicts\":[{\"field\":\"heading\",\"theirs\":" + Sample.Json(theirs) + ",\"mine\":" + Sample.Json(mine) + "}]}],\"changes\":[]}],"
            + "\"total\":1,\"next\":null}";
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json(OpenChangeset($$""" [{"id":"{{PlaceSample.EntryId}}","type":"article","title":"The title","created":false,"parts":[],"changes":[]}] """));
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/diff")
            {
                return Reply.Json(diff);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        var change = Assert.Single(PlaceSample.Section<ChangesSection>(detail, "diff").Changes);
        var note = Assert.Single(change.Notes);
        Assert.Equal(Tone.Bad, note.Tone);
        Assert.Contains("conflict on heading", note.Text, StringComparison.Ordinal);
        Assert.Contains(new string('a', 59) + "…", note.Text, StringComparison.Ordinal);
        Assert.Contains(new string('c', 60) + "…", note.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("😀", note.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('b', 5), note.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('c', 61), note.Text, StringComparison.Ordinal);
    }
}
