using Avalonia.Controls;
using Avalonia.Threading;
using Aronia.DevTools.Core;

namespace Aronia.DevTools;

/// <summary>
/// The texts that aren't saved, and saving them. On this machine nothing is asked: the host side finds or makes the changeset, and the window then shows content
/// through it. Elsewhere the person agrees once for each changeset (docs/editing.md, section 7). The window asks here before it leaves something unsaved.
/// </summary>
public sealed class Editing
{
    private readonly IFrame _frame;
    private readonly Changesets _changesets;
    private readonly Dictionary<(Guid Id, string? Locale), EntryEdit> _all = [];
    private Uri? _host;
    private IWorkspace? _workspace;
    private EditTarget? _target;
    private Task<EditTarget>? _learning;
    // The environment's name as the person typed it for the agreement that holds now.
    private string? _typed;
    private bool _moving;

    /// <summary>Something about this entry's texts changed.</summary>
    public event Action<EntryEdit>? Changed;
    /// <summary>The entry is known to be like this now, after a save by this person (true), or because a save met another change.</summary>
    public event Action<EntryEdit, EntryDetail, bool>? Learned;
    /// <summary>It was saved, and couldn't be read afterwards.</summary>
    public event Action<EntryEdit>? Unread;
    /// <summary>Something was saved in the host's content.</summary>
    public event Action? Wrote;

    public Editing(IFrame frame, Changesets changesets) => (_frame, _changesets) = (frame, changesets);

    /// <summary>Whether saves go without any question: a development or test host on this machine.</summary>
    public bool Here => _workspace is { } w && Consents.For(w.EnvironmentKind, w.Environment.Url, new Operation("entries.update", "", Core.Effect.Write, [])) == Consent.Enter;
    /// <summary>Whether the person has agreed to saves in the chosen changeset, or doesn't have to.</summary>
    public bool Agreed => Here || _target is not null;

    public IReadOnlyList<EntryEdit> Unsaved => [.. _all.Values.Where(e => e.Matters)];
    public EntryEdit? Of(Guid id, string? locale) => _all.GetValueOrDefault((id, locale));

    /// <summary>The changeset's name as a save button has it.</summary>
    public string Where => (_target?.Changeset ?? _changesets.Current) is { } c ? Changesets.Name(c.Title) : Here ? EditTarget.NewTitle : "a changeset";

    /// <summary>The entry whose save takes the window to another changeset at this moment. It is known in that one already.</summary>
    public Guid? Moving { get; private set; }

    /// <summary>Another environment is open, or none. The texts wait for the same host to be opened again.</summary>
    public void Enter(IWorkspace? workspace)
    {
        (_workspace, _target, _learning, _typed, _making) = (workspace, null, null, null, null);
        if (workspace is not null)
        {
            if (_host != workspace.Environment.Url) { _all.Clear(); New.Clear(); }
            _host = workspace.Environment.Url;
        }
        foreach (var (key, edit) in _all.ToList())
        {
            if (!edit.Matters) { _all.Remove(key); continue; }
            // What was read belongs to the connection before this one.
            if (edit.Pending is not null || edit.Saving) { (edit.Said, edit.Tone) = ("The last save had no answer. The entry is read again to see whether it was saved.", Tone.Attention); }
            (edit.Stale, edit.Saving, edit.Pending, edit.Undo) = (true, false, null, null);
        }
        Changed_(null);
    }

    /// <summary>Another changeset is shown, or none.</summary>
    public void OnChangeset()
    {
        if (_moving) { return; }
        if (_target is null) { _learning = null; return; }
        if (_changesets.Current is { } now ? now.Id == _target.Changeset?.Id : Here) { return; }
        (_target, _learning, _typed) = (null, null, null);
        // An undo belongs to the changeset it was made in.
        foreach (var edit in _all.Values) { edit.Undo = null; }
        Changed_(null);
    }

    private void Changed_(EntryEdit? edit)
    {
        if (edit is not null) { Changed?.Invoke(edit); } else { foreach (var e in _all.Values.ToList()) { Changed?.Invoke(e); } }
    }

    // Starting.

    /// <summary>Why nothing can be edited on this host. Null when it can, or isn't known yet.</summary>
    public string? Off => _changesets.No;

