using System.Globalization;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks points at which version 0.1.6 had no table entry.</summary>
/// <remarks>It returned zero at these points, or threw, although their neighbors have values.</remarks>
public sealed class HoleTests
{
    private const double Step = 1e-9;
    private const double Tolerance = 1e-6;

    private static readonly long[] Seeds = [1234, 0, -99, long.MaxValue];

    private static readonly double[] Stretch = [-0.211324865405187, -1.0 / 6.0, -0.138196601125011];

    /// <summary>The reported points, near ties, two-dimensional points, and points that threw.</summary>
    /// <returns>Each point and its output bits.</returns>
    public static TheoryData<double[], ulong[]> Points()
    {
        return new TheoryData<double[], ulong[]>
        {
            { [1.9, 0.6, 2.9], [0x3FE1D8A7C10AB332UL, 0xBFE32AF9108549C8UL, 0xBFDC320D6F52CB6AUL, 0x3F9257BA15BE282BUL] },
            { [-1.8, -0.2, 0.8], [0x3FCC766ACF95E193UL, 0x3FD67C05109569F6UL, 0x3FD6CA59CEF33DD8UL, 0x3FB14B099C3E982AUL] },
            { [2.0, -0.8, 0.2, -1.8], [0x3FC742BBBADFB0CCUL, 0xBFAD39E13D1A6D14UL, 0xBFDDFC52B87D69CFUL, 0xBFBE3E3D23F821A0UL] },
            { [1.25, 0.25, 0.15, -0.75], [0xBFDA4EF85DD18348UL, 0x3FC47E393BB15825UL, 0xBFD29B2C9F1E18B3UL, 0x3FBBA3E160F5C53BUL] },
            { [0.2, 2.8000000000000003, -1.8], [0xBFCC1F6305C0B669UL, 0xBFE65FA57B993A4AUL, 0xBFCF122B835AFA13UL, 0x3FD0618C578BE0C8UL] },
            { [-0.5, 0.0, 5.551115123125783E-17, 0.5], [0x3FC5DDDDDDDDDDDEUL, 0x3FC33D28F3F422AFUL, 0x3FD6E1E5436E10FAUL, 0xBFC6BAC840EB7716UL] },
            { [0.0, 5.551115123125783E-17, -0.9999999999999999], [0x3FE06CD3CDE1D3B5UL, 0xBFB7185A6AADF083UL, 0x3FCF6E59F23BA147UL, 0x3FB994A0024A859EUL] },
            { [0.0, 1E-20], [0xB2F0572620AE4C40UL, 0xB30310572620AE4BUL, 0x32F0572620AE4C42UL, 0xB30310572620AE4BUL] },
            { [-1E-16, 0.0], [0xB2F0572620AE4C40UL, 0xB30310572620AE4BUL, 0x32F0572620AE4C42UL, 0xB30310572620AE4BUL] },
            { [-1E-16, -5.551115123125783E-17], [0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL] },
            { [-5E-324, -5E-324], [0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL] },
            { [-5E-324, -5E-324, -5E-324], [0xB33F3F0979C95203UL, 0x3351B5752D90FBD9UL, 0xB363E5E1C1091CFDUL, 0xB34CC0CA54813E21UL] },
            { [1.333333333333333, 0.3333333333333331, 0.3333333333333331], [0xBCADD3431B56FD83UL, 0x3CADD3431B56FD83UL, 0xBCCB56FD83BA6863UL, 0x3CCB56FD83BA6863UL] },
        };
    }

