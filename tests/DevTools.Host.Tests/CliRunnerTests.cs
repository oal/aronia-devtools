#pragma warning disable xUnit1051
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>A project whose CLI is <c>DevTools.FakeCli</c>. At the end it checks that every process has ended, and ends those that haven't.</summary>
internal sealed class FakeProject : IAsyncDisposable
{
    /// <summary>For what must happen at some time. The machine may be busy.</summary>
    public const int Patience = 120_000;

    private readonly TempDirectory _root = new();
    private readonly bool _keep;

    /// <param name="windows">Null is as the system is.</param>
    /// <param name="folder">A folder that another process made, which is then left as it is.</param>
    public FakeProject(string words, string[]? arguments = null, bool? windows = null, string? folder = null, string name = "site",
        ToolSource source = ToolSource.DotnetTool, string? version = "1.0.0", TimeSpan? doctorLimit = null, TimeSpan? planLimit = null)
    {
        _keep = folder is not null;
        Folder = folder ?? Directory.CreateDirectory(Path.Combine(_root.Path, "cli")).FullName;
        var site = Directory.CreateDirectory(Path.Combine(_root.Path, name)).FullName;
        Project = new Project(site, name, [new("local", new("http://localhost:5180/"), null, false), new("live", new("https://example.com/"), null, false)])
        {
            Tool = new(source, "dotnet aronia", version),
        };
        string[] first = [Path.Combine(AppContext.BaseDirectory, "DevTools.FakeCli.dll"), words, Folder, .. arguments ?? []];
        Runner = new CliRunner(TestCli.Make(Path.Combine(_root.Path, "config"), _root.Path, Variables), project =>
        {
            Finds++;
            return Problem is null ? (new ToolFinder.Found(Project.Tool!, Program, first), null) : (null, Problem);
        })
        { Windows = windows ?? OperatingSystem.IsWindows(), DoctorLimit = doctorLimit ?? TimeSpan.FromMinutes(2), PlanLimit = planLimit ?? TimeSpan.FromMinutes(5) };
    }

    /// <summary>The <c>dotnet</c> that runs these tests.</summary>
    public string Program { get; set; } = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    public Dictionary<string, string?> Variables { get; } = [];
    public string Root => _root.Path;
    public string Folder { get; }
    public Project Project { get; }
    public CliRunner Runner { get; }
    public DevToolsException? Problem { get; set; }
    public int Finds { get; private set; }

    /// <summary>How many of a kind have begun: <c>cli</c>, <c>outer</c> or <c>child</c>.</summary>
    public int Begun(string kind) => Directory.GetFiles(Folder, kind + "-*.lock").Length;

    public bool Has(string file) => File.Exists(Path.Combine(Folder, file));

    public void Go(params string[] steps)
    {
        foreach (var step in steps)
        {
            File.WriteAllText(Path.Combine(Folder, "go-" + step), "");
        }
    }

    public Task UntilAsync(Func<bool> condition) => Sample.WaitUntilAsync(condition, Patience);

    /// <summary>The ids of those that still live. Each holds its file until it ends, in whatever way that happens.</summary>
    public List<int> Alive()
    {
        var alive = new List<int>();
        foreach (var file in Directory.GetFiles(Folder, "*.lock"))
        {
            try
            {
                using var _ = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                alive.Add(IdIn(file));
            }
        }
        return alive;
    }

    public static int IdIn(string file)
    {
        using var read = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var text = new StreamReader(read);
        return int.Parse(text.ReadToEnd(), CultureInfo.InvariantCulture);
    }

    public Task AllEndedAsync() => UntilAsync(() => Alive().Count == 0);

