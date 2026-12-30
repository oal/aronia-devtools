using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Aronia.Explorer;

/// <summary>What the variants share: an entry's fields, its history and what refers to it.</summary>
public static class Panels
{
    public static Control Fields(ContentType type, int row, Action<ContentType, int> open, double label = 96, (ContentType, int)? followed = null)
    {
        var list = new StackPanel();
        var changes = Store.Changes(type, row);
        foreach (var c in type.Columns)
        {
            var name = Ui.Text(c.Key, 12, Ui.Ink3, mono: true);
            name.VerticalAlignment = VerticalAlignment.Top;
            name.Margin = new(0, 3, 0, 0);
            Control value = c switch
            {
                RefColumn one when one.Value(row) >= 0 => Link(one.Target, one.Value(row)),
                RefsColumn many when many.Value(row).Length > 0 => Ui.Down(0, [.. many.Value(row).Select(v => Link(many.Target, v))]),
                EnumColumn { Kind: Kind.Status } => Pad(Ui.StatusText(c.Text(row)!)),
                _ when c.Text(row) is null => Pad(Ui.Text("null", 12, Ui.Ink3, mono: true)),
                _ when changes.Find(x => x.Field == c.Key) is { } change => Pad(Changed(change)),
                _ => Pad(Ui.Text(c.Text(row), c.Kind is Kind.Text or Kind.Enum ? 13 : 12, mono: c.Kind is not (Kind.Text or Kind.Enum), wrap: true)),
            };
            list.Children.Add(Ui.Box(Ui.Cells($"{label},*", "Auto", name.At(), value.At(1)), padding: new(0, 4), border: new(0, 0, 0, 1)));
        }
        return list;

        static Control Pad(Control c) { c.Margin = new(0, 1); c.HorizontalAlignment = HorizontalAlignment.Left; return c; }
        Control Link(ContentType to, int id) => new Tap(Ui.Cells("*,Auto", "Auto", Ui.Text(to.Title(id), 13, Ui.Accent).At(), Ui.Icon(Ui.Follow, Ui.Accent, 13).At(1)), () => open(to, id), $"Open {to.Title(id)}", new(5, 1)) { Margin = new(-6, 0, 0, 0), On = followed == (to, id) };
        static Control Changed(Change change)
        {
            var old = Ui.Text(change.Published, 12, Ui.Bad, wrap: true);
            old.TextDecorations = TextDecorations.Strikethrough;
            return Ui.Down(2, Ui.Text(change.Draft, 13, Ui.Good, wrap: true), old);
        }
    }

    public static Control History(ContentType type, int row)
    {
        var list = new StackPanel();
        foreach (var v in Store.History(type, row))
        {
            list.Children.Add(Ui.Box(Ui.Cells("48,*,Auto", "Auto,Auto",
                Ui.Text(v.Number, 12, v.Number == "draft" ? Ui.Warn : Ui.Ink2, mono: true).At(), Ui.Text(v.What).At(1), Ui.Text(v.When, 11.5, Ui.Ink3, mono: true).At(2),
                Ui.Text(v.Who, 12, Ui.Ink3).At(1, 1)), padding: new(0, 6), border: new(0, 0, 0, 1)));
        }
        return list;
    }

    public static Control References(Store store, ContentType type, int row, Action<Incoming> openAll, Action<ContentType, int>? open, int sample = 5)
    {
        var list = new StackPanel { Spacing = 2 };
        var found = store.IncomingTo(type, row);
        if (found.Count == 0) { return Ui.Text("No entry refers to this one, so deleting it breaks no reference.", 13, Ui.Ink3, wrap: true); }
        foreach (var i in found)
        {
            list.Children.Add(new Tap(Ui.Cells("*,Auto,Auto", "Auto",
                Ui.Text($"{i.From.Key}.{i.Column.Key}", 12.5, Ui.Ink, FontWeight.Medium, mono: true).At(), Ui.Text(i.Rows.Length.ToString("N0"), 12, Ui.Ink2, mono: true).At(1), Pad(Ui.Icon(Ui.Right, size: 13)).At(2)),
                () => openAll(i), $"List {i.Rows.Length} entries", new(5, 4)) { Margin = new(-6, 0) });
            if (open is null) { continue; }
            foreach (var r in i.Rows.Take(sample)) { list.Children.Add(new Tap(Ui.Across(8, Ui.Dot(i.From.Status(r)), Ui.Text(i.From.Title(r), 13, Ui.Ink2)), () => open(i.From, r), i.From.Title(r), new(12, 3))); }
        }
        return list;
        static Control Pad(Control c) { c.Margin = new(6, 0, 0, 0); return c; }
    }

    public static ScrollViewer Scroll(Control child, Thickness padding, bool sideways = false) => new() { Content = Ui.Box(child, padding: padding), HorizontalScrollBarVisibility = sideways ? Avalonia.Controls.Primitives.ScrollBarVisibility.Auto : Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
}
