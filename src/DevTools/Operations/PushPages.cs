using System.Globalization;
using Avalonia.Controls;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What the pages of a push can lead to.</summary>
public sealed class PushWays
{
    /// <summary>The way out: "Back to local", or "Back to Sync".</summary>
    public required (string Label, Action Run) Back { get; init; }
    /// <summary>Checks once more, with the choice as it is.</summary>
    public required Action Again { get; init; }
    public required Action<PushChoice> Choose { get; init; }
    public required Action SignIn { get; init; }
    /// <summary>Signs in to the open environment with admin rights.</summary>
    public required Action Admin { get; init; }
    public required Action<Uri> Browse { get; init; }
}

/// <summary>What a push says that no other call does.</summary>
public static class PushWords
{
    public static string Title(EnvironmentRef from, EnvironmentRef to) => $"Push from {from.Name} to {to.Name}";

    /// <summary>What to choose beside agreeing. Each makes a new review, so none of them agrees to anything.</summary>
    public static IEnumerable<(string Label, Action Run)> Choices(Review review, IWorkHelp help, PushWays ways)
    {
        var push = review.Push!;
        if (review.Preview.Actions.OfType<PageAction>().FirstOrDefault() is { } page) { yield return (page.Label, () => ways.Browse(page.Page)); }
        if (push.CanSendAll) { yield return ("Send everything again", () => ways.Choose(push.Choice with { Reset = true })); }
        if (push.CanTakeTheirs) { yield return ($"Take {push.From.Name}'s version", () => ways.Choose(push.Choice with { Theirs = true })); }
        if (review.Destination?.Changeset is { } id) { yield return ("Show the changeset", () => help.Follow(new RecordTarget("changesets", id.ToString()), review.Destination.Title)); }
    }

    /// <summary>Where it comes from, and what was chosen for it.</summary>
    public static Control Source(Review review)
    {
        var push = review.Push!;
        var name = review.Preview.Facts.FirstOrDefault(f => f.Label == "Calls itself")?.Value.Text;
        var line = new WrapPanel { ItemSpacing = 8, Children = { Ui.Text(push.From.Name, 13.5, weight: Avalonia.Media.FontWeight.SemiBold), Ui.Selectable(push.From.Url.Authority, 13, Ui.Ink, mono: true),
            Ui.Text($"{(push.FromKind.Length == 0 ? "" : push.FromKind + (push.From.Url.IsLoopback ? ", on this machine" : "") + ". ")}It is only read.", 13.5) } };
        var about = Ui.Down(1, line);
        if (!string.IsNullOrEmpty(name) && name != push.From.Name) { about.Children.Add(Ui.Selectable($"It calls itself {name}.", 13, Ui.Ink2)); }
        if (push.Choice.Reset) { about.Children.Add(Ui.Selectable("Everything it has published is read again, and not only what is new.", 13.5, Ui.Ink)); }
        if (push.Choice.Theirs) { about.Children.Add(Ui.Selectable($"Its version replaces that of entries that were changed in {review.Environment.Name} too.", 13.5, Ui.Warn)); }
        return about;
    }

    /// <summary>What became of a push that the person has left.</summary>
    public static string Became(Review review, Outcome? outcome) => outcome switch
    {
        Outcome.Done { Answer: { State: null } } => $"The push to {review.Environment.Name} is done and published.",
        Outcome.Done { Answer.Actions: [PageAction, ..] } => $"The push to {review.Environment.Name} is done, and waits for approval.",
        Outcome.Unknown => $"The last step of the push to {review.Environment.Name} may have been carried out.",
        _ => $"The push to {review.Environment.Name} wasn't finished. A new push goes on from there.",
    };

    /// <summary>Whether it came to the end that the review spoke of.</summary>
    public static bool Ended(Outcome? outcome) => outcome is Outcome.Done { Answer: { State: null } or { Actions: [PageAction, ..] } };
}

