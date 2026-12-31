#pragma warning disable xUnit1051
using System.Diagnostics;
using System.Text;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class DevRunTests
{
    private const string Window = "DEVTOOLS_TEST_WINDOW";

    /// <summary>A log that keeps its latest lines, and tells dev's own from the others as <see cref="LogBuffer"/> does.</summary>
    private sealed class LineLog : IDevLog
    {
        private readonly Lock _gate = new();
        private readonly Queue<string> _lines = [];
        private readonly StringBuilder _open = new();
        private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
        private int _writers;

        public ILog Log { get; } = new LogBuffer();
        public event Action<string>? Own;
        public long Count { get; private set; }
        public bool Broken { get; set; }

        /// <summary>Whether two wrote at once, which <see cref="LogBuffer"/> doesn't allow.</summary>
        public bool Crowded { get; private set; }

        public void Write(ReadOnlySpan<byte> bytes)
        {
            Crowded |= Interlocked.Increment(ref _writers) != 1;
            if (Broken)
            {
                throw new InvalidOperationException("The log is broken.");
            }
            var chars = new char[bytes.Length + 1];
            var rest = chars.AsSpan(0, _decoder.GetChars(bytes, chars, false));
            for (int end; (end = rest.IndexOf('\n')) >= 0; rest = rest[(end + 1)..])
            {
                var line = _open.Append(rest[..end]).ToString().TrimEnd('\r');
                _open.Clear();
                Add(line);
                if (!line.StartsWith("[host] ", StringComparison.Ordinal) && !line.StartsWith("[web] ", StringComparison.Ordinal))
                {
                    Own?.Invoke(line);
                }
            }
            _open.Append(rest);
            Interlocked.Decrement(ref _writers);
        }

        public void Say(string line)
        {
            Crowded |= Volatile.Read(ref _writers) != 0;
            Add("> " + line);
        }

        public string[] Lines()
        {
            lock (_gate)
            {
                return [.. _lines];
            }
        }

        private void Add(string line)
        {
            lock (_gate)
            {
                Count++;
                _lines.Enqueue(line);
                if (_lines.Count > 1000)
                {
                    _lines.Dequeue();
                }
            }
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public readonly FakeProject Fake;
        public readonly LineLog Log = new();
        public readonly DevRun Run;

        public Rig(string words, bool? windows = null, bool trust = true, string? folder = null, ToolSource source = ToolSource.DotnetTool, string? version = "1.0.0")
        {
            Fake = new FakeProject(words, windows: windows, folder: folder, source: source, version: version);
            if (trust)
            {
                Fake.Runner.Trust(Fake.Project);
            }
            Run = new DevRun(Fake.Project, Fake.Runner, Log);
        }

        public DevState State => Run.State;

        public Task UntilAsync(DevPhase phase) => Fake.UntilAsync(() => State.Phase == phase);

        /// <summary>Waits for what never ends if the run is wrong, so that the test says so.</summary>
        public static Task SoonAsync(Task task) => task.WaitAsync(TimeSpan.FromMilliseconds(FakeProject.Patience));

        public async Task<DevToolsException> FailsAsync()
        {
            await Run.StartAsync();
            await Fake.UntilAsync(() => State.Phase is DevPhase.Failed or DevPhase.Elsewhere or DevPhase.Stopped);
            Assert.Equal(DevPhase.Failed, State.Phase);
            Assert.False(State.HostReady);
            return State.Problem!;
        }

        public async ValueTask DisposeAsync()
        {
            Assert.False(Log.Crowded);
            try
            {
                // A test that failed may have left it at a step.
                Fake.Go("host", "running", "crash", "cleanup");
                await SoonAsync(Run.DisposeAsync().AsTask());
            }
            finally
            {
                await Fake.DisposeAsync();
            }
        }
    }

    /// <summary>An older CLI is only stopped with SIGTERM.</summary>
    private static void NotOnWindows(string words) => Assert.SkipWhen(OperatingSystem.IsWindows() && words.Split(',').Contains("old"),
        $"An older CLI is stopped with SIGTERM, which Windows doesn't have. What happens there is in {nameof(AnOlderCliIsNotStartedOnWindows)}.");

    [Theory]
    [InlineData("wait,child", true)]
    [InlineData("wait,child,outer", true)]
    [InlineData("wait,child,old", false)]
    [InlineData("wait,child,old,outer", false)]
    public async Task ItTellsEachStateAndCleansUp(string words, bool safe)
    {
        NotOnWindows(words);
        await using var rig = new Rig(words);
        Assert.Equal(new DevState(DevPhase.NotStarted), rig.State);
        await rig.Run.StartAsync();
        await rig.Fake.UntilAsync(() => rig.Fake.Has("at-host") && rig.State.SafeAfterCrash == safe);
        Assert.Equal((DevPhase.Starting, false), (rig.State.Phase, rig.State.HostReady));
        rig.Fake.Go("host");
        await rig.Fake.UntilAsync(() => rig.State.HostReady);
        Assert.Equal(DevPhase.Starting, rig.State.Phase);
        rig.Fake.Go("running");
        await rig.UntilAsync(DevPhase.Running);
        Assert.Equal((true, safe, null), (rig.State.HostReady, rig.State.SafeAfterCrash, rig.State.Problem));
        Assert.NotNull(rig.State.Since);

        var stop = rig.Run.StopAsync();
        var second = rig.Run.StopAsync();
        Assert.Equal(DevPhase.Stopping, rig.State.Phase);
        await rig.Fake.UntilAsync(() => rig.Fake.Has("at-cleanup"));
        Assert.False(stop.IsCompleted || second.IsCompleted);
        await rig.Fake.UntilAsync(() => rig.Fake.Begun("child") == 1);
        rig.Fake.Go("cleanup");
        await Rig.SoonAsync(Task.WhenAll(stop, second));
        Assert.Equal((DevPhase.Stopped, false, null), (rig.State.Phase, rig.State.HostReady, rig.State.Problem));
        Assert.Empty(rig.Fake.Alive());
        // The first of an older CLI ended because it didn't know the option.
        Assert.Equal(safe ? 1 : 2, rig.Fake.Begun("cli"));
        Assert.DoesNotContain(rig.Log.Lines(), l => l.Contains("\"ok\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheHostCannotImitateDevsOwnLines()
    {
        await using var rig = new Rig("wait,imitate,broken");
        await rig.Run.StartAsync();
        await rig.Fake.UntilAsync(() => rig.State.Phase == DevPhase.Failed);
        await using var other = new Rig("wait,imitate");
        await other.Run.StartAsync();
        await other.Fake.UntilAsync(() => other.Log.Lines().Contains("That was the host"));
        Assert.Equal((DevPhase.Starting, false), (other.State.Phase, other.State.HostReady));
    }

    [Theory]
    [InlineData("port", "Port 5180 is already in use by something else.", "Stop what is using port 5180.")]
    [InlineData("broken", "The host exited (exit code 1) before it was ready.", "Its output is above.")]
    [InlineData("restore", "The project's tools aren't installed yet.", "dotnet tool restore")]
    [InlineData("outside", "aronia dev was stopped from outside this window.", null)]
    public async Task ItSaysWhyItEnded(string words, string message, string? hint)
    {
        await using var rig = new Rig(words);
        var problem = await rig.FailsAsync();
        Assert.Equal((message, hint), (problem.Message, problem.Hint));
    }

    [Fact]
    public async Task ACrashIsAFailureWithItsExitCode()
    {
        await using var rig = new Rig("crash,outer");
        await rig.Run.StartAsync();
        await rig.UntilAsync(DevPhase.Running);
        rig.Fake.Go("crash");
        await rig.UntilAsync(DevPhase.Failed);
        Assert.Contains("exit code 9", rig.State.Problem!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherDevIsLeftAlone()
    {
        await using var rig = new Rig("elsewhere");
        await rig.Run.StartAsync();
        await rig.UntilAsync(DevPhase.Elsewhere);
        Assert.Equal("Stop the other aronia dev.", rig.State.Problem!.Hint);
        await Rig.SoonAsync(rig.Run.StopAsync());
        Assert.Equal(DevPhase.Elsewhere, rig.State.Phase);
    }

    [Fact]
    public async Task ACleanupThatFailedIsAFailureAlsoWhenAskedToStop()
    {
        await using var rig = new Rig("container");
        await rig.Run.StartAsync();
        await rig.UntilAsync(DevPhase.Running);
        await Rig.SoonAsync(rig.Run.StopAsync());
        Assert.Equal(DevPhase.Failed, rig.State.Phase);
        Assert.Contains("may still be running", rig.State.Problem!.Message, StringComparison.Ordinal);
        Assert.Equal("Stop it with podman stop aronia-dev-site.", rig.State.Problem.Hint);
    }

    [Theory]
    [InlineData("wait,outer")]
    [InlineData("wait,outer,old")]
    [InlineData("unbegun")]
    [InlineData("unbegun,old")]
    public async Task AStopWhileItStarts(string words)
    {
        NotOnWindows(words);
        await using var rig = new Rig(words);
        rig.Fake.Go("cleanup");
        await rig.Run.StartAsync();
        await rig.Fake.UntilAsync(() => rig.Fake.Has("at-host") || rig.Log.Lines().Contains("Looking around"));
        await Rig.SoonAsync(rig.Run.StopAsync());
        Assert.Equal((DevPhase.Stopped, null), (rig.State.Phase, rig.State.Problem));
    }

    [Theory]
    [InlineData("outer")]
    [InlineData("old")]
    public async Task AStopRightAfterTheStart(string words)
    {
        NotOnWindows(words);
        await using var rig = new Rig(words);
        var start = rig.Run.StartAsync();
        await Rig.SoonAsync(rig.Run.StopAsync());
        await Rig.SoonAsync(start);
        Assert.Equal(DevPhase.Stopped, rig.State.Phase);
    }

    [Fact]
    public async Task ASigtermBeforeItListensIsAStop()
    {
        NotOnWindows("early,old");
        await using var rig = new Rig("early,old");
        await rig.Run.StartAsync();
        await rig.Fake.UntilAsync(() => rig.Fake.Has("at-never"));
        await Rig.SoonAsync(rig.Run.StopAsync());
        Assert.Equal((DevPhase.Stopped, null), (rig.State.Phase, rig.State.Problem));
    }

    [Fact]
    public async Task ItStartsAgainAfterItsEndWithTheSameLog()
    {
        await using var rig = new Rig("child");
        var starts = Enumerable.Range(0, 10).Select(_ => Task.Run(rig.Run.StartAsync)).ToArray();
        await Rig.SoonAsync(Task.WhenAll(starts));
        await rig.UntilAsync(DevPhase.Running);
        Assert.Equal((1, 1), (rig.Fake.Finds, rig.Fake.Begun("cli")));
        await Rig.SoonAsync(rig.Run.StopAsync());
        await rig.Run.StartAsync();
        await rig.UntilAsync(DevPhase.Running);
        Assert.Equal(2, rig.Fake.Begun("cli"));
        Assert.Single(rig.Log.Lines(), l => l.StartsWith("> Started at ", StringComparison.Ordinal));
        Assert.Single(rig.Log.Lines(), l => l.StartsWith("> Started again at ", StringComparison.Ordinal));
        await Rig.SoonAsync(rig.Run.DisposeAsync().AsTask());
        Assert.Equal(DevPhase.Stopped, rig.State.Phase);
        await rig.Run.StartAsync();
        Assert.Equal(2, rig.Fake.Begun("cli"));
    }

    [Theory]
    [InlineData("wait,child", false)]
    [InlineData("wait,child,outer", false)]
    [InlineData("wait,child,old", false)]
    [InlineData("wait,child,old,outer", false)]
    [InlineData("wait,child,deaf,outer", false)]
    [InlineData("wait,child,outer", true)]
    public async Task AbandonedItEndsAtOnceAndSaysWhatIsLeft(string words, bool windows)
    {
        NotOnWindows(words);
        await using var rig = new Rig(words, windows ? true : null);
        rig.Fake.Go("host", "running");
        await rig.Run.StartAsync();
        await rig.UntilAsync(DevPhase.Running);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Run.AbandonAsync());
        var stop = rig.Run.StopAsync();
        if (!words.Contains("deaf", StringComparison.Ordinal))
        {
            await rig.Fake.UntilAsync(() => rig.Fake.Has("at-cleanup"));
        }
        await Rig.SoonAsync(Task.WhenAll(rig.Run.AbandonAsync(), rig.Run.AbandonAsync(), stop));
        Assert.Equal(DevPhase.Failed, rig.State.Phase);
        Assert.Contains("aronia-dev-site may still be running", rig.State.Problem!.Message, StringComparison.Ordinal);
        Assert.Contains(rig.Log.Lines(), l => l.StartsWith("> Ended before the cleanup was done.", StringComparison.Ordinal) && l.Contains("aronia-dev-site", StringComparison.Ordinal));
        await rig.Fake.AllEndedAsync();
    }

    [Theory]
    [InlineData(ToolSource.DotnetTool, "1.0.0-beta.1", "dotnet tool update --local aronia.cli --prerelease")]
    [InlineData(ToolSource.NpmPackage, "1.0.0", "npm install --save-exact aronia-cms")]
    [InlineData(ToolSource.Path, null, "dotnet tool update -g aronia.cli")]
    public async Task AnOlderCliIsNotStartedOnWindows(ToolSource source, string? version, string update)
    {
        await using var rig = new Rig("old", windows: true, source: source, version: version);
        var problem = await rig.FailsAsync();
        Assert.Equal(("This version of the aronia CLI can't be stopped from a window.", update), (problem.Message, problem.Hint));
        Assert.Equal(1, rig.Fake.Begun("cli"));
    }

    [Fact]
    public async Task WithoutTrustOrACliItSaysSoAndStartsNothing()
    {
        await using var rig = new Rig("child", trust: false);
        Assert.Equal(Failure.Refused, (await rig.FailsAsync()).Failure);
        Assert.Equal(0, rig.Fake.Finds);
        rig.Fake.Runner.Trust(rig.Fake.Project);
        rig.Fake.Problem = new DevToolsException(Failure.NotFound, "None here.");
        Assert.Same(rig.Fake.Problem, await rig.FailsAsync());
        Assert.Equal(0, rig.Fake.Begun("cli"));
    }

    [Fact]
    public async Task AChildThatHoldsTheOutputDoesNotHoldTheEnd()
    {
        await using var rig = new Rig("left");
        await rig.Run.StartAsync();
        await rig.UntilAsync(DevPhase.Running);
        await rig.Fake.UntilAsync(() => rig.Fake.Begun("child") == 1);
        await Rig.SoonAsync(rig.Run.StopAsync());
        Assert.Equal(DevPhase.Stopped, rig.State.Phase);
        Assert.Single(rig.Fake.Alive());
        rig.Fake.KillAll();
    }

    /// <summary>The CLI under it still gets the end of its input, so nothing is left.</summary>
    [Fact]
    public async Task WhenOnlyTheOuterProcessIsKilledTheInnerOneStops()
    {
        await using var rig = new Rig("outer,child");
        await rig.Run.StartAsync();
        await rig.UntilAsync(DevPhase.Running);
        var outer = FakeProject.IdIn(Directory.GetFiles(rig.Fake.Folder, "outer-*.lock").Single());
        using (var process = Process.GetProcessById(outer))
        {
            process.Kill();
        }
        await rig.UntilAsync(DevPhase.Failed);
        await rig.Fake.AllEndedAsync();
    }

    [Fact]
    public async Task AnotherProcessDoesNotHoldTheInputOpen()
    {
        await using var rig = new Rig("child");
        await rig.Run.StartAsync();
        await rig.UntilAsync(DevPhase.Running);
        await using var other = new Rig("wait");
        await other.Run.StartAsync();
        await other.Fake.UntilAsync(() => other.Fake.Has("at-host"));
        await Rig.SoonAsync(rig.Run.StopAsync());
        Assert.True(rig.Fake.Has("input-ended"));
        Assert.Equal(DevPhase.Stopped, rig.State.Phase);
        Assert.NotEmpty(other.Fake.Alive());
        Assert.False(other.Fake.Has("input-ended"));
    }

    [Fact]
    public async Task AMillionLinesPassWhileTheWindowIsStuck()
    {
        await using var rig = new Rig("flood");
        using var stuck = new ManualResetEventSlim();
        var raised = 0;
        rig.Run.Changed += () =>
        {
            Interlocked.Increment(ref raised);
            stuck.Wait();
        };
        try
        {
            await rig.Run.StartAsync();
            await rig.UntilAsync(DevPhase.Running);
            Assert.True(rig.Log.Count >= 1_000_000);
            await Rig.SoonAsync(rig.Run.StopAsync());
            Assert.Equal(1, raised);
        }
        finally
        {
            stuck.Set();
        }
        // What came while it was stuck is told once more.
        await rig.Fake.UntilAsync(() => Volatile.Read(ref raised) >= 2);
    }

    [Fact]
    public async Task ALogThatFailsDoesNotHoldDevBack()
    {
        await using var rig = new Rig("flood");
        rig.Log.Broken = true;
        await rig.Run.StartAsync();
        await rig.Fake.UntilAsync(() => rig.Fake.Begun("cli") == 1);
        await Rig.SoonAsync(rig.Run.StopAsync());
        Assert.Equal(DevPhase.Failed, rig.State.Phase);
        Assert.Contains("The log is broken.", rig.State.Problem!.Message, StringComparison.Ordinal);
    }

    /// <summary>The window is a second run of this test program, which <see cref="AsTheWindow"/> makes one.</summary>
    [Theory]
    [InlineData("outer,child", DevPhase.Running)]
    [InlineData("outer,child,wait", DevPhase.Starting)]
    public async Task NothingIsLeftWhenTheWindowIsKilled(string words, DevPhase phase)
    {
        await using var fake = new FakeProject(words);
        fake.Go("cleanup");
        var info = new ProcessStartInfo(fake.Program) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        info.ArgumentList.Add(typeof(DevRunTests).Assembly.Location);
        info.ArgumentList.Add("--filter-method");
        info.ArgumentList.Add($"*.{nameof(DevRunTests)}.{nameof(AsTheWindow)}");
        info.Environment[Window] = $"{words}|{phase}|{fake.Folder}";
        using var window = Process.Start(info)!;
        var output = window.StandardOutput.ReadToEndAsync();
        _ = window.StandardError.ReadToEndAsync();
        try
        {
            await fake.UntilAsync(() => fake.Has("window-ready") || window.HasExited);
            Assert.True(!window.HasExited, window.HasExited ? await output : "");
            Assert.Equal(3, fake.Alive().Count);
        }
        finally
        {
            window.Kill();
        }
        await window.WaitForExitAsync();
        await fake.AllEndedAsync();
        Assert.True(fake.Has("input-ended"));
    }

    /// <summary>Not a test by itself: it starts dev and waits to be killed.</summary>
    [Fact]
    public async Task AsTheWindow()
    {
        if (Environment.GetEnvironmentVariable(Window)?.Split('|') is not [var words, var phase, var folder])
        {
            return;
        }
        var rig = new Rig(words, folder: folder);
        await rig.Run.StartAsync();
        await rig.UntilAsync(Enum.Parse<DevPhase>(phase));
        await rig.Fake.UntilAsync(() => rig.Fake.Begun("child") == 1);
        await File.WriteAllTextAsync(Path.Combine(folder, "window-ready"), "");
        await Task.Delay(TimeSpan.FromMinutes(5));
    }
}
