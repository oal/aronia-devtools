using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Aronia.DevTools.Host;
using Xunit;

namespace Aronia.DevTools.Checks;

public class DemoProjectChecks
{
    private static string Folder(string kind) => "/projects/" + kind;

    private static async Task WaitUntil(Func<bool> condition, string what, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Waited for {what}.");
            }
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task TheDemoProjectIsMadeUpWithAFrontEnd()
    {
        var projects = new DemoProjects(new NoPace());
        var project = await projects.OpenAsync(Folder(DemoProjects.ExampleFolder), CancellationToken.None);

        Assert.Equal(Folder(DemoProjects.ExampleFolder), project.Folder);
        Assert.Equal(DemoProjects.ExampleFolder, project.Name);
        Assert.NotNull(project.Tool);
        Assert.Equal(ToolSource.DotnetTool, project.Tool!.Source);
        Assert.Equal("dotnet aronia", project.Tool.Command);
        Assert.Equal(DemoProjects.ToolVersion, project.Tool.Version);
        Assert.Null(project.ToolProblem);
        Assert.Null(project.DevProblem);
        Assert.NotNull(project.Dev);
        Assert.Equal(Path.Combine(project.Folder, "Example.Cms"), project.Dev!.HostFolder);
        Assert.Equal(Path.Combine(project.Folder, "web"), project.Dev.WebFolder);
        Assert.Equal(DemoEnvironments.Local, project.Dev.Address);
        Assert.Equal(new Uri("http://localhost:5181/"), project.Dev.WebAddress);
        Assert.Equal(["local", "staging", "production"], project.Environments.Select(e => e.Name));
    }

    [Theory]
    [InlineData(DemoProjects.NoCliFolder)]
    [InlineData(DemoProjects.OldCliFolder)]
    [InlineData(DemoProjects.NoHostFolder)]
    [InlineData(DemoProjects.BuildFailsFolder)]
    [InlineData(DemoProjects.PortInUseFolder)]
    [InlineData(DemoProjects.ElsewhereFolder)]
    [InlineData(DemoProjects.CrashFolder)]
    [InlineData(DemoProjects.SlowStopFolder)]
    [InlineData(DemoProjects.ContainerLeftFolder)]
    [InlineData(DemoProjects.OldDevFolder)]
    [InlineData(DemoProjects.PlanLargeFolder)]
    [InlineData(DemoProjects.PlanSameFolder)]
    [InlineData(DemoProjects.PlanDeletesFolder)]
    [InlineData(DemoProjects.SeedBrokenFolder)]
    [InlineData(DemoProjects.SeedMissingFolder)]
    [InlineData(DemoProjects.SeedDiffersFolder)]
    [InlineData(DemoProjects.ResetHalfFolder)]
    [InlineData(DemoProjects.ResetLostFolder)]
    [InlineData(DemoProjects.ResetAdminFolder)]
    [InlineData(DemoProjects.FilesChangedFolder)]
    public async Task EveryDemoFolderOpens(string folderName)
    {
        var project = await new DemoProjects(new NoPace()).OpenAsync(Folder(folderName), CancellationToken.None);
        Assert.Equal(folderName, project.Name);
        Assert.NotEmpty(project.Environments);
    }

