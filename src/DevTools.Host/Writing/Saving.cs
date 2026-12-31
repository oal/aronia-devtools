using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// Drafts that are saved without a review (docs/plan.md, "Drafts"). <see cref="CallAsync"/> is the only door past the dry run, and lets three operations through.
/// Sending, repeating and reading the answers is the same as for any call that a person agreed to.
/// </summary>
internal sealed partial class Writer
{
    /// <summary>What the host takes in one save (<c>InputSizes.Content</c>). It cuts a longer one off, which would look like a lost answer.</summary>
    private const int MostBytes = 16 * 1024 * 1024;

    /// <summary>
    /// How many calls one save may take. The longest that makes sense is a changeset, the entry and the text, the text again on a newer revision, and then all
    /// three in another changeset because the first was published meanwhile.
    /// </summary>
    private const int MostSteps = 7;

    /// <summary>How old the changeset's state may be when something is saved in it.</summary>
    private static readonly TimeSpan StateLifetime = TimeSpan.FromSeconds(30);

    /// <summary>How long leave holds elsewhere without a save.</summary>
    private static readonly TimeSpan LeaveLifetime = TimeSpan.FromHours(1);

    private static readonly JsonDocumentOptions Deep = new() { MaxDepth = 1000 }, Strict = new() { AllowDuplicateProperties = false, MaxDepth = 1000 };

    private enum Step { Make, Add, Save }

    /// <summary>A moment by both clocks, so that neither a clock set back nor a machine that slept makes an age shorter.</summary>
    private readonly record struct Moment(DateTimeOffset Now, TimeSpan Elapsed);

    private sealed class Leave : EditTarget
    {
        internal required Writer Maker;
        internal ChangesetChoice? Chosen;

        /// <summary>When the changeset's state was read. Null reads it before anything is sent.</summary>
        internal Moment? StateRead;
        internal Moment Used;
        internal bool SignedOut;
        public override ChangesetChoice? Changeset => Volatile.Read(ref Chosen);
    }

    private sealed class Reading : EntryReading
    {
        internal required HostSession Session;
        internal required Guid Id;
        internal required string Type;
        internal required string? Locale;
        internal required long Revision;
        internal required Guid? Changeset;
        internal required IReadOnlyList<string> Locales;
        internal required IReadOnlyDictionary<string, string> Fields;

        /// <summary>The fields that are the shared draft's, since the changeset lacks the part they are in. <see cref="Revision"/> says nothing of them.</summary>
        internal required IReadOnlySet<string> Shared;
        internal bool Has(Guid changeset, IEnumerable<FieldEdit> edits) => Changeset == changeset && !edits.Any(e => Shared.Contains(e.Key));
    }

    /// <summary>One save, with what was sent of it last. <see cref="Call"/> is kept while its answer is unknown.</summary>
    private sealed class Saving : PendingSave
    {
        internal required Writer Maker;
        internal required Leave Leave;
        internal required DraftSave Save;
        internal required Reading Read;
        internal required IReadOnlyList<FieldEdit> Edits;
        internal (Guid Changeset, long Revision)? Base;
        internal (Step Step, Checked Call)? Sent;
        internal DevToolsException? Problem;
        internal int Steps;
        internal (Guid, string?) Entry => (Read.Id, Read.Locale);
    }

    private readonly SemaphoreSlim _saving = new(1, 1);

    /// <summary>Saves without an answer, by entry and language.</summary>
    private readonly Dictionary<(Guid, string?), Saving> _unsettled = [];

    /// <summary>The leave that holds elsewhere. There is one at a time.</summary>
    private Leave? _leave;

    /// <summary>A changeset that was asked for and may have been made. The next save asks for that one, whatever entry it is of.</summary>
    private Checked? _making;

    /// <summary>What reads entries and changesets. Without it nothing is saved.</summary>
    internal Workspace? Workspace { private get; init; }

    private Workspace Source => Workspace ?? throw Refuse("Drafts can't be saved here.");

    private Moment Moments => new(session.Now, session.Elapsed);

