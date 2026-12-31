using System.Diagnostics;
using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Aronia.DevTools.Checks;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure(() => new App()).UseSkia().UseHarfBuzz().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    private static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.StartNew(typeof(TestApp), AvaloniaTestIsolationLevel.PerAssembly);

    /// <summary>Without a screen, text boxes have the keys of Windows and Linux on macOS too. The real window has these.</summary>
    private static void UseKeysOfMac()
    {
        const KeyModifiers command = KeyModifiers.Meta;
        var keys = Application.Current!.PlatformSettings!.HotkeyConfiguration;
        (keys.CommandModifiers, keys.WholeWordTextActionModifiers) = (command, KeyModifiers.Alt);
        (keys.SelectAll, keys.Copy, keys.Cut, keys.Paste) = ([new(Key.A, command)], [new(Key.C, command)], [new(Key.X, command)], [new(Key.V, command)]);
        (keys.Undo, keys.Redo) = ([new(Key.Z, command)], [new(Key.Z, command | KeyModifiers.Shift)]);
    }

    /// <summary>Runs a check on the UI thread, with a window over made-up environments.</summary>
    public static Task Run(Func<Bed, Task> check, HeldPace? pace = null, Settings? settings = null, Uri? environment = null, (int, int)? size = null, IEnvironments? environments = null, bool uncounted = false, IProjects? projects = null) => Session.Dispatch(async () =>
    {
        if (OperatingSystem.IsMacOS()) { UseKeysOfMac(); }
        settings ??= Settings.Load(null);
        settings.Environment ??= (environment ?? DemoEnvironments.Local).AbsoluteUri;
        if (size is { } s) { (settings.Width, settings.Height) = s; }
        pace ??= new();
        var bed = new Bed(new MainWindow(environments ?? new DemoEnvironments(pace, 3000, uncounted), settings, projects ?? new DemoProjects(pace)), pace);
        bed.Window.FollowTheme();
        bed.Window.Show();
        try { await check(bed); } finally { bed.Window.Close(); await bed.Settle(); }
        return 0;
    }, TestContext.Current.CancellationToken);
}

/// <summary>Holds the answers a check names until the check lets them go. Everything else comes at once.</summary>
public class HeldPace : Pace
{
    private readonly List<(string What, string About, TaskCompletionSource Gate)> _held = [];
    private readonly Lock _lock = new();
    /// <summary>What is held: <c>entry</c>, or <c>entry:id</c> for one of them.</summary>
    public HashSet<string> Hold { get; } = [];
    public Dictionary<string, Exception> Throw { get; } = [];
    public List<string> Asked { get; } = [];
    /// <summary>Whether a table loads to the end by itself.</summary>
    public bool Loads { get; init; } = true;
    public List<DemoTable> Tables { get; } = [];

    public override async Task Wait(string what, string about, CancellationToken ct)
    {
        TaskCompletionSource? gate = null;
        lock (_lock)
        {
            Asked.Add($"{what}:{about}");
            if (Throw.TryGetValue(what, out var e) || Throw.TryGetValue($"{what}:{about}", out e)) { throw e; }
            if (Hold.Contains(what) || Hold.Contains($"{what}:{about}")) { _held.Add((what, about, gate = new(TaskCreationOptions.RunContinuationsAsynchronously))); }
        }
        // A host may answer although nobody waits any more, so a held answer ignores the cancellation.
        if (gate is not null) { await gate.Task; }
    }

    public int Count(string what) { lock (_lock) { return Asked.Count(a => a.StartsWith(what + ":", StringComparison.Ordinal)); } }
    public int Held { get { lock (_lock) { return _held.Count; } } }
    public void Release(string? about = null)
    {
        lock (_lock) { foreach (var h in _held.Where(h => about is null || h.About == about || h.What == about).ToList()) { _held.Remove(h); h.Gate.SetResult(); } }
    }

    public override Task Load(DemoTable table, bool slow, CancellationToken ct)
    {
        lock (_lock) { Tables.Add(table); }
        if (Loads) { table.Advance(table.Total, table.Total); }
        return Task.CompletedTask;
    }
}

/// <summary>A window under test, with what a person can do to it.</summary>
public sealed class Bed(MainWindow window, HeldPace pace)
{
    public MainWindow Window => window;
    public HeldPace Pace => pace;
    public ContentPlace Place => window.Content_;
    public GridSurface Grid => Place.Grid;
    public QueryLine Line => Place.Line;
    public Drawer Drawer => Place.Drawer;
    /// <summary>The list of records that is shown.</summary>
    public ListingPlace List => (ListingPlace)window.Place;
    public Sheet Sheet => List.Drawer.Pane!.Sheet;
    /// <summary>The key that commands have: Cmd on macOS.</summary>
    public static readonly RawInputModifiers Ctrl = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control, Shift = RawInputModifiers.Shift, Alt = RawInputModifiers.Alt;
    public string? Clipboard => window.Clipboard is { } c ? Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(c).GetAwaiter().GetResult() : null;

