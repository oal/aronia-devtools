using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;

namespace Aronia.DevTools.Demo;

/// <summary>
/// One field in many entries, by the rules of the real hosts (Writing/Fields.cs). By hand, the host refuses the articles in rows 9, 109 and so on. Bo Lund has those
/// in rows 2, 12 and so on open. A colleague changes those in rows 14, 114 and so on before the first run, and the first answer about those in rows 27, 127 and so on is lost.
/// </summary>
public sealed partial class DemoSaves
{
    private sealed class FieldReview : Review
    {
        public required DemoSaves Owner;
        public required Target Target;
        public required FieldInfo Field;
        public required FieldEdit Edit;
        public required string? Locale;
        public required IReadOnlyList<FieldEntry> Seen, Steps;
        public readonly Lock Lock = new();
        public Task<Outcome>? Run;
        /// <summary>The changeset it was written in, when it was, though nobody knows.</summary>
        public Guid? Written;
        public bool MayHaveRun;
    }

    /// <summary>An entry that the host refuses in a check of many.</summary>
    public Guid? RefuseEntry { get; set; }

    public async Task<Review> CheckFieldAsync(EditTarget target, ITable table, IReadOnlyList<Guid> entries, FieldEdit edit, CancellationToken ct)
    {
        if (target is not Target mine || table is not DemoTable) { throw new ArgumentException("It wasn't made by this workspace. Nothing was sent."); }
        var chosen = entries.Distinct().ToList();
        var field = table.Type.Fields.FirstOrDefault(f => f.Key == edit.Key) ?? throw No($"'{edit.Key}' isn't a field of this type.");
        if ((ManyEntries.WhyNot(chosen.Count) ?? ManyEntries.WhyNot(field) ?? Ended(mine)) is { } why) { throw No(why); }
        try { using var value = JsonDocument.Parse(edit.Json); } catch (JsonException e) { throw No($"'{edit.Key}' isn't valid JSON: {e.Message}"); }
        if (_pending.Keys.FirstOrDefault(chosen.Contains) is var waiting && waiting != default) { throw No($"An earlier save of {_pending[waiting].Save.Read.Title} has no answer yet. Ask for that one first."); }
        await ask("check", "plans.apply", ct);

        var changeset = Place(mine)?.Id;
        var seen = chosen.Select(id => Read(id, table, field, changeset)).ToList();
        var steps = seen.Where(f => f.Why is null && !FieldPage.Is(field, f.Value, edit.Json)).ToList();
        var page = new FieldPage(table.Type, field, table.Locale, changeset, NewText(field, edit));
        foreach (var entry in seen.Where(f => f.Why is not null)) { page.TakeOut(entry, [entry.Why!]); }
        // As a real host does, it stops at the first one that it refuses.
        if (page.Out.Count == 0 && steps.Find(s => s.Id == RefuseEntry || (Surprises && table.Type.Key == "article" && content.Find(s.Id).Row % 100 == 9)) is { } refused)
        {
            page.TakeOut(refused, ["Its author has asked that nobody changes it before the summer."]);
            steps.Remove(refused);
        }
        var nothing = page.NothingToDo(steps.Count);
        return new FieldReview
        {
            Owner = this, Target = mine, Field = field, Edit = edit, Locale = table.Locale, Seen = seen, Steps = steps,
            Environment = workspace.Environment, EnvironmentKind = workspace.EnvironmentKind,
            Operation = new("plans.apply", "Apply a content plan.", Effect.Write, []), Call = new("plans.apply", "{}"),
            Preview = page.Draw(steps, seen.Count - steps.Count - page.Out.Count, new Dictionary<Guid, string?>(), Answer(changeset, steps, true)),
            Consent = Consent, Until = Now.AddMinutes(10), NotShown = [FieldPage.Gap], TakeOut = [.. page.Out], NothingToDo = nothing,
            Destination = mine.Chosen is { } c && changeset is not null ? new(c.Id, c.Title) : new(null, EditTarget.NewTitle) { Makes = true },
        };
    }

