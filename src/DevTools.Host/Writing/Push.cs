using System.Runtime.ExceptionServices;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// The push of another environment's published content to the one that is open (docs/plan.md, "Pushing"). The other one is only read, by its <see cref="SourceFeed"/>.
/// The bytes of a page that were reviewed are the ones that are sent.
/// </summary>
internal sealed partial class Writer
{
    /// <summary>How much of the source the check reads and keeps. The rest is read and sent under the same review.</summary>
    private const int MostPushEntries = 5_000, MostPushBytes = 32_000_000, MostPushPages = 200;

    /// <summary>The states of a changeset that someone else has to do something about. An open one is written on in, and the host itself deals with one that has ended.</summary>
    private static readonly string[] Waiting = ["in_review", "approved", "scheduled", "publishing"];

    private static readonly OperationCall PushCall = new(SyncPush.Name, "{}");

    public async Task<Review> CheckPushAsync(ISource source, PushChoice choice, CancellationToken ct, IProgress<string>? progress)
    {
        var feed = source as SourceFeed ?? throw new ArgumentException("The source wasn't opened by this program. Nothing was sent.", nameof(source));
        var (from, to) = (feed.Environment.Name, environment.Name);
        if (Push.SameHost(feed.Environment.Url, session.BaseUrl))
        {
            throw Refuse($"{from} and {to} have the same address, so there is nothing to push.");
        }
        var found = await PusherAsync(ct).ConfigureAwait(false);
        var (there, target, sources, access) = await KnowAsync(feed, ct).ConfigureAwait(false);
        RequireOwn(there, from);
        RequireOwn(target, to);
        if (there.Id == target.Id)
        {
            throw new DevToolsException(Failure.Refused, $"{from} and {to} have the same database, or one is a copy of the other. Nothing was sent.",
                "A copy that is to be an environment of its own must be adopted first.");
        }

        using var known = sources;
        using var rights = access;
        var last = Stepping.Items(known.RootElement, "items").FirstOrDefault(s => JsonValues.String(s, "direction") == "push"
            && s.TryGetProperty("environment", out var e) && e.ValueKind == JsonValueKind.Object && JsonValues.GuidOf(e, "id") == there.Id);
        var cursor = last.ValueKind == JsonValueKind.Object ? JsonValues.String(last, "cursor") : null;
        var pending = last.ValueKind == JsonValueKind.Object && JsonValues.GuidOf(last, "pendingChangeset") is { } id ? await PendingAsync(id, ct).ConfigureAwait(false) : null;

        var reading = new PushReading(feed, there.Id!.Value, choice.Reset ? null : cursor, choice, type => Workspace?.TitleFieldOf(type));
        var first = await reading.NextAsync(ct).ConfigureAwait(false);
        var pages = new List<PushPage> { first };
        var request = RequestOf(found, PushCall);

        async Task RestAsync(CancellationToken stop)
        {
            var (entries, bytes) = (first.Items.Select(i => i.Id).ToHashSet(), (long)first.Body.Length);
            while (!reading.AtEnd && entries.Count < MostPushEntries && bytes < MostPushBytes && pages.Count < MostPushPages)
            {
                var page = await reading.NextAsync(stop).ConfigureAwait(false);
                pages.Add(page);
                entries.UnionWith(page.Items.Select(i => i.Id));
                bytes += page.Body.Length;
                Tell(progress, Stepping.Said($"{entries.Count:N0} entries read at {from}"));
            }
        }

        // Nothing is new, or an earlier push has to be dealt with first: then the question is what would come of ending that one.
        var ending = pending?.Waits == true || first is { Items.Count: 0, More: false };
        request = request.With(ending ? first.Finish(afterIt: false) : first.Body);
        var (answer, json, made) = await PushTryAsync(found.Operation, request, ending ? null : RestAsync, ct).ConfigureAwait(false);
        using var tried = json;
        if (!ending && reading.AtEnd && pages.TrueForAll(p => p.Items.Count == 0))
        {
            ending = true;
            request = request.With(first.Finish(afterIt: false));
            json.Dispose();
            (answer, json, made) = await PushTryAsync(found.Operation, request, null, ct).ConfigureAwait(false);
        }
        using var ended = json;

        var shown = new PushShown(feed, there, environmentKind, rights.RootElement, choice, pages, reading.AtEnd, ending, json.RootElement, pending?.Id, pending?.Waits == true, cursor is not null, session.BaseUrl);
        var uploader = shown.Pages.Any(p => p.Files.Count > 0) ? await UploaderAsync(ct).ConfigureAwait(false) : null;
        var token = answer.Header("Aronia-Confirm-Token");
        return new Checked
        {
            Maker = this,
            Request = request,
            ConfirmToken = string.IsNullOrEmpty(token) ? null : token,
            Made = made,
            Environment = environment,
            EnvironmentKind = environmentKind,
            Operation = found.Operation,
            Call = PushCall,
            Preview = shown.Preview(),
            Consent = Consents.For(environmentKind, environment.Url, found.Operation),
            Until = UntilOf(token, answer.Header("Aronia-Confirm-Token-Expires")),
            Destination = shown.NothingToDo is not null && pending is null ? null
                : pending is { } open && !(choice.Reset && !ending) ? new Destination(open.Id, open.Title) : new Destination(null, $"Sync from {there.Name}") { Makes = true },
            NotShown = shown.NotShown(),
            NothingToDo = shown.NothingToDo,
            Push = shown.Told,
            Steps = shown.NothingToDo is null ? new Pushing(PushCall, session.BaseUrl, feed, to, reading, pages, ending) { Uploader = uploader } : null,
            Found = found,
        };
    }

