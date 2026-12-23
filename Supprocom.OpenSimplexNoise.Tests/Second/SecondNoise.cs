// A noise function for 2, 3 and 4 coordinates, written from DEFINITION.md alone.
// One C# operation per operation of the text, in the text's order and grouping.
// Changed by decision for n = 4 only (message of the coordinating session, 22.12.2026, ahead of the new text):
// NORM is 1/30, and r = value * NORM is capped to -1..1.

using System;

namespace SecondImplementation;

/// <summary>The noise of DEFINITION.md.</summary>
public static class SecondNoise
{
    // ---- Constants, from the hex bits of the definition ----
    internal static readonly double Stretch2 = Bits(0xBFCB0CB174DF99C3);
    internal static readonly double Stretch3 = Bits(0xBFC5555555555555);
    private static readonly double Stretch4 = Bits(0xBFC1B06D1D200925);
    internal static readonly double Squish2 = Bits(0x3FD76CF5D0B0995B);
    internal static readonly double Squish3 = Bits(0x3FD5555555555555);
    private static readonly double Squish4 = Bits(0x3FD3C6EF372FE948);
    internal static readonly double Norm2 = Bits(0x3F95C9882B931057);
    internal static readonly double Norm3 = Bits(0x3F83E22CBCE4A902);
    private static readonly double Norm4 = Bits(0x3FA1111111111111);
    internal static readonly double Two = Bits(0x4000000000000000);
    private static readonly double Limit = Bits(0x412E848000000000);

    private const uint K = 0xD256D193;
    private const uint A0 = 0x243F6A88, B0 = 0x85A308D3;
    private const uint P1 = 0x452821E6, P2 = 0x38D01377;
    private const uint Q1 = 0x13198A2E, Q2 = 0x03707344, Q3 = 0xA4093822, Q4 = 0x299F31D0, Q5 = 0x082EFA98;

    // ---- Offsets ----
    // Which offsets can have attn > 0. Write k = SQUISH, st = STRETCH, t_i = s_i - base_i.
    // STRETCH and SQUISH are inverse to each other: (I + k J)(I + st J) = I, J the matrix of ones,
    // up to the rounding of the constants. So, up to rounding,
    //     x = (I + k J) s,   d0 = (I + k J) t,   d = (I + k J) u   with u = t - o,
    // and therefore u = (I + st J) d, that is u_i = d_i + st * (d_1 + ... + d_n).
    // attn > 0 means |d|^2 < 2. By Cauchy-Schwarz
    //     |u_i| < sqrt(2) * sqrt((1 + st)^2 + (n - 1) st^2),
    // which is 1.155 for n = 2, 1.225 for n = 3 and 1.265 for n = 4.
    // t_i lies in [0, 1), so o_i = t_i - u_i lies in (-1.265, 2.265): o_i is -1, 0, 1 or 2.
    // Rounding: with cell numbers that fit 32 bits, |x_i| and |sum| stay below 2^33, where one rounding
    // is below 1e-6, and the constants' residual k + st + n k st (about 1e-16) times a total below 2^31
    // is below 1e-6 too. The errors of t, d0 and d together stay below 1e-4. The next offsets, -2 and 3,
    // would need |u_i| >= 2, far beyond 1.265 + 1e-4.
    // The definition gets the rule "only offsets with every o_i from -8 to 8 count" (QUESTIONS.md, question 1).
    // -1..2 is the part of -8..8 that can be in reach: by the bound above when nothing wraps, and when a cell
    // number or the total wraps d0 is of the order of 1e8 or more, so no offset of -8..8 is in reach.
    internal const int LowestOffset = -1;
    internal const int HighestOffset = 2;

    /// <summary>The value at a point of 2, 3 or 4 coordinates.</summary>
    /// <exception cref="IndexOutOfRangeException">The call fails, section 5 of the definition.</exception>
    public static double Evaluate(long seed, ReadOnlySpan<double> point) =>
        EvaluateOver(seed, point, LowestOffset, HighestOffset);