    private TimeSpan Age(Moment since)
    {
        var (by, other) = (session.Now - since.Now, session.Elapsed - since.Elapsed);
        return by > other ? by : other;
    }

    /// <summary>Whether nobody is asked here: by the table for who is asked, and nothing else.</summary>
    private bool Here => Consents.For(environmentKind, environment.Url, new Operation("entries.update", "", Effect.Write, [])) == Consent.Enter;

    /// <summary>What is kept of an answer to entries.get, for a save on top of it. Null when it has no revision.</summary>
    /// <param name="changeset">The changeset whose values these are, or null for the shared draft.</param>
    /// <param name="shared">The fields whose values are the shared draft's all the same.</param>
    internal static EntryReading? Read(HostSession session, Guid id, string type, Guid? changeset, IReadOnlySet<string> shared, JsonElement root)
    {
        if (!root.TryGetProperty("sys", out var sys) || RecordReader.Long(sys, "revision") is not { } revision
            || !root.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in fields.EnumerateObject())
        {
            values[field.Name] = field.Value.GetRawText();
        }
        return new Reading
        {
            Session = session, Id = id, Type = type, Locale = JsonValues.String(root, "locale"), Revision = revision, Changeset = changeset,
            Locales = RecordReader.Strings(sys, "locales"), Fields = values, Shared = shared,
        };
    }

    public async Task<EditTarget> EditAsync(Guid? changeset, string? typedName, CancellationToken ct)
    {
        var update = (await FindAsync(new OperationCall("entries.update", "{}"), ct).ConfigureAwait(false)).Operation;
        if (!new[] { "entry", "locale", "set", "baseRevision", "changeset" }.All(i => ChangesetReading.HasInput(update, i)))
        {
            throw Refuse("This host can't save drafts in a changeset. A newer version of Aronia can.");
        }
        var here = Here;
        if (!here && Consents.For(environmentKind, environment.Url, update) == Consent.Name && !string.Equals(typedName, environment.Name, StringComparison.Ordinal))
        {
            throw Refuse($"Type the environment's name, {environment.Name}, to edit here.");
        }
        var leave = new Leave { Maker = this, Used = Moments };
        if (changeset is { } id)
        {
            try
            {
                await StateAsync(leave, id, ct).ConfigureAwait(false);
            }
            catch (DevToolsException e) when (here && e.ChangesetGone)
            {
                // The first save makes another one.
            }
            if (!here && NotOpen(leave) is { } why)
            {
                throw Refuse(why);
            }
            if (here && NotOpen(leave) is not null)
            {
                Volatile.Write(ref leave.Chosen, null);
            }
        }
        else if (!here)
        {
            throw Refuse("Choose a changeset to edit in.");
        }
        if (!here)
        {
            Volatile.Write(ref _leave, leave);
        }
        return leave;
    }

