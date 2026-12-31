#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>Runs alone, since the memory it reads is the whole process's.</summary>
[CollectionDefinition(nameof(FieldValueMemory), DisableParallelization = true)]
[Collection(nameof(FieldValueMemory))]
public class FieldValueMemory
{
    [Fact(Timeout = 30000)]
    public async Task ATableDoesNotKeepTheRawJsonOfItsFields()
    {
        var ids = Enumerable.Range(0, 100).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        // Each entry holds 200,000 characters, so keeping every raw value in the table would hold about 20 MB.
        var text = new string('x', 200_000);
        var document = "{\"type\":\"doc\",\"attrs\":{\"schemaVersion\":1},\"content\":[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"" + text + "\"}]}]}";
        var fields = "{\"body\":" + document + "}";
        var schema = Sample.Type("article", "entry", Sample.Field("body", "richText"));
        var handler = Sample.Host(schema, request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.FindPage(ids.Select(id => Sample.Summary(id, "article", "Entry " + id)), null));
            }
            if (path.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal))
            {
                var id = Guid.Parse(path["/api/authoring/v1/entries/".Length..]);
                return Reply.Json(Sample.Entry(id, "article", fields));
            }
            return null;
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetTotalMemory(true);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await Sample.WaitCompleteAsync(table);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var kept = GC.GetTotalMemory(true) - before;

        Assert.True(table.Loading.Complete);
        Assert.Equal(100, table.Loading.Detailed);
        Assert.Equal(500, table.Columns.Single(c => c.Key == "body").Text(0)!.Length);
        Assert.True(kept < 4 * 1024 * 1024, $"Kept {kept} bytes; raw values must not stay in the table.");

        // The drawer's detail is where the exact value lives.
        var detail = await workspace.GetAsync(ids[0], null, CancellationToken.None);
        var field = Assert.Single(detail.Fields);
        Assert.Equal(document, field.Raw);
    }
}
