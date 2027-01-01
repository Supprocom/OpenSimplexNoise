using System.Globalization;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>The single call for one seed, with the number of coordinates taken from the point.</summary>
internal sealed class SingleCall(long seed)
{
    private readonly Noise _noise = new(seed);

    public long Seed { get; } = seed;

    /// <summary>The single call of an instance for a point of 2, 3 or 4 coordinates.</summary>
    /// <param name="noise">The instance.</param>
    /// <param name="c">The point.</param>
    public static double Of(Noise noise, double[] c)
    {
        return c.Length switch
        {
            2 => noise.Evaluate(c[0], c[1]),
            3 => noise.Evaluate(c[0], c[1], c[2]),
            4 => noise.Evaluate(c[0], c[1], c[2], c[3]),
            _ => throw new ArgumentOutOfRangeException(nameof(c), c.Length, "A point has 2, 3 or 4 coordinates."),
        };
    }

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

    public double Evaluate(double[] c)
    {
        return Of(_noise, c);
    }

    /// <summary>Asserts that the call gives the expected description.</summary>
    /// <param name="expected">The description.</param>
    /// <param name="point">The point.</param>
    public void AssertGives(string expected, double[] point)
    {
        string actual = Describe(Evaluate, point);
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            string coordinates = string.Join(", ", point.Select(value => value.ToString("R", CultureInfo.InvariantCulture)));
            Assert.Fail(string.Create(CultureInfo.InvariantCulture, $"Seed {Seed}, point ({coordinates}): expected {expected}, got {actual}."));
        }
    }
}
