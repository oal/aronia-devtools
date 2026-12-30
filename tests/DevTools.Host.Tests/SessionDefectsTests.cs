#pragma warning disable xUnit1051
using System.Collections.Concurrent;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class SessionDefectsTests
{
    private const string LowPolicy = "\"authoring.actor\";q=1200;w=60, \"authoring.client\";q=12000;w=60";
    private const string LowActor = "\"authoring.actor\";r=100;t=30, \"authoring.client\";r=11000;t=30";
    private const string LowClient = "\"authoring.actor\";r=1000;t=12, \"authoring.client\";r=2999;t=12";
    private const string HighRate = "\"authoring.actor\";r=1200;t=60, \"authoring.client\";r=12000;t=60";
    private const string HighPolicy = "\"authoring.actor\";q=1200;w=60, \"authoring.client\";q=12000;w=60";

    private static int ContentGets(FakeHandler handler) =>
        handler.Requests.Count(r => r.PathAndQuery.StartsWith("/api/authoring/v1/entries/", StringComparison.Ordinal));

    [Fact(Timeout = 20000)]
    public async Task Meta404OrHtmlMeansNotAronia()
    {
        async Task<Failure> FailureFor(Func<HttpResponseMessage> meta)
        {
            var handler = new FakeHandler((request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/api/authoring/v1/meta") return meta();
                if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema());
                if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en"));
                return Reply.Problem(404, "not found");
            });
            var error = await Assert.ThrowsAsync<DevToolsException>(() => Sample.OpenWorkspaceAsync(handler));
            return error.Failure;
        }
        Assert.Equal(Failure.NotAronia, await FailureFor(() => Reply.Problem(404, "not found")));
        Assert.Equal(Failure.NotAronia, await FailureFor(() => Reply.Json("<html>hello</html>")));
    }

    [Fact(Timeout = 20000)]
    public async Task ChangedHandlersRunOutsideTheLockAndNeverOverlap()
    {
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = Enumerable.Range(0, 40).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        var entryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(schema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find([.. ids.Select(id => Sample.Summary(id, "article", "T"))]));
            }
            await entryGate.Task.WaitAsync(ct);
            return Reply.Json(Sample.Entry(Guid.Parse(path["/api/authoring/v1/entries/".Length..]), "article", """{"heading":"H"}"""));
        });
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var max = 0;
        var calls = 0;
        table.Changed += () =>
        {
            var now = Interlocked.Increment(ref active);
            int seen;
            do
            {
                seen = Volatile.Read(ref max);
            }
            while (Interlocked.CompareExchange(ref max, Math.Max(seen, now), seen) != seen);
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
            Interlocked.Decrement(ref active);
        };
        entryGate.SetResult();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Sample.WaitUntilAsync(() => ContentGets(handler) >= 20, 3000);
        release.SetResult();
        await Sample.WaitCompleteAsync(table, 10000);
        Assert.Equal(1, max);
        Assert.Equal(40, table.Loading.Detailed);
    }

    [Fact(Timeout = 20000)]
    public async Task BackgroundUsesAtMostFiveOfSixPlaces()
    {
        var gates = new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        TaskCompletionSource Gate(string path) => gates.GetOrAdd(path, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        for (var i = 0; i < 6; i++)
        {
            Gate($"/bg{i}");
        }
        var started = new ConcurrentQueue<string>();
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            started.Enqueue(path);
            await Gate(path).Task.WaitAsync(ct);
            return Reply.Json("{}");
        });
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler);
        var tasks = Enumerable.Range(0, 6).Select(i => session.GetJsonAsync($"bg{i}", RequestPriority.Background, CancellationToken.None)).ToArray();
        await Sample.WaitUntilAsync(() => started.Count == 5, 2000);
        await Task.Delay(80);
        Assert.Equal(5, started.Count);
        foreach (var gate in gates.Values)
        {
            gate.TrySetResult();
        }
        var docs = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var doc in docs)
        {
            doc.Dispose();
        }
        Assert.Equal(6, started.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task WaitingPersonGoesBeforeBackground()
    {
        var gates = new ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        TaskCompletionSource Gate(string path) => gates.GetOrAdd(path, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        foreach (var path in new[] { "/bg1", "/bg2", "/bg3", "/bg4", "/bg5", "/bg6", "/bg7", "/p1", "/p2" })
        {
            Gate(path);
        }
        var started = new ConcurrentQueue<string>();
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            started.Enqueue(path);
            await Gate(path).Task.WaitAsync(ct);
            return Reply.Json("{}");
        });
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler);
        var tasks = new List<Task<System.Text.Json.JsonDocument>>();
        for (var i = 1; i <= 5; i++)
        {
            tasks.Add(session.GetJsonAsync($"bg{i}", RequestPriority.Background, CancellationToken.None));
        }
        await Sample.WaitUntilAsync(() => started.Count == 5, 2000);
        tasks.Add(session.GetJsonAsync("p1", RequestPriority.Person, CancellationToken.None));
        await Sample.WaitUntilAsync(() => started.Contains("/p1"), 2000);
        Assert.Equal(6, started.Count);
        tasks.Add(session.GetJsonAsync("bg6", RequestPriority.Background, CancellationToken.None));
        tasks.Add(session.GetJsonAsync("bg7", RequestPriority.Background, CancellationToken.None));
        tasks.Add(session.GetJsonAsync("p2", RequestPriority.Person, CancellationToken.None));
        await Task.Delay(60);
        Assert.DoesNotContain("/bg6", started);
        Assert.DoesNotContain("/bg7", started);
        Assert.DoesNotContain("/p2", started);
        Gate("/bg1").TrySetResult();
        await Sample.WaitUntilAsync(() => started.Contains("/p2"), 2000);
        Assert.DoesNotContain("/bg6", started);
        Assert.DoesNotContain("/bg7", started);
        foreach (var gate in gates.Values)
        {
            gate.TrySetResult();
        }
        var docs = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var doc in docs)
        {
            doc.Dispose();
        }
    }

    [Fact(Timeout = 20000)]
    public async Task BackgroundPausesUnderAQuarterUntilWindowResets()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FakeClock(start);
        var waits = new List<TimeSpan>();
        var secondSentAt = (DateTimeOffset?)null;
        var requests = 0;
        var handler = new FakeHandler((request, _) =>
        {
            requests++;
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/a")
            {
                return Reply.Json("{}", 200,
                    ("RateLimit-Policy", LowPolicy),
                    ("RateLimit", LowClient));
            }
            secondSentAt = clock.Now;
            return Reply.Json("{}", 200,
                ("RateLimit-Policy", HighPolicy),
                ("RateLimit", HighRate));
        });
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler, null,
            (wait, _) =>
            {
                waits.Add(wait);
                clock.Advance(wait);
                return Task.CompletedTask;
            }, null, clock.Read);
        using (var doc = await session.GetJsonAsync("a", RequestPriority.Background, CancellationToken.None))
        {
        }
        Assert.Equal(1, requests);
        Assert.Equal(start, clock.Now);
        Assert.Equal(start.AddSeconds(12), session.BackgroundWaitingUntil);
        using (var doc = await session.GetJsonAsync("b", RequestPriority.Background, CancellationToken.None))
        {
        }
        Assert.Equal(2, requests);
        Assert.Equal(start.AddSeconds(12), secondSentAt);
        Assert.Single(waits);
        Assert.Equal(TimeSpan.FromSeconds(12), waits[0]);
        Assert.Null(session.BackgroundWaitingUntil);
    }

    [Fact(Timeout = 20000)]
    public async Task PersonRequestsAreNotPaused()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FakeClock(start);
        var waits = new List<TimeSpan>();
        var personSentAt = (DateTimeOffset?)null;
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/a")
            {
                return Reply.Json("{}", 200,
                    ("RateLimit-Policy", LowPolicy),
                    ("RateLimit", LowActor));
            }
            if (path == "/p")
            {
                personSentAt = clock.Now;
                return Reply.Json("{}", 200,
                    ("RateLimit-Policy", LowPolicy),
                    ("RateLimit", LowActor));
            }
            return Reply.Json("{}", 200,
                ("RateLimit-Policy", HighPolicy),
                ("RateLimit", HighRate));
        });
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler, null,
            (wait, _) =>
            {
                waits.Add(wait);
                clock.Advance(wait);
                return Task.CompletedTask;
            }, null, clock.Read);
        using (await session.GetJsonAsync("a", RequestPriority.Background, CancellationToken.None))
        {
        }
        Assert.Equal(start.AddSeconds(30), session.BackgroundWaitingUntil);
        using (await session.GetJsonAsync("p", RequestPriority.Person, CancellationToken.None))
        {
        }
        Assert.Equal(start, personSentAt);
        Assert.Empty(waits);
        using (await session.GetJsonAsync("b", RequestPriority.Background, CancellationToken.None))
        {
        }
        Assert.Single(waits);
        Assert.Equal(TimeSpan.FromSeconds(30), waits[0]);
    }

    [Fact(Timeout = 20000)]
    public async Task MissingRateLimitHeadersMeanNoPausing()
    {
        var waits = new List<TimeSpan>();
        var handler = new FakeHandler((request, _) => Reply.Json("{}"));
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler, null,
            (wait, _) =>
            {
                waits.Add(wait);
                return Task.CompletedTask;
            });
        for (var i = 0; i < 3; i++)
        {
            using var doc = await session.GetJsonAsync($"x{i}", RequestPriority.Background, CancellationToken.None);
        }
        Assert.Empty(waits);
        Assert.Null(session.BackgroundWaitingUntil);
    }

    [Fact(Timeout = 20000)]
    public async Task LoadingWaitingUntilReportsTheBackgroundPause()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FakeClock(start);
        var schema = Sample.Type("article", "entry", Sample.Field("heading", "text"));
        var ids = Enumerable.Range(0, 3).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/authoring/v1/meta") return Reply.Json(Sample.Meta());
            if (path == "/api/authoring/v1/schema") return Reply.Json(Sample.Schema(schema));
            if (path == "/api/authoring/v1/sites") return Reply.Json(Sample.Sites("en,nb"));
            if (path == "/api/authoring/v1/entries")
            {
                return Reply.Json(Sample.Find([.. ids.Select(id => Sample.Summary(id, "article", "T"))]), 200,
                    ("RateLimit-Policy", LowPolicy),
                    ("RateLimit", LowActor));
            }
            return Reply.Json(Sample.Entry(Guid.Parse(path["/api/authoring/v1/entries/".Length..]), "article", """{"heading":"H"}"""));
        });
        var waits = new List<TimeSpan>();
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var workspace = await Sample.OpenWorkspaceAsync(handler, now: clock.Read, delay: async (wait, ct) =>
        {
            lock (waits)
            {
                waits.Add(wait);
            }
            waitStarted.TrySetResult();
            await release.Task.WaitAsync(ct);
            clock.Advance(wait);
        });
        var table = await workspace.OpenAsync("article", null, CancellationToken.None);
        await waitStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, ContentGets(handler));
        Assert.Equal(start.AddSeconds(30), table.Loading.WaitingUntil);
        release.SetResult();
        await Sample.WaitCompleteAsync(table, 10000);
        Assert.Equal(3, table.Loading.Detailed);
        Assert.Equal(0, table.Loading.Failed);
        Assert.Null(table.Loading.WaitingUntil);
        Assert.Contains(TimeSpan.FromSeconds(30), waits);
        Assert.Equal(3, ContentGets(handler));
    }
}
