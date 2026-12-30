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
// Done with a secret:
//   tokens.create {"name":"Import script","scopes":["content:read","content:write"],"expiresAt":"2027-06-01T00:00:00Z"}
//   RunAsync gives Outcome.Done whose answer has the secret.
//
// Repeated without the secret:
//   the same tokens.create input again, with a new review
//   RunAsync gives Outcome.Done with Repeated = true, the same answer, and no secret.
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
// Unknown and then done on the second try:
//   webhooks.test {"webhook":"webhook-0"}
//   The first RunAsync gives Outcome.Unknown, which does not end the review; the second gives Outcome.Done.
//
// MayHaveRun from a check:
//   schema.apply {"allowDestructive":true,"plan":"sha256:no-dry-run"}
//   CheckAsync throws DevToolsException with MayHaveRun = true.

/// <summary>
/// The operations of the made-up hosts. Names, inputs and answers follow the Authoring API's own operations.
/// A completed call changes only the memory of this object: it remembers the answer for a repeated call, and the
/// titles of changesets it made.
/// </summary>
public sealed class DemoOperations
{
    public static readonly string[] JobNames = ["publish-scheduled", "search-index", "image-renditions", "webhook-delivery", "prune-history", "link-check", "statistics-rollup"];
    public const string SampleTokenSecret = "aru_demo_secret_shown_once";
    private static readonly Guid SampleRunId = new("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90");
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
    private readonly Dictionary<string, (RecordDetail Full, RecordDetail Redacted)> _completed = [];
    private readonly Dictionary<string, string> _changesetTitles = [];
    private readonly Lock _lock = new();
    private int _changesetCounter = 1000;

