using System.Globalization;
using System.Text.Json;
using Aronia.Cli;
using Aronia.Cli.Output;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>What a dev's output goes to. <see cref="LogBuffer"/> in the app, and tests give one of their own.</summary>
internal interface IDevLog
{
    ILog Log { get; }
    void Write(ReadOnlySpan<byte> bytes);
    void Say(string line);
    event Action<string>? Own;
}

/// <summary>One <c>aronia dev</c>, started and stopped through <see cref="CliRunner"/>.</summary>
internal sealed class DevRun : IDevRun
{
    private const int OutputLimit = 1024 * 1024;
    private const string ContainerLine = "Postgres: container ";

    private readonly Project _project;
    private readonly CliRunner _runner;
    private readonly IDevLog _log;
    private readonly Lock _gate = new();
    private volatile DevState _state = new(DevPhase.NotStarted);
    private Run? _run;
    private bool _disposed;
    private int _raises;

    /// <summary>From a start to its end. With an older CLI that is two processes, one after the other.</summary>
    private sealed class Run
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CliProcess? Cli;
        public bool StopAsked;
        public Task? Abandon;

        /// <summary>Whether dev said that it began. Before that it has started nothing.</summary>
        public bool Began;
        public string? Container;
        public bool ToolsMissing;
    }

    public DevRun(Project project, CliRunner runner, IDevLog? log = null) => (_project, _runner, _log) = (project, runner, log ?? new BufferLog());

    public DevState State => _state;
    public ILog Log => _log.Log;
    public event Action? Changed;

    public Task StartAsync()
    {
        Run run;
        bool again;
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }
            if (Current is { } current)
            {
                return current.Started.Task;
            }
            again = _run is not null;
            _run = run = new Run();
            _state = new DevState(DevPhase.Starting, Since: DateTimeOffset.Now);
        }
        Raise();
        // Finding the CLI reads the disk, and the caller may be the window's own thread.
        _ = Task.Run(() => RunAsync(run, again));
        return run.Started.Task;
    }

    public Task StopAsync()
    {
        Run run;
        CliProcess? cli;
        lock (_gate)
        {
            if (Current is not { } current)
            {
                return Task.CompletedTask;
            }
            run = current;
            if (run.StopAsked)
            {
                return run.Done.Task;
            }
            run.StopAsked = true;
            cli = run.Cli;
            _state = _state with { Phase = DevPhase.Stopping, Since = DateTimeOffset.Now };
        }
        Raise();
        cli?.AskToStop();
        return run.Done.Task;
    }

    public Task AbandonAsync()
    {
        lock (_gate)
        {
            if (Current is not { } run)
            {
                return Task.CompletedTask;
            }
            if (!run.StopAsked)
            {
                throw new InvalidOperationException("Ask it to stop first.");
            }
            return run.Abandon ??= Task.Run(() => AbandonAsync(run));
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
        }
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>The run that hasn't ended. Read under the lock.</summary>
    private Run? Current => _run is { Done.Task.IsCompleted: false } run ? run : null;

    private async Task AbandonAsync(Run run)
    {
        CliProcess? cli;
        lock (_gate)
        {
            cli = run.Cli;
        }
        if (cli is not null)
        {
            await cli.EndNowAsync().ConfigureAwait(false);
        }
        await run.Done.Task.ConfigureAwait(false);
    }

    private async Task RunAsync(Run run, bool again)
    {
        void Own(string line) => ReadOwn(run, line);
        _log.Own += Own;
        DevState end;
        try
        {
            _log.Say($"{(again ? "Started again" : "Started")} at {DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)}");
            end = await FollowAsync(run).ConfigureAwait(false);
        }
        catch (DevToolsException e)
        {
            end = Failed(e);
        }
        catch (Exception e)
        {
            // Nobody waits for this task, so what isn't shown here is never seen.
            end = Failed(new DevToolsException(Failure.Unexpected, $"aronia dev couldn't be followed: {TerminalText.Safe(e.Message)}", inner: e));
        }
        _log.Own -= Own;
        lock (_gate)
        {
            _state = end with { SafeAfterCrash = _state.SafeAfterCrash, Since = DateTimeOffset.Now };
            run.Done.TrySetResult();
        }
        run.Started.TrySetResult();
        Raise();
    }

    private async Task<DevState> FollowAsync(Run run)
    {
        for (var stopOnInputEnd = true; ; stopOnInputEnd = false)
        {
            lock (_gate)
            {
                if (run.StopAsked)
                {
                    return new DevState(DevPhase.Stopped);
                }
            }
            using var cli = _runner.Dev(_project, stopOnInputEnd);
            bool stop, abandon;
            lock (_gate)
            {
                run.Cli = cli;
                (stop, abandon) = (run.StopAsked, run.Abandon is not null);
                _state = _state with { SafeAfterCrash = stopOnInputEnd ? null : false };
            }
            run.Started.TrySetResult();
            Raise();
            if (stop)
            {
                cli.AskToStop();
            }
            if (abandon)
            {
                _ = cli.EndNowAsync();
            }

            var output = new Tail(OutputLimit);
            Exception? logProblem = null;
            var exitCode = await cli.RunAsync(output.Add, bytes =>
            {
                // Reading goes on without the log, since dev stops when nobody reads what it writes.
                try
                {
                    if (logProblem is null)
                    {
                        _log.Write(bytes);
                    }
                }
                catch (Exception e)
                {
                    logProblem = e;
                }
            }, CancellationToken.None).ConfigureAwait(false);
            if (logProblem is not null)
            {
                throw logProblem;
            }

            var (envelope, rest) = CliAnswer.Split(output.ToArray());
            using var answer = envelope;
            var error = envelope is null ? null : ErrorOf(envelope.RootElement);
            if (stopOnInputEnd && error is { Code: "usage", Reason: "unknownOption" })
            {
                if (_runner.Windows)
                {
                    throw new DevToolsException(Failure.Refused, "This version of the aronia CLI can't be stopped from a window.", UpdateCommand());
                }
                _log.Say("This version of the aronia CLI doesn't stop when the window crashes. Started without that.");
                continue;
            }
            // What isn't the envelope would otherwise be lost, such as a message from dotnet. It waits until now, so that it never cuts a line of stderr.
            if (rest.Length > 0)
            {
                _log.Write(rest);
            }
            return EndOf(run, exitCode, envelope is not null, error);
        }
    }

    private DevState EndOf(Run run, int exitCode, bool answered, CliProblem? error)
    {
        bool stopAsked, abandoned, began, toolsMissing;
        string? container;
        lock (_gate)
        {
            (stopAsked, abandoned, began, container, toolsMissing) = (run.StopAsked, run.Abandon is not null, run.Began, run.Container, run.ToolsMissing);
        }
        if (answered && error is null)
        {
            return stopAsked ? new DevState(DevPhase.Stopped) : Failed(new DevToolsException(Failure.Unexpected, "aronia dev was stopped from outside this window."));
        }
        if (error is { Reason: "devAlreadyRunning" })
        {
            return new DevState(DevPhase.Elsewhere, Problem: TokenSource.Map(new CliProblemException(error)));
        }
        // Without an answer, 143 is a SIGTERM that came before the CLI listened for it.
        if (stopAsked && (error is { Code: "cancelled" } || (error is null && !began && exitCode == 143)))
        {
            return new DevState(DevPhase.Stopped);
        }
        if (error is not null)
        {
            return Failed(TokenSource.Map(new CliProblemException(error)));
        }
        if (abandoned)
        {
            var left = container is null ? "What it had started may still be running." : $"The container {container} may still be running.";
            _log.Say($"Ended before the cleanup was done. {left}");
            return Failed(new DevToolsException(Failure.Unexpected, $"aronia dev was ended before its cleanup was done. {left}",
                container is null ? null : $"Stop it with podman stop {container} or docker stop {container}. Its data stays."));
        }
        return Failed(toolsMissing
            ? new DevToolsException(Failure.NotFound, "The project's tools aren't installed yet.", "dotnet tool restore")
            : new DevToolsException(Failure.Unexpected, $"aronia dev ended without saying why (exit code {exitCode}).", "Its last lines are in the log."));
    }

    /// <summary>A line of dev's own, which a line of the host or the front end can't imitate.</summary>
    private void ReadOwn(Run run, string line)
    {
        lock (_gate)
        {
            if (line.StartsWith(ContainerLine, StringComparison.Ordinal))
            {
                run.Container = line[ContainerLine.Length..].Split(' ')[0];
            }
            else if (line.Contains("dotnet tool restore", StringComparison.Ordinal))
            {
                run.ToolsMissing = true;
                return;
            }
            var running = line.StartsWith("Running.", StringComparison.Ordinal);
            var ready = running || line == "Host: ready";
            if (!ready && run.Container is null && !line.StartsWith("Database: ", StringComparison.Ordinal))
            {
                return;
            }
            run.Began = true;
            var before = _state;
            var after = before with { SafeAfterCrash = run.Cli?.StopsWithInput };
            if (ready && before.Phase == DevPhase.Starting)
            {
                after = after with { HostReady = true };
                if (running)
                {
                    after = after with { Phase = DevPhase.Running, Since = DateTimeOffset.Now };
                }
            }
            if (after == before)
            {
                return;
            }
            _state = after;
        }
        Raise();
    }

    private static DevState Failed(DevToolsException problem) => new(DevPhase.Failed, Problem: problem);

    /// <summary>The problem of an envelope, or null when it is ok.</summary>
    private static CliProblem? ErrorOf(JsonElement envelope)
    {
        if (JsonValues.Bool(envelope, "ok"))
        {
            return null;
        }
        try
        {
            var error = envelope.TryGetProperty("error", out var value) ? value : default;
            return new CliProblem(JsonValues.String(error, "code") ?? "internal", JsonValues.String(error, "reason") ?? "",
                TerminalText.Safe(JsonValues.String(error, "message") ?? "aronia dev failed, and didn't say why."),
                JsonValues.String(error, "hint") is { } hint ? TerminalText.Safe(hint) : null);
        }
        catch (InvalidOperationException)
        {
            // Half a surrogate pair is JSON, but not text.
            return new CliProblem("internal", "", "aronia dev failed, and its answer couldn't be read.");
        }
    }

    /// <summary>As the CLI's own <c>UpdateCommand</c>, for the way this project gets it.</summary>
    private string UpdateCommand()
    {
        var prerelease = _project.Tool?.Version?.Contains('-', StringComparison.Ordinal) == true ? " --prerelease" : "";
        return _project.Tool?.Source switch
        {
            ToolSource.NpmPackage => "npm install --save-exact aronia-cms",
            ToolSource.Path => "dotnet tool update -g aronia.cli" + prerelease,
            _ => "dotnet tool update --local aronia.cli" + prerelease,
        };
    }

    /// <summary>
    /// Raises <see cref="Changed"/> on another thread, where a slow window can't hold back the reading. Changes that come while it is raised are told
    /// as one.
    /// </summary>
    private void Raise()
    {
        if (Interlocked.Increment(ref _raises) != 1)
        {
            return;
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            int told;
            do
            {
                told = Volatile.Read(ref _raises);
                Changed?.Invoke();
            }
            while (Interlocked.CompareExchange(ref _raises, 0, told) != told);
        });
    }

    private sealed class BufferLog : IDevLog
    {
        private readonly LogBuffer _buffer = new();
        public ILog Log => _buffer;
        public void Write(ReadOnlySpan<byte> bytes) => _buffer.Write(bytes);
        public void Say(string line) => _buffer.Say(line);
        public event Action<string>? Own { add => _buffer.Own += value; remove => _buffer.Own -= value; }
    }
}
