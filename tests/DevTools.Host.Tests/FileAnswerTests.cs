#pragma warning disable xUnit1051
using System.Text;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>Saving a file that an operation answers with. Whatever goes wrong, a file that was there stays, and no part of a new one is left.</summary>
public sealed class FileAnswerTests : IDisposable
{
    private readonly TempDirectory _folder = new();
    private readonly UploadHost _host = new();
    private readonly byte[] _bytes = new byte[2_000_000];
    private readonly string _sha;
    private string _name = "attachment; filename=\"hero.png\"";
    private Func<int, int> _cut = n => n;
    private int _asked;

    public FileAnswerTests()
    {
        new Random(3).NextBytes(_bytes);
        _sha = _host.Keep(_bytes, "hero.png");
        _host.Other = async (path, stream) =>
        {
            if (!path.Contains("/file", StringComparison.Ordinal)) { return false; }
            _asked++;
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {_bytes.Length}\r\nContent-Disposition: {_name}\r\n\r\n"));
            var count = _cut(_bytes.Length);
            await stream.WriteAsync(_bytes.AsMemory(0, count));
            return count == _bytes.Length ? true : throw new IOException();
        };
    }

    public void Dispose() { _host.Dispose(); _folder.Dispose(); }

    private OperationCall Call => new("uploads.file", $$"""{"sha256":"{{_sha}}"}""");
    private string Target => Path.Combine(_folder.Path, "saved.png");
    private string[] There => [.. Directory.GetFileSystemEntries(_folder.Path).Select(f => Path.GetFileName(f)!).Order()];

    [Fact(Timeout = 20000)]
    public async Task ItIsNamedByTheHostAndSavedWhole()
    {
        using var w = await _host.OpenAsync();
        Assert.True((await w.OperationsAsync(default)).Single(o => o.Name == "uploads.file") is { GivesFile: true, Blocked: null });
        Assert.Equal(new FileAnswer("hero.png", _bytes.Length, "image/png"), await w.FileAsync(Call, default));
        var saved = await w.SaveFileAsync(Call, Target, false, default);
        Assert.Equal(("saved.png", _bytes.Length), (saved.Name, saved.Size));
        Assert.Equal(_bytes, File.ReadAllBytes(Target));
        Assert.Equal(["saved.png"], There);
        await Assert.ThrowsAsync<DevToolsException>(() => w.ReadAsync(Call, default));
    }

    /// <summary>Answers a request for a picture, and gives the workspace to ask with.</summary>
    private async Task<Workspace> PictureHost(string type, int length, int status = 200, string? body = null)
    {
        _host.Other = async (path, stream) =>
        {
            if (!path.Contains("/file", StringComparison.Ordinal)) { return false; }
            var bytes = body is null ? _bytes : Encoding.UTF8.GetBytes(body);
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {status} Said\r\nContent-Type: {type}\r\nContent-Length: {length}\r\n\r\n"));
            for (var sent = 0; sent < length; sent += bytes.Length) { await stream.WriteAsync(bytes.AsMemory(0, Math.Min(bytes.Length, length - sent))); }
            return true;
        };
        return await _host.OpenAsync();
    }

    [Fact(Timeout = 20000)]
    public async Task APictureIsAskedForInASmallSize()
    {
        using var w = await PictureHost("image/webp", 3000);
        Assert.Equal(_bytes[..3000], await w.PictureAsync(_sha, default));
        Assert.Equal($"GET uploads/{_sha}/file?w=640&fmt=webp", _host.Requests.Single(r => r.Contains("/file", StringComparison.Ordinal)));
    }

    [Theory(Timeout = 20000)]
    [InlineData("text/html", 100, "isn't a picture")]
    [InlineData("image/webp", FileAnswers.MostPictureBytes + 1, "larger than 8 MB")]
    public async Task WhatIsntASmallPictureIsRefused(string type, int length, string why)
    {
        using var w = await PictureHost(type, length);
        Assert.Contains(why, (await Assert.ThrowsAsync<DevToolsException>(() => w.PictureAsync(_sha, default))).Message);
    }

    [Fact(Timeout = 20000)]
    public async Task AHostThatMakesNoSmallPicturesSaysSo()
    {
        var problem = UploadHost.Problem("usage", "badTransform", 400, "This host renders no transforms.");
        using var w = await PictureHost("application/problem+json", Encoding.UTF8.GetByteCount(problem), 400, problem);
        Assert.Contains("renders no transforms", (await Assert.ThrowsAsync<DevToolsException>(() => w.PictureAsync(_sha, default))).Message);
    }

    [Theory(Timeout = 20000)]
    [InlineData(""), InlineData("../../meta"), InlineData("ABCDEF")]
    public async Task APictureIsOnlyAskedForByAHash(string sha)
    {
        using var w = await PictureHost("image/webp", 3000);
        await Assert.ThrowsAsync<DevToolsException>(() => w.PictureAsync(sha, default));
        Assert.DoesNotContain(_host.Requests, r => r.Contains("uploads", StringComparison.Ordinal));
    }

    [Fact]
    public void ABlobSaysWhetherItHasAPreview()
    {
        string Blob(string rest) => $$"""{"sha256":"{{_sha}}"{{rest}}}""";
        Assert.Equal(new StoredFile(_sha, "image/png", 2560, 1600), HostFiles.Stored(Blob(""","mediaType":"image/png","width":2560,"height":1600""")));
        Assert.Equal(new StoredFile(_sha, null, 0, 0), HostFiles.Stored(Blob(""","mediaType":null,"width":null,"height":-1""")));
        Assert.True(HostFiles.Stored(Blob(""))!.Pictured);
        Assert.All((string[])["image/svg+xml", "image/heic", "video/mp4", "application/pdf"], type => Assert.False(HostFiles.Stored(Blob($",\"mediaType\":\"{type}\""))!.Pictured));
        Assert.All((string?[])[null, "null", "[]", "{}", "nonsense", """{"sha256":"../x"}"""], json => Assert.Null(HostFiles.Stored(json)));
    }

