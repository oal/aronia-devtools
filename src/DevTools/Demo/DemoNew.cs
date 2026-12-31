using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <summary>New entries and languages on the made-up hosts, by the rules of the real ones. They are in the changeset only, as long as the app is open.</summary>
public static class DemoNew
{
    private static string? Text(JsonElement of, string key) => of.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static JsonElement? Fields(JsonElement input) => input.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object ? fields : null;
    private static DevToolsException No(string why, string? pointer = null) => new(Failure.Refused, why) { Errors = pointer is null ? [] : [new InputError(pointer, why)] };

    /// <summary>Throws what the host would refuse.</summary>
    public static void Check(string operation, JsonElement input, DemoContent content, DemoChangesets changesets)
    {
        if (operation is not ("entries.create" or "entries.addLocale") || !Guid.TryParse(Text(input, "changeset"), out var changeset)) { return; }
        if (changesets.Get(changeset) is { State: not "open" } ended) { throw No($"{ended.Title} is {ended.State}, so nothing can be written in it."); }
        DemoType type;
        if (operation == "entries.create")
        {
            type = content.Types.FirstOrDefault(t => t.Key == Text(input, "type")) ?? throw No($"There is no content type '{Text(input, "type")}'.", "/type");
            if (type.New.WhyNot is { } why) { throw No(why); }
            if (type.New.Sites.Count > 1 && Text(input, "site") is null) { throw No("Pages belong to a site, and this host has more than one."); }
            if (type.New.ParentRequired && Text(input, "parent") is null) { throw No("A parent of an allowed type is required", "/parent"); }
            if (type.Key == "menu" && (Fields(input) is not { } menu || string.IsNullOrWhiteSpace(Text(menu, "key")))) { throw No("Required to create the entry", "/fields/key"); }
        }
        else
        {
            var (id, language) = (Guid.Parse(Text(input, "entry")!), Text(input, "locale")!);
            (type, var row) = content.Find(id);
            if (changesets.View(changeset).FromSharedDraft(type, row)) { throw No("The changeset has no draft of this entry", "/entry"); }
            if (Has(content, changesets, changeset, id).Contains(language)) { throw No($"The entry already has a '{language}' variant.", "/locale"); }
        }
        foreach (var field in Fields(input)?.EnumerateObject() ?? default)
        {
            var info = type.Info.Fields.FirstOrDefault(f => f.Key == field.Name) ?? throw No($"'{type.Key}' has no field '{field.Name}'", $"/set/{field.Name}");
            if (info.Kind == "text" && field.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) { throw No($"'{field.Name}' must be a string", $"/fields/{field.Name}"); }
            if (info.Kind == "date" && field.Value.ValueKind == JsonValueKind.String && !DateOnly.TryParseExact(field.Value.GetString(), "yyyy-MM-dd", out _)) { throw No($"'{field.Name}' must be a date such as 2027-03-01", $"/fields/{field.Name}"); }
        }
    }

    private static IReadOnlyList<string> Has(DemoContent content, DemoChangesets changesets, Guid changeset, Guid id) => changesets.View(changeset).Languages(id, content.Detail(id, null).Locales);

    /// <summary>What it can't be published without, or like this.</summary>
    public static IEnumerable<(string Path, string Message)> Warnings(JsonElement input, DemoType type, bool language)
    {
        if (language && Text(input, "from") is not null) { yield break; }
        foreach (var field in type.Info.Fields.Where(f => f.Required && (!language || f.Localized)))
        {
            var text = Fields(input) is { } fields ? Text(fields, field.Key) : null;
            if (string.IsNullOrEmpty(text)) { yield return ($"/fields/{field.Key}", $"'{field.Key}' is required to publish"); }
            else if (text.Length > 120) { yield return ($"/fields/{field.Key}", $"'{field.Key}' is {text.Length} characters; the maximum is 120 (enforced when publishing)"); }
        }
    }

    /// <summary>Carries it out. Null when it goes into the shared draft, which the made-up hosts don't change.</summary>
    /// <returns>The entry.</returns>
    public static Guid? Make(string operation, JsonElement input, DemoContent content, DemoChangesets changesets)
    {
        if (!Guid.TryParse(Text(input, "changeset"), out var changeset)) { return null; }
        var (view, fields) = (changesets.View(changeset), Fields(input) is { } given ? JsonNode.Parse(given.GetRawText())!.AsObject() : []);
        if (operation == "entries.create")
        {
            var type = content[Text(input, "type")!];
            foreach (var key in type.New.Starts) { if (!fields.ContainsKey(key)) { fields[key] = new JsonObject { ["markdown"] = "## Overview\n\nStart with what the reader will learn." }; } }
            var row = type.Make();
            view.Make(type, row, Text(input, "locale") ?? "en", fields);
            return type.Id(row);
        }
        var id = Guid.Parse(Text(input, "entry")!);
        var (of, at) = content.Find(id);
        if (Text(input, "from") is { } from)
        {
            var source = view.Of(of, at, content.Detail(id, from), from);
            foreach (var field in of.Info.Fields.Where(f => f.Localized && !fields.ContainsKey(f.Key))) { fields[field.Key] = JsonNode.Parse(source.Fields.First(f => f.Key == field.Key).Raw ?? "null"); }
        }
        view.AddLanguage(id, Has(content, changesets, changeset, id), Text(input, "locale")!, fields);
        return id;
    }
}
