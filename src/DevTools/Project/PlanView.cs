using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>Where the work with the project's content has come to.</summary>
public enum PlanStage { Rows, Checking, Review, Running, Outcome }

/// <summary>
/// The project's content: applying the seed or another plan, writing into the seed, and starting over from it. One of them at a time, and each has a review
/// first. Every review that is made here goes back with <see cref="IProjects.Leave"/> once, whichever way it ends.
/// </summary>
public sealed class PlanView : UserPanel, IWorkHelp
{
    private readonly IProjectFrame _frame;
    private readonly IProjects _projects;
    private readonly Action<Action> _allowed;
    private readonly Func<(EnvironmentRef? Environment, bool Up)> _host;
    private readonly DispatcherTimer _clock;
    private readonly TextBlock _time = Ui.Text("", 13, Ui.Ink3), _said = Ui.Text("", 14, Ui.Ink2, wrap: true);

    private Project? _project;
    private IWorkspace? _workspace;
    private Job? _job;
    private Review? _review;
    private CancellationTokenSource? _checking, _waiting;
    private TaskCompletionSource<bool>? _ended;
    private WorkStep? _step;
    private Tap? _stop;
    private DateTimeOffset _since;
    // The environment was left during a real run, so nothing can be asked of the review afterwards.
    private bool _away;
    // Something was changed and the page says so, which stays true whatever is opened next.
    private bool _told;
    private string _made = "";
    // Kinds of work that had no answer, or whose check may have been carried out.
    private readonly HashSet<ProjectWork> _doubts = [];

    /// <summary>What a person asked for. <see cref="Of"/> is the environment that is open for it.</summary>
    private sealed record Job(ProjectWork Work, string? Plan, string Title, string Checking, string Running, IWorkspace Of);

    public PlanStage Stage { get; private set; }
    /// <summary>Whether a real run is on its way.</summary>
    public bool Running => Stage == PlanStage.Running;
    public ReviewView? Review => Content as ReviewView;
    public OutcomeView? Outcome => Content as OutcomeView;
    public Notice? Notice => Content as Notice;
    public string Said => _said.Text ?? "";
    public string Time => _time.Text ?? "";
    /// <summary>What a real run does now, for what has to wait for it.</summary>
    public string Doing => _job?.Running ?? "";

    /// <summary>The window closes when the real run has ended.</summary>
    public bool Closing { get; set { field = value; Tell(); } }

    /// <summary>It has come to another page.</summary>
    public event Action? Changed;

    /// <param name="allowed">Does something that runs the project's code, once the person has said that it may.</param>
    /// <param name="host">The environment that `aronia dev` serves, and whether it answers.</param>
    public PlanView(IProjectFrame frame, IProjects projects, Action<Action> allowed, Func<(EnvironmentRef?, bool)> host)
    {
        (_frame, _projects, _allowed, _host) = (frame, projects, allowed, host);
        _clock = new(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Tick());
        _clock.Stop();
        AttachedToVisualTree += (_, _) => Tick();
        DetachedFromVisualTree += (_, _) => _clock.Stop();
        AddHandler(KeyDownEvent, OnEscape);
        this.Named("The project's content");
        Rows();
    }

    // What is open.

    /// <summary>Another project is open, which isn't possible during a real run.</summary>
    public void Show(Project project)
    {
        Drop();
        _doubts.Clear();
        _project = project;
        Turn(PlanStage.Rows);
    }

    /// <summary>The project may have been read again.</summary>
    public void Renew(Project project) { _project = project; Rows(); }

    /// <summary>Another environment is open, or none. A review was of the one before.</summary>
    public void Enter(IWorkspace? workspace)
    {
        var before = _workspace;
        _workspace = workspace;
        if (before == workspace) { Rows(); return; }
        if (before is not null) { _doubts.Clear(); }
        switch (Stage)
        {
            case PlanStage.Running:
                // Its last call can't be asked about any more. What came of it is shown all the same.
                _away = true;
                _waiting?.Cancel();
                Tell();
                break;
            // What came of something is still true, unless it has a question left that can't be asked.
            case PlanStage.Outcome when _told && _review is null: break;
            default: Drop(); Turn(PlanStage.Rows); break;
        }
    }

