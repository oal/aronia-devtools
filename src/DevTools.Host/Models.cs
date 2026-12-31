namespace Aronia.DevTools.Host;

internal sealed record SchemaFieldInfo(string Key, string Kind, bool Localized, bool Required, string? Enum = null,
    string? Format = null, IReadOnlyList<string>? Targets = null, string? ItemKind = null, string? ItemEnum = null,
    string? ItemFormat = null, bool ReadOnly = false, bool Retired = false, bool Computed = false);

internal sealed record SchemaTypeInfo(string Key, string Label, string Kind, string? Description, string? TitleField, IReadOnlyList<SchemaFieldInfo> Fields, string? AssetKind = null)
{
    public Core.NewEntry New { get; init; } = new([], []);
}

internal sealed record MetaInfo(string Version, string Environment, string Actor,
    IReadOnlyList<string>? Permissions = null, IReadOnlyList<string>? Scopes = null, string? ActorId = null, string? ActorName = null,
    bool Restored = false);

/// <summary>One row as entries.find summarises it, kept apart from the JSON document it came from.</summary>
/// <param name="EditedTicks">The last edit in the layer that was read. <paramref name="UpdatedTicks"/> doesn't move when a changeset's draft does.</param>
/// <param name="Shared">Whether it tells of the shared draft, in a changeset's view that has nothing of the entry.</param>
internal sealed record RowSummary(Guid Id, string Title, string Status, string? UpdatedBy, string? Site, string? Url, string Locales, long UpdatedTicks,
    long EditedTicks, bool Shared);
