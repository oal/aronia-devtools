// PROTOTYPE. Made-up content in memory, shaped like the sample model. Nothing here talks to an Aronia host.
using System.Globalization;

namespace Aronia.Explorer;

public enum Kind { Text, Status, Enum, Number, Date, Ref, Refs, Id }

public abstract class Column(string key, Kind kind, double width)
{
    public string Key { get; } = key;
    public Kind Kind { get; } = kind;
    public double Width { get; } = width;
    public abstract string? Text(int row);
    public virtual double Number(int row) => double.NaN;
    public virtual int Compare(int a, int b) => string.Compare(Text(a), Text(b), StringComparison.OrdinalIgnoreCase);
}

public sealed class TextColumn(string key, double width, string?[] values, Kind kind = Kind.Text) : Column(key, kind, width)
{
    public override string? Text(int row) => values[row];
}

public sealed class LazyColumn(string key, double width, Func<int, string> make, Kind kind = Kind.Id) : Column(key, kind, width)
{
    public override string? Text(int row) => make(row);
}

public sealed class EnumColumn(string key, double width, string[] names, byte[] values, Kind kind = Kind.Enum) : Column(key, kind, width)
{
    public string[] Names => names;
    public int Value(int row) => values[row];
    public override string? Text(int row) => names[values[row]];
    public override int Compare(int a, int b) => values[a].CompareTo(values[b]);
}

public sealed class NumberColumn(string key, double width, int[] values) : Column(key, Kind.Number, width)
{
    public override string? Text(int row) => values[row].ToString("N0", CultureInfo.InvariantCulture);
    public override double Number(int row) => values[row];
    public override int Compare(int a, int b) => values[a].CompareTo(values[b]);
}

/// <summary>Minutes since 2020-01-01. Below zero is null.</summary>
public sealed class DateColumn(string key, double width, int[] minutes, bool time) : Column(key, Kind.Date, width)
{
    public static readonly DateTime Epoch = new(2020, 1, 1);
    public override string? Text(int row) => minutes[row] < 0 ? null : Epoch.AddMinutes(minutes[row]).ToString(time ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
    public override double Number(int row) => minutes[row] < 0 ? double.NaN : minutes[row];
    public override int Compare(int a, int b) => minutes[a].CompareTo(minutes[b]);
}

public sealed class RefColumn(string key, double width, ContentType target, int[] values) : Column(key, Kind.Ref, width)
{
    public ContentType Target => target;
    public int Value(int row) => values[row];
    public override string? Text(int row) => values[row] < 0 ? null : target.Title(values[row]);
}

public sealed class RefsColumn(string key, double width, ContentType target, int[][] values) : Column(key, Kind.Refs, width)
{
    public ContentType Target => target;
    public int[] Value(int row) => values[row];
    public override string? Text(int row) => values[row].Length == 0 ? null : string.Join(", ", values[row].Select(target.Title));
    public override int Compare(int a, int b) => values[a].Length.CompareTo(values[b].Length);
}

public sealed class ContentType(string key, string kind, int count)
{
    public string Key => key;
    public string Group => kind;
    public int Count => count;
    public List<Column> Columns { get; } = [];
    public string Title(int row) => Columns[0].Text(row) ?? "(untitled)";
    public Column? Find(string name) => Columns.Find(c => c.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
    public string Status(int row) => Find("status")!.Text(row)!;
}

public sealed record Incoming(ContentType From, Column Column, int[] Rows);
public sealed record Version(string Number, string When, string Who, string What);
public sealed record Change(string Field, string Published, string Draft);

public sealed class Store
{
    public static readonly string[] Statuses = ["published", "changed", "draft", "scheduled"];
    private static readonly string[] Actors = ["Ines Moe", "Tomas Berg", "Priya Nair", "Jonas Lie", "Claude (agent)", "Import job"];
    public List<ContentType> Types { get; } = [];
    public ContentType this[string key] => Types.First(t => t.Key == key);

    public Store()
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
        const int now = 3677760; // 2026-12-29
        int Recent(int span) => now - (int)(Math.Pow(r.NextDouble(), 2.2) * span) - 60;
        byte Status() => r.Next(100) switch { < 66 => 0, < 82 => 1, < 96 => 2, _ => 3 };

        var tag = New("tag", "entry", 420);
        string[] topics = ["Craft", "Harbour", "Transport", "Archives", "Gardens", "Night work", "Printing", "Schools", "Weather", "Tools", "Theatre", "Food", "Maps", "Repair"];
        string[] qualifiers = ["", " history", " today", " in winter", " and people", " guide", " projects", " by the sea", " basics", " notes"];
        tag.Columns.Add(new TextColumn("label", 260, Make(420, i => topics[i % 14] + qualifiers[i / 14 % 10] + (i >= 140 ? " " + (i / 140 + 1) : ""))));
        System(tag, 420);

