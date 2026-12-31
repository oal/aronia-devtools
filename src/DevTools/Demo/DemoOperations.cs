using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

// Fixed inputs for the demo, so that a form or a check can get every result without a host:
//
// Done:
//   changesets.create {"title":"Spring campaign","description":"Landing page and articles"}
//   CheckAsync gives a review; RunAsync gives Outcome.Done with a new changeset.
//
// Done with a secret, and a new review makes a new token:
//   tokens.create {"name":"Import script","scopes":["content:read","content:write"],"expiresAt":"2027-06-01T00:00:00Z"}
//   RunAsync gives Outcome.Done with a secret.
//   A new review of the same input gives Outcome.Done with Repeated = false and another token's secret.
//
// Unknown and then done with Repeated = true, without the secret:
//   tokens.create {"name":"Lost answer"}
//   The first RunAsync gives Outcome.Unknown, which does not end the review.
//   The second RunAsync of the same review gives Outcome.Done with Repeated = true and no secret.
//
// A run that goes on:
//   jobs.run {"job":"search-index","input":{"limit":500,"minScore":0.75,"types":["article"]}}
//   RunAsync gives Outcome.Done with Run set to the run's id.
//
// Refused with input errors:
//   changesets.create {"title":""}
//   CheckAsync throws DevToolsException with Errors at /title.
//
// Refused with input errors at the run:
//   entries.update {"entry":"0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90","locale":"en","set":{"heading":"Hello"},"baseRevision":999,"target":"shared"}
//   CheckAsync gives a review; RunAsync gives Outcome.Refused whose Problem has Errors at /baseRevision.
//
// Stale:
//   changesets.publish {"changeset":"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01","contentHash":"sha256:stale"}
//   CheckAsync gives a review; RunAsync gives Outcome.Stale.
//
// MayHaveRun from a check:
//   schema.apply {"allowDestructive":true,"plan":"sha256:no-dry-run"}
//   CheckAsync throws DevToolsException with MayHaveRun = true.
//
// A pull, which is four pages and a step that ends it, with a sentence after each step:
//   sync.pull {"source":"staging"}
//   RunAsync gives Outcome.Done. In development the content is published, and elsewhere it waits for approval.
//   With the source "lost-answer" the third step first gives Outcome.Unknown, and the second RunAsync goes on from it.
//   With the source "refused" the third step gives Outcome.Refused, and with "needs-confirmation" the last one gives Outcome.Stale.
//
// Fetching files, which is three pages with a sentence after each:
//   sync.fetchFiles {}
//   In development RunAsync gives Outcome.Done with one file that couldn't be fetched, and elsewhere there is nothing to do.

/// <summary>
/// The operations of the made-up hosts. Names, inputs and answers follow the Authoring API's own operations.
/// A completed call changes only the memory of this object: it remembers the titles of changesets it made.
/// </summary>
public sealed class DemoOperations
{
    public static readonly string[] JobNames = ["publish-scheduled", "search-index", "image-renditions", "webhook-delivery", "prune-history", "link-check", "statistics-rollup"];
    public const string LostAnswerName = "Lost answer";
    public const string DryRunSecret = "aru_demo_dry_run_never_works";
    public const int PageSize = 20;
    private static readonly Guid SampleEntryId = new("0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e02");
    private static readonly Guid SampleChangesetId = new("0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01");

    private static readonly Input JobInput = new("input", InputKind.Object, false)
    {
        Description = "The run's input, for a job with input: JSON matching the schema jobs.get shows.",
        Fields =
        [
            new("limit", InputKind.Integer, true) { Minimum = 1, Maximum = 1000, Description = "How many entries one batch indexes." },
            new("minScore", InputKind.Number, false) { Minimum = 0, Maximum = 1, Description = "The lowest search score to index." },
            new("types", InputKind.Type, false) { Many = true, Description = "Content types to index. All when empty." },
        ],
    };

    private readonly EnvironmentRef _environment;
    private readonly string _kind;
    private readonly DemoContent _content;
    private readonly Func<string, string, CancellationToken, Task> _ask;
    private readonly Func<DateTimeOffset> _now;
    private readonly IReadOnlyList<Operation> _operations;
    private readonly Dictionary<string, string> _changesetTitles = [];
    private readonly DemoChangesets? _changesets;
    private readonly DemoRestored _restored;
    // The changesets that were made here, by the number of the review.
    private readonly Dictionary<int, Guid> _made = [];
    private readonly Lock _lock = new();
    private int _reviewCounter;

    public DemoOperations(EnvironmentRef environment, string kind, DemoContent content,
        Func<string, string, CancellationToken, Task> ask, Func<DateTimeOffset>? now = null, DemoChangesets? changesets = null, DemoRestored? restored = null)
    {
        _restored = restored ?? new(environment.Url == DemoEnvironments.Staging);
        _changesets = changesets;
        (_environment, _kind, _content, _ask) = (environment, kind, content, ask);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _changesetTitles[SampleChangesetId.ToString()] = "Spring campaign";
        _changesetTitles["cs-1000"] = "Winter opening hours";
        _operations = CreateOperations();
    }

    public async Task<IReadOnlyList<Operation>> ListAsync(CancellationToken ct)
    {
        await _ask("operations", "", ct).ConfigureAwait(false);
        return _operations;
    }

    public async Task<Operation> OperationAsync(OperationCall call, CancellationToken ct)
    {
        await _ask("operation", call.Operation, ct).ConfigureAwait(false);
        return For(call);
    }

    public async Task<RecordDetail> ReadAsync(OperationCall call, CancellationToken ct)
    {
        var operation = For(call);
        if (operation.Effect != Effect.Read)
        {
            throw new DevToolsException(Failure.Refused,
                $"'{operation.Name}' writes, so it can't be read. Check it and agree to it before it runs.",
                "Use CheckAsync and then RunAsync.");
        }
        using var doc = Parse(call);
        var errors = Validate(operation, doc.RootElement, checkLayer: false);
        if (errors.Count > 0)
        {
            throw InputRefused(operation.Name, errors);
        }
        await _ask("read", operation.Name, ct).ConfigureAwait(false);
        return operation.Name switch
        {
            "entries.find" => ReadEntries(doc.RootElement),
            "entries.get" => ReadEntry(doc.RootElement),
            "statistics.pages" => ReadStatistics(doc.RootElement),
            "sync.sources" => Host.Answers.Read(operation.Name, SyncSourcesJson()),
            _ => throw new DevToolsException(Failure.NotFound, $"There is no reader for '{operation.Name}' in the demo."),
        };
    }

    public async Task<Review> CheckAsync(OperationCall call, CancellationToken ct)
    {
        var operation = For(call);
        if (operation.Blocked is { } blocked)
        {
            throw new DevToolsException(Failure.Refused, blocked, operation.NeedsAdmin ? "Sign in again with admin rights." : "The operation is listed, but it can't run here.")
            {
                Errors = [new InputError("", blocked)],
                NeedsAdmin = operation.NeedsAdmin,
            };
        }
        if (operation.Effect == Effect.Read)
        {
            throw new DevToolsException(Failure.Refused, $"'{operation.Name}' only reads, so there is nothing to review.", "Use ReadAsync.")
            {
                Errors = [new InputError("", "This operation only reads.")],
            };
        }
        using var doc = Parse(call);
        var errors = Validate(operation, doc.RootElement, checkLayer: true);
        if (errors.Count > 0)
        {
            throw InputRefused(operation.Name, errors);
        }
        await _ask("check", operation.Name, ct).ConfigureAwait(false);
        if (IsMayHaveRun(operation.Name, doc.RootElement))
        {
            throw new DevToolsException(Failure.Unexpected,
                "The dry run's answer didn't say that it was one, so the call may have been carried out.",
                "Look at what it changes before you try again.") { MayHaveRun = true };
        }
        if (_changesets is not null) { DemoNew.Check(operation.Name, doc.RootElement, _content, _changesets); }
        var number = Interlocked.Increment(ref _reviewCounter);
        var previewJson = BuildJson(operation, doc.RootElement, number, dryRun: true, secret: true);
        using var previewDoc = JsonDocument.Parse(previewJson);
        return new DemoReview(this, operation, call, Host.Answers.Read(operation.Name, previewDoc.RootElement),
            Consents.For(_kind, _environment.Url, operation), _now().AddMinutes(10), number)
        {
            Destination = DestinationOf(operation, doc.RootElement),
            NotShown = NotShownOf(operation, previewDoc.RootElement),
            NothingToDo = FetchFiles.Is(operation) ? Host.Fetching.NothingToDo(previewDoc.RootElement) : Adopt.Is(operation) ? Host.Adoption.NothingToDo(previewDoc.RootElement) : null,
        };
    }

