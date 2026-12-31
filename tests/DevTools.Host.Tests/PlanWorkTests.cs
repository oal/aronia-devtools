#pragma warning disable xUnit1051
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

public sealed partial class PlanWorkTests : IAsyncDisposable
{
    private const string Meta = "\"environment\":{\"name\":\"local\",\"kind\":\"development\"}";
    private const string NoChange = """{"changeset":null,"steps":[{"index":0,"action":"create","entry":"e0","outcome":"unchanged"}],"published":false,"dryRun":true,"run":null,"warnings":[]}""";
    private const string Changes = """{"changeset":"c1","steps":[{"index":0,"action":"create","entry":"e0","outcome":"unchanged"},{"index":1,"action":"set","entry":"e1","outcome":"updated"}],"published":true,"dryRun":true,"run":null,"warnings":[]}""";
    private const string Valid = """{"valid":true,"problems":[],"problemCount":0,"notChecked":[],"warnings":[],"warningCount":0,"unresolvedKeys":[],"unresolvedKeyCount":0}""";
    private static readonly OperationCall ResetCall = new("system.reset", "{}");

    private readonly FakeProject _fake = new("plain");
    private readonly Host _host;
    private readonly Project _project;
    private readonly string _copies, _seed;
    private readonly List<WorkStep> _steps = [];
    private readonly PlanWork _work;
    private TimeSpan _wall, _steady;
    private Action<int>? _moved;

    public PlanWorkTests()
    {
        _host = new Host(_fake.Folder);
        _copies = Directory.CreateDirectory(Path.Combine(_fake.Root, "copies")).FullName;
        _seed = Path.Combine(ProjectReader.RealPath(_fake.Project.Folder), "seed", "plan.yaml");
        Put("plan.yaml", "version: 1\nsteps: []\n");
        _project = _fake.Project with { Seed = _seed };
        _fake.Runner.Trust(_project);
        _work = new PlanWork(_fake.Runner, new PlanCopy.Rules { Root = _copies })
        {
            Now = () => DateTimeOffset.UnixEpoch + _wall, Elapsed = () => _steady, Moved = i => _moved?.Invoke(i),
        };
    }

    public async ValueTask DisposeAsync()
    {
        await _fake.DisposeAsync();
    }

    // The parts.

    private sealed class ResetReview : Review;

