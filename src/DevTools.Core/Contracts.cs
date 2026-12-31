namespace Aronia.DevTools.Core;

// What the UI knows of an Aronia host. The UI never sees HTTP, JSON contracts or tokens, and Core never sees Avalonia.
// Everything in this file only reads, apart from what IWorkspace has of Operations.cs and Editing.cs.

/// <summary>An environment a person can open: its name, its host, and where it came from (an aronia.json, or a sign-in the CLI stored).</summary>
public sealed record EnvironmentRef(string Name, Uri Url, string? Project, bool SignedIn);

public interface IEnvironments
{
    /// <summary>The environments known on this machine, without asking any host.</summary>
    /// <param name="projectFolder">A project whose environments come first. Null looks for one from the working directory up.</param>
    Task<IReadOnlyList<EnvironmentRef>> ListAsync(string? projectFolder, CancellationToken ct);

    /// <summary>
    /// Opens an environment: signs in with the stored token, and reads who the host is, its types and their counts.
    /// Throws <see cref="DevToolsException"/> with <see cref="Failure.NotSignedIn"/> when a person must sign in first.
    /// </summary>
    Task<IWorkspace> OpenAsync(EnvironmentRef environment, CancellationToken ct);

    /// <summary>Signs a person in through their browser, as <c>aronia login</c> does, and stores the token where the CLI keeps it.</summary>
    /// <param name="admin">Whether to ask for admin rights too, which the CLI then has as well. Only when the person chose it.</param>
    Task SignInAsync(EnvironmentRef environment, bool admin, CancellationToken ct);

    /// <summary>
    /// Opens an environment to push from, with a sign-in of its own that is only used for reading it. Throws <see cref="DevToolsException"/> as <see cref="OpenAsync"/> does,
    /// also with <see cref="Failure.NotSignedIn"/>, which is then about this environment and not about the open one.
    /// </summary>
    Task<ISource> SourceAsync(EnvironmentRef environment, CancellationToken ct) => throw new DevToolsException(Failure.Refused, "Content can't be pushed from here.");
}

public enum Failure { NotSignedIn, Unreachable, Refused, NotFound, NotAronia, Unexpected }

/// <summary>A failure to show: a sentence that says what happened, and what to do about it when the host said.</summary>
public sealed class DevToolsException(Failure failure, string message, string? hint = null, Exception? inner = null) : Exception(message, inner)
{
    public Failure Failure { get; } = failure;
    public string? Hint { get; } = hint;

    /// <summary>What the host found wrong in an input, and where.</summary>
    public IReadOnlyList<InputError> Errors { get; init; } = [];

    /// <summary>Whether signing in again with admin rights is what it takes.</summary>
    public bool NeedsAdmin { get; init; }

    /// <summary>
    /// Whether the host refused a plan because publishing it needs a person's approval. <see cref="IProjects.CheckAsync"/> can then be asked again without
    /// publishing.
    /// </summary>
    public bool NeedsApproval { get; init; }

    /// <summary>Whether what wasn't found is the changeset that content was read through, and not the entry.</summary>
    public bool ChangesetGone { get; init; }

    /// <summary>Whether the call may have been carried out all the same: a dry run whose answer didn't say that it was one.</summary>
    public bool MayHaveRun { get; init; }

    /// <summary>Whether this is about the environment that a push comes from. Its sign-in may be lost while that of the open one is good, so it is never <see cref="Failure.NotSignedIn"/>.</summary>
    public bool AtSource { get; init; }

    /// <summary>Whether signing in to the environment that a push comes from is what it takes, with <see cref="AtSource"/>.</summary>
    public bool SignInAtSource { get; init; }

    /// <summary>Whether a push only gets on by <see cref="PushChoice.Reset"/>: the source doesn't know the place that the last push came to.</summary>
    public bool SendAllAgain { get; init; }
}

/// <summary>One open environment.</summary>
public interface IWorkspace : IDisposable
{
    EnvironmentRef Environment { get; }

