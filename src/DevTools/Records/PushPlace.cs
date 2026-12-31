using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What a push needs of the window beside what every place does.</summary>
/// <param name="Environments">Opens the source and signs in to it.</param>
/// <param name="Sync">Shows the list Sync of the open environment.</param>
/// <param name="GoBack">Opens an environment and its Sync, with the usual question about what would be lost.</param>
/// <param name="Front">Brings the window to the front, after the browser.</param>
public sealed record PushFrame(IEnvironments Environments, Action Sync, Action<EnvironmentRef> GoBack, Action Front);

/// <summary>
/// A push from another environment to the open one, a page of Sync: the check, the review, the sending and what came of it. There is one at a time. It owns the source,
/// which is open from the check until its review can't be run any more, and never longer than the environment is.
/// </summary>
public sealed class PushPlace : IPlace, IWorkHelp
{
    private readonly IFrame _frame;
    private readonly PushFrame _window;
    private readonly Decorator _page = new();
    private readonly List<Command> _commands;
    private IWorkspace? _workspace;
    // Where it comes from, and whether that environment was left to open this one.
    private (EnvironmentRef From, bool Left)? _wish;
    private PushChoice _choice = new();
    private Attempt? _now;
    // The page says why the push can't be made, and something else than the push may help.
    private bool _failed;

    /// <summary>One check and what follows from it, with a source of its own.</summary>
    private sealed class Attempt
    {
        private readonly CancellationTokenSource _stop = new();
        private ISource? _source;
        private bool _over;
        public CancellationToken Token => _stop.Token;
        /// <summary>Whether the source let the person in. What failed before that is about it, and what fails after is about the open environment unless it says otherwise.</summary>
        public bool HasSource { get; private set; }
        public Review? Review { get; set; }
        public string? Typed { get; set; }
        public Steps? Steps { get; set; }
        public bool Moved { get; set; }
        public Task<Outcome?>? Running { get; set; }

        /// <summary>Keeps the source, or closes it at once when it came too late.</summary>
        public void Take(ISource source) { HasSource = true; if (_over) { source.Dispose(); } else { _source = source; } }

        /// <summary>Nothing of it can be run any more.</summary>
        public void End() { _over = true; _stop.Cancel(); Close(); }
        public void Close() { _over = true; _source?.Dispose(); _source = null; }
    }

    public string Title => "Sync";
    public string Icon => Ui.Server;
    public Control View => _page;
    public bool NeedsEnvironment => true;
    public Control? Side => null;
    public IEnumerable<Command> Commands => _commands;
    public bool CanGoBack => false;
    public string? Subject => _wish is { } wish && _workspace is { } workspace ? PushWords.Title(wish.From, workspace.Environment) : Title;
    /// <summary>Where the push has come to. <see cref="Stage.Input"/> is none.</summary>
    public Stage Stage { get; private set; }
    public ReviewView? Review => _page.Child as ReviewView;
    public OutcomeView? Outcome => _page.Child as OutcomeView;
    public Notice? Notice => _page.Child as Notice;
    /// <summary>What to go on with when the environment has to be opened again. Null once it has ended or may have, since that must be looked at first.</summary>
    public (EnvironmentRef From, bool Left)? Wish => Stage is Stage.Checking or Stage.Review || _failed ? _wish : null;

    /// <summary>What is being sent, until its outcome is here.</summary>
    public (Review Review, Steps Steps, Task<Outcome?> Running)? Sending => Stage == Stage.Sending && _now is { Review: { } review, Steps: { } steps, Running: { } running } ? (review, steps, running) : null;

    /// <summary>Whether there is a page that the person may want to come back to.</summary>
    public bool Has => Stage != Stage.Input;

    public PushPlace(IFrame frame, PushFrame window)
    {
        (_frame, _window) = (frame, window);
        _page.AddHandler(InputElement.KeyDownEvent, OnEscape, RoutingStrategies.Bubble);
        _commands =
        [
            new("Push", "Check the push again", "F5, Ctrl+R", Again, () => Stage is Stage.Review or Stage.Outcome && !Doubt),
            new("Push", "Stop the check, or go back to Sync", "Escape", null),
        ];
        Blank();
    }

