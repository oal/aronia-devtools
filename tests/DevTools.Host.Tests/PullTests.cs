#pragma warning disable xUnit1051
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>The whole pull after one review: which steps are sent, with which key, and what is said when one of them doesn't come through.</summary>
public class PullTests
{
    private const string Changeset = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
    private const string Token = "arc_made-up_token";
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed record Sent(string Url, string? Body, string? Key, string? Token);

    private sealed class Rig : IDisposable
    {
        private readonly List<Sent> _reals = [];
        public readonly FakeClock Clock = new(Start);
        public readonly Said Said = new();
        /// <summary>Answers a sending by its number from 1.</summary>
        public Func<int, CancellationToken, Task<HttpResponseMessage>> Real = (_, _) => Task.FromResult(Published());
        /// <summary>What the dry run answers.</summary>
        public string Dry = Page(1);
        public readonly HostSession Session;
        public readonly Writer Writer;
        private readonly string _name;

        public Rig(string name = "sync.pull", string kind = "development", string url = "http://localhost:5000/", string? token = null)
        {
            _name = name;
            var handler = FakeHandler.ForAsync(async (request, ct) =>
            {
                string? Header(string header) => request.Headers.TryGetValues(header, out var values) ? string.Join(",", values) : null;
                var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
                if (Header("Aronia-Dry-Run") is not null)
                {
                    return token is null ? Reply.Json(Dry, 200, ("Aronia-Dry-Run", "true"))
                        : Reply.Json(Dry, 200, ("Aronia-Dry-Run", "true"), ("Aronia-Confirm-Token", token), ("Aronia-Confirm-Token-Expires", Start.AddMinutes(5).ToString("O")));
                }
                int number;
                lock (_reals)
                {
                    _reals.Add(new Sent(request.RequestUri!.PathAndQuery, body, Header("Idempotency-Key"), Header("Aronia-Confirm-Token")));
                    number = _reals.Count;
                }
                return await Real(number, ct);
            });
            Session = new HostSession(new Uri(url), "old", false, handler, (_, _) => Task.FromResult<string?>(null), (_, _) => Task.CompletedTask, null, Clock.Read);
            var operation = new HostOperation(new Operation(name, "", Effect.Write, []), "POST", "sync/pull");
            Writer = new Writer(new EnvironmentRef("main", Session.BaseUrl, null, true), kind, Session, (_, _) => Task.FromResult(operation));
        }

        public IReadOnlyList<Sent> Reals { get { lock (_reals) { return [.. _reals]; } } }
        public void Answers(params Func<HttpResponseMessage>[] answers) => Real = (number, _) => Task.FromResult(answers[Math.Min(number, answers.Length) - 1]());
        public Task<Review> CheckAsync(string json = """{"source":"staging"}""") => Writer.CheckAsync(new OperationCall(_name, json), default);
        public Task<Outcome> RunAsync(Review review, string? typed = null, CancellationToken ct = default) => Writer.RunAsync(review, typed, ct, Said);
        public void Dispose() => Session.Dispose();
    }

    private sealed class Said : IProgress<string>
    {
        public readonly List<string> All = [];
        public Action<int>? Then;
        public void Report(string value) { All.Add(value); Then?.Invoke(All.Count); }
    }

    private static string Conflicts(int count) => string.Join(",", Enumerable.Range(0, count).Select(i => $$"""{"entry":"e{{i}}","type":"article","reason":"changedHere","detail":"The heading"}"""));

    private static string Page(int number, int conflicts = 0) =>
        $$"""{"source":"staging","step":"pulled","changeset":"{{Changeset}}","applied":[{"outcome":"created"},{"outcome":"updated"},{"outcome":"unchanged"}],"conflicts":[{{Conflicts(conflicts)}}],"more":true,"cursor":"1.{{number}}"}""";

    private static string Last(string step, string more = "false", string path = "null") =>
        $$"""{"source":"staging","step":"{{step}}","changeset":"{{Changeset}}","applied":[],"conflicts":[],"more":{{more}},"cursor":"1.9","approvalPath":{{path}}}""";

