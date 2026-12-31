using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// The push of this program between two hosts that a handler makes up, for the demo. So the demo's reviews and outcomes are those of the real code, and nothing uses the network.
/// </summary>
public static class MadeUp
{
    public static ISource Source(EnvironmentRef environment, HttpMessageHandler handler) => new SourceFeed(environment, "made-up", false, handler);

    public static async Task<IWorkspace> WorkspaceAsync(EnvironmentRef environment, HttpMessageHandler handler, Func<DateTimeOffset>? now, CancellationToken ct) =>
        await Workspace.ConnectAsync(environment, new HostSession(environment.Url, "made-up", false, handler, now: now), ct).ConfigureAwait(false);
}
