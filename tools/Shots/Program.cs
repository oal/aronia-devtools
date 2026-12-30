using Avalonia.Input;
using Aronia.Explorer;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

var folder = args[0];
Directory.CreateDirectory(folder);
AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
foreach (var dark in (bool[])[false, true])
{
    Ui.SetDark(dark);
    var window = new MainWindow();
    window.Switch("A");
    window.Show();
    var a = (VariantA)window.Variant;
    a.SetFilter("status:changed words>1000 harbour sort:-words");
    Dispatcher.UIThread.RunJobs();
    a.Grid.Focus();
    a.Grid.Select(4, 3);
    Save("a");
    a.SetFilter(""); a.Page("JSON"); Save("a-json");
    window.Switch("B");
    var b = (VariantB)window.Variant;
    Save("b");
    b.Go("article status:changed kind:guide library sort:-words "); b.Drawer = true; b.Grid.Select(3); Save("b-peek");
    b.Drawer = false; b.Go("article author:mo"); Save("b-typing");
    window.Switch("C");
    Save("c");
    ((VariantC)window.Variant).Walk(); Save("c-walk");
    if (!dark) { Checks.Run(window); }
    window.Close();

    void Save(string name)
    {
        for (var i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        window.CaptureRenderedFrame()!.Save(Path.Combine(folder, $"{name}{(dark ? "-dark" : "")}.png"));
    }
}

static class Checks
{
    /// <summary>Drives the variants with pointer and key events and says what happened.</summary>
    public static void Run(MainWindow window)
    {
        var failed = 0;
        void Settle() { for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
        void Is(string what, bool ok) { Console.WriteLine($"{(ok ? "ok    " : "FAILED")} {what}"); if (!ok) { failed++; } }
        void Click(Visual on, double x, double y, int times = 1)
        {
            var p = on.TranslatePoint(new Point(x, y), window)!.Value;
            for (var i = 0; i < times; i++) { window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left); }
            Settle();
        }
        void Press(PhysicalKey k, RawInputModifiers m = RawInputModifiers.None) { window.KeyPressQwerty(k, m); Settle(); }

        window.Switch("A"); Settle();
        var a = (VariantA)window.Variant;
        Click(a.Grid, 100, 60);
        Is("A: a click selects the row under it", a.Grid.Selected == 1 && a.Grid.SelectedLane == 0);
        Press(PhysicalKey.ArrowDown); Press(PhysicalKey.ArrowRight);
        Is("A: arrows move the cell", a.Grid.Selected == 2 && a.Grid.SelectedLane == 1);
        Press(PhysicalKey.End, RawInputModifiers.Control);
        Is("A: Ctrl+End goes to the last row and scrolls", a.Grid.Selected == 99_999 && Math.Abs(a.Grid.ScrollY - a.Grid.MaxY) < 13);
        Click(a.Grid, 60, 10);
        Is("A: a click on a header sorts", a.Grid.SortedBy.Column?.Key == "heading" && string.CompareOrdinal(a.Grid.Type!.Title(a.Grid.EntryAt(0)), "How") < 0);
        Click(a.Grid, 60, 10); Is("A: a second click turns the order", a.Grid.SortedBy.Descending);
        Click(a.Grid, 60, 10); Is("A: a third removes it", a.Grid.SortedBy.Column is null);
        window.MouseMove(a.Grid.TranslatePoint(new(380, 10), window)!.Value); window.MouseDown(a.Grid.TranslatePoint(new(380, 10), window)!.Value, MouseButton.Left);
        window.MouseMove(a.Grid.TranslatePoint(new(300, 10), window)!.Value); window.MouseUp(a.Grid.TranslatePoint(new(300, 10), window)!.Value, MouseButton.Left); Settle();
        Click(a.Grid, 340, 60); Is("A: dragging an edge narrows the column", a.Grid.SelectedLane == 1);
        Press(PhysicalKey.ArrowRight); Press(PhysicalKey.ArrowRight); Press(PhysicalKey.Enter);
        Is("A: Enter on a reference opens its type at that entry", a.Grid.Type!.Key == "author" && a.Grid.SelectedEntry > 0);

        window.Switch("B"); Settle();
        var b = (VariantB)window.Variant;
        b.Go("article "); Settle();
        Click(b.Grid, 400, 33); Is("B: a click on a value under a header filters by it", b.Grid.Count is > 60_000 and < 70_000);
        b.Go("article status:changed author:\"Ines Moe\" words>=1000 -kind:news"); Settle();
        var t = b.Grid.Type!;
        Is("B: every row matches the query", b.Grid.Count > 0 && Enumerable.Range(0, b.Grid.Count).Select(b.Grid.EntryAt).All(r => t.Status(r) == "changed" && t.Find("author")!.Text(r) == "Ines Moe" && t.Find("words")!.Number(r) >= 1000 && t.Find("kind")!.Text(r) != "news"));
        b.Go("redi"); b.FocusQuery(); Settle(); Press(PhysicalKey.Tab); Is("B: Tab completes", b.Grid.Type!.Key == "redirect");
        b.Go("article no:hero"); Settle(); b.Grid.Focus(); Press(PhysicalKey.Space); Is("B: Space opens the drawer", b.Drawer);

        window.Switch("C"); Settle();
        var c = (VariantC)window.Variant;
        Click(c.Grid, 340 - 60, 48 * 3 + 10); Is("C: a click on an entry selects it", c.Grid.Selected == (int)((c.Grid.ScrollY + 48 * 3 + 10) / 48));
        Console.WriteLine(failed == 0 ? "All checks passed" : $"{failed} failed");
    }
}
