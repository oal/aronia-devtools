using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Aronia.Cli;
using Aronia.Cli.Output;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>The last envelope a command wrote on stdout, its exit code, and the end of stderr for when there is no envelope.</summary>
internal sealed record CliAnswer(int ExitCode, JsonDocument? Envelope, string Error) : IDisposable
{
    /// <summary>Finds the last line that is an envelope. <c>Others</c> is the output without it.</summary>
    public static (JsonDocument? Envelope, byte[] Others) Split(byte[] output)
    {
        for (var end = output.Length; end > 0;)
        {
            var start = output.AsSpan(0, end - 1).LastIndexOf((byte)'\n') + 1;
            if (Envelope(output.AsMemory(start, end - start)) is { } envelope)
            {
                return (envelope, [.. output.AsSpan(0, start), .. output.AsSpan(end)]);
            }
            end = start;
        }
        return (null, output);

        static JsonDocument? Envelope(ReadOnlyMemory<byte> line)
        {
            if (!line.Span.TrimStart(" \t\r\n"u8).StartsWith("{"u8))
            {
                return null;
            }
            try
            {
                var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    return document;
                }
                document.Dispose();
            }
            catch (JsonException)
            {
                // An ordinary line that begins with a brace.
            }
            return null;
        }
    }

    public void Dispose() => Envelope?.Dispose();
}

/// <summary>
/// The one place that starts the project's CLI, from a fixed list of commands. A test fails when another file starts a process. This one also starts the person's
/// shell (<see cref="LoginShell"/>).
/// </summary>
internal sealed class CliRunner
{
    /// <summary>What <c>aronia dev</c> takes to stop when its input ends. CLIs from before it answer <c>unknownOption</c>, and start nothing.</summary>
    private const string StopOnInputEnd = "--stop-on-stdin-end";

    private const int AnswerLimit = 16 * 1024 * 1024;
    private const int ErrorLimit = 8 * 1024;

    private readonly CliContext _context;
    private readonly Func<Project, (ToolFinder.Found? Tool, DevToolsException? Problem)> _find;
    private readonly ToolPath _path;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _trusted = new(StringComparer.Ordinal);

    /// <param name="find">Finds the project's CLI. Null is <see cref="ToolFinder"/>, and tests give a program of their own.</param>
    /// <param name="path">The PATH for the CLI and what it starts. Null is this window's own.</param>
    public CliRunner(CliContext context, Func<Project, (ToolFinder.Found? Tool, DevToolsException? Problem)>? find = null, ToolPath? path = null)
    {
        _context = context;
        _path = path ?? new(context.GetEnvironmentVariable);
        _find = find ?? (project => ToolFinder.Find(project.Folder, project.Dev?.WebFolder, _path.Full));
    }

    /// <summary>Whether the CLI signs in as an agent, as this window does.</summary>
    public bool Agent => _context.GetEnvironmentVariable("ARONIA_AGENT") == "1";

    /// <summary>Windows has no signal that asks a process to end. Tests set it.</summary>
    public bool Windows { get; init; } = OperatingSystem.IsWindows();

