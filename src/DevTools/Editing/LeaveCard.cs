using Avalonia.Controls;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>The question before something that isn't saved would be left: save it, discard it, or stay.</summary>
public static class LeaveCard
{
    public enum Answer { Stay, Save, Discard }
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
        var done = new TaskCompletionSource<Answer>();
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
        var stack = Ui.Down(12, Ui.Down(3, Ui.Text(heading, 17, weight: FontWeight.SemiBold), Ui.Text($"Choose what to do with it before you {what}.", 13.5, Ui.Ink2, wrap: true)), list, buttons);
        var card = Overlays.Card(Ui.Box(stack, padding: new(20, 18)), 520).Named(heading);
        // Escape and a click beside it mean to stay.
        card.DetachedFromVisualTree += (_, _) => done.TrySetResult(Answer.Stay);
        overlays.Show(card, saves ? save : stay);
        return done.Task;
    }
}
