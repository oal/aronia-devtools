using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Aronia.Explorer;

/// <summary>The admin's colours, light and dark. The brushes change in place, so a theme switch rebuilds nothing.</summary>
public static class Ui
{
    private static readonly List<(SolidColorBrush Brush, Color Light, Color Dark)> All = [];
    public static readonly SolidColorBrush
        Ground = B("#f3f3f9", "#100e20"), Surface = B("#ffffff", "#17152b"), Raised = B("#f7f7fc", "#1b1931"), Sunken = B("#eaeaf4", "#231f3b"),
        Hover = B("#efeff7", "#201d37"), Line = B("#e1e1ee", "#2b2747"), LineStrong = B("#cfcfe1", "#3a3558"), Row = B("#f0f0f7", "#1f1c36"),
        Ink = B("#1b1838", "#eceaf8"), Ink2 = B("#4b4969", "#bab7d6"), Ink3 = B("#5c5a7b", "#9a97ba"),
        Accent = B("#4a40b4", "#aeb3f7"), OnAccent = B("#ffffff", "#17152b"), Soft = B("#ebebfa", "#24244f"), SoftInk = B("#33298b", "#ccd0f7"),
        Good = B("#17703f", "#6fd49a"), Warn = B("#8f5200", "#f0b765"), Bad = B("#b4232b", "#ff8c8c"), Teal = B("#0f6b66", "#6fcfc7"),
        BadSoft = B("#fcecea", "#3a1719"), GoodSoft = B("#e6f3ea", "#12301f"), Match = B("#fbe3a6", "#5a4312"), Bar = B("#d3d1f0", "#3a3676");

    public static readonly FontFamily Sans = new("avares://aronia-explorer/Assets#Figtree");
    public static readonly FontFamily Mono = new("avares://aronia-explorer/Assets#JetBrains Mono");
    public static bool Dark { get; private set; }
    public static event Action? Changed;

    private static SolidColorBrush B(string light, string dark)
    {
        var brush = new SolidColorBrush(Color.Parse(light));
        All.Add((brush, Color.Parse(light), Color.Parse(dark)));
        return brush;
    }

    public static void SetDark(bool dark)
    {
        Dark = dark;
        foreach (var (brush, l, d) in All) { brush.Color = dark ? d : l; }
        if (Application.Current is { } app) { app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light; }
        Changed?.Invoke();
    }

    public static IBrush Status(string status) => status switch { "published" => Good, "changed" => Warn, "scheduled" => Accent, _ => Ink3 };

    public static TextBlock Text(string? text, double size = 13, IBrush? ink = null, FontWeight weight = FontWeight.Normal, bool mono = false, bool wrap = false) => new()
    {
        Text = text, FontSize = size, Foreground = ink ?? Ink, FontWeight = weight, FontFamily = mono ? Mono : Sans,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static StackPanel Across(double gap, params Control[] items) => Stack(Orientation.Horizontal, gap, items);
    public static StackPanel Down(double gap, params Control[] items) => Stack(Orientation.Vertical, gap, items);
    private static StackPanel Stack(Orientation o, double gap, Control[] items) { var s = new StackPanel { Orientation = o, Spacing = gap }; s.Children.AddRange(items); return s; }

    public static T At<T>(this T c, int column = 0, int row = 0, int columnSpan = 1) where T : Control
    {
        Grid.SetColumn(c, column); Grid.SetRow(c, row); Grid.SetColumnSpan(c, columnSpan);
        return c;
    }

    public static Grid Cells(string columns, string rows, params Control[] items)
    {
        var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse(columns), RowDefinitions = RowDefinitions.Parse(rows) };
        g.Children.AddRange(items);
        return g;
    }

    public static Border Box(Control? child, IBrush? background = null, Thickness padding = default, Thickness border = default) =>
        new() { Child = child, Background = background, Padding = padding, BorderThickness = border, BorderBrush = Line };

    public static Control Dot(string status, double size = 7) => new Ellipse
    {
        Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
        Fill = status == "draft" ? null : Status(status), Stroke = Status(status), StrokeThickness = 1.4,
    };

    public static Control StatusText(string status, double size = 13) => Across(6, Dot(status), Text(status, size, Status(status)));

    public static TextBox Input(string hint, bool mono, double size = 13)
    {
        var box = new TextBox
        {
            PlaceholderText = hint, FontFamily = mono ? Mono : Sans, FontSize = size, Foreground = Ink, CaretBrush = Accent, MinHeight = 0,
            Padding = new(0, 4), BorderThickness = default, Background = Brushes.Transparent, VerticalContentAlignment = VerticalAlignment.Center, PlaceholderForeground = Ink3,
        };
        foreach (var key in (string[])["TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBackground"]) { box.Resources[key] = Brushes.Transparent; }
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        AutomationProperties.SetName(box, hint);
        return box;
    }

