using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// The changeset that content is read through, if any: choosing it, leaving it, and learning that it has ended. It only reads, and
/// a window never starts in one. Its state is read when it is chosen, on a refresh and when the window gets the focus again.
/// </summary>
public sealed class Changesets(IFrame frame, Action changed)
{
    private const int LongName = 44;
    /// <summary>How old its state may be when the window gets the focus, or another type is opened.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);
    private IWorkspace? _workspace;
    private CancellationTokenSource _entered = new();
    private Task<string?>? _no;
    private int _asked;
    private long _readAt;
    private bool _reading;

    /// <summary>What content is read through. Its entries come a moment after it is chosen.</summary>
    public ChangesetChoice? Current { get; private set; }

    /// <summary>Whether this host and this person can do it. False until that is known.</summary>
    public bool Can { get; private set; }

    /// <summary>Why it can't be done on this host. Null when it can, or isn't known yet.</summary>
    public string? No { get; private set; }

    /// <summary>Asks the person what to do with text that isn't saved, before they go to another changeset. False when they stay.</summary>
    public Func<string, Task<bool>>? MayLeave { get; set; }

    /// <summary>What the person must know after a changeset ended, or why there are none here. It stays until they close it or choose again.</summary>
    public string? Told { get; private set; }

    /// <summary>The title in one line. A long one is cut.</summary>
    public static string Name(string title)
    {
        var line = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var letters = new StringInfo(line);
        return line.Length == 0 ? "A changeset without a title" : letters.LengthInTextElements <= LongName ? line : letters.SubstringByTextElements(0, LongName - 1).TrimEnd() + "…";
    }

    public string? CurrentName => Current is { } c ? Name(c.Title) : null;

    public void Enter(IWorkspace? workspace)
    {
        _entered.Cancel();
        _entered = new();
        (_workspace, _no, Current, Can, No, Told, _reading) = (workspace, null, null, false, null, null, false);
        _asked++;
        changed();
        if (workspace is not null) { _ = LearnAsync(); }
    }

    /// <summary>Asks once whether it can be done here. Gives why not, or null.</summary>
    private async Task<string?> LearnAsync()
    {
        if (_workspace is not { } workspace) { return null; }
        var ct = _entered.Token;
        if (_no is null or { IsFaulted: true }) { _no = Task.Run(() => workspace.NoChangesetsAsync(ct), ct); }
        try
        {
            var no = await _no;
            if (workspace == _workspace) { No = no; }
            if (workspace != _workspace || no is not null || Can) { return no; }
            Can = true;
            changed();
            return null;
        }
        catch (Exception e) { return $"Whether this host has changesets couldn't be read: {e.Message}"; }
    }

    // Choosing.