    /// <summary>
    /// Makes sure that the person may edit: on this machine always, elsewhere after they agreed to a changeset. The changeset that is shown may be another one afterwards.
    /// </summary>
    public async Task<bool> MayAsync()
    {
        if (_workspace is not { } workspace) { return false; }
        if (!Here) { return _target is not null || await AgreeAsync(null); }
        // Which changeset it will be is read meanwhile, for the button. A failure shows when the person saves.
        _ = TargetAsync().ContinueWith(t => { _ = t.Exception; Dispatcher.UIThread.Post(() => { if (workspace == _workspace) { Changed_(null); } }); }, TaskScheduler.Default);
        return true;
    }

    /// <summary>
    /// What a reviewed call that writes drafts is made with: the changeset as for a save. On this machine nothing is asked. Elsewhere the person agrees to a changeset
    /// when they haven't, and has then typed the name for this call too. Null when they don't.
    /// </summary>
    /// <param name="again">Asks although they have agreed to one, for a host that wants them to.</param>
    public async Task<Agreement?> ForReviewAsync(bool again = false)
    {
        if (_workspace is not { } workspace) { return null; }
        if (Here)
        {
            // The list is shown as that changeset has it first, or what stands there already would look like somebody's change.
            var found = await FoundAsync(workspace);
            if (workspace != _workspace) { return null; }
            Move(found);
            return new(await TargetAsync(), null);
        }
        if (!again && _target is { } held) { return new(held, null); }
        (_target, _learning, _typed) = (null, null, null);
        return await AgreeAsync(null) ? new(_target!, _typed) : null;
    }

    // The changeset that is being made, whose answer was lost.
    private Review? _making;
    // The way to it, which two forms that ask at once have between them, or each would make one.
    private (IWorkspace For, Task<ChangesetChoice?> Way)? _finding;

    /// <summary>
    /// The changeset that something new is checked in, with the environment's name when the person typed it for this. On this machine nothing is asked: it is the one
    /// that a save would go to, and it is made when there is none, since a check needs one. An empty one that is left is found again. Null when the person doesn't agree.
    /// </summary>
    /// <param name="again">Asks although they have agreed to one.</param>
    public async Task<(ChangesetChoice Changeset, string? Typed)?> ForNewAsync(bool again = false)
    {
        if (_workspace is not { } workspace) { return null; }
        if (!Here) { return await ForReviewAsync(again) is { Target.Changeset: { } agreed, Typed: var typed } ? (agreed, typed) : null; }
        if (_finding is not { Way.IsCompleted: false } finding || finding.For != workspace) { _finding = finding = (workspace, FindOrMakeAsync(workspace)); }
        return await finding.Way is { } changeset && workspace == _workspace ? (changeset, null) : null;
    }

    private async Task<ChangesetChoice?> FindOrMakeAsync(IWorkspace workspace)
    {
        var making = _making;
        var found = await FoundAsync(workspace);
        if (found is not null || workspace != _workspace) { return found; }
        // The same review again when its answer was lost, so that there aren't two.
        _making = making ??= await Task.Run(() => workspace.CheckAsync(new("changesets.create", $$"""{"title":{{JsonEdit.Text(EditTarget.NewTitle).GetRawText()}}}"""), CancellationToken.None));
        var outcome = await Task.Run(() => workspace.RunAsync(making, null, CancellationToken.None));
        if (outcome is not Outcome.Unknown) { _making = null; }
        switch (outcome)
        {
            case Outcome.Done done:
                using (var json = System.Text.Json.JsonDocument.Parse(done.Answer.Json)) { return await workspace.ChangesetAsync(json.RootElement.GetProperty("id").GetGuid(), CancellationToken.None); }
            case Outcome.Refused refused: throw refused.Problem;
            case Outcome.Stale stale: throw new DevToolsException(Failure.Refused, stale.Message);
            default: throw new DevToolsException(Failure.Unreachable, "It isn't known whether the changeset was made.", "Review it again. That asks for the same one, so there won't be two.");
        }
    }

