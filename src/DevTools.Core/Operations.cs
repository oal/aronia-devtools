namespace Aronia.DevTools.Core;

// Any operation of a host: how a form is made for it, and how a call that writes is checked, agreed to and run.
// The rules are in docs/plan.md. The UI never sees HTTP, tokens or keys.

/// <summary>What an operation does, as the host declares it. A word this version doesn't know is <see cref="Unknown"/>, and such an operation is blocked.</summary>
public enum Effect { Read, Write, Publish, Destructive, External, Unknown }

/// <summary>Whether an operation writes content to a layer, and so must say which one.</summary>
public enum Layer
{
    /// <summary>It writes no drafts, or decides by itself (a plan names its own changeset).</summary>
    None,

    /// <summary>The input names one with <c>changeset</c>, or the shared draft with <c>"target": "shared"</c>. Without either the host chooses, so the check refuses.</summary>
    Named,

    /// <summary>There is no <c>target</c>: without a <c>changeset</c> it is always the shared draft.</summary>
    SharedUnlessNamed,
}

/// <summary>An operation the host has, those of a site's own modules included. The part of <see cref="Name"/> before the first dot is its group.</summary>
public sealed record Operation(string Name, string Summary, Effect Effect, IReadOnlyList<Input> Inputs)
{
    /// <summary>Whether it can remove something, which an effect such as <see cref="Effect.Publish"/> doesn't tell.</summary>
    public bool Destructive { get; init; }

    public Layer Layer { get; init; }
    public IReadOnlyList<OperationExample> Examples { get; init; } = [];

    /// <summary>Whether it answers with a file and not with JSON, so that it is saved with <see cref="IWorkspace.SaveFileAsync"/>.</summary>
    public bool GivesFile { get; init; }

    /// <summary>Why it can't be run from here, as a sentence (no permission). It is listed all the same. Null when it can.</summary>
    public string? Blocked { get; init; }

    /// <summary>Whether signing in again with admin rights is what it takes. Then <see cref="Blocked"/> says so too.</summary>
    public bool NeedsAdmin { get; init; }
}

/// <param name="Json">A whole input that the host gives as an example, indented.</param>
public sealed record OperationExample(string Summary, string Json);

/// <summary>
/// The control an input gets. <see cref="Text"/>, <see cref="Id"/> and the numbers come from the schema, and so does <see cref="Entry"/>.
/// <see cref="Type"/>, <see cref="Site"/>, <see cref="Locale"/> and <see cref="Changeset"/> are known by the property's name only, so they
/// suggest values and accept others. <see cref="Json"/> is everything without a control of its own. <see cref="File"/> is a file to
/// upload or replace.
/// </summary>
public enum InputKind { Text, Integer, Number, Switch, Time, Choice, Id, Entry, Type, Site, Locale, Changeset, Object, Json, File }

/// <summary>One property of an operation's input. <see cref="Key"/> is its name in the JSON.</summary>
public sealed record Input(string Key, InputKind Kind, bool Required)
{
    public string? Description { get; init; }

    /// <summary>Whether null is a value of its own. Leaving the property out is always possible when it isn't required, and is not the same as null or false.</summary>
    public bool Nullable { get; init; }

    /// <summary>Whether it is a list of values of this kind.</summary>
    public bool Many { get; init; }

    /// <summary>For <see cref="InputKind.Choice"/>: the only values the host takes.</summary>
    public IReadOnlyList<Choice> Choices { get; init; } = [];

    /// <summary>For <see cref="InputKind.Object"/>: its properties.</summary>
    public IReadOnlyList<Input> Fields { get; init; } = [];

    public long? Minimum { get; init; }
    public long? Maximum { get; init; }

    /// <summary>The longest text, or for <see cref="Many"/> the most items. The host checks it too.</summary>
    public int? MaxLength { get; init; }
}

/// <summary>A value to choose. <see cref="Json"/> is how it is written, since a choice may be a number.</summary>
public sealed record Choice(string Text, string Json);

/// <summary>An operation with its whole input as a JSON object. This exact text is what is checked and sent.</summary>
public sealed record OperationCall(string Operation, string Json);

/// <summary>Something wrong in an input. <see cref="Pointer"/> is a JSON Pointer into it (<c>/set/heading</c>), or empty for the whole.</summary>
public sealed record InputError(string Pointer, string Message);

/// <summary>Where a call writes drafts. <see cref="Changeset"/> is null for the shared draft, and for a changeset that the call makes (<see cref="Makes"/>).</summary>
public sealed record Destination(Guid? Changeset, string Title)
{
    /// <summary>Whether the call makes the changeset, which has no id before that.</summary>
    public bool Makes { get; init; }
}

