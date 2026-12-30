using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.Cli.Host;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// What the answers of <c>sync.pull</c> mean. The host does one step a call: it writes a page into a changeset, or publishes it at the end. A person agrees to the
/// whole pull once, so the <see cref="Writer"/> asks this after each step whether to go on. This sends nothing itself.
/// Public for the demo, whose made-up pull ends the same way.
/// </summary>
public sealed class Pull(Uri baseUrl)
{
    public const string Name = "sync.pull";
    public const string NotShown = "Only the first page was tried. The pull goes on to the end and then publishes what it wrote, or asks for approval where that is needed.";
    private const int MostSteps = 10_000, MostConflicts = 1_000;

    /// <summary>The conflicts that are kept, as the host wrote them.</summary>
    private readonly List<string> _conflicts = [];
    private JsonElement? _last;
    private string? _changeset;
    private int _steps, _written, _conflictCount;
    private bool _repeated = true;

    /// <summary>The one operation that goes on after an answer. The name is compared as it is written.</summary>
    public static bool Is(Operation operation) => string.Equals(operation.Name, Name, StringComparison.Ordinal);

    /// <summary>What has been done so far, in a sentence.</summary>
    public string Progress => Said($"Step {_steps:N0}: {Count(_written, "change")} written, {Count(_conflictCount, "conflict")}");

    /// <summary>
    /// The call of every step after the first: the same input without <c>reset</c>, which would start the pull over. The host reads names without regard to case.
    /// </summary>
    public static OperationCall Following(OperationCall call)
    {
        using var input = JsonDocument.Parse(call.Json);
        static bool Resets(JsonProperty property) => property.Name.Equals("reset", StringComparison.OrdinalIgnoreCase);
        return !input.RootElement.EnumerateObject().Any(Resets) ? call : call with
        {
            Json = Write(json =>
            {
                foreach (var property in input.RootElement.EnumerateObject().Where(p => !Resets(p)))
                {
                    json.WritePropertyName(property.Name);
                    json.WriteRawValue(property.Value.GetRawText());
                }
            }),
        };
    }

    /// <summary>Takes a step that was done. Gives the outcome of the pull when it was the last one, and null when there is more to do.</summary>
    public Outcome? Take(Outcome.Done step)
    {
        var answer = Parsed(step.Answer.Json);
        var same = _last is { } before && Same(before, answer);
        _last = answer;
        _steps++;
        _repeated &= step.Repeated;
        _changeset = Text(answer, "changeset") ?? _changeset;
        _written += Items(answer, "applied").Count(a => Text(a, "outcome") != "unchanged");
        foreach (var conflict in Items(answer, "conflicts"))
        {
            _conflictCount++;
            if (_conflicts.Count < MostConflicts)
            {
                _conflicts.Add(conflict.GetRawText());
            }
        }
        if (!JsonValues.Bool(answer, "more") || Text(answer, "step") is "awaitingApproval" or "upToDate" or "abandoned")
        {
            return Done(Text(answer, "step") == "awaitingApproval" ? "The content is in a changeset here, and isn't published before someone approves it." : null);
        }
        return same ? Failed("The host gave the same answer twice in a row, so the pull doesn't get any further.")
            : _steps >= MostSteps ? Failed("The host still has more, and that is as far as one pull goes.")
            : null;
    }

    /// <summary>The outcome when the person stopped it between two steps.</summary>
    public Outcome.Done Stopped() => Done("Stopped before the end. Pull again to go on.");

    /// <summary>The outcome of the pull when a step wasn't done. That nothing was changed only holds for the first one.</summary>
    public Outcome Ended(Outcome step) => _steps == 0 ? step : step switch
    {
        Outcome.Stale => new Outcome.Stale("The content is in a changeset here. Check again to publish it."),
        Outcome.Refused { Problem: var p } => new Outcome.Refused(new DevToolsException(p.Failure, $"{StepsDone} {p.Message}", p.Hint, p.InnerException)
        {
            Errors = p.Errors, NeedsAdmin = p.NeedsAdmin, MayHaveRun = p.MayHaveRun,
        }),
        Outcome.Unknown u => u with { Message = $"{StepsDone} This is about the next one. {u.Message}" },
        _ => step,
    };

    private string StepsDone => Said($"{Count(_steps, "step")} {(_steps == 1 ? "was" : "were")} done.");

    private Outcome.Refused Failed(string why) =>
        new(new DevToolsException(Failure.Unexpected, $"{StepsDone} {why}", "Look at the changeset that the pull writes to, and pull again to go on."));

    /// <param name="state">What the person must know when the pull didn't end with the content published.</param>
    private Outcome.Done Done(string? state)
    {
        var last = _last ?? default;
        var page = Text(last, "step") == "awaitingApproval" ? Page(Text(last, "approvalPath")) : null;
        var answer = Answers.Read(Name, Write(json =>
        {
            json.WriteString("step", Text(last, "step"));
            json.WriteString("changeset", _changeset);
            json.WriteNumber("steps", _steps);
            json.WriteNumber("written", _written);
            json.WriteNumber("conflictCount", _conflictCount);
            json.WriteString("cursor", Text(last, "cursor"));
            if (page is not null)
            {
                json.WriteString("approvalUrl", page.AbsoluteUri);
            }
            json.WriteStartArray("conflicts");
            foreach (var conflict in _conflicts)
            {
                json.WriteRawValue(conflict);
            }
            json.WriteEndArray();
        }));
        return new Outcome.Done(answer with
        {
            State = state is null ? null : new Value(state, Tone: Tone.Attention),
            Sections = [.. answer.Sections.Select(s => s.Key != "conflicts" ? s : s with
            {
                Total = _conflictCount,
                Note = _conflictCount > _conflicts.Count ? Said($"Only the first {_conflicts.Count:N0} of {_conflictCount:N0} conflicts are kept here.") : s.Note,
            })],
            Actions = page is null ? [] : [new PageAction("Approve in admin", page)],
        }, _repeated);
    }

    /// <summary>The page on this host that a path names, or null when it leads anywhere else.</summary>
    private Uri? Page(string? path) =>
        !string.IsNullOrEmpty(path) && HostAddresses.IsWeb(baseUrl) && Uri.TryCreate(HostAddresses.Page(baseUrl, path), UriKind.Absolute, out var page) && HostAddresses.IsWeb(page)
            ? page : null;

    /// <summary>An answer that can't be read here still tells that the step was done, so it is one without anything in it.</summary>
    private static JsonElement Parsed(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 1_000 });
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static bool Same(JsonElement one, JsonElement other)
    {
        try
        {
            return JsonElement.DeepEquals(one, other);
        }
        catch (InvalidOperationException)
        {
            // Text that isn't valid Unicode can only be compared as it was written.
            return one.GetRawText() == other.GetRawText();
        }
    }

    private static string? Text(JsonElement answer, string name)
    {
        try
        {
            return JsonValues.String(answer, name);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement answer, string name) =>
        answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static string Count(int number, string what) => Said($"{number:N0} {what}{(number == 1 ? "" : "s")}");
    private static string Said(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static string Write(Action<Utf8JsonWriter> properties)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            properties(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