    /// <summary>The changeset that a save on this machine would go to, or null when it would make one.</summary>
    private Task<ChangesetChoice?> FoundAsync(IWorkspace workspace)
    {
        Guid?[] known = [_changesets.Current?.Id, _target?.Changeset?.Id, Guid.TryParse(_frame.Settings.Host(workspace.Environment.Url).Changeset, out var last) ? last : null];
        return Task.Run(async () =>
        {
            foreach (var id in known.OfType<Guid>().Distinct())
            {
                try { if (await workspace.ChangesetAsync(id, CancellationToken.None) is { State: "open" } open) { return open; } }
                catch (DevToolsException e) when (e.ChangesetGone) { }
            }
            return (await workspace.ChangesetsAsync(CancellationToken.None)).Items.FirstOrDefault(c => c is { Mine: true, State: "open", Title: EditTarget.NewTitle });
        });
    }

    /// <summary>The entries of these that have something in the field that isn't saved, or a save without an answer. Another way to write them would meet that.</summary>
    public IReadOnlyList<EntryEdit> Meeting(IReadOnlySet<Guid> entries, string field) =>
        [.. _all.Values.Where(e => entries.Contains(e.Id) && (e.Saving || e.Pending is not null || (e.Texts.TryGetValue(field, out var text) && text.IsChanged)))];

    /// <summary>A reviewed call wrote drafts in this changeset. The window shows content through it from now on.</summary>
    /// <returns>Whether that is another one than before.</returns>
    public bool Took(ChangesetChoice? changeset)
    {
        var moves = Move(changeset);
        if (!moves) { _changesets.Check(TimeSpan.Zero); }
        Wrote?.Invoke();
        return moves;
    }

    private bool Move(ChangesetChoice? changeset)
    {
        if (changeset is null || changeset.Id == _changesets.Current?.Id) { return false; }
        _moving = true;
        _changesets.Use(changeset);
        _moving = false;
        // On this machine the next save finds it as the one that is shown.
        if (_target?.Changeset?.Id != changeset.Id) { (_target, _learning, _typed) = (null, null, null); }
        return true;
    }

    /// <summary>What is written in a field of this reading, which is made when there is nothing yet.</summary>
    public FieldText Open(EntryDetail shown, string? asked, FieldInfo field)
    {
        var key = (shown.Id, shown.Locale);
        if (!_all.TryGetValue(key, out var edit)) { edit = _all[key] = new(shown, asked); }
        if (edit.Texts.TryGetValue(field.Key, out var text)) { return text; }
        // The person sees the newest reading. With nothing written it is the one to go by, and else each text is held against it.
        if (!ReferenceEquals(edit.Read, shown) && !edit.Saving && edit.Pending is null) { if (edit.Matters) { edit.Rebase(shown); } else { edit.Read = shown; } }
        var value = edit.Read.Fields.FirstOrDefault(f => f.Key == field.Key);
        text = edit.Texts[field.Key] = new(field, value);
        text.Changed += () => { edit.Errors.Remove(field.Key); if (!edit.Saving && edit.Pending is null) { (edit.Said, edit.Notes, edit.Undo) = (null, [], null); } Changed_(edit); };
        return text;
    }

    /// <summary>The editor of a field closed. A text that says nothing new is forgotten.</summary>
    public void Close(EntryEdit edit, string key)
    {
        if (edit.Texts.TryGetValue(key, out var text) && !text.IsChanged && !edit.Conflicts.ContainsKey(key)) { edit.Texts.Remove(key); }
        Changed_(edit);
    }

    public void Discard(EntryEdit edit, string? key = null)
    {
        foreach (var k in key is null ? edit.Texts.Keys.ToList() : [key]) { edit.Texts.Remove(k); edit.Conflicts.Remove(k); edit.Errors.Remove(k); }
        if (!edit.Dirty && edit.Pending is null) { (edit.Said, edit.NeedsAdding) = (null, false); }
        Changed_(edit);
    }

    /// <summary>The entry was read, which a text that lost its reading has waited for.</summary>
    public void Seen(EntryDetail detail)
    {
        if (Of(detail.Id, detail.Locale) is not { Stale: true } edit) { return; }
        edit.Rebase(detail);
        if (edit.Conflicts.Count > 0) { (edit.Said, edit.Tone) = (Conflicted(edit), Tone.Attention); }
        else { edit.Said = null; }
        Changed_(edit);
    }

    // Conflicts.

    private static string Conflicted(EntryEdit edit) => edit.Conflicts.Count == 1 ? $"{edit.Conflicts.Keys.First()} was changed by someone else since you opened it. Choose what to keep." : $"{edit.Conflicts.Count} fields were changed by someone else since you opened them. Choose what to keep in each.";

