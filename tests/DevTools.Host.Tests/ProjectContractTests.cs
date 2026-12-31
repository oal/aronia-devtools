#pragma warning disable xUnit1051
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class ProjectContractTests
{
    /// <summary>The project's code runs in one place. The copied CLI code opens the browser and the keychain, and the bench reads its own process.</summary>
    [Fact]
    public void OnlyTheRunnerStartsProcesses()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src"));
        var files = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => !f.Split('/').Any(part => part is "obj" or "bin") && !f.StartsWith("DevTools.Host/Cli/", StringComparison.Ordinal))
            .ToDictionary(f => f, f => File.ReadAllText(Path.Combine(root, f)));
        const string runner = "DevTools.Host/Local/CliRunner.cs", bench = "DevTools/Bench.cs";
        Assert.Contains(runner, files.Keys);

        Assert.All(files.Where(f => Regex.IsMatch(f.Value, @"\bProcess(StartInfo)?\b")), f => Assert.Contains(f.Key, new[] { runner, bench }));
        // The CLI, and the person's shell.
        Assert.Equal(2, Regex.Count(files[runner], @"\bnew Process\b|\bProcess\.Start\b"));
        Assert.DoesNotMatch(@"\bProcessStartInfo\b|\bnew Process\b|\bProcess\.Start\b", files[bench]);

        static string Here([CallerFilePath] string path = "") => path;
    }

    /// <summary>Opening a project, and disposing of a run that never started, change nothing in the folder.</summary>
    [Fact(Timeout = 20000)]
    public async Task OpeningAProjectChangesNothing()
    {
        var root = Directory.CreateTempSubdirectory("devtools-project-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "site")).FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "aronia.json"), """{"environments":{"local":{"url":"http://localhost:5180"}},"dev":{"host":"host"}}""");
            var projects = new LocalProjects(TestCli.Make(Path.Combine(root, "config"), folder));

            var project = await projects.OpenAsync(folder, default);
            var run = projects.Dev(project);
            await run.DisposeAsync();

            Assert.Equal(DevPhase.NotStarted, run.State.Phase);
            Assert.Equal(["site", "site/aronia.json"], Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
