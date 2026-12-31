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
