using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// Finds an entry by an id, an address or words, over a text box and a list. The same view is a picker:
/// <see cref="PickAsync"/> shows it and returns the chosen entry, or null when it is closed.
/// </summary>
public sealed class FindEntry : UserPanel
{
    /// <summary>How long typing must rest before the host is asked.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(200);

    private readonly IWorkspace _workspace;
    private readonly string? _type;
    // When it is limited to more types than one, which the host can't be asked for together.
    private readonly IReadOnlyList<string> _types;
    private readonly TextBox _box;
    private readonly StackPanel _list = new() { Margin = new(6, 0, 6, 6) };
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _note = Ui.Text("", 13, Ui.Ink3, wrap: true);
    private readonly List<FoundEntry> _entries = [];
    private readonly Dictionary<int, Tap> _rows = [];
    private CancellationTokenSource _search = new();
    private string? _next;
    private string _noteText = "";
    private IBrush _noteInk = Ui.Ink3;
    private int _round;
    private int _at = -1;
    private bool _loading, _paging;
    private string? _moreError;

    public TextBox Box => _box;
    public IReadOnlyList<FoundEntry> Entries => _entries;
    public int Selected => _at;
    public FoundEntry? Current => _at >= 0 && _at < _entries.Count ? _entries[_at] : null;
    public string? Next => _next;
    public bool Loading => _loading || _paging;
    public string Message => _noteText;
    public FoundEntry? Result { get; private set; }

    /// <summary>The entry the person chose.</summary>
    public event Action<FoundEntry>? Chosen;

    /// <summary>The person closed the search with Escape.</summary>
    public event Action? Cancelled;

    /// <param name="workspace">The open environment to search.</param>
    /// <param name="type">Only entries of this type, or null for every type.</param>
    public FindEntry(IWorkspace workspace, string? type = null) : this(workspace, string.IsNullOrWhiteSpace(type) ? [] : [type.Trim()]) { }

    /// <param name="types">Only entries of these types. None is every type.</param>
    public FindEntry(IWorkspace workspace, IReadOnlyList<string> types)
    {
        var type = types.Count == 1 ? types[0] : null;
        (_workspace, _types) = (workspace, types.Count > 1 ? types : []);
        _type = string.IsNullOrWhiteSpace(type) ? null : type.Trim();
        _box = Ui.Input("Find an entry", _type is null ? "Find an entry by id, address or words" : $"Find an entry of type {_type} by id, address or words", mono: false, 15);
        _box.TextChanged += (_, _) => OnText();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        _noteText = Intro;
        _note.Text = _noteText;
        _note.Foreground = _noteInk;
        _list.Children.Add(_note.Margin(8, 6, 8, 8));
        _scroll = Ui.Scroll(_list, default);
        _scroll.MaxHeight = 460;
        var head = Ui.Box(Ui.Cells("Auto,*,Auto", "Auto",
            Ui.Icon(Ui.Search, Ui.Accent).At(),
            _box.Margin(10).At(1),
            Ui.Text(Ui.Keys(FindEntryCommand.Keys), 12, Ui.Ink3, mono: true).At(2)), padding: new(14, 8), border: new(0, 0, 0, 1));
        Content = Ui.Cells("*", "Auto,*", head.Margin(0, 0, 0, 6).At(), _scroll.At(0, 1));
        DetachedFromVisualTree += (_, _) => _search.Cancel();
    }

    private string Intro => _types.Count > 0 ? $"Type an id, an address or words. Only entries of these types are shown: {string.Join(", ", _types)}." : _type is null ? "Type an id, an address or words." : $"Type an id, an address or words. Only {_type} entries are shown.";

    /// <summary>Shows the finder over the window; Enter opens the chosen entry in Content.</summary>
    public static FindEntry Show(IFrame frame, IWorkspace workspace, string? type = null)
    {
        var find = new FindEntry(workspace, type);
        var card = Overlays.Card(find, 760).Named("Find an entry");
        find.Chosen += entry =>
        {
            if (frame.Overlays.Children.Contains(card)) { frame.Overlays.Close(false); }
            frame.Follow(new EntryTarget(entry.Entry, entry.Locale), "Find an entry");
        };
        find.Cancelled += () => { if (frame.Overlays.Children.Contains(card)) { frame.Overlays.Close(); } };
        frame.Overlays.Show(card, find._box);
        return find;
    }

    /// <summary>
    /// Shows the finder as a picker and returns the entry chosen, or null when it is closed. Limited to
    /// <paramref name="type"/> when given.
    /// </summary>
    public static Task<FoundEntry?> PickAsync(IFrame frame, IWorkspace workspace, string? type, CancellationToken ct) => PickOfAsync(frame, workspace, type is null ? [] : [type], ct);

