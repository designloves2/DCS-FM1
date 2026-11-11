namespace DcsFm1.Core.DcsBios;

/// <summary>
/// The Ratcliff/Obershelp similarity of Python's difflib.SequenceMatcher(None, a, b).ratio(),
/// including its tie-breaking (earliest block in a, then earliest in b), without autojunk
/// (only used on short words).
/// </summary>
public static class TextSim
{
    public static double Ratio(string a, string b)
    {
        int total = a.Length + b.Length;
        if (total == 0) return 1.0;
        return 2.0 * Matches(a, b, 0, a.Length, 0, b.Length) / total;
    }

    private static int Matches(string a, string b, int alo, int ahi, int blo, int bhi)
    {
        var (i, j, k) = Longest(a, b, alo, ahi, blo, bhi);
        if (k == 0) return 0;
        return k + (alo < i && blo < j ? Matches(a, b, alo, i, blo, j) : 0)
                 + (i + k < ahi && j + k < bhi ? Matches(a, b, i + k, ahi, j + k, bhi) : 0);
    }

    private static (int I, int J, int K) Longest(string a, string b, int alo, int ahi, int blo, int bhi)
    {
        int besti = alo, bestj = blo, bestsize = 0;
        var prev = new int[bhi - blo + 1];
        for (int i = alo; i < ahi; i++)
        {
            var cur = new int[bhi - blo + 1];
            for (int j = blo; j < bhi; j++)
            {
                if (a[i] != b[j]) continue;
                int k = prev[j - blo] + 1;          // length of the common run ending at (i, j)
                cur[j - blo + 1] = k;
                if (k > bestsize) { besti = i - k + 1; bestj = j - k + 1; bestsize = k; }
            }
            prev = cur;
        }
        return (besti, bestj, bestsize);
    }
}