    public async void Choose()
    {
        if (_workspace is not { } workspace) { return; }
        if (!Can)
        {
            var no = await LearnAsync();
            if (workspace != _workspace) { return; }
            if (no is not null) { Tell(no); return; }
        }
        var ct = _entered.Token;
        ChangesetList? found = null;
        string? failed = null;
        var foot = Ui.Text("Reading the changesets", 12.5, Ui.Ink3, wrap: true);
        // The list asks for its choices while it is made, and then none is read yet.
        Chooser list = null!;
        var last = frame.Settings.Host(workspace.Environment.Url).Changeset;
        list = new Chooser("Find a changeset", "Find a changeset by its title, owner or state", "No changeset fits.", Find);
        frame.Overlays.Show(Overlays.Card(Ui.Cells("*", "*,Auto", list.At(), Ui.Box(foot, padding: new(16, 9), border: new(0, 1, 0, 0)).At(0, 1)), 680).Named("Changesets"), list.Box);
        Read();

        async void Read()
        {
            (failed, foot.Text, foot.Foreground) = (null, "Reading the changesets", Ui.Ink3);
            list.Fill(keep: true);
            try { found = await Task.Run(() => workspace.ChangesetsAsync(ct), ct); }
            catch (Exception e)
            {
                if (ct.IsCancellationRequested) { return; }
                if (e is DevToolsException { Failure: Failure.NotSignedIn } known) { frame.Overlays.Close(); frame.SignedOut(known); return; }
                failed = e.Message;
            }
            if (ct.IsCancellationRequested) { return; }
            frame.Update();
            if (list.IsEffectivelyVisible) { list.Fill(keep: true); }
        }

        IEnumerable<Choice> Find(string text)
        {
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool Fits(string all) => words.All(w => all.Contains(w, StringComparison.OrdinalIgnoreCase));
            var choices = new List<Choice>();
            if (Current is { } now && Fits($"Leave {now.Title}"))
            {
                choices.Add(new($"Leave {Name(now.Title)}", "content without a changeset", Ui.Keys("Ctrl+Shift+E"), () => { frame.Overlays.Close(); LeaveAsked(); }, Ui.Cross));
            }
            if (failed is not null)
            {
                (foot.Text, foot.Foreground) = ($"The changesets couldn't be read: {failed}", Ui.Bad);
                choices.Add(new("Try again", null, null, Read, Ui.Refresh));
            }
            if (found is null) { return choices; }
            var same = found.Items.GroupBy(c => Name(c.Title)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            var fit = found.Items.Where(c => c.Id != Current?.Id && Fits($"{c.Title} {c.State} {c.Owner} {c.Id}"))
                .OrderBy(c => c.Id.ToString() == last ? 0 : c.UsedByCli ? 1 : c.Mine ? 2 : 3).ToList();
            foot.Text = Foot(found, fit.Count);
            choices.AddRange(fit.Select(c => new Choice(Name(c.Title), Detail(c, same.Contains(Name(c.Title))),
                c.Id.ToString() == last ? "used here last" : c.UsedByCli ? "aronia cs use" : null, () => { frame.Overlays.Close(); UseAsked(c); }, Ui.Layers)));
            return choices;
        }
    }

    private static string Detail(ChangesetChoice c, bool twin) =>
        string.Join(", ", new[] { twin ? "id …" + c.Id.ToString()[^6..] : null, c.State, c.Owner, $"changed {c.Updated.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}" }.Where(t => !string.IsNullOrEmpty(t)));

    private static string Foot(ChangesetList found, int fit)
    {
        var all = found.Items.Count switch { 0 => "No changeset is under way on this host.", 1 => "One changeset is under way.", var n => $"{n:N0} changesets are under way." };
        if (found.More) { all = $"These are the {found.Items.Count:N0} that changed last. The host has more."; }
        return fit > Chooser.Most ? $"{all} The first {Chooser.Most} are shown. Type to find another." : all;
    }

    /// <summary>The person chose another changeset.</summary>
    private async void UseAsked(ChangesetChoice choice)
    {
        var workspace = _workspace;
        if (choice.Id != Current?.Id && MayLeave is { } ask && !await ask($"go to {Name(choice.Title)}")) { return; }
        if (workspace == _workspace) { Use(choice); }
    }

    /// <summary>The person leaves the changeset.</summary>
    public async void LeaveAsked()
    {
        var workspace = _workspace;
        if (Current is null || MayLeave is { } ask && !await ask($"leave {CurrentName}")) { return; }
        if (workspace == _workspace) { Leave(); }
    }

    /// <summary>Reads content through a changeset from now on.</summary>
    public void Use(ChangesetChoice choice)
    {
        if (_workspace is not { } workspace) { return; }
        Told = null;
        if (choice.Id == Current?.Id) { changed(); return; }
        _asked++;
        // Its state is read below, so what the window reads now doesn't ask for it too.
        (Current, _reading) = (choice, true);
        frame.Settings.Host(workspace.Environment.Url).Changeset = choice.Id.ToString();
        frame.Settings.Touch();
        changed();
        _ = ReadAsync();
    }

    public void Leave() { _asked++; (Current, Told, _reading) = (null, null, false); changed(); }

    public void Tell(string? what) { Told = what; changed(); }

    // Its state.

    /// <summary>Whether what it does with the entries couldn't be read, so that they aren't marked.</summary>
    public bool Unmarked => Current is { Entries: null } && !_reading;

    /// <summary>Reads its state again when that is older than this.</summary>
    public void Check(TimeSpan older)
    {
        if (Current is not null && !_reading && Environment.TickCount64 - _readAt >= older.TotalMilliseconds) { _ = ReadAsync(); }
    }

    /// <summary>The host said that a changeset isn't there.</summary>
    public void Gone(Guid id) { if (Current?.Id == id) { End("is no longer there"); } }

    /// <summary>Whether the last one ended, and wasn't left. What was read without it is old then.</summary>
    public bool Ended { get; private set; }

    private void End(string how)
    {
        var name = CurrentName;
        _asked++;
        (Current, _reading, Ended) = (null, false, true);
        Tell($"{name} {how}, so content is shown without a changeset again.");
        Ended = false;
    }

    private async Task ReadAsync()
    {
        if (_workspace is not { } workspace || Current is not { Id: var id }) { return; }
        var (mine, ct) = (++_asked, _entered.Token);
        _reading = true;
        try
        {
            var now = await Task.Run(() => workspace.ChangesetAsync(id, ct), ct);
            // The person may have gone on to another one, or to another host.
            if (mine != _asked) { return; }
            (_reading, _readAt) = (false, Environment.TickCount64);
            if (now.Finished) { End(now.State == "published" ? "has been published" : "has been closed"); return; }
            Current = now;
            changed();
        }
        catch (Exception e)
        {
            if (mine != _asked) { return; }
            (_reading, _readAt) = (false, Environment.TickCount64);
            if (e is DevToolsException { ChangesetGone: true }) { Gone(id); return; }
            if (e is DevToolsException { Failure: Failure.NotSignedIn } known) { frame.SignedOut(known); return; }
            // What was read of it stays, with a word that it may be old.
            frame.Say($"The state of {CurrentName} couldn't be read: {e.Message}");
            changed();
        }
    }
}
