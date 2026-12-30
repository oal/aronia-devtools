using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Aronia.Explorer.Core;

namespace Aronia.Explorer.Host;

/// <summary>One snapshot of a table's rows and columns. Refresh builds a new one and publishes it in one write.</summary>
internal sealed class TableState
{
    private int _count;

    public TableState(int capacity, int columns)
    {
        Capacity = capacity;
        Columns = new ColumnData[columns];
        Detailed = new byte[capacity];
        Ids = new Guid[capacity];
        Rows = new ConcurrentDictionary<Guid, int>();
    }

    public int Capacity { get; }
    public ColumnData[] Columns { get; }
    public byte[] Detailed { get; }
    public Guid[] Ids { get; }
    public ConcurrentDictionary<Guid, int> Rows { get; }

    public int Count
    {
        get => Volatile.Read(ref _count);
        set => Volatile.Write(ref _count, value);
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

    private static readonly string[] StatusNames = ["published", "changed", "draft", "scheduled"];

    private readonly Workspace _workspace;
    private readonly SchemaTypeInfo _schema;
    private readonly string? _locale;
    private readonly TypeInfo _type;
    private readonly Column[] _columns;
    private readonly Dictionary<string, string[]> _enums;
    private readonly int _updatedAtColumn;
    private readonly int _updatedByColumn;
    private readonly int _siteColumn;
    private readonly int _localesColumn;
    private readonly int _urlColumn;
    private readonly int _idColumn;
    private readonly TaskCompletionSource _firstPage = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, string> _titles = new(StringComparer.Ordinal);
    private readonly object _changeLock = new();
    private TableState _state;
    private CancellationTokenSource? _cts;
    private Task? _loadTask;
    private int _detailed;
    private int _complete;
    private int _truncated;
    private ExplorerException? _error;
    private long _lastChange;
    private bool _changePending;
    private Timer? _changeTimer;
    private int _disposed;

    public EntryTable(Workspace workspace, SchemaTypeInfo schema, string? locale, IReadOnlyDictionary<string, string[]> enums)
    {
        _workspace = workspace;
        _schema = schema;
        _locale = locale;
        _enums = new Dictionary<string, string[]>(enums, StringComparer.Ordinal);
        _type = new TypeInfo(schema.Key, schema.Label, schema.Kind, schema.Description, null,
            [.. schema.Fields.Select(f => new FieldInfo(f.Key, f.Kind, f.Localized, f.Required))]);
        var list = new List<Column>
        {
            new EntryColumn(this, 0, "title", ColumnKind.Text),
            new EntryColumn(this, 1, "status", ColumnKind.Status),
        };
        foreach (var field in schema.Fields)
        {
            list.Add(new EntryColumn(this, list.Count, field.Key, MapKind(field.Kind)));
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
        _state = CreateState(MaxRows);
    }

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
        Volatile.Read(ref _truncated) != 0, Volatile.Read(ref _error));
    public event Action? Changed;

    internal TableState Current => Volatile.Read(ref _state);
    internal Task LoadTask => _loadTask ?? Task.CompletedTask;

    public Guid Id(int row)
    {
        var state = Current;
        return (uint)row < (uint)state.Count ? state.Ids[row] : Guid.Empty;
    }

    public string Title(int row) => _columns[0].Text(row) ?? "";

    public string Status(int row) => _columns[1].Text(row) ?? "draft";

    public int? RowOf(Guid id) => Current.Rows.TryGetValue(id, out var row) ? row : null;

    /// <summary>Starts listing; the returned task finishes when the first page is in the table.</summary>
    public Task StartAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loadTask = Task.Run(() => LoadAsync(_cts.Token));
        return _firstPage.Task;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = true });
        var workers = new Task[DetailWorkers];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Run(() => DetailWorkerAsync(channel.Reader, ct), ct);
        }
        try
        {
            string? cursor = null;
            var first = true;
            while (true)
            {
                using var doc = await _workspace.Session.GetJsonAsync(FindPath(cursor), ct).ConfigureAwait(false);
                var root = doc.RootElement;
                var items = root.TryGetProperty("items", out var array) && array.ValueKind == JsonValueKind.Array ? array : default;
                var added = items.ValueKind == JsonValueKind.Array ? AddPage(items, channel.Writer) : 0;
                if (first)
                {
                    first = false;
                    _firstPage.TrySetResult();
                }
                if (added > 0)
                {
                    SignalChanged();
                }
                if (Volatile.Read(ref _truncated) != 0 || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
                {
                    break;
                }
                cursor = root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
                if (string.IsNullOrEmpty(cursor))
                {
                    break;
                }
                if (Current.Count >= MaxRows)
                {
                    Volatile.Write(ref _truncated, 1);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _firstPage.TrySetCanceled(ct);
        }
        catch (ExplorerException e)
        {
            if (!_firstPage.Task.IsCompleted)
            {
                _firstPage.TrySetException(e);
            }
            Interlocked.CompareExchange(ref _error, e, null);
        }
        catch (Exception e)
        {
            var error = new ExplorerException(Failure.Unexpected, $"Reading entries failed: {e.Message}", null, e);
            if (!_firstPage.Task.IsCompleted)
            {
                _firstPage.TrySetException(error);
            }
            Interlocked.CompareExchange(ref _error, error, null);
        }
        finally
        {
            channel.Writer.TryComplete();
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
            Volatile.Write(ref _complete, 1);
            SignalChanged(force: true);
        }
    }

    private string FindPath(string? cursor)
    {
        var path = $"api/authoring/v1/entries?type={Uri.EscapeDataString(_schema.Key)}&limit={PageSize}";
        if (_locale is not null)
        {
            path += $"&locale={Uri.EscapeDataString(_locale)}";
        }
        if (cursor is not null)
        {
            path += $"&cursor={Uri.EscapeDataString(cursor)}";
        }
        return path;
    }

    private int AddPage(JsonElement items, ChannelWriter<int> writer)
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
            if (ParseSummary(item) is not { } summary)
            {
                continue;
            }
            var row = state.Count;
            WriteSummary(state, row, summary);
            state.Count = row + 1;
            writer.TryWrite(row);
            added++;
        }
        return added;
    }

    private async Task DetailWorkerAsync(ChannelReader<int> reader, CancellationToken ct)
    {
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var row))
                {
                    var state = Current;
                    using var doc = await _workspace.Session.GetJsonAsync(EntryPath(state.Ids[row]), ct).ConfigureAwait(false);
                    if (doc.RootElement.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
                    {
                        ApplyFields(state, row, fields);
                    }
                    Volatile.Write(ref state.Detailed[row], (byte)1);
                    Interlocked.Increment(ref _detailed);
                    SignalChanged();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped by cancel or dispose.
        }
        catch (ExplorerException e)
        {
            Interlocked.CompareExchange(ref _error, e, null);
            SignalChanged(force: true);
        }
        catch (Exception e)
        {
            var error = new ExplorerException(Failure.Unexpected, $"Reading an entry failed: {e.Message}", null, e);
            Interlocked.CompareExchange(ref _error, error, null);
            SignalChanged(force: true);
        }
    }

    private string EntryPath(Guid id)
    {
        var path = $"api/authoring/v1/entries/{id}";
        return _locale is null ? path : path + $"?locale={Uri.EscapeDataString(_locale)}";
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
        if (item.TryGetProperty("lastEdit", out var edit) && edit.ValueKind == JsonValueKind.Object
            && edit.TryGetProperty("by", out var actor) && actor.ValueKind == JsonValueKind.Object)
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
        return new RowSummary(id, title, status, by, site, url, locales, JsonValues.Ticks(item, "updatedAt"));
    }

    private void WriteSummary(TableState state, int row, RowSummary summary)
    {
        state.Ids[row] = summary.Id;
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
            var field = _schema.Fields[i];
            var data = state.Columns[2 + i];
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
                    if (JsonValues.Ticks(value) is var ticks && ticks != 0)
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
                if (refs.Count > 0)
                {
                    if (data is FieldColumnData fieldData)
                    {
                        fieldData.SetRefs(row, [.. refs.Select(InternRef)]);
                    }
                }
            }
        }
    }

    private EntryRef InternRef(EntryRef reference) =>
        reference.Title is null ? reference : reference with { Title = _titles.GetOrAdd(reference.Title, static t => t) };

    private TableState CreateState(int capacity, TableState? seedFrom = null)
    {
        capacity = Math.Max(1, capacity);
        var state = new TableState(capacity, _columns.Length);
        var statusSeed = StatusNames;
        state.Columns[0] = new TextData(null, capacity, refs: false);
        state.Columns[1] = new EnumData(null, capacity, statusSeed);
        for (var i = 0; i < _schema.Fields.Count; i++)
        {
            var field = _schema.Fields[i];
            var index = 2 + i;
            ColumnData? old = seedFrom is not null && index < seedFrom.Columns.Length ? seedFrom.Columns[index] : null;
            switch (MapKind(field.Kind))
            {
                case ColumnKind.Number:
                    state.Columns[index] = new NumberData(state.Detailed, capacity);
                    break;
                case ColumnKind.Date:
                    state.Columns[index] = new DateData(state.Detailed, capacity, field.Kind != "date");
                    break;
                case ColumnKind.Boolean:
                    state.Columns[index] = new BoolData(state.Detailed, capacity);
                    break;
                case ColumnKind.Enum:
                    state.Columns[index] = new EnumData(state.Detailed, capacity, SeedEnum(field, old));
                    break;
                case ColumnKind.Ref:
                    state.Columns[index] = new RefData(state.Detailed, capacity, old?.Categories);
                    break;
                case ColumnKind.Refs:
                    state.Columns[index] = new RefsData(state.Detailed, capacity);
                    break;
                default:
                    state.Columns[index] = new TextData(state.Detailed, capacity, refs: true);
                    break;
            }
        }
        state.Columns[_updatedAtColumn] = new DateData(null, capacity, withTime: true);
        state.Columns[_updatedByColumn] = new TextData(null, capacity, refs: false);
        state.Columns[_siteColumn] = new TextData(null, capacity, refs: false);
        state.Columns[_localesColumn] = new TextData(null, capacity, refs: false);
        state.Columns[_urlColumn] = new TextData(null, capacity, refs: false);
        state.Columns[_idColumn] = new TextData(null, capacity, refs: false);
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

    /// <summary>Re-lists the type, keeps unchanged rows, and reads again only new or changed entries.</summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (_loadTask is not null)
        {
            await _loadTask.WaitAsync(ct).ConfigureAwait(false);
        }
        var listed = new List<RowSummary>();
        string? cursor = null;
        var truncated = false;
        while (true)
        {
            using var doc = await _workspace.Session.GetJsonAsync(FindPath(cursor), ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                break;
            }
            foreach (var item in items.EnumerateArray())
            {
                if (listed.Count >= MaxRows)
                {
                    truncated = true;
                    break;
                }
                if (ParseSummary(item) is { } summary)
                {
                    listed.Add(summary);
                }
            }
            if (truncated)
            {
                break;
            }
            cursor = root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            if (string.IsNullOrEmpty(cursor))
            {
                break;
            }
        }

        var old = Current;
        var fresh = CreateState(listed.Count, old);
        var detailed = 0;
        var needsDetail = new List<int>();
        for (var row = 0; row < listed.Count; row++)
        {
            var summary = listed[row];
            var copied = false;
            if (old.Rows.TryGetValue(summary.Id, out var oldRow))
            {
                var oldUpdated = ((DateData)old.Columns[_updatedAtColumn]).Get(oldRow);
                if (oldUpdated == summary.UpdatedTicks)
                {
                    for (var c = 0; c < old.Columns.Length; c++)
                    {
                        fresh.Columns[c].CopyRow(old.Columns[c], oldRow, row);
                    }
                    fresh.Ids[row] = summary.Id;
                    fresh.Rows[summary.Id] = row;
                    fresh.Detailed[row] = old.Detailed[oldRow];
                    if (fresh.Detailed[row] != 0)
                    {
                        detailed++;
                    }
                    else
                    {
                        needsDetail.Add(row);
                    }
                    copied = true;
                }
            }
            if (!copied)
            {
                WriteSummary(fresh, row, summary);
                needsDetail.Add(row);
            }
        }
        fresh.Count = listed.Count;

        if (needsDetail.Count > 0)
        {
            var count = detailed;
            await Parallel.ForEachAsync(needsDetail,
                new ParallelOptions { MaxDegreeOfParallelism = DetailWorkers, CancellationToken = ct },
                async (row, token) =>
                {
                    using var doc = await _workspace.Session.GetJsonAsync(EntryPath(fresh.Ids[row]), token).ConfigureAwait(false);
                    if (doc.RootElement.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
                    {
                        ApplyFields(fresh, row, fields);
                    }
                    Volatile.Write(ref fresh.Detailed[row], (byte)1);
                    Interlocked.Increment(ref count);
                }).ConfigureAwait(false);
            detailed = count;
        }

        Volatile.Write(ref _state, fresh);
        Interlocked.Exchange(ref _detailed, detailed);
        Volatile.Write(ref _truncated, truncated ? 1 : 0);
        Volatile.Write(ref _error, null);
        Volatile.Write(ref _complete, 1);
        SignalChanged(force: true);
    }

    /// <summary>
    /// Raises Changed at most ten times a second, and always when forced at the end.
    /// The handler runs under the change lock so two raises can never overlap or run out of order.
    /// </summary>
    private void SignalChanged(bool force = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        lock (_changeLock)
        {
            if (Changed is null)
            {
                return;
            }
            var now = Stopwatch.GetTimestamp();
            var since = _lastChange == 0 ? double.MaxValue : Stopwatch.GetElapsedTime(_lastChange, now).TotalMilliseconds;
            if (force || since >= 100)
            {
                _lastChange = now;
                _changePending = false;
                Changed.Invoke();
                return;
            }
            _changePending = true;
            if (_changeTimer is null)
            {
                var wait = TimeSpan.FromMilliseconds(Math.Max(1, 100 - since));
                _changeTimer = new Timer(_ =>
                {
                    lock (_changeLock)
                    {
                        _changeTimer = null;
                        if (_changePending && Volatile.Read(ref _disposed) == 0)
                        {
                            _changePending = false;
                            _lastChange = Stopwatch.GetTimestamp();
                            Changed?.Invoke();
                        }
                    }
                }, null, wait, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already gone.
        }
        lock (_changeLock)
        {
            _changeTimer?.Dispose();
            _changeTimer = null;
        }
    }
}
