using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Event handlers, their lag and state, and each handler's failures.</summary>
internal static class HandlerListing
{
    public static readonly Listing Info = new("handlers", "Event handlers",
        "Event handlers, their state and lag, and the events they failed on.");

    public static readonly IReadOnlyList<RecordColumn> Columns =
    [
        new("name", ColumnKind.Text),
        new("state", ColumnKind.Status),
        new("events", ColumnKind.Text),
        new("pending", ColumnKind.Number),
        new("oldestPendingAt", ColumnKind.Date),
        new("parked", ColumnKind.Number),
        new("retrying", ColumnKind.Number),
        new("replaying", ColumnKind.Number),
        new("waitingOn", ColumnKind.Text),
        new("cursorUpdatedAt", ColumnKind.Date),
    ];

    private static readonly IReadOnlyList<RecordColumn> FailureColumns =
    [
        new("event", ColumnKind.Id),
        new("eventType", ColumnKind.Text),
        new("state", ColumnKind.Status),
        new("error", ColumnKind.Text),
        new("attempts", ColumnKind.Number),
        new("reason", ColumnKind.Text),
        new("firstFailedAt", ColumnKind.Date),
        new("lastFailedAt", ColumnKind.Date),
        new("nextAttemptAt", ColumnKind.Date),
    ];

