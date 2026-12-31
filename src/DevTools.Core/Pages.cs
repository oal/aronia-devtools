namespace Aronia.DevTools.Core;

// The page tree: sites at the top, each site's pages a branch at a time (docs/plan.md, step 6).

/// <summary>
/// A page in a site's tree. <see cref="Status"/> is the host's word for it: <c>published</c>, <c>changed</c>,
/// <c>unpublished</c> or <c>scheduled</c>. <see cref="HasChildren"/> is whether a branch below it can be read.
/// </summary>
public sealed record PageNode(Guid Id, string? Title, string Type, string Status, bool HasChildren)
{
    /// <summary>Whether the page is not live: never published, or taken down.</summary>
    public bool Unpublished => Status is "unpublished" or "draft";

    /// <summary>The host's status, under the other word the contract uses for it.</summary>
    public string State => Status;

    /// <summary>The page's address in the view it was read in, when the host gives one.</summary>
    public string? Url { get; init; }

    /// <summary>The language the title and status were read in, when the host gives one.</summary>
    public string? Locale { get; init; }
}

/// <summary>One page of a branch, in tree order, and the cursor for the pages after it. <see cref="Next"/> is null at the end.</summary>
public sealed record PageBranch(IReadOnlyList<PageNode> Pages, string? Next)
{
    /// <summary>The site the branch belongs to.</summary>
    public string? Site { get; init; }

    /// <summary>The changeset the branch was read through, or null for the shared drafts.</summary>
    public Guid? Changeset { get; init; }

    /// <summary>The pages, under the name the host's answer uses.</summary>
    public IReadOnlyList<PageNode> Items => Pages;
}
