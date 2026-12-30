using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;

namespace Aronia.DevTools;

/// <summary>The places of the window, beside each other in the top bar. Where they have no room, one button with the place that is shown opens them as a menu.</summary>
public sealed class PlaceBar : Panel
{
    private readonly StackPanel _all = Ui.Across(2);
    private readonly TextBlock _name = Ui.Text("", 13, Ui.SoftInk, FontWeight.SemiBold);
    private readonly Tap _one;

    /// <summary>Whether they show as one button.</summary>
    public bool Folded { get; private set; }

    public PlaceBar(Action<Control> menu)
    {
        ClipToBounds = true;
        _one = new(Ui.Across(5, _name, Ui.Icon("M4,6 L8,10.5 L12,6", Ui.SoftInk, 12)), () => menu(_one!), "Places", new(9, 3)) { On = true };
    }

    /// <param name="places">Each place's name and what shows it. None at all when there is only one place.</param>
    public void Show(IReadOnlyList<(string Name, string? Keys, Action Run)> places, int on)
    {
        IsVisible = places.Count > 1;
        if (!IsVisible) { _all.Children.Clear(); _name.Text = ""; return; }
        if (_all.Children.Count != places.Count || !_all.Children.Select(AutomationProperties.GetName).SequenceEqual(places.Select(p => p.Name)))
        {
            _all.Children.Clear();
            foreach (var (name, keys, run) in places)
            {
                var tap = new Tap(Ui.Text(name, 13), run, name, new(9, 3));
                AutomationProperties.SetControlTypeOverride(tap, AutomationControlType.TabItem);
                if (keys is not null) { ToolTip.SetTip(tap, $"{name} ({Ui.Keys(keys)})"); }
                _all.Children.Add(tap);
            }
            _wide = double.NaN;
            InvalidateMeasure();
        }
        for (var i = 0; i < places.Count; i++)
        {
            var tap = (Tap)_all.Children[i];
            tap.On = i == on;
            var text = (TextBlock)tap.Child!;
            (text.Foreground, text.FontWeight) = i == on ? (Ui.SoftInk, FontWeight.SemiBold) : (Ui.Ink2, FontWeight.Normal);
            AutomationProperties.SetItemStatus(tap, i == on ? "selected" : "");
        }
        if (_name.Text == places[on].Name) { return; }
        _name.Text = places[on].Name;
        AutomationProperties.SetName(_one, $"Places: {places[on].Name}");
        _wide = double.NaN;
        InvalidateMeasure();
    }

    // How wide the names are beside each other. Only the part that is shown is a child, so that the keyboard and a screen reader meet each place once.
    private double _wide = double.NaN;

    private void Use(Control part)
    {
        if (Children.Contains(part)) { return; }
        Children.Clear();
        Children.Add(part);
    }

    protected override Size MeasureOverride(Size size)
    {
        if (double.IsNaN(_wide))
        {
            Use(_all);
            _all.Measure(Size.Infinity);
            _wide = _all.DesiredSize.Width;
        }
        Folded = _wide > size.Width;
        Control part = Folded ? _one : _all;
        Use(part);
        part.Measure(Size.Infinity);
        return new(Math.Min(size.Width, part.DesiredSize.Width), part.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        foreach (var part in Children) { part.Arrange(new Rect(0, 0, Math.Min(size.Width, part.DesiredSize.Width), size.Height)); }
        return size;
    }
}
