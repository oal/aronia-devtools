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
    private const string NoAnswer = "Not known";
    private const string OffUntilAdopted = "Jobs, webhooks, email and other outbound work are off until the database is adopted.";
    private const string OutboundOn = "Outbound work stays on, as a production host's policy keeps it on.";
    private const string FilesNotKnown = "The host doesn't say. Fetch files shows what is left to fetch.";

    public static readonly Listing Info = new(Key, "Sync",
        "The environments this one pulls from or that have pushed here, and the database's restored state.");

    public static readonly IReadOnlyList<RecordColumn> Columns =
    [
        new("name", ColumnKind.Text),
        new("direction", ColumnKind.Text),
        new("state", ColumnKind.Status),
        new("lastSyncedAt", ColumnKind.Date),
        new("lastPublishedAt", ColumnKind.Date),
        new("pendingChangeset", ColumnKind.Id),
    ];

    public static async Task<RecordList> ListAsync(Workspace workspace, CancellationToken ct)
    {
        var sourcesTask = RecordReader.GetAsync(workspace, SourcesPath, ct);
        var statusTask = ReadStatusAsync(workspace, ct);
        var catalogTask = workspace.OperationsAsync(ct);
        await Task.WhenAll(sourcesTask, statusTask).ConfigureAwait(false);
        using var sources = await sourcesTask.ConfigureAwait(false);
        var (status, statusError) = await statusTask.ConfigureAwait(false);
        using var statusDocument = status;
        var statusRoot = statusDocument is null ? default : statusDocument.RootElement;
        var actions = await DetailActions.ForSyncAboutAsync(catalogTask, statusRoot, sources.RootElement, ct).ConfigureAwait(false);
        return Read(sources.RootElement, statusRoot, statusError, actions);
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
        var records = new List<Record>();
        if (sources.ValueKind == JsonValueKind.Object
            && sources.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || JsonValues.String(item, "name") is not { Length: > 0 } name)
                {
                    continue;
                }
                var (state, tone) = StateOf(item);
                var pending = JsonValues.String(item, "pendingChangeset");
                records.Add(new Record(name,
                [
                    RecordReader.Text(name),
                    RecordReader.Text(DirectionText(JsonValues.String(item, "direction"))),
                    RecordReader.Text(state, tone),
                    RecordReader.Time(item, "lastSyncedAt"),
                    RecordReader.Time(item, "lastPublishedAt"),
                    RecordReader.Text(pending, pending is { Length: > 0 } ? Tone.Attention : Tone.Plain,
                        pending is { Length: > 0 } ? new RecordTarget("changesets", pending) : null),
                ]));
            }
        }
        var about = About(status, statusError, sources, actions);
        return new RecordList(Columns, records, null, about);
    }

    public static async Task<RecordDetail> RecordAsync(Workspace workspace, string id, CancellationToken ct)
    {
        using var document = await RecordReader.GetAsync(workspace, SourcesPath, ct).ConfigureAwait(false);
        var root = document.RootElement;
        JsonElement found = default;
        var exists = false;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && string.Equals(JsonValues.String(item, "name"), id, StringComparison.Ordinal))
                {
                    found = item;
                    exists = true;
                    break;
                }
            }
        }
        if (!exists)
        {
            throw new DevToolsException(Failure.NotFound, $"There is no sync source '{id}' on {workspace.Environment.Name}.");
        }
        var name = JsonValues.String(found, "name") ?? id;
        var direction = JsonValues.String(found, "direction");
        var (state, tone) = StateOf(found);
        var pending = JsonValues.String(found, "pendingChangeset");
        var facts = new List<Fact>();
        RecordReader.AddFact(facts, "Name", RecordReader.Text(name));
        RecordReader.AddFact(facts, "Direction", RecordReader.Text(DirectionText(direction)));
        RecordReader.AddFact(facts, "State", RecordReader.Text(state, tone));
        if (found.TryGetProperty("environment", out var environment) && environment.ValueKind == JsonValueKind.Object)
        {
            var label = NameKind(JsonValues.String(environment, "name"), JsonValues.String(environment, "kind"));
            RecordReader.AddFact(facts, "Environment", RecordReader.Text(label));
            RecordReader.AddFact(facts, "Environment id", RecordReader.Text(JsonValues.String(environment, "id")));
        }
        else
        {
            RecordReader.AddFact(facts, "Environment", RecordReader.Text(NoAnswer, Tone.Quiet));
        }
        RecordReader.AddFact(facts, "Cursor", RecordReader.Text(JsonValues.String(found, "cursor")));
        RecordReader.AddFact(facts, "Last synced", RecordReader.Time(found, "lastSyncedAt"));
        RecordReader.AddFact(facts, "Last published", RecordReader.Time(found, "lastPublishedAt"));
        RecordReader.AddFact(facts, "Pending changeset", pending is { Length: > 0 }
            ? RecordReader.Text(pending, Tone.Attention, new RecordTarget("changesets", pending))
            : RecordReader.Text("None", Tone.Quiet));
        RecordReader.AddFact(facts, "Caught up", RecordReader.YesNo(RecordReader.Bool(found, "caughtUp")));
        return new RecordDetail(id, name, RecordReader.Text(state, tone), facts, [], JsonValues.Pretty(found));
    }

    public static string DirectionText(string? direction) => direction switch
    {
        "pull" => "pulled from here",
        "push" => "pushes to here",
        _ => direction ?? "",
    };

    public static (string Text, Tone Tone) StateOf(JsonElement item)
    {
        var pending = JsonValues.String(item, "pendingChangeset");
        if (pending is { Length: > 0 })
        {
            return RecordReader.Bool(item, "caughtUp") == true
                ? ("waiting for approval", Tone.Attention)
                : ("in a changeset", Tone.Attention);
        }
        return ("up to date", Tone.Good);
    }

    private static RecordDetail About(JsonElement status, string? statusError, JsonElement sources, IReadOnlyList<DetailAction>? actions)
    {
        var hasStatus = status.ValueKind == JsonValueKind.Object;
        JsonElement identity = default;
        var hasIdentity = hasStatus && status.TryGetProperty("identity", out identity) && identity.ValueKind == JsonValueKind.Object;
        var restoredText = hasStatus ? JsonValues.String(status, "restored") : null;
        bool? restored = hasIdentity ? RecordReader.Bool(identity, "restored") : restoredText switch
        {
            "no" => false,
            "restored" or "restoredOutboundOn" => true,
            _ => null,
        };
        bool? outboundOn = hasIdentity ? RecordReader.Bool(identity, "outboundOn") : restoredText switch
        {
            "restored" => false,
            "restoredOutboundOn" => true,
            _ => null,
        };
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
        RecordReader.AddFact(facts, "Files at a source", RecordReader.Text(restored == true
            ? "Not known. Fetch files is off until the database is adopted."
            : FilesNotKnown, Tone.Quiet));
        if (PendingSources(sources) is { } pending)
        {
            RecordReader.AddFact(facts, "Waiting work", pending.Count == 0
                ? RecordReader.Text("None", Tone.Quiet)
                : RecordReader.Text($"{pending.Count} pending: {string.Join(", ", pending)}", Tone.Attention));
        }
        else
        {
            RecordReader.AddFact(facts, "Waiting work", RecordReader.Text(NoAnswer, Tone.Quiet));
        }
        if (ConfiguredSources(sources) is { } configured)
        {
            RecordReader.AddFact(facts, "Configured sources", configured.Count == 0
                ? RecordReader.Text("None", Tone.Quiet)
                : RecordReader.Text(string.Join(", ", configured)));
        }
        else
        {
            RecordReader.AddFact(facts, "Configured sources", RecordReader.Text(NoAnswer, Tone.Quiet));
        }
        if (statusError is { Length: > 0 } error)
        {
            facts.Insert(0, new Fact("Status", RecordReader.Text(error, Tone.Bad)));
        }
        var state = restored == true
            ? RecordReader.Text(outboundOn == false ? "restored" : "restored, outbound on", Tone.Attention)
            : restored == false ? RecordReader.Text("not restored", Tone.Good)
            : null;
        var about = new RecordDetail(Key, "Sync", state, facts, [], hasStatus ? JsonValues.Pretty(status) : "{}");
        return actions is { Count: > 0 } ? about with { Actions = actions } : about;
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

    private static List<string>? PendingSources(JsonElement sources)
    {
        if (sources.ValueKind != JsonValueKind.Object
            || !sources.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var pending = new List<string>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            if (JsonValues.String(item, "pendingChangeset") is { Length: > 0 })
            {
                pending.Add(JsonValues.String(item, "name") ?? JsonValues.String(item, "pendingChangeset")!);
            }
        }
        return pending;
    }

    private static List<string>? ConfiguredSources(JsonElement sources)
    {
        if (sources.ValueKind != JsonValueKind.Object
            || !sources.TryGetProperty("configured", out var configured) || configured.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var names = new List<string>();
        foreach (var item in configured.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
            {
                names.Add(name);
            }
        }
        return names;
    }
}
