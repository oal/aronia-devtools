using Avalonia.Controls;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>A push: the choice of the other environment, opening the one that is written to, and leaving while something is sent.</summary>
public sealed partial class MainWindow
{
    // Made when it is needed first, and gone with the environment.
    private PushPlace? _push;
    // What to check once this environment is open. It holds through a failure and a sign-in, and not when another one is opened.
    private (Uri To, EnvironmentRef From, bool Left)? _pushAfter;

    /// <summary>The push to the open environment, whether there is one or not.</summary>
    public PushPlace Pushing => _push ??= new(this, new(_environments, ShowSync, Open, Activate));

    private IEnumerable<Command> PushCommands() =>
    [
        new("Window", PushAction.To, null, () => Push(false), () => _workspace is not null),
        new("Window", PushAction.From, null, () => Push(true), () => _workspace is not null),
        new("Window", "Show the push", null, ShowPush, () => _push is { Has: true } push && Place != push),
    ];

    private void ShowSync() => Go(_workspace?.Listings.FirstOrDefault(l => l.Key == SyncWords.Key) is { } listing ? List(listing) : _content);

    private void ShowPush()
    {
        if (Place != Pushing) { _past.Add((Place, FocusManager?.GetFocusedElement())); }
        Show(Pushing);
        Pushing.Focus();
    }

    public async void Push(bool here)
    {
        if (_workspace is not { } workspace) { return; }
        if (_push is { Sending: not null }) { ShowPush(); Say("A push is still running. Wait for it, or stop it."); return; }
        if (RestoredMode.NoPush(workspace.Restored) is { } off) { Say(off); return; }
        var open = workspace.Environment;
        var list = new Chooser(here ? "The environment to push from" : "The environment to push to", "Find an environment",
            open.Project is null ? "No other environment is known on this machine." : "This project has no other environment.", text =>
                Chooser.Matching(Core.Push.Others(_known, open).Select(e => new Choice(e.Name, e.Url.Authority == e.Name ? null : e.Url.Authority, e.SignedIn ? null : "not signed in", () => { Overlays.Close(false); Chosen(e); }, Ui.Server)), text));
        var heading = here ? $"Push to {open.Name} from" : $"Push from {open.Name} to";
        Overlays.Show(Overlays.Card(Ui.Cells("*", "Auto,*", Ui.Text(heading, 15, weight: Avalonia.Media.FontWeight.SemiBold, wrap: true).Margin(16, 12, 16, 2).At(), list.At(0, 1)), 640).Named(heading), list.Box);
        // Another terminal may have added one or signed in since.
        if (await ReadEnvironmentsAsync() is null && list.IsEffectivelyVisible) { list.Fill(keep: true); }

        void Chosen(EnvironmentRef other)
        {
            if (!here) { Open(other, open); return; }
            if (Place != Pushing) { _past.Add((Place, null)); }
            Show(Pushing);
            Pushing.Begin(other, left: false);
            Pushing.Focus();
        }
    }

    /// <summary>A push that was only checked goes on after signing in to where it goes.</summary>
    private void KeepPush() { if (_workspace is { } workspace && Place == _push && _push.Wish is { } wish) { _pushAfter = (workspace.Environment.Url, wish.From, wish.Left); } }

    /// <summary>Asks what to do with a file or a push that is being sent, when there is one.</summary>
    /// <param name="what">What the person is about to do, as in "Before you ...".</param>
    /// <returns>Whether they may go on. Not after waiting for something that didn't end as it should, since they would never learn of it.</returns>
    private async Task<bool> LeaveSendingAsync(string what) => await LeaveUploadAsync(what) && await LeavePushAsync(what);

    private async Task<bool> LeavePushAsync(string what)
    {
        if (_push is not { Sending: var (review, steps, running) } place) { return true; }
        var workspace = _workspace;
        var answer = await LeaveCard.ShowPushAsync(Overlays, review, what, steps, running);
        if (answer == LeaveCard.Upload.Stay || workspace != _workspace) { return false; }
        if (answer == LeaveCard.Upload.Stop)
        {
            steps.Stop();
            await Task.WhenAny(running, Task.Delay(LastWord));
            // Without its last word, the place tells that it was cut off.
            if (running.IsCompletedSuccessfully) { Say(PushWords.Became(review, running.Result)); }
        }
        else if (PushWords.Ended(await running)) { Say(PushWords.Became(review, running.Result)); }
        else { if (workspace == _workspace && Place != place) { ShowPush(); } return false; }
        return workspace == _workspace;
    }
}
