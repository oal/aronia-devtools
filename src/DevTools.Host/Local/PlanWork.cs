using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aronia.Cli.Plans;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// Applies plans, resets content to the seed and writes content into the seed, each from a review of exactly what is then done (docs/plan.md, "Plans and
/// the seed"). A reset goes through the workspace, as every call of an operation. Plans go through the project's CLI, with a key of the review's own.
/// </summary>
internal sealed partial class PlanWork(CliRunner runner, PlanCopy.Rules rules)
{
    private const string NotReset = "The content was deleted. The seed wasn't applied.";
    private const string FilesChanged = "The plan's files have changed";

    /// <summary>How the name of an agent ends in <see cref="IWorkspace.Actor"/>.</summary>
    private const string Agent = ", an agent";

    /// <summary>A token that no host gives. The host looks the key up first, so an old call is asked about and never carried out for the first time.</summary>
    private const string NoToken = "arc_too-old";

    /// <summary>As for every review (<see cref="Writer"/>).</summary>
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(10);

    /// <summary>The host forgets an idempotency key after 24 hours. Then the same call would be done a second time.</summary>
    private static readonly TimeSpan KeyLifetime = TimeSpan.FromHours(23);

    /// <summary>The clock on the wall, which may be set. Tests give another.</summary>
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>A clock that nobody can set, but that may stand still while the machine sleeps. An age is the longer of the two.</summary>
    public Func<TimeSpan> Elapsed { get; init; } = () => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Tests look in after each file that was moved into the seed.</summary>
    public Action<int>? Moved { get; init; }

    private readonly record struct Moment(DateTimeOffset Now, TimeSpan Elapsed);

    /// <summary>One real call of the CLI, with everything that makes a second sending the same call.</summary>
    private sealed class Sending
    {
        public required string? ConfirmToken { get; init; }

        /// <summary>When what is sent was agreed to: the review, or for a reset's seed the end of the reset.</summary>
        public required Moment Made { get; init; }
        public string Key { get; } = Guid.NewGuid().ToString();

        /// <summary>The CLI while it runs. It goes on when the person stops waiting, and then this is what the next run waits for.</summary>
        public Task<CliAnswer>? Running;
        public Moment? First;
        public bool MayHaveRun;
    }

    /// <summary>A review of the files that trying a plan sends. It can't be run. The copy goes on to the review of the plan.</summary>
    private sealed class Sendable : Review
    {
        public required PlanWork Maker;
        public required Project Project;
        public required IWorkspace Workspace;
        public required PlanCopy Copy;
        public required IReadOnlyList<PlanCopy.Original> Named;
        public required IReadOnlySet<string> Agreed;
        public required bool Publish;
        public required Moment Made;
        public readonly Lock Lock = new();
        public bool Busy, Over, Left;

        /// <summary>The hashes of the files that were sent, or that may have been before it broke off.</summary>
        public readonly HashSet<string> Sent = [];
        public string Nothing => Sent.Count == 0 ? "Nothing was sent." : "Nothing more was sent.";
    }

    /// <summary>The only kind of review that can be run.</summary>
    private sealed class Checked : Review
    {
        /// <summary>Whether the plan is published when it says so.</summary>
        public bool Publish = true;
        public required PlanWork Maker;
        public required Project Project;
        public required IWorkspace Workspace;
        public required PlanCopy Copy;
        public required Moment Made;
        public readonly Lock Lock = new();

        /// <summary>Elsewhere: the files that the plan names, and the hashes of those that a person agreed to send. The CLI sends what the host lacks when it applies, too.</summary>
        public IReadOnlyList<PlanCopy.Original> Named = [];
        public IReadOnlySet<string> Agreed = new HashSet<string>();

        /// <summary>Elsewhere: how the CLI's answers name the person in the window.</summary>
        public string? Who;

        /// <summary>The run that goes on, or the latest one.</summary>
        public Task<Outcome>? Run;
        public bool Left;

        /// <summary>The apply. For a reset it is there once the content is deleted, and for writing the seed never.</summary>
        public Sending? Apply;

        /// <summary>For a reset: the workspace's own review of it, when it was first sent, and what the host answered.</summary>
        public Review? Reset;
        public Moment? ResetSent;
        public RecordDetail? Deleted;
        public IReadOnlyList<PlanCopy.Difference> Differences = [];
    }

    public static string? WhyNot(Project project, IWorkspace? workspace, ProjectWork work)
    {
        if (project.Tool is null)
        {
            return project.ToolProblem?.Message ?? "No aronia CLI was found for this project.";
        }
        if (work != ProjectWork.ApplyPlan && project.Seed is null)
        {
            return "The project has no seed. aronia.json can name the file, and it is seed/plan.yaml when it doesn't.";
        }
        if (workspace is null)
        {
            return "The environment isn't open.";
        }
        if (work == ProjectWork.ApplyPlan)
        {
            return project.Environments.Any(e => e.Url == workspace.Environment.Url) ? null : "The environment that is open isn't one of the project's.";
        }
        if (project.Environments.FirstOrDefault(e => e.Name == "local") is not { } local)
        {
            return "aronia.json has no local environment.";
        }
        if (workspace.Environment.Url != local.Url)
        {
            return "The environment that is open isn't the project's local one.";
        }
        if (!ProjectReader.IsLoopback(workspace.Environment.Url))
        {
            return $"{ProjectReader.Safe(workspace.Environment.Url.Authority)} isn't on this machine.";
        }
        return workspace.EnvironmentKind is "development" or "test"
            ? null
            : $"The host says that it is {ProjectReader.Name(workspace.EnvironmentKind)}. This is only for development and test.";
    }

    /// <summary>
    /// Whether an environment is another than a development or test one on this machine. There a plan's files are asked about before they are sent, and the CLI
    /// must be signed in as the person in the window.
    /// </summary>
    private static bool Elsewhere(IWorkspace workspace) => !ProjectReader.IsLoopback(workspace.Environment.Url) || workspace.EnvironmentKind is not ("development" or "test");

