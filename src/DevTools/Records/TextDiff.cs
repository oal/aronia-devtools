namespace Aronia.DevTools;

/// <summary>A stretch of one of the two texts, and whether the other text has it too.</summary>
public readonly record struct Stretch(int From, int To, bool Changed);

/// <summary>
/// What differs between two texts, word by word. The work is limited: texts that have little in common are given as changed all through, which is also what
/// a person can read.
/// </summary>
public static class TextDiff
{
    private const int MostEdits = 240, MostLetters = 200_000;

    public static (List<Stretch> Before, List<Stretch> After) Of(string before, string after)
    {
        var most = Math.Min(before.Length, after.Length);
        var start = before.AsSpan().CommonPrefixLength(after);
        // A word counts as a whole, so the common start ends where a word does.
        while (start > 0 && Inside(before, start) | Inside(after, start)) { start--; }
        var end = 0;
        while (end < most - start && before[^(end + 1)] == after[^(end + 1)]) { end++; }
        while (end > 0 && Inside(before, before.Length - end) | Inside(after, after.Length - end)) { end--; }
        var (a, b) = (new List<Stretch>(), new List<Stretch>());
        Add(a, 0, start, false);
        Add(b, 0, start, false);
        Middle(before, start, before.Length - end, after, start, after.Length - end, a, b);
        Add(a, before.Length - end, before.Length, false);
        Add(b, after.Length - end, after.Length, false);
        return (a, b);
    }

    /// <summary>Whether a place in a text is inside a word. A number keeps its separators, and so does a date.</summary>
    public static bool Inside(string text, int at)
    {
        if (at <= 0 || at >= text.Length) { return false; }
        var (a, b) = (text[at - 1], text[at]);
        return char.IsLetterOrDigit(a) && char.IsLetterOrDigit(b) || char.IsLowSurrogate(b)
            || char.IsDigit(a) && Joins(b) && at + 1 < text.Length && char.IsDigit(text[at + 1]) || Joins(a) && char.IsDigit(b) && at > 1 && char.IsDigit(text[at - 2]);
        static bool Joins(char c) => c is ',' or '.' or ':' or '-';
    }

    private static void Add(List<Stretch> to, int from, int end, bool changed)
    {
        if (from >= end) { return; }
        if (to.Count > 0 && to[^1].Changed == changed && to[^1].To == from) { to[^1] = to[^1] with { To = end }; } else { to.Add(new(from, end, changed)); }
    }

    private static List<(int From, int To)> Words(string text, int from, int to)
    {
        var words = new List<(int, int)>();
        while (from < to)
        {
            var at = from + 1;
            while (at < to && Inside(text, at)) { at++; }
            words.Add((from, at));
            from = at;
        }
        return words;
    }

    private static void Middle(string x, int fromX, int toX, string y, int fromY, int toY, List<Stretch> a, List<Stretch> b)
    {
        if (fromX < toX && fromY < toY && toX - fromX + toY - fromY <= MostLetters && Common(x, Words(x, fromX, toX), y, Words(y, fromY, toY)) is { } pairs)
        {
            // Some words in common among many others only make it harder to read.
            if (pairs.Sum(p => p.X.To - p.X.From) * 4 >= Math.Min(toX - fromX, toY - fromY))
            {
                foreach (var (px, py) in pairs)
                {
                    Add(a, fromX, px.From, true);
                    Add(b, fromY, py.From, true);
                    Add(a, px.From, px.To, false);
                    Add(b, py.From, py.To, false);
                    (fromX, fromY) = (px.To, py.To);
                }
            }
        }
        Add(a, fromX, toX, true);
        Add(b, fromY, toY, true);
    }

    /// <summary>The words both have, in order (Myers' algorithm). Null when it would take too many edits.</summary>
    private static List<((int From, int To) X, (int From, int To) Y)>? Common(string x, List<(int From, int To)> a, string y, List<(int From, int To)> b)
    {
        bool Same(int i, int j) => x.AsSpan(a[i].From, a[i].To - a[i].From).SequenceEqual(y.AsSpan(b[j].From, b[j].To - b[j].From));
        var most = Math.Min(MostEdits, a.Count + b.Count);
        var reach = new int[2 * most + 3];
        var steps = new List<int[]>();
        for (var d = 0; d <= most; d++)
        {
            for (var k = -d; k <= d; k += 2)
            {
                var i = k == -d || (k != d && reach[most + k] < reach[most + k + 2]) ? reach[most + k + 2] : reach[most + k] + 1;
                var j = i - k;
                while (i < a.Count && j < b.Count && Same(i, j)) { i++; j++; }
                reach[most + 1 + k] = i;
                if (i >= a.Count && j >= b.Count) { return Back(steps, d, k); }
            }
            steps.Add(reach[(most + 1 - d)..(most + 2 + d)]);
        }
        return null;

        List<((int, int), (int, int))> Back(List<int[]> steps, int d, int k)
        {
            var pairs = new List<((int, int), (int, int))>();
            var (i, j) = (a.Count, b.Count);
            for (; d > 0; d--)
            {
                // The furthest places of the step before, from diagonal 1 - d to d - 1.
                var before = steps[d - 1];
                int At(int diagonal) => Math.Abs(diagonal) <= d - 1 ? before[diagonal + d - 1] : -1;
                var down = k == -d || (k != d && At(k - 1) < At(k + 1));
                var from = down ? k + 1 : k - 1;
                var fromI = At(from);
                var turn = down ? fromI : fromI + 1;
                while (i > turn) { pairs.Add((a[--i], b[--j])); }
                (i, j, k) = (fromI, fromI - from, from);
            }
            while (i > 0) { pairs.Add((a[--i], b[--j])); }
            pairs.Reverse();
            return pairs;
        }
    }
}