    [Theory]
    [InlineData("../../.bashrc", "bashrc")]
    [InlineData("C:\\Windows\\x.dll", "x.dll")]
    [InlineData("a\u202Egnp.exe", "a-gnp.exe")]
    [InlineData("..", "file")]
    [InlineData(null, "file")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("a/b\nc?.csv", "b-c-.csv")]
    [InlineData("con .txt", "_con .txt")]
    [InlineData("com\u00B9.log", "_com\u00B9.log")]
    [InlineData("conout$", "_conout$")]
    [InlineData("a\u2028b.txt", "a-b.txt")]
    public void ANameFromAHostLeadsNowhere(string? given, string safe) => Assert.Equal(safe, FileAnswers.SafeName(given));

    /// <summary>Most file systems take 255 bytes, and not characters.</summary>
    [Theory]
    [InlineData("\u6F22")]
    [InlineData("\U0001F600")]
    [InlineData("a. ")]
    public void ALongNameFitsAFileSystem(string letter)
    {
        var name = FileAnswers.SafeName(string.Concat(Enumerable.Repeat(letter, 300)) + ".png");
        Assert.InRange(Encoding.UTF8.GetByteCount(name), 100, 240);
        Assert.EndsWith(".png", name);
        Assert.Equal(name, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name)));
        File.WriteAllText(Path.Combine(_folder.Path, name), "x");
        Assert.Equal([name], There);
        Assert.Equal("a-b.txt", FileAnswers.SafeName("a\uD800b.txt"));
        Assert.DoesNotMatch(@"[. ]$", FileAnswers.SafeName(string.Concat(Enumerable.Repeat("a. ", 300))));
    }

    [Fact(Timeout = 20000)]
    public async Task AFileThatIsThereIsOnlyReplacedWhenThePersonSaidSo()
    {
        using var w = await _host.OpenAsync();
        File.WriteAllText(Target, "mine");
        await Assert.ThrowsAsync<DevToolsException>(() => w.SaveFileAsync(Call, Target, false, default));
        Assert.Equal("mine", File.ReadAllText(Target));
        // One that came while the file was on its way counts too.
        File.Delete(Target);
        _cut = n => { File.WriteAllText(Target, "new"); return n; };
        await Assert.ThrowsAsync<DevToolsException>(() => w.SaveFileAsync(Call, Target, false, default));
        Assert.Equal("new", File.ReadAllText(Target));
        Assert.Equal(["saved.png"], There);
        _cut = n => n;
        await w.SaveFileAsync(Call, Target, true, default);
        Assert.Equal(_bytes, File.ReadAllBytes(Target));
    }

    [Fact(Timeout = 20000)]
    public async Task ABrokenConnectionLeavesWhatWasThere()
    {
        using var w = await _host.OpenAsync();
        File.WriteAllText(Target, "mine");
        _cut = n => n / 2;
        await Assert.ThrowsAsync<DevToolsException>(() => w.SaveFileAsync(Call, Target, true, default));
        Assert.Equal(("mine", 2), (File.ReadAllText(Target), _asked));
        Assert.Equal(["saved.png"], There);
        // The second try starts over, and not after the half of the first.
        _cut = n => _asked == 3 ? n / 2 : n;
        await w.SaveFileAsync(Call, Target, true, default);
        Assert.Equal(_bytes, File.ReadAllBytes(Target));
    }

    [Fact(Timeout = 20000)]
    public async Task StopLeavesNothing()
    {
        using var w = await _host.OpenAsync();
        using var stop = new CancellationTokenSource();
        _cut = n => { stop.Cancel(); Thread.Sleep(50); return n; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w.SaveFileAsync(Call, Target, false, stop.Token));
        Assert.Empty(There);
    }

    [Fact(Timeout = 20000)]
    public async Task OtherBytesThanWereAskedForAreNotSaved()
    {
        using var w = await _host.OpenAsync();
        _bytes[7]++;
        var e = await Assert.ThrowsAsync<DevToolsException>(() => w.SaveFileAsync(Call, Target, false, default));
        Assert.Contains("SHA-256", e.Message, StringComparison.Ordinal);
        Assert.Empty(There);
    }

    [Fact(Timeout = 20000)]
    public async Task APlaceThatCannotHaveTheFileSaysSoWithoutThePath()
    {
        using var w = await _host.OpenAsync();
        async Task Refuses(string path)
        {
            var e = await Assert.ThrowsAsync<DevToolsException>(() => w.SaveFileAsync(Call, path, true, default));
            Assert.DoesNotContain(_folder.Path, e.ToString(), StringComparison.Ordinal);
        }
        await Refuses(_folder.Path);
        await Refuses(Path.Combine(_folder.Path, "no", "x.png"));
        if (OperatingSystem.IsWindows()) { return; }
        File.CreateSymbolicLink(Path.Combine(_folder.Path, "link"), Target);
        await Refuses(Path.Combine(_folder.Path, "link"));
        Assert.Equal(["link"], There);
        if (System.Environment.UserName == "root") { return; }
        File.SetUnixFileMode(_folder.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try { await Refuses(Target); } finally { File.SetUnixFileMode(_folder.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }
}
