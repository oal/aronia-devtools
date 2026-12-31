using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What came of a call: a sentence that can't be misread, what to do now, and the host's answer when there is one.</summary>
public sealed partial class OutcomeView : UserPanel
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

    private const string Gone = "The content was deleted, and the seed wasn't applied";
    /// <summary>A project's work has no input to go back to.</summary>
    private static string Back_(ProjectWork? work, string input) => work is null ? input : "Back";

    // One for each outcome.

    public static OutcomeView Done(IWorkHelp help, Review review, Outcome.Done done, DateTimeOffset at, Action edit, Action<Guid>? follow, Action<string> copy, Action<Uri> browse, string? title = null, Action? seed = null, IReadOnlyList<(string Label, Action Run)>? uses = null)
    {
        var name = review.Operation.Name;
        var where = $"{title ?? ReviewView.NameOf(review)} {(review.Work == ProjectWork.WriteSeed ? "from" : "in")} {review.Environment.Name}, at {at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)}.";
        var secret = review.Work is null ? SecretOf(done) : null;
        OutcomeView? view = null;
        view = done switch
        {
            // This comes before everything else there is to say of it.
            { SeedNotApplied: true } => new OutcomeView(help, Tone.Bad, Gone, [where, done.Answer.State?.Text], done.Answer with { State = null }, known: name),
            // It was done, and not as the person agreed to.
            { Answer.State: { Tone: Tone.Bad, Text: var wrong } } when review.Work is not null => new OutcomeView(help, Tone.Bad, "It was done, but not as the review said", [wrong, where, "Look at the content now."], done.Answer with { State = null }, known: name),
            // Its state tells why the content isn't published, or which files aren't here.
            { Answer.State.Text: { } left } when Stepped.Is(review.Operation) => new OutcomeView(help, Tone.Attention, Unfinished(review.Operation), [where, left], done.Answer with { State = null }, known: name),
            { File: { } file } => new OutcomeView(help, Tone.Good, $"{review.Upload?.Name ?? file.Name} is uploaded", [where, uses is { Count: 0 } ? "This host has no type of asset that can have it." : "The host removes it after a day when no entry has it."], done.Answer, known: name),
            { Repeated: true } => new OutcomeView(help, Tone.Good, "It was already done", [where, "The host had carried out this call when it was asked again, and did nothing twice.", MakesSecret(review) ? "A secret that the call made is only shown the first time, so it isn't here. If you don't have it, make a new one." : null], done.Answer, known: name),
            _ when review.Work == ProjectWork.WriteSeed => new OutcomeView(help, Tone.Good, $"{review.Files:N0} {(review.Files == 1 ? "file was" : "files were")} written", [where, review.WritesTo, done.Answer.State?.Text], done.Answer with { State = null }, known: name),
            { Run: not null } => new OutcomeView(help, Tone.Good, "The host has started it", [where, "It goes on by itself on the host, and isn't finished yet. This page doesn't follow it."], done.Answer, known: name),
            _ => new OutcomeView(help, Tone.Good, "Done", [where], done.Answer, secret is null ? null : Once(secret, text => { copy(text); view!._copied = true; view.Refused(null); }), known: name) { Secret = secret },
        };
        return view.With(
            done.SeedNotApplied && seed is not null ? Ui.Button("Apply the seed", seed, true) : null,
            done.Run is { } run && follow is not null ? Ui.Button("See how it goes", () => follow(run), true) : null,
            done.Answer.Actions.OfType<PageAction>().FirstOrDefault() is { } page ? Ui.Button(page.Label, () => browse(page.Page), true) : null,
            uses is not { Count: > 0 } ? null : Ui.Across(10, [.. uses.Select((u, i) => Ui.Button(u.Label, u.Run, i == 0))]),
            Ui.Button(review.Upload is null ? Back_(review.Work, "Back to the input") : "Upload another", () => { if (view.Leaves()) { edit(); } }));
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

    private static string Unfinished(Operation? operation) => operation is not null && FetchFiles.Is(operation) ? "Not every file was fetched" : "The pull isn't finished";

    /// <param name="moved">Whether earlier steps of a pull were done, so that something was changed.</param>
    /// <param name="emptied">Whether a reset had deleted the content before it was refused.</param>
    /// <param name="unpublished">Checks the plan again without publishing it.</param>
    /// <param name="command">What the person can run to put it right, from the hint.</param>
    public static OutcomeView Refused(IWorkHelp help, Review review, DevToolsException problem, bool doubt, bool moved, Action edit, Action signIn, bool emptied = false, Action? seed = null, Action? again = null, Action? unpublished = null, string? command = null) =>
        new OutcomeView(help, Tone.Bad, review.Upload is { } file ? $"{file.Name} wasn't uploaded" : emptied ? Gone : review.Work is not null ? doubt ? "It was refused this time" : "Nothing was changed" : moved ? FetchFiles.Is(review.Operation) ? "It stopped before every file was fetched" : "The pull stopped before the end" : doubt ? "The host refused it this time" : "The host refused, and nothing was changed", [problem.Message, Listed(problem.Errors), Hint(problem), doubt && !moved && !emptied ? Doubt : null], null)
            .With(Unpublished(problem, unpublished), CopyOf(help, command), emptied && seed is not null ? Ui.Button("Apply the seed", seed, true) : null, problem.NeedsAdmin ? Ui.Button("Sign in with admin rights", signIn, !emptied) : null, again is null ? null : Ui.Button("Check again", again, !problem.NeedsAdmin), Ui.Button(review.Upload is null ? Back_(review.Work, "Change the input") : "Choose another file", edit, !problem.NeedsAdmin && !emptied && again is null && command is null && !problem.NeedsApproval));

    private static Tap? Unpublished(DevToolsException problem, Action? run) => problem.NeedsApproval && run is not null ? Ui.Button("Check again without publishing", run, true) : null;
    private static Tap? CopyOf(IWorkHelp help, string? command) => command is null ? null : Ui.Button("Copy the command", () => help.Copy(command, "the command"), true);

    /// <param name="moved">As for <see cref="Refused(IWorkHelp, Review, DevToolsException, bool, bool, Action, Action, bool, Action)"/>.</param>
    public static OutcomeView Stale(IWorkHelp help, string message, bool doubt, bool moved, Action edit, Action again, ProjectWork? work = null, Operation? of = null)
    {
        var view = new OutcomeView(help, Tone.Attention, moved ? Unfinished(of) : doubt ? "The review no longer holds" : "The review no longer holds, and nothing was changed", [message, work is null ? "The input is kept." : null, doubt && !moved ? Doubt : null], null);
        return view.With(view.Sure("Check again", true, false, again), Ui.Button(Back_(work, "Change the input"), edit));
    }

    /// <param name="again">Null when the review was left, so that the same call can't be sent again.</param>
    public static OutcomeView Unknown(IWorkHelp help, Review review, Outcome.Unknown unknown, Action edit, Action? again, string? title = null)
    {
        var place = Danger.Of(review.EnvironmentKind, review.Environment);
        var view = new OutcomeView(help, Tone.Attention, review.Upload is null ? "It may have been carried out" : $"{review.Upload.Name} may be uploaded",
            [$"{title ?? ReviewView.NameOf(review)} in {review.Environment.Name}: {unknown.Message}", unknown.Hint ?? (again is null ? "Look at the content before you do it again." : "Asking again sends the same call with the same key, so the host does nothing twice.")], null);
        return view.With(again is null ? null : view.Sure($"Ask again in {review.Environment.Name}", review.Consent == Consent.Enter, place.Production, again), Ui.Button(review.Upload is null ? Back_(review.Work, "Back to the input") : "Choose another file", edit));
    }

    /// <summary>A check whose answer didn't say that it was one.</summary>
    public static OutcomeView MayHaveRun(IWorkHelp help, OperationCall call, string environment, DevToolsException problem, Action edit, ProjectWork? work = null) =>
        new OutcomeView(help, Tone.Bad, "The check may itself have been carried out", [$"{call.Operation} in {environment}: {problem.Message}", Hint(problem) is { Length: > 0 } hint ? hint : "Look at the content before you do anything more."], null)
            .With(Ui.Button(Back_(work, "Back to the input"), edit));

    /// <summary>A project's work that couldn't be checked, so there is nothing to agree to. What is wrong in a plan stands below, each with its place in it.</summary>
    /// <param name="unpublished">Checks the plan again without publishing it.</param>
    /// <param name="command">What the person can run to put it right, from the hint.</param>
    /// <param name="files">The review of the plan's files, when a person had agreed to send them.</param>
    /// <param name="send">Sends the same files again. Null when they have to be checked again first.</param>
    public static OutcomeView NotChecked(IWorkHelp help, string heading, DevToolsException problem, Action back, Action? again, Action signIn, Action? unpublished = null, string? command = null, Review? files = null, Action? send = null)
    {
        // One error may be the message itself.
        var errors = problem.Errors.Where(e => e.Pointer.Length > 0 || e.Message != problem.Message).ToList();
        var answer = errors.Count == 0 ? null : new RecordDetail("", heading, null, [],
            [new RecordsSection("errors", "What is wrong", [new("where", ColumnKind.Text), new("what", ColumnKind.Text)], [.. errors.Select(e => new Record(null, [new(e.Pointer.Length == 0 ? "the whole plan" : e.Pointer), new(e.Message)]))])], "");
        var left = files is null ? "Nothing was changed." : problem.Message.Contains("Nothing was sent", StringComparison.Ordinal) ? "Nothing of the plan was applied." : $"Nothing of the plan was applied. {(files.Sends.Count == 1 ? "The file" : "Some of the files")} may have been sent to {files.Environment.Name}. The host removes files that nothing uses after a day.";
        // Whatever is offered first is what helps, and the rest is beside it.
        var plain = !problem.NeedsAdmin && !problem.NeedsApproval && command is null && send is null;
        var view = new OutcomeView(help, Tone.Attention, heading, [problem.Message, Hint(problem), left], answer);
        return view.With(Unpublished(problem, unpublished), CopyOf(help, command),
            files is null || send is null ? null : view.Sure($"Send {(files.Sends.Count == 1 ? "it" : "them")} to {files.Environment.Name} again", files.Consent == Consent.Enter, Danger.Of(files.EnvironmentKind, files.Environment).Production, send),
            problem.NeedsAdmin ? Ui.Button("Sign in with admin rights", signIn, true) : again is null || send is not null ? null : Ui.Button("Check again", again, plain), Ui.Button("Back", back, plain && again is null));
    }

    public static OutcomeView Read(IWorkHelp help, Operation operation, RecordDetail answer, Action edit, Action again, Action? next)
    {
        var view = new OutcomeView(help, Tone.Plain, operation.Name, [], answer);
        return view.With(next is null ? null : Ui.Button("Next page", next, true), Ui.Button("Read again", again), Ui.Button("Change the input", edit));
    }

    /// <summary>A file that an operation answered with is on this machine now.</summary>
    public static OutcomeView Saved(IWorkHelp help, Operation operation, FileAnswer file, Action edit) =>
        new OutcomeView(help, Tone.Good, $"{file.Name} is saved", [$"{operation.Name}{(file.Size is { } size ? $", {HostFiles.Size(size)}" : "")}."], null).With(Ui.Button("Back to the input", edit, true));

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
