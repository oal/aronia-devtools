using System.Globalization;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>The schema: one row per type, one detail per type's fields, and the pending plan in its About.</summary>
internal static class SchemaListing
{
    public static readonly Listing Info = new("schema", "Schema",
        "The content model's types and fields, the applied hash and what a schema apply would do.");

    public static readonly IReadOnlyList<RecordColumn> Columns =
    [
        new("type", ColumnKind.Text),
        new("label", ColumnKind.Text),
        new("kind", ColumnKind.Text),
        new("fields", ColumnKind.Number),
        new("description", ColumnKind.Text),
    ];

    private static readonly IReadOnlyList<RecordColumn> FieldColumns =
    [
        new("field", ColumnKind.Text),
        new("kind", ColumnKind.Text),
        new("required", ColumnKind.Boolean),
        new("localized", ColumnKind.Boolean),
        new("enum", ColumnKind.Text),
        new("description", ColumnKind.Text),
    ];

    private sealed record PlanRead(bool? UpToDate, string? PlanHash, bool? Approved, int? Revision, ChangesSection Section, bool Failed,
        JsonElement? Root = null);

    public static async Task<RecordList> ListAsync(Workspace workspace, CancellationToken ct)
    {
        // The catalog is read beside the schema and its plan, and a failed one leaves the plan without buttons.
        var catalogTask = workspace.OperationsAsync(ct);
        var schemaTask = RecordReader.GetAsync(workspace, "api/authoring/v1/schema", ct);
        var planTask = ReadPlanAsync(workspace, ct);
        await Task.WhenAll(schemaTask, planTask).ConfigureAwait(false);
        using var doc = await schemaTask.ConfigureAwait(false);
        var root = doc.RootElement;
        var plan = await planTask.ConfigureAwait(false);
        var records = new List<Record>();
        foreach (var type in Types(root))
        {
            if (JsonValues.String(type, "key") is not { Length: > 0 } key)
            {
                continue;
            }
            var fields = type.TryGetProperty("fields", out var fieldArray) && fieldArray.ValueKind == JsonValueKind.Array
                ? fieldArray.GetArrayLength()
                : 0;
            records.Add(new Record(key,
            [
                RecordReader.Text(key),
                RecordReader.Text(Label(type)),
                RecordReader.Text(JsonValues.String(type, "kind")),
                RecordReader.Count(fields),
                RecordReader.Text(JsonValues.String(type, "description")),
            ]));
        }
        var about = About(root, plan);
        if (plan.Root is { } planRoot)
        {
            var actions = await DetailActions.ForSchemaAsync(workspace.Session.BaseUrl, catalogTask, planRoot,
                workspace.EnvironmentKind, ct).ConfigureAwait(false);
            if (actions.Count > 0)
            {
                about = about with { Actions = actions };
            }
        }
        return new RecordList(Columns, records, null, about);
    }

    private static async Task<PlanRead> ReadPlanAsync(Workspace workspace, CancellationToken ct)
    {
        try
        {
            using var doc = await RecordReader.GetAsync(workspace, "api/authoring/v1/schema/plan", ct).ConfigureAwait(false);
            return ParsePlan(doc.RootElement.Clone());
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
            return new PlanRead(null, null, null, null,
                new ChangesSection("plan", "Pending plan", []) { Note = RecordReader.ProblemText(e), NoteTone = Tone.Bad }, true);
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            return new PlanRead(null, null, null, null,
                new ChangesSection("plan", "Pending plan", []) { Note = e.Message, NoteTone = Tone.Bad }, true);
        }
    }

