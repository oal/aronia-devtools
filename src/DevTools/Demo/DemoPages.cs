using System.Globalization;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <summary>
/// The made-up page tree: two sites, a branch of more than 200 pages in main, and unpublished and changed pages.
/// The ids are entries of the made-up content, so a click can open one in the drawer.
/// </summary>
public sealed class DemoPages(DemoContent content)
{
    public const int PageSize = 200;
    public const int MainTopLevel = 230;
    public const int DocsTopLevel = 5;

    private sealed record Page(Guid Id, string Title, string Type, string Status, Guid? Parent, bool HasChildren);

    public PageBranch Read(string site, Guid? parent, string? after, Guid? changeset)
    {
        if (site is not ("main" or "docs"))
        {
            throw new DevToolsException(Failure.NotFound, $"There is no site '{site}'.", "The sites are: main, docs.");
        }
        var from = 0;
        if (!string.IsNullOrEmpty(after)
            && (!int.TryParse(after, NumberStyles.Integer, CultureInfo.InvariantCulture, out from) || from < 0))
        {
            throw new DevToolsException(Failure.Refused, "This is not a page that the demo gave.", "Ask again from the first page.")
            {
                Errors = [new InputError("/after", "Not a page from PagesAsync.")],
            };
        }
        var all = Build(site, changeset);
        List<Page> branch;
        if (parent is { } above)
        {
            if (!all.Any(p => p.Id == above))
            {
                throw new DevToolsException(Failure.NotFound, $"There is no page '{above}' in the site '{site}'.");
            }
            branch = [.. all.Where(p => p.Parent == above)];
        }
        else
        {
            branch = [.. all.Where(p => p.Parent is null)];
        }
        var page = branch.Skip(from).Take(PageSize).Select(p => new PageNode(p.Id, p.Title, p.Type, p.Status, p.HasChildren)
        {
            Locale = "en",
            Url = "https://www.example.com/" + p.Id,
        }).ToList();
        return new PageBranch(page, from + PageSize < branch.Count ? (from + PageSize).ToString(CultureInfo.InvariantCulture) : null)
        {
            Site = site,
            Changeset = changeset,
        };
    }

    private List<Page> Build(string site, Guid? changeset)
    {
        var pages = new List<Page>();
        if (site == "main")
        {
            var article = content["article"];
            var landing = content["landingPage"];
            for (var i = 0; i < MainTopLevel; i++)
            {
                var isLanding = i % 10 == 0;
                var type = isLanding ? landing : article;
                var row = isLanding ? i / 10 % landing.Count : i % article.Count;
                var status = i == 0 ? "published"
                    : i % 17 == 3 ? "unpublished"
                    : i % 11 == 4 ? "changed"
                    : "published";
                var id = type.Id(row);
                var hasChildren = i % 10 == 0;
                pages.Add(new Page(id, type.Title(row), type.Key, ChangesetOf(status, changeset, i), null, hasChildren));
                if (!hasChildren)
                {
                    continue;
                }
                var count = i == 0 ? 5 : 2;
                for (var j = 0; j < count; j++)
                {
                    var childRow = (500 + i * 2 + j) % article.Count;
                    var childStatus = childRow % 4 == 0 ? "unpublished" : childRow % 5 == 0 ? "changed" : "published";
                    pages.Add(new Page(article.Id(childRow), article.Title(childRow), article.Key,
                        ChangesetOf(j == 0 && i == 0 ? "unpublished" : childStatus, changeset, i + j + 1), id, false));
                }
            }
        }
        else
        {
            var doc = content["docPage"];
            var article = content["article"];
            for (var i = 0; i < DocsTopLevel; i++)
            {
                var row = i % doc.Count;
                var status = i == 0 ? "published" : i % 3 == 1 ? "changed" : i % 3 == 2 ? "unpublished" : "published";
                var id = doc.Id(row);
                var hasChildren = i == 0;
                pages.Add(new Page(id, doc.Title(row), doc.Key, ChangesetOf(status, changeset, i), null, hasChildren));
                if (!hasChildren)
                {
                    continue;
                }
                for (var j = 0; j < 3; j++)
                {
                    var childRow = (1000 + j) % doc.Count;
                    pages.Add(new Page(doc.Id(childRow), doc.Title(childRow), doc.Key,
                        ChangesetOf(j == 0 ? "unpublished" : "published", changeset, i + j + 1), id, false));
                }
            }
        }
        if (changeset is not null)
        {
            // A page the changeset makes, at the top of its site.
            var type = site == "main" ? content["article"] : content["docPage"];
            var row = type.Count - 1;
            pages.Insert(0, new Page(type.Id(row), "New page in the changeset", type.Key, "unpublished", null, false));
        }
        return pages;
    }

    private static string ChangesetOf(string status, Guid? changeset, int index) =>
        changeset is not null && index == 1 ? "changed" : status;
}