    /// <summary><c>development</c>, <c>test</c>, <c>staging</c> or <c>production</c>, as the host says.</summary>
    string EnvironmentKind { get; }

    /// <summary>Whether the database was restored from another environment and not adopted here, from the host's meta.</summary>
    bool Restored => false;

    /// <summary>The environment the database came from when it is restored; null otherwise, or when the host doesn't say.</summary>
    string? RestoredFrom => null;

    /// <summary>The kind of the environment the database came from when it is restored; null otherwise.</summary>
    string? RestoredFromKind => null;

    /// <summary>
    /// Asks the host again for <see cref="Restored"/> and where the database came from, which an adoption changes. Reading the list <c>sync</c> brings them up
    /// to date too. A host that can't say leaves them as they are.
    /// </summary>
    Task ReadRestoredAsync(CancellationToken ct) => Task.CompletedTask;

    string HostVersion { get; }
    string Actor { get; }

    /// <summary>The person's id at the host, since two can have the same name. Null when it isn't known.</summary>
    string? ActorId => null;
    IReadOnlyList<string> Locales { get; }
    IReadOnlyList<TypeInfo> Types { get; }
    IReadOnlyList<Site> Sites { get; }

    /// <summary>
    /// The entries of a type, drafts included, in a locale (null: each entry's default). Returns when the first page is
    /// listed; the rest and the fields' values come in the background, told by <see cref="ITable.Changed"/>. The same
    /// type and locale give the same table until <see cref="RefreshAsync"/>.
    /// </summary>
    /// <param name="changeset">Reads the entries as this changeset has them. Only the tables of the changeset that was asked for last are kept.</param>
    Task<ITable> OpenAsync(string type, string? locale, CancellationToken ct, Guid? changeset = null);

    /// <summary>Reads what changed since the table was read.</summary>
    Task RefreshAsync(ITable table, CancellationToken ct);

    /// <summary>
    /// One page of a site's page tree: the pages under <paramref name="parent"/>, or the site's top-level pages when
    /// it is null, 200 pages at a time. <paramref name="after"/> is the previous answer's <see cref="PageBranch.Next"/>.
    /// When <paramref name="changeset"/> is given, the branch is read through it. Unpublished pages are included.
    /// </summary>
    Task<PageBranch> PagesAsync(string site, Guid? parent, string? after, CancellationToken ct, Guid? changeset = null) =>
        throw new DevToolsException(Failure.NotFound, "This host can't show its page tree.");

    Task<EntryDetail> GetAsync(Guid id, string? locale, CancellationToken ct, Guid? changeset = null);
    Task<IReadOnlyList<Incoming>> ReferencesAsync(Guid id, CancellationToken ct, Guid? changeset = null);
    Task<IReadOnlyList<HistoryItem>> HistoryAsync(Guid id, CancellationToken ct);

    /// <summary>Why content can't be read through a changeset here, as a sentence: an older host, or a person who may not. Null when it can.</summary>
    Task<string?> NoChangesetsAsync(CancellationToken ct) => Task.FromResult<string?>("This host can't show content as a changeset has it.");

    /// <summary>The changesets that aren't finished, the last changed first.</summary>
    Task<ChangesetList> ChangesetsAsync(CancellationToken ct) => Task.FromResult(new ChangesetList([], false));

    /// <summary>One changeset as it is now, finished or not, with <see cref="ChangesetChoice.Entries"/>. Throws with <see cref="DevToolsException.ChangesetGone"/> when there is none.</summary>
    Task<ChangesetChoice> ChangesetAsync(Guid id, CancellationToken ct) => throw new DevToolsException(Failure.NotFound, "There is no such changeset.") { ChangesetGone = true };

    /// <summary>What the host has besides content, in the order to show it: changesets, the schema, jobs and so on. Only what this host and this person can read.</summary>
    IReadOnlyList<Listing> Listings => [];

