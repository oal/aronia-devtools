using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

public enum Tab { Fields, Json, References, History }

/// <summary>An entry in the drawer's trail. The first one follows the grid's selection.</summary>
public sealed record Step(Guid Id, string Type, string? Title);

/// <summary>What a pane may ask for. The drawer gives it, with the open environment behind it.</summary>
public interface IEntries
{
    TypeInfo? Type(string key);
    EntryDetail? Known(Guid id);
    Task<EntryDetail> GetAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<Incoming>> ReferencesAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<HistoryItem>> HistoryAsync(Guid id, CancellationToken ct);
    Task<byte[]> PictureAsync(string sha256, CancellationToken ct);
    void Copy(string text, string what);
    /// <summary>What the changeset that the entry is read through does with it. Null when there is none, or it has nothing of the entry.</summary>
    ChangesetPart? Part(Guid id);
    /// <summary>Makes the entries that refer to an entry the grid's query.</summary>
    void List(Incoming from, Step to);

    /// <summary>The texts that aren't saved, and saving them.</summary>
    Editing Editing { get; }
    /// <summary>The language that an entry is asked for in. Null for its default.</summary>
    string? Asked(Guid id);
    /// <summary>What an editor needs from the window.</summary>
    EditorHelp Help { get; }
    /// <summary>Opens the form for a new language of the entry.</summary>
    /// <param name="language">The one to begin with, or null for the first that it lacks.</param>
    void AddLanguage(EntryDetail entry, string? language);
    /// <summary>Reads what the drawer shows from the host again.</summary>
    void Reread();
}

/// <summary>
/// One field in the drawer. A click anywhere in it opens its editor, except on a reference, which is followed. A text in it can still be selected, since that
/// moves the pointer. With the keyboard it is Enter.
/// </summary>
public sealed class FieldRow : Border
{
    private const string Pencil = "M3,13 L3.6,10.4 L10.8,3.2 L12.8,5.2 L5.6,12.4 Z";
    /// <summary>For a field with something to choose in it first. It takes the focus, so that no key that is pressed once more makes the choice.</summary>
    public static readonly Action Waits = () => { };
    private readonly Action? _edit;
    private readonly Control? _sign;
    private bool _over, _ring;
    public string Key { get; }
    /// <summary>Whether its editor is open.</summary>
    public bool Editing { get; }

    public FieldRow(string key, Control inside, Action? edit, bool editing, string? tip)
    {
        (Key, _edit, Editing) = (key, editing ? null : edit, editing);
        (BorderBrush, BorderThickness, Padding, Background, CornerRadius) = (Ui.Line, new(0, 0, 0, 1), new(8, 3, 4, 3), Brushes.Transparent, new(0));
        Margin = new(-8, 0, -4, 0);
        if (_edit is null) { Child = inside; return; }
        _sign = Ui.Icon(tip is null ? Pencil : Ui.Info, Ui.Ink3, 13);
        _sign.IsVisible = _edit != Waits;
        (_sign.VerticalAlignment, _sign.HorizontalAlignment, _sign.Opacity) = (VerticalAlignment.Top, HorizontalAlignment.Right, 0);
        _sign.Margin = new(0, 4, 2, 0);
        _sign.IsHitTestVisible = false;
        Child = new Panel { Children = { inside, _sign } };
        Focusable = true;
        Avalonia.Automation.AutomationProperties.SetControlTypeOverride(this, Avalonia.Automation.Peers.AutomationControlType.Button);
        this.Named(_edit == Waits ? $"{key}: choose what to keep" : tip is null ? $"Edit {key}" : $"{key}: {tip}");
        // A tap acts on the press, and what it showed may be gone by the release. So it is the press that says what was meant.
        AddHandler(PointerPressedEvent, (_, e) => _pressed = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && !InTap(e.Source as Visual) ? e.GetPosition(this) : null, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, e) =>
        {
            var moved = _pressed is { } from ? e.GetPosition(this) - from : new Point(99, 0);
            _pressed = null;
            if (Math.Abs(moved.X) < 4 && Math.Abs(moved.Y) < 4) { e.Handled = true; _edit(); }
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private Point? _pressed;

    private bool InTap(Visual? at)
    {
        while (at is not null and not Tap && at != this) { at = Avalonia.VisualTree.VisualExtensions.GetVisualParent(at); }
        return at != this;
    }

    private void Paint()
    {
        Background = (_over || _ring) && _edit != Waits ? Ui.Hover : Brushes.Transparent;
        BoxShadow = _ring ? new BoxShadows(new BoxShadow { IsInset = true, Spread = 1.5, Color = Ui.Accent.Color }) : default;
        if (_sign is not null) { _sign.Opacity = _over || _ring ? 1 : 0; }
    }

    protected override void OnPointerEntered(PointerEventArgs e) { base.OnPointerEntered(e); _over = _edit is not null; Paint(); }
    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); _over = false; Paint(); }
    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); _ring = e.Source == this && e.NavigationMethod != NavigationMethod.Pointer; Paint(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); _ring = false; Paint(); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Source != this || e.Key != Avalonia.Input.Key.Enter || e.KeyModifiers != KeyModifiers.None || _edit is null) { return; }
        e.Handled = true;
        _edit();
    }
}

/// <summary>
/// One entry: its fields, JSON, references and history. What the grid already knows shows at once, and the whole entry
/// when the host has answered. An answer is only shown if the pane still is about the entry it was asked for.
/// </summary>
public sealed class EntryPane : UserPanel
{
    private const int LongText = 1500, ManyRefs = 40, ManyEntries = 6;
    private readonly IEntries _entries;
    private readonly Action<EntryPane, EntryRef> _follow;
    private readonly Action<EntryPane, Tab> _tabbed;
    private readonly TextBlock _title = Ui.Text("", 16, weight: FontWeight.SemiBold), _about = Ui.Text("", 12, Ui.Ink3, mono: true);
    private readonly StackPanel _state = Ui.Across(8), _tabs = Ui.Across(2);
    private readonly Decorator _icon = new(), _body = new();
    private readonly Dictionary<Tab, Tap> _heads = [];
    private readonly StackPanel _fields = new(), _references = new() { Spacing = 2 }, _history = new();
    private readonly CodeView _json = new();
    private readonly ScrollViewer _fieldsView, _referencesView, _historyView;
    private readonly Control _jsonView, _headRow;
    private readonly TextBlock _jsonState = Ui.Text("", 12, Ui.Ink3);
    private CancellationTokenSource _asked = new();
    private EntryDetail? _detail;
    private ITable? _table;
    private int _row = -1;
    private bool _referencesAsked, _historyAsked, _wide;
    private Tab _tab;
    // The field whose editor is open, and the one to open once the entry is read.
    private string? _open, _want;
    private FieldEditor? _editor;
    private FieldRow? _editing;
    // What stands in the way of an edit, with what can be done about it.
    private (string Text, string? Label, Action? Run)? _offer;
    private readonly Dictionary<string, string> _whys = [];
    // The previews of the entry's files. They stay while the rows are made again.
    private readonly Dictionary<(string Field, string Sha256), Preview> _previews = [];
    private readonly Border _bar = new() { Background = Ui.Raised, BorderBrush = Ui.Line, BorderThickness = new(0, 1, 0, 0), Padding = new(16, 7) };

