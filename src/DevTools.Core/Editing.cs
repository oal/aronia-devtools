namespace Aronia.DevTools.Core;

// Saving the draft of an entry in a changeset without a review (docs/plan.md, "Drafts"). Everything else that writes is in Operations.cs.

/// <summary>
/// Where and when an entry was read: its revision, its changeset and its language. Only the host side makes one, and a save needs it, so nothing can be
/// saved on a revision that was put together by hand or read on another host. It follows the <see cref="EntryDetail"/> through <c>with</c>.
/// </summary>
public abstract class EntryReading;

/// <summary>
/// Leave to save drafts in one changeset. Only <see cref="IWorkspace.EditAsync"/> makes one. On this machine it doesn't end. Elsewhere it ends when another
/// changeset is chosen, when the sign-in runs out and after an hour without a save. It always ends with the workspace.
/// </summary>
public abstract class EditTarget
{
    /// <summary>The title of the changeset that a save on this machine makes.</summary>
    public const string NewTitle = "DevTools edits";

    /// <summary>
    /// Where the next save goes, as last read. On this machine a save moves on to another when this one isn't open any more, so look again after each. Null, on
    /// this machine only, until a save has found or made one.
    /// </summary>
    public abstract ChangesetChoice? Changeset { get; }
}

/// <summary>A field's new value as the host's JSON. <see cref="Key"/> is the field's own key, never a path into it.</summary>
public sealed record FieldEdit(string Key, string Json);

/// <summary>What <see cref="IWorkspace.CheckFieldAsync"/> takes, so that a window can turn its button off and say why.</summary>
public static class ManyEntries
{
    /// <summary>The most entries of one review. They are one transaction on the host.</summary>
    public const int Most = 500;

    /// <summary>Why the field can't be set in many entries, as a sentence, or null when it can: plain values, lists of them and references.</summary>
    public static string? WhyNot(FieldInfo field) =>
        field.ReadOnly is { } why ? why
        : field.Kind == "richText" || field.ItemKind == "richText" ? "Rich text is changed in one entry at a time."
        : field.Editor is InputKind.Json or InputKind.File or InputKind.Object ? "This field is changed in one entry at a time."
        : null;

    /// <summary>Why this many entries can't be changed together, as a sentence, or null when they can.</summary>
    public static string? WhyNot(int entries) => entries switch
    {
        < 1 => "Choose at least one entry.",
        > Most => $"At most {Most} entries can be changed together, and {entries.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} are chosen.",
        _ => null,
    };
}

/// <param name="Read">The entry as it was when the editor opened, and not a later reading.</param>
public sealed record DraftSave(EntryDetail Read, IReadOnlyList<FieldEdit> Edits);

/// <summary>A save without an answer. It keeps its key, so asking again never saves twice.</summary>
public abstract class PendingSave;

/// <summary>What became of a save. Unless it is <see cref="Saved"/> or <see cref="Unknown"/>, nothing of the text was saved.</summary>
public abstract record SaveOutcome
{
    private SaveOutcome() { }

    /// <param name="Entry">The entry read again, for the next edit. Null when it was saved and then couldn't be read.</param>
    /// <param name="Undo">A save like any other that puts the old values back. Null when there is nothing to put back, or when it isn't safe.</param>
    /// <param name="Notes">What the host wants a person to look at, as sentences.</param>
    public sealed record Saved(EntryDetail? Entry, DraftSave? Undo, IReadOnlyList<string> Notes) : SaveOutcome;

    /// <summary>Somebody else changed these fields after the person read them.</summary>
    /// <param name="Now">The entry as it is in the target's changeset. The values to show come from it, and the next save has it as <see cref="DraftSave.Read"/>.</param>
    public sealed record Conflict(IReadOnlyList<string> Keys, EntryDetail Now) : SaveOutcome;

    /// <summary>The leave has ended: the changeset isn't open any more, or it is time to ask again. Never on this machine.</summary>
    public sealed record Closed(string Message) : SaveOutcome;

    /// <summary>It wasn't saved. The errors of the host point at <c>/set/key</c>.</summary>
    public sealed record Refused(DevToolsException Problem) : SaveOutcome;

    /// <summary>It may have been saved. Until <see cref="IWorkspace.AskAgainAsync"/> has settled it, every save of the entry gives this, and sends nothing.</summary>
    public sealed record Unknown(PendingSave Save, string Message) : SaveOutcome;
}
