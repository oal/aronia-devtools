using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <summary>How slow the made-up hosts are. The checks replace it to decide when each answer comes.</summary>
public class Pace
{
    /// <param name="what"><c>list</c>, <c>open</c>, <c>signin</c>, <c>table</c>, <c>refresh</c>, <c>entry</c>, <c>references</c>, <c>history</c>, <c>listing</c>, <c>record</c>, <c>pages</c>, <c>more</c>, <c>operations</c>, <c>operation</c>, <c>find</c>, <c>read</c>, <c>changesets</c>, <c>changeset</c>, <c>save</c>, <c>check</c>, <c>run</c>, <c>status</c>, <c>file</c>, <c>upload</c>, <c>picture</c> or <c>push</c>.</param>
    /// <param name="about">The environment, type or id that is asked for, with <c>@2</c> after it when it is read through the third changeset.</param>
    public virtual Task Wait(string what, string about, CancellationToken ct) => Task.Delay(what switch
    {
        "list" => 10, "open" => 350, "signin" => 2500, "table" => 120, "refresh" => 400, "entry" => 70, "references" => 160, "history" => 110, "listing" => 180, "pages" => 120, "record" => 90, "more" => 150,
        "operations" => 120, "operation" => 40, "find" => 90, "read" => 90, "changesets" => 110, "changeset" => 60, "save" => 130, "check" => 140, "run" => 220, "status" => 60, "file" => 90, "upload" => 160, "push" => 110, "picture" => 120, _ => 0,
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
    /// <summary>The host whose database is a copy that nobody has adopted, or null for none.</summary>
    public Uri? RestoredAt { get; init; } = Staging;
    // It stays adopted when the environment is opened again.
    private DemoRestored? _restored;
    public DemoContent Content => _content.Value;
    private int _sources;
    /// <summary>How many environments are open to be read by a push.</summary>
    public int OpenSources => _sources;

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

    public async Task<ISource> SourceAsync(EnvironmentRef environment, CancellationToken ct)
    {
        await AnswersAsync(environment, ct);
        Interlocked.Increment(ref _sources);
        return DemoPush.Source(environment, Content, _pace, RestoredOf(environment), () => Interlocked.Decrement(ref _sources));
    }

    private DemoRestored RestoredOf(EnvironmentRef environment) => environment.Url == RestoredAt ? _restored ??= new(true) : new(false);

    /// <summary>Throws when a host doesn't let the person in.</summary>
    private async Task AnswersAsync(EnvironmentRef environment, CancellationToken ct)
    {
        await _pace.Wait("open", environment.Name, ct);
        if (environment.Url == Partner && !_signedIn) { throw new DevToolsException(Failure.NotSignedIn, "The host asks who you are.", "Sign in with the account you use in its admin."); }
        if (environment.Url == Guarded) { throw new DevToolsException(Failure.Refused, "Your account may not use the Authoring API.", "Ask an administrator of this host for the role Developer."); }
        if (environment.Url != Local && environment.Url != Staging && environment.Url != Production && environment.Url != Partner)
        {
            throw new DevToolsException(Failure.Unreachable, $"No answer from {environment.Url.Host}.", "Is the host running, and are you on the right network?");
        }
    }

    public async Task<IWorkspace> OpenAsync(EnvironmentRef environment, CancellationToken ct)
    {
        await AnswersAsync(environment, ct);
        return new DemoWorkspace(environment, environment.Url == Local ? "development" : environment.Url == Production ? "production" : "staging", Content, _pace, uncounted,
            restored: RestoredOf(environment));
    }
}

/// <summary>Whether a made-up host's database is a restored copy, which an adoption ends.</summary>
public sealed class DemoRestored(bool restored)
{
    private volatile bool _is = restored;
    public bool Is => _is;
    /// <summary>The environment the copy is of. Null when it is the host's own.</summary>
    public string? From => _is ? "production" : null;
    public string? Kind => From;
    public void Adopt() => _is = false;
}

public sealed class DemoWorkspace(EnvironmentRef environment, string kind, DemoContent content, Pace pace, bool uncounted, Func<DateTimeOffset>? now = null, DemoRestored? restored = null) : IWorkspace
{
    /// <summary>The staging host has more articles than are read, as a large site may.</summary>
    private const int Limit = 20_000;
    private readonly Dictionary<(string, string?, Guid?), DemoTable> _tables = [];
    public DemoChangesets Changesets { get; } = new(content);
    private readonly CancellationTokenSource _closed = new();
    private DemoOperations? _operations;
    private int _requests;
    private double _last;

    private DemoOperations Operations => LazyInitializer.EnsureInitialized(ref _operations, () => new DemoOperations(environment, kind, content, Ask, now, Changesets, _restored));

    public EnvironmentRef Environment => environment;
    public string EnvironmentKind => kind;
    private readonly DemoRestored _restored = restored ?? new(environment.Url == DemoEnvironments.Staging);
    // As the host said last, which an adoption doesn't change by itself.
    private (bool Is, string? From, string? Kind)? _told;
    private (bool Is, string? From, string? Kind) Told => _told ??= (_restored.Is, _restored.From, _restored.Kind);
    public bool Restored => Told.Is;
    public string? RestoredFrom => Told.From;
    public string? RestoredFromKind => Told.Kind;
    public async Task ReadRestoredAsync(CancellationToken ct) { await Ask("status", "", ct); Learn(); }
    private void Learn() => _told = (_restored.Is, _restored.From, _restored.Kind);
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

    private static string At(string about, DemoView? view) => view is null ? about : $"{about}@{view.Index}";

    public async Task<ITable> OpenAsync(string type, string? locale, CancellationToken ct, Guid? changeset = null)
    {
        var view = changeset is { } id ? Changesets.View(id) : null;
        lock (_tables) { if (_tables.TryGetValue((type, locale, changeset), out var open)) { return open; } }
        await Ask("table", At(type, view), ct);
        lock (_tables)
        {
            foreach (var key in _tables.Keys.Where(k => k.Item3 is not null && k.Item3 != changeset).ToList()) { _tables.Remove(key); }
            if (_tables.TryGetValue((type, locale, changeset), out var open)) { return open; }
            var table = _tables[(type, locale, changeset)] = new DemoTable(content[type], Types.First(t => t.Key == type), locale, kind == "staging" ? Limit : int.MaxValue, view);
            table.Advance(Math.Min(table.Total, 200), 0);
            _ = pace.Load(table, kind == "staging", _closed.Token);
            return table;
        }
    }

    public Task<string?> NoChangesetsAsync(CancellationToken ct) => Task.FromResult(environment.Url == DemoEnvironments.Partner ? "This host can't show content as a changeset has it. A newer version of Aronia can." : null);
    public async Task<ChangesetList> ChangesetsAsync(CancellationToken ct) { await Ask("changesets", "", ct); return Changesets.List(); }
    public async Task<ChangesetChoice> ChangesetAsync(Guid id, CancellationToken ct) { await Ask("changeset", id.ToString(), ct); return Changesets.Get(id); }

    public async Task RefreshAsync(ITable table, CancellationToken ct)
    {
        await Ask("refresh", table.Type.Key, ct);
        lock (_tables) { if (_tables.FirstOrDefault(t => t.Value == table).Key.Item3 is { } id) { Changesets.View(id); } }
        ((DemoTable)table).Grow();
    }

    public async Task<EntryDetail> GetAsync(Guid id, string? locale, CancellationToken ct, Guid? changeset = null)
    {
        var view = changeset is { } through ? Changesets.View(through) : null;
        await Ask("entry", At(id.ToString(), view), ct);
        var (type, row) = content.Find(id);
        if (row >= type.Count && view?.Made(type.Key).Contains(row) != true) { throw new DevToolsException(Failure.NotFound, $"There is no entry {id}"); }
        var detail = content.Detail(id, locale);
        if (view is not null) { detail = view.Of(type, row, detail, locale); }
        return detail with { Reading = new DemoReading(this, detail.FromSharedDraft ? null : changeset, view?.Revision ?? 0) };
    }

    public DemoContent Content => content;

    private DemoSaves? _saves;
    /// <summary>Saves drafts, and has what a check needs to make one go wrong.</summary>
    public DemoSaves Saves => LazyInitializer.EnsureInitialized(ref _saves, () => new DemoSaves(this, content, Ask, now));
    public Task<EditTarget> EditAsync(Guid? changeset, string? typedName, CancellationToken ct) => Saves.EditAsync(changeset, typedName, ct);
    public Task<SaveOutcome> SaveAsync(EditTarget target, DraftSave save, CancellationToken ct) => Saves.SaveAsync(target, save, ct);
    public Task<Review> CheckFieldAsync(EditTarget target, ITable table, IReadOnlyList<Guid> entries, FieldEdit edit, CancellationToken ct) => Saves.CheckFieldAsync(target, table, entries, edit, ct);
    public Task<SaveOutcome> AskAgainAsync(PendingSave save, CancellationToken ct) => Saves.AskAgainAsync(save, ct);

    public async Task<IReadOnlyList<Incoming>> ReferencesAsync(Guid id, CancellationToken ct, Guid? changeset = null) { await Ask("references", id.ToString(), ct); return content.IncomingTo(id); }
    public async Task<IReadOnlyList<HistoryItem>> HistoryAsync(Guid id, CancellationToken ct) { await Ask("history", id.ToString(), ct); return content.History(id); }

    private DemoListings? _listed;
    private DemoListings Lists => LazyInitializer.EnsureInitialized(ref _listed, () => new DemoListings(content, kind, environment.Name, _restored));
    private readonly Lazy<DemoPages> _pages = new(() => new(content));
    public IReadOnlyList<Listing> Listings => Lists.All;

    public async Task<PageBranch> PagesAsync(string site, Guid? parent, string? after, CancellationToken ct, Guid? changeset = null)
    {
        await Ask("pages", parent is null ? site : $"{site}/{parent}", ct);
        if (changeset is { } id) { Changesets.View(id); }
        return _pages.Value.Read(site, parent, after, changeset);
    }
    public async Task<RecordList> ListAsync(string listing, string? after, CancellationToken ct) { await Ask("listing", listing, ct); if (listing == "sync") { Learn(); } return Lists.List(listing, after); }
    public async Task<RecordDetail> RecordAsync(string listing, string id, CancellationToken ct) { await Ask("record", id, ct); return Lists.Record(listing, id); }
    public async Task<Section> MoreAsync(string listing, string id, string section, string after, CancellationToken ct) { await Ask("more", section, ct); return Lists.More(listing, id, section, after); }

    public Task<FoundEntries> FindAsync(string text, string? type, string? after, CancellationToken ct) => Operations.FindAsync(text, type, after, ct);
    public Task<IReadOnlyList<Operation>> OperationsAsync(CancellationToken ct) => Operations.ListAsync(ct);
    public Task<Operation> OperationAsync(OperationCall call, CancellationToken ct) => Operations.OperationAsync(call, ct);
    public Task<RecordDetail> ReadAsync(OperationCall call, CancellationToken ct) => Operations.ReadAsync(call, ct);
    private DemoUploads? _uploads;
    public DemoUploads Uploads => LazyInitializer.EnsureInitialized(ref _uploads, () => new DemoUploads(this, Ask, now));
    public Task<Review> CheckUploadAsync(string file, CancellationToken ct, IProgress<string>? progress = null) => Uploads.CheckAsync(file, ct, progress);
    public async Task<byte[]> PictureAsync(string sha256, CancellationToken ct) { await Ask("picture", sha256, ct); return DemoPicture.Of(sha256); }
    public Task<FileAnswer> FileAsync(OperationCall call, CancellationToken ct) => Uploads.LookAsync(call, ct);
    public Task<FileAnswer> SaveFileAsync(OperationCall call, string path, bool replace, CancellationToken ct, IProgress<string>? progress = null) => Uploads.SaveAsync(path, replace, ct, progress);
    private DemoPush? _push;
    private DemoPush Pushes => LazyInitializer.EnsureInitialized(ref _push, () => new DemoPush(this, Ask, now, _restored));
    public Task<Review> CheckPushAsync(ISource source, PushChoice choice, CancellationToken ct, IProgress<string>? progress = null) => Pushes.CheckAsync(source, choice, ct, progress);
    public Task<Review> CheckAsync(OperationCall call, CancellationToken ct) => Operations.CheckAsync(call, ct);
    public Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress = null) =>
        Pushes.RunAsync(review, typedName, ct, progress) ?? Uploads.RunAsync(review, typedName, ct, progress) ?? Saves.RunAsync(review, typedName, ct) ?? Operations.RunAsync(review, typedName, ct, progress);

    public void Dispose() { _closed.Cancel(); _push?.Dispose(); }
}

/// <summary>A type's entries, of which the first ones are listed. Their fields come from the top, after those of the preferred rows.</summary>
public sealed class DemoTable : ITable
{
    private readonly DemoType _type;
    private readonly DemoView? _view;
    private readonly bool _truncated;
    private readonly Lock _lock = new();
    private readonly bool[] _tried, _read;
    private volatile int _listed;
    private int _done, _failed, _next;
    private IReadOnlyList<int> _preferred = [];
    private DateTimeOffset? _waiting;
    private DevToolsException? _error;

