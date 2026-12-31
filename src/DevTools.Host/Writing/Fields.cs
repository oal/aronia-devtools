using System.Globalization;
using System.Text;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

// One field in many entries (docs/plan.md, "One field in many entries"). It is a reviewed call like any other: one plan of `set` steps, tried as a dry run and sent for all the
// entries or none. A step names no revision, so before every sending the entries are read again, and it is held back when one isn't as the person saw it.
internal sealed partial class Writer
{
    private const string PlanName = "plans.apply";

    /// <summary>What the host takes as one plan, when it isn't set to take more or less.</summary>
    private const int MostPlanBytes = 30_000_000;

    /// <summary>One turn is left for whatever else the person does meanwhile.</summary>
    private const int ReadsAtOnce = HostSession.MaxConcurrency - 1;

    /// <summary>What a review of this kind goes by when it is sent.</summary>
    private sealed class Many
    {
        internal required Leave Leave;
        internal required EntryTable Table;
        internal required TypeInfo Type;
        internal required FieldInfo Field;
        internal required IReadOnlyList<Guid> Entries;

        /// <summary>Null when the plan makes it.</summary>
        internal required Guid? Changeset;

        /// <summary>The chosen entries as the person saw them, those that have the value already included.</summary>
        internal IReadOnlyList<FieldEntry> Seen = [];
        internal bool Languages => Type.Fields.Any(f => f.Localized);
    }

    /// <summary>The latest review whose plan makes the changeset and has no answer. Another changeset made meanwhile could be the second one.</summary>
    private Checked? _planMaking;

    private bool PlanMaking(Checked? but) => _planMaking is { MayHaveRun: true, FirstSent: { } sent } other && !ReferenceEquals(other, but)
        && Age(new Moment(sent, other.FirstElapsed)) < ReviewLifetime;

    // The check.

    public async Task<Review> CheckFieldAsync(EditTarget target, ITable table, IReadOnlyList<Guid> entries, FieldEdit edit, CancellationToken ct)
    {
        if (target is not Leave leave || !ReferenceEquals(leave.Maker, this))
        {
            throw new ArgumentException("The leave to edit wasn't given by this workspace. Nothing was sent.", nameof(target));
        }
        if (table is not EntryTable listed || !Source.Made(listed))
        {
            throw new ArgumentException("The list isn't from this workspace. Nothing was sent.", nameof(table));
        }
        var chosen = entries.Distinct().ToList();
        if (ManyEntries.WhyNot(chosen.Count) is { } count)
        {
            throw Refuse(count);
        }
        var type = Source.Types.FirstOrDefault(t => t.Key == listed.Type.Key) ?? throw Refuse($"The type '{listed.Type.Key}' isn't in this host's schema.");
        var field = Field(type, edit);
        if (Ended(leave) is { } ended)
        {
            throw Refuse(ended);
        }
        var found = await PlanOperationAsync(ct).ConfigureAwait(false);

        ChangesetChoice? changeset;
        await _saving.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RefuseUnsettled(chosen);
            changeset = await PlaceAsync(leave, ct).ConfigureAwait(false);
        }
        finally
        {
            _saving.Release();
        }
        var many = new Many { Leave = leave, Table = listed, Type = type, Field = field, Entries = chosen, Changeset = changeset?.Id };
        var (seen, moved) = await ReadAsync(many, ct).ConfigureAwait(false);
        if (moved is not null)
        {
            throw Refuse($"{moved} Check again.");
        }
        many.Seen = seen;

