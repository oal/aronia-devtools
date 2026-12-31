using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// The frame: which environment is open, the place that is shown, the sidebar's edge, the status line, commands and
/// their overlays. It opens environments, and shows what stands in the way when one can't be opened.
/// </summary>
public sealed partial class MainWindow : Window, IProjectFrame
{
    public const string Product = "Aronia DevTools";
    private readonly IEnvironments _environments;
    private readonly IProjects _projects;
    private readonly Border _top = new() { Height = 3, Background = Brushes.Transparent }, _side = Ui.Box(null, Ui.Raised, border: new(0, 0, 1, 0)), _chip = new(), _through = new(), _told = new() { IsVisible = false, Background = Ui.WarnSoft, BorderBrush = Ui.Line, BorderThickness = new(0, 0, 0, 1), Padding = new(16, 3, 8, 3) }, _strip = new() { IsVisible = false, Background = Ui.WarnSoft, BorderBrush = Ui.Line, BorderThickness = new(0, 0, 0, 1) }, _state = new() { Background = Ui.Surface };
    private readonly Panel _body = new();
    private readonly TextBlock _who = Ui.Text("", 12, Ui.Ink3), _said = Ui.Text("", 12, Ui.Ink2), _traffic = Ui.Text("", 11.5, Ui.Ink3, mono: true);
    private readonly DispatcherTimer _quiet;
    private readonly List<Command> _commands;
    private readonly ContentPlace _content;
    private readonly ProjectPlace _project;
    private readonly PlaceBar _placeBar;
    private readonly Changesets _changesets;
    private readonly Editing _editing;
    private readonly Decorator _unsaved = new() { Margin = new(0, 0, 16, 0) };
    private readonly Tap _back, _sideTap, _uploadTap;
    // The lists that were opened in this environment, those places that know it, and where Back leads.
    private readonly Dictionary<string, ListingPlace> _lists = [];
    private readonly HashSet<IPlace> _entered = [];
    // Those that were read before something was written.
    private readonly HashSet<IPlace> _old = [];
    // Made when it is needed first, as the lists are.
    private OperationsPlace? _operations;
    private readonly HashSet<Key> _down = [];
    private readonly List<(IPlace Place, IInputElement? Focus)> _past = [];
    private List<Command> _ways = [];
    // The list that was shown in the environment before, which the next one opens too.
    private string? _last;
    private const string OperationsKey = "(operations)";
    private CancellationTokenSource _opening = new();
    private EnvironmentRef? _environment;
    private IWorkspace? _workspace;
    private PlaceState? _restore;

    /// <summary>What is open, to open again at the same place and the same record after signing in.</summary>
    private sealed record PlaceState(Uri Environment, string? Listing, string? RecordId, string? RecordTitle, string? Query, Guid? EntryId, string? EntryType, string? EntryTitle, OperationCall? Call = null)
    {
        public ChangesetChoice? Changeset { get; init; }
    }

    public Settings Settings { get; }
    public Overlays Overlays { get; } = new();
    /// <summary>Content, and the lists that were opened in this environment. The project belongs to none.</summary>
    public IReadOnlyList<IPlace> Places => [_content, .. _lists.Values, .. new IPlace?[] { _operations, _push }.OfType<IPlace>()];
    public OperationsPlace Operations => _operations ??= new(this);
    public bool KeyRepeats { get; private set; }
    public IPlace Place { get; private set; }
    public IWorkspace? Workspace => _workspace;

    /// <summary>What stands in the way of the place: connecting, signing in, or a failure. Null when an environment is open.</summary>
    public Control? State => _state.Child;
    public string Message => _said.Text ?? "";
    public ContentPlace Content_ => _content;
    public ProjectPlace Project => _project;
    public Changesets Changesets => _changesets;

