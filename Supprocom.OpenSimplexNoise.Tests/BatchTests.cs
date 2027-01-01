using System.Globalization;

using SecondImplementation;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks the calls for many points, as spans and as grids, against the second implementation.</summary>
public sealed class BatchTests
{
    private const long Seed = 1234;

    // SecondNoise is slow: a set of more points than this takes its expected values from the single call,
    // which the other tests compare with SecondNoise.
    private const int SecondNoiseLimit = 20_000;

    private static readonly Noise Sample = new(Seed);

    /// <summary>Coordinates that are NaN, infinite or far out of range.</summary>
    public static TheoryData<double> Refused => new(double.NaN, double.PositiveInfinity, double.NegativeInfinity, 1e12, -1e20, 3e9);

    /// <summary>Random points near and far, at every short length and in long runs.</summary>
    /// <param name="size2D">The 2D coordinates lie from minus this to this.</param>
    /// <param name="size">The 3D and 4D coordinates lie from minus this to this.</param>
    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(100.0, 100.0)]
    [InlineData(1e6, 1e6)]
    [InlineData(1.85e9, 1.2e9)]
    public void RandomPoints(double size2D, double size)
    {
        ulong random = 7;
        for (int length = 0; length <= 17; length++)
        {
            CheckPoints(RandomSet(ref random, 2, length, size2D));
        }

        CheckPoints(RandomSet(ref random, 2, 20_000, size2D));
        random = 11;
        for (int length = 0; length <= 9; length++)
        {
            CheckPoints(RandomSet(ref random, 3, length, size));
            CheckPoints(RandomSet(ref random, 4, length, size));
        }

        CheckPoints(RandomSet(ref random, 3, 30_000, size));
        CheckPoints(RandomSet(ref random, 4, 30_000, size));
    }

    /// <summary>Neighbouring points, which share cells and boxes.</summary>
    [Fact]
    public void NeighbouringPoints()
    {
        static double[] Line(double start, int divide, int modulo, double step)
        {
            return [.. Enumerable.Range(0, 40_000).Select(i => start + (i / divide % modulo * step))];
        }

        CheckPoints([Line(-3.7, 1, 200, 0.02), Line(-1.3, 200, 200, 0.03)]);
        CheckPoints([Line(-1.7, 1, 40, 0.021), Line(-1.7, 40, 40, 0.03), Line(-1.7, 1600, 100, 0.07)]);
        CheckPoints([Line(-1.7, 1, 20, 0.021), Line(-1.7, 20, 20, 0.03), Line(-1.7, 400, 10, 0.07), Line(-1.7, 4000, 100, 0.11)]);
    }

    /// <summary>2D points on lattice corners and on the lines where one list gives way to another.</summary>
    [Fact]
    public void CornersAndListBorders()
    {
        double[] fractions = [0.0, 1.0 / 64, 0.25, 1.0 / 3, 0.5, 2.0 / 3, 0.75, 63.0 / 64, 1.0];
        List<double> x = [];
        List<double> y = [];
        foreach (int cellX in (int[])[-3, -1, 0, 1, 40])
        {
            foreach (int cellY in (int[])[-2, 0, 1, 7])
            {
                foreach (double fx in fractions)
                {
                    foreach (double fy in fractions)
                    {
                        // Lattice to input coordinates, and the neighbours that rounding reaches.
                        double squish = (cellX + fx + cellY + fy) * LatticeRange.Squish[0];
                        double px = cellX + fx + squish;
                        double py = cellY + fy + squish;
                        x.AddRange([px, Math.BitIncrement(px), Math.BitDecrement(px), px + 1e-9]);
                        y.AddRange([py, py, Math.BitDecrement(py), py - 1e-9]);
                    }
                }
            }
        }

        CheckPoints([[.. x], [.. y]]);

        // The same points one to a group of equal points, so that a corner doesn't send its neighbours to the single call.
        CheckPoints([[.. x.SelectMany(v => Enumerable.Repeat(v, 4))], [.. y.SelectMany(v => Enumerable.Repeat(v, 4))]]);
    }

    /// <summary>Lattice points and negative zeros.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void CornersAndZeros(int dimensions)
    {
        double squish = LatticeRange.Squish[dimensions - 2];
        double[] parts = [-0.0, 0.0, 0.25, 0.5, 0.75, 1.0];
        List<double[]> points = [];
        for (int number = 0; number < Math.Pow(parts.Length, dimensions); number++)
        {
            double[] lattice = [.. Enumerable.Range(0, dimensions).Select(axis => parts[number / (int)Math.Pow(parts.Length, axis) % parts.Length])];
            double[] point = [.. lattice.Select(v => v + (lattice.Sum() * squish))];
            points.Add(lattice);
            points.AddRange(Enumerable.Repeat(point, 4));
            points.Add([.. point.Select(Math.BitDecrement)]);
        }

        CheckPoints([.. Enumerable.Range(0, dimensions).Select(axis => points.Select(point => point[axis]).ToArray())]);
    }

    /// <summary>Negative zeros.</summary>
    [Fact]
    public void NegativeZeros()
    {
        double[] x = [-0.0, -0.0, 0.0, -0.0, 0.5];
        double[] y = [-0.0, 0.0, -0.0, -0.0, -0.0];
        CheckPoints([x, y]);
        CheckPoints([x, y, x]);
        CheckPoints([x, y, x, y]);
        CheckGrid([-0.0, -0.0], [-0.0, -0.0], [9, 2]);
        CheckGrid([-0.0, -0.0, -0.0], [-0.0, -0.0, -0.0], [9, 2, 1]);
        CheckGrid([-0.0, -0.0, -0.0, -0.0], [-0.0, -0.0, -0.0, -0.0], [9, 2, 1, 1]);
    }

    /// <summary>Grids with small, large, zero and negative steps, narrow, wide and long.</summary>
    /// <param name="step">The step along the axes.</param>
    [Theory]
    [InlineData(0.0)]
    [InlineData(1e-9)]
    [InlineData(0.003)]
    [InlineData(0.02)]
    [InlineData(-0.02)]
    [InlineData(-0.05)]
    [InlineData(0.089)]
    [InlineData(0.11)]
    [InlineData(0.4)]
    [InlineData(0.7)]
    [InlineData(1.7)]
    [InlineData(-3.1)]
    [InlineData(1000.3)]
    public void Grids(double step)
    {
        double[] steps = [step, step * 0.7, step * 1.3, 0.4];
        foreach (int countX in (int[])[0, 1, 2, 3, 4, 5, 7, 17, 255, 256, 257, 700])
        {
            CheckGrid([-2.3, 0.9], steps[..2], [countX, 5]);
        }

        foreach (int countX in (int[])[0, 1, 3, 4, 5, 17, 600])
        {
            CheckGrid([-2.3, 0.9, 4.4], steps[..3], [countX, 3, 2]);
            CheckGrid([-2.3, 0.9, 4.4, -7.1], steps, [countX, 3, 2, 2]);
        }

        CheckGrid([0.0, 0.0], [step, step], [300, 70]);
        CheckGrid([1.2e9, -1.7e9], [step, -step], [130, 9]);
        CheckGrid([5.1, -7.0], [step, 1.3], [64, 40]);
        CheckGrid([5.1, -7.0], [0.01, step], [64, 40]);
        CheckGrid([5.1, -7.0], [step, 0.01], [0, 40]);
        CheckGrid([5.1, -7.0], [step, 0.01], [40, 0]);
        CheckGrid([0.0, 0.0, 0.0], [step, step, step], [40, 30, 20]);
        CheckGrid([1.1e9, -1.2e9, 7.0], [step, -step, step], [130, 5, 3]);
        CheckGrid([0.0, 0.0, 0.0, 0.0], [step, step, step, step], [24, 12, 8, 6]);
        CheckGrid([0.9e9, -1.0e9, 7.0, 0.5], [step, -step, step, step], [70, 3, 3, 2]);
        CheckGrid([0.0, 0.0, 0.0], [step, step, step], [5, 0, 5]);
        CheckGrid([0.0, 0.0, 0.0, 0.0], [step, step, step, step], [5, 5, 5, 0]);
        CheckGrid([-2.3, 0.9], steps[..2], [1, 700]);
        CheckGrid([-2.3, 0.9, 4.4], steps[..3], [1, 1, 700]);
        CheckGrid([-2.3, 0.9, 4.4, -7.1], steps, [1, 1, 700, 1]);
        CheckGrid([-2.3, 0.9, 4.4, -7.1], steps, [1, 1, 1, 700]);
    }

    /// <summary>Grids that are long along an axis between the first and the last, from lattice points near and far.</summary>
    /// <param name="step">The step along the long axis.</param>
    /// <remarks>In 3D, steps of a twelfth put many points on the borders of cells, where the order of a sum decides the cell.</remarks>
    [Theory]
    [InlineData(0.0)]
    [InlineData(1.0 / 12)]
    [InlineData(-1.0 / 24)]
    [InlineData(0.02)]
    [InlineData(-0.003)]
    public void GridsWithALongMiddleAxis(double step)
    {
        const double Other = 1.0 / 12;
        foreach (double start in (double[])[0.0, -7.0, 1e6, -6e7])
        {
            CheckGrid(Unskew([start, start + 1, start - 1], LatticeRange.Squish[1]), [Other, step, Other * 2], [6, 300, 3]);
            double[] origin = Unskew([start, start + 1, start - 1, start], LatticeRange.Squish[2]);
            CheckGrid(origin, [Other, step, Other * 2, Other * 4], [5, 300, 2, 2]);
            CheckGrid(origin, [Other, Other * 2, step, Other * 4], [5, 2, 300, 2]);
        }
    }

    /// <summary>4D grids along the borders of cells, where another order of the skew's sum gives some points another cell.</summary>
    /// <remarks>The long axis goes down as the others go up, so that the sum stays near a border for many points.</remarks>
    [Fact]
    public void GridsAlongCellBorders4D()
    {
        const double Step = 1.0 / 24;
        double[] origin = Unskew([0.0, 1.0, -1.0, 0.0], LatticeRange.Squish[2]);
        CheckGrid(origin, [Step, -Step, Step * 2, Step], [4, 150, 6, 5]);
        CheckGrid(origin, [Step, Step, -Step, Step], [4, 6, 150, 5]);
    }

    /// <summary>A 2D grid through lattice points.</summary>
    [Fact]
    public void GridThroughCorners()
    {
        const double squished = 1.0 + (2 * 0.366025403784439);
        CheckGrid([-squished, -squished], [squished / 32, squished / 32], [80, 80]);
        CheckGrid([-1.0, 0.0], [1.0 / 64, 1.0 / 64], [200, 30]);
    }

    /// <summary>A refused coordinate in any lane of a call throws as the single call does.</summary>
    /// <param name="bad">The coordinate.</param>
    [Theory]
    [MemberData(nameof(Refused))]
    public void RefusedPoints(double bad)
    {
        for (int dimensions = 2; dimensions <= 4; dimensions++)
        {
            for (int length = 1; length <= 9; length++)
            {
                for (int slot = 0; slot < length * dimensions; slot++)
                {
                    int axis = slot / length;
                    int place = slot % length;
                    double[][] c = [.. Enumerable.Range(0, dimensions).Select(a => Enumerable.Range(0, length)
                        .Select(i => dimensions == 2 ? (a == 0 ? 0.1 : 0.3) * i : 0.1 * (i + a)).ToArray())];
                    if (dimensions == 2 && axis == 1)
                    {
                        c[0][place] = 0.5;
                    }

                    c[axis][place] = bad;
                    _ = Assert.Throws<IndexOutOfRangeException>(() => EvaluateSpans(Sample, c, new double[length]));
                }
            }
        }

        foreach (double step in (double[])[0.01, 0.5])
        {
            AssertRefusedGrid([bad, 0.0], step, [40, 3]);
            AssertRefusedGrid([0.0, bad], step, [3, 3]);
            AssertRefusedGrid([bad, 0.0, 0.0], step, [40, 3, 2]);
            AssertRefusedGrid([0.0, 0.0, bad], step, [3, 3, 3]);
            AssertRefusedGrid([0.0, 0.0, 0.0, bad], step, [40, 2, 2, 2]);
        }
    }

    /// <summary>A grid that leaves the range part of the way along a row.</summary>
    [Fact]
    public void GridLeavingTheRange()
    {
        for (int dimensions = 2; dimensions <= 4; dimensions++)
        {
            double[] origin = new double[dimensions];
            int[] count = [.. Enumerable.Repeat(1, dimensions)];
            count[0] = 1000;
            foreach (double far in (double[])[1e8, double.MaxValue])
            {
                double[] step = new double[dimensions];
                step[0] = far;
                double[] values = new double[1000];
                _ = Assert.Throws<IndexOutOfRangeException>(() => EvaluateGrid(Sample, origin, step, count, values));
                Assert.Equal(SecondNoise.Evaluate(Seed, origin), values[0]);
            }
        }
    }

    /// <summary>Wrong lengths, counts and overlaps throw the exact exception type.</summary>
    [Fact]
    public void WrongArguments()
    {
        double[] five = new double[5];
        double[] four = new double[4];
        double[] eight = new double[8];
        double[] memory = new double[12];
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(memory.AsSpan(0, 8), memory.AsSpan(0, 8), memory.AsSpan(1, 8)));
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(memory.AsSpan(4, 8), eight, memory.AsSpan(0, 8)));
        _ = Assert.Throws<ArgumentException>(() => Sample.EvaluateGrid(0, 0, 1, 1, 3, 2, five));
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(five, five, five, four));
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(eight, eight, memory.AsSpan(0, 8), memory.AsSpan(1, 8)));
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(eight, eight, eight, memory.AsSpan(1, 8), memory.AsSpan(0, 8)));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, 0, 1, -1, five));
        _ = Assert.Throws<ArgumentException>(() => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, 3, 2, 1, five));
        _ = Assert.Throws<ArgumentException>(() => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, int.MaxValue, int.MaxValue, int.MaxValue, five));
    }

    /// <summary>Checks every wrong-argument rule, parameter name and destination guarantee.</summary>
    [Fact]
    public void WrongArgumentsAreNamed()
    {
        CheckWrongSpanArguments();
        CheckWrongGridCountsAndSizes();
        CheckEmptyAndRefusedBatchArguments();
    }

    /// <summary>Twelve points pinned to the bits of 0.1.7 in every slot of lengths 1 to 9.</summary>
    [Fact]
    public void PinnedPoints()
    {
        var noise = new Noise(123456);
        (double[] Point, ulong Bits)[] rows =
        [
            ([0.0, 0.0], 0x0000000000000000UL),
            ([-1E-323, -5E-324], 0x330310572620AE4CUL),
            ([12.5, -4.25], 0x3FD91467910A6FC3UL),
            ([1000000000.25, -999999999.75], 0xBFC93EC415C9882BUL),
            ([0.3, 0.7], 0x3FD9FD7C3EFA47FDUL),
            ([0.0, 0.0, 0.0], 0xB2914B643EF6E300UL),
            ([12.5, -4.25, 8.0], 0x3FC75AE4BBAA7391UL),
            ([-0.125, -17.5, -2048.75], 0x3FDC4CC04597DB74UL),
            ([1000000000.25, -999999999.75, 536870911.5], 0x3FC78B92A0DA235FUL),
            ([0.0, 0.0, 0.0, 0.0], 0x338650D43DA8874AUL),
            ([12.5, -4.25, 8.0, 0.5], 0x3FC4AD0053777D4AUL),
            ([-0.125, -17.5, -2048.75, -65535.5], 0xBF8A045DE631D48DUL),
        ];
        foreach ((double[] point, ulong expected) in rows)
        {
            AssertPinnedPoint(noise, point, expected);
        }
    }

    /// <summary>Three grids pinned to the bits of 0.1.7 in the order they are written.</summary>
    [Fact]
    public void PinnedGrids()
    {
        AssertPinnedGrid(
            [-2.3, 0.9],
            [0.1, -0.35],
            [4, 2],
            [0xBFD86D09417AA8CCUL, 0xBFD4146E8D86CE32UL, 0xBFCDF5D9A6A4D2DAUL, 0xBFC2D43D8D6C6229UL, 0x3FC78BD9CB09EA90UL, 0x3FCEEECC9AE10111UL, 0x3FD252820FAD94F6UL, 0x3FD4176DC0A46E78UL]);
        AssertPinnedGrid(
            [-2.3, 0.9, 4.4],
            [0.1, -0.35, 0.7],
            [4, 2, 2],
            [0xBF8EA26896A59E68UL, 0x3F8FFD2624636830UL, 0x3FB27C0CAC877877UL, 0x3FC18A554F40AA41UL, 0xBFCBE45C2DD280D0UL, 0xBFC8A3DFDA4EE0A2UL, 0xBFBD2887145AA8DCUL, 0xBF654BF382D20B7EUL, 0x3FB5CE0F7B340B59UL, 0x3FB0E7AC6B517F50UL, 0x3FB3A5160C38B581UL, 0x3FBC59BE133F0153UL, 0x3FC5232F3A8FACB6UL, 0x3FC10E48E2A7AE0AUL, 0x3FC1F78953BB7317UL, 0x3FC739755DA30CF1UL]);
        AssertPinnedGrid(
            [-2.3, 0.9, 4.4, -7.1],
            [0.1, -0.35, 0.7, 0.2],
            [4, 1, 2, 2],
            [0xBFC820EBA0B16572UL, 0xBFC8A4DADD7093F6UL, 0xBFC8E67B94CA3AE2UL, 0xBFC8A90BA54D12EBUL, 0xBFBC1A64F9E6F901UL, 0xBFB2F926B483FB90UL, 0xBFB07922F2217950UL, 0xBFB58F5E879C8F5EUL, 0x3F9FAD54E204C130UL, 0x3FA0EFEBC33C4BECUL, 0x3F9FC68F89E51ED5UL, 0x3F9BD7B218672279UL, 0x3FA7D26AA3246BC0UL, 0x3FAAF1119B451335UL, 0x3F9F888AD6AAC1DBUL, 0xBF93751E3D9A3C16UL]);
    }

    /// <summary>Eight equal points followed by a group with one lane moved to the next cell, for each lane and axis.</summary>
    [Fact]
    public void CellsThatChangeInOneLane()
    {
        CheckLaneVariations(2, moveCell: true);
        CheckLaneVariations(3, moveCell: true);
        CheckLaneVariations(4, moveCell: true);
    }

    /// <summary>Eight equal points followed by a group with one lane staying in its cell but changing its list.</summary>
    [Fact]
    public void CellsOfOneGroupWithAnotherList()
    {
        CheckLaneVariations(2, moveCell: false);
        CheckLaneVariations(3, moveCell: false);
        CheckLaneVariations(4, moveCell: false);
    }

    /// <summary>The destination may be a coordinate span itself.</summary>
    [Fact]
    public void DestinationMayBeACoordinateSpan()
    {
        for (int dimensions = 2; dimensions <= 4; dimensions++)
        {
            ulong random = 3;
            foreach (int length in (int[])[3, 8, 101])
            {
                double[][] c = RandomSet(ref random, dimensions, length, 10);
                double[] expected = Expected(Seed, c);
                for (int axis = 0; axis < dimensions; axis++)
                {
                    double[][] aliased = [.. c];
                    aliased[axis] = [.. c[axis]];
                    EvaluateSpans(Sample, aliased, aliased[axis]);
                    AssertBits(expected, aliased[axis]);
                }
            }
        }
    }

    /// <summary>No managed memory is taken, on a thread that has not evaluated before.</summary>
    [Fact]
    public void NoManagedBytes()
    {
        ulong seedX = 5;
        ulong seedY = 6;
        double[] x = Coordinates(ref seedX, 1001, 30);
        double[] y = Coordinates(ref seedY, 1001, 30);
        double[] values = new double[90_000];
        long taken = -1;
        var thread = new Thread(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Sample.Evaluate(x, y, values);
            Sample.EvaluateGrid(1.0, 2.0, 0.02, 0.02, 300, 300, values);
            Sample.EvaluateGrid(1.0, 2.0, 0.5, 0.5, 30, 30, values);
            taken = GC.GetAllocatedBytesForCurrentThread() - before;
        });
        thread.Start();
        thread.Join();
        Assert.Equal(0, taken);
    }

    /// <summary>3D and 4D grids whose rows share the same cells across consecutive slices.</summary>
    [Fact]
    public void RowsThatShareACell()
    {
        CheckGrid([0.1, 0.1, 0.1], [0.05, 0.001, 0.001], [16, 40, 40], 123456);
        CheckGrid([0.1, 0.1, 0.1, 0.1], [0.05, 0.001, 0.001, 0.001], [16, 12, 12, 12], 123456);
    }

    /// <summary>3D and 4D grids where every row jumps into a different cell.</summary>
    [Fact]
    public void RowsThatJump()
    {
        CheckGrid([0.1, 0.1, 0.1], [0.05, 1.7, -2.9], [16, 40, 40], 123456);
        CheckGrid([0.1, 0.1, 0.1, 0.1], [0.05, 1.7, -2.9, 1.3], [16, 12, 12, 12], 123456);
    }

    /// <summary>Alternating grids with different seeds never leak cached gradients between calls.</summary>
    [Fact]
    public void TwoGridsInTurn()
    {
        (double[] Step, int[] Count)[] grids = [([0.05, 1.7, -2.9], [16, 40, 40]), ([0.05, 1.7, -2.9, 1.3], [16, 12, 12, 12])];
        long[] seeds = [123456, 1];
        (Noise Noise, double[] Origin, double[] Step, int[] Count, double[] Expected)[] calls =
        [
            .. grids.SelectMany(grid => seeds.Select(seed =>
            {
                double[] origin = [.. Enumerable.Repeat(0.1, grid.Step.Length)];
                return (new Noise(seed), origin, grid.Step, grid.Count, Expected(seed, GridPoints(origin, grid.Step, grid.Count)));
            })),
        ];
        double[][] buffers = [.. calls.Select(call => new double[call.Expected.Length])];

        for (int turn = 0; turn < 20; turn++)
        {
            for (int index = 0; index < calls.Length; index++)
            {
                (Noise noise, double[] origin, double[] step, int[] count, double[] expected) = calls[index];
                EvaluateGrid(noise, origin, step, count, buffers[index]);
                AssertBits(expected, buffers[index]);
            }
        }
    }

    private static void CheckLaneVariations(int dimensions, bool moveCell)
    {
        const int Count = 4096;
        const int Block = 16;
        double squish = LatticeRange.Squish[dimensions - 2];
        double stretch = LatticeRange.Stretch[dimensions - 2];
        double[][] coords = [.. Enumerable.Range(0, dimensions).Select(_ => new double[Count])];
        int cases = 4 * dimensions;
        for (int index = 0; index < Count; index += Block)
        {
            int step = index / Block;
            int lane = step % 4;
            int axis = step / 4 % dimensions;
            int cellShift = step / cases;
            double[] baseSkew = new double[dimensions];
            double[] movedSkew = new double[dimensions];
            for (int a = 0; a < dimensions; a++)
            {
                baseSkew[a] = cellShift + (a == 0 ? 0.2 : 0.2 + (0.05 * a));
                movedSkew[a] = baseSkew[a];
            }

            movedSkew[axis] = moveCell ? baseSkew[axis] + 1.0 : cellShift + (axis == 0 ? 0.85 : 0.78);
            double[] basePt = Unskew(baseSkew, squish);
            double[] movedPt = Unskew(movedSkew, squish);
            VerifyMove(basePt, movedPt, stretch, axis, moveCell);
            for (int offset = 0; offset < Block; offset++)
            {
                double[] point = offset == 8 + lane ? movedPt : basePt;
                for (int a = 0; a < dimensions; a++)
                {
                    coords[a][index + offset] = point[a];
                }
            }
        }

        CheckPoints(coords, 123456);
    }

    private static double[] Unskew(double[] skewed, double squish)
    {
        double sum = skewed.Sum() * squish;
        return [.. skewed.Select(v => v + sum)];
    }

    private static void VerifyMove(double[] basePt, double[] movedPt, double stretch, int axis, bool moveCell)
    {
        double baseSt = basePt.Sum() * stretch;
        double movedSt = movedPt.Sum() * stretch;
        for (int a = 0; a < basePt.Length; a++)
        {
            double bc = Math.Floor(basePt[a] + baseSt);
            double mc = Math.Floor(movedPt[a] + movedSt);
            double expected = moveCell && a == axis ? bc + 1.0 : bc;
            Assert.Equal(expected, mc);
        }
    }

    private static void AssertPinnedPoint(Noise noise, double[] point, ulong expected)
    {
        double[] filler = [0.3, 0.7, 1.9, 2.3];
        for (int length = 1; length <= 9; length++)
        {
            for (int place = 0; place < length; place++)
            {
                double[][] coords = [.. point.Select((_, axis) => Enumerable.Repeat(filler[axis], length).ToArray())];
                for (int axis = 0; axis < point.Length; axis++)
                {
                    coords[axis][place] = point[axis];
                }

                double[] destination = new double[length];
                EvaluateSpans(noise, coords, destination);
                ulong actual = BitConverter.DoubleToUInt64Bits(destination[place]);
                Assert.True(actual == expected, string.Create(CultureInfo.InvariantCulture, $"dim={point.Length} len={length} place={place}: expected {expected:X16}, got {actual:X16}."));
            }
        }
    }

    private static void AssertPinnedGrid(double[] origin, double[] step, int[] count, ulong[] bits)
    {
        double[] values = new double[bits.Length];
        EvaluateGrid(new Noise(123456), origin, step, count, values);
        AssertBits([.. bits.Select(BitConverter.UInt64BitsToDouble)], values);
    }

    private static void CheckWrongSpanArguments()
    {
        AssertNamed<ArgumentException>("y", d => Sample.Evaluate(new double[5], new double[4], d));
        AssertNamed<ArgumentException>("y", d => Sample.Evaluate(new double[5], new double[6], d));
        AssertNamed<ArgumentException>("z", d => Sample.Evaluate(new double[5], new double[5], new double[4], d));
        AssertNamed<ArgumentException>("w", d => Sample.Evaluate(new double[5], new double[5], new double[5], new double[4], d));
        AssertNamed<ArgumentException>("destination", d => Sample.Evaluate(new double[5], new double[5], d.AsSpan(0, 4)));
        AssertNamed<ArgumentException>("destination", d => Sample.Evaluate(new double[5], new double[4], d.AsSpan(0, 3)));

        double[] dest = Filled(8);
        Sample.Evaluate([0.1, 0.2, 0.3, 0.4], [0.5, 0.6, 0.7, 0.8], dest);
        AssertAllSeven(dest.AsSpan(4));
        Sample.Evaluate([], [], []);
        Sample.Evaluate([], [], [], []);
        Sample.Evaluate([], [], [], [], []);

        AssertOverlapRefused("x", m => Sample.Evaluate(m.AsSpan(0, 8), new double[8], m.AsSpan(1, 8)));
        AssertOverlapRefused("y", m => Sample.Evaluate(new double[8], m.AsSpan(1, 9)[..8], m.AsSpan(0, 8)));

        double[] m3 = [.. Enumerable.Range(0, 12).Select(i => 0.1 * i)];
        double[] ySame = [.. Enumerable.Range(0, 8).Select(i => 0.2 * i)];
        double[] expected = Expected(Seed, [m3[..8], ySame]);
        Sample.Evaluate(m3.AsSpan(0, 8), ySame, m3.AsSpan(0, 8));
        AssertBits(expected, m3.AsSpan(0, 8));

        double[] m4 = [.. Enumerable.Range(0, 12).Select(i => 0.1 * i)];
        Sample.Evaluate(m4.AsSpan(8, 4), new double[4], m4.AsSpan(0, 12));
    }

    private static void CheckWrongGridCountsAndSizes()
    {
        AssertNamed<ArgumentOutOfRangeException>("countX", d => Sample.EvaluateGrid(0, 0, 1, 1, -1, 1, d));
        AssertNamed<ArgumentOutOfRangeException>("countY", d => Sample.EvaluateGrid(0, 0, 1, 1, 1, -1, d));
        AssertNamed<ArgumentOutOfRangeException>("countY", d => Sample.EvaluateGrid(0, 0, 1, 1, 0, -1, d));
        AssertNamed<ArgumentOutOfRangeException>("countX", d => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, -1, 1, 1, d));
        AssertNamed<ArgumentOutOfRangeException>("countY", d => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, 1, -1, 1, d));
        AssertNamed<ArgumentOutOfRangeException>("countZ", d => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, 1, 1, -1, d));
        AssertNamed<ArgumentOutOfRangeException>("countX", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, -1, 1, 1, 1, d));
        AssertNamed<ArgumentOutOfRangeException>("countY", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 1, -1, 1, 1, d));
        AssertNamed<ArgumentOutOfRangeException>("countZ", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 1, 1, -1, 1, d));
        AssertNamed<ArgumentOutOfRangeException>("countW", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, -1, d));
        AssertNamed<ArgumentOutOfRangeException>("countZ", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 1, 1, -1, -2, d));
        AssertNamed<ArgumentException>("destination", d => Sample.EvaluateGrid(0, 0, 1, 1, 3, 3, d));
        AssertNamed<ArgumentException>("destination", d => Sample.EvaluateGrid(0, 0, 1, 1, 65536, 65536, d));
        AssertNamed<ArgumentException>("destination", d => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, 2097152, 2097152, 2097152, d));
        AssertNamed<ArgumentException>("destination", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 65536, 65536, 65536, 65536, d));
    }

    private static void CheckEmptyAndRefusedBatchArguments()
    {
        double[] dest = Filled(8);
        Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 2147483647, 2147483647, 2147483647, 0, dest);
        AssertAllSeven(dest);
        Sample.EvaluateGrid(double.NaN, 0, 1, 1, 0, 5, dest);
        AssertAllSeven(dest);
        _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(0, 0, double.PositiveInfinity, 1, 1, 1, dest));

        double[] badX = [0.3, 0.4, 0.5, 0.6, double.NaN];
        double[] sevens = [0.7, 0.7, 0.7, 0.7, 0.7];
        for (int dimensions = 2; dimensions <= 4; dimensions++)
        {
            double[][] c = [badX, .. Enumerable.Repeat(sevens, dimensions - 1)];
            dest = Filled(8);
            _ = Assert.Throws<IndexOutOfRangeException>(() => EvaluateSpans(Sample, c, dest));
            AssertAllSeven(dest.AsSpan(4));

            double[] origin = [0.3, .. Enumerable.Repeat(0.7, dimensions - 1)];
            double[] step = new double[dimensions];
            step[0] = 7e8;
            int[] count = [5, .. Enumerable.Repeat(1, dimensions - 1)];
            dest = Filled(8);
            _ = Assert.Throws<IndexOutOfRangeException>(() => EvaluateGrid(Sample, origin, step, count, dest));
            AssertAllSeven(dest.AsSpan(4));
        }
    }

    private static void AssertNamed<TException>(string name, Action<double[]> call)
        where TException : ArgumentException
    {
        double[] destination = Filled(8);
        Assert.Equal(name, Assert.Throws<TException>(() => call(destination)).ParamName);
        AssertAllSeven(destination);
    }

    private static void AssertOverlapRefused(string name, Action<double[]> call)
    {
        double[] memory = [.. Enumerable.Range(0, 12).Select(i => 0.1 * i)];
        double[] before = [.. memory];
        Assert.Equal(name, Assert.Throws<ArgumentException>(() => call(memory)).ParamName);
        AssertBits(before, memory);
    }

    private static void AssertRefusedGrid(double[] origin, double step, int[] count)
    {
        double[] steps = [.. Enumerable.Repeat(step, origin.Length)];
        double[] values = new double[count.Aggregate(1, (a, b) => a * b)];
        _ = Assert.Throws<IndexOutOfRangeException>(() => EvaluateGrid(Sample, origin, steps, count, values));
    }

    private static double[] Filled(int length)
    {
        double[] values = new double[length];
        Array.Fill(values, 7.0);
        return values;
    }

    private static void AssertAllSeven(ReadOnlySpan<double> values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            Assert.Equal(7.0, values[i]);
        }
    }

    private static double[][] RandomSet(ref ulong state, int dimensions, int length, double size)
    {
        double[][] c = new double[dimensions][];
        for (int axis = 0; axis < dimensions; axis++)
        {
            c[axis] = Coordinates(ref state, length, size);
        }

        return c;
    }

    private static double[] Coordinates(ref ulong state, int count, double size)
    {
        double[] coordinates = new double[count];
        for (int i = 0; i < count; i++)
        {
            coordinates[i] = ((Random64.Unit(ref state) * 2) - 1) * size;
        }

        return coordinates;
    }

    // One array an axis, the first axis running fastest.
    private static double[][] GridPoints(double[] origin, double[] step, int[] count)
    {
        int length = count.Aggregate(1, (a, b) => a * b);
        double[][] c = [.. origin.Select(_ => new double[length])];
        for (int number = 0; number < length; number++)
        {
            int rest = number;
            for (int axis = 0; axis < origin.Length; axis++)
            {
                c[axis][number] = origin[axis] + (rest % count[axis] * step[axis]);
                rest /= count[axis];
            }
        }

        return c;
    }

    private static double[] Expected(long seed, double[][] c)
    {
        var noise = new Noise(seed);
        double[] expected = new double[c[0].Length];
        double[] point = new double[c.Length];
        for (int i = 0; i < expected.Length; i++)
        {
            for (int axis = 0; axis < c.Length; axis++)
            {
                point[axis] = c[axis][i];
            }

            expected[i] = expected.Length > SecondNoiseLimit ? SingleCall.Of(noise, point) : SecondNoise.Evaluate(seed, point);
        }

        return expected;
    }

    private static void EvaluateSpans(Noise noise, double[][] c, Span<double> destination)
    {
        switch (c.Length)
        {
            case 2:
                noise.Evaluate(c[0], c[1], destination);
                break;
            case 3:
                noise.Evaluate(c[0], c[1], c[2], destination);
                break;
            default:
                noise.Evaluate(c[0], c[1], c[2], c[3], destination);
                break;
        }
    }

    private static void EvaluateGrid(Noise noise, double[] origin, double[] step, int[] count, Span<double> destination)
    {
        switch (origin.Length)
        {
            case 2:
                noise.EvaluateGrid(origin[0], origin[1], step[0], step[1], count[0], count[1], destination);
                break;
            case 3:
                noise.EvaluateGrid(origin[0], origin[1], origin[2], step[0], step[1], step[2], count[0], count[1], count[2], destination);
                break;
            default:
                noise.EvaluateGrid(origin[0], origin[1], origin[2], origin[3], step[0], step[1], step[2], step[3], count[0], count[1], count[2], count[3], destination);
                break;
        }
    }

    private static void CheckPoints(double[][] c, long seed = Seed)
    {
        double[] expected = Expected(seed, c);
        double[] values = Filled(expected.Length + 3);
        EvaluateSpans(new Noise(seed), c, values);
        AssertBits(expected, values.AsSpan(0, expected.Length));
        AssertAllSeven(values.AsSpan(expected.Length));
    }

    private static void CheckGrid(double[] origin, double[] step, int[] count, long seed = Seed)
    {
        double[] expected = Expected(seed, GridPoints(origin, step, count));
        double[] values = Filled(expected.Length + 5);
        EvaluateGrid(new Noise(seed), origin, step, count, values);
        AssertBits(expected, values.AsSpan(0, expected.Length));
        AssertAllSeven(values.AsSpan(expected.Length));
    }

    private static void AssertBits(ReadOnlySpan<double> expected, ReadOnlySpan<double> actual)
    {
        for (int i = 0; i < expected.Length; i++)
        {
            if (BitConverter.DoubleToInt64Bits(expected[i]) != BitConverter.DoubleToInt64Bits(actual[i]))
            {
                Assert.Fail(string.Create(CultureInfo.InvariantCulture, $"Value {i} is {actual[i]:R}, expected {expected[i]:R}."));
            }
        }
    }
}
