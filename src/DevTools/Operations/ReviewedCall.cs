using Avalonia.Controls;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What a place wants done, for <see cref="ReviewedCall"/>.</summary>
public sealed class Wish
{
    /// <summary>The operation behind it, for the rare failure that has to name it.</summary>
    public required string Operation { get; init; }
    public required Func<IWorkspace, CancellationToken, Task<Review>> Check { get; init; }
    /// <summary>What it is called, as in "Set kind in 12 entries". The button has it too.</summary>
    public required Func<Review, string> Title { get; init; }
    /// <summary>What to say while it is sent.</summary>
    public required string Sending { get; init; }
    /// <summary>The check found something wrong, or was stopped (null). Nothing was changed.</summary>
    public required Action<DevToolsException?> Failed { get; init; }
    /// <summary>There is a review, which the person sees now.</summary>
    public Action<Review>? Reviewed { get; init; }
    /// <summary>It was carried out.</summary>
    public required Action<Outcome.Done> Done { get; init; }
    /// <summary>The host refused what was reviewed.</summary>
    public Action<DevToolsException>? Refused { get; init; }
    /// <summary>Takes these entries out and checks again. Null when it isn't about many entries.</summary>
    public Action<IReadOnlyList<Guid>>? TakeOut { get; init; }
    /// <summary>The environment's name, once the person has typed it for this. It isn't asked for a second time, unless this is checked again and may show something else.</summary>
    public string? Typed { get; set; }
}

/// <summary>
/// A call that a place asks for with controls of its own, and that is reviewed as any other: the check, the review, the sending and what came of it. It has one at a time.
/// The pages cover the place, which gets them through <c>show</c>, and null when there is none.
/// </summary>
public sealed class ReviewedCall(IFrame frame, Action<Control?> show, Action changed) : IWorkHelp
{
    private IWorkspace? _workspace;
    private CancellationTokenSource _stop = new();
    private Wish? _wish;
    private Review? _review;
    private Control? _page;
    // An earlier call had no answer, so that a refusal now doesn't mean that nothing was changed.
    private bool _doubt;
    // That call, as long as it can be asked about. What is reviewed after it is another one.
    private (Wish Wish, Review Review)? _lost;
    // The host that had such a call when it was left.
    private Uri? _doubted;

    public Stage Stage { get; private set; }
    public ReviewView? Review => _page as ReviewView;
    public OutcomeView? Outcome => _page as OutcomeView;
    public Notice? Sending => _page as Notice;
    /// <summary>What was sent without an answer, when the person left its page. Asking again never does it twice.</summary>
    public string? Unanswered => Stage == Stage.Input && _lost is var (wish, review) ? wish.Title(review) : null;

    public void Enter(IWorkspace? workspace)
    {
        if (_workspace is { } left && Stage == Stage.Sending) { frame.Say($"{_wish!.Title(_review!)} was still being sent to {left.Environment.Name}. It may have been carried out."); }
        if (_workspace is { } before && (_doubt || Stage == Stage.Sending)) { _doubted = before.Environment.Url; }
        _stop.Cancel();
        // The call can't be asked about through another connection, but the next review on the same host still says that it may have arrived.
        (_workspace, _wish, _review, _lost, _doubt) = (workspace, null, null, null, workspace is not null && workspace.Environment.Url == _doubted);
        if (workspace is not null) { _doubted = null; }
        Turn(Stage.Input, null);
    }

    private void Turn(Stage stage, Control? page)
    {
        var had = _page is not null;
        (Stage, _page) = (stage, page);
        if (had || page is not null) { show(page); }
        changed();
    }

    /// <summary>Takes the keyboard, when there is a page.</summary>
    public bool Focus()
    {
        _page?.UpdateLayout();
        switch (_page)
        {
            // What was pressed to get here isn't an answer to what is shown here.
            case ReviewView r: r.Back(); r.Enter(); break;
            case OutcomeView o: o.Back(); o.Enter(); break;
            case Notice n: Stops.In(n).FirstOrDefault()?.Focus(); break;
            default: return false;
        }
        return true;
    }

    /// <summary>Leaves the page and goes back to the input. What is being sent goes on.</summary>
    public void Back()
    {
        if (Stage == Stage.Sending) { return; }
        _review = null;
        Turn(Stage.Input, null);
    }

    /// <summary>What was checked isn't what the person sees any more. What is sent already goes on, and what came of it stays.</summary>
    public void Drop() { if (Stage == Stage.Checking) { _stop.Cancel(); Turn(Stage.Input, null); } else if (Stage == Stage.Review) { Back(); } }

    /// <summary>The person goes on to something else. What had no answer can still be asked about.</summary>
    public void Leave() { if (Stage != Stage.Sending) { Drop(); if (_page is not null) { Back(); } } }

    /// <summary>Ends a check, or the sending as far as that still can be done.</summary>
    public void Stop()
    {
        _stop.Cancel();
        if (Stage != Stage.Checking) { return; }
        Turn(Stage.Input, null);
        _wish?.Failed(null);
    }

