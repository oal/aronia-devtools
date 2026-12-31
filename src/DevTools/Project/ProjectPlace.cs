using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What the project's place needs of the window, beside what every place does.</summary>
public interface IProjectFrame : IFrame
{
    /// <summary>Lets the person choose a folder, and opens it.</summary>
    void ChooseProject();
    void OpenProject(string folder);
    /// <summary>Opens an environment and goes to its content.</summary>
    void GoTo(EnvironmentRef environment);
    /// <summary>Opens an environment and stays in the place that is shown.</summary>
    void Open(EnvironmentRef environment);
    /// <summary>Lets the person choose a plan, starting in a folder. Null when they don't.</summary>
    Task<string?> ChoosePlanAsync(string folder);
}

/// <summary>
/// A project on this machine: starting and stopping it, its log, the check of its setup, and what its plans do to the content. It works when no host answers. Opening a folder only
/// reads it. Whatever runs the project's code goes through <see cref="Allowed"/> first.
/// </summary>
public sealed class ProjectPlace : IPlace
{
    /// <summary>For how long something has gone on. Checks set another clock.</summary>
    public static TimeProvider Clock { get; set; } = TimeProvider.System;
    /// <summary>Without the font's joined letters, which pull "://" apart.</summary>
    private static readonly FontFeatureCollection Apart = FontFeatureCollection.Parse("calt=0,liga=0");
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(2), TooSlow = TimeSpan.FromSeconds(10);

    private readonly IProjectFrame _frame;
    private readonly IProjects _projects;
    private readonly LogView _log;
    private readonly SetupView _setup;
    private readonly PlanView _plans;
    private readonly Panel _view = new();
    private readonly Grid _open;
    private readonly ScrollViewer _headScroll;
    private readonly TextBlock _name = Ui.Text("", 17, weight: FontWeight.SemiBold), _tool = Ui.Text("", 12.5, Ui.Ink3), _state, _time = Ui.Text("", 13, Ui.Ink3);
    private readonly TextBlock _folder = Ui.Text("", 12, Ui.Ink3, mono: true), _error = Ui.Text("", 12.5, Ui.Bad, mono: true, wrap: true);
    private readonly SelectableTextBlock _detail = Ui.Selectable("", 13.5, Ui.Ink2);
    private readonly Decorator _sign = new();
    private readonly WrapPanel _buttons = new() { ItemSpacing = 8, LineSpacing = 6 }, _links = new() { ItemSpacing = 14, LineSpacing = 2 };
    private readonly Border _trouble;
    private readonly Tap _tabLog, _tabSetup, _tabContent, _errors;
    private readonly TextBlock _errorCount = Ui.Text("", 13, Ui.Bad);
    private readonly Decorator _tools = new(), _page = new();
    private readonly DispatcherTimer _clock;
    private readonly List<Command> _commands;

    private Project? _project;
    private IDevRun? _run;
    private DevState _was = new(DevPhase.NotStarted);
    private LogWatch? _watch;
    private Seen _seen = new();
    private CancellationTokenSource _reading = new();
    private DevToolsException? _problem;
    // After it failed, the log goes to the first error once that is known.
    private bool _stand;
    private string _made = "";
    private Tap? _choose;

    public string Title => "Project";
    public string Icon => Ui.Page;
    public Control View => _view;
    public bool NeedsEnvironment => false;
    public Control? Side => null;
    public bool CanGoBack => false;
    public string? Subject => _project is null ? Title : _project.Name;
    public IEnumerable<Command> Commands => _commands;

    public Project? Project => _project;
    public IDevRun? Dev => _run;
    public DevState State => _run?.State ?? new(DevPhase.NotStarted);
    /// <summary>Whether something of the project runs, started from here.</summary>
    public bool Busy => State.Phase is DevPhase.Starting or DevPhase.Running or DevPhase.Stopping;
    public LogView Log => _log;
    public SetupView Setup => _setup;
    public PlanView Plans => _plans;
    public string Heading => _state.Text ?? "";
    public string Detail => _detail.IsVisible ? _detail.Text ?? "" : "";
    public string Time => _time.Text ?? "";
    /// <summary>The first error of a start that waits for a file to be saved.</summary>
    public string? Trouble => _trouble.IsVisible ? _error.Text : null;
    public Control Head => _headScroll;

