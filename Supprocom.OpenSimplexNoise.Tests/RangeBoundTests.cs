using System.Diagnostics;
using System.Globalization;

using SecondImplementation;

using Xunit.Abstractions;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Proves that no 2D or 3D value is larger than 1 or smaller than -1, for any seed and any point.</summary>
/// <remarks>
/// <para>
/// A value is NORM times a sum over lattice points of attn^4 times (gradient . d), with attn = 2 - |d|^2 where that is
/// positive. In cell coordinates t a lattice point at offset o has r = t - o and d = r + SQUISH * (sum of r) on every
/// axis, so |d|^2 = |r|^2 + (sum of r)^2 and gradient . d = h . r with h = gradient + SQUISH * (sum of its components).
/// </para>
/// <para>
/// Over a box of cell coordinates every lattice point is bounded on its own: by its largest attn in the box, and by the
/// largest h . r over every gradient of the list, or 0. No hash takes part, so the bound holds for every seed. A box
/// whose bound is at most the target is done; any other is halved on every axis. When none is left, the sum is at most
/// the target everywhere. The smallest value is covered too, because the list holds -g for every gradient g.
/// </para>
/// <para>
/// A lattice point left out of a box's list has attn at most 0 in the whole box, so it adds nothing to any sum there.
/// </para>
/// <para>
/// The box. The computed cell coordinates of a point can lie a little outside 0 to 1, so the boxes cover
/// -1/65536 to 1 + 1/65536. Why that is enough: a point has a term only if the computed distances d0 from its cell are
/// below 20, and then, because cell numbers and their total are 32 bit, every coordinate is below 2^32 in size. That
/// takes in the edges of the supported range, 1.85 billion in 2D and 1.43 billion in 3D, where a coordinate itself is
/// only exact to about 2^-22. The test adds up the errors at 2^32: of the sum of the coordinates, of its product with
/// STRETCH, of STRETCH not being exactly the inverse of SQUISH, of the stretched coordinate, and of d0. A cell number or
/// total that wrapped would put t at least 2^32 / 6 away, which d0 below 20 rules out.
/// </para>
/// <para>
/// The operations. The target is 1 / NORM less a margin, derived in the test from the number of operations: the errors
/// of each d, attn, dot product and term, of adding the terms one at a time, once for the value the library computes and
/// once for the bound computed here, and a last rounding of value * NORM.
/// </para>
/// </remarks>
/// <param name="output">Where the bound, the number of boxes and the time are written.</param>
public sealed class RangeBoundTests(ITestOutputHelper output)
{
    /// <summary>Half the distance between 1 and the next double: the largest relative error of one operation.</summary>
    private const double Unit = 1.0 / (1L << 53);

    /// <summary>How far the boxes reach outside the unit cell.</summary>
    private const double Outside = 1.0 / 65536;

    /// <summary>Every coordinate of a point that has a term is below this in size.</summary>
    private const double Coordinate = 4294967296.0;

    /// <summary>The largest possible sum, times the scale and with rounding, is at most 1.</summary>
    /// <param name="n">The number of coordinates.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void NoValueCanPassOne(int n)
    {
        var clock = Stopwatch.StartNew();
        var proof = new Proof(n);

        double width = proof.ErrorOfCellCoordinates();
        Assert.True(
            width <= Outside,
            string.Create(CultureInfo.InvariantCulture, $"Cell coordinates can be off by {width:R}, more than the boxes reach outside the cell."));

        proof.Run();

        double sum = proof.LargestAccepted + proof.Margin;
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{n}D: sum at most {sum:F9} of {1 / proof.Scale:F0}, value at most {sum * proof.Scale:F9}; largest sum seen with free gradients {proof.LargestSeen:F6}; {proof.Boxes} boxes; margin {proof.Margin:R}; cell coordinates off by at most {width:R}; {clock.Elapsed.TotalSeconds:F2} s"));
        Assert.True(sum * proof.Scale <= 1, "The bound does not stay at or below 1.");
    }

    private sealed class Proof
    {
        private readonly int dimensions;
        private readonly int count;
        private readonly double squish;
        private readonly double stretch;
        private readonly double radius;
        private readonly double[] h;
        private readonly double[] positive;
        private readonly double[] atOffset;
        private readonly int[] offsets;
        private readonly int points;
        private readonly double target;

        internal Proof(int n)
        {
            SecondNoise.AssertConstants();
            dimensions = n;
            ReadOnlySpan<sbyte> list = n == 2 ? SecondNoise.Gradients2 : SecondNoise.Gradients3;
            squish = n == 2 ? SecondNoise.Squish2 : SecondNoise.Squish3;
            stretch = n == 2 ? SecondNoise.Stretch2 : SecondNoise.Stretch3;
            Scale = n == 2 ? SecondNoise.Norm2 : SecondNoise.Norm3;
            radius = SecondNoise.Two;
            count = list.Length / n;
            AssertSymmetric(list);

            h = new double[count * n];
            positive = new double[count];
            (double longest, double sides) = Transform(list);
            offsets = ReachingOffsets();
            points = offsets.Length / n;
            atOffset = OffsetProducts();

            Margin = MarginOfOperations(longest, sides);
            double largest = 1 / Scale;
            target = (largest * (1 - (4 * Unit))) - Margin;
        }

