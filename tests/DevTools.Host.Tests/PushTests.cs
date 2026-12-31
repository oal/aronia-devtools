#pragma warning disable xUnit1051
using System.Text.Json;
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>A push from its check to its outcome, against two made-up hosts.</summary>
public class PushTests
{
    private static RecordsSection? Rows(RecordDetail detail, string key) => detail.Sections.OfType<RecordsSection>().SingleOrDefault(s => s.Key == key);
    private static string[][] Cells(RecordDetail detail, string key) => [.. Rows(detail, key)?.Records.Select(r => r.Cells.Select(c => c.Text ?? "").ToArray()) ?? []];
    private static string? Fact(RecordDetail detail, string label) => detail.Facts.SingleOrDefault(f => f.Label == label)?.Value.Text;

    [Fact(Timeout = 20000)]
    public async Task TheReviewSaysWhatWouldHappenAndChangesNothing()
    {
        using var rig = new PushRig();
        rig.From.Add("First");
        var changed = rig.From.Add("Second");
        rig.From.Add("Third", state: "deleted");
        rig.From.Add("Fourth", state: "draft");
        rig.From.Add("Fifth", "some bytes");
        rig.To.Changed.Add(changed);
        rig.From.PageSize = 4;
        var review = await rig.CheckAsync();

        Assert.Empty(rig.To.Real);
        Assert.All(rig.From.Sent, s => Assert.Equal("GET", s.Method));
        Assert.Equal([PushReview.LeftOut, PushReview.Entries], review.Preview.Sections.Select(s => s.Key));
        Assert.Equal(["Second", "article", "changed here", "The heading was changed here."], Assert.Single(Cells(review.Preview, PushReview.LeftOut)));
        Assert.Equal([["First", "article", "published", "created"], ["Third", "article", "deleted", "created"], ["Fourth", "article", "not published", "created"], ["Fifth", "article", "published", "not tried"]],
            Cells(review.Preview, PushReview.Entries));
        Assert.Equal(new Destination(null, "Sync from local") { Makes = true }, review.Destination);
        Assert.Equal(Consent.Click, review.Consent);
        Assert.Null(review.NothingToDo);
        Assert.Equal([
            "Only the first 4 entries could be tried. Of the rest, those that were changed here are left out when it is their turn.",
            "The entries after the first page name 1 file, 10 bytes. Those that aren't here are sent too.",
            "An entry that is left out now isn't sent by the next push either, unless it changes again in staging or everything is sent again."], review.NotShown);
        Assert.Equal("When all of it is sent, it is published at once.", review.Push!.Ending);
        var push = review.Push!;
        Assert.Equal((5, true, 1, 0, true, false, true, false), (push.Read, push.ReadAll, push.NotSent, push.MissingFiles, push.Publishes, push.Waits, push.CanTakeTheirs, push.CanSendAll));
        Assert.Equal(("staging", "staging"), (push.From.Name, push.FromKind));
    }

    [Fact(Timeout = 20000)]
    public async Task EveryPageAndFileIsSentAndThenPublished()
    {
        using var rig = new PushRig();
        var ids = new[] { rig.From.Add("One", "file one"), rig.From.Add("Two", "file two"), rig.From.Add("Three"), rig.From.Add("Four", "file four"), rig.From.Add("Five") };
        rig.To.Changed.Add(ids[4]);
        var review = await rig.CheckAsync();
        Assert.Equal(2, review.Push!.MissingFiles);
        Assert.Equal([["a file.txt", "8 bytes"], ["a file.txt", "8 bytes"]], Cells(review.Preview, PushReview.Files).Select(c => c[..2]));
        Assert.StartsWith("No entry was tried, because the files have to be here first", review.NotShown[0], StringComparison.Ordinal);

        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(review));
        Assert.Equal(ids[..4], rig.To.Published);
        Assert.Equal(["sync/push", "uploads", "uploads", "sync/push", "sync/push", "uploads", "sync/push", "sync/push", "sync/push"], rig.To.Real.Select(r => r.Path));
        Assert.Equal(9, rig.To.Real.Select(r => r.Key).Distinct().Count());
        Assert.Equal(rig.To.Pushes[0].Body, rig.To.Pushes[1].Body);
        Assert.Equal(rig.From.Files.Keys.Order(), rig.To.Files.Keys.Order());

