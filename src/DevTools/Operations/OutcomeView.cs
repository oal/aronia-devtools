using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace Aronia.DevTools;

/// <summary>What came of a call: a sentence that can't be misread, what to do now, and the host's answer when there is one.</summary>
public sealed class OutcomeView : UserPanel
{
    private readonly Guard _guard;
    private readonly TextBlock _why = Ui.Text("", 13, Ui.Warn, wrap: true);
    private readonly WrapPanel _buttons = new() { ItemSpacing = 10, LineSpacing = 6 };

    public string Heading { get; }
    /// <summary>The sentences under the heading.</summary>
    public string Said { get; }
    public RecordPane? Pane { get; private init; }
    /// <summary>The button that asks the host again, for a call or a check.</summary>
    public SureButton? Again { get; private set; }
    /// <summary>A value that the host shows once.</summary>
    public string? Secret { get; private init; }

    private OutcomeView(IWorkHelp help, Tone tone, string heading, IEnumerable<string?> said, RecordDetail? answer, Control? extra = null, string? known = null)
    {
        _guard = new(() => help.KeyRepeats);
        (Heading, Said) = (heading, string.Join("\n", said.Where(s => !string.IsNullOrEmpty(s)).Distinct()));
        var (ink, soft) = tone switch { Tone.Good => (Ui.Good, Ui.GoodSoft), Tone.Bad => (Ui.Bad, Ui.BadSoft), Tone.Attention => (Ui.Warn, Ui.WarnSoft), _ => (Ui.Ink, Ui.Raised) };
        var words = Ui.Down(5, Ui.Selectable(heading, 17, ink));
        ((SelectableTextBlock)words.Children[0]).FontWeight = FontWeight.SemiBold;
        if (Said.Length > 0) { words.Children.Add(Ui.Selectable(Said, 13.5, Ui.Ink)); }
        if (extra is not null) { words.Children.Add(extra.Margin(0, 4)); }
        words.Children.Add(_buttons.Margin(0, 6, 0, 0));
        _why.IsVisible = false;
        words.Children.Add(_why);
        var sign = Ui.Sign(tone, 20) ?? Ui.Icon(Ui.Info, Ui.Ink2, 20);
        sign.VerticalAlignment = VerticalAlignment.Top;
        var top = new Border { Child = Ui.Cells("Auto,*", "Auto", sign.Margin(0, 2, 12).At(), words.At(1)), Background = soft, Padding = new(16, 12), BorderBrush = Ui.Line, BorderThickness = new(0, 0, 0, 1) };
        AutomationProperties.SetLiveSetting(top, AutomationLiveSetting.Assertive);
        if (answer is null) { Content = Ui.Cells("*", "Auto,*", top.At()); }
        else
        {
            // The operation's name stands above already.
            Pane = new(help, help.Follow, tab => Pane!.Lay(tab), headed: answer.State is not null || answer.Title != (known ?? heading));
            Pane.Show(new("", null, answer.Title, answer), null, TimeSpan.Zero);
            Content = Ui.Cells("*", "Auto,*", top.At(), Pane.At(0, 1));
        }
        this.Named(heading);
        AttachedToVisualTree += (_, _) => _guard.Start();
    }

    public void Enter()
    {
        if (Pane is { } pane) { pane.UpdateLayout(); pane.Sheet.Focus(NavigationMethod.Directional); }
        else { Stops.In(_buttons).FirstOrDefault()?.Focus(NavigationMethod.Directional); }
    }

    public void Back() => _guard.Start();

    private OutcomeView With(params Control?[] buttons) { foreach (var b in buttons) { if (b is not null) { _buttons.Children.Add(b); } } return this; }

    /// <summary>A button that asks the host for something again, which a second click of the last page must not press.</summary>
    private SureButton Sure(string label, bool keys, bool alarm, Action run) => Again = new(label, _guard, keys, alarm, run, Refused);

    private static string Hint(DevToolsException e) => e.Hint is { } hint && hint != e.Message ? hint : "";
    private static string Listed(IEnumerable<InputError> errors) => string.Join("\n", errors.Select(e => e.Pointer.Length == 0 ? e.Message : $"{e.Pointer.TrimStart('/')}: {e.Message}").Where(m => m.Length > 0));

    /// <summary>What to add when an earlier sending of the same call had no answer. A refusal now says nothing of that one.</summary>
    private const string Doubt = "An earlier sending of this call had no answer, and may still have been carried out. Look at the content before you run it again.";

    // One for each outcome.

    public static OutcomeView Done(IWorkHelp help, Review review, Outcome.Done done, DateTimeOffset at, Action edit, Action<Guid>? follow, Action<string> copy, Action<Uri> browse)
    {
        var name = review.Operation.Name;
        var where = $"{name} in {review.Environment.Name}, at {at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}.";
        var secret = SecretOf(done);
        OutcomeView? view = null;
        view = done switch
        {
            // A pull tells in its state why the content isn't published.
            { Answer.State.Text: { } left } when Pull.Is(review.Operation) => new OutcomeView(help, Tone.Attention, "The pull isn't finished", [where, left], done.Answer with { State = null }, known: name),
            { Repeated: true } => new OutcomeView(help, Tone.Good, "It was already done", [where, "The host had carried out this call when it was asked again, and did nothing twice.", MakesSecret(review) ? "A secret that the call made is only shown the first time, so it isn't here. If you don't have it, make a new one." : null], done.Answer, known: name),
            { Run: not null } => new OutcomeView(help, Tone.Good, "The host has started it", [where, "It goes on by itself on the host, and isn't finished yet. This page doesn't follow it."], done.Answer, known: name),
            _ => new OutcomeView(help, Tone.Good, "Done", [where], done.Answer, secret is null ? null : Once(secret, text => { copy(text); view!._copied = true; view.Refused(null); }), known: name) { Secret = secret },
        };
        return view.With(
            done.Run is { } run && follow is not null ? Ui.Button("See how it goes", () => follow(run), true) : null,
            done.Answer.Actions.OfType<PageAction>().FirstOrDefault() is { } page ? Ui.Button(page.Label, () => browse(page.Page), true) : null,
            Ui.Button("Back to the input", () => { if (view.Leaves()) { edit(); } }));
    }

