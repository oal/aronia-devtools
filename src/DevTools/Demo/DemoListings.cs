using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Demo;

/// <summary>What the made-up hosts have besides content. Together they show every part of the contract: pages, long lists and texts, links, values nobody knows, and sections that fail.</summary>
public sealed class DemoListings(DemoContent content, string kind)
{
    private static readonly DateTime Now = new(2026, 12, 29, 14, 20, 0, DateTimeKind.Utc);
    private static readonly string[] People = ["Ines Moe", "Tomas Berg", "Priya Nair", "Jonas Lie", "Claude"];
    private static readonly string[] Subjects = ["Winter opening hours", "New author pages", "Fix the harbour series", "Spring programme", "Correct image texts", "Move the archive", "Letters, week 51", "Rename the tags", "Front page for the holidays", "Ferry timetable"];
    private static readonly string[] JobNames = ["publish-scheduled", "search-index", "image-renditions", "webhook-delivery", "prune-history", "link-check", "statistics-rollup"];
    private const int Changesets = 312, Jobs = 2_350, Deliveries = 640;

    public IReadOnlyList<Listing> All { get; } =
    [
        new("changesets", "Changesets", "Changes that are published together."),
        new("schema", "Schema", "The content types, and what the next deploy changes in them."),
        new("jobs", "Jobs", "Work the host does in the background, newest first."),
        new("handlers", "Handlers", "Code of the site that runs when something happens."),
        new("webhooks", "Webhooks", "Addresses that are told when something happens."),
        new("redirects", "Redirects", "Addresses that lead to another page."),
    ];

    private static Value Text(string? text, Tone tone = Tone.Plain) => new(text, Tone: tone);
    private static Value Number(int n, Tone tone = Tone.Plain) => new(n.ToString("N0", CultureInfo.InvariantCulture), n, tone);
    private static Value At(DateTime at, bool seconds = false) => new(at.ToString(seconds ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), at.Ticks);
    private static Value Took(int ms) => new(ms < 1000 ? $"{ms} ms" : $"{(ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)} s", ms);
    private static readonly Value Unknown = new("unknown", Tone: Tone.Quiet), None = new(null);
    private static DevToolsException Missing(string what) => new(Failure.NotFound, $"There is no {what}.", "It may have been removed. Refresh to see what is there now.");

    private Value Entry(string type, int row, string? locale = null, string? changeset = null)
    {
        var t = content[type];
        row %= t.Count;
        return new(t.Title(row), Target: new EntryTarget(new(t.Id(row), type, t.Title(row)), locale, changeset));
    }

    /// <summary>The records from a place in the list, and where the next page starts.</summary>
    private static RecordList Page(IReadOnlyList<RecordColumn> columns, int count, int size, string? after, Func<int, Record> make, RecordDetail? about = null)
    {
        var from = after is null ? 0 : int.Parse(after, CultureInfo.InvariantCulture);
        var to = Math.Min(count, from + size);
        return new(columns, [.. Enumerable.Range(from, Math.Max(0, to - from)).Select(make)], to < count ? to.ToString(CultureInfo.InvariantCulture) : null, after is null ? about : null);
    }