    /// <summary>The same with every offset component from <paramref name="lowest"/> to <paramref name="highest"/>.</summary>
    /// <param name="beforeCap">If one long: receives r = value * NORM, when value is not 0.</param>
    /// <param name="inReach">If two long: receives the least and greatest offset component seen with attn &gt; 0.</param>
    internal static double EvaluateOver(
        long seed, ReadOnlySpan<double> point, int lowest, int highest, Span<int> inReach = default,
        Span<double> beforeCap = default)
    {
        int n = point.Length;
        double STRETCH, SQUISH, NORM;
        switch (n)
        {
            case 2: STRETCH = Stretch2; SQUISH = Squish2; NORM = Norm2; break;
            case 3: STRETCH = Stretch3; SQUISH = Squish3; NORM = Norm3; break;
            case 4: STRETCH = Stretch4; SQUISH = Squish4; NORM = Norm4; break;
            default: throw new ArgumentException("2, 3 or 4 coordinates.", nameof(point));
        }

        // ---- 1. The cell ----
        double sum = point[0];
        for (int i = 1; i < n; i++)
        {
            sum = sum + point[i];
        }

        double stretch = sum * STRETCH;

        Span<int> baseCell = stackalloc int[4];
        for (int i = 0; i < n; i++)
        {
            double s = point[i] + stretch;
            baseCell[i] = Floor(s);
        }

        int total = baseCell[0];
        for (int i = 1; i < n; i++)
        {
            total = unchecked(total + baseCell[i]);
        }

        double squish = (double)total * SQUISH;

        Span<double> d0 = stackalloc double[4];
        for (int i = 0; i < n; i++)
        {
            d0[i] = point[i] - ((double)baseCell[i] + squish);
        }

        // ---- 2. The lattice points, in ascending lexicographic order of the offsets ----
        Span<int> o = stackalloc int[4];
        for (int i = 0; i < n; i++)
        {
            o[i] = lowest;
        }

        Span<double> d = stackalloc double[4];
        Span<int> v = stackalloc int[4];
        double value = 0.0;
        bool more = true;
        while (more)
        {
            int S = 0;
            for (int i = 0; i < n; i++)
            {
                S = unchecked(S + o[i]);
            }

            for (int i = 0; i < n; i++)
            {
                double c = (-(double)o[i]) - ((double)S * SQUISH);
                d[i] = d0[i] + c;
            }

            double attn = Two;
            for (int i = 0; i < n; i++)
            {
                attn = attn - d[i] * d[i];
            }

            if (attn > 0)
            {
                for (int i = 0; i < n && !inReach.IsEmpty; i++)
                {
                    inReach[0] = Math.Min(inReach[0], o[i]);
                    inReach[1] = Math.Max(inReach[1], o[i]);
                }

                for (int i = 0; i < n; i++)
                {
                    v[i] = unchecked(baseCell[i] + o[i]);
                }

                ReadOnlySpan<sbyte> g = Gradient(seed, v[..n]);
                double dot = (double)g[0] * d[0];
                for (int i = 1; i < n; i++)
                {
                    dot = dot + (double)g[i] * d[i];
                }

                double a2 = attn * attn;
                double term = (a2 * a2) * dot;
                value = value + term;
            }

            // Next offset: the last component runs fastest, the first slowest.
            more = false;
            for (int i = n - 1; i >= 0; i--)
            {
                if (o[i] < highest)
                {
                    o[i]++;
                    more = true;
                    break;
                }

                o[i] = lowest;
            }
        }

        // ---- The result ----
        if (value != 0)
        {
            double r = value * NORM;
            if (!beforeCap.IsEmpty)
            {
                beforeCap[0] = r;
            }

            return n == 4 ? Cap(r) : r;
        }

        double D = Math.Abs(d0[0]);
        for (int i = 1; i < n; i++)
        {
            D = D + Math.Abs(d0[i]);
        }

        if (D < Limit)
        {
            return 0.0;
        }

        throw new IndexOutOfRangeException();
    }

