using System.Globalization;
using System.Text;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Changesets: the list, one changeset with its entries, and its diff a page at a time.</summary>
internal static class ChangesetListing
{
    public const string CompareNextPrefix = "compare:";
    public const int ComparePageSize = 10;
    public const int VersionConcurrency = 6;
    public const int ConflictQuoteLength = 60;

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

    private sealed record VersionFields(
        Dictionary<string, string> Canonical,
        Dictionary<string, string?> Text,
        HashSet<string> Withheld,
        string? Error);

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
                    RecordReader.Text(RecordReader.FilterText(item, "sites", workspace.SiteName)),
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
        using var mainDoc = await RecordReader.GetAsync(workspace, mainPath, ct).ConfigureAwait(false);
        var root = mainDoc.RootElement;
        var state = JsonValues.String(root, "state");
        var diff = string.Equals(state, "published", StringComparison.Ordinal)
            ? await ReadCompareSectionAsync(workspace, id, null, ct, more: false).ConfigureAwait(false)
            : await ReadDiffSectionAsync(workspace, id, null, ct, more: false).ConfigureAwait(false);
        return new RecordDetail(
            id,
            Name(root),
            RecordReader.Text(state, StateTone(state)),
            Facts(root, workspace),
            // A published changeset doesn't always say which entries it had. Its changes do.
            EntriesSection(root, id) is RecordsSection { Records.Count: > 0 } entries ? [diff, entries] : [diff],
            JsonValues.Pretty(root));
    }

    public static Task<Section> MoreAsync(Workspace workspace, string id, string after, CancellationToken ct)
    {
        if (after.StartsWith(CompareNextPrefix, StringComparison.Ordinal))
        {
            return ReadCompareSectionAsync(workspace, id, after[CompareNextPrefix.Length..], ct, more: true);
        }
        return ReadDiffSectionAsync(workspace, id, after, ct, more: true);
    }

    private static async Task<Section> ReadDiffSectionAsync(Workspace workspace, string id, string? cursor, CancellationToken ct, bool more)
    {
        var path = $"api/authoring/v1/changesets/{Uri.EscapeDataString(id)}/diff?limit={RecordReader.PageSize}";
        if (!string.IsNullOrEmpty(cursor))
        {
            path += "&cursor=" + Uri.EscapeDataString(cursor);
        }
        if (more)
        {
            using var doc = await RecordReader.GetAsync(workspace, path, ct).ConfigureAwait(false);
            return DiffSection(doc.RootElement, id);
        }
        return await RecordReader.SectionAsync(async () =>
        {
            using var doc = await RecordReader.GetAsync(workspace, path, ct).ConfigureAwait(false);
            return DiffSection(doc.RootElement, id);
        }, note => new ChangesSection("diff", "Changes", []) { Note = note, NoteTone = Tone.Bad }).ConfigureAwait(false);
    }

    private static async Task<Section> ReadCompareSectionAsync(Workspace workspace, string id, string? cursor, CancellationToken ct, bool more)
    {
        var path = $"api/authoring/v1/changesets/{Uri.EscapeDataString(id)}/compare?limit={ComparePageSize}";
        if (!string.IsNullOrEmpty(cursor))
        {
            path += "&cursor=" + Uri.EscapeDataString(cursor);
        }
        try
        {
            using var doc = await RecordReader.GetAsync(workspace, path, ct).ConfigureAwait(false);
            return await CompareSectionAsync(workspace, doc.RootElement, id, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotSignedIn)
        {
            throw;
        }
        catch (DevToolsException) when (more)
        {
            throw;
        }
        catch (DevToolsException e)
        {
            var note = e.Failure == Failure.NotFound
                ? $"This host doesn't have changesets.compare, so a published changeset's changes can't be read. ({RecordReader.ProblemText(e)})"
                : RecordReader.ProblemText(e);
            return new ChangesSection("diff", "Changes", []) { Note = note, NoteTone = Tone.Bad };
        }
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
        var facts = new List<Fact>();
        RecordReader.AddFact(facts, "Kind", RecordReader.Text(JsonValues.String(root, "kind")));
        RecordReader.AddFact(facts, "Owner", RecordReader.Text(root.TryGetProperty("owner", out var owner) ? RecordReader.ActorName(owner) : null));
        RecordReader.AddFact(facts, "Sites", RecordReader.Text(RecordReader.FilterText(root, "sites", workspace.SiteName)));
        RecordReader.AddFact(facts, "Schedule", RecordReader.Time(root, "publishAt"));
        RecordReader.AddFact(facts, "Created", RecordReader.Time(root, "createdAt"));
        RecordReader.AddFact(facts, "Updated", RecordReader.Time(root, "updatedAt"));
        RecordReader.AddFact(facts, "Published", RecordReader.Time(root, "publishedAt"));
        RecordReader.AddFact(facts, "Conflicts", RecordReader.Count(RecordReader.Int(root, "conflicts"), (RecordReader.Int(root, "conflicts") ?? 0) > 0 ? Tone.Attention : Tone.Plain));
        RecordReader.AddFact(facts, "Version", RecordReader.Number(RecordReader.Long(root, "version")));
        RecordReader.AddFact(facts, "Content hash", RecordReader.Text(JsonValues.String(root, "contentHash")));
        RecordReader.AddFact(facts, "Description", RecordReader.Text(JsonValues.String(root, "description")));
        if (root.TryGetProperty("review", out var review) && review.ValueKind == JsonValueKind.Object)
        {
            var (reviewText, reviewTone) = ReviewState(review);
            RecordReader.AddFact(facts, "Review", RecordReader.Text(reviewText, reviewTone));
            if (review.TryGetProperty("requested", out var requested) && requested.ValueKind == JsonValueKind.Object)
            {
                RecordReader.AddFact(facts, "Review requested", RecordReader.Time(requested, "at"));
                RecordReader.AddFact(facts, "Requested by", RecordReader.Text(RecordReader.ActorName(requested.TryGetProperty("by", out var by) ? by : default)));
            }
            if (review.TryGetProperty("approvals", out var approvals) && approvals.ValueKind == JsonValueKind.Array)
            {
                RecordReader.AddFact(facts, "Approvals", RecordReader.Count(approvals.GetArrayLength()));
            }
            if (review.TryGetProperty("rejected", out var rejected) && rejected.ValueKind == JsonValueKind.Object)
            {
                RecordReader.AddFact(facts, "Rejected", RecordReader.Time(rejected, "at"));
                RecordReader.AddFact(facts, "Rejection comment", RecordReader.Text(JsonValues.String(rejected, "comment")));
            }
        }
        if (root.TryGetProperty("failure", out var failure) && failure.ValueKind == JsonValueKind.Object)
        {
            var detail = JsonValues.String(failure, "detail") ?? JsonValues.String(failure, "title") ?? JsonValues.Compact(failure, 300);
            RecordReader.AddFact(facts, "Failure", RecordReader.Text(detail, Tone.Bad));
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
                    RecordReader.Count(conflicts, conflicts > 0 ? Tone.Attention : Tone.Plain),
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
                var structural = new List<(string Kind, string? Locale)>();
                if (entry.TryGetProperty("changes", out var entryChanges) && entryChanges.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in entryChanges.EnumerateArray())
                    {
                        if (JsonValues.String(item, "kind") is { Length: > 0 } kind)
                        {
                            structural.Add((kind, JsonValues.String(item, "locale")));
                        }
                    }
                }
                var action = created ? "create" : structural.Count > 0 ? structural[0].Kind : "update";
                var fields = new List<FieldChange>();
                var notes = new List<Value>();
                for (var i = 1; i < structural.Count; i++)
                {
                    var locale = string.IsNullOrEmpty(structural[i].Locale) ? "" : $" [{structural[i].Locale}]";
                    notes.Add(RecordReader.Text($"Also: {structural[i].Kind}{locale}", Tone.Plain));
                }
                if (entry.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        var locale = JsonValues.String(part, "locale");
                        var prefix = string.IsNullOrEmpty(locale) ? "" : $"[{locale}] ";
                        if (part.TryGetProperty("changes", out var partChanges) && partChanges.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in partChanges.EnumerateArray())
                            {
                                var path = JsonValues.String(item, "path") ?? "";
                                var key = prefix + path;
                                if (JsonValues.Bool(item, "withheld"))
                                {
                                    notes.Add(RecordReader.Text($"Withheld: {key}", Tone.Attention));
                                    continue;
                                }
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
                                notes.Add(RecordReader.Text($"conflict on {field}: published now {ConflictQuote(theirs)}, this draft {ConflictQuote(mine)}", Tone.Bad));
                            }
                        }
                    }
                }
                notes.AddRange(PublishUntilNotes(entry));
                if (VisibilityNote(entry) is { } visibilityNote)
                {
                    notes.Add(visibilityNote);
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

    /// <summary>A short start of a conflict's value, on one line, cut without splitting a surrogate pair.</summary>
    private static string ConflictQuote(string? value)
    {
        if (value is null)
        {
            return "(none)";
        }
        var line = value.ReplaceLineEndings(" ");
        if (line.Length <= ConflictQuoteLength)
        {
            return $"\"{line}\"";
        }
        var cut = ConflictQuoteLength;
        if (char.IsHighSurrogate(line[cut - 1]))
        {
            cut--;
        }
        return $"\"{line[..cut].TrimEnd()}…\"";
    }

    private static IEnumerable<Value> PublishUntilNotes(JsonElement entry)
    {
        if (!entry.TryGetProperty("publishUntil", out var until) || until.ValueKind != JsonValueKind.Object
            || !until.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var locale = JsonValues.String(part, "locale");
            var before = JsonValues.String(part, "before");
            var after = JsonValues.String(part, "after");
            if (string.Equals(before, after, StringComparison.Ordinal))
            {
                continue;
            }
            var prefix = string.IsNullOrEmpty(locale) ? "" : $"[{locale}] ";
            yield return RecordReader.Text($"{prefix}Publish until: {before ?? "(none)"} → {after ?? "(none)"}", Tone.Attention);
        }
    }

    private static Value? VisibilityNote(JsonElement entry)
    {
        if (!entry.TryGetProperty("visibility", out var visibility) || visibility.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var widens = JsonValues.Bool(visibility, "widens");
        var before = VisibilityText(visibility, "before");
        var after = VisibilityText(visibility, "after");
        return RecordReader.Text($"{(widens ? "Visibility widens" : "Visibility")}: {before} → {after}", widens ? Tone.Attention : Tone.Plain);
    }

    private static string VisibilityText(JsonElement visibility, string name)
    {
        if (!visibility.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return "(none)";
        }
        var values = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
            {
                values.Add(text);
            }
        }
        return values.Count == 0 ? "public" : string.Join(", ", values);
    }

    private static async Task<Section> CompareSectionAsync(Workspace workspace, JsonElement root, string changesetId, CancellationToken ct)
    {
        var entries = new List<JsonElement>();
        if (root.TryGetProperty("entries", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in array.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object)
                {
                    entries.Add(entry);
                }
            }
        }
        // Every version on this page, once: a part's before and after, across all its entries.
        var wanted = new Dictionary<string, (string Entry, string Version)>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (JsonValues.String(entry, "entry") is not { Length: > 0 } entryId
                || !entry.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                foreach (var side in (ReadOnlySpan<string>)["before", "after"])
                {
                    if (JsonValues.String(part, side) is { Length: > 0 } version && !wanted.ContainsKey(version))
                    {
                        wanted[version] = (entryId, version);
                    }
                }
            }
        }
        var versions = new Dictionary<string, VersionFields>(StringComparer.Ordinal);
        if (wanted.Count > 0)
        {
            using var slots = new SemaphoreSlim(VersionConcurrency, VersionConcurrency);
            var reads = new List<Task<KeyValuePair<string, VersionFields>>>(wanted.Count);
            foreach (var (version, place) in wanted)
            {
                reads.Add(ReadVersionAsync(workspace, slots, place.Entry, version, ct));
            }
            foreach (var read in await Task.WhenAll(reads).ConfigureAwait(false))
            {
                versions[read.Key] = read.Value;
            }
        }
        var changes = new List<Change>();
        foreach (var entry in entries)
        {
            var entryId = JsonValues.String(entry, "entry") ?? "";
            var type = JsonValues.String(entry, "type") ?? "";
            var title = JsonValues.String(entry, "title");
            var kind = JsonValues.String(entry, "kind");
            var action = ActionFor(kind);
            var fields = new List<FieldChange>();
            var notes = new List<Value>();
            var withheldSeen = new HashSet<string>(StringComparer.Ordinal);
            if (entry.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var locale = JsonValues.String(part, "locale");
                    var prefix = string.IsNullOrEmpty(locale) ? "" : $"[{locale}] ";
                    var beforeId = JsonValues.String(part, "before");
                    var afterId = JsonValues.String(part, "after");
                    if (afterId is null && beforeId is not null)
                    {
                        notes.Add(RecordReader.Text($"Unpublished{(string.IsNullOrEmpty(locale) ? "" : $" [{locale}]")}", Tone.Attention));
                    }
                    VersionFields? before = null;
                    VersionFields? after = null;
                    var failed = false;
                    if (!string.IsNullOrEmpty(beforeId))
                    {
                        if (versions.TryGetValue(beforeId, out var read))
                        {
                            if (read.Error is not null)
                            {
                                notes.Add(RecordReader.Text($"Couldn't read version {beforeId}: {read.Error}", Tone.Attention));
                                failed = true;
                            }
                            else
                            {
                                before = read;
                            }
                        }
                    }
                    if (!string.IsNullOrEmpty(afterId))
                    {
                        if (versions.TryGetValue(afterId, out var read))
                        {
                            if (read.Error is not null)
                            {
                                notes.Add(RecordReader.Text($"Couldn't read version {afterId}: {read.Error}", Tone.Attention));
                                failed = true;
                            }
                            else
                            {
                                after = read;
                            }
                        }
                    }
                    if (failed)
                    {
                        continue;
                    }
                    if (before is not null)
                    {
                        foreach (var key in before.Withheld)
                        {
                            if (withheldSeen.Add(key))
                            {
                                notes.Add(RecordReader.Text($"Withheld: {prefix}{key}", Tone.Attention));
                            }
                        }
                    }
                    if (after is not null)
                    {
                        foreach (var key in after.Withheld)
                        {
                            if (withheldSeen.Add(key))
                            {
                                notes.Add(RecordReader.Text($"Withheld: {prefix}{key}", Tone.Attention));
                            }
                        }
                    }
                    if (before is null && after is not null)
                    {
                        foreach (var (key, canonical) in after.Canonical)
                        {
                            if (canonical != "null")
                            {
                                fields.Add(new FieldChange(prefix + key, null, after.Text.GetValueOrDefault(key)));
                            }
                        }
                    }
                    else if (before is not null && after is null && afterId is null)
                    {
                        foreach (var (key, canonical) in before.Canonical)
                        {
                            if (canonical != "null")
                            {
                                fields.Add(new FieldChange(prefix + key, before.Text.GetValueOrDefault(key), null));
                            }
                        }
                    }
                    else if (before is not null && after is not null)
                    {
                        var keys = new List<string>(after.Canonical.Keys);
                        foreach (var key in before.Canonical.Keys)
                        {
                            if (!after.Canonical.ContainsKey(key))
                            {
                                keys.Add(key);
                            }
                        }
                        foreach (var key in keys)
                        {
                            var oldValue = before.Canonical.GetValueOrDefault(key) ?? "null";
                            var newValue = after.Canonical.GetValueOrDefault(key) ?? "null";
                            if (oldValue != newValue)
                            {
                                fields.Add(new FieldChange(prefix + key, before.Text.GetValueOrDefault(key), after.Text.GetValueOrDefault(key)));
                            }
                        }
                    }
                }
            }
            if (JsonValues.Bool(entry, "beforeMissing"))
            {
                notes.Add(RecordReader.Text("The version this changeset replaced is missing from this database", Tone.Attention));
            }
            if (entry.TryGetProperty("changedAgain", out var again) && again.ValueKind == JsonValueKind.Object)
            {
                var who = RecordReader.ActorName(again.TryGetProperty("by", out var by) ? by : default) ?? "someone";
                var at = JsonValues.Ticks(again, "at");
                var when = at == 0 ? "" : " at " + DateData.Format(at, withTime: true);
                notes.Add(RecordReader.Text($"Published again since by {who}{when}", Tone.Attention));
            }
            if (entry.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array)
            {
                foreach (var page in pages.EnumerateArray())
                {
                    if (page.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var path = JsonValues.String(page, "path");
                    var previous = JsonValues.String(page, "previousPath");
                    if (string.IsNullOrEmpty(previous) || string.Equals(previous, path, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var site = JsonValues.String(page, "site");
                    var pageLocale = JsonValues.String(page, "locale");
                    var where = string.Join(" ", new[] { site, pageLocale }.Where(v => !string.IsNullOrEmpty(v)));
                    var note = string.IsNullOrEmpty(path)
                        ? $"Page taken down at {previous}"
                        : $"Moved from {previous} to {path}";
                    notes.Add(RecordReader.Text(string.IsNullOrEmpty(where) ? note : $"{note} ({where})", Tone.Attention));
                }
            }
            Target? target = Guid.TryParse(entryId, out var guid)
                ? new EntryTarget(new EntryRef(guid, type, title), null, changesetId)
                : null;
            var changeTitle = title is { Length: > 0 } named ? named : type is { Length: > 0 } typed ? typed : entryId;
            changes.Add(new Change(changeTitle, RecordReader.Text(action, ActionTone(action)), target, fields) { Notes = notes });
        }
        return new ChangesSection("diff", "Changes", changes)
        {
            Next = JsonValues.String(root, "next") is { Length: > 0 } next ? CompareNextPrefix + next : null,
            Total = RecordReader.Int(root, "total"),
            Note = changes.Count == 0 ? "No changes." : null,
        };
    }

    private static async Task<KeyValuePair<string, VersionFields>> ReadVersionAsync(Workspace workspace, SemaphoreSlim slots, string entry, string version, CancellationToken ct)
    {
        await slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = $"api/authoring/v1/entries/{Uri.EscapeDataString(entry)}/versions/{Uri.EscapeDataString(version)}";
            using var doc = await RecordReader.GetAsync(workspace, path, ct).ConfigureAwait(false);
            return new(version, ParseVersionFields(doc.RootElement));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotSignedIn)
        {
            throw;
        }
        catch (DevToolsException e)
        {
            return new(version, new VersionFields([], [], [], RecordReader.ProblemText(e)));
        }
        finally
        {
            slots.Release();
        }
    }

    private static VersionFields ParseVersionFields(JsonElement root)
    {
        var canonical = new Dictionary<string, string>(StringComparer.Ordinal);
        var text = new Dictionary<string, string?>(StringComparer.Ordinal);
        var withheld = new HashSet<string>(StringComparer.Ordinal);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("withheld", out var withheldArray) && withheldArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in withheldArray.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
                {
                    withheld.Add(name);
                }
            }
        }
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in fields.EnumerateObject())
            {
                if (withheld.Contains(property.Name))
                {
                    continue;
                }
                canonical[property.Name] = Canonical(property.Value);
                text[property.Name] = JsonValues.ValueText(property.Value);
            }
        }
        return new VersionFields(canonical, text, withheld, null);
    }

    /// <summary>
    /// One stored value as canonical JSON: object properties sorted, references reduced to their id and type, shared
    /// components to their key, type and ref, and the resolved URL, locale and tree of links left out. The version
    /// answer fills those from what is published now, so they can differ while the stored value didn't.
    /// </summary>
    private static string Canonical(JsonElement value)
    {
        var text = new StringBuilder();
        WriteCanonical(text, value);
        return text.ToString();
    }

    private static void WriteCanonical(StringBuilder text, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                WriteCanonicalObject(text, value);
                break;
            case JsonValueKind.Array:
                text.Append('[');
                var first = true;
                foreach (var item in value.EnumerateArray())
                {
                    if (!first)
                    {
                        text.Append(',');
                    }
                    first = false;
                    WriteCanonical(text, item);
                }
                text.Append(']');
                break;
            case JsonValueKind.String:
                WriteQuoted(text, value.GetString() ?? "");
                break;
            case JsonValueKind.Number:
                text.Append(value.GetRawText());
                break;
            case JsonValueKind.True:
                text.Append("true");
                break;
            case JsonValueKind.False:
                text.Append("false");
                break;
            default:
                text.Append("null");
                break;
        }
    }

    private static void WriteCanonicalObject(StringBuilder text, JsonElement value)
    {
        var id = JsonValues.String(value, "id");
        var type = JsonValues.String(value, "type");
        var hasSys = value.TryGetProperty("sys", out var sys) && sys.ValueKind == JsonValueKind.Object;
        if (id is not null && (type is not null || (hasSys && !sys.TryGetProperty("ref", out _))))
        {
            // A reference stub (or a stored reference): its current title, URL and locale are derived.
            text.Append("{\"id\":");
            WriteQuoted(text, id);
            if (type is not null)
            {
                text.Append(",\"type\":");
                WriteQuoted(text, type);
            }
            text.Append('}');
            return;
        }
        var kind = JsonValues.String(value, "kind");
        var isLink = kind is "internal" or "external";
        string? shared = hasSys ? JsonValues.String(sys, "ref") : null;
        var properties = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (property.Name.Equals("sys", StringComparison.Ordinal))
            {
                continue;
            }
            if (isLink && (property.Name.Equals("url", StringComparison.Ordinal) || property.Name.Equals("locale", StringComparison.Ordinal)))
            {
                continue;
            }
            properties[property.Name] = property.Value;
        }
        if (shared is not null)
        {
            // A shared component's fields come from its own entry now.
            properties.Remove("fields");
            properties.Remove("ref");
        }
        text.Append('{');
        var first = true;
        foreach (var (name, property) in properties)
        {
            if (!first)
            {
                text.Append(',');
            }
            first = false;
            WriteQuoted(text, name);
            text.Append(':');
            WriteCanonical(text, property);
        }
        if (shared is not null)
        {
            if (!first)
            {
                text.Append(',');
            }
            WriteQuoted(text, "ref");
            text.Append(':');
            WriteQuoted(text, shared);
        }
        text.Append('}');
    }

    private static void WriteQuoted(StringBuilder text, string value)
    {
        text.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"':
                    text.Append("\\\"");
                    break;
                case '\\':
                    text.Append("\\\\");
                    break;
                case '\b':
                    text.Append("\\b");
                    break;
                case '\f':
                    text.Append("\\f");
                    break;
                case '\n':
                    text.Append("\\n");
                    break;
                case '\r':
                    text.Append("\\r");
                    break;
                case '\t':
                    text.Append("\\t");
                    break;
                default:
                    if (c < 0x20)
                    {
                        text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        text.Append(c);
                    }
                    break;
            }
        }
        text.Append('"');
    }

    private static string? ActionFor(string? kind) => kind switch
    {
        "changed" => "update",
        "created" => "create",
        "moved" => "move",
        "deleted" => "delete",
        "unpublished" => "unpublish",
        null => null,
        _ => kind,
    };

    public static Tone StateTone(string? state) => state switch
    {
        "published" or "approved" => Tone.Good,
        "in_review" or "scheduled" or "publishing" or "failed" => state == "failed" ? Tone.Bad : Tone.Attention,
        "abandoned" => Tone.Quiet,
        _ => Tone.Plain,
    };

    private static Tone ActionTone(string? action) => action switch
    {
        "create" => Tone.Good,
        "delete" or "unpublish" => Tone.Attention,
        _ => Tone.Plain,
    };
}
