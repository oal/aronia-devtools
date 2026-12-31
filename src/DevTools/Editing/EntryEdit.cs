using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What is written in one entry, in one language, and what became of its last save. It outlives the drawer that shows it, and is never on disk.</summary>
public sealed class EntryEdit(EntryDetail read, string? asked)
{
    public Guid Id => Read.Id;
    public string Title => Read.Title.Length > 0 ? Read.Title.ReplaceLineEndings(" ") : "(no title)";

    /// <summary>The language that was asked for. Null for the entry's default.</summary>
    public string? Asked => asked;

    /// <summary>The entry as it was when the first of the texts was opened. A later reading doesn't replace it by itself.</summary>
    public EntryDetail Read { get; set; } = read;

    /// <summary>Each field that was opened, also when nothing is changed in it yet.</summary>
    public Dictionary<string, FieldText> Texts { get; } = [];

    /// <summary>The fields that somebody else changed meanwhile, with what is there now. Each waits for the person's choice.</summary>
    public Dictionary<string, DetailField> Conflicts { get; } = [];

    /// <summary>What the host found wrong, by field.</summary>
    public Dictionary<string, string> Errors { get; } = [];

    /// <summary>What came of the last save, as sentences.</summary>
    public string? Said { get; set; }
    public Tone Tone { get; set; }
    public IReadOnlyList<string> Notes { get; set; } = [];

    public bool Saving { get; set; }

    /// <summary>A save whose answer never came. Nothing else of this entry is sent until it is known what became of it.</summary>
    public PendingSave? Pending { get; set; }

    /// <summary>What was sent, which decides what is still unsaved once the answer comes.</summary>
    public IReadOnlyList<FieldEdit> Sent { get; set; } = [];

    /// <summary>Puts the values before the last save back.</summary>
    public DraftSave? Undo { get; set; }
    /// <summary>The last save was an undo, so that the next one brings the new values back.</summary>
    public bool Undone { get; set; }

    /// <summary>The changeset had no draft of the entry, and the host needs the person's word to add it.</summary>
    public bool NeedsAdding { get; set; }

    /// <summary>What was read can't be saved on any more, so the entry is read again first: the environment was opened again, or the reading after a save failed.</summary>
    public bool Stale { get; set; }

    public IEnumerable<FieldText> Changed => Texts.Values.Where(t => t.IsChanged);
    public bool Dirty => Texts.Values.Any(t => t.IsChanged);
    /// <summary>Something would be lost if it were dropped.</summary>
    public bool Matters => Dirty || Saving || Pending is not null;

    /// <summary>
    /// Goes on from a newer reading. A text whose old value isn't there any more waits for the person's choice, unless the new value is what they wrote. The
    /// other texts just stand on the new reading.
    /// </summary>
    public void Rebase(EntryDetail now)
    {
        foreach (var (key, text) in Texts.ToList())
        {
            if (now.Fields.FirstOrDefault(f => f.Key == key) is not { } there) { continue; }
            if (text.IsChanged && text.Differs(there) && text.Moved(there)) { Conflicts[key] = there; continue; }
            Conflicts.Remove(key);
            text.Rebase(there);
        }
        (Read, Stale) = (now, false);
    }
}
