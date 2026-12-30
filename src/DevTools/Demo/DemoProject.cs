using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <summary>A made-up project for <c>--demo</c> and the checks. Nothing here reads a folder or starts a process.</summary>
public sealed class DemoProjects(Pace? pace = null) : IProjects
{
    private readonly Pace _pace = pace ?? new();

    public async Task<Project> OpenAsync(string folder, CancellationToken ct) { await _pace.Wait("project", folder, ct); throw NotYet(); }
    public void Trust(Project project) => throw NotYet();
    public IDevRun Dev(Project project) => throw NotYet();
    public async Task<SetupReport> CheckSetupAsync(Project project, EnvironmentRef environment, CancellationToken ct) { await _pace.Wait("setup", environment.Name, ct); throw NotYet(); }

    private static DevToolsException NotYet() => new(Failure.Unexpected, "The demo's project isn't there yet.");
}
