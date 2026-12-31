using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What came of a <see cref="NewPage"/>.</summary>
/// <param name="Language">The language that was written.</param>
/// <param name="Fresh">Whether the entry is new, and not only its language.</param>
/// <param name="Later">Whether something was written in the form after this was sent, which isn't in it.</param>
public sealed record Made(EntryRef Entry, string? Language, ChangesetChoice Changeset, bool Fresh, bool Later);

/// <summary>
/// A form for a new entry, or for a new language of one. Each field has the editor of its kind, and what isn't filled in is left out of the call, so that the host gives
/// it what the model says. The host checks everything, and what it finds stands at the field. What is written stays until it is made or thrown away.
/// </summary>
public sealed class NewPage : UserPanel
{
    private const string Empty = "nothing", Copy = "a copy of ";

    /// <summary>One line of the form.</summary>
    /// <param name="Pointer">What the host calls it: <c>fields/heading</c>, or <c>parent</c>.</param>
    private sealed record Part(string Pointer, FieldText Text, bool Needed)
    {
        public FieldEditor? Editor;
        public readonly TextBlock Note = Ui.Text("", 12.5, Ui.Warn, wrap: true), Before = Ui.Text("", 12.5, Ui.Ink3);
    }

    private readonly IFrame _frame;
    private readonly Editing _editing;
    private readonly EditorHelp _help;
    private readonly ReviewedCall _call;
    private readonly TypeInfo _type;
    private readonly EntryDetail? _entry;
    private readonly List<Part> _parts = [];
    private readonly Part? _site, _parent, _locale, _start;
    private readonly StackPanel _form = Ui.Down(16);
    private readonly ScrollViewer _scroll;
    private readonly WorkFoot _foot;
    private readonly Action _close;
    private readonly Action<NewPage, Made> _made;
    private readonly bool _localized;
    private EntryDetail? _source;
    private (string Text, Tone Tone, IReadOnlyList<(string Label, Action Run)> Ways)? _said;
    private bool _starting, _finding;
    private int _round;
    // Goes up with everything that is written.
    private int _writing;

    /// <summary>What it is for, as in "New article".</summary>
    public string Title { get; }
    /// <summary>Whether there is something in it that would be lost.</summary>
    public bool Written => _parts.Any(p => p.Text.Said && p.Text.Base.Raw is null);
    /// <summary>What stands beside the button.</summary>
    public string Said => _said?.Text ?? "";
    public FieldEditor? Editor(string key) => (_parts.Find(p => p.Pointer == $"fields/{key}") ?? _parts.Find(p => p.Pointer == key))?.Editor;
    /// <summary>What the host said of a field.</summary>
    public string Note(string key) => _parts.Find(p => p.Pointer == $"fields/{key}")?.Note.Text ?? "";

