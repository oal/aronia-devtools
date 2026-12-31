#pragma warning disable xUnit1051
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class PageTreeTests
{
    private const string SiteTreePath = "/api/authoring/v1/sites/main/tree";

    private static string Operation(string name, string path) =>
        "{\"name\":" + Sample.Json(name) + ",\"effect\":\"read\",\"scope\":\"content:read\",\"summary\":\"x\",\"dryRun\":false,\"http\":{\"method\":\"GET\",\"path\":\"/api/authoring/v1/"
        + path + "\"},\"input\":{\"type\":\"object\",\"properties\":{}}}";

    private static string Operations(params string[] names)
    {
        var operations = names.Select(n => n switch
        {
            "sites.tree" => Operation(n, "sites/{site}/tree"),
            "entries.get" => Operation(n, "entries/{entry}"),
            _ => throw new ArgumentOutOfRangeException(nameof(names)),
        });
        return "{\"items\":[" + string.Join(",", operations) + "],\"next\":null}";
    }

    private static string Access(params string[] names) =>
        "{\"scopes\":[\"*\"],\"operations\":[" + string.Join(",", names.Select(Sample.Json)) + "]}";

    private static FakeHandler Host(Func<HttpRequestMessage, HttpResponseMessage?> handle, params string[] operations)
    {
        var ops = operations.Length == 0 ? new[] { "sites.tree" } : operations;
        return PlaceSample.Host(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/operations")
            {
                return Reply.Json(Operations([.. ops]));
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json(Access([.. ops]));
            }
            return handle(request);
        });
    }

    private static string Node(Guid id, string title, string type = "article", string status = "published",
        bool hasChildren = false, int depth = 0) =>
        $$"""
        {
          "id": "{{id}}",
          "type": "{{type}}",
          "locale": "en",
          "title": {{Sample.Json(title)}},
          "status": "{{status}}",
          "statuses": [{ "locale": "en", "status": "{{status}}" }],
          "locales": ["en"],
          "parent": null,
          "url": "/pages/{{id}}",
          "updatedAt": "2026-01-01T00:00:00Z",
          "depth": {{depth}},
          "hasChildren": {{(hasChildren ? "true" : "false")}},
          "moved": false,
          "leases": [],
          "effectiveVisibility": [],
          "visibilityChanged": false
        }
        """;

    private static string Page(string site, string items, string? next, string? changeset = null) =>
        "{\"site\":" + Sample.Json(site) + ",\"changeset\":" + Sample.Json(changeset) + ",\"items\":[" + items
        + "],\"next\":" + Sample.Json(next) + "}";

    [Fact(Timeout = 20000)]
    public async Task OnePageOfABranchIsReadAtATimeWithACursor()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath != SiteTreePath)
            {
                return null;
            }
            var cursor = UrlQuery.Value(request.RequestUri, "cursor");
            Assert.Equal("200", UrlQuery.Value(request.RequestUri, "limit"));
            Assert.Equal("0", UrlQuery.Value(request.RequestUri, "depth"));
            Assert.Null(UrlQuery.Value(request.RequestUri, "root"));
            return cursor is null
                ? Reply.Json(Page("main", string.Join(",", [
                    Node(first, "First", hasChildren: true),
                    Node(second, "Second", status: "unpublished"),
                ]), "next-page"))
                : Reply.Json(Page("main", Node(third, "Third", status: "changed"), null));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var page = await workspace.PagesAsync("main", null, null, CancellationToken.None);
        Assert.Equal("main", page.Site);
        Assert.Null(page.Changeset);
        Assert.Equal([first, second], page.Pages.Select(p => p.Id));
        Assert.Equal(["First", "Second"], page.Pages.Select(p => p.Title));
        Assert.Equal(["article", "article"], page.Pages.Select(p => p.Type));
        Assert.Equal(["published", "unpublished"], page.Pages.Select(p => p.Status));
        Assert.Equal([true, false], page.Pages.Select(p => p.HasChildren));
        Assert.True(page.Pages[1].Unpublished);
        Assert.False(page.Pages[0].Unpublished);
        Assert.Equal("next-page", page.Next);

        var next = await workspace.PagesAsync("main", null, page.Next, CancellationToken.None);
        Assert.Equal([third], next.Pages.Select(p => p.Id));
        Assert.Equal("changed", next.Pages[0].Status);
        Assert.Null(next.Next);
        Assert.Contains(handler.Requests, r => r.PathAndQuery.Contains("cursor=next-page", StringComparison.Ordinal));
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task ABranchUnderAParentSkipsTheParentAndIncludesItsChildren()
    {
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        var grandchild = Guid.NewGuid();
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath != SiteTreePath)
            {
                return null;
            }
            Assert.Equal(parent.ToString(), UrlQuery.Value(request.RequestUri, "root"));
            Assert.Equal("1", UrlQuery.Value(request.RequestUri, "depth"));
            Assert.Equal("200", UrlQuery.Value(request.RequestUri, "limit"));
            return Reply.Json(Page("main", string.Join(",", [
                Node(parent, "The parent", hasChildren: true, depth: 0),
                Node(child, "A child", status: "unpublished", depth: 1),
                Node(grandchild, "Another child", status: "changed", depth: 1),
            ]), null));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var branch = await workspace.PagesAsync("main", parent, null, CancellationToken.None);
        Assert.Equal([child, grandchild], branch.Pages.Select(p => p.Id));
        Assert.DoesNotContain(branch.Pages, p => p.Id == parent);
        Assert.Equal(["unpublished", "changed"], branch.Pages.Select(p => p.Status));
    }

    [Fact(Timeout = 20000)]
    public async Task ABranchIsReadThroughAChangesetWhenOneIsGiven()
    {
        var changeset = Guid.Parse("0195f3b0-1a2b-7c3d-8e4f-000000000001");
        var page = Guid.NewGuid();
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath != SiteTreePath)
            {
                return null;
            }
            Assert.Equal(changeset.ToString(), UrlQuery.Value(request.RequestUri, "changeset"));
            return Reply.Json(Page("main", Node(page, "Edited in the changeset", status: "changed"), null, changeset.ToString()));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var branch = await workspace.PagesAsync("main", null, null, CancellationToken.None, changeset);
        Assert.Equal(changeset, branch.Changeset);
        Assert.Equal("Edited in the changeset", branch.Pages.Single().Title);
        Assert.Contains(handler.Requests, r => r.PathAndQuery.Contains("changeset=" + changeset, StringComparison.Ordinal));
    }

    [Fact(Timeout = 20000)]
    public async Task AnEmptySiteGivesNoPagesAndNoCursor()
    {
        var handler = Host(request =>
            request.RequestUri!.AbsolutePath == SiteTreePath ? Reply.Json(Page("main", "", null)) : null);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var branch = await workspace.PagesAsync("main", null, null, CancellationToken.None);
        Assert.Empty(branch.Pages);
        Assert.Null(branch.Next);
    }

    [Fact(Timeout = 20000)]
    public async Task AHostThatLacksTheOperationSaysSoAndIsNotAskedForTheTree()
    {
        var handler = Host(request =>
            request.RequestUri!.AbsolutePath == SiteTreePath ? Reply.Json(Page("main", "", null)) : null,
            "entries.get");
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() =>
            workspace.PagesAsync("main", null, null, CancellationToken.None));
        Assert.Equal(Failure.NotFound, error.Failure);
        Assert.Contains("sites.tree", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith(SiteTreePath, StringComparison.Ordinal));
    }

    [Fact(Timeout = 20000)]
    public async Task AnAnswerThatComesAfterTheChangesetWasSwitchedStaysWithItsOwnChangeset()
    {
        var spring = Guid.Parse("0195f3b0-1a2b-7c3d-8e4f-000000000001");
        var autumn = Guid.Parse("0195f3b0-1a2b-7c3d-8e4f-000000000002");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var springPage = Guid.NewGuid();
        var autumnPage = Guid.NewGuid();
        var handler = FakeHandler.ForAsync(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta")
            {
                return Reply.Json(PlaceSample.Meta());
            }
            if (path == "/api/authoring/v1/schema")
            {
                return Reply.Json(Sample.Schema(Sample.Type("article", "entry", Sample.Field("heading", "text"))));
            }
            if (path == "/api/authoring/v1/sites")
            {
                return Reply.Json(Sample.Sites("en,nb"));
            }
            if (path == "/api/authoring/v1/operations")
            {
                return Reply.Json(Operations("sites.tree"));
            }
            if (path == "/api/authoring/v1/access")
            {
                return Reply.Json(Access("sites.tree"));
            }
            if (path != SiteTreePath)
            {
                return Reply.Problem(404, "not found");
            }
            var asked = UrlQuery.Value(request.RequestUri, "changeset");
            if (asked == spring.ToString())
            {
                started.TrySetResult();
                await release.Task;
                return Reply.Json(Page("main", Node(springPage, "Spring page"), null, spring.ToString()));
            }
            Assert.Equal(autumn.ToString(), asked);
            return Reply.Json(Page("main", Node(autumnPage, "Autumn page"), null, autumn.ToString()));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);

        var first = workspace.PagesAsync("main", null, null, CancellationToken.None, spring);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = await workspace.PagesAsync("main", null, null, CancellationToken.None, autumn);
        release.SetResult();
        var late = await first;

        Assert.Equal(autumn, second.Changeset);
        Assert.Equal([autumnPage], second.Pages.Select(p => p.Id));
        Assert.Equal(spring, late.Changeset);
        Assert.Equal([springPage], late.Pages.Select(p => p.Id));
    }

    [Fact(Timeout = 20000)]
    public async Task AParentOrPageThatAppearsTwiceIsKeptOnce()
    {
        var parent = Guid.NewGuid();
        var child = Guid.NewGuid();
        var other = Guid.NewGuid();
        var handler = Host(request =>
        {
            if (request.RequestUri!.AbsolutePath != SiteTreePath)
            {
                return null;
            }
            return Reply.Json(Page("main", string.Join(",", [
                Node(parent, "The parent", hasChildren: true, depth: 0),
                Node(parent, "The parent", hasChildren: true, depth: 0),
                Node(child, "A child", depth: 1),
                Node(child, "A child", status: "changed", depth: 1),
                Node(other, "Another child", depth: 1),
            ]), null));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var branch = await workspace.PagesAsync("main", parent, null, CancellationToken.None);
        Assert.Equal([child, other], branch.Pages.Select(p => p.Id));
        Assert.Single(branch.Pages, p => p.Id == child);
    }
}
