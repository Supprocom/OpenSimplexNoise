using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    // Grids with small steps. Along a row, samples that follow one another in one cell form a run, in which only x
    // changes. A run goes through the cell's lattice points once, in the order of the sum, and adds each point's term to
    // the samples of the run that it can reach. What doesn't depend on x is worked out once for the run.

    /// <summary>The largest step along a row at which a 2D row is cut into runs.</summary>
    /// <remarks>With a larger step a run is too short to be worth its setup, and the samples go four at a time.</remarks>
    // UGG override: UGG7001
    // Why: This chooses between two ways to the same values, by their measured speed: another number changes speed and no value.
    private const double LargestRunStep2D = 0.09;

    /// <summary>The largest step along a row at which a 3D row is cut into runs.</summary>
    // UGG override: UGG7001
    // Why: This chooses between two ways to the same values, by their measured speed: another number changes speed and no value.
    private const double LargestRunStep3D = 0.09;

    /// <summary>The largest step along a row at which a 4D row is cut into runs.</summary>
    // UGG override: UGG7001
    // Why: This chooses between two ways to the same values, by their measured speed: another number changes speed and no value.
    private const double LargestRunStep4D = 0.09;

    /// <summary>The samples of a row that are cut into runs together, and then written.</summary>
    // UGG override: UGG7001
    // Why: This is the size of a buffer on the stack, so another number changes speed and no value.
    private const int ChunkSamples = 512;

    /// <summary>The cells whose gradient numbers a grid remembers, a power of two.</summary>
    // UGG override: UGG7001
    // Why: This sizes a cache: a cell that has lost its place in it is hashed again, so another number changes speed and no value.
    private const int GridCells = 64;

    /// <summary>How much further than its reach a lattice point's samples are taken along the row.</summary>
    /// <remarks>
    /// Far more than rounding moves a distance, and a sample out of reach gets a zero term. Any small length gives the
    /// same values.
    /// </remarks>
    // UGG override: UGG7001
    // Why: This only widens the samples that a point is tried on, so another small number changes speed and no value.
    private const double ReachSlack = 1.0 / 1024;

    /// <summary>What a cell's numbers hold for a lattice point that hasn't been hashed.</summary>
    private const byte Unknown = 0;

    private static void Grid(GridLine line, ref GridShape shape, Span<double> destination)
    {
        var last2D = new LastCell2D { X = double.NaN };
        GridCell last = default;
        last.X = double.NaN;
        Span<GridCell> cells = stackalloc GridCell[GridCells];
        cells.Fill(last);
        // UGG override: UGG3103
        // Why: A line has 2, 3 or 4 dimensions, set by the public calls, so the last arm is the one of 4D and drops nothing.
        double largest = line.Dimensions switch
        {
            Components2D => LargestRunStep2D,
            Components3D => LargestRunStep3D,
            _ => LargestRunStep4D,
        };
        int rows = destination.Length / shape.CountX;

        for (int row = 0; row < rows; row++)
        {
            line.Y = shape.Y + (row % shape.CountY * shape.StepY);
            line.Z = shape.Z + (row / shape.CountY % shape.CountZ * shape.StepZ);
            line.W = shape.W + (row / shape.CountY / shape.CountZ * shape.StepW);
            Span<double> values = destination.Slice(row * shape.CountX, shape.CountX);
            for (int first = 0; first < shape.CountX; first += ChunkSamples)
            {
                // UGG override: UGG3104
                // Why: The row is taken a chunk at a time, and the next turn of the loop takes what is past this one.
                Span<double> chunk = values.Slice(first, Math.Min(ChunkSamples, shape.CountX - first));
                line.First = first;
                if (!(Math.Abs(line.StepX) <= largest) || !Runs(ref line, chunk, cells))
                {
                    if (line.Dimensions == Components2D)
                    {
                        Row2D(line.Seed, line.X, line.Y, line.StepX, first, chunk, ref last2D);
                    }
                    else
                    {
                        Row(ref line, chunk, ref last);
                    }
                }
            }
        }
    }

    [SkipLocalsInit]
    private static bool Runs(ref GridLine line, Span<double> destination, Span<GridCell> cells)
    {
        // Cuts the samples into runs of one cell and adds up each run. False, with nothing written, if a sample's cell is
        // out of the lanes' range.
        int width = Vector256<double>.Count;

        // For each sample its distance from the cell's origin along x, and its sum. A run writes whole vectors, so both
        // have room for one more.
        Span<double> distances = stackalloc double[ChunkSamples + width];
        Span<double> sums = stackalloc double[ChunkSamples + width];
        uint all = (1u << width) - 1;
        Vector256<double> start = Vector256.Create((double)line.First) + Counting;
        var step = Vector256.Create(line.StepX);
        var origin = Vector256.Create(line.X);

        // The cell of the current run. No sample's cell is NaN, so the first one begins a run.
        var runX = Vector256.Create(double.NaN);
        Vector256<double> runY = runX;
        Vector256<double> runZ = runX;
        Vector256<double> runW = runX;
        GridCell cell = default;
        int runStart = 0;

        for (int at = 0; at < destination.Length; at += width)
        {
            Vector256<double> xs = origin + ((start + Vector256.Create((double)at)) * step);
            Cells(ref line, xs, out Vector256<double> cellsX, out Vector256<double> cellsY, out Vector256<double> cellsZ, out Vector256<double> cellsW, out uint taken);
            uint used = destination.Length - at >= width ? all : (1u << (destination.Length - at)) - 1;

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            uint others = used & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY) & Vector256.Equals(cellsZ, runZ) & Vector256.Equals(cellsW, runW)).ExtractMostSignificantBits();
            while (others != 0)
            {
                int lane = BitOperations.TrailingZeroCount(others);
                if (at + lane > runStart)
                {
                    Run(ref line, runStart, at + lane, ref cell, cells, distances, sums);
                }

                runStart = at + lane;
                cell.X = cellsX[lane];
                cell.Y = cellsY[lane];
                cell.Z = cellsZ[lane];
                cell.W = cellsW[lane];
                (runX, runY, runZ, runW) = (Vector256.Create(cell.X), Vector256.Create(cell.Y), Vector256.Create(cell.Z), Vector256.Create(cell.W));
                others &= ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY) & Vector256.Equals(cellsZ, runZ) & Vector256.Equals(cellsW, runW)).ExtractMostSignificantBits();
                others &= ~((2u << lane) - 1);
            }
        }

        Run(ref line, runStart, destination.Length, ref cell, cells, distances, sums);
        Write(ref line, sums, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Cells(
        ref GridLine line,
        Vector256<double> x,
        out Vector256<double> cellX,
        out Vector256<double> cellY,
        out Vector256<double> cellZ,
        out Vector256<double> cellW,
        out uint taken)
    {
        // The cells of four samples of the row. A dimension the grid doesn't have is 0.
        cellZ = Vector256<double>.Zero;
        cellW = Vector256<double>.Zero;
        var points = new Points { X = x, Y = Vector256.Create(line.Y), Z = Vector256.Create(line.Z), W = Vector256.Create(line.W) };
        switch (line.Dimensions)
        {
            case Components2D:
                Skew2D(x, points.Y, out cellX, out cellY, out _, out _, out _, out taken);
                break;
            case Components3D:
                Skew3D(ref points, out Skewed three, out taken);
                (cellX, cellY, cellZ) = (three.CellX, three.CellY, three.CellZ);
                break;
            default:
                Skew4D(ref points, out Skewed four, out taken);
                (cellX, cellY, cellZ, cellW) = (four.CellX, four.CellY, four.CellZ, four.CellW);
                break;
        }
    }

    private static void Write(ref GridLine line, ReadOnlySpan<double> sums, Span<double> destination)
    {
        // Scales the sums. A zero sum goes to the single call, which checks that the point is in range.
        int width = Vector256<double>.Count;
        for (int at = 0; at < destination.Length; at += width)
        {
            Vector256<double> sum = Load(sums, at);
            Vector256<double> values = Scaled(line.Dimensions, sum);
            if (at <= destination.Length - width && Vector256.Equals(sum, Vector256<double>.Zero) == Vector256<double>.Zero)
            {
                Store(values, destination, at);
            }
            else
            {
                for (int sample = at; sample < destination.Length && sample < at + width; sample++)
                {
                    double x = line.X + ((line.First + sample) * line.StepX);
                    destination[sample] = sums[sample] == 0.0 ? Sample(ref line, x) : values[sample - at];
                }
            }
        }
    }

    private static double Sample(ref GridLine line, double x)
    {
        return line.Dimensions switch
        {
            Components2D => Noise(line.Seed, x, line.Y),
            Components3D => Noise(line.Seed, x, line.Y, line.Z),
            _ => Noise(line.Seed, x, line.Y, line.Z, line.W),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Scaled(int dimensions, Vector256<double> sum)
    {
        // What the single call does with a sum that isn't zero.
        if (dimensions == Components2D)
        {
            return sum * Vector256.Create(NORM_2D);
        }

        if (dimensions == Components3D)
        {
            return sum * Vector256.Create(NORM_3D);
        }

        // Every value is promised to lie between -1 and 1, and the sum can pass that by a few percent at rare points.
        return Vector256.MaxNative(Vector256.MinNative(sum * Vector256.Create(NORM_4D), Vector256.Create(1.0)), Vector256.Create(-1.0));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Run(ref GridLine line, int runStart, int runEnd, ref GridCell cell, Span<GridCell> cells, Span<double> distances, Span<double> sums)
    {
        ref GridCell kept = ref cells[(int)(unchecked(((uint)(int)cell.X * 5) + (uint)(int)cell.Y + ((uint)(int)cell.Z * 23) + ((uint)(int)cell.W * 47)) % GridCells)];
        if (kept.X != cell.X || kept.Y != cell.Y || kept.Z != cell.Z || kept.W != cell.W)
        {
            kept = cell;
        }

        switch (line.Dimensions)
        {
            case Components2D:
                Run2D(ref line, runStart, runEnd, ref kept, distances, sums);
                break;
            case Components3D:
                Run3D(ref line, runStart, runEnd, ref kept, distances, sums);
                break;
            default:
                Run4D(ref line, runStart, runEnd, ref kept, distances, sums);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Begin(ref GridLine line, int runStart, int runEnd, double baseX, Span<double> distances, Span<double> sums)
    {
        // The distances of the run's samples along x and their empty sums. Whole vectors are written: what lies past the
        // run's end is written again by the run that follows. Returns the first distance.
        int width = Vector256<double>.Count;
        var origin = Vector256.Create(line.X);
        var step = Vector256.Create(line.StepX);
        var fromX = Vector256.Create(baseX);
        Vector256<double> index = Vector256.Create((double)(line.First + runStart)) + Counting;
        for (int at = runStart; at < runEnd; at += width)
        {
            Store(origin + (index * step) - fromX, distances, at);
            Store(Vector256<double>.Zero, sums, at);
            index += Vector256.Create((double)width);
        }

        return distances[runStart];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Window(double constantX, double reachSquared, double firstDistance, double step, int length, out int from, out int to)
    {
        // Which samples of a run, counted from its first, a lattice point can reach: those whose distance along x, its
        // constant added, is below the square root of what the other axes leave of the reach. A quotient of zero by a
        // step of zero is NaN, and then every sample is taken.
        double reach = Math.Sqrt(reachSquared) + ReachSlack;
        double middle = -constantX - firstDistance;
        double low = (middle - reach) / step;
        double high = (middle + reach) / step;
        if (low > high)
        {
            (low, high) = (high, low);
        }

        // UGG override: UGG3104
        // Why: The samples before the run's first belong to other runs, which have their own cells.
        double first = low > 0 ? low : 0;

        // UGG override: UGG7001
        // Why: The end is one past the last sample in reach, and the samples past the run's last belong to other runs.
        double end = high + 1 < length ? high + 1 : length;

        // UGG override: UGG3102
        // Why: A point that reaches no sample of the run adds nothing to it, and false says so.
        if (!(first < end))
        {
            from = 0;
            to = 0;
            return false;
        }

        // Whole vectors from the run's first sample on, so that each point reads what the one before it wrote.
        from = (int)first & -Vector256<double>.Count;
        to = (int)end;
        return true;
    }

    /// <summary>One row of a grid, or a chunk of it.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridLine
    {
        public long Seed;
        public int Dimensions;

        /// <summary>The number of the chunk's first sample in its row.</summary>
        public int First;

        public double X;
        public double StepX;
        public double Y;
        public double Z;
        public double W;
    }

    /// <summary>A cell that a grid has met: for each of its lattice points 1 plus its gradient's number, or 0.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridCell
    {
        public double X;
        public double Y;
        public double Z;
        public double W;
        public Numbers256 Numbers;
    }

    /// <summary>What the rows of a grid are made from.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridShape
    {
        public double Y;
        public double StepY;
        public double Z;
        public double StepZ;
        public double W;
        public double StepW;
        public int CountX;
        public int CountY;
        public int CountZ;
    }
}