    [Fact]
    public async Task TheNoCliFolderHasAToolProblemWithTheInstallCommands()
    {
        var project = await new DemoProjects(new NoPace()).OpenAsync(Folder(DemoProjects.NoCliFolder), CancellationToken.None);
        Assert.Null(project.Tool);
        Assert.NotNull(project.ToolProblem);
        Assert.Contains("dotnet new tool-manifest", project.ToolProblem!.Hint!, StringComparison.Ordinal);
        Assert.Contains("dotnet tool install aronia.cli", project.ToolProblem.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOldCliFolderSaysToUpdate()
    {
        var project = await new DemoProjects(new NoPace()).OpenAsync(Folder(DemoProjects.OldCliFolder), CancellationToken.None);
        Assert.Null(project.Tool);
        Assert.NotNull(project.ToolProblem);
        Assert.Contains("too old", project.ToolProblem!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dotnet tool update --local aronia.cli", project.ToolProblem.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheNoHostFolderCannotStartDev()
    {
        var project = await new DemoProjects(new NoPace()).OpenAsync(Folder(DemoProjects.NoHostFolder), CancellationToken.None);
        Assert.Null(project.Dev);
        Assert.NotNull(project.DevProblem);
        Assert.Contains("host project", project.DevProblem!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpeningAProjectAndCheckingItsSetupWaitOnPace()
    {
        var pace = new HeldPace { Hold = { "project", "setup" } };
        var projects = new DemoProjects(pace);
        var opening = projects.OpenAsync(Folder(DemoProjects.ExampleFolder), CancellationToken.None);
        await WaitUntil(() => pace.Held == 1, "the project wait");
        Assert.Contains("project:/projects/example", pace.Asked);
        Assert.False(opening.IsCompleted);
        pace.Release("project");
        var project = await opening;

        var checking = projects.CheckSetupAsync(project, project.Environments[0], CancellationToken.None);
        await WaitUntil(() => pace.Held == 1, "the setup wait");
        Assert.Contains("setup:local", pace.Asked);
        Assert.False(checking.IsCompleted);
        pace.Release("setup");
        _ = await checking;
    }

    [Fact]
    public async Task DevStartsWithTheHostReadyAndRunsThenStops()
    {
        var pace = new HeldPace { Hold = { "dev" } };
        var projects = new DemoProjects(pace);
        var project = await projects.OpenAsync(Folder(DemoProjects.ExampleFolder), CancellationToken.None);
        var dev = projects.Dev(project);
        var states = new List<DevState>();
        dev.Changed += () => states.Add(dev.State);
        var starting = dev.StartAsync();
        await WaitUntil(() => pace.Held == 1, "the start wait");
        Assert.Equal(DevPhase.Starting, dev.State.Phase);
        Assert.False(dev.State.HostReady);
        pace.Hold.Clear();
        pace.Release("dev");
        await starting;

        Assert.Equal(DevPhase.Running, dev.State.Phase);
        Assert.True(dev.State.HostReady);
        Assert.True(dev.State.SafeAfterCrash);
        Assert.Contains(states, s => s.Phase == DevPhase.Starting && s.HostReady);
        var lines = ReadAll(dev.Log);
        Assert.Contains(lines, l => l.Text == "Host: ready" && l.Source is null);
        Assert.Contains(lines, l => l.Text.StartsWith("Running.", StringComparison.Ordinal) && l.Source is null);
        Assert.Contains(lines, l => l.Source == "host");
        Assert.Contains(lines, l => l.Source == "web");

        pace.Hold.Add("stop");
        var stopping = dev.StopAsync();
        await WaitUntil(() => pace.Held == 1, "the stop wait");
        Assert.Equal(DevPhase.Stopping, dev.State.Phase);
        Assert.False(stopping.IsCompleted);
        // A second stop waits for the same end.
        var secondStop = dev.StopAsync();
        pace.Hold.Clear();
        pace.Release("stop");
        await Task.WhenAll(stopping, secondStop);

        Assert.Equal(DevPhase.Stopped, dev.State.Phase);
        Assert.Contains(ReadAll(dev.Log), l => l.Text == "Stopped.");
    }

    [Fact]
    public async Task AStartThatFailsAtTheBuildShowsTheProblemAndTheError()
    {
        var projects = new DemoProjects(new NoPace());
        var project = await projects.OpenAsync(Folder(DemoProjects.BuildFailsFolder), CancellationToken.None);
        var dev = projects.Dev(project);

        await dev.StartAsync();

        Assert.Equal(DevPhase.Failed, dev.State.Phase);
        Assert.NotNull(dev.State.Problem);
        Assert.Contains("build", dev.State.Problem!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(dev.State.Problem.Hint);
        var lines = ReadAll(dev.Log);
        Assert.Contains(lines, l => l.Tone == LogTone.Error && l.Source == "host");
    }

    [Fact]
    public async Task AStartThatFailsOnAPortInUseShowsTheProblem()
    {
        var projects = new DemoProjects(new NoPace());
        var project = await projects.OpenAsync(Folder(DemoProjects.PortInUseFolder), CancellationToken.None);
        var dev = projects.Dev(project);

        await dev.StartAsync();

        Assert.Equal(DevPhase.Failed, dev.State.Phase);
        Assert.NotNull(dev.State.Problem);
        Assert.Contains("5180", dev.State.Problem!.Message, StringComparison.Ordinal);
        Assert.Contains("Port 5180", ReadAll(dev.Log).Single(l => l.Tone == LogTone.Error).Text);
    }

    [Fact]
    public async Task OneRunningElsewhereIsLeftAlone()
    {
        var projects = new DemoProjects(new NoPace());
        var project = await projects.OpenAsync(Folder(DemoProjects.ElsewhereFolder), CancellationToken.None);
        var dev = projects.Dev(project);

        await dev.StartAsync();

        Assert.Equal(DevPhase.Elsewhere, dev.State.Phase);
        Assert.Contains(ReadAll(dev.Log), l => l.Text.Contains("Another aronia dev", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheCrashFolderRunsAndThenFails()
    {
        var pace = new HeldPace { Hold = { "dev:crash" } };
        var projects = new DemoProjects(pace);
        var project = await projects.OpenAsync(Folder(DemoProjects.CrashFolder), CancellationToken.None);
        var dev = projects.Dev(project);

        await dev.StartAsync();
        Assert.Equal(DevPhase.Running, dev.State.Phase);
        await WaitUntil(() => pace.Held == 1, "the crash wait");
        Assert.Equal(DevPhase.Running, dev.State.Phase);
        pace.Hold.Clear();
        pace.Release();
        await WaitUntil(() => dev.State.Phase == DevPhase.Failed, "the crash");

        Assert.NotNull(dev.State.Problem);
        Assert.Contains("stopped unexpectedly", dev.State.Problem!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ReadAll(dev.Log), l => l.Tone == LogTone.Error && l.Text.Contains("Unhandled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACleanupThatLeavesTheContainerIsAFailedStop()
    {
        var projects = new DemoProjects(new NoPace());
        var project = await projects.OpenAsync(Folder(DemoProjects.ContainerLeftFolder), CancellationToken.None);
        var dev = projects.Dev(project);
        await dev.StartAsync();
        Assert.Equal(DevPhase.Running, dev.State.Phase);

        await dev.StopAsync();

        Assert.Equal(DevPhase.Failed, dev.State.Phase);
        Assert.NotNull(dev.State.Problem);
        Assert.Contains("container", dev.State.Problem!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("podman stop", dev.State.Problem.Hint!, StringComparison.Ordinal);
        Assert.Contains(ReadAll(dev.Log), l => l.Text.Contains("still be running", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheOldDevCliIsNotSafeAfterACrash()
    {
        var projects = new DemoProjects(new NoPace());
        var project = await projects.OpenAsync(Folder(DemoProjects.OldDevFolder), CancellationToken.None);
        var dev = projects.Dev(project);

        await dev.StartAsync();

        Assert.Equal(DevPhase.Running, dev.State.Phase);
        Assert.False(dev.State.SafeAfterCrash);
    }

    [Fact]
    public async Task ARunCanStartAgainAfterItEndedWithTheSameLog()
    {
        var projects = new DemoProjects(new NoPace());
        var project = await projects.OpenAsync(Folder(DemoProjects.ExampleFolder), CancellationToken.None);
        var dev = projects.Dev(project);
        await dev.StartAsync();
        await dev.StopAsync();
        var before = dev.Log.End;
        Assert.Equal(DevPhase.Stopped, dev.State.Phase);

        await dev.StartAsync();

        Assert.Equal(DevPhase.Running, dev.State.Phase);
        Assert.True(dev.Log.End > before);
        Assert.Contains(ReadAll(dev.Log), l => l.Text == "Running. Press Ctrl+C to stop.");
    }

    [Fact]
    public async Task EachDevCallGivesANewRun()
    {
        var projects = new DemoProjects(new NoPace());
        var project = await projects.OpenAsync(Folder(DemoProjects.ExampleFolder), CancellationToken.None);
        var first = projects.Dev(project);
        var second = projects.Dev(project);
        Assert.NotSame(first, second);
        Assert.NotSame(first.Log, second.Log);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task SetupGivesEveryToneWithAndWithoutAFix()
    {
        var projects = new DemoProjects(new NoPace());
        var project = await projects.OpenAsync(Folder(DemoProjects.ExampleFolder), CancellationToken.None);

        var report = await projects.CheckSetupAsync(project, project.Environments[0], CancellationToken.None);

        Assert.Equal(DemoProjects.ToolVersion, report.ToolVersion);
        foreach (var tone in Enum.GetValues<FindingTone>())
        {
            Assert.Contains(report.Findings, f => f.Tone == tone);
            Assert.Contains(report.Findings, f => f.Tone == tone && f.Fix is not null);
            Assert.Contains(report.Findings, f => f.Tone == tone && f.Fix is null);
        }
        Assert.Contains(report.Findings, f => f.Fix == "dotnet build Example.Model");
        Assert.Contains(report.Findings, f => f.Fix == "Start the project, then check the setup again.");
    }

    private static async Task<(DemoProjects Projects, Project Project, IWorkspace Workspace)> OpenedAsync(string folder)
    {
        var projects = new DemoProjects(new NoPace());
        var workspace = await new DemoEnvironments(new NoPace(), 100).OpenAsync(new("local", DemoEnvironments.Local, null, true), CancellationToken.None);
        return (projects, await projects.OpenAsync(Folder(folder), CancellationToken.None), workspace);
    }

    [Fact]
    public async Task TheWorkWithTheContentNeedsTheProjectsOwnEnvironment()
    {
        var (projects, project, workspace) = await OpenedAsync(DemoProjects.ExampleFolder);
        var staging = await new DemoEnvironments(new NoPace(), 100).OpenAsync(new("staging", DemoEnvironments.Staging, null, true), CancellationToken.None);
        foreach (var work in Enum.GetValues<ProjectWork>())
        {
            Assert.Null(projects.WhyNot(project, workspace, work));
            Assert.NotNull(projects.WhyNot(project, null, work));
            Assert.Equal(work != ProjectWork.ApplyPlan, projects.WhyNot(project, staging, work) is not null);
            Assert.NotNull(projects.WhyNot(project with { Environments = project.Environments.Take(1).ToList() }, staging, work));
            Assert.Equal(work != ProjectWork.ApplyPlan, projects.WhyNot(project with { Seed = null }, workspace, work) is not null);
        }
    }

    [Fact]
    public async Task AStepOfAPlanSaysOnlyWhatTheHostSays()
    {
        var (projects, project, workspace) = await OpenedAsync(DemoProjects.PlanDeletesFolder);
        var review = await projects.CheckAsync(project, workspace, ProjectWork.ApplyPlan, project.Seed, CancellationToken.None);

        var steps = Assert.IsType<RecordsSection>(Assert.Single(review.Preview.Sections));
        Assert.Equal(["title", "outcome", "type", "key", "action", "entry", "index"], steps.Columns.Select(c => c.Key));
        Assert.Equal(ProjectWork.ApplyPlan, review.Work);
        Assert.Equal(Consent.Click, review.Consent);
    }

    /// <summary>The three rows of the table, with the files asked about where it isn't this machine.</summary>
    [Theory]
    [InlineData("local", Consent.Enter)]
    [InlineData("staging", Consent.Click)]
    [InlineData("production", Consent.Name)]
    public async Task APlansFilesAreAskedAboutElsewhereAndGiveNoConsentToThePlan(string name, Consent consent)
    {
        var (projects, project, _) = await OpenedAsync(DemoProjects.FilesStopFolder);
        var environment = project.Environments.Single(e => e.Name == name);
        var workspace = await new DemoEnvironments(new NoPace(), 100).OpenAsync(environment, CancellationToken.None);
        var review = await projects.CheckAsync(project, workspace, ProjectWork.ApplyPlan, project.Seed, CancellationToken.None);
        Assert.Equal((consent, name == "local" ? 0 : 3), (review.Consent, review.Sends.Count));
        if (name != "local")
        {
            Assert.IsType<Outcome.Refused>(await projects.RunAsync(review, name, CancellationToken.None));
            if (consent == Consent.Name) { await Assert.ThrowsAsync<DevToolsException>(() => projects.SendFilesAsync(review, "staging", CancellationToken.None)); }
            // The first one breaks off.
            Assert.Equal(Failure.Unreachable, (await Assert.ThrowsAsync<DevToolsException>(() => projects.SendFilesAsync(review, name, CancellationToken.None))).Failure);
            var files = review;
            review = await projects.SendFilesAsync(files, name, CancellationToken.None);
            projects.Leave(files);
            Assert.Equal((consent, 0, 1), (review.Consent, review.Sends.Count, projects.Open));
        }
        if (consent == Consent.Name) { Assert.IsType<Outcome.Refused>(await projects.RunAsync(review, null, CancellationToken.None)); }
        Assert.IsType<Outcome.Done>(await projects.RunAsync(review, name, CancellationToken.None));
        projects.Leave(review);
        Assert.Equal(0, projects.Open);
    }

    [Fact]
    public async Task APlanElsewhereCanBeRefusedForThePersonOrTheApproval()
    {
        var staging = await new DemoEnvironments(new NoPace(), 100).OpenAsync(new("staging", DemoEnvironments.Staging, null, true), CancellationToken.None);
        var (projects, project, _) = await OpenedAsync(DemoProjects.OtherPersonFolder);
        var other = await Assert.ThrowsAsync<DevToolsException>(() => projects.CheckAsync(project, staging, ProjectWork.ApplyPlan, project.Seed, CancellationToken.None));
        Assert.Contains("as Jon Sample", other.Message, StringComparison.Ordinal);
        Assert.Contains("login --env staging", other.Hint, StringComparison.Ordinal);

        (projects, project, var local) = await OpenedAsync(DemoProjects.NeedsApprovalFolder);
        Assert.True((await Assert.ThrowsAsync<DevToolsException>(() => projects.CheckAsync(project, staging, ProjectWork.ApplyPlan, project.Seed, CancellationToken.None))).NeedsApproval);
        var review = await projects.CheckAsync(project, staging, ProjectWork.ApplyPlan, project.Seed, CancellationToken.None, publish: false);
        Assert.Contains("Nothing is published, whatever the plan says. Its changeset stays open.", review.NotShown);
        Assert.Contains("\"published\": false", Assert.IsType<Outcome.Done>(await projects.RunAsync(review, null, CancellationToken.None)).Answer.Json, StringComparison.Ordinal);
        await projects.CheckAsync(project, local, ProjectWork.ApplyPlan, project.Seed, CancellationToken.None);
    }

    [Fact]
    public async Task AReviewThatWasLeftRunsNoMore()
    {
        var (projects, project, workspace) = await OpenedAsync(DemoProjects.ResetLostFolder);
        var review = await projects.CheckAsync(project, workspace, ProjectWork.Reset, null, CancellationToken.None);
        Assert.Equal(1, projects.Open);
        Assert.IsType<Outcome.Unknown>(await projects.RunAsync(review, null, CancellationToken.None));
        projects.Leave(review);
        projects.Leave(review);
        Assert.Equal(0, projects.Open);
        Assert.IsType<Outcome.Refused>(await projects.RunAsync(review, null, CancellationToken.None));
    }

    [Fact]
    public async Task ASeedOfAHundredThousandLinesHasTenThousandChanges()
    {
        var (projects, project, workspace) = await OpenedAsync(DemoProjects.SeedDiffersFolder);
        var review = await projects.CheckAsync(project, workspace, ProjectWork.WriteSeed, null, CancellationToken.None);

        var lines = Assert.IsType<LinesSection>(Assert.Single(review.Preview.Sections)).Lines;
        Assert.Equal(10_000, lines.Count(l => l.Added));
        Assert.Equal(10_000, lines.Count(l => !l.Added));
        Assert.InRange(lines[^1].Number, 99_000, 100_000);
        Assert.Equal(1, review.Files);
    }

    [Fact]
    public async Task OneCommandFillsTheLogWithAMillionLines()
    {
        var projects = new DemoProjects(new NoPace());
        var project = await projects.OpenAsync(Folder(DemoProjects.ExampleFolder), CancellationToken.None);
        var dev = (DemoDevRun)projects.Dev(project);

        dev.FillLog();

        Assert.Equal(1_000_000, dev.Log.End);
        Assert.True(dev.Log.First > 0);
        var batch = new LogLine[1];
        Assert.Equal(1, dev.Log.Read(dev.Log.End - 1, batch));
        Assert.Equal("host", batch[0].Source);
        Assert.Equal(new string('x', 113), batch[0].Text);
        await Task.CompletedTask;
    }

    [Fact]
    public void TheStaticFillLogFillsAnyBuffer()
    {
        var log = new LogBuffer();
        DemoProjects.FillLog(log, 2500);
        Assert.Equal(2500, log.End);
        var batch = new LogLine[1];
        Assert.Equal(1, log.Read(0, batch));
        Assert.Equal(new string('x', 113), batch[0].Text);
    }

    private static List<LogLine> ReadAll(ILog log)
    {
        var list = new List<LogLine>();
        var batch = new LogLine[256];
        long from = 0;
        while (true)
        {
            var count = log.Read(from, batch);
            if (count == 0)
            {
                break;
            }
            for (var i = 0; i < count; i++)
            {
                list.Add(batch[i]);
            }
            from = batch[count - 1].Number + 1;
        }
        return list;
    }
}