    /// <summary>The window closes when this has stopped.</summary>
    public bool Closing { get; set { field = value; _plans.Closing = value; Paint(); } }

    /// <summary>A project was opened, or read again.</summary>
    public event Action? Changed;
    /// <summary>The host of `aronia dev` has answered.</summary>
    public event Action? HostReady;

    public ProjectPlace(IProjectFrame frame, IProjects projects)
    {
        (_frame, _projects) = (frame, projects);
        void Choose(Control anchor, IEnumerable<Menu.Item> items) => Menu.Show(frame.Overlays, anchor, "Choose", items);
        _log = new(frame.Copy, frame.Say, Choose);
        _setup = new(projects, Check, frame.Copy, Choose);
        _plans = new(frame, projects, Allowed, () => (Host, State.HostReady || State.Phase == DevPhase.Elsewhere));
        _plans.Changed += () => { Fold(); Paint(); };

        _state = Ui.Text("", 15, weight: FontWeight.SemiBold, wrap: true);
        (_state.MaxLines, _state.TextTrimming, _error.MaxLines, _error.TextTrimming) = (4, TextTrimming.CharacterEllipsis, 3, TextTrimming.CharacterEllipsis);
        AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Polite);
        _folder.FontFeatures = _error.FontFeatures = Apart;
        _folder.TextTrimming = TextTrimming.LeadingCharacterEllipsis;
        Tap? other = null;
        other = new Tap(Ui.Icon("M4,6 L8,10.5 L12,6", Ui.Ink2, 13), () => Others(other!), "Other projects", new(5));
        ToolTip.SetTip(other, "Other projects");
        var title = Ui.Cells("Auto,Auto,*,Auto", "Auto", _name.At(), other.Margin(4, 0, 8).At(1), _folder.At(2), _tool.Margin(16).At(3));

        _errors = new(_errorCount, () => { if (_seen.Latest is { } line) { ShowLog(); _log.GoTo(line); } }, "Errors since the start", new(5, 1));
        _sign.VerticalAlignment = _time.VerticalAlignment = _errors.VerticalAlignment = VerticalAlignment.Top;
        (_sign.Margin, _time.Margin) = (new(0, 2, 8, 0), new(10, 2, 0, 0));
        var words = Ui.Down(5, Ui.Cells("Auto,Auto,Auto,*", "Auto", _state.At(), _time.At(1), _errors.Margin(8).At(2)), _detail, _links);
        // The heading may be a long sentence, and then the time goes to its end.
        ((Grid)words.Children[0]).ColumnDefinitions[0].MaxWidth = 560;
        var trouble = Ui.Down(5, _error, Ui.Text("It goes on when the error is fixed and the file is saved.", 13, Ui.Ink, wrap: true));
        var show = Ui.Button("Show it in the log", ShowError);
        show.VerticalAlignment = VerticalAlignment.Top;
        _trouble = new() { Child = Ui.Cells("Auto,*,Auto", "Auto", new Decorator { Child = Ui.Sign(Tone.Bad, 15), VerticalAlignment = VerticalAlignment.Top }.Margin(0, 2, 8).At(), trouble.At(1), show.Margin(12).At(2)), Background = Ui.BadSoft, CornerRadius = new(6), Padding = new(12, 9), IsVisible = false };
        _buttons.VerticalAlignment = VerticalAlignment.Top;
        _buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var head = Ui.Down(9, title, Ui.Cells("Auto,*,Auto", "Auto", _sign.At(), words.At(1), _buttons.Margin(16).At(2)), _trouble);
        _headScroll = Ui.Scroll(Ui.Box(head, Ui.Surface, new(16, 11, 16, 11)), default);

        _tabLog = Tab("Log", ShowLog);
        _tabSetup = Tab("Setup", ShowSetup);
        _tabContent = Tab("Content", ShowContent);
        var tabs = Ui.Box(Ui.Cells("Auto,*", "Auto", Ui.Across(2, _tabLog, _tabSetup, _tabContent).At(), _tools.Margin(14).At(1)), Ui.Raised, new(10, 4), new(0, 1, 0, 1));
        tabs.MinHeight = 38;
        _open = Ui.Cells("*", "Auto,Auto,*", _headScroll.At(), tabs.At(0, 1), _page.At(0, 2));
        // The log keeps at least half of a low window.
        _view.SizeChanged += (_, e) => { _headScroll.MaxHeight = Math.Max(120, e.NewSize.Height * .5); Fold(); };
        _view.PropertyChanged += (_, e) => { if (e.Property == Visual.IsVisibleProperty) { Paint(); _log.Refresh(); } };
        _clock = new(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Paint());
        _clock.Stop();