    /// <param name="entry">The entry that gets a language, or null for a new entry.</param>
    /// <param name="languages">The languages to choose from.</param>
    /// <param name="language">The one to begin with.</param>
    /// <param name="source">Reads the entry in a language it has, to show what stands there.</param>
    public NewPage(IFrame frame, Editing editing, EditorHelp help, ReviewedCall call, TypeInfo type, IReadOnlyList<Site> sites, IReadOnlyList<string> languages, string? language, EntryDetail? entry,
        Func<Task<EntryDetail>>? source, Action close, Action<NewPage, Made> made)
    {
        (_frame, _editing, _call, _type, _entry, _close, _made) = (frame, editing, call, type, entry, close, made);
        _help = help with { Saves = null, Form = true };
        _localized = type.Fields.Any(f => f.Localized);
        Title = entry is null ? $"New {type.Key}" : $"New language for {entry.Title}";
        if (entry is null)
        {
            if (type.New.Sites.Count > 1) { _site = Place("site", type.New.Sites, null, true); }
            if (type.New.Parents.Count > 0) { _parts.Add(_parent = new("parent", new(new("parent", "ref", false, false) { Editor = InputKind.Entry, Targets = type.New.Parents }) { EmptyIsNothing = true }, type.New.ParentRequired)); }
            if (_localized && languages.Count > 1) { _locale = Place("language", languages, language, true); }
        }
        else
        {
            _locale = Place("language", languages, language, true);
            _start = Place("start with", [Empty, .. entry.Locales.Select(l => Copy + l)], Empty, true);
        }
        var fields = type.Fields.Where(f => f.ReadOnly is null && (entry is null || f.Localized)).ToList();
        // The file comes first, and then what it can't be published without.
        foreach (var field in fields.OrderBy(f => f.Kind == "blob" ? 0 : f.Required ? 1 : 2)) { _parts.Add(new($"fields/{field.Key}", new(field) { EmptyIsNothing = true }, field.Required)); }
        foreach (var part in _parts)
        {
            part.Text.Changed += () =>
            {
                part.Note.Text = "";
                part.Note.IsVisible = false;
                _writing++;
                // A file can come while the changeset is found, and the call was put together without it.
                Halt();
                _call.Drop();
                _said = null;
                if (part == _start) { Editors(); }
                Tell();
            };
        }

        _form.HorizontalAlignment = HorizontalAlignment.Left;
        var body = new Panel { Children = { _form } };
        body.SizeChanged += (_, e) => _form.Width = Math.Min(720, e.NewSize.Width);
        _scroll = Ui.Scroll(body, new(20, 14, 24, 24));
        _foot = new() { Else = Enter };
        var title = Ui.Text(Title.ReplaceLineEndings(" "), 15, weight: FontWeight.SemiBold);
        var head = Ui.Cells("*,Auto", "Auto", title.At(), Ui.IconButton(Ui.Cross, "Back to the list. What you have written stays", close, "Escape").At(1));
        Content = Ui.Box(Ui.Cells("*", "Auto,*,Auto", Ui.Box(head, Ui.Raised, new(20, 4, 8, 4), new(0, 0, 0, 1)).At(), _scroll.At(0, 1), _foot.At(0, 2)), Ui.Surface);
        // Before the editors get them, to which they mean the field's own save.
        AddHandler(KeyDownEvent, (_, e) => { if (e.KeyModifiers == Ui.Command && e.Key is (Key.S or Key.Enter)) { e.Handled = true; Check(); } }, RoutingStrategies.Tunnel);
        this.Named(Title);
        Editors();
        Tell();
        if (source is not null) { _ = SourceAsync(source); }

        Part Place(string name, IReadOnlyList<string> values, string? first, bool needed)
        {
            var field = new FieldInfo(name, "enum", false, needed) { Editor = InputKind.Choice, Choices = [.. values.Select(v => new Core.Choice(v, JsonEdit.Text(v).GetRawText()))] };
            var part = new Part(name == "language" ? "locale" : name, first is null ? new(field) : new(field, new(name, ColumnKind.Text, first, []) { Raw = JsonEdit.Text(first).GetRawText() }), needed);
            _parts.Add(part);
            return part;
        }
    }

    private string? CopiedFrom => _start?.Text.Text is { } from && from.StartsWith(Copy, StringComparison.Ordinal) ? from[Copy.Length..] : null;

    /// <summary>Makes the lines, with what an empty one means now.</summary>
    private void Editors()
    {
        var at = _parts.Find(p => p.Editor?.IsKeyboardFocusWithin == true);
        _form.Children.Clear();
        foreach (var part in _parts)
        {
            // It is what was just pressed.
            if (part == _start && part.Editor is not null) { (part.Editor.Parent as Panel)?.Children.Remove(part.Editor); }
            else
            {
                var field = part.Text.Field;
                var starts = _entry is null && _type.New.Starts.Contains(field.Key) && part.Pointer.StartsWith("fields/", StringComparison.Ordinal);
                part.Editor = new(part.Text, _help with
                {
                    Starts = starts || (CopiedFrom is not null && !part.Needed && part != _locale),
                    Blank = starts ? "Left out, it starts with content of the type's own" : CopiedFrom is { } from && part.Pointer.StartsWith("fields/", StringComparison.Ordinal) ? $"Left out, it is copied from {from}" : part == _parent ? _type.New.ParentRequired ? "" : "Without one, the page is at the top of its site" : "",
                    Reach = _entry is null && _localized && !field.Localized && _locale is not null && part.Pointer.StartsWith("fields/", StringComparison.Ordinal) ? "For all languages" : null,
                });
                part.Editor.Save += () => Next(part);
                part.Editor.Closed += _close;
            }
            var name = Ui.Across(8, Ui.Text(part.Text.Field.Key, 12.5, Ui.Ink, FontWeight.Medium, mono: part.Pointer.StartsWith("fields/", StringComparison.Ordinal)));
            if (part.Needed && part.Text.Base.Raw is null) { name.Children.Add(Ui.Text(part.Pointer.StartsWith("fields/", StringComparison.Ordinal) ? "needed to publish" : "needed", 12, Ui.Ink3)); }
            (part.Note.Parent as Panel)?.Children.Remove(part.Note);
            (part.Before.Parent as Panel)?.Children.Remove(part.Before);
            part.Note.IsVisible = part.Note.Text is { Length: > 0 };
            _form.Children.Add(Ui.Down(4, name, part.Before, part.Editor!, part.Note));
        }
        Sources();
        if (at is not null) { UpdateLayout(); at.Editor!.Enter(); }
    }

