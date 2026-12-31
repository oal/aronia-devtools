using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>What a page of an operation asks of the place it is in.</summary>
public interface IWorkHelp : IRecords
{
    /// <summary>Whether the key that is handled now has been down since before.</summary>
    bool KeyRepeats { get; }
    /// <summary>Whom the host knows the person as.</summary>
    string Actor { get; }
    void Follow(Target target, string? title);
    void Say(string message);
}

/// <summary>
/// What a call would do, for a person to agree to. From the top: the environment, the operation in its own words, where it writes, what changes with warnings first,
/// what a dry run can't show, and the way to agree. The first and the last are always in sight.
/// </summary>
public sealed class ReviewView : UserPanel
{
    /// <summary>The checks move it, so that a review can run out.</summary>
    public static TimeProvider Clock { get; set; } = TimeProvider.System;

    private readonly IWorkHelp _help;
    private readonly TextBlock _left = Ui.Text("", 12.5, Ui.Ink3), _why = Ui.Text("", 13, Ui.Warn, wrap: true);
    private readonly DispatcherTimer _second;
    private readonly Guard _guard;
    private readonly SureButton _agree;
    private readonly Control _way;
    private readonly Tap _again;
    private readonly TextBox? _name;
    private readonly Action? _takeOut;

    public Review Review { get; }
    public RecordPane Pane { get; }
    public SureButton Agree => _agree;
    /// <summary>Where the environment's name is typed, when the review asks for it.</summary>
    public TextBox? Name_ => _name;
    /// <summary>What the last line says of how long the review holds.</summary>
    public string Left => _left.Text ?? "";
    /// <summary>Why the last press did nothing.</summary>
    public string Why => _why.Text ?? "";
    public bool RanOut { get; private set; }

