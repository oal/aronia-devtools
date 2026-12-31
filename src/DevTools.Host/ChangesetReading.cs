using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>The changesets that content can be read through, and whether this host can do that.</summary>
internal static class ChangesetReading
{
    private const string Path = "api/authoring/v1/changesets";
    private const int PageSize = 200;
    /// <summary>More than a person looks through. The list says when there are more.</summary>
    public const int Most = 1000;

    /// <summary>The operations that must be there, and the input each must have.</summary>
    private static readonly (string Operation, string? Input)[] Needed =
        [("entries.find", "changeset"), ("entries.get", "changeset"), ("changesets.list", null), ("changesets.get", null)];

    public static string? Missing(IReadOnlyList<Operation> operations)
    {
        foreach (var (name, input) in Needed)
        {
            var operation = operations.FirstOrDefault(o => string.Equals(o.Name, name, StringComparison.Ordinal));
            if (operation is null || (input is not null && !HasInput(operation, input)))
            {
                return "This host can't show content as a changeset has it. A newer version of Aronia can.";
            }
            if (operation.Blocked is not null)
            {
                return "You may not read this host's changesets, so content can't be shown as one has it.";
            }
        }
        return null;
    }

    public static bool HasInput(Operation operation, string input) => operation.Inputs.Any(i => string.Equals(i.Key, input, StringComparison.Ordinal));

    /// <param name="unfinished">Whether the host can leave out the finished ones itself.</param>
    /// <param name="cli">What <c>aronia cs use</c> chose.</param>
    public static async Task<ChangesetList> ListAsync(HostSession session, bool unfinished, string? actor, Guid? cli, CancellationToken ct)
    {
        var found = new List<ChangesetChoice>();
        var seen = new HashSet<Guid>();
        string? after = null;
        for (var read = 0; read < Most; read += PageSize)
        {
            var path = $"{Path}?limit={PageSize}" + (unfinished ? "&finished=false" : "") + (after is null ? "" : $"&after={Uri.EscapeDataString(after)}");
            using var doc = await session.GetJsonAsync(path, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                break;
            }
            foreach (var item in items.EnumerateArray())
            {
                if (Choice(item, actor, cli) is { Finished: false } choice && seen.Add(choice.Id))
                {
                    found.Add(choice);
                }
            }
            after = JsonValues.String(root, "next");
            if (string.IsNullOrEmpty(after))
            {
                return new ChangesetList(found, false);
            }
        }
        return new ChangesetList(found, after is not null);
    }

    public static async Task<ChangesetChoice> GetAsync(HostSession session, Guid id, string? actor, Guid? cli, CancellationToken ct)
    {
        using var doc = await session.GetJsonAsync($"{Path}/{id}", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var choice = Choice(root, actor, cli)
            ?? throw new DevToolsException(Failure.Unexpected, "The host's answer about the changeset can't be read.");
        return choice with { Entries = Entries(root) };
    }

    public static readonly IReadOnlyDictionary<string, long> NoParts = new Dictionary<string, long>();

    /// <summary>The changeset as it is now, with the revision of each part that it has a draft of. The parts are named as in <see cref="PartsAsync"/>.</summary>
    public static async Task<(ChangesetChoice Choice, IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, long>> Parts)> WithPartsAsync(HostSession session, Guid id, CancellationToken ct)
    {
        using var doc = await session.GetJsonAsync($"{Path}/{id}", ct).ConfigureAwait(false);
        var choice = Choice(doc.RootElement, null, null) ?? throw new DevToolsException(Failure.Unexpected, "The host's answer about the changeset can't be read.");
        var found = new Dictionary<Guid, IReadOnlyDictionary<string, long>>();
        if (doc.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in entries.EnumerateArray())
            {
                if (JsonValues.GuidOf(entry, "id") is { } of && entry.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
                    foreach (var part in parts.EnumerateArray())
                    {
                        revisions[JsonValues.String(part, "locale") ?? ""] = RecordReader.Long(part, "revision") ?? 0;
                    }
                    found[of] = revisions;
                }
            }
        }
        return (choice, found);
    }

    /// <summary>What the changeset has drafts of in the entry: the languages, and "" for the fields that every language shares.</summary>
    public static async Task<IReadOnlySet<string>> PartsAsync(HostSession session, Guid id, Guid entry, CancellationToken ct)
    {
        using var doc = await session.GetJsonAsync($"{Path}/{id}", ct).ConfigureAwait(false);
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            return found;
        }
        foreach (var item in entries.EnumerateArray().Where(e => JsonValues.GuidOf(e, "id") == entry))
        {
            if (item.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                found.UnionWith(parts.EnumerateArray().Select(p => JsonValues.String(p, "locale") ?? ""));
            }
        }
        return found;
    }

    private static ChangesetChoice? Choice(JsonElement item, string? actor, Guid? cli)
    {
        if (JsonValues.GuidOf(item, "id") is not { } id)
        {
            return null;
        }
        var state = JsonValues.String(item, "state") ?? "";
        item.TryGetProperty("owner", out var owner);
        // An agent acts for its person, and has changesets of its own.
        var mine = actor is not null && JsonValues.String(owner, "id") == actor && JsonValues.String(item, "kind") is null or "named";
        return new ChangesetChoice(id, ChangesetListing.Name(item), state.Replace('_', ' '), RecordReader.ActorName(owner) ?? "",
            mine, new DateTimeOffset(JsonValues.Ticks(item, "updatedAt"), TimeSpan.Zero))
        {
            Finished = state is "published" or "abandoned",
            UsedByCli = id == cli,
        };
    }

    private static Dictionary<Guid, ChangesetPart> Entries(JsonElement root)
    {
        var parts = new Dictionary<Guid, ChangesetPart>();
        if (!root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            return parts;
        }
        foreach (var entry in entries.EnumerateArray())
        {
            if (JsonValues.GuidOf(entry, "id") is { } id)
            {
                parts[id] = Part(entry);
            }
        }
        return parts;
    }

    private static ChangesetPart Part(JsonElement entry)
    {
        var part = JsonValues.Bool(entry, "created") ? ChangesetPart.Creates : ChangesetPart.Changes;
        if (entry.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
        {
            foreach (var change in changes.EnumerateArray())
            {
                switch (JsonValues.String(change, "kind"))
                {
                    case "delete":
                        return ChangesetPart.Deletes;
                    case "unpublish":
                        part = ChangesetPart.Unpublishes;
                        break;
                }
            }
        }
        return part;
    }
}
