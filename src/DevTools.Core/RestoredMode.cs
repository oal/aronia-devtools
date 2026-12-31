namespace Aronia.DevTools.Core;

/// <summary>What a host leaves undone while its database is a restored copy that nobody has adopted.</summary>
public static class RestoredMode
{
    /// <summary>Whether jobs, webhooks, email and pulls are off. A production host keeps them on, since a restore there is a recovery.</summary>
    /// <param name="kind">As <see cref="IWorkspace.EnvironmentKind"/>.</param>
    public static bool Quiet(bool restored, string kind) => restored && kind != "production";

    /// <summary>Why the operation can't be run while the host is quiet, as a sentence, or null when it can. The host refuses these too.</summary>
    public static string? Off(string operation, bool quiet) => !quiet ? null : operation switch
    {
        SyncPull.Name => "Pulling is off until the database is adopted.",
        FetchFiles.Name => "Fetching files is off until the database is adopted.",
        _ => null,
    };

    /// <summary>Why a restored database can't take part in a push, or null when it can. Also a production host's: it has the id of the database it came from.</summary>
    public static string? NoPush(bool restored) => restored ? "Pushing is off until the database is adopted." : null;
}