    private static Func<HttpResponseMessage> Pulled(int number, int conflicts = 0) => () => Reply.Json(Page(number, conflicts));
    private static HttpResponseMessage Published() => Reply.Json(Last("published"));
    private static HttpResponseMessage Broken() => throw new HttpRequestException("reset");
    private static HttpResponseMessage Problem(int status, string code, string reason) =>
        Reply.Json($$"""{"type":"urn:aronia:problem:{{code}}","status":{{status}},"code":"{{code}}","reason":"{{reason}}","detail":"No.","errors":[{"pointer":"/source","message":"wrong"}]}""", status);

    private static JsonElement Json(Outcome.Done done) { using var doc = JsonDocument.Parse(done.Answer.Json); return doc.RootElement.Clone(); }

    [Fact(Timeout = 20000)]
    public async Task OneReviewPullsEveryPageAndPublishes()
    {
        using var rig = new Rig(token: Token);
        rig.Answers(Pulled(1), Pulled(2, 2), Pulled(3), Published);
        var review = await rig.CheckAsync("""{"source":"staging","theirs":false,"n":1.50,"reset":true}""");
        Assert.Contains("Only the first page was tried. The pull goes on to the end and then publishes what it wrote, together with what an earlier pull left in the same changeset, or asks for approval where that is needed.", review.NotShown);
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(review));

        Assert.Equal(4, rig.Reals.Count);
        Assert.Equal(4, rig.Reals.Select(r => r.Key).Distinct().Count());
        Assert.All(rig.Reals, r => Assert.True(Guid.TryParse(r.Key, out _)));
        Assert.Equal("""{"source":"staging","theirs":false,"n":1.50,"reset":true}""", rig.Reals[0].Body);
        Assert.All(rig.Reals.Skip(1), r => Assert.Equal("""{"source":"staging","theirs":false,"n":1.50}""", r.Body));
        Assert.Equal([Token, null, null, null], rig.Reals.Select(r => r.Token));

        Assert.False(done.Repeated);
        Assert.Null(done.Answer.State);
        var json = Json(done);
        Assert.Equal(("published", Changeset, 6, 2, 2), (json.GetProperty("step").GetString(), json.GetProperty("changeset").GetString(), json.GetProperty("written").GetInt32(),
            json.GetProperty("conflictCount").GetInt32(), json.GetProperty("conflicts").GetArrayLength()));
        Assert.Equal(["Step 1: 2 changes written, 0 conflicts", "Step 2: 4 changes written, 2 conflicts", "Step 3: 6 changes written, 2 conflicts", "Step 4: 6 changes written, 2 conflicts"], rig.Said.All);