    /// <param name="agree">Gets what the person typed.</param>
    /// <param name="edit">Goes back to the input, which ends the review.</param>
    /// <param name="again">Checks the same input again.</param>
    /// <param name="doubt">An earlier call of the operation had no answer, and this one would come on top of it.</param>
    /// <param name="title">What it is called in words, when that says more than the operation's name. The button has it too, unless it is a project's work.</param>
    /// <param name="plan">The plan that would be applied, as a path to show.</param>
    /// <param name="takeOut">Takes the entries out that can't be part of it, and checks again.</param>
    /// <param name="known">What to do with a file that the host has already.</param>
    /// <param name="publish">Whether the plan may publish its changeset.</param>
    /// <param name="choices">What to choose beside agreeing. The first one is what to do when there is nothing to agree to.</param>
    /// <param name="back">The words on the way back, when it isn't to an input.</param>
    public ReviewView(Review review, IWorkHelp help, bool doubt, Action<string?> agree, Action edit, Action again, string? title = null, string? plan = null, Action? takeOut = null, (string Label, Action Run)? known = null, bool publish = true, IReadOnlyList<(string Label, Action Run)>? choices = null, string? back = null)
    {
        var (name, words) = (title ?? NameOf(review), title is not null || review.Work is not null);
        var does = review.Work is null && title is not null ? title : Does(review);
        (Review, _help, _takeOut) = (review, help, takeOut);
        _guard = new(() => help.KeyRepeats);
        var place = Danger.Of(review.EnvironmentKind, review.Environment);
        Pane = new(help, help.Follow, tab => Pane!.Lay(tab), headed: false) { Weighed = true, Brief = review.Push is not null, Tabbed = review.Sends.Count == 0, Lead = [.. Lead(review, name, plan, words, publish)] };
        Pane.Show(new("", null, review.Operation.Name, With(review)), null, TimeSpan.Zero);

        _agree = new(place.Production && review.Sends.Count == 0 && review.Push is null ? $"{does} in {review.Environment.Name}" : does, _guard, review.Consent == Consent.Enter, place.Production, () => agree(_name?.Text), why => { Refused(why); if (!RanOut) { _name?.Focus(); } })
        {
            Missing = () => review.NothingToDo is { } nothing ? nothing : RanOut ? "The review ran out. Check again." : review.Consent == Consent.Name && !string.Equals(_name?.Text, review.Environment.Name, StringComparison.Ordinal) ? $"Type {review.Environment.Name} first, exactly as it is written." : null,
        };
        var leave = Ui.Button(back is not null ? back : review.Upload is not null ? "Choose another file" : review.Work is null ? "Change the input" : "Back", edit, review.NothingToDo is not null && takeOut is null && known is null && choices is not { Count: > 0 });
        _again = Ui.Button("Check again", again, true);
        _again.IsVisible = false;
        AutomationProperties.SetLiveSetting(_why, AutomationLiveSetting.Assertive);
        _why.IsVisible = false;

        var foot = Ui.Down(8);
        if (review.Sends.Count > 0)
        {
            // Nothing was tried, so there is no gap to warn of, and the files need the room.
            foreach (var sentence in review.NotShown) { foot.Children.Add(Ui.Selectable(sentence, 13, Ui.Ink)); }
            foot = Ui.Down(8, foot);
            ((StackPanel)foot.Children[0]).Spacing = 1;
        }
        else if (review.NotShown.Count > 0 && takeOut is null)
        {
            // The checks can't answer for this part, so it stands beside the way to agree and doesn't scroll away.
            var gaps = Ui.Down(2, Ui.Text("What the check can't show", 12.5, Ui.Warn, FontWeight.SemiBold));
            foreach (var sentence in review.NotShown) { gaps.Children.Add(Ui.Selectable(sentence, 13, Ui.Ink)); }
            var scroll = Ui.Scroll(Ui.Cells("Auto,*", "Auto", Up(Ui.Icon(Ui.Warning, Ui.Warn, 15)).Margin(0, 1, 8).At(), gaps.At(1)), new(10, 7));
            scroll.MaxHeight = 110;
            foot.Children.Add(new Border { Child = scroll, Background = Ui.WarnSoft, CornerRadius = new(6) });
        }
        if (doubt)
        {
            foot.Children.Add(Ui.Cells("Auto,*", "Auto", Up(Ui.Icon(Ui.Warning, Ui.Warn, 14)).Margin(0, 2, 6).At(),
                Ui.Selectable($"An earlier {(words ? $"\"{name}\"" : name)} from here had no answer, and may have been carried out. This is a new call, so it could do the same work twice. Look at the content first.", 13, Ui.Warn).At(1)));
        }
        if (review.Push is { Ending.Length: > 0 } push)
        {
            // It matters most of what isn't in the list above, so it stands by itself.
            foot.Children.Add(Ui.Cells("Auto,*", "Auto", Up(Ui.Icon(push.Publishes ? Ui.Warning : Ui.Info, push.Publishes ? Ui.Warn : Ui.Ink2, 15)).Margin(0, 2, 6).At(), Ui.Selectable(push.Ending, 13.5, Ui.Ink).At(1)));
        }
        if (takeOut is null && Loud(review.Preview) is > 0 and var loud)
        {
            foot.Children.Add(Ui.Across(6, Ui.Icon(Ui.Warning, Ui.Warn, 14), Ui.Text($"{(review.Work is null ? "The host warns" : "The check warns")} of {loud:N0} {(loud == 1 ? "thing" : "things")}. {(loud == 1 ? "It" : "They")} {(review.Preview.Ordered || review.Push is not null ? loud == 1 ? "is marked" : "are marked" : loud == 1 ? "stands first" : "stand first")} in what changes.", 13, Ui.Warn, FontWeight.Medium, wrap: true)));
        }
        if (review.Consent == Consent.Name && review.NothingToDo is null)
        {
            _name = Ui.Input($"Type {review.Environment.Name} to agree", "", mono: true, 14);
            _name.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { Refused(null); _agree.Tell(); } };
            var frame = new Border { Child = _name, Background = Ui.Surface, BorderBrush = Ui.LineStrong, BorderThickness = new(1.5), CornerRadius = new(5), Padding = new(9, 2), Width = 240 };
            frame.GotFocus += (_, _) => frame.BorderBrush = Ui.Accent;
            frame.LostFocus += (_, _) => frame.BorderBrush = Ui.LineStrong;
            var ask = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { Ui.Text("To agree, type the environment's name:", 13.5), Ui.Selectable(review.Environment.Name, 14, Ui.Ink, mono: true), frame } };
            foreach (var part in ask.Children) { part.VerticalAlignment = VerticalAlignment.Center; }
            foot.Children.Add(ask);
        }
        var runs = words || review.Upload is not null ? "does" : "runs";
        _way = Ui.Text(review.Consent switch
        {
            Consent.Enter => $"Enter or a click {runs} it.", Consent.Click => $"Only a click {runs} it.", _ => $"Then click. No key {runs} it.",
        }, 12.5, Ui.Ink3);
        if (review.NothingToDo is { } none)
        {
            foot.Children.Add(Ui.Cells("Auto,*", "Auto", Up(Ui.Icon(Ui.Info, Ui.Ink2, 16)).Margin(0, 2, 8).At(), Ui.Selectable(none, 14.5, Ui.Ink).At(1)));
            (_agree.IsVisible, _way.IsVisible, _left.IsVisible) = (false, false, false);
        }
        foot.Children.Add(Line([_agree, _again, Out(), known is { } use ? Ui.Button(use.Label, use.Run, true) : new Panel { IsVisible = false }, .. (choices ?? []).Select((c, i) => Ui.Button(c.Label, c.Run, i == 0 && review.NothingToDo is not null)), leave, Up(_way, VerticalAlignment.Center), Up(_left, VerticalAlignment.Center)]));
        foot.Children.Add(_why);
        Content = Ui.Cells("*", "Auto,*,Auto", place.Band(help.Actor, review.Sends.Count > 0 ? "Nothing is sent yet." : review.NothingToDo is null ? "Nothing is changed yet. This is what would happen." : "Nothing was changed.").At(),
            Pane.At(0, 1), Ui.Box(foot, Ui.Raised, new(16, 10), new(0, 1, 0, 0)).At(0, 2));
        this.Named($"Review of {(words ? $"\"{name}\"" : name)} in {review.Environment.Name}, {review.EnvironmentKind}");

        _second = new(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Tell());
        _second.Stop();
        AttachedToVisualTree += (_, _) => { _guard.Start(); Tell(); _second.Start(); };
        DetachedFromVisualTree += (_, _) => _second.Stop();
        // A key that closed the palette or chose a place may still be on its way when the keyboard comes in here.
        // Going from one part of the review to another isn't coming in.
        AddHandler(GotFocusEvent, (_, e) => { if (e.NavigationMethod != NavigationMethod.Pointer && !(e.OldFocusedElement is Visual old && this.IsVisualAncestorOf(old))) { _guard.Start(); } });
    }

    private static WrapPanel Line(IEnumerable<Control> parts) { var line = new WrapPanel { ItemSpacing = 10, LineSpacing = 6 }; line.Children.AddRange(parts); return line; }

    /// <summary>The way on when some entries can't be part of it.</summary>
    private Control Out()
    {
        if (_takeOut is not { } take) { return new Panel { IsVisible = false }; }
        return Ui.Button(Review.TakeOut.Count == 1 ? "Take it out and check again" : $"Take the {Review.TakeOut.Count:N0} out and check again", take, true);
    }

    /// <summary>Starts at what changes, so that the arrow keys read it.</summary>
    public void Enter() { Pane.UpdateLayout(); Pane.Sheet.Focus(NavigationMethod.Directional); }

    /// <summary>A place that was hidden shows again.</summary>
    public void Back() => _guard.Start();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) { return; }
        e.Handled = true;
        if (!_guard.Fresh) { return; }
        if (Review.NothingToDo is not null) { _takeOut?.Invoke(); return; }
        if (Review.Consent != Consent.Enter) { Refused(Review.Consent == Consent.Name ? "No key agrees to this. Type the name and click the button." : "No key agrees to this. Click the button."); return; }
        if (_agree.Missing() is { } missing) { Refused(missing); return; }
        _agree.Agreed();
    }

    private void Refused(string? why) { _why.Text = why; _why.IsVisible = why is not null; }

    private void Tell()
    {
        var left = Review.Until - Clock.GetUtcNow();
        if (left > TimeSpan.Zero)
        {
            var at = Review.Until.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
            _left.Text = left.TotalMinutes >= 2 ? $"This review holds until {at}, for {(int)left.TotalMinutes} more minutes." : $"This review runs out in {(int)Math.Ceiling(left.TotalSeconds)} seconds.";
            _left.Foreground = left.TotalMinutes >= 2 ? Ui.Ink3 : Ui.Warn;
            return;
        }
        // What does nothing can't grow too old for it.
        if (RanOut || Review.NothingToDo is not null) { return; }
        RanOut = true;
        _second.Stop();
        (_left.Text, _left.Foreground) = ("This review ran out, and nothing was sent. Check again to see how it is now.", Ui.Warn);
        AutomationProperties.SetLiveSetting(_left, AutomationLiveSetting.Polite);
        (_agree.IsVisible, _way.IsVisible, _again.IsVisible) = (false, false, true);
        Refused(null);
    }

    // The page.

    private static T Up<T>(T c, VerticalAlignment to = VerticalAlignment.Top) where T : Control { c.VerticalAlignment = to; return c; }

    private static int Loud(RecordDetail d) =>
        d.Facts.Count(f => f.Value.Tone is Tone.Attention or Tone.Bad) + d.Sections.Sum(s => s is LinesSection || !RecordPane.Loud(s) ? 0 : s switch
        {
            RecordsSection r => Math.Max(1, r.Records.Count(x => x.Cells.Any(v => v.Tone is Tone.Attention or Tone.Bad))),
            ChangesSection c => Math.Max(1, c.Changes.Count(x => x.Notes.Any(n => n.Tone is Tone.Attention or Tone.Bad))),
            _ => 1,
        });

    /// <summary>What the operation does and where, which stand before what changes.</summary>
    private static IEnumerable<Block> Lead(Review review, string name, string? plan, bool words, bool publish)
    {
        if (review.Sends.Count > 0)
        {
            // The files must be in sight in a low window too.
            yield return new(34, (_, _) => Ui.Across(12, Ui.Text(name, 16, weight: FontWeight.SemiBold), plan is null ? new Panel() : Up(Ui.Selectable(plan, 13, Ui.Ink, mono: true), VerticalAlignment.Center)).Margin(16, 4, 16, 2));
            yield return new(44, (_, _) => Ui.Down(2, Ui.Text($"Trying the plan sends {Files(review)} to {review.Environment.Name} first", 14, weight: FontWeight.SemiBold, wrap: true),
                Ui.Selectable($"{HostFiles.Size(review.Sends.Sum(f => f.Size))} in all. No page shows {(review.Sends.Count == 1 ? "it" : "them")} before the plan is applied. The plan itself and its texts are sent too.", 13.5, Ui.Ink)).Margin(16, 4, 16, 2));
            yield break;
        }
        yield return new(90, (_, _) => Ui.Down(4,
            Ui.Across(10, Ui.Text(name, 16, weight: FontWeight.SemiBold, mono: !words), Effects(review.Operation)),
            // The name says what it is, and the operation behind it is a means.
            words && review.Work is null ? new Panel() : Ui.Selectable(publish ? review.Operation.Summary : "Writes the plan's steps into one changeset, and publishes nothing.", 13.5, Ui.Ink)).Margin(16, 8, 16, 6));
        if (plan is not null) { yield return new(44, (_, _) => Ui.Down(2, Ui.Text("The plan", 12.5, Ui.Ink3), Ui.Selectable(plan, 13, Ui.Ink, mono: true)).Margin(16, 6, 16, 2)); }
        if (review.Push is not null) { yield return new(44, (_, _) => Ui.Down(2, Ui.Text("Where it comes from", 12.5, Ui.Ink3), PushWords.Source(review)).Margin(16, 6, 16, 2)); }
        yield return new(44, (_, _) => Ui.Down(2, Ui.Text("Where it writes", 12.5, Ui.Ink3), Where(review, publish)).Margin(16, 6, 16, 8));
        if (review.Push is not null && review.Preview.Sections.Count == 0) { yield break; }
        yield return new(30, (_, _) => Ui.Text(review.Upload is null ? "What changes" : "The file", 14, weight: FontWeight.SemiBold).Margin(16, 10, 16, 4));
    }

    public static Control Effects(Operation operation)
    {
        var tone = Inputs.Tone(operation);
        return Ui.Text(Inputs.Word(operation), 13, Ui.Of(tone), tone is Tone.Bad or Tone.Attention ? FontWeight.SemiBold : FontWeight.Medium);
    }

    /// <summary>What a review is of: an operation, or a project's work in words.</summary>
    public static string NameOf(Review review) => review.Work switch
    {
        ProjectWork.ApplyPlan => "Apply a plan", ProjectWork.Reset => "Reset the content", ProjectWork.WriteSeed => "Write into the seed", _ => review.Operation.Name,
    };

    /// <summary>How many files a review sends, in words.</summary>
    public static string Files(Review review) => $"{review.Sends.Count:N0} {(review.Sends.Count == 1 ? "file" : "files")}";

    /// <summary>The words on the button.</summary>
    private static string Does(Review review) => review.Work switch
    {
        _ when review.Sends.Count > 0 => $"Send {Files(review)} to {review.Environment.Name} and try the plan",
        ProjectWork.ApplyPlan => "Apply the plan", ProjectWork.Reset => "Delete the content and apply the seed", ProjectWork.WriteSeed => $"Write {review.Files:N0} {(review.Files == 1 ? "file" : "files")}", _ => review.Upload is null ? "Run it" : "Upload it",
    };

    private static Control Where(Review review, bool publish) => review.Destination switch
    {
        _ when review.WritesTo is { } path => Ui.Down(1, Ui.Selectable(path, 13, Ui.Ink, mono: true), Ui.Text("On this machine. Nothing is changed on the host.", 12.5, Ui.Ink3)),
        null when review.Work == ProjectWork.ApplyPlan && !publish => Ui.Selectable("In one changeset, which stays open and isn't published.", 13.5, Ui.Ink),
        null when review.Work == ProjectWork.ApplyPlan => Ui.Selectable("In one changeset, which is published when the plan says so.", 13.5, Ui.Ink),
        null when review.Work == ProjectWork.Reset => Ui.Selectable("In all content of this environment. It takes effect at once.", 13.5, Ui.Ink),
        null when review.Upload is not null => Ui.Selectable("Among the host's files. No entry has it before you put it in one.", 13.5, Ui.Ink),
        null when review.Push is not null => Ui.Selectable("Nowhere, since there is nothing to send.", 13.5, Ui.Ink),
        null when SyncPull.Is(review.Operation) => Ui.Selectable("In a changeset of its own, which is published at the end, or waits there for approval.", 13.5, Ui.Ink),
        null when FetchFiles.Is(review.Operation) => Ui.Selectable("Among the host's files. No entry is changed.", 13.5, Ui.Ink),
        null => Ui.Selectable("In no draft and no changeset. It takes effect on the host.", 13.5, Ui.Ink),
        { Changeset: { } id } d => Ui.Down(1, Ui.Selectable($"In the changeset \"{d.Title}\"", 13.5, Ui.Ink), Ui.Selectable(id.ToString(), 12, Ui.Ink3, mono: true)),
        { Makes: true } d => Ui.Selectable($"In a new changeset, \"{d.Title}\", which is made with it", 13.5, Ui.Ink),
        _ => Ui.Selectable("In the shared draft, which everyone sees", 13.5, Ui.Ink),
    };

    /// <summary>The preview, and last the input exactly as it is sent.</summary>
    private static RecordDetail With(Review review) =>
        // Sizes are for a person here, and the total stands above.
        review.Sends.Count > 0 ? review.Preview with
        {
            Facts = [], Json = "",
            Sections = [new RecordsSection("files", "Files", [new("file", ColumnKind.Text), new("size", ColumnKind.Text)], [.. review.Sends.Select(f => new Record(null, [new(f.Name), new(HostFiles.Size(f.Size))]))]) { Total = review.Sends.Count }],
        } :
        // Where it comes from stands above, and the host side has the sections in the order to read them.
        review.Push is not null ? review.Preview with { Facts = [], Ordered = true } :
        // What stands for the call of a project's work or an upload isn't what is sent.
        review.Work is not null || review.Upload is not null ? review.Preview : review.Preview with { Sections = [.. review.Preview.Sections, new TextSection("input", "The input that is sent", JsonEdit.TryRead(review.Call.Json, out var json, out _) ? JsonEdit.Pretty(json) : review.Call.Json)] };
}

