using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Aronia.DevTools;

/// <summary>The layer over the window for the palette, menus and shortcuts, one at a time. Escape or a click outside closes it.</summary>
public sealed class Overlays : Panel
{
    private Control? _card;
    private IInputElement? _before;
    public bool Open => _card is not null;

    /// <summary>Where the focus goes when what had it is gone.</summary>
    public Action? Fallback { get; set; }

    public Overlays()
    {
        IsVisible = false;
        Background = Brushes.Transparent;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
    }

    /// <param name="anchor">Shows the card under this control. Null puts it near the top of the window.</param>
    /// <param name="at">Where in the anchor, when it isn't its lower left corner.</param>
    public void Show(Control card, Control? focus = null, Control? anchor = null, Point? at = null)
    {
        if (!Open) { _before = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement(); }
        Children.Clear();
        _card = card;
        IsVisible = true;
        (card.HorizontalAlignment, card.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Top);
        card.Margin = new(16, 64, 16, 24);
        if (anchor is null && card is Border { MaxWidth: var most } && double.IsFinite(most)) { card.Width = Math.Max(240, Math.Min(most, ((Visual)Parent!).Bounds.Width - 32)); }
        // Before it is measured, since its texts have the window's font only when they are in it.
        Children.Add(card);
        if (anchor?.TranslatePoint(at ?? new Point(0, anchor.Bounds.Height + 2), (Visual)Parent!) is { } p)
        {
            card.Measure(Size.Infinity);
            var (w, h) = (Parent is Visual v ? v.Bounds.Width : 0, Parent is Visual u ? u.Bounds.Height : 0);
            (card.HorizontalAlignment, card.VerticalAlignment) = (HorizontalAlignment.Left, VerticalAlignment.Top);
            card.Margin = new(Math.Max(8, Math.Min(p.X, w - card.DesiredSize.Width - 8)), Math.Max(8, Math.Min(p.Y, h - card.DesiredSize.Height - 8)), 0, 8);
        }
        card.UpdateLayout();
        if (focus is not null) { focus.Focus(NavigationMethod.Tab); } else { Focusable = true; Focus(); }
    }

    public void Close(bool restore = true)
    {
        if (!Open) { return; }
        _card = null;
        Children.Clear();
        IsVisible = false;
        if (!restore) { return; }
        if (_before is Control { IsEffectivelyVisible: true } c && TopLevel.GetTopLevel(c) is not null) { c.Focus(); } else { Fallback?.Invoke(); }
    }

    public static Border Card(Control child, double width) => new()
    {
        Child = child, Background = Ui.Surface, BorderBrush = Ui.LineStrong, BorderThickness = new(1), CornerRadius = new(10), MaxWidth = width, MinWidth = 180,
        BoxShadow = BoxShadows.Parse("0 6 24 0 #30000000"), ClipToBounds = false,
    };

    protected override void OnPointerPressed(PointerPressedEventArgs e) { base.OnPointerPressed(e); if (e.Source == this) { e.Handled = true; Close(); } }
    protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.Key == Key.Escape) { e.Handled = true; Close(); } }
}

/// <summary>A choice in a <see cref="Chooser"/>.</summary>
/// <param name="Note">Shown at the right: a shortcut, a count or a state.</param>
/// <param name="Alarm">The note is about production.</param>
public sealed record Choice(string Text, string? Detail, string? Note, Action Run, string? Icon = null, bool Alarm = false);

/// <summary>A text box that filters a list. The focus stays in the box, and the arrow keys choose.</summary>
public sealed class Chooser : UserPanel
{
    /// <summary>How many are shown at once.</summary>
    public const int Most = 60;
    private readonly Func<string, IEnumerable<Choice>> _find;
    private readonly StackPanel _list = new() { Margin = new(6, 0, 6, 6) };
    private readonly ScrollViewer _scroll;
    private readonly string _none;
    private List<Choice> _shown = [];
    private int _at;
    public TextBox Box { get; }
    public IReadOnlyList<Choice> Shown => _shown;

    /// <param name="find">Gets what is typed and gives what fits.</param>
    public Chooser(string name, string hint, string none, Func<string, IEnumerable<Choice>> find)
    {
        (_find, _none) = (find, none);
        Box = Ui.Input(name, hint, mono: false, 15);
        Box.TextChanged += (_, _) => Fill();
        Box.AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _scroll = Ui.Scroll(_list, default);
        _scroll.MaxHeight = 420;
        Content = Ui.Cells("*", "Auto,*", Ui.Box(Ui.Cells("Auto,*", "Auto", Ui.Icon(Ui.Search, Ui.Accent).At(), Box.Margin(8).At(1)), padding: new(14, 8), border: new(0, 0, 0, 1)).Margin(0, 0, 0, 6).At(), _scroll.At(0, 1));
        Fill();
    }

