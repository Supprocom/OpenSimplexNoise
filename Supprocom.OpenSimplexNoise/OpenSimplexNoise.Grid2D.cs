using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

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

        Span<double> distances = stackalloc double[ChunkSamples + Vector256<double>.Count];
        Span<double> sums = stackalloc double[ChunkSamples + Vector256<double>.Count];
        Span<Prepared2D> prepared = stackalloc Prepared2D[RowPoints2D];
        bool useRuns = Math.Abs(line.StepX) <= LargestRunStep2D;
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
                if (!useRuns || !Runs2D(ref line, invStep, chunk, cells, distances, sums, prepared))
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
        Span<double> distances,
        Span<double> sums,
        Span<Prepared2D> prepared)
    {
        int width = Vector256<double>.Count;
        uint all = (1u << width) - 1;
        Vector256<double> start = Vector256.Create((double)line.First) + Counting;
        var step = Vector256.Create(line.StepX);
        var origin = Vector256.Create(line.X);
        var y = Vector256.Create(line.Y);
        var runX = Vector256.Create(double.NaN);
        Vector256<double> runY = runX;
        double cellX = double.NaN;
        double cellY = double.NaN;
        int runStart = 0;

        for (int at = 0; at < destination.Length; at += width)
        {
            Vector256<double> xs = origin + ((start + Vector256.Create((double)at)) * step);
            Skew2D(xs, y, out Vector256<double> cellsX, out Vector256<double> cellsY, out _, out _, out _, out uint taken);
            uint used = destination.Length - at >= width ? all : (1u << (destination.Length - at)) - 1;

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            uint others = used & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY)).ExtractMostSignificantBits();
            while (others != 0)
            {
                int lane = BitOperations.TrailingZeroCount(others);
                if (at + lane > runStart)
                {
                    Run2D(ref line, invStep, runStart, at + lane, cellX, cellY, cells, distances, sums, prepared);
                }

                runStart = at + lane;
                cellX = cellsX[lane];
                cellY = cellsY[lane];
                runX = Vector256.Create(cellX);
                runY = Vector256.Create(cellY);
                uint rest = used & ~((2u << lane) - 1);
                others = rest & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY)).ExtractMostSignificantBits();
            }
        }

        Run2D(ref line, invStep, runStart, destination.Length, cellX, cellY, cells, distances, sums, prepared);
        Write(ref line, sums, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref GridCell2D LookupCell2D(long seed, double cellX, double cellY, Span<GridCell2D> cells)
    {
        int slot = CellSlot2D(cellX, cellY, GridCells2D - 1);
        ref GridCell2D entry = ref cells[slot];
        if (entry.X == cellX && entry.Y == cellY)
        {
            return ref entry;
        }

        int alt = slot ^ 1;
        ref GridCell2D other = ref cells[alt];
        if (other.X == cellX && other.Y == cellY)
        {
            return ref other;
        }

        ref GridCell2D target = ref double.IsNaN(entry.X) ? ref entry : ref other;
        target.X = cellX;
        target.Y = cellY;
        FillCell2D(seed, cellX, cellY, target.Numbers);
        return ref target;
    }

    private static void Run2D(
        ref GridLine line,
        double invStep,
        int runStart,
        int runEnd,
        double cellX,
        double cellY,
        Span<GridCell2D> cells,
        Span<double> distances,
        Span<double> sums,
        Span<Prepared2D> prepared)
    {
        ref GridCell2D cell = ref LookupCell2D(line.Seed, cellX, cellY, cells);
        double squish = (cellX + cellY + 0.0) * SQUISH_2D;
        double dy0 = line.Y - (cellY + squish);
        FillDistances(line.X, line.First, line.StepX, cellX + squish, runStart, runEnd, distances, sums);
        RunBounds(distances, runStart, runEnd, out double firstDistance, out double dLo, out double dHi);
        ReadOnlySpan<double> constants = RowConstants2D;
        ReadOnlySpan<double> gradients = Gradients2D;
        ReadOnlySpan<byte> numbers = cell.Numbers;
        int length = runEnd - runStart;
        int count = 0;

        for (int point = 0; point < RowPoints2D; point++)
        {
            double cx = constants[point * Components2D];
            double dy = dy0 + constants[(point * Components2D) + 1];
            double dySquared = dy * dy;
            double left = SupportRadiusSquared - dySquared;
            if (left > 0.0 && WindowFast(cx, left, firstDistance, dLo, dHi, line.StepX, invStep, length, out int from, out int to))
            {
                int gradient = numbers[point] * Components2D;
                prepared[count] = new Prepared2D
                {
                    ConstantX = cx,
                    SquaredY = dySquared,
                    GradientX = gradients[gradient],
                    PartY = gradients[gradient + 1] * dy,
                    From = runStart + from,
                    To = runStart + to,
                };
                count++;
            }
        }

        foreach (ref readonly Prepared2D item in prepared[..count])
        {
            Pass2D(distances, sums, item.From, item.To, item.ConstantX, item.SquaredY, item.GradientX, item.PartY);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass2D(ReadOnlySpan<double> distances, Span<double> sums, int from, int to, double constantX, double squaredY, double gradientX, double partY)
    {
        // Adds one lattice point's terms to the samples from..to. Out of reach, attn is taken as 0 and the term is a zero,
        // which changes no bit of a sum that started at +0.0.
        int width = Vector256<double>.Count;
        var cx = Vector256.Create(constantX);
        var dy2 = Vector256.Create(squaredY);
        var gx = Vector256.Create(gradientX);
        var gy = Vector256.Create(partY);
        var reach = Vector256.Create(SupportRadiusSquared);
        ref double distance = ref MemoryMarshal.GetReference(distances);
        ref double sum = ref MemoryMarshal.GetReference(sums);
        for (int at = from; at < to; at += width)
        {
            Vector256<double> dx = Vector256.LoadUnsafe(ref distance, (nuint)at) + cx;
            var attn = Vector256.MaxNative(reach - (dx * dx) - dy2, Vector256<double>.Zero);
            attn *= attn;
            (Vector256.LoadUnsafe(ref sum, (nuint)at) + (attn * attn * ((gx * dx) + gy))).StoreUnsafe(ref sum, (nuint)at);
        }
    }

    private static void FillCell2D(long seed, double cellX, double cellY, Span<byte> numbers)
    {
        ReadOnlySpan<int> offsets = RowOffsets2D;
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
                int offsetX = offsets[point * Components2D];
                if (offsetX != sharedX)
                {
                    sharedX = offsetX;
                    FirstRound(unchecked((uint)((int)cellX + sharedX)), out a0, out b0);
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((ulong)((long)cellY + offsets[(point * Components2D) + 1]));
            }

            var a = Vector256.Create<ulong>(states[..width]);
            var b = Vector256.Create<ulong>(states[width..]);
            Mix(ref a, ref b, Vector256.Create<ulong>(words));
            Vector256<ulong> number = (Mixed(a, b, seed) >>> 29) & Vector256.Create(7UL);
            for (int lane = 0; lane < width && group + lane < RowPoints2D; lane++)
            {
                numbers[group + lane] = (byte)number[lane];
            }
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
    [StructLayout(LayoutKind.Auto)]
    private struct Prepared2D
    {
        public double ConstantX;
        public double SquaredY;
        public double GradientX;
        public double PartY;
        public int From;
        public int To;
    }
}
