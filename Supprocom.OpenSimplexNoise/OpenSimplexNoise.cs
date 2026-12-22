// Source: https://gist.github.com/digitalshadow/134a3a02b67cecd72181

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

/// <summary>Evaluates deterministic OpenSimplex noise in two, three, or four dimensions.</summary>
/// <remarks>
/// An instance holds only its seed. The static overloads read it from buffers filled by <see cref="Initialize"/>.
/// Evaluating also keeps the gradient numbers of lattice cells that are asked for more than once in a small fixed
/// memory that all threads share, so that nearby points are not hashed again. It changes no value.
/// </remarks>
[SuppressMessage("Naming", "CA1724", Justification = "The published type and namespace are preserved for source and binary compatibility.")]
[SuppressMessage("Design", "MA0053", Justification = "The published class supports inheritance; sealing it would break existing consumers.")]
public partial class OpenSimplexNoise
{
    private const double STRETCH_2D = -0.211324865405187;
    private const double STRETCH_3D = -1.0 / 6.0;
    private const double STRETCH_4D = -0.138196601125011;
    private const double SQUISH_2D = 0.366025403784439;
    private const double SQUISH_3D = 1.0 / 3.0;
    private const double SQUISH_4D = 0.309016994374947;
    private const double NORM_2D = 1.0 / 47.0;
    private const double NORM_3D = 1.0 / 103.0;
    private const double NORM_4D = 1.0 / 30.0;

    /// <summary>The first of the lattice hash's constants. They are part of the values: changing one changes the noise.</summary>
    private const uint HashStartA = 0x243F6A88u;
    private const uint HashStartB = 0x85A308D3u;
    private const uint HashMultiplier = 0xD256D193u;
    private const uint HashBeforeSeed1 = 0x452821E6u;
    private const uint HashBeforeSeed2 = 0x38D01377u;
    private const uint HashAfterSeed1 = 0x13198A2Eu;
    private const uint HashAfterSeed2 = 0x03707344u;
    private const uint HashAfterSeed3 = 0xA4093822u;
    private const uint HashAfterSeed4 = 0x299F31D0u;
    private const uint HashAfterSeed5 = 0x082EFA98u;

    /// <summary>A lattice point counts where the square of its distance is below this. The lists in the tables hold these points.</summary>
    private const double SupportRadiusSquared = 2.0;

    /// <summary>Tells a point in its own cell from one whose cell index wrapped.</summary>
    /// <remarks>
    /// The first is at most 9 from the cell's origin, summed over four axes. The second is at least
    /// SQUISH_4D * 2^32 away, about 1.3 billion. Any value between the two would do.
    /// </remarks>
    private const double WrappedCellDistance = 1_000_000.0;

    /// <summary>The number of bytes required by each table.</summary>
    public const int PermutationTableLength = 256;

    /// <summary>The number of scratch bytes required during initialization.</summary>
    public const int SourceScratchLength = 256;

    private readonly long instanceSeed;

    /// <summary>Creates an instance that uses the current local clock ticks as the seed.</summary>
    public OpenSimplexNoise()
        : this(DateTime.Now.Ticks)
    {
    }

    /// <summary>Creates an instance for a deterministic seed.</summary>
    /// <param name="seed">The seed.</param>
    [SuppressMessage("Style", "IDE0290", Justification = "The published constructor keeps its own documentation.")]
    public OpenSimplexNoise(long seed)
    {
        instanceSeed = seed;
    }