    /// <summary>The same for a reference that may point to several types. None is every type.</summary>
    public static Task<FoundEntry?> PickOfAsync(IFrame frame, IWorkspace workspace, IReadOnlyList<string> types, CancellationToken ct)
    {
        var done = new TaskCompletionSource<FoundEntry?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var find = new FindEntry(workspace, types);
        var card = Overlays.Card(find, 760).Named("Find an entry");
        void Close() { if (frame.Overlays.Children.Contains(card)) { frame.Overlays.Close(); } }
        // The answer comes before the card goes: a card that goes for any other reason, such as a click beside it, is a null.
        find.Chosen += entry => { done.TrySetResult(entry); Close(); };
        find.Cancelled += Close;
        find.DetachedFromVisualTree += (_, _) => done.TrySetResult(null);
        frame.Overlays.Show(card, find._box);
        var stop = ct.Register(() => Dispatcher.UIThread.Post(() => { if (done.TrySetCanceled(ct)) { Close(); } }));
        _ = done.Task.ContinueWith(_ => stop.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return done.Task;
    }

    private void OnText()
    {
        _search.Cancel();
        _search = new CancellationTokenSource();
        var round = ++_round;
        _entries.Clear();
        _rows.Clear();
        _next = null;
        _moreError = null;
        _at = -1;
        _loading = false;
        _paging = false;
        var text = (_box.Text ?? "").Trim();
        if (text.Length == 0)
        {
            _noteText = Intro;
            _noteInk = Ui.Ink3;
            Render();
            return;
        }
        _loading = true;
        _noteText = "Searching";
        _noteInk = Ui.Ink3;
        Render();
        _ = SearchAsync(text, round, _search.Token);
    }

    private async Task SearchAsync(string text, int round, CancellationToken ct)
    {
        try
        {
            if (Pause > TimeSpan.Zero) { await Task.Delay(Pause, ct); }
            var answer = await AskAsync(text, null, ct);
            if (ct.IsCancellationRequested || round != _round) { return; }
            _loading = false;
            _entries.AddRange(answer.Entries);
            _next = string.IsNullOrEmpty(answer.Next) ? null : answer.Next;
            if (_entries.Count == 0)
            {
                _noteText = LooksLikeAddress(text) ? "No entry has this address." : "No entry matches.";
                _noteInk = Ui.Ink3;
                _at = -1;
                Render();
                return;
            }
            _at = 0;
            Render();
            Mark(_at);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A newer search replaced this one, or the overlay closed.
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested || round != _round) { return; }
            _loading = false;
            _entries.Clear();
            _rows.Clear();
            _next = null;
            _at = -1;
            _noteText = e is DevToolsException { Hint: { Length: > 0 } hint } && hint != e.Message ? $"{e.Message}\n{hint}" : e.Message;
            _noteInk = Ui.Bad;
            Render();
        }
    }

    /// <summary>One page of what fits. With several types the pages are looked through until some entries are found, though not without end.</summary>
    private async Task<FoundEntries> AskAsync(string text, string? after, CancellationToken ct)
    {
        for (var left = 4; ; left--)
        {
            var answer = await _workspace.FindAsync(text, _type, after, ct);
            if (_types.Count == 0) { return answer; }
            var found = answer.Entries.Where(e => _types.Contains(e.Entry.Type)).ToList();
            if (found.Count > 0 || string.IsNullOrEmpty(answer.Next) || left == 0) { return answer with { Entries = found }; }
            after = answer.Next;
        }
    }

    private async Task LoadMoreAsync(bool selectNew)
    {
        if (_next is not { } after || _paging || _loading) { return; }
        var round = _round;
        var ct = _search.Token;
        var before = _entries.Count;
        _paging = true;
        _moreError = null;
        Render();
        try
        {
            var answer = await AskAsync((_box.Text ?? "").Trim(), after, ct);
            if (ct.IsCancellationRequested || round != _round) { return; }
            _paging = false;
            _entries.AddRange(answer.Entries);
            _next = string.IsNullOrEmpty(answer.Next) ? null : answer.Next;
            Render();
            if (_entries.Count > before)
            {
                Mark(selectNew ? before : Math.Min(Math.Max(0, _at), _entries.Count - 1));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested || round != _round) { return; }
            _paging = false;
            _moreError = e is DevToolsException { Hint: { Length: > 0 } hint } && hint != e.Message ? $"{e.Message}\n{hint}" : e.Message;
            Render();
        }
    }