    /// <summary>One point for each set of axes. Where 0.1.6 has a hole for the set, the point is one.</summary>
    /// <returns>The axes, the point and its output bits.</returns>
    public static TheoryData<int, double[], ulong[]> PointsWithFractionsOfOne()
    {
        return new TheoryData<int, double[], ulong[]>
        {
                { 0b01, [-2.03E-322, 0.0], [0xB2F0572620AE4C40UL, 0xB30310572620AE4BUL, 0x32F0572620AE4C42UL, 0xB30310572620AE4BUL] },
                { 0b10, [0.9562177826491072, 0.25621778264910683], [0x3FD35477D08B1F39UL, 0xBF87F9ED66DBBB2BUL, 0xBFE41AD0FC4D798BUL, 0x3F889263AE6756CFUL] },
                { 0b11, [-2.03E-322, -2.03E-322], [0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL] },
                { 0b001, [0.23333333333333325, 0.2333333333333333, 0.9333333333333332], [0xBFB53FA3F293E855UL, 0x3FD513A3F2943DBEUL, 0x3FB6F8256B5E938DUL, 0xBFCFBF7E8C42FDEBUL] },
                { 0b010, [0.9333333333333332, 0.23333333333333325, 0.2333333333333333], [0xBFA1EA6483465A6DUL, 0x3FDF511CF4BB6940UL, 0xBFD6C6E3D57BB45DUL, 0x3FCBDAF5957F53F8UL] },
                { 0b011, [-2.03E-322, -2.03E-322, 0.0], [0x32A7A0DAB7EC1DD3UL, 0x32F2F8990FBDB8C0UL, 0xB2F3DF295F466BB2UL, 0xB30B35BCB643EF6DUL] },
                { 0b100, [1.333333333333333, 0.33333333333333326, 0.3333333333333332], [0x3CADD3431B56FD83UL, 0x3CB65E7254813E22UL, 0xBCB65E7254813E22UL, 0x3C93E22CBCE4A902UL] },
                { 0b101, [-2.03E-322, 0.0, -2.03E-322], [0x33119ECDB8C03505UL, 0x33024328E7F95F45UL, 0xB2F2794F7B718069UL, 0x32F1F98C601A82E5UL] },
                { 0b110, [1.333333333333333, 0.3333333333333331, 0.3333333333333331], [0xBCADD3431B56FD83UL, 0x3CADD3431B56FD83UL, 0xBCCB56FD83BA6863UL, 0x3CCB56FD83BA6863UL] },
                { 0b111, [-2.03E-322, -2.03E-322, -2.03E-322], [0xB33F3F0979C95203UL, 0x3351B5752D90FBD9UL, 0xB363E5E1C1091CFDUL, 0xB34CC0CA54813E21UL] },
                { 0b0001, [-2.03E-322, 0.0, 0.0, 0.0], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b0010, [0.0, -2.03E-322, 0.0, 0.0], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b0011, [-2.03E-322, -2.03E-322, 0.0, 0.0], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b0100, [0.0, 0.0, -2.03E-322, 0.0], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b0101, [-2.03E-322, 0.0, -2.03E-322, 0.0], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b0110, [0.0, -2.03E-322, -2.03E-322, 0.0], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b0111, [-2.03E-322, -2.03E-322, -2.03E-322, 0.0], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b1000, [1.0289763412811679, 0.7789763412811679, 1.1789763412811678, 0.4789763412811701], [0xBFD85ADE069F9131UL, 0xBFB37D4892C6F927UL, 0xBFD0CBC1FE913935UL, 0xBFB6A2CC754C4373UL] },
                { 0b1001, [-2.03E-322, 0.0, 0.0, -2.03E-322], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b1010, [0.0, -2.03E-322, 0.0, -2.03E-322], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b1011, [-2.03E-322, -2.03E-322, 0.0, -2.03E-322], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b1100, [0.609016994374947, 1.009016994374947, 0.30901699437494873, 0.30901699437494873], [0xBF85A1099BCF6098UL, 0x3FA79086036965CBUL, 0x3FBF037EDB81DA59UL, 0xBFA54BB7BE91AFEBUL] },
                { 0b1101, [-2.03E-322, 0.0, -2.03E-322, -2.03E-322], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
                { 0b1110, [0.39270509831248407, 0.09270509831248464, 0.09270509831248464, 0.09270509831248464], [0xBFBE2D1806291CDEUL, 0x3FE1C26617687D15UL, 0xBFD49FA171403A4EUL, 0xBFA70808B91AF795UL] },
                { 0b1111, [-2.03E-322, -2.03E-322, -2.03E-322, -2.03E-322], [0xB359FF8FAB2F22CDUL, 0xB37BF98A295718C0UL, 0x337770B22CD0395AUL, 0x339D5E29624132E2UL] },
        };
    }

    /// <summary>Gives the value of its neighbors at each point, for several seeds.</summary>
    /// <param name="coordinates">The point.</param>
    /// <param name="expected">The output bits for each seed.</param>
    [Theory]
    [MemberData(nameof(Points))]
    public void ReturnsTheValueOfTheNeighbors(double[] coordinates, ulong[] expected)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        ArgumentNullException.ThrowIfNull(expected);

        for (int index = 0; index < Seeds.Length; index++)
        {
            AssertValue(Seeds[index], coordinates, expected[index]);
        }
    }

