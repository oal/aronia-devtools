using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>Something to do with the entry in the drawer.</summary>
public sealed record EntryAction(string Name, Action<Step, EntryDetail?> Run, Func<Step, EntryDetail?, bool>? When = null);

/// <summary>
/// The entry drawer. It shows the grid's selected entry, and following a reference adds a step to its trail, which
/// leaves the grid and the query alone. The last steps show beside each other when there is room.
/// </summary>
public sealed class Drawer : UserPanel
{
    public const double PaneWidth = 420, WideWidth = 1000;
    /// <summary>How long the grid's selection must rest on an entry before the host is asked for it.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(120);
    private readonly IEntries _entries;
    private readonly IReadOnlyList<EntryAction> _actions;
    private readonly Func<IReadOnlyList<DetailAction>, Tap?> _offer;
    private readonly List<Step> _steps = [];
    private readonly Dictionary<int, EntryPane> _panes = [];
    private readonly StackPanel _crumbs = Ui.Across(1);
    private readonly WrapPanel _acts = new() { ItemSpacing = 2 };
    private readonly Grid _head;
    private readonly PaneRow _row = new();
    private readonly Tap _back, _forward;
    private readonly ScrollViewer _crumbView;
    private int _at;
    private string _heading = "Entry";
    // The tab of the first pane, which stays when the grid's selection is another one or none.
    private Tab _tab;

    public IReadOnlyList<Step> Trail => _steps;
    public int At => _at;
    public EntryPane? Pane => _panes.GetValueOrDefault(_at);
    /// <summary>The first of the trail, which the grid's selection leads to.</summary>
    public EntryPane? Root => _panes.GetValueOrDefault(0);
    public Step? Current => _at < _steps.Count ? _steps[_at] : null;
    public int Beside => _row.Children.Count;
    /// <summary>What a trail of one says of its entry.</summary>
    public string Heading { get => _heading; set { if (_heading != value) { _heading = value; Trail_(); } } }
    public IEnumerable<Control> Actions => _acts.Children;
    /// <summary>Another entry may be the current one.</summary>
    public event Action? Moved;

    /// <param name="offer">Makes the button for what the host lets the person do with an entry.</param>
    public Drawer(IEntries entries, IReadOnlyList<EntryAction> actions, Action turn, Action close, Func<IReadOnlyList<DetailAction>, Tap?> offer)
    {
        (_entries, _actions, _offer) = (entries, actions, offer);
        _back = Ui.IconButton(Ui.Left, "Back along the trail", () => Go(-1), "Alt+Left");
        _forward = Ui.IconButton(Ui.Right, "Forward along the trail", () => Go(1), "Alt+Right");
        _crumbView = new ScrollViewer { Content = _crumbs, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Focusable = false };
        var buttons = Ui.Across(2, Ui.IconButton(Ui.Beside, "Entry below or beside the grid", turn, "Ctrl+Shift+D"), Ui.IconButton(Ui.Cross, "Close the entry", close, "Escape"));
        _head = Ui.Cells("Auto,Auto,*,Auto,Auto", "Auto,Auto", _back.At(), _forward.At(1), _crumbView.Margin(4).At(2), _acts.At(3), buttons.Margin(6).At(4));
        _row.Children.Add(Ui.Box(null, Ui.Surface));
        Content = Ui.Cells("*", "Auto,*", Ui.Box(_head, Ui.Raised, new(8, 2, 8, 2), new(0, 0, 0, 1)).At(), _row.At(0, 1));
        SizeChanged += (_, _) => Lay();
    }

    /// <summary>The grid's selection. It starts the trail over.</summary>
    public void Show(Step step, ITable? table, int row, bool now = false)
    {
        if (_steps.Count > 0 && _steps[0] == step && _panes.ContainsKey(0)) { return; }
        Cut(1);
        if (_steps.Count == 0) { _steps.Add(step); } else { _steps[0] = step; }
        _at = 0;
        Pane_(0).Show(step, table, row, now ? TimeSpan.Zero : Pause);
        Lay();
    }

