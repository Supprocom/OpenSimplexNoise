using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    // Four points at a time in 3D. Four points of one cell, which neighbouring points often are, take the points of their
    // boxes together, one after the other, with the cell's numbers. Points of different cells take each its own points in
    // reach, one in each lane.

    /// <summary>Number of entries in each 3D non-corner list.</summary>
    // UGG override: UGG7001
    // Why: Every list in SpanListPoints3D and SpanRows3D has exactly this table width.
    private const int ListWidth3D = 8;

    /// <summary>First third boundary of the 29-bit remainder, shifted and biased to signed int order.</summary>
    private const int FirstAxisLimit3D = unchecked((int)(699051u * 256 * 8) ^ int.MinValue);

    /// <summary>Second third boundary of the 29-bit remainder, shifted and biased to signed int order.</summary>
    private const int SecondAxisLimit3D = unchecked((int)(1398102u * 256 * 8) ^ int.MinValue);

    private static void Points3D(long seed, ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, Span<double> destination)
    {
        if (Avx2.IsSupported)
        {
            Many3D(seed, x, y, z, destination);
            return;
        }

        Many3D128(seed, x, y, z, destination);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Many3D(long seed, ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int at = 0;
        ref double px = ref MemoryMarshal.GetReference(x);
        ref double py = ref MemoryMarshal.GetReference(y);
        ref double pz = ref MemoryMarshal.GetReference(z);
        ref double po = ref MemoryMarshal.GetReference(destination);
        ref byte pick = ref MemoryMarshal.GetReference(SpanPick3D);
        ref ulong rows = ref MemoryMarshal.GetReference(SpanRows3D);
        var last = new LastGroup3D { ListIndex = -1 };
        Span<CellCache3D> cache = stackalloc CellCache3D[SpanCacheSlots];
        bool hasCache = false;
        for (; at <= destination.Length - width;)
        {
            var vx = Vector256.LoadUnsafe(ref px, (nuint)at);
            var vy = Vector256.LoadUnsafe(ref py, (nuint)at);
            var vz = Vector256.LoadUnsafe(ref pz, (nuint)at);
            at = EvaluateQuad3D(seed, vx, vy, vz, ref px, ref py, ref pz, ref pick, ref rows, ref last, cache, ref hasCache, ref po, at, destination);
        }

        for (; at < destination.Length; at++)
        {
            destination[at] = Noise(seed, x[at], y[at], z[at]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EvaluateQuad3D(
        long seed,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        ref double px,
        ref double py,
        ref double pz,
        ref byte pick,
        ref ulong rows,
        ref LastGroup3D last,
        Span<CellCache3D> cache,
        ref bool hasCache,
        ref double po,
        int at,
        Span<double> destination)
    {
        int width = Vector256<double>.Count;
        Vector256<double> st = (x + y + z) * Vector256.Create(STRETCH_3D);
        Vector256<double> xs = x + st;
        Vector256<double> ys = y + st;
        Vector256<double> zs = z + st;
        var cx = Vector256.Floor(xs);
        var cy = Vector256.Floor(ys);
        var cz = Vector256.Floor(zs);
        Vector256<double> fx = xs - cx;
        Vector256<double> fy = ys - cy;
        Vector256<double> fz = zs - cz;
        var half = Vector256.Create(0.5);
        var zone = Vector256.Create(CornerZone2D);
        uint taken = Vector256.LessThan(Vector256.Abs(cx) + Vector256.Abs(cy) + Vector256.Abs(cz), Vector256.Create(IndexLimit)).ExtractMostSignificantBits();
        uint corner = (Vector256.GreaterThan(Vector256.Abs(fx - half), zone) &
            Vector256.GreaterThan(Vector256.Abs(fy - half), zone) &
            Vector256.GreaterThan(Vector256.Abs(fz - half), zone)).ExtractMostSignificantBits();
        if (taken == AllFourLanes && corner == uint.MinValue)
        {
            if (!hasCache && !AllNearCells3D(cx, cy, cz))
            {
                return RunScattered3D(seed, ref px, ref py, ref pz, ref po, ref pick, ref rows, at, destination);
            }

            Vector256<ulong> key = Key3D(fx, fy, fz);
            Vector128<ulong> keyLow = key.GetLower();
            Vector128<ulong> keyHigh = key.GetUpper();
            int l0 = Unsafe.Add(ref pick, (nuint)keyLow.ToScalar());
            int l1 = Unsafe.Add(ref pick, (nuint)keyLow.GetElement(1));
            int l2 = Unsafe.Add(ref pick, (nuint)keyHigh.ToScalar());
            int l3 = Unsafe.Add(ref pick, (nuint)keyHigh.GetElement(1));
            Vector256<double> sq = (cx + cy + cz) * Vector256.Create(SQUISH_3D);
            Vector256<double> d0 = x - (cx + sq);
            Vector256<double> d1 = y - (cy + sq);
            Vector256<double> d2 = z - (cz + sq);
            Vector256<double> value = DispatchQuad3D(seed, d0, d1, d2, cx, cy, cz, l0, l1, l2, l3, ref rows, ref last, cache, ref hasCache);
            if (Vector256.Equals(value, Vector256<double>.Zero).ExtractMostSignificantBits() == uint.MinValue)
            {
                (value * Vector256.Create(NORM_3D)).StoreUnsafe(ref po, (nuint)at);
            }
            else
            {
                SinglyAt3D(seed, ref px, ref py, ref pz, destination.Slice(at, width), at);
            }
        }
        else
        {
            SinglyAt3D(seed, ref px, ref py, ref pz, destination.Slice(at, width), at);
        }

        return at + width;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AllNearCells3D(Vector256<double> cx, Vector256<double> cy, Vector256<double> cz)
    {
        var limit = Vector256.Create(4.0);
        return (Vector256.LessThan(Vector256.Abs(cx - Vector256.Create(cx.ToScalar())), limit) &
            Vector256.LessThan(Vector256.Abs(cy - Vector256.Create(cy.ToScalar())), limit) &
            Vector256.LessThan(Vector256.Abs(cz - Vector256.Create(cz.ToScalar())), limit)).ExtractMostSignificantBits() == AllFourLanes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CacheSlot3D(int ix, int iy, int iz)
    {
        return unchecked(ix + (iy * 19) - (iz * 11)) & SpanCacheMask;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int RunScattered3D(
        long seed,
        ref double px,
        ref double py,
        ref double pz,
        ref double po,
        ref byte pick,
        ref ulong rows,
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
            Vector256<double> st = (x + y + z) * Vector256.Create(STRETCH_3D);
            Vector256<double> xs = x + st;
            Vector256<double> ys = y + st;
            Vector256<double> zs = z + st;
            var cx = Vector256.Floor(xs);
            var cy = Vector256.Floor(ys);
            var cz = Vector256.Floor(zs);
            Vector256<double> fx = xs - cx;
            Vector256<double> fy = ys - cy;
            Vector256<double> fz = zs - cz;
            uint taken = Vector256.LessThan(Vector256.Abs(cx) + Vector256.Abs(cy) + Vector256.Abs(cz), limit).ExtractMostSignificantBits();
            uint corner = (Vector256.GreaterThan(Vector256.Abs(fx - half), zone) &
                Vector256.GreaterThan(Vector256.Abs(fy - half), zone) &
                Vector256.GreaterThan(Vector256.Abs(fz - half), zone)).ExtractMostSignificantBits();
            if (taken == AllFourLanes && corner == uint.MinValue)
            {
                if ((Vector256.Equals(cx, Vector256.Create(cx.ToScalar())) & Vector256.Equals(cy, Vector256.Create(cy.ToScalar())) & Vector256.Equals(cz, Vector256.Create(cz.ToScalar()))).ExtractMostSignificantBits() == AllFourLanes)
                {
                    keepGoing = false;
                }
                else
                {
                    EvalScatteredQuad3D(seed, x, y, z, cx, cy, cz, fx, fy, fz, ref px, ref py, ref pz, ref pick, ref rows, ref po, at, destination);
                    at += width;
                }
            }
            else
            {
                SinglyAt3D(seed, ref px, ref py, ref pz, destination.Slice(at, width), at);
                at += width;
            }
        }

        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EvalScatteredQuad3D(
        long seed,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> cz,
        Vector256<double> fx,
        Vector256<double> fy,
        Vector256<double> fz,
        ref double px,
        ref double py,
        ref double pz,
        ref byte pick,
        ref ulong rows,
        ref double po,
        int at,
        Span<double> destination)
    {
        Vector256<ulong> key = Key3D(fx, fy, fz);
        Vector128<ulong> keyLow = key.GetLower();
        Vector128<ulong> keyHigh = key.GetUpper();
        int l0 = Unsafe.Add(ref pick, (nuint)keyLow.ToScalar());
        int l1 = Unsafe.Add(ref pick, (nuint)keyLow.GetElement(1));
        int l2 = Unsafe.Add(ref pick, (nuint)keyHigh.ToScalar());
        int l3 = Unsafe.Add(ref pick, (nuint)keyHigh.GetElement(1));
        Vector256<double> sq = (cx + cy + cz) * Vector256.Create(SQUISH_3D);
        Vector256<double> d0 = x - (cx + sq);
        Vector256<double> d1 = y - (cy + sq);
        Vector256<double> d2 = z - (cz + sq);
        Vector256<double> value = EvalBlockPair3D(seed, d0, d1, d2, cx, cy, cz, l0, l1, l2, l3, ref rows);

        if (Vector256.Equals(value, Vector256<double>.Zero).ExtractMostSignificantBits() == uint.MinValue)
        {
            (value * Vector256.Create(NORM_3D)).StoreUnsafe(ref po, (nuint)at);
        }
        else
        {
            SinglyAt3D(seed, ref px, ref py, ref pz, destination.Slice(at, Vector256<double>.Count), at);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> DispatchQuad3D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> cz,
        int l0,
        int l1,
        int l2,
        int l3,
        ref ulong rows,
        ref LastGroup3D last,
        Span<CellCache3D> cache,
        ref bool hasCache)
    {
        bool oneList = ((l0 ^ l1) | (l0 ^ l2) | (l0 ^ l3)) == 0;
        if (oneList && l0 == last.ListIndex && (Vector256.Equals(cx, last.CellX) & Vector256.Equals(cy, last.CellY) & Vector256.Equals(cz, last.CellZ)).ExtractMostSignificantBits() == AllFourLanes)
        {
            return EvalCachedGroup3D(d0, d1, d2, ref last);
        }

        double cx0 = cx.ToScalar();
        double cy0 = cy.ToScalar();
        double cz0 = cz.ToScalar();
        return (Vector256.Equals(cx, Vector256.Create(cx0)) & Vector256.Equals(cy, Vector256.Create(cy0)) & Vector256.Equals(cz, Vector256.Create(cz0))).ExtractMostSignificantBits() == AllFourLanes
            ? EvalOneCell3D(seed, d0, d1, d2, cx0, cy0, cz0, l0, l1, l2, l3, oneList, ref last, cache, ref hasCache)
            : EvalOther3D(seed, d0, d1, d2, cx, cy, cz, l0, l1, l2, l3, ref rows, cache, ref hasCache);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalOneCell3D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        double cx0,
        double cy0,
        double cz0,
        int l0,
        int l1,
        int l2,
        int l3,
        bool oneList,
        ref LastGroup3D last,
        Span<CellCache3D> cache,
        ref bool hasCache)
    {
        return oneList
            ? EvalOneCellSameList3D(seed, d0, d1, d2, cx0, cy0, cz0, l0, ref last, cache, ref hasCache)
            : EvalOneCellMixed3D(seed, d0, d1, d2, cx0, cy0, cz0, l0, l1, l2, l3, cache, ref hasCache);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalOther3D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> cz,
        int l0,
        int l1,
        int l2,
        int l3,
        ref ulong rows,
        Span<CellCache3D> cache,
        ref bool hasCache)
    {
        if (!hasCache)
        {
            InitCache3D(cache);
            hasCache = true;
        }

        return EvalCachedOrBlock3D(seed, d0, d1, d2, cx, cy, cz, l0, l1, l2, l3, ref rows, cache);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector256<double> EvalBlockPair3D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> cz,
        int l0,
        int l1,
        int l2,
        int l3,
        ref ulong rows)
    {
        var bias = Vector256.Create(IntegerBits - 1.0);
        Vector256<ulong> wx = (cx + bias).AsUInt64();
        Vector256<ulong> wy = (cy + bias).AsUInt64();
        Vector256<ulong> wz = (cz + bias).AsUInt64();
        int r0 = l0 << 5;
        int r1 = l1 << 5;
        int r2 = l2 << 5;
        int r3 = l3 << 5;
        Vector256<double> value = Vector256<double>.Zero;
        Pair3D(seed, d0, d1, d2, wx, wy, wz, r0, r1, r2, r3, ref rows, ref value);
        Pair3D(seed, d0, d1, d2, wx, wy, wz, r0 + 8, r1 + 8, r2 + 8, r3 + 8, ref rows, ref value);
        Pair3D(seed, d0, d1, d2, wx, wy, wz, r0 + 16, r1 + 16, r2 + 16, r3 + 16, ref rows, ref value);
        Pair3D(seed, d0, d1, d2, wx, wy, wz, r0 + 24, r1 + 24, r2 + 24, r3 + 24, ref rows, ref value);
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalCachedGroup3D(Vector256<double> d0, Vector256<double> d1, Vector256<double> d2, ref LastGroup3D last)
    {
        ref ReadyEntry3D e0 = ref last.Entries[0];
        Vector256<double> value = Term3DReady(ref e0, d0, d1, d2);
        value += Term3DReady(ref Unsafe.Add(ref e0, 1), d0, d1, d2);
        value += Term3DReady(ref Unsafe.Add(ref e0, 2), d0, d1, d2);
        value += Term3DReady(ref Unsafe.Add(ref e0, 3), d0, d1, d2);
        value += Term3DReady(ref Unsafe.Add(ref e0, 4), d0, d1, d2);
        value += Term3DReady(ref Unsafe.Add(ref e0, 5), d0, d1, d2);
        value += Term3DReady(ref Unsafe.Add(ref e0, 6), d0, d1, d2);
        return value + Term3DReady(ref Unsafe.Add(ref e0, 7), d0, d1, d2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Term3DReady(ref ReadyEntry3D entry, Vector256<double> d0, Vector256<double> d1, Vector256<double> d2)
    {
        return Term3DReady(
            d0 + Vector256.Create(entry.Cx),
            d1 + Vector256.Create(entry.Cy),
            d2 + Vector256.Create(entry.Cz),
            Vector256.Create(entry.Gx),
            Vector256.Create(entry.Gy),
            Vector256.Create(entry.Gz));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Term3DReady(
        Vector256<double> dx,
        Vector256<double> dy,
        Vector256<double> dz,
        Vector256<double> gx,
        Vector256<double> gy,
        Vector256<double> gz)
    {
        var at = Vector256.MaxNative(Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz), Vector256<double>.Zero);
        at *= at;
        at *= at;
        return at * ((gx * dx) + (gy * dy) + (gz * dz));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InitCache3D(Span<CellCache3D> cache)
    {
        for (int i = 0; i < cache.Length; i++)
        {
            cache[i].X = int.MinValue;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref CellCache3D LookupCell3D(double cx0, double cy0, double cz0, Span<CellCache3D> cache, ref bool hasCache)
    {
        if (!hasCache)
        {
            InitCache3D(cache);
            hasCache = true;
        }

        int ix = (int)cx0;
        int iy = (int)cy0;
        int iz = (int)cz0;
        ref CellCache3D slot = ref Unsafe.Add(ref MemoryMarshal.GetReference(cache), CacheSlot3D(ix, iy, iz));
        if (slot.X != ix || slot.Y != iy || slot.Z != iz)
        {
            slot.X = ix;
            slot.Y = iy;
            slot.Z = iz;
            slot.Known = uint.MinValue;
        }

        return ref slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NextBit3D(ref uint mask, int fallback)
    {
        if (mask == uint.MinValue)
        {
            return fallback;
        }

        int bit = BitOperations.TrailingZeroCount(mask);
        mask &= mask - 1;
        return bit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PackMissing4_3D(
        ref uint missingMask,
        ref sbyte offsets,
        out int id0,
        out int id1,
        out int id2,
        out int id3,
        out Vector256<ulong> ox,
        out Vector256<ulong> oy,
        out Vector256<ulong> oz)
    {
        id0 = BitOperations.TrailingZeroCount(missingMask);
        missingMask &= missingMask - 1;
        id1 = NextBit3D(ref missingMask, id0);
        id2 = NextBit3D(ref missingMask, id0);
        id3 = NextBit3D(ref missingMask, id0);
        int o0 = id0 * Components3D;
        int o1 = id1 * Components3D;
        int o2 = id2 * Components3D;
        int o3 = id3 * Components3D;
        ox = Vector256.Create(
            unchecked((ulong)Unsafe.Add(ref offsets, o0)),
            unchecked((ulong)Unsafe.Add(ref offsets, o1)),
            unchecked((ulong)Unsafe.Add(ref offsets, o2)),
            unchecked((ulong)Unsafe.Add(ref offsets, o3)));
        oy = Vector256.Create(
            unchecked((ulong)Unsafe.Add(ref offsets, o0 + 1)),
            unchecked((ulong)Unsafe.Add(ref offsets, o1 + 1)),
            unchecked((ulong)Unsafe.Add(ref offsets, o2 + 1)),
            unchecked((ulong)Unsafe.Add(ref offsets, o3 + 1)));
        oz = Vector256.Create(
            unchecked((ulong)Unsafe.Add(ref offsets, o0 + 2)),
            unchecked((ulong)Unsafe.Add(ref offsets, o1 + 2)),
            unchecked((ulong)Unsafe.Add(ref offsets, o2 + 2)),
            unchecked((ulong)Unsafe.Add(ref offsets, o3 + 2)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreNumbers4_3D(ref byte numbers, Vector256<ulong> hash, int id0, int id1, int id2, int id3)
    {
        Vector128<ulong> low = hash.GetLower();
        Vector128<ulong> high = hash.GetUpper();
        Unsafe.Add(ref numbers, id0) = (byte)((((uint)low.ToScalar() >> 8) * 24u) >> 24);
        Unsafe.Add(ref numbers, id1) = (byte)((((uint)low.GetElement(1) >> 8) * 24u) >> 24);
        Unsafe.Add(ref numbers, id2) = (byte)((((uint)high.ToScalar() >> 8) * 24u) >> 24);
        Unsafe.Add(ref numbers, id3) = (byte)((((uint)high.GetElement(1) >> 8) * 24u) >> 24);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LearnMissing3D(long seed, int ix, int iy, int iz, uint missingMask, ref byte numbers)
    {
        ref sbyte offsets = ref MemoryMarshal.GetReference(SpanUniqueOffsets3D);
        var baseX = Vector256.Create(unchecked((ulong)(uint)ix));
        var baseY = Vector256.Create(unchecked((ulong)(uint)iy));
        var baseZ = Vector256.Create(unchecked((ulong)(uint)iz));
        var startA = Vector256.Create((ulong)HashStartA);
        var startB = Vector256.Create((ulong)HashStartB);
        while (missingMask != uint.MinValue)
        {
            PackMissing4_3D(ref missingMask, ref offsets, out int id0, out int id1, out int id2, out int id3, out Vector256<ulong> ox0, out Vector256<ulong> oy0, out Vector256<ulong> oz0);
            Vector256<ulong> a0 = (baseX + ox0) ^ startA;
            Vector256<ulong> b0 = startB;
            StepPreXor(ref a0, ref b0, baseY + oy0);
            StepPreXor(ref a0, ref b0, baseZ + oz0);
            if (missingMask != uint.MinValue)
            {
                PackMissing4_3D(ref missingMask, ref offsets, out int j0, out int j1, out int j2, out int j3, out Vector256<ulong> ox1, out Vector256<ulong> oy1, out Vector256<ulong> oz1);
                Vector256<ulong> a1 = (baseX + ox1) ^ startA;
                Vector256<ulong> b1 = startB;
                StepPreXorShift(ref a1, ref b1, baseY + oy1);
                StepPreXorShift(ref a1, ref b1, baseZ + oz1);
                Finish2PreXorFast(seed, ref a0, ref a1, b0, b1);
                StoreNumbers4_3D(ref numbers, a0, id0, id1, id2, id3);
                StoreNumbers4_3D(ref numbers, a1, j0, j1, j2, j3);
            }
            else
            {
                StoreNumbers4_3D(ref numbers, Finish1PreXor(seed, a0, b0), id0, id1, id2, id3);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector256<double> EvalOneCellSameList3D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        double cx0,
        double cy0,
        double cz0,
        int listIndex,
        ref LastGroup3D last,
        Span<CellCache3D> cache,
        ref bool hasCache)
    {
        ref CellCache3D slot = ref LookupCell3D(cx0, cy0, cz0, cache, ref hasCache);
        ref byte numBase = ref slot.Numbers[0];
        uint missing = Unsafe.Add(ref MemoryMarshal.GetReference(SpanListMask3D), listIndex) & ~slot.Known;
        if (missing != uint.MinValue)
        {
            LearnMissing3D(seed, slot.X, slot.Y, slot.Z, missing, ref numBase);
            slot.Known |= missing;
        }

        ref byte list = ref Unsafe.Add(ref MemoryMarshal.GetReference(SpanListPoints3D), listIndex << 3);
        ref double constants = ref MemoryMarshal.GetReference(SpanUniqueConstants3D);
        ref double gradients = ref MemoryMarshal.GetReference(Gradients3DPadded);
        last.CellX = Vector256.Create(cx0);
        last.CellY = Vector256.Create(cy0);
        last.CellZ = Vector256.Create(cz0);
        last.ListIndex = listIndex;
        ref ReadyEntry3D entryBase = ref last.Entries[0];
        Vector256<double> value = Vector256<double>.Zero;
        for (int e = 0; e < ListWidth3D; e++)
        {
            int pid = Unsafe.Add(ref list, e);
            int cAt = pid * Components3D;
            int gAt = Unsafe.Add(ref numBase, pid) << 2;
            double c0 = Unsafe.Add(ref constants, cAt);
            double c1 = Unsafe.Add(ref constants, cAt + 1);
            double c2 = Unsafe.Add(ref constants, cAt + 2);
            double g0 = Unsafe.Add(ref gradients, gAt);
            double g1 = Unsafe.Add(ref gradients, gAt + 1);
            double g2 = Unsafe.Add(ref gradients, gAt + 2);
            ref ReadyEntry3D dst = ref Unsafe.Add(ref entryBase, e);
            dst.Cx = c0;
            dst.Cy = c1;
            dst.Cz = c2;
            dst.Gx = g0;
            dst.Gy = g1;
            dst.Gz = g2;
            value += Term3DReady(
                d0 + Vector256.Create(c0),
                d1 + Vector256.Create(c1),
                d2 + Vector256.Create(c2),
                Vector256.Create(g0),
                Vector256.Create(g1),
                Vector256.Create(g2));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector256<double> EvalOneCellMixed3D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        double cx0,
        double cy0,
        double cz0,
        int l0,
        int l1,
        int l2,
        int l3,
        Span<CellCache3D> cache,
        ref bool hasCache)
    {
        ref CellCache3D slot = ref LookupCell3D(cx0, cy0, cz0, cache, ref hasCache);
        ref byte numBase = ref slot.Numbers[0];
        ref uint maskBase = ref MemoryMarshal.GetReference(SpanListMask3D);
        uint m0 = Unsafe.Add(ref maskBase, l0);
        uint m1 = Unsafe.Add(ref maskBase, l1);
        uint m2 = Unsafe.Add(ref maskBase, l2);
        uint m3 = Unsafe.Add(ref maskBase, l3);
        uint union = m0 | m1 | m2 | m3;
        uint missing = union & ~slot.Known;
        if (missing != uint.MinValue)
        {
            LearnMissing3D(seed, slot.X, slot.Y, slot.Z, missing, ref numBase);
            slot.Known |= missing;
        }

        // UGG override: UGG7001
        // Why: Evaluates the 8-point branchless loop instead of the sparse bit loop once 10 or more union points are set, changing speed and no value.
        if (BitOperations.PopCount(union) >= 10)
        {
            return EvalFromNumbers3D(d0, d1, d2, l0, l1, l2, l3, ref numBase, ref numBase, ref numBase, ref numBase);
        }

        var laneMasks = Vector256.Create((ulong)m0, m1, m2, m3);
        ref double constants = ref MemoryMarshal.GetReference(SpanUniqueConstants3D);
        ref double gradients = ref MemoryMarshal.GetReference(Gradients3DPadded);
        Vector256<double> value = Vector256<double>.Zero;
        while (union != uint.MinValue)
        {
            int pid = BitOperations.TrailingZeroCount(union);
            union &= union - 1;
            int cAt = pid * Components3D;
            int gAt = Unsafe.Add(ref numBase, pid) << 2;
            var bit = Vector256.Create(1UL << pid);
            Vector256<double> dx = d0 + Vector256.Create(Unsafe.Add(ref constants, cAt));
            Vector256<double> dy = d1 + Vector256.Create(Unsafe.Add(ref constants, cAt + 1));
            Vector256<double> dz = d2 + Vector256.Create(Unsafe.Add(ref constants, cAt + 2));
            Vector256<double> at = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
            Vector256<double> inReach = Vector256.GreaterThan(at, Vector256<double>.Zero) & Vector256.Equals(laneMasks & bit, bit).AsDouble();
            at *= at;
            at *= at;
            value += inReach & (at * ((Vector256.Create(Unsafe.Add(ref gradients, gAt)) * dx) + (Vector256.Create(Unsafe.Add(ref gradients, gAt + 1)) * dy) + (Vector256.Create(Unsafe.Add(ref gradients, gAt + 2)) * dz)));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector256<double> EvalCachedOrBlock3D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> cz,
        int l0,
        int l1,
        int l2,
        int l3,
        ref ulong rows,
        Span<CellCache3D> cache)
    {
        Vector128<int> ix = Avx.ConvertToVector128Int32WithTruncation(cx);
        Vector128<int> iy = Avx.ConvertToVector128Int32WithTruncation(cy);
        Vector128<int> iz = Avx.ConvertToVector128Int32WithTruncation(cz);
        int x0 = ix.ToScalar();
        int y0 = iy.ToScalar();
        int z0 = iz.ToScalar();
        int x1 = ix.GetElement(1);
        int y1 = iy.GetElement(1);
        int z1 = iz.GetElement(1);
        int x2 = ix.GetElement(2);
        int y2 = iy.GetElement(2);
        int z2 = iz.GetElement(2);
        int x3 = ix.GetElement(3);
        int y3 = iy.GetElement(3);
        int z3 = iz.GetElement(3);
        int s0 = CacheSlot3D(x0, y0, z0);
        int s1 = CacheSlot3D(x1, y1, z1);
        int s2 = CacheSlot3D(x2, y2, z2);
        int s3 = CacheSlot3D(x3, y3, z3);
        ref CellCache3D cacheBase = ref MemoryMarshal.GetReference(cache);
        ref CellCache3D c0 = ref Unsafe.Add(ref cacheBase, s0);
        ref CellCache3D c1 = ref Unsafe.Add(ref cacheBase, s1);
        ref CellCache3D c2 = ref Unsafe.Add(ref cacheBase, s2);
        ref CellCache3D c3 = ref Unsafe.Add(ref cacheBase, s3);
        uint mismatch = unchecked((uint)((c0.X ^ x0) | (c0.Y ^ y0) | (c0.Z ^ z0) |
            (c1.X ^ x1) | (c1.Y ^ y1) | (c1.Z ^ z1) |
            (c2.X ^ x2) | (c2.Y ^ y2) | (c2.Z ^ z2) |
            (c3.X ^ x3) | (c3.Y ^ y3) | (c3.Z ^ z3)));
        ref uint maskBase = ref MemoryMarshal.GetReference(SpanListMask3D);
        uint m0 = Unsafe.Add(ref maskBase, l0);
        uint m1 = Unsafe.Add(ref maskBase, l1);
        uint m2 = Unsafe.Add(ref maskBase, l2);
        uint m3 = Unsafe.Add(ref maskBase, l3);
        if (mismatch != uint.MinValue)
        {
            if (!TryPopulateCache3D(seed, ix, iy, iz, s0, s1, s2, s3, ref c0, ref c1, ref c2, ref c3, m0, m1, m2, m3))
            {
                return EvalBlockPair3D(seed, d0, d1, d2, cx, cy, cz, l0, l1, l2, l3, ref rows);
            }
        }
        else if (((m0 & ~c0.Known) | (m1 & ~c1.Known) | (m2 & ~c2.Known) | (m3 & ~c3.Known)) != uint.MinValue)
        {
            EnsureFourKnown3D(seed, ref c0, ref c1, ref c2, ref c3, m0, m1, m2, m3);
        }

        return EvalFromNumbers3D(d0, d1, d2, l0, l1, l2, l3, ref c0.Numbers[0], ref c1.Numbers[0], ref c2.Numbers[0], ref c3.Numbers[0]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SlotConflicts3D(int sA, int xA, int yA, int zA, int sB, int xB, int yB, int zB)
    {
        return sA == sB && ((xA ^ xB) | (yA ^ yB) | (zA ^ zB)) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpdateCacheTag3D(ref CellCache3D slot, int x, int y, int z)
    {
        if (((slot.X ^ x) | (slot.Y ^ y) | (slot.Z ^ z)) != 0)
        {
            slot.X = x;
            slot.Y = y;
            slot.Z = z;
            slot.Known = uint.MinValue;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MergeInto3D(int dstSlot, ref uint dstMask, int srcSlot, ref uint srcMask)
    {
        // UGG override: UGG3103
        // Why: Duplicate lanes share one cache slot, so their required point masks are merged into the first lane.
        if (srcSlot == dstSlot)
        {
            dstMask |= srcMask;
            srcMask = uint.MinValue;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MergeSlotMasks3D(int s0, int s1, int s2, int s3, ref uint m0, ref uint m1, ref uint m2, ref uint m3)
    {
        MergeInto3D(s0, ref m0, s1, ref m1);
        MergeInto3D(s0, ref m0, s2, ref m2);
        MergeInto3D(s1, ref m1, s2, ref m2);
        MergeInto3D(s0, ref m0, s3, ref m3);
        MergeInto3D(s1, ref m1, s3, ref m3);
        MergeInto3D(s2, ref m2, s3, ref m3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryPopulateCache3D(
        long seed,
        Vector128<int> ix,
        Vector128<int> iy,
        Vector128<int> iz,
        int s0,
        int s1,
        int s2,
        int s3,
        ref CellCache3D c0,
        ref CellCache3D c1,
        ref CellCache3D c2,
        ref CellCache3D c3,
        uint m0,
        uint m1,
        uint m2,
        uint m3)
    {
        int x0 = ix.ToScalar();
        int y0 = iy.ToScalar();
        int z0 = iz.ToScalar();
        int x1 = ix.GetElement(1);
        int y1 = iy.GetElement(1);
        int z1 = iz.GetElement(1);
        int x2 = ix.GetElement(2);
        int y2 = iy.GetElement(2);
        int z2 = iz.GetElement(2);
        int x3 = ix.GetElement(3);
        int y3 = iy.GetElement(3);
        int z3 = iz.GetElement(3);
        uint span = unchecked((uint)(x1 - x0 + 4) | (uint)(y1 - y0 + 4) | (uint)(z1 - z0 + 4) |
            (uint)(x2 - x0 + 4) | (uint)(y2 - y0 + 4) | (uint)(z2 - z0 + 4) |
            (uint)(x3 - x0 + 4) | (uint)(y3 - y0 + 4) | (uint)(z3 - z0 + 4));
        // UGG override: UGG3102, UGG7001
        // Why: Only local quads within -4..+3 cells of lane 0 populate the cache to avoid thrashing; rejected quads fall back to EvalBlockPair3D with identical values.
        if (span > 7u ||
            SlotConflicts3D(s0, x0, y0, z0, s1, x1, y1, z1) ||
            SlotConflicts3D(s0, x0, y0, z0, s2, x2, y2, z2) ||
            SlotConflicts3D(s0, x0, y0, z0, s3, x3, y3, z3) ||
            SlotConflicts3D(s1, x1, y1, z1, s2, x2, y2, z2) ||
            SlotConflicts3D(s1, x1, y1, z1, s3, x3, y3, z3) ||
            SlotConflicts3D(s2, x2, y2, z2, s3, x3, y3, z3))
        {
            return false;
        }

        UpdateCacheTag3D(ref c0, x0, y0, z0);
        UpdateCacheTag3D(ref c1, x1, y1, z1);
        UpdateCacheTag3D(ref c2, x2, y2, z2);
        UpdateCacheTag3D(ref c3, x3, y3, z3);
        MergeSlotMasks3D(s0, s1, s2, s3, ref m0, ref m1, ref m2, ref m3);
        EnsureFourKnown3D(seed, ref c0, ref c1, ref c2, ref c3, m0, m1, m2, m3);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnsureFourKnown3D(
        long seed,
        ref CellCache3D c0,
        ref CellCache3D c1,
        ref CellCache3D c2,
        ref CellCache3D c3,
        uint m0,
        uint m1,
        uint m2,
        uint m3)
    {
        EnsureKnown3D(seed, ref c0, m0);
        EnsureKnown3D(seed, ref c1, m1);
        EnsureKnown3D(seed, ref c2, m2);
        EnsureKnown3D(seed, ref c3, m3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureKnown3D(long seed, ref CellCache3D slot, uint mask)
    {
        uint missing = mask & ~slot.Known;
        if (missing != uint.MinValue)
        {
            LearnMissing3D(seed, slot.X, slot.Y, slot.Z, missing, ref slot.Numbers[0]);
            slot.Known |= missing;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposeUnique3D(
        ref double start,
        int row0,
        int row1,
        int row2,
        int row3,
        out Vector256<double> column0,
        out Vector256<double> column1,
        out Vector256<double> column2)
    {
        var first = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)row0), Vector128.LoadUnsafe(ref start, (nuint)row2));
        var second = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)row1), Vector128.LoadUnsafe(ref start, (nuint)row3));
        column0 = UnpackLow(first, second);
        column1 = UnpackHigh(first, second);
        first = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)(row0 + 1)), Vector128.LoadUnsafe(ref start, (nuint)(row2 + 1)));
        second = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)(row1 + 1)), Vector128.LoadUnsafe(ref start, (nuint)(row3 + 1)));
        column2 = UnpackHigh(first, second);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalFromNumbers3D(
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        int l0,
        int l1,
        int l2,
        int l3,
        ref byte n0,
        ref byte n1,
        ref byte n2,
        ref byte n3)
    {
        // UGG override: UGG4002
        // Why: Every list in SpanListPoints3D holds exactly 8 byte indices, so reading ulong elements at l0..l3 stays within the table.
        ref ulong listWords = ref Unsafe.As<byte, ulong>(ref MemoryMarshal.GetReference(SpanListPoints3D));
        ulong pts0 = Unsafe.Add(ref listWords, l0);
        ulong pts1 = Unsafe.Add(ref listWords, l1);
        ulong pts2 = Unsafe.Add(ref listWords, l2);
        ulong pts3 = Unsafe.Add(ref listWords, l3);
        ref double constants = ref MemoryMarshal.GetReference(SpanUniqueConstants3D);
        ref double gradients = ref MemoryMarshal.GetReference(Gradients3DPadded);
        Vector256<double> value = Vector256<double>.Zero;
        for (int e = 0; e < ListWidth3D; e++)
        {
            int q0 = (byte)pts0;
            int q1 = (byte)pts1;
            int q2 = (byte)pts2;
            int q3 = (byte)pts3;
            pts0 >>>= 8;
            pts1 >>>= 8;
            pts2 >>>= 8;
            pts3 >>>= 8;
            TransposeUnique3D(ref constants, q0 * Components3D, q1 * Components3D, q2 * Components3D, q3 * Components3D, out Vector256<double> c0, out Vector256<double> c1, out Vector256<double> c2);
            Transpose3(
                ref gradients,
                Unsafe.Add(ref n0, q0) << 2,
                Unsafe.Add(ref n1, q1) << 2,
                Unsafe.Add(ref n2, q2) << 2,
                Unsafe.Add(ref n3, q3) << 2,
                out Vector256<double> gx,
                out Vector256<double> gy,
                out Vector256<double> gz);
            value += Term3DReady(d0 + c0, d1 + c1, d2 + c2, gx, gy, gz);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Key3D(Vector256<double> fx, Vector256<double> fy, Vector256<double> fz)
    {
        Vector256<double> q = fx + fy + fz;
        var m = Vector256.Floor(q);
        Vector256<double> f3 = m + Vector256.Create(1.0) - q;
        Vector256<ulong> key = (Vector256.GreaterThan(fx, fy).AsUInt64() & Vector256.Create(1UL)) |
            (Vector256.GreaterThan(fy, fz).AsUInt64() & Vector256.Create(2UL)) |
            (Vector256.GreaterThan(fz, f3).AsUInt64() & Vector256.Create(4UL)) |
            (Vector256.GreaterThan(f3, fx).AsUInt64() & Vector256.Create(8UL)) |
            (Vector256.GreaterThan(fx, fz).AsUInt64() & Vector256.Create(16UL)) |
            (Vector256.GreaterThan(fy, f3).AsUInt64() & Vector256.Create(32UL));
        return key + ((Bits(m) & Vector256.Create(3UL)) << 6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> LoadPackedUInt643D(int l0, int l1, int l2, int l3, ref ulong rows)
    {
        var first = Vector256.Create(
            Vector128.LoadUnsafe(ref rows, (nuint)(l0 + 2)).AsDouble(),
            Vector128.LoadUnsafe(ref rows, (nuint)(l2 + 2)).AsDouble());
        var second = Vector256.Create(
            Vector128.LoadUnsafe(ref rows, (nuint)(l1 + 2)).AsDouble(),
            Vector128.LoadUnsafe(ref rows, (nuint)(l3 + 2)).AsDouble());
        return UnpackHigh(first, second).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Finish2PreXorFast(
        long seed,
        ref Vector256<ulong> a,
        ref Vector256<ulong> b,
        Vector256<ulong> b0,
        Vector256<ulong> b1)
    {
        // Folds seed's high word into HashAfterSeed2 because b0 and b1 are overwritten immediately after that round.
        var w1 = Vector256.Create((ulong)HashBeforeSeed1);
        StepPreXor(ref a, ref b0, w1);
        StepPreXorShift(ref b, ref b1, w1);
        var w2 = Vector256.Create((ulong)HashBeforeSeed2);
        StepPreXor(ref a, ref b0, w2);
        StepPreXorShift(ref b, ref b1, w2);
        var ws = Vector256.Create((ulong)(HashAfterSeed1 ^ unchecked((uint)seed)));
        StepPreXor(ref a, ref b0, ws);
        StepPreXorShift(ref b, ref b1, ws);
        var w3 = Vector256.Create(HashAfterSeed2 ^ (unchecked((ulong)seed) >> 32));
        StepPreXor(ref a, ref b0, w3);
        StepPreXorShift(ref b, ref b1, w3);
        var w4 = Vector256.Create((ulong)HashAfterSeed3);
        StepPreXor(ref a, ref b0, w4);
        StepPreXorShift(ref b, ref b1, w4);
        var w5 = Vector256.Create((ulong)HashAfterSeed4);
        StepPreXor(ref a, ref b0, w5);
        StepPreXorShift(ref b, ref b1, w5);
        var w6 = Vector256.Create((ulong)HashAfterSeed5);
        StepPreXor(ref a, ref b0, w6);
        StepPreXorShift(ref b, ref b1, w6);
        Vector256<ulong> last = MultiplyHash(a);
        a = b0 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
        last = MultiplyHash(b);
        b = b1 ^ (last >>> 32) ^ last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pair3D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> d2,
        Vector256<ulong> wx,
        Vector256<ulong> wy,
        Vector256<ulong> wz,
        int l0,
        int l1,
        int l2,
        int l3,
        ref ulong rows,
        ref Vector256<double> value)
    {
        var byteMask = Vector256.Create(0xFFUL);
        var startA = Vector256.Create((ulong)HashStartA);
        var b0 = Vector256.Create((ulong)HashStartB);
        Vector256<ulong> b1 = b0;
        Vector256<ulong> p = LoadPackedUInt643D(l0, l1, l2, l3, ref rows);
        Vector256<ulong> a0 = (wx + (p & byteMask)) ^ startA;
        StepPreXor(ref a0, ref b0, wy + ((p >>> 8) & byteMask));
        StepPreXor(ref a0, ref b0, wz + (p >>> 16));
        p = LoadPackedUInt643D(l0 + 4, l1 + 4, l2 + 4, l3 + 4, ref rows);
        Vector256<ulong> a1 = (wx + (p & byteMask)) ^ startA;
        StepPreXorShift(ref a1, ref b1, wy + ((p >>> 8) & byteMask));
        StepPreXorShift(ref a1, ref b1, wz + (p >>> 16));
        Finish2PreXorFast(seed, ref a0, ref a1, b0, b1);
        // UGG override: UGG4002
        // Why: Every entry of rows holds three doubles followed by packed byte offsets; only the three doubles are read here.
        ref double rowDoubles = ref Unsafe.As<ulong, double>(ref rows);
        Transpose3(ref rowDoubles, l0, l1, l2, l3, out Vector256<double> c0, out Vector256<double> c1, out Vector256<double> c2);
        value += Term3DHash(d0 + c0, d1 + c1, d2 + c2, a0);
        Transpose3(ref rowDoubles, l0 + 4, l1 + 4, l2 + 4, l3 + 4, out c0, out c1, out c2);
        value += Term3DHash(d0 + c0, d1 + c1, d2 + c2, a1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Term3DHash(Vector256<double> dx, Vector256<double> dy, Vector256<double> dz, Vector256<ulong> hash)
    {
        Vector256<double> r = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
        var at = Vector256.MaxNative(r, Vector256<double>.Zero);
        at *= at;
        at *= at;
        var sign = Vector256.Create(1UL << 63);
        Vector256<ulong> four = Vector256.Create(4.0).AsUInt64();
        Vector256<ulong> other = four ^ Vector256.Create(11.0).AsUInt64();
        Vector256<ulong> s0 = hash << 32;
        Vector256<ulong> s1 = s0 + s0;
        Vector256<ulong> s2 = s1 + s1;
        Vector256<ulong> s3 = s2 + s2;
        Vector256<double> sx = (dx.AsUInt64() ^ Vector256.AndNot(sign, s2)).AsDouble();
        Vector256<double> sy = (dy.AsUInt64() ^ (s1 & sign)).AsDouble();
        Vector256<double> sz = (dz.AsUInt64() ^ (s0 & sign)).AsDouble();
        Vector256<int> rest = s3.AsInt32() ^ Vector256.Create(int.MinValue);
        Vector256<int> high = Avx2.Shuffle(rest, HighHalves);
        Vector256<ulong> belowSecond = Vector256.GreaterThan(Vector256.Create(FirstAxisLimit3D), high).AsUInt64();
        Vector256<ulong> belowThird = Vector256.GreaterThan(Vector256.Create(SecondAxisLimit3D), high).AsUInt64();
        Vector256<double> x = sx * (four ^ (other & belowSecond)).AsDouble();
        Vector256<double> y = sy * (four ^ Vector256.AndNot(other & belowThird, belowSecond)).AsDouble();
        Vector256<double> z = sz * (four ^ Vector256.AndNot(other, belowThird)).AsDouble();
        return at * (x + y + z);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SinglyAt3D(long seed, ref double px, ref double py, ref double pz, Span<double> destination, int at)
    {
        for (int lane = 0; lane < destination.Length; lane++)
        {
            nuint index = (nuint)(at + lane);
            destination[lane] = Noise(seed, Unsafe.Add(ref px, index), Unsafe.Add(ref py, index), Unsafe.Add(ref pz, index));
        }
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Many3D128(long seed, ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int at = 0;
        ref double px = ref MemoryMarshal.GetReference(x);
        ref double py = ref MemoryMarshal.GetReference(y);
        ref double pz = ref MemoryMarshal.GetReference(z);
        ref double po = ref MemoryMarshal.GetReference(destination);
        ref byte pick = ref MemoryMarshal.GetReference(SpanPick3D);
        ref ulong rows = ref MemoryMarshal.GetReference(SpanRows3D);
        var last = new LastGroup3D128 { ListIndex = -1 };
        Span<CellCache3D> cache = stackalloc CellCache3D[SpanCacheSlots];
        bool hasCache = false;
        for (; at <= destination.Length - width;)
        {
            var vx = Vector128.LoadUnsafe(ref px, (nuint)at);
            var vy = Vector128.LoadUnsafe(ref py, (nuint)at);
            var vz = Vector128.LoadUnsafe(ref pz, (nuint)at);
            at = EvaluatePair3D128(seed, vx, vy, vz, ref px, ref py, ref pz, ref pick, ref rows, ref last, cache, ref hasCache, ref po, at, destination);
        }

        if (at < destination.Length)
        {
            destination[at] = Noise(seed, x[at], y[at], z[at]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EvaluatePair3D128(
        long seed,
        Vector128<double> x,
        Vector128<double> y,
        Vector128<double> z,
        ref double px,
        ref double py,
        ref double pz,
        ref byte pick,
        ref ulong rows,
        ref LastGroup3D128 last,
        Span<CellCache3D> cache,
        ref bool hasCache,
        ref double po,
        int at,
        Span<double> destination)
    {
        int width = Vector128<double>.Count;
        Span<double> slice = destination.Slice(at, width);
        Vector128<double> st = (x + y + z) * Vector128.Create(STRETCH_3D);
        Vector128<double> xs = x + st;
        Vector128<double> ys = y + st;
        Vector128<double> zs = z + st;
        var cx = Vector128.Floor(xs);
        var cy = Vector128.Floor(ys);
        var cz = Vector128.Floor(zs);
        Vector128<double> fx = xs - cx;
        Vector128<double> fy = ys - cy;
        Vector128<double> fz = zs - cz;
        var half = Vector128.Create(0.5);
        var zone = Vector128.Create(CornerZone2D);
        uint taken = Vector128.LessThan(Vector128.Abs(cx) + Vector128.Abs(cy) + Vector128.Abs(cz), Vector128.Create(IndexLimit)).ExtractMostSignificantBits();
        uint corner = (Vector128.GreaterThan(Vector128.Abs(fx - half), zone) &
            Vector128.GreaterThan(Vector128.Abs(fy - half), zone) &
            Vector128.GreaterThan(Vector128.Abs(fz - half), zone)).ExtractMostSignificantBits();
        if (taken == AllTwoLanes && corner == uint.MinValue)
        {
            Vector128<ulong> key = Key3D128(fx, fy, fz);
            int l0 = Unsafe.Add(ref pick, (nuint)key.ToScalar());
            int l1 = Unsafe.Add(ref pick, (nuint)key.GetElement(1));
            Vector128<double> sq = (cx + cy + cz) * Vector128.Create(SQUISH_3D);
            Vector128<double> d0 = x - (cx + sq);
            Vector128<double> d1 = y - (cy + sq);
            Vector128<double> d2 = z - (cz + sq);
            if (!hasCache && (Vector128.Equals(cx, Vector128.Create(cx.ToScalar())) & Vector128.Equals(cy, Vector128.Create(cy.ToScalar())) & Vector128.Equals(cz, Vector128.Create(cz.ToScalar()))).ExtractMostSignificantBits() != AllTwoLanes)
            {
                return RunScattered3D128(seed, ref px, ref py, ref pz, ref po, ref pick, ref rows, at, destination);
            }

            Vector128<double> value = DispatchPair3D128(seed, d0, d1, d2, cx, cy, cz, l0, l1, ref rows, ref last, cache, ref hasCache);
            if (Vector128.Equals(value, Vector128<double>.Zero) == Vector128<double>.Zero)
            {
                (value * Vector128.Create(NORM_3D)).StoreUnsafe(ref po, (nuint)at);
            }
            else
            {
                Singly3D128(seed, x, y, z, slice);
            }
        }
        else
        {
            Singly3D128(seed, x, y, z, slice);
        }

        return at + width;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int RunScattered3D128(
        long seed,
        ref double px,
        ref double py,
        ref double pz,
        ref double po,
        ref byte pick,
        ref ulong rows,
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
            Vector128<double> st = (x + y + z) * Vector128.Create(STRETCH_3D);
            Vector128<double> xs = x + st;
            Vector128<double> ys = y + st;
            Vector128<double> zs = z + st;
            var cx = Vector128.Floor(xs);
            var cy = Vector128.Floor(ys);
            var cz = Vector128.Floor(zs);
            Vector128<double> fx = xs - cx;
            Vector128<double> fy = ys - cy;
            Vector128<double> fz = zs - cz;
            uint taken = Vector128.LessThan(Vector128.Abs(cx) + Vector128.Abs(cy) + Vector128.Abs(cz), limit).ExtractMostSignificantBits();
            uint corner = (Vector128.GreaterThan(Vector128.Abs(fx - half), zone) &
                Vector128.GreaterThan(Vector128.Abs(fy - half), zone) &
                Vector128.GreaterThan(Vector128.Abs(fz - half), zone)).ExtractMostSignificantBits();
            if (taken == AllTwoLanes && corner == uint.MinValue)
            {
                if ((Vector128.Equals(cx, Vector128.Create(cx.ToScalar())) & Vector128.Equals(cy, Vector128.Create(cy.ToScalar())) & Vector128.Equals(cz, Vector128.Create(cz.ToScalar()))).ExtractMostSignificantBits() == AllTwoLanes)
                {
                    keepGoing = false;
                }
                else
                {
                    EvalScatteredPair3D128(seed, x, y, z, cx, cy, cz, fx, fy, fz, ref pick, ref rows, ref po, at, destination);
                    at += width;
                }
            }
            else
            {
                Singly3D128(seed, x, y, z, destination.Slice(at, width));
                at += width;
            }
        }

        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EvalScatteredPair3D128(
        long seed,
        Vector128<double> x,
        Vector128<double> y,
        Vector128<double> z,
        Vector128<double> cx,
        Vector128<double> cy,
        Vector128<double> cz,
        Vector128<double> fx,
        Vector128<double> fy,
        Vector128<double> fz,
        ref byte pick,
        ref ulong rows,
        ref double po,
        int at,
        Span<double> destination)
    {
        Vector128<ulong> key = Key3D128(fx, fy, fz);
        int r0 = Unsafe.Add(ref pick, (nuint)key.ToScalar()) << 5;
        int r1 = Unsafe.Add(ref pick, (nuint)key.GetElement(1)) << 5;
        Vector128<double> sq = (cx + cy + cz) * Vector128.Create(SQUISH_3D);
        Vector128<double> d0 = x - (cx + sq);
        Vector128<double> d1 = y - (cy + sq);
        Vector128<double> d2 = z - (cz + sq);
        var bias = Vector128.Create(IntegerBits - 1.0);
        Vector128<ulong> wx = (cx + bias).AsUInt64();
        Vector128<ulong> wy = (cy + bias).AsUInt64();
        Vector128<ulong> wz = (cz + bias).AsUInt64();
        Vector128<double> value = Vector128<double>.Zero;
        int rowSpan = ListWidth3D * Vector256<double>.Count;
        int pairStep = EntriesTogether * Vector256<double>.Count;
        for (int e = 0; e < rowSpan; e += pairStep)
        {
            Pair3D128(seed, d0, d1, d2, wx, wy, wz, r0 + e, r1 + e, ref rows, ref value);
        }

        if (Vector128.Equals(value, Vector128<double>.Zero) == Vector128<double>.Zero)
        {
            (value * Vector128.Create(NORM_3D)).StoreUnsafe(ref po, (nuint)at);
        }
        else
        {
            Singly3D128(seed, x, y, z, destination.Slice(at, Vector128<double>.Count));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> DispatchPair3D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> cx,
        Vector128<double> cy,
        Vector128<double> cz,
        int l0,
        int l1,
        ref ulong rows,
        ref LastGroup3D128 last,
        Span<CellCache3D> cache,
        ref bool hasCache)
    {
        bool oneList = l0 == l1;
        if (oneList && l0 == last.ListIndex && (Vector128.Equals(cx, last.CellX) & Vector128.Equals(cy, last.CellY) & Vector128.Equals(cz, last.CellZ)).ExtractMostSignificantBits() == AllTwoLanes)
        {
            return EvalCachedGroup3D128(d0, d1, d2, ref last);
        }

        double cx0 = cx.ToScalar();
        double cy0 = cy.ToScalar();
        double cz0 = cz.ToScalar();
        return (Vector128.Equals(cx, Vector128.Create(cx0)) & Vector128.Equals(cy, Vector128.Create(cy0)) & Vector128.Equals(cz, Vector128.Create(cz0))).ExtractMostSignificantBits() == AllTwoLanes
            ? EvalOneCell3D128(seed, d0, d1, d2, cx0, cy0, cz0, l0, l1, oneList, ref last, cache, ref hasCache)
            : EvalCachedOrBlock3D128(seed, d0, d1, d2, cx, cy, cz, l0, l1, ref rows, cache);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> EvalOneCell3D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        double cx0,
        double cy0,
        double cz0,
        int l0,
        int l1,
        bool oneList,
        ref LastGroup3D128 last,
        Span<CellCache3D> cache,
        ref bool hasCache)
    {
        return oneList
            ? EvalOneCellSameList3D128(seed, d0, d1, d2, cx0, cy0, cz0, l0, ref last, cache, ref hasCache)
            : EvalOneCellMixed3D128(seed, d0, d1, d2, cx0, cy0, cz0, l0, l1, cache, ref hasCache);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> EvalCachedGroup3D128(Vector128<double> d0, Vector128<double> d1, Vector128<double> d2, ref LastGroup3D128 last)
    {
        Vector128<double> value = Vector128<double>.Zero;
        for (int e = 0; e < ListWidth3D; e++)
        {
            ref readonly ReadyEntry3D entry = ref last.Entries[e];
            value += Term3DReady128(d0 + Vector128.Create(entry.Cx), d1 + Vector128.Create(entry.Cy), d2 + Vector128.Create(entry.Cz), Vector128.Create(entry.Gx), Vector128.Create(entry.Gy), Vector128.Create(entry.Gz));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> Term3DReady128(
        Vector128<double> dx,
        Vector128<double> dy,
        Vector128<double> dz,
        Vector128<double> gx,
        Vector128<double> gy,
        Vector128<double> gz)
    {
        Vector128<double> at = Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
        var inReach = Vector128.GreaterThan(at, Vector128<double>.Zero);
        at *= at;
        at *= at;
        return inReach & (at * ((gx * dx) + (gy * dy) + (gz * dz)));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void LearnMissing3D128(long seed, int ix, int iy, int iz, uint missingMask, Span<byte> numbers)
    {
        ReadOnlySpan<sbyte> offsets = SpanUniqueOffsets3D;
        var baseX = Vector128.Create(unchecked((ulong)(uint)ix));
        var baseY = Vector128.Create(unchecked((ulong)(uint)iy));
        var baseZ = Vector128.Create(unchecked((ulong)(uint)iz));
        var startA = Vector128.Create((ulong)HashStartA);
        var startB = Vector128.Create((ulong)HashStartB);
        Span<int> ids = stackalloc int[Vector128<ulong>.Count];
        while (missingMask != uint.MinValue)
        {
            int count = 0;
            Vector128<ulong> ox = Vector128<ulong>.Zero;
            Vector128<ulong> oy = Vector128<ulong>.Zero;
            Vector128<ulong> oz = Vector128<ulong>.Zero;
            while (count < Vector128<ulong>.Count && missingMask != uint.MinValue)
            {
                int pid = BitOperations.TrailingZeroCount(missingMask);
                missingMask &= missingMask - 1;
                ids[count] = pid;
                ox = ox.WithElement(count, unchecked((ulong)offsets[pid * Components3D]));
                oy = oy.WithElement(count, unchecked((ulong)offsets[(pid * Components3D) + 1]));
                oz = oz.WithElement(count, unchecked((ulong)offsets[(pid * Components3D) + 2]));
                count++;
            }

            Vector128<ulong> a = (baseX + ox) ^ startA;
            Vector128<ulong> b = startB;
            StepPreXor128(ref a, ref b, baseY + oy);
            StepPreXor128(ref a, ref b, baseZ + oz);
            Vector128<ulong> hash = Finish1PreXor128(seed, a, b);
            for (int lane = 0; lane < count; lane++)
            {
                uint h = (uint)hash[lane];
                numbers[ids[lane]] = (byte)(((h >> 8) * 24u) >> 24);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalOneCellSameList3D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        double cx0,
        double cy0,
        double cz0,
        int listIndex,
        ref LastGroup3D128 last,
        Span<CellCache3D> cache,
        ref bool hasCache)
    {
        ref CellCache3D slot = ref LookupCell3D(cx0, cy0, cz0, cache, ref hasCache);
        Span<byte> numbers = slot.Numbers;
        uint missing = SpanListMask3D[listIndex] & ~slot.Known;
        if (missing != uint.MinValue)
        {
            LearnMissing3D128(seed, slot.X, slot.Y, slot.Z, missing, numbers);
            slot.Known |= missing;
        }

        ReadOnlySpan<byte> list = SpanListPoints3D.Slice(listIndex << 3, ListWidth3D);
        ReadOnlySpan<double> constants = SpanUniqueConstants3D;
        ReadOnlySpan<double> gradients = Gradients3DPadded;
        last.CellX = Vector128.Create(cx0);
        last.CellY = Vector128.Create(cy0);
        last.CellZ = Vector128.Create(cz0);
        last.ListIndex = listIndex;
        for (int e = 0; e < ListWidth3D; e++)
        {
            int pid = list[e];
            int cAt = pid * Components3D;
            int gAt = numbers[pid] << 2;
            last.Entries[e] = new ReadyEntry3D
            {
                Cx = constants[cAt],
                Cy = constants[cAt + 1],
                Cz = constants[cAt + 2],
                Gx = gradients[gAt],
                Gy = gradients[gAt + 1],
                Gz = gradients[gAt + 2],
            };
        }

        return EvalCachedGroup3D128(d0, d1, d2, ref last);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalOneCellMixed3D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        double cx0,
        double cy0,
        double cz0,
        int l0,
        int l1,
        Span<CellCache3D> cache,
        ref bool hasCache)
    {
        ref CellCache3D slot = ref LookupCell3D(cx0, cy0, cz0, cache, ref hasCache);
        Span<byte> numbers = slot.Numbers;
        ReadOnlySpan<uint> masks = SpanListMask3D;
        uint m0 = masks[l0];
        uint m1 = masks[l1];
        uint union = m0 | m1;
        uint missing = union & ~slot.Known;
        if (missing != uint.MinValue)
        {
            LearnMissing3D128(seed, slot.X, slot.Y, slot.Z, missing, numbers);
            slot.Known |= missing;
        }

        var laneMasks = Vector128.Create((ulong)m0, m1);
        ReadOnlySpan<double> constants = SpanUniqueConstants3D;
        ReadOnlySpan<double> gradients = Gradients3DPadded;
        Vector128<double> value = Vector128<double>.Zero;
        while (union != uint.MinValue)
        {
            int pid = BitOperations.TrailingZeroCount(union);
            union &= union - 1;
            int cAt = pid * Components3D;
            int gAt = numbers[pid] << 2;
            var bit = Vector128.Create(1UL << pid);
            Vector128<double> dx = d0 + Vector128.Create(constants[cAt]);
            Vector128<double> dy = d1 + Vector128.Create(constants[cAt + 1]);
            Vector128<double> dz = d2 + Vector128.Create(constants[cAt + 2]);
            Vector128<double> at = Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
            Vector128<double> inReach = Vector128.GreaterThan(at, Vector128<double>.Zero) & Vector128.Equals(laneMasks & bit, bit).AsDouble();
            at *= at;
            at *= at;
            value += inReach & (at * ((Vector128.Create(gradients[gAt]) * dx) + (Vector128.Create(gradients[gAt + 1]) * dy) + (Vector128.Create(gradients[gAt + 2]) * dz)));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalCachedOrBlock3D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> cx,
        Vector128<double> cy,
        Vector128<double> cz,
        int l0,
        int l1,
        ref ulong rows,
        Span<CellCache3D> cache)
    {
        int x0 = (int)cx[0];
        int y0 = (int)cy[0];
        int z0 = (int)cz[0];
        int x1 = (int)cx[1];
        int y1 = (int)cy[1];
        int z1 = (int)cz[1];
        ref CellCache3D c0 = ref cache[CacheSlot3D(x0, y0, z0)];
        ref CellCache3D c1 = ref cache[CacheSlot3D(x1, y1, z1)];
        bool tagsMatch = c0.X == x0 && c0.Y == y0 && c0.Z == z0 && c1.X == x1 && c1.Y == y1 && c1.Z == z1;
        ReadOnlySpan<uint> masks = SpanListMask3D;
        return tagsMatch && ((masks[l0] & ~c0.Known) | (masks[l1] & ~c1.Known)) == uint.MinValue
            ? EvalFromNumbers3D128(d0, d1, d2, l0, l1, ref rows, c0.Numbers, c1.Numbers)
            : EvalBlockPair3D128(seed, d0, d1, d2, cx, cy, cz, l0, l1, ref rows);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> EvalFromNumbers3D128(
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        int l0,
        int l1,
        ref ulong rows,
        ReadOnlySpan<byte> n0,
        ReadOnlySpan<byte> n1)
    {
        int r0 = l0 << 5;
        int r1 = l1 << 5;
        ReadOnlySpan<byte> p0 = SpanListPoints3D.Slice(l0 << 3, ListWidth3D);
        ReadOnlySpan<byte> p1 = SpanListPoints3D.Slice(l1 << 3, ListWidth3D);
        ref double gradients = ref MemoryMarshal.GetReference(Gradients3DPadded);
        Vector128<double> value = Vector128<double>.Zero;
        for (int e = 0; e < ListWidth3D; e++)
        {
            int step = e << 2;
            Transpose128(ref rows, r0 + step, r1 + step, out Vector128<double> c0, out Vector128<double> c1, out Vector128<double> c2, out Vector128<double> _);
            Transpose3_128(ref gradients, n0[p0[e]] << 2, n1[p1[e]] << 2, out Vector128<double> gx, out Vector128<double> gy, out Vector128<double> gz);
            value += Term3DReady128(d0 + c0, d1 + c1, d2 + c2, gx, gy, gz);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalBlockPair3D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<double> cx,
        Vector128<double> cy,
        Vector128<double> cz,
        int l0,
        int l1,
        ref ulong rows)
    {
        var bias = Vector128.Create(IntegerBits - 1.0);
        Vector128<ulong> wx = (cx + bias).AsUInt64();
        Vector128<ulong> wy = (cy + bias).AsUInt64();
        Vector128<ulong> wz = (cz + bias).AsUInt64();
        int r0 = l0 << 5;
        int r1 = l1 << 5;
        Vector128<double> value = Vector128<double>.Zero;
        int rowSpan = ListWidth3D * Vector256<double>.Count;
        int pairStep = EntriesTogether * Vector256<double>.Count;
        for (int e = 0; e < rowSpan; e += pairStep)
        {
            Pair3D128(seed, d0, d1, d2, wx, wy, wz, r0 + e, r1 + e, ref rows, ref value);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Key3D128(Vector128<double> fx, Vector128<double> fy, Vector128<double> fz)
    {
        Vector128<double> q = fx + fy + fz;
        var m = Vector128.Floor(q);
        Vector128<double> f3 = m + Vector128.Create(1.0) - q;
        Vector128<ulong> key = (Vector128.GreaterThan(fx, fy).AsUInt64() & Vector128.Create(1UL)) |
            (Vector128.GreaterThan(fy, fz).AsUInt64() & Vector128.Create(2UL)) |
            (Vector128.GreaterThan(fz, f3).AsUInt64() & Vector128.Create(4UL)) |
            (Vector128.GreaterThan(f3, fx).AsUInt64() & Vector128.Create(8UL)) |
            (Vector128.GreaterThan(fx, fz).AsUInt64() & Vector128.Create(16UL)) |
            (Vector128.GreaterThan(fy, f3).AsUInt64() & Vector128.Create(32UL));
        return key + ((Bits128(m) & Vector128.Create(3UL)) << 6);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadEntry3D128(
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<ulong> wx,
        Vector128<ulong> wy,
        Vector128<ulong> wz,
        int l0,
        int l1,
        ref ulong rows,
        out Vector128<double> dx,
        out Vector128<double> dy,
        out Vector128<double> dz,
        out Vector128<ulong> a,
        out Vector128<ulong> yWord,
        out Vector128<ulong> zWord)
    {
        Transpose128(ref rows, l0, l1, out Vector128<double> c0, out Vector128<double> c1, out Vector128<double> c2, out Vector128<double> packed);
        dx = d0 + c0;
        dy = d1 + c1;
        dz = d2 + c2;
        Vector128<ulong> p = packed.AsUInt64();
        var byteMask = Vector128.Create(0xFFUL);
        a = (wx + (p & byteMask)) ^ Vector128.Create((ulong)HashStartA);
        yWord = wy + ((p >>> 8) & byteMask);
        zWord = wz + ((p >>> 16) & byteMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pair3D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> d2,
        Vector128<ulong> wx,
        Vector128<ulong> wy,
        Vector128<ulong> wz,
        int l0,
        int l1,
        ref ulong rows,
        ref Vector128<double> value)
    {
        var b0 = Vector128.Create((ulong)HashStartB);
        Vector128<ulong> b1 = b0;
        LoadEntry3D128(d0, d1, d2, wx, wy, wz, l0, l1, ref rows, out Vector128<double> x0, out Vector128<double> y0, out Vector128<double> z0, out Vector128<ulong> a0, out Vector128<ulong> ya, out Vector128<ulong> za);
        LoadEntry3D128(d0, d1, d2, wx, wy, wz, l0 + 4, l1 + 4, ref rows, out Vector128<double> x1, out Vector128<double> y1, out Vector128<double> z1, out Vector128<ulong> a1, out Vector128<ulong> yb, out Vector128<ulong> zb);
        StepPreXor128(ref a0, ref b0, ya);
        StepPreXor128(ref a1, ref b1, yb);
        StepPreXor128(ref a0, ref b0, za);
        StepPreXor128(ref a1, ref b1, zb);
        Finish2PreXor128(seed, ref a0, ref a1, b0, b1);
        value += Term3DHash128(x0, y0, z0, a0);
        value += Term3DHash128(x1, y1, z1, a1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> Term3DHash128(Vector128<double> dx, Vector128<double> dy, Vector128<double> dz, Vector128<ulong> hash)
    {
        Vector128<double> at = Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
        var inReach = Vector128.GreaterThan(at, Vector128<double>.Zero);
        at *= at;
        at *= at;
        var sign = Vector128.Create(1UL << 63);
        Vector128<ulong> four = Vector128.Create(4.0).AsUInt64();
        Vector128<ulong> other = four ^ Vector128.Create(11.0).AsUInt64();
        Vector128<int> rest = (hash << 35).AsInt32() ^ Vector128.Create(int.MinValue);
        Vector128<int> high = Sse2.IsSupported ? Sse2.Shuffle(rest, HighHalves) : Vector128.Create(rest[1], rest[1], rest[3], rest[3]);
        Vector128<ulong> belowSecond = Vector128.GreaterThan(Vector128.Create(FirstAxisLimit3D), high).AsUInt64();
        Vector128<ulong> belowThird = Vector128.GreaterThan(Vector128.Create(SecondAxisLimit3D), high).AsUInt64();
        Vector128<double> x = dx * (four ^ (other & belowSecond) ^ Vector128.AndNot(sign, hash << 34)).AsDouble();
        Vector128<double> y = dy * (four ^ Vector128.AndNot(other & belowThird, belowSecond) ^ ((hash << 33) & sign)).AsDouble();
        Vector128<double> z = dz * (four ^ Vector128.AndNot(other, belowThird) ^ ((hash << 32) & sign)).AsDouble();
        return inReach & (at * (x + y + z));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Singly3D128(long seed, Vector128<double> x, Vector128<double> y, Vector128<double> z, Span<double> destination)
    {
        for (int lane = 0; lane < destination.Length; lane++)
        {
            destination[lane] = Noise(seed, x[lane], y[lane], z[lane]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew3D(ref Points points, out Skewed skewed, out uint taken)
    {
        Vector256<double> stretch = (points.X + points.Y + points.Z) * Vector256.Create(STRETCH_3D);
        Vector256<double> xs = points.X + stretch;
        Vector256<double> ys = points.Y + stretch;
        Vector256<double> zs = points.Z + stretch;
        skewed = default;
        skewed.CellX = Vector256.Floor(xs);
        skewed.CellY = Vector256.Floor(ys);
        skewed.CellZ = Vector256.Floor(zs);

        // Adding 0.0 makes a sum of -0.0 the 0.0 that the single call's conversion of an int gives.
        Vector256<double> sum = skewed.CellX + skewed.CellY + skewed.CellZ + Vector256<double>.Zero;
        Vector256<double> squish = sum * Vector256.Create(SQUISH_3D);
        skewed.DistanceX = points.X - (skewed.CellX + squish);
        skewed.DistanceY = points.Y - (skewed.CellY + squish);
        skewed.DistanceZ = points.Z - (skewed.CellZ + squish);
        skewed.FractionX = xs - skewed.CellX;
        skewed.FractionY = ys - skewed.CellY;
        skewed.FractionZ = zs - skewed.CellZ;
        var limit = Vector256.Create(LaneLimit);
        taken = (Vector256.LessThan(Vector256.Abs(sum), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellX), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellY), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellZ), limit)).ExtractMostSignificantBits();
    }

    private static bool Group3D(long seed, ref Points points, ref GridCell last, out Vector256<double> values)
    {
        // Four points. False if one of them needs the single call: its cell is out of the lanes' range, or its sum is
        // zero, which the single call checks.
        values = default;
        Skew3D(ref points, out Skewed skewed, out uint taken);
        uint all = (1u << Vector256<double>.Count) - 1;

        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate these points with the single call, which gives or refuses each.
        if (taken != all)
        {
            return false;
        }

        // The box of each lane, as Part gives it for a fraction from 0 to 1.
        var parts = Vector256.Create((double)Boxes3D);
        var mostPart = Vector256.Create(Boxes3D - 1.0);
        var boxX = Vector256.MinNative(Vector256.Floor(skewed.FractionX * parts), mostPart);
        var boxY = Vector256.MinNative(Vector256.Floor(skewed.FractionY * parts), mostPart);
        var boxZ = Vector256.MinNative(Vector256.Floor(skewed.FractionZ * parts), mostPart);
        Vector256<double> box = boxX + (parts * (boxY + (parts * boxZ)));
        Vector256<ulong> boxes = Bits(box) & Vector256.Create((ulong)uint.MaxValue);
        Vector256<double> oneCell = Vector256.Equals(skewed.CellX, Vector256.Create(skewed.CellX.ToScalar())) & Vector256.Equals(skewed.CellY, Vector256.Create(skewed.CellY.ToScalar())) & Vector256.Equals(skewed.CellZ, Vector256.Create(skewed.CellZ.ToScalar()));
        Vector256<double> value = oneCell.ExtractMostSignificantBits() == all
            ? Together3D(seed, ref skewed, boxes, ref last)
            : Apart3D(seed, ref skewed, boxes);
        values = Scaled(Components3D, value);
        return Vector256.Equals(value, Vector256<double>.Zero) == Vector256<double>.Zero;
    }

    [SkipLocalsInit]
    private static Vector256<double> Together3D(long seed, ref Skewed skewed, Vector256<ulong> boxes, ref GridCell last)
    {
        // The points of the four lanes' boxes, each once, in ascending order, which is the order of every list.
        double cellX = skewed.CellX.ToScalar();
        double cellY = skewed.CellY.ToScalar();
        double cellZ = skewed.CellZ.ToScalar();
        // UGG override: UGG3103
        // Why: The last group's cell is kept with its numbers, and another cell starts with none: nothing is lost.
        if (last.X != cellX || last.Y != cellY || last.Z != cellZ)
        {
            last = default;
            last.X = cellX;
            last.Y = cellY;
            last.Z = cellZ;
        }

        Span<int> listed = stackalloc int[RowPlaces3D.Length];
        Span<int> unknown = stackalloc int[RowPlaces3D.Length];
        Span<byte> numbers = last.Numbers;
        ReadOnlySpan<byte> places = RowPlaces3D;
        int count = Listed3D(boxes, numbers, listed, unknown, out int missing);

        if (!unknown[..missing].IsEmpty)
        {
            Learn3D(seed, ref last, unknown[..missing], numbers);
        }

        ReadOnlySpan<double> constants = RowConstants3D;
        ReadOnlySpan<double> gradients = Gradients3D;
        Vector256<double> value = Vector256<double>.Zero;
        foreach (int point in listed[..count])
        {
            ReadOnlySpan<double> constant = constants.Slice(point * Components3D, Components3D);
            ReadOnlySpan<double> gradient = gradients.Slice((numbers[places[point]] - 1) * Components3D, Components3D);
            Vector256<double> dx = skewed.DistanceX + Vector256.Create(constant[0]);
            Vector256<double> dy = skewed.DistanceY + Vector256.Create(constant[1]);
            Vector256<double> dz = skewed.DistanceZ + Vector256.Create(constant[2]);
            var attn = Vector256.MaxNative(Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz), Vector256<double>.Zero);
            attn *= attn;
            value += attn * attn * ((Vector256.Create(gradient[0]) * dx) + (Vector256.Create(gradient[1]) * dy) + (Vector256.Create(gradient[2]) * dz));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Listed3D(Vector256<ulong> boxes, ReadOnlySpan<byte> numbers, Span<int> listed, Span<int> unknown, out int missing)
    {
        // Writes the points of the four boxes, and those of them whose numbers are not known.
        ReadOnlySpan<ulong> boxPoints = BoxPoints3D;
        ReadOnlySpan<byte> places = RowPlaces3D;
        int count = 0;
        missing = 0;
        for (int word = 0; word < BoxWords3D; word++)
        {
            ulong bits = 0;
            for (int lane = 0; lane < Vector256<ulong>.Count; lane++)
            {
                bits |= boxPoints[((int)boxes[lane] * BoxWords3D) + word];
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
    private static Vector256<double> Apart3D(long seed, ref Skewed skewed, Vector256<ulong> boxes)
    {
        // Each lane's points in reach, found as the single call finds them.
        int width = Vector256<double>.Count;
        int most = MostBlocks3D * width;
        Span<int> reach = stackalloc int[most * width];
        reach.Clear();
        Span<int> starts = stackalloc int[width];
        Span<int> found = stackalloc int[width];
        ReadOnlySpan<double> constants = Constants3D;
        int steps = 0;
        for (int lane = 0; lane < width; lane++)
        {
            int box = (int)boxes[lane];
            starts[lane] = BoxStart3D[box] * width * Components3D;
            found[lane] = Reach(constants.Slice(starts[lane], BoxBlocks3D[box] * width * Components3D), reach.Slice(lane * most, most), skewed.DistanceX[lane], skewed.DistanceY[lane], skewed.DistanceZ[lane]);

            steps = Math.Max(steps, found[lane]);
        }

        var counts = Vector256.Create((double)found[0], found[1], found[2], found[3]);
        Vector256<double> value = Vector256<double>.Zero;

        // Two entries of every lane at a time, so that their hashes run at once.
        for (int step = 0; step < steps; step += EntriesTogether)
        {
            Entry3D(ref skewed, starts, reach, step, out Term3D first);
            Entry3D(ref skewed, starts, reach, step + 1, out Term3D second);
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
            Vector256<ulong> state0 = Mixed(a0, b0, seed);
            Vector256<ulong> state1 = Mixed(a1, b1, seed);

            // A lane past the end of its list gets +0.0, which changes no bit.
            value += Vector256.LessThan(Vector256.Create((double)step), counts) & Value3D(state0, ref first);
            value += Vector256.LessThan(Vector256.Create(step + 1.0), counts) & Value3D(state1, ref second);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Entry3D(ref Skewed skewed, ReadOnlySpan<int> starts, ReadOnlySpan<int> reach, int step, out Term3D term)
    {
        // The distances and the lattice coordinates of one point in reach of each lane. A lane whose list has ended gets
        // some entry of the list, and its term is left out.
        int width = Vector256<double>.Count;
        int most = MostBlocks3D * width;
        int at = step < most ? step : 0;
        int entry0 = starts[0] + reach[at];
        int entry1 = starts[1] + reach[most + at];
        int entry2 = starts[2] + reach[(most * 2) + at];
        int entry3 = starts[3] + reach[(most * 3) + at];
        ReadOnlySpan<double> constants = Constants3D;
        ReadOnlySpan<sbyte> offsets = Offsets3D;
        term.DistanceX = skewed.DistanceX + Vector256.Create(constants[entry0 + (width * 0)], constants[entry1 + (width * 0)], constants[entry2 + (width * 0)], constants[entry3 + (width * 0)]);
        term.DistanceY = skewed.DistanceY + Vector256.Create(constants[entry0 + (width * 1)], constants[entry1 + (width * 1)], constants[entry2 + (width * 1)], constants[entry3 + (width * 1)]);
        term.DistanceZ = skewed.DistanceZ + Vector256.Create(constants[entry0 + (width * 2)], constants[entry1 + (width * 2)], constants[entry2 + (width * 2)], constants[entry3 + (width * 2)]);
        term.WordX = Bits(skewed.CellX) + Vector256.Create(offsets[entry0 + (width * 0)], offsets[entry1 + (width * 0)], offsets[entry2 + (width * 0)], offsets[entry3 + (width * 0)]).AsUInt64();
        term.WordY = Bits(skewed.CellY) + Vector256.Create(offsets[entry0 + (width * 1)], offsets[entry1 + (width * 1)], offsets[entry2 + (width * 1)], offsets[entry3 + (width * 1)]).AsUInt64();
        term.WordZ = Bits(skewed.CellZ) + Vector256.Create(offsets[entry0 + (width * 2)], offsets[entry1 + (width * 2)], offsets[entry2 + (width * 2)], offsets[entry3 + (width * 2)]).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Value3D(Vector256<ulong> state, ref Term3D term)
    {
        // The term of a point that is in reach, as Reach found it.
        Gradient3D(state, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz);
        Vector256<double> dx = term.DistanceX;
        Vector256<double> dy = term.DistanceY;
        Vector256<double> dz = term.DistanceZ;
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
        attn *= attn;
        return attn * attn * ((gx * dx) + (gy * dy) + (gz * dz));
    }

    /// <summary>One point of each lane: its distances and its lattice coordinates.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Term3D
    {
        public Vector256<double> DistanceX;
        public Vector256<double> DistanceY;
        public Vector256<double> DistanceZ;
        public Vector256<ulong> WordX;
        public Vector256<ulong> WordY;
        public Vector256<ulong> WordZ;
    }

    /// <summary>Storage for up to 32 lattice-point gradient numbers of a cached 3D cell.</summary>
    [InlineArray(32)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Numbers32
    {
        private byte first;
    }

    /// <summary>A cached 3D cell in the per-call stack cache.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct CellCache3D
    {
        public int X;
        public int Y;
        public int Z;
        public uint Known;
        public Numbers32 Numbers;
    }

    /// <summary>Ready constants and gradient for one entry of a cached 3D list.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct ReadyEntry3D
    {
        public double Cx;
        public double Cy;
        public double Cz;
        public double Gx;
        public double Gy;
        public double Gz;
    }

    /// <summary>Storage for the 8 ready entries of a cached 3D list.</summary>
    [InlineArray(ListWidth3D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct ReadyEntries3D
    {
        private ReadyEntry3D first;
    }

    /// <summary>The last single-cell, single-list 3D group with ready constants and gradients.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct LastGroup3D
    {
        public Vector256<double> CellX;
        public Vector256<double> CellY;
        public Vector256<double> CellZ;
        public int ListIndex;
        public ReadyEntries3D Entries;
    }

    /// <summary>The last single-cell, single-list 3D pair with ready constants and gradients.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct LastGroup3D128
    {
        public Vector128<double> CellX;
        public Vector128<double> CellY;
        public Vector128<double> CellZ;
        public int ListIndex;
        public ReadyEntries3D Entries;
    }
}