        var image = New("image", "asset", 18_240);
        string[] shots = ["Workbench", "Reading room", "Quay at dusk", "Printing press", "Signal box", "Greenhouse", "Tool wall", "Ticket hall", "Map drawer", "Stage lights"];
        image.Columns.Add(new TextColumn("alt", 300, Make(18_240, i => P(shots) + ", " + Lower(P(who)))));
        image.Columns.Add(new EnumColumn("mediaType", 110, ["image/jpeg", "image/png", "image/webp", "image/avif"], Bytes(18_240, 4)));
        image.Columns.Add(new NumberColumn("bytes", 110, Ints(18_240, 24_000, 6_400_000)));
        image.Columns.Add(new NumberColumn("width", 80, Ints(18_240, 800, 6000)));
        System(image, 18_240);

        var author = New("author", "entry", 240);
        string[] first = ["Ines", "Tomas", "Priya", "Jonas", "Mei", "Ada", "Omar", "Sigrid", "Lucas", "Nora", "Yusuf", "Elin", "Kofi", "Hana", "Pavel", "Rosa"];
        string[] last = ["Moe", "Berg", "Nair", "Lie", "Tanaka", "Okafor", "Haddad", "Dahl", "Silva", "Novak", "Kaya", "Strand", "Mensah", "Sato", "Marin"];
        author.Columns.Add(new TextColumn("name", 200, Make(240, i => first[i % 16] + " " + last[i % 15])));
        author.Columns.Add(new LazyColumn("email", 230, i => author.Title(i).ToLowerInvariant().Replace(' ', '.') + "@example.com", Kind.Text));
        author.Columns.Add(new TextColumn("bio", 320, Make(240, i => i % 5 == 0 ? null : "Writes about " + topics[i % 14].ToLowerInvariant() + " and " + topics[(i * 5 + 3) % 14].ToLowerInvariant() + ".")));
        System(author, 240);

        const int n = 100_000;
        var article = New("article", "page", n);
        article.Columns.Add(new TextColumn("heading", 380, Make(n, _ => Heading())));
        var status = Make(n, _ => Status());
        article.Columns.Add(new EnumColumn("status", 104, Statuses, status, Kind.Status));
        article.Columns.Add(new EnumColumn("kind", 96, ["news", "feature", "guide", "interview", "opinion"], Make(n, _ => (byte)(4 - (int)(Math.Sqrt(r.NextDouble()) * 4.99)))));
        article.Columns.Add(new RefColumn("author", 140, author, Make(n, _ => r.Next(40) == 0 ? -1 : (int)(Math.Pow(r.NextDouble(), 2.5) * 240))));
        article.Columns.Add(new DateColumn("publishedOn", 112, Make(n, i => status[i] is 2 or 3 ? -1 : Recent(2_900_000) / 1440 * 1440), false));
        article.Columns.Add(new NumberColumn("words", 84, Make(n, _ => 120 + (int)(Math.Pow(r.NextDouble(), 2) * 3800))));
        article.Columns.Add(new RefsColumn("tags", 220, tag, Make(n, _ => Make(r.Next(4), _ => (int)(Math.Pow(r.NextDouble(), 2) * 420)))));
        article.Columns.Add(new RefColumn("hero", 220, image, Make(n, _ => r.Next(6) == 0 ? -1 : r.Next(18_240))));
        article.Columns.Add(new EnumColumn("site", 76, ["main", "docs"], Make(n, _ => (byte)(r.Next(9) == 0 ? 1 : 0))));
        article.Columns.Add(new EnumColumn("locales", 84, ["en", "en, nb", "nb"], Make(n, _ => (byte)(r.Next(10) switch { < 5 => 0, < 9 => 1, _ => 2 }))));
        System(article, n, false);

        var doc = New("docPage", "page", 4_120);
        doc.Columns.Add(new TextColumn("heading", 380, Make(4_120, i => P(["Set up", "Configure", "Troubleshoot", "Understand", "Migrate", "Test"]) + " " + P(["the reading list", "printing", "opening hours", "ticket sales", "search", "map layers", "newsletters"]) + P(["", " step by step", " for teams", " offline"]))));
        doc.Columns.Add(new EnumColumn("status", 104, Statuses, Make(4_120, _ => Status()), Kind.Status));
        doc.Columns.Add(new RefColumn("author", 140, author, Make(4_120, _ => r.Next(240))));
        doc.Columns.Add(new RefsColumn("tags", 220, tag, Make(4_120, _ => Make(r.Next(3), _ => r.Next(420)))));
        System(doc, 4_120, false);

