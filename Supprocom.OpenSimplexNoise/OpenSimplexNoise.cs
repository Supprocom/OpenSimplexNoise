// Source: https://gist.github.com/digitalshadow/134a3a02b67cecd72181

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

/// <summary>Evaluates deterministic OpenSimplex noise in two, three, or four dimensions.</summary>
/// <remarks>
/// An instance holds only its seed. The static overloads read it from buffers filled by <see cref="Initialize"/>.
/// Evaluating also keeps the gradient numbers of lattice cells that are asked for more than once, so that nearby points
/// are not hashed again. It keeps them in a memory of a fixed size outside the managed heap, one for the process, whose
/// parts threads that run at the same time normally do not share. It changes no value.
/// </remarks>
[SuppressMessage("Naming", "CA1724", Justification = "The published type and namespace are preserved for source and binary compatibility.")]
[SuppressMessage("Design", "MA0053", Justification = "The published class supports inheritance; sealing it would break existing consumers.")]
public partial class OpenSimplexNoise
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
    // UGG override: UGG7001
    // Why: This factor is part of the noise's definition: another value would give every seed a different world.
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
    private const double NORM_3D = 1.0 / 103.0;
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

    /// <summary>Tells a point in its own cell from one whose cell index wrapped.</summary>
    /// <remarks>
    /// The first is at most 9 from the cell's origin, summed over four axes. The second is at least
    /// SQUISH_4D * 2^32 away, about 1.3 billion. Any value between the two would do.
    /// </remarks>
    private const double WrappedCellDistance = 1_000_000.0;

    /// <summary>The number of bytes required by each table.</summary>
    // UGG override: UGG7001
    // Why: This is the published size of the caller's buffer, and a shorter one is refused with an exception.
    public const int PermutationTableLength = 256;

    /// <summary>The number of scratch bytes required during initialization.</summary>
    // UGG override: UGG7001
    // Why: This is the published size of the caller's buffer, and a shorter one is refused with an exception.
    public const int SourceScratchLength = 256;

    /// <summary>The bits that number the slots of a region for 2D.</summary>
    /// <remarks>
    /// The sizes of the memory of cells decide its size and who shares what; no value depends on any of them. A 2D slot
    /// is small and a row of a large grid goes through many cells: 64 slots, 2 KB.
    /// </remarks>
    // UGG override: UGG7001
    // Why: This sizes a cache: a cell that has lost its place in it is hashed again, so another size changes speed and no value.
    private const int SlotBits2D = 6;

    /// <summary>The bits that number the slots of a region for 3D: 32 slots, 3 KB.</summary>
    // UGG override: UGG7001
    // Why: This sizes a cache: a cell that has lost its place in it is hashed again, so another size changes speed and no value.
    private const int SlotBits3D = 5;

    /// <summary>The bits that number the slots of a region for 4D: 16 slots, 5 KB. A 4D slot is large.</summary>
    // UGG override: UGG7001
    // Why: This sizes a cache: a cell that has lost its place in it is hashed again, so another size changes speed and no value.
    private const int SlotBits4D = 4;

    /// <summary>The bits that number the regions. 64 regions: threads that run at once seldom meet in one.</summary>
    // UGG override: UGG7001
    // Why: This sizes a cache: threads that share a part of it only lose time, so another size changes speed and no value.
    private const int RegionBits = 6;

    /// <summary>The regions of the memory, a power of two so that a region's number is made of bits.</summary>
    private const int RegionCount = 1 << RegionBits;

    /// <summary>The bits of a stack address that do not tell threads apart.</summary>
    /// <remarks>
    /// Half a megabyte: less than the distance between two threads' stacks, and far more than the depth of calls within
    /// one thread usually changes by.
    /// </remarks>
    // UGG override: UGG7001
    // Why: This only decides which threads share a part of a cache, so another number changes speed and no value.
    private const int StackShift = 19;

    /// <summary>The longest cache line of the processors we build for, so that a region shares no line with another.</summary>
    /// <remarks>Apple's processors have lines of 128 bytes, x86 processors of 64.</remarks>
    private const int CacheLine = 128;

    /// <summary>The lattice points around a 3D cell that the tables name, each with its byte in the memory.</summary>
    // UGG override: UGG7001
    // Why: There is one byte for each lattice point around a cell that the tables name, so the number changes only with them.
    private const int PlacesAround3D = 64;

    /// <summary>The lattice points around a 4D cell that the tables name, each with its byte in the memory.</summary>
    // UGG override: UGG7001
    // Why: There is one byte for each lattice point around a cell that the tables name, so the number changes only with them.
    private const int PlacesAround4D = 256;

    /// <summary>The 64-bit words that fill a region up to a whole number of cache lines.</summary>
    private const int PaddingWords = 8;

    /// <summary>The components of a 2D gradient.</summary>
    // UGG override: UGG7001
    // Why: A gradient has one component for each axis, so the number changes only with the dimension.
    private const int Components2D = 2;

    /// <summary>The components of a 3D gradient.</summary>
    // UGG override: UGG7001
    // Why: A gradient has one component for each axis, so the number changes only with the dimension.
    private const int Components3D = 3;

    /// <summary>The components of a 4D gradient.</summary>
    // UGG override: UGG7001
    // Why: A gradient has one component for each axis, so the number changes only with the dimension.
    private const int Components4D = 4;

    /// <summary>The entries of a block of the tables' lists, one for each lane of a 256-bit vector.</summary>
    // UGG override: UGG7001
    // Why: The tables are laid out in blocks of this many entries, so the number changes only with them.
    private const int BlockLanes = 4;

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
        ref Region region = ref Here();
        if (!AskedBefore(region.Asked2D, (int)(mixed >> (32 - SlotBits2D)), mixed))
        {
            // Nothing is known yet, and nothing is kept.
            if (!Avx2.IsSupported)
            {
                return SumEveryEntry(box, seed, xsb, ysb, dx0, dy0);
            }

            ulong none = 0;
            return SumInLanes(box, seed, xsb, ysb, dx0, dy0, ref none);
        }

        return SumRemembered(box, seed, xsb, ysb, dx0, dy0, ref region.Cells2D[(int)(mixed >> (32 - SlotBits2D))]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumRemembered(int box, long seed, int xsb, int ysb, double dx0, double dy0, ref Slot<Memory2D> slot)
    {
        // A cell asked for before. It is a method of its own, as in the other dimensions: the runtime compiles each method
        // for the way it has been used, and first visits, however many came first, say nothing about this one.
        ulong cell = Pair(xsb, ysb);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumInLanes(int box, long seed, int xsb, int ysb, double dx0, double dy0, ref ulong points)
    {
        // A block of four entries at a time, with AVX2: the reach test, the gradient numbers out of the cell's memory
        // and the terms in lanes. Every entry of a block gets a term; the terms of those out of reach are made +0.0.
        // The box's list, cut out of the tables once. It is a run of blocks of four entries, laid out for lanes.
        int width = Vector256<double>.Count;
        int first = BoxStart2D[box] * width;
        int length = BoxBlocks2D[box] * width;
        ReadOnlySpan<sbyte> offsets = Offsets2D.Slice(first * Components2D, length * Components2D);
        ReadOnlySpan<double> constants = Constants2D.Slice(first * Components2D, length * Components2D);
        ReadOnlySpan<byte> places = Places2D.Slice(first, length);
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int entry = 0; entry < places.Length; entry += width)
        {
            ReadOnlySpan<double> constant = constants.Slice(entry * 2, width * 2);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[..width]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[width..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy);
            var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);

            // Where each entry's lattice point has its 4 bits in the memory: a known bit above the gradient number.
            ReadOnlySpan<byte> place = places.Slice(entry, width);
            // UGG override: UGG4002
            // Why: The slice holds the four places of a block as the tables have them, so its four bytes make the number.
            Vector256<ulong> places64 = Avx2.ConvertToVector256Int64(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(place)).AsByte()).AsUInt64();
            Vector256<ulong> remembered = Avx2.ShiftRightLogicalVariable(Vector256.Create(points), places64);
            Vector256<double> known = (remembered << 60).AsDouble();
            Vector256<ulong> number = remembered & Vector256.Create(7UL);

            // Hash only if a point in reach is not known yet.
            if ((inReach.ExtractMostSignificantBits() & ~known.ExtractMostSignificantBits()) != 0)
            {
                number = Numbers(seed, xsb, ysb, offsets.Slice(entry * 2, width * 2));
                Vector256<ulong> learned = number | Vector256.Create(8UL);
                Vector256<ulong> placed = Avx2.ShiftLeftLogicalVariable(learned, places64);
                Vector128<ulong> half = placed.GetLower() | placed.GetUpper();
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
        int width = Vector256<double>.Count;
        var a = Vector256.Create((ulong)HashStartA);
        var b = Vector256.Create((ulong)HashStartB);
        Round(ref a, ref b, Words(xsb, offsets[..width]));
        Round(ref a, ref b, Words(ysb, offsets[width..]));
        // The packed components hold one gradient in each byte.
        return Index(a, b, seed, sizeof(ulong));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Component(Vector256<ulong> bytes)
    {
        // The components of four gradients from their bytes, which hold the component plus 16. The byte is put into the
        // low bits of 2 to the 52nd; taking that number and the 16 away again leaves the component, exactly.
        Vector256<ulong> bits = (bytes & Vector256.Create(255UL)) | Vector256.Create(0x4330000000000000UL);
        return bits.AsDouble() - Vector256.Create(4503599627370496.0 + 16.0);
    }

    private static double SumEveryEntry(int box, long seed, int xsb, int ysb, double dx0, double dy0)
    {
        // A cell asked for the first time, without AVX2: every entry of the list is hashed and added, four at a time in
        // four states side by side, with no list of the points in reach and no branch on reach. Nothing is kept.
        int first = BoxStart2D[box] * BlockLanes;
        int length = BoxBlocks2D[box] * BlockLanes;
        ReadOnlySpan<sbyte> offsets = Offsets2D.Slice(first * Components2D, length * Components2D);
        ReadOnlySpan<double> constants = Constants2D.Slice(first * Components2D, length * Components2D);
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int entry = 0; entry < length; entry += BlockLanes)
        {
            ReadOnlySpan<sbyte> offset = offsets.Slice(entry * Components2D, BlockLanes * Components2D);
            ReadOnlySpan<double> constant = constants.Slice(entry * Components2D, BlockLanes * Components2D);
            uint a0 = HashStartA;
            uint b0 = HashStartB;
            uint a1 = HashStartA;
            uint b1 = HashStartB;
            uint a2 = HashStartA;
            uint b2 = HashStartB;
            uint a3 = HashStartA;
            uint b3 = HashStartB;
            Round(ref a0, ref b0, unchecked((uint)(xsb + offset[0])));
            Round(ref a1, ref b1, unchecked((uint)(xsb + offset[1])));
            Round(ref a2, ref b2, unchecked((uint)(xsb + offset[2])));
            Round(ref a3, ref b3, unchecked((uint)(xsb + offset[3])));
            Round(ref a0, ref b0, unchecked((uint)(ysb + offset[BlockLanes])));
            Round(ref a1, ref b1, unchecked((uint)(ysb + offset[BlockLanes + 1])));
            Round(ref a2, ref b2, unchecked((uint)(ysb + offset[BlockLanes + 2])));
            Round(ref a3, ref b3, unchecked((uint)(ysb + offset[BlockLanes + 3])));

            RestOfIndexEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, seed);

            // The packed components hold one gradient in each byte.
            value += Term(constant, 0, (((a0 ^ b0) >> 8) * sizeof(ulong)) >> 24, dx0, dy0);
            value += Term(constant, 1, (((a1 ^ b1) >> 8) * sizeof(ulong)) >> 24, dx0, dy0);
            value += Term(constant, 2, (((a2 ^ b2) >> 8) * sizeof(ulong)) >> 24, dx0, dy0);
            value += Term(constant, 3, (((a3 ^ b3) >> 8) * sizeof(ulong)) >> 24, dx0, dy0);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RoundEach(ref uint a0, ref uint b0, ref uint a1, ref uint b1, ref uint a2, ref uint b2, ref uint a3, ref uint b3, uint word)
    {
        // One round of the same word on each of four states.
        Round(ref a0, ref b0, word);
        Round(ref a1, ref b1, word);
        Round(ref a2, ref b2, word);
        Round(ref a3, ref b3, word);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RestOfIndexEach(ref uint a0, ref uint b0, ref uint a1, ref uint b1, ref uint a2, ref uint b2, ref uint a3, ref uint b3, long seed)
    {
        // The rest of Index's rounds, each for all four states before the next, so that their multiplications can be
        // under way together.
        RoundEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashBeforeSeed1);
        RoundEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashBeforeSeed2);
        uint low = unchecked((uint)seed);
        uint high = unchecked((uint)(seed >> 32));
        a0 ^= low;
        b0 ^= high;
        a1 ^= low;
        b1 ^= high;
        a2 ^= low;
        b2 ^= high;
        a3 ^= low;
        b3 ^= high;
        RoundEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed1);
        RoundEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed2);
        RoundEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed3);
        RoundEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed4);
        RoundEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed5);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Term(ReadOnlySpan<double> constant, int lane, uint number, double dx0, double dy0)
    {
        // The term of one entry of a block, +0.0 if it is out of reach.
        double dx = dx0 + constant[lane];
        double dy = dy0 + constant[BlockLanes + lane];
        double attn = SupportRadiusSquared - (dx * dx) - (dy * dy);

        // The components from their bytes, which hold them plus 16.
        int at = (int)number * 8;
        double valuePart = (((byte)(GradientBytesX2D >> at) - 16) * dx) + (((byte)(GradientBytesY2D >> at) - 16) * dy);

        double squared = attn * attn;
        return TermInReach(attn, squared * squared * valuePart);
    }

    private static double SumOneByOne(int box, long seed, int xsb, int ysb, double dx0, double dy0, ref ulong points)
    {
        // A cell asked for before, without AVX2: one entry at a time.
        int first = BoxStart2D[box] * BlockLanes;
        int length = BoxBlocks2D[box] * BlockLanes;
        ReadOnlySpan<sbyte> offsets = Offsets2D.Slice(first * Components2D, length * Components2D);
        ReadOnlySpan<double> constants = Constants2D.Slice(first * Components2D, length * Components2D);
        ReadOnlySpan<byte> places = Places2D.Slice(first, length);
        ReadOnlySpan<double> gradients = Gradients2D;
        double value = 0.0;

        // A cell that holds every point of the list needs no hashing.
        ulong listed = BoxKnown2D[box];
        if ((points & listed) == listed)
        {
            return SumKnown(constants, places, points, dx0, dy0);
        }

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int entry = 0; entry < places.Length; entry++)
        {
            int at = ((entry & ~(BlockLanes - 1)) * Components2D) + (entry & (BlockLanes - 1));
            double dx = dx0 + constants[at];
            double dy = dy0 + constants[at + BlockLanes];
            double attn = SupportRadiusSquared - (dx * dx) - (dy * dy);

            if (attn > 0)
            {
                int place = places[entry];
                uint remembered = (uint)(points >> place) & 15;
                // UGG override: UGG7001
                // Why: The fourth bit says that a point's number is known, so below it the point still has to be hashed.
                if (remembered < 8)
                {
                    uint a = HashStartA;
                    uint b = HashStartB;
                    Round(ref a, ref b, unchecked((uint)(xsb + offsets[at])));
                    Round(ref a, ref b, unchecked((uint)(ysb + offsets[at + BlockLanes])));
                    remembered = Index(a, b, seed, sizeof(ulong)) | 8;
                    points |= (ulong)remembered << place;
                }

                ReadOnlySpan<double> gradient = gradients.Slice((int)(remembered & 7) * Components2D, Components2D);
                double valuePart = (gradient[0] * dx) + (gradient[1] * dy);

                attn *= attn;
                value += attn * attn * valuePart;
            }
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumKnown(ReadOnlySpan<double> constants, ReadOnlySpan<byte> places, ulong points, double dx0, double dy0)
    {
        // With every point of the list known, nothing is hashed and no branch depends on which points are in reach:
        // every entry gets a term, and the terms of those out of reach are made +0.0. The sum starts at +0.0 and never
        // becomes -0.0, so adding +0.0 changes no bit of it.
        ReadOnlySpan<double> gradients = Gradients2D;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int entry = 0; entry < places.Length; entry++)
        {
            int at = ((entry & ~(BlockLanes - 1)) * Components2D) + (entry & (BlockLanes - 1));
            double dx = dx0 + constants[at];
            double dy = dy0 + constants[at + BlockLanes];
            double attn = SupportRadiusSquared - (dx * dx) - (dy * dy);
            ReadOnlySpan<double> gradient = gradients.Slice((int)((points >> places[entry]) & 7) * Components2D, Components2D);
            double valuePart = (gradient[0] * dx) + (gradient[1] * dy);
            double squared = attn * attn;
            value += TermInReach(attn, squared * squared * valuePart);
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double TermInReach(double attn, double term)
    {
        // The term if attn is above zero and +0.0 if not, by a mask and no branch. It has to be the term that is masked:
        // an entry that fills up a block has an infinite constant, and so has a point that is not finite, and their
        // term is not a number even with attn taken as zero.
        var inReach = Vector128.GreaterThan(Vector128.CreateScalarUnsafe(attn), Vector128<double>.Zero);
        return (inReach & Vector128.CreateScalarUnsafe(term)).ToScalar();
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
        int width = Vector256<double>.Count;
        uint mixed = Mix(seed, xsb, ysb, zsb, 0);
        ref Region region = ref Here();
        bool again = AskedBefore(region.Asked3D, (int)(mixed >> (32 - SlotBits3D)), mixed);
        ref Slot<Memory3D> slot = ref region.Cells3D[(int)(mixed >> (32 - SlotBits3D))];

        // The box's list, cut out of the tables once. It is a run of blocks of four entries, laid out for lanes.
        int first = BoxStart3D[box] * width * 3;
        int length = BoxBlocks3D[box] * width * 3;
        ReadOnlySpan<sbyte> offsets = Offsets3D.Slice(first, length);
        ReadOnlySpan<double> constants = Constants3D.Slice(first, length);
        ReadOnlySpan<byte> places = Places3D.Slice(first, length);

        if (!Avx2.IsSupported)
        {
            return again
                ? SumOneByOne(offsets, constants, places, ref slot, seed, xsb, ysb, zsb, dx0, dy0, dz0)
                : SumListed(offsets, constants, seed, xsb, ysb, zsb, dx0, dy0, dz0);
        }

        if (again)
        {
            return SumRemembered(offsets, constants, places, ref slot, seed, xsb, ysb, zsb, dx0, dy0, dz0);
        }

        Span<int> reach = stackalloc int[MostBlocks3D * width];
        int found = Reach(constants, reach, dx0, dy0, dz0);

        // The gradient numbers of the points in reach come first: they can be worked out four at a time.
        Span<ulong> gradientOf = stackalloc ulong[reach.Length];
        Hash(seed, xsb, ysb, zsb, offsets, reach, found, gradientOf);

        ReadOnlySpan<double> gradients = Gradients3D;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int group = 0; group < found; group += width)
        {
            Vector256<double> term = Terms(constants, gradients, reach.Slice(group, width), gradientOf.Slice(group, width), dx0, dy0, dz0);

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

    private static double SumRemembered(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<double> constants, ReadOnlySpan<byte> places, ref Slot<Memory3D> slot, long seed, int xsb, int ysb, int zsb, double dx0, double dy0, double dz0)
    {
        // A cell asked for before: block by block, with no list of the points in reach. Each entry of a block
        // gets a term, from the gradient that the memory holds for its lattice point; the terms of those out of reach are
        // made +0.0. A block with a point in reach that the memory does not hold is hashed, all four entries.
        // For each lattice point around the cell 1 plus its gradient's number, or 0. The stack memory starts as zeros.
        int width = Vector256<double>.Count;
        Span<byte> numbers = stackalloc byte[PlacesAround3D];
        long version = Recall(ref slot, seed, xsb, ysb, zsb, numbers);
        ReadOnlySpan<int> gradients = PackedGradients3D;
        bool learned = false;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int block = 0; block < constants.Length; block += width * 3)
        {
            ReadOnlySpan<double> constant = constants.Slice(block, width * 3);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[0..width]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[width..(width * 2)]);
            Vector256<double> dz = Vector256.Create(dz0) + Vector256.Create(constant[(width * 2)..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
            var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);

            ReadOnlySpan<byte> place = places.Slice(block, width);
            var number = Vector128.Create(
                gradients[numbers[place[0]]], gradients[numbers[place[1]]],
                gradients[numbers[place[2]]], gradients[numbers[place[3]]]);
            uint unknown = Vector128.Equals(number, Vector128<int>.Zero).ExtractMostSignificantBits();
            if ((inReach.ExtractMostSignificantBits() & unknown) != 0)
            {
                number = Learn(offsets.Slice(block, width * 3), place, numbers, seed, xsb, ysb, zsb);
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
        int width = Vector256<double>.Count;
        var a = Vector256.Create((ulong)HashStartA);
        var b = Vector256.Create((ulong)HashStartB);
        Round(ref a, ref b, Words(xsb, offsets[0..width]));
        Round(ref a, ref b, Words(ysb, offsets[width..(width * 2)]));
        Round(ref a, ref b, Words(zsb, offsets[(width * 2)..]));
        ReadOnlySpan<int> gradients = PackedGradients3D;
        Vector256<ulong> number = Index(a, b, seed, (uint)gradients.Length - 1) + Vector256.Create(1UL);
        for (int lane = 0; lane < width; lane++)
        {
            numbers[place[lane]] = (byte)number[lane];
        }

        return Vector128.Create(
            gradients[(int)number[0]], gradients[(int)number[1]], gradients[(int)number[2]], gradients[(int)number[3]]);
    }

    private static double SumListed(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<double> constants, long seed, int xsb, int ysb, int zsb, double dx0, double dy0, double dz0)
    {
        // A cell asked for the first time, without AVX2: the points in reach are listed, hashed and then added, with no
        // branch on reach between them. Nothing is kept.
        ReadOnlySpan<double> gradients = Gradients3D;
        Span<int> reach = stackalloc int[MostBlocks3D * BlockLanes];
        int found = ReachByTwos(constants, reach, dx0, dy0, dz0);
        double value = 0.0;

        Span<ulong> hashed = stackalloc ulong[MostBlocks3D * BlockLanes];
        HashByTwos(seed, xsb, ysb, zsb, offsets, reach, found, hashed);

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int listed = 0; listed < found; listed++)
        {
            int at = reach[listed];
            double dx = dx0 + constants[at];
            double dy = dy0 + constants[at + BlockLanes];
            double dz = dz0 + constants[at + (BlockLanes * 2)];
            double attn = SupportRadiusSquared - (dx * dx) - (dy * dy) - (dz * dz);

            ReadOnlySpan<double> gradient = gradients.Slice((int)hashed[listed] * Components3D, Components3D);
            double valuePart =
                (gradient[0] * dx) +
                (gradient[1] * dy) +
                (gradient[2] * dz);

            attn *= attn;
            value += attn * attn * valuePart;
        }

        return value;
    }

    private static double SumOneByOne(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<double> constants, ReadOnlySpan<byte> places, ref Slot<Memory3D> slot, long seed, int xsb, int ysb, int zsb, double dx0, double dy0, double dz0)
    {
        // A cell asked for before, without AVX2: one entry at a time, with the memory of the cell's gradient numbers.
        Span<byte> numbers = stackalloc byte[PlacesAround3D];
        long version = Recall(ref slot, seed, xsb, ysb, zsb, numbers);
        bool learned = false;
        ReadOnlySpan<double> gradients = Gradients3D;
        Span<int> reach = stackalloc int[MostBlocks3D * BlockLanes];
        int found = ReachByTwos(constants, reach, dx0, dy0, dz0);
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int listed = 0; listed < found; listed++)
        {
            int at = reach[listed];
            double dx = dx0 + constants[at];
            double dy = dy0 + constants[at + BlockLanes];
            double dz = dz0 + constants[at + (BlockLanes * 2)];
            double attn = SupportRadiusSquared - (dx * dx) - (dy * dy) - (dz * dz);

            uint number = numbers[places[at]];
            if (number == 0)
            {
                uint a = HashStartA;
                uint b = HashStartB;
                Round(ref a, ref b, unchecked((uint)(xsb + offsets[at])));
                Round(ref a, ref b, unchecked((uint)(ysb + offsets[at + BlockLanes])));
                Round(ref a, ref b, unchecked((uint)(zsb + offsets[at + (BlockLanes * 2)])));
                number = Index(a, b, seed, (uint)gradients.Length / Components3D) + 1;
                numbers[places[at]] = (byte)number;
                learned = true;
            }

            ReadOnlySpan<double> gradient = gradients.Slice((int)(number - 1) * Components3D, Components3D);
            double valuePart =
                (gradient[0] * dx) +
                (gradient[1] * dy) +
                (gradient[2] * dz);

            attn *= attn;
            value += attn * attn * valuePart;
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
        // Puts the copy into the slot it was read from.

        // UGG override: UGG3105
        // Why: Another thread is using this slot of the cache: the numbers found here are already used for this call, and the next one only has to find them again.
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
    private static int ReachByTwos(ReadOnlySpan<double> constants, Span<int> reach, double dx0, double dy0, double dz0)
    {
        // Reach with vectors of two lanes, which processors without AVX2 have. It lists where the x constants of the entries in reach are.
        int found = 0;

        for (int block = 0; block < constants.Length; block += Vector256<double>.Count * 3)
        {
            for (int lane = 0; lane < Vector256<double>.Count; lane += Vector128<double>.Count)
            {
                Vector128<double> dx = Vector128.Create(dx0) + Vector128.Create(constants.Slice(block + lane, Vector128<double>.Count));
                Vector128<double> dy = Vector128.Create(dy0) + Vector128.Create(constants.Slice(block + lane + (Vector256<double>.Count * 1), Vector128<double>.Count));
                Vector128<double> dz = Vector128.Create(dz0) + Vector128.Create(constants.Slice(block + lane + (Vector256<double>.Count * 2), Vector128<double>.Count));
                Vector128<double> attn = Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
                uint inReach = Vector128.GreaterThan(attn, Vector128<double>.Zero).ExtractMostSignificantBits();

                // Both entries are written, and each is counted only if its bit is set.
                reach[found] = block + lane;
                found += (int)(inReach & 1);
                reach[found] = block + lane + 1;
                found += (int)(inReach >> 1);
            }
        }

        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReachByTwos(ReadOnlySpan<double> constants, Span<int> reach, double dx0, double dy0, double dz0, double dw0)
    {
        // Reach with vectors of two lanes, which processors without AVX2 have. It lists where the x constants of the entries in reach are.
        int found = 0;

        for (int block = 0; block < constants.Length; block += Vector256<double>.Count * 4)
        {
            for (int lane = 0; lane < Vector256<double>.Count; lane += Vector128<double>.Count)
            {
                Vector128<double> dx = Vector128.Create(dx0) + Vector128.Create(constants.Slice(block + lane, Vector128<double>.Count));
                Vector128<double> dy = Vector128.Create(dy0) + Vector128.Create(constants.Slice(block + lane + (Vector256<double>.Count * 1), Vector128<double>.Count));
                Vector128<double> dz = Vector128.Create(dz0) + Vector128.Create(constants.Slice(block + lane + (Vector256<double>.Count * 2), Vector128<double>.Count));
                Vector128<double> dw = Vector128.Create(dw0) + Vector128.Create(constants.Slice(block + lane + (Vector256<double>.Count * 3), Vector128<double>.Count));
                Vector128<double> attn = Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
                uint inReach = Vector128.GreaterThan(attn, Vector128<double>.Zero).ExtractMostSignificantBits();

                // Both entries are written, and each is counted only if its bit is set.
                reach[found] = block + lane;
                found += (int)(inReach & 1);
                reach[found] = block + lane + 1;
                found += (int)(inReach >> 1);
            }
        }

        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Reach(ReadOnlySpan<double> constants, Span<int> reach, double dx0, double dy0, double dz0)
    {
        // Writes where the entries in reach are, in the order of the list, and returns how many there are. Whether a
        // listed point is in reach differs from point to point, so a branch on it would often be predicted wrongly.
        int width = Vector256<double>.Count;
        int found = 0;

        for (int block = 0; block < constants.Length; block += width * 3)
        {
            ReadOnlySpan<double> constant = constants.Slice(block, width * 3);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[..width]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[width..(width * 2)]);
            Vector256<double> dz = Vector256.Create(dz0) + Vector256.Create(constant[(width * 2)..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
            uint inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero).ExtractMostSignificantBits();

            // Every entry is written, and it is counted only if its bit is set.
            for (int lane = 0; lane < width; lane++)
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
        int width = Vector256<double>.Count;
        Vector256<double> dx = Vector256.Create(dx0) + Lanes(constants, lanes, 0);
        Vector256<double> dy = Vector256.Create(dy0) + Lanes(constants, lanes, width);
        Vector256<double> dz = Vector256.Create(dz0) + Lanes(constants, lanes, width * 2);
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);

        ReadOnlySpan<double> gradient0 = gradients.Slice((int)gradientOf[0] * Components3D, Components3D);
        ReadOnlySpan<double> gradient1 = gradients.Slice((int)gradientOf[1] * Components3D, Components3D);
        ReadOnlySpan<double> gradient2 = gradients.Slice((int)gradientOf[2] * Components3D, Components3D);
        ReadOnlySpan<double> gradient3 = gradients.Slice((int)gradientOf[3] * Components3D, Components3D);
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
        // Writes the gradient number of each point in reach.
        int width = Vector256<double>.Count;
        uint count = (uint)Gradients3D.Length / Components3D;

        // Four points at a time. The last group can be short. Its other lanes hold an entry of the list all the
        // same (one that was not in reach, or the zero that the stack memory starts with), and what they give is
        // never read.
        for (int group = 0; group < found; group += width)
        {
            ReadOnlySpan<int> lanes = reach.Slice(group, width);
            var a = Vector256.Create((ulong)HashStartA);
            var b = Vector256.Create((ulong)HashStartB);
            Round(ref a, ref b, Words(xsb, offsets, lanes, 0));
            Round(ref a, ref b, Words(ysb, offsets, lanes, width));
            Round(ref a, ref b, Words(zsb, offsets, lanes, width * 2));
            Index(a, b, seed, count).CopyTo(gradientOf.Slice(group, width));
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

        // UGG override: UGG3104, UGG7001
        // Why: Every value is promised to lie between -1 and 1, and the sum can pass that by a few percent at rare points.
        return value == 0.0 ? ZeroInRange(Math.Abs(dx0) + Math.Abs(dy0) + Math.Abs(dz0) + Math.Abs(dw0)) : Math.Clamp(value * NORM_4D, -1.0, 1.0);
    }

    private static double Sum(int box, long seed, int xsb, int ysb, int zsb, int wsb, double dx0, double dy0, double dz0, double dw0)
    {
        // Most of scattered points are the only one asked for in their cell. So a cell that is asked for the first time
        // is hashed and summed with nothing kept; from the second time on its gradient numbers come from the memory.
        int width = Vector256<double>.Count;
        uint mixed = Mix(seed, xsb, ysb, zsb, wsb);
        ref Region region = ref Here();
        bool again = AskedBefore(region.Asked4D, (int)(mixed >> (32 - SlotBits4D)), mixed);
        ref Slot<Memory4D> slot = ref region.Cells4D[(int)(mixed >> (32 - SlotBits4D))];

        // The box's list, cut out of the tables once. It is a run of blocks of four entries, laid out for lanes.
        int first = BoxStart4D[box] * width * 4;
        int length = BoxBlocks4D[box] * width * 4;
        ReadOnlySpan<sbyte> offsets = Offsets4D.Slice(first, length);
        ReadOnlySpan<double> constants = Constants4D.Slice(first, length);
        ReadOnlySpan<byte> places = Places4D.Slice(first, length);

        if (!Avx2.IsSupported)
        {
            return again
                ? SumOneByOne(offsets, constants, places, ref slot, seed, xsb, ysb, zsb, wsb, dx0, dy0, dz0, dw0)
                : SumListed(offsets, constants, seed, xsb, ysb, zsb, wsb, dx0, dy0, dz0, dw0);
        }

        if (again)
        {
            return SumRemembered(offsets, constants, places, ref slot, seed, xsb, ysb, zsb, wsb, dx0, dy0, dz0, dw0);
        }

        Span<int> reach = stackalloc int[MostBlocks4D * width];
        int found = Reach(constants, reach, dx0, dy0, dz0, dw0);

        // The gradient numbers of the points in reach come first: they can be worked out four at a time.
        Span<ulong> gradientOf = stackalloc ulong[reach.Length];
        Hash(seed, xsb, ysb, zsb, wsb, offsets, reach, found, gradientOf);

        ReadOnlySpan<double> gradients = Gradients4D;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int group = 0; group < found; group += width)
        {
            Vector256<double> term = Terms(constants, gradients, reach.Slice(group, width), gradientOf.Slice(group, width), dx0, dy0, dz0, dw0);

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

    [SkipLocalsInit]
    private static double SumRemembered(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<double> constants, ReadOnlySpan<byte> places, ref Slot<Memory4D> slot, long seed, int xsb, int ysb, int zsb, int wsb, double dx0, double dy0, double dz0, double dw0)
    {
        // A cell asked for before: block by block, with no list of the points in reach. Each entry of a block
        // gets a term, from the gradient that the memory holds for its lattice point; the terms of those out of reach are
        // made +0.0. A block with a point in reach that the memory does not hold is hashed, all four entries.
        // For each lattice point around the cell 1 plus its gradient's number, or 0. Recall fills all of it.
        int width = Vector256<double>.Count;
        Span<byte> numbers = stackalloc byte[PlacesAround4D];
        long version = Recall(ref slot, seed, xsb, ysb, zsb, wsb, numbers);
        ReadOnlySpan<int> gradients = PackedGradients4D;
        bool learned = false;
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int block = 0; block < constants.Length; block += width * 4)
        {
            ReadOnlySpan<double> constant = constants.Slice(block, width * 4);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[0..width]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[width..(width * 2)]);
            Vector256<double> dz = Vector256.Create(dz0) + Vector256.Create(constant[(width * 2)..(width * 3)]);
            Vector256<double> dw = Vector256.Create(dw0) + Vector256.Create(constant[(width * 3)..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
            var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);

            ReadOnlySpan<byte> place = places.Slice(block, width);
            var number = Vector128.Create(
                gradients[numbers[place[0]]], gradients[numbers[place[1]]],
                gradients[numbers[place[2]]], gradients[numbers[place[3]]]);
            uint unknown = Vector128.Equals(number, Vector128<int>.Zero).ExtractMostSignificantBits();
            if ((inReach.ExtractMostSignificantBits() & unknown) != 0)
            {
                number = Learn(offsets.Slice(block, width * 4), place, numbers, seed, xsb, ysb, zsb, wsb);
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
        int width = Vector256<double>.Count;
        var a = Vector256.Create((ulong)HashStartA);
        var b = Vector256.Create((ulong)HashStartB);
        Round(ref a, ref b, Words(xsb, offsets[0..width]));
        Round(ref a, ref b, Words(ysb, offsets[width..(width * 2)]));
        Round(ref a, ref b, Words(zsb, offsets[(width * 2)..(width * 3)]));
        Round(ref a, ref b, Words(wsb, offsets[(width * 3)..]));
        ReadOnlySpan<int> gradients = PackedGradients4D;
        Vector256<ulong> number = Index(a, b, seed, (uint)gradients.Length - 1) + Vector256.Create(1UL);
        for (int lane = 0; lane < width; lane++)
        {
            numbers[place[lane]] = (byte)number[lane];
        }

        return Vector128.Create(
            gradients[(int)number[0]], gradients[(int)number[1]], gradients[(int)number[2]], gradients[(int)number[3]]);
    }

    private static double SumListed(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<double> constants, long seed, int xsb, int ysb, int zsb, int wsb, double dx0, double dy0, double dz0, double dw0)
    {
        // A cell asked for the first time, without AVX2: the points in reach are listed, hashed and then added, with no
        // branch on reach between them. Nothing is kept.
        ReadOnlySpan<double> gradients = Gradients4D;
        Span<int> reach = stackalloc int[MostBlocks4D * BlockLanes];
        int found = ReachByTwos(constants, reach, dx0, dy0, dz0, dw0);
        double value = 0.0;

        Span<ulong> hashed = stackalloc ulong[MostBlocks4D * BlockLanes];
        HashByTwos(seed, xsb, ysb, zsb, wsb, offsets, reach, found, hashed);

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int listed = 0; listed < found; listed++)
        {
            int at = reach[listed];
            double dx = dx0 + constants[at];
            double dy = dy0 + constants[at + BlockLanes];
            double dz = dz0 + constants[at + (BlockLanes * 2)];
            double dw = dw0 + constants[at + (BlockLanes * 3)];
            double attn = SupportRadiusSquared - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);

            ReadOnlySpan<double> gradient = gradients.Slice((int)hashed[listed] * Components4D, Components4D);
            double valuePart =
                (gradient[0] * dx) +
                (gradient[1] * dy) +
                (gradient[2] * dz) +
                (gradient[3] * dw);

            attn *= attn;
            value += attn * attn * valuePart;
        }

        return value;
    }

    [SkipLocalsInit]
    private static double SumOneByOne(ReadOnlySpan<sbyte> offsets, ReadOnlySpan<double> constants, ReadOnlySpan<byte> places, ref Slot<Memory4D> slot, long seed, int xsb, int ysb, int zsb, int wsb, double dx0, double dy0, double dz0, double dw0)
    {
        // A cell asked for before, without AVX2: one entry at a time, with the memory of the cell's gradient numbers.
        Span<byte> numbers = stackalloc byte[PlacesAround4D];
        long version = Recall(ref slot, seed, xsb, ysb, zsb, wsb, numbers);
        bool learned = false;
        ReadOnlySpan<double> gradients = Gradients4D;
        Span<int> reach = stackalloc int[MostBlocks4D * BlockLanes];
        int found = ReachByTwos(constants, reach, dx0, dy0, dz0, dw0);
        double value = 0.0;

        // The entries of a list are in ascending order of the lattice point, which fixes the order of the sum.
        for (int listed = 0; listed < found; listed++)
        {
            int at = reach[listed];
            double dx = dx0 + constants[at];
            double dy = dy0 + constants[at + BlockLanes];
            double dz = dz0 + constants[at + (BlockLanes * 2)];
            double dw = dw0 + constants[at + (BlockLanes * 3)];
            double attn = SupportRadiusSquared - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);

            uint number = numbers[places[at]];
            if (number == 0)
            {
                uint a = HashStartA;
                uint b = HashStartB;
                Round(ref a, ref b, unchecked((uint)(xsb + offsets[at])));
                Round(ref a, ref b, unchecked((uint)(ysb + offsets[at + BlockLanes])));
                Round(ref a, ref b, unchecked((uint)(zsb + offsets[at + (BlockLanes * 2)])));
                Round(ref a, ref b, unchecked((uint)(wsb + offsets[at + (BlockLanes * 3)])));
                number = Index(a, b, seed, (uint)gradients.Length / Components4D) + 1;
                numbers[places[at]] = (byte)number;
                learned = true;
            }

            ReadOnlySpan<double> gradient = gradients.Slice((int)(number - 1) * Components4D, Components4D);
            double valuePart =
                (gradient[0] * dx) +
                (gradient[1] * dy) +
                (gradient[2] * dz) +
                (gradient[3] * dw);

            attn *= attn;
            value += attn * attn * valuePart;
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
        else
        {
            numbers.Clear();
        }

        return version;
    }

    private static void Remember(ref Slot<Memory4D> slot, long version, long seed, int xsb, int ysb, int zsb, int wsb, ReadOnlySpan<byte> numbers)
    {
        // Puts the copy into the slot it was read from.

        // UGG override: UGG3105
        // Why: Another thread is using this slot of the cache: the numbers found here are already used for this call, and the next one only has to find them again.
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
        int width = Vector256<double>.Count;
        int found = 0;

        for (int block = 0; block < constants.Length; block += width * 4)
        {
            ReadOnlySpan<double> constant = constants.Slice(block, width * 4);
            Vector256<double> dx = Vector256.Create(dx0) + Vector256.Create(constant[..width]);
            Vector256<double> dy = Vector256.Create(dy0) + Vector256.Create(constant[width..(width * 2)]);
            Vector256<double> dz = Vector256.Create(dz0) + Vector256.Create(constant[(width * 2)..(width * 3)]);
            Vector256<double> dw = Vector256.Create(dw0) + Vector256.Create(constant[(width * 3)..]);
            Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
            uint inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero).ExtractMostSignificantBits();

            // Every entry is written, and it is counted only if its bit is set.
            for (int lane = 0; lane < width; lane++)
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
        int width = Vector256<double>.Count;
        Vector256<double> dx = Vector256.Create(dx0) + Lanes(constants, lanes, 0);
        Vector256<double> dy = Vector256.Create(dy0) + Lanes(constants, lanes, width);
        Vector256<double> dz = Vector256.Create(dz0) + Lanes(constants, lanes, width * 2);
        Vector256<double> dw = Vector256.Create(dw0) + Lanes(constants, lanes, width * 3);
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);

        ReadOnlySpan<double> gradient0 = gradients.Slice((int)gradientOf[0] * Components4D, Components4D);
        ReadOnlySpan<double> gradient1 = gradients.Slice((int)gradientOf[1] * Components4D, Components4D);
        ReadOnlySpan<double> gradient2 = gradients.Slice((int)gradientOf[2] * Components4D, Components4D);
        ReadOnlySpan<double> gradient3 = gradients.Slice((int)gradientOf[3] * Components4D, Components4D);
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
        // Writes the gradient number of each point in reach.
        int width = Vector256<double>.Count;
        uint count = (uint)Gradients4D.Length / Components4D;

        // Four points at a time. The last group can be short. Its other lanes hold an entry of the list all the
        // same (one that was not in reach, or the zero that the stack memory starts with), and what they give is
        // never read.
        for (int group = 0; group < found; group += width)
        {
            ReadOnlySpan<int> lanes = reach.Slice(group, width);
            var a = Vector256.Create((ulong)HashStartA);
            var b = Vector256.Create((ulong)HashStartB);
            Round(ref a, ref b, Words(xsb, offsets, lanes, 0));
            Round(ref a, ref b, Words(ysb, offsets, lanes, width));
            Round(ref a, ref b, Words(zsb, offsets, lanes, width * 2));
            Round(ref a, ref b, Words(wsb, offsets, lanes, width * 3));
            Index(a, b, seed, count).CopyTo(gradientOf.Slice(group, width));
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

        // UGG override: UGG4002
        // Why: Every caller has checked the table's length, and any eight bytes make a number that can be compared with the marker.
        if (BinaryPrimitives.ReadUInt64LittleEndian(permutation) != BinaryPrimitives.ReadUInt64LittleEndian(TableMarker))
        {
            ThrowNotInitialized(nameof(permutation));
        }

        // UGG override: UGG4002
        // Why: Every caller has checked the table's length, and any eight bytes after the marker are a valid seed.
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

        // UGG override: UGG7001
        // Why: The parts are numbered from zero, so the last one is one less than their number.
        return Math.Min(unchecked((uint)double.ConvertToIntegerNative<int>(fraction * parts)), (uint)(parts - 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Round(ref uint a, ref uint b, uint word)
    {
        // One state's round, as the four of the lanes have it.
        ulong product = (ulong)(a ^ word) * HashMultiplier;
        a = b ^ (uint)(product >> 32);
        b = unchecked((uint)product);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Index(uint a, uint b, long seed, uint count)
    {
        // One state's gradient number, with the same rounds as in lanes.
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
        // Mixes one word into each of four 64-bit states by one 32 x 32 to 64 bit multiplication. A state's two halves are
        // in the low halves of the lanes of a and b; the multiplication reads nothing else, so what the high halves hold
        // does not matter.
        Vector256<ulong> product = Avx2.Multiply((a ^ word).AsUInt32(), Vector256.Create(HashMultiplier));
        a = b ^ (product >>> 32);
        b = product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Index(Vector256<ulong> a, Vector256<ulong> b, long seed, uint count)
    {
        // The gradient numbers that four states give. Two rounds before the seed: without them, two chosen seeds could show
        // the same gradients along a column.
        Round(ref a, ref b, Vector256.Create((ulong)HashBeforeSeed1));
        Round(ref a, ref b, Vector256.Create((ulong)HashBeforeSeed2));
        a ^= Vector256.Create(unchecked((ulong)seed));
        b ^= Vector256.Create(unchecked((ulong)seed) >> 32);
        Round(ref a, ref b, Vector256.Create((ulong)HashAfterSeed1));
        Round(ref a, ref b, Vector256.Create((ulong)HashAfterSeed2));
        Round(ref a, ref b, Vector256.Create((ulong)HashAfterSeed3));
        Round(ref a, ref b, Vector256.Create((ulong)HashAfterSeed4));
        Round(ref a, ref b, Vector256.Create((ulong)HashAfterSeed5));

        // The number is the top 24 bits of the mixed state scaled to the count. The count is at most 256, so the product
        // fits in 32 bits.
        return Avx2.Multiply((a ^ b).AsUInt32() >>> 8, Vector256.Create(count)) >>> 24;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HashByTwos(long seed, int xsb, int ysb, int zsb, ReadOnlySpan<sbyte> offsets, ReadOnlySpan<int> reach, int found, Span<ulong> gradientOf)
    {
        // Hash, for processors without AVX2: two states of two lanes side by side, for four points at a time. The other
        // lanes of a short last group hold an entry of the list all the same, and what they give is never read.
        uint count = (uint)Gradients3D.Length / Components3D;

        for (int group = 0; group < found; group += Vector256<ulong>.Count)
        {
            var a = Vector128.Create((ulong)HashStartA);
            var b = Vector128.Create((ulong)HashStartB);
            Vector128<ulong> c = a;
            Vector128<ulong> d = b;
            Round(ref a, ref b, Words(xsb, offsets, reach[group], reach[group + 1]));
            Round(ref c, ref d, Words(xsb, offsets, reach[group + 2], reach[group + 3]));
            Round(ref a, ref b, Words(ysb, offsets, reach[group] + (Vector256<double>.Count * 1), reach[group + 1] + (Vector256<double>.Count * 1)));
            Round(ref c, ref d, Words(ysb, offsets, reach[group + 2] + (Vector256<double>.Count * 1), reach[group + 3] + (Vector256<double>.Count * 1)));
            Round(ref a, ref b, Words(zsb, offsets, reach[group] + (Vector256<double>.Count * 2), reach[group + 1] + (Vector256<double>.Count * 2)));
            Round(ref c, ref d, Words(zsb, offsets, reach[group + 2] + (Vector256<double>.Count * 2), reach[group + 3] + (Vector256<double>.Count * 2)));
            Index(a, b, seed, count).CopyTo(gradientOf.Slice(group, Vector128<ulong>.Count));
            Index(c, d, seed, count).CopyTo(gradientOf.Slice(group + Vector128<ulong>.Count, Vector128<ulong>.Count));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HashByTwos(long seed, int xsb, int ysb, int zsb, int wsb, ReadOnlySpan<sbyte> offsets, ReadOnlySpan<int> reach, int found, Span<ulong> gradientOf)
    {
        // Hash, for processors without AVX2: two states of two lanes side by side, for four points at a time. The other
        // lanes of a short last group hold an entry of the list all the same, and what they give is never read.
        uint count = (uint)Gradients4D.Length / Components4D;

        for (int group = 0; group < found; group += Vector256<ulong>.Count)
        {
            var a = Vector128.Create((ulong)HashStartA);
            var b = Vector128.Create((ulong)HashStartB);
            Vector128<ulong> c = a;
            Vector128<ulong> d = b;
            Round(ref a, ref b, Words(xsb, offsets, reach[group], reach[group + 1]));
            Round(ref c, ref d, Words(xsb, offsets, reach[group + 2], reach[group + 3]));
            Round(ref a, ref b, Words(ysb, offsets, reach[group] + (Vector256<double>.Count * 1), reach[group + 1] + (Vector256<double>.Count * 1)));
            Round(ref c, ref d, Words(ysb, offsets, reach[group + 2] + (Vector256<double>.Count * 1), reach[group + 3] + (Vector256<double>.Count * 1)));
            Round(ref a, ref b, Words(zsb, offsets, reach[group] + (Vector256<double>.Count * 2), reach[group + 1] + (Vector256<double>.Count * 2)));
            Round(ref c, ref d, Words(zsb, offsets, reach[group + 2] + (Vector256<double>.Count * 2), reach[group + 3] + (Vector256<double>.Count * 2)));
            Round(ref a, ref b, Words(wsb, offsets, reach[group] + (Vector256<double>.Count * 3), reach[group + 1] + (Vector256<double>.Count * 3)));
            Round(ref c, ref d, Words(wsb, offsets, reach[group + 2] + (Vector256<double>.Count * 3), reach[group + 3] + (Vector256<double>.Count * 3)));
            Index(a, b, seed, count).CopyTo(gradientOf.Slice(group, Vector128<ulong>.Count));
            Index(c, d, seed, count).CopyTo(gradientOf.Slice(group + Vector128<ulong>.Count, Vector128<ulong>.Count));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Words(int cell, ReadOnlySpan<sbyte> offsets, int one, int other)
    {
        // The coordinates along one axis of the lattice points of two entries.
        return Vector128.Create(unchecked((ulong)(cell + offsets[one])), unchecked((ulong)(cell + offsets[other])));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Round(ref Vector128<ulong> a, ref Vector128<ulong> b, Vector128<ulong> word)
    {
        // The round on two states, as the four of the 256-bit lanes have it.
        Vector128<ulong> product = MultiplyLow(a ^ word, Vector128.Create((ulong)HashMultiplier));
        a = b ^ (product >>> 32);
        b = product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Index(Vector128<ulong> a, Vector128<ulong> b, long seed, uint count)
    {
        // The gradient numbers of two states, with the same rounds as in 256-bit lanes.
        Round(ref a, ref b, Vector128.Create((ulong)HashBeforeSeed1));
        Round(ref a, ref b, Vector128.Create((ulong)HashBeforeSeed2));
        a ^= Vector128.Create(unchecked((ulong)seed));
        b ^= Vector128.Create(unchecked((ulong)seed) >> 32);
        Round(ref a, ref b, Vector128.Create((ulong)HashAfterSeed1));
        Round(ref a, ref b, Vector128.Create((ulong)HashAfterSeed2));
        Round(ref a, ref b, Vector128.Create((ulong)HashAfterSeed3));
        Round(ref a, ref b, Vector128.Create((ulong)HashAfterSeed4));
        Round(ref a, ref b, Vector128.Create((ulong)HashAfterSeed5));
        return MultiplyLow(((a ^ b).AsUInt32() >>> 8).AsUInt64(), Vector128.Create((ulong)count)) >>> 24;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> MultiplyLow(Vector128<ulong> a, Vector128<ulong> b)
    {
        // The 64-bit product of the low halves of each pair of lanes. The portable vectors have only the much slower full
        // product of two 64-bit numbers.
        if (Sse2.IsSupported)
        {
            return Sse2.Multiply(a.AsUInt32(), b.AsUInt32());
        }

        if (AdvSimd.IsSupported)
        {
            return AdvSimd.MultiplyWideningLower(AdvSimd.ExtractNarrowingLower(a), AdvSimd.ExtractNarrowingLower(b));
        }

        var low = Vector128.Create(0xFFFFFFFFUL);
        return (a & low) * (b & low);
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
        // UGG override: UGG3103
        // Why: A copy that another thread changed while it was read must not be used, and an empty one only makes the cell be hashed again.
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
        // A number for a cell and a seed. Its top bits say which slot of a region the cell uses. Only speed depends on any
        // of this.
        return unchecked(
            ((uint)x * 0x9E3779B1u) + ((uint)y * 0x85EBCA77u) + ((uint)z * 0xC2B2AE3Du) + ((uint)w * 0x27D4EB2Fu) +
            (((uint)seed ^ (uint)(seed >> 32)) * 0x165667B1u));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AskedBefore(Span<uint> notes, int slot, uint mixed)
    {
        // Whether this cell was the last one asked for in its slot, noting it if not. It only decides whether the memory
        // is used for this call: the memory compares the whole key itself. A thread may overwrite another's note, or two
        // cells may give one number; that costs or saves only time.
        ref uint last = ref notes[slot];
        // UGG override: UGG3103
        // Why: A note that already names this cell needs no writing, and true is the answer this method gives for it.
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

    [InlineArray(PlacesAround3D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Numbers64
    {
        private byte first;
    }

    [InlineArray(PlacesAround4D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Numbers256
    {
        private byte first;
    }

    [InlineArray(1 << SlotBits2D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Slots2D
    {
        private Slot<Memory2D> first;
    }

    [InlineArray(1 << SlotBits3D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Slots3D
    {
        private Slot<Memory3D> first;
    }

    [InlineArray(1 << SlotBits4D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Slots4D
    {
        private Slot<Memory4D> first;
    }

    [InlineArray(1 << SlotBits2D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Notes2D
    {
        private uint first;
    }

    [InlineArray(1 << SlotBits3D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Notes3D
    {
        private uint first;
    }

    [InlineArray(1 << SlotBits4D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Notes4D
    {
        private uint first;
    }

    /// <summary>The part of the memory that the threads with one stack address use.</summary>
    /// <remarks>Its size is a whole number of cache lines.</remarks>
    [StructLayout(LayoutKind.Sequential)]
    private struct Region
    {
        public Notes2D Asked2D;
        public Notes3D Asked3D;
        public Notes4D Asked4D;
        public Slots2D Cells2D;
        public Slots3D Cells3D;
        public Slots4D Cells4D;

        /// <summary>Holds nothing: it makes the size a whole number of cache lines. MemoryTests checks that it is one.</summary>
        private Padding end;
    }

    [InlineArray(PaddingWords)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Padding
    {
        private ulong first;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe ref Region Here()
    {
        // The region of the calling thread. Every thread has its own stack, so the address of a local variable says which
        // thread this is, well enough: two threads that get one region, or a thread whose calls come from two depths
        // that are far apart, lose time and nothing else.
        byte local = 0;
        uint number = unchecked((uint)((nint)(&local) >> StackShift) * 0x9E3779B1u) >> (32 - RegionBits);

        // UGG override: UGG4002
        // Why: The memory is the library's own, and the shift leaves a number below the number of regions it holds.
        return ref ((Region*)Block.Address)[number];
    }

    /// <summary>The memory of all regions: one for the process, not on the managed heap.</summary>
    /// <remarks>
    /// It is in a type of its own, so that the noise's type has no initializer. It is taken at the first evaluation and
    /// is freed with this type.
    /// </remarks>
    private static class Block
    {
        public static readonly nint Address = Allocate();

        private static unsafe nint Allocate()
        {
            int size = sizeof(Region) * RegionCount;
            nint start = RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(Block), size + CacheLine - 1);
            nint aligned = (start + CacheLine - 1) & -CacheLine;

            // All zeros is the empty memory.
            NativeMemory.Clear((void*)aligned, (nuint)size);
            return aligned;
        }
    }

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
