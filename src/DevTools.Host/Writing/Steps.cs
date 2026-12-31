using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.Cli.Host;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// What the answers of an operation in several calls mean (<see cref="Stepped"/>). A person agrees to the whole of it once, so the <see cref="Writer"/> asks this
/// after each step whether to go on, and with which call. This sends nothing itself. The writer gives every step an idempotency key of its own, also one whose
/// call is the same as the one before. Only a step without an answer is sent again with its key.
/// Public for the demo, whose made-up steps end the same way.
/// </summary>
public abstract class Stepping
{
    /// <summary>How many steps one run may take, so that a host that always has more doesn't keep it going.</summary>
    private protected virtual int Most => 10_000;

    /// <summary>Whether the host may have good reasons to give the same answer twice in a row.</summary>
    private protected virtual bool MayRepeat => false;

    private protected Stepping(OperationCall call) => Next = call;

    /// <summary>The steps of an operation, or null for one that is a single call.</summary>
    public static Stepping? Of(Operation operation, OperationCall call, Uri baseUrl) =>
        SyncPull.Is(operation) ? new Pull(call, baseUrl) : FetchFiles.Is(operation) ? new Fetching(call) : null;

    /// <summary>The call of the next step. It is another one when <see cref="Take"/> has given null.</summary>
    public OperationCall Next { get; private protected set; }

    /// <summary>What has been done so far, in a sentence.</summary>
    public abstract string Progress { get; }

    /// <summary>How many steps were done.</summary>
    private protected int Number { get; private set; }

    /// <summary>Whether the host had done every step before it was asked this time.</summary>
    private protected bool Repeated { get; private set; } = true;

    /// <summary>The latest answer.</summary>
    private protected JsonElement Last { get; private set; }

    /// <summary>Takes a step that was done. Gives the outcome of the whole when it was the last one, and null when there is more to do.</summary>
    public Outcome? Take(Outcome.Done step)
    {
        var (before, answer) = (Last, Parsed(step.Answer.Json));
        Last = answer;
        Taken(step);
        return Read(answer) ?? (Number > 1 && !MayRepeat && Same(before, answer) ? Failed("The host gave the same answer twice in a row, so it doesn't get any further.")
            : Number >= Most ? Failed("The host still has more, and that is as far as one run goes.")
            : null);
    }

    private protected void Taken(Outcome.Done step)
    {
        Number++;
        Repeated &= step.Repeated;
    }

    /// <summary>Counts what a step did, and sets <see cref="Next"/>. Gives the outcome when nothing should follow it.</summary>
    private protected abstract Outcome? Read(JsonElement answer);

    /// <summary>The outcome when the person stopped it between two steps.</summary>
    public abstract Outcome.Done Stopped();

    /// <summary>What to say when a later step needs a new review.</summary>
    private protected abstract string CheckAgain { get; }

    /// <summary>What to do when it stopped getting any further.</summary>
    private protected abstract string AfterFailure { get; }

    /// <summary>The outcome of the whole when a step wasn't done. That nothing was changed only holds for the first one.</summary>
    public virtual Outcome Ended(Outcome step) => Number == 0 ? step : step switch
    {
        Outcome.Stale => new Outcome.Stale(CheckAgain),
        Outcome.Refused { Problem: var p } => new Outcome.Refused(new DevToolsException(p.Failure, $"{StepsDone} {p.Message}", p.Hint, p.InnerException)
        {
            Errors = p.Errors, NeedsAdmin = p.NeedsAdmin, MayHaveRun = p.MayHaveRun, AtSource = p.AtSource, SignInAtSource = p.SignInAtSource, SendAllAgain = p.SendAllAgain,
        }),
        Outcome.Unknown u => u with { Message = $"{StepsDone} This is about the next one. {u.Message}" },
        _ => step,
    };

    private string StepsDone => Said($"{Count(Number, "step")} {(Number == 1 ? "was" : "were")} done.");

    private protected Outcome.Refused Failed(string why) => new(new DevToolsException(Failure.Unexpected, $"{StepsDone} {why}", AfterFailure));