    /// <summary>Something that the rows depend on may have changed.</summary>
    public void Paint() => Rows();

    /// <summary>The window closes, or stops waiting. Whatever is still on its way is told to stop, and no review is kept.</summary>
    public void Quit()
    {
        _waiting?.Cancel();
        Drop();
        if (Stage != PlanStage.Running) { Turn(PlanStage.Rows); }
    }

    /// <summary>Ends when the real run has, and says whether all of it was done. Without one it has ended already.</summary>
    public Task<bool> Ended => _ended?.Task ?? Task.FromResult(true);

    public void StopWaiting() { _waiting?.Cancel(); Tell(); }

    /// <summary>Stops a check, and gives a review back.</summary>
    private void Drop()
    {
        _checking?.Cancel();
        _checking = null;
        LeaveReview();
    }

    private void LeaveReview() { if (_review is { } review) { _review = null; _projects.Leave(review); } }

    // The four things to do.

    private sealed record Row(ProjectWork Work, bool Seed, string Title, string About, string? Path, string Button, Action Run);

    /// <summary>Why something can't be done now, or null when it can.</summary>
    private string? Why(ProjectWork work, bool seed) => _project is not { } project ? "No project is open."
        // A plan elsewhere needs the page about its files, which isn't here yet. Until then it is offered where the seed can be written.
        : (work == ProjectWork.ApplyPlan ? _projects.WhyNot(project with { Seed = project.Seed ?? "" }, _workspace, ProjectWork.WriteSeed) : null) ?? _projects.WhyNot(project, _workspace, work) ?? (seed && project.Seed is null ? "The project has no seed." : null);

    public bool Can(ProjectWork work, bool seed) => _project is not null && !Closing && Stage is not (PlanStage.Checking or PlanStage.Running) && Why(work, seed) is null;

    public void ApplySeed() => Begin(ProjectWork.ApplyPlan, _project?.Seed, true);
    public void WriteSeed() => Begin(ProjectWork.WriteSeed, null, true);
    public void Reset() => Begin(ProjectWork.Reset, null, true);

    public void ApplyOther() => Allow(ProjectWork.ApplyPlan, false, async () =>
    {
        var project = _project!;
        string? path;
        try { path = await _frame.ChoosePlanAsync(project.Folder); } catch (Exception e) { _frame.Say($"No file can be chosen: {e.Message}"); return; }
        // Something else may have been started while the person chose.
        if (path is null || _project?.Folder != project.Folder || !Can(ProjectWork.ApplyPlan, false)) { return; }
        if (!Inside(path, project.Folder))
        {
            Drop();
            Turn(PlanStage.Outcome, OutcomeView.NotChecked(this, "That file can't be applied from here", new(Failure.Refused, $"A plan has to be in the project's folder, {project.Folder}.", "Move it there, or apply it in the terminal."), Back, null, _frame.SignInWithAdmin), into: true);
            return;
        }
        Start(ProjectWork.ApplyPlan, path);
    });

    private void Begin(ProjectWork work, string? plan, bool seed) => Allow(work, seed, () => Start(work, plan));

    private void Allow(ProjectWork work, bool seed, Action run)
    {
        if (Stage is PlanStage.Checking or PlanStage.Running) { _frame.Say("One thing at a time. Wait for this one, or stop it."); return; }
        if (!Can(work, seed)) { Back(); return; }
        _allowed(() => { if (Can(work, seed)) { run(); } });
    }

