using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Webhooks with their deliveries. Secrets are never read into a value or shown in the JSON.</summary>
internal static class WebhookListing
{
    public static readonly Listing Info = new("webhooks", "Webhooks",
        "Webhooks, their state and filters, and the recent deliveries of each.");

    public static readonly IReadOnlyList<RecordColumn> Columns =
    [
        new("name", ColumnKind.Text),
        new("kind", ColumnKind.Text),
        new("source", ColumnKind.Text),
        new("url", ColumnKind.Text),
        new("state", ColumnKind.Status),
        new("failures", ColumnKind.Number),
        new("events", ColumnKind.Text),
        new("sites", ColumnKind.Text),
        new("types", ColumnKind.Text),
        new("locales", ColumnKind.Text),
        new("disabledReason", ColumnKind.Text),
        new("updatedAt", ColumnKind.Date),
        new("id", ColumnKind.Id),
    ];

    private static readonly IReadOnlyList<RecordColumn> DeliveryColumns =
    [
        new("id", ColumnKind.Id),
        new("type", ColumnKind.Text),
        new("state", ColumnKind.Status),
        new("attempts", ColumnKind.Number),
        new("lastStatus", ColumnKind.Number),
        new("lastResponse", ColumnKind.Text),
        new("lastError", ColumnKind.Text),
        new("createdAt", ColumnKind.Date),
        new("nextAttemptAt", ColumnKind.Date),
        new("deliveredAt", ColumnKind.Date),
        new("messageId", ColumnKind.Text),
        new("eventId", ColumnKind.Id),
    ];