        Assert.Same(done, await rig.RunAsync(review));
        Assert.Equal(4, rig.Reals.Count);
    }

    [Theory(Timeout = 20000)]
    [InlineData("Reset")]
    [InlineData("RESET")]
    [InlineData("\\u0072eset")]
    public async Task NoSpellingOfResetIsSentTwice(string name)
    {
        // The host reads names without regard to case, and one that started over at every step would never end.
        using var rig = new Rig();
        rig.Answers(Pulled(1), Published);
        await rig.RunAsync(await rig.CheckAsync($$"""{"source":"staging","{{name}}":true}"""));
        Assert.Equal("""{"source":"staging"}""", rig.Reals[1].Body);
    }

    [Theory(Timeout = 20000)]
    [InlineData("awaitingApproval")]
    [InlineData("upToDate")]
    [InlineData("abandoned")]
    public async Task ItEndsAtAStepThatIsTheLastWhateverMoreSays(string step)
    {
        using var rig = new Rig();
        rig.Answers(Pulled(1), () => Reply.Json(Last(step, "true")));
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync()));
        Assert.Equal(2, rig.Reals.Count);
        Assert.Equal(step, Json(done).GetProperty("step").GetString());
    }

    [Theory(Timeout = 20000)]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("7")]
    [InlineData("""{"more":"true","applied":7,"conflicts":{},"step":3}""")]
    [InlineData("""{"more":false,"step":"\ud800","applied":[1,null],"conflicts":["\ud800"]}""")]
    public async Task AnAnswerThatIsNotAStepEndsThePull(string body)
    {
        using var rig = new Rig();
        rig.Answers(() => Reply.Json(body));
        Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync()));
        Assert.Single(rig.Reals);
    }

    [Theory(Timeout = 20000)]
    [InlineData("changesets.create")]
    [InlineData("sync.push")]
    [InlineData("Sync.Pull")]
    [InlineData("sync.pull ")]
    [InlineData(" sync.pull")]
    public async Task NoOtherOperationGoesOn(string name)
    {
        using var rig = new Rig(name);
        rig.Answers(Pulled(1), Pulled(2), Published);
        var review = await rig.CheckAsync();
        Assert.Empty(review.NotShown);
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.Single(rig.Reals);
        Assert.Empty(rig.Said.All);
        Assert.True(Json(done).GetProperty("more").GetBoolean());
    }

    [Fact(Timeout = 20000)]
    public async Task AnAbandonedPullIsNotToldAsDone()
    {
        using var rig = new Rig();
        rig.Answers(Pulled(1), () => Reply.Json(Last("abandoned")));
        var state = Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync())).Answer.State;
        Assert.Contains("nothing of it was published", state?.Text, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task AReviewThatStartsWithThePublishSaysSo()
    {
        // An earlier pull read everything and was stopped before the end. This one reads no page: it publishes what that one left.
        using var rig = new Rig { Dry = Last("published") };
        var said = Assert.Single((await rig.CheckAsync()).NotShown);
        Assert.StartsWith("This publishes the changeset that an earlier pull left here", said, StringComparison.Ordinal);
    }

    // ---- Refused, at the first, a middle and the last step

    [Theory(Timeout = 20000)]
    [InlineData(1, "No.")]
    [InlineData(2, "1 step was done. No.")]
    [InlineData(4, "3 steps were done. No.")]
    public async Task ARefusalSaysHowManyStepsWereDone(int at, string message)
    {
        using var rig = new Rig();
        rig.Real = (number, _) => Task.FromResult(number == at ? Problem(403, "refused", "missingPermission") : Pulled(number)());
        var review = await rig.CheckAsync();
        var refused = Assert.IsType<Outcome.Refused>(await rig.RunAsync(review)).Problem;
        Assert.Equal((message, Failure.Refused, "/source"), (refused.Message, refused.Failure, Assert.Single(refused.Errors).Pointer));
        await rig.RunAsync(review);
        Assert.Equal(at, rig.Reals.Count);
    }

    [Theory(Timeout = 20000)]
    [InlineData(1, "No.")]
    [InlineData(2, "The content is in a changeset here. Check again to publish it.")]
    [InlineData(4, "The content is in a changeset here. Check again to publish it.")]
    public async Task AStepThatNeedsConfirmationIsStale(int at, string message)
    {
        using var rig = new Rig();
        rig.Real = (number, _) => Task.FromResult(number == at ? Problem(428, "needs_confirmation", "confirmTokenRequired") : Pulled(number)());
        Assert.Equal(message, Assert.IsType<Outcome.Stale>(await rig.RunAsync(await rig.CheckAsync())).Message);
        Assert.Equal(at, rig.Reals.Count);
    }

    // ---- No answer

    [Theory(Timeout = 20000)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task ALostAnswerIsAskedForWithItsOwnKeyAndThenThePullGoesOn(int at)
    {
        using var rig = new Rig();
        var lost = true;
        var step = 0;
        rig.Real = (_, _) => step + 1 == at && lost ? Task.FromResult(Broken()) : Task.FromResult(++step == 5 ? Published() : Pulled(step)());
        var review = await rig.CheckAsync("""{"source":"staging","reset":true}""");
        var unknown = Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        Assert.Equal(at > 1, unknown.Message.StartsWith($"{at - 1} steps were done", StringComparison.Ordinal));
        // Once, and once more after the broken connection.
        Assert.Equal(at + 1, rig.Reals.Count);
        var key = rig.Reals[^1].Key;
        lost = false;
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.Equal((key, rig.Reals[at - 1].Body), (rig.Reals[at + 1].Key, rig.Reals[at + 1].Body));
        Assert.Equal(at + 1 + 5 - at + 1, rig.Reals.Count);
        Assert.Equal(5, rig.Reals.Select(r => r.Key).Distinct().Count());
        Assert.Equal(8, Json(done).GetProperty("written").GetInt32());
        Assert.All(rig.Reals.Where(r => r.Key != rig.Reals[0].Key), r => Assert.Equal(("""{"source":"staging"}""", null), (r.Body, r.Token)));
    }

    [Theory(Timeout = 20000)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(1, false)]
    [InlineData(3, false)]
    public async Task AStepAskedForHoursLaterIsOnlyAskedAboutAndNothingFollowsIt(int at, bool arrived)
    {
        // The host does as Aronia does: the key first, then the token, then the work.
        using var rig = new Rig();
        var worked = new HashSet<string>();
        var lost = true;
        rig.Real = (_, _) =>
        {
            var sent = rig.Reals[^1];
            var again = worked.Contains(sent.Key!);
            if (lost && worked.Count == at - 1 && !arrived) { return Task.FromResult(Broken()); }
            if (!again && sent.Token is not null) { return Task.FromResult(Problem(400, "usage", "badConfirmToken")); }
            worked.Add(sent.Key!);
            return Task.FromResult(lost && worked.Count == at ? Broken() : Reply.Json(Page(worked.Count), 200, ("Aronia-Idempotent-Replay", again ? "true" : "false")));
        };
        var review = await rig.CheckAsync();
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        var (sent, done) = (rig.Reals.Count, worked.Count);
        lost = false;
        rig.Clock.Advance(TimeSpan.FromHours(2));
        var outcome = await rig.RunAsync(review);
        Assert.Equal(done, worked.Count);
        Assert.Equal(sent + 1, rig.Reals.Count);
        Assert.Equal(rig.Reals[sent - 1].Key, rig.Reals[sent].Key);
        if (arrived)
        {
            var stopped = Assert.IsType<Outcome.Done>(outcome);
            Assert.Equal("Stopped before the end. Pull again to go on.", stopped.Answer.State?.Text);
            Assert.Equal(2 * at, Json(stopped).GetProperty("written").GetInt32());
        }
        else
        {
            Assert.IsType<Outcome.Unknown>(outcome);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task AStepThatTheMachineSleptThroughIsTheLast()
    {
        using var rig = new Rig();
        rig.Real = (number, _) => { if (number == 2) { rig.Clock.Advance(TimeSpan.FromHours(8)); } return Task.FromResult(number == 4 ? Published() : Pulled(number)()); };
        Assert.NotNull(Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync())).Answer.State);
        Assert.Equal(2, rig.Reals.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task APullAgreedToAtTheLastMomentGoesOn()
    {
        using var rig = new Rig();
        rig.Real = (number, _) => { rig.Clock.Advance(TimeSpan.FromMinutes(2)); return Task.FromResult(number == 3 ? Published() : Pulled(number)()); };
        var review = await rig.CheckAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Null(Assert.IsType<Outcome.Done>(await rig.RunAsync(review)).Answer.State);
        Assert.Equal(3, rig.Reals.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task AStepWhoseKeyTheHostHasForgottenIsNotSentAgain()
    {
        using var rig = new Rig();
        rig.Real = (number, _) => Task.FromResult(number >= 2 ? Broken() : Pulled(1)());
        var review = await rig.CheckAsync();
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        var sent = rig.Reals.Count;
        rig.Clock.Advance(TimeSpan.FromHours(24));
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        Assert.Equal(sent, rig.Reals.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task ALongPullOutlivesItsReview()
    {
        using var rig = new Rig(token: Token);
        rig.Real = (number, _) => { rig.Clock.Advance(TimeSpan.FromMinutes(4)); return Task.FromResult(number == 6 ? Published() : Pulled(number)()); };
        Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync()));
        Assert.Equal([Token, null, null, null, null, null], rig.Reals.Select(r => r.Token));
        // Before the first step it counts as for any other operation.
        var old = await rig.CheckAsync();
        rig.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.IsType<Outcome.Stale>(await rig.RunAsync(old));
        Assert.Equal(6, rig.Reals.Count);
    }

    [Theory(Timeout = 20000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ItWasDoneBeforeOnlyWhenEveryStepWas(bool every)
    {
        using var rig = new Rig();
        HttpResponseMessage Again(string body) => Reply.Json(body, 200, ("Aronia-Idempotent-Replay", "true"));
        rig.Answers(() => Again(Page(1)), () => every ? Again(Page(2)) : Reply.Json(Page(2)), () => Again(Last("published")));
        Assert.Equal(every, Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync())).Repeated);
    }

    [Fact(Timeout = 20000)]
    public async Task ARefusalAfterALostAnswerDoesNotSayThatTheStepWasNotDone()
    {
        using var rig = new Rig();
        rig.Answers(Pulled(1), Broken, Broken, () => Problem(403, "refused", "missingPermission"), Published);
        var review = await rig.CheckAsync();
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review));
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.Equal(2, rig.Reals.Select(r => r.Key).Distinct().Count());
    }

    [Fact(Timeout = 20000)]
    public async Task TwoRunsAtOnceSendEachStepOnce()
    {
        using var rig = new Rig();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Real = async (number, _) => { await gate.Task; return number == 4 ? Published() : Pulled(number)(); };
        var review = await rig.CheckAsync();
        var both = new[] { rig.RunAsync(review), rig.RunAsync(review) };
        await Sample.WaitUntilAsync(() => rig.Reals.Count > 0);
        gate.SetResult();
        var outcomes = await Task.WhenAll(both);
        Assert.Same(outcomes[0], outcomes[1]);
        Assert.Equal(4, rig.Reals.Count);
    }

    // ---- Stopped

    [Fact(Timeout = 20000)]
    public async Task ACancelBetweenStepsStopsThere()
    {
        using var rig = new Rig();
        using var stop = new CancellationTokenSource();
        rig.Real = (number, _) => Task.FromResult(Pulled(number)());
        rig.Said.Then = number => { if (number == 2) { stop.Cancel(); } };
        var review = await rig.CheckAsync();
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(review, ct: stop.Token));
        Assert.Equal(new Value("Stopped before the end. Pull again to go on.", Tone: Tone.Attention), done.Answer.State);
        Assert.Equal(4, Json(done).GetProperty("written").GetInt32());
        Assert.Same(done, await rig.RunAsync(review));
        Assert.Equal(2, rig.Reals.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task ACancelAfterTheLastStepChangesNothing()
    {
        using var rig = new Rig();
        using var stop = new CancellationTokenSource();
        rig.Answers(Pulled(1), Published);
        rig.Said.Then = number => { if (number == 2) { stop.Cancel(); } };
        Assert.Null(Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync(), ct: stop.Token)).Answer.State);
    }

    [Fact(Timeout = 20000)]
    public async Task ACancelWhileAStepIsOnItsWayKeepsTheStep()
    {
        using var rig = new Rig();
        using var stop = new CancellationTokenSource();
        rig.Real = async (number, ct) =>
        {
            if (number == 2) { stop.Cancel(); await Task.Delay(Timeout.Infinite, ct); }
            return number == 1 ? Pulled(1)() : Published();
        };
        var review = await rig.CheckAsync();
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review, ct: stop.Token));
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.Equal(3, rig.Reals.Count);
        Assert.Equal(rig.Reals[1].Key, rig.Reals[2].Key);
    }

    [Fact(Timeout = 20000)]
    public async Task ProgressThatFailsStopsNothing()
    {
        using var rig = new Rig();
        rig.Answers(Pulled(1), Published);
        rig.Said.Then = _ => throw new InvalidOperationException("the window is gone");
        Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync()));
        Assert.Equal(2, rig.Reals.Count);
    }

    // ---- Without an end

    [Fact(Timeout = 20000)]
    public async Task TheSameAnswerTwiceInARowIsAFailure()
    {
        using var rig = new Rig();
        rig.Answers(Pulled(1), Pulled(2), Pulled(1), Pulled(1));
        var problem = Assert.IsType<Outcome.Refused>(await rig.RunAsync(await rig.CheckAsync())).Problem;
        Assert.StartsWith("4 steps were done. ", problem.Message, StringComparison.Ordinal);
        Assert.Equal(4, rig.Reals.Count);
    }

    [Fact(Timeout = 60000)]
    public async Task TenThousandStepsAreEnough()
    {
        using var rig = new Rig();
        rig.Real = (number, _) => Task.FromResult(Pulled(number)());
        var problem = Assert.IsType<Outcome.Refused>(await rig.RunAsync(await rig.CheckAsync())).Problem;
        Assert.StartsWith("10,000 steps were done. ", problem.Message, StringComparison.Ordinal);
        Assert.Equal(10_000, rig.Reals.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task TheFirstThousandConflictsAreKeptAndAllAreCounted()
    {
        using var rig = new Rig();
        rig.Answers(Pulled(1, 600), Pulled(2, 600), Published);
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync()));
        Assert.Equal((1200, 1000), (Json(done).GetProperty("conflictCount").GetInt32(), Json(done).GetProperty("conflicts").GetArrayLength()));
        var section = Assert.IsType<RecordsSection>(Assert.Single(done.Answer.Sections));
        Assert.Equal((1000, 1200, "Only the first 1,000 of 1,200 conflicts are kept here."), (section.Records.Count, section.Total, section.Note));
    }

    // ---- Agreeing, and the page for approval

    [Fact(Timeout = 20000)]
    public async Task ProductionAsksForTheNameOnce()
    {
        using var rig = new Rig(kind: "production");
        rig.Answers(Pulled(1), Pulled(2), Published);
        var review = await rig.CheckAsync();
        Assert.Equal(Consent.Name, review.Consent);
        Assert.IsType<Outcome.Refused>(await rig.RunAsync(review, "Main"));
        Assert.Empty(rig.Reals);
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review, "main"));
        Assert.Equal(3, rig.Reals.Count);
    }

    [Theory(Timeout = 20000)]
    [InlineData("\"/admin/changesets/7\"", "http://localhost:5000/cms/admin/changesets/7")]
    [InlineData("\"https://elsewhere.example.com/admin/changesets/7\"", null)]
    [InlineData("\"//elsewhere.example.com/x\"", "http://localhost:5000/cms/elsewhere.example.com/x")]
    [InlineData("\"\\\\\\\\elsewhere.example.com/x\"", null)]
    [InlineData("\"javascript:alert(1)\"", null)]
    [InlineData("\"file:///etc/hosts\"", null)]
    [InlineData("\"../../elsewhere\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("7", null)]
    [InlineData("null", null)]
    public async Task TheApprovalPageIsOnlyOfferedOnTheHost(string path, string? page)
    {
        using var rig = new Rig(url: "http://localhost:5000/cms/");
        rig.Answers(Pulled(1), () => Reply.Json(Last("awaitingApproval", path: path)));
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync()));
        Assert.Equal(page, done.Answer.Actions.OfType<PageAction>().SingleOrDefault()?.Page.AbsoluteUri);
        Assert.Equal(page is not null, done.Answer.Json.Contains("approvalUrl", StringComparison.Ordinal));
        Assert.Equal(Tone.Attention, done.Answer.State!.Tone);
    }
}
