#pragma warning disable xUnit1051
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>Fetching files after one review: where each page starts, which key it has, and what is said of the files that didn't come. What every operation in steps
/// has in common is in <see cref="PullTests"/>.</summary>
public class FetchFilesTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class Rig : IDisposable
    {
        private readonly List<(string Body, string? Key, string? Token)> _reals = [];
        public readonly FakeClock Clock = new(Start);
        public readonly List<string> Said = [];
        public Action? Told;
        public string Dry = Page("b", 5, true, Files("wouldFetch", "a", "b"));
        public Func<int, HttpResponseMessage> Real = _ => Reply.Json(Page(null, 0, false));
        private readonly HostSession _session;
        private readonly Writer _writer;

        public Rig(string kind = "development")
        {
            var handler = FakeHandler.ForAsync(async (request, ct) =>
            {
                string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
                var body = await request.Content!.ReadAsStringAsync(ct);
                if (Header("Aronia-Dry-Run") is not null)
                {
                    return Reply.Json(Dry, 200, ("Aronia-Dry-Run", "true"));
                }
                _reals.Add((body, Header("Idempotency-Key"), Header("Aronia-Confirm-Token")));
                return Real(_reals.Count);
            });
            _session = new HostSession(new Uri("http://localhost:5000/"), "old", false, handler, (_, _) => Task.FromResult<string?>(null), (_, _) => Task.CompletedTask, null, Clock.Read);
            var operation = new HostOperation(new Operation("sync.fetchFiles", "", Effect.Write, []), "POST", "sync/files");
            _writer = new Writer(new EnvironmentRef("main", _session.BaseUrl, null, true), kind, _session, (_, _) => Task.FromResult(operation));
        }

        public IReadOnlyList<(string Body, string? Key, string? Token)> Reals => _reals;
        public void Answers(params Func<HttpResponseMessage>[] answers) => Real = number => answers[Math.Min(number, answers.Length) - 1]();
        public Task<Review> CheckAsync(string json = "{}") => _writer.CheckAsync(new OperationCall("sync.fetchFiles", json), default);
        public async Task<Outcome> RunAsync(Review? review = null, CancellationToken ct = default) =>
            await _writer.RunAsync(review ?? await CheckAsync(), null, ct, new Heard(this));
        public void Dispose() => _session.Dispose();

        private sealed class Heard(Rig rig) : IProgress<string>
        {
            public void Report(string value) { rig.Said.Add(value); rig.Told?.Invoke(); }
        }
    }

    private static string Files(string outcome, params string[] hashes) =>
        string.Join(",", hashes.Select(h => $$"""{"sha256":"{{h}}","source":"old","name":"{{h}}.jpg","size":100,"outcome":"{{outcome}}","reason":{{(outcome == "failed" ? "\"missing\"" : "null")}}}"""));

    private static string Page(string? next, long left, bool more, string files = "") =>
        $$"""{"files":[{{files}}],"left":{{left}},"next":{{(next is null ? "null" : $"\"{next}\"")}},"more":{{(more ? "true" : "false")}},"dryRun":false}""";

    private static Func<HttpResponseMessage> Paged(string? next, long left, bool more, string files = "") => () => Reply.Json(Page(next, left, more, files));
    private static HttpResponseMessage Broken() => throw new HttpRequestException("reset");
    private static JsonElement Json(Outcome.Done done) { using var doc = JsonDocument.Parse(done.Answer.Json); return doc.RootElement.Clone(); }
    private static int Number(Outcome.Done done, string name) => Json(done).GetProperty(name).GetInt32();

    [Fact(Timeout = 20000)]
    public async Task OneReviewFetchesEveryPageEachFromWhereTheLastOneEnded()
    {
        using var rig = new Rig();
        rig.Answers(Paged("b", 3, true, Files("fetched", "a", "b")), Paged("d", 1, true, Files("fetched", "c") + "," + Files("present", "d")), Paged("e", 0, false, Files("removed", "e")));
        var review = await rig.CheckAsync("""{"source":"old","limit":2}""");
        Assert.Null(review.NothingToDo);
        Assert.Equal(Consent.Enter, review.Consent);
        Assert.StartsWith("Only the first page is listed. 5 files are still at a source", review.NotShown[0], StringComparison.Ordinal);
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(review));

        Assert.Equal(["""{"source":"old","limit":2}""", """{"source":"old","limit":2,"after":"b"}""", """{"source":"old","limit":2,"after":"d"}"""], rig.Reals.Select(r => r.Body));
        Assert.Equal(3, rig.Reals.Select(r => r.Key).Distinct().Count());
        Assert.Null(done.Answer.State);
        Assert.Equal((3, 3, 300, 1, 1, 0, 0), (Number(done, "pages"), Number(done, "fetched"), Number(done, "fetchedBytes"), Number(done, "present"), Number(done, "removed"), Number(done, "failedCount"), Number(done, "left")));
        Assert.Equal(["Page 1: 2 files fetched, 0 failed, 3 left", "Page 2: 3 files fetched, 0 failed, 1 left", "Page 3: 3 files fetched, 0 failed, 0 left"], rig.Said);
        Assert.Same(done, await rig.RunAsync(review));
        Assert.Equal(3, rig.Reals.Count);
    }

    [Theory(Timeout = 20000)]
    [InlineData("After")]
    [InlineData("\\u0061fter")]
    public async Task ADifferentSpellingOfAfterIsReplaced(string name)
    {
        // The host reads names without regard to case, and could go by the old place for ever.
        using var rig = new Rig();
        rig.Answers(Paged("c", 1, true), Paged("d", 0, false));
        await rig.RunAsync(await rig.CheckAsync($$"""{"{{name}}":"a"}"""));
        Assert.Equal("""{"after":"c"}""", rig.Reals[1].Body);
    }

    [Theory(Timeout = 20000)]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"b\"")]
    [InlineData("\"a\"")]
    [InlineData("7")]
    [InlineData("\"\\ud800\"")]
    public async Task APlaceThatDoesNotGoForwardEndsIt(string next)
    {
        using var rig = new Rig();
        rig.Answers(Paged("b", 9, true, Files("fetched", "a", "b")), () => Reply.Json($$"""{"files":[],"left":8,"next":{{next}},"more":true}"""), Paged("z", 0, false));
        var problem = Assert.IsType<Outcome.Refused>(await rig.RunAsync()).Problem;
        Assert.StartsWith("2 steps were done. The host has more", problem.Message, StringComparison.Ordinal);
        Assert.Contains("stays here", problem.Hint, StringComparison.Ordinal);
        Assert.Equal(2, rig.Reals.Count);
    }

    [Theory(Timeout = 20000)]
    [InlineData("after")]
    [InlineData("After")]
    public async Task ThePlaceThatThePersonGaveCountsToo(string name)
    {
        // The next page would have files that the person left out.
        using var rig = new Rig();
        rig.Answers(Paged("b", 9, true, Files("fetched", "n")), Paged("z", 0, false));
        Assert.IsType<Outcome.Refused>(await rig.RunAsync(await rig.CheckAsync($$"""{"{{name}}":"m"}""")));
        Assert.Single(rig.Reals);
    }

    [Fact(Timeout = 20000)]
    public async Task FilesThatFailedAreListedAndItIsNotToldAsFinished()
    {
        using var rig = new Rig();
        // A word that this version doesn't know doesn't say that the file is here.
        rig.Answers(Paged("b", 9, true, Files("failed", "a", "b")), Paged("d", 8, false, Files("fetched", "c") + "," + Files("postponed", "d")));
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync());
        Assert.StartsWith("3 files couldn't be fetched. 8 files in all are still at a source.", done.Answer.State?.Text, StringComparison.Ordinal);
        var section = Assert.IsType<RecordsSection>(Assert.Single(done.Answer.Sections));
        Assert.Equal(("failed", 3, 3), (section.Key, section.Records.Count, section.Total!.Value));
    }

    [Fact(Timeout = 20000)]
    public async Task TheFirstThousandThatFailedAreKeptAndAllAreCounted()
    {
        using var rig = new Rig();
        string Many(string first) => Files("failed", [.. Enumerable.Range(0, 600).Select(i => $"{first}{i:000}")]);
        rig.Answers(Paged("a599", 1200, true, Many("a")), Paged("b599", 1200, false, Many("b")));
        var section = Assert.IsType<RecordsSection>(Assert.Single(Assert.IsType<Outcome.Done>(await rig.RunAsync()).Answer.Sections));
        Assert.Equal((1000, 1200, "Only the first 1,000 of 1,200 files are kept here."), (section.Records.Count, section.Total!.Value, section.Note));
    }

    [Fact(Timeout = 20000)]
    public async Task FilesOfAnotherSourceAreNotForgotten()
    {
        using var rig = new Rig();
        rig.Answers(Paged("b", 4, false, Files("fetched", "a", "b")));
        Assert.StartsWith("4 files are still at a source.", Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync("""{"source":"old"}"""))).Answer.State?.Text, StringComparison.Ordinal);
    }

    [Theory(Timeout = 20000)]
    [InlineData(0, "No file is still at a source.")]
    [InlineData(1, "1 file is still at a source, but none that this input asks for.")]
    public async Task WithNothingToFetchNothingIsSent(long left, string said)
    {
        using var rig = new Rig { Dry = Page(null, left, false) };
        var review = await rig.CheckAsync();
        Assert.Equal(said, review.NothingToDo);
        Assert.Empty(review.NotShown);
        Assert.IsType<Outcome.Refused>(await rig.RunAsync(review));
        Assert.Empty(rig.Reals);
    }

    [Theory(Timeout = 20000)]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"files":7,"left":"many","more":"true"}""")]
    [InlineData("""{"files":[1,null,{"outcome":"\ud800","size":-4}],"left":-1,"more":false}""")]
    public async Task AnAnswerThatIsNotAPageEndsIt(string body)
    {
        using var rig = new Rig { Dry = body };
        Assert.Null((await rig.CheckAsync()).NothingToDo);
        rig.Answers(() => Reply.Json(body));
        Assert.IsType<Outcome.Done>(await rig.RunAsync());
        Assert.Single(rig.Reals);
    }

    [Fact(Timeout = 20000)]
    public async Task ALostPageIsAskedForWithItsOwnKeyAndPlace()
    {
        using var rig = new Rig();
        rig.Answers(Paged("b", 3, true), Broken, Broken, Paged("d", 1, true), Paged("e", 0, false));
        var review = await rig.CheckAsync();
        Assert.StartsWith("1 step was done.", Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review)).Message, StringComparison.Ordinal);
        Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.Equal(["{}", """{"after":"b"}""", """{"after":"b"}""", """{"after":"b"}""", """{"after":"d"}"""], rig.Reals.Select(r => r.Body));
        Assert.Single(rig.Reals.Skip(1).Take(3).Select(r => r.Key).Distinct());
        Assert.Equal(3, rig.Reals.Select(r => r.Key).Distinct().Count());
    }

    [Fact(Timeout = 20000)]
    public async Task AStopBetweenPagesSaysWhatIsLeft()
    {
        using var rig = new Rig();
        using var stop = new CancellationTokenSource();
        rig.Answers(Paged("b", 7, true, Files("fetched", "a", "b")));
        rig.Told = stop.Cancel;
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(ct: stop.Token));
        Assert.Equal("Stopped before the end. 7 files are still at a source. Fetch files again to go on.", done.Answer.State?.Text);
        Assert.Single(rig.Reals);
    }

    [Fact(Timeout = 20000)]
    public async Task AHostThatIsRestoredMeanwhileRefusesTheNextPage()
    {
        using var rig = new Rig();
        rig.Answers(Paged("b", 7, true), () => Reply.Json("""{"type":"urn:aronia:problem:unavailable","status":503,"code":"unavailable","reason":"restoredDatabase","detail":"This database was restored."}""", 503));
        var problem = Assert.IsType<Outcome.Refused>(await rig.RunAsync()).Problem;
        Assert.Equal("1 step was done. This database was restored.", problem.Message);
        Assert.Equal(2, rig.Reals.Count);
    }
}