/// <summary>How an environment looks where something is about to be changed in it. Everything that isn't known to be harmless looks like production, as <see cref="Consents"/> treats it.</summary>
public sealed record Danger(EnvironmentRef Environment, string Kind, bool Production, bool Here)
{
    public static Danger Of(string kind, EnvironmentRef environment) => new(environment, kind, kind is not ("development" or "test" or "staging"), environment.Url.IsLoopback);

    /// <summary>The band over a page: the environment's name in large letters, with its kind and address.</summary>
    public Control Band(string actor, string words)
    {
        var ink = Production ? Ui.OnAccent : Here ? Ui.Ink : Ui.Warn;
        var name = Ui.Text(Environment.Name, 20, ink, FontWeight.Bold);
        var kind = Ui.Text(Kind is "development" or "test" or "staging" or "production" ? Here ? $"{Kind}, on this machine" : Kind : $"unknown kind \"{Kind}\", so treated as production", 14, ink, FontWeight.SemiBold);
        var line = new WrapPanel { ItemSpacing = 10, LineSpacing = 0, Children = { Ui.Icon(Production ? Ui.Warning : Ui.Server, ink, 20) } };
        line.Children.Add(name);
        if (!Kind.Equals(Environment.Name, StringComparison.OrdinalIgnoreCase)) { line.Children.Add(kind); }
        line.Children.Add(Ui.Text(Environment.Url.Authority, 12.5, ink, mono: true));
        foreach (var part in line.Children) { part.VerticalAlignment = VerticalAlignment.Center; }
        return new Border
        {
            Child = Ui.Down(1, line, Ui.Text($"{words} You are {actor}.", 13, Production ? Ui.OnAccent : Ui.Ink2, wrap: true)),
            Background = Production ? Ui.Bad : Here ? Ui.Soft : Ui.WarnSoft, Padding = new(16, 8), BorderBrush = Production ? Ui.Bad : Here ? Ui.Line : Ui.Warn, BorderThickness = new(0, 0, 0, 1),
        }.Named($"{Environment.Name}, {Kind}, {Environment.Url.Authority}");
    }
}