    /// <summary>The field that holds the entry's file.</summary>
    private Part? File => _parts.Find(p => p.Text.Field.Kind == "blob");

    /// <summary>Puts a file that the host has into the form. The one that is there already keeps its name and its focal point.</summary>
    public void Put(HostFile file)
    {
        if (File is not { } part || HostFiles.Is(part.Text.Text, file)) { return; }
        part.Text.Text = file.Json;
        Editors();
    }

    /// <summary>Asks what to do with a file when the form was begun with another one. What is written may be about that.</summary>
    /// <returns>Whether there was anything to ask.</returns>
    public bool Offer(HostFile file)
    {
        if (File is not { } part || part.Text.Null || HostFiles.Is(part.Text.Text, file)) { return false; }
        Say($"This form was begun with {HostFiles.Told(part.Text.Text).Name}. {file.Name} is uploaded too.", Tone.Attention,
            ($"Use {Short(file.Name)} here", () => { _said = null; Put(file); Tell(); Enter(); }),
            ($"Start over with {Short(file.Name)}", () => _ = ClearAsync(file)));
        return true;
        static string Short(string name) => name.Length > 28 ? name[..27] + "…" : name;
    }

    private void Next(Part from)
    {
        if (_parts.ElementAtOrDefault(_parts.IndexOf(from) + 1) is { } next) { next.Editor!.Enter(); } else { _foot.Enter(); }
    }

    // What stands in the language it has, for whoever translates it.

    private async Task SourceAsync(Func<Task<EntryDetail>> read)
    {
        try { _source = await read(); Sources(); } catch (Exception e) { if (e is DevToolsException known) { _call.Lost(known); } }
    }

    private void Sources()
    {
        foreach (var part in _parts)
        {
            var text = _source?.Fields.FirstOrDefault(f => part.Pointer == $"fields/{f.Key}")?.Text;
            part.Before.IsVisible = !string.IsNullOrEmpty(text);
            if (string.IsNullOrEmpty(text)) { continue; }
            part.Before.Text = $"{_source!.Locale}: {(text.Length > 300 ? text[..300] : text).ReplaceLineEndings(" ")}";
            ToolTip.SetTip(part.Before, text.Length > 2000 ? text[..2000] : text);
        }
    }

    /// <summary>To what the host said something about, to the file that is missing, or to the first line that is needed and empty.</summary>
    public void Enter()
    {
        UpdateLayout();
        var at = _parts.Find(p => p.Editor!.Error.Length > 0) ?? _parts.Find(p => p.Note.IsVisible) ?? (File is { Text.Null: true } file ? file : null)
            ?? _parts.Find(p => p.Needed && p.Text.Null && !p.Text.Said) ?? _parts.Find(p => p.Pointer.StartsWith("fields/", StringComparison.Ordinal) && p != File) ?? _parts.FirstOrDefault();
        if (at is null) { _foot.Enter(); return; }
        at.Editor!.Enter();
        at.Editor.BringIntoView();
    }

    private void Say(string text, Tone tone, params (string, Action)[] ways) { _said = (text, tone, ways); Tell(); }

