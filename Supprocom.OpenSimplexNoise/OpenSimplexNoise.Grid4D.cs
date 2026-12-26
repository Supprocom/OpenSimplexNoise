using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    [SkipLocalsInit]
    private static void Run4D(ref GridLine line, int runStart, int runEnd, ref GridCell cell, Span<double> distances, Span<double> sums)
    {
        double squish = (cell.X + cell.Y + cell.Z + cell.W + 0.0) * SQUISH_4D;
        double dy0 = line.Y - (cell.Y + squish);
        double dz0 = line.Z - (cell.Z + squish);
        double dw0 = line.W - (cell.W + squish);
        double firstDistance = Begin(ref line, runStart, runEnd, cell.X + squish, distances, sums);
        ReadOnlySpan<double> constants = RowConstants4D;

        // The points that reach samples of the run, in the order of the sum, and those whose numbers are not known yet.
        Span<Reached> reached = stackalloc Reached[constants.Length / Components4D];
        Span<int> unknown = stackalloc int[constants.Length / Components4D];
        Span<byte> numbers = cell.Numbers;
        ReadOnlySpan<byte> places = RowPlaces4D;
        int count = 0;
        int missing = 0;
        for (int point = 0; point < places.Length; point++)
        {
            ReadOnlySpan<double> constant = constants.Slice(point * Components4D, Components4D);
            double dy = dy0 + constant[1];
            double dz = dz0 + constant[2];
            double dw = dw0 + constant[3];
            double dySquared = dy * dy;
            double dzSquared = dz * dz;
            double dwSquared = dw * dw;

            // attn takes these squares from the reach one after the other, after x's, so it is above 0 nowhere if this isn't.
            double left = SupportRadiusSquared - dySquared - dzSquared - dwSquared;
            if (left > 0 && Window(constant[0], left, firstDistance, line.StepX, runEnd - runStart, out int from, out int to))
            {
                reached[count] = new Reached
                {
                    Point = point,
                    From = runStart + from,
                    To = runStart + to,
                    SquaredY = dySquared,
                    SquaredZ = dzSquared,
                    SquaredW = dwSquared,
                    PartY = dy,
                    PartZ = dz,
                    PartW = dw,
                };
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
            Learn4D(line.Seed, ref cell, unknown[..missing], numbers);
        }

        Passes4D(reached[..count], numbers, distances, sums);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Passes4D(ReadOnlySpan<Reached> reached, ReadOnlySpan<byte> numbers, ReadOnlySpan<double> distances, Span<double> sums)
    {
        ReadOnlySpan<double> constants = RowConstants4D;
        ReadOnlySpan<byte> places = RowPlaces4D;
        ReadOnlySpan<double> gradients = Gradients4D;
        foreach (ref readonly Reached point in reached)
        {
            ReadOnlySpan<double> gradient = gradients.Slice((numbers[places[point.Point]] - 1) * Components4D, Components4D);
            var shared = new Shared
            {
                ConstantX = Vector256.Create(constants[point.Point * Components4D]),
                GradientX = Vector256.Create(gradient[0]),
                SquaredY = Vector256.Create(point.SquaredY),
                SquaredZ = Vector256.Create(point.SquaredZ),
                SquaredW = Vector256.Create(point.SquaredW),
                PartY = Vector256.Create(gradient[1] * point.PartY),
                PartZ = Vector256.Create(gradient[2] * point.PartZ),
                PartW = Vector256.Create(gradient[3] * point.PartW),
            };
            Pass4D(distances, sums, point.From, point.To, ref shared);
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
}