public sealed partial class OutcomeView
{
    /// <summary>What came of a push. How it went is in its state, and the host's words are never said to mean that nothing was changed.</summary>
    /// <param name="moved">Whether a step of it was done.</param>
    /// <param name="ask">Runs the same review again.</param>
    public static OutcomeView Push(IWorkHelp help, Review review, Outcome outcome, DateTimeOffset at, bool moved, PushWays ways, Action ask)
    {
        var (title, to, from) = (PushWords.Title(review.Push!.From, review.Environment), review.Environment.Name, review.Push.From.Name);
        var where = $"{title}, at {at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}.";
        Tap Back(bool first = false) => Ui.Button(ways.Back.Label, ways.Back.Run, first);
        switch (outcome)
        {
            case Outcome.Done done:
                var page = done.Answer.Actions.OfType<PageAction>().FirstOrDefault();
                var state = done.Answer.State?.Text;
                var view = new OutcomeView(help, state is null ? Tone.Good : Tone.Attention, state is null ? $"Pushed to {to}, and published" : page is not null ? $"The push waits for approval in {to}" : "The push has published nothing",
                    [where, state], done.Answer with { State = null }, known: SyncPush.Name);
                var changeset = done.Answer.Facts.Select(f => f.Value.Target).OfType<RecordTarget>().FirstOrDefault();
                return view.With(page is null ? null : Ui.Button(page.Label, () => ways.Browse(page.Page), true),
                    state is null || page is not null ? null : Ui.Button("Check again", ways.Again, true),
                    changeset is null ? null : Ui.Button("Show the changeset", () => help.Follow(changeset, null)), Back(state is null));
            case Outcome.Refused { Problem: var problem }:
                return Problem(new(help, Tone.Bad, moved ? "The push stopped before the end" : "The push was refused", [where, problem.Message, Listed(problem.Errors), Hint(problem)], null), problem, from, review.Push.Choice, ways, Back);
            case Outcome.Stale stale:
                var old = new OutcomeView(help, Tone.Attention, "The review no longer holds", [where, stale.Message], null);
                return old.With(old.Sure("Check again", true, false, ways.Again), Back());
            case Outcome.Unknown unknown:
                var doubt = new OutcomeView(help, Tone.Attention, "It may have been carried out", [where, unknown.Message, unknown.Hint], null);
                return doubt.With(doubt.Sure($"Ask again in {to}", false, Danger.Of(review.EnvironmentKind, review.Environment).Production, ask), Back());
            default: throw new InvalidOperationException();
        }
    }

    /// <summary>A push that couldn't be checked, so there is nothing to agree to.</summary>
    /// <param name="problem">Null when the person stopped it.</param>
    public static OutcomeView PushNotChecked(IWorkHelp help, EnvironmentRef from, EnvironmentRef to, DevToolsException? problem, PushChoice choice, PushWays ways)
    {
        Tap Back(bool first = false) => Ui.Button(ways.Back.Label, ways.Back.Run, first);
        if (problem is null) { return new OutcomeView(help, Tone.Plain, "The check was stopped", [PushWords.Title(from, to) + ".", "Nothing was sent."], null).With(Ui.Button("Check again", ways.Again, true), Back()); }
        if (problem.MayHaveRun) { return new OutcomeView(help, Tone.Bad, "The check may itself have been carried out", [PushWords.Title(from, to) + ".", problem.Message, Hint(problem)], null).With(Back(true)); }
        var signs = SignsIn(problem);
        // Whoever isn't signed in is told so in the hint too.
        return Problem(new(help, Tone.Attention, signs ? $"You are not signed in to {from.Name}" : "This push can't be made now", [PushWords.Title(from, to) + ".", problem.Message, Hint(problem), "Nothing was changed."], null), problem, from.Name, choice, ways, Back);
    }

    private static bool SignsIn(DevToolsException problem) => problem is { SignInAtSource: true } or { Failure: Failure.NotSignedIn };

    /// <summary>What helps comes first, and the rest beside it.</summary>
    private static OutcomeView Problem(OutcomeView view, DevToolsException problem, string from, PushChoice choice, PushWays ways, Func<bool, Tap> back)
    {
        var helps = SignsIn(problem) ? Ui.Button($"Sign in to {from}", ways.SignIn, true) : problem.SendAllAgain ? Ui.Button("Send everything again", () => ways.Choose(choice with { Reset = true }), true)
            : problem.NeedsAdmin ? Ui.Button("Sign in with admin rights", ways.Admin, true) : null;
        return view.With(helps, Ui.Button("Check again", ways.Again, helps is null), back(false));
    }
}
