using System.Globalization;
using System.Numerics;

namespace OmlDoc.Formats.Sheet;

internal sealed partial class NumberFormat
{
    private static (ulong, ulong)? BestFraction(double x, ulong? fixedDen, int denPlaces)
    {
        if (x < 0.0 || !double.IsFinite(x)) return null;
        if (fixedDen is { } d)
        {
            double n = Math.Round(x * d, MidpointRounding.AwayFromZero);
            return n < 1e18 ? ((ulong)n, d) : null;
        }
        // Past 19 places the power of ten overflows; every u64 denominator is
        // within such a bound, so it saturates rather than dropping the format.
        ulong maxDen = ulong.MaxValue;
        if (denPlaces >= 0)
        {
            ulong pow = 1;
            bool ok = true;
            for (int i = 0; i < denPlaces; i++)
            {
                if (pow > ulong.MaxValue / 10) { ok = false; break; }
                pow *= 10;
            }
            if (ok) maxDen = pow == 0 ? 0 : pow - 1;
        }
        if (maxDen < 1) maxDen = 1;
        return ClosestRational(x, maxDen);
    }

    /// The closest rational to x with a denominator no larger than maxDen.
    ///
    /// Walks the continued fraction of the exact ratio the float stores.
    /// Repeatedly inverting the float remainder instead would compound
    /// rounding until the walk picks a non-closest fraction under large
    /// bounds. When the next term would overshoot the bound, the only other
    /// candidate is the semiconvergent with the largest term that fits, and
    /// the exact tail decides between them.
    internal static (ulong, ulong) ClosestRational(double x, ulong maxDen)
    {
        var ratio = Dyadic(x);
        if (ratio is null) return (0, 1);
        var (p, q) = ratio.Value;
        ulong pn = 0, pd = 1, n = 1, d = 0;
        while (q > 0)
        {
            UInt128 a = p / q;
            UInt128 rem = p % q;
            (ulong nn, ulong nd)? next = null;
            if (a <= ulong.MaxValue)
            {
                UInt128 nnWide = a * n + pn;
                UInt128 ndWide = a * d + pd;
                if (nnWide <= ulong.MaxValue && ndWide <= ulong.MaxValue)
                    next = ((ulong)nnWide, (ulong)ndWide);
            }
            ulong nn, nd;
            if (next is { } cand && cand.nd <= maxDen)
            {
                (nn, nd) = cand;
            }
            else if (d == 0)
            {
                // The first term alone is past every u64 numerator.
                return (0, 1);
            }
            else
            {
                ulong k = (maxDen - pd) / d;
                UInt128 snWide = (UInt128)k * n + pn;
                (ulong, ulong)? semi = snWide <= ulong.MaxValue ? ((ulong)snWide, k * d + pd) : null;
                // With the exact tail r = p/q, the semiconvergent is closer
                // iff rem*d < q*((2k - a)d + pd): certain for 2k > a,
                // impossible for 2k < a (pd < d).
                int cmp = ((UInt128)k * 2).CompareTo(a);
                bool better = cmp > 0 || (cmp == 0 && MulCmp(rem, d, q, pd) < 0);
                return semi is { } s && better ? s : (n, d);
            }
            (pn, pd) = (n, d);
            (n, d) = (nn, nd);
            (p, q) = (q, rem);
        }
        return d == 0 ? (0, 1) : (n, d);
    }

    /// A finite non-negative float as the ratio it stores exactly. Null when
    /// no exact ratio fits, which the walk treats as zero.
    private static (UInt128, UInt128)? Dyadic(double x)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(x);
        int exp = (int)(bits >> 52);
        ulong frac = bits & ((1UL << 52) - 1);
        ulong m;
        int e;
        if (exp == 0) { m = frac; e = -1074; }
        else { m = frac | (1UL << 52); e = exp - 1075; }
        if (m == 0) return (0, 1);
        if (e >= 0) return e <= 75 ? ((UInt128)m << e, 1) : null;
        int abs = -e;
        int shift = Math.Min(BitOperations.TrailingZeroCount(m), abs);
        int k = abs - shift;
        return k <= 127 ? ((UInt128)(m >> shift), (UInt128)1 << k) : null;
    }

    /// a * b against c * e, exact in 192 bits.
    private static int MulCmp(UInt128 a, ulong b, UInt128 c, ulong e)
    {
        var (ah, al) = Wide(a, b);
        var (ch, cl) = Wide(c, e);
        int hi = ah.CompareTo(ch);
        return hi != 0 ? hi : al.CompareTo(cl);
    }

    private static (UInt128 Hi, ulong Lo) Wide(UInt128 x, ulong y)
    {
        UInt128 lo = (UInt128)(ulong)x * y;
        return ((x >> 64) * y + (lo >> 64), (ulong)lo);
    }

    internal static long DivEuclid(long a, long b)
    {
        long q = a / b;
        return a % b < 0 ? q - 1 : q;
    }

    /// The decimal exponent of the shortest round-trip form of a positive
    /// finite value: the power of ten its leading digit sits at.
    private static long DecimalExponent(double v)
    {
        string s = v.ToString(CultureInfo.InvariantCulture);
        int sci = s.IndexOf('E');
        if (sci >= 0)
            return long.Parse(s[(sci + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture);
        int dot = s.IndexOf('.');
        string intPart = dot < 0 ? s : s[..dot];
        if (intPart != "0") return intPart.Length - 1;
        string frac = s[(dot + 1)..];
        int lead = 0;
        while (lead < frac.Length && frac[lead] == '0') lead++;
        return -(lead + 1);
    }

    /// 10^e by repeated squaring, the way the reference implementation's
    /// integer power does it: a library pow can differ by an ulp.
    private static double Pow10(int e)
    {
        double result = 1.0, b = 10.0;
        uint n = (uint)Math.Abs((long)e);
        while (n > 0)
        {
            if ((n & 1) != 0) result *= b;
            n >>= 1;
            if (n > 0) b *= b;
        }
        return e < 0 ? 1.0 / result : result;
    }
}