        bool Has() => _project is not null;
        bool Can() => _project is { Tool: not null, DevProblem: null, Dev: not null };
        bool OnLog() => Has() && _page.Child == _log;
        _commands =
        [
            new("Project", "Start the project", "Ctrl+Enter", Start, () => Can() && !Busy),
            new("Project", "Stop the project", "Ctrl+Shift+X", Stop, () => State.Phase is DevPhase.Starting or DevPhase.Running),
            new("Project", "Check the setup", null, () => Check(null), () => _project is { Tool: not null }),
            new("Project", "Open the project's environment", null, OpenHost, () => State.HostReady),
            new("Project", "Read the project's folder again", "F5, Ctrl+R", () => _ = AgainAsync(), Has),
            new("Project", "Show the log", "Ctrl+1", ShowLog, Has),
            new("Project", "Show the setup", "Ctrl+2", ShowSetup, Has),
            new("Project", "Show what can be done with the content", "Ctrl+3", ShowContent, Has),
            new("Project", "Apply the seed", null, () => { ShowContent(); _plans.ApplySeed(); }, () => _plans.Can(ProjectWork.ApplyPlan, true)),
            new("Project", "Apply another plan", null, () => { ShowContent(); _plans.ApplyOther(); }, () => _plans.Can(ProjectWork.ApplyPlan, false)),
            new("Project", "Write into the seed", null, () => { ShowContent(); _plans.WriteSeed(); }, () => _plans.Can(ProjectWork.WriteSeed, true)),
            new("Project", "Reset the content", null, () => { ShowContent(); _plans.Reset(); }, () => _plans.Can(ProjectWork.Reset, true)),
            new("Project", "Find in the log", "Ctrl+F", () => { ShowLog(); _log.FocusBox(); }, Has),
            new("Project", "The next match", "F3", () => _log.Next(false), OnLog),
            new("Project", "The match before", "Shift+F3", () => _log.Next(true), OnLog),
            new("Project", "The first error since the start", "F8", ShowError, () => Has() && _seen.First is not null),
            new("Project", "Select lines in the log", "Shift+Up, Shift+Down", null),
            new("Project", "Copy the selected lines", "Ctrl+C", null),
            new("Project", "Follow the end of the log", "End", null),
        ];
        ShowLog();
        Paint();
    }

    private static Tap Tab(string name, Action run)
    {
        var tap = new Tap(Ui.Text(name, 13), run, name, new(9, 3));
        AutomationProperties.SetControlTypeOverride(tap, AutomationControlType.TabItem);
        return tap;
    }

    // Only the work with the content has to do with the environment.
    public void Enter(IWorkspace? workspace) { _plans.Enter(workspace); Paint(); }
    public void Renew() { }
    public void Focus()
    {
        if (_project is null) { _view.UpdateLayout(); _choose?.Focus(NavigationMethod.Directional); }
        else if (_page.Child == _setup) { _setup.Enter(); }
        else if (_page.Child == _plans) { _plans.Enter(); }
        // What there is to do comes first, and the log once something runs.
        else if (!Busy && Stops.In(_buttons).FirstOrDefault() is { } first) { first.Focus(NavigationMethod.Directional); }
        else { _log.Page.Focus(NavigationMethod.Directional); }
    }

    private void ShowLog() => Turn(_log, _log.Tools, _tabLog);
    private void ShowSetup() => Turn(_setup, _setup.Tools, _tabSetup);
    public void ShowContent()
    {
        var inside = _page.IsKeyboardFocusWithin || TopLevel.GetTopLevel(_view)?.FocusManager?.GetFocusedElement() is null;
        Turn(_plans, new Decorator(), _tabContent);
        // What had the keyboard is gone from the page.
        if (inside) { _plans.Enter(); }
    }
    private void Turn(Control page, Control tools, Tap tab)
    {
        (_page.Child, _tools.Child) = (page, tools);
        foreach (var t in (Tap[])[_tabLog, _tabSetup, _tabContent])
        {
            t.On = t == tab;
            ((TextBlock)t.Child!).Foreground = t.On ? Ui.SoftInk : Ui.Ink2;
            AutomationProperties.SetItemStatus(t, t.On ? "selected" : "");
        }
        Fold();
        _page.UpdateLayout();
        _log.Refresh();
    }

    /// <summary>In a low window a review and an outcome need the room that says how the project runs.</summary>
    private void Fold() => _headScroll.IsVisible = _page.Child != _plans || _plans.Stage is not (PlanStage.Review or PlanStage.Outcome) || _view.Bounds.Height is 0 or >= 620;

    // The folder.

    /// <summary>Reads the project of a folder, and runs nothing.</summary>
    /// <returns>Why it can't be opened, or null.</returns>
    public async Task<DevToolsException?> OpenAsync(string folder)
    {
        _reading.Cancel();
        var mine = _reading = new();
        try
        {
            var project = await Task.Run(() => _projects.OpenAsync(folder, mine.Token), CancellationToken.None).WaitAsync(mine.Token);
            if (mine != _reading) { return null; }
            if ((_plans.Running || _plans.Sending) && project.Folder != _project!.Folder) { TellToWait(project); }
            else if (Busy && project.Folder != _project!.Folder) { AskToStop(project); } else { Set(project); }
            return null;
        }
        catch (Exception e) { return mine != _reading ? null : e as DevToolsException ?? new(Failure.Unexpected, e.Message); }
    }

    /// <summary>The last project can't be read, and nothing else is open.</summary>
    public void Say(DevToolsException problem) { if (_project is null) { _problem = problem; Paint(); } }

    private async Task AgainAsync()
    {
        if (_project is not { } project) { return; }
        _frame.Say(await OpenAsync(project.Folder) is { } problem ? problem.Message : $"Read {project.Name} again");
    }

    /// <summary>A real run isn't left for another project, because then nobody would see what came of it.</summary>
    private void TellToWait(Project next)
    {
        var close = Ui.Button("Close", () => _frame.Overlays.Close(), true);
        _frame.Overlays.Show(Overlays.Card(new QuestionCard($"{_project!.Name} isn't done", $"{_plans.Doing}. Wait until that has ended, or stop it, and then open {next.Name}.", close), 520).Named($"{_project.Name} isn't done"), close);
    }

    private void AskToStop(Project next)
    {
        var (now, cancel) = (_project!, Ui.Button("Cancel", () => _frame.Overlays.Close()));
        var stop = Ui.Button($"Stop {now.Name} and open {next.Name}", async () =>
        {
            _frame.Overlays.Close(false);
            _log.Page.Focus();
            await StopAsync();
            if (_project != now || Busy || Closing || _plans.Running || _plans.Sending) { return; }
            // What it left behind must be seen.
            if (State.Phase == DevPhase.Failed) { _frame.Say($"{now.Name} didn't stop cleanly, so {next.Name} wasn't opened"); return; }
            Set(next);
            Focus();
        }, true);
        _frame.Overlays.Show(Overlays.Card(new QuestionCard($"{now.Name} is running", $"This window runs one project at a time, so {now.Name} has to stop before {next.Name} is opened.", stop, cancel), 520).Named("Stop the project"), cancel);
    }

    private void Set(Project project)
    {
        var same = _project?.Folder == project.Folder;
        (_project, _problem) = (project, null);
        if (!same || _run is null || State.Phase == DevPhase.NotStarted)
        {
            _watch?.Dispose();
            _watch = null;
            if (_run is { } old) { _ = old.DisposeAsync(); }
            var run = _run = _projects.Dev(project);
            // On any thread.
            run.Changed += () => Dispatcher.UIThread.Post(() => { if (_run == run) { Step(); } });
            (_seen, _was, _stand) = (new(), run.State, false);
            _log.Show(run.Log);
        }
        if (same) { _setup.Renew(project); _plans.Renew(project); } else { _setup.Show(project); _plans.Show(project); ShowLog(); }
        _frame.Settings.Opened(project.Folder);
        Paint();
        _frame.Update();
        Changed?.Invoke();
    }

    private void Others(Control anchor) => Menu.Show(_frame.Overlays, anchor, "Projects",
        _frame.Settings.Projects.Select(f => new Menu.Item(f, () => _frame.OpenProject(f), f == _project?.Folder)).Append(new("Open a project folder", _frame.ChooseProject)));

    // Running its code.

    /// <summary>Does something that runs the project's code, once the person has said that this folder's code may run.</summary>
    private void Allowed(Action run)
    {
        if (_project is not { Tool: { } tool } project) { return; }
        if (_frame.Settings.Trusted.Contains(project.Folder)) { Go(); return; }
        var cancel = Ui.Button("Cancel", () => _frame.Overlays.Close());
        var yes = Ui.Button("Run it", () =>
        {
            _frame.Overlays.Close();
            if (_project?.Folder != project.Folder) { return; }
            _frame.Settings.Trust(project.Folder);
            Go();
        }, true);
        var question = new QuestionCard("Run this project's code?",
            $"This starts the project's own CLI and the programs that the project names.\n\nFolder: {project.Folder}\nCLI: {Named(tool)}\n\nA folder from someone else can do anything on this computer that you can do. Your answer is kept for this folder.", yes, cancel);
        _frame.Overlays.Show(Overlays.Card(question, 560).Named("Run this project's code?"), cancel);

        void Go()
        {
            try { _projects.Trust(project); run(); }
            catch (DevToolsException e) { _frame.Say(e.Message); }
        }
    }

    private static string Named(ProjectTool tool) => tool.Version is null ? tool.Command : $"{tool.Command} {tool.Version}";

    private void Start() => Allowed(async () =>
    {
        if (_run is not { } run || Busy) { return; }
        _watch?.Dispose();
        // It may have failed before the first change of its state is heard of here.
        (_seen, _stand, _was) = (new(), false, new(DevPhase.Starting));
        LogWatch? watch = null;
        watch = _watch = new(run.Log, seen => Dispatcher.UIThread.Post(() => { if (_watch == watch) { Saw(seen); } }));
        ShowLog();
        _log.Page.Follow();
        try { await run.StartAsync(); } catch (Exception e) { _frame.Say($"The project can't be started: {e.Message}"); }
    });

    private async void Stop()
    {
        // The host does the work that is on its way.
        if (_plans.Holds) { _frame.Say(Held); return; }
        await StopAsync();
    }
    private string Held => $"The project can't be stopped now. {_plans.Doing}.";

    public async Task StopAsync()
    {
        if (_run is not { } run) { return; }
        try { await run.StopAsync(); } catch (Exception e) { _frame.Say($"The project can't be stopped: {e.Message}"); }
    }

    /// <summary>Ends it without the rest of its cleanup. Only when it was asked to stop before.</summary>
    public async Task AbandonAsync()
    {
        if (_run is not { State.Phase: DevPhase.Stopping } run) { return; }
        try { await run.AbandonAsync(); } catch (Exception e) { _frame.Say($"The project can't be ended: {e.Message}"); }
    }

    private void Check(EnvironmentRef? environment) => Allowed(() => { ShowSetup(); _ = _setup.CheckAsync(environment); });

    /// <summary>The environment that `aronia dev` serves.</summary>
    private EnvironmentRef? Host => _project is { Dev.Address: { } address } ? _project.Environments.FirstOrDefault(e => e.Url == address) ?? new("local", address, null, false) : null;
    private void OpenHost() { if (Host is { } host) { _frame.GoTo(host); } }

    // What happens to it.

    private void Step()
    {
        var (before, now) = (_was, State);
        _was = now;
        if (now.Phase != before.Phase && now.Phase is DevPhase.Stopped or DevPhase.Failed or DevPhase.Elsewhere)
        {
            // What a stop leaves behind is said last, and not first.
            _stand = now.Phase == DevPhase.Failed && before.Phase != DevPhase.Stopping;
            _watch?.End();
        }
        if (now.Phase != before.Phase && !_view.IsEffectivelyVisible && _project is { } project)
        {
            if (now.Phase == DevPhase.Failed) { _frame.Say($"{project.Name} stopped: {now.Problem?.Message}"); } else if (now.Phase == DevPhase.Running) { _frame.Say($"{project.Name} is running"); }
        }
        Paint();
        _log.Refresh();
        if (now.HostReady && !before.HostReady) { HostReady?.Invoke(); }
    }

    private void Saw(Seen seen)
    {
        _seen = seen;
        if (_stand && seen.Final) { _stand = false; if (seen.First is { } line) { ShowLog(); _log.GoTo(line); } }
        Paint();
    }

    private void ShowError() { if (_seen.First is { } line) { ShowLog(); _log.GoTo(line); _log.Page.Focus(); } }

    // How it looks.

    private sealed record Look(Control? Sign, string Heading, string? Time, string? Detail, params (string Label, Action Run)[] Buttons);

    private void Paint()
    {
        var phase = State.Phase;
        // The time goes by only where somebody sees it.
        _clock.IsEnabled = _view.IsVisible && Busy;
        _plans.Paint();
        if (_project is not { } project) { PaintNone(); return; }
        if (!_view.IsVisible) { return; }
        if (!_view.Children.Contains(_open)) { _view.Children.Clear(); _view.Children.Add(_open); }
        (_name.Text, _folder.Text) = (project.Name, project.Folder);
        ToolTip.SetTip(_folder, project.Folder);
        _tool.Text = project.Tool is { } tool ? Named(tool) : "No CLI";
        ToolTip.SetTip(_tool, project.Tool?.Source switch { ToolSource.DotnetTool => "The project's own .NET tool", ToolSource.NpmPackage => "The project's own npm package", ToolSource.Path => "The aronia on this computer's path", _ => null });

        var look = LookOf(project);
        if (_plans.Holds && Busy) { look = look with { Detail = Held, Buttons = [.. look.Buttons.Where(b => b.Label != "Stop")] }; }
        _sign.Child = look.Sign;
        (_sign.IsVisible, _state.Text, _time.Text) = (look.Sign is not null, look.Heading, look.Time ?? "");
        (_detail.Text, _detail.IsVisible) = (look.Detail, !string.IsNullOrEmpty(look.Detail));
        var trouble = phase == DevPhase.Starting && !State.HostReady ? _seen.First : null;
        (_trouble.IsVisible, _error.Text) = (trouble is not null, trouble?.Text.Trim() ?? "");
        ToolTip.SetTip(_error, trouble?.Text);
        _errors.IsVisible = phase == DevPhase.Running && _seen.Errors > 0;
        _errorCount.Text = $"{(_seen.Missed ? "At least " : "")}{_seen.Errors:N0} {(_seen.Errors == 1 ? "error" : "errors")} since the start";
        AutomationProperties.SetName(_errors, $"{_errorCount.Text}, go to the latest");

        // A button that stays is left alone, since it may have the focus.
        var made = $"{phase == DevPhase.Running} {project.Folder} {string.Join('|', look.Buttons.Select(b => b.Label))}";
        if (made == _made) { return; }
        _made = made;
        var focused = _buttons.IsKeyboardFocusWithin || _links.IsKeyboardFocusWithin;
        _buttons.Children.Clear();
        for (var i = 0; i < look.Buttons.Length; i++) { _buttons.Children.Add(Ui.Button(look.Buttons[i].Label, look.Buttons[i].Run, i == 0 && look.Buttons[i].Label is not ("Stop" or "Stop at once"))); }
        // Beside the words there is room for these, and never so much that the words have none.
        _buttons.MaxWidth = 380;
        _links.Children.Clear();
        if (phase == DevPhase.Running && project.Dev is { } dev)
        {
            _links.Children.Add(Address("Host", dev.Address));
            if (dev.WebAddress is { } site) { _links.Children.Add(Address("Site", site)); }
        }
        _links.IsVisible = _links.Children.Count > 0;
        // The next button in the same place would get what was meant for this one.
        if (focused) { _log.Page.Focus(NavigationMethod.Directional); }
    }

    /// <summary>An address from aronia.json. Only one of a web page can be opened.</summary>
    private Control Address(string name, Uri url)
    {
        var label = Ui.Text(name, 12.5, Ui.Ink3);
        var text = Ui.Text(url.AbsoluteUri, 12.5, IsPage(url) ? Ui.Accent : Ui.Ink2, mono: true);
        text.FontFeatures = Apart;
        if (!IsPage(url)) { return Ui.Across(6, label, text); }
        var tap = new Tap(text, () => _frame.Browse(url), $"{name}: {url.AbsoluteUri}", new(4, 1));
        ToolTip.SetTip(tap, "Open it in your browser");
        return Ui.Across(2, label, tap);
    }

    private static bool IsPage(Uri url) => url.Scheme is "http" or "https";

    private void PaintNone()
    {
        if (!_view.IsVisible && _view.Children.Count > 0) { return; }
        var recent = _frame.Settings.Projects.Where(f => f.Length > 0).ToList();
        var made = $"{_problem?.Message}\n{string.Join('\n', recent)}";
        if (made == _made && _view.Children.Count > 0) { return; }
        _made = made;
        _choose = Ui.Button("Open a project folder", _frame.ChooseProject, true);
        var list = Ui.Down(1, [.. recent.Select(f => new Tap(Ui.Text(f, 12.5, Ui.Accent, mono: true), () => _frame.OpenProject(f), $"Open {f}", new(6, 3)))]);
        var stack = Ui.Down(8, Ui.Text("No project is open", 18, weight: FontWeight.SemiBold, wrap: true),
            Ui.Selectable("A project is a folder with an aronia.json. Here you can start and stop it, read its log, check its setup and apply its plans. Opening a folder only reads it.", 14, Ui.Ink2));
        if (_problem is { } problem) { stack.Children.Add(Ui.Selectable($"The last project can't be opened. {problem.Message}", 14, Ui.Warn)); }
        stack.Children.Add(Ui.Across(8, _choose).Margin(0, 8));
        if (recent.Count > 0) { stack.Children.Add(Ui.Text("Opened before", 12.5, Ui.Ink3)); stack.Children.Add(list); }
        (stack.MaxWidth, stack.HorizontalAlignment, stack.VerticalAlignment) = (520, HorizontalAlignment.Center, VerticalAlignment.Center);
        _view.Children.Clear();
        _view.Children.Add(Ui.Scroll(stack, new(24)));
    }

    private Look LookOf(Project project)
    {
        var (state, now) = (State, Clock.GetUtcNow());
        var since = state.Since is { } s ? now - s : TimeSpan.Zero;
        (string, Action) check = ("Check the setup", () => Check(null)), open = ("Open the environment", OpenHost), stop = ("Stop", Stop);
        if (state.Phase == DevPhase.NotStarted)
        {
            if (project.ToolProblem is { } missing)
            {
                var how = missing.Hint;
                var command = how is not null && (how.StartsWith("dotnet ", StringComparison.Ordinal) || how.StartsWith("npm ", StringComparison.Ordinal));
                return new(Ui.Sign(Tone.Attention, 16), missing.Message, null, $"{(missing.Failure == Failure.NotFound ? "It is looked for as the project's .NET tool, then as its npm package, and then on the path.\n" : "")}{how}".Trim(),
                    command ? [($"Copy the command that {(missing.Failure == Failure.NotFound ? "installs" : "updates")} it", () => _frame.Copy(how!, "the command")), ("Look again", () => _ = AgainAsync())] : [("Look again", () => _ = AgainAsync())]);
            }
            if (project.DevProblem is { } problem) { return new(Ui.Sign(Tone.Attention, 16), "This project can't be started from here", null, problem); }
            return new(null, "Not started from this window", null, project.Dev is { } dev ? What(project, dev) : null, ("Start", Start), check);
        }
        switch (state.Phase)
        {
            case DevPhase.Starting:
                return state.HostReady ? new(null, "Starting", $"for {For(since)}", _seen.Own, open, stop) : new(null, "Starting", $"for {For(since)}", _seen.Own, stop);
            case DevPhase.Running:
                return new(Ui.Sign(Tone.Good, 16), "Running", $"for {For(since)}", state.SafeAfterCrash == false ? "This CLI is older. If this window crashes, the project goes on running." : null,
                    project.Dev?.WebAddress is { } site && IsPage(site) ? [open, ("Open the site", () => _frame.Browse(site)), stop] : [open, stop]);
            case DevPhase.Stopping:
                var slow = since >= Slow ? "The database is still stopping." : null;
                if (Closing) { slow = $"{slow}{(slow is null ? "" : "\n")}The window closes when this is done. Close it again to stop at once, and the database may then go on running."; }
                return new(null, Closing ? "Stopping the project" : "Stopping", since >= Slow ? $"for {For(since)}" : null, slow, since >= TooSlow ? [("Stop at once", () => _ = AbandonAsync())] : []);
            case DevPhase.Stopped:
                return new(null, "Stopped", state.Since is { } at ? $"at {at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}" : null, null, ("Start", Start));
            case DevPhase.Elsewhere:
                return new(Ui.Icon(Ui.Info, Ui.Accent, 16), "Another aronia dev runs this project", null, $"Stop it where it was started.{(state.Problem is { } p ? $"\n{Both(p)}" : "")}", open, ("Try again", Start));
            default:
                return new(Ui.Sign(Tone.Bad, 16), state.Problem?.Message ?? "The project ended, and didn't say why", null, state.Problem?.Hint == state.Problem?.Message ? null : state.Problem?.Hint, ("Start again", Start), check);
        }
        static string Both(DevToolsException e) => e.Hint is null || e.Hint == e.Message ? e.Message : $"{e.Message} {e.Hint}";
    }

    /// <summary>What a start brings up, in a sentence.</summary>
    private static string What(Project project, DevSetup dev)
    {
        string At(string folder) => Path.GetRelativePath(project.Folder, folder);
        var site = dev.WebFolder is null ? "" : $", the front end in {At(dev.WebFolder)}{(dev.WebAddress is null ? "" : $" at {dev.WebAddress.AbsoluteUri}")}";
        return $"Starts the host in {At(dev.HostFolder)} at {dev.Address.AbsoluteUri}{site} and {(dev.Sqlite ? "its SQLite database" : "a Postgres container")}. An empty database gets the seed.";
    }

    internal static string For(TimeSpan t) => t < TimeSpan.FromMinutes(1) ? $"{Math.Max(0, (int)t.TotalSeconds)} s" : t < TimeSpan.FromHours(1) ? $"{(int)t.TotalMinutes} min" : $"{(int)t.TotalHours} h {t.Minutes} min";
}

