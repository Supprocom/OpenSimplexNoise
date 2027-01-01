using System.Globalization;

using SecondImplementation;

using Xunit.Abstractions;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks the output range at the largest values a search has found, and the 4D cap.</summary>
/// <remarks>Each value is the second implementation's. Without the cap the 4D points give 1.0075 and -1.0342.</remarks>
/// <param name="output">Where the counts around the cap are written.</param>
public sealed class RangeTests(ITestOutputHelper output)
{
    private const int PointsAround = 100_000;

    /// <summary>The largest 2D and 3D values found stay inside -1 to 1.</summary>
    /// <param name="seed">The seed.</param>
    /// <param name="point">The point.</param>
    /// <param name="value">The value bits.</param>
    [Theory]
    [InlineData(2L, new[] { 895.7578710779876, 473.8033492770724 }, 0x3FEBB59EACEA6EB8UL)]
    [InlineData(-819170389982960831L, new[] { 165.4483053081613, 131.44830531708308, 973.4225302979877 }, 0xBFEF96B458678D94UL)]
    public void LargestValuesStayInRange(long seed, double[] point, ulong value)
    {
        ArgumentNullException.ThrowIfNull(point);

        var call = new SingleCall(seed);

        call.AssertGives(value.ToString("X16", CultureInfo.InvariantCulture), point);
        Assert.InRange(Math.Abs(call.Evaluate(point)), 0.86, 0.99);
    }

    /// <summary>Gives exactly 1 or -1 where the 4D sum passes them.</summary>
    /// <param name="seed">The seed.</param>
    /// <param name="point">The point.</param>
    /// <param name="value">1 or -1.</param>
    [Theory]
    [InlineData(845L, new[] { -134.85901224677002, -335.83412853492183, -372.8781939429535, 79.12180604761829 }, 1.0)]
    [InlineData(4174949319883218609L, new[] { 37865547.212438785, -53102123.76918127, -72080420.76918125, 26915305.23081867 }, -1.0)]
    public void FourDimensionalValuesAreCapped(long seed, double[] point, double value)
    {
        ArgumentNullException.ThrowIfNull(point);

        new SingleCall(seed).AssertGives(SingleCall.Describe(value), point);
    }

    /// <summary>Gives the second implementation's bits around the capped points: inside, at and outside the cap.</summary>
    /// <param name="seed">The seed.</param>
    /// <param name="point">The point.</param>
    [Theory]
    [InlineData(845L, new[] { -134.85901224677002, -335.83412853492183, -372.8781939429535, 79.12180604761829 })]
    [InlineData(4174949319883218609L, new[] { 37865547.212438785, -53102123.76918127, -72080420.76918125, 26915305.23081867 })]
    public void OutputBitsMatchAroundTheCap(long seed, double[] point)
    {
        ArgumentNullException.ThrowIfNull(point);

        var call = new SingleCall(seed);
        ulong state = 0xA4093822299F31D0;
        double[] near = new double[point.Length];
        int capped = 0;
        int justInside = 0;

        for (int sample = 0; sample < PointsAround; sample++)
        {
            // Half of the points are within 0.2 on each axis, half within 0.002, where the cap is.
            double width = sample % 2 == 0 ? 0.4 : 0.004;
            for (int axis = 0; axis < point.Length; axis++)
            {
                near[axis] = point[axis] + ((Random64.Unit(ref state) - 0.5) * width);
            }

            double expected = SecondNoise.Evaluate(seed, near);
            call.AssertGives(SingleCall.Describe(expected), near);
            double size = Math.Abs(expected);
            Assert.InRange(size, 0.0, 1.0);
            capped += size >= 1.0 ? 1 : 0;
            justInside += size is > 0.99 and < 1.0 ? 1 : 0;
        }

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"seed {seed}: {PointsAround} points, {capped} at the cap, {justInside} above 0.99 inside it, {PointsAround - capped - justInside} lower"));
        Assert.InRange(capped, 1, PointsAround - 1);
        Assert.InRange(justInside, 1, PointsAround - 1);
    }
}
