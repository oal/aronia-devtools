#pragma warning disable xUnit1051
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class DetailTests
{
    private static readonly string Schema = Sample.Type("article", "entry",
        Sample.Field("heading", "text", localized: true),
        Sample.Field("body", "richText", localized: true),
        Sample.Field("author", "ref"),
        Sample.Field("sections", "components"));

    [Fact(Timeout = 20000)]
    public async Task GetAsyncReadsFieldsAndDiffForADraft()
    {
        var entryId = Guid.NewGuid();
        var authorId = Guid.NewGuid();
        var nestedId = Guid.NewGuid();
        var longText = string.Concat(Enumerable.Repeat("ab", 400));
        var fields = "{\"heading\":\"Hei\",\"body\":{\"type\":\"doc\",\"content\":[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"" + longText + "\"}]}]},"
            + "\"author\":{\"id\":\"" + authorId + "\",\"type\":\"author\",\"sys\":{\"title\":\"Ada\"}},"
            + "\"sections\":[{\"key\":\"s1\",\"type\":\"callout\",\"fields\":{\"ref\":{\"id\":\"" + nestedId + "\",\"type\":\"author\",\"sys\":{\"title\":\"Nested\"}}}}]}";
        var diff = """{"entry":"00000000-0000-0000-0000-000000000000","type":"article","from":"published","to":"draft","parts":[{"locale":null,"before":true,"after":true,"changes":[{"path":"heading","before":"Old","after":"Hei"},{"path":"body","before":null,"after":{"type":"doc","content":[{"type":"text","text":"new"}]}}]}]}""";
        var handler = Sample.Host(Schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/entries/{entryId}")
            {
                return Reply.Json(Sample.Entry(entryId, "article", fields, status: "changed", title: "Ada's post", url: "/posts/ada", locale: "nb", locales: "en,nb"));
            }
            if (path == $"/api/authoring/v1/entries/{entryId}/diff")
            {
                return Reply.Json(diff);
            }
            return Reply.Problem(404, "not found");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.GetAsync(entryId, "nb", CancellationToken.None);
        Assert.Equal(entryId, detail.Id);
        Assert.Equal("article", detail.Type);
        Assert.Equal("nb", detail.Locale);
        Assert.Equal("Ada's post", detail.Title);
        Assert.Equal("changed", detail.Status);
        Assert.Equal("/posts/ada", detail.Url);
        Assert.Equal(["en", "nb"], detail.Locales);
        Assert.Equal(["heading", "body", "author", "sections"], detail.Fields.Select(f => f.Key));
        Assert.Equal(ColumnKind.Text, detail.Fields[0].Kind);
        Assert.Equal("Hei", detail.Fields[0].Text);
        Assert.Equal(ColumnKind.Rich, detail.Fields[1].Kind);
        Assert.Equal(800, detail.Fields[1].Text!.Length);
        Assert.Equal(ColumnKind.Ref, detail.Fields[2].Kind);
        Assert.Contains(new EntryRef(authorId, "author", "Ada"), detail.Fields[2].Refs);
        Assert.Equal(ColumnKind.Json, detail.Fields[3].Kind);
        Assert.Contains(new EntryRef(nestedId, "author", "Nested"), detail.Fields[3].Refs);
        Assert.Equal(2, detail.Changes.Count);
        Assert.Equal(new FieldChange("heading", "Old", "Hei"), detail.Changes[0]);
        Assert.Equal(new FieldChange("body", null, "new"), detail.Changes[1]);
        Assert.Contains("\n  \"id\"", detail.Json);
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
        Assert.Equal(5, handler.Requests.Count);
        Assert.All(handler.Requests.Where(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal)),
            r => Assert.Equal("nb", UrlQuery.Value(new Uri("https://example.com" + r.PathAndQuery), "locale")));
    }

    [Fact(Timeout = 20000)]
    public async Task GetAsyncSkipsDiffForAPublishedEntry()
    {
        var entryId = Guid.NewGuid();
        var handler = Sample.Host(Schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/entries/{entryId}")
            {
                return Reply.Json(Sample.Entry(entryId, "article", """{"heading":"Hei"}""", status: "published"));
            }
            if (path == $"/api/authoring/v1/entries/{entryId}/diff")
            {
                return Reply.Problem(500, "must not ask for a diff");
            }
            return Reply.Problem(404, "not found");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.GetAsync(entryId, null, CancellationToken.None);
        Assert.Equal("published", detail.Status);
        Assert.Empty(detail.Changes);
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.Contains("/diff", StringComparison.Ordinal));
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task GetAsyncMapsUnpublishedToDraft()
    {
        var entryId = Guid.NewGuid();
        var handler = Sample.Host(Schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/authoring/v1/entries/{entryId}")
            {
                return Reply.Json(Sample.Entry(entryId, "article", """{"heading":"Hei"}""", status: "unpublished"));
            }
            if (path == $"/api/authoring/v1/entries/{entryId}/diff")
            {
                return Reply.Json("""{"entry":"x","type":"article","from":"published","to":"draft","parts":[]}""");
            }
            return Reply.Problem(404, "not found");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var detail = await workspace.GetAsync(entryId, null, CancellationToken.None);
        Assert.Equal("draft", detail.Status);
        Assert.Single(handler.Requests, r => r.PathAndQuery.EndsWith("/diff", StringComparison.Ordinal));
    }

    [Fact(Timeout = 20000)]
    public async Task ReferencesGroupsByTypeAndFieldAcrossPages()
    {
        var target = Guid.NewGuid();
        var from1 = Guid.NewGuid();
        var from2 = Guid.NewGuid();
        var from3 = Guid.NewGuid();
        var from4 = Guid.NewGuid();
        string Item(Guid id, string type, string? title, string path, string extra) =>
            "{\"from\":{\"id\":\"" + id + "\",\"type\":\"" + type + "\",\"sys\":{\"title\":" + Sample.Json(title) + ",\"url\":null}},\"to\":{\"id\":\"" + target + "\",\"type\":\"article\",\"sys\":{\"title\":\"T\"}},\"locale\":\"en\",\"path\":\"" + path + "\",\"kind\":\"ref\",\"required\":false,\"published\":true,\"draft\":false," + extra + "}";
        var page1 = Sample.FindPage([
            Item(from1, "article", "One", "author", "\"summary\":{\"id\":\"" + from1 + "\",\"type\":\"article\",\"title\":\"One summary\",\"status\":\"published\",\"scheduledAt\":null}"),
            Item(from2, "article", "Two", "author", "\"summary\":{\"id\":\"" + from2 + "\",\"type\":\"article\",\"title\":\"Two summary\",\"status\":\"changed\",\"scheduledAt\":null}"),
            Item(from3, "page", "Page", "sections[k:s1].image", "\"draft\":true"),
        ], "next-page");
        var page2 = Sample.FindPage([
            Item(from4, "article", "Four", "author", "\"summary\":{\"id\":\"" + from4 + "\",\"type\":\"article\",\"title\":\"Four\",\"status\":\"unpublished\",\"scheduledAt\":null}"),
            Item(from1, "article", "One", "author", "\"summary\":{\"id\":\"" + from1 + "\",\"type\":\"article\",\"title\":\"One summary\",\"status\":\"published\",\"scheduledAt\":null}"),
        ], null);
        var handler = Sample.Host(Schema, request =>
        {
            if (request.RequestUri!.AbsolutePath == $"/api/authoring/v1/entries/{target}/references")
            {
                return Reply.Json(UrlQuery.Value(request.RequestUri, "cursor") is null ? page1 : page2);
            }
            return Reply.Problem(404, "not found");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var result = await workspace.ReferencesAsync(target, CancellationToken.None);
        Assert.Equal(2, result.Count);
        Assert.Equal("article", result[0].Type);
        Assert.Equal("author", result[0].Field);
        Assert.Equal([from1, from2, from4], result[0].Entries.Select(e => e.Id));
        Assert.Equal(["One summary", "Two summary", "Four"], result[0].Entries.Select(e => e.Title));
        Assert.Equal(["published", "changed", "draft"], result[0].Entries.Select(e => e.Status));
        Assert.Equal("page", result[1].Type);
        Assert.Equal("sections[k:s1].image", result[1].Field);
        Assert.Equal("changed", result[1].Entries.Single().Status);
        Assert.Equal(5, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task ReferencesStopsAt1000Entries()
    {
        var target = Guid.NewGuid();
        var handler = Sample.Host(Schema, request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/references", StringComparison.Ordinal))
            {
                return Reply.Problem(404, "not found");
            }
            var page = int.Parse(UrlQuery.Value(request.RequestUri, "cursor") ?? "0");
            var items = Enumerable.Range(page * 200, 200).Select(i =>
                "{\"from\":{\"id\":\"" + new Guid(i + 1, 0, 0, new byte[8]) + "\",\"type\":\"article\",\"sys\":{\"title\":\"T" + i + "\"}},\"path\":\"author\",\"kind\":\"ref\",\"required\":false,\"published\":true,\"draft\":false}");
            return Reply.Json(Sample.FindPage(items, (page + 1).ToString()));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var result = await workspace.ReferencesAsync(target, CancellationToken.None);
        Assert.Equal(1000, result.Sum(g => g.Entries.Count));
        Assert.Equal(8, handler.Requests.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task HistoryMergesVersionsAndEventsNewestFirstAndMarksAgents()
    {
        var id = Guid.NewGuid();
        var handler = Sample.Host(Schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var cursor = UrlQuery.Value(request.RequestUri, "cursor");
            if (path == $"/api/authoring/v1/entries/{id}/versions")
            {
                if (cursor is null)
                {
                    return Reply.Json("""{"items":[{"id":"v2","number":2,"locale":"en","kind":"published","reason":null,"note":null,"changeset":null,"actor":{"kind":"user","id":"u1","client":"aronia-cli","name":"Ada"},"createdAt":"2026-01-03T00:00:00Z","parents":[],"current":true}],"next":"vc1"}""");
                }
                return Reply.Json("""{"items":[{"id":"v1","number":1,"locale":"en","kind":"checkpoint","reason":"save","note":"edited","changeset":null,"actor":{"kind":"user","id":"u1","client":"aronia-agent","name":"Bot"},"createdAt":"2026-01-01T00:00:00Z","parents":[],"current":false}],"next":null}""");
            }
            if (path == $"/api/authoring/v1/entries/{id}/events")
            {
                return Reply.Json("""{"items":[{"id":"e1","type":"entry.draftSaved","changeset":null,"actor":{"kind":"user","id":"u1","client":"aronia-agent","name":"Bot"},"at":"2026-01-02T00:00:00Z","payload":{}},{"id":"e2","type":"entry.created","changeset":null,"actor":{"kind":"user","id":"u1","client":"aronia-cli","name":"Ada"},"at":"2025-12-31T00:00:00Z","payload":{}}],"next":null}""");
            }
            return Reply.Problem(404, "not found");
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var history = await workspace.HistoryAsync(id, CancellationToken.None);
        Assert.Equal(4, history.Count);
        Assert.Equal(["2", null, "1", null], history.Select(h => h.Version));
        Assert.Equal(["Published", "Draft saved", "Saved: edited", "Created"], history.Select(h => h.What));
        Assert.Equal(["Ada", "Bot", "Bot", "Ada"], history.Select(h => h.By));
        Assert.Equal([false, true, true, false], history.Select(h => h.ByAgent));
        Assert.True(history[0].At > history[1].At);
        Assert.True(history[1].At > history[2].At);
        Assert.True(history[2].At > history[3].At);
        Assert.Equal(6, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }
}
