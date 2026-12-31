using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>Where the work on an operation has come to.</summary>
public enum Stage { Input, Checking, Review, Sending, Outcome }

/// <summary>One operation that a person works on: what is typed, the review, and what came of it. Each operation keeps its own until the environment changes.</summary>
public sealed class Work(Operation operation)
{
    /// <summary>The operation as the list has it. The draft may have a job's own fields too.</summary>
    public Operation Operation => operation;
    public Draft Draft { get; } = new(operation);
    public Stage Stage { get; set; }
    public Review? Review { get; set; }
    /// <summary>What the person typed to agree, which asking again needs too.</summary>
    public string? Typed { get; set; }
    /// <summary>Whether an earlier sending had no answer, so that a refusal now doesn't mean that nothing was changed.</summary>
    public bool Doubt { get; set; }
    /// <summary>Why the last check didn't come through, when it isn't about a field.</summary>
    public DevToolsException? Problem { get; set; }
    /// <summary>Goes up with every check and every edit, so that an answer to an older question is dropped.</summary>
    public int Round { get; set; }
    /// <summary>Ends the waiting for a call that is sent, and not the call.</summary>
    public CancellationTokenSource? Waiting { get; set; }
    /// <summary>The pull that is sent, step by step. Null for a call that is one step.</summary>
    public Steps? Steps { get; set; }
    /// <summary>Whether any step of a pull was done under this review. Then something was changed, whatever the next step gives.</summary>
    public bool Moved { get; set; }
    /// <summary>The required values that the draft's operation was last asked for with.</summary>
    public string? Shaped { get; set; }
    /// <summary>How far the reading of a file has come, while it is checked.</summary>
    public string? Progress { get; set; }
    /// <summary>What the file of an upload is for, when it isn't for a new entry.</summary>
    public FileUse? Use { get; set; }
    /// <summary>The sending, which ends with its outcome. Null when a file was stopped before its end.</summary>
    public Task<Outcome?>? Running { get; set; }
    /// <summary>The page that is shown. It is kept, so coming back finds it as it was.</summary>
    public Control? Page { get; set; }
}

/// <summary>A field that waits for a file to be uploaded.</summary>
/// <param name="For">What it is for, as in "To replace the file of ...".</param>
/// <param name="AssetKind">What the field's type holds, as <see cref="TypeInfo.AssetKind"/>.</param>
/// <param name="Take">Gets the file when the host has it, and gives a sentence that tells the person what came of it.</param>
public sealed record FileUse(string For, string? AssetKind, Func<HostFile, string> Take);

/// <summary>
/// What a pull or a file says while it is sent, and the wish to stop it. A file stops at once. A pull stops after the step that is on its way, because only then is it known what was done.
/// The writer looks at the token right after it has told of a step, so that is when it is cancelled.
/// </summary>
/// <param name="atOnce">Whether it can be stopped in the middle.</param>
public sealed class Steps(CancellationTokenSource waiting, bool atOnce = false) : IProgress<string>
{
    private volatile bool _stopping, _moved;
    private volatile string? _latest;

    public bool Stopping => _stopping;
    public bool Moved => _moved;
    public string? Latest => _latest;
    /// <summary>There is something else to show. Raised on the window's thread.</summary>
    public event Action? Changed;

    public void Stop() { _stopping = true; if (atOnce) { waiting.Cancel(); } Changed?.Invoke(); }

    public void Report(string value)
    {
        (_latest, _moved) = (value, true);
        if (_stopping) { waiting.Cancel(); }
        Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }
}

/// <summary>Every operation of the host: a list to find one in, and beside it the operation's form, its review and what came of it.</summary>
public sealed class OperationsPlace : IPlace, IFormHelp, IWorkHelp
{
    /// <summary>With less room than this, the list and the work take turns.</summary>
    private const double Wide = 900;
    private readonly IFrame _frame;
    private readonly TextBox _box;
    private readonly OperationList _list = new();
    private readonly TextBlock _count = Ui.Text("", 12.5, Ui.Ink3);
    private readonly Border _over = new() { IsVisible = false, Background = Ui.Surface }, _side;
    private readonly Decorator _page = new();
    // Which way a pull goes. The review's own band names only the environment that is written to.
    private readonly TextBlock _way = Ui.Text("", 14, weight: Avalonia.Media.FontWeight.SemiBold);
    private readonly Border _ways;
    private readonly Grid _view, _open;
    private readonly List<Command> _commands;
    private readonly Dictionary<string, Work> _works = [];
    private readonly DispatcherTimer _rest, _settled;

    private IWorkspace? _workspace;
    private Task<IReadOnlyList<Operation>>? _reading;
    private IReadOnlyList<Operation> _all = [];
    private Work? _work;
    // A call that came before the list was read.
    private OperationCall? _wanted;
    private bool _reviewed;
    private Operation? _next;
    // The names that this host pulls from, once they are read.
    private IReadOnlyList<string> _sources = [];

    public string Title => "Operations";
    public string Icon => Ui.Server;
    public bool NeedsEnvironment => true;
    public Control View => _view;
    public Control? Side => null;
    public string? Subject => _work is null ? Title : _work.Operation.Name;
    public bool CanGoBack => false;
    public IEnumerable<Command> Commands => _commands;
    public OperationList List => _list;
    public TextBox Box => _box;
    public Work? Work => _work;
    public FormPage? Form => _page.Child as FormPage;
    public ReviewView? Review => _page.Child as ReviewView;
    public OutcomeView? Outcome => _page.Child as OutcomeView;
    public Notice? Notice => (_over.IsVisible ? _over.Child : _page.Child) as Notice;
    /// <summary>Every operation the host has, once they are read.</summary>
    public IReadOnlyList<Operation> All => _all;
    /// <summary>Whether the work covers the list, in a narrow window.</summary>
    public bool Folded { get; private set; }
    Overlays IFormHelp.Overlays => _frame.Overlays;

