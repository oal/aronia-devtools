using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>The listings this host has and the dispatch to each one's reader.</summary>
internal static class Places
{
    public static IReadOnlyList<Listing> ListingsFor(IReadOnlyList<string>? permissions, IReadOnlyList<string>? scopes,
        IReadOnlyList<string>? operations = null)
    {
        var list = new List<Listing>(7);
        // In the order to show them: changesets, schema, jobs, handlers, webhooks, redirects, sync.
        if (Allows(permissions, "content.read"))
        {
            list.Add(ChangesetListing.Info);
        }
        if (Allows(permissions, "content.read"))
        {
            list.Add(SchemaListing.Info);
        }
        if (AllowsAdmin(permissions, scopes, "jobs.run"))
        {
            list.Add(JobListing.Info);
        }
        if (AllowsAdmin(permissions, scopes, "handlers.manage"))
        {
            list.Add(HandlerListing.Info);
        }
        if (AllowsAdmin(permissions, scopes, "webhooks.manage"))
        {
            list.Add(WebhookListing.Info);
        }
        if (Allows(permissions, "content.read"))
        {
            list.Add(RedirectListing.Info);
        }
        if (Allows(permissions, "content.read")
            && operations is not null && operations.Contains("sync.sources", StringComparer.Ordinal))
        {
            list.Add(SyncListing.Info);
        }
        return list;
    }

    /// <summary>
    /// Whether the person may read this. Meta's permissions decide it; a host that doesn't send them (or sends none)
    /// leaves it to the host, whose refusal is then shown.
    /// </summary>
    public static bool Allows(IReadOnlyList<string>? permissions, string permission) =>
        permissions is null || permissions.Count == 0
        || permissions.Contains("*", StringComparer.Ordinal)
        || permissions.Contains(permission, StringComparer.Ordinal);

    /// <summary>
    /// Jobs, handlers and webhooks need the admin scope. When the sign-in doesn't carry it, they stay in the list so
    /// that opening one explains how to sign in with admin rights; a person who has the scope but not the role's
    /// permission is left out, since no sign-in would give them more.
    /// </summary>
    private static bool AllowsAdmin(IReadOnlyList<string>? permissions, IReadOnlyList<string>? scopes, string permission)
    {
        if (Allows(permissions, permission))
        {
            return true;
        }
        if (scopes is null || scopes.Count == 0)
        {
            return true;
        }
        return !scopes.Contains("*", StringComparer.Ordinal) && !scopes.Contains("admin", StringComparer.Ordinal);
    }

    public static Task<RecordList> ListAsync(Workspace workspace, string listing, string? after, CancellationToken ct) => listing switch
    {
        "changesets" => ChangesetListing.ListAsync(workspace, after, ct),
        "schema" => SchemaListing.ListAsync(workspace, ct),
        "jobs" => JobListing.ListAsync(workspace, ct),
        "handlers" => HandlerListing.ListAsync(workspace, ct),
        "webhooks" => WebhookListing.ListAsync(workspace, ct),
        "redirects" => RedirectListing.ListAsync(workspace, after, ct),
        "sync" => SyncListing.ListAsync(workspace, ct),
        _ => throw new DevToolsException(Failure.NotFound, $"There is no listing '{listing}'."),
    };

    public static Task<RecordDetail> RecordAsync(Workspace workspace, string listing, string id, CancellationToken ct) => listing switch
    {
        "changesets" => ChangesetListing.RecordAsync(workspace, id, ct),
        "schema" => SchemaListing.RecordAsync(workspace, id, ct),
        "jobs" => JobListing.RecordAsync(workspace, id, ct),
        "handlers" => HandlerListing.RecordAsync(workspace, id, ct),
        "webhooks" => WebhookListing.RecordAsync(workspace, id, ct),
        "redirects" => throw new DevToolsException(Failure.NotFound, $"There is no record '{id}' in 'redirects'."),
        "sync" => SyncListing.RecordAsync(workspace, id, ct),
        _ => throw new DevToolsException(Failure.NotFound, $"There is no listing '{listing}'."),
    };

    public static Task<Section> MoreAsync(Workspace workspace, string listing, string id, string section, string after, CancellationToken ct)
    {
        if (listing != "changesets")
        {
            if (listing is "schema" or "jobs" or "handlers" or "webhooks" or "redirects" or "sync")
            {
                throw new DevToolsException(Failure.NotFound, $"There is no more of section '{section}' in '{listing}'.");
            }
            throw new DevToolsException(Failure.NotFound, $"There is no listing '{listing}'.");
        }
        if (section == "diff")
        {
            return ChangesetListing.MoreAsync(workspace, id, after, ct);
        }
        throw new DevToolsException(Failure.NotFound, $"There is no more of section '{section}' in a changeset.");
    }
}