    // 16 by 16 outlines, 1.4 stroke.
    public const string Search = "M7,2.5 A4.5,4.5 0 1 1 6.99,2.5 M10.3,10.3 L13.5,13.5", Cross = "M4.5,4.5 L11.5,11.5 M11.5,4.5 L4.5,11.5", Right = "M6,3.5 L10.5,8 L6,12.5",
        Follow = "M5,11 L11,5 M6,5 L11,5 L11,10", Page = "M4,2.5 L9.5,2.5 L12,5 L12,13.5 L4,13.5 Z M9.5,2.5 L9.5,5 L12,5", Entry = "M3,4 L13,4 M3,8 L13,8 M3,12 L9,12",
        Asset = "M2.5,3.5 L13.5,3.5 L13.5,12.5 L2.5,12.5 Z M2.5,10.5 L6,7.5 L9,10 L11,8.5 L13.5,10.5", Branch = "M5,3 L5,13 M5,9 C5,6.5 11,8 11,4.5 M11,3 L11,4.5",
        Server = "M2.5,3 L13.5,3 L13.5,7 L2.5,7 Z M2.5,9 L13.5,9 L13.5,13 L2.5,13 Z M5,5 L5.5,5 M5,11 L5.5,11", Bolt = "M9,2 L4,9 L8,9 L7,14 L12,7 L8,7 Z",
        Schema = "M6,2.5 L10,2.5 L10,5.5 L6,5.5 Z M2.5,10.5 L6.5,10.5 L6.5,13.5 L2.5,13.5 Z M9.5,10.5 L13.5,10.5 L13.5,13.5 L9.5,13.5 Z M8,5.5 L8,8 M4.5,10.5 L4.5,8 L11.5,8 L11.5,10.5",
        Half = "M8,2.5 A5.5,5.5 0 1 1 7.99,2.5 M8,2.5 L8,13.5 M8,5.5 L12.8,5.5 M8,8 L13.5,8 M8,10.5 L12.8,10.5";

    public static Control Icon(string data, IBrush? ink = null, double size = 16) => new Viewbox
    {
        Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
        Child = new Canvas { Width = 16, Height = 16, Children = { new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(data), Stroke = ink ?? Ink3, StrokeThickness = 1.4, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round } } },
    };

    public static string TypeIcon(ContentType t) => t.Group switch { "page" => Page, "asset" => Asset, _ => Entry };

    public static SelectableTextBlock Json(ContentType type, int row, double size = 12)
    {
        var block = new SelectableTextBlock { FontFamily = Mono, FontSize = size, LineHeight = size * 1.55, Foreground = Ink2, TextWrapping = TextWrapping.NoWrap, SelectionBrush = Soft };
        var inlines = block.Inlines!;
        void Put(string s, IBrush b) => inlines.Add(new Run(s) { Foreground = b });
        void Pair(string pad, string key, string? value, IBrush ink, bool quote, bool comma = true)
        {
            Put(pad + "\"" + key + "\": ", Ink3);
            Put(value is null ? "null" : quote ? "\"" + value + "\"" : value, value is null ? Ink3 : ink);
            Put(comma ? ",\n" : "\n", Ink3);
        }
        Put("{\n", Ink3);
        Pair("  ", "id", type.Find("id")!.Text(row), Ink2, true);
        Pair("  ", "type", type.Key, Good, true);
        Pair("  ", "status", type.Status(row), Good, true);
        Put("  \"fields\": {\n", Ink3);
        var fields = type.Columns.Where(c => c.Key is not ("id" or "status" or "updatedAt" or "updatedBy")).ToList();
        foreach (var c in fields)
        {
            var end = c == fields[^1];
            if (c is RefColumn one)
            {
                Put($"    \"{c.Key}\": ", Ink3);
                if (one.Value(row) < 0) { Put("null", Ink3); }
                else { Put("{ \"$ref\": ", Ink3); Put("\"" + one.Target.Key + ":" + one.Target.Find("id")!.Text(one.Value(row)) + "\"", Accent); Put(" }", Ink3); }
                Put(end ? "\n" : ",\n", Ink3);
            }
            else if (c is RefsColumn many)
            {
                Put($"    \"{c.Key}\": [", Ink3);
                foreach (var v in many.Value(row)) { Put("\n      \"" + many.Target.Key + ":" + many.Target.Find("id")!.Text(v) + "\"" + (v == many.Value(row)[^1] ? "\n    " : ","), Accent); }
                Put(end ? "]\n" : "],\n", Ink3);
            }
            else { Pair("    ", c.Key, c is NumberColumn ? c.Number(row).ToString() : c.Text(row), c is NumberColumn ? Warn : Good, c is not NumberColumn, !end); }
        }
        Put("  },\n", Ink3);
        Pair("  ", "updatedAt", type.Find("updatedAt")!.Text(row), Good, true);
        Pair("  ", "updatedBy", type.Find("updatedBy")!.Text(row), Good, true, false);
        Put("}", Ink3);
        return block;
    }
}

/// <summary>A row or button that takes a click, Enter or Space.</summary>
public class Tap : Border
{
    private readonly Action _run;
    private bool _over;
    private bool _on;
    public Tap(Control child, Action run, string name, Thickness padding, double radius = 4)
    {
        _run = run;
        Child = child;
        Padding = padding;
        CornerRadius = new(radius);
        Focusable = true;
        BorderThickness = new(1);
        Cursor = new Cursor(StandardCursorType.Hand);
        AutomationProperties.SetName(this, name);
        AutomationProperties.SetControlTypeOverride(this, Avalonia.Automation.Peers.AutomationControlType.Button);
        Paint();
    }

    public bool On { get => _on; set { _on = value; Paint(); } }
    public IBrush OnBrush { get; init; } = Ui.Soft;
    private void Paint() => Background = _on ? OnBrush : _over ? Ui.Hover : Brushes.Transparent;
    protected override void OnPointerEntered(PointerEventArgs e) { base.OnPointerEntered(e); _over = true; Paint(); }
    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); _over = false; Paint(); }
    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); BorderBrush = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional ? Ui.Accent : null; }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); BorderBrush = null; }
    protected override void OnPointerPressed(PointerPressedEventArgs e) { base.OnPointerPressed(e); if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { e.Handled = true; _run(); } }
    protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.Key is Key.Enter or Key.Space) { e.Handled = true; _run(); } }
}