    public Step? Step { get; private set; }
    /// <summary>The part that shows, unless all of them do.</summary>
    public Tab Tab => _tab;
    /// <summary>Whether all parts show beside each other.</summary>
    public bool Wide => _wide;
    /// <summary>The editor that is open.</summary>
    public FieldEditor? Editor => _editor;
    /// <summary>What stands under the entry about its texts: what isn't saved, and what became of a save.</summary>
    public Control Bar => _bar;
    public EntryEdit? Edit => _detail is { } d ? _entries.Editing.Of(d.Id, d.Locale) : null;
    public EntryDetail? Detail => _detail;
    public CodeView Json => _json;
    /// <summary>The reference that was followed from here, which stays marked.</summary>
    public Guid? Followed { get; private set; }
    /// <summary>What the fields part shows now, for the checks.</summary>
    public IEnumerable<Control> Rows => _fields.Children;
    public IEnumerable<Preview> Previews => _previews.Values;
    public StackPanel ReferenceList => _references;
    public StackPanel HistoryList => _history;

    public EntryPane(IEntries entries, Action<EntryPane, EntryRef> follow, Action<EntryPane, Tab> tabbed)
    {
        (_entries, _follow, _tabbed) = (entries, follow, tabbed);
        _fieldsView = Ui.Scroll(_fields, new(16, 4, 16, 16));
        _referencesView = Ui.Scroll(_references, new(16, 8, 16, 16));
        _historyView = Ui.Scroll(_history, new(16, 4, 16, 16));
        var copy = Ui.Button("Copy", () => { if (_detail is { } d) { _entries.Copy(d.Json, "the JSON"); } }).Named("Copy the JSON");
        (copy.HorizontalAlignment, copy.VerticalAlignment, copy.Margin) = (HorizontalAlignment.Right, VerticalAlignment.Top, new(0, 6, 18, 0));
        _json.Copied += text => _entries.Copy(text, "the JSON");
        (_jsonState.HorizontalAlignment, _jsonState.VerticalAlignment) = (HorizontalAlignment.Left, VerticalAlignment.Top);
        _jsonState.Margin = new(16, 10);
        _jsonView = new Panel { Children = { _json, _jsonState, copy } };
        foreach (var (tab, name) in (ReadOnlySpan<(Tab, string)>)[(Tab.Fields, "Fields"), (Tab.Json, "JSON"), (Tab.References, "References"), (Tab.History, "History")])
        {
            var head = new Tap(Ui.Text(name, 13, weight: FontWeight.Medium), () => _tabbed(this, tab), name, new(9, 3));
            Avalonia.Automation.AutomationProperties.SetControlTypeOverride(head, Avalonia.Automation.Peers.AutomationControlType.TabItem);
            _heads[tab] = head;
            _tabs.Children.Add(head);
        }
        ToolTip.SetTip(_title, "");
        _headRow = Ui.Cells("Auto,*,Auto", "Auto,Auto", _icon.At(), _title.Margin(8).At(1), _state.Margin(12).At(2));
        _bar.IsVisible = false;
        Avalonia.Automation.AutomationProperties.SetLiveSetting(_bar, Avalonia.Automation.AutomationLiveSetting.Polite);
        Content = Ui.Box(Ui.Cells("*", "Auto,Auto,*,Auto", _headRow.At(), _tabs.Margin(10, 5, 10, 5).At(0, 1), Ui.Box(_body, border: new(0, 1, 0, 0)).At(0, 2), _bar.At(0, 3)), Ui.Surface);
        KeyDown += OnKeys;
        SizeChanged += (_, e) => { if (e.NewSize.Width < Narrow != _narrow) { Turn(!_narrow); } };
    }

    private const double Narrow = 420;
    private bool _narrow;

    /// <summary>In a narrow pane the entry's state goes under its title, and what a person works in under its field's name.</summary>
    private void Turn(bool narrow)
    {
        _narrow = narrow;
        Grid.SetRow(_state, narrow ? 1 : 0);
        Grid.SetColumn(_state, narrow ? 1 : 2);
        Grid.SetColumnSpan(_state, narrow ? 2 : 1);
        _state.Margin = narrow ? new(8, 1, 0, 0) : new(12, 0, 0, 0);
        if (_detail is not null) { Fields(null); }
    }

    // What is shown.

    /// <param name="table">Where the entry's row is, when the grid has it: its cells show until the host answers.</param>
    /// <param name="wait">How long the selection must rest here before the host is asked.</param>
    public void Show(Step step, ITable? table, int row, TimeSpan wait)
    {
        var same = Step?.Id == step.Id;
        if (!same) { Put(); }
        _asked.Cancel();
        _asked = new();
        (Step, _table, _row, _referencesAsked, _historyAsked) = (step, table, row, false, false);
        if (!same) { (_detail, Followed, _want, _offer) = (null, null, null, null); _whys.Clear(); Unload(); _back = null; _fieldsView.Offset = _referencesView.Offset = _historyView.Offset = default; }
        // One that failed is asked for again. What was read is still right, since a hash is always the same file.
        foreach (var failed in _previews.Where(p => p.Value.Problem is not null).ToList()) { _previews.Remove(failed.Key); }
        if (_entries.Known(step.Id) is { } known) { _detail = known; }
        Head();
        if (!same || _detail is not null) { Fields(null); Json_(null); }
        if (!same) { foreach (var part in (StackPanel[])[_references, _history]) { part.Children.Clear(); part.Children.Add(Ui.Text("Reading", 13, Ui.Ink3).Margin(0, 6)); } }
        _ = AskAsync(step.Id, wait, _asked.Token);
    }

    /// <summary>Drops what was read, so that the next <see cref="Show"/> starts as for another entry.</summary>
    public void Forget() { Put(); _asked.Cancel(); (Step, _detail, _table, _row, Followed) = (null, null, null, -1, null); _whys.Clear(); Unload(); }

    /// <summary>Reads the same entry in another view. An editor that is open stays, and so does a field that waits to be opened.</summary>
    public void Reread(Step step)
    {
        var want = _want;
        if (_editor is null) { Forget(); }
        Show(step, null, -1, TimeSpan.Zero);
        (_want, _offer) = (want, null);
    }

    /// <summary>The entry is known to be like this now, whatever is still being asked.</summary>
    public void Learn(EntryDetail now)
    {
        if (Step?.Id != now.Id || _detail is { } shown && shown.Locale != now.Locale) { return; }
        _asked.Cancel();
        _asked = new();
        (_detail, _rested, _historyAsked, _offer) = (now, _asked.Token, false, null);
        Head();
        Fields(null);
        Json_(null);
        Rest();
    }

