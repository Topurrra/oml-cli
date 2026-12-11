using System.Text;

namespace OmlDoc.Formats.Pdf;

internal static partial class PdfLayout
{
    private static string NormalizeVisualRtl(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        bool hasRtl = false;
        foreach (char c in text)
        {
            if (IsRtlCodeUnit(c))
            {
                hasRtl = true;
                break;
            }
        }
        if (!hasRtl)
            return text;

        // Split into base rune + combining diacritic clusters (keeping ZWNJ U+200C / ZWJ U+200D standalone so they
        // reverse cleanly!)
        var clusters = new List<string>();
        foreach (var rune in text.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(rune);
            bool isMark = cat is System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark
                or System.Globalization.UnicodeCategory.EnclosingMark;
            string s = rune.ToString();
            if (isMark && clusters.Count > 0)
            {
                clusters[^1] += s;
            }
            else
            {
                clusters.Add(s);
            }
        }

        if (clusters.Count <= 1)
            return text;

        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < clusters.Count)
        {
            if (!IsStrongRtlCluster(clusters[i]))
            {
                sb.Append(clusters[i++]);
                continue;
            }

            // Expand contiguous visual RTL span: strong RTL plus internal ZWNJ/ZWJ/spaces bridging to another
            // strong RTL cluster.
            int end = i;
            int scan = i + 1;
            while (scan < clusters.Count)
            {
                if (IsStrongRtlCluster(clusters[scan]))
                {
                    end = scan;
                    scan++;
                }
                else if (IsRtlBridgeCluster(clusters[scan]))
                {
                    scan++;
                }
                else
                {
                    break;
                }
            }

            for (int k = end; k >= i; k--)
            {
                sb.Append(MirrorRtlCluster(clusters[k]));
            }
            i = end + 1;
        }

        return sb.ToString();
    }

    private static bool IsRtlCodeUnit(char c) =>
        (c >= '\u0590' && c <= '\u08FF') ||
        (c >= '\uFB1D' && c <= '\uFEFF');

    private static bool IsStrongRtlCluster(string cluster)
    {
        if (cluster.Length == 0) return false;
        char c = cluster[0];
        return (c >= '\u0590' && c <= '\u05FF') ||
               (c >= '\u0600' && c <= '\u06FF' && !IsArabicIndicDigit(c)) ||
               (c >= '\u0700' && c <= '\u08FF') ||
               (c >= '\uFB1D' && c <= '\uFEFF');
    }

    private static bool IsArabicIndicDigit(char c) =>
        (c >= '\u0660' && c <= '\u0669') || (c >= '\u06F0' && c <= '\u06F9');

    private static bool IsRtlBridgeCluster(string cluster) =>
        cluster is "\u200C" or "\u200D" or " " or "\u00A0" or "-" or "ـ";

    private static string MirrorRtlCluster(string cluster) => cluster switch
    {
        "(" => ")",
        ")" => "(",
        "[" => "]",
        "]" => "[",
        "{" => "}",
        "}" => "{",
        "<" => ">",
        ">" => "<",
        _ => cluster,
    };
}
