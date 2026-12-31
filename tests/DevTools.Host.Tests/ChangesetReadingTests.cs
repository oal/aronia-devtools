#pragma warning disable xUnit1051
using System.Globalization;
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>Content read through a changeset, against a host that answers as a real one did when it was asked by hand.</summary>
public class ChangesetReadingTests
{
    private static readonly Guid Spring = new("0195f3b0-1a2b-7c3d-8e4f-000000000001"), Autumn = new("0195f3b0-1a2b-7c3d-8e4f-000000000002");
    private const string Api = "/api/authoring/v1/";
    private const string Defaults = """{"heading":null,"words":null}""";
    private static readonly string Article = Sample.TitledType("article", "page", "heading", Sample.Field("heading", "text"), Sample.Field("words", "number"));

    private static Guid Id(int n) => new($"0195f3a2-5b1c-7d2e-8f3a-{n:d12}");

    /// <summary>An entry with what is live, what the shared draft has, and what the changeset has.</summary>
    private sealed class Item(int n)
    {
        public Guid Id { get; } = ChangesetReadingTests.Id(n);
        public (string Title, int Words)? Live, Shared, Own;
        public string LiveAt = "2026-01-01T00:00:00Z", OwnAt = "2026-02-01T00:00:00Z";
    }

    private sealed class Changesets
    {
        public List<Item> Items { get; init; } = [];
        public Dictionary<Guid, string> States { get; } = new() { [Spring] = "open", [Autumn] = "in_review" };
        public string Entries { get; set; } = "[]";
        public string Find { get; set; } = "changeset";
        public bool ListsFinished { get; set; } = true;
        public bool Selects { get; set; } = true;
        public bool FiltersDrafts { get; set; } = true;
        public string? Refused { get; set; }
        public Func<HttpRequestMessage, Task>? Before { get; set; }
        public FakeHandler Handler { get; }

        public Changesets() => Handler = FakeHandler.ForAsync(async (request, _) =>
        {
            if (Before is { } wait) { await wait(request); }
            return Answer(request);
        });

        public List<string> Paths => [.. Handler.Requests.Select(r => r.PathAndQuery)];
        public List<string> Reads => [.. Paths.Where(p => p.StartsWith(Api + "entries/", StringComparison.Ordinal))];
        public List<string> Lists => [.. Paths.Where(p => p.StartsWith(Api + "entries?", StringComparison.Ordinal))];

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath[Api.Length..];
            Guid? changeset = UrlQuery.Value(uri, "changeset") is { } text ? Guid.Parse(text) : null;
            if (changeset is { } asked && !States.ContainsKey(asked)) { return Gone(asked); }
            switch (path)
            {
                case "meta": return Reply.Json(Sample.Meta());
                case "schema": return Reply.Json(Sample.Schema(Article));
                case "sites": return Reply.Json(Sample.Sites("en,nb"));
                case "access":
                    var all = new[] { "entries.find", "entries.get", "changesets.list", "changesets.get", "entries.update", "entries.publish", "entries.delete", "entries.unpublish" };
                    return Reply.Json($$"""{"scopes":["*"],"operations":[{{string.Join(",", all.Where(n => n != Refused).Select(Sample.Json))}}]}""");
                case "operations":
                    return Reply.Json("{\"items\":[" + string.Join(",",
                        Operation("entries.find", "entries", Find), Operation("entries.get", "entries/{entry}", Find),
                        Operation("changesets.list", "changesets", ListsFinished ? "finished" : "limit"), Operation("changesets.get", "changesets/{changeset}", "changeset"),
                        Operation("entries.update", "entries/{entry}", "changeset", "write"), Operation("entries.publish", "entries/{entry}/publish", "entry", "publish"),
                        Operation("entries.delete", "entries/{entry}/delete", "changeset", "write"), Operation("entries.unpublish", "entries/{entry}/unpublish", "changeset", "publish")) + "],\"next\":null}");
                case "entries": return List(uri, changeset);
                case "changesets":
                    return Reply.Json("{\"items\":[" + string.Join(",", States.Where(s => UrlQuery.Value(uri, "finished") != "false" || s.Value is not ("published" or "abandoned"))
                        .Select(s => Changeset(s.Key, s.Value))) + "],\"next\":null}");
            }
            if (path.StartsWith("changesets/", StringComparison.Ordinal))
            {
                var id = Guid.Parse(path["changesets/".Length..]);
                return States.TryGetValue(id, out var state) ? Reply.Json(Changeset(id, state, Entries)) : Gone(id);
            }
            var parts = path.Split('/');
            var item = Items.FirstOrDefault(i => i.Id == Guid.Parse(parts[1]));
            if (parts.Length > 2)
            {
                return Reply.Json(parts[2] == "diff" ? """{"parts":[{"locale":null,"changes":[{"path":"words","before":1,"after":2}]}]}""" : """{"items":[],"next":null}""");
            }
            if (item is null || (changeset is null && item is { Live: null, Shared: null })) { return Problem("entry", "There is no such entry."); }
            var (values, status, revision) = View(item, changeset);
            return Reply.Json(Sample.Entry(item.Id, "article", values is { } v ? Fields(v) : Defaults, status, values?.Title, locales: values is null ? "" : "en")
                .Replace("\"revision\":1", $"\"revision\":{revision}", StringComparison.Ordinal));
        }

