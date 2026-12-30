#pragma warning disable xUnit1051
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class SelectTests
{
    private static readonly string Schema = Sample.Type("article", "entry",
        Sample.Field("heading", "text"),
        Sample.Field("summary", "text"));

    private static int FindRequests(FakeHandler handler) =>
        handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal));

    private static int EntryRequests(FakeHandler handler) =>
        handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal));

    private static int SelectRequests(FakeHandler handler) =>
        handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal)
            && UrlQuery.Value(new Uri(Sample.Base + r.PathAndQuery.TrimStart('/')), "select") is not null);

    private static List<FakeEntry> Many(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new FakeEntry(
            new Guid(i + 1, 0, 0, new byte[8]),
            "{\"heading\":" + Sample.Json("Heading " + i) + ",\"summary\":" + Sample.Json("Summary " + i) + "}",
            "Title " + i))];

    private static Column Column(ITable table, string key) => table.Columns.Single(c => c.Key == key);

    [Fact(Timeout = 20000)]
    public async Task NewHostLists250EntriesInAHandfulOfRequests()
    {
        var host = new FakeHost(Schema, Many(250));
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);

        Assert.Equal(250, table.Count);
        Assert.Equal(250, table.Loading.Detailed);
        Assert.Equal(0, table.Loading.Failed);
        Assert.True(table.Loading.Complete);
        Assert.True(table.Loading.ListingDone);
        Assert.False(table.Loading.Truncated);
        Assert.Null(table.Loading.Error);
        var heading = Column(table, "heading");
        Assert.Equal("Heading 0", heading.Text(0));
        Assert.Equal("Heading 249", heading.Text(249));
        Assert.Equal(Cell.Value, heading.State(249));

        var finds = FindRequests(host.Handler);
        Assert.InRange(finds, 1, 5);
        Assert.Equal(0, EntryRequests(host.Handler));
        Assert.All(host.Handler.Requests, r => Assert.Equal("GET", r.Method));
        var listed = host.Handler.Requests.Where(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal)).ToList();
        Assert.Null(UrlQuery.Value(new Uri(Sample.Base + listed[0].PathAndQuery.TrimStart('/')), "select"));
        Assert.All(listed.Skip(1), r => Assert.Equal("*", UrlQuery.Value(new Uri(Sample.Base + r.PathAndQuery.TrimStart('/')), "select")));
    }

    [Fact(Timeout = 20000)]
    public async Task ShortPagesBySizeAreFollowedToTheEnd()
    {
        var host = new FakeHost(Schema, Many(7), maxPage: 1);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);

        Assert.Equal(7, table.Count);
        Assert.Equal(7, table.Loading.Detailed);
        Assert.True(table.Loading.Complete);
        Assert.True(table.Loading.ListingDone);
        Assert.Null(table.Loading.Error);
        var heading = Column(table, "heading");
        for (var row = 0; row < 7; row++)
        {
            Assert.Equal("Heading " + row, heading.Text(row));
            Assert.Equal(Cell.Value, heading.State(row));
        }
        // One plain preview, then one selected page per entry: every selected page was shorter than limit.
        Assert.Equal(8, FindRequests(host.Handler));
        Assert.Equal(0, EntryRequests(host.Handler));

        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Equal(7, table.Count);
        Assert.Equal(7, table.Loading.Detailed);
        Assert.Equal(0, EntryRequests(host.Handler));
    }

    [Theory(Timeout = 20000)]
    [InlineData(FakeSelectMode.Refused)]
    [InlineData(FakeSelectMode.Ignored)]
    public async Task OldHostsDecideOncePerConnectionAndFallBackToEntryReads(FakeSelectMode mode)
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"))
            + "," + Sample.Type("note", "entry", Sample.Field("heading", "text"));
        var articles = Enumerable.Range(0, 5).Select(i => new FakeEntry(
            new Guid(i + 1, 0, 0, new byte[8]),
            "{\"heading\":" + Sample.Json("A" + i) + "}",
            "Article " + i)).ToList();
        var notes = Enumerable.Range(0, 3).Select(i => new FakeEntry(
            new Guid(i + 101, 0, 0, new byte[8]),
            "{\"heading\":" + Sample.Json("N" + i) + "}",
            "Note " + i,
            Type: "note")).ToList();
        var host = new FakeHost(schema, [.. articles, .. notes], select: mode);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);

        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);
        Assert.Equal(5, table.Count);
        Assert.Equal(5, table.Loading.Detailed);
        Assert.Null(table.Loading.Error);
        Assert.Equal("A4", Column(table, "heading").Text(4));
        Assert.Equal(1, SelectRequests(host.Handler));
        Assert.Equal(5, EntryRequests(host.Handler));

        var notesTable = await workspace.OpenAsync("note", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(notesTable, 15000);
        Assert.Equal(3, notesTable.Count);
        Assert.Equal(3, notesTable.Loading.Detailed);
        Assert.Equal("N2", Column(notesTable, "heading").Text(2));
        // The answer about select was kept for the workspace: no second probe on the next table.
        Assert.Equal(1, SelectRequests(host.Handler));
        Assert.Equal(8, EntryRequests(host.Handler));
    }

    [Theory(Timeout = 20000)]
    [InlineData("400")]
    [InlineData("401")]
    [InlineData("429")]
    [InlineData("500")]
    public async Task OtherRefusalsDoNotSwitchANewHostToTheSlowWay(string kind)
    {
        var entries = Many(3);
        var host = new FakeHost(Schema, entries);
        var limited = true;
        var first = 0;
        host.Intercept = request =>
        {
            if (UrlQuery.Value(request.RequestUri!, "select") is null)
            {
                return null;
            }
            var attempt = Interlocked.Increment(ref first);
            if (kind == "429")
            {
                return Volatile.Read(ref limited)
                    ? Reply.Json("""{"detail":"slow down"}""", 429, ("Retry-After", "0"))
                    : null;
            }
            if (attempt != 1)
            {
                return null;
            }
            return kind switch
            {
                "400" => Reply.Usage("The input for 'entries.find' is invalid: /locale 'locale' isn't a property here", "/locale", "'locale' isn't a property here"),
                "401" => Reply.Json("""{"code":"unauthenticated","reason":"invalidToken","detail":"Token expired"}""", 401),
                _ => Reply.Problem(500, "Boom"),
            };
        };
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler, delay: (_, _) => Task.CompletedTask);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);
        Assert.NotNull(table.Loading.Error);
        Assert.Equal(0, table.Loading.Detailed);
        Assert.Equal(0, EntryRequests(host.Handler));

        Volatile.Write(ref limited, false);
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Null(table.Loading.Error);
        Assert.Equal(3, table.Loading.Detailed);
        Assert.Equal("Heading 2", Column(table, "heading").Text(2));
        Assert.Equal(0, EntryRequests(host.Handler));
        Assert.True(first >= 1);
    }

    [Fact(Timeout = 20000)]
    public async Task FirstRowsShowBeforeSelectedFieldsArrive()
    {
        var host = new FakeHost(Schema, Many(2));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            if (UrlQuery.Value(request.RequestUri!, "select") is not null)
            {
                selectStarted.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }
            return host.Handle(request);
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await selectStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, table.Count);
        Assert.Equal("Title 0", table.Title(0));
        Assert.Equal(Cell.Pending, Column(table, "heading").State(0));
        // The window asks for the rows it shows as soon as they are there. Their fields are on the way, so nothing reads them one by one.
        table.Prefer([0, 1]);
        await Task.Delay(100);
        Assert.Equal(0, EntryRequests(handler));
        var first = handler.Requests.First(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal));
        Assert.Null(UrlQuery.Value(new Uri(Sample.Base + first.PathAndQuery.TrimStart('/')), "select"));

        gate.SetResult();
        await Sample.WaitCompleteAsync(table, 10000);
        Assert.Equal(2, table.Loading.Detailed);
        Assert.Equal(0, EntryRequests(handler));
        Assert.Equal("Heading 0", Column(table, "heading").Text(0));
        Assert.Equal("Heading 1", Column(table, "heading").Text(1));
    }

    [Fact(Timeout = 20000)]
    public async Task RefreshOnANewHostKeepsRowsAndNeedsNoEntryReads()
    {
        var a = new Guid(1, 0, 0, new byte[8]);
        var b = new Guid(2, 0, 0, new byte[8]);
        var c = new Guid(3, 0, 0, new byte[8]);
        var d = new Guid(4, 0, 0, new byte[8]);
        var host = new FakeHost(Schema, [
            new FakeEntry(a, """{"heading":"a1"}""", "A", UpdatedAt: "2026-01-03T00:00:00Z"),
            new FakeEntry(b, """{"heading":"b1"}""", "B", UpdatedAt: "2026-01-02T00:00:00Z"),
            new FakeEntry(d, """{"heading":"d1"}""", "D", UpdatedAt: "2026-01-01T00:00:00Z"),
        ]);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);
        Assert.Equal("a1", Column(table, "heading").Text(0));
        var headingRequests = FindRequests(host.Handler);

        host.Entries = [
            new FakeEntry(c, """{"heading":"c1"}""", "C", UpdatedAt: "2026-01-05T00:00:00Z"),
            new FakeEntry(a, """{"heading":"a2"}""", "A2", UpdatedAt: "2026-01-04T00:00:00Z"),
            new FakeEntry(d, """{"heading":"d1"}""", "D", UpdatedAt: "2026-01-01T00:00:00Z"),
        ];
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Equal(3, table.Count);
        Assert.Equal([c, a, d], Enumerable.Range(0, 3).Select(table.Id));
        Assert.Null(table.RowOf(b));
        Assert.Equal(1, table.RowOf(a));
        Assert.Equal("A2", table.Title(1));
        Assert.Equal("c1", Column(table, "heading").Text(0));
        Assert.Equal("a2", Column(table, "heading").Text(1));
        Assert.Equal("d1", Column(table, "heading").Text(2));
        Assert.Equal(3, table.Loading.Detailed);
        Assert.Equal(0, EntryRequests(host.Handler));
        Assert.Equal(headingRequests + 1, FindRequests(host.Handler));
        var last = host.Handler.Requests.Last(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries?", StringComparison.Ordinal));
        Assert.Equal("*", UrlQuery.Value(new Uri(Sample.Base + last.PathAndQuery.TrimStart('/')), "select"));
    }

    [Fact(Timeout = 20000)]
    public async Task RateLimitedPageIsRetriedOnANewHost()
    {
        var host = new FakeHost(Schema, Many(5));
        var first = 0;
        host.Intercept = request =>
        {
            if (UrlQuery.Value(request.RequestUri!, "select") is not null && Interlocked.Increment(ref first) == 1)
            {
                return Reply.Json("""{"detail":"slow down"}""", 429, ("Retry-After", "0"));
            }
            return null;
        };
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler, delay: (_, _) => Task.CompletedTask);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);
        Assert.Null(table.Loading.Error);
        Assert.Equal(5, table.Count);
        Assert.Equal(5, table.Loading.Detailed);
        Assert.Equal(0, EntryRequests(host.Handler));
        Assert.Equal(2, SelectRequests(host.Handler));
    }

    [Fact(Timeout = 20000)]
    public async Task LostConnectionOnANewHostKeepsRowsAndRefreshWorks()
    {
        var host = new FakeHost(Schema, Many(5), maxPage: 2);
        var down = true;
        host.Intercept = request =>
        {
            if (Volatile.Read(ref down) && UrlQuery.Value(request.RequestUri!, "cursor") == "2"
                && UrlQuery.Value(request.RequestUri!, "select") is not null)
            {
                throw new HttpRequestException("host is down");
            }
            return null;
        };
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);
        Assert.Equal(Failure.Unreachable, table.Loading.Error?.Failure);
        Assert.Equal(2, table.Count);
        Assert.Equal(2, table.Loading.Detailed);

        Volatile.Write(ref down, false);
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Null(table.Loading.Error);
        Assert.Equal(5, table.Count);
        Assert.Equal(5, table.Loading.Detailed);
        Assert.Equal(0, EntryRequests(host.Handler));
    }

    [Fact(Timeout = 20000)]
    public async Task EntryThatMovesBetweenPagesHasOneRowOnANewHost()
    {
        var id0 = new Guid(1, 0, 0, new byte[8]);
        var id1 = new Guid(2, 0, 0, new byte[8]);
        var id2 = new Guid(3, 0, 0, new byte[8]);
        var host = new FakeHost(Schema, [
            new FakeEntry(id0, """{"heading":"H0"}""", "T0"),
            new FakeEntry(id1, """{"heading":"H1"}""", "T1"),
            new FakeEntry(id1, """{"heading":"H1"}""", "T1"),
            new FakeEntry(id2, """{"heading":"H2"}""", "T2"),
        ], maxPage: 2);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);
        Assert.Equal(3, table.Count);
        Assert.Equal(3, table.Loading.Detailed);
        Assert.Equal(0, EntryRequests(host.Handler));
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Equal(3, table.Count);
        Assert.Equal(3, table.Loading.Detailed);
        Assert.Equal(0, EntryRequests(host.Handler));
    }

    [Fact(Timeout = 20000)]
    public async Task CancellingTheOnlyWaiterOnANewHostRemovesTheTable()
    {
        var host = new FakeHost(Schema, Many(1));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 1;
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/entries"
                && Interlocked.Exchange(ref first, 0) == 1)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return host.Handle(request);
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        using var cts = new CancellationTokenSource();
        var opening = workspace.OpenAsync("article", null, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 15000);
        Assert.Equal(1, table.Count);
        Assert.Equal(1, table.Loading.Detailed);
        Assert.Equal("Heading 0", Column(table, "heading").Text(0));
        Assert.Equal(0, EntryRequests(handler));
    }

    [Fact(Timeout = 20000)]
    public async Task RowsColumnsReferencesLoadingAndQueriesAreTheSameBothWays()
    {
        var schema = Sample.Type("article", "entry",
            Sample.Field("heading", "text"),
            Sample.Field("tone", "enum", enumName: "Tone"),
            Sample.Field("words", "number"),
            Sample.Field("featured", "boolean"),
            Sample.Field("date", "date"),
            Sample.Field("author", "ref"),
            Sample.Field("tags", "refs"),
            Sample.Field("body", "richText"),
            Sample.Field("email", "text"));
        var e1 = new Guid(1, 0, 0, new byte[8]);
        var e2 = new Guid(2, 0, 0, new byte[8]);
        var e3 = new Guid(3, 0, 0, new byte[8]);
        string Ref(Guid id, string type, string title) =>
            "{\"id\":\"" + id + "\",\"type\":\"" + type + "\",\"sys\":{\"title\":\"" + title + "\"}}";
        string Body(string text) =>
            "{\"type\":\"doc\",\"content\":[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"" + text + "\"}]}]}";
        var f1 = "{\"heading\":\"Alpha\",\"tone\":\"tip\",\"words\":1200,\"featured\":true,\"date\":\"2026-05-06\","
            + "\"author\":" + Ref(e2, "author", "Author Two") + ",\"tags\":[" + Ref(e3, "tag", "Tag Three") + "],"
            + "\"body\":" + Body("Alpha body") + "}";
        var f2 = "{\"heading\":\"Beta\",\"tone\":\"note\",\"words\":400,\"featured\":false,\"date\":\"2026-04-05\","
            + "\"author\":" + Ref(e1, "author", "Author One") + ",\"body\":" + Body("Beta body")
            + ",\"email\":\"ada@example.com\"}";
        var f3 = "{\"heading\":\"Gamma\",\"tone\":\"tip\",\"words\":2000,\"featured\":true,\"date\":\"2026-03-04\","
            + "\"body\":" + Body("Gamma body") + "}";
        var entries = new[]
        {
            new FakeEntry(e1, f1, "Alpha", "published", "2026-01-03T00:00:00Z", Withheld: "[\"email\"]"),
            new FakeEntry(e2, f2, "Beta", "changed", "2026-01-02T00:00:00Z"),
            new FakeEntry(e3, f3, "Gamma", "unpublished", "2026-01-01T00:00:00Z"),
        };
        var snapshots = new Dictionary<FakeSelectMode, string>();
        foreach (var mode in new[] { FakeSelectMode.Supported, FakeSelectMode.Ignored, FakeSelectMode.Refused })
        {
            var host = new FakeHost(schema, entries, select: mode);
            using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
            var table = await workspace.OpenAsync("article", null, CancellationToken.None);
            await Sample.WaitCompleteAsync(table, 15000);
            Assert.True(table.Loading.Complete);
            Assert.Null(table.Loading.Error);
            if (mode != FakeSelectMode.Supported)
            {
                Assert.True(EntryRequests(host.Handler) > 0);
            }
            else
            {
                Assert.Equal(0, EntryRequests(host.Handler));
            }
            snapshots[mode] = Snapshot(table);
        }
        Assert.Contains("email=Null", snapshots[FakeSelectMode.Supported]);
        Assert.Equal(snapshots[FakeSelectMode.Supported], snapshots[FakeSelectMode.Ignored]);
        Assert.Equal(snapshots[FakeSelectMode.Supported], snapshots[FakeSelectMode.Refused]);
    }

    private static string Snapshot(ITable table)
    {
        var sb = new StringBuilder();
        foreach (var column in table.Columns)
        {
            sb.Append(column.Key).Append(':').Append(column.Kind)
                .Append(':').Append(string.Join(",", (column.Categories ?? []).Order(StringComparer.Ordinal)))
                .Append('\n');
        }
        var loading = table.Loading;
        sb.Append("loading ").Append(loading.Listed).Append(' ').Append(loading.Detailed).Append(' ')
            .Append(loading.Complete).Append(' ').Append(loading.Truncated).Append(' ')
            .Append(loading.ListingDone).Append(' ').Append(loading.Failed).Append(' ')
            .Append(loading.Error?.Failure).Append('\n');
        for (var row = 0; row < table.Count; row++)
        {
            sb.Append("row ").Append(row).Append(' ').Append(table.Id(row)).Append(' ')
                .Append(table.Title(row)).Append(' ').Append(table.Status(row)).Append(' ')
                .Append(table.RowOf(table.Id(row))).Append('\n');
            foreach (var column in table.Columns)
            {
                var category = column.Category(row) is var index and >= 0 && column.Categories is { } categories
                    ? categories[index]
                    : null;
                sb.Append(column.Key).Append('=').Append(column.State(row)).Append('|')
                    .Append(column.Text(row)).Append('|')
                    .Append(column.Number(row).ToString("R", CultureInfo.InvariantCulture)).Append('|')
                    .Append(category).Append('|')
                    .Append(string.Join(";", column.Refs(row).Select(r => $"{r.Id}/{r.Type}/{r.Title}")))
                    .Append('\n');
            }
        }
        foreach (var query in new[] { "tone:tip sort:-words", "Alpha", "words>1000 status:changed,draft" })
        {
            var result = Query.Run(table, query);
            sb.Append("query ").Append(query).Append(" = ")
                .Append(string.Join(",", result.Rows)).Append('/')
                .Append(string.Join(",", result.Words)).Append('/')
                .Append(result.Sort?.Key).Append('/').Append(result.Descending).Append('/')
                .Append(result.Error).Append('/').Append(result.Pending).Append('\n');
        }
        return sb.ToString();
    }

    [Theory(Timeout = 120000)]
    [InlineData(FakeSelectMode.Supported)]
    [InlineData(FakeSelectMode.Ignored)]
    [InlineData(FakeSelectMode.Refused)]
    public async Task OneThousandEntriesNewAndOldHosts(FakeSelectMode mode)
    {
        var host = new FakeHost(Schema, Many(1000), select: mode);
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var watch = Stopwatch.StartNew();
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table, 110000);
        watch.Stop();

        Assert.Equal(1000, table.Count);
        Assert.Equal(1000, table.Loading.Detailed);
        Assert.Equal(0, table.Loading.Failed);
        Assert.True(table.Loading.Complete);
        Assert.False(table.Loading.Truncated);
        Assert.Null(table.Loading.Error);
        Assert.Equal("Heading 999", Column(table, "heading").Text(999));
        var finds = FindRequests(host.Handler);
        var gets = EntryRequests(host.Handler);
        if (mode == FakeSelectMode.Supported)
        {
            Assert.InRange(finds, 1, 12);
            Assert.Equal(0, gets);
        }
        else
        {
            Assert.Equal(11, finds);
            Assert.Equal(1000, gets);
        }
        Console.WriteLine($"1,000 entries, {mode}: {finds} find requests, {gets} entry requests, {watch.ElapsedMilliseconds} ms");
    }
}
