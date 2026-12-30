namespace Aronia.DevTools.Host;

internal sealed record SchemaFieldInfo(string Key, string Kind, bool Localized, bool Required, string? Enum);

internal sealed record SchemaTypeInfo(string Key, string Label, string Kind, string? Description, string? TitleField, IReadOnlyList<SchemaFieldInfo> Fields);

internal sealed record MetaInfo(string Version, string Environment, string Actor,
    IReadOnlyList<string>? Permissions = null, IReadOnlyList<string>? Scopes = null);

/// <summary>One row as entries.find summarises it, kept apart from the JSON document it came from.</summary>
internal sealed record RowSummary(Guid Id, string Title, string Status, string? UpdatedBy, string? Site, string? Url, string Locales, long UpdatedTicks);
