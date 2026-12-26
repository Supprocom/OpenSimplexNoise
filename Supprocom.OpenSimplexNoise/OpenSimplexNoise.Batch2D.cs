using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    // Group2D takes any four points, one in each lane. Grids with small steps go row by row through their cells instead.

    private static void Points2D(long seed, ReadOnlySpan<double> x, ReadOnlySpan<double> y, Span<double> destination)
    {
        if (Avx2.IsSupported)
        {
            Many2D(seed, x, y, destination);
            return;
        }

        Many2D128(seed, x, y, destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Many2D(long seed, ReadOnlySpan<double> x, ReadOnlySpan<double> y, Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int at = 0;
        ref double px = ref MemoryMarshal.GetReference(x);
        ref double py = ref MemoryMarshal.GetReference(y);
        ref double po = ref MemoryMarshal.GetReference(destination);
        if (destination.Length >= width && StartsScattered2D(ref px, ref py))
        {
            at = RunScattered2D(seed, ref px, ref py, ref po, 0, destination);
        }

        if (at <= destination.Length - width)
        {
            at = Many2DCached(seed, ref px, ref py, ref po, at, destination);
        }

        for (; at < destination.Length; at++)
        {
            destination[at] = Noise(seed, x[at], y[at]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool StartsScattered2D(ref double px, ref double py)
    {
        var x = Vector256.LoadUnsafe(ref px);
        var y = Vector256.LoadUnsafe(ref py);
        Vector256<double> st = (x + y) * Vector256.Create(STRETCH_2D);
        var cx = Vector256.Floor(x + st);
        var cy = Vector256.Floor(y + st);
        return (Vector256.Equals(cx, Vector256.Create(cx.ToScalar())) & Vector256.Equals(cy, Vector256.Create(cy.ToScalar()))).ExtractMostSignificantBits() != AllFourLanes;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int Many2DCached(
        long seed,
        ref double px,
        ref double py,
        ref double po,
        int at,
        Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int end = destination.Length - width;
        ref ulong rows = ref MemoryMarshal.GetReference(SpanRows2D);
        var last = new LastGroup2D { ListOffsets = Vector256.Create(ulong.MaxValue) };
        Span<CellCache2D> cache = stackalloc CellCache2D[SpanCacheSlots];
        bool hasCache = false;
        for (; at <= end; at += width)
        {
            var vx = Vector256.LoadUnsafe(ref px, (nuint)at);
            var vy = Vector256.LoadUnsafe(ref py, (nuint)at);
            EvaluateQuad2D(seed, vx, vy, ref px, ref py, ref rows, ref last, cache, ref hasCache, ref po, at, destination);
        }

        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EvaluateQuad2D(
        long seed,
        Vector256<double> x,
        Vector256<double> y,
        ref double px,
        ref double py,
        ref ulong rows,
        ref LastGroup2D last,
        Span<CellCache2D> cache,
        ref bool hasCache,
        ref double po,
        int at,
        Span<double> destination)
    {
        Vector256<double> st = (x + y) * Vector256.Create(STRETCH_2D);
        Vector256<double> xs = x + st;
        Vector256<double> ys = y + st;
        var cx = Vector256.Floor(xs);
        var cy = Vector256.Floor(ys);
        Vector256<double> fx = xs - cx;
        Vector256<double> fy = ys - cy;
        var half = Vector256.Create(0.5);
        var zone = Vector256.Create(CornerZone2D);
        var inRange = Vector256.LessThan(Vector256.Abs(cx) + Vector256.Abs(cy), Vector256.Create(IndexLimit));
        Vector256<double> inCorner = Vector256.GreaterThan(Vector256.Abs(fx - half), zone) & Vector256.GreaterThan(Vector256.Abs(fy - half), zone);
        if (Vector256.AndNot(inRange, inCorner).ExtractMostSignificantBits() == AllFourLanes)
        {
            Vector256<ulong> lists = ListOffset2D(fx, fy);
            Vector256<double> sq = (cx + cy) * Vector256.Create(SQUISH_2D);
            Vector256<double> d0 = x - (cx + sq);
            Vector256<double> d1 = y - (cy + sq);
            Vector256<double> value = (Vector256.Equals(lists, last.ListOffsets).AsDouble() & Vector256.Equals(cx, last.CellX) & Vector256.Equals(cy, last.CellY)).ExtractMostSignificantBits() == AllFourLanes
                ? EvalCachedGroup2D(d0, d1, ref last)
                : DispatchQuadMiss2D(seed, d0, d1, cx, cy, lists, ref rows, ref last, cache, ref hasCache);
            var eqZero = Vector256.Equals(value, Vector256<double>.Zero);
            if (Avx.TestZ(eqZero, eqZero))
            {
                (value * Vector256.Create(NORM_2D)).StoreUnsafe(ref po, (nuint)at);
            }
            else
            {
                SinglyAt2D(seed, ref px, ref py, destination.Slice(at, Vector256<double>.Count), at);
            }
        }
        else
        {
            SinglyAt2D(seed, ref px, ref py, destination.Slice(at, Vector256<double>.Count), at);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int RunScattered2D(
        long seed,
        ref double px,
        ref double py,
        ref double po,
        int at,
        Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int end = destination.Length - width;
        bool keepGoing = true;
        while (keepGoing && at <= end)
        {
            var x = Vector256.LoadUnsafe(ref px, (nuint)at);
            var y = Vector256.LoadUnsafe(ref py, (nuint)at);
            Vector256<double> st = (x + y) * Vector256.Create(STRETCH_2D);
            Vector256<double> xs = x + st;
            Vector256<double> ys = y + st;
            var cx = Vector256.Floor(xs);
            var cy = Vector256.Floor(ys);
            Vector256<double> fx = xs - cx;
            Vector256<double> fy = ys - cy;
            var half = Vector256.Create(0.5);
            var zone = Vector256.Create(CornerZone2D);
            var inRange = Vector256.LessThan(Vector256.Abs(cx) + Vector256.Abs(cy), Vector256.Create(IndexLimit));
            Vector256<double> inCorner = Vector256.GreaterThan(Vector256.Abs(fx - half), zone) & Vector256.GreaterThan(Vector256.Abs(fy - half), zone);
            if (Vector256.AndNot(inRange, inCorner).ExtractMostSignificantBits() == AllFourLanes)
            {
                if ((Vector256.Equals(cx, Vector256.Create(cx.ToScalar())) & Vector256.Equals(cy, Vector256.Create(cy.ToScalar()))).ExtractMostSignificantBits() == AllFourLanes)
                {
                    keepGoing = false;
                }
                else
                {
                    EvalScatteredQuad2D(seed, x, y, cx, cy, fx, fy, ref px, ref py, ref po, at, destination);
                    at += width;
                }
            }
            else
            {
                SinglyAt2D(seed, ref px, ref py, destination.Slice(at, width), at);
                at += width;
            }
        }

        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EvalScatteredQuad2D(
        long seed,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<double> fx,
        Vector256<double> fy,
        ref double px,
        ref double py,
        ref double po,
        int at,
        Span<double> destination)
    {
        Vector256<ulong> lists = ListOffset2D(fx, fy);
        Vector128<ulong> listsLow = lists.GetLower();
        Vector128<ulong> listsHigh = lists.GetUpper();
        int l0 = (int)listsLow.ToScalar();
        int l1 = (int)listsLow.GetElement(1);
        int l2 = (int)listsHigh.ToScalar();
        int l3 = (int)listsHigh.GetElement(1);
        Vector256<double> sq = (cx + cy) * Vector256.Create(SQUISH_2D);
        Vector256<double> d0 = x - (cx + sq);
        Vector256<double> d1 = y - (cy + sq);
        Vector256<double> value = ScatteredQuadTerms2D(seed, d0, d1, cx, cy, l0, l1, l2, l3);
        var eqZero = Vector256.Equals(value, Vector256<double>.Zero);
        if (Avx.TestZ(eqZero, eqZero))
        {
            (value * Vector256.Create(NORM_2D)).StoreUnsafe(ref po, (nuint)at);
        }
        else
        {
            SinglyAt2D(seed, ref px, ref py, destination.Slice(at, Vector256<double>.Count), at);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector256<double> DispatchQuadMiss2D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> cx,
        Vector256<double> cy,
        Vector256<ulong> lists,
        ref ulong rows,
        ref LastGroup2D last,
        Span<CellCache2D> cache,
        ref bool hasCache)
    {
        Vector128<ulong> listsLow = lists.GetLower();
        Vector128<ulong> listsHigh = lists.GetUpper();
        int l0 = (int)listsLow.ToScalar();
        int l1 = (int)listsLow.GetElement(1);
        int l2 = (int)listsHigh.ToScalar();
        int l3 = (int)listsHigh.GetElement(1);
        double cx0 = cx.ToScalar();
        double cy0 = cy.ToScalar();
        return (Vector256.Equals(cx, Vector256.Create(cx0)) & Vector256.Equals(cy, Vector256.Create(cy0))).ExtractMostSignificantBits() == AllFourLanes
            ? EvalOneCell2D(seed, d0, d1, cx0, cy0, l0, l1, l2, l3, ref rows, ref last, cache, ref hasCache)
            : EvalBlockQuad2D(seed, d0, d1, cx, cy, l0 << 1, l1 << 1, l2 << 1, l3 << 1, ref rows);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalOneCell2D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        double cx0,
        double cy0,
        int l0,
        int l1,
        int l2,
        int l3,
        ref ulong rows,
        ref LastGroup2D last,
        Span<CellCache2D> cache,
        ref bool hasCache)
    {
        return ((l0 ^ l1) | (l0 ^ l2) | (l0 ^ l3)) == 0
            ? EvalOneCellSameList2D(seed, d0, d1, cx0, cy0, l0, ref rows, ref last, cache, ref hasCache)
            : EvalOneCellMixed2D(seed, d0, d1, cx0, cy0, l0, l1, l2, l3, cache, ref hasCache);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector256<double> EvalBlockQuad2D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> cx,
        Vector256<double> cy,
        int l0,
        int l1,
        int l2,
        int l3,
        ref ulong rows)
    {
        return QuadTerms2D(seed, d0, d1, cx, cy, l0, l1, l2, l3, ref rows);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalCachedGroup2D(Vector256<double> d0, Vector256<double> d1, ref LastGroup2D last)
    {
        return Term2DReady(d0 + Vector256.Create(last.C0x), d1 + Vector256.Create(last.C0y), Vector256.Create(last.G0x), Vector256.Create(last.G0y)) +
            Term2DReady(d0 + Vector256.Create(last.C1x), d1 + Vector256.Create(last.C1y), Vector256.Create(last.G1x), Vector256.Create(last.G1y)) +
            Term2DReady(d0 + Vector256.Create(last.C2x), d1 + Vector256.Create(last.C2y), Vector256.Create(last.G2x), Vector256.Create(last.G2y)) +
            Term2DReady(d0 + Vector256.Create(last.C3x), d1 + Vector256.Create(last.C3y), Vector256.Create(last.G3x), Vector256.Create(last.G3y));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Term2DReady(Vector256<double> dx, Vector256<double> dy, Vector256<double> gx, Vector256<double> gy)
    {
        var at = Vector256.MaxNative(Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy), Vector256<double>.Zero);
        at *= at;
        at *= at;
        return at * ((gx * dx) + (gy * dy));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong LookupCell2D(long seed, double cx0, double cy0, Span<CellCache2D> cache, ref bool hasCache)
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
        ref CellCache2D slot = ref cache[unchecked((ix * 5) + iy) & SpanCacheMask];
        if (slot.X != ix || slot.Y != iy)
        {
            slot.X = ix;
            slot.Y = iy;
            slot.Numbers = Cell2D(seed, cx0, cy0);
        }

        return slot.Numbers;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalOneCellSameList2D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        double cx0,
        double cy0,
        int listOffset,
        ref ulong rows,
        ref LastGroup2D last,
        Span<CellCache2D> cache,
        ref bool hasCache)
    {
        ulong numbers = LookupCell2D(seed, cx0, cy0, cache, ref hasCache);
        ReadOnlySpan<double> gradients = Gradients2D;
        last.CellX = Vector256.Create(cx0);
        last.CellY = Vector256.Create(cy0);
        last.ListOffsets = Vector256.Create((ulong)listOffset);
        int row = listOffset << 1;
        LoadEntryCached2D(ref rows, row, numbers, gradients, out last.C0x, out last.C0y, out last.G0x, out last.G0y);
        LoadEntryCached2D(ref rows, row + 4, numbers, gradients, out last.C1x, out last.C1y, out last.G1x, out last.G1y);
        LoadEntryCached2D(ref rows, row + 8, numbers, gradients, out last.C2x, out last.C2y, out last.G2x, out last.G2y);
        LoadEntryCached2D(ref rows, row + 12, numbers, gradients, out last.C3x, out last.C3y, out last.G3x, out last.G3y);
        return EvalCachedGroup2D(d0, d1, ref last);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadEntryCached2D(
        ref ulong rows,
        int at,
        ulong numbers,
        ReadOnlySpan<double> gradients,
        out double cx,
        out double cy,
        out double gx,
        out double gy)
    {
        cx = BitConverter.UInt64BitsToDouble(Unsafe.Add(ref rows, at));
        cy = BitConverter.UInt64BitsToDouble(Unsafe.Add(ref rows, at + 1));
        int ox = (int)Unsafe.Add(ref rows, at + 2);
        int oy = (int)Unsafe.Add(ref rows, at + 3);
        int g = (int)((numbers >> ((ox * 4) + (oy * 16))) & 7UL) * Components2D;
        gx = gradients[g];
        gy = gradients[g + 1];
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector256<double> EvalOneCellMixed2D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        double cx0,
        double cy0,
        int l0,
        int l1,
        int l2,
        int l3,
        Span<CellCache2D> cache,
        ref bool hasCache)
    {
        var numbers = Vector256.Create(LookupCell2D(seed, cx0, cy0, cache, ref hasCache));
        int width = Vector256<double>.Count;
        ReadOnlySpan<double> constants = Constants2D;
        Transpose(constants, l0, l1, l2, l3, out Vector256<double> cx0v, out Vector256<double> cx1v, out Vector256<double> cx2v, out Vector256<double> cx3v);
        Transpose(constants, l0 + width, l1 + width, l2 + width, l3 + width, out Vector256<double> cy0v, out Vector256<double> cy1v, out Vector256<double> cy2v, out Vector256<double> cy3v);
        Transpose(PlacesWide2D, l0 / Components2D, l1 / Components2D, l2 / Components2D, l3 / Components2D, out Vector256<double> q0, out Vector256<double> q1, out Vector256<double> q2, out Vector256<double> q3);
        var placeBits = Vector256.Create(63UL);
        return Term2D(ShiftRight(numbers, Bits(q0) & placeBits), d0 + cx0v, d1 + cy0v) +
            Term2D(ShiftRight(numbers, Bits(q1) & placeBits), d0 + cx1v, d1 + cy1v) +
            Term2D(ShiftRight(numbers, Bits(q2) & placeBits), d0 + cx2v, d1 + cy2v) +
            Term2D(ShiftRight(numbers, Bits(q3) & placeBits), d0 + cx3v, d1 + cy3v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> ListOffset2D(Vector256<double> fx, Vector256<double> fy)
    {
        Vector256<double> fxy = fx + fy;
        Vector256<ulong> low = Vector256.LessThan(fxy + Vector256.MinNative(fx, fy), Vector256<double>.One).AsUInt64();
        Vector256<ulong> high = Vector256.GreaterThan(fxy + Vector256.MaxNative(fx, fy), Vector256.Create(2.0)).AsUInt64();
        Vector256<ulong> any = low | high;
        var eight = Vector256.Create(8UL);
        return (low & eight) + (high & Vector256.Create(24UL)) + (any & Vector256.LessThan(fx, fy).AsUInt64() & eight);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> ScatteredQuadTerms2D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> cx,
        Vector256<double> cy,
        int l0,
        int l1,
        int l2,
        int l3)
    {
        // Evaluates each point horizontally across its four SoA entries directly from Offsets2D/Constants2D with zero transposes.
        ref sbyte offsets = ref MemoryMarshal.GetReference(Offsets2D);
        ref double constants = ref MemoryMarshal.GetReference(Constants2D);
        Vector256<ulong> wx = (cx + Vector256.Create(IntegerBits)).AsUInt64();
        var startA = Vector256.Create((ulong)HashStartA);
        Vector256<ulong> b0 = MultiplyHash((Avx2.Permute4x64(wx, 0x00) + OffsetsOfAxis(ref offsets, l0)) ^ startA);
        Vector256<ulong> b1 = MultiplyHash((Avx2.Permute4x64(wx, 0x55) + OffsetsOfAxis(ref offsets, l1)) ^ startA);
        Vector256<ulong> b2 = MultiplyHash((Avx2.Permute4x64(wx, 0xAA) + OffsetsOfAxis(ref offsets, l2)) ^ startA);
        Vector256<ulong> b3 = MultiplyHash((Avx2.Permute4x64(wx, 0xFF) + OffsetsOfAxis(ref offsets, l3)) ^ startA);
        Vector256<ulong> wy = (cy + Vector256.Create(IntegerBits)).AsUInt64();
        var startB = Vector256.Create((ulong)HashStartB);
        Vector256<ulong> a0 = startB ^ (Avx2.Permute4x64(wy, 0x00) + OffsetsOfAxis(ref offsets, l0 + BlockLanes)) ^ Avx2.Shuffle(b0.AsUInt32(), HighHalves).AsUInt64();
        Vector256<ulong> a1 = startB ^ (Avx2.Permute4x64(wy, 0x55) + OffsetsOfAxis(ref offsets, l1 + BlockLanes)) ^ (b1 >>> 32);
        Vector256<ulong> a2 = startB ^ (Avx2.Permute4x64(wy, 0xAA) + OffsetsOfAxis(ref offsets, l2 + BlockLanes)) ^ Avx2.Shuffle(b2.AsUInt32(), HighHalves).AsUInt64();
        Vector256<ulong> a3 = startB ^ (Avx2.Permute4x64(wy, 0xFF) + OffsetsOfAxis(ref offsets, l3 + BlockLanes)) ^ (b3 >>> 32);
        Finish4PreXorFast(seed, ref a0, ref a1, ref a2, ref a3, b0, b1, b2, b3);
        Vector256<double> t0 = Term2DHash(
            Avx2.Permute4x64(d0, 0x00) + Vector256.LoadUnsafe(ref constants, (nuint)l0),
            Avx2.Permute4x64(d1, 0x00) + Vector256.LoadUnsafe(ref constants, (nuint)(l0 + BlockLanes)),
            a0);
        Vector256<double> t1 = Term2DHash(
            Avx2.Permute4x64(d0, 0x55) + Vector256.LoadUnsafe(ref constants, (nuint)l1),
            Avx2.Permute4x64(d1, 0x55) + Vector256.LoadUnsafe(ref constants, (nuint)(l1 + BlockLanes)),
            a1);
        Vector128<double> sum01 = SumPairInOrder2D(t0, t1);
        Vector256<double> t2 = Term2DHash(
            Avx2.Permute4x64(d0, 0xAA) + Vector256.LoadUnsafe(ref constants, (nuint)l2),
            Avx2.Permute4x64(d1, 0xAA) + Vector256.LoadUnsafe(ref constants, (nuint)(l2 + BlockLanes)),
            a2);
        Vector256<double> t3 = Term2DHash(
            Avx2.Permute4x64(d0, 0xFF) + Vector256.LoadUnsafe(ref constants, (nuint)l3),
            Avx2.Permute4x64(d1, 0xFF) + Vector256.LoadUnsafe(ref constants, (nuint)(l3 + BlockLanes)),
            a3);
        return Vector256.Create(sum01, SumPairInOrder2D(t2, t3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> SumPairInOrder2D(Vector256<double> t0, Vector256<double> t1)
    {
        // Reduces two 4-entry points in exact left-to-right IEEE-754 order: ((e0 + e1) + e2) + e3.
        Vector256<double> u0 = Avx.UnpackLow(t0, t1);
        Vector256<double> u1 = Avx.UnpackHigh(t0, t1);
        Vector128<double> sum = u0.GetLower() + u1.GetLower();
        sum += u0.GetUpper();
        return sum + u1.GetUpper();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> QuadTerms2D(
        long seed,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> cx,
        Vector256<double> cy,
        int l0,
        int l1,
        int l2,
        int l3,
        ref ulong rows)
    {
        var offsetBias = Vector256.Create(IntegerBits - 1.0);
        Vector256<ulong> wx = (cx + offsetBias).AsUInt64();
        Vector256<ulong> wy = (cy + offsetBias).AsUInt64();
        var startA = Vector256.Create((ulong)HashStartA);
        var b0 = Vector256.Create((ulong)HashStartB);
        Vector256<ulong> b1 = b0;
        Vector256<ulong> b2 = b0;
        Vector256<ulong> b3 = b0;
        Transpose2UInt64(ref rows, l0 + 2, l1 + 2, l2 + 2, l3 + 2, out Vector256<ulong> o0, out Vector256<ulong> o1);
        Vector256<ulong> a0 = (wx + o0) ^ startA;
        StepPreXor(ref a0, ref b0, wy + o1);
        Transpose2UInt64(ref rows, l0 + 6, l1 + 6, l2 + 6, l3 + 6, out o0, out o1);
        Vector256<ulong> a1 = (wx + o0) ^ startA;
        StepPreXorShift(ref a1, ref b1, wy + o1);
        Transpose2UInt64(ref rows, l0 + 10, l1 + 10, l2 + 10, l3 + 10, out o0, out o1);
        Vector256<ulong> a2 = (wx + o0) ^ startA;
        StepPreXor(ref a2, ref b2, wy + o1);
        Transpose2UInt64(ref rows, l0 + 14, l1 + 14, l2 + 14, l3 + 14, out o0, out o1);
        Vector256<ulong> a3 = (wx + o0) ^ startA;
        StepPreXorShift(ref a3, ref b3, wy + o1);
        Finish4PreXorFast(seed, ref a0, ref a1, ref a2, ref a3, b0, b1, b2, b3);
        Transpose2Doubles(ref rows, l0, l1, l2, l3, out Vector256<double> c0, out Vector256<double> c1);
        Vector256<double> value = Term2DHash(d0 + c0, d1 + c1, a0);
        Transpose2Doubles(ref rows, l0 + 4, l1 + 4, l2 + 4, l3 + 4, out c0, out c1);
        value += Term2DHash(d0 + c0, d1 + c1, a1);
        Transpose2Doubles(ref rows, l0 + 8, l1 + 8, l2 + 8, l3 + 8, out c0, out c1);
        value += Term2DHash(d0 + c0, d1 + c1, a2);
        Transpose2Doubles(ref rows, l0 + 12, l1 + 12, l2 + 12, l3 + 12, out c0, out c1);
        return value + Term2DHash(d0 + c0, d1 + c1, a3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Finish4PreXorFast(
        long seed,
        ref Vector256<ulong> a,
        ref Vector256<ulong> b,
        ref Vector256<ulong> c,
        ref Vector256<ulong> d,
        Vector256<ulong> b0,
        Vector256<ulong> b1,
        Vector256<ulong> b2,
        Vector256<ulong> b3)
    {
        // Folds seed's high word into HashAfterSeed2 because b0..b3 are overwritten immediately after that round.
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashBeforeSeed1));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashBeforeSeed2));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)(HashAfterSeed1 ^ unchecked((uint)seed))));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create(HashAfterSeed2 ^ (unchecked((ulong)seed) >> 32)));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashAfterSeed3));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashAfterSeed4));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashAfterSeed5));
        Vector256<ulong> last = MultiplyHash(a);
        a = b0 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
        last = MultiplyHash(b);
        b = b1 ^ (last >>> 32) ^ last;
        last = MultiplyHash(c);
        c = b2 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
        last = MultiplyHash(d);
        d = b3 ^ (last >>> 32) ^ last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Term2DHash(Vector256<double> dx, Vector256<double> dy, Vector256<ulong> hash)
    {
        var at = Vector256.MaxNative(Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy), Vector256<double>.Zero);
        at *= at;
        at *= at;
        var sign = Vector256.Create(1UL << 63);
        Vector256<ulong> s0 = hash << 32;
        Vector256<ulong> s1 = s0 + s0;
        Vector256<ulong> s2 = s1 + s1;
        var five = Vector256.Create(5.0);
        var two = Vector256.Create(2.0);
        Vector256<double> swap = s2.AsDouble();
        Vector256<double> sx = (dx.AsUInt64() ^ (s1 & sign)).AsDouble();
        Vector256<double> sy = (dy.AsUInt64() ^ (s0 & sign)).AsDouble();
        Vector256<double> gx = Avx.BlendVariable(five, two, swap);
        Vector256<double> gy = Avx.BlendVariable(two, five, swap);
        return at * ((sx * gx) + (sy * gy));
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Many2D128(long seed, ReadOnlySpan<double> x, ReadOnlySpan<double> y, Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int at = 0;
        ref double px = ref MemoryMarshal.GetReference(x);
        ref double py = ref MemoryMarshal.GetReference(y);
        ref double po = ref MemoryMarshal.GetReference(destination);
        ref byte pick = ref MemoryMarshal.GetReference(SpanPick2D);
        ref ulong rows = ref MemoryMarshal.GetReference(SpanRows2D);
        var last = new LastGroup2D128 { ListOffset = -1 };
        Span<CellCache2D> cache = stackalloc CellCache2D[SpanCacheSlots];
        bool hasCache = false;
        for (; at <= destination.Length - width; at += width)
        {
            var vx = Vector128.LoadUnsafe(ref px, (nuint)at);
            var vy = Vector128.LoadUnsafe(ref py, (nuint)at);
            EvaluatePair2D128(seed, vx, vy, ref pick, ref rows, ref last, cache, ref hasCache, ref po, (nuint)at, destination.Slice(at, width));
        }

        if (at < destination.Length)
        {
            destination[at] = Noise(seed, x[at], y[at]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EvaluatePair2D128(
        long seed,
        Vector128<double> x,
        Vector128<double> y,
        ref byte pick,
        ref ulong rows,
        ref LastGroup2D128 last,
        Span<CellCache2D> cache,
        ref bool hasCache,
        ref double po,
        nuint at,
        Span<double> slice)
    {
        Vector128<double> st = (x + y) * Vector128.Create(STRETCH_2D);
        Vector128<double> xs = x + st;
        Vector128<double> ys = y + st;
        var cx = Vector128.Floor(xs);
        var cy = Vector128.Floor(ys);
        Vector128<double> fx = xs - cx;
        Vector128<double> fy = ys - cy;
        var half = Vector128.Create(0.5);
        var zone = Vector128.Create(CornerZone2D);
        uint taken = Vector128.LessThan(Vector128.Abs(cx) + Vector128.Abs(cy), Vector128.Create(IndexLimit)).ExtractMostSignificantBits();
        uint corner = (Vector128.GreaterThan(Vector128.Abs(fx - half), zone) & Vector128.GreaterThan(Vector128.Abs(fy - half), zone)).ExtractMostSignificantBits();
        if (taken == AllTwoLanes && corner == uint.MinValue)
        {
            Vector128<ulong> key = Key2D128(fx, fy);
            int l0 = Unsafe.Add(ref pick, (nuint)key.ToScalar()) << 4;
            int l1 = Unsafe.Add(ref pick, (nuint)key.GetElement(1)) << 4;
            Vector128<double> sq = (cx + cy) * Vector128.Create(SQUISH_2D);
            Vector128<double> d0 = x - (cx + sq);
            Vector128<double> d1 = y - (cy + sq);
            Vector128<double> value = DispatchPair2D128(seed, d0, d1, cx, cy, l0, l1, ref rows, ref last, cache, ref hasCache);
            if (Vector128.Equals(value, Vector128<double>.Zero) == Vector128<double>.Zero)
            {
                (value * Vector128.Create(NORM_2D)).StoreUnsafe(ref po, at);
            }
            else
            {
                Singly2D128(seed, x, y, slice);
            }
        }
        else
        {
            Singly2D128(seed, x, y, slice);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> DispatchPair2D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> cx,
        Vector128<double> cy,
        int l0,
        int l1,
        ref ulong rows,
        ref LastGroup2D128 last,
        Span<CellCache2D> cache,
        ref bool hasCache)
    {
        bool oneList = l0 == l1;
        if (oneList && l0 == last.ListOffset && (Vector128.Equals(cx, last.CellX) & Vector128.Equals(cy, last.CellY)).ExtractMostSignificantBits() == AllTwoLanes)
        {
            return EvalCachedGroup2D128(d0, d1, ref last);
        }

        double cx0 = cx.ToScalar();
        double cy0 = cy.ToScalar();
        return (Vector128.Equals(cx, Vector128.Create(cx0)) & Vector128.Equals(cy, Vector128.Create(cy0))).ExtractMostSignificantBits() == AllTwoLanes
            ? EvalOneCell2D128(seed, d0, d1, cx0, cy0, l0, l1, oneList, ref rows, ref last, cache, ref hasCache)
            : PairTerms2D128(seed, d0, d1, cx, cy, l0, l1, ref rows);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> EvalOneCell2D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        double cx0,
        double cy0,
        int l0,
        int l1,
        bool oneList,
        ref ulong rows,
        ref LastGroup2D128 last,
        Span<CellCache2D> cache,
        ref bool hasCache)
    {
        return oneList
            ? EvalOneCellSameList2D128(seed, d0, d1, cx0, cy0, l0, ref rows, ref last, cache, ref hasCache)
            : EvalOneCellMixed2D128(seed, d0, d1, cx0, cy0, l0, l1, ref rows, cache, ref hasCache);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> EvalCachedGroup2D128(Vector128<double> d0, Vector128<double> d1, ref LastGroup2D128 last)
    {
        return Term2DReady128(d0 + Vector128.Create(last.C0x), d1 + Vector128.Create(last.C0y), Vector128.Create(last.G0x), Vector128.Create(last.G0y)) +
            Term2DReady128(d0 + Vector128.Create(last.C1x), d1 + Vector128.Create(last.C1y), Vector128.Create(last.G1x), Vector128.Create(last.G1y)) +
            Term2DReady128(d0 + Vector128.Create(last.C2x), d1 + Vector128.Create(last.C2y), Vector128.Create(last.G2x), Vector128.Create(last.G2y)) +
            Term2DReady128(d0 + Vector128.Create(last.C3x), d1 + Vector128.Create(last.C3y), Vector128.Create(last.G3x), Vector128.Create(last.G3y));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> Term2DReady128(Vector128<double> dx, Vector128<double> dy, Vector128<double> gx, Vector128<double> gy)
    {
        var at = Vector128.MaxNative(Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy), Vector128<double>.Zero);
        at *= at;
        at *= at;
        return at * ((gx * dx) + (gy * dy));
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalOneCellSameList2D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        double cx0,
        double cy0,
        int listOffset,
        ref ulong rows,
        ref LastGroup2D128 last,
        Span<CellCache2D> cache,
        ref bool hasCache)
    {
        ulong numbers = LookupCell2D(seed, cx0, cy0, cache, ref hasCache);
        ReadOnlySpan<double> gradients = Gradients2D;
        last.CellX = Vector128.Create(cx0);
        last.CellY = Vector128.Create(cy0);
        last.ListOffset = listOffset;
        LoadEntryCached2D(ref rows, listOffset, numbers, gradients, out last.C0x, out last.C0y, out last.G0x, out last.G0y);
        LoadEntryCached2D(ref rows, listOffset + 4, numbers, gradients, out last.C1x, out last.C1y, out last.G1x, out last.G1y);
        LoadEntryCached2D(ref rows, listOffset + 8, numbers, gradients, out last.C2x, out last.C2y, out last.G2x, out last.G2y);
        LoadEntryCached2D(ref rows, listOffset + 12, numbers, gradients, out last.C3x, out last.C3y, out last.G3x, out last.G3y);
        return EvalCachedGroup2D128(d0, d1, ref last);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static Vector128<double> EvalOneCellMixed2D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        double cx0,
        double cy0,
        int l0,
        int l1,
        ref ulong rows,
        Span<CellCache2D> cache,
        ref bool hasCache)
    {
        ulong numbers = LookupCell2D(seed, cx0, cy0, cache, ref hasCache);
        ReadOnlySpan<double> gradients = Gradients2D;
        Vector128<double> value = Vector128<double>.Zero;
        int entryStep = Vector256<double>.Count;
        int rowSpan = entryStep * entryStep;
        for (int e = 0; e < rowSpan; e += entryStep)
        {
            Transpose128(ref rows, l0 + e, l1 + e, out Vector128<double> c0, out Vector128<double> c1, out Vector128<ulong> ox, out Vector128<ulong> oy);
            int g0 = (int)((numbers >> (((int)ox[0] * 4) + ((int)oy[0] * 16))) & 7UL) * Components2D;
            int g1 = (int)((numbers >> (((int)ox[1] * 4) + ((int)oy[1] * 16))) & 7UL) * Components2D;
            value += Term2DReady128(d0 + c0, d1 + c1, Vector128.Create(gradients[g0], gradients[g1]), Vector128.Create(gradients[g0 + 1], gradients[g1 + 1]));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Key2D128(Vector128<double> fx, Vector128<double> fy)
    {
        Vector128<double> s0 = fx + fy + fx;
        Vector128<double> s1 = fx + fy + fy;
        var one = Vector128.Create(1.0);
        var two = Vector128.Create(2.0);
        return (Vector128.LessThan(s0, one).AsUInt64() & Vector128.Create(1UL)) |
            (Vector128.LessThan(s1, one).AsUInt64() & Vector128.Create(2UL)) |
            (Vector128.GreaterThan(s0, two).AsUInt64() & Vector128.Create(4UL)) |
            (Vector128.GreaterThan(s1, two).AsUInt64() & Vector128.Create(8UL)) |
            (Vector128.LessThan(fx, fy).AsUInt64() & Vector128.Create(16UL));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> PairTerms2D128(
        long seed,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> cx,
        Vector128<double> cy,
        int l0,
        int l1,
        ref ulong rows)
    {
        var offsetBias = Vector128.Create(IntegerBits - 1.0);
        Vector128<ulong> wx = (cx + offsetBias).AsUInt64();
        Vector128<ulong> wy = (cy + offsetBias).AsUInt64();
        var startA = Vector128.Create((ulong)HashStartA);
        var b0 = Vector128.Create((ulong)HashStartB);
        Vector128<ulong> b1 = b0;
        Vector128<ulong> b2 = b0;
        Vector128<ulong> b3 = b0;
        Transpose128(ref rows, l0, l1, out Vector128<double> c0, out Vector128<double> c1, out Vector128<ulong> o0, out Vector128<ulong> o1);
        Vector128<double> x0 = d0 + c0;
        Vector128<double> y0 = d1 + c1;
        Vector128<ulong> a0 = (wx + o0) ^ startA;
        Vector128<ulong> ya = wy + o1;
        Transpose128(ref rows, l0 + 4, l1 + 4, out c0, out c1, out o0, out o1);
        Vector128<double> x1 = d0 + c0;
        Vector128<double> y1 = d1 + c1;
        Vector128<ulong> a1 = (wx + o0) ^ startA;
        Vector128<ulong> yb = wy + o1;
        Transpose128(ref rows, l0 + 8, l1 + 8, out c0, out c1, out o0, out o1);
        Vector128<double> x2 = d0 + c0;
        Vector128<double> y2 = d1 + c1;
        Vector128<ulong> a2 = (wx + o0) ^ startA;
        Vector128<ulong> yc = wy + o1;
        Transpose128(ref rows, l0 + 12, l1 + 12, out c0, out c1, out o0, out o1);
        Vector128<double> x3 = d0 + c0;
        Vector128<double> y3 = d1 + c1;
        Vector128<ulong> a3 = (wx + o0) ^ startA;
        Vector128<ulong> yd = wy + o1;
        StepPreXor128(ref a0, ref b0, ya);
        StepPreXor128(ref a1, ref b1, yb);
        StepPreXor128(ref a2, ref b2, yc);
        StepPreXor128(ref a3, ref b3, yd);
        Finish4PreXor128(seed, ref a0, ref a1, ref a2, ref a3, b0, b1, b2, b3);
        return Term2DHash128(x0, y0, a0) + Term2DHash128(x1, y1, a1) + Term2DHash128(x2, y2, a2) + Term2DHash128(x3, y3, a3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> Term2DHash128(Vector128<double> dx, Vector128<double> dy, Vector128<ulong> hash)
    {
        var at = Vector128.MaxNative(Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy), Vector128<double>.Zero);
        at *= at;
        at *= at;
        var sign = Vector128.Create(1UL << 63);
        Vector128<ulong> five = Vector128.Create(5.0).AsUInt64();
        Vector128<ulong> two = Vector128.Create(2.0).AsUInt64();
        Vector128<ulong> swap = (Vector128<ulong>.Zero - ((hash >>> 29) & Vector128<ulong>.One)) & (five ^ two);
        Vector128<double> gx = (five ^ swap ^ ((hash << 33) & sign)).AsDouble();
        Vector128<double> gy = (two ^ swap ^ ((hash << 32) & sign)).AsDouble();
        return at * ((dx * gx) + (dy * gy));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Singly2D128(long seed, Vector128<double> x, Vector128<double> y, Span<double> destination)
    {
        for (int lane = 0; lane < destination.Length; lane++)
        {
            destination[lane] = Noise(seed, x[lane], y[lane]);
        }
    }

    private static void Part2D(long seed, Vector256<double> x, Vector256<double> y, ref LastCell2D last, Span<double> destination)
    {
        // The first values of a group, fewer than its lanes.
        if (Group2D(seed, x, y, ref last, out Vector256<double> values))
        {
            for (int lane = 0; lane < destination.Length; lane++)
            {
                destination[lane] = values[lane];
            }
        }
        else
        {
            Singly2D(seed, x, y, destination);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SinglyAt2D(long seed, ref double px, ref double py, Span<double> destination, int at)
    {
        for (int lane = 0; lane < destination.Length; lane++)
        {
            nuint index = (nuint)(at + lane);
            destination[lane] = Noise(seed, Unsafe.Add(ref px, index), Unsafe.Add(ref py, index));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Singly2D(long seed, Vector256<double> x, Vector256<double> y, Span<double> destination)
    {
        for (int lane = 0; lane < destination.Length; lane++)
        {
            destination[lane] = Noise(seed, x[lane], y[lane]);
        }
    }

    private static void Row2D(long seed, double x, double y, double stepX, int first, Span<double> destination, ref LastCell2D last)
    {
        // Samples of a row, four at a time.
        int width = Vector256<double>.Count;
        var ys = Vector256.Create(y);
        for (int at = 0; at < destination.Length; at += width)
        {
            Vector256<double> xs = Vector256.Create(x) + ((Vector256.Create((double)(first + at)) + Counting) * Vector256.Create(stepX));
            if (at <= destination.Length - width && Group2D(seed, xs, ys, ref last, out Vector256<double> values))
            {
                Store(values, destination, at);
            }
            else
            {
                // The lanes past the row's end repeat its last sample, so they refuse nothing that it doesn't.
                int left = Math.Min(width, destination.Length - at);
                xs = Vector256.ConditionalSelect(Vector256.LessThan(Counting, Vector256.Create((double)left)), xs, Vector256.Create(x + ((first + destination.Length - 1) * stepX)));
                Part2D(seed, xs, ys, ref last, destination.Slice(at, left));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew2D(
        Vector256<double> x,
        Vector256<double> y,
        out Vector256<double> cellX,
        out Vector256<double> cellY,
        out Vector256<double> sum,
        out Vector256<double> xf,
        out Vector256<double> yf,
        out uint taken)
    {
        // The cells of four points, their fractions in the cell, and the lanes whose cells the lanes can take.
        Vector256<double> stretch = (x + y) * Vector256.Create(STRETCH_2D);
        Vector256<double> xs = x + stretch;
        Vector256<double> ys = y + stretch;
        cellX = Vector256.Floor(xs);
        cellY = Vector256.Floor(ys);

        // Adding 0.0 makes a sum of -0.0 the 0.0 that the single call's conversion of an int gives.
        sum = cellX + cellY + Vector256<double>.Zero;
        xf = xs - cellX;
        yf = ys - cellY;
        var limit = Vector256.Create(LaneLimit);
        taken = (Vector256.LessThan(Vector256.Abs(cellX), limit) &
            Vector256.LessThan(Vector256.Abs(cellY), limit) &
            Vector256.LessThan(Vector256.Abs(sum), limit)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Triangle2D(Vector256<double> xf, Vector256<double> yf)
    {
        // List2D's lists 0 to 4, for points outside the corner zones.
        var low = Vector256.MinNative(xf, yf);
        var high = Vector256.MaxNative(xf, yf);
        var one = Vector256.Create(1.0);
        Vector256<double> side = Vector256.LessThan(xf, yf) & one;
        return (Vector256.LessThan(low + low + high, one) & (one + side)) +
            (Vector256.GreaterThan(low + (high + high), one + one) & (Vector256.Create(3.0) + side));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> InCorner2D(Vector256<double> xf, Vector256<double> yf)
    {
        var half = Vector256.Create(0.5);
        var zone = Vector256.Create(CornerZone2D);
        return (Vector256.GreaterThan(Vector256.Abs(xf - half), zone) & Vector256.GreaterThan(Vector256.Abs(yf - half), zone)).AsUInt64();
    }

    private static bool Group2D(long seed, Vector256<double> x, Vector256<double> y, ref LastCell2D last, out Vector256<double> values)
    {
        // Four points. False if one of them needs the single call: its cell is out of the lanes' range, it is in a corner
        // zone, whose list is longer, or its sum is zero, which the single call checks.
        values = default;
        Skew2D(x, y, out Vector256<double> cellX, out Vector256<double> cellY, out Vector256<double> sum, out Vector256<double> xf, out Vector256<double> yf, out uint taken);
        uint all = (1u << Vector256<double>.Count) - 1;
        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate these points with the single call, which gives or refuses each.
        if (taken != all || InCorner2D(xf, yf) != Vector256<ulong>.Zero)
        {
            return false;
        }

        Vector256<double> squish = sum * Vector256.Create(SQUISH_2D);
        Vector256<double> dx0 = x - (cellX + squish);
        Vector256<double> dy0 = y - (cellY + squish);

        Listed2D(seed, cellX, cellY, xf, yf, ref last, out Lanes2D lanes);

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        // The sum starts with its first term. From 0.0 it differs only in the sign of a zero, and a zero goes to the single
        // call.
        Vector256<double> value = Term2D(lanes.Number0, dx0 + lanes.ConstantX0, dy0 + lanes.ConstantY0);
        value += Term2D(lanes.Number1, dx0 + lanes.ConstantX1, dy0 + lanes.ConstantY1);
        value += Term2D(lanes.Number2, dx0 + lanes.ConstantX2, dy0 + lanes.ConstantY2);
        value += Term2D(lanes.Number3, dx0 + lanes.ConstantX3, dy0 + lanes.ConstantY3);
        values = value * Vector256.Create(NORM_2D);
        return Vector256.Equals(value, Vector256<double>.Zero) == Vector256<double>.Zero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Listed2D(
        long seed,
        Vector256<double> cellX,
        Vector256<double> cellY,
        Vector256<double> xf,
        Vector256<double> yf,
        ref LastCell2D last,
        out Lanes2D lanes)
    {
        // Each lane's list, with the gradient number of each entry.
        // Where each lane's list starts: a list of one block holds 4 numbers for x and then 4 for y.
        Vector256<ulong> rows = Bits(Triangle2D(xf, yf) * Vector256.Create((double)(Vector256<double>.Count * Components2D))) & Vector256.Create((ulong)uint.MaxValue);
        int row0 = (int)rows.GetElement(0);
        int row1 = (int)rows.GetElement(1);
        int row2 = (int)rows.GetElement(2);
        int row3 = (int)rows.GetElement(3);
        ReadOnlySpan<double> constants = Constants2D;
        int width = Vector256<double>.Count;
        uint all = (1u << width) - 1;
        Transpose(constants, row0, row1, row2, row3, out lanes.ConstantX0, out lanes.ConstantX1, out lanes.ConstantX2, out lanes.ConstantX3);
        Transpose(constants, row0 + width, row1 + width, row2 + width, row3 + width, out lanes.ConstantY0, out lanes.ConstantY1, out lanes.ConstantY2, out lanes.ConstantY3);

        // Where each entry's lattice point has its bits in a cell's numbers. The places have a table of their own, four
        // for each list, half as far apart as the constants.
        Transpose(PlacesWide2D, row0 / Components2D, row1 / Components2D, row2 / Components2D, row3 / Components2D, out Vector256<double> q0, out Vector256<double> q1, out Vector256<double> q2, out Vector256<double> q3);
        var placeBits = Vector256.Create(63UL);
        Vector256<ulong> p0 = Bits(q0) & placeBits;
        Vector256<ulong> p1 = Bits(q1) & placeBits;
        Vector256<ulong> p2 = Bits(q2) & placeBits;
        Vector256<ulong> p3 = Bits(q3) & placeBits;

        Vector256<double> oneCell = Vector256.Equals(cellX, Vector256.Create(cellX.ToScalar())) & Vector256.Equals(cellY, Vector256.Create(cellY.ToScalar()));
        if (oneCell.ExtractMostSignificantBits() == all)
        {
            // Neighbouring points: the numbers of the cell's points are worked out once and kept for the next group.
            if (last.X != cellX.ToScalar() || last.Y != cellY.ToScalar())
            {
                last = new LastCell2D
                {
                    X = cellX.ToScalar(),
                    Y = cellY.ToScalar(),
                    Numbers = Cell2D(seed, cellX.ToScalar(), cellY.ToScalar()),
                };
            }

            var numbers = Vector256.Create(last.Numbers);
            lanes.Number0 = ShiftRight(numbers, p0);
            lanes.Number1 = ShiftRight(numbers, p1);
            lanes.Number2 = ShiftRight(numbers, p2);
            lanes.Number3 = ShiftRight(numbers, p3);
        }
        else
        {
            Hash2D(seed, cellX, cellY, p0, p1, p2, p3, out lanes.Number0, out lanes.Number1, out lanes.Number2, out lanes.Number3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Term2D(Vector256<ulong> number, Vector256<double> dx, Vector256<double> dy)
    {
        // The gradient from the low 3 bits of its number, as Gradients2D lists them: bit 0 swaps the 5 and the 2, bit 1
        // makes x negative and bit 2 y.
        var five = Vector256.Create(5.0);
        var two = Vector256.Create(2.0);
        Vector256<ulong> swap = (Vector256<ulong>.Zero - (number & Vector256<ulong>.One)) & (five.AsUInt64() ^ two.AsUInt64());
        var sign = Vector256.Create(1UL << 63);
        Vector256<double> gx = (five.AsUInt64() ^ swap ^ ((number << 62) & sign)).AsDouble();
        Vector256<double> gy = (two.AsUInt64() ^ swap ^ ((number << 61) & sign)).AsDouble();

        // Out of reach, attn is taken as 0 and the term is a zero. The sum starts at +0.0 and never becomes -0.0, so
        // adding it changes no bit.
        var attn = Vector256.MaxNative(Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy), Vector256<double>.Zero);
        attn *= attn;
        return attn * attn * ((gx * dx) + (gy * dy));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Hash2D(
        long seed,
        Vector256<double> cellX,
        Vector256<double> cellY,
        Vector256<ulong> place0,
        Vector256<ulong> place1,
        Vector256<ulong> place2,
        Vector256<ulong> place3,
        out Vector256<ulong> number0,
        out Vector256<ulong> number1,
        out Vector256<ulong> number2,
        out Vector256<ulong> number3)
    {
        // The gradient numbers, in the low 3 bits of each lane, of four lattice points for each of four cells. The rounds
        // of the four stand side by side, so that the processor works on them at once.
        // A place is 4 bits for each step along x from -1 and 16 for each step along y from -1, so it holds the offsets.
        var low = Vector256.Create(3UL);
        Vector256<ulong> x = Bits(cellX) - Vector256<ulong>.One;
        Vector256<ulong> y = Bits(cellY) - Vector256<ulong>.One;

        var a0 = Vector256.Create((ulong)HashStartA);
        var b0 = Vector256.Create((ulong)HashStartB);
        Vector256<ulong> a1 = a0;
        Vector256<ulong> b1 = b0;
        Vector256<ulong> a2 = a0;
        Vector256<ulong> b2 = b0;
        Vector256<ulong> a3 = a0;
        Vector256<ulong> b3 = b0;
        Mix(ref a0, ref b0, x + ((place0 >>> 2) & low));
        Mix(ref a1, ref b1, x + ((place1 >>> 2) & low));
        Mix(ref a2, ref b2, x + ((place2 >>> 2) & low));
        Mix(ref a3, ref b3, x + ((place3 >>> 2) & low));
        Mix(ref a0, ref b0, y + (place0 >>> 4));
        Mix(ref a1, ref b1, y + (place1 >>> 4));
        Mix(ref a2, ref b2, y + (place2 >>> 4));
        Mix(ref a3, ref b3, y + (place3 >>> 4));

        Finish2D(seed, ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3);

        // There are 8 gradients, so Index's scaling of the top 24 bits to their number leaves the top 3 bits of the 32.
        // What the shift brings down from the high half lands above them.
        number0 = (a0 ^ b0) >>> 29;
        number1 = (a1 ^ b1) >>> 29;
        number2 = (a2 ^ b2) >>> 29;
        number3 = (a3 ^ b3) >>> 29;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Finish2D(
        long seed,
        ref Vector256<ulong> a0,
        ref Vector256<ulong> b0,
        ref Vector256<ulong> a1,
        ref Vector256<ulong> b1,
        ref Vector256<ulong> a2,
        ref Vector256<ulong> b2,
        ref Vector256<ulong> a3,
        ref Vector256<ulong> b3)
    {
        // Index's rounds on four states.
        var word = Vector256.Create((ulong)HashBeforeSeed1);
        Mix(ref a0, ref b0, word);
        Mix(ref a1, ref b1, word);
        Mix(ref a2, ref b2, word);
        Mix(ref a3, ref b3, word);
        word = Vector256.Create((ulong)HashBeforeSeed2);
        Mix(ref a0, ref b0, word);
        Mix(ref a1, ref b1, word);
        Mix(ref a2, ref b2, word);
        Mix(ref a3, ref b3, word);

        var seedLow = Vector256.Create(unchecked((ulong)seed));
        var seedHigh = Vector256.Create(unchecked((ulong)seed) >> 32);
        a0 ^= seedLow;
        b0 ^= seedHigh;
        a1 ^= seedLow;
        b1 ^= seedHigh;
        a2 ^= seedLow;
        b2 ^= seedHigh;
        a3 ^= seedLow;
        b3 ^= seedHigh;

        AfterSeed2D(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AfterSeed2D(
        ref Vector256<ulong> a0,
        ref Vector256<ulong> b0,
        ref Vector256<ulong> a1,
        ref Vector256<ulong> b1,
        ref Vector256<ulong> a2,
        ref Vector256<ulong> b2,
        ref Vector256<ulong> a3,
        ref Vector256<ulong> b3)
    {
        // The rounds after the seed.
        var word = Vector256.Create((ulong)HashAfterSeed1);
        Mix(ref a0, ref b0, word);
        Mix(ref a1, ref b1, word);
        Mix(ref a2, ref b2, word);
        Mix(ref a3, ref b3, word);
        word = Vector256.Create((ulong)HashAfterSeed2);
        Mix(ref a0, ref b0, word);
        Mix(ref a1, ref b1, word);
        Mix(ref a2, ref b2, word);
        Mix(ref a3, ref b3, word);
        word = Vector256.Create((ulong)HashAfterSeed3);
        Mix(ref a0, ref b0, word);
        Mix(ref a1, ref b1, word);
        Mix(ref a2, ref b2, word);
        Mix(ref a3, ref b3, word);
        word = Vector256.Create((ulong)HashAfterSeed4);
        Mix(ref a0, ref b0, word);
        Mix(ref a1, ref b1, word);
        Mix(ref a2, ref b2, word);
        Mix(ref a3, ref b3, word);
        word = Vector256.Create((ulong)HashAfterSeed5);
        Mix(ref a0, ref b0, word);
        Mix(ref a1, ref b1, word);
        Mix(ref a2, ref b2, word);
        Mix(ref a3, ref b3, word);
    }

    private static ulong Cell2D(long seed, double cellX, double cellY)
    {
        // The numbers of the 8 lattice points that the lists 0 to 4 name around a cell: for each, 4 bits at its place,
        // a known bit and the gradient number.
        var x = Vector256.Create(cellX);
        var y = Vector256.Create(cellY);
        ReadOnlySpan<ulong> places = CellPlaces2D;
        var first = Vector256.Create(places[..Vector256<ulong>.Count]);
        var second = Vector256.Create(places[Vector256<ulong>.Count..]);
        Hash2D(seed, x, y, first, second, first, second, out Vector256<ulong> number0, out Vector256<ulong> number1, out _, out _);
        var seven = Vector256.Create(7UL);
        var known = Vector256.Create(8UL);
        return OrShifted((number0 & seven) | known, first) | OrShifted((number1 & seven) | known, second);
    }

    /// <summary>The lists of four lanes: for each entry its gradient number and its constants.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Lanes2D
    {
        public Vector256<ulong> Number0;
        public Vector256<ulong> Number1;
        public Vector256<ulong> Number2;
        public Vector256<ulong> Number3;
        public Vector256<double> ConstantX0;
        public Vector256<double> ConstantY0;
        public Vector256<double> ConstantX1;
        public Vector256<double> ConstantY1;
        public Vector256<double> ConstantX2;
        public Vector256<double> ConstantY2;
        public Vector256<double> ConstantX3;
        public Vector256<double> ConstantY3;
    }

    /// <summary>The cell of the last group whose points shared one, with its numbers.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct LastCell2D
    {
        public double X;
        public double Y;
        public ulong Numbers;
    }

    /// <summary>A cached 2D cell in the per-call stack cache.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct CellCache2D
    {
        public int X;
        public int Y;
        public ulong Numbers;
    }

    /// <summary>The last single-cell, single-list 2D group with ready constants and gradients.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct LastGroup2D
    {
        public Vector256<double> CellX;
        public Vector256<double> CellY;
        public Vector256<ulong> ListOffsets;
        public double C0x;
        public double C0y;
        public double C1x;
        public double C1y;
        public double C2x;
        public double C2y;
        public double C3x;
        public double C3y;
        public double G0x;
        public double G0y;
        public double G1x;
        public double G1y;
        public double G2x;
        public double G2y;
        public double G3x;
        public double G3y;
    }

    /// <summary>The last single-cell, single-list 2D pair with ready constants and gradients.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct LastGroup2D128
    {
        public Vector128<double> CellX;
        public Vector128<double> CellY;
        public int ListOffset;
        public double C0x;
        public double C0y;
        public double C1x;
        public double C1y;
        public double C2x;
        public double C2y;
        public double C3x;
        public double C3y;
        public double G0x;
        public double G0y;
        public double G1x;
        public double G1y;
        public double G2x;
        public double G2y;
        public double G3x;
        public double G3y;
    }
}
