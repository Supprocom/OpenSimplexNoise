using System.Globalization;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Calls the instance and the static API for one seed.</summary>
internal sealed class Both
{
    private readonly Noise _instance;
    private readonly byte[] _permutation = new byte[Noise.PermutationTableLength];
    private readonly byte[] _permutation2D = new byte[Noise.PermutationTableLength];
    private readonly byte[] _permutation3D = new byte[Noise.PermutationTableLength];
    private readonly byte[] _permutation4D = new byte[Noise.PermutationTableLength];

    public Both(long seed)
    {
        Seed = seed;
        _instance = new Noise(seed);
        Noise.Initialize(
            seed,
            _permutation,
            _permutation2D,
            _permutation3D,
            _permutation4D,
            new byte[Noise.SourceScratchLength]);
    }

    public long Seed { get; }

    /// <summary>The output bits, or the name of the exception a call throws for a point out of range.</summary>
    /// <param name="evaluate">The call.</param>
    /// <param name="point">The point.</param>
    public static string Describe(Func<double[], double> evaluate, double[] point)
    {
        try
        {
            return Describe(evaluate(point));
        }
        catch (IndexOutOfRangeException)
        {
            return nameof(IndexOutOfRangeException);
        }
    }

    public static string Describe(double value)
    {
        return BitConverter.DoubleToUInt64Bits(value).ToString("X16", CultureInfo.InvariantCulture);
    }

    /// <summary>Asserts that the instance and the static call give the expected description.</summary>
    /// <param name="expected">The description.</param>
    /// <param name="point">The point.</param>
    public void AssertGives(string expected, double[] point)
    {
        Check(expected, Describe(Instance, point), "instance", point);
        Check(expected, Describe(Static, point), "static", point);
    }

    public double Instance(double[] c)
    {
        return c.Length switch
        {
            2 => _instance.Evaluate(c[0], c[1]),
            3 => _instance.Evaluate(c[0], c[1], c[2]),
            4 => _instance.Evaluate(c[0], c[1], c[2], c[3]),
            _ => throw new ArgumentOutOfRangeException(nameof(c), c.Length, "A point has 2, 3 or 4 coordinates."),
        };
    }

    public double Static(double[] c)
    {
        return c.Length switch
        {
            2 => Noise.Evaluate(_permutation, _permutation2D, c[0], c[1]),
            3 => Noise.Evaluate(_permutation, _permutation3D, c[0], c[1], c[2]),
            4 => Noise.Evaluate(_permutation, _permutation4D, c[0], c[1], c[2], c[3]),
            _ => throw new ArgumentOutOfRangeException(nameof(c), c.Length, "A point has 2, 3 or 4 coordinates."),
        };
    }

    private void Check(string expected, string actual, string api, double[] point)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            string coordinates = string.Join(", ", point.Select(value => value.ToString("R", CultureInfo.InvariantCulture)));
            Assert.Fail(string.Create(
                CultureInfo.InvariantCulture,
                $"Seed {Seed}, point ({coordinates}): expected {expected}, the {api} API gives {actual}."));
        }
    }
}
