using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What a form asks of the place it is in.</summary>
public interface IFormHelp
{
    Overlays Overlays { get; }
    /// <summary>Values to choose from for a kind that suggests them. Others are taken too.</summary>
    Task<IReadOnlyList<Suggested>> SuggestAsync(InputKind kind);
    /// <summary>Lets the person find an entry. Null when they choose none.</summary>
    Task<FoundEntry?> PickEntryAsync();
    /// <summary>Lets the person choose a file on this machine to upload. Null when they choose none.</summary>
    Task<string?> PickFileAsync() => Task.FromResult<string?>(null);
    /// <summary>Something in the input is another than it was.</summary>
    void Edited();
}

/// <summary>A value that a form suggests, with what tells it from the others.</summary>
public sealed record Suggested(string Value, string? Label);

/// <summary>
/// The controls of a form. What is required comes first, then what is filled in, and what is left out is a name to press, so many optional inputs don't make a
/// wall of fields. The controls are made again when their number changes. What is typed is in the <see cref="Draft"/>.
/// </summary>
public sealed class FormView : UserPanel
{
    private const double Widest = 720;
    private readonly Draft _draft;
    private readonly IFormHelp _help;
    private readonly StackPanel _all = new() { Spacing = 16, MaxWidth = Widest, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Dictionary<string, Field> _fields = [];
    // The names of what is left out, to press.
    private readonly Dictionary<string, Tap> _names = [];
    private readonly StackPanel _general = Ui.Down(4);
    private List<InputError> _told = [];

    /// <param name="Focus">Where the keyboard goes for this field.</param>
    /// <param name="Tell">Shows the field's state and errors again.</param>
    private sealed record Field(Control Whole, Func<Control?> Focus, Action Tell);

    /// <summary>The inputs that have a control now, as JSON Pointers.</summary>
    public IReadOnlyCollection<string> Shown => _fields.Keys;

    public FormView(Draft draft, IFormHelp help)
    {
        (_draft, _help) = (draft, help);
        Content = _all;
        // The controls fill the width up to a limit, which a stretched panel wouldn't keep at the left.
        SizeChanged += (_, e) => _all.Width = Math.Min(Widest, e.NewSize.Width);
        Build();
    }

    // The whole.

    public void Build(string? focus = null)
    {
        focus ??= _fields.FirstOrDefault(f => f.Value.Whole.IsKeyboardFocusWithin && !_fields.Any(o => o.Key.StartsWith(f.Key + "/", StringComparison.Ordinal) && o.Value.Whole.IsKeyboardFocusWithin)).Key;
        _all.Children.Clear();
        _fields.Clear();
        _names.Clear();
        _all.Children.Add(_general);
        if (_draft.Text is not null) { _all.Children.Add(Text()); }
        else
        {
            var operation = _draft.Operation;
            Inside(_all, operation.Inputs, [], where: () => Where_(operation));
            foreach (var key in Unknown()) { _all.Children.Add(One(new Input(key, InputKind.Json, false) { Description = "The operation doesn't say that it takes this." }, [key])); }
            if (operation.Inputs.Count == 0 && _all.Children.Count == 1) { _all.Children.Add(Ui.Text("This operation takes no input.", 13, Ui.Ink2)); }
        }
        Tell();
        if (focus is not null) { UpdateLayout(); Go(focus); }
    }

    private IEnumerable<string> Unknown()
    {
        using var document = JsonDocument.Parse(_draft.Form.Json, new() { MaxDepth = 1000 });
        return [.. document.RootElement.EnumerateObject().Select(p => p.Name).Where(n => _draft.Operation.Inputs.All(i => i.Key != n))];
    }

    /// <summary>The inputs of an operation or of an object: those that show, and the names of the others.</summary>
    private void Inside(StackPanel to, IReadOnlyList<Input> inputs, string[] at, Func<Control?>? where = null)
    {
        bool Shows(Input i) { string[] path = [.. at, i.Key]; var pointer = Draft.Pointer(path); return i.Required || _draft.Get(path) is not null || _draft.Opened(pointer) || _draft.Unread(pointer) is not null; }
        // The fields are known in the order they are made in, which is how the first one to fill in is found.
        bool Place(Input i) => where is not null && i.Key is "changeset" or "target";
        foreach (var input in inputs.Where(i => i.Required && !Place(i))) { to.Children.Add(One(input, [.. at, input.Key])); }
        var one = where?.Invoke();
        if (one is not null) { to.Children.Add(one); }
        List<Input> rest = [.. inputs.Where(i => one is null ? !i.Required || Place(i) : !i.Required && !Place(i))];
        foreach (var input in rest.Where(Shows)) { to.Children.Add(One(input, [.. at, input.Key])); }
        var left = rest.Where(i => !Shows(i)).ToList();
        if (left.Count == 0) { return; }
        var names = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        foreach (var input in left)
        {
            string[] path = [.. at, input.Key];
            var pointer = Draft.Pointer(path);
            var tap = new Tap(Ui.Across(5, Ui.Icon(Plus, Ui.Ink3, 11), Ui.Text(input.Key, 12.5, Ui.Ink2, mono: true)), () => { _draft.Open(pointer); Build(pointer); }, $"Fill in {input.Key}", new(8, 3)) { Edge = Ui.Line };
            ToolTip.SetTip(tap, input.Description is null ? Inputs.About(input) : $"{input.Description}\n{Inputs.About(input)}");
            names.Children.Add(tap);
            _names[pointer] = tap;
        }
        to.Children.Add(Ui.Down(6, Ui.Text("Left out. Press one to fill it in.", 12.5, Ui.Ink3), names));
    }

    private const string Plus = "M8,3 L8,13 M3,8 L13,8", Down = "M4,6 L8,10.5 L12,6";

    /// <summary>Shows what is wrong where it is wrong, and at the top what has no field of its own.</summary>
    public void Tell()
    {
        // What is only missing isn't wrong before the person has tried to go on.
        var stops = _draft.Stops.ToHashSet();
        _told = [.. _draft.Errors.Where(e => _draft.Tried || _draft.Text is not null || _draft.Unread(e.Pointer) is { Length: > 0 } || !stops.Contains(e))];
        foreach (var field in _fields.Values) { field.Tell(); }
        _general.Children.Clear();
        foreach (var e in _draft.Text is not null ? _told : [.. _told.Where(e => Nearest(e.Pointer) is null)]) { _general.Children.Add(Wrong(e.Pointer.Length > 0 ? $"{e.Pointer}: {e.Message}" : e.Message)); }
        _general.IsVisible = _general.Children.Count > 0;
    }

    /// <summary>The field that an error is told at: its own, or the closest one around it.</summary>
    private string? Nearest(string pointer)
    {
        if (pointer is "/target" && !_fields.ContainsKey(pointer)) { pointer = "/changeset"; }
        for (; pointer.Length > 0; pointer = pointer[..pointer.LastIndexOf('/')]) { if (_fields.ContainsKey(pointer)) { return pointer; } }
        return null;
    }

    private static Control Wrong(string text) => Ui.Cells("Auto,*", "Auto", Top(Ui.Icon(Ui.Stop, Ui.Bad, 14)).Margin(0, 2, 6).At(), Ui.Selectable(text, 13, Ui.Bad).At(1));
    private static T Top<T>(T c) where T : Control { c.VerticalAlignment = VerticalAlignment.Top; return c; }

    /// <summary>Puts the keyboard at a field, or at the one around it.</summary>
    public bool Go(string pointer)
    {
        if (_names.TryGetValue(pointer, out var name)) { name.BringIntoView(); return name.Focus(NavigationMethod.Tab); }
        if (Nearest(pointer) is not { } at) { return false; }
        var field = _fields[at];
        field.Whole.BringIntoView();
        return field.Focus() is { } control && control.Focus(NavigationMethod.Tab);
    }

    /// <summary>Goes to the first thing that is wrong, from the top.</summary>
    public void GoWrong()
    {
        var wrong = _draft.Errors.Select(e => Nearest(e.Pointer)).ToHashSet();
        if (_draft.Text is not null) { Go(""); _whole?.Focus(); return; }
        if (_fields.Keys.FirstOrDefault(wrong.Contains) is { } first) { Go(first); }
    }

    /// <summary>Goes to the first input that isn't filled in and has to be.</summary>
    /// <returns>False when there is none.</returns>
    public bool GoMissing()
    {
        if (_draft.Text is not null) { return _whole?.Focus() == true; }
        var missing = _draft.Stops.Select(e => Nearest(e.Pointer)).ToHashSet();
        return _fields.Keys.FirstOrDefault(missing.Contains) is { } first && Go(first);
    }

    // The input as text.

    private TextBox? _whole;

    private Control Text()
    {
        var box = _whole = Ui.Input("The input as JSON", "{ }", mono: true, 12.5);
        (box.AcceptsReturn, box.TextWrapping, box.MinHeight, box.Text) = (true, TextWrapping.Wrap, 220, _draft.Text);
        box.VerticalContentAlignment = VerticalAlignment.Top;
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { _draft.Write(box.Text ?? ""); Tell(); _help.Edited(); } };
        return Framed(box);
    }

