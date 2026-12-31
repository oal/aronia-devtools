using System.Text;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace Aronia.DevTools.Demo;

/// <summary>
/// A made-up project for <c>--demo</c> and the checks. Nothing here reads a folder or starts a process.
/// The last part of the folder's path chooses what it shows:
/// <list type="bullet">
/// <item><c>example</c>: a project with a front end that starts and runs; its log can be filled with a million lines.</item>
/// <item><c>no-cli</c>: no aronia CLI was found (<c>ToolProblem</c> with the install commands).</item>
/// <item><c>old-cli</c>: the aronia CLI is too old for this window (<c>ToolProblem</c> with the update command).</item>
/// <item><c>no-host</c>: aronia.json names no host project (<c>DevProblem</c>).</item>
/// <item><c>build-fails</c>: a start that fails at the host's build.</item>
/// <item><c>build-waits</c>: the host's build fails while it starts, and dotnet watch waits for a file to be saved. That is held on <c>Pace</c>'s <c>dev:saved</c> and then takes <see cref="UntilSaved"/>.</item>
/// <item><c>port-in-use</c>: a start that fails because the host's port is in use.</item>
/// <item><c>elsewhere</c>: one running elsewhere (<c>DevPhase.Elsewhere</c>).</item>
/// <item><c>crash</c>: a crash after a while.</item>
/// <item><c>slow-stop</c>: a stop that is slow (held on <c>Pace</c>'s <c>stop</c>).</item>
/// <item><c>container-left</c>: a cleanup that leaves the Postgres container running.</item>
/// <item><c>old-dev</c>: an older CLI (<c>SafeAfterCrash</c> false).</item>
/// <item><c>plan-large</c>: a plan that is too large to try, so it is only checked, and that the host applies as a run.</item>
/// <item><c>plan-same</c>: a plan that changes nothing.</item>
/// <item><c>plan-deletes</c>: a plan that deletes and unpublishes.</item>
/// <item><c>seed-broken</c>: a seed with 40 errors.</item>
/// <item><c>seed-missing</c>: no seed.</item>
/// <item><c>seed-differs</c>: a seed of a hundred thousand lines, of which writing it changes ten thousand.</item>
/// <item><c>reset-half</c>: a reset whose seed is refused after the content was deleted.</item>
/// <item><c>reset-lost</c>: a reset without an answer, which is done when it is asked for again.</item>
/// <item><c>reset-admin</c>: a reset that needs admin rights.</item>
/// <item><c>files-changed</c>: files that change between the check and the run.</item>
/// <item><c>files-missing</c>: a plan with files that staging and production don't have. They are sent once for each window.</item>
/// <item><c>files-stop</c>: the same, and the first sending breaks off.</item>
/// <item><c>other-person</c>: a CLI that is signed in to staging and production as another person.</item>
/// <item><c>needs-approval</c>: a plan that staging and production refuse to publish without an approval, and take without publishing.</item>
/// </list>
/// <see cref="Pace"/> is asked with <c>what</c>: <c>project</c> (about: folder), <c>setup</c> (about: environment),
/// <c>dev</c> (about: <c>start</c>, <c>saved</c>, <c>running</c> or <c>crash</c>), <c>stop</c> (about: project name) and
/// <c>abandon</c> (about: project name). The work with its content asks with <c>check</c> (about: <c>seed</c>, <c>plan</c>, <c>reset</c> or <c>write</c>), with
/// <c>upload</c> (about: <c>files</c>) when a plan's files are sent, and with <c>run</c> (about: <c>files</c>, and then <c>plan</c>, <c>write</c>, or <c>reset</c> and <c>seed</c>).
/// A folder outside <c>/projects</c> gives <c>example</c>, so that no real path is ever shown.
/// </summary>
public sealed class DemoProjects(Pace? pace = null) : IProjects
{
    public const string ExampleFolder = "example";
    public const string NoCliFolder = "no-cli";
    public const string OldCliFolder = "old-cli";
    public const string NoHostFolder = "no-host";
    public const string BuildFailsFolder = "build-fails";
    public const string BuildWaitsFolder = "build-waits";
    public const string PortInUseFolder = "port-in-use";
    public const string ElsewhereFolder = "elsewhere";
    public const string CrashFolder = "crash";
    public const string SlowStopFolder = "slow-stop";
    public const string ContainerLeftFolder = "container-left";
    public const string OldDevFolder = "old-dev";
    public const string PlanLargeFolder = "plan-large";
    public const string PlanSameFolder = "plan-same";
    public const string PlanDeletesFolder = "plan-deletes";
    public const string SeedBrokenFolder = "seed-broken";
    public const string SeedMissingFolder = "seed-missing";
    public const string SeedDiffersFolder = "seed-differs";
    public const string ResetHalfFolder = "reset-half";
    public const string ResetLostFolder = "reset-lost";
    public const string ResetAdminFolder = "reset-admin";
    public const string FilesChangedFolder = "files-changed";
    public const string FilesMissingFolder = "files-missing";
    public const string FilesStopFolder = "files-stop";
    public const string OtherPersonFolder = "other-person";
    public const string NeedsApprovalFolder = "needs-approval";
    public const string ApprovalLateFolder = "approval-late";
    public const string ToolVersion = "0.4.0";

