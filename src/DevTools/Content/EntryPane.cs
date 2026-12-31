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
    void Copy(string text, string what);
    /// <summary>What the changeset that the entry is read through does with it. Null when there is none, or it has nothing of the entry.</summary>
    ChangesetPart? Part(Guid id);
    /// <summary>Makes the entries that refer to an entry the grid's query.</summary>
    void List(Incoming from, Step to);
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
    private readonly Action<Tab> _tabbed;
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

    public Step? Step { get; private set; }
    public EntryDetail? Detail => _detail;
    public CodeView Json => _json;
    /// <summary>The reference that was followed from here, which stays marked.</summary>
    public Guid? Followed { get; private set; }
    /// <summary>What the fields part shows now, for the checks.</summary>
    public IEnumerable<Control> Rows => _fields.Children;
    public StackPanel ReferenceList => _references;
    public StackPanel HistoryList => _history;

    public EntryPane(IEntries entries, Action<EntryPane, EntryRef> follow, Action<Tab> tabbed)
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
            var head = new Tap(Ui.Text(name, 13, weight: FontWeight.Medium), () => _tabbed(tab), name, new(9, 3));
            Avalonia.Automation.AutomationProperties.SetControlTypeOverride(head, Avalonia.Automation.Peers.AutomationControlType.TabItem);
            _heads[tab] = head;
            _tabs.Children.Add(head);
        }
        ToolTip.SetTip(_title, "");
        _headRow = Ui.Cells("Auto,*,Auto", "Auto", _icon.At(), _title.Margin(8).At(1), _state.Margin(12).At(2));
        Content = Ui.Box(Ui.Cells("*", "Auto,Auto,*", _headRow.At(), _tabs.Margin(10, 5, 10, 5).At(0, 1), Ui.Box(_body, border: new(0, 1, 0, 0)).At(0, 2)), Ui.Surface);
        KeyDown += OnKeys;
    }

    // What is shown.

    /// <param name="table">Where the entry's row is, when the grid has it: its cells show until the host answers.</param>
    /// <param name="wait">How long the selection must rest here before the host is asked.</param>
    public void Show(Step step, ITable? table, int row, TimeSpan wait)
    {
        var same = Step?.Id == step.Id;
        _asked.Cancel();
        _asked = new();
        (Step, _table, _row, _referencesAsked, _historyAsked) = (step, table, row, false, false);
        if (!same) { (_detail, Followed) = (null, null); _fieldsView.Offset = _referencesView.Offset = _historyView.Offset = default; }
        if (_entries.Known(step.Id) is { } known) { _detail = known; }
        Head();
        if (!same || _detail is not null) { Fields(null); Json_(null); }
        if (!same) { foreach (var part in (StackPanel[])[_references, _history]) { part.Children.Clear(); part.Children.Add(Ui.Text("Reading", 13, Ui.Ink3).Margin(0, 6)); } }
        _ = AskAsync(step.Id, wait, _asked.Token);
    }

    /// <summary>Drops what was read, so that the next <see cref="Show"/> starts as for another entry.</summary>
    public void Forget() { _asked.Cancel(); (Step, _detail, _table, _row, Followed) = (null, null, null, -1, null); }

    public void Marked() { Head(); if (_detail is not null || _table is not null) { Fields(null); } }

    /// <summary>Stops asking, for a pane that is no longer shown.</summary>
    public void Stop() => _asked.Cancel();

    public void Mark(Guid? followed) { Followed = followed; Fields(null); }

    private async Task AskAsync(Guid id, TimeSpan wait, CancellationToken ct)
    {
        try
        {
            if (_detail is null)
            {
                if (wait > TimeSpan.Zero) { await Task.Delay(wait, ct); }
                var detail = await _entries.GetAsync(id, ct);
                if (ct.IsCancellationRequested) { return; }
                _detail = detail;
                Head();
                Fields(null);
                Json_(null);
            }
            else if (wait > TimeSpan.Zero) { await Task.Delay(wait, ct); }
            _rested = ct;
            Rest();
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (ct.IsCancellationRequested) { return; }
            Fields(e);
            Json_(e);
            foreach (var part in (StackPanel[])[_references, _history]) { part.Children.Clear(); part.Children.Add(Problem(e)); }
        }
        catch (OperationCanceledException) { }
    }

    // The token for which the selection has rested, after which references and history may be asked for too.
    private CancellationToken _rested;

    /// <summary>Asks for the references and the history, each only when its part is on the screen.</summary>
    private void Rest()
    {
        var ct = _asked.Token;
        if (Step is not { } step || _rested != ct) { return; }
        if (!_referencesAsked && (_wide || _tab == Tab.References)) { _referencesAsked = true; _ = PartAsync(_references, () => _entries.ReferencesAsync(step.Id, ct), found => References(found, step), ct); }
        if (!_historyAsked && (_wide || _tab == Tab.History)) { _historyAsked = true; _ = PartAsync(_history, () => _entries.HistoryAsync(step.Id, ct), History, ct); }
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
        if ((part ?? (_wide ? Tab.Fields : _tab)) == Tab.Json) { _json.Surface.Focus(NavigationMethod.Directional); return; }
        Control from = part switch { Tab.References => _references, Tab.History => _history, Tab.Fields => _fields, _ => _body };
        if (Stops(from).FirstOrDefault() is { } first) { first.Focus(NavigationMethod.Directional); }
        else if (!_wide) { _heads[_tab].Focus(NavigationMethod.Directional); }
        else { _json.Surface.Focus(NavigationMethod.Directional); }
    }

    private static IEnumerable<Control> Stops(Control c)
    {
        if (!c.IsVisible) { yield break; }
        if (c is Tap { Focusable: true }) { yield return c; }
        else if (c is Panel p) { foreach (var x in p.Children) { foreach (var s in Stops(x)) { yield return s; } } }
        else if (c is Decorator { Child: { } d }) { foreach (var s in Stops(d)) { yield return s; } }
        else if (c is ScrollViewer { Content: Control v }) { foreach (var s in Stops(v)) { yield return s; } }
    }

    /// <summary>Up and Down go between references, and scroll when there are none in that direction. Left and Right change the tab.</summary>
    private void OnKeys(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || Step is null) { return; }
        if (e.Key is Key.Left or Key.Right && _tabs.IsKeyboardFocusWithin)
        {
            var tab = (Tab)(((int)_tab + (e.Key == Key.Right ? 1 : 3)) % 4);
            _tabbed(tab);
            _heads[tab].Focus(NavigationMethod.Directional);
            e.Handled = true;
        }
        if (e.Key is not (Key.Up or Key.Down)) { return; }
        var stops = Stops(_body).ToList();
        var now = stops.FindIndex(c => c.IsKeyboardFocusWithin);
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
        if (said.Count > 0) { _fields.Children.Add(Ui.Box(Ui.Text(string.Join(' ', said), 12.5, Ui.Ink, wrap: true), Ui.WarnSoft, new(10, 6)).Margin(0, 6, 0, 6)); }
    }

    // The fields.

    private void Fields(Exception? error)
    {
        var offset = _fieldsView.Offset;
        _fields.Children.Clear();
        if (error is not null) { _fields.Children.Add(Problem(error)); } else { Notes(); }
        if (_detail is { } detail)
        {
            var changes = detail.Changes.DistinctBy(c => c.Key).ToDictionary(c => c.Key);
            var label = Label(detail.Fields.Select(f => f.Key).Concat(changes.Keys));
            foreach (var f in detail.Fields) { changes.Remove(f.Key, out var change); Field(label, f.Key, change is null ? Value(f.Kind, f.Text, f.Refs) : Changed(f, change)); }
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
        else if (error is null) { _fields.Children.Add(Ui.Text("Reading", 13, Ui.Ink3).Margin(0, 6)); }
        _fieldsView.Offset = offset;
    }

    private static double Label(IEnumerable<string> keys) => Math.Clamp(keys.Select(k => k.Length).DefaultIfEmpty(8).Max() * 7.3 + 16, 96, 190);

    private void Field(double label, string key, Control value)
    {
        var name = Ui.Text(key, 12, Ui.Ink3, mono: true).Margin(0, 3, 8);
        name.VerticalAlignment = VerticalAlignment.Top;
        if (key.Length * 7.3 + 8 > label) { ToolTip.SetTip(name, key); }
        _fields.Children.Add(Ui.Box(Ui.Cells($"{label.ToString(CultureInfo.InvariantCulture)},*", "Auto", name.At(), value.At(1)), padding: new(0, 3), border: new(0, 0, 0, 1)));
    }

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
            _history.Children.Add(Ui.Box(Ui.Cells("*,Auto", "Auto,Auto", Ui.Text(h.What, 13, wrap: true).At(), Ui.Text(h.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), 11.5, Ui.Ink3, mono: true).Margin(10).At(1),
                who.At(0, 1), version.At(1, 1)), padding: new(0, 5), border: new(0, 0, 0, 1)));
        }
        if (items.Count > 300) { _history.Children.Add(Ui.Text($"{items.Count - 300:N0} older ones aren't shown.", 13, Ui.Ink3).Margin(0, 6)); }
    }
}
