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
        Span<double> xsBuffer,
        Span<Prepared2D> prepared,
        Span<Prepared2D> active)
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
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);

        for (int at = 0; at < destination.Length; at += width)
        {
            Vector256<double> xs = origin + ((start + Vector256.Create((double)at)) * step);
            xs.StoreUnsafe(ref xsRef, (nuint)at);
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
                    Run2D(ref line, invStep, runStart, at + lane, cellX, cellY, cells, xsBuffer, prepared, active, destination);
                }

                runStart = at + lane;
                (cellX, cellY) = (cellsX[lane], cellsY[lane]);
                (runX, runY) = (Vector256.Create(cellX), Vector256.Create(cellY));
                uint rest = used & ~((2u << lane) - 1);
                others = rest & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY)).ExtractMostSignificantBits();
            }
        }

        Run2D(ref line, invStep, runStart, destination.Length, cellX, cellY, cells, xsBuffer, prepared, active, destination);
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
        ReadOnlySpan<double> constants = RowConstants2D;
        ReadOnlySpan<double> gradients = Gradients2D;
        ReadOnlySpan<byte> numbers = cell.Numbers;
        Span<int> froms = stackalloc int[RowPoints2D];
        Span<int> tos = stackalloc int[RowPoints2D];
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
                prepared[count] = new Prepared2D(cx, dySquared, gradients[gradient], gradients[gradient + 1] * dy);
                froms[count] = runStart + from;
                tos[count] = runStart + to;
                count++;
            }
        }

        Segments2D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], froms[..count], tos[..count], active, destination);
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
        int segStart = runStart;
        while (segStart < runEnd)
        {
            int segEnd = runEnd;
            int activeCount = 0;
            for (int i = 0; i < prepared.Length; i++)
            {
                if (froms[i] <= segStart && segStart < tos[i])
                {
                    active[activeCount] = prepared[i];
                    activeCount++;
                    if (tos[i] < segEnd)
                    {
                        segEnd = tos[i];
                    }
                }
                else if (froms[i] > segStart && froms[i] < segEnd)
                {
                    segEnd = froms[i];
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
        Span<double> xsBuffer,
        Span<Prepared2D> prepared,
        Span<Prepared2D> active)
    {
        int width = Vector128<double>.Count;
        uint all = (1u << width) - 1;
        Vector128<double> start = Vector128.Create((double)line.First) + Vector128<double>.Indices;
        var step = Vector128.Create(line.StepX);
        var origin = Vector128.Create(line.X);
        var y = Vector128.Create(line.Y);
        var runX = Vector128.Create(double.NaN);
        Vector128<double> runY = runX;
        double cellX = double.NaN;
        double cellY = double.NaN;
        int runStart = 0;
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);

        for (int at = 0; at < destination.Length; at += width)
        {
            Vector128<double> xs = origin + ((start + Vector128.Create((double)at)) * step);
            xs.StoreUnsafe(ref xsRef, (nuint)at);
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
                (cellX, cellY) = (cellsX[lane], cellsY[lane]);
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
        var fromX = Vector256.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref Prepared2D activeRef = ref MemoryMarshal.GetReference(active);
        int at = segStart;

        if (at <= segEnd - pairWidth)
        {
            at = Fused2DPairs(ref line, ref xsRef, ref destRef, destination, fromX, two, at, segEnd, ref activeRef, active.Length);
        }

        if (at <= segEnd - width)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> s = SumSingle2D(dA, two, ref activeRef, active.Length);
            StoreVector(ref line, at, s, ref destRef, destination);
            at += width;
        }

        if (at < segEnd)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> s = SumSingle2D(dA, two, ref activeRef, active.Length);
            StoreFallback(ref line, at, segEnd - at, s, destination);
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
            SumPair2D(dA, dB, two, ref p, count, out Vector256<double> s, out Vector256<double> t);
            StorePair(ref line, at, s, t, ref destRef, destination);
        }

        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SumPair2D(Vector256<double> dA, Vector256<double> dB, Vector256<double> two, ref Prepared2D p, int count, out Vector256<double> s, out Vector256<double> t)
    {
        s = Vector256<double>.Zero;
        t = s;
        int batch = Vector256<double>.Count;
        int i = 0;
        for (; i <= count - batch; i += batch)
        {
            PairTerm2D(dA, dB, in Unsafe.Add(ref p, i), two, ref s, ref t);
            PairTerm2D(dA, dB, in Unsafe.Add(ref p, i + 1), two, ref s, ref t);
            PairTerm2D(dA, dB, in Unsafe.Add(ref p, i + 2), two, ref s, ref t);
            PairTerm2D(dA, dB, in Unsafe.Add(ref p, i + 3), two, ref s, ref t);
        }

        for (; i < count; i++)
        {
            PairTerm2D(dA, dB, in Unsafe.Add(ref p, i), two, ref s, ref t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> SumSingle2D(Vector256<double> dA, Vector256<double> two, ref Prepared2D p, int count)
    {
        Vector256<double> s = Vector256<double>.Zero;
        for (int i = 0; i < count; i++)
        {
            ref readonly Prepared2D item = ref Unsafe.Add(ref p, i);
            Vector256<double> dx = dA + Vector256.Create(item.ConstantX);
            var attn = Vector256.MaxNative(two - (dx * dx) - Vector256.Create(item.SquaredY), Vector256<double>.Zero);
            attn *= attn;
            s += attn * attn * ((Vector256.Create(item.GradientX) * dx) + Vector256.Create(item.PartY));
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairTerm2D(
        Vector256<double> dA,
        Vector256<double> dB,
        in Prepared2D p,
        Vector256<double> two,
        ref Vector256<double> s,
        ref Vector256<double> t)
    {
        var cx = Vector256.Create(p.ConstantX);
        Vector256<double> dxA = dA + cx;
        Vector256<double> dxB = dB + cx;
        var dy2 = Vector256.Create(p.SquaredY);
        var a = Vector256.MaxNative(two - (dxA * dxA) - dy2, Vector256<double>.Zero);
        var b = Vector256.MaxNative(two - (dxB * dxB) - dy2, Vector256<double>.Zero);
        a *= a;
        b *= b;
        var gx = Vector256.Create(p.GradientX);
        var gy = Vector256.Create(p.PartY);
        s += a * a * ((gx * dxA) + gy);
        t += b * b * ((gx * dxB) + gy);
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
