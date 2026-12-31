using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>What the schema says that a new entry needs. The host checks it all again, so this only spares the person a refusal.</summary>
internal static class NewEntries
{
    public static NewEntry Of(JsonElement type, JsonElement manifest)
    {
        var allowed = Strings(type, "allowedSites");
        var scoped = JsonValues.String(type, "kind") == "page" || JsonValues.Bool(type, "singleton") || JsonValues.Bool(type, "redirects");
        var parents = InTree(type) ? Items(manifest, "types").Where(parent => Takes(parent, type)).Select(parent => JsonValues.String(parent, "key")!).ToList() : [];
        return new(allowed ?? (scoped ? [.. Items(manifest, "sites").Select(s => JsonValues.String(s, "id")).OfType<string>()] : []), parents)
        {
            ParentRequired = InTree(type) && Strings(type, "parentTypes") is not null,
            Starts = type.TryGetProperty("startingContent", out var start) && start.ValueKind == JsonValueKind.Object ? [.. start.EnumerateObject().Select(p => p.Name)] : [],
            WhyNot = JsonValues.Bool(type, "retired") ? "This type is retired, so no new entries of it are made."
                : JsonValues.String(type, "kind") == "asset" ? "A new entry of this type starts with its file, and not with a form." : null,
        };
    }

    private static bool InTree(JsonElement type) => type.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.Object && JsonValues.Bool(route, "tree");

    private static bool Takes(JsonElement parent, JsonElement child) => JsonValues.String(parent, "key") is { } key && InTree(parent) && !JsonValues.Bool(parent, "leaf")
        && Strings(parent, "childTypes")?.Contains(JsonValues.String(child, "key")!) != false && Strings(child, "parentTypes")?.Contains(key) != false;

    private static IEnumerable<JsonElement> Items(JsonElement of, string name) => of.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object) : [];

    /// <summary>A list of names, or null when the schema doesn't limit it.</summary>
    private static List<string>? Strings(JsonElement of, string name) =>
        of.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!)] : null;
}