    /// <summary>Drops the person's text, and keeps what is there now.</summary>
    public void KeepTheirs(EntryEdit edit, string key) { Discard(edit, key); Settled(edit, true); }

    /// <summary>Keeps the person's text over what is there now, which they have seen.</summary>
    /// <param name="go">Whether the save goes on once every conflict is settled.</param>
    public void KeepMine(EntryEdit edit, string key, bool go)
    {
        if (!edit.Conflicts.Remove(key, out var now) || !edit.Texts.TryGetValue(key, out var text)) { return; }
        text.Rebase(now);
        Settled(edit, go);
    }

    private void Settled(EntryEdit edit, bool go)
    {
        edit.Said = edit.Conflicts.Count > 0 ? Conflicted(edit) : null;
        Changed_(edit);
        // The person asked to save before the conflict came, and has answered what stood in the way.
        if (go && edit.Conflicts.Count == 0 && edit.Dirty) { _ = SaveAsync(edit); }
    }

    // Saving.

    private Task<EditTarget> TargetAsync()
    {
        if (_target is { } target) { return Task.FromResult(target); }
        if (_learning is { IsFaulted: false, IsCanceled: false } learning) { return learning; }
        var workspace = _workspace!;
        // The person's last changeset on this host, when none is shown. Whether it still is open is for the host side to see.
        var from = _changesets.Current?.Id ?? (Guid.TryParse(_frame.Settings.Host(workspace.Environment.Url).Changeset, out var last) ? last : null);
        return _learning = Learn();
        async Task<EditTarget> Learn()
        {
            var found = await Task.Run(() => workspace.EditAsync(from, null, CancellationToken.None));
            if (workspace == _workspace && (_changesets.Current is null || _changesets.Current.Id == from)) { _target = found; }
            return found;
        }
    }

    /// <summary>Saves every changed field of an entry in one call.</summary>
    /// <returns>Whether nothing of it is left to save.</returns>
    public async Task<bool> SaveAsync(EntryEdit edit)
    {
        if (_workspace is not { } workspace || edit.Saving) { return false; }
        if (edit.Pending is not null) { return Say(edit, "The save before this one has no answer yet. Ask again first.", Tone.Attention); }
        if (edit.Conflicts.Count > 0) { return Say(edit, Conflicted(edit), Tone.Attention); }
        edit.Errors.Clear();
        var edits = new List<FieldEdit>();
        foreach (var text in edit.Changed.ToList())
        {
            if (text.TryRead(out var json, out var error)) { edits.Add(new(text.Field.Key, json)); } else { edit.Errors[text.Field.Key] = error; }
        }
        if (edit.Errors.Count > 0) { return Say(edit, "Nothing was saved. A field can't be read as what it should be.", Tone.Bad); }
        if (edits.Count == 0) { return !edit.Matters; }
        return await SendAsync(workspace, edit, edits, (target, ct) => workspace.SaveAsync(target, new(edit.Read, edits), ct));
    }

    /// <summary>Puts the values before the last save back, as a save of its own.</summary>
    public async Task UndoAsync(EntryEdit edit)
    {
        if (_workspace is not { } workspace || edit is not { Undo: { } undo, Saving: false, Pending: null }) { return; }
        var undone = !edit.Undone;
        if (await SendAsync(workspace, edit, undo.Edits, (target, ct) => workspace.SaveAsync(target, undo, ct)) || edit.Tone == Tone.Good)
        {
            edit.Undone = undone;
            edit.Said = undone ? $"The values before are back in {Where}." : $"Saved in {Where} again.";
            Changed_(edit);
        }
    }

    public async Task<bool> AskAgainAsync(EntryEdit edit)
    {
        if (_workspace is not { } workspace || edit is not { Pending: { } pending, Saving: false }) { return false; }
        return await SendAsync(workspace, edit, edit.Sent, (_, ct) => workspace.AskAgainAsync(pending, ct), asks: true);
    }

    private bool Say(EntryEdit edit, string what, Tone tone) { (edit.Said, edit.Tone, edit.Notes) = (what, tone, []); Changed_(edit); return false; }

