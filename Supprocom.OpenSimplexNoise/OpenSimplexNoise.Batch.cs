using System.Diagnostics;

namespace Supprocom.OpenSimplexNoise;

public sealed partial class OpenSimplexNoise
{
    // The calls that evaluate many points at once. Every value has the bits of the single call.

    /// <summary>Evaluates two-dimensional noise at many points.</summary>
    /// <param name="x">The first coordinate of each point.</param>
    /// <param name="y">The second coordinate of each point.</param>
    /// <param name="destination">
    /// Receives one value for each point, the same as <see cref="Evaluate(double, double)"/> gives. It may be the same
    /// memory as a coordinate span, but must not overlap one at another position.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The coordinate spans differ in length, the destination is shorter, or it overlaps a coordinate span at another
    /// position.
    /// </exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void Evaluate(ReadOnlySpan<double> x, ReadOnlySpan<double> y, Span<double> destination)
    {
        CheckPoints(x.Length, destination);
        CheckCoordinates(x, x.Length, destination, nameof(x));
        CheckCoordinates(y, x.Length, destination, nameof(y));
        Lists<Two>(instanceSeed, x, y, default, default, destination[..x.Length]);
    }

    /// <summary>Evaluates three-dimensional noise at many points.</summary>
    /// <param name="x">The first coordinate of each point.</param>
    /// <param name="y">The second coordinate of each point.</param>
    /// <param name="z">The third coordinate of each point.</param>
    /// <param name="destination">
    /// Receives one value for each point, the same as <see cref="Evaluate(double, double, double)"/> gives. It may be the
    /// same memory as a coordinate span, but must not overlap one at another position.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The coordinate spans differ in length, the destination is shorter, or it overlaps a coordinate span at another
    /// position.
    /// </exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void Evaluate(ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, Span<double> destination)
    {
        CheckPoints(x.Length, destination);
        CheckCoordinates(x, x.Length, destination, nameof(x));
        CheckCoordinates(y, x.Length, destination, nameof(y));
        CheckCoordinates(z, x.Length, destination, nameof(z));
        Lists<Three>(instanceSeed, x, y, z, default, destination[..x.Length]);
    }

    /// <summary>Evaluates four-dimensional noise at many points.</summary>
    /// <param name="x">The first coordinate of each point.</param>
    /// <param name="y">The second coordinate of each point.</param>
    /// <param name="z">The third coordinate of each point.</param>
    /// <param name="w">The fourth coordinate of each point.</param>
    /// <param name="destination">
    /// Receives one value for each point, the same as <see cref="Evaluate(double, double, double, double)"/> gives. It may
    /// be the same memory as a coordinate span, but must not overlap one at another position.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The coordinate spans differ in length, the destination is shorter, or it overlaps a coordinate span at another
    /// position.
    /// </exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void Evaluate(ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, ReadOnlySpan<double> w, Span<double> destination)
    {
        CheckPoints(x.Length, destination);
        CheckCoordinates(x, x.Length, destination, nameof(x));
        CheckCoordinates(y, x.Length, destination, nameof(y));
        CheckCoordinates(z, x.Length, destination, nameof(z));
        CheckCoordinates(w, x.Length, destination, nameof(w));
        Lists<Four>(instanceSeed, x, y, z, w, destination[..x.Length]);
    }

    /// <summary>Evaluates two-dimensional noise on a grid.</summary>
    /// <param name="x">The first coordinate of the first point.</param>
    /// <param name="y">The second coordinate of the first point.</param>
    /// <param name="stepX">The distance between two points along the first axis.</param>
    /// <param name="stepY">The distance between two points along the second axis.</param>
    /// <param name="countX">The number of points along the first axis.</param>
    /// <param name="countY">The number of points along the second axis.</param>
    /// <param name="destination">
    /// Receives the values, row by row: value number i + countX * j is the one of
    /// Evaluate(x + (i * stepX), y + (j * stepY)).
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">A count is negative.</exception>
    /// <exception cref="ArgumentException">The destination is shorter than the grid.</exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void EvaluateGrid(double x, double y, double stepX, double stepY, int countX, int countY, Span<double> destination)
    {
        Grid<Two>([x, y], [stepX, stepY], [countX, countY], destination);
    }

