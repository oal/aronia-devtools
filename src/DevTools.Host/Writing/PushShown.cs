using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>An entry that the target didn't take, and why.</summary>
internal sealed record PushLeft(Guid Id, string Type, string? Title, string Reason, string? Detail);

/// <summary>What the check of a push shows. What a host calls something is only ever in a cell or a fact, cleaned by <see cref="PushPage.Shown"/>, and never in a sentence.</summary>
internal sealed class PushShown
{
    private readonly SourceFeed _feed;
    private readonly Identity _source;
    private readonly PushChoice _choice;
    private readonly bool _readAll, _ending, _waits, _pending, _nothingNew;
    private readonly List<PushLeft> _left;
    private readonly List<PushFile> _missing;
    private readonly Dictionary<Guid, (string? Outcome, string? Title)> _tried;
    private readonly Uri? _approval;

    public PushShown(SourceFeed feed, Identity source, string targetKind, JsonElement access, PushChoice choice, IReadOnlyList<PushPage> pages, bool readAll, bool ending, JsonElement answer, Guid? pending,
        bool waits, bool hasCursor, Uri baseUrl)
    {
        (_feed, _source, _choice, _readAll, _ending, _pending) = (feed, source, choice, readAll, ending, pending is not null);
        Pages = ending ? [] : pages;
        var step = Stepping.Text(answer, "step");
        _waits = step == "awaitingApproval" && (waits || !ending);
        _left = [.. Left(answer, pages[0].Items)];
        _missing = step == "missingBlobs" && !ending ? Missing(answer, pages[0]) is { Count: > 0 } files ? files : throw Unknown() : [];
        if (!ending && step is not ("pushed" or "upToDate" or "missingBlobs" or "awaitingApproval"))
        {
            throw Unknown();
        }
        _tried = Applied(answer);
        if (!ending && step is "pushed" or "upToDate")
        {
            // The host doesn't name what it wouldn't write.
            foreach (var item in Pages.Take(1).SelectMany(p => p.Items))
            {
                _tried.TryAdd(item.Id, ("unchanged", null));
            }
        }
        _approval = _waits ? Stepping.PageAt(baseUrl, Stepping.Text(answer, "approvalPath")) : null;
        _nothingNew = ending && !_waits && pending is null;
        var from = feed.Environment.Name;
        // An end that was tried says itself what comes of it.
        var (publishes, how) = ending && step is "published" or "awaitingApproval" ? (step == "published", "") : End(targetKind, access);
        NothingToDo = _waits ? "An earlier push waits for approval here, so nothing more can be sent before someone has approved or abandoned it."
            : _nothingNew ? hasCursor && !choice.Reset ? $"{from} has published nothing since the last push." : $"{from} has no published content to send."
            : ending || _pending || !readAll || pages.Count > 1 || _missing.Count > 0 || Sent().Exists(i => _tried.GetValueOrDefault(i.Id).Outcome != "unchanged") ? null
            : _left.Count > 0 ? $"Everything that is new in {from} is left out, so there is nothing to send." : $"Everything that was read in {from} is the same here, so there is nothing to send.";
        Told = new PushReview(feed.Environment, source.Kind, choice)
        {
            Read = Pages.SelectMany(p => p.Items).DistinctBy(i => i.Id).Count(),
            ReadAll = readAll,
            NotSent = _left.Count,
            MissingFiles = _missing.Count,
            MissingBytes = _missing.Sum(f => f.Size),
            Publishes = publishes,
            Ending = NothingToDo is not null ? ""
                : ending ? publishes ? "This publishes the changeset that an earlier push left here." : "This asks for approval of the changeset that an earlier push left here."
                : (publishes ? "When all of it is sent, it is published at once" : "When all of it is sent, it waits until someone approves it")
                    + (_pending && !choice.Reset ? ", together with what an earlier push left in the same changeset" : "") + how,
            Waits = _waits,
            CanTakeTheirs = !choice.Theirs && !ending && _left.Exists(l => l.Reason == "changedHere"),
            CanSendAll = _nothingNew && hasCursor && !choice.Reset,
        };
    }

