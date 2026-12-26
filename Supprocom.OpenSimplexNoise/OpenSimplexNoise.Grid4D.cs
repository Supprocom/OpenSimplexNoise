using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    [SkipLocalsInit]
    private static void Grid4D(ref GridLine line, ref GridShape shape, Span<double> destination)
    {
        GridCell last = default;
        last.X = double.NaN;
        Span<GridCell4D> cells = stackalloc GridCell4D[GridCells4D];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i].X = double.NaN;
        }

        Span<Slice4D> slices = stackalloc Slice4D[SliceCache4D];
        for (int i = 0; i < slices.Length; i++)
        {
            slices[i].CellX = double.NaN;
        }

        Span<double> distances = stackalloc double[ChunkSamples + Vector256<double>.Count];
        Span<double> sums = stackalloc double[ChunkSamples + Vector256<double>.Count];
        Span<Prepared4D> prepared = stackalloc Prepared4D[RowPoints4D];
        bool useRuns = Math.Abs(line.StepX) <= LargestRunStep4D;
        double invStep = 1.0 / line.StepX;
        int countW = destination.Length / shape.CountX / shape.CountY / shape.CountZ;
        int rowBase = 0;

        for (int l = 0; l < countW; l++)
        {
            line.W = shape.W + (l * shape.StepW);
            for (int k = 0; k < shape.CountZ; k++)
            {
                line.Z = shape.Z + (k * shape.StepZ);
                for (int j = 0; j < shape.CountY; j++)
                {
                    line.Y = shape.Y + (j * shape.StepY);
                    Span<double> values = destination.Slice(rowBase, shape.CountX);
                    rowBase += shape.CountX;
                    RunChunks4D(ref line, invStep, useRuns, values, cells, slices, distances, sums, prepared, ref last);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunChunks4D(
        ref GridLine line,
        double invStep,
        bool useRuns,
        Span<double> values,
        Span<GridCell4D> cells,
        Span<Slice4D> slices,
        Span<double> distances,
        Span<double> sums,
        Span<Prepared4D> prepared,
        ref GridCell last)
    {
        for (int first = 0; first < values.Length; first += ChunkSamples)
        {
            // UGG override: UGG3104
            // Why: The row is taken a chunk at a time, and the next turn of the loop takes what is past this one.
            Span<double> chunk = values.Slice(first, Math.Min(ChunkSamples, values.Length - first));
            line.First = first;
            if (!useRuns || !Runs4D(ref line, invStep, chunk, cells, slices, distances, sums, prepared))
            {
                Row(ref line, chunk, ref last);
            }
        }
    }

    private static bool Runs4D(
        ref GridLine line,
        double invStep,
        Span<double> destination,
        Span<GridCell4D> cells,
        Span<Slice4D> slices,
        Span<double> distances,
        Span<double> sums,
        Span<Prepared4D> prepared)
    {
        int width = Vector256<double>.Count;
        uint all = (1u << width) - 1;
        Vector256<double> start = Vector256.Create((double)line.First) + Counting;
        var step = Vector256.Create(line.StepX);
        var origin = Vector256.Create(line.X);
        var points = new Points { Y = Vector256.Create(line.Y), Z = Vector256.Create(line.Z), W = Vector256.Create(line.W) };
        var runX = Vector256.Create(double.NaN);
        Vector256<double> runY = runX;
        Vector256<double> runZ = runX;
        Vector256<double> runW = runX;
        var cell = default(CellKey4D);
        ulong maskLow = 0;
        ulong maskHigh = 0;
        int runStart = 0;
        ReadOnlySpan<ulong> boxPoints = BoxPoints4D;

        for (int at = 0; at < destination.Length; at += width)
        {
            points.X = origin + ((start + Vector256.Create((double)at)) * step);
            Skew4D(ref points, out Skewed skewed, out uint taken);
            uint used = destination.Length - at >= width ? all : (1u << (destination.Length - at)) - 1;

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            Vector256<ulong> boxes = BoxIndices4D(ref skewed);
            uint others = used & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ) & Vector256.Equals(skewed.CellW, runW)).ExtractMostSignificantBits();
            uint before = used;
            while (others != 0)
            {
                int lane = BitOperations.TrailingZeroCount(others);
                OrBoxRange4D(boxPoints, ref boxes, before, lane, ref maskLow, ref maskHigh);
                if (at + lane > runStart)
                {
                    Run4D(ref line, invStep, runStart, at + lane, ref cell, maskLow, maskHigh, cells, slices, distances, sums, prepared);
                }

                runStart = at + lane;
                int box = (int)boxes[lane] * BoxWords4D;
                (maskLow, maskHigh) = (boxPoints[box], boxPoints[box + 1]);
                cell = new CellKey4D { X = skewed.CellX[lane], Y = skewed.CellY[lane], Z = skewed.CellZ[lane], W = skewed.CellW[lane] };
                (runX, runY, runZ, runW) = (Vector256.Create(cell.X), Vector256.Create(cell.Y), Vector256.Create(cell.Z), Vector256.Create(cell.W));
                before = used & ~((2u << lane) - 1);
                others = before & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ) & Vector256.Equals(skewed.CellW, runW)).ExtractMostSignificantBits();
            }

            OrBoxRange4D(boxPoints, ref boxes, before, width, ref maskLow, ref maskHigh);
        }

        Run4D(ref line, invStep, runStart, destination.Length, ref cell, maskLow, maskHigh, cells, slices, distances, sums, prepared);
        Write(ref line, sums, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrBoxRange4D(ReadOnlySpan<ulong> boxPoints, ref Vector256<ulong> boxes, uint before, int endLane, ref ulong maskLow, ref ulong maskHigh)
    {
        uint slice = before & ((1u << endLane) - 1);
        while (slice != 0)
        {
            int k = BitOperations.TrailingZeroCount(slice);
            int box = (int)boxes[k] * BoxWords4D;
            maskLow |= boxPoints[box];
            maskHigh |= boxPoints[box + 1];
            slice &= slice - 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> BoxIndices4D(ref Skewed skewed)
    {
        var parts = Vector256.Create((double)Boxes4D);
        var mostPart = Vector256.Create(Boxes4D - 1.0);
        var boxX = Vector256.MinNative(Vector256.Floor(skewed.FractionX * parts), mostPart);
        var boxY = Vector256.MinNative(Vector256.Floor(skewed.FractionY * parts), mostPart);
        var boxZ = Vector256.MinNative(Vector256.Floor(skewed.FractionZ * parts), mostPart);
        var boxW = Vector256.MinNative(Vector256.Floor(skewed.FractionW * parts), mostPart);
        Vector256<double> box = boxX + (parts * (boxY + (parts * (boxZ + (parts * boxW)))));
        return Bits(box) & Vector256.Create((ulong)uint.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref Slice4D LookupSlice4D(long seed, ref CellKey4D key, double z, double w, double squish, Span<GridCell4D> cells, Span<Slice4D> slices, out Span<byte> numbers)
    {
        int cellSlot = CellSlot4D(key.X, key.Y, key.Z, key.W, GridCells4D - 1);
        ref GridCell4D cell = ref cells[cellSlot];
        if (cell.X != key.X || cell.Y != key.Y || cell.Z != key.Z || cell.W != key.W)
        {
            int alt = cellSlot ^ 1;
            ref GridCell4D other = ref cells[alt];
            if (other.X == key.X && other.Y == key.Y && other.Z == key.Z && other.W == key.W)
            {
                cell = ref other;
            }
            else
            {
                cell = ref double.IsNaN(cell.X) ? ref cell : ref other;
                (cell.X, cell.Y, cell.Z, cell.W) = (key.X, key.Y, key.Z, key.W);
                FillCell4D(seed, ref key, cell.Numbers);
            }
        }

        numbers = cell.Numbers;
        long zBits = BitConverter.DoubleToInt64Bits(z);
        long wBits = BitConverter.DoubleToInt64Bits(w);
        ref Slice4D slice = ref slices[cellSlot & (SliceCache4D - 1)];
        if (slice.CellX != key.X || slice.CellY != key.Y || slice.CellZ != key.Z || slice.CellW != key.W || slice.ZBits != zBits || slice.WBits != wBits)
        {
            FillSlice4D(ref slice, ref key, z, w, zBits, wBits, squish, numbers);
        }

        return ref slice;
    }

    private static void FillSlice4D(ref Slice4D slice, ref CellKey4D key, double z, double w, long zBits, long wBits, double squish, ReadOnlySpan<byte> numbers)
    {
        (slice.CellX, slice.CellY, slice.CellZ, slice.CellW) = (key.X, key.Y, key.Z, key.W);
        slice.ZBits = zBits;
        slice.WBits = wBits;
        double dz0 = z - (key.Z + squish);
        double dw0 = w - (key.W + squish);
        int half = numbers.Length / BoxWords4D;
        slice.ValidMaskLow = FillSliceWord4D(ref slice, 0, half, dz0, dw0, numbers);
        slice.ValidMaskHigh = FillSliceWord4D(ref slice, half, half, dz0, dw0, numbers);
    }

    private static ulong FillSliceWord4D(ref Slice4D slice, int offset, int count, double dz0, double dw0, ReadOnlySpan<byte> numbers)
    {
        ReadOnlySpan<double> constants = RowConstants4D;
        ReadOnlySpan<double> gradients = Gradients4D;
        Span<double> dz2s = slice.Dz2;
        Span<double> dw2s = slice.Dw2;
        Span<double> gzDzs = slice.GzDz;
        Span<double> gwDws = slice.GwDw;
        ulong valid = 0;

        for (int bit = 0; bit < count; bit++)
        {
            int point = offset + bit;
            int ci = point * Components4D;
            double dz = dz0 + constants[ci + 2];
            double dw = dw0 + constants[ci + 3];
            double dzSquared = dz * dz;
            double dwSquared = dw * dw;
            dz2s[point] = dzSquared;
            dw2s[point] = dwSquared;
            if (SupportRadiusSquared - dzSquared >= dwSquared)
            {
                valid |= 1UL << bit;
                int gi = numbers[point] * Components4D;
                gzDzs[point] = gradients[gi + 2] * dz;
                gwDws[point] = gradients[gi + 3] * dw;
            }
        }

        return valid;
    }

    private static void Run4D(
        ref GridLine line,
        double invStep,
        int runStart,
        int runEnd,
        ref CellKey4D key,
        ulong maskLow,
        ulong maskHigh,
        Span<GridCell4D> cells,
        Span<Slice4D> slices,
        Span<double> distances,
        Span<double> sums,
        Span<Prepared4D> prepared)
    {
        double squish = (key.X + key.Y + key.Z + key.W + 0.0) * SQUISH_4D;
        ref Slice4D slice = ref LookupSlice4D(line.Seed, ref key, line.Z, line.W, squish, cells, slices, out Span<byte> numbers);
        double dy0 = line.Y - (key.Y + squish);
        FillDistances(line.X, line.First, line.StepX, key.X + squish, runStart, runEnd, distances, sums);
        RunBounds(distances, runStart, runEnd, out double firstDistance, out double dLo, out double dHi);
        int length = runEnd - runStart;
        bool wholeRun = length <= ShortRunLimit;
        int count = 0;

        Collect4D(maskLow & slice.ValidMaskLow, 0, dy0, firstDistance, dLo, dHi, line.StepX, invStep, runStart, length, wholeRun, ref slice, numbers, prepared, ref count);
        Collect4D(maskHigh & slice.ValidMaskHigh, 64, dy0, firstDistance, dLo, dHi, line.StepX, invStep, runStart, length, wholeRun, ref slice, numbers, prepared, ref count);
        Passes4D(prepared[..count], distances, sums);
    }

    private static void Collect4D(
        ulong mask,
        int offset,
        double dy0,
        double firstDistance,
        double dLo,
        double dHi,
        double stepX,
        double invStep,
        int runStart,
        int length,
        bool wholeRun,
        ref Slice4D slice,
        ReadOnlySpan<byte> numbers,
        Span<Prepared4D> prepared,
        ref int count)
    {
        ReadOnlySpan<double> constants = RowConstants4D;
        ReadOnlySpan<double> gradients = Gradients4D;
        ReadOnlySpan<double> dz2s = slice.Dz2;
        ReadOnlySpan<double> dw2s = slice.Dw2;
        ReadOnlySpan<double> gzDzs = slice.GzDz;
        ReadOnlySpan<double> gwDws = slice.GwDw;

        while (mask != 0)
        {
            int point = offset + BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int ci = point * Components4D;
            double dy = dy0 + constants[ci + 1];
            double dySquared = dy * dy;
            double dzSquared = dz2s[point];
            double dwSquared = dw2s[point];
            double left = SupportRadiusSquared - dySquared - dzSquared - dwSquared;
            if (left > 0.0 && CheckWindow3D(constants[ci], left, firstDistance, dLo, dHi, stepX, invStep, length, wholeRun, out int from, out int to))
            {
                int gi = numbers[point] * Components4D;
                prepared[count] = new Prepared4D
                {
                    ConstantX = constants[ci],
                    SquaredY = dySquared,
                    SquaredZ = dzSquared,
                    SquaredW = dwSquared,
                    GradientX = gradients[gi],
                    PartY = gradients[gi + 1] * dy,
                    PartZ = gzDzs[point],
                    PartW = gwDws[point],
                    From = runStart + from,
                    To = runStart + to,
                };
                count++;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Passes4D(ReadOnlySpan<Prepared4D> prepared, ReadOnlySpan<double> distances, Span<double> sums)
    {
        foreach (ref readonly Prepared4D item in prepared)
        {
            var shared = new Shared
            {
                ConstantX = Vector256.Create(item.ConstantX),
                GradientX = Vector256.Create(item.GradientX),
                SquaredY = Vector256.Create(item.SquaredY),
                SquaredZ = Vector256.Create(item.SquaredZ),
                SquaredW = Vector256.Create(item.SquaredW),
                PartY = Vector256.Create(item.PartY),
                PartZ = Vector256.Create(item.PartZ),
                PartW = Vector256.Create(item.PartW),
            };
            Pass4D(distances, sums, item.From, item.To, ref shared);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass4D(ReadOnlySpan<double> distances, Span<double> sums, int from, int to, ref Shared shared)
    {
        // Adds one lattice point's terms to the samples from..to. Out of reach, attn is taken as 0 and the term is a zero,
        // which changes no bit of a sum that started at +0.0.
        int width = Vector256<double>.Count;
        Vector256<double> cx = shared.ConstantX;
        Vector256<double> gx = shared.GradientX;
        Vector256<double> dy2 = shared.SquaredY;
        Vector256<double> dz2 = shared.SquaredZ;
        Vector256<double> dw2 = shared.SquaredW;
        Vector256<double> gy = shared.PartY;
        Vector256<double> gz = shared.PartZ;
        Vector256<double> gw = shared.PartW;
        var reach = Vector256.Create(SupportRadiusSquared);
        ref double distance = ref MemoryMarshal.GetReference(distances);
        ref double sum = ref MemoryMarshal.GetReference(sums);
        for (int at = from; at < to; at += width)
        {
            Vector256<double> dx = Vector256.LoadUnsafe(ref distance, (nuint)at) + cx;
            var attn = Vector256.MaxNative(reach - (dx * dx) - dy2 - dz2 - dw2, Vector256<double>.Zero);
            attn *= attn;
            (Vector256.LoadUnsafe(ref sum, (nuint)at) + (attn * attn * ((gx * dx) + gy + gz + gw))).StoreUnsafe(ref sum, (nuint)at);
        }
    }

    private static void FillCell4D(long seed, ref CellKey4D key, Span<byte> numbers)
    {
        ReadOnlySpan<int> offsets = RowOffsets4D;
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * 2];
        Span<ulong> words = stackalloc ulong[width];
        ReadOnlySpan<int> shared = [];
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < RowPoints4D; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                int point = group + lane;
                ReadOnlySpan<int> offset = offsets.Slice(point * Components4D, Components4D);
                if (!offset[..^1].SequenceEqual(shared))
                {
                    shared = offset[..^1];
                    FirstRound(unchecked((uint)((int)key.X + offset[0])), out a0, out b0);
                    Round(ref a0, ref b0, unchecked((uint)((int)key.Y + offset[1])));
                    Round(ref a0, ref b0, unchecked((uint)((int)key.Z + offset[2])));
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((ulong)((long)key.W + offset[3]));
            }

            var a = Vector256.Create<ulong>(states[..width]);
            var b = Vector256.Create<ulong>(states[width..]);
            Mix(ref a, ref b, Vector256.Create<ulong>(words));
            Vector256<ulong> number = (Mixed(a, b, seed) >>> 26) & Vector256.Create(63UL);
            for (int lane = 0; lane < width; lane++)
            {
                numbers[group + lane] = (byte)number[lane];
            }
        }
    }

    private static void Learn4D(long seed, ref GridCell cell, ReadOnlySpan<int> points, Span<byte> numbers)
    {
        // Hashes the lattice points, four at a time, and puts their numbers into the cell's. The points come in ascending
        // order, so those that share all but the last coordinate follow one another: their first rounds are done once.
        ReadOnlySpan<int> offsets = RowOffsets4D;
        ReadOnlySpan<byte> places = RowPlaces4D;
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * 2];
        Span<ulong> words = stackalloc ulong[width];
        uint count = (uint)Gradients4D.Length / Components4D;
        ReadOnlySpan<int> shared = [];
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < points.Length; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                // A short last group repeats its first point, which then gets the same number twice.
                int point = points[group + lane < points.Length ? group + lane : group];
                ReadOnlySpan<int> offset = offsets.Slice(point * Components4D, Components4D);
                if (!offset[..^1].SequenceEqual(shared))
                {
                    shared = offset[..^1];
                    FirstRound(unchecked((uint)((int)cell.X + offset[0])), out a0, out b0);
                    Round(ref a0, ref b0, unchecked((uint)((int)cell.Y + offset[1])));
                    Round(ref a0, ref b0, unchecked((uint)((int)cell.Z + offset[2])));
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((ulong)((long)cell.W + offset[3]));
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

    /// <summary>The coordinates of a 4D lattice cell.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct CellKey4D
    {
        public double X;
        public double Y;
        public double Z;
        public double W;
    }

    /// <summary>A 4D lattice point's x-independent terms for one run.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Prepared4D
    {
        public double ConstantX;
        public double SquaredY;
        public double SquaredZ;
        public double SquaredW;
        public double GradientX;
        public double PartY;
        public double PartZ;
        public double PartW;
        public int From;
        public int To;
    }
}