    /// <summary>What was done in all, drawn from a JSON of its own.</summary>
    /// <param name="state">What the person must know when it didn't come to its end.</param>
    /// <param name="listed">The name of the list that <paramref name="kept"/> is, of which <paramref name="count"/> were counted.</param>
    private protected Outcome.Done Done(string operation, string? state, string listed, List<string> kept, int count, Action<Utf8JsonWriter> properties, params DetailAction[] actions)
    {
        var answer = Answers.Read(operation, Write(json =>
        {
            properties(json);
            json.WriteStartArray(listed);
            foreach (var item in kept)
            {
                json.WriteRawValue(item);
            }
            json.WriteEndArray();
        }));
        return new Outcome.Done(answer with
        {
            State = state is null ? null : new Value(state, Tone: Tone.Attention),
            Sections = [.. answer.Sections.Select(s => s.Key != listed ? s : s with
            {
                Total = count,
                Note = count > kept.Count ? Said($"Only the first {kept.Count:N0} of {count:N0} {(listed == "conflicts" ? "conflicts" : "files")} are kept here.") : s.Note,
            })],
            Actions = actions,
        }, Repeated);
    }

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

    internal static string? Text(JsonElement answer, string name)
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

    internal static IEnumerable<JsonElement> Items(JsonElement answer, string name) =>
        answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    /// <summary>The page on this host that a path names, or null when it leads anywhere else.</summary>
    internal static Uri? PageAt(Uri baseUrl, string? path) =>
        !string.IsNullOrEmpty(path) && HostAddresses.IsWeb(baseUrl) && Uri.TryCreate(HostAddresses.Page(baseUrl, path), UriKind.Absolute, out var page) && HostAddresses.IsWeb(page)
            ? page : null;