    private async Task<bool> SendAsync(IWorkspace workspace, EntryEdit edit, IReadOnlyList<FieldEdit> edits, Func<EditTarget, CancellationToken, Task<SaveOutcome>> send, bool asks = false)
    {
        if (!Here && _target is null && !asks && !await AgreeAsync(null)) { return false; }
        if (edit.Saving || workspace != _workspace) { return false; }
        (edit.Saving, edit.Sent, edit.Said, edit.Notes, edit.NeedsAdding) = (true, edits, null, [], false);
        Changed_(edit);
        SaveOutcome outcome;
        EditTarget? target = null;
        try
        {
            if (edit.Stale)
            {
                var now = await Task.Run(() => workspace.GetAsync(edit.Id, edit.Read.Locale, CancellationToken.None, _changesets.Current?.Id));
                if (workspace != _workspace) { return false; }
                edit.Saving = false;
                Seen(now);
                // The texts stand on another reading now, so they are looked through again.
                return edit.Conflicts.Count == 0 && (!edit.Dirty || await SaveAsync(edit));
            }
            target = asks ? _target : await TargetAsync();
            outcome = await Task.Run(() => send(target!, CancellationToken.None));
        }
        catch (Exception e)
        {
            outcome = new SaveOutcome.Refused(e as DevToolsException ?? new(Failure.Unexpected, e.Message));
        }
        // The window went to another environment, or signed in again, and has marked the text for that.
        if (workspace != _workspace) { return false; }
        edit.Saving = false;
        return await TakeAsync(edit, target ?? _target, outcome);
    }

    private async Task<bool> TakeAsync(EntryEdit edit, EditTarget? target, SaveOutcome outcome)
    {
        if (outcome is not SaveOutcome.Unknown) { edit.Pending = null; }
        switch (outcome)
        {
            case SaveOutcome.Saved saved:
                foreach (var sent in edit.Sent)
                {
                    // What was written while the save was on its way isn't saved.
                    if (edit.Texts.TryGetValue(sent.Key, out var text) && text.TryRead(out var json, out _) && json == sent.Json) { edit.Texts.Remove(sent.Key); }
                }
                // What is left of a text that was sent goes on from the value it was saved as.
                foreach (var sent in edit.Sent)
                {
                    if (edit.Texts.TryGetValue(sent.Key, out var text) && saved.Entry?.Fields.FirstOrDefault(f => f.Key == sent.Key) is { } there) { text.Rebase(there); }
                }
                foreach (var idle in edit.Texts.Where(t => !t.Value.IsChanged).Select(t => t.Key).ToList()) { edit.Texts.Remove(idle); }
                (edit.Undo, edit.Undone, edit.Notes, edit.Said, edit.Tone) = (saved.Undo, false, saved.Notes, null, Tone.Good);
                if (saved.Entry is { } entry) { Stand(edit, entry); } else { edit.Stale = true; }
                Move(target, edit, saved.Entry, true);
                // With something written since, the bar tells that instead.
                edit.Said = edit.Conflicts.Count > 0 ? Conflicted(edit) : edit.Dirty ? null : $"Saved in {Where}.";
                if (edit.Conflicts.Count > 0) { edit.Tone = Tone.Attention; }
                Changed_(edit);
                Forget();
                Wrote?.Invoke();
                return !edit.Matters;
            case SaveOutcome.Conflict conflict:
                edit.Undo = null;
                foreach (var sent in edit.Sent)
                {
                    // An undo has no text of the person's, so it becomes one that they can choose.
                    if (edit.Texts.ContainsKey(sent.Key) || FieldOf(edit, sent.Key) is not { } field) { continue; }
                    var was = edit.Read.Fields.First(f => f.Key == sent.Key);
                    edit.Texts[sent.Key] = new(field, was with { Raw = sent.Json, Markdown = field.Kind == "richText" ? FieldValues.MarkdownFor(sent.Json) : null, Refs = was.Refs });
                    edit.Texts[sent.Key].Rebase(was);
                }
                Stand(edit, conflict.Now);
                foreach (var key in conflict.Keys)
                {
                    if (edit.Texts.ContainsKey(key) && conflict.Now.Fields.FirstOrDefault(f => f.Key == key) is { } now) { edit.Conflicts[key] = now; }
                }
                Move(target, edit, conflict.Now, false);
                return Say(edit, Conflicted(edit), Tone.Attention);
            case SaveOutcome.Closed closed:
                (_target, _learning, _typed, edit.Undo) = (null, null, null, null);
                Say(edit, $"{closed.Message} Your text is still here.", Tone.Attention);
                return await AgreeAsync(closed.Message) && await SaveAsync(edit);
            case SaveOutcome.Unknown unknown:
                edit.Pending = unknown.Save;
                return Say(edit, unknown.Message, Tone.Attention);
            case SaveOutcome.Refused { Problem: var problem }:
                if (problem.Failure == Failure.NotSignedIn) { edit.Stale = true; _frame.SignedOut(problem); return false; }
                foreach (var error in problem.Errors)
                {
                    var key = error.Pointer.Split('/') is ["", "set", var name, ..] ? name.Replace("~1", "/").Replace("~0", "~") : null;
                    if (key is not null && edit.Texts.ContainsKey(key)) { edit.Errors[key] = error.Message; }
                }
                // Elsewhere the changeset may have a part of the entry only, which the save finds out.
                edit.NeedsAdding = !Here && _changesets.Current is not null && problem.Message.Contains("Add the entry to the changeset", StringComparison.Ordinal);
                return Say(edit, problem.Hint is { } hint && hint != problem.Message ? $"{problem.Message} {hint}" : problem.Message, Tone.Bad);
            default: return false;
        }
    }

