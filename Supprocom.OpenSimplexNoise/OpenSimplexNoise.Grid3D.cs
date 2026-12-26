using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    [SkipLocalsInit]
    private static void Grid3D(ref GridLine line, ref GridShape shape, Span<double> destination)
    {
        GridCell last = default;
        last.X = double.NaN;
        Span<GridCell3D> cells = stackalloc GridCell3D[GridCells3D];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i].X = double.NaN;
        }

        Span<Slice3D> slices = stackalloc Slice3D[SliceCache3D];
        for (int i = 0; i < slices.Length; i++)
        {
            slices[i].CellX = double.NaN;
        }

        Span<double> xsBuffer = stackalloc double[ChunkSamples + Vector256<double>.Count];
        Span<Prepared3D> prepared = stackalloc Prepared3D[RowPoints3D];
        bool useRuns = Math.Abs(line.StepX) <= LargestRunStep3D;
        bool prefilled = useRuns && shape.CountX <= ChunkSamples;
        if (prefilled)
        {
            FillXs(line.X, line.StepX, 0, shape.CountX, xsBuffer);
        }

        double invStep = 1.0 / line.StepX;
        int countZ = destination.Length / shape.CountX / shape.CountY;
        int rowBase = 0;

        for (int k = 0; k < countZ; k++)
        {
            line.Z = shape.Z + (k * shape.StepZ);
            for (int j = 0; j < shape.CountY; j++)
            {
                line.Y = shape.Y + (j * shape.StepY);
                Span<double> values = destination.Slice(rowBase, shape.CountX);
                rowBase += shape.CountX;
                RunChunks3D(ref line, invStep, useRuns, prefilled, values, cells, slices, xsBuffer, prepared, ref last);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunChunks3D(
        ref GridLine line,
        double invStep,
        bool useRuns,
        bool prefilled,
        Span<double> values,
        Span<GridCell3D> cells,
        Span<Slice3D> slices,
        Span<double> xsBuffer,
        Span<Prepared3D> prepared,
        ref GridCell last)
    {
        for (int first = 0; first < values.Length; first += ChunkSamples)
        {
            // UGG override: UGG3104
            // Why: The row is taken a chunk at a time, and the next turn of the loop takes what is past this one.
            Span<double> chunk = values.Slice(first, Math.Min(ChunkSamples, values.Length - first));
            line.First = first;
            if (useRuns && !prefilled)
            {
                FillXs(line.X, line.StepX, first, chunk.Length, xsBuffer);
            }

            bool ran = useRuns && (Avx2.IsSupported
                ? Runs3D(ref line, invStep, chunk, cells, slices, xsBuffer, prepared)
                : Runs3D128(ref line, invStep, chunk, cells, slices, xsBuffer, prepared));
            if (!ran)
            {
                Row(ref line, chunk, ref last);
            }
        }
    }

    private static bool Runs3D(
        ref GridLine line,
        double invStep,
        Span<double> destination,
        Span<GridCell3D> cells,
        Span<Slice3D> slices,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared3D> prepared)
    {
        int width = Vector256<double>.Count;
        uint all = (1u << width) - 1;
        var y = Vector256.Create(line.Y);
        var z = Vector256.Create(line.Z);
        var runX = Vector256.Create(double.NaN);
        (Vector256<double> runY, Vector256<double> runZ) = (runX, runX);
        (double cellX, double cellY, double cellZ) = (double.NaN, double.NaN, double.NaN);
        ulong runMask = 0;
        int runStart = 0;
        int fullEnd = destination.Length & -width;
        ref ulong boxRef = ref MemoryMarshal.GetReference(BoxPoints3D);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);

        for (int at = 0; at < fullEnd; at += width)
        {
            Vector256<double> xs = Vector256.LoadUnsafe(ref xsRef, (nuint)at);
            Skew3DGrid(xs, y, z, out GridSkew3D skewed, out uint taken);
            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if (taken != all)
            {
                return false;
            }

            Vector256<ulong> boxes = BoxIndices3D(ref skewed);
            uint others = all & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
            if (others == 0)
            {
                OrAllBoxes3D(ref boxRef, boxes, ref runMask);
            }
            else
            {
                AdvanceRun3D(ref line, invStep, at, all, others, ref skewed, boxes, ref boxRef, ref runX, ref runY, ref runZ, ref cellX, ref cellY, ref cellZ, ref runMask, ref runStart, cells, slices, xsBuffer, prepared, destination);
            }
        }

        if (fullEnd < destination.Length)
        {
            uint used = (1u << (destination.Length - fullEnd)) - 1;
            Vector256<double> xs = Vector256.LoadUnsafe(ref xsRef, (nuint)fullEnd);
            Skew3DGrid(xs, y, z, out GridSkew3D skewed, out uint taken);
            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            Vector256<ulong> boxes = BoxIndices3D(ref skewed);
            uint others = used & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
            AdvanceRun3D(ref line, invStep, fullEnd, used, others, ref skewed, boxes, ref boxRef, ref runX, ref runY, ref runZ, ref cellX, ref cellY, ref cellZ, ref runMask, ref runStart, cells, slices, xsBuffer, prepared, destination);
        }

        Run3D(ref line, invStep, runStart, destination.Length, cellX, cellY, cellZ, runMask, cells, slices, xsBuffer, prepared, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AdvanceRun3D(
        ref GridLine line,
        double invStep,
        int at,
        uint used,
        uint others,
        ref GridSkew3D skewed,
        Vector256<ulong> boxes,
        ref ulong boxRef,
        ref Vector256<double> runX,
        ref Vector256<double> runY,
        ref Vector256<double> runZ,
        ref double cellX,
        ref double cellY,
        ref double cellZ,
        ref ulong runMask,
        ref int runStart,
        Span<GridCell3D> cells,
        Span<Slice3D> slices,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared3D> prepared,
        Span<double> destination)
    {
        uint before = used;
        while (others != 0)
        {
            int lane = BitOperations.TrailingZeroCount(others);
            OrBoxRange3D(ref boxRef, boxes, before, lane, ref runMask);
            if (at + lane > runStart)
            {
                Run3D(ref line, invStep, runStart, at + lane, cellX, cellY, cellZ, runMask, cells, slices, xsBuffer, prepared, destination);
            }

            runStart = at + lane;
            runMask = Unsafe.Add(ref boxRef, (int)Extract(boxes, lane));
            cellX = Extract(skewed.CellX, lane);
            cellY = Extract(skewed.CellY, lane);
            cellZ = Extract(skewed.CellZ, lane);
            (runX, runY, runZ) = (Vector256.Create(cellX), Vector256.Create(cellY), Vector256.Create(cellZ));
            before = used & ~((2u << lane) - 1);
            others = before & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
        }

        OrBoxRange3D(ref boxRef, boxes, before, Vector256<double>.Count, ref runMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew3DGrid(Vector256<double> x, Vector256<double> y, Vector256<double> z, out GridSkew3D skewed, out uint taken)
    {
        Vector256<double> stretch = (x + y + z) * Vector256.Create(STRETCH_3D);
        Vector256<double> xs = x + stretch;
        Vector256<double> ys = y + stretch;
        Vector256<double> zs = z + stretch;
        skewed = default;
        skewed.CellX = Vector256.Floor(xs);
        skewed.CellY = Vector256.Floor(ys);
        skewed.CellZ = Vector256.Floor(zs);
        Vector256<double> sum = skewed.CellX + skewed.CellY + skewed.CellZ + Vector256<double>.Zero;
        skewed.FractionX = xs - skewed.CellX;
        skewed.FractionY = ys - skewed.CellY;
        skewed.FractionZ = zs - skewed.CellZ;
        var limit = Vector256.Create(LaneLimit);
        taken = (Vector256.LessThan(Vector256.Abs(sum), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellX), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellY), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellZ), limit)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrAllBoxes3D(ref ulong boxRef, Vector256<ulong> boxes, ref ulong runMask)
    {
        runMask |= Unsafe.Add(ref boxRef, (int)boxes.ToScalar())
            | Unsafe.Add(ref boxRef, (int)boxes.GetElement(1))
            | Unsafe.Add(ref boxRef, (int)boxes.GetElement(Components2D))
            | Unsafe.Add(ref boxRef, (int)boxes.GetElement(Components3D));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrBoxRange3D(ref ulong boxRef, Vector256<ulong> boxes, uint before, int endLane, ref ulong runMask)
    {
        uint slice = before & ((1u << endLane) - 1);
        if ((slice & 1u) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.ToScalar());
        }

        if ((slice & (1u << 1)) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.GetElement(1));
        }

        if ((slice & (1u << Components2D)) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.GetElement(Components2D));
        }

        if ((slice & (1u << Components3D)) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.GetElement(Components3D));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> BoxIndices3D(ref GridSkew3D skewed)
    {
        var parts = Vector256.Create((double)Boxes3D);
        var mostPart = Vector256.Create(Boxes3D - 1.0);
        var boxX = Vector256.MinNative(Vector256.Floor(skewed.FractionX * parts), mostPart);
        var boxY = Vector256.MinNative(Vector256.Floor(skewed.FractionY * parts), mostPart);
        var boxZ = Vector256.MinNative(Vector256.Floor(skewed.FractionZ * parts), mostPart);
        Vector256<double> box = boxX + (parts * (boxY + (parts * boxZ)));
        return Bits(box) & Vector256.Create((ulong)uint.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref Slice3D LookupSlice3D(long seed, double cellX, double cellY, double cellZ, double z, double squish, Span<GridCell3D> cells, Span<Slice3D> slices, out Span<byte> numbers)
    {
        int ix = CellBits(cellX);
        int iy = CellBits(cellY);
        int iz = CellBits(cellZ);
        int cellSlot = CellSlot3D(ix, iy, iz, GridCells3D - 1);
        ref GridCell3D cell = ref cells[cellSlot];
        if (cell.X != cellX || cell.Y != cellY || cell.Z != cellZ)
        {
            ref GridCell3D other = ref cells[cellSlot ^ 1];
            if (other.X == cellX && other.Y == cellY && other.Z == cellZ)
            {
                cell = ref other;
            }
            else
            {
                cell = ref double.IsNaN(cell.X) ? ref cell : ref other;
                cell.X = cellX;
                cell.Y = cellY;
                cell.Z = cellZ;
                FillCell3D(seed, ix, iy, iz, cell.Numbers);
            }
        }

        numbers = cell.Numbers;
        long zBits = BitConverter.DoubleToInt64Bits(z);
        int sliceSlot = cellSlot & (SliceCache3D - 1);
        ref Slice3D slice = ref slices[sliceSlot];
        if (slice.CellX != cellX || slice.CellY != cellY || slice.CellZ != cellZ || slice.ZBits != zBits)
        {
            ref Slice3D other = ref slices[sliceSlot ^ 1];
            if (other.CellX == cellX && other.CellY == cellY && other.CellZ == cellZ && other.ZBits == zBits)
            {
                return ref other;
            }

            slice = ref double.IsNaN(slice.CellX) || slice.ZBits != zBits ? ref slice : ref other;
            FillSlice3D(ref slice, cellX, cellY, cellZ, z, zBits, squish, numbers);
        }

        return ref slice;
    }

    private static void FillSlice3D(ref Slice3D slice, double cellX, double cellY, double cellZ, double z, long zBits, double squish, ReadOnlySpan<byte> numbers)
    {
        slice.CellX = cellX;
        slice.CellY = cellY;
        slice.CellZ = cellZ;
        slice.ZBits = zBits;
        double dz0 = z - (cellZ + squish);
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants3D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients3DPadded);
        ref double dz2Ref = ref MemoryMarshal.GetReference((Span<double>)slice.Dz2);
        ref double gzDzRef = ref MemoryMarshal.GetReference((Span<double>)slice.GzDz);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        ulong validMask = 0;

        for (int point = 0; point < RowPoints3D; point++)
        {
            double dz = dz0 + Unsafe.Add(ref constRef, (point * Components3D) + Components2D);
            double dzSquared = dz * dz;
            Unsafe.Add(ref dz2Ref, point) = dzSquared;
            if (dzSquared < SupportRadiusSquared)
            {
                validMask |= 1UL << point;
                Unsafe.Add(ref gzDzRef, point) = Unsafe.Add(ref gradRef, (Unsafe.Add(ref numRef, point) << 2) + Components2D) * dz;
            }
        }

        slice.ValidZMask = validMask;
    }

    private static void Run3D(
        ref GridLine line,
        double invStep,
        int runStart,
        int runEnd,
        double cellX,
        double cellY,
        double cellZ,
        ulong runMask,
        Span<GridCell3D> cells,
        Span<Slice3D> slices,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared3D> prepared,
        Span<double> destination)
    {
        double squish = (cellX + cellY + cellZ + 0.0) * SQUISH_3D;
        ref Slice3D slice = ref LookupSlice3D(line.Seed, cellX, cellY, cellZ, line.Z, squish, cells, slices, out Span<byte> numbers);
        double baseX = cellX + squish;
        double dy0 = line.Y - (cellY + squish);
        RunBounds(xsBuffer, baseX, runStart, runEnd, out double firstDistance, out double dLo, out double dHi);
        if (runEnd - runStart <= ShortRunLimit)
        {
            int count = CollectShort3D(runMask & slice.ValidZMask, dy0, dLo, dHi, ref slice, numbers, prepared);
            Fused3D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], destination);
        }
        else
        {
            RunLong3D(ref line, invStep, runStart, runEnd, runMask & slice.ValidZMask, dy0, baseX, firstDistance, dLo, dHi, ref slice, numbers, xsBuffer, prepared, destination);
        }
    }

    private static int CollectShort3D(ulong mask, double dy0, double dLo, double dHi, ref Slice3D slice, ReadOnlySpan<byte> numbers, Span<Prepared3D> prepared)
    {
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants3D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients3DPadded);
        ref double dz2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.Dz2);
        ref double gzDzRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.GzDz);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        ref Prepared3D prepRef = ref MemoryMarshal.GetReference(prepared);
        int count = 0;

        while (mask != 0)
        {
            int point = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int ci = point * Components3D;
            double cx = Unsafe.Add(ref constRef, ci);
            double dy = dy0 + Unsafe.Add(ref constRef, ci + 1);
            double dySquared = dy * dy;
            double dzSquared = Unsafe.Add(ref dz2Ref, point);
            double left = SupportRadiusSquared - dySquared - dzSquared;
            if (left > 0.0 && ReachesRun(cx, left, dLo, dHi))
            {
                int gi = Unsafe.Add(ref numRef, point) << 2;
                Unsafe.Add(ref prepRef, count) = new Prepared3D(cx, dySquared, dzSquared, Unsafe.Add(ref gradRef, gi), Unsafe.Add(ref gradRef, gi + 1) * dy, Unsafe.Add(ref gzDzRef, point));
                count++;
            }
        }

        return count;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunLong3D(
        ref GridLine line,
        double invStep,
        int runStart,
        int runEnd,
        ulong mask,
        double dy0,
        double baseX,
        double firstDistance,
        double dLo,
        double dHi,
        ref Slice3D slice,
        ReadOnlySpan<byte> numbers,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared3D> prepared,
        Span<double> destination)
    {
        Span<int> froms = stackalloc int[RowPoints3D];
        Span<int> tos = stackalloc int[RowPoints3D];
        Span<Prepared3D> active = stackalloc Prepared3D[RowPoints3D];
        int align = Avx2.IsSupported ? Vector256<double>.Count * 2 : Vector128<double>.Count * 2;
        int count = PrepareLong3D(mask, dy0, firstDistance, dLo, dHi, line.StepX, invStep, runStart, runEnd - runStart, align, ref slice, numbers, prepared, froms, tos, out bool hasPartial);
        if (!hasPartial)
        {
            Fused3D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], destination);
            return;
        }

        Segments3D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], froms[..count], tos[..count], active, destination);
    }

    private static int PrepareLong3D(
        ulong mask,
        double dy0,
        double firstDistance,
        double dLo,
        double dHi,
        double stepX,
        double invStep,
        int runStart,
        int length,
        int align,
        ref Slice3D slice,
        ReadOnlySpan<byte> numbers,
        Span<Prepared3D> prepared,
        Span<int> froms,
        Span<int> tos,
        out bool hasPartial)
    {
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants3D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients3DPadded);
        ref double dz2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.Dz2);
        ref double gzDzRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.GzDz);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        ref Prepared3D prepRef = ref MemoryMarshal.GetReference(prepared);
        ref int fromRef = ref MemoryMarshal.GetReference(froms);
        ref int toRef = ref MemoryMarshal.GetReference(tos);
        int count = 0;
        hasPartial = false;

        while (mask != 0)
        {
            int point = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int ci = point * Components3D;
            double cx = Unsafe.Add(ref constRef, ci);
            double dy = dy0 + Unsafe.Add(ref constRef, ci + 1);
            double dySquared = dy * dy;
            double dzSquared = Unsafe.Add(ref dz2Ref, point);
            double left = SupportRadiusSquared - dySquared - dzSquared;
            if (left > 0.0 && TryRunWindow(cx, left, firstDistance, dLo, dHi, stepX, invStep, length, align, out int from, out int to, ref hasPartial))
            {
                int gi = Unsafe.Add(ref numRef, point) << 2;
                Unsafe.Add(ref prepRef, count) = new Prepared3D(cx, dySquared, dzSquared, Unsafe.Add(ref gradRef, gi), Unsafe.Add(ref gradRef, gi + 1) * dy, Unsafe.Add(ref gzDzRef, point));
                Unsafe.Add(ref fromRef, count) = runStart + from;
                Unsafe.Add(ref toRef, count) = runStart + to;
                count++;
            }
        }

        return count;
    }

    private static void Segments3D(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int runStart,
        int runEnd,
        ReadOnlySpan<Prepared3D> prepared,
        ReadOnlySpan<int> froms,
        ReadOnlySpan<int> tos,
        Span<Prepared3D> active,
        Span<double> destination)
    {
        ref Prepared3D prepRef = ref MemoryMarshal.GetReference(prepared);
        ref int fromRef = ref MemoryMarshal.GetReference(froms);
        ref int toRef = ref MemoryMarshal.GetReference(tos);
        ref Prepared3D activeRef = ref MemoryMarshal.GetReference(active);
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

            Fused3D(ref line, xsBuffer, baseX, segStart, segEnd, active[..activeCount], destination);
            segStart = segEnd;
        }
    }

    private static bool Runs3D128(
        ref GridLine line,
        double invStep,
        Span<double> destination,
        Span<GridCell3D> cells,
        Span<Slice3D> slices,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared3D> prepared)
    {
        int width = Vector128<double>.Count;
        uint all = (1u << width) - 1;
        var y = Vector128.Create(line.Y);
        var z = Vector128.Create(line.Z);
        var runX = Vector128.Create(double.NaN);
        (Vector128<double> runY, Vector128<double> runZ) = (runX, runX);
        (double cellX, double cellY, double cellZ) = (double.NaN, double.NaN, double.NaN);
        ulong runMask = 0;
        int runStart = 0;
        ref ulong boxRef = ref MemoryMarshal.GetReference(BoxPoints3D);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);

        for (int at = 0; at < destination.Length; at += width)
        {
            Vector128<double> xs = Vector128.LoadUnsafe(ref xsRef, (nuint)at);
            Skew3D128(xs, y, z, out Skewed128 skewed, out uint taken);
            uint used = destination.Length - at >= width ? all : (1u << (destination.Length - at)) - 1;

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk with the fallback path, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            Vector128<ulong> boxes = BoxIndices3D128(ref skewed);
            uint others = used & ~(Vector128.Equals(skewed.CellX, runX) & Vector128.Equals(skewed.CellY, runY) & Vector128.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
            uint before = used;
            while (others != 0)
            {
                int lane = BitOperations.TrailingZeroCount(others);
                OrBoxRange3D128(ref boxRef, boxes, before, lane, ref runMask);
                if (at + lane > runStart)
                {
                    Run3D(ref line, invStep, runStart, at + lane, cellX, cellY, cellZ, runMask, cells, slices, xsBuffer, prepared, destination);
                }

                runStart = at + lane;
                runMask = Unsafe.Add(ref boxRef, (int)Extract(boxes, lane));
                cellX = Extract(skewed.CellX, lane);
                cellY = Extract(skewed.CellY, lane);
                cellZ = Extract(skewed.CellZ, lane);
                (runX, runY, runZ) = (Vector128.Create(cellX), Vector128.Create(cellY), Vector128.Create(cellZ));
                before = used & ~((2u << lane) - 1);
                others = before & ~(Vector128.Equals(skewed.CellX, runX) & Vector128.Equals(skewed.CellY, runY) & Vector128.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
            }

            OrBoxRange3D128(ref boxRef, boxes, before, width, ref runMask);
        }

        Run3D(ref line, invStep, runStart, destination.Length, cellX, cellY, cellZ, runMask, cells, slices, xsBuffer, prepared, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew3D128(Vector128<double> x, Vector128<double> y, Vector128<double> z, out Skewed128 skewed, out uint taken)
    {
        Vector128<double> stretch = (x + y + z) * Vector128.Create(STRETCH_3D);
        Vector128<double> xs = x + stretch;
        Vector128<double> ys = y + stretch;
        Vector128<double> zs = z + stretch;
        skewed = default;
        skewed.CellX = Vector128.Floor(xs);
        skewed.CellY = Vector128.Floor(ys);
        skewed.CellZ = Vector128.Floor(zs);
        Vector128<double> sum = skewed.CellX + skewed.CellY + skewed.CellZ + Vector128<double>.Zero;
        skewed.FractionX = xs - skewed.CellX;
        skewed.FractionY = ys - skewed.CellY;
        skewed.FractionZ = zs - skewed.CellZ;
        var limit = Vector128.Create(LaneLimit);
        taken = (Vector128.LessThan(Vector128.Abs(sum), limit) &
            Vector128.LessThan(Vector128.Abs(skewed.CellX), limit) &
            Vector128.LessThan(Vector128.Abs(skewed.CellY), limit) &
            Vector128.LessThan(Vector128.Abs(skewed.CellZ), limit)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> BoxIndices3D128(ref Skewed128 skewed)
    {
        var parts = Vector128.Create((double)Boxes3D);
        var mostPart = Vector128.Create(Boxes3D - 1.0);
        var boxX = Vector128.MinNative(Vector128.Floor(skewed.FractionX * parts), mostPart);
        var boxY = Vector128.MinNative(Vector128.Floor(skewed.FractionY * parts), mostPart);
        var boxZ = Vector128.MinNative(Vector128.Floor(skewed.FractionZ * parts), mostPart);
        return Bits128(boxX + (parts * (boxY + (parts * boxZ)))) & Vector128.Create((ulong)uint.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrBoxRange3D128(ref ulong boxRef, Vector128<ulong> boxes, uint before, int endLane, ref ulong runMask)
    {
        uint slice = before & ((1u << endLane) - 1);
        if ((slice & 1u) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.ToScalar());
        }

        if ((slice & (1u << 1)) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.GetElement(1));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused3D(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared3D> active,
        Span<double> destination)
    {
        if (Avx2.IsSupported)
        {
            Fused3D256(ref line, xsBuffer, baseX, segStart, segEnd, active, destination);
        }
        else
        {
            Fused3D128(ref line, xsBuffer, baseX, segStart, segEnd, active, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused3D256(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared3D> active,
        Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * 2;
        var two = Vector256.Create(SupportRadiusSquared);
        var norm = Vector256.Create(NORM_3D);
        Vector256<double> zero = Vector256<double>.Zero;
        var fromX = Vector256.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref Prepared3D p = ref MemoryMarshal.GetReference(active);
        int count = active.Length;
        int at = segStart;

        for (; at <= segEnd - pairWidth; at += pairWidth)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> dB = Vector256.LoadUnsafe(ref xsRef, (nuint)(at + width)) - fromX;
            SumPair3D(dA, dB, two, zero, ref p, count, out Vector256<double> s, out Vector256<double> t);
            StorePairUnclamped(ref line, at, s, t, norm, zero, ref destRef, destination);
        }

        if (at <= segEnd - width)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreVectorUnclamped(ref line, at, SumSingle3D(dA, two, zero, ref p, count), norm, zero, ref destRef, destination);
            at += width;
        }

        if (at < segEnd)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> s = SumSingle3D(dA, two, zero, ref p, count);
            StoreTailUnclamped(ref line, at, segEnd - at, s, norm, zero, ref destRef, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SumPair3D(Vector256<double> dA, Vector256<double> dB, Vector256<double> two, Vector256<double> zero, ref Prepared3D p, int count, out Vector256<double> s, out Vector256<double> t)
    {
        s = zero;
        t = zero;
        int batch = Vector256<double>.Count;
        int i = 0;
        for (; i <= count - batch; i += batch)
        {
            PairTerm3D(dA, dB, in Unsafe.Add(ref p, i), two, zero, ref s, ref t);
            PairTerm3D(dA, dB, in Unsafe.Add(ref p, i + 1), two, zero, ref s, ref t);
            PairTerm3D(dA, dB, in Unsafe.Add(ref p, i + 2), two, zero, ref s, ref t);
            PairTerm3D(dA, dB, in Unsafe.Add(ref p, i + 3), two, zero, ref s, ref t);
        }

        for (; i < count; i++)
        {
            PairTerm3D(dA, dB, in Unsafe.Add(ref p, i), two, zero, ref s, ref t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> SumSingle3D(Vector256<double> dA, Vector256<double> two, Vector256<double> zero, ref Prepared3D p, int count)
    {
        Vector256<double> s = zero;
        int batch = Vector256<double>.Count;
        int i = 0;
        for (; i <= count - batch; i += batch)
        {
            SingleTerm3D(dA, in Unsafe.Add(ref p, i), two, zero, ref s);
            SingleTerm3D(dA, in Unsafe.Add(ref p, i + 1), two, zero, ref s);
            SingleTerm3D(dA, in Unsafe.Add(ref p, i + 2), two, zero, ref s);
            SingleTerm3D(dA, in Unsafe.Add(ref p, i + 3), two, zero, ref s);
        }

        for (; i < count; i++)
        {
            SingleTerm3D(dA, in Unsafe.Add(ref p, i), two, zero, ref s);
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SingleTerm3D(Vector256<double> dA, in Prepared3D p, Vector256<double> two, Vector256<double> zero, ref Vector256<double> s)
    {
        Vector256<double> dx = dA + Vector256.Create(p.ConstantX);
        var attn = Vector256.MaxNative(two - (dx * dx) - Vector256.Create(p.SquaredY) - Vector256.Create(p.SquaredZ), zero);
        attn *= attn;
        attn *= attn;
        s += attn * ((Vector256.Create(p.GradientX) * dx) + Vector256.Create(p.PartY) + Vector256.Create(p.PartZ));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairTerm3D(
        Vector256<double> dA,
        Vector256<double> dB,
        in Prepared3D p,
        Vector256<double> two,
        Vector256<double> zero,
        ref Vector256<double> s,
        ref Vector256<double> t)
    {
        var cx = Vector256.Create(p.ConstantX);
        Vector256<double> dxA = dA + cx;
        Vector256<double> dxB = dB + cx;
        var dy2 = Vector256.Create(p.SquaredY);
        var dz2 = Vector256.Create(p.SquaredZ);
        var a = Vector256.MaxNative(two - (dxA * dxA) - dy2 - dz2, zero);
        var b = Vector256.MaxNative(two - (dxB * dxB) - dy2 - dz2, zero);
        a *= a;
        b *= b;
        a *= a;
        b *= b;
        var gx = Vector256.Create(p.GradientX);
        var gy = Vector256.Create(p.PartY);
        var gz = Vector256.Create(p.PartZ);
        s += a * ((gx * dxA) + gy + gz);
        t += b * ((gx * dxB) + gy + gz);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused3D128(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared3D> active,
        Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int pairWidth = width * 2;
        var two = Vector128.Create(SupportRadiusSquared);
        var fromX = Vector128.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref Prepared3D p = ref MemoryMarshal.GetReference(active);
        int count = active.Length;
        int at = segStart;

        for (; at <= segEnd - pairWidth; at += pairWidth)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector128<double> dB = Vector128.LoadUnsafe(ref xsRef, (nuint)(at + width)) - fromX;
            SumPair3D128(dA, dB, two, ref p, count, out Vector128<double> s, out Vector128<double> t);
            StorePair128(ref line, at, s, t, ref destRef, destination);
        }

        if (at <= segEnd - width)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreVector128(ref line, at, SumSingle3D128(dA, two, ref p, count), ref destRef, destination);
            at += width;
        }

        if (at < segEnd)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreFallback128(ref line, at, segEnd - at, SumSingle3D128(dA, two, ref p, count), destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SumPair3D128(Vector128<double> dA, Vector128<double> dB, Vector128<double> two, ref Prepared3D p, int count, out Vector128<double> s, out Vector128<double> t)
    {
        s = Vector128<double>.Zero;
        t = s;
        for (int i = 0; i < count; i++)
        {
            PairTerm3D128(dA, dB, in Unsafe.Add(ref p, i), two, ref s, ref t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> SumSingle3D128(Vector128<double> dA, Vector128<double> two, ref Prepared3D p, int count)
    {
        Vector128<double> s = Vector128<double>.Zero;
        for (int i = 0; i < count; i++)
        {
            ref readonly Prepared3D item = ref Unsafe.Add(ref p, i);
            Vector128<double> dx = dA + Vector128.Create(item.ConstantX);
            var attn = Vector128.MaxNative(two - (dx * dx) - Vector128.Create(item.SquaredY) - Vector128.Create(item.SquaredZ), Vector128<double>.Zero);
            attn *= attn;
            s += attn * attn * ((Vector128.Create(item.GradientX) * dx) + Vector128.Create(item.PartY) + Vector128.Create(item.PartZ));
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairTerm3D128(Vector128<double> dA, Vector128<double> dB, in Prepared3D p, Vector128<double> two, ref Vector128<double> s, ref Vector128<double> t)
    {
        var cx = Vector128.Create(p.ConstantX);
        Vector128<double> dxA = dA + cx;
        Vector128<double> dxB = dB + cx;
        var dy2 = Vector128.Create(p.SquaredY);
        var dz2 = Vector128.Create(p.SquaredZ);
        var a = Vector128.MaxNative(two - (dxA * dxA) - dy2 - dz2, Vector128<double>.Zero);
        var b = Vector128.MaxNative(two - (dxB * dxB) - dy2 - dz2, Vector128<double>.Zero);
        a *= a;
        b *= b;
        var gx = Vector128.Create(p.GradientX);
        var gy = Vector128.Create(p.PartY);
        var gz = Vector128.Create(p.PartZ);
        s += a * a * ((gx * dxA) + gy + gz);
        t += b * b * ((gx * dxB) + gy + gz);
    }

    private static void FillCell3D(long seed, int cellX, int cellY, int cellZ, Span<byte> numbers)
    {
        ref int offsetRef = ref MemoryMarshal.GetReference(RowOffsets3D);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * 2];
        Span<ulong> words = stackalloc ulong[width];
        uint count = (uint)Gradients3D.Length / Components3D;
        int sharedX = int.MaxValue;
        int sharedY = int.MaxValue;
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < RowPoints3D; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                int ci = (group + lane) * Components3D;
                int offsetX = Unsafe.Add(ref offsetRef, ci);
                int offsetY = Unsafe.Add(ref offsetRef, ci + 1);
                if (offsetX != sharedX || offsetY != sharedY)
                {
                    sharedX = offsetX;
                    sharedY = offsetY;
                    FirstRound(unchecked((uint)(cellX + offsetX)), out a0, out b0);
                    Round(ref a0, ref b0, unchecked((uint)(cellY + offsetY)));
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((uint)(cellZ + Unsafe.Add(ref offsetRef, ci + Components2D)));
            }

            var a = Vector256.Create<ulong>(states[..width]);
            var b = Vector256.Create<ulong>(states[width..]);
            Mix(ref a, ref b, Vector256.Create<ulong>(words));
            Vector256<ulong> number = Number(a, b, seed, count);
            Unsafe.Add(ref numRef, group) = (byte)number.ToScalar();
            Unsafe.Add(ref numRef, group + 1) = (byte)number.GetElement(1);
            Unsafe.Add(ref numRef, group + Components2D) = (byte)number.GetElement(Components2D);
            Unsafe.Add(ref numRef, group + Components3D) = (byte)number.GetElement(Components3D);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Number(Vector256<ulong> a, Vector256<ulong> b, long seed, uint count)
    {
        // Index, on every processor.
        return Multiply((Mixed(a, b, seed).AsUInt32() >>> 8).AsUInt64(), Vector256.Create((ulong)count)) >>> 24;
    }

    private static void Learn3D(long seed, ref GridCell cell, ReadOnlySpan<int> points, Span<byte> numbers)
    {
        // Hashes the lattice points, four at a time, and puts their numbers into the cell's. The points come in ascending
        // order, so those that share all but the last coordinate follow one another: their first rounds are done once.
        ReadOnlySpan<int> offsets = RowOffsets3D;
        ReadOnlySpan<byte> places = RowPlaces3D;
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * 2];
        Span<ulong> words = stackalloc ulong[width];
        uint count = (uint)Gradients3D.Length / Components3D;
        ReadOnlySpan<int> shared = [];
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < points.Length; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                // A short last group repeats its first point, which then gets the same number twice.
                int point = points[group + lane < points.Length ? group + lane : group];
                ReadOnlySpan<int> offset = offsets.Slice(point * Components3D, Components3D);
                if (!offset[..^1].SequenceEqual(shared))
                {
                    shared = offset[..^1];
                    FirstRound(unchecked((uint)((int)cell.X + offset[0])), out a0, out b0);
                    Round(ref a0, ref b0, unchecked((uint)((int)cell.Y + offset[1])));
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((ulong)((long)cell.Z + offset[2]));
            }

            var a = Vector256.Create<ulong>(states[..width]);
            var b = Vector256.Create<ulong>(states[width..]);
            Mix(ref a, ref b, Vector256.Create<ulong>(words));
            Vector256<ulong> number = Number(a, b, seed, count);
            for (int lane = 0; lane < width && group + lane < points.Length; lane++)
            {
                numbers[places[points[group + lane]]] = (byte)(number[lane] + 1);
            }
        }
    }

    /// <summary>A 3D lattice point's x-independent terms for one run.</summary>
    /// <param name="constantX">The x offset constant.</param>
    /// <param name="squaredY">The squared y distance.</param>
    /// <param name="squaredZ">The squared z distance.</param>
    /// <param name="gradientX">The x gradient component.</param>
    /// <param name="partY">The y gradient times dy.</param>
    /// <param name="partZ">The z gradient times dz.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly struct Prepared3D(double constantX, double squaredY, double squaredZ, double gradientX, double partY, double partZ)
    {
        public readonly double ConstantX = constantX;
        public readonly double SquaredY = squaredY;
        public readonly double SquaredZ = squaredZ;
        public readonly double GradientX = gradientX;
        public readonly double PartY = partY;
        public readonly double PartZ = partZ;
    }
}
