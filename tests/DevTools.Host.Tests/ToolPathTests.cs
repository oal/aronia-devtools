#pragma warning disable xUnit1051
using System.Diagnostics;
using System.Globalization;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public sealed class ToolPathTests : IDisposable
{
    /// <summary>What macOS gives an app that is opened from Finder or the Dock.</summary>
    private const string Launchd = "/usr/bin:/bin:/usr/sbin:/sbin";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly TempDirectory _temp = new();
    private readonly string _home;

    public ToolPathTests() => _home = Folder("home");

    public void Dispose() => _temp.Dispose();

    private static void OnlyWithAShell() => Assert.SkipWhen(OperatingSystem.IsWindows(), "No shell is asked on Windows, where every window has the person's whole PATH.");

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_temp.Path, name)).FullName;

    /// <summary>A program that is a script.</summary>
    private static string Script(string folder, string name, string text)
    {
        // Written by another process: Linux doesn't start a file that is open for writing, and another test may start a process while it is open here.
        var path = Path.Combine(folder, name);
        using var writer = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "cat > \"$1\" && chmod 700 \"$1\"", "sh", path]) { RedirectStandardInput = true })!;
        writer.StandardInput.Write("#!/bin/sh\n" + text + "\n");
        writer.StandardInput.Close();
        writer.WaitForExit();
        Assert.Equal(0, writer.ExitCode);
        return path;
    }

    private ShellAnswer? Ask(string script, TimeSpan? longest = null) => LoginShell.Ask(Script(_temp.Path, "shell", script), _home, longest ?? Patience);

    private static string Join(params string[] parts) => string.Join(Path.PathSeparator, parts);

    private static Func<string, string?> Has(string? path, string? shell = null) => name => name switch { "PATH" => path, "SHELL" => shell, _ => null };

    // ---- The shell

    /// <summary>Each shell reads its own files in the made-up home folder, and begins with the PATH of the Dock.</summary>
    [Theory]
    [InlineData("zsh", ".zshrc", "echo 'Good morning'\nexport PATH=\"/opt/a tool/bin:$PATH\" DOTNET_ROOT=/opt/dotnet\n")]
    [InlineData("zsh", ".zprofile", "echo 'Good morning'\nexport PATH=\"/opt/a tool/bin:$PATH\" DOTNET_ROOT=/opt/dotnet\n")]
    [InlineData("bash", ".bash_profile", "echo 'Good morning'\nexport PATH=\"/opt/a tool/bin:$PATH\" DOTNET_ROOT=/opt/dotnet\n")]
    [InlineData("fish", ".config/fish/config.fish", "echo 'Good morning'\nset -gx PATH '/opt/a tool/bin' $PATH\nset -gx DOTNET_ROOT /opt/dotnet\n")]
    public void ARealShellSaysWhatItsFilesAdd(string shell, string file, string text)
    {
        OnlyWithAShell();
        var program = new[] { "/bin", "/usr/bin", "/usr/local/bin", "/opt/homebrew/bin" }.Select(f => Path.Combine(f, shell)).FirstOrDefault(File.Exists);
        Assert.SkipWhen(program is null, $"There is no {shell} on this machine.");
        var path = Path.Combine(_home, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        var answer = Ask($"unset ZDOTDIR XDG_CONFIG_HOME DOTNET_ROOT\nexport HOME='{_home}' PATH={Launchd}\nexec {program} \"$@\"");
        Assert.NotNull(answer);
        Assert.StartsWith("/opt/a tool/bin:", answer.Path, StringComparison.Ordinal);
        Assert.Contains("/usr/bin", answer.Path.Split(':'));
        Assert.Equal("/opt/dotnet", answer.DotnetRoot);
    }

    [Theory]
    // It greets, repeats the command, and complains.
    [InlineData("echo hello; echo \"$@\"; echo no >&2; PATH=/opt/one:$PATH; export PATH; shift 2; exec /bin/sh \"$@\"")]
    // It leaves something behind that holds the output.
    [InlineData("sleep 20 & PATH=/opt/one:$PATH; export PATH; shift 2; /bin/sh \"$@\"")]
    public void TheAnswerIsFoundAmongWhatElseItWrites(string script)
    {
        OnlyWithAShell();
        var watch = Stopwatch.StartNew();
        Assert.StartsWith("/opt/one:", Ask(script)!.Path, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData("exit 0")]
    [InlineData("echo 'This account is not available.'; exit 1")]
    [InlineData("while :; do echo 0123456789012345678901234567890123456789012345678901234567890123456789; done")]
    [InlineData("cat; exit 3")]
    public void AShellWithoutAnAnswerGivesNone(string script)
    {
        OnlyWithAShell();
        Assert.Null(Ask(script));
    }

    [Fact]
    public async Task AShellThatHangsIsEndedWithWhatItStarted()
    {
        OnlyWithAShell();
        var ids = Path.Combine(_temp.Path, "ids");
        Assert.Null(Ask($"trap '' TERM HUP\nsleep 300 &\necho $$ $! > '{ids}'\nwait", TimeSpan.FromSeconds(3)));
        foreach (var id in (await File.ReadAllTextAsync(ids)).Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            await Sample.WaitUntilAsync(() => Ended(int.Parse(id, CultureInfo.InvariantCulture)), 30_000);
        }

        static bool Ended(int id)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                return process.HasExited;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }
    }

    [Theory]
    [InlineData("zsh")]
    [InlineData("/not/there/zsh")]
    public void AShellThatIsNotThereIsNotStarted(string shell) => Assert.Null(LoginShell.Ask(shell, _home, Patience));

    // ---- The PATH

    [Fact]
    public void TheShellsPathComesFirstAndThenThisWindowsAndTheUsualPlaces()
    {
        var (one, two, three) = (Folder("one"), Folder("two"), Folder("three"));
        var path = new ToolPath(Has(Join(two, one)), () => new(Join(one, two), null), [three, Path.Combine(_temp.Path, "gone"), one], _home);
        Assert.Equal(Join(two, one, three), path.Near("PATH"));
        Assert.True(path.MayHaveMore);
        Assert.Equal(Join(one, two, three), path.Full("PATH"));
        Assert.False(path.MayHaveMore);
        Assert.Equal(Join(one, two, three), path.Near("PATH"));
    }

    [Fact]
    public void TheShellIsAskedOnceAndNotBeforeItIsNeeded()
    {
        var asked = 0;
        var path = new ToolPath(Has(_home), () => { Interlocked.Increment(ref asked); return null; }, [], _home);
        _ = path.Near("PATH");
        _ = path.Full("HOME");
        Assert.Equal(0, asked);
        Parallel.For(0, 8, _ => Assert.Equal(_home, path.Full("PATH")));
        Assert.Equal(1, asked);
    }

    /// <summary>A process looks for a relative part in the folder it runs in, which is the project's.</summary>
    [Fact]
    public void EmptyAndRelativePartsAreLeftOut()
    {
        var (one, two) = (Folder("one"), Folder("two"));
        var odd = Join("", ".", "node_modules/.bin", "~/bin", one, "", "../x");
        Assert.Equal(one, new ToolPath(Has(odd)).Full("PATH"));
        var environment = new Dictionary<string, string?>();
        new ToolPath(Has(odd), () => new(Join(odd, two), "relative"), ["", "."], _home).Give(environment);
        Assert.Equal([new("PATH", Join(one, two))], environment);
    }

    [Fact]
    public void DotnetsOwnFolderIsToldWhenTheShellSaysItOrNobodyCan()
    {
        OnlyWithAShell();
        var dotnet = Folder("home/.dotnet");
        Folder("home/.dotnet/host/fxr");
        File.WriteAllText(Path.Combine(dotnet, "dotnet"), "");
        Assert.Equal("/", Root(new("/bin", "/")));
        Assert.Equal(dotnet, Root(null));
        // The person's terminal has none, so .NET is found in another way there.
        Assert.Null(Root(new("/bin", null)));
        File.WriteAllText(Path.Combine(Folder("other"), "dotnet"), "");
        Assert.Null(Root(null, Path.Combine(_temp.Path, "other")));

        string? Root(ShellAnswer? answer, string own = "")
        {
            var environment = new Dictionary<string, string?>();
            new ToolPath(Has(own), () => answer, [Path.Combine(_home, ".dotnet")], _home).Give(environment);
            return environment.GetValueOrDefault("DOTNET_ROOT");
        }
    }

    [Fact]
    public void TheUsualPlacesHaveWhatMacOSAddsToEveryShell()
    {
        var etc = Folder("etc");
        File.WriteAllText(Path.Combine(etc, "paths"), "/usr/local/bin\n/usr/bin\n");
        File.WriteAllText(Path.Combine(Folder("etc/paths.d"), "dotnet"), "/usr/local/share/dotnet\n");
        File.WriteAllText(Path.Combine(etc, "paths.d", "tool"), "/opt/tool/bin \n");
        var usual = ToolPath.Usual(_home, etc);
        Assert.Equal("/opt/homebrew/bin", usual[0]);
        Assert.Contains("/opt/tool/bin", usual);
        Assert.Contains(Path.Combine(_home, ".dotnet", "tools"), usual);
        Assert.Contains("/usr/local/bin", ToolPath.Usual(_home, Path.Combine(_temp.Path, "gone")));
    }

    // ---- A project

    /// <summary>As when the window is opened from the Dock: dotnet is only on the PATH that the shell's own file makes.</summary>
    [Fact]
    public async Task AProjectIsOpenedAndItsCliRunsWithThePathOfATerminal()
    {
        OnlyWithAShell();
        var (site, tools) = (Folder("site"), Folder("tools"));
        await File.WriteAllTextAsync(Path.Combine(site, "aronia.json"), """{"environments":{"local":{"url":"http://localhost:5180"}},"dev":{"host":"host"}}""");
        await File.WriteAllTextAsync(Path.Combine(Folder("site/.config"), "dotnet-tools.json"), """{"version":1,"isRoot":true,"tools":{"aronia.cli":{"version":"0.5.1","commands":["aronia"]}}}""");
        // The project's own ones must never run.
        Script(site, "dotnet", "echo wrong; exit 9");
        Script(site, "helper", "echo wrong");
        Script(tools, "helper", "printf %s \"$PATH\"");
        Script(tools, "dotnet", """printf '{"ok":true,"data":{"checks":[],"root":"%s","path":"%s"}}\n' "$DOTNET_ROOT" "$(helper)" """);
        var shell = Script(_temp.Path, "shell", $"echo hello\nPATH=:.:{tools}:$PATH\nDOTNET_ROOT={tools}\nexport PATH DOTNET_ROOT\nshift 2\nexec /bin/sh \"$@\"");
        var context = TestCli.Make(Path.Combine(_temp.Path, "config"), _home, new() { ["PATH"] = Launchd });
        var asked = 0;
        // Nothing usual, since this machine may have a dotnet there.
        var path = new ToolPath(Has("/sbin"), () => { asked++; return LoginShell.Ask(shell, _home, Patience); }, [], _home);

        var project = await new LocalProjects(context, path).OpenAsync(site, default);
        Assert.Null(project.ToolProblem);
        Assert.Equal(("dotnet aronia", "0.5.1"), (project.Tool!.Command, project.Tool.Version));

        var runner = new CliRunner(context, path: path);
        runner.Trust(project);
        using var answer = await runner.DoctorAsync(project, new("http://localhost:5180/"), default);
        var data = answer.Envelope!.RootElement.GetProperty("data");
        var given = data.GetProperty("path").GetString()!.Split(':');
        Assert.Equal(tools, given[0]);
        Assert.All(given, p => Assert.True(Path.IsPathFullyQualified(p)));
        Assert.Equal(tools, data.GetProperty("root").GetString());
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task OpeningAProjectAsksTheShellOnlyWhenItsToolIsNotFoundWithoutIt()
    {
        var (site, tools) = (Folder("site"), Folder("tools"));
        await File.WriteAllTextAsync(Path.Combine(site, "aronia.json"), """{"environments":{"local":{"url":"http://localhost:5180"}},"dev":{"host":"host"}}""");
        await File.WriteAllTextAsync(Path.Combine(tools, OperatingSystem.IsWindows() ? "aronia.exe" : "aronia"), "");
        var asked = 0;
        LocalProjects Projects(string own) => new(TestCli.Make(Path.Combine(_temp.Path, "config"), _home), new ToolPath(Has(own), () => { asked++; return new(tools, null); }, [], _home));
        Assert.Equal(ToolSource.Path, (await Projects(tools).OpenAsync(site, default)).Tool!.Source);
        Assert.Equal(0, asked);
        Assert.Equal(ToolSource.Path, (await Projects(_home).OpenAsync(site, default)).Tool!.Source);
        Assert.Equal(1, asked);
    }
}
