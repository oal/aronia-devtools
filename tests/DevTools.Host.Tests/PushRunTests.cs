#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>What is said and done when a push, or another operation in steps, is broken off, closed, taken over by someone else or run twice.</summary>
public class PushRunTests
{
    private static string Fact(Outcome outcome, string label) => Assert.IsType<Outcome.Done>(outcome).Answer.Facts.Single(f => f.Label == label).Value.Text!;
    private static string State(Outcome outcome) => Assert.IsType<Outcome.Done>(outcome).Answer.State!.Text!;

    [Fact(Timeout = 20000)]
    public async Task AMissingNameNeverSaysThatNothingWasSentAfterSomethingWas()
    {
        using var rig = new PushRig("production", to: "https://www.example.com/");
        rig.From.Add("One");
        rig.To.Lose = number => number <= 2;
        var review = await rig.CheckAsync();
        Assert.Contains("Nothing was sent", Assert.IsType<Outcome.Refused>(await rig.RunAsync(review, "wrong")).Problem.Message, StringComparison.Ordinal);
        Assert.IsType<Outcome.Unknown>(await rig.RunAsync(review, "main"));
        var refused = Assert.IsType<Outcome.Refused>(await rig.RunAsync(review, "wrong")).Problem.Message;
        Assert.DoesNotContain("Nothing was sent", refused, StringComparison.Ordinal);
        Assert.Contains("Type the environment's name, main", refused, StringComparison.Ordinal);
    }