    /// <summary>Runs a review of <see cref="CheckFieldAsync"/>. Null when it is of another operation.</summary>
    public Task<Outcome>? RunAsync(Review review, string? typedName, CancellationToken ct)
    {
        if (review is not FieldReview mine) { return null; }
        if (mine.Owner != this) { throw new ArgumentException("The review wasn't made by this workspace. Nothing was sent."); }
        if (mine.NothingToDo is { } nothing) { return Task.FromResult<Outcome>(new Outcome.Refused(No($"{nothing} Nothing was sent."))); }
        if (mine.Consent == Consent.Name && typedName != workspace.Environment.Name)
        {
            return Task.FromResult<Outcome>(new Outcome.Refused(No($"Type the environment's name, {workspace.Environment.Name}, to run this. Nothing was sent.")));
        }
        lock (mine.Lock)
        {
            if (mine.Run is null || (mine.Run.IsCompleted && (!mine.Run.IsCompletedSuccessfully || mine.Run.Result is Outcome.Unknown))) { mine.Run = DeliverAsync(mine, ct); }
            return mine.Run;
        }
    }

    private async Task<Outcome> DeliverAsync(FieldReview review, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            if (!review.MayHaveRun && Now >= review.Until) { return new Outcome.Stale("The review is too old. Nothing was sent."); }
            var articles = Surprises && content.Find(review.Seen[0].Id).Type.Key == "article";
            bool First(int row) => articles && review.Steps.Any(s => content.Find(s.Id).Row % 100 == row && _met.Add(s.Id));
            if (review.Destination!.Changeset is { } there && First(14))
            {
                foreach (var step in review.Steps.Where(s => content.Find(s.Id).Row % 100 == 14)) { Colleague(there, step.Id, review.Edit.Key, review.Field.Editor is InputKind.Number or InputKind.Integer ? "12345" : "null"); }
            }
            await ask("run", "plans.apply", ct);
            if (review.Written is { } written) { return Done(review, written, true); }
            var table = await workspace.OpenAsync(content.Find(review.Seen[0].Id).Type.Key, review.Locale, ct, review.Destination.Changeset);
            var changeset = Ended(review.Target) is null ? Place(review.Target)?.Id : null;
            var moved = review.Destination.Changeset != changeset ? "The changeset isn't as it was."
                : review.Seen.Where(s => Read(s.Id, table, review.Field, changeset) is var now && (now.Why is not null || !FieldPage.Is(review.Field, now.Value, s.Value))).Select(s => s.Title).ToList() is { Count: > 0 } titles
                    ? $"{string.Join(", ", titles.Take(3))}{(titles.Count > 3 ? $" and {titles.Count - 3:N0} more" : "")} changed since the check." : null;
            if (moved is not null)
            {
                return review.MayHaveRun ? new Outcome.Unknown("It may have been carried out. The host has no result of it so far.", "Ask again in a while, or look at what it changes before you check it again.")
                    : new Outcome.Stale($"{moved} Nothing was sent.");
            }
            var lose = LoseNext ?? (First(27) ? true : null);
            LoseNext = null;
            if (lose == false)
            {
                review.MayHaveRun = true;
                return Lost();
            }
            review.Target.Chosen ??= workspace.Changesets.Make();
            var view = workspace.Changesets.View(review.Target.Chosen.Id);
            foreach (var step in review.Steps) { view.Save(step.Id, review.Edit.Key, review.Edit.Json, review.Locale); }
            if (lose is not null)
            {
                (review.MayHaveRun, review.Written) = (true, review.Target.Chosen.Id);
                return Lost();
            }
            return Done(review, review.Target.Chosen.Id, false);
        }
        finally { _one.Release(); }

