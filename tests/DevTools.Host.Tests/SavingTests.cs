#pragma warning disable xUnit1051
using System.Text.Json.Nodes;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;
using static DevTools.Host.Tests.DraftHost;

namespace DevTools.Host.Tests;

/// <summary>Saving drafts without a review. The numbered parts are the attacks of docs/editing.md, "What the review must try".</summary>
public class SavingTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static DraftHost Remote(string kind = "staging") => new() { Kind = kind, Url = "https://cms.example.com/" };
    private static DraftSave Set(EntryDetail read, string key, string json) => new(read, [new(key, json)]);
    private static Task<EntryDetail> Read(Workspace w, Guid id, Guid? changeset) => w.GetAsync(id, "en", None, changeset);
    private static HttpResponseMessage Problem(int status, string reason) =>
        Reply.Json($$"""{"type":"urn:aronia:problem:x","title":"No","status":{{status}},"code":"x","reason":"{{reason}}","detail":"No."}""", status);

    private static async Task<SaveOutcome.Saved> Saves(Task<SaveOutcome> save) => await save is var outcome && outcome is SaveOutcome.Saved saved ? saved
        : throw new Xunit.Sdk.XunitException(outcome is SaveOutcome.Refused r ? $"Refused: {r.Problem.Message}" : outcome.ToString());

    // ---- What a save is

    [Fact(Timeout = 20000)]
    public async Task ASaveNamesTheLanguageTheChangesetAndTheRevisionThatWasRead()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        Assert.Empty(host.Writes);
        var read = await Read(w, Live, Spring);
        var saved = await Saves(w.SaveAsync(target, new(read, [new("heading", "\"New\""), new("words", "1.50")]), None));

        var call = Assert.Single(host.Writes);
        Assert.Equal(("PATCH", $"entries/{Live}"), (call.Method, call.Path));
        Assert.Equal($$"""{"locale":"en","set":{"heading":"New","words":1.50},"baseRevision":3,"changeset":"{{Spring}}"}""", call.Body.ToJsonString());
        Assert.NotNull(call.Key);
        Assert.Equal("\"New\"", host.Value(Live, Spring, "heading"));
        Assert.Equal("New", saved.Entry!.Fields.First(f => f.Key == "heading").Text);
        Assert.Equal(["The heading is short."], saved.Notes);
        // The next edit goes on from what came back, and the undo is a save like any other.
        await Saves(w.SaveAsync(target, Set(saved.Entry, "summary", "\"Short\""), None));
    }

    [Fact(Timeout = 20000)]
    public async Task AnUndoPutsTheOldValuesBackAndCanItselfBeUndone()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var saved = await Saves(w.SaveAsync(target, Set(await Read(w, Live, Spring), "heading", "\"New\""), None));
        var undone = await Saves(w.SaveAsync(target, saved.Undo!, None));
        Assert.Equal("\"Live\"", host.Value(Live, Spring, "heading"));
        await Saves(w.SaveAsync(target, undone.Undo!, None));
        Assert.Equal("\"New\"", host.Value(Live, Spring, "heading"));
        // The first undo is old by now: somebody saved the field after it.
        host.Edit(Live, Spring, "heading", "Theirs");
        Assert.IsType<SaveOutcome.Conflict>(await w.SaveAsync(target, saved.Undo!, None));
        Assert.Equal("\"Theirs\"", host.Value(Live, Spring, "heading"));
    }

    [Fact(Timeout = 20000)]
    public async Task EditsThatChangeNothingSendNothing()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(null, null, None);
        var read = await Read(w, Live, null);
        Assert.Same(read, (await Saves(w.SaveAsync(target, new(read, [new("heading", " \"Live\" "), new("words", "10.0"), new("summary", "null")]), None))).Entry);
        await Saves(w.SaveAsync(target, new(read, []), None));
        Assert.Empty(host.Writes);
    }

    // ---- This machine: nothing is asked

    [Fact(Timeout = 20000)]
    public async Task TheFirstSaveMakesAChangesetAndTheNextOnesUseIt()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(null, null, None);
        Assert.Null(target.Changeset);
        Assert.Empty(host.Writes);
        // Two at once make one changeset.
        var (live, other) = (await Read(w, Live, null), await Read(w, Other, null));
        await Task.WhenAll(Saves(w.SaveAsync(target, Set(live, "heading", "\"A\""), None)), Saves(w.SaveAsync(target, Set(other, "heading", "\"B\""), None)));
        Assert.Equal(EditTarget.NewTitle, Assert.Single(host.Made).Body["title"]!.GetValue<string>());
        var made = target.Changeset!.Id;
        Assert.Equal(("\"A\"", "\"B\""), (host.Value(Live, made, "heading"), host.Value(Other, made, "heading")));
        // Another window finds the same one.
        using var second = await host.OpenAsync();
        var there = await second.EditAsync(null, null, None);
        await Saves(second.SaveAsync(there, Set(await Read(second, Live, null), "words", "11"), None));
        Assert.Equal(made, there.Changeset!.Id);
        Assert.Single(host.Made);
    }

    [Fact(Timeout = 20000)]
    public async Task SomebodyElsesChangesetOfThatTitleIsLeftAlone()
    {
        var host = new DraftHost();
        host.Changesets[Autumn] = new() { Title = EditTarget.NewTitle, Owner = "u2" };
        host.Changesets[Guid.NewGuid()] = new() { Title = EditTarget.NewTitle, State = "in_review" };
        using var w = await host.OpenAsync();
        await Saves(w.SaveAsync(await w.EditAsync(null, null, None), Set(await Read(w, Live, null), "heading", "\"A\""), None));
        Assert.Single(host.Made);
    }

    [Theory(Timeout = 20000)]
    [InlineData("published")]
    [InlineData("abandoned")]
    [InlineData("in_review")]
    [InlineData("approved")]
    [InlineData("gone")]
    public async Task ALastChangesetThatIsntOpenGivesWayToAnother(string state)
    {
        var host = new DraftHost();
        if (state == "gone") { host.Changesets.Remove(Spring); } else { host.Changesets[Spring].State = state; }
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        Assert.Null(target.Changeset);
        await Saves(w.SaveAsync(target, Set(await Read(w, Live, null), "heading", "\"A\""), None));
        Assert.Equal(EditTarget.NewTitle, target.Changeset!.Title);
        Assert.All(host.Saves, s => Assert.Equal(target.Changeset.Id.ToString(), (string)s.Body["changeset"]!));
    }

    [Fact(Timeout = 20000)]
    public async Task ASharedDraftIsAddedAndReadAgainBeforeItIsSaved()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Drafted, Spring);
        Assert.True(read.FromSharedDraft);
        await Saves(w.SaveAsync(target, Set(read, "heading", "\"A\""), None));
        Assert.Equal([$"changesets/{Spring}/entries", $"entries/{Drafted}"], host.Writes.Select(c => c.Path));
        // Revision 7 is the shared draft's, and 8 is of the entry as it was added.
        Assert.Equal(8, (long)host.Saves[0].Body["baseRevision"]!);
        Assert.Equal("30", host.Value(Drafted, Spring, "words"));
    }

    [Fact(Timeout = 20000)]
    public async Task ASharedDraftThatChangedAfterItWasReadIsAConflict()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Drafted, Spring);
        host.Items[Drafted].Shared!.Fields["heading"] = "Theirs";
        var conflict = Assert.IsType<SaveOutcome.Conflict>(await w.SaveAsync(target, new(read, [new("heading", "\"A\""), new("words", "31")]), None));
        Assert.Equal(["heading"], conflict.Keys);
        Assert.Equal("Theirs", conflict.Now.Fields.First(f => f.Key == "heading").Text);
        Assert.Empty(host.Saves);
        await Saves(w.SaveAsync(target, new(conflict.Now, [new("heading", "\"A\""), new("words", "31")]), None));
    }

    [Fact(Timeout = 20000)]
    public async Task WhatWasReadOutsideTheChangesetIsComparedThere()
    {
        var host = new DraftHost();
        host.Items[Live].Shared = Of("In the shared draft", 10, 9);
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, null);
        Assert.Equal(["heading"], Assert.IsType<SaveOutcome.Conflict>(await w.SaveAsync(target, Set(read, "heading", "\"A\""), None)).Keys);
        Assert.Empty(host.Writes);
        await Saves(w.SaveAsync(target, Set(read, "words", "11"), None));
        Assert.Equal(3, (long)host.Saves[0].Body["baseRevision"]!);
    }

    [Fact(Timeout = 20000)]
    public async Task AReferenceWhoseTitleChangedIsTheSameReference()
    {
        JsonNode Author(string title, Guid? id = null) => new JsonObject { ["id"] = id ?? Other, ["type"] = "author", ["sys"] = new JsonObject { ["title"] = title } };
        var host = new DraftHost();
        host.Items[Live].Published!.Fields["author"] = Author("Ada");
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, null);
        host.Items[Live].Published!.Fields["author"] = Author("Ada L.");
        await Saves(w.SaveAsync(target, Set(read, "author", "null"), None));
        // Another entry is another value.
        host.Items[Live].Own.Clear();
        host.Items[Live].Published!.Fields["author"] = Author("Ada", Drafted);
        Assert.IsType<SaveOutcome.Conflict>(await w.SaveAsync(target, Set(read, "author", "null"), None));
    }

    // ---- 1. Leave: who gave it, for what, and for how long

    private sealed class Forged : EditTarget { public override ChangesetChoice? Changeset => new(Spring, "Spring", "open", "", true, default); }
    private sealed class ForgedReading : EntryReading;
    private sealed class ForgedSave : PendingSave;

    [Fact(Timeout = 20000)]
    public async Task NothingMadeElsewhereIsTaken()
    {
        var (host, other) = (new DraftHost(), new DraftHost());
        using var w = await host.OpenAsync();
        using var o = await other.OpenAsync("other");
        var (target, read) = (await w.EditAsync(Spring, null, None), await Read(w, Live, Spring));
        var (theirs, from) = (await o.EditAsync(Spring, null, None), await Read(o, Live, Spring));
        foreach (var (t, r) in new (EditTarget, EntryDetail)[] { (theirs, read), (new Forged(), read), (target, from), (target, read with { Reading = null }), (target, read with { Reading = new ForgedReading() }) })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => w.SaveAsync(t, Set(r, "heading", "\"A\""), None));
        }
        await Assert.ThrowsAsync<ArgumentException>(() => w.AskAgainAsync(new ForgedSave(), None));
        Assert.Empty(host.Writes);
        Assert.Empty(other.Writes);
        w.Dispose();
        Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Set(read, "heading", "\"A\""), None));
        Assert.Empty(host.Writes);
    }

    [Theory(Timeout = 20000)]
    [InlineData("production", null, false)]
    [InlineData("production", "Main", false)]
    [InlineData("production", "main ", false)]
    [InlineData("production", "main", true)]
    [InlineData("sandbox", "", false)]
    [InlineData("staging", null, true)]
    public async Task ElsewhereTheTableDecidesWhatThePersonGives(string kind, string? typed, bool given)
    {
        var host = Remote(kind);
        using var w = await host.OpenAsync();
        if (given) { Assert.Equal(Spring, (await w.EditAsync(Spring, typed, None)).Changeset!.Id); }
        else { Assert.Contains("main", (await Assert.ThrowsAsync<DevToolsException>(() => w.EditAsync(Spring, typed, None))).Message, StringComparison.Ordinal); }
        Assert.Empty(host.Writes);
    }

    [Theory(Timeout = 20000)]
    [InlineData("in_review")]
    [InlineData("approved")]
    [InlineData("scheduled")]
    [InlineData("published")]
    [InlineData("none")]
    public async Task ElsewhereThereIsNoLeaveWithoutAnOpenChangeset(string state)
    {
        var host = Remote();
        host.Changesets[Spring].State = state;
        using var w = await host.OpenAsync();
        await Assert.ThrowsAsync<DevToolsException>(() => w.EditAsync(state == "none" ? null : Spring, null, None));
        Assert.Empty(host.Writes);
    }

    [Theory(Timeout = 20000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeaveEndsAfterAnHourWithoutASaveAndNotOnThisMachine(bool here)
    {
        var host = here ? new DraftHost() : Remote();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, Spring);
        host.Clock.Advance(Hour - TimeSpan.FromMinutes(1));
        read = (await Saves(w.SaveAsync(target, Set(read, "words", "11"), None))).Entry!;
        // The hour is counted from the save.
        host.Clock.Advance(Hour - TimeSpan.FromMinutes(1));
        read = (await Saves(w.SaveAsync(target, Set(read, "words", "12"), None))).Entry!;
        host.Clock.Advance(Hour);
        var outcome = await w.SaveAsync(target, Set(read, "words", "13"), None);
        Assert.IsType(here ? typeof(SaveOutcome.Saved) : typeof(SaveOutcome.Closed), outcome);
        Assert.Equal(here ? 3 : 2, host.Saves.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task LeaveEndsWithTheSignIn()
    {
        var host = Remote();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, Spring);
        host.Before = _ => Reply.Json("{}", 401);
        Assert.Equal(Failure.NotSignedIn, Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Set(read, "words", "11"), None)).Problem.Failure);
        host.Before = null;
        Assert.IsType<SaveOutcome.Closed>(await w.SaveAsync(target, Set(read, "words", "11"), None));
        Assert.Single(host.Writes);
    }

    [Fact(Timeout = 20000)]
    public async Task ElsewhereNothingIsMadeOrAddedWithoutAReview()
    {
        var host = Remote();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        Assert.Contains("Add the entry", Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Set(await Read(w, Drafted, Spring), "words", "31"), None)).Problem.Message, StringComparison.Ordinal);
        host.End(Spring);
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.IsType<SaveOutcome.Closed>(await w.SaveAsync(target, Set(await Read(w, Live, null), "words", "31"), None));
        Assert.Empty(host.Writes);
    }

    // ---- 2. The door lets one operation through

    [Theory(Timeout = 20000)]
    [InlineData("destructive")]
    [InlineData("publish")]
    [InlineData("external")]
    [InlineData("read")]
    [InlineData("new")]
    public async Task AHostThatPutsSomethingElseBehindTheNameGetsNothing(string effect)
    {
        var host = new DraftHost { UpdateEffect = effect };
        using var w = await host.OpenAsync();
        var read = await Read(w, Live, Spring);
        try { Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(await w.EditAsync(Spring, null, None), Set(read, "words", "11"), None)); }
        catch (DevToolsException) { /* No leave was given. */ }
        Assert.Empty(host.Writes);
    }

    [Theory(Timeout = 20000)]
    [InlineData("changeset")]
    [InlineData("baseRevision")]
    [InlineData("entries.update")]
    public async Task AnOlderHostGetsASentence(string without)
    {
        var host = new DraftHost { Without = without };
        using var w = await host.OpenAsync();
        await Assert.ThrowsAsync<DevToolsException>(() => w.EditAsync(Spring, null, None));
        Assert.Empty(host.Writes);
    }

    [Fact(Timeout = 20000)]
    public async Task OfTheHostsUndoOnlyTheValuesOfTheSavedFieldsAreUsed()
    {
        var host = new DraftHost
        {
            Change = answer =>
            {
                var undo = (JsonObject)answer["undo"]!;
                undo["operation"] = "entries.delete";
                var input = (JsonObject)undo["input"]!;
                (input["entry"], input["changeset"], input["locale"], input["target"]) = (Other.ToString(), Autumn.ToString(), "nb", "shared");
                ((JsonObject)input["set"]!)["heading"] = "Slipped in";
            },
        };
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var saved = await Saves(w.SaveAsync(target, Set(await Read(w, Live, Spring), "words", "11"), None));
        Assert.Equal([new FieldEdit("words", "10")], saved.Undo!.Edits);
        host.Change = null;
        await Saves(w.SaveAsync(target, saved.Undo, None));
        Assert.All(host.Writes, c => Assert.Equal(("PATCH", $"entries/{Live}", Spring.ToString(), "en", null), (c.Method, c.Path, (string)c.Body["changeset"]!, (string)c.Body["locale"]!, c.Body["target"])));
        Assert.Equal("\"Live\"", host.Value(Live, Spring, "heading"));
    }

    [Fact(Timeout = 20000)]
    public async Task ThereIsNoUndoOnTopOfWhatSomebodySavedInBetween()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, Spring);
        host.Reading = path => { if (path.StartsWith($"entries/{Live}?", StringComparison.Ordinal)) { host.Edit(Live, Spring, "heading", "Theirs"); } return Task.CompletedTask; };
        var saved = await Saves(w.SaveAsync(target, Set(read, "heading", "\"Mine\""), None));
        Assert.Null(saved.Undo);
        Assert.Equal("Theirs", saved.Entry!.Fields.First(f => f.Key == "heading").Text);
    }

    // ---- 3. The base revision

    [Fact(Timeout = 20000)]
    public async Task ARefreshDoesNotMoveTheBaseOfAnOpenEditor()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var opened = await Read(w, Live, Spring);
        host.Edit(Live, Spring, "heading", "Theirs");
        await Read(w, Live, Spring);
        var conflict = Assert.IsType<SaveOutcome.Conflict>(await w.SaveAsync(target, Set(opened, "heading", "\"Mine\""), None));
        Assert.Equal(3, (long)Assert.Single(host.Saves).Body["baseRevision"]!);
        Assert.Equal("\"Theirs\"", host.Value(Live, Spring, "heading"));

        // The value shown and the new base are of one answer, so a change after it is a new conflict.
        host.Edit(Live, Spring, "heading", "Theirs again");
        var again = Assert.IsType<SaveOutcome.Conflict>(await w.SaveAsync(target, Set(conflict.Now, "heading", "\"Mine\""), None));
        Assert.Equal("Theirs again", again.Now.Fields.First(f => f.Key == "heading").Text);
        await Saves(w.SaveAsync(target, Set(again.Now, "heading", "\"Mine\""), None));
    }

    [Fact(Timeout = 20000)]
    public async Task AFieldChangedAndChangedBackIsNoConflict()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var opened = await Read(w, Live, Spring);
        host.Edit(Live, Spring, "heading", "Theirs");
        host.Edit(Live, Spring, "heading", "Live");
        await Saves(w.SaveAsync(target, Set(opened, "heading", "\"Mine\""), None));
        Assert.Equal([3L, 6L], host.Saves.Select(s => (long)s.Body["baseRevision"]!));
    }

    // ---- 4. A switch while something is on its way

    [Fact(Timeout = 20000)]
    public async Task ASwitchOfChangesetStopsASaveThatIsntSentYet()
    {
        var host = Remote();
        using var w = await host.OpenAsync();
        var spring = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, Spring);
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        // The state is being read when the person chooses another changeset.
        var (asked, gate) = (new TaskCompletionSource(), new TaskCompletionSource());
        host.Reading = async path => { if (path == $"changesets/{Spring}") { asked.TrySetResult(); await gate.Task; } };
        var save = w.SaveAsync(spring, Set(read, "words", "11"), None);
        await asked.Task;
        await w.EditAsync(Autumn, null, None);
        gate.SetResult();
        Assert.IsType<SaveOutcome.Closed>(await save);
        Assert.Empty(host.Writes);
    }

    [Fact(Timeout = 20000)]
    public async Task ASaveThatWasSentStaysInItsOwnChangesetAndLanguage()
    {
        var host = Remote();
        using var w = await host.OpenAsync();
        var spring = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, Spring);
        EditTarget? autumn = null;
        // The switch comes while the host works on it.
        host.Before = _ => { Task.Run(async () => autumn = await w.EditAsync(Spring, null, None)); return null; };
        var saved = await Saves(w.SaveAsync(spring, Set(read, "words", "11"), None));
        await Sample.WaitUntilAsync(() => autumn is not null);
        Assert.Equal(("en", Live), (saved.Entry!.Locale, saved.Entry.Id));
        Assert.Equal("11", host.Value(Live, Spring, "words"));
        Assert.Equal("10", host.Value(Live, Autumn, "words"));
    }

    [Fact(Timeout = 20000)]
    public async Task ALanguageThatTheEntryLacksIsNotMade()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await w.GetAsync(Live, "nb", None, Spring);
        Assert.Contains("nb", Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Set(read, "heading", "\"Hei\""), None)).Problem.Message, StringComparison.Ordinal);
        Assert.Empty(host.Writes);
        // A field that all languages share is there.
        await Saves(w.SaveAsync(target, Set(read, "words", "11"), None));
    }

    // ---- 5. The changeset ends between typing and saving

    [Theory(Timeout = 20000)]
    [InlineData("published", 31)]
    [InlineData("published", 0)]
    [InlineData("abandoned", 31)]
    [InlineData("abandoned", 0)]
    [InlineData("in_review", 31)]
    [InlineData("approved", 31)]
    public async Task ElsewhereASaveEndsWithTheChangeset(string state, int seconds)
    {
        var host = Remote();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, Spring);
        host.End(Spring, state);
        host.Clock.Advance(TimeSpan.FromSeconds(seconds));
        Assert.Contains("Spring is ", Assert.IsType<SaveOutcome.Closed>(await w.SaveAsync(target, Set(read, "words", "11"), None)).Message, StringComparison.Ordinal);
        Assert.Equal("10", host.Value(Live, Spring, "words"));
        // Once it is older than 30 seconds the state is read first.
        Assert.Equal(seconds == 0 ? 1 : 0, host.Saves.Count);
    }

    [Theory(Timeout = 20000)]
    [InlineData(0)]
    [InlineData(31)]
    public async Task HereTheNextSaveAfterAPublishGoesToANewOne(int seconds)
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(null, null, None);
        var saved = await Saves(w.SaveAsync(target, Set(await Read(w, Live, null), "heading", "\"One\""), None));
        var first = target.Changeset!.Id;
        host.End(first);
        host.Clock.Advance(TimeSpan.FromSeconds(seconds));
        await Saves(w.SaveAsync(target, Set(saved.Entry!, "heading", "\"Two\""), None));
        Assert.NotEqual(first, target.Changeset!.Id);
        Assert.Equal(2, host.Made.Count);
        Assert.Equal("\"Two\"", host.Value(Live, target.Changeset.Id, "heading"));
        Assert.Equal("\"One\"", host.Value(Live, first, "heading"));
    }

    [Fact(Timeout = 20000)]
    public async Task HereWhatAClosedChangesetHadIsAConflictInTheNext()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var saved = await Saves(w.SaveAsync(target, Set(await Read(w, Live, Spring), "heading", "\"One\""), None));
        host.End(Spring, "abandoned");
        var conflict = Assert.IsType<SaveOutcome.Conflict>(await w.SaveAsync(target, Set(saved.Entry!, "heading", "\"Two\""), None));
        Assert.Equal("Live", conflict.Now.Fields.First(f => f.Key == "heading").Text);
        await Saves(w.SaveAsync(target, Set(conflict.Now, "heading", "\"Two\""), None));
    }

    /// <summary>A host that closes every changeset at once must not get one after the other.</summary>
    [Fact(Timeout = 20000)]
    public async Task ItGivesUp()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        host.Before = call => { if (call.Method == "PATCH") { host.End(Guid.Parse((string)call.Body["changeset"]!), "abandoned"); } return null; };
        Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(await w.EditAsync(null, null, None), Set(await Read(w, Live, null), "heading", "\"A\""), None));
        Assert.InRange(host.Writes.Count, 2, 7);
    }

    // ---- 6. Lost answers

    /// <summary>A broken connection is tried once more by itself, so two answers must be lost.</summary>
    private static void Losing(DraftHost host, string method, bool arrives, int times = 2)
    {
        var left = times;
        if (arrives) { host.Lose = c => c.Method == method && left-- > 0; }
        else { host.Before = c => c.Method == method && left-- > 0 ? throw new HttpRequestException("reset") : null; }
    }

    [Theory(Timeout = 20000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewTextWaitsForTheLostAnswerAndNothingIsSavedTwice(bool arrives)
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, Spring);
        Losing(host, "PATCH", arrives);
        var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(read, "heading", "\"One\""), None));
        var sent = host.Saves.Count;
        // The same entry waits, and others don't.
        Assert.Same(lost.Save, Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(read, "heading", "\"Two\""), None)).Save);
        Assert.Equal(sent, host.Saves.Count);
        await Saves(w.SaveAsync(target, Set(await Read(w, Other, Spring), "words", "21"), None));

        var settled = await Saves(w.AskAgainAsync(lost.Save, None));
        Assert.Single(host.Saves.Where(s => s.Path.EndsWith(Live.ToString(), StringComparison.Ordinal)).Select(s => s.Key).Distinct());
        // Entering the changeset took revision 4, and the only save 5.
        Assert.Equal(5, host.Items[Live].Last);
        await Saves(w.SaveAsync(target, Set(settled.Entry!, "heading", "\"Two\""), None));
        Assert.Equal("\"Two\"", host.Value(Live, Spring, "heading"));
        // It has its answer, so asking is over.
        Assert.IsType<SaveOutcome.Refused>(await w.AskAgainAsync(lost.Save, None));
        Assert.Equal(6, host.Items[Live].Last);
    }

    private static HttpRequestException NoConnection() =>
        new(HttpRequestError.ConnectionError, "Connection refused", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));

    /// <summary>A host that restarts takes no connections. Nothing was sent then, so there is nothing to ask about, and the next save just works.</summary>
    [Theory(Timeout = 20000)]
    [InlineData("PATCH")]
    [InlineData("POST")]
    public async Task ASaveWhileTheHostRestartsWasNotSentAndCanBeRepeated(string method)
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(null, null, None);
        var read = await Read(w, Live, null);
        var down = true;
        host.Before = c => c.Method == method && down ? throw NoConnection() : null;
        var refused = Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Set(read, "heading", "\"One\""), None));
        Assert.Equal(Failure.Unreachable, refused.Problem.Failure);
        Assert.StartsWith("Can't reach", refused.Problem.Message, StringComparison.Ordinal);
        down = false;
        await Saves(w.SaveAsync(target, Set(read, "heading", "\"Two\""), None));
        Assert.Equal("\"Two\"", host.Value(Live, target.Changeset!.Id, "heading"));
        Assert.Single(host.Changesets.Values, c => c.Title == EditTarget.NewTitle);
    }

    /// <summary>The first sending may have arrived before the host went down, so a refused second one settles nothing.</summary>
    [Fact(Timeout = 20000)]
    public async Task ARefusedConnectionAfterABrokenOneIsStillUnknown()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, Spring);
        var sent = 0;
        host.Before = c => c.Method != "PATCH" ? null : ++sent switch { 1 => throw new HttpRequestException("reset"), < 5 => throw NoConnection(), _ => null };
        var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(read, "heading", "\"One\""), None));
        Assert.IsType<SaveOutcome.Unknown>(await w.AskAgainAsync(lost.Save, None));
        await Saves(w.AskAgainAsync(lost.Save, None));
        Assert.Single(host.Saves.Select(s => s.Key).Distinct());
    }

    /// <summary>What .NET really throws when nothing listens at the address.</summary>
    [Fact(Timeout = 20000)]
    public async Task ARealRefusedConnectionIsKnownAsOne()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var http = new HttpClient();
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(new Uri($"http://127.0.0.1:{port}/"), None));
        Assert.True(Writer.NeverSent(new HostAnswer { Lost = Lost.Broken, Failure = failure }));
        Assert.False(Writer.NeverSent(new HostAnswer { Lost = Lost.Broken, Failure = new HttpRequestException("reset") }));
        Assert.False(Writer.NeverSent(new HostAnswer { Lost = Lost.TimedOut, Failure = failure }));
    }

    [Theory(Timeout = 20000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALostAnswerNeverMakesTwoChangesets(bool arrives)
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(null, null, None);
        var (live, other) = (await Read(w, Live, null), await Read(w, Other, null));
        Losing(host, "POST", arrives);
        var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(live, "heading", "\"A\""), None));
        // A save of another entry asks for the same changeset, and the first then goes on in it.
        await Saves(w.SaveAsync(target, Set(other, "heading", "\"B\""), None));
        await Saves(w.AskAgainAsync(lost.Save, None));
        Assert.Single(host.Made.Select(m => m.Key).Distinct());
        Assert.Single(host.Changesets.Values, c => c.Title == EditTarget.NewTitle);
        Assert.Equal(("\"A\"", "\"B\""), (host.Value(Live, target.Changeset!.Id, "heading"), host.Value(Other, target.Changeset.Id, "heading")));
    }

    [Fact(Timeout = 20000)]
    public async Task ALostAnswerToAddingTheEntryGoesOnWithTheSave()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        Losing(host, "POST", true);
        var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(await Read(w, Drafted, Spring), "heading", "\"A\""), None));
        Assert.Contains("isn't saved yet", lost.Message, StringComparison.Ordinal);
        await Saves(w.AskAgainAsync(lost.Save, None));
        Assert.Single(host.Named("/entries").Select(c => c.Key).Distinct());
        Assert.Single(host.Saves);
    }

    [Theory(Timeout = 20000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterLeaveHasEndedALostSaveIsOnlyAskedAbout(bool arrived)
    {
        var host = Remote();
        using var w = await host.OpenAsync();
        var spring = await w.EditAsync(Spring, null, None);
        Losing(host, "PATCH", arrived);
        var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(spring, Set(await Read(w, Live, Spring), "heading", "\"One\""), None));
        await w.EditAsync(Autumn, null, None);
        var asked = await w.AskAgainAsync(lost.Save, None);
        if (arrived) { Assert.IsType<SaveOutcome.Saved>(asked); }
        else
        {
            // It may still be on its way, until it is too old for that.
            Assert.IsType<SaveOutcome.Unknown>(asked);
            host.Clock.Advance(TimeSpan.FromMinutes(10));
            Assert.Contains("wasn't saved", Assert.IsType<SaveOutcome.Refused>(await w.AskAgainAsync(lost.Save, None)).Problem.Message, StringComparison.Ordinal);
        }
        Assert.Equal(arrived ? "\"One\"" : "\"Live\"", host.Value(Live, Spring, "heading"));
        // The entry is free again.
        await Saves(w.SaveAsync(await w.EditAsync(Autumn, null, None), Set(await Read(w, Live, Autumn), "heading", "\"Two\""), None));
    }

    /// <summary>A person who asks what became of a save hasn't saved anything in that hour, and hasn't agreed again.</summary>
    [Fact(Timeout = 20000)]
    public async Task AskingAgainDoesNotBringLeaveBack()
    {
        var host = Remote();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        Losing(host, "PATCH", true);
        var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(await Read(w, Live, Spring), "heading", "\"One\""), None));
        host.Clock.Advance(Hour);
        await Saves(w.AskAgainAsync(lost.Save, None));
        Assert.IsType<SaveOutcome.Closed>(await w.SaveAsync(target, Set(await Read(w, Other, Spring), "words", "21"), None));
        Assert.Equal("20", host.Value(Other, Spring, "words"));
    }

    [Fact(Timeout = 20000)]
    public async Task LeaveEndsWithTheSignInAlsoAfterALostAnswer()
    {
        var host = Remote();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var calls = 0;
        host.Before = _ => ++calls == 1 ? throw new HttpRequestException("reset") : Reply.Json("{}", 401);
        Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(await Read(w, Live, Spring), "heading", "\"One\""), None));
        host.Before = null;
        Assert.IsType<SaveOutcome.Closed>(await w.SaveAsync(target, Set(await Read(w, Other, Spring), "words", "21"), None));
        Assert.Equal("20", host.Value(Other, Spring, "words"));
    }

    /// <summary>Two saves waited for one changeset, and the second asks after another was asked for. That one must still be known.</summary>
    [Fact(Timeout = 20000)]
    public async Task AskingForAnOldChangesetDoesNotForgetTheOneThatIsAwaited()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(null, null, None);
        var (live, other, drafted) = (await Read(w, Live, null), await Read(w, Other, null), await Read(w, Drafted, null));
        Losing(host, "POST", true);
        var first = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(live, "heading", "\"A\""), None));
        await Saves(w.SaveAsync(target, Set(other, "heading", "\"B\""), None));
        host.End(target.Changeset!.Id);
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        // The next one never reached the host.
        Losing(host, "POST", false);
        var second = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(drafted, "heading", "\"C\""), None));
        await Saves(w.AskAgainAsync(first.Save, None));
        await Saves(w.AskAgainAsync(second.Save, None));
        Assert.Single(host.Changesets.Values, c => c is { Title: EditTarget.NewTitle, State: "open" });
    }

    /// <summary>The host never got the call for a changeset, so nothing of the text is unknown, and a save of another entry makes one.</summary>
    [Fact(Timeout = 20000)]
    public async Task AChangesetThatWasNeverMadeDoesNotStopALaterSave()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(null, null, None);
        var (live, other) = (await Read(w, Live, null), await Read(w, Other, null));
        Losing(host, "POST", false);
        var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(live, "heading", "\"A\""), None));
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        await Saves(w.SaveAsync(target, Set(other, "heading", "\"B\""), None));
        await Saves(w.AskAgainAsync(lost.Save, None));
        Assert.Single(host.Changesets.Values, c => c.Title == EditTarget.NewTitle);
    }

    /// <summary>A host may answer with a property given twice. That is no reason to throw, which would lose the outcome.</summary>
    [Fact(Timeout = 20000)]
    public async Task AValueWithAPropertyTwiceIsAConflictAndNoCrash()
    {
        const string twice = """{"id":"01","id":"02"}""";
        Assert.IsType<SaveOutcome.Conflict>(await SaveOver(twice));

        static async Task<SaveOutcome> SaveOver(string value)
        {
            var host = new DraftHost();
            using var w = await host.OpenAsync();
            var target = await w.EditAsync(Spring, null, None);
            var read = await Read(w, Live, null);
            host.Raw = value;
            return await w.SaveAsync(target, Set(read, "author", """{"id":"03"}"""), None);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task AKeyThatTheHostHasForgottenIsNotSentAgain()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        Losing(host, "PATCH", true);
        var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(await Read(w, Live, Spring), "heading", "\"One\""), None));
        host.Clock.Advance(TimeSpan.FromHours(23));
        var sent = host.Saves.Count;
        Assert.IsType<SaveOutcome.Refused>(await w.AskAgainAsync(lost.Save, None));
        Assert.Equal(sent, host.Saves.Count);
        await Saves(w.SaveAsync(target, Set(await Read(w, Live, Spring), "heading", "\"Two\""), None));
    }

    [Fact(Timeout = 20000)]
    public async Task ALostSaveIsFoundAfterTheChangesetWasPublished()
    {
        foreach (var arrives in new[] { true, false })
        {
            var host = new DraftHost();
            using var w = await host.OpenAsync();
            var target = await w.EditAsync(Spring, null, None);
            Losing(host, "PATCH", arrives);
            var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(await Read(w, Live, Spring), "heading", "\"One\""), None));
            host.Edit(Live, Spring, "words", 11);
            host.End(Spring);
            await Saves(w.AskAgainAsync(lost.Save, None));
            // Saved before, it is published. Otherwise it goes to a new changeset, once.
            Assert.Equal(arrives ? 0 : 1, host.Made.Count);
            Assert.Equal("\"One\"", arrives ? Text(host.Items[Live].Published!.Fields["heading"]) : host.Value(Live, target.Changeset!.Id, "heading"));
        }
    }

    [Fact(Timeout = 20000)]
    public async Task CancellingBeforeAnythingIsSentThrowsAndAfterwardsItIsUnknown()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(null, null, None);
        var read = await Read(w, Live, null);
        using var cancel = new CancellationTokenSource();
        host.Reading = path => { if (path.StartsWith("changesets", StringComparison.Ordinal)) { cancel.Cancel(); } return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w.SaveAsync(target, Set(read, "heading", "\"A\""), cancel.Token));
        Assert.Empty(host.Writes);
        host.Reading = null;
        using var later = new CancellationTokenSource();
        host.Before = c => { if (c.Method == "PATCH") { later.Cancel(); } return null; };
        var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(read, "heading", "\"A\""), later.Token));
        await Saves(w.AskAgainAsync(lost.Save, None));
        Assert.Single(host.Made);
        Assert.Single(host.Saves.Select(s => s.Key).Distinct());
    }

    [Fact(Timeout = 20000)]
    public async Task ASaveThatWorkedAndCantBeReadIsStillSaved()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, Spring);
        host.Reading = _ => throw new HttpRequestException("reset");
        var saved = await Saves(w.SaveAsync(target, Set(read, "heading", "\"A\""), None));
        Assert.Equal((null, null), (saved.Entry, saved.Undo));
    }

    // ---- 7. Two windows

    [Fact(Timeout = 20000)]
    public async Task TwoWindowsMeetOnTheSameFieldAndNotOnDifferentOnes()
    {
        var host = new DraftHost();
        using var a = await host.OpenAsync();
        using var b = await host.OpenAsync();
        var (ta, tb) = (await a.EditAsync(Spring, null, None), await b.EditAsync(Spring, null, None));
        var (ra, rb) = (await Read(a, Live, Spring), await Read(b, Live, Spring));
        await Saves(a.SaveAsync(ta, Set(ra, "heading", "\"A\""), None));
        await Saves(b.SaveAsync(tb, Set(rb, "words", "11"), None));
        // One of the two fields was changed, so neither is saved.
        var conflict = Assert.IsType<SaveOutcome.Conflict>(await b.SaveAsync(tb, new(rb, [new("heading", "\"B\""), new("summary", "\"S\"")]), None));
        Assert.Equal(["heading"], conflict.Keys);
        Assert.Equal("null", host.Value(Live, Spring, "summary"));
        Assert.Equal(("\"A\"", "11"), (host.Value(Live, Spring, "heading"), host.Value(Live, Spring, "words")));
        // The same text from both is no conflict.
        await Saves(b.SaveAsync(tb, Set(rb, "heading", "\"A\""), None));
    }

    // ---- 8. Keys and values

    [Theory(Timeout = 20000)]
    [InlineData("a.b")]
    [InlineData("heading.x")]
    [InlineData("heading[0]")]
    [InlineData("sections[k:7Hq2].headline")]
    [InlineData("Heading")]
    [InlineData("heading ")]
    [InlineData("status")]
    [InlineData("")]
    [InlineData("a/b~c")]
    [InlineData("héading")]
    public async Task AKeyIsAFieldAndNeverAPath(string key)
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Set(await Read(w, Live, Spring), key, "\"A\""), None));
        Assert.Empty(host.Writes);
    }

    [Theory(Timeout = 20000)]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("""[{"b":{"a":1,"a":2}}]""")]
    [InlineData("\"\\ud800\"")]
    [InlineData("""{"\udc00x":1}""")]
    [InlineData("""["ok",{"x":"\udfff"}]""")]
    [InlineData("1},\"target\":\"shared\",\"x\":{\"y\":1")]
    [InlineData("1,\"summary\":2")]
    [InlineData("01")]
    [InlineData("NaN")]
    [InlineData("")]
    [InlineData("1 // one")]
    public async Task AValueThatTheHostWouldReadOtherwiseIsNotSent(string json)
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var refused = Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Set(await Read(w, Live, Spring), "heading", json), None));
        Assert.Equal("/set/heading", Assert.Single(refused.Problem.Errors).Pointer);
        Assert.Empty(host.Writes);
    }

    /// <summary>An attribute can't hold half a pair, so this one is made here.</summary>
    [Fact(Timeout = 20000)]
    public async Task HalfASurrogatePairIsNotSentAsAnotherCharacter()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Set(await Read(w, Live, Spring), "heading", $"\"{(char)0xd800}\""), None));
        Assert.Empty(host.Writes);
    }

    [Theory(Timeout = 20000)]
    [InlineData("12345678901234567890123456789.10")]
    [InlineData("1e400")]
    [InlineData("-0.0")]
    [InlineData("\"\\ud83d\\ude00 \\u0000\"")]
    public async Task AValueIsSentAsItWasWritten(string json)
    {
        string? body = null;
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        host.Before = c => { body = c.Body.ToJsonString(); return Problem(422, "fieldInvalid"); };
        Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Set(await Read(w, Live, Spring), "words", json), None));
        Assert.Equal(JsonNode.Parse(json)!.ToJsonString(), JsonNode.Parse(body!)!["set"]!["words"]!.ToJsonString());
        Assert.Single(host.Writes);
    }

    [Fact(Timeout = 20000)]
    public async Task TheSameFieldTwiceAndOverSixteenMegabytesAreRefused()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        var read = await Read(w, Live, Spring);
        Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, new(read, [new("heading", "\"A\""), new("heading", "\"B\"")]), None));
        // Two bytes for each letter.
        Assert.Contains("16 MB", Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Set(read, "heading", $"\"{new string('å', 8 * 1024 * 1024)}\""), None)).Problem.Message, StringComparison.Ordinal);
        Assert.Empty(host.Writes);
        await Saves(w.SaveAsync(target, Set(read, "heading", $"\"{new string('å', 8 * 1024 * 1024 - 4096)}\""), None));
    }

    [Fact(Timeout = 20000)]
    public async Task TheKeyIsNotShown()
    {
        var host = new DraftHost();
        using var w = await host.OpenAsync();
        var target = await w.EditAsync(Spring, null, None);
        Losing(host, "PATCH", true);
        var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Set(await Read(w, Live, Spring), "heading", "\"One\""), None));
        Assert.DoesNotContain(host.Saves[0].Key!, $"{lost}{lost.Save}{target}", StringComparison.Ordinal);
    }
}
