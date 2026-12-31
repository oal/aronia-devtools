using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.Cli.Host;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// What a person can do with an entry or a record they are looking at: buttons that open an operation's form filled
/// in, or a page of the host in the browser. Every rule of which button appears when is here.
/// </summary>
internal static class DetailActions
{
    private const string Deleted = "deleted";
    private const string JobsRun = "jobs.run";
    private static readonly JsonDocumentOptions DetailJson = new() { MaxDepth = 1000 };

    public static async Task<IReadOnlyList<DetailAction>> ForEntryAsync(Task<IReadOnlyList<Operation>> catalogTask,
        EntryDetail detail, JsonElement root, Guid? changeset, CancellationToken ct)
    {
        if (await ReadCatalogAsync(catalogTask, ct).ConfigureAwait(false) is not { } catalog)
        {
            return [];
        }
        var id = detail.Id.ToString();
        var actions = new List<DetailAction>();

        // What is offered on an entry read through a changeset goes to that changeset, or isn't offered.
        void Add(string label, string operation, Action<Utf8JsonWriter>? write = null)
        {
            if (changeset is not null && (catalog.Allows(operation) is not { } allowed || !ChangesetReading.HasInput(allowed, "changeset")))
            {
                return;
            }
            Offer(catalog, actions, label, operation, w =>
            {
                w.WriteString("entry", id);
                write?.Invoke(w);
                if (changeset is { } layer)
                {
                    w.WriteString("changeset", layer);
                }
            });
        }

        if (string.Equals(detail.Status, Deleted, StringComparison.Ordinal))
        {
            Add("Restore", "entries.restore");
            return actions;
        }
        // The shared draft's revision isn't one of the changeset's, and the changeset has nothing of the entry yet.
        if (!detail.FromSharedDraft)
        {
            var revision = Revision(root);
            Add("Update", "entries.update", w =>
            {
                if (detail.Locale is not null)
                {
                    w.WriteString("locale", detail.Locale);
                }
                if (revision is { } value)
                {
                    w.WriteNumber("baseRevision", value);
                }
            });
        }
        if (!string.Equals(detail.Status, "published", StringComparison.Ordinal))
        {
            Add("Publish", "entries.publish");
        }
        if (detail.Status is "published" or "changed")
        {
            Add("Unpublish", "entries.unpublish");
        }
        if (!detail.FromSharedDraft)
        {
            Add("Duplicate", "entries.duplicate");
        }
        Add("Delete", "entries.delete");
        return actions;
    }

    public static async Task<IReadOnlyList<DetailAction>> ForRecordAsync(OperationCatalog catalog, Uri baseUrl,
        Task<IReadOnlyList<Operation>> catalogTask, string listing, string id, RecordDetail detail, bool quiet, CancellationToken ct)
    {
        if (await ReadCatalogAsync(catalogTask, ct).ConfigureAwait(false) is not { } index)
        {
            return [];
        }
        using var document = JsonDocument.Parse(detail.Json, DetailJson);
        var root = document.RootElement;
        return listing switch
        {
            "changesets" => ChangesetActions(baseUrl, index, root, detail.Id),
            "jobs" => await JobActionsAsync(catalog, index, root, detail.Id, ct).ConfigureAwait(false),
            "webhooks" => WebhookActions(index, root, detail.Id),
            "handlers" => HandlerActions(index, root, detail.Id),
            "sync" => SyncActions(index, root, detail.Id, quiet),
            _ => [],
        };
    }

    /// <summary>What can be done on the Sync list's About: adopt a restored database, pull, fetch files and push. Pull names no source, which the person chooses.</summary>
    public static async Task<IReadOnlyList<DetailAction>> ForSyncAboutAsync(Task<IReadOnlyList<Operation>> catalogTask,
        JsonElement statusRoot, CancellationToken ct)
    {
        if (await ReadCatalogAsync(catalogTask, ct).ConfigureAwait(false) is not { } catalog)
        {
            return [];
        }
        var (restored, outboundOn) = SyncListing.RestoredOf(statusRoot);
        var quiet = restored == true && outboundOn != true;
        var actions = new List<DetailAction>();
        if (restored == true)
        {
            Offer(catalog, actions, "Adopt database", Adopt.Name, _ => { });
        }
        Offer(catalog, actions, "Pull", SyncPull.Name, _ => { }, quiet);
        Offer(catalog, actions, "Fetch files", FetchFiles.Name, _ => { }, quiet);
        actions.AddRange(PushAction.For(restored == true, catalog.Allows(SyncPush.Name) is not null));
        return actions;
    }

