using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.OpenSimplexNoise;

public sealed partial class OpenSimplexNoise
{
    // The one way through every grid. It goes along the last axis, "the sweep", with four neighbouring x side by side
    // in a vector. A column is those points along a piece of the sweep. In a lattice point's term everything but the
    // sweep is the same for a whole column, so it is worked out once for each cell the column goes through. Every value
    // has the bits of the single call: the same operations in the same order.

    /// <summary>The most points of a column, and the size of its buffers.</summary>
    // UGG override: UGG7001
    // Why: This is the size of buffers on the stack, so another number changes speed and no value.
    private const int SweepPoints = 128;

    /// <summary>The room after a column's points: a segment is worked on four points at a time, and may read one past its end.</summary>
    private const int SweepPadding = 4;

    /// <summary>The longest piece of the sweep. It keeps the cells of a column apart in their keys.</summary>
    // UGG override: UGG7001
    // Why: This cuts the grid into columns, so another number up to it changes speed and no value.
    private const double SweepLength = 16.0;

    /// <summary>The largest step along x at which four points share a column.</summary>
    // UGG override: UGG7001
    // Why: Further apart, the four lanes' cells no longer have keys of their own; such points go one lane at a time.
    private const double SweepWidestStep = 4.0;

    /// <summary>Below this sum of the coordinates' sizes no cell index leaves 32 bits.</summary>
    // UGG override: UGG7001
    // Why: A grid beyond it goes to the single call, which wraps or refuses its points, so the values do not change.
    private const double SweepRange = 1e9;

    /// <summary>The support's square radius, widened by more than the rounding of the tests for reach.</summary>
    private const double SweepReach = SupportRadiusSquared + (1.0 / 131072);

    /// <summary>The bits that number the cells whose gradients a call keeps.</summary>
    // UGG override: UGG7001
    // Why: This sizes a cache on the stack: a cell that is pushed out is hashed again, changing speed and no value.
    private const int SweepCacheBits = 6;

    private const int SweepCacheSlots = 1 << SweepCacheBits;

    /// <summary>The bytes of a cached cell's four indices, before its gradient numbers.</summary>
    private const int SweepCacheKey = 4 * sizeof(int);

    /// <summary>Fills a grid. Value number i + countX * (j + countY * (k + countZ * l)) is the noise at origin + index * step.</summary>
    private static unsafe void Sweep<T>(long seed, ReadOnlySpan<double> origin, ReadOnlySpan<double> step, ReadOnlySpan<int> count, Span<double> destination)
        where T : struct, IDimension
    {
        double reach = 0.0;
        for (int axis = 0; axis < T.Axes; axis++)
        {
            double end = origin[axis] + ((count[axis] - 1) * step[axis]);

            // NaN and infinity make the sum fail the comparison below.
            reach += Math.Max(Math.Abs(origin[axis]), Math.Abs(end));
        }

        if (!(reach < SweepRange))
        {
            SweepSingly<T>(seed, origin, step, count, destination);
            return;
        }

        fixed (double* originAt = origin, stepAt = step, destinationAt = destination)
        {
            fixed (int* countAt = count)
            {
                var grid = new SweptGrid { Origin = originAt, Step = stepAt, Count = countAt, Destination = destinationAt };
                SweepPieces<T>(seed, in grid);
            }
        }
    }

    private static unsafe void SweepSingly<T>(long seed, ReadOnlySpan<double> origin, ReadOnlySpan<double> step, ReadOnlySpan<int> count, Span<double> destination)
        where T : struct, IDimension
    {
        double* point = stackalloc double[4];
        for (int index = 0; index < destination.Length; index++)
        {
            int rest = index;
            for (int axis = 0; axis < T.Axes; axis++)
            {
                point[axis] = origin[axis] + ((rest % count[axis]) * step[axis]);
                rest /= count[axis];
            }

            destination[index] = SweepSingle<T>(seed, point);
        }
    }

    private static unsafe double SweepSingle<T>(long seed, double* point)
        where T : struct, IDimension
    {
        if (T.Axes == 2)
        {
            return Noise(seed, point[0], point[1]);
        }

        return T.Axes == 3
            ? Noise(seed, point[0], point[1], point[2])
            : Noise(seed, point[0], point[1], point[2], point[3]);
    }

