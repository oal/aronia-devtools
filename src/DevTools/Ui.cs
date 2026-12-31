using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>The admin's colours, light and dark. The brushes change in place, so a theme switch rebuilds nothing.</summary>
public static class Ui
{
    private static readonly List<(SolidColorBrush Brush, Color Light, Color Dark)> All = [];
    public static readonly SolidColorBrush
        Ground = B("#f3f3f9", "#100e20"), Surface = B("#ffffff", "#17152b"), Raised = B("#f7f7fc", "#1b1931"), Sunken = B("#e4e4f0", "#2c2848"),
        Hover = B("#efeff7", "#201d37"), Line = B("#e1e1ee", "#2b2747"), LineStrong = B("#cfcfe1", "#3a3558"), Row = B("#f0f0f7", "#1f1c36"),
        Ink = B("#1b1838", "#eceaf8"), Ink2 = B("#4b4969", "#bab7d6"), Ink3 = B("#5c5a7b", "#9a97ba"), Thumb = B("#a5a3bf", "#5d587f"),
        Accent = B("#4a40b4", "#aeb3f7"), OnAccent = B("#ffffff", "#17152b"), Soft = B("#ebebfa", "#24244f"), SoftInk = B("#33298b", "#ccd0f7"),
        Good = B("#17703f", "#6fd49a"), Warn = B("#8f5200", "#f0b765"), Bad = B("#b4232b", "#ff8c8c"),
        BadSoft = B("#fcecea", "#3a1719"), WarnSoft = B("#fdf3e1", "#33260f"), GoodSoft = B("#dff3e7", "#143524"), Match = B("#fbe3a6", "#5a4312"), Bar = B("#d3d1f0", "#3a3676");

    public static readonly FontFamily Sans = new("avares://aronia-devtools/Assets#Figtree");
    public static readonly FontFamily Mono = new("avares://aronia-devtools/Assets#JetBrains Mono");
    public static readonly Cursor Hand = new(StandardCursorType.Hand);
    public static bool Dark { get; private set; }
    public static event Action? Changed;

    /// <summary>Ctrl, or Cmd on macOS.</summary>
    public static readonly KeyModifiers Command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
    public static string Keys(string shortcut) => OperatingSystem.IsMacOS() ? shortcut.Replace("Ctrl+Space", "Control+Space").Replace("Ctrl", "Cmd").Replace("Alt", "Option") : shortcut;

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
    /// <summary>The ink of a value. What leads somewhere looks like a link, unless its tone says more.</summary>
    public static IBrush Of(Tone tone, bool leads = false, bool first = false) => tone switch
    {
        Tone.Good => Good, Tone.Attention => Warn, Tone.Bad => Bad, _ when leads => Accent, Tone.Quiet => Ink3, _ => first ? Ink : Ink2,
    };

    /// <summary>A sign with a shape of its own for each tone, so that colour isn't the only difference. Null for the tones that say nothing.</summary>
    public static Control? Sign(Tone tone, double size = 14) => tone switch
    {
        Tone.Good => Icon(Check, Good, size), Tone.Attention => Icon(Warning, Warn, size), Tone.Bad => Icon(Stop, Bad, size), _ => null,
    };

    public static string Short(int n) => n < 1000 ? n.ToString() : n < 10_000 ? $"{Math.Floor(n / 100.0) / 10:0.0}k" : n < 1_000_000 ? $"{n / 1000}k" : $"{n / 1_000_000}M";

    public static TextBlock Text(string? text, double size = 13, IBrush? ink = null, FontWeight weight = FontWeight.Normal, bool mono = false, bool wrap = false) =>
        Shape(new TextBlock(), text, size, ink, weight, mono, wrap);

    /// <summary>Text that can be selected and copied.</summary>
    public static SelectableTextBlock Selectable(string? text, double size = 13, IBrush? ink = null, bool mono = false)
    {
        var block = Shape(new SelectableTextBlock { SelectionBrush = Bar }, text, size, ink, FontWeight.Normal, mono, true);
        KeyboardNavigation.SetIsTabStop(block, false);
        return block;
    }

    private static T Shape<T>(T t, string? text, double size, IBrush? ink, FontWeight weight, bool mono, bool wrap) where T : TextBlock
    {
        (t.Text, t.FontSize, t.Foreground, t.FontWeight, t.FontFamily) = (text, size, ink ?? Ink, weight, mono ? Mono : Sans);
        (t.TextTrimming, t.TextWrapping) = wrap ? (TextTrimming.None, TextWrapping.Wrap) : (TextTrimming.CharacterEllipsis, TextWrapping.NoWrap);
        t.VerticalAlignment = VerticalAlignment.Center;
        return t;
    }

