using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>The made-up hosts set one field in many entries as the real ones do, so that its window can be built and checked on them.</summary>
public class DemoFieldChecks
{
    private static readonly CancellationToken None = TestContext.Current.CancellationToken;
    private static readonly Guid Winter = DemoChangesets.IdOf(0);

    private static async Task<(DemoWorkspace W, ITable Table, EditTarget Target)> Open(Uri url, Guid? changeset, bool surprises = false)
    {
        var w = (DemoWorkspace)await new DemoEnvironments(new NoPace(), 200).OpenAsync(new("demo", url, null, true), None);
        w.Saves.Surprises = surprises;
        return (w, await w.OpenAsync("article", "en", None, changeset), await w.EditAsync(changeset, "demo", None));
    }

    private static Guid[] Published(ITable table, int count) => [.. Enumerable.Range(0, table.Count).Where(r => table.Status(r) == "published").Take(count).Select(table.Id)];

    private static IReadOnlyList<Change> Changes(Review review, string key = "entries") => review.Preview.Sections.OfType<ChangesSection>().First(s => s.Key == key).Changes;

    [Fact]
    public async Task On_this_machine_the_run_makes_the_changeset_and_the_list_shows_the_value()
    {
        var (w, table, target) = await Open(DemoEnvironments.Local, null);
        using var _ = w;
        var ids = Published(table, 3);
        var review = await w.CheckFieldAsync(target, table, ids, new("words", "7"), None);
        Assert.True(review.Destination!.Makes);
        Assert.Null(target.Changeset);
        Assert.Equal(ids, Changes(review).Select(c => ((EntryTarget)c.Target!).Entry.Id));
        Assert.All(Changes(review), c => Assert.Equal("7", Assert.Single(c.Fields).Draft));
        Assert.IsType<Outcome.Done>(await w.RunAsync(review, null, None));
        Assert.Equal("7", (await w.GetAsync(ids[0], "en", None, target.Changeset!.Id)).Fields.Single(f => f.Key == "words").Text);
        var again = await w.CheckFieldAsync(target, table, ids, new("words", "7"), None);
        Assert.StartsWith("Every chosen entry", again.NothingToDo, StringComparison.Ordinal);
        Assert.IsType<Outcome.Refused>(await w.RunAsync(again, null, None));
    }

    [Fact]
    public async Task A_conflict_and_an_error_and_a_lost_answer_come_when_they_are_asked_for()
    {
        var (w, table, target) = await Open(DemoEnvironments.Production, Winter);
        using var _ = w;
        var ids = Published(table, 3);
        w.Saves.RefuseEntry = ids[1];
        var refused = await w.CheckFieldAsync(target, table, ids, new("words", "7"), None);
        Assert.Equal([ids[1]], refused.TakeOut);
        Assert.NotEmpty(Assert.Single(Changes(refused, "takeOut")).Notes);
        Assert.IsType<Outcome.Refused>(await w.RunAsync(refused, "demo", None));

        w.Saves.RefuseEntry = null;
        var review = await w.CheckFieldAsync(target, table, ids, new("words", "7"), None);
        Assert.Equal(Consent.Name, review.Consent);
        Assert.IsType<Outcome.Refused>(await w.RunAsync(review, "Demo", None));
        w.Saves.Colleague(Winter, ids[2], "words", "8");
        var stale = Assert.IsType<Outcome.Stale>(await w.RunAsync(review, "demo", None));
        Assert.Contains(Changes(review)[2].Title, stale.Message, StringComparison.Ordinal);

        review = await w.CheckFieldAsync(target, table, ids, new("words", "7"), None);
        w.Saves.LoseNext = true;
        Assert.IsType<Outcome.Unknown>(await w.RunAsync(review, "demo", None));
        Assert.True(Assert.IsType<Outcome.Done>(await w.RunAsync(review, "demo", None)).Repeated);
    }

    [Fact]
    public async Task By_hand_some_articles_go_wrong()
    {
        var (w, table, target) = await Open(DemoEnvironments.Local, Winter, surprises: true);
        using var _ = w;
        async Task<Review> Check(params int[] rows) => await w.CheckFieldAsync(target, table, [.. rows.Select(table.Id)], new("words", "7"), None);
        var rows = Enumerable.Range(0, 60).ToArray();
        var review = await Check(rows);
        // First what the changeset can't take, and then the one that the host refuses.
        Assert.NotEmpty(review.TakeOut);
        rows = [.. rows.Where(r => !review.TakeOut.Contains(table.Id(r)))];
        review = await Check(rows);
        Assert.Equal([table.Id(9)], review.TakeOut);
        rows = [.. rows.Where(r => r != 9)];
        Assert.Contains(14, rows);
        Assert.Contains(27, rows);
        review = await Check(rows);
        Assert.Empty(review.TakeOut);
        Assert.Contains(Changes(review), c => c.Notes.Any(n => n.Text!.Contains("has it open", StringComparison.Ordinal)));
        Assert.IsType<Outcome.Stale>(await w.RunAsync(review, null, None));
        review = await Check(rows);
        Assert.IsType<Outcome.Unknown>(await w.RunAsync(review, null, None));
        Assert.IsType<Outcome.Done>(await w.RunAsync(review, null, None));
    }

    [Fact]
    public async Task Too_many_and_none_are_refused()
    {
        var (w, table, target) = await Open(DemoEnvironments.Local, null);
        using var _ = w;
        foreach (var count in new[] { 0, 501 })
        {
            await Assert.ThrowsAsync<DevToolsException>(() => w.CheckFieldAsync(target, table, [.. Enumerable.Range(0, count).Select(i => new Guid(i + 1, 0, 0, new byte[8]))], new("words", "7"), None));
        }
    }
}