    /// <summary>Kills those that live. Each holds its lock, so the ids are theirs.</summary>
    public void KillAll()
    {
        foreach (var id in Alive())
        {
            try
            {
                using var process = Process.GetProcessById(id);
                process.Kill();
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                // It ended meanwhile.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_keep)
        {
            try
            {
                await Sample.WaitUntilAsync(() => Alive().Count == 0, 30_000);
            }
            finally
            {
                KillAll();
            }
        }
        _root.Dispose();
    }
}

public class CliRunnerTests
{
    private static readonly Uri Local = new("http://localhost:5180/");

    private static async Task<JsonElement> DoctorAsync(FakeProject fake, Uri? address = null)
    {
        using var answer = await fake.Runner.DoctorAsync(fake.Project, address ?? Local, default);
        Assert.Equal(5, answer.ExitCode);
        Assert.NotNull(answer.Envelope);
        return answer.Envelope.RootElement.GetProperty("data").Clone();
    }

    [Fact]
    public async Task DoctorGetsItsArgumentsTheFolderAndAClosedInput()
    {
        await using var fake = new FakeProject("plain", name: "a site; $(touch x) %PATH% 'q'");
        fake.Runner.Trust(fake.Project);
        var data = await DoctorAsync(fake, new Uri("https://example.com"));
        Assert.Equal(["doctor", "--json", "--env", "https://example.com/"], data.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()));
        Assert.True(data.GetProperty("inputEnded").GetBoolean());
        Assert.Equal(fake.Project.Folder, data.GetProperty("folder").GetString());
    }

    [Fact]
    public async Task ArgumentsArriveAsTheyWere()
    {
        string[] odd = ["two words", "\"quoted\" 'and' \\\"more\\", ";", "$(touch here)", "`id`", "%PATH%", "a\nb", "", "*", "--x=&|<>", "é\u202e"];
        await using var fake = new FakeProject("plain", odd);
        fake.Runner.Trust(fake.Project);
        var data = await DoctorAsync(fake);
        Assert.Equal([.. odd, "doctor", "--json", "--env", Local.AbsoluteUri], data.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()));
        Assert.Empty(Directory.GetFileSystemEntries(fake.Project.Folder));
    }

