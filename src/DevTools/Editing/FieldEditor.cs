using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What an editor needs from the window around it.</summary>
/// <param name="Pick">Lets the person choose an entry of one of these types, or of any when there are none. Null when they don't.</param>
public sealed record EditorHelp(Overlays Overlays, Func<IReadOnlyList<string>, Task<FoundEntry?>> Pick)
{
    /// <summary>What Enter and Ctrl+S do here, as a word in a hint. Null in a form, which is sent as a whole.</summary>
    public string? Saves { get; init; } = "saves";

    /// <summary>What Escape does here, as a sentence in a hint.</summary>
    public string Leaves { get; init; } = "Escape closes";

    /// <summary>Which languages the value goes to, when it is more than the one that is shown.</summary>
    public string? Reach { get; init; }

    /// <summary>What it means when nothing is written, where there is no value to start from. Null where there is one.</summary>
    public string? Blank { get; init; }

    /// <summary>Whether it is in a form for something new, where a value can be left out. Null is then only offered where that says something else.</summary>
    public bool Form { get; init; }

    /// <summary>Whether something of the model's own stands in the field when it is left out.</summary>
    public bool Starts { get; init; }

    /// <summary>Lets the person choose a file for a field that has one. Null where that can't be done.</summary>
    public Action? Replace { get; init; }

    /// <summary>Uploads a file that the person chooses, for what waits for it.</summary>
    public Action<FileUse>? Upload { get; init; }

    /// <summary>Whether the notes on a Markdown text show under it. The drawer has them beside its save button, where they are always in sight.</summary>
    public bool Notes { get; init; } = true;
}

/// <summary>
/// The control for one field, by its kind. It writes into a <see cref="FieldText"/>, so it can be thrown away and made again. Enter in a field of one line asks to
/// save, and Escape asks to close. What that means is for whoever shows it.
/// </summary>
public sealed class FieldEditor : UserPanel
{
    private readonly FieldText _text;
    private readonly EditorHelp _help;
    private readonly StackPanel _notes = Ui.Down(2);
    private readonly TextBlock _error = Ui.Text("", 12.5, Ui.Bad, wrap: true), _hint = Ui.Text("", 12, Ui.Ink3, wrap: true);
    private readonly Tap _null, _out;
    private readonly Decorator _body = new();
    private readonly DispatcherTimer _slow;
    private readonly List<Tap> _chosen = [];
    private Border? _frame;
    private Control? _first;
    private Action _tell = () => { };
    private bool _writing;
    private string? _refused;

    /// <summary>The person asks to save.</summary>
    public event Action? Save;
    /// <summary>The person asks to close it. What is written stays.</summary>
    public event Action? Closed;

    public FieldText Text => _text;
    /// <summary>The control that takes the keyboard.</summary>
    public Control? First => _first;
    public string Error => _error.IsVisible ? _error.Text ?? "" : "";
    public string Hint => _hint.Text ?? "";
    public IReadOnlyList<string> Notes { get; private set; } = [];
    public event Action? Noted;

