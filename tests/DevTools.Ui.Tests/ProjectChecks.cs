using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>The project's place, over the made-up project.</summary>
public class ProjectChecks
{
    internal static string Folder(string name) => "/projects/" + name;

    /// <summary>Settings of a person who has said yes to these folders.</summary>
    internal static Settings Trusting(params string[] names) { var s = Settings.Load(null); foreach (var n in names) { s.Trust(Folder(n)); } return s; }

    internal static async Task Open(Bed bed, string name)
    {
        bed.Window.OpenProject(Folder(name));
        await bed.Until(() => bed.Window.Project.Project?.Name == name && bed.Window.Place == bed.Window.Project, name);
    }

    internal static Task Phase(Bed bed, DevPhase phase) => bed.Until(() => bed.Window.Project.State.Phase == phase, phase.ToString());

    internal static async Task Start(Bed bed, string name, DevPhase until)
    {
        await Open(bed, name);
        await bed.Click(bed.Button("Start"));
        await Phase(bed, until);
    }

    private static string[] Buttons(Bed bed) => [.. bed.Window.Project.Head.GetVisualDescendants().OfType<Tap>().Where(t => t.IsEffectivelyVisible).Select(t => AutomationProperties.GetName(t)!).Where(n => n != "Other projects")];

    private sealed class Hands : TimeProvider, IDisposable
    {
        public TimeSpan Ahead { get; set; }
        public Hands() => ProjectPlace.Clock = this;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
        public void Dispose() => ProjectPlace.Clock = System;
    }

