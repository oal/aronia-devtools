using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// Sync's place: the environments this one pulls from or that have pushed here, from <c>sync.sources</c>, and what
/// <c>system.status</c> says about the database and what waits.
/// </summary>
public static class SyncListing
{
    public const string Key = "sync";
    public const string SourcesPath = "api/authoring/v1/sync/sources";
    public const string StatusPath = "api/authoring/v1/status";
    public const long PendingLimit = 10_000;
    private const string NoAnswer = "Not known";
    private const string OffUntilAdopted = "Jobs, webhooks, email, embeddings and pulls are off until the database is adopted.";
    private const string OutboundOn = "Outbound work stays on, as a production host's policy keeps it on.";
    private const string FilesNotKnown = "The host doesn't say. Fetch files shows what is left to fetch.";
    private const string MissingSources = "This host doesn't have sync.sources. A newer version of Aronia can.";

    public static readonly Listing Info = new(Key, "Sync",
        "The environments this one pulls from or that have pushed here, and the database's restored state.");

    public static readonly IReadOnlyList<RecordColumn> Columns =
    [
        new("environment", ColumnKind.Text),
        new("how", ColumnKind.Text),
        new("state", ColumnKind.Status),
        new("lastSyncedAt", ColumnKind.Date),
        new("lastPublishedAt", ColumnKind.Date),
        new("changeset", ColumnKind.Id),
    ];

    public static readonly IReadOnlyList<RecordColumn> WaitingColumns =
    [
        new("name", ColumnKind.Text),
        new("pending", ColumnKind.Number),
        new("oldestPendingAt", ColumnKind.Date),
    ];

    private sealed record SourceRow(string HostName, string EnvironmentName, string? EnvironmentId, string? EnvironmentKind,
        string? Direction, string? Cursor, string? PendingChangeset, bool? CaughtUp,
        long LastSyncedTicks, long LastPublishedTicks, string Json);

    public static async Task<RecordList> ListAsync(Workspace workspace, CancellationToken ct)
    {
        using var sources = await ReadSourcesAsync(workspace, ct).ConfigureAwait(false);
        var asked = workspace.AskRestored();
        var statusTask = ReadStatusAsync(workspace, ct);
        var catalogTask = workspace.OperationsAsync(ct);
        var (status, statusError) = await statusTask.ConfigureAwait(false);
        using var statusDocument = status;
        var statusRoot = statusDocument is null ? default : statusDocument.RootElement;
        workspace.LearnRestored(asked, statusRoot);
        var actions = await DetailActions.ForSyncAboutAsync(catalogTask, statusRoot, ct).ConfigureAwait(false);
        return Read(sources.RootElement, statusRoot, statusError, actions);
    }

    private static async Task<JsonDocument> ReadSourcesAsync(Workspace workspace, CancellationToken ct)
    {
        try
        {
            return await RecordReader.GetAsync(workspace, SourcesPath, ct).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotFound)
        {
            throw new DevToolsException(Failure.NotFound, MissingSources, null, e);
        }
    }

