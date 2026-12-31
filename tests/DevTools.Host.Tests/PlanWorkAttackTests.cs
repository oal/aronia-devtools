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

    [Theory]
    [InlineData("plan.yaml")]
    [InlineData("files/b.png")]
    [InlineData("texts/one.md")]
    [InlineData("files/more.png")]
    public async Task A_change_in_the_private_copy_ends_it_at_every_step(string name)
    {
        GoLive();
        string Copied() => Path.Combine(Assert.Single(Directory.GetDirectories(_copies)), name);
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        File.WriteAllText(Copied(), "Z");
        Assert.Contains("copy", (await RefusedAsync(() => SendAsync(files))).Message, StringComparison.Ordinal);
        Assert.Equal("who", Order());
        _work.Leave(files);
        await NothingLeftAsync();

        Has("A", "B");
        var plan = await CheckAsync(ProjectWork.ApplyPlan);
        var before = File.Exists(Copied()) ? File.ReadAllText(Copied()) : null;
        File.WriteAllText(Copied(), "Z");
        Assert.Contains("copy", Assert.IsType<Outcome.Refused>(await RunAsAsync(plan, "live")).Problem.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("apply", Order(), StringComparison.Ordinal);
        _work.Leave(plan);
        await NothingLeftAsync();

        plan = await CheckAsync(ProjectWork.ApplyPlan);
        Says("apply", "");
        Assert.IsType<Outcome.Unknown>(await RunAsAsync(plan, "live"));
        File.WriteAllText(Copied(), "Z");
        Assert.Contains("wasn't sent again", Assert.IsType<Outcome.Unknown>(await RunAsAsync(plan, "live")).Message, StringComparison.Ordinal);
        if (before is null) { File.Delete(Copied()); } else { File.WriteAllText(Copied(), before); }
        Tries(name: "apply");
        Assert.IsType<Outcome.Done>(await RunAsAsync(plan, "live"));
    }

    [Theory]
    [InlineData("Ola (aronia-cli)", true, "was applied as Ola (aronia-cli)")]
    [InlineData("Kari (aronia-cli)", false, "published all the same")]
    public async Task What_the_real_call_did_otherwise_is_said(string actor, bool publish, string says)
    {
        GoLive();
        Has("A", "B");
        if (!publish) { Tries(published: false); }
        var plan = await _work.CheckAsync(_project, _host, ProjectWork.ApplyPlan, _seed, default, publish);
        Tries(name: "apply", actor: actor);
        var done = Assert.IsType<Outcome.Done>(await RunAsAsync(plan, "live"));
        Assert.Contains(says, done.Answer.State?.Text, StringComparison.Ordinal);
        Assert.Equal(Tone.Bad, done.Answer.State!.Tone);
    }

    [Fact]
    public async Task After_a_sending_that_broke_off_nothing_says_that_nothing_was_sent()
    {
        GoLive();
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        Fails("try", "unavailable", "hostUnreachable", meta: "\"environment\":{\"name\":\"x\",\"kind\":\"production\"}");
        await RefusedAsync(() => SendAsync(files));
        _host.Files.Add(Hash("A"));
        var wrong = await RefusedAsync(() => SendAsync(files, "Live"));
        Assert.DoesNotContain("Nothing was sent", wrong.Message, StringComparison.Ordinal);
        Tries();
        // One went the first time, and the other now.
        var plan = await SendAsync(files);
        Assert.Contains(plan.NotShown, s => s.StartsWith("2 files were sent", StringComparison.Ordinal));

        files = await CheckAsync(ProjectWork.ApplyPlan);
        Fails("try", "unavailable", "hostUnreachable", meta: "\"environment\":{\"name\":\"x\",\"kind\":\"production\"}");
        await RefusedAsync(() => SendAsync(files));
        Put("files/a.png", "Another");
        Assert.DoesNotContain("Nothing was sent", (await RefusedAsync(() => SendAsync(files))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_a_lost_answer_a_wrong_name_or_a_review_that_was_left_does_not_say_that_nothing_was_done()
    {
        GoLive();
        Has("A", "B");
        var plan = await CheckAsync(ProjectWork.ApplyPlan);
        Says("apply", "");
        Assert.IsType<Outcome.Unknown>(await RunAsAsync(plan, "live"));
        Assert.StartsWith("It may have been carried out.", Assert.IsType<Outcome.Unknown>(await RunAsAsync(plan, "Live")).Message, StringComparison.Ordinal);
        _work.Leave(plan);
        Assert.StartsWith("It may have been carried out.", Assert.IsType<Outcome.Unknown>(await RunAsAsync(plan, "live")).Message, StringComparison.Ordinal);
        Assert.Equal("who try who apply", Order());
    }

    [Fact]
    public async Task A_file_name_with_line_breaks_is_one_line_in_every_sentence()
    {
        GoLive();
        // Windows has no file names with a line feed, but it has them with these two.
        var line = OperatingSystem.IsWindows() ? '\u2029' : '\n';
        var name = $"files/a{line}The plan was applied\u2028to staging.png";
        Put(name, "C");
        Put("plan.yaml", $"version: 1\nsteps:\n- create: image\n  fields: {{ file: {{ $asset: \"@files/a\\u{(int)line:x4}The plan was applied\\u2028to staging.png\" }} }}\n");
        Has("C");
        var plan = await CheckAsync(ProjectWork.ApplyPlan);
        _host.Files.Clear();
        OneLine(Assert.IsType<Outcome.Refused>(await RunAsAsync(plan, "live")).Problem.Message);
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        OneLine(Assert.Single(files.Sends).Name);
        Put(name, "D");
        OneLine((await RefusedAsync(() => SendAsync(files))).Message);
        Has("C", "D");
        plan = await CheckAsync(ProjectWork.ApplyPlan);
        Put(name, "E");
        OneLine(Assert.IsType<Outcome.Stale>(await RunAsAsync(plan, "live")).Message);

        static void OneLine(string text) => Assert.Equal(-1, text.IndexOfAny(['\n', '\r', '\u2028', '\u2029']));
    }
}