    public RecordList List(string listing, string? after)
    {
        if (kind == "staging" && listing == "jobs") { throw new DevToolsException(Failure.Refused, "You may not read this host's jobs.", "Ask an administrator for the permission jobs.read."); }
        var none = kind == "staging" && listing is "webhooks";
        return listing switch
        {
            "changesets" => Page([new("title", ColumnKind.Text), new("state", ColumnKind.Status), new("changes", ColumnKind.Number), new("updatedAt", ColumnKind.Date), new("publishAt", ColumnKind.Date), new("author", ColumnKind.Enum), new("id", ColumnKind.Id)],
                Changesets, 60, after, i => new(ChangesetId(i), [Text(ChangesetTitle(i)), ChangesetState(i), Number(ChangeCount(i)), At(Now.AddMinutes(-i * 137 - 12)), i % 6 == 1 ? At(Now.AddDays(1 + i % 5).Date.AddHours(8)) : None, Text(People[i * 7 % 5]), Text(ChangesetId(i), Tone.Quiet)])),
            "schema" => Page([new("type", ColumnKind.Text), new("kind", ColumnKind.Enum), new("fields", ColumnKind.Number), new("plan", ColumnKind.Status), new("label", ColumnKind.Text)],
                content.Types.Count, 100, after, i => { var t = content.Types[i].Info; return new(t.Key, [Text(t.Key), Text(t.Kind), Number(t.Fields.Count), PlanOf(t.Key), Text(t.Label)]); }, SchemaAbout()),
            "jobs" => Page([new("job", ColumnKind.Text), new("state", ColumnKind.Status), new("startedAt", ColumnKind.Date), new("took", ColumnKind.Number), new("attempts", ColumnKind.Number), new("message", ColumnKind.Text)],
                Jobs, 100, after, i => new("job-" + (Jobs - i), [Text(JobNames[i * 5 % 7]), JobState(i), i == 0 ? None : At(Now.AddMinutes(-i * 3), true), i is 0 or 1 ? None : i % 41 == 5 ? Unknown : Took(40 + i * 7919 % 9000), Number(JobFailed(i) ? 5 : 1 + i % 13 / 12), Text(JobFailed(i) ? Trouble(i) : null)]), JobsAbout()),
            "handlers" => Page([new("handler", ColumnKind.Text), new("event", ColumnKind.Enum), new("state", ColumnKind.Status), new("behind", ColumnKind.Number), new("lastRunAt", ColumnKind.Date)],
                9, 100, after, i => new("handler-" + i, [Text(Handler(i)), Text(i % 3 == 0 ? "entry.published" : i % 3 == 1 ? "changeset.published" : "asset.created"), i == 2 ? Text("stopped", Tone.Bad) : i == 5 ? Text("behind", Tone.Attention) : Text("running", Tone.Good), i == 7 ? Unknown : Number(i == 2 ? 1_204 : i == 5 ? 37 : 0), i == 7 ? None : At(Now.AddMinutes(-i * 19 - 1), true)])),
            "webhooks" => Page([new("name", ColumnKind.Text), new("url", ColumnKind.Text), new("state", ColumnKind.Status), new("lastStatus", ColumnKind.Number), new("lastDeliveryAt", ColumnKind.Date)],
                none ? 0 : 4, 100, after, i => new("webhook-" + i, [Text(Hook(i)), Text(HookUrl(i)), i == 1 ? Text("failing", Tone.Bad) : i == 3 ? Text("off", Tone.Quiet) : Text("on", Tone.Good), i == 3 ? None : Number(i == 1 ? 503 : 200, i == 1 ? Tone.Bad : Tone.Plain), i == 3 ? None : At(Now.AddMinutes(-4 - i * 31), true)])),
            "redirects" => Page([new("from", ColumnKind.Text), new("to", ColumnKind.Ref), new("code", ColumnKind.Enum), new("hits", ColumnKind.Number)],
                content["redirect"].Count, 100, after, i => new(null, [Text(content["redirect"].Title(i)), i % 17 == 4 ? Text("https://www.example.org/old-archive/" + i) : Entry("article", i * 31), Text(i % 5 == 0 ? "302" : "301"), i % 23 == 0 ? Unknown : Number(i * 7919 % 4000)]), RedirectsAbout()),
            _ => throw Missing("listing " + listing),
        };
    }

    public RecordDetail Record(string listing, string id) => listing switch
    {
        "changesets" => Changeset(Index(id, "cs-", Changesets, 1000)),
        "schema" => Type(id),
        "jobs" => Job(Jobs - (int.TryParse(id.Replace("job-", ""), out var n) && n is > 0 and <= Jobs ? n : throw Missing("job " + id))),
        "handlers" => HandlerDetail(Index(id, "handler-", 9)),
        "webhooks" => Webhook(Index(id, "webhook-", 4)),
        _ => throw Missing($"record {id} in {listing}"),
    };

    private static int Index(string id, string start, int count, int from = 0) => id.StartsWith(start, StringComparison.Ordinal) && int.TryParse(id[start.Length..], out var n) && n - from >= 0 && n - from < count ? n - from : throw Missing(id);

    public Section More(string listing, string id, string section, string after)
    {
        var from = int.Parse(after, CultureInfo.InvariantCulture);
        return (listing, section) switch
        {
            ("changesets", "changes") => Changes(Index(id, "cs-", Changesets, 1000), from),
            ("jobs", "log") => Log(from),
            ("webhooks", "deliveries") => DeliveriesOf(Index(id, "webhook-", 4), from),
            _ => throw Missing("section " + section),
        };
    }

