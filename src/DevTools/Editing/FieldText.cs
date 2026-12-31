using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// What a person has written in one field, apart from any control, so that it is still there when the control is gone. It is kept in memory only.
/// An editor shows one of these, wherever it is: in the drawer, in a form, or over many entries.
/// </summary>
public sealed class FieldText
{
    private string? _text;
    private List<string?>? _items;

    public FieldInfo Field { get; }

    /// <summary>The value that the person started from.</summary>
    public DetailField Base { get; private set; }

    /// <summary>Whether it is written as JSON. A rich text stays what it was opened as.</summary>
    public bool AsJson { get; }

    /// <summary>Whether it is a list with one control for each item.</summary>
    public bool Listed => Field is { Kind: "list", Editor: not (InputKind.Json or InputKind.File) };
    public bool References => !Listed && Field.Kind is "ref" or "refs" or "asset";

    /// <summary>The titles of the entries that the field had, and of those that were chosen since.</summary>
    public Dictionary<string, EntryRef> Known { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Something else is written.</summary>
    public event Action? Changed;
    private void Touch() { (_changed, Said) = (null, true); Changed?.Invoke(); }

    /// <summary>Whether the person has given it any value, null included. Where there is no value to start from, one that wasn't touched says nothing.</summary>
    public bool Said { get; private set; }
    /// <summary>Goes back to where it began, as if nothing had been written.</summary>
    public void Forget() { if (Listed) { _items = IsNull(Base.Raw) ? null : [.. FieldValues.ItemTexts(Field, Base.Raw)]; } else { _text = Shown(Base); } Touch(); Said = false; Changed?.Invoke(); }

    /// <summary>Whether a text that is emptied says nothing, as in a form for something new.</summary>
    public bool EmptyIsNothing { get; init; }

    /// <param name="value">What the field has. Null when there is no value to start from, as in a form.</param>
    public FieldText(FieldInfo field, DetailField? value = null)
    {
        (Field, Base) = (field, value ?? new(field.Key, ColumnKind.Text, null, []));
        AsJson = field.Kind == "list" ? !Listed : FieldValues.EditedAsJson(field, Base);
        foreach (var r in Base.Refs) { Known[r.Id.ToString()] = r; }
        if (Listed) { _items = IsNull(Base.Raw) ? null : [.. FieldValues.ItemTexts(field, Base.Raw)]; }
        else { _text = Shown(Base); }
    }

    private string? Shown(DetailField value) =>
        value.Raw is { } raw && AsJson && !IsNull(raw) && JsonEdit.TryRead(raw, out var json, out _) ? JsonEdit.Pretty(json) : IsNull(value.Raw) ? null : FieldValues.Text(Field, value.Raw);

    private static bool IsNull(string? raw) => raw is null || raw.AsSpan().Trim() is "null";

    /// <summary>The text of its one control. Null is a value of its own, and not the empty text.</summary>
    public string? Text
    {
        get => _text;
        set
        {
            if (EmptyIsNothing && value is { Length: 0 }) { if (Said) { Forget(); } return; }
            // Nothing but null can be meant by an empty number, time or JSON. An empty text is a text, and an empty list a list.
            if (value is { Length: 0 } && Field.Kind is not ("text" or "slug" or "richText" or "refs")) { value = null; }
            if (_text == value) { return; }
            _text = value;
            Touch();
        }
    }

    /// <summary>The items of a list of values. Null when the list is null.</summary>
    public IReadOnlyList<string?>? Items => _items;
    public void SetItem(int at, string? text) { _items![at] = text; Touch(); }
    public void AddItem() { (_items ??= []).Add(Field.ItemKind is "boolean" ? "false" : Field.ItemKind is "enum" && Field.Choices.Count > 0 ? Field.Choices[0].Text : ""); Touch(); }
    public void RemoveItem(int at) { _items!.RemoveAt(at); Touch(); }
    public void MoveItem(int at, int by) { (_items![at], _items[at + by]) = (_items[at + by], _items[at]); Touch(); }

    /// <summary>The ids that a reference has now.</summary>
    public IReadOnlyList<string> Ids => _text is null ? [] : [.. _text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    public void SetIds(IEnumerable<string> ids) => Text = string.Join(", ", ids);

    public bool Null => Listed ? _items is null : _text is null;
    public void SetNull() { if (Listed) { _items = null; } else { _text = null; } Touch(); }

    /// <summary>Whether it says something else than the value it started from.</summary>
    public bool IsChanged => _changed ??= _text is { Length: > Long } text ? text != (_started ??= Shown(Base)) : Differs(Base);
    // It is asked for several times for each key. A long text is only compared, since reading it as Markdown takes longer than a key may.
    public const int Long = 4_000;
    private bool? _changed;
    private string? _started;

    /// <summary>Whether what is written is something else than this value.</summary>
    public bool Differs(DetailField value) => !Listed ? FieldValues.Changed(Field, value.Raw, _text, AsJson)
        : _items is null ? !IsNull(value.Raw) : IsNull(value.Raw) || FieldValues.ChangedItems(Field, value.Raw, _items);

    /// <summary>Whether the value that the person started from isn't there any more. A reference whose title changed still is.</summary>
    public bool Moved(DetailField now) => new FieldText(Field, Base).Differs(now);

    /// <summary>Goes on from the value that is there now, and keeps what is written.</summary>
    public void Rebase(DetailField now) { (Base, _changed, _started) = (now, null, null); foreach (var r in now.Refs) { Known.TryAdd(r.Id.ToString(), r); } }

    /// <summary>What to send. False with a sentence when it can't be read as the field's kind.</summary>
    public bool TryRead(out string json, out string error)
    {
        if (!Null) { return Listed ? FieldValues.TryReadItems(Field, _items!, out json, out error) : FieldValues.TryRead(Field, _text, AsJson, out json, out error); }
        (json, error) = ("null", "");
        return true;
    }

    /// <summary>What Markdown says that rich text can't hold.</summary>
    public IReadOnlyList<string> Notes
    {
        get
        {
            if (Field.Kind != "richText" || AsJson || _text is not { Length: > 0 and <= FieldValues.MaxTextLength } text) { return []; }
            if (!ReferenceEquals(text, _noted.Text)) { _noted = (text, FieldValues.MarkdownNotes(text)); }
            return _noted.Notes;
        }
    }
    private (string? Text, IReadOnlyList<string> Notes) _noted = (null, []);

    /// <summary>What is written, to be read. Null for null.</summary>
    public string? Words => Listed ? _items is null ? null : string.Join(", ", _items) : References ? _text is null ? null : Ids.Count == 0 ? "" : string.Join(", ", Ids.Select(TitleOf)) : _text;
    public string TitleOf(string id) => Known.TryGetValue(id, out var known) ? known.Title ?? $"{known.Type} {id}" : id;
}
