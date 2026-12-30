#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class ListingProtocolTests
{
    private static readonly string[] AllKeys = ["changesets", "schema", "jobs", "handlers", "webhooks", "redirects"];

    [Fact(Timeout = 20000)]
    public async Task ListingsFollowMetaPermissionsAndKeepAdminListingsWithoutAdminScope()
    {
        async Task<string[]> KeysAsync(string? meta)
        {
            var handler = PlaceSample.Host(_ => null, meta: meta);
            using var workspace = await Sample.OpenWorkspaceAsync(handler);
            return [.. workspace.Listings.Select(l => l.Key)];
        }

        Assert.Equal(AllKeys, await KeysAsync(PlaceSample.Meta("[\"*\"]", "[\"admin\"]")));
        Assert.Equal(AllKeys, await KeysAsync(PlaceSample.Meta("[\"content.read\"]", "[\"content:read\"]")));
        Assert.Equal(["changesets", "schema", "redirects"], await KeysAsync(PlaceSample.Meta("[\"content.read\"]", "[\"content:read\",\"admin\"]")));
        Assert.Equal(["changesets", "schema", "jobs", "redirects"], await KeysAsync(PlaceSample.Meta("[\"content.read\",\"jobs.run\"]", "[\"content:read\",\"admin\"]")));
        Assert.Equal(AllKeys, await KeysAsync(PlaceSample.Meta(null, null)));
    }

    [Fact(Timeout = 20000)]
    public async Task ListingsHaveTheCliOrderAndDescriptions()
    {
        var handler = PlaceSample.Host(_ => null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        Assert.Equal(["changesets", "schema", "jobs", "handlers", "webhooks", "redirects"], workspace.Listings.Select(l => l.Key));
        Assert.All(workspace.Listings, listing =>
        {
            Assert.False(string.IsNullOrWhiteSpace(listing.Label));
            Assert.False(string.IsNullOrWhiteSpace(listing.Description));
        });
        Assert.Equal(0, handler.Requests.Count(r => r.PathAndQuery.Contains("changesets?", StringComparison.Ordinal)));
    }

    [Theory(Timeout = 20000)]
    [InlineData("jobs", "/api/authoring/v1/jobs", "jobs.list")]
    [InlineData("handlers", "/api/authoring/v1/handlers", "handlers.list")]
    [InlineData("webhooks", "/api/authoring/v1/webhooks", "webhooks.list")]
    public async Task AdminListingWithoutScopeMarksNeedsAdmin(string listing, string path, string operation)
    {
        var detail = $"'{operation}' needs the scope 'admin', which this token doesn't carry.";
        var hostHint = "Use a token with that scope. Don't try to reach the same result through another operation.";
        var handler = PlaceSample.Host(
            request => request.RequestUri!.AbsolutePath == path ? PlaceSample.Refused("missingScope", detail, hostHint) : null,
            meta: PlaceSample.Meta("[\"content.read\"]", "[\"content:read\"]"));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        Assert.Contains(listing, workspace.Listings.Select(l => l.Key));

        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.ListAsync(listing, null, CancellationToken.None));
        Assert.Equal(Failure.Refused, error.Failure);
        Assert.True(error.NeedsAdmin);
        Assert.Contains("Admin rights are missing", error.Message, StringComparison.Ordinal);
        Assert.Contains("test", error.Message, StringComparison.Ordinal);
        Assert.Contains(detail, error.Message, StringComparison.Ordinal);
        Assert.NotNull(error.Hint);
        Assert.Contains("Sign in with admin rights", error.Hint, StringComparison.Ordinal);
        Assert.Contains("test", error.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("aronia login --admin", error.Hint, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task AdminRecordWithoutScopeAlsoMarksNeedsAdmin()
    {
        var handler = PlaceSample.Host(
            request => request.RequestUri!.AbsolutePath == "/api/authoring/v1/jobs/retention.prune"
                ? PlaceSample.Refused("missingScope", "'jobs.get' needs the scope 'admin', which this token doesn't carry.", "Use a token with that scope.")
                : null,
            meta: PlaceSample.Meta("[\"content.read\"]", "[\"content:read\"]"));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.RecordAsync("jobs", "retention.prune", CancellationToken.None));
        Assert.Equal(Failure.Refused, error.Failure);
        Assert.True(error.NeedsAdmin);
        Assert.Contains("Admin rights are missing", error.Message, StringComparison.Ordinal);
        Assert.Contains("Sign in with admin rights", error.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("aronia login --admin", error.Hint, StringComparison.Ordinal);
    }

    [Theory(Timeout = 20000)]
    [InlineData("jobs", "/api/authoring/v1/jobs", "jobs.list", "jobs.run")]
    [InlineData("handlers", "/api/authoring/v1/handlers", "handlers.list", "handlers.manage")]
    [InlineData("webhooks", "/api/authoring/v1/webhooks", "webhooks.list", "webhooks.manage")]
    public async Task AdminListingWithoutRolePermissionKeepsTheHostsWords(string listing, string path, string operation, string permission)
    {
        var detail = $"'{operation}' needs the permission '{permission}', which Ada doesn't have.";
        var hostHint = "Ask for a role (or a token) that has it. Don't try to reach the same result through another operation.";
        var handler = PlaceSample.Host(
            request => request.RequestUri!.AbsolutePath == path ? PlaceSample.Refused("missingPermission", detail, hostHint) : null,
            meta: PlaceSample.Meta("[\"content.read\"]", "[\"content:read\",\"admin\"]"));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        Assert.DoesNotContain(listing, workspace.Listings.Select(l => l.Key));

        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.ListAsync(listing, null, CancellationToken.None));
        Assert.Equal(Failure.Refused, error.Failure);
        Assert.False(error.NeedsAdmin);
        Assert.Equal(detail, error.Message);
        Assert.Equal(hostHint, error.Hint);
        Assert.DoesNotContain("aronia login --admin", error.Hint!, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task RefusedChangesetDiffBecomesASectionNote()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json($$"""{"id":"{{PlaceSample.ChangesetId}}","title":"CS","state":"open","entries":[{"id":"{{PlaceSample.EntryId}}","type":"article","title":"T"}],"review":{},"sites":[]}""");
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/diff")
            {
                return PlaceSample.Refused("missingPermission", "Cannot read this diff", "Ask the owner");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None);
        Assert.Equal("CS", detail.Title);
        Assert.Equal("open", detail.State?.Text);
        Assert.DoesNotContain(detail.Facts, f => f.Label == "State");
        Assert.Single(PlaceSample.Section<RecordsSection>(detail, "entries").Records);
        var diff = PlaceSample.Section<ChangesSection>(detail, "diff");
        Assert.Empty(diff.Changes);
        Assert.NotNull(diff.Note);
        Assert.Equal(Tone.Bad, diff.NoteTone);
        Assert.Contains("Cannot read this diff", diff.Note, StringComparison.Ordinal);
        Assert.Contains("Ask the owner", diff.Note, StringComparison.Ordinal);
        Assert.Contains("\n  \"id\"", detail.Json, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task RefusedSchemaPlanBecomesASectionNoteAndKeepsTypes()
    {
        var schema = """{"hash":"h","applied":true,"appliedHash":"h","manifest":{"types":[{"key":"article","kind":"page","fields":[]}]}}""";
        var handler = PlaceSample.Host(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/schema/plan")
            {
                return PlaceSample.Refused("missingPermission", "Cannot plan the schema", "Ask the owner");
            }
            return null;
        }, schema: schema);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var list = await workspace.ListAsync("schema", null, CancellationToken.None);
        Assert.Single(list.Records);
        Assert.Equal("article", list.Records[0].Id);
        var about = Assert.IsType<RecordDetail>(list.About);
        Assert.Equal("applied", about.State?.Text);
        Assert.Equal("h", PlaceSample.Fact(about, "Hash").Value.Text);
        var plan = PlaceSample.Section<ChangesSection>(about, "plan");
        Assert.Empty(plan.Changes);
        Assert.Contains("Cannot plan the schema", plan.Note, StringComparison.Ordinal);
        Assert.Contains("Ask the owner", plan.Note, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task RefusedHandlerFailuresBecomesASectionNote()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/handlers")
            {
                return Reply.Json("""{"items":[{"name":"h1","declared":true,"events":["entry.published"]}],"runnerOn":true,"restored":false}""");
            }
            if (path == "/api/authoring/v1/handlers/failures")
            {
                return PlaceSample.Refused("missingPermission", "Cannot read failures", "Ask the owner");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("handlers", "h1", CancellationToken.None);
        Assert.Equal("h1", detail.Title);
        Assert.Equal("up to date", detail.State?.Text);
        Assert.Equal("entry.published", PlaceSample.Fact(detail, "Events").Value.Text);
        var failures = PlaceSample.Section<RecordsSection>(detail, "failures");
        Assert.Empty(failures.Records);
        Assert.Equal(Tone.Bad, failures.NoteTone);
        Assert.Contains("Cannot read failures", failures.Note, StringComparison.Ordinal);
        Assert.Contains("Ask the owner", failures.Note, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task RefusedWebhookDeliveriesBecomesASectionNote()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/webhooks/w1")
            {
                return Reply.Json("""{"id":"w1","name":"Hook","enabled":true,"url":"https://hooks.example.com/"}""");
            }
            if (path == "/api/authoring/v1/webhooks/w1/deliveries")
            {
                return PlaceSample.Refused("missingPermission", "Cannot read deliveries", "Ask the owner");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.RecordAsync("webhooks", "w1", CancellationToken.None);
        Assert.Equal("Hook", detail.Title);
        Assert.Equal("hooks.example.com", new Uri(PlaceSample.Fact(detail, "URL").Value.Text!).Host);
        var deliveries = PlaceSample.Section<RecordsSection>(detail, "deliveries");
        Assert.Empty(deliveries.Records);
        Assert.Equal(Tone.Bad, deliveries.NoteTone);
        Assert.Contains("Cannot read deliveries", deliveries.Note, StringComparison.Ordinal);
        Assert.Contains("Ask the owner", deliveries.Note, StringComparison.Ordinal);
    }

    [Theory(Timeout = 20000)]
    [InlineData("changesets", "/api/authoring/v1/changesets")]
    [InlineData("schema", "/api/authoring/v1/schema")]
    [InlineData("jobs", "/api/authoring/v1/jobs")]
    [InlineData("handlers", "/api/authoring/v1/handlers")]
    [InlineData("webhooks", "/api/authoring/v1/webhooks")]
    [InlineData("redirects", "/api/authoring/v1/redirects")]
    public async Task ALostSignInOnAListingIsThrown(string listing, string path)
    {
        var refuse = false;
        var handler = PlaceSample.Host(request =>
            refuse && request.RequestUri!.AbsolutePath == path ? PlaceSample.NotSignedIn() : null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        refuse = true;
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.ListAsync(listing, null, CancellationToken.None));
        Assert.Equal(Failure.NotSignedIn, error.Failure);
        Assert.Equal("Token expired", error.Message);
    }

    [Fact(Timeout = 20000)]
    public async Task ALostSignInInAChangesetDiffIsThrown()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json($$"""{"id":"{{PlaceSample.ChangesetId}}","title":"CS","state":"open","entries":[],"review":{},"sites":[]}""");
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}/diff")
            {
                return PlaceSample.NotSignedIn();
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.RecordAsync("changesets", PlaceSample.ChangesetId, CancellationToken.None));
        Assert.Equal(Failure.NotSignedIn, error.Failure);
        Assert.Equal("Token expired", error.Message);
    }

    [Fact(Timeout = 20000)]
    public async Task ALostSignInInASchemaPlanIsThrown()
    {
        var handler = PlaceSample.Host(request =>
            request.RequestUri!.AbsolutePath == "/api/authoring/v1/schema/plan" ? PlaceSample.NotSignedIn() : null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.ListAsync("schema", null, CancellationToken.None));
        Assert.Equal(Failure.NotSignedIn, error.Failure);
    }

    [Theory(Timeout = 20000)]
    [InlineData("changesets")]
    [InlineData("schema")]
    [InlineData("jobs")]
    [InlineData("handlers")]
    [InlineData("webhooks")]
    [InlineData("redirects")]
    public async Task CancellingAListingBeforeItStartsSendsNothing(string listing)
    {
        var handler = PlaceSample.Host(_ => null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var before = handler.Requests.Count;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workspace.ListAsync(listing, null, cts.Token));
        Assert.Equal(before, handler.Requests.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task CancellingAListingWhileTheHostAnswersStopsIt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta")
            {
                return Reply.Json(PlaceSample.Meta());
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json(Sample.Schema(Sample.Type("article", "entry")));
            }
            if (path == "/api/authoring/v1/sites")
            {
                return Reply.Json(Sample.Sites("en"));
            }
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Reply.Json("{}");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        using var cts = new CancellationTokenSource();
        var reading = workspace.ListAsync("changesets", null, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
    }

    [Fact(Timeout = 20000)]
    public async Task CancellingADetailWhileTheSectionAnswersStopsIt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta")
            {
                return Reply.Json(PlaceSample.Meta());
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json(Sample.Schema(Sample.Type("article", "entry")));
            }
            if (path == "/api/authoring/v1/sites")
            {
                return Reply.Json(Sample.Sites("en"));
            }
            if (path == $"/api/authoring/v1/changesets/{PlaceSample.ChangesetId}")
            {
                return Reply.Json($$"""{"id":"{{PlaceSample.ChangesetId}}","title":"CS","state":"open","entries":[],"review":{},"sites":[]}""");
            }
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Reply.Json("{}");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        using var cts = new CancellationTokenSource();
        var reading = workspace.RecordAsync("changesets", PlaceSample.ChangesetId, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
    }

    [Theory(Timeout = 20000)]
    [InlineData("changesets")]
    [InlineData("schema")]
    [InlineData("jobs")]
    [InlineData("handlers")]
    [InlineData("webhooks")]
    [InlineData("redirects")]
    public async Task UnknownListingKeyIsNotFound(string listing)
    {
        var handler = PlaceSample.Host(_ => null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var list = await Assert.ThrowsAsync<DevToolsException>(() => workspace.ListAsync(listing + "-nope", null, CancellationToken.None));
        Assert.Equal(Failure.NotFound, list.Failure);
        Assert.Contains(listing + "-nope", list.Message, StringComparison.Ordinal);
        Assert.NotEmpty(workspace.Listings);
    }

    [Fact(Timeout = 20000)]
    public async Task ALostSignInInHandlerFailuresIsThrown()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/handlers")
            {
                return Reply.Json("""{"items":[{"name":"h1","declared":true}],"runnerOn":true,"restored":false}""");
            }
            if (path == "/api/authoring/v1/handlers/failures")
            {
                return PlaceSample.NotSignedIn();
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.RecordAsync("handlers", "h1", CancellationToken.None));
        Assert.Equal(Failure.NotSignedIn, error.Failure);
    }

    [Fact(Timeout = 20000)]
    public async Task ALostSignInInWebhookDeliveriesIsThrown()
    {
        var handler = PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/webhooks/w1")
            {
                return Reply.Json("""{"id":"w1","name":"Hook","enabled":true}""");
            }
            if (path == "/api/authoring/v1/webhooks/w1/deliveries")
            {
                return PlaceSample.NotSignedIn();
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.RecordAsync("webhooks", "w1", CancellationToken.None));
        Assert.Equal(Failure.NotSignedIn, error.Failure);
    }
}