    public TimeSpan DoctorLimit { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>For checking a plan and for the export, and not for the real call.</summary>
    public TimeSpan PlanLimit { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>For checking a plan whose files are sent first.</summary>
    public TimeSpan SendLimit { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>The person said that this project's code may run. Without it every command refuses.</summary>
    public void Trust(Project project)
    {
        var folder = RealPath(project.Folder) ?? throw new DevToolsException(Failure.NotFound, $"The folder {TerminalText.Safe(project.Folder)} isn't there.");
        lock (_gate)
        {
            _trusted.Add(folder);
        }
    }

    /// <summary><c>aronia dev</c>, started. The caller asks it to stop and waits for it.</summary>
    /// <param name="stopOnInputEnd">Whether it is started so that it stops when its input closes. Otherwise it is asked with SIGTERM.</param>
    public CliProcess Dev(Project project, bool stopOnInputEnd) => Start(project, stopOnInputEnd ? ["dev", StopOnInputEnd] : ["dev"], stopOnInputEnd);

    /// <summary><c>aronia doctor</c> for one of the project's environments.</summary>
    public Task<CliAnswer> DoctorAsync(Project project, Uri environment, CancellationToken ct) => AskAsync(project, environment, ["doctor"], DoctorLimit, ct);

    /// <summary><c>aronia whoami</c>: the person that the CLI is signed in as at an environment, and what that host says it is.</summary>
    public Task<CliAnswer> WhoAsync(Project project, Uri environment, CancellationToken ct) => AskAsync(project, environment, ["whoami"], DoctorLimit, ct);

    /// <summary><c>aronia apply --check</c>: whether a plan holds together. The host only reads.</summary>
    /// <param name="plan">The plan's absolute path in a <see cref="PlanCopy"/>, here and below.</param>
    /// <param name="publish">False leaves out the publishing that the plan asks for. A review's check and its real call must have the same.</param>
    public Task<CliAnswer> CheckPlanAsync(Project project, Uri environment, string plan, CancellationToken ct, bool publish = true) =>
        AskAsync(project, environment, ["apply", Absolute(plan), "--check", .. Publishing(publish)], PlanLimit, ct);

    /// <summary><c>aronia apply --dry-run</c>. It uploads the files that the host doesn't have.</summary>
    /// <param name="sends">Whether there are files to upload, which takes longer.</param>
    public Task<CliAnswer> TryPlanAsync(Project project, Uri environment, string plan, CancellationToken ct, bool publish = true, bool sends = false) =>
        AskAsync(project, environment, ["apply", Absolute(plan), "--dry-run", .. Publishing(publish)], sends ? SendLimit : PlanLimit, ct);

    /// <summary><c>aronia export --into</c>: writes the environment's content into the plan and the files beside it. It changes nothing on the host.</summary>
    public Task<CliAnswer> ExportIntoAsync(Project project, Uri environment, string plan, CancellationToken ct) =>
        AskAsync(project, environment, ["export", "--into", Absolute(plan)], PlanLimit, ct);

    /// <summary>
    /// <c>aronia apply</c> for real, only for a review that a person agreed to. It has no limit and isn't cancelled: who stops waiting leaves it running.
    /// Throws <see cref="DevToolsException"/> only when it didn't start.
    /// </summary>
    public Task<CliAnswer> ApplyPlanAsync(Project project, Uri environment, string plan, string key, string? confirmToken, bool publish = true) =>
        AskAsync(project, environment, ["apply", Absolute(plan), "--no-wait", "--idempotency-key", key, .. Publishing(publish), .. confirmToken is null ? Array.Empty<string>() : ["--confirm", confirmToken]],
            Timeout.InfiniteTimeSpan, CancellationToken.None);

    /// <summary>As the CLI's own <c>UpdateCommand</c>, for the way this project gets it.</summary>
    public static string UpdateCommand(Project project)
    {
        var prerelease = project.Tool?.Version?.Contains('-', StringComparison.Ordinal) == true ? " --prerelease" : "";
        return project.Tool?.Source switch
        {
            ToolSource.NpmPackage => "npm install --save-exact aronia-cms",
            ToolSource.Path => "dotnet tool update -g aronia.cli" + prerelease,
            _ => "dotnet tool update --local aronia.cli" + prerelease,
        };
    }

    private static string[] Publishing(bool publish) => publish ? [] : ["--no-publish"];

    /// <summary>A path that begins with a dash would be an option.</summary>
    private static string Absolute(string plan) => Path.IsPathFullyQualified(plan) ? plan : throw new ArgumentException("The plan's path isn't absolute.", nameof(plan));

    /// <summary>Runs a command that answers and ends. One that is cancelled or takes too long is killed with all it started.</summary>
    private async Task<CliAnswer> AskAsync(Project project, Uri environment, string[] command, TimeSpan longest, CancellationToken ct)
    {
        Trusted(project);
        // The project's own Uri: two are equal when only their user or fragment differs.
        var address = project.Environments.FirstOrDefault(e => e.Url == environment)?.Url
            ?? throw new DevToolsException(Failure.Refused, "That address isn't one of the project's environments.");
        ct.ThrowIfCancellationRequested();

        using var process = await Task.Run(() => Start(project, [.. command, "--json", "--env", address.AbsoluteUri], stopsWithInput: true), CancellationToken.None).ConfigureAwait(false);
        process.CloseInput();
        Tail output = new(AnswerLimit), error = new(ErrorLimit);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(longest);
        int exitCode;
        try
        {
            exitCode = await process.RunAsync(output.Add, error.Add, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.KillTree();
            ct.ThrowIfCancellationRequested();
            throw new DevToolsException(Failure.Unexpected, $"aronia {command[0]} took too long, so it was ended.", "Run it in a terminal to see where it stops.");
        }
        return new CliAnswer(exitCode, CliAnswer.Split(output.ToArray()).Envelope, TerminalText.Safe(error.ToText()));
    }

    private string Trusted(Project project)
    {
        var folder = RealPath(project.Folder);
        lock (_gate)
        {
            return folder is not null && _trusted.Contains(folder) ? folder
                : throw new DevToolsException(Failure.Refused, "This project's code may not run before you have allowed it.");
        }
    }

    private CliProcess Start(Project project, string[] arguments, bool stopsWithInput)
    {
        var folder = Trusted(project);
        var (found, problem) = _find(project with { Folder = folder });
        if (found is null)
        {
            throw problem ?? new DevToolsException(Failure.NotFound, "The project's aronia CLI wasn't found.");
        }
        if (!Path.IsPathFullyQualified(found.Program))
        {
            throw new DevToolsException(Failure.Refused, "The project's aronia CLI has no absolute path, so it isn't started.");
        }
        var info = new ProcessStartInfo(found.Program)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in found.First.Concat(arguments))
        {
            info.ArgumentList.Add(argument);
        }
        _path.Give(info.Environment);
        // The first is a secret of this window's. The others would make the CLI use another environment, or print another command.
        info.Environment.Remove("ARONIA_TOKEN");
        info.Environment.Remove("ARONIA_ENV");
        info.Environment.Remove("ARONIA_COMMAND");
        info.Environment["ARONIA_AGENT"] = Agent ? "1" : "0";
        try
        {
            return new CliProcess(Process.Start(info)!, stopsWithInput, Windows);
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            throw new DevToolsException(Failure.Unexpected, $"{found.Tool.Command} couldn't start: {TerminalText.Safe(e.Message)}", inner: e);
        }
    }

    /// <summary>The folder with every link resolved, the outermost first. Null when it isn't there.</summary>
    private static string? RealPath(string folder)
    {
        if (!Path.IsPathFullyQualified(folder))
        {
            return null;
        }
        try
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            for (var links = 0; links < 40; links++)
            {
                if (WithoutFirstLink(path) is not { } next)
                {
                    return Directory.Exists(path) ? path : null;
                }
                path = next;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not a folder that can be read.
        }
        return null;

        static string? WithoutFirstLink(string path)
        {
            var current = Path.GetPathRoot(path)!;
            var parts = path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
            {
                var parent = current;
                current = Path.Combine(parent, parts[i]);
                if (new DirectoryInfo(current).LinkTarget is { } target)
                {
                    return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine([parent, target, .. parts[(i + 1)..]])));
                }
            }
            return null;
        }
    }
}

/// <summary>Asks the person's own shell what a terminal has. That is their code and not the project's, so it needs no trust and runs in their home folder.</summary>
internal static class LoginShell
{
    /// <summary>A shell that loads much takes a second or two.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(5);