    private static IReadOnlyList<DetailAction> SyncActions(CatalogIndex catalog, JsonElement root, string fallbackId, bool quiet)
    {
        var name = JsonValues.String(root, "name") ?? fallbackId;
        var direction = JsonValues.String(root, "direction");
        var actions = new List<DetailAction>();
        // Both name a source in Aronia:Sync:Sources, which only a pull has.
        if (direction == "pull")
        {
            Offer(catalog, actions, "Pull from here", SyncPull.Name, w => w.WriteString("source", name), quiet);
            Offer(catalog, actions, "Fetch files from here", FetchFiles.Name, w => w.WriteString("source", name), quiet);
        }
        return actions;
    }

    public static async Task<IReadOnlyList<DetailAction>> ForSchemaAsync(Uri baseUrl, Task<IReadOnlyList<Operation>> catalogTask,
        JsonElement planRoot, string environmentKind, CancellationToken ct)
    {
        if (await ReadCatalogAsync(catalogTask, ct).ConfigureAwait(false) is not { } catalog
            || catalog.Allows("schema.apply") is null
            || planRoot.ValueKind != JsonValueKind.Object)
        {
            return [];
        }
        if (planRoot.TryGetProperty("upToDate", out var upToDate) && upToDate.ValueKind == JsonValueKind.True)
        {
            return [];
        }
        if (!planRoot.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Object
            || !plan.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array
            || steps.GetArrayLength() == 0)
        {
            return [];
        }
        var planHash = JsonValues.String(planRoot, "planHash");
        var approved = RecordReader.Bool(planRoot, "approved") ?? false;
        var needsApproval = Destructive(plan, steps)
            && !approved
            && !string.Equals(environmentKind, "development", StringComparison.OrdinalIgnoreCase);
        if (needsApproval)
        {
            var page = PageOf(baseUrl, JsonValues.String(planRoot, "approvalPath"));
            return page is null ? [] : [new PageAction("Approve plan", page)];
        }
        if (string.IsNullOrEmpty(planHash))
        {
            return [];
        }
        return [Operation("Apply plan", "schema.apply", w => w.WriteString("plan", planHash))];
    }

    private static IReadOnlyList<DetailAction> ChangesetActions(Uri baseUrl, CatalogIndex catalog, JsonElement root, string fallbackId)
    {
        var state = JsonValues.String(root, "state") ?? "";
        var id = JsonValues.String(root, "id") ?? fallbackId;
        var version = RecordReader.Long(root, "version");
        var actions = new List<DetailAction>();

        void Add(string label, string operation, bool withVersion)
        {
            Offer(catalog, actions, label, operation, w =>
            {
                w.WriteString("changeset", id);
                if (withVersion && version is { } value)
                {
                    w.WriteNumber("version", value);
                }
            });
        }

        var writable = state is "open" or "in_review" or "approved";
        if (writable)
        {
            Add("Publish", "changesets.publish", true);
            Add("Schedule", "changesets.schedule", true);
            if (state == "open")
            {
                Add("Request review", "changesets.requestReview", true);
            }
            if (state == "in_review" && PageOf(baseUrl, ReviewPath(root)) is { } page)
            {
                actions.Add(new PageAction("Approve in admin", page));
            }
            Add("Validate", "changesets.validate", false);
            Add("Abandon", "changesets.abandon", true);
        }
        else if (state is "scheduled" or "failed")
        {
            Add("Unschedule", "changesets.unschedule", true);
            Add("Validate", "changesets.validate", false);
            if (state == "failed")
            {
                Add("Abandon", "changesets.abandon", true);
            }
        }
        return actions;
    }

