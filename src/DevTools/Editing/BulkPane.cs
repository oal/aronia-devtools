using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// One field for the entries that are picked in the grid (docs/editing.md, section 6): which field, and its new value. The review comes over the place, and nothing is
/// changed before it. The entries can be picked while this is open, and what is written stays until the pane is closed.
/// </summary>
public sealed class BulkPane : UserPanel
{
    private readonly IFrame _frame;
    private readonly Editing _editing;
    private readonly GridSurface _grid;
    private readonly EditorHelp _help;
    private readonly ReviewedCall _call;
    private readonly Action<ChangesetChoice?> _written;
    private readonly Action _close;
    private readonly TextBlock _title = Ui.Text("", 14, weight: FontWeight.SemiBold), _fieldName = Ui.Text("", 13);
    private readonly Tap _choose;
    private readonly Decorator _value = new();
    private readonly Border _foot;
    private readonly TextBlock _emptied = Ui.Text("", 12.5, Ui.Warn, wrap: true);
    private ITable? _table;
    private int _languages;
    private FieldInfo? _field;
    private FieldText? _text;
    private FieldEditor? _editor;
    private (string Text, Tone Tone, IReadOnlyList<(string Label, Action Run)> Ways)? _said;
    private bool _starting;
    // Goes up when the person stops what isn't a check yet.
    private int _round;
    private string? _drawn;

    public FieldInfo? Field => _field;
    public FieldEditor? Editor => _editor;
    /// <summary>What stands beside the button: why it can't be done, or what came of it.</summary>
    public string Said => _said?.Text ?? "";
    public Tap FieldChoice => _choose;
    private int Count => _grid.Picks ? _grid.PickedCount : 0;
    private readonly Func<Task> _listed;
    private static string Entries(int count) => $"{count:N0} {(count == 1 ? "entry" : "entries")}";