    public async Task CheckAsync(Wish wish)
    {
        if (_workspace is not { } workspace || Stage is Stage.Checking or Stage.Sending) { return; }
        var stop = _stop = new();
        (_wish, _review) = (wish, null);
        Turn(Stage.Checking, null);
        try
        {
            var review = await Task.Run(() => wish.Check(workspace, stop.Token));
            if (stop.IsCancellationRequested || workspace != _workspace) { return; }
            _review = review;
            wish.Reviewed?.Invoke(review);
            Turn(Stage.Review, Page(wish, review));
        }
        catch (Exception e)
        {
            var problem = e as DevToolsException ?? new(Failure.Unexpected, e.Message);
            if (workspace != _workspace) { return; }
            if (problem.MayHaveRun)
            {
                // This must be told although the person stopped it, because something may be changed.
                _doubt = true;
                Turn(Stage.Outcome, OutcomeView.MayHaveRun(this, new(wish.Operation, "{}"), workspace.Environment.Name, problem, Back));
                frame.Written();
                return;
            }
            if (stop.IsCancellationRequested) { return; }
            Turn(Stage.Input, null);
            if (!Lost(problem)) { wish.Failed(problem); }
        }
        finally { frame.Update(); }
    }

    private ReviewView Page(Wish wish, Review review) =>
        new(review, this, _doubt, typed => _ = RunAsync(wish, review, typed), Back, () => Again(wish), wish.Title(review), takeOut: wish.TakeOut is { } take && review.TakeOut.Count > 0 ? () => take(review.TakeOut) : null, named: wish.Typed is not null);

    /// <summary>Checks the same once more. A name that was typed was for the review before it.</summary>
    private void Again(Wish wish) { wish.Typed = null; _ = CheckAsync(wish); }

    /// <summary>Sends the call that had no answer once more, with the same key.</summary>
    public void AskAgain() { if (_lost is var (wish, review)) { _ = RunAsync(wish, review, null); } }

    private async Task RunAsync(Wish wish, Review review, string? typed)
    {
        if (_workspace is not { } workspace || Stage is Stage.Checking or Stage.Sending) { return; }
        var stop = _stop = new();
        (_wish, _review) = (wish, review);
        wish.Typed ??= typed;
        var asks = _lost?.Review == review;
        var title = wish.Title(review);
        Turn(Stage.Sending, new Notice($"{title} in {review.Environment.Name}", wish.Sending, Ui.Button("Stop", stop.Cancel)));
        Outcome outcome;
        try { outcome = await Task.Run(() => workspace.RunAsync(review, wish.Typed, stop.Token)); }
        catch (OperationCanceledException) when (!asks)
        {
            // It was stopped before anything was carried out, so the review still holds.
            if (workspace != _workspace) { return; }
            Turn(Stage.Review, Page(wish, review));
            frame.Say("Stopped. Nothing was changed.");
            return;
        }
        // A failure is an outcome by the contract. One that comes otherwise says nothing of whether the call arrived.
        catch (Exception e) { outcome = new Outcome.Unknown(e is OperationCanceledException ? "The waiting stopped before the host answered." : e.Message); }
        if (workspace != _workspace) { return; }
        var doubt = _doubt;
        _doubt = outcome is Core.Outcome.Unknown || (doubt && outcome is not Core.Outcome.Done);
        if (outcome is Core.Outcome.Unknown) { _lost = (wish, review); } else { _review = null; if (asks || outcome is Core.Outcome.Done) { _lost = null; } }
        switch (outcome)
        {
            case Core.Outcome.Done done:
                Turn(Stage.Input, null);
                wish.Done(done);
                break;
            case Core.Outcome.Refused { Problem: { Failure: Failure.NotSignedIn } lost }: Turn(Stage.Input, null); Lost(lost); return;
            case Core.Outcome.Refused { Problem: var problem }:
                Turn(Stage.Outcome, OutcomeView.Refused(this, review, problem, doubt, false, () => { Back(); wish.Refused?.Invoke(problem); }, frame.SignInWithAdmin));
                break;
            case Core.Outcome.Stale stale: Turn(Stage.Outcome, OutcomeView.Stale(this, stale.Message, doubt, false, Back, () => Again(wish))); break;
            case Core.Outcome.Unknown unknown:
                Turn(Stage.Outcome, OutcomeView.Unknown(this, review, unknown, Back, AskAgain, title));
                // Something may have been written.
                frame.Written();
                break;
        }
        if (Outcome is { IsEffectivelyVisible: false } hidden) { frame.Say($"{title}: {hidden.Heading}"); }
        frame.Update();
    }

    // What the pages ask for.

    public bool KeyRepeats => frame.KeyRepeats;
    public string Actor => _workspace?.Actor ?? "";
    public void Follow(Target target, string? title) { Back(); frame.Follow(target, title); }
    public void Say(string message) => frame.Say(message);
    public void Copy(string text, string what) => frame.Copy(text, what);
    RecordDetail? IRecords.Known(string listing, string id) => null;
    Task<RecordDetail> IRecords.GetAsync(string listing, string id, CancellationToken ct) => Task.FromException<RecordDetail>(new InvalidOperationException());
    Task<Section> IRecords.MoreAsync(string listing, string id, string section, string after, CancellationToken ct) => Task.FromException<Section>(new DevToolsException(Failure.NotFound, "There is no more of this."));
    public bool Lost(Exception e) { if (e is not DevToolsException { Failure: Failure.NotSignedIn } known) { return false; } frame.SignedOut(known); return true; }
}
