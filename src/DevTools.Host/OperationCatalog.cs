using System.Text.Json;
using Aronia.Cli.Host;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>An operation with what it takes to call it. <see cref="Path"/> is below the Authoring API's base and has the input's <c>{name}</c> placeholders.</summary>
internal sealed record HostOperation(Operation Operation, string Method, string Path);

/// <summary>The operations a host describes (<c>GET operations</c>), and which of them this person may run (<c>GET access</c>).</summary>
internal sealed class OperationCatalog(HostSession session)
{
    private const string OperationsPath = "api/authoring/v1/operations";
    private const string AccessPath = "api/authoring/v1/access";
    private const string NoRoute = "This operation has no HTTP route.";
    private const string UnknownEffect = "This operation has an effect this version doesn't know.";
    private const string NoDryRun = "This operation writes, but it has no dry run.";
    private const string FilesLater = "This operation needs files, which come later.";
    private const string BadPath = "This operation's path isn't a relative path below the Authoring API.";
    private const string NotAllowed = "You are not allowed to run this operation.";
    private const string NeedAdmin = "Sign in again with admin rights to run this operation.";

    private readonly HostSession _session = session;
    private readonly object _gate = new();
    private IReadOnlyList<DescribedOperation>? _described;
    private Task<IReadOnlyList<DescribedOperation>>? _describedTask;
    private AccessInfo? _access;
    private Task<AccessInfo>? _accessTask;
    private Snapshot? _snapshot;

    private sealed record DescribedOperation(
        string Name,
        string Summary,
        Effect Effect,
        string Scope,
        bool DryRun,
        bool Destructive,
        string Method,
        string Path,
        IReadOnlyList<Input> Inputs,
        Layer Layer,
        IReadOnlyList<OperationExample> Examples);

    private sealed record AccessInfo(IReadOnlySet<string> Operations, IReadOnlySet<string> Scopes);

    private sealed record Snapshot(IReadOnlyList<Operation> Operations, IReadOnlyDictionary<string, HostOperation> ByName);

    public async Task<IReadOnlyList<Operation>> ListAsync(CancellationToken ct) =>
        (await SnapshotAsync(ct).ConfigureAwait(false)).Operations;

    /// <summary>Throws <see cref="Failure.NotFound"/> when the host has no such operation.</summary>
    public async Task<HostOperation> GetAsync(string name, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(ct).ConfigureAwait(false);
        return snapshot.ByName.TryGetValue(name, out var operation)
            ? operation
            : throw new DevToolsException(Failure.NotFound, $"There is no operation '{name}'.");
    }

