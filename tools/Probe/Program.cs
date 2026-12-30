using System.Diagnostics;
using System.Globalization;
using Aronia.Explorer.Core;
using Aronia.Explorer.Host;

if (args.Length < 1)
{
    Console.Error.WriteLine("usage: Probe <url> [type] [query]");
    return 2;
}

var uri = new Uri(args[0], UriKind.Absolute);
var type = args.Length > 1 ? args[1] : null;
var query = args.Length > 2 ? string.Join(' ', args[2..]) : null;
var ct = CancellationToken.None;
var environments = new Environments();
var environment = new EnvironmentRef(uri.Authority, uri, null, true);

try
{
    var start = Stopwatch.StartNew();
    using var workspace = await environments.OpenAsync(environment, ct);
    var openMs = start.Elapsed.TotalMilliseconds;
    Console.WriteLine($"host: {environment.Name} ({uri})");
    Console.WriteLine($"version: {workspace.HostVersion}  environment: {workspace.EnvironmentKind}");
    Console.WriteLine($"actor: {workspace.Actor}");
    Console.WriteLine($"locales: {string.Join(", ", workspace.Locales)}");
    Console.WriteLine($"types: {workspace.Types.Count}");
    Console.WriteLine($"open: {openMs:0.0} ms");

    if (type is null)
    {
        foreach (var info in workspace.Types)
        {
            Console.WriteLine($"{info.Key,-24} {info.Kind,-8} {info.Label,-24} count={info.Count?.ToString(CultureInfo.InvariantCulture) ?? "null",-6} fields={info.Fields.Count}");
        }
        return 0;
    }

    var firstPage = Stopwatch.StartNew();
    var table = await workspace.OpenAsync(type, null, ct);
    var firstMs = firstPage.Elapsed.TotalMilliseconds;
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void CheckComplete()
    {
        if (table.Loading.Complete)
        {
            done.TrySetResult();
        }
    }
    table.Changed += CheckComplete;
    CheckComplete();
    await done.Task.WaitAsync(TimeSpan.FromMinutes(10), ct);
    var totalMs = start.Elapsed.TotalMilliseconds;
    var loading = table.Loading;
    GC.Collect();
    GC.KeepAlive(workspace);
    var memory = GC.GetTotalMemory(true);
    var traffic = workspace.Traffic;

    Console.WriteLine($"type: {table.Type.Key} ({table.Type.Label}, {table.Type.Kind})  fields: {table.Type.Fields.Count}  columns: {table.Columns.Count}");
    Console.WriteLine($"rows: listed={loading.Listed} detailed={loading.Detailed} complete={loading.Complete} truncated={loading.Truncated} error={loading.Error?.Message ?? "none"}");
    Console.WriteLine($"times: open={openMs:0.0} ms  first-page={firstMs:0.0} ms  complete={totalMs:0.0} ms");
    Console.WriteLine($"memory: {memory / 1024.0 / 1024.0:0.0} MB");
    Console.WriteLine($"traffic: {traffic.Requests} requests, last {traffic.LastMilliseconds:0.0} ms");

    if (query is not null)
    {
        var result = Query.Run(table, query);
        Console.WriteLine($"query: {query}");
        Console.WriteLine($"query rows: {result.Rows.Length}  pending: {result.Pending}  error: {result.Error ?? "none"}  time: {result.Milliseconds:0.00} ms");
        foreach (var row in result.Rows.Take(10))
        {
            var cells = table.Columns.Select(c => $"{c.Key}={c.Text(row) ?? ""}");
            Console.WriteLine($"  {table.Id(row)}  {string.Join(" | ", cells)}");
        }
    }
    else
    {
        Console.WriteLine("columns: " + string.Join(", ", table.Columns.Select(c => $"{c.Key}:{c.Kind}")));
        for (var row = 0; row < Math.Min(10, table.Count); row++)
        {
            var cells = table.Columns.Select(c => $"{c.Key}={c.Text(row) ?? ""}");
            Console.WriteLine($"  {table.Id(row)}  {string.Join(" | ", cells)}");
        }
    }
    return 0;
}
catch (ExplorerException e)
{
    Console.Error.WriteLine($"error ({e.Failure}): {e.Message}");
    if (e.Hint is not null)
    {
        Console.Error.WriteLine($"hint: {e.Hint}");
    }
    return 1;
}
