namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Pins output bits for seed 123456 and the behavior at extreme input.</summary>
public sealed class ExactnessTests
{
    private readonly global::Supprocom.OpenSimplexNoise.OpenSimplexNoise _noise = new(123456);

    /// <summary>Keeps the two-dimensional samples.</summary>
    [Fact]
    public void Evaluate2DKeepsItsBits()
    {
        AssertBits(0x0000000000000000, _noise.Evaluate(0.0, 0.0));
        AssertBits(0x3FD56F8CB0714345, _noise.Evaluate(-0.125, -17.5));
        AssertBits(0xBFC93EC415C9882B, _noise.Evaluate(1_000_000_000.25, -999_999_999.75));
        AssertBits(0xB30310572620AE4B, _noise.Evaluate(double.Epsilon, -double.Epsilon));
        _ = Assert.Throws<IndexOutOfRangeException>(() => _noise.Evaluate(double.MaxValue, double.MinValue));
    }

    /// <summary>Keeps the three-dimensional samples.</summary>
    [Fact]
    public void Evaluate3DKeepsItsBits()
    {
        AssertBits(0xB2914B643EF6E300, _noise.Evaluate(0.0, 0.0, 0.0));
        AssertBits(0x3FDC4CC04597DB74, _noise.Evaluate(-0.125, -17.5, -2048.75));
        AssertBits(0x3FC78B92A0DA235F, _noise.Evaluate(1_000_000_000.25, -999_999_999.75, 536_870_911.5));
        AssertBits(0xB2AEC6A5B21F7B70, _noise.Evaluate(double.Epsilon, -double.Epsilon, double.Epsilon));
        _ = Assert.Throws<IndexOutOfRangeException>(() => _noise.Evaluate(double.MaxValue, double.MinValue, double.MaxValue));
    }

    /// <summary>Keeps the four-dimensional samples.</summary>
    [Fact]
    public void Evaluate4DKeepsItsBits()
    {
        AssertBits(0x3384EBC6F9CDFED5, _noise.Evaluate(0.0, 0.0, 0.0, 0.0));
        AssertBits(0xBF88641807CEB744, _noise.Evaluate(-0.125, -17.5, -2048.75, -65_535.5));
        AssertBits(0xBFBEEF99D826D448, _noise.Evaluate(1_000_000_000.25, -999_999_999.75, 536_870_911.5, -268_435_455.25));
        AssertBits(0x3384EBC6F9CDFED5, _noise.Evaluate(double.Epsilon, -double.Epsilon, double.Epsilon, -double.Epsilon));
        _ = Assert.Throws<IndexOutOfRangeException>(() => _noise.Evaluate(double.MaxValue, double.MinValue, double.MaxValue, double.MinValue));
    }

    private static void AssertBits(ulong expected, double actual)
    {
        Assert.Equal(expected, unchecked((ulong)BitConverter.DoubleToInt64Bits(actual)));
    }
}
