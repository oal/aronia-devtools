using Aronia.DevTools.Core;
using Aronia.DevTools.Demo;
using Xunit;

namespace Aronia.DevTools.Checks;

/// <summary>What the demo gives for a push, which the views are made and checked with. The code between is the program's own.</summary>
public class DemoPushChecks
{
    private static readonly DemoEnvironments Demo = new(new NoPace(), 200) { RestoredAt = null };

    private static async Task<(IWorkspace Workspace, ISource Source)> Open(string from, string to)
    {
        var all = await Demo.ListAsync(null, default);
        return (await Demo.OpenAsync(all.Single(e => e.Name == to), default), await Demo.SourceAsync(all.Single(e => e.Name == from), default));
    }

    private static int Rows(RecordDetail detail, string key) => detail.Sections.OfType<RecordsSection>().SingleOrDefault(s => s.Key == key)?.Records.Count ?? 0;

    [Fact(Timeout = 20000)]
    public async Task ToThisMachineItLeavesOneOutSendsFilesAndPublishes()
    {
        var (local, staging) = await Open("staging", "local");
        using var a = local; using var b = staging;
        var review = await local.CheckPushAsync(staging, new(), default);
        Assert.Equal((9, true, 1, 2, true, true), (review.Push!.Read, review.Push.ReadAll, review.Push.NotSent, review.Push.MissingFiles, review.Push.Publishes, review.Push.CanTakeTheirs));
        Assert.Equal((1, 8, 2), (Rows(review.Preview, PushReview.LeftOut), Rows(review.Preview, PushReview.Entries), Rows(review.Preview, PushReview.Files)));
        Assert.Equal(Consent.Click, review.Consent);
        var said = new List<string>();
        var done = Assert.IsType<Outcome.Done>(await local.RunAsync(review, null, default, new Told(said)));
        Assert.Null(done.Answer.State);
        Assert.Equal(1, Rows(done.Answer, PushReview.LeftOut));
        Assert.Equal("2 pages sent: 8 entries written, 1 left out, 2 files sent", said[^1]);

        var nothing = await local.CheckPushAsync(staging, new(), default);
        Assert.NotNull(nothing.NothingToDo);
        Assert.True(nothing.Push!.CanSendAll);
        var all = await local.CheckPushAsync(staging, new(Theirs: true, Reset: true), default);
        Assert.Equal((9, 0, 0), (all.Push!.Read, all.Push.NotSent, all.Push.MissingFiles));
        Assert.IsType<Outcome.Done>(await local.RunAsync(all, null, default));
    }

    [Fact(Timeout = 20000)]
    public async Task ToStagingItWaitsForApproval()
    {
        var (staging, local) = await Open("local", "staging");
        using var a = staging; using var b = local;
        var review = await staging.CheckPushAsync(local, new(), default);
        Assert.False(review.Push!.Publishes);
        var done = Assert.IsType<Outcome.Done>(await staging.RunAsync(review, null, default));
        Assert.NotNull(done.Answer.State);
        Assert.IsType<PageAction>(Assert.Single(done.Answer.Actions));
        var waits = await staging.CheckPushAsync(local, new(), default);
        Assert.True(waits.Push!.Waits);
        Assert.IsType<PageAction>(Assert.Single(waits.Preview.Actions));
    }

    [Fact(Timeout = 20000)]
    public async Task ToProductionTheNameIsTypedAndTheLastAnswerIsLostOnce()
    {
        var (production, staging) = await Open("staging", "production");
        using var a = production; using var b = staging;
        var review = await production.CheckPushAsync(staging, new(), default);
        Assert.Equal(Consent.Name, review.Consent);
        Assert.IsType<Outcome.Refused>(await production.RunAsync(review, "staging", default));
        review = await production.CheckPushAsync(staging, new(), default);
        Assert.IsType<Outcome.Unknown>(await production.RunAsync(review, "production", default));
        Assert.IsType<Outcome.Done>(await production.RunAsync(review, "production", default));
    }

    [Theory(Timeout = 20000)]
    [InlineData("local", "production", "Aronia:Sync:PushFrom doesn't list it")]
    [InlineData("production", "local", "different schemas")]
    [InlineData("production", "staging", "different schemas")]
    public async Task TheOthersAreRefusedByTheHost(string from, string to, string says)
    {
        var (target, source) = await Open(from, to);
        using var a = target; using var b = source;
        var e = await Assert.ThrowsAsync<DevToolsException>(() => target.CheckPushAsync(source, new(), default));
        Assert.Contains(says, e.Message, StringComparison.Ordinal);
        Assert.NotNull(e.Hint);
    }

    [Fact(Timeout = 20000)]
    public async Task ARestoredOneAnOlderOneAndOnesThatDoNotAnswer()
    {
        var demo = new DemoEnvironments(new NoPace(), 200);
        var all = await demo.ListAsync(null, default);
        EnvironmentRef Named(string name) => all.Single(e => e.Name == name);
        Assert.Equal(Failure.NotSignedIn, (await Assert.ThrowsAsync<DevToolsException>(() => demo.SourceAsync(Named("partner"), default))).Failure);
        Assert.Equal(Failure.Refused, (await Assert.ThrowsAsync<DevToolsException>(() => demo.SourceAsync(Named("guarded"), default))).Failure);
        Assert.Equal(Failure.Unreachable, (await Assert.ThrowsAsync<DevToolsException>(() => demo.SourceAsync(Named("archive"), default))).Failure);
        await demo.SignInAsync(Named("partner"), false, default);
        using var partner = await demo.SourceAsync(Named("partner"), default);
        using var local = await demo.OpenAsync(Named("local"), default);
        Assert.Contains("was restored", (await Assert.ThrowsAsync<DevToolsException>(() => local.CheckPushAsync(partner, new(), default))).Message, StringComparison.Ordinal);
        using var older = await demo.OpenAsync(Named("partner"), default);
        using var staging = await demo.SourceAsync(Named("staging"), default);
        Assert.Contains("takes no pushes", (await Assert.ThrowsAsync<DevToolsException>(() => older.CheckPushAsync(staging, new(), default))).Message, StringComparison.Ordinal);
    }

    private sealed class Told(List<string> said) : IProgress<string> { public void Report(string value) => said.Add(value); }
}
