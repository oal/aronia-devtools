using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// The frame: which environment is open, the place that is shown, the sidebar's edge, the status line, commands and
/// their overlays. It opens environments, and shows what stands in the way when one can't be opened.
/// </summary>
public sealed class MainWindow : Window, IFrame
{
    public const string Product = "Aronia DevTools";
    private readonly IEnvironments _environments;
    private readonly Border _top = new() { Height = 3, Background = Brushes.Transparent }, _side = Ui.Box(null, Ui.Raised, border: new(0, 0, 1, 0)), _chip = new(), _state = new() { Background = Ui.Surface };
    private readonly Panel _body = new();
    private readonly TextBlock _who = Ui.Text("", 12, Ui.Ink3), _said = Ui.Text("", 12, Ui.Ink2), _traffic = Ui.Text("", 11.5, Ui.Ink3, mono: true);
    private readonly DispatcherTimer _quiet;
    private readonly List<Command> _commands;
    private CancellationTokenSource _opening = new();
    private EnvironmentRef? _environment;
    private IWorkspace? _workspace;

    public Settings Settings { get; }
    public Overlays Overlays { get; } = new();
    public IReadOnlyList<IPlace> Places { get; }
    public IPlace Place { get; private set; }
    public IWorkspace? Workspace => _workspace;

    /// <summary>What stands in the way of the place: connecting, signing in, or a failure. Null when an environment is open.</summary>
    public Control? State => _state.Child;
    public string Message => _said.Text ?? "";
    public ContentPlace Content_ => (ContentPlace)Places[0];

