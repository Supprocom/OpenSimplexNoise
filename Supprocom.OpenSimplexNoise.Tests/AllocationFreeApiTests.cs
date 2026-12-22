using System.Buffers.Binary;
using System.Security.Cryptography;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks caller-owned state, output bits, validation, and managed allocation behavior.</summary>
public sealed class AllocationFreeApiTests
{
    private const int StateLength = (Noise.PermutationTableLength * 4) + Noise.SourceScratchLength;

    /// <summary>Writes the marker, the seed and zeros into each table and clears the scratch buffer.</summary>
    /// <param name="seed">The seed.</param>
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(123456L)]
    [InlineData(long.MinValue)]
    [InlineData(long.MaxValue)]
    public void InitializationWritesMarkerAndSeed(long seed)
    {
        // Longer than needed, and dirty: only the first bytes of each buffer are written.
        const int Extra = 4;
        byte[][] buffers = new byte[5][];
        for (int index = 0; index < buffers.Length; index++)
        {
            buffers[index] = new byte[Noise.PermutationTableLength + Extra];
            Array.Fill(buffers[index], (byte)0xCC);
        }

        Noise.Initialize(seed, buffers[0], buffers[1], buffers[2], buffers[3], buffers[4]);

        byte[] table = new byte[Noise.PermutationTableLength + Extra];
        "OSNV0002"u8.CopyTo(table);
        BinaryPrimitives.WriteInt64LittleEndian(table.AsSpan(8), seed);
        table.AsSpan(Noise.PermutationTableLength).Fill(0xCC);
        byte[] scratch = new byte[Noise.SourceScratchLength + Extra];
        scratch.AsSpan(Noise.SourceScratchLength).Fill(0xCC);

        Assert.Equal(table, buffers[0]);
        Assert.Equal(table, buffers[1]);
        Assert.Equal(table, buffers[2]);
        Assert.Equal(table, buffers[3]);
        Assert.Equal(scratch, buffers[4]);
    }

    /// <summary>Keeps the samples at negative coordinates.</summary>
    /// <param name="seed">The seed.</param>
    /// <param name="expected2D">The two-dimensional output bits.</param>
    /// <param name="expected3D">The three-dimensional output bits.</param>
    /// <param name="expected4D">The four-dimensional output bits.</param>
    [Theory]
    [InlineData(0L, 0x3FA25D76A2476F74UL, 0x3FBF84561D573711UL, 0x3F9B56DCCBD6028FUL)]
    [InlineData(-1L, 0x3FD26F783FC68758UL, 0x3FAA2EA0A7DF3027UL, 0xBFD13A4451B71D18UL)]
    [InlineData(123456L, 0x3FD56F8CB0714345UL, 0x3FDC4CC04597DB74UL, 0xBF88641807CEB744UL)]
    [InlineData(long.MinValue, 0xBFD7143D969819A7UL, 0x3FD459740DAE46FDUL, 0x3FD2707297974619UL)]
    [InlineData(long.MaxValue, 0x3FD7143D969819A7UL, 0xBFC215AF82F11E36UL, 0xBFA71BC4D94555ABUL)]
    public void CallerOwnedStateKeepsNegativeCoordinateBits(
        long seed,
        ulong expected2D,
        ulong expected3D,
        ulong expected4D)
    {
        Span<byte> state = stackalloc byte[StateLength];
        GetStateSpans(
            state,
            out Span<byte> permutation,
            out Span<byte> permutation2D,
            out Span<byte> permutation3D,
            out Span<byte> permutation4D,
            out Span<byte> sourceScratch);

        Noise.Initialize(
            seed,
            permutation,
            permutation2D,
            permutation3D,
            permutation4D,
            sourceScratch);

        AssertBits(expected2D, Noise.Evaluate(permutation, permutation2D, -0.125, -17.5));
        AssertBits(expected3D, Noise.Evaluate(permutation, permutation3D, -0.125, -17.5, -2048.75));
        AssertBits(
            expected4D,
            Noise.Evaluate(permutation, permutation4D, -0.125, -17.5, -2048.75, -65_535.5));
    }

    /// <summary>Keeps the samples at large finite coordinates.</summary>
    /// <param name="seed">The seed.</param>
    /// <param name="expected2D">The two-dimensional output bits.</param>
    /// <param name="expected3D">The three-dimensional output bits.</param>
    /// <param name="expected4D">The four-dimensional output bits.</param>
    [Theory]
    [InlineData(0L, 0xBFDBBE994BAFA7D2UL, 0x3FD16DD70742BE4AUL, 0xBFDE08D6715B2361UL)]
    [InlineData(-1L, 0x3FC01499DAFFB43AUL, 0x3F8C7ACBFA692406UL, 0x3FC06270ABB13EC8UL)]
    [InlineData(123456L, 0xBFC93EC415C9882BUL, 0x3FC78B92A0DA235FUL, 0xBFBEEF99D826D448UL)]
    [InlineData(long.MinValue, 0xBFC93EC415C9882AUL, 0xBF7245D30AE8F288UL, 0xBFC3C27A66BB0784UL)]
    [InlineData(long.MaxValue, 0xBFDD73E4C415C988UL, 0x3FD0B868D54D5B76UL, 0xBFD0128AAE8EB3B2UL)]
    public void CallerOwnedStateKeepsLargeCoordinateBits(
        long seed,
        ulong expected2D,
        ulong expected3D,
        ulong expected4D)
    {
        Span<byte> state = stackalloc byte[StateLength];
        GetStateSpans(
            state,
            out Span<byte> permutation,
            out Span<byte> permutation2D,
            out Span<byte> permutation3D,
            out Span<byte> permutation4D,
            out Span<byte> sourceScratch);

        Noise.Initialize(
            seed,
            permutation,
            permutation2D,
            permutation3D,
            permutation4D,
            sourceScratch);

        AssertBits(
            expected2D,
            Noise.Evaluate(permutation, permutation2D, 1_000_000_000.25, -999_999_999.75));
        AssertBits(
            expected3D,
            Noise.Evaluate(
                permutation,
                permutation3D,
                1_000_000_000.25,
                -999_999_999.75,
                536_870_911.5));
        AssertBits(
            expected4D,
            Noise.Evaluate(
                permutation,
                permutation4D,
                1_000_000_000.25,
                -999_999_999.75,
                536_870_911.5,
                -268_435_455.25));
    }

    /// <summary>Keeps the samples at the origin.</summary>
    /// <param name="seed">The seed.</param>
    /// <param name="expected2D">The two-dimensional output bits.</param>
    /// <param name="expected3D">The three-dimensional output bits.</param>
    /// <param name="expected4D">The four-dimensional output bits.</param>
    [Theory]
    [InlineData(0L, 0x0000000000000000UL, 0xB26E57D19AECF1E9UL, 0xB37A39F186C1A734UL)]
    [InlineData(-1L, 0x0000000000000000UL, 0xB2774D0C6D5BF60DUL, 0x3390E4C16E6AB12AUL)]
    [InlineData(123456L, 0x0000000000000000UL, 0xB2914B643EF6E300UL, 0x3384EBC6F9CDFED5UL)]
    [InlineData(long.MinValue, 0x0000000000000000UL, 0x32744C3856296C87UL, 0xB39AAECE9C900A00UL)]
    [InlineData(long.MaxValue, 0x0000000000000000UL, 0x3281A82E65130E15UL, 0x339B8846CC1D1FB4UL)]
    public void CallerOwnedStateKeepsZeroCoordinateBits(
        long seed,
        ulong expected2D,
        ulong expected3D,
        ulong expected4D)
    {
        Span<byte> state = stackalloc byte[StateLength];
        GetStateSpans(
            state,
            out Span<byte> permutation,
            out Span<byte> permutation2D,
            out Span<byte> permutation3D,
            out Span<byte> permutation4D,
            out Span<byte> sourceScratch);

        Noise.Initialize(
            seed,
            permutation,
            permutation2D,
            permutation3D,
            permutation4D,
            sourceScratch);

        AssertBits(expected2D, Noise.Evaluate(permutation, permutation2D, 0.0, 0.0));
        AssertBits(expected3D, Noise.Evaluate(permutation, permutation3D, 0.0, 0.0, 0.0));
        AssertBits(expected4D, Noise.Evaluate(permutation, permutation4D, 0.0, 0.0, 0.0, 0.0));
    }

    /// <summary>Keeps the hash of 75,000 deterministic samples.</summary>
    [Fact]
    public void CallerOwnedStateKeepsCorpusHash()
    {
        const string expectedHash = "8BA6D991790839ED610135C54B109DB7C4490DE5BA1C8366BEBF950CAD8147E0";
        Span<byte> stateBuffer = stackalloc byte[StateLength];
        GetStateSpans(
            stateBuffer,
            out Span<byte> permutation,
            out Span<byte> permutation2D,
            out Span<byte> permutation3D,
            out Span<byte> permutation4D,
            out Span<byte> sourceScratch);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ulong state = 0xD1B54A32D192ED03;

        for (int sample = 0; sample < 25_000; sample++)
        {
            long seed = unchecked((long)Next(ref state));
            Noise.Initialize(
                seed,
                permutation,
                permutation2D,
                permutation3D,
                permutation4D,
                sourceScratch);
            double x = Coordinate(ref state);
            double y = Coordinate(ref state);
            double z = Coordinate(ref state);
            double w = Coordinate(ref state);

            Append(hash, Noise.Evaluate(permutation, permutation2D, x, y));
            Append(hash, Noise.Evaluate(permutation, permutation3D, x, y, z));
            Append(hash, Noise.Evaluate(permutation, permutation4D, x, y, z, w));
        }

        Assert.Equal(expectedHash, Convert.ToHexString(hash.GetHashAndReset()));
    }

    /// <summary>Preserves the published exception behavior for extreme coordinates.</summary>
    [Fact]
    public void CallerOwnedStatePreservesPublishedExtremeBehavior()
    {
        byte[] permutation = new byte[Noise.PermutationTableLength];
        byte[] permutation2D = new byte[Noise.PermutationTableLength];
        byte[] permutation3D = new byte[Noise.PermutationTableLength];
        byte[] permutation4D = new byte[Noise.PermutationTableLength];
        byte[] sourceScratch = new byte[Noise.SourceScratchLength];
        Noise.Initialize(
            123456,
            permutation,
            permutation2D,
            permutation3D,
            permutation4D,
            sourceScratch);

        _ = Assert.Throws<IndexOutOfRangeException>(
            () => Noise.Evaluate(permutation, permutation2D, double.MaxValue, double.MinValue));
        _ = Assert.Throws<IndexOutOfRangeException>(
            () => Noise.Evaluate(
                permutation,
                permutation3D,
                double.MaxValue,
                double.MinValue,
                double.MaxValue));
        _ = Assert.Throws<IndexOutOfRangeException>(
            () => Noise.Evaluate(
                permutation,
                permutation4D,
                double.MaxValue,
                double.MinValue,
                double.MaxValue,
                double.MinValue));
        _ = Assert.Throws<IndexOutOfRangeException>(
            () => Noise.Evaluate(
                permutation,
                permutation3D,
                2_147_000_000.25,
                -2_146_999_999.75,
                1_073_500_000.5));
        _ = Assert.Throws<IndexOutOfRangeException>(
            () => Noise.Evaluate(
                permutation,
                permutation4D,
                2_147_000_000.25,
                -2_146_999_999.75,
                1_073_500_000.5,
                -536_750_000.25));
    }

    /// <summary>Checks that the initial calls require no managed state or allocations.</summary>
    [Fact]
    public void InitializationAndEvaluationAllocateNoManagedBytes()
    {
        Assert.Null(typeof(Noise).TypeInitializer);

        Span<byte> state = stackalloc byte[StateLength];
        GetStateSpans(
            state,
            out Span<byte> permutation,
            out Span<byte> permutation2D,
            out Span<byte> permutation3D,
            out Span<byte> permutation4D,
            out Span<byte> sourceScratch);

        _ = GC.GetAllocatedBytesForCurrentThread();
        long beforeInitialization = GC.GetAllocatedBytesForCurrentThread();
        Noise.Initialize(
            123456,
            permutation,
            permutation2D,
            permutation3D,
            permutation4D,
            sourceScratch);
        long afterInitialization = GC.GetAllocatedBytesForCurrentThread();

        double total = Noise.Evaluate(permutation, permutation2D, -0.125, -17.5);
        total += Noise.Evaluate(permutation, permutation3D, -0.125, -17.5, -2048.75);
        total += Noise.Evaluate(permutation, permutation4D, -0.125, -17.5, -2048.75, -65_535.5);
        long afterEvaluation = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, afterInitialization - beforeInitialization);
        Assert.Equal(0, afterEvaluation - afterInitialization);
        Assert.NotEqual(0.0, total);
    }

    /// <summary>Checks that repeated initialization and sampling allocate no managed bytes.</summary>
    [Fact]
    public void RepeatedInitializationAndEvaluationAllocateNoManagedBytes()
    {
        Span<byte> state = stackalloc byte[StateLength];
        GetStateSpans(
            state,
            out Span<byte> permutation,
            out Span<byte> permutation2D,
            out Span<byte> permutation3D,
            out Span<byte> permutation4D,
            out Span<byte> sourceScratch);
        Noise.Initialize(
            0,
            permutation,
            permutation2D,
            permutation3D,
            permutation4D,
            sourceScratch);
        _ = Noise.Evaluate(permutation, permutation4D, 12.5, -4.25, 8.0, 0.5);

        long before = GC.GetAllocatedBytesForCurrentThread();
        double total = 0.0;

        for (int iteration = 0; iteration < 1_000; iteration++)
        {
            Noise.Initialize(
                iteration - 500,
                permutation,
                permutation2D,
                permutation3D,
                permutation4D,
                sourceScratch);
            total += Noise.Evaluate(permutation, permutation2D, 12.5, -4.25);
            total += Noise.Evaluate(permutation, permutation3D, 12.5, -4.25, 8.0);
            total += Noise.Evaluate(permutation, permutation4D, 12.5, -4.25, 8.0, 0.5);
        }

        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
        Assert.NotEqual(0.0, total);
    }

    /// <summary>Checks that evaluating on an instance allocates no managed bytes.</summary>
    [Fact]
    public void InstanceEvaluationAllocatesNoManagedBytes()
    {
        var noise = new Noise(123456);
        double total = 0.0;
        long before = 0;

        // The first pass is not counted.
        for (int pass = 0; pass < 2; pass++)
        {
            before = GC.GetAllocatedBytesForCurrentThread();
            total += noise.Evaluate(12.5, -4.25);
            total += noise.Evaluate(12.5, -4.25, 8.0);
            total += noise.Evaluate(12.5, -4.25, 8.0, 0.5);
        }

        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
        Assert.NotEqual(0.0, total);
    }

    /// <summary>Checks that initializing one caller-owned state cannot change another.</summary>
    [Fact]
    public void CallerOwnedStatesRemainIndependent()
    {
        Span<byte> firstState = stackalloc byte[StateLength];
        Span<byte> secondState = stackalloc byte[StateLength];
        GetStateSpans(
            firstState,
            out Span<byte> firstPermutation,
            out Span<byte> firstPermutation2D,
            out Span<byte> firstPermutation3D,
            out Span<byte> firstPermutation4D,
            out Span<byte> firstScratch);
        GetStateSpans(
            secondState,
            out Span<byte> secondPermutation,
            out Span<byte> secondPermutation2D,
            out Span<byte> secondPermutation3D,
            out Span<byte> secondPermutation4D,
            out Span<byte> secondScratch);

        Noise.Initialize(
            123456,
            firstPermutation,
            firstPermutation2D,
            firstPermutation3D,
            firstPermutation4D,
            firstScratch);
        ulong expected = BitConverter.DoubleToUInt64Bits(
            Noise.Evaluate(firstPermutation, firstPermutation4D, 12.5, -4.25, 8.0, 0.5));

        Noise.Initialize(
            -987654321,
            secondPermutation,
            secondPermutation2D,
            secondPermutation3D,
            secondPermutation4D,
            secondScratch);

        Assert.False(firstPermutation.SequenceEqual(secondPermutation));
        Assert.Equal(
            expected,
            BitConverter.DoubleToUInt64Bits(
                Noise.Evaluate(firstPermutation, firstPermutation4D, 12.5, -4.25, 8.0, 0.5)));
    }

    /// <summary>Rejects invalid buffers before initialization or sampling.</summary>
    [Fact]
    public void InitializationRejectsShortOrOverlappingBuffers()
    {
        byte[] shortBuffer = new byte[Noise.PermutationTableLength - 1];
        byte[] buffer = new byte[Noise.PermutationTableLength];

        _ = Assert.Throws<ArgumentException>(
            () => Noise.Initialize(0, shortBuffer, buffer, buffer, buffer, buffer));
        _ = Assert.Throws<ArgumentException>(
            () => Noise.Initialize(0, buffer, buffer, buffer, buffer, buffer));
        _ = Assert.Throws<ArgumentException>(
            () => Noise.Evaluate(shortBuffer, buffer, 0.0, 0.0));
    }

    /// <summary>Identifies all ten overlapping pairs without modifying any buffer.</summary>
    /// <param name="first">The first overlapping buffer index.</param>
    /// <param name="second">The second overlapping buffer index.</param>
    /// <param name="parameterName">The second buffer's public parameter name.</param>
    [Theory]
    [InlineData(0, 1, "permutation2D")]
    [InlineData(0, 2, "permutation3D")]
    [InlineData(0, 3, "permutation4D")]
    [InlineData(0, 4, "sourceScratch")]
    [InlineData(1, 2, "permutation3D")]
    [InlineData(1, 3, "permutation4D")]
    [InlineData(1, 4, "sourceScratch")]
    [InlineData(2, 3, "permutation4D")]
    [InlineData(2, 4, "sourceScratch")]
    [InlineData(3, 4, "sourceScratch")]
    public void InitializationIdentifiesEveryOverlappingPairBeforeWriting(
        int first,
        int second,
        string parameterName)
    {
        byte[][] buffers =
        [
            new byte[Noise.PermutationTableLength],
            new byte[Noise.PermutationTableLength],
            new byte[Noise.PermutationTableLength],
            new byte[Noise.PermutationTableLength],
            new byte[Noise.SourceScratchLength],
        ];
        buffers[second] = buffers[first];

        _ = Assert.Throws<ArgumentException>(
            parameterName,
            () => Noise.Initialize(0, buffers[0], buffers[1], buffers[2], buffers[3], buffers[4]));
        Assert.All(buffers, buffer => Assert.All(buffer, value => Assert.Equal(0, value)));
    }

    private static void GetStateSpans(
        Span<byte> state,
        out Span<byte> permutation,
        out Span<byte> permutation2D,
        out Span<byte> permutation3D,
        out Span<byte> permutation4D,
        out Span<byte> sourceScratch)
    {
        permutation = state[..Noise.PermutationTableLength];
        permutation2D = state.Slice(Noise.PermutationTableLength, Noise.PermutationTableLength);
        permutation3D = state.Slice(Noise.PermutationTableLength * 2, Noise.PermutationTableLength);
        permutation4D = state.Slice(Noise.PermutationTableLength * 3, Noise.PermutationTableLength);
        sourceScratch = state.Slice(Noise.PermutationTableLength * 4, Noise.SourceScratchLength);
    }

    private static void Append(IncrementalHash hash, double value)
    {
        Span<byte> bits = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bits, BitConverter.DoubleToUInt64Bits(value));
        hash.AppendData(bits);
    }

    private static ulong Next(ref ulong state)
    {
        state = unchecked((state * 6364136223846793005UL) + 1442695040888963407UL);
        return state;
    }

    private static double Coordinate(ref ulong state)
    {
        long whole = (long)(Next(ref state) % 2_000_001UL) - 1_000_000L;
        double fraction = (Next(ref state) & 0xFFFFUL) / 65_536.0;
        return whole + fraction;
    }

    private static void AssertBits(ulong expected, double actual)
    {
        Assert.Equal(expected, BitConverter.DoubleToUInt64Bits(actual));
    }
}