    public static async Task<RecordList> ListAsync(Workspace workspace, CancellationToken ct)
    {
        using var doc = await RecordReader.GetAdminAsync(workspace, "api/authoring/v1/handlers", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var records = new List<Record>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var handler in items.EnumerateArray())
            {
                if (handler.ValueKind != JsonValueKind.Object || JsonValues.String(handler, "name") is not { Length: > 0 } name)
                {
                    continue;
                }
                var (state, tone) = StateOf(handler);
                records.Add(new Record(name,
                [
                    RecordReader.Text(name),
                    RecordReader.Text(state, tone),
                    RecordReader.Text(RecordReader.FilterText(handler, "events")),
                    RecordReader.Count(RecordReader.Long(handler, "pending")),
                    RecordReader.Time(handler, "oldestPendingAt"),
                    RecordReader.Count(RecordReader.Int(handler, "parked"), (RecordReader.Int(handler, "parked") ?? 0) > 0 ? Tone.Attention : Tone.Plain),
                    RecordReader.Count(RecordReader.Int(handler, "retrying")),
                    RecordReader.Count(RecordReader.Int(handler, "replaying")),
                    RecordReader.Text(WaitingText(handler)),
                    RecordReader.Time(handler, "cursorUpdatedAt"),
                ]));
            }
        }
        var runnerOn = RecordReader.Bool(root, "runnerOn");
        var restored = RecordReader.Bool(root, "restored");
        var facts = new List<Fact>();
        RecordReader.AddFact(facts, "Runner", RecordReader.Text(runnerOn == true ? "on" : runnerOn == false ? "off" : null, runnerOn == true ? Tone.Good : Tone.Plain));
        RecordReader.AddFact(facts, "Restored", RecordReader.YesNo(restored, restored == true ? Tone.Attention : Tone.Plain));
        var about = new RecordDetail("handlers", "Event handlers",
            RecordReader.Text(runnerOn == true ? "runner on" : runnerOn == false ? "runner off" : null,
                runnerOn == true ? Tone.Good : Tone.Plain),
            facts, [], JsonValues.Pretty(root));
        return new RecordList(Columns, records, null, about);
    }

    public static async Task<RecordDetail> RecordAsync(Workspace workspace, string id, CancellationToken ct)
    {
        var mainTask = RecordReader.GetAdminAsync(workspace, "api/authoring/v1/handlers", ct);
        var failuresPath = $"api/authoring/v1/handlers/failures?handler={Uri.EscapeDataString(id)}&limit=1000";
        var failuresTask = RecordReader.SectionAsync(async () =>
        {
            using var doc = await RecordReader.GetAdminAsync(workspace, failuresPath, ct).ConfigureAwait(false);
            return FailuresSection(doc.RootElement);
        }, note => new RecordsSection("failures", "Failures", FailureColumns, []) { Note = note, NoteTone = Tone.Bad });
        await Task.WhenAll(mainTask, failuresTask).ConfigureAwait(false);
        using var doc = await mainTask.ConfigureAwait(false);
        var root = doc.RootElement;
        var failures = await failuresTask.ConfigureAwait(false);
        JsonElement found = default;
        var exists = false;
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var handler in items.EnumerateArray())
            {
                if (handler.ValueKind == JsonValueKind.Object && string.Equals(JsonValues.String(handler, "name"), id, StringComparison.Ordinal))
                {
                    found = handler;
                    exists = true;
                    break;
                }
            }
        }
        if (!exists)
        {
            throw new DevToolsException(Failure.NotFound, $"There is no event handler '{id}' on {workspace.Environment.Name}.");
        }
        var (state, tone) = StateOf(found);
        var waitingError = WaitingError(found);
        var facts = new List<Fact>();
        RecordReader.AddFact(facts, "Waiting on", RecordReader.Text(WaitingText(found)));
        RecordReader.AddFact(facts, "Pending", RecordReader.Count(RecordReader.Long(found, "pending")));
        RecordReader.AddFact(facts, "Oldest pending", RecordReader.Time(found, "oldestPendingAt"));
        RecordReader.AddFact(facts, "Parked", RecordReader.Count(RecordReader.Int(found, "parked"), (RecordReader.Int(found, "parked") ?? 0) > 0 ? Tone.Attention : Tone.Plain));
        RecordReader.AddFact(facts, "Retrying", RecordReader.Count(RecordReader.Int(found, "retrying"), (RecordReader.Int(found, "retrying") ?? 0) > 0 ? Tone.Attention : Tone.Plain));
        RecordReader.AddFact(facts, "Replaying", RecordReader.Count(RecordReader.Int(found, "replaying")));
        RecordReader.AddFact(facts, "Declared", RecordReader.YesNo(Declared(found), Declared(found) ? Tone.Plain : Tone.Attention));
        RecordReader.AddFact(facts, "Description", RecordReader.Text(JsonValues.String(found, "description")));
        RecordReader.AddFact(facts, "Events", RecordReader.Text(RecordReader.FilterText(found, "events")));
        RecordReader.AddFact(facts, "Sites", RecordReader.Text(RecordReader.FilterAllText(found, "sites", workspace.SiteName)));
        RecordReader.AddFact(facts, "Types", RecordReader.Text(RecordReader.FilterAllText(found, "types")));
        RecordReader.AddFact(facts, "Kinds", RecordReader.Text(RecordReader.FilterAllText(found, "kinds")));
        RecordReader.AddFact(facts, "Locales", RecordReader.Text(RecordReader.FilterAllText(found, "locales")));
        RecordReader.AddFact(facts, "On failure", RecordReader.Text(JsonValues.String(found, "onFailure")));
        RecordReader.AddFact(facts, "Max attempts", RecordReader.Number(RecordReader.Int(found, "maxAttempts")));
        RecordReader.AddFact(facts, "Timeout (s)", RecordReader.Number(RecordReader.Int(found, "timeoutSeconds")));
        RecordReader.AddFact(facts, "Start at", RecordReader.Text(JsonValues.String(found, "startAt")));
        RecordReader.AddFact(facts, "Runs when restored", RecordReader.YesNo(RecordReader.Bool(found, "runsWhenRestored")));
        RecordReader.AddFact(facts, "Include own events", RecordReader.YesNo(RecordReader.Bool(found, "includeOwnEvents")));
        RecordReader.AddFact(facts, "Cursor", RecordReader.Text(JsonValues.String(found, "cursor")));
        RecordReader.AddFact(facts, "Cursor updated", RecordReader.Time(found, "cursorUpdatedAt"));
        var sections = new List<Section>();
        if (waitingError is { Length: > 0 })
        {
            sections.Add(new TextSection("error", "Latest error", waitingError));
        }
        sections.Add(failures);
        return new RecordDetail(id, id, RecordReader.Text(state, tone), facts, sections, JsonValues.Pretty(found));
    }

    private static bool Declared(JsonElement handler) => RecordReader.Bool(handler, "declared") ?? true;

    public static (string Text, Tone Tone) StateOf(JsonElement handler)
    {
        if (!Declared(handler))
        {
            return ("no longer declared", Tone.Attention);
        }
        if (handler.TryGetProperty("waitingOn", out var waiting) && waiting.ValueKind == JsonValueKind.Object
            && JsonValues.String(waiting, "state") is { Length: > 0 } state)
        {
            return (state, FailureTone(state));
        }
        return (RecordReader.Long(handler, "pending") ?? 0) > 0
            ? ("behind", Tone.Attention)
            : ("up to date", Tone.Good);
    }

    private static string? WaitingError(JsonElement handler) =>
        handler.TryGetProperty("waitingOn", out var waiting) && waiting.ValueKind == JsonValueKind.Object
            ? JsonValues.String(waiting, "error")
            : null;

    private static string? WaitingText(JsonElement handler)
    {
        if (!handler.TryGetProperty("waitingOn", out var waiting) || waiting.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var eventType = JsonValues.String(waiting, "eventType") ?? "event";
        var eventId = JsonValues.String(waiting, "event");
        var error = RecordReader.FirstLine(JsonValues.String(waiting, "error"));
        var attempts = RecordReader.Int(waiting, "attempts") ?? 0;
        var reason = JsonValues.String(waiting, "reason");
        var tried = reason is null ? $"failed {attempts} time(s)"
            : attempts == 0 ? "waited for another operation"
            : $"waited for another operation, failed {attempts} time(s)";
        var name = string.IsNullOrEmpty(eventId) ? eventType : $"{eventType} {eventId}";
        return string.IsNullOrEmpty(error) ? $"{name} ({tried})" : $"{name} ({tried}: {error})";
    }

    private static RecordsSection FailuresSection(JsonElement root)
    {
        var rows = new List<Record>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var failure in items.EnumerateArray())
            {
                if (failure.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var state = JsonValues.String(failure, "state");
                var error = JsonValues.String(failure, "error");
                rows.Add(new Record(null,
                [
                    RecordReader.Text(JsonValues.String(failure, "event")),
                    RecordReader.Text(JsonValues.String(failure, "eventType")),
                    RecordReader.Text(state, FailureTone(state)),
                    RecordReader.Text(error, error is { Length: > 0 } ? Tone.Bad : Tone.Plain),
                    RecordReader.Count(RecordReader.Int(failure, "attempts")),
                    RecordReader.Text(JsonValues.String(failure, "reason")),
                    RecordReader.Time(failure, "firstFailedAt"),
                    RecordReader.Time(failure, "lastFailedAt"),
                    RecordReader.Time(failure, "nextAttemptAt"),
                ]));
            }
        }
        return new RecordsSection("failures", "Failures", FailureColumns, rows)
        {
            Note = rows.Count == 0 ? "No failures." : null,
        };
    }

    public static Tone FailureTone(string? state) => state switch
    {
        "parked" => Tone.Attention,
        "retrying" => Tone.Attention,
        "replay" => Tone.Plain,
        _ => Tone.Plain,
    };
}