    /// <summary>The next call of a push, for which a page or a file may have to be read at the source.</summary>
    private async Task<Checked> PushStepAsync(Checked review, Pushing push, IProgress<string>? progress, CancellationToken ct)
    {
        var next = await push.NextAsync(progress, ct).ConfigureAwait(false);
        if (next.File is not { } file)
        {
            push.ThrowIfClosed();
            return StepAfter(review, RequestOf(review.Found!, PushCall).With(next.Body!), PushCall);
        }
        var uploader = push.Uploader ??= await UploaderAsync(ct).ConfigureAwait(false);
        push.ThrowIfClosed();
        var call = new OperationCall(HostFiles.Upload, "{}");
        var sending = new Uploading(file);
        return StepAfter(review, RequestOf(uploader, call).With(() => new UploadBody(next.Path!, file, sending.Progress)), call, uploader.Operation, sending);
    }

    private async Task<HostOperation> PusherAsync(CancellationToken ct)
    {
        HostOperation found;
        try
        {
            found = await FindAsync(PushCall, ct).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotFound && e.InnerException is null)
        {
            throw Refuse($"{environment.Name} takes no pushes. A newer version of Aronia does.");
        }
        return found.Operation is { Effect: Effect.Write, Destructive: false } && found.Method.Equals("POST", StringComparison.OrdinalIgnoreCase) && found.Path == "sync/push"
            ? found : throw Refuse($"{environment.Name} takes pushes in a way that this version doesn't know.");
    }

    /// <summary>Asks both who they are, and the target how far earlier pushes have come and what this person may do now.</summary>
    private async Task<(Identity Source, Identity Target, JsonDocument Sources, JsonDocument Access)> KnowAsync(SourceFeed feed, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task<Identity> TargetAsync()
        {
            using var status = await session.GetJsonAsync($"{CallRequest.Api}status", stop.Token).ConfigureAwait(false);
            return Identity.Of(status.RootElement);
        }
        var (source, target, sources, access) = (feed.StatusAsync(stop.Token), TargetAsync(), session.GetJsonAsync($"{CallRequest.Api}sync/sources", stop.Token), session.GetJsonAsync($"{CallRequest.Api}access", stop.Token));
        await AllAsync(stop, source, target, sources, access).ConfigureAwait(false);
        return (await source.ConfigureAwait(false), await target.ConfigureAwait(false), await sources.ConfigureAwait(false), await access.ConfigureAwait(false));
    }

    private static void RequireOwn(Identity identity, string name)
    {
        if (identity.Id is null)
        {
            throw Refuse($"{name} doesn't say which database it has, so nothing keeps the push from going to the same one. Nothing was sent.");
        }
        if (identity.Restored)
        {
            throw new DevToolsException(Failure.Refused, $"The database of {name} was restored from another environment, so it can't take part in a push. Nothing was sent.", $"Adopt it in {name} first.");
        }
    }

    private async Task<(Guid Id, string Title, bool Waits)?> PendingAsync(Guid id, CancellationToken ct)
    {
        try
        {
            using var json = await session.GetJsonAsync($"{CallRequest.Api}changesets/{id}", ct).ConfigureAwait(false);
            var state = JsonValues.String(json.RootElement, "state");
            return state == "open" || Waiting.Contains(state) ? (id, PushPage.Shown(ChangesetListing.Name(json.RootElement)) ?? id.ToString(), state != "open") : null;
        }
        catch (DevToolsException e) when (e.ChangesetGone)
        {
            return null;
        }
    }