    // One field.

    /// <param name="item">Its place in a list, when it is an item there.</param>
    private Control One(Input input, string[] path, int? item = null)
    {
        var pointer = Draft.Pointer(path);
        var required = input.Required && item is null;
        var label = item is { } n ? $"{n + 1}" : input.Key;
        var spoken = item is null ? input.Key : $"{path[^2]} {label}";
        var errors = Ui.Down(3);
        var word = Ui.Text("", 12, Ui.Ink3);
        Tap? state = null;
        state = new Tap(Ui.Across(4, word, Ui.Icon(Down, Ui.Ink3, 10)), () => States(input, path, item is not null, state!), "", new(6, 1));
        var part = Part(input, path, spoken, item is not null);
        var name = Ui.Text(label, 13, item is null ? Ui.Ink : Ui.Ink3, item is null ? FontWeight.SemiBold : FontWeight.Normal, mono: true);
        var about = Ui.Text(required ? Inputs.About(input) + ", required" : Inputs.About(input), 12, Ui.Ink3);
        Control? away = item is { } index ? Ui.IconButton(Ui.Cross, $"Remove {spoken}", () => { _draft.RemoveItem(path[..^1], index); Changed(Draft.Pointer(path[..^1])); })
            : required ? null : Ui.IconButton(Ui.Cross, $"Leave out {input.Key}", () => { _draft.Close(path); Changed(pointer); });

        Control whole;
        if (item is not null && input.Kind != InputKind.Object)
        {
            // An item is one line: its number, its control, and what takes it away.
            whole = Ui.Down(3, Ui.Cells("26,*,Auto,Auto", "Auto", name.At(), part.Control.At(1), state.At(2), away!.At(3)), errors.Margin(26));
        }
        else
        {
            var head = Ui.Cells("Auto,*,Auto,Auto", "Auto", name.At(), about.Margin(10, 0, 8).At(1), state.At(2));
            if (away is not null) { head.Children.Add(away.At(3)); }
            var stack = Ui.Down(4, head);
            if (item is null && input.Description is { Length: > 0 } description) { stack.Children.Add(Ui.Selectable(description, 12.5, Ui.Ink2)); }
            stack.Children.Add(part.Control);
            stack.Children.Add(errors);
            whole = stack;
        }
        // Tab goes to the value first, and then to what changes its state.
        KeyboardNavigation.SetTabNavigation(whole, KeyboardNavigationMode.Local);
        part.Control.TabIndex = 0;
        _fields[pointer] = new(whole, () => part.Focus() ?? state, () =>
        {
            var said = _draft.Unread(pointer) is { } text ? text.Length == 0 ? "not filled in" : "can't be read" : Inputs.State(_draft.Get(path), required);
            (word.Text, word.Foreground) = (said, said is "null" ? Ui.Accent : Ui.Ink3);
            word.IsVisible = said is not null;
            var has = Choices(input, path, item is not null).Count > 0;
            (state.IsEnabled, state.Focusable) = (has, has);
            ((StackPanel)state.Child!).Children[1].IsVisible = has;
            AutomationProperties.SetName(state, $"{spoken}: {said ?? "a value"}{(has ? ". Change it" : "")}");
            var wrong = _told.Where(e => Nearest(e.Pointer) == pointer).ToList();
            errors.Children.Clear();
            foreach (var e in wrong) { errors.Children.Add(Wrong(e.Pointer.Length > pointer.Length ? $"{e.Pointer[pointer.Length..].TrimStart('/')}: {e.Message}" : e.Message)); }
            errors.IsVisible = wrong.Count > 0;
            part.Tell(wrong.Count > 0);
            if (part.Focus() is { } control) { AutomationProperties.SetHelpText(control, string.Join(" ", ((string?[])[.. wrong.Select(e => e.Message), said, input.Description]).Where(t => t is not null))); }
        });
        return whole;
    }

