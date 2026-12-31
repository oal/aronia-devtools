using Avalonia.Controls;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>The question before something would be left that isn't finished: text that isn't saved, or a file that is being sent.</summary>
public static class LeaveCard
{
    public enum Answer { Stay, Save, Discard }
    public enum Upload { Stay, Stop, Wait }
    private const int Most = 6;

    /// <summary>Asks whether to lose what is written for entries that aren't made yet.</summary>
    public static Task<bool> LoseAsync(Overlays overlays, IReadOnlyList<string> written, string what)
    {
        var done = new TaskCompletionSource<bool>();
        void Give(bool lose) { done.TrySetResult(lose); overlays.Close(!lose); }
        var stay = Ui.Button("Stay", () => Give(false), true);
        const string heading = "What you have written isn't in the host yet";
        var stack = Ui.Down(12, Ui.Down(3, Ui.Text(heading, 17, weight: FontWeight.SemiBold, wrap: true), Ui.Text($"It is lost when you {what}.", 13.5, Ui.Ink2, wrap: true)),
            Ui.Text(string.Join("\n", written), 13.5, weight: FontWeight.Medium, wrap: true), new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { stay, Ui.Button("Discard", () => Give(true)) } });
        var card = Overlays.Card(Ui.Box(stack, padding: new(20, 18)), 520).Named(heading);
        card.DetachedFromVisualTree += (_, _) => done.TrySetResult(false);
        overlays.Show(card, stay);
        return done.Task;
    }

    /// <param name="what">What the person is about to do, as in "Before you ...".</param>
    /// <param name="saves">Whether there is a host to save on.</param>
    public static Task<Answer> ShowAsync(Overlays overlays, IReadOnlyList<EntryEdit> unsaved, string what, string where, bool saves)
    {
        var done = new TaskCompletionSource<Answer>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Give(Answer answer) { done.TrySetResult(answer); overlays.Close(answer == Answer.Stay); }
        var list = Ui.Down(6);
        foreach (var edit in unsaved.Take(Most))
        {
            var fields = string.Join(", ", edit.Changed.Select(t => t.Field.Key));
            var state = edit.Pending is not null || edit.Saving ? "It isn't known whether the last save arrived" : edit.Conflicts.Count > 0 ? "Someone else changed it too" : null;
            var about = string.Join(". ", new[] { fields, state }.Where(t => !string.IsNullOrEmpty(t)));
            list.Children.Add(Ui.Down(0, Ui.Text(edit.Title, 13.5, weight: FontWeight.Medium), Ui.Text($"{edit.Read.Type}{(edit.Read.Locale is { } l ? " " + l : "")}: {about}", 12, Ui.Ink3, mono: true, wrap: true)));
        }
        if (unsaved.Count > Most) { list.Children.Add(Ui.Text($"And {unsaved.Count - Most:N0} more", 13, Ui.Ink2)); }
        var heading = unsaved.Count == 1 ? "This isn't saved" : $"{unsaved.Count:N0} entries aren't saved";
        var save = Ui.Button($"Save in {where}", () => Give(Answer.Save), true);
        var discard = Ui.Button("Discard", () => Give(Answer.Discard));
        var stay = Ui.Button("Stay", () => Give(Answer.Stay));
        var buttons = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { discard, stay } };
        if (saves) { buttons.Children.Insert(0, save); }
        Show(overlays, heading, Before(what), list, buttons, saves ? save : stay, () => done.TrySetResult(Answer.Stay));
        return done.Task;
    }

    /// <summary>Asks what to do with a file that is being sent. Whoever chose to wait gets that answer when the sending has ended, however it did.</summary>
    /// <param name="sending">Ends with the sending. A question without an answer then means to stay, since nobody has said that the window may go on.</param>
    public static Task<Upload> ShowAsync(Overlays overlays, string file, string host, string what, Steps steps, Task sending) =>
        SendingAsync(overlays, $"{file} is still being sent to {host}", null, "Stop the upload", "the host has all of it", what, steps, sending);

    /// <summary>Asks the same of a push that is running.</summary>
    public static Task<Upload> ShowPushAsync(Overlays overlays, Review review, string what, Steps steps, Task sending) =>
        SendingAsync(overlays, $"{PushWords.Title(review.Push!.From, review.Environment)} is still running",
            $"Nothing is published before all of it is sent. If you stop, what was sent stays in a changeset in {review.Environment.Name}, and a new push goes on from there.", "Stop the push", "all of it is sent", what, steps, sending);

    private static Task<Upload> SendingAsync(Overlays overlays, string heading, string? about, string stops, string until, string what, Steps steps, Task sending)
    {
        // The next question mustn't be closed with this one, so what follows an answer waits until the card is gone.
        var done = new TaskCompletionSource<Upload>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Give(Upload answer) { if (done.TrySetResult(answer)) { overlays.Close(answer == Upload.Stay); } }
        var waits = false;
        var (text, said) = (Before(what), Ui.Text("", 13.5, wrap: true));
        var (stop, stay) = (Ui.Button(stops, () => Give(Upload.Stop)), Ui.Button("Stay", () => Give(Upload.Stay)));
        Tap? wait = null;
        wait = Ui.Button("Wait", () => { (waits, wait!.IsVisible, text.Text) = (true, false, $"Waiting until {until}, before you {what}."); stay.Focus(); }, true);
        void Tell() => said.Text = steps.Latest ?? "It has just begun.";
        steps.Changed += Tell;
        Tell();
        Show(overlays, heading, text, about is null ? said : Ui.Down(6, said, Ui.Text(about, 13.5, Ui.Ink2, wrap: true)), new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { wait, stop, stay } }, wait, () => { steps.Changed -= Tell; done.TrySetResult(Upload.Stay); });
        _ = EndAsync();
        return done.Task;
        async Task EndAsync() { await Task.WhenAny(sending); Give(waits ? Upload.Wait : Upload.Stay); }
    }

    private static TextBlock Before(string what) => Ui.Text($"Choose what to do with it before you {what}.", 13.5, Ui.Ink2, wrap: true);

    /// <param name="gone">The card went away, which Escape and a click beside it do too. They mean to stay.</param>
    private static void Show(Overlays overlays, string heading, TextBlock text, Control about, Control buttons, Control focus, Action gone)
    {
        var card = Overlays.Card(Ui.Box(Ui.Down(12, Ui.Down(3, Ui.Text(heading, 17, weight: FontWeight.SemiBold, wrap: true), text), about, buttons), padding: new(20, 18)), 520).Named(heading);
        card.DetachedFromVisualTree += (_, _) => gone();
        overlays.Show(card, focus);
    }
}