    /// <summary>
    /// A review is sent by one call at a time. A second call while it runs, or after it has ended, gives the same
    /// outcome and sends nothing. Only a review whose last sending was Unknown goes on.
    /// </summary>
    /// <param name="progress">Gets a sentence after each step of an operation in several.</param>
    public async Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress = null)
    {
        if (review is not DemoReview mine || !ReferenceEquals(mine.Owner, this))
        {
            throw new ArgumentException("The review wasn't made by this workspace. Nothing was sent.", nameof(review));
        }
        if (mine.NothingToDo is { } nothing)
        {
            return new Outcome.Refused(new DevToolsException(Failure.Refused, $"{nothing} Nothing was sent."));
        }
        if (mine.Consent == Consent.Name && !string.Equals(typedName, mine.Environment.Name, StringComparison.Ordinal))
        {
            return new Outcome.Refused(new DevToolsException(Failure.Refused, $"Type the environment's name, {mine.Environment.Name}, to run this. Nothing was sent."));
        }
        Task<Outcome> run;
        lock (mine.Lock)
        {
            if (mine.Run is null || (mine.Run.IsCompleted && (!mine.Run.IsCompletedSuccessfully || mine.Run.Result is Outcome.Unknown)))
            {
                mine.Run = Task.Run(() => DeliverAsync(mine, progress, ct), CancellationToken.None);
            }
            run = mine.Run;
        }
        return await run.ConfigureAwait(false);
    }

    private async Task<Outcome> DeliverAsync(DemoReview review, IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = _now();
        if (!review.MayHaveRun && now >= review.Until)
        {
            return new Outcome.Stale("The review is too old. Nothing was sent.");
        }
        if (review.MayHaveRun && now >= review.Until.AddHours(23))
        {
            return new Outcome.Unknown("It may have been carried out. It wasn't sent again, because the host no longer remembers the first sending and could do it twice.",
                "Look at what it changes before you check it again.");
        }
        var operation = For(review.Call);
        using var doc = Parse(review.Call);
        if (Stepped.Is(operation))
        {
            return await StepsAsync(review, Str(doc.RootElement, "source"), progress, ct).ConfigureAwait(false);
        }
        try
        {
            await _ask("run", operation.Name, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            review.MayHaveRun = true;
            return Unknown("The waiting was stopped, and not the call.");
        }
        if (operation.Name == "entries.update" && doc.RootElement.TryGetProperty("baseRevision", out var baseRevision)
            && TryInteger(baseRevision, out var revision) && revision == 999)
        {
            var problem = new DevToolsException(Failure.Refused, $"The host refused the input for '{operation.Name}'.", "Read the entry again and use its current revision.")
            {
                Errors = [new InputError("/baseRevision", $"The draft is at revision 8, not {revision}.")],
            };
            return new Outcome.Refused(problem);
        }
        if (IsStale(operation.Name, doc.RootElement))
        {
            return new Outcome.Stale("The changeset has changed since it was checked. Check again and ask again.");
        }
        if (IsLostAnswer(operation.Name, doc.RootElement) && !review.MayHaveRun)
        {
            review.MayHaveRun = true;
            return Unknown("The connection closed before the host answered.");
        }
        var repeated = review.MayHaveRun;
        if (Adopt.Is(operation)) { var adopted = AdoptJson(doc.RootElement); _restored.Adopt(); return new Outcome.Done(Host.Answers.Read(operation.Name, adopted), repeated); }
        if (operation.Name == "changesets.create" && _changesets is not null && Str(doc.RootElement, "id") is null)
        {
            lock (_lock) { if (!_made.ContainsKey(review.Number)) { _made[review.Number] = _changesets.Make(Str(doc.RootElement, "title")).Id; } }
        }
        if (operation.Name == "changesets.addEntry" && _changesets is not null && Guid.TryParse(Str(doc.RootElement, "changeset"), out var to) && Guid.TryParse(Str(doc.RootElement, "entry"), out var added))
        {
            try { _changesets.View(to).Add(added); } catch (DevToolsException e) { return new Outcome.Refused(e); }
        }
        if (_changesets is not null && operation.Name is "entries.create" or "entries.addLocale")
        {
            try
            {
                DemoNew.Check(operation.Name, doc.RootElement, _content, _changesets!);
                lock (_lock) { if (!_made.ContainsKey(review.Number) && DemoNew.Make(operation.Name, doc.RootElement, _content, _changesets!) is { } made) { _made[review.Number] = made; } }
            }
            catch (DevToolsException e) { return new Outcome.Refused(e); }
        }
        var json = BuildJson(operation, doc.RootElement, review.Number, dryRun: false, secret: !repeated);
        if (operation.Name == "changesets.create" && Str(doc.RootElement, "title") is { } title)
        {
            lock (_lock)
            {
                _changesetTitles[ChangesetIdOf(review.Number)] = title;
            }
        }
        return new Outcome.Done(Host.Answers.Read(operation.Name, json), Repeated: repeated,
            Run: operation.Name == "jobs.run" ? RunIdOf(review.Number) : null);
    }

    private async Task<Outcome> StepsAsync(DemoReview review, string? source, IProgress<string>? progress, CancellationToken ct)
    {
        var (steps, files) = (review.Taken ??= Host.Stepping.Of(review.Operation, review.Call, _environment.Url)!, FetchFiles.Is(review.Operation));
        while (true)
        {
            var number = review.Steps + 1;
            try
            {
                await _ask("run", review.Operation.Name, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                review.MayHaveRun = true;
                return steps.Ended(Unknown("The waiting was stopped, and not the call."));
            }
            if (!files && number == 3 && source == "lost-answer" && !review.MayHaveRun)
            {
                review.MayHaveRun = true;
                return steps.Ended(Unknown("The connection closed before the host answered."));
            }
            if (!files && number == 3 && source == "refused")
            {
                return steps.Ended(new Outcome.Refused(new DevToolsException(Failure.Refused, "The source refused this host's token.", "Give the source a new token in this host's configuration.")));
            }
            if (!files && number == PullPages + 1 && source == "needs-confirmation")
            {
                return steps.Ended(new Outcome.Stale("The call needs a confirm token."));
            }
            using var input = Parse(steps.Next);
            var json = files ? FetchFilesJson(input.RootElement, dryRun: false) : SyncPullJson(source, number, dryRun: false);
            var end = steps.Take(new Outcome.Done(Host.Answers.Read(review.Operation.Name, json), review.MayHaveRun));
            (review.Steps, review.MayHaveRun) = (number, false);
            progress?.Report(steps.Progress);
            if (end is not null || ct.IsCancellationRequested)
            {
                return end ?? steps.Stopped();
            }
        }
    }

    private const int PullPages = 4;

    /// <summary>The answer of one step: a page of 25 entries, or what ends the pull.</summary>
    private string SyncPullJson(string? source, int number, bool dryRun) => Json(w =>
    {
        var (pages, waits) = (number <= PullPages, _kind != "development");
        w.WriteStartObject();
        w.WriteString("source", source);
        w.WriteString("step", pages ? "pulled" : waits ? "awaitingApproval" : "published");
        w.WriteString("changeset", SampleChangesetId);
        w.WriteStartArray("applied");
        for (var i = 0; pages && i < 25; i++)
        {
            w.WriteStartObject();
            w.WriteString("entry", _content.Types[0].Id((number * 25) + i));
            w.WriteString("outcome", i % 5 == 0 ? "created" : i % 7 == 0 ? "unchanged" : "updated");
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("conflicts");
        if (number == 2)
        {
            foreach (var (row, reason, detail) in new[] { (3, "changedHere", "The heading was changed here since the last pull."), (8, "missingReference", "It refers to an author that isn't here.") })
            {
                w.WriteStartObject();
                w.WriteString("entry", _content.Types[0].Id(row));
                w.WriteString("type", _content.Types[0].Key);
                w.WriteString("reason", reason);
                w.WriteString("detail", detail);
                w.WriteEndObject();
            }
        }
        w.WriteEndArray();
        w.WriteBoolean("more", pages);
        w.WriteString("cursor", $"84.{number * 25}");
        if (!pages && waits)
        {
            w.WriteString("approvalPath", $"/admin/changesets/{SampleChangesetId}");
        }
        w.WriteBoolean("dryRun", dryRun);
        w.WriteEndObject();
    });

    private static readonly string[] FileNames = ["harbour-winter.jpg", "reading-room.jpg", "timetable.pdf", "market-hall.jpg", "ferry.jpg", "seed-list.pdf", "north-pier.jpg", "opening-hours.pdf"];

    /// <summary>A page of the files that are still at the source. One of them is gone there. The files stay in the list, since the demo keeps nothing of a run.</summary>
    private string FetchFilesJson(JsonElement input, bool dryRun)
    {
        var limit = input.TryGetProperty("limit", out var l) && TryInteger(l, out var given) ? (int)Math.Clamp(given, 1, 100) : 20;
        var after = Str(input, "after");
        var all = _kind != "development" || Str(input, "source") is not (null or "staging") ? [] : Enumerable.Range(0, 48)
            .Select(i => (Hash: Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"file {i}"))), Number: i)).OrderBy(f => f.Hash, StringComparer.Ordinal).ToList();
        var page = all.Where(f => string.CompareOrdinal(f.Hash, after) > 0).Take(limit).ToList();
        var next = page.Count > 0 ? page[^1].Hash : after;
        var total = _kind == "development" ? 48 : 0;
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("files");
            foreach (var (hash, number) in page)
            {
                var gone = !dryRun && number == 7;
                w.WriteStartObject();
                w.WriteString("sha256", hash);
                w.WriteString("source", "staging");
                w.WriteString("asset", _content.Types[0].Id(number));
                w.WriteString("name", FileNames[number % FileNames.Length]);
                w.WriteNumber("size", 180_000 + (number * 37_000));
                w.WriteString("outcome", dryRun ? "wouldFetch" : gone ? "failed" : "fetched");
                WriteNullable(w, "reason", gone ? "missing" : null);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            // What was fetched before this page is no longer at the source.
            w.WriteNumber("left", dryRun ? total : total - all.Count(f => f.Number != 7 && string.CompareOrdinal(f.Hash, next) <= 0));
            WriteNullable(w, "next", next);
            w.WriteBoolean("more", page.Count == limit);
            w.WriteBoolean("dryRun", dryRun);
            w.WriteEndObject();
        });
    }

    /// <summary>What adopting does: nothing when the database is the host's own, and only a new stamp on a production host.</summary>
    private string AdoptJson(JsonElement input) => Json(w =>
    {
        var (own, quiet) = (!_restored.Is, RestoredMode.Quiet(_restored.Is, _kind));
        var keep = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("keepCredentials", out var kept) && kept.ValueKind == JsonValueKind.True;
        w.WriteStartObject();
        w.WriteString("id", IdOf(1, 0x40));
        w.WriteString("name", _environment.Name);
        w.WriteString("kind", _kind);
        w.WriteString("createdAt", "2026-01-05T09:00:00Z");
        w.WriteNull("adoptedAt");
        w.WriteString("configuredName", _environment.Name);
        w.WriteString("configuredKind", _kind);
        w.WriteBoolean("restored", false);
        w.WriteBoolean("outboundOn", true);
        if (own) { w.WriteNull("adoptedFrom"); w.WriteNull("quieted"); w.WriteEndObject(); return; }
        w.WriteStartObject("adoptedFrom");
        w.WriteString("name", _restored.From);
        w.WriteString("kind", _restored.Kind);
        w.WriteEndObject();
        w.WriteStartObject("quieted");
        foreach (var (name, count, credential) in new[]
        {
            ("webhooks", 2, false), ("deliveries", 31, false), ("jobRuns", 1, false), ("recoveryRequests", 0, false),
            ("tokens", 12, true), ("connections", 4, true), ("sessions", 7, true), ("clientSecrets", 1, true), ("links", 3, true),
        }) { w.WriteNumber(name, quiet && !(credential && keep) ? count : 0); }
        if (quiet && !keep) { w.WriteString("keptToken", IdOf(2, 0x40)); } else { w.WriteNull("keptToken"); }
        w.WriteEndObject();
        w.WriteEndObject();
    });

    private string SyncSourcesJson() => DemoListings.SyncSourcesJson(_kind, _environment.Name);

    private static Outcome.Unknown Unknown(string why) =>
        new($"It may have been carried out. {why}", "Ask again: the call is sent with the same key, so that it isn't done twice.");

    private static bool IsLostAnswer(string operation, JsonElement input) =>
        operation == "tokens.create" && Str(input, "name") == LostAnswerName;

    public async Task<FoundEntries> FindAsync(string text, string? type, string? after, CancellationToken ct)
    {
        await _ask("find", text, ct).ConfigureAwait(false);
        var query = text.Trim();
        if (query.Length == 0)
        {
            throw new DevToolsException(Failure.Refused, "Write something to find.", "Write a word, an id or a path.")
            {
                Errors = [new InputError("", "Write a word, an id or a path.")],
            };
        }
        var offset = 0;
        if (after is not null && (!int.TryParse(after, NumberStyles.Integer, CultureInfo.InvariantCulture, out offset) || offset < 0))
        {
            throw new DevToolsException(Failure.Refused, "This is not a page that the demo gave.", "Ask again from the first page.")
            {
                Errors = [new InputError("/after", "Not a page from FindAsync.")],
            };
        }
        if (type is not null && _content.Types.All(t => t.Key != type))
        {
            throw new DevToolsException(Failure.NotFound, $"There is no content type '{type}'.", $"The types are: {string.Join(", ", _content.Types.Select(t => t.Key))}.");
        }

        var wanted = offset + PageSize + 1;
        var matches = new List<FoundEntry>();
        var seen = new HashSet<Guid>();
        void Add(DemoType t, int row, string? snippet)
        {
            if (matches.Count >= wanted || (type is not null && t.Key != type))
            {
                return;
            }
            var id = t.Id(row);
            if (!seen.Add(id))
            {
                return;
            }
            matches.Add(new FoundEntry(new EntryRef(id, t.Key, t.Title(row)), "en", t.Status(row), UrlOf(t, row), snippet));
        }

        if (Guid.TryParse(query, out var id))
        {
            foreach (var t in _content.Types)
            {
                if (t.RowOf(id) is { } row)
                {
                    Add(t, row, null);
                    break;
                }
            }
        }
        if (PathOf(query) is { } path)
        {
            foreach (var t in _content.Types)
            {
                if (t.Key == "tag" || t.Key == "author" || t.Key == "image")
                {
                    continue;
                }
                for (var row = 0; row < t.Count && matches.Count < wanted; row++)
                {
                    if (UrlOf(t, row) is { } url && new Uri(url).AbsolutePath.Equals(path, StringComparison.OrdinalIgnoreCase))
                    {
                        Add(t, row, null);
                    }
                }
            }
            foreach (var t in _content.Types)
            {
                if (t.Key == "tag" || t.Key == "author" || t.Key == "image")
                {
                    continue;
                }
                for (var row = 0; row < t.Count && matches.Count < wanted; row++)
                {
                    if (UrlOf(t, row) is { } url && new Uri(url).AbsolutePath.StartsWith(path, StringComparison.OrdinalIgnoreCase))
                    {
                        Add(t, row, null);
                    }
                }
            }
        }
        foreach (var t in _content.Types)
        {
            for (var row = 0; row < t.Count && matches.Count < wanted; row++)
            {
                if (t.Title(row).Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    Add(t, row, t.Title(row));
                }
            }
        }

        var page = matches.Skip(offset).Take(PageSize).ToList();
        var next = matches.Count > offset + PageSize ? (offset + PageSize).ToString(CultureInfo.InvariantCulture) : null;
        return new FoundEntries(page, next);
    }

    private static string? PathOf(string text)
    {
        if (text.StartsWith('/'))
        {
            var at = text.IndexOfAny(['?', '#']);
            return at < 0 ? text : text[..at];
        }
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            return uri.AbsolutePath;
        }
        return null;
    }

    private Operation For(OperationCall call)
    {
        var operation = _operations.FirstOrDefault(o => o.Name == call.Operation)
            ?? throw new DevToolsException(Failure.NotFound, $"There is no operation '{call.Operation}' in the demo.", "Ask for the list of operations first.");
        if (operation.Name != "jobs.run")
        {
            return operation;
        }
        if (TryRead(call.Json, out var doc))
        {
            using (doc)
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object && Str(doc.RootElement, "job") is { Length: > 0 } job && JobNames.Contains(job))
                {
                    return operation with { Inputs = [.. operation.Inputs, JobInput] };
                }
            }
        }
        return operation;
    }

    private static bool TryRead(string json, out JsonDocument doc)
    {
        try
        {
            doc = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            doc = null!;
            return false;
        }
    }

    private static JsonDocument Parse(OperationCall call)
    {
        try
        {
            return JsonDocument.Parse(call.Json);
        }
        catch (JsonException e)
        {
            throw new DevToolsException(Failure.Refused, "The input isn't valid JSON.", "Write the input as a JSON object.", e)
            {
                Errors = [new InputError("", "The input isn't valid JSON.")],
            };
        }
    }

    private static DevToolsException InputRefused(string name, IReadOnlyList<InputError> errors) =>
        new(Failure.Refused, $"The input for '{name}' is invalid.", "Correct the values and try again.") { Errors = errors };

    private static bool IsStale(string operation, JsonElement input) =>
        operation == "changesets.publish" && Str(input, "contentHash") == "sha256:stale";

    private static bool IsMayHaveRun(string operation, JsonElement input) =>
        operation == "schema.apply" && Str(input, "plan") == "sha256:no-dry-run";

    private List<InputError> Validate(Operation operation, JsonElement input, bool checkLayer)
    {
        var errors = new List<InputError>();
        if (input.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new InputError("", "The input must be a JSON object."));
            return errors;
        }
        ValidateFields(operation.Inputs, input, "", errors);
        if (checkLayer && operation.Layer == Layer.Named)
        {
            var changeset = Str(input, "changeset");
            var target = Str(input, "target");
            if (string.IsNullOrWhiteSpace(changeset) && target != "shared" && !errors.Any(e => e.Pointer is "/changeset" or "/target"))
            {
                if (target is { Length: > 0 })
                {
                    errors.Add(new InputError("/target", "The target must be \"shared\"."));
                }
                else
                {
                    errors.Add(new InputError("/changeset", operation.Inputs.Any(i => i.Key == "target")
                        ? "Name a changeset, or set target to \"shared\"."
                        : "Name a changeset."));
                }
            }
        }
        return errors;
    }

    private void ValidateFields(IReadOnlyList<Input> fields, JsonElement obj, string prefix, List<InputError> errors)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (!fields.Any(f => f.Key == property.Name))
            {
                errors.Add(new InputError(prefix + "/" + Escape(property.Name), $"'{property.Name}' isn't an input here."));
            }
        }
        foreach (var field in fields)
        {
            var pointer = prefix + "/" + Escape(field.Key);
            if (!obj.TryGetProperty(field.Key, out var value))
            {
                if (field.Required)
                {
                    errors.Add(new InputError(pointer, "This is required."));
                }
                continue;
            }
            if (value.ValueKind == JsonValueKind.Null)
            {
                if (field.Required && !field.Nullable)
                {
                    errors.Add(new InputError(pointer, "This is required."));
                }
                else if (!field.Nullable)
                {
                    errors.Add(new InputError(pointer, "null isn't a value here."));
                }
                continue;
            }
            if (field.Many)
            {
                if (value.ValueKind != JsonValueKind.Array)
                {
                    errors.Add(new InputError(pointer, "This must be a list."));
                    continue;
                }
                var count = value.GetArrayLength();
                if (field.MaxLength is { } max && count > max)
                {
                    errors.Add(new InputError(pointer, $"At most {max} items."));
                }
                var one = field with { Many = false, MaxLength = null };
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    var itemPointer = pointer + "/" + index.ToString(CultureInfo.InvariantCulture);
                    if (item.ValueKind == JsonValueKind.Null)
                    {
                        if (!field.Nullable)
                        {
                            errors.Add(new InputError(itemPointer, "null isn't a value here."));
                        }
                    }
                    else
                    {
                        ValidateValue(one, item, itemPointer, errors);
                    }
                    index++;
                }
                continue;
            }
            ValidateValue(field, value, pointer, errors);
        }
    }

    private void ValidateValue(Input field, JsonElement value, string pointer, List<InputError> errors)
    {
        switch (field.Kind)
        {
            case InputKind.Text:
                if (value.ValueKind != JsonValueKind.String)
                {
                    errors.Add(new InputError(pointer, "This must be text."));
                    return;
                }
                var text = value.GetString() ?? "";
                if (field.Required && string.IsNullOrWhiteSpace(text))
                {
                    errors.Add(new InputError(pointer, "This can't be empty."));
                }
                else if (field.MaxLength is { } max && text.Length > max)
                {
                    errors.Add(new InputError(pointer, $"At most {max} characters."));
                }
                break;
            case InputKind.Integer:
                if (!TryInteger(value, out var number))
                {
                    errors.Add(new InputError(pointer, "This must be a whole number."));
                    return;
                }
                if (field.Minimum is { } minimum && number < minimum)
                {
                    errors.Add(new InputError(pointer, $"At least {minimum}."));
                }
                if (field.Maximum is { } maximum && number > maximum)
                {
                    errors.Add(new InputError(pointer, $"At most {maximum}."));
                }
                break;
            case InputKind.Number:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var real))
                {
                    errors.Add(new InputError(pointer, "This must be a number."));
                    return;
                }
                if (field.Minimum is { } low && real < low)
                {
                    errors.Add(new InputError(pointer, $"At least {low}."));
                }
                if (field.Maximum is { } high && real > high)
                {
                    errors.Add(new InputError(pointer, $"At most {high}."));
                }
                break;
            case InputKind.Switch:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    errors.Add(new InputError(pointer, "This must be true or false."));
                }
                break;
            case InputKind.Time:
                if (value.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                {
                    errors.Add(new InputError(pointer, "This must be a date and time."));
                }
                break;
            case InputKind.Choice:
                if (!MatchesChoice(value, field.Choices))
                {
                    errors.Add(new InputError(pointer, "It must be one of: " + string.Join(", ", field.Choices.Select(c => c.Text)) + "."));
                }
                break;
            case InputKind.Id:
            case InputKind.Entry:
            case InputKind.Changeset:
                if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                {
                    errors.Add(new InputError(pointer, "This must be a value."));
                }
                break;
            case InputKind.Type:
                if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                {
                    errors.Add(new InputError(pointer, "Choose a content type."));
                    return;
                }
                var typeKey = value.GetString()!;
                if (_content.Types.All(t => t.Key != typeKey))
                {
                    errors.Add(new InputError(pointer, $"There is no content type '{typeKey}'. The types are: {string.Join(", ", _content.Types.Select(t => t.Key))}."));
                }
                break;
            case InputKind.Site:
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not ("main" or "docs"))
                {
                    errors.Add(new InputError(pointer, "The sites are: main, docs."));
                }
                break;
            case InputKind.Locale:
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not ("en" or "nb"))
                {
                    errors.Add(new InputError(pointer, "The locales are: en, nb."));
                }
                break;
            case InputKind.Object:
                if (value.ValueKind != JsonValueKind.Object)
                {
                    errors.Add(new InputError(pointer, "This must be an object."));
                    return;
                }
                ValidateFields(field.Fields, value, pointer, errors);
                break;
            case InputKind.Json:
                break;
        }
    }

    private static bool TryInteger(JsonElement value, out long number)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out number))
            {
                return true;
            }
            if (value.TryGetDouble(out var real) && real == Math.Truncate(real) && real >= long.MinValue && real <= long.MaxValue)
            {
                number = (long)real;
                return true;
            }
        }
        number = 0;
        return false;
    }

    private static bool MatchesChoice(JsonElement value, IReadOnlyList<Aronia.DevTools.Core.Choice> choices)
    {
        foreach (var choice in choices)
        {
            using var doc = JsonDocument.Parse(choice.Json);
            var wanted = doc.RootElement;
            if (wanted.ValueKind == JsonValueKind.String && value.ValueKind == JsonValueKind.String && value.GetString() == wanted.GetString())
            {
                return true;
            }
            if (wanted.ValueKind == JsonValueKind.Number && value.ValueKind == JsonValueKind.Number && value.GetDouble() == wanted.GetDouble())
            {
                return true;
            }
            if (wanted.ValueKind == JsonValueKind.True && value.ValueKind == JsonValueKind.True)
            {
                return true;
            }
            if (wanted.ValueKind == JsonValueKind.False && value.ValueKind == JsonValueKind.False)
            {
                return true;
            }
        }
        return false;
    }

    private static string Escape(string text) => text.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private Destination? DestinationOf(Operation operation, JsonElement input)
    {
        if (operation.Layer == Layer.None)
        {
            return null;
        }
        if (Str(input, "changeset") is { Length: > 0 } changeset)
        {
            var id = ToGuid(changeset);
            lock (_lock)
            {
                return new Destination(id, _changesetTitles.TryGetValue(changeset, out var title) ? title : "Changeset " + changeset);
            }
        }
        return new Destination(null, "The shared draft");
    }

    private static Guid ToGuid(string text)
    {
        if (Guid.TryParse(text, out var id))
        {
            return id;
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static IReadOnlyList<string> NotShownOf(Operation operation, JsonElement answer)
    {
        var sentences = new List<string>();
        if (SyncPull.Is(operation))
        {
            sentences.Add(Host.Pull.NotShown);
        }
        if (FetchFiles.Is(operation))
        {
            sentences.AddRange(Host.Fetching.NotShown(answer));
        }
        if (operation.Name == "jobs.run")
        {
            sentences.Add("The dry run only shows that the job can be queued, and not what the job will do.");
        }
        if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array
            && warnings.EnumerateArray().Any(w => w.ValueKind == JsonValueKind.Object && Str(w, "code") == "notDryRun"))
        {
            sentences.Add("The plan is too large for a dry run, so its steps weren't tried.");
        }
        if (answer.ValueKind == JsonValueKind.Object && (Str(answer, "secret") ?? Str(answer, "token") ?? Str(answer, "link")) is not null)
        {
            sentences.Add("The secret or link in this dry run never works. The real one is shown once, when the call is done.");
        }
        return sentences;
    }

    private string BuildJson(Operation operation, JsonElement input, int number, bool dryRun, bool secret) => operation.Name switch
    {
        "entries.find" => EntriesFindJson(input, out _),
        "entries.get" => EntriesGetJson(input),
        "statistics.pages" => StatisticsJson(input),
        "entries.update" => EntryWriteJson(operation, input, number, dryRun, "update"),
        "entries.create" => EntryWriteJson(operation, input, number, dryRun, "create"),
        "entries.addLocale" => EntryWriteJson(operation, input, number, dryRun, "language"),
        "entries.publish" => EntryWriteJson(operation, input, number, dryRun, "publish"),
        "entries.delete" => EntryWriteJson(operation, input, number, dryRun, "delete"),
        "entries.move" => EntryWriteJson(operation, input, number, dryRun, "move"),
        "drafts.resolveConflicts" => EntryWriteJson(operation, input, number, dryRun, "conflicts"),
        "changesets.create" or "changesets.addEntry" => ChangesetJson(input, number, "open"),
        "changesets.publish" => ChangesetPublishJson(input, number, dryRun),
        "changesets.approve" => ChangesetJson(input, number, "approved"),
        "jobs.run" => JobRunJson(input, number),
        "tokens.create" => TokenJson(input, number, dryRun, secret),
        "webhooks.test" => WebhookTestJson(input, number),
        "schema.apply" => SchemaApplyJson(dryRun),
        "system.reset" => SystemResetJson(dryRun),
        "forms.list" => """{"items":[]}""",
        SyncPull.Name => SyncPullJson(Str(input, "source"), 1, dryRun),
        FetchFiles.Name => FetchFilesJson(input, dryRun),
        Adopt.Name => AdoptJson(input),
        _ => "{}",
    };

    private static Guid IdOf(int number, byte tail) =>
        new(0x0195f3a2, 0x5b1c, 0x7d2e, 0x8f, 0x3a, 0x4b, 0x5c, 0x6d, 0x7e, (byte)(number >> 8), tail);

    private static Guid RunIdOf(int number) => IdOf(number, 0x30);

    private string ChangesetIdOf(int number) => _made.TryGetValue(number, out var made) ? made.ToString() : "cs-" + (1000 + number).ToString(CultureInfo.InvariantCulture);

    private static string SecretOf(int number, string kind)
    {
        var prefix = kind switch { "service" => "ars_", "read" => "arr_", _ => "aru_" };
        return prefix + "demo_" + number.ToString("x8", CultureInfo.InvariantCulture);
    }

    private string EntriesFindJson(JsonElement input, out Guid? first)
    {
        var typeKeys = StringsOf(input, "type");
        var q = Str(input, "q");
        var site = Str(input, "site");
        var limit = input.TryGetProperty("limit", out var l) && TryInteger(l, out var n) ? (int)Math.Clamp(n, 1, 100) : 20;
        var offset = Str(input, "cursor") is { } cursor && int.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? Math.Max(0, parsed) : 0;
        var all = new List<(DemoType Type, int Row)>();
        foreach (var t in _content.Types)
        {
            if (typeKeys.Count > 0 && !typeKeys.Contains(t.Key))
            {
                continue;
            }
            for (var row = 0; row < t.Count; row++)
            {
                if (site is not null && t.Key is not ("article" or "docPage" or "landingPage"))
                {
                    continue;
                }
                if (q is { Length: > 0 } && !t.Title(row).Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                all.Add((t, row));
                if (all.Count >= offset + limit + 1)
                {
                    break;
                }
            }
            if (all.Count >= offset + limit + 1)
            {
                break;
            }
        }
        var page = all.Skip(offset).Take(limit).ToList();
        first = page.Count > 0 ? page[0].Type.Id(page[0].Row) : null;
        var next = all.Count > offset + limit ? (offset + limit).ToString(CultureInfo.InvariantCulture) : null;
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("items");
            foreach (var (t, row) in page)
            {
                WriteSummary(w, t, row);
            }
            w.WriteEndArray();
            WriteNullable(w, "next", next);
            w.WriteEndObject();
        });
    }

    private RecordDetail ReadEntries(JsonElement input)
    {
        var json = EntriesFindJson(input, out var first);
        var detail = Host.Answers.Read("entries.find", json);
        return first is { } id
            ? detail with { Actions = [new OperationAction("Read the first entry", new OperationCall("entries.get", $"{{\"entry\":\"{id}\"}}"))] }
            : detail;
    }

    private string EntriesGetJson(JsonElement input)
    {
        var text = Str(input, "entry") ?? "";
        if (!Guid.TryParse(text, out var id))
        {
            throw new DevToolsException(Failure.NotFound, $"There is no entry '{text}'.", "Use an entry's id.");
        }
        var detail = _content.Detail(id, Str(input, "locale"));
        using var fields = JsonDocument.Parse(detail.Json);
        var at = _now();
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("id", id);
            w.WriteString("type", detail.Type);
            WriteNullable(w, "locale", detail.Locale);
            w.WriteStartObject("sys");
            w.WriteString("site", "main");
            w.WriteStartArray("visibility"); w.WriteStringValue("public"); w.WriteEndArray();
            w.WriteStartArray("effectiveVisibility"); w.WriteStartArray(); w.WriteStringValue("public"); w.WriteEndArray(); w.WriteEndArray();
            w.WriteNull("version");
            w.WriteNumber("revision", 8);
            w.WriteString("status", detail.Status);
            w.WriteString("title", detail.Title);
            WriteNullable(w, "url", detail.Url);
            w.WriteStartObject("alternates"); w.WriteEndObject();
            WriteStrings(w, "locales", detail.Locales);
            w.WriteString("createdAt", at.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("updatedAt", at.ToString("O", CultureInfo.InvariantCulture));
            w.WriteNull("publishedAt");
            w.WriteNull("firstPublishedAt");
            w.WriteNull("parent");
            w.WriteEndObject();
            w.WritePropertyName("fields");
            if (fields.RootElement.TryGetProperty("fields", out var value))
            {
                value.WriteTo(w);
            }
            else
            {
                w.WriteStartObject();
                w.WriteEndObject();
            }
            w.WriteEndObject();
        });
    }

    private RecordDetail ReadEntry(JsonElement input)
    {
        var json = EntriesGetJson(input);
        var detail = _content.Detail(Guid.Parse(Str(input, "entry")!), Str(input, "locale"));
        return Host.Answers.Read("entries.get", json) with { Actions = detail.Actions };
    }

    private string StatisticsJson(JsonElement input)
    {
        var site = Str(input, "site") ?? "main";
        var days = input.TryGetProperty("days", out var d) && TryInteger(d, out var n) ? (int)n : 28;
        var now = _now();
        var to = now.UtcDateTime.Date;
        var from = to.AddDays(-(days - 1));
        var article = _content["article"];
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("site", site);
            w.WriteString("from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            w.WriteString("to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            w.WriteStartArray("items");
            for (var i = 0; i < 5; i++)
            {
                var row = i * 17;
                var views = 1200 - i * 173;
                w.WriteStartObject();
                w.WriteStartObject("entry");
                w.WriteString("id", article.Id(row));
                w.WriteString("type", article.Key);
                w.WriteString("locale", "en");
                w.WriteString("title", article.Title(row));
                WriteNullable(w, "url", UrlOf(article, row));
                w.WriteEndObject();
                w.WriteNumber("views", views);
                w.WriteNumber("change", Math.Round(0.24 - i * 0.07, 2));
                w.WriteStartArray("viewSeries");
                for (var day = 0; day < days; day++)
                {
                    w.WriteNumberValue(20 + (row + day * 3) % 40);
                }
                w.WriteEndArray();
                w.WriteNumber("fetches", views / 9);
                w.WriteString("published", "2026-11-02T08:00:00Z");
                w.WriteNull("lastAiSearchFetch");
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartObject("counts");
            w.WriteNumber("all", 5);
            w.WriteNumber("rising", 3);
            w.WriteNumber("falling", 2);
            w.WriteEndObject();
            w.WriteNull("cursor");
            w.WriteEndObject();
        });
    }

    private RecordDetail ReadStatistics(JsonElement input) => Host.Answers.Read("statistics.pages", StatisticsJson(input));

    private (DemoType Type, int Row, Guid Id, string Title, string Status, string? Url, string Locale) Resolve(JsonElement input, string kind)
    {
        var locale = Str(input, "locale") ?? "en";
        if (kind == "create")
        {
            var typeKey = Str(input, "type") ?? "article";
            var type = _content.Types.FirstOrDefault(t => t.Key == typeKey) ?? _content["article"];
            var id = Str(input, "id") is { } given && Guid.TryParse(given, out var givenId) ? givenId : SampleEntryId;
            var fields = input.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
            var title = fields.ValueKind == JsonValueKind.Object && (Str(fields, "heading") ?? Str(fields, "name") ?? Str(fields, "title")) is { Length: > 0 } name
                ? name : "New " + typeKey;
            return (type, 0, id, title, "draft", UrlOf(type, 0), locale);
        }
        var text = Str(input, "entry");
        var fallback = _content["article"];
        if (text is not null && Guid.TryParse(text, out var entryId))
        {
            foreach (var t in _content.Types)
            {
                if (t.RowOf(entryId) is { } row)
                {
                    return (t, row, entryId, t.Title(row), t.Status(row), UrlOf(t, row), locale);
                }
            }
            return (fallback, 0, entryId, fallback.Title(0), fallback.Status(0), UrlOf(fallback, 0), locale);
        }
        return (fallback, 0, fallback.Id(0), fallback.Title(0), fallback.Status(0), UrlOf(fallback, 0), locale);
    }

    private static string PathFor(string title, string type, string locale)
    {
        var url = UrlFor(title, type, locale);
        return url.Length == 0 ? "/" : new Uri(url).AbsolutePath;
    }

    private string EntryWriteJson(Operation operation, JsonElement input, int number, bool dryRun, string kind)
    {
        var entry = Resolve(input, kind);
        if (kind == "create" && _made.TryGetValue(number, out var made)) { entry.Id = made; }
        var destination = DestinationOf(operation, input);
        var changes = kind == "conflicts" ? Resolutions(input) : ChangesOf(input);
        var at = _now();
        var revision = input.TryGetProperty("baseRevision", out var b) && TryInteger(b, out var baseRevision) ? baseRevision + 1 : 8;
        var status = kind switch { "publish" => "published", "delete" => "unpublished", _ => "changed" };
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("entry");
            w.WriteString("id", entry.Id);
            w.WriteString("type", entry.Type.Key);
            w.WriteString("locale", entry.Locale);
            w.WriteStartObject("sys");
            w.WriteString("site", "main");
            w.WriteStartArray("visibility"); w.WriteStringValue("public"); w.WriteEndArray();
            w.WriteStartArray("effectiveVisibility"); w.WriteStartArray(); w.WriteStringValue("public"); w.WriteEndArray(); w.WriteEndArray();
            w.WriteNull("version");
            w.WriteNumber("revision", revision);
            w.WriteString("status", status);
            w.WriteString("title", entry.Title);
            WriteNullable(w, "url", entry.Url);
            w.WriteStartObject("alternates"); w.WriteEndObject();
            w.WriteStartArray("locales"); w.WriteStringValue("en"); w.WriteStringValue("nb"); w.WriteEndArray();
            var stamp = at.ToString("O", CultureInfo.InvariantCulture);
            w.WriteString("createdAt", stamp);
            w.WriteString("updatedAt", stamp);
            w.WriteNull("publishedAt");
            w.WriteNull("firstPublishedAt");
            w.WriteNull("parent");
            w.WriteEndObject();
            w.WriteStartObject("fields");
            foreach (var change in changes)
            {
                if (change.Draft is null) { w.WriteNull(change.Key); } else { w.WriteString(change.Key, change.Draft); }
            }
            w.WriteEndObject();
            w.WriteEndObject();
            WriteTarget(w, destination);
            if (kind is "publish" or "delete")
            {
                w.WriteNull("draft");
            }
            else
            {
                w.WriteStartObject("draft");
                w.WriteNumber("revision", revision);
                WriteStrings(w, "changedFields", changes.Select(c => c.Key));
                w.WriteStartArray("conflicts"); w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteStartArray("otherLocales"); w.WriteEndArray();
            WriteChanges(w, changes);
            w.WriteStartArray("sideEffects"); w.WriteEndArray();
            w.WriteStartArray("warnings");
            foreach (var (path, message) in kind is "create" or "language" ? DemoNew.Warnings(input, entry.Type, kind == "language") : [])
            {
                w.WriteStartObject();
                w.WriteString("code", "requiredMissing");
                w.WriteString("path", path);
                w.WriteString("message", message);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartObject("links");
            WriteNullable(w, "preview", $"https://www.example.com/admin/preview/{entry.Id}");
            w.WriteString("admin", $"https://admin.example.com/admin/entries/{entry.Id}");
            WriteNullable(w, "live", entry.Url);
            w.WriteEndObject();
            if (kind == "delete") { WriteUndo(w, "entries.restore", entry.Id); }
            else if (kind is "update" or "create" or "conflicts") { WriteUndo(w, "entries.update", entry.Id); }
            else { w.WriteNull("undo"); }
            if (kind == "publish")
            {
                w.WriteStartObject("published");
                w.WriteString("version", IdOf(number, 0x50).ToString());
                w.WriteNumber("number", revision);
                w.WriteStartArray("routes");
                w.WriteStartObject();
                w.WriteString("site", "main");
                w.WriteString("locale", entry.Locale);
                w.WriteString("path", PathFor(entry.Title, entry.Type.Key, entry.Locale));
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteStartArray("parts");
                w.WriteStartObject();
                w.WriteString("locale", entry.Locale);
                w.WriteString("version", IdOf(number, 0x50).ToString());
                w.WriteNumber("number", revision);
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteStartArray("locales"); w.WriteStringValue(entry.Locale); w.WriteEndArray();
                w.WriteEndObject();
            }
            else
            {
                w.WriteNull("published");
            }
            if (kind == "move")
            {
                w.WriteStartObject("moved");
                w.WriteStartArray("routes");
                w.WriteStartObject();
                w.WriteString("entry", entry.Id);
                w.WriteString("site", "main");
                w.WriteString("locale", entry.Locale);
                w.WriteString("from", entry.Url is null ? "/" : new Uri(entry.Url).AbsolutePath);
                w.WriteString("to", PathFor(entry.Title, entry.Type.Key, entry.Locale));
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteNumber("total", 1);
                w.WriteEndObject();
            }
            else
            {
                w.WriteNull("moved");
            }
            w.WriteNull("visibility");
            w.WriteBoolean("unchanged", false);
            w.WriteBoolean("dryRun", dryRun);
            w.WriteEndObject();
        });
    }

    private string ChangesetJson(JsonElement input, int number, string state)
    {
        var id = Str(input, "id") is { Length: > 0 } given ? given : Str(input, "changeset") ?? ChangesetIdOf(number);
        var title = Str(input, "title") ?? TitleFor(id);
        var kind = Str(input, "kind") ?? "named";
        var at = _now().ToString("O", CultureInfo.InvariantCulture);
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("id", id);
            w.WriteString("title", title);
            WriteNullable(w, "description", Str(input, "description"));
            w.WriteNull("mayRename");
            w.WriteString("kind", kind);
            w.WriteString("state", state);
            WriteOwner(w);
            w.WriteNull("publishAt");
            w.WriteNull("wantedPublishAt");
            w.WriteNumber("version", state == "open" ? 1 : 5);
            w.WriteString("contentHash", "sha256:0f1e2d");
            w.WriteString("createdAt", at);
            w.WriteString("updatedAt", at);
            WriteNullable(w, "publishedAt", state == "published" ? at : null);
            w.WriteNull("failure");
            w.WriteStartArray("entries"); w.WriteEndArray();
            w.WriteNumber("conflicts", 0);
            w.WriteStartObject("review");
            w.WriteNull("requested");
            w.WriteStartArray("approvals"); w.WriteEndArray();
            w.WriteNull("rejected");
            w.WriteBoolean("approved", state == "approved");
            w.WriteBoolean("approvalStale", false);
            w.WriteString("approvalPath", "/admin/changesets/" + id);
            w.WriteEndObject();
            w.WriteStartArray("sites"); w.WriteStringValue("main"); w.WriteEndArray();
            w.WriteStartArray("warnings"); w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private string ChangesetPublishJson(JsonElement input, int number, bool dryRun)
    {
        var id = Str(input, "changeset") ?? SampleChangesetId.ToString();
        var title = TitleFor(id);
        var version = input.TryGetProperty("version", out var v) && TryInteger(v, out var n) ? n + 1 : 5;
        var at = _now().ToString("O", CultureInfo.InvariantCulture);
        var article = _content["article"];
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("changeset");
            w.WriteString("id", id);
            w.WriteString("title", title);
            w.WriteString("description", "Landing page and articles");
            w.WriteNull("mayRename");
            w.WriteString("kind", "named");
            w.WriteString("state", "published");
            WriteOwner(w);
            w.WriteNull("publishAt");
            w.WriteNull("wantedPublishAt");
            w.WriteNumber("version", version);
            w.WriteString("contentHash", "sha256:0f1e2d");
            w.WriteString("createdAt", at);
            w.WriteString("updatedAt", at);
            w.WriteString("publishedAt", at);
            w.WriteNull("failure");
            w.WriteStartArray("entries"); w.WriteEndArray();
            w.WriteNumber("conflicts", 0);
            w.WriteStartObject("review");
            w.WriteNull("requested");
            w.WriteStartArray("approvals"); w.WriteEndArray();
            w.WriteNull("rejected");
            w.WriteBoolean("approved", false);
            w.WriteBoolean("approvalStale", false);
            w.WriteString("approvalPath", "/admin/changesets/" + id);
            w.WriteEndObject();
            w.WriteStartArray("sites"); w.WriteStringValue("main"); w.WriteEndArray();
            w.WriteStartArray("warnings"); w.WriteEndArray();
            w.WriteEndObject();
            w.WriteStartArray("entries");
            for (var i = 0; i < 2; i++)
            {
                var row = i * 17;
                w.WriteStartObject();
                w.WriteString("entry", article.Id(row));
                w.WriteString("type", article.Key);
                w.WriteStartArray("published");
                w.WriteStartObject();
                w.WriteString("locale", "en");
                w.WriteString("version", IdOf(number + i + 1, 0x60).ToString());
                w.WriteNumber("number", 8 + i);
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteStartArray("unpublished"); w.WriteEndArray();
                w.WriteString("lifecycle", "published");
                w.WriteStartArray("routes");
                w.WriteStartObject();
                w.WriteString("site", "main");
                w.WriteString("locale", "en");
                w.WriteString("path", PathFor(article.Title(row), article.Key, "en"));
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteBoolean("dryRun", dryRun);
            w.WriteStartArray("warnings"); w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private string JobRunJson(JsonElement input, int number)
    {
        var job = Str(input, "job") ?? JobNames[0];
        var at = _now().ToString("O", CultureInfo.InvariantCulture);
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("id", RunIdOf(number));
            w.WriteString("job", job);
            w.WriteString("trigger", "manual");
            w.WriteString("state", "queued");
            w.WriteNumber("attempts", 0);
            w.WriteStartObject("actor");
            w.WriteString("kind", "user");
            w.WriteString("id", "user-ines");
            w.WriteString("client", "aronia-devtools");
            w.WriteString("name", "Ines Moe");
            w.WriteNull("origin");
            w.WriteEndObject();
            w.WriteString("createdAt", at);
            w.WriteNull("startedAt");
            w.WriteNull("finishedAt");
            w.WriteNull("result");
            w.WriteNull("error");
            if (input.TryGetProperty("input", out var jobInput) && jobInput.ValueKind != JsonValueKind.Null)
            {
                w.WritePropertyName("input");
                jobInput.WriteTo(w);
            }
            else
            {
                w.WriteNull("input");
            }
            w.WriteNull("key");
            w.WriteString("concurrencyKey", job);
            w.WriteString("notBefore", at);
            w.WriteEndObject();
        });
    }

    private string TokenJson(JsonElement input, int number, bool dryRun, bool secret)
    {
        var name = Str(input, "name") ?? "Token";
        var kind = Str(input, "kind") ?? "personal";
        var scopes = StringsOf(input, "scopes");
        if (scopes.Count == 0)
        {
            scopes = ["content:read"];
        }
        var site = Str(input, "site");
        var at = _now();
        var expires = Str(input, "expiresAt") ?? at.AddDays(90).ToString("O", CultureInfo.InvariantCulture);
        var value = dryRun ? DryRunSecret : secret ? SecretOf(number, kind) : null;
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("token");
            w.WriteString("id", IdOf(number, 0x10));
            w.WriteString("kind", kind);
            w.WriteString("name", name);
            w.WriteString("display", name);
            w.WriteString("user", "user-ines");
            w.WriteNull("client");
            w.WriteBoolean("agent", input.TryGetProperty("agent", out var agent) && agent.ValueKind == JsonValueKind.True);
            WriteStrings(w, "scopes", scopes);
            w.WriteStartArray("roles"); w.WriteEndArray();
            WriteNullable(w, "site", site);
            w.WriteString("createdAt", at.ToString("O", CultureInfo.InvariantCulture));
            WriteNullable(w, "expiresAt", expires);
            w.WriteNull("lastUsedAt");
            w.WriteNull("revokedAt");
            w.WriteEndObject();
            WriteNullable(w, "secret", value);
            w.WriteNull("url");
            w.WriteEndObject();
        });
    }

    private string WebhookTestJson(JsonElement input, int number)
    {
        var webhook = Str(input, "webhook") ?? "webhook-0";
        var at = _now().ToString("O", CultureInfo.InvariantCulture);
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("id", IdOf(number, 0x40));
            w.WriteString("webhook", webhook);
            w.WriteString("messageId", "msg_demo_" + number.ToString("x4", CultureInfo.InvariantCulture));
            w.WriteNull("eventId");
            w.WriteString("type", "webhook.test");
            w.WriteString("state", "succeeded");
            w.WriteNumber("attempts", 1);
            w.WriteNumber("lastStatus", 200);
            w.WriteString("lastResponse", "ok");
            w.WriteNull("lastError");
            w.WriteString("createdAt", at);
            w.WriteString("nextAttemptAt", at);
            w.WriteString("deliveredAt", at);
            w.WriteNull("payload");
            w.WriteEndObject();
        });
    }

    private string SchemaApplyJson(bool dryRun) => Json(w =>
    {
        w.WriteStartObject();
        w.WriteBoolean("applied", true);
        w.WriteNumber("revision", 12);
        w.WriteString("hash", "sha256:4be1");
        w.WriteStartObject("plan");
        w.WriteNumber("version", 1);
        w.WriteStartArray("steps"); w.WriteEndArray();
        w.WriteEndObject();
        w.WriteBoolean("dryRun", dryRun);
        w.WriteEndObject();
    });

    private string SystemResetJson(bool dryRun)
    {
        var count = _content.Types.Sum(t => t.Count);
        return Json(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("entries", count);
            w.WriteBoolean("dryRun", dryRun);
            w.WriteEndObject();
        });
    }

    private static List<FieldChange> ChangesOf(JsonElement input)
    {
        var list = new List<FieldChange>();
        if (input.TryGetProperty("set", out var set) && set.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in set.EnumerateObject())
            {
                list.Add(new FieldChange(property.Name, null, TextOf(property.Value)));
            }
        }
        else if (input.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in fields.EnumerateObject())
            {
                list.Add(new FieldChange(property.Name, null, TextOf(property.Value)));
            }
        }
        return list;
    }

    private static List<FieldChange> Resolutions(JsonElement input)
    {
        var list = new List<FieldChange>();
        if (input.TryGetProperty("resolutions", out var resolutions) && resolutions.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in resolutions.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && Str(item, "field") is { } field)
                {
                    list.Add(new FieldChange(field, null, Str(item, "take")));
                }
            }
        }
        return list;
    }

    private static string TextOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Null => "null",
        _ => value.GetRawText(),
    };

    private static void WriteOwner(Utf8JsonWriter w)
    {
        w.WriteStartObject("owner");
        w.WriteString("kind", "user");
        w.WriteString("id", "user-ines");
        w.WriteString("client", "aronia-devtools");
        w.WriteString("name", "Ines Moe");
        w.WriteEndObject();
    }

    private static void WriteUndo(Utf8JsonWriter w, string operation, Guid id)
    {
        w.WriteStartObject("undo");
        w.WriteString("operation", operation);
        w.WriteStartObject("input");
        w.WriteString("entry", id);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private void WriteSummary(Utf8JsonWriter w, DemoType t, int row)
    {
        w.WriteStartObject();
        var id = t.Id(row);
        var url = UrlOf(t, row);
        w.WriteString("id", id);
        w.WriteString("type", t.Key);
        w.WriteString("locale", "en");
        w.WriteString("title", t.Title(row));
        w.WriteString("status", t.Status(row));
        WriteNullable(w, "site", t.Key is "article" or "docPage" or "landingPage" ? (row % 9 == 0 ? "docs" : "main") : null);
        WriteNullable(w, "url", url);
        w.WriteStartArray("locales");
        w.WriteStringValue("en");
        w.WriteStringValue("nb");
        w.WriteEndArray();
        w.WriteNull("parent");
        w.WriteString("updatedAt", "2026-12-29T14:20:00Z");
        w.WriteEndObject();
    }

    private string TitleFor(string id)
    {
        lock (_lock)
        {
            return _changesetTitles.TryGetValue(id, out var title) ? title : id;
        }
    }

    private static void WriteTarget(Utf8JsonWriter w, Destination? destination)
    {
        if (destination is null)
        {
            w.WriteNull("target");
            return;
        }
        w.WriteStartObject("target");
        if (destination.Changeset is { } id)
        {
            w.WriteString("kind", "changeset");
            w.WriteStartObject("changeset");
            w.WriteString("id", id);
            w.WriteString("title", destination.Title);
            w.WriteEndObject();
        }
        else
        {
            w.WriteString("kind", "shared");
        }
        w.WriteEndObject();
    }

    private static void WriteChanges(Utf8JsonWriter w, IReadOnlyList<FieldChange> changes)
    {
        w.WriteStartArray("changes");
        foreach (var change in changes)
        {
            w.WriteStartObject();
            w.WriteString("path", change.Key);
            WriteNullable(w, "before", change.Published);
            WriteNullable(w, "after", change.Draft);
            w.WriteNull("component");
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteStrings(Utf8JsonWriter w, string name, IEnumerable<string> values)
    {
        w.WriteStartArray(name);
        foreach (var value in values)
        {
            w.WriteStringValue(value);
        }
        w.WriteEndArray();
    }

    private static void WriteNullable(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null) { w.WriteNull(name); } else { w.WriteString(name, value); }
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            write(w);
        }
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static List<string> StringsOf(JsonElement obj, string name)
    {
        var list = new List<string>();
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
                {
                    list.Add(text);
                }
            }
        }
        return list;
    }

    public static string? UrlOf(DemoType type, int row) =>
        type.Key is "article" or "docPage" or "landingPage"
            ? UrlFor(type.Title(row), type.Key)
            : null;

    public static string UrlFor(string title, string type, string locale = "en") =>
        type is "article" or "docPage" or "landingPage"
            ? $"https://www.example.com/{(locale == "en" ? "" : locale + "/")}{title.ToLowerInvariant().Replace(",", "", StringComparison.Ordinal).Replace(' ', '-')}"
            : "";

    public static string JsonText(string text) => "\"" + JsonEncodedText.Encode(text).ToString() + "\"";

    private IReadOnlyList<Operation> CreateOperations()
    {
        static IReadOnlyList<Aronia.DevTools.Core.Choice> Texts(params string[] values) => [.. values.Select(v => new Aronia.DevTools.Core.Choice(v, JsonText(v)))];
        static IReadOnlyList<Aronia.DevTools.Core.Choice> Numbers(params (string Text, long Value)[] values) => [.. values.Select(v => new Aronia.DevTools.Core.Choice(v.Text, v.Value.ToString(CultureInfo.InvariantCulture)))];
        static OperationExample Example(string summary, string json) => new(summary, json);

        return
        [
            new("entries.find",
                "Find entries as the Authoring API sees them (drafts included): by type and site, a text in their title, status, locale, who last edited them and an asset's media type; newest first, or by title or last edit; a page at a time.",
                Effect.Read,
                [
                    new("type", InputKind.Type, false) { Many = true, Description = "Content type keys to include. All when empty." },
                    new("site", InputKind.Site, false) { Description = "Only entries of this site." },
                    new("q", InputKind.Text, false) { Description = "Text to look for in the entry's title." },
                    new("locale", InputKind.Locale, false) { Description = "Only entries in this locale." },
                    new("changeset", InputKind.Changeset, false) { Description = "See entries as this changeset has them." },
                    new("deleted", InputKind.Switch, false) { Description = "Find deleted entries instead." },
                    new("status", InputKind.Choice, false) { Choices = Texts("draft", "published", "changed", "scheduled", "deleted"), Description = "Only entries with this status." },
                    new("sort", InputKind.Choice, false) { Choices = Texts("createdAt", "-createdAt", "updatedAt", "-updatedAt", "title", "-title"), Description = "The order: createdAt, updatedAt or title, with a leading - for descending." },
                    new("limit", InputKind.Integer, false) { Minimum = 1, Maximum = 100, Description = "How many per page: 1 to 100, default 20." },
                    new("cursor", InputKind.Text, false) { Description = "The next of the previous page." },
                    new("select", InputKind.Text, false) { MaxLength = 2000, Description = "Top-level fields to return in each summary, comma-separated, or * for all." },
                ])
            {
                Layer = Layer.None,
                Examples =
                [
                    Example("Articles whose title mentions spring", """{ "type": ["article"], "q": "spring" }"""),
                    Example("Everything in a site, 50 at a time", """{ "site": "main", "limit": 50 }"""),
                    Example("Articles with their heading and summary", """{ "type": ["article"], "select": "heading,summary" }"""),
                ],
            },
            new("entries.get",
                "Read an entry as the Authoring API sees it in a locale: the invariant part and the locale's variant, each a shared draft's changed fields over the published version. References come back as stubs.",
                Effect.Read,
                [
                    new("entry", InputKind.Entry, true) { Description = "The entry instance text: an id, a version, or a path." },
                    new("locale", InputKind.Locale, false) { Description = "The locale to read. Defaults to the site's default locale for types with localized fields." },
                    new("changeset", InputKind.Changeset, false) { Description = "Read the entry as a changeset has it instead of with the shared drafts." },
                ])
            {
                Layer = Layer.None,
                Examples = [Example("An entry in a locale", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en" }"""), Example("Through a changeset", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")],
            },
            new("statistics.pages",
                "A site's published pages, a row for each locale, by people's views or AI's fetches, most first, with a number of views per day, the change from the period before, when each was published and when an AI search bot last fetched it. Pages nobody read are there too.",
                Effect.Read,
                [
                    new("site", InputKind.Site, false) { Description = "The site to count." },
                    new("days", InputKind.Choice, false) { Choices = Numbers(("The last 7 days", 7), ("The last 28 days", 28), ("The last 90 days", 90)), Description = "The last days to count, today included: 7, 28 (the default) or 90." },
                    new("locale", InputKind.Locale, false) { Description = "Only pages in this locale." },
                    new("filter", InputKind.Choice, false) { Choices = Texts("all", "rising", "falling", "changedSinceAiSearch", "neverFetchedByAiSearch", "notUpdated", "readLess"), Description = "Which pages to show." },
                    new("sort", InputKind.Choice, false) { Choices = Texts("views", "fetches"), Description = "views (the default) or fetches, most first." },
                    new("minChange", InputKind.Number, false) { Minimum = 0, Maximum = 10, Description = "Only pages whose views changed by at least this ratio, such as 0.1 for 10 %." },
                    new("limit", InputKind.Integer, false) { Minimum = 1, Maximum = 100, Description = "At most this many rows." },
                ])
            {
                Layer = Layer.None,
                Examples = [Example("The pages read most", """{ "site": "main" }"""), Example("Pages AI search hasn't fetched since they changed", """{ "site": "main", "filter": "changedSinceAiSearch", "sort": "fetches" }""")],
            },
            new("entries.update",
                "Change fields of an entry's draft (the shared draft, or a changeset's, forked on first write) with a field patch. With baseRevision, the patch still applies when the draft moved on, unless a field it touches changed since.",
                Effect.Write,
                [
                    new("entry", InputKind.Entry, true) { Description = "The entry to change." },
                    new("locale", InputKind.Locale, false) { Description = "The locale whose variant localized fields go to." },
                    new("set", InputKind.Json, false) { Description = "Values to set, keyed by path: a field (heading), an object field (seo.title) or a component's field by key (sections[k:7Hq2].headline)." },
                    new("unset", InputKind.Text, false) { Many = true, Description = "Paths to restore to their default, written as in set." },
                    new("ops", InputKind.Object, false)
                    {
                        Many = true,
                        Description = "List operations, applied in order after set: insert, move or remove a component or a plain object.",
                        Fields =
                        [
                            new("op", InputKind.Choice, true) { Choices = Texts("insert", "move", "remove"), Description = "insert, move or remove." },
                            new("path", InputKind.Text, true) { Description = "The list: a field (sections) or a list in a component by its key (sections[k:faq].items)." },
                            new("key", InputKind.Text, false) { Nullable = true, Description = "The item's key, for move and remove." },
                            new("after", InputKind.Text, false) { Nullable = true, Description = "Put it after the item with this key." },
                            new("before", InputKind.Text, false) { Nullable = true, Description = "Put it before the item with this key." },
                            new("value", InputKind.Json, false) { Nullable = true, Description = "The value to insert." },
                        ],
                    },
                    new("baseRevision", InputKind.Integer, false) { Minimum = 0, Description = "The draft revision the caller last saw." },
                    new("changeset", InputKind.Changeset, false) { Description = "The changeset to write to; the entry's parts are forked into it on first write." },
                    new("target", InputKind.Text, false) { Description = "Set to \"shared\" for the shared draft." },
                ])
            {
                Layer = Layer.Named,
                Examples =
                [
                    Example("Set a field and a component's field by key", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "set": { "heading": "Hello, world", "sections[k:7Hq2].headline": "Welcome!" }, "baseRevision": 7, "target": "shared" }"""),
                    Example("Insert and remove components", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "ops": [ { "op": "insert", "path": "sections", "value": { "type": "hero", "fields": { "headline": "New" } } }, { "op": "remove", "path": "sections", "key": "Zr4k" } ], "target": "shared" }"""),
                ],
            },
            new("entries.create",
                "Create an entry, with an optional first set of field values in its shared draft. Fields left out take the type's starting content, when it has one. Pages take a parent (none for the site's root), and a tree page a place among its siblings (after or before one; last when left out).",
                Effect.Write,
                [
                    new("type", InputKind.Type, true) { Description = "The content type's key." },
                    new("id", InputKind.Id, false) { Nullable = true, Description = "An id to create the entry with (UUIDv7 recommended); generated when absent." },
                    new("site", InputKind.Site, false) { Description = "The owning site. Pages default to the host's only site; other entries default to shared." },
                    new("parent", InputKind.Entry, false) { Nullable = true, Description = "The tree parent, for pages. A page with no parent is the site's root." },
                    new("after", InputKind.Entry, false) { Description = "Place the page right after this sibling." },
                    new("before", InputKind.Entry, false) { Description = "Place the page right before this sibling." },
                    new("fields", InputKind.Json, false) { Description = "First field values, keyed by field key." },
                    new("locale", InputKind.Locale, false) { Description = "The locale of the first variant." },
                    new("changeset", InputKind.Changeset, false) { Description = "A changeset to create the entry in." },
                    new("target", InputKind.Text, false) { Description = "Set to \"shared\" for the shared draft." },
                    new("publishedAt", InputKind.Time, false) { Nullable = true, Description = "When the content was first published elsewhere, for imported content." },
                ])
            {
                Layer = Layer.Named,
                Examples = [Example("An article in the main site", """{ "type": "article", "site": "main", "locale": "en", "fields": { "heading": "Hello" }, "target": "shared" }"""), Example("An author, into a changeset", """{ "type": "author", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "fields": { "name": "Kari Nordmann" } }""")],
            },
            new("entries.addLocale",
                "Add a language to an entry: an empty draft, or a copy of a language it has.",
                Effect.Write,
                [
                    new("entry", InputKind.Entry, true) { Description = "The entry." },
                    new("locale", InputKind.Locale, true) { Description = "The language to add." },
                    new("from", InputKind.Locale, false) { Nullable = true, Description = "The language to copy the values from." },
                    new("fields", InputKind.Json, false) { Description = "First values of the localized fields, keyed by field key." },
                    new("changeset", InputKind.Changeset, false) { Description = "The changeset to write to." },
                    new("target", InputKind.Text, false) { Description = "Set to \"shared\" for the shared draft." },
                ])
            {
                Layer = Layer.Named,
                Examples = [Example("An empty language", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "nb", "target": "shared" }""")],
            },
            new("entries.publish",
                "Publish an entry's shared drafts (the invariant part and the chosen variants) atomically, after validating the result: required fields, constraints, required references, publishing order and routes. Publishing applies exactly the fields the drafts changed.",
                Effect.Publish,
                [
                    new("entry", InputKind.Entry, true) { Description = "The entry to publish." },
                    new("locales", InputKind.Locale, false) { Many = true, Description = "The variants to publish with the invariant part. Null publishes every variant with unpublished changes." },
                    new("invariant", InputKind.Switch, false) { Nullable = true, Description = "Whether to publish the invariant part's draft too (default true)." },
                    new("publishUntil", InputKind.Time, false) { Nullable = true, Description = "When the published entry stops being published, in UTC." },
                ])
            {
                Layer = Layer.None,
                Examples = [Example("Publish the shared drafts", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }"""), Example("Publish one locale", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locales": ["nb"] }""")],
            },
            new("entries.delete",
                "Delete an entry: unpublish every part and mark it deleted. Refused while published content requires it. Deleting moves nothing, so entries.restore reverses it.",
                Effect.Publish,
                [
                    new("entry", InputKind.Entry, true) { Description = "The entry to delete." },
                    new("changeset", InputKind.Changeset, false) { Description = "Record the delete in this changeset instead of applying it now." },
                    new("target", InputKind.Text, false) { Description = "Set to \"shared\" to apply the change now for an agent client." },
                ])
            {
                Layer = Layer.Named, Destructive = true,
                Examples = [Example("Delete an entry", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "target": "shared" }""")],
            },
            new("entries.move",
                "Move a tree page: to another parent (or to be a root with root: true), and/or among its siblings (after/before a sibling, published or not). Its subtree's URLs follow it, and the old ones redirect.",
                Effect.Write,
                [
                    new("entry", InputKind.Entry, true) { Description = "The page to move." },
                    new("parent", InputKind.Entry, false) { Nullable = true, Description = "The new parent, or null for the site's root." },
                    new("root", InputKind.Switch, false) { Nullable = true, Description = "Make the page a root page." },
                    new("after", InputKind.Entry, false) { Nullable = true, Description = "Place the page right after this sibling." },
                    new("before", InputKind.Entry, false) { Nullable = true, Description = "Place the page right before this sibling." },
                    new("changeset", InputKind.Changeset, false) { Description = "Record the move in this changeset." },
                    new("target", InputKind.Text, false) { Description = "Set to \"shared\" for the shared draft." },
                ])
            {
                Layer = Layer.Named,
                Examples = [Example("Move a page under another", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "parent": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "target": "shared" }""")],
            },
            new("drafts.resolveConflicts",
                "Resolve conflict markers on a draft (the shared draft, or a changeset's): keep yours (mine), take the published value (theirs), or set a new value.",
                Effect.Write,
                [
                    new("entry", InputKind.Entry, true) { Description = "The entry whose draft has conflicts." },
                    new("locale", InputKind.Locale, false) { Description = "The locale of the conflicting part." },
                    new("changeset", InputKind.Changeset, false) { Description = "The changeset whose draft to resolve. Without it, the shared draft." },
                    new("resolutions", InputKind.Object, true)
                    {
                        Many = true,
                        Description = "One resolution for each conflicting field.",
                        Fields =
                        [
                            new("field", InputKind.Text, true) { Description = "The conflicting field's path." },
                            new("take", InputKind.Choice, true) { Choices = Texts("mine", "theirs", "value"), Description = "Keep mine, take theirs, or set a new value." },
                            new("value", InputKind.Json, false) { Nullable = true, Description = "The value to set, when take is value." },
                        ],
                    },
                    new("baseRevision", InputKind.Integer, false) { Minimum = 0, Description = "The sys.revision of the entry as last read where this write goes." },
                ])
            {
                Layer = Layer.SharedUnlessNamed,
                Examples = [Example("Keep mine for one field, theirs for another", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "en", "resolutions": [ { "field": "heading", "take": "mine" }, { "field": "summary", "take": "theirs" } ] }""")],
            },
            new("changesets.create",
                "Create a named changeset: forked drafts and structural changes that are validated as a whole and published atomically, now or at a scheduled time.",
                Effect.Write,
                [
                    new("title", InputKind.Text, true) { MaxLength = 500, Description = "What the changeset is for." },
                    new("description", InputKind.Text, false) { MaxLength = 10000, Description = "More about the work." },
                    new("kind", InputKind.Choice, false) { Choices = Texts("named", "migration"), Description = "named (the default) or migration." },
                    new("id", InputKind.Id, false) { Nullable = true, Description = "An id to create the changeset with (UUIDv7 recommended); generated when absent." },
                ])
            {
                Layer = Layer.None,
                Examples = [Example("A changeset for related work", """{ "title": "Spring campaign", "description": "Landing page and articles" }""")],
            },
            new("changesets.addEntry",
                "Add an entry to a changeset with the draft it has now, so that it can be edited there.",
                Effect.Write,
                [
                    new("changeset", InputKind.Changeset, true) { Description = "The changeset to add it to." },
                    new("entry", InputKind.Entry, true) { Description = "The entry to add." },
                    new("parts", InputKind.Text, false) { Many = true, Description = "The locales to add, and invariant for the fields that are the same in all of them. All when absent." },
                ])
            {
                Layer = Layer.None,
                Examples = [Example("An entry with its English text", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "parts": ["invariant", "en"] }""")],
            },
            new("changesets.publish",
                "Publish a changeset atomically: validate its whole future published state, then publish every draft and structural change, or nothing. With contentHash, refused when the content changed since.",
                Effect.Publish,
                [
                    new("changeset", InputKind.Changeset, true) { Description = "The changeset to publish." },
                    new("version", InputKind.Integer, false) { Minimum = 1, Description = "The changeset version the change is based on." },
                    new("contentHash", InputKind.Text, false) { Nullable = true, Description = "The content hash the caller reviewed." },
                ])
            {
                Layer = Layer.None,
                Examples = [Example("Publish what was reviewed", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "contentHash": "sha256:0f1e2d", "version": 4 }""")],
            },
            new("changesets.approve",
                "Approve a changeset as it is (bound to its content hash): only a person, in a first-party session on the host's pages with a recent step-up (a passkey, or the identity provider's multi-factor sign-in); tokens with API scopes alone can't. Any edit afterwards drops the approval. With four-eyes on, nobody who wrote to it can.",
                Effect.Write,
                [
                    new("changeset", InputKind.Changeset, true) { Description = "The changeset to approve." },
                    new("contentHash", InputKind.Text, true) { Description = "The content hash the approver reviewed." },
                    new("comment", InputKind.Text, false) { MaxLength = 2000, Description = "A note for the record." },
                ])
            {
                Layer = Layer.None,
                NeedsAdmin = true,
                Blocked = "Sign in again with admin rights to approve a changeset.",
                Examples = [Example("Approve what you reviewed", """{ "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01", "contentHash": "sha256:0f1e2d", "comment": "Looks good" }""")],
            },
            new("jobs.run",
                "Queue a run of a job now; the worker runs it (poll jobs.getRun). A job with input takes it as JSON, checked against the schema jobs.get shows. A destructive job needs allowDestructive: true, which nothing else implies, and from a person's session on the host's pages (the admin) a recent step-up as approving does.",
                Effect.Write,
                [
                    new("job", InputKind.Choice, true) { Choices = Texts(JobNames), Description = "The job to run." },
                    new("allowDestructive", InputKind.Switch, false) { Description = "Required for a destructive job." },
                ])
            {
                Layer = Layer.None,
                Examples =
                [
                    Example("Run the search indexer now", """{ "job": "search-index", "input": { "limit": 500, "minScore": 0.75, "types": ["article"] } }"""),
                    Example("Run the retention job now", """{ "job": "prune-history", "allowDestructive": true }"""),
                ],
            },
            new("tokens.create",
                "Create a token: a personal access token (aru_) for yourself, or, with tokens.manage, a service token (ars_) or a Query API read token (arr_). The secret is returned once; only its hash is stored. A token's scopes can't exceed the creating token's.",
                Effect.Write,
                [
                    new("kind", InputKind.Choice, false) { Choices = Texts("personal", "service", "read"), Description = "personal (the default), service or read." },
                    new("name", InputKind.Text, true) { MaxLength = 100, Description = "What the token is for." },
                    new("scopes", InputKind.Text, false) { Many = true, MaxLength = 100, Description = "The scopes. Left out: the creating token's own." },
                    new("client", InputKind.Text, false) { Description = "The client the token signs in as." },
                    new("agent", InputKind.Switch, false) { Description = "The client is an agent." },
                    new("site", InputKind.Site, false) { Description = "A read token's site." },
                    new("expiresAt", InputKind.Time, false) { Nullable = true, Description = "When it stops working. Personal tokens default to 90 days and last at most a year." },
                ])
            {
                Layer = Layer.None,
                Examples =
                [
                    Example("A personal access token for a script", """{ "name": "Import script", "scopes": ["content:read", "content:write"], "expiresAt": "2027-06-01T00:00:00Z" }"""),
                    Example("A read token for a front end's server", """{ "kind": "read", "name": "Site server", "site": "main" }"""),
                ],
            },
            new("webhooks.test",
                "Send a signed webhook.test message to a webhook now and return the delivery with the receiver's response (aronia webhooks test).",
                Effect.External,
                [
                    new("webhook", InputKind.Id, true) { Description = "The webhook to send a test to." },
                ])
            {
                Layer = Layer.None,
                Examples = [Example("Ping a webhook", """{ "webhook": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")],
            },
            new("schema.apply",
                "Apply the schema plan: run its data actions (indexes, renamed type keys, recomputed routes, rebuilt documents, prunes) and record the code's manifest as applied. Unsupported steps are refused with the step named; destructive ones need allowDestructive and, outside development, a person's approval of the plan (schema.approve).",
                Effect.Write,
                [
                    new("expectedHash", InputKind.Text, false) { Nullable = true, Description = "The manifest hash the caller reviewed." },
                    new("allowDestructive", InputKind.Switch, false) { Description = "Apply destructive steps (prunes) too." },
                    new("plan", InputKind.Text, false) { Nullable = true, Description = "The plan hash that was approved (aronia schema apply --plan)." },
                ])
            {
                Layer = Layer.None, Destructive = true,
                Examples = [Example("Apply the plan that was reviewed", """{ "expectedHash": "sha256:4be1" }"""), Example("Apply with prunes", """{ "allowDestructive": true }"""), Example("Apply an approved plan with prunes", """{ "allowDestructive": true, "plan": "sha256:9c0d" }""")],
            },
            new("system.reset",
                "Delete all content and everything derived from it, and keep the schema, sites, users, tokens, webhooks, sync sources and files. Allowed in development and test environments, refused in staging and production; in a test environment the call needs the confirm token from its dry run.",
                Effect.Destructive,
                [])
            {
                Layer = Layer.None, Destructive = true,
                Examples = [Example("Start the local database over", "{}")],
            },
            new("uploads.create",
                "Upload a file for an asset entry. The host keeps an unused file for a day and removes it.",
                Effect.Write,
                [
                    new("file", InputKind.File, true) { Description = "The file to upload." },
                ])
            {
                Layer = Layer.None,
            },
            new("uploads.file",
                "Download an uploaded file.",
                Effect.Read,
                [
                    new("sha256", InputKind.Text, true) { Description = "The file's SHA-256." },
                ])
            {
                Layer = Layer.None, GivesFile = true,
                Examples = [Example("A picture", """{ "sha256": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08" }""")],
            },
            new("sync.sources",
                "List the sources this environment pulls from, with where each pull has come to.",
                Effect.Read,
                [])
            {
                Layer = Layer.None,
                Examples = [Example("The sources", "{}")],
            },
            new("sync.pull",
                "Pull another environment's published content into this one, a step at a time: a page of changes into a changeset, and at the end its publish.",
                Effect.Write,
                [
                    new("source", InputKind.Text, true) { Description = "The source's name in Aronia:Sync:Sources." },
                    new("theirs", InputKind.Switch, false) { Nullable = true, Description = "Take the source's state for entries that were changed here since the last sync, and not leave them as conflicts." },
                    new("scrub", InputKind.Switch, false) { Nullable = true, Description = "Replace the values of fields with personal data." },
                    new("reset", InputKind.Switch, false) { Nullable = true, Description = "Read the source's changes from the start." },
                ])
            {
                Layer = Layer.None,
                Examples = [Example("Pull what is new in staging", """{ "source": "staging" }""")],
            },
            new("sync.fetchFiles",
                "Fetch the files of pulled assets that are still at their source, a page a call.",
                Effect.Write,
                [
                    new("source", InputKind.Text, false) { Nullable = true, Description = "Only files from this source. Every source's when left out." },
                    new("after", InputKind.Text, false) { Nullable = true, Description = "The previous page's next: the SHA-256 after which this page starts." },
                    new("limit", InputKind.Integer, false) { Nullable = true, Minimum = 1, Maximum = 100, Description = "Files per page. 20 when left out." },
                ])
            {
                Layer = Layer.None,
                Examples = [Example("The files of every source", "{}")],
            },
            new("environment.adopt",
                "Make a database restored from another environment this environment's, and turn its jobs, webhooks and email on.",
                Effect.Write,
                [
                    new("keepCredentials", InputKind.Switch, false) { Nullable = true, Description = "Keep the tokens, connections and sessions that came with the copy. Otherwise all but your own are revoked." },
                ])
            {
                Layer = Layer.None,
                Examples = [Example("Adopt a restored copy", "{}")],
            },
            new("forms.list",
                "List the forms of a site.",
                Effect.Unknown,
                [
                    new("site", InputKind.Site, false) { Description = "The site whose forms to list." },
                    new("limit", InputKind.Integer, false) { Minimum = 1, Maximum = 100, Description = "At most this many forms." },
                ])
            {
                Layer = Layer.None,
                Blocked = "This version of Aronia DevTools doesn't know the effect 'preview', so it can't run this operation here.",
                Examples = [Example("The forms of the main site", """{ "site": "main" }""")],
            },
        ];
    }

    private sealed class DemoReview : Review
    {
        [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
        public DemoReview(DemoOperations owner, Operation operation, OperationCall call, RecordDetail preview, Consent consent, DateTimeOffset until, int number)
        {
            Owner = owner;
            Operation = operation;
            Call = call;
            Preview = preview;
            Consent = consent;
            Until = until;
            Number = number;
            Environment = owner._environment;
            EnvironmentKind = owner._kind;
        }

        public DemoOperations Owner { get; }
        public int Number { get; }
        public Lock Lock { get; } = new();
        public Task<Outcome>? Run { get; set; }
        public bool MayHaveRun { get; set; }
        public Host.Stepping? Taken { get; set; }
        /// <summary>How many steps are done.</summary>
        public int Steps { get; set; }
    }
}

