using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// The drawer beside a list of records. It tells of the whole list until a record is chosen. Following a link to another record adds a step to the trail,
/// which leaves the list alone, and each step keeps its pane, so going back is where the person left it.
/// </summary>
public sealed class RecordDrawer : UserPanel
{
    private readonly IRecords _records;
    private readonly Listing _listing;
    private readonly Action<Target, string?> _leave;
    private readonly Func<IReadOnlyList<DetailAction>, Tap?> _offer;
    private readonly List<(RecordStep Step, RecordPane Pane)> _steps = [];
    private readonly StackPanel _crumbs = Ui.Across(1), _acts = Ui.Across(2);
    private readonly Decorator _body = new();
    private readonly Tap _back, _forward, _aboutTap;
    private int _at;
    private RecordTab _tab;
    private RecordDetail? _about;
    private bool _any;

    public IReadOnlyList<RecordStep> Trail => [.. _steps.Select(s => s.Step)];
    public int At => _at;
    public RecordPane? Pane => _at < _steps.Count ? _steps[_at].Pane : null;
    public RecordStep? Current => _at < _steps.Count ? _steps[_at].Step : null;
    public RecordTab Tab => _tab;
    /// <summary>Whether it tells of the list, and not of a record.</summary>
    public bool OnAbout => _steps.Count == 0 || _steps[0].Step.Whole == _about && _about is not null;