    private bool LooksLikeAddress(string text)
    {
        if (text.StartsWith('/') || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || Guid.TryParse(text.Split(':', '@')[0], out _))
        {
            return true;
        }
        foreach (var site in _workspace.Sites)
        {
            if (text.StartsWith(site.Id + ":/", StringComparison.Ordinal) || text.StartsWith(site.Id + ":", StringComparison.Ordinal) && text.Contains(":/", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private void Render()
    {
        _list.Children.Clear();
        _rows.Clear();
        if (_entries.Count == 0)
        {
            _note.Text = _noteText;
            _note.Foreground = _noteInk;
            _list.Children.Add(_note.Margin(8, 6, 8, 8));
            return;
        }
        for (var i = 0; i < _entries.Count; i++)
        {
            var index = i;
            var found = _entries[i];
            var title = string.IsNullOrWhiteSpace(found.Entry.Title) ? "(no title)" : found.Entry.Title;
            var top = Ui.Cells("*,Auto,Auto,Auto", "Auto",
                Ui.Text(title, 13.5, Ui.Ink, FontWeight.Medium).At(),
                Ui.Text(found.Entry.Type, 12, Ui.Ink3, mono: true).Margin(8, 0, 0, 0).At(1),
                Ui.Text(found.Locale ?? "", 12, Ui.Ink3, mono: true).Margin(8, 0, 0, 0).At(2),
                Ui.StatusText(found.Status, 12).Margin(10, 0, 0, 0).At(3));
            var lines = Ui.Down(2, top);
            lines.Children.Add(Ui.Text(string.IsNullOrEmpty(found.Url) ? found.Entry.Id.ToString() : found.Url, 12, string.IsNullOrEmpty(found.Url) ? Ui.Ink3 : Ui.Ink2, mono: true));
            if (!string.IsNullOrEmpty(found.Snippet))
            {
                lines.Children.Add(Ui.Text(found.Snippet.ReplaceLineEndings(" "), 12.5, Ui.Ink2, wrap: true));
            }
            var name = $"{title}, {found.Entry.Type}{(found.Locale is null ? "" : ", " + found.Locale)}, {found.Status}";
            var row = new Tap(lines, () => Choose(found), name, new(8, 5)) { Quiet = true };
            _rows[index] = row;
            _list.Children.Add(row);
        }
        if (_moreError is not null)
        {
            _list.Children.Add(Ui.Text(_moreError, 12.5, Ui.Bad, wrap: true).Margin(8, 5, 8, 8));
        }
        else if (_next is not null && !_paging)
        {
            _list.Children.Add(new Tap(Ui.Text("Read more", 12.5, Ui.Accent), () => _ = LoadMoreAsync(false), "Read more", new(7, 2)) { Quiet = true });
        }
        if (_paging)
        {
            _list.Children.Add(Ui.Text("Reading more", 12.5, Ui.Ink3).Margin(8, 4, 8, 8));
        }
        if (_at >= 0 && _rows.TryGetValue(_at, out var selected))
        {
            selected.On = true;
        }
    }

    private void Mark(int at)
    {
        if (_entries.Count == 0)
        {
            _at = -1;
            return;
        }
        if (_at >= 0 && _rows.TryGetValue(_at, out var old))
        {
            old.On = false;
        }
        _at = Math.Clamp(at, 0, _entries.Count - 1);
        if (_rows.TryGetValue(_at, out var now))
        {
            now.On = true;
            now.BringIntoView();
        }
        var chosen = _entries[_at];
        AutomationProperties.SetHelpText(_box, chosen.Entry.Title ?? chosen.Entry.Id.ToString());
    }

    private void Move(int step)
    {
        if (_entries.Count == 0) { return; }
        var to = _at + step;
        if (to >= _entries.Count)
        {
            if (_next is not null && !_paging) { _ = LoadMoreAsync(true); }
            return;
        }
        Mark(Math.Max(0, to));
        if (_at == _entries.Count - 1 && _next is not null && !_paging) { _ = LoadMoreAsync(false); }
    }

    private void Choose(FoundEntry entry)
    {
        Result = entry;
        _search.Cancel();
        Chosen?.Invoke(entry);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) { return; }
        switch (e.Key)
        {
            case Key.Escape:
                if (Cancelled is not null)
                {
                    e.Handled = true;
                    Cancelled.Invoke();
                }
                break;
            case Key.Down:
                e.Handled = true;
                Move(1);
                break;
            case Key.Up:
                e.Handled = true;
                Move(-1);
                break;
            case Key.PageDown:
                e.Handled = true;
                Move(10);
                break;
            case Key.PageUp:
                e.Handled = true;
                Move(-10);
                break;
            case Key.Enter:
                e.Handled = true;
                if (Current is { } entry) { Choose(entry); }
                break;
        }
    }
}