    public DemoTable(DemoType type, TypeInfo info, string? locale, int limit, DemoView? view = null)
    {
        _view = view;
        (_type, Locale, Type, Total, _truncated) = (type, locale, info, Math.Min(limit, type.Count), type.Count > limit);
        (_tried, _read, _made) = (new bool[Total], new bool[Total], view?.Made(type.Key) ?? []);
        // The title and status first, then the fields, then the rest, as the contract says.
        Columns = [.. type.Fields.Take(2).Concat(type.Fields.Skip(2).Where(f => !f.Listed)).Concat(type.Fields.Skip(2).Where(f => f.Listed)).Select(f => new DemoColumn(this, f))];
    }

    public int Total { get; }
    public TypeInfo Type { get; }
    public string? Locale { get; }
    public IReadOnlyList<Column> Columns { get; }
    public int Count => _listed + (_listed == Total ? _made.Length : 0);
    // The entries that were made in the changeset come after the others.
    private volatile int[] _made = [];
    /// <summary>Lists what was made since.</summary>
    public void Grow() { if (_view?.Made(_type.Key) is { } made && made.Length != _made.Length) { _made = made; Changed?.Invoke(); } }
    private int At(int row) => row < Total ? row : _made[row - Total];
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

    /// <summary>What was saved is in the changeset, which the cells are read from.</summary>
    public void Saved(EntryDetail entry) => Changed?.Invoke();

