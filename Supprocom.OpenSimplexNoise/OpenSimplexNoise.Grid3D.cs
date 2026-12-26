using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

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

        Span<double> distances = stackalloc double[ChunkSamples + Vector256<double>.Count];
        Span<double> sums = stackalloc double[ChunkSamples + Vector256<double>.Count];
        Span<Prepared3D> prepared = stackalloc Prepared3D[RowPoints3D];
        bool useRuns = Math.Abs(line.StepX) <= LargestRunStep3D;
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
                RunChunks3D(ref line, invStep, useRuns, values, cells, slices, distances, sums, prepared, ref last);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunChunks3D(
        ref GridLine line,
        double invStep,
        bool useRuns,
        Span<double> values,
        Span<GridCell3D> cells,
        Span<Slice3D> slices,
        Span<double> distances,
        Span<double> sums,
        Span<Prepared3D> prepared,
        ref GridCell last)
    {
        for (int first = 0; first < values.Length; first += ChunkSamples)
        {
            // UGG override: UGG3104
            // Why: The row is taken a chunk at a time, and the next turn of the loop takes what is past this one.
            Span<double> chunk = values.Slice(first, Math.Min(ChunkSamples, values.Length - first));
            line.First = first;
            if (!useRuns || !Runs3D(ref line, invStep, chunk, cells, slices, distances, sums, prepared))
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
        Span<double> distances,
        Span<double> sums,
        Span<Prepared3D> prepared)
    {
        int width = Vector256<double>.Count;
        uint all = (1u << width) - 1;
        Vector256<double> start = Vector256.Create((double)line.First) + Counting;
        var step = Vector256.Create(line.StepX);
        var origin = Vector256.Create(line.X);
        var points = new Points { Y = Vector256.Create(line.Y), Z = Vector256.Create(line.Z) };
        var runX = Vector256.Create(double.NaN);
        Vector256<double> runY = runX;
        Vector256<double> runZ = runX;
        double cellX = double.NaN;
        double cellY = double.NaN;
        double cellZ = double.NaN;
        ulong runMask = 0;
        int runStart = 0;
        ReadOnlySpan<ulong> boxPoints = BoxPoints3D;

        for (int at = 0; at < destination.Length; at += width)
        {
            points.X = origin + ((start + Vector256.Create((double)at)) * step);
            Skew3D(ref points, out Skewed skewed, out uint taken);
            uint used = destination.Length - at >= width ? all : (1u << (destination.Length - at)) - 1;

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            Vector256<ulong> boxes = BoxIndices3D(ref skewed);
            uint others = used & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
            uint before = used;
            while (others != 0)
            {
                int lane = BitOperations.TrailingZeroCount(others);
                OrBoxRange3D(boxPoints, ref boxes, before, lane, ref runMask);
                if (at + lane > runStart)
                {
                    Run3D(ref line, invStep, runStart, at + lane, cellX, cellY, cellZ, runMask, cells, slices, distances, sums, prepared);
                }

                runStart = at + lane;
                runMask = boxPoints[(int)boxes[lane]];
                (cellX, cellY, cellZ) = (skewed.CellX[lane], skewed.CellY[lane], skewed.CellZ[lane]);
                (runX, runY, runZ) = (Vector256.Create(cellX), Vector256.Create(cellY), Vector256.Create(cellZ));
                before = used & ~((2u << lane) - 1);
                others = before & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
            }

            OrBoxRange3D(boxPoints, ref boxes, before, width, ref runMask);
        }

        Run3D(ref line, invStep, runStart, destination.Length, cellX, cellY, cellZ, runMask, cells, slices, distances, sums, prepared);
        Write(ref line, sums, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrBoxRange3D(ReadOnlySpan<ulong> boxPoints, ref Vector256<ulong> boxes, uint before, int endLane, ref ulong runMask)
    {
        uint slice = before & ((1u << endLane) - 1);
        while (slice != 0)
        {
            int k = BitOperations.TrailingZeroCount(slice);
            runMask |= boxPoints[(int)boxes[k]];
            slice &= slice - 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> BoxIndices3D(ref Skewed skewed)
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
        int cellSlot = CellSlot3D(cellX, cellY, cellZ, GridCells3D - 1);
        ref GridCell3D cell = ref cells[cellSlot];
        if (cell.X != cellX || cell.Y != cellY || cell.Z != cellZ)
        {
            int alt = cellSlot ^ 1;
            ref GridCell3D other = ref cells[alt];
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
                FillCell3D(seed, cellX, cellY, cellZ, cell.Numbers);
            }
        }

        numbers = cell.Numbers;
        long zBits = BitConverter.DoubleToInt64Bits(z);
        ref Slice3D slice = ref slices[cellSlot & (SliceCache3D - 1)];
        if (slice.CellX != cellX || slice.CellY != cellY || slice.CellZ != cellZ || slice.ZBits != zBits)
        {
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
        ReadOnlySpan<double> constants = RowConstants3D;
        ReadOnlySpan<double> gradients = Gradients3D;
        Span<double> dz2s = slice.Dz2;
        Span<double> gzDzs = slice.GzDz;
        ulong validMask = 0;

        for (int point = 0; point < RowPoints3D; point++)
        {
            double dz = dz0 + constants[(point * Components3D) + 2];
            double dzSquared = dz * dz;
            dz2s[point] = dzSquared;
            if (dzSquared < SupportRadiusSquared)
            {
                validMask |= 1UL << point;
                gzDzs[point] = gradients[(numbers[point] * Components3D) + 2] * dz;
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
        Span<double> distances,
        Span<double> sums,
        Span<Prepared3D> prepared)
    {
        double squish = (cellX + cellY + cellZ + 0.0) * SQUISH_3D;
        ref Slice3D slice = ref LookupSlice3D(line.Seed, cellX, cellY, cellZ, line.Z, squish, cells, slices, out Span<byte> numbers);
        double dy0 = line.Y - (cellY + squish);
        FillDistances(line.X, line.First, line.StepX, cellX + squish, runStart, runEnd, distances, sums);
        RunBounds(distances, runStart, runEnd, out double firstDistance, out double dLo, out double dHi);
        ReadOnlySpan<double> constants = RowConstants3D;
        ReadOnlySpan<double> gradients = Gradients3D;
        ReadOnlySpan<double> dz2s = slice.Dz2;
        ReadOnlySpan<double> gzDzs = slice.GzDz;
        int length = runEnd - runStart;
        bool wholeRun = length <= ShortRunLimit;
        ulong mask = runMask & slice.ValidZMask;
        int count = 0;

        while (mask != 0)
        {
            int point = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int constantIndex = point * Components3D;
            double dy = dy0 + constants[constantIndex + 1];
            double dySquared = dy * dy;
            double dzSquared = dz2s[point];
            double left = SupportRadiusSquared - dySquared - dzSquared;
            if (left > 0.0 && CheckWindow3D(constants[constantIndex], left, firstDistance, dLo, dHi, line.StepX, invStep, length, wholeRun, out int from, out int to))
            {
                int gradient = numbers[point] * Components3D;
                prepared[count] = new Prepared3D
                {
                    ConstantX = constants[constantIndex],
                    SquaredY = dySquared,
                    SquaredZ = dzSquared,
                    GradientX = gradients[gradient],
                    PartY = gradients[gradient + 1] * dy,
                    PartZ = gzDzs[point],
                    From = runStart + from,
                    To = runStart + to,
                };
                count++;
            }
        }

        Passes3D(prepared[..count], distances, sums);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CheckWindow3D(double constantX, double left, double firstDistance, double dLo, double dHi, double step, double invStep, int length, bool wholeRun, out int from, out int to)
    {
        if (wholeRun)
        {
            from = 0;
            to = length;
            return ReachesRun(constantX, left, dLo, dHi);
        }

        return WindowFast(constantX, left, firstDistance, dLo, dHi, step, invStep, length, out from, out to);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Passes3D(ReadOnlySpan<Prepared3D> prepared, ReadOnlySpan<double> distances, Span<double> sums)
    {
        foreach (ref readonly Prepared3D item in prepared)
        {
            var shared = new Shared
            {
                ConstantX = Vector256.Create(item.ConstantX),
                GradientX = Vector256.Create(item.GradientX),
                SquaredY = Vector256.Create(item.SquaredY),
                SquaredZ = Vector256.Create(item.SquaredZ),
                PartY = Vector256.Create(item.PartY),
                PartZ = Vector256.Create(item.PartZ),
            };
            Pass3D(distances, sums, item.From, item.To, ref shared);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass3D(ReadOnlySpan<double> distances, Span<double> sums, int from, int to, ref Shared shared)
    {
        // Adds one lattice point's terms to the samples from..to. Out of reach, attn is taken as 0 and the term is a zero,
        // which changes no bit of a sum that started at +0.0.
        int width = Vector256<double>.Count;
        Vector256<double> cx = shared.ConstantX;
        Vector256<double> gx = shared.GradientX;
        Vector256<double> dy2 = shared.SquaredY;
        Vector256<double> dz2 = shared.SquaredZ;
        Vector256<double> gy = shared.PartY;
        Vector256<double> gz = shared.PartZ;
        var reach = Vector256.Create(SupportRadiusSquared);
        ref double distance = ref MemoryMarshal.GetReference(distances);
        ref double sum = ref MemoryMarshal.GetReference(sums);
        for (int at = from; at < to; at += width)
        {
            Vector256<double> dx = Vector256.LoadUnsafe(ref distance, (nuint)at) + cx;
            var attn = Vector256.MaxNative(reach - (dx * dx) - dy2 - dz2, Vector256<double>.Zero);
            attn *= attn;
            (Vector256.LoadUnsafe(ref sum, (nuint)at) + (attn * attn * ((gx * dx) + gy + gz))).StoreUnsafe(ref sum, (nuint)at);
        }
    }

    private static void FillCell3D(long seed, double cellX, double cellY, double cellZ, Span<byte> numbers)
    {
        ReadOnlySpan<int> offsets = RowOffsets3D;
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * 2];
        Span<ulong> words = stackalloc ulong[width];
        uint count = (uint)Gradients3D.Length / Components3D;
        ReadOnlySpan<int> shared = [];
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < RowPoints3D; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                int point = group + lane;
                ReadOnlySpan<int> offset = offsets.Slice(point * Components3D, Components3D);
                if (!offset[..^1].SequenceEqual(shared))
                {
                    shared = offset[..^1];
                    FirstRound(unchecked((uint)((int)cellX + offset[0])), out a0, out b0);
                    Round(ref a0, ref b0, unchecked((uint)((int)cellY + offset[1])));
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((ulong)((long)cellZ + offset[2]));
            }

            var a = Vector256.Create<ulong>(states[..width]);
            var b = Vector256.Create<ulong>(states[width..]);
            Mix(ref a, ref b, Vector256.Create<ulong>(words));
            Vector256<ulong> number = Number(a, b, seed, count);
            for (int lane = 0; lane < width; lane++)
            {
                numbers[group + lane] = (byte)number[lane];
            }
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
    [StructLayout(LayoutKind.Auto)]
    private struct Prepared3D
    {
        public double ConstantX;
        public double SquaredY;
        public double SquaredZ;
        public double GradientX;
        public double PartY;
        public double PartZ;
        public int From;
        public int To;
    }
}
