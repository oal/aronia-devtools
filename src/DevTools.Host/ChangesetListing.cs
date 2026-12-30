using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Changesets: the list, one changeset with its entries, and its diff a page at a time.</summary>
internal static class ChangesetListing
{
    public static readonly Listing Info = new("changesets", "Changesets",
        "Changesets under way and finished, with their state, review and what publishing would change.");

    public static readonly IReadOnlyList<RecordColumn> Columns =
    [
        new("title", ColumnKind.Text),
        new("state", ColumnKind.Status),
        new("kind", ColumnKind.Text),
        new("owner", ColumnKind.Text),
        new("sites", ColumnKind.Text),
        new("publishAt", ColumnKind.Date),
        new("updatedAt", ColumnKind.Date),
        new("createdAt", ColumnKind.Date),
        new("publishedAt", ColumnKind.Date),
        new("version", ColumnKind.Number),
        new("id", ColumnKind.Id),
    ];

    private static readonly IReadOnlyList<RecordColumn> EntryColumns =
    [
        new("title", ColumnKind.Text),
        new("type", ColumnKind.Text),
        new("change", ColumnKind.Text),
        new("fields", ColumnKind.Text),
        new("conflicts", ColumnKind.Number),
        new("created", ColumnKind.Boolean),
    ];