    public static StackPanel Across(double gap, params Control[] items) => Stack(Orientation.Horizontal, gap, items);
    public static StackPanel Down(double gap, params Control[] items) => Stack(Orientation.Vertical, gap, items);
    private static StackPanel Stack(Orientation o, double gap, Control[] items) { var s = new StackPanel { Orientation = o, Spacing = gap }; s.Children.AddRange(items); return s; }

    public static T At<T>(this T c, int column = 0, int row = 0, int columnSpan = 1) where T : Control
    {
        Grid.SetColumn(c, column); Grid.SetRow(c, row); Grid.SetColumnSpan(c, columnSpan);
        return c;
    }

    public static T Margin<T>(this T c, double left, double top = 0, double right = 0, double bottom = 0) where T : Control { c.Margin = new(left, top, right, bottom); return c; }
    public static T Named<T>(this T c, string name) where T : Control { AutomationProperties.SetName(c, name); return c; }

    public static Grid Cells(string columns, string rows, params Control[] items)
    {
        var g = new Grid { ColumnDefinitions = ColumnDefinitions.Parse(columns), RowDefinitions = RowDefinitions.Parse(rows) };
        g.Children.AddRange(items);
        return g;
    }

    public static Border Box(Control? child, IBrush? background = null, Thickness padding = default, Thickness border = default) =>
        new() { Child = child, Background = background, Padding = padding, BorderThickness = border, BorderBrush = Line };

    public static ScrollViewer Scroll(Control child, Thickness padding) =>
        new() { Content = Box(child, padding: padding), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };

    public static Control Dot(string status, double size = 7) => new Ellipse
    {
        Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
        Fill = status == "draft" ? null : Status(status), Stroke = Status(status), StrokeThickness = 1.4,
    };

    public static Control StatusText(string status, double size = 13) => Across(6, Dot(status), Text(status, size, Status(status)));

    public static TextBox Input(string name, string hint, bool mono, double size = 13)
    {
        var box = new TextBox
        {
            PlaceholderText = hint, FontFamily = mono ? Mono : Sans, FontSize = size, Foreground = Ink, CaretBrush = Accent, SelectionBrush = Bar,
            Padding = new(0, 4), VerticalContentAlignment = VerticalAlignment.Center,
        };
        return box.Named(name);
    }

    // 16 by 16 outlines, 1.4 stroke.
    public const string Search = "M7,2.5 A4.5,4.5 0 1 1 6.99,2.5 M10.3,10.3 L13.5,13.5", Cross = "M4.5,4.5 L11.5,11.5 M11.5,4.5 L4.5,11.5", Right = "M6,3.5 L10.5,8 L6,12.5", Left = "M10,3.5 L5.5,8 L10,12.5",
        Follow = "M5,11 L11,5 M6,5 L11,5 L11,10", Page = "M4,2.5 L9.5,2.5 L12,5 L12,13.5 L4,13.5 Z M9.5,2.5 L9.5,5 L12,5", Entry = "M3,4 L13,4 M3,8 L13,8 M3,12 L9,12",
        Asset = "M2.5,3.5 L13.5,3.5 L13.5,12.5 L2.5,12.5 Z M2.5,10.5 L6,7.5 L9,10 L11,8.5 L13.5,10.5", Check = "M3.5,8.5 L6.5,11.5 L12.5,4.5",
        Server = "M2.5,3 L13.5,3 L13.5,7 L2.5,7 Z M2.5,9 L13.5,9 L13.5,13 L2.5,13 Z M5,5 L5.5,5 M5,11 L5.5,11", Refresh = "M13,8 A5,5 0 1 1 11.2,4.2 M11.4,1.8 L11.4,4.6 L8.6,4.6",
        Side = "M2.5,3 L13.5,3 L13.5,13 L2.5,13 Z M6,3 L6,13", Below = "M2.5,3 L13.5,3 L13.5,13 L2.5,13 Z M2.5,9 L13.5,9", Beside = "M2.5,3 L13.5,3 L13.5,13 L2.5,13 Z M9.5,3 L9.5,13",
        Upload = "M8,10.5 L8,3 M4.8,6 L8,2.8 L11.2,6 M3,10.5 L3,13.2 L13,13.2 L13,10.5",
        Columns = "M2.5,3 L13.5,3 L13.5,13 L2.5,13 Z M6.2,3 L6.2,13 M9.8,3 L9.8,13", Question = "M5.8,6 A2.2,2.2 0 1 1 8,8.4 L8,9.6 M8,12 L8,12.1",
        Warning = "M8,2.5 L14,13 L2,13 Z M8,6.5 L8,9.3 M8,11.1 L8,11.2", Stop = "M8,2 A6,6 0 1 1 7.99,2 M5.8,5.8 L10.2,10.2 M10.2,5.8 L5.8,10.2", Info = "M8,2 A6,6 0 1 1 7.99,2 M8,7.4 L8,11 M8,5 L8,5.1",
        Layers = "M8,2.5 L14,5.8 L8,9 L2,5.8 Z M2.6,8.6 L8,11.5 L13.4,8.6 M2.6,11 L8,13.9 L13.4,11",
        Half = "M8,2.5 A5.5,5.5 0 1 1 7.99,2.5 M8,2.5 L8,13.5 M8,5.5 L12.8,5.5 M8,8 L13.5,8 M8,10.5 L12.8,10.5";