/// <summary>How a person agrees to a call.</summary>
public enum Consent
{
    /// <summary>Enter or a click.</summary>
    Enter,

    /// <summary>A click. No key agrees.</summary>
    Click,

    /// <summary>The environment's name typed, then a click.</summary>
    Name,
}

/// <summary>The one place that decides who is asked how (docs/plan.md, "Who is asked, and how"). Change the rule here and nowhere else.</summary>
public static class Consents
{
    /// <param name="kind">What the host says it is. A kind that isn't known counts as production.</param>
    /// <param name="address">The host's address, which decides whether it is this machine. A name decides nothing.</param>
    /// <param name="deletes">The check showed that this call deletes something, or couldn't show whether it does.</param>
    public static Consent For(string kind, Uri address, Operation operation, bool deletes = false) => kind switch
    {
        "development" or "test" when address.IsLoopback => deletes || operation.Destructive || operation.Effect is Effect.Destructive or Effect.Unknown || Sweeping(operation) ? Consent.Click : Consent.Enter,
        "development" or "test" or "staging" => Consent.Click,
        _ => Consent.Name,
    };

    /// <summary>What changes more than its review can show or name, or signs others out. The host declares these as plain writes.</summary>
    private static bool Sweeping(Operation operation) => SyncPull.Is(operation) || SyncPush.Is(operation) || Adopt.Is(operation);
}

/// <summary>
/// What a dry run showed, for a person to agree to. Only the workspace that made it can run it: the host side keeps the confirm token and the
/// idempotency key to itself, and refuses a review that another workspace or class made. So a review can't be put together by hand.
/// It ends with the first <see cref="Outcome"/> other than <see cref="Outcome.Unknown"/>.
/// </summary>
public abstract class Review
{
    public required EnvironmentRef Environment { get; init; }

    /// <summary>As <see cref="IWorkspace.EnvironmentKind"/>.</summary>
    public required string EnvironmentKind { get; init; }
    public required Operation Operation { get; init; }
    public required OperationCall Call { get; init; }

    /// <summary>What the host answered, with its warnings. Ids of things that would be made are the dry run's own, and the real call gives others.</summary>
    public required RecordDetail Preview { get; init; }
    public required Consent Consent { get; init; }

    /// <summary>When it is too old to run, by this machine's clock.</summary>
    public required DateTimeOffset Until { get; init; }

    /// <summary>Null when it writes no drafts.</summary>
    public Destination? Destination { get; init; }

    /// <summary>What the dry run can't show, as sentences: what a job will do, a plan too large to try.</summary>
    public IReadOnlyList<string> NotShown { get; init; } = [];

    /// <summary>
    /// What a review of <see cref="IProjects.CheckAsync"/> is of, and null for any other. <see cref="Operation"/> is then <c>plans.apply</c> or
    /// <c>system.reset</c>, or for <see cref="ProjectWork.WriteSeed"/> one named <c>export</c> that the host doesn't have. <see cref="Call"/> isn't what is
    /// sent, so it isn't shown.
    /// </summary>
    public ProjectWork? Work { get; init; }

    /// <summary>
    /// The plan's files that the host doesn't have. When there are any, this review is only of sending them: <see cref="IProjects.SendFilesAsync"/> takes it and
    /// gives the review of the plan, and <see cref="IProjects.RunAsync"/> refuses it.
    /// </summary>
    public IReadOnlyList<PlanFile> Sends { get; init; } = [];

    /// <summary>The project's file or folder that is written, when it isn't the host. Shown under "Where it writes".</summary>
    public string? WritesTo { get; init; }

    /// <summary>How many files are written under <see cref="WritesTo"/>.</summary>
    public int Files { get; init; }

    /// <summary>That there is nothing to do, as a sentence ("This plan changes nothing"). Such a review can't be run, only left. Null when there is.</summary>
    public string? NothingToDo { get; init; }

    /// <summary>
    /// Of <see cref="IWorkspace.CheckFieldAsync"/>: the entries that can't be part of it, for reasons that <see cref="Preview"/> gives. While there are any,
    /// <see cref="NothingToDo"/> says so and nothing can be run. Take them out and check again.
    /// </summary>
    public IReadOnlyList<Guid> TakeOut { get; init; } = [];

    /// <summary>Of <see cref="IWorkspace.CheckUploadAsync"/>: the file. <see cref="Call"/> isn't what is sent, so it isn't shown.</summary>
    public FileToSend? Upload { get; init; }