    /// <summary>A page of a listing, from the start or from <see cref="RecordList.Next"/>.</summary>
    Task<RecordList> ListAsync(string listing, string? after, CancellationToken ct) => throw new DevToolsException(Failure.NotFound, $"There is no listing '{listing}'.");

    Task<RecordDetail> RecordAsync(string listing, string id, CancellationToken ct) => throw new DevToolsException(Failure.NotFound, $"There is no listing '{listing}'.");

    /// <summary>The next page of a section, from its <see cref="Section.Next"/>. It has the same <see cref="Section.Key"/> and only the new rows.</summary>
    Task<Section> MoreAsync(string listing, string id, string section, string after, CancellationToken ct) => throw new DevToolsException(Failure.NotFound, $"There is no listing '{listing}'.");

    /// <summary>Entries of any type by an address, an id or a path of this host (the entry it names, first), or by words in their text, drafts included.</summary>
    /// <param name="type">Only entries of this type, or null.</param>
    /// <param name="after">From <see cref="FoundEntries.Next"/>, or null for the first page.</param>
    Task<FoundEntries> FindAsync(string text, string? type, string? after, CancellationToken ct);

    /// <summary>Every operation the host has, by name. Read once for each workspace.</summary>
    Task<IReadOnlyList<Operation>> OperationsAsync(CancellationToken ct);

    /// <summary>The operation as it is for an input filled in so far. A job has an input of its own, which is known once the job is chosen.</summary>
    Task<Operation> OperationAsync(OperationCall call, CancellationToken ct);

    /// <summary>
    /// Calls an operation that only reads. Refuses any other. The answer is drawn as a record. When it is one page of several, a section's
    /// <see cref="Section.Note"/> says so: <see cref="MoreAsync"/> is for listings only.
    /// </summary>
    Task<RecordDetail> ReadAsync(OperationCall call, CancellationToken ct);

    /// <summary>The file with this SHA-256 (in small letters) as the host has it, or null when it hasn't. Only asks.</summary>
    Task<HostFile?> FindFileAsync(string sha256, CancellationToken ct) => throw new DevToolsException(Failure.Refused, "This host can't be asked for its files.");

    /// <summary>
    /// A small picture of an uploaded image, as the bytes of an image file. The host is asked for one 640 pixels wide, and whoever draws it checks its size. Only reads. Throws <see cref="DevToolsException"/> when
    /// the host has no such file or can't make one.
    /// </summary>
    Task<byte[]> PictureAsync(string sha256, CancellationToken ct) => throw new DevToolsException(Failure.Refused, "This host can't be asked for its pictures.");

    /// <summary>
    /// Asks for a dry run of an operation that writes, and gives what it showed for a person to agree to. Throws <see cref="DevToolsException"/>, with
    /// <see cref="DevToolsException.Errors"/>, when the host refuses the input, or when the input leaves the choice of layer to the host.
    /// </summary>
    Task<Review> CheckAsync(OperationCall call, CancellationToken ct);