    public async Task<SaveOutcome> SaveAsync(EditTarget target, DraftSave save, CancellationToken ct)
    {
        if (target is not Leave leave || !ReferenceEquals(leave.Maker, this))
        {
            throw new ArgumentException("The leave to edit wasn't given by this workspace. Nothing was sent.", nameof(target));
        }
        if (save.Read.Reading is not Reading read || !ReferenceEquals(read.Session, session))
        {
            throw new ArgumentException("The entry wasn't read by this workspace. Nothing was sent.", nameof(save));
        }
        List<FieldEdit> edits;
        try
        {
            edits = Changed(read, save.Edits);
        }
        catch (DevToolsException e)
        {
            return new SaveOutcome.Refused(e);
        }
        if (edits.Count == 0)
        {
            return new SaveOutcome.Saved(save.Read, null, []);
        }
        await _saving.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var saving = new Saving { Maker = this, Leave = leave, Save = save, Read = read, Edits = edits };
            return _unsettled.TryGetValue(saving.Entry, out var earlier)
                ? new SaveOutcome.Unknown(earlier, "An earlier save of this entry has no answer yet. Ask for that one first.")
                : await GoAsync(saving, false, ct).ConfigureAwait(false);
        }
        finally
        {
            _saving.Release();
        }
    }

    public async Task<SaveOutcome> AskAgainAsync(PendingSave save, CancellationToken ct)
    {
        if (save is not Saving saving || !ReferenceEquals(saving.Maker, this))
        {
            throw new ArgumentException("The save wasn't made by this workspace. Nothing was sent.", nameof(save));
        }
        await _saving.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _unsettled.TryGetValue(saving.Entry, out var waiting) && ReferenceEquals(waiting, saving)
                ? await GoAsync(saving, true, ct).ConfigureAwait(false)
                : new SaveOutcome.Refused(Refuse("This save has its answer already. Read the entry again."));
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <summary>
    /// Takes one step after the other until the save has an outcome: a changeset is made if it takes one, the entry is added if it takes that, and then the text
    /// is saved. Each step has a key of its own, and the save goes on from the step without an answer.
    /// </summary>
    private async Task<SaveOutcome> GoAsync(Saving saving, bool asked, CancellationToken ct)
    {
        var leave = saving.Leave;
        try
        {
            while (true)
            {
                if (saving.Sent is null && await NextAsync(saving, ct).ConfigureAwait(false) is { } end)
                {
                    return Settled(saving, end);
                }
                var (step, call) = saving.Sent!.Value;
                var ended = Ended(leave);
                if (ended is not null && !asked)
                {
                    return Settled(saving, new SaveOutcome.Closed(ended));
                }
                call.AskOnly = ended is not null;
                asked = false;
                var outcome = await DeliverAsync(call, ct).ConfigureAwait(false);
                leave.SignedOut |= call.SignedOut;
                if (outcome is Outcome.Unknown unknown)
                {
                    if (!Forgotten(call))
                    {
                        _unsettled[saving.Entry] = saving;
                        return new SaveOutcome.Unknown(saving, (step == Step.Save ? "It may have been saved. " : "The text isn't saved yet, because the step before it has no answer. ")
                            + unknown.Message.Replace("It may have been carried out. ", "", StringComparison.Ordinal));
                    }
                    if (step != Step.Save)
                    {
                        // Nothing of the text was sent. A changeset that was made after all is found, and adding an entry again changes nothing.
                        NotMaking(call);
                        saving.Sent = null;
                        continue;
                    }
                    return Settled(saving, new SaveOutcome.Refused(Refuse(call.NoResult
                        ? "It wasn't saved, because the host never got it. Save again."
                        : "The host no longer remembers this save, so it can't tell whether it was carried out. Read the entry again.")));
                }
                saving.Sent = null;
                NotMaking(call);
                if (outcome is Outcome.Done done)
                {
                    if (step == Step.Save)
                    {
                        if (ended is null)
                        {
                            // Asking what became of a save doesn't bring back leave that has ended.
                            leave.Used = Moments;
                        }
                        return Settled(saving, await SavedAsync(saving, done, ct).ConfigureAwait(false));
                    }
                    if (step == Step.Make)
                    {
                        await StateAsync(leave, IdOf(done), ct).ConfigureAwait(false);
                    }
                    continue;
                }
                var problem = outcome is Outcome.Refused refused ? refused.Problem : Refuse(((Outcome.Stale)outcome).Message);
                var said = problem.InnerException as HostStatusException;
                if (problem.Failure == Failure.NotSignedIn)
                {
                    leave.SignedOut = true;
                }
                if (ended is not null)
                {
                    return Settled(saving, new SaveOutcome.Closed(ended));
                }
                saving.Problem = problem;
                if (said?.Reason == "changesetNotOpen" || problem.ChangesetGone)
                {
                    // Its state is read again, which says why. On this machine the text then goes to another one.
                    leave.StateRead = null;
                }
                else if (step == Step.Save && said?.Reason is "fieldConflict" or "revisionMismatch")
                {
                    saving.Base = null;
                }
                else
                {
                    return Settled(saving, new SaveOutcome.Refused(problem));
                }
            }
        }
        catch (DevToolsException e)
        {
            // A reading failed, so the text wasn't sent, or was refused before it.
            if (e.Failure == Failure.NotSignedIn)
            {
                leave.SignedOut = true;
            }
            return Settled(saving, new SaveOutcome.Refused(e));
        }
        catch (ObjectDisposedException)
        {
            return saving.Sent is { Call.MayHaveRun: true }
                ? new SaveOutcome.Unknown(saving, "It may have been saved. The environment was closed.")
                : new SaveOutcome.Refused(Refuse("The environment was closed. Nothing was sent."));
        }
        finally
        {
            if (_making is { MayHaveRun: false })
            {
                // It was never sent, so a later save makes a call of its own, which isn't old by then.
                _making = null;
            }
        }
    }

    /// <summary>The call has its answer. Another one may be awaited by now, which stays.</summary>
    private void NotMaking(Checked call)
    {
        if (ReferenceEquals(_making, call))
        {
            _making = null;
        }
    }

    private SaveOutcome Settled(Saving saving, SaveOutcome outcome)
    {
        if (_unsettled.TryGetValue(saving.Entry, out var waiting) && ReferenceEquals(waiting, saving))
        {
            _unsettled.Remove(saving.Entry);
        }
        return outcome;
    }

    /// <summary>Finds out what to send next, and gives an outcome when it is nothing.</summary>
    private async Task<SaveOutcome?> NextAsync(Saving saving, CancellationToken ct)
    {
        var (leave, read) = (saving.Leave, saving.Read);
        if (Ended(leave) is { } ended)
        {
            return new SaveOutcome.Closed(ended);
        }
        if (++saving.Steps > MostSteps)
        {
            return new SaveOutcome.Refused(saving.Problem ?? Refuse("The host took every step, and the entry still isn't in an open changeset. The text wasn't saved."));
        }
        if (leave.Chosen is { } chosen && (leave.StateRead is not { } since || Age(since) > StateLifetime))
        {
            try
            {
                await StateAsync(leave, chosen.Id, ct).ConfigureAwait(false);
            }
            catch (DevToolsException e) when (e.ChangesetGone)
            {
                if (!Here)
                {
                    return new SaveOutcome.Closed($"{chosen.Title} is no longer there.");
                }
                Volatile.Write(ref leave.Chosen, null);
            }
        }
        if (NotOpen(leave) is { } why)
        {
            if (!Here)
            {
                return new SaveOutcome.Closed(why);
            }
            if (await FindOwnAsync(leave, ct).ConfigureAwait(false) is false)
            {
                if (PlanMaking(null))
                {
                    return new SaveOutcome.Refused(Refuse("A change of many entries, which makes the changeset, has no answer yet. Ask for that one first."));
                }
                _making ??= await CallAsync(Step.Make, Json(w => w.WriteString("title", EditTarget.NewTitle)), ct).ConfigureAwait(false);
                saving.Sent = (Step.Make, _making);
                return null;
            }
        }
        var changeset = leave.Chosen!.Id;
        if (saving.Base?.Changeset != changeset)
        {
            saving.Base = read.Has(changeset, saving.Edits) && saving.Problem is null ? (changeset, read.Revision) : null;
        }
        if (saving.Base is null)
        {
            // The revision that was read counts in its own changeset only. In another one the values decide: what the person saw must still be there.
            var now = await Source.GetAsync(read.Id, read.Locale, ct, changeset).ConfigureAwait(false);
            if (now.Reading is not Reading here)
            {
                return new SaveOutcome.Refused(Refuse("The host's answer about the entry has no revision, so nothing was sent."));
            }
            if (!here.Has(changeset, saving.Edits))
            {
                if (!Here)
                {
                    return new SaveOutcome.Refused(Refuse("The changeset has no draft of this entry yet. Add the entry to the changeset first."));
                }
                saving.Sent = (Step.Add, await CallAsync(Step.Add, Json(w =>
                {
                    w.WriteString("changeset", changeset);
                    w.WriteString("entry", read.Id);
                    // The host refuses a language that the entry lacks, and any language for a type without them.
                    w.WriteStartArray("parts");
                    w.WriteStringValue("invariant");
                    if (read.Locale is { } locale && here.Locales.Contains(locale))
                    {
                        w.WriteStringValue(locale);
                    }
                    w.WriteEndArray();
                }), ct).ConfigureAwait(false));
                return null;
            }
            var conflicts = saving.Edits.Where(e => !SameValue(read, e.Key, Value(read, e.Key), Value(here, e.Key)) && !SameValue(read, e.Key, e.Json, Value(here, e.Key))).Select(e => e.Key).ToList();
            if (conflicts.Count > 0)
            {
                return new SaveOutcome.Conflict(conflicts, now);
            }
            saving.Base = (changeset, here.Revision);
        }
        saving.Sent = (Step.Save, await CallAsync(Step.Save, Json(w =>
        {
            w.WriteString("entry", read.Id);
            if (read.Locale is not null)
            {
                w.WriteString("locale", read.Locale);
            }
            w.WriteStartObject("set");
            foreach (var edit in saving.Edits)
            {
                w.WritePropertyName(edit.Key);
                // As it was written, so that a number keeps every digit.
                w.WriteRawValue(edit.Json);
            }
            w.WriteEndObject();
            w.WriteNumber("baseRevision", saving.Base.Value.Revision);
            w.WriteString("changeset", changeset);
        }), ct).ConfigureAwait(false));
        return null;
    }

    /// <summary>
    /// The only door past the dry run. It makes one of three calls, and two of them only on this machine. What the catalog says of the operation must fit, so that
    /// a host can't put another one behind the name.
    /// </summary>
    private async Task<Checked> CallAsync(Step step, string json, CancellationToken ct)
    {
        var name = step switch
        {
            Step.Save => "entries.update",
            Step.Make when Here => "changesets.create",
            Step.Add when Here => "changesets.addEntry",
            _ => throw Refuse("That needs a review here. Nothing was sent."),
        };
        var call = new OperationCall(name, json);
        var found = await FindAsync(call, ct).ConfigureAwait(false);
        if (found.Operation.Name != name || found.Operation.Effect != Effect.Write || found.Operation.Destructive || found.Method is not ("POST" or "PATCH"))
        {
            throw Refuse($"This host says that {name} does more than write a draft, so it needs a review. Nothing was sent.");
        }
        using var input = CallRequest.Input(call);
        return new Checked
        {
            Maker = this,
            Request = CallRequest.Make(session.BaseUrl, found, call, input.RootElement),
            ConfirmToken = null,
            Made = session.Elapsed,
            Until = session.Now + ReviewLifetime,
            Environment = environment,
            EnvironmentKind = environmentKind,
            Operation = found.Operation,
            Call = call,
            Preview = new RecordDetail("", name, null, [], [], "{}"),
            Consent = Consent.Enter,
        };
    }

    // The changeset.

    private async Task StateAsync(Leave leave, Guid id, CancellationToken ct)
    {
        var read = await Source.ChangesetAsync(id, ct).ConfigureAwait(false);
        Volatile.Write(ref leave.Chosen, read with { Entries = null });
        leave.StateRead = Moments;
    }

    /// <summary>Why nothing can be saved in the changeset, or null when it is open.</summary>
    private static string? NotOpen(Leave leave) => leave.Chosen switch
    {
        null => "There is no changeset.",
        { State: "open" } => null,
        var c => $"{c.Title} is {(c.State == "abandoned" ? "closed" : c.State)}, so nothing can be saved in it.",
    };

    /// <summary>
    /// The person's own open one from an earlier save, also from another window, or from a save whose answer never came. So they don't pile up. Not while
    /// the answer to making one is awaited: that call finds out by itself.
    /// </summary>
    private async Task<bool> FindOwnAsync(Leave leave, CancellationToken ct)
    {
        if (_making is not null)
        {
            return false;
        }
        var list = await Source.ChangesetsAsync(ct).ConfigureAwait(false);
        if (list.Items.FirstOrDefault(IsOwn) is not { } own)
        {
            return false;
        }
        Volatile.Write(ref leave.Chosen, own);
        leave.StateRead = Moments;
        return true;
    }

    private static bool IsOwn(ChangesetChoice changeset) => changeset is { Mine: true, State: "open", Title: EditTarget.NewTitle };

    /// <summary>Why the leave no longer holds, or null. On this machine it always does.</summary>
    private string? Ended(Leave leave) =>
        Here ? null
        : leave.SignedOut ? "The sign-in ran out. Choose the changeset again to go on."
        : !ReferenceEquals(Volatile.Read(ref _leave), leave) ? "Another changeset was chosen since."
        : Age(leave.Used) >= LeaveLifetime ? "Nothing was saved for an hour. Choose the changeset again to go on."
        : null;

    /// <summary>
    /// Whether asking again can't tell more. After ten minutes a call that the host has no result of never arrived. After 23 hours the host has forgotten the key.
    /// </summary>
    private bool Forgotten(Checked call) => call.FirstSent is { } sent
        && Age(new Moment(sent, call.FirstElapsed)) is var age && (age >= KeyLifetime || (call.NoResult && age >= ReviewLifetime));

    // The text.

    /// <summary>The edits that change something, checked so that what the host reads is what the person wrote.</summary>
    private List<FieldEdit> Changed(Reading read, IReadOnlyList<FieldEdit> edits)
    {
        var type = Source.Types.FirstOrDefault(t => t.Key == read.Type) ?? throw Refuse($"The type '{read.Type}' isn't in this host's schema.");
        var changed = new List<FieldEdit>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            // The host reads a key with other characters as a path into a field.
            if (!edit.Key.All(char.IsAsciiLetterOrDigit) || type.Fields.FirstOrDefault(f => f.Key == edit.Key) is not { } field)
            {
                throw Invalid(edit.Key, "isn't a field of this type");
            }
            if (!keys.Add(edit.Key))
            {
                throw Invalid(edit.Key, "is given twice");
            }
            if (field.Localized && read.Locale is { } locale && !read.Locales.Contains(locale))
            {
                // The host would make the language, with nothing in its other fields.
                throw Invalid(edit.Key, $"can't be saved, because the entry has no {locale} yet. Add the language first");
            }
            try
            {
                using var value = JsonDocument.Parse(edit.Json, Strict);
                CheckText(value.RootElement);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
            {
                throw Invalid(edit.Key, e is JsonException ? $"isn't valid JSON: {e.Message}" : "has text that isn't valid Unicode");
            }
            if (field.Kind == "blob" ? !FieldValues.SameFile(edit.Json, Value(read, edit.Key)) : !Equal(edit.Json, Value(read, edit.Key)))
            {
                changed.Add(edit);
            }
        }
        if (changed.Sum(e => (long)Encoding.UTF8.GetByteCount(e.Json)) > MostBytes - 4096)
        {
            throw Refuse("The changed fields are over 16 MB together, which is more than the host takes in one save. Nothing was sent.");
        }
        return changed;
    }

    private static DevToolsException Invalid(string key, string message) => new(Failure.Refused, $"'{key}' {message}. Nothing was sent.")
    {
        Errors = [new InputError($"/set/{key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal)}", message)],
    };

    /// <summary>Half a surrogate pair reads as valid JSON, and the host would get another character. Reading the text throws.</summary>
    private static void CheckText(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                value.GetString();
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    CheckText(item);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    _ = property.Name;
                    CheckText(property.Value);
                }
                break;
        }
    }

    private static string Value(Reading read, string key) => read.Fields.GetValueOrDefault(key) ?? "null";

    /// <summary>As <see cref="Same(string, string)"/>, but of a file only what a person can write counts.</summary>
    private bool SameValue(Reading read, string key, string a, string b) =>
        Source.Types.FirstOrDefault(t => t.Key == read.Type)?.Fields.FirstOrDefault(f => f.Key == key)?.Kind == "blob" ? FieldValues.SameFile(a, b) : Same(a, b);

    private static bool Equal(string a, string b) => Compare(a, b, JsonElement.DeepEquals);

    /// <summary>As <see cref="Equal"/>, but a reference is its entry: the title that the host adds to it may have changed since.</summary>
    private static bool Same(string a, string b) => Compare(a, b, Same);

    private static bool Compare(string a, string b, Func<JsonElement, JsonElement, bool> same)
    {
        using var left = JsonDocument.Parse(a, Deep);
        using var right = JsonDocument.Parse(b, Deep);
        try
        {
            return same(left.RootElement, right.RootElement);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            // Text that isn't valid Unicode or a property given twice, which the host has from elsewhere. Then the person decides.
            return false;
        }
    }

    private static bool Same(JsonElement a, JsonElement b)
    {
        if (a.ValueKind == JsonValueKind.Array && b.ValueKind == JsonValueKind.Array)
        {
            return a.GetArrayLength() == b.GetArrayLength() && a.EnumerateArray().Zip(b.EnumerateArray()).All(p => Same(p.First, p.Second));
        }
        if (a.ValueKind != JsonValueKind.Object || b.ValueKind != JsonValueKind.Object)
        {
            return JsonElement.DeepEquals(a, b);
        }
        var stub = JsonValues.DirectRef(a) is not null && JsonValues.DirectRef(b) is not null;
        var (left, right) = (Properties(a), Properties(b));
        return left.Count == right.Count && left.All(p => right.TryGetValue(p.Key, out var other) && Same(p.Value, other));

        Dictionary<string, JsonElement> Properties(JsonElement value) =>
            value.EnumerateObject().Where(p => !stub || p.Name != "sys").ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = 1000 }))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // The answers.

    private static Guid IdOf(Outcome.Done made)
    {
        using var answer = JsonDocument.Parse(made.Answer.Json, Deep);
        return JsonValues.GuidOf(answer.RootElement, "id") ?? throw Refuse("The host made a changeset and didn't say which. Nothing was saved.");
    }

    /// <summary>It is saved, so nothing here may fail. Stopping only leaves out the reading.</summary>
    private async Task<SaveOutcome> SavedAsync(Saving saving, Outcome.Done done, CancellationToken ct)
    {
        EntryDetail? entry = null;
        try
        {
            entry = await Source.GetAsync(saving.Read.Id, saving.Read.Locale, ct, saving.Base!.Value.Changeset).ConfigureAwait(false);
        }
        catch (Exception e) when (e is DevToolsException or ObjectDisposedException or OperationCanceledException)
        {
            // The window says that it is saved, and reads it later.
        }
        var (undo, notes) = (new List<FieldEdit>(), new List<string>());
        try
        {
            using var answer = JsonDocument.Parse(done.Answer.Json, Deep);
            var root = answer.RootElement;
            if (root.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array)
            {
                // A save always names the language, so the host remarks on it for each field that all languages share.
                notes.AddRange(warnings.EnumerateArray().Where(w => JsonValues.String(w, "code") != "invariantFields").Select(w => JsonValues.String(w, "message")).OfType<string>().Distinct());
            }
            // Only the values are taken from the host's undo, and only of the fields that were saved. What it says of operation and entry doesn't matter.
            if (entry?.Reading is Reading after && root.TryGetProperty("undo", out var call) && call.ValueKind == JsonValueKind.Object
                && call.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object
                // Something newer than the save was read. Undoing on top of that would undo the other person's edit.
                && RecordReader.Long(input, "baseRevision") == after.Revision
                && input.TryGetProperty("set", out var set) && set.ValueKind == JsonValueKind.Object)
            {
                undo.AddRange(saving.Edits.Where(e => set.TryGetProperty(e.Key, out _)).Select(e => new FieldEdit(e.Key, set.GetProperty(e.Key).GetRawText())));
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // An answer that can't be read leaves out the undo and the notes.
        }
        return new SaveOutcome.Saved(entry, undo.Count > 0 ? new DraftSave(entry!, undo) : null, notes);
    }
}