        var steps = seen.Where(f => f.Why is null && !FieldPage.Is(field, f.Value, edit.Json)).ToList();
        var call = new OperationCall(PlanName, PlanOf(many, steps, edit));
        if (Encoding.UTF8.GetByteCount(call.Json) > MostPlanBytes)
        {
            throw Refuse($"The value is over 30 MB for {steps.Count:N0} entries together, which is more than the host takes in one call. Choose fewer entries.");
        }
        using var input = CallRequest.Input(call);
        var request = CallRequest.Make(session.BaseUrl, found, call, input.RootElement);
        var page = new FieldPage(many.Type, field, listed.Locale, many.Changeset, await NewTextAsync(many, edit, ct).ConfigureAwait(false));
        foreach (var entry in seen.Where(f => f.Why is not null))
        {
            page.TakeOut(entry, [entry.Why!]);
        }
        var made = session.Elapsed;
        string? token = null, expires = null;
        var json = "{}";
        if (page.Out.Count == 0 && steps.Count > 0)
        {
            try
            {
                var (answer, tried, at) = await TryAsync(found.Operation, request, ct).ConfigureAwait(false);
                using (tried)
                {
                    (made, token, expires, json) = (at, answer.Header("Aronia-Confirm-Token"), answer.Header("Aronia-Confirm-Token-Expires"), JsonValues.Pretty(tried.RootElement));
                    steps = Tried(many, steps, tried.RootElement, page);
                }
            }
            catch (DevToolsException e) when (!e.MayHaveRun && Steps(e, steps) is { Count: > 0 } refused)
            {
                foreach (var (entry, notes) in refused)
                {
                    page.TakeOut(entry, notes);
                    steps.Remove(entry);
                }
            }
        }
        var consent = Consents.For(environmentKind, environment.Url, found.Operation);
        return new Checked
        {
            Maker = this,
            Request = request,
            ConfirmToken = string.IsNullOrEmpty(token) ? null : token,
            Made = made,
            Until = UntilOf(token, expires),
            Environment = environment,
            EnvironmentKind = environmentKind,
            Operation = found.Operation,
            Call = call,
            Preview = page.Draw(steps, seen.Count - steps.Count - page.Out.Count, listed.SinceListed(field.Key, seen.Select(f => (f.Id, f.Title, f.Value))), json),
            Consent = consent,
            Destination = changeset is null ? new Destination(null, EditTarget.NewTitle) { Makes = true } : new Destination(changeset.Id, changeset.Title),
            NotShown = [FieldPage.Gap],
            TakeOut = [.. page.Out],
            NothingToDo = page.NothingToDo(steps.Count),
            Many = many,
        };
    }

    private async Task<HostOperation> PlanOperationAsync(CancellationToken ct)
    {
        HostOperation found;
        try
        {
            found = await FindAsync(new OperationCall(PlanName, "{}"), ct).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (e.Failure == Failure.NotFound)
        {
            throw Refuse("This host can't set a field in many entries. A newer version of Aronia can.");
        }
        return found.Operation is { Name: PlanName, Effect: Effect.Write, Destructive: false } && found.Method == "POST" ? found
            : throw Refuse($"This host says that {PlanName} does more than write drafts, so it isn't used for this. Nothing was sent.");
    }

    /// <summary>The field, when it and the value are of the kinds that are set in many entries. A plan reads some values as instructions, and those are refused.</summary>
    private static FieldInfo Field(TypeInfo type, FieldEdit edit)
    {
        // The host reads a key with other characters as a path into a field.
        if (!edit.Key.All(char.IsAsciiLetterOrDigit) || type.Fields.FirstOrDefault(f => f.Key == edit.Key) is not { } field)
        {
            throw Invalid(edit.Key, "isn't a field of this type");
        }
        if (ManyEntries.WhyNot(field) is { } why)
        {
            throw Invalid(edit.Key, $"can't be set in many entries. {why}");
        }
        try
        {
            using var value = JsonDocument.Parse(edit.Json, Strict);
            CheckText(value.RootElement);
            if (Odd(value.RootElement, field.Editor == InputKind.Entry))
            {
                throw Invalid(edit.Key, "has an object that isn't a reference");
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            throw Invalid(edit.Key, e is JsonException ? $"isn't valid JSON: {e.Message}" : "has text that isn't valid Unicode");
        }
        return field;

        static bool Odd(JsonElement value, bool references) => value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().Any(i => Odd(i, references)),
            JsonValueKind.Object => !references || value.EnumerateObject().Any(p => p.Name.StartsWith('$') || Odd(p.Value, references)),
            _ => false,
        };
    }

    private void RefuseUnsettled(IReadOnlyList<Guid> chosen)
    {
        if (Unsettled(chosen) is { } why)
        {
            throw Refuse(why);
        }
    }

    private string? Unsettled(IReadOnlyList<Guid> chosen) =>
        _unsettled.Values.FirstOrDefault(s => chosen.Contains(s.Read.Id)) is { } save ? $"An earlier save of {save.Save.Read.Title} has no answer yet. Ask for that one first." : null;

    /// <summary>The changeset to write in, as a save finds it. Null when there is none, on this machine: then the plan makes it, so that nothing is written before the review.</summary>
    private async Task<ChangesetChoice?> PlaceAsync(Leave leave, CancellationToken ct)
    {
        if (leave.Chosen is { } chosen)
        {
            try
            {
                await StateAsync(leave, chosen.Id, ct).ConfigureAwait(false);
            }
            catch (DevToolsException e) when (e.ChangesetGone)
            {
                if (!Here)
                {
                    throw Refuse($"{chosen.Title} is no longer there.");
                }
                Volatile.Write(ref leave.Chosen, null);
            }
        }
        if (NotOpen(leave) is not { } why)
        {
            return leave.Chosen;
        }
        if (!Here)
        {
            throw Refuse(why);
        }
        if (await FindOwnAsync(leave, ct).ConfigureAwait(false))
        {
            return leave.Chosen;
        }
        return _making is null && !PlanMaking(null) ? null
            : throw Refuse("An earlier call that makes the changeset has no answer yet. Ask for that one first.");
    }

    private static string PlanOf(Many many, IReadOnlyList<FieldEntry> steps, FieldEdit edit) => Json(w =>
    {
        w.WriteStartObject("plan");
        w.WriteNumber("version", 1);
        w.WriteStartObject("changeset");
        // The host needs a title, and doesn't change that of a changeset that is there.
        w.WriteString("title", many.Changeset is null ? EditTarget.NewTitle : many.Leave.Chosen?.Title is { } title && !string.IsNullOrWhiteSpace(title) ? title : EditTarget.NewTitle);
        if (many.Changeset is { } id)
        {
            w.WriteString("id", id);
        }
        w.WriteEndObject();
        w.WriteStartArray("steps");
        foreach (var step in steps)
        {
            w.WriteStartObject();
            w.WriteString("set", step.Id);
            if (many.Field.Localized && step.Locale is not null)
            {
                w.WriteString("locale", step.Locale);
            }
            w.WriteStartObject("fields");
            w.WritePropertyName(edit.Key);
            // As it was written, so that a number keeps every digit.
            w.WriteRawValue(edit.Json);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteBoolean("publish", false);
        w.WriteEndObject();
    });

    /// <summary>
    /// Holds the dry run's answer against the plan, and gives the entries that change. A step that changes nothing is one that has the value already, by the
    /// host's own comparison. But the host compares a shared draft that would enter with the empty values that the changeset shows, and then leaves it out.
    /// </summary>
    private static List<FieldEntry> Tried(Many many, List<FieldEntry> steps, JsonElement answer, FieldPage page)
    {
        var results = answer.TryGetProperty("steps", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        var warnings = answer.TryGetProperty("warnings", out var said) && said.ValueKind == JsonValueKind.Array ? said.EnumerateArray().ToList() : [];
        var outcomes = results.Select(r => JsonValues.String(r, "outcome")).ToList();
        if (results.Count != steps.Count || JsonValues.Bool(answer, "published") || warnings.Exists(w => JsonValues.String(w, "code") == "notDryRun")
            || !results.Select(r => JsonValues.GuidOf(r, "entry")).SequenceEqual(steps.Select(s => (Guid?)s.Id)) || outcomes.Exists(o => o is not ("updated" or "unchanged"))
            || (many.Changeset is { } id && JsonValues.GuidOf(answer, "changeset") is { } other && other != id))
        {
            throw new DevToolsException(Failure.Unexpected, "The host's answer to the dry run doesn't fit the plan, so there is no review. Nothing was written.");
        }
        var changing = new List<FieldEntry>();
        foreach (var (step, outcome) in steps.Zip(outcomes))
        {
            if (outcome == "updated")
            {
                changing.Add(step);
            }
            else if (step.Enters)
            {
                page.TakeOut(step, ["The changeset has nothing of it yet, and the host would leave it out with this value. Add it to the changeset first."]);
            }
        }
        page.Warn(steps, warnings);
        return changing;
    }

    /// <summary>The entries that a refusal of the plan names, with what the host says of each. None when it is about the plan as a whole.</summary>
    private static List<(FieldEntry Entry, List<string> Notes)> Steps(DevToolsException problem, List<FieldEntry> steps)
    {
        var named = new SortedDictionary<int, List<string>>();
        List<string> Of(int index) => named.TryGetValue(index, out var notes) ? notes : named[index] = [];
        if (FieldPage.StepOf(problem.Message) is var (first, text) && first < steps.Count)
        {
            Of(first).Add(text);
        }
        foreach (var error in problem.Errors)
        {
            var at = error.Pointer.StartsWith("/plan/", StringComparison.Ordinal) ? error.Pointer[5..] : error.Pointer;
            if (at.StartsWith("/steps/", StringComparison.Ordinal) && FieldPage.Leading(at.AsSpan(7)) is { } index && index < steps.Count && error.Message.Length > 0)
            {
                Of(index).Add(error.Message);
            }
        }
        if (named.Count > 0 && problem.Hint is { Length: > 0 } hint)
        {
            named.First().Value.Add(hint);
        }
        return [.. named.Select(n => (steps[n.Key], n.Value.Distinct().ToList()))];
    }

    // Reading the entries.

    /// <summary>
    /// Reads every chosen entry as the changeset has it, or as a new one would. The changeset is read before and after: before, since its parts say which draft a
    /// step would write over, and after, so that a save which came while the others were read is seen.
    /// </summary>
    private async Task<(IReadOnlyList<FieldEntry> Found, string? Moved)> ReadAsync(Many many, CancellationToken ct)
    {
        var before = await PartsAsync(many, ct).ConfigureAwait(false);
        var found = new FieldEntry[many.Entries.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, found.Length), new ParallelOptions { MaxDegreeOfParallelism = ReadsAtOnce, CancellationToken = ct }, async (i, stop) =>
            found[i] = await ReadAsync(many, many.Entries[i], before?.Parts.GetValueOrDefault(many.Entries[i]) ?? ChangesetReading.NoParts, stop).ConfigureAwait(false)).ConfigureAwait(false);
        var after = await PartsAsync(many, ct).ConfigureAwait(false);
        if (after is not null)
        {
            if (after.Value.Choice.State != "open")
            {
                return (found, $"{after.Value.Choice.Title} is {(after.Value.Choice.State == "abandoned" ? "closed" : after.Value.Choice.State)}, so nothing can be saved in it.");
            }
            var changed = found.Where(f => !Alike(before!.Value.Parts.GetValueOrDefault(f.Id), after.Value.Parts.GetValueOrDefault(f.Id))).ToList();
            if (changed.Count > 0)
            {
                return (found, $"{Names(changed)} changed while the entries were read.");
            }
        }
        return (found, null);

        static bool Alike(IReadOnlyDictionary<string, long>? a, IReadOnlyDictionary<string, long>? b) =>
            (a?.Count ?? 0) == (b?.Count ?? 0) && (a is null || a.All(p => b!.TryGetValue(p.Key, out var other) && other == p.Value));
    }

    private async Task<(ChangesetChoice Choice, IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, long>> Parts)?> PartsAsync(Many many, CancellationToken ct) =>
        many.Changeset is { } id ? await ChangesetReading.WithPartsAsync(session, id, ct).ConfigureAwait(false) : null;

    /// <summary>
    /// One entry. It has a part for the fields that every language shares and one for each language. A step writes to the part that the field is in, and brings it
    /// from the shared draft when the changeset lacks it and it isn't published. Then the shared draft's value is what it writes over, while the host shows no
    /// value, or an earlier one. An entry of which only half would be in the changeset can't be published from there, so it has to be added whole first.
    /// </summary>
    private async Task<FieldEntry> ReadAsync(Many many, Guid id, IReadOnlyDictionary<string, long> parts, CancellationToken ct)
    {
        var field = many.Field;
        // As the changeset has it, or else as the shared draft has it, or as the list had it.
        string? title = null;
        try
        {
            using var view = await EntryAsync(id, many.Table.Locale, many.Changeset, ct).ConfigureAwait(false);
            var root = view.RootElement;
            title = TitleOf(root);
            if (JsonValues.String(root, "type") != many.Type.Key)
            {
                return No($"It is of the type {JsonValues.String(root, "type")}, and not {many.Type.Key}.");
            }
            var language = many.Languages ? JsonValues.String(root, "locale") : null;
            var locales = LocalesOf(root);
            await NameAsync(locales, many.Changeset).ConfigureAwait(false);
            if (many.Changeset is { } changeset)
            {
                var hasFields = parts.ContainsKey("") || Live(root) || locales.Any(l => !parts.ContainsKey(l));
                if (field.Localized && language is not null ? locales.Contains(language) : hasFields)
                {
                    // A changeset that has only some parts may lack the one with the title.
                    using var named = title is null ? await SharedAsync().ConfigureAwait(false) : null;
                    return Of(root, false, changeset);
                }
                using var shared = await SharedAsync().ConfigureAwait(false);
                return field.Localized && language is not null && (shared is null || !LocalesOf(shared.RootElement).Contains(language)) ? Lacks(language)
                    : shared is null ? No("The changeset has only a part of it, and not the one with this field.")
                    : field.Localized && !hasFields || (!field.Localized && many.Languages && locales.Count == 0)
                        ? No("The changeset has no draft of it yet. Add it to the changeset first, with its languages.")
                    : Of(shared.RootElement, true, changeset);
            }
            if (language is not null && !locales.Contains(language))
            {
                if (field.Localized)
                {
                    return Lacks(language);
                }
            }
            if (language is not null && !field.Localized && !(locales.Contains(language) && Live(root)))
            {
                // A field that all languages share is the same in each, and published when one of them is.
                foreach (var locale in locales.Where(l => l != language))
                {
                    using var other = await EntryAsync(id, locale, null, ct).ConfigureAwait(false);
                    if (Live(other.RootElement))
                    {
                        return await NewAsync(other.RootElement, locale).ConfigureAwait(false);
                    }
                }
            }
            return await NewAsync(root, language).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (!e.ChangesetGone && (e.Failure == Failure.NotFound || e.InnerException is HostStatusException { Status: 400 or 403 }))
        {
            if (e.InnerException is HostStatusException { Status: 400 })
            {
                // Its site lacks the language. In its own default language it has a name.
                await NameAsync([null], many.Changeset).ConfigureAwait(false);
                await NameAsync([null], null).ConfigureAwait(false);
            }
            return No(e.Failure == Failure.NotFound ? "It isn't here any more, or it is only in another changeset." : e.Message);
        }

        // The entry outside the changeset, or null when it is only in there.
        async Task<JsonDocument?> SharedAsync()
        {
            try
            {
                var shared = await EntryAsync(id, many.Table.Locale, null, ct).ConfigureAwait(false);
                title ??= TitleOf(shared.RootElement);
                await NameAsync(LocalesOf(shared.RootElement), null).ConfigureAwait(false);
                return shared;
            }
            catch (DevToolsException e) when (e.Failure == Failure.NotFound)
            {
                return null;
            }
        }

        // The title in another language, for an entry that has none in the list's.
        async Task NameAsync(IEnumerable<string?> locales, Guid? changeset)
        {
            // One more reading at most, since a host allows only so many a minute.
            foreach (var other in locales.Where(l => title is null && l != many.Table.Locale).Take(1))
            {
                try
                {
                    using var view = await EntryAsync(id, other, changeset, ct).ConfigureAwait(false);
                    title = TitleOf(view.RootElement);
                }
                catch (DevToolsException e) when (!e.ChangesetGone && (e.Failure == Failure.NotFound || e.InnerException is HostStatusException { Status: 400 or 403 }))
                {
                    // It is called by its id then.
                }
            }
        }

        // As a changeset that the plan makes would have it. The shared draft was read, which is what is published unless the entry was never published or has changes.
        async Task<FieldEntry> NewAsync(JsonElement root, string? language)
        {
            if (!Live(root))
            {
                return many.Languages ? No("It isn't published, and there is no changeset yet to add it to. Save it by itself first, which makes one.") : Of(root, true, null);
            }
            if (Status(root) != "published")
            {
                using var diff = await session.GetJsonAsync(Workspace.EntryPath(id, "/diff", language, null), ct).ConfigureAwait(false);
                if (Changes(diff.RootElement, field.Key))
                {
                    return No("Its shared draft has another value in this field than what is published, and there is no changeset yet. Save it by itself first, which makes one.");
                }
            }
            return Of(root, false, null);
        }

        FieldEntry Lacks(string language) => No($"It has no {language} yet. Add the language first.");
        FieldEntry No(string why) => new(id, Name(), null, "null", 0, false, why, []);
        string Name() => title ?? (many.Table.RowOf(id) is { } row && many.Table.Title(row) is { Length: > 0 } listed ? listed : $"(untitled) {id}");
        static string? TitleOf(JsonElement root) => root.TryGetProperty("sys", out var sys) && JsonValues.String(sys, "title") is { Length: > 0 } text ? text : null;
        FieldEntry Of(JsonElement root, bool enters, Guid? changeset)
        {
            var sys = root.TryGetProperty("sys", out var system) ? system : default;
            var locale = JsonValues.String(root, "locale");
            if (RecordReader.Strings(root, "withheld").Contains(field.Key))
            {
                return No("The host doesn't show you what it has in this field.");
            }
            if (RecordReader.Long(sys, "revision") is not { } revision || !root.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
            {
                return No("The host's answer about it can't be read.");
            }
            var value = fields.TryGetProperty(field.Key, out var given) ? given.GetRawText() : "null";
            return new(id, Name(), locale, value, revision, enters, null, changeset is { } layer ? Leases(sys, layer, field.Localized ? locale : null) : []);
        }
    }

    private Task<JsonDocument> EntryAsync(Guid id, string? locale, Guid? changeset, CancellationToken ct) => session.GetJsonAsync(Workspace.EntryPath(id, "", locale, changeset), ct);
    private static string? Status(JsonElement root) => root.TryGetProperty("sys", out var sys) ? JsonValues.String(sys, "status") : null;
    private static bool Live(JsonElement root) => Status(root) is not (null or "unpublished" or "draft");
    private static IReadOnlyList<string> LocalesOf(JsonElement root) => root.TryGetProperty("sys", out var sys) ? RecordReader.Strings(sys, "locales") : [];

    /// <summary>Whether a diff has a change of the field or of something inside it.</summary>
    private static bool Changes(JsonElement diff, string key) => diff.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array
        && parts.EnumerateArray().Any(p => p.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array
            && changes.EnumerateArray().Any(c => JsonValues.String(c, "path") is { } path && (path == key || (path.StartsWith(key, StringComparison.Ordinal) && !char.IsAsciiLetterOrDigit(path[key.Length])))));

    /// <summary>Who has a form open on what is written, as sentences.</summary>
    private List<string> Leases(JsonElement sys, Guid changeset, string? locale)
    {
        var open = new List<string>();
        if (sys.TryGetProperty("leases", out var leases) && leases.ValueKind == JsonValueKind.Array)
        {
            foreach (var lease in leases.EnumerateArray().Where(l => JsonValues.GuidOf(l, "layer") == changeset && (locale is null || JsonValues.String(l, "locale") is not { } of || of == locale)))
            {
                var who = lease.TryGetProperty("actor", out var actor) ? JsonValues.String(actor, "id") : null;
                open.Add(who is not null && who == Source.ActorId ? "You have it open in the admin." : $"{JsonValues.String(lease, "name") ?? who ?? "Someone"} has it open.");
            }
        }
        return [.. open.Distinct()];
    }

    // The call.

    /// <summary>
    /// Sends the plan, or asks for its answer. No save goes on meanwhile, since one could make a changeset beside this one.
    /// </summary>
    private async Task<Outcome> ManyAsync(Checked review, Many many, CancellationToken ct)
    {
        try
        {
            await _saving.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (review.MayHaveRun)
        {
            return StoppedAsking(review);
        }
        try
        {
            var outcome = await DeliverAsync(review, ct).ConfigureAwait(false);
            many.Leave.SignedOut |= review.SignedOut;
            if (outcome is Outcome.Unknown)
            {
                _planMaking = many.Changeset is null ? review : _planMaking;
                return outcome;
            }
            if (ReferenceEquals(_planMaking, review))
            {
                _planMaking = null;
            }
            if (outcome is Outcome.Done done)
            {
                if (Ended(many.Leave) is null)
                {
                    many.Leave.Used = Moments;
                }
                if (many.Changeset is null)
                {
                    await MadeAsync(many.Leave, done, ct).ConfigureAwait(false);
                }
            }
            return outcome;
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <summary>The plan is carried out, so nothing here may fail. A changeset that can't be read now is found by the next save.</summary>
    private async Task MadeAsync(Leave leave, Outcome.Done done, CancellationToken ct)
    {
        try
        {
            using var answer = JsonDocument.Parse(done.Answer.Json, Deep);
            if (JsonValues.GuidOf(answer.RootElement, "changeset") is { } made)
            {
                await StateAsync(leave, made, ct).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is DevToolsException or JsonException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Looks at the entries before every sending, the ones after a wait and a broken connection included. When they aren't as the person saw them, a call that
    /// was never sent stays unsent, and one that may have been carried out is only asked about.
    /// </summary>
    /// <returns>Whether to send. When it is false, <see cref="Checked.Moved"/> says why.</returns>
    private async Task<bool> LookAsync(Checked review, CancellationToken ct)
    {
        if (review.Many is not { } many)
        {
            return true;
        }
        (review.Moved, review.AskOnly) = (null, false);
        try
        {
            review.Moved = await MovedAsync(review, many, ct).ConfigureAwait(false);
        }
        catch (DevToolsException e) when (e.ChangesetGone)
        {
            review.Moved = "The changeset is no longer there.";
        }
        catch (Exception e) when (review.MayHaveRun && e is DevToolsException or ObjectDisposedException)
        {
            review.Moved = e.Message;
        }
        if (review.Moved is null && !review.MayHaveRun && TooOld(review))
        {
            review.Moved = "The review became too old while the entries were read.";
        }
        review.AskOnly = review.MayHaveRun && review.Moved is not null;
        return review.MayHaveRun || review.Moved is null;
    }

    /// <summary>What isn't as the person agreed to it, as a sentence, or null.</summary>
    private async Task<string?> MovedAsync(Checked review, Many many, CancellationToken ct)
    {
        if (Ended(many.Leave) is { } ended)
        {
            return ended;
        }
        if (Unsettled(many.Entries) is { } unsettled)
        {
            return unsettled;
        }
        var (now, moved) = await ReadAsync(many, ct).ConfigureAwait(false);
        if (moved is not null)
        {
            return moved;
        }
        // All of a shared draft that comes along was agreed to, and not the field alone.
        var changed = now.Zip(many.Seen).Where(p => p.First.Why is not null || !FieldPage.Is(many.Field, p.First.Value, p.Second.Value) || p.First.Enters != p.Second.Enters || p.First.Locale != p.Second.Locale
            || (p.First.Enters && p.First.Revision != p.Second.Revision)).Select(p => p.First).ToList();
        if (changed.Count > 0)
        {
            return $"{Names(changed)} changed since the check.";
        }
        if (many.Changeset is null)
        {
            if (_making is not null || PlanMaking(review))
            {
                return "An earlier call that makes the changeset has no answer yet.";
            }
            var list = await Source.ChangesetsAsync(ct).ConfigureAwait(false);
            if (list.Items.Any(IsOwn))
            {
                return $"There is a changeset \"{EditTarget.NewTitle}\" now.";
            }
        }
        return null;
    }

    private static string Names(IReadOnlyList<FieldEntry> entries)
    {
        var (first, more) = (string.Join(", ", entries.Take(3).Select(e => e.Title)), entries.Count - 3);
        return more > 0 ? $"{first} and {more:N0} more" : first;
    }

    /// <summary>The new value in words. The titles of references are read, since a person agrees to an entry and not to an id.</summary>
    private async Task<string?> NewTextAsync(Many many, FieldEdit edit, CancellationToken ct)
    {
        using var value = JsonDocument.Parse(edit.Json, Deep);
        if (many.Field.Editor != InputKind.Entry || value.RootElement.ValueKind == JsonValueKind.Null || FieldPage.References(value.RootElement) is not { } ids)
        {
            return FieldPage.Shown(many.Field, edit.Json);
        }
        const int Most = 20;
        var titles = new List<string>();
        foreach (var id in ids.Take(Most))
        {
            try
            {
                using var entry = await EntryAsync(id, many.Table.Locale, many.Changeset, ct).ConfigureAwait(false);
                titles.Add(entry.RootElement.TryGetProperty("sys", out var sys) && JsonValues.String(sys, "title") is { Length: > 0 } title ? title : id.ToString());
            }
            catch (DevToolsException e) when (e.Failure is Failure.NotFound or Failure.Refused)
            {
                // The dry run says what is wrong with it.
                titles.Add(id.ToString());
            }
        }
        return string.Join(", ", titles) + (ids.Count > Most ? $" and {ids.Count - Most:N0} more" : "");
    }
}
