using System.Globalization;
using System.Text.Json;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// Draws the answer of <c>environment.adopt</c>: in words what is lost, and then the host's counts. The words fit a dry run and the call itself.
/// Public for the demo, which makes answers in the host's own shape.
/// </summary>
public static class Adoption
{
    private const string Credentials = "The tokens, connections, sessions and unused links of everyone else that came with the copy are revoked, and the secrets of its services are cleared. ";
    private const string Kept = "No token, connection, session or link is revoked, so those that came with the copy still work here. ";
    private const string Outbound = "Webhooks made through the API are turned off, deliveries that wait are dropped, and jobs that wait fail.";

    /// <summary>That the database is the host's own, or null when there is something to adopt, or it isn't known.</summary>
    public static string? NothingToDo(JsonElement answer) =>
        IsOwn(answer) ? $"This database is {Name(answer, "name") ?? "this host"}'s own already. There is nothing to adopt." : null;

    /// <summary>Null when the answer isn't one that this version knows, which is then drawn as any other.</summary>
    internal static RecordDetail? Draw(string title, JsonElement answer)
    {
        if (IsOwn(answer))
        {
            return Detail(title, answer, [new Fact("The database", new Value(Named(answer, "name", "kind")))]);
        }
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("quieted", out var quieted) || quieted.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        long Count(string name) => RecordReader.Long(quieted, name) ?? 0;
        var facts = new List<Fact>();
        var from = answer.TryGetProperty("adoptedFrom", out var before) && before.ValueKind == JsonValueKind.Object ? Named(before, "name", "kind") : null;
        // The host turns nothing off on a production host, and says so with zeros.
        var production = JsonValues.String(answer, "kind") == "production";
        var revokes = JsonValues.String(quieted, "keptToken") is not null
            || new[] { "tokens", "connections", "sessions", "clientSecrets", "links" }.Any(n => Count(n) > 0);
        facts.Add(new("What is lost", production
            ? new Value("Nothing. This is a production host, so its webhooks, jobs and sign-ins stay as they are.")
            : new Value((revokes ? Credentials : Kept) + Outbound, Tone: Tone.Attention)));
        facts.Add(new("Becomes", new Value(Named(answer, "name", "kind") + ", with a new id")));
        if (from is not null)
        {
            facts.Add(new("Came from", new Value(from)));
        }
        if (production)
        {
            return Detail(title, answer, facts);
        }
        facts.Add(new("Turned on", new Value("Jobs, webhooks, email, embeddings and pulls")));
        void Add(string label, string name) => facts.Add(new(label, RecordReader.Count(Count(name))));
        Add("Webhooks turned off", "webhooks");
        Add("Deliveries dropped", "deliveries");
        Add("Job runs failed", "jobRuns");
        Add("Recovery requests cleared", "recoveryRequests");
        if (revokes)
        {
            Add("Tokens revoked", "tokens");
            Add("Connections revoked", "connections");
            Add("Sessions ended", "sessions");
            Add("Service secrets cleared", "clientSecrets");
            Add("Unused links expired", "links");
            facts.Add(new("Approvals", new Value("Those given with a revoked token no longer count.")));
            if (JsonValues.String(quieted, "keptToken") is not null)
            {
                facts.Add(new("Your sign-in here", new Value("Stays, with its connection and session.")));
            }
        }
        return Detail(title, answer, facts);
    }

    // The host sends null when nothing was adopted. An answer without the property doesn't say.
    private static bool IsOwn(JsonElement answer) =>
        answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("quieted", out var quieted) && quieted.ValueKind == JsonValueKind.Null;

    private static RecordDetail Detail(string title, JsonElement answer, IReadOnlyList<Fact> facts) => new("", title, null, facts, [], JsonValues.Pretty(answer));

    private static string Named(JsonElement of, string name, string kind) =>
        Name(of, kind) is { } word ? string.Create(CultureInfo.InvariantCulture, $"{Name(of, name) ?? "unnamed"} ({word})") : Name(of, name) ?? "unnamed";

    // A name with a line break could look like a line of the review.
    private static string? Name(JsonElement of, string name) => JsonValues.String(of, name)?.ReplaceLineEndings(" ") is { Length: > 0 } text ? text : null;
}
