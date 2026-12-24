namespace FastPdf.Engine.Compare;

/// <summary>A part of the first sequence that stands where a part of the second one does. One of them may be empty.</summary>
internal readonly record struct Hunk(int A0, int A1, int B0, int B1);

/// <summary>
/// Finds what differs between two sequences. Long sequences are first cut at runs that occur exactly once in both,
/// which keeps the time in proportion to the length even when much was changed.
/// </summary>
internal sealed class Differ
{
    private const int MostEdits = 1500;
    private const int SmallEnough = 3000;
    private const int MostDepth = 60;
    /// <summary>A few equal words between two changes belong to the change.</summary>
    private const int MostGlue = 6;
    private static readonly int[] RunLengths = [8, 3, 1];

    private readonly int[] _a, _b;
    private readonly CancellationToken _ct;
    private readonly List<Hunk> _found = [];

    private Differ(int[] a, int[] b, CancellationToken ct) => (_a, _b, _ct) = (a, b, ct);

    /// <param name="boundary">How well a change may begin at a position of the first or second sequence. Higher is better.</param>
    public static List<Hunk> Compare(int[] a, int[] b, Func<bool, int, int>? boundary = null, CancellationToken ct = default)
    {
        var differ = new Differ(a, b, ct);
        differ.Split(0, a.Length, 0, b.Length, 0, 0);
        var hunks = Glue(Join(differ._found));
        return boundary is null ? hunks : Join(differ.Slide(hunks, boundary));
    }

    private void Split(int a0, int a1, int b0, int b1, int level, int depth)
    {
        _ct.ThrowIfCancellationRequested();
        while (a0 < a1 && b0 < b1 && _a[a0] == _b[b0]) (a0, b0) = (a0 + 1, b0 + 1);
        while (a0 < a1 && b0 < b1 && _a[a1 - 1] == _b[b1 - 1]) (a1, b1) = (a1 - 1, b1 - 1);
        if (a0 == a1 || b0 == b1)
        {
            if (a0 < a1 || b0 < b1) _found.Add(new Hunk(a0, a1, b0, b1));
            return;
        }
        for (; level < RunLengths.Length && depth < MostDepth && (level == 0 || a1 - a0 + b1 - b0 > SmallEnough); level++)
        {
            var anchors = Anchors(a0, a1, b0, b1, RunLengths[level]);
            if (anchors.Count == 0) continue;
            foreach (var (a, b) in anchors)
            {
                // Runs may overlap, and then the part between them is already done.
                if (a >= a0 && b >= b0)
                {
                    Split(a0, a, b0, b, level, depth + 1);
                    (a0, b0) = (a, b);
                    while (a0 < a1 && b0 < b1 && _a[a0] == _b[b0]) (a0, b0) = (a0 + 1, b0 + 1);
                }
            }
            Split(a0, a1, b0, b1, level, depth + 1);
            return;
        }
        Edits(a0, a1, b0, b1);
    }