        internal double Scale { get; }

        internal double Margin { get; }

        internal double LargestAccepted { get; private set; }

        internal double LargestSeen { get; private set; }

        internal long Boxes { get; private set; }

        /// <summary>Fills h and the sum of its positive components; gives the longest gradient and the largest sum of sides.</summary>
        /// <param name="list">The gradients, one component in each entry, one gradient after another.</param>
        private (double Longest, double Sides) Transform(ReadOnlySpan<sbyte> list)
        {
            int n = dimensions;
            double longest = 0;
            double sides = 0;
            for (int g = 0; g < count; g++)
            {
                double total = 0;
                double squares = 0;
                double absolute = 0;
                for (int i = 0; i < n; i++)
                {
                    total += list[(g * n) + i];
                    squares += list[(g * n) + i] * list[(g * n) + i];
                    absolute += Math.Abs((int)list[(g * n) + i]);
                }

                longest = Math.Max(longest, Math.Sqrt(squares));
                sides = Math.Max(sides, absolute);
                for (int i = 0; i < n; i++)
                {
                    h[(g * n) + i] = list[(g * n) + i] + (squish * total);
                    positive[g] += Math.Max(h[(g * n) + i], 0);
                }
            }

            return (longest, sides);
        }

        /// <summary>Every offset of -8..8 whose point can reach the root box.</summary>
        private int[] ReachingOffsets()
        {
            int n = dimensions;
            var found = new List<int>();
            int codes = n == 2 ? 17 * 17 : 17 * 17 * 17;
            Span<double> low = stackalloc double[3];
            low.Fill(-Outside);
            Span<int> o = stackalloc int[3];
            for (int code = 0; code < codes; code++)
            {
                for (int i = 0, rest = code; i < n; i++, rest /= 17)
                {
                    o[i] = (rest % 17) - 8;
                }

                if (LargestAttn(o[..n], low, 1 + (2 * Outside)) > 0)
                {
                    found.AddRange(o[..n]);
                }
            }

            return [.. found];
        }

        /// <summary>h . o for every lattice point and gradient.</summary>
        private double[] OffsetProducts()
        {
            int n = dimensions;
            double[] products = new double[points * count];
            for (int j = 0; j < points; j++)
            {
                for (int g = 0; g < count; g++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        products[(j * count) + g] += h[(g * n) + i] * offsets[(j * n) + i];
                    }
                }
            }

            return products;
        }

        /// <summary>How far the computed cell coordinates of a point with a term can lie outside 0 to 1.</summary>
        internal double ErrorOfCellCoordinates()
        {
            int n = dimensions;
            double residual = Math.Abs(stretch + (squish / (1 + (n * squish))));
            double sum = n * Coordinate;
            double ofSum = (n - 1) * Unit * sum;
            double ofProduct = (Math.Abs(stretch) * ofSum) + (Unit * Math.Abs(stretch) * sum);
            double ofConstant = (residual + (2 * Unit)) * sum;
            const double ofStretched = Unit * 2 * Coordinate;

            // d0: total * SQUISH, the cell number plus that, and the coordinate less that.
            const double ofOrigin = Unit * (Coordinate + Coordinate + 20);

            // (I + SQUISH J) inverse = I + STRETCH J carries the error of d0 to the cell coordinates.
            return ofProduct + ofConstant + ofStretched + ((1 + (n * Math.Abs(stretch))) * ofOrigin);
        }

        internal void Run()
        {
            Span<double> low = stackalloc double[3];
            low.Fill(-Outside);
            Span<int> all = stackalloc int[points];
            for (int j = 0; j < points; j++)
            {
                all[j] = j;
            }

            Split(low, 1 + (2 * Outside), all, 1);
        }

        private double MarginOfOperations(double longest, double sides)
        {
            int n = dimensions;
            double squared = Math.Abs((2 * squish) + (n * squish * squish) - 1) + (4 * Unit);
            double largestDot = Math.Sqrt(radius) * longest;
            double largestTerm = 16 * largestDot;

            // d = d0 + (-o - S * SQUISH): three operations on numbers below 16.
            const double ofD = 32 * Unit;

            // attn: n products and n subtractions on numbers up to 2, the errors of d, and |d|^2 = |r|^2 + (sum r)^2.
            double ofAttn = (4 * n * Unit) + (2 * Math.Sqrt(radius * n) * ofD) + (radius * squared);
            double ofDot = (2 * n * Unit * sides * Math.Sqrt(radius)) + (sides * ofD);

            // attn^4 changes by at most 4 * 2^3 = 32 times the change of attn; a2, a2 * a2 and the term round once each.
            double ofTerm = (32 * ofAttn * largestDot) + (16 * ofDot) + (4 * Unit * largestTerm);

            // The terms are added one at a time: each addition rounds a number no larger than all of them.
            double once = (points * ofTerm) + (points * points * Unit * largestTerm);
            return 2 * once;
        }

