using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// The environment that a push comes from: its status, its published changes and its files. It makes its own <see cref="HostSession"/> on a handler that lets nothing
/// but a GET through, so neither a mistake here nor a retry can change anything there. Only renewing the sign-in posts, to the host that gave it, as for every environment.
/// </summary>
internal sealed class SourceFeed : ISource
{
    /// <summary>The longest page that is read. Aronia takes one of 30 MB unless its configuration says more.</summary>
    public const int MostPageBytes = 64 * 1024 * 1024;
    private const int MostStatusBytes = 4 * 1024 * 1024;
    private const int MostErrorBytes = 1024 * 1024;
    private const int EntriesPerPage = 100;
    private const string FolderName = "aronia-devtools-push-";
    private static readonly TimeSpan LeftOver = TimeSpan.FromDays(1);

    private readonly HostSession _session;
    private readonly int _mostPageBytes;
    private readonly Lock _lock = new();
    private string? _folder;
    private bool _closed;

    public SourceFeed(EnvironmentRef environment, string? token, bool agent, HttpMessageHandler handler, Func<string, CancellationToken, Task<string?>>? refresh = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? timeout = null, int mostPageBytes = MostPageBytes)
    {
        (Environment, _mostPageBytes) = (environment, mostPageBytes);
        _session = new HostSession(environment.Url, token, agent, new OnlyGet(handler), refresh, delay, timeout);
    }

    public EnvironmentRef Environment { get; }

    /// <summary>Who the source says it is, for <see cref="Identity.Of"/>.</summary>
    public async Task<Identity> StatusAsync(CancellationToken ct)
    {
        using var body = await ReadAsync("status", [], MostStatusBytes, ct).ConfigureAwait(false);
        using var json = Parse(body.GetBuffer().AsMemory(0, (int)body.Length));
        return Identity.Of(json.RootElement);
    }

    /// <summary>A page of the changes after a cursor, or from the start, as the whole body of the call that sends it.</summary>
    /// <param name="reset">Whether the target is to take it although it doesn't go on from the place it has come to.</param>
    public async Task<PushPage> PageAsync(string? since, bool theirs, bool reset, Func<string, string?> titleField, CancellationToken ct)
    {
        try
        {
            var query = $"sync/changes?limit={EntriesPerPage}{(since is null ? "" : "&since=" + Uri.EscapeDataString(since))}";
            var start = "{\"changes\":"u8.ToArray();
            using var body = await ReadAsync(query, start, _mostPageBytes, ct).ConfigureAwait(false);
            using var json = Parse(body.GetBuffer().AsMemory(start.Length, (int)body.Length - start.Length));
            var page = PushPage.Of(json.RootElement, since, titleField);
            body.Write(theirs ? ",\"theirs\":true"u8 : default);
            body.Write(reset ? ",\"reset\":true"u8 : default);
            body.Write("}"u8);
            return page with { Body = body.ToArray() };
        }
        catch (DevToolsException e) when (e.InnerException is HostStatusException { Reason: "badCursor" })
        {
            throw new DevToolsException(Failure.Refused, $"{Environment.Name} doesn't know the place that the last push came to. It may have been reset, or its address leads to another database now.",
                "Send everything again to start over.") { AtSource = true, SendAllAgain = true };
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException && e is not ObjectDisposedException)
        {
            throw NotAPage(e.Message);
        }
    }