    /// <summary>Whether a file is in a folder whose links are resolved, when its own are too.</summary>
    private static bool Inside(string path, string folder)
    {
        try { return Real(Path.GetFullPath(path), 0).StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        static string Real(string path, int deep)
        {
            if (Path.GetDirectoryName(path) is not { } above) { return path; }
            if (deep > 60) { throw new IOException("The links loop."); }
            var here = Path.Combine(Real(above, deep), Path.GetFileName(path));
            return new FileInfo(here).LinkTarget is { } link ? Real(Path.GetFullPath(link, Path.GetDirectoryName(here)!), deep + 1) : here;
        }
    }

    private void Start(ProjectWork work, string? plan)
    {
        if (_project is not { } project || _workspace is not { } workspace) { return; }
        var name = workspace.Environment.Name;
        var seed = plan is not null && plan == project.Seed;
        _ = CheckAsync(project, work switch
        {
            ProjectWork.Reset => new(work, null, "Reset the content", $"Checking the reset of {name}", $"Resetting the content of {name}", workspace),
            ProjectWork.WriteSeed => new(work, null, "Write into the seed", $"Looking at what {name} would change in the seed", "Writing into the seed", workspace),
            _ => new(work, plan, seed ? "Apply the seed" : "Apply a plan", $"Checking the {(seed ? "seed" : "plan")} in {name}", $"Applying the {(seed ? "seed" : "plan")} to {name}", workspace),
        });
    }

    // Checking and running.

    private async Task CheckAsync(Project project, Job job)
    {
        Drop();
        _told = false;
        var mine = _checking = new();
        var ct = mine.Token;
        (_job, _since) = (job, ProjectPlace.Clock.GetUtcNow());
        Turn(PlanStage.Checking, Waiting(job.Checking, () => { if (_checking == mine) { Back(); } }), into: true);
        try
        {
            var review = await Task.Run(async () =>
            {
                var made = await _projects.CheckAsync(project, job.Of, job.Work, job.Plan, ct);
                if (!ct.IsCancellationRequested) { return made; }
                // Nobody waits for it, and the window may be gone.
                _projects.Leave(made);
                throw new OperationCanceledException(ct);
            }, CancellationToken.None);
            if (mine != _checking) { _projects.Leave(review); return; }
            (_checking, _review) = (null, review);
            Turn(PlanStage.Review, new ReviewView(review, this, _doubts.Contains(job.Work), typed => _ = RunAsync(job, typed), Back, () => Again(job), job.Title, Shown(job.Plan)));
            if (!IsEffectivelyVisible) { _frame.Say($"{job.Title}: the review is ready"); }
        }
        catch (Exception e)
        {
            var problem = e as DevToolsException ?? new(Failure.Unexpected, e.Message);
            if (problem.MayHaveRun)
            {
                // This must be told whatever the person has done since.
                if (_workspace == job.Of) { _doubts.Add(job.Work); }
                _frame.Written();
                if (mine != _checking) { _frame.Say($"{job.Title}: the check may itself have been carried out. Look at the content."); return; }
                _checking = null;
                Turn(PlanStage.Outcome, OutcomeView.MayHaveRun(this, new(job.Title, "{}"), job.Of.Environment.Name, problem, Back, job.Work));
                return;
            }
            if (mine != _checking) { return; }
            _checking = null;
            if (Lost(problem)) { return; }
            var what = job.Work switch { ProjectWork.Reset => "The content can't be reset", ProjectWork.WriteSeed => "The seed can't be written", _ => job.Plan == project.Seed ? "The seed can't be applied" : "The plan can't be applied" };
            Turn(PlanStage.Outcome, OutcomeView.NotChecked(this, what, problem, Back, () => Again(job), _frame.SignInWithAdmin));
            if (!IsEffectivelyVisible) { _frame.Say(what); }
        }
        finally { _frame.Update(); }
    }

    /// <summary>The same work once more, when it can still be done.</summary>
    private void Again(Job job) { if (Can(job.Work, job.Plan is null || job.Plan == _project?.Seed)) { Start(job.Work, job.Plan); } else { Back(); } }

    /// <summary>Goes back to the rows, which ends a review.</summary>
    private void Back() { Drop(); Turn(PlanStage.Rows, into: true); }

    /// <summary>What a run tells of itself, on any thread.</summary>
    private sealed class Told(Action<WorkStep> tell) : IProgress<WorkStep> { public void Report(WorkStep value) => tell(value); }

    /// <summary>Does what the person agreed to. The same review runs again after an answer that never came.</summary>
    private async Task RunAsync(Job job, string? typed)
    {
        if (_review is not { } review || Stage is not (PlanStage.Review or PlanStage.Outcome) || Closing) { return; }
        var (waiting, ended) = (_waiting = new(), _ended = new(TaskCreationOptions.RunContinuationsAsynchronously));
        (_step, _away, _since) = (null, false, ProjectPlace.Clock.GetUtcNow());
        Turn(PlanStage.Running, Waiting(job.Running, StopWaiting));
        var told = new Told(step => Dispatcher.UIThread.Post(() => { if (_waiting == waiting) { _step = step; Tell(); } }));
        Outcome outcome;
        try { outcome = await Task.Run(() => _projects.RunAsync(review, typed, waiting.Token, told), CancellationToken.None); }
        // A failure is an outcome by the contract. One that comes otherwise says nothing of what was done.
        catch (Exception e) { outcome = new Outcome.Unknown(e is OperationCanceledException ? "The waiting stopped before there was an answer." : e.Message); }
        _waiting = null;
        var (doubt, unknown) = (_doubts.Contains(job.Work), outcome is Core.Outcome.Unknown);
        if (outcome is Core.Outcome.Done) { _doubts.Remove(job.Work); } else if (unknown && !_away) { _doubts.Add(job.Work); }
        if (!unknown || _away) { LeaveReview(); }
        if (job.Work != ProjectWork.WriteSeed && (outcome is Core.Outcome.Done or Core.Outcome.Unknown || outcome.SeedNotApplied)) { _frame.Written(); }
        _told = outcome is Core.Outcome.Done or Core.Outcome.Unknown || outcome.SeedNotApplied;
        void Seed() { Back(); ApplySeed(); }
        void SignIn() => _frame.SignInWithAdmin();
        Turn(PlanStage.Outcome, outcome switch
        {
            Core.Outcome.Done d => OutcomeView.Done(this, review, d, DateTimeOffset.UtcNow, Back, run => { if (Same(job)) { _frame.Run(new("runs.get", $"{{\"run\":\"{run}\"}}")); } }, _ => { }, _frame.Browse, job.Title, Seed),
            Core.Outcome.Refused r => OutcomeView.Refused(this, review, r.Problem, doubt, false, Back, SignIn, r.SeedNotApplied, Seed),
            Core.Outcome.Stale s => OutcomeView.Stale(this, s.Message, doubt, false, Back, () => Again(job), job.Work),
            Core.Outcome.Unknown u => OutcomeView.Unknown(this, review, u, Back, _review is null ? null : () => _ = RunAsync(job, typed), job.Title),
            _ => throw new InvalidOperationException(),
        });
        if (!IsEffectivelyVisible) { _frame.Say($"{job.Title}: {Outcome?.Heading}"); }
        _frame.Update();
        // Only what is done whole lets the window close by itself.
        ended.SetResult(outcome is Core.Outcome.Done { SeedNotApplied: false });
        // The host no longer knows the person, and what came of the reset is seen first.
        if (outcome is Core.Outcome.Refused { SeedNotApplied: false, Problem: { Failure: Failure.NotSignedIn } lost } && Same(job)) { Lost(lost); }
    }

    private bool Same(Job job)
    {
        if (_workspace == job.Of) { return true; }
        _frame.Say($"{job.Of.Environment.Name} isn't open any more");
        return false;
    }

    // The pages.

    /// <param name="into">Whether the keyboard goes there. It does too when it was here already.</param>
    private void Turn(PlanStage stage, Control? page = null, bool into = false)
    {
        var inside = into || IsKeyboardFocusWithin || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null or TopLevel;
        Stage = stage;
        if (page is null) { _made = ""; Rows(); } else { Content = page; }
        Tick();
        Changed?.Invoke();
        if (inside && IsEffectivelyVisible && !_frame.Overlays.Open) { Enter(); }
    }

    /// <summary>Takes the keyboard.</summary>
    public void Enter()
    {
        UpdateLayout();
        switch (Content)
        {
            // What was pressed to get here isn't an answer to what is shown here.
            case ReviewView r: r.Back(); r.Enter(); break;
            case OutcomeView o: o.Back(); o.Enter(); break;
            case Aronia.DevTools.Notice: _stop?.Focus(NavigationMethod.Directional); break;
            case ScrollViewer { Content: Border { Child: { } rows } }: Stops.In(rows).FirstOrDefault()?.Focus(NavigationMethod.Directional); break;
        }
    }

    private Notice Waiting(string heading, Action stop)
    {
        // Each page has its own, since a control has one parent.
        foreach (var part in (Control[])[_said, _time]) { (part.Parent as Panel)?.Children.Remove(part); }
        _stop = Ui.Button("Stop", stop);
        _stop.HorizontalAlignment = HorizontalAlignment.Left;
        return new(heading, null, Ui.Down(12, Ui.Down(4, _said, _time), _stop));
    }

    private void Tick()
    {
        _clock.IsEnabled = Stage is PlanStage.Checking or PlanStage.Running && TopLevel.GetTopLevel(this) is not null;
        Tell();
    }

    /// <summary>What goes on, for how long, and what stopping it means now.</summary>
    private void Tell()
    {
        if (Stage is not (PlanStage.Checking or PlanStage.Running)) { return; }
        _time.Text = $"for {ProjectPlace.For(ProjectPlace.Clock.GetUtcNow() - _since)}";
        if (Stage == PlanStage.Checking) { _said.Text = "This tries it, and keeps nothing of it. The review comes next."; return; }
        var stopped = _waiting is not { IsCancellationRequested: false };
        _stop!.IsVisible = !stopped && !Closing;
        _said.Text = string.Join('\n', new[]
        {
            _step?.Doing ?? "It is starting.",
            stopped ? _away ? "Another environment was opened, so it is stopping." : "It is stopping." : _step is { } step ? $"If you stop it now: {step.IfStopped}" : null,
            Closing && !stopped ? "The window closes when this is done. Close it again to stop it." : null,
        }.Where(t => t is not null));
    }

    private string? Shown(string? path) => path is null || _project is not { } project ? null : path.StartsWith(project.Folder, StringComparison.Ordinal) ? Path.GetRelativePath(project.Folder, path) : path;

    /// <summary>The rows, made again only when they say something else.</summary>
    private void Rows()
    {
        if (Stage != PlanStage.Rows) { return; }
        var (environment, up) = _host();
        List<Row> rows =
        [
            new(ProjectWork.ApplyPlan, true, "Apply the seed", "Adds what is missing, and puts back what was changed in the seed's own entries. Other entries stay.", Shown(_project?.Seed), "Check the seed", ApplySeed),
            new(ProjectWork.ApplyPlan, false, "Apply another plan", "A plan file in this project.", null, "Choose a file", ApplyOther),
            new(ProjectWork.WriteSeed, true, "Write into the seed", "Puts the content of this environment into the seed's files.", null, "Show what changes", WriteSeed),
            new(ProjectWork.Reset, true, "Reset the content", "Deletes all content here and applies the seed. Users, sign-ins and uploaded files stay.", null, "Check the reset", Reset),
        ];
        var why = rows.Select(r => Why(r.Work, r.Seed)).ToList();
        // What stands in the way of all of them is said once, above them.
        var all = why.Distinct().Count() == 1 ? why[0] : null;
        var open = environment is not null && _workspace is { } w && w.Environment.Url == environment.Url ? w : null;
        var made = $"{_project?.Folder} {_project?.Seed} {environment} {open?.EnvironmentKind} {up} {string.Join('|', why)}";
        if (made == _made) { return; }
        _made = made;
        var focused = IsKeyboardFocusWithin;

        var name = new WrapPanel { ItemSpacing = 10, LineSpacing = 0 };
        if (environment is null) { name.Children.Add(Ui.Text("This project has no environment on this machine", 15, weight: FontWeight.SemiBold, wrap: true)); }
        else
        {
            name.Children.Add(Ui.Text(environment.Name, 17, weight: FontWeight.SemiBold));
            name.Children.Add(Ui.Text(open is null ? "not open" : environment.Url.IsLoopback ? $"{open.EnvironmentKind}, on this machine" : open.EnvironmentKind, 13.5, Ui.Ink2));
            name.Children.Add(Ui.Text(environment.Url.Authority, 12.5, Ui.Ink3, mono: true));
            foreach (var part in name.Children) { part.VerticalAlignment = VerticalAlignment.Center; }
        }
        var page = Ui.Down(0, name.Margin(0, 0, 0, 8));
        if (all is not null)
        {
            var words = Ui.Down(8, Ui.Selectable(all, 13.5, Ui.Ink));
            if (open is null && up && environment is not null && _project?.Tool is not null)
            {
                var go = Ui.Button($"Open {environment.Name}", () => _frame.Open(environment), true);
                go.HorizontalAlignment = HorizontalAlignment.Left;
                words.Children.Add(go);
            }
            page.Children.Add(new Border { Child = Ui.Cells("Auto,*", "Auto", Sign().At(), words.At(1)), Background = Ui.WarnSoft, CornerRadius = new(6), Padding = new(12, 9) }.Margin(0, 0, 0, 6));
        }
        for (var i = 0; i < rows.Count; i++)
        {
            var (row, reason) = (rows[i], why[i]);
            var words = Ui.Down(3, Ui.Text(row.Title, 14, weight: FontWeight.SemiBold), Ui.Text(row.About, 13, Ui.Ink2, wrap: true));
            if (row.Path is not null) { words.Children.Add(Ui.Text(row.Path, 12, Ui.Ink3, mono: true)); }
            if (reason is not null && all is null) { words.Children.Add(Ui.Cells("Auto,*", "Auto", Sign().At(), Ui.Selectable(reason, 13, Ui.Warn).At(1)).Margin(0, 2, 0, 0)); }
            var line = Ui.Cells("*,Auto", "Auto", words.At());
            if (reason is null)
            {
                var button = Ui.Button(row.Button, row.Run);
                button.VerticalAlignment = VerticalAlignment.Center;
                line.Children.Add(button.Margin(16).At(1));
            }
            page.Children.Add(Ui.Box(line, padding: new(0, 11), border: new(0, i == 0 && all is not null ? 0 : 1, 0, 0)).Named(row.Title));
        }
        var wide = Ui.Cells("*", "Auto", page.At());
        // As wide as there is room for, and beside the left edge.
        wide.ColumnDefinitions[0].MaxWidth = 860;
        Content = Ui.Scroll(wide, new(18, 14, 24, 20));
        if (focused) { Enter(); }
        static Control Sign() { var sign = Ui.Icon(Ui.Warning, Ui.Warn, 14); sign.VerticalAlignment = VerticalAlignment.Top; return sign.Margin(0, 2, 7); }
    }

    private void OnEscape(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || Stage is PlanStage.Rows or PlanStage.Running) { return; }
        e.Handled = true;
        Back();
    }

    // What the review and the outcome ask for.

    bool IWorkHelp.KeyRepeats => _frame.KeyRepeats;
    string IWorkHelp.Actor => _job?.Of.Actor ?? "";
    void IWorkHelp.Say(string message) => _frame.Say(message);
    void IWorkHelp.Follow(Target target, string? title) { if (_job is { } job && Same(job)) { _frame.Follow(target, title); } }
    void IRecords.Copy(string text, string what) => _frame.Copy(text, what);
    RecordDetail? IRecords.Known(string listing, string id) => null;
    // What a check found is whole when it comes.
    Task<RecordDetail> IRecords.GetAsync(string listing, string id, CancellationToken ct) => Task.FromException<RecordDetail>(new InvalidOperationException());
    Task<Section> IRecords.MoreAsync(string listing, string id, string section, string after, CancellationToken ct) => Task.FromException<Section>(new DevToolsException(Failure.NotFound, "There is no more of this."));
    public bool Lost(Exception e) { if (e is not DevToolsException { Failure: Failure.NotSignedIn } known) { return false; } _frame.SignedOut(known); return true; }
}
