using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Finds entries by an address, an id or words.</summary>
internal static class EntrySearch
{
    /// <summary>The longest q the host takes.</summary>
    public const int MaxQuery = 200;

    /// <summary>Matches per page.</summary>
    public const int PageSize = 20;

    public static async Task<FoundEntries> FindAsync(Workspace workspace, string text, string? type, string? after, CancellationToken ct)
    {
        text = text?.Trim() ?? "";
        type = string.IsNullOrWhiteSpace(type) ? null : type.Trim();
        if (text.Length == 0)
        {
            return new FoundEntries([], null);
        }
        if (IsAddress(workspace, text))
        {
            return await FindAddressAsync(workspace, text, type, ct).ConfigureAwait(false);
        }
        return await SearchAsync(workspace, text, type, after, ct).ConfigureAwait(false);
    }

    private static bool IsAddress(Workspace workspace, string text) =>
        Guid.TryParse(text, out _)
        || IsIdReference(text)
        || text.StartsWith('/')
        || IsFullUrl(text)
        || IsSitePath(workspace, text);

    private static bool IsFullUrl(string text) =>
        text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <c>id:locale</c> or <c>id@version</c>, as <c>EntryRef</c> reads them. Nothing else with a colon is a reference:
    /// paths are handled separately.
    /// </summary>
    private static bool IsIdReference(string text)
    {
        var at = text.IndexOf('@');
        if (at > 0)
        {
            return Guid.TryParse(text[..at], out _) && Guid.TryParse(text[(at + 1)..], out _);
        }
        var colon = text.IndexOf(':');
        return colon > 0 && Guid.TryParse(text[..colon], out _) && text.Length > colon + 1;
    }