    // Changesets.

    private static string ChangesetId(int i) => "cs-" + (1000 + i);
    private static string ChangesetTitle(int i) => i == 4 ? "港の図書館 and the letters 🎶" : i == 9 ? "Everything that the reading group found while it went through the archive from the beginning, article by article, in the autumn" : Subjects[i * 3 % 10] + (i > 9 ? $", part {i / 10 + 1}" : "");
    private static int ChangeCount(int i) => i switch { 0 => 7, 1 => 1_240, 3 => 0, _ => 1 + i * 13 % 48 };
    private static Value ChangesetState(int i) => i == 0 ? Text("conflicts", Tone.Bad) : (i % 6) switch { 1 => Text("scheduled", Tone.Attention), 2 => Text("approved", Tone.Good), 3 => Text("open"), 4 when i > 4 => Text("discarded", Tone.Quiet), 5 => Text("in review", Tone.Attention), _ => i < 6 ? Text("open") : Text("published", Tone.Good) };

    private RecordDetail Changeset(int i)
    {
        var facts = new List<Fact>
        {
            new("Author", Text(People[i * 7 % 5])), new("Created", At(Now.AddDays(-2 - i))), new("Updated", At(Now.AddMinutes(-i * 137 - 12))),
            new("Publishes", i % 6 == 1 ? At(Now.AddDays(1 + i % 5).Date.AddHours(8)) : Text("when someone publishes it", Tone.Quiet)),
            new("Approval", i == 0 ? Text("dropped, because the content changed after it was approved", Tone.Attention) : i % 6 == 2 ? Text("approved by Priya Nair", Tone.Good) : Text("not needed")),
            new("Note", i % 2 == 0 ? Text("The library opens again on the second of January. The old hours are still in two articles, and the front page has to change on the same day, because the ferry company links to it.") : None),
        };
        if (i % 6 == 1) { facts.Add(new("Publish job", new("job-2349, publish-scheduled", Target: new RecordTarget("jobs", "job-2349")))); }
        List<Section> sections = [Changes(i, 0)];
        sections.Add(new RecordsSection("steps", "Review", [new("at", ColumnKind.Date), new("by", ColumnKind.Enum), new("step", ColumnKind.Enum), new("comment", ColumnKind.Text)],
            i % 6 == 3 ? [] : [new(null, [At(Now.AddHours(-30)), Text("Tomas Berg"), Text("asked for review"), None]), new(null, [At(Now.AddHours(-26)), Text("Priya Nair"), Text("approved", Tone.Good), Text("Good. Please look at the opening hours of the reading room once more, since the summer hours were copied from last year and the holidays are on other days now.")]), new(null, [At(Now.AddHours(-3)), Text("Ines Moe"), Text("changed the content", Tone.Attention), None])])
            { Note = i % 6 == 3 ? "Nobody has asked for a review." : null });
        return Whole(ChangesetId(i), ChangesetTitle(i), ChangesetState(i), facts, sections);
    }

    private ChangesSection Changes(int i, int from)
    {
        const int size = 40;
        var count = ChangeCount(i);
        var changes = Enumerable.Range(from, Math.Max(0, Math.Min(count, from + size) - from)).Select(n => Change(i, n)).ToList();
        return new("changes", "Changes", changes) { Next = from + size < count ? (from + size).ToString(CultureInfo.InvariantCulture) : null, Total = count, Note = count == 0 ? "The changeset is empty." : null };
    }

    private const string Hours = "The reading room is open from ten to six on weekdays, and from eleven to three on Saturdays. ";