        Assert.Null(done.Answer.State);
        Assert.False(done.Repeated);
        Assert.Equal(("staging", PushTo.Change, "4", "1", "3, 25 bytes"),
            (Fact(done.Answer, "From"), Fact(done.Answer, "Changeset"), Fact(done.Answer, "Entries written"), Fact(done.Answer, "Left out"), Fact(done.Answer, "Files sent")));
        Assert.Equal(new RecordTarget("changesets", PushTo.Change), done.Answer.Facts.Single(f => f.Label == "Changeset").Value.Target);
        Assert.Equal("Five", Assert.Single(Cells(done.Answer, PushReview.LeftOut))[0]);
        Assert.Equal("3 pages sent: 4 entries written, 1 left out, 3 files sent", rig.Told.All[^1]);
        Assert.Same(done, await rig.RunAsync(review));
        Assert.Equal(9, rig.To.Real.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task TheSecondPushOnlySendsWhatIsNew()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        await rig.PushAsync();
        var nothing = await rig.CheckAsync();
        Assert.Equal("staging has published nothing since the last push.", nothing.NothingToDo);
        Assert.True(nothing.Push!.CanSendAll);
        Assert.Null(nothing.Destination);
        Assert.IsType<Outcome.Refused>(await rig.RunAsync(nothing));

        var two = rig.From.Add("Two");
        await rig.PushAsync();
        Assert.Equal(two, rig.To.Published[^1]);
        Assert.Equal(2, rig.To.Published.Count);

        var all = await rig.CheckAsync(reset: true);
        Assert.Equal(2, all.Push!.Read);
        await rig.RunAsync(all);
        Assert.Equal(4, rig.To.Published.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task ResetIsOnlySaidWithTheFirstPageAndTheirsWithEvery()
    {
        using var rig = new PushRig();
        foreach (var i in Enumerable.Range(0, 5)) { rig.To.Changed.Add(rig.From.Add($"Entry {i}")); }
        rig.To.Cursor = "1.4";
        await rig.RunAsync(await rig.CheckAsync(theirs: true, reset: true));
        Assert.Equal([true, false, false, false], rig.To.Pushes.Select(p => p.Body.EndsWith(",\"reset\":true}", StringComparison.Ordinal)));
        Assert.Equal([true, true, true, false], rig.To.Pushes.Select(p => p.Body.Contains(",\"theirs\":true", StringComparison.Ordinal)));
        Assert.Equal(5, rig.To.Published.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task WhenAllIsLeftOutThereIsNothingToSend()
    {
        using var rig = new PushRig();
        rig.To.Changed.Add(rig.From.Add("One"));
        var review = await rig.CheckAsync();
        Assert.Equal("Everything that is new in staging is left out, so there is nothing to send.", review.NothingToDo);
        Assert.True(review.Push!.CanTakeTheirs);
        Assert.Single(Cells(review.Preview, PushReview.LeftOut));
        var theirs = await rig.CheckAsync(theirs: true);
        Assert.Null(theirs.NothingToDo);
        Assert.False(theirs.Push!.CanTakeTheirs);
    }

    [Theory(Timeout = 20000)]
    [InlineData("staging", Consent.Click, null)]
    [InlineData("production", Consent.Name, "main")]
    public async Task ElsewhereItWaitsForApproval(string kind, Consent consent, string? typed)
    {
        using var rig = new PushRig(kind, to: "https://www.example.com/", from: "http://localhost:5000/");
        rig.From.Add("One");
        var review = await rig.CheckAsync();
        Assert.Equal(consent, review.Consent);
        Assert.False(review.Push!.Publishes);
        Assert.Equal("When all of it is sent, it waits until someone approves it.", review.Push.Ending);
        if (typed is not null)
        {
            Assert.IsType<Outcome.Refused>(await rig.RunAsync(review));
            Assert.IsType<Outcome.Refused>(await rig.RunAsync(review, "staging"));
            Assert.Empty(rig.To.Real);
        }
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(review, typed));
        Assert.Contains("isn't published before someone approves it", done.Answer.State!.Text, StringComparison.Ordinal);
        Assert.Equal(new PageAction("Approve in admin", new Uri("https://www.example.com/admin/approve/" + PushTo.Change)), Assert.Single(done.Answer.Actions));
        Assert.Empty(rig.To.Published);

        rig.From.Add("Two");
        var waits = await rig.CheckAsync();
        Assert.True(waits.Push!.Waits);
        Assert.False(waits.Push.CanSendAll);
        Assert.StartsWith("An earlier push waits for approval here", waits.NothingToDo, StringComparison.Ordinal);
        Assert.IsType<PageAction>(Assert.Single(waits.Preview.Actions));
        Assert.IsType<Outcome.Refused>(await rig.RunAsync(waits, typed));
        Assert.Equal(2, rig.To.Real.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task APushThatWasStoppedIsGoneOnWith()
    {
        using var rig = new PushRig();
        foreach (var i in Enumerable.Range(0, 5)) { rig.From.Add($"Entry {i}"); }
        using var stop = new CancellationTokenSource();
        rig.Told.Then = said => { if (said.StartsWith("2 pages", StringComparison.Ordinal)) { stop.Cancel(); } };
        var stopped = Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync(), ct: stop.Token));
        Assert.Equal("Stopped before the end, so this push has published nothing. Push again to go on.", stopped.Answer.State!.Text);
        Assert.Equal(PushTo.Change, Fact(stopped.Answer, "Changeset"));
        Assert.Empty(rig.To.Published);

        rig.Told.Then = null;
        var again = await rig.CheckAsync();
        Assert.Equal(new Destination(new Guid(PushTo.Change), "Sync from local"), again.Destination);
        Assert.Equal(1, again.Push!.Read);
        Assert.Equal("When all of it is sent, it is published at once, together with what an earlier push left in the same changeset.", again.Push.Ending);
        await rig.RunAsync(again);
        Assert.Equal(5, rig.To.Published.Count);
    }

    [Fact(Timeout = 20000)]
    public async Task WhatAnEarlierPushLeftIsPublishedWhenNothingIsNew()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        (rig.To.Cursor, rig.To.Pending) = ("1.1", "open");
        rig.To.Written.Add("an entry");
        var review = await rig.CheckAsync();
        Assert.Null(review.NothingToDo);
        Assert.Equal(("This publishes the changeset that an earlier push left here.", true), (review.Push!.Ending, review.Push.Publishes));
        Assert.Equal(["What is in that changeset isn't shown. Look at it first."], review.NotShown);
        await rig.RunAsync(review);
        Assert.Contains("\"finish\":true", Assert.Single(rig.To.Pushes).Body, StringComparison.Ordinal);
        Assert.Single(rig.To.Published);
    }

    [Fact(Timeout = 20000)]
    public async Task WhatCannotBePublishedIsSetAsideAndTheRestGoesOn()
    {
        using var rig = new PushRig();
        rig.To.Invalid.Add(rig.From.Add("One"));
        rig.From.Add("Two");
        var done = Assert.IsType<Outcome.Done>(await rig.PushAsync());
        Assert.Equal(3, rig.To.Pushes.Count);
        Assert.Single(rig.To.Published);
        Assert.Equal("can't be published here", Assert.Single(Cells(done.Answer, PushReview.LeftOut))[2]);
    }

    [Fact(Timeout = 20000)]
    public async Task AnEntryWithSeveralStepsCountsOnce()
    {
        // The host has a step for the entry, for each language and for its publishing.
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.From.Add("Two");
        rig.To.Rewrite = (json, _, _) => System.Text.RegularExpressions.Regex.Replace(json, "\\{\"index\":0,[^}]*\\}", m => $"{m.Value},{m.Value.Replace("created", "updated", StringComparison.Ordinal)},{m.Value.Replace("created", "unchanged", StringComparison.Ordinal)}");
        var review = await rig.CheckAsync();
        Assert.Equal(["created", "created"], Cells(review.Preview, PushReview.Entries).Select(c => c[3]));
        Assert.Equal("2", Fact(Assert.IsType<Outcome.Done>(await rig.RunAsync(review)).Answer, "Entries written"));
    }

    [Fact(Timeout = 20000)]
    public async Task WhatIsTheSameHereIsSaidAndNotSentAlone()
    {
        using var rig = new PushRig();
        var (one, two) = (rig.From.Add("One"), rig.From.Add("Two"));
        rig.To.Same.UnionWith([one, two]);
        rig.To.Cursor = "1.0";
        var same = await rig.CheckAsync(reset: true);
        Assert.Equal("Everything that was read in staging is the same here, so there is nothing to send.", same.NothingToDo);
        Assert.Equal(["unchanged", "unchanged"], Cells(same.Preview, PushReview.Entries).Select(c => c[3]));
        Assert.Equal("The same here", same.Preview.Sections.OfType<RecordsSection>().Single(s => s.Key == PushReview.Entries).Title);
        Assert.False(same.Push!.CanSendAll);

        rig.To.Changed.Add(two);
        var left = await rig.CheckAsync(reset: true);
        Assert.Equal("Everything that is new in staging is left out, so there is nothing to send.", left.NothingToDo);

        // On a later page it is only known when that one is sent.
        rig.To.Changed.Clear();
        rig.To.Same.Add(rig.From.Add("Three"));
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(await rig.CheckAsync(reset: true)));
        Assert.Equal("There was nothing to publish.", done.Answer.State!.Text);
        Assert.Equal((2, "1.3"), (rig.To.Pushes.Count, rig.To.Cursor));
    }

    [Fact(Timeout = 20000)]
    public async Task WhatChangesComesBeforeWhatIsTheSameAndTheOutcomeCountsBoth()
    {
        using var rig = new PushRig();
        rig.To.Same.UnionWith([rig.From.Add("One"), rig.From.Add("Two")]);
        rig.From.Add("Three");
        var review = await rig.CheckAsync();
        Assert.Equal(["Three", "One", "Two"], Cells(review.Preview, PushReview.Entries).Select(c => c[0]));
        Assert.Equal("Entries to send", review.Preview.Sections.OfType<RecordsSection>().Single(s => s.Key == PushReview.Entries).Title);
        var done = Assert.IsType<Outcome.Done>(await rig.RunAsync(review)).Answer;
        Assert.Equal(("1", "2"), (Fact(done, "Entries written"), Fact(done, "Already the same")));
    }

    [Fact(Timeout = 20000)]
    public async Task ALongFeedIsReadInPartAndSentWhole()
    {
        using var rig = new PushRig();
        rig.From.PageSize = 100;
        foreach (var i in Enumerable.Range(0, 5_350)) { rig.From.Add($"Entry {i}"); }
        var review = await rig.CheckAsync();
        Assert.Equal((5_000, false), (review.Push!.Read, review.Push.ReadAll));
        Assert.Contains("Only 5,000 entries of staging were read. The rest is read and sent under this review.", review.NotShown);
        Assert.Equal(5_000, Rows(review.Preview, PushReview.Entries)!.Records.Count);
        await rig.RunAsync(review);
        Assert.Equal(5_350, rig.To.Published.Count);
        Assert.Equal(54, rig.From.Sent.Count(s => s.Path.StartsWith("sync/changes", StringComparison.Ordinal)));
    }

    [Fact(Timeout = 20000)]
    public async Task AFirstPageWithoutEntriesIsSaidInWords()
    {
        using var rig = new PushRig();
        rig.From.EmptyFirst = true;
        rig.From.Add("One");
        var review = await rig.CheckAsync();
        Assert.Null(review.NothingToDo);
        Assert.Contains("No entry was tried, because the first page has none. Those that were changed here are left out when it is their turn.", review.NotShown);
        Assert.Equal("1", Fact(Assert.IsType<Outcome.Done>(await rig.RunAsync(review)).Answer, "Entries written"));
    }

    [Fact(Timeout = 20000)]
    public async Task ItSendsThePageAsTheSourceWroteIt()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        const string odd = "\"heading\" :  \"\\u00e9 \\/ 1\", \"number\": 1.500e+2";
        rig.From.Page = (_, json) => json.Replace("\"heading\":\"One\"", odd, StringComparison.Ordinal);
        await rig.PushAsync();
        Assert.Contains(odd, rig.To.Pushes[0].Body, StringComparison.Ordinal);
        var dry = rig.To.Sent.Single(s => s.DryRun);
        Assert.Equal(dry.Body, rig.To.Pushes[0].Body);
    }