    /// <summary>
    /// Carries out what a person agreed to. This and <see cref="SaveAsync"/> are the only ways to write. A failure is an <see cref="Outcome"/> and not an exception. Once the call is
    /// sent, cancelling stops the waiting and not the call, and gives <see cref="Outcome.Unknown"/>.
    /// </summary>
    /// <param name="typedName">What the person typed, when the review asks for <see cref="Consent.Name"/>. It must be the environment's name, or nothing is sent.</param>
    /// <param name="progress">Gets a sentence after each step of a call that takes several. Raised on any thread.</param>
    Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress = null);

    /// <summary>
    /// Checks a push of the source's published content to this environment, as a <see cref="Review"/> with <see cref="Review.Push"/>. Only reads both and tries the first page.
    /// <see cref="RunAsync"/> sends all of it. The outcome says in words when it was stopped or waits for approval, and links to the changeset or to the page to approve it on.
    /// </summary>
    /// <param name="progress">Gets a sentence now and then while the source is read.</param>
    Task<Review> CheckPushAsync(ISource source, PushChoice choice, CancellationToken ct, IProgress<string>? progress = null) =>
        throw new DevToolsException(Failure.Refused, "Content can't be pushed to this environment.");

    /// <summary>
    /// Asks for leave to save drafts in a changeset, and writes nothing. On this machine nobody is asked, and <paramref name="changeset"/> is the last one used
    /// here, or null: the first save finds or makes another when it isn't open. Elsewhere, call it when the person has agreed, by a click or with the
    /// name typed, as <see cref="Consents"/> says. Throws <see cref="DevToolsException"/> when the name is wrong, the changeset isn't open, or the host can't do it.
    /// </summary>
    Task<EditTarget> EditAsync(Guid? changeset, string? typedName, CancellationToken ct) => throw new DevToolsException(Failure.Refused, "Drafts can't be saved here.");

    /// <summary>
    /// Saves all the edits or none, without a review. A failure is a <see cref="SaveOutcome"/> and not an exception. Saves go one at a time. Cancelling throws
    /// while the text isn't sent, and afterwards gives <see cref="SaveOutcome.Unknown"/>. Edits that change nothing send nothing.
    /// </summary>
    Task<SaveOutcome> SaveAsync(EditTarget target, DraftSave save, CancellationToken ct) => throw new DevToolsException(Failure.Refused, "Drafts can't be saved here.");

    /// <summary>Asks for the answer of a save that has none, by sending the same call with the same key.</summary>
    Task<SaveOutcome> AskAgainAsync(PendingSave save, CancellationToken ct) => throw new DevToolsException(Failure.Refused, "Drafts can't be saved here.");

    /// <summary>
    /// Reads the entries again as the target's changeset has them, and tries to set one field in all of them. Nothing is written. The review is run by
    /// <see cref="RunAsync"/>, for all the entries or none, and gives <see cref="Outcome.Stale"/> when the field has changed in any of them since. Throws
    /// <see cref="DevToolsException"/> when the target's leave has ended, the value can't be sent, or <see cref="ManyEntries"/> says no.
    /// </summary>
    /// <param name="table">Where the entries were chosen. It gives their type and language, and the values that the person saw.</param>
    Task<Review> CheckFieldAsync(EditTarget target, ITable table, IReadOnlyList<Guid> entries, FieldEdit edit, CancellationToken ct) =>
        throw new DevToolsException(Failure.Refused, "One field can't be set in many entries here.");

    /// <summary>
    /// Reads a file on this machine and asks whether the host has it. Nothing is sent, and there is no dry run, since that would send the file twice.
    /// <see cref="RunAsync"/> sends it. While it is being sent, cancelling stops the call itself and throws: the host keeps nothing, and the review still holds.
    /// Throws <see cref="DevToolsException"/> when it isn't an ordinary file that can be read. No text here has the file's path.
    /// </summary>
    /// <param name="progress">Gets a sentence now and then while a large file is read. Raised on any thread.</param>
    Task<Review> CheckUploadAsync(string file, CancellationToken ct, IProgress<string>? progress = null) => throw new DevToolsException(Failure.Refused, "Files can't be uploaded here.");

    /// <summary>What the file is that an operation answers with (<see cref="Operation.GivesFile"/>), without reading it. Its name is safe to suggest for a new file.</summary>
    Task<FileAnswer> FileAsync(OperationCall call, CancellationToken ct) => throw new DevToolsException(Failure.Refused, "Files can't be saved here.");

    /// <summary>
    /// Writes the file that an operation answers with to a path on this machine. It has its name only when all of it is there, and nothing is left behind
    /// otherwise. Cancelling throws. Any other failure is a <see cref="DevToolsException"/>.
    /// </summary>
    /// <param name="replace">Whether the person has agreed to replace the file that is there. Without that, a file that is there is an error.</param>
    Task<FileAnswer> SaveFileAsync(OperationCall call, string path, bool replace, CancellationToken ct, IProgress<string>? progress = null) =>
        throw new DevToolsException(Failure.Refused, "Files can't be saved here.");

    /// <summary>How long the latest answers from the host took, and how many there were, for the status line.</summary>
    (int Requests, double LastMilliseconds) Traffic { get; }
}

