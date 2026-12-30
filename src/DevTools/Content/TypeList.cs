using Avalonia.Controls;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>The types in the sidebar, as pages, entries and assets.</summary>
public sealed class TypeList : UserPanel
{
    private readonly StackPanel _list = new() { Margin = new(8, 8, 8, 16) };
    private readonly Dictionary<string, (Tap Row, TextBlock Name, TextBlock Count)> _rows = [];
    private readonly Action<TypeInfo> _open;
    private string? _on;

    public TypeList(Action<TypeInfo> open)
    {
        _open = open;
        Menu.Arrows(_list);
        Content = Ui.Scroll(_list, default);
    }

    public void Show(IReadOnlyList<TypeInfo> types)
    {
        _list.Children.Clear();
        _rows.Clear();
        _on = null;
        foreach (var (kind, label) in (ReadOnlySpan<(string, string)>)[("page", "Pages"), ("entry", "Entries"), ("asset", "Assets")])
        {
            var group = types.Where(t => kind == "entry" ? t.Kind is not ("page" or "asset") : t.Kind == kind).OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase).ToList();
            if (group.Count == 0) { continue; }
            _list.Children.Add(Ui.Text(label, 12, Ui.Ink3, FontWeight.SemiBold).Margin(7, _list.Children.Count > 0 ? 14 : 2, 0, 4));
            foreach (var t in group)
            {
                var (name, count) = (Ui.Text(t.Key, 13), Ui.Text(t.Count?.ToString("N0") ?? "", 11.5, Ui.Ink3, mono: true));
                var row = new Tap(Ui.Cells("Auto,*,Auto", "Auto", Ui.Icon(Ui.TypeIcon(t), size: 15).At(), name.Margin(8).At(1), count.At(2)), () => _open(t), t.Count is { } n ? $"{t.Key}, {n:N0} entries" : t.Key, new(6, 3));
                if (t.Label != t.Key || t.Description is not null) { ToolTip.SetTip(row, t.Description is null ? t.Label : $"{t.Label}\n{t.Description}"); ToolTip.SetPlacement(row, PlacementMode.Right); }
                _rows[t.Key] = (row, name, count);
                _list.Children.Add(row);
            }
        }
        if (types.Count == 0) { _list.Children.Add(Ui.Text("This host has no types.", 13, Ui.Ink3, wrap: true).Margin(7, 4)); }
    }

    public Tap? Row(string type) => _rows.TryGetValue(type, out var r) ? r.Row : null;
    public string? CountOf(string type) => _rows.TryGetValue(type, out var r) ? r.Count.Text : null;

    /// <summary>Many hosts can't say how many entries a type has, so an open table is counted, which is newer too.</summary>
    /// <param name="more">There are at least this many, and maybe more.</param>
    public void Count(string type, int count, bool more)
    {
        if (!_rows.TryGetValue(type, out var r)) { return; }
        r.Count.Text = $"{count:N0}{(more ? "+" : "")}";
        Avalonia.Automation.AutomationProperties.SetName(r.Row, $"{type}, {count:N0}{(more ? " or more" : "")} entries");
    }

    public void Mark(string? type)
    {
        if (type == _on) { return; }
        if (_on is not null && _rows.TryGetValue(_on, out var old)) { old.Row.On = false; old.Name.FontWeight = FontWeight.Normal; old.Name.Foreground = Ui.Ink; }
        _on = type;
        if (type is not null && _rows.TryGetValue(type, out var now)) { now.Row.On = true; now.Name.FontWeight = FontWeight.SemiBold; now.Name.Foreground = Ui.SoftInk; now.Row.BringIntoView(); }
    }
}
