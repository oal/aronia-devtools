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
/// </list>
/// <see cref="Pace"/> is asked with <c>what</c>: <c>project</c> (about: folder), <c>setup</c> (about: environment),
/// <c>dev</c> (about: <c>start</c>, <c>saved</c>, <c>running</c> or <c>crash</c>), <c>stop</c> (about: project name) and
/// <c>abandon</c> (about: project name).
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

    private const string NotYet = "The demo can't do this yet.";

    public string? WhyNot(Project project, IWorkspace? workspace, ProjectWork work) => NotYet;

    public Task<Review> CheckAsync(Project project, IWorkspace workspace, ProjectWork work, string? plan, CancellationToken ct) =>
        Task.FromException<Review>(new DevToolsException(Failure.Refused, NotYet));

    public Task<Outcome> RunAsync(Review review, CancellationToken ct, IProgress<WorkStep>? progress = null) =>
        Task.FromResult<Outcome>(new Outcome.Refused(new DevToolsException(Failure.Refused, NotYet)));

    public void Leave(Review review)
    {
        // The demo makes no review of a project's work yet.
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
