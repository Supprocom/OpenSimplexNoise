using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    [SkipLocalsInit]
    private static void Run2D(ref GridLine line, int runStart, int runEnd, ref GridCell cell, Span<double> distances, Span<double> sums)
    {
        double squish = (cell.X + cell.Y + 0.0) * SQUISH_2D;
        double dy0 = line.Y - (cell.Y + squish);
        double firstDistance = Begin(ref line, runStart, runEnd, cell.X + squish, distances, sums);
        ReadOnlySpan<double> constants = RowConstants2D;

        // The points that reach samples of the run, in the order of the sum, and those whose numbers are not known yet.
        Span<Reached> reached = stackalloc Reached[constants.Length / Components2D];
        Span<int> unknown = stackalloc int[constants.Length / Components2D];
        Span<byte> numbers = cell.Numbers;
        ReadOnlySpan<byte> places = RowPlaces2D;
        int count = 0;
        int missing = 0;
        for (int point = 0; point < places.Length; point++)
        {
            double dy = dy0 + constants[(point * Components2D) + 1];
            double dySquared = dy * dy;

            // attn is (2 - dx * dx) - dy * dy, so it is above 0 nowhere if 2 - dy * dy isn't.
            if (SupportRadiusSquared > dySquared &&
                Window(constants[point * Components2D], SupportRadiusSquared - dySquared, firstDistance, line.StepX, runEnd - runStart, out int from, out int to))
            {
                reached[count] = new Reached { Point = point, From = runStart + from, To = runStart + to, SquaredY = dySquared, PartY = dy };
                count++;
                if (numbers[places[point]] == Unknown)
                {
                    unknown[missing] = point;
                    missing++;
                }
            }
        }

        if (missing != 0)
        {
            Learn2D(line.Seed, ref cell, unknown[..missing], numbers);
        }

        ReadOnlySpan<double> gradients = Gradients2D;
        foreach (ref readonly Reached point in reached[..count])
        {
            int gradient = (numbers[places[point.Point]] - 1) * Components2D;
            Pass2D(
                distances,
                sums,
                point.From,
                point.To,
                constants[point.Point * Components2D],
                point.SquaredY,
                gradients[gradient],
                gradients[gradient + 1] * point.PartY);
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

    private static void Learn2D(long seed, ref GridCell cell, ReadOnlySpan<int> points, Span<byte> numbers)
    {
        // Hashes the lattice points, four at a time, and puts their numbers into the cell's.
        ReadOnlySpan<int> offsets = RowOffsets2D;
        ReadOnlySpan<byte> places = RowPlaces2D;
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * Components2D];
        Span<ulong> words = stackalloc ulong[width];
        uint count = (uint)Gradients2D.Length / Components2D;

        // The points come in ascending order, so those that share x follow one another: their first round is done once.
        // No point's offset is int.MaxValue, so the first point does the first round.
        int sharedX = int.MaxValue;
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < points.Length; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                // A short last group repeats its first point, which then gets the same number twice.
                int point = points[group + lane < points.Length ? group + lane : group];
                int offsetX = offsets[point * Components2D];
                if (offsetX != sharedX)
                {
                    sharedX = offsetX;
                    FirstRound(unchecked((uint)((int)cell.X + sharedX)), out a0, out b0);
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((ulong)((long)cell.Y + offsets[(point * Components2D) + 1]));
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
    private static Vector256<ulong> Number(Vector256<ulong> a, Vector256<ulong> b, long seed, uint count)
    {
        // Index, on every processor.
        return Multiply((Mixed(a, b, seed).AsUInt32() >>> 8).AsUInt64(), Vector256.Create((ulong)count)) >>> 24;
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

    /// <summary>A lattice point that reaches samples of a run, with what the run's samples share for it.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Reached
    {
        public int Point;
        public int From;
        public int To;

        /// <summary>The squares of the distances along the axes after x, which don't change in a run.</summary>
        public double SquaredY;

        /// <summary>The distances along those axes.</summary>
        public double PartY;
        public double SquaredZ;
        public double PartZ;
        public double SquaredW;
        public double PartW;
    }
}