    /// <param name="written">It was done, in this changeset.</param>
    /// <param name="listed">Waits until the picked entries are in the list again, after another changeset was chosen.</param>
    public BulkPane(IFrame frame, Editing editing, GridSurface grid, EditorHelp help, ReviewedCall call, Action close, Action<ChangesetChoice?> written, Func<Task> listed)
    {
        (_frame, _editing, _grid, _call, _written, _listed, _close) = (frame, editing, grid, call, written, listed, close);
        _help = help with { Saves = "shows the review", Leaves = "Escape goes to the list", Blank = "Nothing is written yet" };
        _choose = new Tap(Ui.Cells("*,Auto", "Auto", _fieldName.At(), Ui.Icon("M4,6 L8,10 L12,6", Ui.Ink3, 12).At(1)), Choose, "Field: choose one", new(9, 4)) { Rest = Ui.Surface, Edge = Ui.LineStrong };
        _emptied.IsVisible = false;
        var form = Ui.Down(3, Ui.Text("Field", 12.5, Ui.Ink2), _choose, Ui.Text("New value", 12.5, Ui.Ink2).Margin(0, 9, 0, 0), _value, _emptied);
        form.HorizontalAlignment = HorizontalAlignment.Left;
        var body = new Panel { Children = { form } };
        body.SizeChanged += (_, e) => form.Width = Math.Min(620, e.NewSize.Width);
        _foot = Ui.Box(null, Ui.Raised, new(16, 7), new(0, 1, 0, 0));
        AutomationProperties.SetLiveSetting(_foot, AutomationLiveSetting.Polite);
        var head = Ui.Cells("*,Auto", "Auto", _title.At(), Ui.IconButton(Ui.Cross, "Close without changing anything", close, "Escape").At(1));
        Content = Ui.Box(Ui.Cells("*", "Auto,*,Auto", Ui.Box(head, Ui.Raised, new(16, 2, 8, 2), new(0, 0, 0, 1)).At(), Ui.Scroll(body, new(16, 12)).At(0, 1), _foot.At(0, 2)), Ui.Surface);
        // Ctrl+S and Ctrl+Enter go on from anywhere in it.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!e.Handled && e.KeyModifiers == Ui.Command && e.Key is (Key.S or Key.Enter)) { e.Handled = true; Check(); }
        }, RoutingStrategies.Bubble);
        this.Named("Set a field in the selected entries");
    }

    /// <summary>Opens it for a table. A field that can be set is taken from where the person is, and else they are asked.</summary>
    /// <param name="languages">How many languages the site has.</param>
    public void Open(ITable table, int languages, string? key)
    {
        if (_table?.Type.Key != table.Type.Key) { (_field, _text, _editor, _value.Child) = (null, null, null, null); }
        (_table, _languages, _said) = (table, languages, null);
        if (_field is null || (key != _field.Key && _text is not { Said: true }))
        {
            var wanted = table.Type.Fields.FirstOrDefault(f => f.Key == key);
            if (wanted is not null && ManyEntries.WhyNot(wanted) is null) { Take(wanted); }
        }
        Tell();
        UpdateLayout();
        Enter();
        if (_field is null) { Choose(); }
    }

    /// <summary>The table was read again, as through another changeset.</summary>
    public void Use(ITable table) { _table = table; Tell(); }

    /// <summary>Takes the keyboard.</summary>
    public void Enter() { if (_editor is { } editor) { editor.Enter(); } else { _choose.Focus(NavigationMethod.Tab); } }

    private void Choose()
    {
        if (_table is not { } table) { return; }
        string? refused = null;
        // What can be set comes first. The others say why they can't, so that nobody looks for them.
        var fields = table.Type.Fields.Select(f => (Field: f, Why: ManyEntries.WhyNot(f))).OrderBy(f => f.Why is not null).ToList();
        var list = new Chooser("Choose a field", "Find a field", "No field fits.", text => Chooser.Matching(fields.Select(f => new Choice(f.Field.Key, f.Why, f.Why is null ? f.Field.Kind : "not here", () =>
        {
            if (f.Why is { } why) { refused = why; _frame.Say(why); return; }
            _frame.Overlays.Close(false);
            Take(f.Field);
            UpdateLayout();
            _editor!.Enter(ask: true);
        })), text));
        _frame.Overlays.Show(Overlays.Card(list, 520).Named("Choose a field"), list.Box);
    }

    private void Take(FieldInfo field)
    {
        if (field == _field) { return; }
        (_field, _said) = (field, null);
        _text = new(field);
        _text.Changed += () => { _call.Drop(); _said = null; Tell(); };
        _editor = new(_text, _help with { Reach = !field.Localized && _languages > 1 && _table!.Type.Fields.Any(f => f.Localized) ? "For all languages of each entry" : null });
        _editor.Save += Check;
        _editor.Closed += () => _grid.Focus();
        _value.Child = _editor;
        Tell();
    }

    /// <summary>Other entries are picked, so what was said of the ones before no longer holds.</summary>
    public void Picked()
    {
        if (_table is null) { return; }
        // Newer rows of the list are no other choice.
        if (_call.Stage is Stage.Checking or Stage.Review) { if (_checked.SetEquals(_grid.Picked().Select(_table.Id))) { return; } _call.Drop(); }
        // What was done is told until others are picked. An entry may have left the list with its new value.
        if (_said is not { Tone: Tone.Good } || !_checked.IsSupersetOf(_grid.Picks ? _grid.Picked().Select(_table.Id) : [])) { _said = null; }
        Tell();
    }
    private HashSet<Guid> _checked = [];

    private void Say(string text, Tone tone, params (string, Action)[] ways) { _said = (text, tone, ways); Tell(); }

    /// <summary>Shows how it is now.</summary>
    public void Tell()
    {
        if (_table is null) { return; }
        var (count, checking) = (Count, _call.Stage == Stage.Checking || _starting);
        _title.Text = $"Set a field in {(count == 0 ? "no entries" : Entries(count))}";
        _fieldName.Text = _field?.Key ?? "Choose a field";
        _fieldName.Foreground = _field is null ? Ui.Ink3 : Ui.Ink;
        AutomationProperties.SetName(_choose, _field is null ? "Field: choose one" : $"Field: {_field.Key}");
        (_choose.IsEnabled, _value.IsEnabled) = (!checking, !checking);
        _emptied.IsVisible = _text is { Said: true, Null: true };
        _emptied.Text = $"This takes the value away in {Entries(count)}.";

        var (text, tone, ways) = _said ?? ("", Tone.Plain, []);
        var buttons = new List<(string Label, Action Run, bool Primary)>();
        if (checking) { (text, tone) = ($"Reading {Entries(_checked.Count)} once more and asking the host what would happen", Tone.Plain); buttons.Add(("Stop", Stop, false)); }
        else if (_call.Unanswered is { } lost)
        {
            (text, tone) = ($"\"{lost}\" had no answer, and may have been carried out.", Tone.Attention);
            buttons.Add(("Ask again", _call.AskAgain, true));
            buttons.Add(("Review the change", Check, false));
        }
        else if (_editing.Off is { } off) { (text, tone) = (off, Tone.Attention); }
        else if (ManyEntries.WhyNot(count) is { } why && tone != Tone.Good) { (text, tone) = (why, Tone.Attention); }
        else
        {
            foreach (var (label, run) in ways) { buttons.Add((label, run, buttons.Count == 0 && tone != Tone.Good)); }
            if (_field is not null && ways.Count == 0 && ManyEntries.WhyNot(count) is null) { buttons.Add(("Review the change", Check, true)); }
            if (text.Length == 0) { text = "Nothing is changed before you have seen the review."; }
        }
        // The same words don't make it again, or a button would lose the focus.
        var drawn = $"{text}|{tone}|{string.Join('|', buttons.Select(b => b.Label))}";
        if (drawn == _drawn) { return; }
        _drawn = drawn;
        var inside = _foot.IsKeyboardFocusWithin;
        var line = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        foreach (var (label, run, primary) in buttons) { line.Children.Add(Ui.Button(label, run, primary)); }
        var words = Ui.Across(7);
        if (Ui.Sign(tone, 15) is { } sign) { words.Children.Add(sign); }
        var said = Ui.Text(text, 13, tone switch { Tone.Bad => Ui.Bad, Tone.Plain => Ui.Ink2, _ => Ui.Ink }, tone == Tone.Plain ? FontWeight.Normal : FontWeight.Medium, wrap: true);
        Control telling = words.Children.Count == 0 ? said : Ui.Cells("Auto,*", "Auto", Top(words).Margin(0, 1, 8).At(), said.At(1));
        telling.VerticalAlignment = VerticalAlignment.Center;
        _foot.Child = buttons.Count == 0 ? telling : Ui.Down(7, telling, line);
        if (inside || (checking && (IsKeyboardFocusWithin || !_value.IsEnabled))) { (line.Children.FirstOrDefault() ?? _choose).Focus(NavigationMethod.Directional); }

        static T Top<T>(T c) where T : Control { c.VerticalAlignment = VerticalAlignment.Top; return c; }
    }

    // The check.

    private void Stop() { if (!_starting) { _call.Stop(); return; } (_starting, _round) = (false, _round + 1); Failed(null); }

    public void Check() => _ = CheckAsync(false, null);

    /// <param name="again">Asks for the changeset once more.</param>
    /// <param name="typed">The environment's name, when the person has typed it for this already.</param>
    private async Task CheckAsync(bool again, string? typed)
    {
        if (_table is not { } table || _starting || _call.Stage is Stage.Checking or Stage.Sending) { return; }
        if (_field is not { } field || _text is not { } text) { Choose(); return; }
        if (_editing.Off is not null || ManyEntries.WhyNot(Count) is not null) { Tell(); return; }
        if (!text.Said) { Say("Write a value first, or choose Set to null.", Tone.Attention); _editor!.Enter(ask: true); return; }
        // The editor says itself what is wrong.
        if (!text.TryRead(out var json, out var error)) { _editor!.Refuse(error); _editor.Enter(); return; }
        var ids = _grid.Picked().Select(table.Id).ToList();
        _checked = [.. ids];
        if (_editing.Meeting(ids.ToHashSet(), field.Key) is { Count: > 0 } unsaved)
        {
            var (first, one) = (unsaved[0], unsaved.Count == 1);
            Say(one ? $"{first.Title} has something in {field.Key} that isn't saved." : $"{unsaved.Count:N0} of the entries have something in {field.Key} that isn't saved.", Tone.Attention,
                (one ? "Leave it out" : "Leave them out", () => { _said = null; if (Without(unsaved.Select(e => e.Id))) { Check(); } }), (one ? "Show it" : "Show the first", () => _editing.Show(first)));
            return;
        }
        _starting = true;
        _said = null;
        var round = ++_round;
        Tell();
        Agreement? agreed;
        try
        {
            agreed = await _editing.ForReviewAsync(again);
            // Agreeing to another changeset reads the list again, as that has it.
            if (agreed is not null) { await _listed(); }
        }
        catch (Exception e) { if (round != _round) { return; } _starting = false; if (!_call.Lost(e)) { Failed(e as DevToolsException ?? new(Failure.Unexpected, e.Message)); } return; }
        if (round != _round) { return; }
        _starting = false;
        typed = agreed?.Typed ?? typed;
        if (agreed is not null && !_checked.SetEquals(_grid.Picks ? _grid.Picked().Select(_table!.Id) : []))
        {
            Say($"{_editing.Where} has {(Count == 0 ? "none" : $"{Count:N0}")} of the {_checked.Count:N0} entries in this list. The others don't fit the query there.", Tone.Attention,
                Count == 0 ? [] : [("Go on with these", () => _ = CheckAsync(false, typed))]);
            Enter();
            return;
        }
        if (agreed is null || _table is not { } now) { Tell(); if (IsEffectivelyVisible) { Enter(); } return; }
        var edit = new FieldEdit(field.Key, json);
        await _call.CheckAsync(new()
        {
            Operation = "plans.apply", Typed = typed,
            Check = (workspace, ct) => workspace.CheckFieldAsync(agreed.Target, now, ids, edit, ct),
            Title = review => review.NothingToDo is null || review.TakeOut.Count > 0 ? review.Preview.Title : $"Set {field.Key} in {Entries(ids.Count)}",
            Sending = "The entries are read once more, and then all are changed in one call. Until that is sent, Stop changes nothing.",
            Failed = Failed, Refused = Failed,
            Done = _ =>
            {
                Say($"{field.Key} is set in {_reviewed}{(agreed.Target.Changeset is { } c ? $", in {Changesets.Name(c.Title)}" : "")}.", Tone.Good, ("Close", _close));
                _written(agreed.Target.Changeset);
            },
            TakeOut = out_ =>
            {
                if (!Without(out_)) { _call.Back(); Say("None of the chosen entries can be changed this way.", Tone.Attention); return; }
                _call.Back();
                _ = CheckAsync(false, typed);
            },
            Reviewed = review => _reviewed = review.Preview.Title.Split(" in ", 2)[^1],
        });
    }

    // How many entries the review was of, in words.
    private string _reviewed = "";

    /// <summary>Takes entries out of what is picked. Gives whether any is left.</summary>
    private bool Without(IEnumerable<Guid> entries)
    {
        var gone = entries.Select(id => _table!.RowOf(id) ?? -1).ToHashSet();
        var left = _grid.Picked().Where(row => !gone.Contains(row)).ToList();
        if (left.Count == 0) { return false; }
        _grid.Pick(left);
        return true;
    }

    private void Failed(DevToolsException? problem)
    {
        if (problem is null) { Say("Stopped. Nothing was changed.", Tone.Attention); }
        else
        {
            var text = problem.Hint is { } hint && hint != problem.Message ? $"{problem.Message} {hint}" : problem.Message;
            // Elsewhere the agreement ends by itself, and only the person can give a new one.
            if (_editing.Here) { Say(text, Tone.Bad); } else { Say(text, Tone.Bad, ("Review the change", Check), ("Choose the changeset again", () => _ = CheckAsync(true, null))); }
        }
        if (IsEffectivelyVisible) { Enter(); }
    }
}