    /// <summary>The states a field can be put in without typing: left out, null, and the empty value of its kind.</summary>
    private List<(string Text, Action Run)> Choices(Input input, string[] path, bool item)
    {
        var (value, pointer) = (_draft.Get(path), Draft.Pointer(path));
        List<(string, Action)> all = [];
        void Offer(string text, bool now, Action run) { if (!now || _draft.Unread(pointer) is not null) { all.Add((text, run)); } }
        void Give(JsonElement given) { _draft.Open(pointer); _draft.Set(path, given); Changed(pointer); }
        if (!item) { Offer(input.Required ? "Clear" : "Leave out", value is null, () => { if (input.Required) { _draft.Set(path, null); Changed(pointer); } else { _draft.Close(path); Changed(pointer); } }); }
        if (input.Nullable) { Offer("null", value is { ValueKind: JsonValueKind.Null }, () => Give(JsonEdit.Null)); }
        var state = Inputs.State(value, false);
        if (input is { Kind: InputKind.Text, Many: false }) { Offer("Empty text", state == "empty text", () => Give(JsonEdit.Text(""))); }
        if (input.Many) { Offer("Empty list", state == "empty list", () => Give(JsonEdit.EmptyList)); }
        else if (input.Kind == InputKind.Object && !input.Fields.Any(f => f.Required)) { Offer("Empty object", state == "empty object", () => Give(JsonEdit.EmptyObject)); }
        return all;
    }

