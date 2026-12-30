#pragma warning disable xUnit1051
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>The demo's operations: the whole contract without a host, through the fixed inputs and the list.</summary>
public class DemoOperationChecks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(DemoEnvironments Environments, IWorkspace Workspace)> OpenAsync(Uri environment, Pace? pace = null, int articles = 3000)
    {
        var environments = new DemoEnvironments(pace ?? new NoPace(), articles, uncounted: false);
        var list = await environments.ListAsync(Ct);
        var chosen = list.First(e => e.Url == environment);
        return (environments, await environments.OpenAsync(chosen, Ct));
    }

    private static Uri UrlOf(string name) => name switch
    {
        "local" => DemoEnvironments.Local,
        "staging" => DemoEnvironments.Staging,
        "production" => DemoEnvironments.Production,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static IEnumerable<Input> AllInputs(IEnumerable<Input> inputs)
    {
        foreach (var input in inputs)
        {
            yield return input;
            foreach (var child in AllInputs(input.Fields))
            {
                yield return child;
            }
        }
    }

    [Fact]
    public async Task The_list_covers_every_input_kind_layer_and_effect()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var operations = await ws.OperationsAsync(Ct);
        Assert.InRange(operations.Count, 12, 20);
        Assert.Equal(operations.Count, operations.Select(o => o.Name).Distinct(StringComparer.Ordinal).Count());

        var inputs = operations.SelectMany(o => AllInputs(o.Inputs)).ToList();
        foreach (var kind in Enum.GetValues<InputKind>())
        {
            Assert.Contains(inputs, i => i.Kind == kind);
        }
        foreach (var layer in Enum.GetValues<Layer>())
        {
            Assert.Contains(operations, o => o.Layer == layer);
        }
        foreach (var effect in Enum.GetValues<Effect>())
        {
            Assert.Contains(operations, o => o.Effect == effect);
        }

        Assert.Contains(inputs, i => i.Many);
        Assert.Contains(inputs, i => i.Nullable);
        Assert.Contains(inputs, i => i.Kind == InputKind.Object && i.Fields.Count > 0);
        Assert.Contains(inputs, i => i.Kind == InputKind.Choice && i.Choices.Any(c => JsonDocument.Parse(c.Json).RootElement.ValueKind == JsonValueKind.Number));
        Assert.Contains(operations, o => o.Blocked is not null && !o.NeedsAdmin);
        Assert.Contains(operations, o => o.NeedsAdmin && o.Blocked is not null);
        Assert.All(operations, operation =>
        {
            Assert.NotEmpty(operation.Examples);
            Assert.All(operation.Examples, example =>
            {
                using var doc = JsonDocument.Parse(example.Json);
                Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
            });
        });
    }

    [Fact]
    public async Task OperationAsync_adds_the_job_input_once_a_job_is_chosen()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var listed = (await ws.OperationsAsync(Ct)).Single(o => o.Name == "jobs.run");
        Assert.DoesNotContain(listed.Inputs, i => i.Key == "input");

        var withoutJob = await ws.OperationAsync(new("jobs.run", "{}"), Ct);
        Assert.DoesNotContain(withoutJob.Inputs, i => i.Key == "input");

        var call = new OperationCall("jobs.run", """{"job":"search-index","input":{"limit":500,"minScore":0.75,"types":["article"]}}""");
        var chosen = await ws.OperationAsync(call, Ct);
        var input = Assert.Single(chosen.Inputs, i => i.Key == "input");
        Assert.Equal(InputKind.Object, input.Kind);
        Assert.Contains(input.Fields, f => f.Key == "limit" && f.Kind == InputKind.Integer && f.Required);
        Assert.Contains(input.Fields, f => f.Key == "minScore" && f.Kind == InputKind.Number);
        Assert.Contains(input.Fields, f => f.Key == "types" && f.Kind == InputKind.Type && f.Many);
    }

    [Fact]
    public async Task ReadAsync_answers_each_read_and_refuses_writes()
    {
        var (environments, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var find = await ws.ReadAsync(new("entries.find", """{"type":["article"],"q":"the","limit":5}"""), Ct);
        Assert.Equal("Entries", find.Title);
        using (var findJson = JsonDocument.Parse(find.Json))
        {
            Assert.InRange(findJson.RootElement.GetProperty("items").GetArrayLength(), 1, 5);
        }
        Assert.NotEmpty(find.Sections);
        Assert.Contains(find.Actions, a => a is OperationAction action && action.Call.Operation == "entries.get");

        var article = environments.Content["article"];
        var get = await ws.ReadAsync(new("entries.get", $"{{\"entry\":\"{article.Id(0)}\",\"locale\":\"en\"}}"), Ct);
        Assert.Equal(article.Title(0), get.Title);
        Assert.Contains(get.Actions, a => a is OperationAction action && action.Call.Operation == "entries.update");

        var stats = await ws.ReadAsync(new("statistics.pages", """{"site":"main","days":7}"""), Ct);
        using (var statsJson = JsonDocument.Parse(stats.Json))
        {
            Assert.Equal(7, statsJson.RootElement.GetProperty("days").GetInt32());
        }

        var refused = await Assert.ThrowsAsync<DevToolsException>(() => ws.ReadAsync(new("changesets.create", """{"title":"Spring campaign"}"""), Ct));
        Assert.Equal(Failure.Refused, refused.Failure);
        Assert.Contains("writes", refused.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CheckAsync_refuses_reads_blocked_operations_and_a_missing_layer_with_pointers()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;

        var read = await Assert.ThrowsAsync<DevToolsException>(() => ws.CheckAsync(new("entries.find", """{"q":"harbour"}"""), Ct));
        Assert.Equal(Failure.Refused, read.Failure);
        Assert.NotEmpty(read.Errors);

        var blocked = await Assert.ThrowsAsync<DevToolsException>(() => ws.CheckAsync(new("changesets.approve", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","contentHash":"sha256:0f1e2d"}"""), Ct));
        Assert.True(blocked.NeedsAdmin);
        Assert.NotEmpty(blocked.Errors);

        var unknown = await Assert.ThrowsAsync<DevToolsException>(() => ws.CheckAsync(new("forms.list", """{"site":"main"}"""), Ct));
        Assert.NotEmpty(unknown.Errors);

        var missing = await Assert.ThrowsAsync<DevToolsException>(() => ws.CheckAsync(new("entries.update", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","set":{"heading":"Hello"}}"""), Ct));
        Assert.Contains(missing.Errors, e => e.Pointer == "/changeset");

        var otherTarget = await Assert.ThrowsAsync<DevToolsException>(() => ws.CheckAsync(new("entries.update", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","set":{"heading":"Hello"},"target":"elsewhere"}"""), Ct));
        Assert.Contains(otherTarget.Errors, e => e.Pointer == "/target");

        var badChoice = await Assert.ThrowsAsync<DevToolsException>(() => ws.CheckAsync(new("changesets.create", """{"title":"Spring campaign","kind":"other"}"""), Ct));
        Assert.Contains(badChoice.Errors, e => e.Pointer == "/kind");

        var shared = await ws.CheckAsync(new("drafts.resolveConflicts", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","resolutions":[{"field":"heading","take":"mine"}]}"""), Ct);
        Assert.Null(shared.Destination?.Changeset);
        Assert.Equal("Shared draft", shared.Destination?.Title);
    }

    [Fact]
    public async Task The_fixed_changeset_create_gives_Done()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("changesets.create", """{"title":"Spring campaign","description":"Landing page and articles"}""");
        var review = await ws.CheckAsync(call, Ct);
        Assert.Equal("DemoReview", review.GetType().Name);
        Assert.Equal(Consent.Enter, review.Consent);

        var outcome = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.False(outcome.Repeated);
        Assert.Null(outcome.Run);
        Assert.Equal("Spring campaign", outcome.Answer.Title);
        Assert.Equal("cs-1001", outcome.Answer.Id);
    }

    [Fact]
    public async Task The_fixed_token_create_gives_a_secret_and_a_repeat_gives_no_secret()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("tokens.create", """{"name":"Import script","scopes":["content:read","content:write"],"expiresAt":"2027-06-01T00:00:00Z"}""");

        var first = Assert.IsType<Outcome.Done>(await ws.RunAsync(await ws.CheckAsync(call, Ct), null, Ct));
        Assert.False(first.Repeated);
        Assert.Contains(DemoOperations.SampleTokenSecret, first.Answer.Json);
        Assert.Contains(first.Answer.Facts, f => f.Value.Text == DemoOperations.SampleTokenSecret);

        var second = Assert.IsType<Outcome.Done>(await ws.RunAsync(await ws.CheckAsync(call, Ct), null, Ct));
        Assert.True(second.Repeated);
        Assert.Equal(first.Answer.Id, second.Answer.Id);
        Assert.DoesNotContain(DemoOperations.SampleTokenSecret, second.Answer.Json);
        Assert.DoesNotContain(second.Answer.Facts, f => f.Value.Text == DemoOperations.SampleTokenSecret);
    }

    [Fact]
    public async Task The_fixed_job_run_gives_a_run_that_goes_on()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("jobs.run", """{"job":"search-index","input":{"limit":500,"minScore":0.75,"types":["article"]}}""");
        var review = await ws.CheckAsync(call, Ct);
        Assert.NotEmpty(review.NotShown);
        Assert.Equal("dry run", review.Preview.State?.Text);
        var outcome = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.NotNull(outcome.Run);
        Assert.False(outcome.Repeated);
        Assert.Contains(outcome.Run!.Value.ToString(), outcome.Answer.Json);
    }

    [Fact]
    public async Task The_fixed_empty_title_is_refused_with_an_input_error()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var problem = await Assert.ThrowsAsync<DevToolsException>(() => ws.CheckAsync(new("changesets.create", """{"title":""}"""), Ct));
        Assert.Equal(Failure.Refused, problem.Failure);
        Assert.Contains(problem.Errors, e => e.Pointer == "/title");
    }

    [Fact]
    public async Task The_fixed_bad_base_revision_is_refused_at_the_run_with_an_input_error()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("entries.update", """{"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","locale":"en","set":{"heading":"Hello"},"baseRevision":999,"target":"shared"}""");
        var review = await ws.CheckAsync(call, Ct);
        var refused = Assert.IsType<Outcome.Refused>(await ws.RunAsync(review, null, Ct));
        Assert.Equal(Failure.Refused, refused.Problem.Failure);
        Assert.Contains(refused.Problem.Errors, e => e.Pointer == "/baseRevision");
    }

    [Fact]
    public async Task The_fixed_stale_publish_gives_Stale()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("changesets.publish", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","contentHash":"sha256:stale"}""");
        var review = await ws.CheckAsync(call, Ct);
        Assert.True(review.Destination is null);
        var outcome = Assert.IsType<Outcome.Stale>(await ws.RunAsync(review, null, Ct));
        Assert.Contains("changed", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_fixed_webhook_test_is_Unknown_and_then_Done()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("webhooks.test", """{"webhook":"webhook-0"}""");
        var review = await ws.CheckAsync(call, Ct);
        var first = Assert.IsType<Outcome.Unknown>(await ws.RunAsync(review, null, Ct));
        Assert.NotEmpty(first.Message);
        var second = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.False(second.Repeated);
        Assert.Contains("200", second.Answer.Json);
    }

    [Fact]
    public async Task The_fixed_schema_apply_check_gives_MayHaveRun()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var problem = await Assert.ThrowsAsync<DevToolsException>(() => ws.CheckAsync(new("schema.apply", """{"allowDestructive":true,"plan":"sha256:no-dry-run"}"""), Ct));
        Assert.True(problem.MayHaveRun);
    }

    [Theory]
    [InlineData("local", Consent.Enter)]
    [InlineData("staging", Consent.Click)]
    [InlineData("production", Consent.Name)]
    public async Task Each_environment_gives_its_kind_of_consent(string name, Consent consent)
    {
        var (_, workspace) = await OpenAsync(UrlOf(name));
        using var ws = workspace;
        var review = await ws.CheckAsync(new("changesets.create", """{"title":"Spring campaign"}"""), Ct);
        Assert.Equal(consent, review.Consent);
    }

    [Fact]
    public async Task A_destructive_operation_on_this_machine_asks_for_a_click()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var review = await ws.CheckAsync(new("system.reset", "{}"), Ct);
        Assert.Equal(Consent.Click, review.Consent);
    }

    [Fact]
    public async Task A_wrong_typed_name_sends_nothing_and_the_same_review_can_then_run()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Production);
        using var ws = workspace;
        var call = new OperationCall("changesets.create", """{"title":"Spring campaign"}""");
        var review = await ws.CheckAsync(call, Ct);
        Assert.Equal(Consent.Name, review.Consent);

        var refused = Assert.IsType<Outcome.Refused>(await ws.RunAsync(review, "staging", Ct));
        Assert.NotEmpty(refused.Problem.Message);

        var done = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, "production", Ct));
        Assert.False(done.Repeated);
    }

    [Fact]
    public async Task An_old_review_gives_Stale()
    {
        var at = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        using var ws = new DemoWorkspace(
            new EnvironmentRef("local", DemoEnvironments.Local, "example", true), "development", new DemoContent(200), new NoPace(), false, () => at);
        var call = new OperationCall("changesets.create", """{"title":"Spring campaign"}""");
        var review = await ws.CheckAsync(call, Ct);
        at = at.AddMinutes(11);
        var outcome = Assert.IsType<Outcome.Stale>(await ws.RunAsync(review, null, Ct));
        Assert.Contains("ten minutes", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_review_that_ended_cannot_run_again()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("changesets.create", """{"title":"Spring campaign"}""");
        var review = await ws.CheckAsync(call, Ct);
        Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        var again = Assert.IsType<Outcome.Refused>(await ws.RunAsync(review, null, Ct));
        Assert.Contains("ended", again.Problem.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Another_workspace_s_review_is_refused()
    {
        var (_, first) = await OpenAsync(DemoEnvironments.Local);
        using var one = first;
        var (_, second) = await OpenAsync(DemoEnvironments.Local);
        using var two = second;
        var review = await one.CheckAsync(new("changesets.create", """{"title":"Spring campaign"}"""), Ct);
        var refused = await Assert.ThrowsAsync<DevToolsException>(() => two.RunAsync(review, null, Ct));
        Assert.Equal(Failure.Refused, refused.Failure);
    }

    [Fact]
    public async Task A_completed_call_changes_only_the_demo_s_memory()
    {
        var (environments, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var article = environments.Content["article"];
        var title = article.Title(0);
        var call = new OperationCall("changesets.create", """{"title":"Spring campaign","description":"Landing page and articles"}""");
        var created = Assert.IsType<Outcome.Done>(await ws.RunAsync(await ws.CheckAsync(call, Ct), null, Ct));
        Assert.Equal(title, environments.Content["article"].Title(0));

        var update = await ws.CheckAsync(new("entries.update", $"{{\"entry\":\"{article.Id(0)}\",\"set\":{{\"heading\":\"Hello\"}},\"changeset\":\"cs-1001\"}}"), Ct);
        Assert.Equal("Spring campaign", update.Destination?.Title);

        var repeated = Assert.IsType<Outcome.Done>(await ws.RunAsync(await ws.CheckAsync(call, Ct), null, Ct));
        Assert.True(repeated.Repeated);
        Assert.Equal(created.Answer.Id, repeated.Answer.Id);
    }

    [Fact]
    public async Task FindAsync_finds_by_title_id_and_path_with_paging()
    {
        var (environments, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var article = environments.Content["article"];

        var byTitle = await ws.FindAsync(article.Title(0), null, null, Ct);
        Assert.Contains(byTitle.Entries, e => e.Entry.Id == article.Id(0));

        var byId = await ws.FindAsync(article.Id(0).ToString(), null, null, Ct);
        Assert.Equal(article.Id(0), byId.Entries[0].Entry.Id);

        var url = DemoOperations.UrlOf(article, 0)!;
        var byPath = await ws.FindAsync(new Uri(url).AbsolutePath, null, null, Ct);
        Assert.Contains(byPath.Entries, e => e.Entry.Id == article.Id(0));

        var first = await ws.FindAsync("the", "article", null, Ct);
        Assert.Equal(DemoOperations.PageSize, first.Entries.Count);
        Assert.NotNull(first.Next);
        var second = await ws.FindAsync("the", "article", first.Next, Ct);
        Assert.NotEmpty(second.Entries);
        Assert.Empty(first.Entries.Select(e => e.Entry.Id).Intersect(second.Entries.Select(e => e.Entry.Id)));
    }

    [Fact]
    public async Task Entries_and_records_have_actions()
    {
        var (environments, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var article = environments.Content["article"];
        var entry = await ws.GetAsync(article.Id(0), "en", Ct);
        Assert.Contains(entry.Actions, a => a is OperationAction action && action.Call.Operation == "entries.update");
        Assert.Contains(entry.Actions, a => a is OperationAction action && action.Call.Operation == "entries.publish");
        Assert.Contains(entry.Actions, a => a is OperationAction action && action.Call.Operation == "entries.delete");

        var changeset = await ws.RecordAsync("changesets", "cs-1005", Ct);
        Assert.Contains(changeset.Actions, a => a is OperationAction action && action.Call.Operation == "changesets.publish");
        var page = Assert.Single(changeset.Actions.OfType<PageAction>());
        Assert.EndsWith("example.com", page.Page.Host, StringComparison.Ordinal);
        Assert.Contains("cs-1005", page.Page.AbsolutePath, StringComparison.Ordinal);

        var job = await ws.RecordAsync("jobs", "job-2350", Ct);
        Assert.Contains(job.Actions, a => a is OperationAction action && action.Call.Operation == "jobs.run");
        var webhook = await ws.RecordAsync("webhooks", "webhook-0", Ct);
        Assert.Contains(webhook.Actions, a => a is OperationAction action && action.Call.Operation == "webhooks.test");
    }

    private sealed class WaitingPace : Pace
    {
        public bool Stop { get; set; }
        public override Task Wait(string what, string about, CancellationToken ct) =>
            what == "run" && !Stop ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
    }

    [Fact]
    public async Task Cancelling_a_run_gives_Unknown_and_the_review_can_try_again()
    {
        var pace = new WaitingPace();
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local, pace);
        using var ws = workspace;
        var review = await ws.CheckAsync(new("changesets.create", """{"title":"Spring campaign"}"""), Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = ws.RunAsync(review, null, cancel.Token);
        cancel.Cancel();
        var unknown = Assert.IsType<Outcome.Unknown>(await running);
        Assert.NotEmpty(unknown.Message);
        pace.Stop = true;
        var done = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.False(done.Repeated);
    }

    [Fact]
    public async Task Pace_can_hold_an_operation_answer()
    {
        var pace = new HeldPace();
        pace.Hold.Add("run");
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local, pace);
        using var ws = workspace;
        var review = await ws.CheckAsync(new("changesets.create", """{"title":"Spring campaign"}"""), Ct);
        var running = ws.RunAsync(review, null, Ct);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (pace.Held == 0)
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("The run never reached the pace.");
            }
            await Task.Delay(5, Ct);
        }
        Assert.False(running.IsCompleted);
        pace.Release("run");
        var outcome = Assert.IsType<Outcome.Done>(await running);
        Assert.False(outcome.Repeated);
    }
}
