using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    // What the 3D and 4D calls share: the calls themselves, the loops over spans and rows, and the gradients in lanes.

    /// <summary>The 64-bit words that hold a 3D box's points as bits.</summary>
    // UGG override: UGG7001
    // Why: The table is laid out with this many words for each box, so the number changes only with it.
    private const int BoxWords3D = 1;

    /// <summary>The 64-bit words that hold a 4D box's points as bits.</summary>
    // UGG override: UGG7001
    // Why: The table is laid out with this many words for each box, so the number changes only with it.
    private const int BoxWords4D = 2;

    /// <summary>The entries of each lane that are hashed together.</summary>
    // UGG override: UGG7001
    // Why: This is how many times the loop's body is written out, so it changes only with the body.
    private const int EntriesTogether = 2;

    /// <summary>The first state of a 3D gradient's axis that is not x: the states below have their 11 along x.</summary>
    /// <remarks>
    /// Index scales the top 24 bits of a state to 24 gradients. The top 3 bits are then the group of signs, and the rest
    /// falls into thirds for the axis of the 11: this is the first third's end.
    /// </remarks>
    private const long SecondAxis = (((1L << 21) + 2) / 3) << 8;

    /// <summary>The first state of a 3D gradient's axis that is z.</summary>
    private const long ThirdAxis = (((2L << 21) + 2) / 3) << 8;

    /// <summary>Evaluates three-dimensional noise at many points.</summary>
    /// <param name="x">The first coordinate of each point.</param>
    /// <param name="y">The second coordinate of each point.</param>
    /// <param name="z">The third coordinate of each point.</param>
    /// <param name="destination">
    /// Receives one value for each point, the same as <see cref="Evaluate(double, double, double)"/> gives. It may be the
    /// same memory as a coordinate span, but must not overlap one at another position.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The coordinate spans differ in length, the destination is shorter, or it overlaps a coordinate span at another
    /// position.
    /// </exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void Evaluate(ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, Span<double> destination)
    {
        CheckPoints(x.Length, destination);
        CheckCoordinates(x, x.Length, destination, nameof(x));
        CheckCoordinates(y, x.Length, destination, nameof(y));
        CheckCoordinates(z, x.Length, destination, nameof(z));
        var spans = new Coordinates { X = x, Y = y, Z = z };
        Many(Components3D, ref spans, destination[..x.Length]);
    }

    /// <summary>Evaluates four-dimensional noise at many points.</summary>
    /// <param name="x">The first coordinate of each point.</param>
    /// <param name="y">The second coordinate of each point.</param>
    /// <param name="z">The third coordinate of each point.</param>
    /// <param name="w">The fourth coordinate of each point.</param>
    /// <param name="destination">
    /// Receives one value for each point, the same as <see cref="Evaluate(double, double, double, double)"/> gives. It may
    /// be the same memory as a coordinate span, but must not overlap one at another position.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The coordinate spans differ in length, the destination is shorter, or it overlaps a coordinate span at another
    /// position.
    /// </exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void Evaluate(ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, ReadOnlySpan<double> w, Span<double> destination)
    {
        CheckPoints(x.Length, destination);
        CheckCoordinates(x, x.Length, destination, nameof(x));
        CheckCoordinates(y, x.Length, destination, nameof(y));
        CheckCoordinates(z, x.Length, destination, nameof(z));
        CheckCoordinates(w, x.Length, destination, nameof(w));
        var spans = new Coordinates { X = x, Y = y, Z = z, W = w };
        Many(Components4D, ref spans, destination[..x.Length]);
    }

    /// <summary>Evaluates three-dimensional noise on a grid.</summary>
    /// <param name="x">The first coordinate of the first point.</param>
    /// <param name="y">The second coordinate of the first point.</param>
    /// <param name="z">The third coordinate of the first point.</param>
    /// <param name="stepX">The distance between two points along the first axis.</param>
    /// <param name="stepY">The distance between two points along the second axis.</param>
    /// <param name="stepZ">The distance between two points along the third axis.</param>
    /// <param name="countX">The number of points along the first axis.</param>
    /// <param name="countY">The number of points along the second axis.</param>
    /// <param name="countZ">The number of points along the third axis.</param>
    /// <param name="destination">
    /// Receives the values: value number i + countX * (j + countY * k) is the one of
    /// Evaluate(x + (i * stepX), y + (j * stepY), z + (k * stepZ)).
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">A count is negative.</exception>
    /// <exception cref="ArgumentException">The destination is shorter than the grid.</exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void EvaluateGrid(double x, double y, double z, double stepX, double stepY, double stepZ, int countX, int countY, int countZ, Span<double> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(countX);
        ArgumentOutOfRangeException.ThrowIfNegative(countY);
        ArgumentOutOfRangeException.ThrowIfNegative(countZ);
        Span<double> grid = destination[..GridPoints([countX, countY, countZ], destination)];
        if (!grid.IsEmpty)
        {
            var line = new GridLine { Seed = instanceSeed, Dimensions = Components3D, X = x, StepX = stepX };
            var shape = new GridShape { Y = y, StepY = stepY, Z = z, StepZ = stepZ, CountX = countX, CountY = countY, CountZ = countZ };
            Grid(line, ref shape, grid);
        }
    }

    /// <summary>Evaluates four-dimensional noise on a grid.</summary>
    /// <param name="x">The first coordinate of the first point.</param>
    /// <param name="y">The second coordinate of the first point.</param>
    /// <param name="z">The third coordinate of the first point.</param>
    /// <param name="w">The fourth coordinate of the first point.</param>
    /// <param name="stepX">The distance between two points along the first axis.</param>
    /// <param name="stepY">The distance between two points along the second axis.</param>
    /// <param name="stepZ">The distance between two points along the third axis.</param>
    /// <param name="stepW">The distance between two points along the fourth axis.</param>
    /// <param name="countX">The number of points along the first axis.</param>
    /// <param name="countY">The number of points along the second axis.</param>
    /// <param name="countZ">The number of points along the third axis.</param>
    /// <param name="countW">The number of points along the fourth axis.</param>
    /// <param name="destination">
    /// Receives the values: value number i + countX * (j + countY * (k + countZ * l)) is the one of
    /// Evaluate(x + (i * stepX), y + (j * stepY), z + (k * stepZ), w + (l * stepW)).
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">A count is negative.</exception>
    /// <exception cref="ArgumentException">The destination is shorter than the grid.</exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void EvaluateGrid(double x, double y, double z, double w, double stepX, double stepY, double stepZ, double stepW, int countX, int countY, int countZ, int countW, Span<double> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(countX);
        ArgumentOutOfRangeException.ThrowIfNegative(countY);
        ArgumentOutOfRangeException.ThrowIfNegative(countZ);
        ArgumentOutOfRangeException.ThrowIfNegative(countW);
        Span<double> grid = destination[..GridPoints([countX, countY, countZ, countW], destination)];
        if (!grid.IsEmpty)
        {
            var line = new GridLine { Seed = instanceSeed, Dimensions = Components4D, X = x, StepX = stepX };
            var shape = new GridShape { Y = y, StepY = stepY, Z = z, StepZ = stepZ, W = w, StepW = stepW, CountX = countX, CountY = countY, CountZ = countZ };
            Grid(line, ref shape, grid);
        }
    }

    private static int GridPoints(ReadOnlySpan<int> counts, Span<double> destination)
    {
        // The number of points of a grid, after the checks of its counts and of the room for it.
        bool empty = false;
        foreach (int count in counts)
        {
            empty |= count == 0;
        }

        long points = empty ? 0 : 1;
        foreach (int count in counts)
        {
            // Checked after every factor, so that the product never passes what a long holds.
            points *= count;
            CheckPoints(points, destination);
        }

        return (int)points;
    }

    private void Many(int dimensions, ref Coordinates spans, Span<double> destination)
    {
        var last = new GridCell { X = double.NaN };
        int width = Vector256<double>.Count;
        for (int at = 0; at < destination.Length; at += width)
        {
            int left = destination.Length - at;
            var points = default(Points);
            if (left >= width)
            {
                points.X = Load(spans.X, at);
                points.Y = Load(spans.Y, at);
                points.Z = Load(spans.Z, at);
                points.W = dimensions == Components4D ? Load(spans.W, at) : default;
                Part(dimensions, instanceSeed, ref points, ref last, destination.Slice(at, width));
            }
            else
            {
                // The other lanes repeat the last point, so they refuse nothing that it doesn't.
                for (int lane = 0; lane < width; lane++)
                {
                    int point = at + (lane < left ? lane : left - 1);
                    points.X = points.X.WithElement(lane, spans.X[point]);
                    points.Y = points.Y.WithElement(lane, spans.Y[point]);
                    points.Z = points.Z.WithElement(lane, spans.Z[point]);
                    points.W = dimensions == Components4D ? points.W.WithElement(lane, spans.W[point]) : default;
                }

                Part(dimensions, instanceSeed, ref points, ref last, destination[at..]);
            }
        }
    }

    private static void Row(ref GridLine line, Span<double> destination, ref GridCell last)
    {
        // Samples of a row, four at a time.
        int width = Vector256<double>.Count;
        var points = new Points { Y = Vector256.Create(line.Y), Z = Vector256.Create(line.Z), W = Vector256.Create(line.W) };
        for (int at = 0; at < destination.Length; at += width)
        {
            // The lanes past the row's end repeat its last sample, so they refuse nothing that it doesn't.
            var samples = Vector256.MinNative(Vector256.Create((double)at) + Counting, Vector256.Create(destination.Length - 1.0));
            points.X = Vector256.Create(line.X) + ((Vector256.Create((double)line.First) + samples) * Vector256.Create(line.StepX));

            Span<double> group = destination.Slice(at, Math.Min(width, destination.Length - at));
            Part(line.Dimensions, line.Seed, ref points, ref last, group);
        }
    }

    private static void Part(int dimensions, long seed, ref Points points, ref GridCell last, Span<double> destination)
    {
        // The first values of a group, up to all its lanes.
        bool evaluated = Group(dimensions, seed, ref points, ref last, out Vector256<double> values);
        for (int lane = 0; lane < destination.Length; lane++)
        {
            destination[lane] = evaluated ? values[lane] : Single(dimensions, seed, ref points, lane);
        }
    }

    private static bool Group(int dimensions, long seed, ref Points points, ref GridCell last, out Vector256<double> values)
    {
        return dimensions == Components3D
            ? Group3D(seed, ref points, ref last, out values)
            : Group4D(seed, ref points, ref last, out values);
    }

    private static double Single(int dimensions, long seed, ref Points points, int lane)
    {
        return dimensions == Components3D
            ? Noise(seed, points.X[lane], points.Y[lane], points.Z[lane])
            : Noise(seed, points.X[lane], points.Y[lane], points.Z[lane], points.W[lane]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Gradient3D(Vector256<ulong> state, out Vector256<double> x, out Vector256<double> y, out Vector256<double> z)
    {
        // Gradients3D at the number that Index takes from the low 32 bits of the state, without the table: 4 along two
        // axes and 11 along the third, with signs from the top 3 bits.
        var sign = Vector256.Create(1UL << 63);
        Vector256<ulong> four = Vector256.Create(4.0).AsUInt64();
        Vector256<ulong> other = four ^ Vector256.Create(11.0).AsUInt64();
        Vector256<long> rest = (state & Vector256.Create((1UL << 29) - 1)).AsInt64();
        Vector256<ulong> belowSecond = Vector256.LessThan(rest, Vector256.Create(SecondAxis)).AsUInt64();
        Vector256<ulong> belowThird = Vector256.LessThan(rest, Vector256.Create(ThirdAxis)).AsUInt64();

        // Bit 29 is 0 where x is negative; bit 30 is 1 where y is, and bit 31 where z is.
        x = (four ^ (other & belowSecond) ^ (((state << 34) & sign) ^ sign)).AsDouble();
        y = (four ^ (other & belowThird & ~belowSecond) ^ ((state << 33) & sign)).AsDouble();
        z = (four ^ (other & ~belowThird) ^ ((state << 32) & sign)).AsDouble();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Gradient4D(Vector256<ulong> state, out Vector256<double> x, out Vector256<double> y, out Vector256<double> z, out Vector256<double> w)
    {
        // Gradients4D at the number that Index takes from the low 32 bits of the state, which is their top 6 bits: the
        // lower two say which axis has the 3, the upper four which axes are negative.
        var sign = Vector256.Create(1UL << 63);
        Vector256<ulong> one = Vector256.Create(1.0).AsUInt64();
        Vector256<ulong> other = one ^ Vector256.Create(3.0).AsUInt64();
        Vector256<ulong> axis = (state >>> 26) & Vector256.Create(3UL);
        x = (one ^ (other & Vector256.Equals(axis, Vector256<ulong>.Zero)) ^ ((state << 35) & sign)).AsDouble();
        y = (one ^ (other & Vector256.Equals(axis, Vector256<ulong>.One)) ^ ((state << 34) & sign)).AsDouble();
        z = (one ^ (other & Vector256.Equals(axis, Vector256.Create(2UL))) ^ ((state << 33) & sign)).AsDouble();
        w = (one ^ (other & Vector256.Equals(axis, Vector256.Create(3UL))) ^ ((state << 32) & sign)).AsDouble();
    }

    /// <summary>The coordinate spans of a call.</summary>
    [StructLayout(LayoutKind.Auto)]
    private ref struct Coordinates
    {
        public ReadOnlySpan<double> X;
        public ReadOnlySpan<double> Y;
        public ReadOnlySpan<double> Z;
        public ReadOnlySpan<double> W;
    }

    /// <summary>Four points.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Points
    {
        public Vector256<double> X;
        public Vector256<double> Y;
        public Vector256<double> Z;
        public Vector256<double> W;
    }

    /// <summary>Four points' cells, their distances from the cells' origins and their fractions in the cells.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Skewed
    {
        public Vector256<double> CellX;
        public Vector256<double> CellY;
        public Vector256<double> CellZ;
        public Vector256<double> CellW;
        public Vector256<double> DistanceX;
        public Vector256<double> DistanceY;
        public Vector256<double> DistanceZ;
        public Vector256<double> DistanceW;
        public Vector256<double> FractionX;
        public Vector256<double> FractionY;
        public Vector256<double> FractionZ;
        public Vector256<double> FractionW;
    }

    /// <summary>What the samples of a run share for one lattice point.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Shared
    {
        public Vector256<double> ConstantX;
        public Vector256<double> GradientX;
        public Vector256<double> SquaredY;
        public Vector256<double> SquaredZ;
        public Vector256<double> SquaredW;
        public Vector256<double> PartY;
        public Vector256<double> PartZ;
        public Vector256<double> PartW;
    }
}