    public static async Task<RecordList> ListAsync(Workspace workspace, CancellationToken ct)
    {
        using var doc = await RecordReader.GetAdminAsync(workspace, "api/authoring/v1/webhooks", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var records = new List<Record>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var hook in items.EnumerateArray())
            {
                if (hook.ValueKind != JsonValueKind.Object || JsonValues.String(hook, "id") is not { Length: > 0 } id)
                {
                    continue;
                }
                var enabled = JsonValues.Bool(hook, "enabled");
                var failures = RecordReader.Int(hook, "failures");
                records.Add(new Record(id,
                [
                    RecordReader.Text(JsonValues.String(hook, "name")),
                    RecordReader.Text(JsonValues.String(hook, "kind")),
                    RecordReader.Text(JsonValues.String(hook, "source")),
                    RecordReader.Text(JsonValues.String(hook, "url")),
                    RecordReader.Text(enabled ? "enabled" : "disabled", enabled ? Tone.Good : Tone.Attention),
                    RecordReader.Count(failures, (failures ?? 0) > 0 ? Tone.Attention : Tone.Plain),
                    RecordReader.Text(RecordReader.FilterText(hook, "events")),
                    RecordReader.Text(RecordReader.FilterAllText(hook, "sites", workspace.SiteName)),
                    RecordReader.Text(RecordReader.FilterAllText(hook, "types")),
                    RecordReader.Text(RecordReader.FilterAllText(hook, "locales")),
                    RecordReader.Text(JsonValues.String(hook, "disabledReason")),
                    RecordReader.Time(hook, "updatedAt"),
                    RecordReader.Text(id),
                ]));
            }
        }
        return new RecordList(Columns, records, null);
    }

    public static async Task<RecordDetail> RecordAsync(Workspace workspace, string id, CancellationToken ct)
    {
        var basePath = $"api/authoring/v1/webhooks/{Uri.EscapeDataString(id)}";
        var mainTask = RecordReader.GetAdminAsync(workspace, basePath, ct);
        var deliveriesTask = RecordReader.SectionAsync(async () =>
        {
            using var doc = await RecordReader.GetAdminAsync(workspace, $"{basePath}/deliveries?limit=100", ct).ConfigureAwait(false);
            return DeliveriesSection(doc.RootElement);
        }, note => new RecordsSection("deliveries", "Deliveries", DeliveryColumns, []) { Note = note, NoteTone = Tone.Bad });
        await Task.WhenAll(mainTask, deliveriesTask).ConfigureAwait(false);
        using var doc = await mainTask.ConfigureAwait(false);
        var root = doc.RootElement;
        var deliveries = await deliveriesTask.ConfigureAwait(false);
        var name = JsonValues.String(root, "name");
        var enabled = JsonValues.Bool(root, "enabled");
        var failures = RecordReader.Int(root, "failures");
        var facts = new List<Fact>();
        RecordReader.AddFact(facts, "Id", RecordReader.Text(JsonValues.String(root, "id") ?? id));
        RecordReader.AddFact(facts, "Kind", RecordReader.Text(JsonValues.String(root, "kind")));
        RecordReader.AddFact(facts, "Source", RecordReader.Text(JsonValues.String(root, "source")));
        RecordReader.AddFact(facts, "URL", RecordReader.Text(JsonValues.String(root, "url")));
        RecordReader.AddFact(facts, "Failures", RecordReader.Count(failures, (failures ?? 0) > 0 ? Tone.Attention : Tone.Plain));
        RecordReader.AddFact(facts, "Disabled reason", RecordReader.Text(JsonValues.String(root, "disabledReason"), JsonValues.String(root, "disabledReason") is { Length: > 0 } ? Tone.Bad : Tone.Plain));
        RecordReader.AddFact(facts, "Events", RecordReader.Text(RecordReader.FilterText(root, "events")));
        RecordReader.AddFact(facts, "Sites", RecordReader.Text(RecordReader.FilterAllText(root, "sites", workspace.SiteName)));
        RecordReader.AddFact(facts, "Types", RecordReader.Text(RecordReader.FilterAllText(root, "types")));
        RecordReader.AddFact(facts, "Locales", RecordReader.Text(RecordReader.FilterAllText(root, "locales")));
        RecordReader.AddFact(facts, "Headers", RecordReader.Text(HeaderNames(root)));
        RecordReader.AddFact(facts, "Include", RecordReader.Text(JsonValues.String(root, "include")));
        RecordReader.AddFact(facts, "Select", RecordReader.Text(JsonValues.String(root, "select")));
        RecordReader.AddFact(facts, "Visibility", RecordReader.Text(JsonValues.String(root, "visibility")));
        RecordReader.AddFact(facts, "Reader", RecordReader.Text(ReaderName(root)));
        RecordReader.AddFact(facts, "Document warning", RecordReader.Text(JsonValues.String(root, "documentWarning"), JsonValues.String(root, "documentWarning") is { Length: > 0 } ? Tone.Attention : Tone.Plain));
        RecordReader.AddFact(facts, "Failing since", RecordReader.Time(root, "failingSince"));
        RecordReader.AddFact(facts, "Created", RecordReader.Time(root, "createdAt"));
        RecordReader.AddFact(facts, "Updated", RecordReader.Time(root, "updatedAt"));
        return new RecordDetail(
            id,
            name ?? id,
            RecordReader.Text(enabled ? "enabled" : "disabled", enabled ? Tone.Good : Tone.Attention),
            facts,
            [deliveries],
            SafeJson(root));
    }

    /// <summary>Header names only: the host sends names, and a header value is never shown.</summary>
    private static string? HeaderNames(JsonElement root)
    {
        if (!root.TryGetProperty("headers", out var headers))
        {
            return null;
        }
        var names = new List<string>();
        if (headers.ValueKind == JsonValueKind.Array)
        {
            foreach (var header in headers.EnumerateArray())
            {
                if (header.ValueKind == JsonValueKind.String && header.GetString() is { Length: > 0 } name)
                {
                    names.Add(name);
                }
            }
        }
        else if (headers.ValueKind == JsonValueKind.Object)
        {
            foreach (var header in headers.EnumerateObject())
            {
                names.Add(header.Name);
            }
        }
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    private static string? ReaderName(JsonElement root)
    {
        if (!root.TryGetProperty("reader", out var reader) || reader.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        return RecordReader.ActorName(reader) ?? JsonValues.String(reader, "kind");
    }

    private static RecordsSection DeliveriesSection(JsonElement root)
    {
        var rows = new List<Record>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var delivery in items.EnumerateArray())
            {
                if (delivery.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var state = JsonValues.String(delivery, "state");
                var lastError = JsonValues.String(delivery, "lastError");
                rows.Add(new Record(null,
                [
                    RecordReader.Text(JsonValues.String(delivery, "id")),
                    RecordReader.Text(JsonValues.String(delivery, "type")),
                    RecordReader.Text(state, DeliveryTone(state)),
                    RecordReader.Count(RecordReader.Int(delivery, "attempts")),
                    RecordReader.Number(RecordReader.Int(delivery, "lastStatus")),
                    RecordReader.Text(JsonValues.String(delivery, "lastResponse")),
                    RecordReader.Text(lastError, lastError is { Length: > 0 } ? Tone.Bad : Tone.Plain),
                    RecordReader.Time(delivery, "createdAt"),
                    RecordReader.Time(delivery, "nextAttemptAt"),
                    RecordReader.Time(delivery, "deliveredAt"),
                    RecordReader.Text(JsonValues.String(delivery, "messageId")),
                    RecordReader.Text(JsonValues.String(delivery, "eventId")),
                ]));
            }
        }
        return new RecordsSection("deliveries", "Deliveries", DeliveryColumns, rows)
        {
            Note = rows.Count == 0 ? "No deliveries." : null,
        };
    }

    public static Tone DeliveryTone(string? state) => state switch
    {
        "succeeded" => Tone.Good,
        "dead" => Tone.Bad,
        "pending" or "sending" => Tone.Attention,
        _ => Tone.Plain,
    };

    /// <summary>The webhook answer indented, without any secret or header value.</summary>
    public static string SafeJson(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            Copy(value, writer);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Copy(JsonElement value, Utf8JsonWriter writer)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    if (IsSecret(property.Name))
                    {
                        continue;
                    }
                    if (property.Name.Equals("headers", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Object)
                    {
                        writer.WritePropertyName(property.Name);
                        writer.WriteStartArray();
                        foreach (var header in property.Value.EnumerateObject())
                        {
                            writer.WriteStringValue(header.Name);
                        }
                        writer.WriteEndArray();
                        continue;
                    }
                    writer.WritePropertyName(property.Name);
                    Copy(property.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    Copy(item, writer);
                }
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private static bool IsSecret(string name) =>
        name.Equals("secret", StringComparison.OrdinalIgnoreCase)
        || name.Equals("signingSecret", StringComparison.OrdinalIgnoreCase);
}
