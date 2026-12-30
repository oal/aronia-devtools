using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Declared jobs, a job's runs, and one run with its log.</summary>
internal static class JobListing
{
    public const string RunPrefix = "run:";

    public static readonly Listing Info = new("jobs", "Jobs",
        "The declared jobs: their schedules, next and latest runs, and each run with its log.");

    public static readonly IReadOnlyList<RecordColumn> Columns =
    [
        new("name", ColumnKind.Text),
        new("schedule", ColumnKind.Text),
        new("nextRunAt", ColumnKind.Date),
        new("lastRunAt", ColumnKind.Date),
        new("lastState", ColumnKind.Status),
        new("destructive", ColumnKind.Boolean),
        new("description", ColumnKind.Text),
    ];

    private static readonly IReadOnlyList<RecordColumn> RunColumns =
    [
        new("run", ColumnKind.Id),
        new("state", ColumnKind.Status),
        new("trigger", ColumnKind.Text),
        new("attempts", ColumnKind.Number),
        new("createdAt", ColumnKind.Date),
        new("startedAt", ColumnKind.Date),
        new("finishedAt", ColumnKind.Date),
        new("error", ColumnKind.Text),
    ];

    public static async Task<RecordList> ListAsync(Workspace workspace, CancellationToken ct)
    {
        using var doc = await RecordReader.GetAdminAsync(workspace, "api/authoring/v1/jobs", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var records = new List<Record>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var job in items.EnumerateArray())
            {
                if (job.ValueKind != JsonValueKind.Object || JsonValues.String(job, "name") is not { Length: > 0 } name)
                {
                    continue;
                }
                records.Add(JobRecord(job, name));
            }
        }
        var schedulerOn = RecordReader.Bool(root, "schedulerOn");
        var facts = new List<Fact>
        {
            new("Scheduler", RecordReader.Text(schedulerOn == true ? "on" : schedulerOn == false ? "off" : null,
                schedulerOn == true ? Tone.Good : Tone.Plain)),
            new("Restored", RecordReader.YesNo(RecordReader.Bool(root, "restored"), RecordReader.Bool(root, "restored") == true ? Tone.Attention : Tone.Plain)),
        };
        var about = new RecordDetail("jobs", "Jobs",
            RecordReader.Text(schedulerOn == true ? "scheduler on" : schedulerOn == false ? "scheduler off" : null,
                schedulerOn == true ? Tone.Good : Tone.Plain),
            facts, [], JsonValues.Pretty(root));
        return new RecordList(Columns, records, null, about);
    }

    private static Record JobRecord(JsonElement job, string name)
    {
        var lastRun = job.TryGetProperty("lastRun", out var last) && last.ValueKind == JsonValueKind.Object ? last : default;
        var hasLast = lastRun.ValueKind == JsonValueKind.Object;
        var lastState = hasLast ? JsonValues.String(lastRun, "state") : null;
        var lastTicks = hasLast ? RecordReader.FirstTicks(lastRun, "finishedAt", "startedAt", "createdAt") : 0;
        var destructive = JsonValues.Bool(job, "destructive");
        return new Record(name,
        [
            RecordReader.Text(name),
            RecordReader.Text(JsonValues.String(job, "schedule") ?? "by hand"),
            RecordReader.Time(job, "nextRunAt"),
            RecordReader.Time(lastTicks),
            RecordReader.Text(lastState ?? "never", StateTone(lastState)),
            RecordReader.Text(destructive ? "true" : "false", destructive ? Tone.Attention : Tone.Plain),
            RecordReader.Text(JsonValues.String(job, "description")),
        ]);
    }

    public static async Task<RecordDetail> RecordAsync(Workspace workspace, string id, CancellationToken ct)
    {
        if (id.StartsWith(RunPrefix, StringComparison.Ordinal))
        {
            return await RunDetailAsync(workspace, id[RunPrefix.Length..], ct).ConfigureAwait(false);
        }
        using var doc = await RecordReader.GetAdminAsync(workspace, $"api/authoring/v1/jobs/{Uri.EscapeDataString(id)}", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        if (!root.TryGetProperty("job", out var job) || job.ValueKind != JsonValueKind.Object)
        {
            throw new DevToolsException(Failure.NotFound, $"There is no job '{id}' on {workspace.Environment.Name}.");
        }
        var name = JsonValues.String(job, "name") ?? id;
        var lastRun = job.TryGetProperty("lastRun", out var last) && last.ValueKind == JsonValueKind.Object ? last : default;
        var hasLast = lastRun.ValueKind == JsonValueKind.Object;
        var lastState = hasLast ? JsonValues.String(lastRun, "state") : null;
        var destructive = JsonValues.Bool(job, "destructive");
        var facts = new List<Fact>
        {
            new("Name", RecordReader.Text(name)),
            new("Schedule", RecordReader.Text(JsonValues.String(job, "schedule") ?? "by hand")),
            new("Next run", RecordReader.Time(job, "nextRunAt")),
            new("Last run", RecordReader.Time(hasLast ? RecordReader.FirstTicks(lastRun, "finishedAt", "startedAt", "createdAt") : 0)),
            new("Last state", RecordReader.Text(lastState ?? "never", StateTone(lastState))),
            new("Attempts", RecordReader.Number(hasLast ? RecordReader.Int(lastRun, "attempts") : null)),
            new("Destructive", RecordReader.YesNo(destructive, destructive ? Tone.Attention : Tone.Plain)),
            new("Timeout (s)", RecordReader.Number(RecordReader.Int(job, "timeoutSeconds"))),
            new("Input required", RecordReader.YesNo(RecordReader.Bool(job, "inputRequired"))),
        };
        if (JsonValues.String(job, "description") is { Length: > 0 } description)
        {
            facts.Add(new Fact("Description", RecordReader.Text(description)));
        }
        var rows = new List<Record>();
        if (root.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            foreach (var run in runs.EnumerateArray())
            {
                if (run.ValueKind != JsonValueKind.Object || JsonValues.String(run, "id") is not { Length: > 0 } runId)
                {
                    continue;
                }
                var state = JsonValues.String(run, "state");
                var runKey = RunPrefix + runId;
                rows.Add(new Record(runKey,
                [
                    RecordReader.Text(runId, target: new RecordTarget("jobs", runKey)),
                    RecordReader.Text(state, StateTone(state)),
                    RecordReader.Text(JsonValues.String(run, "trigger")),
                    RecordReader.Number(RecordReader.Int(run, "attempts")),
                    RecordReader.Time(run, "createdAt"),
                    RecordReader.Time(run, "startedAt"),
                    RecordReader.Time(run, "finishedAt"),
                    RecordReader.Text(JsonValues.String(run, "error"), JsonValues.String(run, "error") is { Length: > 0 } ? Tone.Bad : Tone.Plain),
                ]));
            }
        }
        var section = new RecordsSection("runs", "Recent runs", RunColumns, rows)
        {
            Note = rows.Count == 0 ? "No runs yet." : null,
        };
        return new RecordDetail(id, name, RecordReader.Text(lastState ?? "never", StateTone(lastState)), facts, [section], JsonValues.Pretty(root));
    }

    private static async Task<RecordDetail> RunDetailAsync(Workspace workspace, string runId, CancellationToken ct)
    {
        if (!Guid.TryParse(runId, out _))
        {
            throw new DevToolsException(Failure.NotFound, $"There is no job run '{runId}' on {workspace.Environment.Name}.");
        }
        using var doc = await RecordReader.GetAdminAsync(workspace, $"api/authoring/v1/jobs/runs/{Uri.EscapeDataString(runId)}", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var id = JsonValues.String(root, "id") ?? runId;
        var job = JsonValues.String(root, "job") ?? "";
        var state = JsonValues.String(root, "state");
        var error = JsonValues.String(root, "error");
        var facts = new List<Fact>
        {
            new("Run", RecordReader.Text(id)),
            new("Job", RecordReader.Text(job)),
            new("State", RecordReader.Text(state, StateTone(state))),
            new("Trigger", RecordReader.Text(JsonValues.String(root, "trigger"))),
            new("Attempts", RecordReader.Number(RecordReader.Int(root, "attempts"))),
            new("Actor", RecordReader.Text(root.TryGetProperty("actor", out var actor) ? RecordReader.ActorName(actor) : null)),
            new("Created", RecordReader.Time(root, "createdAt")),
            new("Started", RecordReader.Time(root, "startedAt")),
            new("Finished", RecordReader.Time(root, "finishedAt")),
            new("Not before", RecordReader.Time(root, "notBefore")),
            new("Key", RecordReader.Text(JsonValues.String(root, "key"))),
            new("Concurrency key", RecordReader.Text(JsonValues.String(root, "concurrencyKey"))),
            new("Error", RecordReader.Text(error, error is { Length: > 0 } ? Tone.Bad : Tone.Plain)),
        };
        var log = new List<string>();
        if (!string.IsNullOrEmpty(error))
        {
            log.Add("Error: " + error);
        }
        if (root.TryGetProperty("result", out var result) && result.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            log.Add("Result:\n" + JsonValues.Pretty(result));
        }
        if (root.TryGetProperty("input", out var input) && input.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            log.Add("Input:\n" + JsonValues.Pretty(input));
        }
        var text = log.Count == 0 ? "No output." : string.Join("\n\n", log);
        var section = new TextSection("log", "Log", text);
        return new RecordDetail(id, job.Length > 0 ? job : id, RecordReader.Text(state, StateTone(state)), facts, [section], JsonValues.Pretty(root));
    }

    public static Tone StateTone(string? state) => state switch
    {
        "succeeded" => Tone.Good,
        "failed" => Tone.Bad,
        "queued" or "running" => Tone.Attention,
        "cancelled" => Tone.Quiet,
        _ => Tone.Plain,
    };
}