    /// <summary>Tries a call, and reads on at the source meanwhile.</summary>
    private async Task<(HostAnswer Answer, JsonDocument Json, TimeSpan Made)> PushTryAsync(Operation operation, CallRequest request, Func<CancellationToken, Task>? meanwhile, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var trying = TryAsync(operation, request, stop.Token);
        try
        {
            await AllAsync(stop, trying, meanwhile?.Invoke(stop.Token) ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (e.InnerException is HostStatusException { Reason: "syncSourceChanged" })
        {
            throw new DevToolsException(e.Failure, e.Message, "Send everything again to start over.", e.InnerException) { SendAllAgain = true };
        }
        return await trying.ConfigureAwait(false);
    }

    /// <summary>Waits for all of them. The first failure stops the others, and is the one that is told.</summary>
    private static async Task AllAsync(CancellationTokenSource stop, params Task[] tasks)
    {
        Exception? first = null;
        await foreach (var task in Task.WhenEach(tasks).ConfigureAwait(false))
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // A dry run that may have been carried out must be told, whatever else went wrong.
                first = first is null || e is DevToolsException { MayHaveRun: true } ? e : first;
                await stop.CancelAsync().ConfigureAwait(false);
            }
        }
        if (first is not null)
        {
            ExceptionDispatchInfo.Throw(first);
        }
    }

    private static void Tell(IProgress<string>? progress, string text)
    {
        try
        {
            progress?.Report(text);
        }
        catch (Exception)
        {
            // It goes on whether anyone could be told or not.
        }
    }
}

/// <summary>Reads the source page by page, each from where the one before it ended, and refuses pages that don't belong together.</summary>
internal sealed class PushReading(SourceFeed feed, Guid database, string? since, PushChoice choice, Func<string, string?> titleField)
{
    private readonly HashSet<string> _places = since is null ? [] : [since];
    private string? _next = since, _schema;

    public bool AtEnd { get; private set; }

    public async Task<PushPage> NextAsync(CancellationToken ct)
    {
        var page = await feed.PageAsync(_next, choice.Theirs, choice.Reset && _schema is null, titleField, ct).ConfigureAwait(false);
        if (page.Environment != database)
        {
            throw Odd("Another database answers there now.");
        }
        if (_schema is not null && page.Schema != _schema)
        {
            throw Odd("Its schema changed while it was read.");
        }
        if (page.More && !_places.Add(page.Next))
        {
            throw Odd("It gives the same place twice, so it never gets to its end.");
        }
        (_next, _schema, AtEnd) = (page.Next, page.Schema, !page.More);
        return page;
    }

    private DevToolsException Odd(string why) => new(Failure.Unexpected, $"Reading from {feed.Environment.Name}: {why}") { AtSource = true };
}

/// <summary>A push's next call: the body of a page or of the end, or a file that lies ready.</summary>
internal readonly record struct PushStep(byte[]? Body, string? Path = null, FileToSend? File = null);

/// <summary>
/// The steps of a push: a page, the files that the target lacks for it, the same page once more, and so on. When every page is taken, the changeset is published, or
/// its approval asked for. The target publishes nothing before that.
/// </summary>
internal sealed class Pushing : Stepping
{
    private const int MostPages = 10_000, MostKept = 1_000;

    /// <summary>A file may be asked for again when the host has removed it meanwhile. After that it isn't getting any further.</summary>
    private const int MostSendings = 2;

    private enum Stage { Page, File, Finish }

    private readonly Uri _baseUrl;
    private readonly SourceFeed _feed;
    private readonly string _target;
    private readonly PushReading _reading;

    /// <summary>The pages that were reviewed and aren't sent yet, after <see cref="_page"/>.</summary>
    private readonly Queue<PushPage> _kept;
    private readonly Queue<PushFile> _files = [];
    private readonly Dictionary<string, int> _sendings = [];
    private readonly List<PushLeft> _left = [];

    /// <summary>The entries that are counted. A source may name one on several pages.</summary>
    private readonly HashSet<Guid> _seen = [], _written = [], _leftOut = [];
    private PushPage? _page;
    private byte[]? _finish;
    private Stage _stage;
    private Guid? _changeset;
    private string? _path;
    private int _pages, _sent;
    private long _bytes;

    public Pushing(OperationCall call, Uri baseUrl, SourceFeed feed, string target, PushReading reading, IReadOnlyList<PushPage> pages, bool finishing) : base(call)
    {
        (_baseUrl, _feed, _target, _reading, _page, _kept) = (baseUrl, feed, target, reading, pages[0], new(pages.Skip(1)));
        if (finishing)
        {
            (_stage, _finish, _page) = (Stage.Finish, pages[0].Finish(afterIt: false), null);
            _kept.Clear();
        }
    }

