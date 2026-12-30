#pragma warning disable xUnit1051
using System.Net;
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class HostSessionTests
{
    [Fact(Timeout = 20000)]
    public async Task RetriesOnceOnConnectionFailure()
    {
        var calls = 0;
        var handler = FakeHandler.ForAsync((request, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new HttpRequestException("connection reset");
            }
            return Task.FromResult(Reply.Json("""{"ok":true}"""));
        });
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler);
        using var doc = await session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(2, session.Traffic.Requests);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact(Timeout = 20000)]
    public async Task FailsUnreachableAfterSecondConnectionFailure()
    {
        var handler = new FakeHandler((request, _) => throw new HttpRequestException("still down"));
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None));
        Assert.Equal(Failure.Unreachable, error.Failure);
        Assert.Contains("still down", error.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task Maps401ToNotSignedIn()
    {
        var handler = new FakeHandler((request, _) => Reply.Json(
            """{"title":"Authentication is required","status":401,"code":"unauthenticated","reason":"invalidToken","detail":"Token expired","hint":"Sign in again"}""", 401));
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None));
        Assert.Equal(Failure.NotSignedIn, error.Failure);
        Assert.Equal("Token expired", error.Message);
        Assert.Equal("Sign in again", error.Hint);
        Assert.Single(handler.Requests);
    }

    [Fact(Timeout = 20000)]
    public async Task Maps403ToRefusedAnd404ToNotFound()
    {
        var forbidden = new FakeHandler((request, _) => Reply.Json("""{"detail":"No access"}""", 403));
        using (var session = new HostSession(new Uri(Sample.Base), "tok", false, forbidden))
        {
            var error = await Assert.ThrowsAsync<DevToolsException>(() => session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None));
            Assert.Equal(Failure.Refused, error.Failure);
            Assert.Equal("No access", error.Message);
        }
        var missing = new FakeHandler((request, _) => Reply.Json("""{"title":"Not here"}""", 404));
        using (var session = new HostSession(new Uri(Sample.Base), "tok", false, missing))
        {
            var error = await Assert.ThrowsAsync<DevToolsException>(() => session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None));
            Assert.Equal(Failure.NotFound, error.Failure);
            Assert.Equal("Not here", error.Message);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task MapsInvalidJsonToNotAronia()
    {
        var handler = new FakeHandler((request, _) => Reply.Json("<html>hello</html>"));
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None));
        Assert.Equal(Failure.NotAronia, error.Failure);
    }

    [Fact(Timeout = 20000)]
    public async Task WaitsForRetryAfterOn429And503()
    {
        var calls = 0;
        var delays = new List<TimeSpan>();
        var handler = new FakeHandler((request, _) =>
        {
            calls++;
            return calls switch
            {
                1 => Reply.Json("""{"detail":"slow down"}""", 429, ("Retry-After", "2")),
                2 => Reply.Json("""{"detail":"busy"}""", 503, ("Retry-After", "3")),
                _ => Reply.Json("""{"ok":true}"""),
            };
        });
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler, null,
            (wait, _) =>
            {
                delays.Add(wait);
                return Task.CompletedTask;
            });
        using var doc = await session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None);
        Assert.Equal(3, calls);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)], delays);
        Assert.Equal(3, session.Traffic.Requests);
    }

    [Fact(Timeout = 20000)]
    public async Task RunsAtMostSixRequestsAtOnce()
    {
        var active = 0;
        var max = 0;
        var handler = FakeHandler.ForAsync(async (request, ct) =>
        {
            var now = Interlocked.Increment(ref active);
            int seen;
            do
            {
                seen = Volatile.Read(ref max);
            }
            while (Interlocked.CompareExchange(ref max, Math.Max(seen, now), seen) != seen);
            await Task.Delay(30, ct);
            Interlocked.Decrement(ref active);
            return Reply.Json("{}");
        });
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler);
        var tasks = Enumerable.Range(0, 18).Select(_ => session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None)).ToArray();
        var docs = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var doc in docs)
        {
            doc.Dispose();
        }
        Assert.True(max <= 6, $"max concurrent was {max}");
        Assert.True(max > 1, $"expected concurrent requests, got {max}");
    }

    [Fact(Timeout = 20000)]
    public async Task RefreshesTokenOnceOn401()
    {
        var calls = 0;
        var refreshed = 0;
        var handler = new FakeHandler((request, _) =>
        {
            calls++;
            return calls == 1
                ? Reply.Json("""{"detail":"expired"}""", 401)
                : Reply.Json("""{"ok":true}""");
        });
        using var session = new HostSession(new Uri(Sample.Base), "old", false, handler,
            (failed, _) =>
            {
                refreshed++;
                Assert.Equal("old", failed);
                return Task.FromResult<string?>("new");
            });
        using var doc = await session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None);
        Assert.Equal(1, refreshed);
        Assert.Equal(2, calls);
        Assert.Equal("new", handler.Requests[1].Bearer);
    }

    [Fact(Timeout = 20000)]
    public async Task SendsProductUserAgentAndCliHeaders()
    {
        var handler = new FakeHandler((request, _) => Reply.Json("{}"));
        using (var person = new HostSession(new Uri(Sample.Base), "tok", false, handler))
        {
            using var doc = await person.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None);
        }
        var request = handler.Requests[0];
        Assert.Equal("tok", request.Bearer);
        Assert.StartsWith("aronia-devtools/", request.UserAgent);
        Assert.Equal("aronia-cli", request.Client);
        Assert.Null(request.Agent);
        Assert.Equal("GET", request.Method);

        var agentHandler = new FakeHandler((request, _) => Reply.Json("{}"));
        using (var agent = new HostSession(new Uri(Sample.Base), "agent-tok", true, agentHandler))
        {
            using var doc = await agent.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None);
        }
        var agentRequest = agentHandler.Requests[0];
        Assert.Equal("aronia-agent", agentRequest.Client);
        Assert.Equal("true", agentRequest.Agent);
        Assert.StartsWith("aronia-devtools/", agentRequest.UserAgent);
    }

    [Fact(Timeout = 20000)]
    public async Task RefusesPathsOffTheHost()
    {
        var handler = new FakeHandler((request, _) => Reply.Json("{}"));
        using var session = new HostSession(new Uri(Sample.Base), "tok", false, handler);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => session.GetJsonAsync("https://elsewhere.example/x", CancellationToken.None));
        Assert.Equal(Failure.Unexpected, error.Failure);
        Assert.Empty(handler.Requests);
    }

    [Fact(Timeout = 20000)]
    public async Task Maps400ToRefusedAnd500ToUnreachable()
    {
        var bad = new FakeHandler((request, _) => Reply.Json("""{"detail":"Bad value"}""", 400));
        using (var session = new HostSession(new Uri(Sample.Base), "tok", false, bad))
        {
            var error = await Assert.ThrowsAsync<DevToolsException>(() => session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None));
            Assert.Equal(Failure.Refused, error.Failure);
            Assert.Equal("Bad value", error.Message);
        }
        var broken = new FakeHandler((request, _) => Reply.Json("""{"detail":"Boom"}""", 500));
        using (var session = new HostSession(new Uri(Sample.Base), "tok", false, broken))
        {
            var error = await Assert.ThrowsAsync<DevToolsException>(() => session.GetJsonAsync("api/authoring/v1/meta", CancellationToken.None));
            Assert.Equal(Failure.Unreachable, error.Failure);
            Assert.Equal("Boom", error.Message);
        }
    }
}
