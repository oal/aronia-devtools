#pragma warning disable xUnit1051
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>Ways to make an upload send what nobody reviewed, leave two files, or say something else than what the host has.</summary>
public sealed class UploadTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 1, 2, 3, 4];
    private readonly TempDirectory _folder = new();
    private readonly UploadHost _host = new();

    public void Dispose() { _host.Dispose(); _folder.Dispose(); }

    private string Make(byte[] bytes, string name = "hero.png") { var path = Path.Combine(_folder.Path, name); File.WriteAllBytes(path, bytes); return path; }

    /// <summary>A picture of several blocks, none like another.</summary>
    private static byte[] Large(int size = 3_000_000) { var bytes = new byte[size]; new Random(5).NextBytes(bytes); Png.CopyTo(bytes, 0); return bytes; }

    private sealed class Told : IProgress<string>
    {
        public ConcurrentQueue<string> All { get; } = [];
        public Action<string>? Then { get; init; }
        public void Report(string value) { All.Enqueue(value); Then?.Invoke(value); }
    }

    private static Task<Outcome> Run(Workspace w, Review review, CancellationToken ct = default, IProgress<string>? progress = null) => w.RunAsync(review, null, ct, progress);

    // ---- What a review says

    [Fact(Timeout = 20000)]
    public async Task ASmallPictureIsReviewedAndThenSentOnce()
    {
        using var w = await _host.OpenAsync();
        var path = Make(Png, "Vår \"hytte\"; 1%.png");
        var review = await w.CheckUploadAsync(path, default);
        Assert.Equal(new FileToSend("Vår \"hytte\"; 1%.png", Png.Length, "image/png", UploadHost.Hash(Png)), review.Upload);
        Assert.Equal(Consent.Enter, review.Consent);
        Assert.Null(review.NothingToDo);
        Assert.Contains(review.NotShown, t => t.Contains("no dry run", StringComparison.Ordinal));
        Assert.Contains(review.NotShown, t => t.Contains("after a day", StringComparison.Ordinal));
        Assert.Empty(_host.Uploads);
        var done = Assert.IsType<Outcome.Done>(await Run(w, review));
        Assert.Equal(UploadHost.Hash(Png), done.File!.Sha256);
        Assert.False(done.Repeated);
        var sent = Assert.Single(_host.Uploads);
        Assert.Equal(("Vår \"hytte\"; 1%.png", UploadHost.Hash(Png)), (sent.Name, sent.Sha));
        // A review runs once, whatever is pressed.
        Assert.Same(done, await Run(w, review));
        Assert.Single(_host.Uploads);
    }

    [Theory(Timeout = 20000)]
    [InlineData("staging", Consent.Click)]
    [InlineData("production", Consent.Name)]
    [InlineData("somewhere", Consent.Name)]
    public async Task ConsentFollowsTheTable(string kind, Consent consent)
    {
        using var host = new UploadHost { Environment = kind };
        using var w = await host.OpenAsync();
        var review = await w.CheckUploadAsync(Make(Png), default);
        Assert.Equal(consent, review.Consent);
        if (consent != Consent.Name) { return; }
        Assert.IsType<Outcome.Refused>(await w.RunAsync(review, "Local", default));
        Assert.Empty(host.Uploads);
        Assert.IsType<Outcome.Done>(await w.RunAsync(review, "local", default));
    }

    [Fact(Timeout = 20000)]
    public async Task AFileThatTheHostHasIsNeverSent()
    {
        _host.Keep(Png, "old-name.png");
        using var w = await _host.OpenAsync();
        var review = await w.CheckUploadAsync(Make(Png), default);
        Assert.NotNull(review.NothingToDo);
        Assert.Equal("old-name.png", review.Known!.Name);
        Assert.IsType<Outcome.Refused>(await Run(w, review));
        Assert.Empty(_host.Uploads);
    }

    [Fact(Timeout = 20000)]
    public async Task ADryRunNeverSendsAFile()
    {
        using var w = await _host.OpenAsync();
        await Assert.ThrowsAsync<DevToolsException>(() => w.CheckAsync(new(HostFiles.Upload, "{}"), default));
        await Assert.ThrowsAsync<DevToolsException>(() => w.CheckAsync(new(HostFiles.Upload, """{"file":"/tmp/hero.png"}"""), default));
        Assert.DoesNotContain(_host.Requests, r => r.StartsWith("POST", StringComparison.Ordinal));
    }

    // ---- What isn't a file to send

    [Fact(Timeout = 20000)]
    public async Task OnlyAnOrdinaryFileThatCanBeReadIsReviewed()
    {
        using var w = await _host.OpenAsync();
        async Task Refuses(string path, string says)
        {
            var e = await Assert.ThrowsAsync<DevToolsException>(() => w.CheckUploadAsync(path, default).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains(says, e.Message, StringComparison.Ordinal);
            // Neither the sentence nor what is behind it has the path.
            Assert.DoesNotContain(_folder.Path, e.ToString(), StringComparison.Ordinal);
        }
        await Refuses(_folder.Path, "a folder");
        await Refuses(Path.Combine(_folder.Path, "gone.png"), "isn't there");
        await Refuses(Path.Combine(_folder.Path, "no", "folder.png"), "isn't there");
        await Refuses(Make([], "empty.png"), "empty");
        await Refuses("", "path of a file");
        await Refuses("a\0b", "path of a file");
        if (OperatingSystem.IsWindows()) { return; }
        var link = Path.Combine(_folder.Path, "link.png");
        File.CreateSymbolicLink(link, Make(Png));
        await Refuses(link, "a link");
        var broken = Path.Combine(_folder.Path, "broken.png");
        File.CreateSymbolicLink(broken, Path.Combine(_folder.Path, "nowhere"));
        await Refuses(broken, "a link");
        // Opening a pipe waits for someone to write to it.
        var pipe = Path.Combine(_folder.Path, "pipe");
        using (var made = Process.Start("mkfifo", [pipe])) { await made.WaitForExitAsync(); }
        await Refuses(pipe, "ordinary file");
        await Refuses("/dev/zero", "empty");
        var secret = Make(Png, "secret.png");
        File.SetUnixFileMode(secret, UnixFileMode.None);
        if (System.Environment.UserName != "root") { await Refuses(secret, "may not read"); }
        Assert.Empty(_host.Uploads);
    }

    // ---- The file changes after the review

    [Theory(Timeout = 20000)]
    [InlineData("first byte")]
    [InlineData("last byte")]
    [InlineData("longer")]
    [InlineData("shorter")]
    [InlineData("gone")]
    [InlineData("link")]
    [InlineData("folder")]
    public async Task AFileThatIsAnotherThanTheReviewedOneLeavesNothingOnTheHost(string how)
    {
        using var w = await _host.OpenAsync();
        var bytes = Large();
        var path = Make(bytes);
        var review = await w.CheckUploadAsync(path, default);
        var now = bytes.ToArray();
        switch (how)
        {
            case "first byte": now[20]++; File.WriteAllBytes(path, now); break;
            case "last byte": now[^1]++; File.WriteAllBytes(path, now); break;
            case "longer": File.WriteAllBytes(path, [.. now, 1]); break;
            case "shorter": File.WriteAllBytes(path, now[..^1]); break;
            case "gone": File.Delete(path); break;
            case "link": File.Delete(path); File.CreateSymbolicLink(path, Make(now, "other.png")); break;
            default: File.Delete(path); Directory.CreateDirectory(path); break;
        }
        var outcome = await Run(w, review);
        if (how is "gone" or "link" or "folder") { Assert.Contains("kept nothing", Assert.IsType<Outcome.Refused>(outcome).Problem.Message, StringComparison.Ordinal); }
        else { Assert.Contains("has changed", Assert.IsType<Outcome.Stale>(outcome).Message, StringComparison.Ordinal); }
        Assert.Empty(_host.Files);
        // It isn't sent again, since it would be the same.
        Assert.False(Assert.Single(_host.Uploads).Whole);
    }

    [Fact(Timeout = 20000)]
    public async Task AFileThatChangesWhileItIsSentLeavesNothing()
    {
        using var w = await _host.OpenAsync();
        // Larger than what the connection holds, so that most of it isn't read when it changes.
        var path = Make(Large(30_000_000));
        var review = await w.CheckUploadAsync(path, default);
        var changed = false;
        _host.Slowly = at =>
        {
            if (at > 100_000 && !changed) { changed = true; using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); file.Position = file.Length - 5; file.WriteByte(7); file.WriteByte(8); }
            return Task.CompletedTask;
        };
        Assert.IsType<Outcome.Stale>(await Run(w, review));
        Assert.True(changed);
        Assert.Empty(_host.Files);
    }

    // ---- The connection

    [Theory(Timeout = 20000)]
    [InlineData(3_000_000)]
    [InlineData(30_000_000)]
    // The connection itself holds some megabytes, so all of a small file is on its way when it breaks, and a large one isn't.
    public async Task AConnectionThatBreaksOnceIsMadeAgain(int size)
    {
        using var w = await _host.OpenAsync();
        _host.Break = n => n == 1 ? 1_000_000 : null;
        var review = await w.CheckUploadAsync(Make(Large(size)), default);
        Assert.IsType<Outcome.Done>(await Run(w, review));
        Assert.Equal([false, true], _host.Uploads.Select(u => u.Whole));
        Assert.Single(_host.Uploads.Select(u => u.Key).Distinct());
        Assert.Single(_host.Files);
    }

    [Fact(Timeout = 20000)]
    public async Task OneThatBreaksInTheMiddleEachTimeHasKeptNothing()
    {
        using var w = await _host.OpenAsync();
        _host.Break = _ => 1_000_000;
        var review = await w.CheckUploadAsync(Make(Large(30_000_000)), default);
        var refused = Assert.IsType<Outcome.Refused>(await Run(w, review));
        Assert.Contains("kept nothing", refused.Problem.Message, StringComparison.Ordinal);
        Assert.Contains("of 30 MB", refused.Problem.Message, StringComparison.Ordinal);
        Assert.Equal(2, _host.Uploads.Count);
        Assert.Empty(_host.Files);
    }

    [Fact(Timeout = 20000)]
    public async Task ALostAnswerIsAskedForAndNothingIsSentAgain()
    {
        using var w = await _host.OpenAsync();
        _host.Lose = _ => true;
        var review = await w.CheckUploadAsync(Make(Large()), default);
        var done = Assert.IsType<Outcome.Done>(await Run(w, review));
        Assert.Equal(review.Upload!.Sha256, done.File!.Sha256);
        Assert.Single(_host.Uploads);
    }

    [Theory(Timeout = 20000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AskAgainAsksBeforeItSends(bool arrived)
    {
        using var w = await _host.OpenAsync();
        var silent = false;
        _host.Silent = () => silent;
        _host.Lose = n => { silent = true; return n == 1; };
        var review = await w.CheckUploadAsync(Make(Large()), default);
        var unknown = Assert.IsType<Outcome.Unknown>(await Run(w, review));
        Assert.Contains("may have been carried out", unknown.Message, StringComparison.Ordinal);
        // Still nobody there: never done, and never sent blindly.
        Assert.IsType<Outcome.Unknown>(await Run(w, review));
        Assert.Single(_host.Uploads);
        _host.Silent = () => false;
        if (!arrived) { _host.Files.Clear(); }
        var done = Assert.IsType<Outcome.Done>(await Run(w, review));
        Assert.Equal(arrived ? 1 : 2, _host.Uploads.Count);
        if (arrived) { Assert.True(done.Repeated); Assert.Single(_host.Files); }
    }

    [Fact(Timeout = 20000)]
    public async Task AnOldReviewWithoutAnAnswerIsNeverSentAgain()
    {
        using var w = await _host.OpenAsync();
        var silent = false;
        _host.Silent = () => silent;
        _host.Lose = _ => silent = true;
        var review = await w.CheckUploadAsync(Make(Png), default);
        Assert.IsType<Outcome.Unknown>(await Run(w, review));
        _host.Silent = () => false;
        _host.Files.Clear();
        _host.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Contains("too old", Assert.IsType<Outcome.Unknown>(await Run(w, review)).Message, StringComparison.Ordinal);
        Assert.Single(_host.Uploads);
    }

    [Fact(Timeout = 20000)]
    public async Task AnOldReviewSendsNothing()
    {
        using var w = await _host.OpenAsync();
        var review = await w.CheckUploadAsync(Make(Png), default);
        _host.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.IsType<Outcome.Stale>(await Run(w, review));
        Assert.Empty(_host.Uploads);
    }

    [Fact(Timeout = 30000)]
    public async Task ASlowConnectionMayTakeLongerThanTheLimitAndADeadOneMayNot()
    {
        using var w = await _host.OpenAsync(writeTimeout: TimeSpan.FromSeconds(2));
        var hang = new TaskCompletionSource();
        _host.Slowly = _ => Task.Delay(3);
        var path = Make(Large(30_000_000));
        var watch = Stopwatch.StartNew();
        Assert.IsType<Outcome.Done>(await Run(w, await w.CheckUploadAsync(path, default)));
        Assert.True(watch.Elapsed > TimeSpan.FromSeconds(2.5), $"It took {watch.Elapsed}, which shows nothing.");
        _host.Slowly = at => at > 100_000 ? hang.Task : Task.CompletedTask;
        var bytes = Large(30_000_000);
        bytes[^1]++;
        var refused = Assert.IsType<Outcome.Refused>(await Run(w, await w.CheckUploadAsync(Make(bytes, "two.png"), default)));
        Assert.Contains("timed out", refused.Problem.Message, StringComparison.Ordinal);
        hang.SetResult();
    }

    // ---- Stop

    [Fact(Timeout = 20000)]
    public async Task StopInTheMiddleEndsTheCallAndTheReviewStillHolds()
    {
        using var w = await _host.OpenAsync();
        using var stop = new CancellationTokenSource();
        _host.Slowly = async at => { if (at > 500_000) { await stop.CancelAsync(); await Task.Delay(20); } };
        var review = await w.CheckUploadAsync(Make(Large(30_000_000)), default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(w, review, stop.Token));
        var first = Assert.Single(_host.Uploads);
        Assert.False(first.Whole);
        Assert.Empty(_host.Files);
        _host.Slowly = _ => Task.CompletedTask;
        Assert.IsType<Outcome.Done>(await Run(w, review));
        Assert.Single(_host.Files);
    }

    [Fact(Timeout = 20000)]
    public async Task StopAfterTheEndWasSentIsUnknownAndNotNothing()
    {
        using var w = await _host.OpenAsync();
        using var stop = new CancellationTokenSource();
        var review = await w.CheckUploadAsync(Make(Large()), default);
        var go = new TaskCompletionSource();
        _host.Change = b => { go.Task.Wait(); return b; };
        var told = new Told { Then = t => { if (t.StartsWith("All of it", StringComparison.Ordinal)) { stop.Cancel(); } } };
        var outcome = await Run(w, review, stop.Token, told);
        Assert.Contains("the waiting was stopped", Assert.IsType<Outcome.Unknown>(outcome).Message, StringComparison.OrdinalIgnoreCase);
        go.SetResult();
        await Sample.WaitUntilAsync(() => _host.Files.Count == 1);
        Assert.IsType<Outcome.Done>(await Run(w, review));
        Assert.Single(_host.Uploads);
    }

    [Fact(Timeout = 20000)]
    public async Task StopBeforeItIsSentSendsNothing()
    {
        using var w = await _host.OpenAsync();
        var review = await w.CheckUploadAsync(Make(Png), default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(w, review, new CancellationToken(true)));
        Assert.Empty(_host.Uploads);
        Assert.IsType<Outcome.Done>(await Run(w, review));
    }

    // ---- What the host says

    [Fact(Timeout = 20000)]
    public async Task ARefusalComesBeforeTheFileIsSent()
    {
        using var w = await _host.OpenAsync();
        _host.Refuse = _ => UploadHost.Raw(403, UploadHost.Problem("refused", "missingPermission", 403, "You may not upload."), "Connection: close\r\n");
        var refused = Assert.IsType<Outcome.Refused>(await Run(w, await w.CheckUploadAsync(Make(Large(30_000_000)), default)));
        Assert.Equal("You may not upload.", refused.Problem.Message);
        Assert.Equal(0, Assert.Single(_host.Uploads).Bytes);
    }

    [Fact(Timeout = 20000)]
    public async Task AnEndedSignInIsRenewedAndTheFileSentOnce()
    {
        using var w = await _host.OpenAsync(renew: (_, _) => Task.FromResult<string?>("fresh"));
        _host.Refuse = n => n == 1 ? UploadHost.Raw(401, UploadHost.Problem("unauthenticated", "invalidToken", 401, "Expired."), "Connection: close\r\n") : null;
        Assert.IsType<Outcome.Done>(await Run(w, await w.CheckUploadAsync(Make(Large()), default)));
        Assert.Equal(["Bearer tok", "Bearer fresh"], _host.Uploads.Select(u => u.Bearer));
    }

    /// <summary>The host doesn't compare the file when it knows the key, and answers with the first one.</summary>
    [Fact(Timeout = 20000)]
    public async Task AnAnswerAboutAnotherFileIsNeverDone()
    {
        using var w = await _host.OpenAsync();
        var other = _host.Keep([1, 2, 3], "other.bin");
        _host.Refuse = _ => UploadHost.Raw(201, $$"""{"blob":{"sha256":"{{other}}","size":3,"mediaType":"application/octet-stream","name":"other.bin"},"created":false}""", "Aronia-Idempotent-Replay: true\r\nConnection: close\r\n");
        var review = await w.CheckUploadAsync(Make(Png), default);
        Assert.Contains("another file", Assert.IsType<Outcome.Unknown>(await Run(w, review)).Message, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task APictureThatTheHostChangesIsNamedByWhatItKeeps()
    {
        using var w = await _host.OpenAsync();
        _host.Change = b => b[..^2];
        var path = Make(Png);
        var done = Assert.IsType<Outcome.Done>(await Run(w, await w.CheckUploadAsync(path, default)));
        Assert.Equal(UploadHost.Hash(Png[..^2]), done.File!.Sha256);
        Assert.Contains(done.Answer.Facts, f => f.Label == "changed by the host");
        // The next check knows it by what was sent.
        Assert.Equal(done.File.Sha256, (await w.CheckUploadAsync(path, default)).Known!.Sha256);
    }

    [Fact(Timeout = 20000)]
    public async Task AnAnswerThatIsNoAnswerIsAskedAbout()
    {
        using var w = await _host.OpenAsync();
        _host.Refuse = _ => UploadHost.Raw(201, "<html>hello</html>", "Connection: close\r\n");
        Assert.IsType<Outcome.Unknown>(await Run(w, await w.CheckUploadAsync(Make(Png), default)));
    }

    // ---- What is kept, and what is told

    [Fact(Timeout = 20000)]
    public async Task ThePathIsNowhereInAReviewOrAnOutcome()
    {
        using var w = await _host.OpenAsync();
        var path = Make(Large());
        var review = await w.CheckUploadAsync(path, default);
        File.Delete(path);
        var outcome = Assert.IsType<Outcome.Refused>(await Run(w, review));
        var shown = string.Join("\n", review.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => $"{p.GetValue(review)}")
            .Concat(review.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Select(f => $"{f.GetValue(review)}"))
            .Concat([review.Preview.Json, review.Call.Json, .. review.Preview.Facts.Select(f => f.Value.Text ?? ""), outcome.Problem.ToString()]));
        Assert.DoesNotContain(_folder.Path, shown, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task ProgressGrowsAndNobodyListeningDoesNoHarm()
    {
        using var w = await _host.OpenAsync();
        _host.Slowly = _ => Task.Delay(1);
        var told = new Told { Then = _ => throw new InvalidOperationException("The window is gone.") };
        Assert.IsType<Outcome.Done>(await Run(w, await w.CheckUploadAsync(Make(Large(30_000_000)), default), progress: told));
        Assert.Contains(told.All, t => t.EndsWith("of 30 MB sent.", StringComparison.Ordinal));
        Assert.StartsWith("All of it", told.All.Last(), StringComparison.Ordinal);
    }

    [Fact(Timeout = 60000)]
    public async Task MemoryDoesNotGrowWithTheFile()
    {
        using var w = await _host.OpenAsync();
        var path = Path.Combine(_folder.Path, "large.bin");
        using (var file = File.Create(path)) { file.SetLength(200_000_000); }
        // The connection breaks before the end, or this host would keep all of it in its own memory.
        _host.Break = n => n == 1 ? 1_000_000 : 2_000_000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var all = GC.GetTotalAllocatedBytes(precise: true);
        await LocalFile.ReadAsync(path, null, default);
        Assert.True(GC.GetTotalAllocatedBytes(precise: true) - all < 20_000_000, "Hashing allocates with the size of the file.");
        using var body = new UploadBody(path, new("large.bin", 200_000_000, "application/octet-stream", new string('0', 64)), null);
        all = GC.GetTotalAllocatedBytes(precise: true);
        await Assert.ThrowsAnyAsync<Exception>(() => body.CopyToAsync(Stream.Null));
        Assert.True(body.Changed);
        Assert.True(GC.GetTotalAllocatedBytes(precise: true) - all < 20_000_000, "Sending allocates with the size of the file.");
        Assert.True(before >= 0);
    }

    // ---- What the host says about another file

    [Theory(Timeout = 20000)]
    [InlineData("plans/apply")]
    [InlineData("entries")]
    [InlineData("uploads/other")]
    public async Task AFileGoesOnlyToWhereUploadsGo(string path)
    {
        _host.Catalog = text => text.Replace("\"/api/authoring/v1/uploads\"", $"\"/api/authoring/v1/{path}\"", StringComparison.Ordinal);
        using var w = await _host.OpenAsync();
        Assert.Contains("doesn't know", (await Assert.ThrowsAsync<DevToolsException>(() => w.CheckUploadAsync(Make(Png), default))).Message);
    }

    [Theory(Timeout = 20000)]
    [InlineData(301)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ARedirectIsNeverFollowed(int status)
    {
        using var elsewhere = new UploadHost();
        _host.Refuse = _ => UploadHost.Raw(status, "{}", $"Location: {elsewhere.Url}api/authoring/v1/uploads\r\n");
        using var w = await _host.OpenAsync();
        var outcome = await Run(w, await w.CheckUploadAsync(Make(Large()), default));
        Assert.IsType<Outcome.Refused>(outcome);
        Assert.Empty(elsewhere.Requests);
        Assert.Equal(0, _host.Uploads.Sum(u => u.Bytes));
    }

    [Fact(Timeout = 20000)]
    public async Task AnAnswerAboutAnotherFileIsntShownAsThisOne()
    {
        var other = _host.Keep([.. Png, 9], "other.png");
        var mine = UploadHost.Hash(Png);
        // The host has the file, but answers with the first one that came with the key.
        _host.Rewrite = answer => answer.Replace(mine, other, StringComparison.Ordinal).Replace("hero.png", "other.png", StringComparison.Ordinal);
        using var w = await _host.OpenAsync();
        var done = Assert.IsType<Outcome.Done>(await Run(w, await w.CheckUploadAsync(Make(Png), default)));
        Assert.Equal(mine, done.File!.Sha256);
        var shown = string.Join('\n', done.Answer.Facts.Select(f => f.Value.Text)) + done.Answer.Json;
        Assert.DoesNotContain(other, shown);
        Assert.DoesNotContain("other bytes", shown);
    }

    [Fact(Timeout = 20000)]
    public async Task AFileThatTheHostHasWithOtherBytesSaysSoBeforeItIsUsed()
    {
        _host.Change = b => [.. b, 7];
        using var w = await _host.OpenAsync();
        var path = Make(Png);
        var done = Assert.IsType<Outcome.Done>(await Run(w, await w.CheckUploadAsync(path, default)));
        var again = await w.CheckUploadAsync(path, default);
        Assert.Equal(done.File, again.Known);
        Assert.NotEqual(UploadHost.Hash(Png), again.Known!.Sha256);
        Assert.Contains(again.Preview.Facts, f => f.Value.Text!.Contains("other bytes", StringComparison.Ordinal));
    }

    [Fact(Timeout = 20000)]
    public async Task AChangedPictureKeepsTheNameThatItWasSentWith()
    {
        _host.Change = b => [.. b, 7];
        var sha = _host.Keep([.. Png, 7], "older.png");
        using var w = await _host.OpenAsync();
        var done = Assert.IsType<Outcome.Done>(await Run(w, await w.CheckUploadAsync(Make(Png, "mine.png"), default)));
        Assert.Equal((sha, "mine.png"), (done.File!.Sha256, done.File.Name));
    }
}