    private Change Change(int i, int n)
    {
        var type = n % 5 == 3 ? "docPage" : n % 7 == 5 ? "landingPage" : "article";
        var row = i * 401 + n * 17 + 1;
        var entry = Entry(type, row, n % 4 == 2 ? "nb" : "en", ChangesetId(i));
        var title = entry.Text!;
        var body = string.Concat(Enumerable.Range(0, 14).Select(s => content["article"].Find("body")!.Line(row + s * 24 + 1) ?? Hours));
        return (n % 7) switch
        {
            0 => new(title, Text("update"), entry.Target,
                [new("heading", title, title.Replace("The ", "Our ") + " this winter"), new("body", body + Hours + body, body + Hours.Replace("ten to six", "twelve to five").Replace("three", "two") + body), new("words", "1,240", "1,238")])
                { Notes = i == 0 ? [Text("Conflict in heading: someone published another value after this change was made. Choose one of them before you publish.", Tone.Bad)] : [] },
            1 => new(title, Text("create", Tone.Good), entry.Target, [new("heading", null, title), new("kind", null, "news"), new("body", null, body), new("hero", null, null)]),
            2 => new(title, Text("update"), entry.Target, [new("lead", "Opent hele vinteren", "Åpent hele vinteren, også på søndager"), new("showInMenu", "false", "true")]),
            3 => new(title, Text("unpublish", Tone.Attention), entry.Target, []) { Notes = [Text("3 published entries refer to this one and will have a link that leads nowhere.", Tone.Attention)] },
            4 => new(title, Text("update"), entry.Target, [new("tags", "Craft, Harbour, Transport, Archives", "Craft, Transport, Archives, Winter"), new("author", "Tomas Berg", null), new("publishedOn", "2026-11-02", "2027-01-02")]),
            5 => new(title, Text("update"), entry.Target, [new("sections[2].fields.text", Hours, string.Concat(Enumerable.Repeat("Come in from the cold and sit by the window with a book about boats. ", 60)))]),
            _ => new(title, Text("delete", Tone.Bad), entry.Target, []) { Notes = [Text("Its Norwegian version is deleted too.", Tone.Quiet)] },
        };
    }

    // The schema.

    private static Value PlanOf(string type) => type switch { "article" => Text("changes", Tone.Attention), "recipe" => Text("loses data", Tone.Bad), "event" => Text("new", Tone.Good), _ => Text("as it is", Tone.Quiet) };

    private RecordDetail SchemaAbout() => Whole("schema", "The schema has a plan that waits", Text("needs approval", Tone.Attention),
        [
            new("Model", Text("a41f09c2, built 2026-12-29 13:58")), new("Database", Text("77be1d30, applied 2026-12-11 08:02")), new("Types", Number(content.Types.Count)),
            new("Plan", Text("3 types change, and one change loses data", Tone.Attention)), new("Applied by", Text("the next deploy, once someone approves it")),
        ],
        [
            new ChangesSection("plan", "Plan",
            [
                new("article", Text("update"), new RecordTarget("schema", "article"), [new("fields.lead", null, "text, localized, at most 300 characters"), new("fields.kind", "news, feature, guide, interview", "news, feature, guide, interview, opinion")]) { Notes = [Text("The search index is built again, which takes about 4 minutes.", Tone.Attention)] },
                new("recipe", Text("update"), new RecordTarget("schema", "recipe"), [new("fields.minutes", "text", "number"), new("fields.servings", "number", null)]) { Notes = [Text("The values of servings in 231 entries are lost.", Tone.Bad), Text("9 values of minutes aren't numbers and become empty.", Tone.Bad)] },
                new("event", Text("create", Tone.Good), new RecordTarget("schema", "event"), [new("fields.name", null, "text, required"), new("fields.startsAt", null, "date with time, required")]),
            ]) { Total = 3 },
            new RecordsSection("applied", "Applied before", [new("at", ColumnKind.Date), new("by", ColumnKind.Enum), new("summary", ColumnKind.Text)],
                [.. Enumerable.Range(0, 6).Select(i => new Record(null, [At(Now.AddDays(-18 - i * 11)), Text(People[i % 5]), Text(i == 1 ? "Adds letter.likes and image.width, makes author.email required, and removes six fields of plantRecord that nobody has used since the old site" : "Adds a field to docPage")]))]),
        ]);

    private RecordDetail Type(string key)
    {
        var t = content.Types.Find(t => t.Key == key)?.Info ?? throw Missing("type " + key);
        return Whole(key, key, PlanOf(key), [new("Label", Text(t.Label)), new("Kind", Text(t.Kind)), new("Description", Text(t.Description)), new("Entries", t.Count is { } n ? Number(n) : Unknown)],
            [new RecordsSection("fields", "Fields", [new("field", ColumnKind.Text), new("kind", ColumnKind.Enum), new("required", ColumnKind.Boolean), new("localized", ColumnKind.Boolean)],
                [.. t.Fields.Select(f => new Record(null, [Text(f.Key), Text(f.Kind), Text(f.Required ? "yes" : "no", f.Required ? Tone.Plain : Tone.Quiet), Text(f.Localized ? "yes" : "no", Tone.Quiet)]))])]);
    }

