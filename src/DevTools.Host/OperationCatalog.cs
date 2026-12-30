using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>An operation with what it takes to call it. <see cref="Path"/> is below the Authoring API's base and has the input's <c>{name}</c> placeholders.</summary>
internal sealed record HostOperation(Operation Operation, string Method, string Path);

/// <summary>The operations a host describes (<c>GET operations</c>), and which of them this person may run (<c>GET access</c>).</summary>
internal sealed class OperationCatalog(HostSession session)
{
    private readonly HostSession _session = session;

    public Task<IReadOnlyList<Operation>> ListAsync(CancellationToken ct) => NotYet<IReadOnlyList<Operation>>();

    public Task<Operation> ForAsync(OperationCall call, CancellationToken ct) => NotYet<Operation>();

    /// <summary>Throws <see cref="Failure.NotFound"/> when the host has no such operation.</summary>
    public Task<HostOperation> GetAsync(string name, CancellationToken ct) => NotYet<HostOperation>();

    private Task<T> NotYet<T>() =>
        Task.FromException<T>(new DevToolsException(Failure.Unexpected, $"Reading the operations of {_session.BaseUrl.Host} isn't there yet."));
}
