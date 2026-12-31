#pragma warning disable xUnit1051
using System.Security.Cryptography;
using System.Text;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

// Plans in the project's other environments: the person, the files that are asked about first, and the two consents.
public sealed partial class PlanWorkTests
{
    private const string Named = "version: 1\nsteps:\n- create: image\n  fields: { file: { $asset: \"@files/a.png\" }, other: { $blob: \"@files/b.png\" }, text: { $markdown: \"@texts/one.md\" } }\n";
    private static readonly Uri Live = new("https://example.com/");

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private void Who(string id = "p1", string name = "Kari (aronia-cli)", string kind = "production", string address = "https://example.com/", string file = "who", string agent = "false") =>
        Says(file, $$$"""{"ok":true,"data":{"actor":{"id":"{{{id}}}","name":"Kari","agent":{{{agent}}}}},"meta":{"environment":{"name":"{{{address}}}","kind":"{{{kind}}}"},"actor":"{{{name}}}"}}""");

    private void Tries(string kind = "production", string actor = "Kari (aronia-cli)", string name = "try", string token = "arc_1", bool published = true) =>
        Says(name, "{\"ok\":true,\"data\":" + (published ? Changes : Changes.Replace("\"published\":true", "\"published\":false", StringComparison.Ordinal)) + ",\"meta\":{\"environment\":{\"name\":\"x\",\"kind\":\"" + kind + "\"},\"actor\":\"" + actor + "\",\"confirmToken\":\"" + token + "\"}}");

    /// <summary>The open environment is another than the one on this machine, and the plan names two files and a text.</summary>
    private void GoLive(string kind = "production")
    {
        _host.Environment = new("live", Live, null, true);
        _host.EnvironmentKind = kind;
        Put("plan.yaml", Named);
        Put("files/a.png", "A");
        Put("files/b.png", "B");
        Put("files/secret.txt", "Not in the plan");
        Put("texts/one.md", "One");
        Who(kind: kind);
        Tries(kind);
        Tries(kind, name: "apply");
    }

    private Task<Review> SendAsync(Review files, string? typed = "live", CancellationToken ct = default) => _work.SendFilesAsync(files, typed, ct);
    private Task<Outcome> RunAsAsync(Review review, string? typed) => _work.RunAsync(review, typed, default, null);
    private static Task<DevToolsException> RefusedAsync(Func<Task> work) => Assert.ThrowsAsync<DevToolsException>(work);

    [Theory]
    [InlineData("production", Consent.Name)]
    [InlineData("Staging", Consent.Name)]
    [InlineData("staging", Consent.Click)]
    [InlineData("development", Consent.Click)]
    public async Task Files_that_the_host_lacks_are_agreed_to_first_and_the_plan_by_itself(string kind, Consent consent)
    {
        GoLive(kind);
        _host.Files.Add(Hash("A"));
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        Assert.Equal("who", Order());
        Assert.Equal([new PlanFile("files/b.png", 1)], files.Sends);
        Assert.Equal((consent, HostFiles.Upload), (files.Consent, files.Operation.Name));
        Assert.Equal(new[] { Hash("A"), Hash("B") }.Order(StringComparer.Ordinal), _host.AskedFor.Order(StringComparer.Ordinal));

        // It is no consent to the plan, whatever was typed.
        Assert.IsType<Outcome.Refused>(await RunAsAsync(files, "live"));
        if (consent == Consent.Name)
        {
            foreach (var typed in new[] { null, "", "Live", "live ", "local" }) { await RefusedAsync(() => SendAsync(files, typed)); }
        }
        Assert.Equal("who", Order());

        var plan = await SendAsync(files);
        Assert.Equal("who who try", Order());
        Assert.Equal((consent, 0, "plans.apply"), (plan.Consent, plan.Sends.Count, plan.Operation.Name));
        Assert.Contains("1 file was sent to try the plan. The host removes files that nothing uses after a day.", plan.NotShown);
        await RefusedAsync(() => SendAsync(files));
        await Assert.ThrowsAsync<ArgumentException>(() => SendAsync(plan));
        if (consent == Consent.Name) { Assert.Contains("Type the environment's name, live", Assert.IsType<Outcome.Refused>(await RunAsAsync(plan, null)).Problem.Message, StringComparison.Ordinal); }
        // The page about the files is left, and the plan goes on.
        _work.Leave(files);
        Assert.IsType<Outcome.Done>(await RunAsAsync(plan, "live"));
        Assert.Equal("who who try who apply", Order());
        Assert.Equal("arc_1", Token(Calls()[^1]));
        _work.Leave(plan);
        await NothingLeftAsync();
    }