    public void Fail(DevToolsException error) { lock (_lock) { _error = error; } Changed?.Invoke(); }
    public void WaitUntil(DateTimeOffset? until) { lock (_lock) { _waiting = until; } Changed?.Invoke(); }
    public void Prefer(IReadOnlyList<int> rows) { lock (_lock) { _preferred = rows; } }

    public Guid Id(int row) => _type.Id(At(row));
    public string Title(int row) => _view?.Title(_type, At(row), Locale) ?? _type.Title(row);
    public string Status(int row) => _view?.Status(_type, At(row)) ?? _type.Status(row);
    public bool FromSharedDraft(int row) => _view?.FromSharedDraft(_type, At(row)) == true;
    public int? RowOf(Guid id) => _type.RowOf(id) is not { } row ? null : row < Total ? row < _listed ? row : null : Array.IndexOf(_made, row) is >= 0 and var at && _listed == Total ? Total + at : null;

    private sealed class DemoColumn(DemoTable table, Values values) : Column(values.Key, values.Kind)
    {
        public override TimeShape Shape => values.Shape;
        // The title, the status and the languages are what a changeset has its own of.
        private readonly bool _title = table._view is not null && values == table._type.Fields[0], _status = table._view is not null && values.Key == "status", _locales = table._view is not null && values.Key == "locales";
        private bool Read(int row) => values.Listed || row >= table.Total || table._read[row];
        private string? Saved(int row) => !_title && table._view is { } view && view.Has(table.Id(row), values.Key, out var json, table.Locale) ? json : null;
        public override Cell State(int row) => !Read(row) ? Cell.Pending : (Saved(row) is { } saved ? saved != "null" : _title || _status || _locales || values.Has(table.At(row))) ? Cell.Value : Cell.Null;
        public override string? Text(int row) => !Read(row) ? null : Saved(row) is { } saved ? table._view!.Text(values, saved) : _title ? table.Title(row) : _status ? table.Status(row)
            : _locales ? string.Join(", ", table._view!.Languages(table.Id(row), (values.Text(table.At(row)) ?? "en").Split(", "))) : values.Line(table.At(row));
        public override double Number(int row) => Read(row) && Saved(row) is { } saved ? double.TryParse(saved, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : double.NaN : Read(row) ? values.Number(table.At(row)) : double.NaN;
        public override IReadOnlyList<string>? Categories => values.Categories;
        public override int Category(int row) => !Read(row) ? -1 : Saved(row) is { } saved && values.Categories is { } all ? all.ToList().IndexOf(table._view!.Text(values, saved) ?? "")
            : _status ? Array.IndexOf((string[])values.Categories!, table.Status(row)) : _locales ? Array.IndexOf((string[])values.Categories!, Text(row)) : values.Category(table.At(row));
        public override IReadOnlyList<EntryRef> Refs(int row) => !Read(row) ? [] : Saved(row) is { } saved ? values is References ? table._view!.Refs(saved) : [] : values.Refs(table.At(row));
        public override int Compare(int a, int b) => _title ? base.Compare(a, b) : _status ? Category(a).CompareTo(Category(b)) : Read(a) && Read(b) ? values.Compare(table.At(a), table.At(b)) : Read(a).CompareTo(Read(b));
    }
}
