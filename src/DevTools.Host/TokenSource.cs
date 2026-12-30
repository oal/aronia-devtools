using System.Globalization;
using System.Text.Json.Nodes;
using Aronia.Cli;
using Aronia.Cli.Host;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// Finds the token for a host through the copied CLI credential store: <c>ARONIA_TOKEN</c>, else the
/// stored token (the agent's only when ARONIA_AGENT=1), refreshed with its rotating refresh token
/// under the CLI's credentials lock. It never mints or stores an agent token.
/// It stays with the person whose token it got first: idempotency keys and confirm tokens are a person's own, so a call
/// sent again as another person would be done twice, and a review would run as someone who never saw it.
/// </summary>
internal sealed class TokenSource(CliContext context, Uri baseUrl, bool agent, string name)
{
    public const string CliClient = "aronia-cli";
    public const string AgentClient = "aronia-agent";

    private readonly CredentialStore _store = new(context);
    private bool _fromEnvironment;
    private string? _actor;

    public static DevToolsException Map(CliProblemException e) => e.Problem.Code switch
    {
        "unauthenticated" => new DevToolsException(Failure.NotSignedIn, e.Problem.Message, e.Problem.Hint ?? "Sign in with aronia login."),
        "refused" => new DevToolsException(Failure.Refused, e.Problem.Message, e.Problem.Hint),
        "not_found" => new DevToolsException(Failure.NotFound, e.Problem.Message, e.Problem.Hint),
        "unavailable" or "rate_limited" => new DevToolsException(Failure.Unreachable, e.Problem.Message, e.Problem.Hint),
        _ => new DevToolsException(Failure.Unexpected, e.Problem.Message, e.Problem.Hint),
    };

    public async Task<string> AcquireAsync(CancellationToken ct)
    {
        if (context.GetEnvironmentVariable("ARONIA_TOKEN") is { Length: > 0 } fromEnvironment)
        {
            _fromEnvironment = true;
            return fromEnvironment;
        }
        StoredToken? stored;
        try
        {
            stored = _store.Get(baseUrl, agent);
        }
        catch (CliProblemException e)
        {
            throw Map(e);
        }
        if (stored is not null && await FreshAsync(stored, ct).ConfigureAwait(false) is { } fresh)
        {
            _actor = fresh.Actor;
            return fresh.Token;
        }
        throw NotSignedIn();
    }

    private DevToolsException NotSignedIn()
    {
        var origin = baseUrl.GetLeftPart(UriPartial.Authority);
        return agent
            ? new DevToolsException(Failure.NotSignedIn, $"Not signed in as an agent to {name} ({origin}).",
                "Ask the user to sign in with aronia login, or give an agent token to aronia login --agent.")
            : new DevToolsException(Failure.NotSignedIn, $"Not signed in to {name} ({origin}).", "Sign in with aronia login.");
    }

    /// <summary>
    /// A stored token that is still good: as it is, or for a browser sign-in whose access token has expired
    /// (or is about to), refreshed under the credentials lock. Copied from the CLI's Connection.FreshAsync,
    /// so the CLI and this tool never rotate the same refresh token twice.
    /// </summary>
    private async Task<StoredToken?> FreshAsync(StoredToken stored, CancellationToken ct)
    {
        if (stored.RefreshToken is null)
        {
            return stored.ExpiresAt is null || stored.ExpiresAt > DateTimeOffset.UtcNow ? stored : null;
        }
        if (IsFresh(stored))
        {
            return stored;
        }
        using var held = await _store.LockAsync(ct).ConfigureAwait(false);
        var current = held.Get(baseUrl, agent);
        if (current is null)
        {
            return null;
        }
        if (current.RefreshToken != stored.RefreshToken)
        {
            if (current.RefreshToken is null || IsFresh(current))
            {
                return current.ExpiresAt is null || current.ExpiresAt > DateTimeOffset.UtcNow ? current : null;
            }
            stored = current;
        }
        using var oauth = new BrowserSignIn(context, baseUrl);
        try
        {
            var refreshed = await oauth.RefreshAsync(stored, ct).ConfigureAwait(false) with { Actor = stored.Actor };
            held.Save(baseUrl, agent, refreshed);
            return refreshed;
        }
        catch (CliProblemException e) when (e.Problem.Code == "unauthenticated")
        {
            return null;
        }
        catch (CliProblemException e)
        {
            throw Map(e);
        }
    }

    /// <summary>
    /// Refreshes after a 401. Returns null when the token came from ARONIA_TOKEN or can't be refreshed, and when the CLI has signed in as
    /// someone else since, or may have.
    /// </summary>
    public async Task<string?> RefreshAsync(string failedToken, CancellationToken ct)
    {
        if (_fromEnvironment)
        {
            return null;
        }
        try
        {
            using var held = await _store.LockAsync(ct).ConfigureAwait(false);
            var current = held.Get(baseUrl, agent);
            if (current?.RefreshToken is null)
            {
                return null;
            }
            if (current.Token != failedToken && (_actor is null || current.Actor != _actor))
            {
                return null;
            }
            if (current.Token != failedToken && (current.ExpiresAt is null || current.ExpiresAt > DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60)))
            {
                return current.Token;
            }
            using var oauth = new BrowserSignIn(context, baseUrl);
            var refreshed = await oauth.RefreshAsync(current, ct).ConfigureAwait(false) with { Actor = current.Actor };
            held.Save(baseUrl, agent, refreshed);
            return refreshed.Token;
        }
        catch (CliProblemException e) when (e.Problem.Code == "unauthenticated")
        {
            return null;
        }
        catch (CliProblemException e)
        {
            throw Map(e);
        }
    }

    /// <summary>Whether a stored browser sign-in's access token is good for at least another minute.</summary>
    public static bool IsFresh(StoredToken stored) =>
        stored.ExpiresAt is { } expires && expires > DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);

    /// <summary><c>POST /auth/local</c>: the local developer identity on a development host over loopback.</summary>
    public static async Task<StoredToken> LocalLoginAsync(CliContext context, Uri baseUrl, CancellationToken ct)
    {
        using var anonymous = new HostClient(context, baseUrl, null, CliClient, agent: false);
        var response = await anonymous.SendAsync(HttpMethod.Post, HostClient.AuthoringBase + "auth/local",
            new JsonObject { ["client"] = CliClient, ["agent"] = false }, null, ct).ConfigureAwait(false);
        var created = response.Json ?? throw new DevToolsException(Failure.Unexpected, "The host returned no token.");
        var secret = (string?)created["secret"] ?? throw new DevToolsException(Failure.Unexpected, "The host returned no token secret.");
        var token = created["token"];
        return new StoredToken
        {
            Token = secret,
            TokenId = (string?)token?["id"],
            Actor = (string?)token?["user"],
            Client = CliClient,
            Agent = false,
            ExpiresAt = token?["expiresAt"] is JsonValue expires
                && DateTimeOffset.TryParse((string?)expires, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null,
            SavedAt = DateTimeOffset.UtcNow,
        };
    }
}