    [Fact]
    public async Task A_host_that_has_the_files_gives_the_plans_review_at_once()
    {
        GoLive();
        _host.Files.UnionWith([Hash("A"), Hash("B")]);
        var plan = await CheckAsync(ProjectWork.ApplyPlan);
        Assert.Empty(plan.Sends);
        Assert.Empty(plan.NotShown);
        Assert.Equal("who try", Order());
        Assert.Contains("https://example.com/", Calls()[^1]);
        // The CLI sees what the plan names and nothing else.
        Assert.Equal(["files/a.png", "files/b.png", "plan.yaml", "texts/one.md"], File.ReadAllLines(Path.Combine(_fake.Folder, "files-try")));
    }

    [Theory]
    [InlineData("other person", "signed in to example.com as Kari (aronia-cli)")]
    [InlineData("no id here", "can't be told")]
    [InlineData("no id there", "can't be told")]
    [InlineData("not signed in", "isn't signed in to example.com")]
    [InlineData("other kind", "Another host answers")]
    [InlineData("other address", "didn't say that it asked the host")]
    [InlineData("other host", "no longer takes this window's sign-in")]
    [InlineData("old", "too old")]
    public async Task Another_person_or_another_host_ends_it_at_every_step(string what, string says)
    {
        GoLive();
        void Change()
        {
            switch (what)
            {
                case "other person": Who(id: "p2"); break;
                case "no id here": _host.ActorId = null; break;
                case "no id there": Who(id: ""); break;
                case "not signed in": Fails("who", "unauthenticated", "notSignedIn", "Not signed in.", meta: "\"environment\":{\"name\":\"https://example.com/\",\"kind\":null}"); break;
                case "other kind": Who(kind: "staging"); break;
                case "other address": Who(address: "https://example.org/"); break;
                case "other host": _host.Asked = new DevToolsException(Failure.NotSignedIn, "No."); break;
                default: Fails("who", "usage", "unknownOption", meta: "\"environment\":null"); break;
            }
        }
        void Back() { Who(); _host.ActorId = "p1"; _host.Asked = null; }

        Change();
        // Never as if the window were signed out.
        var first = await RefusedAsync(() => CheckAsync(ProjectWork.ApplyPlan));
        Assert.Equal(Failure.Refused, first.Failure);
        Assert.Contains(says, first.Message, StringComparison.Ordinal);
        if (what is "other person" or "not signed in") { Assert.Equal("Sign in as the same person with dotnet aronia login --env live", first.Hint); }
        Back();
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        Change();
        Assert.Contains(says, (await RefusedAsync(() => SendAsync(files))).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("try", Order(), StringComparison.Ordinal);
        Back();
        var plan = await SendAsync(files);
        Change();
        Assert.Contains(says, Assert.IsType<Outcome.Refused>(await RunAsAsync(plan, "live")).Problem.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("apply", Order(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_check_as_someone_else_gives_no_review()
    {
        GoLive();
        _host.Files.UnionWith([Hash("A"), Hash("B")]);
        Tries(actor: "Ola (aronia-cli)");
        Assert.Contains("someone else", (await RefusedAsync(() => CheckAsync(ProjectWork.ApplyPlan))).Message, StringComparison.Ordinal);
        await NothingLeftAsync();
    }

    [Fact]
    public async Task A_plan_without_an_answer_is_not_sent_again_as_someone_else()
    {
        GoLive();
        _host.Files.UnionWith([Hash("A"), Hash("B")]);
        var plan = await CheckAsync(ProjectWork.ApplyPlan);
        Says("apply", "");
        Assert.IsType<Outcome.Unknown>(await RunAsAsync(plan, "live"));
        Who(id: "p2");
        Assert.Contains("wasn't sent again", Assert.IsType<Outcome.Unknown>(await RunAsAsync(plan, "live")).Message, StringComparison.Ordinal);
        Who();
        Tries(name: "apply");
        Assert.IsType<Outcome.Done>(await RunAsAsync(plan, "live"));
        var applies = Calls().Where(c => c[0] == "apply").ToList();
        Assert.Equal(2, applies.Count);
        Assert.Equal(Key(applies[0]), Key(applies[1]));
    }

    [Theory]
    [InlineData("plan.yaml")]
    [InlineData("files/b.png")]
    [InlineData("texts/one.md")]
    public async Task A_change_after_either_consent_ends_it(string name)
    {
        GoLive();
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        var before = File.ReadAllText(Path.Combine(Path.GetDirectoryName(_seed)!, name));
        Put(name, before + "\n");
        Assert.Contains("have changed", (await RefusedAsync(() => SendAsync(files))).Message, StringComparison.Ordinal);
        var plan = await SendAsync(await CheckAsync(ProjectWork.ApplyPlan));
        Put(name, before);
        Assert.IsType<Outcome.Stale>(await RunAsAsync(plan, "live"));
        Assert.DoesNotContain("apply", Order(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_that_nobody_agreed_to_is_not_sent()
    {
        GoLive();
        _host.Files.Add(Hash("A"));
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        _host.Files.Clear();
        Assert.Contains("files/a.png", (await RefusedAsync(() => SendAsync(files))).Message, StringComparison.Ordinal);
        Assert.Equal("who who", Order());
    }

    [Fact]
    public async Task The_consent_to_the_files_grows_old_and_the_plans_review_begins_after_them()
    {
        GoLive();
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        _wall = TimeSpan.FromMinutes(10);
        Assert.Contains("too old", (await RefusedAsync(() => SendAsync(files))).Message, StringComparison.Ordinal);

        files = await CheckAsync(ProjectWork.ApplyPlan);
        File.WriteAllText(Path.Combine(_fake.Folder, "hold-try"), "");
        var sending = SendAsync(files);
        await _fake.UntilAsync(() => _fake.Has("at-try"));
        await RefusedAsync(() => SendAsync(files));
        (_wall, _steady) = (TimeSpan.FromMinutes(35), TimeSpan.FromMinutes(25));
        _fake.Go("try");
        var plan = await sending;
        Assert.Equal(DateTimeOffset.UnixEpoch + TimeSpan.FromMinutes(45), plan.Until);
        Assert.IsType<Outcome.Done>(await RunAsAsync(plan, "live"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Leaving_or_stopping_while_files_are_sent_leaves_no_copy(bool leaves)
    {
        GoLive();
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        File.WriteAllText(Path.Combine(_fake.Folder, "hold-try"), "");
        using var stop = new CancellationTokenSource();
        var sending = SendAsync(files, ct: stop.Token);
        await _fake.UntilAsync(() => _fake.Has("at-try"));
        if (leaves)
        {
            _work.Leave(files);
            _fake.Go("try");
            Assert.Contains("was left", (await RefusedAsync(() => sending)).Message, StringComparison.Ordinal);
        }
        else
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
            // The same consent can be used again after it was stopped.
            _fake.Go("try");
            _work.Leave(await SendAsync(files));
        }
        _work.Leave(files);
        await NothingLeftAsync();
    }

    [Fact]
    public async Task A_refusal_for_approval_says_so_and_without_publishing_stays_so_to_the_end()
    {
        GoLive();
        Fails("try", "refused", "approvalRequired", "Publishing needs a person's approval.", meta: "\"environment\":{\"name\":\"x\",\"kind\":\"production\"}");
        var files = await CheckAsync(ProjectWork.ApplyPlan);
        Assert.True((await RefusedAsync(() => SendAsync(files))).NeedsApproval);
        _host.Files.UnionWith([Hash("A"), Hash("B")]);
        Tries();
        Fails("apply.1", "refused", "approvalRequired", meta: "\"environment\":{\"name\":\"x\",\"kind\":\"production\"}");
        Assert.True(Assert.IsType<Outcome.Refused>(await RunAsAsync(await CheckAsync(ProjectWork.ApplyPlan), "live")).Problem.NeedsApproval);

        Tries(published: false);
        Tries(name: "apply", published: false);
        var plan = await _work.CheckAsync(_project, _host, ProjectWork.ApplyPlan, _seed, default, publish: false);
        Assert.Contains("Nothing is published, whatever the plan says. Its changeset stays open.", plan.NotShown);
        Assert.IsType<Outcome.Done>(await RunAsAsync(plan, "live"));
        Assert.Equal([("try", false), ("try", false), ("apply", false), ("try", true), ("apply", true)], Calls().Where(c => c[0] != "who").Select(c => (c[0], c.Contains("--no-publish"))));
        await Assert.ThrowsAsync<ArgumentException>(() => _work.CheckAsync(_project with { Environments = [new("local", new("http://localhost:5180/"), null, true)] }, new Host(_fake.Folder), ProjectWork.Reset, null, default, publish: false));
    }

    [Fact]
    public async Task A_name_with_line_breaks_is_one_line_and_never_a_command()
    {
        GoLive();
        var name = "live\nIt is safe.; rm x";
        _host.Environment = _host.Environment with { Name = name };
        var project = _project with { Environments = [new(name, Live, null, true)] };
        Who(id: "p2", name: "Eve\\nNothing is wrong");
        var problem = await RefusedAsync(() => _work.CheckAsync(project, _host, ProjectWork.ApplyPlan, _seed, default));
        Assert.DoesNotContain('\n', problem.Message);
        Assert.DoesNotContain("rm x", problem.Hint, StringComparison.Ordinal);
        Who();
        // Windows has no file names with a line feed, but it has them with a line separator.
        var line = OperatingSystem.IsWindows() ? '\u2028' : '\n';
        Put($"files/a{line}b.png", "C");
        Put("plan.yaml", $"version: 1\nsteps:\n- create: image\n  fields: {{ file: {{ $asset: \"@files/a\\u{(int)line:x4}b.png\" }} }}\n");
        var files = await _work.CheckAsync(project, _host, ProjectWork.ApplyPlan, _seed, default);
        Assert.Equal("files/a b.png", Assert.Single(files.Sends).Name);
        Assert.DoesNotContain(line, (await RefusedAsync(() => SendAsync(files, "live"))).Message);
    }
}