    private void States(Input input, string[] path, bool item, Control anchor) => Menu.Show(_help.Overlays, anchor, $"What to send for {input.Key}", Choices(input, path, item).Select(c => new Menu.Item(c.Text, c.Run)));

    /// <summary>A change that gives other controls.</summary>
    private void Changed(string focus) { Build(focus); _help.Edited(); }

    /// <summary>A change inside a control.</summary>
    private void Typed() { Tell(); _help.Edited(); }

    // Controls by kind.

    private sealed record Part_(Control Control, Func<Control?> Focus, Action<bool> Tell);
    private static readonly Action<bool> Nothing = _ => { };

    private Part_ Part(Input input, string[] path, string name, bool item)
    {
        var value = _draft.Get(path);
        if (value is { ValueKind: JsonValueKind.Null } && _draft.Unread(Draft.Pointer(path)) is null) { return Null(path, name); }
        if (value is { } v && !Inputs.Fits(input, v)) { return Box(input with { Kind = InputKind.Json, Many = false }, path, name, item); }
        if (input.Many && !item) { return List(input, path, name); }
        return input.Kind switch
        {
            InputKind.Switch => Buttons(path, name, item, [("false", JsonEdit.Bool(false)), ("true", JsonEdit.Bool(true))]),
            InputKind.Choice when input.Choices.Count <= 4 && input.Choices.Sum(c => c.Text.Length) <= 40 => Buttons(path, name, item, [.. input.Choices.Select(c => (c.Text, Json(c)))]),
            InputKind.Choice => Chosen(input, path, name),
            InputKind.Object => Object(input, path),
            _ => Box(input, path, name, item),
        };
    }

    private static JsonElement Json(Core.Choice c) => JsonEdit.TryRead(c.Json, out var json, out _) ? json : JsonEdit.Text(c.Text);

    /// <summary>null is sent as it is, so it doesn't look like a box that waits for a text.</summary>
    private Part_ Null(string[] path, string name)
    {
        var give = new Tap(Ui.Text("Give a value", 12.5, Ui.Accent), () => { var pointer = Draft.Pointer(path); _draft.Open(pointer); if (path.Length > 1 && int.TryParse(path[^1], out _)) { _draft.Unreadable(path, "", Fill); } else { _draft.Set(path, null); } Changed(pointer); }, $"Give {name} a value", new(6, 1));
        var box = Ui.Cells("Auto,*,Auto", "Auto", Ui.Text("null", 13, Ui.Accent, FontWeight.Medium, mono: true).At(), Ui.Text("is sent as the value", 12.5, Ui.Ink3).Margin(10).At(1), give.At(2));
        return new(new Border { Child = box, Background = Ui.Sunken, CornerRadius = new(5), Padding = new(9, 3, 4, 3), MinHeight = 30 }, () => give, Nothing);
    }

