using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

using Noise = global::Supprocom.OpenSimplexNoise.OpenSimplexNoise;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks that the static API refuses tables that this version's Initialize did not fill.</summary>
public sealed class TableBufferTests
{
    private delegate void Initializer(
        long seed,
        Span<byte> permutation,
        Span<byte> permutation2D,
        Span<byte> permutation3D,
        Span<byte> permutation4D,
        Span<byte> sourceScratch);

    /// <summary>Refuses buffers that were never written.</summary>
    [Fact]
    public void RefusesBuffersNeverWritten()
    {
        AssertRefused(new byte[Noise.PermutationTableLength], new byte[Noise.PermutationTableLength]);
    }

    /// <summary>Refuses random bytes.</summary>
    [Fact]
    public void RefusesRandomBytes()
    {
        ulong state = 0x243F6A8885A308D3;
        byte[] general = new byte[Noise.PermutationTableLength];
        byte[] table = new byte[Noise.PermutationTableLength];

        for (int round = 0; round < 1_000; round++)
        {
            for (int index = 0; index < general.Length; index++)
            {
                general[index] = (byte)(Random64.Next(ref state) >> 56);
                table[index] = (byte)(Random64.Next(ref state) >> 56);
            }

            AssertRefused(general, table);
        }
    }

    /// <summary>Refuses a marker with any one byte wrong.</summary>
    [Fact]
    public void RefusesAMarkerWithOneWrongByte()
    {
        byte[] general = new byte[Noise.PermutationTableLength];
        byte[] table = new byte[Noise.PermutationTableLength];
        // The seed 0 is written as zeros, like the rest of the table, so the bytes that are not zero are the marker's.
        Noise.Initialize(
            0,
            general,
            table,
            new byte[Noise.PermutationTableLength],
            new byte[Noise.PermutationTableLength],
            new byte[Noise.SourceScratchLength]);
        int[] marker = [.. Enumerable.Range(0, general.Length).Where(index => general[index] != 0)];
        Assert.NotEmpty(marker);

        foreach (int index in marker)
        {
            general[index] ^= 1;
            AssertRefused(general, table);
            general[index] ^= 1;
        }
    }

    /// <summary>Refuses the tables that the published version 0.1.6 fills, for 1,000 seeds.</summary>
    /// <exception cref="TypeLoadException">The published file does not hold the noise type.</exception>
    /// <exception cref="MissingMethodException">The published type has no Initialize method.</exception>
    [Fact]
    public void RefusesTablesFilledByVersion016()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Published016", "Supprocom.OpenSimplexNoise.dll");
        Assert.Equal(
            "3628AD8C347BD180761A39D8E56D3ACA3B4CC047A247D02F11A10C1E6B736ADB",
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));

        var context = new AssemblyLoadContext("published 0.1.6", isCollectible: true);
        try
        {
            Assembly published = context.LoadFromAssemblyPath(path);
            const string TypeName = "Supprocom.OpenSimplexNoise.OpenSimplexNoise";
            Type type = published.GetType(TypeName)
                ?? throw new TypeLoadException($"{TypeName} is not in {published.FullName}.");
            MethodInfo method = type.GetMethod(nameof(Noise.Initialize))
                ?? throw new MissingMethodException(type.FullName, nameof(Noise.Initialize));
            Initializer initialize = method.CreateDelegate<Initializer>();

            byte[] general = new byte[Noise.PermutationTableLength];
            byte[] table2D = new byte[Noise.PermutationTableLength];
            byte[] table3D = new byte[Noise.PermutationTableLength];
            byte[] table4D = new byte[Noise.PermutationTableLength];
            byte[] scratch = new byte[Noise.SourceScratchLength];
            ulong state = 0x452821E638D01377;

            for (int index = 0; index < 1_000; index++)
            {
                long seed = index < 500 ? index - 250 : unchecked((long)Random64.Next(ref state));
                initialize(seed, general, table2D, table3D, table4D, scratch);

                // A table of 0.1.6 is filled: it is not the empty buffer of the test above.
                Assert.Contains(general, value => value != 0);
                _ = Assert.Throws<ArgumentException>("permutation", () => Noise.Evaluate(general, table2D, 0.5, 0.5));
                _ = Assert.Throws<ArgumentException>("permutation", () => Noise.Evaluate(general, table3D, 0.5, 0.5, 0.5));
                _ = Assert.Throws<ArgumentException>("permutation", () => Noise.Evaluate(general, table4D, 0.5, 0.5, 0.5, 0.5));
            }
        }
        finally
        {
            context.Unload();
        }
    }

    private static void AssertRefused(byte[] general, byte[] table)
    {
        ArgumentException refusal = Assert.Throws<ArgumentException>(
            "permutation",
            () => Noise.Evaluate(general, table, 0.5, 0.5));
        Assert.Contains("Initialize", refusal.Message, StringComparison.Ordinal);
        _ = Assert.Throws<ArgumentException>("permutation", () => Noise.Evaluate(general, table, 0.5, 0.5, 0.5));
        _ = Assert.Throws<ArgumentException>("permutation", () => Noise.Evaluate(general, table, 0.5, 0.5, 0.5, 0.5));
    }
}
