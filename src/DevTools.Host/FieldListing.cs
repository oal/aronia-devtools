using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>The contract's description of a schema field, shared by the workspace's types and each table's type.</summary>
internal static class FieldListing
{
    public static IReadOnlyList<FieldInfo> Info(IReadOnlyList<SchemaFieldInfo> fields, IReadOnlyDictionary<string, string[]> enums) =>
        [.. fields.Select(field => Info(field, enums))];

    public static FieldInfo Info(SchemaFieldInfo field, IReadOnlyDictionary<string, string[]> enums) => new(field.Key, field.Kind, field.Localized, field.Required)
    {
        Editor = FieldValues.EditorOf(field.Kind, field.ItemKind, field.Kind == "list" ? field.ItemFormat : field.Format),
        Many = field.Kind is "list" or "refs",
        ItemKind = field.Kind == "list" ? field.ItemKind : null,
        Targets = field.Targets ?? [],
        Choices = Choices(field.Kind == "enum" ? field.Enum : field.Kind == "list" ? field.ItemEnum : null, enums),
        ReadOnly = FieldValues.ReadOnlyReason(field.Kind, field.Computed, field.Retired, field.ReadOnly),
    };

    private static IReadOnlyList<Choice> Choices(string? enumName, IReadOnlyDictionary<string, string[]> enums)
    {
        if (enumName is null || !enums.TryGetValue(enumName, out var values) || values.Length == 0)
        {
            return [];
        }
        return [.. values.Select(value => new Choice(value, JsonEdit.Text(value).GetRawText()))];
    }
}
