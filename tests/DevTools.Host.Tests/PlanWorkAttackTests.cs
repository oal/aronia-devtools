#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

// What an attack on plans elsewhere found: each of these sent, applied or said something that it shouldn't.
public sealed partial class PlanWorkTests
{
    private void Has(params string[] files) => _host.Files.UnionWith(files.Select(Hash));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dry_run_that_does_not_say_that_it_was_one_may_have_been_carried_out(bool elsewhere)
    {
        if (elsewhere) { GoLive(); Has("A", "B"); }
        foreach (var said in new[] { "\"dryRun\":false", "\"other\":true" })
        {
            Says("try", "{\"ok\":true,\"data\":" + Changes.Replace("\"dryRun\":true", said, StringComparison.Ordinal) + ",\"meta\":{\"environment\":{\"name\":\"x\",\"kind\":\"" + _host.EnvironmentKind + "\"},\"actor\":\"Kari (aronia-cli)\"}}");
            var problem = await RefusedAsync(() => CheckAsync(ProjectWork.ApplyPlan));
            Assert.True(problem.MayHaveRun);
            Assert.Contains("may have been applied", problem.Message, StringComparison.Ordinal);
        }
        await NothingLeftAsync();
    }

    [Fact]
    public async Task Files_are_not_sent_again_for_a_dry_run_that_may_have_been_carried_out()
    {
        GoLive();
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        Says("try", "{\"ok\":true,\"data\":" + Changes.Replace("\"dryRun\":true", "\"dryRun\":false", StringComparison.Ordinal) + ",\"meta\":{\"environment\":{\"name\":\"x\",\"kind\":\"production\"},\"actor\":\"Kari (aronia-cli)\"}}");
        Assert.True((await RefusedAsync(() => SendAsync(files))).MayHaveRun);
        await RefusedAsync(() => SendAsync(files));
        Assert.Equal("who who try", Order());
        await NothingLeftAsync();
    }

    [Fact]
    public async Task A_CLI_that_ignores_no_publish_gives_no_review()
    {
        GoLive();
        Has("A", "B");
        Tries();
        var problem = await RefusedAsync(() => _work.CheckAsync(_project, _host, ProjectWork.ApplyPlan, _seed, default, publish: false));
        Assert.Contains("would publish", problem.Message, StringComparison.Ordinal);
        await NothingLeftAsync();
    }

    [Theory]
    [InlineData("Kari (aronia-cli)", "true", "as an agent, and this window as a person")]
    [InlineData("Kari (aronia-agent), an agent", "false", "as a person, and this window as an agent")]
    [InlineData("Kari (aronia-cli)", "null", "can't be told")]
    public async Task An_agent_and_its_person_are_not_the_same(string window, string agent, string says)
    {
        GoLive();
        _host.Actor = window;
        Who(agent: agent);
        Assert.Contains(says, (await RefusedAsync(() => CheckAsync(ProjectWork.ApplyPlan))).Message, StringComparison.Ordinal);
        Assert.Equal("who", Order());
    }

    [Fact]
    public async Task A_file_that_the_host_drops_after_the_check_is_not_sent_with_the_plan()
    {
        GoLive();
        Has("A", "B");
        var plan = await CheckAsync(ProjectWork.ApplyPlan);
        _host.Files.Remove(Hash("B"));
        var refused = Assert.IsType<Outcome.Refused>(await RunAsAsync(plan, "live"));
        Assert.Contains("files/b.png", refused.Problem.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("apply", Order(), StringComparison.Ordinal);

        // One that was agreed to a moment ago may go again.
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        Assert.IsType<Outcome.Done>(await RunAsAsync(await SendAsync(files), "live"));
    }
}