    /// <summary>What came of earlier saves is kept for the entries that were saved last.</summary>
    private void Forget()
    {
        var idle = _all.Where(e => !e.Value.Matters && e.Value.Texts.Count == 0).Select(e => e.Key).ToList();
        foreach (var key in idle.Take(idle.Count - 20)) { _all.Remove(key); }
    }

    private FieldInfo? FieldOf(EntryEdit edit, string key) => _workspace?.Types.FirstOrDefault(t => t.Key == edit.Read.Type)?.Fields.FirstOrDefault(f => f.Key == key);

    /// <summary>The entry was read again, and the texts that are left go on from that.</summary>
    private static void Stand(EntryEdit edit, EntryDetail now) => edit.Rebase(now);

    /// <summary>Shows content through the changeset that the save went to, when it is another one than before.</summary>
    private void Move(EditTarget? target, EntryEdit edit, EntryDetail? now, bool saved)
    {
        var moves = target?.Changeset is { } to && to.Id != _changesets.Current?.Id && target == _target;
        if (moves)
        {
            // What was read is of the changeset, so the drawer needn't ask for it again.
            (_moving, Moving) = (true, now?.Id);
            _changesets.Use(target!.Changeset!);
            (_moving, Moving) = (false, null);
        }
        if (now is not null) { Learned?.Invoke(edit, now, saved); } else if (!moves) { Unread?.Invoke(edit); }
        if (!moves && _changesets.Current?.Entries?.ContainsKey(edit.Id) == false) { _changesets.Check(TimeSpan.Zero); }
    }

    // Elsewhere.

    private Task<bool>? _asking;

    /// <summary>Shows the card on which the person agrees to save in a changeset. The window then shows content through it.</summary>
    /// <param name="why">Why it is asked again.</param>
    private Task<bool> AgreeAsync(string? why)
    {
        // Two saves at once, or a second click on a field, have one card between them.
        if (_asking is { IsCompleted: false } asking) { return asking; }
        return _asking = Ask();
        async Task<bool> Ask()
        {
            if (_workspace is not { } workspace) { return false; }
            var agreed = await AgreeCard.ShowAsync(_frame, workspace, _changesets.Current, why);
            if (agreed is not { Target.Changeset: { } changeset } || workspace != _workspace) { return false; }
            _moving = true;
            (_target, _typed) = (agreed.Target, agreed.Typed);
            _changesets.Use(changeset);
            _moving = false;
            foreach (var edit in _all.Values) { edit.Undo = null; }
            Changed_(null);
            return true;
        }
    }

    /// <summary>The entry as the changeset has it, when it has none and only the shared draft does. The host gives such an entry no language there.</summary>
    public async Task<EntryDetail?> MissingAsync(Guid entry, string? locale, ChangesetChoice changeset) =>
        _workspace is { } workspace && await Task.Run(() => workspace.GetAsync(entry, locale, CancellationToken.None, changeset.Id)) is { FromSharedDraft: true } found ? found : null;

