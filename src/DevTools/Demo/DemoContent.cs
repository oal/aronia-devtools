using System.Globalization;
using System.Text;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <summary>One field of a made-up type, with a value for each entry.</summary>
public abstract class Values(string key, ColumnKind kind)
{
    public string Key => key;
    public ColumnKind Kind => kind;
    /// <summary>Whether the list of entries has it. Fields come later.</summary>
    public bool Listed { get; init; }
    /// <summary>How many entries have a value. Those that were made since have only what was written.</summary>
    public int Rows { get; set; } = int.MaxValue;
    public abstract string? Text(int row);
    /// <summary>What the grid shows. A host's table has it ready, so making it up must not cost more than that.</summary>
    public virtual string? Line(int row) => Text(row);
    public virtual bool Has(int row) => Text(row) is not null;
    public virtual double Number(int row) => double.NaN;
    public virtual IReadOnlyList<string>? Categories => null;
    public virtual int Category(int row) => -1;
    public virtual IReadOnlyList<EntryRef> Refs(int row) => [];
    public virtual int Compare(int a, int b) => string.Compare(Text(a), Text(b), StringComparison.OrdinalIgnoreCase);
}

public sealed class Texts(string key, ColumnKind kind, Func<int, string?> make, Func<int, string?>? line = null) : Values(key, kind)
{
    public override string? Text(int row) => row < Rows ? make(row) : null;
    public override string? Line(int row) => row < Rows ? (line ?? make)(row) : null;
    public override bool Has(int row) => Line(row) is not null;
}

/// <summary>A field of any kind, with its value as the host sends it.</summary>
public sealed class Exact(FieldInfo info, ColumnKind kind, Func<int, string?> json) : Values(info.Key, kind)
{
    public FieldInfo Info => info;
    public string Json(int row) => row < Rows ? json(row) ?? "null" : "null";
    public override string? Text(int row) => row < Rows && json(row) is { } value ? DemoValue.Text(value) : null;
}

/// <summary>What the drawer and the grid say of a value that is only there as JSON.</summary>
public static class DemoValue
{
    public static string? Text(string json)
    {
        using var value = JsonDocument.Parse(json);
        return value.RootElement.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => value.RootElement.GetString(),
            JsonValueKind.Object when FieldValues.MarkdownFor(json) is { Text: { } markdown } => markdown,
            JsonValueKind.Array when value.RootElement.EnumerateArray().All(i => i.ValueKind == JsonValueKind.String) => string.Join(", ", value.RootElement.EnumerateArray().Select(i => i.GetString())),
            _ => value.RootElement.GetRawText(),
        };
    }

    public static string Document(string markdown) => Content.Markdown.ToRichText(markdown).Document.ToJsonString();
}

public sealed class Choices(string key, ColumnKind kind, string[] names, byte[] values) : Values(key, kind)
{
    private byte At(int row) => row < values.Length ? values[row] : byte.MaxValue;
    public override string? Text(int row) => At(row) < names.Length ? names[At(row)] : null;
    public override IReadOnlyList<string> Categories => names;
    public override int Category(int row) => At(row) < names.Length ? At(row) : -1;
    public override int Compare(int a, int b) => At(a).CompareTo(At(b));
}

public sealed class Numbers(string key, int[] values) : Values(key, ColumnKind.Number)
{
    private int At(int row) => row < values.Length ? values[row] : -1;
    public override string? Text(int row) => At(row) < 0 ? null : At(row).ToString("N0", CultureInfo.InvariantCulture);
    public override bool Has(int row) => At(row) >= 0;
    public override double Number(int row) => At(row) < 0 ? double.NaN : At(row);
    public override int Compare(int a, int b) => At(a).CompareTo(At(b));
}

