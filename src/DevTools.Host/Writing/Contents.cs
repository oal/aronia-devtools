using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// What a changeset's publish carries, field by field. Its dry run only names the entries, and a person can't agree to that. (The dry run of a single
/// entry's publish has its fields.) It is read after the dry run: when the content changes in between, the host refuses the confirm token and the review is stale.
/// </summary>
internal static class Contents
{
    /// <summary>The changes, or null for an operation that carries none.</summary>
    public static async Task<Section?> ReadAsync(Workspace workspace, OperationCall call, CancellationToken ct)
    {
        if (call.Operation is not ("changesets.publish" or "changesets.schedule" or "changesets.abandon"))
        {
            return null;
        }
        var section = await RecordReader.SectionAsync(async () =>
        {
            using var input = JsonDocument.Parse(call.Json);
            return (await ChangesetListing.RecordAsync(workspace, JsonValues.String(input.RootElement, "changeset") ?? "", ct).ConfigureAwait(false)).Sections[0];
        }, note => new ChangesSection("diff", "Changes", []) { Note = $"What this carries couldn't be read. {note}", NoteTone = Tone.Bad }).ConfigureAwait(false);
        return section is ChangesSection { Next: not null } first
            ? first with { Next = null, Note = $"Only the first {first.Changes.Count} changes are shown. Open the changeset to see the rest.", NoteTone = Tone.Attention }
            : section;
    }
}