    /// <summary>Does the same where a cell fraction is exactly 1.0, on each set of axes.</summary>
    /// <param name="axes">The axes whose fraction is 1.0, one bit each.</param>
    /// <param name="coordinates">The point.</param>
    /// <param name="expected">The output bits for each seed.</param>
    [Theory]
    [MemberData(nameof(PointsWithFractionsOfOne))]
    public void HandlesFractionsOfExactlyOne(int axes, double[] coordinates, ulong[] expected)
    {
        ArgumentNullException.ThrowIfNull(coordinates);
        ArgumentNullException.ThrowIfNull(expected);

        double sum = coordinates.Aggregate((total, value) => total + value);
        double offset = sum * Stretch[coordinates.Length - 2];

        for (int axis = 0; axis < coordinates.Length; axis++)
        {
            double skewed = coordinates[axis] + offset;
            Assert.Equal((axes & (1 << axis)) != 0, skewed - Math.Floor(skewed) == 1.0);
        }

        for (int index = 0; index < Seeds.Length; index++)
        {
            AssertValue(Seeds[index], coordinates, expected[index]);
        }
    }

    /// <summary>Evaluates such points without managed allocations.</summary>
    [Fact]
    public void EvaluationAtTheHolesAllocatesNoManagedBytes()
    {
        Span<byte> permutation = stackalloc byte[Noise.PermutationTableLength];
        Span<byte> permutation2D = stackalloc byte[Noise.PermutationTableLength];
        Span<byte> permutation3D = stackalloc byte[Noise.PermutationTableLength];
        Span<byte> permutation4D = stackalloc byte[Noise.PermutationTableLength];
        Span<byte> scratch = stackalloc byte[Noise.SourceScratchLength];
        Noise.Initialize(1234, permutation, permutation2D, permutation3D, permutation4D, scratch);

        double total = 0.0;
        long before = 0;

        // The first pass is not counted.
        for (int pass = 0; pass < 2; pass++)
        {
            before = GC.GetAllocatedBytesForCurrentThread();
            total += Noise.Evaluate(permutation, permutation2D, -5e-324, -5e-324);
            total += Noise.Evaluate(permutation, permutation3D, 1.9, 0.6, 2.9);
            total += Noise.Evaluate(permutation, permutation4D, 2, -0.8, 0.2, -1.8);
        }

        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
        Assert.NotEqual(0.0, total);
    }

    private static void AssertValue(long seed, double[] coordinates, ulong expected)
    {
        var noise = new Noise(seed);
        double value = Evaluate(noise, coordinates);
        string point = string.Join(", ", coordinates.Select(c => c.ToString("R", CultureInfo.InvariantCulture)));

        for (int axis = 0; axis < coordinates.Length; axis++)
        {
            foreach (double step in (double[])[-Step, Step])
            {
                double[] beside = [.. coordinates];
                beside[axis] += step;
                double other = Evaluate(noise, beside);
                Assert.True(
                    Math.Abs(value - other) <= Tolerance,
                    string.Create(CultureInfo.InvariantCulture, $"Seed {seed}, ({point}): {value:R}, beside it {other:R}."));
            }
        }

        Assert.Equal(expected, BitConverter.DoubleToUInt64Bits(value));

        byte[] permutation = new byte[Noise.PermutationTableLength];
        byte[] permutation2D = new byte[Noise.PermutationTableLength];
        byte[] permutation3D = new byte[Noise.PermutationTableLength];
        byte[] permutation4D = new byte[Noise.PermutationTableLength];
        Noise.Initialize(seed, permutation, permutation2D, permutation3D, permutation4D, new byte[Noise.SourceScratchLength]);
        double fromTables = coordinates.Length switch
        {
            2 => Noise.Evaluate(permutation, permutation2D, coordinates[0], coordinates[1]),
            3 => Noise.Evaluate(permutation, permutation3D, coordinates[0], coordinates[1], coordinates[2]),
            4 => Noise.Evaluate(permutation, permutation4D, coordinates[0], coordinates[1], coordinates[2], coordinates[3]),
            _ => throw new ArgumentOutOfRangeException(nameof(coordinates), coordinates.Length, "A point has 2, 3 or 4 coordinates."),
        };
        Assert.Equal(expected, BitConverter.DoubleToUInt64Bits(fromTables));
    }

    private static double Evaluate(Noise noise, double[] c)
    {
        return c.Length switch
        {
            2 => noise.Evaluate(c[0], c[1]),
            3 => noise.Evaluate(c[0], c[1], c[2]),
            4 => noise.Evaluate(c[0], c[1], c[2], c[3]),
            _ => throw new ArgumentOutOfRangeException(nameof(c), c.Length, "A point has 2, 3 or 4 coordinates."),
        };
    }
}