    private static PlanRead ParsePlan(JsonElement root)
    {
        var upToDate = RecordReader.Bool(root, "upToDate");
        var planHash = JsonValues.String(root, "planHash");
        var approved = RecordReader.Bool(root, "approved");
        JsonElement plan = default;
        var hasPlan = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("plan", out plan) && plan.ValueKind == JsonValueKind.Object;
        var revision = RecordReader.Int(root, "revision") ?? RecordReader.Int(root, "appliedRevision")
            ?? (hasPlan ? RecordReader.Int(plan, "revision") : null);
        var changes = new List<Change>();
        if (hasPlan && plan.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var step in steps.EnumerateArray())
            {
                if (step.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var kind = JsonValues.String(step, "kind") ?? JsonValues.String(step, "action") ?? "";
                var type = JsonValues.String(step, "type");
                var what = StepTarget(step);
                var title = what is { Length: > 0 } ? what : kind;
                var destructive = JsonValues.Bool(step, "destructive");
                var breaking = RecordReader.Bool(step, "breaking") ?? (RecordReader.Bool(step, "consumerSafe") == false);
                var supported = RecordReader.Bool(step, "supported");
                var notes = new List<Value>();
                if (JsonValues.String(step, "description") is { Length: > 0 } description)
                {
                    notes.Add(RecordReader.Text(description, Tone.Plain));
                }
                if (RecordReader.Int(step, "affectedCount") is { } affected)
                {
                    notes.Add(RecordReader.Text($"{affected.ToString("N0", CultureInfo.InvariantCulture)} {(affected == 1 ? "entry" : "entries")} affected", Tone.Plain));
                }
                if (destructive)
                {
                    notes.Add(RecordReader.Text("Destructive: it removes stored data or widens who can read it.", Tone.Bad));
                }
                if (breaking)
                {
                    notes.Add(RecordReader.Text("Breaking for consumers: front ends built against the previous manifest may stop working.", Tone.Attention));
                }
                if (supported == false && !string.Equals(kind, "unsupported", StringComparison.OrdinalIgnoreCase))
                {
                    notes.Add(RecordReader.Text("Unsupported: it can't be applied automatically.", Tone.Bad));
                }
                var actionTone = destructive || supported == false || string.Equals(kind, "unsupported", StringComparison.OrdinalIgnoreCase)
                    ? Tone.Bad
                    : breaking ? Tone.Attention : Tone.Plain;
                Target? target = type is { Length: > 0 } ? new RecordTarget("schema", type) : null;
                changes.Add(new Change(title, RecordReader.Text(kind, actionTone), target, []) { Notes = notes });
            }
        }
        var section = new ChangesSection("plan", "Pending plan", changes)
        {
            Total = changes.Count,
            Note = changes.Count == 0 ? (upToDate == true ? "Up to date: nothing to apply." : "No pending steps.") : null,
        };
        return new PlanRead(upToDate, planHash, approved, revision, section, false, root);
    }

    private static string? StepTarget(JsonElement step)
    {
        var parts = new List<string>();
        if (JsonValues.String(step, "site") is { Length: > 0 } site)
        {
            parts.Add(site);
        }
        if (JsonValues.String(step, "type") is { Length: > 0 } type)
        {
            parts.Add(type);
        }
        if (JsonValues.String(step, "field") is { Length: > 0 } field)
        {
            parts.Add(field);
        }
        if (JsonValues.String(step, "object") is { Length: > 0 } obj)
        {
            parts.Add(obj);
        }
        if (JsonValues.String(step, "group") is { Length: > 0 } group)
        {
            parts.Add(group);
        }
        return parts.Count == 0 ? null : string.Join(".", parts);
    }

    private static RecordDetail About(JsonElement root, PlanRead plan)
    {
        var hash = JsonValues.String(root, "hash");
        var appliedHash = JsonValues.String(root, "appliedHash");
        var applied = RecordReader.Bool(root, "applied");
        bool? agree = applied == true || (hash is not null && appliedHash == hash) ? true
            : applied == false || (hash is not null && appliedHash is not null) ? false
            : null;
        var state = plan.UpToDate == true ? "up to date"
            : plan.UpToDate == false ? "plan pending"
            : applied == true ? "applied"
            : applied == false ? "not applied"
            : null;
        var tone = state is "up to date" or "applied" ? Tone.Good : state is null ? Tone.Plain : Tone.Attention;
        var facts = new List<Fact>();
        RecordReader.AddFact(facts, "Hash", RecordReader.Text(hash));
        RecordReader.AddFact(facts, "Applied hash", RecordReader.Text(appliedHash));
        RecordReader.AddFact(facts, "Applied revision", RecordReader.Number(plan.Revision
            ?? RecordReader.Int(root, "revision") ?? RecordReader.Int(root, "appliedRevision")));
        RecordReader.AddFact(facts, "Applied", RecordReader.YesNo(applied, applied == true ? Tone.Good : Tone.Attention));
        RecordReader.AddFact(facts, "Matches code", RecordReader.YesNo(agree, agree == true ? Tone.Good : agree == false ? Tone.Attention : Tone.Plain));
        RecordReader.AddFact(facts, "Up to date", RecordReader.YesNo(plan.UpToDate, plan.UpToDate == true ? Tone.Good : plan.UpToDate == false ? Tone.Attention : Tone.Plain));
        RecordReader.AddFact(facts, "Plan hash", RecordReader.Text(plan.PlanHash));
        RecordReader.AddFact(facts, "Plan approved", RecordReader.YesNo(plan.Approved, plan.Approved == true ? Tone.Good : Tone.Plain));
        RecordReader.AddFact(facts, "Pending steps", plan.Failed ? null : RecordReader.Count(plan.Section.Changes.Count));
        var retired = Retired(root);
        if (retired.Count > 0)
        {
            facts.Add(new Fact("Retired", RecordReader.Text(string.Join(", ", retired), Tone.Attention)));
        }
        return new RecordDetail("schema", "Schema", RecordReader.Text(state, tone), facts, [plan.Section], JsonValues.Pretty(root));
    }

