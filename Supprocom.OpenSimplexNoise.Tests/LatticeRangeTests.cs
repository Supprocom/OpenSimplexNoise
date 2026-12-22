using System.Globalization;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks that coordinates beyond the lattice range throw, and that all others return a value.</summary>
public sealed class LatticeRangeTests
{
    private readonly Noise _instance = new(123456);
    private readonly byte[] _permutation = new byte[Noise.PermutationTableLength];
    private readonly byte[] _permutation2D = new byte[Noise.PermutationTableLength];
    private readonly byte[] _permutation3D = new byte[Noise.PermutationTableLength];
    private readonly byte[] _permutation4D = new byte[Noise.PermutationTableLength];

    /// <summary>Creates the caller-owned tables for the static API.</summary>
    public LatticeRangeTests()
    {
        Noise.Initialize(
            123456,
            _permutation,
            _permutation2D,
            _permutation3D,
            _permutation4D,
            new byte[Noise.SourceScratchLength]);
    }

    /// <summary>Rejects values that are not finite, index sums that overflow, and indices just past the range.</summary>
    /// <param name="dimensions">The number of coordinates to use.</param>
    /// <param name="x">The first coordinate.</param>
    /// <param name="y">The second coordinate.</param>
    /// <param name="z">The third coordinate.</param>
    /// <param name="w">The fourth coordinate.</param>
    [Theory]
    [InlineData(2, double.NaN, 0.5, 0.0, 0.0)]
    [InlineData(2, 0.0, double.NaN, 0.0, 0.0)]
    [InlineData(2, double.PositiveInfinity, double.PositiveInfinity, 0.0, 0.0)]
    [InlineData(2, double.PositiveInfinity, 0.5, 0.0, 0.0)]
    [InlineData(2, double.NegativeInfinity, 0.5, 0.0, 0.0)]
    [InlineData(2, -1851866864.0180802, -1899073012.3590088, 0.0, 0.0)]
    [InlineData(2, 281418709.2676136, 2798306073.2507734, 0.0, 0.0)]
    [InlineData(3, double.NaN, 0.5, 0.5, 0.0)]
    [InlineData(3, 0.0, double.NaN, 0.0, 0.0)]
    [InlineData(3, double.PositiveInfinity, 0.5, 0.5, 0.0)]
    [InlineData(3, double.NegativeInfinity, 0.5, 0.5, 0.0)]
    [InlineData(3, -3e9, 0.5, 0.5, 0.0)]
    [InlineData(3, 1447342816.715754, 1443519727.300629, 1452364648.2044666, 0.0)]
    [InlineData(3, -332663126.2085436, 2387671443.362112, -613881548.4506199, 0.0)]
    [InlineData(4, double.NaN, 0.5, 0.5, 0.5)]
    [InlineData(4, 0.0, 0.0, 0.0, double.NaN)]
    [InlineData(4, double.PositiveInfinity, 0.5, 0.5, 0.5)]
    [InlineData(4, double.NegativeInfinity, 0.5, 0.5, 0.5)]
    [InlineData(4, -3e9, 0.5, 0.5, 0.5)]
    [InlineData(4, 1265617514.944457, 1299001501.5932739, 1036219762.1428499, 1227011251.415597)]
    [InlineData(4, -793917764.703079, -261593021.92937997, 2349051352.3344913, 165017042.9620711)]
    public void CoordinatesBeyondTheLatticeRangeThrow(int dimensions, double x, double y, double z, double w)
    {
        double[] point = new[] { x, y, z, w }[..dimensions];

        Assert.False(LatticeRange.Contains(point));
        _ = Assert.Throws<IndexOutOfRangeException>(() => EvaluateInstance(point));
        _ = Assert.Throws<IndexOutOfRangeException>(() => EvaluateStatic(point));
    }