    /// <summary>The operation that takes the files. Null until it is needed.</summary>
    public HostOperation? Uploader { get; set; }

    public override string Progress => Said($"{Count(_pages, "page")} sent: {Entries(_written.Count)} written, {_leftOut.Count:N0} left out, {Count(_sent, "file")} sent");

    // Pages are counted by themselves, and each file belongs to one.
    private protected override int Most => int.MaxValue;
    private protected override bool MayRepeat => _stage != Stage.Finish;
    private protected override string CheckAgain => _changeset is null ? $"{SoFar} Check again to go on." : $"What was sent is in a changeset in {_target}, and isn't published. Check again to go on.";
    private protected override string AfterFailure => _changeset is null ? $"{SoFar} Push again to go on." : $"What was sent stays in a changeset in {_target}, and isn't published. Push again to go on.";

    /// <summary>What was done when there is no changeset.</summary>
    private string SoFar => _sent == 0 ? $"No entry was written in {_target}." : $"No entry was written in {_target}. {(_sent == 1 ? "The file that was sent stays" : "The files that were sent stay")} there.";

    /// <summary>Asked last before each step, since the source may be closed while the step is made ready.</summary>
    public void ThrowIfClosed() => _feed.ThrowIfClosed();

    /// <summary>Makes the next call ready. Reads the source when that takes it.</summary>
    public async Task<PushStep> NextAsync(IProgress<string>? progress, CancellationToken ct)
    {
        switch (_stage)
        {
            case Stage.Finish:
                return new(_finish);
            case Stage.File:
                var (path, file) = await _feed.FileAsync(_files.Peek(), progress, ct).ConfigureAwait(false);
                _path = path;
                return new(null, path, file);
            default:
                _page ??= _kept.TryDequeue(out var reviewed) ? reviewed : await _reading.NextAsync(ct).ConfigureAwait(false);
                return new(_page.Body);
        }
    }

    public Outcome? TakeFile(Outcome.Done step)
    {
        Taken(step);
        _sent++;
        _bytes += _files.Dequeue().Size;
        SourceFeed.Remove(_path!);
        if (_files.Count == 0)
        {
            _stage = Stage.Page;
        }
        return null;
    }

    private protected override Outcome? Read(JsonElement answer)
    {
        var step = Text(answer, "step");
        _changeset = PushShown.Changeset(answer) ?? _changeset;
        if (_stage == Stage.Finish)
        {
            Counted(answer);
            return JsonValues.Bool(answer, "more") && step is not ("published" or "awaitingApproval" or "upToDate" or "abandoned") ? null : Ending(step);
        }
        switch (step)
        {
            case "pushed":
                Counted(answer);
                _pages++;
                var page = _page!;
                (_page, _stage) = (null, page.More ? Stage.Page : Stage.Finish);
                _finish = page.More ? null : page.Finish(afterIt: true);
                _sendings.Clear();
                return _pages >= MostPages && page.More ? Failed($"{_feed.Environment.Name} still has more, and that is as far as one run goes.") : null;
            case "missingBlobs":
                if (PushShown.Missing(answer, _page!) is not { Count: > 0 } missing)
                {
                    return Failed($"{_target} asks for a file that the page doesn't name.");
                }
                foreach (var file in missing)
                {
                    if ((_sendings[file.Sha256] = _sendings.GetValueOrDefault(file.Sha256) + 1) > MostSendings)
                    {
                        return Failed($"{_target} still says that it doesn't have the file {file.Sha256[..12]}, which was sent.");
                    }
                    _files.Enqueue(file);
                }
                _stage = Stage.File;
                return null;
            case "upToDate" or "awaitingApproval":
                // Everything was the same there and nothing is left of an earlier push, or that one waits for someone now.
                if (step == "upToDate")
                {
                    _pages++;
                    Seen();
                }
                return step == "upToDate" ? Ending(step) : Done(step, $"The changeset of the push waits for approval in {_target}, so {(_pages == 0 ? "this push" : "the rest")} wasn't sent. Push again when someone has approved or abandoned it.");
            default:
                return Failed($"{_target} gave an answer to a page that this version doesn't know.");
        }
    }

    private void Seen() => _seen.UnionWith((_page?.Items ?? []).Select(i => i.Id));

