using System.Text.Json;
using Aronia.Cli;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>The last envelope a command wrote on stdout, its exit code, and the end of stderr for when there is no envelope.</summary>
internal sealed record CliAnswer(int ExitCode, JsonDocument? Envelope, string Error) : IDisposable
{
    public void Dispose() => Envelope?.Dispose();
}

/// <summary>The one place that starts the project's CLI, from a fixed list of commands. A test fails when another file starts a process.</summary>
internal sealed class CliRunner
{
    private readonly CliContext _context;

    public CliRunner(CliContext context) => _context = context;

    /// <summary>The person said that this project's code may run. Without it every command refuses.</summary>
    public void Trust(Project project) => throw NotYet();

    /// <summary><c>aronia doctor</c> for one of the project's environments.</summary>
    public Task<CliAnswer> DoctorAsync(Project project, Uri environment, CancellationToken ct) => throw NotYet();

    private static DevToolsException NotYet() => new(Failure.Unexpected, "Running the project's CLI isn't there yet.");
}
