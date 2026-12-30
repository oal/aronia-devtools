#pragma warning disable xUnit1051
using Aronia.Explorer.Core;
using Aronia.Explorer.Host;
using Xunit;

namespace Explorer.Host.Tests;

public class WorkspaceTests
{
    [Fact(Timeout = 20000)]
    public async Task OpensMetaSchemaAndSitesInParallelAndKeepsEntryTypesOnly()
    {
        var schemaTypes = new[]
        {
            Sample.Type("article", "entry", Sample.Field("heading", "text", localized: true, required: true)),
            Sample.Type("callout", "component", Sample.Field("text", "text")),
            Sample.Type("page", "page", Sample.Field("slug", "slug")),
            Sample.Type("image", "asset", Sample.Field("blob", "blob")),
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            if (Interlocked.Increment(ref count) == 3)
            {
                started.TrySetResult();
            }
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            return request.RequestUri!.AbsolutePath switch
            {
                "/api/authoring/v1/meta" => Reply.Json(Sample.Meta(version: "1.2.3", environment: "staging", actor: "Grace", client: "aronia-cli")),
                "/api/authoring/v1/schema" => Reply.Json(Sample.Schema(schemaTypes)),
                "/api/authoring/v1/sites" => Reply.Json(Sample.Sites("en,nb", "nb,nn")),
                _ => Reply.Problem(404, "not found"),
            };
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        Assert.Equal("1.2.3", workspace.HostVersion);
        Assert.Equal("staging", workspace.EnvironmentKind);
        Assert.Equal("Grace (aronia-cli)", workspace.Actor);
        Assert.Equal(["en", "nb", "nn"], workspace.Locales);
        Assert.Equal(["article", "page", "image"], workspace.Types.Select(t => t.Key));
        var article = workspace.Types[0];
        Assert.Equal("entry", article.Kind);
        Assert.Null(article.Count);
        var field = Assert.Single(article.Fields);
        Assert.Equal("heading", field.Key);
        Assert.Equal("text", field.Kind);
        Assert.True(field.Localized);
        Assert.True(field.Required);
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task RejectsMarkupFromSomethingThatIsNotAnAroniaHost()
    {
        var handler = new FakeHandler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/authoring/v1/meta" => Reply.Json("""{"unexpected":true}"""),
            "/api/authoring/v1/schema" => Reply.Json("""{"hash":"h"}"""),
            "/api/authoring/v1/sites" => Reply.Json("""{"items":[]}"""),
            _ => Reply.Problem(404, "no"),
        });
        var error = await Assert.ThrowsAsync<ExplorerException>(() => Sample.OpenWorkspaceAsync(handler));
        Assert.Equal(Failure.NotAronia, error.Failure);
    }

    [Fact(Timeout = 20000)]
    public async Task UnknownTypeFailsNotFound()
    {
        var schemaTypes = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var handler = Sample.Host(schemaTypes);
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var error = await Assert.ThrowsAsync<ExplorerException>(() => workspace.OpenAsync("missing", null, CancellationToken.None));
        Assert.Equal(Failure.NotFound, error.Failure);
        Assert.Contains("missing", error.Message);
    }
}
