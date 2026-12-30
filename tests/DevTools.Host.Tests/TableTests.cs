#pragma warning disable xUnit1051
using System.Diagnostics;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class TableTests
{
    private static readonly string ArticleSchema = Sample.Type("article", "entry", Sample.Field("heading", "text"), Sample.Field("body", "richText"));

    private static FakeHandler PagedHost(string schemaTypes, Func<string?, string> findPage, Func<Guid, string?>? entry = null)
    {
        return new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path switch
            {
                "/api/authoring/v1/meta" => Reply.Json(Sample.Meta()),
                "/api/authoring/v1/schema" => Reply.Json(Sample.Schema(schemaTypes)),
                "/api/authoring/v1/sites" => Reply.Json(Sample.Sites("en,nb")),
                "/api/authoring/v1/entries" => Reply.Json(findPage(UrlQuery.Value(request.RequestUri, "cursor"))),
                _ when path.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal) =>
                    Reply.Json(entry?.Invoke(Guid.Parse(path["/api/authoring/v1/entries/".Length..]))
                        ?? """{"id":"00000000-0000-0000-0000-000000000000","fields":{}}"""),
                _ => Reply.Problem(404, "not found"),
            };
        });
    }

    [Fact(Timeout = 20000)]
    public async Task ListsPagesInOrderAndFillsFields()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var handler = PagedHost(ArticleSchema,
            cursor => cursor switch
            {
                null => Sample.FindPage([Sample.Summary(a, "article", "Title A"), Sample.Summary(b, "article", "Title B")], "c1"),
                "c1" => Sample.FindPage([Sample.Summary(c, "article", "Title C")], null),
                _ => Sample.Find(),
            },
            id => Sample.Entry(id, "article", "{\"heading\":\"Heading " + id + "\",\"body\":{\"type\":\"doc\",\"content\":[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"Body\"}]}]}}"));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);

        Assert.Equal(3, table.Count);
        Assert.Equal([a, b, c], Enumerable.Range(0, 3).Select(table.Id));
        Assert.Equal(["Title A", "Title B", "Title C"], Enumerable.Range(0, 3).Select(table.Title));
        Assert.Equal(1, table.RowOf(b));
        Assert.Null(table.RowOf(Guid.NewGuid()));
        Assert.Equal(["title", "status", "heading", "body", "updatedAt", "updatedBy", "site", "locales", "url", "id"],
            table.Columns.Select(c => c.Key));
        Assert.Equal("Heading " + a, table.Columns[2].Text(0));
        Assert.Equal("Body", table.Columns[3].Text(0));
        var loading = table.Loading;
        Assert.Equal(3, loading.Listed);
        Assert.Equal(3, loading.Detailed);
        Assert.True(loading.Complete);
        Assert.False(loading.Truncated);
        Assert.Null(loading.Error);
        // The first page, the select probe that this host ignores, and the second page.
        Assert.Equal(3, handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal)));
        Assert.Equal(3, handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal)));
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task FieldCellsArePendingUntilTheEntryIsRead()
    {
        var id = Guid.NewGuid();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A gate on the entry GET, using the async handler factory.
        var gated = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(ArticleSchema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries") return Reply.Json(Sample.Find(Sample.Summary(id, "article", "Title")));
            await release.Task.WaitAsync(ct);
            return Reply.Json(Sample.Entry(id, "article", """{"heading":"Late"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(gated);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        var heading = table.Columns.Single(c => c.Key == "heading");
        Assert.Equal(Cell.Value, table.Columns[0].State(0));
        Assert.Equal(Cell.Value, table.Columns[1].State(0));
        Assert.Equal(Cell.Pending, heading.State(0));
        Assert.Null(heading.Text(0));
        release.SetResult();
        await Sample.WaitCompleteAsync(table);
        Assert.Equal(Cell.Value, heading.State(0));
        Assert.Equal("Late", heading.Text(0));
    }

    [Fact(Timeout = 20000)]
    public async Task StopsAt20000WithTruncated()
    {
        const int total = 20050;
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = Enumerable.Range(0, total).Select(i => new Guid(i + 1, 0, 0, [0, 0, 0, 0, 0, 0, 0, 0])).ToArray();
        var handler = PagedHost(schema, cursor =>
        {
            var page = cursor is null ? 0 : int.Parse(cursor["p".Length..]);
            var start = page * 100;
            var end = Math.Min(total, start + 100);
            var items = Enumerable.Range(start, end - start)
                .Select(i => Sample.Summary(ids[i], "article", "Title " + i, updatedAt: "2026-01-01T00:00:00Z"));
            return Sample.FindPage(items, end < total ? "p" + (page + 1) : null);
        }, id => """{"fields":{"heading":"h"}}""");
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 120000);
        var loading = table.Loading;
        Assert.Equal(20000, table.Count);
        Assert.Equal(20000, loading.Listed);
        Assert.Equal(20000, loading.Detailed);
        Assert.True(loading.Complete);
        Assert.True(loading.ListingDone);
        Assert.True(loading.Truncated);
        Assert.Null(loading.Error);
        Assert.Equal(201, handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal)));
        Assert.Equal(20000, handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal)));
    }

    [Fact(Timeout = 20000)]
    public async Task FailedPageKeepsRowsAndSetsError()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var failing = FakeHandler.ForAsync((request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Task.FromResult(Reply.Json(Sample.Meta()));
            if (path == "/api/authoring/v1/schema") return Task.FromResult(Reply.Json(Sample.Schema(ArticleSchema)));
            if (path == "/api/authoring/v1/sites") return Task.FromResult(Reply.Json(Sample.Sites("en,nb")));
            if (path == "/api/authoring/v1/entries")
            {
                return Task.FromResult(UrlQuery.Value(request.RequestUri, "cursor") is null
                    ? Reply.Json(Sample.FindPage([Sample.Summary(a, "article", "A"), Sample.Summary(b, "article", "B")], "c1"))
                    : Reply.Problem(500, "Page failed"));
            }
            return Task.FromResult(Reply.Json(Sample.Entry(Guid.Parse(path["/api/authoring/v1/entries/".Length..]), "article", """{"heading":"H"}""")));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(failing);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        var loading = table.Loading;
        Assert.Equal(2, table.Count);
        Assert.Equal(2, loading.Detailed);
        Assert.True(loading.Complete);
        Assert.False(loading.Truncated);
        Assert.NotNull(loading.Error);
        Assert.Equal(Failure.Unreachable, loading.Error!.Failure);
        Assert.Equal("Page failed", loading.Error.Message);
        Assert.Equal(3, failing.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal)));
    }

    [Fact(Timeout = 20000)]
    public async Task RefreshReReadsOnlyChangedAndNewRowsAndDropsDeleted()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var d = Guid.NewGuid();
        var c = Guid.NewGuid();
        var rows = new List<(Guid Id, string Title, string Heading, string UpdatedAt)>
        {
            (a, "A", "a1", "2026-01-03T00:00:00Z"),
            (b, "B", "b1", "2026-01-02T00:00:00Z"),
            (d, "D", "d1", "2026-01-01T00:00:00Z"),
        };
        var handler = PagedHost(ArticleSchema,
            _ => Sample.Find([.. rows.Select(r => Sample.Summary(r.Id, "article", r.Title, updatedAt: r.UpdatedAt))]),
            id => rows.FirstOrDefault(r => r.Id == id) is { Id: var found } && found != Guid.Empty
                ? Sample.Entry(id, "article", "{\"heading\":" + Sample.Json(rows.First(r => r.Id == id).Heading) + "}", updatedAt: rows.First(r => r.Id == id).UpdatedAt)
                : null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        var titleColumn = table.Columns[0];
        var headingColumn = table.Columns.Single(col => col.Key == "heading");
        Assert.Equal("a1", headingColumn.Text(0));
        var before = handler.Requests.Count;
        rows = [(c, "C", "c1", "2026-01-05T00:00:00Z"), (a, "A2", "a2", "2026-01-04T00:00:00Z"), (d, "D", "d1", "2026-01-01T00:00:00Z")];
        var changed = 0;
        table.Changed += () => Interlocked.Increment(ref changed);
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Equal(3, table.Count);
        Assert.Equal([c, a, d], Enumerable.Range(0, 3).Select(table.Id));
        Assert.Null(table.RowOf(b));
        Assert.Equal(1, table.RowOf(a));
        Assert.Equal("A2", titleColumn.Text(1));
        Assert.Equal("c1", headingColumn.Text(0));
        Assert.Equal("a2", headingColumn.Text(1));
        Assert.Equal("D", titleColumn.Text(2));
        Assert.Equal("d1", headingColumn.Text(2));
        Assert.True(changed >= 1);
        var newRequests = handler.Requests.Skip(before).ToList();
        var getPaths = newRequests.Where(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal)).Select(r => r.PathAndQuery).ToList();
        Assert.Equal(2, getPaths.Count);
        Assert.Contains(getPaths, p => p.Contains(a.ToString()));
        Assert.Contains(getPaths, p => p.Contains(c.ToString()));
        Assert.DoesNotContain(getPaths, p => p.Contains(b.ToString()));
        Assert.DoesNotContain(getPaths, p => p.Contains(d.ToString()));
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task RefreshWithoutChangesMakesNoEntryReads()
    {
        var a = Guid.NewGuid();
        var handler = PagedHost(ArticleSchema,
            _ => Sample.Find(Sample.Summary(a, "article", "A")),
            id => Sample.Entry(id, "article", """{"heading":"H"}"""));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        var before = handler.Requests.Count;
        await workspace.RefreshAsync(table, CancellationToken.None);
        var added = handler.Requests.Skip(before).ToList();
        Assert.DoesNotContain(added, r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal));
        Assert.Single(added);
        Assert.Equal(1, table.Count);
        Assert.Equal("H", table.Columns.Single(c => c.Key == "heading").Text(0));
    }

    [Fact(Timeout = 20000)]
    public async Task CallerTokenCancellationAfterFirstPageDoesNotStopLoading()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var cts = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(ArticleSchema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(UrlQuery.Value(request.RequestUri, "cursor") is null
                    ? Sample.FindPage([Sample.Summary(ids[0], "article", "A")], "c1")
                    : Sample.FindPage([Sample.Summary(ids[1], "article", "B"), Sample.Summary(ids[2], "article", "C")], null));
            }
            await release.Task.WaitAsync(ct);
            return Reply.Json(Sample.Entry(Guid.Parse(path["/api/authoring/v1/entries/".Length..]), "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, cts.Token);
        cts.Cancel();
        release.SetResult();
        await Sample.WaitCompleteAsync(table);
        Assert.Equal(3, table.Count);
        Assert.Equal(3, table.Loading.Detailed);
        Assert.Equal(0, table.Loading.Failed);
        Assert.True(table.Loading.Complete);
        Assert.Null(table.Loading.Error);
    }

    [Fact(Timeout = 20000)]
    public async Task DisposeStopsWork()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(ArticleSchema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(UrlQuery.Value(request.RequestUri, "cursor") is null
                    ? Sample.FindPage([Sample.Summary(ids[0], "article", "A")], "c1")
                    : Sample.FindPage([], null));
            }
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Reply.Problem(500, "unreachable");
        });
        var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        workspace.Dispose();
        await Task.Delay(100);
        var count = handler.Requests.Count;
        await Task.Delay(100);
        Assert.Equal(count, handler.Requests.Count);
        Assert.InRange(handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal)), 1, 3);
    }

    [Fact(Timeout = 20000)]
    public async Task MapsHostStatusesToTheContract()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var handler = PagedHost(ArticleSchema,
            _ => Sample.Find(
                Sample.Summary(ids[0], "article", "P", status: "published"),
                Sample.Summary(ids[1], "article", "C", status: "changed"),
                Sample.Summary(ids[2], "article", "D", status: "unpublished"),
                Sample.Summary(ids[3], "article", "S", status: "published", scheduledAt: "2026-02-01T00:00:00Z")),
            id => Sample.Entry(id, "article", """{"heading":"H"}"""));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal(["published", "changed", "draft", "scheduled"], Enumerable.Range(0, 4).Select(table.Status));
        var status = table.Columns.Single(c => c.Key == "status");
        Assert.Equal(["published", "changed", "draft", "scheduled"], status.Categories);
        Assert.Equal([0, 1, 2, 3], Enumerable.Range(0, 4).Select(status.Category));
    }

    [Fact(Timeout = 20000)]
    public async Task EveryColumnKindHasItsValue()
    {
        var refId = Guid.NewGuid();
        var refOne = Guid.NewGuid();
        var refTwo = Guid.NewGuid();
        var linkId = Guid.NewGuid();
        var nestedId = Guid.NewGuid();
        var rich = new string('x', 600);
        var fields = """
            {
              "aText":"Hello",
              "aSlug":"hello",
              "aEnum":"tip",
              "aBool":true,
              "aNumber":42.5,
              "aDate":"2026-05-06",
              "aRef":{"id":"@REF@","type":"author","sys":{"title":"Ada","url":null,"locale":"en"}},
              "aRefs":[{"id":"@ONE@","type":"author","sys":{"title":"One"}},{"id":"@TWO@","type":"author","sys":{"title":"Two"}}],
              "aRich":{"type":"doc","attrs":{"schemaVersion":1},"content":[{"type":"paragraph","content":[{"type":"text","text":"@RICH@"}]}]},
              "aObj":{"label":"x","target":{"kind":"internal","ref":{"id":"@LINK@","type":"page","sys":{"title":"Target"}},"url":"/t"}},
              "aObjects":[{"key":"k","fields":{"a":"b"}}],
              "aComponents":[{"key":"c1","type":"callout","fields":{"ref":{"id":"@NESTED@","type":"author","sys":{"title":"Nested"}}}}],
              "aLink":{"kind":"external","href":"https://example.com/x","url":"https://example.com/x"},
              "aBlob":{"name":"pic.png","mediaType":"image/png","size":123,"width":10,"height":20,"sha256":"abc"}
            }
            """
            .Replace("@REF@", refId.ToString())
            .Replace("@ONE@", refOne.ToString())
            .Replace("@TWO@", refTwo.ToString())
            .Replace("@LINK@", linkId.ToString())
            .Replace("@NESTED@", nestedId.ToString())
            .Replace("@RICH@", rich);
        var schema = Sample.Type("article", "entry",
            Sample.Field("aText", "text"),
            Sample.Field("aSlug", "slug"),
            Sample.Field("aEnum", "enum", enumName: "Tone"),
            Sample.Field("aBool", "boolean"),
            Sample.Field("aNumber", "number"),
            Sample.Field("aDate", "date"),
            Sample.Field("aRef", "ref"),
            Sample.Field("aRefs", "refs"),
            Sample.Field("aRich", "richText"),
            Sample.Field("aObj", "object"),
            Sample.Field("aObjects", "objects"),
            Sample.Field("aComponents", "components"),
            Sample.Field("aLink", "link"),
            Sample.Field("aBlob", "blob"),
            Sample.Field("aMissing", "text"));
        var handler = PagedHost(schema,
            _ => Sample.Find(Sample.Summary(refId, "article", "Row")),
            _ => Sample.Entry(refId, "article", fields));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal(["title", "status", "aText", "aSlug", "aEnum", "aBool", "aNumber", "aDate", "aRef", "aRefs", "aRich",
            "aObj", "aObjects", "aComponents", "aLink", "aBlob", "aMissing", "updatedAt", "updatedBy", "site", "locales", "url", "id"],
            table.Columns.Select(c => c.Key));
        Assert.Equal([ColumnKind.Text, ColumnKind.Status, ColumnKind.Text, ColumnKind.Text, ColumnKind.Enum, ColumnKind.Boolean,
            ColumnKind.Number, ColumnKind.Date, ColumnKind.Ref, ColumnKind.Refs, ColumnKind.Rich, ColumnKind.Json, ColumnKind.Json,
            ColumnKind.Json, ColumnKind.Text, ColumnKind.Json, ColumnKind.Text, ColumnKind.Date, ColumnKind.Text, ColumnKind.Text,
            ColumnKind.Text, ColumnKind.Text, ColumnKind.Id], table.Columns.Select(c => c.Kind));
        var col = table.Columns.ToDictionary(c => c.Key);
        Assert.Equal("Hello", col["aText"].Text(0));
        Assert.Equal("hello", col["aSlug"].Text(0));
        Assert.Equal("tip", col["aEnum"].Text(0));
        Assert.Equal(["note", "tip"], col["aEnum"].Categories);
        Assert.Equal(1, col["aEnum"].Category(0));
        Assert.Equal("true", col["aBool"].Text(0));
        Assert.Equal(["false", "true"], col["aBool"].Categories);
        Assert.Equal(1, col["aBool"].Category(0));
        Assert.Equal(42.5, col["aNumber"].Number(0));
        Assert.Equal("42.5", col["aNumber"].Text(0));
        Assert.Equal(new DateTimeOffset(2026, 5, 6, 0, 0, 0, TimeSpan.Zero).UtcTicks, col["aDate"].Number(0));
        Assert.Equal("2026-05-06", col["aDate"].Text(0));
        Assert.Equal("Ada", col["aRef"].Text(0));
        Assert.Equal("Ada", col["aRef"].Categories!.Single());
        Assert.Equal(0, col["aRef"].Category(0));
        var single = Assert.Single(col["aRef"].Refs(0));
        Assert.Equal(new EntryRef(refId, "author", "Ada"), single);
        var many = col["aRefs"].Refs(0);
        Assert.Equal(2, many.Count);
        Assert.Equal(new EntryRef(refOne, "author", "One"), many[0]);
        Assert.Equal("One, Two", col["aRefs"].Text(0));
        var richText = col["aRich"].Text(0)!;
        Assert.Equal(500, richText.Length);
        Assert.EndsWith("…", richText);
        Assert.StartsWith("xxx", richText);
        Assert.Contains(col["aObj"].Refs(0), r => r == new EntryRef(linkId, "page", "Target"));
        Assert.Equal("1 objects", col["aObjects"].Text(0));
        Assert.Equal("1 component: callout", col["aComponents"].Text(0));
        Assert.Contains(col["aComponents"].Refs(0), r => r == new EntryRef(nestedId, "author", "Nested"));
        Assert.Equal("https://example.com/x", col["aLink"].Text(0));
        Assert.Equal("pic.png (image/png)", col["aBlob"].Text(0));
        Assert.Equal(Cell.Null, col["aMissing"].State(0));
        Assert.Null(col["aMissing"].Text(0));
        Assert.Equal(Cell.Value, col["aText"].State(0));
    }

    [Fact(Timeout = 20000)]
    public async Task ReadsFieldsInTheChosenLocale()
    {
        var id = Guid.NewGuid();
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text", localized: true));
        var handler = PagedHost(schema,
            _ => Sample.Find(Sample.Summary(id, "article", "Hei", locale: "nb", locales: "nb")),
            _ => Sample.Entry(id, "article", """{"heading":"Hei"}""", locale: "nb", locales: "nb"));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", "nb", CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal("nb", table.Locale);
        Assert.True(table.Type.Fields.Single().Localized);
        Assert.Equal("Hei", table.Columns.Single(c => c.Key == "heading").Text(0));
        Assert.Contains(handler.Requests, r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal)
            && UrlQuery.Value(new Uri("https://example.com" + r.PathAndQuery), "locale") == "nb");
        Assert.All(handler.Requests.Where(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal)),
            r => Assert.Equal("nb", UrlQuery.Value(new Uri("https://example.com" + r.PathAndQuery), "locale")));
    }

    [Fact(Timeout = 20000)]
    public async Task ChangedIsThrottledToTenPerSecondAndRaisedAtTheEnd()
    {
        var rows = Enumerable.Range(0, 120).Select(_ => Guid.NewGuid()).ToArray();
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(ArticleSchema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.FindPage(rows.Select(id => Sample.Summary(id, "article", "T")), null));
            }
            await Task.Delay(10, ct);
            return Reply.Json(Sample.Entry(Guid.Parse(path["/api/authoring/v1/entries/".Length..]), "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        var watch = Stopwatch.StartNew();
        var times = new List<long>();
        table.Changed += () =>
        {
            lock (times)
            {
                times.Add(watch.ElapsedMilliseconds);
            }
        };
        await Sample.WaitCompleteAsync(table);
        List<long> recorded;
        lock (times)
        {
            recorded = [.. times];
        }
        Assert.True(recorded.Count >= 2, $"expected several updates, got {recorded.Count}");
        for (var i = 1; i < recorded.Count - 1; i++)
        {
            Assert.True(recorded[i] - recorded[i - 1] >= 90, $"updates {recorded[i - 1]} and {recorded[i]} were too close in [{string.Join(",", recorded)}]");
        }
        Assert.True(table.Loading.Complete);
    }

    [Fact(Timeout = 20000)]
    public async Task RefreshKeepsCategoriesForUnchangedRows()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var refA = Guid.NewGuid();
        var refC = Guid.NewGuid();
        var schema = Sample.Type("article", "entry",
            Sample.Field("tone", "enum", enumName: "Tone"),
            Sample.Field("author", "ref"));
        var entries = new Dictionary<Guid, (string Tone, Guid Ref, string Title)>
        {
            [a] = ("tip", refA, "Ada"),
            [b] = ("note", refA, "Ada"),
        };
        var rows = new List<Guid> { a, b };
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(schema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find([.. rows.Select(id => Sample.Summary(id, "article", "T" + id.ToString()[..4]))]));
            }
            var entryId = Guid.Parse(path["/api/authoring/v1/entries/".Length..]);
            var entry = entries[entryId];
            return Reply.Json(Sample.Entry(entryId, "article",
                "{\"tone\":\"" + entry.Tone + "\",\"author\":{\"id\":\"" + entry.Ref + "\",\"type\":\"author\",\"sys\":{\"title\":\"" + entry.Title + "\"}}}"));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        rows = [a, c];
        entries[c] = ("tip", refC, "Cleo");
        await workspace.RefreshAsync(table, CancellationToken.None);
        var tone = table.Columns.Single(col => col.Key == "tone");
        var author = table.Columns.Single(col => col.Key == "author");
        Assert.Equal(["note", "tip"], tone.Categories);
        Assert.Equal("tip", tone.Text(0));
        Assert.Equal(tone.Categories!.ToList().IndexOf("tip"), tone.Category(0));
        Assert.Equal("Ada", author.Text(0));
        Assert.Equal(author.Categories!.ToList().IndexOf("Ada"), author.Category(0));
        Assert.Equal("tip", tone.Text(1));
        Assert.Equal("Cleo", author.Text(1));
        Assert.Contains("Cleo", author.Categories!);
    }
}
