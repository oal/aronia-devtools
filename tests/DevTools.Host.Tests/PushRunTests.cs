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
}