    private const string Fill = "Fill this in, or remove it.";

    private static Border Framed(Control child, double right = 9)
    {
        var frame = new Border { Child = child, Background = Ui.Surface, BorderBrush = Ui.LineStrong, BorderThickness = new(1), CornerRadius = new(5), Padding = new(9, 1, right, 1) };
        frame.GotFocus += (_, _) => frame.BorderBrush = Ui.Accent;
        frame.LostFocus += (_, _) => frame.BorderBrush = Ui.LineStrong;
        return frame;
    }

    /// <summary>A text box, with what the host knows to choose from when the kind has suggestions.</summary>
    private Part_ Box(Input input, string[] path, string name, bool item)
    {
        var pointer = Draft.Pointer(path);
        var kind = input.Kind;
        var value = _draft.Get(path);
        var text = _draft.Unread(pointer) ?? value switch { null => "", { ValueKind: JsonValueKind.String } s when kind != InputKind.Json => s.GetString()!, { } v => kind == InputKind.Json ? JsonEdit.Pretty(v) : v.GetRawText() };
        var lines = kind == InputKind.Json || (kind == InputKind.Text && !item && (input.MaxLength > 500 || text.Contains('\n')));
        var box = Ui.Input(name, "", mono: kind is not InputKind.Text, 13);
        (box.AcceptsReturn, box.TextWrapping, box.Text, box.MinHeight) = (lines, lines ? TextWrapping.Wrap : TextWrapping.NoWrap, text, 28);
        if (lines) { box.VerticalContentAlignment = VerticalAlignment.Top; box.MinHeight = 56; }
        var note = Ui.Text("", 12.5, Ui.Ink3);

        // The property tells of a change at once. The box's own event comes later, and a call checked in between would have the old text.
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) { return; }
            var (read, error) = Inputs.Read(kind, box.Text ?? "");
            if (error is null && read is null && item) { error = Fill; }
            _draft.Open(pointer);
            if (error is null) { _draft.Set(path, read); } else { _draft.Unreadable(path, box.Text ?? "", error); }
            Typed();
        };
        box.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && item && !lines) { e.Handled = true; Add(input, path[..^1]); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        Control inside = box;
        Tap? choose = null;
        if (kind == InputKind.File)
        {
            choose = new Tap(Ui.Text("Choose a file", 12.5, Ui.Accent, FontWeight.Medium), async () => { if (await _help.PickFileAsync() is { } path) { box.Text = path; box.CaretIndex = path.Length; box.Focus(); } }, $"Choose a file for {name}", new(8, 3));
            ToolTip.SetTip(choose, "Choose a file on this machine (Down)");
        }
        else if (kind is InputKind.Entry or InputKind.Type or InputKind.Site or InputKind.Locale or InputKind.Changeset or InputKind.Time)
        {
            var frameless = kind == InputKind.Entry ? Ui.Icon(Ui.Search, Ui.Ink3, 13) : Ui.Icon(Down, Ui.Ink3, 12);
            choose = new Tap(frameless, () => Choose(kind, pointer, box, choose!), kind == InputKind.Entry ? $"Find an entry for {name}" : $"Choose {name}", new(6, 5));
            ToolTip.SetTip(choose, kind == InputKind.Entry ? "Find an entry (Down)" : "Choose (Down)");
        }
        if (choose is not null)
        {
            inside = Ui.Cells("*,Auto", "Auto", box.At(), choose.At(1));
            box.AddHandler(KeyDownEvent, (_, e) => { if (e is { Key: Key.Down, KeyModifiers: KeyModifiers.None }) { e.Handled = true; choose.Run(); } }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }
        var frame = Framed(inside, choose is null ? 9 : 2);
        Control all = kind == InputKind.Time ? Ui.Down(3, frame, note) : frame;
        return new(all, () => box, wrong =>
        {
            var now = _draft.Get(path);
            // An empty box may be left out or an empty text, so it says which.
            box.PlaceholderText = item ? "" : Inputs.State(now, input.Required) is { } state && string.IsNullOrEmpty(box.Text) ? state : "";
            if (!frame.IsKeyboardFocusWithin) { frame.BorderBrush = wrong ? Ui.Bad : Ui.LineStrong; }
            if (kind == InputKind.Time) { note.Text = now is { ValueKind: JsonValueKind.String } s && _draft.Unread(pointer) is null && DateTimeOffset.TryParse(s.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? $"{s.GetString()} is sent, which is {at.ToLocalTime():yyyy-MM-dd HH:mm} here" : ""; note.IsVisible = note.Text.Length > 0; }
        });
    }

    private async void Choose(InputKind kind, string pointer, TextBox box, Control anchor)
    {
        if (kind == InputKind.Entry)
        {
            // The picker is a card over the window. The form stays under it, and the field may have been made again before the answer.
            if (await _help.PickEntryAsync() is { } entry && IsEffectivelyVisible) { Take(entry.Entry.Id.ToString()); }
            return;
        }
        if (kind == InputKind.Time)
        {
            var now = DateTimeOffset.UtcNow;
            List<(string Text, DateTimeOffset Time)> times = [("In an hour", now.AddHours(1)), ("In a day", now.AddDays(1)), ("In a week", now.AddDays(7)), ("In 30 days", now.AddDays(30)), ("In 90 days", now.AddDays(90)), ("In a year", now.AddYears(1))];
            Menu.Show(_help.Overlays, anchor, "A time", times.Select(t => new Menu.Item($"{t.Text}, {t.Time:yyyy-MM-dd HH:mm} UTC", () => Take(Inputs.Text(t.Time)))));
            return;
        }
        IReadOnlyList<Suggested> all = [];
        var reading = true;
        var what = kind switch { InputKind.Type => "content type", InputKind.Site => "site", InputKind.Locale => "locale", _ => "changeset" };
        Chooser? list = null;
        list = new($"Choose a {what}", $"Find a {what}, or write another", $"No {what} fits.", text =>
        {
            var known = Chooser.Matching(all.Select(s => new Choice(s.Label ?? s.Value, s.Label is null ? null : s.Value, null, () => Use(s.Value))), text);
            // Another value is taken too. The host knows more than this window has read.
            return text.Trim() is { Length: > 0 } other && all.All(s => s.Value != other) ? known.Append(new Choice($"Use \"{other}\"", reading ? "still reading what the host has" : "isn't among those that are read", null, () => Use(other))) : known;
        });
        _help.Overlays.Show(Overlays.Card(list, 520).Named($"Choose a {what}"), list.Box);
        all = await _help.SuggestAsync(kind);
        reading = false;
        if (list.IsEffectivelyVisible) { list.Fill(); }
        void Use(string chosen) { _help.Overlays.Close(); Take(chosen); }
        void Take(string text) { box.Text = text; box.CaretIndex = text.Length; if (TopLevel.GetTopLevel(box) is null) { Build(pointer); } else { box.Focus(); } }
    }

    /// <summary>A button for each value, of which the one that is sent is marked. None is while the input is left out.</summary>
    private Part_ Buttons(string[] path, string name, bool item, IReadOnlyList<(string Text, JsonElement Value)> values)
    {
        var line = Ui.Across(2);
        List<(Tap Tap, JsonElement Value)> all = [];
        foreach (var (text, json) in values)
        {
            var tap = new Tap(Ui.Text(text, 13), () => { _draft.Open(Draft.Pointer(path)); _draft.Set(path, json); Typed(); }, $"{name}: {text}", new(11, 3));
            AutomationProperties.SetControlTypeOverride(tap, AutomationControlType.RadioButton);
            all.Add((tap, json));
            line.Children.Add(tap);
        }
        line.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Left or Key.Right) || e.KeyModifiers != KeyModifiers.None) { return; }
            var at = all.FindIndex(a => a.Tap.IsFocused);
            all[Math.Clamp(at + (e.Key == Key.Right ? 1 : -1), 0, all.Count - 1)].Tap.Focus(NavigationMethod.Directional);
            e.Handled = true;
        };
        var frame = new Border { Child = line, Background = Ui.Surface, BorderBrush = Ui.LineStrong, BorderThickness = new(1), CornerRadius = new(5), Padding = new(2), HorizontalAlignment = HorizontalAlignment.Left };
        return new(frame, () => all.FirstOrDefault(a => a.Tap.On).Tap ?? all.FirstOrDefault().Tap, wrong =>
        {
            var now = _draft.Get(path);
            foreach (var (tap, json) in all)
            {
                tap.On = now is { } v && JsonElement.DeepEquals(v, json);
                (((TextBlock)tap.Child!).Foreground, ((TextBlock)tap.Child!).FontWeight) = tap.On ? (Ui.SoftInk, FontWeight.SemiBold) : (Ui.Ink2, FontWeight.Normal);
                AutomationProperties.SetItemStatus(tap, tap.On ? "selected" : "");
            }
            frame.BorderBrush = wrong ? Ui.Bad : Ui.LineStrong;
        });
    }

    /// <summary>One of many values, chosen from a list that can be searched.</summary>
    private Part_ Chosen(Input input, string[] path, string name)
    {
        var text = Ui.Text("", 13);
        Tap? tap = null;
        tap = new(Ui.Cells("*,Auto", "Auto", text.At(), Ui.Icon(Down, Ui.Ink3, 12).At(1)), () =>
        {
            var all = input.Choices.Select(c => new Choice(c.Text, null, null, () =>
            {
                _help.Overlays.Close();
                _draft.Open(Draft.Pointer(path));
                _draft.Set(path, Json(c));
                Typed();
            })).ToList();
            var list = new Chooser($"Choose {name}", $"Find a value for {name}", "No value has that name.", typed => Chooser.Matching(all, typed));
            _help.Overlays.Show(Overlays.Card(list, 520).Named($"Choose {name}"), list.Box);
        }, name, new(9, 5), 5) { Rest = Ui.Surface, Edge = Ui.LineStrong };
        return new(tap, () => tap, _ =>
        {
            var now = _draft.Get(path);
            var chosen = now is { } v ? Inputs.ChoiceOf(input, v)?.Text : null;
            (text.Text, text.Foreground) = (chosen ?? Inputs.State(now, input.Required), chosen is null ? Ui.Ink3 : Ui.Ink);
            AutomationProperties.SetName(tap, $"{name}: {text.Text}. Choose");
        });
    }

    private Part_ Object(Input input, string[] path)
    {
        var inside = new StackPanel { Spacing = 14 };
        Inside(inside, input.Fields, path);
        if (input.Fields.Count == 0) { return Box(input with { Kind = InputKind.Json }, path, input.Key, false); }
        return new(new Border { Child = inside, BorderBrush = Ui.Line, BorderThickness = new(2, 0, 0, 0), Padding = new(12, 2, 0, 2) },
            () => _fields.Where(f => f.Key.StartsWith(Draft.Pointer(path) + "/", StringComparison.Ordinal)).Select(f => f.Value.Focus()).FirstOrDefault(c => c is not null) ?? Stops.In(inside).FirstOrDefault(), Nothing);
    }

    private Part_ List(Input input, string[] path, string name)
    {
        var one = input with { Many = false, Required = false, Nullable = false, MaxLength = null, Description = null };
        var stack = Ui.Down(6);
        var count = _draft.Get(path)?.GetArrayLength() ?? 0;
        // A list that is this long is pasted and not typed, and a control for each item would take seconds to make.
        if (count > Many) { return Box(input with { Kind = InputKind.Json, Many = false }, path, name, false); }
        for (var i = 0; i < count; i++)
        {
            var item = One(one, [.. path, i.ToString(CultureInfo.InvariantCulture)], i);
            stack.Children.Add(input.Kind == InputKind.Object ? new Border { Child = item, Background = Ui.Raised, BorderBrush = Ui.Line, BorderThickness = new(1), CornerRadius = new(6), Padding = new(12, 8) } : item);
        }
        var add = new Tap(Ui.Across(5, Ui.Icon(Plus, Ui.Accent, 11), Ui.Text(count == 0 ? "Add the first" : "Add another", 12.5, Ui.Accent)), () => Add(one, path), $"Add to {name}", new(6, 2)) { HorizontalAlignment = HorizontalAlignment.Left };
        stack.Children.Add(add);
        var first = Draft.Pointer(path) + "/0";
        return new(stack, () => count > 0 && _fields.TryGetValue(first, out var field) ? field.Focus() : add, Nothing);
    }

    private const int Many = 100;

    /// <summary>A new item waits to be filled in, so that an empty one is never sent by mistake.</summary>
    private void Add(Input one, string[] list)
    {
        var at = _draft.Get(list) is { ValueKind: JsonValueKind.Array } l ? l.GetArrayLength() : 0;
        if (at == 0) { _draft.Set(list, JsonEdit.EmptyList); }
        string[] path = [.. list, at.ToString(CultureInfo.InvariantCulture)];
        _draft.Set(path, one.Kind == InputKind.Object ? JsonEdit.EmptyObject : JsonEdit.Null);
        if (one.Kind != InputKind.Object) { _draft.Unreadable(path, "", Fill); }
        Changed(Draft.Pointer(path));
    }

    // Where it writes.

    /// <summary>The choice between the shared draft and a changeset, which the input says with one of two properties. Null when the operation doesn't ask, or when the input says something else, which then shows as it is.</summary>
    private Control? Where_(Operation operation)
    {
        if (operation.Layer != Layer.Named) { return null; }
        var (changeset, target) = (operation.Inputs.FirstOrDefault(i => i.Key == "changeset"), operation.Inputs.FirstOrDefault(i => i.Key == "target"));
        var (named, shared) = (_draft.Get(["changeset"]), _draft.Get(["target"]));
        if (changeset is null || (shared is { } s && (!(s.ValueKind == JsonValueKind.String && s.ValueEquals("shared")) || named is not null || _draft.Unread("/changeset") is not null)) || named is { ValueKind: not JsonValueKind.String }) { return null; }
        var inChangeset = shared is null && (named is not null || _draft.Opened("/changeset") || target is null);
        var box = inChangeset ? Box(changeset, ["changeset"], "changeset", false) : null;
        var errors = Ui.Down(3);
        var line = Ui.Across(2);
        Tap Way(string text, bool on, Action run)
        {
            var tap = new Tap(Ui.Text(text, 13, on ? Ui.SoftInk : Ui.Ink2, on ? FontWeight.SemiBold : FontWeight.Normal), run, $"Where it writes: {text}", new(11, 3)) { On = on };
            AutomationProperties.SetControlTypeOverride(tap, AutomationControlType.RadioButton);
            AutomationProperties.SetItemStatus(tap, on ? "selected" : "");
            line.Children.Add(tap);
            return tap;
        }
        var first = target is null ? null : Way("The shared draft", shared is not null, () => { _draft.Close(["changeset"]); _draft.Set(["target"], JsonEdit.Text("shared")); Changed("/changeset"); });
        var second = Way("A changeset", inChangeset, () => { _draft.Set(["target"], null); _draft.Open("/changeset"); Changed("/changeset"); });
        var frame = new Border { Child = line, Background = Ui.Surface, BorderBrush = Ui.LineStrong, BorderThickness = new(1), CornerRadius = new(5), Padding = new(2), HorizontalAlignment = HorizontalAlignment.Left };
        var stack = Ui.Down(4, Ui.Across(10, Ui.Text("Where it writes", 13, weight: FontWeight.SemiBold), Ui.Text("choice, required", 12, Ui.Ink3)), frame);
        if (box is not null) { stack.Children.Add(box.Control); }
        stack.Children.Add(errors);
        _fields["/changeset"] = new(stack, () => box?.Focus() ?? (shared is not null ? first : first ?? second), () =>
        {
            errors.Children.Clear();
            var wrong = _told.Where(e => Nearest(e.Pointer) == "/changeset").ToList();
            foreach (var e in wrong) { errors.Children.Add(Wrong(e.Message)); }
            errors.IsVisible = wrong.Count > 0;
            frame.BorderBrush = wrong.Count > 0 && box is null ? Ui.Bad : Ui.LineStrong;
            box?.Tell(wrong.Count > 0);
        });
        return stack;
    }
}
