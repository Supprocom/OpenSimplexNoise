using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using SecondImplementation;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Compares every output bit with a second implementation, written separately from the library's code.</summary>
/// <remarks>Second/SecondNoise.cs is compiled into this test project only.</remarks>
public sealed class SecondImplementationTests
{
    private const int SeedCount = 50;
    private const int PointsPerSeed = 1_200;
    private const double Stretch2D = -0.211324865405187;
    private const double Squish2D = 0.366025403784439;
    private const double Stretch3D = -1.0 / 6.0;
    private const double Squish3D = 1.0 / 3.0;

    private static readonly double[] SpecialValues =
    [
        0.0, -0.0, double.Epsilon, -double.Epsilon, 0.5, -1.0, 1e-17, 1e9, 2_147_483_648.0, -3e9, 1e19, 1e300,
        double.MaxValue, double.NaN, double.PositiveInfinity, double.NegativeInfinity,
    ];

    /// <summary>The second implementation's decimal and hex constants agree.</summary>
    [Fact]
    public void SecondImplementationConstantsAgree()
    {
        SecondNoise.AssertConstants();
    }

    /// <summary>Compares random points of every size, grids, cell borders and points out of range.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void OutputBitsMatch(int dimensions)
    {
        ulong state = 0x9E3779B97F4A7C15;
        double[] point = new double[dimensions];

        for (int index = 0; index < SeedCount; index++)
        {
            var both = new Both(unchecked((long)Random64.Next(ref state)));

            for (int sample = 0; sample < PointsPerSeed; sample++)
            {
                FillPoint(point, sample % 12, ref state);
                AssertSame(both, point);
            }
        }
    }

    /// <summary>Compares every combination of zeros, extremes and values that are not finite.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void SpecialValuesMatch(int dimensions)
    {
        var both = new Both(123456);
        double[] point = new double[dimensions];
        int combinations = (int)Math.Pow(SpecialValues.Length, dimensions);

        for (int code = 0; code < combinations; code++)
        {
            int rest = code;
            for (int axis = 0; axis < dimensions; axis++)
            {
                point[axis] = SpecialValues[rest % SpecialValues.Length];
                rest /= SpecialValues.Length;
            }

            AssertSame(both, point);
        }
    }

    /// <summary>
    /// Compares 2D points placed where the list of lattice points changes: on and beside lattice points, triangle
    /// edges, the lines where two edges are equally near, the border of the corner zones and the reach limit of the
    /// point across an edge, near the origin and far from it, with both signs.
    /// </summary>
    [Fact]
    public void TwoDimensionalListBordersMatch()
    {
        var both = new Both(123456);
        double[] far = [0.0, -1.0, 1_850_000_000.25, -1_850_000_000.25];

        foreach (double x in far)
        {
            foreach (double y in far)
            {
                double stretch = (x + y) * Stretch2D;
                AssertCell(both, Math.Floor(x + stretch), Math.Floor(y + stretch));
            }
        }
    }

    /// <summary>
    /// Compares 2D points whose value is zero, the origin under the seeds that make its neighbours' terms cancel, and the
    /// smallest numbers beside the origin, where a term is all but zero.
    /// </summary>
    [Fact]
    public void TwoDimensionalZeroValuesMatch()
    {
        double[] point = new double[2];
        int zeros = 0;

        for (long seed = 0; seed < 20_000; seed++)
        {
            point[0] = 0;
            point[1] = 0;
            if (SecondNoise.Evaluate(seed, point) == 0.0)
            {
                zeros++;
                AssertSame(new Both(seed), point);
            }
        }

        Assert.NotEqual(0, zeros);

        var both = new Both(123456);
        for (int i = -40; i <= 40; i++)
        {
            for (int j = -40; j <= 40; j++)
            {
                point[0] = i * double.Epsilon;
                point[1] = j * double.Epsilon;
                AssertSame(both, point);
            }
        }
    }

