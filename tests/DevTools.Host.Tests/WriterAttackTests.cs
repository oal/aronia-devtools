#pragma warning disable xUnit1051
using System.Globalization;
using System.Net;
using System.Text.Json;
using Aronia.Cli;
using Aronia.Cli.Host;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>Ways to make the Writer write without a review that holds, do a thing twice, or say that nothing happened when it did.</summary>
public class WriterAttackTests
{
    private const string Token = "arc_made-up_token";
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Uri Base = new("http://localhost:5000/");

    private sealed record Sent(string? Bearer, string? Key, string? Token);

    /// <summary>
    /// A host that keeps idempotency keys for each person and compares confirm tokens as Aronia does: the key first, then the token, then the work.
    /// </summary>
    private sealed class Rig : IDisposable
    {
        public readonly FakeClock Clock = new(Start);
        public TimeSpan Elapsed;
        public readonly List<Sent> Reals = [];
        /// <summary>Who did the work, once for each time it was done.</summary>
        public readonly List<string> Done = [];
        public readonly HashSet<string> Revoked = [];
        public string? ConfirmToken { get; init; }
        /// <summary>Answers a sending instead of the host, by its number from 1. The host has not seen it.</summary>
        public Func<int, HttpResponseMessage?> Before = _ => null;
        /// <summary>Replaces the host's answer, by the sending's number. The host has done its part.</summary>
        public Func<int, HttpResponseMessage?> After = _ => null;
        public readonly HostSession Session;
        public readonly Writer Writer;
        private readonly HashSet<(string, string)> _keys = [];

        public Rig(string token = "ada", Func<string, CancellationToken, Task<string?>>? renew = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            var handler = FakeHandler.ForAsync((request, _) => Task.FromResult(Answer(request)));
            Session = new HostSession(Base, token, false, handler, renew, delay ?? ((_, _) => Task.CompletedTask), null, Clock.Read, null, () => Elapsed);
            var operation = new HostOperation(new Operation("things.do", "", Effect.Write, []), "POST", "things/do");
            Writer = new Writer(new EnvironmentRef("main", Base, null, true), "development", Session, (_, _) => Task.FromResult(operation));
        }

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
            var bearer = request.Headers.Authorization!.Parameter!;
            if (Header("Aronia-Dry-Run") is not null)
            {
                return ConfirmToken is null
                    ? Reply.Json("{}", 200, ("Aronia-Dry-Run", "true"))
                    : Reply.Json("{}", 200, ("Aronia-Dry-Run", "true"), ("Aronia-Confirm-Token", ConfirmToken),
                        ("Aronia-Confirm-Token-Expires", Start.AddMinutes(10).ToString("O", CultureInfo.InvariantCulture)));
            }
            var sent = new Sent(bearer, Header("Idempotency-Key"), Header("Aronia-Confirm-Token"));
            Reals.Add(sent);
            var number = Reals.Count;
            return Before(number) ?? (Work(sent) is var answer && After(number) is { } other ? other : answer);
        }

        private HttpResponseMessage Work(Sent sent)
        {
            if (Revoked.Contains(sent.Bearer!))
            {
                return Problem(401, "unauthenticated", "invalidToken");
            }
            var person = sent.Bearer!.Split('-')[0];
            if (_keys.Contains((person, sent.Key!)))
            {
                return Reply.Json("{}", 200, ("Aronia-Idempotent-Replay", "true"));
            }
            if (sent.Token != ConfirmToken)
            {
                return Problem(400, "usage", "badConfirmToken");
            }
            _keys.Add((person, sent.Key!));
            Done.Add(person);
            return Reply.Json("{}");
        }

