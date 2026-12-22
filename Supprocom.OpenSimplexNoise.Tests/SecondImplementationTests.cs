using SecondImplementation;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Compares every output bit with a second implementation, written from the definition alone.</summary>
/// <remarks>Second/SecondNoise.cs is kept unchanged and is compiled into this test project only.</remarks>
public sealed class SecondImplementationTests
{
    private const int SeedCount = 50;
    private const int PointsPerSeed = 1_200;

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
