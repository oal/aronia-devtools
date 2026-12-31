using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <param name="Typed">The environment's name as the person typed it, where that is asked for.</param>
public sealed record Agreement(EditTarget Target, string? Typed);

/// <summary>
/// The one question before editing on a host that isn't on this machine: which changeset the saves go to. Agreeing to it is the agreement to every save in it
/// (docs/editing.md, section 7). Production asks for its name too.
/// </summary>
public sealed class AgreeCard : UserPanel
{
    private readonly IFrame _frame;
    private readonly IWorkspace _workspace;
    private readonly TaskCompletionSource<Agreement?> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _gone = new();
    private readonly Decorator _where = new();
    private readonly TextBlock _why = Ui.Text("", 13, Ui.Bad, wrap: true);
    private readonly Decorator _go = new();
    private readonly Guard _guard;
    private readonly TextBox? _name;
    private readonly TextBox _title = Ui.Input("Title of the new changeset", "What the changeset is for", mono: false, 14);
    private readonly Border _titleFrame;
    private readonly Tap _cancel;
    private ChangesetList? _found;
    private ChangesetChoice? _chosen;
    // A new changeset that was made, and in which editing couldn't start.
    private (string Title, Guid Id)? _made;
    private Review? _making;
    private bool _working, _touched;

    /// <summary>The changeset that is chosen. Null for a new one.</summary>
    public ChangesetChoice? Chosen => _chosen;
    public SureButton Agree => (SureButton)_go.Child!;
    public TextBox? EnvironmentName => _name;
    public TextBox NewTitle => _title;
    public string Why => _why.Text ?? "";
    public Chooser? List { get; private set; }

    /// <summary>Shows it, and gives what the person agreed to, or null when they didn't.</summary>
    public static Task<Agreement?> ShowAsync(IFrame frame, IWorkspace workspace, ChangesetChoice? current, string? why)
    {
        var card = new AgreeCard(frame, workspace, current, why);
        frame.Overlays.Show(Overlays.Card(card, 640).Named($"Edit in {workspace.Environment.Name}"), card._cancel);
        (card._name ?? (Control)card._cancel).Focus(NavigationMethod.Tab);
        return card._done.Task;
    }

