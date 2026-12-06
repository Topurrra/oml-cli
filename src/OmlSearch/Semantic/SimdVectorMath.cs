using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace OmlSearch.Semantic;

/// <summary>
/// Hardware-accelerated SIMD vector normalization, Int8 quantization, and dot-product routines.
/// Pure BCL intrinsics (AVX2 / Vector&lt;T&gt;) with zero external dependencies.
/// </summary>
public static class SimdVectorMath
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static float NormalizeInPlace(Span<float> vector)
    {
        double sumSq = 0;
        var vLen = Vector<float>.Count;
        var i = 0;

        if (Vector.IsHardwareAccelerated && vector.Length >= vLen)
        {
            var acc = Vector<float>.Zero;
            for (; i <= vector.Length - vLen; i += vLen)
            {
                var v = new Vector<float>(vector.Slice(i, vLen));
                acc += v * v;
            }

            sumSq = Vector.Sum(acc);
        }

        for (; i < vector.Length; i++)
        {
            var x = vector[i];
            sumSq += x * x;
        }

        if (sumSq <= 1e-20)
        {
            vector.Clear();
            return 0f;
        }

        var norm = (float)Math.Sqrt(sumSq);
        var inv = 1.0f / norm;

        i = 0;
        if (Vector.IsHardwareAccelerated && vector.Length >= vLen)
        {
            var vInv = new Vector<float>(inv);
            for (; i <= vector.Length - vLen; i += vLen)
            {
                var v = new Vector<float>(vector.Slice(i, vLen)) * vInv;
                v.CopyTo(vector.Slice(i, vLen));
            }
        }

        for (; i < vector.Length; i++)
        {
            vector[i] *= inv;
        }

        return norm;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void AddScaledInPlace(Span<float> dest, ReadOnlySpan<float> src, float scale = 1.0f)
    {
        var n = Math.Min(dest.Length, src.Length);
        var i = 0;
        var vLen = Vector<float>.Count;

        if (Vector.IsHardwareAccelerated && n >= vLen)
        {
            var vScale = new Vector<float>(scale);
            for (; i <= n - vLen; i += vLen)
            {
                var d = new Vector<float>(dest.Slice(i, vLen));
                var s = new Vector<float>(src.Slice(i, vLen));
                (d + s * vScale).CopyTo(dest.Slice(i, vLen));
            }
        }

        for (; i < n; i++)
        {
            dest[i] += src[i] * scale;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static unsafe void AddInt8ScaledInPlace(Span<float> dest, ReadOnlySpan<sbyte> src, float scale)
    {
        if (scale == 0f) return;
        var n = Math.Min(dest.Length, src.Length);
        var i = 0;

        if (Avx2.IsSupported && n >= 8)
        {
            var vScale = Vector256.Create(scale);
            fixed (float* pDest = dest)
            fixed (sbyte* pSrc = src)
            {
                for (; i <= n - 8; i += 8)
                {
                    // Load 8 sbytes -> 8 int32 -> 8 floats
                    var v8 = Sse2.LoadScalarVector128((long*)(pSrc + i)).AsSByte();
                    var v32 = Avx2.ConvertToVector256Int32(v8);
                    var vf = Avx.ConvertToVector256Single(v32);
                    var cur = Avx.LoadVector256(pDest + i);
                    var sum = Avx.Add(cur, Avx.Multiply(vf, vScale));
                    Avx.Store(pDest + i, sum);
                }
            }
        }

        for (; i < n; i++)
        {
            dest[i] += src[i] * scale;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static float QuantizeInt8(ReadOnlySpan<float> src, Span<sbyte> dest)
    {
        var n = Math.Min(src.Length, dest.Length);
        float absMax = 0;

        var i = 0;
        var vLen = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && n >= vLen)
        {
            var vMax = Vector<float>.Zero;
            for (; i <= n - vLen; i += vLen)
            {
                var v = Vector.Abs(new Vector<float>(src.Slice(i, vLen)));
                vMax = Vector.Max(vMax, v);
            }

            for (var k = 0; k < vLen; k++)
            {
                if (vMax[k] > absMax) absMax = vMax[k];
            }
        }

        for (; i < n; i++)
        {
            var a = MathF.Abs(src[i]);
            if (a > absMax) absMax = a;
        }

        if (absMax <= 1e-12f)
        {
            dest[..n].Clear();
            return 0f;
        }

        var scale = absMax / 127.0f;
        var invScale = 127.0f / absMax;

        for (var j = 0; j < n; j++)
        {
            var q = (int)MathF.Round(src[j] * invScale);
            if (q > 127) q = 127;
            else if (q < -127) q = -127;
            dest[j] = (sbyte)q;
        }

        return scale;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static float DotInt8WithFloat(ReadOnlySpan<sbyte> qVec, float qScale, ReadOnlySpan<float> query)
    {
        if (qScale == 0f) return 0f;
        var n = Math.Min(qVec.Length, query.Length);
        float sum = 0f;
        for (var i = 0; i < n; i++)
        {
            sum += qVec[i] * query[i];
        }

        return sum * qScale;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static unsafe float DotInt8(ReadOnlySpan<sbyte> a, float scaleA, ReadOnlySpan<sbyte> b, float scaleB)
    {
        var abScale = scaleA * scaleB;
        if (abScale == 0f) return 0f;

        var n = Math.Min(a.Length, b.Length);
        long total = 0;
        var i = 0;

        if (Avx2.IsSupported && n >= 16)
        {
            var acc = Vector256<int>.Zero;
            fixed (sbyte* pa = a)
            fixed (sbyte* pb = b)
            {
                for (; i <= n - 16; i += 16)
                {
                    var va16 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(pa + i));
                    var vb16 = Avx2.ConvertToVector256Int16(Sse2.LoadVector128(pb + i));
                    var prod = Avx2.MultiplyAddAdjacent(va16, vb16);
                    acc = Avx2.Add(acc, prod);
                }
            }

            total += Vector256.Sum(acc);
        }

        for (; i < n; i++)
        {
            total += a[i] * b[i];
        }

        return total * abScale;
    }

    /// <summary>Sum of the elements, for <see cref="DotInt8Sum"/>'s <c>bSum</c>.</summary>
    internal static int SumInt8(ReadOnlySpan<sbyte> v)
    {
        var s = 0;
        foreach (var x in v) s += x;
        return s;
    }

    /// <summary>
    /// The exact integer dot product of two int8 vectors of length <paramref name="n"/> (what <see cref="DotInt8"/>
    /// multiplies by the scales), so <c>DotInt8Sum(...) * (scaleA * scaleB)</c> is bit for bit <see cref="DotInt8"/>.
    /// <paramref name="bSum"/> must be <see cref="SumInt8"/> of <paramref name="b"/>. With AVX-VNNI it adds
    /// <c>(a XOR 0x80) * b</c> as unsigned times signed bytes (no saturation) and takes away <c>128 * bSum</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static unsafe long DotInt8Sum(sbyte* a, sbyte* b, int n, int bSum)
    {
        long total = 0;
        var i = 0;
        if (AvxVnni.IsSupported && n >= 64)
        {
            var flip = Vector256.Create((byte)0x80);
            var acc0 = Vector256<int>.Zero;
            var acc1 = Vector256<int>.Zero;
            for (; i <= n - 64; i += 64)
            {
                var a0 = Avx.LoadVector256((byte*)(a + i)) ^ flip;
                var a1 = Avx.LoadVector256((byte*)(a + i + 32)) ^ flip;
                acc0 = AvxVnni.MultiplyWideningAndAdd(acc0, a0, Avx.LoadVector256(b + i));
                acc1 = AvxVnni.MultiplyWideningAndAdd(acc1, a1, Avx.LoadVector256(b + i + 32));
            }

            long biased = Vector256.Sum(acc0 + acc1);
            for (; i < n; i++)
            {
                biased += (byte)(a[i] ^ unchecked((sbyte)0x80)) * b[i];
            }

            return biased - 128L * bSum;
        }
        else if (Avx2.IsSupported && n >= 32)
        {
            var acc0 = Vector256<int>.Zero;
            var acc1 = Vector256<int>.Zero;
            for (; i <= n - 32; i += 32)
            {
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(
                    Avx2.ConvertToVector256Int16(Sse2.LoadVector128(a + i)),
                    Avx2.ConvertToVector256Int16(Sse2.LoadVector128(b + i))));
                acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(
                    Avx2.ConvertToVector256Int16(Sse2.LoadVector128(a + i + 16)),
                    Avx2.ConvertToVector256Int16(Sse2.LoadVector128(b + i + 16))));
            }

            total = Vector256.Sum(acc0 + acc1);
        }

        for (; i < n; i++)
        {
            total += a[i] * b[i];
        }

        return total;
    }
}