    /// <summary>
    /// <c>site:/path</c> or <c>site:locale:/path</c>, only for a site this workspace knows. Any other word before
    /// <c>:/</c> is searched for as words.
    /// </summary>
    private static bool IsSitePath(Workspace workspace, string text)
    {
        var colon = text.IndexOf(":/", StringComparison.Ordinal);
        if (colon <= 0 || text.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var head = text[..colon].Split(':');
        if (head.Length is < 1 or > 2 || !head.All(Name) || !Name(head[0]))
        {
            return false;
        }
        foreach (var site in workspace.Sites)
        {
            if (string.Equals(site.Id, head[0], StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool Name(string part) => part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static async Task<FoundEntries> FindAddressAsync(Workspace workspace, string text, string? type, CancellationToken ct)
    {
        var fullUrl = IsFullUrl(text);
        try
        {
            return new FoundEntries(Filter(await ReadAddressAsync(workspace, text, ct).ConfigureAwait(false), type), null);
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotFound)
        {
            // A path no page is published at, or a ref the host no longer has.
            return new FoundEntries([], null);
        }
        catch (DevToolsException e) when (fullUrl && IsBadRef(e))
        {
            // The host has no site at this address. It is not asked over the network; it is only a reference we looked for.
            throw new DevToolsException(Failure.NotFound, "No entry has this address.", null, e);
        }
        catch (DevToolsException e) when (text.StartsWith('/') && IsBadRef(e))
        {
            // A bare path that is a page on several sites: ask each site once and give them all.
            var entries = new List<FoundEntry>();
            foreach (var site in workspace.Sites)
            {
                try
                {
                    entries.AddRange(await ReadAddressAsync(workspace, $"{site.Id}:{text}", ct).ConfigureAwait(false));
                }
                catch (DevToolsException siteError) when (siteError.Failure == Failure.NotFound || IsBadRef(siteError))
                {
                    // This site has no one page at that path.
                }
            }
            return new FoundEntries(Filter(entries, type), null);
        }
    }

    private static bool IsBadRef(DevToolsException e) =>
        e.Failure == Failure.Refused && e.InnerException is HostStatusException { Status: 400 } problem
        && (string.Equals(problem.Reason, "badRef", StringComparison.OrdinalIgnoreCase)
            || string.Equals(problem.Code, "badRef", StringComparison.OrdinalIgnoreCase)
            || e.Message.Contains("several sites", StringComparison.OrdinalIgnoreCase)
            || e.Message.Contains("several locales", StringComparison.OrdinalIgnoreCase));

    private static async Task<List<FoundEntry>> ReadAddressAsync(Workspace workspace, string reference, CancellationToken ct)
    {
        var path = $"api/authoring/v1/entries/{Uri.EscapeDataString(reference)}";
        using var doc = await workspace.Session.GetJsonAsync(path, RequestPriority.Person, ct).ConfigureAwait(false);
        return ParseEntry(doc.RootElement) is { } found ? [found] : [];
    }

    private static FoundEntry? ParseEntry(JsonElement root)
    {
        if (JsonValues.GuidOf(root, "id") is not { } id)
        {
            return null;
        }
        var type = JsonValues.String(root, "type") ?? "";
        var locale = JsonValues.String(root, "locale");
        var sys = root.TryGetProperty("sys", out var sysElement) && sysElement.ValueKind == JsonValueKind.Object ? sysElement : default;
        var title = JsonValues.String(sys, "title");
        var scheduled = sys.ValueKind == JsonValueKind.Object
            && sys.TryGetProperty("scheduledAt", out var at)
            && at.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        var status = EntryTable.StatusOf(JsonValues.String(sys, "status"), scheduled);
        var url = JsonValues.String(sys, "url");
        return new FoundEntry(new EntryRef(id, type, title), locale, status, url, null);
    }

    private static async Task<FoundEntries> SearchAsync(Workspace workspace, string text, string? type, string? after, CancellationToken ct)
    {
        var q = CutQuery(text);
        var path = $"api/authoring/v1/entries/search?q={Uri.EscapeDataString(q)}";
        if (type is not null)
        {
            path += $"&type={Uri.EscapeDataString(type)}";
        }
        path += $"&limit={PageSize}";
        if (!string.IsNullOrEmpty(after))
        {
            path += $"&cursor={Uri.EscapeDataString(after)}";
        }
        using var doc = await workspace.Session.GetJsonAsync(path, RequestPriority.Person, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var entries = new List<FoundEntry>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (ParseHit(item) is { } hit)
                {
                    entries.Add(hit);
                }
            }
        }
        var next = root.TryGetProperty("next", out var nextElement) && nextElement.ValueKind == JsonValueKind.String ? nextElement.GetString() : null;
        return new FoundEntries(entries, string.IsNullOrEmpty(next) ? null : next);
    }

    private static FoundEntry? ParseHit(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("entry", out var entry)
            || entry.ValueKind != JsonValueKind.Object
            || JsonValues.GuidOf(entry, "id") is not { } id)
        {
            return null;
        }
        var type = JsonValues.String(entry, "type") ?? "";
        var title = JsonValues.String(entry, "title");
        var locale = JsonValues.String(item, "matchedLocale") ?? JsonValues.String(entry, "locale");
        var scheduled = entry.TryGetProperty("scheduledAt", out var at) && at.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        var status = EntryTable.StatusOf(JsonValues.String(entry, "status"), scheduled);
        var url = JsonValues.String(entry, "url");
        string? snippet = null;
        if (item.TryGetProperty("snippet", out var snippetElement) && snippetElement.ValueKind == JsonValueKind.Object)
        {
            snippet = JsonValues.String(snippetElement, "text");
            if (string.IsNullOrEmpty(snippet))
            {
                snippet = null;
            }
        }
        return new FoundEntry(new EntryRef(id, type, title), locale, status, url, snippet);
    }

    private static List<FoundEntry> Filter(IEnumerable<FoundEntry> entries, string? type) =>
        type is null ? [.. entries] : [.. entries.Where(e => string.Equals(e.Entry.Type, type, StringComparison.OrdinalIgnoreCase))];

    /// <summary>Cuts q to the host's limit without splitting a surrogate pair.</summary>
    public static string CutQuery(string text)
    {
        if (text.Length <= MaxQuery)
        {
            return text;
        }
        var length = MaxQuery;
        if (char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }
        return text[..length];
    }
}