    /// <summary>The texts of the entry changed, or what became of them.</summary>
    public void Edited(EntryEdit edit)
    {
        if (_detail is not { } d || d.Id != edit.Id || d.Locale != edit.Read.Locale) { return; }
        // Typing changes nothing but the bar, and the other fields needn't be made again for it.
        var now = string.Join('|', edit.Texts.Select(t => $"{t.Key}{(t.Key == _open ? "" : t.Value.IsChanged)}{edit.Conflicts.ContainsKey(t.Key)}{edit.Errors.GetValueOrDefault(t.Key)}"));
        if (now != _drawn || (_open is not null && !edit.Texts.ContainsKey(_open))) { Fields(null); }
        _drawn = now;
        _editor?.Refuse(edit.Errors.GetValueOrDefault(_open ?? ""));
        Bar_();
    }
    private string? _drawn;

    public void Marked() { Head(); if (_detail is not null || _table is not null) { Fields(null); } }

    /// <summary>Stops asking, for a pane that is no longer shown.</summary>
    public void Stop() { Put(); _asked.Cancel(); Unload(); }

    private void Unload()
    {
        foreach (var preview in _previews.Values) { preview.Unload(); }
        _previews.Clear();
    }

    public void Mark(Guid? followed) { Followed = followed; Fields(null); }

    private async Task AskAsync(Guid id, TimeSpan wait, CancellationToken ct)
    {
        try
        {
            if (_detail is null || _entries.Known(id) is null)
            {
                if (wait > TimeSpan.Zero) { await Task.Delay(wait, ct); }
                var detail = await _entries.GetAsync(id, ct);
                if (ct.IsCancellationRequested) { return; }
                _detail = detail;
                _entries.Editing.Seen(detail);
                Head();
                Fields(null);
                Json_(null);
            }
            else if (wait > TimeSpan.Zero) { await Task.Delay(wait, ct); }
            if (_want is { } want) { _want = null; Open(want); }
            _rested = ct;
            Rest();
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (ct.IsCancellationRequested) { return; }
            Fields(e);
            foreach (var preview in _previews.Values) { preview.GiveUp(); }
            Json_(e);
            foreach (var part in (StackPanel[])[_references, _history]) { part.Children.Clear(); part.Children.Add(Problem(e)); }
        }
        catch (OperationCanceledException) { }
    }

    // The token for which the selection has rested, after which references and history may be asked for too.
    private CancellationToken _rested;

    /// <summary>Asks for the previews, the references and the history, each only when its part is on the screen.</summary>
    private void Rest()
    {
        var ct = _asked.Token;
        if (Step is not { } step || _rested != ct) { return; }
        Load();
        if (!_referencesAsked && (_wide || _tab == Tab.References)) { _referencesAsked = true; _ = PartAsync(_references, () => _entries.ReferencesAsync(step.Id, ct), found => References(found, step), ct); }
        // The host has none for an entry that only a changeset has.
        if (_entries.Part(step.Id) == ChangesetPart.Creates) { _history.Children.Clear(); _history.Children.Add(Ui.Text("It is new in this changeset. Its history starts when it is published.", 13, Ui.Ink3, wrap: true).Margin(0, 6)); return; }
        if (!_historyAsked && (_wide || _tab == Tab.History)) { _historyAsked = true; _ = PartAsync(_history, () => _entries.HistoryAsync(step.Id, ct), History, ct); }
    }

    /// <summary>Asks for the previews that aren't here, when the selection has rested and the fields are on the screen.</summary>
    private void Load()
    {
        var ct = _asked.Token;
        // A pane that the drawer has no room for has no parent, and is laid out when it comes back.
        if (_rested != ct || Parent is null || !(_wide || _tab == Tab.Fields)) { return; }
        foreach (var preview in _previews.Values) { _ = preview.LoadAsync(_entries.PictureAsync, ct); }
    }

