using System.Globalization;
using System.Reflection;

using Original = global::NoiseTest.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks that the definition's noise has the lattice and the support of the original it comes from.</summary>
/// <remarks>
/// Reference/OriginalOpenSimplexNoise.cs is the unmodified file from
/// https://gist.github.com/digitalshadow/134a3a02b67cecd72181, which is in the public domain (Unlicense, see
/// THIRD-PARTY-NOTICES.md). Its SHA-256 is fe52209a70925e73e3b12a7ea924b13e9f03b3136b1617fe2930deb989f04810.
/// It is compiled into this test project only. The bits differ on purpose: the library takes each gradient from a
/// hash instead of tables, adds every lattice point in reach where the original leaves some out, and caps 4D at -1
/// and 1. Here every lattice point of the original gets the same gradient, so that its sum can be compared with the
/// full sum; the library itself is held to the full sum, with its own gradients, by
/// <see cref="SecondImplementationTests"/>.
/// </remarks>
public sealed class ReferenceTests
{
    private const int Points = 20_000;
    private const double Tolerance = 1e-10;

    /// <summary>The original's sum is the full sum over its lattice, less the few points it leaves out.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    /// <param name="mostOmitted">The most lattice points in reach that the original leaves out at one point.</param>
    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    public void TheOriginalSumsTheSameLatticeWithTheSameSupport(int dimensions, int mostOmitted)
    {
        double stretch = Constant("STRETCH", dimensions);
        double squish = Constant("SQUISH", dimensions);
        double norm = Constant("NORM", dimensions);
        var original = new Original(0);
        double[] gradient = UseOneGradient(original, dimensions);

        ulong state = 0x13198A2E03707344;
        double[] point = new double[dimensions];
        List<double> terms = [];
        int equal = 0;

        for (int sample = 0; sample < Points; sample++)
        {
            for (int axis = 0; axis < dimensions; axis++)
            {
                point[axis] = (Random64.Unit(ref state) - 0.5) * 200;
            }

            FillTerms(terms, point, stretch, squish, gradient);
            double missing = terms.Sum() - (Evaluate(original, point) / norm);

            if (Math.Abs(missing) <= Tolerance)
            {
                equal++;
            }
            else
            {
                Assert.True(
                    IsASum(missing, terms, 0, mostOmitted),
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Sample {sample}: the original differs by more than {mostOmitted} points of the full sum."));
            }
        }

        // The original leaves points out only in small parts of each cell.
        Assert.InRange(equal, Points / 2, Points);
    }

    private static double Constant(string name, int dimensions)
    {
        FieldInfo field = OriginalField(string.Create(CultureInfo.InvariantCulture, $"{name}_{dimensions}D"), BindingFlags.Static);
        return Held<double>(field, field.GetRawConstantValue());
    }

    private static FieldInfo OriginalField(string name, BindingFlags binding)
    {
        return typeof(Original).GetField(name, BindingFlags.NonPublic | binding)
            ?? throw new MissingFieldException(typeof(Original).FullName, name);
    }

    private static T Held<T>(FieldInfo field, object? value)
    {
        return value is T held
            ? held
            : throw new InvalidCastException(string.Create(
                CultureInfo.InvariantCulture,
                $"{typeof(Original).FullName}.{field.Name} does not hold a {typeof(T)}."));
    }

    private static double[] UseOneGradient(Original original, int dimensions)
    {
        // Makes the original's tables pick one gradient for every lattice point, and returns it.
        const int Chosen = 5;
        FieldInfo tables = OriginalField(string.Create(CultureInfo.InvariantCulture, $"perm{dimensions}D"), BindingFlags.Instance);
        FieldInfo list = OriginalField(string.Create(CultureInfo.InvariantCulture, $"gradients{dimensions}D"), BindingFlags.Static);

        // The original's table holds the position of a gradient's first component.
        Array.Fill(Held<byte[]>(tables, tables.GetValue(original)), (byte)(Chosen * dimensions));

        return Held<double[]>(list, list.GetValue(null))[(Chosen * dimensions)..((Chosen + 1) * dimensions)];
    }

    private static void FillTerms(List<double> terms, double[] point, double stretch, double squish, double[] gradient)
    {
        // The term of every lattice point in reach: (2 - |d|^2)^4 times the gradient along d.
        int dimensions = point.Length;
        double offset = point.Sum() * stretch;
        int[] cell = [.. point.Select(c => (int)Math.Floor(c + offset))];
        double[] d = new double[dimensions];

        terms.Clear();
        for (int code = 0; code < (int)Math.Pow(6, dimensions); code++)
        {
            // The lattice point cell + o, each o_i from -2 to 3.
            int total = 0;
            for (int axis = 0, rest = code; axis < dimensions; axis++, rest /= 6)
            {
                total += cell[axis] + (rest % 6) - 2;
            }

            double attenuation = 2.0;
            double dot = 0.0;
            for (int axis = 0, rest = code; axis < dimensions; axis++, rest /= 6)
            {
                d[axis] = point[axis] - (cell[axis] + (rest % 6) - 2 + (total * squish));
                attenuation -= d[axis] * d[axis];
                dot += gradient[axis] * d[axis];
            }

            if (attenuation > 0)
            {
                terms.Add(attenuation * attenuation * attenuation * attenuation * dot);
            }
        }
    }

    private static bool IsASum(double value, List<double> terms, int first, int most)
    {
        // Whether the value is the sum of at most 'most' different terms.
        if (Math.Abs(value) <= Tolerance)
        {
            return true;
        }

        for (int index = first; most > 0 && index < terms.Count; index++)
        {
            if (IsASum(value - terms[index], terms, index + 1, most - 1))
            {
                return true;
            }
        }

        return false;
    }

    private static double Evaluate(Original original, double[] c)
    {
        return c.Length switch
        {
            2 => original.Evaluate(c[0], c[1]),
            3 => original.Evaluate(c[0], c[1], c[2]),
            4 => original.Evaluate(c[0], c[1], c[2], c[3]),
            _ => throw new ArgumentOutOfRangeException(nameof(c), c.Length, "A point has 2, 3 or 4 coordinates."),
        };
    }
}