/// <summary>Minutes since 2020-01-01. Below zero is null.</summary>
public sealed class Dates(string key, int[] minutes, bool time) : Values(key, ColumnKind.Date)
{
    public static readonly DateTime Epoch = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private int Of(int row) => row < minutes.Length ? minutes[row] : -1;
    /// <summary>What was made since is of this minute.</summary>
    public DateTime At(int row) => Of(row) < 0 ? new(2026, 12, 29, 15, 0, 0, DateTimeKind.Utc) : Epoch.AddMinutes(Of(row));
    public override string? Text(int row) => Of(row) < 0 ? null : At(row).ToString(time ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
    public override bool Has(int row) => Of(row) >= 0;
    public override double Number(int row) => Of(row) < 0 ? double.NaN : At(row).Ticks;
    public override int Compare(int a, int b) => Of(a).CompareTo(Of(b));
}

public sealed class References(string key, DemoType target, int[][] values, bool many) : Values(key, many ? ColumnKind.Refs : ColumnKind.Ref)
{
    private string[]? _names;
    public DemoType Target => target;
    public int[] Of(int row) => row < values.Length ? values[row] : [];
    public override bool Has(int row) => Of(row).Length > 0;
    public override string? Text(int row) => Of(row) switch { [] => null, [var one] => target.Title(one), var all => string.Join(", ", all.Select(target.Title)) };
    public override IReadOnlyList<string>? Categories => many || target.Count > 1000 ? null : _names ??= [.. Enumerable.Range(0, target.Count).Select(target.Title)];
    public override int Category(int row) => many || Of(row).Length == 0 ? -1 : Of(row)[0];
    public override IReadOnlyList<EntryRef> Refs(int row) => [.. Of(row).Select(v => new EntryRef(target.Id(v), target.Key, target.Title(v)))];
}

public sealed class DemoType(string key, string label, string kind, string? about, int count)
{
    /// <summary>How many entries of a type can be made while the app is open.</summary>
    public const int Spare = 40;
    private int _made;
    /// <summary>The number of an entry that is made now.</summary>
    public int Make() => count + Math.Min(Spare, Interlocked.Increment(ref _made)) - 1;
    private readonly int _salt = key.Sum(c => c * 131);
    private Dictionary<Guid, int>? _rows;
    public string Key => key;
    public int Count => count;
    public List<Values> Fields { get; } = [];
    /// <summary>Entries whose fields the made-up host fails to give.</summary>
    public Func<int, bool> Unreadable { get; init; } = _ => false;
    public string Title(int row) => Fields[0].Text(row) ?? "(untitled)";
    public Values? Find(string name) => Fields.Find(c => c.Key == name);
    public string Status(int row) => Find("status")!.Text(row) ?? "draft";
    public NewEntry New { get; set; } = new([], []);
    public TypeInfo Info => new(key, label, kind, about, count, [.. Fields.Where(f => !f.Listed || f == Fields[0]).Select(FieldInfoOf)]) { New = New, AssetKind = kind == "asset" ? "image" : null };

    private FieldInfo FieldInfoOf(Values field)
    {
        if (field is Exact exact) { return exact.Info; }
        var schemaKind = SchemaKind(field);
        return new FieldInfo(field.Key, schemaKind, field == Fields[0] || field.Kind == ColumnKind.Rich || field.Key == "lead", field == Fields[0])
        {
            Editor = FieldValues.EditorOf(schemaKind),
            Many = schemaKind is "refs",
            Targets = field is References reference ? [reference.Target.Key] : [],
            Choices = field is Choices choice && schemaKind == "enum" && choice.Categories is { } categories
                ? [.. categories.Select(v => new Aronia.DevTools.Core.Choice(v, JsonEdit.Text(v).GetRawText()))]
                : [],
        };
    }

    private static string SchemaKind(Values field) => field.Kind switch
    {
        ColumnKind.Boolean => "boolean",
        ColumnKind.Enum => "enum",
        ColumnKind.Number => "number",
        ColumnKind.Date => "date",
        ColumnKind.Ref => "ref",
        ColumnKind.Refs => "refs",
        ColumnKind.Rich => "richText",
        ColumnKind.Json => "json",
        _ => "text",
    };

    public Guid Id(int row)
    {
        var x = (ulong)(row + 1) * 0x9E3779B97F4A7C15UL ^ (ulong)_salt * 0xC2B2AE3D27D4EB4FUL;
        x ^= x >> 29;
        return new Guid(0x01950000 | (uint)(x >> 48), (ushort)(x >> 32), (ushort)(0x7000 | (x >> 20 & 0xfff)), (byte)(0x90 | (x >> 16 & 0xf)), (byte)(x >> 8), (byte)x, (byte)(x >> 40), (byte)(x >> 24), (byte)(row >> 16), (byte)(row >> 8), (byte)row);
    }