    /// <param name="leave">Goes to what belongs in another place.</param>
    /// <param name="about">Leaves the record that is chosen.</param>
    /// <param name="offer">Makes the button for what can be done with a record.</param>
    public RecordDrawer(IRecords records, Listing listing, Action<Target, string?> leave, Action about, Action turn, Action close, Func<IReadOnlyList<DetailAction>, Tap?> offer)
    {
        (_records, _listing, _leave, _offer) = (records, listing, leave, offer);
        _back = Ui.IconButton(Ui.Left, "Back along the trail", () => Go(-1), "Alt+Left");
        _forward = Ui.IconButton(Ui.Right, "Forward along the trail", () => Go(1), "Alt+Right");
        _aboutTap = Ui.IconButton(Ui.Info, "About the list", about, "Ctrl+0");
        var crumbs = new ScrollViewer { Content = _crumbs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        var buttons = Ui.Across(2, _aboutTap, Ui.IconButton(Ui.Beside, "Record below or beside the list", turn, "Ctrl+Shift+D"), Ui.IconButton(Ui.Cross, "Close the record", close, "Escape"));
        var head = Ui.Cells("Auto,Auto,*,Auto,Auto", "Auto", _back.At(), _forward.At(1), crumbs.Margin(4).At(2), _acts.At(3), buttons.Margin(6).At(4));
        Content = Ui.Cells("*", "Auto,*", Ui.Box(head, Ui.Raised, new(8, 2, 8, 2), new(0, 0, 0, 1)).At(), _body.At(0, 1));
        SizeChanged += (_, _) => Trail_();
        Clear();
    }

    /// <summary>What there is to say of the whole list, shown while no record is chosen.</summary>
    /// <param name="any">Whether the list has a record to choose.</param>
    public void About(RecordDetail? about, bool any)
    {
        var shown = OnAbout;
        (_about, _any) = (about, any);
        if (!shown) { return; }
        if (about is null || _steps.Count == 0) { ShowAbout(); return; }
        // The person may have followed a link from here, and stays where it led.
        _steps[0] = (new(_listing.Key, null, about.Title, about), _steps[0].Pane);
        _steps[0].Pane.Show(_steps[0].Step, null, TimeSpan.Zero);
        Trail_();
    }

    public void ShowAbout()
    {
        Cut(0);
        _at = 0;
        if (_about is { } about) { Add(new(_listing.Key, null, about.Title, about), null, TimeSpan.Zero); }
        else { _body.Child = Ui.Down(4, Ui.Text(_listing.Description, 13, Ui.Ink2, wrap: true), Ui.Text(_any ? "Choose a record to read it." : null, 13, Ui.Ink3, wrap: true)).Margin(16, 12, 16); }
        Lay();
    }

    public void Clear() { (_about, _any) = (null, false); ShowAbout(); }

    /// <summary>An answer has come, which may have a better title than the link that led to it.</summary>
    public void Update() => Trail_();

    /// <summary>The list's selection. It starts the trail over.</summary>
    public void Show(RecordStep step, IReadOnlyList<Fact>? row, bool now = false)
    {
        if (_steps.Count > 0 && _steps[0].Step == step) { return; }
        // The pane is used again, or holding an arrow key down would make one for each row.
        var pane = _steps.Count > 0 ? _steps[0].Pane : null;
        Cut(1);
        _at = 0;
        if (pane is null) { Add(step, row, now ? TimeSpan.Zero : Drawer.Pause); } else { _steps[0] = (step, pane); pane.Show(step, row, now ? TimeSpan.Zero : Drawer.Pause); }
        Lay();
    }

    private void Add(RecordStep step, IReadOnlyList<Fact>? row, TimeSpan wait)
    {
        var pane = new RecordPane(_records, Follow, tab => { _tab = tab; Lay(); });
        _steps.Add((step, pane));
        pane.Show(step, row, wait);
    }

    private void Cut(int from)
    {
        for (var i = _steps.Count - 1; i >= from; i--) { _steps[i].Pane.Stop(); _steps.RemoveAt(i); }
    }

    /// <summary>A record opens here, one step on. An entry belongs in Content.</summary>
    public void Follow(Target target, string? title)
    {
        if (target is not RecordTarget to) { _leave(target, title); return; }
        Cut(_at + 1);
        Add(new(to.Listing, to.Id, title ?? to.Id), null, TimeSpan.Zero);
        _at = _steps.Count - 1;
        _tab = RecordTab.Details;
        Lay();
        Dispatcher.UIThread.Post(() => Pane?.Enter(), DispatcherPriority.Background);
    }

    /// <summary>Asks the host again for the records that are shown.</summary>
    public void Refresh() { foreach (var (step, pane) in _steps) { if (step is { Whole: null, Id: not null }) { pane.Show(step, null, TimeSpan.Zero, again: true); } } }

    public bool CanGo(int by) => _at + by >= 0 && _at + by < _steps.Count;
    public void Go(int by) { if (CanGo(by)) { Jump(_at + by); } }

    private void Jump(int at)
    {
        var inside = IsKeyboardFocusWithin;
        _at = at;
        Lay();
        if (inside) { Pane?.Enter(); }
    }

    public void Choose(RecordTab tab) { _tab = tab; Lay(); Pane?.Enter(); }

    private void Lay()
    {
        if (Pane is { } pane) { if (_body.Child != pane) { _body.Child = pane; } pane.Lay(_tab); }
        Trail_();
    }

    private void Trail_()
    {
        (_back.IsEnabled, _forward.IsEnabled) = (CanGo(-1), CanGo(1));
        (_back.Opacity, _forward.Opacity) = (CanGo(-1) ? 1 : .4, CanGo(1) ? 1 : .4);
        (_back.IsVisible, _forward.IsVisible) = (_steps.Count > 1, _steps.Count > 1);
        _aboutTap.IsVisible = !OnAbout;
        _crumbs.Children.Clear();
        if (_steps.Count <= 1) { _crumbs.Children.Add(Ui.Text(OnAbout ? "About the list" : "Record", 12.5, Ui.Ink2, FontWeight.SemiBold).Margin(5, 4)); }
        for (var i = 0; i < _steps.Count && _steps.Count > 1; i++)
        {
            if (i > 0) { _crumbs.Children.Add(Ui.Icon(Ui.Right, size: 11)); }
            var (at, on) = (i, i == _at);
            var title = _steps[i].Pane.Detail?.Title ?? _steps[i].Step.Title;
            var name = Ui.Text(title.ReplaceLineEndings(" "), 12.5, on ? Ui.Ink : i < _at ? Ui.Ink2 : Ui.Ink3, on ? FontWeight.SemiBold : FontWeight.Normal);
            name.MaxWidth = Bounds.Width < 720 ? 130 : 260;
            var crumb = new Tap(name, () => Jump(at), title, new(5, 2));
            _crumbs.Children.Add(crumb);
            if (on) { Dispatcher.UIThread.Post(() => crumb.BringIntoView()); }
        }
        _acts.Children.Clear();
        if (Pane?.Detail is { } detail && _offer(detail.Actions) is { } offered) { _acts.Children.Add(offered); }
        if (Current is not { Id: { } id } step) { return; }
        if (step.Listing != _listing.Key) { _acts.Children.Add(Act("Show in its list", () => _leave(new RecordTarget(step.Listing, id), step.Title))); }
        _acts.Children.Add(Act("Copy id", () => _records.Copy(Pane?.Detail?.Id ?? id, "the id")));
        static Tap Act(string name, Action run) => new(Ui.Text(name, 12.5, Ui.Accent), run, name, new(6, 2));
    }
}