    /// <summary>Adds an entry to the changeset where only the shared draft has it. It is reviewed as any call, and agreed to with the click that asked for it.</summary>
    /// <returns>Why it wasn't added, or null.</returns>
    /// <param name="to">Another changeset than the one that is shown.</param>
    public async Task<string?> AddAsync(EntryDetail entry, ChangesetChoice? to = null)
    {
        if (_workspace is not { } workspace) { return "No environment is open."; }
        if (!Here && _target is null && !await AgreeAsync(null)) { return "It wasn't added."; }
        if ((to ?? _changesets.Current) is not { } changeset) { return "Choose a changeset first."; }
        try
        {
            // The host refuses a language that the entry lacks.
            var parts = new List<string> { "\"invariant\"" };
            if (entry.Locale is { } locale && entry.Locales.Contains(locale)) { parts.Add(JsonEdit.Text(locale).GetRawText()); }
            var call = new OperationCall("changesets.addEntry", $$"""{"changeset":"{{changeset.Id}}","entry":"{{entry.Id}}","parts":[{{string.Join(",", parts)}}]}""");
            var outcome = await Task.Run(async () => await workspace.RunAsync(await workspace.CheckAsync(call, CancellationToken.None), _typed, CancellationToken.None));
            if (workspace != _workspace) { return null; }
            switch (outcome)
            {
                case Outcome.Done:
                    _changesets.Check(TimeSpan.Zero);
                    if (Of(entry.Id, entry.Locale) is { } edit) { (edit.NeedsAdding, edit.Said, edit.Stale) = (false, null, true); }
                    Wrote?.Invoke();
                    return null;
                case Outcome.Refused refused: return refused.Problem.Message;
                case Outcome.Stale stale: return stale.Message;
                default: return "It may have been added. Refresh to see.";
            }
        }
        catch (Exception e) { return e.Message; }
    }

    // Leaving.

    /// <summary>Whether another host may be opened. The same one may be opened again without a question, since the texts wait for it.</summary>
    public Task<bool> MayOpenAsync(EnvironmentRef to) => _host is null || _host == to.Url ? Task.FromResult(true) : LeaveAllAsync($"open {to.Name}");

    /// <summary>What is written for entries and languages that aren't made yet, by what it is for.</summary>
    public Dictionary<string, NewPage> New { get; } = [];
    public IReadOnlyList<string> Written => [.. New.Values.Where(p => p.Written).Select(p => p.Title)];

    /// <summary>As <see cref="LeaveAsync"/>, and also for what is written for something new, which doesn't depend on the changeset.</summary>
    public async Task<bool> LeaveAllAsync(string what)
    {
        if (!await LeaveAsync(what)) { return false; }
        if (Written is { Count: > 0 } written && !await LeaveCard.LoseAsync(_frame.Overlays, written, what)) { return false; }
        New.Clear();
        return true;
    }

    /// <summary>Asks what to do with what isn't saved, when there is something.</summary>
    /// <param name="what">What the person is about to do, as in "Before you ...".</param>
    /// <returns>Whether they may go on.</returns>
    public async Task<bool> LeaveAsync(string what)
    {
        for (var turn = 0; turn < 50 && _all.Values.Any(e => e.Saving); turn++) { await Task.Delay(100); }
        if (Unsaved is not { Count: > 0 } unsaved) { return true; }
        var answer = await LeaveCard.ShowAsync(_frame.Overlays, unsaved, what, Where, _workspace is not null);
        if (answer == LeaveCard.Answer.Discard) { foreach (var edit in unsaved) { edit.Pending = null; Discard(edit); } _all.Clear(); return true; }
        if (answer != LeaveCard.Answer.Save) { return false; }
        foreach (var edit in unsaved)
        {
            if (edit.Pending is not null) { await AskAgainAsync(edit); }
            if (!edit.Matters || await SaveAsync(edit)) { continue; }
            Shown?.Invoke(edit);
            return false;
        }
        return Unsaved.Count == 0;
    }

    /// <summary>The person should see this entry, since something of it is left to do.</summary>
    public event Action<EntryEdit>? Shown;
    public void Show(EntryEdit edit) => Shown?.Invoke(edit);
}
