using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    // Four points at a time in 4D. Four points of one cell, which neighbouring points often are, take the points of their
    // boxes together, one after the other, with the cell's numbers. Points of different cells take each its own points in
    // reach, one in each lane.

    /// <summary>Number of unique real 4D lattice points in the non-corner lists (entry 72 is +Infinity padding).</summary>
    // UGG override: UGG7001
    // Why: SpanUniqueConstants4D holds this many real points followed by the +Infinity padding entry.
    private const int UniquePoints4D = 72;

    /// <summary>Number of entries in each padded 4D list.</summary>
    // UGG override: UGG7001
    // Why: Every list in SpanListEntries4D is padded to this table width.
    private const int ListWidth4D = 16;

    /// <summary>Number of entries in a short 4D list.</summary>
    // UGG override: UGG7001
    // Why: The shorter lists in SpanListEntries4D have this many real entries before padding.
    private const int ShortList4D = 13;

    /// <summary>Bit count of a 64-bit mask word.</summary>
    private const int BitsPerWord = sizeof(ulong) * 8;

    /// <summary>Empty bitmask sentinel.</summary>
    private const ulong NoBits = 0;

    private static void Points4D(long seed, ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, ReadOnlySpan<double> w, Span<double> destination)
    {
        if (Avx2.IsSupported)
        {
            Many4D(seed, x, y, z, w, destination);
            return;
        }

        Many4D128(seed, x, y, z, w, destination);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Many4D(long seed, ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, ReadOnlySpan<double> w, Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int at = 0;
        ref double px = ref MemoryMarshal.GetReference(x);
        ref double py = ref MemoryMarshal.GetReference(y);
        ref double pz = ref MemoryMarshal.GetReference(z);
        ref double pw = ref MemoryMarshal.GetReference(w);
        ref double po = ref MemoryMarshal.GetReference(destination);
        ref ushort pick = ref MemoryMarshal.GetReference(SpanPick4D);
        ref byte entries = ref MemoryMarshal.GetReference(SpanListEntries4D);
        ref ulong constants = ref MemoryMarshal.GetReference(SpanUniqueConstants4D);
        ref uint offsets = ref MemoryMarshal.GetReference(SpanUniqueOffsets4D);
        var last = new LastGroup4D { ListIndex = -1 };
        Span<CellCache4D> cache = stackalloc CellCache4D[SpanCacheSlots];
        bool hasCache = false;
        for (; at <= destination.Length - width;)
        {
            var vx = Vector256.LoadUnsafe(ref px, (nuint)at);
            var vy = Vector256.LoadUnsafe(ref py, (nuint)at);
            var vz = Vector256.LoadUnsafe(ref pz, (nuint)at);
            var vw = Vector256.LoadUnsafe(ref pw, (nuint)at);
            at = EvaluateQuad4D(seed, vx, vy, vz, vw, ref px, ref py, ref pz, ref pw, ref pick, ref entries, ref constants, ref offsets, ref last, cache, ref hasCache, ref po, at, destination);
        }

        for (; at < destination.Length; at++)
        {
            destination[at] = Noise(seed, x[at], y[at], z[at], w[at]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EvaluateQuad4D(
        long seed,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        ref double px,
        ref double py,
        ref double pz,
        ref double pw,
        ref ushort pick,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        ref LastGroup4D last,
        Span<CellCache4D> cache,
        ref bool hasCache,
        ref double po,
        int at,
        Span<double> destination)
    {
        int width = Vector256<double>.Count;
        Vector256<double> st = (x + y + z + w) * Vector256.Create(STRETCH_4D);
        Vector256<double> xs = x + st;
        Vector256<double> ys = y + st;
        Vector256<double> zs = z + st;
        Vector256<double> ws = w + st;
        var cx = Vector256.Floor(xs);
        var cy = Vector256.Floor(ys);
        var cz = Vector256.Floor(zs);
        var cw = Vector256.Floor(ws);
        Vector256<double> fx = xs - cx;
        Vector256<double> fy = ys - cy;
        Vector256<double> fz = zs - cz;
        Vector256<double> fw = ws - cw;
        var half = Vector256.Create(0.5);
        var zone = Vector256.Create(CornerZone2D);
        uint taken = Vector256.LessThan(Vector256.Abs(cx) + Vector256.Abs(cy) + Vector256.Abs(cz) + Vector256.Abs(cw), Vector256.Create(IndexLimit)).ExtractMostSignificantBits();
        uint corner = (Vector256.GreaterThan(Vector256.Abs(fx - half), zone) &
            Vector256.GreaterThan(Vector256.Abs(fy - half), zone) &
            Vector256.GreaterThan(Vector256.Abs(fz - half), zone) &
            Vector256.GreaterThan(Vector256.Abs(fw - half), zone)).ExtractMostSignificantBits();
        if (taken == AllFourLanes && corner == uint.MinValue)
        {
            Vector256<ulong> key = Key4D(fx, fy, fz, fw);
            Vector128<ulong> keyLow = key.GetLower();
            Vector128<ulong> keyHigh = key.GetUpper();
            int l0 = Unsafe.Add(ref pick, (nuint)keyLow.ToScalar());
            int l1 = Unsafe.Add(ref pick, (nuint)keyLow.GetElement(1));
            int l2 = Unsafe.Add(ref pick, (nuint)keyHigh.ToScalar());
            int l3 = Unsafe.Add(ref pick, (nuint)keyHigh.GetElement(1));
            Vector256<double> sq = (cx + cy + cz + cw) * Vector256.Create(SQUISH_4D);
            Vector256<double> d0 = x - (cx + sq);
            Vector256<double> d1 = y - (cy + sq);
            Vector256<double> d2 = z - (cz + sq);
            Vector256<double> d3 = w - (cw + sq);
            if (!hasCache && (Vector256.Equals(cx, Vector256.Create(cx.ToScalar())) & Vector256.Equals(cy, Vector256.Create(cy.ToScalar())) & Vector256.Equals(cz, Vector256.Create(cz.ToScalar())) & Vector256.Equals(cw, Vector256.Create(cw.ToScalar()))).ExtractMostSignificantBits() != AllFourLanes)
            {
                return RunScattered4D(seed, ref px, ref py, ref pz, ref pw, ref po, ref pick, ref entries, ref constants, ref offsets, at, destination);
            }

            Vector256<double> value = DispatchQuad4D(seed, d0, d1, d2, d3, cx, cy, cz, cw, l0, l1, l2, l3, ref entries, ref constants, ref offsets, ref last, cache, ref hasCache);
            if (Vector256.Equals(value, Vector256<double>.Zero) == Vector256<double>.Zero)
            {
                Vector256.MaxNative(Vector256.MinNative(value * Vector256.Create(NORM_4D), Vector256.Create(1.0)), Vector256.Create(-1.0)).StoreUnsafe(ref po, (nuint)at);
            }
            else
            {
                SinglyAt4D(seed, ref px, ref py, ref pz, ref pw, destination.Slice(at, width), at);
            }
        }
        else
        {
            SinglyAt4D(seed, ref px, ref py, ref pz, ref pw, destination.Slice(at, width), at);
        }

        return at + width;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int RunScattered4D(
        long seed,
        ref double px,
        ref double py,
        ref double pz,
        ref double pw,
        ref double po,
        ref ushort pick,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        int at,
        Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int end = destination.Length - width;
        var half = Vector256.Create(0.5);
        var zone = Vector256.Create(CornerZone2D);
        var limit = Vector256.Create(IndexLimit);
        bool keepGoing = true;
        while (keepGoing && at <= end)
        {
            var x = Vector256.LoadUnsafe(ref px, (nuint)at);
            var y = Vector256.LoadUnsafe(ref py, (nuint)at);
            var z = Vector256.LoadUnsafe(ref pz, (nuint)at);
            var w = Vector256.LoadUnsafe(ref pw, (nuint)at);
            Vector256<double> st = (x + y + z + w) * Vector256.Create(STRETCH_4D);
            Vector256<double> xs = x + st;
            Vector256<double> ys = y + st;
            Vector256<double> zs = z + st;
            Vector256<double> ws = w + st;
            var cx = Vector256.Floor(xs);
            var cy = Vector256.Floor(ys);
            var cz = Vector256.Floor(zs);
            var cw = Vector256.Floor(ws);
            Vector256<double> fx = xs - cx;
            Vector256<double> fy = ys - cy;
            Vector256<double> fz = zs - cz;
            Vector256<double> fw = ws - cw;
            uint taken = Vector256.LessThan(Vector256.Abs(cx) + Vector256.Abs(cy) + Vector256.Abs(cz) + Vector256.Abs(cw), limit).ExtractMostSignificantBits();
            uint corner = (Vector256.GreaterThan(Vector256.Abs(fx - half), zone) &
                Vector256.GreaterThan(Vector256.Abs(fy - half), zone) &
                Vector256.GreaterThan(Vector256.Abs(fz - half), zone) &
                Vector256.GreaterThan(Vector256.Abs(fw - half), zone)).ExtractMostSignificantBits();
            if (taken == AllFourLanes && corner == uint.MinValue)
            {
                if ((Vector256.Equals(cx, Vector256.Create(cx.ToScalar())) & Vector256.Equals(cy, Vector256.Create(cy.ToScalar())) & Vector256.Equals(cz, Vector256.Create(cz.ToScalar())) & Vector256.Equals(cw, Vector256.Create(cw.ToScalar()))).ExtractMostSignificantBits() == AllFourLanes)
                {
                    keepGoing = false;
                }
                else
                {
                    EvalScatteredQuad4D(seed, x, y, z, w, cx, cy, cz, cw, fx, fy, fz, fw, ref px, ref py, ref pz, ref pw, ref pick, ref entries, ref constants, ref offsets, ref po, at, destination);
                    at += width;
                }
            }
            else
            {
                SinglyAt4D(seed, ref px, ref py, ref pz, ref pw, destination.Slice(at, width), at);
                at += width;
            }
        }

        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EvalScatteredQuad4D(
        long seed,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> cz,
        Vector256<double> cw,
        Vector256<double> fx,
        Vector256<double> fy,
        Vector256<double> fz,
        Vector256<double> fw,
        ref double px,
        ref double py,
        ref double pz,
        ref double pw,
        ref ushort pick,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        ref double po,
        int at,
        Span<double> destination)
    {
        Vector256<ulong> key = Key4D(fx, fy, fz, fw);
        Vector128<ulong> keyLow = key.GetLower();
        Vector128<ulong> keyHigh = key.GetUpper();
        int r0 = Unsafe.Add(ref pick, (nuint)keyLow.ToScalar()) << 4;
        int r1 = Unsafe.Add(ref pick, (nuint)keyLow.GetElement(1)) << 4;
        int r2 = Unsafe.Add(ref pick, (nuint)keyHigh.ToScalar()) << 4;
        int r3 = Unsafe.Add(ref pick, (nuint)keyHigh.GetElement(1)) << 4;
        Vector256<double> sq = (cx + cy + cz + cw) * Vector256.Create(SQUISH_4D);
        Vector256<double> d0 = x - (cx + sq);
        Vector256<double> d1 = y - (cy + sq);
        Vector256<double> d2 = z - (cz + sq);
        Vector256<double> d3 = w - (cw + sq);
        var bias = Vector256.Create(IntegerBits - 1.0);
        Vector256<ulong> wx = (cx + bias).AsUInt64();
        Vector256<ulong> wy = (cy + bias).AsUInt64();
        Vector256<ulong> wz = (cz + bias).AsUInt64();
        Vector256<ulong> ww = (cw + bias).AsUInt64();
        Vector256<double> value = ScatteredTerms4D(seed, d0, d1, d2, d3, wx, wy, wz, ww, r0, r1, r2, r3, ref entries, ref constants, ref offsets);
        if (Vector256.Equals(value, Vector256<double>.Zero) == Vector256<double>.Zero)
        {
            Vector256.MaxNative(Vector256.MinNative(value * Vector256.Create(NORM_4D), Vector256.Create(1.0)), Vector256.Create(-1.0)).StoreUnsafe(ref po, (nuint)at);
        }
        else
        {
            SinglyAt4D(seed, ref px, ref py, ref pz, ref pw, destination.Slice(at, Vector256<double>.Count), at);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> DispatchQuad4D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> cz,
        Vector256<double> cw,
        int l0,
        int l1,
        int l2,
        int l3,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        ref LastGroup4D last,
        Span<CellCache4D> cache,
        ref bool hasCache)
    {
        bool oneList = ((l0 ^ l1) | (l0 ^ l2) | (l0 ^ l3)) == 0;
        if (oneList && l0 == last.ListIndex && (Vector256.Equals(cx, last.CellX) & Vector256.Equals(cy, last.CellY) & Vector256.Equals(cz, last.CellZ) & Vector256.Equals(cw, last.CellW)).ExtractMostSignificantBits() == AllFourLanes)
        {
            return EvalCachedGroup4D(d0, d1, d2, d3, ref last);
        }

        double cx0 = cx.ToScalar();
        double cy0 = cy.ToScalar();
        double cz0 = cz.ToScalar();
        double cw0 = cw.ToScalar();
        return (Vector256.Equals(cx, Vector256.Create(cx0)) & Vector256.Equals(cy, Vector256.Create(cy0)) & Vector256.Equals(cz, Vector256.Create(cz0)) & Vector256.Equals(cw, Vector256.Create(cw0))).ExtractMostSignificantBits() == AllFourLanes
            ? EvalOneCell4D(seed, d0, d1, d2, d3, cx0, cy0, cz0, cw0, l0, l1, l2, l3, oneList, ref last, cache, ref hasCache)
            : EvalOther4D(seed, d0, d1, d2, d3, cx, cy, cz, cw, l0, l1, l2, l3, ref entries, ref constants, ref offsets, cache, hasCache);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector256<double> EvalOneCell4D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        double cx0,
        double cy0,
        double cz0,
        double cw0,
        int l0,
        int l1,
        int l2,
        int l3,
        bool oneList,
        ref LastGroup4D last,
        Span<CellCache4D> cache,
        ref bool hasCache)
    {
        return oneList
            ? EvalOneCellSameList4D(seed, d0, d1, d2, d3, cx0, cy0, cz0, cw0, l0, ref last, cache, ref hasCache)
            : EvalOneCellMixed4D(seed, d0, d1, d2, d3, cx0, cy0, cz0, cw0, l0, l1, l2, l3, cache, ref hasCache);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalOther4D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> cz,
        Vector256<double> cw,
        int l0,
        int l1,
        int l2,
        int l3,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        Span<CellCache4D> cache,
        bool hasCache)
    {
        return hasCache
            ? EvalCachedOrBlock4D(seed, d0, d1, d2, d3, cx, cy, cz, cw, l0, l1, l2, l3, ref entries, ref constants, ref offsets, cache)
            : EvalBlockQuad4D(seed, d0, d1, d2, d3, cx, cy, cz, cw, l0, l1, l2, l3, ref entries, ref constants, ref offsets);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector256<double> EvalBlockQuad4D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> cz,
        Vector256<double> cw,
        int l0,
        int l1,
        int l2,
        int l3,
        ref byte entries,
        ref ulong constants,
        ref uint offsets)
    {
        var bias = Vector256.Create(IntegerBits - 1.0);
        Vector256<ulong> wx = (cx + bias).AsUInt64();
        Vector256<ulong> wy = (cy + bias).AsUInt64();
        Vector256<ulong> wz = (cz + bias).AsUInt64();
        Vector256<ulong> ww = (cw + bias).AsUInt64();
        return ScatteredTerms4D(seed, d0, d1, d2, d3, wx, wy, wz, ww, l0 << 4, l1 << 4, l2 << 4, l3 << 4, ref entries, ref constants, ref offsets);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> ScatteredTerms4D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        Vector256<ulong> wx,
        Vector256<ulong> wy,
        Vector256<ulong> wz,
        Vector256<ulong> ww,
        int r0,
        int r1,
        int r2,
        int r3,
        ref byte entries,
        ref ulong constants,
        ref uint offsets)
    {
        Vector256<double> value = Vector256<double>.Zero;
        int blockStep = Vector256<double>.Count;
        int lastBlock = ListWidth4D - blockStep;
        for (int e = 0; e < lastBlock; e += blockStep)
        {
            Block4D(seed, d0, d1, d2, d3, wx, wy, wz, ww, r0 + e, r1 + e, r2 + e, r3 + e, ref entries, ref constants, ref offsets, ref value);
        }

        int check0 = r0 + ShortList4D;
        int check1 = r1 + ShortList4D;
        int check2 = r2 + ShortList4D;
        int check3 = r3 + ShortList4D;
        if ((Unsafe.Add(ref entries, check0) & Unsafe.Add(ref entries, check1) & Unsafe.Add(ref entries, check2) & Unsafe.Add(ref entries, check3)) == UniquePoints4D)
        {
            value += SingleEntry4D(seed, d0, d1, d2, d3, wx, wy, wz, ww, r0 + lastBlock, r1 + lastBlock, r2 + lastBlock, r3 + lastBlock, ref entries, ref constants, ref offsets);
        }
        else
        {
            Block4D(seed, d0, d1, d2, d3, wx, wy, wz, ww, r0 + lastBlock, r1 + lastBlock, r2 + lastBlock, r3 + lastBlock, ref entries, ref constants, ref offsets, ref value);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalCachedGroup4D(Vector256<double> d0, Vector256<double> d1, Vector256<double> d2, Vector256<double> d3, ref LastGroup4D last)
    {
        Vector256<double> value = Vector256<double>.Zero;
        int count = last.Count;
        for (int e = 0; e < count; e++)
        {
            ref readonly ReadyEntry4D entry = ref last.Entries[e];
            value += Term4DReady(
                d0 + Vector256.Create(entry.Cx),
                d1 + Vector256.Create(entry.Cy),
                d2 + Vector256.Create(entry.Cz),
                d3 + Vector256.Create(entry.Cw),
                Vector256.Create(entry.Gx),
                Vector256.Create(entry.Gy),
                Vector256.Create(entry.Gz),
                Vector256.Create(entry.Gw));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Term4DReady(
        Vector256<double> dx,
        Vector256<double> dy,
        Vector256<double> dz,
        Vector256<double> dw,
        Vector256<double> gx,
        Vector256<double> gy,
        Vector256<double> gz,
        Vector256<double> gw)
    {
        Vector256<double> at = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
        var inReach = Vector256.GreaterThan(at, Vector256<double>.Zero);
        at *= at;
        at *= at;
        return inReach & (at * ((gx * dx) + (gy * dy) + (gz * dz) + (gw * dw)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ref CellCache4D LookupCell4D(double cx0, double cy0, double cz0, double cw0, Span<CellCache4D> cache, ref bool hasCache)
    {
        if (!hasCache)
        {
            for (int i = 0; i < cache.Length; i++)
            {
                cache[i].X = int.MinValue;
            }

            hasCache = true;
        }

        int ix = (int)cx0;
        int iy = (int)cy0;
        int iz = (int)cz0;
        int iw = (int)cw0;
        ref CellCache4D slot = ref cache[unchecked((ix * 5) + iy + (iz * 23) + (iw * 47)) & SpanCacheMask];
        if (slot.X != ix || slot.Y != iy || slot.Z != iz || slot.W != iw)
        {
            slot.X = ix;
            slot.Y = iy;
            slot.Z = iz;
            slot.W = iw;
            Vector128<byte>.Zero.StoreUnsafe(ref slot.Numbers[0]);
            Vector128<byte>.Zero.StoreUnsafe(ref slot.Numbers[16]);
            Vector128<byte>.Zero.StoreUnsafe(ref slot.Numbers[32]);
            Vector128<byte>.Zero.StoreUnsafe(ref slot.Numbers[48]);
            Vector128<byte>.Zero.StoreUnsafe(ref slot.Numbers[64]);
        }

        return ref slot;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LearnMissing4D(long seed, int ix, int iy, int iz, int iw, ulong missingLow, uint missingHigh, Span<byte> numbers)
    {
        ReadOnlySpan<uint> offsets = SpanUniqueOffsets4D;
        var baseX = Vector256.Create(unchecked((ulong)(uint)(ix - 1)));
        var baseY = Vector256.Create(unchecked((ulong)(uint)(iy - 1)));
        var baseZ = Vector256.Create(unchecked((ulong)(uint)(iz - 1)));
        var baseW = Vector256.Create(unchecked((ulong)(uint)(iw - 1)));
        Span<int> ids = stackalloc int[Vector256<ulong>.Count];
        while (missingLow != NoBits || missingHigh != uint.MinValue)
        {
            int count = PackMissing4D(ref missingLow, ref missingHigh, offsets, ids, out Vector256<ulong> ox, out Vector256<ulong> oy, out Vector256<ulong> oz, out Vector256<ulong> ow);
            Vector256<ulong> a = (baseX + ox) ^ Vector256.Create((ulong)HashStartA);
            var b = Vector256.Create((ulong)HashStartB);
            StepPreXor(ref a, ref b, baseY + oy);
            StepPreXor(ref a, ref b, baseZ + oz);
            StepPreXor(ref a, ref b, baseW + ow);
            Vector256<ulong> hash = Finish1PreXor(seed, a, b);
            for (int lane = 0; lane < count; lane++)
            {
                numbers[ids[lane]] = (byte)(((uint)hash[lane] >> 26) + 1);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PackMissing4D(
        ref ulong missingLow,
        ref uint missingHigh,
        ReadOnlySpan<uint> offsets,
        Span<int> ids,
        out Vector256<ulong> ox,
        out Vector256<ulong> oy,
        out Vector256<ulong> oz,
        out Vector256<ulong> ow)
    {
        int count = 0;
        ox = Vector256<ulong>.Zero;
        oy = Vector256<ulong>.Zero;
        oz = Vector256<ulong>.Zero;
        ow = Vector256<ulong>.Zero;
        while (count < Vector256<ulong>.Count && (missingLow != NoBits || missingHigh != uint.MinValue))
        {
            int pid;
            if (missingLow != NoBits)
            {
                pid = BitOperations.TrailingZeroCount(missingLow);
                missingLow &= missingLow - 1;
            }
            else
            {
                pid = BitsPerWord + BitOperations.TrailingZeroCount(missingHigh);
                missingHigh &= missingHigh - 1;
            }

            ids[count] = pid;
            uint packed = offsets[pid];
            ox = ox.WithElement(count, packed & 0xFFu);
            oy = oy.WithElement(count, (packed >> 8) & 0xFFu);
            oz = oz.WithElement(count, (packed >> 16) & 0xFFu);
            ow = ow.WithElement(count, packed >> 24);
            count++;
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MarkMissing4D(int pid, ReadOnlySpan<byte> numbers, ref ulong low, ref uint high)
    {
        if (pid < UniquePoints4D && numbers[pid] == Unknown)
        {
            if (pid < BitsPerWord)
            {
                low |= 1UL << pid;
            }
            else
            {
                high |= 1u << (pid - BitsPerWord);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector256<double> EvalOneCellSameList4D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        double cx0,
        double cy0,
        double cz0,
        double cw0,
        int listIndex,
        ref LastGroup4D last,
        Span<CellCache4D> cache,
        ref bool hasCache)
    {
        ref CellCache4D slot = ref LookupCell4D(cx0, cy0, cz0, cw0, cache, ref hasCache);
        Span<byte> numbers = slot.Numbers;
        ReadOnlySpan<byte> list = SpanListEntries4D.Slice(listIndex << 4, ListWidth4D);
        int count = list[ShortList4D] == UniquePoints4D ? ShortList4D : ListWidth4D;
        ulong low = 0;
        uint high = 0;
        for (int e = 0; e < count; e++)
        {
            MarkMissing4D(list[e], numbers, ref low, ref high);
        }

        if (low != NoBits || high != uint.MinValue)
        {
            LearnMissing4D(seed, slot.X, slot.Y, slot.Z, slot.W, low, high, numbers);
        }

        ReadOnlySpan<ulong> constants = SpanUniqueConstants4D;
        ReadOnlySpan<double> gradients = Gradients4D;
        last.CellX = Vector256.Create(cx0);
        last.CellY = Vector256.Create(cy0);
        last.CellZ = Vector256.Create(cz0);
        last.CellW = Vector256.Create(cw0);
        last.ListIndex = listIndex;
        last.Count = count;
        for (int e = 0; e < count; e++)
        {
            int pid = list[e];
            int cAt = pid << 2;
            int gAt = (numbers[pid] - 1) * Components4D;
            last.Entries[e] = new ReadyEntry4D
            {
                Cx = BitConverter.UInt64BitsToDouble(constants[cAt]),
                Cy = BitConverter.UInt64BitsToDouble(constants[cAt + 1]),
                Cz = BitConverter.UInt64BitsToDouble(constants[cAt + 2]),
                Cw = BitConverter.UInt64BitsToDouble(constants[cAt + 3]),
                Gx = gradients[gAt],
                Gy = gradients[gAt + 1],
                Gz = gradients[gAt + 2],
                Gw = gradients[gAt + 3],
            };
        }

        return EvalCachedGroup4D(d0, d1, d2, d3, ref last);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector256<double> EvalOneCellMixed4D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        double cx0,
        double cy0,
        double cz0,
        double cw0,
        int l0,
        int l1,
        int l2,
        int l3,
        Span<CellCache4D> cache,
        ref bool hasCache)
    {
        ref CellCache4D slot = ref LookupCell4D(cx0, cy0, cz0, cw0, cache, ref hasCache);
        Span<byte> numbers = slot.Numbers;
        ReadOnlySpan<byte> p0 = SpanListEntries4D.Slice(l0 << 4, ListWidth4D);
        ReadOnlySpan<byte> p1 = SpanListEntries4D.Slice(l1 << 4, ListWidth4D);
        ReadOnlySpan<byte> p2 = SpanListEntries4D.Slice(l2 << 4, ListWidth4D);
        ReadOnlySpan<byte> p3 = SpanListEntries4D.Slice(l3 << 4, ListWidth4D);
        ulong low = 0;
        uint high = 0;
        for (int e = 0; e < ListWidth4D; e++)
        {
            MarkMissing4D(p0[e], numbers, ref low, ref high);
            MarkMissing4D(p1[e], numbers, ref low, ref high);
            MarkMissing4D(p2[e], numbers, ref low, ref high);
            MarkMissing4D(p3[e], numbers, ref low, ref high);
        }

        if (low != NoBits || high != uint.MinValue)
        {
            LearnMissing4D(seed, slot.X, slot.Y, slot.Z, slot.W, low, high, numbers);
        }

        return EvalFromNumbers4D(d0, d1, d2, d3, p0, p1, p2, p3, numbers, numbers, numbers, numbers);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector256<double> EvalCachedOrBlock4D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> cz,
        Vector256<double> cw,
        int l0,
        int l1,
        int l2,
        int l3,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        Span<CellCache4D> cache)
    {
        Vector128<int> ix = Avx.ConvertToVector128Int32WithTruncation(cx);
        Vector128<int> iy = Avx.ConvertToVector128Int32WithTruncation(cy);
        Vector128<int> iz = Avx.ConvertToVector128Int32WithTruncation(cz);
        Vector128<int> iw = Avx.ConvertToVector128Int32WithTruncation(cw);
        int x0 = ix.ToScalar();
        int y0 = iy.ToScalar();
        int z0 = iz.ToScalar();
        int w0 = iw.ToScalar();
        int x1 = ix.GetElement(1);
        int y1 = iy.GetElement(1);
        int z1 = iz.GetElement(1);
        int w1 = iw.GetElement(1);
        int x2 = ix.GetElement(2);
        int y2 = iy.GetElement(2);
        int z2 = iz.GetElement(2);
        int w2 = iw.GetElement(2);
        int x3 = ix.GetElement(3);
        int y3 = iy.GetElement(3);
        int z3 = iz.GetElement(3);
        int w3 = iw.GetElement(3);
        ref CellCache4D c0 = ref cache[unchecked((x0 * 5) + y0 + (z0 * 23) + (w0 * 47)) & SpanCacheMask];
        ref CellCache4D c1 = ref cache[unchecked((x1 * 5) + y1 + (z1 * 23) + (w1 * 47)) & SpanCacheMask];
        ref CellCache4D c2 = ref cache[unchecked((x2 * 5) + y2 + (z2 * 23) + (w2 * 47)) & SpanCacheMask];
        ref CellCache4D c3 = ref cache[unchecked((x3 * 5) + y3 + (z3 * 23) + (w3 * 47)) & SpanCacheMask];
        bool tagsMatch = c0.X == x0 && c0.Y == y0 && c0.Z == z0 && c0.W == w0 &&
            c1.X == x1 && c1.Y == y1 && c1.Z == z1 && c1.W == w1 &&
            c2.X == x2 && c2.Y == y2 && c2.Z == z2 && c2.W == w2 &&
            c3.X == x3 && c3.Y == y3 && c3.Z == z3 && c3.W == w3;
        return tagsMatch && AllKnown4D(l0, l1, l2, l3, c0.Numbers, c1.Numbers, c2.Numbers, c3.Numbers)
            ? EvalFromNumbers4D(
                d0,
                d1,
                d2,
                d3,
                SpanListEntries4D.Slice(l0 << 4, ListWidth4D),
                SpanListEntries4D.Slice(l1 << 4, ListWidth4D),
                SpanListEntries4D.Slice(l2 << 4, ListWidth4D),
                SpanListEntries4D.Slice(l3 << 4, ListWidth4D),
                c0.Numbers,
                c1.Numbers,
                c2.Numbers,
                c3.Numbers)
            : EvalBlockQuad4D(seed, d0, d1, d2, d3, cx, cy, cz, cw, l0, l1, l2, l3, ref entries, ref constants, ref offsets);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AllKnown4D(int l0, int l1, int l2, int l3, ReadOnlySpan<byte> n0, ReadOnlySpan<byte> n1, ReadOnlySpan<byte> n2, ReadOnlySpan<byte> n3)
    {
        ReadOnlySpan<byte> p0 = SpanListEntries4D.Slice(l0 << 4, ListWidth4D);
        ReadOnlySpan<byte> p1 = SpanListEntries4D.Slice(l1 << 4, ListWidth4D);
        ReadOnlySpan<byte> p2 = SpanListEntries4D.Slice(l2 << 4, ListWidth4D);
        ReadOnlySpan<byte> p3 = SpanListEntries4D.Slice(l3 << 4, ListWidth4D);
        bool allKnown = true;
        for (int e = 0; e < ListWidth4D; e++)
        {
            allKnown &= (p0[e] == UniquePoints4D || n0[p0[e]] != Unknown) &&
                (p1[e] == UniquePoints4D || n1[p1[e]] != Unknown) &&
                (p2[e] == UniquePoints4D || n2[p2[e]] != Unknown) &&
                (p3[e] == UniquePoints4D || n3[p3[e]] != Unknown);
        }

        return allKnown;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalFromNumbers4D(
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        ReadOnlySpan<byte> p0,
        ReadOnlySpan<byte> p1,
        ReadOnlySpan<byte> p2,
        ReadOnlySpan<byte> p3,
        ReadOnlySpan<byte> n0,
        ReadOnlySpan<byte> n1,
        ReadOnlySpan<byte> n2,
        ReadOnlySpan<byte> n3)
    {
        ref ulong constants = ref MemoryMarshal.GetReference(SpanUniqueConstants4D);
        ReadOnlySpan<double> gradients = Gradients4D;
        Vector256<double> value = Vector256<double>.Zero;
        for (int e = 0; e < ListWidth4D; e++)
        {
            int q0 = p0[e];
            int q1 = p1[e];
            int q2 = p2[e];
            int q3 = p3[e];
            Transpose(ref constants, q0 << 2, q1 << 2, q2 << 2, q3 << 2, out Vector256<double> c0, out Vector256<double> c1, out Vector256<double> c2, out Vector256<double> c3);
            int g0 = (q0 < UniquePoints4D ? n0[q0] - 1 : 0) * Components4D;
            int g1 = (q1 < UniquePoints4D ? n1[q1] - 1 : 0) * Components4D;
            int g2 = (q2 < UniquePoints4D ? n2[q2] - 1 : 0) * Components4D;
            int g3 = (q3 < UniquePoints4D ? n3[q3] - 1 : 0) * Components4D;
            var gx = Vector256.Create(gradients[g0], gradients[g1], gradients[g2], gradients[g3]);
            var gy = Vector256.Create(gradients[g0 + 1], gradients[g1 + 1], gradients[g2 + 1], gradients[g3 + 1]);
            var gz = Vector256.Create(gradients[g0 + 2], gradients[g1 + 2], gradients[g2 + 2], gradients[g3 + 2]);
            var gw = Vector256.Create(gradients[g0 + 3], gradients[g1 + 3], gradients[g2 + 3], gradients[g3 + 3]);
            value += Term4DReady(d0 + c0, d1 + c1, d2 + c2, d3 + c3, gx, gy, gz, gw);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Key4D(Vector256<double> fx, Vector256<double> fy, Vector256<double> fz, Vector256<double> fw)
    {
        Vector256<double> q = fx + fy + fz + fw;
        var m = Vector256.Floor(q);
        Vector256<double> f4 = m + Vector256.Create(1.0) - q;
        Vector256<ulong> key = (Vector256.GreaterThan(fx, fy).AsUInt64() & Vector256.Create(1UL)) |
            (Vector256.GreaterThan(fy, fz).AsUInt64() & Vector256.Create(2UL)) |
            (Vector256.GreaterThan(fz, fw).AsUInt64() & Vector256.Create(4UL)) |
            (Vector256.GreaterThan(fw, fx).AsUInt64() & Vector256.Create(8UL)) |
            (Vector256.GreaterThan(fx, fz).AsUInt64() & Vector256.Create(16UL)) |
            (Vector256.GreaterThan(fy, fw).AsUInt64() & Vector256.Create(32UL)) |
            (Vector256.GreaterThan(fx, f4).AsUInt64() & Vector256.Create(64UL)) |
            (Vector256.GreaterThan(fy, f4).AsUInt64() & Vector256.Create(128UL)) |
            (Vector256.GreaterThan(fz, f4).AsUInt64() & Vector256.Create(256UL)) |
            (Vector256.GreaterThan(fw, f4).AsUInt64() & Vector256.Create(512UL));
        return key + ((Bits(m) & Vector256.Create(3UL)) << 10);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> LoadPackedOffsets4D(int l0, int l1, int l2, int l3, ref byte entries, ref uint offsets)
    {
        var packed = Vector128.Create(
            Unsafe.Add(ref offsets, Unsafe.Add(ref entries, l0)),
            Unsafe.Add(ref offsets, Unsafe.Add(ref entries, l1)),
            Unsafe.Add(ref offsets, Unsafe.Add(ref entries, l2)),
            Unsafe.Add(ref offsets, Unsafe.Add(ref entries, l3)));
        return Vector256.Create(packed, packed).AsByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalEntry4D(
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        int l0,
        int l1,
        int l2,
        int l3,
        ref byte entries,
        ref ulong constants,
        Vector256<ulong> hash)
    {
        int p0 = Unsafe.Add(ref entries, l0);
        int p1 = Unsafe.Add(ref entries, l1);
        int p2 = Unsafe.Add(ref entries, l2);
        int p3 = Unsafe.Add(ref entries, l3);
        Transpose(ref constants, p0 << 2, p1 << 2, p2 << 2, p3 << 2, out Vector256<double> c0, out Vector256<double> c1, out Vector256<double> c2, out Vector256<double> c3);
        return Term4DHash(d0 + c0, d1 + c1, d2 + c2, d3 + c3, hash);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> SingleEntry4D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        Vector256<ulong> wx,
        Vector256<ulong> wy,
        Vector256<ulong> wz,
        Vector256<ulong> ww,
        int l0,
        int l1,
        int l2,
        int l3,
        ref byte entries,
        ref ulong constants,
        ref uint offsets)
    {
        Vector256<byte> bytes = LoadPackedOffsets4D(l0, l1, l2, l3, ref entries, ref offsets);
        Vector256<ulong> a = (wx + Avx2.Shuffle(bytes, QuadByte0).AsUInt64()) ^ Vector256.Create((ulong)HashStartA);
        var b = Vector256.Create((ulong)HashStartB);
        StepPreXor(ref a, ref b, wy + Avx2.Shuffle(bytes, QuadByte1).AsUInt64());
        StepPreXor(ref a, ref b, wz + Avx2.Shuffle(bytes, QuadByte2).AsUInt64());
        StepPreXor(ref a, ref b, ww + Avx2.Shuffle(bytes, QuadByte3).AsUInt64());
        Vector256<ulong> hash = Finish1PreXor(seed, a, b);
        return EvalEntry4D(d0, d1, d2, d3, l0, l1, l2, l3, ref entries, ref constants, hash);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Block4D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> d3,
        Vector256<ulong> wx,
        Vector256<ulong> wy,
        Vector256<ulong> wz,
        Vector256<ulong> ww,
        int l0,
        int l1,
        int l2,
        int l3,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        ref Vector256<double> value)
    {
        var startA = Vector256.Create((ulong)HashStartA);
        var b0 = Vector256.Create((ulong)HashStartB);
        Vector256<ulong> b1 = b0;
        Vector256<ulong> b2 = b0;
        Vector256<ulong> b3 = b0;
        Vector256<byte> bytes0 = LoadPackedOffsets4D(l0, l1, l2, l3, ref entries, ref offsets);
        Vector256<byte> bytes1 = LoadPackedOffsets4D(l0 + 1, l1 + 1, l2 + 1, l3 + 1, ref entries, ref offsets);
        Vector256<ulong> a0 = (wx + Avx2.Shuffle(bytes0, QuadByte0).AsUInt64()) ^ startA;
        Vector256<ulong> a1 = (wx + Avx2.Shuffle(bytes1, QuadByte0).AsUInt64()) ^ startA;
        StepPreXor(ref a0, ref b0, wy + Avx2.Shuffle(bytes0, QuadByte1).AsUInt64());
        StepPreXorShift(ref a1, ref b1, wy + Avx2.Shuffle(bytes1, QuadByte1).AsUInt64());
        StepPreXor(ref a0, ref b0, wz + Avx2.Shuffle(bytes0, QuadByte2).AsUInt64());
        StepPreXorShift(ref a1, ref b1, wz + Avx2.Shuffle(bytes1, QuadByte2).AsUInt64());
        StepPreXor(ref a0, ref b0, ww + Avx2.Shuffle(bytes0, QuadByte3).AsUInt64());
        StepPreXorShift(ref a1, ref b1, ww + Avx2.Shuffle(bytes1, QuadByte3).AsUInt64());
        bytes0 = LoadPackedOffsets4D(l0 + 2, l1 + 2, l2 + 2, l3 + 2, ref entries, ref offsets);
        bytes1 = LoadPackedOffsets4D(l0 + 3, l1 + 3, l2 + 3, l3 + 3, ref entries, ref offsets);
        Vector256<ulong> a2 = (wx + Avx2.Shuffle(bytes0, QuadByte0).AsUInt64()) ^ startA;
        Vector256<ulong> a3 = (wx + Avx2.Shuffle(bytes1, QuadByte0).AsUInt64()) ^ startA;
        StepPreXor(ref a2, ref b2, wy + Avx2.Shuffle(bytes0, QuadByte1).AsUInt64());
        StepPreXorShift(ref a3, ref b3, wy + Avx2.Shuffle(bytes1, QuadByte1).AsUInt64());
        StepPreXor(ref a2, ref b2, wz + Avx2.Shuffle(bytes0, QuadByte2).AsUInt64());
        StepPreXorShift(ref a3, ref b3, wz + Avx2.Shuffle(bytes1, QuadByte2).AsUInt64());
        StepPreXor(ref a2, ref b2, ww + Avx2.Shuffle(bytes0, QuadByte3).AsUInt64());
        StepPreXorShift(ref a3, ref b3, ww + Avx2.Shuffle(bytes1, QuadByte3).AsUInt64());
        Finish4PreXor(seed, ref a0, ref a1, ref a2, ref a3, b0, b1, b2, b3);
        value += EvalEntry4D(d0, d1, d2, d3, l0, l1, l2, l3, ref entries, ref constants, a0);
        value += EvalEntry4D(d0, d1, d2, d3, l0 + 1, l1 + 1, l2 + 1, l3 + 1, ref entries, ref constants, a1);
        value += EvalEntry4D(d0, d1, d2, d3, l0 + 2, l1 + 2, l2 + 2, l3 + 2, ref entries, ref constants, a2);
        value += EvalEntry4D(d0, d1, d2, d3, l0 + 3, l1 + 3, l2 + 3, l3 + 3, ref entries, ref constants, a3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Term4DHash(Vector256<double> dx, Vector256<double> dy, Vector256<double> dz, Vector256<double> dw, Vector256<ulong> hash)
    {
        Vector256<double> at = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
        var inReach = Vector256.GreaterThan(at, Vector256<double>.Zero);
        at *= at;
        at *= at;
        var sign = Vector256.Create(1UL << 63);
        Vector256<ulong> one = Vector256.Create(1.0).AsUInt64();
        Vector256<ulong> other = one ^ Vector256.Create(3.0).AsUInt64();
        Vector256<ulong> axis = (hash >>> 26) & Vector256.Create(3UL);
        Vector256<ulong> s0 = hash << 32;
        Vector256<ulong> s1 = s0 + s0;
        Vector256<ulong> s2 = s1 + s1;
        Vector256<ulong> s3 = s2 + s2;
        Vector256<double> x = dx * (one ^ (other & Vector256.Equals(axis, Vector256<ulong>.Zero)) ^ (s3 & sign)).AsDouble();
        Vector256<double> y = dy * (one ^ (other & Vector256.Equals(axis, Vector256<ulong>.One)) ^ (s2 & sign)).AsDouble();
        Vector256<double> z = dz * (one ^ (other & Vector256.Equals(axis, Vector256.Create(2UL))) ^ (s1 & sign)).AsDouble();
        Vector256<double> w = dw * (one ^ (other & Vector256.Equals(axis, Vector256.Create(3UL))) ^ (s0 & sign)).AsDouble();
        return inReach & (at * (x + y + z + w));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SinglyAt4D(long seed, ref double px, ref double py, ref double pz, ref double pw, Span<double> destination, int at)
    {
        for (int lane = 0; lane < destination.Length; lane++)
        {
            nuint index = (nuint)(at + lane);
            destination[lane] = Noise(seed, Unsafe.Add(ref px, index), Unsafe.Add(ref py, index), Unsafe.Add(ref pz, index), Unsafe.Add(ref pw, index));
        }
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Many4D128(long seed, ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, ReadOnlySpan<double> w, Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int at = 0;
        ref double px = ref MemoryMarshal.GetReference(x);
        ref double py = ref MemoryMarshal.GetReference(y);
        ref double pz = ref MemoryMarshal.GetReference(z);
        ref double pw = ref MemoryMarshal.GetReference(w);
        ref double po = ref MemoryMarshal.GetReference(destination);
        ref ushort pick = ref MemoryMarshal.GetReference(SpanPick4D);
        ref byte entries = ref MemoryMarshal.GetReference(SpanListEntries4D);
        ref ulong constants = ref MemoryMarshal.GetReference(SpanUniqueConstants4D);
        ref uint offsets = ref MemoryMarshal.GetReference(SpanUniqueOffsets4D);
        var last = new LastGroup4D128 { ListIndex = -1 };
        Span<CellCache4D> cache = stackalloc CellCache4D[SpanCacheSlots];
        bool hasCache = false;
        for (; at <= destination.Length - width;)
        {
            var vx = Vector128.LoadUnsafe(ref px, (nuint)at);
            var vy = Vector128.LoadUnsafe(ref py, (nuint)at);
            var vz = Vector128.LoadUnsafe(ref pz, (nuint)at);
            var vw = Vector128.LoadUnsafe(ref pw, (nuint)at);
            at = EvaluatePair4D128(seed, vx, vy, vz, vw, ref px, ref py, ref pz, ref pw, ref pick, ref entries, ref constants, ref offsets, ref last, cache, ref hasCache, ref po, at, destination);
        }

        if (at < destination.Length)
        {
            destination[at] = Noise(seed, x[at], y[at], z[at], w[at]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EvaluatePair4D128(
        long seed,
        Vector128<double> x,
        Vector128<double> y,
        Vector128<double> z,
        Vector128<double> w,
        ref double px,
        ref double py,
        ref double pz,
        ref double pw,
        ref ushort pick,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        ref LastGroup4D128 last,
        Span<CellCache4D> cache,
        ref bool hasCache,
        ref double po,
        int at,
        Span<double> destination)
    {
        int width = Vector128<double>.Count;
        Span<double> slice = destination.Slice(at, width);
        Vector128<double> st = (x + y + z + w) * Vector128.Create(STRETCH_4D);
        Vector128<double> xs = x + st;
        Vector128<double> ys = y + st;
        Vector128<double> zs = z + st;
        Vector128<double> ws = w + st;
        var cx = Vector128.Floor(xs);
        var cy = Vector128.Floor(ys);
        var cz = Vector128.Floor(zs);
        var cw = Vector128.Floor(ws);
        Vector128<double> fx = xs - cx;
        Vector128<double> fy = ys - cy;
        Vector128<double> fz = zs - cz;
        Vector128<double> fw = ws - cw;
        var half = Vector128.Create(0.5);
        var zone = Vector128.Create(CornerZone2D);
        uint taken = Vector128.LessThan(Vector128.Abs(cx) + Vector128.Abs(cy) + Vector128.Abs(cz) + Vector128.Abs(cw), Vector128.Create(IndexLimit)).ExtractMostSignificantBits();
        uint corner = (Vector128.GreaterThan(Vector128.Abs(fx - half), zone) &
            Vector128.GreaterThan(Vector128.Abs(fy - half), zone) &
            Vector128.GreaterThan(Vector128.Abs(fz - half), zone) &
            Vector128.GreaterThan(Vector128.Abs(fw - half), zone)).ExtractMostSignificantBits();
        if (taken == AllTwoLanes && corner == uint.MinValue)
        {
            Vector128<ulong> key = Key4D128(fx, fy, fz, fw);
            int l0 = Unsafe.Add(ref pick, (nuint)key.ToScalar());
            int l1 = Unsafe.Add(ref pick, (nuint)key.GetElement(1));
            Vector128<double> sq = (cx + cy + cz + cw) * Vector128.Create(SQUISH_4D);
            Vector128<double> d0 = x - (cx + sq);
            Vector128<double> d1 = y - (cy + sq);
            Vector128<double> d2 = z - (cz + sq);
            Vector128<double> d3 = w - (cw + sq);
            if (!hasCache && (Vector128.Equals(cx, Vector128.Create(cx.ToScalar())) & Vector128.Equals(cy, Vector128.Create(cy.ToScalar())) & Vector128.Equals(cz, Vector128.Create(cz.ToScalar())) & Vector128.Equals(cw, Vector128.Create(cw.ToScalar()))).ExtractMostSignificantBits() != AllTwoLanes)
            {
                return RunScattered4D128(seed, ref px, ref py, ref pz, ref pw, ref po, ref pick, ref entries, ref constants, ref offsets, at, destination);
            }

            Vector128<double> value = DispatchPair4D128(seed, d0, d1, d2, d3, cx, cy, cz, cw, l0, l1, ref entries, ref constants, ref offsets, ref last, cache, ref hasCache);
            if (Vector128.Equals(value, Vector128<double>.Zero) == Vector128<double>.Zero)
            {
                Vector128.MaxNative(Vector128.MinNative(value * Vector128.Create(NORM_4D), Vector128.Create(1.0)), Vector128.Create(-1.0)).StoreUnsafe(ref po, (nuint)at);
            }
            else
            {
                Singly4D128(seed, x, y, z, w, slice);
            }
        }
        else
        {
            Singly4D128(seed, x, y, z, w, slice);
        }

        return at + width;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int RunScattered4D128(
        long seed,
        ref double px,
        ref double py,
        ref double pz,
        ref double pw,
        ref double po,
        ref ushort pick,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        int at,
        Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int end = destination.Length - width;
        var half = Vector128.Create(0.5);
        var zone = Vector128.Create(CornerZone2D);
        var limit = Vector128.Create(IndexLimit);
        bool keepGoing = true;
        while (keepGoing && at <= end)
        {
            var x = Vector128.LoadUnsafe(ref px, (nuint)at);
            var y = Vector128.LoadUnsafe(ref py, (nuint)at);
            var z = Vector128.LoadUnsafe(ref pz, (nuint)at);
            var w = Vector128.LoadUnsafe(ref pw, (nuint)at);
            Vector128<double> st = (x + y + z + w) * Vector128.Create(STRETCH_4D);
            Vector128<double> xs = x + st;
            Vector128<double> ys = y + st;
            Vector128<double> zs = z + st;
            Vector128<double> ws = w + st;
            var cx = Vector128.Floor(xs);
            var cy = Vector128.Floor(ys);
            var cz = Vector128.Floor(zs);
            var cw = Vector128.Floor(ws);
            Vector128<double> fx = xs - cx;
            Vector128<double> fy = ys - cy;
            Vector128<double> fz = zs - cz;
            Vector128<double> fw = ws - cw;
            uint taken = Vector128.LessThan(Vector128.Abs(cx) + Vector128.Abs(cy) + Vector128.Abs(cz) + Vector128.Abs(cw), limit).ExtractMostSignificantBits();
            uint corner = (Vector128.GreaterThan(Vector128.Abs(fx - half), zone) &
                Vector128.GreaterThan(Vector128.Abs(fy - half), zone) &
                Vector128.GreaterThan(Vector128.Abs(fz - half), zone) &
                Vector128.GreaterThan(Vector128.Abs(fw - half), zone)).ExtractMostSignificantBits();
            if (taken == AllTwoLanes && corner == uint.MinValue)
            {
                if ((Vector128.Equals(cx, Vector128.Create(cx.ToScalar())) & Vector128.Equals(cy, Vector128.Create(cy.ToScalar())) & Vector128.Equals(cz, Vector128.Create(cz.ToScalar())) & Vector128.Equals(cw, Vector128.Create(cw.ToScalar()))).ExtractMostSignificantBits() == AllTwoLanes)
                {
                    keepGoing = false;
                }
                else
                {
                    EvalScatteredPair4D128(seed, x, y, z, w, cx, cy, cz, cw, fx, fy, fz, fw, ref pick, ref entries, ref constants, ref offsets, ref po, at, destination);
                    at += width;
                }
            }
            else
            {
                Singly4D128(seed, x, y, z, w, destination.Slice(at, width));
                at += width;
            }
        }

        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EvalScatteredPair4D128(
        long seed,
        Vector128<double> x,
        Vector128<double> y,
        Vector128<double> z,
        Vector128<double> w,
        Vector128<double> cx,
        Vector128<double> cy,
        Vector128<double> cz,
        Vector128<double> cw,
        Vector128<double> fx,
        Vector128<double> fy,
        Vector128<double> fz,
        Vector128<double> fw,
        ref ushort pick,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        ref double po,
        int at,
        Span<double> destination)
    {
        Vector128<ulong> key = Key4D128(fx, fy, fz, fw);
        int r0 = Unsafe.Add(ref pick, (nuint)key.ToScalar()) << 4;
        int r1 = Unsafe.Add(ref pick, (nuint)key.GetElement(1)) << 4;
        Vector128<double> sq = (cx + cy + cz + cw) * Vector128.Create(SQUISH_4D);
        Vector128<double> d0 = x - (cx + sq);
        Vector128<double> d1 = y - (cy + sq);
        Vector128<double> d2 = z - (cz + sq);
        Vector128<double> d3 = w - (cw + sq);
        var bias = Vector128.Create(IntegerBits - 1.0);
        Vector128<ulong> wx = (cx + bias).AsUInt64();
        Vector128<ulong> wy = (cy + bias).AsUInt64();
        Vector128<ulong> wz = (cz + bias).AsUInt64();
        Vector128<ulong> ww = (cw + bias).AsUInt64();
        Vector128<double> value = Vector128<double>.Zero;
        int blockStep = Vector256<double>.Count;
        for (int e = 0; e < ListWidth4D; e += blockStep)
        {
            Block4D128(seed, d0, d1, d2, d3, wx, wy, wz, ww, r0 + e, r1 + e, ref entries, ref constants, ref offsets, ref value);
        }

        if (Vector128.Equals(value, Vector128<double>.Zero) == Vector128<double>.Zero)
        {
            Vector128.MaxNative(Vector128.MinNative(value * Vector128.Create(NORM_4D), Vector128.Create(1.0)), Vector128.Create(-1.0)).StoreUnsafe(ref po, (nuint)at);
        }
        else
        {
            Singly4D128(seed, x, y, z, w, destination.Slice(at, Vector128<double>.Count));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> DispatchPair4D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> d3,
        Vector128<double> cx,
        Vector128<double> cy,
        Vector128<double> cz,
        Vector128<double> cw,
        int l0,
        int l1,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        ref LastGroup4D128 last,
        Span<CellCache4D> cache,
        ref bool hasCache)
    {
        bool oneList = l0 == l1;
        if (oneList && l0 == last.ListIndex && (Vector128.Equals(cx, last.CellX) & Vector128.Equals(cy, last.CellY) & Vector128.Equals(cz, last.CellZ) & Vector128.Equals(cw, last.CellW)).ExtractMostSignificantBits() == AllTwoLanes)
        {
            return EvalCachedGroup4D128(d0, d1, d2, d3, ref last);
        }

        double cx0 = cx.ToScalar();
        double cy0 = cy.ToScalar();
        double cz0 = cz.ToScalar();
        double cw0 = cw.ToScalar();
        return (Vector128.Equals(cx, Vector128.Create(cx0)) & Vector128.Equals(cy, Vector128.Create(cy0)) & Vector128.Equals(cz, Vector128.Create(cz0)) & Vector128.Equals(cw, Vector128.Create(cw0))).ExtractMostSignificantBits() == AllTwoLanes
            ? EvalOneCell4D128(seed, d0, d1, d2, d3, cx0, cy0, cz0, cw0, l0, l1, oneList, ref last, cache, ref hasCache)
            : EvalCachedOrBlock4D128(seed, d0, d1, d2, d3, cx, cy, cz, cw, l0, l1, ref entries, ref constants, ref offsets, cache);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalOneCell4D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> d3,
        double cx0,
        double cy0,
        double cz0,
        double cw0,
        int l0,
        int l1,
        bool oneList,
        ref LastGroup4D128 last,
        Span<CellCache4D> cache,
        ref bool hasCache)
    {
        return oneList
            ? EvalOneCellSameList4D128(seed, d0, d1, d2, d3, cx0, cy0, cz0, cw0, l0, ref last, cache, ref hasCache)
            : EvalOneCellMixed4D128(seed, d0, d1, d2, d3, cx0, cy0, cz0, cw0, l0, l1, cache, ref hasCache);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> EvalCachedGroup4D128(Vector128<double> d0, Vector128<double> d1, Vector128<double> d2, Vector128<double> d3, ref LastGroup4D128 last)
    {
        Vector128<double> value = Vector128<double>.Zero;
        int count = last.Count;
        for (int e = 0; e < count; e++)
        {
            ref readonly ReadyEntry4D entry = ref last.Entries[e];
            value += Term4DReady128(
                d0 + Vector128.Create(entry.Cx),
                d1 + Vector128.Create(entry.Cy),
                d2 + Vector128.Create(entry.Cz),
                d3 + Vector128.Create(entry.Cw),
                Vector128.Create(entry.Gx),
                Vector128.Create(entry.Gy),
                Vector128.Create(entry.Gz),
                Vector128.Create(entry.Gw));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> Term4DReady128(
        Vector128<double> dx,
        Vector128<double> dy,
        Vector128<double> dz,
        Vector128<double> dw,
        Vector128<double> gx,
        Vector128<double> gy,
        Vector128<double> gz,
        Vector128<double> gw)
    {
        Vector128<double> at = Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
        var inReach = Vector128.GreaterThan(at, Vector128<double>.Zero);
        at *= at;
        at *= at;
        return inReach & (at * ((gx * dx) + (gy * dy) + (gz * dz) + (gw * dw)));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void LearnMissing4D128(long seed, int ix, int iy, int iz, int iw, ulong missingLow, uint missingHigh, Span<byte> numbers)
    {
        ReadOnlySpan<uint> offsets = SpanUniqueOffsets4D;
        var baseX = Vector128.Create(unchecked((ulong)(uint)(ix - 1)));
        var baseY = Vector128.Create(unchecked((ulong)(uint)(iy - 1)));
        var baseZ = Vector128.Create(unchecked((ulong)(uint)(iz - 1)));
        var baseW = Vector128.Create(unchecked((ulong)(uint)(iw - 1)));
        Span<int> ids = stackalloc int[Vector128<ulong>.Count];
        while (missingLow != NoBits || missingHigh != uint.MinValue)
        {
            int count = PackMissing4D128(ref missingLow, ref missingHigh, offsets, ids, out Vector128<ulong> ox, out Vector128<ulong> oy, out Vector128<ulong> oz, out Vector128<ulong> ow);
            Vector128<ulong> a = (baseX + ox) ^ Vector128.Create((ulong)HashStartA);
            var b = Vector128.Create((ulong)HashStartB);
            StepPreXor128(ref a, ref b, baseY + oy);
            StepPreXor128(ref a, ref b, baseZ + oz);
            StepPreXor128(ref a, ref b, baseW + ow);
            Vector128<ulong> hash = Finish1PreXor128(seed, a, b);
            for (int lane = 0; lane < count; lane++)
            {
                numbers[ids[lane]] = (byte)(((uint)hash[lane] >> 26) + 1);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PackMissing4D128(
        ref ulong missingLow,
        ref uint missingHigh,
        ReadOnlySpan<uint> offsets,
        Span<int> ids,
        out Vector128<ulong> ox,
        out Vector128<ulong> oy,
        out Vector128<ulong> oz,
        out Vector128<ulong> ow)
    {
        int count = 0;
        ox = Vector128<ulong>.Zero;
        oy = Vector128<ulong>.Zero;
        oz = Vector128<ulong>.Zero;
        ow = Vector128<ulong>.Zero;
        while (count < Vector128<ulong>.Count && (missingLow != NoBits || missingHigh != uint.MinValue))
        {
            int pid;
            if (missingLow != NoBits)
            {
                pid = BitOperations.TrailingZeroCount(missingLow);
                missingLow &= missingLow - 1;
            }
            else
            {
                pid = BitsPerWord + BitOperations.TrailingZeroCount(missingHigh);
                missingHigh &= missingHigh - 1;
            }

            ids[count] = pid;
            uint packed = offsets[pid];
            ox = ox.WithElement(count, packed & 0xFFu);
            oy = oy.WithElement(count, (packed >> 8) & 0xFFu);
            oz = oz.WithElement(count, (packed >> 16) & 0xFFu);
            ow = ow.WithElement(count, packed >> 24);
            count++;
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalOneCellSameList4D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> d3,
        double cx0,
        double cy0,
        double cz0,
        double cw0,
        int listIndex,
        ref LastGroup4D128 last,
        Span<CellCache4D> cache,
        ref bool hasCache)
    {
        ref CellCache4D slot = ref LookupCell4D(cx0, cy0, cz0, cw0, cache, ref hasCache);
        Span<byte> numbers = slot.Numbers;
        ReadOnlySpan<byte> list = SpanListEntries4D.Slice(listIndex << 4, ListWidth4D);
        int count = list[ShortList4D] == UniquePoints4D ? ShortList4D : ListWidth4D;
        ulong low = 0;
        uint high = 0;
        for (int e = 0; e < count; e++)
        {
            MarkMissing4D(list[e], numbers, ref low, ref high);
        }

        if (low != NoBits || high != uint.MinValue)
        {
            LearnMissing4D128(seed, slot.X, slot.Y, slot.Z, slot.W, low, high, numbers);
        }

        ReadOnlySpan<ulong> constants = SpanUniqueConstants4D;
        ReadOnlySpan<double> gradients = Gradients4D;
        last.CellX = Vector128.Create(cx0);
        last.CellY = Vector128.Create(cy0);
        last.CellZ = Vector128.Create(cz0);
        last.CellW = Vector128.Create(cw0);
        last.ListIndex = listIndex;
        last.Count = count;
        for (int e = 0; e < count; e++)
        {
            int pid = list[e];
            int cAt = pid << 2;
            int gAt = (numbers[pid] - 1) * Components4D;
            last.Entries[e] = new ReadyEntry4D
            {
                Cx = BitConverter.UInt64BitsToDouble(constants[cAt]),
                Cy = BitConverter.UInt64BitsToDouble(constants[cAt + 1]),
                Cz = BitConverter.UInt64BitsToDouble(constants[cAt + 2]),
                Cw = BitConverter.UInt64BitsToDouble(constants[cAt + 3]),
                Gx = gradients[gAt],
                Gy = gradients[gAt + 1],
                Gz = gradients[gAt + 2],
                Gw = gradients[gAt + 3],
            };
        }

        return EvalCachedGroup4D128(d0, d1, d2, d3, ref last);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalOneCellMixed4D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> d3,
        double cx0,
        double cy0,
        double cz0,
        double cw0,
        int l0,
        int l1,
        Span<CellCache4D> cache,
        ref bool hasCache)
    {
        ref CellCache4D slot = ref LookupCell4D(cx0, cy0, cz0, cw0, cache, ref hasCache);
        Span<byte> numbers = slot.Numbers;
        ReadOnlySpan<byte> p0 = SpanListEntries4D.Slice(l0 << 4, ListWidth4D);
        ReadOnlySpan<byte> p1 = SpanListEntries4D.Slice(l1 << 4, ListWidth4D);
        ulong low = 0;
        uint high = 0;
        for (int e = 0; e < ListWidth4D; e++)
        {
            MarkMissing4D(p0[e], numbers, ref low, ref high);
            MarkMissing4D(p1[e], numbers, ref low, ref high);
        }

        if (low != NoBits || high != uint.MinValue)
        {
            LearnMissing4D128(seed, slot.X, slot.Y, slot.Z, slot.W, low, high, numbers);
        }

        return EvalFromNumbers4D128(d0, d1, d2, d3, p0, p1, numbers, numbers);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalCachedOrBlock4D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> d3,
        Vector128<double> cx,
        Vector128<double> cy,
        Vector128<double> cz,
        Vector128<double> cw,
        int l0,
        int l1,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        Span<CellCache4D> cache)
    {
        int x0 = (int)cx[0];
        int y0 = (int)cy[0];
        int z0 = (int)cz[0];
        int w0 = (int)cw[0];
        int x1 = (int)cx[1];
        int y1 = (int)cy[1];
        int z1 = (int)cz[1];
        int w1 = (int)cw[1];
        ref CellCache4D c0 = ref cache[unchecked((x0 * 5) + y0 + (z0 * 23) + (w0 * 47)) & SpanCacheMask];
        ref CellCache4D c1 = ref cache[unchecked((x1 * 5) + y1 + (z1 * 23) + (w1 * 47)) & SpanCacheMask];
        bool tagsMatch = c0.X == x0 && c0.Y == y0 && c0.Z == z0 && c0.W == w0 &&
            c1.X == x1 && c1.Y == y1 && c1.Z == z1 && c1.W == w1;
        return tagsMatch && AllKnown4D(l0, l1, l0, l1, c0.Numbers, c1.Numbers, c0.Numbers, c1.Numbers)
            ? EvalFromNumbers4D128(
                d0,
                d1,
                d2,
                d3,
                SpanListEntries4D.Slice(l0 << 4, ListWidth4D),
                SpanListEntries4D.Slice(l1 << 4, ListWidth4D),
                c0.Numbers,
                c1.Numbers)
            : EvalBlockPair4D128(seed, d0, d1, d2, d3, cx, cy, cz, cw, l0, l1, ref entries, ref constants, ref offsets);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> EvalFromNumbers4D128(
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> d3,
        ReadOnlySpan<byte> p0,
        ReadOnlySpan<byte> p1,
        ReadOnlySpan<byte> n0,
        ReadOnlySpan<byte> n1)
    {
        ref ulong constants = ref MemoryMarshal.GetReference(SpanUniqueConstants4D);
        ReadOnlySpan<double> gradients = Gradients4D;
        Vector128<double> value = Vector128<double>.Zero;
        for (int e = 0; e < ListWidth4D; e++)
        {
            int q0 = p0[e];
            int q1 = p1[e];
            Transpose128(ref constants, q0 << 2, q1 << 2, out Vector128<double> c0, out Vector128<double> c1, out Vector128<double> c2, out Vector128<double> c3);
            int g0 = (q0 < UniquePoints4D ? n0[q0] - 1 : 0) * Components4D;
            int g1 = (q1 < UniquePoints4D ? n1[q1] - 1 : 0) * Components4D;
            var gx = Vector128.Create(gradients[g0], gradients[g1]);
            var gy = Vector128.Create(gradients[g0 + 1], gradients[g1 + 1]);
            var gz = Vector128.Create(gradients[g0 + 2], gradients[g1 + 2]);
            var gw = Vector128.Create(gradients[g0 + 3], gradients[g1 + 3]);
            value += Term4DReady128(d0 + c0, d1 + c1, d2 + c2, d3 + c3, gx, gy, gz, gw);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalBlockPair4D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> d3,
        Vector128<double> cx,
        Vector128<double> cy,
        Vector128<double> cz,
        Vector128<double> cw,
        int l0,
        int l1,
        ref byte entries,
        ref ulong constants,
        ref uint offsets)
    {
        var bias = Vector128.Create(IntegerBits - 1.0);
        Vector128<ulong> wx = (cx + bias).AsUInt64();
        Vector128<ulong> wy = (cy + bias).AsUInt64();
        Vector128<ulong> wz = (cz + bias).AsUInt64();
        Vector128<ulong> ww = (cw + bias).AsUInt64();
        int r0 = l0 << 4;
        int r1 = l1 << 4;
        Vector128<double> value = Vector128<double>.Zero;
        int blockStep = Vector256<double>.Count;
        for (int e = 0; e < ListWidth4D; e += blockStep)
        {
            Block4D128(seed, d0, d1, d2, d3, wx, wy, wz, ww, r0 + e, r1 + e, ref entries, ref constants, ref offsets, ref value);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Key4D128(Vector128<double> fx, Vector128<double> fy, Vector128<double> fz, Vector128<double> fw)
    {
        Vector128<double> q = fx + fy + fz + fw;
        var m = Vector128.Floor(q);
        Vector128<double> f4 = m + Vector128.Create(1.0) - q;
        Vector128<ulong> key = (Vector128.GreaterThan(fx, fy).AsUInt64() & Vector128.Create(1UL)) |
            (Vector128.GreaterThan(fy, fz).AsUInt64() & Vector128.Create(2UL)) |
            (Vector128.GreaterThan(fz, fw).AsUInt64() & Vector128.Create(4UL)) |
            (Vector128.GreaterThan(fw, fx).AsUInt64() & Vector128.Create(8UL)) |
            (Vector128.GreaterThan(fx, fz).AsUInt64() & Vector128.Create(16UL)) |
            (Vector128.GreaterThan(fy, fw).AsUInt64() & Vector128.Create(32UL)) |
            (Vector128.GreaterThan(fx, f4).AsUInt64() & Vector128.Create(64UL)) |
            (Vector128.GreaterThan(fy, f4).AsUInt64() & Vector128.Create(128UL)) |
            (Vector128.GreaterThan(fz, f4).AsUInt64() & Vector128.Create(256UL)) |
            (Vector128.GreaterThan(fw, f4).AsUInt64() & Vector128.Create(512UL));
        return key + ((Bits128(m) & Vector128.Create(3UL)) << 10);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadEntry4D128(
        Vector128<ulong> wx,
        Vector128<ulong> wy,
        Vector128<ulong> wz,
        Vector128<ulong> ww,
        int l0,
        int l1,
        ref byte entries,
        ref uint offsets,
        out int p0,
        out int p1,
        out Vector128<ulong> a,
        out Vector128<ulong> yWord,
        out Vector128<ulong> zWord,
        out Vector128<ulong> wWord)
    {
        p0 = Unsafe.Add(ref entries, l0);
        p1 = Unsafe.Add(ref entries, l1);
        var packed = Vector128.Create((ulong)Unsafe.Add(ref offsets, p0), Unsafe.Add(ref offsets, p1));
        var byteMask = Vector128.Create(0xFFUL);
        a = (wx + (packed & byteMask)) ^ Vector128.Create((ulong)HashStartA);
        yWord = wy + ((packed >>> 8) & byteMask);
        zWord = wz + ((packed >>> 16) & byteMask);
        wWord = ww + (packed >>> 24);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> EvalEntry4D128(
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> d3,
        int p0,
        int p1,
        ref ulong constants,
        Vector128<ulong> hash)
    {
        Transpose128(ref constants, p0 << 2, p1 << 2, out Vector128<double> c0, out Vector128<double> c1, out Vector128<double> c2, out Vector128<double> c3);
        return Term4DHash128(d0 + c0, d1 + c1, d2 + c2, d3 + c3, hash);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Block4D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> d3,
        Vector128<ulong> wx,
        Vector128<ulong> wy,
        Vector128<ulong> wz,
        Vector128<ulong> ww,
        int l0,
        int l1,
        ref byte entries,
        ref ulong constants,
        ref uint offsets,
        ref Vector128<double> value)
    {
        var b0 = Vector128.Create((ulong)HashStartB);
        Vector128<ulong> b1 = b0;
        Vector128<ulong> b2 = b0;
        Vector128<ulong> b3 = b0;
        LoadEntry4D128(wx, wy, wz, ww, l0, l1, ref entries, ref offsets, out int p00, out int p10, out Vector128<ulong> a0, out Vector128<ulong> y0, out Vector128<ulong> z0, out Vector128<ulong> w0);
        LoadEntry4D128(wx, wy, wz, ww, l0 + 1, l1 + 1, ref entries, ref offsets, out int p01, out int p11, out Vector128<ulong> a1, out Vector128<ulong> y1, out Vector128<ulong> z1, out Vector128<ulong> w1);
        LoadEntry4D128(wx, wy, wz, ww, l0 + 2, l1 + 2, ref entries, ref offsets, out int p02, out int p12, out Vector128<ulong> a2, out Vector128<ulong> y2, out Vector128<ulong> z2, out Vector128<ulong> w2);
        LoadEntry4D128(wx, wy, wz, ww, l0 + 3, l1 + 3, ref entries, ref offsets, out int p03, out int p13, out Vector128<ulong> a3, out Vector128<ulong> y3, out Vector128<ulong> z3, out Vector128<ulong> w3);
        StepPreXor128(ref a0, ref b0, y0);
        StepPreXor128(ref a1, ref b1, y1);
        StepPreXor128(ref a2, ref b2, y2);
        StepPreXor128(ref a3, ref b3, y3);
        StepPreXor128(ref a0, ref b0, z0);
        StepPreXor128(ref a1, ref b1, z1);
        StepPreXor128(ref a2, ref b2, z2);
        StepPreXor128(ref a3, ref b3, z3);
        StepPreXor128(ref a0, ref b0, w0);
        StepPreXor128(ref a1, ref b1, w1);
        StepPreXor128(ref a2, ref b2, w2);
        StepPreXor128(ref a3, ref b3, w3);
        Finish4PreXor128(seed, ref a0, ref a1, ref a2, ref a3, b0, b1, b2, b3);
        value += EvalEntry4D128(d0, d1, d2, d3, p00, p10, ref constants, a0);
        value += EvalEntry4D128(d0, d1, d2, d3, p01, p11, ref constants, a1);
        value += EvalEntry4D128(d0, d1, d2, d3, p02, p12, ref constants, a2);
        value += EvalEntry4D128(d0, d1, d2, d3, p03, p13, ref constants, a3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> Term4DHash128(Vector128<double> dx, Vector128<double> dy, Vector128<double> dz, Vector128<double> dw, Vector128<ulong> hash)
    {
        Vector128<double> at = Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
        var inReach = Vector128.GreaterThan(at, Vector128<double>.Zero);
        at *= at;
        at *= at;
        var sign = Vector128.Create(1UL << 63);
        Vector128<ulong> one = Vector128.Create(1.0).AsUInt64();
        Vector128<ulong> other = one ^ Vector128.Create(3.0).AsUInt64();
        Vector128<ulong> axis = (hash >>> 26) & Vector128.Create(3UL);
        Vector128<double> x = dx * (one ^ (other & Vector128.Equals(axis, Vector128<ulong>.Zero)) ^ ((hash << 35) & sign)).AsDouble();
        Vector128<double> y = dy * (one ^ (other & Vector128.Equals(axis, Vector128<ulong>.One)) ^ ((hash << 34) & sign)).AsDouble();
        Vector128<double> z = dz * (one ^ (other & Vector128.Equals(axis, Vector128.Create(2UL))) ^ ((hash << 33) & sign)).AsDouble();
        Vector128<double> w = dw * (one ^ (other & Vector128.Equals(axis, Vector128.Create(3UL))) ^ ((hash << 32) & sign)).AsDouble();
        return inReach & (at * (x + y + z + w));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Singly4D128(long seed, Vector128<double> x, Vector128<double> y, Vector128<double> z, Vector128<double> w, Span<double> destination)
    {
        for (int lane = 0; lane < destination.Length; lane++)
        {
            destination[lane] = Noise(seed, x[lane], y[lane], z[lane], w[lane]);
        }
    }

    /// <summary>Storage for up to 80 lattice-point gradient numbers of a cached 4D cell.</summary>
    [InlineArray(80)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Numbers80
    {
        private byte first;
    }

    /// <summary>A cached 4D cell in the per-call stack cache.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct CellCache4D
    {
        public int X;
        public int Y;
        public int Z;
        public int W;
        public Numbers80 Numbers;
    }

    /// <summary>Ready constants and gradient for one entry of a cached 4D list.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct ReadyEntry4D
    {
        public double Cx;
        public double Cy;
        public double Cz;
        public double Cw;
        public double Gx;
        public double Gy;
        public double Gz;
        public double Gw;
    }

    /// <summary>Storage for the 16 ready entries of a cached 4D list.</summary>
    [InlineArray(ListWidth4D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct ReadyEntries4D
    {
        private ReadyEntry4D first;
    }

    /// <summary>The last single-cell, single-list 4D group with ready constants and gradients.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct LastGroup4D
    {
        public Vector256<double> CellX;
        public Vector256<double> CellY;
        public Vector256<double> CellZ;
        public Vector256<double> CellW;
        public int ListIndex;
        public int Count;
        public ReadyEntries4D Entries;
    }

    /// <summary>The last single-cell, single-list 4D pair with ready constants and gradients.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct LastGroup4D128
    {
        public Vector128<double> CellX;
        public Vector128<double> CellY;
        public Vector128<double> CellZ;
        public Vector128<double> CellW;
        public int ListIndex;
        public int Count;
        public ReadyEntries4D Entries;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew4D(ref Points points, out Skewed skewed, out uint taken)
    {
        Vector256<double> stretch = (points.X + points.Y + points.Z + points.W) * Vector256.Create(STRETCH_4D);
        Vector256<double> xs = points.X + stretch;
        Vector256<double> ys = points.Y + stretch;
        Vector256<double> zs = points.Z + stretch;
        Vector256<double> ws = points.W + stretch;
        skewed = default;
        skewed.CellX = Vector256.Floor(xs);
        skewed.CellY = Vector256.Floor(ys);
        skewed.CellZ = Vector256.Floor(zs);
        skewed.CellW = Vector256.Floor(ws);

        // Adding 0.0 makes a sum of -0.0 the 0.0 that the single call's conversion of an int gives.
        Vector256<double> sum = skewed.CellX + skewed.CellY + skewed.CellZ + skewed.CellW + Vector256<double>.Zero;
        Vector256<double> squish = sum * Vector256.Create(SQUISH_4D);
        skewed.DistanceX = points.X - (skewed.CellX + squish);
        skewed.DistanceY = points.Y - (skewed.CellY + squish);
        skewed.DistanceZ = points.Z - (skewed.CellZ + squish);
        skewed.DistanceW = points.W - (skewed.CellW + squish);
        skewed.FractionX = xs - skewed.CellX;
        skewed.FractionY = ys - skewed.CellY;
        skewed.FractionZ = zs - skewed.CellZ;
        skewed.FractionW = ws - skewed.CellW;
        var limit = Vector256.Create(LaneLimit);
        taken = (Vector256.LessThan(Vector256.Abs(sum), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellX), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellY), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellZ), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellW), limit)).ExtractMostSignificantBits();
    }

    private static bool Group4D(long seed, ref Points points, ref GridCell last, out Vector256<double> values)
    {
        // Four points. False if one of them needs the single call: its cell is out of the lanes' range, or its sum is
        // zero, which the single call checks.
        values = default;
        Skew4D(ref points, out Skewed skewed, out uint taken);
        uint all = (1u << Vector256<double>.Count) - 1;

        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate these points with the single call, which gives or refuses each.
        if (taken != all)
        {
            return false;
        }

        // The box of each lane, as Part gives it for a fraction from 0 to 1.
        var parts = Vector256.Create((double)Boxes4D);
        var mostPart = Vector256.Create(Boxes4D - 1.0);
        var boxX = Vector256.MinNative(Vector256.Floor(skewed.FractionX * parts), mostPart);
        var boxY = Vector256.MinNative(Vector256.Floor(skewed.FractionY * parts), mostPart);
        var boxZ = Vector256.MinNative(Vector256.Floor(skewed.FractionZ * parts), mostPart);
        var boxW = Vector256.MinNative(Vector256.Floor(skewed.FractionW * parts), mostPart);
        Vector256<double> box = boxX + (parts * (boxY + (parts * (boxZ + (parts * boxW)))));
        Vector256<ulong> boxes = Bits(box) & Vector256.Create((ulong)uint.MaxValue);
        Vector256<double> oneCell = Vector256.Equals(skewed.CellX, Vector256.Create(skewed.CellX.ToScalar())) & Vector256.Equals(skewed.CellY, Vector256.Create(skewed.CellY.ToScalar())) & Vector256.Equals(skewed.CellZ, Vector256.Create(skewed.CellZ.ToScalar())) & Vector256.Equals(skewed.CellW, Vector256.Create(skewed.CellW.ToScalar()));
        Vector256<double> value = oneCell.ExtractMostSignificantBits() == all
            ? Together4D(seed, ref skewed, boxes, ref last)
            : Apart4D(seed, ref skewed, boxes);
        values = Scaled(Components4D, value);
        return Vector256.Equals(value, Vector256<double>.Zero) == Vector256<double>.Zero;
    }

    [SkipLocalsInit]
    private static Vector256<double> Together4D(long seed, ref Skewed skewed, Vector256<ulong> boxes, ref GridCell last)
    {
        // The points of the four lanes' boxes, each once, in ascending order, which is the order of every list.
        double cellX = skewed.CellX.ToScalar();
        double cellY = skewed.CellY.ToScalar();
        double cellZ = skewed.CellZ.ToScalar();
        double cellW = skewed.CellW.ToScalar();
        // UGG override: UGG3103
        // Why: The last group's cell is kept with its numbers, and another cell starts with none: nothing is lost.
        if (last.X != cellX || last.Y != cellY || last.Z != cellZ || last.W != cellW)
        {
            last = default;
            last.X = cellX;
            last.Y = cellY;
            last.Z = cellZ;
            last.W = cellW;
        }

        Span<int> listed = stackalloc int[RowPlaces4D.Length];
        Span<int> unknown = stackalloc int[RowPlaces4D.Length];
        Span<byte> numbers = last.Numbers;
        ReadOnlySpan<byte> places = RowPlaces4D;
        int count = Listed4D(boxes, numbers, listed, unknown, out int missing);

        if (!unknown[..missing].IsEmpty)
        {
            Learn4D(seed, ref last, unknown[..missing], numbers);
        }

        ReadOnlySpan<double> constants = RowConstants4D;
        ReadOnlySpan<double> gradients = Gradients4D;
        Vector256<double> value = Vector256<double>.Zero;
        foreach (int point in listed[..count])
        {
            ReadOnlySpan<double> constant = constants.Slice(point * Components4D, Components4D);
            ReadOnlySpan<double> gradient = gradients.Slice((numbers[places[point]] - 1) * Components4D, Components4D);
            Vector256<double> dx = skewed.DistanceX + Vector256.Create(constant[0]);
            Vector256<double> dy = skewed.DistanceY + Vector256.Create(constant[1]);
            Vector256<double> dz = skewed.DistanceZ + Vector256.Create(constant[2]);
            Vector256<double> dw = skewed.DistanceW + Vector256.Create(constant[3]);
            var attn = Vector256.MaxNative(Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw), Vector256<double>.Zero);
            attn *= attn;
            value += attn * attn * ((Vector256.Create(gradient[0]) * dx) + (Vector256.Create(gradient[1]) * dy) + (Vector256.Create(gradient[2]) * dz) + (Vector256.Create(gradient[3]) * dw));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Listed4D(Vector256<ulong> boxes, ReadOnlySpan<byte> numbers, Span<int> listed, Span<int> unknown, out int missing)
    {
        // Writes the points of the four boxes, and those of them whose numbers are not known.
        ReadOnlySpan<ulong> boxPoints = BoxPoints4D;
        ReadOnlySpan<byte> places = RowPlaces4D;
        int count = 0;
        missing = 0;
        for (int word = 0; word < BoxWords4D; word++)
        {
            ulong bits = 0;
            for (int lane = 0; lane < Vector256<ulong>.Count; lane++)
            {
                bits |= boxPoints[((int)boxes[lane] * BoxWords4D) + word];
            }

            for (; bits != 0; bits &= bits - 1)
            {
                int point = (word * 64) + BitOperations.TrailingZeroCount(bits);
                listed[count] = point;
                count++;
                if (numbers[places[point]] == Unknown)
                {
                    unknown[missing] = point;
                    missing++;
                }
            }
        }

        return count;
    }

    [SkipLocalsInit]
    private static Vector256<double> Apart4D(long seed, ref Skewed skewed, Vector256<ulong> boxes)
    {
        // Each lane's points in reach, found as the single call finds them.
        int width = Vector256<double>.Count;
        int most = MostBlocks4D * width;
        Span<int> reach = stackalloc int[most * width];
        reach.Clear();
        Span<int> starts = stackalloc int[width];
        Span<int> found = stackalloc int[width];
        ReadOnlySpan<double> constants = Constants4D;
        int steps = 0;
        for (int lane = 0; lane < width; lane++)
        {
            int box = (int)boxes[lane];
            starts[lane] = BoxStart4D[box] * width * Components4D;
            found[lane] = Reach(constants.Slice(starts[lane], BoxBlocks4D[box] * width * Components4D), reach.Slice(lane * most, most), skewed.DistanceX[lane], skewed.DistanceY[lane], skewed.DistanceZ[lane], skewed.DistanceW[lane]);

            steps = Math.Max(steps, found[lane]);
        }

        var counts = Vector256.Create((double)found[0], found[1], found[2], found[3]);
        Vector256<double> value = Vector256<double>.Zero;

        // Two entries of every lane at a time, so that their hashes run at once.
        for (int step = 0; step < steps; step += EntriesTogether)
        {
            Entry4D(ref skewed, starts, reach, step, out Term4D first);
            Entry4D(ref skewed, starts, reach, step + 1, out Term4D second);
            var a0 = Vector256.Create((ulong)HashStartA);
            var b0 = Vector256.Create((ulong)HashStartB);
            Vector256<ulong> a1 = a0;
            Vector256<ulong> b1 = b0;
            Mix(ref a0, ref b0, first.WordX);
            Mix(ref a1, ref b1, second.WordX);
            Mix(ref a0, ref b0, first.WordY);
            Mix(ref a1, ref b1, second.WordY);
            Mix(ref a0, ref b0, first.WordZ);
            Mix(ref a1, ref b1, second.WordZ);
            Mix(ref a0, ref b0, first.WordW);
            Mix(ref a1, ref b1, second.WordW);
            Vector256<ulong> state0 = Mixed(a0, b0, seed);
            Vector256<ulong> state1 = Mixed(a1, b1, seed);

            // A lane past the end of its list gets +0.0, which changes no bit.
            value += Vector256.LessThan(Vector256.Create((double)step), counts) & Value4D(state0, ref first);
            value += Vector256.LessThan(Vector256.Create(step + 1.0), counts) & Value4D(state1, ref second);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Entry4D(ref Skewed skewed, ReadOnlySpan<int> starts, ReadOnlySpan<int> reach, int step, out Term4D term)
    {
        // The distances and the lattice coordinates of one point in reach of each lane. A lane whose list has ended gets
        // some entry of the list, and its term is left out.
        int width = Vector256<double>.Count;
        int most = MostBlocks4D * width;
        int at = step < most ? step : 0;
        int entry0 = starts[0] + reach[at];
        int entry1 = starts[1] + reach[most + at];
        int entry2 = starts[2] + reach[(most * 2) + at];
        int entry3 = starts[3] + reach[(most * 3) + at];
        ReadOnlySpan<double> constants = Constants4D;
        ReadOnlySpan<sbyte> offsets = Offsets4D;
        term.DistanceX = skewed.DistanceX + Vector256.Create(constants[entry0 + (width * 0)], constants[entry1 + (width * 0)], constants[entry2 + (width * 0)], constants[entry3 + (width * 0)]);
        term.DistanceY = skewed.DistanceY + Vector256.Create(constants[entry0 + (width * 1)], constants[entry1 + (width * 1)], constants[entry2 + (width * 1)], constants[entry3 + (width * 1)]);
        term.DistanceZ = skewed.DistanceZ + Vector256.Create(constants[entry0 + (width * 2)], constants[entry1 + (width * 2)], constants[entry2 + (width * 2)], constants[entry3 + (width * 2)]);
        term.DistanceW = skewed.DistanceW + Vector256.Create(constants[entry0 + (width * 3)], constants[entry1 + (width * 3)], constants[entry2 + (width * 3)], constants[entry3 + (width * 3)]);
        term.WordX = Bits(skewed.CellX) + Vector256.Create(offsets[entry0 + (width * 0)], offsets[entry1 + (width * 0)], offsets[entry2 + (width * 0)], offsets[entry3 + (width * 0)]).AsUInt64();
        term.WordY = Bits(skewed.CellY) + Vector256.Create(offsets[entry0 + (width * 1)], offsets[entry1 + (width * 1)], offsets[entry2 + (width * 1)], offsets[entry3 + (width * 1)]).AsUInt64();
        term.WordZ = Bits(skewed.CellZ) + Vector256.Create(offsets[entry0 + (width * 2)], offsets[entry1 + (width * 2)], offsets[entry2 + (width * 2)], offsets[entry3 + (width * 2)]).AsUInt64();
        term.WordW = Bits(skewed.CellW) + Vector256.Create(offsets[entry0 + (width * 3)], offsets[entry1 + (width * 3)], offsets[entry2 + (width * 3)], offsets[entry3 + (width * 3)]).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Value4D(Vector256<ulong> state, ref Term4D term)
    {
        // The term of a point that is in reach, as Reach found it.
        Gradient4D(state, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz, out Vector256<double> gw);
        Vector256<double> dx = term.DistanceX;
        Vector256<double> dy = term.DistanceY;
        Vector256<double> dz = term.DistanceZ;
        Vector256<double> dw = term.DistanceW;
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
        attn *= attn;
        return attn * attn * ((gx * dx) + (gy * dy) + (gz * dz) + (gw * dw));
    }

    /// <summary>One point of each lane: its distances and its lattice coordinates.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Term4D
    {
        public Vector256<double> DistanceX;
        public Vector256<double> DistanceY;
        public Vector256<double> DistanceZ;
        public Vector256<double> DistanceW;
        public Vector256<ulong> WordX;
        public Vector256<ulong> WordY;
        public Vector256<ulong> WordZ;
        public Vector256<ulong> WordW;
    }
}