    /// <summary>
    /// Fetches a file into a folder that only this person can read. Its size and its SHA-256 are checked while it comes, so that nothing of another file is ever sent on.
    /// </summary>
    public async Task<(string Path, FileToSend File)> FileAsync(PushFile file, IProgress<string>? progress, CancellationToken ct)
    {
        // Two pushes from the same source may need the same file at once, and each removes its own.
        var path = Path.Combine(Folder(), $"{file.Sha256}.{Guid.NewGuid():N}");
        var mediaType = "application/octet-stream";
        try
        {
            // Closing the source removes it also while it is written, which Windows must be told.
            using var kept = SavedFile.Local(() => new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Delete, bufferSize: 0));
            await GetAsync($"uploads/{file.Sha256}/file", async (response, moved, stop) =>
            {
                if (response.Content.Headers.ContentLength is { } length && length != file.Size)
                {
                    throw Another(file);
                }
                // An earlier try may have left a part of it.
                SavedFile.Local(() => { kept.Position = 0; kept.SetLength(0); return true; });
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var steps = new LocalFile.Steps(progress, file.Size, "fetched");
                var from = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
                var buffer = ArrayPool<byte>.Shared.Rent(LocalFile.Block);
                try
                {
                    var total = 0L;
                    while (await from.ReadAtLeastAsync(buffer.AsMemory(0, LocalFile.Block), LocalFile.Block, throwOnEndOfStream: false, stop).ConfigureAwait(false) is > 0 and var count)
                    {
                        moved();
                        if (total == 0)
                        {
                            mediaType = HostFiles.Sniff(buffer.AsSpan(0, Math.Min(count, HostFiles.Head)));
                        }
                        total += count;
                        if (total > file.Size)
                        {
                            throw Another(file);
                        }
                        hash.AppendData(buffer, 0, count);
                        SavedFile.Local(() => { kept.Write(buffer, 0, count); return true; });
                        steps.At(total);
                    }
                    if (total != file.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Sha256)
                    {
                        throw Another(file);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            Remove(path);
            throw;
        }
        return (path, new FileToSend(file.Name, file.Size, mediaType, file.Sha256));
    }

    /// <summary>Removes a fetched file when it has been sent.</summary>
    public static void Remove(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The folder is removed when the source is closed.
        }
    }

    /// <summary>Deletes the files that a crash left, by the name of their folder and only when it is older than a day.</summary>
    public static void DeleteLeftOvers(string root, DateTime now)
    {
        try
        {
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories(FolderName + "*").Where(f => f.LinkTarget is null && now - f.LastWriteTimeUtc > LeftOver))
            {
                try
                {
                    folder.Delete(recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Someone else's, or gone meanwhile.
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next push tries again.
        }
    }

    private DevToolsException Another(PushFile file) => new(Failure.Unexpected, $"The file {file.Sha256[..12]} isn't the one that the content names: its size or its SHA-256 is another.");

    private DevToolsException NotAPage(string why) => new(Failure.NotAronia, $"Reading from {Environment.Name}: the answer isn't a page of changes that this version can send on. {why}") { AtSource = true };

    private DevToolsException Closed() => new(Failure.Refused, $"The connection to {Environment.Name} was closed.") { AtSource = true };

    /// <summary>A push ends when its source is closed, also when nothing more has to be read there.</summary>
    public void ThrowIfClosed()
    {
        lock (_lock)
        {
            if (_closed)
            {
                throw Closed();
            }
        }
    }

    private string Folder()
    {
        lock (_lock)
        {
            if (_closed)
            {
                throw Closed();
            }
            // Only this person can open it.
            return _folder ??= SavedFile.Local(() => Directory.CreateTempSubdirectory(FolderName).FullName);
        }
    }

    private async Task<MemoryStream> ReadAsync(string path, byte[] start, int most, CancellationToken ct)
    {
        var body = new MemoryStream();
        await GetAsync(path, async (response, moved, stop) =>
        {
            var tooLong = new DevToolsException(Failure.Unexpected, $"The answer is longer than {HostFiles.Size(most)}, which is more than one call can send.");
            if (response.Content.Headers.ContentLength > most)
            {
                throw tooLong;
            }
            body.SetLength(0);
            body.Write(start);
            var from = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(LocalFile.Block);
            try
            {
                while (await from.ReadAsync(buffer, stop).ConfigureAwait(false) is > 0 and var count)
                {
                    moved();
                    if (body.Length - start.Length + count > most)
                    {
                        throw tooLong;
                    }
                    body.Write(buffer, 0, count);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }, ct).ConfigureAwait(false);
        return body;
    }

    /// <summary>The only way to ask the source for anything.</summary>
    private async Task GetAsync(string path, Func<HttpResponseMessage, Action, CancellationToken, Task> take, CancellationToken ct)
    {
        try
        {
            await _session.GetFileAsync(new Uri(_session.BaseUrl, CallRequest.Api + path), take, ct).ConfigureAwait(false);
        }
        catch (DevToolsException e)
        {
            // A lost sign-in here isn't one of the environment that is open.
            throw new DevToolsException(e.Failure == Failure.NotSignedIn ? Failure.Refused : e.Failure, $"Reading from {Environment.Name}: {e.Message}",
                e.Failure == Failure.NotSignedIn ? $"Sign in to {Environment.Name} and check again." : e.Hint, e.InnerException) { AtSource = true, SignInAtSource = e.Failure == Failure.NotSignedIn };
        }
        catch (ObjectDisposedException)
        {
            throw Closed();
        }
    }

    /// <summary>
    /// Reads JSON without a name given twice: the target might go by the other one than the review showed.
    /// </summary>
    private JsonDocument Parse(ReadOnlyMemory<byte> body)
    {
        try
        {
            return JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 1_000, AllowDuplicateProperties = false });
        }
        catch (JsonException e)
        {
            throw NotAPage(e.Message);
        }
    }

    public void Dispose()
    {
        string? folder;
        lock (_lock)
        {
            (_closed, folder, _folder) = (true, _folder, null);
        }
        _session.Dispose();
        try
        {
            if (folder is not null)
            {
                Directory.Delete(folder, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // It is in the folder for temporary files, which the system empties.
        }
    }

    /// <summary>Lets nothing but a GET without a body through, and doesn't even open a connection for anything else.</summary>
    internal sealed class OnlyGet(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get || request.Content is not null)
            {
                throw new InvalidOperationException("The source of a push is only read.");
            }
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                try
                {
                    // The session reads an error to its end, however long it is.
                    await response.Content.LoadIntoBufferAsync(MostErrorBytes, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
                {
                    response.Content.Dispose();
                    response.Content = new ByteArrayContent([]);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }
            return response;
        }
    }
}

/// <summary>A database's identity, as <c>system.status</c> has it.</summary>
/// <param name="Id">Null when the host doesn't say.</param>
/// <param name="Restored">Whether it came from another environment and wasn't adopted, or whether that isn't known.</param>
internal sealed record Identity(Guid? Id, string Name, string Kind, bool Restored)
{
    public static Identity Of(JsonElement status)
    {
        try
        {
            if (status.ValueKind == JsonValueKind.Object && status.TryGetProperty("identity", out var identity) && identity.ValueKind == JsonValueKind.Object)
            {
                return new(JsonValues.GuidOf(identity, "id"), PushPage.Shown(JsonValues.String(identity, "name")) ?? "", PushPage.Shown(JsonValues.String(identity, "kind")) ?? "",
                    RecordReader.Bool(identity, "restored") != false || JsonValues.String(status, "restored") != "no");
            }
        }
        catch (InvalidOperationException)
        {
            // Text that isn't valid Unicode: not an answer to go by.
        }
        return new(null, "", "", false);
    }
}

/// <param name="State">What it is at the source: published, not published or deleted.</param>
/// <param name="VisibleTo">Who may see it, in the source's names for them. Null for everyone, as far as the entry itself says.</param>
internal sealed record PushItem(Guid Id, string Type, string? Title, string State, string? VisibleTo);

/// <summary>A file that a page names. The size is what the page says, and holds the fetching to it.</summary>
internal sealed record PushFile(string Sha256, long Size, string Name);

/// <summary>A page of the source's changes: the exact bytes to send, and what is shown and checked of them.</summary>
internal sealed record PushPage(Guid Environment, string EnvironmentJson, string Schema, string? Since, string Next, bool More, bool Scrubbed, IReadOnlyList<PushItem> Items,
    IReadOnlyDictionary<string, PushFile> Files)
{
    // The host reads names without regard to case, and this doesn't. So a page may only have them as Aronia writes them.
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "environment", "id", "name", "kind", "schema", "since", "items", "next", "more", "scrubbed", "entry", "type", "site", "live", "deleted", "parent", "invariant", "variants", "blobs",
        "sha256", "size", "visibility",
    };

    /// <summary>The whole body of the call that sends it.</summary>
    public required byte[] Body { get; init; }

    /// <summary>The body of the call that ends the push, after this page.</summary>
    public byte[] Finish(bool afterIt) => Encoding.UTF8.GetBytes(Stepping.Write(json =>
    {
        var at = afterIt ? Next : Since ?? Next;
        json.WriteStartObject("changes");
        json.WritePropertyName("environment");
        json.WriteRawValue(EnvironmentJson);
        json.WriteString("schema", Schema);
        json.WriteString("since", at);
        json.WriteStartArray("items");
        json.WriteEndArray();
        json.WriteString("next", at);
        json.WriteBoolean("more", false);
        json.WriteEndObject();
        json.WriteBoolean("finish", true);
    }));

    /// <summary>Throws a <see cref="FormatException"/> that says what is wrong.</summary>
    /// <param name="since">The cursor that was asked for, which the target compares with its own.</param>
    public static PushPage Of(JsonElement page, string? since, Func<string, string?> titleField)
    {
        var environment = page.ValueKind == JsonValueKind.Object && page.TryGetProperty("environment", out var known) && known.ValueKind == JsonValueKind.Object ? known : throw Bad("It names no environment.");
        Plain(page);
        Plain(environment);
        if (JsonValues.GuidOf(environment, "id") is not { } id)
        {
            throw Bad("It doesn't say which database it comes from.");
        }
        if (JsonValues.String(page, "schema") is not { Length: > 0 } schema || JsonValues.String(page, "next") is not { Length: > 0 } next
            || !page.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw Bad("It has no items, no schema or no place where the next page starts.");
        }
        if (JsonValues.String(page, "since") != since)
        {
            throw Bad("It starts at another place than the one that was asked for.");
        }
        var files = new Dictionary<string, PushFile>(StringComparer.Ordinal);
        var shown = new List<PushItem>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || JsonValues.GuidOf(item, "entry") is not { } entry || JsonValues.String(item, "type") is not { } type)
            {
                throw Bad("It has an entry without an id or a type.");
            }
            Plain(item);
            foreach (var blob in Stepping.Items(item, "blobs"))
            {
                if (blob.ValueKind != JsonValueKind.Object || JsonValues.String(blob, "sha256") is not { Length: 64 } sha || !sha.All(char.IsAsciiHexDigitLower)
                    || !blob.TryGetProperty("size", out var length) || length.ValueKind != JsonValueKind.Number || !length.TryGetInt64(out var size) || size < 0)
                {
                    throw Bad("It names a file without a SHA-256 or a size.");
                }
                Plain(blob);
                files.TryAdd(sha, new PushFile(sha, size, Shown(JsonValues.String(blob, "name")?.Split('/', '\\')[^1]) ?? sha));
            }
            shown.Add(new PushItem(entry, Shown(type) ?? "", TitleOf(item, titleField(type)),
                JsonValues.Bool(item, "deleted") ? "deleted" : JsonValues.Bool(item, "live") ? "published" : "not published", VisibleTo(item)));
        }
        return new PushPage(id, environment.GetRawText(), schema, since, next, JsonValues.Bool(page, "more"), JsonValues.Bool(page, "scrubbed"), shown, files) { Body = [] };
    }

    /// <summary>Who may see it: one of each group of names, of which the host wants every group. An answer in another shape can't be shown, and so isn't sent.</summary>
    private static string? VisibleTo(JsonElement item)
    {
        if (!item.TryGetProperty("visibility", out var every) || every.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        static List<JsonElement> List(JsonElement of) => of.ValueKind == JsonValueKind.Array && of.GetArrayLength() > 0 ? [.. of.EnumerateArray()] : throw Bad("It says who may see an entry in a way that isn't known.");
        var groups = List(every).ConvertAll(any => List(any).ConvertAll(n => n.ValueKind == JsonValueKind.String && Shown(n.GetString()) is { } name ? name : throw Bad("It says who may see an entry in a way that isn't known.")));
        return string.Join(" and ", groups.Select(g => g.Count > 1 && groups.Count > 1 ? $"({string.Join(" or ", g)})" : string.Join(" or ", g)));
    }

    /// <summary>The title as the values have it: the entry's own, or that of its first language.</summary>
    private static string? TitleOf(JsonElement item, string? field)
    {
        if (field is null)
        {
            return null;
        }
        if (item.TryGetProperty("invariant", out var shared) && Value(shared, field) is { } own)
        {
            return own;
        }
        return item.TryGetProperty("variants", out var variants) && variants.ValueKind == JsonValueKind.Object ? variants.EnumerateObject().Select(v => Value(v.Value, field)).FirstOrDefault(t => t is not null) : null;

        static string? Value(JsonElement values, string field) => values.ValueKind == JsonValueKind.Object ? Shown(JsonValues.String(values, field)) : null;
    }

    /// <summary>A name that a host gave, on one line, without what could turn the text around, and not longer than a name is. Null when nothing is left.</summary>
    public static string? Shown(string? text, int most = 200)
    {
        if (text is null)
        {
            return null;
        }
        var line = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (line.Length >= most)
            {
                line.Append('…');
                break;
            }
            var none = Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
            if (!none)
            {
                line.Append(rune);
            }
            else if (line.Length > 0 && line[^1] != ' ')
            {
                line.Append(' ');
            }
        }
        return line.ToString().Trim() is { Length: > 0 } shown ? shown : null;
    }

    private static void Plain(JsonElement of)
    {
        foreach (var property in of.EnumerateObject())
        {
            if (Names.TryGetValue(property.Name, out var known) && known != property.Name)
            {
                throw Bad($"It writes '{known}' in another way than Aronia does.");
            }
        }
    }

    private static FormatException Bad(string why) => new(why);
}