    public static Control Icon(string data, IBrush? ink = null, double size = 16) => new Viewbox
    {
        Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
        Child = new Canvas { Width = 16, Height = 16, Children = { new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(data), Stroke = ink ?? Ink3, StrokeThickness = 1.4, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round } } },
    };

    public static string TypeIcon(TypeInfo? t) => t?.Kind switch { "page" => Page, "asset" => Asset, _ => Entry };

    /// <summary>A small button with an icon. Its name is also its tip.</summary>
    public static Tap IconButton(string icon, string name, Action run, string? shortcut = null)
    {
        var tap = new Tap(Icon(icon, Ink2, 15), run, name, new(5));
        ToolTip.SetTip(tap, shortcut is null ? name : $"{name} ({Keys(shortcut)})");
        return tap;
    }

    public static Tap Button(string label, Action run, bool primary = false) =>
        new(Text(label, 13, primary ? OnAccent : Ink, FontWeight.Medium), run, label, new(12, 5)) { Rest = primary ? Accent : Surface, Over = primary ? SoftInk : Hover, Edge = primary ? Accent : LineStrong };
}

/// <summary>A row or button that takes a click, Enter or Space.</summary>
public class Tap : Border
{
    private readonly Action _run;
    private bool _over, _ring;
    public Tap(Control child, Action run, string name, Thickness padding, double radius = 4)
    {
        _run = run;
        (Child, Padding, CornerRadius, Focusable, BorderThickness, Cursor) = (child, padding, new(radius), true, new(1), Ui.Hand);
        AutomationProperties.SetName(this, name);
        Paint();
    }

    public bool On { get; set { field = value; Paint(); } }
    public IBrush Rest { get; init { field = value; Paint(); } } = Brushes.Transparent;
    public IBrush Over { get; init; } = Ui.Hover;
    public IBrush? Edge { get; init { field = value; Paint(); } }
    /// <summary>For lists where the focus stays elsewhere, such as in a text box.</summary>
    public bool Quiet { init => Focusable = !value; }

    private void Paint()
    {
        Background = On ? Ui.Soft : _over ? Over : Rest;
        BorderBrush = _ring ? Ui.Accent : Edge;
        BoxShadow = _ring ? new BoxShadows(new BoxShadow { Spread = 1, Color = Ui.Accent.Color }) : default;
    }

    public void Run() => _run();
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
    protected override void OnPointerEntered(PointerEventArgs e) { base.OnPointerEntered(e); _over = true; Paint(); }
    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); _over = false; Paint(); }
    protected override void OnGotFocus(FocusChangedEventArgs e) { base.OnGotFocus(e); _ring = e.NavigationMethod != NavigationMethod.Pointer; Paint(); }
    protected override void OnLostFocus(FocusChangedEventArgs e) { base.OnLostFocus(e); _ring = false; Paint(); }
    protected override void OnPointerPressed(PointerPressedEventArgs e) { base.OnPointerPressed(e); if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { e.Handled = true; _run(); } }
    protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.Key is Key.Enter or Key.Space && e.KeyModifiers == KeyModifiers.None) { e.Handled = true; _run(); } }

    private sealed class Peer(Tap owner) : ControlAutomationPeer(owner), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
        public void Invoke() => owner.Run();
    }
}

/// <summary>The edge between two parts of the window, to drag.</summary>
public sealed class Splitter : Border
{
    private readonly bool _vertical;
    private readonly Action<double> _moved;
    private double? _last;

    /// <param name="moved">Gets how far the pointer moved since the last call.</param>
    public Splitter(bool vertical, Action<double> moved)
    {
        (_vertical, _moved, Background) = (vertical, moved, Brushes.Transparent);
        Cursor = new Cursor(vertical ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth);
        if (vertical) { (Width, HorizontalAlignment) = (6, HorizontalAlignment.Left); } else { (Height, VerticalAlignment) = (6, VerticalAlignment.Top); }
    }

    private double Place(PointerEventArgs e) { var p = e.GetPosition(TopLevel.GetTopLevel(this)); return _vertical ? p.X : p.Y; }
    protected override void OnPointerPressed(PointerPressedEventArgs e) { base.OnPointerPressed(e); _last = Place(e); e.Pointer.Capture(this); e.Handled = true; }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); _last = null; }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_last is not { } last) { return; }
        var now = Place(e);
        _last = now;
        _moved(now - last);
    }
}
