using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    [SkipLocalsInit]
    private static void Grid2D(ref GridLine line, ref GridShape shape, Span<double> destination)
    {
        var last2D = new LastCell2D { X = double.NaN };
        Span<GridCell2D> cells = stackalloc GridCell2D[GridCells2D];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i].X = double.NaN;
        }

        Span<double> xsBuffer = stackalloc double[ChunkSamples + Vector256<double>.Count];
        Span<Prepared2D> prepared = stackalloc Prepared2D[RowPoints2D];
        Span<Prepared2D> active = stackalloc Prepared2D[RowPoints2D];
        bool useRuns = Math.Abs(line.StepX) <= LargestRunStep2D;
        bool prefilled = useRuns && shape.CountX <= ChunkSamples;
        if (prefilled)
        {
            FillXs(line.X, line.StepX, 0, shape.CountX, xsBuffer);
        }

        double invStep = 1.0 / line.StepX;
        int rows = destination.Length / shape.CountX;

        for (int j = 0; j < rows; j++)
        {
            line.Y = shape.Y + (j * shape.StepY);
            Span<double> values = destination.Slice(j * shape.CountX, shape.CountX);
            for (int first = 0; first < shape.CountX; first += ChunkSamples)
            {
                // UGG override: UGG3104
                // Why: The row is taken a chunk at a time, and the next turn of the loop takes what is past this one.
                Span<double> chunk = values.Slice(first, Math.Min(ChunkSamples, shape.CountX - first));
                line.First = first;
                if (useRuns && !prefilled)
                {
                    FillXs(line.X, line.StepX, first, chunk.Length, xsBuffer);
                }

                bool ran = useRuns && (Avx2.IsSupported
                    ? Runs2D(ref line, invStep, chunk, cells, xsBuffer, prepared, active)
                    : Runs2D128(ref line, invStep, chunk, cells, xsBuffer, prepared, active));
                if (!ran)
                {
                    Row2D(line.Seed, line.X, line.Y, line.StepX, first, chunk, ref last2D);
                }
            }
        }
    }

    private static bool Runs2D(
        ref GridLine line,
        double invStep,
        Span<double> destination,
        Span<GridCell2D> cells,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared2D> prepared,
        Span<Prepared2D> active)
    {
        int width = Vector256<double>.Count;
        uint all = (1u << width) - 1;
        var y = Vector256.Create(line.Y);
        var runX = Vector256.Create(double.NaN);
        Vector256<double> runY = runX;
        double cellX = double.NaN;
        double cellY = double.NaN;
        int runStart = 0;
        int fullEnd = destination.Length & -width;
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);

        for (int at = 0; at < fullEnd; at += width)
        {
            var xs = Vector256.LoadUnsafe(ref xsRef, (nuint)at);
            Skew2DGrid(xs, y, out Vector256<double> cellsX, out Vector256<double> cellsY, out uint taken);

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if (taken != all)
            {
                return false;
            }

            uint others = all & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY)).ExtractMostSignificantBits();
            if (others != NoLane)
            {
                AdvanceRun2D(ref line, invStep, at, all, others, cellsX, cellsY, ref runX, ref runY, ref cellX, ref cellY, ref runStart, cells, xsBuffer, prepared, active, destination);
            }
        }

        if (fullEnd < destination.Length)
        {
            uint used = (1u << (destination.Length - fullEnd)) - 1;
            var xs = Vector256.LoadUnsafe(ref xsRef, (nuint)fullEnd);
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
                AdvanceRun2D(ref line, invStep, fullEnd, used, others, cellsX, cellsY, ref runX, ref runY, ref cellX, ref cellY, ref runStart, cells, xsBuffer, prepared, active, destination);
            }
        }

        Run2D(ref line, invStep, runStart, destination.Length, cellX, cellY, cells, xsBuffer, prepared, active, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AdvanceRun2D(
        ref GridLine line,
        double invStep,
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
        Span<GridCell2D> cells,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared2D> prepared,
        Span<Prepared2D> active,
        Span<double> destination)
    {
        while (others != 0)
        {
            int lane = BitOperations.TrailingZeroCount(others);
            if (at + lane > runStart)
            {
                Run2D(ref line, invStep, runStart, at + lane, cellX, cellY, cells, xsBuffer, prepared, active, destination);
            }

            runStart = at + lane;
            cellX = Extract(cellsX, lane);
            cellY = Extract(cellsY, lane);
            runX = Vector256.Create(cellX);
            runY = Vector256.Create(cellY);
            uint rest = used & ~((2u << lane) - 1);
            others = rest & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY)).ExtractMostSignificantBits();
        }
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
    private static void Run2D(
        ref GridLine line,
        double invStep,
        int runStart,
        int runEnd,
        double cellX,
        double cellY,
        Span<GridCell2D> cells,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared2D> prepared,
        Span<Prepared2D> active,
        Span<double> destination)
    {
        ref GridCell2D cell = ref LookupCell2D(line.Seed, cellX, cellY, cells);
        double squish = (cellX + cellY + 0.0) * SQUISH_2D;
        double baseX = cellX + squish;
        double dy0 = line.Y - (cellY + squish);
        RunBounds(xsBuffer, baseX, runStart, runEnd, out double firstDistance, out double dLo, out double dHi);
        Span<int> froms = stackalloc int[RowPoints2D];
        Span<int> tos = stackalloc int[RowPoints2D];
        int align = Avx2.IsSupported ? Vector256<double>.Count * 2 : Vector128<double>.Count * 2;
        int count = PrepareRun2D(line.StepX, invStep, runStart, runEnd - runStart, align, dy0, firstDistance, dLo, dHi, cell.Numbers, prepared, froms, tos, out bool hasPartial);
        // UGG override: UGG3105
        // Why: When every reaching point covers the entire run, skipping Segments2D gives the same values faster.
        if (!hasPartial)
        {
            Fused2D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], destination);
            return;
        }

        Segments2D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], froms[..count], tos[..count], active, destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PrepareRun2D(
        double stepX,
        double invStep,
        int runStart,
        int length,
        int align,
        double dy0,
        double firstDistance,
        double dLo,
        double dHi,
        ReadOnlySpan<byte> numbers,
        Span<Prepared2D> prepared,
        Span<int> froms,
        Span<int> tos,
        out bool hasPartial)
    {
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants2D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients2D);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        ref Prepared2D prepRef = ref MemoryMarshal.GetReference(prepared);
        ref int fromRef = ref MemoryMarshal.GetReference(froms);
        ref int toRef = ref MemoryMarshal.GetReference(tos);
        int count = 0;
        hasPartial = false;

        for (int point = 0; point < RowPoints2D; point++)
        {
            int ci = point * Components2D;
            double cx = Unsafe.Add(ref constRef, ci);
            double dy = dy0 + Unsafe.Add(ref constRef, ci + 1);
            double dySquared = dy * dy;
            double left = SupportRadiusSquared - dySquared;
            if (left > 0.0 && TryRunWindow(cx, left, firstDistance, dLo, dHi, stepX, invStep, length, align, out int from, out int to, ref hasPartial))
            {
                int gi = Unsafe.Add(ref numRef, point) * Components2D;
                Unsafe.Add(ref prepRef, count) = new Prepared2D(cx, dySquared, Unsafe.Add(ref gradRef, gi), Unsafe.Add(ref gradRef, gi + 1) * dy);
                Unsafe.Add(ref fromRef, count) = runStart + from;
                Unsafe.Add(ref toRef, count) = runStart + to;
                count++;
            }
        }

        return count;
    }

    private static void Segments2D(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int runStart,
        int runEnd,
        ReadOnlySpan<Prepared2D> prepared,
        ReadOnlySpan<int> froms,
        ReadOnlySpan<int> tos,
        Span<Prepared2D> active,
        Span<double> destination)
    {
        ref Prepared2D prepRef = ref MemoryMarshal.GetReference(prepared);
        ref int fromRef = ref MemoryMarshal.GetReference(froms);
        ref int toRef = ref MemoryMarshal.GetReference(tos);
        ref Prepared2D activeRef = ref MemoryMarshal.GetReference(active);
        int count = prepared.Length;
        int segStart = runStart;
        while (segStart < runEnd)
        {
            int segEnd = runEnd;
            int activeCount = 0;
            for (int i = 0; i < count; i++)
            {
                int from = Unsafe.Add(ref fromRef, i);
                int to = Unsafe.Add(ref toRef, i);
                if (from <= segStart && segStart < to)
                {
                    Unsafe.Add(ref activeRef, activeCount) = Unsafe.Add(ref prepRef, i);
                    activeCount++;
                    if (to < segEnd)
                    {
                        segEnd = to;
                    }
                }
                else if (from > segStart && from < segEnd)
                {
                    segEnd = from;
                }
            }

            Fused2D(ref line, xsBuffer, baseX, segStart, segEnd, active[..activeCount], destination);
            segStart = segEnd;
        }
    }

    private static bool Runs2D128(
        ref GridLine line,
        double invStep,
        Span<double> destination,
        Span<GridCell2D> cells,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared2D> prepared,
        Span<Prepared2D> active)
    {
        int width = Vector128<double>.Count;
        uint all = (1u << width) - 1;
        var y = Vector128.Create(line.Y);
        var runX = Vector128.Create(double.NaN);
        Vector128<double> runY = runX;
        double cellX = double.NaN;
        double cellY = double.NaN;
        int runStart = 0;
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);

        for (int at = 0; at < destination.Length; at += width)
        {
            var xs = Vector128.LoadUnsafe(ref xsRef, (nuint)at);
            Skew2D128(xs, y, out Vector128<double> cellsX, out Vector128<double> cellsY, out uint taken);
            uint used = destination.Length - at >= width ? all : (1u << (destination.Length - at)) - 1;

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk with the fallback path, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            uint others = used & ~(Vector128.Equals(cellsX, runX) & Vector128.Equals(cellsY, runY)).ExtractMostSignificantBits();
            while (others != 0)
            {
                int lane = BitOperations.TrailingZeroCount(others);
                if (at + lane > runStart)
                {
                    Run2D(ref line, invStep, runStart, at + lane, cellX, cellY, cells, xsBuffer, prepared, active, destination);
                }

                runStart = at + lane;
                cellX = Extract(cellsX, lane);
                cellY = Extract(cellsY, lane);
                (runX, runY) = (Vector128.Create(cellX), Vector128.Create(cellY));
                uint rest = used & ~((2u << lane) - 1);
                others = rest & ~(Vector128.Equals(cellsX, runX) & Vector128.Equals(cellsY, runY)).ExtractMostSignificantBits();
            }
        }

        Run2D(ref line, invStep, runStart, destination.Length, cellX, cellY, cells, xsBuffer, prepared, active, destination);
        return true;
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused2D(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared2D> active,
        Span<double> destination)
    {
        if (Avx2.IsSupported)
        {
            Fused2D256(ref line, xsBuffer, baseX, segStart, segEnd, active, destination);
        }
        else
        {
            Fused2D128(ref line, xsBuffer, baseX, segStart, segEnd, active, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused2D256(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared2D> active,
        Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * 2;
        var two = Vector256.Create(SupportRadiusSquared);
        var norm = Vector256.Create(NORM_2D);
        Vector256<double> zero = Vector256<double>.Zero;
        var fromX = Vector256.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref Prepared2D activeRef = ref MemoryMarshal.GetReference(active);
        int at = segStart;

        if (at <= segEnd - pairWidth)
        {
            at = Fused2DPairs(ref line, ref xsRef, ref destRef, destination, fromX, two, norm, zero, at, segEnd, ref activeRef, active.Length);
        }

        if (at <= segEnd - width)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> s = SumSingle2D(dA, two, zero, ref activeRef, active.Length);
            StoreVectorUnclamped(ref line, at, s, norm, zero, ref destRef, destination);
            at += width;
        }

        if (at < segEnd)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> s = SumSingle2D(dA, two, zero, ref activeRef, active.Length);
            StoreTailUnclamped(ref line, at, segEnd - at, s, norm, zero, ref destRef, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Fused2DPairs(
        ref GridLine line,
        ref double xsRef,
        ref double destRef,
        Span<double> destination,
        Vector256<double> fromX,
        Vector256<double> two,
        Vector256<double> norm,
        Vector256<double> zero,
        int at,
        int segEnd,
        ref Prepared2D p,
        int count)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * 2;
        for (; at <= segEnd - pairWidth; at += pairWidth)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> dB = Vector256.LoadUnsafe(ref xsRef, (nuint)(at + width)) - fromX;
            SumPair2D(dA, dB, two, zero, ref p, count, out Vector256<double> s, out Vector256<double> t);
            StorePairUnclamped(ref line, at, s, t, norm, zero, ref destRef, destination);
        }

        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SumPair2D(Vector256<double> dA, Vector256<double> dB, Vector256<double> two, Vector256<double> zero, ref Prepared2D p, int count, out Vector256<double> s, out Vector256<double> t)
    {
        s = zero;
        t = zero;
        int batch = Vector256<double>.Count;
        int i = 0;
        for (; i <= count - batch; i += batch)
        {
            PairTerm2D(dA, dB, in Unsafe.Add(ref p, i), two, zero, ref s, ref t);
            PairTerm2D(dA, dB, in Unsafe.Add(ref p, i + 1), two, zero, ref s, ref t);
            PairTerm2D(dA, dB, in Unsafe.Add(ref p, i + 2), two, zero, ref s, ref t);
            PairTerm2D(dA, dB, in Unsafe.Add(ref p, i + 3), two, zero, ref s, ref t);
        }

        for (; i < count; i++)
        {
            PairTerm2D(dA, dB, in Unsafe.Add(ref p, i), two, zero, ref s, ref t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> SumSingle2D(Vector256<double> dA, Vector256<double> two, Vector256<double> zero, ref Prepared2D p, int count)
    {
        Vector256<double> s = zero;
        int batch = Vector256<double>.Count;
        int i = 0;
        for (; i <= count - batch; i += batch)
        {
            SingleTerm2D(dA, in Unsafe.Add(ref p, i), two, zero, ref s);
            SingleTerm2D(dA, in Unsafe.Add(ref p, i + 1), two, zero, ref s);
            SingleTerm2D(dA, in Unsafe.Add(ref p, i + 2), two, zero, ref s);
            SingleTerm2D(dA, in Unsafe.Add(ref p, i + 3), two, zero, ref s);
        }

        for (; i < count; i++)
        {
            SingleTerm2D(dA, in Unsafe.Add(ref p, i), two, zero, ref s);
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SingleTerm2D(Vector256<double> dA, in Prepared2D p, Vector256<double> two, Vector256<double> zero, ref Vector256<double> s)
    {
        Vector256<double> dx = dA + Vector256.Create(p.ConstantX);
        var attn = Vector256.MaxNative(two - (dx * dx) - Vector256.Create(p.SquaredY), zero);
        attn *= attn;
        attn *= attn;
        s += attn * ((Vector256.Create(p.GradientX) * dx) + Vector256.Create(p.PartY));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairTerm2D(
        Vector256<double> dA,
        Vector256<double> dB,
        in Prepared2D p,
        Vector256<double> two,
        Vector256<double> zero,
        ref Vector256<double> s,
        ref Vector256<double> t)
    {
        var cx = Vector256.Create(p.ConstantX);
        Vector256<double> dxA = dA + cx;
        Vector256<double> dxB = dB + cx;
        var dy2 = Vector256.Create(p.SquaredY);
        var a = Vector256.MaxNative(two - (dxA * dxA) - dy2, zero);
        var b = Vector256.MaxNative(two - (dxB * dxB) - dy2, zero);
        a *= a;
        b *= b;
        a *= a;
        b *= b;
        var gx = Vector256.Create(p.GradientX);
        var gy = Vector256.Create(p.PartY);
        s += a * ((gx * dxA) + gy);
        t += b * ((gx * dxB) + gy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused2D128(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared2D> active,
        Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int pairWidth = width * 2;
        var two = Vector128.Create(SupportRadiusSquared);
        var fromX = Vector128.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref Prepared2D p = ref MemoryMarshal.GetReference(active);
        int count = active.Length;
        int at = segStart;

        for (; at <= segEnd - pairWidth; at += pairWidth)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector128<double> dB = Vector128.LoadUnsafe(ref xsRef, (nuint)(at + width)) - fromX;
            SumPair2D128(dA, dB, two, ref p, count, out Vector128<double> s, out Vector128<double> t);
            StorePair128(ref line, at, s, t, ref destRef, destination);
        }

        if (at <= segEnd - width)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreVector128(ref line, at, SumSingle2D128(dA, two, ref p, count), ref destRef, destination);
            at += width;
        }

        if (at < segEnd)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreFallback128(ref line, at, segEnd - at, SumSingle2D128(dA, two, ref p, count), destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SumPair2D128(Vector128<double> dA, Vector128<double> dB, Vector128<double> two, ref Prepared2D p, int count, out Vector128<double> s, out Vector128<double> t)
    {
        s = Vector128<double>.Zero;
        t = s;
        for (int i = 0; i < count; i++)
        {
            PairTerm2D128(dA, dB, in Unsafe.Add(ref p, i), two, ref s, ref t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> SumSingle2D128(Vector128<double> dA, Vector128<double> two, ref Prepared2D p, int count)
    {
        Vector128<double> s = Vector128<double>.Zero;
        for (int i = 0; i < count; i++)
        {
            ref readonly Prepared2D item = ref Unsafe.Add(ref p, i);
            Vector128<double> dx = dA + Vector128.Create(item.ConstantX);
            var attn = Vector128.MaxNative(two - (dx * dx) - Vector128.Create(item.SquaredY), Vector128<double>.Zero);
            attn *= attn;
            s += attn * attn * ((Vector128.Create(item.GradientX) * dx) + Vector128.Create(item.PartY));
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairTerm2D128(Vector128<double> dA, Vector128<double> dB, in Prepared2D p, Vector128<double> two, ref Vector128<double> s, ref Vector128<double> t)
    {
        var cx = Vector128.Create(p.ConstantX);
        Vector128<double> dxA = dA + cx;
        Vector128<double> dxB = dB + cx;
        var dy2 = Vector128.Create(p.SquaredY);
        var a = Vector128.MaxNative(two - (dxA * dxA) - dy2, Vector128<double>.Zero);
        var b = Vector128.MaxNative(two - (dxB * dxB) - dy2, Vector128<double>.Zero);
        a *= a;
        b *= b;
        var gx = Vector128.Create(p.GradientX);
        var gy = Vector128.Create(p.PartY);
        s += a * a * ((gx * dxA) + gy);
        t += b * b * ((gx * dxB) + gy);
    }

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

    /// <summary>A 2D lattice point's x-independent terms for one run.</summary>
    /// <param name="constantX">The x offset constant.</param>
    /// <param name="squaredY">The squared y distance.</param>
    /// <param name="gradientX">The x gradient component.</param>
    /// <param name="partY">The y gradient times dy.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly struct Prepared2D(double constantX, double squaredY, double gradientX, double partY)
    {
        public readonly double ConstantX = constantX;
        public readonly double SquaredY = squaredY;
        public readonly double GradientX = gradientX;
        public readonly double PartY = partY;
    }
}