    private readonly Pace _pace = pace ?? new();

    /// <summary>How long the person of <c>build-waits</c> takes to fix the error.</summary>
    public TimeSpan UntilSaved { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Fills a log with a million made-up lines, for the demo's "a million lines" command.</summary>
    public static void FillLog(LogBuffer log, int lines = 1_000_000)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (lines <= 0)
        {
            return;
        }
        var line = Encoding.UTF8.GetBytes("[host] " + new string('x', 113) + "\n");
        const int perChunk = 1000;
        var chunk = new byte[line.Length * perChunk];
        for (var i = 0; i < perChunk; i++)
        {
            line.CopyTo(chunk.AsSpan(i * line.Length));
        }
        var done = 0;
        while (done + perChunk <= lines)
        {
            log.Write(chunk);
            done += perChunk;
        }
        while (done < lines)
        {
            log.Write(line);
            done++;
        }
    }

    public async Task<Project> OpenAsync(string folder, CancellationToken ct)
    {
        await _pace.Wait("project", folder, ct).ConfigureAwait(false);
        var full = folder?.StartsWith("/projects/", StringComparison.Ordinal) == true ? folder : "/projects/" + ExampleFolder;
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(name))
        {
            name = ExampleFolder;
        }
        var kind = name.ToLowerInvariant();
        var config = Path.Combine(full, "aronia.json");
        IReadOnlyList<EnvironmentRef> environments =
        [
            new("local", DemoEnvironments.Local, config, true),
            new("staging", DemoEnvironments.Staging, config, true),
            new("production", DemoEnvironments.Production, config, true),
        ];
        var project = new Project(full, name, environments)
        {
            Tool = new ProjectTool(ToolSource.DotnetTool, "dotnet aronia", kind == OldDevFolder ? "0.1.0" : ToolVersion),
            Dev = new DevSetup(
                Path.Combine(full, "Example.Cms"),
                Path.Combine(full, "web"),
                Sqlite: false,
                DemoEnvironments.Local,
                new Uri("http://localhost:5181/")),
            Seed = Path.Combine(full, "seed", "plan.yaml"),
        };
        return kind switch
        {
            NoCliFolder => project with
            {
                Tool = null,
                ToolProblem = new DevToolsException(Failure.NotFound,
                    "No aronia CLI was found for this project.",
                    "dotnet new tool-manifest && dotnet tool install aronia.cli"),
            },
            OldCliFolder => project with
            {
                Tool = null,
                ToolProblem = new DevToolsException(Failure.Refused,
                    "The project's aronia CLI is too old for this window.",
                    "dotnet tool update --local aronia.cli"),
            },
            SeedMissingFolder => project with { Seed = null },
            NoHostFolder => project with
            {
                Dev = null,
                DevProblem = "aronia.json names no host project for aronia dev.",
            },
            _ => project,
        };
    }

    public void Trust(Project project)
    {
        // The demo starts nothing, so there is nothing to trust.
    }

    public IDevRun Dev(Project project) => new DemoDevRun(project, _pace, UntilSaved);

    // Its content: plans, the reset and the seed.

    private const string Seeded = "The content was deleted. The seed wasn't applied.";
    private int _reviews;

    /// <summary>The reviews that were made and not left yet.</summary>
    public int Open => _open;
    private int _open;

    private static string KindOf(Project project) => Path.GetFileName(project.Folder.TrimEnd('/')).ToLowerInvariant();

    public string? WhyNot(Project project, IWorkspace? workspace, ProjectWork work) =>
        project.Tool is null ? project.ToolProblem?.Message ?? "No aronia CLI was found for this project."
        : workspace is not null && work == ProjectWork.ApplyPlan ? project.Environments.Any(e => e.Url == workspace.Environment.Url) ? null : "The environment that is open isn't one of the project's."
        : workspace is null ? "The environment isn't open."
        : workspace.Environment.Url != project.Dev?.Address ? "The environment that is open isn't the project's local one."
        : !workspace.Environment.Url.IsLoopback || workspace.EnvironmentKind is not ("development" or "test") ? "This is only done in a development environment on this machine."
        : work != ProjectWork.ApplyPlan && project.Seed is null ? "The project has no seed." : null;

    /// <summary>The hosts that have been sent the plan's files, for each kind of project.</summary>
    private readonly HashSet<(string Kind, Uri Host)> _sent = [];
    private bool _broke;
    private static readonly PlanFile[] Missing = [new("files/harbour-lights.jpg", 4_812_390), new("files/old-map-of-the-coast.png", 18_220_114), new("files/bread/a-short-history-of-rye-bread.pdf", 962_004)];

    public async Task<Review> CheckAsync(Project project, IWorkspace workspace, ProjectWork work, string? plan, CancellationToken ct, bool publish = true)
    {
        if (WhyNot(project, workspace, work) is { } why) { throw new DevToolsException(Failure.Refused, why); }
        var kind = KindOf(project);
        var seed = work != ProjectWork.ApplyPlan || plan == project.Seed;
        await _pace.Wait("check", work switch { ProjectWork.Reset => "reset", ProjectWork.WriteSeed => "write", _ => seed ? "seed" : "plan" }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (work == ProjectWork.Reset && kind == ResetAdminFolder)
        {
            throw new DevToolsException(Failure.Refused, "A reset needs admin rights, and you are signed in without them.", "Sign in with admin rights, then check the reset again.") { NeedsAdmin = true };
        }
        if (kind == SeedBrokenFolder && seed && work != ProjectWork.WriteSeed) { throw Broken(); }
        // As the host side has it: elsewhere the person is compared and the files are asked about.
        var elsewhere = !workspace.Environment.Url.IsLoopback || workspace.EnvironmentKind is not ("development" or "test");
        var name = workspace.Environment.Name;
        if (elsewhere && kind == OtherPersonFolder)
        {
            throw new DevToolsException(Failure.Refused, $"The project's CLI is signed in to {workspace.Environment.Url.Authority} as Jon Sample (aronia-cli), and this window as {workspace.Actor}. A plan is only applied there when both are the same person.",
                $"Sign in as the same person with dotnet aronia login --env {name}");
        }
        bool lacks;
        lock (_sent) { lacks = elsewhere && kind is FilesMissingFolder or FilesStopFolder && !_sent.Contains((kind, workspace.Environment.Url)); }
        var review = lacks ? Files(project, workspace, kind, publish) : Tried(project, workspace, work, kind, elsewhere, publish);
        Interlocked.Increment(ref _open);
        return review;
    }

    public async Task<Review> SendFilesAsync(Review review, string? typedName, CancellationToken ct)
    {
        if (review is not DemoWork { Sends.Count: > 0, Left: false } mine) { throw new DevToolsException(Failure.Refused, "The review was left, or its files were sent. Check the plan again."); }
        if (mine.Consent == Consent.Name && typedName != mine.Environment.Name) { throw new DevToolsException(Failure.Refused, $"Type the environment's name, {mine.Environment.Name}, to agree to this. Nothing was sent."); }
        await _pace.Wait("upload", "files", ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (mine.Kind == FilesStopFolder && !_broke)
        {
            _broke = true;
            throw new DevToolsException(Failure.Unreachable, "The connection closed while the files were sent.", "Send them again. Those that the host has aren't sent twice.");
        }
        lock (_sent) { _sent.Add((mine.Kind, mine.Environment.Url)); }
        var plan = Tried(mine.Project!, mine.Workspace!, ProjectWork.ApplyPlan, mine.Kind, true, mine.Publish, sent: mine.Sends.Count);
        Interlocked.Increment(ref _open);
        return plan;
    }

    private DemoWork Files(Project project, IWorkspace workspace, string kind, bool publish)
    {
        var operation = new Operation(HostFiles.Upload, "Sends the plan's files that the host doesn't have.", Effect.Write, []);
        var bytes = Missing.Sum(f => f.Size);
        return new DemoWork
        {
            Number = 0, Kind = kind, Work = ProjectWork.ApplyPlan, Environment = workspace.Environment, EnvironmentKind = workspace.EnvironmentKind,
            Project = project, Workspace = workspace, Publish = publish, Sends = Missing,
            Operation = operation, Call = new OperationCall(operation.Name, "{}"), Consent = Consents.For(workspace.EnvironmentKind, workspace.Environment.Url, operation),
            Preview = new RecordDetail("", operation.Name, null, [new("files", new($"{Missing.Length}", Missing.Length)), new("bytes", new($"{bytes}", bytes))],
                [new RecordsSection("files", "Files", [new("file", ColumnKind.Text), new("bytes", ColumnKind.Number)], [.. Missing.Select(f => new Record(null, [new Value(f.Name), new Value($"{f.Size}", f.Size)]))]) { Total = Missing.Length }], "{}"),
            Until = DateTimeOffset.UtcNow.AddMinutes(10),
            NotShown = ["The plan can't be tried before the host has these files. The plan has a review of its own after that.", "If you don't go on, the host removes them after a day."],
        };
    }

    private DemoWork Tried(Project project, IWorkspace workspace, ProjectWork work, string kind, bool elsewhere, bool publish, int sent = 0)
    {
        if (elsewhere && publish && kind == NeedsApprovalFolder) { throw Unapproved(); }
        return Made(project, workspace, work, kind, elsewhere, publish, sent);
    }

    private static DevToolsException Unapproved() => new(Failure.Refused, "Publishing the plan's changeset needs a person's approval: this environment needs a person's approval for every publish.",
                "Apply the plan without publishing, request a review of its changeset, and have a person approve and publish it.") { NeedsApproval = true };

    private static DevToolsException Broken() => new(Failure.Refused, "The seed has 40 problems.", "Correct the plan, then check it again.")
    {
        Errors = [.. Enumerable.Range(0, 40).Select(i => i % 3 == 0 ? new InputError($"/steps/{i * 2}/fields/heading", "The type 'article' has no field 'heading'. Its fields are title, summary, body, author and topics.")
            : new InputError($"/steps/{i * 2}/fields/author", $"No step makes 'author-{i}', and no entry has that id."))],
    };

    private static readonly string[] Articles = ["Five walks for a rainy day", "How the harbour got its lights", "A short history of rye bread", "Keeping bees on a roof", "The ferry that never left",
        "Notes from a small orchard", "What the old maps leave out"];
    private static readonly string[] Authors = ["Ada Example", "Jon Sample", "Mina Placeholder"];

    /// <summary>What <c>plans.apply</c> says of each step: what it did, and to which entry by title, type, key and id, in the order the host side puts them.</summary>
    private static string PlanJson(int number, bool dryRun, params (string Action, string Outcome, int Count)[] steps)
    {
        var lines = steps.SelectMany(s => Enumerable.Repeat(s, s.Count))
            .Select((s, i) => (s.Action, s.Outcome, Number: i, Type: i % 4 == 3 ? "author" : "article", Title: i % 4 == 3 ? Authors[i / 4 % Authors.Length] : Articles[i % Articles.Length]))
            .Select(s => $$"""{"title":"{{s.Title}}","outcome":"{{s.Outcome}}","type":"{{s.Type}}","key":"{{s.Type}}-{{s.Number + 1}}","action":"{{s.Action}}","entry":"{{Id(number, s.Number + 1)}}","index":{{s.Number}}}""");
        return $$"""{"changeset":"{{Id(number, 0)}}","steps":[{{string.Join(',', lines)}}],"published":true,"dryRun":{{(dryRun ? "true" : "false")}}}""";
    }

    private static Guid Id(int number, int index) => new(0x0195f3b0, (short)number, 0x7c3d, [0x8e, 0x4f, 0x5a, 0x6b, 0x7c, 0x8d, (byte)(index >> 8), (byte)index]);

    private static RecordDetail Applied(string kind, int number, bool dryRun, bool emptied = false, bool publish = true) => Answers.Read("plans.apply", kind switch
    {
        // After a reset nothing of the seed is there yet.
        _ when emptied => PlanJson(number, dryRun, ("create", "created", 40)),
        PlanSameFolder => PlanJson(number, dryRun, ("create", "unchanged", 14)),
        PlanDeletesFolder => PlanJson(number, dryRun, ("delete", "deleted", 3), ("unpublish", "unpublished", 2), ("set", "updated", 4), ("create", "unchanged", 9)),
        _ => PlanJson(number, dryRun, ("create", "created", 5), ("create", "updated", 3), ("move", "moved", 1), ("create", "unchanged", 31)),
    } is var json && publish ? json : json.Replace("\"published\":true", "\"published\":false", StringComparison.Ordinal));

    private DemoWork Made(Project project, IWorkspace workspace, ProjectWork work, string kind, bool elsewhere, bool publish, int sent)
    {
        var number = Interlocked.Increment(ref _reviews);
        var address = workspace.Environment.Url;
        var (operation, preview, deletes) = work switch
        {
            ProjectWork.Reset => (new Operation("system.reset",
                "Delete all content and everything derived from it, and keep the schema, sites, users, tokens, webhooks, sync sources and files.", Effect.Destructive, []) { Destructive = true },
                Answers.Read("system.reset", """{"entries":214,"dryRun":true,"seed":{"steps":40,"problems":0}}"""), true),
            ProjectWork.WriteSeed => (new Operation("export", "Puts the content of this environment into the seed's files.", Effect.Write, []), Differences(kind), true),
            _ when kind == PlanLargeFolder => (Apply(), Answers.Read("plans.apply", """
                {"valid":true,"steps":2400,"problemCount":0,"warnings":[{"code":"localeIgnored","path":"/steps/3","message":"The step sets only fields that are the same in every language, so its locale says nothing."}],
                "notChecked":[{"what":"Whether the entries that the plan refers to are there"},{"what":"Whether the routes are free"}]}
                """), true),
            _ => (Apply(), Applied(kind, number, dryRun: true, publish: publish), kind == PlanDeletesFolder),
        };
        return new DemoWork
        {
            Number = number, Kind = kind, Work = work, Environment = workspace.Environment, EnvironmentKind = workspace.EnvironmentKind,
            Operation = operation, Call = new OperationCall(operation.Name, "{}"), Preview = preview, Consent = Consents.For(workspace.EnvironmentKind, address, operation, deletes),
            Until = DateTimeOffset.UtcNow.AddMinutes(10), Publish = publish,
            WritesTo = work == ProjectWork.WriteSeed ? Path.GetDirectoryName(project.Seed) : null,
            Files = work == ProjectWork.WriteSeed ? preview.Sections.OfType<LinesSection>().Count() : 0,
            NothingToDo = kind != PlanSameFolder ? null : work switch { ProjectWork.ApplyPlan => "This plan changes nothing.", ProjectWork.WriteSeed => "The seed already says this.", _ => null },
            NotShown = work switch
            {
                ProjectWork.Reset => ["The seed can't be tried before the content is gone. Its form was checked."],
                ProjectWork.WriteSeed when kind == PlanSameFolder => [],
                ProjectWork.WriteSeed => ["These files are overwritten. What isn't in git or in another copy can't be brought back.", "What is only in a changeset isn't included."],
                _ when kind == PlanLargeFolder => ["The plan is too large to try. Its form was checked, and not what it does to the content."],
                _ when sent > 0 => [.. Unpublished(), $"{sent} files were sent to try the plan. The host removes files that nothing uses after a day."],
                _ when elsewhere || !publish => Unpublished(),
                _ when kind == PlanSameFolder => [],
                _ => ["The plan's files were uploaded to try it. They stay there."],
            },
        };
        string[] Unpublished() => publish ? [] : ["Nothing is published, whatever the plan says. Its changeset stays open."];
        static Operation Apply() => new("plans.apply", "Apply a plan: write its steps into one changeset, and publish it when the plan says so.", Effect.Write, []);
    }

    /// <summary>What writing the seed would change in its files.</summary>
    private static RecordDetail Differences(string kind)
    {
        List<Section> files = [];
        if (kind == SeedDiffersFolder)
        {
            // One line in ten of a hundred thousand.
            List<ChangedLine> lines = [];
            for (var i = 0; i < 10_000; i++)
            {
                lines.Add(new(false, i * 10 + 4, $"      summary: What was new in week {i % 52 + 1}"));
                lines.Add(new(true, i * 10 + 4, $"      summary: What is new in week {i % 52 + 1}, and where to read more of it"));
            }
            files.Add(new LinesSection("plan.yaml", "plan.yaml", lines));
        }
        else if (kind != PlanSameFolder)
        {
            files.Add(new LinesSection("plan.yaml", "plan.yaml",
            [
                new(false, 12, "      title: Hello"), new(true, 12, "      title: Hello and welcome"),
                new(false, 40, "      summary: >-"), new(false, 41, "        A first article."),
                new(true, 40, "      summary: >-"), new(true, 41, "        A first article, with a summary that goes on for so long that it needs more than one row in a narrow window, and so is an example of a line that nobody has wrapped."),
                new(true, 88, "  - create: author"), new(true, 89, "    key: author-7"), new(true, 90, "    fields:"), new(true, 91, "      name: Ines Moe"), new(true, 92, "      greeting: \u3053\u3093\u306b\u3061\u306f"),
            ]));
            files.Add(new LinesSection("texts/about.md", "texts/about.md", [new(false, 3, "We write about gardens."), new(true, 3, "We write about gardens and parks.")]));
            files.Add(new LinesSection("texts/history.md", "texts/history.md", [new(true, 1, "# History"), new(true, 2, ""), new(true, 3, "It began with one article.")]) { Note = "A new file, 38 bytes." });
        }
        return new RecordDetail("", "export", null, [new("entries", new("214", 214))], files, """{"entries":214}""");
    }

    public async Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<WorkStep>? progress = null)
    {
        if (review is not DemoWork mine || mine.Left) { return new Outcome.Refused(new DevToolsException(Failure.Refused, "This review was left. Check again.")); }
        if (mine.NothingToDo is { } nothing) { return new Outcome.Refused(new DevToolsException(Failure.Refused, nothing)); }
        if (mine.Sends.Count > 0) { return new Outcome.Refused(new DevToolsException(Failure.Refused, "This review is of the plan's files, and not of the plan. Nothing was done.")); }
        var name = mine.Environment.Name;
        if (mine.Consent == Consent.Name && typedName != name) { return new Outcome.Refused(new DevToolsException(Failure.Refused, $"Type the environment's name, {name}, to agree to this. Nothing was sent.")); }
        // Cancelling ends no waiting that is held, so each step looks for it afterwards.
        async Task<bool> Step(string what, string doing, string ifStopped)
        {
            progress?.Report(new(doing, ifStopped));
            try { await _pace.Wait("run", what, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
            return !ct.IsCancellationRequested;
        }
        if (!mine.Started)
        {
            if (!await Step("files", "Looking whether the files are as they were.", "Nothing is changed yet, so stopping now changes nothing.").ConfigureAwait(false))
            {
                return new Outcome.Refused(new DevToolsException(Failure.Refused, "It was stopped before anything was done."));
            }
            if (mine.Kind == FilesChangedFolder) { return new Outcome.Stale("The plan's files have changed: seed/plan.yaml."); }
            if (DateTimeOffset.UtcNow >= mine.Until) { return new Outcome.Stale("The review is too old. Nothing was sent."); }
        }
        mine.Started = true;
        switch (mine.Work)
        {
            case ProjectWork.WriteSeed:
                await Step("write", "Writing the files.", "The files are written all at once, so it can't be stopped halfway.").ConfigureAwait(false);
                return new Outcome.Done(mine.Preview with { Sections = [] });
            case ProjectWork.Reset when !mine.Emptied:
                var went = await Step("reset", $"Deleting all content in {name}.", "The content is deleted all the same, and then the seed isn't applied.").ConfigureAwait(false);
                if (mine.Kind == ResetLostFolder && !mine.Asked)
                {
                    mine.Asked = true;
                    return new Outcome.Unknown("The connection closed before the host answered. The content may be deleted.", "Asking again sends the same call with the same key, so the host does nothing twice. Then the seed is applied.");
                }
                mine.Emptied = true;
                if (!went) { return new Outcome.Done(Answers.Read("system.reset", """{"entries":214,"dryRun":false}""") with { State = new(Seeded, Tone: Tone.Attention) }) { SeedNotApplied = true }; }
                break;
        }
        var seeds = mine.Work == ProjectWork.Reset;
        if (!await Step(seeds ? "seed" : "plan", seeds ? $"Applying the seed to {name}. The content is deleted." : $"Applying the plan to {name}.",
            seeds ? "The waiting ends, and the seed may be applied all the same." : "The waiting ends, and the plan may be applied all the same.").ConfigureAwait(false))
        {
            return new Outcome.Unknown(seeds ? "The waiting was stopped. The content was deleted, and the seed may be applied." : "The waiting was stopped, and not the plan.");
        }
        // Somebody asked for approvals after the check.
        if (mine.Kind == ApprovalLateFolder && mine.Publish && !mine.Environment.Url.IsLoopback) { return new Outcome.Refused(Unapproved()); }
        if (seeds && mine.Kind == ResetHalfFolder)
        {
            return new Outcome.Refused(new DevToolsException(Failure.Refused, $"{Seeded} The host refused it: a route is taken.", "Correct the seed, then apply it.")
            {
                Errors = [new InputError("/steps/7/fields/route", "The route '/about' is used by step 3 too.")],
            }) { SeedNotApplied = true };
        }
        return mine.Kind == PlanLargeFolder ? new Outcome.Done(Answers.Read("plans.apply", """{"changeset":null,"steps":[],"published":false,"dryRun":false}"""), Run: Id(mine.Number, 999))
            : new Outcome.Done(Applied(mine.Kind, mine.Number, dryRun: false, emptied: seeds, publish: mine.Publish), Repeated: mine.Asked && !seeds);
    }

    public void Leave(Review review)
    {
        if (review is not DemoWork mine || mine.Left) { return; }
        mine.Left = true;
        Interlocked.Decrement(ref _open);
    }

    private sealed class DemoWork : Review
    {
        public required int Number { get; init; }
        public required string Kind { get; init; }
        public Project? Project { get; init; }
        public IWorkspace? Workspace { get; init; }
        public bool Publish { get; init; } = true;
        public bool Started { get; set; }
        public bool Emptied { get; set; }
        public bool Asked { get; set; }
        public bool Left { get; set; }
    }

    public async Task<SetupReport> CheckSetupAsync(Project project, EnvironmentRef environment, CancellationToken ct)
    {
        await _pace.Wait("setup", environment.Name, ct).ConfigureAwait(false);
        var name = environment.Name;
        IReadOnlyList<Finding> findings =
        [
            new Finding("manifest", FindingTone.Error, "Example.Model/aronia.schema.json doesn't exist.",
                "dotnet build Example.Model", name),
            new Finding("version", FindingTone.Error,
                "The host runs a newer Aronia than this CLI, so the catalog can't be compared.", null, name),
            new Finding("reachable", FindingTone.Warning, $"{name} doesn't answer yet.",
                "Start the project, then check the setup again.", name),
            new Finding("skill", FindingTone.Warning, "The project's skill is stale.",
                "aronia skill install", name),
            new Finding("signedIn", FindingTone.Warning, $"Not signed in to {name}.", null, name),
            new Finding("codegen", FindingTone.Info,
                "aronia.json names no model project, so there is no manifest to check.", null, null),
            new Finding("codegen", FindingTone.Info, "The generated TypeScript module is current.",
                "aronia codegen --check", name),
            new Finding("cli", FindingTone.Ok, $"aronia {ToolVersion}.", "aronia doctor", null),
            new Finding("config", FindingTone.Ok, "aronia.json is readable.", null, null),
        ];
        return new SetupReport(findings, ToolVersion, DateTimeOffset.UtcNow);
    }
}

/// <summary>One made-up <c>aronia dev</c>: its states follow a script, with the time from <see cref="Pace"/>.</summary>
public sealed class DemoDevRun : IDevRun
{
    private readonly Project _project;
    private readonly Pace _pace;
    private readonly TimeSpan _untilSaved;
    private readonly Lock _gate = new();
    private readonly LogBuffer _log = new();
    private readonly string _kind;
    private DevState _state = new(DevPhase.NotStarted);
    private CancellationTokenSource? _run;
    private Task _stopTask = Task.CompletedTask;

    internal DemoDevRun(Project project, Pace pace, TimeSpan untilSaved)
    {
        _untilSaved = untilSaved;
        _project = project;
        _pace = pace;
        var trimmed = project.Folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _kind = Path.GetFileName(trimmed).ToLowerInvariant();
    }

    public DevState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public ILog Log => _log;

    /// <summary>The same log as <see cref="Log"/>, to fill with made-up lines.</summary>
    public LogBuffer Buffer => _log;

    public event Action? Changed;

    /// <summary>Fills this run's log with a million made-up lines.</summary>
    public void FillLog(int lines = 1_000_000) => DemoProjects.FillLog(_log, lines);

    public async Task StartAsync()
    {
        CancellationToken token;
        var safe = _kind != DemoProjects.OldDevFolder;
        lock (_gate)
        {
            if (_state.Phase is DevPhase.Starting or DevPhase.Running or DevPhase.Stopping)
            {
                return;
            }
            _run?.Cancel();
            _run?.Dispose();
            _run = new CancellationTokenSource();
            token = _run.Token;
            _state = new DevState(DevPhase.Starting, HostReady: false, Problem: null, SafeAfterCrash: safe, Since: DateTimeOffset.UtcNow);
        }
        Changed?.Invoke();
        try
        {
            if (_project.ToolProblem is { } toolProblem)
            {
                await FailAsync(toolProblem).ConfigureAwait(false);
                return;
            }
            if (_project.Dev is null)
            {
                await FailAsync(new DevToolsException(Failure.Unexpected,
                    _project.DevProblem ?? "aronia.json names no host project for aronia dev.")).ConfigureAwait(false);
                return;
            }

            _log.Write(Encoding.UTF8.GetBytes("Starting the project.\n"));
            await _pace.Wait("dev", "start", token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                return;
            }

            switch (_kind)
            {
                case DemoProjects.BuildFailsFolder:
                    await FailAsync(new DevToolsException(Failure.Unexpected,
                        "The host build failed.",
                        "Fix the build errors, then start again."), "[host] error: Build failed: Example.Cms/Program.cs(12,5): error CS1002: ; expected").ConfigureAwait(false);
                    return;
                case DemoProjects.PortInUseFolder:
                    await FailAsync(new DevToolsException(Failure.Refused,
                        "Port 5180 is already in use.",
                        "Stop what is using port 5180, or use another port for the local environment in aronia.json."),
                        "error: Port 5180 is already in use.").ConfigureAwait(false);
                    return;
                case DemoProjects.ElsewhereFolder:
                    _log.Write(Encoding.UTF8.GetBytes("Another aronia dev runs this project.\n"));
                    SetState(new DevState(DevPhase.Elsewhere, false, new DevToolsException(Failure.Refused, $"An aronia dev is already running for {_project.Folder}."), safe, DateTimeOffset.UtcNow));
                    return;
                case DemoProjects.BuildWaitsFolder:
                    _log.Write(Encoding.UTF8.GetBytes($"""
                        Host: dotnet watch in Example.Cms at http://localhost:5180
                        [host] dotnet watch 🔨 Build failed: {_project.Folder}/Example.Cms/Example.Cms.csproj
                        [host] dotnet watch ❌ {_project.Folder}/Example.Cms/Program.cs(84,15): error CS1002: ; expected [{_project.Folder}/Example.Cms/Example.Cms.csproj]
                        [host] dotnet watch 🔨 Build FAILED.
                        [host] dotnet watch ⏳ Waiting for a file to change before restarting ...

                        """));
                    await _pace.Wait("dev", "saved", token).ConfigureAwait(false);
                    await Task.Delay(_untilSaved, token).ConfigureAwait(false);
                    _log.Write(Encoding.UTF8.GetBytes("[host] dotnet watch 🔨 Build succeeded.\n"));
                    break;
            }

            _log.Write(Encoding.UTF8.GetBytes("Host: dotnet watch in Example.Cms at http://localhost:5180\n"));
            _log.Write(Encoding.UTF8.GetBytes("[host] info: Now listening on: http://localhost:5180\n"));
            _log.Write(Encoding.UTF8.GetBytes("Host: ready\n"));
            SetState(new DevState(DevPhase.Starting, HostReady: true, Problem: null, SafeAfterCrash: safe, Since: DateTimeOffset.UtcNow));
            await _pace.Wait("dev", "running", token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                return;
            }
            _log.Write(Encoding.UTF8.GetBytes("[web] VITE ready at http://localhost:5181\n"));
            _log.Write(Encoding.UTF8.GetBytes("Running. Press Ctrl+C to stop.\n"));
            SetState(new DevState(DevPhase.Running, HostReady: true, Problem: null, SafeAfterCrash: safe, Since: DateTimeOffset.UtcNow));
            if (_kind == DemoProjects.CrashFolder)
            {
                _ = CrashAsync(token, safe);
            }
        }
        catch (OperationCanceledException)
        {
            // Stop was asked for while it started.
        }
        catch (Exception e)
        {
            var problem = e as DevToolsException ?? new DevToolsException(Failure.Unexpected, e.Message);
            SetState(new DevState(DevPhase.Failed, HostReady: false, problem, safe, DateTimeOffset.UtcNow));
        }
    }

    private async Task CrashAsync(CancellationToken token, bool safe)
    {
        try
        {
            await Task.Yield();
            await _pace.Wait("dev", "crash", token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                return;
            }
            _log.Write(Encoding.UTF8.GetBytes("[host] crit: Unhandled exception: the host stopped unexpectedly.\n"));
            SetState(new DevState(DevPhase.Failed, HostReady: false,
                new DevToolsException(Failure.Unexpected, "The host stopped unexpectedly.", "Look at the log for why."),
                safe, DateTimeOffset.UtcNow));
        }
        catch (OperationCanceledException)
        {
            // Stopped before it crashed.
        }
    }

    private async Task FailAsync(DevToolsException problem, string? logLine = null)
    {
        if (logLine is not null)
        {
            _log.Write(Encoding.UTF8.GetBytes(logLine + "\n"));
        }
        var safe = _kind != DemoProjects.OldDevFolder;
        SetState(new DevState(DevPhase.Failed, HostReady: false, problem, safe, DateTimeOffset.UtcNow));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        Task? wait = null;
        var started = false;
        lock (_gate)
        {
            if (_state.Phase == DevPhase.Stopping)
            {
                wait = _stopTask;
            }
            else if (_state.Phase is DevPhase.Starting or DevPhase.Running)
            {
                _run?.Cancel();
                _state = _state with
                {
                    Phase = DevPhase.Stopping,
                    HostReady = false,
                    Problem = null,
                    Since = DateTimeOffset.UtcNow,
                };
                started = true;
                wait = _stopTask = StopCoreAsync();
            }
        }
        if (started)
        {
            Changed?.Invoke();
        }
        if (wait is not null)
        {
            await wait.ConfigureAwait(false);
        }
    }

    private async Task StopCoreAsync()
    {
        await Task.Yield();
        try
        {
            await _pace.Wait("stop", _project.Name, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Still let the stop end, with the failure.
        }
        if (_kind == DemoProjects.ContainerLeftFolder)
        {
            var container = "aronia-dev-" + string.Concat(_project.Name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
            _log.Write(Encoding.UTF8.GetBytes($"Couldn't stop the container {container}, which may still be running.\n"));
            lock (_gate)
            {
                if (_state.Phase != DevPhase.Stopping)
                {
                    return;
                }
                _state = new DevState(DevPhase.Failed, HostReady: false,
                    new DevToolsException(Failure.Unexpected,
                        $"Couldn't stop the container {container}, which may still be running.",
                        $"Stop it with podman stop {container}. The data stays in the volume {container}-pgdata."),
                    _state.SafeAfterCrash, DateTimeOffset.UtcNow);
            }
        }
        else
        {
            _log.Write(Encoding.UTF8.GetBytes("Stopped.\n"));
            lock (_gate)
            {
                if (_state.Phase != DevPhase.Stopping)
                {
                    return;
                }
                _state = new DevState(DevPhase.Stopped, HostReady: false, Problem: null, _state.SafeAfterCrash, DateTimeOffset.UtcNow);
            }
        }
        Changed?.Invoke();
    }

    public async Task AbandonAsync()
    {
        bool allowed;
        lock (_gate)
        {
            allowed = _state.Phase == DevPhase.Stopping;
        }
        if (!allowed)
        {
            return;
        }
        await _pace.Wait("abandon", _project.Name, CancellationToken.None).ConfigureAwait(false);
        lock (_gate)
        {
            if (_state.Phase != DevPhase.Stopping)
            {
                return;
            }
            _state = new DevState(DevPhase.Stopped, HostReady: false, Problem: null, _state.SafeAfterCrash, DateTimeOffset.UtcNow);
        }
        _log.Write(Encoding.UTF8.GetBytes("Stopped at once. The Postgres container may still be running.\n"));
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _run?.Cancel();
            _run?.Dispose();
            _run = null;
        }
    }

    private void SetState(DevState state)
    {
        lock (_gate)
        {
            _state = state;
        }
        Changed?.Invoke();
    }
}