    public DemoOperations(EnvironmentRef environment, string kind, DemoContent content,
        Func<string, string, CancellationToken, Task> ask, Func<DateTimeOffset>? now = null)
    {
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
            throw new DevToolsException(Failure.Refused, $"'{operation.Name}' only reads, so there is nothing to check.", "Use ReadAsync.") { Errors = [new InputError("", "This operation only reads.")] };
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
                "Check the content before asking again.") { MayHaveRun = true };
        }
        var destination = DestinationOf(operation, doc.RootElement);
        var consent = Consents.For(_kind, _environment.Url, operation);
        return new DemoReview(this, operation, call, Preview(operation, doc.RootElement, destination), consent, _now().AddMinutes(10))
        {
            Destination = destination,
            NotShown = NotShownOf(operation.Name),
        };
    }

    public async Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct)
    {
        if (review is not DemoReview mine || !ReferenceEquals(mine.Owner, this))
        {
            throw new DevToolsException(Failure.Refused, "This review was not made by this environment.", "Check the operation again in this environment.");
        }
        if (mine.Ended)
        {
            return new Outcome.Refused(new DevToolsException(Failure.Refused, "This review has already ended.", "Check the operation again to make a new review."));
        }
        if (_now() >= mine.Until)
        {
            mine.Ended = true;
            return new Outcome.Stale("This review is more than ten minutes old. Check the operation again and ask again.");
        }
        if (mine.Consent == Consent.Name && !string.Equals(typedName, _environment.Name, StringComparison.Ordinal))
        {
            return new Outcome.Refused(new DevToolsException(Failure.Refused, $"Type the environment's name, {_environment.Name}, to agree.", "Nothing was sent."));
        }

        var operation = For(mine.Call);
        using var doc = Parse(mine.Call);
        var errors = Validate(operation, doc.RootElement, checkLayer: true);
        if (errors.Count > 0)
        {
            mine.Ended = true;
            return new Outcome.Refused(InputRefused(operation.Name, errors));
        }
        try
        {
            await _ask("run", operation.Name, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return new Outcome.Unknown("The call was sent and the waiting stopped. It may have been carried out.",
                "Run the same review again: it asks with the same key.");
        }

        if (operation.Name == "entries.update" && doc.RootElement.TryGetProperty("baseRevision", out var baseRevision) && TryInteger(baseRevision, out var revision) && revision == 999)
        {
            mine.Ended = true;
            var problem = new DevToolsException(Failure.Refused, $"The host refused the input for '{operation.Name}'.", "Read the entry again and use its current revision.")
            {
                Errors = [new InputError("/baseRevision", $"The draft is at revision 8, not {revision}.")],
            };
            return new Outcome.Refused(problem);
        }
        if (IsStale(operation.Name, doc.RootElement))
        {
            mine.Ended = true;
            return new Outcome.Stale("The changeset has changed since it was checked. Check again and ask again.");
        }
        if (IsUnknownOnce(operation.Name, doc.RootElement) && !mine.Retried)
        {
            mine.Retried = true;
            return new Outcome.Unknown("The connection closed before the host answered. It may have been carried out.",
                "Run the same review again: it asks with the same key.");
        }

        var key = KeyOf(mine.Call);
        lock (_lock)
        {
            if (_completed.TryGetValue(key, out var earlier))
            {
                mine.Ended = true;
                return new Outcome.Done(earlier.Redacted, Repeated: true);
            }
        }

        var answer = Answer(operation, doc.RootElement);
        lock (_lock)
        {
            _completed[key] = answer;
        }
        mine.Ended = true;
        return new Outcome.Done(answer.Full, Repeated: false, Run: operation.Name == "jobs.run" ? SampleRunId : null);
    }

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

    public const int PageSize = 20;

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

    private static string KeyOf(OperationCall call) => call.Operation + "\n" + call.Json.Trim();

    private static bool IsStale(string operation, JsonElement input) =>
        operation == "changesets.publish" && Str(input, "contentHash") == "sha256:stale";

    private static bool IsUnknownOnce(string operation, JsonElement input) =>
        operation == "webhooks.test" && Str(input, "webhook") == "webhook-0";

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
        return new Destination(null, "Shared draft");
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

    private static IReadOnlyList<string> NotShownOf(string operation) => operation switch
    {
        "jobs.run" => ["What the job does when the worker runs it: the answer only says that it was queued."],
        "schema.apply" => ["The rows each schema step would touch: the demo shows the step count only."],
        "system.reset" => ["The reset counts entries; the demo keeps its content in memory."],
        _ => [],
    };

    private RecordDetail Preview(Operation operation, JsonElement input, Destination? destination)
    {
        var consent = Consents.For(_kind, _environment.Url, operation);
        List<Fact> facts =
        [
            F("Operation", operation.Name),
            F("Effect", operation.Effect.ToString().ToLowerInvariant()),
            F("Environment", $"{_environment.Name} ({_environment.Url.Host})"),
            F("Writes", destination?.Title ?? (operation.Effect == Effect.Read ? "nothing" : "the host's published content"), destination is null ? Tone.Quiet : Tone.Plain),
            F("Consent", consent.ToString().ToLowerInvariant()),
        ];
        List<Section> sections = [];
        var changes = changesOf(input);
        if (changes.Count > 0)
        {
            sections.Add(new ChangesSection("changes", "Changes", [.. changes.Select(c => new Change(c.Key, new Value("update"), null, [c]))]));
        }
        if (operation.Name == "jobs.run" && Str(input, "job") is { } job)
        {
            facts.Add(F("Job", job));
        }
        if (operation.Name == "system.reset")
        {
            facts.Add(F("Warning", "This deletes all content of the demo host.", Tone.Bad));
        }
        if (operation.Name == "schema.apply" && input.TryGetProperty("allowDestructive", out var allow) && allow.ValueKind == JsonValueKind.True)
        {
            facts.Add(F("Warning", "This also runs destructive steps, such as prunes.", Tone.Attention));
        }
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("dryRun", true);
            w.WritePropertyName("input");
            input.WriteTo(w);
            w.WriteEndObject();
        });
        return new RecordDetail("dry-run:" + operation.Name, "Dry run of " + operation.Name, new Value("dry run", Tone: Tone.Attention), facts, sections, json);
    }

    private static List<FieldChange> changesOf(JsonElement input)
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

    private (RecordDetail Full, RecordDetail Redacted) Answer(Operation operation, JsonElement input)
    {
        // The answer is built against the input while its document is open, so the same call can be made twice.
        return operation.Name switch
        {
            "entries.create" => One(EntriesCreate(operation, input)),
            "entries.update" => One(EntriesUpdate(operation, input)),
            "entries.publish" => One(EntriesPublish(operation, input)),
            "entries.delete" => One(EntriesDelete(operation, input)),
            "entries.move" => One(EntriesMove(operation, input)),
            "drafts.resolveConflicts" => One(ResolveConflicts(operation, input)),
            "changesets.create" => One(ChangesetCreate(operation, input)),
            "changesets.publish" => One(ChangesetPublish(operation, input)),
            "changesets.approve" => One(ChangesetApprove(operation, input)),
            "jobs.run" => One(JobsRun(operation, input)),
            "tokens.create" => (TokensCreate(operation, input, secret: true), TokensCreate(operation, input, secret: false)),
            "webhooks.test" => One(WebhooksTest(operation, input)),
            "schema.apply" => One(SchemaApply(operation, input)),
            "system.reset" => One(SystemReset(operation, input)),
            _ => throw new DevToolsException(Failure.NotFound, $"There is no runner for '{operation.Name}' in the demo."),
        };

        static (RecordDetail Full, RecordDetail Redacted) One(RecordDetail detail) => (detail, detail);
    }

    private (DemoType Type, int Row, Guid Id, string Title, string Status, string? Url, string Locale) Resolve(JsonElement input)
    {
        var text = Str(input, "entry");
        var locale = Str(input, "locale") ?? "en";
        var fallback = _content["article"];
        if (text is not null && Guid.TryParse(text, out var id))
        {
            foreach (var t in _content.Types)
            {
                if (t.RowOf(id) is { } row)
                {
                    return (t, row, id, t.Title(row), t.Status(row), UrlOf(t, row), locale);
                }
            }
            return (fallback, 0, id, fallback.Title(0), fallback.Status(0), UrlOf(fallback, 0), locale);
        }
        return (fallback, 0, fallback.Id(0), fallback.Title(0), fallback.Status(0), UrlOf(fallback, 0), locale);
    }

    private RecordDetail EntriesCreate(Operation operation, JsonElement input)
    {
        var typeKey = Str(input, "type") ?? "article";
        var type = _content.Types.FirstOrDefault(t => t.Key == typeKey) ?? _content["article"];
        var locale = Str(input, "locale") ?? "en";
        var destination = DestinationOf(operation, input);
        var id = Str(input, "id") is { } given && Guid.TryParse(given, out var givenId) ? givenId : SampleEntryId;
        var fields = input.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
        var title = fields.ValueKind == JsonValueKind.Object && (Str(fields, "heading") ?? Str(fields, "name") ?? Str(fields, "title")) is { Length: > 0 } name
            ? name : $"New {typeKey}";
        List<FieldChange> changes = [];
        if (fields.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in fields.EnumerateObject())
            {
                changes.Add(new FieldChange(p.Name, null, TextOf(p.Value)));
            }
        }
        var at = _now();
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("entry");
            w.WriteString("id", id);
            w.WriteString("type", typeKey);
            w.WriteString("locale", locale);
            w.WriteStartObject("sys");
            w.WriteString("status", "draft");
            w.WriteString("title", title);
            w.WriteString("url", UrlFor(title, typeKey));
            w.WriteNumber("revision", 1);
            w.WriteEndObject();
            w.WriteEndObject();
            WriteTarget(w, destination);
            w.WriteStartObject("draft");
            w.WriteNumber("revision", 1);
            WriteStrings(w, "changedFields", changes.Select(c => c.Key));
            w.WriteStartArray("conflicts");
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteStartArray("otherLocales");
            w.WriteEndArray();
            WriteChanges(w, changes);
            w.WriteStartArray("warnings");
            w.WriteEndArray();
            w.WriteBoolean("unchanged", false);
            w.WriteBoolean("dryRun", false);
            w.WriteEndObject();
        });
        return new RecordDetail(id.ToString(), title, new Value("draft", Tone: Tone.Attention),
            [F("Entry", id.ToString()), F("Type", typeKey), F("Locale", locale), F("Writes", destination?.Title ?? "the host"), FAt("Created", at)],
            changes.Count == 0 ? [] : [new ChangesSection("changes", "Changes", [.. changes.Select(c => new Change(c.Key, new Value("create"), null, [c]))])],
            json);
    }

    private RecordDetail EntriesUpdate(Operation operation, JsonElement input)
    {
        var entry = Resolve(input);
        var destination = DestinationOf(operation, input);
        var changes = changesOf(input);
        var revision = input.TryGetProperty("baseRevision", out var b) && TryInteger(b, out var baseRevision) ? baseRevision + 1 : 8;
        var at = _now();
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("entry");
            w.WriteString("id", entry.Id);
            w.WriteString("type", entry.Type.Key);
            w.WriteString("locale", entry.Locale);
            w.WriteStartObject("sys");
            w.WriteString("status", "changed");
            w.WriteString("title", entry.Title);
            WriteNullable(w, "url", entry.Url);
            w.WriteNumber("revision", revision);
            w.WriteEndObject();
            w.WriteEndObject();
            WriteTarget(w, destination);
            w.WriteStartObject("draft");
            w.WriteNumber("revision", revision);
            WriteStrings(w, "changedFields", changes.Select(c => c.Key));
            w.WriteStartArray("conflicts");
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteStartArray("otherLocales");
            w.WriteEndArray();
            WriteChanges(w, changes);
            w.WriteStartArray("warnings");
            w.WriteEndArray();
            w.WriteBoolean("unchanged", changes.Count == 0);
            w.WriteBoolean("dryRun", false);
            w.WriteEndObject();
        });
        return new RecordDetail(entry.Id.ToString(), entry.Title, new Value("changed", Tone: Tone.Attention),
            [F("Entry", entry.Title), F("Type", entry.Type.Key), F("Locale", entry.Locale), F("Revision", revision.ToString(CultureInfo.InvariantCulture)), F("Writes", destination?.Title ?? "the host"), FAt("Updated", at)],
            changes.Count == 0 ? [] : [new ChangesSection("changes", "Changes", [.. changes.Select(c => new Change(c.Key, new Value("update"), null, [c]))])],
            json);
    }

    private RecordDetail EntriesPublish(Operation operation, JsonElement input)
    {
        var entry = Resolve(input);
        var locales = StringsOf(input, "locales");
        if (locales.Count == 0)
        {
            locales = ["en"];
        }
        var at = _now();
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("entry");
            w.WriteString("id", entry.Id);
            w.WriteString("type", entry.Type.Key);
            w.WriteString("locale", entry.Locale);
            w.WriteEndObject();
            w.WriteStartObject("published");
            w.WriteString("version", "v8");
            w.WriteNumber("number", 8);
            WriteStrings(w, "locales", locales);
            w.WriteStartArray("routes");
            foreach (var locale in locales)
            {
                w.WriteStringValue(entry.Url is null ? UrlFor(entry.Title, entry.Type.Key, locale) : entry.Url);
            }
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteStartArray("changes");
            w.WriteEndArray();
            w.WriteStartArray("warnings");
            w.WriteEndArray();
            w.WriteBoolean("unchanged", false);
            w.WriteBoolean("dryRun", false);
            w.WriteEndObject();
        });
        return new RecordDetail(entry.Id.ToString(), entry.Title, new Value("published", Tone: Tone.Good),
            [F("Entry", entry.Title), F("Type", entry.Type.Key), F("Version", "v8"), F("Locales", string.Join(", ", locales)), F("Route", entry.Url ?? UrlFor(entry.Title, entry.Type.Key)), FAt("Published", at)],
            [], json);
    }

    private RecordDetail EntriesDelete(Operation operation, JsonElement input)
    {
        var entry = Resolve(input);
        var destination = DestinationOf(operation, input);
        var at = _now();
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("entry");
            w.WriteString("id", entry.Id);
            w.WriteString("type", entry.Type.Key);
            w.WriteString("locale", entry.Locale);
            w.WriteEndObject();
            WriteTarget(w, destination);
            w.WriteStartArray("changes");
            w.WriteEndArray();
            w.WriteStartArray("warnings");
            w.WriteEndArray();
            w.WriteBoolean("unchanged", false);
            w.WriteBoolean("dryRun", false);
            w.WriteEndObject();
        });
        return new RecordDetail(entry.Id.ToString(), entry.Title, new Value("deleted", Tone: Tone.Bad),
            [F("Entry", entry.Title), F("Type", entry.Type.Key), F("Writes", destination?.Title ?? "the host"), FAt("Deleted", at)], [], json);
    }

    private RecordDetail EntriesMove(Operation operation, JsonElement input)
    {
        var entry = Resolve(input);
        var parent = Str(input, "parent");
        var to = "/" + entry.Title.ToLowerInvariant().Replace(",", "", StringComparison.Ordinal).Replace(' ', '-');
        var from = entry.Url is null ? to : new Uri(entry.Url).AbsolutePath;
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("entry");
            w.WriteString("id", entry.Id);
            w.WriteString("type", entry.Type.Key);
            w.WriteString("locale", entry.Locale);
            w.WriteEndObject();
            w.WriteStartArray("moved");
            w.WriteStartObject();
            w.WriteString("from", from);
            w.WriteString("to", to);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteStartArray("warnings");
            w.WriteEndArray();
            w.WriteBoolean("unchanged", false);
            w.WriteBoolean("dryRun", false);
            w.WriteEndObject();
        });
        return new RecordDetail(entry.Id.ToString(), entry.Title, new Value("moved", Tone: Tone.Plain),
            [F("Entry", entry.Title), F("Parent", parent ?? "the site root"), F("Moved", from + " -> " + to)], [], json);
    }

    private RecordDetail ResolveConflicts(Operation operation, JsonElement input)
    {
        var entry = Resolve(input);
        var destination = DestinationOf(operation, input);
        var fields = input.TryGetProperty("resolutions", out var resolutions) && resolutions.ValueKind == JsonValueKind.Array
            ? resolutions.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object && Str(r, "field") is not null).Select(r => Str(r, "field")!).ToList()
            : new List<string>();
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("entry");
            w.WriteString("id", entry.Id);
            w.WriteString("type", entry.Type.Key);
            w.WriteString("locale", entry.Locale);
            w.WriteEndObject();
            WriteTarget(w, destination);
            w.WriteStartObject("draft");
            w.WriteNumber("revision", 9);
            WriteStrings(w, "changedFields", fields);
            w.WriteStartArray("conflicts");
            w.WriteEndArray();
            w.WriteEndObject();
            WriteStrings(w, "resolved", fields);
            w.WriteEndObject();
        });
        return new RecordDetail(entry.Id.ToString(), entry.Title, new Value("resolved", Tone: Tone.Good),
            [F("Entry", entry.Title), F("Resolved", string.Join(", ", fields)), F("Writes", destination?.Title ?? "the host")], [], json);
    }

    private RecordDetail ChangesetCreate(Operation operation, JsonElement input)
    {
        var title = Str(input, "title") ?? "Untitled";
        var description = Str(input, "description");
        var kind = Str(input, "kind") ?? "named";
        var id = Str(input, "id") is { Length: > 0 } given ? given : NextChangesetId();
        lock (_lock)
        {
            _changesetTitles[id] = title;
        }
        var at = _now();
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("id", id);
            w.WriteString("title", title);
            WriteNullable(w, "description", description);
            w.WriteString("kind", kind);
            w.WriteString("state", "open");
            w.WriteNumber("version", 1);
            w.WriteString("createdAt", at.ToString("O", CultureInfo.InvariantCulture));
            w.WriteStartArray("entries");
            w.WriteEndArray();
            w.WriteEndObject();
        });
        return new RecordDetail(id, title, new Value("open", Tone: Tone.Plain),
            [F("Changeset", id), F("Title", title), F("Kind", kind), F("State", "open"), F("Version", "1"), FAt("Created", at)], [], json);
    }

    private RecordDetail ChangesetPublish(Operation operation, JsonElement input)
    {
        var id = Str(input, "changeset") ?? SampleChangesetId.ToString();
        var title = TitleOf(id);
        var version = input.TryGetProperty("version", out var v) && TryInteger(v, out var number) ? number : 3;
        var at = _now();
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("changeset");
            w.WriteString("id", id);
            w.WriteString("title", title);
            w.WriteString("state", "published");
            w.WriteNumber("version", version + 1);
            w.WriteEndObject();
            w.WriteStartArray("published");
            for (var i = 0; i < 3; i++)
            {
                var t = _content["article"];
                w.WriteStartObject();
                w.WriteString("entry", t.Id(i).ToString());
                w.WriteString("title", t.Title(i));
                w.WriteString("version", "v" + (8 + i).ToString(CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteNumber("count", 3);
            w.WriteBoolean("dryRun", false);
            w.WriteEndObject();
        });
        return new RecordDetail(id, title, new Value("published", Tone: Tone.Good),
            [F("Changeset", id), F("Title", title), F("Published", "3 entries"), FAt("Published", at)], [], json);
    }

    private RecordDetail ChangesetApprove(Operation operation, JsonElement input)
    {
        var id = Str(input, "changeset") ?? SampleChangesetId.ToString();
        var title = TitleOf(id);
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("id", id);
            w.WriteString("title", title);
            w.WriteString("state", "approved");
            w.WriteNumber("version", 5);
            w.WriteEndObject();
        });
        return new RecordDetail(id, title, new Value("approved", Tone: Tone.Good),
            [F("Changeset", id), F("Title", title), F("Approved", "yes")], [], json);
    }

    private RecordDetail JobsRun(Operation operation, JsonElement input)
    {
        var job = Str(input, "job") ?? JobNames[0];
        var at = _now();
        var hasInput = input.TryGetProperty("input", out var jobInput) && jobInput.ValueKind != JsonValueKind.Null;
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("id", SampleRunId);
            w.WriteString("job", job);
            w.WriteString("trigger", "manual");
            w.WriteString("state", "queued");
            w.WriteNumber("attempts", 0);
            w.WriteStartObject("actor");
            w.WriteString("kind", "user");
            w.WriteString("name", "Ines Moe");
            w.WriteString("client", "aronia-devtools");
            w.WriteBoolean("agent", false);
            w.WriteEndObject();
            w.WriteString("createdAt", at.ToString("O", CultureInfo.InvariantCulture));
            w.WriteNull("startedAt");
            w.WriteNull("finishedAt");
            w.WriteNull("result");
            w.WriteNull("error");
            if (hasInput)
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
            w.WriteString("notBefore", at.ToString("O", CultureInfo.InvariantCulture));
            w.WriteEndObject();
        });
        return new RecordDetail(SampleRunId.ToString(), job, new Value("queued", Tone: Tone.Attention),
            [F("Run", SampleRunId.ToString()), F("Job", job), F("State", "queued"), F("Trigger", "manual"), FAt("Created", at)], [], json);
    }

    private RecordDetail TokensCreate(Operation operation, JsonElement input, bool secret)
    {
        var name = Str(input, "name") ?? "Token";
        var kind = Str(input, "kind") ?? "personal";
        var scopes = StringsOf(input, "scopes");
        if (scopes.Count == 0)
        {
            scopes = ["content:read"];
        }
        var site = Str(input, "site");
        var expires = Str(input, "expiresAt");
        var at = _now();
        var id = new Guid("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f92");
        var secretValue = secret ? SampleTokenSecret : null;
        List<Fact> facts =
        [
            F("Token", name), F("Kind", kind), F("Scopes", string.Join(", ", scopes)), FAt("Created", at),
        ];
        if (site is not null)
        {
            facts.Add(F("Site", site));
        }
        if (expires is not null)
        {
            facts.Add(F("Expires", expires));
        }
        if (secretValue is not null)
        {
            facts.Add(F("Secret", secretValue, Tone.Attention));
            facts.Add(F("Note", "The secret is shown once and is not repeated."));
        }
        else
        {
            facts.Add(F("Secret", "not shown again", Tone.Quiet));
        }
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteStartObject("token");
            w.WriteString("id", id);
            w.WriteString("kind", kind);
            w.WriteString("name", name);
            w.WriteString("display", name);
            w.WriteString("user", "Ines Moe");
            w.WriteNull("client");
            w.WriteBoolean("agent", input.TryGetProperty("agent", out var agent) && agent.ValueKind == JsonValueKind.True);
            WriteStrings(w, "scopes", scopes);
            w.WriteStartArray("roles");
            w.WriteEndArray();
            WriteNullable(w, "site", site);
            w.WriteString("createdAt", at.ToString("O", CultureInfo.InvariantCulture));
            WriteNullable(w, "expiresAt", expires);
            w.WriteEndObject();
            WriteNullable(w, "secret", secretValue);
            w.WriteEndObject();
        });
        return new RecordDetail(id.ToString(), name, new Value("created", Tone: Tone.Good), facts, [], json);
    }

    private RecordDetail WebhooksTest(Operation operation, JsonElement input)
    {
        var webhook = Str(input, "webhook") ?? "webhook-0";
        var at = _now();
        var id = new Guid("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f93");
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("id", id);
            w.WriteString("webhook", webhook);
            w.WriteString("messageId", "msg_demo_0001");
            w.WriteNull("eventId");
            w.WriteString("type", "webhook.test");
            w.WriteString("state", "succeeded");
            w.WriteNumber("attempts", 1);
            w.WriteNumber("lastStatus", 200);
            w.WriteString("lastResponse", "ok");
            w.WriteNull("lastError");
            w.WriteString("createdAt", at.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("nextAttemptAt", at.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("deliveredAt", at.ToString("O", CultureInfo.InvariantCulture));
            w.WriteNull("payload");
            w.WriteEndObject();
        });
        return new RecordDetail(id.ToString(), "Test delivery to " + webhook, new Value("delivered", Tone: Tone.Good),
            [F("Webhook", webhook), F("Event", "webhook.test"), F("Status", "200 ok", Tone.Good), FAt("Delivered", at)], [], json);
    }

    private RecordDetail SchemaApply(Operation operation, JsonElement input)
    {
        var at = _now();
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("applied", true);
            w.WriteNumber("revision", 12);
            w.WriteString("hash", "sha256:4be1");
            w.WriteStartObject("plan");
            w.WriteNumber("version", 1);
            w.WriteStartArray("steps");
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteBoolean("dryRun", false);
            w.WriteEndObject();
        });
        return new RecordDetail("schema", "Schema plan", new Value("applied", Tone: Tone.Good),
            [F("Applied", "yes"), F("Revision", "12"), F("Hash", "sha256:4be1"), FAt("Applied", at)], [], json);
    }

    private RecordDetail SystemReset(Operation operation, JsonElement input)
    {
        var at = _now();
        var count = _content.Types.Sum(t => t.Count);
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("entries", count);
            w.WriteBoolean("dryRun", false);
            w.WriteEndObject();
        });
        return new RecordDetail("reset", "Content reset", new Value("reset", Tone: Tone.Bad),
            [F("Entries", count.ToString("N0", CultureInfo.InvariantCulture)), FAt("Reset", at)], [], json);
    }

    private string NextChangesetId()
    {
        lock (_lock)
        {
            _changesetCounter++;
            return "cs-" + _changesetCounter.ToString(CultureInfo.InvariantCulture);
        }
    }

    private string TitleOf(string id)
    {
        lock (_lock)
        {
            return _changesetTitles.TryGetValue(id, out var title) ? title : id;
        }
    }

    private RecordDetail ReadEntries(JsonElement input)
    {
        var typeKeys = StringsOf(input, "type");
        var q = Str(input, "q");
        var site = Str(input, "site");
        var limit = input.TryGetProperty("limit", out var l) && TryInteger(l, out var n) ? (int)Math.Clamp(n, 1, 100) : 20;
        var offset = 0;
        if (Str(input, "cursor") is { } cursor && int.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            offset = Math.Max(0, parsed);
        }
        var all = new List<(DemoType Type, int Row)>();
        foreach (var t in _content.Types)
        {
            if (typeKeys.Count > 0 && !typeKeys.Contains(t.Key))
            {
                continue;
            }
            for (var row = 0; row < t.Count; row++)
            {
                if (site is not null && t.Key != "article" && t.Key != "docPage" && t.Key != "landingPage")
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
        var next = all.Count > offset + limit ? (offset + limit).ToString(CultureInfo.InvariantCulture) : null;
        var json = Json(w =>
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
        var records = page.Select(x => new Record(null,
        [
            TextValue(x.Type.Title(x.Row)),
            TextValue(x.Type.Key),
            TextValue(x.Type.Status(x.Row)),
            TextValue(UrlOf(x.Type, x.Row)),
            TextValue(x.Type.Id(x.Row).ToString()),
        ])).ToList();
        IReadOnlyList<DetailAction> actions = page.Count > 0
            ? [new OperationAction("Read the first entry", new OperationCall("entries.get", Json(w => { w.WriteStartObject(); w.WriteString("entry", page[0].Type.Id(page[0].Row)); w.WriteEndObject(); })))]
            : [];
        return new RecordDetail("entries.find", "Entries", new Value($"{page.Count} shown", Tone: Tone.Plain),
            [F("Type", typeKeys.Count == 0 ? "all" : string.Join(", ", typeKeys)), F("Site", site ?? "all"), F("Returned", page.Count.ToString(CultureInfo.InvariantCulture)), F("Next", next ?? "none")],
            [new RecordsSection("items", "Entries", [new("title", ColumnKind.Text), new("type", ColumnKind.Text), new("status", ColumnKind.Status), new("url", ColumnKind.Text), new("id", ColumnKind.Id)], records)],
            json) { Actions = actions };
    }

    private RecordDetail ReadEntry(JsonElement input)
    {
        var text = Str(input, "entry") ?? "";
        if (!Guid.TryParse(text, out var id))
        {
            throw new DevToolsException(Failure.NotFound, $"There is no entry '{text}'.", "Use an entry's id.");
        }
        var found = false;
        DemoType? type = null;
        var row = 0;
        foreach (var t in _content.Types)
        {
            if (t.RowOf(id) is { } r)
            {
                (found, type, row) = (true, t, r);
                break;
            }
        }
        if (!found)
        {
            throw new DevToolsException(Failure.NotFound, $"There is no entry {id}.", "Refresh to see what is there now.");
        }
        var detail = _content.Detail(id, Str(input, "locale"));
        var json = detail.Json;
        List<Fact> facts =
        [
            F("Type", detail.Type), F("Locale", detail.Locale ?? "en"), F("Status", detail.Status),
            F("URL", detail.Url ?? "none"), F("Locales", string.Join(", ", detail.Locales)),
        ];
        var fields = detail.Fields.Select(f => new Record(null,
        [
            TextValue(f.Key), TextValue(f.Kind.ToString().ToLowerInvariant()), TextValue(f.Text ?? "null"),
        ])).ToList();
        return new RecordDetail(id.ToString(), detail.Title, new Value(detail.Status, Tone: Tone.Plain), facts,
            [new RecordsSection("fields", "Fields", [new("field", ColumnKind.Text), new("kind", ColumnKind.Enum), new("value", ColumnKind.Text)], fields)],
            json) { Actions = detail.Actions };
    }

    private RecordDetail ReadStatistics(JsonElement input)
    {
        var site = Str(input, "site") ?? "main";
        var days = input.TryGetProperty("days", out var d) && TryInteger(d, out var n) ? (int)n : 28;
        var now = _now();
        var to = now.UtcDateTime.Date;
        var from = to.AddDays(-(days - 1));
        var article = _content["article"];
        var rows = Enumerable.Range(0, 5).Select(i => (Row: i * 17, Views: 1200 - i * 173, Change: 0.24 - i * 0.07)).ToList();
        var json = Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("site", site);
            w.WriteString("from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            w.WriteString("to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            w.WriteNumber("days", days);
            w.WriteStartArray("items");
            foreach (var item in rows)
            {
                w.WriteStartObject();
                w.WriteStartObject("entry");
                WriteSummaryFields(w, article, item.Row);
                w.WriteEndObject();
                w.WriteNumber("views", item.Views);
                w.WriteNumber("change", Math.Round(item.Change, 2));
                w.WriteStartArray("viewSeries");
                for (var i = 0; i < days; i++)
                {
                    w.WriteNumberValue(20 + (item.Row + i * 3) % 40);
                }
                w.WriteEndArray();
                w.WriteNumber("fetches", item.Views / 9);
                w.WriteString("published", "2026-11-02");
                w.WriteNull("lastAiSearchFetch");
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        });
        var records = rows.Select(item => new Record(null,
        [
            TextValue(article.Title(item.Row)),
            new Value(item.Views.ToString("N0", CultureInfo.InvariantCulture), item.Views),
            new Value((item.Change >= 0 ? "+" : "") + item.Change.ToString("P0", CultureInfo.InvariantCulture), item.Change, item.Change >= 0 ? Tone.Good : Tone.Bad),
        ])).ToList();
        return new RecordDetail("statistics.pages", "Pages", new Value($"{rows.Count} shown", Tone: Tone.Plain),
            [F("Site", site), F("Days", days.ToString(CultureInfo.InvariantCulture)), F("From", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), F("To", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))],
            [new RecordsSection("items", "Pages", [new("page", ColumnKind.Text), new("views", ColumnKind.Number), new("change", ColumnKind.Text)], records)],
            json);
    }

    private void WriteSummary(Utf8JsonWriter w, DemoType t, int row)
    {
        w.WriteStartObject();
        WriteSummaryFields(w, t, row);
        w.WriteEndObject();
    }

    private static void WriteSummaryFields(Utf8JsonWriter w, DemoType t, int row)
    {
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
            if (change.Published is null) { w.WriteNull("before"); } else { w.WriteString("before", change.Published); }
            if (change.Draft is null) { w.WriteNull("after"); } else { w.WriteString("after", change.Draft); }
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

    private static Value TextValue(string? text) => new(text);

    private static Fact F(string label, string? text, Tone tone = Tone.Plain) => new(label, new Value(text, Tone: tone));
    private static Fact FAt(string label, DateTimeOffset at) => new(label, new Value(at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), at.Ticks));

    private static string TextOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Null => "null",
        _ => value.GetRawText(),
    };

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
        public DemoReview(DemoOperations owner, Operation operation, OperationCall call, RecordDetail preview, Consent consent, DateTimeOffset until)
        {
            Owner = owner;
            Operation = operation;
            Call = call;
            Preview = preview;
            Consent = consent;
            Until = until;
            Environment = owner._environment;
            EnvironmentKind = owner._kind;
        }

        public DemoOperations Owner { get; }
        public bool Ended { get; set; }
        public bool Retried { get; set; }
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