    public MainWindow(IEnvironments environments, Settings settings)
    {
        (_environments, Settings) = (environments, settings);
        Places = [new ContentPlace(this)];
        Place = Places[0];
        Title = Product;
        (Width, Height, MinWidth, MinHeight) = (settings.Width, settings.Height, 760, 480);
        (Background, WindowState) = (Ui.Surface, settings.Maximized ? WindowState.Maximized : WindowState.Normal);
        _quiet = new(TimeSpan.FromSeconds(4), DispatcherPriority.Background, (_, _) => { _quiet!.Stop(); _said.Text = ""; });
        _quiet.Stop();

        _commands =
        [
            new("Window", "Open an environment", "Ctrl+O", ChooseEnvironment),
            new("Window", "Try again", "F5, Ctrl+R", () => Open(_environment!), () => _environment is not null && _workspace is null && !_connecting),
            new("Window", "Run a command", "Ctrl+P", ShowPalette),
            new("Window", "Show or hide the sidebar", "Ctrl+B", () => { Settings.Sidebar = !Settings.Sidebar; Sidebar(); Settings.Touch(); }),
            new("Window", "Light or dark theme", "F6", () => Choose(Ui.Dark ? ThemeChoice.Light : ThemeChoice.Dark)),
            new("Window", "Theme: as the system", null, () => Choose(ThemeChoice.System)),
            new("Window", "Theme: light", null, () => Choose(ThemeChoice.Light)),
            new("Window", "Theme: dark", null, () => Choose(ThemeChoice.Dark)),
            new("Window", "Keyboard shortcuts", "F1, ?", ShowShortcuts),
        ];

        var bar = Ui.Box(Ui.Cells("Auto,Auto,*,Auto", "Auto", Ui.IconButton(Ui.Side, "Show or hide the sidebar", () => Run("Show or hide the sidebar"), "Ctrl+B").At(), _chip.Margin(6).At(1),
            Ui.Across(2,
                Ui.IconButton(Ui.Search, "Run a command", ShowPalette, "Ctrl+P"),
                Ui.IconButton(Ui.Half, "Light or dark theme", () => Run("Light or dark theme"), "F6"),
                Ui.IconButton(Ui.Question, "Keyboard shortcuts", ShowShortcuts, "F1")).At(3)), Ui.Raised, new(8, 3), new(0, 0, 0, 1));
        _side.Width = 216;
        _body.Children.AddRange([Place.View, _state]);
        var middle = Ui.Cells("Auto,*", "*", _side.At(), _body.At(1));
        _who.Margin = new(0, 0, 16, 0);
        AutomationProperties.SetLiveSetting(_said, AutomationLiveSetting.Polite);
        var status = Ui.Box(Ui.Cells("Auto,*,Auto", "Auto", _who.At(), _said.At(1), _traffic.At(2)), Ui.Raised, new(14, 3), new(0, 1, 0, 0));
        status.MinHeight = 24;
        Content = new Panel { Children = { Ui.Cells("*", "Auto,Auto,*,Auto", _top.At(), bar.At(0, 1), middle.At(0, 2), status.At(0, 3)), Overlays } };
        Overlays.Fallback = () => { if (_workspace is not null) { Place.Focus(); } else { Focus(); } };
        Sidebar();
        Chip();

        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        KeyDown += (_, e) => { if (e is { Handled: false, KeySymbol: "?", Source: not TextBox }) { e.Handled = true; ShowShortcuts(); } };
        SizeChanged += (_, _) => { if (IsVisible) { Settings.Pixels = Bounds.Width * Bounds.Height * RenderScaling * RenderScaling; } if (WindowState == WindowState.Normal && IsVisible) { (Settings.Width, Settings.Height) = (Bounds.Width, Bounds.Height); Settings.Touch(); } };
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized) { Settings.Maximized = WindowState == WindowState.Maximized; Settings.Touch(); } };
        Closed += (_, _) => { _opening.Cancel(); Place.Enter(null); _workspace?.Dispose(); Settings.Flush(); };
        Opened += async (_, _) => await StartAsync();
    }

    // Environments.

    private bool _connecting;
    private IReadOnlyList<EnvironmentRef> _known = [];

    private async Task StartAsync()
    {
        var mine = _opening;
        if (await ReadEnvironmentsAsync() is { } error) { if (mine == _opening) { Fail(error); } return; }
        if (mine != _opening) { return; }
        var last = _known.FirstOrDefault(e => e.Url.AbsoluteUri == Settings.Environment) ?? (_known.Count == 1 ? _known[0] : null);
        if (last is not null) { Open(last); } else { Offer(); }
    }

    private async Task<DevToolsException?> ReadEnvironmentsAsync()
    {
        try { _known = await Task.Run(() => _environments.ListAsync(CancellationToken.None)); return null; }
        catch (Exception e) { return e as DevToolsException ?? new(Failure.Unexpected, e.Message); }
    }

    /// <summary>With no environment open, the list is the page itself.</summary>
    private void Offer()
    {
        var list = EnvironmentList();
        _state.Child = Placed(Overlays.Card(list, 640).Named("Environments"));
        _state.IsVisible = true;
        Chip();
        list.Box.Focus();
        static Control Placed(Border card) { (card.VerticalAlignment, card.Margin, card.BoxShadow) = (VerticalAlignment.Top, new(24, 72, 24, 24), default); return card; }
    }

    private Chooser EnvironmentList() => new("Find an environment", "Find an environment, or type the address of a host",
        "No environment is known on this machine. Type the address of a host here, such as https://admin.example.com.", text =>
        {
            var known = Chooser.Matching(_known.Select(e => new Choice(e.Name, string.Join(", ", new[] { e.Url.Authority == e.Name ? null : e.Url.Authority, Project(e) }.Where(t => t is not null)),
                e.Url.AbsoluteUri == _workspace?.Environment.Url.AbsoluteUri ? "open" : e.SignedIn ? null : "not signed in", () => { Overlays.Close(false); Open(e); }, Ui.Server)), text);
            var typed = text.Contains("://") ? text.Trim() : "https://" + text.Trim();
            return text.Contains('.') && Uri.TryCreate(typed, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" && url.Host.Length > 0 && _known.All(e => e.Url != url)
                ? known.Append(new($"Open {url.Host}", "a host that isn't in the list", null, () => { Overlays.Close(false); Open(new(url.Host, url, null, false)); }, Ui.Server)) : known;
        });

    /// <summary>The project's folder, when the environment comes from its aronia.json.</summary>
    private static string? Project(EnvironmentRef e) => e.Project is null ? null : Path.GetFileName(Path.GetDirectoryName(e.Project)) is { Length: > 0 } folder ? folder : e.Project;

    public async void ChooseEnvironment()
    {
        if (_state.Child is Border { Child: Chooser offered }) { offered.Box.Focus(); return; }
        var list = EnvironmentList();
        Overlays.Show(Overlays.Card(list, 640).Named("Environments"), list.Box);
        // Another terminal may have signed in since.
        if (await ReadEnvironmentsAsync() is null && list.IsEffectivelyVisible) { list.Fill(); }
    }

    public async void Open(EnvironmentRef environment)
    {
        var (mine, ct) = Leave(environment);
        Wait($"Connecting to {environment.Name}", environment.Url.Authority == environment.Name ? null : environment.Url.Authority, mine);
        var opening = Task.Run(() => _environments.OpenAsync(environment, ct), CancellationToken.None);
        try
        {
            var workspace = await opening.WaitAsync(ct);
            if (mine != _opening) { workspace.Dispose(); return; }
            _connecting = false;
            _workspace = workspace;
            _environment = workspace.Environment;
            Settings.Environment = environment.Url.AbsoluteUri;
            Settings.Touch();
            (_state.Child, _state.IsVisible) = (null, false);
            Update();
            Place.Enter(workspace);
            if (!Overlays.Open) { Place.Focus(); }
        }
        catch (Exception e)
        {
            // A cancelled answer may still arrive, with connections of its own.
            if (!opening.IsCompleted) { _ = opening.ContinueWith(t => t.Result.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default); }
            if (mine == _opening) { Fail(e as DevToolsException ?? new(Failure.Unexpected, e.Message)); }
        }
    }

    /// <summary>Drops what is open and what is being asked, so that nothing of one environment shows under the name of another.</summary>
    private (CancellationTokenSource, CancellationToken) Leave(EnvironmentRef? environment)
    {
        _opening.Cancel();
        _opening = new();
        Place.Enter(null);
        _workspace?.Dispose();
        (_workspace, _environment) = (null, environment);
        Chip();
        Update();
        return (_opening, _opening.Token);
    }

    private void Wait(string heading, string? text, CancellationTokenSource mine)
    {
        _connecting = true;
        var cancel = Ui.Button("Cancel", () => { if (mine == _opening) { Leave(null); _connecting = false; Offer(); } });
        (_state.Child, _state.IsVisible) = (new Notice(heading, text, cancel), true);
        if (!Overlays.Open) { cancel.Focus(); }
    }

    private void Fail(DevToolsException e)
    {
        _connecting = false;
        var other = Ui.Button("Other environments", ChooseEnvironment);
        var name = _environment?.Name ?? "the environments";
        var text = e.Hint is null || e.Hint == e.Message ? e.Message : $"{e.Message}\n{e.Hint}";
        Tap Again(bool primary) => Ui.Button("Try again", () => { if (_environment is { } known) { Open(known); } else { _ = StartAsync(); } }, primary);
        Control[] buttons = e.Failure == Failure.NotSignedIn && _environment is not null ? [Ui.Button("Sign in", SignIn, true), other] : [Again(true), other];
        _state.Child = new Notice(e.Failure switch
        {
            Failure.NotSignedIn => $"You are not signed in to {name}",
            Failure.Unreachable => $"{name} can't be reached",
            Failure.Refused => $"{name} refused access",
            Failure.NotAronia => $"{name} isn't an Aronia host",
            _ => _environment is null ? "The environments can't be read" : $"{name} can't be opened",
        }, text, buttons);
        _state.IsVisible = true;
        if (!Overlays.Open) { buttons[0].Focus(); }
    }

    public async void SignIn()
    {
        if (_environment is not { } environment) { return; }
        var (mine, ct) = Leave(environment);
        Wait($"Signing in to {environment.Name}", "Finish signing in in your browser. This window goes on by itself when you are done.", mine);
        try
        {
            await Task.Run(() => _environments.SignInAsync(environment, ct), CancellationToken.None).WaitAsync(ct);
            if (mine == _opening) { Activate(); Open(environment with { SignedIn = true }); }
        }
        catch (Exception e) { if (mine == _opening) { Fail(e as DevToolsException ?? new(Failure.Unexpected, e.Message)); } }
    }

    public void SignedOut(DevToolsException error) { Leave(_environment); Fail(error); }

    // The frame's own parts.

    private bool Production => _workspace?.EnvironmentKind.Equals("production", StringComparison.OrdinalIgnoreCase) == true;

    private void Chip()
    {
        var name = _workspace?.Environment.Name ?? _environment?.Name;
        var kind = _workspace?.EnvironmentKind;
        var text = Ui.Across(8, Ui.Icon(Ui.Server, Production ? Ui.Bad : Ui.Ink2, 15), Ui.Text(name ?? "No environment", 13, weight: FontWeight.SemiBold));
        if (kind is not null && !kind.Equals(name, StringComparison.OrdinalIgnoreCase)) { text.Children.Add(Ui.Text(kind, 13, Production ? Ui.Bad : Ui.Ink3, Production ? FontWeight.SemiBold : FontWeight.Normal)); }
        else if (Production) { ((TextBlock)text.Children[1]).Foreground = Ui.Bad; }
        if (_environment is not null && _environment.Url.Authority != name) { text.Children.Add(Ui.Text(_environment.Url.Authority, 12, Ui.Ink3, mono: true)); }
        var tap = new Tap(text, ChooseEnvironment, $"Environment: {name ?? "none"}{(kind is null ? "" : ", " + kind)}", new(9, 3)) { Rest = Production ? Ui.BadSoft : Brushes.Transparent, Edge = Production ? Ui.Bad : null, Over = Production ? Ui.BadSoft : Ui.Hover };
        ToolTip.SetTip(tap, Ui.Keys("Open another environment (Ctrl+O)"));
        _chip.Child = tap;
        _top.Background = Production ? Ui.Bad : Brushes.Transparent;
        _top.Height = Production ? 3 : 0;
    }

    private void Sidebar()
    {
        _side.Child = Place.Side;
        _side.IsVisible = Settings.Sidebar && Place.Side is not null && _workspace is not null;
        Place.View.IsVisible = _workspace is not null;
    }

    public void Update()
    {
        Chip();
        Sidebar();
        var environment = _workspace is null ? _environment?.Name : _workspace.Environment.Name + (Production && _workspace.Environment.Name != "production" ? ", production" : "");
        Title = string.Join(" - ", new[] { Place.Subject, environment, Product }.Where(t => !string.IsNullOrEmpty(t)));
        _who.Text = _workspace is null ? "" : $"{_workspace.Actor}, Aronia {_workspace.HostVersion}";
        _traffic.Text = _workspace?.Traffic is { Requests: > 0 } t ? $"{t.Requests:N0} {(t.Requests == 1 ? "request" : "requests")}, the last took {t.LastMilliseconds:0} ms" : "";
    }

    public void Say(string message) { _said.Text = message; _quiet.Stop(); _quiet.Start(); }

    public async void Copy(string text, string what)
    {
        try { if (Clipboard is { } board) { await board.SetTextAsync(text); Say($"Copied {what}"); } }
        catch (Exception e) { Say($"The clipboard can't be used: {e.Message}"); }
    }

    public async void Browse(Uri page)
    {
        // The address comes from the host's content, so nothing but a web page may be started from it.
        if (page.Scheme is not ("http" or "https")) { Say("That address isn't a web page"); return; }
        try { if (!await Launcher.LaunchUriAsync(page)) { Say("No browser could be opened"); } } catch (Exception e) { Say(e.Message); }
    }

    // Themes.

    public void Choose(ThemeChoice theme) { Settings.Theme = theme; Settings.Touch(); FollowTheme(); }

    public void FollowTheme() => Ui.SetDark(Settings.Theme == ThemeChoice.Dark || (Settings.Theme == ThemeChoice.System && Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark));

    // Commands.

    public IEnumerable<Command> Commands => _commands.Concat(Place.Commands);

    public void Run(string title) => Run(Commands.First(c => c.Title == title));

    private void Run(Command command)
    {
        Overlays.Close();
        command.Run!();
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (Commands.FirstOrDefault(c => c.Matches(e) && c.CanRun) is not { } command) { return; }
        e.Handled = true;
        Run(command);
    }

    public void ShowPalette()
    {
        var all = Commands.Where(c => c.CanRun && c.Title != "Run a command").Select(c => new Choice(c.Title, null, c.Keys is null ? null : Ui.Keys(c.Keys.Split(", ")[0]), () => Run(c))).ToList();
        var list = new Chooser("Find a command", "Find a command", "No command has that name.", text => Chooser.Matching(all, text));
        Overlays.Show(Overlays.Card(list, 560).Named("Commands"), list.Box);
    }

    public void ShowShortcuts() => Overlays.Show(Shortcuts.Card(Commands, () => Overlays.Close()));
}