    /// <summary>The cap of n = 4: above 1 gives 1.0, below -1 gives -1.0, otherwise r.</summary>
    internal static double Cap(double r)
    {
        if (r > 1)
        {
            return 1.0;
        }

        if (r < -1)
        {
            return -1.0;
        }

        return r;
    }

    /// <summary>The floor of section 1.</summary>
    private static int Floor(double s)
    {
        const double TwoTo63 = 9223372036854775808.0;
        long T;
        if (double.IsNaN(s))
        {
            T = 0;
        }
        else if (s >= TwoTo63)
        {
            T = long.MaxValue;
        }
        else if (s <= -TwoTo63)
        {
            T = long.MinValue;
        }
        else
        {
            T = (long)s; // toward zero
        }

        int f = unchecked((int)T);
        return s < (double)f ? unchecked(f - 1) : f;
    }

    // ---- 3. The hash of a lattice point ----
    private static uint Hash(long seed, ReadOnlySpan<int> v)
    {
        uint a = A0;
        uint b = B0;
        foreach (int coordinate in v)
        {
            Round(ref a, ref b, unchecked((uint)coordinate));
        }

        Round(ref a, ref b, P1);
        Round(ref a, ref b, P2);
        a = a ^ unchecked((uint)seed);
        b = b ^ unchecked((uint)(seed >> 32));
        Round(ref a, ref b, Q1);
        Round(ref a, ref b, Q2);
        Round(ref a, ref b, Q3);
        Round(ref a, ref b, Q4);
        Round(ref a, ref b, Q5);
        return a ^ b;
    }

    private static void Round(ref uint a, ref uint b, uint w)
    {
        ulong t = (ulong)(a ^ w) * (ulong)K;
        a = b ^ (uint)(t >> 32); // the old b
        b = unchecked((uint)t);
    }

    // ---- 4. The gradient ----
    private static ReadOnlySpan<sbyte> Gradient(long seed, ReadOnlySpan<int> v)
    {
        int n = v.Length;
        uint h = Hash(seed, v);
        uint count = n == 2 ? 8u : n == 3 ? 24u : 64u;
        uint index = ((h >> 8) * count) >> 24;
        ReadOnlySpan<sbyte> list = n == 2 ? Gradients2 : n == 3 ? Gradients3 : Gradients4;
        return list.Slice((int)index * n, n);
    }

    internal static ReadOnlySpan<sbyte> Gradients2 =>
    [
        5, 2,    2, 5,    -5, 2,    -2, 5,
        5, -2,   2, -5,   -5, -2,   -2, -5,
    ];

    internal static ReadOnlySpan<sbyte> Gradients3 =>
    [
        -11, 4, 4,     -4, 11, 4,     -4, 4, 11,     11, 4, 4,
        4, 11, 4,      4, 4, 11,      -11, -4, 4,    -4, -11, 4,
        -4, -4, 11,    11, -4, 4,     4, -11, 4,     4, -4, 11,
        -11, 4, -4,    -4, 11, -4,    -4, 4, -11,    11, 4, -4,
        4, 11, -4,     4, 4, -11,     -11, -4, -4,   -4, -11, -4,
        -4, -4, -11,   11, -4, -4,    4, -11, -4,    4, -4, -11,
    ];

