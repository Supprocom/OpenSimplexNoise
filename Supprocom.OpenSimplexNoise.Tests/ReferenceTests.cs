using System.Globalization;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;
using Original = global::NoiseTest.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Compares every output bit with the original C# source that this library was ported from.</summary>
/// <remarks>
/// Reference/OriginalOpenSimplexNoise.cs is the unmodified file from
/// https://gist.github.com/digitalshadow/134a3a02b67cecd72181, which is in the public domain (Unlicense, see
/// THIRD-PARTY-NOTICES.md). Its SHA-256 is fe52209a70925e73e3b12a7ea924b13e9f03b3136b1617fe2930deb989f04810.
/// It is compiled into this test project only.
/// </remarks>
public sealed class ReferenceTests
{
    private const int SeedCount = 100;
    private const int PointsPerSeed = 1_000;

    private static readonly double[] SpecialValues =
    [
        0.0, -0.0, double.Epsilon, 0.5, -1.0, 1e9, 2_147_483_648.0, -3e9, double.NaN, double.NegativeInfinity,
    ];

    /// <summary>Compares points of every size, whole and half coordinates, and points on cell boundaries.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void OutputBitsMatchTheOriginal(int dimensions)
    {
        ulong state = 0x9E3779B97F4A7C15;
        double[] point = new double[dimensions];

        for (int index = 0; index < SeedCount; index++)
        {
            var pair = new Pair(unchecked((long)Next(ref state)));

            for (int sample = 0; sample < PointsPerSeed; sample++)
            {
                FillPoint(point, sample % 6, ref state);
                pair.AssertSame(point);
            }
        }
    }

    /// <summary>Compares every combination of zeros, extremes and values that are not finite.</summary>
    /// <remarks>Beyond the lattice range the original often returns zero. This library always throws there.</remarks>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void SpecialValuesMatchTheOriginal(int dimensions)
    {
        var pair = new Pair(123456);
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

            pair.AssertSame(point);
        }
    }

    private static void FillPoint(double[] point, int kind, ref ulong state)
    {
        for (int axis = 0; axis < point.Length; axis++)
        {
            double unit = Unit(ref state);
            point[axis] = kind switch
            {
                0 => (unit - 0.5) * 2e3,
                1 => (unit - 0.5) * 2e6,
                2 => (unit - 0.5) * 2e9,
                3 => (Math.Floor(unit * 4_001) * 0.5) - 1_000.0,
                _ => unit,
            };
        }

        if (kind >= 4)
        {
            MoveToCellBoundary(point, kind == 4, ref state);
        }
    }

    /// <summary>Puts a point on a face between cells.</summary>
    /// <remarks>
    /// Scales the position inside a lattice cell so that a sum the algorithm branches on is a whole number,
    /// moves it to a random cell, and maps it back to input coordinates.
    /// </remarks>
    /// <param name="point">The position inside a cell on entry, the input coordinates on return.</param>
    /// <param name="wholeSum">Whether the plain sum is whole, or the sum plus the first part.</param>
    /// <param name="state">The generator state.</param>
    private static void MoveToCellBoundary(double[] point, bool wholeSum, ref ulong state)
    {
        double sum = point.Sum() + (wholeSum ? 0.0 : point[0]);
        double target = 1 + ((Next(ref state) >> 33) % (ulong)(point.Length - (wholeSum ? 1 : 0)));

        for (int axis = 0; axis < point.Length; axis++)
        {
            point[axis] = (point[axis] * target / sum) + Math.Floor((Unit(ref state) - 0.5) * 2_000);
        }

        LatticeRange.MapToInput(point);
    }

    private static ulong Next(ref ulong state)
    {
        state = unchecked((state * 6364136223846793005UL) + 1442695040888963407UL);
        return state;
    }

    private static double Unit(ref ulong state)
    {
        return (Next(ref state) >> 11) * (1.0 / (1UL << 53));
    }

    private sealed class Pair
    {
        private readonly long _seed;
        private readonly Original _original;
        private readonly Noise _instance;
        private readonly byte[] _permutation = new byte[Noise.PermutationTableLength];
        private readonly byte[] _permutation2D = new byte[Noise.PermutationTableLength];
        private readonly byte[] _permutation3D = new byte[Noise.PermutationTableLength];
        private readonly byte[] _permutation4D = new byte[Noise.PermutationTableLength];

        public Pair(long seed)
        {
            _seed = seed;
            _original = new Original(seed);
            _instance = new Noise(seed);
            Noise.Initialize(
                seed,
                _permutation,
                _permutation2D,
                _permutation3D,
                _permutation4D,
                new byte[Noise.SourceScratchLength]);
        }

        public void AssertSame(double[] point)
        {
            string expected = LatticeRange.Contains(point)
                ? Describe(EvaluateOriginal, point)
                : nameof(IndexOutOfRangeException);
            AssertEqual(expected, Describe(EvaluateInstance, point), "instance", point);
            AssertEqual(expected, Describe(EvaluateStatic, point), "static", point);
        }

        private static string Describe(Func<double[], double> evaluate, double[] point)
        {
            try
            {
                return BitConverter.DoubleToUInt64Bits(evaluate(point)).ToString("X16", CultureInfo.InvariantCulture);
            }
            catch (IndexOutOfRangeException)
            {
                return nameof(IndexOutOfRangeException);
            }
        }

        private void AssertEqual(string expected, string actual, string api, double[] point)
        {
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                string coordinates = string.Join(", ", point.Select(value => value.ToString("R", CultureInfo.InvariantCulture)));
                Assert.Fail(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Seed {_seed}, point ({coordinates}): expected {expected}, the {api} API gives {actual}."));
            }
        }

        private double EvaluateOriginal(double[] c)
        {
            return c.Length switch
            {
                2 => _original.Evaluate(c[0], c[1]),
                3 => _original.Evaluate(c[0], c[1], c[2]),
                _ => _original.Evaluate(c[0], c[1], c[2], c[3]),
            };
        }

        private double EvaluateInstance(double[] c)
        {
            return c.Length switch
            {
                2 => _instance.Evaluate(c[0], c[1]),
                3 => _instance.Evaluate(c[0], c[1], c[2]),
                _ => _instance.Evaluate(c[0], c[1], c[2], c[3]),
            };
        }

        private double EvaluateStatic(double[] c)
        {
            return c.Length switch
            {
                2 => Noise.Evaluate(_permutation, _permutation2D, c[0], c[1]),
                3 => Noise.Evaluate(_permutation, _permutation3D, c[0], c[1], c[2]),
                _ => Noise.Evaluate(_permutation, _permutation4D, c[0], c[1], c[2], c[3]),
            };
        }
    }
}
