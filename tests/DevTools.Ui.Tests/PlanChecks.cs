using System.Diagnostics;
using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>Plans, the seed and the reset in the project's place, over the made-up project.</summary>
public class PlanChecks
{
    internal const string Seed = "Check the seed", Other = "Choose a file", Write = "Show what changes", Reset = "Check the reset";
    private static readonly string[] Four = [Seed, Other, Write, Reset];

    /// <summary>The demo's projects, which counts how often each review was left and how often each was run.</summary>
    private sealed class Counting(IProjects inner) : IProjects
    {
        public List<Review> Made { get; } = [];
        public List<Review> Left { get; } = [];
        public List<Review> Ran { get; } = [];
        public List<string?> Plans { get; } = [];
        /// <summary>Whether aronia.json names no environment but the local one.</summary>
        public bool OnlyLocal { get; init; }
        public async Task<Project> OpenAsync(string folder, CancellationToken ct) => await inner.OpenAsync(folder, ct) is var project && OnlyLocal ? project with { Environments = [project.Environments[0]] } : project;
        public void Trust(Project project) => inner.Trust(project);
        public IDevRun Dev(Project project) => inner.Dev(project);
        public Task<SetupReport> CheckSetupAsync(Project project, EnvironmentRef environment, CancellationToken ct) => inner.CheckSetupAsync(project, environment, ct);
        public string? WhyNot(Project project, IWorkspace? workspace, ProjectWork work) => inner.WhyNot(project, workspace, work);
        public async Task<Review> CheckAsync(Project project, IWorkspace workspace, ProjectWork work, string? plan, CancellationToken ct, bool publish = true)
        {
            lock (Plans) { Plans.Add(plan); }
            Fail();
            // As a host side that has its answer when the person stops: the review was made all the same.
            var review = await inner.CheckAsync(project, workspace, work, plan, CancellationToken.None, publish);
            lock (Plans) { Made.Add(review); }
            return review;
        }
        public async Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<WorkStep>? progress = null)
        {
            lock (Plans) { Ran.Add(review); }
            var outcome = await inner.RunAsync(review, typedName, ct, progress);
            return Answers?.Invoke(outcome) ?? outcome;
        }
        public List<string?> Sent { get; } = [];
        /// <summary>What the next check or sending ends with, instead of its answer.</summary>
        public DevToolsException? Fails { get; set; }
        private void Fail() { if (Fails is { } e) { Fails = null; throw e; } }
        /// <summary>What a run answers instead.</summary>
        public Func<Outcome, Outcome>? Answers { get; init; }
        public async Task<Review> SendFilesAsync(Review review, string? typedName, CancellationToken ct)
        {
            lock (Plans) { Sent.Add(typedName); }
            Fail();
            var plan = await inner.SendFilesAsync(review, typedName, ct);
            lock (Plans) { Made.Add(plan); }
            return plan;
        }
        public void Leave(Review review) { lock (Plans) { Left.Add(review); } inner.Leave(review); }

