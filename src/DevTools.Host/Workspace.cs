using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Whether this host supports <c>select</c> on entries.find: not known yet, yes, or no.</summary>
internal enum SelectSupport { Unknown, Supported, Unsupported }

/// <summary>
/// One open environment. Reads who the host is, its types and sites; opens tables; and reads one
/// entry, its incoming references and its history on demand.
/// </summary>
public sealed class Workspace : IWorkspace
{
    private readonly HostSession _session;
    private readonly Dictionary<string, SchemaTypeInfo> _schemaTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> _enums = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Type, string? Locale, Guid? Changeset), EntryTable> _tables = [];
    private readonly object _tableLock = new();
    private readonly IReadOnlyList<Listing> _listings;
    private readonly Dictionary<string, string> _siteNames;
    private readonly OperationCatalog _catalog;
    private readonly Writer _writer;
    private readonly FileAnswers _files;
    private readonly string? _actorId;
    private readonly Func<string?>? _cliTarget;
    private int _selectSupport;
    private sealed record RestoredState(bool Is, string? From, string? FromKind);
    private readonly Lock _restoredLock = new();
    private volatile RestoredState _restored;
    // The questions about it are numbered, so that an older answer that comes late doesn't undo a newer one.
    private int _restoredAsked, _restoredKnown;
    private int _disposed;

    private Workspace(EnvironmentRef environment, HostSession session, MetaInfo meta, List<SchemaTypeInfo> schema,
        Dictionary<string, string[]> enums, IReadOnlyList<string> locales, Dictionary<string, string> siteNames, Func<string?>? cliTarget,
        string? restoredFrom, string? restoredFromKind)
    {
        (_actorId, ActorName, _cliTarget) = (meta.ActorId, meta.ActorName, cliTarget);
        Environment = environment;
        _session = session;
        EnvironmentKind = meta.Environment;
        HostVersion = meta.Version;
        Actor = meta.Actor;
        _restored = new(meta.Restored, restoredFrom, restoredFromKind);
        _enums = enums;
        foreach (var type in schema)
        {
            _schemaTypes[type.Key] = type;
        }
        Locales = locales;
        _siteNames = siteNames;
        Types = [.. schema.Select(t => new TypeInfo(t.Key, t.Label, t.Kind, t.Description, null, FieldListing.Info(t.Fields, enums)) { New = t.New, AssetKind = t.AssetKind })];
        _catalog = new OperationCatalog(session);
        _listings = Places.ListingsFor(meta.Permissions, meta.Scopes);
        Sites = [.. siteNames.Keys.Select(id => new Site(id, SiteName(id)))];
        _writer = new Writer(environment, meta.Environment, session, _catalog.GetAsync, (call, ct) => Contents.ReadAsync(this, call, ct))
        {
            Workspace = this,
        };
        _files = new FileAnswers(session, _catalog.GetAsync);
    }

    /// <summary>A site's display name, or its id when the host gives no name.</summary>
    internal string SiteName(string id) =>
        _siteNames.TryGetValue(id, out var label) && label.Length > 0 ? label : id;

    /// <summary>The person's name alone, as the host has it on an edit of theirs.</summary>
    internal string? ActorName { get; }

    internal HostSession Session => _session;

    /// <summary>Decided once for this connection: every table of the workspace shares the answer.</summary>
    internal SelectSupport SelectSupport
    {
        get => (SelectSupport)Volatile.Read(ref _selectSupport);
        set => Volatile.Write(ref _selectSupport, (int)value);
    }

    /// <summary>Removes a table from the cache, for a first page that was abandoned.</summary>
    internal void Discard(EntryTable table)
    {
        lock (_tableLock)
        {
            foreach (var pair in _tables)
            {
                if (ReferenceEquals(pair.Value, table))
                {
                    _tables.Remove(pair.Key);
                    return;
                }
            }
        }
    }

    public EnvironmentRef Environment { get; }
    public string EnvironmentKind { get; }
    public bool Restored => _restored.Is;
    public string? RestoredFrom => _restored.From;
    public string? RestoredFromKind => _restored.FromKind;
    public string HostVersion { get; }
    public string Actor { get; }
    public IReadOnlyList<string> Locales { get; }
    public IReadOnlyList<TypeInfo> Types { get; }
    public IReadOnlyList<Site> Sites { get; }

    public (int Requests, double LastMilliseconds) Traffic => _session.Traffic;

    /// <param name="cliTarget">Reads where <c>aronia cs use</c> sends this project's writes: a changeset's id, another word, or null.</param>
    internal static async Task<Workspace> ConnectAsync(EnvironmentRef environment, HostSession session, CancellationToken ct, Func<string?>? cliTarget = null)
    {
        var metaTask = ReadAsync(session, "api/authoring/v1/meta", ParseMeta, ct, meta: true);
        var schemaTask = ReadAsync(session, "api/authoring/v1/schema", ParseSchema, ct);
        var sitesTask = ReadAsync(session, "api/authoring/v1/sites", ParseSites, ct);
        await Task.WhenAll(metaTask, schemaTask, sitesTask).ConfigureAwait(false);
        var meta = await metaTask.ConfigureAwait(false);
        var (enums, types) = await schemaTask.ConfigureAwait(false);
        var (locales, siteNames) = await sitesTask.ConfigureAwait(false);
        // Only a restored database costs one more request: the name of the environment it came from.
        string? restoredFrom = null, restoredFromKind = null;
        if (meta.Restored)
        {
            try
            {
                using var status = await session.GetJsonAsync("api/authoring/v1/status", ct).ConfigureAwait(false);
                if (status.RootElement.ValueKind == JsonValueKind.Object
                    && status.RootElement.TryGetProperty("identity", out var identity) && identity.ValueKind == JsonValueKind.Object)
                {
                    restoredFrom = JsonValues.String(identity, "name");
                    restoredFromKind = JsonValues.String(identity, "kind");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (DevToolsException e) when (e.Failure == Failure.NotSignedIn)
            {
                throw;
            }
            catch (DevToolsException)
            {
                // The host still opens; the restored strip names the state without a name.
            }
        }
        return new Workspace(environment, session, meta, types, enums, locales, siteNames, cliTarget, restoredFrom, restoredFromKind);
    }

    private static async Task<T> ReadAsync<T>(HostSession session, string path, Func<JsonElement, T> parse, CancellationToken ct, bool meta = false)
    {
        try
        {
            using var doc = await session.GetJsonAsync(path, ct).ConfigureAwait(false);
            try
            {
                return parse(doc.RootElement);
            }
            catch (Exception e) when (e is InvalidOperationException or FormatException)
            {
                throw new DevToolsException(Failure.NotAronia,
                    $"The answer from {path} isn't what an Aronia host sends.",
                    "Is this an Aronia host? Check the environment's URL.", e);
            }
        }
        catch (DevToolsException e) when (meta && e.Failure is Failure.NotFound or Failure.NotAronia)
        {
            throw new DevToolsException(Failure.NotAronia,
                $"{session.BaseUrl.GetLeftPart(UriPartial.Authority)} isn't an Aronia host.",
                "Check the environment's URL.", e);
        }
    }

    private static MetaInfo ParseMeta(JsonElement root)
    {
        var version = JsonValues.String(root, "version")
            ?? throw new InvalidOperationException("No version.");
        var environment = JsonValues.String(root, "environment") ?? "";
        if (!root.TryGetProperty("actor", out var actor) || actor.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("No actor.");
        }
        var name = JsonValues.String(actor, "name") ?? JsonValues.String(actor, "id") ?? "";
        var client = JsonValues.String(actor, "client");
        var label = client is { Length: > 0 } ? $"{name} ({client})" : name;
        if (RecordReader.Bool(actor, "agent") == true)
        {
            label += ", an agent";
        }
        return new MetaInfo(version, environment, label, StringList(root, "permissions"), StringList(root, "scopes"), JsonValues.String(actor, "id"), name,
            RecordReader.Bool(root, "restored") ?? false);
    }

    private static IReadOnlyList<string>? StringList(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var list = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
            {
                list.Add(text);
            }
        }
        return list;
    }

    private static (Dictionary<string, string[]> Enums, List<SchemaTypeInfo> Types) ParseSchema(JsonElement root)
    {
        if (!root.TryGetProperty("manifest", out var manifest) || manifest.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("No manifest.");
        }
        var enums = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (manifest.TryGetProperty("enums", out var enumArray) && enumArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in enumArray.EnumerateArray())
            {
                var name = JsonValues.String(item, "name");
                if (name is null)
                {
                    continue;
                }
                var values = item.TryGetProperty("values", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray()
                    : [];
                enums[name] = values;
            }
        }
        var types = new List<SchemaTypeInfo>();
        if (!manifest.TryGetProperty("types", out var typeArray) || typeArray.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("No types.");
        }
        foreach (var item in typeArray.EnumerateArray())
        {
            var key = JsonValues.String(item, "key");
            var kind = JsonValues.String(item, "kind");
            // Components aren't entries: only page, entry and asset types have rows.
            if (key is null || kind is not ("page" or "entry" or "asset"))
            {
                continue;
            }
            var label = JsonValues.String(item, "label") ?? JsonValues.String(item, "name") ?? key;
            var description = JsonValues.String(item, "description");
            var fields = new List<SchemaFieldInfo>();
            if (item.TryGetProperty("fields", out var fieldArray) && fieldArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in fieldArray.EnumerateArray())
                {
                    if (field.ValueKind == JsonValueKind.Object && ParseField(field, computed: false) is { } parsed)
                    {
                        fields.Add(parsed);
                    }
                }
            }
            if (item.TryGetProperty("computed", out var computedArray) && computedArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in computedArray.EnumerateArray())
                {
                    if (field.ValueKind == JsonValueKind.Object && ParseField(field, computed: true) is { } parsed)
                    {
                        fields.Add(parsed);
                    }
                }
            }
            types.Add(new SchemaTypeInfo(key, label, kind, description, JsonValues.String(item, "titleField"), fields, kind == "asset" ? JsonValues.String(item, "assetKind") : null) { New = NewEntries.Of(item, manifest) });
        }
        return (enums, types);
    }

    private static SchemaFieldInfo? ParseField(JsonElement field, bool computed)
    {
        if (field.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var key = JsonValues.String(field, "key");
        if (key is null)
        {
            return null;
        }
        var hasItem = field.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object;
        return new SchemaFieldInfo(
            key,
            JsonValues.String(field, "kind") ?? "text",
            computed ? false : JsonValues.Bool(field, "localized"),
            computed ? false : JsonValues.Bool(field, "required"),
            JsonValues.String(field, "enum"),
            JsonValues.String(field, "format"),
            StringList(field, "targets"),
            hasItem ? JsonValues.String(item, "kind") : null,
            hasItem ? JsonValues.String(item, "enum") : null,
            hasItem ? JsonValues.String(item, "format") : null,
            JsonValues.Bool(field, "readOnly"),
            JsonValues.Bool(field, "retired"),
            computed);
    }

    private static (IReadOnlyList<string> Locales, Dictionary<string, string> SiteNames) ParseSites(JsonElement root)
    {
        var locales = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var siteNames = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var site in items.EnumerateArray())
            {
                if (site.ValueKind == JsonValueKind.Object && JsonValues.String(site, "id") is { Length: > 0 } siteId)
                {
                    siteNames[siteId] = JsonValues.String(site, "label") ?? "";
                }
                if (!site.TryGetProperty("locales", out var list) || list.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                foreach (var locale in list.EnumerateArray())
                {
                    if (locale.ValueKind == JsonValueKind.String && locale.GetString() is { Length: > 0 } code && seen.Add(code))
                    {
                        locales.Add(code);
                    }
                }
            }
        }
        return (locales, siteNames);
    }

    public async Task<ITable> OpenAsync(string type, string? locale, CancellationToken ct, Guid? changeset = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_schemaTypes.TryGetValue(type, out var schema))
        {
            throw new DevToolsException(Failure.NotFound, $"There is no content type '{type}' on {Environment.Name}.",
                $"The types are: {string.Join(", ", _schemaTypes.Keys)}.");
        }
        EntryTable table;
        List<EntryTable> left = [];
        lock (_tableLock)
        {
            // Going through many changesets must not keep the content of each.
            foreach (var key in _tables.Keys.Where(k => k.Changeset is not null && k.Changeset != changeset).ToList())
            {
                left.Add(_tables[key]);
                _tables.Remove(key);
            }
            if (_tables.TryGetValue((type, locale, changeset), out var existing))
            {
                table = existing;
            }
            else
            {
                table = new EntryTable(this, schema, locale, _enums, changeset);
                _tables[(type, locale, changeset)] = table;
                table.Start();
            }
        }
        foreach (var old in left)
        {
            old.Dispose();
        }
        try
        {
            await table.WaitForFirstPageAsync(ct).ConfigureAwait(false);
            return table;
        }
        catch
        {
            // A failed or abandoned first page must not leave a table in the cache.
            // Another caller may still be waiting on a successful one, so only remove when
            // the shared first page itself failed or was abandoned.
            if (table.FirstPageFailed || table.FirstPageAbandoned)
            {
                lock (_tableLock)
                {
                    if (_tables.TryGetValue((type, locale, changeset), out var current) && ReferenceEquals(current, table))
                    {
                        _tables.Remove((type, locale, changeset));
                    }
                }
                table.Dispose();
            }
            throw;
        }
    }

    public async Task RefreshAsync(ITable table, CancellationToken ct)
    {
        if (table is not EntryTable ours || !Owns(ours))
        {
            throw new DevToolsException(Failure.Unexpected, "That table isn't from this workspace.");
        }
        await ours.RefreshAsync(ct).ConfigureAwait(false);
    }

    public string? ActorId => _actorId;

    public Task<PageBranch> PagesAsync(string site, Guid? parent, string? after, CancellationToken ct, Guid? changeset = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        return PageTree.ListAsync(this, site, parent, after, changeset, ct);
    }

    public async Task ReadRestoredAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var asked = AskRestored();
        using var status = await RecordReader.GetAsync(this, SyncListing.StatusPath, ct).ConfigureAwait(false);
        LearnRestored(asked, status.RootElement);
    }

    /// <summary>Numbers a question whose answer <see cref="LearnRestored"/> gets.</summary>
    internal int AskRestored() => Interlocked.Increment(ref _restoredAsked);

    /// <param name="status">The answer of <c>system.status</c>. One that doesn't say changes nothing.</param>
    internal void LearnRestored(int asked, JsonElement status)
    {
        if (SyncListing.RestoredOf(status).Restored is not { } restored)
        {
            return;
        }
        var named = status.TryGetProperty("identity", out var identity) && identity.ValueKind == JsonValueKind.Object;
        lock (_restoredLock)
        {
            if (asked < _restoredKnown)
            {
                return;
            }
            _restoredKnown = asked;
            _restored = restored ? new(true, named ? JsonValues.String(identity, "name") : null, named ? JsonValues.String(identity, "kind") : null) : new(false, null, null);
        }
    }

    /// <summary>Whether it made the table, also one that it no longer keeps.</summary>
    internal bool Made(EntryTable table) => table.IsOf(this);

    private bool Owns(EntryTable table)
    {
        lock (_tableLock)
        {
            return _tables.Values.Contains(table);
        }
    }

    /// <summary>An entry's address, or that of a part of it, with what it is read in.</summary>
    internal static string EntryPath(Guid id, string part, string? locale, Guid? changeset)
    {
        var path = $"api/authoring/v1/entries/{id}{part}";
        if (locale is not null)
        {
            path += $"?locale={Uri.EscapeDataString(locale)}";
        }
        return changeset is null ? path : $"{path}{(locale is null ? '?' : '&')}changeset={changeset}";
    }

    public async Task<string?> NoChangesetsAsync(CancellationToken ct) => ChangesetReading.Missing(await _catalog.ListAsync(ct).ConfigureAwait(false));

    public async Task<ChangesetList> ChangesetsAsync(CancellationToken ct)
    {
        var list = (await _catalog.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(o => o.Name == "changesets.list");
        return await ChangesetReading.ListAsync(_session, list is not null && ChangesetReading.HasInput(list, "finished"), _actorId, CliChangeset(), ct).ConfigureAwait(false);
    }

    public Task<ChangesetChoice> ChangesetAsync(Guid id, CancellationToken ct) => ChangesetReading.GetAsync(_session, id, _actorId, CliChangeset(), ct);

    /// <summary>Read each time, since a terminal may have changed it. It is only a suggestion, so a file that can't be read gives none.</summary>
    private Guid? CliChangeset()
    {
        try
        {
            return Guid.TryParse(_cliTarget?.Invoke(), out var id) ? id : null;
        }
        catch (Exception e) when (e is CliProblemException or IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static readonly IReadOnlySet<string> NoFields = new HashSet<string>();

    /// <summary>
    /// The entry as the changeset has it. An entry has a part for the fields that every language shares and one for each language, and a changeset can have
    /// some of them. For one that isn't there and isn't published, the host answers with default values or with what was last published, and with no mark that
    /// says so, while a save there starts from the shared draft. So the shared draft is shown instead when the changeset lacks the language, or everything of
    /// it. When it lacks only the shared fields, those are the shared draft's, and they are named.
    /// </summary>
    private async Task<(JsonDocument Document, Guid? Changeset, IReadOnlySet<string> Shared)> ReadEntryAsync(Guid id, string? locale, Guid? changeset, CancellationToken ct)
    {
        var document = await _session.GetJsonAsync(EntryPath(id, "", locale, changeset), ct).ConfigureAwait(false);
        try
        {
            var root = document.RootElement;
            if (changeset is not { } layer || !root.TryGetProperty("sys", out var sys) || JsonValues.String(sys, "status") is not ("unpublished" or "draft")
                || !_schemaTypes.TryGetValue(JsonValues.String(root, "type") ?? "", out var type))
            {
                return (document, changeset, NoFields);
            }
            var parts = await ChangesetReading.PartsAsync(_session, layer, id, ct).ConfigureAwait(false);
            var language = type.Fields.Any(f => f.Localized) ? JsonValues.String(root, "locale") : null;
            // A language that is there without a draft is published, and so are the fields it shares with the others.
            var hasFields = parts.Contains("") || RecordReader.Strings(sys, "locales").Any(l => !parts.Contains(l));
            var hasLanguage = language is null || parts.Contains(language);
            if (hasFields && hasLanguage)
            {
                return (document, changeset, NoFields);
            }
            JsonDocument shared;
            try
            {
                shared = await _session.GetJsonAsync(EntryPath(id, "", locale, null), ct).ConfigureAwait(false);
            }
            catch (DevToolsException e) when (e.Failure == Failure.NotFound)
            {
                // It was made in the changeset, and is nowhere else.
                return (document, changeset, NoFields);
            }
            var lacksLanguage = !hasLanguage && shared.RootElement.TryGetProperty("sys", out var its) && RecordReader.Strings(its, "locales").Contains(language!);
            if (lacksLanguage || (!hasFields && (language is null || !hasLanguage)))
            {
                document.Dispose();
                return (shared, null, NoFields);
            }
            using (shared)
            {
                if (hasFields)
                {
                    // The entry doesn't have the language anywhere.
                    return (document, changeset, NoFields);
                }
                var both = JsonNode.Parse(root.GetRawText(), null, new JsonDocumentOptions { MaxDepth = 1000 })!;
                var keys = type.Fields.Where(f => !f.Localized).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
                if (both["fields"] is JsonObject fields && shared.RootElement.TryGetProperty("fields", out var from) && from.ValueKind == JsonValueKind.Object)
                {
                    foreach (var field in from.EnumerateObject().Where(f => keys.Contains(f.Name)))
                    {
                        fields[field.Name] = JsonNode.Parse(field.Value.GetRawText(), null, new JsonDocumentOptions { MaxDepth = 1000 });
                    }
                }
                document.Dispose();
                return (JsonDocument.Parse(both.ToJsonString(new JsonSerializerOptions { MaxDepth = 1000 }), new JsonDocumentOptions { MaxDepth = 1000 }), changeset, keys);
            }
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    /// <summary>The leases on what was read. The host sends those of every layer and language of the entry.</summary>
    private List<OpenBy> OpenIn(JsonElement sys, string? locale, Guid? layer)
    {
        var open = new List<OpenBy>();
        if (sys.ValueKind != JsonValueKind.Object || !sys.TryGetProperty("leases", out var leases) || leases.ValueKind != JsonValueKind.Array)
        {
            return open;
        }
        foreach (var lease in leases.EnumerateArray())
        {
            if (lease.ValueKind != JsonValueKind.Object || JsonValues.GuidOf(lease, "layer") != layer
                || JsonValues.String(lease, "locale") is { } language && locale is not null && language != locale
                || !lease.TryGetProperty("actor", out var actor) || actor.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            // An agent that works for the person holds a lease of its own, and a save of theirs meets it.
            var mine = _actorId is not null && JsonValues.String(actor, "id") == _actorId;
            var client = JsonValues.String(actor, "client");
            var you = mine && (client is null or "" or "aronia-admin");
            var name = mine && !you ? $"Another program of yours ({client})" : JsonValues.String(lease, "name") ?? JsonValues.String(actor, "id") ?? "Someone";
            open.Add(new OpenBy(name, you, JsonValues.Ticks(lease, "since") is not 0 and var since ? new DateTimeOffset(since, TimeSpan.Zero) : default));
        }
        return open;
    }

    public async Task<EntryDetail> GetAsync(Guid id, string? locale, CancellationToken ct, Guid? changeset = null)
    {
        // The catalog is read beside the entry itself, and a failed one leaves the entry without buttons.
        var catalogTask = _catalog.ListAsync(ct);
        var (doc, layer, sharedFields) = await ReadEntryAsync(id, locale, changeset, ct).ConfigureAwait(false);
        using var read = doc;
        var root = doc.RootElement;
        var typeKey = JsonValues.String(root, "type") ?? "";
        var entryLocale = JsonValues.String(root, "locale");
        var sys = root.TryGetProperty("sys", out var sysElement) && sysElement.ValueKind == JsonValueKind.Object ? sysElement : default;
        var title = JsonValues.String(sys, "title") ?? "";
        var status = EntryTable.StatusOf(JsonValues.String(sys, "status"), false);
        var url = JsonValues.String(sys, "url");
        var locales = new List<string>();
        if (sys.ValueKind == JsonValueKind.Object && sys.TryGetProperty("locales", out var localeArray) && localeArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in localeArray.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } code)
                {
                    locales.Add(code);
                }
            }
        }

        var fields = new List<DetailField>();
        var hasFields = root.TryGetProperty("fields", out var fieldsElement) && fieldsElement.ValueKind == JsonValueKind.Object;
        if (_schemaTypes.TryGetValue(typeKey, out var schema))
        {
            foreach (var field in schema.Fields)
            {
                var kind = EntryTable.MapKind(field.Kind);
                fields.Add(hasFields && fieldsElement.TryGetProperty(field.Key, out var value)
                    ? DetailOf(field.Key, kind, value, field.Kind)
                    : new DetailField(field.Key, kind, null, []));
            }
        }
        else if (hasFields)
        {
            foreach (var property in fieldsElement.EnumerateObject())
            {
                fields.Add(DetailOf(property.Name, ColumnKind.Text, property.Value, "text"));
            }
        }

        var changes = new List<FieldChange>();
        // A published entry without draft changes has nothing to diff; the published status means no draft.
        if (status != "published")
        {
            using var diff = await _session.GetJsonAsync(EntryPath(id, "/diff", locale, layer), ct).ConfigureAwait(false);
            if (diff.RootElement.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (!part.TryGetProperty("changes", out var partChanges) || partChanges.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }
                    foreach (var change in partChanges.EnumerateArray())
                    {
                        var key = JsonValues.String(change, "path") ?? "";
                        var published = change.TryGetProperty("before", out var before) ? JsonValues.ValueText(before) : null;
                        var draft = change.TryGetProperty("after", out var after) ? JsonValues.ValueText(after) : null;
                        changes.Add(new FieldChange(key, published, draft));
                    }
                }
            }
        }

        var detail = new EntryDetail(id, typeKey, entryLocale ?? locale, title, status, url, locales, fields, changes, JsonValues.Pretty(root))
        {
            FromSharedDraft = changeset is not null && layer is null,
            Reading = Writer.Read(_session, id, typeKey, layer, sharedFields, root),
            Open = OpenIn(sys, entryLocale ?? locale, layer),
        };
        var actions = await DetailActions.ForEntryAsync(catalogTask, detail, root, changeset, ct).ConfigureAwait(false);
        return actions.Count == 0 ? detail : detail with { Actions = actions };
    }

    /// <summary>
    /// One field of an entry, with the raw JSON exactly as the host sent it. Rich text also gets Markdown when it
    /// reads back as the same document. Only the entry in the drawer keeps this, never a table.
    /// </summary>
    private static DetailField DetailOf(string key, ColumnKind kind, JsonElement value, string fieldKind)
    {
        var raw = value.GetRawText();
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return new DetailField(key, kind, null, []) { Raw = raw };
        }
        return new DetailField(key, kind, DetailText(value, fieldKind), [.. JsonValues.AllRefs(value)])
        {
            Raw = raw,
            Markdown = fieldKind == "richText" ? FieldValues.MarkdownFor(raw) : null,
        };
    }

    internal static string? DetailText(JsonElement value, string fieldKind)
    {
        switch (fieldKind)
        {
            case "richText":
                return JsonValues.RichText(value);
            case "ref":
            case "asset":
                if (JsonValues.DirectRef(value) is { } direct)
                {
                    return direct.Title ?? direct.Id.ToString();
                }
                return JsonValues.Summary(value, fieldKind);
            case "refs":
                {
                    var refs = JsonValues.RefArray(value);
                    return refs.Count == 0 ? "" : string.Join(", ", refs.Select(r => r.Title ?? r.Id.ToString()));
                }
            case "link":
                return JsonValues.LinkText(value);
            case "object":
            case "objects":
            case "components":
            case "component":
            case "blob":
            case "list":
            case "geo":
            case "json":
                return value.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? JsonValues.Pretty(value) : JsonValues.Summary(value, fieldKind);
            default:
                return JsonValues.Summary(value, fieldKind);
        }
    }

    public async Task<IReadOnlyList<Incoming>> ReferencesAsync(Guid id, CancellationToken ct, Guid? changeset = null)
    {
        const int max = 1000;
        var groups = new List<(string Type, string Field)>();
        var entries = new Dictionary<(string Type, string Field), List<IncomingEntry>>();
        var seen = new HashSet<(string, string, Guid)>();
        var total = 0;
        string? cursor = null;
        while (total < max)
        {
            var limit = Math.Min(200, max - total);
            var path = $"api/authoring/v1/entries/{id}/references?direction=in&limit={limit}"
                + (changeset is null ? "" : $"&changeset={changeset}")
                + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            using var doc = await _session.GetJsonAsync(path, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                break;
            }
            foreach (var item in items.EnumerateArray())
            {
                if (total >= max)
                {
                    break;
                }
                if (!item.TryGetProperty("from", out var from) || from.ValueKind != JsonValueKind.Object
                    || JsonValues.GuidOf(from, "id") is not { } fromId)
                {
                    continue;
                }
                var fromType = JsonValues.String(from, "type") ?? "";
                var field = JsonValues.String(item, "path") ?? "";
                string? title = null;
                if (from.TryGetProperty("sys", out var fromSys) && fromSys.ValueKind == JsonValueKind.Object)
                {
                    title = JsonValues.String(fromSys, "title");
                }
                string? status = null;
                if (item.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object)
                {
                    title = JsonValues.String(summary, "title") ?? title;
                    if (JsonValues.String(summary, "status") is { } stated)
                    {
                        var scheduled = summary.TryGetProperty("scheduledAt", out var at) && at.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                        status = EntryTable.StatusOf(stated, scheduled);
                    }
                }
                if (status is null)
                {
                    var published = JsonValues.Bool(item, "published");
                    var draft = JsonValues.Bool(item, "draft");
                    status = published ? (draft ? "changed" : "published") : "draft";
                }
                if (!seen.Add((fromType, field, fromId)))
                {
                    continue;
                }
                var key = (fromType, field);
                if (!entries.TryGetValue(key, out var list))
                {
                    list = [];
                    entries[key] = list;
                    groups.Add(key);
                }
                list.Add(new IncomingEntry(fromId, title, status));
                total++;
            }
            cursor = root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            if (string.IsNullOrEmpty(cursor))
            {
                break;
            }
        }
        return [.. groups.Select(g => new Incoming(g.Type, g.Field, entries[g]))];
    }

    public Task<FoundEntries> FindAsync(string text, string? type, string? after, CancellationToken ct) => EntrySearch.FindAsync(this, text, type, after, ct);

    public Task<IReadOnlyList<Operation>> OperationsAsync(CancellationToken ct) => _catalog.ListAsync(ct);

    public Task<Operation> OperationAsync(OperationCall call, CancellationToken ct) => _catalog.ForAsync(call, ct);

    public Task<RecordDetail> ReadAsync(OperationCall call, CancellationToken ct) => _writer.ReadAsync(call, ct);

    public Task<Review> CheckAsync(OperationCall call, CancellationToken ct) => _writer.CheckAsync(call, ct);

    public Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct, IProgress<string>? progress = null) => _writer.RunAsync(review, typedName, ct, progress);

    public Task<Review> CheckUploadAsync(string file, CancellationToken ct, IProgress<string>? progress = null) => _writer.CheckUploadAsync(file, ct, progress);

    public Task<Review> CheckPushAsync(ISource source, PushChoice choice, CancellationToken ct, IProgress<string>? progress = null) => _writer.CheckPushAsync(source, choice, ct, progress);

    /// <summary>The field that titles the entries of a type here. Null when this environment doesn't have the type.</summary>
    internal string? TitleFieldOf(string type) => _schemaTypes.TryGetValue(type, out var known) ? known.TitleField : null;

    public Task<HostFile?> FindFileAsync(string sha256, CancellationToken ct) => _writer.FindFileAsync(sha256, ct);

    public Task<byte[]> PictureAsync(string sha256, CancellationToken ct) => _files.PictureAsync(sha256, ct);

    public Task<FileAnswer> FileAsync(OperationCall call, CancellationToken ct) => _files.LookAsync(call, ct);

    public Task<FileAnswer> SaveFileAsync(OperationCall call, string path, bool replace, CancellationToken ct, IProgress<string>? progress = null) =>
        _files.SaveAsync(call, path, replace, ct, progress);

    public Task<EditTarget> EditAsync(Guid? changeset, string? typedName, CancellationToken ct) => _writer.EditAsync(changeset, typedName, ct);

    public Task<SaveOutcome> SaveAsync(EditTarget target, DraftSave save, CancellationToken ct) => _writer.SaveAsync(target, save, ct);

    public Task<SaveOutcome> AskAgainAsync(PendingSave save, CancellationToken ct) => _writer.AskAgainAsync(save, ct);

    public Task<Review> CheckFieldAsync(EditTarget target, ITable table, IReadOnlyList<Guid> entries, FieldEdit edit, CancellationToken ct) =>
        _writer.CheckFieldAsync(target, table, entries, edit, ct);

    public IReadOnlyList<Listing> Listings => _listings;

    public Task<RecordList> ListAsync(string listing, string? after, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        return Places.ListAsync(this, listing, after, ct);
    }

    public async Task<RecordDetail> RecordAsync(string listing, string id, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        var hasActions = listing is "changesets" or "jobs" or "webhooks" or "handlers" or "sync";
        var catalogTask = hasActions ? _catalog.ListAsync(ct) : null;
        var detail = await Places.RecordAsync(this, listing, id, ct).ConfigureAwait(false);
        if (catalogTask is null)
        {
            return detail;
        }
        var actions = await DetailActions.ForRecordAsync(_catalog, _session.BaseUrl, catalogTask, listing, id, detail,
            RestoredMode.Quiet(Restored, EnvironmentKind), ct).ConfigureAwait(false);
        return actions.Count == 0 ? detail : detail with { Actions = actions };
    }

    public Task<Section> MoreAsync(string listing, string id, string section, string after, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        return Places.MoreAsync(this, listing, id, section, after, ct);
    }

    public async Task<IReadOnlyList<HistoryItem>> HistoryAsync(Guid id, CancellationToken ct)
    {
        var versionsTask = ReadPagesAsync($"api/authoring/v1/entries/{id}/versions", 500, VersionItem, ct);
        var eventsTask = ReadPagesAsync($"api/authoring/v1/entries/{id}/events", 500, EventItem, ct);
        await Task.WhenAll(versionsTask, eventsTask).ConfigureAwait(false);
        return [.. (await versionsTask.ConfigureAwait(false)).Concat(await eventsTask.ConfigureAwait(false)).OrderByDescending(i => i.At)];
    }

    private async Task<List<T>> ReadPagesAsync<T>(string path, int max, Func<JsonElement, T> parse, CancellationToken ct)
    {
        var result = new List<T>();
        string? cursor = null;
        while (result.Count < max)
        {
            var limit = Math.Min(100, max - result.Count);
            var url = path + $"?limit={limit}" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            using var doc = await _session.GetJsonAsync(url, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                break;
            }
            foreach (var item in items.EnumerateArray())
            {
                if (result.Count >= max)
                {
                    break;
                }
                result.Add(parse(item));
            }
            cursor = root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            if (string.IsNullOrEmpty(cursor))
            {
                break;
            }
        }
        return result;
    }

    private static HistoryItem VersionItem(JsonElement item)
    {
        var version = item.TryGetProperty("number", out var number) && number.TryGetInt32(out var n)
            ? n.ToString(CultureInfo.InvariantCulture)
            : null;
        var at = ToOffset(JsonValues.Ticks(item, "createdAt"));
        var (by, agent) = ActorOf(item);
        var kind = JsonValues.String(item, "kind");
        var reason = JsonValues.String(item, "reason");
        var note = JsonValues.String(item, "note");
        var what = kind == "published" ? "Published" : reason switch
        {
            "save" => "Saved",
            "autosave" => "Autosave",
            "review" => "Review",
            "discard" => "Discarded",
            _ => "Checkpoint",
        };
        if (!string.IsNullOrEmpty(note))
        {
            what += $": {note}";
        }
        return new HistoryItem(version, at, by, agent, what);
    }

    private static HistoryItem EventItem(JsonElement item)
    {
        var at = ToOffset(JsonValues.Ticks(item, "at"));
        var (by, agent) = ActorOf(item);
        var type = JsonValues.String(item, "type") ?? "";
        var what = type switch
        {
            "entry.created" => "Created",
            "entry.draftSaved" => "Draft saved",
            "entry.variantCreated" => "Language added",
            "entry.published" => "Published",
            "entry.unpublished" => "Unpublished",
            "entry.deleted" => "Deleted",
            "entry.restored" => "Restored",
            "entry.draftRebased" => "Draft updated by a publish",
            "entry.moved" => "Moved",
            "entry.checkpointSaved" => "Version saved",
            "entry.draftDiscarded" => "Draft discarded",
            "draft.leaseTakenOver" => "Editing taken over",
            "changeset.entryAdded" => "Added to a changeset",
            "changeset.entryRemoved" => "Removed from a changeset",
            "changeset.changeAdded" => "Change recorded in a changeset",
            "changeset.published" => "Changeset published",
            _ => type,
        };
        return new HistoryItem(null, at, by, agent, what);
    }

    private static DateTimeOffset ToOffset(long ticks) =>
        ticks == 0 ? DateTimeOffset.UnixEpoch : new DateTimeOffset(ticks, TimeSpan.Zero);

    private static (string? By, bool Agent) ActorOf(JsonElement item)
    {
        if (!item.TryGetProperty("actor", out var actor) || actor.ValueKind != JsonValueKind.Object)
        {
            return (null, false);
        }
        var by = JsonValues.String(actor, "name") ?? JsonValues.String(actor, "id");
        var kind = JsonValues.String(actor, "kind");
        var client = JsonValues.String(actor, "client");
        var agent = kind == "service" || (client is not null
            && !client.Equals("aronia-cli", StringComparison.OrdinalIgnoreCase)
            && !client.Equals(HostSession.Product, StringComparison.OrdinalIgnoreCase));
        return (by, agent);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        List<EntryTable> tables;
        lock (_tableLock)
        {
            tables = [.. _tables.Values];
            _tables.Clear();
        }
        foreach (var table in tables)
        {
            table.Dispose();
        }
        _session.Dispose();
    }
}
