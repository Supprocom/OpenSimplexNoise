// Source: https://gist.github.com/digitalshadow/134a3a02b67cecd72181

using System.Diagnostics.CodeAnalysis;

namespace Supprocom.OpenSimplexNoise;

/// <summary>Evaluates deterministic OpenSimplex noise in two, three, or four dimensions.</summary>
/// <param name="seed">The seed.</param>
/// <remarks>
/// An instance holds only its seed.
/// Evaluating also keeps the gradient numbers of lattice cells that are asked for more than once, so that nearby points
/// are not hashed again. It keeps them in a memory of a fixed size outside the managed heap, one for the process, whose
/// parts threads that run at the same time normally do not share. It changes no value.
/// </remarks>
[SuppressMessage("Naming", "CA1724", Justification = "The published type and namespace are preserved for source and binary compatibility.")]
public sealed partial class OpenSimplexNoise(long seed)
{
    /// <summary>Takes input to lattice coordinates in 2D.</summary>
    // UGG override: UGG7001
    // Why: This factor is part of the noise's definition: another value would give every seed a different world.
    private const double STRETCH_2D = -0.211324865405187;
    /// <summary>Takes input to lattice coordinates in 3D.</summary>
    // UGG override: UGG7001
    // Why: This factor is part of the noise's definition: another value would give every seed a different world.
    private const double STRETCH_3D = -1.0 / 6.0;
    /// <summary>Takes input to lattice coordinates in 4D.</summary>
    private const double STRETCH_4D = -0.138196601125011;
    /// <summary>Takes lattice to input coordinates in 2D.</summary>
    // UGG override: UGG7001
    // Why: This factor is part of the noise's definition: another value would give every seed a different world.
    private const double SQUISH_2D = 0.366025403784439;
    /// <summary>Takes lattice to input coordinates in 3D.</summary>
    // UGG override: UGG7001
    // Why: This factor is part of the noise's definition: another value would give every seed a different world.
    private const double SQUISH_3D = 1.0 / 3.0;
    /// <summary>Takes lattice to input coordinates in 4D.</summary>
    // UGG override: UGG7001
    // Why: This factor is part of the noise's definition: another value would give every seed a different world.
    private const double SQUISH_4D = 0.309016994374947;
    private const double NORM_2D = 1.0 / 47.0;
    /// <summary>Below this sum of the sizes of a cell's two indices, both and their sum are 32-bit numbers.</summary>
    // UGG override: UGG7001
    // Why: Two indices whose sizes add up to less than this are 32-bit numbers, and so is their sum; the rest is looked at.
    private const double IndexLimit = 2147483648.0;

    /// <summary>Added to a whole number below 2^51 in size, this leaves that number's low bits in the sum's low bits.</summary>
    private const double IndexInLowBits = 6755399441055744.0;

    private const double NORM_3D = 1.0 / 103.0;
    /// <summary>How far from the middle of a cell, along all its axes, a corner zone begins, in every dimension.</summary>
    // UGG override: UGG7001
    // Why: The lists hold every point in reach outside 1/64 of a cell corner; points closer take every lattice point.
    private const double CornerZone = 0.5 - (1.0 / 64);
    /// <summary>Scales the 4D sum.</summary>
    // UGG override: UGG7001
    // Why: This factor is part of the noise's definition: another value would give every seed a different world.
    private const double NORM_4D = 1.0 / 30.0;

    /// <summary>The first of the lattice hash's constants. They are part of the values: changing one changes the noise.</summary>
    private const uint HashStartA = 0x243F6A88u;
    private const uint HashStartB = 0x85A308D3u;
    /// <summary>The multiplier of each round of the lattice hash.</summary>
    // UGG override: UGG7001
    // Why: This multiplier is part of the hash that defines the noise: another value would give every seed a different world.
    private const uint HashMultiplier = 0xD256D193u;
    private const uint HashBeforeSeed1 = 0x452821E6u;
    private const uint HashBeforeSeed2 = 0x38D01377u;
    private const uint HashAfterSeed1 = 0x13198A2Eu;
    private const uint HashAfterSeed2 = 0x03707344u;
    private const uint HashAfterSeed3 = 0xA4093822u;
    private const uint HashAfterSeed4 = 0x299F31D0u;
    private const uint HashAfterSeed5 = 0x082EFA98u;

    /// <summary>A lattice point counts where the square of its distance is below this. The lists in the tables hold these points.</summary>
    // UGG override: UGG7001
    // Why: This is the reach of a lattice point in the noise's definition: another value would give every seed a different world.
    private const double SupportRadiusSquared = 2.0;

    private readonly long instanceSeed = seed;

    /// <summary>Evaluates two-dimensional noise with this instance's seed.</summary>
    /// <param name="x">The first coordinate.</param>
    /// <param name="y">The second coordinate.</param>
    /// <returns>The noise value, between -1 and 1. The same seed and coordinates always give the same value.</returns>
    /// <exception cref="IndexOutOfRangeException">
    /// A coordinate is NaN or infinite, or the point is outside the supported range.
    /// Coordinates from -1.85 billion to 1.85 billion are always supported.
    /// </exception>
    public double Evaluate(double x, double y)
    {
        return Single<Two>(instanceSeed, x, y, 0.0, 0.0);
    }

    /// <summary>Evaluates three-dimensional noise with this instance's seed.</summary>
    /// <param name="x">The first coordinate.</param>
    /// <param name="y">The second coordinate.</param>
    /// <param name="z">The third coordinate.</param>
    /// <returns>The noise value, between -1 and 1. The same seed and coordinates always give the same value.</returns>
    /// <exception cref="IndexOutOfRangeException">
    /// A coordinate is NaN or infinite, or the point is outside the supported range.
    /// Coordinates from -1.43 billion to 1.43 billion are always supported.
    /// </exception>
    public double Evaluate(double x, double y, double z)
    {
        return Single<Three>(instanceSeed, x, y, z, 0.0);
    }

    /// <summary>Evaluates four-dimensional noise with this instance's seed.</summary>
    /// <param name="x">The first coordinate.</param>
    /// <param name="y">The second coordinate.</param>
    /// <param name="z">The third coordinate.</param>
    /// <param name="w">The fourth coordinate.</param>
    /// <returns>The noise value, between -1 and 1. The same seed and coordinates always give the same value.</returns>
    /// <exception cref="IndexOutOfRangeException">
    /// A coordinate is NaN or infinite, or the point is outside the supported range.
    /// Coordinates from -1.2 billion to 1.2 billion are always supported.
    /// </exception>
    public double Evaluate(double x, double y, double z, double w)
    {
        return Single<Four>(instanceSeed, x, y, z, w);
    }
}