    [SkipLocalsInit]
    private static unsafe void SweepPieces<T>(long seed, in SweptGrid grid)
        where T : struct, IDimension
    {
        double* sweep = stackalloc double[SweepPoints + SweepPadding];
        double* along = stackalloc double[SweepPoints + SweepPadding];
        Vector256<double>* keys = stackalloc Vector256<double>[SweepPoints];
        Vector256<double>* values = stackalloc Vector256<double>[SweepPoints];
        Vector256<double>* sums = stackalloc Vector256<double>[SweepPoints + SweepPadding];
        byte* done = stackalloc byte[SweepPoints];
        byte* cache = stackalloc byte[SweepCacheSlots * (SweepCacheKey + T.Points)];
        for (int slot = 0; slot < SweepCacheSlots; slot++)
        {
            // No cell of a grid in range has this index, so the record is empty.
            *(int*)(cache + (slot * (SweepCacheKey + T.Points))) = int.MinValue;
        }

        int last = T.Axes - 1;
        double step = grid.Step[last];

        // A step of 0 divides to infinity, which gives the most points.
        int piece = (int)Math.Min(SweepPoints, Math.Max(1.0, SweepLength / Math.Abs(step)));
        var column = new SweptColumn
        {
            Seed = seed,
            Sweep = sweep,
            Along = along,
            Keys = keys,
            Values = values,
            Sums = sums,
            Done = done,
            Cache = cache,
            InverseStep = 1.0 / step,
        };
        for (int first = 0; first < grid.Count[last]; first += column.Points)
        {
            column.Points = Math.Min(piece, grid.Count[last] - first);
            for (int k = 0; k < column.Points + SweepPadding; k++)
            {
                sweep[k] = grid.Origin[last] + (((double)first + k) * step);
            }

            SweepRows<T>(ref column, in grid, first);
        }
    }

    private static unsafe void SweepRows<T>(ref SweptColumn column, in SweptGrid grid, int first)
        where T : struct, IDimension
    {
        int countX = grid.Count[0];
        int countY = T.Axes > 2 ? grid.Count[1] : 1;
        int middles = T.Axes > 3 ? countY * grid.Count[2] : countY;
        int width = Math.Abs(grid.Step[0]) > SweepWidestStep ? 1 : Vector256<double>.Count;
        Vector256<double> lanes = width == 1 ? Vector256<double>.Zero : Vector256.Create(0.0, 1.0, 2.0, 3.0);
        column.Stride = countX * middles;
        for (int middle = 0; middle < middles; middle++)
        {
            if (T.Axes > 2)
            {
                column.Y = grid.Origin[1] + ((middle % countY) * grid.Step[1]);
            }

            if (T.Axes > 3)
            {
                column.Z = grid.Origin[2] + ((middle / countY) * grid.Step[2]);
            }

            for (int i = 0; i < countX; i += width)
            {
                column.X = Vector256.Create(grid.Origin[0]) + ((Vector256.Create((double)i) + lanes) * Vector256.Create(grid.Step[0]));
                column.Used = (1 << Math.Min(width, countX - i)) - 1;

                SweepKeys<T>(ref column);
                SweepSegments<T>(ref column);
                SweepWrite<T>(in column, grid.Destination + i + (countX * middle) + (column.Stride * first));
            }
        }
    }

    private static unsafe void SweepKeys<T>(ref SweptColumn column)
        where T : struct, IDimension
    {
        // A key says which cell a point is in: its floors, from those of the column's first point, as one number.
        Vector256<double> x = column.X;
        var y = Vector256.Create(column.Y);
        var z = Vector256.Create(column.Z);
        Vector256<double> head = x;
        if (T.Axes > 2)
        {
            head += y;
        }

        if (T.Axes > 3)
        {
            head += z;
        }

        Vector256<double> fromX = default, fromY = default, fromZ = default, fromSweep = default;
        for (int k = 0; k < column.Points; k++)
        {
            var sweep = Vector256.Create(column.Sweep[k]);
            Vector256<double> stretch = (head + sweep) * Vector256.Create(T.Stretch);
            var floorX = Vector256.Floor(x + stretch);
            var floorY = Vector256.Floor(y + stretch);
            var floorZ = Vector256.Floor(z + stretch);
            var floorSweep = Vector256.Floor(sweep + stretch);
            if (k == 0)
            {
                fromX = Vector256.Create(floorX.ToScalar());
                fromY = Vector256.Create(floorY.ToScalar());
                fromZ = Vector256.Create(floorZ.ToScalar());
                fromSweep = Vector256.Create(floorSweep.ToScalar());
            }

            Vector256<double> key = (floorX - fromX) + ((floorSweep - fromSweep) * Vector256.Create(64.0));
            if (T.Axes > 2)
            {
                key += (floorY - fromY) * Vector256.Create(4096.0);
            }

            if (T.Axes > 3)
            {
                key += (floorZ - fromZ) * Vector256.Create(262144.0);
            }

            column.Keys[k] = key;
        }
    }