    [Theory]
    [InlineData(null, "0")]
    [InlineData("1", "1")]
    [InlineData("true", "0")]
    public async Task TheTokenOfThisWindowStaysHere(string? agent, string expected)
    {
        await using var fake = new FakeProject("plain");
        fake.Variables["ARONIA_AGENT"] = agent;
        fake.Runner.Trust(fake.Project);
        string[] names = ["ARONIA_TOKEN", "ARONIA_ENV", "ARONIA_COMMAND", "ARONIA_AGENT", "DEVTOOLS_TEST"];
        var before = names.Select(Environment.GetEnvironmentVariable).ToArray();
        JsonElement environment;
        try
        {
            foreach (var name in names)
            {
                Environment.SetEnvironmentVariable(name, "made-up");
            }
            environment = (await DoctorAsync(fake)).GetProperty("environment");
        }
        finally
        {
            foreach (var (name, value) in names.Zip(before))
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
        Assert.Equal([null, null, null, expected, "made-up"], names.Select(n => environment.GetProperty(n).GetString()));
    }

    [Fact]
    public async Task AnUntrustedProjectStartsNothing()
    {
        await using var fake = new FakeProject("plain");
        await RefusedAsync(() => fake.Runner.DoctorAsync(fake.Project, Local, default));
        Assert.Throws<DevToolsException>(() => fake.Runner.Dev(fake.Project, true));
        // Trust comes first: the address isn't looked at, and neither is the CLI.
        await RefusedAsync(() => fake.Runner.DoctorAsync(fake.Project, new("https://example.org/"), default));
        Assert.Equal(0, fake.Finds);
        Assert.Equal(0, fake.Begun("cli"));
    }

    [Fact]
    public async Task TrustIsForTheFolderAndNotForItsPath()
    {
        await using var fake = new FakeProject("plain");
        var one = Directory.CreateDirectory(Path.Combine(fake.Root, "one")).FullName;
        var two = Directory.CreateDirectory(Path.Combine(fake.Root, "two")).FullName;
        var link = Path.Combine(fake.Root, "link");
        Directory.CreateSymbolicLink(link, one);
        fake.Runner.Trust(fake.Project with { Folder = link });

        // The same folder through its own path runs, in its real place.
        using (var answer = await fake.Runner.DoctorAsync(fake.Project with { Folder = one }, Local, default))
        {
            Assert.Equal(one, answer.Envelope!.RootElement.GetProperty("data").GetProperty("folder").GetString());
        }
        Assert.Equal(1, fake.Begun("cli"));

        // The same path to another folder doesn't.
        Directory.Delete(link);
        Directory.CreateSymbolicLink(link, two);
        foreach (var folder in new[] { link, two, one + "/../two", one + "x", "one", "", Path.Combine(one, "below") })
        {
            await RefusedAsync(() => fake.Runner.DoctorAsync(fake.Project with { Folder = folder }, Local, default));
        }
        Assert.Equal(1, fake.Begun("cli"));
    }

    [Fact]
    public async Task OnlyTheProjectsOwnEnvironmentsAreChecked()
    {
        await using var fake = new FakeProject("plain");
        fake.Runner.Trust(fake.Project);
        foreach (var address in new[] { "https://example.org/", "https://example.com/other", "http://example.com/" })
        {
            await RefusedAsync(() => fake.Runner.DoctorAsync(fake.Project, new(address), default));
        }
        Assert.Equal(0, fake.Begun("cli"));
        // Equal to one of them for .NET, but it is the project's own that is sent.
        var data = await DoctorAsync(fake, new("https://someone:secret@example.com/#x"));
        Assert.Equal("https://example.com/", data.GetProperty("arguments")[3].GetString());
    }

    [Fact]
    public async Task ACliThatIsMissingOrHasNoPathIsNotStarted()
    {
        await using var fake = new FakeProject("plain") { Problem = new DevToolsException(Failure.NotFound, "None here.", "install it") };
        fake.Runner.Trust(fake.Project);
        Assert.Same(fake.Problem, await Assert.ThrowsAsync<DevToolsException>(() => fake.Runner.DoctorAsync(fake.Project, Local, default)));
        fake.Problem = null;
        fake.Program = "dotnet";
        await RefusedAsync(() => fake.Runner.DoctorAsync(fake.Project, Local, default));
        fake.Program = Path.Combine(fake.Root, "gone");
        Assert.Contains("couldn't start", (await Assert.ThrowsAsync<DevToolsException>(() => fake.Runner.DoctorAsync(fake.Project, Local, default))).Message, StringComparison.Ordinal);
        // Looked for before each start.
        Assert.Equal(3, fake.Finds);
    }

    [Fact]
    public async Task TheLastEnvelopeCountsAndNotWhatIsAroundIt()
    {
        await using var fake = new FakeProject("noise");
        fake.Runner.Trust(fake.Project);
        Assert.Equal(JsonValueKind.Object, (await DoctorAsync(fake)).ValueKind);
    }

    [Fact]
    public async Task TheEndOfALargeAnswerIsKept()
    {
        await using var fake = new FakeProject("large");
        fake.Runner.Trust(fake.Project);
        Assert.Equal(JsonValueKind.Object, (await DoctorAsync(fake)).ValueKind);
    }

    [Fact]
    public async Task WithoutAnEnvelopeThereIsTheEndOfStderr()
    {
        await using var fake = new FakeProject("quiet");
        fake.Runner.Trust(fake.Project);
        using var answer = await fake.Runner.DoctorAsync(fake.Project, Local, default);
        Assert.Equal(3, answer.ExitCode);
        Assert.Null(answer.Envelope);
        Assert.EndsWith("é\\u001b[31mthe end", answer.Error, StringComparison.Ordinal);
        Assert.DoesNotContain('\ufffd', answer.Error);
        Assert.InRange(Encoding.UTF8.GetByteCount(answer.Error), 8000, 8200);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelledOrSlowDoctorEndsWithItsWholeTree(bool cancelled)
    {
        await using var fake = new FakeProject("outer,hang", doctorLimit: cancelled ? null : TimeSpan.FromSeconds(3));
        fake.Runner.Trust(fake.Project);
        using var cancel = new CancellationTokenSource();
        var doctor = fake.Runner.DoctorAsync(fake.Project, Local, cancel.Token);
        if (cancelled)
        {
            await fake.UntilAsync(() => fake.Begun("child") == 1);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => doctor);
        }
        else
        {
            Assert.Contains("too long", (await Assert.ThrowsAsync<DevToolsException>(() => doctor)).Message, StringComparison.Ordinal);
        }
        await fake.AllEndedAsync();
    }

    [Fact]
    public async Task TheCommandsForPlansGetExactlyTheseArguments()
    {
        await using var fake = new FakeProject("plain");
        fake.Runner.Trust(fake.Project);
        var plan = Path.Combine(fake.Root, "a plan; $(touch x).yaml");
        string[] address = ["--json", "--env", "http://localhost:5180/"];
        (await fake.Runner.CheckPlanAsync(fake.Project, Local, plan, default)).Dispose();
        (await fake.Runner.TryPlanAsync(fake.Project, Local, plan, default)).Dispose();
        (await fake.Runner.ApplyPlanAsync(fake.Project, Local, plan, "a-key", null)).Dispose();
        (await fake.Runner.ApplyPlanAsync(fake.Project, Local, plan, "a-key", "a-token")).Dispose();
        (await fake.Runner.ExportIntoAsync(fake.Project, Local, plan, default)).Dispose();
        (await fake.Runner.WhoAsync(fake.Project, new("https://example.com/"), default)).Dispose();
        (await fake.Runner.CheckPlanAsync(fake.Project, Local, plan, default, publish: false)).Dispose();
        (await fake.Runner.TryPlanAsync(fake.Project, Local, plan, default, publish: false, sends: true)).Dispose();
        (await fake.Runner.ApplyPlanAsync(fake.Project, Local, plan, "a-key", "a-token", publish: false)).Dispose();
        string[][] expected =
        [
            ["check", "apply", plan, "--check", .. address],
            ["try", "apply", plan, "--dry-run", .. address],
            ["apply", "apply", plan, "--no-wait", "--idempotency-key", "a-key", .. address],
            ["apply", "apply", plan, "--no-wait", "--idempotency-key", "a-key", "--confirm", "a-token", .. address],
            ["export", "export", "--into", plan, .. address],
            ["who", "whoami", "--json", "--env", "https://example.com/"],
            ["check", "apply", plan, "--check", "--no-publish", .. address],
            ["try", "apply", plan, "--dry-run", "--no-publish", .. address],
            ["apply", "apply", plan, "--no-wait", "--idempotency-key", "a-key", "--no-publish", "--confirm", "a-token", .. address],
        ];
        Assert.Equal(expected, File.ReadLines(Path.Combine(fake.Folder, "calls")).Select(l => JsonDocument.Parse(l).RootElement.EnumerateArray().Select(a => a.GetString()!).ToArray()));
    }

    [Fact]
    public async Task PlansNeedTrustAProjectsAddressAndAWholePath()
    {
        await using var fake = new FakeProject("plain");
        var plan = Path.Combine(fake.Root, "plan.yaml");
        await RefusedAsync(() => fake.Runner.ApplyPlanAsync(fake.Project, Local, plan, "a-key", null));
        await RefusedAsync(() => fake.Runner.ExportIntoAsync(fake.Project, Local, plan, default));
        fake.Runner.Trust(fake.Project);
        await RefusedAsync(() => fake.Runner.ApplyPlanAsync(fake.Project, new("https://example.org/"), plan, "a-key", null));
        await Assert.ThrowsAsync<ArgumentException>(() => fake.Runner.TryPlanAsync(fake.Project, Local, "--dry-run", default));
        Assert.Equal(0, fake.Begun("cli"));
    }

    [Fact]
    public async Task ACheckThatTakesTooLongEndsAndARealCallDoesNot()
    {
        await using var fake = new FakeProject("plain", planLimit: TimeSpan.FromSeconds(2));
        fake.Runner.Trust(fake.Project);
        var plan = Path.Combine(fake.Root, "plan.yaml");
        foreach (var name in new[] { "try", "apply" })
        {
            File.WriteAllText(Path.Combine(fake.Folder, "hold-" + name), "");
        }
        var apply = fake.Runner.ApplyPlanAsync(fake.Project, Local, plan, "a-key", null);
        await fake.UntilAsync(() => fake.Has("at-apply"));
        var problem = await Assert.ThrowsAsync<DevToolsException>(() => fake.Runner.TryPlanAsync(fake.Project, Local, plan, default));
        Assert.Contains("aronia apply took too long", problem.Message, StringComparison.Ordinal);
        Assert.False(apply.IsCompleted);
        // One that sends files has longer, half an hour unless a test says otherwise.
        Assert.Equal(TimeSpan.FromMinutes(30), fake.Runner.SendLimit);
        var sending = fake.Runner.TryPlanAsync(fake.Project, Local, plan, default, sends: true);
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.False(sending.IsCompleted);
        fake.Go("try");
        (await sending).Dispose();
        fake.Go("apply");
        (await apply).Dispose();
        await fake.AllEndedAsync();
    }

    [Fact]
    public void ATailKeepsTheLatestBytes()
    {
        var all = new List<byte>();
        var tail = new Tail(100);
        var random = new Random(1);
        for (var i = 0; i < 500; i++)
        {
            var bytes = new byte[random.Next(i % 50 == 0 ? 300 : 40)];
            random.NextBytes(bytes);
            tail.Add(bytes);
            all.AddRange(bytes);
            Assert.Equal(all.TakeLast(100), tail.ToArray());
        }
    }

    private static async Task RefusedAsync(Func<Task> call) => Assert.Equal(Failure.Refused, (await Assert.ThrowsAsync<DevToolsException>(call)).Failure);
}