    private static ReadOnlySpan<sbyte> Gradients4 =>
    [
        3, 1, 1, 1,      1, 3, 1, 1,      1, 1, 3, 1,      1, 1, 1, 3,
        -3, 1, 1, 1,     -1, 3, 1, 1,     -1, 1, 3, 1,     -1, 1, 1, 3,
        3, -1, 1, 1,     1, -3, 1, 1,     1, -1, 3, 1,     1, -1, 1, 3,
        -3, -1, 1, 1,    -1, -3, 1, 1,    -1, -1, 3, 1,    -1, -1, 1, 3,
        3, 1, -1, 1,     1, 3, -1, 1,     1, 1, -3, 1,     1, 1, -1, 3,
        -3, 1, -1, 1,    -1, 3, -1, 1,    -1, 1, -3, 1,    -1, 1, -1, 3,
        3, -1, -1, 1,    1, -3, -1, 1,    1, -1, -3, 1,    1, -1, -1, 3,
        -3, -1, -1, 1,   -1, -3, -1, 1,   -1, -1, -3, 1,   -1, -1, -1, 3,
        3, 1, 1, -1,     1, 3, 1, -1,     1, 1, 3, -1,     1, 1, 1, -3,
        -3, 1, 1, -1,    -1, 3, 1, -1,    -1, 1, 3, -1,    -1, 1, 1, -3,
        3, -1, 1, -1,    1, -3, 1, -1,    1, -1, 3, -1,    1, -1, 1, -3,
        -3, -1, 1, -1,   -1, -3, 1, -1,   -1, -1, 3, -1,   -1, -1, 1, -3,
        3, 1, -1, -1,    1, 3, -1, -1,    1, 1, -3, -1,    1, 1, -1, -3,
        -3, 1, -1, -1,   -1, 3, -1, -1,   -1, 1, -3, -1,   -1, 1, -1, -3,
        3, -1, -1, -1,   1, -3, -1, -1,   1, -1, -3, -1,   1, -1, -1, -3,
        -3, -1, -1, -1,  -1, -3, -1, -1,  -1, -1, -3, -1,  -1, -1, -1, -3,
    ];

    private static double Bits(ulong bits) => BitConverter.UInt64BitsToDouble(bits);

    /// <summary>Throws unless the decimal forms of the definition give the bits of its hex forms.</summary>
    internal static void AssertConstants()
    {
        Same(Stretch2, -0.211324865405187);
        Same(Stretch3, -1.0 / 6.0);
        Same(Stretch4, -0.138196601125011);
        Same(Squish2, 0.366025403784439);
        Same(Squish3, 1.0 / 3.0);
        Same(Squish4, 0.309016994374947);
        Same(Norm2, 1.0 / 47.0);
        Same(Norm3, 1.0 / 103.0);
        Same(Norm4, 1.0 / 30.0);
        Same(Two, 2.0);
        Same(Limit, 1000000.0);

        // Every gradient component is one of these, with the bits of section 4.
        (sbyte Whole, ulong Hex)[] components =
        [
            (-11, 0xC026000000000000), (-5, 0xC014000000000000), (-4, 0xC010000000000000),
            (-3, 0xC008000000000000), (-2, 0xC000000000000000), (-1, 0xBFF0000000000000),
            (1, 0x3FF0000000000000), (2, 0x4000000000000000), (3, 0x4008000000000000),
            (4, 0x4010000000000000), (5, 0x4014000000000000), (11, 0x4026000000000000),
        ];
        foreach ((sbyte whole, ulong hex) in components)
        {
            Same(Bits(hex), (double)whole);
        }

        CheckList(Gradients2, 2, 8, components);
        CheckList(Gradients3, 3, 24, components);
        CheckList(Gradients4, 4, 64, components);

        static void CheckList(ReadOnlySpan<sbyte> list, int n, int count, (sbyte Whole, ulong Hex)[] known)
        {
            if (list.Length != n * count)
            {
                throw new InvalidOperationException("A gradient list has the wrong length.");
            }

            foreach (sbyte component in list)
            {
                if (!Array.Exists(known, k => k.Whole == component))
                {
                    throw new InvalidOperationException("A gradient component is not in the list of section 4.");
                }
            }
        }

        static void Same(double fromHex, double fromDecimal)
        {
            if (BitConverter.DoubleToInt64Bits(fromHex) != BitConverter.DoubleToInt64Bits(fromDecimal))
            {
                throw new InvalidOperationException($"Bits differ for {fromDecimal:R}.");
            }
        }
    }
}