/// <summary>The actions of the demo's entries and records, which open an operation's form filled in, or a page of the host.</summary>
public static class DemoActions
{
    public static IReadOnlyList<DetailAction> ForEntry(DemoType type, int row, Guid id, string locale)
    {
        if (type.Key is not ("article" or "docPage" or "landingPage") || row % 3 != 0)
        {
            return [];
        }
        var title = type.Title(row);
        return
        [
            new OperationAction("Update the heading in the shared draft", new OperationCall("entries.update",
                $"{{\"entry\":\"{id}\",\"locale\":{DemoOperations.JsonText(locale)},\"set\":{{\"heading\":{DemoOperations.JsonText(title)}}},\"baseRevision\":1,\"target\":\"shared\"}}")),
            new OperationAction("Publish the shared draft", new OperationCall("entries.publish",
                $"{{\"entry\":\"{id}\",\"locales\":[{DemoOperations.JsonText(locale)}]}}")),
            new OperationAction("Delete the entry", new OperationCall("entries.delete",
                $"{{\"entry\":\"{id}\",\"target\":\"shared\"}}")),
        ];
    }

    public static IReadOnlyList<DetailAction> ForRecord(string listing, string id)
    {
        if (listing == "changesets" && id.StartsWith("cs-", StringComparison.Ordinal))
        {
            var actions = new List<DetailAction>
            {
                new OperationAction("Publish this changeset", new OperationCall("changesets.publish",
                    $"{{\"changeset\":{DemoOperations.JsonText(id)},\"version\":1}}")),
            };
            if (int.TryParse(id.AsSpan(3), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= 1005 && (number - 1000) % 6 == 5)
            {
                actions.Add(new PageAction("Approve on the host", new Uri($"https://admin.example.com/admin/changesets/{id}")));
            }
            return actions;
        }
        if (listing == "jobs" && id.StartsWith("job-", StringComparison.Ordinal)
            && int.TryParse(id.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var job) && job >= 0 && job <= DemoListings.Jobs)
        {
            var row = DemoListings.Jobs - job;
            var name = DemoOperations.JobNames[((row * 5) % DemoOperations.JobNames.Length + DemoOperations.JobNames.Length) % DemoOperations.JobNames.Length];
            return [new OperationAction("Run this job now", new OperationCall("jobs.run", $"{{\"job\":{DemoOperations.JsonText(name)}}}"))];
        }
        if (listing == "webhooks" && id.StartsWith("webhook-", StringComparison.Ordinal))
        {
            return [new OperationAction("Send a test", new OperationCall("webhooks.test", $"{{\"webhook\":{DemoOperations.JsonText(id)}}}"))];
        }
        if (listing == "schema")
        {
            return [new OperationAction("Apply the schema plan", new OperationCall("schema.apply", """{"expectedHash":"sha256:4be1"}"""))];
        }
        return [];
    }
}
