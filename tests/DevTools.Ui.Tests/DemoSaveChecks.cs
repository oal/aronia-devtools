using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>The made-up hosts save as the real ones do, so that the drawer can be built and checked on them.</summary>
public class DemoSaveChecks
{
    private static readonly CancellationToken None = TestContext.Current.CancellationToken;
    private static readonly Guid Winter = DemoChangesets.IdOf(0);

    private static async Task<DemoWorkspace> Open(Uri url, string name, bool surprises = false)
    {
        var workspace = (DemoWorkspace)await new DemoEnvironments(new NoPace(), 200).OpenAsync(new(name, url, null, true), None);
        workspace.Saves.Surprises = surprises;
        return workspace;
    }

    private static async Task<Guid> Entry(DemoWorkspace w, Func<ITable, int, bool> fits, Guid? changeset = null)
    {
        var table = await w.OpenAsync("article", "en", None, changeset);
        return table.Id(Enumerable.Range(0, table.Count).First(r => fits(table, r)));
    }

    private static DraftSave Heading(EntryDetail read, string text) => new(read, [new("heading", $"\"{text}\"")]);

    [Fact]
    public async Task On_this_machine_a_save_makes_the_changeset_and_shows_in_the_list()
    {
        using var w = await Open(DemoEnvironments.Local, "local");
        var target = await w.EditAsync(null, null, None);
        var id = await Entry(w, (t, r) => t.Status(r) == "published");
        var read = await w.GetAsync(id, "en", None);
        var saved = Assert.IsType<SaveOutcome.Saved>(await w.SaveAsync(target, Heading(read, "New"), None));
        Assert.Equal(("New", "changed"), (saved.Entry!.Title, saved.Entry.Status));
        Assert.Equal([new FieldChange("heading", read.Title, "New")], saved.Entry.Changes);
        var made = target.Changeset!;
        Assert.Equal(EditTarget.NewTitle, made.Title);
        Assert.Equal(ChangesetPart.Changes, Assert.Single((await w.ChangesetAsync(made.Id, None)).Entries!).Value);
        var table = await w.OpenAsync("article", "en", None, made.Id);
        Assert.Equal("New", table.Title(table.RowOf(id)!.Value));
        Assert.Equal(read.Title, (await w.GetAsync(id, "en", None)).Title);

        Assert.Equal(read.Title, Assert.IsType<SaveOutcome.Saved>(await w.SaveAsync(target, saved.Undo!, None)).Entry!.Title);
        w.Changesets.Since[made.Id] = "published";
        Assert.IsType<SaveOutcome.Saved>(await w.SaveAsync(target, Heading(read, "Newer"), None));
        Assert.NotEqual(made.Id, target.Changeset!.Id);
    }

    [Fact]
    public async Task Conflicts_lost_answers_and_refusals_come_when_they_are_asked_for()
    {
        using var w = await Open(DemoEnvironments.Local, "local");
        var target = await w.EditAsync(Winter, null, None);
        var id = await Entry(w, (t, r) => t.Status(r) == "published");
        var read = await w.GetAsync(id, "en", None, Winter);
        w.Saves.Colleague(Winter, id, "heading", "\"Theirs\"");
        var conflict = Assert.IsType<SaveOutcome.Conflict>(await w.SaveAsync(target, Heading(read, "Mine"), None));
        Assert.Equal(["heading"], conflict.Keys);
        Assert.Equal("Theirs", conflict.Now.Title);
        read = conflict.Now;
        foreach (var arrived in new[] { true, false })
        {
            w.Saves.LoseNext = arrived;
            var lost = Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Heading(read, $"Lost {arrived}"), None));
            Assert.Equal("Lost True", (await w.GetAsync(id, "en", None, Winter)).Title);
            Assert.Same(lost.Save, Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Heading(read, "More"), None)).Save);
            read = Assert.IsType<SaveOutcome.Saved>(await w.AskAgainAsync(lost.Save, None)).Entry!;
            Assert.Equal($"Lost {arrived}", read.Title);
        }
        w.Saves.RefuseNext = new(Failure.Refused, "No.");
        Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Heading(read, "More"), None));
        Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, new(read, [new("nothing", "1")]), None));
        Assert.Same(read, Assert.IsType<SaveOutcome.Saved>(await w.SaveAsync(target, Heading(read, read.Title), None)).Entry);
    }

    [Fact]
    public async Task Elsewhere_a_person_agrees_first_and_a_shared_draft_is_added_first()
    {
        using var w = await Open(DemoEnvironments.Production, "production");
        await Assert.ThrowsAsync<DevToolsException>(() => w.EditAsync(Winter, "Production", None));
        await Assert.ThrowsAsync<DevToolsException>(() => w.EditAsync(null, "production", None));
        var target = await w.EditAsync(Winter, "production", None);
        var draft = await w.GetAsync(await Entry(w, (t, r) => t.FromSharedDraft(r), Winter), "en", None, Winter);
        Assert.Contains("Add the entry", Assert.IsType<SaveOutcome.Refused>(await w.SaveAsync(target, Heading(draft, "New"), None)).Problem.Message, StringComparison.Ordinal);
        var read = await w.GetAsync(await Entry(w, (t, r) => t.Status(r) == "published", Winter), "en", None, Winter);
        w.Changesets.Since[Winter] = "abandoned";
        Assert.Contains("closed", Assert.IsType<SaveOutcome.Closed>(await w.SaveAsync(target, Heading(read, "New"), None)).Message, StringComparison.Ordinal);
        using var partner = await Open(DemoEnvironments.Local, "local");
        await Assert.ThrowsAsync<ArgumentException>(() => partner.SaveAsync(target, Heading(read, "New"), None));
    }

    [Fact]
    public async Task By_hand_some_articles_go_wrong_the_first_time()
    {
        using var w = await Open(DemoEnvironments.Local, "local", surprises: true);
        var target = await w.EditAsync(null, null, None);
        var table = await w.OpenAsync("article", "en", None);
        Assert.IsType<SaveOutcome.Conflict>(await w.SaveAsync(target, Heading(await w.GetAsync(table.Id(4), "en", None), "New"), None));
        Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Heading(await w.GetAsync(table.Id(7), "en", None), "New"), None));
        Assert.IsType<SaveOutcome.Unknown>(await w.SaveAsync(target, Heading(await w.GetAsync(table.Id(17), "en", None), "New"), None));
        Assert.IsType<SaveOutcome.Saved>(await w.SaveAsync(target, Heading(await w.GetAsync(table.Id(8), "en", None), "New"), None));
    }
}
