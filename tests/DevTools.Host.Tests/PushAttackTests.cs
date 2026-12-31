#pragma warning disable xUnit1051
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>What must not happen in a push, whatever the two hosts and the connections do.</summary>
public class PushAttackTests
{
    private static Task<DevToolsException> RefusedAsync(PushRig rig, bool reset = false) => Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync(reset: reset));
    private static int Dry(PushRig rig) => rig.To.Sent.Count(s => s.Method == "POST");

    // ---- The source is only read

    [Fact(Timeout = 20000)]
    public async Task TheSourceGetsOnlyGetsWhateverItAnswers()
    {
        using var rig = new PushRig();
        rig.From.Add("One", "file one");
        rig.From.Add("Two");
        rig.From.Add("Three");
        // Each request goes wrong once: refused, too many, broken off.
        rig.From.First = (_, number) => (number % 4) switch
        {
            1 => Reply.Json("{}", 503, ("Retry-After", "0")), 2 => Reply.Json("{}", 429), 3 => throw new HttpRequestException("reset"), _ => null,
        };
        Assert.IsType<Outcome.Done>(await rig.PushAsync());
        Assert.Equal(3, rig.To.Published.Count);
        Assert.All(rig.From.Sent, s => Assert.Equal(("GET", ""), (s.Method, s.Body)));
    }

    [Theory(Timeout = 20000)]
    [InlineData(301)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ARedirectOfTheSourceIsNotFollowed(int status)
    {
        using var rig = new PushRig();
        rig.From.First = (path, _) => path.StartsWith("sync/", StringComparison.Ordinal) ? Reply.Json("{}", status, ("Location", "http://localhost:5000/api/authoring/v1/sync/push")) : null;
        Assert.True((await RefusedAsync(rig)).AtSource);
        Assert.Equal(2, rig.From.Sent.Count);
        Assert.Equal(0, Dry(rig));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("HEAD")]
    [InlineData("QUERY")]
    public async Task NothingButAGetGetsPastItsHandler(string method)
    {
        var inner = new FakeHandler((_, _) => Reply.Json("{}"));
        using var client = new HttpClient(new SourceFeed.OnlyGet(inner));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "http://localhost/")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://localhost/") { Content = new StringContent("{}") }));
        Assert.Empty(inner.Requests);
        await client.GetAsync("http://localhost/");
        Assert.Single(inner.Requests);
    }

    [Fact]
    public void TheSourceHasNoOtherWayOut()
    {
        var code = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src", "DevTools.Host", "Writing", "SourceFeed.cs"));
        Assert.Single(Regex.Matches(code, @"new HostSession\("));
        Assert.Contains("new HostSession(environment.Url, token, agent, new OnlyGet(handler)", code, StringComparison.Ordinal);
        Assert.Equal(["BaseUrl", "Dispose", "GetFileAsync"], Regex.Matches(code, @"_session\.(\w+)").Select(m => m.Groups[1].Value).Distinct().Order());
        Assert.DoesNotMatch(@"HttpClient|WriteCall|PostReadAsync|HttpMethod\.(?!Get\b)", code);
        static string Here([CallerFilePath] string path = "") => path;
    }

    [Fact(Timeout = 20000)]
    public async Task ARenewedSignInStaysWithItsHost()
    {
        using var rig = new PushRig();
        foreach (var i in Enumerable.Range(0, 6)) { rig.From.Add($"Entry {i}", $"file {i}"); }
        var (from, to) = (new List<string>(), new List<string>());
        rig.RenewSource = (failed, _) => { from.Add(failed); return Task.FromResult<string?>(rig.From.Bearer); };
        rig.RenewTarget = (failed, _) => { to.Add(failed); return Task.FromResult<string?>(rig.To.Bearer); };
        var review = await rig.CheckAsync();
        // Both sign-ins end several times on the way.
        rig.Told.Then = said => { if (!said.Contains("sent:", StringComparison.Ordinal)) { return; } rig.From.Bearer = $"source-token-{rig.From.Sent.Count}"; rig.To.Bearer = $"target-token-{rig.To.Sent.Count}"; };
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.Equal(6, rig.To.Published.Count);
        Assert.NotEmpty(from);
        Assert.NotEmpty(to);
        Assert.All(from.Concat(rig.From.Sent.Select(s => s.Bearer!)), t => Assert.StartsWith("source-token", t, StringComparison.Ordinal));
        Assert.All(to.Concat(rig.To.Sent.Select(s => s.Bearer!)), t => Assert.StartsWith("target-token", t, StringComparison.Ordinal));
        Assert.All(rig.From.Sent, s => Assert.Equal("GET", s.Method));
    }

    [Fact(Timeout = 20000)]
    public async Task ALostSignInAtTheSourceIsNotOneOfTheOpenEnvironment()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.From.Bearer = "another";
        var e = await RefusedAsync(rig);
        Assert.Equal((Failure.Refused, true, "Sign in to staging and check again."), (e.Failure, e.AtSource, e.Hint));
        Assert.Equal(0, Dry(rig));
    }

    // ---- Refused before anything is sent

    [Theory(Timeout = 20000)]
    [InlineData("http://localhost:5000/", "http://127.0.0.1:5000/")]
    [InlineData("http://LOCALHOST:5000", "http://localhost:5000/")]
    [InlineData("http://[::1]:5000/", "http://localhost:5000/")]
    [InlineData("https://example.com/", "https://example.com.:443/")]
    public async Task TheSameAddressIsRefusedBeforeEitherIsAsked(string from, string to)
    {
        using var rig = new PushRig(from: from, to: to);
        var asked = rig.To.Sent.Count;
        Assert.Contains("have the same address", (await RefusedAsync(rig)).Message, StringComparison.Ordinal);
        Assert.Empty(rig.From.Sent);
        Assert.Equal(asked, rig.To.Sent.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task ADatabaseIsNotPushedToItself()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.To.Database = rig.From.Database;
        Assert.Contains("have the same database", (await RefusedAsync(rig)).Message, StringComparison.Ordinal);
        Assert.Equal(0, Dry(rig));
        Assert.Equal("status", Assert.Single(rig.From.Sent).Path);
    }

    [Theory(Timeout = 20000)]
    [InlineData(true, "restored")]
    [InlineData(false, "restored")]
    [InlineData(true, "restoredOutboundOn")]
    [InlineData(false, "restoredOutboundOn")]
    [InlineData(true, "notChecked")]
    [InlineData(false, "notChecked")]
    public async Task ARestoredDatabaseTakesNoPart(bool source, string restored)
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        if (source) { rig.From.Restored = restored; } else { rig.To.Restored = restored; }
        Assert.Contains($"The database of {(source ? "staging" : "main")} was restored", (await RefusedAsync(rig)).Message, StringComparison.Ordinal);
        Assert.Equal(0, Dry(rig));
    }

    [Theory(Timeout = 20000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADatabaseWithoutAnIdTakesNoPart(bool source)
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        if (source) { rig.From.Database = null; } else { rig.To.Database = null; }
        Assert.Contains("doesn't say which database it has", (await RefusedAsync(rig)).Message, StringComparison.Ordinal);
        Assert.Equal(0, Dry(rig));
    }

    [Fact(Timeout = 20000)]
    public async Task WhatTheTargetRefusesIsToldWithItsHint()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.To.Accepts = false;
        Assert.Equal("Add the sender's name to Aronia:Sync:PushFrom.", (await RefusedAsync(rig)).Hint);
        (rig.To.Accepts, rig.To.Schema) = (true, "sha256:two");
        Assert.Equal("The two run different schemas.", (await RefusedAsync(rig)).Message);
        Assert.Empty(rig.To.Real);
    }

    [Theory(Timeout = 20000)]
    [InlineData("\"sync.push\"", "\"sync.other\"", "main takes no pushes")]
    [InlineData("v1/sync/push", "v1/content/reset", "in a way that this version doesn't know")]
    [InlineData("\"name\":\"sync.push\",\"effect\":\"write\"", "\"name\":\"sync.push\",\"effect\":\"destructive\"", "in a way that this version doesn't know")]
    public async Task AnOlderOrAnotherHostGetsNothing(string what, string with, string message)
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.To.Catalog = t => t.Replace(what, with, StringComparison.Ordinal);
        Assert.Contains(message, (await RefusedAsync(rig)).Message, StringComparison.Ordinal);
        Assert.Equal(0, Dry(rig));
    }

    [Fact(Timeout = 20000)]
    public async Task ADryRunThatDoesNotSaySoMayHaveRun()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.To.Silent = true;
        Assert.True((await RefusedAsync(rig)).MayHaveRun);
    }

    [Fact(Timeout = 20000)]
    public async Task ACursorThatTheSourceDoesNotKnowOffersToSendAllAgain()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.To.Cursor = "1.99";
        var e = await RefusedAsync(rig);
        Assert.Equal((true, true), (e.SendAllAgain, e.AtSource));
        Assert.Equal(1, (await rig.CheckAsync(reset: true)).Push!.Read);
    }

    // ---- A feed that isn't one

    public static TheoryData<string, string, string> OddPages => new()
    {
        { "\"items\":[", "\"items\":7,\"x\":[", "no items" },
        { "\"schema\":\"sha256:one\"", "\"schema\":\"\"", "no schema" },
        { "\"since\":null", "\"since\":\"1.7\"", "another place" },
        { "\"since\":null", "\"since\":null,\"Reset\":true,\"SINCE\":\"1.0\"", "'since'" },
        { "\"deleted\":false", "\"Deleted\":true", "'deleted'" },
        { "\"deleted\":false", "\"deleted\":false,\"deleted\":true", "" },
        { "\"entry\":\"", "\"entry\":\"x", "without an id" },
        { "\"size\":8", "\"size\":-1", "without a SHA-256 or a size" },
        { "\"size\":8", "\"size\":\"8\"", "without a SHA-256 or a size" },
        { "\"sha256\":\"", "\"sha256\":\"../", "without a SHA-256 or a size" },
        { "\"environment\":{\"id\":\"0195f3a2", "\"environment\":{\"id\":\"1195f3a2", "Another database" },
        { "{\"environment\"", "[{\"environment\"", "" },
        { "\"scrubbed\":false}", "\"scrubbed\":false},\"finish\":true,\"x\":{}", "" },
    };

    [Theory(Timeout = 20000)]
    [MemberData(nameof(OddPages))]
    public async Task APageThatIsNotOneEndsTheCheck(string what, string with, string says)
    {
        using var rig = new PushRig();
        rig.From.Add("One", "file one");
        rig.From.Page = (_, json) => json.Contains(what, StringComparison.Ordinal) ? json.Replace(what, with, StringComparison.Ordinal) : throw new InvalidOperationException("The page has no such text.");
        var e = await RefusedAsync(rig);
        Assert.True(e.AtSource);
        Assert.Contains(says, e.Message, StringComparison.Ordinal);
        Assert.Equal(0, Dry(rig));
    }

    [Fact(Timeout = 20000)]
    public async Task ThePlaceMayNotComeTwice()
    {
        using var rig = new PushRig();
        rig.From.Page = (since, json) => json.Replace("\"next\":\"1.0\",\"more\":false", $"\"next\":\"{(since == "1.0" ? "1.00" : "1.0")}\",\"more\":true", StringComparison.Ordinal);
        Assert.Contains("the same place twice", (await RefusedAsync(rig)).Message, StringComparison.Ordinal);
        Assert.InRange(rig.From.Sent.Count, 3, 5);
        Assert.Empty(rig.To.Real);
    }

    [Fact(Timeout = 60000)]
    public async Task AFeedWithoutAnEndIsReadInPartAndSentToALimit()
    {
        using var rig = new PushRig();
        var place = 0;
        rig.From.Page = (_, json) => Regex.Replace(json, "\"next\":\"[^\"]*\",\"more\":false", $"\"next\":\"1.0.{++place}\",\"more\":true");
        var review = await rig.CheckAsync();
        Assert.Equal(200, rig.From.Sent.Count(s => s.Path.StartsWith("sync/", StringComparison.Ordinal)));
        Assert.False(review.Push!.ReadAll);
        var refused = Assert.IsType<Outcome.Refused>(await rig.RunAsync(review));
        Assert.Contains("10,000 steps were done. staging still has more, and that is as far as one run goes.", refused.Problem.Message, StringComparison.Ordinal);
        Assert.Equal(10_000, rig.To.Pushes.Count);
        Assert.Empty(rig.To.Published);
    }

    [Theory(Timeout = 20000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APageThatIsTooLongIsNotKept(bool saysHowLong)
    {
        // It is stopped at the limit, although the source would send without an end.
        var endless = new Endless();
        using var rig = new PushRig(mostPageBytes: 1_000_000, source: new FakeHandler((r, _) => r.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)
            ? Reply.Json(PushTo.Status(PushFrom.Id, "local", "staging", "no"))
            : new HttpResponseMessage { Content = saysHowLong ? new StreamContent(endless) { Headers = { ContentLength = 100_000_000 } } : new StreamContent(endless) }));
        Assert.Contains("longer than 1 MB", (await RefusedAsync(rig)).Message, StringComparison.Ordinal);
        Assert.InRange(endless.Given, 0, 1_500_000);
        Assert.Equal(0, Dry(rig));
    }

    [Theory(Timeout = 20000)]
    [InlineData(400)]
    [InlineData(500)]
    public async Task AnErrorThatIsTooLongIsNotKept(int status)
    {
        var endless = new Endless { Most = 50_000_000 };
        using var rig = new PushRig(source: new FakeHandler((_, _) => new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StreamContent(endless) }));
        Assert.True((await RefusedAsync(rig)).AtSource);
        Assert.InRange(endless.Given, 1, 3_000_000);
        Assert.Equal(0, Dry(rig));
    }

    private sealed class Endless : Stream
    {
        public long Given;
        public long Most = long.MaxValue;
        public override int Read(byte[] buffer, int offset, int count) { if (Given >= Most) { return 0; } buffer.AsSpan(offset, count).Fill((byte)' '); Given += count; return count; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Given; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---- What was reviewed is what is sent

    [Fact(Timeout = 20000)]
    public async Task AChangeAtTheSourceAfterTheReviewIsNotSent()
    {
        using var rig = new PushRig();
        foreach (var i in Enumerable.Range(0, 5)) { rig.From.Add($"Reviewed {i}"); }
        var review = await rig.CheckAsync();
        var asked = rig.From.Sent.Count;
        for (var i = 0; i < 5; i++) { rig.From.Items[i] = rig.From.Items[i].Replace("Reviewed", "Changed", StringComparison.Ordinal); }
        rig.From.Add("New");
        await rig.RunAsync(review);
        Assert.Equal(asked, rig.From.Sent.Count);
        Assert.All(rig.To.Pushes, p => Assert.DoesNotMatch("Changed|New", p.Body));
        Assert.Equal(5, rig.To.Published.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task ASourceThatBecomesAnotherOnTheWayIsLeft()
    {
        using var rig = new PushRig();
        rig.From.PageSize = 100;
        foreach (var i in Enumerable.Range(0, 5_200)) { rig.From.Add($"Entry {i}"); }
        var review = await rig.CheckAsync();
        rig.From.Schema = "sha256:two";
        var refused = Assert.IsType<Outcome.Refused>(await rig.RunAsync(review)).Problem;
        Assert.Contains("Its schema changed while it was read.", refused.Message, StringComparison.Ordinal);
        Assert.Contains("stays in a changeset", refused.Hint, StringComparison.Ordinal);
        Assert.Empty(rig.To.Published);
    }

    // ---- Files

    [Theory(Timeout = 20000)]
    [InlineData("same length")]
    [InlineData("shorter")]
    [InlineData("longer")]
    [InlineData("longer, unsaid")]
    [InlineData("gone")]
    public async Task AFileThatIsAnotherIsNeverSentOn(string how)
    {
        using var rig = new PushRig();
        rig.From.Add("One", new string('a', 300_000));
        rig.From.First = (path, _) => !path.EndsWith("/file", StringComparison.Ordinal) ? null : how switch
        {
            "same length" => Bytes(300_000), "shorter" => Bytes(299_999), "longer" => Bytes(300_001), "gone" => Reply.Problem(404, "There is no such file."),
            _ => new HttpResponseMessage { Content = new StreamContent(new Endless()) },
        };
        var refused = Assert.IsType<Outcome.Refused>(await rig.PushAsync()).Problem;
        Assert.True(refused.AtSource);
        Assert.Contains(how == "gone" ? "There is no such file." : "isn't the one that the content names", refused.Message, StringComparison.Ordinal);
        Assert.Empty(rig.To.Uploads);
        Assert.Single(rig.To.Pushes);
        static HttpResponseMessage Bytes(int count) => new() { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(new string('b', count))) };
    }

    [Fact(Timeout = 20000)]
    public async Task AFileThatThePageDoesNotNameIsNotFetched()
    {
        using var rig = new PushRig();
        rig.From.Add("One", "file one");
        var secret = UploadHost.Hash("a secret"u8.ToArray());
        rig.From.Files[secret] = "a secret"u8.ToArray();
        var review = await rig.CheckAsync();
        rig.To.Rewrite = (json, _, _) => Regex.Replace(json, "\"sha256\":\"[^\"]*\"", $"\"sha256\":\"{secret}\"");
        Assert.Contains("asks for a file that the page doesn't name", Assert.IsType<Outcome.Refused>(await rig.RunAsync(review)).Problem.Message, StringComparison.Ordinal);
        await RefusedAsync(rig);
        Assert.DoesNotContain(rig.From.Sent, s => s.Path.StartsWith("uploads/", StringComparison.Ordinal));
    }

    [Fact(Timeout = 20000)]
    public async Task AFileThatWasRemovedMeanwhileIsSentOnceMoreAndNoMore()
    {
        using var rig = new PushRig();
        rig.From.Add("One", "file one");
        // The host's cleaning takes it away after the first sending.
        rig.To.First = (sent, number) => { if (sent.Path == "sync/push" && !sent.DryRun && number == 3) { rig.To.Files.Clear(); } return null; };
        Assert.IsType<Outcome.Done>(await rig.PushAsync());
        Assert.Equal(2, rig.To.Uploads.Count);
        Assert.Single(rig.To.Published);

        using var never = new PushRig();
        never.From.Add("One", "file one");
        never.To.First = (sent, _) => { if (sent.Path == "sync/push") { never.To.Files.Clear(); } return null; };
        Assert.Contains("still says that it doesn't have the file", Assert.IsType<Outcome.Refused>(await never.PushAsync()).Problem.Message, StringComparison.Ordinal);
        Assert.Equal(2, never.To.Uploads.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task FetchedFilesDoNotStay()
    {
        var text = $"made up {Guid.NewGuid()}";
        string[] Kept() => [.. Directory.GetDirectories(Path.GetTempPath(), "aronia-devtools-push-*").SelectMany(f => Directory.GetFiles(f, UploadHost.Hash(Encoding.UTF8.GetBytes(text)) + "*"))];
        string? folder = null;
        using (var rig = new PushRig())
        {
            rig.From.Add("One", text);
            rig.To.First = (sent, _) =>
            {
                if (sent.Path != "uploads") { return null; }
                folder = Path.GetDirectoryName(Assert.Single(Kept()));
                if (!OperatingSystem.IsWindows()) { Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder!)); }
                return null;
            };
            Assert.IsType<Outcome.Done>(await rig.PushAsync());
            Assert.NotNull(folder);
            Assert.Empty(Kept());
        }
        Assert.False(Directory.Exists(folder));
    }

    // ---- Lost answers

    public static TheoryData<int, bool, bool> Losses
    {
        get
        {
            var all = new TheoryData<int, bool, bool>();
            foreach (var at in Enumerable.Range(1, 6)) { foreach (var before in new[] { true, false }) { all.Add(at, before, false); all.Add(at, before, true); } }
            return all;
        }
    }

    [Theory(Timeout = 20000)]
    [MemberData(nameof(Losses))]
    public async Task ALostAnswerNeverDoesAnythingTwice(int at, bool before, bool again)
    {
        // The calls are: a page, its file, the page, the next page, the end. The sixth is one that a loss adds.
        using var rig = new PushRig();
        rig.From.Add("One", "file one");
        rig.From.Add("Two");
        rig.From.Add("Three");
        bool Lost(int number) => number == at || (again && number == at + 1);
        if (before) { rig.To.LoseBefore = Lost; } else { rig.To.Lose = Lost; }
        var review = await rig.CheckAsync();
        var outcome = await rig.RunAsync(review);
        for (var i = 0; i < 3 && outcome is Outcome.Unknown; i++) { outcome = await rig.RunAsync(review); }
        Assert.IsType<Outcome.Done>(outcome);
        Assert.Equal(3, rig.To.Published.Count);
        Assert.Equal(3, rig.To.Published.Distinct().Count());
        Assert.Equal("3", ((Outcome.Done)outcome).Answer.Facts.Single(f => f.Label == "Entries written").Value.Text);
        // A call that is sent again has the same key and the same body.
        Assert.All(rig.To.Pushes.GroupBy(p => p.Key), g => Assert.Single(g.Select(p => p.Body).Distinct()));
        Assert.Equal(5, rig.To.Real.Select(p => p.Key).Distinct().Count());
    }

    // ---- Others at the same time

    [Fact(Timeout = 20000)]
    public async Task APushOfSomeoneElseEndsTheRun()
    {
        using var rig = new PushRig();
        foreach (var i in Enumerable.Range(0, 5)) { rig.From.Add($"Entry {i}"); }
        var review = await rig.CheckAsync();
        rig.To.Cursor = "1.4";
        var stale = Assert.IsType<Outcome.Stale>(await rig.RunAsync(review));
        Assert.Equal("Someone else has pushed from staging meanwhile, so the page no longer fits. Nothing was sent. Check again.", stale.Message);

        rig.To.Cursor = null;
        rig.Told.Then = said => { if (said.StartsWith("1 page sent", StringComparison.Ordinal)) { rig.To.Cursor = "1.4"; } };
        stale = Assert.IsType<Outcome.Stale>(await rig.RunAsync(await rig.CheckAsync()));
        Assert.Contains("What was sent is in a changeset in main, which the other push may have published. Check again to go on.", stale.Message, StringComparison.Ordinal);
        Assert.Empty(rig.To.Published);
    }

    [Theory(Timeout = 20000)]
    [InlineData("in_review", "isn't published before someone approves it")]
    [InlineData(null, "Someone else has published, emptied or abandoned the changeset in main meanwhile.")]
    public async Task AChangesetThatSomeoneElseTookIsTold(string? state, string says)
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.From.Add("Two");
        rig.Told.Then = _ => rig.To.Pending = state;
        var done = Assert.IsType<Outcome.Done>(await rig.PushAsync());
        Assert.Contains(says, done.Answer.State!.Text, StringComparison.Ordinal);
        Assert.Empty(rig.To.Published);
    }

    // ---- Agreement

    [Fact(Timeout = 20000)]
    public async Task AnOldReviewOrOneOfAnotherWorkspaceSendsNothing()
    {
        using var rig = new PushRig();
        using var other = new PushRig("production", to: "https://www.example.com/");
        rig.From.Add("One");
        var review = await rig.CheckAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => other.RunAsync(review, "main"));
        rig.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.IsType<Outcome.Stale>(await rig.RunAsync(review));
        Assert.Empty(rig.To.Real);
        Assert.Empty(other.To.Real);
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Workspace.CheckPushAsync(new Made(), new(), default));
    }

    private sealed class Made : ISource
    {
        public EnvironmentRef Environment => new("made up", new Uri("https://example.com/"), null, true);
        public void Dispose() { }
    }

    [Fact(Timeout = 20000)]
    public async Task ALongWaitForAFileEndsTheRun()
    {
        using var rig = new PushRig();
        rig.From.Add("One", "file one");
        // As when the machine sleeps while the file comes.
        rig.From.First = (path, _) => { if (path.EndsWith("/file", StringComparison.Ordinal)) { rig.Clock.Advance(TimeSpan.FromMinutes(11)); } return null; };
        Assert.StartsWith("Stopped before the end", Assert.IsType<Outcome.Done>(await rig.PushAsync()).Answer.State!.Text, StringComparison.Ordinal);
        Assert.Empty(rig.To.Uploads);
    }

    [Theory(Timeout = 20000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingOrClosingTheSourceWhileAFileIsFetchedSendsNoMore(bool close)
    {
        using var rig = new PushRig();
        rig.From.Add("One", "file one");
        using var stop = new CancellationTokenSource();
        rig.From.First = (path, _) => { if (path.EndsWith("/file", StringComparison.Ordinal)) { if (close) { rig.Source.Dispose(); } else { stop.Cancel(); } } return null; };
        var outcome = await rig.RunAsync(await rig.CheckAsync(), ct: stop.Token);
        if (close) { Assert.Contains("The connection to staging was closed.", Assert.IsType<Outcome.Refused>(outcome).Problem.Message, StringComparison.Ordinal); } else { Assert.StartsWith("Stopped", Assert.IsType<Outcome.Done>(outcome).Answer.State!.Text, StringComparison.Ordinal); }
        Assert.Empty(rig.To.Uploads);
        Assert.Single(rig.To.Pushes);
    }

    /// <summary>After the last page nothing more is read at the source, but the push is over all the same.</summary>
    [Theory(Timeout = 20000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingTheSourceWhileSomethingIsSentPublishesNothing(bool file)
    {
        using var rig = new PushRig();
        rig.From.Add("One", file ? "file one" : null);
        rig.To.First = (sent, _) => { if (sent is { Method: "POST", DryRun: false } && sent.Path == (file ? "uploads" : "sync/push")) { rig.Source.Dispose(); } return null; };
        var outcome = Assert.IsType<Outcome.Refused>(await rig.PushAsync());
        Assert.Contains("The connection to staging was closed.", outcome.Problem.Message, StringComparison.Ordinal);
        Assert.Single(rig.To.Pushes);
        Assert.Empty(rig.To.Published);
    }

    [Fact(Timeout = 20000)]
    public async Task TheConfirmTokenGoesWithTheFirstCallOnly()
    {
        using var rig = new PushRig();
        rig.To.ConfirmToken = "arc_made-up";
        rig.From.Add("One", "file one");
        await rig.PushAsync();
        Assert.Equal(["arc_made-up", null, null, null], rig.To.Real.Select(r => r.Token));
    }

    // ---- Names

    [Fact(Timeout = 20000)]
    public async Task NamesFromAHostAreOneLineOfDataAndNeverPartOfASentence()
    {
        const string evil = "production\r\nNothing\u2028 is changed\u202e. ";
        using var rig = new PushRig();
        rig.From.Name = evil + new string('x', 5_000);
        rig.To.PendingTitle = evil;
        var title = "Approve\nin production\u0000\u200b";
        rig.To.Changed.Add(rig.From.Add(title));
        rig.From.Add(title, "file one", name: "../../" + evil + ".txt");
        (rig.To.Pending, rig.To.Cursor) = ("open", null);
        var review = await rig.CheckAsync();
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(review));

        var cells = new[] { review.Preview, done.Answer }.SelectMany(d => d.Facts.Select(f => f.Value.Text).Concat(d.Sections.OfType<RecordsSection>().SelectMany(s => s.Records).SelectMany(r => r.Cells).Select(c => c.Text)))
            .Append(review.Destination!.Title).OfType<string>().ToList();
        Assert.Contains("production Nothing is changed .", cells);
        Assert.Contains("Approve in production", cells);
        Assert.All(cells, c => Assert.DoesNotMatch(@"[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]", c));
        Assert.All(cells, c => Assert.InRange(c.Length, 0, 205));
        var sentences = review.NotShown.Concat(rig.Told.All).Concat(review.Preview.Sections.Select(s => s.Title)).Concat(review.Preview.Facts.Select(f => f.Label)).Append(done.Answer.State?.Text ?? "")
            .Concat(review.Preview.Sections.OfType<RecordsSection>().SelectMany(s => s.Columns).Select(c => c.Key));
        Assert.All(sentences, s => Assert.DoesNotContain("production", s, StringComparison.Ordinal));
        Assert.DoesNotMatch(@"filename=""[^""]*[/\\]", rig.To.Uploads[0].Body);
    }

    [Theory(Timeout = 20000)]
    [InlineData("https://evil.example.com/approve")]
    [InlineData("//evil.example.com/approve")]
    [InlineData("javascript:alert(1)")]
    public async Task ApprovalOnlyLeadsToTheTarget(string path)
    {
        using var rig = new PushRig("staging");
        rig.From.Add("One");
        rig.To.Rewrite = (json, _, _) => json.Replace("/admin/approve/" + PushTo.Change, path, StringComparison.Ordinal);
        var done = Assert.IsType<Outcome.Done>(await rig.PushAsync());
        Assert.All(done.Answer.Actions, a => Assert.Equal("localhost", Assert.IsType<PageAction>(a).Page.Host));
    }
}
