using System.Buffers.Binary;
using System.Security.Cryptography;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks output bits of seeded instances, their independence, and that evaluating takes no managed memory.</summary>
public sealed class AllocationFreeApiTests
{
    private const long Seed = 123456;

    /// <summary>Keeps the samples at negative coordinates.</summary>
    /// <param name="seed">The seed.</param>
    /// <param name="expected2D">The two-dimensional output bits.</param>
    /// <param name="expected3D">The three-dimensional output bits.</param>
    /// <param name="expected4D">The four-dimensional output bits.</param>
    [Theory]
    [InlineData(0L, 0x3FC8BF18A81FD03EUL, 0x3FBEF5C48791C5C2UL, 0x3FB17D7D83B38F0CUL)]
    [InlineData(-1L, 0xBFD60EADDB7AEB90UL, 0xBF990EAF03B5997BUL, 0xBF91BCCAE6C95B0DUL)]
    [InlineData(123456L, 0x3FD56F8CB0714345UL, 0x3FDC4CC04597DB74UL, 0xBF8A045DE631D48DUL)]
    [InlineData(long.MinValue, 0x3FC4A77D01D94C9BUL, 0x3FCAA1EDEAF03CA2UL, 0xBF9CBDA1214581E1UL)]
    [InlineData(long.MaxValue, 0xBFE33FD5B66E24F4UL, 0x3F9A69AFBE594EA1UL, 0xBFCBCC3DAC89F21EUL)]
    public void KeepsNegativeCoordinateBits(long seed, ulong expected2D, ulong expected3D, ulong expected4D)
    {
        var noise = new Noise(seed);

        AssertBits(expected2D, noise.Evaluate(-0.125, -17.5));
        AssertBits(expected3D, noise.Evaluate(-0.125, -17.5, -2048.75));
        AssertBits(expected4D, noise.Evaluate(-0.125, -17.5, -2048.75, -65_535.5));
    }

    /// <summary>Keeps the samples at large finite coordinates.</summary>
    /// <param name="seed">The seed.</param>
    /// <param name="expected2D">The two-dimensional output bits.</param>
    /// <param name="expected3D">The three-dimensional output bits.</param>
    /// <param name="expected4D">The four-dimensional output bits.</param>
    [Theory]
    [InlineData(0L, 0xBFDBBE994BAFA7D2UL, 0x3FD16DD70742BE4AUL, 0xBFE004B6A2DB4612UL)]
    [InlineData(-1L, 0x3FC01499DAFFB43AUL, 0x3F8C7ACBFA692406UL, 0x3FC17A11C834873CUL)]
    [InlineData(123456L, 0xBFC93EC415C9882BUL, 0x3FC78B92A0DA235FUL, 0xBFC07FC98458F9C0UL)]
    [InlineData(long.MinValue, 0xBFC93EC415C9882AUL, 0xBF7245D30AE8F288UL, 0xBFC513B5C2E9A19EUL)]
    [InlineData(long.MaxValue, 0xBFDD73E4C415C988UL, 0x3FD0B868D54D5B76UL, 0xBFD124D831A94835UL)]
    public void KeepsLargeCoordinateBits(long seed, ulong expected2D, ulong expected3D, ulong expected4D)
    {
        var noise = new Noise(seed);

        AssertBits(expected2D, noise.Evaluate(1_000_000_000.25, -999_999_999.75));
        AssertBits(expected3D, noise.Evaluate(1_000_000_000.25, -999_999_999.75, 536_870_911.5));
        AssertBits(expected4D, noise.Evaluate(1_000_000_000.25, -999_999_999.75, 536_870_911.5, -268_435_455.25));
    }

