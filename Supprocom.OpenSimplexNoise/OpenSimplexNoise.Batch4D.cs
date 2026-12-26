using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    // Four points at a time in 4D. Four points of one cell, which neighbouring points often are, take the points of their
    // boxes together, one after the other, with the cell's numbers. Points of different cells take each its own points in
    // reach, one in each lane.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew4D(ref Points points, out Skewed skewed, out uint taken)
    {
        Vector256<double> stretch = (points.X + points.Y + points.Z + points.W) * Vector256.Create(STRETCH_4D);
        Vector256<double> xs = points.X + stretch;
        Vector256<double> ys = points.Y + stretch;
        Vector256<double> zs = points.Z + stretch;
        Vector256<double> ws = points.W + stretch;
        skewed = default;
        skewed.CellX = Vector256.Floor(xs);
        skewed.CellY = Vector256.Floor(ys);
        skewed.CellZ = Vector256.Floor(zs);
        skewed.CellW = Vector256.Floor(ws);

        // Adding 0.0 makes a sum of -0.0 the 0.0 that the single call's conversion of an int gives.
        Vector256<double> sum = skewed.CellX + skewed.CellY + skewed.CellZ + skewed.CellW + Vector256<double>.Zero;
        Vector256<double> squish = sum * Vector256.Create(SQUISH_4D);
        skewed.DistanceX = points.X - (skewed.CellX + squish);
        skewed.DistanceY = points.Y - (skewed.CellY + squish);
        skewed.DistanceZ = points.Z - (skewed.CellZ + squish);
        skewed.DistanceW = points.W - (skewed.CellW + squish);
        skewed.FractionX = xs - skewed.CellX;
        skewed.FractionY = ys - skewed.CellY;
        skewed.FractionZ = zs - skewed.CellZ;
        skewed.FractionW = ws - skewed.CellW;
        var limit = Vector256.Create(LaneLimit);
        taken = (Vector256.LessThan(Vector256.Abs(sum), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellX), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellY), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellZ), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellW), limit)).ExtractMostSignificantBits();
    }

    private static bool Group4D(long seed, ref Points points, ref GridCell last, out Vector256<double> values)
    {
        // Four points. False if one of them needs the single call: its cell is out of the lanes' range, or its sum is
        // zero, which the single call checks.
        values = default;
        Skew4D(ref points, out Skewed skewed, out uint taken);
        uint all = (1u << Vector256<double>.Count) - 1;

        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate these points with the single call, which gives or refuses each.
        if (taken != all)
        {
            return false;
        }

        // The box of each lane, as Part gives it for a fraction from 0 to 1.
        var parts = Vector256.Create((double)Boxes4D);
        var mostPart = Vector256.Create(Boxes4D - 1.0);
        var boxX = Vector256.MinNative(Vector256.Floor(skewed.FractionX * parts), mostPart);
        var boxY = Vector256.MinNative(Vector256.Floor(skewed.FractionY * parts), mostPart);
        var boxZ = Vector256.MinNative(Vector256.Floor(skewed.FractionZ * parts), mostPart);
        var boxW = Vector256.MinNative(Vector256.Floor(skewed.FractionW * parts), mostPart);
        Vector256<double> box = boxX + (parts * (boxY + (parts * (boxZ + (parts * boxW)))));
        Vector256<ulong> boxes = Bits(box) & Vector256.Create((ulong)uint.MaxValue);
        Vector256<double> oneCell = Vector256.Equals(skewed.CellX, Vector256.Create(skewed.CellX.ToScalar())) & Vector256.Equals(skewed.CellY, Vector256.Create(skewed.CellY.ToScalar())) & Vector256.Equals(skewed.CellZ, Vector256.Create(skewed.CellZ.ToScalar())) & Vector256.Equals(skewed.CellW, Vector256.Create(skewed.CellW.ToScalar()));
        Vector256<double> value = oneCell.ExtractMostSignificantBits() == all
            ? Together4D(seed, ref skewed, boxes, ref last)
            : Apart4D(seed, ref skewed, boxes);
        values = Scaled(Components4D, value);
        return Vector256.Equals(value, Vector256<double>.Zero) == Vector256<double>.Zero;
    }

    [SkipLocalsInit]
    private static Vector256<double> Together4D(long seed, ref Skewed skewed, Vector256<ulong> boxes, ref GridCell last)
    {
        // The points of the four lanes' boxes, each once, in ascending order, which is the order of every list.
        double cellX = skewed.CellX.ToScalar();
        double cellY = skewed.CellY.ToScalar();
        double cellZ = skewed.CellZ.ToScalar();
        double cellW = skewed.CellW.ToScalar();
        // UGG override: UGG3103
        // Why: The last group's cell is kept with its numbers, and another cell starts with none: nothing is lost.
        if (last.X != cellX || last.Y != cellY || last.Z != cellZ || last.W != cellW)
        {
            last = default;
            last.X = cellX;
            last.Y = cellY;
            last.Z = cellZ;
            last.W = cellW;
        }

        Span<int> listed = stackalloc int[RowPlaces4D.Length];
        Span<int> unknown = stackalloc int[RowPlaces4D.Length];
        Span<byte> numbers = last.Numbers;
        ReadOnlySpan<byte> places = RowPlaces4D;
        int count = Listed4D(boxes, numbers, listed, unknown, out int missing);

        if (!unknown[..missing].IsEmpty)
        {
            Learn4D(seed, ref last, unknown[..missing], numbers);
        }

        ReadOnlySpan<double> constants = RowConstants4D;
        ReadOnlySpan<double> gradients = Gradients4D;
        Vector256<double> value = Vector256<double>.Zero;
        foreach (int point in listed[..count])
        {
            ReadOnlySpan<double> constant = constants.Slice(point * Components4D, Components4D);
            ReadOnlySpan<double> gradient = gradients.Slice((numbers[places[point]] - 1) * Components4D, Components4D);
            Vector256<double> dx = skewed.DistanceX + Vector256.Create(constant[0]);
            Vector256<double> dy = skewed.DistanceY + Vector256.Create(constant[1]);
            Vector256<double> dz = skewed.DistanceZ + Vector256.Create(constant[2]);
            Vector256<double> dw = skewed.DistanceW + Vector256.Create(constant[3]);
            var attn = Vector256.MaxNative(Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw), Vector256<double>.Zero);
            attn *= attn;
            value += attn * attn * ((Vector256.Create(gradient[0]) * dx) + (Vector256.Create(gradient[1]) * dy) + (Vector256.Create(gradient[2]) * dz) + (Vector256.Create(gradient[3]) * dw));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Listed4D(Vector256<ulong> boxes, ReadOnlySpan<byte> numbers, Span<int> listed, Span<int> unknown, out int missing)
    {
        // Writes the points of the four boxes, and those of them whose numbers are not known.
        ReadOnlySpan<ulong> boxPoints = BoxPoints4D;
        ReadOnlySpan<byte> places = RowPlaces4D;
        int count = 0;
        missing = 0;
        for (int word = 0; word < BoxWords4D; word++)
        {
            ulong bits = 0;
            for (int lane = 0; lane < Vector256<ulong>.Count; lane++)
            {
                bits |= boxPoints[((int)boxes[lane] * BoxWords4D) + word];
            }

            for (; bits != 0; bits &= bits - 1)
            {
                int point = (word * 64) + BitOperations.TrailingZeroCount(bits);
                listed[count] = point;
                count++;
                if (numbers[places[point]] == Unknown)
                {
                    unknown[missing] = point;
                    missing++;
                }
            }
        }

        return count;
    }

    [SkipLocalsInit]
    private static Vector256<double> Apart4D(long seed, ref Skewed skewed, Vector256<ulong> boxes)
    {
        // Each lane's points in reach, found as the single call finds them.
        int width = Vector256<double>.Count;
        int most = MostBlocks4D * width;
        Span<int> reach = stackalloc int[most * width];
        reach.Clear();
        Span<int> starts = stackalloc int[width];
        Span<int> found = stackalloc int[width];
        ReadOnlySpan<double> constants = Constants4D;
        int steps = 0;
        for (int lane = 0; lane < width; lane++)
        {
            int box = (int)boxes[lane];
            starts[lane] = BoxStart4D[box] * width * Components4D;
            found[lane] = Reach(constants.Slice(starts[lane], BoxBlocks4D[box] * width * Components4D), reach.Slice(lane * most, most), skewed.DistanceX[lane], skewed.DistanceY[lane], skewed.DistanceZ[lane], skewed.DistanceW[lane]);

            steps = Math.Max(steps, found[lane]);
        }

        var counts = Vector256.Create((double)found[0], found[1], found[2], found[3]);
        Vector256<double> value = Vector256<double>.Zero;

        // Two entries of every lane at a time, so that their hashes run at once.
        for (int step = 0; step < steps; step += EntriesTogether)
        {
            Entry4D(ref skewed, starts, reach, step, out Term4D first);
            Entry4D(ref skewed, starts, reach, step + 1, out Term4D second);
            var a0 = Vector256.Create((ulong)HashStartA);
            var b0 = Vector256.Create((ulong)HashStartB);
            Vector256<ulong> a1 = a0;
            Vector256<ulong> b1 = b0;
            Mix(ref a0, ref b0, first.WordX);
            Mix(ref a1, ref b1, second.WordX);
            Mix(ref a0, ref b0, first.WordY);
            Mix(ref a1, ref b1, second.WordY);
            Mix(ref a0, ref b0, first.WordZ);
            Mix(ref a1, ref b1, second.WordZ);
            Mix(ref a0, ref b0, first.WordW);
            Mix(ref a1, ref b1, second.WordW);
            Vector256<ulong> state0 = Mixed(a0, b0, seed);
            Vector256<ulong> state1 = Mixed(a1, b1, seed);

            // A lane past the end of its list gets +0.0, which changes no bit.
            value += Vector256.LessThan(Vector256.Create((double)step), counts) & Value4D(state0, ref first);
            value += Vector256.LessThan(Vector256.Create(step + 1.0), counts) & Value4D(state1, ref second);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Entry4D(ref Skewed skewed, ReadOnlySpan<int> starts, ReadOnlySpan<int> reach, int step, out Term4D term)
    {
        // The distances and the lattice coordinates of one point in reach of each lane. A lane whose list has ended gets
        // some entry of the list, and its term is left out.
        int width = Vector256<double>.Count;
        int most = MostBlocks4D * width;
        int at = step < most ? step : 0;
        int entry0 = starts[0] + reach[at];
        int entry1 = starts[1] + reach[most + at];
        int entry2 = starts[2] + reach[(most * 2) + at];
        int entry3 = starts[3] + reach[(most * 3) + at];
        ReadOnlySpan<double> constants = Constants4D;
        ReadOnlySpan<sbyte> offsets = Offsets4D;
        term.DistanceX = skewed.DistanceX + Vector256.Create(constants[entry0 + (width * 0)], constants[entry1 + (width * 0)], constants[entry2 + (width * 0)], constants[entry3 + (width * 0)]);
        term.DistanceY = skewed.DistanceY + Vector256.Create(constants[entry0 + (width * 1)], constants[entry1 + (width * 1)], constants[entry2 + (width * 1)], constants[entry3 + (width * 1)]);
        term.DistanceZ = skewed.DistanceZ + Vector256.Create(constants[entry0 + (width * 2)], constants[entry1 + (width * 2)], constants[entry2 + (width * 2)], constants[entry3 + (width * 2)]);
        term.DistanceW = skewed.DistanceW + Vector256.Create(constants[entry0 + (width * 3)], constants[entry1 + (width * 3)], constants[entry2 + (width * 3)], constants[entry3 + (width * 3)]);
        term.WordX = Bits(skewed.CellX) + Vector256.Create(offsets[entry0 + (width * 0)], offsets[entry1 + (width * 0)], offsets[entry2 + (width * 0)], offsets[entry3 + (width * 0)]).AsUInt64();
        term.WordY = Bits(skewed.CellY) + Vector256.Create(offsets[entry0 + (width * 1)], offsets[entry1 + (width * 1)], offsets[entry2 + (width * 1)], offsets[entry3 + (width * 1)]).AsUInt64();
        term.WordZ = Bits(skewed.CellZ) + Vector256.Create(offsets[entry0 + (width * 2)], offsets[entry1 + (width * 2)], offsets[entry2 + (width * 2)], offsets[entry3 + (width * 2)]).AsUInt64();
        term.WordW = Bits(skewed.CellW) + Vector256.Create(offsets[entry0 + (width * 3)], offsets[entry1 + (width * 3)], offsets[entry2 + (width * 3)], offsets[entry3 + (width * 3)]).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Value4D(Vector256<ulong> state, ref Term4D term)
    {
        // The term of a point that is in reach, as Reach found it.
        Gradient4D(state, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz, out Vector256<double> gw);
        Vector256<double> dx = term.DistanceX;
        Vector256<double> dy = term.DistanceY;
        Vector256<double> dz = term.DistanceZ;
        Vector256<double> dw = term.DistanceW;
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
        attn *= attn;
        return attn * attn * ((gx * dx) + (gy * dy) + (gz * dz) + (gw * dw));
    }

    /// <summary>One point of each lane: its distances and its lattice coordinates.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Term4D
    {
        public Vector256<double> DistanceX;
        public Vector256<double> DistanceY;
        public Vector256<double> DistanceZ;
        public Vector256<double> DistanceW;
        public Vector256<ulong> WordX;
        public Vector256<ulong> WordY;
        public Vector256<ulong> WordZ;
        public Vector256<ulong> WordW;
    }
}
