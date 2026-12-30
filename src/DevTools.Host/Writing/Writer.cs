using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>
/// Every call of an operation: reads, dry runs and the calls a person agreed to. Nothing else may write to a host
/// (docs/plan.md, "Rules for writing"). It sends nothing yet.
/// </summary>
internal sealed class Writer(EnvironmentRef environment, string environmentKind, HostSession session, Func<string, CancellationToken, Task<HostOperation>> find)
{
    private readonly EnvironmentRef _environment = environment;
    private readonly string _environmentKind = environmentKind;
    private readonly HostSession _session = session;
    private readonly Func<string, CancellationToken, Task<HostOperation>> _find = find;

    public Task<RecordDetail> ReadAsync(OperationCall call, CancellationToken ct) => NotYet<RecordDetail>();

    public Task<Review> CheckAsync(OperationCall call, CancellationToken ct) => NotYet<Review>();

    public Task<Outcome> RunAsync(Review review, string? typedName, CancellationToken ct) => NotYet<Outcome>();

    private static Task<T> NotYet<T>() =>
        Task.FromException<T>(new DevToolsException(Failure.Unexpected, "Running operations isn't there yet. Nothing was sent."));
}