    /// <summary>Shows how it stands now.</summary>
    public void Tell()
    {
        var checking = _call.Stage == Stage.Checking || _starting;
        _form.IsEnabled = !checking;
        var (text, tone, ways) = _said ?? ("", Tone.Plain, []);
        var buttons = new List<(string Label, Action Run, bool Primary)>();
        if (checking) { (text, tone) = (_finding ? "Finding the changeset that it goes into" : "The host tries it without changing anything", Tone.Plain); buttons.Add(("Stop", Stop, false)); }
        else if (_call.Unanswered is { } lost)
        {
            (text, tone) = ($"\"{lost}\" had no answer, and may have been carried out.", Tone.Attention);
            buttons.Add(("Ask again", _call.AskAgain, true));
            buttons.Add(("Review", Check, false));
        }
        else if (_editing.Off is { } off) { (text, tone) = (off, Tone.Attention); }
        else
        {
            buttons.Add(("Review", Check, true));
            foreach (var (label, run) in ways) { buttons.Add((label, run, false)); }
            if (Written) { buttons.Add(("Start over", () => _ = ClearAsync(null), false)); }
            if (text.Length == 0)
            {
                text = _parts.Any(p => p.Note.IsVisible) ? "The host has something to say about the marked fields. It can still be made, and published later."
                    : $"It goes into {_editing.Where} as a draft, once you have seen the review.";
            }
        }
        if (_foot.Say(text, tone, buttons) && checking && !_foot.IsKeyboardFocusWithin) { _foot.Enter(); }
    }

    /// <param name="file">What the form begins with instead. Choosing that was the answer to a question already.</param>
    private async Task ClearAsync(HostFile? file)
    {
        if (file is null && Written && !await LeaveCard.LoseAsync(_frame.Overlays, [Title], "start over")) { return; }
        _said = null;
        foreach (var part in _parts.Where(p => p.Text.Said).ToList()) { part.Text.Forget(); }
        if (file is not null) { Put(file); }
        Editors();
        Tell();
        Enter();
    }

    // The check.

    /// <summary>Ends what comes before the check: the form is closed, or says something else now.</summary>
    public void Halt() { if (_starting) { (_starting, _finding, _round) = (false, false, _round + 1); } }

    private void Stop() { if (!_starting) { _call.Stop(); return; } (_starting, _round) = (false, _round + 1); Failed(null); }

    public void Check() => _ = CheckAsync(false);

    /// <param name="again">Asks for the changeset once more.</param>
    /// <param name="add">Whether the person asked for the entry to be added to the changeset.</param>
    private async Task CheckAsync(bool again, bool add = false)
    {
        if (_starting || _call.Stage is Stage.Checking or Stage.Sending || _editing.Off is not null) { return; }
        var input = new JsonObject();
        if (_entry is { } entry) { input["entry"] = entry.Id.ToString(); } else { input["type"] = _type.Key; if (_type.New.Sites is [var only]) { input["site"] = only; } }
        var fields = new JsonObject();
        Part? wrong = null;
        foreach (var part in _parts)
        {
            part.Editor!.Refuse(null);
            if (part == _start) { if (CopiedFrom is { } from) { input["from"] = from; } continue; }
            var own = part.Pointer.StartsWith("fields/", StringComparison.Ordinal);
            if (!part.Text.Said && part.Text.Base.Raw is null)
            {
                // A draft may lack a field, but it can't be made without a place.
                if (part.Needed && !own) { part.Editor.Refuse($"Choose a {part.Text.Field.Key} first."); wrong ??= part; }
                continue;
            }
            if (!part.Text.TryRead(out var json, out var error)) { part.Editor.Refuse(error); wrong ??= part; continue; }
            if (own) { fields[part.Text.Field.Key] = JsonNode.Parse(json); } else { input[part.Pointer] = JsonNode.Parse(json); }
        }
        if (wrong is not null) { Say("Correct what is marked first.", Tone.Bad); wrong.Editor!.Enter(); return; }
        if (fields.Count > 0) { input["fields"] = fields; }
        (_starting, _finding, _said) = (true, true, null);
        var round = ++_round;
        Tell();
        ChangesetChoice changeset;
        string? typed;
        try
        {
            var agreed = await _editing.ForNewAsync(again);
            if (round != _round) { return; }
            EntryDetail? missing = null;
            string? why = null;
            if (agreed is { } to && _entry is { } of)
            {
                missing = await _editing.MissingAsync(of.Id, CopiedFrom ?? of.Locale, to.Changeset);
                if (round != _round) { return; }
                if (missing is not null && (_editing.Here || add)) { why = await _editing.AddAsync(missing, to.Changeset); if (round != _round) { return; } (missing, add) = (null, false); }
            }
            (_starting, _finding) = (false, false);
            if (why is not null) { Say(why, Tone.Bad); return; }
            if (missing is not null) { Say($"{_editing.Where} hasn't got this entry yet, and only the shared draft has it.", Tone.Attention, ("Add it and review", () => _ = CheckAsync(false, true))); _foot.Enter(); return; }
            if (agreed is null) { Tell(); if (IsEffectivelyVisible) { Enter(); } return; }
            (changeset, typed) = agreed.Value;
        }
        catch (Exception e) { if (round != _round) { return; } (_starting, _finding) = (false, false); if (!_call.Lost(e)) { Failed(e as DevToolsException ?? new(Failure.Unexpected, e.Message)); } return; }
        input["changeset"] = changeset.Id.ToString();
        var (language, writing) = (_locale?.Text.Text, _writing);
        var operation = _entry is null ? "entries.create" : "entries.addLocale";
        var call = new OperationCall(operation, input.ToJsonString());
        await _call.CheckAsync(new()
        {
            Operation = operation, Typed = typed,
            Check = (workspace, ct) => workspace.CheckAsync(call, ct),
            Title = _ => _entry is null ? $"Create {_type.Key}" : $"Add {language}",
            Sending = "The host makes it as a draft.",
            Failed = Failed, Refused = Failed, Reviewed = Warned,
            Done = done => _made(this, new(Entry(done.Answer.Json), language, changeset, _entry is null, _writing != writing)),
        });
    }

