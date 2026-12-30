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
        Assert.DoesNotMatch(@"\bProcessStartInfo\b|\bnew Process\b|\bProcess\.Start\b", files[bench]);

        static string Here([CallerFilePath] string path = "") => path;
    }

    /// <summary>What isn't built yet says so. It neither answers as if it were, nor changes the folder.</summary>
    [Fact(Timeout = 20000)]
    public async Task WhatIsNotBuiltSaysSo()
    {
        var root = Directory.CreateTempSubdirectory("devtools-project-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "site")).FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "aronia.json"), """{"environments":{"local":"http://localhost:5180"},"dev":{"host":"host"}}""");
            var context = TestCli.Make(Path.Combine(root, "config"), folder);
            var projects = new LocalProjects(context);
            var local = new EnvironmentRef("local", new("http://localhost:5180/"), null, false);
            var project = new Project(folder, "site", [local]);
            var run = projects.Dev(project);
            using var answer = new CliAnswer(0, null, "");

            await Says(() => projects.OpenAsync(folder, default));
            await Says(() => projects.CheckSetupAsync(project, local, default));
            await Says(() => { projects.Trust(project); return Task.CompletedTask; });
            await Says(run.StartAsync);
            await Says(run.StopAsync);
            await Says(run.AbandonAsync);
            await Says(() => { ToolFinder.Find(folder, null, context.GetEnvironmentVariable); return Task.CompletedTask; });
            await Says(() => { SetupCheck.Read(answer); return Task.CompletedTask; });
            await Says(() => { new LogBuffer().Write("a line\n"u8); return Task.CompletedTask; });
            await Says(() => new Environments(context).ListAsync(folder, default));
            await run.DisposeAsync();

            Assert.Equal(DevPhase.NotStarted, run.State.Phase);
            Assert.Equal(["site", "site/aronia.json"], Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).Order(StringComparer.Ordinal));
        }
        finally
        {
            Directory.Delete(root, true);
        }

        static async Task Says(Func<Task> call)
        {
            var error = await Assert.ThrowsAsync<DevToolsException>(call);
            Assert.Equal(Failure.Unexpected, error.Failure);
            Assert.EndsWith("isn't there yet.", error.Message, StringComparison.Ordinal);
        }
    }
}