    public int? RowOf(Guid id)
    {
        if (_rows is null) { var rows = new Dictionary<Guid, int>(count + Spare); for (var i = 0; i < count + Spare; i++) { rows[Id(i)] = i; } _rows = rows; }
        return _rows.TryGetValue(id, out var row) ? row : null;
    }
}

/// <summary>Made-up content, the same each time: a magazine about a town, with pages, authors, tags and images.</summary>
public sealed class DemoContent
{
    private static readonly string[] Statuses = ["published", "changed", "draft", "scheduled"], Actors = ["Ines Moe", "Tomas Berg", "Priya Nair", "Jonas Lie", "Claude", "Import job"];
    private static readonly string[] Topics = ["Craft", "Harbour", "Transport", "Archives", "Gardens", "Night work", "Printing", "Schools", "Weather", "Tools", "Theatre", "Food", "Maps", "Repair"];
    public List<DemoType> Types { get; } = [];
    public DemoType this[string key] => Types.First(t => t.Key == key);

    public DemoContent(int articles = 100_000)
    {
        var r = new Random(7);
        string P(string[] a) => a[r.Next(a.Length)];
        string[] who = ["The harbour library", "A coastal town", "The night bakery", "One small theatre", "The island school", "A repair workshop", "The river archive", "Our design team", "The city greenhouse", "A family printer", "The mountain railway", "The old observatory", "A local radio station", "The ferry company", "The bicycle kitchen", "A weather station"];
        string[] did = ["rebuilt", "opened", "mapped", "restored", "rethought", "catalogued", "moved", "saved", "measured", "shared", "redrew", "reopened"];
        string[] what = ["its reading room", "a century of letters", "the winter timetable", "every street sign", "the tool library", "its oldest maps", "the public archive", "a floating stage", "the seed collection", "its signal boxes", "the night route", "a shared kitchen", "the harbour lights", "its paper records", "the summer programme", "a quiet garden"];
        string[] how = ["", "", "", " in one winter", " with volunteers", " on a small budget", ", room by room", " after the flood", " for everyone", " in ten weeks"];
        string Heading() => r.Next(5) switch
        {
            0 => "How " + Lower(P(who)) + " " + P(did) + " " + P(what) + P(how),
            1 => "Why " + Lower(P(who)) + " " + P(did) + " " + P(what),
            _ => P(who) + " " + P(did) + " " + P(what) + P(how),
        };
        string Sentence(int i) => $"{who[i % 16]} {did[i / 3 % 12]} {what[i / 5 % 16]}{how[i / 7 % 10]}. ";
        string Body(int i, int sentences) { var b = new StringBuilder(); for (var n = 0; n < sentences; n++) { b.Append(Sentence(i * 31 + n * 7)); if (n % 5 == 4) { b.Append("\n\n"); } } return b.ToString().TrimEnd(); }
        const int now = 3677760; // 2026-12-29
        int Recent(int span) => now - (int)(Math.Pow(r.NextDouble(), 2.2) * span) - 60;
        byte Status() => r.Next(100) switch { < 66 => 0, < 82 => 1, < 96 => 2, _ => 3 };
        byte[] Bytes(int count, int max) => Make(count, _ => (byte)r.Next(max));
        int[] Ints(int count, int min, int max) => Make(count, _ => min + (int)(Math.Pow(r.NextDouble(), 2) * (max - min)));

        DemoType New(string key, string label, string kind, int count, Func<int, string?> title, string field, string? about = null, byte[]? status = null, Func<int, bool>? unreadable = null)
        {
            var t = new DemoType(key, label, kind, about, count) { Unreadable = unreadable ?? (_ => false) };
            Types.Add(t);
            var titles = Make(count, title);
            t.Fields.Add(new Texts(field, ColumnKind.Text, i => titles[i]) { Listed = true });
            t.Fields.Add(new Choices("status", ColumnKind.Status, Statuses, status ?? Make(count, _ => Status())) { Listed = true });
            return t;
        }
        void End(DemoType t, bool site)
        {
            var n = t.Count;
            t.Fields.Add(new Dates("updatedAt", Make(n, _ => Recent(1_600_000)), true) { Listed = true });
            t.Fields.Add(new Choices("updatedBy", ColumnKind.Enum, Actors, Bytes(n, Actors.Length)) { Listed = true });
            if (site) { t.Fields.Add(new Choices("site", ColumnKind.Enum, ["main", "docs"], Make(n, _ => (byte)(r.Next(9) == 0 ? 1 : 0))) { Listed = true }); }
            t.Fields.Add(new Choices("locales", ColumnKind.Enum, ["en", "en, nb", "nb"], Make(n, _ => (byte)(r.Next(10) switch { < 5 => 0, < 9 => 1, _ => 2 }))) { Listed = true });
            foreach (var f in t.Fields) { f.Rows = n; }
            t.Fields.Add(new Texts("id", ColumnKind.Id, i => t.Id(i).ToString()) { Listed = true });
            t.New = new(site ? ["main", "docs"] : [], []) { WhyNot = t.Info.Kind == "asset" ? "A new entry of this type starts with its file, and not with a form." : null };
        }

        string[] qualifiers = ["", " history", " today", " in winter", " and people", " guide", " projects", " by the sea", " basics", " notes"];
        var tag = New("tag", "Tag", "entry", 420, i => Topics[i % 14] + qualifiers[i / 14 % 10] + (i >= 140 ? " " + (i / 140 + 1) : ""), "label");
        End(tag, false);

        string[] shots = ["Workbench", "Reading room", "Quay at dusk", "Printing press", "Signal box", "Greenhouse", "Tool wall", "Ticket hall", "Map drawer", "Stage lights"];
        var image = New("image", "Image", "asset", 18_240, _ => P(shots) + ", " + Lower(P(who)), "alt");
        image.Fields.Add(new Choices("mediaType", ColumnKind.Enum, ["image/jpeg", "image/png", "image/webp", "image/avif"], Bytes(18_240, 4)));
        image.Fields.Add(new Numbers("bytes", Ints(18_240, 24_000, 6_400_000)));
        image.Fields.Add(new Numbers("width", Ints(18_240, 800, 6000)));
        var picture = new FieldInfo("blob", "blob", false, false) { Editor = InputKind.Json };
        image.Fields.Add(new Exact(picture, ColumnKind.Json, i => $$"""{"sha256":"{{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(i)))}}","name":"{{shots[i % 10].Replace(' ', '-').ToLowerInvariant()}}-{{i + 1}}.jpg","focalPoint":null,"mediaType":"image/jpeg","size":{{24_000 + i * 137}},"width":1600,"height":1067}"""));
        End(image, false);

        string[] first = ["Ines", "Tomas", "Priya", "Jonas", "Mei", "Ada", "Omar", "Sigrid", "Lucas", "Nora", "Yusuf", "Elin", "Kofi", "Hana", "Pavel", "Rosa"], last = ["Moe", "Berg", "Nair", "Lie", "Tanaka", "Okafor", "Haddad", "Dahl", "Silva", "Novak", "Kaya", "Strand", "Mensah", "Sato", "Marin"];
        var author = New("author", "Author", "entry", 240, i => first[i % 16] + " " + last[i % 15], "name", "Someone who writes articles.");
        author.Fields.Add(new Texts("email", ColumnKind.Text, i => author.Title(i).ToLowerInvariant().Replace(' ', '.') + "@example.com"));
        author.Fields.Add(new Texts("bio", ColumnKind.Rich, i => i % 5 == 0 ? null : "Writes about " + Topics[i % 14].ToLowerInvariant() + " and " + Topics[(i * 5 + 3) % 14].ToLowerInvariant() + "."));
        End(author, false);

        var n = articles;
        var status = Make(n, _ => Status());
        var article = New("article", "Article", "page", n, _ => Heading(), "heading", "A story in the magazine.", status);
        article.Fields.Add(new Choices("kind", ColumnKind.Enum, ["news", "feature", "guide", "interview", "opinion"], Make(n, _ => (byte)(4 - (int)(Math.Sqrt(r.NextDouble()) * 4.99)))));
        article.Fields.Add(new References("author", author, Make(n, _ => r.Next(40) == 0 ? Array.Empty<int>() : [(int)(Math.Pow(r.NextDouble(), 2.5) * 240)]), false));
        article.Fields.Add(new Dates("publishedOn", Make(n, i => status[i] is 2 or 3 ? -1 : Recent(2_900_000) / 1440 * 1440), false));
        article.Fields.Add(new Numbers("words", Make(n, _ => 120 + (int)(Math.Pow(r.NextDouble(), 2) * 3800))));
        article.Fields.Add(new References("tags", tag, Make(n, _ => Make(r.Next(4), _ => (int)(Math.Pow(r.NextDouble(), 2) * 420))), true));
        article.Fields.Add(new References("hero", image, Make(n, _ => r.Next(6) == 0 ? Array.Empty<int>() : [r.Next(18_240)]), false));
        article.Fields.Add(new Texts("body", ColumnKind.Rich, i => i % 23 == 0 ? null : Body(i, i % 11 == 0 ? 60 : 4), i => i % 23 == 0 ? null : Sentence(i * 31)));
        End(article, true);

        article.New = new(["main"], []) { Starts = ["body"] };

        string[] things = ["the reading list", "printing", "opening hours", "ticket sales", "search", "map layers", "newsletters"];
        var doc = New("docPage", "Documentation page", "page", 4_120, _ => P(["Set up", "Configure", "Troubleshoot", "Understand", "Migrate", "Test"]) + " " + P(things) + P(["", " step by step", " for teams", " offline"]), "heading");
        doc.Fields.Add(new References("author", author, Make(4_120, _ => new[] { r.Next(240) }), false));
        doc.Fields.Add(new References("tags", tag, Make(4_120, _ => Make(r.Next(3), _ => r.Next(420))), true));
        doc.Fields.Add(new Texts("sections", ColumnKind.Json, i => i % 9 == 0 ? null : Components(i % 3 == 0 ? ["text", "code", "callout"] : ["text", "code"], i), i => i % 9 == 0 ? null : i % 3 == 0 ? "3 components: text, code, callout" : "2 components: text, code"));
        End(doc, true);

        doc.New = new(["docs"], ["docPage"]) { ParentRequired = true };

        var landing = New("landingPage", "Landing page", "page", 128, i => i switch { 3 => "Besøk øya på vårparten", 4 => "港の図書館を訪ねる", 5 => "Join the choir 🎶 this spring", _ => P(["Visit", "Join", "Support", "Discover"]) + " " + Lower(P(who)) }, "heading");
        landing.Fields.Add(new Choices("showInMenu", ColumnKind.Boolean, ["false", "true"], Make(128, i => (byte)(i % 7 == 0 ? 9 : i % 3 == 0 ? 0 : 1))));
        landing.Fields.Add(new Texts("lead", ColumnKind.Text, i => i % 4 == 0 ? null : Sentence(i)));
        landing.Fields.Add(new Texts("sections", ColumnKind.Json, i => Components(i % 2 == 0 ? ["hero", "gallery", "quote"] : ["hero"], i), i => i % 2 == 0 ? "3 components: hero, gallery, quote" : "1 component: hero"));
        End(landing, true);
        landing.New = new(["main", "docs"], ["landingPage"]);

        var redirect = New("redirect", "Redirect", "entry", 9_310, i => "/archive/" + (2009 + i % 14) + "/" + Heading().ToLowerInvariant().Replace(' ', '-').Replace(",", ""), "from");
        redirect.Fields.Add(new References("to", article, Make(9_310, _ => new[] { r.Next(n) }), false));
        redirect.Fields.Add(new Choices("code", ColumnKind.Enum, ["301", "302", "410"], Bytes(9_310, 3)));
        End(redirect, false);

        // Many fields, most of them empty, as types that have grown for years are.
        var plant = New("plantRecord", "Plant record", "entry", 640, i => $"{P(["Oak", "Birch", "Fern", "Heather", "Bluebell", "Rowan", "Willow"])} {i + 1:000}", "name");
        string[] parts = ["leaf", "stem", "root", "flower", "seed", "bark"], measures = ["ColourInTheFirstWeekOfSpring", "Height", "Width", "Notes", "Condition", "CheckedOn"];
        foreach (var (part, p) in parts.Select((x, i) => (x, i)))
        {
            foreach (var (measure, m) in measures.Select((x, i) => (x, i)))
            {
                var sparse = p * 6 + m;
                plant.Fields.Add(m switch
                {
                    1 or 2 => new Numbers(part + measure, Make(640, i => (i + sparse) % (2 + sparse % 5) == 0 ? r.Next(900) : -1)),
                    4 => new Choices(part + measure, ColumnKind.Enum, ["good", "fair", "poor"], Make(640, i => (byte)(p > 3 ? 9 : r.Next(5)))),
                    5 => new Dates(part + measure, Make(640, i => p > 3 || i % 3 == 0 ? -1 : Recent(800_000) / 1440 * 1440), false),
                    _ => new Texts(part + measure, ColumnKind.Text, i => p > 3 || (i + sparse) % 6 != 0 ? null : m == 0 ? "pale green" : Sentence(i)),
                });
            }
        }
        End(plant, false);
        End(New("menu", "Menu", "entry", 6, i => new[] { "main", "footer", "legal", "docs", "social", "account" }[i], "key"), false);
        // One of every kind that the other types have none of.
        var settings = New("siteSettings", "Site settings", "entry", 2, i => i == 0 ? "Example" : "Docs", "name");
        void Any(string key, string kind, ColumnKind column, string? json, bool localized = false, string? item = null, string? readOnly = null) =>
            settings.Fields.Add(new Exact(new(key, kind, localized, false) { Editor = FieldValues.EditorOf(kind, item), Many = kind == "list", ItemKind = item, ReadOnly = readOnly }, column, i => i == 0 ? json : null));
        Any("address", "slug", ColumnKind.Text, "\"example-town\"");
        Any("opensAt", "time", ColumnKind.Date, "\"09:30:00\"");
        Any("launchedAt", "instant", ColumnKind.Date, "\"2026-03-01T08:00:00Z\"");
        Any("price", "decimal", ColumnKind.Number, "\"12.50\"");
        Any("keywords", "list", ColumnKind.Text, """["harbour","library","maps"]""", localized: true, item: "text");
        Any("place", "geo", ColumnKind.Json, """{"lat":59.91,"lng":10.75}""");
        Any("welcome", "richText", ColumnKind.Rich, """{"type":"doc","content":[{"type":"paragraph","attrs":{"align":"center"},"content":[{"type":"text","text":"Welcome to the harbour."}]}]}""", localized: true);
        Any("legal", "text", ColumnKind.Text, "\"" + string.Concat(Enumerable.Repeat("These are the terms. ", 12_000)) + "\"");
        Any("entries", "number", ColumnKind.Number, "128", readOnly: FieldValues.ReadOnlyReason("number", computed: true));
        End(settings, false);
        End(New("event", "Event", "entry", 0, _ => null, "name", "Something that happens at a time and a place."), false);

        // One host fails for some entries, and one makes the reading wait.
        var recipe = New("recipe", "Recipe", "entry", 240, i => P(["Flatbread", "Fish soup", "Apple cake", "Barley salad", "Plum jam"]) + " " + (i + 1), "name", unreadable: i => i % 53 == 6);
        recipe.Fields.Add(new Numbers("minutes", Ints(240, 10, 240)));
        recipe.Fields.Add(new Texts("method", ColumnKind.Rich, i => Sentence(i)));
        End(recipe, false);
        var letter = New("letter", "Letter to the editor", "entry", 5_000, i => $"About {what[i % 16]}, {i + 1:N0}", "subject");
        letter.Fields.Add(new Texts("text", ColumnKind.Text, i => Sentence(i * 3)));
        letter.Fields.Add(new Numbers("likes", Ints(5_000, 0, 400)));
        End(letter, false);

        string Component(string t, int n, int i) => $$$"""{"key":"c{{{n + 1}}}","type":"{{{t}}}","sys":{"ref":null},"fields":{"heading":"{{{Topics[(i + n) % 14]}}}","text":"{{{Sentence(i + n).Trim()}}}","wide":{{{(n == 0 ? "true" : "null")}}}}}""";
        string Components(string[] types, int i) => $"[{string.Join(',', types.Select((t, n) => Component(t, n, i)))}]";
        static string Lower(string s) => char.ToLowerInvariant(s[0]) + s[1..];
        static T[] Make<T>(int count, Func<int, T> make) { var a = new T[count]; for (var i = 0; i < count; i++) { a[i] = make(i); } return a; }
    }

