using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Finds entries by an address, an id or words.</summary>
internal static class EntrySearch
{
    public static Task<FoundEntries> FindAsync(Workspace workspace, string text, string? type, string? after, CancellationToken ct) =>
        Task.FromException<FoundEntries>(new DevToolsException(Failure.Unexpected, $"Finding entries in {workspace.Environment.Name} isn't there yet."));
}
