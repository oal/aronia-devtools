using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <summary>How slow the made-up hosts are. The checks replace it to decide when each answer comes.</summary>
public class Pace
{
    /// <param name="what"><c>list</c>, <c>open</c>, <c>signin</c>, <c>table</c>, <c>refresh</c>, <c>entry</c>, <c>references</c>, <c>history</c>, <c>listing</c>, <c>record</c>, <c>more</c>, <c>operations</c>, <c>operation</c>, <c>find</c>, <c>read</c>, <c>check</c> or <c>run</c>.</param>
    /// <param name="about">The environment, type or id that is asked for.</param>
    public virtual Task Wait(string what, string about, CancellationToken ct) => Task.Delay(what switch
    {
        "list" => 10, "open" => 350, "signin" => 2500, "table" => 120, "refresh" => 400, "entry" => 70, "references" => 160, "history" => 110, "listing" => 180, "record" => 90, "more" => 150,
        "operations" => 120, "operation" => 40, "find" => 90, "read" => 90, "check" => 140, "run" => 220, _ => 0,
    }, ct);

    /// <summary>Loads a table a bit at a time.</summary>
    public virtual async Task Load(DemoTable table, bool slow, CancellationToken ct)
    {
        var total = table.Total;
        var (list, read) = (Math.Max(500, total / 8), Math.Max(slow ? 40 : 400, total / (slow ? 200 : 40)));
        // As a host that limits requests does: so many entries, then a pause.
        var (burst, pause) = (table.Type.Key == "letter" ? 1900 : int.MaxValue, TimeSpan.FromSeconds(20));
        for (var since = 0; !table.Loading.Complete; since += read)
        {
            if (since >= burst) { table.WaitUntil(DateTimeOffset.UtcNow + pause); await Task.Delay(pause, ct); table.WaitUntil(null); since = 0; }
            await Task.Delay(100, ct);
            var listed = Math.Min(total, table.Count + list);
            table.Advance(listed, Math.Min(listed, table.Tried + read));
        }
    }
}

/// <summary>Everything at once, to measure the drawing and not the made-up host.</summary>
public sealed class NoPace : Pace
{
    public override Task Wait(string what, string about, CancellationToken ct) => Task.CompletedTask;
    public override Task Load(DemoTable table, bool slow, CancellationToken ct) { table.Advance(table.Total, table.Total); return Task.CompletedTask; }
}

/// <param name="uncounted">Whether the hosts leave out how many entries a type has, as real ones do.</param>
/// <summary>Made-up environments for <c>--demo</c> and the checks: one of each kind a person can meet. Nothing here uses the network.</summary>
public sealed class DemoEnvironments(Pace? pace = null, int articles = 100_000, bool uncounted = true) : IEnvironments
{
    public static readonly Uri Local = new("http://localhost:5180/"), Staging = new("https://staging.example.com/"), Production = new("https://admin.example.com/"),
        Partner = new("https://admin.example.org/"), Archive = new("https://old.example.net/"), Guarded = new("https://internal.example.com/");
    private readonly Pace _pace = pace ?? new();
    private readonly Lazy<DemoContent> _content = new(() => new(articles));
    private volatile bool _signedIn;
    public DemoContent Content => _content.Value;

    public async Task<IReadOnlyList<EnvironmentRef>> ListAsync(string? projectFolder, CancellationToken ct)
    {
        await _pace.Wait("list", "", ct);
        return
        [
            new("local", Local, "example", true), new("staging", Staging, "example", true), new("production", Production, "example", true),
            new("partner", Partner, null, _signedIn), new("archive", Archive, null, true), new("guarded", Guarded, null, true),
        ];
    }

    public async Task SignInAsync(EnvironmentRef environment, bool admin, CancellationToken ct) { await _pace.Wait("signin", environment.Name, ct); _signedIn = true; }

    public async Task<IWorkspace> OpenAsync(EnvironmentRef environment, CancellationToken ct)
    {
        await _pace.Wait("open", environment.Name, ct);
        if (environment.Url == Partner && !_signedIn) { throw new DevToolsException(Failure.NotSignedIn, "The host asks who you are.", "Sign in with the account you use in its admin."); }
        if (environment.Url == Guarded) { throw new DevToolsException(Failure.Refused, "Your account may not use the Authoring API.", "Ask an administrator of this host for the role Developer."); }
        if (environment.Url == Local || environment.Url == Staging || environment.Url == Production || environment.Url == Partner)
        {
            return new DemoWorkspace(environment, environment.Url == Local ? "development" : environment.Url == Production ? "production" : "staging", Content, _pace, uncounted);
        }
        throw new DevToolsException(Failure.Unreachable, $"No answer from {environment.Url.Host}.", "Is the host running, and are you on the right network?");
    }
}