    /// <summary>Keeps the samples at the origin.</summary>
    /// <param name="seed">The seed.</param>
    /// <param name="expected3D">The three-dimensional output bits.</param>
    /// <param name="expected4D">The four-dimensional output bits.</param>
    [Theory]
    [InlineData(0L, 0xB26E57D19AECF1E9UL, 0xB37BF98A295718C0UL)]
    [InlineData(-1L, 0xB2774D0C6D5BF60DUL, 0x3392051297E94582UL)]
    [InlineData(123456L, 0xB2914B643EF6E300UL, 0x338650D43DA8874AUL)]
    [InlineData(long.MinValue, 0x32744C3856296C87UL, 0xB39C7631B8111BBCUL)]
    [InlineData(long.MaxValue, 0x3281A82E65130E15UL, 0x339D5E29624132E2UL)]
    public void KeepsZeroCoordinateBits(long seed, ulong expected3D, ulong expected4D)
    {
        var noise = new Noise(seed);

        AssertBits(0, noise.Evaluate(0.0, 0.0));
        AssertBits(expected3D, noise.Evaluate(0.0, 0.0, 0.0));
        AssertBits(expected4D, noise.Evaluate(0.0, 0.0, 0.0, 0.0));
    }

    /// <summary>Keeps the hash of 75,000 deterministic samples.</summary>
    [Fact]
    public void KeepsCorpusHash()
    {
        const string expectedHash = "C76F544B01CDE19292A17C7DD9D1137EA80C1D5F252401EC0FACB192D760083E";
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ulong state = 0xD1B54A32D192ED03;

        for (int sample = 0; sample < 25_000; sample++)
        {
            var noise = new Noise(unchecked((long)Random64.Next(ref state)));
            double x = Coordinate(ref state);
            double y = Coordinate(ref state);
            double z = Coordinate(ref state);
            double w = Coordinate(ref state);

            Append(hash, noise.Evaluate(x, y));
            Append(hash, noise.Evaluate(x, y, z));
            Append(hash, noise.Evaluate(x, y, z, w));
        }

        Assert.Equal(expectedHash, Convert.ToHexString(hash.GetHashAndReset()));
    }

    /// <summary>Preserves the published exception behavior for extreme coordinates.</summary>
    [Fact]
    public void PreservesPublishedExtremeBehavior()
    {
        var noise = new Noise(Seed);

        _ = Assert.Throws<IndexOutOfRangeException>(() => noise.Evaluate(double.MaxValue, double.MinValue));
        _ = Assert.Throws<IndexOutOfRangeException>(() => noise.Evaluate(double.MaxValue, double.MinValue, double.MaxValue));
        _ = Assert.Throws<IndexOutOfRangeException>(
            () => noise.Evaluate(double.MaxValue, double.MinValue, double.MaxValue, double.MinValue));
        _ = Assert.Throws<IndexOutOfRangeException>(() => noise.Evaluate(2_147_000_000.25, -2_146_999_999.75, 1_073_500_000.5));
        _ = Assert.Throws<IndexOutOfRangeException>(
            () => noise.Evaluate(2_147_000_000.25, -2_146_999_999.75, 1_073_500_000.5, -536_750_000.25));
    }

    /// <summary>Checks that the type has no static initializer and the first calls allocate no managed bytes.</summary>
    [Fact]
    public void TypeHasNoInitializerAndFirstCallsAllocateNoManagedBytes()
    {
        Assert.Null(typeof(Noise).TypeInitializer);
        var noise = new Noise(Seed);

        _ = GC.GetAllocatedBytesForCurrentThread();
        long before = GC.GetAllocatedBytesForCurrentThread();
        double total = noise.Evaluate(-0.125, -17.5);
        total += noise.Evaluate(-0.125, -17.5, -2048.75);
        total += noise.Evaluate(-0.125, -17.5, -2048.75, -65_535.5);
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
        Assert.NotEqual(0.0, total);
    }

    /// <summary>Checks that sampling instances of many seeds allocates no managed bytes.</summary>
    [Fact]
    public void ManySeedsAllocateNoManagedBytes()
    {
        Noise[] instances = [.. Enumerable.Range(-500, 1_000).Select(seed => new Noise(seed))];
        _ = instances[0].Evaluate(12.5, -4.25, 8.0, 0.5);

        long before = GC.GetAllocatedBytesForCurrentThread();
        double total = 0.0;
        foreach (Noise noise in instances)
        {
            total += noise.Evaluate(12.5, -4.25);
            total += noise.Evaluate(12.5, -4.25, 8.0);
            total += noise.Evaluate(12.5, -4.25, 8.0, 0.5);
        }

        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
        Assert.NotEqual(0.0, total);
    }