    public async Task<Review> CheckAsync(Project project, IWorkspace workspace, ProjectWork work, string? plan, CancellationToken ct, bool publish = true)
    {
        if (WhyNot(project, workspace, work) is { } why)
        {
            throw Refuse(why);
        }
        if (work != ProjectWork.Reset)
        {
            await SameHostAsync(workspace, ct).ConfigureAwait(false);
        }
        if (!publish && work != ProjectWork.ApplyPlan)
        {
            throw new ArgumentException("Only ApplyPlan can leave out the publishing.", nameof(publish));
        }
        var file = work == ProjectWork.ApplyPlan ? PlanIn(project, plan) : plan is null ? project.Seed! : throw new ArgumentException("Only ApplyPlan takes a plan.", nameof(plan));
        var copy = await PlanCopy.MakeAsync(file, rules, ct).ConfigureAwait(false);
        try
        {
            var review = work switch
            {
                ProjectWork.ApplyPlan when Elsewhere(workspace) => await CheckElsewhereAsync(project, workspace, copy, publish, ct).ConfigureAwait(false),
                ProjectWork.ApplyPlan => await CheckApplyAsync(project, workspace, copy, publish, null, 0, ct).ConfigureAwait(false),
                ProjectWork.Reset => await CheckResetAsync(project, workspace, copy, ct).ConfigureAwait(false),
                ProjectWork.WriteSeed => await CheckWriteAsync(project, workspace, copy, ct).ConfigureAwait(false),
                _ => throw new ArgumentOutOfRangeException(nameof(work)),
            };
            ct.ThrowIfCancellationRequested();
            return review;
        }
        catch
        {
            await Task.Run(copy.Delete, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<Review> SendFilesAsync(Review review, string? typedName, CancellationToken ct)
    {
        if (review is not Sendable mine || !ReferenceEquals(mine.Maker, this))
        {
            throw new ArgumentException("The review isn't one of files that was made here. Nothing was sent.", nameof(review));
        }
        if (WrongName(mine, typedName) is { } wrong)
        {
            throw Refuse($"{wrong} {mine.Nothing}");
        }
        lock (mine.Lock)
        {
            if (mine.Left || mine.Over || mine.Busy)
            {
                throw Refuse(mine.Busy ? "The files are being sent already." : "The review was left, or its files were sent. Check the plan again.");
            }
            mine.Busy = true;
        }
        Checked? made = null;
        var (left, applied) = (false, false);
        try
        {
            made = await SendThenCheckAsync(mine, ct).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (e.MayHaveRun)
        {
            // Another try could apply the plan once more.
            applied = true;
            throw;
        }
        finally
        {
            lock (mine.Lock)
            {
                (mine.Busy, left) = (false, mine.Left);
                mine.Over = applied || (made is not null && !left);
            }
            if (left || applied)
            {
                await Task.Run(mine.Copy.Delete, CancellationToken.None).ConfigureAwait(false);
            }
        }
        return left ? throw Refuse("The review was left while the files were sent. The plan wasn't applied.") : made;
    }

    /// <summary>What is wrong with the name that a person typed for this review, or null.</summary>
    private static string? WrongName(Review review, string? typedName) =>
        review.Consent == Consent.Name && !string.Equals(typedName, review.Environment.Name, StringComparison.Ordinal)
            ? $"Type the environment's name, {OneLine(review.Environment.Name)}, to agree to this." : null;

    public async Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<WorkStep>? progress)
    {
        if (review is Sendable)
        {
            return new Outcome.Refused(Refuse("This review is of the plan's files, and not of the plan. Nothing was done."));
        }
        if (review is not Checked mine || !ReferenceEquals(mine.Maker, this))
        {
            throw new ArgumentException("The review wasn't made here. Nothing was done.", nameof(review));
        }
        if (mine.NothingToDo is { } nothing)
        {
            return new Outcome.Refused(Refuse(nothing));
        }
        Task<Outcome> run;
        lock (mine.Lock)
        {
            if (WrongName(mine, typedName) is { } wrong)
            {
                return mine.Run is null ? new Outcome.Refused(Refuse($"{wrong} Nothing was sent.")) : new Outcome.Unknown($"It may have been carried out. It wasn't sent again. {wrong}");
            }
            if (mine.Run is null || (mine.Run.IsCompleted && mine.Run.Result is Outcome.Unknown))
            {
                if (mine.Left)
                {
                    return mine.Run is null ? new Outcome.Stale("The review was left. Nothing was done.")
                        : new Outcome.Unknown("It may have been carried out. The review was left, so it can't be asked about again.", "Look at the content before you check it again.");
                }
                mine.Run = Task.Run(() => CarryOutAsync(mine, progress, ct), CancellationToken.None);
            }
            run = mine.Run;
        }
        return await run.ConfigureAwait(false);
    }

    public void Leave(Review review)
    {
        if (review is Sendable files && ReferenceEquals(files.Maker, this))
        {
            lock (files.Lock)
            {
                if (files.Left)
                {
                    return;
                }
                files.Left = true;
                if (files.Busy || files.Over)
                {
                    // Who sends deletes the copy when it ends, or the review of the plan has it.
                    return;
                }
            }
            _ = Task.Run(files.Copy.Delete);
            return;
        }
        if (review is not Checked mine || !ReferenceEquals(mine.Maker, this))
        {
            return;
        }
        lock (mine.Lock)
        {
            if (mine.Left)
            {
                return;
            }
            mine.Left = true;
        }
        _ = Task.Run(async () =>
        {
            // Whatever still runs reads the copy, also when nobody waits for it.
            if (mine.Run is { } run)
            {
                await run.ConfigureAwait(false);
            }
            if (mine.Apply?.Running is { } running)
            {
                await running.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
            }
            mine.Copy.Delete();
        });
    }

    // The checks.

    /// <summary>The real path of a plan that may be applied: the project's own seed, or a file in the project's folder.</summary>
    private static string PlanIn(Project project, string? plan)
    {
        ArgumentException.ThrowIfNullOrEmpty(plan);
        if (!Path.IsPathFullyQualified(plan))
        {
            throw Refuse("The plan's path isn't absolute.");
        }
        var real = ProjectReader.RealPath(plan);
        return real == project.Seed || PlanCopy.Inside(real, ProjectReader.RealPath(project.Folder))
            ? real
            : throw Refuse($"The plan {ProjectReader.Safe(plan)} isn't in the project's folder.");
    }

    /// <summary>
    /// Refuses when the host no longer takes the workspace's token. The CLI signs in to whoever answers at the address, and many projects have the same
    /// port. A reset goes through the workspace itself, so it needs no question of its own.
    /// </summary>
    private static async Task SameHostAsync(IWorkspace workspace, CancellationToken ct)
    {
        try
        {
            await workspace.ReadAsync(new OperationCall("system.hasEntries", "{}"), ct).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotSignedIn)
        {
            throw new DevToolsException(Failure.Refused, $"The host at {ProjectReader.Safe(workspace.Environment.Url.Authority)} no longer takes this window's sign-in. It may be another project's now.",
                "Open the environment again.", e);
        }
        catch (DevToolsException e) when (e.Failure is Failure.NotFound or Failure.Refused)
        {
            // An older host without the operation. It took the token.
        }
    }

    /// <summary>
    /// The name that the CLI's answers have when it is signed in at the open environment as the person in the window. Refuses otherwise. It goes by the person's
    /// id, since two can have the same name.
    /// </summary>
    private async Task<string> SamePersonAsync(Project project, IWorkspace workspace, CancellationToken ct)
    {
        using var answer = await runner.WhoAsync(project, workspace.Environment.Url, ct).ConfigureAwait(false);
        var (data, meta) = Answered(project, workspace, null, answer);
        var address = ProjectReader.Safe(workspace.Environment.Url.Authority);
        var (place, actor) = (Part(meta, "environment"), Part(data, "actor"));
        if (JsonValues.String(place, "kind") is null || !Uri.TryCreate(JsonValues.String(place, "name"), UriKind.Absolute, out var asked) || asked != workspace.Environment.Url)
        {
            throw Refuse($"The project's CLI didn't say that it asked the host at {address}, so nothing is sent.");
        }
        if (JsonValues.String(actor, "id") is not { Length: > 0 } id || JsonValues.String(meta, "actor") is not { Length: > 0 } name || workspace.ActorId is not { Length: > 0 } window)
        {
            throw Refuse($"It can't be told whether the project's CLI and this window are signed in to {address} as the same person, so nothing is sent.");
        }
        // An agent has the id of its person, and other rights.
        if (!actor.TryGetProperty("agent", out var said) || said.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Refuse($"It can't be told whether the project's CLI is signed in to {address} as a person or as an agent, so nothing is sent.");
        }
        var (agent, windowAgent) = (said.ValueKind == JsonValueKind.True, workspace.Actor.EndsWith(Agent, StringComparison.Ordinal));
        if (id == window && agent != windowAgent)
        {
            throw new DevToolsException(Failure.Refused, $"The project's CLI is signed in to {address} as {Kind(agent)}, and this window as {Kind(windowAgent)}. A plan is only applied there when both are the same.");
        }
        return id == window ? name : throw new DevToolsException(Failure.Refused,
            $"The project's CLI is signed in to {address} as {OneLine(name)}, and this window as {OneLine(workspace.Actor)}. A plan is only applied there when both are the same person.",
            SignIn(project, workspace));

        static string Kind(bool agent) => agent ? "an agent" : "a person";
        static JsonElement Part(JsonElement from, string name) => from.ValueKind == JsonValueKind.Object && from.TryGetProperty(name, out var part) ? part : default;
    }

    /// <summary>How the CLI signs in to the open environment. A name that a shell could read as something else isn't put into a command.</summary>
    private static string SignIn(Project project, IWorkspace workspace) =>
        project.Environments.FirstOrDefault(e => e.Url == workspace.Environment.Url)?.Name is { } name && SimpleName().IsMatch(name)
            ? $"Sign in as the same person with {project.Tool!.Command} login --env {name}" : "Sign in as the same person with the login command of the project's CLI.";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SimpleName();

    /// <summary>A name from a project or a host inside a sentence. A line break in it could make it read as a sentence of this window's.</summary>
    private static string OneLine(string text) => Joined(ProjectReader.Name(text));

    /// <summary>The same for a file, whose whole path is shown.</summary>
    private static string FileLine(string name) => Joined(ProjectReader.Safe(name));

    private static string Joined(string text) => string.Join(' ', text.Split((char[])['\n', '\r', '\t', '\u2028', '\u2029', '\u0085'], StringSplitOptions.RemoveEmptyEntries));

    private async Task<Review> CheckElsewhereAsync(Project project, IWorkspace workspace, PlanCopy copy, bool publish, CancellationToken ct)
    {
        var made = At();
        var who = await SamePersonAsync(project, workspace, ct).ConfigureAwait(false);
        var named = await copy.KeepNamedAsync(ct).ConfigureAwait(false);
        var missing = await MissingAsync(workspace, named, ct).ConfigureAwait(false);
        if (missing.Count == 0)
        {
            var plan = await CheckApplyAsync(project, workspace, copy, publish, who, 0, ct).ConfigureAwait(false);
            plan.Named = named;
            return plan;
        }
        var operation = new Operation(HostFiles.Upload, "Sends the plan's files that the host doesn't have.", Effect.Write, []);
        var bytes = missing.Sum(f => f.Size);
        return new Sendable
        {
            Maker = this,
            Project = project,
            Workspace = workspace,
            Copy = copy,
            Named = named,
            Agreed = missing.Select(f => f.Hash).ToHashSet(StringComparer.Ordinal),
            Publish = publish,
            Made = made,
            Work = ProjectWork.ApplyPlan,
            Environment = workspace.Environment,
            EnvironmentKind = workspace.EnvironmentKind,
            Operation = operation,
            Call = new OperationCall(operation.Name, "{}"),
            Sends = [.. missing.Select(f => new PlanFile(FileLine(f.Name), f.Size))],
            Preview = new RecordDetail("", operation.Name, null, [new("files", new(missing.Count.ToString(CultureInfo.InvariantCulture), missing.Count)), new("bytes", new(bytes.ToString(CultureInfo.InvariantCulture), bytes))],
            [
                new RecordsSection("files", "Files", [new("file", ColumnKind.Text), new("bytes", ColumnKind.Number)],
                    [.. missing.Select(f => new Record(null, [new Value(FileLine(f.Name)), new Value(f.Size.ToString(CultureInfo.InvariantCulture), f.Size)]))]) { Total = missing.Count },
            ], "{}"),
            Consent = Consents.For(workspace.EnvironmentKind, workspace.Environment.Url, operation),
            Until = made.Now + ReviewLifetime,
            NotShown = ["The plan can't be tried before the host has these files. The plan has a review of its own after that.", "If you don't go on, the host removes them after a day."],
        };
    }

    /// <summary>The files that the host doesn't have, in the order they were given.</summary>
    private static async Task<IReadOnlyList<PlanCopy.Original>> MissingAsync(IWorkspace workspace, IReadOnlyList<PlanCopy.Original> named, CancellationToken ct)
    {
        var there = new bool[named.Count];
        await Parallel.ForAsync(0, named.Count, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (i, stop) =>
            there[i] = await workspace.FindFileAsync(named[i].Hash.ToLowerInvariant(), stop).ConfigureAwait(false) is not null).ConfigureAwait(false);
        return [.. named.Where((_, i) => !there[i])];
    }

    private async Task<Checked> SendThenCheckAsync(Sendable review, CancellationToken ct)
    {
        var (project, workspace, copy) = (review.Project, review.Workspace, review.Copy);
        if (await Task.Run(() => copy.Changed(ct), CancellationToken.None).ConfigureAwait(false) is { } changed)
        {
            throw Refuse($"{FilesChanged}: {FileLine(changed)}. {review.Nothing} Check again.");
        }
        if (Age(review.Made) >= ReviewLifetime || Now() >= review.Until)
        {
            throw Refuse($"The review is too old. {review.Nothing} Check again.");
        }
        await WholeAsync(copy, ct).ConfigureAwait(false);
        await SameHostAsync(workspace, ct).ConfigureAwait(false);
        var who = await SamePersonAsync(project, workspace, ct).ConfigureAwait(false);
        var missing = await AgreedAsync(workspace, review.Named, review.Agreed, ct).ConfigureAwait(false);
        // Also those of an earlier try that broke off, which the host may have by now.
        review.Sent.UnionWith(missing.Select(f => f.Hash));
        var plan = await CheckApplyAsync(project, workspace, copy, review.Publish, who, review.Sent.Count, ct).ConfigureAwait(false);
        (plan.Named, plan.Agreed) = (review.Named, review.Agreed);
        return plan;
    }

    /// <summary>Refuses when the private copy isn't what was reviewed. The CLI reads it again for each call, and the host compares a plan only when it gave a token.</summary>
    private static async Task WholeAsync(PlanCopy copy, CancellationToken ct)
    {
        if (!await Task.Run(() => copy.IsWhole(ct), CancellationToken.None).ConfigureAwait(false))
        {
            throw Refuse("The private copy of the plan that was reviewed has changed or is gone. Check again.");
        }
    }

    /// <summary>
    /// The files that the host lacks now. The CLI sends whatever that is when it runs, and a person has only agreed to those that were listed, so any other
    /// is refused.
    /// </summary>
    private static async Task<IReadOnlyList<PlanCopy.Original>> AgreedAsync(IWorkspace workspace, IReadOnlyList<PlanCopy.Original> named, IReadOnlySet<string> agreed, CancellationToken ct)
    {
        var missing = await MissingAsync(workspace, named, ct).ConfigureAwait(false);
        return missing.FirstOrDefault(f => !agreed.Contains(f.Hash)) is { } other
            ? throw Refuse($"The host no longer has {FileLine(other.Name)}, and nobody has agreed to send it. Check again.") : missing;
    }

    /// <param name="who">As the CLI's answers name the person in the window. Null on this machine, where another person is only said.</param>
    /// <param name="sends">How many files the CLI sends first, of those that were agreed to.</param>
    private async Task<Checked> CheckApplyAsync(Project project, IWorkspace workspace, PlanCopy copy, bool publish, string? who, int sends, CancellationToken ct)
    {
        var made = At();
        JsonElement data = default, meta = default;
        var tried = false;
        using (var answer = await runner.TryPlanAsync(project, workspace.Environment.Url, copy.Plan, ct, publish, sends > 0).ConfigureAwait(false))
        {
            // A person's plan that is too large is refused, and an agent's that publishes gets an answer that says it wasn't tried.
            if (Said.Of(answer, copy) is not { Ok: false, Reason: "notSupported" })
            {
                (data, meta) = Answered(project, workspace, copy, answer, who);
                tried = !Items(data, "warnings").Any(w => JsonValues.String(w, "code") == "notDryRun");
            }
        }
        if (sends > 0)
        {
            // The files may have taken longer than a review lives, and the plan was tried after them.
            made = At();
        }
        if (tried && !JsonValues.Bool(data, "dryRun"))
        {
            // The CLI only asks for a dry run, and doesn't look whether it got one.
            throw new DevToolsException(Failure.Unexpected, "The host didn't say that this was a dry run, so the plan may have been applied.", "Look at the content before you try again.") { MayHaveRun = true };
        }
        // It goes with the real call, also when the plan was too large to try.
        var token = JsonValues.String(meta, "confirmToken") is { Length: > 0 } given ? given : null;
        var sentences = new List<string>();
        RecordDetail preview;
        var (deletes, nothing) = (true, false);
        if (tried)
        {
            var outcomes = Items(data, "steps").Select(s => JsonValues.String(s, "outcome")).ToList();
            // An outcome that this version doesn't know may be a deletion too.
            if (!publish && JsonValues.Bool(data, "published"))
            {
                throw Refuse("The project's CLI or the host would publish the plan, although it was told not to. The plan wasn't applied.");
            }
            deletes = outcomes.Exists(o => o is not ("created" or "updated" or "unchanged" or "moved"));
            nothing = outcomes.TrueForAll(o => o == "unchanged") && !Has(data, "changeset") && !JsonValues.Bool(data, "published") && !Has(data, "run");
            preview = Applied(data);
            preview = preview with { Sections = [.. CliWarnings(meta), .. preview.Sections] };
        }
        else
        {
            (var form, meta) = await FormAsync(project, workspace, copy, "The plan has {0}.", ct, publish: publish, who: who).ConfigureAwait(false);
            preview = CheckedPlan(form);
            sentences.Add("The plan is too large to try. Its form was checked, and not what it does to the content.");
        }
        if (!publish)
        {
            sentences.Add("Nothing is published, whatever the plan says. Its changeset stays open.");
        }
        if (sends > 0)
        {
            sentences.Add($"{Files(sends)} {(sends == 1 ? "was" : "were")} sent to try the plan. The host removes files that nothing uses after a day.");
        }
        // The CLI uploads them before it asks, so also when the plan was too large to try.
        else if (who is null && NamesFiles(await File.ReadAllTextAsync(copy.Plan, ct).ConfigureAwait(false)))
        {
            sentences.Add("The plan names files. Those that the host didn't have were uploaded for this check, and stay there.");
        }
        if (who is null)
        {
            SignedInAs(workspace, meta, sentences);
        }
        var operation = new Operation("plans.apply", "Applies a plan to the content.", Effect.Write, []) { Destructive = deletes };
        return new Checked
        {
            Maker = this,
            Project = project,
            Workspace = workspace,
            Copy = copy,
            Made = made,
            Publish = publish,
            Who = who,
            Apply = new Sending { ConfirmToken = token, Made = made },
            Work = ProjectWork.ApplyPlan,
            Environment = workspace.Environment,
            EnvironmentKind = workspace.EnvironmentKind,
            Operation = operation,
            Call = new OperationCall(operation.Name, "{}"),
            Preview = preview,
            Consent = Consents.For(workspace.EnvironmentKind, workspace.Environment.Url, operation, deletes),
            Until = made.Now + ReviewLifetime,
            NotShown = sentences,
            NothingToDo = nothing ? "This plan changes nothing" : null,
        };
    }

    private async Task<Checked> CheckResetAsync(Project project, IWorkspace workspace, PlanCopy copy, CancellationToken ct)
    {
        var made = At();
        if (runner.Agent && Publishes(await File.ReadAllTextAsync(copy.Plan, ct).ConfigureAwait(false), copy.Plan))
        {
            throw new DevToolsException(Failure.Refused, "The seed publishes, and an agent's publishing needs the confirm token of a dry run. The seed can't be tried before the content is gone, so it would be refused after the reset.",
                "Reset as a person.");
        }
        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var (seed, meta) = await FormAsync(project, workspace, copy, "The seed has {0}, so the content can't be reset to it.", ct, gone).ConfigureAwait(false);
        if (Math.Max(Count(seed, "unresolvedKeyCount") ?? 0, Items(seed, "unresolvedKeys").Count()) is > 0 and var unresolved)
        {
            var errors = Items(seed, "unresolvedKeys").Select(k => new InputError(JsonValues.String(k, "path") ?? "", ProjectReader.Safe($"No step makes '{JsonValues.String(k, "key")}'."))).ToList();
            throw new DevToolsException(Failure.Refused, "The seed names entries that it doesn't make itself. The reset deletes them, and then the seed would be refused.",
                unresolved > errors.Count ? $"Only the first {errors.Count} of {unresolved.ToString("N0", CultureInfo.InvariantCulture)} are listed." : null)
            {
                Errors = errors,
            };
        }
        if (OtherPerson(workspace, meta) is { } other)
        {
            // The window would delete, and the CLI apply the seed with rights that nobody has looked at.
            throw new DevToolsException(Failure.Refused, $"{other} The content would be deleted as one and the seed applied as the other.", "Sign in again here, or with the CLI, so that both are the same.");
        }
        var reset = await workspace.CheckAsync(new OperationCall("system.reset", "{}"), ct).ConfigureAwait(false);
        List<string> sentences = [.. reset.NotShown, "The seed can't be tried before the content is gone. Its form was checked."];
        if (gone.Count > 0)
        {
            sentences.Add($"{gone.Count.ToString("N0", CultureInfo.InvariantCulture)} of the entries that the seed makes {(gone.Count == 1 ? "is" : "are")} deleted now. The host doesn't check such a step before the reset.");
        }
        var form = CheckedPlan(seed);
        var until = made.Now + ReviewLifetime;
        return new Checked
        {
            Maker = this,
            Project = project,
            Workspace = workspace,
            Copy = copy,
            Made = made,
            Reset = reset,
            Work = ProjectWork.Reset,
            Environment = workspace.Environment,
            EnvironmentKind = workspace.EnvironmentKind,
            Operation = reset.Operation,
            Call = reset.Call,
            Preview = reset.Preview with
            {
                Sections = [.. reset.Preview.Sections, .. form.Sections.Where(s => s.Key != "problems").Select(s => s with { Key = "seed." + s.Key, Title = "The seed: " + s.Title })],
                Json = Together(("reset", reset.Preview.Json), ("seed", form.Json)),
            },
            Consent = reset.Consent,
            Until = reset.Until < until ? reset.Until : until,
            NotShown = sentences,
        };
    }

    private async Task<Checked> CheckWriteAsync(Project project, IWorkspace workspace, PlanCopy copy, CancellationToken ct)
    {
        var made = At();
        JsonElement data, meta;
        using (var answer = await runner.ExportIntoAsync(project, workspace.Environment.Url, copy.Plan, ct).ConfigureAwait(false))
        {
            (data, meta) = Answered(project, workspace, copy, answer);
        }
        var (differences, sections) = await Task.Run(() =>
        {
            try
            {
                var found = copy.Differences(ct);
                return (found, SeedChanges.Draw(copy, found, ct));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new DevToolsException(Failure.Unexpected, $"What the CLI wrote couldn't be read: {ProjectReader.Safe(copy.Named(e.Message))}", inner: e);
            }
        }, CancellationToken.None).ConfigureAwait(false);
        var told = Answers.Read("", Write(json =>
        {
            foreach (var (name, from) in new[] { ("warnings", meta), ("added", data), ("removed", data) })
            {
                json.WritePropertyName(name);
                json.WriteStartArray();
                foreach (var item in Items(from, name))
                {
                    item.WriteTo(json);
                }
                json.WriteEndArray();
            }
        })).Sections;
        List<string> sentences = ["These files are overwritten. What isn't in git or in another copy can't be brought back.",
            "Drafts are written too, also those of entries that were never published. What is only in a changeset isn't."];
        if (differences.Count > 0 && await WrittenAsync(project, workspace, copy, ct).ConfigureAwait(false) is { } wrong)
        {
            sentences.Add(wrong);
        }
        SignedInAs(workspace, meta, sentences);
        var operation = new Operation("export", "Writes the content of this environment into the seed's files.", Effect.Write, []);
        return new Checked
        {
            Maker = this,
            Project = project,
            Workspace = workspace,
            Copy = copy,
            Made = made,
            Differences = differences,
            Work = ProjectWork.WriteSeed,
            Environment = workspace.Environment,
            EnvironmentKind = workspace.EnvironmentKind,
            Operation = operation,
            Call = new OperationCall(operation.Name, "{}"),
            Preview = new RecordDetail("", operation.Name, null, [],
            [
                .. told.Select(s => s.Key switch
                {
                    "added" => s with { Title = "Added to the plan" },
                    "removed" => s with { Title = "Removed from the plan" },
                    _ => s,
                }),
                .. sections,
            ], JsonValues.Pretty(data)),
            // Files that aren't kept anywhere else may be lost.
            Consent = Consents.For(workspace.EnvironmentKind, workspace.Environment.Url, operation, deletes: true),
            Until = made.Now + ReviewLifetime,
            NotShown = sentences,
            WritesTo = ProjectReader.Safe(copy.Home),
            Files = differences.Count,
            NothingToDo = differences.Count > 0 ? null : Items(meta, "warnings").Any() ? "Nothing would be written. The warnings say what was left as it is" : "The seed already says this",
        };
    }

    /// <summary>
    /// Why the seed couldn't be applied once it is written, or null: it may still name an entry that was deleted in the host. That doesn't stop the writing,
    /// since the file is then the place to correct it.
    /// </summary>
    private async Task<string?> WrittenAsync(Project project, IWorkspace workspace, PlanCopy copy, CancellationToken ct)
    {
        try
        {
            var (data, _) = await FormAsync(project, workspace, copy, "{0}", ct).ConfigureAwait(false);
            return Items(data, "unresolvedKeys").FirstOrDefault() is { ValueKind: JsonValueKind.Object } key
                ? $"The written seed names an entry that it doesn't make, '{ProjectReader.Safe(JsonValues.String(key, "key") ?? "")}', so it can't be applied to an empty database."
                : null;
        }
        catch (DevToolsException e) when (e.Errors is [var first, ..])
        {
            return $"The written seed can't be applied as it is. It has {e.Message}. The first is at {first.Pointer}: {first.Message}";
        }
        catch (DevToolsException e)
        {
            return $"Whether the written seed can be applied couldn't be checked: {e.Message}";
        }
    }

    /// <summary>What <c>apply --check</c> says of a plan without errors. One with errors throws them.</summary>
    /// <param name="message">What to say of errors, with their number in it.</param>
    /// <param name="gone">Given for a reset. Gets the entries that the plan makes and that are deleted now, when nothing else is wrong.</param>
    private async Task<(JsonElement Data, JsonElement Meta)> FormAsync(Project project, IWorkspace workspace, PlanCopy copy, string message, CancellationToken ct, HashSet<string>? gone = null, bool publish = true, string? who = null)
    {
        using var answer = await runner.CheckPlanAsync(project, workspace.Environment.Url, copy.Plan, ct, publish).ConfigureAwait(false);
        var (data, meta) = Answered(project, workspace, copy, answer, who);
        if (JsonValues.Bool(data, "valid") || (gone is not null && OnlyDeleted(data, gone)))
        {
            return (data, meta);
        }
        var errors = Items(data, "problems").Select(p => new InputError(JsonValues.String(p, "path") ?? "", ProjectReader.Safe(JsonValues.String(p, "message") ?? "This isn't right."))).ToList();
        var count = Math.Max(Count(data, "problemCount") ?? 0, errors.Count);
        throw new DevToolsException(Failure.Refused, string.Format(CultureInfo.InvariantCulture, message, count == 0 ? "errors" : count == 1 ? "an error" : $"{count.ToString("N0", CultureInfo.InvariantCulture)} errors"),
            count > errors.Count ? $"Only the first {errors.Count} are listed." : null)
        {
            Errors = errors,
        };
    }

    /// <summary>
    /// Whether all that is wrong with a plan is that entries it makes are deleted now. The host checks it against the content that is there, and a reset
    /// takes that away. It only counts when every error is listed and says so of an entry with a create step.
    /// </summary>
    private static bool OnlyDeleted(JsonElement data, HashSet<string> gone)
    {
        var problems = Items(data, "problems").ToList();
        if (problems.Count == 0 || Count(data, "problemCount") != problems.Count)
        {
            return false;
        }
        var others = new List<string>();
        foreach (var problem in problems)
        {
            var (path, message) = (JsonValues.String(problem, "path") ?? "", JsonValues.String(problem, "message") ?? "");
            var ids = EntryId().Matches(message);
            if (ids.Count != 1)
            {
                return false;
            }
            if (path.EndsWith("/create", StringComparison.Ordinal) && JsonValues.String(problem, "code") == "not_found" && JsonValues.String(problem, "reason") == "entry")
            {
                gone.Add(ids[0].Value);
            }
            else if (JsonValues.String(problem, "code") == "validation" && message.EndsWith(", which is deleted", StringComparison.Ordinal))
            {
                others.Add(ids[0].Value);
            }
            else
            {
                return false;
            }
        }
        return others.TrueForAll(gone.Contains);
    }

    [GeneratedRegex("[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EntryId();

    /// <summary>The data and meta of an answer that is one. Throws what the CLI said otherwise, and when it talked to another host than the one that is open.</summary>
    /// <param name="who">When the answer must be to a certain person, as the CLI names that one.</param>
    private static (JsonElement Data, JsonElement Meta) Answered(Project project, IWorkspace workspace, PlanCopy? copy, CliAnswer answer, string? who = null)
    {
        if (Said.Of(answer, copy) is not { } said)
        {
            throw NoAnswer(answer, copy);
        }
        if (OtherKind(workspace, said) is { } other)
        {
            throw Refuse(other);
        }
        if (!said.Ok)
        {
            throw Told(said.Problem(project), project, workspace);
        }
        return who is null || JsonValues.String(said.Meta, "actor") == who ? (said.Data, said.Meta)
            : throw new DevToolsException(Failure.Refused, "The project's CLI was signed in as someone else while it ran. The plan wasn't applied.", SignIn(project, workspace));
    }

    /// <summary>Elsewhere it is the CLI that isn't signed in, and not the window, which was asked just before.</summary>
    private static DevToolsException Told(DevToolsException problem, Project project, IWorkspace workspace) => problem.Failure == Failure.NotSignedIn && Elsewhere(workspace)
        ? new DevToolsException(Failure.Refused, $"The project's CLI isn't signed in to {ProjectReader.Safe(workspace.Environment.Url.Authority)}. {problem.Message}", SignIn(project, workspace), problem)
        : problem;

    /// <summary>Says so when the CLI isn't signed in as the window is. What it may do, and what it sees, is then another's.</summary>
    private static void SignedInAs(IWorkspace workspace, JsonElement meta, List<string> sentences)
    {
        if (OtherPerson(workspace, meta) is { } other)
        {
            sentences.Add($"{other} The CLI's rights count for the plan.");
        }
    }

    private static string? OtherPerson(IWorkspace workspace, JsonElement meta)
    {
        var window = workspace.Actor.EndsWith(Agent, StringComparison.Ordinal) ? workspace.Actor[..^Agent.Length] : workspace.Actor;
        return JsonValues.String(meta, "actor") is { Length: > 0 } cli && cli != window
            ? $"The project's CLI is signed in as {ProjectReader.Safe(cli)}, and this window as {ProjectReader.Safe(window)}."
            : null;
    }

    /// <summary>Why an answer isn't from the host that is open, or null. A command that failed before it asked the host says no kind.</summary>
    private static string? OtherKind(IWorkspace workspace, Said said) => said.Kind is { } kind && kind != workspace.EnvironmentKind
        ? $"Another host answers at {ProjectReader.Safe(workspace.Environment.Url.Authority)} now: it says that it is {OneLine(kind)}, and the one that is open is {ProjectReader.Name(workspace.EnvironmentKind)}. Open the environment again."
        : null;

    private static DevToolsException NoAnswer(CliAnswer answer, PlanCopy? copy)
    {
        var error = answer.Error.Trim();
        error = copy?.Named(error) ?? error;
        return error.Contains("dotnet tool restore", StringComparison.Ordinal)
            ? new DevToolsException(Failure.Unexpected, "The project's tools aren't installed yet.", "dotnet tool restore")
            : new DevToolsException(Failure.Unexpected, error.Length > 0 ? ProjectReader.Safe(error) : $"The project's CLI ended with exit code {answer.ExitCode} and gave no answer.");
    }

    // The runs. None of them throws: what goes wrong is an outcome.

    private async Task<Outcome> CarryOutAsync(Checked review, IProgress<WorkStep>? progress, CancellationToken ct)
    {
        // What was sent before is asked about first, whatever has happened to the files.
        var asked = review.ResetSent is not null || review.Apply?.First is not null;
        try
        {
            if (!asked)
            {
                if (ct.IsCancellationRequested)
                {
                    return Stopped();
                }
                Tell(progress, "Looking whether the plan's files have changed.", "Nothing is changed.");
                if (review.Copy.Changed(ct) is { } changed)
                {
                    return Stale(changed);
                }
                if (Age(review.Made) >= ReviewLifetime || Now() >= review.Until)
                {
                    return new Outcome.Stale("The review is too old. Nothing was changed.");
                }
            }
            if (!asked && review.Work == ProjectWork.ApplyPlan)
            {
                await SameHostAsync(review.Workspace, ct).ConfigureAwait(false);
            }
            return review.Work switch
            {
                ProjectWork.WriteSeed => WriteSeed(review, progress, ct),
                ProjectWork.Reset => await ResetAsync(review, progress, ct).ConfigureAwait(false),
                _ => await ApplyAsync(review, progress, ct).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) when (!asked && review.ResetSent is null && review.Apply?.First is null)
        {
            return Stopped();
        }
        catch (Exception e)
        {
            return review.ResetSent is null && review.Apply?.First is null
                ? new Outcome.Refused(e as DevToolsException ?? new DevToolsException(Failure.Unexpected, ProjectReader.Safe(review.Copy.Named(e.Message)), inner: e))
                : new Outcome.Unknown($"It may have been carried out. {(e is OperationCanceledException ? "The waiting was stopped." : ProjectReader.Safe(review.Copy.Named(e.Message)))}");
        }

        static Outcome Stopped() => new Outcome.Refused(Refuse("Stopped. Nothing was changed."));
    }

    private static Outcome.Stale Stale(string file) => new($"{FilesChanged}: {FileLine(file)}. Nothing was changed. Check again.");

    private Task<Outcome> ApplyAsync(Checked review, IProgress<WorkStep>? progress, CancellationToken ct)
    {
        Tell(progress, "The plan is being applied.", "Stopping only stops the waiting. The plan may be applied all the same.");
        return SendAsync(review, review.Apply!, ct);
    }

    private async Task<Outcome> ResetAsync(Checked review, IProgress<WorkStep>? progress, CancellationToken ct)
    {
        if (review.Deleted is null)
        {
            Tell(progress, "The content is being deleted.", "Stopping only stops the waiting. The content may be deleted all the same, and the seed isn't applied.");
            var again = review.ResetSent is not null;
            review.ResetSent ??= At();
            Outcome outcome;
            try
            {
                outcome = await review.Workspace.RunAsync(review.Reset!, null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!again)
            {
                // It only throws when nothing was sent.
                review.ResetSent = null;
                throw;
            }
            if (outcome is Outcome.Unknown lost)
            {
                return lost with { Message = $"The content may have been deleted, and the seed isn't applied yet. {lost.Message}" };
            }
            if (outcome is not Outcome.Done done)
            {
                return outcome;
            }
            review.Deleted = done.Answer;
            if (Age(review.ResetSent.Value) >= ReviewLifetime)
            {
                // The content may have been written anew since then, and nobody remembers what they agreed to.
                return Deleted(review, "The host's answer came more than ten minutes after it was asked.");
            }
        }
        if (review.Apply is null)
        {
            if (ct.IsCancellationRequested)
            {
                return Deleted(review, null);
            }
            review.Apply = new Sending { ConfirmToken = null, Made = At() };
        }
        Tell(progress, "The seed is being applied.", "The content is deleted. Stopping only stops the waiting, and the seed may be applied all the same.");
        Outcome applied;
        try
        {
            applied = await SendAsync(review, review.Apply, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (review.Apply.First is null)
        {
            return Deleted(review, null);
        }
        return applied switch
        {
            Outcome.Done done => done with { Answer = done.Answer with { Facts = [.. DeletedFacts(review), .. done.Answer.Facts] } },
            Outcome.Refused { Problem: var p } => Half(p),
            Outcome.Stale { Message: var message } => Half(Refuse(message)),
            Outcome.Unknown lost => lost with { Message = $"The content was deleted. The seed may not have been applied. {lost.Message}" },
            var other => other,
        };

        static Outcome.Refused Half(DevToolsException p) =>
            new(new DevToolsException(p.Failure, $"{NotReset} {p.Message}", p.Hint, p.InnerException) { Errors = p.Errors, NeedsAdmin = p.NeedsAdmin, NeedsApproval = p.NeedsApproval }) { SeedNotApplied = true };
    }

    /// <summary>The outcome when the content is gone and the seed wasn't sent.</summary>
    private static Outcome.Done Deleted(Checked review, string? why) =>
        new(review.Deleted! with { State = new Value(why is null ? NotReset : $"{NotReset} {why}", Tone: Tone.Bad) }) { SeedNotApplied = true };

    private static IEnumerable<Fact> DeletedFacts(Checked review) =>
        review.Deleted!.Facts.Where(f => f.Label.Equals("entries", StringComparison.OrdinalIgnoreCase)).Take(1).Select(f => f with { Label = "Entries deleted" });

    /// <summary>
    /// The real call of the CLI. One that nobody waits for any more is waited for again and not started twice. After an answer that was lost, the same call goes
    /// again with its key.
    /// </summary>
    private async Task<Outcome> SendAsync(Checked review, Sending sending, CancellationToken ct)
    {
        if (sending.Running is null)
        {
            if (ct.IsCancellationRequested && sending.MayHaveRun)
            {
                return Lost(sending, "The waiting was stopped.");
            }
            ct.ThrowIfCancellationRequested();
            if (sending.First is { } first && Age(first) >= KeyLifetime)
            {
                return new Outcome.Unknown("It may have been carried out. It wasn't sent again, because the host no longer remembers the first sending and could do it twice.",
                    "Look at the content before you check it again.");
            }
            if (review.Work == ProjectWork.ApplyPlan && Elsewhere(review.Workspace))
            {
                try
                {
                    // Also before it is sent again: the host knows the key only from the person who sent it.
                    await SamePersonAsync(review.Project, review.Workspace, ct).ConfigureAwait(false);
                    await AgreedAsync(review.Workspace, review.Named, review.Agreed, ct).ConfigureAwait(false);
                    await WholeAsync(review.Copy, ct).ConfigureAwait(false);
                }
                catch (DevToolsException e)
                {
                    return sending.MayHaveRun ? Lost(sending, $"It wasn't sent again. {e.Message}", e.Hint) : new Outcome.Refused(e);
                }
            }
            sending.First ??= At();
            sending.Running = runner.ApplyPlanAsync(review.Project, review.Environment.Url, review.Copy.Plan, sending.Key,
                sending.ConfirmToken ?? (Age(sending.Made) >= ReviewLifetime ? NoToken : null), review.Publish);
        }
        CliAnswer answer;
        try
        {
            answer = await sending.Running.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The call goes on, and its answer still counts. So nothing is lost yet.
            return new Outcome.Unknown("It may have been carried out. The waiting was stopped, and not the call.", "Ask again to wait for its answer.");
        }
        catch (DevToolsException e)
        {
            // The CLI didn't start.
            sending.Running = null;
            return sending.MayHaveRun ? Lost(sending, e.Message, e.Hint) : new Outcome.Refused(e);
        }
        catch (Exception e)
        {
            sending.Running = null;
            return Lost(sending, ProjectReader.Safe(e.Message));
        }
        sending.Running = null;
        using (answer)
        {
            return Read(review, sending, answer);
        }
    }

    private static Outcome Read(Checked review, Sending sending, CliAnswer answer)
    {
        if (Said.Of(answer, review.Copy) is not { } said)
        {
            var problem = NoAnswer(answer, review.Copy);
            return Lost(sending, problem.Message, problem.Hint);
        }
        var refused = !said.Ok && said.NothingDone;
        if (!refused && OtherKind(review.Workspace, said) is { } other)
        {
            return Lost(sending, other, "Look at the content of the host that answers there now.");
        }
        if (said.Ok)
        {
            var applied = Applied(said.Data);
            // The person was asked for just before, and it can't be undone now. So it is said.
            if (review.Who is { } who && JsonValues.String(said.Meta, "actor") is var actor && actor != who)
            {
                applied = applied with { State = new Value($"The plan was applied as {(actor is { Length: > 0 } ? OneLine(actor) : "someone that the CLI didn't name")}, and not as {OneLine(who)}.", Tone: Tone.Bad) };
            }
            else if (!review.Publish && JsonValues.Bool(said.Data, "published"))
            {
                applied = applied with { State = new Value("The plan was published all the same.", Tone: Tone.Bad) };
            }
            return new Outcome.Done(applied, Run: said.Data.ValueKind == JsonValueKind.Object && said.Data.TryGetProperty("run", out var run) ? JsonValues.GuidOf(run, "id") : null);
        }
        var why = Told(said.Problem(review.Project), review.Project, review.Workspace);
        if (!refused)
        {
            return Lost(sending, why.Message, why.Hint);
        }
        if (sending.MayHaveRun)
        {
            // The host looks the key up before it compares the token or tries the plan, but only after it looked at the person's rights.
            return said.Reason == "badConfirmToken" ? Lost(sending, "The host has no result of it so far.", "Ask again in a while, or look at the content before you check it again.")
                : said.Code is "conflict" or "validation" ? new Outcome.Refused(why)
                : Lost(sending, why.Message, why.Hint);
        }
        return said.Code == "needs_confirmation" || said.Reason is "approvalStale" or "badConfirmToken" ? new Outcome.Stale(why.Message) : new Outcome.Refused(why);
    }

    private static Outcome.Unknown Lost(Sending sending, string why, string? hint = null)
    {
        sending.MayHaveRun = true;
        return new Outcome.Unknown($"It may have been carried out. {why}", hint ?? "Ask again: the call is sent with the same key, so that it isn't done twice.");
    }

    /// <summary>Writes the copy's files into the seed's folder, all or none. What stands there must be what the review compared with, until each file is moved.</summary>
    private Outcome WriteSeed(Checked review, IProgress<WorkStep>? progress, CancellationToken ct)
    {
        var (copy, files) = (review.Copy, review.Differences);
        Tell(progress, $"{Files(files.Count)} {(files.Count == 1 ? "is" : "are")} being written.", "No file is changed.");
        var (moving, moved) = (false, 0);
        string? changed = null;
        using var batch = new FileBatch();
        try
        {
            var places = files.Select(f => copy.PlaceOf(f.Name)).ToList();
            if (places.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Count() < places.Count)
            {
                return new Outcome.Refused(Refuse("Two of the files are the same one, through a link. No file was changed."));
            }
            for (var i = 0; i < files.Count; i++)
            {
                using var from = PlanCopy.Open(files[i].Path);
                using var into = new FileStream(batch.StagePath(places[i]), FileMode.CreateNew, FileAccess.Write);
                if (PlanCopy.Copy(from, into, files[i].Size, ct) != files[i].Hash)
                {
                    return new Outcome.Refused(new DevToolsException(Failure.Unexpected, "The copy that was reviewed has changed. No file was changed.", "Check again."));
                }
            }
            for (var i = 0; i < files.Count; i++)
            {
                Same(i);
            }
            var known = places.Select(p => Path.GetDirectoryName(p)!).Distinct().SelectMany(PlanCopy.Backups).ToHashSet(StringComparer.Ordinal);
            moving = true;
            batch.Commit(ct, i =>
            {
                // What was moved away is looked at, and not what stood there a moment before. So nothing that was saved meanwhile is lost.
                var old = PlanCopy.Backups(Path.GetDirectoryName(places[i])!).FirstOrDefault(known.Add);
                if (files[i].Before is { } before ? old is null || !PlanCopy.Holds(old, before) : old is not null)
                {
                    changed = files[i].Name;
                    throw new ChangedFile();
                }
                moved = i + 1;
                Moved?.Invoke(i);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException or DevToolsException or ChangedFile)
        {
            // The one that was being moved counts too, unless it is the one that somebody else changed.
            if (moving && files.Take(moved + 1).Any(f => f.Name != changed && !Untouched(f)))
            {
                return new Outcome.Unknown("Not every file could be put back as it was. Some of the seed's files may be changed or gone.",
                    $"Look in {ProjectReader.Safe(copy.Home)} for files whose names end in .backup, which are the old ones.");
            }
            return e switch
            {
                ChangedFile => Stale(changed!),
                OperationCanceledException => new Outcome.Refused(Refuse("Stopped. No file was changed.")),
                _ => new Outcome.Refused(new DevToolsException(e is DevToolsException { Failure: var f } ? f : Failure.Unexpected, $"No file was changed. {ProjectReader.Safe(copy.Named(e.Message))}", inner: e)),
            };
        }
        return new Outcome.Done(new RecordDetail("", review.Operation.Name, new Value($"{Files(files.Count)} {(files.Count == 1 ? "was" : "were")} written.", Tone: Tone.Good),
            [], [SeedChanges.Table(files)], review.Preview.Json));

        void Same(int i)
        {
            if (!Untouched(files[i]))
            {
                changed = files[i].Name;
                throw new ChangedFile();
            }
        }
        bool Untouched(PlanCopy.Difference file) => file.Before is { } before ? copy.IsAsItWas(before) : !Path.Exists(Path.Combine(copy.Home, file.Name));
    }

    private sealed class ChangedFile : Exception;

    // Small things.

    private Moment At() => new(Now(), Elapsed());

    private TimeSpan Age(Moment from)
    {
        var (wall, steady) = (Now() - from.Now, Elapsed() - from.Elapsed);
        return wall > steady ? wall : steady;
    }

    private static void Tell(IProgress<WorkStep>? progress, string doing, string ifStopped)
    {
        try
        {
            progress?.Report(new WorkStep(doing, ifStopped));
        }
        catch (Exception)
        {
            // The work goes on whether anyone could be told or not.
        }
    }

    /// <summary>Whether a plan names files to upload (<c>$asset: "@files/one.jpg"</c>). The CLI doesn't say what it uploaded.</summary>
    internal static bool NamesFiles(string plan) => FileName().IsMatch(plan);

    [GeneratedRegex("""\$(asset|blob)["']?\s*:\s*["']?@""", RegexOptions.CultureInvariant)]
    private static partial Regex FileName();

    /// <summary>Whether a plan publishes what it writes. The check doesn't say it.</summary>
    private static bool Publishes(string plan, string path)
    {
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return PublishLine().IsMatch(plan);
        }
        try
        {
            using var document = JsonDocument.Parse(plan, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return document.RootElement.ValueKind == JsonValueKind.Object && JsonValues.Bool(document.RootElement, "publish");
        }
        catch (JsonException)
        {
            // The check says what is wrong with it.
            return false;
        }
    }

    [GeneratedRegex("""^["']?publish["']?\s*:\s*(true|True|TRUE)\b""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex PublishLine();

    /// <summary>
    /// What a plan did or would do. Those that change something stand first. A newer host names each step's entry, and
    /// then the names come before the ids. An older one gives only the id.
    /// </summary>
    private static RecordDetail Applied(JsonElement data)
    {
        var detail = Answers.Read("plans.apply", data);
        return detail with
        {
            Sections = [.. detail.Sections.Select(s => s is RecordsSection { Key: "steps" } steps ? Steps(steps) : s)],
        };

        static RecordsSection Steps(RecordsSection steps)
        {
            string[] first = ["title", "outcome", "type", "key", "action", "entry"];
            if (steps.Columns.Any(c => c.Key == "title"))
            {
                int[] order = [.. Enumerable.Range(0, steps.Columns.Count).OrderBy(i => Array.IndexOf(first, steps.Columns[i].Key) is >= 0 and var at ? at : first.Length)];
                steps = steps with
                {
                    Columns = [.. order.Select(i => steps.Columns[i])],
                    Records = [.. steps.Records.Select(r => r with { Cells = [.. order.Select(i => r.Cells[i])] })],
                };
            }
            var outcome = steps.Columns.ToList().FindIndex(c => c.Key == "outcome");
            if (outcome < 0)
            {
                return steps;
            }
            string? Of(Record r) => r.Cells[outcome].Text;
            return steps with
            {
                Title = "Steps",
                Total = steps.Records.Count,
                Note = string.Join(", ", steps.Records.GroupBy(Of).OrderBy(g => Rank(g.Key)).Select(g => $"{g.Count().ToString("N0", CultureInfo.InvariantCulture)} {g.Key}")),
                Records = [.. steps.Records.OrderBy(r => Rank(Of(r))).Select(r => r with
                {
                    Cells = [.. r.Cells.Select((c, i) => i != outcome ? c : c with { Tone = Rank(c.Text) == 0 ? Tone.Attention : c.Text == "unchanged" ? Tone.Quiet : Tone.Plain })],
                })],
            };
        }

        static int Rank(string? outcome) => outcome switch { "created" => 1, "updated" => 2, "moved" => 3, "unchanged" => 4, _ => 0 };
    }

    private static RecordDetail CheckedPlan(JsonElement data)
    {
        var detail = Answers.Read("plans.check", data);
        return detail with
        {
            Sections = [.. detail.Sections.Select(s =>
            {
                var (title, counted) = s.Key switch
                {
                    "unresolvedKeys" => ("Keys that the plan doesn't make", "unresolvedKeyCount"),
                    "notChecked" => ("Not checked", ""),
                    "warnings" => (s.Title, "warningCount"),
                    _ => (s.Title, ""),
                };
                var shown = s is RecordsSection r ? r.Records.Count : 0;
                return Count(data, counted) is { } all && all > shown ? s with { Title = title, Total = all, Note = $"Only the first {shown} are listed." } : s with { Title = title };
            })],
        };
    }

    /// <summary>What the CLI itself warns of. The host's warnings are in the data too, and are objects.</summary>
    private static IReadOnlyList<Section> CliWarnings(JsonElement meta) => [.. Answers.Read("", Write(json =>
    {
        json.WritePropertyName("warnings");
        json.WriteStartArray();
        foreach (var warning in Items(meta, "warnings").Where(w => w.ValueKind == JsonValueKind.String))
        {
            warning.WriteTo(json);
        }
        json.WriteEndArray();
    })).Sections.Select(s => s with { Key = "cli.warnings", Title = "Warnings of the CLI" })];

    private static string Files(int count) => count == 1 ? "1 file" : $"{count.ToString("N0", CultureInfo.InvariantCulture)} files";

    private static IEnumerable<JsonElement> Items(JsonElement from, string name) =>
        from.ValueKind == JsonValueKind.Object && from.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static int? Count(JsonElement from, string name) =>
        from.ValueKind == JsonValueKind.Object && from.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) ? count : null;

    private static bool Has(JsonElement from, string name) => from.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    private static string Write(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            write(json);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Together(params (string Name, string Json)[] parts) => Write(json =>
    {
        foreach (var (name, part) in parts)
        {
            json.WritePropertyName(name);
            using var document = JsonDocument.Parse(part);
            document.RootElement.WriteTo(json);
        }
    });

    private static DevToolsException Refuse(string message) => new(Failure.Refused, message);

    /// <summary>What the CLI answered, with the project's own paths in it instead of the copy's.</summary>
    private sealed record Said(bool Ok, JsonElement Data, JsonElement Meta, JsonElement Error)
    {
        /// <summary>Null when there is no envelope.</summary>
        public static Said? Of(CliAnswer answer, PlanCopy? copy)
        {
            if (answer.Envelope is not { RootElement: { ValueKind: JsonValueKind.Object } root })
            {
                return null;
            }
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                Rename(root, writer, copy);
            }
            using var document = JsonDocument.Parse(stream.ToArray());
            var own = document.RootElement.Clone();
            return new Said(JsonValues.Bool(own, "ok"), Part("data"), Part("meta"), Part("error"));

            JsonElement Part(string name) => own.TryGetProperty(name, out var part) ? part : default;
        }

        public string? Code => JsonValues.String(Error, "code");
        public string? Reason => JsonValues.String(Error, "reason");

        /// <summary>The host's own word for what it is. Null when it wasn't asked.</summary>
        public string? Kind => Meta.ValueKind == JsonValueKind.Object && Meta.TryGetProperty("environment", out var environment) ? JsonValues.String(environment, "kind") : null;

        /// <summary>Whether a failure tells that this sending did nothing, as <see cref="Writer"/> tells it from the host's own answer. Anything else may have been carried out.</summary>
        public bool NothingDone => Code switch
        {
            "unauthenticated" or "rate_limited" => true,
            // Without a reason of Aronia's own, something else answered.
            _ when Reason is null || Reason.StartsWith("http", StringComparison.Ordinal) => false,
            "conflict" => Reason is not ("concurrentChange" or "idempotencyKeyReused"),
            "usage" or "refused" or "not_found" or "validation" or "needs_confirmation" => true,
            _ => false,
        };

        public DevToolsException Problem(Project project)
        {
            if (Reason == "unknownOption")
            {
                return new DevToolsException(Failure.Refused, "The project's aronia CLI is too old for this.", CliRunner.UpdateCommand(project));
            }
            var failure = Code switch
            {
                "unauthenticated" => Failure.NotSignedIn,
                "not_found" => Failure.NotFound,
                "unavailable" or "rate_limited" => Failure.Unreachable,
                "usage" or "refused" or "conflict" or "validation" or "needs_confirmation" => Failure.Refused,
                _ => Failure.Unexpected,
            };
            var details = Error.ValueKind == JsonValueKind.Object && Error.TryGetProperty("details", out var found) ? found : default;
            return new DevToolsException(failure, ProjectReader.Safe(JsonValues.String(Error, "message") ?? "The project's CLI failed, and didn't say why."),
                JsonValues.String(Error, "hint") is { Length: > 0 } hint ? ProjectReader.Safe(hint) : null)
            {
                NeedsApproval = Reason == "approvalRequired",
                Errors = [.. Items(details, "errors").Select(e => new InputError(InPlan(JsonValues.String(e, "pointer")), ProjectReader.Safe(JsonValues.String(e, "message"))))],
            };
        }

        /// <summary>The host's pointers are into its input, which has the plan under <c>plan</c>.</summary>
        private static string InPlan(string? pointer) => pointer switch
        {
            null or "/plan" => "",
            _ when pointer.StartsWith("/plan/", StringComparison.Ordinal) => pointer["/plan".Length..],
            _ => pointer,
        };

        private static void Rename(JsonElement from, Utf8JsonWriter to, PlanCopy? copy)
        {
            switch (from.ValueKind)
            {
                case JsonValueKind.Object:
                    to.WriteStartObject();
                    foreach (var property in from.EnumerateObject())
                    {
                        to.WritePropertyName(property.Name);
                        Rename(property.Value, to, copy);
                    }
                    to.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    to.WriteStartArray();
                    foreach (var item in from.EnumerateArray())
                    {
                        Rename(item, to, copy);
                    }
                    to.WriteEndArray();
                    break;
                case JsonValueKind.String:
                    string text;
                    try
                    {
                        text = from.GetString()!;
                    }
                    catch (InvalidOperationException)
                    {
                        // Half a surrogate pair is JSON, but not text.
                        text = "\ufffd";
                    }
                    to.WriteStringValue(copy?.Named(text) ?? text);
                    break;
                default:
                    from.WriteTo(to);
                    break;
            }
        }
    }
}

/// <summary>Draws what an export changed in the seed's files. The lines are what a person agrees to lose, so what isn't shown is said.</summary>
internal static class SeedChanges
{
    private const int MostLines = 20_000, MostCharacters = 4_000_000, LongestLine = 2_000, MostNames = 10;
    private const long LargestText = 32 << 20;

    public static List<Section> Draw(PlanCopy copy, IReadOnlyList<PlanCopy.Difference> files, CancellationToken ct)
    {
        if (files.Count == 0)
        {
            return [];
        }
        var sections = new List<Section>();
        var (lines, characters, unread) = (0, 0, 0);
        var hidden = new List<string>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (lines >= MostLines || characters >= MostCharacters)
            {
                unread++;
                continue;
            }
            var before = file.Before is { } original ? Text(original.RealPath, original.Size) : "";
            if (file.Before is { } was && !copy.IsAsItWas(was))
            {
                throw new DevToolsException(Failure.Refused, $"{ProjectReader.Safe(file.Name)} changed while it was compared. Check again.");
            }
            var after = Text(file.Path, file.Size);
            if (before is null || after is null)
            {
                hidden.Add(ProjectReader.Safe(file.Name));
                continue;
            }
            var all = LineDiff.Between(Lines(before), Lines(after), ct);
            var shown = new List<ChangedLine>();
            foreach (var line in all)
            {
                if (lines >= MostLines || characters >= MostCharacters)
                {
                    break;
                }
                var text = ProjectReader.Safe(line.Text.Length > LongestLine ? $"{line.Text[..(char.IsHighSurrogate(line.Text[LongestLine - 1]) ? LongestLine - 1 : LongestLine)]}… ({line.Text.Length:N0} characters)" : line.Text);
                shown.Add(line with { Text = text });
                lines++;
                characters += text.Length;
            }
            var note = shown.Count < all.Count ? string.Create(CultureInfo.InvariantCulture, $"Only the first {shown.Count:N0} of {all.Count:N0} changed lines are shown.")
                : all.Count == 0 ? "Only line breaks, or characters that can't be seen, are changed."
                : file.Before is not null && before.Contains('\r') != after.Contains('\r') ? "The line breaks are changed in the whole file." : null;
            sections.Add(new LinesSection("lines:" + file.Name, ProjectReader.Safe(file.Name) + (file.Before is null ? " (new)" : ""), shown)
            {
                Total = all.Count,
                Note = note,
                NoteTone = note is null ? Tone.Quiet : Tone.Attention,
            });
        }
        var table = Table(files);
        var notes = new List<string>();
        if (hidden.Count > 0)
        {
            notes.Add($"What changes in {(hidden.Count == 1 ? "1 file isn't shown, because it isn't text or is" : $"{hidden.Count} files isn't shown, because they aren't text or are")} larger than 32 MB: "
                + string.Join(", ", hidden.Take(MostNames)) + (hidden.Count > MostNames ? $" and {hidden.Count - MostNames} more." : "."));
        }
        if (unread > 0)
        {
            notes.Add($"The lines of the last {unread} aren't shown.");
        }
        return [notes.Count == 0 ? table : table with { Note = string.Join(" ", notes), NoteTone = Tone.Attention }, .. sections];
    }

    public static RecordsSection Table(IReadOnlyList<PlanCopy.Difference> files) => new("files", "Files",
        [new("file", ColumnKind.Text), new("change", ColumnKind.Enum), new("bytesBefore", ColumnKind.Number), new("bytes", ColumnKind.Number)],
        [.. files.Select(f => new Record(null, [new Value(ProjectReader.Safe(f.Name)), new Value(f.Before is null ? "new" : "changed"), Size(f.Before?.Size), Size(f.Size)]))])
    {
        Total = files.Count,
    };

    private static Value Size(long? bytes) => bytes is { } count ? new Value(count.ToString(CultureInfo.InvariantCulture), count) : new Value(null);

    /// <summary>A file as text. Null when it isn't text, or is too large to compare.</summary>
    private static string? Text(string path, long size)
    {
        if (size > LargestText)
        {
            return null;
        }
        try
        {
            using var stream = PlanCopy.Open(path);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: false);
            var text = reader.ReadToEnd();
            return text.Contains('\0') ? null : text;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string[] Lines(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = lines[i].TrimEnd('\r');
        }
        // The break after the last line doesn't begin another.
        return lines[^1].Length == 0 ? lines[..^1] : lines;
    }
}

/// <summary>
/// The lines that differ between two texts. It goes by lines that both have once, in the same order, and compares what is between them line by line when it
/// is short. A long part without any such line is given as all removed and all added, which is always true and never slow.
/// </summary>
internal static class LineDiff
{
    private const int MostCells = 4_000_000, Deepest = 32;

    public static List<ChangedLine> Between(string[] before, string[] after, CancellationToken ct)
    {
        var changed = new List<ChangedLine>();
        Compare(0, before.Length, 0, after.Length, 0);
        return changed;

        void Compare(int a, int aEnd, int b, int bEnd, int depth)
        {
            ct.ThrowIfCancellationRequested();
            while (a < aEnd && b < bEnd && before[a] == after[b])
            {
                (a, b) = (a + 1, b + 1);
            }
            while (a < aEnd && b < bEnd && before[aEnd - 1] == after[bEnd - 1])
            {
                (aEnd, bEnd) = (aEnd - 1, bEnd - 1);
            }
            if (a == aEnd || b == bEnd || depth == Deepest)
            {
                Replace(a, aEnd, b, bEnd);
                return;
            }
            var anchors = Anchors(a, aEnd, b, bEnd);
            if (anchors.Count > 0)
            {
                foreach (var (x, y) in anchors)
                {
                    Compare(a, x, b, y, depth + 1);
                    (a, b) = (x + 1, y + 1);
                }
                Compare(a, aEnd, b, bEnd, depth + 1);
            }
            else if ((long)(aEnd - a) * (bEnd - b) <= MostCells)
            {
                Short(a, aEnd, b, bEnd);
            }
            else
            {
                Replace(a, aEnd, b, bEnd);
            }
        }

        void Replace(int a, int aEnd, int b, int bEnd)
        {
            for (; a < aEnd; a++)
            {
                changed.Add(new(false, a + 1, before[a]));
            }
            for (; b < bEnd; b++)
            {
                changed.Add(new(true, b + 1, after[b]));
            }
        }

        // The longest run, in the same order in both, of lines that each has once.
        List<(int A, int B)> Anchors(int a, int aEnd, int b, int bEnd)
        {
            var places = new Dictionary<string, (int A, int B)>(StringComparer.Ordinal);
            for (var i = a; i < aEnd; i++)
            {
                places[before[i]] = places.ContainsKey(before[i]) ? (-1, -1) : (i, -1);
            }
            for (var i = b; i < bEnd; i++)
            {
                if (places.TryGetValue(after[i], out var place) && place.A >= 0)
                {
                    places[after[i]] = place.B < 0 ? (place.A, i) : (-1, -1);
                }
            }
            var both = places.Values.Where(p => p is { A: >= 0, B: >= 0 }).OrderBy(p => p.A).ToArray();
            var (ends, previous) = (new List<int>(), new int[both.Length]);
            for (var i = 0; i < both.Length; i++)
            {
                var (low, high) = (0, ends.Count);
                while (low < high)
                {
                    var middle = (low + high) / 2;
                    if (both[ends[middle]].B < both[i].B) { low = middle + 1; } else { high = middle; }
                }
                previous[i] = low > 0 ? ends[low - 1] : -1;
                if (low == ends.Count) { ends.Add(i); } else { ends[low] = i; }
            }
            var found = new List<(int, int)>();
            for (var i = ends.Count > 0 ? ends[^1] : -1; i >= 0; i = previous[i])
            {
                found.Add(both[i]);
            }
            found.Reverse();
            return found;
        }

        // The longest common part, by a table.
        void Short(int a, int aEnd, int b, int bEnd)
        {
            var (rows, columns) = (aEnd - a, bEnd - b);
            var longest = new int[(rows + 1) * (columns + 1)];
            for (var i = rows - 1; i >= 0; i--)
            {
                for (var j = columns - 1; j >= 0; j--)
                {
                    longest[i * (columns + 1) + j] = before[a + i] == after[b + j]
                        ? longest[(i + 1) * (columns + 1) + j + 1] + 1
                        : Math.Max(longest[(i + 1) * (columns + 1) + j], longest[i * (columns + 1) + j + 1]);
                }
            }
            var (x, y) = (0, 0);
            while (x < rows && y < columns)
            {
                if (before[a + x] == after[b + y])
                {
                    (x, y) = (x + 1, y + 1);
                }
                else if (longest[(x + 1) * (columns + 1) + y] >= longest[x * (columns + 1) + y + 1])
                {
                    changed.Add(new(false, a + x + 1, before[a + x]));
                    x++;
                }
                else
                {
                    changed.Add(new(true, b + y + 1, after[b + y]));
                    y++;
                }
            }
            Replace(a + x, aEnd, b + y, bEnd);
        }
    }
}