public sealed class DemoWorkspace(EnvironmentRef environment, string kind, DemoContent content, Pace pace, bool uncounted, Func<DateTimeOffset>? now = null) : IWorkspace
{
    /// <summary>The staging host has more articles than are read, as a large site may.</summary>
    private const int Limit = 20_000;
    private readonly Dictionary<(string, string?), DemoTable> _tables = [];
    private readonly CancellationTokenSource _closed = new();
    private DemoOperations? _operations;
    private int _requests;
    private double _last;

    private DemoOperations Operations => LazyInitializer.EnsureInitialized(ref _operations, () => new DemoOperations(environment, kind, content, Ask, now));

    public EnvironmentRef Environment => environment;
    public string EnvironmentKind => kind;
    public string HostVersion => "0.1.0";
    public string Actor => "Ines Moe";
    public IReadOnlyList<string> Locales => ["en", "nb"];
    public IReadOnlyList<TypeInfo> Types { get; } = [.. content.Types.Select(t => uncounted ? t.Info with { Count = null } : t.Info)];
    public IReadOnlyList<Site> Sites => [new("main", "Main"), new("docs", "Docs")];
    public (int Requests, double LastMilliseconds) Traffic => (_requests, _last);
    public bool Closed => _closed.IsCancellationRequested;

    private async Task Ask(string what, string about, CancellationToken ct)
    {
        var from = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _requests);
        await pace.Wait(what, about, ct);
        _last = System.Diagnostics.Stopwatch.GetElapsedTime(from).TotalMilliseconds;
    }

    public async Task<ITable> OpenAsync(string type, string? locale, CancellationToken ct)
    {
        lock (_tables) { if (_tables.TryGetValue((type, locale), out var open)) { return open; } }
        await Ask("table", type, ct);
        lock (_tables)
        {
            if (_tables.TryGetValue((type, locale), out var open)) { return open; }
            var table = _tables[(type, locale)] = new DemoTable(content[type], Types.First(t => t.Key == type), locale, kind == "staging" ? Limit : int.MaxValue);
            table.Advance(Math.Min(table.Total, 200), 0);
            _ = pace.Load(table, kind == "staging", _closed.Token);
            return table;
        }
    }

    public Task RefreshAsync(ITable table, CancellationToken ct) => Ask("refresh", table.Type.Key, ct);
    public async Task<EntryDetail> GetAsync(Guid id, string? locale, CancellationToken ct) { await Ask("entry", id.ToString(), ct); return content.Detail(id, locale); }
    public async Task<IReadOnlyList<Incoming>> ReferencesAsync(Guid id, CancellationToken ct) { await Ask("references", id.ToString(), ct); return content.IncomingTo(id); }
    public async Task<IReadOnlyList<HistoryItem>> HistoryAsync(Guid id, CancellationToken ct) { await Ask("history", id.ToString(), ct); return content.History(id); }

    private readonly Lazy<DemoListings> _listings = new(() => new(content, kind));
    public IReadOnlyList<Listing> Listings => _listings.Value.All;
    public async Task<RecordList> ListAsync(string listing, string? after, CancellationToken ct) { await Ask("listing", listing, ct); return _listings.Value.List(listing, after); }
    public async Task<RecordDetail> RecordAsync(string listing, string id, CancellationToken ct) { await Ask("record", id, ct); return _listings.Value.Record(listing, id); }
    public async Task<Section> MoreAsync(string listing, string id, string section, string after, CancellationToken ct) { await Ask("more", section, ct); return _listings.Value.More(listing, id, section, after); }

    public Task<FoundEntries> FindAsync(string text, string? type, string? after, CancellationToken ct) => Operations.FindAsync(text, type, after, ct);
    public Task<IReadOnlyList<Operation>> OperationsAsync(CancellationToken ct) => Operations.ListAsync(ct);
    public Task<Operation> OperationAsync(OperationCall call, CancellationToken ct) => Operations.OperationAsync(call, ct);
    public Task<RecordDetail> ReadAsync(OperationCall call, CancellationToken ct) => Operations.ReadAsync(call, ct);
    public Task<Review> CheckAsync(OperationCall call, CancellationToken ct) => Operations.CheckAsync(call, ct);
    public Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress = null) => Operations.RunAsync(review, typedName, ct, progress);

    public void Dispose() => _closed.Cancel();
}