    private static unsafe void SweepSegments<T>(ref SweptColumn column)
        where T : struct, IDimension
    {
        // A segment is a run of points along the sweep in which at least one lane is in one cell.
        int points = column.Points;
        int used = column.Used;
        byte* done = column.Done;
        new Span<byte>(done, points).Clear();
        int first = 0;
        while (true)
        {
            while (first < points && (done[first] & used) == used)
            {
                first++;
            }

            if (first == points)
            {
                return;
            }

            int lane = BitOperations.TrailingZeroCount(used & ~done[first]);
            var cell = Vector256.Create(column.Keys[first].GetElement(lane));
            int end = first;
            while (end < points)
            {
                int inCell = (int)Vector256.Equals(column.Keys[end], cell).ExtractMostSignificantBits() & used;
                if (inCell == 0)
                {
                    break;
                }

                done[end] |= (byte)inCell;
                end++;
            }

            SweepSegment<T>(ref column, lane, first, end);
            for (int k = first; k < end; k++)
            {
                column.Values[k] = Vector256.ConditionalSelect(Vector256.Equals(column.Keys[k], cell), column.Sums[k], column.Values[k]);
            }
        }
    }

    [SkipLocalsInit]
    private static unsafe void SweepSegment<T>(ref SweptColumn column, int lane, int first, int end)
        where T : struct, IDimension
    {
        // The cell of one of the segment's points, by the single call's operations.
        double* point = stackalloc double[4];
        point[0] = column.X.GetElement(lane);
        point[1] = column.Y;
        point[2] = column.Z;
        point[T.Axes - 1] = column.Sweep[first];
        double sum = point[0];
        for (int axis = 1; axis < T.Axes; axis++)
        {
            sum += point[axis];
        }

        double stretch = sum * T.Stretch;
        int* cell = stackalloc int[4];
        new Span<int>(cell, 4).Clear();
        int total = 0;
        for (int axis = 0; axis < T.Axes; axis++)
        {
            cell[axis] = (int)Math.Floor(point[axis] + stretch);
            total += cell[axis];
        }

        double squish = total * T.Squish;
        var segment = new SweptSegment
        {
            Dx = column.X - Vector256.Create(cell[0] + squish),
            Dy = T.Axes > 2 ? column.Y - (cell[1] + squish) : 0.0,
            Dz = T.Axes > 3 ? column.Z - (cell[2] + squish) : 0.0,
            Last = BitOperations.Log2((uint)column.Used),
            Along = column.Along + first,
            Sums = column.Sums + first,
            Length = end - first,
            InverseStep = column.InverseStep,
            Gradients = SweepGradients<T>(column.Seed, cell, column.Cache),
        };
        var origin = Vector256.Create(cell[T.Axes - 1] + squish);
        for (int k = 0; k <= segment.Length; k += Vector256<double>.Count)
        {
            (Vector256.Load(column.Sweep + first + k) - origin).Store(segment.Along + k);
            segment.Sums[k] = default;
            segment.Sums[k + 1] = default;
            segment.Sums[k + 2] = default;
            segment.Sums[k + 3] = default;
        }

        SweepTerms<T>(in segment);
    }