    public void Clear()
    {
        Cut(0);
        _at = 0;
        _row.Children.Clear();
        _row.Children.Add(Ui.Box(Ui.Text("No entry is selected.", 13, Ui.Ink3).Margin(16, 12), Ui.Surface));
        Trail_();
    }

    /// <summary>Asks the host again for everything that is shown.</summary>
    public void Refresh() { foreach (var (i, pane) in _panes) { pane.Show(_steps[i], null, -1, TimeSpan.Zero); } Lay(); }

    /// <summary>The pane that the person works in: the one with the focus, or else the last one.</summary>
    public EntryPane? Active => _row.Children.OfType<EntryPane>().FirstOrDefault(p => p.IsKeyboardFocusWithin) ?? Pane;

    /// <summary>The texts of an entry changed, or what became of a save.</summary>
    public void Edited(EntryEdit edit) { foreach (var pane in _panes.Values.ToList()) { pane.Edited(edit); } }

    /// <summary>An entry is known to be like this now.</summary>
    public void Learn(EntryDetail now) { foreach (var pane in _panes.Values.ToList()) { pane.Learn(now); } Trail_(); }

    /// <summary>Asks for the same trail again in another view of the content. What was read in the one before isn't shown any more.</summary>
    /// <param name="but">An entry that is known in that view already.</param>
    public void Reread(Guid? but = null)
    {
        for (var i = 0; i < _steps.Count; i++)
        {
            // The title may be another one there too.
            _steps[i] = _steps[i] with { Title = null };
            if (!_panes.TryGetValue(i, out var pane)) { continue; }
            if (_steps[i].Id != but) { pane.Reread(_steps[i]); }
        }
        Lay();
    }

    /// <summary>What the changeset does with the entries is known, or changed.</summary>
    public void Marked() { foreach (var pane in _panes.Values) { pane.Marked(); } }

    private void Cut(int from)
    {
        for (var i = _steps.Count - 1; i >= from; i--)
        {
            _steps.RemoveAt(i);
            if (_panes.Remove(i, out var pane)) { pane.Stop(); }
        }
    }

    private EntryPane Pane_(int at) => _panes.TryGetValue(at, out var pane) ? pane : _panes[at] = new EntryPane(_entries, Follow, Turn);

    /// <summary>Shows a part of one pane. The others stay as they are.</summary>
    private void Turn(EntryPane pane, Tab tab)
    {
        if (pane == Root) { _tab = tab; }
        pane.Lay(pane.Wide, tab);
    }

