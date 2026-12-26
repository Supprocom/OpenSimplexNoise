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