    public FieldEditor(FieldText text, EditorHelp help)
    {
        (_text, _help) = (text, help);
        _null = new Tap(Ui.Text("Set to null", 12.5, Ui.Accent), SetNull, $"Set {text.Field.Key} to null", new(5, 1));
        _out = new Tap(Ui.Text("Leave it out", 12.5, Ui.Accent), () => { _text.Forget(); Again(); }, $"Leave {text.Field.Key} out", new(5, 1)) { IsVisible = false };
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_notes, AutomationLiveSetting.Polite);
        _slow = new(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => { _slow!.Stop(); Notes_(); Tell(); });
        _slow.Stop();
        Make();
        (_null.VerticalAlignment, _out.VerticalAlignment) = (VerticalAlignment.Top, VerticalAlignment.Top);
        var foot = Ui.Cells("*,Auto,Auto", "Auto", _hint.At(), _out.Margin(8, -2, 0, 0).At(1), _null.Margin(8, -2, 0, 0).At(2));
        Content = Ui.Down(4, _body, _error, _notes, foot);
        _text.Changed += Changed;
        AttachedToVisualTree += (_, _) => { _text.Changed -= Changed; _text.Changed += Changed; };
        DetachedFromVisualTree += (_, _) => { _text.Changed -= Changed; _slow.Stop(); };
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        // The arrows that a control has no use for don't leave the editor.
        KeyDown += (_, e) => { if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right) { e.Handled = true; } };
        Tell();
        Notes_();
    }

    /// <summary>Takes the keyboard. A reference without an entry asks for one at once.</summary>
    /// <param name="ask">Whether the person chose to edit, and didn't only come back.</param>
    public void Enter(bool ask = false)
    {
        _first?.Focus(NavigationMethod.Tab);
        if (_first is TextBox box) { box.CaretIndex = box.Text?.Length ?? 0; }
        if (ask && _text.References && (_text.Ids.Count == 0 || _text.Field.Kind != "refs") && !_text.IsChanged) { Pick(); }
    }

    /// <summary>Shows what the host found wrong, until something else is written.</summary>
    public void Refuse(string? why) { _refused = why; Tell(); }

    private void Changed()
    {
        _refused = null;
        // A long text is looked through when the typing rests, so that a key doesn't wait for it.
        if (_text.Text is { Length: > FieldText.Long }) { _slow.Stop(); _slow.Start(); } else { Notes_(); }
        Tell();
    }

    private void Notes_()
    {
        var before = Notes;
        Notes = _text.Notes;
        if (!before.SequenceEqual(Notes)) { Noted?.Invoke(); }
        if (!_help.Notes) { return; }
        _notes.Children.Clear();
        foreach (var note in Notes) { _notes.Children.Add(Ui.Cells("Auto,*", "Auto", Ui.Icon(Ui.Warning, Ui.Warn, 13).Margin(0, 0, 6).At(), Ui.Text(note, 12.5, Ui.Warn, wrap: true).At(1))); }
        _notes.IsVisible = Notes.Count > 0;
    }

    private bool Files => _text.Field.Kind == "blob" && _help.Replace is not null;
    private bool Lines => _text.AsJson || _text.Field.Kind == "richText" || _text.Text?.Contains('\n') == true;

    private void Tell()
    {
        // A null that nobody touched isn't wrong, and neither is an unreadable text that the host has already.
        var wrong = _refused ?? (!_slow.IsEnabled && _text.IsChanged && !_text.TryRead(out _, out var error) ? error : null);
        (_error.Text, _error.IsVisible) = (wrong, wrong is not null);
        if (_frame is { IsKeyboardFocusWithin: false } frame) { frame.BorderBrush = wrong is null ? Ui.LineStrong : Ui.Bad; }
        var blank = _help.Blank is not null && !_text.Said;
        // In a form a value is left out again, and one that it began with is there to be changed.
        _out.IsVisible = _help.Form && _text.Said && _text.Base.Raw is null;
        _null.IsVisible = _help.Form ? _help.Starts && !(_text.Null && _text.Said) : !_text.Null || blank;
        var parts = new List<string>();
        if (_text.Field.Kind == "richText") { parts.Add(_text.AsJson ? "JSON" : "Markdown"); }
        else if (Files) { }
        else if (_text.AsJson) { parts.Add("JSON"); }
        if (blank) { if (_help.Blank!.Length > 0) { parts.Add(_help.Blank); } } else if (_text.Null) { parts.Add("The value is null"); } else if (!_text.Listed && _text.Text is { Length: 0 }) { parts.Add(_text.References ? "An empty list" : "An empty text"); }
        if (_help.Reach is { } reach) { parts.Add(reach); }
        if (_help.Saves is { } saves)
        {
            parts.Add(_text.References || Files ? _text.IsChanged ? $"Enter {saves}. Space chooses another" : "Enter chooses" : Lines ? Ui.Keys($"Ctrl+S {saves}") : _text.Field.Kind == "text" ? $"Enter {saves}. Shift+Enter breaks the line" : $"Enter {saves}");
            parts.Add(_help.Leaves);
        }
        _hint.Text = string.Join(". ", parts);
        _tell();
    }

    private void SetNull() { _text.SetNull(); Again(); }
    private void Again() { if (_text.Listed || _text.References || Files) { Make(); } _first?.Focus(NavigationMethod.Tab); }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e is { Key: Key.Escape, KeyModifiers: KeyModifiers.None }) { e.Handled = true; Closed?.Invoke(); return; }
        if (e.Key != Key.Enter) { return; }
        if (e.Source is TextBox box)
        {
            if (e.KeyModifiers == KeyModifiers.Shift && _text.Field.Kind == "text" && box.AcceptsReturn)
            {
                e.Handled = true;
                box.SelectedText = "\n";
            }
            else if (e.KeyModifiers == Ui.Command || (e.KeyModifiers == KeyModifiers.None && !Lines)) { e.Handled = true; Save?.Invoke(); }
        }
        else if (e.KeyModifiers == KeyModifiers.None && e.Source is Tap tap && _chosen.Contains(tap) && (_text.References || Files ? _text.IsChanged : tap.On)) { e.Handled = true; Save?.Invoke(); }
    }

    // Controls by kind.

    /// <param name="focus">Which item takes the keyboard, when there are several.</param>
    private void Make(int focus = -1)
    {
        var had = _body.IsKeyboardFocusWithin;
        _chosen.Clear();
        (_frame, _tell) = (null, () => { });
        _body.Child = _text.Listed ? Items(focus) : _text.References ? References() : Files ? File() : One(_text.Field, _text.Field.Kind, () => _text.Text, v => _text.Text = v, _text.Field.Key, out _first);
        if (had) { _first?.Focus(NavigationMethod.Tab); }
        if (_first is not null) { AutomationProperties.SetName(_first, AutomationProperties.GetName(_first) is { Length: > 0 } own && own != _text.Field.Key ? own.StartsWith(_text.Field.Key + ":", StringComparison.Ordinal) ? own : $"{_text.Field.Key}: {own}" : _text.Field.Key); }
    }

    private Control One(FieldInfo field, string kind, Func<string?> get, Action<string?> set, string name, out Control? first)
    {
        if (field.Editor == InputKind.Switch) { return Buttons(["false", "true"], get, set, name, out first); }
        if (field.Editor == InputKind.Choice && field.Choices.Count > 0)
        {
            return field.Choices.Count <= 5 && field.Choices.Sum(c => c.Text.Length + 3) <= 44 ? Buttons([.. field.Choices.Select(c => c.Text)], get, set, name, out first) : FromList(field, get, set, name, out first);
        }
        return Box(kind, get, set, name, out first);
    }

    private Border Framed(Control child)
    {
        var frame = new Border { Child = child, Background = Ui.Surface, BorderBrush = Ui.LineStrong, BorderThickness = new(1), CornerRadius = new(5), Padding = new(9, 1) };
        frame.GotFocus += (_, _) => frame.BorderBrush = Ui.Accent;
        frame.LostFocus += (_, _) => frame.BorderBrush = _error.IsVisible ? Ui.Bad : Ui.LineStrong;
        return _frame = frame;
    }

    private Control Box(string kind, Func<string?> get, Action<string?> set, string name, out Control? first)
    {
        var (prose, long_) = (kind is "text" or "richText" && !_text.AsJson, !_text.Listed && (kind is "text" or "richText" || _text.AsJson));
        var box = Ui.Input(name, "", mono: !prose || kind == "richText", 13);
        var empty = kind switch { "date" => "2027-03-01", "time" => "09:30:00", "instant" => "2027-03-01T09:30:00Z", _ => "" };
        (box.AcceptsReturn, box.TextWrapping, box.MinHeight, box.UndoLimit) = (long_, long_ ? TextWrapping.Wrap : TextWrapping.NoWrap, kind == "richText" || _text.AsJson ? 96 : 28, 200);
        if (long_) { (box.VerticalContentAlignment, box.MaxHeight) = (VerticalAlignment.Top, 360); }
        void Hint() => box.PlaceholderText = get() is not null ? "" : _help.Blank is not null && !_text.Said ? empty.Length > 0 ? $"For example {empty}" : "" : empty.Length > 0 ? $"null, or for example {empty}" : "null";
        box.Text = get() ?? "";
        Hint();
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty || _writing) { return; }
            _writing = true;
            set(box.Text ?? "");
            _writing = false;
            Hint();
        };
        var before = _tell;
        _tell = () => { before(); if (!_writing && (get() ?? "") != (box.Text ?? "")) { _writing = true; box.Text = get() ?? ""; _writing = false; } Hint(); };
        first = box;
        if (kind is not ("date" or "time" or "instant")) { return Framed(box); }
        var now = Ui.Button(kind == "date" ? "Today" : "Now", () =>
        {
            var at = DateTimeOffset.UtcNow;
            box.Text = at.ToString(kind switch { "date" => "yyyy'-'MM'-'dd", "time" => "HH':'mm':'ss", _ => "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'" }, System.Globalization.CultureInfo.InvariantCulture);
            box.CaretIndex = box.Text.Length;
            box.Focus();
        });
        ToolTip.SetTip(now, "In UTC");
        return Ui.Cells("*,Auto", "Auto", Framed(box).At(), now.Margin(6).At(1));
    }

    /// <summary>A button for each value, of which the one that is written is marked. None is for null.</summary>
    private Control Buttons(IReadOnlyList<string> values, Func<string?> get, Action<string?> set, string name, out Control? first)
    {
        var line = new WrapPanel { ItemSpacing = 2 };
        var all = new List<Tap>();
        foreach (var value in values)
        {
            var tap = new Tap(Ui.Text(value, 13), () => set(value), $"{name}: {value}", new(11, 3));
            AutomationProperties.SetControlTypeOverride(tap, AutomationControlType.RadioButton);
            all.Add(tap);
            line.Children.Add(tap);
        }
        _chosen.AddRange(all);
        line.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Left or Key.Right) || e.KeyModifiers != KeyModifiers.None) { return; }
            all[Math.Clamp(all.FindIndex(t => t.IsFocused) + (e.Key == Key.Right ? 1 : -1), 0, all.Count - 1)].Focus(NavigationMethod.Directional);
            e.Handled = true;
        };
        var before = _tell;
        _tell = () => { before(); Mark(); };
        Mark();
        first = all.Find(t => t.On) ?? all[0];
        return new Border { Child = line, Background = Ui.Surface, BorderBrush = Ui.LineStrong, BorderThickness = new(1), CornerRadius = new(5), Padding = new(2), HorizontalAlignment = HorizontalAlignment.Left };

        void Mark()
        {
            for (var i = 0; i < all.Count; i++)
            {
                all[i].On = get() == values[i];
                (((TextBlock)all[i].Child!).Foreground, ((TextBlock)all[i].Child!).FontWeight) = all[i].On ? (Ui.SoftInk, FontWeight.SemiBold) : (Ui.Ink2, FontWeight.Normal);
                AutomationProperties.SetItemStatus(all[i], all[i].On ? "selected" : "");
            }
        }
    }

    /// <summary>One of many values, from a list that can be searched.</summary>
    private Control FromList(FieldInfo field, Func<string?> get, Action<string?> set, string name, out Control? first)
    {
        var text = Ui.Text("", 13);
        Tap? tap = null;
        tap = new Tap(Ui.Cells("*,Auto", "Auto", text.At(), Ui.Icon("M4,6 L8,10 L12,6", Ui.Ink3, 12).At(1)), () =>
        {
            var list = new Chooser($"Choose {name}", "Find a value", "No value fits.", typed => Chooser.Matching(field.Choices.Select(c => new Choice(c.Text, null, c.Text == get() ? "now" : null, () => { _help.Overlays.Close(); set(c.Text); tap!.Focus(NavigationMethod.Tab); })), typed));
            _help.Overlays.Show(Overlays.Card(list, 420).Named($"Choose {name}"), list.Box);
        }, $"{name}: choose a value", new(9, 4)) { Rest = Ui.Surface, Edge = Ui.LineStrong, On = false };
        // Enter chooses until something is chosen, and then saves it.
        tap.AddHandler(KeyDownEvent, (_, e) => { if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.None } && _text.IsChanged) { e.Handled = true; Save?.Invoke(); } }, RoutingStrategies.Tunnel);
        var before = _tell;
        _tell = () => { before(); Say(); };
        Say();
        first = tap;
        return tap;
        void Say() => (text.Text, text.Foreground) = (get() ?? (_help.Blank is not null && !_text.Said ? "Choose a value" : "null"), get() is null ? Ui.Ink3 : Ui.Ink);
    }

    /// <summary>A list of values: a control for each, and what moves or takes it away.</summary>
    private Control Items(int focus)
    {
        var stack = Ui.Down(4);
        var items = _text.Items ?? [];
        _first = null;
        for (var i = 0; i < items.Count; i++)
        {
            var at = i;
            var control = One(_text.Field, _text.Field.ItemKind ?? "", () => _text.Items is { } now && at < now.Count ? now[at] : null, v => _text.SetItem(at, v ?? ""), $"{_text.Field.Key} {at + 1}", out var first);
            stack.Children.Add(Ui.Cells("*,Auto", "Auto", control.At(), Movers(at, items.Count, $"{_text.Field.Key} {at + 1}", by => { _text.MoveItem(at, by); Make(at + by); }, () => { _text.RemoveItem(at); Make(Math.Min(at, _text.Items!.Count - 1)); }).At(1)));
            if (at == focus || _first is null) { _first = first; }
        }
        var add = Ui.Button("Add an item", () => { _text.AddItem(); Make(_text.Items!.Count - 1); _first?.Focus(NavigationMethod.Tab); });
        add.HorizontalAlignment = HorizontalAlignment.Left;
        stack.Children.Add(add);
        _first ??= add;
        return stack;
    }

    private static Control Movers(int at, int count, string name, Action<int> move, Action remove)
    {
        var line = Ui.Across(0);
        if (count > 1)
        {
            var (up, down) = (Ui.IconButton("M4,10 L8,6 L12,10", $"Move {name} up", () => move(-1)), Ui.IconButton("M4,6 L8,10 L12,6", $"Move {name} down", () => move(1)));
            (up.IsEnabled, up.Opacity, down.IsEnabled, down.Opacity) = (at > 0, at > 0 ? 1 : .35, at < count - 1, at < count - 1 ? 1 : .35);
            line.Children.AddRange([up, down]);
        }
        line.Children.Add(Ui.IconButton(Ui.Cross, $"Remove {name}", remove));
        return line.Margin(4);
    }

    /// <summary>The entries that a field refers to, by title, and a way to choose others.</summary>
    private Control References()
    {
        var stack = Ui.Down(2);
        var (ids, many) = (_text.Ids, _text.Field.Kind == "refs");
        for (var i = 0; i < ids.Count; i++)
        {
            var at = i;
            var title = _text.TitleOf(ids[at]);
            void Set(List<string> to) { if (to.Count == 0 && !many) { _text.SetNull(); } else { _text.SetIds(to); } Make(); _first?.Focus(NavigationMethod.Tab); }
            stack.Children.Add(Ui.Cells("*,Auto", "Auto", Ui.Text(title, 13, Ui.Ink).Margin(9).At(),
                Movers(at, many ? ids.Count : 1, title, by => { var to = ids.ToList(); (to[at], to[at + by]) = (to[at + by], to[at]); Set(to); }, () => { var to = ids.ToList(); to.RemoveAt(at); Set(to); }).At(1)));
        }
        if (ids.Count == 0) { stack.Children.Add(Ui.Text(_text.Null && (_help.Blank is null || _text.Said) ? "null" : "No entry", 13, Ui.Ink3).Margin(9, 2)); }
        var choose = Ui.Button(many ? "Add an entry" : ids.Count == 0 ? "Choose an entry" : "Choose another entry", Pick);
        choose.HorizontalAlignment = HorizontalAlignment.Left;
        _chosen.Add(choose);
        _first = choose;
        var frame = Framed(stack);
        frame.Padding = new(0, 2);
        return Ui.Down(5, frame, choose);
    }

    /// <summary>The file that a field has, and a way to choose another.</summary>
    private Control File()
    {
        var stack = Ui.Down(1);
        void Say()
        {
            stack.Children.Clear();
            var (name, about) = HostFiles.Told(_text.Text);
            stack.Children.Add(Ui.Text(name ?? (_help.Form ? "No file yet" : "null"), 13, name is null ? Ui.Ink3 : Ui.Ink, wrap: true));
            if (about is not null) { stack.Children.Add(Ui.Text(about, 12, Ui.Ink3, wrap: true)); }
        }
        _tell = Say;
        Say();
        var replace = Ui.Button(_text.Null ? "Choose a file" : "Replace file", _help.Replace!);
        replace.HorizontalAlignment = HorizontalAlignment.Left;
        _chosen.Add(replace);
        _first = replace;
        var frame = Framed(stack);
        frame.Padding = new(9, 4);
        return Ui.Down(5, frame, replace);
    }

    private async void Pick()
    {
        if (await _help.Pick(_text.Field.Targets) is not { Entry: var entry }) { return; }
        var id = entry.Id.ToString();
        _text.Known[id] = entry;
        if (_text.Field.Kind == "refs") { if (!_text.Ids.Contains(id, StringComparer.OrdinalIgnoreCase)) { _text.SetIds([.. _text.Ids, id]); } } else { _text.SetIds([id]); }
        Make();
        _first?.Focus(NavigationMethod.Tab);
    }
}