    // Jobs.

    private static bool JobFailed(int i) => i > 1 && i % 11 == 6;
    private static Value JobState(int i) => i == 0 ? Text("waiting", Tone.Quiet) : i == 1 ? Text("running", Tone.Attention) : JobFailed(i) ? Text("failed", Tone.Bad) : Text("done", Tone.Good);
    private static string Trouble(int i) => i % 2 == 0 ? "The address answered 503 after 30 seconds, five times in a row" : "The image couldn't be read: unexpected end of the file\nat byte 1,048,576";
    private static RecordDetail JobsAbout() => Whole("jobs", "The scheduler runs", Text("running", Tone.Good),
        [new("Host", Text("web-2")), new("Since", At(Now.AddDays(-3), true)), new("Last sign of life", At(Now.AddSeconds(-4), true)), new("Waiting", Number(1)), new("Failed today", Number(12, Tone.Bad))],
        [new RecordsSection("schedules", "Schedules", [new("job", ColumnKind.Text), new("when", ColumnKind.Text), new("nextAt", ColumnKind.Date)], [.. JobNames.Select((n, i) => new Record(null, [Text(n), Text(i % 2 == 0 ? "every minute" : "at 03:00"), At(Now.AddMinutes(1 + i * 40))]))])]);

    private RecordDetail Job(int i)
    {
        var name = JobNames[i * 5 % 7];
        List<Fact> facts = [new("Started", i == 0 ? None : At(Now.AddMinutes(-i * 3), true)), new("Took", i < 2 ? None : i % 41 == 5 ? Unknown : Took(40 + i * 7919 % 9000)), new("Host", Text("web-" + (1 + i % 2)))];
        if (JobFailed(i)) { facts.Add(new("Message", Text(Trouble(i), Tone.Bad))); }
        if (name == "publish-scheduled") { facts.Add(new("Changeset", new(ChangesetTitle(1), Target: new RecordTarget("changesets", ChangesetId(1))))); }
        if (name == "webhook-delivery") { facts.Add(new("Webhook", new(Hook(1), Target: new RecordTarget("webhooks", "webhook-1")))); }
        facts.Add(new("About", Entry("article", i * 3)));
        return Whole("job-" + (Jobs - i), name, JobState(i), facts,
        [
            new RecordsSection("attempts", "Attempts", [new("attempt", ColumnKind.Number), new("at", ColumnKind.Date), new("state", ColumnKind.Status), new("message", ColumnKind.Text)],
                [.. Enumerable.Range(1, JobFailed(i) ? 5 : 1).Select(n => new Record(null, [Number(n), At(Now.AddMinutes(-i * 3 + n), true), JobState(i), Text(JobFailed(i) ? Trouble(i) : null)]))]),
            i % 5 == 4 ? new TextSection("log", "Log", "") { Note = "The log couldn't be read: the host has thrown it away." } : Log(0),
        ]);
    }