    /// <summary>
    /// Whether the end publishes, and how the sentence that says so ends. A development host publishes a push when the person may publish and none of its rules asks for
    /// approval, and every other host waits for one. So the rights are read with each check.
    /// </summary>
    private (bool Publishes, string How) End(string kind, JsonElement access)
    {
        if (kind != "development")
        {
            return (false, ".");
        }
        var rights = Stepping.Items(access, "permissions").Select(p => p.ValueKind == JsonValueKind.String ? p.GetString() : null).ToHashSet();
        if (rights.Count == 0)
        {
            return (true, " if you may publish here. Otherwise it waits until someone approves it.");
        }
        if (!rights.Contains("content.publish"))
        {
            return (false, ", because you may not publish here.");
        }
        if (Stepping.Text(access, "publishApproval") is not null)
        {
            return (false, ", because what you publish here needs approval.");
        }
        // The rules of a type and of a site. The entries that aren't read yet may be of any type.
        var types = Pages.SelectMany(p => p.Items).Select(i => i.Type).ToHashSet();
        var asks = Stepping.Items(access, "sites").SelectMany(s => Stepping.Items(s, "types")).Concat(Stepping.Items(access, "unsited"))
            .Any(t => Stepping.Text(t, "publishApproval") is not null && (!_readAll || types.Contains(Stepping.Text(t, "type") ?? "")));
        return (true, asks ? ". If one of the entries needs approval, all of it waits for that." : ".");
    }

    public PushReview Told { get; }
    public string? NothingToDo { get; }

    /// <summary>The pages that are sent, as far as they were read.</summary>
    public IReadOnlyList<PushPage> Pages { get; }

    /// <summary>The entries to send. A source names one again on a later page when it was changed again, with the same content.</summary>
    private List<PushItem> Sent()
    {
        var left = _left.Select(l => l.Id).ToHashSet();
        return [.. Pages.SelectMany(p => p.Items).Where(i => !left.Contains(i.Id)).DistinctBy(i => i.Id)];
    }

    private int Rank(PushItem item) => _tried.GetValueOrDefault(item.Id).Outcome switch { null => 1, "unchanged" => 2, _ => 0 };

    public RecordDetail Preview()
    {
        var facts = new List<Fact>
        {
            new("From", new Value(_feed.Environment.Name)), new("Address", new Value(_feed.Environment.Url.GetLeftPart(UriPartial.Path))),
            new("Calls itself", new Value(_source.Name)), new("Kind", new Value(_source.Kind)),
        };
        var sections = new List<Section>();
        if (_left.Count > 0)
        {
            sections.Add(LeftOut(_left, _left.Count));
        }
        if (Sent() is { Count: > 0 } sent)
        {
            // Only when an entry says that it isn't for everyone.
            var limited = sent.Exists(i => i.VisibleTo is not null);
            sections.Add(new RecordsSection(PushReview.Entries, sent.TrueForAll(i => Rank(i) == 2) ? "The same here" : "Entries to send",
                [new("title", ColumnKind.Text), new("type", ColumnKind.Text), new("at the source", ColumnKind.Text), new("here", ColumnKind.Text), .. limited ? [new RecordColumn("visible to", ColumnKind.Text)] : (RecordColumn[])[]],
                // What is replaced here must not be hidden below what stays as it is.
                [.. sent.OrderBy(Rank).Select(i =>
                {
                    var (outcome, title) = _tried.GetValueOrDefault(i.Id);
                    var name = i.Title ?? title ?? i.Id.ToString();
                    return new Record(null, [new(name, Target: outcome is "updated" || (outcome == "unchanged" && i.State != "deleted") ? new EntryTarget(new EntryRef(i.Id, i.Type, name)) : null), new(i.Type),
                        new(i.State, Tone: i.State == "published" ? Tone.Plain : Tone.Attention), new(outcome ?? "not tried"), .. limited ? [new Value(i.VisibleTo ?? "no limit of its own")] : (Value[])[]]);
                })]));
        }
        if (_missing.Count > 0)
        {
            sections.Add(new RecordsSection(PushReview.Files, "Files that are missing here", [new("name", ColumnKind.Text), new("size", ColumnKind.Number), new("sha256", ColumnKind.Text)],
                [.. _missing.Select(f => new Record(null, [new(f.Name), new(HostFiles.Size(f.Size), f.Size), new(f.Sha256)]))]));
        }
        var json = Stepping.Write(w =>
        {
            w.WriteString("from", _feed.Environment.Name);
            w.WriteNumber("entriesRead", Told.Read);
            w.WriteBoolean("readAll", _readAll);
            w.WriteNumber("leftOut", _left.Count);
            w.WriteNumber("missingFiles", _missing.Count);
            w.WriteBoolean("theirs", _choice.Theirs);
            w.WriteBoolean("reset", _choice.Reset);
        });
        return new RecordDetail("", SyncPush.Name, null, facts, sections, JsonEdit.TryRead(json, out var read, out _) ? JsonValues.Pretty(read) : json)
        {
            Actions = _approval is null ? [] : [new PageAction("Approve in admin", _approval)],
        };
    }

