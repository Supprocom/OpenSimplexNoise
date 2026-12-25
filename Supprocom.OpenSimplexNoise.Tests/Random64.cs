namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>A small fixed generator, so that every run tests the same points.</summary>
internal static class Random64
{
    public static ulong Next(ref ulong state)
    {
        state = unchecked((state * 6364136223846793005UL) + 1442695040888963407UL);
        return state;
    }

    /// <summary>A number from 0 up to 1.</summary>
    /// <param name="state">The generator state.</param>
    public static double Unit(ref ulong state)
    {
        return (Next(ref state) >> 11) * (1.0 / (1UL << 53));
    }
}