    public (DemoType Type, int Row) Find(Guid id)
    {
        foreach (var t in Types) { if (t.RowOf(id) is { } row) { return (t, row); } }
        throw new DevToolsException(Failure.NotFound, $"There is no entry {id}", "It may have been deleted. Refresh to see what is there now.");
    }

    private static List<FieldChange> Changes(DemoType type, int row)
    {
        if (type.Status(row) != "changed") { return []; }
        var changes = new List<FieldChange> { new(type.Fields[0].Key, type.Title(row).Split(',')[0] + ", first version", type.Title(row)) };
        if (type.Find("words") is { } words) { changes.Add(new("words", (words.Number(row) - 40 - row % 90).ToString("N0", CultureInfo.InvariantCulture), words.Text(row))); }
        return changes;
    }

    public EntryDetail Detail(Guid id, string? locale)
    {
        var (type, row) = Find(id);
        var kept = type.Fields.Where(f => f.Key is not ("id" or "locales" or "status")).ToList();
        var locales = type.Find("locales")!.Text(row)?.Split(", ") ?? ["en"];
        var url = type.Info.Kind == "page" && row < type.Count ? $"https://www.example.com/{type.Title(row).ToLowerInvariant().Replace(",", "").Replace(' ', '-')}" : null;
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new() { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("id", id);
            w.WriteString("type", type.Key);
            w.WriteString("locale", locale ?? locales[0]);
            w.WriteString("status", type.Status(row));
            w.WriteStartObject("fields");
            foreach (var f in kept)
            {
                if (f is References many)
                {
                    if (f.Kind == ColumnKind.Refs) { w.WriteStartArray(f.Key); foreach (var v in many.Of(row)) { w.WriteStringValue(many.Target.Id(v)); } w.WriteEndArray(); }
                    else if (many.Of(row) is [var one]) { w.WriteString(f.Key, many.Target.Id(one)); } else { w.WriteNull(f.Key); }
                }
                else if (f is Exact exact) { w.WritePropertyName(f.Key); w.WriteRawValue(exact.Json(row)); }
                else if (!f.Has(row)) { w.WriteNull(f.Key); }
                else if (f.Kind == ColumnKind.Rich) { w.WritePropertyName(f.Key); w.WriteRawValue(DemoValue.Document(f.Text(row)!)); }
                else if (f.Kind == ColumnKind.Number) { w.WriteNumber(f.Key, (int)f.Number(row)); }
                else if (f.Kind == ColumnKind.Json) { w.WritePropertyName(f.Key); w.WriteRawValue(f.Text(row)!); }
                else if (f.Kind == ColumnKind.Boolean) { w.WriteBoolean(f.Key, f.Text(row) == "true"); }
                else { w.WriteString(f.Key, f.Text(row)); }
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        var json = Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
        using var read = JsonDocument.Parse(json);
        var rawFields = read.RootElement.GetProperty("fields");
        var fields = kept.Select(f =>
        {
            var raw = rawFields.GetProperty(f.Key).GetRawText();
            return new DetailField(f.Key, f.Kind, f.Text(row), f.Refs(row))
            {
                Raw = raw,
                Markdown = f.Kind == ColumnKind.Rich ? FieldValues.MarkdownFor(raw) : null,
            };
        }).ToList();
        return new(id, type.Key, locale ?? locales[0], type.Title(row), type.Status(row), url, locales, fields, Changes(type, row), json)
        {
            Actions = DemoActions.ForEntry(type, row, id, locale ?? locales[0]),
            Open = type.Key == "article" && row % 10 == 3 ? [new("Tomas Berg", false, new(2026, 12, 29, 9, 12, 0, TimeSpan.Zero))] : [],
        };
    }

    public IReadOnlyList<Incoming> IncomingTo(Guid id)
    {
        var (type, row) = Find(id);
        var found = new List<Incoming>();
        foreach (var from in Types)
        {
            foreach (var c in from.Fields.OfType<References>().Where(c => c.Target == type))
            {
                var entries = new List<IncomingEntry>();
                for (var i = 0; i < from.Count; i++) { if (Array.IndexOf(c.Of(i), row) >= 0) { entries.Add(new(from.Id(i), from.Title(i), from.Status(i))); } }
                if (entries.Count > 0) { found.Add(new(from.Key, c.Key, entries)); }
            }
        }
        return found;
    }

    public IReadOnlyList<HistoryItem> History(Guid id)
    {
        var (type, row) = Find(id);
        if (row >= type.Count) { return [new("draft", new(((Dates)type.Find("updatedAt")!).At(row)), "Ines Moe", false, "Created, not published")]; }
        var r = new Random(row);
        var at = new DateTimeOffset(((Dates)type.Find("updatedAt")!).At(row));
        var list = new List<HistoryItem>();
        var count = 3 + r.Next(5);
        for (var i = count; i > 0; i--)
        {
            var draft = i == count && type.Status(row) != "published";
            var by = i == count ? type.Find("updatedBy")!.Text(row)! : Actors[r.Next(Actors.Length)];
            list.Add(new(draft ? "draft" : "v" + i, at, by, by == "Claude", i == 1 ? "Created" : draft ? "Edited, not published" : r.Next(2) == 0 ? "Published" : "Published in a changeset"));
            at = at.AddMinutes(-r.Next(300, 40_000));
        }
        return list;
    }
}
