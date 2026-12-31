using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <param name="Changeset">Null when it is the shared draft that was read.</param>
/// <param name="Revision">How many saves the changeset had by then.</param>
internal sealed class DemoReading(DemoWorkspace workspace, Guid? changeset, long revision) : EntryReading
{
    public DemoWorkspace Workspace => workspace;
    public Guid? Changeset => changeset;
    public long Revision => revision;
}

/// <summary>
/// Saves drafts on the made-up hosts by the rules of the real ones (Writing/Saving.cs), so that every outcome can be seen. By hand, the first save of the articles in rows
/// 4, 14 and so on meets a colleague's edit, and the answer to the first one in rows 7, 17 and so on is lost.
/// </summary>
public sealed partial class DemoSaves(DemoWorkspace workspace, DemoContent content, Func<string, string, CancellationToken, Task> ask, Func<DateTimeOffset>? now)
{
    private sealed class Target(ChangesetChoice? changeset) : EditTarget
    {
        public ChangesetChoice? Chosen = changeset;
        public DateTimeOffset Used;
        public override ChangesetChoice? Changeset => Chosen;
    }

    private sealed class Pending(Target target, DraftSave save, bool arrived) : PendingSave { public Target Target => target; public DraftSave Save => save; public bool Arrived => arrived; }

    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Dictionary<Guid, Pending> _pending = [];
    private readonly HashSet<Guid> _met = [];
    private Target? _latest;

    /// <summary>Whether some entries go wrong by themselves the first time. A check turns it off, and says itself what goes wrong.</summary>
    public bool Surprises { get; set; } = true;

    /// <summary>Loses the answer to the next save: after it was carried out (true), or before the host got it.</summary>
    public bool? LoseNext { get; set; }

    /// <summary>Refuses the next save with this.</summary>
    public DevToolsException? RefuseNext { get; set; }

    private DateTimeOffset Now => now?.Invoke() ?? DateTimeOffset.UtcNow;
    private Consent Consent => Consents.For(workspace.EnvironmentKind, workspace.Environment.Url, new Operation("entries.update", "", Effect.Write, []));
    private bool Here => Consent == Consent.Enter;

    /// <summary>What a colleague saves in a changeset.</summary>
    public void Colleague(Guid changeset, Guid entry, string key, string json) => workspace.Changesets.View(changeset).Save(entry, key, json);

    public async Task<EditTarget> EditAsync(Guid? changeset, string? typedName, CancellationToken ct)
    {
        if (await workspace.NoChangesetsAsync(ct) is not null) { throw new DevToolsException(Failure.Refused, "This host can't save drafts in a changeset. A newer version of Aronia can."); }
        if (Consent == Consent.Name && typedName != workspace.Environment.Name) { throw new DevToolsException(Failure.Refused, $"Type the environment's name, {workspace.Environment.Name}, to edit here."); }
        ChangesetChoice? chosen = null;
        if (changeset is { } id)
        {
            try { chosen = await workspace.ChangesetAsync(id, ct); } catch (DevToolsException e) when (Here && e.ChangesetGone) { }
        }
        if (chosen is not { State: "open" })
        {
            if (!Here) { throw new DevToolsException(Failure.Refused, chosen is null ? "Choose a changeset to edit in." : NotOpen(chosen)); }
            chosen = null;
        }
        return _latest = new Target(chosen) { Used = Now };
    }

    private static string NotOpen(ChangesetChoice c) => $"{c.Title} is {(c.State == "abandoned" ? "closed" : c.State)}, so nothing can be saved in it.";

    public async Task<SaveOutcome> SaveAsync(EditTarget target, DraftSave save, CancellationToken ct)
    {
        if (target is not Target mine || save.Read.Reading is not DemoReading read || read.Workspace != workspace) { throw new ArgumentException("It wasn't made by this workspace. Nothing was sent."); }
        await _one.WaitAsync(ct);
        try
        {
            return _pending.TryGetValue(save.Read.Id, out var earlier) ? new SaveOutcome.Unknown(earlier, "An earlier save of this entry has no answer yet. Ask for that one first.")
                : await SaveAsync(mine, save, read, ct);
        }
        finally { _one.Release(); }
    }

