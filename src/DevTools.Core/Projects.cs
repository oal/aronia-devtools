namespace Aronia.DevTools.Core;

// The project on this machine: its folder, its own aronia CLI, and the processes that CLI runs.
// The UI never sees a process, an argument list or an environment variable.

/// <summary>Where the CLI that a project uses comes from, in the order they are looked for.</summary>
public enum ToolSource { DotnetTool, NpmPackage, Path }

/// <summary>The CLI that will be run. <see cref="Command"/> is how a person types it. <see cref="Version"/> is null until it is known, since only running one from the path tells.</summary>
public sealed record ProjectTool(ToolSource Source, string Command, string? Version);

/// <summary>What `aronia dev` starts here, as aronia.json says. All of it was written by someone else, and is only shown.</summary>
public sealed record DevSetup(string HostFolder, string? WebFolder, bool Sqlite, Uri Address, Uri? WebAddress);

/// <summary>A folder with an aronia.json, read and never run. <see cref="Folder"/> is its real path, with links resolved.</summary>
public sealed record Project(string Folder, string Name, IReadOnlyList<EnvironmentRef> Environments)
{
    public ProjectTool? Tool { get; init; }

    /// <summary>Why there is no <see cref="Tool"/>, with the command that installs it as the hint. Null when there is one.</summary>
    public DevToolsException? ToolProblem { get; init; }

    public DevSetup? Dev { get; init; }

    /// <summary>Why `aronia dev` can't start here (no host project, no local environment), as a sentence. Null when it can.</summary>
    public string? DevProblem { get; init; }

    /// <summary>The seed plan's real path, or null when the file isn't there.</summary>
    public string? Seed { get; init; }
}

/// <summary>What can be done with the content of a project's own environment, from its files or into them.</summary>
public enum ProjectWork
{
    /// <summary>Apply a plan. The seed is a plan as any other. It can be done in each of the project's environments, and the two others only on this machine.</summary>
    ApplyPlan,

    /// <summary>Delete all content and apply the seed.</summary>
    Reset,

    /// <summary>Write the environment's content into the seed's files. It changes nothing on the host.</summary>
    WriteSeed,
}

/// <summary>A file that a plan names. <see cref="Name"/> is its path from the plan's folder.</summary>
public sealed record PlanFile(string Name, long Size);

/// <summary>Where a real run has come to.</summary>
/// <param name="Doing">What it does now, as a sentence.</param>
/// <param name="IfStopped">What stopping it now would mean, as a sentence.</param>
public sealed record WorkStep(string Doing, string IfStopped);

public interface IProjects
{
    /// <summary>
    /// Reads the project in a folder or in one above it. Starts no process and asks no host.
    /// Throws <see cref="DevToolsException"/> with <see cref="Failure.NotFound"/> when there is no aronia.json.
    /// </summary>
    Task<Project> OpenAsync(string folder, CancellationToken ct);

    /// <summary>The person said that this project's code may run. Until then everything below refuses, and starts no process. The caller remembers it between two starts.</summary>
    void Trust(Project project);

    /// <summary>The project's `aronia dev`, not started. Each call gives a new one.</summary>
    IDevRun Dev(Project project);

    /// <summary>Runs `aronia doctor` for one environment of the project. It signs in there as the CLI does, and changes nothing else.</summary>
    Task<SetupReport> CheckSetupAsync(Project project, EnvironmentRef environment, CancellationToken ct);

    /// <summary>Why this can't be done now, as a sentence. Null when it can. Asks no host and starts nothing.</summary>
    string? WhyNot(Project project, IWorkspace? workspace, ProjectWork work);

    /// <summary>
    /// Tries the work without keeping any of it, except that trying a plan uploads its files. In a development or test environment on this machine they go
    /// at once. Anywhere else nothing is sent without a question: when the host lacks files, the review has <see cref="Review.Sends"/> and is only of them.
    /// There the project's CLI must also be signed in as the same person as the workspace, and is refused otherwise.
    /// A plan with errors throws <see cref="DevToolsException"/> with its <see cref="DevToolsException.Errors"/>, whose pointers are into the plan.
    /// Every review it gives must go to <see cref="Leave"/> in the end.
    /// </summary>
    /// <param name="plan">Only for <see cref="ProjectWork.ApplyPlan"/>: the project's seed, or another plan in the project's folder.</param>
    /// <param name="publish">False applies a plan without publishing it, whatever the plan says. For after <see cref="DevToolsException.NeedsApproval"/>.</param>
    Task<Review> CheckAsync(Project project, IWorkspace workspace, ProjectWork work, string? plan, CancellationToken ct, bool publish = true);