    private EntryRef Entry(string answer)
    {
        using var json = JsonDocument.Parse(answer);
        var entry = json.RootElement.GetProperty("entry");
        return new(entry.GetProperty("id").GetGuid(), _type.Key, entry.TryGetProperty("sys", out var sys) && sys.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : null);
    }

    /// <summary>What the host's pointer or path leads to: <c>/fields/seo/title</c> to the field seo.</summary>
    private Part? At(string? pointer)
    {
        if (pointer?.Split('/') is not ["", var first, .. var rest]) { return null; }
        var key = first is "fields" or "set" ? rest is [var name, ..] ? $"fields/{name.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)}" : null : first;
        return _parts.Find(p => p.Pointer == key) ?? (first == "from" ? _start : null);
    }

    /// <summary>The host would make it, but not publish it like this. That stands at the fields when the person goes back.</summary>
    private void Warned(Review review)
    {
        foreach (var part in _parts) { (part.Note.Text, part.Note.IsVisible) = ("", false); }
        if (!JsonEdit.TryRead(review.Preview.Json, out var answer, out _) || answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("warnings", out var warnings) || warnings.ValueKind != JsonValueKind.Array) { return; }
        foreach (var warning in warnings.EnumerateArray())
        {
            if (Text(warning, "message") is not { } message || At(Text(warning, "path")) is not { } part) { continue; }
            part.Note.Text = part.Note.Text is { Length: > 0 } before ? $"{before}\n{message}" : message;
            part.Note.IsVisible = true;
        }
        static string? Text(JsonElement of, string key) => of.ValueKind == JsonValueKind.Object && of.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private void Failed(DevToolsException? problem)
    {
        if (problem is null) { Say("Stopped. Nothing was changed.", Tone.Attention); if (IsEffectivelyVisible) { Enter(); } return; }
        var loose = new List<string>();
        foreach (var error in problem.Errors) { if (At(error.Pointer) is { } part) { part.Editor!.Refuse(error.Message); } else { loose.Add(error.Message); } }
        var placed = problem.Errors.Count > loose.Count;
        var text = placed && loose.Count == 0 ? "The host refused it. The reason stands at the field." : problem.Hint is { } hint && hint != problem.Message ? $"{problem.Message} {hint}" : problem.Message;
        // Elsewhere the agreement ends by itself, and only the person can give a new one.
        if (_editing.Here || placed) { Say(text, Tone.Bad); } else { Say(text, Tone.Bad, ("Choose the changeset again", () => _ = CheckAsync(true))); }
        if (IsEffectivelyVisible) { Enter(); }
    }
}