    /// <summary>
    /// Compares 1,000,000 3D points clustered along the planes where one fraction equals m - q, so a reversed comparison
    /// picks the wrong list.
    /// </summary>
    [Fact]
    [SuppressMessage("Security", "CA5394", Justification = "Deterministic seeded test data required by the test specification.")]
    public void ThreeDimensionalListBordersMatch()
    {
        const long Seed = 123456;
        const int PointCount = 1_000_000;
        var random = new Random(1);
        var noise = new OpenSimplexNoise(Seed);
        double[] fractions = [0.0, 0.25, 1.0 / 3.0, 0.5, 2.0 / 3.0, 0.75];
        double[] point = new double[3];
        int nearBorder = 0;

        for (int index = 0; index < PointCount; index++)
        {
            int c0 = random.Next(-100, 101);
            int c1 = random.Next(-100, 101);
            int c2 = random.Next(-100, 101);
            double f0 = fractions[random.Next(fractions.Length)];
            double f1 = fractions[random.Next(fractions.Length)];
            double f2 = fractions[random.Next(fractions.Length)];
            double s = c0 + f0 + c1 + f1 + c2 + f2;
            point[0] = Beside(c0 + f0 + (s * Squish3D), random.Next(-1, 2));
            point[1] = Beside(c1 + f1 + (s * Squish3D), random.Next(-1, 2));
            point[2] = Beside(c2 + f2 + (s * Squish3D), random.Next(-1, 2));

            if (IsNearThreeDimensionalBorder(point))
            {
                nearBorder++;
            }

            ulong actual = BitConverter.DoubleToUInt64Bits(noise.Evaluate(point[0], point[1], point[2]));
            ulong expected = BitConverter.DoubleToUInt64Bits(SecondNoise.Evaluate(Seed, point));
            if (actual != expected)
            {
                Assert.Fail(string.Create(CultureInfo.InvariantCulture, $"Point {index} ({point[0]:R}, {point[1]:R}, {point[2]:R}): expected 0x{expected:X16}, got 0x{actual:X16}."));
            }
        }

        Assert.True(nearBorder >= 200_000, string.Create(CultureInfo.InvariantCulture, $"Expected at least 200,000 points near a list border, found {nearBorder}."));
    }

    /// <summary>
    /// Alternates between two lists inside the same 3D cell so cached gradients must be matched on the list as well as
    /// the cell and seed.
    /// </summary>
    [Fact]
    public void OneCellTwoLists3D()
    {
        const long Seed = 123456;
        double[] first = CellPoint3D(3, -5, 7, 0.1, 0.2, 0.3);
        double[] second = CellPoint3D(3, -5, 7, 0.9, 0.8, 0.7);
        ulong expectedFirst = BitConverter.DoubleToUInt64Bits(SecondNoise.Evaluate(Seed, first));
        ulong expectedSecond = BitConverter.DoubleToUInt64Bits(SecondNoise.Evaluate(Seed, second));
        var noise = new OpenSimplexNoise(Seed);

        for (int round = 0; round < 1_000; round++)
        {
            Assert.Equal(expectedFirst, BitConverter.DoubleToUInt64Bits(noise.Evaluate(first[0], first[1], first[2])));
            Assert.Equal(expectedSecond, BitConverter.DoubleToUInt64Bits(noise.Evaluate(second[0], second[1], second[2])));
        }
    }

    private static bool IsNearThreeDimensionalBorder(double[] point)
    {
        double stretch = (point[0] + point[1] + point[2]) * Stretch3D;
        double r0 = point[0] + stretch - Math.Floor(point[0] + stretch);
        double r1 = point[1] + stretch - Math.Floor(point[1] + stretch);
        double r2 = point[2] + stretch - Math.Floor(point[2] + stretch);
        double q = r0 + r1 + r2;
        double f3 = Math.Floor(q) + 1.0 - q;
        return Math.Abs(r0 - f3) <= 1e-12 || Math.Abs(r1 - f3) <= 1e-12 || Math.Abs(r2 - f3) <= 1e-12;
    }

    private static double[] CellPoint3D(int c0, int c1, int c2, double f0, double f1, double f2)
    {
        double s = c0 + f0 + c1 + f1 + c2 + f2;
        return
        [
            c0 + f0 + (s * Squish3D),
            c1 + f1 + (s * Squish3D),
            c2 + f2 + (s * Squish3D),
        ];
    }