    private const int OutputLimit = 1024 * 1024;

    /// <summary>Waits for the answer. Null when there is none in time.</summary>
    /// <param name="shell">What <c>SHELL</c> says. Null is what the system gives a new person.</param>
    public static ShellAnswer? Ask(string? shell, string home, TimeSpan longest)
    {
        var program = string.IsNullOrEmpty(shell) ? OperatingSystem.IsMacOS() ? "/bin/zsh" : "/bin/bash" : shell;
        if (!Path.IsPathFullyQualified(program) || !File.Exists(program))
        {
            return null;
        }
        // A shell may greet, and say goodbye, on the same output. sh gives the answer, since the others don't agree on how a PATH is written.
        // The mark is put together there, so that a shell which repeats its command doesn't write it.
        var id = Guid.NewGuid().ToString("N");
        var info = new ProcessStartInfo(program)
        {
            WorkingDirectory = Directory.Exists(home) ? home : "/",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-i", "-l", "-c", $"exec /bin/sh -c 'm={id}; printf %s \"<$m>$PATH<$m>$DOTNET_ROOT<$m>\"'" })
        {
            info.ArgumentList.Add(argument);
        }
        info.Environment.Remove("ARONIA_TOKEN");
        try
        {
            using var process = new CliProcess(Process.Start(info)!, stopsWithInput: true, windows: false);
            process.CloseInput();
            return AnswerAsync(process, $"<{id}>", longest).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<ShellAnswer?> AnswerAsync(CliProcess process, string mark, TimeSpan longest)
    {
        using var enough = new CancellationTokenSource(longest);
        var output = new MemoryStream();
        ShellAnswer? answer = null;
        try
        {
            await process.RunAsync(bytes =>
            {
                output.Write(bytes);
                // Something that the shell started may hold the output open, so its end isn't waited for.
                if ((answer ??= Read(Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length))) is not null || output.Length > OutputLimit)
                {
                    enough.CancelAfter(TimeSpan.Zero);
                }
            }, _ => { }, enough.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (answer is null)
            {
                process.KillTree();
            }
        }
        return answer;

        ShellAnswer? Read(string text) => text.Split(mark) is [_, { Length: > 0 } path, var root, _, ..] ? new(path, root.Length == 0 ? null : root) : null;
    }
}

internal delegate void TakeBytes(ReadOnlySpan<byte> bytes);

/// <summary>
/// One command of the CLI while it runs. It is often two processes, <c>dotnet</c> and the CLI under it, and only the outer one is known here.
/// Every method may be called after it has ended, and then does nothing.
/// </summary>
internal sealed partial class CliProcess : IDisposable
{
    private const int SigTerm = 15;

    /// <summary>How long the output may stay open after the end. A process that was left behind can hold it for ever.</summary>
    private static readonly TimeSpan OutputAfterEnd = TimeSpan.FromSeconds(2);

    /// <summary>Between two requests to end. <c>aronia dev</c> takes a second one within 500 ms for the first again.</summary>
    private static readonly TimeSpan BetweenRequests = TimeSpan.FromMilliseconds(600);

    private readonly Process _process;
    private readonly bool _windows;
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _ended;
    private long _asked;
    private Task? _endNow;

    public CliProcess(Process process, bool stopsWithInput, bool windows) => (_process, StopsWithInput, _windows) = (process, stopsWithInput, windows);

    /// <summary>Whether it stops when its input closes, which also happens when this window dies.</summary>
    public bool StopsWithInput { get; }

    /// <summary>
    /// Reads all it writes until it has ended, and returns its exit code. Neither is called again after that. Only the waiting is cancelled, not the command.
    /// </summary>
    public async Task<int> RunAsync(TakeBytes output, TakeBytes error, CancellationToken ct)
    {
        var reading = new CancellationTokenSource();
        var taking = new Lock();
        var closed = false;
        // Each on a thread of its own: a read that has bytes at once doesn't yield, and one stream must not hold the other back.
        var streams = Task.WhenAll(
            Task.Run(() => ReadAsync(_process.StandardOutput.BaseStream, output), CancellationToken.None),
            Task.Run(() => ReadAsync(_process.StandardError.BaseStream, error), CancellationToken.None));
        try
        {
            await _process.WaitForExitAsync(ct).ConfigureAwait(false);
            var exitCode = _process.ExitCode;
            // When only the outer process was killed, this makes the CLI under it stop too.
            End();
            await Task.WhenAny(streams, Task.Delay(OutputAfterEnd, CancellationToken.None)).ConfigureAwait(false);
            return exitCode;
        }
        finally
        {
            lock (taking)
            {
                closed = true;
            }
            await reading.CancelAsync().ConfigureAwait(false);
        }

        async Task ReadAsync(Stream stream, TakeBytes take)
        {
            var buffer = new byte[32 * 1024];
            try
            {
                while (await stream.ReadAsync(buffer, reading.Token).ConfigureAwait(false) is > 0 and var count)
                {
                    lock (taking)
                    {
                        if (closed)
                        {
                            return;
                        }
                        take(buffer.AsSpan(0, count));
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                // Nobody waits for the rest.
            }
            finally
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Asks it to stop and clean up.</summary>
    public void AskToStop()
    {
        if (StopsWithInput)
        {
            CloseInput();
        }
        else
        {
            Terminate();
        }
    }

    public void CloseInput()
    {
        lock (_gate)
        {
            if (!_ended)
            {
                _asked = Stopwatch.GetTimestamp();
                CloseInputNow();
            }
        }
    }

    /// <summary>
    /// Ends it without the rest of its cleanup, after <see cref="AskToStop"/>. <c>dotnet</c> passes on only the first signal it gets,
    /// so one that comes too soon after the request is lost. Then only ending the whole tree is left. A second call waits for the same end.
    /// </summary>
    public Task EndNowAsync()
    {
        lock (_gate)
        {
            return _endNow ??= Task.Run(EndAsync);
        }
    }

    private async Task EndAsync()
    {
        for (var i = 0; i < 3 && !_windows; i++)
        {
            long asked;
            lock (_gate)
            {
                asked = _asked;
            }
            if (await ExitedWithinAsync(BetweenRequests - Stopwatch.GetElapsedTime(asked)).ConfigureAwait(false))
            {
                return;
            }
            Terminate();
        }
        if (_windows || !await ExitedWithinAsync(BetweenRequests).ConfigureAwait(false))
        {
            KillTree();
            await _exited.Task.ConfigureAwait(false);
        }
    }

    /// <summary>Kills it and everything under it.</summary>
    public void KillTree()
    {
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException)
            {
                // It ended meanwhile, or a part of it did.
            }
        }
    }

    public void Dispose()
    {
        End();
        _process.Dispose();
    }

    private async Task<bool> ExitedWithinAsync(TimeSpan time)
    {
        if (time > TimeSpan.Zero)
        {
            await Task.WhenAny(_exited.Task, Task.Delay(time)).ConfigureAwait(false);
        }
        return _exited.Task.IsCompleted;
    }

    private void Terminate()
    {
        lock (_gate)
        {
            if (!_ended && !_process.HasExited)
            {
                _asked = Stopwatch.GetTimestamp();
                _ = Kill(_process.Id, SigTerm);
            }
        }
    }

    private void End()
    {
        lock (_gate)
        {
            if (!_ended)
            {
                _ended = true;
                CloseInputNow();
            }
        }
        _exited.TrySetResult();
    }

    private void CloseInputNow()
    {
        try
        {
            _process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The other end is gone already.
        }
    }

    [LibraryImport("libc", EntryPoint = "kill")]
    private static partial int Kill(int process, int signal);
}

/// <summary>The latest bytes of a stream, up to a limit. It grows as it fills.</summary>
internal sealed class Tail(int limit)
{
    private byte[] _bytes = [];
    private int _next;
    private bool _full;

    public void Add(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > limit)
        {
            bytes = bytes[^limit..];
        }
        if (!_full && _bytes.Length < limit && _next + bytes.Length > _bytes.Length)
        {
            Array.Resize(ref _bytes, (int)Math.Min(limit, Math.Max(_bytes.Length * 2L, _next + bytes.Length)));
        }
        var first = Math.Min(bytes.Length, _bytes.Length - _next);
        bytes[..first].CopyTo(_bytes.AsSpan(_next));
        bytes[first..].CopyTo(_bytes);
        _full |= _next + bytes.Length >= limit;
        _next += bytes.Length;
        if (_full)
        {
            _next %= limit;
        }
    }

    public byte[] ToArray() => _full ? [.. _bytes.AsSpan(_next), .. _bytes.AsSpan(0, _next)] : _bytes[.._next];

    /// <summary>As text, without a character that the limit cut.</summary>
    public string ToText()
    {
        var bytes = ToArray().AsSpan();
        while (_full && bytes.Length > 0 && (bytes[0] & 0xC0) == 0x80)
        {
            bytes = bytes[1..];
        }
        return Encoding.UTF8.GetString(bytes);
    }
}