    public void Follow(EntryPane from, EntryRef to)
    {
        var at = _panes.First(p => p.Value == from).Key;
        from.Mark(to.Id);
        Cut(at + 1);
        _steps.Add(new(to.Id, to.Type, to.Title));
        _at = at + 1;
        Pane_(_at).Show(_steps[_at], null, -1, TimeSpan.Zero);
        Lay();
        // The link that had the focus was drawn again, or is out of sight now.
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Pane?.Enter(), Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>Follows a reference from the grid's own cell: one step out from the selected entry.</summary>
    public void Follow(EntryRef to) { if (_panes.TryGetValue(0, out var root)) { Follow(root, to); } }

    public bool CanGo(int by) => _at + by >= 0 && _at + by < _steps.Count;
    public void Go(int by) { if (CanGo(by)) { Jump(_at + by); } }

    public IEnumerable<EntryPane> Panes => _panes.Values;
    public void Reveal(EntryPane pane) { Jump(_panes.First(p => p.Value == pane).Key); Turn(pane, Tab.Fields); pane.Enter(Tab.Fields); }

    private void Jump(int at)
    {
        var inside = IsKeyboardFocusWithin;
        _at = at;
        Lay();
        if (inside) { Pane?.Enter(); }
    }

    /// <summary>Shows a part of the pane that the person works in.</summary>
    public void Choose(Tab tab) { if (Active is { } pane) { Turn(pane, tab); pane.Enter(tab); } }

    private void Lay()
    {
        if (_steps.Count == 0) { return; }
        var width = Bounds.Width > 0 ? Bounds.Width : 800;
        var room = Math.Clamp((int)(width / PaneWidth), 1, 6);
        var shown = Math.Min(room, _at + 1);
        var panes = Enumerable.Range(_at + 1 - shown, shown).Select(Pane_).ToList();
        if (!_row.Children.SequenceEqual(panes)) { _row.Children.Clear(); _row.Children.AddRange(panes); }
        foreach (var pane in panes) { pane.Lay(shown == 1 && width >= WideWidth, pane == Root ? _tab : pane.Tab); }
        // The actions go under the trail when they don't fit beside it.
        var narrow = width < 720;
        Grid.SetRow(_acts, narrow ? 1 : 0);
        Grid.SetColumn(_acts, narrow ? 0 : 3);
        Grid.SetColumnSpan(_acts, narrow ? 5 : 1);
        Trail_();
    }

    private void Trail_()
    {
        (_back.IsEnabled, _forward.IsEnabled) = (CanGo(-1), CanGo(1));
        (_back.Opacity, _forward.Opacity) = (CanGo(-1) ? 1 : .4, CanGo(1) ? 1 : .4);
        _crumbs.Children.Clear();
        // The entry's own title is right below, so a trail of one says nothing.
        (_back.IsVisible, _forward.IsVisible) = (_steps.Count > 1, _steps.Count > 1);
        if (_steps.Count == 1) { _crumbs.Children.Add(Ui.Text(_heading, 12.5, Ui.Ink2, FontWeight.SemiBold).Margin(5, 4)); }
        for (var i = 0; i < _steps.Count && _steps.Count > 1; i++)
        {
            if (i > 0) { _crumbs.Children.Add(Ui.Icon(Ui.Right, size: 11)); }
            var (at, on) = (i, i == _at);
            var title = _steps[i].Title ?? _panes.GetValueOrDefault(i)?.Detail?.Title ?? _steps[i].Type;
            var name = Ui.Text(title.ReplaceLineEndings(" "), 12.5, on ? Ui.Ink : i < _at ? Ui.Ink2 : Ui.Ink3, on ? FontWeight.SemiBold : FontWeight.Normal);
            name.MaxWidth = Bounds.Width < 720 ? 130 : _steps.Count > 3 ? 150 : 260;
            var crumb = new Tap(name, () => Jump(at), title, new(5, 2));
            _crumbs.Children.Add(crumb);
            if (on) { Avalonia.Threading.Dispatcher.UIThread.Post(() => crumb.BringIntoView()); }
        }
        Moved?.Invoke();
        _acts.Children.Clear();
        if (Current is not { } step) { return; }
        var detail = Pane?.Detail;
        if (detail is not null && _offer(detail.Actions) is { } offered) { _acts.Children.Add(offered); }
        foreach (var action in _actions)
        {
            if (action.When?.Invoke(step, detail) == false) { continue; }
            _acts.Children.Add(new Tap(Ui.Text(action.Name, 12.5, Ui.Accent), () => action.Run(step, Pane?.Detail), action.Name, new(6, 2)));
        }
    }

    /// <summary>An answer has come for an entry in the trail, which may allow more actions.</summary>
    public void Update() => Trail_();

    /// <summary>Panes of equal width with a line between.</summary>
    private sealed class PaneRow : Panel
    {
        // The ground shows as a line between the panes.
        public PaneRow() => (ClipToBounds, Background) = (true, Ui.LineStrong);
        protected override Size MeasureOverride(Size size)
        {
            foreach (var c in Children) { c.Measure(new Size(Math.Max(0, size.Width / Children.Count - 1), size.Height)); }
            return default;
        }
        protected override Size ArrangeOverride(Size size)
        {
            var w = size.Width / Math.Max(1, Children.Count);
            for (var i = 0; i < Children.Count; i++) { Children[i].Arrange(new Rect(i * w + (i > 0 ? 1 : 0), 0, w - (i > 0 ? 1 : 0), size.Height)); }
            return size;
        }
    }
}
