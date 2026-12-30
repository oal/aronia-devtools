#pragma warning disable xUnit1051
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class WriterTests
{
    private const string Changeset = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
    private const string Token = "arc_made-up_token";
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed record Sent(string Method, string Url, string? Body, string? Bearer, string? DryRun, string? Key, string? Token);

    /// <summary>A Writer with a made-up host: <see cref="Dry"/> answers the dry runs, and <see cref="Real"/> all else, with the number of the sending from 1.</summary>
    private sealed class Rig : IDisposable
    {
        public readonly List<Sent> All = [];
        public readonly FakeClock Clock = new(Start);
        public readonly List<TimeSpan> Waits = [];
        public Func<HttpResponseMessage> Dry = () => DryRun(Token);
        public Func<int, CancellationToken, Task<HttpResponseMessage>> Real = (_, _) => Task.FromResult(Reply.Json("{}"));
        public Func<TimeSpan, CancellationToken, Task>? Wait;
        public Func<string, CancellationToken, Task<string?>> Renew = (_, _) => Task.FromResult<string?>("new");
        public readonly HostSession Session;
        public readonly Writer Writer;
        public readonly HostOperation Operation;

        public Rig(Effect effect = Effect.Write, string path = "things/{id}/do", string method = "POST", Layer layer = Layer.None, string kind = "development",
            string url = "http://localhost:5000/", string name = "things.do", bool needsAdmin = false, string? blocked = null, TimeSpan? writeTimeout = null)
        {
            var handler = FakeHandler.ForAsync(async (request, ct) =>
            {
                string? Header(string header) => request.Headers.TryGetValues(header, out var values) ? string.Join(",", values) : null;
                var sent = new Sent(request.Method.Method, request.RequestUri!.PathAndQuery, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct),
                    request.Headers.Authorization?.Parameter, Header("Aronia-Dry-Run"), Header("Idempotency-Key"), Header("Aronia-Confirm-Token"));
                int number;
                lock (All)
                {
                    All.Add(sent);
                    number = Reals.Count;
                }
                return sent.DryRun is not null ? Dry() : await Real(number, ct);
            });
            Session = new HostSession(new Uri(url), "old", false, handler, (t, ct) => Renew(t, ct), (wait, ct) =>
            {
                Waits.Add(wait);
                return Wait?.Invoke(wait, ct) ?? Task.CompletedTask;
            }, null, Clock.Read, writeTimeout);
            Operation = new HostOperation(new Operation(name, "", effect, []) { Layer = layer, NeedsAdmin = needsAdmin, Blocked = blocked }, method, path);
            Writer = NewWriter("main", kind);
        }

        public IReadOnlyList<Sent> Reals
        {
            get
            {
                // The host answers on other threads while a test looks.
                lock (All)
                {
                    return [.. All.Where(s => s.DryRun is null)];
                }
            }
        }

        public Writer NewWriter(string name, string kind) =>
            new(new EnvironmentRef(name, Session.BaseUrl, null, true), kind, Session, (_, _) => Task.FromResult(Operation));

        public void Answers(params Func<HttpResponseMessage>[] answers) => Real = (number, _) => Task.FromResult(answers[Math.Min(number, answers.Length) - 1]());

        public Task<Review> CheckAsync(string json = """{"id":"a","n":1}""") => Writer.CheckAsync(new OperationCall(Operation.Operation.Name, json), default);

        public Task<RecordDetail> ReadAsync(string json = """{"id":"a"}""") => Writer.ReadAsync(new OperationCall(Operation.Operation.Name, json), default);

        public Task<Outcome> RunAsync(Review review, string? typed = null, CancellationToken ct = default) => Writer.RunAsync(review, typed, ct);

        public void Dispose() => Session.Dispose();
    }

    private static HttpResponseMessage DryRun(string? token = null, string json = "{}", DateTimeOffset? expires = null) => token is null
        ? Reply.Json(json, 200, ("Aronia-Dry-Run", "true"))
        : Reply.Json(json, 200, ("Aronia-Dry-Run", "true"), ("Aronia-Confirm-Token", token), ("Aronia-Confirm-Token-Expires", (expires ?? Start.AddMinutes(5)).ToString("O")));

    private static HttpResponseMessage Problem(int status, string code, string reason, string detail = "No.", string? hint = null, params (string, string)[] headers) =>
        Reply.Json($$"""{"type":"urn:aronia:problem:{{code}}","title":"T","status":{{status}},"code":"{{code}}","reason":"{{reason}}","detail":{{Sample.Json(detail)}},"hint":{{Sample.Json(hint)}},"errors":[{"pointer":"/n","code":"x","message":"wrong"}]}""", status, headers);

    private static Func<HttpResponseMessage> Broken => () => throw new HttpRequestException("reset");

    // ---- Reads

    [Theory(Timeout = 20000)]
    [InlineData(Effect.Write, null)]
    [InlineData(Effect.Publish, null)]
    [InlineData(Effect.Destructive, null)]
    [InlineData(Effect.External, null)]
    [InlineData(Effect.Unknown, null)]
    [InlineData(Effect.Read, "It takes a file.")]
    public async Task ReadSendsNothingUnlessItMayRead(Effect effect, string? blocked)
    {
        using var rig = new Rig(effect, blocked: blocked);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => rig.ReadAsync());
        Assert.Empty(rig.All);
        if (blocked is not null)
        {
            Assert.Equal(blocked, error.Message);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task ReadPutsTheInputInTheQueryOrTheBody()
    {
        using var get = new Rig(Effect.Read, "things/{id}", "GET");
        await get.ReadAsync("""{"id":"/news/å b","n":1.50,"on":true,"no":null,"many":["x","y"],"where":{"a":"b&c"}}""");
        Assert.Equal("/api/authoring/v1/things/%2Fnews%2F%C3%A5%20b?n=1.50&on=true&many=x&many=y&where=%7B%22a%22%3A%22b%26c%22%7D", get.All[0].Url);
        Assert.Null(get.All[0].Body);

        using var post = new Rig(Effect.Read, "things/check");
        await post.ReadAsync("""{ "plan": 1.0 }""");
        var sent = Assert.Single(post.All);
        Assert.Equal(("POST", """{ "plan": 1.0 }"""), (sent.Method, sent.Body));
        Assert.Null(sent.Key);
    }

    [Fact(Timeout = 20000)]
    public async Task MissingScopeNeedsAdminOnlyWhenTheOperationSaysSo()
    {
        foreach (var admin in new[] { true, false })
        {
            using var rig = new Rig(Effect.Read, method: "GET", needsAdmin: admin);
            rig.Answers(() => Problem(403, "refused", "missingScope"));
            Assert.Equal(admin, (await Assert.ThrowsAsync<DevToolsException>(() => rig.ReadAsync())).NeedsAdmin);
            using var write = new Rig(needsAdmin: admin) { Dry = () => Problem(403, "refused", "missingScope") };
            Assert.Equal(admin, (await Assert.ThrowsAsync<DevToolsException>(() => write.CheckAsync())).NeedsAdmin);
        }
    }

    // ---- What an input may do to the address

    [Theory(Timeout = 20000)]
    [InlineData("""{"id":".."}""", "/id")]
    [InlineData("""{"id":"."}""", "/id")]
    [InlineData("""{"id":""}""", "/id")]
    [InlineData("""{"id":null}""", "/id")]
    [InlineData("""{"id":["a"]}""", "/id")]
    [InlineData("""{"n":1}""", "/id")]
    [InlineData("""{"id":"a","id":"b"}""", "")]
    [InlineData("""{"id":"\ud800"}""", "/id")]
    [InlineData("[]", "")]
    [InlineData("{", "")]
    public async Task AnInputThatCannotBeSentAsWrittenSendsNothing(string json, string pointer)
    {
        using var rig = new Rig();
        var error = await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync(json));
        Assert.Equal(pointer, Assert.Single(error.Errors).Pointer);
        Assert.Empty(rig.All);
    }

    [Theory(Timeout = 20000)]
    [InlineData("""{"id":"a","dryRun":false}""")]
    [InlineData("""{"id":"a","confirmToken":"x"}""")]
    [InlineData("""{"id":"a","many":["x,y"]}""")]
    public async Task AQueryCannotCarryWhatTheHostReadsAsSomethingElse(string json)
    {
        using var rig = new Rig(method: "DELETE", path: "things/{id}");
        await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync(json));
        Assert.Empty(rig.All);
    }

    [Theory(Timeout = 20000)]
    [InlineData("https://elsewhere.example.com/x")]
    [InlineData("//elsewhere.example.com/x")]
    [InlineData("../query/{id}")]
    [InlineData("things/{id}?dryRun=false")]
    [InlineData("things/a{id}")]
    public async Task APathThatIsNotBelowTheApiSendsNothing(string path)
    {
        using var rig = new Rig(path: path);
        await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync());
        Assert.Empty(rig.All);
    }

    [Fact(Timeout = 20000)]
    public async Task AHostBelowAPathKeepsItsPath()
    {
        using var rig = new Rig(url: "http://localhost:5000/cms");
        await rig.CheckAsync();
        Assert.Equal("/cms/api/authoring/v1/things/a/do?dryRun=true", rig.All[0].Url);
    }

    // ---- The check

    [Theory(Timeout = 20000)]
    [InlineData(Effect.Read, "POST", null)]
    [InlineData(Effect.Unknown, "POST", null)]
    [InlineData(Effect.Write, "GET", null)]
    [InlineData(Effect.Write, "POST", "It needs admin rights.")]
    public async Task CheckRefusesBeforeSending(Effect effect, string method, string? blocked)
    {
        using var rig = new Rig(effect, method: method, blocked: blocked, needsAdmin: blocked is not null);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync());
        Assert.Equal(blocked is not null, error.NeedsAdmin);
        Assert.Empty(rig.All);
    }

    [Fact(Timeout = 20000)]
    public async Task TheRealCallIsTheCheckedOneWithTheKeyAndTheToken()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync("""{"id":"a/b","n":12345678901234567890.10,"t":"é"}""");
        Assert.Equal(Start.AddMinutes(5), review.Until);
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.False(done.Repeated);
        Assert.Null(done.Run);
        var (dry, real) = (rig.All[0], rig.All[1]);
        Assert.Equal(("POST", "/api/authoring/v1/things/a%2Fb/do?dryRun=true", "true"), (dry.Method, dry.Url, dry.DryRun));
        Assert.Null(dry.Key);
        Assert.Equal(("POST", "/api/authoring/v1/things/a%2Fb/do"), (real.Method, real.Url));
        Assert.Equal("""{"n":12345678901234567890.10,"t":"é"}""", dry.Body);
        Assert.Equal(dry.Body, real.Body);
        Assert.Equal(Token, real.Token);
        Assert.True(Guid.TryParse(real.Key, out _));
    }

    [Fact(Timeout = 20000)]
    public async Task WithoutATokenAReviewHoldsTenMinutes()
    {
        using var rig = new Rig { Dry = () => DryRun() };
        var review = await rig.CheckAsync();
        Assert.Equal(Start.AddMinutes(10), review.Until);
        await rig.RunAsync(review);
        Assert.Null(rig.Reals[0].Token);
    }

    [Theory(Timeout = 20000)]
    [InlineData("{}")]
    [InlineData("<html>")]
    public async Task AnAnswerThatDoesNotSayItWasADryRunMayHaveRun(string body)
    {
        using var rig = new Rig { Dry = () => Reply.Json(body) };
        Assert.True((await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync())).MayHaveRun);
    }

    [Fact(Timeout = 20000)]
    public async Task ABrokenDryRunAndARefusedOneAreOrdinaryFailures()
    {
        using var rig = new Rig { Dry = Broken };
        var broken = await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync());
        Assert.Equal((Failure.Unreachable, false), (broken.Failure, broken.MayHaveRun));
        rig.Dry = () => Problem(422, "validation", "fieldInvalid");
        var refused = await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync());
        Assert.Equal((Failure.Refused, new InputError("/n", "wrong")), (refused.Failure, Assert.Single(refused.Errors)));
        Assert.Empty(rig.Reals);
    }

    [Theory(Timeout = 20000)]
    [InlineData("{}")]
    [InlineData("""{"changeset":null}""")]
    [InlineData("""{"changeset":"not-an-id"}""")]
    [InlineData("""{"target":"changeset"}""")]
    public async Task ANamedLayerMustBeNamed(string json)
    {
        using var rig = new Rig(path: "things", layer: Layer.Named);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync(json));
        Assert.Equal("/changeset", Assert.Single(error.Errors).Pointer);
        Assert.Empty(rig.All);
    }

    [Fact(Timeout = 20000)]
    public async Task TheReviewSaysWhereItWrites()
    {
        using var named = new Rig(path: "things", layer: Layer.Named);
        Assert.Null((await named.CheckAsync("""{"target":"shared"}""")).Destination!.Changeset);
        named.Answers(() => Reply.Json("""{"title":"Autumn"}"""), () => Problem(404, "not_found", "changeset"));
        var input = $$"""{"changeset":"{{Changeset}}"}""";
        Assert.Equal(new Destination(Guid.Parse(Changeset), "Autumn"), (await named.CheckAsync(input)).Destination);
        Assert.Equal(new Destination(Guid.Parse(Changeset), Changeset), (await named.CheckAsync(input)).Destination);
        Assert.All(named.Reals, r => Assert.Equal("GET", r.Method));

        using var unless = new Rig(path: "things", layer: Layer.SharedUnlessNamed);
        Assert.Null((await unless.CheckAsync("{}")).Destination!.Changeset);
        await Assert.ThrowsAsync<DevToolsException>(() => unless.CheckAsync("""{"changeset":"x"}"""));
        using var none = new Rig(path: "things");
        Assert.Null((await none.CheckAsync("{}")).Destination);
    }

    [Theory(Timeout = 20000)]
    [InlineData("development", "http://localhost:5000/", Consent.Enter)]
    [InlineData("development", "https://example.com/", Consent.Click)]
    [InlineData("production", "http://localhost:5000/", Consent.Name)]
    [InlineData("something", "http://localhost:5000/", Consent.Name)]
    public async Task ConsentGoesByTheKindAndTheAddress(string kind, string url, Consent consent)
    {
        using var rig = new Rig(kind: kind, url: url);
        Assert.Equal(consent, (await rig.CheckAsync()).Consent);
    }

    [Fact(Timeout = 20000)]
    public async Task TheReviewSaysWhatADryRunCannotShow()
    {
        using var job = new Rig(name: "jobs.run");
        Assert.Single((await job.CheckAsync()).NotShown);
        using var plan = new Rig { Dry = () => DryRun(null, """{"warnings":[{"code":"notDryRun","message":"Too large"}]}""") };
        Assert.Single((await plan.CheckAsync()).NotShown);
        using var secret = new Rig { Dry = () => DryRun(null, """{"token":{"id":"t1"},"secret":"arp_never"}""") };
        var review = await secret.CheckAsync();
        Assert.Contains("never works", Assert.Single(review.NotShown), StringComparison.Ordinal);
        Assert.DoesNotContain("arp_never", new Outcome.Done(review.Preview).ToString(), StringComparison.Ordinal);
        using var other = new Rig();
        Assert.Empty((await other.CheckAsync()).NotShown);
    }

    // ---- Before the real call

    [Fact(Timeout = 20000)]
    public async Task AReviewOfAnotherWorkspaceSendsNothing()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => rig.NewWriter("main", "development").RunAsync(review, null, default));
        Assert.Empty(rig.Reals);
    }

    [Fact(Timeout = 20000)]
    public async Task OnlyTheExactNameAgreesAndAWrongOneCanBeCorrected()
    {
        using var rig = new Rig(kind: "production");
        var review = await rig.CheckAsync();
        foreach (var typed in new[] { null, "", "Main", " main", "main " })
        {
            Assert.IsType<Outcome.Refused>(await rig.RunAsync(review, typed));
        }
        Assert.Empty(rig.Reals);
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review, "main"));
    }

    [Fact(Timeout = 20000)]
    public async Task AnOldReviewIsStaleAndSendsNothing()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.IsType<Outcome.Stale>(await rig.RunAsync(review));
        Assert.Empty(rig.Reals);
    }

    [Fact(Timeout = 20000)]
    public async Task TwoRunsAtOnceAndOneAfterwardsSendOnce()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Real = (_, _) => gate.Task;
        var both = new[] { rig.RunAsync(review), rig.RunAsync(review) };
        await Sample.WaitUntilAsync(() => rig.Reals.Count > 0);
        gate.SetResult(Reply.Json("{}"));
        var outcomes = await Task.WhenAll(both);
        Assert.IsType<Outcome.Done>(outcomes[0]);
        Assert.Same(outcomes[0], outcomes[1]);
        Assert.Same(outcomes[0], await rig.RunAsync(review));
        Assert.Single(rig.Reals);
    }

    [Fact(Timeout = 20000)]
    public async Task ARefusedReviewIsNotSentAgain()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Answers(() => Problem(403, "refused", "missingPermission"), () => Reply.Json("{}"));
        Assert.IsType<Outcome.Refused>(await rig.RunAsync(review));
        Assert.IsType<Outcome.Refused>(await rig.RunAsync(review));
        Assert.Single(rig.Reals);
    }

    // ---- What the answer means

    [Theory(Timeout = 20000)]
    // The statuses Aronia gives them: 409, 400 and 428.
    [InlineData(409, "conflict", "approvalStale", typeof(Outcome.Stale))]
    [InlineData(400, "usage", "badConfirmToken", typeof(Outcome.Stale))]
    [InlineData(428, "needs_confirmation", "confirmTokenRequired", typeof(Outcome.Stale))]
    [InlineData(409, "conflict", "concurrentChange", typeof(Outcome.Unknown))]
    [InlineData(409, "conflict", "revisionMismatch", typeof(Outcome.Refused))]
    [InlineData(400, "usage", "badInput", typeof(Outcome.Refused))]
    [InlineData(403, "refused", "missingPermission", typeof(Outcome.Refused))]
    [InlineData(404, "not_found", "entry", typeof(Outcome.Refused))]
    [InlineData(422, "validation", "fieldInvalid", typeof(Outcome.Refused))]
    [InlineData(503, "unavailable", "maintenance", typeof(Outcome.Refused))]
    [InlineData(503, "unavailable", "databaseUnavailable", typeof(Outcome.Unknown))]
    [InlineData(500, "internal", "", typeof(Outcome.Unknown))]
    public async Task AProblemOfTheHost(int status, string code, string reason, Type outcome)
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Answers(() => Problem(status, code, reason));
        Assert.IsType(outcome, await rig.RunAsync(review));
        Assert.Single(rig.Reals);
    }

    [Theory(Timeout = 20000)]
    [InlineData(400, "badInput", null, typeof(Outcome.Refused))]
    [InlineData(403, "missingPermission", null, typeof(Outcome.Refused))]
    [InlineData(404, "webhook", null, typeof(Outcome.Refused))]
    [InlineData(404, "webhook", "It may already have acted outside Aronia (it was sent).", typeof(Outcome.Unknown))]
    [InlineData(409, "approvalStale", null, typeof(Outcome.Stale))]
    [InlineData(400, "badConfirmToken", null, typeof(Outcome.Stale))]
    [InlineData(409, "revisionMismatch", null, typeof(Outcome.Unknown))]
    [InlineData(422, "fieldInvalid", null, typeof(Outcome.Unknown))]
    [InlineData(503, "restoredDatabase", null, typeof(Outcome.Unknown))]
    public async Task AFailureOfAnExternalOperation(int status, string reason, string? hint, Type outcome)
    {
        using var rig = new Rig(Effect.External);
        var review = await rig.CheckAsync();
        rig.Answers(() => Problem(status, "x", reason, hint: hint));
        Assert.IsType(outcome, await rig.RunAsync(review));
    }

    [Theory(Timeout = 20000)]
    [InlineData(502, "<html>")]
    [InlineData(503, "")]
    [InlineData(307, "")]
    [InlineData(403, "<html>")]
    [InlineData(200, "<html>")]
    public async Task AnAnswerThatIsNotAroniasSaysNothing(int status, string body)
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Answers(() => Reply.Json(body, status));
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
    }

    [Theory(Timeout = 20000)]
    [InlineData("Aronia-Repeated")]
    [InlineData("Aronia-Idempotent-Replay")]
    public async Task AReplayedAnswerIsRepeated(string header)
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Answers(() => Reply.Json("{}", 200, (header, "true")));
        Assert.True(Assert.IsType<Outcome.Done>(await rig.RunAsync(review)).Repeated);
    }

    [Theory(Timeout = 20000)]
    [InlineData(202, "{\"run\":{\"id\":\"" + Changeset + "\"}}", "", true)]
    [InlineData(202, "{}", "/api/authoring/v1/runs/" + Changeset, true)]
    [InlineData(202, "{\"id\":\"" + Changeset + "\"}", "", false)]
    [InlineData(200, "{\"run\":\"" + Changeset + "\"}", "", false)]
    public async Task AnAcceptedCallNamesItsRun(int status, string body, string location, bool has)
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Answers(() => Reply.Json(body, status, ("Location", location)));
        Assert.Equal(has ? Guid.Parse(Changeset) : null, Assert.IsType<Outcome.Done>(await rig.RunAsync(review)).Run);
    }

    [Fact]
    public async Task ARunOfAJobIsNamedThoughTheHostAnswers200()
    {
        using var rig = new Rig(name: "jobs.run");
        var review = await rig.CheckAsync();
        rig.Answers(() => Reply.Json("{\"id\":\"" + Changeset + "\",\"job\":\"oauth.registrations\",\"state\":\"queued\"}", 200));
        Assert.Equal(Guid.Parse(Changeset), Assert.IsType<Outcome.Done>(await rig.RunAsync(review)).Run);
    }

    // ---- Sending again

    [Fact(Timeout = 20000)]
    public async Task ALostAnswerIsAskedForWithTheSameKeyAndBody()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Answers(Broken, Broken, () => Reply.Json("{}", 200, ("Aronia-Idempotent-Replay", "true")));
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        Assert.Equal(2, rig.Reals.Count);
        // Past the review's time: it is still asked for, since the host looks the key up first.
        rig.Clock.Advance(TimeSpan.FromHours(1));
        Assert.True(Assert.IsType<Outcome.Done>(await rig.RunAsync(review)).Repeated);
        Assert.Equal(3, rig.Reals.Count);
        Assert.Single(rig.Reals.Distinct());
    }

    [Fact(Timeout = 20000)]
    public async Task AKeyThatTheHostHasForgottenIsNotSentAgain()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Answers(Broken);
        await rig.RunAsync(review);
        rig.Clock.Advance(TimeSpan.FromHours(23));
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        Assert.Equal(2, rig.Reals.Count);
    }

    [Theory(Timeout = 20000)]
    [InlineData(403, "refused", "missingPermission", typeof(Outcome.Unknown))]
    [InlineData(401, "unauthenticated", "invalidToken", typeof(Outcome.Unknown))]
    [InlineData(503, "unavailable", "schemaPending", typeof(Outcome.Unknown))]
    [InlineData(409, "conflict", "revisionMismatch", typeof(Outcome.Refused))]
    [InlineData(400, "usage", "badConfirmToken", typeof(Outcome.Unknown))]
    public async Task ARefusalAfterALostAnswer(int status, string code, string reason, Type outcome)
    {
        using var rig = new Rig { Renew = (_, _) => Task.FromResult<string?>(null) };
        var review = await rig.CheckAsync();
        rig.Answers(Broken, () => Problem(status, code, reason));
        Assert.IsType(outcome, await rig.RunAsync(review));
    }

    [Fact(Timeout = 20000)]
    public async Task ATimeoutIsUnknownAndNotSentAgainByItself()
    {
        using var rig = new Rig(writeTimeout: TimeSpan.FromMilliseconds(50));
        var review = await rig.CheckAsync();
        rig.Real = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Reply.Json("{}");
        };
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        Assert.Single(rig.Reals);
    }

    [Fact(Timeout = 20000)]
    public async Task AnExpiredTokenIsRenewedAndTheSameCallSentAgain()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Answers(() => Problem(401, "unauthenticated", "invalidToken"), () => Reply.Json("{}"));
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.Equal(["old", "new"], rig.Reals.Select(r => r.Bearer));
        Assert.Equal(rig.Reals[0] with { Bearer = "new" }, rig.Reals[1]);
    }

    [Fact(Timeout = 20000)]
    public async Task ARefusedSignInIsAnOutcome()
    {
        using var rig = new Rig { Renew = (_, _) => throw new DevToolsException(Failure.Unreachable, "down") };
        var review = await rig.CheckAsync();
        rig.Answers(() => Problem(401, "unauthenticated", "invalidToken"));
        Assert.Equal(Failure.NotSignedIn, Assert.IsType<Outcome.Refused>(await rig.RunAsync(review)).Problem.Failure);
    }

    [Fact(Timeout = 20000)]
    public async Task ItWaitsWhenTheHostAsksAndSendsTheSameCallAgain()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Answers(() => Problem(429, "rate_limited", "tooManyRequests", headers: ("Retry-After", "7")),
            () => Problem(503, "unavailable", "writeBusy", headers: ("Retry-After", "5")), () => Reply.Json("{}"));
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.Equal([TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(5)], rig.Waits);
        Assert.Single(rig.Reals.Distinct());
    }

    [Fact(Timeout = 20000)]
    public async Task AReviewThatBecomesTooOldWhileItWaitsIsNotSentAgain()
    {
        using var rig = new Rig();
        rig.Wait = (wait, _) =>
        {
            rig.Clock.Advance(wait);
            return Task.CompletedTask;
        };
        var review = await rig.CheckAsync();
        rig.Answers(() => Problem(429, "rate_limited", "tooManyRequests", headers: ("Retry-After", "600")), () => Reply.Json("{}"));
        Assert.IsType<Outcome.Stale>(await rig.RunAsync(review));
        Assert.Single(rig.Reals);
    }

    // ---- Cancelling

    [Fact(Timeout = 20000)]
    public async Task CancellingBeforeSendingThrowsAndLeavesTheReview()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.RunAsync(review, ct: new CancellationToken(true)));

        // Also while it waits for its turn.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Real = async (_, _) =>
        {
            await gate.Task;
            return Reply.Json("{}");
        };
        var reads = Enumerable.Range(0, HostSession.MaxConcurrency).Select(_ => rig.Session.GetJsonAsync("x", default)).ToArray();
        await Sample.WaitUntilAsync(() => rig.Reals.Count == reads.Length);
        using var cancel = new CancellationTokenSource();
        var run = rig.RunAsync(review, ct: cancel.Token);
        await Task.Delay(50);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        gate.SetResult();
        await Task.WhenAll(reads);
        Assert.All(rig.Reals, r => Assert.Null(r.Key));

        rig.Answers(() => Reply.Json("{}"));
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
    }

    [Fact(Timeout = 20000)]
    public async Task CancellingAfterSendingIsUnknownAndDoesNotStopTheCall()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = false;
        rig.Real = (_, ct) =>
        {
            ct.Register(() => stopped = true);
            return gate.Task;
        };
        using var cancel = new CancellationTokenSource();
        var run = rig.RunAsync(review, ct: cancel.Token);
        await Sample.WaitUntilAsync(() => rig.Reals.Count == 1);
        cancel.Cancel();
        Assert.IsType<Outcome.Unknown>(await run);
        Assert.False(stopped);
        gate.SetResult(Reply.Json("{}"));
        rig.Answers(() => Reply.Json("{}"));
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.Single(rig.Reals.Distinct());
    }

    [Fact(Timeout = 20000)]
    public async Task ClosingTheWorkspaceWhileItIsSentIsUnknown()
    {
        var rig = new Rig();
        var review = await rig.CheckAsync();
        rig.Real = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Reply.Json("{}");
        };
        var run = rig.RunAsync(review);
        await Sample.WaitUntilAsync(() => rig.Reals.Count == 1);
        rig.Dispose();
        Assert.IsType<Outcome.Unknown>(await run);
        Assert.Single(rig.Reals);
    }

    // ---- Secrets, and the one door

    [Fact(Timeout = 20000)]
    public async Task NeitherTheKeyNorTheTokenIsShown()
    {
        using var rig = new Rig();
        var review = await rig.CheckAsync();
        // Aronia quotes the key in this one.
        rig.Real = (_, _) => Task.FromResult(Problem(409, "conflict", "concurrentChange", $"The key '{rig.Reals[0].Key}' is taken.", $"Retry with {Token}."));
        var unknown = Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        var key = rig.Reals[0].Key!;
        var shown = review.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => $"{p.GetValue(review)}")
            .Concat(review.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance).Select(f => $"{f.GetValue(review)}"))
            .Append(review.ToString()!).Append(unknown.ToString()).ToList();
        Assert.All(shown, text =>
        {
            Assert.DoesNotContain(key, text, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
        });
        Assert.Contains("(hidden)", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyTheWriterWrites()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src"));
        var files = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => !f.Split('/').Any(part => part is "obj" or "bin") && !f.StartsWith("DevTools.Host/Cli/", StringComparison.Ordinal))
            .ToDictionary(f => f, f => File.ReadAllText(Path.Combine(root, f)));
        string[] Having(string pattern) => [.. files.Where(f => Regex.IsMatch(f.Value, pattern)).Select(f => f.Key).Order(StringComparer.Ordinal)];

        const string session = "DevTools.Host/HostSession.cs", writer = "DevTools.Host/Writing/Writer.cs";
        Assert.Equal([session, writer], Having(@"\bWriteCall\b"));
        Assert.Equal([writer], Having(@"\bWriteCall\.\w"));
        Assert.Empty(Having(@"\bnew WriteCall\b"));
        Assert.Equal([session, writer], Having(@"\bPostReadAsync\b"));
        Assert.Equal([session], Having(@"\bnew HttpClient\b"));
        // Signing in is the other thing that posts.
        Assert.Equal(["DevTools.Host/Environments.cs", "DevTools.Host/TokenSource.cs"], Having(@"\bnew HostClient\b"));
        Assert.Single(Regex.Matches(files[writer], @"WriteCall\.Agreed\("));
        Assert.Single(Regex.Matches(files[session], @"_http\.SendAsync\("));

        static string Here([CallerFilePath] string path = "") => path;
    }
}