    private static async Task<IReadOnlyList<DetailAction>> JobActionsAsync(OperationCatalog catalog, CatalogIndex index,
        JsonElement root, string fallbackName, CancellationToken ct)
    {
        if (index.Allows(JobsRun) is null
            || !root.TryGetProperty("job", out var job) || job.ValueKind != JsonValueKind.Object)
        {
            return [];
        }
        var name = JsonValues.String(job, "name");
        if (string.IsNullOrEmpty(name))
        {
            name = fallbackName;
        }
        if (string.IsNullOrEmpty(name))
        {
            return [];
        }
        var json = WriteObject(w => w.WriteString("job", name));
        var call = new OperationCall(JobsRun, json);
        Operation operation;
        try
        {
            operation = await catalog.ForAsync(call, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return [];
        }
        return operation.Blocked is null ? [new OperationAction("Run now", call)] : [];
    }

    private static IReadOnlyList<DetailAction> WebhookActions(CatalogIndex catalog, JsonElement root, string fallbackId)
    {
        var id = JsonValues.String(root, "id") ?? fallbackId;
        var actions = new List<DetailAction>();
        Offer(catalog, actions, "Send test", "webhooks.test", w => w.WriteString("webhook", id));
        Offer(catalog, actions, "Update", "webhooks.update", w => w.WriteString("webhook", id));
        Offer(catalog, actions, "Delete", "webhooks.delete", w => w.WriteString("webhook", id));
        return actions;
    }

    private static IReadOnlyList<DetailAction> HandlerActions(CatalogIndex catalog, JsonElement root, string fallbackId)
    {
        var name = JsonValues.String(root, "name") ?? fallbackId;
        var declared = RecordReader.Bool(root, "declared") ?? true;
        var parked = RecordReader.Long(root, "parked") ?? 0;
        var waiting = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("waitingOn", out var waitingOn) && waitingOn.ValueKind == JsonValueKind.Object;
        var actions = new List<DetailAction>();
        if (declared && parked > 0)
        {
            Offer(catalog, actions, "Replay", "handlers.replay", w => w.WriteString("handler", name));
        }
        if (waiting)
        {
            Offer(catalog, actions, "Skip event", "handlers.skip", w => w.WriteString("handler", name));
        }
        if (!declared)
        {
            Offer(catalog, actions, "Forget", "handlers.forget", w => w.WriteString("handler", name));
        }
        return actions;
    }

    private static async Task<CatalogIndex?> ReadCatalogAsync(Task<IReadOnlyList<Operation>> catalogTask, CancellationToken ct)
    {
        try
        {
            var operations = await catalogTask.ConfigureAwait(false);
            var byName = new Dictionary<string, Operation>(operations.Count, StringComparer.Ordinal);
            foreach (var operation in operations)
            {
                byName[operation.Name] = operation;
            }
            return new CatalogIndex(byName);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A host without a catalog still shows its entries and records, just without buttons.
            return null;
        }
    }

    private static long? Revision(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("sys", out var sys) || sys.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        return RecordReader.Long(sys, "revision");
    }

    private static bool Destructive(JsonElement plan, JsonElement steps)
    {
        if (JsonValues.Bool(plan, "hasDestructive"))
        {
            return true;
        }
        foreach (var step in steps.EnumerateArray())
        {
            if (JsonValues.Bool(step, "destructive"))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ReviewPath(JsonElement root) =>
        root.TryGetProperty("review", out var review) && review.ValueKind == JsonValueKind.Object
            ? JsonValues.String(review, "approvalPath")
            : null;

    /// <summary>
    /// A page on the host itself, from the path the host named: only http or https, on the host's own origin and
    /// below its base path, as the CLI makes the admin's address.
    /// </summary>
    private static Uri? PageOf(Uri baseUrl, string? path)
    {
        if (string.IsNullOrEmpty(path) || !HostAddresses.IsWeb(baseUrl))
        {
            return null;
        }
        var absolute = HostAddresses.Page(baseUrl, path);
        if (absolute is null || !Uri.TryCreate(absolute, UriKind.Absolute, out var page))
        {
            return null;
        }
        return HostAddresses.IsWeb(page) && CatalogPaths.IsOnHost(baseUrl, page) ? page : null;
    }

    private static void Offer(CatalogIndex catalog, List<DetailAction> actions, string label, string operation,
        Action<Utf8JsonWriter> write, bool quiet = false)
    {
        if (catalog.Allows(operation) is not null)
        {
            actions.Add(Operation(label, operation, write) with { Off = RestoredMode.Off(operation, quiet) });
        }
    }

    private static OperationAction Operation(string label, string operation, Action<Utf8JsonWriter> write) =>
        new(label, new OperationCall(operation, WriteObject(write)));

    private static string WriteObject(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private sealed class CatalogIndex(IReadOnlyDictionary<string, Operation> operations)
    {
        /// <summary>The operation when the host describes it and says this person may run it; null otherwise.</summary>
        public Operation? Allows(string name) =>
            operations.TryGetValue(name, out var operation) && operation.Blocked is null ? operation : null;
    }
}
