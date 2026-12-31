using Aronia.Cli;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>The project on this machine. It only joins the parts: reading, finding the CLI, running it, and its plans.</summary>
public sealed class LocalProjects : IProjects
{
    private readonly CliContext _context;
    private readonly CliRunner _runner;
    private readonly PlanWork _plans;
    private readonly ToolPath _path;

    public LocalProjects() : this(CliContext.FromConsole(), ToolPath.OfThisWindow(Environment.GetEnvironmentVariable)) =>
        // What a crash left. It isn't waited for.
        Task.Run(() => PlanCopy.DeleteLeftOvers(new PlanCopy.Rules().Root, DateTime.UtcNow));

    internal LocalProjects(CliContext context, ToolPath? path = null)
    {
        (_context, _path) = (context, path ?? new(context.GetEnvironmentVariable));
        _runner = new CliRunner(context, path: _path);
        _plans = new PlanWork(_runner, new PlanCopy.Rules());
    }

    public Task<Project> OpenAsync(string folder, CancellationToken ct) => Task.Run(() =>
    {
        var project = ProjectReader.Read(folder, _context);
        ct.ThrowIfCancellationRequested();
        var (found, problem) = ToolFinder.Find(project.Folder, project.Dev?.WebFolder, _path.Near);
        if (found is null && _path.MayHaveMore)
        {
            // Only the person's shell may know where it is.
            (found, problem) = ToolFinder.Find(project.Folder, project.Dev?.WebFolder, _path.Full);
        }
        return project with { Tool = found?.Tool, ToolProblem = problem };
    }, ct);

    public void Trust(Project project) => _runner.Trust(project);

    public IDevRun Dev(Project project) => new DevRun(project, _runner);

    public async Task<SetupReport> CheckSetupAsync(Project project, EnvironmentRef environment, CancellationToken ct)
    {
        using var answer = await _runner.DoctorAsync(project, environment.Url, ct).ConfigureAwait(false);
        return SetupCheck.Read(answer);
    }

    public string? WhyNot(Project project, IWorkspace? workspace, ProjectWork work) => PlanWork.WhyNot(project, workspace, work);

    public Task<Review> CheckAsync(Project project, IWorkspace workspace, ProjectWork work, string? plan, CancellationToken ct, bool publish = true) =>
        _plans.CheckAsync(project, workspace, work, plan, ct, publish);

    public Task<Review> SendFilesAsync(Review review, string? typedName, CancellationToken ct) => _plans.SendFilesAsync(review, typedName, ct);

    public Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<WorkStep>? progress = null) => _plans.RunAsync(review, typedName, ct, progress);

    public void Leave(Review review) => _plans.Leave(review);
}
