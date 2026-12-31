namespace Aronia.DevTools.Core;

/// <summary>
/// An environment to push from, signed in. It is only read. Whoever opened it keeps it open as long as a review that came from it may be run, and then disposes of it,
/// which also removes the files that were fetched from it.
/// </summary>
public interface ISource : IDisposable
{
    EnvironmentRef Environment { get; }
}

/// <summary>What a person chose for a push after an earlier review. Each choice makes a new review.</summary>
/// <param name="Theirs">Takes the source's version of the entries that were changed here too ("Take local's version"). Offered by <see cref="PushReview.CanTakeTheirs"/>.</param>
/// <param name="Reset">Reads the source from the start ("Send everything again"). Offered by <see cref="PushReview.CanSendAll"/> and <see cref="DevToolsException.SendAllAgain"/>.</param>
public sealed record PushChoice(bool Theirs = false, bool Reset = false);

/// <summary>
/// What the review of a push says beside <see cref="Review.Preview"/>, which has the sections <see cref="LeftOut"/>, <see cref="Entries"/> and <see cref="Files"/> in that
/// order, each only when it has rows. A name that a host gave stands only in cells and facts. The sentences use the names of <see cref="EnvironmentRef"/>.
/// </summary>
/// <param name="From">The environment that is read. <see cref="Review.Environment"/> is the one that is written to.</param>
/// <param name="FromKind">What the source says it is.</param>
public sealed record PushReview(EnvironmentRef From, string FromKind, PushChoice Choice)
{
    public const string LeftOut = "leftOut", Entries = "entries", Files = "files";

    /// <summary>How many entries were read at the source, those that are left out included.</summary>
    public int Read { get; init; }

    /// <summary>Whether that is all there is. Otherwise the rest is read and sent under the same review.</summary>
    public bool ReadAll { get; init; }

    /// <summary>How many entries of the first page are left out because they were changed here or can't be written here. Later pages can't be tried.</summary>
    public int NotSent { get; init; }

    /// <summary>The files of the first page that aren't here, and their size.</summary>
    public int MissingFiles { get; init; }
    public long MissingBytes { get; init; }

    /// <summary>Whether it is published at the end, as far as is known. Otherwise it waits until someone approves it. <see cref="Ending"/> says it in words, with what isn't certain.</summary>
    public bool Publishes { get; init; }

    /// <summary>What comes at the end, as a sentence: published at once, or waiting for approval, and why. Empty when there is nothing to do.</summary>
    public string Ending { get; init; } = "";

    /// <summary>Whether a changeset from an earlier push already waits for approval. <see cref="Review.NothingToDo"/> says so, and the preview has the page to approve it on.</summary>
    public bool Waits { get; init; }

    public bool CanTakeTheirs { get; init; }
    public bool CanSendAll { get; init; }
}

public static class Push
{
    /// <summary>The environments to choose between as the other side of a push: those of the same project, or all of them when the open one has none. Never one at the same address.</summary>
    public static IReadOnlyList<EnvironmentRef> Others(IReadOnlyList<EnvironmentRef> all, EnvironmentRef open) =>
        [.. all.Where(e => (open.Project is null || e.Project == open.Project) && !SameHost(e.Url, open.Url))];

    /// <summary>
    /// Whether two addresses surely are the same host. Two that differ may still lead to one database, which the check finds out by asking both who they are.
    /// </summary>
    public static bool SameHost(Uri one, Uri other) =>
        one.Port == other.Port && (Local(one) && Local(other) || string.Equals(Name(one), Name(other), StringComparison.OrdinalIgnoreCase))
        && string.Equals(one.AbsolutePath.TrimEnd('/'), other.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static string Name(Uri url) => url.IdnHost.TrimEnd('.');
    private static bool Local(Uri url) => url.IsLoopback || Name(url) is "localhost" or "0.0.0.0" || Name(url).EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
}