    public async Task Settle(int turns = 3)
    {
        for (var i = 0; i < turns; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); await Task.Delay(1); }
        Dispatcher.UIThread.RunJobs();
    }

    public async Task Until(Func<bool> true_, string what, int seconds = 10)
    {
        var watch = Stopwatch.StartNew();
        while (!true_())
        {
            if (watch.Elapsed.TotalSeconds > seconds) { Assert.Fail($"Waited {seconds} s for {what}. The line says '{Place.Summary}', the state is '{(window.State as Notice)?.Heading}'."); }
            await Settle(1);
            await Task.Delay(2);
        }
        await Settle();
    }

    public Task Ready() => Until(() => window.Workspace is not null && Place.Table is not null && !Place.Busy && Grid.Table is not null, "the first table");

    /// <summary>Waits for the answer to a large table's query, which comes from another thread.</summary>
    public Task Answered() => Until(() => !Place.Busy, "the answer");

    /// <summary>Goes to a list by its name in the top bar, or in the menu that the names fold into.</summary>
    public async Task Open(string listing)
    {
        if (Find(listing) is null) { await Click(Button("Places: ")); }
        await Click(Button(listing));
        await Until(() => window.Place is ListingPlace { Reading: false, Busy: false }, listing);
    }

    public OperationsPlace Ops => window.Operations;

    /// <summary>Goes to the operations.</summary>
    public async Task Operations()
    {
        await Ready();
        await Press(PhysicalKey.Digit0, Alt);
        await Until(() => window.Place == Ops && Ops.All.Count > 0, "the operations");
    }

    /// <summary>Opens an operation with this input, as a button elsewhere does.</summary>
    /// <param name="go">Whether one that only reads runs at once.</param>
    public async Task Form(string operation, string json, bool go = true)
    {
        if (go) { window.Run(new OperationCall(operation, json)); } else { Ops.Open(new OperationCall(operation, json), form: true); }
        await Until(() => Ops.Work?.Operation.Name == operation, operation);
    }

    public Task Check() => Press(PhysicalKey.Enter, Ctrl);

    public async Task Reviewed(string operation, string json)
    {
        await Form(operation, json);
        await Check();
        await Until(() => Ops.Review is not null, "the review");
    }

    /// <summary>Waits for the chosen record.</summary>
    public Task Record() => Until(() => List.Drawer is { Current.Id: not null, Pane.Detail: not null }, "the record");

    public async Task Go(string text) { Place.Go(text); await Until(() => Place.Table is not null && !Place.Busy, text); }

    /// <summary>Types with real key and text events, after what is in the line.</summary>
    public async Task Type(string text) { foreach (var c in text) { window.KeyTextInput(c.ToString()); } await Settle(); }
    public async Task Replace(string text) { await Press(PhysicalKey.L, Ctrl); await Press(PhysicalKey.A, Ctrl); await Type(text); }

    public async Task Press(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None, int times = 1)
    {
        for (var i = 0; i < times; i++) { window.KeyPressQwerty(key, modifiers); window.KeyReleaseQwerty(key, modifiers); }
        await Settle();
    }

    public async Task Click(Visual on, double x, double y, int times = 1, MouseButton button = MouseButton.Left, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        var p = on.TranslatePoint(new Point(x, y), window)!.Value;
        window.MouseMove(p, modifiers);
        for (var i = 0; i < times; i++) { window.MouseDown(p, button, modifiers); window.MouseUp(p, button, modifiers); }
        await Settle();
    }
    public async Task Hover(Control on) { window.MouseMove(on.TranslatePoint(new Point(on.Bounds.Width / 2, on.Bounds.Height / 2), window)!.Value); await Settle(); }
    /// <summary>Lets time pass, for what waits for a clock.</summary>
    public async Task Rest(int milliseconds) { for (var watch = Stopwatch.StartNew(); watch.ElapsedMilliseconds < milliseconds;) { await Settle(1); await Task.Delay(10); } }
    public Task Click(Control on) => Click(on, on.Bounds.Width / 2, on.Bounds.Height / 2);

    public async Task Drag(Visual on, Point from, Point to)
    {
        Point At(Point p) => on.TranslatePoint(p, window)!.Value;
        window.MouseMove(At(from));
        window.MouseDown(At(from), MouseButton.Left);
        for (var i = 1; i <= 8; i++) { window.MouseMove(At(from + (to - from) * (i / 8.0))); }
        window.MouseUp(At(to), MouseButton.Left);
        await Settle();
    }

    /// <summary>The visible button with this name.</summary>
    public Tap Button(string name) => Find(name) ?? throw new Xunit.Sdk.XunitException($"There is no button '{name}'. There are: {string.Join(", ", Taps.Select(Name))}");
    public Tap? Find(string name) => Taps.FirstOrDefault(t => Name(t) == name) ?? Taps.FirstOrDefault(t => Name(t)?.StartsWith(name, StringComparison.Ordinal) == true);
    private IEnumerable<Tap> Taps => window.GetVisualDescendants().OfType<Tap>().Where(t => t.IsEffectivelyVisible);
    private static string? Name(Control c) => Avalonia.Automation.AutomationProperties.GetName(c);
    public string Texts(Visual of) => string.Join('\n', of.GetVisualDescendants().Append(of).OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));

    public async Task Shot(string name, string folder = "shots")
    {
        await Settle(4);
        // The focus and what a pointer hovers over would differ from run to run.
        var path = Path.Combine(Root, "artifacts", folder);
        Directory.CreateDirectory(path);
        window.CaptureRenderedFrame()!.Save(Path.Combine(path, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    // From the source, because the build may be in a folder outside the repository.
    private static string Root { get; } = Repository();
    private static string Repository([System.Runtime.CompilerServices.CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));
}
