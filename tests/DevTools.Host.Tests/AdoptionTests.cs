#pragma warning disable xUnit1051
using Aronia.DevTools.Core;
using Aronia.DevTools.Host;
using Xunit;

namespace DevTools.Host.Tests;

/// <summary>What the review of an adoption says, and when there is nothing to adopt.</summary>
public class AdoptionTests
{
    private const string Lost = """{"webhooks":2,"deliveries":31,"jobRuns":1,"recoveryRequests":0,"tokens":12,"connections":4,"sessions":7,"clientSecrets":1,"links":3,"keptToken":"0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e01"}""";
    private const string CredentialsKept = """{"webhooks":2,"deliveries":31,"jobRuns":1,"recoveryRequests":0,"tokens":0,"connections":0,"sessions":0,"clientSecrets":0,"links":0,"keptToken":null}""";
    private const string Untouched = """{"webhooks":0,"deliveries":0,"jobRuns":0,"recoveryRequests":0,"tokens":0,"connections":0,"sessions":0,"clientSecrets":0,"links":0,"keptToken":null}""";

    private static string Answer(string quieted, string name = "staging", string kind = "staging") =>
        $$"""{"id":"0195f3a0-1a2b-7c3d-8e4f-5a6b7c8d9e02","name":"{{name}}","kind":"{{kind}}","restored":false,"outboundOn":true,"adoptedFrom":{"id":"x","name":"production","kind":"production"},"quieted":{{quieted}}}""";

    private static async Task<Review> CheckAsync(string answer, string kind = "staging")
    {
        var handler = new FakeHandler((_, _) => Reply.Json(answer, 200, ("Aronia-Dry-Run", "true")));
        using var session = new HostSession(new Uri("http://localhost:5000/"), "old", false, handler, (_, _) => Task.FromResult<string?>(null), (_, _) => Task.CompletedTask);
        var operation = new HostOperation(new Operation(Adopt.Name, "", Effect.Write, []), "POST", "environment/adopt");
        var writer = new Writer(new EnvironmentRef("staging", session.BaseUrl, null, true), kind, session, (_, _) => Task.FromResult(operation));
        return await writer.CheckAsync(new OperationCall(Adopt.Name, "{}"), default);
    }

    private static string? Of(Review review, string label) => review.Preview.Facts.FirstOrDefault(f => f.Label == label)?.Value.Text;

    [Fact(Timeout = 20000)]
    public async Task TheReviewSaysInWordsWhatIsLostAndThenHowMuch()
    {
        var review = await CheckAsync(Answer(Lost));
        Assert.Null(review.NothingToDo);
        var first = review.Preview.Facts[0];
        Assert.Equal(("What is lost", Tone.Attention), (first.Label, first.Value.Tone));
        Assert.Equal("The tokens, connections, sessions and unused links of everyone else that came with the copy are revoked, and the secrets of its services are cleared. "
            + "Webhooks made through the API are turned off, deliveries that wait are dropped, and jobs that wait fail.", first.Value.Text);
        Assert.Equal(("staging (staging), with a new id", "production (production)"), (Of(review, "Becomes"), Of(review, "Came from")));
        Assert.Equal(("2", "31", "1", "12", "4", "7", "3"), (Of(review, "Webhooks turned off"), Of(review, "Deliveries dropped"), Of(review, "Job runs failed"),
            Of(review, "Tokens revoked"), Of(review, "Connections revoked"), Of(review, "Sessions ended"), Of(review, "Unused links expired")));
        Assert.Equal("Stays, with its connection and session.", Of(review, "Your sign-in here"));
        Assert.Contains("keptToken", review.Preview.Json, StringComparison.Ordinal);
    }

    [Fact(Timeout = 20000)]
    public async Task KeptCredentialsAreNotSaidToBeRevoked()
    {
        var review = await CheckAsync(Answer(CredentialsKept));
        Assert.StartsWith("No token, connection, session or link is revoked, so those that came with the copy still work here. Webhooks", review.Preview.Facts[0].Value.Text, StringComparison.Ordinal);
        Assert.Equal((null, null, "31"), (Of(review, "Tokens revoked"), Of(review, "Your sign-in here"), Of(review, "Deliveries dropped")));
    }

    [Fact(Timeout = 20000)]
    public async Task AProductionHostLosesNothing()
    {
        var review = await CheckAsync(Answer(Untouched, "main", "production"), "production");
        Assert.Null(review.NothingToDo);
        Assert.StartsWith("Nothing. This is a production host", review.Preview.Facts[0].Value.Text, StringComparison.Ordinal);
        Assert.Null(Of(review, "Turned on"));
    }

    [Fact(Timeout = 20000)]
    public async Task ADatabaseOfTheHostsOwnHasNothingToAdopt()
    {
        Assert.Equal("This database is staging's own already. There is nothing to adopt.", (await CheckAsync(Answer("null"))).NothingToDo);
    }

    [Fact(Timeout = 20000)]
    public async Task AnAnswerThatDoesNotSayIsDrawnAsItIsAndCanBeRun()
    {
        var review = await CheckAsync("""{"name":"staging","kind":"staging"}""");
        Assert.Null(review.NothingToDo);
        Assert.Equal("staging", Of(review, "name"));
    }
}
