#pragma warning disable xUnit1051
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

internal static class OperationFixture
{
    private static readonly JsonDocument Document = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "operations.json")));

    private static JsonElement Root => Document.RootElement;

    public static string OperationsJson => Root.GetProperty("operations").GetRawText();

    public static string OperationsPage(string? next = null) =>
        "{\"items\":" + OperationsJson + ",\"next\":" + (next is null ? "null" : Sample.Json(next)) + "}";

    public static string Access => Root.GetProperty("access").GetRawText();

    public static string AccessWithAdmin => Root.GetProperty("accessWithAdmin").GetRawText();

    public static string Job => Root.GetProperty("job").GetRawText();
}

public class OperationCatalogTests
{
    private static FakeHandler Host(string operationsJson, string accessJson, Func<HttpRequestMessage, HttpResponseMessage?>? extra = null) =>
        new((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                return Reply.Json(operationsJson);
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json(accessJson);
            }
            if (extra?.Invoke(request) is { } answer)
            {
                return answer;
            }
            return Reply.Problem(404, "not found");
        });

    private static HostSession Session(FakeHandler handler) =>
        new(new Uri(Sample.Base), "tok", false, handler, null, (_, _) => Task.CompletedTask);

    [Fact(Timeout = 20000)]
    public async Task ReadsOperationsAndAccessOnceAndSharesConcurrentFirstReads()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, _) =>
        {
            await release.Task;
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                return Reply.Json(OperationFixture.OperationsPage());
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json(OperationFixture.Access);
            }
            return Reply.Problem(404, "not found");
        });
        using var session = Session(handler);
        var catalog = new OperationCatalog(session);

        var calls = Enumerable.Range(0, 12).Select(_ => catalog.ListAsync(CancellationToken.None)).ToArray();
        await Sample.WaitUntilAsync(() => handler.Requests.Count >= 2);
        release.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/operations"));
        Assert.Equal(1, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/access"));
        Assert.All(results, list => Assert.Equal(32, list.Count));
        Assert.All(results, list => Assert.Equal(list.Select(o => o.Name).Order(StringComparer.Ordinal), list.Select(o => o.Name)));
        Assert.All(results, list => Assert.Equal(results[0], list));

        var again = await catalog.ListAsync(CancellationToken.None);
        Assert.Equal(results[0], again);
        Assert.Equal(1, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/operations"));
        Assert.Equal(1, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/access"));
    }

    [Fact(Timeout = 20000)]
    public async Task FollowsNextWithCursor()
    {
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                if (UrlQuery.Value(request.RequestUri, "cursor") == "page-2")
                {
                    return Reply.Json("""{"items":[{"name":"zm.one","effect":"read","scope":"content:read","summary":"","http":{"method":"GET","path":"/api/authoring/v1/zm/one"},"input":{"type":"object"}}],"next":null}""");
                }
                return Reply.Json("""{"items":[{"name":"am.one","effect":"read","scope":"content:read","summary":"","http":{"method":"GET","path":"/api/authoring/v1/am/one"},"input":{"type":"object"}}],"next":"page-2"}""");
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json("""{"scopes":["content:read"],"operations":["am.one","zm.one"]}""");
            }
            return Reply.Problem(404, "not found");
        });
        using var session = Session(handler);
        var catalog = new OperationCatalog(session);
        var list = await catalog.ListAsync(CancellationToken.None);

        Assert.Equal(["am.one", "zm.one"], list.Select(o => o.Name));
        Assert.Equal(["/api/authoring/v1/operations", "/api/authoring/v1/operations?cursor=page-2"],
            handler.Requests.Where(r => r.PathAndQuery.StartsWith("/api/authoring/v1/operations", StringComparison.Ordinal)).Select(r => r.PathAndQuery));
        Assert.Equal(1, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/access"));
    }

    [Fact(Timeout = 20000)]
    public async Task AFailedReadIsNotKeptAndTheGoodReadIsThenShared()
    {
        var failures = 1;
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                return failures-- > 0 ? Reply.Problem(500, "temporary") : Reply.Json(OperationFixture.OperationsPage());
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json(OperationFixture.Access);
            }
            return Reply.Problem(404, "not found");
        });
        using var session = Session(handler);
        var catalog = new OperationCatalog(session);

        var first = await Assert.ThrowsAsync<DevToolsException>(() => catalog.ListAsync(CancellationToken.None));
        Assert.Equal(Failure.Unreachable, first.Failure);
        Assert.Equal(1, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/operations"));
        Assert.Equal(1, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/access"));

        var list = await catalog.ListAsync(CancellationToken.None);
        Assert.Equal(32, list.Count);
        Assert.Equal(2, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/operations"));
        Assert.Equal(2, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/access"));
    }

    [Fact(Timeout = 20000)]
    public async Task EveryScopeIncludesAdmin()
    {
        var handler = new FakeHandler((request, _) => Reply.Json(request.RequestUri!.AbsolutePath.EndsWith("/access", StringComparison.Ordinal)
            ? """{"scopes":["*"],"operations":["jobs.list"]}"""
            : """{"items":[{"name":"jobs.list","effect":"read","scope":"admin","http":{"method":"GET","path":"/api/authoring/v1/jobs"},"input":{"type":"object"}}]}"""));
        using var session = Session(handler);
        var found = (await new OperationCatalog(session).GetAsync("jobs.list", CancellationToken.None));
        Assert.Null(found.Operation.Blocked);
        Assert.False(found.Operation.NeedsAdmin);
        Assert.Equal("jobs", found.Path);
    }

    [Fact(Timeout = 20000)]
    public async Task AFailedAccessReadIsNotKept()
    {
        var failures = 1;
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                return Reply.Json(OperationFixture.OperationsPage());
            }
            if (path == "/api/authoring/v1/access")
            {
                return failures-- > 0 ? Reply.Problem(500, "temporary") : Reply.Json(OperationFixture.Access);
            }
            return Reply.Problem(404, "not found");
        });
        using var session = Session(handler);
        var catalog = new OperationCatalog(session);

        var first = await Assert.ThrowsAsync<DevToolsException>(() => catalog.ListAsync(CancellationToken.None));
        Assert.Equal(Failure.Unreachable, first.Failure);
        Assert.Equal(32, (await catalog.ListAsync(CancellationToken.None)).Count);
        Assert.Equal(2, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/operations"));
        Assert.Equal(2, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/access"));
    }

    [Fact(Timeout = 20000)]
    public async Task GetGivesTheRouteAndThrowsNotFoundForAnUnknownName()
    {
        var handler = Host(OperationFixture.OperationsPage(), OperationFixture.Access);
        using var session = Session(handler);
        var catalog = new OperationCatalog(session);

        var update = await catalog.GetAsync("entries.update", CancellationToken.None);
        Assert.Equal("PATCH", update.Method);
        Assert.Equal("entries/{entry}", update.Path);
        Assert.Equal("entries.update", update.Operation.Name);

        var missing = await Assert.ThrowsAsync<DevToolsException>(() => catalog.GetAsync("entries.nothing", CancellationToken.None));
        Assert.Equal(Failure.NotFound, missing.Failure);
    }

    [Fact(Timeout = 20000)]
    public async Task EffectsLayersAndBlockedReasonsComeFromTheHostDescriptionAndAccess()
    {
        var handler = Host(OperationFixture.OperationsPage(), OperationFixture.Access);
        using var session = Session(handler);
        var catalog = new OperationCatalog(session);
        var list = await catalog.ListAsync(CancellationToken.None);
        var byName = list.ToDictionary(o => o.Name, StringComparer.Ordinal);

        Assert.Equal(Effect.Read, byName["access.mine"].Effect);
        Assert.Equal(Effect.Write, byName["entries.create"].Effect);
        Assert.Equal(Effect.Publish, byName["entries.publish"].Effect);
        Assert.Equal(Effect.Destructive, byName["system.reset"].Effect);
        Assert.Equal(Effect.External, byName["webhooks.redeliver"].Effect);
        Assert.True(byName["entries.delete"].Destructive);

        Assert.Equal(Layer.Named, byName["entries.create"].Layer);
        Assert.Equal(Layer.Named, byName["entries.update"].Layer);
        Assert.Equal(Layer.SharedUnlessNamed, byName["drafts.resolveConflicts"].Layer);
        Assert.Equal(Layer.None, byName["entries.publish"].Layer);
        Assert.Equal(Layer.None, byName["statistics.bots"].Layer);
        Assert.Equal(Layer.None, byName["example.tree"].Layer);

        Assert.Null(byName["entries.create"].Blocked);
        Assert.Null(byName["access.mine"].Blocked);
        Assert.Null(byName["entries.publish"].Blocked);

        Assert.Null(byName["uploads.create"].Blocked);
        Assert.Equal((HostFiles.Input, InputKind.File, true), Assert.Single(byName["uploads.create"].Inputs) is var file ? (file.Key, file.Kind, file.Required) : default);
        Assert.True(byName["uploads.file"] is { Blocked: null, GivesFile: true });
        Assert.False(byName["access.mine"].GivesFile);
        Assert.False(byName["uploads.file"].NeedsAdmin);

        Assert.NotNull(byName["entries.delete"].Blocked);
        Assert.Contains("not allowed", byName["entries.delete"].Blocked, StringComparison.OrdinalIgnoreCase);
        Assert.False(byName["entries.delete"].NeedsAdmin);

        foreach (var admin in new[] { "jobs.run", "system.reset", "webhooks.redeliver" })
        {
            Assert.True(byName[admin].NeedsAdmin);
            Assert.Contains("admin", byName[admin].Blocked, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("sign in again", byName[admin].Blocked, StringComparison.OrdinalIgnoreCase);
        }

        var adminHandler = Host(OperationFixture.OperationsPage(), OperationFixture.AccessWithAdmin);
        using var adminSession = Session(adminHandler);
        var adminList = await new OperationCatalog(adminSession).ListAsync(CancellationToken.None);
        var adminByName = adminList.ToDictionary(o => o.Name, StringComparer.Ordinal);
        foreach (var admin in new[] { "jobs.run", "system.reset", "webhooks.redeliver" })
        {
            Assert.False(adminByName[admin].NeedsAdmin);
            Assert.Null(adminByName[admin].Blocked);
        }
        Assert.NotNull(adminByName["entries.delete"].Blocked);
    }

    [Fact(Timeout = 20000)]
    public async Task BlockedReasonsKeepTheirOrderForBadHostDescriptions()
    {
        const string operations = """
            {
              "items": [
                { "name": "example.noRoute", "effect": "mystery", "scope": "content:read", "summary": "", "http": null, "input": { "type": "object" } },
                { "name": "example.unknownEffect", "effect": "mystery", "scope": "content:read", "summary": "", "dryRun": true, "http": { "method": "GET", "path": "/api/authoring/v1/example/unknown" }, "input": { "type": "object" } },
                { "name": "example.noDryRun", "effect": "write", "scope": "content:write", "summary": "", "dryRun": false, "http": { "method": "POST", "path": "/api/authoring/v1/example/write" }, "input": { "type": "object" } },
                { "name": "example.absolute", "effect": "read", "scope": "content:read", "summary": "", "http": { "method": "GET", "path": "/api/query/v1/steal" }, "input": { "type": "object" } },
                { "name": "example.escape", "effect": "read", "scope": "content:read", "summary": "", "http": { "method": "GET", "path": "/api/authoring/v1/../elsewhere" }, "input": { "type": "object" } },
                { "name": "example.remote", "effect": "read", "scope": "content:read", "summary": "", "http": { "method": "GET", "path": "https://elsewhere.example.com/steal" }, "input": { "type": "object" } },
                { "name": "example.query", "effect": "read", "scope": "content:read", "summary": "", "http": { "method": "GET", "path": "/api/authoring/v1/example/tree?x=1" }, "input": { "type": "object" } },
                { "name": "uploads.create", "effect": "mystery", "scope": "content:write", "summary": "", "dryRun": true, "http": { "method": "POST", "path": "/api/authoring/v1/uploads" }, "input": { "type": "object" } },
                { "name": "example.notAllowed", "effect": "read", "scope": "content:read", "summary": "", "http": { "method": "GET", "path": "/api/authoring/v1/example/allowed" }, "input": { "type": "object" } },
                { "name": "example.changesetOnly", "effect": "write", "scope": "content:write", "summary": "", "dryRun": true, "http": { "method": "POST", "path": "/api/authoring/v1/example/change" }, "input": { "type": "object", "properties": { "changeset": { "type": "string" } } } }
              ],
              "next": null
            }
            """;
        const string access = """
            { "scopes": ["content:read", "content:write"], "operations": ["example.noRoute", "example.unknownEffect", "example.noDryRun", "example.absolute", "example.escape", "example.remote", "example.query", "uploads.create", "example.changesetOnly"] }
            """;
        var handler = Host(operations, access);
        using var session = Session(handler);
        var list = await new OperationCatalog(session).ListAsync(CancellationToken.None);
        var byName = list.ToDictionary(o => o.Name, StringComparer.Ordinal);

        Assert.Equal(Effect.Unknown, byName["example.noRoute"].Effect);
        Assert.Contains("no HTTP route", byName["example.noRoute"].Blocked, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(Effect.Unknown, byName["example.unknownEffect"].Effect);
        Assert.Contains("effect", byName["example.unknownEffect"].Blocked, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("dry run", byName["example.noDryRun"].Blocked, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("address", byName["example.absolute"].Blocked, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("address", byName["example.escape"].Blocked, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("address", byName["example.remote"].Blocked, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("address", byName["example.query"].Blocked, StringComparison.OrdinalIgnoreCase);

        // An earlier reason wins over a later one.
        Assert.Contains("effect", byName["uploads.create"].Blocked, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not allowed", byName["example.notAllowed"].Blocked, StringComparison.OrdinalIgnoreCase);
        Assert.Null(byName["example.changesetOnly"].Blocked);
        Assert.Equal(Layer.None, byName["example.changesetOnly"].Layer);
    }

    [Fact(Timeout = 20000)]
    public async Task InputsCoverEveryKindWithLimitsDescriptionsAndChoices()
    {
        var handler = Host(OperationFixture.OperationsPage(), OperationFixture.Access);
        using var session = Session(handler);
        var catalog = new OperationCatalog(session);

        Input Of(Operation operation, string key) => operation.Inputs.Single(i => i.Key == key);

        var access = (await catalog.GetAsync("access.mine", CancellationToken.None)).Operation;
        Assert.Empty(access.Inputs);
        Assert.Single(access.Examples);
        Assert.Equal("What I may do", access.Examples[0].Summary);

        var find = (await catalog.GetAsync("entries.find", CancellationToken.None)).Operation;
        Assert.Equal(InputKind.Type, Of(find, "type").Kind);
        Assert.True(Of(find, "type").Many);
        Assert.True(Of(find, "type").Nullable);
        Assert.Equal(InputKind.Site, Of(find, "site").Kind);
        Assert.True(Of(find, "site").Nullable);
        Assert.Equal(InputKind.Locale, Of(find, "locale").Kind);
        Assert.Equal(InputKind.Changeset, Of(find, "changeset").Kind);
        Assert.Equal(InputKind.Text, Of(find, "q").Kind);
        Assert.Equal(InputKind.Switch, Of(find, "deleted").Kind);
        Assert.False(Of(find, "deleted").Nullable);
        Assert.Equal(InputKind.Integer, Of(find, "limit").Kind);
        Assert.Equal(1, Of(find, "limit").Minimum);
        Assert.Equal(100, Of(find, "limit").Maximum);
        Assert.Equal(2000, Of(find, "select").MaxLength);
        Assert.Equal(InputKind.Text, Of(find, "select").Kind);

        var create = (await catalog.GetAsync("entries.create", CancellationToken.None)).Operation;
        Assert.True(Of(create, "type").Required);
        Assert.Equal(InputKind.Type, Of(create, "type").Kind);
        Assert.Equal(InputKind.Id, Of(create, "id").Kind);
        Assert.True(Of(create, "id").Nullable);
        Assert.Equal(InputKind.Entry, Of(create, "parent").Kind);
        Assert.Contains("entry reference", Of(create, "parent").Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(InputKind.Json, Of(create, "fields").Kind);
        Assert.Equal(InputKind.Text, Of(create, "visibility").Kind);
        Assert.True(Of(create, "visibility").Many);
        Assert.Equal(InputKind.Time, Of(create, "publishedAt").Kind);
        Assert.True(Of(create, "publishedAt").Nullable);
        Assert.Equal(InputKind.Text, Of(create, "target").Kind);

        var update = (await catalog.GetAsync("entries.update", CancellationToken.None)).Operation;
        Assert.Equal(InputKind.Entry, Of(update, "entry").Kind);
        Assert.True(Of(update, "entry").Required);
        Assert.Equal(InputKind.Json, Of(update, "set").Kind);
        Assert.Equal(InputKind.Text, Of(update, "unset").Kind);
        Assert.True(Of(update, "unset").Many);
        Assert.Equal(2000, Of(update, "unset").MaxLength);
        var ops = Of(update, "ops");
        Assert.Equal(InputKind.Object, ops.Kind);
        Assert.True(ops.Many);
        Assert.Equal(1000, ops.MaxLength);
        Assert.Equal(["op", "path", "key", "after", "before", "value"], ops.Fields.Select(f => f.Key));
        var op = ops.Fields[0];
        Assert.Equal(InputKind.Choice, op.Kind);
        Assert.True(op.Required);
        Assert.Equal(["insert", "move", "remove"], op.Choices.Select(c => c.Text));
        Assert.Equal(["\"insert\"", "\"move\"", "\"remove\""], op.Choices.Select(c => c.Json));
        Assert.Equal(InputKind.Json, ops.Fields[5].Kind);

        var bots = (await catalog.GetAsync("statistics.bots", CancellationToken.None)).Operation;
        var days = Of(bots, "days");
        Assert.Equal(InputKind.Choice, days.Kind);
        Assert.True(days.Nullable);
        Assert.Equal(["7", "28", "90"], days.Choices.Select(c => c.Text));
        Assert.Equal(["7", "28", "90"], days.Choices.Select(c => c.Json));

        var redirects = (await catalog.GetAsync("redirects.list", CancellationToken.None)).Operation;
        var origin = Of(redirects, "origin");
        Assert.Equal(InputKind.Choice, origin.Kind);
        Assert.Equal(["manual", "moved"], origin.Choices.Select(c => c.Text));
        Assert.Equal(["\"manual\"", "\"moved\""], origin.Choices.Select(c => c.Json));

        var plans = (await catalog.GetAsync("plans.apply", CancellationToken.None)).Operation;
        var plan = Of(plans, "plan");
        Assert.Equal(InputKind.Object, plan.Kind);
        var changeset = plan.Fields.Single(f => f.Key == "changeset");
        Assert.Equal(InputKind.Object, changeset.Kind);
        Assert.True(changeset.Nullable);
        var title = changeset.Fields.Single(f => f.Key == "title");
        Assert.Equal(InputKind.Text, title.Kind);
        Assert.True(title.Required);
        Assert.Equal(500, title.MaxLength);
        var steps = plan.Fields.Single(f => f.Key == "steps");
        Assert.Equal(InputKind.Object, steps.Kind);
        Assert.True(steps.Many);
        Assert.Equal(InputKind.Time, steps.Fields.Single(f => f.Key == "publishedAt").Kind);
        Assert.True(steps.Fields.Single(f => f.Key == "publishedAt").Nullable);

        var tree = (await catalog.GetAsync("example.tree", CancellationToken.None)).Operation;
        var root = Of(tree, "root");
        Assert.Equal(InputKind.Object, root.Kind);
        Assert.True(root.Required);
        Assert.Equal("One node of the tree.", root.Description);
        Assert.Equal(InputKind.Text, root.Fields.Single(f => f.Key == "label").Kind);
        Assert.True(root.Fields.Single(f => f.Key == "label").Required);
        // A reference that loops back to itself becomes free JSON.
        Assert.Equal(InputKind.Json, root.Fields.Single(f => f.Key == "child").Kind);
        var count = Of(tree, "count");
        Assert.Equal(InputKind.Number, count.Kind);
        Assert.True(count.Nullable);
        Assert.Equal(["1", "2", "3"], Of(tree, "mode").Choices.Select(c => c.Text));
        Assert.Equal(InputKind.Text, Of(tree, "labels").Kind);
        Assert.True(Of(tree, "labels").Many);
        Assert.Equal("One node", tree.Examples[0].Summary);
        Assert.Contains("\"label\": \"start\"", tree.Examples[0].Json, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task ForJobsRunReadsTheChosenJobsInputSchema()
    {
        var handler = Host(OperationFixture.OperationsPage(), OperationFixture.Access, request =>
            request.RequestUri!.AbsolutePath switch
            {
                "/api/authoring/v1/jobs/demo.report" => Reply.Json(OperationFixture.Job),
                _ => null,
            });
        using var session = Session(handler);
        var catalog = new OperationCatalog(session);

        var plain = await catalog.ForAsync(new OperationCall("entries.find", """{"type":["article"]}"""), CancellationToken.None);
        Assert.Equal(0, handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/jobs/", StringComparison.Ordinal)));
        Assert.Equal(InputKind.Type, plain.Inputs.Single(i => i.Key == "type").Kind);

        var withoutJob = await catalog.ForAsync(new OperationCall("jobs.run", """{}"""), CancellationToken.None);
        Assert.Equal(0, handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/jobs/", StringComparison.Ordinal)));
        Assert.Equal(InputKind.Json, withoutJob.Inputs.Single(i => i.Key == "input").Kind);

        var run = await catalog.ForAsync(new OperationCall("jobs.run", """{"job":"demo.report"}"""), CancellationToken.None);
        var input = run.Inputs.Single(i => i.Key == "input");
        Assert.Equal(InputKind.Object, input.Kind);
        Assert.True(input.Required);
        Assert.Equal(["title", "count"], input.Fields.Select(f => f.Key));
        var title = input.Fields[0];
        Assert.Equal(InputKind.Text, title.Kind);
        Assert.True(title.Required);
        Assert.Equal("The report's title.", title.Description);
        var count = input.Fields[1];
        Assert.Equal(InputKind.Integer, count.Kind);
        Assert.True(count.Nullable);
        Assert.False(count.Required);
        Assert.Equal(InputKind.Text, run.Inputs.Single(i => i.Key == "job").Kind);
        Assert.Equal(1, handler.Requests.Count(r => r.PathAndQuery == "/api/authoring/v1/jobs/demo.report"));
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }
}