    public async Task<SaveOutcome> AskAgainAsync(PendingSave save, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            if (save is not Pending pending || _pending.GetValueOrDefault(pending.Save.Read.Id) != pending) { return Refused("This save has its answer already. Read the entry again."); }
            await ask("save", pending.Save.Read.Id.ToString(), ct);
            _pending.Remove(pending.Save.Read.Id);
            return pending.Arrived ? await SavedAsync(pending.Target, pending.Save, null, ct) : await SaveAsync(pending.Target, pending.Save, (DemoReading)pending.Save.Read.Reading!, ct);
        }
        finally { _one.Release(); }
    }

    private static SaveOutcome.Refused Refused(string why) => new(new DevToolsException(Failure.Refused, why));

    private async Task<SaveOutcome> SaveAsync(Target target, DraftSave save, DemoReading read, CancellationToken ct)
    {
        var id = save.Read.Id;
        var (type, row) = content.Find(id);
        foreach (var edit in save.Edits)
        {
            if (save.Read.Fields.All(f => f.Key != edit.Key)) { return Refused($"'{edit.Key}' isn't a field of this type. Nothing was sent."); }
            try { using var value = JsonDocument.Parse(edit.Json); } catch (JsonException e) { return Refused($"'{edit.Key}' isn't valid JSON: {e.Message}. Nothing was sent."); }
        }
        var edits = save.Edits.Where(e => !Same(e.Json, ValueOf(save.Read, e.Key))).ToList();
        if (edits.Count == 0) { return new SaveOutcome.Saved(save.Read, null, []); }
        if (!Here && target != _latest) { return new SaveOutcome.Closed("Another changeset was chosen since."); }
        if (!Here && Now - target.Used >= TimeSpan.FromHours(1)) { return new SaveOutcome.Closed("Nothing was saved for an hour. Choose the changeset again to go on."); }
        if (target.Chosen is { } chosen)
        {
            // The real one asks for the state when it is over 30 seconds old, and the host says it otherwise.
            try { target.Chosen = workspace.Changesets.Get(chosen.Id) with { Entries = null }; }
            catch (DevToolsException) when (Here) { target.Chosen = null; }
            catch (DevToolsException) { return new SaveOutcome.Closed($"{chosen.Title} is no longer there."); }
            if (target.Chosen is { State: not "open" } ended)
            {
                if (!Here) { return new SaveOutcome.Closed(NotOpen(ended)); }
                target.Chosen = null;
            }
        }
        target.Chosen ??= workspace.Changesets.List().Items.FirstOrDefault(c => c is { Mine: true, State: "open", Title: EditTarget.NewTitle }) ?? workspace.Changesets.Make();
        var changeset = target.Chosen.Id;
        var view = workspace.Changesets.View(changeset);
        if (view.FromSharedDraft(type, row))
        {
            if (!Here) { return Refused("The changeset has no draft of this entry yet. Add the entry to the changeset first."); }
            view.Add(id);
        }
        var first = Surprises && type.Key == "article" && _met.Add(id);
        if (first && row % 10 == 4) { Colleague(changeset, id, edits[0].Key, "\"What a colleague wrote meanwhile\""); }
        await ask("save", $"{id}@{view.Index}", ct);
        if (RefuseNext is { } problem) { RefuseNext = null; return new SaveOutcome.Refused(problem); }
        var there = await workspace.GetAsync(id, save.Read.Locale, ct, changeset);
        var keys = edits.Where(e => (read.Changeset != changeset || view.RevisionOf(id, e.Key, save.Read.Locale) > read.Revision)
            && !Same(ValueOf(save.Read, e.Key), ValueOf(there, e.Key)) && !Same(e.Json, ValueOf(there, e.Key))).Select(e => e.Key).ToList();
        if (keys.Count > 0) { return new SaveOutcome.Conflict(keys, there); }
        var lose = LoseNext ?? (first && row % 10 == 7 ? row % 20 == 7 : null);
        LoseNext = null;
        if (lose != false) { foreach (var edit in edits) { view.Save(id, edit.Key, edit.Json, save.Read.Locale); } }
        if (lose is { } arrived)
        {
            var pending = _pending[id] = new Pending(target, save, arrived);
            return new SaveOutcome.Unknown(pending, $"It may have been saved. No answer from {workspace.Environment.Url.Host}.");
        }
        return await SavedAsync(target, save, new DraftSave(there, [.. edits.Select(e => new FieldEdit(e.Key, ValueOf(there, e.Key)))]), ct);
    }

    private async Task<SaveOutcome> SavedAsync(Target target, DraftSave save, DraftSave? undo, CancellationToken ct)
    {
        target.Used = Now;
        var entry = await workspace.GetAsync(save.Read.Id, save.Read.Locale, ct, target.Chosen!.Id);
        undo ??= new(entry, [.. save.Edits.Select(e => new FieldEdit(e.Key, ValueOf(save.Read, e.Key)))]);
        return new SaveOutcome.Saved(entry, undo with { Read = entry }, []);
    }

    private static string ValueOf(EntryDetail entry, string key)
    {
        using var json = JsonDocument.Parse(entry.Json);
        return json.RootElement.GetProperty("fields").TryGetProperty(key, out var value) ? value.GetRawText() : "null";
    }

    private static bool Same(string a, string b)
    {
        using var left = JsonDocument.Parse(a);
        using var right = JsonDocument.Parse(b);
        return JsonElement.DeepEquals(left.RootElement, right.RootElement);
    }
}