        private static ((string Title, int Words)?, string Status, int Revision) View(Item i, Guid? changeset) =>
            changeset is not null ? i.Own is { } own ? (own, i.Live is null ? "unpublished" : "changed", 4) : i.Live is { } live ? (live, "published", 3) : (null, "unpublished", 0)
            : i.Shared is { } shared ? (shared, i.Live is null ? "unpublished" : "changed", 2) : (i.Live, "published", 1);

        private HttpResponseMessage List(Uri uri, Guid? changeset)
        {
            var drafts = UrlQuery.Value(uri, "status") == "draft";
            if (drafts && !FiltersDrafts) { return Reply.Usage("'status' isn't a property here", "/status"); }
            var select = UrlQuery.Value(uri, "select") is not null;
            if (select && !Selects) { return Reply.SelectRefused(); }
            var shown = Items.Where(i => changeset is not null || i.Live is not null || i.Shared is not null).Where(i => !drafts || i.Live is null).ToList();
            var from = int.Parse(UrlQuery.Value(uri, "cursor") ?? "0", CultureInfo.InvariantCulture);
            var items = shown.Skip(from).Take(100).Select(i =>
            {
                var (values, status, _) = View(i, changeset);
                var layer = changeset is not null && values is null && i.Shared is not null;
                // The summary is the shared draft's, and the fields are the changeset's.
                var title = layer ? i.Shared!.Value.Title : values?.Title;
                var summary = Sample.Summary(i.Id, "article", title, status, updatedAt: i.LiveAt, fields: select ? values is { } v ? Fields(v) : Defaults : null);
                if (changeset is not null && i.Own is not null) { summary = summary.Replace($"\"lastEdit\":{{\"at\":\"{i.LiveAt}\"", $"\"lastEdit\":{{\"at\":\"{i.OwnAt}\"", StringComparison.Ordinal); }
                return summary[..^1] + $",\"layer\":{(layer ? "\"shared\"" : "null")}}}";
            });
            return Reply.Json(Sample.FindPage(items, from + 100 < shown.Count ? (from + 100).ToString(CultureInfo.InvariantCulture) : null));
        }

        private static string Fields((string Title, int Words) v) => $$"""{"heading":{{Sample.Json(v.Title)}},"words":{{v.Words}}}""";
        private static string Operation(string name, string path, string input, string effect = "read") =>
            $$$$"""{"name":"{{{{name}}}}","effect":"{{{{effect}}}}","scope":"content:read","summary":"x","dryRun":{{{{(effect == "read" ? "false" : "true")}}}},"http":{"method":"{{{{(effect == "read" ? "GET" : "POST")}}}}","path":"/api/authoring/v1/{{{{path}}}}"},"input":{"type":"object","properties":{"entry":{"type":"string"},"{{{{input}}}}":{"type":"string"} } } }""";
        private static string Changeset(Guid id, string state, string? entries = null) =>
            $$$"""{"id":"{{{id}}}","title":"{{{(id == Spring ? "Spring" : "")}}}","kind":"named","state":"{{{state}}}","owner":{"kind":"user","id":"{{{(id == Spring ? "u1" : "u2")}}}","name":"Kari","client":"claude"},"updatedAt":"2026-03-01T10:00:00Z"{{{(entries is null ? "" : ",\"entries\":" + entries)}}}}""";
        private static HttpResponseMessage Gone(Guid id) => Problem("changeset", $"There is no changeset '{id}'.");
        private static HttpResponseMessage Problem(string reason, string detail) =>
            Reply.Json($$"""{"type":"urn:aronia:problem:not_found","title":"Not found","status":404,"code":"not_found","reason":"{{reason}}","detail":{{Sample.Json(detail)}}}""", 404);
    }

    private static Changesets Three() => new()
    {
        Items =
        [
            new(1) { Live = ("Live", 10) }, new(2) { Live = ("Live before", 20), Own = ("Changed here", 21) },
            new(3) { Shared = ("Only drafted", 30) }, new(4) { Own = ("Made here", 40) },
        ],
    };

    private static async Task<ITable> OpenAsync(Workspace workspace, Guid? changeset, string? locale = null)
    {
        var table = await workspace.OpenAsync("article", locale, CancellationToken.None, changeset);
        await Sample.WaitCompleteAsync(table);
        return table;
    }

    private static string Row(ITable t, int n) { var row = t.RowOf(Id(n))!.Value; return $"{t.Title(row)} {t.Columns.First(c => c.Key == "words").Text(row) ?? t.Columns.First(c => c.Key == "words").State(row).ToString()} {t.FromSharedDraft(row)}"; }

    [Theory(Timeout = 20000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATableShowsWhatTheChangesetHasAndTheSharedDraftWhereItHasNothing(bool selects)
    {
        var host = Three();
        host.Selects = selects;
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);

        var through = await OpenAsync(workspace, Spring, "en");
        Assert.Equal(["Live 10 False", "Changed here 21 False", "Only drafted 30 True", "Made here 40 False"], Enumerable.Range(1, 4).Select(n => Row(through, n)));
        Assert.All(host.Lists, p => Assert.Contains($"changeset={Spring}", p, StringComparison.Ordinal));
        // Only the entry that the changeset has nothing of is read outside it.
        Assert.Equal([Id(3)], host.Reads.Where(p => !p.Contains("changeset=", StringComparison.Ordinal)).Select(p => Guid.Parse(p[(Api + "entries/").Length..].Split('?')[0])));

        var normal = await OpenAsync(workspace, null, "en");
        Assert.NotSame(through, normal);
        Assert.Equal(3, normal.Count);
        Assert.Equal("Live before 20 False", Row(normal, 2));
        Assert.All(host.Handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task ManyEntriesOfTheSharedDraftDontTakeARequestEach()
    {
        var host = new Changesets { Items = [.. Enumerable.Range(1, 450).Select(n => n % 3 == 0 ? new Item(n) { Live = ("Live", n) } : new Item(n) { Shared = ("Draft", n) })] };
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await OpenAsync(workspace, Spring);
        Assert.All(Enumerable.Range(1, 450), n => Assert.Equal(n % 3 == 0 ? $"Live {n} False" : $"Draft {n} True", Row(table, n)));
        Assert.Equal(450, table.Loading.Detailed);
        Assert.Empty(host.Reads);
        Assert.Equal(1 + 5 + 3, host.Lists.Count);

        await workspace.RefreshAsync(table, CancellationToken.None);
        Assert.Equal("Draft 1 True", Row(table, 1));
        Assert.Equal(450, table.Loading.Detailed);
        Assert.Empty(host.Reads);
    }

    [Fact(Timeout = 20000)]
    public async Task AHostThatCantFilterDraftsIsReadEntryByEntry()
    {
        var host = new Changesets { FiltersDrafts = false, Items = [.. Enumerable.Range(1, 30).Select(n => new Item(n) { Shared = ("Draft", n) })] };
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await OpenAsync(workspace, Spring);
        Assert.All(Enumerable.Range(1, 30), n => Assert.Equal($"Draft {n} True", Row(table, n)));
        Assert.Equal(30, host.Reads.Count);
    }

    /// <summary>A real host leaves updatedAt alone when a changeset's draft is saved.</summary>
    [Fact(Timeout = 20000)]
    public async Task ARefreshSeesAnEditInTheChangesetByItsLastEdit()
    {
        var host = Three();
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await OpenAsync(workspace, Spring);
        var (item, drafted) = (host.Items[1], host.Items[2]);
        (item.Own, item.OwnAt) = (("Changed again", 22), "2026-02-02T00:00:00Z");
        // Added to the changeset: another view of the entry, with the same times.
        (drafted.Own, drafted.OwnAt) = (("Taken in", 31), drafted.LiveAt);

        await workspace.RefreshAsync(table, CancellationToken.None);

        Assert.Equal("Changed again 22 False", Row(table, 2));
        Assert.Equal("Taken in 31 False", Row(table, 3));
    }

    [Fact(Timeout = 20000)]
    public async Task AnEntryIsReadThroughTheChangesetWithItsDiffAndReferences()
    {
        var host = Three();
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var detail = await workspace.GetAsync(Id(2), "en", CancellationToken.None, Spring);
        Assert.Equal(("Changed here", "changed", false), (detail.Title, detail.Status, detail.FromSharedDraft));
        await workspace.ReferencesAsync(Id(2), CancellationToken.None, Spring);
        Assert.Equal(3, host.Reads.Count);
        Assert.All(host.Reads, p => Assert.Contains($"changeset={Spring}", p, StringComparison.Ordinal));
        Assert.Equal("Made here", (await workspace.GetAsync(Id(4), null, CancellationToken.None, Spring)).Title);
    }

    [Fact(Timeout = 20000)]
    public async Task AnEntryTheChangesetHasNothingOfShowsTheSharedDraftAndSaysSo()
    {
        var host = Three();
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var detail = await workspace.GetAsync(Id(3), "en", CancellationToken.None, Spring);
        Assert.True(detail.FromSharedDraft);
        Assert.Equal("Only drafted", detail.Title);
        Assert.Equal("30", detail.Fields.Single(f => f.Key == "words").Text);
        Assert.Contains("Only drafted", detail.Json, StringComparison.Ordinal);
        Assert.DoesNotContain("changeset", host.Reads.Single(p => p.Contains("/diff", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.False((await workspace.GetAsync(Id(3), "en", CancellationToken.None)).FromSharedDraft);
    }

    /// <summary>A button must not act on the shared draft while a changeset is on the screen, nor with a revision of another view.</summary>
    [Fact(Timeout = 20000)]
    public async Task ButtonsNameTheChangesetOrAreLeftOut()
    {
        var host = Three();
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        async Task<List<OperationAction>> Offered(int n, Guid? changeset) => [.. (await workspace.GetAsync(Id(n), "en", CancellationToken.None, changeset)).Actions.OfType<OperationAction>()];

        var own = await Offered(2, Spring);
        Assert.Equal(["Update", "Unpublish", "Delete"], own.Select(a => a.Label));
        Assert.All(own, a => Assert.Contains($"\"changeset\":\"{Spring}\"", a.Call.Json, StringComparison.Ordinal));
        Assert.Contains("\"baseRevision\":4", own[0].Call.Json, StringComparison.Ordinal);
        Assert.Equal(["Delete"], (await Offered(3, Spring)).Select(a => a.Label));

        var normal = await Offered(3, null);
        Assert.Contains("Publish", normal.Select(a => a.Label));
        Assert.All(normal, a => Assert.DoesNotContain("changeset", a.Call.Json, StringComparison.Ordinal));
    }

    [Fact(Timeout = 20000)]
    public async Task ChangesetsUnderWayAreListedAndFinishedOnesAreNot()
    {
        foreach (var filters in (bool[])[true, false])
        {
            var host = Three();
            host.ListsFinished = filters;
            host.States[new("0195f3b0-1a2b-7c3d-8e4f-000000000003")] = "published";
            using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
            Assert.Null(await workspace.NoChangesetsAsync(CancellationToken.None));
            var list = await workspace.ChangesetsAsync(CancellationToken.None);
            Assert.False(list.More);
            Assert.Equal(["Spring open True", "claude's changes for Kari in review False"], list.Items.Select(c => $"{c.Title} {c.State} {c.Mine}"));
            Assert.All(list.Items, c => Assert.Null(c.Entries));
            Assert.Equal(filters, host.Paths.Single(p => p.StartsWith(Api + "changesets?", StringComparison.Ordinal)).Contains("finished=false", StringComparison.Ordinal));
        }
    }

    [Fact(Timeout = 20000)]
    public async Task AChangesetSaysWhatItDoesWithEachEntry()
    {
        var host = Three();
        host.Entries = $$"""
            [{"id":"{{Id(1)}}","created":false,"changes":[{"kind":"delete","locale":null}]},{"id":"{{Id(2)}}","created":false,"changes":[]},
             {"id":"{{Id(4)}}","created":true,"changes":[{"kind":"create"}]},{"id":"{{Id(5)}}","changes":[{"kind":"unpublish"},{"kind":"move"}]}]
            """;
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var now = await workspace.ChangesetAsync(Spring, CancellationToken.None);
        Assert.False(now.Finished);
        Assert.Equal([ChangesetPart.Deletes, ChangesetPart.Changes, ChangesetPart.Creates, ChangesetPart.Unpublishes], new[] { 1, 2, 4, 5 }.Select(n => now.Entries![Id(n)]));
        host.States[Spring] = "published";
        Assert.True((await workspace.ChangesetAsync(Spring, CancellationToken.None)).Finished);
        host.States[Spring] = "abandoned";
        Assert.True((await workspace.ChangesetAsync(Spring, CancellationToken.None)).Finished);
    }

    [Fact(Timeout = 20000)]
    public async Task AChangesetThatIsGoneIsToldFromAMissingEntry()
    {
        var host = Three();
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var table = await OpenAsync(workspace, Spring);
        Assert.False((await Assert.ThrowsAsync<DevToolsException>(() => workspace.GetAsync(Id(9), null, CancellationToken.None, Spring))).ChangesetGone);
        host.States.Remove(Spring);
        foreach (var ask in (Func<Task>[])
        [
            () => workspace.ChangesetAsync(Spring, CancellationToken.None), () => workspace.GetAsync(Id(1), null, CancellationToken.None, Spring),
            () => workspace.RefreshAsync(table, CancellationToken.None), () => workspace.OpenAsync("article", "nb", CancellationToken.None, Spring),
        ])
        {
            Assert.True((await Assert.ThrowsAsync<DevToolsException>(ask)).ChangesetGone);
        }
        // What was read is still there.
        Assert.Equal("Changed here 21 False", Row(table, 2));
    }

    [Fact(Timeout = 20000)]
    public async Task OnlyTheTablesOfOneChangesetAreKept()
    {
        var host = Three();
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        var normal = await OpenAsync(workspace, null);
        var spring = await OpenAsync(workspace, Spring);
        Assert.Same(spring, await OpenAsync(workspace, Spring));
        await OpenAsync(workspace, Autumn);
        await Assert.ThrowsAsync<DevToolsException>(() => workspace.RefreshAsync(spring, CancellationToken.None));
        Assert.NotSame(spring, await OpenAsync(workspace, Spring));
        Assert.Same(normal, await OpenAsync(workspace, null));
    }

    /// <summary>The answer for one changeset comes after the person has gone on to another.</summary>
    [Fact(Timeout = 20000)]
    public async Task ALateAnswerStaysInTheTableItWasAskedFor()
    {
        var host = Three();
        var (held, asked) = (new TaskCompletionSource(), new TaskCompletionSource());
        host.Before = async r => { if (r.RequestUri!.Query.Contains(Spring.ToString(), StringComparison.Ordinal)) { asked.TrySetResult(); await held.Task; } };
        using var workspace = await Sample.OpenWorkspaceAsync(host.Handler);
        using var left = new CancellationTokenSource();
        var late = workspace.OpenAsync("article", null, left.Token, Spring);
        await asked.Task;
        await left.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => late);
        var normal = await OpenAsync(workspace, null);
        held.SetResult();
        await Task.Delay(50);
        Assert.Equal("Live before 20 False", Row(normal, 2));
        Assert.Null(normal.RowOf(Id(4)));
    }

    [Fact(Timeout = 20000)]
    public async Task AnOlderHostAndAPersonWhoMayNotGetOneSentence()
    {
        var host = Three();
        host.Find = "site";
        using (var workspace = await Sample.OpenWorkspaceAsync(host.Handler))
        {
            Assert.Equal("This host can't show content as a changeset has it. A newer version of Aronia can.", await workspace.NoChangesetsAsync(CancellationToken.None));
        }
        host = Three();
        host.Refused = "changesets.list";
        using (var workspace = await Sample.OpenWorkspaceAsync(host.Handler))
        {
            Assert.Equal("You may not read this host's changesets, so content can't be shown as one has it.", await workspace.NoChangesetsAsync(CancellationToken.None));
        }
        Assert.DoesNotContain(host.Paths, p => p.StartsWith(Api + "changesets", StringComparison.Ordinal));
    }

    [Fact(Timeout = 20000)]
    public async Task WhatTheCliUsesIsSuggestedAndItsFileIsntWritten()
    {
        using var temp = new TempDirectory();
        var (config, project) = (Path.Combine(temp.Path, "config"), Path.Combine(temp.Path, "project"));
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(project);
        var (projectFile, credentials) = (Path.Combine(project, "aronia.json"), Path.Combine(config, "credentials.json"));
        File.WriteAllText(projectFile, """{"environments":{"test":{"url":"https://example.com"}}}""");
        string Stored(string target) => $$$"""{"version":1,"hosts":{"{{{Sample.Base}}}":{"user":{"token":"t","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"} } },"targets":{ {{{Sample.Json(projectFile)}}}:{"{{{Sample.Base}}}":"{{{target}}}"} } }""";
        File.WriteAllText(credentials, Stored(Spring.ToString()));
        var before = (File.ReadAllText(credentials), File.GetLastWriteTimeUtc(credentials));

        var host = Three();
        var environments = new Environments(TestCli.Make(config, project, handler: () => host.Handler));
        var environment = (await environments.ListAsync(null, CancellationToken.None)).Single();
        using var workspace = await environments.OpenAsync(environment, CancellationToken.None);
        async Task<Guid?> Suggested() => (await workspace.ChangesetsAsync(CancellationToken.None)).Items.SingleOrDefault(c => c.UsedByCli)?.Id;

        Assert.Equal(Spring, await Suggested());
        await workspace.OpenAsync("article", null, CancellationToken.None, Autumn);
        await workspace.ChangesetAsync(Autumn, CancellationToken.None);
        Assert.Equal(before, (File.ReadAllText(credentials), File.GetLastWriteTimeUtc(credentials)));
        // A terminal chose another meanwhile, and then the shared draft.
        File.WriteAllText(credentials, Stored(Autumn.ToString()));
        Assert.Equal(Autumn, await Suggested());
        File.WriteAllText(credentials, Stored("shared"));
        Assert.Null(await Suggested());
    }
}