    /// <summary>The open environment. It notes the reset between the calls of the CLI.</summary>
    private sealed class Host(string folder) : IWorkspace
    {
        public ResetReview? Review { get; private set; }
        public Queue<Func<CancellationToken, Outcome>> Outcomes { get; } = [];
        public Exception? CheckFails { get; set; }
        public EnvironmentRef Environment { get; set; } = new("local", new("http://localhost:5180/"), null, true);
        public string EnvironmentKind { get; set; } = "development";
        public Task<Review> CheckAsync(OperationCall call, CancellationToken ct)
        {
            Assert.Equal(ResetCall, call);
            Note("reset-check");
            return CheckFails is { } e ? Task.FromException<Review>(e) : Task.FromResult<Review>(Review = new ResetReview
            {
                Environment = Environment, EnvironmentKind = EnvironmentKind, Call = call, Consent = Consent.Click, Until = DateTimeOffset.MaxValue,
                Operation = new Operation(call.Operation, "Deletes.", Effect.Destructive, []) { Destructive = true }, Preview = Answers.Read("system.reset", """{"entries":7,"dryRun":true}"""),
            });
        }
        public Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress = null)
        {
            Assert.Same(Review, review);
            Note("reset");
            return Task.FromResult(Outcomes.Count > 0 ? Outcomes.Dequeue()(ct) : new Outcome.Done(Answers.Read("system.reset", """{"entries":7,"dryRun":false}""")));
        }
        private void Note(string call) => File.AppendAllText(Path.Combine(folder, "calls"), $"[\"{call}\"]\n");
        /// <summary>The hashes of what it has, and what it is asked for.</summary>
        public HashSet<string> Files { get; } = [];
        public List<string> AskedFor { get; } = [];
        public string? ActorId { get; set; } = "p1";
        public Task<HostFile?> FindFileAsync(string sha256, CancellationToken ct)
        {
            lock (AskedFor) { AskedFor.Add(sha256); }
            return Task.FromResult(Files.Contains(sha256) ? new HostFile(sha256, "a", "image/png", 1) : null);
        }
        public string HostVersion => "";
        public string Actor { get; set; } = "Kari (aronia-cli)";
        public IReadOnlyList<string> Locales => [];
        public IReadOnlyList<TypeInfo> Types => [];
        public IReadOnlyList<Site> Sites => [];
        public (int Requests, double LastMilliseconds) Traffic => default;
        public Task<ITable> OpenAsync(string type, string? locale, CancellationToken ct, Guid? changeset = null) => throw new NotSupportedException();
        public Task RefreshAsync(ITable table, CancellationToken ct) => throw new NotSupportedException();
        public Task<EntryDetail> GetAsync(Guid id, string? locale, CancellationToken ct, Guid? changeset = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<Incoming>> ReferencesAsync(Guid id, CancellationToken ct, Guid? changeset = null) => throw new NotSupportedException();
        public Task<IReadOnlyList<HistoryItem>> HistoryAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<FoundEntries> FindAsync(string text, string? type, string? after, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Operation>> OperationsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Operation> OperationAsync(OperationCall call, CancellationToken ct) => throw new NotSupportedException();
        /// <summary>What the host says when it is asked whether it still is the one that was opened.</summary>
        public Exception? Asked { get; set; }
        public Task<RecordDetail> ReadAsync(OperationCall call, CancellationToken ct)
        {
            Assert.Equal(new OperationCall("system.hasEntries", "{}"), call);
            return Asked is { } e ? Task.FromException<RecordDetail>(e) : Task.FromResult(Answers.Read(call.Operation, """{"hasEntries":true}"""));
        }
        public void Dispose() { }
    }

    private sealed class Steps(List<WorkStep> into, Action<WorkStep>? then = null) : IProgress<WorkStep>
    {
        public void Report(WorkStep value)
        {
            into.Add(value);
            then?.Invoke(value);
        }
    }

    private string Put(string name, string text)
    {
        var path = Path.Combine(Path.GetDirectoryName(_seed)!, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private void Says(string name, string answer) => File.WriteAllText(Path.Combine(_fake.Folder, name + ".json"), answer);
    private void Answered(string name, string data, string meta = "") => Says(name, "{\"ok\":true,\"data\":" + data + ",\"meta\":{" + Meta + meta + "}}");
    private void Fails(string name, string code, string reason, string message = "No.", string details = "{}", string meta = Meta) =>
        Says(name, $$$"""{"ok":false,"error":{"code":"{{{code}}}","reason":"{{{reason}}}","message":"{{{message}}}","hint":null,"details":{{{details}}}},"meta":{""" + meta + "}}");
    private void Exports(string name, string text)
    {
        var path = Path.Combine(_fake.Folder, "export", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private List<string[]> Calls() => !_fake.Has("calls") ? [] : [.. File.ReadLines(Path.Combine(_fake.Folder, "calls")).Select(l => JsonDocument.Parse(l).RootElement.EnumerateArray().Select(a => a.GetString()!).ToArray())];
    private string Order() => string.Join(" ", Calls().Select(c => c[0]));
    private static string Key(string[] call) => call[Array.IndexOf(call, "--idempotency-key") + 1];
    private static string? Token(string[] call) => Array.IndexOf(call, "--confirm") is > 0 and var at ? call[at + 1] : null;

    private Task<Review> CheckAsync(ProjectWork work, CancellationToken ct = default) => _work.CheckAsync(_project, _host, work, work == ProjectWork.ApplyPlan ? _seed : null, ct);
    private Task<Outcome> RunAsync(Review review, CancellationToken ct = default, Action<WorkStep>? then = null) => _work.RunAsync(review, null, ct, new Steps(_steps, then));
    private async Task<Review> TriedAsync(string data = Changes, string meta = "")
    {
        Answered("try", data, meta);
        return await CheckAsync(ProjectWork.ApplyPlan);
    }
    private async Task<Review> ToResetAsync()
    {
        Answered("check", Valid);
        return await CheckAsync(ProjectWork.Reset);
    }

    /// <summary>The seed's folder, byte for byte, with times.</summary>
    private Dictionary<string, string> Folder() => Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(_seed)!, "*", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = true })
        .ToDictionary(f => f, f => File.Exists(f) ? Convert.ToHexString(File.ReadAllBytes(f)) + File.GetLastWriteTimeUtc(f).Ticks : "");

    private Task NothingLeftAsync() => _fake.UntilAsync(() => Directory.GetFileSystemEntries(_copies).Length == 0);

    // Where it is offered.

    [Theory]
    [InlineData("development", "http://localhost:5180/", null)]
    [InlineData("test", "http://127.0.0.1:5180/", null)]
    [InlineData("production", "http://localhost:5180/", "The host says that it is production")]
    [InlineData("staging", "http://localhost:5180/", "The host says that it is staging")]
    [InlineData("Development", "http://localhost:5180/", "The host says that it is Development")]
    [InlineData("development", "https://dev.example.com/", "isn't on this machine")]
    public void The_host_s_own_word_and_its_address_decide(string kind, string address, string? why)
    {
        _host.EnvironmentKind = kind;
        _host.Environment = _host.Environment with { Url = new(address) };
        var project = _project with { Environments = [new("local", new(address), null, true)] };
        Assert.Null(PlanWork.WhyNot(project, _host, ProjectWork.ApplyPlan));
        foreach (var work in new[] { ProjectWork.Reset, ProjectWork.WriteSeed })
        {
            var said = PlanWork.WhyNot(project, _host, work);
            if (why is null) { Assert.Null(said); } else { Assert.Contains(why, said, StringComparison.Ordinal); }
        }
    }

    [Fact]
    public async Task Everything_else_that_is_missing_has_a_sentence()
    {
        string? Why(Project project, IWorkspace? workspace = null, ProjectWork work = ProjectWork.ApplyPlan) => PlanWork.WhyNot(project, workspace, work);
        Assert.Equal("None here.", Why(_project with { Tool = null, ToolProblem = new(Failure.NotFound, "None here.") }, _host));
        Assert.Equal("The environment isn't open.", Why(_project));
        Assert.Contains("isn't one of the project's", Why(_project with { Environments = [new("local", new("http://localhost:9/"), null, false)] }, _host), StringComparison.Ordinal);
        Assert.Contains("isn't the project's local one", Why(_project with { Environments = [new("local", new("http://localhost:9/"), null, false)] }, _host, ProjectWork.Reset), StringComparison.Ordinal);
        Assert.Contains("no local environment", Why(_project with { Environments = [new("here", _host.Environment.Url, null, false)] }, _host, ProjectWork.Reset), StringComparison.Ordinal);
        Assert.Null(Why(_project with { Seed = null }, _host));
        foreach (var work in new[] { ProjectWork.Reset, ProjectWork.WriteSeed })
        {
            Assert.Contains("has no seed", Why(_project with { Seed = null }, _host, work), StringComparison.Ordinal);
        }
        _host.EnvironmentKind = "production";
        await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.Reset));
        Assert.Empty(Calls());
        Assert.Empty(Directory.GetFileSystemEntries(_copies));
    }

    // Applying a plan.

    [Fact]
    public async Task What_was_tried_is_what_is_applied_from_a_copy_and_only_once()
    {
        var review = await TriedAsync();
        Assert.Equal((ProjectWork.ApplyPlan, Consent.Enter, null, null), (review.Work!.Value, review.Consent, review.NothingToDo, review.WritesTo));
        Assert.Empty(review.NotShown);
        var steps = PlaceSample.Section<RecordsSection>(review.Preview, "steps");
        Assert.Equal(["updated", "unchanged"], steps.Records.Select(r => r.Cells[steps.Columns.ToList().FindIndex(c => c.Key == "outcome")].Text));
        Assert.Equal("1 updated, 1 unchanged", steps.Note);
        Assert.Equal("try", Order());
        var copy = Calls()[0][2];
        Assert.False(PlanCopy.Inside(copy, _project.Folder));

        var run = Guid.NewGuid();
        Answered("apply", $$"""{"changeset":null,"steps":[],"published":false,"dryRun":false,"run":{"id":"{{run}}","state":"queued"},"warnings":[]}""");
        var done = Assert.IsType<Outcome.Done>(await RunAsync(review));
        Assert.Equal(run, done.Run);
        Assert.Same(done, await RunAsync(review));
        Assert.Equal("try apply", Order());
        var call = Calls()[1];
        Assert.Equal(copy, call[2]);
        Assert.True(Guid.TryParse(Key(call), out _));
        Assert.Null(Token(call));
        Assert.Contains("Stopping only stops the waiting", _steps[^1].IfStopped, StringComparison.Ordinal);
        _work.Leave(review);
        _work.Leave(review);
        await NothingLeftAsync();
        Assert.Same(done, await RunAsync(review));
    }

    [Fact]
    public async Task A_review_from_elsewhere_or_that_was_left_runs_nothing()
    {
        var review = await TriedAsync();
        var other = new PlanWork(_fake.Runner, new PlanCopy.Rules { Root = _copies });
        await Assert.ThrowsAsync<ArgumentException>(() => other.RunAsync(review, null, default, null));
        await Assert.ThrowsAsync<ArgumentException>(() => _work.RunAsync(new ResetReview { Environment = review.Environment, EnvironmentKind = "development", Operation = review.Operation, Call = review.Call, Preview = review.Preview, Consent = Consent.Enter, Until = review.Until }, null, default, null));
        other.Leave(review);
        Assert.Single(Directory.GetFileSystemEntries(_copies));
        _work.Leave(review);
        Assert.IsType<Outcome.Stale>(await RunAsync(review));
        await NothingLeftAsync();
        Assert.Equal("try", Order());
    }

    [Fact]
    public async Task A_plan_that_changes_nothing_has_no_real_call()
    {
        var review = await TriedAsync(NoChange);
        Assert.Equal("This plan changes nothing", review.NothingToDo);
        Assert.IsType<Outcome.Refused>(await RunAsync(review));
        Assert.Equal("try", Order());
    }

    [Theory]
    [InlineData("deleted", Consent.Click)]
    [InlineData("unpublished", Consent.Click)]
    [InlineData("somethingNew", Consent.Click)]
    [InlineData("moved", Consent.Enter)]
    public async Task A_plan_that_deletes_takes_a_click(string outcome, Consent consent) =>
        Assert.Equal(consent, (await TriedAsync(Changes.Replace("updated", outcome, StringComparison.Ordinal))).Consent);

    /// <summary>The tone is what gives them a colour.</summary>
    [Fact]
    public async Task What_deletes_or_isn_t_known_stands_first_and_asks_for_attention()
    {
        var steps = new[] { "unchanged", "created", "deleted", "updated", "unpublished", "moved", "somethingNew" };
        var review = await TriedAsync($$"""{"steps":[{{string.Join(",", steps.Select((o, i) => $$"""{"index":{{i}},"action":"set","entry":"e{{i}}","outcome":"{{o}}"}"""))}}],"published":true,"dryRun":true,"run":null,"warnings":[]}""");
        var section = PlaceSample.Section<RecordsSection>(review.Preview, "steps");
        var at = section.Columns.ToList().FindIndex(c => c.Key == "outcome");
        Assert.Equal([("deleted", Tone.Attention), ("unpublished", Tone.Attention), ("somethingNew", Tone.Attention), ("created", Tone.Plain), ("updated", Tone.Plain), ("moved", Tone.Plain), ("unchanged", Tone.Quiet)],
            section.Records.Select(s => (s.Cells[at].Text!, s.Cells[at].Tone)));
    }

    [Fact]
    public async Task A_step_shows_its_entrys_name_first_when_the_host_gives_it()
    {
        var review = await TriedAsync("""{"steps":[{"index":0,"action":"create","entry":"e0","outcome":"unchanged","type":"author","key":null,"title":null},{"index":1,"action":"create","entry":"e1","outcome":"updated","type":"article","key":"hello","title":"Hello"}],"published":true,"dryRun":true,"run":null,"warnings":[]}""");
        var section = PlaceSample.Section<RecordsSection>(review.Preview, "steps");
        Assert.Equal(["title", "outcome", "type", "key", "action", "entry", "index"], section.Columns.Select(c => c.Key));
        Assert.Equal(["Hello", "updated", "article", "hello", "create", "e1", "1"], section.Records[0].Cells.Select(c => c.Text));
        Assert.Equal([null, "unchanged", "author", null, "create", "e0", "0"], section.Records[1].Cells.Select(c => c.Text));

        var older = PlaceSample.Section<RecordsSection>((await TriedAsync()).Preview, "steps");
        Assert.Equal(["index", "action", "entry", "outcome"], older.Columns.Select(c => c.Key));
    }

    /// <summary>The window may have another token than the CLI's, or the CLI another person's since the environment was opened.</summary>
    [Theory]
    [InlineData(ProjectWork.ApplyPlan)]
    [InlineData(ProjectWork.Reset)]
    [InlineData(ProjectWork.WriteSeed)]
    public async Task It_says_when_the_CLI_is_signed_in_as_someone_else(ProjectWork work)
    {
        foreach (var (name, data) in new[] { ("try", Changes), ("check", Valid), ("export", "{}") }) { Answered(name, data, ",\"actor\":\"Kari (aronia-cli)\""); }
        Assert.DoesNotContain((await CheckAsync(work)).NotShown, s => s.Contains("signed in", StringComparison.Ordinal));
        _host.Actor = "Kari (aronia-cli), an agent";
        Assert.DoesNotContain((await CheckAsync(work)).NotShown, s => s.Contains("signed in", StringComparison.Ordinal));
        _host.Actor = "Ola (aronia-cli)";
        if (work == ProjectWork.Reset)
        {
            var refused = await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(work));
            Assert.Equal(Failure.Refused, refused.Failure);
            Assert.StartsWith("The project's CLI is signed in as Kari (aronia-cli), and this window as Ola (aronia-cli).", refused.Message, StringComparison.Ordinal);
            return;
        }
        Assert.Contains("The project's CLI is signed in as Kari (aronia-cli), and this window as Ola (aronia-cli). The CLI's rights count for the plan.", (await CheckAsync(work)).NotShown);
    }

