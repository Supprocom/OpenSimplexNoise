using System.Globalization;
using System.Reflection;
using System.Runtime.Intrinsics;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks the calls for many points against the single calls, bit for bit.</summary>
public sealed class BatchTests
{
    private const long Seed = 1234;

    private static readonly Noise Sample = new(Seed);

    /// <summary>Coordinates that are NaN, infinite or far out of range.</summary>
    public static TheoryData<double> Refused => new(double.NaN, double.PositiveInfinity, double.NegativeInfinity, 1e12, -1e20, 3e9);

    /// <summary>Random points near and far, at every length up to 17 and in long runs.</summary>
    /// <param name="size">The coordinates lie from minus this to this.</param>
    [Theory]
    [InlineData(1.0)]
    [InlineData(100.0)]
    [InlineData(1e6)]
    [InlineData(1.85e9)]
    public void RandomPoints(double size)
    {
        ulong random = 7;
        for (int length = 0; length <= 17; length++)
        {
            Check2D(Coordinates(ref random, length, size), Coordinates(ref random, length, size));
        }

        Check2D(Coordinates(ref random, 20_000, size), Coordinates(ref random, 20_000, size));
    }

    /// <summary>Neighbouring points, which share cells.</summary>
    [Fact]
    public void NeighbouringPoints()
    {
        const int Count = 40_000;
        double[] x = new double[Count];
        double[] y = new double[Count];
        for (int i = 0; i < Count; i++)
        {
            x[i] = -3.7 + (i % 200 * 0.02);
            y[i] = -1.3 + (i / 200 * 0.03);
        }

        Check2D(x, y);
    }

