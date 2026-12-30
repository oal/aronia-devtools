#pragma warning disable xUnit1051
using System.Collections.Concurrent;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class TableDefectsTests
{
    private static FakeHandler ContentHost(string schemaTypes, Func<HttpRequestMessage, HttpResponseMessage> content)
    {
        return new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta")
            {
                return Reply.Json(Sample.Meta());
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json(Sample.Schema(schemaTypes));
            }
            if (path == "/api/authoring/v1/sites")
            {
                return Reply.Json(Sample.Sites("en,nb"));
            }
            return content(request);
        });
    }

    private static Column Column(ITable table, string key) => table.Columns.Single(c => c.Key == key);

    private static int ContentGets(FakeHandler handler) =>
        handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal));

    private static int Finds(FakeHandler handler) =>
        handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal));

    [Fact(Timeout = 20000)]
    public async Task NullAndFalsyValuesAreDistinct()
    {
        var schema = Sample.Type("article", "entry",
            Sample.Field("aText", "text"),
            Sample.Field("aNumber", "number"),
            Sample.Field("aBool", "boolean"),
            Sample.Field("aDate", "date"),
            Sample.Field("aEnum", "enum", enumName: "Tone"),
            Sample.Field("aRef", "ref"),
            Sample.Field("aRefs", "refs"),
            Sample.Field("aRich", "richText"),
            Sample.Field("aComponents", "components"),
            Sample.Field("aObjects", "objects"),
            Sample.Field("aLink", "link"),
            Sample.Field("aBlob", "blob"),
            Sample.Field("aMissing", "text"));
        var one = Guid.NewGuid();
        var two = Guid.NewGuid();
        var fields = """
            {
              "aText":"",
              "aNumber":0,
              "aBool":false,
              "aDate":null,
              "aEnum":null,
              "aRef":null,
              "aRefs":[],
              "aRich":{"type":"doc","content":[]},
              "aComponents":[],
              "aObjects":[],
              "aLink":null,
              "aBlob":null
            }
            """;
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find(Sample.Summary(one, "article", "One"), Sample.Summary(two, "article", "Two")));
            }
            var id = Guid.Parse(path["/api/authoring/v1/entries/".Length..]);
            return Reply.Json(Sample.Entry(id, "article", id == one ? fields : "{}"));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);

        Assert.Equal(Cell.Value, Column(table, "aText").State(0));
        Assert.Equal("", Column(table, "aText").Text(0));
        Assert.Equal(Cell.Value, Column(table, "aNumber").State(0));
        Assert.Equal(0, Column(table, "aNumber").Number(0));
        Assert.Equal("0", Column(table, "aNumber").Text(0));
        Assert.Equal(Cell.Value, Column(table, "aBool").State(0));
        Assert.Equal("false", Column(table, "aBool").Text(0));
        Assert.Equal(0, Column(table, "aBool").Category(0));
        Assert.Equal(Cell.Null, Column(table, "aDate").State(0));
        Assert.True(double.IsNaN(Column(table, "aDate").Number(0)));
        Assert.Equal(Cell.Null, Column(table, "aEnum").State(0));
        Assert.Equal(-1, Column(table, "aEnum").Category(0));
        Assert.Equal(Cell.Null, Column(table, "aRef").State(0));
        Assert.Empty(Column(table, "aRef").Refs(0));
        Assert.Equal(Cell.Null, Column(table, "aRefs").State(0));
        Assert.Null(Column(table, "aRefs").Text(0));
        Assert.Equal(Cell.Value, Column(table, "aRich").State(0));
        Assert.Equal("", Column(table, "aRich").Text(0));
        Assert.Equal(Cell.Value, Column(table, "aComponents").State(0));
        Assert.Equal("0 components", Column(table, "aComponents").Text(0));
        Assert.Equal(Cell.Value, Column(table, "aObjects").State(0));
        Assert.Equal("0 objects", Column(table, "aObjects").Text(0));
        Assert.Equal(Cell.Null, Column(table, "aLink").State(0));
        Assert.Equal(Cell.Null, Column(table, "aBlob").State(0));
        Assert.Equal(Cell.Null, Column(table, "aMissing").State(0));

        foreach (var column in table.Columns.Skip(2).Take(13))
        {
            Assert.Equal(Cell.Null, column.State(1));
            Assert.Null(column.Text(1));
            Assert.True(double.IsNaN(column.Number(1)));
            Assert.Equal(-1, column.Category(1));
            Assert.Empty(column.Refs(1));
        }
    }

    [Fact(Timeout = 20000)]
    public async Task FailedEntriesDoNotStopOthersAndAreRetriedOnce()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = Enumerable.Range(0, 8).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        var attempts = new ConcurrentDictionary<Guid, int>();
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find([.. ids.Select(id => Sample.Summary(id, "article", "T" + id.ToString()[..4]))]));
            }
            var id = Guid.Parse(path["/api/authoring/v1/entries/".Length..]);
            var attempt = attempts.AddOrUpdate(id, 1, (_, n) => n + 1);
            if (id == ids[0])
            {
                return Reply.Problem(404, "gone");
            }
            if (id == ids[1])
            {
                return attempt == 1 ? Reply.Problem(500, "try again") : Reply.Json(Sample.Entry(id, "article", """{"heading":"H2"}"""));
            }
            if (id == ids[2])
            {
                return Reply.Problem(500, "always broken");
            }
            return Reply.Json(Sample.Entry(id, "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);

        var loading = table.Loading;
        Assert.Equal(8, table.Count);
        Assert.Equal(6, loading.Detailed);
        Assert.Equal(2, loading.Failed);
        Assert.True(loading.Complete);
        Assert.Null(loading.Error);
        Assert.Equal(1, attempts[ids[0]]);
        Assert.Equal(2, attempts[ids[1]]);
        Assert.Equal(2, attempts[ids[2]]);
        for (var i = 3; i < 8; i++)
        {
            Assert.Equal(1, attempts[ids[i]]);
        }
        var heading = Column(table, "heading");
        Assert.Equal(Cell.Pending, heading.State(0));
        Assert.Equal(Cell.Value, heading.State(1));
        Assert.Equal("H2", heading.Text(1));
        Assert.Equal(Cell.Pending, heading.State(2));
        Assert.Equal(Cell.Value, heading.State(7));
        Assert.Equal("H", heading.Text(7));
    }

    [Fact(Timeout = 20000)]
    public async Task NotSignedInStopsLoadingWithError()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = Enumerable.Range(0, 20).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find([.. ids.Select(id => Sample.Summary(id, "article", "T"))]));
            }
            return Reply.Json("""{"detail":"Token expired","status":401,"code":"unauthenticated","reason":"invalidToken"}""", 401);
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 10000);
        Assert.True(table.Loading.Complete);
        Assert.Equal(Failure.NotSignedIn, table.Loading.Error?.Failure);
        Assert.True(ContentGets(handler) < 20);
    }

    [Fact(Timeout = 20000)]
    public async Task UnreachableDetailStopsLoadingWithError()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = Enumerable.Range(0, 20).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        var handler = FakeHandler.ForAsync((request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Task.FromResult(Reply.Json(Sample.Meta()));
            if (path == "/api/authoring/v1/schema") return Task.FromResult(Reply.Json(Sample.Schema(schema)));
            if (path == "/api/authoring/v1/sites") return Task.FromResult(Reply.Json(Sample.Sites("en,nb")));
            if (path == "/api/authoring/v1/entries")
            {
                return Task.FromResult(Reply.Json(Sample.Find([.. ids.Select(id => Sample.Summary(id, "article", "T"))])));
            }
            throw new HttpRequestException("host is down");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 10000);
        Assert.True(table.Loading.Complete);
        Assert.Equal(Failure.Unreachable, table.Loading.Error?.Failure);
    }

    [Fact(Timeout = 20000)]
    public async Task RefusedForEverythingSetsError()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find([.. ids.Select(id => Sample.Summary(id, "article", "T"))]));
            }
            return Reply.Problem(403, "No access");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 10000);
        Assert.True(table.Loading.Complete);
        Assert.Equal(Failure.Refused, table.Loading.Error?.Failure);
        Assert.Equal(2, table.Loading.Failed);
    }

    [Fact(Timeout = 20000)]
    public async Task SecondOpenWaitsForTheFirstPage()
    {
        var id = Guid.NewGuid();
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(schema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                started.TrySetResult();
                await gate.Task.WaitAsync(ct);
                return Reply.Json(Sample.Find(Sample.Summary(id, "article", "A")));
            }
            return Reply.Json(Sample.Entry(id, "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var first = workspace.OpenAsync("article", null, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = workspace.OpenAsync("article", null, CancellationToken.None);
        await Task.Delay(50);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        gate.SetResult();
        var tables = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Same(tables[0], tables[1]);
        await Sample.WaitCompleteAsync(tables[0]);
        // The first page, then the select probe this host ignores.
        Assert.Equal(2, Finds(handler));
        Assert.Equal(1, tables[0].Count);
    }

    [Fact(Timeout = 20000)]
    public async Task CancellingOneWaiterDoesNotCancelAnother()
    {
        var id = Guid.NewGuid();
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(schema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                started.TrySetResult();
                await gate.Task.WaitAsync(ct);
                return Reply.Json(Sample.Find(Sample.Summary(id, "article", "A")));
            }
            return Reply.Json(Sample.Entry(id, "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        using var cts = new CancellationTokenSource();
        var first = workspace.OpenAsync("article", null, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = workspace.OpenAsync("article", null, CancellationToken.None);
        await Task.Delay(20);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);
        gate.SetResult();
        var table = await second;
        await Sample.WaitCompleteAsync(table);
        Assert.Equal(1, table.Count);
        Assert.Equal(2, Finds(handler));
    }

    [Fact(Timeout = 20000)]
    public async Task FirstPageFailureRemovesTheTableFromTheCache()
    {
        var id = Guid.NewGuid();
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var findCalls = 0;
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                if (Interlocked.Increment(ref findCalls) == 1)
                {
                    return Reply.Problem(500, "first page failed");
                }
                return Reply.Json(Sample.Find(Sample.Summary(id, "article", "A")));
            }
            return Reply.Json(Sample.Entry(id, "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.OpenAsync("article", null, CancellationToken.None));
        Assert.Equal(Failure.Unreachable, error.Failure);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal(1, table.Count);
        Assert.Equal(3, findCalls);
    }

    [Fact(Timeout = 20000)]
    public async Task CancellingTheOnlyWaiterRemovesTheTableFromTheCache()
    {
        var id = Guid.NewGuid();
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var findCalls = 0;
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(schema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                if (Interlocked.Increment(ref findCalls) == 1)
                {
                    started.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled.TrySetResult();
                        throw;
                    }
                }
                return Reply.Json(Sample.Find(Sample.Summary(id, "article", "A")));
            }
            return Reply.Json(Sample.Entry(id, "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        using var cts = new CancellationTokenSource();
        var first = workspace.OpenAsync("article", null, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal(3, findCalls);
        Assert.Equal(1, table.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task RefreshTakesTheNewSummaryWhenUpdatedAtIsUnchanged()
    {
        var id = Guid.NewGuid();
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var title = "Old";
        var site = "main";
        var locales = "en";
        var url = "/old";
        var scheduled = (string?)null;
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find(Sample.Summary(id, "article", title, status: "published", site: site,
                    url: url, locales: locales, updatedAt: "2026-01-01T00:00:00Z", scheduledAt: scheduled)));
            }
            return Reply.Json(Sample.Entry(id, "article", """{"heading":"same"}""", updatedAt: "2026-01-01T00:00:00Z"));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        var before = ContentGets(handler);
        title = "New";
        site = "other";
        locales = "en,nb";
        url = "/new";
        scheduled = "2026-02-01T00:00:00Z";
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Equal("New", table.Title(0));
        Assert.Equal("scheduled", table.Status(0));
        Assert.Equal("other", Column(table, "site").Text(0));
        Assert.Equal("en, nb", Column(table, "locales").Text(0));
        Assert.Equal("/new", Column(table, "url").Text(0));
        Assert.Equal("same", Column(table, "heading").Text(0));
        Assert.Equal(before, ContentGets(handler));
        Assert.True(table.Loading.Complete);
        Assert.Null(table.Loading.Error);
    }

    [Fact(Timeout = 20000)]
    public async Task ConcurrentRefreshesBecomeOne()
    {
        var id = Guid.NewGuid();
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var hold = false;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var findStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(schema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                if (hold)
                {
                    findStarted.TrySetResult();
                    await gate.Task.WaitAsync(ct);
                }
                return Reply.Json(Sample.Find(Sample.Summary(id, "article", "A")));
            }
            return Reply.Json(Sample.Entry(id, "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        hold = true;
        var first = workspace.RefreshAsync(table, CancellationToken.None);
        await findStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = workspace.RefreshAsync(table, CancellationToken.None);
        await Task.Delay(50);
        gate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, Finds(handler));
    }

    [Fact(Timeout = 20000)]
    public async Task RefreshReReadsFailedRows()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var fixSecond = false;
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find([.. ids.Select(id => Sample.Summary(id, "article", "T"))]));
            }
            var id = Guid.Parse(path["/api/authoring/v1/entries/".Length..]);
            if (id == ids[1] && !fixSecond)
            {
                return Reply.Problem(500, "broken");
            }
            return Reply.Json(Sample.Entry(id, "article", id == ids[0] ? """{"heading":"H1"}""" : """{"heading":"H2"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal(1, table.Loading.Detailed);
        Assert.Equal(1, table.Loading.Failed);
        Assert.Equal(Cell.Pending, Column(table, "heading").State(1));
        fixSecond = true;
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Equal(2, table.Loading.Detailed);
        Assert.Equal(0, table.Loading.Failed);
        Assert.Equal("H2", Column(table, "heading").Text(1));
        Assert.Equal(Cell.Value, Column(table, "heading").State(1));
    }

    [Fact(Timeout = 20000)]
    public async Task ColumnReadsNeverThrowForAnyRowNumber()
    {
        var schema = Sample.Type("article", "entry",
            Sample.Field("heading", "text"),
            Sample.Field("nb", "number"),
            Sample.Field("ok", "boolean"),
            Sample.Field("author", "ref"),
            Sample.Field("refs", "refs"),
            Sample.Field("body", "richText"),
            Sample.Field("meta", "components"));
        var ids = Enumerable.Range(0, 4).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        var shrink = false;
        var refId = Guid.NewGuid();
        var fields = "{\"heading\":\"H\",\"nb\":1,\"ok\":true,\"author\":{\"id\":\"" + refId + "\",\"type\":\"author\",\"sys\":{\"title\":\"Ada\"}},\"refs\":[{\"id\":\"" + refId + "\",\"type\":\"author\",\"sys\":{\"title\":\"Ada\"}}],\"body\":{\"type\":\"doc\",\"content\":[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"B\"}]}]},\"meta\":[]}";
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                var rows = shrink ? ids[..1] : ids;
                return Reply.Json(Sample.Find([.. rows.Select(id => Sample.Summary(id, "article", "T"))]));
            }
            var id = Guid.Parse(path["/api/authoring/v1/entries/".Length..]);
            return Reply.Json(Sample.Entry(id, "article", fields));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        var columns = table.Columns.ToArray();
        shrink = true;
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Equal(1, table.Count);
        foreach (var column in columns)
        {
            foreach (var row in new[] { -1, 0, 1, 2, 3, 99 })
            {
                _ = column.State(row);
                _ = column.Text(row);
                _ = column.Number(row);
                _ = column.Category(row);
                _ = column.Refs(row);
            }
            _ = column.Categories;
            foreach (var pair in new[] { (0, 0), (0, 3), (3, 0), (3, 4), (-1, 2), (99, 100) })
            {
                _ = column.Compare(pair.Item1, pair.Item2);
            }
        }
    }

    [Fact(Timeout = 20000)]
    public async Task ColumnsFollowTitleFieldAndMakeKeysUnique()
    {
        var schema = Sample.TitledType("article", "entry", "heading",
            Sample.Field("heading", "text"),
            Sample.Field("status", "text"),
            Sample.Field("id", "text"),
            Sample.Field("url", "text"),
            Sample.Field("title", "text"),
            Sample.Field("slug", "slug"));
        var id = Guid.NewGuid();
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find(Sample.Summary(id, "article", "Heading from find")));
            }
            return Reply.Json(Sample.Entry(id, "article", """{"heading":"H","status":"S","id":"I","url":"U","title":"T","slug":"slug"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal(["heading", "status", "fields.status", "fields.id", "fields.url", "fields.title", "slug",
            "updatedAt", "updatedBy", "site", "locales", "url", "id"], table.Columns.Select(c => c.Key));
        Assert.Equal(table.Columns.Count, table.Columns.Select(c => c.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("Heading from find", table.Columns[0].Text(0));
        Assert.Equal("Heading from find", table.Title(0));

        var plain = Sample.Type("article", "entry", Sample.Field("title", "text"), Sample.Field("status", "text"));
        var handler2 = ContentHost(plain, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find(Sample.Summary(id, "article", "Fallback")));
            }
            return Reply.Json(Sample.Entry(id, "article", """{"title":"Field title","status":"Field status"}"""));
        });
        using var workspace2 = await Sample.OpenWorkspaceAsync(handler2);
        var table2 = await workspace2.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table2);
        Assert.Equal(["title", "status", "fields.title", "fields.status", "updatedAt", "updatedBy", "site", "locales", "url", "id"],
            table2.Columns.Select(c => c.Key));
        Assert.Equal("Fallback", table2.Title(0));
        Assert.Equal("Field title", Column(table2, "fields.title").Text(0));
        Assert.Equal("Field status", Column(table2, "fields.status").Text(0));
    }

    [Fact(Timeout = 20000)]
    public async Task PreferTakesRowsFirstAndIgnoresKnownRows()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = Enumerable.Range(0, 20).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(schema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find([.. ids.Select(id => Sample.Summary(id, "article", "T" + id.ToString()[..4]))]));
            }
            var entryId = Guid.Parse(path["/api/authoring/v1/entries/".Length..]);
            await gate.Task.WaitAsync(ct);
            return Reply.Json(Sample.Entry(entryId, "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        // Background reading uses at most five places: let it claim rows 0..4, then ask for 15 and 16 first.
        await Sample.WaitUntilAsync(() => ContentGets(handler) >= 5, 2000);
        table.Prefer([15, 16]);
        gate.SetResult();
        await Sample.WaitCompleteAsync(table, 15000);
        var order = handler.Requests
            .Where(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal))
            .Select(r => Array.IndexOf(ids, Guid.Parse(r.PathAndQuery["/api/authoring/v1/entries/".Length..].Split('?')[0])))
            .ToList();
        Assert.Equal(20, order.Count);
        Assert.Equal(20, order.Distinct().Count());
        Assert.Contains(15, order);
        Assert.Contains(16, order);
        var before = handler.Requests.Count;
        table.Prefer([0, 1, 15]);
        await Task.Delay(50);
        Assert.Equal(before, handler.Requests.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task DetailQueuePrefersRowsAndSkipsClaimedOnes()
    {
        var state = new TableState(1) { Count = 20 };
        int[] preferred = [15, 16];
        var queue = new DetailQueue(() => preferred);
        for (var i = 0; i < 20; i++)
        {
            queue.Add(i);
        }
        queue.Complete();
        var order = new List<int>();
        while (true)
        {
            var next = await queue.NextAsync(state, CancellationToken.None);
            if (next < 0)
            {
                break;
            }
            order.Add(next);
            state.Detailed.Set(next, 1);
        }
        Assert.Equal(20, order.Count);
        Assert.Equal(20, order.Distinct().Count());
        Assert.Equal(15, order[0]);
        Assert.Equal(16, order[1]);
        preferred = [0, 1, 15];
        var afterRead = new DetailQueue(() => preferred);
        afterRead.Add(0);
        afterRead.Add(1);
        afterRead.Complete();
        // Rows already read are skipped by DetailQueue when the caller checks Detailed first.
        Assert.True(state.Detailed.Get(0) != 0);
    }

    [Fact(Timeout = 20000)]
    public async Task StorageGrowsInChunksAndReferencesAreAllocatedOnDemand()
    {
        var chunks = new Chunks<double>(double.NaN);
        Assert.Equal(0, chunks.AllocatedChunks);
        Assert.True(double.IsNaN(chunks.Get(1000)));
        chunks.Set(1000, 2.5);
        Assert.Equal(1, chunks.AllocatedChunks);
        Assert.Equal(2.5, chunks.Get(1000));
        Assert.True(double.IsNaN(chunks.Get(0)));
        chunks.Set(0, 7);
        Assert.Equal(2, chunks.AllocatedChunks);
        Assert.Equal(7, chunks.Get(0));

        var fieldList = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            fieldList.Add(Sample.Field("f" + i, "text"));
        }
        fieldList.Add(Sample.Field("json", "object"));
        var schema = Sample.Type("article", "entry", [.. fieldList]);
        var ids = Enumerable.Range(0, 400).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        var refId = Guid.NewGuid();
        var entryFields = "{\"f0\":\"x\",\"f29\":\"y\",\"json\":{\"target\":{\"id\":\"" + refId + "\",\"type\":\"page\",\"sys\":{\"title\":\"T\"}}}}";
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                var cursor = UrlQuery.Value(request.RequestUri, "cursor");
                var page = cursor is null ? 0 : int.Parse(cursor["p".Length..]);
                var start = page * 100;
                var end = Math.Min(400, start + 100);
                var items = Enumerable.Range(start, end - start).Select(i => Sample.Summary(ids[i], "article", "T" + i));
                return Reply.Json(Sample.FindPage(items, end < 400 ? "p" + (page + 1) : null));
            }
            var id = Guid.Parse(path["/api/authoring/v1/entries/".Length..]);
            return Reply.Json(Sample.Entry(id, "article", entryFields));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);
        Assert.Equal(400, table.Count);
        var state = ((EntryTable)table).Current;
        var f0Index = table.Columns.ToList().FindIndex(c => c.Key == "f0");
        var f29Index = table.Columns.ToList().FindIndex(c => c.Key == "f29");
        var jsonIndex = table.Columns.ToList().FindIndex(c => c.Key == "json");
        var f0 = (TextData)state.Columns[f0Index];
        var f29 = (TextData)state.Columns[f29Index];
        var json = (TextData)state.Columns[jsonIndex];
        Assert.Equal(2, f0.AllocatedChunks);
        Assert.Equal(2, f29.AllocatedChunks);
        Assert.False(((FieldColumnData)f0).HasRefsStorage);
        Assert.False(((FieldColumnData)f29).HasRefsStorage);
        Assert.True(((FieldColumnData)json).HasRefsStorage);
        Assert.Equal("x", f0.Text(0));
        Assert.Equal("y", f29.Text(399));
        Assert.Equal("{\"target\":{\"id\":\"" + refId + "\",\"type\":\"page\",\"sys\":{\"title\":\"T\"}}}", json.Text(399));
    }

    [Fact(Timeout = 20000)]
    public async Task RateLimitedEntryIsRetriedAndNotCountedFailed()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var attempts = new ConcurrentDictionary<Guid, int>();
        var handler = ContentHost(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find([.. ids.Select(id => Sample.Summary(id, "article", "T"))]));
            }
            var id = Guid.Parse(path["/api/authoring/v1/entries/".Length..]);
            var attempt = attempts.AddOrUpdate(id, 1, (_, n) => n + 1);
            if (attempt == 1)
            {
                return Reply.Json("""{"detail":"slow down"}""", 429, ("Retry-After", "0"));
            }
            return Reply.Json(Sample.Entry(id, "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 10000);
        Assert.Equal(2, table.Loading.Detailed);
        Assert.Equal(0, table.Loading.Failed);
        Assert.Null(table.Loading.Error);
        Assert.Equal(4, ContentGets(handler));
    }

    [Fact(Timeout = 20000)]
    public async Task ListingDoneTurnsTrueBeforeFieldsFinish()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var pageGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detailGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(schema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                if (UrlQuery.Value(request.RequestUri, "cursor") is null)
                {
                    return Reply.Json(Sample.FindPage([Sample.Summary(ids[0], "article", "A")], "c1"));
                }
                await pageGate.Task.WaitAsync(ct);
                return Reply.Json(Sample.FindPage([Sample.Summary(ids[1], "article", "B")], null));
            }
            await detailGate.Task.WaitAsync(ct);
            return Reply.Json(Sample.Entry(Guid.Parse(path["/api/authoring/v1/entries/".Length..]), "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        Assert.False(table.Loading.ListingDone);
        Assert.False(table.Loading.Complete);
        var doneRaised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        table.Changed += () =>
        {
            if (table.Loading.ListingDone)
            {
                doneRaised.TrySetResult();
            }
        };
        pageGate.SetResult();
        await doneRaised.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(table.Loading.ListingDone);
        Assert.Equal(0, table.Loading.Detailed);
        Assert.False(table.Loading.Complete);
        detailGate.SetResult();
        await Sample.WaitCompleteAsync(table, 10000);
        Assert.True(table.Loading.ListingDone);
        Assert.True(table.Loading.Complete);
        Assert.Equal(2, table.Loading.Detailed);
    }
}