        var landing = New("landingPage", "page", 128);
        landing.Columns.Add(new TextColumn("heading", 380, Make(128, _ => P(["Visit", "Join", "Support", "Discover"]) + " " + Lower(P(who)))));
        System(landing, 128);
        var redirect = New("redirect", "entry", 9_310);
        redirect.Columns.Add(new TextColumn("from", 340, Make(9_310, i => "/archive/" + (2009 + i % 14) + "/" + Heading().ToLowerInvariant().Replace(' ', '-').Replace(",", ""))));
        redirect.Columns.Add(new RefColumn("to", 340, article, Make(9_310, _ => r.Next(n))));
        redirect.Columns.Add(new EnumColumn("code", 80, ["301", "302", "410"], Bytes(9_310, 3)));
        System(redirect, 9_310);
        var settings = New("siteSettings", "entry", 2);
        settings.Columns.Add(new TextColumn("name", 260, ["Example", "Docs"]));
        System(settings, 2);
        var menu = New("menu", "entry", 6);
        menu.Columns.Add(new TextColumn("key", 260, ["main", "footer", "legal", "docs", "social", "account"]));
        System(menu, 6);
        Types.Sort((a, b) => (Rank(a.Group), a.Key).CompareTo((Rank(b.Group), b.Key)));

        static int Rank(string g) => g switch { "page" => 0, "entry" => 1, _ => 2 };
        static string Lower(string s) => char.ToLowerInvariant(s[0]) + s[1..];
        static T[] Make<T>(int count, Func<int, T> make) { var a = new T[count]; for (var i = 0; i < count; i++) { a[i] = make(i); } return a; }
        byte[] Bytes(int count, int max) => Make(count, _ => (byte)r.Next(max));
        int[] Ints(int count, int min, int max) => Make(count, _ => min + (int)(Math.Pow(r.NextDouble(), 2) * (max - min)));
        ContentType New(string key, string kind, int count) { var t = new ContentType(key, kind, count); Types.Add(t); return t; }
        void System(ContentType t, int count, bool withStatus = true)
        {
            if (withStatus) { t.Columns.Insert(1, new EnumColumn("status", 104, Statuses, Make(count, _ => Status()), Kind.Status)); }
            t.Columns.Add(new DateColumn("updatedAt", 138, Make(count, _ => Recent(1_600_000)), true));
            t.Columns.Add(new EnumColumn("updatedBy", 120, Actors, Bytes(count, Actors.Length)));
            var salt = t.Key.Sum(c => c * 131);
            t.Columns.Add(new LazyColumn("id", 270, i => Id(salt, i)));
        }
    }

    public static string Id(int salt, int i)
    {
        var x = (ulong)(i + 1) * 0x9E3779B97F4A7C15UL ^ (ulong)salt * 0xC2B2AE3D27D4EB4FUL;
        x ^= x >> 29;
        return $"0195{x >> 48:x4}-{x >> 32 & 0xffff:x4}-7{x >> 20 & 0xfff:x3}-9{x >> 8 & 0xfff:x3}-{x & 0xffffffffffff:x12}";
    }

    /// <summary>Every field that refers to an entry, by a scan (a host would ask entries.whereUsed).</summary>
    public List<Incoming> IncomingTo(ContentType type, int row)
    {
        var found = new List<Incoming>();
        foreach (var from in Types)
        {
            foreach (var c in from.Columns)
            {
                var rows = new List<int>();
                if (c is RefColumn one && one.Target == type) { for (var i = 0; i < from.Count; i++) { if (one.Value(i) == row) { rows.Add(i); } } }
                else if (c is RefsColumn many && many.Target == type) { for (var i = 0; i < from.Count; i++) { if (Array.IndexOf(many.Value(i), row) >= 0) { rows.Add(i); } } }
                if (rows.Count > 0) { found.Add(new(from, c, [.. rows])); }
            }
        }
        return found;
    }

    public static List<Change> Changes(ContentType type, int row)
    {
        if (type.Status(row) != "changed") { return []; }
        var title = type.Title(row);
        var changes = new List<Change> { new(type.Columns[0].Key, title.Split(',')[0] + " (first version)", title) };
        if (type.Find("words") is { } words) { changes.Add(new("words", (words.Number(row) - 40 - row % 90).ToString("N0", CultureInfo.InvariantCulture), words.Text(row)!)); }
        return changes;
    }

    public static List<Version> History(ContentType type, int row)
    {
        var r = new Random(row);
        var last = (int)type.Find("updatedAt")!.Number(row);
        var list = new List<Version>();
        var count = 3 + r.Next(5);
        for (var i = count; i > 0; i--)
        {
            var draft = i == count && type.Status(row) != "published";
            list.Add(new(draft ? "draft" : "v" + i, DateColumn.Epoch.AddMinutes(last).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), i == count ? type.Find("updatedBy")!.Text(row)! : Actors[r.Next(Actors.Length)],
                i == 1 ? "Created" : draft ? "Edited, not published" : r.Next(2) == 0 ? "Published" : "Published in a changeset"));
            last -= r.Next(300, 40_000);
        }
        return list;
    }
}