    internal static string Count(long number, string what) => Said($"{number:N0} {what}{(number == 1 ? "" : "s")}");
    internal static string Said(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    internal static string Write(Action<Utf8JsonWriter> properties)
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

/// <summary>The steps of <c>sync.pull</c>: the host writes a page into a changeset, or publishes it at the end.</summary>
public sealed class Pull(OperationCall call, Uri baseUrl) : Stepping(call)
{
    public const string NotShown = "Only the first page was tried. The pull goes on to the end and then publishes what it wrote, together with what an earlier pull left in the same changeset, or asks for approval where that is needed.";
    public const string PublishesAtOnce = "This publishes the changeset that an earlier pull left here. What is in it isn't shown: look at the changeset first.";
    private const int MostConflicts = 1_000;

    /// <summary>The conflicts that are kept, as the host wrote them.</summary>
    private readonly List<string> _conflicts = [];
    private string? _changeset;
    private int _written, _conflictCount;

    public override string Progress => Said($"Step {Number:N0}: {Count(_written, "change")} written, {Count(_conflictCount, "conflict")}");
    private protected override string CheckAgain => "The content is in a changeset here. Check again to publish it.";
    private protected override string AfterFailure => "Look at the changeset that the pull writes to, and pull again to go on.";

    private protected override Outcome? Read(JsonElement answer)
    {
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
        if (JsonValues.Bool(answer, "more") && Text(answer, "step") is not ("awaitingApproval" or "upToDate" or "abandoned"))
        {
            Next = SyncPull.Following(Next);
            return null;
        }
        return Done(Text(answer, "step") switch
        {
            "awaitingApproval" => "The content is in a changeset here, and isn't published before someone approves it.",
            "abandoned" => "The changeset of the pull was abandoned here, so nothing of it was published. Its changes only come again when they change at the source, or with reset.",
            _ => null,
        });
    }

    public override Outcome.Done Stopped() => Done("Stopped before the end. Pull again to go on.");

    private Outcome.Done Done(string? state)
    {
        var page = Text(Last, "step") == "awaitingApproval" ? PageAt(baseUrl, Text(Last, "approvalPath")) : null;
        return Done(SyncPull.Name, state, "conflicts", _conflicts, _conflictCount, json =>
        {
            json.WriteString("step", Text(Last, "step"));
            json.WriteString("changeset", _changeset);
            json.WriteNumber("steps", Number);
            json.WriteNumber("written", _written);
            json.WriteNumber("conflictCount", _conflictCount);
            json.WriteString("cursor", Text(Last, "cursor"));
            if (page is not null)
            {
                json.WriteString("approvalUrl", page.AbsoluteUri);
            }
        }, page is null ? [] : [new PageAction("Approve in admin", page)]);
    }
}

/// <summary>
/// The steps of <c>sync.fetchFiles</c>: a page of files a call, in the order of their hashes. Each page starts where the one before it ended. A file that was
/// fetched is no longer at its source, so a run that stopped is gone on with by starting a new one.
/// </summary>
public sealed class Fetching(OperationCall call) : Stepping(call)
{
    private const int MostFailed = 1_000;

    /// <summary>The files that weren't fetched, as the host wrote them.</summary>
    private readonly List<string> _failed = [];
    private int _fetched, _here, _removed, _failedCount;
    private long _bytes, _left;
    private string? _after = Given(call);

    public override string Progress => Said($"Page {Number:N0}: {Count(_fetched, "file")} fetched, {_failedCount:N0} failed, {_left:N0} left");
    private protected override string CheckAgain => "What was fetched stays here. Check again to go on.";
    private protected override string AfterFailure => "What was fetched stays here. Fetch files again to go on.";

    private protected override Outcome? Read(JsonElement answer)
    {
        _left = Left(answer);
        foreach (var file in Items(answer, "files"))
        {
            switch (Text(file, "outcome"))
            {
                case "fetched": _fetched++; _bytes += Size(file); break;
                case "present": _here++; break;
                case "removed": _removed++; break;
                default:
                    // Also a word that this version doesn't know: the file isn't known to be here.
                    _failedCount++;
                    if (_failed.Count < MostFailed)
                    {
                        _failed.Add(file.GetRawText());
                    }
                    break;
            }
        }
        if (!JsonValues.Bool(answer, "more"))
        {
            return Done(_failedCount > 0 ? Said($"{Count(_failedCount, "file")} couldn't be fetched.{(_left > _failedCount ? Said($" {Count(_left, "file")} in all {Are(_left)} still at a source.") : "")} Fetch files again to try once more.")
                : _left > 0 ? Said($"{Count(_left, "file")} {Are(_left)} still at a source. With source or after in the input, only some are fetched.")
                : null);
        }
        // The places only go up. One that didn't would have the same files looked at for ever.
        if (Text(answer, "next") is not { Length: > 0 } next || string.CompareOrdinal(next, _after) <= 0)
        {
            return Failed("The host has more, and didn't say where the next page starts.");
        }
        _after = next;
        Next = FetchFiles.Following(Next, next);
        return null;
    }

    public override Outcome.Done Stopped() => Done(Said($"Stopped before the end. {Count(_left, "file")} {Are(_left)} still at a source. Fetch files again to go on."));

    private Outcome.Done Done(string? state) => Done(FetchFiles.Name, state, "failed", _failed, _failedCount, json =>
    {
        json.WriteNumber("pages", Number);
        json.WriteNumber("fetched", _fetched);
        json.WriteNumber("fetchedBytes", _bytes);
        json.WriteNumber("present", _here);
        json.WriteNumber("removed", _removed);
        json.WriteNumber("failedCount", _failedCount);
        json.WriteNumber("left", _left);
    });

    /// <summary>The place that the person's own input starts after. The host reads the name without regard to case.</summary>
    private static string? Given(OperationCall call)
    {
        using var input = CallRequest.Input(call);
        return input.RootElement.EnumerateObject().Where(p => p.Name.Equals("after", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
            .Select(p => Text(input.RootElement, p.Name)).LastOrDefault();
    }

    /// <summary>What the dry run of the first page can't show.</summary>
    public static IEnumerable<string> NotShown(JsonElement answer)
    {
        if (JsonValues.Bool(answer, "more"))
        {
            yield return Said($"Only the first page is listed. {Count(Left(answer), "file")} {Are(Left(answer))} still at a source, counting every source, and the run goes on to the last one it is for.");
        }
        if (NothingToDo(answer) is null)
        {
            yield return "Whether a source still has a file is only known when it is fetched.";
        }
    }

    /// <summary>That there is nothing to fetch, or null when there is something, or it isn't known.</summary>
    public static string? NothingToDo(JsonElement answer) =>
        answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > 0 || JsonValues.Bool(answer, "more") ? null
        : Left(answer) is > 0 and var left ? Said($"{Count(left, "file")} {Are(left)} still at a source, but none that this input asks for.")
        : "No file is still at a source.";

    private static long Left(JsonElement answer) => Whole(answer, "left");
    private static long Size(JsonElement file) => Math.Min(Whole(file, "size"), int.MaxValue * 1_000L);
    private static long Whole(JsonElement of, string name) =>
        of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number > 0 ? number : 0;
    private static string Are(long number) => number == 1 ? "is" : "are";
}
