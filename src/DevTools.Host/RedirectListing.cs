using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>A site's redirects, paged, with entries as targets.</summary>
internal static class RedirectListing
{
    public static readonly Listing Info = new("redirects", "Redirects",
        "A site's redirects: the address, where it leads, the status and where it came from.");

    public static readonly IReadOnlyList<RecordColumn> Columns =
    [
        new("from", ColumnKind.Text),
        new("to", ColumnKind.Text),
        new("url", ColumnKind.Text),
        new("status", ColumnKind.Number),
        new("origin", ColumnKind.Text),
        new("entryStatus", ColumnKind.Status),
        new("entry", ColumnKind.Id),
        new("locale", ColumnKind.Text),
        new("expiresAt", ColumnKind.Date),
        new("movedAt", ColumnKind.Date),
    ];

    private static readonly IReadOnlyList<RecordColumn> SiteColumns = [Columns[0], new("site", ColumnKind.Text), .. Columns.Skip(1)];

    /// <summary>
    /// The host answers for one site at a time, and refuses to choose when it serves several. Then the sites follow
    /// each other, each row says whose it is, and <c>Next</c> is the site and the host's cursor in it.
    /// </summary>
    public static async Task<RecordList> ListAsync(Workspace workspace, string? after, CancellationToken ct)
    {
        var sites = workspace.Sites.Select(s => s.Id).ToList();
        if (sites.Count < 2)
        {
            return await PageAsync(workspace, null, after, ct).ConfigureAwait(false);
        }
        var cut = after?.IndexOf(' ', StringComparison.Ordinal) ?? -1;
        var index = cut < 0 ? 0 : sites.IndexOf(after![..cut]);
        if (index < 0)
        {
            throw new DevToolsException(Failure.NotFound, "The site this page belongs to is gone.", "Refresh the list.");
        }
        var cursor = cut < 0 ? null : after![(cut + 1)..];
        while (true)
        {
            var page = await PageAsync(workspace, sites[index], cursor, ct).ConfigureAwait(false);
            if (page.Next is { } next)
            {
                return page with { Next = sites[index] + " " + next };
            }
            index++;
            if (index == sites.Count)
            {
                return page;
            }
            // A site without redirects isn't a page of its own.
            if (page.Records.Count > 0)
            {
                return page with { Next = sites[index] + " " };
            }
            cursor = null;
        }
    }

    private static async Task<RecordList> PageAsync(Workspace workspace, string? site, string? cursor, CancellationToken ct)
    {
        var path = "api/authoring/v1/redirects?limit=" + RecordReader.PageSize;
        path = RecordReader.PageUrl(RecordReader.PageUrl(path, "site", site), "cursor", cursor);
        using var doc = await RecordReader.GetAsync(workspace, path, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var changeset = JsonValues.String(root, "changeset");
        var records = new List<Record>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var locale = JsonValues.String(item, "locale");
                JsonElement to = default;
                var hasTo = item.TryGetProperty("to", out to) && to.ValueKind == JsonValueKind.Object;
                Guid? toId = hasTo ? JsonValues.GuidOf(to, "entry") : null;
                var toType = hasTo ? JsonValues.String(to, "type") ?? "" : "";
                var toTitle = hasTo ? JsonValues.String(to, "title") : null;
                var toUrl = hasTo ? JsonValues.String(to, "url") : null;
                Target? target = toId is { } id
                    ? new EntryTarget(new EntryRef(id, toType, toTitle), locale, changeset)
                    : null;
                var toText = !hasTo ? "gone (410), no target" : toTitle is { Length: > 0 } named ? named : toUrl is { Length: > 0 } url ? url : "nothing published";
                var status = RecordReader.Int(item, "status");
                var origin = JsonValues.String(item, "origin");
                var entryStatus = item.TryGetProperty("entry", out var entry) && entry.ValueKind == JsonValueKind.Object
                    ? JsonValues.String(entry, "status")
                    : origin == "moved" ? "moved" : null;
                Value[] owner = site is null ? [] : [RecordReader.Text(workspace.SiteName(site))];
                records.Add(new Record(null,
                [
                    RecordReader.Text(JsonValues.String(item, "from")),
                    .. owner,
                    RecordReader.Text(toText, !hasTo ? Tone.Quiet : Tone.Plain, target),
                    RecordReader.Text(toUrl),
                    RecordReader.Number(status, status == 410 ? Tone.Quiet : Tone.Plain),
                    RecordReader.Text(origin),
                    RecordReader.Text(entryStatus, EntryTone(entryStatus)),
                    RecordReader.Text(item.TryGetProperty("entry", out var entryElement) && entryElement.ValueKind == JsonValueKind.Object
                        ? JsonValues.String(entryElement, "id")
                        : null),
                    RecordReader.Text(locale),
                    RecordReader.Time(item, "expiresAt"),
                    RecordReader.Time(item, "movedAt"),
                ]));
            }
        }
        return new RecordList(site is null ? Columns : SiteColumns, records, JsonValues.String(root, "next"));
    }

    public static Tone EntryTone(string? status) => status switch
    {
        "published" => Tone.Good,
        "changed" or "scheduled" => Tone.Attention,
        "deleted" => Tone.Bad,
        "draft" or "moved" => Tone.Quiet,
        _ => Tone.Plain,
    };
}