    public static async Task<RecordList> ListAsync(Workspace workspace, string? after, CancellationToken ct)
    {
        var path = RecordReader.PageUrl("api/authoring/v1/changesets?limit=" + RecordReader.PageSize, "after", after);
        using var doc = await RecordReader.GetAsync(workspace, path, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var records = new List<Record>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || JsonValues.String(item, "id") is not { Length: > 0 } id)
                {
                    continue;
                }
                var state = JsonValues.String(item, "state");
                records.Add(new Record(id,
                [
                    RecordReader.Text(Name(item)),
                    RecordReader.Text(state, StateTone(state)),
                    RecordReader.Text(JsonValues.String(item, "kind")),
                    RecordReader.Text(item.TryGetProperty("owner", out var owner) ? RecordReader.ActorName(owner) : null),
                    RecordReader.Text(RecordReader.ListText(item, "sites", workspace.SiteName)),
                    RecordReader.Time(item, "publishAt"),
                    RecordReader.Time(item, "updatedAt"),
                    RecordReader.Time(item, "createdAt"),
                    RecordReader.Time(item, "publishedAt"),
                    RecordReader.Number(RecordReader.Long(item, "version")),
                    RecordReader.Text(id),
                ]));
            }
        }
        return new RecordList(Columns, records, JsonValues.String(root, "next"));
    }

    public static async Task<RecordDetail> RecordAsync(Workspace workspace, string id, CancellationToken ct)
    {
        var mainPath = $"api/authoring/v1/changesets/{Uri.EscapeDataString(id)}";
        var mainTask = RecordReader.GetAsync(workspace, mainPath, ct);
        var diffTask = ReadDiffSectionAsync(workspace, id, null, ct);
        await Task.WhenAll(mainTask, diffTask).ConfigureAwait(false);
        using var mainDoc = await mainTask.ConfigureAwait(false);
        var root = mainDoc.RootElement;
        var diff = await diffTask.ConfigureAwait(false);
        var state = JsonValues.String(root, "state");
        return new RecordDetail(
            id,
            Name(root),
            RecordReader.Text(state, StateTone(state)),
            Facts(root, workspace),
            [EntriesSection(root, id), diff],
            JsonValues.Pretty(root));
    }

    public static Task<Section> MoreAsync(Workspace workspace, string id, string after, CancellationToken ct) =>
        ReadDiffSectionAsync(workspace, id, after, ct);

    private static async Task<Section> ReadDiffSectionAsync(Workspace workspace, string id, string? cursor, CancellationToken ct)
    {
        var path = $"api/authoring/v1/changesets/{Uri.EscapeDataString(id)}/diff?limit={RecordReader.PageSize}";
        if (!string.IsNullOrEmpty(cursor))
        {
            path += "&cursor=" + Uri.EscapeDataString(cursor);
        }
        return await RecordReader.SectionAsync(async () =>
        {
            using var doc = await RecordReader.GetAsync(workspace, path, ct).ConfigureAwait(false);
            return DiffSection(doc.RootElement, id);
        }, note => new ChangesSection("diff", "Changes", []) { Note = note }).ConfigureAwait(false);
    }

    public static string Name(JsonElement changeset)
    {
        if (JsonValues.String(changeset, "title") is { Length: > 0 } title)
        {
            return title;
        }
        if (changeset.ValueKind == JsonValueKind.Object
            && changeset.TryGetProperty("owner", out var owner) && owner.ValueKind == JsonValueKind.Object)
        {
            var client = JsonValues.String(owner, "client") is { Length: > 0 } named ? named : "An agent";
            var who = RecordReader.ActorName(owner);
            var kind = JsonValues.String(owner, "kind");
            return kind == "service" || who is null ? $"{client}'s changes" : $"{client}'s changes for {who}";
        }
        return "A changeset";
    }

    private static List<Fact> Facts(JsonElement root, Workspace workspace)
    {
        var state = JsonValues.String(root, "state");
        var facts = new List<Fact>
        {
            new("State", RecordReader.Text(state, StateTone(state))),
            new("Kind", RecordReader.Text(JsonValues.String(root, "kind"))),
            new("Owner", RecordReader.Text(root.TryGetProperty("owner", out var owner) ? RecordReader.ActorName(owner) : null)),
            new("Sites", RecordReader.Text(RecordReader.ListText(root, "sites"))),
            new("Schedule", RecordReader.Time(root, "publishAt")),
            new("Created", RecordReader.Time(root, "createdAt")),
            new("Updated", RecordReader.Time(root, "updatedAt")),
            new("Published", RecordReader.Time(root, "publishedAt")),
            new("Conflicts", RecordReader.Number(RecordReader.Int(root, "conflicts"), (RecordReader.Int(root, "conflicts") ?? 0) > 0 ? Tone.Attention : Tone.Plain)),
            new("Version", RecordReader.Number(RecordReader.Long(root, "version"))),
            new("Content hash", RecordReader.Text(JsonValues.String(root, "contentHash"))),
        };
        if (JsonValues.String(root, "description") is { Length: > 0 } description)
        {
            facts.Add(new Fact("Description", RecordReader.Text(description)));
        }
        if (root.TryGetProperty("review", out var review) && review.ValueKind == JsonValueKind.Object)
        {
            var (reviewText, reviewTone) = ReviewState(review);
            facts.Add(new Fact("Review", RecordReader.Text(reviewText, reviewTone)));
            if (review.TryGetProperty("requested", out var requested) && requested.ValueKind == JsonValueKind.Object)
            {
                facts.Add(new Fact("Review requested", RecordReader.Time(requested, "at")));
                if (RecordReader.ActorName(requested.TryGetProperty("by", out var by) ? by : default) is { Length: > 0 } who)
                {
                    facts.Add(new Fact("Requested by", RecordReader.Text(who)));
                }
            }
            if (review.TryGetProperty("approvals", out var approvals) && approvals.ValueKind == JsonValueKind.Array)
            {
                facts.Add(new Fact("Approvals", RecordReader.Number(approvals.GetArrayLength())));
            }
            if (review.TryGetProperty("rejected", out var rejected) && rejected.ValueKind == JsonValueKind.Object)
            {
                facts.Add(new Fact("Rejected", RecordReader.Time(rejected, "at")));
                if (JsonValues.String(rejected, "comment") is { Length: > 0 } comment)
                {
                    facts.Add(new Fact("Rejection comment", RecordReader.Text(comment)));
                }
            }
        }
        if (root.TryGetProperty("failure", out var failure) && failure.ValueKind == JsonValueKind.Object)
        {
            var detail = JsonValues.String(failure, "detail") ?? JsonValues.String(failure, "title") ?? JsonValues.Compact(failure, 300);
            facts.Add(new Fact("Failure", RecordReader.Text(detail, Tone.Bad)));
        }
        return facts;
    }

    private static (string Text, Tone Tone) ReviewState(JsonElement review)
    {
        if (JsonValues.Bool(review, "approved"))
        {
            return ("approved", Tone.Good);
        }
        if (JsonValues.Bool(review, "approvalStale"))
        {
            return ("approval stale", Tone.Attention);
        }
        if (review.TryGetProperty("rejected", out var rejected) && rejected.ValueKind == JsonValueKind.Object)
        {
            return ("rejected", Tone.Bad);
        }
        if (review.TryGetProperty("requested", out var requested) && requested.ValueKind == JsonValueKind.Object)
        {
            return ("requested", Tone.Attention);
        }
        return ("none", Tone.Plain);
    }

    private static RecordsSection EntriesSection(JsonElement root, string changesetId)
    {
        var rows = new List<Record>();
        if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || JsonValues.GuidOf(entry, "id") is not { } entryId)
                {
                    continue;
                }
                var type = JsonValues.String(entry, "type") ?? "";
                var title = JsonValues.String(entry, "title");
                var created = JsonValues.Bool(entry, "created");
                var fields = new List<string>();
                var conflicts = 0;
                if (entry.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        var locale = JsonValues.String(part, "locale");
                        var changed = RecordReader.Strings(part, "changedFields");
                        if (changed.Count > 0)
                        {
                            fields.Add((string.IsNullOrEmpty(locale) ? "" : $"[{locale}] ") + string.Join(", ", changed));
                        }
                        if (part.TryGetProperty("conflicts", out var partConflicts) && partConflicts.ValueKind == JsonValueKind.Array)
                        {
                            conflicts += partConflicts.GetArrayLength();
                        }
                    }
                }
                var structural = new List<string>();
                if (entry.TryGetProperty("changes", out var structure) && structure.ValueKind == JsonValueKind.Array)
                {
                    foreach (var change in structure.EnumerateArray())
                    {
                        if (JsonValues.String(change, "kind") is { Length: > 0 } kind)
                        {
                            structural.Add(kind);
                        }
                    }
                }
                var what = created ? "created" : structural.Count > 0 ? string.Join(", ", structural) : "changed";
                var target = new EntryTarget(new EntryRef(entryId, type, title), null, changesetId);
                rows.Add(new Record(entryId.ToString(),
                [
                    RecordReader.Text(title ?? entryId.ToString(), target: target),
                    RecordReader.Text(type),
                    RecordReader.Text(what, Tone.Plain),
                    RecordReader.Text(string.Join("; ", fields)),
                    RecordReader.Number(conflicts, conflicts > 0 ? Tone.Attention : Tone.Plain),
                    RecordReader.Text(created ? "true" : "false"),
                ]));
            }
        }
        return new RecordsSection("entries", "Entries", EntryColumns, rows)
        {
            Note = rows.Count == 0 ? "No entries." : null,
        };
    }

    private static ChangesSection DiffSection(JsonElement root, string changesetId)
    {
        var changes = new List<Change>();
        if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var entryId = JsonValues.GuidOf(entry, "entry");
                var type = JsonValues.String(entry, "type") ?? "";
                var title = JsonValues.String(entry, "title");
                var created = JsonValues.Bool(entry, "created");
                var structural = new List<string>();
                if (entry.TryGetProperty("changes", out var entryChanges) && entryChanges.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in entryChanges.EnumerateArray())
                    {
                        if (JsonValues.String(item, "kind") is { Length: > 0 } kind)
                        {
                            structural.Add(kind);
                        }
                    }
                }
                var action = created ? "create" : structural.Count > 0 ? structural[0] : "update";
                var fields = new List<FieldChange>();
                var notes = new List<Value>();
                if (entry.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        var locale = JsonValues.String(part, "locale");
                        if (part.TryGetProperty("changes", out var partChanges) && partChanges.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in partChanges.EnumerateArray())
                            {
                                var path = JsonValues.String(item, "path") ?? "";
                                var key = string.IsNullOrEmpty(locale) ? path : $"[{locale}] {path}";
                                var before = item.TryGetProperty("before", out var beforeValue) ? JsonValues.ValueText(beforeValue) : null;
                                var after = item.TryGetProperty("after", out var afterValue) ? JsonValues.ValueText(afterValue) : null;
                                fields.Add(new FieldChange(key, before, after));
                            }
                        }
                        if (part.TryGetProperty("conflicts", out var conflicts) && conflicts.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var conflict in conflicts.EnumerateArray())
                            {
                                var field = JsonValues.String(conflict, "field") ?? "";
                                var theirs = conflict.TryGetProperty("theirs", out var theirsValue) ? JsonValues.ValueText(theirsValue) : null;
                                var mine = conflict.TryGetProperty("mine", out var mineValue) ? JsonValues.ValueText(mineValue) : null;
                                notes.Add(RecordReader.Text($"conflict on {field}: published now {theirs ?? "(none)"}, this draft {mine ?? "(none)"}", Tone.Bad));
                            }
                        }
                    }
                }
                if (entry.TryGetProperty("visibility", out var visibility) && visibility.ValueKind == JsonValueKind.Object && JsonValues.Bool(visibility, "widens"))
                {
                    notes.Add(RecordReader.Text("visibility widens", Tone.Attention));
                }
                Target? target = entryId is { } id ? new EntryTarget(new EntryRef(id, type, title), null, changesetId) : null;
                var changeTitle = title is { Length: > 0 } named ? named : type is { Length: > 0 } typed ? typed : entryId?.ToString() ?? "";
                changes.Add(new Change(changeTitle, RecordReader.Text(action, ActionTone(action)), target, fields) { Notes = notes });
            }
        }
        return new ChangesSection("diff", "Changes", changes)
        {
            Next = JsonValues.String(root, "next"),
            Total = RecordReader.Int(root, "total"),
            Note = changes.Count == 0 ? "No changes." : null,
        };
    }

    public static Tone StateTone(string? state) => state switch
    {
        "published" or "approved" => Tone.Good,
        "in_review" or "scheduled" or "publishing" or "failed" => state == "failed" ? Tone.Bad : Tone.Attention,
        "abandoned" => Tone.Quiet,
        _ => Tone.Plain,
    };

    private static Tone ActionTone(string action) => action switch
    {
        "create" => Tone.Good,
        "delete" or "unpublish" => Tone.Attention,
        _ => Tone.Plain,
    };
}