    private bool _copied, _warned;

    /// <summary>Whether the page may go. A secret that wasn't copied is gone with it, so the first try only says so.</summary>
    public bool Leaves()
    {
        if (Secret is null || _copied || _warned) { return true; }
        _warned = true;
        Refused("You haven't copied the secret, and it is gone when you leave this page. Do it again to leave without it.");
        return false;
    }

    private void Refused(string? why) => (_why.Text, _why.IsVisible) = (why, why is not null);

    /// <param name="moved">Whether earlier steps of a pull were done, so that something was changed.</param>
    public static OutcomeView Refused(IWorkHelp help, Review review, DevToolsException problem, bool doubt, bool moved, Action edit, Action signIn) =>
        new OutcomeView(help, Tone.Bad, moved ? "The pull stopped before the end" : doubt ? "The host refused it this time" : "The host refused, and nothing was changed", [problem.Message, Listed(problem.Errors), Hint(problem), doubt && !moved ? Doubt : null], null)
            .With(problem.NeedsAdmin ? Ui.Button("Sign in with admin rights", signIn, true) : null, Ui.Button("Change the input", edit, !problem.NeedsAdmin));

    /// <param name="moved">As for <see cref="Refused(IWorkHelp, Review, DevToolsException, bool, bool, Action, Action)"/>.</param>
    public static OutcomeView Stale(IWorkHelp help, string message, bool doubt, bool moved, Action edit, Action again)
    {
        var view = new OutcomeView(help, Tone.Attention, moved ? "The pull isn't finished" : doubt ? "The review no longer holds" : "The review no longer holds, and nothing was changed", [message, "The input is kept.", doubt && !moved ? Doubt : null], null);
        return view.With(view.Sure("Check again", true, false, again), Ui.Button("Change the input", edit));
    }

    public static OutcomeView Unknown(IWorkHelp help, Review review, Outcome.Unknown unknown, Action edit, Action again)
    {
        var place = Danger.Of(review.EnvironmentKind, review.Environment);
        var view = new OutcomeView(help, Tone.Attention, "It may have been carried out",
            [$"{review.Operation.Name} in {review.Environment.Name}: {unknown.Message}", unknown.Hint ?? "Asking again sends the same call with the same key, so the host does nothing twice."], null);
        return view.With(view.Sure($"Ask again in {review.Environment.Name}", review.Consent == Consent.Enter, place.Production, again), Ui.Button("Back to the input", edit));
    }

    /// <summary>A check whose answer didn't say that it was one.</summary>
    public static OutcomeView MayHaveRun(IWorkHelp help, OperationCall call, string environment, DevToolsException problem, Action edit) =>
        new OutcomeView(help, Tone.Bad, "The check may itself have been carried out", [$"{call.Operation} in {environment}: {problem.Message}", Hint(problem) is { Length: > 0 } hint ? hint : "Look at the content before you do anything more."], null)
            .With(Ui.Button("Back to the input", edit));

    public static OutcomeView Read(IWorkHelp help, Operation operation, RecordDetail answer, Action edit, Action again, Action? next)
    {
        var view = new OutcomeView(help, Tone.Plain, operation.Name, [], answer);
        return view.With(next is null ? null : Ui.Button("Next page", next, true), Ui.Button("Read again", again), Ui.Button("Change the input", edit));
    }

    // Secrets.

    /// <summary>
    /// The value that the host shows once: a <c>secret</c>, or the <c>link</c> of an invitation. The contract doesn't mark it, so it is known by its name, as the
    /// host's answers draw it.
    /// </summary>
    public static string? SecretOf(Outcome.Done done) =>
        done.Repeated ? null : done.Answer.Facts.FirstOrDefault(f => f.Value is { Text.Length: > 0, Tone: not Tone.Quiet } && (f.Label.Equals("secret", StringComparison.OrdinalIgnoreCase) || f.Label.Equals("link", StringComparison.OrdinalIgnoreCase)))?.Value.Text;

    private static bool MakesSecret(Review review) => review.Operation.Name is "tokens.create" or "clients.create" or "clients.rotateSecret" or "webhooks.create" or "preview.createToken" or "users.invite" or "users.recover";

    private static Control Once(string secret, Action<string> copy)
    {
        var text = Ui.Selectable(secret, 14, Ui.Ink, mono: true).Named("The secret");
        var line = Ui.Cells("*,Auto", "Auto", text.At(), Ui.Button("Copy", () => copy(secret), true).Named("Copy the secret").Margin(12).At(1));
        return Ui.Down(5, new Border { Child = line, Background = Ui.Surface, BorderBrush = Ui.LineStrong, BorderThickness = new(1), CornerRadius = new(6), Padding = new(12, 6, 6, 6), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left },
            Ui.Selectable("This is shown once. Copy it now, because the host can't show it again.", 13.5, Ui.Warn));
    }
}