    private static async Task<(JsonDocument? Document, string? Error)> ReadStatusAsync(Workspace workspace, CancellationToken ct)
    {
        try
        {
            return (await RecordReader.GetAsync(workspace, StatusPath, ct).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotSignedIn)
        {
            throw;
        }
        catch (DevToolsException e)
        {
            return (null, RecordReader.ProblemText(e));
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            return (null, e.Message);
        }
    }

    /// <summary>
    /// Draws the answers of <c>sync.sources</c> and <c>system.status</c> as the place shows them. Public for the demo,
    /// which builds made-up answers in the host's own shape.
    /// </summary>
    public static RecordList Read(JsonElement sources, JsonElement status, string? statusError = null,
        IReadOnlyList<DetailAction>? actions = null)
    {
        var rows = Rows(sources);
        var records = new List<Record>(rows.Count);
        foreach (var row in rows)
        {
            var (state, tone) = StateOf(row.PendingChangeset, row.CaughtUp, row.LastSyncedTicks, row.LastPublishedTicks);
            var pending = row.PendingChangeset;
            records.Add(new Record(row.HostName,
            [
                RecordReader.Text(row.EnvironmentName),
                RecordReader.Text(DirectionText(row.Direction)),
                RecordReader.Text(state, tone),
                RecordReader.Time(row.LastSyncedTicks),
                RecordReader.Time(row.LastPublishedTicks),
                RecordReader.Text(pending, pending is { Length: > 0 } ? Tone.Attention : Tone.Plain,
                    pending is { Length: > 0 } ? new RecordTarget("changesets", pending) : null),
            ]));
        }
        var about = About(status, statusError, actions);
        return new RecordList(Columns, records, null, about);
    }

    private static List<SourceRow> Rows(JsonElement sources)
    {
        var rows = new List<SourceRow>();
        if (sources.ValueKind == JsonValueKind.Object
            && sources.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || JsonValues.String(item, "name") is not { Length: > 0 } hostName)
                {
                    continue;
                }
                JsonElement environment = default;
                var hasEnvironment = item.TryGetProperty("environment", out environment) && environment.ValueKind == JsonValueKind.Object;
                var environmentName = hasEnvironment ? JsonValues.String(environment, "name") : null;
                rows.Add(new SourceRow(
                    hostName,
                    string.IsNullOrEmpty(environmentName) ? hostName : environmentName,
                    hasEnvironment ? JsonValues.String(environment, "id") : null,
                    hasEnvironment ? JsonValues.String(environment, "kind") : null,
                    JsonValues.String(item, "direction"),
                    JsonValues.String(item, "cursor"),
                    JsonValues.String(item, "pendingChangeset"),
                    RecordReader.Bool(item, "caughtUp"),
                    JsonValues.Ticks(item, "lastSyncedAt"),
                    JsonValues.Ticks(item, "lastPublishedAt"),
                    JsonValues.Pretty(item)));
            }
        }
        if (sources.ValueKind == JsonValueKind.Object
            && sources.TryGetProperty("configured", out var configured) && configured.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in configured.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } name)
                {
                    continue;
                }
                if (rows.Any(r => r.Direction == "pull" && string.Equals(r.HostName, name, StringComparison.Ordinal)))
                {
                    continue;
                }
                rows.Add(new SourceRow(name, name, null, null, "pull", null, null, false, 0, 0, SyntheticJson(name)));
            }
        }
        return rows;
    }

    private static string SyntheticJson(string name)
    {
        var quoted = JsonEdit.Text(name).GetRawText();
        return "{\"name\":" + quoted
            + ",\"direction\":\"pull\",\"environment\":null,\"cursor\":null,\"pendingChangeset\":null,\"caughtUp\":false"
            + ",\"lastSyncedAt\":null,\"lastPublishedAt\":null}";
    }

    public static async Task<RecordDetail> RecordAsync(Workspace workspace, string id, CancellationToken ct)
    {
        using var document = await ReadSourcesAsync(workspace, ct).ConfigureAwait(false);
        var row = Rows(document.RootElement).FirstOrDefault(r => string.Equals(r.HostName, id, StringComparison.Ordinal))
            ?? throw new DevToolsException(Failure.NotFound, $"There is no sync source '{id}' on {workspace.Environment.Name}.");
        var (state, tone) = StateOf(row.PendingChangeset, row.CaughtUp, row.LastSyncedTicks, row.LastPublishedTicks);
        var pending = row.PendingChangeset;
        var facts = new List<Fact>();
        RecordReader.AddFact(facts, "Name", RecordReader.Text(row.HostName));
        RecordReader.AddFact(facts, "Environment", RecordReader.Text(NameKind(row.EnvironmentName, row.EnvironmentKind) ?? NoAnswer));
        RecordReader.AddFact(facts, "Environment id", RecordReader.Text(row.EnvironmentId));
        RecordReader.AddFact(facts, "Direction", RecordReader.Text(DirectionText(row.Direction)));
        RecordReader.AddFact(facts, "State", RecordReader.Text(state, tone));
        RecordReader.AddFact(facts, "Cursor", RecordReader.Text(row.Cursor));
        RecordReader.AddFact(facts, "Last synced", RecordReader.Time(row.LastSyncedTicks));
        RecordReader.AddFact(facts, "Last published", RecordReader.Time(row.LastPublishedTicks));
        RecordReader.AddFact(facts, "Pending changeset", pending is { Length: > 0 }
            ? RecordReader.Text(pending, Tone.Attention, new RecordTarget("changesets", pending))
            : RecordReader.Text("None", Tone.Quiet));
        RecordReader.AddFact(facts, "Caught up", RecordReader.YesNo(row.CaughtUp));
        return new RecordDetail(id, row.EnvironmentName, RecordReader.Text(state, tone), facts, [], row.Json);
    }

    public static string DirectionText(string? direction) => direction switch
    {
        "pull" => "pulled from here",
        "push" => "pushes to here",
        _ => direction ?? "",
    };

    public static (string Text, Tone Tone) StateOf(JsonElement item) =>
        StateOf(JsonValues.String(item, "pendingChangeset"), RecordReader.Bool(item, "caughtUp"), JsonValues.Ticks(item, "lastSyncedAt"), JsonValues.Ticks(item, "lastPublishedAt"));

    public static (string Text, Tone Tone) StateOf(string? pending, bool? caughtUp, long lastSyncedTicks, long lastPublishedTicks)
    {
        if (pending is { Length: > 0 })
        {
            return caughtUp == true ? ("waits for approval", Tone.Attention) : ("in a changeset", Tone.Attention);
        }
        if (lastSyncedTicks == 0)
        {
            return ("never", Tone.Quiet);
        }
        if (caughtUp == true)
        {
            return ("up to date", Tone.Good);
        }
        // A host forgets that it was caught up when the changeset is gone, so the times tell a published one from an abandoned one.
        return lastPublishedTicks >= lastSyncedTicks ? ("published", Tone.Good) : ("not finished", Tone.Attention);
    }

    /// <summary>What <c>system.status</c> says of the database: whether it is a restored copy, and whether outbound work is on all the same. Null when it doesn't say.</summary>
    internal static (bool? Restored, bool? OutboundOn) RestoredOf(JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }
        if (status.TryGetProperty("identity", out var identity) && identity.ValueKind == JsonValueKind.Object)
        {
            return (RecordReader.Bool(identity, "restored"), RecordReader.Bool(identity, "outboundOn"));
        }
        return JsonValues.String(status, "restored") switch
        {
            "no" => (false, null),
            "restored" => (true, false),
            "restoredOutboundOn" => (true, true),
            _ => (null, null),
        };
    }

    private static RecordDetail About(JsonElement status, string? statusError, IReadOnlyList<DetailAction>? actions)
    {
        var hasStatus = status.ValueKind == JsonValueKind.Object;
        JsonElement identity = default;
        var hasIdentity = hasStatus && status.TryGetProperty("identity", out identity) && identity.ValueKind == JsonValueKind.Object;
        var (restored, outboundOn) = RestoredOf(status);
        var databaseName = hasIdentity ? JsonValues.String(identity, "name") : null;
        var databaseKind = hasIdentity ? JsonValues.String(identity, "kind") : null;
        var hostName = hasIdentity ? JsonValues.String(identity, "configuredName") : null;
        var hostKind = hasIdentity ? JsonValues.String(identity, "configuredKind") : null;
        var databaseId = hasIdentity ? JsonValues.String(identity, "id") : null;

        var facts = new List<Fact>();
        RecordReader.AddFact(facts, "Restored", restored is null
            ? RecordReader.Text(NoAnswer, Tone.Quiet)
            : RecordReader.YesNo(restored, restored == true ? Tone.Attention : Tone.Plain));
        RecordReader.AddFact(facts, "Database from", TextOrUnknown(NameKind(databaseName, databaseKind),
            restored == true ? Tone.Attention : Tone.Plain));
        RecordReader.AddFact(facts, "This host", TextOrUnknown(NameKind(hostName, hostKind)));
        RecordReader.AddFact(facts, "Database id", TextOrUnknown(databaseId));
        RecordReader.AddFact(facts, "Off until adopted", restored == true
            ? outboundOn == false ? RecordReader.Text(OffUntilAdopted, Tone.Attention)
                : outboundOn == true ? RecordReader.Text(OutboundOn)
                : RecordReader.Text(NoAnswer, Tone.Quiet)
            : restored == false ? RecordReader.Text("Nothing. This database is this host's.")
            : RecordReader.Text(NoAnswer, Tone.Quiet));
        RecordReader.AddFact(facts, "Files at a source", RecordReader.Text(restored == true && outboundOn != true
            ? "Not known. Fetch files is off until the database is adopted."
            : FilesNotKnown, Tone.Quiet));
        if (statusError is { Length: > 0 } error)
        {
            facts.Insert(0, new Fact("Status", RecordReader.Text(error, Tone.Bad)));
        }
        var title = restored == true && !string.IsNullOrEmpty(databaseName) ? $"This database came from {databaseName}"
            : restored == false && !string.IsNullOrEmpty(hostName) ? $"This database is {hostName}'s own"
            : "Sync";
        var state = restored == true
            ? RecordReader.Text(outboundOn == false ? "restored" : "restored, outbound on", Tone.Attention)
            : restored == false ? RecordReader.Text("not restored", Tone.Good)
            : null;
        var work = WorkSection(status, statusError);
        var about = new RecordDetail(Key, title, state, facts, [work], hasStatus ? JsonValues.Pretty(status) : "{}");
        return actions is { Count: > 0 } ? about with { Actions = actions } : about;
    }

    private static RecordsSection WorkSection(JsonElement status, string? statusError)
    {
        var rows = new List<Record>();
        JsonElement consumers = default;
        var hasConsumers = status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty("consumers", out consumers) && consumers.ValueKind == JsonValueKind.Array;
        if (hasConsumers)
        {
            foreach (var consumer in consumers.EnumerateArray())
            {
                if (consumer.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var pending = RecordReader.Long(consumer, "pending");
                var pendingValue = pending is null
                    ? RecordReader.Text(NoAnswer, Tone.Quiet)
                    : pending >= PendingLimit
                        ? new Value("10,000 or more", PendingLimit, Tone.Attention)
                        : RecordReader.Count(pending, pending > 0 ? Tone.Attention : Tone.Plain);
                rows.Add(new Record(null,
                [
                    RecordReader.Text(JsonValues.String(consumer, "name")),
                    pendingValue,
                    RecordReader.Time(consumer, "oldestPendingAt"),
                ]));
            }
        }
        var note = statusError is { Length: > 0 } error ? error
            : hasConsumers ? (rows.Count == 0 ? "No work waits." : null)
            : "The host doesn't say.";
        return new RecordsSection("work", "Work that waits", WaitingColumns, rows)
        {
            Note = note,
            NoteTone = statusError is { Length: > 0 } ? Tone.Bad : Tone.Quiet,
        };
    }

    private static Value TextOrUnknown(string? text, Tone tone = Tone.Plain) =>
        text is { Length: > 0 } ? RecordReader.Text(text, tone) : RecordReader.Text(NoAnswer, Tone.Quiet);

    private static string? NameKind(string? name, string? kind)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
        return string.IsNullOrEmpty(kind) ? name : $"{name} ({kind})";
    }
}
