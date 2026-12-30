using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace Aronia.DevTools;

/// <summary>A piece of a sheet, made into controls when it comes near the screen.</summary>
/// <param name="guess">About how high it is, until it has been measured.</param>
/// <param name="build">Gets the block and the sheet's width.</param>
public sealed class Block(double guess, Func<Block, double, Control> build)
{
    public double Guess => guess;
    public Control Build(double width) => build(this, width);
    /// <summary>The person asked to see all of it. Kept here, because the controls come and go.</summary>
    public bool Open { get; set; }
    /// <summary>One to stop at when going through what needs attention.</summary>
    public bool Marked { get; init; }
}

/// <summary>
/// A long page of blocks below each other. Only those near the screen exist as controls, so a changeset with a thousand entries opens as fast as one with
/// two. The place is kept as the topmost block and how far into it, so nothing moves when a height above turns out different from its guess.
/// </summary>
public sealed class Sheet : Panel
{
    private readonly ScrollBar _bar = new() { Orientation = Orientation.Vertical, AllowAutoHide = false };
    private readonly Border _ring = new() { BorderThickness = new(2), BorderBrush = Ui.Accent, IsHitTestVisible = false, IsVisible = false };
    private readonly List<Block> _blocks = [];
    // NaN until measured.
    private readonly List<double> _heights = [];
    private readonly Dictionary<Block, Control> _live = [];
    private readonly List<(Control Control, double Y)> _places = [];
    private int _top;
    private double _into, _wide;
    private bool _syncing;

    public IReadOnlyList<Block> Blocks => _blocks;
    /// <summary>The blocks that exist as controls.</summary>
    public int Live => _live.Count;
    public int Top => _top;
    public IEnumerable<Control> Shown => _places.Select(p => p.Control);