    public MainWindow(IEnvironments environments, Settings settings, IProjects projects)
    {
        (_environments, Settings, _projects) = (environments, settings, projects);
        _changesets = new(this, OnChangeset);
        _editing = new(this, _changesets);
        Place = _content = new ContentPlace(this, _editing);
        _changesets.MayLeave = _editing.LeaveAsync;
        _editing.Changed += _ => Unsaved();
        _editing.Shown += ShowEdit;
        // Content has the new values already.
        _editing.Wrote += () => { _old.UnionWith(_entered); _old.Remove(_content); };
        _content.ChangesetGone += _changesets.Gone;
        _content.Reads += _changesets.Check;
        (_content.CanReadThrough, _content.Unmarked) = (() => _changesets.Can, () => _changesets.Unmarked);
        _project = new(this, projects);
        _project.Changed += () => _ = ReadEnvironmentsAsync();
        _project.HostReady += OnHostReady;
        Title = Product;
        (Width, Height, MinWidth, MinHeight) = (settings.Width, settings.Height, 760, 480);
        (Background, WindowState) = (Ui.Surface, settings.Maximized ? WindowState.Maximized : WindowState.Normal);
        _quiet = new(TimeSpan.FromSeconds(4), DispatcherPriority.Background, (_, _) => { _quiet!.Stop(); _said.Text = ""; });
        _quiet.Stop();

        _commands =
        [
            new("Window", "Open an environment", "Ctrl+O", ChooseEnvironment),
            new("Window", "Show content as a changeset has it", "Ctrl+E", _changesets.Choose, () => _workspace is not null),
            new("Window", "Leave the changeset", "Ctrl+Shift+E", LeaveChangeset, () => _changesets.Current is not null),
            new("Window", "Show what isn't saved", null, ChooseUnsaved, () => _editing.Unsaved.Count > 0),
            new("Window", "Sign in with admin rights", null, SignInWithAdmin, () => _environment is not null && !_connecting),
            new("Window", "Try again", "F5, Ctrl+R", () => Open(_environment!), () => Place.NeedsEnvironment && _environment is not null && _workspace is null && !_connecting),
            new("Window", "Open a project folder", "Ctrl+Shift+O", ChooseProject),
            new("Window", "Run a command", "Ctrl+P", ShowPalette),
            // In the project's place the same keys find in the log.
            FindEntryCommand.Create(ShowFindEntry, () => _workspace is not null && Place != _project),
            new("Window", "Pull content from another environment", null, PullContent, () => _workspace is not null && (_operations is not { All.Count: > 0 } read || read.NoPull is null)),
            .. PushCommands(),
            new("Window", "Fetch files from the sources", null, () => Sync(new(FetchFiles.Name, "{}")), () => _workspace is not null),
            new("Window", "Adopt the database", null, () => Sync(new(Adopt.Name, "{}")), () => _workspace is not null),
            new("Window", "Show where the database came from", null, ShowRestored, () => _workspace is { Restored: true }),
            new("Window", "Upload a file", null, () => Upload(), () => _workspace is not null),
            new("Window", "Show or hide the sidebar", "Ctrl+B", () => { Settings.Sidebar = !Settings.Sidebar; Sidebar(); Settings.Touch(); }, () => _workspace is null || Place.Side is not null),
            new("Window", "Back to the place before", "Alt+Left", Back, () => _past.Count > 0 && !Place.CanGoBack),
            new("Window", "Light or dark theme", "F6", () => Choose(Ui.Dark ? ThemeChoice.Light : ThemeChoice.Dark)),
            new("Window", "Theme: as the system", null, () => Choose(ThemeChoice.System)),
            new("Window", "Theme: light", null, () => Choose(ThemeChoice.Light)),
            new("Window", "Theme: dark", null, () => Choose(ThemeChoice.Dark)),
            new("Window", "Keyboard shortcuts", "F1, ?", ShowShortcuts),
        ];

        _uploadTap = Ui.IconButton(Ui.Upload, "Upload a file", () => Upload());
        _sideTap = Ui.IconButton(Ui.Side, "Show or hide the sidebar", () => Run("Show or hide the sidebar"), "Ctrl+B");
        _back = Ui.IconButton(Ui.Left, "Back to the place before", Back, "Alt+Left");
        _placeBar = new(ChoosePlace);
        var places = Ui.Cells("Auto,*", "Auto", _back.Margin(0, 0, 4).At(), _placeBar.At(1));
        places.VerticalAlignment = VerticalAlignment.Center;
        var bar = Ui.Box(Ui.Cells("Auto,Auto,Auto,*,Auto", "Auto", _sideTap.At(), _chip.Margin(6).At(1), _through.At(2), places.Margin(14, 0, 8).At(3),
            Ui.Across(2,
                _uploadTap,
                Ui.IconButton(Ui.Search, "Run a command", ShowPalette, "Ctrl+P"),
                Ui.IconButton(Ui.Half, "Light or dark theme", () => Run("Light or dark theme"), "F6"),
                Ui.IconButton(Ui.Question, "Keyboard shortcuts", ShowShortcuts, "F1")).At(4)), Ui.Raised, new(8, 3), new(0, 0, 0, 1));
        _side.Width = 216;
        _body.Children.AddRange([Place.View, _state]);
        var middle = Ui.Cells("Auto,*", "*", _side.At(), _body.At(1));
        _who.Margin = new(0, 0, 16, 0);
        AutomationProperties.SetLiveSetting(_said, AutomationLiveSetting.Polite);
        var status = Ui.Box(Ui.Cells("Auto,*,Auto,Auto", "Auto", _who.At(), _said.At(1), _unsaved.At(2), _traffic.At(3)), Ui.Raised, new(14, 3), new(0, 1, 0, 0));
        status.MinHeight = 24;
        Content = new Panel { Children = { Ui.Cells("*", "Auto,Auto,Auto,Auto,*,Auto", _top.At(), bar.At(0, 1), _strip.At(0, 2), _told.At(0, 3), middle.At(0, 4), status.At(0, 5)), Overlays } };
        Overlays.Fallback = () => { if (_workspace is not null || !Place.NeedsEnvironment) { Place.Focus(); } else { Focus(); } };
        _ways = Always();
        Update();

        // Before everything else that handles keys, and whatever handles them.
        AddHandler(KeyDownEvent, (_, e) => KeyRepeats = !_down.Add(e.Key), RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, (_, e) => _down.Remove(e.Key), RoutingStrategies.Tunnel, handledEventsToo: true);
        // A key that is let go in another window is never told of here.
        Deactivated += (_, _) => _down.Clear();
        // It may have been published in another window meanwhile.
        Activated += (_, _) => _changesets.Check(Changesets.Fresh);
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        KeyDown += (_, e) => { if (e is { Handled: false, KeySymbol: "?", Source: not TextBox }) { e.Handled = true; ShowShortcuts(); } };
        SizeChanged += (_, e) => { if (new[] { Roomy, Wide }.Any(w => e.PreviousSize.Width < w != e.NewSize.Width < w)) { Chip(); } if (IsVisible) { Settings.Pixels = Bounds.Width * Bounds.Height * RenderScaling * RenderScaling; } if (WindowState == WindowState.Normal && IsVisible) { (Settings.Width, Settings.Height) = (Bounds.Width, Bounds.Height); Settings.Touch(); } };
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized) { Settings.Maximized = WindowState == WindowState.Maximized; Settings.Touch(); } };
        Closed += (_, _) => { _opening.Cancel(); _project.Plans.Quit(); LeavePlaces(); _workspace?.Dispose(); Settings.Flush(); };
        Opened += async (_, _) => { await FindProjectAsync(); await StartAsync(); };
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, (_, e) => { e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; });
        DragDrop.AddDropHandler(this, OnDrop);
    }

    // Environments.

    private bool _connecting;
    // What couldn't be opened, and may answer once the project runs.
    private Uri? _unreached;
    private IReadOnlyList<EnvironmentRef> _known = [];

    private async Task StartAsync()
    {
        var mine = _opening;
        if (await ReadEnvironmentsAsync() is { } error) { if (mine == _opening) { Fail(error); } return; }
        if (mine != _opening) { return; }
        var last = _known.FirstOrDefault(e => e.Url.AbsoluteUri == Settings.Environment) ?? (_known.Count == 1 ? _known[0] : null);
        if (last is not null) { Open(last); } else { Offer(); }
    }

    private async Task<DevToolsException?> ReadEnvironmentsAsync()
    {
        // A project's own environments come first.
        var folder = _project.Project?.Folder;
        try { _known = await Task.Run(() => _environments.ListAsync(folder, CancellationToken.None)); return null; }
        catch (Exception e) { return e as DevToolsException ?? new(Failure.Unexpected, e.Message); }
    }

    /// <summary>With no environment open, the list is the page itself.</summary>
    private void Offer()
    {
        var list = EnvironmentList();
        var card = EnvironmentCard(list);
        (card.VerticalAlignment, card.Margin, card.BoxShadow) = (VerticalAlignment.Top, new(24, 72, 24, 24), default);
        _offered = list;
        Cover(card, list.Box);
        Chip();
    }

    // The list that is the page itself.
    private Chooser? _offered;

    private Border EnvironmentCard(Chooser list) =>
        Overlays.Card(Ui.Cells("*", "*,Auto", list.At(), Ui.Box(Ui.Across(0, Ui.Button("Open a project folder", () => { Overlays.Close(false); ChooseProject(); })), padding: new(12, 9), border: new(0, 1, 0, 0)).At(0, 1)), 640).Named("Environments");

    /// <summary>What stands in the way of an environment. A place that needs none stays as it is, with the focus where it was.</summary>
    private void Cover(Control what, Control focus)
    {
        _state.Child = what;
        Sidebar();
        if (_state.IsVisible) { if (!Overlays.Open) { focus.Focus(); } } else if (what is Notice notice) { Say(notice.Heading); }
    }

    private void Uncover() { (_state.Child, _offered) = (null, null); Sidebar(); }

    private Chooser EnvironmentList() => new("Find an environment", "Find an environment, or type the address of a host",
        "No environment is known on this machine. Type the address of a host here, such as https://admin.example.com.", text =>
        {
            var known = Chooser.Matching(_known.Select(e => new Choice(e.Name, string.Join(", ", new[] { e.Url.Authority == e.Name ? null : e.Url.Authority, FolderOf(e) }.Where(t => t is not null)),
                e.Url.AbsoluteUri == _workspace?.Environment.Url.AbsoluteUri ? "open" : e.SignedIn ? null : "not signed in", () => { Overlays.Close(false); Open(e); }, Ui.Server)), text);
            var typed = text.Contains("://") ? text.Trim() : "https://" + text.Trim();
            return text.Contains('.') && Uri.TryCreate(typed, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" && url.Host.Length > 0 && _known.All(e => e.Url != url)
                ? known.Append(new($"Open {url.Host}", "a host that isn't in the list", null, () => { Overlays.Close(false); Open(new(url.Host, url, null, false)); }, Ui.Server)) : known;
        });

    /// <summary>The project's folder, when the environment comes from its aronia.json.</summary>
    private static string? FolderOf(EnvironmentRef e) => e.Project is null ? null : Path.GetFileName(Path.GetDirectoryName(e.Project)) is { Length: > 0 } folder ? folder : e.Project;

    public async void ChooseEnvironment()
    {
        if (_state.IsVisible && _state.Child is not Notice && _offered is { } offered) { offered.Box.Focus(); return; }
        var list = EnvironmentList();
        Overlays.Show(EnvironmentCard(list), list.Box);
        // Another terminal may have signed in since.
        if (await ReadEnvironmentsAsync() is null && list.IsEffectivelyVisible) { list.Fill(); }
    }

    public void Open(EnvironmentRef environment) => Open(environment, null);

    /// <param name="push">Where a push to it comes from, which is checked once it is open.</param>
    private async void Open(EnvironmentRef environment, EnvironmentRef? push)
    {
        // A file that came for a field is a text that isn't saved, so the upload is asked about first.
        if (!await LeaveSendingAsync($"open {environment.Name}") || !await _editing.MayOpenAsync(environment)) { return; }
        if (push is not null) { _pushAfter = (environment.Url, push, true); } else if (_pushAfter?.To != environment.Url) { _pushAfter = null; }
        var (mine, ct) = Leave(environment);
        Wait($"Connecting to {environment.Name}", environment.Url.Authority == environment.Name ? null : environment.Url.Authority, mine);
        var opening = Task.Run(() => _environments.OpenAsync(environment, ct), CancellationToken.None);
        try
        {
            var workspace = await opening.WaitAsync(ct);
            if (mine != _opening) { workspace.Dispose(); return; }
            _connecting = false;
            _workspace = workspace;
            _environment = workspace.Environment;
            Settings.Environment = environment.Url.AbsoluteUri;
            Settings.Touch();
            Uncover();
            Update();
            Ways(workspace);
            _changesets.Enter(workspace);
            _editing.Enter(workspace);
            // Another environment may have been chosen while the browser was open.
            var restore = _restore?.Environment == environment.Url ? _restore : null;
            _restore = null;
            // Signing in again goes on where the person was. Any other start is without a changeset.
            if (restore?.Changeset is { } through) { _changesets.Use(through); }
            if (_pushAfter is var (_, from, left))
            {
                _pushAfter = null;
                Show(Pushing);
                Pushing.Begin(from, left);
            }
            else if (Place == _project) { Show(_project); Say($"{environment.Name} is open"); }
            else if (restore is null)
            {
                Show(_last == OperationsKey ? Operations : workspace.Listings.FirstOrDefault(l => l.Key == _last) is { } last ? List(last) : _content);
            }
            else
            {
                Restore(restore, workspace);
            }
            if (!Overlays.Open) { Place.Focus(); }
        }
        catch (Exception e)
        {
            // A cancelled answer may still arrive, with connections of its own.
            if (!opening.IsCompleted) { _ = opening.ContinueWith(t => t.Result.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default); }
            if (mine == _opening) { Fail(e as DevToolsException ?? new(Failure.Unexpected, e.Message)); }
        }
    }

    /// <summary>Drops what is open and what is being asked, so that nothing of one environment shows under the name of another.</summary>
    private (CancellationTokenSource, CancellationToken) Leave(EnvironmentRef? environment)
    {
        _opening.Cancel();
        _opening = new();
        LeavePlaces();
        _changesets.Enter(null);
        _editing.Enter(null);
        _workspace?.Dispose();
        (_workspace, _environment, _unreached) = (null, environment, null);
        Chip();
        Update();
        return (_opening, _opening.Token);
    }

    private void Wait(string heading, string? text, CancellationTokenSource mine)
    {
        _connecting = true;
        var cancel = Ui.Button("Cancel", () => { if (mine == _opening) { Leave(null); _pushAfter = null; _connecting = false; Offer(); } });
        Cover(new Notice(heading, text, cancel), cancel);
    }

    private void Fail(DevToolsException e)
    {
        _connecting = false;
        var other = Ui.Button("Other environments", ChooseEnvironment);
        var name = _environment?.Name ?? "the environments";
        var text = e.Hint is null || e.Hint == e.Message ? e.Message : $"{e.Message}\n{e.Hint}";
        Tap Again(bool primary) => Ui.Button("Try again", () => { if (_environment is { } known) { Open(known); } else { _ = StartAsync(); } }, primary);
        Control[] buttons = e.NeedsAdmin && _environment is not null ? [Ui.Button("Sign in with admin rights", SignInWithAdmin, true), other]
            : e.Failure == Failure.NotSignedIn && _environment is not null ? [Ui.Button("Sign in", SignIn, true), other]
            : [Again(true), other];
        _unreached = e.Failure == Failure.NotSignedIn ? null : _environment?.Url;
        Cover(new Notice(e.Failure switch
        {
            Failure.NotSignedIn => $"You are not signed in to {name}",
            Failure.Unreachable => $"{name} can't be reached",
            Failure.Refused => $"{name} refused access",
            Failure.NotAronia => $"{name} isn't an Aronia host",
            _ => _environment is null ? "The environments can't be read" : $"{name} can't be opened",
        }, text, buttons), buttons[0]);
    }

    public void SignIn() => SignInAsync(admin: false);

    private async void SignInAsync(bool admin)
    {
        if (!await LeaveSendingAsync("sign in again") || _environment is not { } environment) { return; }
        // When the host ended the sign-in, the place was remembered then.
        var restore = RememberPlace() ?? _restore;
        KeepPush();
        var (mine, ct) = Leave(environment);
        _restore = restore;
        Wait($"Signing in to {environment.Name}", "Finish signing in in your browser. This window goes on by itself when you are done.", mine);
        try
        {
            await Task.Run(() => _environments.SignInAsync(environment, admin, ct), CancellationToken.None).WaitAsync(ct);
            if (mine == _opening) { Activate(); Open(environment with { SignedIn = true }); }
        }
        catch (Exception e) { if (mine == _opening) { _restore = null; Fail(e as DevToolsException ?? new(Failure.Unexpected, e.Message)); } }
    }

    /// <summary>Asks what admin rights mean before the browser opens, and signs in only when the person continues.</summary>
    public void SignInWithAdmin()
    {
        if (_environment is not { } environment) { return; }
        var cancel = Ui.Button("Cancel", () => Overlays.Close());
        var proceed = Ui.Button("Continue", () => { Overlays.Close(false); SignInAsync(admin: true); }, true);
        var question = new QuestionCard($"Sign in with admin rights to {environment.Name}?",
            "The token can manage users, tokens, webhooks and jobs, and the aronia CLI on this machine gets the same rights.",
            proceed, cancel);
        Overlays.Show(Overlays.Card(question, 520).Named("Sign in with admin rights"), cancel);
    }

    private PlaceState? RememberPlace() => Remembered() is { } state ? state with { Changeset = _changesets.Current } : null;

    private PlaceState? Remembered()
    {
        if (_workspace is not { Environment.Url: var url }) { return null; }
        // Nothing but the changeset that content is read through.
        if (Place == _push) { return new(url, null, null, null, null, null, null, null); }
        if (Place == _operations) { return new(url, null, null, null, null, null, null, null, _operations.Kept); }
        if (Place is ListingPlace listing)
        {
            var step = listing.Drawer.Current;
            return new(url, listing.Listing.Key, step?.Id, step?.Title, null, null, null, null);
        }
        if (Place == _content)
        {
            var step = _content.Drawer.Current;
            return new(url, null, null, null, _content.Line.Text?.Trim(), step?.Id, step?.Type, step?.Title);
        }
        return null;
    }

    private void Restore(PlaceState state, IWorkspace workspace)
    {
        if (state.Listing is { } key && workspace.Listings.FirstOrDefault(l => l.Key == key) is { } listing)
        {
            var place = List(listing);
            Show(place);
            if (state.RecordId is not null) { place.Open(state.RecordId, state.RecordTitle); }
            return;
        }
        if (state.Call is { } call)
        {
            Show(Operations);
            Operations.Open(call, form: true);
            return;
        }
        Show(_content);
        if (!string.IsNullOrWhiteSpace(state.Query)) { _content.Go(state.Query); }
        if (state.EntryId is { } id && state.EntryType is { } type)
        {
            _content.Visit(new EntryTarget(new EntryRef(id, type, state.EntryTitle)), "the place before signing in");
        }
    }

    public void SignedOut(DevToolsException error)
    {
        // What is typed in a form must be there again after signing in.
        var restore = RememberPlace();
        KeepPush();
        Leave(_environment);
        _restore = restore;
        Fail(error);
    }

    // Places.

    private ListingPlace List(Listing listing) => _lists.TryGetValue(listing.Key, out var place) ? place : _lists[listing.Key] = new(this, listing);

    /// <summary>Shows a place. It gets to know the environment the first time it is shown there, so a list nobody opens asks for nothing.</summary>
    private void Show(IPlace place)
    {
        Place.View.IsVisible = false;
        Place = place;
        if (!_body.Children.Contains(place.View)) { _body.Children.Insert(0, place.View); }
        if (_workspace is { } workspace)
        {
            if (place != _project) { _last = place == _operations ? OperationsKey : place == _push ? SyncWords.Key : (place as ListingPlace)?.Listing.Key; }
            Sidebar();
            if (_entered.Add(place)) { place.Enter(workspace); }
            else if (_old.Remove(place)) { place.Renew(); }
        }
        Update();
    }

    public void Go(IPlace place)
    {
        if (place != Place) { _past.Clear(); }
        Show(place);
        FocusPlace();
    }

    /// <summary>What covers the place has the focus instead of it.</summary>
    private void FocusPlace()
    {
        if (!_state.IsVisible) { Place.Focus(); }
        else if (_state.Child is Notice notice) { Stops.In(notice).FirstOrDefault()?.Focus(); }
        else { _offered?.Box.Focus(); }
    }

    public void Follow(Target target, string? title)
    {
        if (_workspace is not { } workspace) { return; }
        var from = (Place, FocusManager?.GetFocusedElement());
        switch (target)
        {
            case EntryTarget entry:
                Remember();
                Show(_content);
                _content.Visit(entry, from.Place.Title);
                break;
            case RecordTarget record when workspace.Listings.FirstOrDefault(l => l.Key == record.Listing) is { } listing:
                Remember();
                var place = List(listing);
                Show(place);
                place.Open(record.Id, title);
                break;
            default: Say("This host doesn't show what that leads to"); break;
        }
        Update();
        void Remember() { if (from.Place is not ContentPlace) { _past.Add(from); } }
    }

    public void Run(OperationCall call)
    {
        if (_workspace is null) { return; }
        if (Place != _operations) { _past.Add((Place, FocusManager?.GetFocusedElement())); }
        Show(Operations);
        Operations.Open(call);
        Update();
    }

    // Files.

    /// <summary>How a person chooses a file, and where to save one. Checks answer it themselves.</summary>
    public Func<Task<string?>>? PickFile { get; set; }
    public Func<string, Task<string?>>? PickSave { get; set; }

    public async Task<string?> PickFileAsync()
    {
        try
        {
            return PickFile is { } pick ? await pick() : (await StorageProvider.OpenFilePickerAsync(new() { Title = "Choose a file to upload", AllowMultiple = false })).FirstOrDefault()?.TryGetLocalPath();
        }
        catch (Exception e) { Say($"No file can be chosen: {e.Message}"); return null; }
    }

    public async Task<string?> PickSaveAsync(string name)
    {
        try
        {
            // Without a default extension: one that is added after the question would name a file that nobody was asked about.
            return PickSave is { } pick ? await pick(name) : (await StorageProvider.SaveFilePickerAsync(new() { Title = "Save as", SuggestedFileName = name, ShowOverwritePrompt = true }))?.TryGetLocalPath();
        }
        catch (Exception e) { Say($"No place can be chosen: {e.Message}"); return null; }
    }

    // The field that a file is being chosen for, and how many files were dropped for such a field.
    private FileUse? _awaits;
    private int _drops;

    public async void Upload(string? path = null, FileUse? use = null)
    {
        if (_workspace is not { } workspace) { return; }
        if (path is null)
        {
            _awaits = use;
            var drops = _drops;
            path = await PickFileAsync();
            // A file was dropped for the field while the system's dialog was open.
            if (drops != _drops) { return; }
            _awaits = null;
        }
        if (path is null || workspace != _workspace) { return; }
        if (Place != _operations) { _past.Add((Place, FocusManager?.GetFocusedElement())); }
        Show(Operations);
        await Operations.UploadAsync(path, use);
        Update();
    }

    public void New(TypeInfo type, HostFile file)
    {
        if (_content.WhyNoNew(type) is { } why) { Say(why); return; }
        if (Place != _content) { _past.Add((Place, FocusManager?.GetFocusedElement())); }
        Show(_content);
        _content.NewWith(type, file);
        Update();
    }

    public void Return() { if (Place == _operations) { Back(); } }

    public void Written() { _changesets.Check(TimeSpan.Zero); _old.UnionWith(_entered); if (_operations is not null) { _old.Remove(_operations); } if (Place != _operations && _old.Remove(Place)) { Place.Renew(); } if (_workspace is { Restored: true } workspace) { _ = ReadRestoredAsync(workspace); } }

    /// <summary>An adoption may have been what was written, and then the strip goes.</summary>
    private async Task ReadRestoredAsync(IWorkspace workspace)
    {
        try { await Task.Run(() => workspace.ReadRestoredAsync(CancellationToken.None)); }
        // The strip stays as it was. Reading Sync again asks for it too.
        catch (Exception) { return; }
        if (workspace == _workspace) { Update(); }
    }

    /// <summary>A database that was restored is told of in every place, and leads to Sync.</summary>
    private void Strip()
    {
        var text = SyncWords.Strip(_workspace);
        if (_strip.IsVisible == text is not null && (_strip.Child as Tap)?.Tag as string == text) { return; }
        _strip.IsVisible = text is not null;
        if (text is null) { _strip.Child = null; return; }
        var said = Ui.Text(text, 13, Ui.Ink, wrap: true);
        said.VerticalAlignment = VerticalAlignment.Center;
        _strip.Child = new Tap(Ui.Cells("Auto,*", "Auto", Ui.Icon(Ui.Warning, Ui.Warn, 15).At(), said.Margin(8).At(1)), ShowRestored, $"{text} Show it in Sync", new(15, 2), 0) { Rest = Ui.WarnSoft, Tag = text };
    }

    private void ShowRestored()
    {
        if (_workspace?.Listings.FirstOrDefault(l => l.Key == SyncWords.Key) is not { } listing) { Say("This host doesn't show its sync"); return; }
        var place = List(listing);
        Go(place);
        place.ShowAbout();
    }

    public void Sync(OperationCall call)
    {
        if (_workspace is not { } workspace) { return; }
        if (RestoredMode.Off(call.Operation, RestoredMode.Quiet(workspace.Restored, workspace.EnvironmentKind)) is { } off) { Say(off); return; }
        if (call is { Operation: SyncPull.Name, Json: "{}" }) { PullContent(); return; }
        if (Place != _operations) { _past.Add((Place, FocusManager?.GetFocusedElement())); }
        Show(Operations);
        Operations.Open(call, review: true);
        Update();
    }

    private void Back()
    {
        if (_past.Count == 0) { return; }
        var (place, focus) = _past[^1];
        _past.RemoveAt(_past.Count - 1);
        Show(place);
        UpdateLayout();
        if (focus is Control { IsEffectivelyVisible: true } c && GetTopLevel(c) is not null) { c.Focus(); } else { place.Focus(); }
    }

    private void LeavePlaces()
    {
        foreach (var place in _entered) { place.Enter(null); }
        _entered.Clear();
        _old.Clear();
        _past.Clear();
        _awaits = null;
        _ways = Always();
        foreach (var list in _lists.Values) { _body.Children.Remove(list.View); }
        _lists.Clear();
        if (_operations is not null) { _body.Children.Remove(_operations.View); _operations = null; }
        if (_push is not null) { _body.Children.Remove(_push.View); _push = null; }
        // The project has nothing to do with the environment.
        if (Place != _project) { Place = _content; }
    }

    /// <summary>The ways to the places that are there without an environment. Content then shows what stands in the way.</summary>
    private List<Command> Always() => [new("Places", "Go to Content", "Alt+1", () => Go(_content)), new("Places", "Go to Project", "Alt+P", () => Go(_project))];

    /// <summary>The commands that lead to a place or a type, the same wherever the person is.</summary>
    private void Ways(IWorkspace workspace)
    {
        _ways = [.. _content.TypeCommands(workspace)];
        var always = Always();
        _ways.Add(always[0]);
        for (var i = 0; i < workspace.Listings.Count; i++)
        {
            var listing = workspace.Listings[i];
            _ways.Add(new("Places", $"Go to {listing.Label}", i < 8 ? $"Alt+{i + 2}" : null, () => Go(List(listing))));
        }
        _ways.Add(new("Places", "Go to Operations", "Alt+0", () => Go(Operations)));
        _ways.Add(always[1]);
    }

    private void ChoosePlace(Control anchor) =>
        Menu.Show(Overlays, anchor, "Places", _ways.Where(w => w.Group == "Places").Select(w => new Menu.Item(w.Title["Go to ".Length..], w.Run!, w.Title["Go to ".Length..] == Place.Title)));

    /// <summary>Goes to the operations and asks what to pull. Whether this host can is known once its operations are read.</summary>
    private async void PullContent()
    {
        if (_workspace is not { } workspace) { return; }
        if (RestoredMode.Off(SyncPull.Name, RestoredMode.Quiet(workspace.Restored, workspace.EnvironmentKind)) is { } off) { Say(off); return; }
        var from = (Place, FocusManager?.GetFocusedElement());
        if (_entered.Add(Operations)) { Operations.Enter(workspace); }
        await Operations.ReadAsync();
        // The person may have gone on meanwhile, and isn't taken back.
        if (workspace != _workspace || Place != from.Place) { return; }
        if (Operations.NoPull is { } why) { Say(why); return; }
        if (Place != _operations) { _past.Add(from); }
        Show(Operations);
        await Operations.PullAsync();
    }

    // The project on this machine.

    /// <summary>How a person chooses a folder, or null when they don't. Checks answer it themselves.</summary>
    public Func<Task<string?>>? PickFolder { get; set; }

    /// <summary>At the start: the project of the working directory, or else the last one. It is only read.</summary>
    private async Task FindProjectAsync()
    {
        var problem = await _project.OpenAsync(Environment.CurrentDirectory);
        // One that is there and can't be read is the one that was meant.
        if (problem is { Failure: Failure.NotFound } && Settings.Project is { } last) { problem = await _project.OpenAsync(last); }
        else if (problem is { Failure: Failure.NotFound }) { return; }
        if (problem is not null) { _project.Say(problem); }
    }

    public async void ChooseProject()
    {
        try
        {
            var folder = PickFolder is { } pick ? await pick()
                : (await StorageProvider.OpenFolderPickerAsync(new() { Title = "Open a project folder", AllowMultiple = false })).FirstOrDefault()?.TryGetLocalPath();
            if (folder is not null) { OpenProject(folder); }
        }
        catch (Exception e) { Say($"No folder can be chosen: {e.Message}"); }
    }

    /// <summary>How a person chooses a plan, from the folder it starts in. Checks answer it themselves.</summary>
    public Func<string, Task<string?>>? PickPlan { get; set; }

    public async Task<string?> ChoosePlanAsync(string folder)
    {
        if (PickPlan is { } pick) { return await pick(folder); }
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Choose a plan in the project's folder", AllowMultiple = false, SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(folder),
            FileTypeFilter = [new("Plans") { Patterns = ["*.yaml", "*.yml", "*.json"] }, FilePickerFileTypes.All],
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public async void OpenProject(string folder)
    {
        var problem = await _project.OpenAsync(folder);
        if (problem is null) { if (!Overlays.Open) { Go(_project); } else { Show(_project); } return; }
        var other = Ui.Button("Choose another folder", () => { Overlays.Close(); ChooseProject(); }, true);
        var close = Ui.Button("Close", () => Overlays.Close());
        Overlays.Show(Overlays.Card(new QuestionCard("That project can't be opened", problem.Hint is null || problem.Hint == problem.Message ? problem.Message : $"{problem.Message}\n{problem.Hint}", other, close), 520).Named("That project can't be opened"), other);
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        var all = e.DataTransfer.TryGetFiles()?.Take(2).ToList() ?? [];
        Drop(all.FirstOrDefault(), all.Count > 1);
    }

    /// <summary>A folder is a project to open, and a file is one to upload: for the field that waits for one, or for a new entry.</summary>
    public void Drop(IStorageItem? item, bool more = false)
    {
        if (more) { Say("Drop one file or folder at a time"); return; }
        var path = item?.TryGetLocalPath();
        // The file that makes a folder a project means that folder.
        if (item is IStorageFile && Path.GetFileName(path) == "aronia.json") { path = Path.GetDirectoryName(path); }
        else if (item is IStorageFile && path is not null)
        {
            if (_workspace is null) { Say("Open an environment first, to upload a file to it"); }
            else if (Overlays.Open) { Say("Close what is open first, and drop the file again"); }
            else if (_awaits is { } use) { (_awaits, _drops) = (null, _drops + 1); Upload(path, use); }
            else { Upload(path, Place == _operations ? _operations?.Awaits : null); }
            return;
        }
        if (path is null) { Say("Drop a file here to upload it, or a project's folder to open it"); return; }
        OpenProject(path);
    }

    /// <summary>The project's host answers now. Only when it is what the window couldn't open is it opened by itself.</summary>
    private void OnHostReady()
    {
        if (_unreached is { } url && url == _project.Project?.Dev?.Address && _environment is { } environment && _workspace is null && !_connecting) { Open(environment); }
    }

    public void GoTo(EnvironmentRef environment)
    {
        if (_workspace?.Environment.Url == environment.Url) { Go(_content); return; }
        Show(_content);
        Open(environment);
    }

    // Closing. What was started here is stopped first, or the person is told what goes on.

    private enum Leaving { No, Waiting, GivingUp, Stopping, Ending, Now }
    private Leaving _leaving;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        // The system stops every program itself, and the project stops when this one ends.
        if (e.Cancel) { return; }
        if (e.CloseReason != WindowCloseReason.OSShutdown && (_editing.Unsaved.Count > 0 || _editing.Written.Count > 0 || _operations?.Uploading is not null || _push?.Sending is not null)) { e.Cancel = true; _ = LeaveWorkAsync(); return; }
        if (_leaving == Leaving.Now || !(_project.Busy || _project.Plans.Running || _project.Plans.Sending) || e.CloseReason == WindowCloseReason.OSShutdown) { return; }
        e.Cancel = true;
        if (_leaving == Leaving.No && _project.Plans.Running) { _leaving = Leaving.Waiting; _ = WaitAsync(); }
        // A sending of files changes no content, so it is stopped at once, and has a moment to end its program.
        else if (_leaving == Leaving.Waiting || _leaving == Leaving.No && _project.Plans.Sending) { _leaving = Leaving.GivingUp; _ = GiveUpAsync(); }
        else if (_leaving == Leaving.No) { _leaving = Leaving.Stopping; _ = LeaveAsync(_project.StopAsync); }
        else if (_leaving == Leaving.Stopping) { _leaving = Leaving.Ending; _ = _project.AbandonAsync(); }
    }

    private bool _asks;

    /// <summary>Asks what to do with a file that is being sent and with text that isn't saved, and closes the window when nothing is left of them.</summary>
    private async Task LeaveWorkAsync()
    {
        if (_asks) { return; }
        _asks = true;
        var may = await LeaveSendingAsync("close the window") && await _editing.LeaveAllAsync("close the window");
        _asks = false;
        if (may) { Close(); }
    }

    /// <summary>Asks what to do with a file that is being sent, when there is one.</summary>
    /// <param name="what">What the person is about to do, as in "Before you ...".</param>
    /// <returns>Whether they may go on. Not after waiting for a file that didn't arrive, since they would never learn of it.</returns>
    private async Task<bool> LeaveUploadAsync(string what)
    {
        if (_operations is not { Uploading: { Review: { } review, Steps: { } steps, Running: { } running } work } place) { return true; }
        var workspace = _workspace;
        var answer = await LeaveCard.ShowAsync(Overlays, review.Upload!.Name, review.Environment.Name, what, steps, running);
        if (answer == LeaveCard.Upload.Stay || workspace != _workspace) { return false; }
        if (answer == LeaveCard.Upload.Stop)
        {
            steps.Stop();
            await Task.WhenAny(running, Task.Delay(LastWord));
            // Without its last word, the upload tells that itself when it comes.
            if (running.IsCompletedSuccessfully) { Say(OperationsPlace.Became(review, running.Result)); }
        }
        else if (await running is var outcome and Outcome.Done) { Say(OperationsPlace.Became(review, outcome)); }
        else { Show(place); place.Open(work.Operation); return false; }
        return workspace == _workspace;
    }

    /// <summary>Waits for what is changed in the project's content or files, and then goes on closing.</summary>
    private async Task WaitAsync()
    {
        Overlays.Close(false);
        _project.Closing = true;
        Go(_project);
        _project.ShowContent();
        _project.Focus();
        var whole = await _project.Plans.Ended;
        // The window was closed again, which goes on by itself.
        if (_leaving != Leaving.Waiting) { return; }
        if (whole) { await CloseAsync(); return; }
        // Nobody would learn of it otherwise.
        _leaving = Leaving.No;
        _project.Closing = false;
        Say("It didn't end as the review said. Close the window again when you have read what came of it.");
    }

    /// <summary>How long a run that was told to stop has to say what it did, before the window closes without it.</summary>
    private static readonly TimeSpan LastWord = TimeSpan.FromSeconds(2);

    private async Task GiveUpAsync()
    {
        var ended = _project.Plans.Ended;
        _project.Plans.StopWaiting();
        await Task.WhenAny(ended, Task.Delay(LastWord));
        await CloseAsync();
    }

    private async Task CloseAsync()
    {
        if (_project.Busy) { _leaving = Leaving.Stopping; await LeaveAsync(_project.StopAsync); return; }
        _leaving = Leaving.Now;
        Close();
    }

    private async Task LeaveAsync(Func<Task> stop)
    {
        // A review can't be agreed to while the host goes down.
        _project.Plans.Quit();
        Overlays.Close(false);
        _project.Closing = true;
        Go(_project);
        await stop();
        _project.Closing = false;
        // It couldn't clean up after itself. Whoever closed it twice was told that before.
        if (_project.State.Phase == DevPhase.Failed && _leaving != Leaving.Ending || _project.Busy)
        {
            _leaving = _project.Busy ? Leaving.Now : Leaving.No;
            Say(_project.Busy ? "The project can't be stopped. Close the window again to leave it running." : "Not everything was stopped. Close the window again when you have read what is left.");
            return;
        }
        _leaving = Leaving.Now;
        Close();
    }

    // The frame's own parts.

    private bool Production => _workspace?.EnvironmentKind.Equals("production", StringComparison.OrdinalIgnoreCase) == true;

    private void Chip()
    {
        ThroughChip();
        var name = _workspace?.Environment.Name ?? _environment?.Name;
        var kind = _workspace?.EnvironmentKind;
        var text = Ui.Across(8, Ui.Icon(Ui.Server, Production ? Ui.Bad : Ui.Ink2, 15), Ui.Text(name ?? "No environment", 13, weight: FontWeight.SemiBold));
        if (kind is not null && !kind.Equals(name, StringComparison.OrdinalIgnoreCase)) { text.Children.Add(Ui.Text(kind, 13, Production ? Ui.Bad : Ui.Ink3, Production ? FontWeight.SemiBold : FontWeight.Normal)); }
        else if (Production) { ((TextBlock)text.Children[1]).Foreground = Ui.Bad; }
        if (_environment is not null && _environment.Url.Authority != name && ShowsAddress) { text.Children.Add(Ui.Text(_environment.Url.Authority, 12, Ui.Ink3, mono: true)); }
        var tap = new Tap(text, ChooseEnvironment, $"Environment: {name ?? "none"}{(kind is null ? "" : ", " + kind)}", new(9, 3)) { Rest = Production ? Ui.BadSoft : Brushes.Transparent, Edge = Production ? Ui.Bad : null, Over = Production ? Ui.BadSoft : Ui.Hover };
        ToolTip.SetTip(tap, Ui.Keys("Open another environment (Ctrl+O)"));
        _chip.Child = tap;
        _top.Background = Production ? Ui.Bad : Brushes.Transparent;
        _top.Height = Production ? 3 : 0;
    }

    /// <summary>Below this width the top bar leaves out what the tips say too.</summary>
    private const double Roomy = 1100, Wide = 1400;
    /// <summary>The changeset's name takes the address's room, so that the places stay in sight.</summary>
    private bool ShowsAddress => Bounds.Width == 0 || Bounds.Width >= (_changesets.Current is not null ? Wide : _changesets.Can ? Roomy : 0);
    private (string?, string?, bool, bool, bool)? _shown;

    /// <summary>What content is read through, beside the environment. A host that can't do it gets no control for it.</summary>
    private void ThroughChip()
    {
        var (now, roomy) = (_changesets.Current, Bounds.Width >= Roomy || Bounds.Width == 0);
        var shows = _workspace is not null && (_changesets.Can || now is not null);
        // It is made again only when it says something else, or it would lose the focus.
        if (_shown == (now?.Title, now?.State, shows, roomy, now is null)) { return; }
        _shown = (now?.Title, now?.State, shows, roomy, now is null);
        if (!shows) { _through.Child = null; return; }
        var name = Ui.Text(now is null ? "No changeset" : _changesets.CurrentName, 13, now is null ? Ui.Ink2 : Ui.SoftInk, now is null ? FontWeight.Normal : FontWeight.SemiBold);
        name.MaxWidth = roomy ? 300 : 130;
        var text = Ui.Across(7, Ui.Icon(Ui.Layers, now is null ? Ui.Ink3 : Ui.SoftInk, 15), name);
        if (now is not null) { text.Children.Add(Ui.Text(now.State, 12.5, Ui.Ink2)); }
        var tap = new Tap(text, _changesets.Choose, now is null ? "Changeset: none" : $"Changeset: {_changesets.CurrentName}, {now.State}", new(8, 3)) { Rest = now is null ? Brushes.Transparent : Ui.Soft, Edge = now is null ? null : Ui.Accent };
        ToolTip.SetTip(tap, Ui.Keys(now is null ? "Show content as a changeset has it (Ctrl+E)" : $"{now.Title}\n{now.State}{(now.Owner.Length > 0 ? ", " + now.Owner : "")}\nContent is shown as this changeset has it. Choose another (Ctrl+E)"));
        _through.Child = now is null ? tap : Ui.Across(1, tap, Ui.IconButton(Ui.Cross, "Leave the changeset", LeaveChangeset, "Ctrl+Shift+E"));
    }

    private void ShowEdit(EntryEdit edit) { if (_workspace is null) { return; } if (Place != _content) { Go(_content); } _content.Show(edit); }

    /// <summary>What isn't saved is told wherever the person is, and leads there.</summary>
    private void Unsaved()
    {
        var count = _editing.Unsaved.Count;
        if (count == 0) { _unsaved.Child = null; return; }
        var text = count == 1 ? "1 entry not saved" : $"{count:N0} entries not saved";
        if (_unsaved.Child is Tap { Child: TextBlock now } && now.Text == text) { return; }
        _unsaved.Child = new Tap(Ui.Text(text, 12, Ui.Warn, FontWeight.Medium), ChooseUnsaved, text, new(5, 0));
    }

    private void ChooseUnsaved()
    {
        if (_editing.Unsaved is not { Count: > 0 } unsaved) { return; }
        if (unsaved.Count == 1) { ShowEdit(unsaved[0]); return; }
        Menu.Show(Overlays, _unsaved.Child ?? _unsaved, "Not saved", unsaved.Select(e => new Menu.Item($"{e.Title}: {string.Join(", ", e.Changed.Select(t => t.Field.Key))}", () => ShowEdit(e))));
    }

    private void LeaveChangeset() { _changesets.LeaveAsked(); if (!Overlays.Open) { FocusPlace(); } }

    private void OnChangeset()
    {
        _editing.OnChangeset();
        _content.Through(_changesets.Current, _changesets.CurrentName, _changesets.Ended);
        var told = _changesets.Told;
        _told.IsVisible = told is not null;
        if (told is not null)
        {
            var text = Ui.Text(told, 13, Ui.Ink, wrap: true);
            text.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            _told.Child = Ui.Cells("*,Auto", "Auto", text.At(), Ui.IconButton(Ui.Cross, "Close the message", () => { _changesets.Tell(null); FocusPlace(); }).At(1));
        }
        Update();
    }

    private void Sidebar()
    {
        // A place without a sidebar leaves it in its state for the next one.
        if (Place.Side is { } side) { _side.Child = side; }
        (_sideTap.IsEnabled, _sideTap.Opacity) = (Place.Side is not null, Place.Side is not null ? 1 : .4);
        _side.IsVisible = Settings.Sidebar && Place.Side is not null && _workspace is not null;
        Place.View.IsVisible = _workspace is not null || !Place.NeedsEnvironment;
        _state.IsVisible = _workspace is null && Place.NeedsEnvironment && _state.Child is not null;
    }

    public void Update()
    {
        Chip();
        Strip();
        Sidebar();
        var places = _ways.Where(w => w.Group == "Places").Select(w => (w.Title["Go to ".Length..], w.Keys, w.Run!)).ToList();
        _placeBar.Show(places, Math.Max(0, places.FindIndex(p => p.Item1 == Place.Title)));
        _back.IsVisible = _past.Count > 0;
        _uploadTap.IsVisible = _workspace is not null;
        if (_past.Count > 0) { ToolTip.SetTip(_back, Ui.Keys($"Back to {_past[^1].Place.Title} (Alt+Left)")); }
        var environment = _workspace is null ? _environment?.Name : _workspace.Environment.Name + (Production && _workspace.Environment.Name != "production" ? ", production" : "");
        Title = string.Join(" - ", new[] { Place.Subject, _changesets.CurrentName, environment, Product }.Where(t => !string.IsNullOrEmpty(t)));
        _who.Text = _workspace is null ? "" : $"{_workspace.Actor}, Aronia {_workspace.HostVersion}";
        _traffic.Text = _workspace?.Traffic is { Requests: > 0 } t ? $"{t.Requests:N0} {(t.Requests == 1 ? "request" : "requests")}, the last took {t.LastMilliseconds:0} ms" : "";
    }

    public void Say(string message) { _said.Text = message; _quiet.Stop(); _quiet.Start(); }

    public async void Copy(string text, string what)
    {
        try { if (Clipboard is { } board) { await board.SetTextAsync(text); Say($"Copied {what}"); } }
        catch (Exception e) { Say($"The clipboard can't be used: {e.Message}"); }
    }

    public async void Browse(Uri page)
    {
        // The address comes from the host's content, so nothing but a web page may be started from it.
        if (page.Scheme is not ("http" or "https")) { Say("That address isn't a web page"); return; }
        try { if (!await Launcher.LaunchUriAsync(page)) { Say("No browser could be opened"); } } catch (Exception e) { Say(e.Message); }
    }

    // Themes.

    public void Choose(ThemeChoice theme) { Settings.Theme = theme; Settings.Touch(); FollowTheme(); }

    public void FollowTheme() => Ui.SetDark(Settings.Theme == ThemeChoice.Dark || (Settings.Theme == ThemeChoice.System && Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark));

    // Commands.

    public IEnumerable<Command> Commands => _commands.Concat(Place.Commands).Concat(_ways);

    public void Run(string title) => Run(Commands.First(c => c.Title == title));

    private void Run(Command command)
    {
        Overlays.Close();
        command.Run!();
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (Commands.FirstOrDefault(c => c.Matches(e) && c.CanRun) is not { } command) { return; }
        e.Handled = true;
        Run(command);
    }

    public async void ShowPalette()
    {
        var all = Commands.Where(c => c.CanRun && c.Title != "Run a command").Select(c => new Choice(c.Title, null, c.Keys is null ? null : Ui.Keys(c.Keys.Split(", ")[0]), () => Run(c))).ToList();
        // The operations come after the commands, which are fewer and wanted more often.
        IEnumerable<Choice> Ops() => _operations?.All.Select(o => new Choice(o.Name, o.Blocked ?? o.Summary, o.Blocked is null ? Inputs.Word(o) : "can't be run", () => { Overlays.Close(false); Go(Operations); Operations.Open(o); })) ?? [];
        var list = new Chooser("Find a command", "Find a command or an operation", "No command or operation has that name.", text => Chooser.Matching(all, text).Concat(Chooser.Matching(Ops(), text)));
        Overlays.Show(Overlays.Card(list, 640).Named("Commands"), list.Box);
        if (_workspace is not { } workspace || _operations?.All.Count > 0) { return; }
        // They are read when somebody first looks for one, here or in their own place.
        if (_entered.Add(Operations)) { Operations.Enter(workspace); }
        await Operations.ReadAsync();
        if (list.IsEffectivelyVisible) { list.Fill(keep: true); }
    }

    public void ShowShortcuts() => Overlays.Show(Shortcuts.Card(Commands, () => Overlays.Close()));

    private void ShowFindEntry()
    {
        if (_workspace is { } workspace) { FindEntry.Show(this, workspace); }
    }
}