/// <summary>A changeset that content can be read through. <see cref="State"/> is the host's word for it, in plain words. <see cref="Mine"/> is whether this person owns it.</summary>
public sealed record ChangesetChoice(Guid Id, string Title, string State, string Owner, bool Mine, DateTimeOffset Updated)
{
    /// <summary>Whether it is published or closed, so that content read through it says nothing any more.</summary>
    public bool Finished { get; init; }

    /// <summary>Whether <c>aronia cs use</c> chose it for this project on this machine.</summary>
    public bool UsedByCli { get; init; }

    /// <summary>What it has of each entry: a draft, or only something recorded about it. Null in a list, which doesn't say.</summary>
    public IReadOnlyDictionary<Guid, ChangesetPart>? Entries { get; init; }
}

/// <summary>What a changeset does with an entry.</summary>
public enum ChangesetPart { Changes, Creates, Unpublishes, Deletes }

/// <param name="More">Whether the host has more than were read.</param>
public sealed record ChangesetList(IReadOnlyList<ChangesetChoice> Items, bool More);

/// <summary>A content type. <see cref="Kind"/> is <c>page</c>, <c>entry</c> or <c>asset</c>. <see cref="Count"/> is null while it isn't known.</summary>
public sealed record TypeInfo(string Key, string Label, string Kind, string? Description, int? Count, IReadOnlyList<FieldInfo> Fields)
{
    /// <summary>What a new entry of the type needs besides its fields.</summary>
    public NewEntry New { get; init; } = new([], []);

    /// <summary>For an asset: <c>image</c>, <c>video</c>, <c>audio</c>, or <c>file</c>, which takes any. Null when the host doesn't say, and for every other type.</summary>
    public string? AssetKind { get; init; }
}

/// <param name="Sites">The ids of the sites that it may belong to, of which it needs one. Empty when it needs none.</param>
/// <param name="Parents">The types of page that it can stand under. Empty when it has no place in a tree of pages.</param>
public sealed record NewEntry(IReadOnlyList<string> Sites, IReadOnlyList<string> Parents)
{
    /// <summary>Whether it can't be at the top of its site.</summary>
    public bool ParentRequired { get; init; }

    /// <summary>The fields that start with content of the type's own when they are left out.</summary>
    public IReadOnlyList<string> Starts { get; init; } = [];

    /// <summary>Why no entry of the type can be made here, as a sentence, or null when it can.</summary>
    public string? WhyNot { get; init; }
}

public sealed record FieldInfo(string Key, string Kind, bool Localized, bool Required)
{
    /// <summary>
    /// The control its editor uses, reusing the form's <see cref="InputKind"/>. A kind this version doesn't know gets
    /// <see cref="InputKind.Json"/>, never a guess.
    /// </summary>
    public InputKind Editor { get; init; } = InputKind.Json;

    /// <summary>Whether the value is a list of the editor's values: a list of scalars, or a list of references.</summary>
    public bool Many { get; init; }

    /// <summary>For a list of scalars, the kind of its items, whose editor <see cref="Editor"/> is.</summary>
    public string? ItemKind { get; init; }

    /// <summary>For a reference, the type keys it may point to. Empty when the host named none.</summary>
    public IReadOnlyList<string> Targets { get; init; } = [];

    /// <summary>For an enum, the values it takes, in the host's order.</summary>
    public IReadOnlyList<Choice> Choices { get; init; } = [];