    /// <summary>Points on lattice corners and on the lines where one list gives way to another.</summary>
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
                        double squish = (cellX + fx + cellY + fy) * 0.366025403784439;
                        double px = cellX + fx + squish;
                        double py = cellY + fy + squish;
                        x.AddRange([px, Math.BitIncrement(px), Math.BitDecrement(px), px + 1e-9]);
                        y.AddRange([py, py, Math.BitDecrement(py), py - 1e-9]);
                    }
                }
            }
        }

        Check2D([.. x], [.. y]);

        // The same points one to a group of equal points, so that a corner doesn't send its neighbours to the single call.
        Check2D([.. x.SelectMany(v => Enumerable.Repeat(v, 4))], [.. y.SelectMany(v => Enumerable.Repeat(v, 4))]);
    }

    /// <summary>Negative zeros.</summary>
    [Fact]
    public void NegativeZeros()
    {
        Check2D([-0.0, -0.0, 0.0, -0.0, 0.5], [-0.0, 0.0, -0.0, -0.0, -0.0]);
        CheckGrid2D(-0.0, -0.0, -0.0, -0.0, 9, 2);
    }

    /// <summary>Grids with small, large, zero and negative steps, narrow and wide.</summary>
    /// <param name="step">The step along both axes.</param>
    [Theory]
    [InlineData(0.0)]
    [InlineData(1e-9)]
    [InlineData(0.003)]
    [InlineData(0.02)]
    [InlineData(-0.02)]
    [InlineData(0.089)]
    [InlineData(0.11)]
    [InlineData(0.7)]
    [InlineData(-3.1)]
    [InlineData(1000.3)]
    public void Grids(double step)
    {
        foreach (int countX in (int[])[0, 1, 2, 3, 4, 5, 7, 17, 255, 256, 257, 700])
        {
            CheckGrid2D(-2.3, 0.9, step, step * 0.7, countX, 5);
        }

        CheckGrid2D(0.0, 0.0, step, step, 300, 70);
        CheckGrid2D(1.2e9, -1.7e9, step, -step, 130, 9);
        CheckGrid2D(5.1, -7.0, step, 1.3, 64, 40);
        CheckGrid2D(5.1, -7.0, 0.01, step, 64, 40);
        CheckGrid2D(5.1, -7.0, step, 0.01, 0, 40);
        CheckGrid2D(5.1, -7.0, step, 0.01, 40, 0);
    }

    /// <summary>A grid through lattice points.</summary>
    [Fact]
    public void GridThroughCorners()
    {
        const double squished = 1.0 + (2 * 0.366025403784439);
        CheckGrid2D(-squished, -squished, squished / 32, squished / 32, 80, 80);
        CheckGrid2D(-1.0, 0.0, 1.0 / 64, 1.0 / 64, 200, 30);
    }

    /// <summary>A refused coordinate in any lane throws as the single call does.</summary>
    /// <param name="bad">The coordinate.</param>
    [Theory]
    [MemberData(nameof(Refused))]
    public void RefusedPoints(double bad)
    {
        for (int length = 1; length <= 9; length++)
        {
            for (int place = 0; place < length; place++)
            {
                double[] x = [.. Enumerable.Range(0, length).Select(i => 0.1 * i)];
                double[] y = [.. Enumerable.Range(0, length).Select(i => 0.3 * i)];
                double[] values = new double[length];
                x[place] = bad;
                _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.Evaluate(x, y, values));
                x[place] = 0.5;
                y[place] = bad;
                _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.Evaluate(x, y, values));
            }
        }

        foreach (double step in (double[])[0.01, 0.5])
        {
            _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(bad, 0.0, step, step, 40, 3, new double[120]));
            _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(0.0, bad, step, step, 3, 3, new double[9]));
        }
    }

    /// <summary>A grid that leaves the range part of the way along a row.</summary>
    [Fact]
    public void GridLeavingTheRange()
    {
        double[] values = new double[1000];
        _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(0.0, 0.0, 1e8, 0.0, 1000, 1, values));
        _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(0.0, 0.0, double.MaxValue, 0.0, 1000, 1, values));
        Assert.Equal(Sample.Evaluate(0.0, 0.0), values[0]);
    }

    /// <summary>Wrong lengths, counts and overlaps.</summary>
    [Fact]
    public void WrongArguments()
    {
        double[] five = new double[5];
        double[] four = new double[4];
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(five, four, five));
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(five, five, four));
        double[] memory = new double[12];
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(memory.AsSpan(0, 8), memory.AsSpan(0, 8), memory.AsSpan(1, 8)));
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(memory.AsSpan(4, 8), five.Length == 0 ? memory : new double[8], memory.AsSpan(0, 8)));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => Sample.EvaluateGrid(0, 0, 1, 1, -1, 1, five));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => Sample.EvaluateGrid(0, 0, 1, 1, 1, -1, five));
        _ = Assert.Throws<ArgumentException>(() => Sample.EvaluateGrid(0, 0, 1, 1, 3, 2, five));
        _ = Assert.Throws<ArgumentException>(() => Sample.EvaluateGrid(0, 0, 1, 1, 65536, 65536, five));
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
        var noise = new Noise(123456);
        double[] values2D = new double[8];
        noise.EvaluateGrid(-2.3, 0.9, 0.1, -0.35, 4, 2, values2D);
        AssertHexBits(
            [0xBFD86D09417AA8CCUL, 0xBFD4146E8D86CE32UL, 0xBFCDF5D9A6A4D2DAUL, 0xBFC2D43D8D6C6229UL, 0x3FC78BD9CB09EA90UL, 0x3FCEEECC9AE10111UL, 0x3FD252820FAD94F6UL, 0x3FD4176DC0A46E78UL],
            values2D);

        double[] values3D = new double[16];
        noise.EvaluateGrid(-2.3, 0.9, 4.4, 0.1, -0.35, 0.7, 4, 2, 2, values3D);
        AssertHexBits(
            [0xBF8EA26896A59E68UL, 0x3F8FFD2624636830UL, 0x3FB27C0CAC877877UL, 0x3FC18A554F40AA41UL, 0xBFCBE45C2DD280D0UL, 0xBFC8A3DFDA4EE0A2UL, 0xBFBD2887145AA8DCUL, 0xBF654BF382D20B7EUL, 0x3FB5CE0F7B340B59UL, 0x3FB0E7AC6B517F50UL, 0x3FB3A5160C38B581UL, 0x3FBC59BE133F0153UL, 0x3FC5232F3A8FACB6UL, 0x3FC10E48E2A7AE0AUL, 0x3FC1F78953BB7317UL, 0x3FC739755DA30CF1UL],
            values3D);

        double[] values4D = new double[16];
        noise.EvaluateGrid(-2.3, 0.9, 4.4, -7.1, 0.1, -0.35, 0.7, 0.2, 4, 1, 2, 2, values4D);
        AssertHexBits(
            [0xBFC820EBA0B16572UL, 0xBFC8A4DADD7093F6UL, 0xBFC8E67B94CA3AE2UL, 0xBFC8A90BA54D12EBUL, 0xBFBC1A64F9E6F901UL, 0xBFB2F926B483FB90UL, 0xBFB07922F2217950UL, 0xBFB58F5E879C8F5EUL, 0x3F9FAD54E204C130UL, 0x3FA0EFEBC33C4BECUL, 0x3F9FC68F89E51ED5UL, 0x3F9BD7B218672279UL, 0x3FA7D26AA3246BC0UL, 0x3FAAF1119B451335UL, 0x3F9F888AD6AAC1DBUL, 0xBF93751E3D9A3C16UL],
            values4D);
    }

    /// <summary>Checks every wrong-argument rule, parameter name and destination guarantee.</summary>
    [Fact]
    public void WrongArgumentsAreNamed()
    {
        var failures = new List<string>();
        CheckWrongSpanArguments(failures);
        CheckWrongGridCountsAndSizes(failures);
        CheckEmptyAndRefusedBatchArguments();
        Assert.Empty(failures);
    }

    /// <summary>Eight equal points followed by a group with one lane moved to the next cell, for each lane and axis.</summary>
    [Fact]
    public void CellsThatChangeInOneLane()
    {
        var noise = new Noise(123456);
        CheckLaneVariations(noise, 2, moveCell: true);
        CheckLaneVariations(noise, 3, moveCell: true);
        CheckLaneVariations(noise, 4, moveCell: true);
    }

    /// <summary>Eight equal points followed by a group with one lane staying in its cell but changing its list.</summary>
    [Fact]
    public void CellsOfOneGroupWithAnotherList()
    {
        var noise = new Noise(123456);
        CheckLaneVariations(noise, 2, moveCell: false);
        CheckLaneVariations(noise, 3, moveCell: false);
        CheckLaneVariations(noise, 4, moveCell: false);
    }

    private static void CheckLaneVariations(Noise noise, int dimensions, bool moveCell)
    {
        const int Count = 4096;
        const int Block = 16;
        double squish = dimensions switch
        {
            2 => 0.366025403784439,
            3 => 1.0 / 3.0,
            _ => 0.309016994374947,
        };
        double stretch = dimensions switch
        {
            2 => -0.211324865405187,
            3 => -1.0 / 6.0,
            _ => -0.138196601125011,
        };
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

        CheckWithNoise(noise, dimensions, coords);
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

    private static void CheckWithNoise(Noise noise, int dimensions, double[][] coords)
    {
        int length = coords[0].Length;
        double[] expected = new double[length];
        double[] actual = new double[length];
        for (int i = 0; i < length; i++)
        {
            expected[i] = dimensions switch
            {
                2 => noise.Evaluate(coords[0][i], coords[1][i]),
                3 => noise.Evaluate(coords[0][i], coords[1][i], coords[2][i]),
                _ => noise.Evaluate(coords[0][i], coords[1][i], coords[2][i], coords[3][i]),
            };
        }

        if (dimensions == 2)
        {
            noise.Evaluate(coords[0], coords[1], actual);
        }
        else if (dimensions == 3)
        {
            noise.Evaluate(coords[0], coords[1], coords[2], actual);
        }
        else
        {
            noise.Evaluate(coords[0], coords[1], coords[2], coords[3], actual);
        }

        AssertBits(expected, actual);
    }

    private static void AssertPinnedPoint(Noise noise, double[] point, ulong expected)
    {
        double[] filler = [0.3, 0.7, 1.9, 2.3];
        for (int length = 1; length <= 9; length++)
        {
            for (int place = 0; place < length; place++)
            {
                double[][] coords = new double[point.Length][];
                for (int axis = 0; axis < point.Length; axis++)
                {
                    coords[axis] = new double[length];
                    Array.Fill(coords[axis], filler[axis]);
                    coords[axis][place] = point[axis];
                }

                double[] destination = new double[length];
                if (point.Length == 2)
                {
                    noise.Evaluate(coords[0], coords[1], destination);
                }
                else if (point.Length == 3)
                {
                    noise.Evaluate(coords[0], coords[1], coords[2], destination);
                }
                else
                {
                    noise.Evaluate(coords[0], coords[1], coords[2], coords[3], destination);
                }

                ulong actual = BitConverter.DoubleToUInt64Bits(destination[place]);
                Assert.True(actual == expected, string.Create(CultureInfo.InvariantCulture, $"dim={point.Length} len={length} place={place}: expected {expected:X16}, got {actual:X16}."));
            }
        }
    }

    private static void AssertHexBits(ulong[] expected, ReadOnlySpan<double> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            ulong bits = BitConverter.DoubleToUInt64Bits(actual[i]);
            Assert.True(bits == expected[i], string.Create(CultureInfo.InvariantCulture, $"index={i}: expected {expected[i]:X16}, got {bits:X16}."));
        }
    }

    private static void CheckWrongSpanArguments(List<string> failures)
    {
        ExpectArg(failures, "spans 2D y=4", "y", d => Sample.Evaluate(new double[5], new double[4], d));
        ExpectArg(failures, "spans 2D y=6", "y", d => Sample.Evaluate(new double[5], new double[6], d));
        ExpectArg(failures, "spans 3D z shorter", "z", d => Sample.Evaluate(new double[5], new double[5], new double[4], d));
        ExpectArg(failures, "spans 4D w shorter", "w", d => Sample.Evaluate(new double[5], new double[5], new double[5], new double[4], d));
        ExpectArg(failures, "spans 2D dest=4", "destination", d => Sample.Evaluate(new double[5], new double[5], d.AsSpan(0, 4)));
        ExpectArg(failures, "spans 2D dest=3 y=4", "destination", d => Sample.Evaluate(new double[5], new double[4], d.AsSpan(0, 3)));

        double[] dest = Filled(8);
        Sample.Evaluate([0.1, 0.2, 0.3, 0.4], [0.5, 0.6, 0.7, 0.8], dest);
        AssertAllSeven(dest.AsSpan(4));
        Sample.Evaluate([], [], []);
        Sample.Evaluate([], [], [], []);
        Sample.Evaluate([], [], [], [], []);

        double[] m1 = [.. Enumerable.Range(0, 12).Select(i => 0.1 * i)];
        double[] m1Copy = [.. m1];
        ExpectArgPreserve(failures, "overlap x", "x", m1, m1Copy, () => Sample.Evaluate(m1.AsSpan(0, 8), new double[8], m1.AsSpan(1, 8)));

        double[] m2 = [.. Enumerable.Range(0, 12).Select(i => 0.1 * i)];
        double[] m2Copy = [.. m2];
        ExpectArgPreserve(failures, "overlap y", "y", m2, m2Copy, () => Sample.Evaluate(new double[8], m2.AsSpan(1, 9)[..8], m2.AsSpan(0, 8)));

        double[] m3 = [.. Enumerable.Range(0, 12).Select(i => 0.1 * i)];
        double[] ySame = [.. Enumerable.Range(0, 8).Select(i => 0.2 * i)];
        double[] expected = new double[8];
        Sample.Evaluate(m3.AsSpan(0, 8), ySame, expected);
        Sample.Evaluate(m3.AsSpan(0, 8), ySame, m3.AsSpan(0, 8));
        AssertBits(expected, m3.AsSpan(0, 8));

        double[] m4 = [.. Enumerable.Range(0, 12).Select(i => 0.1 * i)];
        Sample.Evaluate(m4.AsSpan(8, 4), new double[4], m4.AsSpan(0, 12));
    }

    private static void ExpectArg(List<string> failures, string label, string expectedParam, Action<double[]> call)
    {
        double[] target = Filled(8);
        try
        {
            call(target);
            failures.Add($"{label}: expected ArgumentException({expectedParam}), got none.");
        }
        catch (ArgumentException ex)
        {
            if (!string.Equals(ex.ParamName, expectedParam, StringComparison.Ordinal))
            {
                failures.Add($"{label}: expected param '{expectedParam}', got '{ex.ParamName}'.");
            }
        }

        AssertAllSeven(target);
    }

    private static void ExpectArgPreserve(List<string> failures, string label, string expectedParam, double[] memory, double[] before, Action call)
    {
        try
        {
            call();
            failures.Add($"{label}: expected ArgumentException({expectedParam}), got none.");
        }
        catch (ArgumentException ex)
        {
            if (!string.Equals(ex.ParamName, expectedParam, StringComparison.Ordinal))
            {
                failures.Add($"{label}: expected param '{expectedParam}', got '{ex.ParamName}'.");
            }
        }

        AssertBits(before, memory);
    }

    private static void CheckWrongGridCountsAndSizes(List<string> failures)
    {
        ExpectOutOfRange("grid 2D countX=-1", "countX", d => Sample.EvaluateGrid(0, 0, 1, 1, -1, 1, d));
        ExpectOutOfRange("grid 2D countY=-1", "countY", d => Sample.EvaluateGrid(0, 0, 1, 1, 1, -1, d));
        ExpectOutOfRange("grid 2D countX=0 countY=-1", "countY", d => Sample.EvaluateGrid(0, 0, 1, 1, 0, -1, d));
        ExpectOutOfRange("grid 3D countX=-1", "countX", d => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, -1, 1, 1, d));
        ExpectOutOfRange("grid 3D countY=-1", "countY", d => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, 1, -1, 1, d));
        ExpectOutOfRange("grid 3D countZ=-1", "countZ", d => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, 1, 1, -1, d));
        ExpectOutOfRange("grid 4D countX=-1", "countX", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, -1, 1, 1, 1, d));
        ExpectOutOfRange("grid 4D countY=-1", "countY", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 1, -1, 1, 1, d));
        ExpectOutOfRange("grid 4D countZ=-1", "countZ", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 1, 1, -1, 1, d));
        ExpectOutOfRange("grid 4D countW=-1", "countW", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, -1, d));
        ExpectOutOfRange("grid 4D countZ=-1 countW=-2", "countZ", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 1, 1, -1, -2, d));
        ExpectDest("grid 2D (3,3)", d => Sample.EvaluateGrid(0, 0, 1, 1, 3, 3, d));
        ExpectDest("grid 2D (65536,65536)", d => Sample.EvaluateGrid(0, 0, 1, 1, 65536, 65536, d));
        ExpectDest("grid 3D (2097152^3)", d => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, 2097152, 2097152, 2097152, d));
        ExpectDest("grid 4D (65536^4)", d => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 65536, 65536, 65536, 65536, d));

        void ExpectOutOfRange(string label, string expectedParam, Action<double[]> call)
        {
            double[] dest = Filled(8);
            try
            {
                call(dest);
                failures.Add($"{label}: expected ArgumentOutOfRangeException({expectedParam}), got none.");
            }
            catch (ArgumentOutOfRangeException ex)
            {
                if (!string.Equals(ex.ParamName, expectedParam, StringComparison.Ordinal))
                {
                    failures.Add($"{label}: expected param '{expectedParam}', got '{ex.ParamName}'.");
                }
            }

            AssertAllSeven(dest);
        }

        void ExpectDest(string label, Action<double[]> call)
        {
            double[] dest = Filled(8);
            try
            {
                call(dest);
                failures.Add($"{label}: expected ArgumentException(destination), got none.");
            }
            catch (ArgumentException ex)
            {
                if (!string.Equals(ex.ParamName, "destination", StringComparison.Ordinal))
                {
                    failures.Add($"{label}: expected param 'destination', got '{ex.ParamName}'.");
                }
            }

            AssertAllSeven(dest);
        }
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
        dest = Filled(8);
        _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.Evaluate(badX, sevens, dest));
        AssertAllSeven(dest.AsSpan(4));
        dest = Filled(8);
        _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.Evaluate(badX, sevens, sevens, dest));
        AssertAllSeven(dest.AsSpan(4));
        dest = Filled(8);
        _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.Evaluate(badX, sevens, sevens, sevens, dest));
        AssertAllSeven(dest.AsSpan(4));

        dest = Filled(8);
        _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(0.3, 0.7, 7e8, 0, 5, 1, dest));
        AssertAllSeven(dest.AsSpan(4));
        dest = Filled(8);
        _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(0.3, 0.7, 0.7, 7e8, 0, 0, 5, 1, 1, dest));
        AssertAllSeven(dest.AsSpan(4));
        dest = Filled(8);
        _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(0.3, 0.7, 0.7, 0.7, 7e8, 0, 0, 0, 5, 1, 1, 1, dest));
        AssertAllSeven(dest.AsSpan(4));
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

    /// <summary>The destination may be a coordinate span itself.</summary>
    [Fact]
    public void DestinationMayBeACoordinateSpan()
    {
        ulong random = 3;
        foreach (int length in (int[])[3, 8, 101])
        {
            double[] x = Coordinates(ref random, length, 10);
            double[] y = Coordinates(ref random, length, 10);
            double[] expected = [.. x.Zip(y, Sample.Evaluate)];
            double[] same = [.. x];
            Sample.Evaluate(same, y, same);
            AssertBits(expected, same);
            same = [.. y];
            Sample.Evaluate(x, same, same);
            AssertBits(expected, same);
        }
    }

    /// <summary>No managed memory is taken, on a thread that has not evaluated before.</summary>
    [Fact]
    public void NoManagedBytes()
    {
        double[] x = Coordinates(5, 1001, 30);
        double[] y = Coordinates(6, 1001, 30);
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

    /// <summary>Random points in 3D and 4D, near and far, at every length up to 9 and in long runs.</summary>
    /// <param name="size">The coordinates lie from minus this to this.</param>
    [Theory]
    [InlineData(1.0)]
    [InlineData(100.0)]
    [InlineData(1e6)]
    [InlineData(1.2e9)]
    public void RandomPoints3DAnd4D(double size)
    {
        ulong random = 11;
        for (int length = 0; length <= 9; length++)
        {
            Check(3, [.. Enumerable.Range(0, 3).Select(_ => Coordinates(ref random, length, size))]);
            Check(4, [.. Enumerable.Range(0, 4).Select(_ => Coordinates(ref random, length, size))]);
        }

        Check(3, [.. Enumerable.Range(0, 3).Select(_ => Coordinates(ref random, 30_000, size))]);
        Check(4, [.. Enumerable.Range(0, 4).Select(_ => Coordinates(ref random, 30_000, size))]);
    }

    /// <summary>Neighbouring points in 3D and 4D, which share cells and boxes.</summary>
    [Fact]
    public void NeighbouringPoints3DAnd4D()
    {
        const int Count = 40_000;
        double[] Line(int divide, int modulo, double step)
        {
            return [.. Enumerable.Range(0, Count).Select(i => -1.7 + (i / divide % modulo * step))];
        }

        Check(3, [Line(1, 40, 0.021), Line(40, 40, 0.03), Line(1600, 100, 0.07)]);
        Check(4, [Line(1, 20, 0.021), Line(20, 20, 0.03), Line(400, 10, 0.07), Line(4000, 100, 0.11)]);
    }

    /// <summary>Lattice points and negative zeros in 3D and 4D.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void CornersAndZeros(int dimensions)
    {
        double squish = dimensions == 3 ? 1.0 / 3.0 : 0.309016994374947;
        double[] parts = [-0.0, 0.0, 0.25, 0.5, 0.75, 1.0];
        List<double[]> points = [];
        for (int number = 0; number < Math.Pow(parts.Length, dimensions); number++)
        {
            double[] lattice = [.. Enumerable.Range(0, dimensions).Select(axis => parts[number / (int)Math.Pow(parts.Length, axis) % parts.Length])];
            double[] point = [.. lattice.Select(v => v + (lattice.Sum() * squish))];
            points.Add(lattice);
            for (int lane = 0; lane < 4; lane++)
            {
                points.Add(point);
            }

            points.Add([.. point.Select(Math.BitDecrement)]);
        }

        Check(dimensions, [.. Enumerable.Range(0, dimensions).Select(axis => points.Select(point => point[axis]).ToArray())]);
    }

    /// <summary>3D and 4D grids with small, large, zero and negative steps.</summary>
    /// <param name="step">The step along the axes.</param>
    [Theory]
    [InlineData(0.0)]
    [InlineData(1e-9)]
    [InlineData(0.02)]
    [InlineData(-0.05)]
    [InlineData(0.089)]
    [InlineData(0.11)]
    [InlineData(-3.1)]
    public void Grids3DAnd4D(double step)
    {
        foreach (int countX in (int[])[0, 1, 3, 4, 5, 17, 600])
        {
            CheckGrid([-2.3, 0.9, 4.4], [step, step * 0.7, step * 1.3], [countX, 3, 2]);
            CheckGrid([-2.3, 0.9, 4.4, -7.1], [step, step * 0.7, step * 1.3, 0.4], [countX, 3, 2, 2]);
        }

        CheckGrid([0.0, 0.0, 0.0], [step, step, step], [40, 30, 20]);
        CheckGrid([1.1e9, -1.2e9, 7.0], [step, -step, step], [130, 5, 3]);
        CheckGrid([0.0, 0.0, 0.0, 0.0], [step, step, step, step], [24, 12, 8, 6]);
        CheckGrid([0.9e9, -1.0e9, 7.0, 0.5], [step, -step, step, step], [70, 3, 3, 2]);
        CheckGrid([0.0, 0.0, 0.0], [step, step, step], [5, 0, 5]);
        CheckGrid([0.0, 0.0, 0.0, 0.0], [step, step, step, step], [5, 5, 5, 0]);
    }

    /// <summary>A refused coordinate in any lane of a 3D or 4D call throws as the single call does.</summary>
    /// <param name="bad">The coordinate.</param>
    [Theory]
    [MemberData(nameof(Refused))]
    public void RefusedPoints3DAnd4D(double bad)
    {
        for (int place = 0; place < 7; place++)
        {
            for (int axis = 0; axis < 4; axis++)
            {
                double[][] c = [.. Enumerable.Range(0, 4).Select(a => Enumerable.Range(0, 7).Select(i => 0.1 * (i + a)).ToArray())];
                c[axis][place] = bad;
                if (axis < 3)
                {
                    _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.Evaluate(c[0], c[1], c[2], new double[7]));
                }

                _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.Evaluate(c[0], c[1], c[2], c[3], new double[7]));
            }
        }

        foreach (double step in (double[])[0.01, 0.5])
        {
            _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(bad, 0, 0, step, step, step, 40, 3, 2, new double[240]));
            _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(0, 0, bad, step, step, step, 3, 3, 3, new double[27]));
            _ = Assert.Throws<IndexOutOfRangeException>(() => Sample.EvaluateGrid(0, 0, 0, bad, step, step, step, step, 40, 2, 2, 2, new double[320]));
        }
    }

    /// <summary>Wrong lengths and counts of the 3D and 4D calls.</summary>
    [Fact]
    public void WrongArguments3DAnd4D()
    {
        double[] five = new double[5];
        double[] four = new double[4];
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(five, five, four, five));
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(five, five, five, four));
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(five, five, five, four, five));
        double[] memory = new double[12];
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(new double[8], new double[8], memory.AsSpan(0, 8), memory.AsSpan(1, 8)));
        _ = Assert.Throws<ArgumentException>(() => Sample.Evaluate(new double[8], new double[8], new double[8], memory.AsSpan(1, 8), memory.AsSpan(0, 8)));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, 0, 1, -1, five));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, -1, five));
        _ = Assert.Throws<ArgumentException>(() => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, 3, 2, 1, five));
        _ = Assert.Throws<ArgumentException>(() => Sample.EvaluateGrid(0, 0, 0, 1, 1, 1, int.MaxValue, int.MaxValue, int.MaxValue, five));
        _ = Assert.Throws<ArgumentException>(() => Sample.EvaluateGrid(0, 0, 0, 0, 1, 1, 1, 1, 65536, 65536, 65536, 65536, five));
    }

    /// <summary>The gradients worked out from a hash state are those that the single call reads from its table.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void GradientsFromStates(int dimensions)
    {
        int count = dimensions == 3 ? 24 : 64;
        MethodInfo method = typeof(Noise).GetMethod(dimensions == 3 ? "Gradient3D" : "Gradient4D", BindingFlags.NonPublic | BindingFlags.Static)!;
        double[] table = Table(dimensions);
        List<uint> states = [0, uint.MaxValue];
        for (int number = 1; number < count; number++)
        {
            // The first state of a number, and the last of the one before it, with the bits that no number depends on.
            uint first = (uint)(((((long)number << 24) + count - 1) / count) << 8);
            states.AddRange([first - 1, first, first + 255]);
        }

        foreach (uint state in states)
        {
            object?[] arguments = [Vector256.Create(state | 0xABCD_0000_0000_0000UL), .. new object?[dimensions]];
            _ = method.Invoke(null, arguments);
            int number = (int)(((state >> 8) * (ulong)count) >> 24);
            for (int axis = 0; axis < dimensions; axis++)
            {
                Assert.Equal(table[(number * dimensions) + axis], ((Vector256<double>)arguments[axis + 1]!)[0]);
            }
        }
    }

    /// <summary>3D and 4D grids whose rows share the same cells across consecutive slices.</summary>
    [Fact]
    public void RowsThatShareACell()
    {
        var noise = new Noise(123456);
        CheckSeededGrid(noise, [0.1, 0.1, 0.1], [0.05, 0.001, 0.001], [16, 40, 40]);
        CheckSeededGrid(noise, [0.1, 0.1, 0.1, 0.1], [0.05, 0.001, 0.001, 0.001], [16, 12, 12, 12]);
    }

    /// <summary>3D and 4D grids where every row jumps into a different cell.</summary>
    [Fact]
    public void RowsThatJump()
    {
        var noise = new Noise(123456);
        CheckSeededGrid(noise, [0.1, 0.1, 0.1], [0.05, 1.7, -2.9], [16, 40, 40]);
        CheckSeededGrid(noise, [0.1, 0.1, 0.1, 0.1], [0.05, 1.7, -2.9, 1.3], [16, 12, 12, 12]);
    }

    /// <summary>Alternating grids with different seeds never leak cached gradients between calls.</summary>
    [Fact]
    public void TwoGridsInTurn()
    {
        var first = new Noise(123456);
        var second = new Noise(1);
        double[] first3D = EvaluateSeededGrid(first, [0.1, 0.1, 0.1], [0.05, 1.7, -2.9], [16, 40, 40]);
        double[] second3D = EvaluateSeededGrid(second, [0.1, 0.1, 0.1], [0.05, 1.7, -2.9], [16, 40, 40]);
        double[] first4D = EvaluateSeededGrid(first, [0.1, 0.1, 0.1, 0.1], [0.05, 1.7, -2.9, 1.3], [16, 12, 12, 12]);
        double[] second4D = EvaluateSeededGrid(second, [0.1, 0.1, 0.1, 0.1], [0.05, 1.7, -2.9, 1.3], [16, 12, 12, 12]);
        double[] buffer3D = new double[first3D.Length];
        double[] buffer4D = new double[first4D.Length];

        for (int turn = 0; turn < 20; turn++)
        {
            first.EvaluateGrid(0.1, 0.1, 0.1, 0.05, 1.7, -2.9, 16, 40, 40, buffer3D);
            AssertBits(first3D, buffer3D);
            second.EvaluateGrid(0.1, 0.1, 0.1, 0.05, 1.7, -2.9, 16, 40, 40, buffer3D);
            AssertBits(second3D, buffer3D);
            first.EvaluateGrid(0.1, 0.1, 0.1, 0.1, 0.05, 1.7, -2.9, 1.3, 16, 12, 12, 12, buffer4D);
            AssertBits(first4D, buffer4D);
            second.EvaluateGrid(0.1, 0.1, 0.1, 0.1, 0.05, 1.7, -2.9, 1.3, 16, 12, 12, 12, buffer4D);
            AssertBits(second4D, buffer4D);
        }
    }

    private static void CheckSeededGrid(Noise noise, double[] origin, double[] step, int[] count)
    {
        int length = count.Aggregate(1, (a, b) => a * b);
        double[] expected = new double[length];
        for (int number = 0; number < length; number++)
        {
            double[] p = new double[origin.Length];
            int rest = number;
            for (int axis = 0; axis < origin.Length; axis++)
            {
                p[axis] = origin[axis] + (rest % count[axis] * step[axis]);
                rest /= count[axis];
            }

            expected[number] = p.Length == 3 ? noise.Evaluate(p[0], p[1], p[2]) : noise.Evaluate(p[0], p[1], p[2], p[3]);
        }

        double[] actual = EvaluateSeededGrid(noise, origin, step, count);
        AssertBits(expected, actual);
    }

    private static double[] EvaluateSeededGrid(Noise noise, double[] origin, double[] step, int[] count)
    {
        int length = count.Aggregate(1, (a, b) => a * b);
        double[] values = new double[length];
        if (origin.Length == 3)
        {
            noise.EvaluateGrid(origin[0], origin[1], origin[2], step[0], step[1], step[2], count[0], count[1], count[2], values);
        }
        else
        {
            noise.EvaluateGrid(origin[0], origin[1], origin[2], origin[3], step[0], step[1], step[2], step[3], count[0], count[1], count[2], count[3], values);
        }

        return values;
    }

    private static double[] Table(int dimensions)
    {
        // Gradients3D and Gradients4D as the definition orders them: number by number, the signs from the bits above the
        // axis, and the larger component along the axis that the number names.
        int count = dimensions == 3 ? 24 : 64;
        double[] table = new double[count * dimensions];
        for (int number = 0; number < count; number++)
        {
            for (int axis = 0; axis < dimensions; axis++)
            {
                bool named = number % dimensions == axis;
                double along = dimensions == 3 ? 11.0 : 3.0;
                double across = dimensions == 3 ? 4.0 : 1.0;
                double size = named ? along : across;

                // 3D: the signs of x, y and z are minus, plus and plus in the first group of three, and each bit of the
                // group's number flips one. 4D: each bit above the lower two makes one axis negative.
                bool negative = dimensions == 3
                    ? (((number / 3) >> axis) & 1) == (axis == 0 ? 0 : 1)
                    : ((number >> (axis + 2)) & 1) == 1;
                table[(number * dimensions) + axis] = negative ? -size : size;
            }
        }

        return table;
    }

    private static void Check(int dimensions, double[][] c)
    {
        int length = c[0].Length;
        double[] expected = new double[length];
        for (int i = 0; i < length; i++)
        {
            expected[i] = dimensions == 3 ? Sample.Evaluate(c[0][i], c[1][i], c[2][i]) : Sample.Evaluate(c[0][i], c[1][i], c[2][i], c[3][i]);
        }

        double[] values = new double[length + 3];
        Array.Fill(values, 7.0);
        if (dimensions == 3)
        {
            Sample.Evaluate(c[0], c[1], c[2], values);
        }
        else
        {
            Sample.Evaluate(c[0], c[1], c[2], c[3], values);
        }

        AssertBits(expected, values.AsSpan(0, length));
        Assert.All(values.Skip(length), v => Assert.Equal(7.0, v));
    }

    private static void CheckGrid(double[] origin, double[] step, int[] count)
    {
        int length = count.Aggregate(1, (a, b) => a * b);
        double[] expected = new double[length];
        for (int number = 0; number < length; number++)
        {
            double[] p = new double[origin.Length];
            int rest = number;
            for (int axis = 0; axis < origin.Length; axis++)
            {
                p[axis] = origin[axis] + (rest % count[axis] * step[axis]);
                rest /= count[axis];
            }

            expected[number] = p.Length == 3 ? Sample.Evaluate(p[0], p[1], p[2]) : Sample.Evaluate(p[0], p[1], p[2], p[3]);
        }

        double[] values = new double[length + 5];
        Array.Fill(values, 7.0);
        if (origin.Length == 3)
        {
            Sample.EvaluateGrid(origin[0], origin[1], origin[2], step[0], step[1], step[2], count[0], count[1], count[2], values);
        }
        else
        {
            Sample.EvaluateGrid(origin[0], origin[1], origin[2], origin[3], step[0], step[1], step[2], step[3], count[0], count[1], count[2], count[3], values);
        }

        AssertBits(expected, values.AsSpan(0, length));
        Assert.All(values.Skip(length), v => Assert.Equal(7.0, v));
    }

    private static double[] Coordinates(ulong seed, int count, double size)
    {
        return Coordinates(ref seed, count, size);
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

    private static void Check2D(double[] x, double[] y)
    {
        double[] expected = [.. x.Zip(y, Sample.Evaluate)];
        double[] values = new double[x.Length + 3];
        Array.Fill(values, 7.0);
        Sample.Evaluate(x, y, values);
        AssertBits(expected, values.AsSpan(0, x.Length));
        Assert.All(values.Skip(x.Length), v => Assert.Equal(7.0, v));
    }

    private static void CheckGrid2D(double x, double y, double stepX, double stepY, int countX, int countY)
    {
        double[] expected = new double[countX * countY];
        for (int j = 0; j < countY; j++)
        {
            for (int i = 0; i < countX; i++)
            {
                expected[i + (countX * j)] = Sample.Evaluate(x + (i * stepX), y + (j * stepY));
            }
        }

        double[] values = new double[expected.Length + 5];
        Array.Fill(values, 7.0);
        Sample.EvaluateGrid(x, y, stepX, stepY, countX, countY, values);
        AssertBits(expected, values.AsSpan(0, expected.Length));
        Assert.All(values.Skip(expected.Length), v => Assert.Equal(7.0, v));
    }

    private static void AssertBits(ReadOnlySpan<double> expected, ReadOnlySpan<double> actual)
    {
        for (int i = 0; i < expected.Length; i++)
        {
            if (BitConverter.DoubleToInt64Bits(expected[i]) != BitConverter.DoubleToInt64Bits(actual[i]))
            {
                Assert.Fail(string.Create(CultureInfo.InvariantCulture, $"Value {i} is {actual[i]:R} and the single call gives {expected[i]:R}."));
            }
        }
    }
}
