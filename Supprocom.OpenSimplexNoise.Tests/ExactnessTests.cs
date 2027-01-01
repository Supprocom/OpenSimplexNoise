namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Pins output bits for seed 123456 and the behavior at extreme input.</summary>
public sealed class ExactnessTests
{
    private readonly SingleCall _call = new(123456);

    /// <summary>Keeps the samples of 2, 3 and 4 coordinates.</summary>
    /// <param name="point">The point.</param>
    /// <param name="bits">The value bits.</param>
    [Theory]
    [InlineData(new[] { 0.0, 0.0 }, 0x0000000000000000UL)]
    [InlineData(new[] { -0.125, -17.5 }, 0x3FD56F8CB0714345UL)]
    [InlineData(new[] { 1_000_000_000.25, -999_999_999.75 }, 0xBFC93EC415C9882BUL)]
    [InlineData(new[] { double.Epsilon, -double.Epsilon }, 0xB30310572620AE4BUL)]
    [InlineData(new[] { 0.0, 0.0, 0.0 }, 0xB2914B643EF6E300UL)]
    [InlineData(new[] { -0.125, -17.5, -2048.75 }, 0x3FDC4CC04597DB74UL)]
    [InlineData(new[] { 1_000_000_000.25, -999_999_999.75, 536_870_911.5 }, 0x3FC78B92A0DA235FUL)]
    [InlineData(new[] { double.Epsilon, -double.Epsilon, double.Epsilon }, 0xB2AEC6A5B21F7B70UL)]
    [InlineData(new[] { 0.0, 0.0, 0.0, 0.0 }, 0x338650D43DA8874AUL)]
    [InlineData(new[] { -0.125, -17.5, -2048.75, -65_535.5 }, 0xBF8A045DE631D48DUL)]
    [InlineData(new[] { 1_000_000_000.25, -999_999_999.75, 536_870_911.5, -268_435_455.25 }, 0xBFC07FC98458F9C0UL)]
    [InlineData(new[] { double.Epsilon, -double.Epsilon, double.Epsilon, -double.Epsilon }, 0x338650D43DA8874AUL)]
    public void KeepsItsBits(double[] point, ulong bits)
    {
        Assert.Equal(bits, BitConverter.DoubleToUInt64Bits(_call.Evaluate(point)));
    }

    /// <summary>Throws at the largest finite coordinates.</summary>
    /// <param name="point">The point.</param>
    [Theory]
    [InlineData(new[] { double.MaxValue, double.MinValue })]
    [InlineData(new[] { double.MaxValue, double.MinValue, double.MaxValue })]
    [InlineData(new[] { double.MaxValue, double.MinValue, double.MaxValue, double.MinValue })]
    public void ExtremeInputThrows(double[] point)
    {
        _ = Assert.Throws<IndexOutOfRangeException>(() => _call.Evaluate(point));
    }
}