    /// <summary>
    /// Compares 4D points near the borders where the fraction order changes, checking that the library matches the second
    /// implementation bit for bit and that at least 150,000 points lie within 1e-12 of the added fraction.
    /// </summary>
    [Fact]
    public void FourDimensionalListBordersMatch()
    {
        const double Stretch4D = -0.138196601125011;
        const double Squish4D = 0.309016994374947;
        const long Seed = 123456;
        const int Count = 1_000_000;
        double[] choices = [0.0, 0.25, 1.0 / 3.0, 0.5, 2.0 / 3.0, 0.75];
        ulong state = 1;
        var noise = new OpenSimplexNoise(Seed);
        double[] point = new double[4];
        int nearBorder = 0;

        for (int i = 0; i < Count; i++)
        {
            double s = 0.0;
            for (int a = 0; a < 4; a++)
            {
                int cell = (int)((Random64.Next(ref state) >> 33) % 201) - 100;
                double fraction = choices[(int)((Random64.Next(ref state) >> 33) % (ulong)choices.Length)];
                double value = cell + fraction;
                point[a] = value;
                s += value;
            }

            double squish = s * Squish4D;
            for (int a = 0; a < 4; a++)
            {
                double coord = point[a] + squish;
                int shift = (int)((Random64.Next(ref state) >> 33) % 3) - 1;
                point[a] = shift switch
                {
                    < 0 => Math.BitDecrement(coord),
                    > 0 => Math.BitIncrement(coord),
                    _ => coord,
                };
            }

            if (IsNearAddedFraction(point, Stretch4D))
            {
                nearBorder++;
            }

            long expected = BitConverter.DoubleToInt64Bits(SecondNoise.Evaluate(Seed, point));
            long actual = BitConverter.DoubleToInt64Bits(noise.Evaluate(point[0], point[1], point[2], point[3]));
            if (actual != expected)
            {
                Assert.Equal(expected, actual);
            }
        }

        Assert.InRange(nearBorder, 150_000, Count);
    }

    /// <summary>
    /// Evaluates two points in the same 4D cell that use different lattice lists, alternating 1,000 times so a cached
    /// slot that does not compare the list number would return the wrong bits.
    /// </summary>
    [Fact]
    public void OneCellTwoLists4D()
    {
        const double Squish4D = 0.309016994374947;
        const long Seed = 123456;
        int[] cell = [3, -5, 7, 11];
        double[] first = MakePoint4D(cell, [0.1, 0.2, 0.3, 0.4], Squish4D);
        double[] second = MakePoint4D(cell, [0.9, 0.8, 0.7, 0.6], Squish4D);
        long expectedFirst = BitConverter.DoubleToInt64Bits(SecondNoise.Evaluate(Seed, first));
        long expectedSecond = BitConverter.DoubleToInt64Bits(SecondNoise.Evaluate(Seed, second));
        var noise = new OpenSimplexNoise(Seed);

        for (int i = 0; i < 1_000; i++)
        {
            Assert.Equal(expectedFirst, BitConverter.DoubleToInt64Bits(noise.Evaluate(first[0], first[1], first[2], first[3])));
            Assert.Equal(expectedSecond, BitConverter.DoubleToInt64Bits(noise.Evaluate(second[0], second[1], second[2], second[3])));
        }
    }

    private static bool IsNearAddedFraction(double[] point, double stretch4D)
    {
        double st = (point[0] + point[1] + point[2] + point[3]) * stretch4D;
        double f0 = point[0] + st - Math.Floor(point[0] + st);
        double f1 = point[1] + st - Math.Floor(point[1] + st);
        double f2 = point[2] + st - Math.Floor(point[2] + st);
        double f3 = point[3] + st - Math.Floor(point[3] + st);
        double q = f0 + f1 + f2 + f3;
        double f4 = Math.Floor(q) + 1.0 - q;
        return Math.Abs(f0 - f4) <= 1e-12
            || Math.Abs(f1 - f4) <= 1e-12
            || Math.Abs(f2 - f4) <= 1e-12
            || Math.Abs(f3 - f4) <= 1e-12;
    }

    private static double[] MakePoint4D(int[] cell, double[] fractions, double squish4D)
    {
        double sum = 0.0;
        for (int a = 0; a < 4; a++)
        {
            sum += cell[a] + fractions[a];
        }

        double squish = sum * squish4D;
        return
        [
            cell[0] + fractions[0] + squish,
            cell[1] + fractions[1] + squish,
            cell[2] + fractions[2] + squish,
            cell[3] + fractions[3] + squish,
        ];
    }

    private static void AssertCell(Both both, double cellX, double cellY)
    {
        // Fractions of the cell, in the stretched coordinates that the cell is a unit square of.
        const double Corner = 1.0 / 64;
        double[] fractions =
        [
            0.0, 1e-12, 1e-6, Corner - 1e-9, Corner, Corner + 1e-9, 0.25, 1.0 / 3, 0.5, 2.0 / 3, 0.75,
            1 - Corner - 1e-9, 1 - Corner, 1 - Corner + 1e-9, 1 - 1e-6, 1 - 1e-12, 1.0,
        ];

        foreach (double t in fractions)
        {
            foreach (double u in fractions)
            {
                AssertBeside(both, cellX + t, cellY + u);
            }

            // The diagonal of the cell, and the lines where two edges of a half are equally near.
            AssertBeside(both, cellX + t, cellY + 1 - t);
            AssertBeside(both, cellX + t, cellY + t);
            AssertBeside(both, cellX + (t / 2), cellY + 1 - t);
            AssertBeside(both, cellX + 1 - t, cellY + (t / 2));
            AssertBeside(both, cellX + t, cellY + 1 - (t / 2));
            AssertBeside(both, cellX + 1 - (t / 2), cellY + t);
        }

        AssertReachLimits(both, cellX, cellY);
    }