        private void AssertSymmetric(ReadOnlySpan<sbyte> list)
        {
            int n = dimensions;
            var held = new HashSet<(int, int, int)>();
            for (int g = 0; g < count; g++)
            {
                held.Add((list[g * n], list[(g * n) + 1], n == 3 ? list[(g * n) + 2] : 0));
            }

            foreach ((int a, int b, int c) in held)
            {
                Assert.Contains((-a, -b, -c), held);
                Assert.Contains((b, a, c), held);
                if (n == 3)
                {
                    Assert.Contains((a, c, b), held);
                }
            }
        }

        private double LargestAttn(ReadOnlySpan<int> o, ReadOnlySpan<double> low, double size)
        {
            double squares = 0;
            double sumLow = 0;
            double sumHigh = 0;
            for (int i = 0; i < o.Length; i++)
            {
                double a = low[i] - o[i];
                double b = a + size;
                double nearest = a > 0 ? a : Math.Min(b, 0);
                squares += nearest * nearest;
                sumLow += a;
                sumHigh += b;
            }

            double s = sumLow > 0 ? sumLow : Math.Min(sumHigh, 0);
            return radius - squares - (s * s);
        }

        /// <summary>The bound of a box; with size 0, the sum at a point when every lattice point takes its best gradient.</summary>
        /// <param name="low">The lowest corner of the box.</param>
        /// <param name="size">The length of its sides.</param>
        /// <param name="list">The lattice points that can reach a box around this one.</param>
        /// <param name="keep">Receives the lattice points that can reach this box.</param>
        /// <param name="kept">How many those are.</param>
        /// <returns>The bound on the sum in the box.</returns>
        private double Upper(ReadOnlySpan<double> low, double size, ReadOnlySpan<int> list, Span<int> keep, out int kept)
        {
            int n = dimensions;
            Span<double> corner = stackalloc double[count];
            for (int g = 0; g < count; g++)
            {
                double v = size * positive[g];
                for (int i = 0; i < n; i++)
                {
                    v += h[(g * n) + i] * low[i];
                }

                corner[g] = v;
            }

            double total = 0;
            kept = 0;
            foreach (int j in list)
            {
                double attn = LargestAttn(offsets.AsSpan(j * n, n), low, size);
                if (attn <= 0)
                {
                    continue;
                }

                keep[kept++] = j;
                ReadOnlySpan<double> shift = atOffset.AsSpan(j * count, count);
                double best = 0;
                for (int g = 0; g < shift.Length; g++)
                {
                    double dot = corner[g] - shift[g];
                    best = dot > best ? dot : best;
                }

                double a2 = attn * attn;
                total += a2 * a2 * best;
            }

            return total;
        }

        private void Split(ReadOnlySpan<double> low, double size, ReadOnlySpan<int> list, int depth)
        {
            int n = dimensions;
            double half = size / 2;
            Span<double> child = stackalloc double[3];
            Span<double> middle = stackalloc double[3];
            Span<int> keep = stackalloc int[list.Length];
            Span<int> unused = stackalloc int[list.Length];
            for (int code = 0; code < 1 << n; code++)
            {
                bool outside = false;
                for (int i = 0; i < n; i++)
                {
                    child[i] = low[i] + (((code >> i) & 1) != 0 ? half : 0);
                    middle[i] = child[i] + (half / 2);
                }

                // By the symmetry of the axes only t1 >= t2 >= t3 needs looking at.
                for (int i = 0; i + 1 < n; i++)
                {
                    outside |= child[i] + half < child[i + 1];
                }

                if (outside)
                {
                    continue;
                }

                Boxes++;
                double bound = Upper(child, half, list, keep, out int kept);
                if (bound <= target)
                {
                    LargestAccepted = Math.Max(LargestAccepted, bound);
                    continue;
                }

                if (bound > LargestSeen)
                {
                    double here = Upper(middle, 0, keep[..kept], unused, out _);
                    LargestSeen = Math.Max(LargestSeen, here);
                    Assert.True(
                        here <= target,
                        string.Create(CultureInfo.InvariantCulture, $"A sum of {here:R} is above the target {target:R} at cell coordinates {string.Join(", ", middle[..n].ToArray())}."));
                }

                Assert.True(depth < 30, string.Create(CultureInfo.InvariantCulture, $"After 30 halvings a box's bound is still {bound:R}."));
                Split(child, half, keep[..kept], depth + 1);
            }
        }
    }
}