    /// <summary>The file as the host has it already. <see cref="NothingToDo"/> says so then.</summary>
    public HostFile? Known { get; init; }

    /// <summary>Of <see cref="IWorkspace.CheckPushAsync"/>: where it comes from and what it does. <see cref="Call"/> isn't what is sent, so it isn't shown.</summary>
    public PushReview? Push { get; init; }
}

/// <summary>
/// The lines of a text file that would go and come, in the file's order. The lines between them are left out, which the numbers show.
/// <see cref="Section.Note"/> says when there are more than are kept.
/// </summary>
public sealed record LinesSection(string Key, string Title, IReadOnlyList<ChangedLine> Lines) : Section(Key, Title);

/// <param name="Added">Whether the line is new. Otherwise it is removed.</param>
/// <param name="Number">Its number from 1, in the new file when it is added and in the old one when it is removed.</param>
public readonly record struct ChangedLine(bool Added, int Number, string Text);

/// <summary>What became of a call that a person agreed to.</summary>
public abstract record Outcome
{
    private Outcome() { }

    /// <summary>
    /// A reset deleted the content, and the seed wasn't applied after it: it was stopped (<see cref="Done"/>) or refused (<see cref="Refused"/>). The text says
    /// so too. False when it isn't known, which <see cref="Unknown"/> says in words.
    /// </summary>
    public bool SeedNotApplied { get; init; }

    /// <summary>
    /// It was carried out. <see cref="Repeated"/> is true when the host answered an earlier sending of the same call, which leaves out a secret that is
    /// shown once. <see cref="Run"/> is set when the host only accepted it and goes on by itself: <c>runs.get</c> tells how it goes, or <c>jobs.getRun</c>
    /// after <c>jobs.run</c>.
    /// </summary>
    public sealed record Done(RecordDetail Answer, bool Repeated = false, Guid? Run = null) : Outcome
    {
        /// <summary>The file that was uploaded, as the host has it.</summary>
        public HostFile? File { get; init; }
    }

    /// <summary>The host refused, and nothing was changed, unless <see cref="SeedNotApplied"/>.</summary>
    public sealed record Refused(DevToolsException Problem) : Outcome;

    /// <summary>The review no longer holds: it is too old, or what it showed has changed. Nothing was changed. Check again and ask again.</summary>
    public sealed record Stale(string Message) : Outcome;

    /// <summary>It may have been carried out. Running the same review again asks with the same key, so nothing is done twice.</summary>
    public sealed record Unknown(string Message, string? Hint = null) : Outcome;
}

/// <summary>What a person can do with an entry or a record. Only what they may do is offered.</summary>
public abstract record DetailAction(string Label)
{
    /// <summary>Why it can't be done now, as a sentence. It is shown all the same, so that a person learns why. Null when it can.</summary>
    public string? Off { get; init; }
}

/// <summary>Opens the operation's form filled in. What <see cref="Call"/> leaves out is for the person to fill in.</summary>
public sealed record OperationAction(string Label, OperationCall Call) : DetailAction(Label);

/// <summary>Opens a page of the host in the browser, for what needs a passkey (an approval).</summary>
public sealed record PageAction(string Label, Uri Page) : DetailAction(Label);

/// <summary>Asks for the other environment of a push, and then checks it.</summary>
/// <param name="Here">Whether the open environment is written to. Otherwise it is the one that is read, and the other one is opened first.</param>
public sealed record PushAction(string Label, bool Here) : DetailAction(Label)
{
    /// <summary>The two that Sync has, for a host whose database is as it says.</summary>
    /// <param name="takes">Whether this person may push to it.</param>
    public static IEnumerable<PushAction> For(bool restored, bool takes) =>
        [new PushAction(To, false) { Off = RestoredMode.NoPush(restored) }, .. takes ? [new PushAction(From, true) { Off = RestoredMode.NoPush(restored) }] : (PushAction[])[]];

    public const string To = "Push to another environment", From = "Push here from another environment";
}

/// <summary>Entries found by words or an address. <see cref="Next"/> is null on the last page.</summary>
public sealed record FoundEntries(IReadOnlyList<FoundEntry> Entries, string? Next);

/// <param name="Status">As <see cref="ITable.Status"/>.</param>
/// <param name="Snippet">The text around the match, when the words were in the entry's text.</param>
public sealed record FoundEntry(EntryRef Entry, string? Locale, string Status, string? Url, string? Snippet);

public sealed record Site(string Id, string Label);
