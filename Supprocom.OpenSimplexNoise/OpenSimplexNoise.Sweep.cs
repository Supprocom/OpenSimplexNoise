using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.OpenSimplexNoise;

public sealed partial class OpenSimplexNoise
{
    // The way through a grid with many points in each cell. It goes along the last axis, "the sweep", with four
    // neighbouring x side by side in a vector. A column is those points along a piece of the sweep. In a lattice point's
    // term everything but the sweep is the same for a whole column, so it is worked out once for each cell the column
    // goes through. Every value has the bits of the single call: the same operations in the same order. Every other grid,
    // one far out among them, is filled through the lists.

    /// <summary>The most points of a column, and the size of its buffers.</summary>
    // UGG override: UGG7001
    // Why: This is the size of buffers on the stack, so another number changes speed and no value.
    private const int SweepPoints = 128;

    /// <summary>The fewest points of a column.</summary>
    private const double FewestColumnPoints = 1.0;

    /// <summary>The step along x at which each point has a column of its own.</summary>
    private const int OneLane = 1;

    /// <summary>A mask of lanes with no lane in it.</summary>
    private const int NoLane = 0;

    /// <summary>
    /// The room after a column's points: a segment is worked on a vector at a time, and may read one past its end.
    /// </summary>
    private static int SweepPadding => Vector256<double>.Count;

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
    // Why: A grid beyond it goes through the lists, which hand such points to the single call, so no value changes.
    private const double SweepRange = 1e9;

    /// <summary>The cost of a point, as <see cref="SweepCost{T}"/> counts it, above which the lists are faster.</summary>
    // UGG override: UGG7001
    // Why: The sweep prepares a whole cell for four columns, which pays only where many points lie in it. Either way
    // gives the same values.
    private const double SweepMostCost = 0.25;

    /// <summary>The points a grid hands to the lists at a time.</summary>
    // UGG override: UGG7001
    // Why: This sizes buffers on the stack, so another number changes speed and no value.
    private const int GridPoints = 256;

    /// <summary>The support's square radius, widened by more than the rounding of the tests for reach.</summary>
    private const double SweepReach = SupportRadiusSquared + (1.0 / 131072);

    /// <summary>The bits that number the cells whose gradients a call keeps.</summary>
    // UGG override: UGG7001
    // Why: This sizes a cache on the stack: a cell that is pushed out is hashed again, changing speed and no value.
    private const int SweepCacheBits = 6;

    /// <summary>The cells whose gradients a call keeps.</summary>
    // UGG override: UGG7001
    // Why: This sizes a cache on the stack: a cell that is pushed out is hashed again, changing speed and no value.
    private const int SweepCacheSlots = 1 << SweepCacheBits;

    /// <summary>The bytes of a cached cell's four indices, before its gradient numbers.</summary>
    private const int SweepCacheKey = MostAxes * sizeof(int);

    private static unsafe void Sweep<T>(long seed, ReadOnlySpan<double> origin, ReadOnlySpan<double> step, ReadOnlySpan<int> count, Span<double> destination)
        where T : struct, IDimension
    {
        // Fills a grid. Value number i + countX * (j + countY * (k + countZ * l)) is the noise at origin + index * step.
        double reach = 0.0;
        for (int axis = 0; axis < T.Axes; axis++)
        {
            double end = origin[axis] + ((count[axis] - 1) * step[axis]);

            // NaN and infinity make the sum fail the comparison below.
            reach += Math.Max(Math.Abs(origin[axis]), Math.Abs(end));
        }

        if (reach < SweepRange && SweepCost<T>(step, count) <= SweepMostCost)
        {
            fixed (double* originAt = origin, stepAt = step, destinationAt = destination)
            {
                fixed (int* countAt = count)
                {
                    var grid = new SweptGrid { Origin = originAt, Step = stepAt, Count = countAt, Destination = destinationAt };
                    SweepPieces<T>(seed, ref grid);
                }
            }
        }
        else
        {
            GridThroughLists<T>(seed, origin, step, count, destination);
        }
    }

