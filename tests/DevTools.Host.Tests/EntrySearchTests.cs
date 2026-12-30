#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class EntrySearchTests
{
    private static readonly Guid One = Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90");
    private static readonly Guid Two = Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91");
    private static readonly Guid Three = Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f92");

    private const string Sites = """
        {"items":[
          {"id":"main","locales":["en","nb"],"defaultLocale":"en","urlStrategy":"path","origin":null,"aliases":[],"indexable":true,"origins":{},"localeAliases":{}},
          {"id":"docs","locales":["en"],"defaultLocale":"en","urlStrategy":"path","origin":null,"aliases":[],"indexable":true,"origins":{},"localeAliases":{}}
        ]}
        """;

    private static FakeHandler Host(Func<HttpRequestMessage, HttpResponseMessage?> content) =>
        PlaceSample.Host(content, schema: Sample.Schema(Sample.Type("article", "entry", Sample.Field("heading", "text")), Sample.Type("author", "entry", Sample.Field("heading", "text"))), sites: Sites);

    private static string Hit(Guid id, string type, string title, string locale = "en", string status = "published",
        string? url = "/x", string? snippet = "a snippet", string? scheduledAt = null) =>
        "{\"entry\":" + Sample.Summary(id, type, title, status: status, url: url, locale: locale, scheduledAt: scheduledAt)
        + ",\"matchedLocale\":" + Sample.Json(locale) + ",\"drafted\":false,\"rank\":1.0,\"snippet\":{\"text\":" + Sample.Json(snippet) + ",\"matches\":[]}}";

    private static string SearchPage(string items, string? next) => Sample.FindPage(items.Split('\u001e', StringSplitOptions.RemoveEmptyEntries), next);

    private static List<SentRequest> ReadRequests(FakeHandler handler) =>
        [.. handler.Requests.Where(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal))];

    [Theory(Timeout = 20000)]
    [InlineData("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90")]
    [InlineData("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90:nb")]
    [InlineData("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90@0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f93")]
    [InlineData("/docs/routes")]
    [InlineData("docs:/")]
    [InlineData("docs:en:/en")]
    [InlineData("https://www.example.com/docs/routes")]
    public async Task EveryFormOfAddressIsReadAsARef(string reference)
    {
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal)
                && !request.RequestUri.AbsolutePath.StartsWith("/api/authoring/v1/entries/search", StringComparison.Ordinal))
            {
                return Reply.Json(Sample.Entry(One, "article", """{"heading":"Found"}""", title: "Found entry", url: "/docs/routes", locale: "nb"));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var found = await workspace.FindAsync(reference, null, null, CancellationToken.None);
        var entry = Assert.Single(found.Entries);
        Assert.Equal(One, entry.Entry.Id);
        Assert.Equal("article", entry.Entry.Type);
        Assert.Equal("Found entry", entry.Entry.Title);
        Assert.Equal("nb", entry.Locale);
        Assert.Equal("published", entry.Status);
        Assert.Equal("/docs/routes", entry.Url);
        Assert.Null(entry.Snippet);
        Assert.Null(found.Next);
        var request = Assert.Single(handler.Requests, r => r.PathAndQuery.Contains("/entries/", StringComparison.Ordinal) && !r.PathAndQuery.Contains("/entries/search", StringComparison.Ordinal));
        Assert.Equal("GET", request.Method);
        Assert.Equal("/api/authoring/v1/entries/" + Uri.EscapeDataString(reference), request.PathAndQuery);
        Assert.Equal("example.com", new Uri(Sample.Base).Host);
    }

    [Fact(Timeout = 20000)]
    public async Task AFullUrlThatTheHostDoesNotKnowSaysNoEntryHasThisAddress()
    {
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal))
            {
                return Reply.Json("""{"type":"urn:aronia:problem:usage","title":"Bad ref","status":400,"code":"usage","reason":"badRef","detail":"No site of this host answers on 'elsewhere.example.net'."}""", 400);
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => workspace.FindAsync("https://elsewhere.example.net/about", null, null, CancellationToken.None));
        Assert.Equal(Failure.NotFound, error.Failure);
        Assert.Contains("no entry has this address", error.Message, StringComparison.OrdinalIgnoreCase);
        var request = Assert.Single(ReadRequests(handler));
        Assert.Equal("/api/authoring/v1/entries/" + Uri.EscapeDataString("https://elsewhere.example.net/about"), request.PathAndQuery);
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith("/https:", StringComparison.Ordinal));
    }

    [Fact(Timeout = 20000)]
    public async Task A404GivesNoEntries()
    {
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal))
            {
                return Reply.Problem(404, "No page is published at '/nowhere'.", "Check the address.");
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var found = await workspace.FindAsync("/nowhere", null, null, CancellationToken.None);
        Assert.Empty(found.Entries);
        Assert.Null(found.Next);
    }

    [Fact(Timeout = 20000)]
    public async Task APathOnSeveralSitesAsksEachSiteOnceAndGivesThemAll()
    {
        var handler = Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries/" + Uri.EscapeDataString("/shared"))
            {
                return Reply.Json("""{"type":"urn:aronia:problem:usage","title":"Bad ref","status":400,"code":"usage","reason":"badRef","detail":"'/shared' is a page in several sites (main en, docs en)."}""", 400);
            }
            if (path == "/api/authoring/v1/entries/" + Uri.EscapeDataString("main:/shared"))
            {
                return Reply.Json(Sample.Entry(One, "article", """{"heading":"Main"}""", title: "Main shared", url: "/shared"));
            }
            if (path == "/api/authoring/v1/entries/" + Uri.EscapeDataString("docs:/shared"))
            {
                return Reply.Json(Sample.Entry(Two, "article", """{"heading":"Docs"}""", title: "Docs shared", url: "/shared"));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var found = await workspace.FindAsync("/shared", null, null, CancellationToken.None);
        Assert.Equal([One, Two], found.Entries.Select(e => e.Entry.Id));
        Assert.Equal(["Main shared", "Docs shared"], found.Entries.Select(e => e.Entry.Title));
        Assert.Equal(3, ReadRequests(handler).Count);
        Assert.Contains(handler.Requests, r => r.PathAndQuery == "/api/authoring/v1/entries/" + Uri.EscapeDataString("main:/shared"));
        Assert.Contains(handler.Requests, r => r.PathAndQuery == "/api/authoring/v1/entries/" + Uri.EscapeDataString("docs:/shared"));
    }

    [Fact(Timeout = 20000)]
    public async Task AWordWithAColonThatIsNotASiteIsSearchedFor()
    {
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/entries/search")
            {
                Assert.Equal("blog:/post", UrlQuery.Value(request.RequestUri, "q"));
                return Reply.Json(SearchPage(Hit(One, "article", "A post"), null));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var found = await workspace.FindAsync("blog:/post", null, null, CancellationToken.None);
        Assert.Equal(One, Assert.Single(found.Entries).Entry.Id);
        Assert.Single(ReadRequests(handler));
    }

    [Fact(Timeout = 20000)]
    public async Task SearchSendsQTypeLimitAndCursorAndMapsHits()
    {
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/entries/search")
            {
                Assert.Equal("harbour lights", UrlQuery.Value(request.RequestUri, "q"));
                Assert.Equal("article", UrlQuery.Value(request.RequestUri, "type"));
                Assert.Equal("20", UrlQuery.Value(request.RequestUri, "limit"));
                Assert.Equal("page-2", UrlQuery.Value(request.RequestUri, "cursor"));
                return Reply.Json(SearchPage(
                    Hit(Two, "article", "Harbour lights", "nb", "published", "/nyheter/havn", "The harbour lights shine")
                    + "\u001e" + Hit(Three, "article", "Draft note", "en", "unpublished", null, null),
                    null));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var found = await workspace.FindAsync("harbour lights", "article", "page-2", CancellationToken.None);
        Assert.Equal(2, found.Entries.Count);
        Assert.Null(found.Next);
        var first = found.Entries[0];
        Assert.Equal(Two, first.Entry.Id);
        Assert.Equal("Harbour lights", first.Entry.Title);
        Assert.Equal("article", first.Entry.Type);
        Assert.Equal("nb", first.Locale);
        Assert.Equal("published", first.Status);
        Assert.Equal("/nyheter/havn", first.Url);
        Assert.Equal("The harbour lights shine", first.Snippet);
        var second = found.Entries[1];
        Assert.Equal("draft", second.Status);
        Assert.Null(second.Url);
        Assert.Null(second.Snippet);
    }

    [Fact(Timeout = 20000)]
    public async Task SchedulesMapToScheduledAndUnpublishedMapsToDraft()
    {
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/entries/search")
            {
                return Reply.Json(SearchPage(
                    Hit(One, "article", "Scheduled", "en", "published", "/x", "text", "2027-01-01T00:00:00Z")
                    + "\u001e" + Hit(Two, "article", "Never out", "en", "unpublished", "/y", "text"),
                    null));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var found = await workspace.FindAsync("words", null, null, CancellationToken.None);
        Assert.Equal(["scheduled", "draft"], found.Entries.Select(e => e.Status));
    }

    [Fact(Timeout = 20000)]
    public async Task PagingFollowsNext()
    {
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/entries/search")
            {
                var cursor = UrlQuery.Value(request.RequestUri, "cursor");
                return Reply.Json(cursor is null
                    ? SearchPage(Hit(One, "article", "First"), "next page")
                    : SearchPage(Hit(Two, "article", "Second"), null));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var first = await workspace.FindAsync("words", null, null, CancellationToken.None);
        Assert.Equal("next page", first.Next);
        Assert.Equal(One, Assert.Single(first.Entries).Entry.Id);
        var second = await workspace.FindAsync("words", null, first.Next, CancellationToken.None);
        Assert.Equal(Two, Assert.Single(second.Entries).Entry.Id);
        Assert.Null(second.Next);
        Assert.Equal("next page", UrlQuery.Value(new Uri("https://example.com" + ReadRequests(handler)[1].PathAndQuery), "cursor"));
    }

    [Fact(Timeout = 20000)]
    public async Task AnAddressEntryOfAnotherTypeIsLeftOut()
    {
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal))
            {
                return Reply.Json(Sample.Entry(One, "article", """{"heading":"Found"}""", title: "Found"));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var other = await workspace.FindAsync(One.ToString(), "author", null, CancellationToken.None);
        Assert.Empty(other.Entries);
        var same = await workspace.FindAsync(One.ToString(), "article", null, CancellationToken.None);
        Assert.Equal(One, Assert.Single(same.Entries).Entry.Id);
        var any = await workspace.FindAsync(One.ToString(), null, null, CancellationToken.None);
        Assert.Equal(One, Assert.Single(any.Entries).Entry.Id);
    }

    [Fact(Timeout = 20000)]
    public async Task EmptyTextSendsNothingAndGivesNothing()
    {
        var handler = Host(_ => null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        foreach (var text in new[] { "", "   " })
        {
            var found = await workspace.FindAsync(text, null, null, CancellationToken.None);
            Assert.Empty(found.Entries);
            Assert.Null(found.Next);
        }
        Assert.Empty(ReadRequests(handler));
    }

    [Fact(Timeout = 20000)]
    public async Task LongTextIsCutAt200WithoutSplittingASurrogatePair()
    {
        string? asked = null;
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/entries/search")
            {
                asked = UrlQuery.Value(request.RequestUri, "q");
                return Reply.Json(SearchPage("", null));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var emoji = "\U0001F600";
        var longText = new string('a', 199) + emoji + new string('b', 50);
        var found = await workspace.FindAsync(longText, null, null, CancellationToken.None);
        Assert.Empty(found.Entries);
        Assert.Equal(new string('a', 199), asked);
        Assert.Equal(200, EntrySearch.CutQuery(new string('c', 300)).Length);
        Assert.Equal(200, EntrySearch.CutQuery(new string('d', 200) + emoji).Length);
        Assert.Equal(new string('a', 198) + emoji, EntrySearch.CutQuery(new string('a', 198) + emoji + "tail"));
    }

    [Fact(Timeout = 20000)]
    public async Task CancellingStopsBeforeTheHostIsAsked()
    {
        var handler = Host(_ => null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workspace.FindAsync("harbour", null, null, cts.Token));
        Assert.Empty(ReadRequests(handler));
    }
}
