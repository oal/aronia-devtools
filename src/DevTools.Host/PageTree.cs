using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// Reading a site's page tree through <c>sites.tree</c>. One branch is read when it is asked for, 200 pages at a
/// time, and every page carries the cursor for the next ones. Unpublished pages are included and keep the host's
/// status. Public parsing for the demo, which builds made-up answers in the host's own shape.
/// </summary>
public static class PageTree
{
    public const string Operation = "sites.tree";
    public const int PageSize = 200;

    public static async Task<PageBranch> ListAsync(Workspace workspace, string site, Guid? parent, string? after, Guid? changeset,
        CancellationToken ct)
    {
        await EnsureOperationAsync(workspace, ct).ConfigureAwait(false);
        var path = $"api/authoring/v1/sites/{Uri.EscapeDataString(site)}/tree?limit={PageSize}&depth={(parent is null ? 0 : 1)}";
        if (parent is { } parentId)
        {
            path += $"&root={parentId}";
        }
        if (changeset is { } id)
        {
            path += $"&changeset={id}";
        }
        if (!string.IsNullOrEmpty(after))
        {
            path += $"&cursor={Uri.EscapeDataString(after)}";
        }
        using var doc = await RecordReader.GetAsync(workspace, path, ct).ConfigureAwait(false);
        return Read(site, parent, changeset, doc.RootElement);
    }

    /// <summary>
    /// Draws one answer of <c>sites.tree</c>. The root page, when a branch is read under a parent, is left out, and so
    /// is a second copy of a page that the same answer names twice.
    /// </summary>
    public static PageBranch Read(string site, Guid? parent, Guid? changeset, JsonElement root)
    {
        var pages = new List<PageNode>();
        var seen = new HashSet<Guid>();
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || JsonValues.GuidOf(item, "id") is not { } id)
                {
                    continue;
                }
                // With a parent as the root, the host starts its walk with the parent itself.
                if (parent is { } above && (id == above || RecordReader.Int(item, "depth") == 0))
                {
                    continue;
                }
                if (!seen.Add(id))
                {
                    continue;
                }
                pages.Add(new PageNode(
                    id,
                    JsonValues.String(item, "title"),
                    JsonValues.String(item, "type") ?? "",
                    JsonValues.String(item, "status") ?? "",
                    RecordReader.Bool(item, "hasChildren") ?? false)
                {
                    Url = JsonValues.String(item, "url"),
                    Locale = JsonValues.String(item, "locale"),
                });
            }
        }
        var next = JsonValues.String(root, "next");
        return new PageBranch(pages, string.IsNullOrEmpty(next) ? null : next)
        {
            Site = site,
            Changeset = changeset,
        };
    }

    private static async Task EnsureOperationAsync(Workspace workspace, CancellationToken ct)
    {
        IReadOnlyList<Operation> operations;
        try
        {
            operations = await workspace.OperationsAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotSignedIn)
        {
            throw;
        }
        catch (DevToolsException)
        {
            // A catalog that can't be read leaves it to the host's answer to say what is missing.
            return;
        }
        if (!operations.Any(o => string.Equals(o.Name, Operation, StringComparison.Ordinal)))
        {
            throw new DevToolsException(Failure.NotFound,
                "This host doesn't have sites.tree, so it can't show a page tree.",
                "A newer version of Aronia can.");
        }
    }
}
