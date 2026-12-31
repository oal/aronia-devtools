using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>One snapshot of a table's rows and columns. Refresh builds a new one and publishes it in one write.</summary>
internal sealed class TableState
{
    private int _count;

    public TableState(int columns)
    {
        Columns = new ColumnData[columns];
        Detailed = new RowFlags();
        Claimed = new Chunks<byte>();
        Edited = new Chunks<long>();
        Shared = new Chunks<byte>();
        Ids = new Chunks<Guid>();
        Rows = new ConcurrentDictionary<Guid, int>();
    }

    public ColumnData[] Columns { get; }
    public RowFlags Detailed { get; }
    public Chunks<byte> Claimed { get; }
    public Chunks<Guid> Ids { get; }

    /// <summary>When each entry was last edited, which tells a refresh whether its fields are still the same.</summary>
    public Chunks<long> Edited { get; }

    /// <summary>The rows that show the shared draft in a changeset's view.</summary>
    public Chunks<byte> Shared { get; }
    public ConcurrentDictionary<Guid, int> Rows { get; }

    public int Count
    {
        get => Volatile.Read(ref _count);
        set => Volatile.Write(ref _count, value);
    }
}

/// <summary>
/// A queue of rows for detail workers. The current preferred rows (the ones on screen) are taken
/// first, then the listed rows in order. Scanning the small preferred list is cheap even for 20,000 rows.
/// </summary>
internal sealed class DetailQueue(Func<int[]> preferred)
{
    private readonly object _lock = new();
    private readonly Queue<int> _queue = new();
    private TaskCompletionSource? _signal;
    private bool _accepting = true;
    private bool _held;

    /// <summary>
    /// Gives out no row until <see cref="Release"/> or <see cref="Complete"/>, not even one on screen: the listing is
    /// bringing the fields itself.
    /// </summary>
    public void Hold()
    {
        lock (_lock)
        {
            _held = true;
        }
    }

    public void Release()
    {
        lock (_lock)
        {
            _held = false;
            WakeLocked();
        }
    }

    public void Add(int row)
    {
        lock (_lock)
        {
            _queue.Enqueue(row);
            WakeLocked();
        }
    }

    public void Complete()
    {
        lock (_lock)
        {
            _accepting = false;
            _held = false;
            WakeLocked();
        }
    }

    public void Wake()
    {
        lock (_lock)
        {
            WakeLocked();
        }
    }

    private void WakeLocked()
    {
        var signal = _signal;
        _signal = null;
        signal?.TrySetResult();
    }

    public async ValueTask<int> NextAsync(TableState state, CancellationToken ct)
    {
        while (true)
        {
            int next;
            Task? wait = null;
            lock (_lock)
            {
                next = _held ? -1 : TakeLocked(state);
                if (next < 0)
                {
                    if (_queue.Count == 0 && !_accepting)
                    {
                        return -1;
                    }
                    _signal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = _signal.Task;
                }
            }
            if (next >= 0)
            {
                return next;
            }
            await wait!.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private int TakeLocked(TableState state)
    {
        foreach (var row in preferred())
        {
            if (row < 0 || row >= state.Count)
            {
                continue;
            }
            if (state.Detailed.Get(row) != 0 || state.Claimed.Get(row) != 0)
            {
                continue;
            }
            state.Claimed.Set(row, 1);
            return row;
        }
        while (_queue.Count > 0)
        {
            var row = _queue.Dequeue();
            if (row < 0 || row >= state.Count)
            {
                continue;
            }
            if (state.Detailed.Get(row) != 0 || state.Claimed.Get(row) != 0)
            {
                continue;
            }
            state.Claimed.Set(row, 1);
            return row;
        }
        return -1;
    }
}

/// <summary>
/// A type's entries as rows, filled in the background: entries.find lists a page at a time and a bounded
/// group of workers reads entries.get for the fields. Values are stored by column and published by the
/// row's detailed flag and the row count, so readers take no lock per cell.
/// </summary>
internal sealed class EntryTable : ITable, IDisposable
{
    public const int MaxRows = 20000;
    public const int PageSize = 100;
    public const int DetailWorkers = 6;
    public const int MaxRichText = 500;
    /// <summary>So many entries of the shared draft are read one by one. For more it takes fewer requests to list the drafts.</summary>
    public const int SharedAlone = 10;

    private static readonly string[] StatusNames = ["published", "changed", "draft", "scheduled"];

    private readonly Workspace _workspace;
    private readonly SchemaTypeInfo _schema;
    private readonly string? _locale;
    private readonly Guid? _changeset;
    private readonly TypeInfo _type;
    private readonly Column[] _columns;
    private readonly int[] _fieldColumns;
    /// <summary>Held while one row is written, so that a save and an older answer don't mix.</summary>
    private readonly object _rowLock = new();
    private Dictionary<Guid, EntryDetail>? _savedMeanwhile;
    private readonly Dictionary<string, string[]> _enums;
    private readonly int _updatedAtColumn;
    private readonly int _updatedByColumn;
    private readonly int _siteColumn;
    private readonly int _localesColumn;
    private readonly int _urlColumn;
    private readonly int _idColumn;
    private readonly TaskCompletionSource _firstPage = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _firstPageLock = new();
    private readonly ConcurrentDictionary<string, string> _titles = new(StringComparer.Ordinal);
    private readonly object _changeLock = new();
    private readonly object _refreshLock = new();
    private int[] _preferred = [];
    private DetailQueue? _activeQueue;
    private Task? _refreshTask;
    private TableState _state;
    private CancellationTokenSource? _lifeCts;
    // The first load alone: a lost connection stops it, and a refresh must still be possible after that.
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _firstPageCts;
    private Task? _loadTask;
    private int _firstPageWaiters;
    private int _firstPageAbandoned;
    private int _detailed;
    private int _failed;
    private int _refused;
    private DevToolsException? _refusedError;
    private int _listingDone;
    private int _complete;
    private int _truncated;
    private DevToolsException? _error;
    private long _lastChange;
    private bool _changePending;
    private int _pumpRunning;
    private TaskCompletionSource? _finalDone;
    private int _disposed;

    public EntryTable(Workspace workspace, SchemaTypeInfo schema, string? locale, IReadOnlyDictionary<string, string[]> enums, Guid? changeset = null)
    {
        _workspace = workspace;
        _changeset = changeset;
        _schema = schema;
        _locale = locale;
        _enums = new Dictionary<string, string[]>(enums, StringComparer.Ordinal);
        _type = new TypeInfo(schema.Key, schema.Label, schema.Kind, schema.Description, null, FieldListing.Info(schema.Fields, enums)) { New = schema.New, AssetKind = schema.AssetKind };

        var list = new List<Column>();
        var titleField = schema.TitleField;
        var titleKey = titleField is { Length: > 0 } ? titleField : "title";
        var titleFieldIndex = titleField is { Length: > 0 }
            ? Enumerable.Range(0, schema.Fields.Count).FirstOrDefault(i => schema.Fields[i].Key.Equals(titleField, StringComparison.Ordinal), -1)
            : -1;
        list.Add(new EntryColumn(this, 0, titleKey, ColumnKind.Text));
        list.Add(new EntryColumn(this, 1, "status", ColumnKind.Status));
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            titleKey, "title", "status", "updatedAt", "updatedBy", "site", "locales", "url", "id",
        };
        _fieldColumns = new int[schema.Fields.Count];
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            // Computed values are shown with an entry in the drawer, not as grid columns.
            if (i == titleFieldIndex || field.Computed)
            {
                _fieldColumns[i] = -1;
                continue;
            }
            var key = UniqueKey(field.Key, used);
            var index = list.Count;
            list.Add(new EntryColumn(this, index, key, MapKind(field.Kind), DateData.ShapeOf(field.Kind)));
            _fieldColumns[i] = index;
        }
        _updatedAtColumn = list.Count;
        list.Add(new EntryColumn(this, _updatedAtColumn, "updatedAt", ColumnKind.Date));
        _updatedByColumn = list.Count;
        list.Add(new EntryColumn(this, _updatedByColumn, "updatedBy", ColumnKind.Text));
        _siteColumn = list.Count;
        list.Add(new EntryColumn(this, _siteColumn, "site", ColumnKind.Text));
        _localesColumn = list.Count;
        list.Add(new EntryColumn(this, _localesColumn, "locales", ColumnKind.Text));
        _urlColumn = list.Count;
        list.Add(new EntryColumn(this, _urlColumn, "url", ColumnKind.Text));
        _idColumn = list.Count;
        list.Add(new EntryColumn(this, _idColumn, "id", ColumnKind.Id));
        _columns = [.. list];
        _state = CreateState();
        _workspace.Session.WaitingChanged += OnWaitingChanged;
    }