    private static double SweepCost<T>(ReadOnlySpan<double> step, ReadOnlySpan<int> count)
        where T : struct, IDimension
    {
        // Four lanes lie three steps apart along x, and a column of fewer x leaves lanes idle. Along the sweep a cell
        // holds about 1 / |step| points, and never more than the grid has.
        int last = T.Axes - 1;
        int lanes = Vector256<double>.Count;

        // UGG override: UGG3104
        // Why: This only says which way is faster; both give the same values.
        double sweep = Math.Max(Math.Abs(step[last]), 1.0 / count[last]);

        // UGG override: UGG3104
        // Why: This only says which way is faster; both give the same values.
        int used = Math.Min(lanes, count[0]);
        return (1.0 + ((lanes - 1) * Math.Abs(step[0]))) * sweep * lanes / used;
    }

    [SkipLocalsInit]
    private static void GridThroughLists<T>(long seed, ReadOnlySpan<double> origin, ReadOnlySpan<double> step, ReadOnlySpan<int> count, Span<double> destination)
        where T : struct, IDimension
    {
        // The points' coordinates in the order of the values, rows one after another without regard to where a row
        // ends. A row is written four at a time, so it may write past its end: the next row writes over that, and after
        // the last one there is room.
        int stride = GridPoints + Vector256<double>.Count;
        Span<double> coordinates = stackalloc double[T.Axes * stride];
        Span<int> index = stackalloc int[MostAxes];
        index.Clear();
        var lanes = Vector256.Create(0.0, 1.0, 2.0, 3.0);
        int written = 0;
        while (written < destination.Length)
        {
            // UGG override: UGG3104
            // Why: This takes the next points, and the loop takes what is left, so no point is passed over.
            int points = Math.Min(GridPoints, destination.Length - written);
            int at = 0;
            while (at < points)
            {
                // UGG override: UGG3104
                // Why: A row that does not fit is taken up again where it stopped, so no point is passed over.
                int run = Math.Min(count[0] - index[0], points - at);
                for (int n = 0; n < run; n += Vector256<double>.Count)
                {
                    Vector256<double> x = Vector256.Create(origin[0]) + ((Vector256.Create((double)(index[0] + n)) + lanes) * Vector256.Create(step[0]));
                    x.CopyTo(coordinates[(at + n)..]);
                }

                for (int axis = 1; axis < T.Axes; axis++)
                {
                    var same = Vector256.Create(origin[axis] + (index[axis] * step[axis]));
                    for (int n = 0; n < run; n += Vector256<double>.Count)
                    {
                        same.CopyTo(coordinates[((axis * stride) + at + n)..]);
                    }
                }

                at += run;
                index[0] += run;
                if (index[0] == count[0])
                {
                    // The next row: one up along y, and on to the next axis where that one is through.
                    index[0] = 0;
                    int axis = 1;
                    while (axis < T.Axes && ++index[axis] == count[axis])
                    {
                        index[axis] = 0;
                        axis++;
                    }
                }
            }

            Lists<T>(
                seed,
                coordinates[..points],
                coordinates.Slice(stride, points),
                T.HasZ ? coordinates.Slice(2 * stride, points) : default,
                T.HasW ? coordinates.Slice(3 * stride, points) : default,
                destination.Slice(written, points));
            written += points;
        }
    }

