#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public class EnvironmentTests
{
    private static string Credentials(params (string Host, string Kind, string Json)[] hosts)
    {
        var entries = hosts.Select(h => $"\"{h.Host}\":{h.Json}");
        return "{\"version\":1,\"hosts\":{" + string.Join(",", entries) + "},\"targets\":{}}";
    }

    [Fact(Timeout = 20000)]
    public async Task ListsProjectEnvironmentsThenCredentialHostsHttpsBeforeLocalhost()
    {
        using var temp = new TempDirectory();
        var config = Path.Combine(temp.Path, "config");
        var project = Path.Combine(temp.Path, "project");
        var nested = Path.Combine(project, "nested");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(nested);
        var projectFile = Path.Combine(project, "aronia.json");
        File.WriteAllText(projectFile, """
            {"environments":{"local":{"url":"http://localhost:5180"},"prod":{"url":"https://project.example.com"}}}
            """);
        File.WriteAllText(Path.Combine(config, "credentials.json"), Credentials(
            ("http://localhost:5180/", "user", """{"user":{"token":"user-local","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"}}"""),
            ("https://project.example.com/", "user", """{"user":{"token":"user-project","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"}}"""),
            ("https://beta.example.com/", "user", """{"user":{"token":"user-beta","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"}}"""),
            ("https://alpha.example.com/", "user", """{"user":{"token":"user-alpha","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"}}"""),
            ("http://localhost:5280/", "user", """{"user":{"token":"user-other","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"}}""")));
        var context = TestCli.Make(config, nested);
        var environments = new Environments(context);
        var list = await environments.ListAsync(CancellationToken.None);

        Assert.Equal(5, list.Count);
        Assert.Equal("local", list[0].Name);
        Assert.Equal(new Uri("http://localhost:5180"), list[0].Url);
        Assert.Equal(projectFile, list[0].Project);
        Assert.True(list[0].SignedIn);
        Assert.Equal("prod", list[1].Name);
        Assert.Equal("https://project.example.com/", list[1].Url.AbsoluteUri);
        Assert.Equal(projectFile, list[1].Project);

        // Extra hosts: https ones sorted, then localhost. The project's hosts are not listed twice.
        Assert.Equal("alpha.example.com", list[2].Name);
        Assert.Equal(new Uri("https://alpha.example.com/"), list[2].Url);
        Assert.Null(list[2].Project);
        Assert.Equal("beta.example.com", list[3].Name);
        Assert.Equal("localhost:5280", list[4].Name);
        // No token text leaks into an EnvironmentRef.
        foreach (var item in list)
        {
            Assert.DoesNotContain("user-", item.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task ListsExtraLocalhostHostAfterHttpsHosts()
    {
        using var temp = new TempDirectory();
        var config = Path.Combine(temp.Path, "config");
        var work = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(config, "credentials.json"), Credentials(
            ("http://localhost:5280/", "user", """{"user":{"token":"t1","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"}}"""),
            ("https://remote.example.com/", "user", """{"user":{"token":"t2","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"}}"""),
            ("http://127.0.0.1:5290/", "user", """{"user":{"token":"t3","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"}}""")));
        var list = await new Environments(TestCli.Make(config, work)).ListAsync(CancellationToken.None);
        Assert.Equal(["remote.example.com", "127.0.0.1:5290", "localhost:5280"], list.Select(e => e.Name));
    }

    [Fact(Timeout = 20000)]
    public async Task KeepsExpiredEnvironmentsAndSaysWhetherTheyAreSignedIn()
    {
        using var temp = new TempDirectory();
        var config = Path.Combine(temp.Path, "config");
        var work = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(config, "credentials.json"), Credentials(
            ("https://expired.example.com/", "user", """{"user":{"token":"t1","expiresAt":"2020-01-01T00:00:00Z","savedAt":"2020-01-01T00:00:00Z"}}"""),
            ("https://refresh.example.com/", "user", """{"user":{"token":"t2","refreshToken":"r2","expiresAt":"2020-01-01T00:00:00Z","savedAt":"2020-01-01T00:00:00Z"}}"""),
            ("https://good.example.com/", "user", """{"user":{"token":"t3","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"}}""")));
        var list = await new Environments(TestCli.Make(config, work)).ListAsync(CancellationToken.None);
        Assert.Equal(3, list.Count);
        Assert.False(list.Single(e => e.Name == "expired.example.com").SignedIn);
        Assert.True(list.Single(e => e.Name == "refresh.example.com").SignedIn);
        Assert.True(list.Single(e => e.Name == "good.example.com").SignedIn);
    }

    [Fact(Timeout = 20000)]
    public async Task AgentTokenIsUsedOnlyWhenAroniaAgentIsOne()
    {
        using var temp = new TempDirectory();
        var config = Path.Combine(temp.Path, "config");
        var work = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(work);
        // The user's token is good; the agent's token expired without a refresh token.
        File.WriteAllText(Path.Combine(config, "credentials.json"), Credentials(
            ("https://example.com/", "user", """{"user":{"token":"user-tok","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"},"agent":{"token":"agent-tok","agent":true,"expiresAt":"2020-01-01T00:00:00Z","savedAt":"2020-01-01T00:00:00Z"}}""")));

        // CLAUDECODE alone must not pick the agent token.
        var personList = await new Environments(TestCli.Make(config, work,
            new Dictionary<string, string?> { ["CLAUDECODE"] = "1" })).ListAsync(CancellationToken.None);
        Assert.True(personList[0].SignedIn);

        var agentList = await new Environments(TestCli.Make(config, work,
            new Dictionary<string, string?> { ["CLAUDECODE"] = "1", ["ARONIA_AGENT"] = "1" })).ListAsync(CancellationToken.None);
        Assert.Single(agentList);
        Assert.False(agentList[0].SignedIn);
    }

    [Fact(Timeout = 20000)]
    public async Task EnvironmentTokenMakesEveryEnvironmentSignedIn()
    {
        using var temp = new TempDirectory();
        var config = Path.Combine(temp.Path, "config");
        var work = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(config, "credentials.json"), Credentials(
            ("https://expired.example.com/", "user", """{"user":{"token":"t1","expiresAt":"2020-01-01T00:00:00Z","savedAt":"2020-01-01T00:00:00Z"}}""")));
        var list = await new Environments(TestCli.Make(config, work,
            new Dictionary<string, string?> { ["ARONIA_TOKEN"] = "env-token" })).ListAsync(CancellationToken.None);
        Assert.Single(list);
        Assert.True(list[0].SignedIn);
    }

    [Fact(Timeout = 20000)]
    public async Task OpenWithoutAnyTokenFailsNotSignedInWithoutRequests()
    {
        using var temp = new TempDirectory();
        var config = Path.Combine(temp.Path, "config");
        var work = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(work);
        var context = TestCli.Make(config, work, handler: () => throw new InvalidOperationException("must not send"));
        var environments = new Environments(context);
        var environment = new EnvironmentRef("prod", new Uri("https://example.com/"), null, false);
        var error = await Assert.ThrowsAsync<DevToolsException>(() => environments.OpenAsync(environment, CancellationToken.None));
        Assert.Equal(Failure.NotSignedIn, error.Failure);
    }

    [Fact(Timeout = 20000)]
    public async Task OpenUsesTheStoredTokenForTheMode()
    {
        using var temp = new TempDirectory();
        var config = Path.Combine(temp.Path, "config");
        var work = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(config, "credentials.json"), Credentials(
            ("https://example.com/", "user", """{"user":{"token":"user-tok","expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"},"agent":{"token":"agent-tok","agent":true,"expiresAt":"2099-01-01T00:00:00Z","savedAt":"2026-01-01T00:00:00Z"}}""")));

        var personHandler = Sample.Host(Sample.Type("article", "entry", Sample.Field("heading", "text")));
        var personContext = TestCli.Make(config, work, new Dictionary<string, string?> { ["CLAUDECODE"] = "1" }, () => personHandler);
        using (var workspace = await new Environments(personContext).OpenAsync(
            new EnvironmentRef("prod", new Uri("https://example.com/"), null, true), CancellationToken.None))
        {
            Assert.Equal("user-tok", personHandler.Requests[0].Bearer);
            Assert.Equal("aronia-cli", personHandler.Requests[0].Client);
            Assert.Null(personHandler.Requests[0].Agent);
        }

        var agentHandler = Sample.Host(Sample.Type("article", "entry", Sample.Field("heading", "text")));
        var agentContext = TestCli.Make(config, work, new Dictionary<string, string?> { ["ARONIA_AGENT"] = "1" }, () => agentHandler);
        using (var workspace = await new Environments(agentContext).OpenAsync(
            new EnvironmentRef("prod", new Uri("https://example.com/"), null, true), CancellationToken.None))
        {
            Assert.Equal("agent-tok", agentHandler.Requests[0].Bearer);
            Assert.Equal("aronia-agent", agentHandler.Requests[0].Client);
            Assert.Equal("true", agentHandler.Requests[0].Agent);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task SignInOnLoopbackStoresTheUserToken()
    {
        using var temp = new TempDirectory();
        var config = Path.Combine(temp.Path, "config");
        var work = Path.Combine(temp.Path, "work");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(work);
        var handler = new FakeHandler((request, _) =>
        {
            if (request.Method.Method == "POST" && request.RequestUri!.AbsolutePath == "/api/authoring/v1/auth/local")
            {
                return Reply.Json("""{"secret":"local-secret","token":{"id":"t1","user":"local-developer","expiresAt":"2099-01-01T00:00:00Z"}}""");
            }
            return Reply.Problem(404, "not found");
        });
        var context = TestCli.Make(config, work, handler: () => handler);
        var environments = new Environments(context);
        await environments.SignInAsync(new EnvironmentRef("local", new Uri("http://localhost:5180/"), null, false), admin: false, CancellationToken.None);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(config, "credentials.json")));
        var host = doc.RootElement.GetProperty("hosts").GetProperty("http://localhost:5180/");
        Assert.Equal("local-secret", host.GetProperty("user").GetProperty("token").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, host.GetProperty("agent").ValueKind);
        Assert.Single(handler.Requests);
        Assert.Equal("POST", handler.Requests[0].Method);
    }
}