    /// <summary>Writes the seed into caller-owned tables without managed allocations.</summary>
    /// <param name="seed">The deterministic seed.</param>
    /// <param name="permutation">The general table. The static overloads read the seed from it.</param>
    /// <param name="permutation2D">The two-dimensional table.</param>
    /// <param name="permutation3D">The three-dimensional table.</param>
    /// <param name="permutation4D">The four-dimensional table.</param>
    /// <param name="sourceScratch">Scratch space, cleared during initialization.</param>
    /// <remarks>
    /// Each buffer must contain at least 256 bytes. Only the first 256 bytes are read or written,
    /// and these used portions must not overlap. Evaluation does not require the scratch buffer.
    /// Tables filled by versions up to 0.1.6 are not accepted; fill them again.
    /// </remarks>
    /// <exception cref="ArgumentException">A buffer is too short or the used portions overlap.</exception>
    public static void Initialize(
        long seed,
        Span<byte> permutation,
        Span<byte> permutation2D,
        Span<byte> permutation3D,
        Span<byte> permutation4D,
        Span<byte> sourceScratch)
    {
        ValidateInitializationBuffers(
            permutation,
            permutation2D,
            permutation3D,
            permutation4D,
            sourceScratch);

        WriteSeed(seed, permutation[..PermutationTableLength]);
        WriteSeed(seed, permutation2D[..PermutationTableLength]);
        WriteSeed(seed, permutation3D[..PermutationTableLength]);
        WriteSeed(seed, permutation4D[..PermutationTableLength]);
        sourceScratch[..SourceScratchLength].Clear();
    }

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
        return Noise(instanceSeed, x, y);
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
        return Noise(instanceSeed, x, y, z);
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
        return Noise(instanceSeed, x, y, z, w);
    }

    /// <summary>Evaluates two-dimensional noise without managed allocations.</summary>
    /// <param name="permutation">The general table produced by <see cref="Initialize"/>.</param>
    /// <param name="permutation2D">The two-dimensional table. Only its length is checked.</param>
    /// <param name="x">The first coordinate.</param>
    /// <param name="y">The second coordinate.</param>
    /// <returns>The noise value, between -1 and 1. The same seed and coordinates always give the same value.</returns>
    /// <remarks>The general table must have been filled by this version's <see cref="Initialize"/>.</remarks>
    /// <exception cref="ArgumentException">
    /// Either table contains fewer than 256 bytes, or the general table was not filled by this version's Initialize.
    /// </exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A coordinate is NaN or infinite, or the point is outside the supported range.
    /// Coordinates from -1.85 billion to 1.85 billion are always supported.
    /// </exception>
    public static double Evaluate(
        ReadOnlySpan<byte> permutation,
        ReadOnlySpan<byte> permutation2D,
        double x,
        double y)
    {
        ValidateEvaluationTables(permutation, permutation2D);
        return Noise(ReadSeed(permutation), x, y);
    }

    private static double Noise(long seed, double x, double y)
    {
        double stretchOffset = (x + y) * STRETCH_2D;
        double xs = x + stretchOffset;
        double ys = y + stretchOffset;

        int xsb = FastFloor(xs);
        int ysb = FastFloor(ys);

        double squishOffset = (xsb + ysb) * SQUISH_2D;
        double dx0 = x - (xsb + squishOffset);
        double dy0 = y - (ysb + squishOffset);

        // The box of the cell that the point is in says which lattice points to look at.
        uint box = Part(xs - xsb, Boxes2D) + (Part(ys - ysb, Boxes2D) * Boxes2D);
        double value = Sum((int)box, seed, xsb, ysb, dx0, dy0);

        return value == 0.0 ? ZeroInRange(Math.Abs(dx0) + Math.Abs(dy0)) : value * NORM_2D;
    }

    private static double Sum(int box, long seed, int xsb, int ysb, double dx0, double dy0)
    {
        // As in the other dimensions, the memory is used from the second time a cell is asked for.
        uint mixed = Mix(seed, xsb, ysb, 0, 0);
        if (!AskedBefore(ref s_asked2D, mixed) && Avx2.IsSupported)
        {
            return SumFresh(box, seed, xsb, ysb, dx0, dy0);
        }

        ulong cell = Pair(xsb, ysb);
        ref Slot<Memory2D> slot = ref s_memory2D[(int)(mixed >> 26)];
        long version = Recall(ref slot, out Memory2D memory);
        if (memory.Cell != cell || memory.Seed != seed)
        {
            // Another cell or seed: nothing about its points is known.
            memory = new Memory2D { Cell = cell, Seed = seed };
        }

        ulong known = memory.Points;
        double value = Avx2.IsSupported
            ? SumInLanes(box, seed, xsb, ysb, dx0, dy0, ref memory.Points)
            : SumOneByOne(box, seed, xsb, ysb, dx0, dy0, ref memory.Points);
        if (memory.Points != known)
        {
            Remember(ref slot, version, in memory);
        }

        return value;
    }

    private static double SumFresh(int box, long seed, int xsb, int ysb, double dx0, double dy0)
    {
        // The first time a cell is asked for, with AVX2: the list of points in reach, their hashes and their terms,
        // with nothing kept.
        // The box's list, cut out of the tables once. It is a run of blocks of four entries, laid out for lanes.
        int first = BoxStart2D[box] * 8;
        int length = BoxBlocks2D[box] * 8;
        ReadOnlySpan<sbyte> offsets = Offsets2D.Slice(first, length);
        ReadOnlySpan<double> constants = Constants2D.Slice(first, length);

        Span<int> reach = stackalloc int[MostBlocks2D * 4];
        int found = Reach(constants, reach, dx0, dy0);

        // The hashes of the points in reach come first: they can be worked out four at a time.
        Span<ulong> gradientOf = stackalloc ulong[reach.Length];
        Hash(seed, xsb, ysb, offsets, reach, found, gradientOf);

        ReadOnlySpan<double> gradients = Gradients2D;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int group = 0; group < found; group += 4)
        {
            Vector256<double> term = Terms(constants, gradients, reach.Slice(group, 4), gradientOf.Slice(group, 4), dx0, dy0);

            // Lanes past the last point in reach are made +0.0. The sum starts at +0.0 and never becomes -0.0, so adding
            // them changes no bit.
            term &= Vector256.LessThan(Vector256.Create(0.0, 1.0, 2.0, 3.0), Vector256.Create((double)(found - group)));
            value += term[0];
            value += term[1];
            value += term[2];
            value += term[3];
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Reach(ReadOnlySpan<double> constants, Span<int> reach, double dx0, double dy0)
    {
        // Writes where the entries in reach are, in the order of the list, and returns how many there are. Whether a
        // listed point is in reach differs from point to point, so a branch on it would often be predicted wrongly.
        int found = 0;

        for (int block = 0; block < constants.Length; block += 8)
        {
            ReadOnlySpan<double> constant = constants.Slice(block, 8);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[..4]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[4..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy);
            uint inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero).ExtractMostSignificantBits();

            // Every entry is written, and it is counted only if its bit is set.
            for (int lane = 0; lane < 4; lane++)
            {
                reach[found] = block + lane;
                found += (int)((inReach >> lane) & 1);
            }
        }

        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Terms(ReadOnlySpan<double> constants, ReadOnlySpan<double> gradients, ReadOnlySpan<int> lanes, ReadOnlySpan<ulong> gradientOf, double dx0, double dy0)
    {
        // The terms of the four entries, before they are added up.
        Vector256<double> dx = Vector256.Create(dx0) + Lanes(constants, lanes, 0);
        Vector256<double> dy = Vector256.Create(dy0) + Lanes(constants, lanes, 4);
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy);

        ReadOnlySpan<double> gradient0 = gradients.Slice((int)gradientOf[0] * 2, 2);
        ReadOnlySpan<double> gradient1 = gradients.Slice((int)gradientOf[1] * 2, 2);
        ReadOnlySpan<double> gradient2 = gradients.Slice((int)gradientOf[2] * 2, 2);
        ReadOnlySpan<double> gradient3 = gradients.Slice((int)gradientOf[3] * 2, 2);
        Vector256<double> valuePart =
            (Vector256.Create(gradient0[0], gradient1[0], gradient2[0], gradient3[0]) * dx) +
            (Vector256.Create(gradient0[1], gradient1[1], gradient2[1], gradient3[1]) * dy);

        attn *= attn;
        return attn * attn * valuePart;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Hash(long seed, int xsb, int ysb, ReadOnlySpan<sbyte> offsets, ReadOnlySpan<int> reach, int found, Span<ulong> gradientOf)
    {
        // Writes the gradient number of each point in reach. With AVX2.
        uint count = (uint)Gradients2D.Length / 2;

        // Four points at a time. The last group can be short. Its other lanes hold an entry of the list all the
        // same (one that was not in reach, or the zero that the stack memory starts with), and what they give is
        // never read.
        for (int group = 0; group < found; group += 4)
        {
            ReadOnlySpan<int> lanes = reach.Slice(group, 4);
            var a = Vector256.Create((ulong)HashStartA);
            var b = Vector256.Create((ulong)HashStartB);
            Round(ref a, ref b, Words(xsb, offsets, lanes, 0));
            Round(ref a, ref b, Words(ysb, offsets, lanes, 4));
            Index(a, b, seed, count).CopyTo(gradientOf.Slice(group, 4));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumInLanes(int box, long seed, int xsb, int ysb, double dx0, double dy0, ref ulong points)
    {
        // A block of four entries at a time, with AVX2: the reach test, the gradient numbers out of the cell's memory
        // and the terms in lanes. Every entry of a block gets a term; the terms of those out of reach are made +0.0.
        // The box's list, cut out of the tables once. It is a run of blocks of four entries, laid out for lanes.
        int first = BoxStart2D[box] * 4;
        int length = BoxBlocks2D[box] * 4;
        ReadOnlySpan<sbyte> offsets = Offsets2D.Slice(first * 2, length * 2);
        ReadOnlySpan<double> constants = Constants2D.Slice(first * 2, length * 2);
        ReadOnlySpan<byte> places = Places2D.Slice(first, length);
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int entry = 0; entry < places.Length; entry += 4)
        {
            ReadOnlySpan<double> constant = constants.Slice(entry * 2, 8);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[..4]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[4..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy);
            var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);

            // Where each entry's lattice point has its 4 bits in the memory: a known bit above the gradient number.
            Vector256<ulong> place = Avx2.ConvertToVector256Int64(
                Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(places.Slice(entry, 4))).AsByte()).AsUInt64();
            Vector256<ulong> remembered = Avx2.ShiftRightLogicalVariable(Vector256.Create(points), place);
            Vector256<double> known = (remembered << 60).AsDouble();
            Vector256<ulong> number = remembered & Vector256.Create(7UL);

            // Hash only if a point in reach is not known yet.
            if ((inReach.ExtractMostSignificantBits() & ~known.ExtractMostSignificantBits()) != 0)
            {
                number = Numbers(seed, xsb, ysb, offsets.Slice(entry * 2, 8));
                Vector256<ulong> learned = Avx2.ShiftLeftLogicalVariable(number | Vector256.Create(8UL), place);
                Vector128<ulong> half = learned.GetLower() | learned.GetUpper();
                points |= half.ToScalar() | half.GetElement(1);
            }

            Vector256<ulong> at = number << 3;
            Vector256<double> gx = Component(Avx2.ShiftRightLogicalVariable(Vector256.Create(GradientBytesX2D), at));
            Vector256<double> gy = Component(Avx2.ShiftRightLogicalVariable(Vector256.Create(GradientBytesY2D), at));
            Vector256<double> valuePart = (gx * dx) + (gy * dy);
            attn *= attn;

            // An entry out of reach adds +0.0. The sum starts at +0.0 and never becomes -0.0, so that changes no bit.
            Vector256<double> term = inReach & (attn * attn * valuePart);
            value += term[0];
            value += term[1];
            value += term[2];
            value += term[3];
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Numbers(long seed, int xsb, int ysb, ReadOnlySpan<sbyte> offsets)
    {
        // The gradient numbers of the lattice points of a block's four entries.
        var a = Vector256.Create((ulong)HashStartA);
        var b = Vector256.Create((ulong)HashStartB);
        Round(ref a, ref b, Words(xsb, offsets[..4]));
        Round(ref a, ref b, Words(ysb, offsets[4..]));
        return Index(a, b, seed, (uint)Gradients2D.Length / 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Component(Vector256<ulong> bytes)
    {
        // The components of four gradients from their bytes, which hold the component plus 16. The byte is put into the
        // low bits of 2 to the 52nd; taking that number and the 16 away again leaves the component, exactly.
        Vector256<ulong> bits = (bytes & Vector256.Create(255UL)) | Vector256.Create(0x4330000000000000UL);
        return bits.AsDouble() - Vector256.Create(4503599627370496.0 + 16.0);
    }

    private static double SumOneByOne(int box, long seed, int xsb, int ysb, double dx0, double dy0, ref ulong points)
    {
        // One entry at a time, for processors without AVX2.
        int first = BoxStart2D[box] * 4;
        int length = BoxBlocks2D[box] * 4;
        ReadOnlySpan<sbyte> offsets = Offsets2D.Slice(first * 2, length * 2);
        ReadOnlySpan<double> constants = Constants2D.Slice(first * 2, length * 2);
        ReadOnlySpan<byte> places = Places2D.Slice(first, length);
        ReadOnlySpan<double> gradients = Gradients2D;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int entry = 0; entry < places.Length; entry++)
        {
            int at = ((entry & ~3) * 2) + (entry & 3);
            double dx = dx0 + constants[at];
            double dy = dy0 + constants[at + 4];
            double attn = SupportRadiusSquared - (dx * dx) - (dy * dy);

            if (attn > 0)
            {
                int place = places[entry];
                uint remembered = (uint)(points >> place) & 15;
                if (remembered < 8)
                {
                    uint a = HashStartA;
                    uint b = HashStartB;
                    Round(ref a, ref b, unchecked((uint)(xsb + offsets[at])));
                    Round(ref a, ref b, unchecked((uint)(ysb + offsets[at + 4])));
                    remembered = Index(a, b, seed, (uint)gradients.Length / 2) | 8;
                    points |= (ulong)remembered << place;
                }

                ReadOnlySpan<double> gradient = gradients.Slice((int)(remembered & 7) * 2, 2);
                double valuePart = (gradient[0] * dx) + (gradient[1] * dy);

                attn *= attn;
                value += attn * attn * valuePart;
            }
        }

        return value;
    }

    /// <summary>Evaluates three-dimensional noise without managed allocations.</summary>
    /// <param name="permutation">The general table produced by <see cref="Initialize"/>.</param>
    /// <param name="permutation3D">The three-dimensional table. Only its length is checked.</param>
    /// <param name="x">The first coordinate.</param>
    /// <param name="y">The second coordinate.</param>
    /// <param name="z">The third coordinate.</param>
    /// <returns>The noise value, between -1 and 1. The same seed and coordinates always give the same value.</returns>
    /// <remarks>The general table must have been filled by this version's <see cref="Initialize"/>.</remarks>
    /// <exception cref="ArgumentException">
    /// Either table contains fewer than 256 bytes, or the general table was not filled by this version's Initialize.
    /// </exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A coordinate is NaN or infinite, or the point is outside the supported range.
    /// Coordinates from -1.43 billion to 1.43 billion are always supported.
    /// </exception>
    public static double Evaluate(
        ReadOnlySpan<byte> permutation,
        ReadOnlySpan<byte> permutation3D,
        double x,
        double y,
        double z)
    {
        ValidateEvaluationTables(permutation, permutation3D);
        return Noise(ReadSeed(permutation), x, y, z);
    }

    private static double Noise(long seed, double x, double y, double z)
    {
        double stretchOffset = (x + y + z) * STRETCH_3D;
        double xs = x + stretchOffset;
        double ys = y + stretchOffset;
        double zs = z + stretchOffset;

        int xsb = FastFloor(xs);
        int ysb = FastFloor(ys);
        int zsb = FastFloor(zs);

        double squishOffset = (xsb + ysb + zsb) * SQUISH_3D;
        double dx0 = x - (xsb + squishOffset);
        double dy0 = y - (ysb + squishOffset);
        double dz0 = z - (zsb + squishOffset);

        // The box of the cell that the point is in says which lattice points to look at.
        uint box = Part(xs - xsb, Boxes3D) + (Part(ys - ysb, Boxes3D) * Boxes3D) + (Part(zs - zsb, Boxes3D) * Boxes3D * Boxes3D);
        double value = Sum((int)box, seed, xsb, ysb, zsb, dx0, dy0, dz0);

        return value == 0.0 ? ZeroInRange(Math.Abs(dx0) + Math.Abs(dy0) + Math.Abs(dz0)) : value * NORM_3D;
    }

    private static double Sum(int box, long seed, int xsb, int ysb, int zsb, double dx0, double dy0, double dz0)
    {
        // Most of scattered points are the only one asked for in their cell. So a cell that is asked for the first time
        // is hashed and summed with nothing kept; from the second time on its gradient numbers come from the memory.
        uint mixed = Mix(seed, xsb, ysb, zsb, 0);
        bool again = AskedBefore(ref s_asked3D, mixed);

        // The box's list, cut out of the tables once. It is a run of blocks of four entries, laid out for lanes.
        int first = BoxStart3D[box] * 12;
        int length = BoxBlocks3D[box] * 12;
        ReadOnlySpan<sbyte> offsets = Offsets3D.Slice(first, length);
        ReadOnlySpan<double> constants = Constants3D.Slice(first, length);
        ReadOnlySpan<byte> places = Places3D.Slice(first, length);

        if (!Avx2.IsSupported)
        {
            return SumOneByOne(offsets, constants, places, mixed, again, seed, xsb, ysb, zsb, dx0, dy0, dz0);
        }

        if (again)
        {
            return SumRemembered(offsets, constants, places, mixed, seed, xsb, ysb, zsb, dx0, dy0, dz0);
        }

        Span<int> reach = stackalloc int[MostBlocks3D * 4];
        int found = Reach(constants, reach, dx0, dy0, dz0);

        // The gradient numbers of the points in reach come first: they can be worked out four at a time.
        Span<ulong> gradientOf = stackalloc ulong[reach.Length];
        Hash(seed, xsb, ysb, zsb, offsets, reach, found, gradientOf);

        ReadOnlySpan<double> gradients = Gradients3D;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int group = 0; group < found; group += 4)
        {
            Vector256<double> term = Terms(constants, gradients, reach.Slice(group, 4), gradientOf.Slice(group, 4), dx0, dy0, dz0);

            // Lanes past the last point in reach are made +0.0. The sum starts at +0.0 and never becomes -0.0, so adding
            // them changes no bit.
            term &= Vector256.LessThan(Vector256.Create(0.0, 1.0, 2.0, 3.0), Vector256.Create((double)(found - group)));
            value += term[0];
            value += term[1];
            value += term[2];
            value += term[3];
        }

        return value;
    }

    private static double SumRemembered(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<double> constants, ReadOnlySpan<byte> places, uint mixed, long seed, int xsb, int ysb, int zsb, double dx0, double dy0, double dz0)
    {
        // A cell asked for before, with AVX2: block by block, with no list of the points in reach. Each entry of a block
        // gets a term, from the gradient that the memory holds for its lattice point; the terms of those out of reach are
        // made +0.0. A block with a point in reach that the memory does not hold is hashed, all four entries.
        // For each lattice point around the cell 1 plus its gradient's number, or 0. The stack memory starts as zeros.
        Span<byte> numbers = stackalloc byte[64];
        ref Slot<Memory3D> slot = ref s_memory3D[(int)(mixed >> 26)];
        long version = Recall(ref slot, seed, xsb, ysb, zsb, numbers);
        ReadOnlySpan<int> gradients = PackedGradients3D;
        bool learned = false;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int block = 0; block < constants.Length; block += 12)
        {
            ReadOnlySpan<double> constant = constants.Slice(block, 12);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[0..4]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[4..8]);
            Vector256<double> dz = Vector256.Create(dz0) + Vector256.Create(constant[8..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
            var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);

            ReadOnlySpan<byte> place = places.Slice(block, 4);
            var number = Vector128.Create(
                gradients[numbers[place[0]]], gradients[numbers[place[1]]],
                gradients[numbers[place[2]]], gradients[numbers[place[3]]]);
            uint unknown = Vector128.Equals(number, Vector128<int>.Zero).ExtractMostSignificantBits();
            if ((inReach.ExtractMostSignificantBits() & unknown) != 0)
            {
                number = Learn(offsets.Slice(block, 12), place, numbers, seed, xsb, ysb, zsb);
                learned = true;
            }

            Vector256<double> valuePart =
                (Avx.ConvertToVector256Double((number << 24) >> 24) * dx) +
                (Avx.ConvertToVector256Double((number << 16) >> 24) * dy) +
                (Avx.ConvertToVector256Double((number << 8) >> 24) * dz);

            attn *= attn;

            // An entry out of reach adds +0.0. The sum starts at +0.0 and never becomes -0.0, so that changes no bit.
            Vector256<double> term = inReach & (attn * attn * valuePart);
            value += term[0];
            value += term[1];
            value += term[2];
            value += term[3];
        }

        if (learned)
        {
            Remember(ref slot, version, seed, xsb, ysb, zsb, numbers);
        }

        return value;
    }

    private static Vector128<int> Learn(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<byte> place, Span<byte> numbers, long seed, int xsb, int ysb, int zsb)
    {
        // Hashes the lattice points of a block's four entries, puts their numbers into the copy and returns their gradients.
        var a = Vector256.Create((ulong)HashStartA);
        var b = Vector256.Create((ulong)HashStartB);
        Round(ref a, ref b, Words(xsb, offsets[0..4]));
        Round(ref a, ref b, Words(ysb, offsets[4..8]));
        Round(ref a, ref b, Words(zsb, offsets[8..]));
        ReadOnlySpan<int> gradients = PackedGradients3D;
        Vector256<ulong> number = Index(a, b, seed, (uint)gradients.Length - 1) + Vector256.Create(1UL);
        for (int lane = 0; lane < 4; lane++)
        {
            numbers[place[lane]] = (byte)number[lane];
        }

        return Vector128.Create(
            gradients[(int)number[0]], gradients[(int)number[1]], gradients[(int)number[2]], gradients[(int)number[3]]);
    }

    private static double SumOneByOne(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<double> constants, ReadOnlySpan<byte> places, uint mixed, bool again, long seed, int xsb, int ysb, int zsb, double dx0, double dy0, double dz0)
    {
        // One entry at a time, for processors without AVX2: the memory of the cell's gradient numbers is the same.
        Span<byte> numbers = stackalloc byte[64];
        ref Slot<Memory3D> slot = ref s_memory3D[(int)(mixed >> 26)];

        // With an odd version nothing is stored.
        long version = again ? Recall(ref slot, seed, xsb, ysb, zsb, numbers) : 1;
        bool learned = false;
        ReadOnlySpan<double> gradients = Gradients3D;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int block = 0; block < constants.Length; block += 12)
        {
            for (int at = block; at < block + 4; at++)
            {
                double dx = dx0 + constants[at];
                double dy = dy0 + constants[at + 4];
                double dz = dz0 + constants[at + 8];
                double attn = SupportRadiusSquared - (dx * dx) - (dy * dy) - (dz * dz);

                if (attn > 0)
                {
                    uint number = numbers[places[at]];
                    if (number == 0)
                    {
                        uint a = HashStartA;
                        uint b = HashStartB;
                        Round(ref a, ref b, unchecked((uint)(xsb + offsets[at])));
                        Round(ref a, ref b, unchecked((uint)(ysb + offsets[at + 4])));
                        Round(ref a, ref b, unchecked((uint)(zsb + offsets[at + 8])));
                        number = Index(a, b, seed, (uint)gradients.Length / 3) + 1;
                        numbers[places[at]] = (byte)number;
                        learned = true;
                    }

                    ReadOnlySpan<double> gradient = gradients.Slice((int)(number - 1) * 3, 3);
                    double valuePart =
                        (gradient[0] * dx) +
                        (gradient[1] * dy) +
                        (gradient[2] * dz);

                    attn *= attn;
                    value += attn * attn * valuePart;
                }
            }
        }

        if (learned)
        {
            Remember(ref slot, version, seed, xsb, ysb, zsb, numbers);
        }

        return value;
    }

    private static long Recall(ref Slot<Memory3D> slot, long seed, int xsb, int ysb, int zsb, Span<byte> numbers)
    {
        // Copies into numbers what the slot holds, if it holds this cell and seed, and returns the slot's version.
        long version = Volatile.Read(ref slot.Version);
        if ((version & 1) == 0 && slot.Memory.Cell == Pair(xsb, ysb) && slot.Memory.CellZ == zsb && slot.Memory.Seed == seed)
        {
            ((ReadOnlySpan<byte>)slot.Memory.Numbers).CopyTo(numbers);

            // A copy that another thread has written into meanwhile is not used.
            Volatile.ReadBarrier();
            if (Volatile.Read(ref slot.Version) != version)
            {
                numbers.Clear();
            }
        }

        return version;
    }

    private static void Remember(ref Slot<Memory3D> slot, long version, long seed, int xsb, int ysb, int zsb, ReadOnlySpan<byte> numbers)
    {
        // Puts the copy into the slot it was read from, unless another thread has taken the slot meanwhile: what was found
        // here is then simply not kept.
        if ((version & 1) != 0 || Interlocked.CompareExchange(ref slot.Version, version + 1, version) != version)
        {
            return;
        }

        slot.Memory.Cell = Pair(xsb, ysb);
        slot.Memory.CellZ = zsb;
        slot.Memory.Seed = seed;
        numbers.CopyTo(slot.Memory.Numbers);
        Volatile.Write(ref slot.Version, version + 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Reach(ReadOnlySpan<double> constants, Span<int> reach, double dx0, double dy0, double dz0)
    {
        // Writes where the entries in reach are, in the order of the list, and returns how many there are. Whether a
        // listed point is in reach differs from point to point, so a branch on it would often be predicted wrongly.
        int found = 0;

        for (int block = 0; block < constants.Length; block += 12)
        {
            ReadOnlySpan<double> constant = constants.Slice(block, 12);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[..4]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[4..8]);
            Vector256<double> dz = Vector256.Create(dz0) + Vector256.Create(constant[8..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
            uint inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero).ExtractMostSignificantBits();

            // Every entry is written, and it is counted only if its bit is set.
            for (int lane = 0; lane < 4; lane++)
            {
                reach[found] = block + lane;
                found += (int)((inReach >> lane) & 1);
            }
        }

        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Terms(ReadOnlySpan<double> constants, ReadOnlySpan<double> gradients, ReadOnlySpan<int> lanes, ReadOnlySpan<ulong> gradientOf, double dx0, double dy0, double dz0)
    {
        // The terms of the four entries, before they are added up.
        Vector256<double> dx = Vector256.Create(dx0) + Lanes(constants, lanes, 0);
        Vector256<double> dy = Vector256.Create(dy0) + Lanes(constants, lanes, 4);
        Vector256<double> dz = Vector256.Create(dz0) + Lanes(constants, lanes, 8);
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);

        ReadOnlySpan<double> gradient0 = gradients.Slice((int)gradientOf[0] * 3, 3);
        ReadOnlySpan<double> gradient1 = gradients.Slice((int)gradientOf[1] * 3, 3);
        ReadOnlySpan<double> gradient2 = gradients.Slice((int)gradientOf[2] * 3, 3);
        ReadOnlySpan<double> gradient3 = gradients.Slice((int)gradientOf[3] * 3, 3);
        Vector256<double> valuePart =
            (Vector256.Create(gradient0[0], gradient1[0], gradient2[0], gradient3[0]) * dx) +
            (Vector256.Create(gradient0[1], gradient1[1], gradient2[1], gradient3[1]) * dy) +
            (Vector256.Create(gradient0[2], gradient1[2], gradient2[2], gradient3[2]) * dz);

        attn *= attn;
        return attn * attn * valuePart;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Hash(long seed, int xsb, int ysb, int zsb, ReadOnlySpan<sbyte> offsets, ReadOnlySpan<int> reach, int found, Span<ulong> gradientOf)
    {
        // Writes the gradient number of each point in reach. With AVX2.
        uint count = (uint)Gradients3D.Length / 3;

        // Four points at a time. The last group can be short. Its other lanes hold an entry of the list all the
        // same (one that was not in reach, or the zero that the stack memory starts with), and what they give is
        // never read.
        for (int group = 0; group < found; group += 4)
        {
            ReadOnlySpan<int> lanes = reach.Slice(group, 4);
            var a = Vector256.Create((ulong)HashStartA);
            var b = Vector256.Create((ulong)HashStartB);
            Round(ref a, ref b, Words(xsb, offsets, lanes, 0));
            Round(ref a, ref b, Words(ysb, offsets, lanes, 4));
            Round(ref a, ref b, Words(zsb, offsets, lanes, 8));
            Index(a, b, seed, count).CopyTo(gradientOf.Slice(group, 4));
        }
    }

    /// <summary>Evaluates four-dimensional noise without managed allocations.</summary>
    /// <param name="permutation">The general table produced by <see cref="Initialize"/>.</param>
    /// <param name="permutation4D">The four-dimensional table. Only its length is checked.</param>
    /// <param name="x">The first coordinate.</param>
    /// <param name="y">The second coordinate.</param>
    /// <param name="z">The third coordinate.</param>
    /// <param name="w">The fourth coordinate.</param>
    /// <returns>The noise value, between -1 and 1. The same seed and coordinates always give the same value.</returns>
    /// <remarks>The general table must have been filled by this version's <see cref="Initialize"/>.</remarks>
    /// <exception cref="ArgumentException">
    /// Either table contains fewer than 256 bytes, or the general table was not filled by this version's Initialize.
    /// </exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A coordinate is NaN or infinite, or the point is outside the supported range.
    /// Coordinates from -1.2 billion to 1.2 billion are always supported.
    /// </exception>
    public static double Evaluate(
        ReadOnlySpan<byte> permutation,
        ReadOnlySpan<byte> permutation4D,
        double x,
        double y,
        double z,
        double w)
    {
        ValidateEvaluationTables(permutation, permutation4D);
        return Noise(ReadSeed(permutation), x, y, z, w);
    }

    private static double Noise(long seed, double x, double y, double z, double w)
    {
        double stretchOffset = (x + y + z + w) * STRETCH_4D;
        double xs = x + stretchOffset;
        double ys = y + stretchOffset;
        double zs = z + stretchOffset;
        double ws = w + stretchOffset;

        int xsb = FastFloor(xs);
        int ysb = FastFloor(ys);
        int zsb = FastFloor(zs);
        int wsb = FastFloor(ws);

        double squishOffset = (xsb + ysb + zsb + wsb) * SQUISH_4D;
        double dx0 = x - (xsb + squishOffset);
        double dy0 = y - (ysb + squishOffset);
        double dz0 = z - (zsb + squishOffset);
        double dw0 = w - (wsb + squishOffset);

        // The box of the cell that the point is in says which lattice points to look at.
        uint box = Part(xs - xsb, Boxes4D) + (Part(ys - ysb, Boxes4D) * Boxes4D) + (Part(zs - zsb, Boxes4D) * Boxes4D * Boxes4D) + (Part(ws - wsb, Boxes4D) * Boxes4D * Boxes4D * Boxes4D);
        double value = Sum((int)box, seed, xsb, ysb, zsb, wsb, dx0, dy0, dz0, dw0);

        // The 4D sum can pass 1 by a few percent at rare points, so it is capped.
        return value == 0.0 ? ZeroInRange(Math.Abs(dx0) + Math.Abs(dy0) + Math.Abs(dz0) + Math.Abs(dw0)) : Math.Clamp(value * NORM_4D, -1.0, 1.0);
    }

    private static double Sum(int box, long seed, int xsb, int ysb, int zsb, int wsb, double dx0, double dy0, double dz0, double dw0)
    {
        // Most of scattered points are the only one asked for in their cell. So a cell that is asked for the first time
        // is hashed and summed with nothing kept; from the second time on its gradient numbers come from the memory.
        uint mixed = Mix(seed, xsb, ysb, zsb, wsb);
        bool again = AskedBefore(ref s_asked4D, mixed);

        // The box's list, cut out of the tables once. It is a run of blocks of four entries, laid out for lanes.
        int first = BoxStart4D[box] * 16;
        int length = BoxBlocks4D[box] * 16;
        ReadOnlySpan<sbyte> offsets = Offsets4D.Slice(first, length);
        ReadOnlySpan<double> constants = Constants4D.Slice(first, length);
        ReadOnlySpan<byte> places = Places4D.Slice(first, length);

        if (!Avx2.IsSupported)
        {
            return SumOneByOne(offsets, constants, places, mixed, again, seed, xsb, ysb, zsb, wsb, dx0, dy0, dz0, dw0);
        }

        if (again)
        {
            return SumRemembered(offsets, constants, places, mixed, seed, xsb, ysb, zsb, wsb, dx0, dy0, dz0, dw0);
        }

        Span<int> reach = stackalloc int[MostBlocks4D * 4];
        int found = Reach(constants, reach, dx0, dy0, dz0, dw0);

        // The gradient numbers of the points in reach come first: they can be worked out four at a time.
        Span<ulong> gradientOf = stackalloc ulong[reach.Length];
        Hash(seed, xsb, ysb, zsb, wsb, offsets, reach, found, gradientOf);

        ReadOnlySpan<double> gradients = Gradients4D;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int group = 0; group < found; group += 4)
        {
            Vector256<double> term = Terms(constants, gradients, reach.Slice(group, 4), gradientOf.Slice(group, 4), dx0, dy0, dz0, dw0);

            // Lanes past the last point in reach are made +0.0. The sum starts at +0.0 and never becomes -0.0, so adding
            // them changes no bit.
            term &= Vector256.LessThan(Vector256.Create(0.0, 1.0, 2.0, 3.0), Vector256.Create((double)(found - group)));
            value += term[0];
            value += term[1];
            value += term[2];
            value += term[3];
        }

        return value;
    }

    private static double SumRemembered(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<double> constants, ReadOnlySpan<byte> places, uint mixed, long seed, int xsb, int ysb, int zsb, int wsb, double dx0, double dy0, double dz0, double dw0)
    {
        // A cell asked for before, with AVX2: block by block, with no list of the points in reach. Each entry of a block
        // gets a term, from the gradient that the memory holds for its lattice point; the terms of those out of reach are
        // made +0.0. A block with a point in reach that the memory does not hold is hashed, all four entries.
        // For each lattice point around the cell 1 plus its gradient's number, or 0. The stack memory starts as zeros.
        Span<byte> numbers = stackalloc byte[256];
        ref Slot<Memory4D> slot = ref s_memory4D[(int)(mixed >> 26)];
        long version = Recall(ref slot, seed, xsb, ysb, zsb, wsb, numbers);
        ReadOnlySpan<int> gradients = PackedGradients4D;
        bool learned = false;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int block = 0; block < constants.Length; block += 16)
        {
            ReadOnlySpan<double> constant = constants.Slice(block, 16);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[0..4]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[4..8]);
            Vector256<double> dz = Vector256.Create(dz0) + Vector256.Create(constant[8..12]);
            Vector256<double> dw = Vector256.Create(dw0) + Vector256.Create(constant[12..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
            var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);

            ReadOnlySpan<byte> place = places.Slice(block, 4);
            var number = Vector128.Create(
                gradients[numbers[place[0]]], gradients[numbers[place[1]]],
                gradients[numbers[place[2]]], gradients[numbers[place[3]]]);
            uint unknown = Vector128.Equals(number, Vector128<int>.Zero).ExtractMostSignificantBits();
            if ((inReach.ExtractMostSignificantBits() & unknown) != 0)
            {
                number = Learn(offsets.Slice(block, 16), place, numbers, seed, xsb, ysb, zsb, wsb);
                learned = true;
            }

            Vector256<double> valuePart =
                (Avx.ConvertToVector256Double((number << 24) >> 24) * dx) +
                (Avx.ConvertToVector256Double((number << 16) >> 24) * dy) +
                (Avx.ConvertToVector256Double((number << 8) >> 24) * dz) +
                (Avx.ConvertToVector256Double(number >> 24) * dw);

            attn *= attn;

            // An entry out of reach adds +0.0. The sum starts at +0.0 and never becomes -0.0, so that changes no bit.
            Vector256<double> term = inReach & (attn * attn * valuePart);
            value += term[0];
            value += term[1];
            value += term[2];
            value += term[3];
        }

        if (learned)
        {
            Remember(ref slot, version, seed, xsb, ysb, zsb, wsb, numbers);
        }

        return value;
    }

    private static Vector128<int> Learn(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<byte> place, Span<byte> numbers, long seed, int xsb, int ysb, int zsb, int wsb)
    {
        // Hashes the lattice points of a block's four entries, puts their numbers into the copy and returns their gradients.
        var a = Vector256.Create((ulong)HashStartA);
        var b = Vector256.Create((ulong)HashStartB);
        Round(ref a, ref b, Words(xsb, offsets[0..4]));
        Round(ref a, ref b, Words(ysb, offsets[4..8]));
        Round(ref a, ref b, Words(zsb, offsets[8..12]));
        Round(ref a, ref b, Words(wsb, offsets[12..]));
        ReadOnlySpan<int> gradients = PackedGradients4D;
        Vector256<ulong> number = Index(a, b, seed, (uint)gradients.Length - 1) + Vector256.Create(1UL);
        for (int lane = 0; lane < 4; lane++)
        {
            numbers[place[lane]] = (byte)number[lane];
        }

        return Vector128.Create(
            gradients[(int)number[0]], gradients[(int)number[1]], gradients[(int)number[2]], gradients[(int)number[3]]);
    }

    private static double SumOneByOne(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<double> constants, ReadOnlySpan<byte> places, uint mixed, bool again, long seed, int xsb, int ysb, int zsb, int wsb, double dx0, double dy0, double dz0, double dw0)
    {
        // One entry at a time, for processors without AVX2: the memory of the cell's gradient numbers is the same.
        Span<byte> numbers = stackalloc byte[256];
        ref Slot<Memory4D> slot = ref s_memory4D[(int)(mixed >> 26)];

        // With an odd version nothing is stored.
        long version = again ? Recall(ref slot, seed, xsb, ysb, zsb, wsb, numbers) : 1;
        bool learned = false;
        ReadOnlySpan<double> gradients = Gradients4D;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int block = 0; block < constants.Length; block += 16)
        {
            for (int at = block; at < block + 4; at++)
            {
                double dx = dx0 + constants[at];
                double dy = dy0 + constants[at + 4];
                double dz = dz0 + constants[at + 8];
                double dw = dw0 + constants[at + 12];
                double attn = SupportRadiusSquared - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);

                if (attn > 0)
                {
                    uint number = numbers[places[at]];
                    if (number == 0)
                    {
                        uint a = HashStartA;
                        uint b = HashStartB;
                        Round(ref a, ref b, unchecked((uint)(xsb + offsets[at])));
                        Round(ref a, ref b, unchecked((uint)(ysb + offsets[at + 4])));
                        Round(ref a, ref b, unchecked((uint)(zsb + offsets[at + 8])));
                        Round(ref a, ref b, unchecked((uint)(wsb + offsets[at + 12])));
                        number = Index(a, b, seed, (uint)gradients.Length / 4) + 1;
                        numbers[places[at]] = (byte)number;
                        learned = true;
                    }

                    ReadOnlySpan<double> gradient = gradients.Slice((int)(number - 1) * 4, 4);
                    double valuePart =
                        (gradient[0] * dx) +
                        (gradient[1] * dy) +
                        (gradient[2] * dz) +
                        (gradient[3] * dw);

                    attn *= attn;
                    value += attn * attn * valuePart;
                }
            }
        }

        if (learned)
        {
            Remember(ref slot, version, seed, xsb, ysb, zsb, wsb, numbers);
        }

        return value;
    }

    private static long Recall(ref Slot<Memory4D> slot, long seed, int xsb, int ysb, int zsb, int wsb, Span<byte> numbers)
    {
        // Copies into numbers what the slot holds, if it holds this cell and seed, and returns the slot's version.
        long version = Volatile.Read(ref slot.Version);
        if ((version & 1) == 0 && slot.Memory.Low == Pair(xsb, ysb) && slot.Memory.High == Pair(zsb, wsb) && slot.Memory.Seed == seed)
        {
            ((ReadOnlySpan<byte>)slot.Memory.Numbers).CopyTo(numbers);

            // A copy that another thread has written into meanwhile is not used.
            Volatile.ReadBarrier();
            if (Volatile.Read(ref slot.Version) != version)
            {
                numbers.Clear();
            }
        }

        return version;
    }

    private static void Remember(ref Slot<Memory4D> slot, long version, long seed, int xsb, int ysb, int zsb, int wsb, ReadOnlySpan<byte> numbers)
    {
        // Puts the copy into the slot it was read from, unless another thread has taken the slot meanwhile: what was found
        // here is then simply not kept.
        if ((version & 1) != 0 || Interlocked.CompareExchange(ref slot.Version, version + 1, version) != version)
        {
            return;
        }

        slot.Memory.Low = Pair(xsb, ysb);
        slot.Memory.High = Pair(zsb, wsb);
        slot.Memory.Seed = seed;
        numbers.CopyTo(slot.Memory.Numbers);
        Volatile.Write(ref slot.Version, version + 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Reach(ReadOnlySpan<double> constants, Span<int> reach, double dx0, double dy0, double dz0, double dw0)
    {
        // Writes where the entries in reach are, in the order of the list, and returns how many there are. Whether a
        // listed point is in reach differs from point to point, so a branch on it would often be predicted wrongly.
        int found = 0;

        for (int block = 0; block < constants.Length; block += 16)
        {
            ReadOnlySpan<double> constant = constants.Slice(block, 16);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[..4]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[4..8]);
            Vector256<double> dz = Vector256.Create(dz0) + Vector256.Create(constant[8..12]);
            Vector256<double> dw = Vector256.Create(dw0) + Vector256.Create(constant[12..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
            uint inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero).ExtractMostSignificantBits();

            // Every entry is written, and it is counted only if its bit is set.
            for (int lane = 0; lane < 4; lane++)
            {
                reach[found] = block + lane;
                found += (int)((inReach >> lane) & 1);
            }
        }

        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Terms(ReadOnlySpan<double> constants, ReadOnlySpan<double> gradients, ReadOnlySpan<int> lanes, ReadOnlySpan<ulong> gradientOf, double dx0, double dy0, double dz0, double dw0)
    {
        // The terms of the four entries, before they are added up.
        Vector256<double> dx = Vector256.Create(dx0) + Lanes(constants, lanes, 0);
        Vector256<double> dy = Vector256.Create(dy0) + Lanes(constants, lanes, 4);
        Vector256<double> dz = Vector256.Create(dz0) + Lanes(constants, lanes, 8);
        Vector256<double> dw = Vector256.Create(dw0) + Lanes(constants, lanes, 12);
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);

        ReadOnlySpan<double> gradient0 = gradients.Slice((int)gradientOf[0] * 4, 4);
        ReadOnlySpan<double> gradient1 = gradients.Slice((int)gradientOf[1] * 4, 4);
        ReadOnlySpan<double> gradient2 = gradients.Slice((int)gradientOf[2] * 4, 4);
        ReadOnlySpan<double> gradient3 = gradients.Slice((int)gradientOf[3] * 4, 4);
        Vector256<double> valuePart =
            (Vector256.Create(gradient0[0], gradient1[0], gradient2[0], gradient3[0]) * dx) +
            (Vector256.Create(gradient0[1], gradient1[1], gradient2[1], gradient3[1]) * dy) +
            (Vector256.Create(gradient0[2], gradient1[2], gradient2[2], gradient3[2]) * dz) +
            (Vector256.Create(gradient0[3], gradient1[3], gradient2[3], gradient3[3]) * dw);

        attn *= attn;
        return attn * attn * valuePart;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Hash(long seed, int xsb, int ysb, int zsb, int wsb, ReadOnlySpan<sbyte> offsets, ReadOnlySpan<int> reach, int found, Span<ulong> gradientOf)
    {
        // Writes the gradient number of each point in reach. With AVX2.
        uint count = (uint)Gradients4D.Length / 4;

        // Four points at a time. The last group can be short. Its other lanes hold an entry of the list all the
        // same (one that was not in reach, or the zero that the stack memory starts with), and what they give is
        // never read.
        for (int group = 0; group < found; group += 4)
        {
            ReadOnlySpan<int> lanes = reach.Slice(group, 4);
            var a = Vector256.Create((ulong)HashStartA);
            var b = Vector256.Create((ulong)HashStartB);
            Round(ref a, ref b, Words(xsb, offsets, lanes, 0));
            Round(ref a, ref b, Words(ysb, offsets, lanes, 4));
            Round(ref a, ref b, Words(zsb, offsets, lanes, 8));
            Round(ref a, ref b, Words(wsb, offsets, lanes, 12));
            Index(a, b, seed, count).CopyTo(gradientOf.Slice(group, 4));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FastFloor(double value)
    {
        // Through long, an index that does not fit in an integer wraps on every platform instead of saturating
        // next to the point's true cell. ZeroInRange relies on that.
        // The processor's own conversion is used. For a value that no long holds, and for NaN, its result differs
        // between processors, and any result will do: such a value takes a coordinate that is NaN, infinite or
        // beyond 2^62, so the distance from whatever cell comes out is as large, nothing is in reach, and
        // ZeroInRange throws.
        int integer = unchecked((int)double.ConvertToIntegerNative<long>(value));
        return value < integer ? integer - 1 : integer;
    }

    /// <summary>Returns zero for a point in range and rejects any other.</summary>
    /// <remarks>
    /// A lattice index or index sum that does not fit in an integer wraps, which moves the cell more than
    /// a billion units away from the point. Nothing contributes at that distance, so the value of such a
    /// point is always zero and it always gets here. So does a coordinate that is not finite.
    /// </remarks>
    /// <param name="distance">The distances from the cell's origin, added up over the axes.</param>
    /// <returns>Zero.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double ZeroInRange(double distance)
    {
        if (!(distance < WrappedCellDistance))
        {
            ThrowOutOfRange();
        }

        return 0.0;
    }

    [DoesNotReturn]
    private static void ThrowOutOfRange()
    {
        // The documented exception type, which the published dense lookup implementation also produced.
#pragma warning disable CA2201
        throw new IndexOutOfRangeException();
#pragma warning restore CA2201
    }

    /// <summary>The first 8 bytes of a filled table. It names the version of the values.</summary>
    /// <remarks>
    /// It contains a byte twice, so no permutation, which is what versions up to 0.1.6 wrote, can begin with it.
    /// </remarks>
    private static ReadOnlySpan<byte> TableMarker => "OSNV0002"u8;

    private static void WriteSeed(long seed, Span<byte> table)
    {
        table.Clear();
        TableMarker.CopyTo(table);
        BinaryPrimitives.WriteInt64LittleEndian(table[TableMarker.Length..], seed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ReadSeed(ReadOnlySpan<byte> permutation)
    {
        // The marker's 8 bytes as one number: one comparison, on every static call. The caller has checked the length.
        if (BinaryPrimitives.ReadUInt64LittleEndian(permutation) != BinaryPrimitives.ReadUInt64LittleEndian(TableMarker))
        {
            ThrowNotInitialized(nameof(permutation));
        }

        return BinaryPrimitives.ReadInt64LittleEndian(permutation[TableMarker.Length..]);
    }

    [DoesNotReturn]
    private static void ThrowNotInitialized(string parameterName)
    {
        throw new ArgumentException(
            "The tables were not filled by this version's Initialize. Call Initialize with the seed again.",
            parameterName);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Part(double fraction, int parts)
    {
        // Which of the equal parts of the cell the fraction is in. Rounding can give a fraction of 1 or a little
        // outside 0 to 1; the result stays in the table. So it does for NaN and for a huge fraction, which the
        // processor's conversion turns into different numbers on different processors; such a point has nothing
        // in reach in any box.
        return Math.Min(unchecked((uint)double.ConvertToIntegerNative<int>(fraction * parts)), (uint)(parts - 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Round(ref uint a, ref uint b, uint word)
    {
        // Mixes one word into the 64-bit state by one 32 x 32 to 64 bit multiplication.
        ulong product = (ulong)(a ^ word) * HashMultiplier;
        a = b ^ (uint)(product >> 32);
        b = unchecked((uint)product);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Index(uint a, uint b, long seed, uint count)
    {
        // Two rounds before the seed: without them, two chosen seeds could show the same gradients along a column.
        Round(ref a, ref b, HashBeforeSeed1);
        Round(ref a, ref b, HashBeforeSeed2);
        a ^= unchecked((uint)seed);
        b ^= unchecked((uint)(seed >> 32));
        Round(ref a, ref b, HashAfterSeed1);
        Round(ref a, ref b, HashAfterSeed2);
        Round(ref a, ref b, HashAfterSeed3);
        Round(ref a, ref b, HashAfterSeed4);
        Round(ref a, ref b, HashAfterSeed5);
        return (((a ^ b) >> 8) * count) >> 24;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Round(ref Vector256<ulong> a, ref Vector256<ulong> b, Vector256<ulong> word)
    {
        // Round and Index on four states at once, with AVX2. A state is in the low half of its lane; the multiplication
        // reads nothing else, so what the high halves hold does not matter.
        Vector256<ulong> product = Avx2.Multiply((a ^ word).AsUInt32(), Vector256.Create(HashMultiplier));
        a = b ^ (product >>> 32);
        b = product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Index(Vector256<ulong> a, Vector256<ulong> b, long seed, uint count)
    {
        Round(ref a, ref b, Vector256.Create((ulong)HashBeforeSeed1));
        Round(ref a, ref b, Vector256.Create((ulong)HashBeforeSeed2));
        a ^= Vector256.Create(unchecked((ulong)seed));
        b ^= Vector256.Create(unchecked((ulong)seed) >> 32);
        Round(ref a, ref b, Vector256.Create((ulong)HashAfterSeed1));
        Round(ref a, ref b, Vector256.Create((ulong)HashAfterSeed2));
        Round(ref a, ref b, Vector256.Create((ulong)HashAfterSeed3));
        Round(ref a, ref b, Vector256.Create((ulong)HashAfterSeed4));
        Round(ref a, ref b, Vector256.Create((ulong)HashAfterSeed5));

        // The count is at most 256, so the 32-bit product of the scalar code does not overflow and this one is the same.
        return Avx2.Multiply((a ^ b).AsUInt32() >>> 8, Vector256.Create(count)) >>> 24;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Words(int cell, ReadOnlySpan<sbyte> offsets, ReadOnlySpan<int> lanes, int axis)
    {
        // The coordinates along one axis of the lattice points of four entries.
        return Vector256.Create(
            unchecked((ulong)(cell + offsets[lanes[0] + axis])),
            unchecked((ulong)(cell + offsets[lanes[1] + axis])),
            unchecked((ulong)(cell + offsets[lanes[2] + axis])),
            unchecked((ulong)(cell + offsets[lanes[3] + axis])));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Words(int cell, ReadOnlySpan<sbyte> offsets)
    {
        // The coordinates along one axis of the lattice points of a block.
        return Vector256.Create(
            unchecked((ulong)(cell + offsets[0])),
            unchecked((ulong)(cell + offsets[1])),
            unchecked((ulong)(cell + offsets[2])),
            unchecked((ulong)(cell + offsets[3])));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Lanes(ReadOnlySpan<double> constants, ReadOnlySpan<int> lanes, int axis)
    {
        // One number of each of four entries.
        return Vector256.Create(constants[lanes[0] + axis], constants[lanes[1] + axis], constants[lanes[2] + axis], constants[lanes[3] + axis]);
    }

    /// <summary>One slot of the memory of cells.</summary>
    /// <typeparam name="TMemory">What a slot holds for its cell.</typeparam>
    /// <remarks>
    /// The version is odd while the slot is being written. A reader copies the slot and takes the copy only if the
    /// version was even and did not move; a writer takes a slot only at the version it read. So a thread never uses a
    /// half-written slot and never waits for another. The whole key is compared: every cell index and the seed. A slot
    /// holds only gradient numbers, which the key determines.
    /// </remarks>
    [StructLayout(LayoutKind.Auto)]
    private struct Slot<TMemory>
        where TMemory : struct
    {
        public long Version;
        public TMemory Memory;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Recall<TMemory>(ref Slot<TMemory> slot, out TMemory memory)
        where TMemory : struct
    {
        // Returns the version the slot had. A copy that cannot be used is left empty.
        long version = Volatile.Read(ref slot.Version);
        memory = slot.Memory;
        Volatile.ReadBarrier();
        if ((version & 1) != 0 || Volatile.Read(ref slot.Version) != version)
        {
            memory = default;
        }

        return version;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Remember<TMemory>(ref Slot<TMemory> slot, long version, in TMemory memory)
        where TMemory : struct
    {
        // If another thread has taken the slot meanwhile, what was found here is simply not kept.
        if ((version & 1) == 0 && Interlocked.CompareExchange(ref slot.Version, version + 1, version) == version)
        {
            slot.Memory = memory;
            Volatile.Write(ref slot.Version, version + 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Mix(long seed, int x, int y, int z, int w)
    {
        // A number for a cell, a seed and the asking thread. Its top 6 bits say which of the 64 slots the cell uses, so
        // that threads mostly use different slots and their processors do not pass one to and fro. Only speed depends on
        // any of this.
        return unchecked(
            ((uint)x * 0x9E3779B1u) + ((uint)y * 0x85EBCA77u) + ((uint)z * 0xC2B2AE3Du) + ((uint)w * 0x27D4EB2Fu) +
            (((uint)seed ^ (uint)(seed >> 32)) * 0x165667B1u) + ((uint)Environment.CurrentManagedThreadId * 0x9E3779B9u));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AskedBefore(ref Notes notes, uint mixed)
    {
        // Whether this cell was the last one asked for in its slot, noting it if not. It only decides whether the memory
        // is used for this call: the memory compares the whole key itself. Scattered points write a note on every call,
        // so each thread has its own stretch of them, 4 cache lines long; 16 stretches, after which threads share.
        ref uint last = ref notes[((Environment.CurrentManagedThreadId & 15) << 6) | (int)(mixed >> 26)];
        if (last == mixed)
        {
            return true;
        }

        last = mixed;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Pair(int low, int high)
    {
        return (uint)low | ((ulong)(uint)high << 32);
    }

    [StructLayout(LayoutKind.Auto)]
    private struct Memory2D
    {
        public ulong Cell;
        public long Seed;

        /// <summary>4 bits for each of the 16 lattice points around the cell: a known bit and the gradient number.</summary>
        public ulong Points;
    }

    [InlineArray(64)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    private struct Slots2D
    {
        private Slot<Memory2D> first;
    }

    private static Slots2D s_memory2D;

    [StructLayout(LayoutKind.Auto)]
    private struct Memory3D
    {
        public ulong Cell;
        public int CellZ;
        public long Seed;

        /// <summary>For each of the 64 lattice points around the cell 1 plus its gradient's number, or 0.</summary>
        public Numbers64 Numbers;
    }

    [StructLayout(LayoutKind.Auto)]
    private struct Memory4D
    {
        public ulong Low;
        public ulong High;
        public long Seed;

        /// <summary>For each of the 256 lattice points around the cell 1 plus its gradient's number, or 0.</summary>
        public Numbers256 Numbers;
    }

    [InlineArray(64)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Numbers64
    {
        private byte first;
    }

    [InlineArray(256)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Numbers256
    {
        private byte first;
    }

    [InlineArray(64)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Slots3D
    {
        private Slot<Memory3D> first;
    }

    [InlineArray(64)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Slots4D
    {
        private Slot<Memory4D> first;
    }

    [InlineArray(64 * 16)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Notes
    {
        private uint first;
    }

    private static Notes s_asked2D;

    private static Notes s_asked3D;

    private static Notes s_asked4D;

    private static Slots3D s_memory3D;

    private static Slots4D s_memory4D;

    private static void ValidateInitializationBuffers(
        Span<byte> permutation,
        Span<byte> permutation2D,
        Span<byte> permutation3D,
        Span<byte> permutation4D,
        Span<byte> sourceScratch)
    {
        ValidateBuffer(permutation, PermutationTableLength, nameof(permutation));
        ValidateBuffer(permutation2D, PermutationTableLength, nameof(permutation2D));
        ValidateBuffer(permutation3D, PermutationTableLength, nameof(permutation3D));
        ValidateBuffer(permutation4D, PermutationTableLength, nameof(permutation4D));
        ValidateBuffer(sourceScratch, SourceScratchLength, nameof(sourceScratch));

        permutation = permutation[..PermutationTableLength];
        permutation2D = permutation2D[..PermutationTableLength];
        permutation3D = permutation3D[..PermutationTableLength];
        permutation4D = permutation4D[..PermutationTableLength];
        sourceScratch = sourceScratch[..SourceScratchLength];

        ValidateNoOverlap(permutation, permutation2D, nameof(permutation2D));
        ValidateNoOverlap(permutation, permutation3D, nameof(permutation3D));
        ValidateNoOverlap(permutation, permutation4D, nameof(permutation4D));
        ValidateNoOverlap(permutation, sourceScratch, nameof(sourceScratch));
        ValidateNoOverlap(permutation2D, permutation3D, nameof(permutation3D));
        ValidateNoOverlap(permutation2D, permutation4D, nameof(permutation4D));
        ValidateNoOverlap(permutation2D, sourceScratch, nameof(sourceScratch));
        ValidateNoOverlap(permutation3D, permutation4D, nameof(permutation4D));
        ValidateNoOverlap(permutation3D, sourceScratch, nameof(sourceScratch));
        ValidateNoOverlap(permutation4D, sourceScratch, nameof(sourceScratch));
    }

    private static void ValidateNoOverlap(ReadOnlySpan<byte> buffer, ReadOnlySpan<byte> other, string parameterName)
    {
        if (buffer.Overlaps(other))
        {
            throw new ArgumentException("The initialization buffers must not overlap.", parameterName);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ValidateEvaluationTables(
        ReadOnlySpan<byte> permutation,
        ReadOnlySpan<byte> dimensionPermutation)
    {
        ValidateBuffer(permutation, PermutationTableLength, nameof(permutation));
        ValidateBuffer(dimensionPermutation, PermutationTableLength, nameof(dimensionPermutation));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ValidateBuffer(ReadOnlySpan<byte> buffer, int minimumLength, string parameterName)
    {
        if (buffer.Length < minimumLength)
        {
            ThrowTooShort(minimumLength, parameterName);
        }
    }

    [DoesNotReturn]
    private static void ThrowTooShort(int minimumLength, string parameterName)
    {
        // Apart from the check, so that the check is small enough to be inlined where it is called.
        throw new ArgumentException(
            string.Create(CultureInfo.InvariantCulture, $"The buffer must contain at least {minimumLength} bytes."),
            parameterName);
    }
}