    [Theory]
    [InlineData("{ $asset: \"@files/one.jpg\" }", true)]
    [InlineData("\"$blob\" : \"@files/one.jpg\"", true)]
    [InlineData("$asset: '@files/one.jpg'", true)]
    [InlineData("$asset: @files/one.jpg", true)]
    [InlineData("{ \"$blob\": { \"sha256\": \"ab\" } }", false)]
    [InlineData("$markdown: \"@texts/one.md\"", false)]
    public async Task A_plan_with_files_says_that_they_were_uploaded(string text, bool files)
    {
        Put("plan.yaml", text);
        Assert.Equal(files ? 1 : 0, (await TriedAsync()).NotShown.Count(s => s.Contains("uploaded", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_plan_too_large_to_try_is_checked_and_takes_a_click(bool agent)
    {
        Put("plan.yaml", "$asset: \"@files/one.jpg\"");
        if (agent)
        {
            Answered("try", """{"changeset":null,"steps":[],"published":false,"dryRun":true,"run":null,"warnings":[{"code":"notDryRun","message":"x","count":900}]}""", ",\"confirmToken\":\"arc_1\"");
        }
        else
        {
            Fails("try", "usage", "notSupported");
        }
        Answered("check", Valid.Replace("\"notChecked\":[]", "\"notChecked\":[\"the tree\"]", StringComparison.Ordinal));
        var review = await CheckAsync(ProjectWork.ApplyPlan);
        Assert.Equal(["The plan is too large to try. Its form was checked, and not what it does to the content.", "The plan names files. Those that the host didn't have were uploaded for this check, and stay there."], review.NotShown);
        Assert.Equal(Consent.Click, review.Consent);
        Assert.Null(review.NothingToDo);
        Assert.Equal("Not checked", PlaceSample.Section<RecordsSection>(review.Preview, "notChecked").Title);
        Answered("apply", Changes);
        Assert.IsType<Outcome.Done>(await RunAsync(review));
        Assert.Equal("try check apply", Order());
        Assert.Equal(agent ? "arc_1" : null, Token(Calls()[^1]));
    }

    [Fact]
    public async Task Errors_are_thrown_with_their_places_and_the_project_s_paths()
    {
        Fails("try", "usage", "notSupported");
        Answered("check", """{"valid":false,"problems":[{"step":3,"path":"/steps/3/fields/heading","message":"Too long","publishOnly":false}],"problemCount":120,"unresolvedKeys":[]}""");
        var problem = await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.ApplyPlan));
        Assert.Equal([new InputError("/steps/3/fields/heading", "Too long")], problem.Errors);
        Assert.Contains("120 errors", problem.Message, StringComparison.Ordinal);

        Fails("try", "validation", "fieldInvalid", "Wrong in {plan}.", """{"errors":[{"pointer":"/plan/steps/1/key","message":"Bad"},{"pointer":"/plan","message":"All"}]}""");
        problem = await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.ApplyPlan));
        Assert.Equal([new InputError("/steps/1/key", "Bad"), new InputError("", "All")], problem.Errors);
        Assert.Equal($"Wrong in {_seed}.", problem.Message);

        Says("try", "");
        problem = await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.ApplyPlan));
        Assert.Contains("The CLI broke", problem.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_copies, problem.Message, StringComparison.Ordinal);

        Fails("try", "usage", "unknownOption", meta: "");
        problem = await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.ApplyPlan));
        Assert.Equal(("The project's aronia CLI is too old for this.", "dotnet tool update --local aronia.cli"), (problem.Message, problem.Hint));
        await NothingLeftAsync();
    }

    [Fact]
    public async Task Another_host_at_the_same_address_ends_it()
    {
        Says("try", "{\"ok\":true,\"data\":" + Changes + ",\"meta\":{" + Meta.Replace("development", "staging", StringComparison.Ordinal) + "}}");
        Assert.Contains("Another host answers", (await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.ApplyPlan))).Message, StringComparison.Ordinal);
        // A failure from before the host was asked has no kind, and is said as it is.
        Fails("try", "unavailable", "unreachable", "Can't reach it.", meta: Meta.Replace("\"development\"", "null", StringComparison.Ordinal));
        Assert.Equal("Can't reach it.", (await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.ApplyPlan))).Message);
    }

    [Fact]
    public async Task Only_a_plan_in_the_project_is_taken()
    {
        var outside = Path.Combine(_fake.Root, "plan.yaml");
        File.WriteAllText(outside, "");
        File.CreateSymbolicLink(Path.Combine(_project.Folder, "link.yaml"), outside);
        foreach (var plan in new[] { outside, Path.Combine(_project.Folder, "..", "plan.yaml"), Path.Combine(_project.Folder, "link.yaml"), "seed/plan.yaml" })
        {
            await Assert.ThrowsAsync<DevToolsException>(() => _work.CheckAsync(_project, _host, ProjectWork.ApplyPlan, plan, default));
        }
        Assert.Empty(Calls());
        // The project's own seed may be elsewhere.
        Answered("try", Changes);
        await _work.CheckAsync(_project with { Seed = ProjectReader.RealPath(outside) }, _host, ProjectWork.ApplyPlan, outside, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Files_that_changed_or_an_old_review_are_stale(bool old)
    {
        var review = await TriedAsync();
        if (old) { _steady = TimeSpan.FromMinutes(10); } else { Put("plan.yaml", "version: 2\n"); }
        var stale = Assert.IsType<Outcome.Stale>(await RunAsync(review));
        Assert.StartsWith(old ? "The review is too old" : "The plan's files have changed", stale.Message, StringComparison.Ordinal);
        Assert.Equal("try", Order());
    }

    [Fact]
    public async Task A_lost_answer_is_asked_for_with_the_same_key_and_an_old_one_never_carried_out()
    {
        var review = await TriedAsync();
        Says("apply", "");
        Assert.IsType<Outcome.Unknown>(await RunAsync(review));
        // The files don't matter any more: the copy is what was sent.
        Put("plan.yaml", "version: 2\n");
        Fails("apply", "unavailable", "unreachable");
        Assert.IsType<Outcome.Unknown>(await RunAsync(review));
        _wall = TimeSpan.FromMinutes(11);
        Fails("apply", "usage", "badConfirmToken");
        Assert.Contains("no result of it so far", Assert.IsType<Outcome.Unknown>(await RunAsync(review)).Message, StringComparison.Ordinal);
        // Rights say nothing of the first sending.
        Fails("apply", "refused", "missingScope");
        Assert.IsType<Outcome.Unknown>(await RunAsync(review));
        Answered("apply", Changes);
        Assert.IsType<Outcome.Done>(await RunAsync(review));

        var sent = Calls().Where(c => c[0] == "apply").ToList();
        Assert.Single(sent.Select(Key).Distinct());
        Assert.Equal([null, null, "arc_too-old", "arc_too-old", "arc_too-old"], sent.Select(Token));
        Assert.Equal("version: 1\nsteps: []\n", File.ReadAllText(Path.Combine(_fake.Folder, "seen-apply")));
    }

    [Fact]
    public async Task After_a_day_it_is_not_sent_again()
    {
        var review = await TriedAsync();
        Says("apply", "");
        Assert.IsType<Outcome.Unknown>(await RunAsync(review));
        _wall = TimeSpan.FromHours(23);
        Assert.Contains("wasn't sent again", Assert.IsType<Outcome.Unknown>(await RunAsync(review)).Message, StringComparison.Ordinal);
        Assert.Equal("try apply", Order());
    }

    [Theory]
    [InlineData("refused", "missingPermission", typeof(Outcome.Refused))]
    [InlineData("validation", "fieldInvalid", typeof(Outcome.Refused))]
    [InlineData("conflict", "entryExists", typeof(Outcome.Refused))]
    [InlineData("needs_confirmation", "confirmTokenRequired", typeof(Outcome.Stale))]
    [InlineData("usage", "badConfirmToken", typeof(Outcome.Stale))]
    [InlineData("conflict", "concurrentChange", typeof(Outcome.Unknown))]
    [InlineData("internal", "badResponse", typeof(Outcome.Unknown))]
    [InlineData("usage", "http400", typeof(Outcome.Unknown))]
    [InlineData("somethingNew", "x", typeof(Outcome.Unknown))]
    public async Task A_failure_is_only_a_refusal_when_nothing_was_done(string code, string reason, Type expected)
    {
        var review = await TriedAsync();
        Fails("apply", code, reason);
        Assert.IsType(expected, await RunAsync(review));
    }

    [Fact]
    public async Task Who_stops_waiting_leaves_the_call_and_can_wait_for_it_again()
    {
        var review = await TriedAsync();
        File.WriteAllText(Path.Combine(_fake.Folder, "hold-apply"), "");
        using var cancel = new CancellationTokenSource();
        var run = RunAsync(review, cancel.Token);
        await _fake.UntilAsync(() => _fake.Has("at-apply"));
        await cancel.CancelAsync();
        Assert.IsType<Outcome.Unknown>(await run);
        Assert.Single(_fake.Alive());
        _work.Leave(review);
        // The call still reads the copy.
        Assert.Single(Directory.GetFileSystemEntries(_copies));
        Fails("apply", "refused", "missingPermission");
        _fake.Go("apply");
        await NothingLeftAsync();
        Assert.Equal("try apply", Order());
    }

    [Fact]
    public async Task The_answer_that_was_waited_for_again_counts()
    {
        var review = await TriedAsync();
        File.WriteAllText(Path.Combine(_fake.Folder, "hold-apply"), "");
        using var cancel = new CancellationTokenSource();
        var run = RunAsync(review, cancel.Token);
        await _fake.UntilAsync(() => _fake.Has("at-apply"));
        await cancel.CancelAsync();
        await run;
        var again = RunAsync(review);
        Fails("apply", "refused", "missingPermission");
        _fake.Go("apply");
        // It was the only sending, so its refusal says all.
        Assert.IsType<Outcome.Refused>(await again);
        Assert.Equal("try apply", Order());
    }

    [Fact]
    public async Task A_check_that_is_stopped_leaves_nothing()
    {
        File.WriteAllText(Path.Combine(_fake.Folder, "hold-try"), "");
        using var cancel = new CancellationTokenSource();
        var check = CheckAsync(ProjectWork.ApplyPlan, cancel.Token);
        await _fake.UntilAsync(() => _fake.Has("at-try"));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        await _fake.AllEndedAsync();
        await NothingLeftAsync();
    }

    // The reset.

    [Fact]
    public async Task A_reset_is_checked_asked_for_and_then_the_seed_is_applied()
    {
        var review = await ToResetAsync();
        Assert.Equal((ProjectWork.Reset, Consent.Click, "system.reset"), (review.Work!.Value, review.Consent, review.Operation.Name));
        Assert.Equal(["The seed can't be tried before the content is gone. Its form was checked."], review.NotShown);
        using (var json = JsonDocument.Parse(review.Preview.Json))
        {
            Assert.Equal(7, json.RootElement.GetProperty("reset").GetProperty("entries").GetInt32());
        }
        Answered("apply", Changes);
        var done = Assert.IsType<Outcome.Done>(await RunAsync(review));
        Assert.False(done.SeedNotApplied);
        Assert.Contains(done.Answer.Facts, f => f is { Label: "Entries deleted", Value.Text: "7" });
        Assert.Equal("check reset-check reset apply", Order());
        Assert.Equal(["Nothing is changed.", "Stopping only stops the waiting. The content may be deleted all the same, and the seed isn't applied.",
            "The content is deleted. Stopping only stops the waiting, and the seed may be applied all the same."], _steps.Select(s => s.IfStopped));
        Assert.Same(done, await RunAsync(review));
        Assert.Equal("check reset-check reset apply", Order());
    }

    [Fact]
    public async Task A_seed_with_errors_or_a_person_without_rights_gets_no_review_of_a_reset()
    {
        Answered("check", """{"valid":false,"problems":[{"path":"/steps/0","message":"Bad"}],"problemCount":1}""");
        Assert.Equal("The seed has an error, so the content can't be reset to it.", (await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.Reset))).Message);
        Assert.Equal("check", Order());
        Answered("check", Valid);
        _host.CheckFails = new DevToolsException(Failure.Refused, "Admin rights.") { NeedsAdmin = true };
        Assert.True((await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.Reset))).NeedsAdmin);
        await NothingLeftAsync();
    }

    [Fact]
    public async Task A_seed_that_names_what_the_reset_deletes_is_refused_before_it()
    {
        Answered("check", Valid.Replace("\"unresolvedKeys\":[],\"unresolvedKeyCount\":0", "\"unresolvedKeys\":[{\"step\":2,\"path\":\"/steps/2/fields/tags/1\",\"key\":\"winter\",\"id\":null}],\"unresolvedKeyCount\":120", StringComparison.Ordinal));
        var problem = await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.Reset));
        Assert.Equal("The seed names entries that it doesn't make itself. The reset deletes them, and then the seed would be refused.", problem.Message);
        Assert.Equal("Only the first 1 of 120 are listed.", problem.Hint);
        Assert.Equal([new InputError("/steps/2/fields/tags/1", "No step makes 'winter'.")], problem.Errors);
        Assert.Equal("check", Order());
        await NothingLeftAsync();
    }

    private const string Gone = """{"step":4,"path":"/steps/4/create","code":"not_found","reason":"entry","message":"There is no entry 'winter (04e659b7-c827-5127-9639-133f677af2f4)'.","publishOnly":false}""";

    /// <summary>The host checks a plan against the content that is there now, and a deleted entry can't be made again before the reset.</summary>
    [Theory]
    [InlineData("""{"path":"/steps/5/fields/tags/1","code":"validation","reason":"fieldInvalid","message":"'tags' points to 'winter (04e659b7-c827-5127-9639-133f677af2f4)', which is deleted"}""", 2, true)]
    [InlineData("""{"path":"/steps/5/fields/tags/1","code":"validation","reason":"fieldInvalid","message":"'tags' points to 'winter (04e659b7-c827-5127-9639-133f677af2f4)', which is a tag"}""", 2, false)]
    [InlineData("""{"path":"/steps/5/fields/tags/1","code":"validation","reason":"fieldInvalid","message":"'tags' points to 'x (11111111-c827-5127-9639-133f677af2f4)', which is deleted"}""", 2, false)]
    [InlineData("""{"path":"/steps/5/parent","code":"not_found","reason":"entry","message":"There is no entry 'x (11111111-c827-5127-9639-133f677af2f4)'."}""", 2, false)]
    [InlineData("""{"path":"/steps/5/fields/tags/1","code":"validation","reason":"fieldInvalid","message":"'tags' points to 'winter (04e659b7-c827-5127-9639-133f677af2f4)', which is deleted"}""", 3, false)]
    public async Task A_seed_whose_own_entry_was_deleted_can_still_be_reset_to(string other, int count, bool offered)
    {
        Answered("check", $$"""{"valid":false,"problems":[{{Gone}},{{other}}],"problemCount":{{count}}}""");
        if (!offered)
        {
            Assert.Equal($"The seed has {count} errors, so the content can't be reset to it.", (await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.Reset))).Message);
            return;
        }
        var review = await CheckAsync(ProjectWork.Reset);
        Assert.Equal(["The seed can't be tried before the content is gone. Its form was checked.", "1 of the entries that the seed makes is deleted now. The host doesn't check such a step before the reset."], review.NotShown);
        Assert.DoesNotContain(review.Preview.Sections, s => s.Key == "seed.problems");
    }

    [Theory]
    [InlineData("publish: true\nsteps: []\n", true)]
    [InlineData("\"publish\" : true # now\r\nsteps: []\n", true)]
    [InlineData("publish: false\nsteps: []\n", false)]
    [InlineData("steps:\n- create: page\n  fields:\n    publish: true\n", false)]
    public async Task An_agent_can_t_reset_to_a_seed_that_publishes(string seed, bool refused)
    {
        _fake.Variables["ARONIA_AGENT"] = "1";
        Put("plan.yaml", "version: 1\n" + seed);
        Answered("check", Valid);
        if (refused)
        {
            Assert.Contains("an agent", (await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(ProjectWork.Reset))).Message, StringComparison.Ordinal);
            Assert.Equal("", Order());
            _fake.Variables["ARONIA_AGENT"] = "0";
        }
        await CheckAsync(ProjectWork.Reset);
    }

    /// <summary>Every project has the same port unless it was given another, and the CLI signs in to whoever answers there.</summary>
    [Theory]
    [InlineData(ProjectWork.ApplyPlan)]
    [InlineData(ProjectWork.WriteSeed)]
    public async Task Another_project_s_host_at_the_same_address_gets_nothing(ProjectWork work)
    {
        var review = await TriedAsync();
        _host.Asked = new DevToolsException(Failure.NotSignedIn, "The token isn't valid.");
        var refused = Assert.IsType<Outcome.Refused>(await RunAsync(review));
        Assert.StartsWith("The host at localhost:5180 no longer takes this window's sign-in. It may be another project's now.", refused.Problem.Message, StringComparison.Ordinal);
        Assert.Contains("no longer takes", (await Assert.ThrowsAsync<DevToolsException>(() => CheckAsync(work))).Message, StringComparison.Ordinal);
        Assert.Equal("try", Order());
    }

    [Theory]
    [InlineData("files")]
    [InlineData("stopped")]
    [InlineData("stopped late")]
    [InlineData("refused")]
    [InlineData("stale")]
    public async Task Before_the_reset_nothing_is_changed(string how)
    {
        var review = await ToResetAsync();
        using var cancel = new CancellationTokenSource();
        switch (how)
        {
            case "files": Put("plan.yaml", "version: 2\n"); break;
            case "stopped": await cancel.CancelAsync(); break;
            case "stopped late": _host.Outcomes.Enqueue(_ => throw new OperationCanceledException()); break;
            case "refused": _host.Outcomes.Enqueue(_ => new Outcome.Refused(new(Failure.Refused, "No."))); break;
            default: _host.Outcomes.Enqueue(_ => new Outcome.Stale("Old.")); break;
        }
        var outcome = await RunAsync(review, cancel.Token);
        Assert.IsType(how is "files" or "stale" ? typeof(Outcome.Stale) : typeof(Outcome.Refused), outcome);
        Assert.False(outcome.SeedNotApplied);
        Assert.DoesNotContain("apply", Order(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reset_without_an_answer_is_asked_for_again_and_goes_on()
    {
        var review = await ToResetAsync();
        _host.Outcomes.Enqueue(_ => new Outcome.Unknown("Lost."));
        Assert.Contains("may have been deleted", Assert.IsType<Outcome.Unknown>(await RunAsync(review)).Message, StringComparison.Ordinal);
        Answered("apply", Changes);
        Assert.IsType<Outcome.Done>(await RunAsync(review));
        Assert.Equal("check reset-check reset reset apply", Order());
    }

    [Fact]
    public async Task A_reset_whose_answer_came_late_does_not_go_on()
    {
        var review = await ToResetAsync();
        _host.Outcomes.Enqueue(_ => new Outcome.Unknown("Lost."));
        await RunAsync(review);
        _wall = TimeSpan.FromMinutes(10);
        var done = Assert.IsType<Outcome.Done>(await RunAsync(review));
        Assert.True(done.SeedNotApplied);
        Assert.StartsWith("The content was deleted. The seed wasn't applied.", done.Answer.State!.Text, StringComparison.Ordinal);
        Assert.Equal("check reset-check reset reset", Order());
    }

    [Fact]
    public async Task Stopped_after_the_reset_the_seed_is_not_applied()
    {
        var review = await ToResetAsync();
        using var cancel = new CancellationTokenSource();
        _host.Outcomes.Enqueue(_ =>
        {
            cancel.Cancel();
            return new Outcome.Done(Answers.Read("", """{"entries":7}"""));
        });
        var done = Assert.IsType<Outcome.Done>(await RunAsync(review, cancel.Token));
        Assert.True(done.SeedNotApplied);
        Assert.Equal("The content was deleted. The seed wasn't applied.", done.Answer.State!.Text);
        Assert.Same(done, await RunAsync(review));
        Assert.Equal("check reset-check reset", Order());
    }

    [Theory]
    [InlineData("refused", "missingPermission")]
    [InlineData("needs_confirmation", "confirmTokenRequired")]
    public async Task A_seed_that_is_refused_says_first_that_the_content_is_gone(string code, string reason)
    {
        var review = await ToResetAsync();
        Fails("apply", code, reason, "Because.");
        var refused = Assert.IsType<Outcome.Refused>(await RunAsync(review));
        Assert.True(refused.SeedNotApplied);
        Assert.Equal("The content was deleted. The seed wasn't applied. Because.", refused.Problem.Message);
    }

    [Fact]
    public async Task A_seed_without_an_answer_is_sent_alone_the_next_time()
    {
        var review = await ToResetAsync();
        Says("apply", "");
        Assert.StartsWith("The content was deleted.", Assert.IsType<Outcome.Unknown>(await RunAsync(review)).Message, StringComparison.Ordinal);
        Answered("apply", Changes);
        Assert.IsType<Outcome.Done>(await RunAsync(review));
        Assert.Equal("check reset-check reset apply apply", Order());
        Assert.Single(Calls().Where(c => c[0] == "apply").Select(Key).Distinct());
    }

    // Writing the seed.

    [Fact]
    public async Task Writing_the_seed_changes_nothing_before_it_is_agreed_to_and_then_all()
    {
        var text = Put("texts/one.md", "One\nTwo\nThree\n");
        Put("same.md", "Same");
        if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(text, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.UserExecute); }
        Exports("plan.yaml", "version: 1\nsteps:\n- create: article\n");
        Exports("texts/one.md", "One\n2\nThree\n");
        Exports("files/new.bin", "\0\u0001");
        Exports("same.md", "Same");
        Answered("export", """{"plan":"{plan}","steps":1,"added":["kari"],"removed":[],"texts":[]}""", ",\"warnings\":[\"A comment in {plan} is gone.\"]");
        Answered("check", Valid);
        var before = Folder();

        var review = await CheckAsync(ProjectWork.WriteSeed);
        Assert.Equal(before, Folder());
        Assert.Equal((Consent.Click, 3, Path.GetDirectoryName(_seed)), (review.Consent, review.Files, review.WritesTo));
        Assert.Equal(["These files are overwritten. What isn't in git or in another copy can't be brought back.", "Drafts are written too, also those of entries that were never published. What is only in a changeset isn't."], review.NotShown);
        Assert.Equal(["warnings", "added", "files", "lines:plan.yaml", "lines:texts/one.md"], review.Preview.Sections.Select(s => s.Key));
        Assert.Equal($"A comment in {_seed} is gone.", PlaceSample.Section<RecordsSection>(review.Preview, "warnings").Records[0].Cells[0].Text);
        Assert.Equal([new ChangedLine(false, 2, "Two"), new(true, 2, "2")], PlaceSample.Section<LinesSection>(review.Preview, "lines:texts/one.md").Lines);
        Assert.DoesNotContain(_copies, review.Preview.Json, StringComparison.Ordinal);

        var done = Assert.IsType<Outcome.Done>(await RunAsync(review));
        Assert.Equal("3 files were written.", done.Answer.State!.Text);
        Assert.Equal("version: 1\nsteps:\n- create: article\n", File.ReadAllText(_seed));
        Assert.Equal("One\n2\nThree\n", File.ReadAllText(text));
        Assert.Equal(before.Count + 2, Folder().Count);
        if (!OperatingSystem.IsWindows()) { Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.UserExecute, File.GetUnixFileMode(text)); }
        Assert.Same(done, await RunAsync(review));
        Assert.Equal("export check", Order());
    }

    [Fact]
    public async Task A_seed_that_says_it_already_has_nothing_to_write()
    {
        Answered("export", "{}");
        var review = await CheckAsync(ProjectWork.WriteSeed);
        Assert.Equal(("The seed already says this", 0), (review.NothingToDo, review.Files));
        Assert.IsType<Outcome.Refused>(await RunAsync(review));

        // It may differ all the same: the CLI leaves alone what it isn't sure of.
        Answered("export", "{}", ",\"warnings\":[\"Left 28 steps alone.\"]");
        Assert.Equal("Nothing would be written. The warnings say what was left as it is", (await CheckAsync(ProjectWork.WriteSeed)).NothingToDo);
    }

    /// <summary>It is written all the same when the person agrees, since the file is where it can be corrected.</summary>
    [Fact]
    public async Task A_written_seed_that_could_not_be_applied_is_said_in_the_review()
    {
        Exports("plan.yaml", "version: 1\nsteps:\n- create: article\n");
        Answered("export", "{}");
        Answered("check", """{"valid":false,"problemCount":2,"problems":[{"path":"/steps/3/fields/author","code":"validation","message":"It refers to an entry, which is deleted"},{"path":"/steps/4","message":"No"}],"unresolvedKeys":[]}""");
        var review = await CheckAsync(ProjectWork.WriteSeed);
        Assert.Contains("The written seed can't be applied as it is. It has 2 errors. The first is at /steps/3/fields/author: It refers to an entry, which is deleted", review.NotShown);
        Assert.Null(review.NothingToDo);

        Answered("check", """{"valid":true,"problems":[],"unresolvedKeys":[{"path":"/steps/1","key":"kari"}],"unresolvedKeyCount":1}""");
        Assert.Contains("The written seed names an entry that it doesn't make, 'kari', so it can't be applied to an empty database.", (await CheckAsync(ProjectWork.WriteSeed)).NotShown);
    }

    private async Task<Review> ThreeFilesAsync()
    {
        Put("a.md", "a");
        Put("b.md", "b");
        Exports("a.md", "A");
        Exports("b.md", "B");
        Exports("new/c.md", "C");
        Answered("export", "{}");
        return await CheckAsync(ProjectWork.WriteSeed);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("between")]
    [InlineData("new file")]
    [InlineData("stopped")]
    [InlineData("stopped before")]
    public async Task One_file_that_is_not_as_it_was_leaves_all(string how)
    {
        var review = await ThreeFilesAsync();
        using var cancel = new CancellationTokenSource();
        var folder = Path.GetDirectoryName(_seed)!;
        Dictionary<string, string>? expected = null;
        void Change()
        {
            switch (how)
            {
                case "before" or "between": Put("b.md", "mine"); break;
                case "new file": Put("new/c.md", "mine"); break;
                default: cancel.Cancel(); break;
            }
        }
        var before = Folder();
        if (how is "before" or "stopped before") { Change(); expected = Folder(); } else { _moved = i => { if (i == 0) { Change(); } }; }
        var outcome = await RunAsync(review, cancel.Token);
        Assert.IsType(how.StartsWith("stopped", StringComparison.Ordinal) ? typeof(Outcome.Refused) : typeof(Outcome.Stale), outcome);
        Assert.Equal("a", File.ReadAllText(Path.Combine(folder, "a.md")));
        Assert.DoesNotContain(Folder().Keys, f => f.Contains(".aronia-", StringComparison.Ordinal));
        if (expected is not null) { Assert.Equal(expected, Folder()); }
        else if (how == "stopped") { Assert.Equal(before, Folder()); }
        else { Assert.Equal("mine", File.ReadAllText(Path.Combine(folder, how == "between" ? "b.md" : "new/c.md"))); }
    }

    [Fact]
    public async Task A_failed_move_puts_all_back()
    {
        var review = await ThreeFilesAsync();
        var before = Folder();
        _moved = i => { if (i == 1) { throw new IOException("The disk is full."); } };
        Assert.Contains("No file was changed. The disk is full.", Assert.IsType<Outcome.Refused>(await RunAsync(review)).Problem.Message, StringComparison.Ordinal);
        Assert.Equal(before, Folder());
    }

    [Fact]
    public async Task What_could_not_be_put_back_is_said()
    {
        var review = await ThreeFilesAsync();
        var folder = Path.GetDirectoryName(_seed)!;
        _moved = i =>
        {
            // The old file is lost while the second one is moved.
            if (i == 1)
            {
                foreach (var backup in Directory.GetFiles(folder, ".aronia-*.backup")) { File.Delete(backup); }
                throw new IOException("Gone.");
            }
        };
        Assert.Contains("Not every file could be put back", Assert.IsType<Outcome.Unknown>(await RunAsync(review)).Message, StringComparison.Ordinal);
        Assert.IsType<Outcome.Stale>(await RunAsync(review));
    }

    [Fact]
    public async Task A_read_only_file_is_refused_and_a_link_inside_is_written_through()
    {
        var b = Put("b.md", "b");
        var target = Put("texts/a.md", "a");
        File.CreateSymbolicLink(Path.Combine(Path.GetDirectoryName(_seed)!, "a.md"), target);
        Exports("a.md", "A");
        Answered("export", "{}");
        Assert.IsType<Outcome.Done>(await RunAsync(await CheckAsync(ProjectWork.WriteSeed)));
        Assert.Equal("A", File.ReadAllText(target));
        Assert.NotNull(new FileInfo(Path.Combine(Path.GetDirectoryName(_seed)!, "a.md")).LinkTarget);

        Exports("b.md", "B");
        Exports("texts/a.md", "A");
        File.SetAttributes(b, FileAttributes.ReadOnly);
        var before = Folder();
        Assert.Contains("No file was changed.", Assert.IsType<Outcome.Refused>(await RunAsync(await CheckAsync(ProjectWork.WriteSeed))).Problem.Message, StringComparison.Ordinal);
        Assert.Equal(before, Folder());
        File.SetAttributes(b, FileAttributes.Normal);
    }

    [Fact]
    public async Task A_long_change_is_cut_and_says_so()
    {
        Put("a.md", string.Concat(Enumerable.Range(0, 100_000).Select(i => $"line {i}\n")));
        Exports("a.md", string.Concat(Enumerable.Range(0, 100_000).Select(i => i % 4 == 0 ? $"other {i}\n" : $"line {i}\n")));
        Exports("b.md", "One more\n");
        Answered("export", "{}");
        var preview = (await CheckAsync(ProjectWork.WriteSeed)).Preview;
        var lines = PlaceSample.Section<LinesSection>(preview, "lines:a.md");
        Assert.Equal((20_000, 50_000, "Only the first 20,000 of 50,000 changed lines are shown."), (lines.Lines.Count, lines.Total!.Value, lines.Note));
        Assert.Equal("The lines of the last 1 aren't shown.", PlaceSample.Section<RecordsSection>(preview, "files").Note);
    }

    [Fact]
    public async Task A_file_whose_lines_can_t_be_shown_is_said()
    {
        Put("a.md", "a");
        Put("b.bin", "\0");
        using (var large = File.Create(Put("c.md", ""))) { large.SetLength((32 << 20) + 1); }
        Exports("a.md", "A");
        Exports("b.bin", "\0\0");
        Exports("c.md", "C");
        Answered("export", "{}");
        var files = PlaceSample.Section<RecordsSection>((await CheckAsync(ProjectWork.WriteSeed)).Preview, "files");
        Assert.Equal((3, "What changes in 2 files isn't shown, because they aren't text or are larger than 32 MB: b.bin, c.md.", Tone.Attention), (files.Records.Count, files.Note, files.NoteTone));
    }

    // The lines.

    [Fact]
    public void Changed_lines_always_make_the_new_text_from_the_old()
    {
        var random = new Random(1);
        for (var round = 0; round < 400; round++)
        {
            string[] Some(int most, int words) => [.. Enumerable.Range(0, random.Next(most)).Select(_ => "w" + random.Next(words))];
            var before = Some(60, round % 2 == 0 ? 5 : 200);
            var after = round % 3 == 0 ? Some(60, 5) : [.. before.SelectMany(l => random.Next(8) switch { 0 => Array.Empty<string>(), 1 => [l, "new" + random.Next(4)], _ => [l] })];
            var changed = LineDiff.Between(before, after, default);
            var (gone, come) = (changed.Where(c => !c.Added).ToDictionary(c => c.Number, c => c.Text), changed.Where(c => c.Added).ToDictionary(c => c.Number, c => c.Text));
            Assert.All(gone, g => Assert.Equal(before[g.Key - 1], g.Value));
            Assert.All(come, c => Assert.Equal(after[c.Key - 1], c.Value));
            Assert.Equal(before.Where((_, i) => !gone.ContainsKey(i + 1)), after.Where((_, i) => !come.ContainsKey(i + 1)));
            Assert.Equal(changed.Where(c => c.Added).Select(c => c.Number).Order(), changed.Where(c => c.Added).Select(c => c.Number));
        }
        Assert.Equal([new(false, 2, "b"), new(true, 2, "x"), new(true, 4, "d")], LineDiff.Between(["a", "b", "c"], ["a", "x", "c", "d"], default));
    }
}