    public IReadOnlyList<string> NotShown()
    {
        var from = _feed.Environment.Name;
        if (NothingToDo is not null)
        {
            return [];
        }
        if (_ending)
        {
            return ["What is in that changeset isn't shown. Look at it first."];
        }
        var said = new List<string>();
        var later = Pages.Skip(1).SelectMany(p => p.Files.Values).DistinctBy(f => f.Sha256).ToList();
        if (_missing.Count > 0)
        {
            said.Add("No entry was tried, because the files have to be here first. What is wrong with one is only known when it is sent.");
        }
        else if (Pages.Count > 1 || !_readAll)
        {
            said.Add(Pages[0].Items.Count == 0 ? "No entry was tried, because the first page has none. Those that were changed here are left out when it is their turn."
                : Stepping.Said($"Only the first {Pushing.Entries(Pages[0].Items.Count)} could be tried. Of the rest, those that were changed here are left out when it is their turn."));
        }
        if (!_readAll)
        {
            said.Add(Stepping.Said($"Only {Pushing.Entries(Told.Read)} of {from} were read. The rest is read and sent under this review."));
        }
        if (later.Count > 0)
        {
            said.Add(Stepping.Said($"The entries after the first page name {Stepping.Count(later.Count, "file")}, {HostFiles.Size(later.Sum(f => f.Size))}. Those that aren't here are sent too."));
        }
        if (_left.Count > 0)
        {
            said.Add($"An entry that is left out now isn't sent by the next push either, unless it changes again in {from} or everything is sent again.");
        }
        if (Pages.Any(p => p.Scrubbed))
        {
            said.Add($"{from} hides personal data in what it gives, so placeholders are sent in its place.");
        }
        if (_choice.Reset && _pending)
        {
            said.Add("An earlier push left a changeset here, which stays as it is. This one makes another, and leaves out the entries that are in the old one. Abandon that first to have them sent.");
        }
        return said;
    }

    public static Guid? Changeset(JsonElement answer) => answer.ValueKind == JsonValueKind.Object ? JsonValues.GuidOf(answer, "changeset") : null;

    /// <summary>What was done with each entry. The host has a step for each language and more, of which the one that changed most counts.</summary>
    public static Dictionary<Guid, (string? Outcome, string? Title)> Applied(JsonElement answer) =>
        Stepping.Items(answer, "applied").Where(a => JsonValues.GuidOf(a, "entry") is not null).GroupBy(a => JsonValues.GuidOf(a, "entry")!.Value)
            .ToDictionary(g => g.Key, g => (PushPage.Shown(g.Select(a => Stepping.Text(a, "outcome")).MinBy(o => o switch { "created" => 0, "unchanged" => 2, _ => 1 })), PushPage.Shown(Stepping.Text(g.Last(), "title"))));

    /// <summary>The files that the target asks for, as the page has them. Null when it asks for one that the page doesn't name.</summary>
    public static List<PushFile>? Missing(JsonElement answer, PushPage page)
    {
        var files = new List<PushFile>();
        foreach (var asked in Stepping.Items(answer, "missingBlobs").Select(b => Stepping.Text(b, "sha256")).Distinct())
        {
            if (asked is null || !page.Files.TryGetValue(asked, out var file))
            {
                return null;
            }
            files.Add(file);
        }
        return files;
    }

    public static IEnumerable<PushLeft> Left(JsonElement answer, IReadOnlyList<PushItem> items) =>
        Stepping.Items(answer, "conflicts").Where(c => JsonValues.GuidOf(c, "entry") is not null).Select(c =>
        {
            var id = JsonValues.GuidOf(c, "entry")!.Value;
            var item = items.FirstOrDefault(i => i.Id == id);
            return new PushLeft(id, item?.Type ?? PushPage.Shown(Stepping.Text(c, "type")) ?? "", item?.Title, PushPage.Shown(Stepping.Text(c, "reason")) ?? "", PushPage.Shown(Stepping.Text(c, "detail"), 1_000));
        });

    /// <param name="count">How many there were, of which these are kept.</param>
    public static RecordsSection LeftOut(IReadOnlyList<PushLeft> left, int count) =>
        new(PushReview.LeftOut, "Left out", [new("title", ColumnKind.Text), new("type", ColumnKind.Text), new("why", ColumnKind.Text), new("detail", ColumnKind.Text)],
            [.. left.Select(l => new Record(null, [new(l.Title ?? l.Id.ToString(), Target: l.Reason == "changedHere" ? new EntryTarget(new EntryRef(l.Id, l.Type, l.Title)) : null), new(l.Type),
                new(l.Reason switch
                {
                    "changedHere" => "changed here", "missingReference" => "refers to something that isn't here", "unknownType" => "its type isn't here", "invalid" => "can't be published here", var other => other,
                }, Tone: Tone.Attention), new(l.Detail)]))])
        {
            Total = count, Note = count > left.Count ? Stepping.Said($"Only the first {left.Count:N0} of {count:N0} are kept here.") : null,
        };

    private static DevToolsException Unknown() => new(Failure.Unexpected, "The host gave an answer to the page that this version doesn't know. Nothing was sent.");
}