    private AgreeCard(IFrame frame, IWorkspace workspace, ChangesetChoice? current, string? why)
    {
        (_frame, _workspace, _guard) = (frame, workspace, new(() => frame.KeyRepeats));
        _chosen = current is { State: "open" } ? current : null;
        _title.Text = EditTarget.NewTitle;
        _titleFrame = Framed(_title);
        _title.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { Button(); } };
        var place = Danger.Of(workspace.EnvironmentKind, workspace.Environment);
        var asks = Consents.For(workspace.EnvironmentKind, workspace.Environment.Url, new Operation("entries.update", "", Core.Effect.Write, []));
        AutomationProperties.SetLiveSetting(_why, AutomationLiveSetting.Assertive);
        _why.IsVisible = false;
        var body = Ui.Down(12);
        if (why is not null) { body.Children.Add(Ui.Box(Ui.Text($"{why} Your text is still here.", 13, Ui.Ink, wrap: true), Ui.WarnSoft, new(10, 6))); }
        body.Children.Add(Ui.Down(5, Ui.Text("The changeset your edits go to", 12.5, Ui.Ink3), _where));
        body.Children.Add(Ui.Selectable("From now on each save goes into it without another question. That ends when you choose another changeset or sign in again, and after an hour without a save.", 13.5, Ui.Ink));
        body.Children.Add(Ui.Selectable("Nothing goes live before the changeset is published. Others can see your edits in it, and whoever publishes it publishes them. The host may tell other systems of each save.", 13, Ui.Ink2));
        if (asks == Consent.Name)
        {
            _name = Ui.Input($"Type {workspace.Environment.Name} to agree", "", mono: true, 14);
            _name.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { Say(null); Agree.Tell(); } };
            var ask = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { Ui.Text("To agree, type the environment's name:", 13.5), Ui.Selectable(workspace.Environment.Name, 14, Ui.Ink, mono: true), Framed(_name, 220) } };
            foreach (var part in ask.Children) { part.VerticalAlignment = VerticalAlignment.Center; }
            body.Children.Add(ask);
        }
        _cancel = Ui.Button("Cancel", () => frame.Overlays.Close());
        body.Children.Add(new WrapPanel { ItemSpacing = 10, LineSpacing = 6, Children = { _go, _cancel, Ui.Text(asks == Consent.Name ? "Then click. No key does it." : "Only a click does it.", 12.5, Ui.Ink3) } });
        body.Children.Add(_why);
        Content = Ui.Cells("*", "Auto,Auto", new Border { Child = place.Band(workspace.Actor, "Choose where your edits go. Nothing is changed yet."), CornerRadius = new(9, 9, 0, 0), ClipToBounds = true }.At(), Ui.Box(body, padding: new(18, 14)).At(0, 1));
        Where();
        DetachedFromVisualTree += (_, _) => { _gone.Cancel(); _done.TrySetResult(null); };
        _ = ReadAsync();
    }

    private static Border Framed(Control child, double width = double.NaN)
    {
        var frame = new Border { Child = child, Background = Ui.Surface, BorderBrush = Ui.LineStrong, BorderThickness = new(1.5), CornerRadius = new(5), Padding = new(9, 2), Width = width };
        frame.GotFocus += (_, _) => frame.BorderBrush = Ui.Accent;
        frame.LostFocus += (_, _) => frame.BorderBrush = Ui.LineStrong;
        return frame;
    }

    private void Say(string? why) { (_why.Text, _why.IsVisible) = (why, why is not null); }

    /// <summary>The changesets that are open. The person's last one is chosen, or the one they made for this, when nothing was chosen before.</summary>
    private async Task ReadAsync()
    {
        try
        {
            _found = await Task.Run(() => _workspace.ChangesetsAsync(_gone.Token));
            if (_gone.IsCancellationRequested) { return; }
            _frame.Update();
            var open = _found.Items.Where(c => c.State == "open").ToList();
            var last = _frame.Settings.Host(_workspace.Environment.Url).Changeset;
            // One that ended since isn't offered again.
            var before = _chosen is { } c ? open.Find(o => o.Id == c.Id) : null;
            if (!_touched) { _chosen = before ?? open.Find(o => o.Id.ToString() == last) ?? open.Find(o => o.UsedByCli) ?? open.Find(o => o is { Mine: true, Title: EditTarget.NewTitle }); }
            if (List is { } list) { list.Fill(keep: true); } else { Where(); }
        }
        catch (Exception e)
        {
            if (_gone.IsCancellationRequested) { return; }
            if (e is DevToolsException { Failure: Failure.NotSignedIn } known) { _frame.Overlays.Close(); _frame.SignedOut(known); return; }
            Say($"The changesets couldn't be read: {e.Message}");
        }
    }

    private void Where()
    {
        List = null;
        // The same box again, so it has to be let go of first.
        (_titleFrame.Parent as Panel)?.Children.Remove(_titleFrame);
        var other = Ui.Button(_chosen is null ? "Choose one that is open" : "Choose another", Choose);
        if (_chosen is { } c)
        {
            var name = Ui.Down(1, Ui.Text(Changesets.Name(c.Title), 15, weight: FontWeight.SemiBold), Ui.Text(string.Join(", ", new[] { c.State, c.Owner, c.UsedByCli ? "used by aronia" : "" }.Where(t => t.Length > 0)), 12.5, Ui.Ink3));
            _where.Child = Ui.Cells("Auto,*,Auto", "Auto", Ui.Icon(Ui.Layers, Ui.SoftInk, 18).Margin(0, 0, 10).At(), name.At(1), other.Margin(10).At(2));
        }
        else
        {
            _where.Child = Ui.Cells("*,Auto", "Auto,Auto", _titleFrame.At(), other.Margin(10).At(1), Ui.Text(_found is null ? "Reading the open changesets" : "A new changeset with this title is made when you agree.", 12.5, Ui.Ink3).Margin(0, 4).At(0, 1));
        }
        Button();
    }

    private void Choose()
    {
        _touched = true;
        List = new Chooser("Find a changeset", "Find an open changeset", "No open changeset fits.", text =>
        {
            var open = (_found?.Items ?? []).Where(c => c.State == "open").OrderByDescending(c => c.Mine);
            var twins = open.GroupBy(c => Changesets.Name(c.Title)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            var all = open.Select(c => new Choice(Changesets.Name(c.Title), (twins.Contains(Changesets.Name(c.Title)) ? $"id …{c.Id.ToString()[^6..]}, " : "") + c.Owner, c.Mine ? "yours" : null, () => Take(c), Ui.Layers));
            return new[] { new Choice("New changeset", null, null, () => Take(null), Ui.Entry) }.Concat(Chooser.Matching(all, text));
        });
        // Escape goes back to the card, and not out of it.
        List.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Where(); _cancel.Focus(NavigationMethod.Tab); } }, RoutingStrategies.Tunnel);
        _where.Child = new Border { Child = List, BorderBrush = Ui.LineStrong, BorderThickness = new(1), CornerRadius = new(6), MaxHeight = 260 };
        Button();
        List.UpdateLayout();
        List.Box.Focus(NavigationMethod.Tab);
    }

    private void Take(ChangesetChoice? c)
    {
        _chosen = c;
        Where();
        if (c is null) { _title.Focus(NavigationMethod.Tab); _title.SelectAll(); } else { (_name ?? (Control)_cancel).Focus(NavigationMethod.Tab); }
    }

    private void Button()
    {
        var name = _chosen is { } c ? Changesets.Name(c.Title) : null;
        var production = Danger.Of(_workspace.EnvironmentKind, _workspace.Environment).Production;
        _go.Child = new SureButton(name is null ? "Make it and edit in it" : $"Edit in {name}", _guard, keys: false, alarm: production, () => _ = GoAsync(), Say)
        {
            Missing = () => _working ? "Wait for the host's answer." : List is not null ? "Choose a changeset first."
                : _chosen is null && string.IsNullOrWhiteSpace(_title.Text) ? "Give the new changeset a title."
                : _name is not null && !string.Equals(_name.Text, _workspace.Environment.Name, StringComparison.Ordinal) ? $"Type {_workspace.Environment.Name} first, exactly as it is written." : null,
        };
    }

    private async Task GoAsync()
    {
        var (typed, title, ct) = (_name?.Text, (_title.Text ?? "").Trim(), _gone.Token);
        _working = true;
        Say(null);
        Agree.Tell();
        try
        {
            var id = _chosen?.Id ?? (_made is { } made && made.Title == title ? made.Id : null);
            if (id is null)
            {
                // The same review again when its answer was lost, so that there aren't two.
                var review = _making is { } earlier && _asked == title ? earlier : await Task.Run(() => _workspace.CheckAsync(new("changesets.create", $$"""{"title":{{JsonEdit.Text(title).GetRawText()}}}"""), ct), ct);
                (_making, _asked) = (review, title);
                var outcome = await Task.Run(() => _workspace.RunAsync(review, typed, ct), ct);
                if (outcome is not Outcome.Unknown) { _making = null; }
                switch (outcome)
                {
                    case Outcome.Done done:
                        using (var json = JsonDocument.Parse(done.Answer.Json)) { id = json.RootElement.GetProperty("id").GetGuid(); }
                        _made = (title, id.Value);
                        break;
                    case Outcome.Refused refused: Say(refused.Problem.Message); return;
                    case Outcome.Stale stale: Say(stale.Message); return;
                    case Outcome.Unknown unknown: Say($"{unknown.Message} The changeset may have been made. Click again to ask for it, which doesn't make two."); return;
                }
            }
            var target = await Task.Run(() => _workspace.EditAsync(id, typed, ct), ct);
            if (_gone.IsCancellationRequested) { return; }
            _done.TrySetResult(new(target, typed));
            _frame.Overlays.Close();
        }
        catch (Exception e)
        {
            if (_gone.IsCancellationRequested) { return; }
            if (e is DevToolsException { Failure: Failure.NotSignedIn } known) { _frame.Overlays.Close(); _frame.SignedOut(known); return; }
            Say(e is DevToolsException { Hint: { } hint } && hint != e.Message ? $"{e.Message} {hint}" : e.Message);
        }
        finally
        {
            _working = false;
            Agree.Tell();
        }
    }

    private string? _asked;
}