    private static void AssertReachLimits(Both both, double cellX, double cellY)
    {
        // The circles of the reach around the points across an edge, where they pass through the cell's triangles.
        (int X, int Y)[] across = [(1, -1), (-1, 1), (2, 0), (0, 2), (0, 0), (1, 1)];
        double[] point = new double[2];

        foreach ((int dx, int dy) in across)
        {
            double sx = cellX + dx;
            double sy = cellY + dy;
            double centreX = sx + ((sx + sy) * Squish2D);
            double centreY = sy + ((sx + sy) * Squish2D);

            for (int step = 0; step < 720; step++)
            {
                double angle = step * Math.PI / 360;
                point[0] = centreX + (Math.Sqrt(2) * Math.Cos(angle));
                point[1] = centreY + (Math.Sqrt(2) * Math.Sin(angle));
                AssertSame(both, point);
            }
        }
    }

    private static void AssertBeside(Both both, double sx, double sy)
    {
        // The point with these stretched coordinates, and the points up to two units in the last place beside it.
        double squish = (sx + sy) * Squish2D;
        double[] point = new double[2];

        for (int i = -2; i <= 2; i++)
        {
            for (int j = -2; j <= 2; j++)
            {
                point[0] = Beside(sx + squish, i);
                point[1] = Beside(sy + squish, j);
                AssertSame(both, point);
            }
        }
    }

    private static double Beside(double value, int steps)
    {
        for (int step = 0; step < Math.Abs(steps); step++)
        {
            value = steps < 0 ? Math.BitDecrement(value) : Math.BitIncrement(value);
        }

        return value;
    }

    private static void AssertSame(Both both, double[] point)
    {
        both.AssertGives(Both.Describe(c => SecondNoise.Evaluate(both.Seed, c), point), point);
    }

    private static void FillPoint(double[] point, int kind, ref ulong state)
    {
        for (int axis = 0; axis < point.Length; axis++)
        {
            double unit = Random64.Unit(ref state);
            point[axis] = kind switch
            {
                0 => (unit - 0.5) * 2e3,
                1 => (unit - 0.5) * 2e6,
                2 => (unit - 0.5) * 2e9,
                3 => (unit - 0.5) * 1e10,
                4 => (Math.Floor(unit * 4_001) * 0.5) - 1_000.0,
                5 => Math.Floor(unit * 17) - 8,
                6 => BitConverter.UInt64BitsToDouble(Random64.Next(ref state)),
                7 => (Math.Floor(unit * 9) - 4) * 1e-17,
                _ => unit,
            };
        }

        if (kind >= 8)
        {
            MoveToCellBorder(point, kind % 2 == 0, ref state);
        }

        // One step of the last bit beside a border.
        if (kind >= 10)
        {
            int axis = (int)((Random64.Next(ref state) >> 33) % (ulong)point.Length);
            point[axis] = kind == 10 ? Math.BitDecrement(point[axis]) : Math.BitIncrement(point[axis]);
        }
    }

    /// <summary>Puts a point on a face between cells.</summary>
    /// <remarks>
    /// Scales the position inside a lattice cell so that a sum of its parts is a whole number, moves it to a random
    /// cell, and maps it back to input coordinates.
    /// </remarks>
    /// <param name="point">The position inside a cell on entry, the input coordinates on return.</param>
    /// <param name="wholeSum">Whether the plain sum is whole, or the sum plus the first part.</param>
    /// <param name="state">The generator state.</param>
    private static void MoveToCellBorder(double[] point, bool wholeSum, ref ulong state)
    {
        double sum = point.Sum() + (wholeSum ? 0.0 : point[0]);
        double target = 1 + ((Random64.Next(ref state) >> 33) % (ulong)(point.Length - (wholeSum ? 1 : 0)));

        for (int axis = 0; axis < point.Length; axis++)
        {
            point[axis] = (point[axis] * target / sum) + Math.Floor((Random64.Unit(ref state) - 0.5) * 2_000);
        }

        LatticeRange.MapToInput(point);
    }
}