        public Task<Review> CheckAsync() => Writer.CheckAsync(new OperationCall("things.do", "{}"), default);
        public Task<Outcome> RunAsync(Review review) => Writer.RunAsync(review, null, default);
        public void Dispose() => Session.Dispose();
    }

    private static HttpResponseMessage Problem(int status, string code, string reason, params (string, string)[] headers) =>
        Reply.Json($$"""{"type":"urn:aronia:problem:{{code}}","status":{{status}},"code":"{{code}}","reason":"{{reason}}","detail":"No."}""", status, headers);

    private static HttpResponseMessage Broken() => throw new HttpRequestException("reset");

    // ---- Another person's token

    private static string Stored(string token, string? actor, string expires = "2099-01-01T00:00:00Z") =>
        $$$"""{"version":1,"hosts":{"{{{Base}}}":{"user":{"token":"{{{token}}}","actor":{{{Sample.Json(actor)}}},"expiresAt":"{{{expires}}}","savedAt":"2026-01-01T00:00:00Z","refreshToken":"r-{{{token}}}","issuer":"{{{Base}}}","clientId":"c","resource":"{{{Base}}}","tokenEndpoint":"{{{Base}}}token"} } },"targets":{} }""";

    [Theory(Timeout = 20000)]
    [InlineData("ada", "ada-2", "ada", true)]
    [InlineData("ada", "bob", "bob", false)]
    // An old file without a name: another token may be anybody's.
    [InlineData(null, "bob", null, false)]
    [InlineData("ada", "bob", null, false)]
    public async Task ARenewedTokenIsTheSamePersons(string? actor, string token, string? now, bool renewed)
    {
        using var temp = new TempDirectory();
        var file = Path.Combine(temp.Path, "credentials.json");
        await File.WriteAllTextAsync(file, Stored("ada", actor));
        var source = new TokenSource(TestCli.Make(temp.Path, temp.Path), Base, false, "main");
        Assert.Equal("ada", await source.AcquireAsync(default));
        // The CLI signs in meanwhile.
        await File.WriteAllTextAsync(file, Stored(token, now));
        Assert.Equal(renewed ? token : null, await source.RefreshAsync("ada", default));
    }

    [Fact(Timeout = 20000)]
    public async Task AnotherPersonsRefreshTokenIsNotSpent()
    {
        using var temp = new TempDirectory();
        var file = Path.Combine(temp.Path, "credentials.json");
        await File.WriteAllTextAsync(file, Stored("ada", "ada"));
        var asked = 0;
        var context = TestCli.Make(temp.Path, temp.Path, handler: () => new FakeHandler((_, _) =>
        {
            asked++;
            return Reply.Json("""{"access_token":"bob-2","refresh_token":"r","expires_in":3600}""");
        }));
        var source = new TokenSource(context, Base, false, "main");
        await source.AcquireAsync(default);
        await File.WriteAllTextAsync(file, Stored("bob", "bob", "2020-01-01T00:00:00Z"));
        Assert.Null(await source.RefreshAsync("ada", default));
        Assert.Equal(0, asked);
    }

    [Theory(Timeout = 20000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReviewIsNeverRunAsAnotherPerson(bool lost)
    {
        using var temp = new TempDirectory();
        var file = Path.Combine(temp.Path, "credentials.json");
        await File.WriteAllTextAsync(file, Stored("ada", "ada"));
        var source = new TokenSource(TestCli.Make(temp.Path, temp.Path), Base, false, "main");
        using var rig = new Rig(await source.AcquireAsync(default), source.RefreshAsync);
        var review = await rig.CheckAsync();
        if (lost)
        {
            rig.After = _ => Broken();
            Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
            rig.After = _ => null;
        }
        await File.WriteAllTextAsync(file, Stored("bob", "bob"));
        rig.Revoked.Add("ada");
        var outcome = await rig.RunAsync(review);
        Assert.IsType(lost ? typeof(Outcome.Unknown) : typeof(Outcome.Refused), outcome);
        Assert.Equal(lost ? ["ada"] : [], rig.Done);
        Assert.DoesNotContain(rig.Reals, r => r.Bearer == "bob");
    }

    // ---- Said not to be done although it may be

    [Fact(Timeout = 20000)]
    public async Task ATokenThatRanOutWhileTheFirstSendingStillRunsSaysNothing()
    {
        // The host looks for a result, finds none yet, and refuses the token. The first sending is carried out a moment later.
        using var rig = new Rig { ConfirmToken = Token, Before = number => number == 1 ? Broken() : number == 2 ? Problem(400, "usage", "badConfirmToken") : null };
        var review = await rig.CheckAsync();
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        // It can still be asked for.
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
    }

    [Theory(Timeout = 20000)]
    [InlineData(typeof(TaskCanceledException))]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(JsonException))]
    public async Task ARenewalThatFailsInAnyWayIsStillAnOutcome(Type failure)
    {
        // The sign-in's own request has a time limit, which throws the same as a cancellation.
        using var rig = new Rig(renew: (_, _) => throw (Exception)Activator.CreateInstance(failure)!)
        {
            Before = number => number == 1 ? Broken() : Problem(401, "unauthenticated", "invalidToken"),
        };
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(await rig.CheckAsync()));
    }

    [Fact(Timeout = 20000)]
    public async Task AWaitThatIsTooLongForATimerIsStillAnOutcome()
    {
        using var rig = new Rig(delay: Task.Delay)
        {
            Before = number => number == 1 ? Broken() : Problem(429, "rate_limited", "tooManyRequests", ("Retry-After", "2147483647")),
        };
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(await rig.CheckAsync()));
    }

    [Theory(Timeout = 20000)]
    [InlineData("""{"createdAt":"0001-01-01T00:00:01Z","at":"9999-12-31T23:59:59Z","n":1e999,"total":1e40,"items":[1,null,[],{"a":1e999}],"changes":[null,[],{"path":"x","before":null}]}""")]
    [InlineData("""{"changes":[{"path":"\ud800","after":1}],"warnings":["\udfff"],"\ud800":1}""")]
    [InlineData("""{"changes":{},"items":7,"warnings":null,"next":{},"run":[]}""")]
    [InlineData("null")]
    [InlineData("[[[]]]")]
    [InlineData("7")]
    public async Task AnyJsonOfACallThatWasCarriedOutIsDone(string json)
    {
        foreach (var status in new[] { 200, 202 })
        {
            using var rig = new Rig { After = _ => Reply.Json(json, status, ("Location", "/")) };
            Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync()));
        }
    }

    // ---- An old review

    [Theory(Timeout = 20000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOldReviewIsOnlyAskedAboutAndNeverDoneForTheFirstTime(bool arrived)
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Before = _ => arrived ? null : Broken();
        rig.After = _ => Broken();
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        (rig.Before, rig.After) = (_ => null, _ => null);
        rig.Clock.Advance(TimeSpan.FromHours(22));
        var outcome = await rig.RunAsync(review);
        if (arrived)
        {
            Assert.True(Assert.IsType<Outcome.Done>(outcome).Repeated);
        }
        else
        {
            Assert.IsType<Outcome.Unknown>(outcome);
        }
        Assert.Equal(arrived ? 1 : 0, rig.Done.Count);
        Assert.Single(rig.Reals.Select(r => r.Key).Distinct());
    }

    [Fact(Timeout = 20000)]
    public async Task AReviewThatGetsOldWhileItWaitsAfterALostAnswerIsOnlyAskedAbout()
    {
        Rig? made = null;
        using var rig = made = new Rig(delay: (wait, _) =>
        {
            made!.Clock.Advance(wait);
            return Task.CompletedTask;
        });
        rig.Before = number => number switch { 1 => Broken(), 2 => Problem(429, "rate_limited", "tooManyRequests", ("Retry-After", "900")), _ => null };
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(await rig.CheckAsync()));
        Assert.Empty(rig.Done);
    }

    [Fact(Timeout = 20000)]
    public async Task AClockSetBackDoesNotKeepAReviewFresh()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Clock.Advance(TimeSpan.FromHours(-3));
        rig.Elapsed = TimeSpan.FromMinutes(11);
        Assert.IsType<Outcome.Stale>(await rig.RunAsync(review));
        Assert.Empty(rig.Reals);
    }

    [Fact(Timeout = 20000)]
    public async Task AClockSetBackDoesNotKeepAForgottenKey()
    {
        using var rig = new Rig { After = _ => Broken() };
        var review = await rig.CheckAsync();
        await rig.RunAsync(review);
        rig.Clock.Advance(TimeSpan.FromHours(20));
        rig.Elapsed = TimeSpan.FromHours(25);
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        Assert.Equal(2, rig.Reals.Count);
    }

    // ---- Attacks that failed

    [Theory(Timeout = 20000)]
    [InlineData(307)]
    [InlineData(308)]
    [InlineData(302)]
    public async Task ARedirectIsNotFollowedWithTheTokenOrTheBody(int status)
    {
        using var elsewhere = Listen(out var there);
        var reached = 0;
        _ = Serve(elsewhere, context =>
        {
            Interlocked.Increment(ref reached);
            context.Response.Close();
        });
        using var host = Listen(out var here);
        _ = Serve(host, context =>
        {
            if (context.Request.Headers["Aronia-Dry-Run"] is not null)
            {
                context.Response.Headers["Aronia-Dry-Run"] = "true";
                context.Response.Close("{}"u8.ToArray(), false);
                return;
            }
            context.Response.StatusCode = status;
            context.Response.Headers["Location"] = there + "api/authoring/v1/things/do";
            context.Response.Close();
        });
        using var session = new HostSession(here, "ada");
        var effect = Effect.Write;
        var writer = new Writer(new EnvironmentRef("main", here, null, true), "development", session,
            (_, _) => Task.FromResult(new HostOperation(new Operation("things.do", "", effect, []), "POST", "things/do")));
        var call = new OperationCall("things.do", "{}");
        Assert.IsType<Outcome.Unknown>(await writer.RunAsync(await writer.CheckAsync(call, default), null, default));
        effect = Effect.Read;
        await Assert.ThrowsAsync<DevToolsException>(() => writer.ReadAsync(call, default));
        Assert.Equal(0, reached);
    }

    [Theory(Timeout = 20000)]
    [InlineData("%2e%2e")]
    [InlineData("a/../../b")]
    [InlineData("a?dryRun=false#x")]
    [InlineData("a\\..\\b")]
    [InlineData("a\r\nX: y")]
    [InlineData("%2F..")]
    public async Task AValueInThePathStaysOneSegment(string value)
    {
        string? path = null;
        using var session = new HostSession(Base, "ada", handler: new FakeHandler((request, _) =>
        {
            path = request.RequestUri!.PathAndQuery;
            return Reply.Json("{}", 200, ("Aronia-Dry-Run", "true"));
        }));
        var writer = new Writer(new EnvironmentRef("main", Base, null, true), "development", session,
            (_, _) => Task.FromResult(new HostOperation(new Operation("things.do", "", Effect.Write, []), "POST", "things/{id}/do")));
        await writer.CheckAsync(new OperationCall("things.do", $$"""{"id":"{{JsonEncodedText.Encode(value)}}"}"""), default);
        Assert.Equal($"/api/authoring/v1/things/{Uri.EscapeDataString(value)}/do?dryRun=true", path);
    }

    [Fact(Timeout = 20000)]
    public async Task ACatalogThatChangesAfterTheCheckChangesNothing()
    {
        var operation = new HostOperation(new Operation("things.do", "", Effect.Write, []), "POST", "things/do");
        var paths = new List<string>();
        using var session = new HostSession(Base, "ada", handler: new FakeHandler((request, _) =>
        {
            paths.Add(request.Method + request.RequestUri!.AbsolutePath);
            return Reply.Json("{}", 200, ("Aronia-Dry-Run", "true"));
        }));
        var writer = new Writer(new EnvironmentRef("main", Base, null, true), "development", session, (_, _) => Task.FromResult(operation));
        var review = await writer.CheckAsync(new OperationCall("things.do", "{}"), default);
        operation = new HostOperation(new Operation("things.do", "", Effect.Read, []), "DELETE", "everything");
        await writer.RunAsync(review, null, default);
        Assert.Single(paths.Distinct());
    }

    private static HttpListener Listen(out Uri address)
    {
        while (true)
        {
            var listener = new HttpListener();
            address = new Uri($"http://localhost:{Random.Shared.Next(20000, 60000)}/");
            listener.Prefixes.Add(address.AbsoluteUri);
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException)
            {
                // The port is taken.
                listener.Close();
            }
        }
    }

    private static async Task Serve(HttpListener listener, Action<HttpListenerContext> answer)
    {
        try
        {
            while (true)
            {
                answer(await listener.GetContextAsync());
            }
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
        {
            // The test has ended.
        }
    }
}
