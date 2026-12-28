using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    /// <summary>Coordinate bound within which skew-boundary run skipping keeps a 500x rounding margin.</summary>
    // UGG override: UGG7001
    // Why: Beyond this magnitude runs fall back to vector skew checks, changing speed and no value.
    private const double SafeCoordLimit = 1e5;

    /// <summary>Safety margin kept inside each unit skew interval when jumping to a run boundary.</summary>
    // UGG override: UGG7001
    // Why: A larger margin falls back to vector skew checks slightly earlier, changing speed and no value.
    private const double SafeSkewMargin = 1e-8;

    /// <summary>Minimum computed step count before verifying and jumping ahead inside a run.</summary>
    // UGG override: UGG7001
    // Why: Only chooses whether to jump ahead or keep scanning, changing speed and no value.
    private const double MinimumSkipSteps = 2.0;

    /// <summary>Bitmask covering the 14 valid lattice points in RowConstants2D.</summary>
    private const uint AllRowPoints2DMask = (1u << RowPoints2D) - 1;

    /// <summary>Reaching point counts evaluated with unrolled whole-run loops.</summary>
    private const int FourReachPoints = 4;
    private const int FiveReachPoints = 5;
    private const int SixReachPoints = 6;

    /// <summary>RowConstants2D x offsets padded from 14 to 16 doubles for four AVX2 loads.</summary>
    private static ReadOnlySpan<double> RowCx16 =>
    [
        1.366025403784439, 1.0, 0.633974596215561, 0.366025403784439,
        -0.0, -0.366025403784439, -0.732050807568878, -1.0,
        -1.366025403784439, -1.732050807568878, -2.098076211353317, -2.366025403784439,
        -2.732050807568878, -3.098076211353317, 0.0, 0.0,
    ];

    /// <summary>RowConstants2D y offsets padded from 14 to 16 doubles for four AVX2 loads.</summary>
    private static ReadOnlySpan<double> RowCy16 =>
    [
        0.366025403784439, -1.0, -2.366025403784439, 1.366025403784439,
        -0.0, -1.366025403784439, -2.732050807568878, 1.0,
        -0.366025403784439, -1.732050807568878, -3.098076211353317, 0.633974596215561,
        -0.732050807568878, -2.098076211353317, 0.0, 0.0,
    ];

    [SkipLocalsInit]
    private static void Grid2D(ref GridLine line, ref GridShape shape, Span<double> destination)
    {
        var last2D = new LastCell2D { X = double.NaN };
        Span<GridCell2D> cells = stackalloc GridCell2D[GridCells2D];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i].X = double.NaN;
        }

        int paddedCapacity = ChunkSamples + Vector256<double>.Count;
        Span<double> xsBuffer = stackalloc double[paddedCapacity];
        Span<double> dsBuffer = stackalloc double[paddedCapacity];
        Span<double> sumsBuffer = stackalloc double[paddedCapacity];
        bool useRuns = Math.Abs(line.StepX) <= LargestRunStep2D;
        bool prefilled = useRuns && shape.CountX <= ChunkSamples;
        if (prefilled)
        {
            FillXs(line.X, line.StepX, 0, shape.CountX, xsBuffer);
        }

        double invStep = 1.0 / line.StepX;
        bool canSkipStep = double.IsFinite(invStep);
        var work = new GridWork2D(cells, xsBuffer, dsBuffer, sumsBuffer, invStep);
        int rows = destination.Length / shape.CountX;

        for (int j = 0; j < rows; j++)
        {
            line.Y = shape.Y + (j * shape.StepY);
            work.CanSkipRow = canSkipStep && Math.Abs(line.Y) <= SafeCoordLimit;
            Span<double> values = destination.Slice(j * shape.CountX, shape.CountX);
            for (int first = 0; first < shape.CountX; first += ChunkSamples)
            {
                // UGG override: UGG3104
                // Why: The row is taken a chunk at a time, and the next turn of the loop takes what is past this one.
                Span<double> chunk = values.Slice(first, Math.Min(ChunkSamples, shape.CountX - first));
                line.First = first;
                work.Destination = chunk;
                if (useRuns && !prefilled)
                {
                    FillXs(line.X, line.StepX, first, chunk.Length, xsBuffer);
                }

                bool ran = useRuns && (Avx2.IsSupported
                    ? Runs2D(ref line, ref work)
                    : Runs2D128(ref line, ref work));
                if (!ran)
                {
                    Row2D(line.Seed, line.X, line.Y, line.StepX, first, chunk, ref last2D);
                }
            }
        }
    }

    private static bool Runs2D(ref GridLine line, ref GridWork2D work)
    {
        int width = Vector256<double>.Count;
        int length = work.Destination.Length;
        uint all = (1u << width) - 1;
        var y = Vector256.Create(line.Y);
        var runX = Vector256.Create(double.NaN);
        Vector256<double> runY = runX;
        double cellX = double.NaN;
        double cellY = double.NaN;
        int runStart = 0;
        int at = 0;
        ref double xsRef = ref MemoryMarshal.GetReference(work.Xs);

        while (at < length)
        {
            int remaining = length - at;
            uint used = remaining >= width ? all : (1u << remaining) - 1;
            var xs = Vector256.LoadUnsafe(ref xsRef, (nuint)at);
            Skew2DGrid(xs, y, out Vector256<double> cellsX, out Vector256<double> cellsY, out uint taken);

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            uint others = used & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY)).ExtractMostSignificantBits();
            if (others != NoLane)
            {
                int nextAt = AdvanceRun2D(ref line, at, used, others, cellsX, cellsY, ref runX, ref runY, ref cellX, ref cellY, ref runStart, ref xsRef, ref work);
                // UGG override: UGG3105
                // Why: SafeRunEnd2D only skips positions provably inside the current cell; otherwise the loop advances by width.
                if (nextAt > at + width)
                {
                    at = nextAt;
                    continue;
                }
            }

            at += width;
        }

        Run2D(ref line, runStart, length, cellX, cellY, ref work);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AdvanceRun2D(
        ref GridLine line,
        int at,
        uint used,
        uint others,
        Vector256<double> cellsX,
        Vector256<double> cellsY,
        ref Vector256<double> runX,
        ref Vector256<double> runY,
        ref double cellX,
        ref double cellY,
        ref int runStart,
        ref double xsRef,
        ref GridWork2D work)
    {
        int width = Vector256<double>.Count;
        int length = work.Destination.Length;
        while (others != NoLane)
        {
            int lane = BitOperations.TrailingZeroCount(others);
            if (at + lane > runStart)
            {
                Run2D(ref line, runStart, at + lane, cellX, cellY, ref work);
            }

            runStart = at + lane;
            cellX = Extract(cellsX, lane);
            cellY = Extract(cellsY, lane);
            runX = Vector256.Create(cellX);
            runY = Vector256.Create(cellY);
            if (work.CanSkipRow)
            {
                int safeEnd = SafeRunEnd2D(Unsafe.Add(ref xsRef, runStart), line.Y, cellX, cellY, runStart, length, line.StepX, work.InvSlopeX, work.InvSlopeY, ref xsRef);
                if (safeEnd > at + width)
                {
                    return safeEnd;
                }
            }

            uint rest = used & ~((2u << lane) - 1);
            others = rest & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY)).ExtractMostSignificantBits();
        }

        return at + width;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SafeRunEnd2D(
        double xStart,
        double y,
        double cellX,
        double cellY,
        int runStart,
        int length,
        double stepX,
        double invSlopeX,
        double invSlopeY,
        ref double xsRef)
    {
        int safeEnd = runStart + 1;
        if (Math.Abs(xStart) <= SafeCoordLimit && safeEnd < length)
        {
            double stretch0 = (xStart + y) * STRETCH_2D;
            double sx0 = xStart + stretch0;
            double sy0 = y + stretch0;
            double loX = cellX + SafeSkewMargin;
            double hiX = cellX + (1.0 - SafeSkewMargin);
            double loY = cellY + SafeSkewMargin;
            double hiY = cellY + (1.0 - SafeSkewMargin);
            double dx = (stepX > 0.0 ? hiX : loX) - sx0;
            double dy = (stepX > 0.0 ? loY : hiY) - sy0;
            double steps = Math.Min(dx * invSlopeX, dy * invSlopeY);
            if (steps >= MinimumSkipSteps && sx0 >= loX && sx0 <= hiX && sy0 >= loY && sy0 <= hiY)
            {
                int candidate = runStart + (int)Math.Min(steps, length - runStart);
                double xEnd = Unsafe.Add(ref xsRef, candidate - 1);
                double stretchEnd = (xEnd + y) * STRETCH_2D;
                double sxEnd = xEnd + stretchEnd;
                double syEnd = y + stretchEnd;
                if (sxEnd >= loX && sxEnd <= hiX && syEnd >= loY && syEnd <= hiY)
                {
                    safeEnd = candidate;
                }
            }
        }

        return safeEnd;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew2DGrid(Vector256<double> x, Vector256<double> y, out Vector256<double> cellX, out Vector256<double> cellY, out uint taken)
    {
        Vector256<double> stretch = (x + y) * Vector256.Create(STRETCH_2D);
        cellX = Vector256.Floor(x + stretch);
        cellY = Vector256.Floor(y + stretch);
        Vector256<double> sum = cellX + cellY + Vector256<double>.Zero;
        var limit = Vector256.Create(LaneLimit);
        taken = (Vector256.LessThan(Vector256.Abs(cellX), limit) &
            Vector256.LessThan(Vector256.Abs(cellY), limit) &
            Vector256.LessThan(Vector256.Abs(sum), limit)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref GridCell2D LookupCell2D(long seed, double cellX, double cellY, Span<GridCell2D> cells)
    {
        int ix = CellBits(cellX);
        int iy = CellBits(cellY);
        int slot = CellSlot2D(ix, iy, GridCells2D - 1);
        ref GridCell2D entry = ref cells[slot];
        if (entry.X == cellX && entry.Y == cellY)
        {
            return ref entry;
        }

        ref GridCell2D other = ref cells[slot ^ 1];
        if (other.X == cellX && other.Y == cellY)
        {
            return ref other;
        }

        ref GridCell2D target = ref double.IsNaN(entry.X) ? ref entry : ref other;
        target.X = cellX;
        target.Y = cellY;
        FillCell2D(seed, ix, iy, target.Numbers);
        return ref target;
    }

    [SkipLocalsInit]
    private static void Run2D(ref GridLine line, int runStart, int runEnd, double cellX, double cellY, ref GridWork2D work)
    {
        ref GridCell2D cell = ref LookupCell2D(line.Seed, cellX, cellY, work.Cells);
        double squish = (cell.X + cell.Y + 0.0) * SQUISH_2D;
        double baseX = cell.X + squish;
        double dy0 = line.Y - (cell.Y + squish);
        ref double xsRef = ref MemoryMarshal.GetReference(work.Xs);
        double d0 = Unsafe.Add(ref xsRef, runStart) - baseX;
        double d1 = Unsafe.Add(ref xsRef, runEnd - 1) - baseX;
        double dLo = d0 <= d1 ? d0 : d1;
        double dHi = d0 <= d1 ? d1 : d0;

        ref double cxRef = ref MemoryMarshal.GetReference(RowCx16);
        ref double cyRef = ref MemoryMarshal.GetReference(RowCy16);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients2D);
        ReadOnlySpan<byte> numbers = cell.Numbers;
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        uint reachMask = ReachMask2D(ref cxRef, ref cyRef, dy0, dLo, dHi);

        Span<Point2D> points = stackalloc Point2D[RowPoints2D];
        ref Point2D ptsRef = ref MemoryMarshal.GetReference(points);
        int count = FillCompactPoints2D(reachMask, dy0, ref numRef, ref cxRef, ref cyRef, ref gradRef, ref ptsRef);

        ref double destRef = ref MemoryMarshal.GetReference(work.Destination);
        uint zeroMask = count switch
        {
            FourReachPoints => EvalRun4(runStart, runEnd, baseX, ref ptsRef, ref xsRef, ref destRef),
            FiveReachPoints => EvalRun5(runStart, runEnd, baseX, ref ptsRef, ref xsRef, ref destRef),
            SixReachPoints => EvalRun6(runStart, runEnd, baseX, ref ptsRef, ref xsRef, ref destRef),
            _ => EvalRunMany(runStart, runEnd, count, baseX, ref ptsRef, ref xsRef, ref destRef),
        };
        if (zeroMask != NoLane)
        {
            FixZeroSegment2D(ref line, runStart, runEnd, work.Destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FillCompactPoints2D(
        uint mask,
        double dy0,
        ref byte numRef,
        ref double cxRef,
        ref double cyRef,
        ref double gradRef,
        ref Point2D ptsRef)
    {
        int count = 0;
        while (mask != NoLane)
        {
            int point = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            double cx = Unsafe.Add(ref cxRef, point);
            double dy = dy0 + Unsafe.Add(ref cyRef, point);
            int gi = Unsafe.Add(ref numRef, point) * Components2D;
            ref Point2D slot = ref Unsafe.Add(ref ptsRef, count);
            slot.Cx = cx;
            slot.Dy2 = dy * dy;
            slot.Gx = Unsafe.Add(ref gradRef, gi);
            slot.GyDy = Unsafe.Add(ref gradRef, gi + 1) * dy;
            count++;
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReachMask2D(
        ref double cxRef,
        ref double cyRef,
        double dy0,
        double dLo,
        double dHi)
    {
        int width = Vector256<double>.Count;
        var two = Vector256.Create(SupportRadiusSquared);
        Vector256<double> zero = Vector256<double>.Zero;
        var vDy0 = Vector256.Create(dy0);
        var vDLo = Vector256.Create(dLo);
        var vDHi = Vector256.Create(dHi);
        var negSlack = Vector256.Create(-ReachSlack);
        uint r0 = GroupMask2D(ref cxRef, ref cyRef, 0, vDy0, vDLo, vDHi, two, negSlack, zero);
        uint r1 = GroupMask2D(ref cxRef, ref cyRef, width, vDy0, vDLo, vDHi, two, negSlack, zero);
        uint r2 = GroupMask2D(ref cxRef, ref cyRef, width * 2, vDy0, vDLo, vDHi, two, negSlack, zero);
        uint r3 = GroupMask2D(ref cxRef, ref cyRef, width * 3, vDy0, vDLo, vDHi, two, negSlack, zero);
        return (r0 | (r1 << width) | (r2 << (width * 2)) | (r3 << (width * 3))) & AllRowPoints2DMask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint GroupMask2D(
        ref double cxRef,
        ref double cyRef,
        int offset,
        Vector256<double> dy0,
        Vector256<double> dLo,
        Vector256<double> dHi,
        Vector256<double> two,
        Vector256<double> negSlack,
        Vector256<double> zero)
    {
        var cx = Vector256.LoadUnsafe(ref cxRef, (nuint)offset);
        Vector256<double> dy = dy0 + Vector256.LoadUnsafe(ref cyRef, (nuint)offset);
        Vector256<double> left = two - (dy * dy);
        Vector256<double> dxLo = dLo + cx;
        Vector256<double> dxHi = dHi + cx;
        var closest = Vector256.MaxNative(dxLo, Vector256.MinNative(dxHi, zero));
        return (Vector256.GreaterThan(left, zero) & Vector256.GreaterThan(left - (closest * closest), negSlack)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryWindow2D(
        double cx,
        double left,
        double firstDistance,
        double stepX,
        double invStep,
        int length,
        int width,
        out int from,
        out int to)
    {
        // UGG override: UGG3102
        // Why: A false answer means the point cannot reach any sample in this run and contributes zero.
        if (WindowFastSqrt(cx, left, firstDistance, stepX, invStep, length, width, out from, out to))
        {
            to = (to + (width - 1)) & -width;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FixZeroSegment2D(ref GridLine line, int start, int end, Span<double> destination)
    {
        for (int at = start; at < end; at++)
        {
            if (destination[at] == 0.0)
            {
                double x = line.X + ((line.First + at) * line.StepX);
                destination[at] = Sample(ref line, x);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint EvalRun4(
        int at,
        int runEnd,
        double baseX,
        ref Point2D ptsRef,
        ref double xsRef,
        ref double destRef)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * 2;
        var vBaseX = Vector256.Create(baseX);
        var two = Vector256.Create(SupportRadiusSquared);
        Vector256<double> zero = Vector256<double>.Zero;
        Vector256<double> anyZero = zero;

        int pairEnd = runEnd - pairWidth;
        for (; at <= pairEnd; at += pairWidth)
        {
            Vector256<double> d0 = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - vBaseX;
            Vector256<double> d1 = Vector256.LoadUnsafe(ref xsRef, (nuint)(at + width)) - vBaseX;
            EvaluatePairTerm2D(d0, d1, ref ptsRef, two, zero, out Vector256<double> s0, out Vector256<double> s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 1), two, zero, ref s0, ref s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 2), two, zero, ref s0, ref s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 3), two, zero, ref s0, ref s1);
            var norm = Vector256.Create(NORM_2D);
            (s0 * norm).StoreUnsafe(ref destRef, (nuint)at);
            (s1 * norm).StoreUnsafe(ref destRef, (nuint)(at + width));
            anyZero |= Vector256.Equals(s0, zero) | Vector256.Equals(s1, zero);
        }

        while (at < runEnd)
        {
            Vector256<double> d = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - vBaseX;
            Vector256<double> s = EvalVec4(d, ref ptsRef, two, zero);
            int remaining = runEnd - at;
            if (remaining < width)
            {
                return StoreTailAndCheckZero2D(at, remaining, s, zero, anyZero, ref destRef);
            }

            (s * Vector256.Create(NORM_2D)).StoreUnsafe(ref destRef, (nuint)at);
            anyZero |= Vector256.Equals(s, zero);
            at += width;
        }

        return anyZero.ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint EvalRun5(
        int at,
        int runEnd,
        double baseX,
        ref Point2D ptsRef,
        ref double xsRef,
        ref double destRef)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * 2;
        var vBaseX = Vector256.Create(baseX);
        var two = Vector256.Create(SupportRadiusSquared);
        Vector256<double> zero = Vector256<double>.Zero;
        Vector256<double> anyZero = zero;

        int pairEnd = runEnd - pairWidth;
        for (; at <= pairEnd; at += pairWidth)
        {
            Vector256<double> d0 = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - vBaseX;
            Vector256<double> d1 = Vector256.LoadUnsafe(ref xsRef, (nuint)(at + width)) - vBaseX;
            EvaluatePairTerm2D(d0, d1, ref ptsRef, two, zero, out Vector256<double> s0, out Vector256<double> s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 1), two, zero, ref s0, ref s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 2), two, zero, ref s0, ref s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 3), two, zero, ref s0, ref s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 4), two, zero, ref s0, ref s1);
            var norm = Vector256.Create(NORM_2D);
            (s0 * norm).StoreUnsafe(ref destRef, (nuint)at);
            (s1 * norm).StoreUnsafe(ref destRef, (nuint)(at + width));
            anyZero |= Vector256.Equals(s0, zero) | Vector256.Equals(s1, zero);
        }

        while (at < runEnd)
        {
            Vector256<double> d = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - vBaseX;
            Vector256<double> s = EvalVec5(d, ref ptsRef, two, zero);
            int remaining = runEnd - at;
            if (remaining < width)
            {
                return StoreTailAndCheckZero2D(at, remaining, s, zero, anyZero, ref destRef);
            }

            (s * Vector256.Create(NORM_2D)).StoreUnsafe(ref destRef, (nuint)at);
            anyZero |= Vector256.Equals(s, zero);
            at += width;
        }

        return anyZero.ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint EvalRun6(
        int at,
        int runEnd,
        double baseX,
        ref Point2D ptsRef,
        ref double xsRef,
        ref double destRef)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * 2;
        var vBaseX = Vector256.Create(baseX);
        var two = Vector256.Create(SupportRadiusSquared);
        Vector256<double> zero = Vector256<double>.Zero;
        Vector256<double> anyZero = zero;

        int pairEnd = runEnd - pairWidth;
        for (; at <= pairEnd; at += pairWidth)
        {
            Vector256<double> d0 = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - vBaseX;
            Vector256<double> d1 = Vector256.LoadUnsafe(ref xsRef, (nuint)(at + width)) - vBaseX;
            EvaluatePairTerm2D(d0, d1, ref ptsRef, two, zero, out Vector256<double> s0, out Vector256<double> s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 1), two, zero, ref s0, ref s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 2), two, zero, ref s0, ref s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 3), two, zero, ref s0, ref s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 4), two, zero, ref s0, ref s1);
            AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, 5), two, zero, ref s0, ref s1);
            var norm = Vector256.Create(NORM_2D);
            (s0 * norm).StoreUnsafe(ref destRef, (nuint)at);
            (s1 * norm).StoreUnsafe(ref destRef, (nuint)(at + width));
            anyZero |= Vector256.Equals(s0, zero) | Vector256.Equals(s1, zero);
        }

        while (at < runEnd)
        {
            Vector256<double> d = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - vBaseX;
            Vector256<double> s = EvalVec6(d, ref ptsRef, two, zero);
            int remaining = runEnd - at;
            if (remaining < width)
            {
                return StoreTailAndCheckZero2D(at, remaining, s, zero, anyZero, ref destRef);
            }

            (s * Vector256.Create(NORM_2D)).StoreUnsafe(ref destRef, (nuint)at);
            anyZero |= Vector256.Equals(s, zero);
            at += width;
        }

        return anyZero.ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint EvalRunMany(
        int at,
        int runEnd,
        int count,
        double baseX,
        ref Point2D ptsRef,
        ref double xsRef,
        ref double destRef)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * 2;
        var vBaseX = Vector256.Create(baseX);
        var two = Vector256.Create(SupportRadiusSquared);
        Vector256<double> zero = Vector256<double>.Zero;
        Vector256<double> anyZero = zero;

        int pairEnd = runEnd - pairWidth;
        for (; at <= pairEnd; at += pairWidth)
        {
            Vector256<double> d0 = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - vBaseX;
            Vector256<double> d1 = Vector256.LoadUnsafe(ref xsRef, (nuint)(at + width)) - vBaseX;
            Vector256<double> s0 = zero;
            Vector256<double> s1 = zero;
            for (int i = 0; i < count; i++)
            {
                AddPairTerm2D(d0, d1, ref Unsafe.Add(ref ptsRef, i), two, zero, ref s0, ref s1);
            }

            var norm = Vector256.Create(NORM_2D);
            (s0 * norm).StoreUnsafe(ref destRef, (nuint)at);
            (s1 * norm).StoreUnsafe(ref destRef, (nuint)(at + width));
            anyZero |= Vector256.Equals(s0, zero) | Vector256.Equals(s1, zero);
        }

        while (at < runEnd)
        {
            Vector256<double> d = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - vBaseX;
            Vector256<double> s = zero;
            for (int i = 0; i < count; i++)
            {
                s += EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, i), two, zero);
            }

            int remaining = runEnd - at;
            if (remaining < width)
            {
                return StoreTailAndCheckZero2D(at, remaining, s, zero, anyZero, ref destRef);
            }

            (s * Vector256.Create(NORM_2D)).StoreUnsafe(ref destRef, (nuint)at);
            anyZero |= Vector256.Equals(s, zero);
            at += width;
        }

        return anyZero.ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalVec4(
        Vector256<double> d,
        ref Point2D ptsRef,
        Vector256<double> two,
        Vector256<double> zero)
    {
        Vector256<double> s = EvaluateVecTerm2D(d, ref ptsRef, two, zero);
        s += EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 1), two, zero);
        s += EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 2), two, zero);
        return s + EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 3), two, zero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalVec5(
        Vector256<double> d,
        ref Point2D ptsRef,
        Vector256<double> two,
        Vector256<double> zero)
    {
        Vector256<double> s = EvaluateVecTerm2D(d, ref ptsRef, two, zero);
        s += EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 1), two, zero);
        s += EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 2), two, zero);
        s += EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 3), two, zero);
        return s + EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 4), two, zero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvalVec6(
        Vector256<double> d,
        ref Point2D ptsRef,
        Vector256<double> two,
        Vector256<double> zero)
    {
        Vector256<double> s = EvaluateVecTerm2D(d, ref ptsRef, two, zero);
        s += EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 1), two, zero);
        s += EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 2), two, zero);
        s += EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 3), two, zero);
        s += EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 4), two, zero);
        return s + EvaluateVecTerm2D(d, ref Unsafe.Add(ref ptsRef, 5), two, zero);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint StoreTailAndCheckZero2D(
        int at,
        int tail,
        Vector256<double> s,
        Vector256<double> zero,
        Vector256<double> anyZero,
        ref double destRef)
    {
        Vector256<double> values = s * Vector256.Create(NORM_2D);
        Unsafe.Add(ref destRef, at) = values.ToScalar();
        if (tail >= Components2D)
        {
            Unsafe.Add(ref destRef, at + 1) = values.GetElement(1);
        }

        if (tail > Components2D)
        {
            Unsafe.Add(ref destRef, at + Components2D) = values.GetElement(Components2D);
        }

        uint tailZero = Vector256.Equals(s, zero).ExtractMostSignificantBits() & ((1u << tail) - 1);
        return anyZero.ExtractMostSignificantBits() | tailZero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EvaluatePairTerm2D(
        Vector256<double> d0,
        Vector256<double> d1,
        ref Point2D point,
        Vector256<double> two,
        Vector256<double> zero,
        out Vector256<double> t0,
        out Vector256<double> t1)
    {
        var vcx = Vector256.Create(point.Cx);
        Vector256<double> dx0 = d0 + vcx;
        Vector256<double> dx1 = d1 + vcx;
        var vdy2 = Vector256.Create(point.Dy2);
        var a0 = Vector256.MaxNative(two - (dx0 * dx0) - vdy2, zero);
        var a1 = Vector256.MaxNative(two - (dx1 * dx1) - vdy2, zero);
        a0 *= a0;
        a1 *= a1;
        a0 *= a0;
        a1 *= a1;
        var vgx = Vector256.Create(point.Gx);
        var vgy = Vector256.Create(point.GyDy);
        t0 = a0 * ((vgx * dx0) + vgy);
        t1 = a1 * ((vgx * dx1) + vgy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddPairTerm2D(
        Vector256<double> d0,
        Vector256<double> d1,
        ref Point2D point,
        Vector256<double> two,
        Vector256<double> zero,
        ref Vector256<double> s0,
        ref Vector256<double> s1)
    {
        var vcx = Vector256.Create(point.Cx);
        Vector256<double> dx0 = d0 + vcx;
        Vector256<double> dx1 = d1 + vcx;
        var vdy2 = Vector256.Create(point.Dy2);
        var a0 = Vector256.MaxNative(two - (dx0 * dx0) - vdy2, zero);
        var a1 = Vector256.MaxNative(two - (dx1 * dx1) - vdy2, zero);
        a0 *= a0;
        a1 *= a1;
        a0 *= a0;
        a1 *= a1;
        var vgx = Vector256.Create(point.Gx);
        var vgy = Vector256.Create(point.GyDy);
        s0 += a0 * ((vgx * dx0) + vgy);
        s1 += a1 * ((vgx * dx1) + vgy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EvaluateVecTerm2D(
        Vector256<double> d,
        ref Point2D point,
        Vector256<double> two,
        Vector256<double> zero)
    {
        Vector256<double> dx = d + Vector256.Create(point.Cx);
        var attn = Vector256.MaxNative(two - (dx * dx) - Vector256.Create(point.Dy2), zero);
        attn *= attn;
        attn *= attn;
        return attn * ((Vector256.Create(point.Gx) * dx) + Vector256.Create(point.GyDy));
    }

    private static bool Runs2D128(ref GridLine line, ref GridWork2D work)
    {
        int width = Vector128<double>.Count;
        int length = work.Destination.Length;
        uint all = (1u << width) - 1;
        var y = Vector128.Create(line.Y);
        var runX = Vector128.Create(double.NaN);
        Vector128<double> runY = runX;
        double cellX = double.NaN;
        double cellY = double.NaN;
        int runStart = 0;
        int at = 0;
        ref double xsRef = ref MemoryMarshal.GetReference(work.Xs);

        while (at < length)
        {
            int remaining = length - at;
            uint used = remaining >= width ? all : (1u << remaining) - 1;
            var xs = Vector128.LoadUnsafe(ref xsRef, (nuint)at);
            Skew2D128(xs, y, out Vector128<double> cellsX, out Vector128<double> cellsY, out uint taken);

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk with the fallback path, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            uint others = used & ~(Vector128.Equals(cellsX, runX) & Vector128.Equals(cellsY, runY)).ExtractMostSignificantBits();
            if (others != NoLane)
            {
                int nextAt = AdvanceRun2D128(ref line, at, used, others, cellsX, cellsY, ref runX, ref runY, ref cellX, ref cellY, ref runStart, ref xsRef, ref work);
                // UGG override: UGG3105
                // Why: SafeRunEnd2D only skips positions provably inside the current cell; otherwise the loop advances by width.
                if (nextAt > at + width)
                {
                    at = nextAt;
                    continue;
                }
            }

            at += width;
        }

        Run2D128(ref line, runStart, length, cellX, cellY, ref work);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AdvanceRun2D128(
        ref GridLine line,
        int at,
        uint used,
        uint others,
        Vector128<double> cellsX,
        Vector128<double> cellsY,
        ref Vector128<double> runX,
        ref Vector128<double> runY,
        ref double cellX,
        ref double cellY,
        ref int runStart,
        ref double xsRef,
        ref GridWork2D work)
    {
        int width = Vector128<double>.Count;
        int length = work.Destination.Length;
        while (others != NoLane)
        {
            int lane = BitOperations.TrailingZeroCount(others);
            if (at + lane > runStart)
            {
                Run2D128(ref line, runStart, at + lane, cellX, cellY, ref work);
            }

            runStart = at + lane;
            cellX = Extract(cellsX, lane);
            cellY = Extract(cellsY, lane);
            (runX, runY) = (Vector128.Create(cellX), Vector128.Create(cellY));
            if (work.CanSkipRow)
            {
                int safeEnd = SafeRunEnd2D(Unsafe.Add(ref xsRef, runStart), line.Y, cellX, cellY, runStart, length, line.StepX, work.InvSlopeX, work.InvSlopeY, ref xsRef);
                if (safeEnd > at + width)
                {
                    return safeEnd;
                }
            }

            uint rest = used & ~((2u << lane) - 1);
            others = rest & ~(Vector128.Equals(cellsX, runX) & Vector128.Equals(cellsY, runY)).ExtractMostSignificantBits();
        }

        return at + width;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew2D128(Vector128<double> x, Vector128<double> y, out Vector128<double> cellX, out Vector128<double> cellY, out uint taken)
    {
        Vector128<double> stretch = (x + y) * Vector128.Create(STRETCH_2D);
        cellX = Vector128.Floor(x + stretch);
        cellY = Vector128.Floor(y + stretch);
        Vector128<double> sum = cellX + cellY + Vector128<double>.Zero;
        var limit = Vector128.Create(LaneLimit);
        taken = (Vector128.LessThan(Vector128.Abs(cellX), limit) &
            Vector128.LessThan(Vector128.Abs(cellY), limit) &
            Vector128.LessThan(Vector128.Abs(sum), limit)).ExtractMostSignificantBits();
    }

    [SkipLocalsInit]
    private static void Run2D128(ref GridLine line, int runStart, int runEnd, double cellX, double cellY, ref GridWork2D work)
    {
        ref GridCell2D cell = ref LookupCell2D(line.Seed, cellX, cellY, work.Cells);
        double squish = (cellX + cellY + 0.0) * SQUISH_2D;
        double baseX = cellX + squish;
        double dy0 = line.Y - (cellY + squish);
        RunBounds(work.Xs, baseX, runStart, runEnd, out double firstDistance, out double dLo, out double dHi);

        int width = Vector128<double>.Count;
        int length = runEnd - runStart;
        int paddedLen = (length + (width - 1)) & -width;
        ref double xsRef = ref MemoryMarshal.GetReference(work.Xs);
        ref double dRef = ref MemoryMarshal.GetReference(work.Ds);
        ref double sumRef = ref MemoryMarshal.GetReference(work.Sums);
        var two = Vector128.Create(SupportRadiusSquared);
        Vector128<double> zero = Vector128<double>.Zero;
        PrepareRunBuffers2D128(ref xsRef, runStart, paddedLen, baseX, ref dRef, ref sumRef);

        ref double cxRef = ref MemoryMarshal.GetReference(RowCx16);
        ref double cyRef = ref MemoryMarshal.GetReference(RowCy16);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients2D);
        ReadOnlySpan<byte> numbers = cell.Numbers;
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);

        for (int point = 0; point < RowPoints2D; point++)
        {
            double cx = Unsafe.Add(ref cxRef, point);
            double dy = dy0 + Unsafe.Add(ref cyRef, point);
            double dySquared = dy * dy;
            double left = SupportRadiusSquared - dySquared;
            double dxLo = dLo + cx;
            double dxHi = dHi + cx;
            double closest = ClosestToZero(dxLo, dxHi);
            if (left > 0.0 && left - (closest * closest) > -ReachSlack)
            {
                double far = Math.Max(Math.Abs(dxLo), Math.Abs(dxHi));
                int from = 0;
                int to = paddedLen;
                if (left > far * far || TryWindow2D(cx, left, firstDistance, line.StepX, work.InvStep, length, width, out from, out to))
                {
                    int gi = Unsafe.Add(ref numRef, point) * Components2D;
                    AddPoint2D128(ref dRef, ref sumRef, from, to, cx, dySquared, Unsafe.Add(ref gradRef, gi), Unsafe.Add(ref gradRef, gi + 1) * dy, two, zero);
                }
            }
        }

        StoreRun2D128(ref line, runStart, length, ref sumRef, work.Destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PrepareRunBuffers2D128(ref double xsRef, int runStart, int paddedLen, double baseX, ref double dRef, ref double sumRef)
    {
        int width = Vector128<double>.Count;
        var fromX = Vector128.Create(baseX);
        Vector128<double> zero = Vector128<double>.Zero;
        int at = 0;
        do
        {
            (Vector128.LoadUnsafe(ref xsRef, (nuint)(runStart + at)) - fromX).StoreUnsafe(ref dRef, (nuint)at);
            zero.StoreUnsafe(ref sumRef, (nuint)at);
            at += width;
        }
        while (at < paddedLen);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddPoint2D128(
        ref double dRef,
        ref double sumRef,
        int from,
        int to,
        double cx,
        double dySquared,
        double gx,
        double gyDy,
        Vector128<double> two,
        Vector128<double> zero)
    {
        int width = Vector128<double>.Count;
        var vcx = Vector128.Create(cx);
        var vdy2 = Vector128.Create(dySquared);
        var vgx = Vector128.Create(gx);
        var vgy = Vector128.Create(gyDy);
        int at = from;
        do
        {
            Vector128<double> dx = Vector128.LoadUnsafe(ref dRef, (nuint)at) + vcx;
            var attn = Vector128.MaxNative(two - (dx * dx) - vdy2, zero);
            attn *= attn;
            attn *= attn;
            Vector128<double> sum = Vector128.LoadUnsafe(ref sumRef, (nuint)at) + (attn * ((vgx * dx) + vgy));
            sum.StoreUnsafe(ref sumRef, (nuint)at);
            at += width;
        }
        while (at < to);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRun2D128(ref GridLine line, int runStart, int length, ref double sumRef, Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int pairWidth = width * 2;
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        int at = 0;

        for (; at <= length - pairWidth; at += pairWidth)
        {
            var s = Vector128.LoadUnsafe(ref sumRef, (nuint)at);
            var t = Vector128.LoadUnsafe(ref sumRef, (nuint)(at + width));
            StorePair128(ref line, runStart + at, s, t, ref destRef, destination);
        }

        if (at <= length - width)
        {
            var s = Vector128.LoadUnsafe(ref sumRef, (nuint)at);
            StoreVector128(ref line, runStart + at, s, ref destRef, destination);
            at += width;
        }

        if (at < length)
        {
            var s = Vector128.LoadUnsafe(ref sumRef, (nuint)at);
            StoreFallback128(ref line, runStart + at, length - at, s, destination);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillCell2D(long seed, int cellX, int cellY, Span<byte> numbers)
    {
        ref int offsetRef = ref MemoryMarshal.GetReference(RowOffsets2D);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * Components2D];
        Span<ulong> words = stackalloc ulong[width];
        int sharedX = int.MaxValue;
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < RowPoints2D; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                int point = group + lane < RowPoints2D ? group + lane : group;
                int ci = point * Components2D;
                int offsetX = Unsafe.Add(ref offsetRef, ci);
                if (offsetX != sharedX)
                {
                    sharedX = offsetX;
                    FirstRound(unchecked((uint)(cellX + sharedX)), out a0, out b0);
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((uint)(cellY + Unsafe.Add(ref offsetRef, ci + 1)));
            }

            var a = Vector256.Create<ulong>(states[..width]);
            var b = Vector256.Create<ulong>(states[width..]);
            Mix(ref a, ref b, Vector256.Create<ulong>(words));
            Vector256<ulong> number = (Mixed(a, b, seed) >>> 29) & Vector256.Create(7UL);
            Unsafe.Add(ref numRef, group) = (byte)number.ToScalar();
            Unsafe.Add(ref numRef, group + 1) = (byte)number.GetElement(1);
            Unsafe.Add(ref numRef, group + 2) = (byte)number.GetElement(2);
            Unsafe.Add(ref numRef, group + 3) = (byte)number.GetElement(3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FirstRound(uint word, out uint a, out uint b)
    {
        // The state after a lattice point's first coordinate.
        uint first = HashStartA;
        uint second = HashStartB;
        Round(ref first, ref second, word);
        a = first;
        b = second;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Mixed(Vector256<ulong> a, Vector256<ulong> b, long seed)
    {
        // Index's rounds after the coordinates. The low 32 bits of each lane are the state that Index scales to a number.
        Mix(ref a, ref b, Vector256.Create((ulong)HashBeforeSeed1));
        Mix(ref a, ref b, Vector256.Create((ulong)HashBeforeSeed2));
        a ^= Vector256.Create(unchecked((ulong)seed));
        b ^= Vector256.Create(unchecked((ulong)seed) >> 32);
        Mix(ref a, ref b, Vector256.Create((ulong)HashAfterSeed1));
        Mix(ref a, ref b, Vector256.Create((ulong)HashAfterSeed2));
        Mix(ref a, ref b, Vector256.Create((ulong)HashAfterSeed3));
        Mix(ref a, ref b, Vector256.Create((ulong)HashAfterSeed4));
        Mix(ref a, ref b, Vector256.Create((ulong)HashAfterSeed5));
        return a ^ b;
    }

    /// <summary>Per-run precomputed constants for one reaching 2D lattice point.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Point2D
    {
        public double Cx;
        public double Dy2;
        public double Gx;
        public double GyDy;
    }

    /// <summary>Scratch buffers and row invariants shared across 2D grid runs.</summary>
    /// <param name="cells">The stack-allocated 2D cell hash table.</param>
    /// <param name="xs">The precomputed x coordinates for the current chunk.</param>
    /// <param name="ds">The scratch buffer holding run-relative x distances.</param>
    /// <param name="sums">The scratch buffer accumulating raw lattice sums for the current run.</param>
    /// <param name="invStep">The reciprocal horizontal step size.</param>
    [StructLayout(LayoutKind.Auto)]
    private ref struct GridWork2D(Span<GridCell2D> cells, ReadOnlySpan<double> xs, Span<double> ds, Span<double> sums, double invStep)
    {
        public Span<GridCell2D> Cells = cells;
        public ReadOnlySpan<double> Xs = xs;
        public Span<double> Ds = ds;
        public Span<double> Sums = sums;
        public Span<double> Destination;
        public double InvStep = invStep;
        public double InvSlopeX = 1.0 / (1.0 + STRETCH_2D) * invStep;
        public double InvSlopeY = 1.0 / STRETCH_2D * invStep;
        public bool CanSkipRow;
    }
}