    public Sheet()
    {
        (ClipToBounds, Focusable, Background) = (true, true, Ui.Surface);
        AutomationProperties.SetName(this, "Details");
        _ring.ZIndex = _bar.ZIndex = 1;
        Children.AddRange([_bar, _ring]);
        _bar.ValueChanged += (_, e) => { if (!_syncing) { ScrollTo(e.NewValue); } };
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (e.NavigationMethod == NavigationMethod.Pointer) { return; }
            if (e.Source is RecordRows rows) { rows.Reveal(); } else if (e.Source is Control c && c != this) { c.BringIntoView(); }
        });
        AddHandler(RequestBringIntoViewEvent, (_, e) =>
        {
            e.Handled = true;
            if (e.TargetObject is not Control { } target || target == this || target.TranslatePoint(e.TargetRect.Position, this) is not { } p) { return; }
            // Something higher than the screen shows from its top.
            var by = p.Y < 0 || e.TargetRect.Height > Bounds.Height ? p.Y - 8 : Math.Max(0, p.Y + e.TargetRect.Height + 8 - Bounds.Height);
            if (by != 0) { ScrollBy(by); }
        });
    }

    public void Set(IEnumerable<Block> blocks)
    {
        foreach (var control in _live.Values) { Remove(control); }
        _live.Clear();
        _blocks.Clear();
        _blocks.AddRange(blocks);
        _heights.Clear();
        _heights.AddRange(Enumerable.Repeat(double.NaN, _blocks.Count));
        (_top, _into) = (0, 0);
        InvalidateMeasure();
    }

    /// <summary>Puts blocks in the place of one.</summary>
    public void Replace(Block old, IReadOnlyList<Block> with)
    {
        var at = _blocks.IndexOf(old);
        if (at < 0) { return; }
        var focused = _live.TryGetValue(old, out var control) && control.IsKeyboardFocusWithin;
        Drop(old);
        _blocks.RemoveAt(at);
        _heights.RemoveAt(at);
        _blocks.InsertRange(at, with);
        _heights.InsertRange(at, Enumerable.Repeat(double.NaN, with.Count));
        if (_top > at) { _top += with.Count - 1; }
        InvalidateMeasure();
        // What had the focus is gone.
        if (focused) { Focus(NavigationMethod.Directional); }
    }

    /// <summary>Makes a block's controls again, because what it shows has changed.</summary>
    public void Renew(Block block)
    {
        if (_blocks.IndexOf(block) is not (>= 0 and var at)) { return; }
        var focused = _live.TryGetValue(block, out var control) && control.IsKeyboardFocusWithin;
        Drop(block);
        _heights[at] = double.NaN;
        InvalidateMeasure();
        if (!focused) { return; }
        UpdateLayout();
        (_live.TryGetValue(block, out var again) && Stops.In(again).FirstOrDefault() is { } stop ? stop : this).Focus(NavigationMethod.Directional);
    }

    private void Drop(Block block) { if (_live.Remove(block, out var control)) { Remove(control); } }

    private void Remove(Control control)
    {
        // A tip that is about to show would look for the window of a control that has none any more, and fail.
        foreach (var part in control.GetVisualDescendants().OfType<Control>().Prepend(control)) { if (ToolTip.GetTip(part) is not null) { ToolTip.SetTip(part, null); } }
        Children.Remove(control);
    }

    public void ScrollBy(double by) { _into += by; InvalidateMeasure(); }

    /// <summary>To a distance from the top, by the heights that are known and the guesses of the others.</summary>
    public void ScrollTo(double y)
    {
        (_top, _into) = (0, Math.Max(0, y));
        while (_top < _blocks.Count - 1 && _into >= Known(_top)) { _into -= Known(_top++); }
        InvalidateMeasure();
    }

    public void ScrollTo(Block block) { if (_blocks.IndexOf(block) is >= 0 and var at) { (_top, _into) = (at, 0); InvalidateMeasure(); } }

    /// <summary>Goes to the next marked block after the topmost one, and from the last to the first.</summary>
    public Block? NextMarked()
    {
        // At the end of the page the topmost block can't be the one that was gone to, so the last one gone to counts too.
        var from = _went is { } went && _blocks.IndexOf(went) is >= 0 and var w && _live.ContainsKey(went) ? Math.Max(w, _top) : _top - (_into < 1 ? 1 : 0);
        var next = _blocks.Skip(from + 1).FirstOrDefault(b => b.Marked) ?? _blocks.FirstOrDefault(b => b.Marked);
        if (next is null) { return null; }
        _went = next;
        ScrollTo(next);
        UpdateLayout();
        if (_live.TryGetValue(next, out var control)) { (Stops.In(control).FirstOrDefault() ?? this).Focus(NavigationMethod.Directional); }
        return next;
    }
    private Block? _went;

    private double Known(int at) => double.IsNaN(_heights[at]) ? _blocks[at].Guess : _heights[at];

    private double Measured(int at)
    {
        var block = _blocks[at];
        if (!_live.TryGetValue(block, out var control))
        {
            _live[block] = control = block.Build(_wide);
            Children.Add(control);
        }
        control.Measure(new Size(_wide, double.PositiveInfinity));
        return _heights[at] = control.DesiredSize.Height;
    }

    protected override Size MeasureOverride(Size size)
    {
        var width = double.IsFinite(size.Width) ? size.Width : 600;
        var view = double.IsFinite(size.Height) ? size.Height : 600;
        _bar.Measure(size);
        _ring.Measure(size);
        if (width != _wide)
        {
            _wide = width;
            // The layout may be another one at this width.
            var focused = _live.FirstOrDefault(l => l.Value.IsKeyboardFocusWithin).Key;
            foreach (var block in _live.Keys.Where(b => b != focused).ToList()) { Drop(block); }
            for (var i = 0; i < _heights.Count; i++) { _heights[i] = double.NaN; }
        }
        _places.Clear();
        if (_blocks.Count == 0) { return new(width, view); }

        _top = Math.Clamp(_top, 0, _blocks.Count - 1);
        Up();
        while (_top < _blocks.Count - 1 && _into >= Measured(_top)) { _into -= _heights[_top++]; }
        // No further than the end of the last block.
        var y = -_into;
        for (var i = _top; i < _blocks.Count && y < view; i++) { y += Measured(i); }
        if (y < view && (_top > 0 || _into > 0)) { _into -= view - y; Up(); }

        // Half a screen on both sides is ready, for the keyboard and for a smooth start.
        var (first, at) = (_top, -_into);
        while (first > 0 && at > -view / 2) { at -= Measured(--first); }
        var last = first;
        for (; last < _blocks.Count && at < view * 1.5; last++)
        {
            var height = Measured(last);
            _places.Add((_live[_blocks[last]], at));
            at += height;
        }
        if (_live.Count > last - first)
        {
            var near = _blocks.Skip(first).Take(last - first).ToHashSet();
            foreach (var (block, control) in _live.Where(l => !near.Contains(l.Key)).ToList())
            {
                // The focus must not disappear with what has it.
                if (control.IsKeyboardFocusWithin) { _places.Add((control, _blocks.IndexOf(block) < first ? -10_000 : view + 10_000)); } else { Drop(block); }
            }
        }
        return new(width, view);

        void Up()
        {
            while (_into < 0 && _top > 0) { _into += Measured(--_top); }
            _into = Math.Max(0, _into);
        }
    }

    protected override Size ArrangeOverride(Size size)
    {
        foreach (var (control, y) in _places) { control.Arrange(new Rect(0, Math.Round(y), size.Width, control.DesiredSize.Height)); }
        _ring.Arrange(new Rect(size));
        _bar.Arrange(new Rect(size.Width - 12, 0, 12, size.Height));
        var (all, above) = (0.0, _into);
        for (var i = 0; i < _blocks.Count; i++) { var h = Known(i); all += h; if (i < _top) { above += h; } }
        _syncing = true;
        (_bar.ViewportSize, _bar.LargeChange, _bar.SmallChange, _bar.Maximum, _bar.Value) = (size.Height, size.Height, 40, Math.Max(0, all - size.Height), above);
        _bar.IsVisible = all > size.Height + 1;
        _syncing = false;
        return size;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e) { base.OnPointerWheelChanged(e); if (e.Delta.Y != 0) { ScrollBy(-e.Delta.Y * 60); e.Handled = true; } }
    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); _ring.IsVisible = IsFocused && e.NavigationMethod != NavigationMethod.Pointer; }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); _ring.IsVisible = false; }
    protected override void OnPointerPressed(PointerPressedEventArgs e) { base.OnPointerPressed(e); if (!e.Handled) { Focus(NavigationMethod.Pointer); } }

    /// <summary>Up and Down go to the next thing that takes the focus when it is close by, and scroll otherwise, so that no text is skipped.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var end = e.Key is Key.Home or Key.End && e.KeyModifiers == Ui.Command;
        if (e.Handled || (e.KeyModifiers != KeyModifiers.None && !end)) { return; }
        switch (e.Key)
        {
            case Key.Down: Step(1); break;
            case Key.Up: if (!Step(-1)) { return; } break;
            case Key.PageDown: ScrollBy(Bounds.Height - 40); break;
            case Key.PageUp: ScrollBy(40 - Bounds.Height); break;
            case Key.Home: ScrollTo(0); break;
            case Key.End: ScrollTo(1e9); break;
            default: return;
        }
        e.Handled = true;
    }

    private const double Near = 60;

    /// <returns>Whether there was anywhere to go.</returns>
    private bool Step(int by)
    {
        // A key that is held down comes again before the last step has been laid out.
        UpdateLayout();
        var stops = _places.OrderBy(p => p.Y).SelectMany(p => Stops.In(p.Control)).Select(c => (Control: c, At: c.TranslatePoint(default, this) is { } p ? new Rect(p, c.Bounds.Size) : default)).ToList();
        var now = stops.FindIndex(s => s.Control.IsKeyboardFocusWithin);
        // The one that has the focus counts only while it is on the screen.
        if (now >= 0 && (stops[now].At.Bottom < 0 || stops[now].At.Y > Bounds.Height)) { now = -1; }
        var next = now >= 0 ? now + by : by > 0 ? stops.FindIndex(s => s.At.Y >= 0) : stops.FindLastIndex(s => s.At.Bottom <= Bounds.Height);
        if (next >= 0 && next < stops.Count && (by > 0 ? stops[next].At.Y < Bounds.Height + Near - 20 : stops[next].At.Bottom > 20 - Near))
        {
            if (stops[next].Control is RecordRows rows) { rows.Enter(by < 0); }
            stops[next].Control.Focus(NavigationMethod.Directional);
            return true;
        }
        if (by < 0 && _top == 0 && _into <= 0) { return false; }
        ScrollBy(by * Near);
        return true;
    }
}

/// <summary>The controls in a part of the window that take the keyboard's focus, from the top.</summary>
public static class Stops
{
    public static IEnumerable<Control> In(Control c)
    {
        if (!c.IsVisible) { yield break; }
        if (c is Tap { Focusable: true } or RecordRows) { yield return c; }
        else if (c is Panel p) { foreach (var x in p.Children) { foreach (var s in In(x)) { yield return s; } } }
        else if (c is Decorator { Child: { } d }) { foreach (var s in In(d)) { yield return s; } }
    }
}