    /// <summary>Accepts points whose value is zero, and points whose index is the largest one supported.</summary>
    /// <param name="dimensions">The number of coordinates to use.</param>
    /// <param name="x">The first coordinate.</param>
    /// <param name="y">The second coordinate.</param>
    /// <param name="z">The third coordinate.</param>
    /// <param name="w">The fourth coordinate.</param>
    [Theory]
    [InlineData(2, 0.0, 0.0, 0.0, 0.0)]
    [InlineData(2, -double.Epsilon, 0.0, 0.0, 0.0)]
    [InlineData(2, 2_147_483_647.5, -2_147_483_647.5, 0.0, 0.0)]
    [InlineData(2, 1_859_000_000.0, 1_859_000_000.0, 0.0, 0.0)]
    [InlineData(3, -double.Epsilon, 0.0, 0.0, 0.0)]
    [InlineData(3, 1_431_000_000.0, 1_431_000_000.0, 1_431_000_000.0, 0.0)]
    [InlineData(4, -double.Epsilon, 0.0, 0.0, 0.0)]
    [InlineData(4, 1_200_000_000.0, 1_200_000_000.0, 1_200_000_000.0, 1_200_000_000.0)]
    public void CoordinatesInTheLatticeRangeReturnAValue(int dimensions, double x, double y, double z, double w)
    {
        double[] point = new[] { x, y, z, w }[..dimensions];

        Assert.True(LatticeRange.Contains(point));
        Assert.True(Returns(EvaluateInstance, point));
        Assert.True(Returns(EvaluateStatic, point));
    }

    /// <summary>Compares both APIs with an independent range calculation, far out and close to each edge.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void OnlyCoordinatesBeyondTheLatticeRangeThrow(int dimensions)
    {
        ulong state = 0x9E3779B97F4A7C15;
        double[] point = new double[dimensions];
        int inside = 0;
        int outside = 0;

        for (int sample = 0; sample < 12_000; sample++)
        {
            FillPoint(point, sample % 3, ref state);
            bool inRange = LatticeRange.Contains(point);
            _ = inRange ? inside++ : outside++;

            if (Returns(EvaluateInstance, point) != inRange || Returns(EvaluateStatic, point) != inRange)
            {
                string coordinates = string.Join(", ", point.Select(value => value.ToString("R", CultureInfo.InvariantCulture)));
                Assert.Fail($"In range: {inRange}, but not treated so: ({coordinates}).");
            }
        }

        Assert.True(inside > 1_000);
        Assert.True(outside > 1_000);
    }

    private static void FillPoint(double[] point, int kind, ref ulong state)
    {
        if (kind == 0)
        {
            for (int axis = 0; axis < point.Length; axis++)
            {
                point[axis] = (Unit(ref state) - 0.5) * 6e9;
            }

            return;
        }

        // One lattice coordinate within three cells of an edge, the others on the opposite side of zero.
        double edge = kind == 1 ? int.MaxValue + 1.0 : int.MinValue;
        for (int axis = 0; axis < point.Length; axis++)
        {
            point[axis] = -Math.Sign(edge) * Unit(ref state) * 1e9;
        }

        point[(int)(Unit(ref state) * point.Length)] = edge + ((Unit(ref state) - 0.5) * 6);
        LatticeRange.MapToInput(point);
    }

    private static bool Returns(Func<double[], double> evaluate, double[] point)
    {
        try
        {
            _ = evaluate(point);
            return true;
        }
        catch (IndexOutOfRangeException)
        {
            return false;
        }
    }

    private static double Unit(ref ulong state)
    {
        state = unchecked((state * 6364136223846793005UL) + 1442695040888963407UL);
        return (state >> 11) * (1.0 / (1UL << 53));
    }

    private double EvaluateInstance(double[] c)
    {
        return c.Length switch
        {
            2 => _instance.Evaluate(c[0], c[1]),
            3 => _instance.Evaluate(c[0], c[1], c[2]),
            4 => _instance.Evaluate(c[0], c[1], c[2], c[3]),
            _ => throw new ArgumentOutOfRangeException(nameof(c), c.Length, "A point has 2, 3 or 4 coordinates."),
        };
    }

    private double EvaluateStatic(double[] c)
    {
        return c.Length switch
        {
            2 => Noise.Evaluate(_permutation, _permutation2D, c[0], c[1]),
            3 => Noise.Evaluate(_permutation, _permutation3D, c[0], c[1], c[2]),
            4 => Noise.Evaluate(_permutation, _permutation4D, c[0], c[1], c[2], c[3]),
            _ => throw new ArgumentOutOfRangeException(nameof(c), c.Length, "A point has 2, 3 or 4 coordinates."),
        };
    }
}
