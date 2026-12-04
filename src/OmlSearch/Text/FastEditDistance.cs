using System.Runtime.CompilerServices;

namespace OmlSearch.Text;

/// <summary>
/// Allocation-free stackalloc 1D Optimal String Alignment (OSA) edit distance with early cutoff.
/// </summary>
internal static class FastEditDistance
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int OsaDistance(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int max)
    {
        var n = a.Length;
        var m = b.Length;
        if (Math.Abs(n - m) > max)
        {
            return max + 1;
        }

        if (n == 0) return m <= max ? m : max + 1;
        if (m == 0) return n <= max ? n : max + 1;

        if (m >= 256)
        {
            // Rare ultra-long identifier fallback
            return TextAnalyzer.Distance(a.ToString(), b.ToString(), max);
        }

        Span<int> prev2 = stackalloc int[m + 1];
        Span<int> prev1 = stackalloc int[m + 1];
        Span<int> curr = stackalloc int[m + 1];

        for (var j = 0; j <= m; j++)
        {
            prev1[j] = j;
        }

        for (var i = 1; i <= n; i++)
        {
            curr[0] = i;
            var rowBest = i;
            var ai = a[i - 1];
            var prevAi = i > 1 ? a[i - 2] : '\0';

            for (var j = 1; j <= m; j++)
            {
                var bj = b[j - 1];
                var cost = ai == bj ? 0 : 1;
                var d = Math.Min(
                    Math.Min(prev1[j] + 1, curr[j - 1] + 1),
                    prev1[j - 1] + cost);

                if (i > 1 && j > 1 && ai == b[j - 2] && prevAi == bj)
                {
                    var trans = prev2[j - 2] + 1;
                    if (trans < d) d = trans;
                }

                curr[j] = d;
                if (d < rowBest) rowBest = d;
            }

            if (rowBest > max)
            {
                return max + 1;
            }

            // Rotate rows: prev2 <- prev1 <- curr <- (recycle prev2)
            for (var j = 0; j <= m; j++)
            {
                prev2[j] = prev1[j];
                prev1[j] = curr[j];
            }
        }

        return prev1[m];
    }
}
