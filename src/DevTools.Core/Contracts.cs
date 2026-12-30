namespace Aronia.DevTools.Core;

// What the UI knows of an Aronia host. The UI never sees HTTP, JSON contracts or tokens, and Core never sees Avalonia.
// Everything here only reads.

/// <summary>An environment a person can open: its name, its host, and where it came from (an aronia.json, or a sign-in the CLI stored).</summary>
public sealed record EnvironmentRef(string Name, Uri Url, string? Project, bool SignedIn);

public interface IEnvironments
{
    /// <summary>The environments known on this machine, without asking any host.</summary>
    Task<IReadOnlyList<EnvironmentRef>> ListAsync(CancellationToken ct);

    /// <summary>
    /// Opens an environment: signs in with the stored token, and reads who the host is, its types and their counts.
    /// Throws <see cref="DevToolsException"/> with <see cref="Failure.NotSignedIn"/> when a person must sign in first.
    /// </summary>
    Task<IWorkspace> OpenAsync(EnvironmentRef environment, CancellationToken ct);

    /// <summary>Signs a person in through their browser, as <c>aronia login</c> does, and stores the token where the CLI keeps it.</summary>
    Task SignInAsync(EnvironmentRef environment, CancellationToken ct);
}

public enum Failure { NotSignedIn, Unreachable, Refused, NotFound, NotAronia, Unexpected }

/// <summary>A failure to show: a sentence that says what happened, and what to do about it when the host said.</summary>
public sealed class DevToolsException(Failure failure, string message, string? hint = null, Exception? inner = null) : Exception(message, inner)
{
    public Failure Failure { get; } = failure;
    public string? Hint { get; } = hint;
}

/// <summary>One open environment.</summary>
public interface IWorkspace : IDisposable
{
    EnvironmentRef Environment { get; }

    /// <summary><c>development</c>, <c>test</c>, <c>staging</c> or <c>production</c>, as the host says.</summary>
    string EnvironmentKind { get; }
    string HostVersion { get; }
    string Actor { get; }
    IReadOnlyList<string> Locales { get; }
    IReadOnlyList<TypeInfo> Types { get; }

    /// <summary>
    /// The entries of a type, drafts included, in a locale (null: each entry's default). Returns when the first page is
    /// listed; the rest and the fields' values come in the background, told by <see cref="ITable.Changed"/>. The same
    /// type and locale give the same table until <see cref="RefreshAsync"/>.
    /// </summary>
    Task<ITable> OpenAsync(string type, string? locale, CancellationToken ct);

    /// <summary>Reads what changed since the table was read.</summary>
    Task RefreshAsync(ITable table, CancellationToken ct);

    Task<EntryDetail> GetAsync(Guid id, string? locale, CancellationToken ct);
    Task<IReadOnlyList<Incoming>> ReferencesAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<HistoryItem>> HistoryAsync(Guid id, CancellationToken ct);

    /// <summary>How long the latest answers from the host took, and how many there were, for the status line.</summary>
    (int Requests, double LastMilliseconds) Traffic { get; }
}

/// <summary>A content type. <see cref="Kind"/> is <c>page</c>, <c>entry</c> or <c>asset</c>. <see cref="Count"/> is null while it isn't known.</summary>
public sealed record TypeInfo(string Key, string Label, string Kind, string? Description, int? Count, IReadOnlyList<FieldInfo> Fields);

public sealed record FieldInfo(string Key, string Kind, bool Localized, bool Required);

/// <summary>How far a table has come. <see cref="Detailed"/> counts the entries whose fields are read; until then their cells are <see cref="Cell.Pending"/>.</summary>
public sealed record Loading(int Listed, int Detailed, bool Complete, bool Truncated, DevToolsException? Error)
{
    /// <summary>Whether every entry is listed, so that <see cref="Listed"/> is the type's count. Their fields may still be on their way.</summary>
    public bool ListingDone { get; init; }

    /// <summary>Entries whose fields could not be read. Their cells stay pending. <see cref="Complete"/> is true when nothing more is on its way, so check this too.</summary>
    public int Failed { get; init; }

