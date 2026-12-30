#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Xunit;

namespace DevTools.Host.Tests;

public class OperationContractTests
{
    private sealed class ForgedReview : Review;

    /// <summary>A review that wasn't made by the workspace sends nothing, however complete it looks.</summary>
    [Fact(Timeout = 20000)]
    public async Task AReviewMadeByHandSendsNothing()
    {
        var handler = Sample.Host(Sample.Type("article", "entry", Sample.Field("heading", "text")));
        using var workspace = await Sample.OpenWorkspaceAsync(handler);
        var before = handler.Requests.Count;
        var review = new ForgedReview
        {
            Environment = workspace.Environment,
            EnvironmentKind = workspace.EnvironmentKind,
            Operation = new Operation("jobs.run", "", Effect.Write, []),
            Call = new OperationCall("jobs.run", """{"job":"cleanup"}"""),
            Preview = new RecordDetail("", "jobs.run", null, [], [], "{}"),
            Consent = Consent.Enter,
            Until = DateTimeOffset.UtcNow.AddMinutes(10),
        };

        await Assert.ThrowsAnyAsync<Exception>(() => workspace.RunAsync(review, workspace.Environment.Name, CancellationToken.None));

        Assert.Equal(before, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));
    }
}
