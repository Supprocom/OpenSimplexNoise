using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public sealed partial class OpenSimplexNoise
{
    // The way through a grid with many points in each cell. It goes along one axis but x, "the sweep", the one along
    // which a cell holds the most points, with four neighbouring x side by side in a vector. A column is those points
    // along a piece of the sweep. In a lattice point's term everything but the sweep is the same for a whole column, so it
    // is worked out once for each cell the column goes through. Every value has the bits of the single call: the same
    // operations in the same order, x, y, z, w, whichever of them is swept. Every other grid, one far out among them, is
    // filled through the lists.

    /// <summary>The most points of a column, and the size of its buffers.</summary>
    // UGG override: UGG7001
    // Why: This is the size of buffers on the stack, so another number changes speed and no value.
    private const int SweepPoints = 128;

    /// <summary>The bit of each of a vector's four lanes.</summary>
    private const uint EveryLane = 0xFu;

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
    // Why: Further apart, the four lanes' cells no longer have keys of their own; such a grid goes through the lists.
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

    // The two places among the axes that are neither x nor the sweep. The first two axes after x have these numbers.
    private const int FirstOther = 1;
    private const int SecondOther = 2;

    /// <summary>
    /// How many axes come after the swept one. Used as a type argument, so that the inner loop has no trace of those
    /// that aren't there.
    /// </summary>
    private interface IAfter
    {
        static abstract int Count { get; }
    }

    private readonly struct AfterNone : IAfter
    {
        public static int Count => 0;
    }

    private readonly struct AfterOne : IAfter
    {
        public static int Count => 1;
    }

    private readonly struct AfterTwo : IAfter
    {
        public static int Count => 2;
    }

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

        if (reach < SweepRange && Math.Abs(step[0]) <= SweepWidestStep
            && SweepCost<T>(step, count, out int swept) <= SweepMostCost)
        {
            fixed (double* originAt = origin, stepAt = step, destinationAt = destination)
            {
                fixed (int* countAt = count)
                {
                    var grid = new SweptGrid { Origin = originAt, Step = stepAt, Count = countAt, Destination = destinationAt };
                    SweepPieces<T>(seed, in grid, swept);
                }
            }
        }
        else
        {
            GridThroughLists<T>(seed, origin, step, count, destination);
        }
    }

    private static double SweepCost<T>(ReadOnlySpan<double> step, ReadOnlySpan<int> count, out int swept)
        where T : struct, IDimension
    {
        // Along the sweep a cell holds about 1 / |step| points, and never more than the grid has: the axis where that is
        // the most is swept, the later one of equals. Four lanes lie three steps apart along x, and a column of fewer x
        // leaves lanes idle.
        int lanes = Vector256<double>.Count;
        double sweep = double.PositiveInfinity;
        swept = T.Axes - 1;
        for (int axis = T.Axes - 1; axis > 0; axis--)
        {
            // UGG override: UGG3104
            // Why: This only says which way is faster; both give the same values.
            double apart = Math.Max(Math.Abs(step[axis]), 1.0 / count[axis]);
            if (apart < sweep)
            {
                sweep = apart;
                swept = axis;
            }
        }

        // UGG override: UGG3104
        // Why: This only says which way is faster; both give the same values.
        int used = Math.Min(lanes, count[0]);
        return (1.0 + ((lanes - 1) * Math.Abs(step[0]))) * sweep * lanes / used;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int OtherAxis(int place, int swept)
    {
        // The axis at that place among those that are neither x nor the sweep.
        return place < swept ? place : place + 1;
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
    private static unsafe void SweepPieces<T>(long seed, in SweptGrid grid, int swept)
        where T : struct, IDimension
    {
        double* point = stackalloc double[MostAxes];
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

        double step = grid.Step[swept];

        // A step of 0 divides to infinity, which gives the most points.
        // UGG override: UGG3104, UGG7001
        // Why: The grid is cut into columns of this length, at least one point, so every point is in one and no value changes.
        int piece = (int)Math.Min(SweepPoints, Math.Max(1.0, SweepLength / Math.Abs(step)));
        var column = new SweptColumn
        {
            Seed = seed,
            Swept = swept,
            Point = point,
            Sweep = sweep,
            Along = along,
            Keys = keys,
            Values = values,
            Sums = sums,
            Done = done,
            Cache = cache,
            InverseStep = 1.0 / step,
        };
        for (int first = 0; first < grid.Count[swept]; first += column.Points)
        {
            column.Points = Math.Min(piece, grid.Count[swept] - first);
            for (int k = 0; k < column.Points + SweepPadding; k++)
            {
                sweep[k] = grid.Origin[swept] + (((double)first + k) * step);
            }

            SweepRows<T>(ref column, in grid, first);
        }
    }

    private static unsafe void SweepRows<T>(ref SweptColumn column, in SweptGrid grid, int first)
        where T : struct, IDimension
    {
        // The rows of the other axes, numbered with the axes before the sweep running fastest.
        int swept = column.Swept;
        int countX = grid.Count[0];
        int before = 1;
        int after = 1;
        for (int axis = 1; axis < T.Axes; axis++)
        {
            if (axis < swept)
            {
                before *= grid.Count[axis];
            }
            else if (axis > swept)
            {
                after *= grid.Count[axis];
            }
        }

        var lanes = Vector256.Create(0.0, 1.0, 2.0, 3.0);
        column.Stride = countX * before;
        for (int row = 0; row < before * after; row++)
        {
            int rest = row;
            for (int axis = 1; axis < T.Axes; axis++)
            {
                if (axis != swept)
                {
                    column.Point[axis] = grid.Origin[axis] + (rest % grid.Count[axis] * grid.Step[axis]);
                    rest /= grid.Count[axis];
                }
            }

            double* destination = grid.Destination + (countX * (row % before)) + (column.Stride * first)
                + (column.Stride * grid.Count[swept] * (row / before));
            for (int i = 0; i < countX; i += Vector256<double>.Count)
            {
                column.X = Vector256.Create(grid.Origin[0]) + ((Vector256.Create((double)i) + lanes) * Vector256.Create(grid.Step[0]));
                column.Used = (1 << Math.Min(Vector256<double>.Count, countX - i)) - 1;

                SweepKeys<T>(ref column);
                SweepSegments<T>(ref column);
                SweepWrite<T>(in column, destination + i);
            }
        }
    }

    private static unsafe void SweepKeys<T>(ref SweptColumn column)
        where T : struct, IDimension
    {
        // A key says which cell a point is in: its floors, from those of the column's first point, as one number.
        int swept = column.Swept;
        int after = T.Axes - 1 - swept;
        Vector256<double> x = column.X;
        var y = Vector256.Create(T.HasZ ? column.Point[OtherAxis(FirstOther, swept)] : 0.0);
        var z = Vector256.Create(T.HasW ? column.Point[OtherAxis(SecondOther, swept)] : 0.0);

        // The stretch's sum takes the axes in their order: those before the sweep once for the column, then the sweep,
        // then those after it one at a time.
        Vector256<double> head = x;
        for (int axis = 1; axis < swept; axis++)
        {
            head += Vector256.Create(column.Point[axis]);
        }

        Vector256<double> next = default, last = default;
        if (after >= AfterOne.Count)
        {
            next = Vector256.Create(column.Point[swept + 1]);
        }

        if (after >= AfterTwo.Count)
        {
            last = Vector256.Create(column.Point[swept + 2]);
        }

        Vector256<double> fromX = default, fromY = default, fromZ = default, fromSweep = default;
        for (int k = 0; k < column.Points; k++)
        {
            var sweep = Vector256.Create(column.Sweep[k]);
            Vector256<double> sum = head + sweep;
            if (after >= AfterOne.Count)
            {
                sum += next;
            }

            if (after >= AfterTwo.Count)
            {
                sum += last;
            }

            Vector256<double> stretch = sum * Vector256.Create(T.Stretch);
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
        int swept = column.Swept;
        double* point = column.Point;
        point[0] = column.X.GetElement(lane);
        point[swept] = column.Sweep[first];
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
        double* apart = stackalloc double[MostAxes];
        for (int axis = 1; axis < T.Axes; axis++)
        {
            apart[axis] = point[axis] - (cell[axis] + squish);
        }

        var segment = new SweptSegment
        {
            Dx = column.X - Vector256.Create(cell[0] + squish),
            Apart = apart,
            Last = BitOperations.Log2((uint)column.Used),
            Along = column.Along + first,
            Sums = column.Sums + first,
            Length = end - first,
            InverseStep = column.InverseStep,
            Gradients = Avx2.IsSupported
                ? SweepGradients<T, Whole>(column.Seed, cell, column.Cache)
                : SweepGradients<T, Halves>(column.Seed, cell, column.Cache),
        };
        var origin = Vector256.Create(cell[swept] + squish);
        for (int k = 0; k <= segment.Length; k += Vector256<double>.Count)
        {
            (Vector256.Load(column.Sweep + first + k) - origin).Store(segment.Along + k);
            segment.Sums[k] = default;
            segment.Sums[k + 1] = default;
            segment.Sums[k + 2] = default;
            segment.Sums[k + 3] = default;
        }

        int after = T.Axes - 1 - swept;
        if (after == AfterNone.Count)
        {
            SweepTerms<T, AfterNone>(in segment);
        }
        else if (after == AfterOne.Count)
        {
            SweepTerms<T, AfterOne>(in segment);
        }
        else
        {
            SweepTerms<T, AfterTwo>(in segment);
        }
    }

    [SkipLocalsInit]
    private static unsafe byte* SweepGradients<T, V>(long seed, int* cell, byte* cache)
        where T : struct, IDimension
        where V : struct, ILanes<V>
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
        ulong* numbers = stackalloc ulong[Vector256<ulong>.Count];
        uint cx = unchecked((uint)cell[0]);
        uint cy = unchecked((uint)cell[1]);
        uint cz = unchecked((uint)cell[2]);
        uint cw = unchecked((uint)cell[3]);
        for (int first = 0; first < T.Points; first += Vector256<ulong>.Count)
        {
            GradientNumbers<T, V>(HashPoints<T, V>(seed, cx, cy, cz, cw, first)).Store(numbers);
            for (int lane = 0; lane < Vector256<ulong>.Count; lane++)
            {
                gradients[first + lane] = (byte)numbers[lane];
            }
        }

        return gradients;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void SweepTerms<T, TAfter>(in SweptSegment segment)
        where T : struct, IDimension
        where TAfter : struct, IAfter
    {
        // The lattice points that can reach a point of the segment, in the order of the sum. The test takes the box
        // around the segment's points, and the slack in the reach is more than its rounding.
        int swept = T.Axes - 1 - TAfter.Count;
        int one = OtherAxis(FirstOther, swept);
        int two = OtherAxis(SecondOther, swept);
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
                Vector256<double> dy = Vector256.Create(segment.Apart[one]) + Vector256.Load(constants + (one * T.Points) + first);
                room -= dy * dy;
            }

            if (T.HasW)
            {
                Vector256<double> dz = Vector256.Create(segment.Apart[two]) + Vector256.Load(constants + (two * T.Points) + first);
                room -= dz * dz;
            }

            Vector256<double> sweep = midSweep + Vector256.Load(constants + (swept * T.Points) + first);
            var outside = Vector256.MaxNative(Vector256.Abs(sweep) - halfSweep, zero);
            uint hits = Vector256.GreaterThan(room - (outside * outside), zero).ExtractMostSignificantBits();
            while (hits != 0)
            {
                int lane = BitOperations.TrailingZeroCount(hits);
                SweepTerm<T, TAfter>(in segment, first + lane, Math.Sqrt(room.GetElement(lane)));
                hits &= hits - 1;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void SweepTerm<T, TAfter>(in SweptSegment segment, int point, double reach)
        where T : struct, IDimension
        where TAfter : struct, IAfter
    {
        // One lattice point's term, added to the points of the segment that are within its reach along the sweep.
        int swept = T.Axes - 1 - TAfter.Count;
        double* constants = Lattice<T>.PointConstants + point;
        double* gradient = Lattice<T>.GradientOf + (segment.Gradients[point] * 4);
        double constant = constants[swept * T.Points];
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

        // The weight and the dot take the axes in their order: what comes before the sweep is added up here, and each
        // axis after it leaves one square and one product for the loop to take in after the sweep's.
        Vector256<double> dx = segment.Dx + Vector256.Create(constants[0]);
        Vector256<double> a = Vector256.Create(SupportRadiusSquared) - (dx * dx);
        Vector256<double> dot = Vector256.Create(gradient[0]) * dx;
        double* apart = segment.Apart;
        if (swept > FirstOther)
        {
            double d = apart[FirstOther] + constants[FirstOther * T.Points];
            a -= Vector256.Create(d * d);
            dot += Vector256.Create(gradient[FirstOther] * d);
        }

        if (swept > SecondOther)
        {
            double d = apart[SecondOther] + constants[SecondOther * T.Points];
            a -= Vector256.Create(d * d);
            dot += Vector256.Create(gradient[SecondOther] * d);
        }

        Vector256<double> nextSquare = default, nextProduct = default, lastSquare = default, lastProduct = default;
        if (TAfter.Count >= AfterOne.Count)
        {
            double d = apart[swept + 1] + constants[(swept + 1) * T.Points];
            nextSquare = Vector256.Create(d * d);
            nextProduct = Vector256.Create(gradient[swept + 1] * d);
        }

        if (TAfter.Count >= AfterTwo.Count)
        {
            double d = apart[swept + 2] + constants[(swept + 2) * T.Points];
            lastSquare = Vector256.Create(d * d);
            lastProduct = Vector256.Create(gradient[swept + 2] * d);
        }

        var shift = Vector256.Create(constant);
        var slope = Vector256.Create(gradient[swept]);
        Vector256<double> zero = Vector256<double>.Zero;
        double* along = segment.Along;
        Vector256<double>* sums = segment.Sums;

        // UGG override: UGG7001
        // Why: Two points a turn, both written out. An odd last turn takes one more, whose term is 0, its own, or never read.
        for (int k = from; k < to; k += 2)
        {
            Vector256<double> t0 = Vector256.Create(along[k]) + shift;
            Vector256<double> t1 = Vector256.Create(along[k + 1]) + shift;
            Vector256<double> w0 = a - (t0 * t0);
            Vector256<double> w1 = a - (t1 * t1);
            Vector256<double> dot0 = dot + (slope * t0);
            Vector256<double> dot1 = dot + (slope * t1);
            if (TAfter.Count >= AfterOne.Count)
            {
                w0 -= nextSquare;
                w1 -= nextSquare;
                dot0 += nextProduct;
                dot1 += nextProduct;
            }

            if (TAfter.Count >= AfterTwo.Count)
            {
                w0 -= lastSquare;
                w1 -= lastSquare;
                dot0 += lastProduct;
                dot1 += lastProduct;
            }

            var a0 = Vector256.MaxNative(w0, zero);
            var a1 = Vector256.MaxNative(w1, zero);
            a0 *= a0;
            a1 *= a1;
            a0 *= a0;
            a1 *= a1;
            sums[k] += a0 * dot0;
            sums[k + 1] += a1 * dot1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WithinSegment(double point, int length)
    {
        // UGG override: UGG3104
        // Why: A term is added to the segment's points within its reach; outside the segment there is none to add it to.
        return (int)Math.Min(Math.Max(point, 0.0), length);
    }

    private static unsafe void SweepWrite<T>(ref readonly SweptColumn column, double* destination)
        where T : struct, IDimension
    {
        double* point = column.Point;
        int used = column.Used;
        for (int k = 0; k < column.Points; k++, destination += column.Stride)
        {
            Vector256<double> sum = column.Values[k];
            Vector256<double> value = Scaled<T>(sum);

            int zeros = (int)Vector256.Equals(sum, Vector256<double>.Zero).ExtractMostSignificantBits() & used;
            if (used == (int)EveryLane && zeros == 0)
            {
                value.Store(destination);
            }
            else
            {
                for (int lane = 0; lane < Vector256<double>.Count; lane++)
                {
                    if ((used & (1 << lane)) != 0)
                    {
                        // A sum of 0 can be a true 0 or a point that the single call refuses, so that call decides.
                        point[0] = column.X.GetElement(lane);
                        point[column.Swept] = column.Sweep[k];
                        destination[lane] = (zeros & (1 << lane)) == 0
                            ? value.GetElement(lane)
                            : Single<T>(column.Seed, point[0], point[1], Coordinate<T>(point, 2, 2), Coordinate<T>(point, 3, 3));
                    }
                }
            }
        }
    }

    /// <summary>A grid's numbers, pinned.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly unsafe struct SweptGrid
    {
        public double* Origin { get; init; }
        public double* Step { get; init; }
        public int* Count { get; init; }
        public double* Destination { get; init; }
    }

    /// <summary>The column that is worked on, and the call's buffers.</summary>
    [StructLayout(LayoutKind.Auto)]
    private unsafe struct SweptColumn
    {
        public Vector256<double> X;

        /// <summary>The axis of the sweep.</summary>
        public int Swept;

        /// <summary>A point of the column, by axis; x and the sweep are written for the point in question.</summary>
        public double* Point;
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
    private readonly unsafe struct SweptSegment
    {
        public Vector256<double> Dx { get; init; }

        /// <summary>The distances from the cell's origin by axis, for those that are neither x nor the sweep.</summary>
        public double* Apart { get; init; }
        public double InverseStep { get; init; }

        /// <summary>The last lane that is used.</summary>
        public int Last { get; init; }
        public int Length { get; init; }

        /// <summary>The distances from the cell's origin along the sweep.</summary>
        public double* Along { get; init; }
        public Vector256<double>* Sums { get; init; }
        public byte* Gradients { get; init; }
    }
}