    /// <summary>Why the field can't be edited, as one short sentence. Null when it can.</summary>
    public string? ReadOnly { get; init; }
}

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
    /// Whether the row shows the shared draft in a table read through a changeset: the entry was never published, and the changeset has no draft of it,
    /// so that its own values there are only defaults.
    /// </summary>
    bool FromSharedDraft(int row) => false;

    /// <summary>
    /// Asks for these rows' fields first, usually those on screen: a large type takes minutes to read whole, because a host limits requests by the minute.
    /// Replaces the previous wish. Cheap to call, from any thread.
    /// </summary>
    void Prefer(IReadOnlyList<int> rows) { }

    /// <summary>
    /// Shows an entry that this person just saved in its row, without asking the host. A reading that began before the save doesn't bring the old values back.
    /// Does nothing when the table has no such row.
    /// </summary>
    void Saved(EntryDetail entry) { }
}

public enum ColumnKind { Text, Status, Enum, Boolean, Number, Date, Ref, Refs, Rich, Json, Id }

public sealed record EntryRef(Guid Id, string Type, string? Title);

public abstract class Column(string key, ColumnKind kind)
{
    public string Key { get; } = key;
    public ColumnKind Kind { get; } = kind;

    /// <summary>For a date column: whether its values are moments, days or times of the day.</summary>
    public virtual TimeShape Shape => TimeShape.Moment;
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
    IReadOnlyList<DetailField> Fields, IReadOnlyList<FieldChange> Changes, string Json)
{
    /// <summary>Whether this is the shared draft, although it was read through a changeset. See <see cref="ITable.FromSharedDraft"/>.</summary>
    public bool FromSharedDraft { get; init; }

    /// <summary>What a save goes by. Null when this host's answer can't be saved over.</summary>
    public EntryReading? Reading { get; init; }

    public IReadOnlyList<DetailAction> Actions { get; init; } = [];

    /// <summary>Who had this draft open in the admin when it was read, in this language or in the fields that all languages share.</summary>
    public IReadOnlyList<OpenBy> Open { get; init; } = [];
}

/// <summary>Somebody who has a draft open in the admin. <see cref="You"/> is whether it is the person who is signed in here.</summary>
public sealed record OpenBy(string Name, bool You, DateTimeOffset Since);

/// <summary>
/// Rich text as Markdown when the Markdown reads back as the same document. <see cref="Text"/> is null when it can't,
/// and <see cref="Reason"/> is then one short sentence for the person saying why it is edited as JSON.
/// </summary>
public sealed record FieldMarkdown(string? Text, string? Reason);

/// <summary>
/// A field for reading: <see cref="Text"/> may have several lines. <see cref="Refs"/> are the entries it refers to, at any depth.
/// </summary>
public sealed record DetailField(string Key, ColumnKind Kind, string? Text, IReadOnlyList<EntryRef> Refs)
{
    /// <summary>
    /// The value exactly as the host sent it, as JSON, kept only here and never in a table. Null when the host left the
    /// field out; a value the host sent as null is <c>"null"</c>.
    /// </summary>
    public string? Raw { get; init; }

    /// <summary>For rich text: its Markdown when it reads back as the same document, or why it is edited as JSON instead. Null for other kinds.</summary>
    public FieldMarkdown? Markdown { get; init; }
}

public sealed record FieldChange(string Key, string? Published, string? Draft);

/// <summary>The entries of one type that refer to an entry through one field.</summary>
public sealed record Incoming(string Type, string Field, IReadOnlyList<IncomingEntry> Entries);
public sealed record IncomingEntry(Guid Id, string? Title, string Status);

public sealed record HistoryItem(string? Version, DateTimeOffset At, string? By, bool ByAgent, string What);

/// <summary>A query line, parsed for one table. See <c>Query</c>.</summary>
public sealed record QueryResult(int[] Rows, IReadOnlyList<string> Words, Column? Sort, bool Descending, string? Error, int Pending, double Milliseconds);
public sealed record Bucket(string Label, int Count, string? Term);
public sealed record Facet(IReadOnlyList<Bucket> Buckets, bool Histogram);

