using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace Aronia.DevTools.Demo;

/// <summary>What the made-up hosts have besides content. Together they show every part of the contract: pages, long lists and texts, links, values nobody knows, and sections that fail.</summary>
public sealed class DemoListings(DemoContent content, string kind, string hostName, DemoRestored restored)
{
    private static readonly DateTime Now = new(2026, 12, 29, 14, 20, 0, DateTimeKind.Utc);
    private static readonly string[] People = ["Ines Moe", "Tomas Berg", "Priya Nair", "Jonas Lie", "Claude"];
    private static readonly string[] Subjects = ["Winter opening hours", "New author pages", "Fix the harbour series", "Spring programme", "Correct image texts", "Move the archive", "Letters, week 51", "Rename the tags", "Front page for the holidays", "Ferry timetable"];
    private static readonly string[] JobNames = DemoOperations.JobNames;
    private const int Changesets = 312, Deliveries = 640, Handlers = 9;
    public const int Jobs = 2_350;

    public IReadOnlyList<Listing> All { get; } =
    [
        new("changesets", "Changesets", "Changes that are published together."),
        new("schema", "Schema", "The content types, and what the next deploy changes in them."),
        new("jobs", "Jobs", "Work the host does in the background, newest first."),
        new("handlers", "Handlers", "Code of the site that runs when something happens."),
        new("webhooks", "Webhooks", "Addresses that are told when something happens."),
        new("redirects", "Redirects", "Addresses that lead to another page."),
        new("sync", "Sync", "The environments this one pulls from or that have pushed here, and the database's restored state."),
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
            "handlers" => Page([new("name", ColumnKind.Text), new("state", ColumnKind.Status), new("events", ColumnKind.Text), new("pending", ColumnKind.Number), new("oldestPendingAt", ColumnKind.Date), new("parked", ColumnKind.Number),
                    new("retrying", ColumnKind.Number), new("replaying", ColumnKind.Number), new("waitingOn", ColumnKind.Text), new("cursorUpdatedAt", ColumnKind.Date)],
                Handlers, 100, after, i => new(Handler(i), [Text(Handler(i)), HandlerState(i), Text(HandlerEvents(i)), Pending(i), OldestPending(i), Parked(i), Number(i == 5 ? 1 : 0), Number(0), Text(WaitingOn(i)), CursorAt(i)]), HandlersAbout()),
            "webhooks" => Page([new("name", ColumnKind.Text), new("url", ColumnKind.Text), new("state", ColumnKind.Status), new("lastStatus", ColumnKind.Number), new("lastDeliveryAt", ColumnKind.Date)],
                none ? 0 : 4, 100, after, i => new("webhook-" + i, [Text(Hook(i)), Text(HookUrl(i)), i == 1 ? Text("failing", Tone.Bad) : i == 3 ? Text("off", Tone.Quiet) : Text("on", Tone.Good), i == 3 ? None : Number(i == 1 ? 503 : 200, i == 1 ? Tone.Bad : Tone.Plain), i == 3 ? None : At(Now.AddMinutes(-4 - i * 31), true)])),
            "redirects" => Page([new("from", ColumnKind.Text), new("to", ColumnKind.Ref), new("code", ColumnKind.Enum), new("hits", ColumnKind.Number)],
                content["redirect"].Count, 100, after, i => new(null, [Text(content["redirect"].Title(i)), i % 17 == 4 ? Text("https://www.example.org/old-archive/" + i) : Entry("article", i * 31), Text(i % 5 == 0 ? "302" : "301"), i % 23 == 0 ? Unknown : Number(i * 7919 % 4000)]), RedirectsAbout()),
            "sync" => ReadSync(),
            _ => throw Missing("listing " + listing),
        };
    }

    public RecordDetail Record(string listing, string id)
    {
        var detail = listing switch
        {
            "changesets" => Changeset(Index(id, "cs-", Changesets, 1000)),
            "schema" => Type(id),
            "jobs" when id.StartsWith("run:", StringComparison.Ordinal) => Run(id["run:".Length..]),
            "jobs" => Job(Jobs - (int.TryParse(id.Replace("job-", ""), out var n) && n is > 0 and <= Jobs ? n : throw Missing("job " + id))),
            "handlers" => HandlerDetail(Enumerable.Range(0, Handlers).Where(i => Handler(i) == id).DefaultIfEmpty(-1).First() is >= 0 and var h ? h : throw Missing("handler " + id)),
            "webhooks" => Webhook(Index(id, "webhook-", 4)),
            "sync" => SyncRecord(id),
            _ => throw Missing($"record {id} in {listing}"),
        };
        if (listing == "sync")
        {
            return detail;
        }
        var actions = DemoActions.ForRecord(listing, id);
        return actions.Count == 0 ? detail : detail with { Actions = actions };
    }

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
    public static string ChangesetTitle(int i) => i == 4 ? "港の図書館 and the letters 🎶" : i == 9 ? "Everything that the reading group found while it went through the archive from the beginning, article by article, in the autumn" : Subjects[i * 3 % 10] + (i > 9 ? $", part {i / 10 + 1}" : "");
    public static string ChangesetOwner(int i) => People[i * 7 % 5];
    public static DateTimeOffset ChangesetUpdated(int i) => Now.AddMinutes(-i * 137 - 12);
    public static int ChangeCount(int i) => i switch { 0 => 7, 1 => 1_240, 3 => 0, _ => 1 + i * 13 % 48 };
    public static Value ChangesetState(int i) => i == 0 ? Text("conflicts", Tone.Bad) : (i % 6) switch { 1 => Text("scheduled", Tone.Attention), 2 => Text("approved", Tone.Good), 3 => Text("open"), 4 when i > 4 => Text("discarded", Tone.Quiet), 5 => Text("in review", Tone.Attention), _ => i < 6 ? Text("open") : Text("published", Tone.Good) };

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

    /// <summary>The entry that a changeset's change is about.</summary>
    public static (string Type, int Row) Changed(int i, int n) => (n % 5 == 3 ? "docPage" : n % 7 == 5 ? "landingPage" : "article", i * 401 + n * 17 + 1);

    private Change Change(int i, int n)
    {
        var (type, row) = Changed(i, n);
        var entry = Entry(type, row, n % 4 == 2 ? "nb" : "en", DemoChangesets.IdOf(i).ToString());
        var title = entry.Text!;
        var body = string.Concat(Enumerable.Range(0, 14).Select(s => content["article"].Find("body")!.Line(row + s * 24 + 1) ?? Hours));
        return (n % 7) switch
        {
            0 => new(title, Text("update"), entry.Target,
                [new("heading", title, title.Replace("The ", "Our ") + " this winter"), new("body", body + Hours + body, body + Hours.Replace("ten to six", "twelve to five").Replace("three", "two") + body), new("words", "1,240", "1,238")])
                { Notes = i == 0 ? [Text("Conflict in heading: someone published another value after this change was made. Choose one of them before you publish.", Tone.Bad)] : [] },
            1 => new(title, Text("create", Tone.Good), entry.Target, [new("heading", null, title), new("kind", null, "news"), new("body", null, body), new("hero", null, null)]),
            2 => new(title, Text("update"), entry.Target, [new("[nb] lead", "Opent hele vinteren", "Åpent hele vinteren, også på søndager"), new("[nb] sections[1].fields.callToAction.label", "Les meir", "Les mer"), new("showInMenu", "false", "true")]),
            3 => new(title, Text("unpublish", Tone.Attention), entry.Target, []) { Notes = [Text("3 published entries refer to this one and will have a link that leads nowhere.", Tone.Attention)] },
            4 => new(title, Text("update"), entry.Target, [new("tags", "Craft, Harbour, Transport, Archives", "Craft, Transport, Archives, Winter"), new("author", "Tomas Berg", null), new("publishedOn", "2026-11-02", "2027-01-02")]),
            5 => new(title, Text("update"), entry.Target, [new("sections[2].fields.text", Hours, string.Concat(Enumerable.Repeat("Come in from the cold and sit by the window with a book about boats. ", 60)))]),
            _ => new(title, Text("delete", Tone.Bad), entry.Target, []) { Notes = [Text("Also: unpublish [nb]")] },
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
            // One change for each step and no fields, as the host's plan has them.
            new ChangesSection("plan", "Pending plan",
            [
                Step("article.lead", "addField", "Add the field 'lead'"), Step("article.kind", "alterField", "Change the choices of 'kind'"), Step("article.readingTime", "index", "Index 'readingTime'", affected: 1_240),
                Step("recipe.servings", "prune", "Remove the values of 'servings', which the model no longer has", affected: 212, destructive: true, breaking: true), Step("recipe.minutes", "unsupported", "'minutes' changes from text to number", breaking: true),
                Step("event", "addType", "Add the type 'event'"), Step("author.email", "require", "Require 'email'", affected: 1, breaking: true), Step("docs.landingPage", "route", "Change the address of 'landingPage'"), Step("members", "addGroup", "Add the group 'members'"),
            ]) { Total = 9 },
            new RecordsSection("applied", "Applied before", [new("at", ColumnKind.Date), new("by", ColumnKind.Enum), new("summary", ColumnKind.Text)],
                [.. Enumerable.Range(0, 6).Select(i => new Record(null, [At(Now.AddDays(-18 - i * 11)), Text(People[i % 5]), Text(i == 1 ? "Adds letter.likes and image.width, makes author.email required, and removes six fields of plantRecord that nobody has used since the old site" : "Adds a field to docPage")]))]),
        ]);

    private static Change Step(string title, string kind, string description, int? affected = null, bool destructive = false, bool breaking = false) =>
        new(title, Text(kind, destructive || kind == "unsupported" ? Tone.Bad : breaking ? Tone.Attention : Tone.Plain), title.Split('.')[0] is "article" or "recipe" or "event" or "author" ? new RecordTarget("schema", title.Split('.')[0]) : null, [])
        {
            Notes = [Text(description), .. affected is { } n ? [Text($"{n:N0} {(n == 1 ? "entry" : "entries")} affected")] : Array.Empty<Value>(), .. destructive ? [Text("Destructive: it removes stored data or widens who can read it.", Tone.Bad)] : Array.Empty<Value>(), .. breaking ? [Text("Breaking for consumers: front ends built against the previous manifest may stop working.", Tone.Attention)] : Array.Empty<Value>()],
        };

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
        [new RecordsSection("schedules", "Schedules", [new("job", ColumnKind.Text), new("when", ColumnKind.Text), new("nextAt", ColumnKind.Date), new("latestRun", ColumnKind.Id)],
            [.. JobNames.Select((n, i) => new Record(null, [Text(n), Text(i % 2 == 0 ? "every minute" : "at 03:00"), At(Now.AddMinutes(1 + i * 40)), i == 0 ? new(EventId(90), Target: new RecordTarget("jobs", "run:" + EventId(90))) : None]))])]);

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

    // The handlers have the shape a real host gives: many facts, and columns that seldom have a value.
    private static Value HandlerState(int i) => i switch { 2 => Text("parked", Tone.Attention), 5 => Text("retrying", Tone.Attention), 7 => Text("no longer declared", Tone.Attention), _ => Text("up to date", Tone.Good) };
    private static string HandlerEvents(int i) => (i % 3) switch { 0 => "entry.published, entry.unpublished", 1 => "changeset.published", _ => "asset.created" };
    private static Value Pending(int i) => i == 7 ? None : Number(i == 2 ? 1_204 : i == 5 ? 37 : 0);
    private static Value OldestPending(int i) => i == 2 ? At(Now.AddDays(-2)) : i == 5 ? At(Now.AddMinutes(-9)) : None;
    private static Value Parked(int i) => Number(i == 2 ? 3 : 0, i == 2 ? Tone.Attention : Tone.Plain);
    private static Value CursorAt(int i) => i == 7 ? None : At(Now.AddMinutes(-i * 19 - 1));
    private static string EventId(int i) => new Guid(i * 7919 + 1, 0x4a1c, 0x7d20, 0x8b, 0x11, 0x5e, 0x90, 0x3c, 0x42, 0x77, 0x01).ToString();
    private const string DiskFull = "System.IO.IOException: The disk is full.\n   at Example.Site.ExportToTheArchive.HandleAsync(AssetCreated e, CancellationToken ct)\n   at Aronia.Events.Dispatcher.RunAsync()";
    private static string? WaitingOn(int i) => i switch { 2 => $"asset.created {EventId(2)} (failed 5 time(s): {DiskFull.Split('\n')[0]})", 5 => $"asset.created {EventId(5)} (failed 2 time(s): The address answered 503)", _ => null };

    private static RecordDetail HandlersAbout() => Whole("handlers", "Event handlers", Text("runner on", Tone.Good), [new("Runner", Text("on", Tone.Good)), new("Restored", Text("no"))], []);

    private static RecordDetail HandlerDetail(int i) => Whole(Handler(i), Handler(i), HandlerState(i),
        [
            .. i is 2 or 5 ? [new Fact("Waiting on", Text(WaitingOn(i)))] : Array.Empty<Fact>(), .. i == 7 ? [] : new Fact[] { new("Pending", Pending(i)) }, .. i is 2 or 5 ? [new Fact("Oldest pending", OldestPending(i))] : Array.Empty<Fact>(),
            new("Parked", Parked(i)), new("Retrying", Number(i == 5 ? 1 : 0, i == 5 ? Tone.Attention : Tone.Plain)), new("Replaying", Number(0)), new("Declared", Text(i == 7 ? "no" : "yes", i == 7 ? Tone.Attention : Tone.Plain)),
            .. i == 2 ? [new Fact("Description", Text("Copies every new image to the archive's disk"))] : Array.Empty<Fact>(), new("Events", Text(HandlerEvents(i))), new("Sites", Text("all")), new("Types", Text("all")), new("Kinds", Text("all")), new("Locales", Text("all")),
            new("On failure", Text(i == 2 ? "park" : "retry")), new("Max attempts", Number(5)), new("Timeout (s)", Number(30)), new("Runs when restored", Text("no")),
            .. i == 7 ? [] : new Fact[] { new("Cursor", Text(EventId(40 + i))), new("Cursor updated", CursorAt(i)) },
        ],
        [
            .. i == 2 ? [new TextSection("error", "Latest error", DiskFull)] : Array.Empty<Section>(),
            new RecordsSection("failures", "Failures",
                [
                    new("event", ColumnKind.Id), new("eventType", ColumnKind.Text), new("state", ColumnKind.Status), new("error", ColumnKind.Text), new("attempts", ColumnKind.Number), new("reason", ColumnKind.Text),
                    new("firstFailedAt", ColumnKind.Date), new("lastFailedAt", ColumnKind.Date), new("nextAttemptAt", ColumnKind.Date),
                ],
                [.. Enumerable.Range(0, i == 2 ? 3 : i == 5 ? 1 : 0).Select(n => new Record(null, [Text(EventId(i + n)), Text("asset.created"), HandlerState(i), Text(i == 2 ? DiskFull : "The address answered 503", Tone.Bad), Number(i == 2 ? 5 : 2), None, At(Now.AddDays(-2).AddMinutes(n)), At(Now.AddDays(-1).AddMinutes(n)), i == 5 ? At(Now.AddMinutes(4)) : None]))])
            {
                Note = i switch { 2 or 5 => null, 4 => "The host took too long to answer. Refresh to try again.", _ => "No failures." }, NoteTone = i == 4 ? Tone.Bad : Tone.Quiet,
            },
        ]);

    /// <summary>A job's run, which is in no list. It is asked for as <c>run:</c> and its id, and the answer has the id alone.</summary>
    private static RecordDetail Run(string id) => Whole(id, "publish-scheduled", Text("failed", Tone.Bad),
        [
            new("Run", Text(id)), new("Job", Text("publish-scheduled")), new("State", Text("failed", Tone.Bad)), new("Trigger", Text("schedule")), new("Attempts", Number(3)), new("Actor", Text("system")), new("Created", At(Now.AddMinutes(-41))),
            new("Started", At(Now.AddMinutes(-41))), new("Finished", At(Now.AddMinutes(-40))), new("Not before", None), new("Key", None), new("Concurrency key", Text("publish-scheduled")), new("Error", Text("The changeset has conflicts.", Tone.Bad)),
        ],
        [new TextSection("log", "Log", "Error: The changeset has conflicts.\n\nInput:\n{\n  \"changeset\": \"cs-1000\"\n}")]);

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

    private static readonly string ExampleChangeset = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c000000";
    private const string StagingId = "0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
    private const string ProductionId = "0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e02";

    private RecordList ReadSync()
    {
        using var sources = JsonDocument.Parse(SyncSourcesJson(kind, hostName));
        using var status = JsonDocument.Parse(SystemStatusJson(hostName, kind, restored.Is, restored.From, restored.Kind));
        IReadOnlyList<DetailAction> actions =
        [
            .. restored.Is ? [new OperationAction("Adopt database", new OperationCall(Adopt.Name, "{}"))] : (OperationAction[])[],
            Action("Pull", SyncPull.Name, "{}"), Action("Fetch files", FetchFiles.Name, "{}"),
            .. PushAction.For(restored.Is, takes: true),
        ];
        return SyncListing.Read(sources.RootElement, status.RootElement, actions: actions);
    }

    private OperationAction Action(string label, string operation, string json) =>
        new(label, new OperationCall(operation, json)) { Off = RestoredMode.Off(operation, RestoredMode.Quiet(restored.Is, kind)) };

    private RecordDetail SyncRecord(string id)
    {
        using var document = JsonDocument.Parse(SyncSourcesJson(kind, hostName));
        var root = document.RootElement;
        JsonElement found = default;
        var exists = false;
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && Str(item, "name") == id)
                {
                    found = item;
                    exists = true;
                    break;
                }
            }
        }
        string? direction, envName, envId, envKind, cursor, pending;
        bool? caughtUp;
        long lastSynced, lastPublished;
        string json;
        if (exists)
        {
            direction = Str(found, "direction");
            cursor = Str(found, "cursor");
            pending = Str(found, "pendingChangeset");
            caughtUp = found.TryGetProperty("caughtUp", out var caught) && caught.ValueKind is JsonValueKind.True or JsonValueKind.False ? caught.GetBoolean() : null;
            lastSynced = Ticks(found, "lastSyncedAt");
            lastPublished = Ticks(found, "lastPublishedAt");
            var environment = found.TryGetProperty("environment", out var env) && env.ValueKind == JsonValueKind.Object ? env : default;
            envName = environment.ValueKind == JsonValueKind.Object ? Str(environment, "name") : null;
            envId = environment.ValueKind == JsonValueKind.Object ? Str(environment, "id") : null;
            envKind = environment.ValueKind == JsonValueKind.Object ? Str(environment, "kind") : null;
            json = Indented(found);
        }
        else
        {
            var configured = root.TryGetProperty("configured", out var list) && list.ValueKind == JsonValueKind.Array
                && list.EnumerateArray().Any(i => i.ValueKind == JsonValueKind.String && i.GetString() == id);
            if (!configured)
            {
                throw Missing("sync source " + id);
            }
            (direction, envName, envId, envKind, cursor, pending, caughtUp, lastSynced, lastPublished) =
                ("pull", id, null, null, null, null, false, 0, 0);
            json = "{\"name\":" + DemoOperations.JsonText(id)
                + ",\"direction\":\"pull\",\"environment\":null,\"cursor\":null,\"pendingChangeset\":null,\"caughtUp\":false"
                + ",\"lastSyncedAt\":null,\"lastPublishedAt\":null}";
        }
        var (state, tone) = SyncListing.StateOf(pending, caughtUp, lastSynced, lastPublished);
        var facts = new List<Fact>
        {
            new("Name", Text(id)),
            new("Environment", Text(envName ?? id)),
            new("Environment id", Text(envId)),
            new("Direction", Text(SyncListing.DirectionText(direction))),
            new("State", Text(state, tone)),
            new("Cursor", Text(cursor)),
            new("Last synced", lastSynced == 0 ? None : At(new DateTime(lastSynced, DateTimeKind.Utc), true)),
            new("Last published", lastPublished == 0 ? None : At(new DateTime(lastPublished, DateTimeKind.Utc), true)),
            new("Pending changeset", pending is { Length: > 0 } ? Text(pending, Tone.Attention) : Text("None")),
            new("Caught up", Text(caughtUp == true ? "yes" : caughtUp == false ? "no" : null)),
        };
        var actions = direction == "pull"
            ? (IReadOnlyList<DetailAction>)
            [
                Action("Pull from here", SyncPull.Name, $"{{\"source\":{DemoOperations.JsonText(id)}}}"),
                Action("Fetch files from here", FetchFiles.Name, $"{{\"source\":{DemoOperations.JsonText(id)}}}"),
            ]
            : [];
        return new RecordDetail(id, envName ?? id, Text(state, tone), facts, [], json) { Actions = actions };
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long Ticks(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? at.UtcTicks
            : 0;

    private static string Indented(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            value.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>The made-up answer of sync.sources, in the host's own shape.</summary>
    public static string SyncSourcesJson(string kind, string hostName) => Write(w =>
    {
        w.WriteStartObject();
        w.WriteStartArray("items");
        var items = hostName switch
        {
            "production" => new[]
            {
                new SyncRow("staging", "push", StagingId, "staging", "staging", "1200.44", ExampleChangeset, true,
                    "2026-12-29T13:55:00Z", "2026-12-29T13:55:00Z"),
            },
            "staging" => new[]
            {
                new SyncRow("production", "pull", ProductionId, "production", "production", "812.4410", null, true,
                    "2026-12-29T12:40:00Z", "2026-12-29T12:40:00Z"),
            },
            "partner" => new[]
            {
                new SyncRow("staging", "pull", StagingId, "staging", "staging", "640.12", null, true,
                    "2026-12-29T09:20:00Z", "2026-12-29T09:20:00Z"),
            },
            _ => new[]
            {
                new SyncRow("staging", "pull", StagingId, "staging", "staging", "812.4410", null, true,
                    "2026-12-29T13:40:00Z", "2026-12-29T13:40:00Z"),
                new SyncRow("production", "push", ProductionId, "production", "production", "905.12", null, true,
                    "2026-12-29T12:10:00Z", "2026-12-29T12:10:00Z"),
            },
        };
        foreach (var row in items)
        {
            w.WriteStartObject();
            w.WriteString("name", row.Name);
            w.WriteString("direction", row.Direction);
            w.WriteStartObject("environment");
            w.WriteString("id", row.EnvironmentId);
            w.WriteString("name", row.EnvironmentName);
            w.WriteString("kind", row.EnvironmentKind);
            w.WriteEndObject();
            w.WriteString("cursor", row.Cursor);
            if (row.PendingChangeset is null) { w.WriteNull("pendingChangeset"); } else { w.WriteString("pendingChangeset", row.PendingChangeset); }
            w.WriteBoolean("caughtUp", row.CaughtUp);
            w.WriteString("lastSyncedAt", row.LastSyncedAt);
            if (row.LastPublishedAt is null) { w.WriteNull("lastPublishedAt"); } else { w.WriteString("lastPublishedAt", row.LastPublishedAt); }
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("configured");
        var configured = hostName switch { "local" => new[] { "staging" }, "staging" => new[] { "archive", "production" }, "partner" => new[] { "staging" }, _ => Array.Empty<string>() };
        foreach (var name in configured) { w.WriteStringValue(name); }
        w.WriteEndArray();
        w.WriteEndObject();
    });

    private sealed record SyncRow(string Name, string Direction, string EnvironmentId, string EnvironmentName, string EnvironmentKind,
        string? Cursor, string? PendingChangeset, bool CaughtUp, string LastSyncedAt, string? LastPublishedAt);

    /// <summary>The made-up answer of system.status, in the host's own shape.</summary>
    public static string SystemStatusJson(string hostName, string kind, bool restored, string? restoredFrom, string? restoredFromKind) => Write(w =>
    {
        var outboundOn = !restored || kind == "production";
        w.WriteStartObject();
        w.WriteString("environment", kind);
        w.WriteStartArray("roles");
        w.WriteStringValue("web");
        w.WriteStringValue("worker");
        w.WriteEndArray();
        w.WriteStartObject("scheduler");
        w.WriteBoolean("on", true);
        w.WriteBoolean("jobs", true);
        w.WriteEndObject();
        w.WriteStartObject("schema");
        w.WriteString("hash", "sha256:demo-schema");
        w.WriteBoolean("applied", true);
        w.WriteBoolean("pending", false);
        w.WriteEndObject();
        w.WriteStartArray("consumers");
        foreach (var (name, pending, oldest) in new[]
        {
            ("webhook-dispatcher", 0L, (string?)null),
            ("search-indexer", 24L, "2026-12-29T13:50:00Z"),
            ("vector-indexer", 10_000L, "2026-12-28T22:00:00Z"),
        })
        {
            w.WriteStartObject();
            w.WriteString("name", name);
            w.WriteNumber("pending", pending);
            if (oldest is null) { w.WriteNull("oldestPendingAt"); } else { w.WriteString("oldestPendingAt", oldest); }
            w.WriteString("updatedAt", "2026-12-29T14:18:00Z");
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteString("restored", !restored ? "no" : outboundOn ? "restoredOutboundOn" : "restored");
        w.WriteStartObject("identity");
        w.WriteString("id", hostName switch { "staging" => StagingId, "production" => ProductionId, _ => "0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e00" });
        w.WriteString("name", restored && restoredFrom is not null ? restoredFrom : hostName);
        w.WriteString("kind", restored && restoredFromKind is not null ? restoredFromKind : kind);
        w.WriteString("createdAt", "2026-12-01T09:00:00Z");
        w.WriteNull("adoptedAt");
        w.WriteString("configuredName", hostName);
        w.WriteString("configuredKind", kind);
        w.WriteBoolean("restored", restored);
        w.WriteBoolean("outboundOn", outboundOn);
        w.WriteNull("adoptedFrom");
        w.WriteNull("quieted");
        w.WriteEndObject();
        w.WriteStartObject("addresses");
        w.WriteStartArray("shared");
        w.WriteEndArray();
        w.WriteStartArray("reserved");
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteNull("connections");
        w.WriteStartObject("storage");
        w.WriteString("provider", "sqlite");
        w.WriteStartArray("findings");
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteStartArray("redirects");
        w.WriteEndArray();
        w.WriteBoolean("redirectsTruncated", false);
        w.WriteEndObject();
    });

    private static string Write(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            write(writer);
        }
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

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