    public async Task<Operation> ForAsync(OperationCall call, CancellationToken ct)
    {
        var host = await GetAsync(call.Operation, ct).ConfigureAwait(false);
        var operation = host.Operation;
        if (!string.Equals(operation.Name, "jobs.run", StringComparison.Ordinal))
        {
            return operation;
        }
        string? jobName = null;
        try
        {
            using var callDocument = JsonDocument.Parse(call.Json);
            jobName = callDocument.RootElement.ValueKind == JsonValueKind.Object
                ? JsonValues.String(callDocument.RootElement, "job")
                : null;
        }
        catch (JsonException)
        {
            // A call whose JSON isn't readable yet has no job to ask about.
        }
        if (string.IsNullOrEmpty(jobName))
        {
            return operation;
        }
        using var jobDocument = await _session.GetJsonAsync($"api/authoring/v1/jobs/{Uri.EscapeDataString(jobName)}", ct).ConfigureAwait(false);
        var root = jobDocument.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("job", out var job) || job.ValueKind != JsonValueKind.Object
            || !job.TryGetProperty("inputSchema", out var schema) || schema.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return operation;
        }
        var made = ParseInput("input", schema, schema, JsonValues.Bool(job, "inputRequired"), new HashSet<string>(StringComparer.Ordinal));
        var inputs = new List<Input>(operation.Inputs.Count + 1);
        var replaced = false;
        foreach (var input in operation.Inputs)
        {
            if (string.Equals(input.Key, "input", StringComparison.Ordinal))
            {
                inputs.Add(made with { Description = made.Description ?? input.Description });
                replaced = true;
            }
            else
            {
                inputs.Add(input);
            }
        }
        if (!replaced)
        {
            inputs.Add(made);
        }
        return operation with { Inputs = inputs };
    }

    private async Task<Snapshot> SnapshotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_snapshot is not null)
            {
                return _snapshot;
            }
        }
        var operationsTask = SharedOperationsAsync();
        var accessTask = SharedAccessAsync();
        var all = Task.WhenAll(operationsTask, accessTask);
        try
        {
            await all.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!all.IsCompleted)
        {
            _ = all.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            throw;
        }
        var described = await operationsTask.ConfigureAwait(false);
        var access = await accessTask.ConfigureAwait(false);
        lock (_gate)
        {
            return _snapshot ??= Combine(described, access);
        }
    }

    private async Task<IReadOnlyList<DescribedOperation>> SharedOperationsAsync()
    {
        Task<IReadOnlyList<DescribedOperation>> task;
        lock (_gate)
        {
            if (_described is { } loaded)
            {
                return loaded;
            }
            task = _describedTask ??= ReadOperationsAsync();
        }
        try
        {
            var described = await task.ConfigureAwait(false);
            lock (_gate)
            {
                _described = described;
                if (ReferenceEquals(_describedTask, task))
                {
                    _describedTask = null;
                }
            }
            return described;
        }
        catch
        {
            lock (_gate)
            {
                if (ReferenceEquals(_describedTask, task))
                {
                    _describedTask = null;
                }
            }
            throw;
        }
    }

    private async Task<AccessInfo> SharedAccessAsync()
    {
        Task<AccessInfo> task;
        lock (_gate)
        {
            if (_access is { } loaded)
            {
                return loaded;
            }
            task = _accessTask ??= ReadAccessAsync();
        }
        try
        {
            var access = await task.ConfigureAwait(false);
            lock (_gate)
            {
                _access = access;
                if (ReferenceEquals(_accessTask, task))
                {
                    _accessTask = null;
                }
            }
            return access;
        }
        catch
        {
            lock (_gate)
            {
                if (ReferenceEquals(_accessTask, task))
                {
                    _accessTask = null;
                }
            }
            throw;
        }
    }

    private async Task<IReadOnlyList<DescribedOperation>> ReadOperationsAsync()
    {
        var items = new List<JsonElement>();
        string? next = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var path = next is null ? OperationsPath : OperationsPath + "?cursor=" + Uri.EscapeDataString(next);
            using var document = await _session.GetJsonAsync(path, CancellationToken.None).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("items", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                throw NotAronia(path);
            }
            foreach (var item in array.EnumerateArray())
            {
                items.Add(item.Clone());
            }
            var cursor = JsonValues.String(root, "next");
            if (string.IsNullOrEmpty(cursor) || !seen.Add(cursor))
            {
                break;
            }
            next = cursor;
        }
        var described = new List<DescribedOperation>(items.Count);
        foreach (var item in items)
        {
            if (Describe(item) is { } operation)
            {
                described.Add(operation);
            }
        }
        return described;
    }

    private async Task<AccessInfo> ReadAccessAsync()
    {
        using var document = await _session.GetJsonAsync(AccessPath, CancellationToken.None).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw NotAronia(AccessPath);
        }
        return new AccessInfo(
            StringSet(root, "operations", StringComparer.Ordinal),
            StringSet(root, "scopes", StringComparer.OrdinalIgnoreCase));
    }

    private static HashSet<string> StringSet(JsonElement root, string name, StringComparer comparer)
    {
        var set = new HashSet<string>(comparer);
        if (!root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return set;
        }
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
            {
                set.Add(text);
            }
        }
        return set;
    }

    private static DevToolsException NotAronia(string path) =>
        new(Failure.NotAronia, $"The answer from {path} isn't what an Aronia host sends.", "Is this an Aronia host? Check the environment's URL.");

    private Snapshot Combine(IReadOnlyList<DescribedOperation> described, AccessInfo access)
    {
        var hostOperations = new List<HostOperation>(described.Count);
        foreach (var item in described.OrderBy(o => o.Name, StringComparer.Ordinal))
        {
            var needsAdmin = item.Scope.Equals("admin", StringComparison.OrdinalIgnoreCase) && !access.Scopes.Contains("admin");
            var operation = new Operation(item.Name, item.Summary, item.Effect, item.Inputs)
            {
                Destructive = item.Destructive,
                Layer = item.Layer,
                Examples = item.Examples,
                Blocked = BlockedReason(item, access, needsAdmin),
                NeedsAdmin = needsAdmin,
            };
            hostOperations.Add(new HostOperation(operation, item.Method, item.Path));
        }
        var byName = new Dictionary<string, HostOperation>(hostOperations.Count, StringComparer.Ordinal);
        foreach (var hostOperation in hostOperations)
        {
            byName[hostOperation.Operation.Name] = hostOperation;
        }
        return new Snapshot([.. hostOperations.Select(h => h.Operation)], byName);
    }

    private string? BlockedReason(DescribedOperation item, AccessInfo access, bool needsAdmin)
    {
        if (item.Method.Length == 0 || item.Path.Length == 0)
        {
            return NoRoute;
        }
        if (item.Effect == Effect.Unknown)
        {
            return UnknownEffect;
        }
        if (item.Effect != Effect.Read && !item.DryRun)
        {
            return NoDryRun;
        }
        if (item.Name is "uploads.create" or "uploads.file")
        {
            return FilesLater;
        }
        if (!IsRelativeApiPath(_session.BaseUrl, item.Path))
        {
            return BadPath;
        }
        if (!access.Operations.Contains(item.Name))
        {
            return needsAdmin ? NeedAdmin : NotAllowed;
        }
        return needsAdmin ? NeedAdmin : null;
    }

    private static bool IsRelativeApiPath(Uri baseUrl, string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] == '/' || !CatalogPaths.IsHostPath(path))
        {
            return false;
        }
        var apiBase = new Uri(baseUrl, "api/authoring/v1/");
        if (!Uri.TryCreate(apiBase, path, out var url))
        {
            return false;
        }
        return CatalogPaths.IsOnHost(apiBase, url)
            && url.AbsolutePath.StartsWith(apiBase.AbsolutePath, StringComparison.Ordinal);
    }

    private static DescribedOperation? Describe(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var name = JsonValues.String(item, "name");
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }
        var effect = JsonValues.String(item, "effect") switch
        {
            "read" => Effect.Read,
            "write" => Effect.Write,
            "publish" => Effect.Publish,
            "destructive" => Effect.Destructive,
            "external" => Effect.External,
            _ => Effect.Unknown,
        };
        var inputs = ReadInputs(item);
        var method = "";
        var path = "";
        if (item.TryGetProperty("http", out var http) && http.ValueKind == JsonValueKind.Object)
        {
            method = JsonValues.String(http, "method") ?? "";
            path = JsonValues.String(http, "path") ?? "";
        }
        var layer = Layer.None;
        if (string.Equals(name, "drafts.resolveConflicts", StringComparison.Ordinal))
        {
            layer = Layer.SharedUnlessNamed;
        }
        else if (inputs.Any(i => i.Key == "changeset") && inputs.Any(i => i.Key == "target"))
        {
            layer = Layer.Named;
        }
        return new DescribedOperation(
            name,
            JsonValues.String(item, "summary") ?? "",
            effect,
            JsonValues.String(item, "scope") ?? "",
            JsonValues.Bool(item, "dryRun"),
            JsonValues.Bool(item, "destructive"),
            method,
            path,
            inputs,
            layer,
            ParseExamples(item));
    }

    private static IReadOnlyList<OperationExample> ParseExamples(JsonElement item)
    {
        if (!item.TryGetProperty("examples", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var examples = new List<OperationExample>();
        foreach (var example in array.EnumerateArray())
        {
            if (example.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var summary = JsonValues.String(example, "summary") ?? "";
            var input = example.TryGetProperty("input", out var value)
                ? JsonValues.Pretty(value)
                : "{}";
            examples.Add(new OperationExample(summary, input));
        }
        return examples;
    }

    private static IReadOnlyList<Input> ReadInputs(JsonElement item)
    {
        if (!item.TryGetProperty("input", out var schema) || schema.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return [];
        }
        var root = schema;
        var guard = 0;
        while (schema.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String
            && reference.GetString() is { } text && text.StartsWith('#')
            && guard++ < 64 && Resolve(root, text) is { } target)
        {
            schema = target;
        }
        return schema.ValueKind == JsonValueKind.Object
            ? ReadProperties(schema, root, new HashSet<string>(StringComparer.Ordinal))
            : [];
    }

    private static List<Input> ReadProperties(JsonElement schema, JsonElement root, HashSet<string> references)
    {
        var inputs = new List<Input>();
        if (!schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
        {
            return inputs;
        }
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var requiredArray) && requiredArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in requiredArray.EnumerateArray())
            {
                if (name.ValueKind == JsonValueKind.String && name.GetString() is { } text)
                {
                    required.Add(text);
                }
            }
        }
        foreach (var property in properties.EnumerateObject())
        {
            inputs.Add(ParseInput(property.Name, property.Value, root, required.Contains(property.Name), references));
        }
        return inputs;
    }

    private static Input ParseInput(string key, JsonElement schema, JsonElement root, bool required, HashSet<string> references)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return new Input(key, InputKind.Json, required);
        }
        if (schema.TryGetProperty("$ref", out var referenceElement)
            && referenceElement.ValueKind == JsonValueKind.String
            && referenceElement.GetString() is { } reference)
        {
            if (reference.StartsWith('#') && !references.Contains(reference) && Resolve(root, reference) is { } target)
            {
                references.Add(reference);
                try
                {
                    var resolved = ParseInput(key, target, root, required, references);
                    return resolved.Description is null && JsonValues.String(schema, "description") is { } description
                        ? resolved with { Description = description }
                        : resolved;
                }
                finally
                {
                    references.Remove(reference);
                }
            }
            return new Input(key, InputKind.Json, required) { Description = JsonValues.String(schema, "description") };
        }

        var descriptionText = JsonValues.String(schema, "description");
        var nullable = false;
        string? type = null;
        var typeStated = false;
        if (schema.TryGetProperty("type", out var typeElement))
        {
            if (typeElement.ValueKind == JsonValueKind.String)
            {
                type = typeElement.GetString();
                typeStated = true;
            }
            else if (typeElement.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var nameElement in typeElement.EnumerateArray())
                {
                    if (nameElement.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }
                    var name = nameElement.GetString();
                    if (name == "null")
                    {
                        nullable = true;
                    }
                    else if (name is not null)
                    {
                        names.Add(name);
                    }
                }
                if (names.Count == 1)
                {
                    type = names[0];
                    typeStated = true;
                }
                else if (names.Count > 1)
                {
                    type = "";
                    typeStated = true;
                }
            }
        }
        var isArray = type == "array" || (!typeStated && schema.TryGetProperty("items", out _));
        var minimum = ReadLong(schema, "minimum");
        var maximum = ReadLong(schema, "maximum");
        var maxLength = ReadInt(schema, "maxLength") ?? ReadInt(schema, "maxItems");

        if (schema.TryGetProperty("enum", out var enumElement) && enumElement.ValueKind == JsonValueKind.Array)
        {
            var enumChoices = new List<Choice>();
            foreach (var choice in enumElement.EnumerateArray())
            {
                if (choice.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }
                enumChoices.Add(new Choice(ScalarText(choice), choice.GetRawText()));
            }
            return new Input(key, InputKind.Choice, required)
            {
                Description = descriptionText,
                Nullable = nullable,
                Choices = enumChoices,
                Minimum = minimum,
                Maximum = maximum,
                MaxLength = maxLength,
            };
        }

        var kind = InputKind.Json;
        var many = false;
        IReadOnlyList<Input> fields = [];
        IReadOnlyList<Choice> choices = [];
        if (isArray)
        {
            if (schema.TryGetProperty("items", out var items) && items.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False)
            {
                var element = ParseInput(key, items, root, false, references);
                if (element.Kind != InputKind.Json)
                {
                    kind = element.Kind;
                    many = true;
                    fields = element.Fields;
                    choices = element.Choices;
                }
            }
        }
        else
        {
            kind = KindOf(key, schema, type, typeStated, root, references, out fields);
        }
        return new Input(key, kind, required)
        {
            Description = descriptionText,
            Nullable = nullable,
            Many = many,
            Fields = fields,
            Choices = choices,
            Minimum = minimum,
            Maximum = maximum,
            MaxLength = maxLength,
        };
    }

    private static InputKind KindOf(string key, JsonElement schema, string? type, bool typeStated, JsonElement root, HashSet<string> references,
        out IReadOnlyList<Input> fields)
    {
        fields = [];
        if (type == "object" || (!typeStated && schema.TryGetProperty("properties", out _)))
        {
            if (schema.TryGetProperty("properties", out var properties)
                && properties.ValueKind == JsonValueKind.Object
                && properties.EnumerateObject().Any())
            {
                fields = ReadProperties(schema, root, references);
                return InputKind.Object;
            }
            return InputKind.Json;
        }
        switch (key)
        {
            case "type": return InputKind.Type;
            case "site": return InputKind.Site;
            case "locale": return InputKind.Locale;
            case "changeset": return InputKind.Changeset;
        }
        if (JsonValues.String(schema, "x-aronia-reason") == "badRef")
        {
            return InputKind.Entry;
        }
        if (JsonValues.String(schema, "format") == "uuid")
        {
            return InputKind.Id;
        }
        if (JsonValues.String(schema, "format") == "date-time")
        {
            return InputKind.Time;
        }
        return type switch
        {
            "string" => InputKind.Text,
            "integer" => InputKind.Integer,
            "number" => InputKind.Number,
            "boolean" => InputKind.Switch,
            _ => InputKind.Json,
        };
    }

    private static JsonElement? Resolve(JsonElement root, string reference)
    {
        if (reference == "#")
        {
            return root;
        }
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }
        var current = root;
        foreach (var raw in reference[2..].Split('/'))
        {
            var part = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current.ValueKind == JsonValueKind.Object)
            {
                if (!current.TryGetProperty(part, out var next))
                {
                    return null;
                }
                current = next;
            }
            else if (current.ValueKind == JsonValueKind.Array)
            {
                if (!int.TryParse(part, out var index) || index < 0 || index >= current.GetArrayLength())
                {
                    return null;
                }
                current = current[index];
            }
            else
            {
                return null;
            }
        }
        return current;
    }

    private static string ScalarText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => value.GetRawText(),
    };

    private static long? ReadLong(JsonElement schema, string name)
    {
        if (!schema.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        if (value.TryGetInt64(out var integer))
        {
            return integer;
        }
        return value.TryGetDouble(out var number) && number >= long.MinValue && number <= long.MaxValue ? (long)number : null;
    }

    private static int? ReadInt(JsonElement schema, string name)
    {
        if (!schema.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        if (value.TryGetInt32(out var integer))
        {
            return integer;
        }
        return value.TryGetDouble(out var number) && number >= int.MinValue && number <= int.MaxValue ? (int)number : null;
    }
}
