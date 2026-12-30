using System.Diagnostics;
using Aronia.Explorer.Core;

namespace Aronia.Explorer;

/// <summary>What a query gives, and how each column's values are spread over it.</summary>
/// <param name="Facets">By the column's place in the table. Null when the column has none, or is hidden.</param>
/// <param name="Unread">Whether a column has cells that aren't read yet, in the rows that are shown or undecided.</param>
public sealed record Answer(QueryResult Query, Facet?[] Facets, bool[] Unread);

/// <param name="Keep">The same question over newer data: the selection and the scroll position stay.</param>
public sealed record Question(ITable Table, string Text, IReadOnlySet<string> Hidden, bool Keep);

/// <summary>
/// Runs the query line, one run at a time, away from the UI thread when the table is large. While one runs, only the
/// newest question waits, and an answer to a line that has changed since is dropped. Used from the UI thread.
/// </summary>
public sealed class Runner(Action<Question, Answer> done)
{
    /// <summary>Up to this many rows a run takes less time than going to another thread and back.</summary>
    public int Small { get; init; } = 2000;
    private Question? _next;
    private TaskCompletionSource? _pause;
    private int _round;
    public bool Busy { get; private set; }

    /// <summary>For the checks: how many ran at once, at most.</summary>
    public int MostAtOnce => _most;
    private int _now, _most;

    public void Ask(Question question)
    {
        if (Busy)
        {
            // Newer data must not turn a new question into an old one, which would keep the old scroll position.
            _next = question with { Keep = question.Keep && _next is null or { Keep: true } };
            if (!question.Keep) { _pause?.TrySetResult(); }
            return;
        }
        if (question.Table.Count <= Small) { done(question, Compute(question)); return; }
        _ = LoopAsync(question);
    }

    /// <summary>Forgets what was asked, for when the table is left.</summary>
    public void Drop() { _round++; _next = null; Busy = false; _pause?.TrySetResult(); }

    private async Task LoopAsync(Question question)
    {
        Busy = true;
        var round = _round;
        while (true)
        {
            var watch = Stopwatch.StartNew();
            var answer = await Task.Run(() => Compute(question));
            if (round != _round) { return; }
            var next = _next;
            _next = null;
            if (next is null) { Busy = false; done(question, answer); return; }
            if (next.Table == question.Table && next.Text == question.Text && next.Keep)
            {
                done(question, answer);
                if (round != _round) { return; }
                // While a large table loads there is always newer data. Leave most of a processor to the loading.
                _next ??= next;
                _pause = new();
                await Task.WhenAny(_pause.Task, Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, watch.ElapsedMilliseconds * 3))));
                if (round != _round) { return; }
                (next, _next, _pause) = (_next, null, null);
            }
            question = next;
        }
    }

    private Answer Compute(Question q)
    {
        var now = Interlocked.Increment(ref _now);
        InterlockedMax(ref _most, now);
        try
        {
            var result = Query.Run(q.Table, q.Text);
            var columns = q.Table.Columns;
            var (facets, unread) = (new Facet?[columns.Count], new bool[columns.Count]);
            var loading = !q.Table.Loading.Complete;
            for (var i = 0; i < columns.Count; i++)
            {
                if (q.Hidden.Contains(columns[i].Key)) { continue; }
                facets[i] = Facets.Of(columns[i], result.Rows);
                if (!loading) { continue; }
                // Rows are read from the top, so the newest unread one is likely the last.
                for (var r = q.Table.Count - 1; r >= 0; r--) { if (columns[i].State(r) == Cell.Pending) { unread[i] = true; break; } }
            }
            return new(result, facets, unread);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new(new([], [], null, false, "The query failed: " + e.Message, 0, 0), new Facet?[q.Table.Columns.Count], new bool[q.Table.Columns.Count]);
        }
        finally { Interlocked.Decrement(ref _now); }
    }

    private static void InterlockedMax(ref int to, int value) { int seen; while ((seen = to) < value && Interlocked.CompareExchange(ref to, value, seen) != seen) { } }
}
