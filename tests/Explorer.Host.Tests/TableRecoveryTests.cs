#pragma warning disable xUnit1051
using Aronia.Explorer.Core;
using Xunit;

namespace Explorer.Host.Tests;

public class TableRecoveryTests
{
    private static readonly string Schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));

    private static HttpResponseMessage List(Guid[] ids) => Reply.Json(Sample.Find([.. ids.Select(id => Sample.Summary(id, "article", "T"))]));

    private static bool IsList(HttpRequestMessage request) => request.RequestUri!.AbsolutePath == "/api/authoring/v1/entries";

    [Fact(Timeout = 20000)]
    public async Task ARefreshWorksAfterTheConnectionWasLost()
    {
        Guid[] ids = [.. Enumerable.Range(0, 20).Select(_ => Guid.NewGuid())];
        var down = true;
        var handler = Sample.Host(Schema, request => IsList(request) ? List(ids)
            : Volatile.Read(ref down) ? throw new HttpRequestException("host is down")
            : Reply.Json(Sample.Entry(Guid.Parse(request.RequestUri!.Segments[^1]), "article", """{"heading":"H"}""")));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal(Failure.Unreachable, table.Loading.Error?.Failure);

        Volatile.Write(ref down, false);
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Null(table.Loading.Error);
        Assert.Equal((20, 0), (table.Loading.Detailed, table.Loading.Failed));
    }

    [Fact(Timeout = 20000)]
    public async Task AnEntryThatStaysRateLimitedIsCountedAsFailed()
    {
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        var handler = Sample.Host(Schema, request => IsList(request) ? List(ids)
            : request.RequestUri!.AbsolutePath.EndsWith(ids[0].ToString(), StringComparison.Ordinal) ? Reply.Json("""{"detail":"slow down"}""", 429, ("Retry-After", "0"))
            : Reply.Json(Sample.Entry(ids[1], "article", """{"heading":"H"}""")));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal((1, 1), (table.Loading.Detailed, table.Loading.Failed));
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Equal((1, 1), (table.Loading.Detailed, table.Loading.Failed));
    }

    [Fact(Timeout = 20000)]
    public async Task AnEntryThatMovesBetweenPagesHasOneRow()
    {
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        var handler = Sample.Host(Schema, request => !IsList(request) ? Reply.Json(Sample.Entry(Guid.Parse(request.RequestUri!.Segments[^1]), "article", """{"heading":"H"}"""))
            : request.RequestUri!.Query.Contains("cursor=", StringComparison.Ordinal)
                ? Reply.Json(Sample.FindPage([Sample.Summary(ids[1], "article", "T"), Sample.Summary(ids[2], "article", "T")], null))
                : Reply.Json(Sample.FindPage([Sample.Summary(ids[0], "article", "T"), Sample.Summary(ids[1], "article", "T")], "c2")));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal((3, 3), (table.Count, table.Loading.Detailed));
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Equal((3, 3), (table.Count, table.Loading.Detailed));
    }
}
