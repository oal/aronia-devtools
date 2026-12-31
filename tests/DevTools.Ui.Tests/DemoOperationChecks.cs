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
        var list = await environments.ListAsync(null, Ct);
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

    private static Fact Fact(RecordDetail detail, string label) => Assert.Single(detail.Facts, f => f.Label == label);
    private static Section Section(RecordDetail detail, string key) => Assert.Single(detail.Sections, s => s.Key == key);
    private static string? Secret(RecordDetail detail) => detail.Facts.Where(f => f.Label == "secret").Select(f => f.Value.Text).SingleOrDefault();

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
        Assert.InRange(operations.Count, 12, 24);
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
        // An example can't name a file on this machine.
        Assert.All(operations.Where(o => o.Name != HostFiles.Upload), operation =>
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
        Assert.Equal("entries.find", find.Title);
        using (var findJson = JsonDocument.Parse(find.Json))
        {
            Assert.InRange(findJson.RootElement.GetProperty("items").GetArrayLength(), 1, 5);
        }
        Assert.IsType<RecordsSection>(Section(find, "items"));
        Assert.Contains(find.Actions, a => a is OperationAction action && action.Call.Operation == "entries.get");

        var article = environments.Content["article"];
        var get = await ws.ReadAsync(new("entries.get", $"{{\"entry\":\"{article.Id(0)}\",\"locale\":\"en\"}}"), Ct);
        Assert.Equal("entries.get", get.Title);
        Assert.Equal(article.Id(0).ToString(), Fact(get, "id").Value.Text);
        Assert.IsType<RecordsSection>(Section(get, "fields"));
        Assert.Contains(get.Actions, a => a is OperationAction action && action.Call.Operation == "entries.update");

        var stats = await ws.ReadAsync(new("statistics.pages", """{"site":"main","days":7}"""), Ct);
        Assert.Equal("statistics.pages", stats.Title);
        using (var statsJson = JsonDocument.Parse(stats.Json))
        {
            Assert.Equal(7, statsJson.RootElement.GetProperty("items")[0].GetProperty("viewSeries").GetArrayLength());
        }
        Assert.IsType<RecordsSection>(Section(stats, "items"));
        Assert.IsType<RecordsSection>(Section(stats, "counts"));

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
        Assert.Equal("The shared draft", shared.Destination?.Title);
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
        Assert.Equal("changesets.create", review.Preview.Title);
        Assert.Equal("cs-1001", Fact(review.Preview, "id").Value.Text);
        Assert.IsType<RecordsSection>(Section(review.Preview, "owner"));

        var outcome = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.False(outcome.Repeated);
        Assert.Null(outcome.Run);
        Assert.Equal("changesets.create", outcome.Answer.Title);
        Assert.Equal("Spring campaign", (await ws.ChangesetAsync(Guid.Parse(Fact(outcome.Answer, "id").Value.Text!), Ct)).Title);
        Assert.Equal("Spring campaign", Fact(outcome.Answer, "title").Value.Text);
        Assert.Equal("open", Fact(outcome.Answer, "state").Value.Text);
    }

    [Fact]
    public async Task The_fixed_token_create_gives_a_secret_and_a_new_review_gives_a_new_one()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("tokens.create", """{"name":"Import script","scopes":["content:read","content:write"],"expiresAt":"2027-06-01T00:00:00Z"}""");

        var review = await ws.CheckAsync(call, Ct);
        Assert.Equal("tokens.create", review.Preview.Title);
        Assert.Equal(DemoOperations.DryRunSecret, Secret(review.Preview));
        Assert.Equal("The secret or link in this dry run never works. The real one is shown once, when the call is done.", Assert.Single(review.NotShown));

        var first = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.False(first.Repeated);
        Assert.Equal("tokens.create", first.Answer.Title);
        var firstSecret = Secret(first.Answer);
        Assert.NotNull(firstSecret);
        Assert.StartsWith("aru_", firstSecret, StringComparison.Ordinal);
        var token = Assert.IsType<RecordsSection>(Section(first.Answer, "token"));
        Assert.Contains(token.Records, r => r.Cells[0].Text == "name" && r.Cells[1].Text == "Import script");

        var second = Assert.IsType<Outcome.Done>(await ws.RunAsync(await ws.CheckAsync(call, Ct), null, Ct));
        Assert.False(second.Repeated);
        var secondSecret = Secret(second.Answer);
        Assert.NotNull(secondSecret);
        Assert.NotEqual(firstSecret, secondSecret);
    }

    [Fact]
    public async Task The_fixed_lost_answer_token_is_Unknown_and_then_Done_without_the_secret()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("tokens.create", """{"name":"Lost answer"}""");
        var review = await ws.CheckAsync(call, Ct);

        var first = Assert.IsType<Outcome.Unknown>(await ws.RunAsync(review, null, Ct));
        Assert.NotEmpty(first.Message);

        var second = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.True(second.Repeated);
        Assert.Equal("tokens.create", second.Answer.Title);
        Assert.Null(Secret(second.Answer));
        Assert.DoesNotContain(DemoOperations.DryRunSecret, second.Answer.Json);
        Assert.Contains("Lost answer", second.Answer.Json);
        Assert.IsType<RecordsSection>(Section(second.Answer, "token"));

        var third = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.Same(second, third);
        Assert.Same(second.Answer, third.Answer);
    }

    [Fact]
    public async Task The_fixed_job_run_gives_a_run_that_goes_on()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("jobs.run", """{"job":"search-index","input":{"limit":500,"minScore":0.75,"types":["article"]}}""");
        var review = await ws.CheckAsync(call, Ct);
        Assert.Equal("jobs.run", review.Preview.Title);
        Assert.Equal("The dry run only shows that the job can be queued, and not what the job will do.", Assert.Single(review.NotShown));
        Assert.Equal("search-index", Fact(review.Preview, "job").Value.Text);
        Assert.IsType<RecordsSection>(Section(review.Preview, "actor"));
        var input = Assert.IsType<RecordsSection>(Section(review.Preview, "input"));
        Assert.Contains(input.Records, r => r.Cells[0].Text == "limit" && r.Cells[1].Text == "500");
        Assert.Contains(input.Records, r => r.Cells[0].Text == "minScore" && r.Cells[1].Text == "0.75");

        var outcome = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.NotNull(outcome.Run);
        Assert.False(outcome.Repeated);
        Assert.Equal("jobs.run", outcome.Answer.Title);
        Assert.Equal(outcome.Run.Value.ToString(), Fact(outcome.Answer, "id").Value.Text);
        Assert.Equal("search-index", Fact(outcome.Answer, "job").Value.Text);
        Assert.Equal("queued", Fact(outcome.Answer, "state").Value.Text);
        Assert.Equal("manual", Fact(outcome.Answer, "trigger").Value.Text);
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
        Assert.Same(refused, await ws.RunAsync(review, null, Ct));
    }

    [Fact]
    public async Task The_fixed_stale_publish_gives_Stale()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("changesets.publish", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","contentHash":"sha256:stale"}""");
        var review = await ws.CheckAsync(call, Ct);
        Assert.True(review.Destination is null);
        Assert.Equal("changesets.publish", review.Preview.Title);
        Assert.Equal("yes", Fact(review.Preview, "dryRun").Value.Text);
        var outcome = Assert.IsType<Outcome.Stale>(await ws.RunAsync(review, null, Ct));
        Assert.Contains("changed", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Same(outcome, await ws.RunAsync(review, null, Ct));
    }

    [Fact]
    public async Task The_fixed_webhook_test_is_Done()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("webhooks.test", """{"webhook":"webhook-0"}""");
        var review = await ws.CheckAsync(call, Ct);
        Assert.Equal("webhooks.test", review.Preview.Title);
        Assert.Equal("webhook.test", Fact(review.Preview, "type").Value.Text);
        Assert.Equal("succeeded", Fact(review.Preview, "state").Value.Text);

        var outcome = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.False(outcome.Repeated);
        Assert.Equal("webhooks.test", outcome.Answer.Title);
        Assert.Empty(outcome.Answer.Sections);
        Assert.Equal("succeeded", Fact(outcome.Answer, "state").Value.Text);
        Assert.Equal("200", Fact(outcome.Answer, "lastStatus").Value.Text);
        Assert.Equal("webhook.test", Fact(outcome.Answer, "type").Value.Text);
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
        Assert.Contains("Nothing was sent", refused.Problem.Message, StringComparison.Ordinal);

        var done = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, "production", Ct));
        Assert.False(done.Repeated);
    }

    [Fact]
    public async Task An_old_review_gives_Stale_and_the_same_outcome_afterwards()
    {
        var at = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        using var ws = new DemoWorkspace(
            new EnvironmentRef("local", DemoEnvironments.Local, "example", true), "development", new DemoContent(200), new NoPace(), false, () => at);
        var call = new OperationCall("changesets.create", """{"title":"Spring campaign"}""");
        var review = await ws.CheckAsync(call, Ct);
        at = at.AddMinutes(11);
        var outcome = Assert.IsType<Outcome.Stale>(await ws.RunAsync(review, null, Ct));
        Assert.Contains("too old", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Same(outcome, await ws.RunAsync(review, null, Ct));
    }

    [Fact]
    public async Task A_review_that_ended_gives_the_same_outcome_again()
    {
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var call = new OperationCall("changesets.create", """{"title":"Spring campaign"}""");
        var review = await ws.CheckAsync(call, Ct);
        var first = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        var again = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.Same(first, again);
        Assert.Same(first.Answer, again.Answer);
    }

    [Fact]
    public async Task Another_workspace_s_review_throws_ArgumentException()
    {
        var (_, first) = await OpenAsync(DemoEnvironments.Local);
        using var one = first;
        var (_, second) = await OpenAsync(DemoEnvironments.Local);
        using var two = second;
        var review = await one.CheckAsync(new("changesets.create", """{"title":"Spring campaign"}"""), Ct);
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => two.RunAsync(review, null, Ct));
        Assert.Equal("review", refused.ParamName);
    }

    [Fact]
    public async Task Answers_are_drawn_like_the_host_answers()
    {
        var (environments, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var article = environments.Content["article"];

        var updateCall = new OperationCall("entries.update", $"{{\"entry\":\"{article.Id(0)}\",\"set\":{{\"heading\":\"Hello\"}},\"target\":\"shared\"}}");
        var updateReview = await ws.CheckAsync(updateCall, Ct);
        Assert.Equal("entries.update", updateReview.Preview.Title);
        Assert.Equal("yes", Fact(updateReview.Preview, "dryRun").Value.Text);
        Assert.Equal(["changes", "entry", "target", "draft", "links", "undo"], updateReview.Preview.Sections.Select(s => s.Key));
        var updateChanges = Assert.IsType<ChangesSection>(Section(updateReview.Preview, "changes"));
        Assert.Contains(updateChanges.Changes, c => c.Fields.Any(f => f.Key == "heading" && f.Draft == "Hello"));
        var updateDone = Assert.IsType<Outcome.Done>(await ws.RunAsync(updateReview, null, Ct));
        Assert.Equal("no", Fact(updateDone.Answer, "dryRun").Value.Text);
        Assert.Equal("no", Fact(updateDone.Answer, "unchanged").Value.Text);

        var deleteCall = new OperationCall("entries.delete", $"{{\"entry\":\"{article.Id(0)}\",\"target\":\"shared\"}}");
        var deleteReview = await ws.CheckAsync(deleteCall, Ct);
        Assert.Equal(["changes", "entry", "target", "links", "undo"], deleteReview.Preview.Sections.Select(s => s.Key));
        Assert.Equal("No changes.", Section(deleteReview.Preview, "changes").Note);
        var deleteDone = Assert.IsType<Outcome.Done>(await ws.RunAsync(deleteReview, null, Ct));
        Assert.Equal("entries.delete", deleteDone.Answer.Title);
        Assert.Equal("no", Fact(deleteDone.Answer, "dryRun").Value.Text);
        using var deleteJson = JsonDocument.Parse(deleteDone.Answer.Json);
        Assert.Equal("unpublished", deleteJson.RootElement.GetProperty("entry").GetProperty("sys").GetProperty("status").GetString());

        var publishReview = await ws.CheckAsync(new("changesets.publish", """{"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","contentHash":"sha256:0f1e2d"}"""), Ct);
        Assert.Equal(["changeset", "entries"], publishReview.Preview.Sections.Select(s => s.Key));
        var changeset = Assert.IsType<RecordsSection>(Section(publishReview.Preview, "changeset"));
        Assert.Contains(changeset.Records, r => r.Cells[0].Text == "title" && r.Cells[1].Text == "Spring campaign");
        var entries = Assert.IsType<RecordsSection>(Section(publishReview.Preview, "entries"));
        Assert.Equal(["entry", "type", "published", "lifecycle", "routes"], entries.Columns.Select(c => c.Key));
        Assert.Equal(2, entries.Records.Count);
    }

    [Fact]
    public async Task A_completed_call_changes_only_the_demo_s_memory()
    {
        var (environments, workspace) = await OpenAsync(DemoEnvironments.Local);
        using var ws = workspace;
        var article = environments.Content["article"];
        var title = article.Title(0);
        var call = new OperationCall("changesets.create", """{"title":"Spring campaign","description":"Landing page and articles"}""");
        var first = Assert.IsType<Outcome.Done>(await ws.RunAsync(await ws.CheckAsync(call, Ct), null, Ct));
        var made = Fact(first.Answer, "id").Value.Text;
        Assert.Equal(title, environments.Content["article"].Title(0));

        var update = await ws.CheckAsync(new("entries.update", $"{{\"entry\":\"{article.Id(0)}\",\"set\":{{\"heading\":\"Hello\"}},\"changeset\":\"{made}\"}}"), Ct);
        Assert.Equal("Spring campaign", update.Destination?.Title);

        var second = Assert.IsType<Outcome.Done>(await ws.RunAsync(await ws.CheckAsync(call, Ct), null, Ct));
        Assert.False(second.Repeated);
        Assert.NotEqual(Fact(first.Answer, "id").Value.Text, Fact(second.Answer, "id").Value.Text);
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
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stop { get; set; }
        public override Task Wait(string what, string about, CancellationToken ct)
        {
            if (what != "run" || Stop)
            {
                return Task.CompletedTask;
            }
            Entered.TrySetResult();
            return Task.Delay(Timeout.Infinite, ct);
        }
    }

    [Fact]
    public async Task Cancelling_after_sending_gives_Unknown_and_the_same_review_goes_on()
    {
        var pace = new WaitingPace();
        var (_, workspace) = await OpenAsync(DemoEnvironments.Local, pace);
        using var ws = workspace;
        var review = await ws.CheckAsync(new("changesets.create", """{"title":"Spring campaign"}"""), Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = ws.RunAsync(review, null, cancel.Token);
        await pace.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        cancel.Cancel();
        var unknown = Assert.IsType<Outcome.Unknown>(await running);
        Assert.NotEmpty(unknown.Message);
        pace.Stop = true;
        var done = Assert.IsType<Outcome.Done>(await ws.RunAsync(review, null, Ct));
        Assert.True(done.Repeated);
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