/// <summary>What the lines of one start say: dev's own latest line, and the errors.</summary>
/// <param name="Missed">Lines were dropped before they were read, so there may have been more errors.</param>
/// <param name="Final">The run has ended, and all of its lines were read.</param>
internal sealed record Seen(string? Own = null, LogLine? First = null, LogLine? Latest = null, int Errors = 0, bool Missed = false, bool Final = false);

/// <summary>Reads a log's new lines as they come, on a thread of its own and at most a few times a second.</summary>
internal sealed class LogWatch : IDisposable
{
    private const int Rest = 300;
    private readonly ILog _log;
    private readonly Action<Seen> _tell;
    private readonly Timer _timer;
    private readonly Lock _gate = new();
    private readonly LogLine[] _lines = new LogLine[256];
    private Seen _seen = new();
    private long _next, _counted;
    private int _armed;
    private volatile bool _over;

    /// <summary>From the end of the log as it is now.</summary>
    /// <param name="tell">Called on any thread.</param>
    public LogWatch(ILog log, Action<Seen> tell)
    {
        (_log, _tell, _next) = (log, tell, log.End);
        _counted = _next;
        _timer = new(_ => Look(false));
        log.Changed += Arm;
    }

    private void Arm() { if (!_over && Interlocked.Exchange(ref _armed, 1) == 0) { try { _timer.Change(Rest, Timeout.Infinite); } catch (ObjectDisposedException) { } } }

