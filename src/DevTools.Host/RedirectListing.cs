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

    public static async Task<RecordList> ListAsync(Workspace workspace, string? after, CancellationToken ct)
    {
        var path = RecordReader.PageUrl("api/authoring/v1/redirects?limit=" + RecordReader.PageSize, "cursor", after);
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
                records.Add(new Record(null,
                [
                    RecordReader.Text(JsonValues.String(item, "from")),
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
        return new RecordList(Columns, records, JsonValues.String(root, "next"));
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