    private static TextSection Log(int from)
    {
        const int lines = 400, all = 3_000;
        var b = new StringBuilder();
        for (var n = from; n < Math.Min(all, from + lines); n++)
        {
            b.Append(Now.AddMilliseconds(n * 37).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(n % 90 == 71 ? "  warn  " : "  info  ")
                .Append(n % 90 == 71 ? "The answer took 2,140 ms, which is longer than the 1,000 ms that are usual for this address. It is tried again after a pause of 5 seconds" : $"batch {n / 8 + 1}: {n * 7919 % 400} entries, {n * 31 % 90} changed").Append('\n');
        }
        return new("log", "Log", b.ToString()) { Next = from + lines < all ? (from + lines).ToString(CultureInfo.InvariantCulture) : null };
    }

    // Handlers, webhooks and redirects.

    private static string Handler(int i) => new[] { "PurgeThePageCache", "SendTheNewsletter", "ExportToTheArchive", "WarmTheSearch", "TellTheEditors", "MakeSmallImages", "CountTheWords", "OldImport", "PostToTheBoard" }[i];
    private static string Hook(int i) => new[] { "Site build", "Ferry company", "Chat", "Old site" }[i];
    private static string HookUrl(int i) => new[] { "https://build.example.com/hooks/7f3a", "https://ferries.example.org/api/v2/partners/library/content-changed", "https://chat.example.com/in/aronia", "https://old.example.net/purge" }[i];

    private RecordDetail HandlerDetail(int i) => Whole("handler-" + i, Handler(i), i == 2 ? Text("stopped", Tone.Bad) : i == 5 ? Text("behind", Tone.Attention) : Text("running", Tone.Good),
        [new("Event", Text(i % 3 == 0 ? "entry.published" : "asset.created")), new("Behind", i == 7 ? Unknown : Number(i == 2 ? 1_204 : 0)), new("Stopped at", i == 2 ? Entry("article", 88) : None)],
        [
            new TextSection("error", "Latest error", i == 2 ? "System.IO.IOException: The disk is full.\n   at Example.Site.ExportToTheArchive.HandleAsync(EntryPublished e, CancellationToken ct)\n   at Aronia.Events.Dispatcher.RunAsync()" : "") { Note = i == 2 ? null : "It has not failed since the host started." },
            new RecordsSection("runs", "Runs", [new("at", ColumnKind.Date)], []) { Note = "The runs couldn't be read: the host took too long to answer. Refresh to try again." },
        ]);

    private static RecordDetail Webhook(int i) => Whole("webhook-" + i, Hook(i), i == 1 ? Text("failing", Tone.Bad) : i == 3 ? Text("off", Tone.Quiet) : Text("on", Tone.Good),
        [new("Address", Text(HookUrl(i))), new("Events", Text("entry.published, entry.unpublished, changeset.published")), new("Signed", Text("yes"))], [DeliveriesOf(i, 0)]);

    private static RecordsSection DeliveriesOf(int i, int from)
    {
        const int size = 60;
        var count = i == 3 ? 0 : Deliveries;
        return new("deliveries", "Deliveries", [new("at", ColumnKind.Date), new("event", ColumnKind.Enum), new("status", ColumnKind.Number), new("took", ColumnKind.Number), new("answer", ColumnKind.Text), new("job", ColumnKind.Ref)],
            [.. Enumerable.Range(from, Math.Max(0, Math.Min(count, from + size) - from)).Select(n =>
            {
                var bad = i == 1 && n % 4 != 3;
                return new Record(null, [At(Now.AddMinutes(-n * 11 - 4), true), Text(n % 3 == 0 ? "changeset.published" : "entry.published"), Number(bad ? 503 : 200, bad ? Tone.Bad : Tone.Good), Took(bad ? 30_000 : 80 + n * 37 % 300),
                    Text(bad ? "<html><head><title>503 Service Temporarily Unavailable</title></head><body><center><h1>503 Service Temporarily Unavailable</h1></center></body></html>" : "ok"),
                    new("job-" + (Jobs - 3 - n * 7), Target: new RecordTarget("jobs", "job-" + (Jobs - 3 - n * 7)))]);
            })]) { Total = count, Next = from + size < count ? (from + size).ToString(CultureInfo.InvariantCulture) : null, Note = count == 0 ? "Nothing has been sent." : null };
    }

    private RecordDetail RedirectsAbout() => Whole("redirects", "Redirects", null, [new("In all", Number(content["redirect"].Count)), new("To other sites", Number(547)), new("Hits are counted since", At(Now.AddDays(-90)))], []);

    /// <summary>A detail with the JSON a host would have given for it.</summary>
    private static RecordDetail Whole(string id, string title, Value? state, IReadOnlyList<Fact> facts, IReadOnlyList<Section> sections)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("id", id);
            w.WriteString("title", title);
            w.WriteString("state", state?.Text);
            foreach (var f in facts) { w.WriteString(char.ToLowerInvariant(f.Label[0]) + f.Label[1..].Replace(" ", ""), f.Value.Text); }
            foreach (var s in sections.OfType<ChangesSection>())
            {
                w.WriteStartArray(s.Key);
                foreach (var c in s.Changes)
                {
                    w.WriteStartObject();
                    w.WriteString("action", c.Action.Text);
                    if (c.Target is EntryTarget e) { w.WriteString("entry", e.Entry.Id); w.WriteString("locale", e.Locale); }
                    foreach (var f in c.Fields) { w.WriteStartObject(f.Key); w.WriteString("before", f.Published); w.WriteString("after", f.Draft); w.WriteEndObject(); }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        return new(id, title, state, facts, sections, Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length));
    }
}