    /// <summary>When reading goes on, while it waits so as not to use up the person's requests on the host. Null when it isn't waiting.</summary>
    public DateTimeOffset? WaitingUntil { get; init; }
}

/// <summary>Whether a cell has a value, is null, or isn't read yet.</summary>
public enum Cell { Value, Null, Pending }

/// <summary>
/// Entries as rows, kept in memory. A row keeps its number while the table grows. Read from the UI thread while a loader
/// writes, so implementations publish whole columns or rows safely. <see cref="Changed"/> is raised on any thread, at most ten times a second.
/// </summary>
public interface ITable
{
    TypeInfo Type { get; }
    string? Locale { get; }

    /// <summary>
    /// The title first, under its field's key when the type has a title field (else <c>title</c>), then status, then the type's other fields in the
    /// schema's order, then updatedAt, updatedBy, site, locales, url and id. Keys are unique: a field named like one of these is <c>fields.status</c>, say.
    /// </summary>
    IReadOnlyList<Column> Columns { get; }
    int Count { get; }
    Loading Loading { get; }
    event Action? Changed;

    Guid Id(int row);
    string Title(int row);

    /// <summary><c>published</c>, <c>changed</c>, <c>draft</c> or <c>scheduled</c>.</summary>
    string Status(int row);
    int? RowOf(Guid id);

    /// <summary>
    /// Asks for these rows' fields first, usually those on screen: a large type takes minutes to read whole, because a host limits requests by the minute.
    /// Replaces the previous wish. Cheap to call, from any thread.
    /// </summary>
    void Prefer(IReadOnlyList<int> rows) { }
}

public enum ColumnKind { Text, Status, Enum, Boolean, Number, Date, Ref, Refs, Rich, Json, Id }

public sealed record EntryRef(Guid Id, string Type, string? Title);

public abstract class Column(string key, ColumnKind kind)
{
    public string Key { get; } = key;
    public ColumnKind Kind { get; } = kind;
    public abstract Cell State(int row);

    /// <summary>One line for a cell: rich text as its plain text, components as their count and types. Null unless <see cref="State"/> is a value.</summary>
    public abstract string? Text(int row);

    /// <summary>A number, or a date as UTC ticks. NaN without a value.</summary>
    public virtual double Number(int row) => double.NaN;

    /// <summary>For columns with few different values (status, enums, booleans, references): the values, and each row's as an index in them (-1: none).</summary>
    public virtual IReadOnlyList<string>? Categories => null;
    public virtual int Category(int row) => -1;
    public virtual IReadOnlyList<EntryRef> Refs(int row) => [];
    public virtual int Compare(int a, int b) => string.Compare(Text(a), Text(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>One entry read whole. <see cref="Json"/> is the host's own answer, indented. <see cref="Changes"/> is what its draft changes.</summary>
public sealed record EntryDetail(Guid Id, string Type, string? Locale, string Title, string Status, string? Url, IReadOnlyList<string> Locales,
    IReadOnlyList<DetailField> Fields, IReadOnlyList<FieldChange> Changes, string Json);

/// <summary>A field for reading: <see cref="Text"/> may have several lines. <see cref="Refs"/> are the entries it refers to, at any depth.</summary>
public sealed record DetailField(string Key, ColumnKind Kind, string? Text, IReadOnlyList<EntryRef> Refs);

public sealed record FieldChange(string Key, string? Published, string? Draft);

/// <summary>The entries of one type that refer to an entry through one field.</summary>
public sealed record Incoming(string Type, string Field, IReadOnlyList<IncomingEntry> Entries);
public sealed record IncomingEntry(Guid Id, string? Title, string Status);

public sealed record HistoryItem(string? Version, DateTimeOffset At, string? By, bool ByAgent, string What);

/// <summary>A query line, parsed for one table. See <c>Query</c>.</summary>
public sealed record QueryResult(int[] Rows, IReadOnlyList<string> Words, Column? Sort, bool Descending, string? Error, int Pending, double Milliseconds);
public sealed record Bucket(string Label, int Count, string? Term);
public sealed record Facet(IReadOnlyList<Bucket> Buckets, bool Histogram);