    [Fact]
    public void TheOtherSideIsNeverTheSameAddress()
    {
        EnvironmentRef At(string name, string url, string? project = "a") => new(name, new Uri(url), project, true);
        var open = At("local", "http://localhost:5180/");
        EnvironmentRef[] all = [open, At("again", "http://127.0.0.1:5180"), At("six", "http://[::1]:5180/"), At("other port", "http://localhost:5181/"), At("live", "https://example.com/"), At("alone", "https://example.org/", null)];
        Assert.Equal(["other port", "live"], Push.Others(all, open).Select(e => e.Name));
        Assert.Equal(["local", "again", "six", "other port", "alone"], Push.Others(all, At("x", "https://EXAMPLE.com.:443", null)).Select(e => e.Name));
    }

    private const string All = "\"permissions\":[\"content.write\",\"content.publish\"]", Rule = "{\"type\":\"article\",\"publishApproval\":\"changes to 'article' need a person's approval here\"}";

    [Theory(Timeout = 20000)]
    [InlineData("\"permissions\":[\"content.write\"]", false, "it waits until someone approves it, because you may not publish here.")]
    [InlineData(All + ",\"publishApproval\":\"this environment needs a person's approval for every publish\"", false, "it waits until someone approves it, because what you publish here needs approval.")]
    [InlineData(All + ",\"publishApproval\":null,\"sites\":[{\"site\":\"main\",\"types\":[" + Rule + "]}]", true, "it is published at once. If one of the entries needs approval, all of it waits for that.")]
    [InlineData(All + ",\"publishApproval\":null,\"unsited\":[" + Rule + "]", true, "it is published at once. If one of the entries needs approval, all of it waits for that.")]
    [InlineData("\"other\":1", true, "it is published at once if you may publish here. Otherwise it waits until someone approves it.")]
    public async Task WhoMayNotPublishIsToldThatItWaits(string access, bool publishes, string says)
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.To.Access = access;
        var push = (await rig.CheckAsync()).Push!;
        Assert.Equal((publishes, "When all of it is sent, " + says), (push.Publishes, push.Ending));
    }

    [Fact(Timeout = 20000)]
    public async Task WhatAnEarlierPushLeftWaitsWhenTheHostSaysSo()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        (rig.To.Cursor, rig.To.Pending, rig.To.MayPublish) = ("1.1", "open", false);
        rig.To.Written.Add("an entry");
        // The dry run of the end has tried it, so its answer counts and not the rights.
        var review = await rig.CheckAsync();
        Assert.Equal((false, "This asks for approval of the changeset that an earlier push left here."), (review.Push!.Publishes, review.Push.Ending));
    }

    [Fact(Timeout = 20000)]
    public async Task WhoMaySeeAnEntryIsShownWhenItIsNotEveryone()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        Assert.DoesNotContain(Rows((await rig.CheckAsync()).Preview, PushReview.Entries)!.Columns, c => c.Key == "visible to");
        rig.From.Add("Two", visibility: "[[\"members\"],[\"board\",\"st\u202Eaff\"]]");
        rig.From.Add("Three", state: "deleted");
        rig.From.PageSize = 3;
        var entries = Rows((await rig.CheckAsync()).Preview, PushReview.Entries)!;
        var at = entries.Columns.ToList().FindIndex(c => c.Key == "visible to");
        Assert.Equal(["no limit of its own", "members and (board or st aff)", "no limit of its own"], entries.Records.Select(r => r.Cells[at].Text));
    }

    [Theory(Timeout = 20000)]
    [InlineData("\"members\"")]
    [InlineData("[\"members\"]")]
    [InlineData("[[1]]")]
    [InlineData("[[]]")]
    [InlineData("null,\"Visibility\":[[\"members\"]]")]
    public async Task AVisibilityThatCannotBeShownEndsTheCheck(string visibility)
    {
        using var rig = new PushRig();
        rig.From.Add("One", visibility: visibility);
        var e = await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync());
        Assert.True(e.AtSource);
        Assert.DoesNotContain(rig.To.Sent, s => s.Method == "POST");
    }

    [Fact(Timeout = 20000)]
    public async Task ALostSignInAtTheSourceSaysThatSigningInThereHelps()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.From.Add("Two");
        rig.From.Add("Three", "a file");
        var review = await rig.CheckAsync();
        rig.From.Bearer = "another";
        var e = Assert.IsType<Outcome.Refused>(await rig.RunAsync(review)).Problem;
        Assert.Equal((Failure.Refused, true, true), (e.Failure, e.AtSource, e.SignInAtSource));
        e = await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync());
        Assert.True(e.SignInAtSource);
        rig.From.Bearer = "source-token";
        rig.From.First = (_, _) => Reply.Problem(403, "Not for you.");
        e = await Assert.ThrowsAsync<DevToolsException>(() => rig.CheckAsync());
        Assert.Equal((true, false), (e.AtSource, e.SignInAtSource));
    }
}
