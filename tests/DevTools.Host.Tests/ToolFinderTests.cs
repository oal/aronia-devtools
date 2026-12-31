using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class ToolFinderTests
{
    private static string File(string folder, string name, string text = "")
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    private static Func<string, string?> Env(string? path) => name =>
        name is "PATH" or "Path" ? path : null;

    private static (string Project, string Web, string Tools, string Work) Folders(TempDirectory temp)
    {
        var project = Path.Combine(temp.Path, "site");
        var web = Path.Combine(project, "web");
        var tools = Path.Combine(temp.Path, "tools");
        var work = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(web);
        Directory.CreateDirectory(tools);
        Directory.CreateDirectory(work);
        return (project, web, tools, work);
    }

    private static string PathWith(params string[] directories) => string.Join(Path.PathSeparator, directories);

    [Fact]
    public void AProjectsDotnetToolManifestComesFirstAndKeepsCommentsAndTrailingCommas()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        var dotnet = File(tools, "dotnet");
        File(project, ".config/dotnet-tools.json", """
            {
              // dotnet takes comments here.
              "version": 1,
              "isRoot": true,
              "tools": {
                "aronia.cli": {
                  "version": "0.5.1",
                  "commands": ["aronia"],
                },
              },
            }
            """);
        File(Path.Combine(web, "node_modules", "aronia-cms", "dist"), "bin.js");
        File(Path.Combine(web, "node_modules/aronia-cms"), "package.json", """{"version":"9.9.9"}""");
        File(tools, "node");
        File(tools, "aronia");

        var (found, problem) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Null(problem);
        Assert.NotNull(found);
        Assert.Equal(ToolSource.DotnetTool, found!.Tool.Source);
        Assert.Equal("dotnet aronia", found.Tool.Command);
        Assert.Equal("0.5.1", found.Tool.Version);
        Assert.Equal(dotnet, found.Program);
        Assert.Equal(["aronia"], found.First);
    }

    [Fact]
    public void TheManifestIsLookedForUpToTheOneThatIsTheRoot()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        File(tools, "dotnet");
        var nested = Path.Combine(project, "src", "pages");
        Directory.CreateDirectory(nested);
        File(project, "dotnet-tools.json", """
            {
              // Not the root, and it doesn't name aronia.cli.
              "version": 1,
              "isRoot": false,
              "tools": { "another.tool": { "version": "1.0.0", "commands": ["other"] } }
            }
            """);
        File(temp.Path, ".config/dotnet-tools.json", """
            {
              "version": 1,
              "isRoot": true,
              "tools": { "aronia.cli": { "version": "0.4.0", "commands": ["aronia"] } }
            }
            """);

        var (found, problem) = ToolFinder.Find(nested, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Null(problem);
        Assert.Equal("0.4.0", found!.Tool.Version);
    }

    [Fact]
    public void ARootManifestWithoutTheToolStopsTheSearch()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        File(tools, "dotnet");
        File(project, ".config/dotnet-tools.json", """
            {
              "version": 1,
              "isRoot": true,
              "tools": { "another.tool": { "version": "1.0.0", "commands": ["other"] } }
            }
            """);
        File(temp.Path, ".config/dotnet-tools.json", """
            {
              "version": 1,
              "isRoot": true,
              "tools": { "aronia.cli": { "version": "9.9.9", "commands": ["aronia"] } }
            }
            """);

        var (found, problem) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Null(found);
        Assert.NotNull(problem);
        Assert.Contains("dotnet new tool-manifest", problem!.Hint!, StringComparison.Ordinal);
        Assert.Contains("dotnet tool install aronia.cli", problem.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDotnetToolsJsonWithoutTheConfigFolderWorksToo()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        File(tools, "dotnet");
        File(project, "dotnet-tools.json", """
            {
              "version": 1,
              "isRoot": true,
              "tools": { "aronia.cli": { "version": "0.7.0", "commands": ["aronia"] } }
            }
            """);

        var (found, problem) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Null(problem);
        Assert.Equal("0.7.0", found!.Tool.Version);
    }

    [Fact]
    public void TheNpmPackageInTheFrontEndComesAfterTheDotnetTool()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        var node = File(tools, "node");
        File(tools, "dotnet");
        File(tools, "aronia");
        var bin = File(Path.Combine(web, "node_modules", "aronia-cms", "dist"), "bin.js");
        File(Path.Combine(web, "node_modules/aronia-cms"), "package.json", """{"name":"aronia-cms","version":"0.6.0"}""");

        var (found, problem) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Null(problem);
        Assert.Equal(ToolSource.NpmPackage, found!.Tool.Source);
        Assert.Equal("npx aronia-cms", found.Tool.Command);
        Assert.Equal("0.6.0", found.Tool.Version);
        Assert.Equal(node, found.Program);
        Assert.Equal([bin], found.First);
    }

    [Fact]
    public void TheNpmPackageInTheProjectComesBeforeTheFrontEnds()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        File(tools, "node");
        var projectBin = File(Path.Combine(project, "node_modules", "aronia-cms", "dist"), "bin.js");
        File(Path.Combine(project, "node_modules/aronia-cms"), "package.json", """{"version":"0.6.1"}""");
        File(Path.Combine(web, "node_modules", "aronia-cms", "dist"), "bin.js");
        File(Path.Combine(web, "node_modules/aronia-cms"), "package.json", """{"version":"0.6.2"}""");

        var (found, _) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Equal(projectBin, found!.First[0]);
        Assert.Equal("0.6.1", found.Tool.Version);
    }

    [Fact]
    public void AnNpmPackageWithoutAVersionStillFindsTheTool()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        File(tools, "node");
        File(Path.Combine(web, "node_modules", "aronia-cms", "dist"), "bin.js");
        File(Path.Combine(web, "node_modules/aronia-cms"), "package.json", "{ broken");

        var (found, problem) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Null(problem);
        Assert.NotNull(found);
        Assert.Null(found!.Tool.Version);
    }

    [Fact]
    public void AroniaOnThePathIsLastAndHasNoKnownVersion()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        var aronia = File(tools, "aronia");

        var (found, problem) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Null(problem);
        Assert.Equal(ToolSource.Path, found!.Tool.Source);
        Assert.Equal("aronia", found.Tool.Command);
        Assert.Null(found.Tool.Version);
        Assert.Equal(aronia, found.Program);
        Assert.Empty(found.First);
    }

    [Fact]
    public void EmptyRelativeProjectAndWorkingDirectoryEntriesAreSkipped()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        // A program of the project's own, and one in the working directory: neither may be chosen.
        File(project, "aronia");
        File(project, "dotnet");
        File(project, "node");
        File(work, "aronia");
        File(work, "dotnet");
        var real = File(tools, "dotnet");
        var path = string.Join(Path.PathSeparator, "", ".", "relative/path", project, work, web, tools);
        File(project, ".config/dotnet-tools.json", """
            {"version":1,"isRoot":true,"tools":{"aronia.cli":{"version":"0.5.0","commands":["aronia"]}}}
            """);

        var (found, problem) = ToolFinder.Find(project, web, Env(path), windows: false, workingDirectory: work);

        Assert.Null(problem);
        Assert.Equal(real, found!.Program);
    }

    [Fact]
    public void AFolderInTheProjectOnThePathIsSkippedAlsoThroughALink()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        var bin = Path.GetDirectoryName(File(project, "node_modules/.bin/aronia"))!;
        var link = Path.Combine(work, "link");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, bin);
        }
        var real = File(tools, "aronia");

        var (found, _) = ToolFinder.Find(project, web, Env(string.Join(Path.PathSeparator, bin, link, tools)), windows: false, workingDirectory: work);

        Assert.Equal(real, found!.Program);
    }

    [Fact]
    public void AFileNamedAroniaInTheProjectIsNotChosenOnThePath()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        File(project, "aronia");
        var real = File(tools, "aronia");

        var (found, _) = ToolFinder.Find(project, web, Env(PathWith(project, tools)), windows: false, workingDirectory: work);

        Assert.Equal(real, found!.Program);
    }

    [Fact]
    public void AMissingDotnetSaysWhichProgramIsMissingAndAboutAShortPath()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        File(project, ".config/dotnet-tools.json", """
            {"version":1,"isRoot":true,"tools":{"aronia.cli":{"version":"0.5.0","commands":["aronia"]}}}
            """);
        File(tools, "node");
        File(tools, "aronia");

        var (found, problem) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Null(found);
        Assert.NotNull(problem);
        Assert.Contains("dotnet", problem!.Message, StringComparison.Ordinal);
        Assert.Contains("shorter PATH", problem.Hint!, StringComparison.Ordinal);
        Assert.Contains("menu", problem.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingNodeSaysWhichProgramIsMissingAndAboutAShortPath()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        File(Path.Combine(web, "node_modules", "aronia-cms", "dist"), "bin.js");
        File(Path.Combine(web, "node_modules/aronia-cms"), "package.json", """{"version":"0.6.0"}""");
        File(tools, "dotnet");
        File(tools, "aronia");

        var (found, problem) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Null(found);
        Assert.NotNull(problem);
        Assert.Contains("node", problem!.Message, StringComparison.Ordinal);
        Assert.Contains("shorter PATH", problem.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingFoundNamesBothInstallCommands()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);

        var (found, problem) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: false, workingDirectory: work);

        Assert.Null(found);
        Assert.NotNull(problem);
        Assert.Equal(Failure.NotFound, problem!.Failure);
        Assert.Contains("dotnet new tool-manifest", problem.Hint!, StringComparison.Ordinal);
        Assert.Contains("dotnet tool install aronia.cli", problem.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptyPathFindsNothingAndDoesNotThrow()
    {
        using var temp = new TempDirectory();
        var (project, web, _, work) = Folders(temp);

        var (found, problem) = ToolFinder.Find(project, web, Env(null), windows: false, workingDirectory: work);

        Assert.Null(found);
        Assert.NotNull(problem);
    }

    [Fact]
    public void WindowsLooksOnlyForExeNamesThroughTheParameter()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        File(tools, "dotnet.cmd");
        File(tools, "node.cmd");
        File(tools, "aronia.cmd");
        File(project, ".config/dotnet-tools.json", """
            {"version":1,"isRoot":true,"tools":{"aronia.cli":{"version":"0.5.0","commands":["aronia"]}}}
            """);

        var (found, problem) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: true, workingDirectory: work);

        Assert.Null(found);
        Assert.NotNull(problem);
        Assert.Contains("dotnet", problem!.Message, StringComparison.Ordinal);

        var dotnet = File(tools, "dotnet.exe");
        var (foundAgain, problemAgain) = ToolFinder.Find(project, web, Env(PathWith(tools)), windows: true, workingDirectory: work);

        Assert.Null(problemAgain);
        Assert.Equal(dotnet, foundAgain!.Program);
    }

    [Fact]
    public void WindowsUsesTheSemicolonSeparatorAndExeNames()
    {
        using var temp = new TempDirectory();
        var (project, web, tools, work) = Folders(temp);
        var aronia = File(tools, "aronia.exe");
        File(tools, "aronia.cmd");

        var (found, problem) = ToolFinder.Find(project, web, Env(string.Join(';', tools)), windows: true, workingDirectory: work);

        Assert.Null(problem);
        Assert.Equal(aronia, found!.Program);
    }
}
