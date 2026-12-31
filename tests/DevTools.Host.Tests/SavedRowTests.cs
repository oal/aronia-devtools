#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>One row after a save, without reading the list again, and who else has the entry open.</summary>
public class SavedRowTests
{
    private const string Api = "/api/authoring/v1/";
    private static readonly Guid One = new("0195f3a2-5b1c-7d2e-8f3a-000000000001"), Two = new("0195f3a2-5b1c-7d2e-8f3a-000000000002");

    /// <summary>A host with one text, one number and one reference in each of two entries.</summary>
    private sealed class Little
    {
        public string Fields = """{"heading":"Old","words":10,"author":{"id":"0195f3a2-5b1c-7d2e-8f3a-000000000009","type":"author","sys":{"title":"Ada"}}}""", Title = "Old", Leases = "[]";
        public bool Selects = true;
        public Func<string, Task>? Before;
        public readonly List<string> Paths = [];
        private static readonly string Article = Sample.TitledType("article", "page", "heading", Sample.Field("heading", "text", true), Sample.Field("words", "number"), Sample.Field("author", "ref"));

        public FakeHandler Handler => FakeHandler.ForAsync(async (request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery[Api.Length..];
            lock (Paths) { Paths.Add(path); }
            // What the host reads before the wait is what it answers after it.
            var (fields, title, leases) = (Fields, Title, Leases);
            if (Before is { } wait) { await wait(path); }
            if (path == "meta") { return Reply.Json(Sample.Meta()); }
            if (path == "schema") { return Reply.Json(Sample.Schema(Article)); }
            if (path == "sites") { return Reply.Json(Sample.Sites("en,nb")); }
            if (path.StartsWith("entries?", StringComparison.Ordinal))
            {
                if (path.Contains("select", StringComparison.Ordinal) && !Selects) { return Reply.SelectRefused(); }
                var with = path.Contains("select", StringComparison.Ordinal);
                return Reply.Json(Sample.Find(Sample.Summary(One, "article", title, fields: with ? fields : null), Sample.Summary(Two, "article", "Two", fields: with ? """{"heading":"Two","words":2,"author":null}""" : null)));
            }
            if (path.Contains("/diff", StringComparison.Ordinal)) { return Reply.Json("""{"parts":[]}"""); }
            if (path.StartsWith("entries/", StringComparison.Ordinal))
            {
                return path.Contains(One.ToString(), StringComparison.Ordinal)
                    ? Reply.Json(Sample.Entry(One, "article", fields, "changed", title).Replace("\"sys\":{", $"\"sys\":{{\"leases\":{leases},", StringComparison.Ordinal))
                    : Reply.Json(Sample.Entry(Two, "article", """{"heading":"Two","words":2,"author":null}""", title: "Two"));
            }
            return Reply.Json("""{"items":[],"next":null}""");
        });

        public int Lists { get { lock (Paths) { return Paths.Count(p => p.StartsWith("entries?", StringComparison.Ordinal)); } } }
    }

    private static string Row(ITable t, Guid id)
    {
        var row = t.RowOf(id)!.Value;
        string Cell(string key) => t.Columns.First(c => c.Key == key) is var c && c.State(row) == Aronia.DevTools.Core.Cell.Value ? c.Text(row)! : c.State(row).ToString();
        return $"{t.Title(row)} {Cell("words")} {Cell("author")} {t.Status(row)}";
    }

    [Fact(Timeout = 20000)]
    public async Task ARowShowsWhatWasSavedWithoutAnotherRequest()
    {
        var host = new Little();
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        Assert.Equal("Old 10 Ada published", Row(table, One));
        (host.Title, host.Fields) = ("New", """{"heading":"New","words":null,"author":null}""");
        var entry = await workspace.GetAsync(One, null, CancellationToken.None);
        var (before, told) = (host.Lists, 0);
        table.Changed += () => Interlocked.Increment(ref told);
        table.Saved(entry);
        Assert.Equal("New Null Null changed", Row(table, One));
        Assert.Equal("Two 2 Null published", Row(table, Two));
        Assert.Empty(table.Columns.First(c => c.Key == "author").Refs(table.RowOf(One)!.Value));
        Assert.Equal(-1, table.Columns.First(c => c.Key == "author").Category(table.RowOf(One)!.Value));
        Assert.Equal(before, host.Lists);
        await Sample.WaitUntilAsync(() => Volatile.Read(ref told) > 0);
        Assert.Equal(2, table.Loading.Detailed);
    }

    [Fact(Timeout = 20000)]
    public async Task ARefreshThatBeganBeforeTheSaveKeepsTheNewValues()
    {
        var host = new Little();
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously), go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Before = async path => { if (path.StartsWith("entries?", StringComparison.Ordinal)) { asked.TrySetResult(); await go.Task; } };
        var refresh = workspace.RefreshAsync(table, CancellationToken.None);
        await asked.Task;
        (host.Title, host.Fields) = ("New", """{"heading":"New","words":11,"author":null}""");
        table.Saved(await workspace.GetAsync(One, null, CancellationToken.None));
        go.SetResult();
        await refresh;
        Assert.Equal("New 11 Null changed", Row(table, One));
        // The next refresh asks the host again, so what somebody else did since is shown.
        (host.Title, host.Fields) = ("Newer", """{"heading":"Newer","words":12,"author":null}""");
        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.StartsWith("Newer 12", Row(table, One), StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task AnAnswerOnItsWayDoesNotBringTheOldValuesBack()
    {
        var host = new Little { Selects = false };
        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously), go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 0;
        host.Before = async path => { if (path.StartsWith("entries/" + One, StringComparison.Ordinal) && !path.Contains("diff", StringComparison.Ordinal) && Interlocked.Increment(ref first) == 1) { asked.TrySetResult(); await go.Task; } };
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await asked.Task;
        (host.Title, host.Fields) = ("New", """{"heading":"New","words":11,"author":null}""");
        table.Saved(await workspace.GetAsync(One, null, CancellationToken.None));
        go.SetResult();
        await Sample.WaitCompleteAsync(table);
        Assert.Equal("New 11 Null changed", Row(table, One));
        Assert.Equal(2, table.Loading.Detailed);
    }

    [Fact(Timeout = 20000)]
    public async Task WhoHasTheDraftOpenIsSaid()
    {
        static string Lease(string name, string id, string client, string locale, string? layer) =>
            $$"""{"locale":"{{locale}}","layer":{{(layer is null ? "null" : $"\"{layer}\"")}},"actor":{"kind":"user","id":"{{id}}","client":"{{client}}"},"name":"{{name}}","since":"2026-01-02T03:04:05Z","expiresAt":"2026-01-02T04:04:05Z"}""";
        var host = new Little { Leases = $"[{Lease("Ada", "u1", "aronia-admin", "en", null)},{Lease("Ada", "u1", "claude", "en", null)},{Lease("Kari", "u2", "aronia-admin", "en", null)},{Lease("Ola", "u3", "aronia-admin", "nb", null)},{Lease("Per", "u4", "aronia-admin", "en", Two.ToString())}]" };
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var entry = await workspace.GetAsync(One, "en", CancellationToken.None);
        Assert.Equal(["Ada True", "Another program of yours (claude) False", "Kari False"], entry.Open.Select(o => $"{o.Name} {o.You}"));
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), entry.Open[0].Since);
    }
}
