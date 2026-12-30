using Aronia.Cli;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>The project on this machine. It only joins the parts: reading, finding the CLI, and running it.</summary>
public sealed class LocalProjects : IProjects
{
    private readonly CliContext _context;
    private readonly CliRunner _runner;

    public LocalProjects() : this(CliContext.FromConsole())
    {
    }

    internal LocalProjects(CliContext context) => (_context, _runner) = (context, new CliRunner(context));

    public Task<Project> OpenAsync(string folder, CancellationToken ct) => Task.Run(() =>
    {
        var project = ProjectReader.Read(folder, _context);
        ct.ThrowIfCancellationRequested();
        var (found, problem) = ToolFinder.Find(project.Folder, project.Dev?.WebFolder, _context.GetEnvironmentVariable);
        return project with { Tool = found?.Tool, ToolProblem = problem };
    }, ct);

    public void Trust(Project project) => _runner.Trust(project);

    public IDevRun Dev(Project project) => new DevRun(project, _runner);

    public async Task<SetupReport> CheckSetupAsync(Project project, EnvironmentRef environment, CancellationToken ct)
    {
        using var answer = await _runner.DoctorAsync(project, environment.Url, ct).ConfigureAwait(false);
        return SetupCheck.Read(answer);
    }
}