    /// <summary>Whether the last step had no answer, which only its own review can ask for.</summary>
    private bool Doubt => Stage == Stage.Outcome && _now?.Review is not null;

    public void Enter(IWorkspace? workspace)
    {
        if (_workspace is { } left && Stage == Stage.Sending) { _frame.Say($"The push to {left.Environment.Name} was cut off. Look at Sync in {left.Environment.Name} to see how far it came."); }
        _now?.End();
        (_workspace, _now, _wish, _choice, Stage, _failed) = (workspace, null, null, new(), Stage.Input, false);
        Blank();
    }

    private void Blank() => _page.Child = new Notice("There is no push now", "Start one with the actions in Sync.", Ui.Button("Back to Sync", _window.Sync, true));

    /// <summary>Checks a push from an environment to the open one. What was checked before is dropped.</summary>
    /// <param name="left">Whether the person came from that environment, and so goes back to it.</param>
    public void Begin(EnvironmentRef from, bool left)
    {
        if (Stage == Stage.Sending) { return; }
        (_wish, _choice) = ((from, left), new());
        _ = CheckAsync();
    }

    private void Turn(Stage stage, Control page, bool failed = false)
    {
        var inside = _page.IsKeyboardFocusWithin || TopLevel.GetTopLevel(_page)?.FocusManager?.GetFocusedElement() is null or TopLevel;
        (Stage, _page.Child, _failed) = (stage, page, failed);
        if (inside && _page.IsEffectivelyVisible && !_frame.Overlays.Open) { Into(); }
        else if (!_page.IsEffectivelyVisible && page is OutcomeView or ReviewView) { _frame.Say(page is OutcomeView o ? $"{Subject}: {o.Heading}" : $"{Subject}: the review is ready"); }
        _frame.Update();
    }

    private void Into()
    {
        _page.UpdateLayout();
        switch (_page.Child) { case ReviewView r: r.Enter(); break; case OutcomeView o: o.Enter(); break; case Notice n: Stops.In(n).FirstOrDefault()?.Focus(); break; }
    }

    public void Focus() { Review?.Back(); Outcome?.Back(); Into(); }
    public void Renew() { }

    /// <summary>Drops what is reviewed, unless something was sent that has no answer yet.</summary>
    private void Drop()
    {
        if (Stage == Stage.Sending || Doubt) { return; }
        _now?.End();
        (_now, _wish, _choice, Stage, _failed) = (null, null, new(), Stage.Input, false);
        Blank();
    }

    private PushWays Ways()
    {
        var (from, left) = _wish!.Value;
        return new()
        {
            Back = left ? ($"Back to {from.Name}", () => _window.GoBack(from)) : ("Back to Sync", () => { Drop(); _window.Sync(); }),
            Again = Again, Choose = choice => { _choice = choice; Again(); }, SignIn = () => _ = SignInAsync(), Admin = _frame.SignInWithAdmin, Browse = _frame.Browse,
        };
    }

    private void Again() { if (_wish is not null && Stage != Stage.Sending) { _ = CheckAsync(); } }

    /// <summary>A page that waits, with what is said meanwhile.</summary>
    private static (Notice Page, Action<string> Tell) Waits(string heading, string text, string first, Control buttons)
    {
        var said = Ui.Text(first, 14, Ui.Ink2, wrap: true);
        AutomationProperties.SetLiveSetting(said, AutomationLiveSetting.Polite);
        return (new(heading, text, Ui.Down(12, said, Ui.Across(8, buttons))), t => said.Text = t);
    }