    /// <summary>
    /// Sends the files of a review with <see cref="Review.Sends"/>, tries the plan, and gives the plan's own review, which is agreed to by itself. It can
    /// take half an hour. When it throws, or is cancelled, some of the files may have been sent. The same review can then be tried again, until it is too
    /// old. Both reviews go to <see cref="Leave"/>.
    /// </summary>
    /// <param name="typedName">What the person typed for these files, when the review asks for <see cref="Consent.Name"/>.</param>
    Task<Review> SendFilesAsync(Review review, string? typedName, CancellationToken ct);

    /// <summary>
    /// Does what a review of <see cref="CheckAsync"/> showed. Cancelling stops the waiting, and between two steps it stops the work. The outcome then says
    /// how far it came, so this doesn't throw for it. After <see cref="Outcome.Unknown"/> the same review can be run again, until it is left.
    /// </summary>
    /// <param name="typedName">What the person typed, when the review asks for <see cref="Consent.Name"/>. It must be the environment's name, also when it is run again.</param>
    Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<WorkStep>? progress = null);

    /// <summary>The review was left, or is done with. Its copy of the plan is deleted. A second call does nothing.</summary>
    void Leave(Review review);
}

public enum DevPhase
{
    NotStarted,

    /// <summary>From the start until every part runs: the database, the build, the host, the seed and the front end.</summary>
    Starting,

    /// <summary>`aronia dev` runs all its parts. The host may still be down for a moment while it is built again.</summary>
    Running,

    /// <summary>It was asked to stop, and is cleaning up.</summary>
    Stopping,

    /// <summary>It ended because it was asked to.</summary>
    Stopped,

    /// <summary>It ended by itself, or didn't start. <see cref="DevState.Problem"/> says why.</summary>
    Failed,

    /// <summary>Another `aronia dev` has this project. It is left alone.</summary>
    Elsewhere,
}

/// <param name="HostReady">Whether the host has answered since the start, so that its environment can be opened.</param>
/// <param name="SafeAfterCrash">Whether it stops by itself when this window crashes. False with an older CLI. Null until that is known.</param>
public sealed record DevState(DevPhase Phase, bool HostReady = false, DevToolsException? Problem = null, bool? SafeAfterCrash = null, DateTimeOffset? Since = null);

/// <summary>One `aronia dev`. It can be started again after it has ended, with the same log.</summary>
public interface IDevRun : IAsyncDisposable
{
    DevState State { get; }
    ILog Log { get; }

    /// <summary>The state changed. Raised on any thread.</summary>
    event Action? Changed;

    /// <summary>Starts it and returns once the process runs. What goes wrong, then or later, is a <see cref="State"/> and not an exception.</summary>
    Task StartAsync();

    /// <summary>Asks it to stop, and returns when its cleanup is done. A second call while it is stopping waits for the same end.</summary>
    Task StopAsync();

    /// <summary>Ends it at once, without the rest of its cleanup. Only after <see cref="StopAsync"/>, and only when the person asks.</summary>
    Task AbandonAsync();
}

public enum LogTone { Plain, Warning, Error }

/// <param name="Number">Its place since the start of the log, from 0.</param>
/// <param name="Source">The process it came from (<c>host</c>, <c>web</c>), or null for `aronia dev` itself.</param>
/// <param name="Cut">Whether the line was longer than what is kept of one.</param>
public readonly record struct LogLine(long Number, string? Source, LogTone Tone, string Text, bool Cut);

/// <summary>The latest lines of a log, with a fixed limit on memory. The oldest go first. Reading never waits for the writer.</summary>
public interface ILog
{
    /// <summary>The number of the oldest line that is kept, which is also how many were dropped.</summary>
    long First { get; }

    /// <summary>One more than the number of the latest line.</summary>
    long End { get; }

    /// <summary>Copies lines from <paramref name="from"/> on, and returns how many. Lines that were dropped are skipped, so look at <see cref="LogLine.Number"/>.</summary>
    int Read(long from, Span<LogLine> into);

    /// <summary>The next line, up or down from <paramref name="from"/> and that one included, that has the text and at least the tone. Null when there is none.</summary>
    long? Find(string? text, LogTone atLeast, long from, bool up, CancellationToken ct);

    /// <summary>Lines came or went. Raised on any thread, at most ten times a second.</summary>
    event Action? Changed;
}

public enum FindingTone { Ok, Info, Warning, Error }

/// <param name="Fix">What the CLI says to do: a command or a sentence. It is shown and copied, and never run.</param>
public sealed record Finding(string Check, FindingTone Tone, string Message, string? Fix, string? Environment);

public sealed record SetupReport(IReadOnlyList<Finding> Findings, string? ToolVersion, DateTimeOffset At);
