namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Maps points between input and lattice space, independently of the library.</summary>
internal static class LatticeRange
{
    /// <summary>The stretch constants of 2, 3 and 4 coordinates.</summary>
    public static ReadOnlySpan<double> Stretch => [-0.211324865405187, -1.0 / 6.0, -0.138196601125011];

    /// <summary>The squish constants of 2, 3 and 4 coordinates.</summary>
    public static ReadOnlySpan<double> Squish => [0.366025403784439, 1.0 / 3.0, 0.309016994374947];

    /// <summary>Calculates the range in double, where neither an index nor the sum can overflow as in int.</summary>
    /// <param name="point">The coordinates.</param>
    /// <returns>Whether every lattice index and their sum fit in an integer.</returns>
    public static bool Contains(double[] point)
    {
        double offset = point.Aggregate((sum, value) => sum + value) * Stretch[point.Length - 2];
        double[] indices = [.. point.Select(value => Math.Floor(value + offset))];
        return indices.Append(indices.Sum()).All(index => index is >= int.MinValue and <= int.MaxValue);
    }

    /// <summary>Turns a lattice position into the input coordinates that lead to it.</summary>
    /// <param name="point">The lattice position on entry, the input coordinates on return.</param>
    public static void MapToInput(double[] point)
    {
        double offset = point.Sum() * Squish[point.Length - 2];
        for (int axis = 0; axis < point.Length; axis++)
        {
            point[axis] += offset;
        }
    }
}