/// <summary>A type's entries, of which the first ones are listed. Their fields come from the top, after those of the preferred rows.</summary>
public sealed class DemoTable : ITable
{
    private readonly DemoType _type;
    private readonly bool _truncated;
    private readonly Lock _lock = new();
    private readonly bool[] _tried, _read;
    private volatile int _listed;
    private int _done, _failed, _next;
    private IReadOnlyList<int> _preferred = [];
    private DateTimeOffset? _waiting;
    private DevToolsException? _error;

    public DemoTable(DemoType type, TypeInfo info, string? locale, int limit)
    {
        (_type, Locale, Type, Total, _truncated) = (type, locale, info, Math.Min(limit, type.Count), type.Count > limit);
        (_tried, _read) = (new bool[Total], new bool[Total]);
        // The title and status first, then the fields, then the rest, as the contract says.
        Columns = [.. type.Fields.Take(2).Concat(type.Fields.Skip(2).Where(f => !f.Listed)).Concat(type.Fields.Skip(2).Where(f => f.Listed)).Select(f => new DemoColumn(this, f))];
    }

    public int Total { get; }
    public TypeInfo Type { get; }
    public string? Locale { get; }
    public IReadOnlyList<Column> Columns { get; }
    public int Count => _listed;
    /// <summary>Entries that were asked for, whether their fields could be read or not.</summary>
    public int Tried { get { lock (_lock) { return _done; } } }
    public IReadOnlyList<int> Preferred { get { lock (_lock) { return _preferred; } } }
    public Loading Loading { get { lock (_lock) { return new(_listed, _done - _failed, _listed == Total && _done == Total, _truncated, _error) { ListingDone = _listed == Total, Failed = _failed, WaitingUntil = _waiting }; } } }
    public event Action? Changed;

    /// <param name="tried">How many entries have been asked for their fields in all.</param>
    public void Advance(int listed, int tried)
    {
        lock (_lock)
        {
            _listed = listed;
            foreach (var row in _preferred) { if (_done < tried && row < listed) { Read(row); } }
            while (_done < tried && _next < listed) { Read(_next++); }
        }
        Changed?.Invoke();
        void Read(int row)
        {
            if (_tried[row]) { return; }
            _tried[row] = true;
            _done++;
            if (_type.Unreadable(row)) { _failed++; } else { _read[row] = true; }
        }
    }

    public void Fail(DevToolsException error) { lock (_lock) { _error = error; } Changed?.Invoke(); }
    public void WaitUntil(DateTimeOffset? until) { lock (_lock) { _waiting = until; } Changed?.Invoke(); }
    public void Prefer(IReadOnlyList<int> rows) { lock (_lock) { _preferred = rows; } }

    public Guid Id(int row) => _type.Id(row);
    public string Title(int row) => _type.Title(row);
    public string Status(int row) => _type.Status(row);
    public int? RowOf(Guid id) => _type.RowOf(id) is { } row && row < _listed ? row : null;

    private sealed class DemoColumn(DemoTable table, Values values) : Column(values.Key, values.Kind)
    {
        private bool Read(int row) => values.Listed || table._read[row];
        public override Cell State(int row) => !Read(row) ? Cell.Pending : values.Has(row) ? Cell.Value : Cell.Null;
        public override string? Text(int row) => Read(row) ? values.Line(row) : null;
        public override double Number(int row) => Read(row) ? values.Number(row) : double.NaN;
        public override IReadOnlyList<string>? Categories => values.Categories;
        public override int Category(int row) => Read(row) ? values.Category(row) : -1;
        public override IReadOnlyList<EntryRef> Refs(int row) => Read(row) ? values.Refs(row) : [];
        public override int Compare(int a, int b) => Read(a) && Read(b) ? values.Compare(a, b) : Read(a).CompareTo(Read(b));
    }
}