    private static string UniqueKey(string key, HashSet<string> used)
    {
        if (used.Add(key))
        {
            return key;
        }
        var candidate = "fields." + key;
        if (used.Add(candidate))
        {
            return candidate;
        }
        for (var n = 2; ; n++)
        {
            candidate = $"fields.{key}.{n}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private void OnWaitingChanged() => SignalChanged();

    internal static ColumnKind MapKind(string kind) => kind switch
    {
        "text" or "slug" or "link" => ColumnKind.Text,
        "enum" => ColumnKind.Enum,
        "boolean" => ColumnKind.Boolean,
        "number" or "decimal" => ColumnKind.Number,
        "date" or "time" or "instant" => ColumnKind.Date,
        "ref" or "asset" => ColumnKind.Ref,
        "refs" => ColumnKind.Refs,
        "richText" => ColumnKind.Rich,
        _ => ColumnKind.Json,
    };

    internal static string StatusOf(string? status, bool scheduled) => scheduled ? "scheduled" : status switch
    {
        "published" => "published",
        "changed" => "changed",
        "unpublished" or "draft" or null => "draft",
        _ => status,
    };

    public TypeInfo Type => _type;
    public string? Locale => _locale;
    public IReadOnlyList<Column> Columns => _columns;
    public int Count => Current.Count;

    public Loading Loading => new(Current.Count, Volatile.Read(ref _detailed), Volatile.Read(ref _complete) != 0,
        Volatile.Read(ref _truncated) != 0, Volatile.Read(ref _error))
    {
        ListingDone = Volatile.Read(ref _listingDone) != 0,
        Failed = Volatile.Read(ref _failed),
        WaitingUntil = _workspace.Session.BackgroundWaitingUntil,
    };

    public event Action? Changed;

    internal TableState Current => Volatile.Read(ref _state);

    public Guid Id(int row)
    {
        var state = Current;
        return (uint)row < (uint)state.Count ? state.Ids.Get(row) : Guid.Empty;
    }

    public string Title(int row) => _columns[0].Text(row) ?? "";

    public string Status(int row) => _columns[1].Text(row) ?? "draft";

    public bool FromSharedDraft(int row)
    {
        var state = Current;
        return (uint)row < (uint)state.Count && state.Shared.Get(row) != 0;
    }

    public int? RowOf(Guid id) => Current.Rows.TryGetValue(id, out var row) ? row : null;

    public void Prefer(IReadOnlyList<int> rows)
    {
        var state = Current;
        var list = new List<int>(rows.Count);
        var seen = new HashSet<int>();
        foreach (var row in rows)
        {
            if ((uint)row >= (uint)state.Count)
            {
                continue;
            }
            if (state.Detailed.Get(row) != 0)
            {
                continue;
            }
            if (seen.Add(row))
            {
                list.Add(row);
            }
        }
        Volatile.Write(ref _preferred, [.. list]);
        Volatile.Read(ref _activeQueue)?.Wake();
    }

    /// <summary>Starts listing; <see cref="WaitForFirstPageAsync"/> waits for the first page.</summary>
    public void Start()
    {
        _lifeCts = new CancellationTokenSource();
        _loadCts = CancellationTokenSource.CreateLinkedTokenSource(_lifeCts.Token);
        _firstPageCts = CancellationTokenSource.CreateLinkedTokenSource(_loadCts.Token);
        _loadTask = Task.Run(LoadAsync, CancellationToken.None);
    }

    public bool FirstPageFailed => _firstPage.Task.IsFaulted || _firstPage.Task.IsCanceled;

    public bool FirstPageAbandoned => Volatile.Read(ref _firstPageAbandoned) != 0;

    /// <summary>
    /// Waits for the first page of this table. Each caller has its own wait: a caller that cancels
    /// while another still waits doesn't cancel the shared first-page request.
    /// </summary>
    public async Task WaitForFirstPageAsync(CancellationToken ct)
    {
        if (_firstPage.Task.IsCompletedSuccessfully)
        {
            return;
        }
        lock (_firstPageLock)
        {
            _firstPageWaiters++;
        }
        var decremented = false;
        try
        {
            await _firstPage.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !_firstPage.Task.IsCompleted)
        {
            bool cancel;
            lock (_firstPageLock)
            {
                _firstPageWaiters--;
                decremented = true;
                cancel = _firstPageWaiters == 0;
            }
            if (cancel)
            {
                Volatile.Write(ref _firstPageAbandoned, 1);
                _workspace.Discard(this);
                try
                {
                    _firstPageCts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Already gone.
                }
            }
            throw;
        }
        finally
        {
            if (!decremented)
            {
                lock (_firstPageLock)
                {
                    _firstPageWaiters--;
                }
            }
        }
    }

    private async Task LoadAsync()
    {
        var ct = _loadCts!.Token;
        var state = Current;
        var initial = new DetailRun(state, live: true, canRetry: true, () => PreferredSnapshot(), ct);
        Volatile.Write(ref _activeQueue, initial.Queue);
        var workers = StartWorkers(initial);
        try
        {
            var firstToken = _firstPageCts!.Token;
            string? previewNext = null;
            var previewRows = false;
            var plain = _workspace.SelectSupport == SelectSupport.Unsupported;
            using (var doc = await _workspace.Session.GetJsonAsync(FindPath(null, select: false), RequestPriority.Person, firstToken).ConfigureAwait(false))
            {
                var root = doc.RootElement;
                var hasItems = TryItems(root, out var items);
                if (plain)
                {
                    var added = hasItems ? AddPage(items, initial.Queue) : 0;
                    _firstPage.TrySetResult();
                    if (added > 0)
                    {
                        SignalChanged();
                    }
                    if (hasItems && items.GetArrayLength() > 0 && Volatile.Read(ref _truncated) == 0)
                    {
                        previewNext = NextCursor(root);
                        previewRows = !string.IsNullOrEmpty(previewNext);
                    }
                }
                else
                {
                    // The first request is plain so the rows show as fast as before. The selected pages
                    // that follow bring the fields, starting over because a page with fields may hold
                    // fewer entries than a plain one.
                    initial.Queue.Hold();
                    var added = hasItems ? AddPreviewPage(items) : 0;
                    _firstPage.TrySetResult();
                    if (added > 0)
                    {
                        SignalChanged();
                    }
                    previewNext = hasItems ? NextCursor(root) : null;
                    previewRows = hasItems && items.GetArrayLength() > 0 && Volatile.Read(ref _truncated) == 0;
                }
            }
            if (plain)
            {
                if (previewRows)
                {
                    await LoadPlainPagesAsync(state, initial, previewNext, ct).ConfigureAwait(false);
                }
            }
            else if (previewRows)
            {
                await LoadWithSelectedPagesAsync(state, initial, previewNext, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            _firstPage.TrySetCanceled();
        }
        catch (DevToolsException e)
        {
            if (!_firstPage.Task.IsCompleted)
            {
                _firstPage.TrySetException(e);
            }
            Interlocked.CompareExchange(ref _error, e, null);
        }
        catch (Exception e)
        {
            var error = new DevToolsException(Failure.Unexpected, $"Reading entries failed: {e.Message}", null, e);
            if (!_firstPage.Task.IsCompleted)
            {
                _firstPage.TrySetException(error);
            }
            Interlocked.CompareExchange(ref _error, error, null);
        }

        MarkListingDone();
        initial.Queue.Complete();
        await Task.WhenAll(workers).ConfigureAwait(false);
        await FinishRetriesAsync(state, initial, live: true).ConfigureAwait(false);

        if (Volatile.Read(ref _error) is null && Volatile.Read(ref _detailed) == 0
            && Volatile.Read(ref _failed) > 0 && Volatile.Read(ref _refused) == Volatile.Read(ref _failed))
        {
            Volatile.Write(ref _error, Volatile.Read(ref _refusedError));
        }
        Volatile.Write(ref _complete, 1);
        await SignalFinalAsync().ConfigureAwait(false);
    }

    private static bool TryItems(JsonElement root, out JsonElement items)
    {
        if (root.TryGetProperty("items", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            items = array;
            return true;
        }
        items = default;
        return false;
    }

    private static string? NextCursor(JsonElement root) =>
        root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;

    private static bool AllHaveFields(JsonElement items)
    {
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("fields", out var fields)
                || fields.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// A refusal of the <c>select</c> parameter itself (an older host that doesn't know it), not a sign-in,
    /// rate limit, other bad input or server error: only the former means the host can't select.
    /// </summary>
    private static bool IsSelectRefusal(DevToolsException e)
    {
        if (e.InnerException is not HostStatusException { Status: 400 } problem)
        {
            return false;
        }
        foreach (var error in problem.Errors)
        {
            var pointer = error.Pointer.TrimStart('/');
            if ((pointer.Equals("select", StringComparison.OrdinalIgnoreCase)
                    || pointer.StartsWith("select/", StringComparison.OrdinalIgnoreCase))
                && NamesUnknownSelect(error.Message))
            {
                return true;
            }
        }
        return (e.Message.Contains("/select", StringComparison.Ordinal) || e.Message.Contains("'select'", StringComparison.Ordinal))
            && NamesUnknownSelect(e.Message);
    }

    private static bool NamesUnknownSelect(string text) =>
        text.Contains("isn't a property", StringComparison.Ordinal)
        || text.Contains("could not be mapped", StringComparison.Ordinal)
        || text.Contains("unknown", StringComparison.OrdinalIgnoreCase)
        || text.Contains("not supported", StringComparison.OrdinalIgnoreCase)
        || text.Contains("isn't a parameter", StringComparison.OrdinalIgnoreCase);

    private async Task<JsonDocument?> ReadSelectedPageAsync(string? cursor, CancellationToken ct)
    {
        try
        {
            return await _workspace.Session.GetJsonAsync(FindPath(cursor, select: true), RequestPriority.Person, ct).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (IsSelectRefusal(e))
        {
            _workspace.SelectSupport = SelectSupport.Unsupported;
            return null;
        }
    }

    /// <summary>Plain pages after the first one, with the fields filled in by the detail workers.</summary>
    private async Task LoadPlainPagesAsync(TableState state, DetailRun run, string? cursor, CancellationToken ct)
    {
        while (!string.IsNullOrEmpty(cursor))
        {
            using var doc = await _workspace.Session.GetJsonAsync(FindPath(cursor, select: false), RequestPriority.Person, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            var hasItems = TryItems(root, out var items);
            var added = hasItems ? AddPage(items, run.Queue) : 0;
            if (added > 0)
            {
                SignalChanged();
            }
            if (!hasItems || items.GetArrayLength() == 0 || Volatile.Read(ref _truncated) != 0)
            {
                return;
            }
            cursor = NextCursor(root);
            if (Current.Count >= MaxRows)
            {
                Volatile.Write(ref _truncated, 1);
                return;
            }
        }
    }

    /// <summary>
    /// Lists the type again from the start with <c>select=*</c>, filling the preview's rows and adding new
    /// ones. A short page is followed while it has a next cursor. If the host ignores or refuses
    /// <c>select</c>, the preview stays and the rest is read the old way.
    /// </summary>
    private async Task LoadWithSelectedPagesAsync(TableState state, DetailRun run, string? previewNext, CancellationToken ct)
    {
        string? cursor = null;
        while (true)
        {
            var page = await ReadSelectedPageAsync(cursor, ct).ConfigureAwait(false);
            if (page is null)
            {
                QueuePendingRows(state, run.Queue);
                await LoadPlainPagesAsync(state, run, previewNext, ct).ConfigureAwait(false);
                return;
            }
            var ignored = false;
            var ended = false;
            string? next = null;
            using (page)
            {
                var root = page.RootElement;
                if (!TryItems(root, out var items))
                {
                    ended = true;
                }
                else if (items.GetArrayLength() > 0 && !AllHaveFields(items))
                {
                    _workspace.SelectSupport = SelectSupport.Unsupported;
                    ignored = true;
                }
                else
                {
                    if (items.GetArrayLength() > 0)
                    {
                        _workspace.SelectSupport = SelectSupport.Supported;
                        if (AddSelectedPage(items, state) > 0)
                        {
                            SignalChanged();
                        }
                    }
                    if (items.GetArrayLength() == 0 || Volatile.Read(ref _truncated) != 0)
                    {
                        ended = true;
                    }
                    else if (Current.Count >= MaxRows)
                    {
                        Volatile.Write(ref _truncated, 1);
                        ended = true;
                    }
                    else
                    {
                        next = NextCursor(root);
                        ended = string.IsNullOrEmpty(next);
                    }
                }
            }
            if (ignored)
            {
                QueuePendingRows(state, run.Queue);
                await LoadPlainPagesAsync(state, run, previewNext, ct).ConfigureAwait(false);
                return;
            }
            if (ended)
            {
                break;
            }
            cursor = next;
        }
        if (await ReadSharedPagesAsync(state, ct).ConfigureAwait(false) is > 0 and var shared)
        {
            Interlocked.Add(ref _detailed, shared);
            SignalChanged();
        }
        // A preview row that a selected page didn't cover (an entry moved while listing) still gets read.
        QueuePendingRows(state, run.Queue);
    }

    /// <summary>
    /// Fills the rows that show the shared draft. A page read through the changeset has only default values for them, so when there are many, the
    /// drafts are listed once more outside it. What that doesn't cover is left to the detail workers. Returns how many rows it filled.
    /// </summary>
    private async Task<int> ReadSharedPagesAsync(TableState state, CancellationToken ct)
    {
        var wanted = new HashSet<Guid>();
        foreach (var (id, row) in state.Rows)
        {
            if (state.Shared.Get(row) != 0 && state.Detailed.Get(row) == 0)
            {
                wanted.Add(id);
            }
        }
        var filled = 0;
        if (wanted.Count <= SharedAlone)
        {
            return filled;
        }
        string? cursor = null;
        // Many other drafts may be in between. Then reading one by one is as good.
        for (var left = Math.Max(1, wanted.Count / 4); left > 0 && wanted.Count > 0; left--)
        {
            JsonDocument page;
            try
            {
                page = await _workspace.Session.GetJsonAsync(FindPath(cursor, select: true, drafts: true), RequestPriority.Person, ct).ConfigureAwait(false);
            }
            catch (DevToolsException e) when (e.InnerException is HostStatusException { Status: 400 })
            {
                return filled;
            }
            using (page)
            {
                var root = page.RootElement;
                if (!TryItems(root, out var items) || !AllHaveFields(items))
                {
                    return filled;
                }
                foreach (var item in items.EnumerateArray())
                {
                    if (JsonValues.GuidOf(item, "id") is { } id && wanted.Remove(id) && state.Rows.TryGetValue(id, out var row))
                    {
                        ApplyItemFields(state, row, item);
                        state.Detailed.Set(row, 1);
                        filled++;
                    }
                }
                cursor = NextCursor(root);
            }
            if (string.IsNullOrEmpty(cursor))
            {
                return filled;
            }
        }
        return filled;
    }

    private static void QueuePendingRows(TableState state, DetailQueue queue)
    {
        for (var row = 0; row < state.Count; row++)
        {
            if (state.Detailed.Get(row) == 0)
            {
                queue.Add(row);
            }
        }
        queue.Release();
    }

    private int[] PreferredSnapshot() => Volatile.Read(ref _preferred);

    private void MarkListingDone()
    {
        if (Interlocked.Exchange(ref _listingDone, 1) == 0)
        {
            SignalChanged();
        }
    }

    /// <param name="drafts">Only entries that aren't live, as the shared draft has them.</param>
    private string FindPath(string? cursor, bool select = false, bool drafts = false)
    {
        var path = $"api/authoring/v1/entries?type={Uri.EscapeDataString(_schema.Key)}&limit={PageSize}";
        if (select)
        {
            path += "&select=*";
        }
        if (_locale is not null)
        {
            path += $"&locale={Uri.EscapeDataString(_locale)}";
        }
        if (drafts)
        {
            path += "&status=draft";
        }
        else if (_changeset is { } changeset)
        {
            path += $"&changeset={changeset}";
        }
        if (cursor is not null)
        {
            path += $"&cursor={Uri.EscapeDataString(cursor)}";
        }
        return path;
    }

    private int AddPreviewPage(JsonElement items)
    {
        var state = Current;
        var added = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (state.Count >= MaxRows)
            {
                Volatile.Write(ref _truncated, 1);
                break;
            }
            if (ParseSummary(item) is not { } summary || state.Rows.ContainsKey(summary.Id))
            {
                continue;
            }
            var row = state.Count;
            WriteSummary(state, row, summary);
            state.Count = row + 1;
            added++;
        }
        return added;
    }

    private int AddPage(JsonElement items, DetailQueue queue)
    {
        var state = Current;
        var added = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (state.Count >= MaxRows)
            {
                Volatile.Write(ref _truncated, 1);
                break;
            }
            // An entry that is edited while the pages are read can come twice.
            if (ParseSummary(item) is not { } summary || state.Rows.ContainsKey(summary.Id))
            {
                continue;
            }
            var row = state.Count;
            WriteSummary(state, row, summary);
            state.Count = row + 1;
            queue.Add(row);
            added++;
        }
        return added;
    }

    /// <summary>
    /// Writes a page that came with <c>select=*</c>: rows already shown from the plain preview get their
    /// fields, new rows are added whole, and a repeated id is skipped. A row that shows the shared draft stays unread,
    /// because its fields here are default values. Returns how many rows changed.
    /// </summary>
    private int AddSelectedPage(JsonElement items, TableState state)
    {
        var changed = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (ParseSummary(item) is not { } summary)
            {
                continue;
            }
            if (state.Rows.TryGetValue(summary.Id, out var existing))
            {
                if (state.Detailed.Get(existing) != 0)
                {
                    continue;
                }
                WriteSummary(state, existing, summary);
                changed++;
                if (summary.Shared)
                {
                    continue;
                }
                ApplyItemFields(state, existing, item);
                state.Detailed.Set(existing, 1);
                Interlocked.Increment(ref _detailed);
                continue;
            }
            if (state.Count >= MaxRows)
            {
                Volatile.Write(ref _truncated, 1);
                break;
            }
            var row = state.Count;
            WriteSummary(state, row, summary);
            changed++;
            if (summary.Shared)
            {
                state.Count = row + 1;
                continue;
            }
            ApplyItemFields(state, row, item);
            state.Detailed.Set(row, 1);
            state.Count = row + 1;
            Interlocked.Increment(ref _detailed);
        }
        return changed;
    }

    private void ApplyItemFields(TableState state, int row, JsonElement item)
    {
        if (item.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
        {
            ApplyFields(state, row, fields);
        }
    }

    private Task[] StartWorkers(DetailRun run)
    {
        var workers = new Task[DetailWorkers];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var row = await run.Queue.NextAsync(run.State, run.Cancellation.Token).ConfigureAwait(false);
                        if (row < 0)
                        {
                            return;
                        }
                        await ReadOneAsync(run, row, run.Cancellation.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Stopped by dispose or a fatal error.
                }
            }, CancellationToken.None);
        }
        return workers;
    }

    private async Task ReadOneAsync(DetailRun run, int row, CancellationToken ct)
    {
        var state = run.State;
        try
        {
            using var doc = await _workspace.Session.GetJsonAsync(Workspace.EntryPath(state.Ids.Get(row), "", _locale, state.Shared.Get(row) != 0 ? null : _changeset), RequestPriority.Background, ct).ConfigureAwait(false);
            lock (_rowLock)
            {
                if (state.Detailed.Get(row) != 0)
                {
                    // It was saved while this answer was on its way, which may be older.
                    return;
                }
                if (doc.RootElement.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
                {
                    ApplyFields(state, row, fields);
                }
                state.Detailed.Set(row, 1);
            }
            Interlocked.Increment(ref run.Detailed);
            if (run.Live)
            {
                Interlocked.Increment(ref _detailed);
                SignalChanged();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DevToolsException e)
        {
            HandleRowFailure(run, row, e);
        }
        catch (Exception e)
        {
            HandleRowFailure(run, row, new DevToolsException(Failure.Unexpected, $"Reading an entry failed: {e.Message}", null, e));
        }
    }

    private void HandleRowFailure(DetailRun run, int row, DevToolsException e)
    {
        if (e.Failure == Failure.NotFound && !e.ChangesetGone)
        {
            // Gone between listing and reading: it stays pending and is counted as failed.
            Interlocked.Increment(ref run.Failed);
            if (run.Live)
            {
                Interlocked.Increment(ref _failed);
                SignalChanged();
            }
            return;
        }
        if (e.Failure == Failure.NotSignedIn || e.ChangesetGone
            || (e.Failure == Failure.Unreachable && e.InnerException is not HostStatusException))
        {
            if (Interlocked.CompareExchange(ref run.Fatal, e, null) is null)
            {
                if (run.Live)
                {
                    Interlocked.CompareExchange(ref _error, e, null);
                    try
                    {
                        _loadCts?.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Already gone.
                    }
                }
                run.Cancellation.Cancel();
            }
            return;
        }
        var status = (e.InnerException as HostStatusException)?.Status;
        if (status == 429)
        {
            // Rate-limited: not a failure of the entry. It goes again after the session's pause.
            run.RateLimited.Enqueue(row);
            return;
        }
        if (run.CanRetry)
        {
            run.Retries.Enqueue(row);
            return;
        }
        Interlocked.Increment(ref run.Failed);
        if (run.Live)
        {
            Interlocked.Increment(ref _failed);
            if (e.Failure == Failure.Refused)
            {
                Interlocked.Increment(ref _refused);
                Interlocked.CompareExchange(ref _refusedError, e, null);
            }
            SignalChanged();
        }
    }

    private async Task<RunTotals> FinishRetriesAsync(TableState state, DetailRun first, bool live)
    {
        var totals = new RunTotals();
        if (first.Fatal is not null || (live && Volatile.Read(ref _error) is not null))
        {
            totals.Fatal = first.Fatal;
            return totals;
        }
        if (!first.Retries.IsEmpty)
        {
            var retry = new DetailRun(state, live, canRetry: false, () => PreferredSnapshot(), (live ? _loadCts : _lifeCts)!.Token);
            foreach (var row in first.Retries)
            {
                state.Claimed.Set(row, 0);
                retry.Queue.Add(row);
            }
            retry.Queue.Complete();
            Volatile.Write(ref _activeQueue, retry.Queue);
            await Task.WhenAll(StartWorkers(retry)).ConfigureAwait(false);
            totals.Detailed += retry.Detailed;
            totals.Failed += retry.Failed;
            if (retry.Fatal is not null)
            {
                totals.Fatal = retry.Fatal;
                return totals;
            }
            foreach (var row in retry.RateLimited)
            {
                first.RateLimited.Enqueue(row);
            }
        }
        var pending = first.RateLimited;
        for (var round = 0; round < 10 && !pending.IsEmpty; round++)
        {
            if (live && Volatile.Read(ref _error) is not null)
            {
                return totals;
            }
            var run = new DetailRun(state, live, canRetry: false, () => PreferredSnapshot(), (live ? _loadCts : _lifeCts)!.Token);
            while (pending.TryDequeue(out var row))
            {
                state.Claimed.Set(row, 0);
                run.Queue.Add(row);
            }
            run.Queue.Complete();
            Volatile.Write(ref _activeQueue, run.Queue);
            await Task.WhenAll(StartWorkers(run)).ConfigureAwait(false);
            totals.Detailed += run.Detailed;
            totals.Failed += run.Failed;
            if (run.Fatal is not null)
            {
                totals.Fatal = run.Fatal;
                return totals;
            }
            pending = run.RateLimited;
        }
        // Still refused after all that: say so, rather than let the table look whole.
        totals.Failed += pending.Count;
        if (live && !pending.IsEmpty)
        {
            Interlocked.Add(ref _failed, pending.Count);
        }
        return totals;
    }

    internal static RowSummary? ParseSummary(JsonElement item)
    {
        if (!item.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String
            || !Guid.TryParse(idElement.GetString(), out var id))
        {
            return null;
        }
        var title = JsonValues.String(item, "title") ?? "";
        var scheduled = item.TryGetProperty("scheduledAt", out var at) && at.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        var status = StatusOf(JsonValues.String(item, "status"), scheduled);
        string? by = null;
        var updated = JsonValues.Ticks(item, "updatedAt");
        var hasEdit = item.TryGetProperty("lastEdit", out var edit) && edit.ValueKind == JsonValueKind.Object;
        var edited = hasEdit && JsonValues.Ticks(edit, "at") is not 0 and var moment ? moment : updated;
        if (hasEdit && edit.TryGetProperty("by", out var actor) && actor.ValueKind == JsonValueKind.Object)
        {
            by = JsonValues.String(actor, "name") ?? JsonValues.String(actor, "id");
        }
        var site = JsonValues.String(item, "site");
        var url = JsonValues.String(item, "url");
        var locales = "";
        if (item.TryGetProperty("locales", out var localeArray) && localeArray.ValueKind == JsonValueKind.Array)
        {
            locales = string.Join(", ", localeArray.EnumerateArray()
                .Where(l => l.ValueKind == JsonValueKind.String)
                .Select(l => l.GetString())
                .Where(l => l is { Length: > 0 }));
        }
        return new RowSummary(id, title, status, by, site, url, locales, updated, edited, JsonValues.String(item, "layer") == "shared");
    }

    private void WriteSummary(TableState state, int row, RowSummary summary)
    {
        state.Ids.Set(row, summary.Id);
        state.Edited.Set(row, summary.EditedTicks);
        state.Shared.Set(row, summary.Shared ? (byte)1 : (byte)0);
        state.Rows[summary.Id] = row;
        ((TextData)state.Columns[0]).Set(row, summary.Title);
        ((EnumData)state.Columns[1]).Set(row, summary.Status);
        ((DateData)state.Columns[_updatedAtColumn]).Set(row, summary.UpdatedTicks);
        ((TextData)state.Columns[_updatedByColumn]).Set(row, summary.UpdatedBy);
        ((TextData)state.Columns[_siteColumn]).Set(row, summary.Site);
        ((TextData)state.Columns[_localesColumn]).Set(row, summary.Locales);
        ((TextData)state.Columns[_urlColumn]).Set(row, summary.Url);
        ((TextData)state.Columns[_idColumn]).Set(row, summary.Id.ToString());
    }

    private void ApplyFields(TableState state, int row, JsonElement fields)
    {
        for (var i = 0; i < _schema.Fields.Count; i++)
        {
            var columnIndex = _fieldColumns[i];
            if (columnIndex < 0)
            {
                continue;
            }
            var field = _schema.Fields[i];
            var data = state.Columns[columnIndex];
            if (!fields.TryGetProperty(field.Key, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }
            switch (data)
            {
                case TextData text:
                    var cell = field.Kind == "richText"
                        ? JsonValues.RichText(value, MaxRichText)
                        : JsonValues.Summary(value, field.Kind);
                    // A cell is one line: block breaks in rich text become spaces.
                    text.Set(row, cell?.ReplaceLineEndings(" "));
                    break;
                case NumberData number:
                    if (JsonValues.Number(value) is { } n)
                    {
                        number.Set(row, n);
                    }
                    break;
                case DateData date:
                    if (date.Read(value) is var ticks && ticks != 0)
                    {
                        date.Set(row, ticks);
                    }
                    break;
                case BoolData boolean:
                    if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        boolean.Set(row, value.GetBoolean());
                    }
                    break;
                case EnumData enumData:
                    if (value.ValueKind == JsonValueKind.String)
                    {
                        enumData.Set(row, value.GetString()!);
                    }
                    break;
                case RefData reference:
                    if (JsonValues.DirectRef(value) is { } target)
                    {
                        reference.Set(row, InternRef(target));
                    }
                    break;
                case RefsData references:
                    references.Set(row, [.. JsonValues.RefArray(value).Select(InternRef)]);
                    break;
            }
            if (data is not RefData and not RefsData)
            {
                var refs = JsonValues.AllRefs(value);
                if (refs.Count > 0 && data is FieldColumnData fieldData)
                {
                    fieldData.SetRefs(row, [.. refs.Select(InternRef)]);
                }
            }
        }
    }

    public void Saved(EntryDetail entry)
    {
        lock (_rowLock)
        {
            // A refresh under way may have read the entry before the save.
            _savedMeanwhile?[entry.Id] = entry;
            var state = Current;
            if (!state.Rows.TryGetValue(entry.Id, out var row) || row >= state.Count)
            {
                return;
            }
            if (WriteSaved(state, row, entry))
            {
                Interlocked.Increment(ref _detailed);
            }
        }
        SignalChanged();
    }

    /// <summary>Returns whether the row's fields weren't read before.</summary>
    private bool WriteSaved(TableState state, int row, EntryDetail entry)
    {
        using var document = JsonDocument.Parse(entry.Json, new JsonDocumentOptions { MaxDepth = 1000 });
        var root = document.RootElement;
        ((TextData)state.Columns[0]).Set(row, entry.Title);
        var status = (EnumData)state.Columns[1];
        if (status.Text(row) != "scheduled")
        {
            status.Set(row, entry.Status);
        }
        if (root.TryGetProperty("sys", out var sys) && sys.ValueKind == JsonValueKind.Object && JsonValues.Ticks(sys, "updatedAt") is not 0 and var updated)
        {
            ((DateData)state.Columns[_updatedAtColumn]).Set(row, updated);
        }
        if (_workspace.ActorName is { } name)
        {
            ((TextData)state.Columns[_updatedByColumn]).Set(row, name);
        }
        ((TextData)state.Columns[_localesColumn]).Set(row, string.Join(", ", entry.Locales));
        ((TextData)state.Columns[_urlColumn]).Set(row, entry.Url);
        // The time of the last edit isn't in the answer, so the next refresh reads the row's fields again.
        state.Edited.Set(row, 0);
        state.Shared.Set(row, entry.FromSharedDraft ? (byte)1 : (byte)0);
        if (root.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
        {
            foreach (var index in _fieldColumns)
            {
                if (index >= 0)
                {
                    ((FieldColumnData)state.Columns[index]).Clear(row);
                }
            }
            ApplyFields(state, row, fields);
        }
        var first = state.Detailed.Get(row) == 0;
        state.Detailed.Set(row, 1);
        return first;
    }

    internal bool IsOf(Workspace workspace) => ReferenceEquals(_workspace, workspace);

    /// <summary>
    /// The entries whose value of the field isn't what the list has, with the text it has there. The values are read into rows like the list's own, so that a long
    /// text is cut and a reference is named in the same way. An entry whose fields the list hasn't read is left out.
    /// </summary>
    /// <param name="read">The entries as they are now, with their titles and the field's JSON.</param>
    internal IReadOnlyDictionary<Guid, string?> SinceListed(string key, IEnumerable<(Guid Id, string Title, string Json)> read)
    {
        var found = new Dictionary<Guid, string?>();
        var field = _schema.Fields.ToList().FindIndex(f => f.Key == key);
        if (field < 0 || _schema.Fields[field].Computed)
        {
            return found;
        }
        var (listed, fresh, index, next) = (Current, CreateState(), _fieldColumns[field], 0);
        foreach (var (id, title, json) in read)
        {
            if (!listed.Rows.TryGetValue(id, out var row))
            {
                continue;
            }
            if (index < 0)
            {
                // The field is the title, which the list has from the start.
                if (listed.Columns[0].Text(row) is var old && !string.Equals(old ?? "", json == "null" ? "" : title, StringComparison.Ordinal) && !string.IsNullOrEmpty(old))
                {
                    found[id] = old;
                }
                continue;
            }
            if (listed.Detailed.Get(row) == 0)
            {
                continue;
            }
            using var fields = JsonDocument.Parse($"{{{JsonEdit.Text(key).GetRawText()}:{json}}}", new JsonDocumentOptions { MaxDepth = 1001 });
            ApplyFields(fresh, next, fields.RootElement);
            fresh.Detailed.Set(next, 1);
            var (before, now) = (listed.Columns[index], fresh.Columns[index]);
            var same = before.CellAt(row) == now.CellAt(next) && (before is RefData or RefsData
                ? before.Refs(row).Select(r => r.Id).SequenceEqual(now.Refs(next).Select(r => r.Id))
                : string.Equals(before.Text(row), now.Text(next), StringComparison.Ordinal));
            if (!same)
            {
                found[id] = before.Text(row);
            }
            next++;
        }
        return found;
    }

    private EntryRef InternRef(EntryRef reference) =>
        reference.Title is null ? reference : reference with { Title = _titles.GetOrAdd(reference.Title, static t => t) };

    private TableState CreateState(TableState? seedFrom = null)
    {
        var state = new TableState(_columns.Length);
        state.Columns[0] = new TextData(null, refs: false);
        state.Columns[1] = new EnumData(null, StatusNames);
        for (var i = 0; i < _schema.Fields.Count; i++)
        {
            var index = _fieldColumns[i];
            if (index < 0)
            {
                continue;
            }
            var field = _schema.Fields[i];
            ColumnData? old = seedFrom?.Columns[index];
            switch (MapKind(field.Kind))
            {
                case ColumnKind.Number:
                    state.Columns[index] = new NumberData(state.Detailed);
                    break;
                case ColumnKind.Date:
                    state.Columns[index] = new DateData(state.Detailed, DateData.ShapeOf(field.Kind));
                    break;
                case ColumnKind.Boolean:
                    state.Columns[index] = new BoolData(state.Detailed);
                    break;
                case ColumnKind.Enum:
                    state.Columns[index] = new EnumData(state.Detailed, SeedEnum(field, old));
                    break;
                case ColumnKind.Ref:
                    state.Columns[index] = new RefData(state.Detailed, old?.Categories);
                    break;
                case ColumnKind.Refs:
                    state.Columns[index] = new RefsData(state.Detailed);
                    break;
                default:
                    state.Columns[index] = new TextData(state.Detailed, refs: true);
                    break;
            }
        }
        state.Columns[_updatedAtColumn] = new DateData(null, TimeShape.Moment);
        state.Columns[_updatedByColumn] = new TextData(null, refs: false);
        state.Columns[_siteColumn] = new TextData(null, refs: false);
        state.Columns[_localesColumn] = new TextData(null, refs: false);
        state.Columns[_urlColumn] = new TextData(null, refs: false);
        state.Columns[_idColumn] = new TextData(null, refs: false);
        return state;
    }

    private IEnumerable<string>? SeedEnum(SchemaFieldInfo field, ColumnData? old)
    {
        IEnumerable<string>? values = field.Enum is not null && _enums.TryGetValue(field.Enum, out var defined) ? defined : null;
        if (old is EnumData previous && previous.Categories is { } categories)
        {
            values = values is null ? categories : values.Concat(categories);
        }
        return values?.Distinct(StringComparer.Ordinal);
    }

    /// <summary>Two refreshes at once become one; the snapshot is published in one write when it is ready.</summary>
    public Task RefreshAsync(CancellationToken ct)
    {
        Task task;
        lock (_refreshLock)
        {
            if (_refreshTask is null || _refreshTask.IsCompleted)
            {
                _refreshTask = Task.Run(RefreshCoreAsync, CancellationToken.None);
            }
            task = _refreshTask;
        }
        return task.WaitAsync(ct);
    }

    private async Task RefreshCoreAsync()
    {
        if (_loadTask is not null)
        {
            await _loadTask.ConfigureAwait(false);
        }
        lock (_rowLock)
        {
            _savedMeanwhile = [];
        }
        try
        {
            await RefreshRowsAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_rowLock)
            {
                _savedMeanwhile = null;
            }
        }
    }

    private async Task RefreshRowsAsync()
    {
        var ct = _lifeCts?.Token ?? CancellationToken.None;
        var old = Current;
        var fresh = CreateState(old);
        var seen = new HashSet<Guid>();
        var needsDetail = new List<int>();
        var detailed = 0;
        var failed = 0;
        var rows = 0;
        var truncated = false;
        string? cursor = null;
        while (true)
        {
            JsonDocument doc;
            var selected = _workspace.SelectSupport != SelectSupport.Unsupported;
            if (selected)
            {
                var page = await ReadSelectedPageAsync(cursor, ct).ConfigureAwait(false);
                if (page is null)
                {
                    selected = false;
                    doc = await _workspace.Session.GetJsonAsync(FindPath(cursor, select: false), RequestPriority.Person, ct).ConfigureAwait(false);
                }
                else
                {
                    doc = page;
                }
            }
            else
            {
                doc = await _workspace.Session.GetJsonAsync(FindPath(cursor, select: false), RequestPriority.Person, ct).ConfigureAwait(false);
            }
            using (doc)
            {
                var root = doc.RootElement;
                if (!TryItems(root, out var items))
                {
                    break;
                }
                if (selected && items.GetArrayLength() > 0)
                {
                    if (!AllHaveFields(items))
                    {
                        _workspace.SelectSupport = SelectSupport.Unsupported;
                        selected = false;
                    }
                    else
                    {
                        _workspace.SelectSupport = SelectSupport.Supported;
                    }
                }
                foreach (var item in items.EnumerateArray())
                {
                    if (seen.Count >= MaxRows)
                    {
                        truncated = true;
                        break;
                    }
                    if (ParseSummary(item) is not { } summary || !seen.Add(summary.Id))
                    {
                        continue;
                    }
                    var row = rows++;
                    WriteSummary(fresh, row, summary);
                    if (old.Rows.TryGetValue(summary.Id, out var oldRow)
                        && old.Detailed.Get(oldRow) != 0
                        && ((DateData)old.Columns[_updatedAtColumn]).Get(oldRow) == summary.UpdatedTicks
                        // A changeset's draft moves only the last edit. An entry that is added to one has a view of its own from then on.
                        && old.Edited.Get(oldRow) == summary.EditedTicks
                        && old.Shared.Get(oldRow) != 0 == summary.Shared)
                    {
                        // The summary is new; only the field values are kept when the entry itself didn't change.
                        for (var i = 0; i < _schema.Fields.Count; i++)
                        {
                            var index = _fieldColumns[i];
                            if (index >= 0)
                            {
                                fresh.Columns[index].CopyRow(old.Columns[index], oldRow, row);
                            }
                        }
                        fresh.Detailed.Set(row, 1);
                        detailed++;
                    }
                    else if (selected && !summary.Shared)
                    {
                        ApplyItemFields(fresh, row, item);
                        fresh.Detailed.Set(row, 1);
                        detailed++;
                    }
                    else
                    {
                        needsDetail.Add(row);
                    }
                }
                if (truncated)
                {
                    break;
                }
                cursor = NextCursor(root);
                if (string.IsNullOrEmpty(cursor))
                {
                    break;
                }
            }
        }
        fresh.Count = rows;
        if (_workspace.SelectSupport == SelectSupport.Supported && needsDetail.Count > SharedAlone)
        {
            detailed += await ReadSharedPagesAsync(fresh, ct).ConfigureAwait(false);
            needsDetail.RemoveAll(row => fresh.Detailed.Get(row) != 0);
        }

        if (needsDetail.Count > 0)
        {
            var read = new DetailRun(fresh, live: false, canRetry: true, () => PreferredSnapshot(), ct);
            foreach (var row in needsDetail)
            {
                read.Queue.Add(row);
            }
            read.Queue.Complete();
            Volatile.Write(ref _activeQueue, read.Queue);
            await Task.WhenAll(StartWorkers(read)).ConfigureAwait(false);
            if (read.Fatal is not null)
            {
                throw read.Fatal;
            }
            detailed += read.Detailed;
            failed += read.Failed;
            var totals = await FinishRetriesAsync(fresh, read, live: false).ConfigureAwait(false);
            if (totals.Fatal is not null)
            {
                throw totals.Fatal;
            }
            detailed += totals.Detailed;
            failed += totals.Failed;
        }

        Volatile.Write(ref _preferred, []);
        lock (_rowLock)
        {
            foreach (var (id, entry) in _savedMeanwhile ?? [])
            {
                if (fresh.Rows.TryGetValue(id, out var row) && WriteSaved(fresh, row, entry))
                {
                    detailed++;
                }
            }
            Volatile.Write(ref _state, fresh);
        }
        Interlocked.Exchange(ref _detailed, detailed);
        Interlocked.Exchange(ref _failed, failed);
        Volatile.Write(ref _truncated, truncated ? 1 : 0);
        Volatile.Write(ref _error, null);
        Volatile.Write(ref _complete, 1);
        await SignalFinalAsync().ConfigureAwait(false);
    }

    private sealed class RunTotals
    {
        public int Detailed { get; set; }
        public int Failed { get; set; }
        public DevToolsException? Fatal { get; set; }
    }

    /// <summary>
    /// Raises Changed at most ten times a second, on one drain loop, outside the change lock.
    /// The first raise after a quiet period happens at once; later ones follow at least 100 ms apart.
    /// </summary>
    private void SignalChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        var start = false;
        lock (_changeLock)
        {
            if (Changed is null)
            {
                return;
            }
            _changePending = true;
            if (Interlocked.CompareExchange(ref _pumpRunning, 1, 0) == 0)
            {
                start = true;
            }
        }
        if (start)
        {
            _ = DrainAsync();
        }
    }

    /// <summary>Makes sure one more Changed is raised after the current state, and waits for it.</summary>
    private Task SignalFinalAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = false;
        lock (_changeLock)
        {
            if (Changed is null)
            {
                return Task.CompletedTask;
            }
            _finalDone = done;
            _changePending = true;
            if (Interlocked.CompareExchange(ref _pumpRunning, 1, 0) == 0)
            {
                start = true;
            }
        }
        if (start)
        {
            _ = DrainAsync();
        }
        return done.Task;
    }

    private async Task DrainAsync()
    {
        try
        {
            while (true)
            {
                Action? handler = null;
                TaskCompletionSource? final = null;
                TimeSpan? wait = null;
                lock (_changeLock)
                {
                    if (Volatile.Read(ref _disposed) != 0 || Changed is null)
                    {
                        _changePending = false;
                        Volatile.Write(ref _pumpRunning, 0);
                        _finalDone?.TrySetResult();
                        _finalDone = null;
                        return;
                    }
                    if (!_changePending)
                    {
                        Volatile.Write(ref _pumpRunning, 0);
                        return;
                    }
                    var now = Stopwatch.GetTimestamp();
                    var since = _lastChange == 0 ? double.MaxValue : Stopwatch.GetElapsedTime(_lastChange, now).TotalMilliseconds;
                    if (since >= 100)
                    {
                        _changePending = false;
                        _lastChange = now;
                        handler = Changed;
                        final = _finalDone;
                        _finalDone = null;
                    }
                    else
                    {
                        wait = TimeSpan.FromMilliseconds(100 - since);
                    }
                }
                if (handler is not null)
                {
                    try
                    {
                        handler();
                    }
                    catch
                    {
                        // A handler's failure must not stop loading.
                    }
                    final?.TrySetResult();
                    continue;
                }
                if (wait is { } delay)
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            Volatile.Write(ref _pumpRunning, 0);
            lock (_changeLock)
            {
                _finalDone?.TrySetResult();
                _finalDone = null;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _workspace.Session.WaitingChanged -= OnWaitingChanged;
        try
        {
            _lifeCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already gone.
        }
        lock (_changeLock)
        {
            _finalDone?.TrySetResult();
            _finalDone = null;
        }
    }

    private sealed class DetailRun
    {
        public DetailRun(TableState state, bool live, bool canRetry, Func<int[]> preferred, CancellationToken baseToken)
        {
            State = state;
            Live = live;
            CanRetry = canRetry;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(baseToken);
            Queue = new DetailQueue(preferred);
        }

        public TableState State { get; }
        public bool Live { get; }
        public bool CanRetry { get; }
        public CancellationTokenSource Cancellation { get; }
        public DetailQueue Queue { get; }
        public ConcurrentQueue<int> Retries { get; } = new();
        public ConcurrentQueue<int> RateLimited { get; } = new();
        public DevToolsException? Fatal;
        public int Detailed;
        public int Failed;
    }
}
