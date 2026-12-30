using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>All columns of a type, to show, hide and reorder them. Space toggles one, and Alt with Up or Down moves it.</summary>
public sealed class ColumnsCard : UserPanel
{
    private readonly GridSurface _grid;
    private readonly StackPanel _list = new();
    public Control? First => _list.Children.FirstOrDefault();

    public ColumnsCard(GridSurface grid)
    {
        _grid = grid;
        Menu.Arrows(_list);
        _list.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down)) { return; }
            var at = _list.Children.ToList().FindIndex(c => c.IsKeyboardFocusWithin);
            if (at < 0) { return; }
            e.Handled = true;
            var key = _grid.Setup[at].Key;
            _grid.MoveColumn(key, e.Key == Key.Down ? 1 : -1);
            Fill(key);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var scroll = Ui.Scroll(_list, new(6));
        scroll.MaxHeight = 460;
        Content = Ui.Cells("*", "Auto,*,Auto", Ui.Box(Ui.Cells("*,Auto", "Auto", Ui.Text("Columns", 13, weight: FontWeight.SemiBold).At(), Ui.Text(Ui.Keys("Alt+Up and Alt+Down move"), 12, Ui.Ink3).Margin(24).At(1)), padding: new(14, 8), border: new(0, 0, 0, 1)).At(),
            scroll.At(0, 1),
            Ui.Box(Ui.Across(8, Ui.Button("Hide empty ones", () => { HideEmpty(grid); Fill(); }), Ui.Button("Show all", () => { _grid.ShowOnly(_ => true); Fill(); }), Ui.Button("Reset", () => { _grid.ResetColumns(); Fill(); })), padding: new(10, 8), border: new(0, 1, 0, 0)).At(0, 2));
        Fill();
    }

    /// <summary>Hides every column without a value in the rows that are shown. One that is still being read stays.</summary>
    public static void HideEmpty(GridSurface grid)
    {
        if (grid.Table is not { } table) { return; }
        var full = new HashSet<string>();
        foreach (var c in table.Columns) { for (var v = 0; v < grid.Count; v++) { if (c.State(grid.EntryAt(v)) != Cell.Null && c.Text(grid.EntryAt(v)) != "") { full.Add(c.Key); break; } } }
        if (full.Count > 0) { grid.ShowOnly(k => full.Contains(k) && !grid.Setup.Any(s => s.Key == k && s.Hidden)); }
    }

    private void Fill(string? focus = null)
    {
        focus ??= _list.Children.ToList().FindIndex(c => c.IsKeyboardFocusWithin) is >= 0 and var at && at < _grid.Setup.Count ? _grid.Setup[at].Key : null;
        _list.Children.Clear();
        foreach (var c in _grid.Setup)
        {
            var key = c.Key;
            var box = Ui.Box(c.Hidden ? null : Ui.Icon(Ui.Check, Ui.OnAccent, 12), c.Hidden ? Ui.Surface : Ui.Accent, border: new(1));
            (box.Width, box.Height, box.CornerRadius, box.BorderBrush) = (16, 16, new(4), c.Hidden ? Ui.Ink3 : Ui.Accent);
            var row = new Tap(Ui.Across(9, box, Ui.Text(key, 12.5, c.Hidden ? Ui.Ink3 : Ui.Ink, mono: true)), () => { _grid.SetHidden(key, !_grid.Setup.First(s => s.Key == key).Hidden); Fill(key); }, key, new(8, 4));
            AutomationProperties.SetItemStatus(row, c.Hidden ? "hidden" : "shown");
            _list.Children.Add(row);
            if (key == focus) { row.Focus(NavigationMethod.Directional); }
        }
    }
}