// Everything but content has one shape: a list of records, and a record's detail made of facts and sections. The host side says what they hold and
// the UI draws them, so another listing needs no screen of its own.

/// <summary>A list the host has. <see cref="Key"/> is the CLI's word for it (<c>changesets</c>, <c>jobs</c>).</summary>
public sealed record Listing(string Key, string Label, string Description);

/// <summary>
/// One page of records. <see cref="Next"/> is null on the last page. <see cref="About"/> is what there is to say of the whole, shown while no record is
/// chosen (the schema's state and plan, whether the scheduler runs). Null on later pages.
/// </summary>
public sealed record RecordList(IReadOnlyList<RecordColumn> Columns, IReadOnlyList<Record> Records, string? Next, RecordDetail? About = null);

public sealed record RecordColumn(string Key, ColumnKind Kind);

/// <summary>A record with a cell for each column. <see cref="Id"/> is null for a row without a detail.</summary>
public sealed record Record(string? Id, IReadOnlyList<Value> Cells);

/// <summary>What a value means, for its colour. The text always says it too.</summary>
public enum Tone { Plain, Quiet, Good, Attention, Bad }

/// <summary>A value to show. <see cref="Number"/> is what to sort by: a number, or a date as UTC ticks. <see cref="Target"/> is what it leads to.</summary>
public sealed record Value(string? Text, double Number = double.NaN, Tone Tone = Tone.Plain, Target? Target = null);

/// <summary>An entry or another record. <see cref="Changeset"/> is the one an entry's change is in.</summary>
public abstract record Target;
public sealed record EntryTarget(EntryRef Entry, string? Locale = null, string? Changeset = null) : Target;
public sealed record RecordTarget(string Listing, string Id) : Target;

/// <summary>A record read whole. <see cref="Json"/> is the host's own answer, indented.</summary>
public sealed record RecordDetail(string Id, string Title, Value? State, IReadOnlyList<Fact> Facts, IReadOnlyList<Section> Sections, string Json)
{
    public IReadOnlyList<DetailAction> Actions { get; init; } = [];

    /// <summary>Whether the facts and sections are in the order to read them also in a review, which otherwise shows changes before the facts.</summary>
    public bool Ordered { get; init; }

    /// <summary>Only the name: an answer may hold a secret that is shown once, and must not end up in a log.</summary>
    public override string ToString() => $"RecordDetail {Title}";
}

public sealed record Fact(string Label, Value Value);

/// <summary>A part of a detail. <see cref="Total"/> is how many rows it has in all, when the host said.</summary>
public abstract record Section(string Key, string Title)
{
    public string? Next { get; init; }
    public int? Total { get; init; }

    /// <summary>What to say in its place when it has no rows, or could not be read.</summary>
    public string? Note { get; init; }

    /// <summary>What the note means: <see cref="Tone.Bad"/> for a section that could not be read, so that it doesn't look like an empty one.</summary>
    public Tone NoteTone { get; init; } = Tone.Quiet;
}

public sealed record RecordsSection(string Key, string Title, IReadOnlyList<RecordColumn> Columns, IReadOnlyList<Record> Records) : Section(Key, Title);

/// <summary>What is changed, entry by entry (a changeset's diff) or type by type (a schema plan).</summary>
public sealed record ChangesSection(string Key, string Title, IReadOnlyList<Change> Changes) : Section(Key, Title);

public sealed record TextSection(string Key, string Title, string Text) : Section(Key, Title);

/// <summary>One changed thing. <see cref="Action"/> is what happens to it (<c>update</c>, <c>create</c>, <c>unpublish</c>).</summary>
public sealed record Change(string Title, Value Action, Target? Target, IReadOnlyList<FieldChange> Fields)
{
    /// <summary>What stands in the way or needs attention: conflicts, warnings, data that would be lost.</summary>
    public IReadOnlyList<Value> Notes { get; init; } = [];
}