    private async Task CheckAsync()
    {
        if (_workspace is not { } workspace || _wish is not var (from, _)) { return; }
        _now?.End();
        var mine = _now = new();
        var (choice, to) = (_choice, workspace.Environment);
        void Stopped() { if (mine != _now) { return; } mine.End(); Turn(Stage.Outcome, OutcomeView.PushNotChecked(this, from, to, null, choice, Ways())); }
        var (page, tell) = Waits($"Checking a push from {from.Name} to {to.Name}", "A check changes nothing in either of them.", $"Connecting to {from.Name}", Ui.Button("Stop", Stopped));
        Turn(Stage.Checking, page);
        // Made here, so that it tells on the window's thread.
        var progress = new Progress<string>(t => { if (mine == _now && Stage == Stage.Checking) { tell(t); } });
        try
        {
            var source = await Task.Run(() => _window.Environments.SourceAsync(from, mine.Token), CancellationToken.None);
            mine.Take(source);
            if (mine != _now || mine.Token.IsCancellationRequested) { return; }
            tell($"Reading what is new in {from.Name}");
            var review = await Task.Run(() => workspace.CheckPushAsync(source, choice, mine.Token, progress), CancellationToken.None);
            if (mine != _now || mine.Token.IsCancellationRequested) { return; }
            // What can't be run needs no source.
            if (review.NothingToDo is not null) { mine.Close(); }
            Reviewed(mine, review);
        }
        catch (Exception e)
        {
            var problem = e as DevToolsException ?? new(Failure.Unexpected, e.Message);
            mine.Close();
            // Something may be changed, which must be told also when nobody waits for the answer any more.
            if (problem.MayHaveRun && workspace == _workspace) { _frame.Written(); }
            if (mine != _now || mine.Token.IsCancellationRequested)
            {
                if (problem.MayHaveRun) { _frame.Say($"The check of a push to {to.Name} may itself have been carried out. Look at Sync there."); }
                return;
            }
            // The source never says so: its own lost sign-in is a refusal, or comes before there is one.
            if (mine.HasSource && problem.Failure == Failure.NotSignedIn) { _frame.SignedOut(problem); return; }
            Turn(Stage.Outcome, OutcomeView.PushNotChecked(this, from, to, problem, choice, Ways()), failed: true);
        }
    }

    private void Reviewed(Attempt mine, Review review)
    {
        mine.Review = review;
        var ways = Ways();
        Turn(Stage.Review, new ReviewView(review, this, false, typed => mine.Running = RunAsync(mine, typed), ways.Back.Run, Again, PushWords.Title(review.Push!.From, review.Environment),
            choices: [.. PushWords.Choices(review, this, ways)], back: ways.Back.Label));
    }

    /// <summary>Sends what the person agreed to. The same review is sent again after an answer that never came.</summary>
    private async Task<Outcome?> RunAsync(Attempt mine, string? typed)
    {
        if (_workspace is not { } workspace || mine != _now || mine.Review is not { } review || Stage is not (Stage.Review or Stage.Outcome)) { return null; }
        mine.Typed = typed;
        var waiting = CancellationTokenSource.CreateLinkedTokenSource(mine.Token);
        var steps = mine.Steps = new(waiting);
        Turn(Stage.Sending, SendingPage(review, steps, waiting));
        Outcome outcome;
        try { outcome = await Task.Run(() => workspace.RunAsync(review, typed, waiting.Token, steps), CancellationToken.None); }
        catch (OperationCanceledException) when (!mine.Moved && !steps.Moved)
        {
            // It was stopped before anything was sent, so the review still holds.
            if (mine != _now) { return null; }
            Reviewed(mine, review);
            _frame.Say("The push was stopped before anything was sent. The review still holds.");
            return null;
        }
        // A failure is an outcome by the contract. One that comes otherwise says nothing of whether the call arrived.
        catch (Exception e) { outcome = new Outcome.Unknown(e is OperationCanceledException ? "The waiting stopped before the host answered." : e.Message); }
        if (mine != _now) { return outcome; }
        mine.Moved |= steps.Moved;
        if (outcome is not Core.Outcome.Unknown) { mine.Review = null; mine.Close(); }
        if (mine.Moved || outcome is Core.Outcome.Done or Core.Outcome.Unknown) { _frame.Written(); }
        if (outcome is Core.Outcome.Refused { Problem: { Failure: Failure.NotSignedIn, AtSource: false } lost })
        {
            // The page that asks to sign in is the last that is seen of this push.
            _now = null;
            Stage = Stage.Input;
            _frame.SignedOut(!mine.Moved ? lost : new(lost.Failure, $"{lost.Message} The push from {review.Push!.From.Name} wasn't finished. Push again to go on.", lost.Hint, lost) { NeedsAdmin = lost.NeedsAdmin });
            return outcome;
        }
        Turn(Stage.Outcome, OutcomeView.Push(this, review, outcome, DateTimeOffset.UtcNow, mine.Moved, Ways(), () => mine.Running = RunAsync(mine, mine.Typed)), outcome is Core.Outcome.Refused);
        return outcome;
    }