    /// <summary>What fits is every choice that has all the typed words, those that start with the text first.</summary>
    public static IEnumerable<Choice> Matching(IEnumerable<Choice> all, string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return all.Where(c => words.All(w => c.Text.Contains(w, StringComparison.OrdinalIgnoreCase) || c.Detail?.Contains(w, StringComparison.OrdinalIgnoreCase) == true))
            .OrderByDescending(c => text.Length > 0 && c.Text.StartsWith(text.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <param name="keep">There is more to choose from, and what was marked stays so.</param>
    public void Fill(bool keep = false)
    {
        var marked = keep && _at > 0 && _at < _shown.Count ? _shown[_at] : null;
        _shown = [.. _find(Box.Text ?? "").Take(Most)];
        _at = 0;
        _list.Children.Clear();
        foreach (var c in _shown)
        {
            var name = Ui.Text(c.Text, 14);
            Control text = c.Detail is null ? name : Ui.Cells("Auto,*", "Auto", name.At(), Ui.Text(c.Detail, 12.5, Ui.Ink3).Margin(10).At(1));
            var note = Ui.Text(c.Note is null ? null : c.Note, 12, c.Alarm ? Ui.Bad : Ui.Ink3, c.Alarm ? FontWeight.SemiBold : FontWeight.Normal, mono: !c.Alarm);
            var row = Ui.Cells("Auto,*,Auto", "Auto", (c.Icon is null ? new Panel() : Ui.Icon(c.Icon, size: 15).Margin(0, 0, 9)).At(), text.At(1), note.Margin(12).At(2));
            _list.Children.Add(new Tap(row, c.Run, c.Text, new(8, 5)) { Quiet = true });
        }
        if (_shown.Count == 0) { _list.Children.Add(Ui.Text(_none, 13, Ui.Ink3, wrap: true).Margin(8, 6, 8, 8)); }
        Mark(marked is null ? 0 : Math.Max(0, _shown.FindIndex(c => c.Text == marked.Text)));
    }

    private void Mark(int at)
    {
        if (_shown.Count == 0) { return; }
        ((Tap)_list.Children[_at]).On = false;
        _at = Math.Clamp(at, 0, _shown.Count - 1);
        ((Tap)_list.Children[_at]).On = true;
        _list.Children[_at].BringIntoView();
        Avalonia.Automation.AutomationProperties.SetHelpText(Box, _shown[_at].Text);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        var step = e.Key switch { Key.Down => 1, Key.Up => -1, Key.PageDown => 10, Key.PageUp => -10, _ => 0 };
        if (step != 0) { e.Handled = true; Mark(_at + step); }
        else if (e.Key == Key.Enter && _shown.Count > 0) { e.Handled = true; _shown[_at].Run(); }
    }
}

/// <summary>A decorator with one child, for controls made of others. (UserControl needs a template.)</summary>
public class UserPanel : Decorator
{
    protected Control? Content { get => Child; set => Child = value; }
}

/// <summary>A small menu with the focus on its items.</summary>
public static class Menu
{
    public sealed record Item(string Text, Action Run, bool? On = null);

    public static void Show(Overlays overlays, Control anchor, string name, IEnumerable<Item> items, Point? at = null)
    {
        var list = new StackPanel { Margin = new(5) };
        foreach (var item in items)
        {
            var mark = item.On is null ? new Panel() : item.On == true ? Ui.Icon(Ui.Check, Ui.Accent, 14) : new Panel { Width = 14 };
            list.Children.Add(new Tap(Ui.Across(8, mark, Ui.Text(item.Text)), () => { overlays.Close(); item.Run(); }, item.On == true ? item.Text + ", chosen" : item.Text, new(8, 5)));
        }
        Arrows(list);
        var scroll = Ui.Scroll(list, default);
        scroll.MaxHeight = 420;
        overlays.Show(Overlays.Card(scroll, 420).Named(name), list.Children.Count > 0 ? list.Children[0] : null, anchor, at);
    }

    /// <summary>Up and Down move the focus between the children that take it.</summary>
    public static void Arrows(Panel list) => list.KeyDown += (_, e) =>
    {
        if (e.Key is not (Key.Up or Key.Down) || e.KeyModifiers != KeyModifiers.None) { return; }
        var stops = list.Children.Where(c => c.Focusable).ToList();
        if (stops.Count == 0) { return; }
        var now = stops.FindIndex(c => c.IsKeyboardFocusWithin);
        stops[((now + (e.Key == Key.Down ? 1 : -1)) + stops.Count) % stops.Count].Focus(NavigationMethod.Directional);
        e.Handled = true;
    };
}

/// <summary>A question over the window: what is asked, why, and the buttons that answer it.</summary>
public sealed class QuestionCard : UserPanel
{
    public string Heading { get; }
    public QuestionCard(string heading, string? text, params Control[] buttons)
    {
        Heading = heading;
        var stack = Ui.Down(8, Ui.Text(heading, 17, weight: FontWeight.SemiBold, wrap: true));
        if (!string.IsNullOrEmpty(text)) { stack.Children.Add(Ui.Selectable(text, 14, Ui.Ink2)); }
        if (buttons.Length > 0) { stack.Children.Add(Ui.Across(8, buttons).Margin(0, 8, 0, 0)); }
        stack.Margin = new(20, 18, 20, 18);
        Content = stack;
        this.Named(heading);
    }
}

/// <summary>A message in the middle of an empty area: what happened, what to do about it, and the buttons for that.</summary>
public sealed class Notice : UserPanel
{
    public string Heading { get; }
    public Notice(string heading, string? text, params Control[] buttons)
    {
        Heading = heading;
        var stack = Ui.Down(8, Ui.Text(heading, 18, weight: FontWeight.SemiBold, wrap: true));
        if (!string.IsNullOrEmpty(text)) { stack.Children.Add(Ui.Selectable(text, 14, Ui.Ink2)); }
        if (buttons.Length > 0) { stack.Children.Add(Ui.Across(8, buttons).Margin(0, 8)); }
        (stack.MaxWidth, stack.HorizontalAlignment, stack.VerticalAlignment, stack.Margin) = (460, HorizontalAlignment.Center, VerticalAlignment.Center, new(24, 0, 24, 60));
        Content = stack;
        this.Named(heading);
        Avalonia.Automation.AutomationProperties.SetLiveSetting(this, Avalonia.Automation.AutomationLiveSetting.Polite);
    }
}
