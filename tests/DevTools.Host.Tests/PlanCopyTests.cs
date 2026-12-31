#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public sealed class PlanCopyTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly string _home, _root;

    public PlanCopyTests()
    {
        _home = Directory.CreateDirectory(Path.Combine(ProjectReader.RealPath(_temp.Path), "seed")).FullName;
        _root = Directory.CreateDirectory(Path.Combine(_temp.Path, "copies")).FullName;
        Put("plan.yaml", "version: 1\n");
    }

    public void Dispose() => _temp.Dispose();

    private string Plan => Path.Combine(_home, "plan.yaml");

    private string Put(string name, string text)
    {
        var path = Path.GetFullPath(Path.Combine(_home, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private Task<PlanCopy> CopyAsync(int files = 100, long bytes = 10_000, Action<string>? copied = null) =>
        PlanCopy.MakeAsync(Plan, new PlanCopy.Rules { Root = _root, MostFiles = files, MostBytes = bytes, Copied = copied }, default);

    private async Task<string> RefusedAsync(int files = 100, long bytes = 10_000, Action<string>? copied = null)
    {
        var problem = await Assert.ThrowsAsync<DevToolsException>(() => CopyAsync(files, bytes, copied));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        Assert.DoesNotContain(_root, problem.Message, StringComparison.Ordinal);
        return problem.Message;
    }

    [Fact]
    public async Task ItHasEveryFileAndOnlyThisUserCanReadIt()
    {
        Put("texts/one.md", "One");
        Put(".hidden/two", "");
        var copy = await CopyAsync();
        Assert.Equal([".hidden/two", "plan.yaml", "texts/one.md"], Directory.GetFiles(copy.Folder, "*", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = true })
            .Select(f => Path.GetRelativePath(copy.Folder, f).Replace('\\', '/')).Order(StringComparer.Ordinal));
        Assert.Equal("version: 1\n", File.ReadAllText(copy.Plan));
        Assert.Equal(_home, copy.Home);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(copy.Folder));
        }
        Assert.Null(copy.Changed(default));
        Assert.Empty(copy.Differences(default));
        copy.Delete();
        copy.Delete();
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    /// <summary>However the plan writes a name, the file is told of or isn't in the copy.</summary>
    [Theory]
    [InlineData("plan.yaml", "a: { $asset: '@files/a.png' }", "files/a.png")]
    [InlineData("plan.yaml", "a: { $asset: '@./files/../files/a.png' }", "files/a.png")]
    [InlineData("plan.yaml", "a: { \"\\x24blob\": \"@files/\\x61.png\", name: x }", "files/a.png")]
    [InlineData("plan.yaml", "a:\n  $asset: >-\n    @files/a.png", "files/a.png")]
    [InlineData("plan.yaml", "- $markdown: '@one.md'\n- $asset: '@one.md'", "one.md")]
    [InlineData("plan.yaml", "a: { $markdown: '@one.md', name: x }", "one.md")]
    [InlineData("plan.yaml", "a: { $later: ['@files/a.png'] }", "files/a.png")]
    [InlineData("plan.yaml", "a: { $markdown: '@one.md' }", "")]
    [InlineData("plan.yaml", "a: '@../plan.yaml'\nb: '@/etc/hosts'\nc: '@files'\nd: '@'", "")]
    [InlineData("plan.yaml", "# { $asset: '@files/a.png' }\na: files/a.png", "")]
    [InlineData("plan.JSON", "{ \"\\u0024asset\": \"@files\\/a.png\", /* c */ }", "files/a.png")]
    public async Task WhatThePlanNamesIsToldAndTheRestIsNotInTheCopy(string plan, string text, string sent)
    {
        Put(plan, text);
        Put("files/a.png", "A");
        Put("one.md", "One");
        Put("secret.txt", "Secret");
        var copy = await PlanCopy.MakeAsync(Path.Combine(_home, plan), new PlanCopy.Rules { Root = _root }, default);
        Assert.Equal(sent, string.Join(' ', (await copy.KeepNamedAsync(default)).Select(o => o.Name)));
        var left = Directory.GetFiles(copy.Folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(copy.Folder, f).Replace('\\', '/')).Order(StringComparer.Ordinal);
        Assert.Equal(new[] { plan, sent, text.Contains("$markdown", StringComparison.Ordinal) ? "one.md" : "" }.Where(n => n.Length > 0).Distinct().Order(StringComparer.Ordinal), left);
        Assert.Null(copy.Changed(default));
    }

    /// <summary>The CLI finds a file under every name that the file system finds it under, which on Windows and most often on macOS is in any case.</summary>
    [Theory]
    [InlineData("plan.yaml", "a: '@Files/A.png'", "files/a.png", "files/a.png")]
    // What stays for another reason must not be sent under another name without being told.
    [InlineData("plan.yaml", "a: { $markdown: '@one.md' }\nb: '@ONE.md'", "one.md", "one.md")]
    [InlineData("plan.yaml", "a: '@PLAN.yaml'", "plan.yaml", "")]
    public async Task AFileNamedInAnotherCaseIsToldWhereTheFileSystemFindsIt(string plan, string text, string sent, string left)
    {
        Put(plan, text);
        Put("files/a.png", "A");
        Put("one.md", "One");
        var ignored = File.Exists(Path.Combine(_home, "ONE.MD"));
        var copy = await PlanCopy.MakeAsync(Path.Combine(_home, plan), new PlanCopy.Rules { Root = _root }, default);
        Assert.Equal(ignored ? [sent] : [], (await copy.KeepNamedAsync(default)).Select(o => o.Name));
        var kept = ignored || text.Contains("$markdown", StringComparison.Ordinal) ? left : "";
        Assert.Equal(new[] { plan, kept }.Where(n => n.Length > 0).Order(StringComparer.Ordinal),
            Directory.GetFiles(copy.Folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(copy.Folder, f).Replace('\\', '/')).Order(StringComparer.Ordinal));
        Assert.True(copy.IsWhole(default));
    }

    /// <summary>macOS takes an é that is one character and one that is two for the same.</summary>
    [Fact]
    public async Task AFileNamedInAWayThatCannotBeToldIsRefused()
    {
        Put("caf\u00e9.png", "A");
        Put("plan.yaml", "a: \"@cafe\\u0301.png\"");
        var found = File.Exists(Path.Combine(_home, "cafe\u0301.png"));
        var copy = await CopyAsync();
        if (found)
        {
            Assert.Contains("Write the name as the file has it", (await Assert.ThrowsAsync<DevToolsException>(() => copy.KeepNamedAsync(default))).Hint, StringComparison.Ordinal);
            return;
        }
        Assert.Empty(await copy.KeepNamedAsync(default));
        Assert.False(File.Exists(Path.Combine(copy.Folder, "caf\u00e9.png")));
    }

    [Theory]
    [InlineData("plan.yaml", "a: &x { $asset: '@files/a.png' }\nb: *x")]
    [InlineData("plan.json", "{ \"a\": 1, \"a\": \"@files/a.png\" }")]
    [InlineData("plan.json", "{ \"a\": \"@files/\\ud800.png\" }")]
    [InlineData("plan.json", "{")]
    public async Task APlanThatCannotBeReadIsRefused(string plan, string text)
    {
        Put(plan, text);
        Put("files/a.png", "A");
        var copy = await PlanCopy.MakeAsync(Path.Combine(_home, plan), new PlanCopy.Rules { Root = _root }, default);
        Assert.Equal(Failure.Refused, (await Assert.ThrowsAsync<DevToolsException>(() => copy.KeepNamedAsync(default))).Failure);
    }

    [Fact]
    public async Task LinksInsideAreFollowed()
    {
        var one = Put("texts/one.md", "One");
        File.CreateSymbolicLink(Path.Combine(_home, "link.md"), one);
        Directory.CreateSymbolicLink(Path.Combine(_home, "more"), Path.Combine(_home, "texts"));
        File.CreateSymbolicLink(Path.Combine(_home, "nothing"), Path.Combine(_home, "gone"));
        var copy = await CopyAsync();
        foreach (var name in new[] { "link.md", "more/one.md", "texts/one.md" })
        {
            Assert.Null(new FileInfo(Path.Combine(copy.Folder, name)).LinkTarget);
            Assert.Equal("One", File.ReadAllText(Path.Combine(copy.Folder, name)));
            Assert.Equal(one, copy.PlaceOf(name));
        }
        Assert.False(Path.Exists(Path.Combine(copy.Folder, "nothing")));
        // The same content through another link isn't the same file.
        var same = Put("texts/same.md", "One");
        File.SetLastWriteTimeUtc(same, File.GetLastWriteTimeUtc(one));
        File.Delete(Path.Combine(_home, "link.md"));
        File.CreateSymbolicLink(Path.Combine(_home, "link.md"), same);
        Assert.Equal("link.md", copy.Changed(default));
    }

    [Fact]
    public async Task ALinkThatLeadsOutOrInALoopIsRefusedByName()
    {
        var outside = Path.Combine(_temp.Path, "seed-other");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret"), "x");
        void Link(string name, string target) => Directory.CreateSymbolicLink(Path.Combine(_home, name), target);

        Link("out", outside);
        Assert.Contains("The link out leads out", await RefusedAsync(), StringComparison.Ordinal);
        Directory.Delete(Path.Combine(_home, "out"));
        File.CreateSymbolicLink(Path.Combine(_home, "file"), Path.Combine("..", "seed-other", "secret"));
        Assert.Contains("The link file leads out", await RefusedAsync(), StringComparison.Ordinal);
        File.Delete(Path.Combine(_home, "file"));
        Put("texts/one.md", "One");
        Link("texts/up", _home);
        Assert.Contains("texts/up leads back", await RefusedAsync(), StringComparison.Ordinal);
        Directory.Delete(Path.Combine(_home, "texts/up"));
        Link("self", "self");
        Assert.Contains("The link self in the plan's folder loops", await RefusedAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ItCountsBeforeItCopies()
    {
        Put("one", "12345");
        Put("two", "12345");
        var copied = 0;
        Assert.StartsWith("The plan's folder is too large to copy.", await RefusedAsync(files: 2, copied: _ => copied++), StringComparison.Ordinal);
        Assert.StartsWith("The plan's folder is too large to copy.", await RefusedAsync(bytes: 20, copied: _ => copied++), StringComparison.Ordinal);
        Assert.Equal(0, copied);
        (await CopyAsync(files: 3, bytes: 21)).Delete();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AFileThatChangesMeanwhileGivesOneNewTry(int times)
    {
        Put("texts/one.md", "One");
        var changes = 0;
        void Change(string name)
        {
            // After its own turn, or before it: both are seen.
            if (name == "plan.yaml" && changes < times)
            {
                changes++;
                Put("plan.yaml", $"version: {changes + 1}, and longer\n");
            }
        }
        if (times == 1)
        {
            var copy = await CopyAsync(copied: Change);
            Assert.Equal("version: 2, and longer\n", File.ReadAllText(copy.Plan));
            Assert.Null(copy.Changed(default));
            Assert.Single(Directory.GetFileSystemEntries(_root));
            return;
        }
        Assert.Contains("plan.yaml changed while the plan's folder was copied", await RefusedAsync(copied: Change), StringComparison.Ordinal);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task ItSeesEveryKindOfChange()
    {
        var one = Put("one", "abc");
        var time = File.GetLastWriteTimeUtc(one);
        var copy = await CopyAsync();
        Put("a new file", "x");
        Assert.Null(copy.Changed(default));
        // The same size and time, with another content.
        Put("one", "abd");
        File.SetLastWriteTimeUtc(one, time);
        Assert.Equal("one", copy.Changed(default));
        Put("one", "abc");
        File.SetLastWriteTimeUtc(one, time.AddSeconds(1));
        Assert.Equal("one", copy.Changed(default));
        File.SetLastWriteTimeUtc(one, time);
        Assert.Null(copy.Changed(default));
        File.Delete(one);
        Assert.Equal("one", copy.Changed(default));
    }

    [Fact]
    public async Task APlanThatIsNotThereIsSaidByItsOwnPath()
    {
        File.Delete(Plan);
        Assert.Contains(Plan, await RefusedAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyWhatIsOldAndHasTheNameIsLeftOver()
    {
        var now = DateTime.UtcNow;
        string Make(string name, double hours)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
            File.WriteAllText(Path.Combine(folder, "file"), "");
            Directory.SetLastWriteTimeUtc(folder, now.AddHours(-hours));
            return folder;
        }
        var (old, young, other) = (Make("aronia-devtools-plan-1", 25), Make("aronia-devtools-plan-2", 23), Make("aronia-other", 99));
        var link = Path.Combine(_root, "aronia-devtools-plan-3");
        Directory.CreateSymbolicLink(link, other);
        PlanCopy.DeleteLeftOvers(_root, now.AddDays(0));
        PlanCopy.DeleteLeftOvers(Path.Combine(_root, "gone"), now);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(young));
        Assert.True(File.Exists(Path.Combine(other, "file")));
    }
}