    [Theory(Timeout = 20000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureAfterOnlyFilesDoesNotSpeakOfAChangeset(bool taken)
    {
        using var rig = new PushRig();
        rig.From.Add("One", "file one");
        rig.To.First = (sent, number) =>
        {
            if (sent.DryRun || sent.Path != "sync/push" || number != 3) { return null; }
            return taken ? Reply.Json(UploadHost.Problem("conflict", "revisionMismatch", 409, "The page doesn't go on from here."), 409)
                : Reply.Json(UploadHost.Problem("refused", "missingPermission", 403, "You may not."), 403);
        };
        var outcome = await rig.PushAsync();
        Assert.Single(rig.To.Uploads);
        Assert.Empty(rig.To.Written);
        var said = outcome is Outcome.Stale stale ? stale.Message : Assert.IsType<Outcome.Refused>(outcome).Problem is var p ? $"{p.Message} {p.Hint}" : "";
        Assert.DoesNotContain("in a changeset in main", said, StringComparison.Ordinal);
        Assert.Contains("file", said, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task TheRestThatWasNotTakenIsToldWhenSomeoneSendsTheChangesetToReview()
    {
        using var rig = new PushRig();
        foreach (var i in Enumerable.Range(0, 6)) { rig.From.Add($"Entry {i}"); }
        rig.Told.Then = said => { if (said.StartsWith("1 page sent", StringComparison.Ordinal)) { rig.To.Pending = "in_review"; } };
        var done = await rig.PushAsync();
        Assert.Equal("2", Fact(done, "Entries written"));
        Assert.Contains("rest", State(done), StringComparison.Ordinal);
        Assert.Contains("wasn't sent", State(done), StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task WhatSomeoneElsePublishedMeanwhileIsNotCalledNothing()
    {
        using var rig = new PushRig();
        rig.From.Add("One");
        rig.From.Add("Two");
        rig.To.Same.Add(rig.From.Add("Three"));
        // Someone publishes the changeset between the two pages, and the last page has nothing new.
        rig.Told.Then = said => { if (said.StartsWith("1 page sent", StringComparison.Ordinal)) { rig.To.Published.AddRange(rig.To.Written); rig.To.Written.Clear(); rig.To.Pending = null; } };
        var done = await rig.PushAsync();
        Assert.Equal("2", Fact(done, "Entries written"));
        Assert.Contains("someone else", State(done), StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 20000)]
    public async Task AnEntryOnTwoPagesCountsOnce()
    {
        using var rig = new PushRig();
        // Aronia names an entry once in a page, and again in a later one when it changed twice.
        var one = Guid.NewGuid();
        rig.From.Add("One", id: one);
        rig.From.Add("Two");
        rig.From.Add("One", id: one);
        var review = await rig.CheckAsync();
        Assert.Equal(2, review.Push!.Read);
        Assert.Equal(2, review.Preview.Sections.OfType<RecordsSection>().Single(s => s.Key == PushReview.Entries).Records.Count);
        Assert.Equal("2", Fact(await rig.RunAsync(review), "Entries written"));
    }

    [Fact(Timeout = 20000)]
    public async Task AnEntryLeftOutOnTwoPagesIsNotAlsoListedAsSent()
    {
        using var rig = new PushRig();
        var one = Guid.NewGuid();
        rig.From.Add("One", id: one);
        rig.From.Add("Two");
        rig.From.Add("One", id: one);
        rig.To.Changed.Add(one.ToString());
        var review = await rig.CheckAsync();
        Assert.Single(review.Preview.Sections.OfType<RecordsSection>().Single(s => s.Key == PushReview.Entries).Records);
        var done = await rig.RunAsync(review);
        Assert.Equal(("1", "1"), (Fact(done, "Entries written"), Fact(done, "Left out")));
    }

    [Fact(Timeout = 20000)]
    public async Task WhatIsSetAsideAtTheEndIsNotCountedAsWritten()
    {
        using var rig = new PushRig();
        rig.To.Invalid.Add(rig.From.Add("One"));
        rig.From.Add("Two");
        var done = await rig.PushAsync();
        Assert.Equal(("1", "1"), (Fact(done, "Entries written"), Fact(done, "Left out")));
    }

    [Theory(Timeout = 20000)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AWorkspaceThatIsClosedBetweenStepsSendsNoMoreAndTellsWhatWasDone(int after)
    {
        var rig = new PushRig();
        rig.From.Add("One", "file one");
        rig.From.Add("Two");
        rig.From.Add("Three");
        var review = await rig.CheckAsync();
        var steps = 0;
        rig.Told.Then = said => { if (said.Contains(" sent: ", StringComparison.Ordinal) && ++steps == after) { rig.Workspace.Dispose(); } };
        var outcome = await rig.RunAsync(review);
        Assert.Equal(after, rig.To.Real.Count);
        Assert.Contains("step", Assert.IsType<Outcome.Refused>(outcome).Problem.Message, StringComparison.Ordinal);
        rig.Dispose();
    }

    [Fact(Timeout = 20000)]
    public async Task TwoReviewsOfOneSourceNeverTakeEachOthersFiles()
    {
        for (var i = 0; i < 20; i++)
        {
            using var rig = new PushRig();
            rig.From.Add("One", "file one");
            var (one, two) = (await rig.CheckAsync(), await rig.CheckAsync());
            var both = await Task.WhenAll(rig.RunAsync(one), rig.RunAsync(two));
            Assert.Single(rig.To.Published);
            Assert.Contains(both, o => o is Outcome.Done);
            Assert.All(both, o => Assert.True(o is Outcome.Done or Outcome.Stale, o is Outcome.Refused r ? r.Problem.Message : o.ToString()));
        }
    }

    [Fact(Timeout = 20000)]
    public async Task AStopAfterAnyStepSendsNoMoreAndTheNextPushFinishes()
    {
        for (var at = 1; at <= 5; at++)
        {
            using var rig = new PushRig();
            rig.From.Add("One", "file one");
            rig.From.Add("Two");
            rig.From.Add("Three");
            using var stop = new CancellationTokenSource();
            var steps = 0;
            var review = await rig.CheckAsync();
            rig.Told.Then = said => { if (said.Contains(" sent: ", StringComparison.Ordinal) && ++steps == at) { stop.Cancel(); } };
            var stopped = await rig.RunAsync(review, ct: stop.Token);
            Assert.Equal(at, rig.To.Real.Count);
            Assert.Equal(at == 5 ? 3 : 0, rig.To.Published.Count);
            if (at < 5)
            {
                Assert.Contains("Stopped before the end", State(stopped), StringComparison.Ordinal);
                rig.Told.Then = null;
                Assert.IsType<Outcome.Done>(await rig.PushAsync());
            }
            Assert.Equal(3, rig.To.Published.Distinct().Count());
            Assert.Equal(3, rig.To.Published.Count);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task OneSignInIsNeverGivenToASecondHost()
    {
        using var temp = new TempDirectory();
        var (config, work) = (Path.Combine(temp.Path, "config"), Path.Combine(temp.Path, "work"));
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(work);
        var environments = new Environments(TestCli.Make(config, work, new Dictionary<string, string?> { ["ARONIA_TOKEN"] = "env-token" }, handler: () => throw new InvalidOperationException("must not send")));
        var error = await Assert.ThrowsAsync<DevToolsException>(() => environments.SourceAsync(new EnvironmentRef("staging", new Uri("https://staging.example.com/"), null, true), default));
        Assert.Equal(Failure.Refused, error.Failure);
        Assert.Contains("ARONIA_TOKEN", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("env-token", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyAnOldFolderOfAPushIsLeftOver()
    {
        using var temp = new TempDirectory();
        var now = DateTime.UtcNow;
        string Made(string name, double days)
        {
            var folder = Directory.CreateDirectory(Path.Combine(temp.Path, name)).FullName;
            File.WriteAllText(Path.Combine(folder, "file"), "made up");
            Directory.SetLastWriteTimeUtc(folder, now.AddDays(-days));
            return folder;
        }
        var (old, recent, other) = (Made("aronia-devtools-push-old", 2), Made("aronia-devtools-push-new", 0.5), Made("something else", 2));
        SourceFeed.DeleteLeftOvers(temp.Path, now);
        Assert.Equal((false, true, true), (Directory.Exists(old), Directory.Exists(recent), Directory.Exists(other)));
        SourceFeed.DeleteLeftOvers(Path.Combine(temp.Path, "gone"), now);
    }
}