    /// <summary>The demo's projects, where only some folders have one.</summary>
    private sealed class SomeProjects(IProjects inner, Func<string, string?> find) : IProjects
    {
        public List<string> Asked { get; } = [];
        public List<string> Trusted { get; } = [];
        public Task<Project> OpenAsync(string folder, CancellationToken ct)
        {
            lock (Asked) { Asked.Add(folder); }
            return find(folder) is { } found ? inner.OpenAsync(found, ct) : throw new DevToolsException(Failure.NotFound, $"There is no aronia.json in {folder} or above it.");
        }
        public void Trust(Project project) => Trusted.Add(project.Folder);
        public IDevRun Dev(Project project) => inner.Dev(project);
        public Task<SetupReport> CheckSetupAsync(Project project, EnvironmentRef environment, CancellationToken ct) => inner.CheckSetupAsync(project, environment, ct);
        public string? WhyNot(Project project, IWorkspace? workspace, ProjectWork work) => inner.WhyNot(project, workspace, work);
        public Task<Review> CheckAsync(Project project, IWorkspace workspace, ProjectWork work, string? plan, CancellationToken ct, bool publish = true) => inner.CheckAsync(project, workspace, work, plan, ct, publish);
        public Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<WorkStep>? progress = null) => inner.RunAsync(review, typedName, ct, progress);
        public Task<Review> SendFilesAsync(Review review, string? typedName, CancellationToken ct) => inner.SendFilesAsync(review, typedName, ct);
        public void Leave(Review review) => inner.Leave(review);
    }

    // Beside a plan.

    [Theory, InlineData("local", false), InlineData("staging", true)]
    public Task A_plan_holds_the_project_only_where_its_own_host_does_the_work(string environment, bool stops) => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Start(bed, "example", DevPhase.Running);
        await bed.Press(PhysicalKey.Digit3, Bed.Ctrl);
        await PlanChecks.Reviewed(bed, PlanChecks.Seed);
        bed.Pace.Hold.Add("run:plan");
        await PlanChecks.Agree(bed);
        await bed.Until(() => bed.Pace.Held == 1, "the plan");
        Assert.Equal(stops, Buttons(bed).Contains("Stop"));
        await bed.Press(PhysicalKey.X, Bed.Ctrl | Bed.Shift);
        if (stops) { await Phase(bed, DevPhase.Stopped); } else { await bed.Settle(); Assert.Equal(DevPhase.Running, bed.Window.Project.State.Phase); }
        Assert.True(bed.Window.Project.Plans.Running);
        bed.Pace.Release();
        await PlanChecks.Ended(bed);
        Assert.Equal("Done", bed.Window.Project.Plans.Outcome!.Heading);
    }, null, Trusting("example"), environment == "local" ? null : DemoEnvironments.Staging);

    // The table of states.

    [Fact]
    public Task Without_a_folder_it_says_what_a_project_is() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await bed.Press(PhysicalKey.P, Bed.Alt);
        var text = bed.Texts(bed.Window.Project.View);
        Assert.Contains("A project is a folder with an aronia.json", text);
        Assert.Contains("The last project can't be opened. There is no aronia.json in /projects/gone", text);
        bed.Window.PickFolder = () => Task.FromResult<string?>(Folder("example"));
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Project.Project?.Name == "example", "the project");
        Assert.Equal(0, bed.Pace.Count("dev"));
    }, settings: With("gone"), projects: new SomeProjects(new DemoProjects(new NoPace()), f => f == Folder("example") ? f : null));
    private static Settings With(string name) { var s = Settings.Load(null); s.Opened(Folder(name)); return s; }

    [Theory]
    [InlineData("no-cli", "No aronia CLI was found for this project.", "Copy the command that installs it", "dotnet new tool-manifest && dotnet tool install aronia.cli")]
    [InlineData("old-cli", "The project's aronia CLI is too old for this window.", "Copy the command that updates it", "dotnet tool update --local aronia.cli")]
    public Task Without_a_cli_there_is_a_command_to_copy(string name, string heading, string button, string command) => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Open(bed, name);
        var place = bed.Window.Project;
        Assert.Equal(heading, place.Heading);
        Assert.Contains(command, place.Detail);
        Assert.Equal(name == "no-cli", place.Detail.Contains("then as its npm package"));
        await bed.Click(bed.Button(button));
        Assert.Equal(command, bed.Clipboard);
        Assert.DoesNotContain(place.Commands, c => c.CanRun && c.Title is "Start the project" or "Check the setup" && c.CanRun);
    });

    [Fact]
    public Task Without_a_host_project_nothing_can_be_started() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Open(bed, "no-host");
        Assert.Equal("aronia.json names no host project for aronia dev.", bed.Window.Project.Detail);
        Assert.Empty(Buttons(bed));
        await bed.Press(PhysicalKey.Enter, Bed.Ctrl);
        Assert.False(bed.Window.Overlays.Open);
    });

    [Fact]
    public Task A_start_goes_through_its_states() => TestApp.Run(async bed =>
    {
        using var clock = new Hands();
        await bed.Ready();
        await Open(bed, "example");
        var place = bed.Window.Project;
        Assert.Equal("Not started from this window", place.Heading);
        Assert.Contains("Starts the host in Example.Cms at http://localhost:5180/, the front end in web at http://localhost:5181/ and a Postgres container. An empty database gets the seed.", place.Detail);
        Assert.Equal(["Start", "Check the setup"], Buttons(bed));

        bed.Pace.Hold.UnionWith(["dev", "stop"]);
        await bed.Click(bed.Button("Start"));
        await bed.Until(() => place.Heading == "Starting" && place.Detail == "Starting the project.", "dev's own line");
        clock.Ahead = TimeSpan.FromSeconds(75);
        await bed.Until(() => place.Time == "for 1 min", "the time");
        Assert.Equal(["Stop"], Buttons(bed));
        // The button that was pressed is gone, and its place isn't taken by another one with the focus.
        Assert.True(place.Log.Page.IsFocused);
        bed.Pace.Release("start");
        await bed.Until(() => Buttons(bed).Contains("Open the environment"), "the host");
        Assert.Equal("Starting", place.Heading);
        bed.Pace.Release("running");
        await Phase(bed, DevPhase.Running);
        Assert.Equal(["Open the environment", "Open the site", "Stop"], Buttons(bed).Where(b => !b.Contains("http")));
        Assert.Contains("Host: http://localhost:5180/", Buttons(bed));
        Assert.Contains("Site: http://localhost:5181/", Buttons(bed));
        Assert.Equal("", place.Detail);

        clock.Ahead = TimeSpan.Zero;
        await bed.Click(bed.Button("Stop"));
        Assert.Equal(("Stopping", "", 0), (place.Heading, place.Detail, Buttons(bed).Length));
        clock.Ahead = TimeSpan.FromSeconds(3);
        await bed.Until(() => place.Detail == "The database is still stopping.", "two seconds");
        Assert.Empty(Buttons(bed));
        clock.Ahead = TimeSpan.FromSeconds(11);
        await bed.Until(() => Buttons(bed) is ["Stop at once"], "ten seconds");
        await bed.Click(bed.Button("Stop at once"));
        await Phase(bed, DevPhase.Stopped);
        Assert.StartsWith("at ", place.Time);
        Assert.Equal(["Start"], Buttons(bed));
        bed.Pace.Release();
    }, settings: Trusting("example"));

    [Fact]
    public Task A_failure_gives_the_problem_and_its_first_error() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        bed.Pace.Hold.Add("dev:start");
        await Open(bed, "build-fails");
        await bed.Click(bed.Button("Start"));
        await bed.Until(() => bed.Pace.Held == 1, "the start");
        var place = bed.Window.Project;
        var log = ((DemoDevRun)place.Dev!).Buffer;
        log.Write("[host] error: the first one\n"u8);
        for (var i = 0; i < 300; i++) { log.Say($"line {i}"); }
        bed.Pace.Release();
        await Phase(bed, DevPhase.Failed);
        Assert.Equal(("The host build failed.", "Fix the build errors, then start again."), (place.Heading, place.Detail));
        Assert.Equal(["Start again", "Check the setup"], Buttons(bed));
        await bed.Until(() => place.Log.Page.Current is not null, "the first error");
        Assert.Contains("error: the first one", place.Log.Page.Shown);
        // Not one of the start before.
        bed.Pace.Hold.Clear();
        var before = log.End;
        await bed.Click(bed.Button("Start again"));
        await bed.Until(() => place.State.Phase == DevPhase.Failed && place.Log.Page.Current >= before, "the first error of the second start");
    }, settings: Trusting("build-fails"));

    [Fact]
    public Task A_port_in_use_and_a_container_that_is_left_say_what_to_do() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Start(bed, "port-in-use", DevPhase.Failed);
        Assert.Equal("Port 5180 is already in use.", bed.Window.Project.Heading);
        Assert.Contains("Stop what is using port 5180", bed.Window.Project.Detail);
        await Start(bed, "container-left", DevPhase.Running);
        await bed.Click(bed.Button("Stop"));
        await Phase(bed, DevPhase.Failed);
        Assert.Contains("podman stop aronia-dev-container-left", bed.Window.Project.Detail);
    }, settings: Trusting("port-in-use", "container-left"));

    [Fact]
    public Task One_that_runs_elsewhere_is_left_alone() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Start(bed, "elsewhere", DevPhase.Elsewhere);
        Assert.Equal("Another aronia dev runs this project", bed.Window.Project.Heading);
        Assert.Contains("Stop it where it was started.", bed.Window.Project.Detail);
        Assert.Contains("/projects/elsewhere", bed.Window.Project.Detail);
        Assert.Equal(["Open the environment", "Try again"], Buttons(bed));
        await bed.Click(bed.Button("Try again"));
        await bed.Until(() => bed.Pace.Asked.Count(a => a == "dev:start") == 2 && bed.Window.Project.State.Phase == DevPhase.Elsewhere, "another try");
    }, settings: Trusting("elsewhere"));

    [Fact]
    public Task An_older_cli_says_what_a_crash_leaves() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Start(bed, "old-dev", DevPhase.Running);
        Assert.Equal("This CLI is older. If this window crashes, the project goes on running.", bed.Window.Project.Detail);
    }, settings: Trusting("old-dev"));

    [Fact]
    public Task An_error_while_it_starts_is_shown_until_the_host_answers()
    {
        var pace = new HeldPace { Hold = { "dev:saved" } };
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            await Open(bed, "build-waits");
            var place = bed.Window.Project;
            await bed.Click(bed.Button("Start"));
            await bed.Until(() => place.Trouble is not null, "the error");
            Assert.Equal("Starting", place.Heading);
            Assert.Contains("Program.cs(84,15): error CS1002: ; expected", place.Trouble);
            Assert.Contains("It goes on when the error is fixed and the file is saved.", bed.Texts(place.Head));
            var log = ((DemoDevRun)place.Dev!).Buffer;
            for (var i = 0; i < 200; i++) { log.Write("[host] info: later\n"u8); }
            await bed.Until(() => place.Log.Page.End > 200, "more lines");
            await bed.Click(bed.Button("Show it in the log"));
            Assert.Contains(place.Log.Page.Shown, l => l.Contains("error CS1002"));
            pace.Release();
            await Phase(bed, DevPhase.Running);
            Assert.Null(place.Trouble);

            // While it runs there is only a number.
            log.Write("[host] error: a later one\n[host]    at Example.Cms.Pages.Load()\n[host]    at Example.Cms.Program.Main()\n"u8);
            for (var i = 0; i < 100; i++) { log.Write("[host] info: more\n"u8); }
            await bed.Until(() => bed.Find("2 errors since the start") is not null, "the number");
            Assert.Equal(("Running", null), (place.Heading, place.Trouble));
            await bed.Click(bed.Button("2 errors since the start"));
            Assert.Contains("error: a later one", place.Log.Page.Shown);
        }, pace, settings: Trusting("build-waits"), projects: new DemoProjects(pace) { UntilSaved = TimeSpan.Zero });
    }

    // What may run.

    [Fact]
    public async Task Nothing_runs_before_the_person_has_agreed()
    {
        var pace = new HeldPace();
        var projects = new SomeProjects(new DemoProjects(pace), f => f.StartsWith("/projects/", StringComparison.Ordinal) ? f : null);
        var settings = With("example");
        await TestApp.Run(async bed =>
        {
            await bed.Until(() => bed.Window.Project.Project is not null, "the remembered project");
            await bed.Ready();
            await Open(bed, "old-dev");
            await Open(bed, "example");
            Assert.Equal((0, 0), (pace.Count("dev"), pace.Count("setup")));
            foreach (var button in (string[])["Start", "Check the setup"])
            {
                await bed.Click(bed.Button(button));
                var question = bed.Texts(bed.Window.Overlays);
                Assert.Contains("Run this project's code?", question);
                Assert.Contains("Folder: /projects/example", question);
                Assert.Contains("CLI: dotnet aronia 0.4.0", question);
                Assert.Contains("can do anything on this computer that you can do", question);
                Assert.Equal("Cancel", AutomationProperties.GetName((Control)bed.Window.FocusManager!.GetFocusedElement()!));
                await bed.Press(PhysicalKey.Enter);
                Assert.False(bed.Window.Overlays.Open);
            }
            await bed.Click(bed.Button("Start"));
            await bed.Press(PhysicalKey.Escape);
            Assert.Equal((0, 0), (pace.Count("dev"), pace.Count("setup")));
            Assert.Empty(projects.Trusted);
            Assert.Empty(settings.Trusted);
            await bed.Click(bed.Button("Start"));
            await bed.Click(bed.Button("Run it"));
            await Phase(bed, DevPhase.Running);
            Assert.Equal(["/projects/example"], projects.Trusted);
            // The answer is for this folder alone.
            await bed.Click(bed.Button("Stop"));
            await Phase(bed, DevPhase.Stopped);
            await Open(bed, "old-dev");
            await bed.Click(bed.Button("Start"));
            Assert.True(bed.Window.Overlays.Open);
            await bed.Click(bed.Button("Cancel"));
        }, pace, settings, projects: projects);
        Assert.Equal(["/projects/example"], settings.Trusted);
        // It isn't asked again, and still nothing starts by itself.
        await TestApp.Run(async bed =>
        {
            await Open(bed, "example");
            Assert.Equal(1, pace.Count("dev") - pace.Asked.Count(a => a == "dev:running"));
            await bed.Click(bed.Button("Start"));
            Assert.False(bed.Window.Overlays.Open);
            await Phase(bed, DevPhase.Running);
        }, pace, settings, projects: projects);
    }

    [Fact]
    public Task A_question_about_one_folder_never_starts_another() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Open(bed, "example");
        await bed.Click(bed.Button("Start"));
        var yes = bed.Button("Run it");
        bed.Window.OpenProject(Folder("old-dev"));
        await bed.Until(() => bed.Window.Project.Project!.Name == "old-dev", "the other");
        yes.Run();
        await bed.Settle();
        Assert.Equal(0, bed.Pace.Count("dev"));
        Assert.Empty(bed.Window.Settings.Trusted);
    });

    // Folders.

    [Fact]
    public Task The_folder_of_the_terminal_comes_before_the_last_one()
    {
        var here = Environment.CurrentDirectory;
        var projects = new SomeProjects(new DemoProjects(new NoPace()), f => f == here ? Folder("example") : f);
        return TestApp.Run(async bed =>
        {
            await bed.Ready();
            Assert.Equal("example", bed.Window.Project.Project!.Name);
            Assert.Equal([here], projects.Asked);
            Assert.Equal(["/projects/example", "/projects/old-dev"], bed.Window.Settings.Projects);
            Assert.Same(bed.Window.Content_, bed.Window.Place);
        }, settings: With("old-dev"), projects: projects);
    }

    [Fact]
    public Task A_folder_is_opened_by_dropping_it_and_from_the_list_of_environments()
    {
        var real = Directory.CreateTempSubdirectory("devtools-");
        var projects = new SomeProjects(new DemoProjects(new NoPace()), f => f == real.FullName ? Folder("example") : f == Folder("old-dev") ? f : null);
        return TestApp.Run(async bed =>
        {
            try
            {
                await bed.Ready();
                Assert.Null(bed.Window.Project.Project);
                var folder = await bed.Window.StorageProvider.TryGetFolderFromPathAsync(new Uri(real.FullName));
                Assert.NotNull(folder);
                using var data = new DataTransfer();
                data.Add(DataTransferItem.CreateFile(folder));
                bed.Window.DragDrop(new Point(300, 300), RawDragEventType.DragEnter, data, DragDropEffects.Copy);
                bed.Window.DragDrop(new Point(300, 300), RawDragEventType.Drop, data, DragDropEffects.Copy);
                await bed.Until(() => bed.Window.Project.Project?.Name == "example" && bed.Window.Place == bed.Window.Project, "the dropped folder");
                Assert.Equal(0, bed.Pace.Count("dev"));

                bed.Window.PickFolder = () => Task.FromResult<string?>(Folder("old-dev"));
                await bed.Press(PhysicalKey.O, Bed.Ctrl);
                await bed.Click(bed.Button("Open a project folder"));
                await bed.Until(() => bed.Window.Project.Project?.Name == "old-dev", "the chosen folder");
                bed.Window.OpenProject(Folder("nothing"));
                await bed.Until(() => bed.Window.Overlays.Open, "the problem");
                Assert.Contains("There is no aronia.json in /projects/nothing", bed.Texts(bed.Window.Overlays));
                await bed.Click(bed.Button("Close"));
                Assert.Equal("old-dev", bed.Window.Project.Project!.Name);
            }
            finally { real.Delete(true); }
        }, projects: projects);
    }

    [Fact]
    public Task Another_folder_waits_until_this_one_has_stopped() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Start(bed, "example", DevPhase.Running);
        bed.Window.OpenProject(Folder("old-dev"));
        await bed.Until(() => bed.Window.Overlays.Open, "the question");
        await bed.Click(bed.Button("Cancel"));
        Assert.Equal(("example", DevPhase.Running), (bed.Window.Project.Project!.Name, bed.Window.Project.State.Phase));
        bed.Pace.Hold.Add("stop");
        bed.Window.OpenProject(Folder("old-dev"));
        await bed.Until(() => bed.Window.Overlays.Open, "the question");
        await bed.Click(bed.Button("Stop example and open old-dev"));
        await Phase(bed, DevPhase.Stopping);
        Assert.Equal("example", bed.Window.Project.Project!.Name);
        bed.Pace.Release();
        await bed.Until(() => bed.Window.Project.Project!.Name == "old-dev", "the other folder");
        Assert.Equal(DevPhase.NotStarted, bed.Window.Project.State.Phase);
    }, settings: Trusting("example"));

    // With and without an environment.

    [Fact]
    public Task The_place_works_without_an_environment_and_opens_what_failed() => TestApp.Run(async bed =>
    {
        bed.Pace.Throw["open:local"] = new DevToolsException(Failure.Unreachable, "No answer.");
        await bed.Until(() => (bed.Window.State as Notice)?.Heading == "local can't be reached", "the failure");
        await bed.Press(PhysicalKey.P, Bed.Alt);
        var place = bed.Window.Project;
        Assert.Same(place, bed.Window.Place);
        Assert.True(place.View.IsEffectivelyVisible);
        Assert.False(bed.Window.State!.IsEffectivelyVisible);
        // The window's own F5 is for what is behind it.
        var asked = bed.Pace.Count("open");
        await bed.Press(PhysicalKey.F5);
        Assert.Equal(asked, bed.Pace.Count("open"));
        await bed.Press(PhysicalKey.Digit1, Bed.Alt);
        Assert.True(bed.Window.State!.IsEffectivelyVisible);
        await Open(bed, "example");
        bed.Pace.Throw.Clear();
        await bed.Click(bed.Button("Start"));
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "local", "local");
        // It stays where the person is.
        Assert.Same(place, bed.Window.Place);
        await bed.Click(bed.Button("Open the environment"));
        await bed.Ready();
        Assert.Same(bed.Window.Content_, bed.Window.Place);
    }, settings: Trusting("example"));

    [Fact]
    public Task Another_environment_is_only_offered_and_the_place_stays() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Start(bed, "example", DevPhase.Running);
        Assert.Equal("staging", bed.Window.Workspace!.Environment.Name);
        await bed.Press(PhysicalKey.O, Bed.Ctrl);
        await bed.Type("production");
        await bed.Press(PhysicalKey.Enter);
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "production", "production");
        Assert.Same(bed.Window.Project, bed.Window.Place);
        Assert.Equal(DevPhase.Running, bed.Window.Project.State.Phase);
        await bed.Click(bed.Button("Open the environment"));
        await bed.Until(() => bed.Window.Workspace?.Environment.Name == "local", "local");
    }, settings: Trusting("example"), environment: DemoEnvironments.Staging);

    // Closing.

    [Theory, InlineData(DevPhase.Starting), InlineData(DevPhase.Running), InlineData(DevPhase.Stopping)]
    public Task Closing_waits_for_the_cleanup(DevPhase phase) => TestApp.Run(async bed =>
    {
        var closed = false;
        bed.Window.Closed += (_, _) => closed = true;
        await bed.Ready();
        if (phase == DevPhase.Starting) { bed.Pace.Hold.Add("dev:start"); }
        await Start(bed, "example", phase == DevPhase.Starting ? DevPhase.Starting : DevPhase.Running);
        bed.Pace.Hold.Add("stop");
        if (phase == DevPhase.Stopping) { await bed.Click(bed.Button("Stop")); }
        await bed.Press(PhysicalKey.Digit1, Bed.Alt);
        bed.Window.Close();
        await bed.Until(() => bed.Pace.Count("stop") == 1, "the stop");
        Assert.False(closed);
        Assert.Same(bed.Window.Project, bed.Window.Place);
        Assert.Equal("Stopping the project", bed.Window.Project.Heading);
        Assert.Contains("The window closes when this is done.", bed.Window.Project.Detail);
        bed.Pace.Release();
        await bed.Until(() => closed, "the end");
        Assert.Equal(DevPhase.Stopped, bed.Window.Project.State.Phase);
        Assert.Equal(0, bed.Pace.Count("abandon"));
    }, settings: Trusting("example"));

    [Fact]
    public Task Closing_twice_ends_it_at_once() => TestApp.Run(async bed =>
    {
        var closed = false;
        bed.Window.Closed += (_, _) => closed = true;
        await bed.Ready();
        await Start(bed, "example", DevPhase.Running);
        bed.Pace.Hold.UnionWith(["stop", "abandon"]);
        bed.Window.Close();
        await bed.Settle();
        Assert.Contains("the database may then go on running", bed.Window.Project.Detail);
        bed.Window.Close();
        await bed.Until(() => bed.Pace.Count("abandon") == 1, "the abandoning");
        // Until it has ended the window is there, however often it is closed.
        bed.Window.Close();
        await bed.Settle();
        Assert.False(closed);
        Assert.False(bed.Window.Overlays.Open);
        bed.Pace.Release();
        await bed.Until(() => closed, "the end");
        Assert.Equal(1, bed.Pace.Count("abandon"));
    }, settings: Trusting("example"));

    [Fact]
    public Task A_container_that_is_left_keeps_the_window_open_once() => TestApp.Run(async bed =>
    {
        var closed = false;
        bed.Window.Closed += (_, _) => closed = true;
        await bed.Ready();
        await Start(bed, "container-left", DevPhase.Running);
        bed.Window.Close();
        await Phase(bed, DevPhase.Failed);
        Assert.False(closed);
        Assert.Contains("may still be running", bed.Window.Project.Heading);
        bed.Window.Close();
        await bed.Settle();
        Assert.True(closed);
    }, settings: Trusting("container-left"));

    // The setup.

    [Fact]
    public Task The_setup_is_checked_for_the_environment_that_is_named() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Open(bed, "example");
        var setup = bed.Window.Project.Setup;
        bed.Pace.Hold.Add("setup:local");
        await bed.Click(bed.Button("Check the setup"));
        await bed.Until(() => bed.Pace.Held == 1, "the check");
        Assert.Equal("Checking local", setup.Notice!.Heading);
        await bed.Click(bed.Button("Cancel"));
        bed.Pace.Release();
        await bed.Settle();
        Assert.Null(setup.Report);
        await bed.Click(bed.Button("Environment to check"));
        await bed.Click(bed.Window.Overlays.GetVisualDescendants().OfType<Tap>().First(t => AutomationProperties.GetName(t) == "staging"));
        await bed.Until(() => setup.Report is not null, "the findings");
        Assert.Matches(@"^Checked staging at \d\d:\d\d with aronia 0\.4\.0$", setup.About);
        Assert.Contains("Example.Model/aronia.schema.json doesn't exist.", bed.Texts(setup));
        await bed.Click(bed.Button("Copy the fix: dotnet build Example.Model"));
        Assert.Equal("dotnet build Example.Model", bed.Clipboard);
        Assert.Equal((2, 0), (bed.Pace.Count("setup"), bed.Pace.Count("dev")));

        bed.Pace.Throw["setup"] = new DevToolsException(Failure.Unexpected, "The CLI gave no answer.", "Look at it in a terminal.");
        await bed.Click(bed.Button("Check again"));
        await bed.Until(() => setup.Notice?.Heading == "staging can't be checked", "the failure");
        Assert.Contains("Look at it in a terminal.", bed.Texts(setup));
        Assert.Null(setup.Report);
        Assert.Equal("", setup.About);
    }, settings: Trusting("example"));

    // Keys and names.

    [Fact]
    public Task The_keyboard_reaches_everything_and_all_of_it_has_a_name() => TestApp.Run(async bed =>
    {
        await bed.Ready();
        await Open(bed, "example");
        await bed.Press(PhysicalKey.Enter, Bed.Ctrl);
        await Phase(bed, DevPhase.Running);
        var place = bed.Window.Project;
        await bed.Press(PhysicalKey.F, Bed.Ctrl);
        Assert.True(place.Log.Box.IsFocused);
        Assert.False(bed.Window.Overlays.Open);
        HashSet<string> seen = [];
        for (var i = 0; i < 40; i++) { await bed.Press(PhysicalKey.Tab); if (bed.Window.FocusManager!.GetFocusedElement() is Control c) { Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(c)), c.ToString()); seen.Add(AutomationProperties.GetName(c)!); } }
        Assert.Superset(new HashSet<string> { "Open the environment", "Open the site", "Stop", "Log", "Setup", "Find in the log", "Show: Everything", "Other projects", "Host: http://localhost:5180/" }, seen);
        var keys = bed.Window.Commands.Where(c => c.CanRun && c.Keys is not null).SelectMany(c => c.Keys!.Split(", ")).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        await bed.Press(PhysicalKey.Digit2, Bed.Ctrl);
        Assert.Equal("The setup isn't checked yet", place.Setup.Notice!.Heading);
        await bed.Press(PhysicalKey.X, Bed.Ctrl | Bed.Shift);
        await Phase(bed, DevPhase.Stopped);
    }, settings: Trusting("example"));

    [Fact]
    public void The_settings_keep_ten_projects_and_two_hundred_answers()
    {
        var folder = Directory.CreateTempSubdirectory("devtools-");
        try
        {
            var file = Path.Combine(folder.FullName, "settings.json");
            var s = Settings.Load(file);
            for (var i = 0; i < 250; i++) { s.Opened($"/p/{i}"); s.Trust($"/p/{i}"); }
            s.Opened("/p/245");
            s.Flush();
            var again = Settings.Load(file);
            Assert.Equal(("/p/245", 10, 200), (again.Project, again.Projects.Count, again.Trusted.Count));
            Assert.Equal(["/p/245", "/p/249"], again.Projects.Take(2));
            Assert.Equal(("/p/50", "/p/249"), (again.Trusted[0], again.Trusted[^1]));
            File.WriteAllText(file, """{"project":" ","projects":null,"trusted":[null,"","/a","/a"]}""");
            again = Settings.Load(file);
            Assert.Null(again.Project);
            Assert.Empty(again.Projects);
            Assert.Equal(["/a"], again.Trusted);
        }
        finally { folder.Delete(true); }
    }

    // Pictures of each state.

    [Theory]
    [InlineData(1280, 800, false), InlineData(1280, 800, true), InlineData(760, 480, false), InlineData(760, 480, true)]
    public Task Pictures(int width, int height, bool dark)
    {
        var settings = Trusting("no-cli", "no-host", "build-fails", "build-waits", "port-in-use", "elsewhere", "container-left", "old-dev");
        settings.Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light;
        var pace = new HeldPace { Hold = { "dev:saved" } };
        var known = false;
        var end = $"-{width}{(dark ? "-dark" : "")}";
        return TestApp.Run(async bed =>
        {
            Task Shot(string name) => bed.Shot($"project-{name}{end}");
            using var clock = new Hands();
            await bed.Ready();
            await bed.Press(PhysicalKey.P, Bed.Alt);
            await Shot("none");
            known = true;
            foreach (var name in (string[])["no-cli", "no-host", "example"]) { await Open(bed, name); await Shot(name == "example" ? "not-started" : name); }
            await bed.Click(bed.Button("Start"));
            await Shot("question");
            pace.Hold.Add("dev:start");
            await bed.Click(bed.Button("Run it"));
            await bed.Until(() => bed.Window.Project.Detail.Length > 0, "dev's own line");
            await Shot("starting");
            pace.Hold.Remove("dev:start");
            pace.Release();
            await Phase(bed, DevPhase.Running);
            var log = ((DemoDevRun)bed.Window.Project.Dev!).Buffer;
            Lines(log);
            clock.Ahead = TimeSpan.FromMinutes(12);
            await bed.Until(() => bed.Find("1 error since the start") is not null, "the number of errors");
            await Shot("running");
            bed.Window.Project.Log.Page.ScrollTo(0);
            log.Write("[web] page reload src/pages/index.tsx\n[web] page reload src/pages/about.tsx\n"u8);
            await bed.Until(() => bed.Window.Project.Log.Page.Fresh == 2, "new lines");
            await bed.Press(PhysicalKey.F, Bed.Ctrl);
            await bed.Type("article");
            await bed.Until(() => !bed.Window.Project.Log.Finding, "the match");
            await Shot("find");
            await bed.Press(PhysicalKey.Escape);
            log.Write(new byte[0]);
            ((DemoDevRun)bed.Window.Project.Dev!).FillLog(120_000);
            await bed.Until(() => bed.Window.Project.Log.Dropped is not null, "dropped lines");
            await Shot("dropped");
            clock.Ahead = TimeSpan.Zero;
            pace.Hold.Add("stop");
            await bed.Click(bed.Button("Stop"));
            clock.Ahead = TimeSpan.FromSeconds(12);
            await bed.Until(() => bed.Find("Stop at once") is not null, "ten seconds");
            await Shot("stopping");
            pace.Hold.Remove("stop");
            pace.Release();
            await Phase(bed, DevPhase.Stopped);
            clock.Ahead = TimeSpan.Zero;
            await Shot("stopped");
            await bed.Click(bed.Button("Setup"));
            await bed.Click(bed.Button("Check the setup"));
            await bed.Until(() => bed.Window.Project.Setup.Report is not null, "the findings");
            await Shot("setup");
            await Start(bed, "build-waits", DevPhase.Starting);
            await bed.Until(() => bed.Window.Project.Trouble is not null, "the error");
            await Shot("build-waits");
            pace.Hold.Clear();
            pace.Release();
            await Phase(bed, DevPhase.Running);
            await bed.Click(bed.Button("Stop"));
            await Phase(bed, DevPhase.Stopped);
            foreach (var name in (string[])["build-fails", "port-in-use"]) { await Start(bed, name, DevPhase.Failed); await bed.Until(() => bed.Window.Project.Log.Page.Current is not null, "the error"); await Shot(name); }
            await Start(bed, "elsewhere", DevPhase.Elsewhere);
            await Shot("elsewhere");
            await Start(bed, "old-dev", DevPhase.Running);
            await Shot("old-dev");
            bed.Window.OpenProject(Folder("example"));
            await bed.Until(() => bed.Window.Overlays.Open, "the question");
            await Shot("another");
            await bed.Click(bed.Button("Cancel"));
            pace.Hold.Add("stop");
            bed.Window.Close();
            await bed.Until(() => bed.Window.Project.Closing, "the closing");
            await Shot("closing");
            pace.Release();
            pace.Hold.Clear();
        }, pace, settings, size: (width, height), projects: new SomeProjects(new DemoProjects(pace) { UntilSaved = TimeSpan.Zero }, f => known || !f.StartsWith("/projects/", StringComparison.Ordinal) ? known ? f : null : null));
    }

    private static void Lines(Aronia.DevTools.Host.LogBuffer log)
    {
        for (var i = 0; i < 60; i++)
        {
            log.Write(System.Text.Encoding.UTF8.GetBytes((i % 6) switch
            {
                0 => $"[host] info: Aronia.Query[12] Read 24 entries of article in {i % 7 + 3} ms\n",
                1 => $"[web] 200 GET /articles/spring-{i} 14 ms\n",
                2 => "[host] warn: The image cover.jpg has no alternative text, so a reader that can't see it is told nothing about it, and the page's check says so too\n",
                3 => i == 33 ? "[host] fail: The webhook at https://hooks.example.com/new didn't answer\n" : "[host] dotnet watch 🔨 Build succeeded ✅ 日本語 é\n",
                4 => "Database: the container is ready\n",
                _ => "[host]    at Example.Cms.Pages.Load(String slug) in Example.Cms/Pages.cs:line 41\n",
            }));
        }
    }
}
