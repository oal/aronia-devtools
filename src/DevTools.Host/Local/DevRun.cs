using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>One <c>aronia dev</c>, started and stopped through <see cref="CliRunner"/>.</summary>
internal sealed class DevRun : IDevRun
{
    private readonly Project _project;
    private readonly CliRunner _runner;

    public DevRun(Project project, CliRunner runner) => (_project, _runner) = (project, runner);

    public DevState State => new(DevPhase.NotStarted);
    public ILog Log { get; } = new LogBuffer();
    public event Action? Changed { add { } remove { } }

    public Task StartAsync() => throw NotYet();
    public Task StopAsync() => throw NotYet();
    public Task AbandonAsync() => throw NotYet();
    public ValueTask DisposeAsync() => default;

    private static DevToolsException NotYet() => new(Failure.Unexpected, "Starting the project isn't there yet.");
}