    public OperationsPlace(IFrame frame)
    {
        _frame = frame;
        _box = Ui.Input("Find an operation", "Find an operation", mono: false, 15);
        _box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { Fill(); } };
        _box.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None) { return; }
            if (e.Key == Key.Enter && (_list.Selected ?? _list.Shown.FirstOrDefault()) is { } o) { e.Handled = true; _list.Mark(o.Name); Choose(o, true); }
            else if (e.Key is Key.Down or Key.Escape) { e.Handled = true; ToList(); }
        }, RoutingStrategies.Tunnel);
        var line = Ui.Box(Ui.Cells("Auto,*,Auto", "Auto", Ui.Icon(Ui.Search, Ui.Accent, 17).At(), _box.Margin(9).At(1), _count.Margin(8).At(2)), Ui.Surface, new(14, 6, 12, 6), new(0, 0, 0, 1));
        _box.GotFocus += (_, _) => line.BorderBrush = Ui.Accent;
        _box.LostFocus += (_, _) => line.BorderBrush = Ui.Line;
        _side = Ui.Box(Ui.Cells("*", "Auto,*", line.At(), _list.At(0, 1)), Ui.Surface, border: new(0, 0, 1, 0));

        // Holding an arrow key down goes past operations that nobody wants to see the form of.
        _rest = new(Drawer.Pause, DispatcherPriority.Background, (_, _) => { _rest!.Stop(); if (_next is { } o) { _next = null; Choose(o, false); } });
        _rest.Stop();
        _settled = new(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => { _settled!.Stop(); if (_work is { } w) { _ = ShapeAsync(w); } });
        _settled.Stop();
        _list.Chosen += o => { if (_view!.Bounds.Width >= Wide) { _next = o; _rest.Stop(); _rest.Start(); } };
        _list.Opened += (o, key) => { _next = null; _rest.Stop(); Choose(o, key || _view!.Bounds.Width < Wide); };

        _ways = Ui.Box(_way, Ui.Raised, new(16, 8), new(0, 0, 0, 1));
        _ways.IsVisible = false;
        _open = Ui.Cells("*", "Auto,*", _ways.At(), _page.At(0, 1));
        _view = Ui.Cells("Auto,*", "*", _side.At(), _open.At(1), _over.At(0, 0, 2));
        _view.SizeChanged += (_, _) => Lay();
        _view.AddHandler(InputElement.KeyDownEvent, OnEscape);

        bool Open() => _workspace is not null;
        bool Typing() => _work is { Stage: Stage.Input } && Form is not null;
        _commands =
        [
            new("Operations", "Find an operation", "Ctrl+L, Ctrl+K", () => { Folded = false; Lay(); _box.Focus(); _box.SelectAll(); }, Open),
            new("Operations", "Open the operation, or go into its form", "Enter", null),
            new("Operations", "Check the input, or read", "Ctrl+Enter", () => _ = CheckAsync(_work!), Typing),
            new("Operations", "Choose or find a value for the field", "Down", null),
            new("Operations", "The input as fields or as JSON", "Ctrl+J", () => Form!.Turn(), Typing),
            new("Operations", "Fill in an example", "Ctrl+T", () => Form!.ShowExamples(), () => Typing() && _work!.Operation.Examples.Count > 0),
            new("Operations", "Agree to a review, on this machine only", "Enter", null),
            new("Operations", "Back to the input, and then to the list", "Escape", null),
            new("Operations", "Read the operations again", "F5, Ctrl+R", () => { if (_over.IsVisible) { _ = ReadAsync(); } }, () => Open() && _over.IsVisible),
        ];
        Lay();
    }

    // The environment.

    public void Enter(IWorkspace? workspace)
    {
        // The result of a call that is still on its way would show under another environment's name. A file is stopped, and says itself what became of it.
        if (_workspace is { } left && _works.Values.FirstOrDefault(w => w is { Stage: Stage.Sending, Review: { Upload: null } }) is { } sent) { _frame.Say($"{sent.Operation.Name} was still being sent to {left.Environment.Name}. It may have been carried out."); }
        foreach (var work in _works.Values) { work.Round++; work.Waiting?.Cancel(); }
        _works.Clear();
        _rest.Stop();
        _settled.Stop();
        (_workspace, _reading, _all, _work, _wanted, _next, _page.Child, Folded, _sources, _ways.IsVisible) = (workspace, null, [], null, null, null, null, false, [], false);
        _list.Show([], []);
        _read = null;
        if (workspace is not null) { _ = ReadAsync(); }
    }

    /// <summary>Reads the list. The palette asks for it too, and one question is enough for both.</summary>
    public Task ReadAsync() => _read is { IsCompleted: false } ? _read : _read = ReadOnceAsync();
    // Until the list is kept, and not only until the host has answered.
    private Task? _read;

    private async Task ReadOnceAsync()
    {
        if (_workspace is not { } workspace) { return; }
        if (_all.Count > 0) { return; }
        Cover(new Notice("Reading the operations", null));
        try
        {
            var all = await (_reading = Task.Run(() => workspace.OperationsAsync(CancellationToken.None)));
            if (workspace != _workspace) { return; }
            _all = [.. all.OrderBy(Inputs.Group, StringComparer.Ordinal).ThenBy(o => o.Name, StringComparer.Ordinal)];
            Cover(_all.Count == 0 ? new Notice("This host has no operations", null) : null);
            Fill();
            if (_wanted is { } call) { _wanted = null; Open(call, review: _reviewed); } else { Blank(); }
        }
        catch (Exception e)
        {
            if (workspace != _workspace || Lost(e)) { return; }
            var text = e is DevToolsException { Hint: { } hint } && hint != e.Message ? $"{e.Message}\n{hint}" : e.Message;
            Cover(new Notice("The operations can't be read", text, Ui.Button("Try again", () => _ = ReadAsync(), true)));
        }
        _frame.Update();
    }

    private void Cover(Notice? notice) => (_over.Child, _over.IsVisible) = (notice, notice is not null);

    public void Focus()
    {
        // What was pressed to get here isn't an answer to what is shown here.
        Review?.Back();
        Outcome?.Back();
        if (_work is null || (!Folded && !_page.IsKeyboardFocusWithin && _work.Stage == Stage.Input)) { ToList(); } else { Into(); }
    }

    /// <summary>What was written here is known here, so there is nothing to read again.</summary>
    public void Renew() { }

    // The list.

    private void Fill()
    {
        var words = (_box.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Has(string text) => words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        List<Operation> named = [.. _all.Where(o => Has(o.Name))];
        List<Operation> others = words.Length == 0 ? [] : [.. _all.Where(o => !Has(o.Name) && Has($"{o.Name} {o.Summary} {Inputs.Word(o)}"))];
        _list.Show(named, others);
        _count.Text = words.Length == 0 ? $"{_all.Count:N0}" : named.Count + others.Count == 0 ? "none fits" : $"{named.Count + others.Count:N0} of {_all.Count:N0}";
    }

    private void ToList()
    {
        Folded = false;
        Lay();
        if (_all.Count == 0) { _box.Focus(); return; }
        _list.Mark(_list.Selected?.Name ?? _work?.Operation.Name ?? _list.Shown.FirstOrDefault()?.Name);
        _list.Surface.Focus(NavigationMethod.Directional);
    }

    private void Lay()
    {
        var wide = _view.Bounds.Width >= Wide || _view.Bounds.Width == 0;
        _side.Width = wide ? Math.Clamp(_view.Bounds.Width * .32, 320, 460) : Math.Max(0, _view.Bounds.Width);
        (_side.IsVisible, _open.IsVisible) = (wide || !Folded, wide || Folded);
        _side.BorderThickness = new(0, 0, wide ? 1 : 0, 0);
        Form?.Lay(!wide);
    }

    private void Blank() { if (_work is null) { _page.Child = new Notice("Choose an operation", "It opens with its form. Nothing is sent before you say so, and what writes has a review first."); } }

    // One operation.

    /// <summary>Opens a call from elsewhere: filled in when it writes, and answered at once when it only reads and nothing is missing.</summary>
    /// <param name="review">Goes on to the review of a call that writes, when nothing is missing.</param>
    public void Open(OperationCall call, bool form = false, bool review = false)
    {
        if (_all.Count == 0) { (_wanted, _reviewed) = (call, review); if (_reading is { IsCompleted: true } or null) { _ = ReadAsync(); } return; }
        if (_all.FirstOrDefault(o => o.Name == call.Operation) is not { } operation) { _frame.Say($"This host has no operation {call.Operation}"); return; }
        var work = Of(operation);
        _list.Mark(operation.Name);
        if (work.Stage == Stage.Sending) { Show(work); Into(); _frame.Say($"{operation.Name} is still being sent, so its form stays as it is"); return; }
        if (work.Page is OutcomeView shown && !shown.Leaves()) { Show(work); Into(); return; }
        work.Round++;
        (work.Stage, work.Page, work.Review, work.Problem) = (Stage.Input, null, null, null);
        if (work.Draft.Kept != call.Json) { work.Draft.Fill(call.Json); }
        Show(work);
        Into();
        _ = ShapeAsync(work);
        if (!form && operation is { Effect: Effect.Read, Blocked: null, GivesFile: false } && work.Draft.Stops.Count == 0) { _ = CheckAsync(work); }
        else if (review && operation.Blocked is null && work.Draft.Stops.Count == 0) { _ = CheckAsync(work); }
    }

    /// <summary>Opens an operation as the list does, with what was typed for it before.</summary>
    public void Open(Operation operation) { _list.Mark(operation.Name); Choose(operation, true); }

    /// <summary>What to open again after signing in: the input as it is typed.</summary>
    public OperationCall? Kept => _work is { } w ? new(w.Operation.Name, w.Draft.Kept) : _wanted;

    private Work Of(Operation operation) => _works.TryGetValue(operation.Name, out var work) ? work : _works[operation.Name] = new(operation);

    /// <param name="into">Whether the keyboard goes on into it.</param>
    private void Choose(Operation operation, bool into)
    {
        var work = Of(operation);
        if (into) { Folded = true; }
        Show(work);
        if (into) { Lay(); Into(); }
        // With nothing to fill in, there is nothing to wait for either.
        if (into && operation is { Effect: Effect.Read, Blocked: null, GivesFile: false, Inputs.Count: 0 } && work.Stage == Stage.Input) { _ = CheckAsync(work); }
    }

    private void Into()
    {
        Folded = true;
        Lay();
        _page.UpdateLayout();
        switch (_page.Child) { case FormPage f: f.Enter(); break; case ReviewView r: r.Enter(); break; case OutcomeView o: o.Enter(); break; case Notice n: Stops.In(n).FirstOrDefault()?.Focus(); break; }
    }

    /// <summary>Shows the page that the work has come to, and makes it the first time.</summary>
    private void Show(Work work)
    {
        _work = work;
        _page.Child = work.Page ??= work.Stage switch
        {
            Stage.Review => new ReviewView(work.Review!, this, work.Doubt, typed => Send(work, typed), () => Edit(work), () => { Edit(work, false); _ = CheckAsync(work); }, known: Known(work)),
            Stage.Sending => Sending(work),
            _ => new FormPage(work, this, () => _ = CheckAsync(work), () => Stop(work), ToList, _frame.SignInWithAdmin),
        };
        var way = work.Use is { } use ? use.For : work.Stage is Stage.Review or Stage.Sending && SyncPull.Is(work.Operation) && work.Review is { } pull ? Way(pull) : null;
        (_ways.IsVisible, _way.Text) = (way is not null, way);
        Lay();
        _frame.Update();
    }

    /// <summary>The work has come to another page. The person sees it when they look at this operation, and isn't taken away from another one.</summary>
    private void Turn(Work work, Stage stage, Control? page = null)
    {
        (work.Stage, work.Page) = (stage, page);
        if (_work != work) { return; }
        var inside = _page.IsKeyboardFocusWithin || TopLevel.GetTopLevel(_view)?.FocusManager?.GetFocusedElement() is null or TopLevel;
        Show(work);
        if (inside && _view.IsEffectivelyVisible && !_frame.Overlays.Open) { Into(); }
    }

    // The input.

    /// <summary>Goes back to the input, which ends a review.</summary>
    private void Edit(Work work, bool show = true)
    {
        work.Round++;
        (work.Stage, work.Page, work.Review) = (Stage.Input, null, null);
        if (show) { Turn(work, Stage.Input); if (_work == work) { Into(); } }
    }

    public void Edited()
    {
        if (_work is not { } work) { return; }
        // An answer to a check of the old input isn't about this one.
        if (work.Stage == Stage.Checking) { work.Waiting?.Cancel(); work.Round++; work.Stage = Stage.Input; }
        work.Problem = null;
        Form?.Tell();
        _settled.Stop();
        _settled.Start();
    }

    private void Stop(Work work) { if (work.Stage == Stage.Checking) { work.Waiting?.Cancel(); work.Round++; work.Stage = Stage.Input; Form?.Tell(); Into(); } }

    /// <summary>What an operation takes may depend on what it requires, as a job's own input does on the job. The host side is asked again when that is another.</summary>
    private async Task ShapeAsync(Work work)
    {
        if (_workspace is not { } workspace || work.Draft.Text is not null) { return; }
        var required = string.Join('\n', work.Operation.Inputs.Where(i => i.Required).Select(i => work.Draft.Get([i.Key])?.GetRawText()));
        if (required.Trim().Length == 0 || work.Draft.Stops.Any(e => work.Operation.Inputs.Any(i => i.Required && e.Pointer == "/" + i.Key)) || work.Shaped == required) { return; }
        work.Shaped = required;
        try
        {
            var call = new OperationCall(work.Operation.Name, work.Draft.Form.Json);
            var now = Sourced(await Task.Run(() => workspace.OperationAsync(call, CancellationToken.None)));
            if (workspace != _workspace || work.Shaped != required || work.Draft.Text is not null) { return; }
            if (now.Inputs.Count == work.Draft.Operation.Inputs.Count && now.Inputs.SequenceEqual(work.Draft.Operation.Inputs)) { return; }
            work.Draft.Use(now);
            (work.Page as FormPage)?.Fields.Build();
        }
        catch (Exception e)
        {
            if (workspace != _workspace || Lost(e)) { return; }
            // The next edit asks again. The input can be written as JSON until then.
            work.Shaped = null;
            _frame.Say($"What {work.Operation.Name} takes for this input can't be read: {e.Message}");
        }
    }

    // Checking, reading and sending.

    private async Task CheckAsync(Work work)
    {
        if (_workspace is not { } workspace || work.Stage != Stage.Input || work.Operation.Blocked is not null) { return; }
        work.Draft.Tried = true;
        work.Problem = null;
        if (work.Draft.Stops.Count > 0) { var page = work.Page as FormPage; page?.Tell(); page?.Fields.Tell(); page?.Fields.GoWrong(); return; }
        work.Draft.Found([]);
        var (round, call) = (++work.Round, new OperationCall(work.Operation.Name, work.Draft.Json));
        (work.Stage, work.Progress) = (Stage.Checking, null);
        var waiting = work.Waiting = new();
        (work.Page as FormPage)?.Tell();
        if (work.Operation.GivesFile) { await SaveAsAsync(work, workspace, call, waiting); return; }
        try
        {
            if (work.Operation.Effect == Effect.Read)
            {
                var (answer, next) = await Task.Run(async () => { var a = await workspace.ReadAsync(call, CancellationToken.None); return (a, Next(work.Draft.Operation, a)); });
                if (workspace != _workspace || round != work.Round) { return; }
                Turn(work, Stage.Outcome, OutcomeView.Read(this, work.Operation, answer, () => Edit(work), () => { Edit(work, false); _ = CheckAsync(work); },
                    next is null ? null : () => { Edit(work, false); work.Draft.Set(["cursor"], JsonEdit.Text(next)); _ = CheckAsync(work); }));
            }
            else
            {
                var review = await Task.Run(() => IsUpload(work) ? workspace.CheckUploadAsync(FileOf(call), waiting.Token, new Reading(this, work, round)) : workspace.CheckAsync(call, CancellationToken.None));
                if (workspace != _workspace || round != work.Round) { return; }
                if (work.Use is { } use && review.Upload is { } file && !HostFiles.Fits(use.AssetKind, (review.Known?.MediaType ?? file.MediaType)))
                {
                    work.Stage = Stage.Input;
                    var kind = use.AssetKind is "image" ? "an image" : use.AssetKind is "audio" ? "a sound" : "a video";
                    Found(work, new DevToolsException(Failure.Refused, $"This field takes {kind}, and the file is {file.MediaType}. Nothing was sent."));
                    return;
                }
                (work.Review, work.Moved) = (review, false);
                Turn(work, Stage.Review);
            }
        }
        catch (Exception e)
        {
            if (workspace != _workspace) { return; }
            var problem = e as DevToolsException ?? new(Failure.Unexpected, e.Message);
            if (problem.MayHaveRun)
            {
                // This must be told whatever the person has done since, because something may be changed.
                (work.Doubt, work.Review) = (true, null);
                work.Round++;
                _frame.Written();
                Turn(work, Stage.Outcome, OutcomeView.MayHaveRun(this, call, workspace.Environment.Name, problem, () => Edit(work)));
                return;
            }
            if (round != work.Round || Lost(problem)) { return; }
            work.Stage = Stage.Input;
            Found(work, problem);
        }
        finally { _frame.Update(); }
    }

    // Files.

    /// <summary>The upload that is being sent.</summary>
    public Work? Uploading => _works.Values.FirstOrDefault(w => w is { Stage: Stage.Sending, Review.Upload: not null });

    /// <summary>The field that waits for a file, when that is what is shown.</summary>
    public FileUse? Awaits => _work is { } work && IsUpload(work) ? work.Use : null;

    /// <summary>What is known of a file whose environment was left.</summary>
    /// <param name="outcome">Null when it was stopped before its end.</param>
    public static string Became(Review review, Outcome? outcome) 
    {
        var (file, host) = (review.Upload!.Name, review.Environment.Name);
        return outcome switch
        {
            null => $"{file} wasn't sent to its end, so {host} has kept nothing of it.",
            Core.Outcome.Done => $"{file} is uploaded to {host}.",
            Core.Outcome.Unknown => $"{file} may be uploaded to {host}. The host removes it after a day when no entry has it.",
            _ => $"{file} wasn't uploaded to {host}.",
        };
    }

    private static bool IsUpload(Work work) => work.Operation.Name == HostFiles.Upload;
    private static string FileOf(OperationCall call) => JsonEdit.TryRead(call.Json, out var json, out _) && JsonEdit.Step(json, HostFiles.Input) is { ValueKind: System.Text.Json.JsonValueKind.String } path ? path.GetString()! : "";

    /// <summary>Shows how far a file has been read, beside the form's button.</summary>
    private sealed class Reading(OperationsPlace place, Work work, int round) : IProgress<string>
    {
        public void Report(string value) => Dispatcher.UIThread.Post(() => { if (work.Round == round && work.Stage == Stage.Checking) { work.Progress = value; if (place._work == work) { place.Form?.Tell(); } } });
    }

    /// <summary>Checks a file for an upload, as if its path had been typed in the form.</summary>
    /// <param name="use">What waits for the file. Null makes a new entry of it.</param>
    public async Task UploadAsync(string path, FileUse? use = null)
    {
        await ReadAsync();
        if (_workspace is null || _all.Count == 0) { return; }
        if (_all.FirstOrDefault(o => o.Name == HostFiles.Upload) is not { } operation) { _frame.Say("This host takes no files"); return; }
        var work = Of(operation);
        _list.Mark(operation.Name);
        if (work.Stage == Stage.Sending) { Show(work); Into(); _frame.Say("Another file is still being sent. Wait for it, or stop it."); return; }
        work.Waiting?.Cancel();
        work.Round++;
        (work.Stage, work.Page, work.Review, work.Problem, work.Use) = (Stage.Input, null, null, null, use);
        work.Draft.Fill($"{{{JsonEdit.Text(HostFiles.Input).GetRawText()}:{JsonEdit.Text(path).GetRawText()}}}");
        Show(work);
        Into();
        await CheckAsync(work);
    }

    /// <summary>What to do with a file that needn't be sent.</summary>
    private (string, Action)? Known(Work work)
    {
        if (work.Review?.Known is not { } file) { return null; }
        if (work.Use is { } use) { return ("Use this file", () => Give(work, use, file)); }
        return Uses(file) is [var first, ..] ? first : null;
    }

    private void Give(Work work, FileUse use, HostFile file)
    {
        var shown = _work == work && _view.IsEffectivelyVisible;
        Edit(work, false);
        work.Use = null;
        // It is shown when the person comes here again, as an empty form.
        work.Draft.Take("{}");
        Show(work);
        var told = use.Take(file);
        if (shown) { _frame.Return(); }
        _frame.Say(told);
    }

    /// <summary>A button for each type of asset that can have the file.</summary>
    private List<(string Label, Action Run)> Uses(HostFile file) =>
        _workspace is { } workspace && _all.Any(o => o is { Name: "entries.create", Blocked: null })
            ? [.. HostFiles.TypesFor(workspace.Types, file.MediaType).Where(t => t.New.WhyNot is null).Take(4).Select(t => ($"New {t.Label}", (Action)(() => _frame.New(t, file))))] : [];

    /// <summary>Asks what the file is, then the person where to save it, and saves it there.</summary>
    private async Task SaveAsAsync(Work work, IWorkspace workspace, OperationCall call, CancellationTokenSource waiting)
    {
        var round = work.Round;
        bool Left() => workspace != _workspace || round != work.Round;
        try
        {
            var about = await Task.Run(() => workspace.FileAsync(call, waiting.Token));
            if (Left()) { return; }
            var path = await _frame.PickSaveAsync(about.Name);
            if (Left()) { return; }
            if (path is null) { work.Stage = Stage.Input; (work.Page as FormPage)?.Tell(); return; }
            // The system's own question came before the path did, so a file that is there now is one that the person agreed to replace.
            var replace = File.Exists(path);
            var steps = work.Steps = new Steps(waiting, atOnce: true);
            Turn(work, Stage.Sending);
            var saved = await Task.Run(() => workspace.SaveFileAsync(call, path, replace, waiting.Token, steps));
            if (workspace != _workspace) { return; }
            Turn(work, Stage.Outcome, OutcomeView.Saved(this, work.Operation, saved, () => Edit(work)));
            if (_work != work || !_view.IsEffectivelyVisible) { _frame.Say($"{saved.Name} is saved"); }
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested)
        {
            if (Left()) { return; }
            Edit(work);
            _frame.Say("It was stopped, and nothing was saved.");
        }
        catch (Exception e)
        {
            if (Left() || Lost(e)) { return; }
            Turn(work, Stage.Input);
            Found(work, e as DevToolsException ?? new(Failure.Unexpected, e.Message));
        }
        finally { _frame.Update(); }
    }

    /// <summary>What the host said is told at the fields it is about, and the rest beside the button.</summary>
    private void Found(Work work, DevToolsException problem)
    {
        work.Draft.Found(problem.Errors);
        work.Problem = problem;
        if (work.Page is not FormPage page) { return; }
        page.Fields.Build();
        page.Tell();
        if (_work == work && _view.IsEffectivelyVisible && problem.Errors.Count > 0) { page.Fields.GoWrong(); }
    }

    /// <summary>Where the next page of an answer starts, when the operation can be asked for one.</summary>
    private static string? Next(Operation operation, RecordDetail answer) =>
        operation.Inputs.Any(i => i.Key == "cursor") && JsonEdit.TryRead(answer.Json, out var json, out _) && JsonEdit.Step(json, "next") is { ValueKind: System.Text.Json.JsonValueKind.String } next ? next.GetString() : null;

    private Control Sending(Work work) => work.Steps is { } file && (work.Review?.Upload is not null || work.Operation.GivesFile) ? Moving(work, file) : work.Steps is { } steps ? Pulling(work, steps) :
        new Notice($"Sending {work.Operation.Name} to {work.Review!.Environment.Name}", "The call is on its way and can't be taken back.", Ui.Button("Stop waiting", () => work.Waiting?.Cancel()));

    /// <summary>Sends what the person agreed to. The same review is sent again after an answer that never came.</summary>
    private void Send(Work work, string? typed) => work.Running = RunAsync(work, typed);

    private async Task<Outcome?> RunAsync(Work work, string? typed)
    {
        if (_workspace is not { } workspace || work.Review is not { } review || work.Stage is not (Stage.Review or Stage.Outcome)) { return null; }
        var waiting = work.Waiting = new();
        work.Typed = typed;
        var upload = review.Upload is not null;
        var steps = work.Steps = upload || Stepped.Is(review.Operation) ? new Steps(waiting, upload) : null;
        Turn(work, Stage.Sending);
        Outcome outcome;
        try { outcome = await Task.Run(() => workspace.RunAsync(review, typed, waiting.Token, steps)); }
        catch (OperationCanceledException) when (upload)
        {
            // Only thrown when the end of the file wasn't sent.
            if (workspace != _workspace) { _frame.Say(Became(review, null)); return null; }
            Turn(work, Stage.Review);
            _frame.Say("The upload was stopped, and the host has kept nothing. The review still holds.");
            return null;
        }
        catch (OperationCanceledException) when (!upload && !work.Doubt && !work.Moved && steps is not { Moved: true })
        {
            // It was stopped before anything was carried out, so the review still holds.
            if (workspace != _workspace) { return null; }
            Turn(work, Stage.Review);
            _frame.Say($"{review.Operation.Name} was stopped. Nothing was changed.");
            return null;
        }
        // A failure is an outcome by the contract. One that comes otherwise says nothing of whether the call arrived.
        catch (Exception e) { outcome = new Outcome.Unknown(e is OperationCanceledException ? "The waiting stopped before the host answered." : e.Message); }
        if (workspace != _workspace) { if (upload) { _frame.Say(Became(review, outcome)); } return outcome; }
        work.Moved |= !upload && steps is { Moved: true };
        if (work.Moved && SyncPull.Is(work.Operation) && outcome is not Core.Outcome.Done { Answer.State: null }) { GoOn(work); }
        var doubt = work.Doubt;
        // The host has a file once, so a second sending does no harm.
        work.Doubt = !upload && outcome is Core.Outcome.Unknown || (doubt && outcome is not Core.Outcome.Done);
        // A file that no entry has yet changes nothing that a list shows.
        if (!upload && (work.Moved || outcome is Core.Outcome.Done or Core.Outcome.Unknown)) { _frame.Written(); }
        if (outcome is not Core.Outcome.Unknown) { work.Review = null; }
        if (outcome is Core.Outcome.Refused { Problem: { Failure: Failure.NotSignedIn } lost }) { work.Stage = Stage.Input; Lost(lost); return outcome; }
        if (outcome is Core.Outcome.Refused { Problem: var refused }) { work.Draft.Found(refused.Errors); }
        void Back() => Edit(work);
        void CheckAgain() { Edit(work, false); _ = CheckAsync(work); }
        Turn(work, Stage.Outcome, outcome switch
        {
            Core.Outcome.Done d => OutcomeView.Done(this, review, d, DateTimeOffset.UtcNow, Back, Follower(workspace, review.Operation), secret => Copy(secret, "the secret"), _frame.Browse, uses: d.File is { } made && work.Use is null ? Uses(made) : null),
            Core.Outcome.Refused r => OutcomeView.Refused(this, review, r.Problem, doubt, work.Moved, Back, _frame.SignInWithAdmin, again: upload ? CheckAgain : null),
            Core.Outcome.Stale s => OutcomeView.Stale(this, s.Message, doubt, work.Moved, Back, CheckAgain, of: review.Operation),
            Core.Outcome.Unknown u => OutcomeView.Unknown(this, review, u, Back, () => Send(work, work.Typed)),
            _ => throw new InvalidOperationException(),
        });
        if (outcome is Core.Outcome.Done { File: { } taken })
        {
            if (work.Use is { } use) { Give(work, use, taken); return outcome; }
            // The next step is an entry that has it. The outcome with the file stays with the upload.
            if (_work == work && _view.IsEffectivelyVisible && !_frame.Overlays.Open && Uses(taken) is [var only])
            {
                only.Run();
                return outcome;
            }
        }
        if (_work != work || !_view.IsEffectivelyVisible) { _frame.Say($"{review.Operation.Name}: {(work.Page as OutcomeView)?.Heading}"); }
        _frame.Update();
        return outcome;
    }

    // Pulling from another environment. The command is the window's, since it is offered in every place.

    /// <summary>Why this host can't be pulled into, or null when it can. Known once the operations are read.</summary>
    public string? NoPull => _all.FirstOrDefault(SyncPull.Is) is not { } pull ? _all.Count == 0 ? "The operations can't be read" : "This host can't pull content" : pull.Blocked;

    /// <summary>Opens a pull: its review when this host has one source, or its form with several to choose from.</summary>
    public async Task PullAsync()
    {
        if (_workspace is not { } workspace) { return; }
        var call = new OperationCall(SyncPull.Name, "{}");
        try
        {
            var answer = await Task.Run(() => workspace.ReadAsync(new("sync.sources", "{}"), CancellationToken.None));
            if (workspace != _workspace) { return; }
            _sources = JsonEdit.TryRead(answer.Json, out var json, out _) && JsonEdit.Step(json, "configured") is { ValueKind: System.Text.Json.JsonValueKind.Array } names
                ? [.. names.EnumerateArray().Where(n => n.ValueKind == System.Text.Json.JsonValueKind.String).Select(n => n.GetString()!)] : [];
            if (_sources.Count == 0) { _frame.Say($"{workspace.Environment.Name} has no source to pull from. Its setting Aronia:Sync:Sources names them."); return; }
            if (_sources.Count == 1) { call = call with { Json = $"{{\"source\":{JsonEdit.Text(_sources[0]).GetRawText()}}}" }; }
        }
        catch (Exception e)
        {
            if (workspace != _workspace || Lost(e)) { return; }
            // The name can be written without them.
            _frame.Say($"The sources can't be read: {e.Message}");
        }
        // The person may have gone to another place meanwhile, and isn't taken back.
        if (!_view.IsEffectivelyVisible || _all.FirstOrDefault(SyncPull.Is) is not { } operation) { return; }
        if (Of(operation) is { Stage: not Stage.Sending } work) { work.Draft.Use(Sourced(operation)); }
        Open(call, form: true, review: _sources.Count == 1);
    }

    /// <summary>The operation with the host's sources to choose from, when it is a pull and there are several.</summary>
    private Operation Sourced(Operation operation) => !SyncPull.Is(operation) || _sources.Count < 2 ? operation : operation with
    {
        Inputs = [.. operation.Inputs.Select(i => i.Key != "source" ? i : i with { Kind = InputKind.Choice, Choices = [.. _sources.Select(s => new Core.Choice(s, JsonEdit.Text(s).GetRawText()))] })],
    };

    private static string Way(Review review) =>
        $"Pull from {(JsonEdit.TryRead(review.Call.Json, out var json, out _) && JsonEdit.Step(json, "source") is { ValueKind: System.Text.Json.JsonValueKind.String } source ? source.GetString() : "another environment")} into {review.Environment.Name}";

    /// <summary>What a pull has done so far, and two ways to leave it. The second one shows after the first, beside it, so that a double click doesn't take both.</summary>
    private static Notice Pulling(Work work, Steps steps)
    {
        var said = Ui.Text("", 14, Ui.Ink2, wrap: true);
        var stop = Ui.Button("Stop", steps.Stop);
        var leave = Ui.Button("Stop waiting", () => work.Waiting?.Cancel());
        void Tell()
        {
            said.Text = (steps.Latest ?? "The first step is on its way.") + (steps.Stopping ? "\nIt stops when the step that is on its way has its answer." : "");
            leave.IsVisible = steps.Stopping;
        }
        steps.Changed += Tell;
        Tell();
        return new($"Sending {work.Operation.Name} to {work.Review!.Environment.Name}", "It takes one step after the other. What a step has written stays.", Ui.Down(12, said, Ui.Across(8, stop, leave)));
    }

    /// <summary>How far a file has come, on its way to the host or from it.</summary>
    private static Notice Moving(Work work, Steps steps)
    {
        var said = Ui.Text("", 14, Ui.Ink2, wrap: true);
        var stop = Ui.Button("Stop", steps.Stop);
        void Tell() { said.Text = steps.Stopping ? "Stopping" : steps.Latest ?? "It has just begun."; stop.IsEnabled = !steps.Stopping; }
        steps.Changed += Tell;
        Tell();
        var upload = work.Review?.Upload;
        return new(upload is null ? "Saving the file" : $"Sending {upload.Name} to {work.Review!.Environment.Name}",
            upload is null ? "It gets its name when all of it is here. Nothing is left of it when you stop." : "The host keeps nothing of a file that isn't sent to its end.", Ui.Down(12, said, Ui.Across(8, stop)));
    }

    /// <summary>
    /// The next pull goes on where this one stopped. With <c>reset</c> still in the input it would start over, and one that needs a new review to publish would never end.
    /// </summary>
    private void GoOn(Work work)
    {
        var now = work.Draft.Json;
        var next = SyncPull.Following(new(work.Operation.Name, now)).Json;
        if (next == now) { return; }
        work.Draft.Take(next);
        _frame.Say("The input no longer has reset, so that the next pull goes on where this one stopped.");
    }

    /// <summary>Shows a run that goes on by itself. A job's run is a record among the jobs, and any other is read with <c>runs.get</c>.</summary>
    private Action<Guid>? Follower(IWorkspace workspace, Operation operation) =>
        operation.Name == "jobs.run" ? workspace.Listings.Any(l => l.Key == "jobs") ? run => _frame.Follow(new RecordTarget("jobs", "run:" + run), operation.Name) : null
        : _all.Any(o => o is { Name: "runs.get", Blocked: null }) ? run => _frame.Run(new("runs.get", $"{{\"run\":\"{run}\"}}")) : null;

    private void OnEscape(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) { return; }
        e.Handled = true;
        switch (_work?.Stage)
        {
            case Stage.Checking: Stop(_work); break;
            case Stage.Review or Stage.Outcome when _page.IsKeyboardFocusWithin: if (Outcome?.Leaves() != false) { Edit(_work); } break;
            case Stage.Sending when _page.IsKeyboardFocusWithin: break;
            default: ToList(); break;
        }
    }

    // What the form and the pages ask for.

    bool IWorkHelp.KeyRepeats => _frame.KeyRepeats;
    string IWorkHelp.Actor => _workspace?.Actor ?? "";
    public void Say(string message) => _frame.Say(message);
    public void Follow(Target target, string? title) => _frame.Follow(target, title);
    public void Copy(string text, string what) => _frame.Copy(text, what);
    RecordDetail? IRecords.Known(string listing, string id) => null;
    // An answer is whole when it comes, and says itself when the host has more.
    Task<RecordDetail> IRecords.GetAsync(string listing, string id, CancellationToken ct) => Task.FromException<RecordDetail>(new InvalidOperationException());
    Task<Section> IRecords.MoreAsync(string listing, string id, string section, string after, CancellationToken ct) => Task.FromException<Section>(new DevToolsException(Failure.NotFound, "This is one page of the answer. Use Next page."));
    public bool Lost(Exception e) { if (e is not DevToolsException { Failure: Failure.NotSignedIn } known) { return false; } _frame.SignedOut(known); return true; }

    public Task<FoundEntry?> PickEntryAsync() => _workspace is { } workspace ? FindEntry.PickAsync(_frame, workspace, null, CancellationToken.None) : Task.FromResult<FoundEntry?>(null);

    Task<string?> IFormHelp.PickFileAsync() => _frame.PickFileAsync();

    private Task<RecordList>? _changesets;
    private IWorkspace? _changesetsOf;

    public async Task<IReadOnlyList<Suggested>> SuggestAsync(InputKind kind)
    {
        if (_workspace is not { } workspace) { return []; }
        switch (kind)
        {
            case InputKind.Type: return [.. workspace.Types.Select(t => new Suggested(t.Key, t.Label == t.Key ? null : t.Label))];
            case InputKind.Site: return [.. workspace.Sites.Select(s => new Suggested(s.Id, s.Label == s.Id ? null : s.Label))];
            case InputKind.Locale: return [.. workspace.Locales.Select(l => new Suggested(l, null))];
            case InputKind.Changeset when workspace.Listings.Any(l => l.Key == "changesets"):
                try
                {
                    if (_changesetsOf != workspace || _changesets is null or { IsCompletedSuccessfully: false }) { (_changesetsOf, _changesets) = (workspace, Task.Run(() => workspace.ListAsync("changesets", null, CancellationToken.None))); }
                    var page = await _changesets;
                    return [.. page.Records.Where(r => r.Id is not null).Select(r => new Suggested(r.Id!, r.Cells.Count > 0 ? r.Cells[0].Text : null))];
                }
                // Suggestions are a help. The value can be written without them.
                catch (Exception e) { _frame.Say($"The changesets can't be read: {e.Message}"); return []; }
            default: return [];
        }
    }
}