        Outcome.Unknown Lost() => new($"It may have been carried out. No answer from {workspace.Environment.Url.Host}.", "Ask again: the call is sent with the same key, so that it isn't done twice.");
    }

    private Outcome.Done Done(FieldReview review, Guid changeset, bool repeated)
    {
        review.Target.Used = Now;
        using var answer = JsonDocument.Parse(Answer(changeset, review.Steps, false));
        return new(Host.Answers.Read("plans.apply", answer.RootElement), repeated);
    }

    private static DevToolsException No(string why) => new(Failure.Refused, why);

    /// <summary>The changeset that is written in, or null when a new one is made. Throws when the one that was chosen can't be used.</summary>
    private ChangesetChoice? Place(Target target)
    {
        if (target.Chosen is { } chosen)
        {
            try { target.Chosen = workspace.Changesets.Get(chosen.Id) with { Entries = null }; }
            catch (DevToolsException) when (Here) { target.Chosen = null; }
            if (target.Chosen is { State: not "open" } ended) { target.Chosen = Here ? null : throw No(NotOpen(ended)); }
        }
        return target.Chosen ??= workspace.Changesets.List().Items.FirstOrDefault(c => c is { Mine: true, State: "open", Title: EditTarget.NewTitle });
    }

    /// <summary>Why the leave to edit no longer holds, or null.</summary>
    private string? Ended(Target target) => Here ? null : target != _latest ? "Another changeset was chosen since."
        : Now - target.Used >= TimeSpan.FromHours(1) ? "Nothing was saved for an hour. Choose the changeset again to go on." : null;

    private FieldEntry Read(Guid id, ITable table, FieldInfo field, Guid? changeset)
    {
        var (type, row) = content.Find(id);
        var (detail, view) = (content.Detail(id, table.Locale), changeset is { } c ? workspace.Changesets.View(c) : null);
        if (view is not null) { detail = view.Of(type, row, detail, table.Locale); }
        var enters = view?.FromSharedDraft(type, row) ?? type.Status(row) == "draft";
        var why = type.Key != table.Type.Key ? $"It is of the type {type.Key}, and not {table.Type.Key}."
            : view?.Parts.GetValueOrDefault(id) == ChangesetPart.Deletes ? "The changeset deletes the entry, so it can't also draft it."
            : view?.Parts.GetValueOrDefault(id) == ChangesetPart.Unpublishes ? "The changeset unpublishes the entry, so it can't also draft it."
            : enters && detail.Locales.Count > 1 ? "The changeset has no draft of it yet. Add it to the changeset first, with its languages."
            : null;
        var open = type.Key == "article" && row % 10 == 2 ? new[] { "Bo Lund has it open." } : [];
        return new(id, detail.Title, table.Locale, why is null ? ValueOf(detail, field.Key) : "null", 1, enters, why, open);
    }

    private string? NewText(FieldInfo field, FieldEdit edit)
    {
        using var value = JsonDocument.Parse(edit.Json);
        var items = value.RootElement.ValueKind == JsonValueKind.Array ? [.. value.RootElement.EnumerateArray()] : new[] { value.RootElement };
        return field.Editor != InputKind.Entry || value.RootElement.ValueKind == JsonValueKind.Null ? FieldPage.Shown(field, edit.Json) : string.Join(", ", items.Select(TitleOf));

        string TitleOf(JsonElement item) => (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var inside) ? inside : item) is var id && id.ValueKind == JsonValueKind.String
            && Guid.TryParse(id.GetString(), out var entry) && content.Find(entry) is var (type, row) ? type.Title(row) : item.GetRawText();
    }

    private static string Answer(Guid? changeset, IReadOnlyList<FieldEntry> steps, bool dry)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new() { Indented = true }))
        {
            w.WriteStartObject();
            if (changeset is { } id) { w.WriteString("changeset", id); }
            w.WriteStartArray("steps");
            foreach (var (step, i) in steps.Select((s, i) => (s, i)))
            {
                w.WriteStartObject();
                w.WriteNumber("index", i);
                w.WriteString("action", "set");
                w.WriteString("entry", step.Id);
                w.WriteString("outcome", "updated");
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteBoolean("published", false);
            w.WriteBoolean("dryRun", dry);
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