    /// <summary>The run has ended: reads what is left, and says so.</summary>
    public void End() { if (_over) { return; } Dispose(); Task.Run(() => Look(true)); }
    public void Dispose() { _over = true; _log.Changed -= Arm; _timer.Dispose(); }

    private void Look(bool final)
    {
        Interlocked.Exchange(ref _armed, 0);
        Seen seen;
        lock (_gate)
        {
            if (_over && !final) { return; }
            var (before, end) = (_seen, _log.End);
            seen = before with { Missed = before.Missed || _log.First > _next };
            for (var from = _next; from < end;)
            {
                var count = _log.Read(from, _lines);
                if (count == 0) { break; }
                foreach (var line in _lines.AsSpan(0, count))
                {
                    from = line.Number + 1;
                    if (line.Source is null && line.Text.Length > 0) { seen = seen with { Own = line.Text }; }
                    // The lines of a stack trace have the tone of the error they belong to, and are no errors of their own.
                    if (line.Tone != LogTone.Error || line.Text.StartsWith(' ') || line.Text.StartsWith('\t')) { continue; }
                    // The last line is read again next time, because it may not have ended.
                    if (line.Number >= _counted) { (seen, _counted) = (seen with { Errors = seen.Errors + 1 }, line.Number + 1); }
                    seen = seen with { Latest = line, First = seen.First is not { } first || first.Number == line.Number ? line : first };
                }
                // Only the last line can still change.
                _next = Math.Max(_next, from - 1);
            }
            seen = seen with { Final = final };
            if (seen == before) { return; }
            _seen = seen;
        }
        _tell(seen);
    }
}
