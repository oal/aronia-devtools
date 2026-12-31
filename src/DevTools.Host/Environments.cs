using System.Net;
using Aronia.Cli;
using Aronia.Cli.Config;
using Aronia.Cli.Host;
using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// The environments known on this machine: those in the nearest aronia.json, then the hosts the CLI has
/// credentials for that aren't listed there. Nothing here asks a host anything.
/// </summary>
public sealed class Environments : IEnvironments
{
    private readonly CliContext _context;

    public Environments() : this(DefaultContext())
    {
    }

    internal Environments(CliContext context)
    {
        _context = context;
    }

    private static CliContext DefaultContext()
    {
        var console = CliContext.FromConsole();
        return new CliContext
        {
            Out = console.Out,
            Error = console.Error,
            IsTerminal = console.IsTerminal,
            IsInteractive = console.IsInteractive,
            In = console.In,
            WorkingDirectory = console.WorkingDirectory,
            CreateHttpHandler = HostSession.CreateHandler,
            HttpTimeout = console.HttpTimeout,
        };
    }

    /// <summary>Only ARONIA_AGENT=1 decides whether the agent's stored token is used.</summary>
    private bool Agent => _context.GetEnvironmentVariable("ARONIA_AGENT") == "1";

    public Task<IReadOnlyList<EnvironmentRef>> ListAsync(string? projectFolder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var list = new List<EnvironmentRef>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var agent = Agent;
        var store = new CredentialStore(_context);
        var environmentToken = _context.GetEnvironmentVariable("ARONIA_TOKEN") is { Length: > 0 };
        try
        {
            var config = projectFolder is null
                ? ProjectConfig.Find(_context)
                : ProjectReader.FindConfig(projectFolder, _context);
            if (config is not null)
            {
                foreach (var (name, url) in config.Environments)
                {
                    seen.Add(CredentialStore.Key(url));
                    list.Add(new EnvironmentRef(name, url, config.Path, environmentToken || SignedIn(store, url, agent)));
                }
            }
            var file = store.Read();
            var extra = new List<(string Key, Uri Url)>();
            foreach (var host in file.Hosts.Keys)
            {
                if (!Uri.TryCreate(host, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
                {
                    continue;
                }
                if (!seen.Add(CredentialStore.Key(url)))
                {
                    continue;
                }
                extra.Add((host, url));
            }
            foreach (var (_, url) in extra
                .OrderBy(e => Order(e.Url))
                .ThenBy(e => e.Url.AbsoluteUri, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(new EnvironmentRef(NameOf(url), url, null, environmentToken || SignedIn(store, url, agent)));
            }
        }
        catch (CliProblemException e)
        {
            throw TokenSource.Map(e);
        }
        return Task.FromResult<IReadOnlyList<EnvironmentRef>>(list);
    }

    private static string NameOf(Uri url) => url.Authority;

    private static bool IsLocal(Uri url) =>
        url.IsLoopback || (IPAddress.TryParse(url.Host, out var address) && IPAddress.IsLoopback(address));

    /// <summary>https hosts first, then other remote http hosts, then localhost ones.</summary>
    private static int Order(Uri url) => IsLocal(url) ? 2 : url.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 0 : 1;

    private static bool SignedIn(CredentialStore store, Uri url, bool agent)
    {
        try
        {
            var stored = store.Get(url, agent);
            if (stored is null)
            {
                return false;
            }
            if (stored.RefreshToken is not null)
            {
                return true;
            }
            return !string.IsNullOrEmpty(stored.Token) && (stored.ExpiresAt is null || stored.ExpiresAt > DateTimeOffset.UtcNow);
        }
        catch (CliProblemException)
        {
            return false;
        }
    }

    public async Task<IWorkspace> OpenAsync(EnvironmentRef environment, CancellationToken ct)
    {
        var agent = Agent;
        var tokens = new TokenSource(_context, environment.Url, agent, environment.Name);
        var token = await tokens.AcquireAsync(ct).ConfigureAwait(false);
        var session = new HostSession(environment.Url, token, agent, _context.CreateHttpHandler(),
            (failed, token2) => tokens.RefreshAsync(failed, token2), timeout: _context.HttpTimeout);
        try
        {
            // It is only read. Writing it would send a script in a terminal somewhere else.
            Func<string?>? target = environment.Project is { } project ? () => new CredentialStore(_context).GetTarget(project, environment.Url) : null;
            return await Workspace.ConnectAsync(environment, session, ct, target).ConfigureAwait(false);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public async Task<ISource> SourceAsync(EnvironmentRef environment, CancellationToken ct)
    {
        // The CLI sends it to both sides of a push. A token is one host's own, so that gives each of them the other's sign-in, and only a development token could work at both.
        if (_context.GetEnvironmentVariable("ARONIA_TOKEN") is { Length: > 0 })
        {
            throw new DevToolsException(Failure.Refused, $"ARONIA_TOKEN is set, which is one sign-in for every environment, so {environment.Name} and the one that is open would get each other's. Nothing was sent.",
                "Start this program without ARONIA_TOKEN, and sign in to both.");
        }
        _ = Task.Run(() => SourceFeed.DeleteLeftOvers(Path.GetTempPath(), DateTime.UtcNow), CancellationToken.None);
        // Its own token and session: a sign-in that is refreshed for one host never reaches the other.
        var agent = Agent;
        var tokens = new TokenSource(_context, environment.Url, agent, environment.Name);
        var token = await tokens.AcquireAsync(ct).ConfigureAwait(false);
        return new SourceFeed(environment, token, agent, _context.CreateHttpHandler(), tokens.RefreshAsync, timeout: _context.HttpTimeout);
    }

    /// <summary>Signs a person in through the browser (or the local developer on loopback) and stores the user's token as the CLI does.</summary>
    public async Task SignInAsync(EnvironmentRef environment, bool admin, CancellationToken ct)
    {
        var url = environment.Url;
        var store = new CredentialStore(_context);
        try
        {
            StoredToken? person = null;
            if (IsLocal(url))
            {
                try
                {
                    person = await TokenSource.LocalLoginAsync(_context, url, ct).ConfigureAwait(false);
                }
                catch (CliProblemException e) when (e.Problem.Reason == "localIdentityNotAllowed")
                {
                    person = null;
                }
            }
            if (person is null)
            {
                using var oauth = new BrowserSignIn(_context, url);
                var endpoints = await oauth.DiscoverAsync(ct).ConfigureAwait(false)
                    ?? throw new DevToolsException(Failure.NotSignedIn,
                        $"{url.GetLeftPart(UriPartial.Authority)} doesn't offer browser sign-in.",
                        "Create a personal access token there and sign in with aronia login --token.");
                person = admin
                    ? await oauth.SignInAsync(endpoints, openBrowser: true, TimeSpan.FromMinutes(5), ct, BrowserSignIn.Scope + " admin").ConfigureAwait(false)
                    : await oauth.SignInAsync(endpoints, openBrowser: true, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
                using var client = new HostClient(_context, url, person.Token, TokenSource.CliClient, agent: false);
                var meta = await client.SendAsync(HttpMethod.Get, HostClient.AuthoringBase + "meta", null, null, ct).ConfigureAwait(false);
                person = person with
                {
                    Actor = (string?)meta.Json?["actor"]?["id"],
                    TokenId = (string?)meta.Json?["actor"]?["token"],
                };
            }
            await store.SaveAsync(url, agent: false, person, ct).ConfigureAwait(false);
        }
        catch (CliProblemException e)
        {
            throw TokenSource.Map(e);
        }
    }
}