    /// <summary>Runs that occur exactly once in both parts, as many as keep the same order.</summary>
    private List<(int A, int B)> Anchors(int a0, int a1, int b0, int b1, int length)
    {
        if (a1 - a0 < length || b1 - b0 < length) return [];
        var inA = Once(_a, a0, a1, length);
        var inB = Once(_b, b0, b1, length);
        var pairs = new List<(int A, int B)>();
        foreach (var (hash, at) in inA)
            if (at >= 0 && inB.TryGetValue(hash, out var other) && other >= 0 && _a.AsSpan(at, length).SequenceEqual(_b.AsSpan(other, length))) pairs.Add((at, other));
        pairs.Sort();

        // The longest series in which both positions grow.
        var ends = new List<int>();
        var before = new int[pairs.Count];
        for (var i = 0; i < pairs.Count; i++)
        {
            int low = 0, high = ends.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (pairs[ends[middle]].B < pairs[i].B) low = middle + 1;
                else high = middle;
            }
            before[i] = low > 0 ? ends[low - 1] : -1;
            if (low == ends.Count) ends.Add(i);
            else ends[low] = i;
        }
        var result = new List<(int, int)>(ends.Count);
        for (var i = ends.Count > 0 ? ends[^1] : -1; i >= 0; i = before[i]) result.Add(pairs[i]);
        result.Reverse();
        return result;
    }

    private static Dictionary<ulong, int> Once(int[] x, int from, int to, int length)
    {
        const ulong factor = 1099511628211;
        ulong first = 1, hash = 0;
        for (var i = 1; i < length; i++) first *= factor;
        var places = new Dictionary<ulong, int>(to - from);
        for (var i = from; i < to; i++)
        {
            if (i - from >= length) hash -= (ulong)(x[i - length] + 1) * first;
            hash = hash * factor + (ulong)(x[i] + 1);
            var at = i - length + 1;
            if (at >= from) places[hash] = places.ContainsKey(hash) ? -1 : at;
        }
        return places;
    }

    /// <summary>The shortest list of edits, after Myers. A part with too many edits counts as changed as a whole.</summary>
    private void Edits(int a0, int a1, int b0, int b1)
    {
        int n = a1 - a0, m = b1 - b0;
        var most = Math.Min(n + m, MostEdits);
        var reach = new int[2 * most + 3];
        var history = new List<int[]>();
        for (var d = 0; d <= most; d++)
        {
            if ((d & 63) == 0) _ct.ThrowIfCancellationRequested();
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || k != d && reach[most + k] < reach[most + k + 2] ? reach[most + k + 2] : reach[most + k] + 1;
                var y = x - k;
                while (x < n && y < m && _a[a0 + x] == _b[b0 + y]) (x, y) = (x + 1, y + 1);
                reach[most + k + 1] = x;
                if (x < n || y < m) continue;
                Trace(history, d, n, m, a0, b0);
                return;
            }
            // reach[most + k + 1] for k from -d to d.
            history.Add(reach.AsSpan(most - d + 1, 2 * d + 1).ToArray());
        }
        _found.Add(new Hunk(a0, a1, b0, b1));
    }

    private void Trace(List<int[]> history, int d, int x, int y, int a0, int b0)
    {
        var steps = new List<Hunk>();
        for (; d > 0; d--)
        {
            var k = x - y;
            var last = history[d - 1];
            int At(int diagonal) => Math.Abs(diagonal) <= d - 1 ? last[diagonal + d - 1] : -1;
            var down = k == -d || k != d && At(k - 1) < At(k + 1);
            var fromX = down ? At(k + 1) : At(k - 1);
            var fromY = fromX - (down ? k + 1 : k - 1);
            steps.Add(down ? new Hunk(a0 + fromX, a0 + fromX, b0 + fromY, b0 + fromY + 1) : new Hunk(a0 + fromX, a0 + fromX + 1, b0 + fromY, b0 + fromY));
            (x, y) = (fromX, fromY);
        }
        steps.Reverse();
        _found.AddRange(steps);
    }

    /// <summary>Makes one of changes that touch each other.</summary>
    private static List<Hunk> Join(List<Hunk> hunks)
    {
        var result = new List<Hunk>();
        foreach (var hunk in hunks)
            if (result.Count > 0 && result[^1].A1 == hunk.A0 && result[^1].B1 == hunk.B0) result[^1] = result[^1] with { A1 = hunk.A1, B1 = hunk.B1 };
            else result.Add(hunk);
        return result;
    }

    /// <summary>Letters that are equal by chance in the middle of a rewritten passage do not split it.</summary>
    private static List<Hunk> Glue(List<Hunk> hunks)
    {
        var result = new List<Hunk>();
        foreach (var next in hunks)
        {
            result.Add(next);
            while (result.Count > 1)
            {
                var (left, right) = (result[^2], result[^1]);
                var same = right.A0 - left.A1;
                if (same > MostGlue || same > Math.Min(Size(left), Size(right))) break;
                result.RemoveAt(result.Count - 1);
                result[^1] = new Hunk(left.A0, right.A1, left.B0, right.B1);
            }
        }
        return result;

        static int Size(Hunk h) => Math.Max(h.A1 - h.A0, h.B1 - h.B0);
    }

    /// <summary>When a sentence was added before one that begins alike, there are several places for the change. Takes the one between sentences.</summary>
    private List<Hunk> Slide(List<Hunk> hunks, Func<bool, int, int> boundary)
    {
        const int farthest = 300;
        for (var i = 0; i < hunks.Count; i++)
        {
            var h = hunks[i];
            var added = h.A0 == h.A1;
            if (!added && h.B0 != h.B1) continue;
            var x = added ? _b : _a;
            var (from, to) = added ? (h.B0, h.B1) : (h.A0, h.A1);
            var back = Math.Min(farthest, i == 0 ? Math.Min(h.A0, h.B0) : h.A0 - hunks[i - 1].A1);
            var ahead = Math.Min(farthest, i + 1 == hunks.Count ? Math.Min(_a.Length - h.A1, _b.Length - h.B1) : hunks[i + 1].A0 - h.A1);
            var (best, score) = (0, Score(0));
            for (var by = -1; -by <= back && x[from + by] == x[to + by]; by--) Try(by);
            for (var by = 1; by <= ahead && x[from + by - 1] == x[to + by - 1]; by++) Try(by);
            if (best != 0) hunks[i] = new Hunk(h.A0 + best, h.A1 + best, h.B0 + best, h.B1 + best);

            int Score(int by) => boundary(added, from + by) + boundary(added, to + by);
            void Try(int by)
            {
                if (Score(by) is var s && s > score) (best, score) = (by, s);
            }
        }
        return hunks;
    }
}