        /// <summary>Each review that was made was left, and once.</summary>
        public void Balanced(int made)
        {
            lock (Plans) { Assert.Equal(made, Made.Count); Assert.Equal(Made.ToHashSet(), Left.ToHashSet()); Assert.Equal(Made.Count, Left.Count); }
        }
    }

    private static PlanView Plans(Bed bed) => bed.Window.Project.Plans;

    internal static async Task Open(Bed bed, string folder)
    {
        await bed.Ready();
        await ProjectChecks.Open(bed, folder);
        await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
        Assert.Equal(PlanStage.Rows, Plans(bed).Stage);
    }

    /// <summary>Clicks one of the rows. In a low window the last ones are further down.</summary>
    private static async Task Choose(Bed bed, string button)
    {
        bed.Button(button).BringIntoView();
        await bed.Settle();
        await bed.Click(bed.Button(button));
    }

    internal static async Task Reviewed(Bed bed, string button)
    {
        await Choose(bed, button);
        await bed.Until(() => Plans(bed).Review is not null, "the review of " + button);
    }

    internal static async Task Agree(Bed bed)
    {
        await bed.Rest(740);
        await bed.Click(Plans(bed).Review!.Agree);
    }

    internal static Task Ended(Bed bed) => bed.Until(() => Plans(bed).Outcome is not null, "the outcome");

    private static Task Run(string folder, Func<Bed, Counting, Task> check, HeldPace? pace = null, Settings? settings = null, Uri? environment = null, (int, int)? size = null, bool onlyLocal = false, Func<Outcome, Outcome>? answers = null)
    {
        pace ??= new();
        var projects = new Counting(new DemoProjects(pace)) { OnlyLocal = onlyLocal, Answers = answers };
        return TestApp.Run(async bed => { bed.Window.PickPlan = f => Task.FromResult<string?>(f + "/plans/spring.yaml"); await Open(bed, folder); await check(bed, projects); }, pace, settings ?? ProjectChecks.Trusting(folder), environment, size, projects: projects);
    }

    // The rows.

    [Fact]
    public Task The_page_names_the_environment_and_has_four_things_to_do() => Run("example", async (bed, _) =>
    {
        var text = bed.Texts(Plans(bed));
        Assert.Contains("local\ndevelopment, on this machine\nlocalhost:5180", text);
        Assert.Contains("Adds what is missing, and puts back what was changed in the seed's own entries. Other entries stay.", text);
        Assert.Contains(Path.Combine("seed", "plan.yaml"), text);
        Assert.Contains("Deletes all content here and applies the seed. Users, sign-ins and uploaded files stay.", text);
        foreach (var name in Four) { Assert.NotNull(bed.Find(name)); }
        await bed.Settle();
    });

    [Fact]
    public Task Another_environment_is_said_once_and_the_right_one_can_be_opened_from_here() => Run("example", async (bed, _) =>
    {
        foreach (var name in Four) { Assert.Null(bed.Find(name)); }
        Assert.Single(bed.Texts(Plans(bed)).Split('\n'), "The environment that is open isn't one of the project's.");
        // Only when something answers there.
        Assert.Null(bed.Find("Open local"));
        await bed.Click(bed.Button("Start"));
        await ProjectChecks.Phase(bed, DevPhase.Running);
        await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
        await bed.Click(bed.Button("Open local"));
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "local", "local");
        Assert.Same(bed.Window.Project, bed.Window.Place);
        foreach (var name in Four) { Assert.NotNull(bed.Find(name)); }
    }, environment: DemoEnvironments.Staging, onlyLocal: true);

    [Fact]
    public Task Without_a_seed_only_another_plan_is_offered() => Run("seed-missing", async (bed, _) =>
    {
        Assert.Null(bed.Find(Seed));
        Assert.Null(bed.Find(Write));
        Assert.Null(bed.Find(Reset));
        Assert.NotNull(bed.Find(Other));
        // The last two have one line together.
        Assert.Equal(2, bed.Texts(Plans(bed)).Split('\n').Count(l => l == "The project has no seed."));
        await bed.Settle();
    });

    [Fact]
    public Task Without_a_cli_nothing_is_offered() => Run("no-cli", async (bed, _) =>
    {
        foreach (var name in Four) { Assert.Null(bed.Find(name)); }
        Assert.Contains("No aronia CLI was found", bed.Texts(Plans(bed)));
        await bed.Settle();
    });

    [Fact]
    public Task The_palette_has_them_without_shortcuts() => Run("example", async (bed, projects) =>
    {
        var commands = bed.Window.Commands.Where(c => c.Title is "Apply the seed" or "Apply another plan" or "Write into the seed" or "Reset the content").ToList();
        Assert.Equal(4, commands.Count);
        Assert.All(commands, c => { Assert.Null(c.Keys); Assert.Equal("Project", c.Group); Assert.True(c.CanRun); });
        await bed.Press(PhysicalKey.Digit1, Bed.Ctrl);
        bed.Window.Run("Reset the content");
        await bed.Until(() => Plans(bed).Review is not null, "the review");
        Assert.True(Plans(bed).IsEffectivelyVisible);
        Assert.True(Plans(bed).IsKeyboardFocusWithin);
        // A new one takes the place of the review before it.
        bed.Window.Run("Write into the seed");
        await bed.Until(() => projects.Made.Count == 2 && Plans(bed).Review is not null, "the second review");
        Assert.Equal([projects.Made[0]], projects.Left);
    });

    [Fact]
    public Task Nothing_runs_before_the_question_about_the_folder_is_answered() => Run("example", async (bed, projects) =>
    {
        foreach (var name in Four)
        {
            await bed.Click(bed.Button(name));
            Assert.True(bed.Window.Overlays.Open, name);
            await bed.Press(PhysicalKey.Escape);
            Assert.Equal(PlanStage.Rows, Plans(bed).Stage);
        }
        Assert.Empty(projects.Plans);
        Assert.Equal(0, bed.Pace.Count("check"));
        await bed.Click(bed.Button(Seed));
        await bed.Click(bed.Button("Run it"));
        await bed.Until(() => Plans(bed).Review is not null, "the review");
        Assert.Equal(Path.Combine("/projects/example", "seed", "plan.yaml"), projects.Plans.Single());
    }, settings: Settings.Load(null));

    [Fact]
    public Task A_plan_has_to_be_in_the_projects_folder() => Run("example", async (bed, projects) =>
    {
        await Reviewed(bed, Other);
        Assert.Equal("/projects/example/plans/spring.yaml", projects.Plans.Single());
        Assert.Contains(Path.Combine("plans", "spring.yaml"), bed.Texts(Plans(bed)));
        await bed.Click(bed.Button("Back"));
        foreach (var outside in (string?[])["/projects/example-2/plan.yaml", "/projects/example/../other/plan.yaml", null])
        {
            bed.Window.PickPlan = _ => Task.FromResult(outside);
            await bed.Click(bed.Button(Other));
            Assert.Equal(outside is null ? PlanStage.Rows : PlanStage.Outcome, Plans(bed).Stage);
            if (outside is not null) { Assert.Contains("/projects/example.", Plans(bed).Outcome!.Said); await bed.Click(bed.Button("Back")); }
        }
        Assert.Single(projects.Plans);
        projects.Balanced(1);
    });

    [Fact]
    public async Task A_link_in_the_folder_that_leads_out_is_outside()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var root = Directory.CreateTempSubdirectory("devtools-plan-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "elsewhere"));
            var project = Directory.CreateDirectory(Path.Combine(root.FullName, "example")).FullName;
            Directory.CreateSymbolicLink(Path.Combine(project, "out"), Path.Combine(root.FullName, "elsewhere"));
            Directory.CreateSymbolicLink(Path.Combine(root.FullName, "same"), project);
            var inside = typeof(PlanView).GetMethod("Inside", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            bool In(string path) => (bool)inside.Invoke(null, [Path.Combine(root.FullName, path), project])!;
            Assert.True(In("example/plan.yaml"));
            Assert.True(In("same/plan.yaml"));
            Assert.False(In("example/out/plan.yaml"));
            Assert.False(In("elsewhere/plan.yaml"));
        }
        finally { root.Delete(true); }
        await Task.CompletedTask;
    }

    // Elsewhere.

    private static Task Elsewhere(string folder, Uri environment, Func<Bed, Counting, Task> check, (int, int)? size = null) => Run(folder, check, environment: environment, size: size);

    private static async Task Name(Bed bed, string name)
    {
        Plans(bed).Review!.Name_!.Focus();
        await bed.Type(name);
        await bed.Rest(740);
    }

    private static Task Next(Bed bed, Review before) => bed.Until(() => Plans(bed).Review is { } r && r.Review != before, "the plan's own review");

    [Theory, InlineData("staging", 1280, 800), InlineData("production", 1280, 800), InlineData("staging", 760, 480), InlineData("production", 760, 480)]
    public Task Another_of_the_projects_environments_takes_plans_and_nothing_else(string name, int width, int height) => Elsewhere("example", name == "staging" ? DemoEnvironments.Staging : DemoEnvironments.Production, async (bed, _) =>
    {
        var text = bed.Texts(Plans(bed)).Split('\n');
        Assert.Contains(name, text);
        Assert.DoesNotContain("local", text);
        Assert.Contains(Plans(bed).GetVisualDescendants().OfType<Border>(), b => AutomationProperties.GetName(b)?.StartsWith($"{name}, {name}, ", StringComparison.Ordinal) == true);
        foreach (var on in (string[])[Seed, Other]) { Assert.NotNull(bed.Find(on)); }
        foreach (var off in (string[])[Write, Reset]) { Assert.Null(bed.Find(off)); }
        // Both have one line, which says why once.
        Assert.Contains("Write into the seed and reset the content", text);
        Assert.Single(text, "The environment that is open isn't the project's local one.");
        Assert.DoesNotContain("Deletes all content", bed.Texts(Plans(bed)));
        Assert.Contains(bed.Window.Commands, c => c.Title == "Apply the seed" && c.CanRun);
        Assert.DoesNotContain(bed.Window.Commands, c => c.Title == "Reset the content" && c.CanRun);
        await bed.Settle();
    }, (width, height));

    [Theory, InlineData("staging"), InlineData("production")]
    public Task Files_are_agreed_to_first_and_the_plan_by_itself(string name) => Elsewhere("files-missing", name == "staging" ? DemoEnvironments.Staging : DemoEnvironments.Production, async (bed, projects) =>
    {
        var real = name == "production";
        await Reviewed(bed, Other);
        var (page, files) = (Plans(bed).Review!, Plans(bed).Review!.Review);
        var text = bed.Texts(page);
        foreach (var told in (string[])["Nothing is sent yet.", Path.Combine("plans", "spring.yaml"), $"Trying the plan sends 3 files to {name} first", "24 MB in all.", "The plan itself and its texts are sent too.", "If you don't go on, the host removes them after a day.", "The plan has a review of its own after that."]) { Assert.Contains(told, text); }
        var rows = Assert.IsType<RecordsSection>(Assert.Single(page.Pane.Detail!.Sections)).Records;
        Assert.Equal(["4.8 MB", "18.2 MB", "962 kB"], rows.Select(r => r.Cells[1].Text));
        Assert.Equal($"Send 3 files to {name} and try the plan", AutomationProperties.GetName(page.Agree));
        // No key agrees to it.
        if (real) { await bed.Click(page.Agree); Assert.Empty(projects.Sent); await Name(bed, name); } else { Assert.Null(page.Name_); await bed.Rest(740); }
        foreach (var at in (Control[])[page.Pane.Sheet, page.Agree])
        {
            at.Focus(NavigationMethod.Directional);
            await bed.Press(PhysicalKey.Enter);
            Assert.StartsWith("No key agrees to this.", page.Why);
        }
        await bed.Press(PhysicalKey.Space);
        Assert.Empty(projects.Sent);

        bed.Pace.Hold.Add("upload");
        await bed.Click(page.Agree);
        await bed.Until(() => bed.Pace.Held == 1, "the sending");
        Assert.True(Plans(bed).Sending);
        Assert.Equal($"Sending 3 files to {name}", Plans(bed).Notice!.Heading);
        Assert.Contains("This can take up to half an hour.", Plans(bed).Said);
        Assert.Contains("If you stop it now: Some files may have been sent.", Plans(bed).Said);
        Assert.Matches(@"^for \d+ s$", Plans(bed).Time);
        // A key that was meant for something else doesn't end it, and nothing else begins.
        await bed.Press(PhysicalKey.Escape);
        Assert.True(Plans(bed).Sending);
        Assert.DoesNotContain(bed.Window.Commands, c => c.Title == "Apply the seed" && c.CanRun);
        bed.Pace.Release();
        await Next(bed, files);
        Assert.Equal([files], projects.Left);
        Assert.Equal([real ? name : null], projects.Sent);

        // The name isn't kept from the files.
        page = Plans(bed).Review!;
        Assert.Contains("3 files were sent to try the plan.", bed.Texts(page));
        Assert.Contains("In one changeset, which is published when the plan says so.", bed.Texts(page));
        Assert.Equal(real, page.Name_ is { Text: null or "" });
        await bed.Rest(740);
        await bed.Press(PhysicalKey.Enter);
        Assert.Empty(projects.Ran);
        if (real) { await bed.Click(page.Agree); Assert.Empty(projects.Ran); await Name(bed, name); }
        await bed.Click(page.Agree);
        await Ended(bed);
        Assert.Equal("Done", Plans(bed).Outcome!.Heading);
        projects.Balanced(2);
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task A_stop_or_a_failure_says_what_may_be_sent_and_sends_the_same_again(bool stop) => Elsewhere(stop ? "files-missing" : "files-stop", DemoEnvironments.Production, async (bed, projects) =>
    {
        await Reviewed(bed, Other);
        await Name(bed, "production");
        if (stop) { bed.Pace.Hold.Add("upload"); }
        await bed.Click(Plans(bed).Review!.Agree);
        if (stop)
        {
            await bed.Until(() => bed.Pace.Held == 1, "the sending");
            // The keyboard is on the way to stop it.
            await bed.Press(PhysicalKey.Enter);
            Assert.Equal("It is stopping.", Plans(bed).Said);
            Assert.Null(bed.Find("Stop"));
            bed.Pace.Hold.Clear();
            bed.Pace.Release();
        }
        await Ended(bed);
        var outcome = Plans(bed).Outcome!;
        Assert.Equal(stop ? "The plan wasn't tried" : "The plan can't be applied", outcome.Heading);
        Assert.Contains(stop ? "Sending the files to production was stopped." : "The connection closed while the files were sent.", outcome.Said);
        Assert.Contains("Nothing of the plan was applied. Some of the files may have been sent to production.", outcome.Said);
        Assert.DoesNotContain("Nothing was changed", outcome.Said);
        Assert.Empty(projects.Left);
        Assert.Equal("Send them to production again", AutomationProperties.GetName(outcome.Again!));
        await bed.Rest(740);
        outcome.Again!.Focus(NavigationMethod.Directional);
        await bed.Press(PhysicalKey.Enter);
        Assert.Single(projects.Sent);
        await bed.Click(outcome.Again);
        await Next(bed, projects.Made[0]);
        Assert.Equal(["production", "production"], projects.Sent);
        await bed.Press(PhysicalKey.Escape);
        projects.Balanced(2);
    });

    [Fact]
    public Task Files_whose_review_is_too_old_are_checked_again() => Elsewhere("files-stop", DemoEnvironments.Staging, async (bed, projects) =>
    {
        await Reviewed(bed, Seed);
        await Agree(bed);
        await Ended(bed);
        await bed.Rest(740);
        ReviewView.Clock = new Later();
        try { await bed.Click(Plans(bed).Outcome!.Again!); } finally { ReviewView.Clock = TimeProvider.System; }
        await bed.Until(() => projects.Made.Count == 2 && Plans(bed).Review is not null, "the new review");
        Assert.Single(projects.Sent);
        Assert.Equal(3, Plans(bed).Review!.Review.Sends.Count);
        Assert.Equal([projects.Made[0]], projects.Left);
    });

    [Theory, InlineData("environment"), InlineData("project"), InlineData("close")]
    public Task Leaving_while_files_are_sent(string how) => Run("files-missing", async (bed, projects) =>
    {
        var closed = false;
        bed.Window.Closed += (_, _) => closed = true;
        await Reviewed(bed, Other);
        bed.Pace.Hold.Add("upload");
        await Agree(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the sending");
        if (how == "environment")
        {
            bed.Window.Open(new("local", DemoEnvironments.Local, null, true));
            await bed.Until(() => bed.Window.Workspace?.Environment.Name == "local", "local");
            Assert.Equal(PlanStage.Rows, Plans(bed).Stage);
        }
        else if (how == "project")
        {
            bed.Window.OpenProject(ProjectChecks.Folder("example"));
            await bed.Until(() => bed.Window.Overlays.Open, "the card");
            Assert.Contains("Sending 3 files to staging. Wait until that has ended, or stop it", bed.Texts(bed.Window.Overlays));
            await bed.Press(PhysicalKey.Escape);
            await bed.Click(bed.Button("Stop"));
        }
        else { bed.Window.Close(); await bed.Settle(); Assert.False(closed); }
        bed.Pace.Release();
        if (how == "project") { await Ended(bed); await bed.Click(bed.Button("Back")); }
        if (how == "close") { await bed.Until(() => closed, "the end"); }
        await bed.Until(() => projects.Left.Count == 1, "the leaving");
        await bed.Settle();
        projects.Balanced(1);
        Assert.Empty(projects.Ran);
    }, settings: ProjectChecks.Trusting("files-missing", "example"), environment: DemoEnvironments.Staging);

    [Theory, InlineData("needs-approval"), InlineData("approval-late")]
    public Task What_needs_approval_is_checked_again_without_publishing(string folder) => Elsewhere(folder, DemoEnvironments.Staging, async (bed, projects) =>
    {
        var late = folder == "approval-late";
        await bed.Click(bed.Button(Other));
        if (late) { await bed.Until(() => Plans(bed).Review is not null, "the review"); await Agree(bed); }
        await Ended(bed);
        Assert.Contains("needs a person's approval", Plans(bed).Outcome!.Said);
        Assert.True(bed.Button("Check again without publishing").IsKeyboardFocusWithin);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Plans(bed).Review is not null, "the review");
        var text = bed.Texts(Plans(bed));
        Assert.Contains("Nothing is published, whatever the plan says. Its changeset stays open.", text);
        Assert.Contains("In one changeset, which stays open and isn't published.", text);
        Assert.DoesNotContain("the plan says so", text);
        // A review that ran out stays without publishing.
        ReviewView.Clock = new Later();
        try { await bed.Until(() => Plans(bed).Review!.RanOut, "the end of the review"); } finally { ReviewView.Clock = TimeProvider.System; }
        await bed.Click(bed.Button("Check again"));
        await bed.Until(() => Plans(bed).Review is { RanOut: false }, "the new review");
        Assert.Contains("Nothing is published", bed.Texts(Plans(bed)));
        await Agree(bed);
        await Ended(bed);
        Assert.Equal("Done", Plans(bed).Outcome!.Heading);
        projects.Balanced(late ? 3 : 2);
    });

    [Theory, InlineData("The plan was published all the same."), InlineData("The plan was applied as Jon Sample, and not as Ines Moe.")]
    public Task What_was_done_against_the_review_is_no_plain_success(string says) => Run("example", async (bed, projects) =>
    {
        var closed = false;
        bed.Window.Closed += (_, _) => closed = true;
        await Reviewed(bed, Other);
        bed.Pace.Hold.Add("run:plan");
        await Agree(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the plan");
        bed.Window.Close();
        bed.Pace.Release();
        await Ended(bed);
        await bed.Settle();
        // The window stays, or nobody would learn of it.
        Assert.False(closed);
        Assert.Equal("It was done, but not as the review said", Plans(bed).Outcome!.Heading);
        Assert.StartsWith(says, Plans(bed).Outcome!.Said);
        await bed.Shot("against-staging-1280", "plans");
        projects.Balanced(1);
    }, environment: DemoEnvironments.Staging, answers: o => o is Outcome.Done d ? d with { Answer = d.Answer with { State = new(says, Tone: Tone.Bad) } } : o);

    [Theory, InlineData(false), InlineData(true)]
    public Task A_dry_run_that_was_none_is_told_and_leaves_nothing_to_send_again(bool sending) => Elsewhere(sending ? "files-missing" : "example", DemoEnvironments.Staging, async (bed, projects) =>
    {
        DevToolsException real = new(Failure.Unexpected, "The host didn't say that this was a dry run, so the plan may have been applied.", "Look at the content before you try again.") { MayHaveRun = true };
        if (sending) { await Reviewed(bed, Other); projects.Fails = real; await Agree(bed); } else { projects.Fails = real; await bed.Click(bed.Button(Other)); }
        await Ended(bed);
        Assert.Equal("The check may itself have been carried out", Plans(bed).Outcome!.Heading);
        Assert.DoesNotContain("Nothing", Plans(bed).Outcome!.Said);
        Assert.Null(Plans(bed).Outcome!.Again);
        projects.Balanced(sending ? 1 : 0);
    });

    [Theory, InlineData("local"), InlineData("staging")]
    public Task Only_on_this_machine_a_terminal_is_the_advice(string name) => Run("example", async (bed, projects) =>
    {
        projects.Fails = new(Failure.Unexpected, "aronia apply took too long, so it was ended.", "Run it in a terminal to see where it stops.");
        await bed.Click(bed.Button(Seed));
        await Ended(bed);
        Assert.Contains("took too long", Plans(bed).Outcome!.Said);
        Assert.Equal(name == "local", Plans(bed).Outcome!.Said.Contains("terminal", StringComparison.Ordinal));
    }, environment: name == "local" ? DemoEnvironments.Local : DemoEnvironments.Staging);

    [Fact]
    public Task Another_person_in_the_cli_is_told_with_the_command_to_copy() => Elsewhere("other-person", DemoEnvironments.Staging, async (bed, projects) =>
    {
        await bed.Click(bed.Button(Seed));
        await Ended(bed);
        Assert.Contains("as Jon Sample", Plans(bed).Outcome!.Said);
        Assert.True(bed.Button("Copy the command").IsKeyboardFocusWithin);
        await bed.Press(PhysicalKey.Enter);
        Assert.Equal("dotnet aronia login --env staging", bed.Clipboard);
        Assert.NotNull(bed.Find("Check again"));
        projects.Balanced(0);
    });

    // Checking.

    [Fact]
    public Task A_check_says_what_and_for_how_long_and_can_be_stopped() => Run("example", async (bed, projects) =>
    {
        bed.Pace.Hold.Add("check");
        await bed.Click(bed.Button(Seed));
        Assert.Equal(PlanStage.Checking, Plans(bed).Stage);
        Assert.Equal("Checking the seed in local", Plans(bed).Notice!.Heading);
        Assert.Matches(@"^for \d+ s$", Plans(bed).Time);
        // One at a time.
        Assert.DoesNotContain(bed.Window.Commands, c => c.Title == "Reset the content" && c.CanRun);
        await bed.Click(bed.Button("Stop"));
        Assert.Equal(PlanStage.Rows, Plans(bed).Stage);
        // The answer comes all the same, and is given back.
        bed.Pace.Release();
        await bed.Until(() => projects.Left.Count == 1, "the leaving");
        Assert.Equal(PlanStage.Rows, Plans(bed).Stage);
        projects.Balanced(1);
        Assert.Empty(projects.Ran);
    });

    [Fact]
    public Task Escape_stops_a_check_and_leaves_a_review() => Run("example", async (bed, projects) =>
    {
        bed.Pace.Hold.Add("check");
        await bed.Click(bed.Button(Write));
        await bed.Press(PhysicalKey.Escape);
        Assert.Equal(PlanStage.Rows, Plans(bed).Stage);
        bed.Pace.Hold.Clear();
        bed.Pace.Release();
        await Reviewed(bed, Write);
        await bed.Press(PhysicalKey.Escape);
        Assert.Equal(PlanStage.Rows, Plans(bed).Stage);
        Assert.True(Plans(bed).IsKeyboardFocusWithin);
        await bed.Until(() => projects.Left.Count == 2, "the leaving");
        projects.Balanced(2);
    });

    [Fact]
    public Task A_seed_with_errors_shows_them_with_their_places() => Run("seed-broken", async (bed, projects) =>
    {
        foreach (var name in (string[])[Seed, Reset])
        {
            await bed.Click(bed.Button(name));
            await Ended(bed);
            Assert.Equal(name == Seed ? "The seed can't be applied" : "The content can't be reset", Plans(bed).Outcome!.Heading);
            var errors = Assert.IsType<RecordsSection>(Assert.Single(Plans(bed).Outcome!.Pane!.Detail!.Sections));
            Assert.Equal(40, errors.Records.Count);
            Assert.Equal("/steps/0/fields/heading", errors.Records[0].Cells[0].Text);
            await bed.Click(bed.Button("Back"));
        }
        projects.Balanced(0);
    });

    [Fact]
    public Task A_reset_without_admin_rights_offers_the_sign_in() => Run("reset-admin", async (bed, projects) =>
    {
        await bed.Click(bed.Button(Reset));
        await Ended(bed);
        await bed.Click(bed.Button("Sign in with admin rights"));
        Assert.True(bed.Window.Overlays.Open);
        await bed.Click(bed.Button("Continue"));
        await bed.Until(() => bed.Window.Workspace is not null && Plans(bed).Stage == PlanStage.Rows && bed.Find(Reset) is not null, "the rows again");
        Assert.Same(bed.Window.Project, bed.Window.Place);
        projects.Balanced(0);
    });

    // The reviews.

    [Theory]
    [InlineData("example", Seed, "Apply the plan", true), InlineData("example", Write, "Write 3 files", false), InlineData("example", Reset, "Delete the content and apply the seed", false)]
    [InlineData("plan-deletes", Other, "Apply the plan", false), InlineData("plan-large", Other, "Apply the plan", false), InlineData("seed-differs", Write, "Write 1 file", false)]
    public Task The_button_says_what_it_does_and_the_consent_decides_the_key(string folder, string button, string label, bool enter) => Run(folder, async (bed, projects) =>
    {
        await Reviewed(bed, button);
        var review = Plans(bed).Review!;
        Assert.Equal(label, AutomationProperties.GetName(review.Agree));
        Assert.Equal(enter ? Consent.Enter : Consent.Click, review.Review.Consent);
        var text = bed.Texts(review);
        Assert.Contains(enter ? "Enter or a click does it." : "Only a click does it.", text);
        Assert.DoesNotContain("The input that is sent", text);
        Assert.Null(bed.Find("Change the input"));
        Assert.NotNull(bed.Find("Back"));
        if (button == Write) { await bed.Until(() => bed.Texts(review).Contains(Path.GetDirectoryName($"/projects/{folder}/seed/plan.yaml")!), "where it writes"); }
        await bed.Rest(740);
        await bed.Press(PhysicalKey.Enter);
        if (enter) { await Ended(bed); Assert.Single(projects.Ran); return; }
        Assert.Equal("No key agrees to this. Click the button.", review.Why);
        Assert.Empty(projects.Ran);
        await bed.Click(review.Agree);
        await Ended(bed);
        Assert.Single(projects.Ran);
        projects.Balanced(1);
    });

    [Fact]
    public Task What_could_not_be_tried_stands_beside_the_button() => Run("plan-large", async (bed, _) =>
    {
        await Reviewed(bed, Seed);
        Assert.Contains("The plan is too large to try. Its form was checked, and not what it does to the content.", bed.Texts(Plans(bed)));
        await Agree(bed);
        await Ended(bed);
        Assert.Equal("The host has started it", Plans(bed).Outcome!.Heading);
        await bed.Click(bed.Button("See how it goes"));
        await bed.Until(() => bed.Window.Place == bed.Ops && bed.Ops.Work?.Operation.Name == "runs.get" || bed.Window.Message.Contains("runs.get"), "the run");
    });

    [Theory, InlineData(Seed, "This plan changes nothing."), InlineData(Write, "The seed already says this.")]
    public Task What_changes_nothing_can_only_be_left(string button, string says) => Run("plan-same", async (bed, projects) =>
    {
        await Reviewed(bed, button);
        Assert.Contains(says, bed.Texts(Plans(bed)));
        Assert.False(Plans(bed).Review!.Agree.IsEffectivelyVisible);
        await bed.Rest(740);
        await bed.Press(PhysicalKey.Enter);
        Assert.Empty(projects.Ran);
        await bed.Click(bed.Button("Back"));
        Assert.Equal(PlanStage.Rows, Plans(bed).Stage);
        projects.Balanced(1);
    });

    [Fact]
    public Task A_double_click_and_a_held_key_agree_to_nothing() => Run("example", async (bed, projects) =>
    {
        await Reviewed(bed, Reset);
        await bed.Click(Plans(bed).Review!.Agree, 20, 10, times: 2);
        Assert.Empty(projects.Ran);
        await bed.Click(bed.Button("Back"));
        // A key that went down before the review came, and only repeats.
        bed.Pace.Hold.Add("check");
        bed.Button(Seed).Focus(NavigationMethod.Directional);
        bed.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await bed.Settle();
        bed.Pace.Release();
        await bed.Until(() => Plans(bed).Review is not null, "the review");
        await bed.Rest(740);
        for (var i = 0; i < 5; i++) { bed.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None); }
        await bed.Settle();
        Assert.Empty(projects.Ran);
        bed.Window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        // The second click of a pair doesn't count after the pause either.
        await bed.Click(bed.Button("Back"));
        projects.Balanced(2);
    });

    [Fact]
    public Task A_review_that_ran_out_is_checked_again_and_given_back() => Run("example", async (bed, projects) =>
    {
        await Reviewed(bed, Reset);
        ReviewView.Clock = new Later();
        try
        {
            await bed.Until(() => Plans(bed).Review!.RanOut, "the end of the review");
            Assert.False(Plans(bed).Review!.Agree.IsEffectivelyVisible);
        }
        finally { ReviewView.Clock = TimeProvider.System; }
        await bed.Click(bed.Button("Check again"));
        await bed.Until(() => projects.Made.Count == 2 && Plans(bed).Review is { RanOut: false }, "the new review");
        Assert.Equal([projects.Made[0]], projects.Left);
    });

    private sealed class Later : TimeProvider { public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddMinutes(11); }

    // Lines.

    [Fact]
    public Task A_file_shows_the_lines_that_go_and_come() => Run("example", async (bed, _) =>
    {
        await Reviewed(bed, Write);
        var said = string.Join('\n', Plans(bed).GetVisualDescendants().OfType<LineRows>().Select(r => AutomationProperties.GetName(r)));
        Assert.Contains("Removed line 12:       title: Hello\nNew line 12:       title: Hello and welcome", said);
        Assert.Contains("3 removed, 8 new", bed.Texts(Plans(bed)));
        await bed.Click(bed.Button("Copy the changed lines of texts/about.md"));
        Assert.Equal("- We write about gardens.\n+ We write about gardens and parks.", bed.Clipboard);
    });

    [Fact]
    public Task Ten_thousand_changed_lines_are_drawn_fast() => Run("seed-differs", async (bed, _) =>
    {
        await Reviewed(bed, Write);
        var sheet = Plans(bed).Review!.Pane.Sheet;
        Assert.Contains("10,000 removed, 10,000 new", bed.Texts(Plans(bed)));
        List<double> frames = [];
        for (var i = 0; i < 300; i++)
        {
            // A few lines at a time, and then from one end to the other.
            if (i < 150) { sheet.ScrollBy(170); } else { sheet.ScrollTo(20_000 * LineRows.RowSize * (i * 37 % 150) / 150); }
            // What this page costs: its layout and its drawing. Making pixels of a window takes as long for any page, and longest without a graphics card.
            var from = Stopwatch.GetTimestamp();
            bed.Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            frames.Add(Stopwatch.GetElapsedTime(from).TotalMilliseconds);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Assert.InRange(sheet.GetVisualDescendants().OfType<LineRows>().Count(), 1, 12);
        }
        frames.Sort();
        TestContext.Current.TestOutputHelper?.WriteLine($"median {frames[150]:0.00} ms, p95 {frames[285]:0.00} ms, worst {frames[^1]:0.00} ms");
        Assert.True(frames[150] < 4, $"The median frame took {frames[150]:0.00} ms.");
    });

    [Fact]
    public void Pieces_have_every_line_once()
    {
        List<ChangedLine> lines = [.. Enumerable.Range(1, 1000).Select(i => new ChangedLine(i % 2 == 0, i, new string('x', i % 7 == 0 ? 9000 : i % 90)))];
        var next = 0;
        foreach (var (from, to) in LineRows.Pieces(lines)) { Assert.Equal(next, from); Assert.InRange(to, from + 1, from + 16); next = to; }
        Assert.Equal(1000, next);
        Assert.Empty(LineRows.Pieces([]));
    }

    // Running.

    [Fact]
    public Task A_reset_says_its_steps_and_what_stopping_means_now() => Run("example", async (bed, projects) =>
    {
        await Reviewed(bed, Reset);
        bed.Pace.Hold.UnionWith(["run:files", "run:reset", "run:seed"]);
        await Agree(bed);
        await bed.Until(() => Plans(bed).Said.Contains("Looking whether"), "the first step");
        Assert.Equal("Resetting the content of local", Plans(bed).Notice!.Heading);
        Assert.Contains("If you stop it now: Nothing is changed yet", Plans(bed).Said);
        bed.Pace.Release("files");
        await bed.Until(() => Plans(bed).Said.Contains("Deleting all content in local."), "the reset");
        Assert.Contains("then the seed isn't applied", Plans(bed).Said);
        bed.Pace.Release("reset");
        await bed.Until(() => Plans(bed).Said.Contains("Applying the seed to local."), "the seed");
        // No key leaves it.
        await bed.Press(PhysicalKey.Escape);
        Assert.True(Plans(bed).Running);
        bed.Pace.Release("seed");
        await Ended(bed);
        Assert.Equal("Done", Plans(bed).Outcome!.Heading);
        projects.Balanced(1);
    });

    [Theory]
    [InlineData("files", "Nothing was changed", false)]
    [InlineData("reset", "The content was deleted, and the seed wasn't applied", true)]
    [InlineData("seed", "It may have been carried out", false)]
    public Task Stopping_says_how_far_it_came(string at, string heading, bool gone) => Run("example", async (bed, projects) =>
    {
        await Reviewed(bed, Reset);
        bed.Pace.Hold.Add("run:" + at);
        await Agree(bed);
        await bed.Until(() => bed.Pace.Held == 1, at);
        await bed.Click(bed.Button("Stop"));
        Assert.Contains("It is stopping.", Plans(bed).Said);
        Assert.Null(bed.Find("Stop"));
        bed.Pace.Release();
        await Ended(bed);
        Assert.Equal(heading, Plans(bed).Outcome!.Heading);
        Assert.Equal(gone, bed.Find("Apply the seed") is not null);
        if (at == "seed") { Assert.Empty(projects.Left); await bed.Click(bed.Button("Back")); }
        projects.Balanced(1);
    });

    [Fact]
    public Task A_seed_that_fails_after_the_reset_is_said_first_and_can_be_checked_again() => Run("reset-half", async (bed, projects) =>
    {
        await Reviewed(bed, Reset);
        await Agree(bed);
        await Ended(bed);
        var outcome = Plans(bed).Outcome!;
        Assert.Equal("The content was deleted, and the seed wasn't applied", outcome.Heading);
        Assert.DoesNotContain("othing was changed", bed.Texts(outcome));
        Assert.Contains("steps/7/fields/route: The route '/about' is used by step 3 too.", outcome.Said);
        projects.Balanced(1);
        await bed.Click(bed.Button("Apply the seed"));
        await bed.Until(() => Plans(bed).Review is not null, "the review of the seed");
        // A check, and no real call.
        Assert.Equal(ProjectWork.ApplyPlan, Plans(bed).Review!.Review.Work);
        Assert.Single(projects.Ran);
    });

    [Fact]
    public Task A_reset_without_an_answer_is_asked_again_with_the_same_review() => Run("reset-lost", async (bed, projects) =>
    {
        await Reviewed(bed, Reset);
        await Agree(bed);
        await Ended(bed);
        Assert.Equal("It may have been carried out", Plans(bed).Outcome!.Heading);
        Assert.Empty(projects.Left);
        await bed.Rest(740);
        await bed.Click(Plans(bed).Outcome!.Again!);
        await bed.Until(() => Plans(bed).Outcome is { Again: null }, "the second answer");
        Assert.Equal("Done", Plans(bed).Outcome!.Heading);
        Assert.Same(projects.Ran[0], projects.Ran[1]);
        projects.Balanced(1);
        // What is done leaves no doubt about the next one.
        await bed.Click(bed.Button("Back"));
        await Reviewed(bed, Reset);
        Assert.DoesNotContain("had no answer", bed.Texts(Plans(bed)));
    });

    [Fact]
    public Task A_review_after_an_unknown_one_says_so() => Run("reset-lost", async (bed, projects) =>
    {
        await Reviewed(bed, Reset);
        await Agree(bed);
        await Ended(bed);
        await bed.Click(bed.Button("Back"));
        projects.Balanced(1);
        await Reviewed(bed, Reset);
        Assert.Contains("An earlier \"Reset the content\" from here had no answer", bed.Texts(Plans(bed)));
    });

    [Theory, InlineData(Seed), InlineData(Write), InlineData(Reset)]
    public Task Files_that_changed_end_the_review(string button) => Run("files-changed", async (bed, projects) =>
    {
        await Reviewed(bed, button);
        await Agree(bed);
        await Ended(bed);
        Assert.Equal("The review no longer holds, and nothing was changed", Plans(bed).Outcome!.Heading);
        Assert.DoesNotContain("input", Plans(bed).Outcome!.Said);
        projects.Balanced(1);
        await bed.Rest(740);
        await bed.Click(Plans(bed).Outcome!.Again!);
        await bed.Until(() => Plans(bed).Review is not null, "the new review");
        Assert.Equal(2, projects.Made.Count);
    });

    [Theory, InlineData(Seed, true), InlineData(Reset, true), InlineData(Write, false)]
    public Task The_open_places_read_again_after_the_host_was_changed(string button, bool again) => Run("example", async (bed, _) =>
    {
        await Reviewed(bed, button);
        await Agree(bed);
        await Ended(bed);
        if (button == Write) { Assert.Equal("3 files were written", Plans(bed).Outcome!.Heading); }
        Assert.Equal(0, bed.Pace.Count("refresh"));
        await bed.Press(PhysicalKey.Digit1, Bed.Alt);
        await bed.Settle();
        Assert.Equal(again ? 1 : 0, bed.Pace.Count("refresh"));
    });

    // Leaving.

    [Theory, InlineData("review"), InlineData("check"), InlineData("run")]
    public Task Another_environment_ends_what_is_open(string stage) => Run("example", async (bed, projects) =>
    {
        if (stage == "check") { bed.Pace.Hold.Add("check"); await bed.Click(bed.Button(Reset)); } else { await Reviewed(bed, Reset); }
        if (stage == "run") { bed.Pace.Hold.Add("run:reset"); await Agree(bed); await bed.Until(() => bed.Pace.Held == 1, "the reset"); }
        bed.Window.Open(new("staging", DemoEnvironments.Staging, null, true));
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "staging");
        if (stage != "run") { Assert.Equal(PlanStage.Rows, Plans(bed).Stage); Assert.Null(bed.Find(Reset)); }
        else { Assert.Empty(projects.Left); Assert.Contains("Another environment was opened", Plans(bed).Said); }
        bed.Pace.Release();
        await bed.Until(() => projects.Left.Count == 1, "the leaving");
        if (stage == "run")
        {
            // What became of it is told all the same.
            await Ended(bed);
            Assert.Equal("The content was deleted, and the seed wasn't applied", Plans(bed).Outcome!.Heading);
            await bed.Click(bed.Button("Apply the seed"));
            Assert.Equal(PlanStage.Rows, Plans(bed).Stage);
        }
        projects.Balanced(1);
    });

    [Fact]
    public Task Another_project_leaves_a_review_and_waits_for_a_run() => Run("example", async (bed, projects) =>
    {
        await Reviewed(bed, Seed);
        await ProjectChecks.Open(bed, "plan-same");
        projects.Balanced(1);
        await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
        Assert.Equal(PlanStage.Rows, Plans(bed).Stage);
        await ProjectChecks.Open(bed, "example");
        await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
        await Reviewed(bed, Reset);
        bed.Pace.Hold.Add("run:reset");
        await Agree(bed);
        bed.Window.OpenProject(ProjectChecks.Folder("plan-same"));
        await bed.Until(() => bed.Window.Overlays.Open, "the card");
        Assert.Equal("example", bed.Window.Project.Project!.Name);
        Assert.Contains("Resetting the content of local. Wait until that has ended", bed.Texts(bed.Window.Overlays));
        await bed.Press(PhysicalKey.Escape);
        bed.Pace.Release();
        await Ended(bed);
        Assert.Equal("Done", Plans(bed).Outcome!.Heading);
    }, settings: ProjectChecks.Trusting("example", "plan-same"));

    [Fact]
    public Task The_project_is_not_stopped_during_a_run() => Run("example", async (bed, _) =>
    {
        await bed.Click(bed.Button("Start"));
        await ProjectChecks.Phase(bed, DevPhase.Running);
        await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
        await Reviewed(bed, Reset);
        bed.Pace.Hold.Add("run:reset");
        await Agree(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the reset");
        Assert.Contains("The project can't be stopped now. Resetting the content of local.", bed.Window.Project.Detail);
        Assert.DoesNotContain(bed.Window.Project.Head.GetVisualDescendants().OfType<Tap>(), t => AutomationProperties.GetName(t) == "Stop" && t.IsEffectivelyVisible);
        await bed.Press(PhysicalKey.X, Bed.Ctrl | Bed.Shift);
        Assert.Equal(DevPhase.Running, bed.Window.Project.State.Phase);
        Assert.Equal(0, bed.Pace.Count("stop"));
        bed.Pace.Release();
        await Ended(bed);
        await bed.Press(PhysicalKey.X, Bed.Ctrl | Bed.Shift);
        await ProjectChecks.Phase(bed, DevPhase.Stopped);
    });

    [Theory]
    [InlineData("check", 1), InlineData("review", 1)]
    [InlineData("files", 1), InlineData("reset", 1), InlineData("seed", 1), InlineData("files", 2), InlineData("reset", 2), InlineData("seed", 2)]
    public Task Closing_waits_for_a_real_run_and_then_stops_the_project(string at, int times) => Run("example", async (bed, projects) =>
    {
        var closed = false;
        bed.Window.Closed += (_, _) => closed = true;
        await bed.Click(bed.Button("Start"));
        await ProjectChecks.Phase(bed, DevPhase.Running);
        await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
        if (at == "check") { bed.Pace.Hold.Add("check"); await bed.Click(bed.Button(Reset)); } else { await Reviewed(bed, Reset); }
        var real = at is not ("check" or "review");
        if (real)
        {
            bed.Pace.Hold.Add("run:" + at);
            await Agree(bed);
            await bed.Until(() => bed.Pace.Held == 1, at);
            await bed.Press(PhysicalKey.Digit1, Bed.Alt);
        }
        bed.Window.Close();
        await bed.Settle();
        if (real)
        {
            Assert.False(closed);
            Assert.Same(bed.Window.Project, bed.Window.Place);
            Assert.True(Plans(bed).IsEffectivelyVisible);
            Assert.Contains("The window closes when this is done. Close it again to stop it.", Plans(bed).Said);
            Assert.Equal(0, bed.Pace.Count("stop"));
            if (times == 2)
            {
                bed.Window.Close();
                await bed.Settle();
                Assert.False(bed.Window.Overlays.Open);
                Assert.Contains("It is stopping.", Plans(bed).Said);
            }
        }
        // One that answers nothing doesn't keep the window for long.
        if (times == 1 || at != "seed") { bed.Pace.Release(); }
        await bed.Until(() => closed, "the end");
        Assert.Equal(1, bed.Pace.Count("stop"));
        Assert.Equal(DevPhase.Stopped, bed.Window.Project.State.Phase);
        bed.Pace.Release();
        await bed.Until(() => projects.Left.Count == 1, "the leaving");
        projects.Balanced(1);
    });

    [Fact]
    public Task Closing_stays_when_the_run_was_not_whole() => Run("reset-half", async (bed, projects) =>
    {
        var closed = false;
        bed.Window.Closed += (_, _) => closed = true;
        await Reviewed(bed, Reset);
        bed.Pace.Hold.Add("run:seed");
        await Agree(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the seed");
        bed.Window.Close();
        await bed.Settle();
        bed.Pace.Release();
        await Ended(bed);
        await bed.Settle();
        Assert.False(closed);
        Assert.Contains("The content was deleted", Plans(bed).Outcome!.Heading);
        Assert.Contains("Close the window again", bed.Window.Message);
        bed.Window.Close();
        await bed.Settle();
        Assert.True(closed);
        projects.Balanced(1);
    });

    // Keys and names.

    [Fact]
    public Task The_keyboard_reaches_everything_and_all_of_it_has_a_name() => Run("example", async (bed, _) =>
    {
        async Task<HashSet<string>> Tabbed()
        {
            HashSet<string> seen = [];
            for (var i = 0; i < 45; i++)
            {
                await bed.Press(PhysicalKey.Tab);
                if (bed.Window.FocusManager!.GetFocusedElement() is Control c) { Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(c)), c.ToString()); seen.Add(AutomationProperties.GetName(c)!); }
            }
            return seen;
        }
        Assert.True(Plans(bed).IsKeyboardFocusWithin);
        Assert.Superset(Four.ToHashSet(), await Tabbed());
        bed.Button(Write).Focus(NavigationMethod.Directional);
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => Plans(bed).Review is not null, "the review");
        Assert.True(Plans(bed).IsKeyboardFocusWithin);
        Assert.Equal("Review of \"Write into the seed\" in local, development", AutomationProperties.GetName(Plans(bed).Review!));
        Assert.Superset(new HashSet<string> { "Write 3 files", "Back", "Details" }, await Tabbed());
        await bed.Press(PhysicalKey.F1);
        Assert.Contains("Show what can be done with the content", bed.Texts(bed.Window.Overlays));
        var keys = bed.Window.Commands.Where(c => c.Run is not null && c.Keys is not null && c.Group != "Places").SelectMany(c => c.Keys!.Split(", ")).ToList();
        Assert.Single(keys, k => k == "Ctrl+3");
    });

    // Pictures, to be looked at.

    [Theory, InlineData(1280, 800, false), InlineData(1280, 800, true), InlineData(760, 480, false), InlineData(760, 480, true)]
    public Task Pictures(int width, int height, bool dark)
    {
        var settings = ProjectChecks.Trusting("example", "plan-large", "plan-same", "plan-deletes", "seed-broken", "seed-missing", "seed-differs", "reset-half", "reset-lost", "reset-admin", "files-changed");
        settings.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light;
        var end = $"-{width}{(dark ? "-dark" : "")}";
        return TestApp.Run(async bed =>
        {
            bed.Window.PickPlan = f => Task.FromResult<string?>(f + "/plans/spring.yaml");
            await bed.Ready();
            async Task Fresh(string folder) { await ProjectChecks.Open(bed, folder); await bed.Press(PhysicalKey.Digit3, Bed.Ctrl); if (Plans(bed).Stage != PlanStage.Rows) { await bed.Click(bed.Button("Back")); } }
            await Fresh("example");
            await bed.Shot("plan-rows" + end);
            foreach (var (folder, button, name) in ((string, string, string)[])[("example", Seed, "seed"), ("example", Write, "write"), ("example", Reset, "reset"), ("plan-deletes", Other, "deletes"), ("plan-large", Other, "large"), ("plan-same", Seed, "same"), ("seed-differs", Write, "differs")])
            {
                await Fresh(folder);
                await Reviewed(bed, button);
                await bed.Rest(740);
                await bed.Shot($"plan-review-{name}{end}");
            }
            await Fresh("example");
            bed.Pace.Hold.Add("check");
            await Choose(bed, Reset);
            await bed.Shot("plan-checking" + end);
            bed.Pace.Hold.Clear();
            bed.Pace.Release();
            await bed.Until(() => Plans(bed).Review is not null, "the review");
            bed.Pace.Hold.Add("run:reset");
            await Agree(bed);
            await bed.Until(() => bed.Pace.Held == 1, "the reset");
            await bed.Shot("plan-running" + end);
            bed.Pace.Hold.Clear();
            bed.Pace.Release();
            await Ended(bed);
            await bed.Shot("plan-done" + end);
            foreach (var (folder, button, name) in ((string, string, string)[])[("example", Write, "written"), ("plan-large", Seed, "started"), ("reset-half", Reset, "half"), ("reset-lost", Reset, "lost"), ("files-changed", Seed, "stale")])
            {
                await Fresh(folder);
                await Reviewed(bed, button);
                await Agree(bed);
                await Ended(bed);
                await bed.Rest(740);
                await bed.Shot($"plan-{name}{end}");
            }
            foreach (var (folder, button) in ((string, string)[])[("seed-broken", Seed), ("reset-admin", Reset)])
            {
                await Fresh(folder);
                await Choose(bed, button);
                await Ended(bed);
                await bed.Shot($"plan-{folder}{end}");
            }
            await Fresh("seed-missing");
            await bed.Shot("plan-seed-missing" + end);
            await Fresh("example");
            await bed.Click(bed.Button("Start"));
            await ProjectChecks.Phase(bed, DevPhase.Running);
            await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
            bed.Window.Open(new("staging", DemoEnvironments.Staging, null, true));
            await bed.Until(() => bed.Window.Workspace?.Environment.Name == "staging", "staging");
            await bed.Shot("plan-staging" + end);
        }, settings: settings, size: (width, height));
    }

    [Theory, InlineData(1280, 800, false), InlineData(1280, 800, true), InlineData(760, 480, false), InlineData(760, 480, true)]
    public async Task Pictures_of_plans_elsewhere(int width, int height, bool dark)
    {
        foreach (var name in (string[])["staging", "production"])
        {
            var settings = ProjectChecks.Trusting("example", "files-missing", "files-stop", "needs-approval", "other-person");
            settings.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light;
            var end = $"-{name}-{width}{(dark ? "-dark" : "")}";
            await TestApp.Run(async bed =>
            {
                bed.Window.PickPlan = f => Task.FromResult<string?>(f + "/plans/spring.yaml");
                await bed.Ready();
                async Task Fresh(string folder) { await ProjectChecks.Open(bed, folder); await bed.Press(PhysicalKey.Digit3, Bed.Ctrl); }
                Task Shot(string what) { bed.Window.MouseMove(new Point(1, 1)); return bed.Shot(what + end, "plans"); }
                await Fresh("example");
                await Shot("rows");
                await Fresh("files-missing");
                await Reviewed(bed, Other);
                await bed.Rest(740);
                await Shot("files");
                var files = Plans(bed).Review!.Review;
                if (name == "production") { await Name(bed, name); }
                bed.Pace.Hold.Add("upload");
                await bed.Click(Plans(bed).Review!.Agree);
                await bed.Until(() => bed.Pace.Held == 1, "the sending");
                await Shot("sending");
                bed.Pace.Hold.Clear();
                bed.Pace.Release();
                await Next(bed, files);
                await bed.Rest(740);
                await Shot("plan");
                await Fresh("files-stop");
                await Reviewed(bed, Other);
                if (name == "production") { await Name(bed, name); }
                await Agree(bed);
                await Ended(bed);
                await bed.Rest(740);
                await Shot("broken");
                foreach (var folder in (string[])["needs-approval", "other-person"])
                {
                    await Fresh(folder);
                    await bed.Click(bed.Button(Other));
                    await Ended(bed);
                    await Shot(folder);
                    if (folder == "other-person") { continue; }
                    await bed.Click(bed.Button("Check again without publishing"));
                    await bed.Until(() => Plans(bed).Review is not null, "the review");
                    await bed.Rest(740);
                    await Shot("unpublished");
                }
            }, settings: settings, environment: name == "staging" ? DemoEnvironments.Staging : DemoEnvironments.Production, size: (width, height));
        }
    }
}