    [SkipLocalsInit]
    private static unsafe byte* SweepGradients<T>(long seed, int* cell, byte* cache)
        where T : struct, IDimension
    {
        uint hash = ((uint)cell[0] * 0x9E3779B1u) ^ ((uint)cell[1] * 0x85EBCA77u)
            ^ ((uint)cell[2] * 0xC2B2AE3Du) ^ ((uint)cell[3] * 0x27D4EB2Fu);
        byte* record = cache + ((hash >> (32 - SweepCacheBits)) * (SweepCacheKey + T.Points));
        byte* gradients = record + SweepCacheKey;
        Vector128<int> key = Vector128.Load(cell);
        if (Vector128.Load((int*)record) == key)
        {
            return gradients;
        }

        key.Store((int*)record);
        ulong* words = stackalloc ulong[4 * 16];
        ulong* hashes = stackalloc ulong[16];
        ulong* offsets = (ulong*)Lattice<T>.PointOffsets;
        for (int first = 0; first < T.Points; first += 16)
        {
            for (int axis = 0; axis < T.Axes; axis++)
            {
                var index = Vector256.Create((ulong)cell[axis]);
                for (int at = 0; at < 16; at += Vector256<ulong>.Count)
                {
                    (index + Vector256.Load(offsets + (axis * T.Points) + first + at)).Store(words + (axis * 16) + at);
                }
            }

            HashSixteen<T>(seed, words, hashes);
            for (int at = 0; at < 16; at += Vector256<ulong>.Count)
            {
                Vector256<ulong> numbers = GradientNumbers<T>(Vector256.Load(hashes + at));
                for (int lane = 0; lane < Vector256<ulong>.Count; lane++)
                {
                    gradients[first + at + lane] = (byte)numbers.GetElement(lane);
                }
            }
        }

        return gradients;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void SweepTerms<T>(in SweptSegment segment)
        where T : struct, IDimension
    {
        // The lattice points that can reach a point of the segment, in the order of the sum. The test takes the box
        // around the segment's points, and the slack in the reach is more than its rounding.
        double* constants = Lattice<T>.PointConstants;
        double firstX = segment.Dx.ToScalar();
        double lastX = segment.Dx.GetElement(segment.Last);
        var midX = Vector256.Create((firstX + lastX) * 0.5);
        var halfX = Vector256.Create(Math.Abs(lastX - firstX) * 0.5);
        double firstSweep = segment.Along[0];
        double lastSweep = segment.Along[segment.Length - 1];
        var midSweep = Vector256.Create((firstSweep + lastSweep) * 0.5);
        var halfSweep = Vector256.Create(Math.Abs(lastSweep - firstSweep) * 0.5);
        Vector256<double> zero = Vector256<double>.Zero;
        for (int first = 0; first < T.Points; first += Vector256<double>.Count)
        {
            Vector256<double> beyond = Vector256.MaxNative(Vector256.Abs(midX + Vector256.Load(constants + first)) - halfX, zero);
            Vector256<double> room = Vector256.Create(SweepReach) - (beyond * beyond);
            if (T.Axes > 2)
            {
                Vector256<double> dy = Vector256.Create(segment.Dy) + Vector256.Load(constants + T.Points + first);
                room -= dy * dy;
            }

            if (T.Axes > 3)
            {
                Vector256<double> dz = Vector256.Create(segment.Dz) + Vector256.Load(constants + (2 * T.Points) + first);
                room -= dz * dz;
            }

            Vector256<double> sweep = midSweep + Vector256.Load(constants + ((T.Axes - 1) * T.Points) + first);
            Vector256<double> outside = Vector256.MaxNative(Vector256.Abs(sweep) - halfSweep, zero);
            uint hits = Vector256.GreaterThan(room - (outside * outside), zero).ExtractMostSignificantBits();
            while (hits != 0)
            {
                int lane = BitOperations.TrailingZeroCount(hits);
                SweepTerm<T>(in segment, first + lane, Math.Sqrt(room.GetElement(lane)));
                hits &= hits - 1;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void SweepTerm<T>(in SweptSegment segment, int point, double reach)
        where T : struct, IDimension
    {
        // One lattice point's term, added to the points of the segment that are within its reach along the sweep.
        double* constants = Lattice<T>.PointConstants + point;
        double* gradient = Lattice<T>.GradientOf + (segment.Gradients[point] * 4);
        double constant = constants[(T.Axes - 1) * T.Points];
        int from = 0;
        int to = segment.Length;
        double inverse = segment.InverseStep;
        if (double.IsFinite(inverse))
        {
            double enter = (-reach - constant - segment.Along[0]) * inverse;
            double leave = (reach - constant - segment.Along[0]) * inverse;
            if (inverse < 0)
            {
                (enter, leave) = (leave, enter);
            }

            // Limited as doubles: a small step takes these far past what an int holds.
            from = (int)Math.Min(Math.Max(Math.Ceiling(enter), 0.0), segment.Length);
            to = (int)Math.Min(Math.Max(Math.Floor(leave) + 1.0, 0.0), segment.Length);
        }

        Vector256<double> dx = segment.Dx + Vector256.Create(constants[0]);
        Vector256<double> a = Vector256.Create(SupportRadiusSquared) - (dx * dx);
        Vector256<double> dot = Vector256.Create(gradient[0]) * dx;
        if (T.Axes > 2)
        {
            double dy = segment.Dy + constants[T.Points];
            a -= Vector256.Create(dy * dy);
            dot += Vector256.Create(gradient[1] * dy);
        }

        if (T.Axes > 3)
        {
            double dz = segment.Dz + constants[2 * T.Points];
            a -= Vector256.Create(dz * dz);
            dot += Vector256.Create(gradient[2] * dz);
        }

        var shift = Vector256.Create(constant);
        var slope = Vector256.Create(gradient[T.Axes - 1]);
        Vector256<double> zero = Vector256<double>.Zero;
        double* along = segment.Along;
        Vector256<double>* sums = segment.Sums;

        // Two points a turn. With an odd number the last turn takes one point more: out of reach it adds zero, in
        // reach it adds its own term, and past the segment's end its sum is never read.
        for (int k = from; k < to; k += 2)
        {
            Vector256<double> t0 = Vector256.Create(along[k]) + shift;
            Vector256<double> t1 = Vector256.Create(along[k + 1]) + shift;
            Vector256<double> a0 = Vector256.MaxNative(a - (t0 * t0), zero);
            Vector256<double> a1 = Vector256.MaxNative(a - (t1 * t1), zero);
            a0 *= a0;
            a1 *= a1;
            a0 *= a0;
            a1 *= a1;
            sums[k] += a0 * (dot + (slope * t0));
            sums[k + 1] += a1 * (dot + (slope * t1));
        }
    }

    [SkipLocalsInit]
    private static unsafe void SweepWrite<T>(in SweptColumn column, double* destination)
        where T : struct, IDimension
    {
        double* point = stackalloc double[4];
        int used = column.Used;
        for (int k = 0; k < column.Points; k++, destination += column.Stride)
        {
            Vector256<double> sum = column.Values[k];
            Vector256<double> value = sum * Vector256.Create(T.Norm);
            if (T.Axes == 4)
            {
                value = Vector256.MaxNative(Vector256.MinNative(value, Vector256<double>.One), Vector256.Create(-1.0));
            }

            int zeros = (int)Vector256.Equals(sum, Vector256<double>.Zero).ExtractMostSignificantBits() & used;
            if (used == 0xF && zeros == 0)
            {
                value.Store(destination);
                continue;
            }

            for (int lane = 0; lane < Vector256<double>.Count; lane++)
            {
                if ((used & (1 << lane)) == 0)
                {
                    continue;
                }

                // A sum of 0 can be a true 0 or a point that the single call refuses, so that call decides.
                point[0] = column.X.GetElement(lane);
                point[1] = column.Y;
                point[2] = column.Z;
                point[T.Axes - 1] = column.Sweep[k];
                destination[lane] = (zeros & (1 << lane)) == 0 ? value.GetElement(lane) : SweepSingle<T>(column.Seed, point);
            }
        }
    }

    /// <summary>A grid's numbers, pinned.</summary>
    [StructLayout(LayoutKind.Auto)]
    private unsafe struct SweptGrid
    {
        public double* Origin;
        public double* Step;
        public int* Count;
        public double* Destination;
    }

    /// <summary>The column that is worked on, and the call's buffers.</summary>
    [StructLayout(LayoutKind.Auto)]
    private unsafe struct SweptColumn
    {
        public Vector256<double> X;

        /// <summary>The coordinates between x and the sweep; 0 where the dimension has none.</summary>
        public double Y;
        public double Z;
        public long Seed;
        public double InverseStep;
        public int Points;
        public int Used;

        /// <summary>From one point of the sweep to the next in the destination.</summary>
        public int Stride;
        public double* Sweep;
        public double* Along;
        public Vector256<double>* Keys;
        public Vector256<double>* Values;
        public Vector256<double>* Sums;
        public byte* Done;
        public byte* Cache;
    }

    /// <summary>A segment of a column, seen from its cell.</summary>
    [StructLayout(LayoutKind.Auto)]
    private unsafe struct SweptSegment
    {
        public Vector256<double> Dx;
        public double Dy;
        public double Dz;
        public double InverseStep;

        /// <summary>The last lane that is used.</summary>
        public int Last;
        public int Length;

        /// <summary>The distances from the cell's origin along the sweep.</summary>
        public double* Along;
        public Vector256<double>* Sums;
        public byte* Gradients;
    }
}