    /// <summary>Single calls after the first allocate no managed bytes.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void SingleCallsAllocateNoManagedBytes(int dimensions)
    {
        var noise = new Noise(Seed);
        _ = CallOnce(noise, dimensions, 0.3);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int call = 0; call < 10_000; call++)
        {
            _ = CallOnce(noise, dimensions, call * 0.037);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>Calls for a list of points after the first allocate no managed bytes.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ListCallsAllocateNoManagedBytes(int dimensions)
    {
        var noise = new Noise(Seed);
        double[] c = [.. Enumerable.Range(0, 1_001).Select(i => i * 0.037)];
        double[] values = new double[c.Length];
        CallList(noise, dimensions, c, values);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int call = 0; call < 100; call++)
        {
            CallList(noise, dimensions, c, values);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>Grid calls after the first allocate no managed bytes, with small and large steps.</summary>
    /// <param name="dimensions">The number of coordinates.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void GridCallsAllocateNoManagedBytes(int dimensions)
    {
        var noise = new Noise(Seed);
        double[] values = new double[4_096];
        CallGrid(noise, dimensions, 0.02, values);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int call = 0; call < 100; call++)
        {
            CallGrid(noise, dimensions, call % 2 == 0 ? 0.02 : 1.7, values);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>Evaluating a second instance changes nothing for the first.</summary>
    [Fact]
    public void InstancesRemainIndependent()
    {
        var first = new Noise(Seed);
        ulong expected = BitConverter.DoubleToUInt64Bits(first.Evaluate(12.5, -4.25, 8.0, 0.5));
        ulong other = BitConverter.DoubleToUInt64Bits(new Noise(-987654321).Evaluate(12.5, -4.25, 8.0, 0.5));

        Assert.NotEqual(expected, other);
        AssertBits(expected, first.Evaluate(12.5, -4.25, 8.0, 0.5));
    }

    private static double CallOnce(Noise noise, int dimensions, double at)
    {
        return dimensions switch
        {
            2 => noise.Evaluate(at, 0.7),
            3 => noise.Evaluate(at, 0.7, 1.9),
            _ => noise.Evaluate(at, 0.7, 1.9, 2.3),
        };
    }

    private static void CallList(Noise noise, int dimensions, double[] c, double[] values)
    {
        switch (dimensions)
        {
            case 2:
                noise.Evaluate(c, c, values);
                break;
            case 3:
                noise.Evaluate(c, c, c, values);
                break;
            default:
                noise.Evaluate(c, c, c, c, values);
                break;
        }
    }

    // 4,096 points in every dimension.
    private static void CallGrid(Noise noise, int dimensions, double step, double[] values)
    {
        switch (dimensions)
        {
            case 2:
                noise.EvaluateGrid(1.0, 2.0, step, step, 64, 64, values);
                break;
            case 3:
                noise.EvaluateGrid(1.0, 2.0, 3.0, step, step, step, 16, 16, 16, values);
                break;
            default:
                noise.EvaluateGrid(1.0, 2.0, 3.0, 4.0, step, step, step, step, 8, 8, 8, 8, values);
                break;
        }
    }

    private static void Append(IncrementalHash hash, double value)
    {
        Span<byte> bits = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bits, BitConverter.DoubleToUInt64Bits(value));
        hash.AppendData(bits);
    }

    private static double Coordinate(ref ulong state)
    {
        long whole = (long)(Random64.Next(ref state) % 2_000_001UL) - 1_000_000L;
        double fraction = (Random64.Next(ref state) & 0xFFFFUL) / 65_536.0;
        return whole + fraction;
    }

    private static void AssertBits(ulong expected, double actual)
    {
        Assert.Equal(expected, BitConverter.DoubleToUInt64Bits(actual));
    }
}
