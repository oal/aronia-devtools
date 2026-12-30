using Aronia.Cli;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class ProjectReaderTests
{
    private static CliContext Context(string root) => TestCli.Make(Path.Combine(root, "config"), root);

    private static void WriteProject(string folder, string json)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "aronia.json"), json);
    }

    [Fact]
    public void ReadsAProjectFromAFolderOrAboveIt()
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        var nested = Path.Combine(project, "src", "pages");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(Path.Combine(project, "Example.Cms"));
        Directory.CreateDirectory(Path.Combine(project, "web"));
        WriteProject(project, """
            {
              // A comment, as the CLI takes it.
              "environments": {
                "local": { "url": "http://localhost:5180" },
                "staging": { "url": "https://staging.example.com" },
              },
              "dev": { "host": "Example.Cms", "web": "web", "webPort": 5182, "storage": "sqlite" },
            }
            """);

        var read = ProjectReader.Read(nested, Context(temp.Path));

        Assert.Equal(Path.GetFullPath(project), read.Folder);
        Assert.Equal("site", read.Name);
        Assert.Null(read.Tool);
        Assert.Null(read.ToolProblem);
        Assert.Null(read.DevProblem);
        Assert.NotNull(read.Dev);
        Assert.Equal(Path.Combine(project, "Example.Cms"), read.Dev!.HostFolder);
        Assert.Equal(Path.Combine(project, "web"), read.Dev.WebFolder);
        Assert.True(read.Dev.Sqlite);
        Assert.Equal(new Uri("http://localhost:5180/"), read.Dev.Address);
        Assert.Equal(new Uri("http://localhost:5182/"), read.Dev.WebAddress);
        Assert.Equal(["local", "staging"], read.Environments.Select(e => e.Name));
        Assert.Equal(new Uri("http://localhost:5180/"), read.Environments[0].Url);
        Assert.Equal(Path.Combine(project, "aronia.json"), read.Environments[0].Project);
        Assert.False(read.Environments[0].SignedIn);
    }

    [Fact]
    public void AProjectWithoutAFrontEndHasNoWebAddress()
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        WriteProject(project, """{"environments":{"local":{"url":"http://127.0.0.1:5180"}},"dev":{"host":"Example.Cms"}}""");
        Directory.CreateDirectory(Path.Combine(project, "Example.Cms"));

        var read = ProjectReader.Read(project, Context(temp.Path));

        Assert.Null(read.DevProblem);
        Assert.NotNull(read.Dev);
        Assert.Equal(new Uri("http://127.0.0.1:5180/"), read.Dev!.Address);
        Assert.Null(read.Dev.WebAddress);
        Assert.Null(read.Dev.WebFolder);
    }

    [Fact]
    public void AConfiguredFrontEndWhoseFolderIsMissingHasNoWebAddress()
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        WriteProject(project, """{"environments":{"local":{"url":"http://localhost:5180"}},"dev":{"host":"Example.Cms","web":"web"}}""");
        Directory.CreateDirectory(Path.Combine(project, "Example.Cms"));

        var read = ProjectReader.Read(project, Context(temp.Path));

        Assert.Null(read.DevProblem);
        Assert.NotNull(read.Dev);
        Assert.Equal(Path.Combine(project, "web"), read.Dev!.WebFolder);
        Assert.Null(read.Dev.WebAddress);
    }

    [Theory]
    [InlineData("""{"environments":{"staging":{"url":"https://staging.example.com"}},"dev":{"host":"Example.Cms"}}""", "no local environment")]
    [InlineData("""{"environments":{"local":{"url":"https://example.com"}},"dev":{"host":"Example.Cms"}}""", "isn't on this machine")]
    [InlineData("""{"environments":{"local":{"url":"http://localhost:5180"}}}""", "names no host project")]
    [InlineData("""{"environments":{"local":{"url":"http://localhost:5180"}},"dev":{"host":"Missing.Cms"}}""", "doesn't exist")]
    public void ADevProblemSaysWhyItCantStart(string json, string expected)
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        WriteProject(project, json);

        var read = ProjectReader.Read(project, Context(temp.Path));

        Assert.Null(read.Dev);
        Assert.NotNull(read.DevProblem);
        Assert.Contains(expected, read.DevProblem!, StringComparison.Ordinal);
    }

    [Fact]
    public void APathOutsideTheProjectIsOnlyShown()
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        var elsewhere = Path.Combine(temp.Path, "outside", "Example.Cms");
        Directory.CreateDirectory(elsewhere);
        WriteProject(project, """{"environments":{"local":{"url":"http://localhost:5180"}},"dev":{"host":"../outside/Example.Cms"}}""");

        var read = ProjectReader.Read(project, Context(temp.Path));

        Assert.Null(read.DevProblem);
        Assert.Equal(Path.GetFullPath(elsewhere), read.Dev!.HostFolder);
    }

    [Fact]
    public void AFileOverOneMegabyteIsRefusedBeforeItIsRead()
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        WriteProject(project, new string(' ', 1024 * 1024 + 1));

        var error = Assert.Throws<DevToolsException>(() => ProjectReader.Read(project, Context(temp.Path)));

        Assert.Equal(Failure.Unexpected, error.Failure);
        Assert.Contains("more than the 1 MB", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABadFileGivesTheCLIsOwnMessage()
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        WriteProject(project, """{"environments":""");

        var error = Assert.Throws<DevToolsException>(() => ProjectReader.Read(project, Context(temp.Path)));

        Assert.Equal(Failure.Unexpected, error.Failure);
        Assert.Contains("isn't valid", error.Message, StringComparison.Ordinal);
        Assert.NotNull(error.Hint);
        Assert.Contains("aronia.json holds", error.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEnvironmentWithAFileSchemeIsRefused()
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        WriteProject(project, """{"environments":{"local":{"url":"file:///etc/passwd"}},"dev":{"host":"Example.Cms"}}""");

        var error = Assert.Throws<DevToolsException>(() => ProjectReader.Read(project, Context(temp.Path)));

        Assert.Equal(Failure.Unexpected, error.Failure);
        Assert.Contains("has environment 'local' without an absolute http(s) \"url\"", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NoConfigAnywhereIsNotFoundAndTouchesNothing()
    {
        using var temp = new TempDirectory();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "empty")).FullName;

        var error = Assert.Throws<DevToolsException>(() => ProjectReader.Read(folder, Context(temp.Path)));

        Assert.Equal(Failure.NotFound, error.Failure);
        Assert.Contains("There is no aronia.json", error.Message, StringComparison.Ordinal);
        Assert.Equal(["empty"], Directory.EnumerateFileSystemEntries(temp.Path).Select(Path.GetFileName));
    }

    [Fact]
    public void ALinkToAFolderIsResolved()
    {
        using var temp = new TempDirectory();
        var real = Path.Combine(temp.Path, "real", "site");
        WriteProject(real, """{"environments":{"local":{"url":"http://localhost:5180"}},"dev":{"host":"Example.Cms"}}""");
        Directory.CreateDirectory(Path.Combine(real, "Example.Cms"));
        var link = Path.Combine(temp.Path, "link");
        Directory.CreateSymbolicLink(link, real);

        var read = ProjectReader.Read(link, Context(temp.Path));

        Assert.Equal(Path.GetFullPath(real), read.Folder);
        Assert.Equal("site", read.Name);
        Assert.Equal(Path.Combine(Path.GetFullPath(real), "aronia.json"), read.Environments[0].Project);
    }

    [Fact]
    public void ALinkInALoopIsRefused()
    {
        using var temp = new TempDirectory();
        var loop = Path.Combine(temp.Path, "loop");
        Directory.CreateSymbolicLink(loop, loop);

        var error = Assert.Throws<DevToolsException>(() => ProjectReader.Read(loop, Context(temp.Path)));

        Assert.Equal(Failure.NotFound, error.Failure);
        Assert.Contains("loops", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ALoopThroughTwoLinksIsRefused()
    {
        using var temp = new TempDirectory();
        var first = Path.Combine(temp.Path, "first");
        var second = Path.Combine(temp.Path, "second");
        Directory.CreateSymbolicLink(first, second);
        Directory.CreateSymbolicLink(second, first);

        var error = Assert.Throws<DevToolsException>(() => ProjectReader.Read(first, Context(temp.Path)));

        Assert.Equal(Failure.NotFound, error.Failure);
    }

    [Fact]
    public void NamesAreMadeSafeAndCutAtOneHundredCharacters()
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        var longName = new string('a', 150);
        WriteProject(project, $$"""
            {
              "environments": {
                "{{longName}}": { "url": "http://localhost:5180" },
                "\u001b[31mred": { "url": "http://localhost:5181" }
              },
              "dev": { "host": "Example.Cms" }
            }
            """);
        Directory.CreateDirectory(Path.Combine(project, "Example.Cms"));

        var read = ProjectReader.Read(project, Context(temp.Path));

        Assert.Equal(100, read.Environments[0].Name.Length);
        Assert.Equal(100, read.Environments[0].Name.Count(c => c == 'a'));
        Assert.Equal("\\u001b[31mred", read.Environments[1].Name);
    }

    [Fact]
    public void ARelativeFolderIsFromTheContextsWorkingDirectory()
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        WriteProject(project, """{"environments":{"local":{"url":"http://localhost:5180"}},"dev":{"host":"Example.Cms"}}""");
        Directory.CreateDirectory(Path.Combine(project, "Example.Cms"));
        var context = TestCli.Make(Path.Combine(temp.Path, "config"), temp.Path);

        var read = ProjectReader.Read("site", context);

        Assert.Equal(Path.GetFullPath(project), read.Folder);
        Assert.Equal("site", read.Name);
    }

    [Fact]
    public void AProjectNameIsCutAtOneHundredCharacters()
    {
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, new string('p', 120));
        WriteProject(project, """{"environments":{"local":{"url":"http://localhost:5180"}},"dev":{"host":"Example.Cms"}}""");
        Directory.CreateDirectory(Path.Combine(project, "Example.Cms"));

        var read = ProjectReader.Read(project, Context(temp.Path));

        Assert.Equal(100, read.Name.Length);
    }

    [Fact]
    public void TheSeedIsTheOneAroniaJsonNamesOrTheUsualOne()
    {
        using var temp = new TempDirectory();
        var usual = Path.Combine(temp.Path, "usual");
        WriteProject(usual, "{}");
        Assert.Null(ProjectReader.Read(usual, Context(temp.Path)).Seed);
        Directory.CreateDirectory(Path.Combine(usual, "seed", "plan.yaml"));
        Assert.Null(ProjectReader.Read(usual, Context(temp.Path)).Seed);
        Directory.Delete(Path.Combine(usual, "seed", "plan.yaml"));
        File.WriteAllText(Path.Combine(usual, "seed", "plan.yaml"), "version: 1");
        Assert.Equal(Path.Combine(ProjectReader.RealPath(usual), "seed", "plan.yaml"), ProjectReader.Read(usual, Context(temp.Path)).Seed);

        var named = Path.Combine(temp.Path, "named");
        WriteProject(named, """{"seed":"content/start.json"}""");
        Directory.CreateDirectory(Path.Combine(named, "content"));
        File.WriteAllText(Path.Combine(named, "content", "start.json"), "{}");
        Assert.Equal(Path.Combine(ProjectReader.RealPath(named), "content", "start.json"), ProjectReader.Read(named, Context(temp.Path)).Seed);
    }

    [Fact]
    public void TheSeedsPathHasNoLinksInIt()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        using var temp = new TempDirectory();
        var project = Path.Combine(temp.Path, "site");
        WriteProject(project, "{}");
        var shared = Directory.CreateDirectory(Path.Combine(temp.Path, "shared")).FullName;
        File.WriteAllText(Path.Combine(shared, "plan.yaml"), "version: 1");
        Directory.CreateSymbolicLink(Path.Combine(project, "seed"), shared);
        Assert.Equal(Path.Combine(ProjectReader.RealPath(shared), "plan.yaml"), ProjectReader.Read(project, Context(temp.Path)).Seed);

        Directory.Delete(Path.Combine(project, "seed"));
        Directory.CreateSymbolicLink(Path.Combine(project, "seed"), Path.Combine(project, "seed"));
        Assert.Null(ProjectReader.Read(project, Context(temp.Path)).Seed);
    }
}