    public static async Task<RecordDetail> RecordAsync(Workspace workspace, string id, CancellationToken ct)
    {
        using var doc = await RecordReader.GetAsync(workspace, "api/authoring/v1/schema", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        JsonElement found = default;
        var exists = false;
        foreach (var type in Types(root))
        {
            if (string.Equals(JsonValues.String(type, "key"), id, StringComparison.Ordinal))
            {
                found = type;
                exists = true;
                break;
            }
        }
        if (!exists)
        {
            var keys = new List<string>();
            foreach (var type in Types(root))
            {
                if (JsonValues.String(type, "key") is { Length: > 0 } key)
                {
                    keys.Add(key);
                }
            }
            throw new DevToolsException(Failure.NotFound,
                $"There is no content type '{id}' on {workspace.Environment.Name}.",
                keys.Count == 0 ? null : $"The types are: {string.Join(", ", keys)}.");
        }
        var rows = new List<Record>();
        if (found.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
        {
            foreach (var field in fields.EnumerateArray())
            {
                if (field.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var required = RecordReader.Bool(field, "required");
                var localized = RecordReader.Bool(field, "localized");
                rows.Add(new Record(null,
                [
                    RecordReader.Text(JsonValues.String(field, "key")),
                    RecordReader.Text(JsonValues.String(field, "kind")),
                    RecordReader.Text(required is null ? null : required.Value ? "true" : "false"),
                    RecordReader.Text(localized is null ? null : localized.Value ? "true" : "false"),
                    RecordReader.Text(JsonValues.String(field, "enum")),
                    RecordReader.Text(JsonValues.String(field, "description")),
                ]));
            }
        }
        var fieldCount = rows.Count;
        var facts = new List<Fact>();
        RecordReader.AddFact(facts, "Key", RecordReader.Text(JsonValues.String(found, "key") ?? id));
        RecordReader.AddFact(facts, "Label", RecordReader.Text(Label(found)));
        RecordReader.AddFact(facts, "Kind", RecordReader.Text(JsonValues.String(found, "kind")));
        RecordReader.AddFact(facts, "Title field", RecordReader.Text(JsonValues.String(found, "titleField")));
        RecordReader.AddFact(facts, "Fields", RecordReader.Count(fieldCount));
        RecordReader.AddFact(facts, "Description", RecordReader.Text(JsonValues.String(found, "description")));
        if (RecordReader.Bool(found, "localized") is { } localizedType)
        {
            RecordReader.AddFact(facts, "Localized", RecordReader.YesNo(localizedType));
        }
        if (RecordReader.Bool(found, "retired") is { } retired)
        {
            RecordReader.AddFact(facts, "Retired", RecordReader.YesNo(retired, retired ? Tone.Attention : Tone.Plain));
        }
        var section = new RecordsSection("fields", "Fields", FieldColumns, rows)
        {
            Note = rows.Count == 0 ? "No fields." : null,
        };
        return new RecordDetail(id, Label(found), RecordReader.Text(JsonValues.String(found, "kind")), facts, [section], JsonValues.Pretty(found));
    }

    private static List<string> Retired(JsonElement root)
    {
        var list = new List<string>();
        foreach (var type in Types(root))
        {
            var typeKey = JsonValues.String(type, "key");
            if (JsonValues.Bool(type, "retired"))
            {
                list.Add(typeKey ?? "");
            }
            if (!type.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var field in fields.EnumerateArray())
            {
                if (field.ValueKind == JsonValueKind.Object && JsonValues.Bool(field, "retired"))
                {
                    list.Add($"{typeKey ?? ""}.{JsonValues.String(field, "key") ?? ""}");
                }
            }
        }
        return list;
    }

    private static IEnumerable<JsonElement> Types(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("manifest", out var manifest) && manifest.ValueKind == JsonValueKind.Object
            && manifest.TryGetProperty("types", out var types) && types.ValueKind == JsonValueKind.Array)
        {
            foreach (var type in types.EnumerateArray())
            {
                if (type.ValueKind == JsonValueKind.Object)
                {
                    yield return type;
                }
            }
        }
    }

    private static string Label(JsonElement type) =>
        JsonValues.String(type, "label") ?? JsonValues.String(type, "name") ?? JsonValues.String(type, "key") ?? "";
}