    /// <summary>What it has done so far, and two ways to leave it. The second one shows after the first, so that a double click doesn't take both.</summary>
    private Notice SendingPage(Review review, Steps steps, CancellationTokenSource waiting)
    {
        var leave = Ui.Button("Stop waiting", waiting.Cancel);
        var stop = Ui.Button("Stop", steps.Stop);
        var (page, tell) = Waits(PushWords.Title(review.Push!.From, review.Environment), $"Nothing is published before all of it is sent. What was sent stays in a changeset in {review.Environment.Name}.", "", Ui.Across(8, stop, leave));
        void Tell()
        {
            tell((steps.Latest ?? "The first page is on its way.") + (steps.Stopping ? "\nIt stops when the step that is on its way has its answer." : ""));
            (leave.IsVisible, stop.IsEnabled) = (steps.Stopping, !steps.Stopping);
            stop.Opacity = steps.Stopping ? .5 : 1;
        }
        steps.Changed += Tell;
        Tell();
        return page;
    }

    private async Task SignInAsync()
    {
        if (_workspace is null || _wish is not var (other, left)) { return; }
        _now?.End();
        var mine = _now = new();
        void Cancel() { if (mine != _now) { return; } mine.End(); Turn(Stage.Outcome, OutcomeView.PushNotChecked(this, other, _workspace!.Environment, new(Failure.NotSignedIn, "The sign-in was cancelled."), _choice, Ways())); }
        Turn(Stage.Checking, new Notice($"Signing in to {other.Name}", "Finish signing in in your browser. This window goes on by itself when you are done.", Ui.Button("Cancel", Cancel)));
        try
        {
            await Task.Run(() => _window.Environments.SignInAsync(other, false, mine.Token), CancellationToken.None).WaitAsync(mine.Token);
            if (mine != _now) { return; }
            _window.Front();
            _wish = (other with { SignedIn = true }, left);
            await CheckAsync();
        }
        catch (Exception e)
        {
            if (mine != _now || mine.Token.IsCancellationRequested) { return; }
            Turn(Stage.Outcome, OutcomeView.PushNotChecked(this, other, _workspace!.Environment, e as DevToolsException ?? new(Failure.Unexpected, e.Message), _choice, Ways()));
        }
    }

    private void OnEscape(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || Stage == Stage.Sending) { return; }
        e.Handled = true;
        // Another environment is only opened by its button.
        Drop();
        _window.Sync();
    }

    // What the pages ask for.

    public bool KeyRepeats => _frame.KeyRepeats;
    public string Actor => _workspace?.Actor ?? "";
    public void Follow(Target target, string? title) => _frame.Follow(target, title);
    public void Say(string message) => _frame.Say(message);
    public void Copy(string text, string what) => _frame.Copy(text, what);
    RecordDetail? IRecords.Known(string listing, string id) => null;
    Task<RecordDetail> IRecords.GetAsync(string listing, string id, CancellationToken ct) => Task.FromException<RecordDetail>(new InvalidOperationException());
    Task<Section> IRecords.MoreAsync(string listing, string id, string section, string after, CancellationToken ct) => Task.FromException<Section>(new DevToolsException(Failure.NotFound, "There is no more of this."));
    public bool Lost(Exception e) { if (e is not DevToolsException { Failure: Failure.NotSignedIn } known) { return false; } _frame.SignedOut(known); return true; }
}