    private void Counted(JsonElement answer)
    {
        Seen();
        _written.UnionWith(PushShown.Applied(answer).Where(a => a.Value.Outcome != "unchanged").Select(a => a.Key));
        foreach (var left in PushShown.Left(answer, _page?.Items ?? []))
        {
            if (_stage == Stage.Finish)
            {
                // The host takes it out of the changeset again.
                _written.Remove(left.Id);
            }
            if (_leftOut.Add(left.Id) && _left.Count < MostKept)
            {
                _left.Add(left);
            }
        }
    }

    private Outcome.Done Ending(string? step) => Done(step, step switch
    {
        "published" => null,
        "awaitingApproval" => $"The content is in a changeset in {_target}, and isn't published before someone approves it.",
        "abandoned" => $"The changeset of the push was abandoned in {_target}, so nothing of it was published. Its changes only come again when they change at the source, or when everything is sent again.",
        "upToDate" when _written.Count > 0 => $"Nothing was left to publish here. Someone else has published, emptied or abandoned the changeset in {_target} meanwhile.",
        "upToDate" => _leftOut.Count > 0 ? "Nothing was published, because everything was left out." : "There was nothing to publish.",
        _ => $"{_target} didn't say whether it is published. Look at the changeset.",
    });

    public override Outcome.Done Stopped() => Done(null, "Stopped before the end, so this push has published nothing. Push again to go on.");

    public override Outcome Ended(Outcome step)
    {
        if (step is Outcome.Refused { Problem: { InnerException: HostStatusException { Reason: "revisionMismatch" } } })
        {
            return new Outcome.Stale(Said($"Someone else has pushed from {_feed.Environment.Name} meanwhile, so the page no longer fits. {(Number == 0 ? "Nothing was sent. Check again."
                : _changeset is null ? CheckAgain : $"What was sent is in a changeset in {_target}, which the other push may have published. Check again to go on.")}"));
        }
        if (step is Outcome.Refused { Problem: { InnerException: HostStatusException { Reason: "syncSourceChanged" } } changed })
        {
            step = new Outcome.Refused(new DevToolsException(changed.Failure, changed.Message, "Send everything again to start over.", changed.InnerException) { SendAllAgain = true });
        }
        else if (Number > 0 && step is Outcome.Refused { Problem: { Hint: null } p })
        {
            step = new Outcome.Refused(new DevToolsException(p.Failure, p.Message, AfterFailure, p.InnerException) { Errors = p.Errors, NeedsAdmin = p.NeedsAdmin, AtSource = p.AtSource, SignInAtSource = p.SignInAtSource });
        }
        return base.Ended(step);
    }

    private Outcome.Done Done(string? step, string? state)
    {
        var page = step == "awaitingApproval" ? PageAt(_baseUrl, Text(Last, "approvalPath")) : null;
        var facts = new List<Fact>
        {
            new("From", new Value(_feed.Environment.Name)), new("Entries written", RecordReader.Number((long)_written.Count)), new("Left out", RecordReader.Number((long)_leftOut.Count)),
            new("Files sent", new Value(_sent == 0 ? "0" : Said($"{_sent:N0}, {HostFiles.Size(_bytes)}"))),
        };
        // The host names what it wrote or left out, and says nothing of the rest.
        if (_seen.Count(s => !_written.Contains(s) && !_leftOut.Contains(s)) is > 0 and var same)
        {
            facts.Insert(2, new("Already the same", RecordReader.Number((long)same)));
        }
        if (_changeset is { } id)
        {
            facts.Insert(1, new("Changeset", new Value(id.ToString(), Target: new RecordTarget(ChangesetListing.Info.Key, id.ToString()))));
        }
        var json = Write(w =>
        {
            w.WriteString("from", _feed.Environment.Name);
            w.WriteString("step", step ?? "stopped");
            w.WriteString("changeset", _changeset?.ToString());
            w.WriteNumber("pages", _pages);
            w.WriteNumber("written", _written.Count);
            w.WriteNumber("leftOutCount", _leftOut.Count);
            w.WriteNumber("files", _sent);
            w.WriteNumber("fileBytes", _bytes);
            w.WriteString("approvalUrl", page?.AbsoluteUri);
        });
        return new Outcome.Done(new RecordDetail("", SyncPush.Name, state is null ? null : new Value(state, Tone: Tone.Attention), facts,
            _left.Count == 0 ? [] : [PushShown.LeftOut(_left, _leftOut.Count)], JsonEdit.TryRead(json, out var read, out _) ? JsonValues.Pretty(read) : json)
        {
            Actions = page is null ? [] : [new PageAction("Approve in admin", page)],
        }, Repeated);
    }

    internal static string Entries(long number) => Said($"{number:N0} {(number == 1 ? "entry" : "entries")}");
}
