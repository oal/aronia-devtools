using Avalonia;
using Avalonia.Controls;

namespace Aronia.DevTools;

/// <summary>A list with a drawer below or beside it, and the edge between them to drag.</summary>
public sealed class DrawerDock : Grid
{
    private readonly IDrawerState _state;
    private readonly Border _box = Ui.Box(null, Ui.Surface);
    private readonly Splitter _across, _down;

    /// <summary>The parts have got their places and sizes.</summary>
    public event Action? Laid;

    /// <param name="touched">The person dragged the edge.</param>
    public DrawerDock(IDrawerState state, Control list, Control drawer, Action touched)
    {
        _state = state;
        _box.Child = drawer;
        _box.BorderBrush = Ui.LineStrong;
        _down = new(false, by => { state.Height = Math.Clamp(state.Height - by, 120, MostHeight); Lay(); touched(); });
        _across = new(true, by => { state.Width = Math.Clamp(state.Width - by, 280, MostWidth); Lay(); touched(); });
        Children.AddRange([list, _box, _down, _across]);
        // A window that was made smaller must not leave the list without room.
        SizeChanged += (_, _) => Lay();
        Lay();
    }

    private double MostHeight => Math.Max(120, Bounds.Height - 160);
    private double MostWidth => Math.Max(280, Bounds.Width - 260);

    public void Lay()
    {
        var (open, right) = (_state.Open, _state.Right);
        ColumnDefinitions = ColumnDefinitions.Parse("*,Auto");
        RowDefinitions = RowDefinitions.Parse("*,Auto");
        foreach (var part in (Control[])[_box, _down, _across]) { part.At(right ? 1 : 0, right ? 0 : 1); }
        (_box.Width, _box.Height) = right ? (Math.Min(_state.Width, MostWidth), double.NaN) : (double.NaN, Math.Min(_state.Height, MostHeight));
        _box.BorderThickness = right ? new(1, 0, 0, 0) : new(0, 1, 0, 0);
        (_box.IsVisible, _down.IsVisible, _across.IsVisible) = (open, open && !right, open && right);
        Laid?.Invoke();
    }
}