    private static async Task PartAsync<T>(StackPanel part, Func<Task<T>> ask, Action<T> show, CancellationToken ct)
    {
        try
        {
            var answer = await ask();
            if (ct.IsCancellationRequested) { return; }
            part.Children.Clear();
            show(answer);
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested) { return; }
            part.Children.Clear();
            part.Children.Add(Problem(e));
        }
    }

    private static TextBlock Problem(Exception e) => Ui.Selectable(e is DevToolsException { Hint: { } hint } ? $"{e.Message}\n{hint}" : e.Message, 13, Ui.Bad).Margin(0, 6);

    // The layout.

    /// <summary>With room for it, all parts show beside each other. Otherwise one at a time, by tab.</summary>
    public void Lay(bool wide, Tab tab)
    {
        if (_body.Child is not null && wide == _wide && tab == _tab) { Rest(); return; }
        (_wide, _tab) = (wide, tab);
        foreach (var part in (Control[])[_fieldsView, _jsonView, _referencesView, _historyView]) { (part.Parent as Panel)?.Children.Remove(part); if (part.Parent is Decorator d) { d.Child = null; } }
        _tabs.IsVisible = !wide;
        _headRow.Margin = new(16, 8, 16, wide ? 8 : 0);
        foreach (var (t, head) in _heads) { head.On = t == tab; Avalonia.Automation.AutomationProperties.SetItemStatus(head, t == tab ? "selected" : ""); }
        _body.Child = !wide ? tab switch { Tab.Fields => _fieldsView, Tab.Json => _jsonView, Tab.References => _referencesView, _ => _historyView }
            : Ui.Cells("5*,5*,4*", "*", _fieldsView.At(), Ui.Box(_jsonView, border: new(1, 0, 1, 0)).At(1),
                Ui.Cells("*", "Auto,3*,Auto,2*", Name("References").At(), _referencesView.At(0, 1), Ui.Box(Name("History"), border: new(0, 1, 0, 0)).At(0, 2), _historyView.At(0, 3)).At(2));
        Rest();
        static Control Name(string t) => Ui.Text(t, 13, weight: FontWeight.SemiBold).Margin(16, 8, 0, 2);
    }

    /// <summary>Puts the focus in a part, or on the first thing in the pane that takes it.</summary>
    public void Enter(Tab? part = null)
    {
        if (_editor is { } editor && part is null or Tab.Fields && editor.IsEffectivelyVisible) { editor.Enter(); return; }
        if ((part ?? (_wide ? Tab.Fields : _tab)) == Tab.Json) { _json.Surface.Focus(NavigationMethod.Directional); return; }
        Control from = part switch { Tab.References => _references, Tab.History => _history, Tab.Fields => _fields, _ => _body };
        if (Stops(from).FirstOrDefault() is { } first) { first.Focus(NavigationMethod.Directional); }
        else if (!_wide) { _heads[_tab].Focus(NavigationMethod.Directional); }
        else { _json.Surface.Focus(NavigationMethod.Directional); }
        // The fields can be entered once the entry is read, and then the first one is.
        if (part is null && _detail is null && Step is not null) { _back = (null, TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement()); }
    }

    private static IEnumerable<Control> Stops(Control c)
    {
        if (!c.IsVisible) { yield break; }
        if (c is Tap { Focusable: true }) { yield return c; }
        else if (c is FieldRow row)
        {
            if (row.Editing) { yield break; }
            if (row.Focusable) { yield return row; }
            if (row.Child is { } inside) { foreach (var s in Stops(inside)) { yield return s; } }
        }
        else if (c is Panel p) { foreach (var x in p.Children) { foreach (var s in Stops(x)) { yield return s; } } }
        else if (c is Decorator { Child: { } d }) { foreach (var s in Stops(d)) { yield return s; } }
        else if (c is ScrollViewer { Content: Control v }) { foreach (var s in Stops(v)) { yield return s; } }
    }

    /// <summary>Up and Down go between references, and scroll when there are none in that direction. Left and Right change the tab.</summary>
    private void OnKeys(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || Step is null || _editor?.IsKeyboardFocusWithin == true) { return; }
        if (e.Key is Key.Left or Key.Right && _tabs.IsKeyboardFocusWithin)
        {
            var tab = (Tab)(((int)_tab + (e.Key == Key.Right ? 1 : 3)) % 4);
            _tabbed(this, tab);
            _heads[tab].Focus(NavigationMethod.Directional);
            e.Handled = true;
        }
        if (e.Key is not (Key.Up or Key.Down)) { return; }
        var stops = Stops(_body).ToList();
        // A link is inside its field, which comes before it.
        var now = stops.FindLastIndex(c => c.IsKeyboardFocusWithin);
        var to = now + (e.Key == Key.Down ? 1 : -1);
        if (to >= 0 && to < stops.Count) { stops[to].Focus(NavigationMethod.Directional); } else if (to < 0 && now >= 0 && !_wide) { _heads[_tab].Focus(NavigationMethod.Directional); }
        e.Handled = true;
    }

    private void Head()
    {
        if (Step is not { } step) { return; }
        var title = _detail?.Title ?? step.Title ?? "(no title)";
        var status = _detail?.Status ?? (_table is not null && _row >= 0 ? _table.Status(_row) : null);
        _title.Text = title.ReplaceLineEndings(" ");
        ToolTip.SetTip(_title, title);
        _icon.Child = Ui.Icon(Ui.TypeIcon(_entries.Type(step.Type)), size: 15);
        _about.Text = step.Type + (_detail?.Locale is { } l ? " " + l : "");
        _state.Children.Clear();
        _state.Children.Add(_about);
        if (Words(_entries.Part(step.Id), Shared) is { Text: { } mark } own)
        {
            _state.Children.Add(new Border { Child = Ui.Text(mark, 11.5, own.Own ? Ui.SoftInk : Ui.Ink2), Padding = new(6, 1), CornerRadius = new(4), BorderThickness = new(1), Background = own.Own ? Ui.Soft : null, BorderBrush = own.Own ? Ui.Accent : Ui.LineStrong });
        }
        if (status is not null) { _state.Children.Add(Ui.StatusText(status, 12.5)); }
    }

    /// <summary>Whether the values are the shared draft's, although the entry is read through a changeset.</summary>
    private bool Shared => _detail?.FromSharedDraft ?? (_table is not null && _row >= 0 && _table.FromSharedDraft(_row));

    /// <summary>The same words for an entry in the grid and in the drawer. "Here" is in the changeset.</summary>
    public static RowMark Words(ChangesetPart? part, bool shared) => part switch
    {
        ChangesetPart.Creates => new("new here", true), ChangesetPart.Unpublishes => new("unpublished here", true), ChangesetPart.Deletes => new("deleted here", true),
        ChangesetPart.Changes => new(shared ? "here, shared draft" : "changed here", true), _ => shared ? new("shared draft", false) : default,
    };

    private void Notes()
    {
        if (Step is not { } step) { return; }
        var said = new List<string>();
        if (_entries.Part(step.Id) is { } part and (ChangesetPart.Deletes or ChangesetPart.Unpublishes)) { said.Add(part == ChangesetPart.Deletes ? "Publishing the changeset deletes this entry." : "Publishing the changeset unpublishes this entry."); }
        if (Shared) { said.Add("The changeset has no draft of this entry, which was never published. These are the values of the shared draft."); }
        if (said.Count > 0) { _made.Add(Ui.Box(Ui.Text(string.Join(' ', said), 12.5, Ui.Ink, wrap: true), Ui.WarnSoft, new(10, 6)).Margin(0, 6, 0, 6)); }
        // Elsewhere somebody has to say that the entry goes into the changeset. On this machine the first save sees to it.
        if (Shared && _detail is not null && !_entries.Editing.Here && _entries.Editing.Off is null)
        {
            var add = Ui.Button("Add to the changeset", Add);
            add.HorizontalAlignment = HorizontalAlignment.Left;
            _made.Add(add.Margin(0, 0, 0, 6));
        }
        if (_detail is { Open: { Count: > 0 } open })
        {
            foreach (var by in open.DistinctBy(o => (o.Name, o.You)))
            {
                var since = by.Since == default ? "" : $" since {by.Since.ToLocalTime().ToString(by.Since.ToLocalTime().Date == DateTime.Today ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";
                var sign = Ui.Icon(Ui.Info, by.You ? Ui.Ink3 : Ui.Warn, 14).Margin(0, 2, 6);
                sign.VerticalAlignment = VerticalAlignment.Top;
                var words = Ui.Text(by.You ? $"You have it open in the admin{since}." : $"{by.Name} has it open{since}.", 12.5, by.You ? Ui.Ink2 : Ui.Warn, wrap: true);
                _made.Add(Ui.Cells("Auto,*", "Auto", sign.At(), words.At(1)).Margin(0, 4, 0, 4));
            }
        }
    }

    // The fields.

    // The rows as they are made, before they take the place of those that are shown.
    private List<Control> _made = [];
    // The previews that those rows have.
    private readonly HashSet<(string, string)> _used = [];

    private void Fields(Exception? error)
    {
        var offset = _fieldsView.Offset;
        var focused = _fields.Children.OfType<FieldRow>().FirstOrDefault(r => r.IsFocused)?.Key;
        if (_open is { } key && (_detail is null || Edit?.Texts.ContainsKey(key) != true || Edit.Conflicts.ContainsKey(key)))
        {
            // It was saved, or somebody else changed the field, which the row then tells.
            if (_editor?.IsKeyboardFocusWithin == true) { focused = key; }
            Drop();
        }
        _made = [];
        _used.Clear();
        if (error is not null) { _made.Add(Problem(error)); } else { Notes(); }
        if (_detail is { } detail)
        {
            var type = _entries.Type(detail.Type);
            var changes = detail.Changes.DistinctBy(c => c.Key).ToDictionary(c => c.Key);
            var label = Label(detail.Fields.Select(f => f.Key).Concat(changes.Keys));
            foreach (var f in detail.Fields)
            {
                changes.Remove(f.Key, out var change);
                var info = type?.Fields.FirstOrDefault(i => i.Key == f.Key);
                if (f.Key == _open && _editing is not null)
                {
                    // The names may have become longer since the editor was made.
                    if (_editing.Child is Grid { ColumnDefinitions: [var names, _] }) { names.Width = new(label); }
                    _made.Add(_editing);
                    continue;
                }
                var written = Edit is { } edit && edit.Texts.TryGetValue(f.Key, out var text) && (text.IsChanged || edit.Conflicts.ContainsKey(f.Key)) ? Written(edit, f.Key, text) : null;
                var value = written ?? (change is null ? Value(f.Kind, f.Text, f.Refs) : Changed(f, change));
                // The host's file isn't the one that was chosen and isn't saved yet.
                if (written is null && info?.Kind == "blob" && HostFiles.Stored(f.Raw) is { } file) { value = Ui.Down(6, PreviewOf(file, f.Key), value); }
                if (_whys.TryGetValue(f.Key, out var why)) { value = Ui.Down(2, value, Ui.Text(why, 12.5, Ui.Ink2, wrap: true)); }
                Field(label, f.Key, value, info is null ? null : Edit?.Conflicts.ContainsKey(f.Key) == true ? FieldRow.Waits : () => Open(f.Key), info?.ReadOnly);
            }
            foreach (var c in changes.Values) { Field(label, c.Key, Changed(new(c.Key, ColumnKind.Text, c.Draft, []), c)); }
            Field(label, "locales", Plain(string.Join(", ", detail.Locales), ColumnKind.Id));
            if (detail.Url is not null) { Field(label, "url", Plain(detail.Url, ColumnKind.Id)); }
            Field(label, "id", Plain(detail.Id.ToString(), ColumnKind.Id));
        }
        else if (_table is not null && _row >= 0 && _row < _table.Count)
        {
            // The same rows as the host's answer will have, as far as the grid has read them.
            var label = Label(_table.Columns.Select(c => c.Key));
            foreach (var c in _table.Columns)
            {
                var state = c.State(_row);
                Field(label, c.Key, state == Cell.Pending ? Pad(new Border { Width = 56, Height = 7, CornerRadius = new(3), Background = Ui.Sunken, Margin = new(0, 5) }) : Value(c.Kind, state == Cell.Null ? null : c.Text(_row), c.Refs(_row)));
            }
        }
        else if (error is null) { _made.Add(Ui.Text("Reading", 13, Ui.Ink3).Margin(0, 6)); }
        Place();
        // The entry may have another file now. The one of a field that is being edited comes back when the editor closes.
        foreach (var (at, old) in _previews.Where(p => !_used.Contains(p.Key) && p.Key.Field != _open).ToList()) { old.Unload(); _previews.Remove(at); }
        // A field may have got its file back when a text was discarded.
        Load();
        _fieldsView.Offset = offset;
        if (focused is not null) { _back = (focused, null); }
        // The row may come with the answer only. A person who has gone somewhere else meanwhile isn't taken back.
        if (_back is { } back && _detail is not null && (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Control now || now is TopLevel || now == back.From))
        {
            _back = null;
            if (back.Key is null) { Enter(); }
            else if (RowOf(back.Key) is { Focusable: true } row) { row.Focus(NavigationMethod.Directional); }
        }
        else if (_detail is not null) { _back = null; }
        Bar_();
    }

    /// <summary>Puts the rows that were made on the screen. The one with an open editor isn't taken out for it, or the person would lose their place in the text.</summary>
    private void Place()
    {
        var at = _editing is null || !_fields.Children.Contains(_editing) ? -1 : _made.IndexOf(_editing);
        if (at < 0) { _fields.Children.Clear(); _fields.Children.AddRange(_made); return; }
        for (var i = _fields.Children.Count - 1; i >= 0; i--) { if (_fields.Children[i] != _editing) { _fields.Children.RemoveAt(i); } }
        _fields.Children.InsertRange(0, _made.Take(at));
        _fields.Children.AddRange(_made.Skip(at + 1));
    }

    // The field that gets the focus once it is there, or null for the first one, and what had it when that was asked for.
    private (string? Key, IInputElement? From)? _back;

    /// <summary>Puts the focus on a field, also when the entry isn't read yet.</summary>
    public void EnterField(string key, bool edit = false)
    {
        if (_tab != Tab.Fields && !_wide) { _tabbed(this, Tab.Fields); }
        if (edit) { Open(key); return; }
        if (_editor is not null && _open == key) { _editor.Enter(); return; }
        if (_detail is null) { _back = (key, TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement()); return; }
        if (RowOf(key) is { Focusable: true } row) { row.Focus(NavigationMethod.Directional); row.BringIntoView(); } else { Enter(); }
    }

    /// <summary>The field that has the focus.</summary>
    public string? FocusedField => _fields.Children.OfType<FieldRow>().FirstOrDefault(r => r.IsKeyboardFocusWithin)?.Key;

    private FieldRow? RowOf(string key) => _fields.Children.OfType<FieldRow>().FirstOrDefault(r => r.Key == key);

    private static double Label(IEnumerable<string> keys) => Math.Clamp(keys.Select(k => k.Length).DefaultIfEmpty(8).Max() * 7.3 + 16, 96, 190);

    private FieldRow Field(double label, string key, Control value, Action? edit = null, string? readOnly = null, bool editing = false)
    {
        var name = Ui.Text(key, 12, Ui.Ink3, mono: true).Margin(0, 3, 8);
        name.VerticalAlignment = VerticalAlignment.Top;
        if (key.Length * 7.3 + 8 > label) { ToolTip.SetTip(name, key); }
        if (edit is not null) { value.Margin = new(value.Margin.Left, value.Margin.Top, 18, value.Margin.Bottom); }
        var row = new FieldRow(key, _narrow && (editing || edit == FieldRow.Waits) ? Ui.Down(2, name, value) : Ui.Cells($"{label.ToString(CultureInfo.InvariantCulture)},*", "Auto", name.At(), value.At(1)), edit, editing, readOnly);
        _made.Add(row);
        return row;
    }

    // Editing.

    /// <summary>Takes the editor away. What is written stays in <see cref="Editing"/>.</summary>
    private void Drop() => (_open, _editor, _editing) = (null, null, null);

    /// <summary>Leaves the editor when the pane goes on to something else.</summary>
    private void Put()
    {
        if (_open is not { } key) { return; }
        var edit = Edit;
        Drop();
        if (edit is not null) { _entries.Editing.Close(edit, key); }
    }

    /// <summary>Opens the editor of a field, or says why it can't be edited.</summary>
    public async void Open(string key)
    {
        var (step, editing) = (Step, _entries.Editing);
        if (_detail is null) { _want = key; return; }
        if (_open == key) { _editor!.Enter(); return; }
        if (_entries.Type(_detail.Type)?.Fields.FirstOrDefault(f => f.Key == key) is not { } field) { return; }
        var value = _detail.Fields.First(f => f.Key == key);
        if ((field.ReadOnly ?? FieldValues.TooLongToEdit(value.Raw, field.Kind)) is { } why) { _whys[key] = why; Fields(null); return; }
        if (editing.Off is { } off) { Offer(off); return; }
        if (field.Localized && _detail is { Locale: { } locale, Locales: { } has } && !has.Contains(locale))
        {
            // The host would make the language on a write, with nothing in its other fields.
            Offer($"This entry has no {locale} yet.", $"Add {locale}", () => _entries.AddLanguage(_detail, locale));
            return;
        }
        // It is opened with the answer when the entry is read through another changeset now.
        _want = key;
        if (!await editing.MayAsync()) { if (Step == step) { _want = null; RowOf(key)?.Focus(NavigationMethod.Directional); } return; }
        if (Step?.Id != step?.Id || _want != key || _detail is not { } detail) { return; }
        _want = null;
        if (detail.FromSharedDraft && !editing.Here) { Offer($"{editing.Where} has no draft of this entry yet.", $"Add to {editing.Where}", Add); return; }
        _offer = null;
        if (_open is { } other && Edit is { } edit) { Drop(); editing.Close(edit, other); }
        var text = editing.Open(detail, _entries.Asked(detail.Id), field);
        if (Edit!.Conflicts.ContainsKey(key)) { Fields(null); return; }
        var reach = !field.Localized && detail.Locales.Count > 1 ? $"For all {detail.Locales.Count} languages" : null;
        var kind = _entries.Type(detail.Type)?.AssetKind;
        Action? replace = field.Kind != "blob" || _entries.Help.Upload is not { } upload ? null
            : () => upload(new($"To replace the file of {detail.Title ?? "an entry"}. It becomes a draft when you save it there.", kind, file => Took(detail, field, file)));
        _editor = new(text, _entries.Help with { Reach = reach, Notes = false, Replace = replace });
        _editor.Save += SaveNow;
        _editor.Noted += Bar_;
        _editor.Closed += () => Shut(true);
        _open = key;
        _made = [];
        var reason = text.AsJson && field.Kind == "richText" ? value.Markdown?.Reason : null;
        Control inside = reason is null ? _editor : Ui.Down(4, Ui.Text(reason, 12.5, Ui.Ink2, wrap: true), _editor);
        _editing = Field(Label(detail.Fields.Select(f => f.Key)), key, inside, editing: true);
        Fields(null);
        _editor.Refuse(Edit.Errors.GetValueOrDefault(key));
        _editing.UpdateLayout();
        _editor.Enter(ask: true);
        _editing.BringIntoView();
    }

    /// <summary>The host has the file that a field waited for, wherever this pane has gone since. It is a text like any other, and saved as one.</summary>
    /// <returns>What came of it.</returns>
    private string Took(EntryDetail asked, FieldInfo field, HostFile file)
    {
        var (editing, now) = (_entries.Editing, _detail is { } shown && shown.Id == asked.Id && shown.Locale == asked.Locale ? _detail : null);
        var detail = now ?? editing.Of(asked.Id, asked.Locale)?.Read ?? asked;
        var text = editing.Open(detail, _entries.Asked(detail.Id), field);
        // The file that is there keeps its name and its focal point, which are part of the value.
        var same = HostFiles.Is(text.Base.Raw, file);
        if (!HostFiles.Is(text.Text, file)) { text.Text = same && JsonEdit.TryRead(text.Base.Raw!, out var there, out _) ? JsonEdit.Pretty(there) : file.Json; }
        if (now is not null && _open != field.Key) { Open(field.Key); }
        return same ? "The entry has this file already. Its name and focal point are kept." : $"{file.Name} is chosen. Save it in the entry.";
    }

    private void Offer(string text, string? label = null, Action? run = null) { _offer = (text, label, run); Bar_(); _bar.BringIntoView(); }

    private void Shut(bool focus)
    {
        if (_open is not { } key || Edit is not { } edit) { return; }
        Drop();
        _entries.Editing.Close(edit, key);
        Fields(null);
        if (focus) { RowOf(key)?.Focus(NavigationMethod.Directional); }
    }

    /// <summary>Whether something here can be saved.</summary>
    public bool CanSave => Edit is { Dirty: true, Saving: false };
    public async void SaveNow()
    {
        if (Edit is not { } edit) { return; }
        // Nothing was changed, so Enter only closes the editor.
        if (!edit.Dirty && edit.Pending is null) { Shut(true); return; }
        await _entries.Editing.SaveAsync(edit);
    }

    private async void Add()
    {
        if (_detail is not { } detail) { return; }
        var want = _want;
        var why = await _entries.Editing.AddAsync(detail);
        if (Step?.Id != detail.Id) { return; }
        if (why is not null) { Offer(why, "Try again", Add); return; }
        _want = want;
        _entries.Reread();
    }

    /// <summary>A field with a text that isn't saved. With a conflict it has the three texts, and a button for each way out.</summary>
    private Control Written(EntryEdit edit, string key, FieldText text)
    {
        var kind = text.AsJson ? ColumnKind.Json : text.References || text.Field.Kind is "text" or "slug" or "richText" or "enum" ? ColumnKind.Text : ColumnKind.Number;
        Control Words(FieldText t) => t.Words switch { null => Pad(Ui.Text("null", 12, Ui.Ink3, mono: true)), "" => Pad(Ui.Text(t.References ? "empty list" : "empty text", 12, Ui.Ink3, mono: true)), var words => Plain(words, kind) };
        if (!edit.Conflicts.TryGetValue(key, out var now))
        {
            var discard = new Tap(Ui.Text("Discard", 12.5, Ui.Accent), () => _entries.Editing.Discard(edit, key), $"Discard {key}", new(5, 0));
            var stack = Ui.Down(1, Ui.Across(6, Ui.Text("Not saved", 12, Ui.Warn, FontWeight.SemiBold), discard), Words(text));
            if (edit.Errors.TryGetValue(key, out var wrong)) { stack.Children.Add(Ui.Text(wrong, 12.5, Ui.Bad, wrap: true)); }
            return stack;
        }
        Control Side(string name, FieldText t)
        {
            var label = Ui.Text(name, 12, Ui.Ink2, FontWeight.Medium, wrap: true).Margin(0, 2, 8);
            label.VerticalAlignment = VerticalAlignment.Top;
            return _narrow ? Ui.Down(0, label, Words(t)) : Ui.Cells("86,*", "Auto", label.At(), Words(t).At(1));
        }
        var editing = _entries.Editing;
        return new Border
        {
            Background = Ui.WarnSoft, CornerRadius = new(5), Padding = new(9, 6), Margin = new(0, 2),
            Child = Ui.Down(5, Side("When you opened it", new(text.Field, text.Base)), Side("Now", new(text.Field, now)), Side("Yours", text),
                new WrapPanel { ItemSpacing = 6, LineSpacing = 4, Margin = new(0, 3, 0, 0), Children =
                {
                    Ui.Button("Keep theirs", () => editing.KeepTheirs(edit, key)).Named($"Keep theirs in {key}"), Ui.Button("Use mine", () => editing.KeepMine(edit, key, go: true)).Named($"Use mine in {key}"),
                    Ui.Button("Edit mine", () => { editing.KeepMine(edit, key, go: false); Open(key); }).Named($"Edit mine in {key}"),
                } }),
        };
    }

    /// <summary>What stands under the entry: what isn't saved and the way to save it, or what became of the last save.</summary>
    private void Bar_()
    {
        var (edit, editing) = (Edit, _entries.Editing);
        string? text = null;
        var tone = Tone.Plain;
        List<Control> buttons = [];
        List<string> notes = [];
        if (_offer is { } offer)
        {
            (text, tone) = (offer.Text, Tone.Attention);
            if (offer is { Label: { } label, Run: { } run }) { buttons.Add(Ui.Button(label, run, true)); }
            buttons.Add(Ui.Button("Close", () => { _offer = null; Bar_(); }));
        }
        else if (edit is { Saving: true }) { text = $"Saving in {editing.Where}"; }
        else if (edit is { Pending: not null })
        {
            (text, tone) = (edit.Said, Tone.Attention);
            buttons.Add(Ui.Button("Ask again", () => _ = editing.AskAgainAsync(edit), true));
        }
        else if (edit is { Dirty: true })
        {
            var changed = edit.Changed.ToList();
            (text, tone) = edit.Said is { } said ? (said, edit.Tone) : ($"Not saved: {string.Join(", ", changed.Select(t => t.Field.Key))}", Tone.Attention);
            if (edit.Conflicts.Count == 0)
            {
                if (edit.NeedsAdding) { buttons.Add(Ui.Button($"Add to {editing.Where}", Add, true)); }
                else
                {
                    var save = Ui.Button(_detail!.Open.Any(o => !o.You) ? "Save anyway" : $"Save in {editing.Where}", SaveNow, true);
                    ToolTip.SetTip(save, Ui.Keys("Save what is changed in this entry (Ctrl+S)"));
                    buttons.Add(save);
                }
            }
            if (edit.Conflicts.Count == 0) { buttons.Add(Ui.Button(changed.Count > 1 ? "Discard all" : "Discard", () => editing.Discard(edit))); }
            // The open editor looks a long text through only when the typing rests.
            foreach (var t in changed) { notes.AddRange((t.Field.Key == _open ? _editor!.Notes : t.Notes).Select(n => $"{t.Field.Key}: {n}")); }
        }
        else if (edit is { Said: { } became })
        {
            (text, tone) = (became, edit.Tone);
            notes.AddRange(edit.Notes);
            if (edit.Undo is not null) { buttons.Add(Ui.Button(edit.Undone ? "Redo" : "Undo", () => _ = editing.UndoAsync(edit))); }
        }
        // The same words don't make the bar again, or a button would lose the focus.
        var shows = $"{text}|{tone}|{string.Join('|', notes)}|{string.Join('|', buttons.Select(Avalonia.Automation.AutomationProperties.GetName))}";
        if (shows == _bared) { return; }
        var inside = _bar.IsKeyboardFocusWithin;
        (_bared, _bar.IsVisible) = (shows, text is not null);
        if (text is null) { _bar.Child = null; if (inside) { Enter(); } return; }
        var words = Ui.Down(2, Ui.Text(text, 13, tone == Tone.Bad ? Ui.Bad : Ui.Ink, FontWeight.Medium, wrap: true));
        foreach (var note in notes.Take(4)) { words.Children.Add(Ui.Text(note, 12.5, Ui.Ink2, wrap: true)); }
        var sign = Ui.Sign(tone, 15) ?? new Panel();
        sign.VerticalAlignment = VerticalAlignment.Top;
        var side = new WrapPanel { ItemSpacing = 6, LineSpacing = 4 };
        side.Children.AddRange(buttons);
        side.VerticalAlignment = VerticalAlignment.Center;
        var narrow = !_wide;
        _bar.Child = Ui.Cells("Auto,*,Auto", "Auto,Auto", sign.Margin(0, 2, sign is Panel { Children.Count: 0 } ? 0 : 8).At(), words.At(1), (narrow ? side.Margin(0, 6, 0, 0).At(1, 1, 2) : side.Margin(12).At(2)));
        // While something is sent there is no button, and the focus waits on a field.
        if (inside || _parked is not null && FocusedField == _parked)
        {
            var to = Stops(side).FirstOrDefault();
            _parked = null;
            if (to is null && _fields.Children.OfType<FieldRow>().FirstOrDefault(r => r.Focusable) is { } row) { (to, _parked) = (row, row.Key); }
            to?.Focus(NavigationMethod.Directional);
        }
    }
    private string? _bared, _parked;

    private static Control Pad(Control c) { c.Margin = new(0, 1); c.HorizontalAlignment = HorizontalAlignment.Left; return c; }

    private Control Value(ColumnKind kind, string? text, IReadOnlyList<EntryRef> refs)
    {
        if (kind is ColumnKind.Ref or ColumnKind.Refs && refs.Count > 0) { return Links(refs); }
        if (text is null) { return Pad(Ui.Text("null", 12, Ui.Ink3, mono: true)); }
        if (kind == ColumnKind.Status) { return Pad(Ui.StatusText(text)); }
        if (text.Length == 0) { return Pad(Ui.Text("empty text", 12, Ui.Ink3, mono: true)); }
        if (kind == ColumnKind.Json) { text = Outline.Of(text); }
        return refs.Count == 0 ? Plain(text, kind) : Ui.Down(3, Plain(text, kind), Links(refs));
    }

    private Control PreviewOf(StoredFile file, string field)
    {
        if (!file.Pictured) { return Pad(Ui.Text($"There is no preview of {file.MediaType}.", 12.5, Ui.Ink3, wrap: true)); }
        if (!_previews.TryGetValue((field, file.Sha256), out var preview)) { _previews[(field, file.Sha256)] = preview = new(file); }
        _used.Add((field, file.Sha256));
        return preview.Show(field);
    }

    private static Control Plain(string text, ColumnKind kind, IBrush? ink = null)
    {
        var words = kind is ColumnKind.Text or ColumnKind.Rich or ColumnKind.Enum;
        var block = Ui.Selectable(text.Length <= LongText ? text : text[..Cut(text)] + "…", words ? 13 : 12, ink, mono: !words);
        if (text.Length <= LongText) { return Pad(block); }
        // Laying out a whole book takes time that nobody asked for.
        var stack = Ui.Down(2, block);
        stack.Children.Add(new Tap(Ui.Text($"Show all {text.Length:N0} characters", 13, Ui.Accent), () => { block.Text = text; stack.Children.RemoveAt(1); }, "Show the whole text", new(5, 1)) { Margin = new(-6, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left });
        return stack.Margin(0, 1);
        static int Cut(string t) => char.IsHighSurrogate(t[LongText - 1]) ? LongText - 1 : LongText;
    }

    /// <summary>A field that the draft changes: both values, each named, so that colour isn't the only difference.</summary>
    private Control Changed(DetailField field, FieldChange change)
    {
        Control Side(string name, string? value, IBrush ink, bool old)
        {
            var text = value is null ? Pad(Ui.Text("null", 12, Ui.Ink3, mono: true)) : Plain(value, field.Kind, ink);
            if (old && text is SelectableTextBlock t) { t.TextDecorations = TextDecorations.Strikethrough; }
            var label = Ui.Text(name, 11.5, Ui.Ink3).Margin(0, 2, 0, 0);
            label.VerticalAlignment = VerticalAlignment.Top;
            return Ui.Cells("62,*", "Auto", label.At(), text.At(1));
        }
        var stack = Ui.Down(1, Side("draft", change.Draft, Ui.Good, false), Side("published", change.Published, Ui.Bad, true));
        if (field.Refs.Count > 0) { stack.Children.Add(Links(field.Refs)); }
        return stack;
    }

    private Control Links(IReadOnlyList<EntryRef> refs)
    {
        var list = new StackPanel();
        void Add(int from, int to)
        {
            for (var i = from; i < to; i++)
            {
                var r = refs[i];
                var name = r.Title ?? $"{r.Type} {r.Id}";
                list.Children.Add(new Tap(Ui.Cells("*,Auto", "Auto", Ui.Text(name, 13, Ui.Accent).At(), Ui.Icon(Ui.Follow, Ui.Accent, 13).At(1)), () => _follow(this, r), $"Follow to {name}", new(5, 0)) { Margin = new(-6, 0, 0, 0), On = Followed == r.Id });
            }
        }
        Add(0, Math.Min(refs.Count, ManyRefs));
        if (refs.Count > ManyRefs) { More(list, refs.Count - ManyRefs, () => Add(ManyRefs, refs.Count)); }
        return list;
    }

    private static void More(StackPanel list, int count, Action add)
    {
        Tap? more = null;
        more = new Tap(Ui.Text($"Show {count:N0} more", 13, Ui.Accent), () => { list.Children.Remove(more!); add(); }, $"Show {count:N0} more", new(5, 1)) { Margin = new(-6, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        list.Children.Add(more);
    }

    // The other parts.

    private void Json_(Exception? error)
    {
        _json.Text = _detail?.Json ?? "";
        _jsonState.Text = error?.Message ?? (_detail is null ? "Reading" : "");
        _jsonState.Foreground = error is null ? Ui.Ink3 : Ui.Bad;
    }

    private void References(IReadOnlyList<Incoming> found, Step step)
    {
        if (found.Count == 0) { _references.Children.Add(Ui.Text("No entry refers to this one.", 13, Ui.Ink3, wrap: true).Margin(0, 6)); return; }
        foreach (var i in found)
        {
            var all = new Tap(Ui.Across(6, Ui.Text("Show in grid", 12.5, Ui.Accent)), () => _entries.List(i, step), $"Show the {i.Entries.Count:N0} entries of {i.Type} in the grid", new(5, 1));
            // A field deep inside components has a long path, which takes more lines rather than losing its end.
            var name = Ui.Text($"{i.Type}.{i.Field}", 12.5, Ui.Ink, FontWeight.Medium, mono: true, wrap: true).Margin(0, 1, 8, 0);
            var count = Ui.Text(i.Entries.Count.ToString("N0"), 12, Ui.Ink3, mono: true).Margin(0, 2, 6, 0);
            name.VerticalAlignment = count.VerticalAlignment = all.VerticalAlignment = VerticalAlignment.Top;
            _references.Children.Add(Ui.Cells("*,Auto,Auto", "Auto", name.At(), count.At(1), all.At(2)).Margin(0, _references.Children.Count > 0 ? 10 : 0, 0, 0));
            var list = new StackPanel();
            void Add(int from, int to)
            {
                for (var n = from; n < to; n++)
                {
                    var x = i.Entries[n];
                    var title = x.Title ?? x.Id.ToString();
                    list.Children.Add(new Tap(Ui.Cells("Auto,*", "Auto", Ui.Dot(x.Status).At(), Ui.Text(title, 13, Ui.Ink2).Margin(8).At(1)), () => _follow(this, new(x.Id, i.Type, x.Title)), $"Follow to {title}, {x.Status}", new(5, 1)) { Margin = new(-6, 0, 0, 0) });
                }
            }
            Add(0, Math.Min(ManyEntries, i.Entries.Count));
            // Beyond some hundreds the grid is the better list.
            if (i.Entries.Count > ManyEntries) { More(list, Math.Min(200, i.Entries.Count) - ManyEntries, () => Add(ManyEntries, Math.Min(200, i.Entries.Count))); }
            _references.Children.Add(list);
        }
    }

    private void History(IReadOnlyList<HistoryItem> items)
    {
        if (items.Count == 0) { _history.Children.Add(Ui.Text("The host has no history of this entry.", 13, Ui.Ink3, wrap: true).Margin(0, 6)); return; }
        foreach (var h in items.Take(300))
        {
            var who = Ui.Text((h.By ?? "someone unknown") + (h.ByAgent ? ", an agent" : ""), 12, Ui.Ink3);
            var version = Ui.Text(h.Version is { Length: > 12 } v ? v[..8] : h.Version, 11.5, Ui.Ink3, mono: true).Margin(10);
            version.HorizontalAlignment = HorizontalAlignment.Right;
            _history.Children.Add(Ui.Box(Ui.Cells("*,Auto", "Auto,Auto", Ui.Text(h.What, 13, wrap: true).At(), Ui.Text(Times.Text(h.At.UtcTicks), 11.5, Ui.Ink3, mono: true).Margin(10).At(1),
                who.At(0, 1), version.At(1, 1)), padding: new(0, 5), border: new(0, 0, 0, 1)));
        }
        if (items.Count > 300) { _history.Children.Add(Ui.Text($"{items.Count - 300:N0} older ones aren't shown.", 13, Ui.Ink3).Margin(0, 6)); }
    }
}