    [SkipLocalsInit]
    private static unsafe void SweepPieces<T>(long seed, ref SweptGrid grid)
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
            *At<int>((nint)cache + (slot * (SweepCacheKey + T.Points))) = int.MinValue;
        }

        int last = T.Axes - 1;
        double step = grid.Step[last];

        // A step of 0 divides to infinity, which gives the most points.
        // UGG override: UGG3104
        // Why: The grid is cut into columns of this length, so every point is in one and no value changes.
        int piece = (int)Math.Min(SweepPoints, Math.Max(FewestColumnPoints, SweepLength / Math.Abs(step)));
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

            SweepRows<T>(ref column, ref grid, first);
        }
    }

    private static unsafe void SweepRows<T>(ref SweptColumn column, ref SweptGrid grid, int first)
        where T : struct, IDimension
    {
        int countX = grid.Count[0];
        int countY = T.HasZ ? grid.Count[1] : 1;
        int middles = T.HasW ? countY * grid.Count[2] : countY;
        int width = Math.Abs(grid.Step[0]) > SweepWidestStep ? OneLane : Vector256<double>.Count;
        Vector256<double> lanes = width == OneLane ? Vector256<double>.Zero : Vector256.Create(0.0, 1.0, 2.0, 3.0);
        column.Stride = countX * middles;
        for (int middle = 0; middle < middles; middle++)
        {
            if (T.HasZ)
            {
                column.Y = grid.Origin[1] + (middle % countY * grid.Step[1]);
            }

            if (T.HasW)
            {
                column.Z = grid.Origin[2] + (middle / countY * grid.Step[2]);
            }

            for (int i = 0; i < countX; i += width)
            {
                column.X = Vector256.Create(grid.Origin[0]) + ((Vector256.Create((double)i) + lanes) * Vector256.Create(grid.Step[0]));
                column.Used = (1 << Math.Min(width, countX - i)) - 1;

                SweepKeys<T>(ref column);
                SweepSegments<T>(ref column);
                SweepWrite<T>(ref column, grid.Destination + i + (countX * middle) + (column.Stride * first));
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
        if (T.HasZ)
        {
            head += y;
        }

        if (T.HasW)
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

            Vector256<double> key = floorX - fromX + ((floorSweep - fromSweep) * Vector256.Create(64.0));
            if (T.HasZ)
            {
                key += (floorY - fromY) * Vector256.Create(4096.0);
            }

            if (T.HasW)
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
        for (int first = NextOpen(done, used, 0, points); first < points; first = NextOpen(done, used, first, points))
        {
            int lane = BitOperations.TrailingZeroCount(used & ~done[first]);
            var cell = Vector256.Create(column.Keys[first].GetElement(lane));
            int end = first;
            int inCell;
            while (end < points && (inCell = (int)Vector256.Equals(column.Keys[end], cell).ExtractMostSignificantBits() & used) != NoLane)
            {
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int NextOpen(byte* done, int used, int from, int points)
    {
        // The first point from there on that has a lane in no segment yet.
        while (from < points && (done[from] & used) == used)
        {
            from++;
        }

        return from;
    }

    [SkipLocalsInit]
    private static unsafe void SweepSegment<T>(ref SweptColumn column, int lane, int first, int end)
        where T : struct, IDimension
    {
        // The cell of one of the segment's points, by the single call's operations.
        double* point = stackalloc double[MostAxes];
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
        int* cell = stackalloc int[MostAxes];
        Vector128<int>.Zero.Store(cell);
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
            Dy = T.HasZ ? column.Y - (cell[1] + squish) : 0.0,
            Dz = T.HasW ? column.Z - (cell[2] + squish) : 0.0,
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

        SweepTerms<T>(ref segment);
    }

    [SkipLocalsInit]
    private static unsafe byte* SweepGradients<T>(long seed, int* cell, byte* cache)
        where T : struct, IDimension
    {
        uint hash = ((uint)cell[0] * 0x9E3779B1u) ^ ((uint)cell[1] * 0x85EBCA77u)
            ^ ((uint)cell[2] * 0xC2B2AE3Du) ^ ((uint)cell[3] * 0x27D4EB2Fu);
        byte* record = cache + ((hash >> (32 - SweepCacheBits)) * (SweepCacheKey + T.Points));
        byte* gradients = record + SweepCacheKey;
        var key = Vector128.Load(cell);
        if (Vector128.Load(At<int>((nint)record)) == key)
        {
            return gradients;
        }

        key.Store(At<int>((nint)record));
        ulong* words = stackalloc ulong[MostAxes * HashedTogether];
        ulong* hashes = stackalloc ulong[HashedTogether];
        var indices = Vector256.Create((ulong)cell[0], (ulong)cell[1], (ulong)cell[2], (ulong)cell[3]);
        for (int first = 0; first < T.Points; first += HashedTogether)
        {
            HashPoints<T>(seed, indices, first, words, hashes);
            for (int at = 0; at < HashedTogether; at += Vector256<ulong>.Count)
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
    private static unsafe void SweepTerms<T>(ref SweptSegment segment)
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
            var beyond = Vector256.MaxNative(Vector256.Abs(midX + Vector256.Load(constants + first)) - halfX, zero);
            Vector256<double> room = Vector256.Create(SweepReach) - (beyond * beyond);
            if (T.HasZ)
            {
                Vector256<double> dy = Vector256.Create(segment.Dy) + Vector256.Load(constants + T.Points + first);
                room -= dy * dy;
            }

            if (T.HasW)
            {
                Vector256<double> dz = Vector256.Create(segment.Dz) + Vector256.Load(constants + (2 * T.Points) + first);
                room -= dz * dz;
            }

            Vector256<double> sweep = midSweep + Vector256.Load(constants + ((T.Axes - 1) * T.Points) + first);
            var outside = Vector256.MaxNative(Vector256.Abs(sweep) - halfSweep, zero);
            uint hits = Vector256.GreaterThan(room - (outside * outside), zero).ExtractMostSignificantBits();
            while (hits != 0)
            {
                int lane = BitOperations.TrailingZeroCount(hits);
                SweepTerm<T>(ref segment, first + lane, Math.Sqrt(room.GetElement(lane)));
                hits &= hits - 1;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void SweepTerm<T>(ref SweptSegment segment, int point, double reach)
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
            from = WithinSegment(Math.Ceiling(enter), segment.Length);
            to = WithinSegment(Math.Floor(leave) + 1.0, segment.Length);
        }

        Vector256<double> dx = segment.Dx + Vector256.Create(constants[0]);
        Vector256<double> a = Vector256.Create(SupportRadiusSquared) - (dx * dx);
        Vector256<double> dot = Vector256.Create(gradient[0]) * dx;
        if (T.HasZ)
        {
            double dy = segment.Dy + constants[T.Points];
            a -= Vector256.Create(dy * dy);
            dot += Vector256.Create(gradient[1] * dy);
        }

        if (T.HasW)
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

        // UGG override: UGG7001
        // Why: Two points a turn, both written out. An odd last turn takes one more, whose term is 0, its own, or never read.
        for (int k = from; k < to; k += 2)
        {
            Vector256<double> t0 = Vector256.Create(along[k]) + shift;
            Vector256<double> t1 = Vector256.Create(along[k + 1]) + shift;
            var a0 = Vector256.MaxNative(a - (t0 * t0), zero);
            var a1 = Vector256.MaxNative(a - (t1 * t1), zero);
            a0 *= a0;
            a1 *= a1;
            a0 *= a0;
            a1 *= a1;
            sums[k] += a0 * (dot + (slope * t0));
            sums[k + 1] += a1 * (dot + (slope * t1));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WithinSegment(double point, int length)
    {
        // UGG override: UGG3104
        // Why: A term is added to the segment's points within its reach; outside the segment there is none to add it to.
        return (int)Math.Min(Math.Max(point, 0.0), length);
    }

    [SkipLocalsInit]
    private static unsafe void SweepWrite<T>(ref SweptColumn column, double* destination)
        where T : struct, IDimension
    {
        double* point = stackalloc double[MostAxes];
        int used = column.Used;
        for (int k = 0; k < column.Points; k++, destination += column.Stride)
        {
            Vector256<double> sum = column.Values[k];
            Vector256<double> value = Scaled<T>(sum);

            int zeros = (int)Vector256.Equals(sum, Vector256<double>.Zero).ExtractMostSignificantBits() & used;
            if (used == (int)EveryLane && zeros == NoLane)
            {
                value.Store(destination);
            }
            else
            {
                for (int lane = 0; lane < Vector256<double>.Count; lane++)
                {
                    if ((used & (1 << lane)) != NoLane)
                    {
                        // A sum of 0 can be a true 0 or a point that the single call refuses, so that call decides.
                        point[0] = column.X.GetElement(lane);
                        point[1] = column.Y;
                        point[2] = column.Z;
                        point[T.Axes - 1] = column.Sweep[k];
                        destination[lane] = (zeros & (1 << lane)) == NoLane
                            ? value.GetElement(lane)
                            : Single<T>(column.Seed, point[0], point[1], Coordinate<T>(point, 2, 2), Coordinate<T>(point, 3, 3));
                    }
                }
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