    /// <summary>Evaluates three-dimensional noise on a grid.</summary>
    /// <param name="x">The first coordinate of the first point.</param>
    /// <param name="y">The second coordinate of the first point.</param>
    /// <param name="z">The third coordinate of the first point.</param>
    /// <param name="stepX">The distance between two points along the first axis.</param>
    /// <param name="stepY">The distance between two points along the second axis.</param>
    /// <param name="stepZ">The distance between two points along the third axis.</param>
    /// <param name="countX">The number of points along the first axis.</param>
    /// <param name="countY">The number of points along the second axis.</param>
    /// <param name="countZ">The number of points along the third axis.</param>
    /// <param name="destination">
    /// Receives the values: value number i + countX * (j + countY * k) is the one of
    /// Evaluate(x + (i * stepX), y + (j * stepY), z + (k * stepZ)).
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">A count is negative.</exception>
    /// <exception cref="ArgumentException">The destination is shorter than the grid.</exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void EvaluateGrid(double x, double y, double z, double stepX, double stepY, double stepZ, int countX, int countY, int countZ, Span<double> destination)
    {
        Grid<Three>([x, y, z], [stepX, stepY, stepZ], [countX, countY, countZ], destination);
    }

    /// <summary>Evaluates four-dimensional noise on a grid.</summary>
    /// <param name="x">The first coordinate of the first point.</param>
    /// <param name="y">The second coordinate of the first point.</param>
    /// <param name="z">The third coordinate of the first point.</param>
    /// <param name="w">The fourth coordinate of the first point.</param>
    /// <param name="stepX">The distance between two points along the first axis.</param>
    /// <param name="stepY">The distance between two points along the second axis.</param>
    /// <param name="stepZ">The distance between two points along the third axis.</param>
    /// <param name="stepW">The distance between two points along the fourth axis.</param>
    /// <param name="countX">The number of points along the first axis.</param>
    /// <param name="countY">The number of points along the second axis.</param>
    /// <param name="countZ">The number of points along the third axis.</param>
    /// <param name="countW">The number of points along the fourth axis.</param>
    /// <param name="destination">
    /// Receives the values: value number i + countX * (j + countY * (k + countZ * l)) is the one of
    /// Evaluate(x + (i * stepX), y + (j * stepY), z + (k * stepZ), w + (l * stepW)).
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">A count is negative.</exception>
    /// <exception cref="ArgumentException">The destination is shorter than the grid.</exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void EvaluateGrid(double x, double y, double z, double w, double stepX, double stepY, double stepZ, double stepW, int countX, int countY, int countZ, int countW, Span<double> destination)
    {
        Grid<Four>([x, y, z, w], [stepX, stepY, stepZ, stepW], [countX, countY, countZ, countW], destination);
    }

    private void Grid<T>(ReadOnlySpan<double> origin, ReadOnlySpan<double> step, ReadOnlySpan<int> count, Span<double> destination)
        where T : struct, IDimension
    {
        const int AxisX = 0;
        const int AxisY = 1;
        const int AxisZ = 2;
        const int AxisW = 3;
        const int NoPoints = 0;
        bool empty = false;
        for (int axis = 0; axis < count.Length; axis++)
        {
            string name = axis switch
            {
                AxisX => "countX",
                AxisY => "countY",
                AxisZ => "countZ",
                AxisW => "countW",
                _ => throw new UnreachableException(),
            };
            ArgumentOutOfRangeException.ThrowIfNegative(count[axis], name);
            empty |= count[axis] == NoPoints;
        }

        // UGG override: UGG3105
        // Why: A grid with a count of 0 has no point, so there is nothing to write and nothing is lost.
        if (empty)
        {
            return;
        }

        long points = 1;
        foreach (int along in count)
        {
            // Checked after every factor, so that the product never passes what a long holds.
            points *= along;
            CheckPoints(points, destination);
        }

        Sweep<T>(instanceSeed, origin, step, count, destination[..(int)points]);
    }

    private static void CheckPoints(long points, Span<double> destination)
    {
        if (points > destination.Length)
        {
            throw new ArgumentException("The destination is shorter than the number of points.", nameof(destination));
        }
    }

    private static void CheckCoordinates(ReadOnlySpan<double> coordinates, int points, Span<double> destination, string name)
    {
        if (coordinates.Length != points)
        {
            throw new ArgumentException("The coordinate spans must have the same length.", name);
        }

        if (coordinates.Overlaps(destination[..points], out int offset) && offset != 0)
        {
            throw new ArgumentException("The destination must not overlap a coordinate span at another position.", name);
        }
    }
}
