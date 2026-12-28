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

    /// <summary>How far from the middle of a 2D cell, along both axes, a corner zone begins.</summary>
    private const double CornerZone2D = 0.5 - (1.0 / 64);

    /// <summary>How far from the middle of a 4D cell, along all four axes, a corner zone begins.</summary>
    private const double CornerZone4D = 0.5 - (1.0 / 64);
    private const double NORM_3D = 1.0 / 103.0;
    /// <summary>How far from the middle of a 3D cell, along all three axes, a corner zone begins.</summary>
    // UGG override: UGG7001
    // Why: The 30 regular 3D tables hold every point in reach outside 1/64 of a cell corner; points closer use the corner tables.
    private const double CornerZone3D = 0.5 - (1.0 / 64);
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
    private const int SlotBits2D = 6;

    /// <summary>The bits that number the slots of a region for 3D: 16 slots, 2 KB.</summary>
    private const int SlotBits3D = 4;

    /// <summary>The bits that number the slots of a region for 4D: 8 slots, 1 KB.</summary>
    private const int SlotBits4D = 3;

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

    /// <summary>The bits of a slot's version below its count of writes: the writing bit and the list's tag.</summary>
    private const int TagWidth = 17;

    /// <summary>The mask of those bits.</summary>
    private const long TagBits = (1L << TagWidth) - 1;

    /// <summary>The longest cache line of the processors we build for, so that a region shares no line with another.</summary>
    /// <remarks>Apple's processors have lines of 128 bytes, x86 processors of 64.</remarks>
    private const int CacheLine = 128;

    /// <summary>The lattice points around a 4D cell that the tables name, each with its byte in the memory.</summary>
    private const int PlacesAround4D = 256;

    /// <summary>The 64-bit words that fill a region up to a whole number of cache lines.</summary>
    private const int PaddingWords = 4;

    /// <summary>The blocks of four entries in each non-corner 4D list (13 or 16 entries padded to 16).</summary>
    private const int ListBlocks4D = 4;

    /// <summary>The blocks of four entries in each 4D corner list (21 entries padded to 24).</summary>
    private const int CornerBlocks4D = 6;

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
        // Both axes in one vector. The floors stay doubles: nothing on the way to the distances turns a number into an
        // index and back.
        double stretchOffset = (x + y) * STRETCH_2D;
        var point = Vector128.Create(x, y);
        Vector128<double> skewed = point + Vector128.Create(stretchOffset);
        var floors = Vector128.Floor(skewed);
        const uint BothAxes2D = (1u << Components2D) - 1u;
        if (Vector128.LessThan(Vector128.Abs(floors), Vector128.Create(IndexLimit * 0.5)).ExtractMostSignificantBits() != BothAxes2D)
        {
            CheckIndices(floors.ToScalar(), floors.GetElement(1));
        }

        Vector128<double> squish = (floors + Vector128.Shuffle(floors, Vector128.Create(1L, 0L))) * Vector128.Create(SQUISH_2D);
        Vector128<double> origin = point - (floors + squish);
        return Sum(List2D(skewed - floors), seed, CellXY2D(floors), origin);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong CellXY2D(Vector128<double> floors)
    {
        // After CheckIndices both floors are exact 32-bit integers, so truncation packs (x, y) into one 64-bit word.
        if (Sse2.IsSupported)
        {
            return Sse2.ConvertToVector128Int32WithTruncation(floors).AsUInt64().ToScalar();
        }

        // The low 32 bits of a floor plus this number are the cell's index, for the hash.
        Vector128<uint> words = (floors + Vector128.Create(IndexInLowBits)).AsUInt32();
        return words.ToScalar() | ((ulong)words.GetElement(2) << 32);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckIndices(double xfloor, double yfloor)
    {
        // The cell's indices and their sum have to be 32-bit numbers. NaN and the infinities fail the comparisons too.
        double sum = xfloor + yfloor;
        if (!(xfloor >= int.MinValue && xfloor <= int.MaxValue && yfloor >= int.MinValue && yfloor <= int.MaxValue
            && sum >= int.MinValue && sum <= int.MaxValue))
        {
            ThrowOutOfRange();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int List2D(Vector128<double> f)
    {
        // Which list of the tables names the lattice points in reach of a point this far into its cell. A point has the
        // three corners of its triangle in reach and at most one more, the corner across its nearest edge, and outside
        // the corner zones below any further point is out of reach by far more than rounding moves the distance.
        // Right beside a lattice point, rounding can put several of its six neighbours a hair inside, so lists 5 to 8
        // name all of them. For a fraction that is not finite the result still names a list, and nothing is in reach of
        // such a point.
        var half = Vector128.Create(0.5);
        uint beside = Vector128.GreaterThan(Vector128.Abs(f - half), Vector128.Create(CornerZone2D)).ExtractMostSignificantBits();
        // UGG override: UGG7001
        // Why: Both bits: the point is in a corner zone along both axes.
        if (beside == 3)
        {
            return FirstCornerList2D + (int)Vector128.GreaterThan(f, half).ExtractMostSignificantBits();
        }

        // Which edge is nearest differs from point to point, so nothing branches on it: the comparisons' bits pick the
        // list out of a table. Twice one fraction plus the other, below 1, is near an edge beside the point's corner; above
        // 2, near one across the cell; the lower of the two says which side.
        var swapped = Vector128.Shuffle(f, Vector128.Create(1L, 0L));
        Vector128<double> sums = f + f + swapped;
        uint low = Vector128.LessThan(sums, Vector128<double>.One).ExtractMostSignificantBits();
        uint high = Vector128.GreaterThan(sums, Vector128.Create(2.0)).ExtractMostSignificantBits();
        uint side = Vector128.LessThan(f, swapped).ExtractMostSignificantBits() & 1;
        int lowMask = -(int)low >> 31;
        int highMask = -(int)high >> 31;
        int step = (int)side + 1;
        return (step & lowMask) + ((step + 2) & highMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SlotIndex2D(uint x, uint y, int list, long seed)
    {
        return (int)((((x + (9u * y)) * 5u) + unchecked((uint)seed) + ((uint)list << 3)) & ((1u << SlotBits2D) - 1u));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Note2D(uint x, uint y, int list, long seed)
    {
        uint seedMix = unchecked((uint)seed) ^ unchecked((uint)(seed >> 32));
        return (x ^ ((y << 7) | (y >> 25)) ^ ((uint)list << 17) ^ seedMix) | 1u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Sum(int list, long seed, ulong cellXY, Vector128<double> origin)
    {
        // A slot holds the finished gradients of one cell's one list between two readings of its version. Checking the
        // version tag and scalar key first keeps scattered misses off the gradient loads, while hits fuse each load
        // into vcvtps2pd before the second version check.
        ref Region region = ref Here();
        uint x = unchecked((uint)cellXY);
        uint y = unchecked((uint)(cellXY >> 32));
        int number = SlotIndex2D(x, y, list, seed);
        ref Slot2D slot = ref region.Cells2D[number];
        long version = Volatile.Read(ref slot.Version);
        ulong mismatch = unchecked((ulong)((slot.Seed ^ seed) | ((version & TagBits) ^ Tag(list)))) | (slot.CellXY ^ cellXY);
        if (mismatch == default)
        {
            Vector256<double> gx = Widen(slot.GradientsX);
            Vector256<double> gy = Widen(slot.GradientsY);
            Volatile.ReadBarrier();
            if (Volatile.Read(ref slot.Version) == version)
            {
                return Add(ref ConstantsOfBlock2D(list), gx, gy, origin);
            }
        }

        return SumHashed(list, seed, cellXY, origin, number, ref region);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumHashed(int list, long seed, ulong cellXY, Vector128<double> origin, int number, ref Region region)
    {
        // Every entry of the list is hashed and added, with no branch on reach. A method of its own with no loop, so that
        // it runs the same whatever the runtime has seen it do before.
        uint x = unchecked((uint)cellXY);
        uint y = unchecked((uint)(cellXY >> 32));
        if (list >= FirstCornerList2D)
        {
            return SumCorner(list, seed, x, y, origin);
        }

        double value = InOrder(TermsHashed2D(list, seed, x, y, FirstProducts(x), origin, out Vector256<ulong> hashes));

        // A list that is asked for the second time is put into the memory. The first time only notes it: most of
        // scattered points are the only one in their cell. A thread may overwrite another's note, or two lists may give
        // one number; that costs or saves only time.
        uint noteValue = Note2D(x, y, list, seed);
        ref uint note = ref region.Asked2D[number];
        if (note == noteValue)
        {
            Keep(ref region.Cells2D[number], list, seed, cellXY, hashes);
        }
        else
        {
            note = noteValue;
        }

        return value == 0.0 ? 0.0 : value * NORM_2D;
    }

    private static double SumCorner(int list, long seed, uint x, uint y, Vector128<double> origin)
    {
        // The list of a corner zone: two blocks. Such points are rare, and their lists are not kept.
        int block = FirstCornerList2D + (2 * (list - FirstCornerList2D));
        Vector256<ulong> first = FirstProducts(x);
        double value = InOrder(TermsHashed2D(block, seed, x, y, first, origin, out _));
        Vector256<double> terms = TermsHashed2D(block + 1, seed, x, y, first, origin, out _);
        value += terms.GetElement(0);
        value += terms.GetElement(1);
        value += terms.GetElement(2);
        value += terms.GetElement(3);
        return value == 0.0 ? 0.0 : value * NORM_2D;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> TermsHashed2D(int block, long seed, uint x, uint y, Vector256<ulong> first, Vector128<double> origin, out Vector256<ulong> hashes)
    {
        // The terms of a block's four entries for both cases of every choice the hash will make, worked out while it
        // runs, and then the hash's bits pick. A gradient is (5, 2) with its components swapped or not and either sign.
        ref double constants = ref ConstantsOfBlock2D(block);
        Vector256<double> dx = Vector256.Create(origin.ToScalar()) + Vector256.LoadUnsafe(ref constants);
        Vector256<double> dy = BroadcastY2D(origin) + Vector256.LoadUnsafe(ref constants, BlockLanes);
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy);
        var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);
        attn *= attn;
        attn *= attn;
        var five = Vector256.Create(5.0);
        var two = Vector256.Create(2.0);
        Vector256<double> xLarge = five * dx;
        Vector256<double> xSmall = two * dx;
        Vector256<double> yLarge = five * dy;
        Vector256<double> ySmall = two * dy;
        Vector256<double> same = inReach & (attn * (xLarge + ySmall));
        Vector256<double> sameSwapped = inReach & (attn * (xSmall + yLarge));
        Vector256<double> opposite = inReach & (attn * (xLarge - ySmall));
        Vector256<double> oppositeSwapped = inReach & (attn * (xSmall - yLarge));

        // Lanes where the processor multiplies four at once, and four scalar states, which are faster than pairs, where not.
        hashes = Avx2.IsSupported ? Hashes2D(block, seed, y, first) : HashesEach2D(block, seed, x, y);

        // The gradient's number is the hash's top 3 bits: bit 29 swaps, bit 30 is the sign of x, bit 31 the sign of y.
        Vector256<ulong> swap = hashes << 34;
        Vector256<ulong> xSign = hashes << 33;
        Vector256<ulong> ySign = hashes << 32;
        Vector256<double> agreeing = Choose(same, sameSwapped, swap);
        Vector256<double> disagreeing = Choose(opposite, oppositeSwapped, swap);
        return Choose(agreeing, disagreeing, xSign ^ ySign) ^ SignOf(xSign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Hashes2D(int block, long seed, uint y, Vector256<ulong> first)
    {
        // The hashes of the lattice points of a block's four entries, in the low halves of the lanes. The first round
        // depends on the x coordinate alone and was done for every x offset the lists have; each entry takes its own.
        // A round's next input goes into the state half that is ready early, so that only one operation waits for the
        // product: a = (b ^ word) ^ high half of the product.
        Vector256<ulong> product = Pick(block, first);
        Vector256<ulong> yWords = Vector256.Create((ulong)y) + YOffsets(block);
        Vector256<ulong> a = Vector256.Create((ulong)HashStartB) ^ yWords ^ (product >>> 32);
        Vector256<ulong> b = product;
        Turn(ref a, ref b, Vector256.Create((ulong)HashBeforeSeed1));
        Turn(ref a, ref b, Vector256.Create((ulong)HashBeforeSeed2));

        // The seed goes in between two rounds: its low half with the next word into a, its high half into b.
        var high = Vector256.Create(unchecked((ulong)seed) >> 32);
        Turn(ref a, ref b, Vector256.Create((ulong)HashAfterSeed1 ^ unchecked((uint)seed)));
        b ^= high;
        Turn(ref a, ref b, Vector256.Create((ulong)HashAfterSeed2));
        Turn(ref a, ref b, Vector256.Create((ulong)HashAfterSeed3));
        Turn(ref a, ref b, Vector256.Create((ulong)HashAfterSeed4));
        Turn(ref a, ref b, Vector256.Create((ulong)HashAfterSeed5));

        // The last round's two halves, mixed.
        Vector256<ulong> last = Multiply(a);
        return b ^ (last >>> 32) ^ last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Turn(ref Vector256<ulong> a, ref Vector256<ulong> b, Vector256<ulong> word)
    {
        // Ends a round whose a already holds its word, and begins the next one with its word.
        Vector256<ulong> product = Multiply(a);
        a = b ^ word ^ (product >>> 32);
        b = product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Multiply(Vector256<ulong> a)
    {
        // The 64-bit product of each lane's low half and the hash's multiplier.
        return Avx2.Multiply(a.AsUInt32(), Vector256.Create(HashMultiplier));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> FirstProducts(uint x)
    {
        // The first round's product for the four x coordinates that the 2D lists use; the scalar states do their own.
        return Avx2.IsSupported
            ? Multiply((Vector256.Create((ulong)x) + XOffsets2D) ^ Vector256.Create((ulong)HashStartA))
            : default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Pick(int block, Vector256<ulong> first)
    {
        // The first round's product of each entry of a block.
        var picks = Vector128.CreateScalarUnsafe(Unsafe.Add(ref MemoryMarshal.GetReference(Picks2D), block));
        return Avx2.PermuteVar8x32(first.AsUInt32(), Avx2.ConvertToVector256Int32(picks.AsByte()).AsUInt32()).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> YOffsets(int block)
    {
        // The y offsets of a block's four entries, which follow its x offsets. A round reads the low halves only.
        ref sbyte offsets = ref Unsafe.Add(ref OffsetsOfBlock2D(block), BlockLanes);
        // UGG override: UGG4002
        // Why: The reference is into the tables' offsets, at a block's four of one axis, so the four bytes are always there.
        var four = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<int>(ref Unsafe.As<sbyte, byte>(ref offsets)));
        return Avx2.ConvertToVector256Int64(four.AsSByte()).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> HashesEach2D(int block, long seed, uint x, uint y)
    {
        // Hashes2D with four scalar states, each round for all four before the next, so that their multiplications can be
        // under way together. A round's next input goes into the half that is ready early, as there.
        ref sbyte offsets = ref OffsetsOfBlock2D(block);
        uint a0 = HashStartA ^ unchecked((uint)(x + offsets));
        uint a1 = HashStartA ^ unchecked((uint)(x + Unsafe.Add(ref offsets, 1)));
        uint a2 = HashStartA ^ unchecked((uint)(x + Unsafe.Add(ref offsets, 2)));
        uint a3 = HashStartA ^ unchecked((uint)(x + Unsafe.Add(ref offsets, 3)));
        uint b0 = HashStartB;
        uint b1 = HashStartB;
        uint b2 = HashStartB;
        uint b3 = HashStartB;
        Turn(ref a0, ref b0, unchecked((uint)(y + Unsafe.Add(ref offsets, BlockLanes))));
        Turn(ref a1, ref b1, unchecked((uint)(y + Unsafe.Add(ref offsets, BlockLanes + 1))));
        Turn(ref a2, ref b2, unchecked((uint)(y + Unsafe.Add(ref offsets, BlockLanes + 2))));
        Turn(ref a3, ref b3, unchecked((uint)(y + Unsafe.Add(ref offsets, BlockLanes + 3))));
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashBeforeSeed1);
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashBeforeSeed2);
        uint high = unchecked((uint)(seed >> 32));
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed1 ^ unchecked((uint)seed));
        b0 ^= high;
        b1 ^= high;
        b2 ^= high;
        b3 ^= high;
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed2);
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed3);
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed4);
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed5);
        return Vector256.Create((ulong)Last(a0, b0), Last(a1, b1), Last(a2, b2), Last(a3, b3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Turn(ref uint a, ref uint b, uint word)
    {
        // Turn for one state.
        ulong product = (ulong)a * HashMultiplier;
        a = b ^ word ^ (uint)(product >> 32);
        b = unchecked((uint)product);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TurnEach(ref uint a0, ref uint b0, ref uint a1, ref uint b1, ref uint a2, ref uint b2, ref uint a3, ref uint b3, uint word)
    {
        Turn(ref a0, ref b0, word);
        Turn(ref a1, ref b1, word);
        Turn(ref a2, ref b2, word);
        Turn(ref a3, ref b3, word);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Last(uint a, uint b)
    {
        // The last round's two halves, mixed.
        ulong product = (ulong)a * HashMultiplier;
        return b ^ (uint)(product >> 32) ^ unchecked((uint)product);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Choose(Vector256<double> clear, Vector256<double> set, Vector256<ulong> top)
    {
        // Lane by lane, set where the top bit is set and clear where it is not.
        return Avx.IsSupported
            ? Avx.BlendVariable(clear, set, top.AsDouble())
            : Vector256.ConditionalSelect(Vector256.LessThan(top.AsInt64(), Vector256<long>.Zero).AsDouble(), set, clear);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> SignOf(Vector256<ulong> top)
    {
        // The top bit alone, which turns a number's sign when it is exclusive-ored into it.
        return (top & Vector256.Create(0x8000000000000000UL)).AsDouble();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Keep(ref Slot2D slot, int list, long seed, ulong cellXY, Vector256<ulong> hashes)
    {
        // If another thread is writing the slot, what was found here is simply not kept.
        long version = Volatile.Read(ref slot.Version);
        if ((version & 1) == 0 && Interlocked.CompareExchange(ref slot.Version, version | 1, version) == version)
        {
            var five = Vector256.Create(5.0);
            var two = Vector256.Create(2.0);
            Vector256<ulong> swap = hashes << 34;
            Vector256<double> gx = Choose(five, two, swap) ^ SignOf(hashes << 33);
            Vector256<double> gy = Choose(two, five, swap) ^ SignOf(hashes << 32);
            slot.CellXY = cellXY;
            slot.Seed = seed;
            slot.GradientsX = Narrow(gx);
            slot.GradientsY = Narrow(gy);
            Volatile.Write(ref slot.Version, Written(version, list));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Narrow(Vector256<double> numbers)
    {
        return Avx.IsSupported
            ? Avx.ConvertToVector128Single(numbers)
            : Vector128.Narrow(numbers.GetLower(), numbers.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Widen(Vector128<float> numbers)
    {
        return Avx.IsSupported
            ? Avx.ConvertToVector256Double(numbers)
            : Vector256.Create(Vector128.WidenLower(numbers), Vector128.WidenUpper(numbers));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref double ConstantsOfBlock2D(int block)
    {
        // The tables lay a block out as four x and then four y. A list of one block has the number of its block.
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(Constants2D), block * Components2D * BlockLanes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref sbyte OffsetsOfBlock2D(int block)
    {
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(Offsets2D), block * Components2D * BlockLanes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> BroadcastY2D(Vector128<double> origin)
    {
        return Avx2.IsSupported
            ? Avx2.Permute4x64(origin.ToVector256Unsafe(), 0x55)
            : Vector256.Create(origin.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Add(ref double constants, Vector256<double> gx, Vector256<double> gy, Vector128<double> origin)
    {
        // The sum of the terms of the four entries of a block whose gradients are known, in the order of the list.
        // All non-corner 2D constants are finite and distinct, so attn^4 is finite and non-negative and at most one
        // lane can have dot == -0.0; masking dot with inReach keeps exact +0.0 on out-of-reach lanes and the sum can
        // never be -0.0.
        Vector256<double> dx = Vector256.Create(origin.ToScalar()) + Vector256.LoadUnsafe(ref constants);
        Vector256<double> dy = BroadcastY2D(origin) + Vector256.LoadUnsafe(ref constants, BlockLanes);
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy);
        Vector256<double> dot = (gx * dx) + (gy * dy);
        var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);
        attn *= attn;
        attn *= attn;
        return InOrder(attn * (inReach & dot)) * NORM_2D;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double InOrder(Vector256<double> terms)
    {
        // One after the other: the order of the sum is part of the noise.
        Vector128<double> low = terms.GetLower();
        Vector128<double> high = terms.GetUpper();
        double value = low.ToScalar() + low.GetElement(1);
        value += high.ToScalar();
        return value + high.GetElement(1);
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
        double value = Avx2.IsSupported
            ? Noise3DAvx2(seed, x, y, z)
            : Noise3DPortable(seed, x, y, z);
        return value == 0.0 ? 0.0 : value * NORM_3D;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Noise3DAvx2(long seed, double x, double y, double z)
    {
        double stretchOffset = (x + y + z) * STRETCH_3D;
        double xs = x + stretchOffset;
        double ys = y + stretchOffset;
        double zs = z + stretchOffset;
        double xfloor = Math.Floor(xs);
        double yfloor = Math.Floor(ys);
        double zfloor = Math.Floor(zs);
        if (!(Math.Abs(xfloor) + Math.Abs(yfloor) + Math.Abs(zfloor) < IndexLimit))
        {
            CheckIndices3D(xfloor, yfloor, zfloor);
        }

        double f0 = xs - xfloor;
        double f1 = ys - yfloor;
        double f2 = zs - zfloor;
        double squishOffset = (xfloor + yfloor + zfloor) * SQUISH_3D;
        double dx0 = x - (xfloor + squishOffset);
        double dy0 = y - (yfloor + squishOffset);
        double dz0 = z - (zfloor + squishOffset);
        uint cx = unchecked((uint)(long)xfloor);
        uint cy = unchecked((uint)(long)yfloor);
        uint cz = unchecked((uint)(long)zfloor);
        var half = Vector128.Create(0.5);
        var cornerZone = Vector128.Create(CornerZone3D);
        var f01 = Vector128.Create(f0, f1);
        var f2v = Vector128.Create(f2);
        Vector128<double> anyOut = Vector128.LessThanOrEqual(Vector128.Abs(f01 - half), cornerZone)
            | Vector128.LessThanOrEqual(Vector128.Abs(f2v - half), cornerZone);
        if (Avx.TestZ(anyOut, anyOut))
        {
            int corner = (int)(Vector128.GreaterThan(f01, half).ExtractMostSignificantBits()
                | ((Vector128.GreaterThan(f2v, half).ExtractMostSignificantBits() & 1) << 2));
            return SumCorner3D(FirstCornerList3D + corner, seed, cx, cy, cz, dx0, dy0, dz0);
        }

        return Sum3D(NonCornerList3D(f0, f1, f2), seed, cx, cy, cz, dx0, dy0, dz0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Noise3DPortable(long seed, double x, double y, double z)
    {
        double stretchOffset = (x + y + z) * STRETCH_3D;
        double xs = x + stretchOffset;
        double ys = y + stretchOffset;
        double zs = z + stretchOffset;
        double xfloor = Math.Floor(xs);
        double yfloor = Math.Floor(ys);
        double zfloor = Math.Floor(zs);
        if (!(Math.Abs(xfloor) + Math.Abs(yfloor) + Math.Abs(zfloor) < IndexLimit))
        {
            CheckIndices3D(xfloor, yfloor, zfloor);
        }

        int list = List3D(xs - xfloor, ys - yfloor, zs - zfloor);
        double squishOffset = (xfloor + yfloor + zfloor) * SQUISH_3D;
        double dx0 = x - (xfloor + squishOffset);
        double dy0 = y - (yfloor + squishOffset);
        double dz0 = z - (zfloor + squishOffset);
        uint cx = unchecked((uint)(long)xfloor);
        uint cy = unchecked((uint)(long)yfloor);
        uint cz = unchecked((uint)(long)zfloor);
        return list >= FirstCornerList3D
            ? SumCorner3D(list, seed, cx, cy, cz, dx0, dy0, dz0)
            : Sum3D(list, seed, cx, cy, cz, dx0, dy0, dz0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckIndices3D(double xfloor, double yfloor, double zfloor)
    {
        // The cell's indices and their sum have to be 32-bit numbers. NaN and the infinities fail the comparisons too.
        double sum = xfloor + yfloor + zfloor;
        if (!(xfloor >= int.MinValue && xfloor <= int.MaxValue
            && yfloor >= int.MinValue && yfloor <= int.MaxValue
            && zfloor >= int.MinValue && zfloor <= int.MaxValue
            && sum >= int.MinValue && sum <= int.MaxValue))
        {
            ThrowOutOfRange();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NonCornerList3D(double f0, double f1, double f2)
    {
        // Outside the corner zones, the order of the three fractions and m + 1 - q picks a list of 8 lattice points that
        // holds every point in reach by at least (1/64)^2. Beside a lattice point, rounding can bring any of its 12
        // neighbours into reach, so corner lists 30 to 37 are dispatched directly by Noise3DAvx2.
        // Because at least one fraction lies in [1/64, 63/64], q = f0 + f1 + f2 is strictly in (0, 3), so m = floor(q)
        // is 0, 1, or 2 and f3 = (m + 1) - q can be blended branchlessly without Math.Floor's 8-cycle vroundsd.
        double q = f0 + f1 + f2;
        var vq = Vector128.Create(q);
        var ge = Vector128.GreaterThanOrEqual(vq, Vector128.Create(1.0, 2.0));
        uint bits = ge.ExtractMostSignificantBits();
        uint mb = (bits + 1) >> 1;
        uint b0 = f0 > f1 ? 1u : 0u;
        uint b1 = f1 > f2 ? 1u : 0u;
        uint b4 = f0 > f2 ? 1u : 0u;
        uint pre = (mb << 6) | b0 | (b1 << 1) | (b4 << 4);
        var blended = Vector128.ConditionalSelect(
            ge,
            Vector128.Create(2.0, 3.0) - vq,
            Vector128.CreateScalarUnsafe(1.0 - q));
        double f3 = Avx.PermuteVar(blended, Sse2.UnpackHigh(ge, ge).AsInt64()).ToScalar();
        uint b2 = f2 > f3 ? 1u : 0u;
        uint b3 = f3 > f0 ? 1u : 0u;
        uint b5 = f1 > f3 ? 1u : 0u;
        uint mask = pre | (b2 << 2) | (b3 << 3) | (b5 << 5);
        return Unsafe.Add(ref MemoryMarshal.GetReference(ListOf3D), (nint)mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int List3D(double f0, double f1, double f2)
    {
        // UGG override: UGG7001
        // Why: Half of a unit cell [0, 1], the center from which corner-zone distance is measured.
        const double Half = 0.5;
        if (Math.Abs(f0 - Half) > CornerZone3D && Math.Abs(f1 - Half) > CornerZone3D && Math.Abs(f2 - Half) > CornerZone3D)
        {
            return FirstCornerList3D + ((f0 > Half ? 1 : 0) | (f1 > Half ? 2 : 0) | (f2 > Half ? 4 : 0));
        }

        double q = f0 + f1 + f2;
        double m = Math.Floor(q);
        double f3 = m + 1.0 - q;
        uint mask = (f0 > f1 ? 1u : 0u)
            | (f1 > f2 ? 2u : 0u)
            | (f2 > f3 ? 4u : 0u)
            | (f3 > f0 ? 8u : 0u)
            | (f0 > f2 ? 16u : 0u)
            | (f1 > f3 ? 32u : 0u);
        return Unsafe.Add(ref MemoryMarshal.GetReference(ListOf3D), (nint)(((int)m << 6) | (int)mask));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Sum3D(int list, long seed, uint x, uint y, uint z, double dx0, double dy0, double dz0)
    {
        // A slot holds the 8 ready gradients of one cell's one list between two readings of its version. Checking the
        // version tag and scalar key together avoids a 1/30 tag-collision mispredict on scattered misses and removes
        // a branch on hits while still avoiding cache line 1 until the full header matches.
        // Callers dispatch corner lists (30..37) directly, so list is always in 0..29 here.
        ref Region region = ref Here();
        int number = (int)(unchecked(((x + (3u * y) + (7u * z)) * 5u) + unchecked((uint)seed) + (uint)list) & ((1u << SlotBits3D) - 1u));
        ref Slot3D slot = ref region.Cells3D[number];
        long version = Volatile.Read(ref slot.Version);
        ulong cellXY = x | ((ulong)y << 32);
        ulong mismatch = unchecked((ulong)(((version & TagBits) ^ Tag(list)) | (slot.CellZ ^ z) | (slot.Seed ^ seed))) | (slot.CellXY ^ cellXY);
        if (mismatch == default)
        {
            Vector128<float> gx0 = slot.GradientsX0;
            Vector128<float> gy0 = slot.GradientsY0;
            Vector128<float> gz0 = slot.GradientsZ0;
            Vector128<float> gx1 = slot.GradientsX1;
            Vector128<float> gy1 = slot.GradientsY1;
            Vector128<float> gz1 = slot.GradientsZ1;
            Volatile.ReadBarrier();
            if (Volatile.Read(ref slot.Version) == version)
            {
                return AddCached3D(list, gx0, gy0, gz0, gx1, gy1, gz1, dx0, dy0, dz0);
            }
        }

        // A list asked for a second time is stored in the slot; the first visit only notes it.
        ulong mixed = cellXY ^ unchecked((ulong)seed);
        uint hi = unchecked((uint)(mixed >> 32));
        uint note = unchecked(((uint)mixed ^ ((hi << 7) | (hi >> 25)) ^ ((z << 13) | (z >> 19)) ^ ((uint)list << 17)) | 1u);
        ref uint asked = ref region.Asked3D[number];
        if (asked == note)
        {
            return SumHashedAndKeep3D(ref slot, list, seed, x, y, z, dx0, dy0, dz0);
        }

        asked = note;
        return SumHashedOnly3D(list, seed, x, y, z, dx0, dy0, dz0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double AddCached3D(
        int list,
        Vector128<float> gx0,
        Vector128<float> gy0,
        Vector128<float> gz0,
        Vector128<float> gx1,
        Vector128<float> gy1,
        Vector128<float> gz1,
        double dx0,
        double dy0,
        double dz0)
    {
        ref double constants = ref ConstantsOfList3D(list);
        var vx = Vector256.Create(dx0);
        var vy = Vector256.Create(dy0);
        var vz = Vector256.Create(dz0);
        var two = Vector256.Create(SupportRadiusSquared);
        Vector256<double> t0 = CachedBlockTerms3D(ref constants, 0, gx0, gy0, gz0, vx, vy, vz, two);
        Vector256<double> t1 = CachedBlockTerms3D(ref constants, Components3D * BlockLanes, gx1, gy1, gz1, vx, vy, vz, two);
        return AddInOrder(InOrder(t0), t1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> CachedBlockTerms3D(
        ref double constants,
        int start,
        Vector128<float> gx,
        Vector128<float> gy,
        Vector128<float> gz,
        Vector256<double> vx,
        Vector256<double> vy,
        Vector256<double> vz,
        Vector256<double> two)
    {
        // Widen float gradients via vcvtps2pd alongside dx/dy/dz/attn^4 and mask with inReach in parallel with squaring
        // instead of serializing vmaxpd ahead of attn^4; bitwise AND also guarantees exact +0.0 on out-of-reach lanes.
        Vector256<double> dx = vx + Vector256.LoadUnsafe(ref constants, (nuint)start);
        Vector256<double> dy = vy + Vector256.LoadUnsafe(ref constants, (nuint)(start + BlockLanes));
        Vector256<double> dz = vz + Vector256.LoadUnsafe(ref constants, (nuint)(start + (BlockLanes * 2)));
        Vector256<double> attn = two - (dx * dx) - (dy * dy) - (dz * dz);
        var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);
        attn *= attn;
        attn *= attn;
        Vector256<double> dot = (Widen3D(gx) * dx) + (Widen3D(gy) * dy) + (Widen3D(gz) * dz);
        return inReach & (attn * dot);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumHashedOnly3D(int list, long seed, uint x, uint y, uint z, double dx0, double dy0, double dz0)
    {
        if (!Avx2.IsSupported)
        {
            return SumListPortable3D(seed, list, dx0, dy0, dz0, x, y, z, out _, out _);
        }

        // Launch round 1 directly from pre-widened x offsets so both blocks start multiplying immediately without
        // FirstProducts/Pick3D permute latency on the scattered miss path.
        ref ulong xOffsets = ref XOffsetsOfList3D(list);
        var startA = Vector256.Create((ulong)HashStartA);
        var wx = Vector256.Create((ulong)x);
        Vector256<ulong> p0 = Multiply((wx + Vector256.LoadUnsafe(ref xOffsets)) ^ startA);
        Vector256<ulong> p1 = Multiply((wx + Vector256.LoadUnsafe(ref xOffsets, BlockLanes)) ^ startA);
        return TermsPairYZ3D(
            ref ConstantsOfList3D(list),
            ref YZOffsetsOfList3D(list),
            p0,
            p1,
            seed,
            dx0,
            dy0,
            dz0,
            y,
            z,
            out _,
            out _);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumHashedAndKeep3D(
        ref Slot3D slot,
        int list,
        long seed,
        uint x,
        uint y,
        uint z,
        double dx0,
        double dy0,
        double dz0)
    {
        double value;
        Vector256<ulong> h0;
        Vector256<ulong> h1;
        if (Avx2.IsSupported)
        {
            Vector256<ulong> first = FirstProducts(x);
            ref ulong listPicks = ref MemoryMarshal.GetReference(ListPicks3D);
            Vector256<ulong> p0 = Pick3D(ref listPicks, list * 2, first);
            Vector256<ulong> p1 = Pick3D(ref listPicks, (list * 2) + 1, first);
            value = TermsPairYZ3D(
                ref ConstantsOfList3D(list),
                ref YZOffsetsOfList3D(list),
                p0,
                p1,
                seed,
                dx0,
                dy0,
                dz0,
                y,
                z,
                out h0,
                out h1);
        }
        else
        {
            value = SumListPortable3D(seed, list, dx0, dy0, dz0, x, y, z, out h0, out h1);
        }

        Keep3D(ref slot, list, seed, x | ((ulong)y << 32), z, h0, h1);
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Keep3D(ref Slot3D slot, int list, long seed, ulong cellXY, long cellZ, Vector256<ulong> h0, Vector256<ulong> h1)
    {
        // If another thread is writing the slot, what was found here is simply not kept.
        long version = Volatile.Read(ref slot.Version);
        if ((version & 1) == 0 && Interlocked.CompareExchange(ref slot.Version, version | 1, version) == version)
        {
            Vector256<double> gx0;
            Vector256<double> gy0;
            Vector256<double> gz0;
            Vector256<double> gx1;
            Vector256<double> gy1;
            Vector256<double> gz1;
            if (Avx2.IsSupported)
            {
                Gradient3DFromHash(h0, out gx0, out gy0, out gz0);
                Gradient3DFromHash(h1, out gx1, out gy1, out gz1);
            }
            else
            {
                Gradient3D(h0, out gx0, out gy0, out gz0);
                Gradient3D(h1, out gx1, out gy1, out gz1);
            }

            slot.CellXY = cellXY;
            slot.CellZ = cellZ;
            slot.Seed = seed;
            slot.GradientsX0 = Narrow3D(gx0);
            slot.GradientsY0 = Narrow3D(gy0);
            slot.GradientsZ0 = Narrow3D(gz0);
            slot.GradientsX1 = Narrow3D(gx1);
            slot.GradientsY1 = Narrow3D(gy1);
            slot.GradientsZ1 = Narrow3D(gz1);
            Volatile.Write(ref slot.Version, Written(version, list));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Narrow3D(Vector256<double> numbers)
    {
        return Avx.IsSupported
            ? Avx.ConvertToVector128Single(numbers)
            : Vector128.Narrow(numbers.GetLower(), numbers.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Widen3D(Vector128<float> numbers)
    {
        return Avx.IsSupported
            ? Avx.ConvertToVector256Double(numbers)
            : Vector256.Create(Vector128.WidenLower(numbers), Vector128.WidenUpper(numbers));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumCorner3D(int list, long seed, uint x, uint y, uint z, double dx0, double dy0, double dz0)
    {
        // A corner zone has 13 lattice points padded to 4 blocks of 4 entries.
        int corner = list - FirstCornerList3D;
        ref double constants = ref ConstantsOfCorner3D(corner);
        ref sbyte offsets = ref OffsetsOfCorner3D(corner);
        if (!Avx2.IsSupported)
        {
            double sum = AddBlockPortable3D(0.0, ref constants, ref offsets, 0, seed, x, y, z, dx0, dy0, dz0, out _);
            sum = AddBlockPortable3D(sum, ref constants, ref offsets, Components3D * BlockLanes, seed, x, y, z, dx0, dy0, dz0, out _);
            sum = AddBlockPortable3D(sum, ref constants, ref offsets, 2 * Components3D * BlockLanes, seed, x, y, z, dx0, dy0, dz0, out _);
            return AddBlockPortable3D(sum, ref constants, ref offsets, 3 * Components3D * BlockLanes, seed, x, y, z, dx0, dy0, dz0, out _);
        }

        Vector256<ulong> first = FirstProducts(x);
        ref ulong cornerPicks = ref MemoryMarshal.GetReference(CornerPicks3D);
        double value = TermsPairHashed3D(0.0, ref constants, 0, ref offsets, ref cornerPicks, corner * 4, first, seed, y, z, dx0, dy0, dz0, out _, out _);
        return TermsPairHashed3D(value, ref constants, 2 * Components3D * BlockLanes, ref offsets, ref cornerPicks, (corner * 4) + 2, first, seed, y, z, dx0, dy0, dz0, out _, out _);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumListPortable3D(
        long seed,
        int list,
        double dx0,
        double dy0,
        double dz0,
        uint x,
        uint y,
        uint z,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1)
    {
        ref double constants = ref ConstantsOfList3D(list);
        if (Vector128.IsHardwareAccelerated)
        {
            return SumList1283D(seed, list, ref constants, dx0, dy0, dz0, x, y, z, out h0, out h1);
        }

        ref sbyte offsets = ref OffsetsOfList3D(list);
        double value = AddBlockPortable3D(0.0, ref constants, ref offsets, 0, seed, x, y, z, dx0, dy0, dz0, out h0);
        return AddBlockPortable3D(value, ref constants, ref offsets, Components3D * BlockLanes, seed, x, y, z, dx0, dy0, dz0, out h1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumList1283D(
        long seed,
        int list,
        ref double constants,
        double dx0,
        double dy0,
        double dz0,
        uint x,
        uint y,
        uint z,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1)
    {
        const int HalfBlock = BlockLanes / 2;
        const int SecondBlock = Components3D * BlockLanes;
        HashList3D128(list, seed, x, y, z, out Vector128<ulong> a0, out Vector128<ulong> a1, out Vector128<ulong> a2, out Vector128<ulong> a3);
        h0 = Vector256.Create(a0, a1);
        h1 = Vector256.Create(a2, a3);
        var vx = Vector128.Create(dx0);
        var vy = Vector128.Create(dy0);
        var vz = Vector128.Create(dz0);
        Vector128<double> t0 = PairTerms3D128(ref constants, 0, vx, vy, vz, a0);
        double value = t0.ToScalar() + t0.GetElement(1);
        value = AddPair3D128(value, PairTerms3D128(ref constants, HalfBlock, vx, vy, vz, a1));
        value = AddPair3D128(value, PairTerms3D128(ref constants, SecondBlock, vx, vy, vz, a2));
        return AddPair3D128(value, PairTerms3D128(ref constants, SecondBlock + HalfBlock, vx, vy, vz, a3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HashList3D128(
        int list,
        long seed,
        uint x,
        uint y,
        uint z,
        out Vector128<ulong> h0,
        out Vector128<ulong> h1,
        out Vector128<ulong> h2,
        out Vector128<ulong> h3)
    {
        // Four Vector128<ulong> pairs hash both 4-entry blocks in parallel, filling the multiplier pipeline without AVX2.
        const int HalfBlock = BlockLanes / 2;
        ref ulong xOffsets = ref XOffsetsOfList3D(list);
        ref ulong yzOffsets = ref YZOffsetsOfList3D(list);
        var startA = Vector128.Create((ulong)HashStartA);
        var wx = Vector128.Create((ulong)x);
        var b0 = Vector128.Create((ulong)HashStartB);
        Vector128<ulong> b1 = b0;
        Vector128<ulong> b2 = b0;
        Vector128<ulong> b3 = b0;
        h0 = (wx + Vector128.LoadUnsafe(ref xOffsets)) ^ startA;
        h1 = (wx + Vector128.LoadUnsafe(ref xOffsets, HalfBlock)) ^ startA;
        h2 = (wx + Vector128.LoadUnsafe(ref xOffsets, BlockLanes)) ^ startA;
        h3 = (wx + Vector128.LoadUnsafe(ref xOffsets, BlockLanes + HalfBlock)) ^ startA;
        var wy = Vector128.Create((ulong)y);
        StepPreXor128(ref h0, ref b0, wy + Vector128.LoadUnsafe(ref yzOffsets));
        StepPreXor128(ref h1, ref b1, wy + Vector128.LoadUnsafe(ref yzOffsets, HalfBlock));
        StepPreXor128(ref h2, ref b2, wy + Vector128.LoadUnsafe(ref yzOffsets, BlockLanes * 2));
        StepPreXor128(ref h3, ref b3, wy + Vector128.LoadUnsafe(ref yzOffsets, (BlockLanes * 2) + HalfBlock));
        var wz = Vector128.Create((ulong)z);
        StepPreXor128(ref h0, ref b0, wz + Vector128.LoadUnsafe(ref yzOffsets, BlockLanes));
        StepPreXor128(ref h1, ref b1, wz + Vector128.LoadUnsafe(ref yzOffsets, BlockLanes + HalfBlock));
        StepPreXor128(ref h2, ref b2, wz + Vector128.LoadUnsafe(ref yzOffsets, BlockLanes * 3));
        StepPreXor128(ref h3, ref b3, wz + Vector128.LoadUnsafe(ref yzOffsets, (BlockLanes * 3) + HalfBlock));
        Finish4PreXor128(seed, ref h0, ref h1, ref h2, ref h3, b0, b1, b2, b3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> PairTerms3D128(
        ref double constants,
        int start,
        Vector128<double> vx,
        Vector128<double> vy,
        Vector128<double> vz,
        Vector128<ulong> hashes)
    {
        return Term3DHash128(
            vx + Vector128.LoadUnsafe(ref constants, (nuint)start),
            vy + Vector128.LoadUnsafe(ref constants, (nuint)(start + BlockLanes)),
            vz + Vector128.LoadUnsafe(ref constants, (nuint)(start + (BlockLanes * 2))),
            hashes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double AddPair3D128(double value, Vector128<double> terms)
    {
        value += terms.ToScalar();
        return value + terms.GetElement(1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double AddBlockPortable3D(
        double value,
        ref double constants,
        ref sbyte offsets,
        int start,
        long seed,
        uint x,
        uint y,
        uint z,
        double dx0,
        double dy0,
        double dz0,
        out Vector256<ulong> hashes)
    {
        HashesEach3D(ref offsets, start, seed, x, y, z, out uint h0, out uint h1, out uint h2, out uint h3);
        hashes = Vector256.Create((ulong)h0, h1, h2, h3);
        value += TermPortable3D(dx0 + Unsafe.Add(ref constants, start), dy0 + Unsafe.Add(ref constants, start + BlockLanes), dz0 + Unsafe.Add(ref constants, start + (BlockLanes * 2)), h0);
        value += TermPortable3D(dx0 + Unsafe.Add(ref constants, start + 1), dy0 + Unsafe.Add(ref constants, start + BlockLanes + 1), dz0 + Unsafe.Add(ref constants, start + (BlockLanes * 2) + 1), h1);
        value += TermPortable3D(dx0 + Unsafe.Add(ref constants, start + 2), dy0 + Unsafe.Add(ref constants, start + BlockLanes + 2), dz0 + Unsafe.Add(ref constants, start + (BlockLanes * 2) + 2), h2);
        return value + TermPortable3D(dx0 + Unsafe.Add(ref constants, start + 3), dy0 + Unsafe.Add(ref constants, start + BlockLanes + 3), dz0 + Unsafe.Add(ref constants, start + (BlockLanes * 2) + 3), h3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double TermPortable3D(double dx, double dy, double dz, uint hash)
    {
        double attn = SupportRadiusSquared - (dx * dx) - (dy * dy) - (dz * dz);
        // UGG override: UGG3103
        // Why: A lattice point outside the noise's support radius contributes exactly 0.0, which is TermPortable3D's own answer.
        if (!(attn > 0.0))
        {
            return 0.0;
        }

        uint index = ((hash >> 8) * ((uint)Gradients3D.Length / Components3D)) >> 24;
        ref double gradient = ref Unsafe.Add(ref MemoryMarshal.GetReference(Gradients3D), (nint)(index * Components3D));
        double dot = (gradient * dx) + (Unsafe.Add(ref gradient, 1) * dy) + (Unsafe.Add(ref gradient, 2) * dz);
        double squared = attn * attn;
        return squared * squared * dot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> HashesPair3D(
        ref sbyte offsets,
        int start,
        ref ulong picks,
        int pickBlock,
        Vector256<ulong> first,
        long seed,
        uint y,
        uint z,
        out Vector256<ulong> second)
    {
        // Two blocks of four entries hashed side by side so independent multiplications overlap in the pipeline.
        // The first round depends only on x and was computed once for offsets (-1, 0, 1, 2).
        int next = start + (Components3D * BlockLanes);
        Vector256<ulong> product0 = Pick3D(ref picks, pickBlock, first);
        Vector256<ulong> product1 = Pick3D(ref picks, pickBlock + 1, first);
        var startB = Vector256.Create((ulong)HashStartB);
        var yWord = Vector256.Create((ulong)y);
        Vector256<ulong> a = startB ^ (yWord + OffsetsLane3D(ref offsets, start + BlockLanes)) ^ (product0 >>> 32);
        Vector256<ulong> a2 = startB ^ (yWord + OffsetsLane3D(ref offsets, next + BlockLanes)) ^ (product1 >>> 32);
        Vector256<ulong> b = product0;
        Vector256<ulong> b2 = product1;
        var zWord = Vector256.Create((ulong)z);
        Turn(ref a, ref b, zWord + OffsetsLane3D(ref offsets, start + (BlockLanes * 2)));
        Turn(ref a2, ref b2, zWord + OffsetsLane3D(ref offsets, next + (BlockLanes * 2)));
        FinishPair3D(ref a, ref b, ref a2, ref b2, seed);
        second = a2;
        return a;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Pick3D(ref ulong picks, int block, Vector256<ulong> first)
    {
        var indices = Vector128.CreateScalarUnsafe(Unsafe.Add(ref picks, block));
        return Avx2.PermuteVar8x32(first.AsUInt32(), Avx2.ConvertToVector256Int32(indices.AsByte()).AsUInt32()).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinishPair3D(ref Vector256<ulong> a, ref Vector256<ulong> b, ref Vector256<ulong> a2, ref Vector256<ulong> b2, long seed)
    {
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashBeforeSeed1));
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashBeforeSeed2));
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashAfterSeed1 ^ unchecked((uint)seed)));
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create(HashAfterSeed2 ^ (unchecked((ulong)seed) >> 32)));
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashAfterSeed3));
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashAfterSeed4));
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashAfterSeed5));
        Vector256<ulong> last = Multiply(a);
        Vector256<ulong> last2 = Multiply(a2);
        a = b ^ (last >>> 32) ^ last;
        a2 = b2 ^ (last2 >>> 32) ^ last2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TurnPair(ref Vector256<ulong> a, ref Vector256<ulong> b, ref Vector256<ulong> a2, ref Vector256<ulong> b2, Vector256<ulong> word)
    {
        Turn(ref a, ref b, word);
        Turn(ref a2, ref b2, word);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HashesEach3D(ref sbyte offsets, int start, long seed, uint x, uint y, uint z, out uint h0, out uint h1, out uint h2, out uint h3)
    {
        uint a0 = HashStartA ^ unchecked((uint)(x + Unsafe.Add(ref offsets, start)));
        uint a1 = HashStartA ^ unchecked((uint)(x + Unsafe.Add(ref offsets, start + 1)));
        uint a2 = HashStartA ^ unchecked((uint)(x + Unsafe.Add(ref offsets, start + 2)));
        uint a3 = HashStartA ^ unchecked((uint)(x + Unsafe.Add(ref offsets, start + 3)));
        uint b0 = HashStartB;
        uint b1 = HashStartB;
        uint b2 = HashStartB;
        uint b3 = HashStartB;
        Turn(ref a0, ref b0, unchecked((uint)(y + Unsafe.Add(ref offsets, start + BlockLanes))));
        Turn(ref a1, ref b1, unchecked((uint)(y + Unsafe.Add(ref offsets, start + BlockLanes + 1))));
        Turn(ref a2, ref b2, unchecked((uint)(y + Unsafe.Add(ref offsets, start + BlockLanes + 2))));
        Turn(ref a3, ref b3, unchecked((uint)(y + Unsafe.Add(ref offsets, start + BlockLanes + 3))));
        Turn(ref a0, ref b0, unchecked((uint)(z + Unsafe.Add(ref offsets, start + (BlockLanes * 2)))));
        Turn(ref a1, ref b1, unchecked((uint)(z + Unsafe.Add(ref offsets, start + (BlockLanes * 2) + 1))));
        Turn(ref a2, ref b2, unchecked((uint)(z + Unsafe.Add(ref offsets, start + (BlockLanes * 2) + 2))));
        Turn(ref a3, ref b3, unchecked((uint)(z + Unsafe.Add(ref offsets, start + (BlockLanes * 2) + 3))));
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashBeforeSeed1);
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashBeforeSeed2);
        uint high = unchecked((uint)(seed >> 32));
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed1 ^ unchecked((uint)seed));
        b0 ^= high;
        b1 ^= high;
        b2 ^= high;
        b3 ^= high;
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed2);
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed3);
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed4);
        TurnEach(ref a0, ref b0, ref a1, ref b1, ref a2, ref b2, ref a3, ref b3, HashAfterSeed5);
        h0 = Last(a0, b0);
        h1 = Last(a1, b1);
        h2 = Last(a2, b2);
        h3 = Last(a3, b3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> OffsetsLane3D(ref sbyte offsets, int index)
    {
        // UGG override: UGG4002
        // Why: The reference is into the tables' offsets at a block's four values of one axis, so four bytes are always present.
        var four = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<int>(ref Unsafe.As<sbyte, byte>(ref Unsafe.Add(ref offsets, index))));
        return Avx2.ConvertToVector256Int64(four.AsSByte()).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double TermsPairHashed3D(
        double value,
        ref double constants,
        int start,
        ref sbyte offsets,
        ref ulong picks,
        int pickBlock,
        Vector256<ulong> first,
        long seed,
        uint y,
        uint z,
        double dx0,
        double dy0,
        double dz0,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1)
    {
        // Compute block 0's distances, reach mask and attn^4 ahead of hashing so FP work overlaps the integer hash chain
        // while keeping live YMM values below 16 registers to avoid spills.
        PrepareBlock3D(ref constants, start, dx0, dy0, dz0, out Vector256<double> bx, out Vector256<double> by, out Vector256<double> bz, out Vector256<double> attn, out Vector256<double> inReach);
        h0 = HashesPair3D(ref offsets, start, ref picks, pickBlock, first, seed, y, z, out h1);
        value = AddInOrder(value, TermsWithPrepared3D(bx, by, bz, attn, inReach, h0));
        return AddInOrder(value, Terms3D(ref constants, start + (Components3D * BlockLanes), dx0, dy0, dz0, h1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PrepareBlock3D(
        ref double constants,
        int start,
        double dx0,
        double dy0,
        double dz0,
        out Vector256<double> dx,
        out Vector256<double> dy,
        out Vector256<double> dz,
        out Vector256<double> attn4,
        out Vector256<double> inReach)
    {
        dx = Vector256.Create(dx0) + Vector256.LoadUnsafe(ref constants, (nuint)start);
        dy = Vector256.Create(dy0) + Vector256.LoadUnsafe(ref constants, (nuint)(start + BlockLanes));
        dz = Vector256.Create(dz0) + Vector256.LoadUnsafe(ref constants, (nuint)(start + (BlockLanes * 2)));
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz);
        inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);
        attn *= attn;
        attn4 = attn * attn;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> TermsWithPrepared3D(
        Vector256<double> dx,
        Vector256<double> dy,
        Vector256<double> dz,
        Vector256<double> attn4,
        Vector256<double> inReach,
        Vector256<ulong> hashes)
    {
        Gradient3DFromHash(hashes, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz);
        return inReach & (attn4 * ((gx * dx) + (gy * dy) + (gz * dz)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Terms3D(ref double constants, int start, double dx0, double dy0, double dz0, Vector256<ulong> hashes)
    {
        PrepareBlock3D(ref constants, start, dx0, dy0, dz0, out Vector256<double> dx, out Vector256<double> dy, out Vector256<double> dz, out Vector256<double> attn4, out Vector256<double> inReach);
        return TermsWithPrepared3D(dx, dy, dz, attn4, inReach, hashes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Gradient3DFromHash(Vector256<ulong> hashes, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz)
    {
        // Top 3 bits give the signs; the 21 bits below them are shifted into the high 32-bit halves so 32-bit signed
        // comparisons against SecondAxis and ThirdAxis select which component has magnitude 11. Because other has zero
        // low 32-bit halves, the comparison masks need no vpshufd replication into the low halves.
        var sign = Vector256.Create(1UL << 63);
        Vector256<ulong> four = Vector256.Create(4.0).AsUInt64();
        Vector256<ulong> other = four ^ Vector256.Create(11.0).AsUInt64();
        Vector256<int> shifted = ((hashes << 35) ^ sign).AsInt32();
        Vector256<ulong> isX = Vector256.GreaterThan(Vector256.Create(unchecked((int)(SecondAxis << 3) ^ int.MinValue)), shifted).AsUInt64();
        Vector256<ulong> belowZ = Vector256.GreaterThan(Vector256.Create(unchecked((int)(ThirdAxis << 3) ^ int.MinValue)), shifted).AsUInt64();
        Vector256<ulong> s32 = hashes << 32;
        gx = (four ^ Vector256.AndNot(sign, hashes << 34) ^ (other & isX)).AsDouble();
        gy = (four ^ ((s32 + s32) & sign) ^ Vector256.AndNot(other & belowZ, isX)).AsDouble();
        gz = (four ^ (s32 & sign) ^ Vector256.AndNot(other, belowZ)).AsDouble();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double AddInOrder(double value, Vector256<double> terms)
    {
        Vector128<double> low = terms.GetLower();
        Vector128<double> high = terms.GetUpper();
        value += low.ToScalar();
        value += low.GetElement(1);
        value += high.ToScalar();
        return value + high.GetElement(1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double TermsPairYZ3D(
        ref double constants,
        ref ulong yzOffsets,
        Vector256<ulong> p0,
        Vector256<ulong> p1,
        long seed,
        double dx0,
        double dy0,
        double dz0,
        uint y,
        uint z,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1)
    {
        // Interleave both blocks' attenuation math with the integer hash chain using pre-widened ulong y/z offsets
        // (no vpmovsxbq) and Avx.Max(attn, 0) (safe on finite non-corner lists; corner lists use TermsPairHashed3D)
        // while retiring vx/vy/vz/two immediately so live YMMs stay <= 15 across all hash rounds with zero spills.
        InitPairYZStates3D(ref yzOffsets, p0, p1, y, out Vector256<ulong> a, out Vector256<ulong> b, out Vector256<ulong> a2, out Vector256<ulong> b2);
        var wz = Vector256.Create((ulong)z);
        Turn(ref a, ref b, wz + Vector256.LoadUnsafe(ref yzOffsets, BlockLanes));
        Turn(ref a2, ref b2, wz + Vector256.LoadUnsafe(ref yzOffsets, BlockLanes * 3));
        LoadDistancesPair3D(
            ref constants,
            dx0,
            dy0,
            dz0,
            out Vector256<double> bx0,
            out Vector256<double> by0,
            out Vector256<double> bz0,
            out Vector256<double> bx1,
            out Vector256<double> by1,
            out Vector256<double> bz1);
        var two = Vector256.Create(SupportRadiusSquared);
        Vector256<double> at0 = two - (bx0 * bx0);
        Vector256<double> at1 = two - (bx1 * bx1);
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashBeforeSeed1));
        at0 -= by0 * by0;
        at1 -= by1 * by1;
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashBeforeSeed2));
        at0 -= bz0 * bz0;
        at1 -= bz1 * bz1;
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashAfterSeed1 ^ unchecked((uint)seed)));
        at0 = Avx.Max(at0, Vector256<double>.Zero);
        at1 = Avx.Max(at1, Vector256<double>.Zero);
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create(HashAfterSeed2 ^ (unchecked((ulong)seed) >> 32)));
        at0 *= at0;
        at1 *= at1;
        FinishPairWithAt3D(ref a, ref b, ref a2, ref b2, ref at0, ref at1, out h0, out h1);
        double sum0 = InOrder(at0 * DotFromHash3D(h0, bx0, by0, bz0));
        return AddInOrder(sum0, at1 * DotFromHash3D(h1, bx1, by1, bz1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadDistancesPair3D(
        ref double constants,
        double dx0,
        double dy0,
        double dz0,
        out Vector256<double> bx0,
        out Vector256<double> by0,
        out Vector256<double> bz0,
        out Vector256<double> bx1,
        out Vector256<double> by1,
        out Vector256<double> bz1)
    {
        const nuint BlockStride = Components3D * BlockLanes;
        var vx = Vector256.Create(dx0);
        bx0 = vx + Vector256.LoadUnsafe(ref constants);
        bx1 = vx + Vector256.LoadUnsafe(ref constants, BlockStride);
        var vy = Vector256.Create(dy0);
        by0 = vy + Vector256.LoadUnsafe(ref constants, BlockLanes);
        by1 = vy + Vector256.LoadUnsafe(ref constants, BlockStride + BlockLanes);
        var vz = Vector256.Create(dz0);
        bz0 = vz + Vector256.LoadUnsafe(ref constants, BlockLanes * 2);
        bz1 = vz + Vector256.LoadUnsafe(ref constants, BlockStride + (BlockLanes * 2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InitPairYZStates3D(
        ref ulong yzOffsets,
        Vector256<ulong> p0,
        Vector256<ulong> p1,
        uint y,
        out Vector256<ulong> a,
        out Vector256<ulong> b,
        out Vector256<ulong> a2,
        out Vector256<ulong> b2)
    {
        var startB = Vector256.Create((ulong)HashStartB);
        var wy = Vector256.Create((ulong)y);
        a = startB ^ (wy + Vector256.LoadUnsafe(ref yzOffsets)) ^ (p0 >>> 32);
        a2 = startB ^ (wy + Vector256.LoadUnsafe(ref yzOffsets, BlockLanes * 2)) ^ (p1 >>> 32);
        b = p0;
        b2 = p1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinishPairWithAt3D(
        ref Vector256<ulong> a,
        ref Vector256<ulong> b,
        ref Vector256<ulong> a2,
        ref Vector256<ulong> b2,
        ref Vector256<double> at0,
        ref Vector256<double> at1,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1)
    {
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashAfterSeed3));
        at0 *= at0;
        at1 *= at1;
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashAfterSeed4));
        TurnPair(ref a, ref b, ref a2, ref b2, Vector256.Create((ulong)HashAfterSeed5));
        Vector256<ulong> last = Multiply(a);
        Vector256<ulong> last2 = Multiply(a2);
        h0 = b ^ last ^ (last >>> 32);
        h1 = b2 ^ last2 ^ (last2 >>> 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> DotFromHash3D(
        Vector256<ulong> hashes,
        Vector256<double> dx,
        Vector256<double> dy,
        Vector256<double> dz)
    {
        // Pre-multiply dx/dy/dz by 4 and 11 (independent of hashes, so the OOO core runs them during the hash chain),
        // then blend by axis mask and flip sign bits so the critical path after h0 finishes avoids 3 FP multiplies.
        var sign = Vector256.Create(1UL << 63);
        var four = Vector256.Create(4.0);
        var eleven = Vector256.Create(11.0);
        Vector256<int> shifted = ((hashes << 35) ^ sign).AsInt32();
        Vector256<ulong> isX = Vector256.GreaterThan(Vector256.Create(unchecked((int)(SecondAxis << 3) ^ int.MinValue)), shifted).AsUInt64();
        Vector256<ulong> belowZ = Vector256.GreaterThan(Vector256.Create(unchecked((int)(ThirdAxis << 3) ^ int.MinValue)), shifted).AsUInt64();
        Vector256<double> tx = (Avx.BlendVariable(dx * four, dx * eleven, isX.AsDouble()).AsUInt64() ^ Vector256.AndNot(sign, hashes << 34)).AsDouble();
        Vector256<ulong> s32 = hashes << 32;
        Vector256<double> ty = (Avx.BlendVariable(dy * four, dy * eleven, Vector256.AndNot(belowZ, isX).AsDouble()).AsUInt64() ^ ((s32 + s32) & sign)).AsDouble();
        Vector256<double> dot = tx + ty;
        Vector256<double> tz = (Avx.BlendVariable(dz * eleven, dz * four, belowZ.AsDouble()).AsUInt64() ^ (s32 & sign)).AsDouble();
        return dot + tz;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref ulong XOffsetsOfList3D(int list)
    {
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(ListXOffsets3D), list * 2 * BlockLanes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref ulong YZOffsetsOfList3D(int list)
    {
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(ListYZOffsets3D), list * 2 * 2 * BlockLanes);
    }

    /// <summary>Pre-widened x offsets of the 30 non-corner 3D lists (two blocks of 4 lanes per list).</summary>
    private static ReadOnlySpan<ulong> ListXOffsets3D =>
    [
        ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, 0, 0, 0, 0, 1,
        ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, 0, 0, 0, 0, 1,
        ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, 0, 0, 0, 0, 1,
        ulong.MaxValue, 0, 0, 0, 0, 1, 1, 1,
        ulong.MaxValue, 0, 0, 0, 0, 1, 1, 1,
        ulong.MaxValue, 0, 0, 0, 0, 1, 1, 1,
        ulong.MaxValue, 0, 0, 0, 0, 1, 1, 1,
        ulong.MaxValue, 0, 0, 0, 0, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 1, 1, 1, 1, 2,
        0, 0, 0, 1, 1, 1, 1, 2,
        0, 0, 0, 1, 1, 1, 1, 2,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 1, 1, 1, 1, 2,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 0, 1, 1, 1, 1,
        0, 0, 0, 1, 1, 1, 1, 2,
        0, 1, 1, 1, 1, 2, 2, 2,
        0, 1, 1, 1, 1, 2, 2, 2,
        0, 1, 1, 1, 1, 2, 2, 2,
    ];

    /// <summary>Pre-widened y and z offsets of the 30 non-corner 3D lists: per list [y0, z0, y1, z1] (4 lanes each).</summary>
    private static ReadOnlySpan<ulong> ListYZOffsets3D =>
    [
        0, 1, 1, ulong.MaxValue, 1, 0, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0,
        0, 1, 1, 0, 1, 0, 1, 0, 0, 1, 1, 0, 1, ulong.MaxValue, 0, 0,
        0, 1, 1, 0, 1, 0, 1, 0, 0, 1, 1, 0, 1, 0, 1, 0,
        0, ulong.MaxValue, 0, 0, 1, 1, 0, 1, 1, ulong.MaxValue, ulong.MaxValue, 0, 0, 0, 1, 0,
        1, 0, 0, 1, 0, 0, 1, ulong.MaxValue, 1, 0, 0, 1, 0, ulong.MaxValue, 0, ulong.MaxValue,
        1, 0, 0, 1, 1, 0, 1, 0, 1, 0, 0, 1, 1, 0, 1, 0,
        1, 0, 0, 1, 1, 1, 2, 0, 1, 0, 0, 1, 1, 0, 1, 0,
        1, 0, 1, 1, 1, 1, 0, 1, 2, 0, 0, 1, 0, 0, 1, 0,
        ulong.MaxValue, 0, 0, 1, 1, 0, 1, 0, ulong.MaxValue, ulong.MaxValue, 0, 0, 0, 1, ulong.MaxValue, 0,
        ulong.MaxValue, 0, 0, 1, 1, 0, 1, 0, ulong.MaxValue, ulong.MaxValue, 0, 0, 0, 1, 0, 1,
        0, 0, 1, 1, 0, 1, ulong.MaxValue, 0, ulong.MaxValue, 0, 0, 1, 0, ulong.MaxValue, 0, ulong.MaxValue,
        0, 0, 1, 1, 0, 1, ulong.MaxValue, 0, 0, 0, 1, 1, ulong.MaxValue, 0, ulong.MaxValue, 0,
        0, 0, 1, 1, 0, 1, 0, 1, ulong.MaxValue, 0, 0, 1, 1, 0, 1, 0,
        0, 0, 1, 1, 0, 1, 0, 1, 0, 0, 1, 1, 0, 1, ulong.MaxValue, 0,
        0, 0, 1, 1, 1, 2, 0, 1, ulong.MaxValue, 0, 0, 1, 1, 0, 1, 0,
        0, 0, 1, 1, 1, 2, 0, 1, 0, 0, 1, 1, 0, 1, 0, 1,
        0, 0, 1, 1, 1, 2, 1, 2, 0, 0, 1, 1, 1, 2, 0, 1,
        0, 1, 1, 2, 1, 0, 1, 0, 0, 0, 1, 1, 0, 1, ulong.MaxValue, 0,
        0, 1, 1, 2, 1, 0, 1, 0, 0, 0, 1, 1, 0, 1, 0, 1,
        0, 1, 1, ulong.MaxValue, 1, 0, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0,
        0, 1, 1, 0, 1, 0, 1, 0, 0, 1, 1, 0, 1, ulong.MaxValue, 0, 0,
        0, 1, 1, 0, 1, 0, 1, 0, 0, 1, 1, 0, 1, 0, 1, 0,
        0, 1, 1, 2, 2, 1, 2, 1, 0, 0, 1, 1, 1, 2, 0, 1,
        0, 1, 1, 0, 2, 1, 2, 1, 0, 1, 1, 0, 2, 0, 1, 1,
        1, 1, 2, 2, 0, 1, 0, 1, 0, 1, 1, 2, 1, 0, 1, 0,
        1, 1, 2, 2, 1, 2, 0, 1, 0, 1, 1, 2, 1, 0, 1, 0,
        1, 2, 2, 0, 1, 0, 1, 1, 1, 1, 2, 1, 0, 1, 0, 0,
        1, 0, 0, 1, 1, 0, 1, 0, 1, 0, 0, 1, 1, 0, 1, 0,
        1, 0, 0, 1, 1, 1, 2, 0, 1, 0, 0, 1, 1, 0, 1, 0,
        1, 0, 1, 1, 1, 1, 0, 1, 2, 0, 0, 1, 0, 0, 1, 0,
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref double ConstantsOfList3D(int list)
    {
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(ListConstants3D), list * 2 * Components3D * BlockLanes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref sbyte OffsetsOfList3D(int list)
    {
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(ListOffsets3D), list * 2 * Components3D * BlockLanes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref double ConstantsOfCorner3D(int corner)
    {
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(CornerConstants3D), corner * 4 * Components3D * BlockLanes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref sbyte OffsetsOfCorner3D(int corner)
    {
        return ref Unsafe.Add(ref MemoryMarshal.GetReference(CornerOffsets3D), corner * 4 * Components3D * BlockLanes);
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
        double value = Avx2.IsSupported
            ? Noise4DAvx2(seed, x, y, z, w)
            : Noise4D128(seed, x, y, z, w);

        // UGG override: UGG3104, UGG7001
        // Why: Every value is promised to lie between -1 and 1, and the sum can pass that by a few percent at rare points.
        return value == 0.0 ? 0.0 : Math.Clamp(value * NORM_4D, -1.0, 1.0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Noise4DAvx2(long seed, double x, double y, double z, double w)
    {
        var point = Vector256.Create(x, y, z, w);
        Vector256<double> skewed = point + Vector256.Create((x + y + z + w) * STRETCH_4D);
        var floors = Vector256.Floor(skewed);
        var absFloors = Vector256.Abs(floors);
        Vector128<double> absPair = absFloors.GetLower() + absFloors.GetUpper();
        if (!(absPair.ToScalar() + absPair.GetElement(1) < IndexLimit))
        {
            CheckIndices4D(floors.ToScalar(), floors.GetElement(1), floors.GetElement(2), floors.GetElement(3));
        }

        Vector128<double> floorPair = floors.GetLower() + floors.GetUpper();
        double floorSum = floorPair.ToScalar() + floorPair.GetElement(1);
        Vector256<double> origin = point - (floors + Vector256.Create(floorSum * SQUISH_4D));
        Vector256<double> fractions = skewed - floors;
        Vector256<ulong> words = (floors + Vector256.Create(IndexInLowBits)).AsUInt64();
        var half = Vector256.Create(0.5);
        uint beside = Vector256.GreaterThan(Vector256.Abs(fractions - half), Vector256.Create(CornerZone4D)).ExtractMostSignificantBits();
        return beside == AllFourLanes
            ? SumCorner4D((int)Vector256.GreaterThan(fractions, half).ExtractMostSignificantBits(), seed, origin, words)
            : Sum4D(List4D(fractions), seed, origin, words);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Noise4D128(long seed, double x, double y, double z, double w)
    {
        var stretch = Vector128.Create((x + y + z + w) * STRETCH_4D);
        var point01 = Vector128.Create(x, y);
        var point23 = Vector128.Create(z, w);
        Vector128<double> skew01 = point01 + stretch;
        Vector128<double> skew23 = point23 + stretch;
        var floor01 = Vector128.Floor(skew01);
        var floor23 = Vector128.Floor(skew23);
        double a0 = floor01.ToScalar();
        double a1 = floor01.GetElement(1);
        double a2 = floor23.ToScalar();
        double a3 = floor23.GetElement(1);
        if (!(Math.Abs(a0) + Math.Abs(a1) + Math.Abs(a2) + Math.Abs(a3) < IndexLimit))
        {
            CheckIndices4D(a0, a1, a2, a3);
        }

        var squish = Vector128.Create((a0 + a1 + a2 + a3) * SQUISH_4D);
        Vector128<double> orig01 = point01 - (floor01 + squish);
        Vector128<double> orig23 = point23 - (floor23 + squish);
        Vector128<double> frac01 = skew01 - floor01;
        Vector128<double> frac23 = skew23 - floor23;
        var half = Vector128.Create(0.5);
        var zone = Vector128.Create(CornerZone4D);
        uint beside01 = Vector128.GreaterThan(Vector128.Abs(frac01 - half), zone).ExtractMostSignificantBits();
        uint beside23 = Vector128.GreaterThan(Vector128.Abs(frac23 - half), zone).ExtractMostSignificantBits();
        var bias = Vector128.Create(IndexInLowBits);
        Vector128<ulong> w01 = (floor01 + bias).AsUInt64();
        Vector128<ulong> w23 = (floor23 + bias).AsUInt64();
        if ((beside01 & beside23) == AllTwoLanes)
        {
            uint corner = Vector128.GreaterThan(frac01, half).ExtractMostSignificantBits()
                | (Vector128.GreaterThan(frac23, half).ExtractMostSignificantBits() << 2);
            return SumCorner4D128(
                (int)corner,
                seed,
                orig01,
                orig23,
                unchecked((uint)w01.ToScalar()),
                unchecked((uint)w01.GetElement(1)),
                unchecked((uint)w23.ToScalar()),
                unchecked((uint)w23.GetElement(1)));
        }

        return Sum4D128(List4D128(frac01, frac23), seed, orig01, orig23, w01, w23);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckIndices4D(double a0, double a1, double a2, double a3)
    {
        // The cell's indices and their sum have to be 32-bit numbers. NaN and the infinities fail the comparisons too.
        double sum = a0 + a1 + a2 + a3;
        if (!(a0 >= int.MinValue && a0 <= int.MaxValue
            && a1 >= int.MinValue && a1 <= int.MaxValue
            && a2 >= int.MinValue && a2 <= int.MaxValue
            && a3 >= int.MinValue && a3 <= int.MaxValue
            && sum >= int.MinValue && sum <= int.MaxValue))
        {
            ThrowOutOfRange();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int List4D(Vector256<double> f)
    {
        // Outside the corner zones every lattice point outside the order's list is out of reach by at least (1/64)^2.
        // m is 0..3 and occupies bits 10..11 above the 10 pairwise fraction comparisons.
        Vector128<double> pair = f.GetLower() + f.GetUpper();
        double q = pair.ToScalar() + pair.GetElement(1);
        double m = Math.Floor(q);
        double f4 = m + 1.0 - q;
        uint mask = Vector256.GreaterThan(f, Avx2.Permute4x64(f, 0x39)).ExtractMostSignificantBits()
            | ((Vector256.GreaterThan(f, Avx2.Permute4x64(f, 0x4E)).ExtractMostSignificantBits() & 3) << 4)
            | (Vector256.GreaterThan(f, Vector256.Create(f4)).ExtractMostSignificantBits() << 6);

        return Unsafe.Add(ref MemoryMarshal.GetReference(ListOf4D), (nint)(((int)m << 10) | (int)mask));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int List4D128(Vector128<double> frac01, Vector128<double> frac23)
    {
        double f0 = frac01.ToScalar();
        double f1 = frac01.GetElement(1);
        double f2 = frac23.ToScalar();
        double f3 = frac23.GetElement(1);
        double q = f0 + f1 + f2 + f3;
        double m = Math.Floor(q);
        double f4 = m + 1.0 - q;
        uint mask;
        if (Sse2.IsSupported)
        {
            var f4v = Vector128.Create(f4);
            mask = Vector128.GreaterThan(frac01, Sse2.Shuffle(frac01, frac23, 1)).ExtractMostSignificantBits()
                | (Vector128.GreaterThan(frac23, Sse2.Shuffle(frac23, frac01, 1)).ExtractMostSignificantBits() << 2)
                | (Vector128.GreaterThan(frac01, frac23).ExtractMostSignificantBits() << 4)
                | (Vector128.GreaterThan(frac01, f4v).ExtractMostSignificantBits() << 6)
                | (Vector128.GreaterThan(frac23, f4v).ExtractMostSignificantBits() << 8);
        }
        else
        {
            mask = (f0 > f1 ? 1u : 0u)
                | (f1 > f2 ? 2u : 0u)
                | (f2 > f3 ? 4u : 0u)
                | (f3 > f0 ? 8u : 0u)
                | (f0 > f2 ? 16u : 0u)
                | (f1 > f3 ? 32u : 0u)
                | (f0 > f4 ? 64u : 0u)
                | (f1 > f4 ? 128u : 0u)
                | (f2 > f4 ? 256u : 0u)
                | (f3 > f4 ? 512u : 0u);
        }

        return Unsafe.Add(ref MemoryMarshal.GetReference(ListOf4D), (nint)(((int)m << 10) | (int)mask));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SlotIndex4D(uint cx, uint cy, uint cz, uint cw, int list, long seed)
    {
        return (int)((((cx + (3u * cy) + (7u * cz) + (11u * cw)) * 5u) + (uint)list + unchecked((uint)seed)) & ((1u << SlotBits4D) - 1u));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Note4D(uint cx, uint cy, uint cz, uint cw, int list, long seed)
    {
        uint seedMix = unchecked((uint)seed) ^ unchecked((uint)(seed >> 32));
        return (cx ^ ((cy << 5) | (cy >> 27)) ^ ((cz << 11) | (cz >> 21)) ^ ((cw << 17) | (cw >> 15)) ^ ((uint)list << 23) ^ seedMix) | 1u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Sum4D(int list, long seed, Vector256<double> origin, Vector256<ulong> words)
    {
        // A slot holds 4 blocks of packed top-16-bit IEEE-754 gradient words; check the scalar key before loading B0..B3.
        Vector256<uint> w32 = words.AsUInt32();
        uint cx = w32.ToScalar();
        uint cy = w32.GetElement(2);
        uint cz = w32.GetElement(4);
        uint cw = w32.GetElement(6);
        int number = SlotIndex4D(cx, cy, cz, cw, list, seed);
        ref Region region = ref Here();
        ref Slot4D slot = ref region.Cells4D[number];
        ulong low = Pair(unchecked((int)cx), unchecked((int)cy));
        ulong high = Pair(unchecked((int)cz), unchecked((int)cw));
        long version = Volatile.Read(ref slot.Version);
        ulong mismatch = unchecked((ulong)((version & TagBits) ^ Tag(list)))
            | (slot.Low ^ low)
            | (slot.High ^ high)
            | unchecked((ulong)(slot.Seed ^ seed));
        if (mismatch == default)
        {
            Vector256<ushort> b0 = slot.B0;
            Vector256<ushort> b1 = slot.B1;
            Vector256<ushort> b2 = slot.B2;
            Vector256<ushort> b3 = slot.B3;
            Volatile.ReadBarrier();
            if (Volatile.Read(ref slot.Version) == version)
            {
                ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListConstants4D), list * ListBlocks4D * Components4D * BlockLanes);
                return SumCached4D(ref constants, origin, b0, b1, b2, b3);
            }
        }

        return SumHashed4D(list, seed, origin, words, low, high, number, Note4D(cx, cy, cz, cw, list, seed), ref region);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Sum4D128(
        int list,
        long seed,
        Vector128<double> orig01,
        Vector128<double> orig23,
        Vector128<ulong> w01,
        Vector128<ulong> w23)
    {
        uint cx = unchecked((uint)w01.ToScalar());
        uint cy = unchecked((uint)w01.GetElement(1));
        uint cz = unchecked((uint)w23.ToScalar());
        uint cw = unchecked((uint)w23.GetElement(1));
        int number = SlotIndex4D(cx, cy, cz, cw, list, seed);
        ref Region region = ref Here();
        ref Slot4D slot = ref region.Cells4D[number];
        ulong low = Pair(unchecked((int)cx), unchecked((int)cy));
        ulong high = Pair(unchecked((int)cz), unchecked((int)cw));
        long version = Volatile.Read(ref slot.Version);
        ulong mismatch = unchecked((ulong)((version & TagBits) ^ Tag(list)))
            | (slot.Low ^ low)
            | (slot.High ^ high)
            | unchecked((ulong)(slot.Seed ^ seed));
        if (mismatch == default)
        {
            Vector256<ushort> b0 = slot.B0;
            Vector256<ushort> b1 = slot.B1;
            Vector256<ushort> b2 = slot.B2;
            Vector256<ushort> b3 = slot.B3;
            Volatile.ReadBarrier();
            if (Volatile.Read(ref slot.Version) == version)
            {
                ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListConstants4D), list * ListBlocks4D * Components4D * BlockLanes);
                return SumCached4D128(ref constants, orig01, orig23, b0, b1, b2, b3);
            }
        }

        return SumHashed4D128(list, seed, orig01, orig23, low, high, number, Note4D(cx, cy, cz, cw, list, seed), ref region);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumCached4D(
        ref double constants,
        Vector256<double> origin,
        Vector256<ushort> b0,
        Vector256<ushort> b1,
        Vector256<ushort> b2,
        Vector256<ushort> b3)
    {
        Vector256<double> x = Avx2.Permute4x64(origin, 0x00);
        Vector256<double> y = Avx2.Permute4x64(origin, 0x55);
        Vector256<double> z = Avx2.Permute4x64(origin, 0xAA);
        Vector256<double> w = Avx2.Permute4x64(origin, 0xFF);
        const int Stride = Components4D * BlockLanes;
        double value = InOrder(TermBlockCached4D(ref constants, x, y, z, w, b0));
        value = AddInOrder(value, TermBlockCached4D(ref Unsafe.Add(ref constants, Stride), x, y, z, w, b1));
        value = AddInOrder(value, TermBlockCached4D(ref Unsafe.Add(ref constants, Stride * 2), x, y, z, w, b2));
        return AddInOrder(value, TermBlockCached4D(ref Unsafe.Add(ref constants, Stride * 3), x, y, z, w, b3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumCached4D128(
        ref double constants,
        Vector128<double> orig01,
        Vector128<double> orig23,
        Vector256<ushort> b0,
        Vector256<ushort> b1,
        Vector256<ushort> b2,
        Vector256<ushort> b3)
    {
        var x = Vector128.Create(orig01.ToScalar());
        var y = Vector128.Create(orig01.GetElement(1));
        var z = Vector128.Create(orig23.ToScalar());
        var w = Vector128.Create(orig23.GetElement(1));
        const int Stride = Components4D * BlockLanes;
        double value = TermBlockCached4D128(0.0, ref constants, x, y, z, w, b0);
        value = TermBlockCached4D128(value, ref Unsafe.Add(ref constants, Stride), x, y, z, w, b1);
        value = TermBlockCached4D128(value, ref Unsafe.Add(ref constants, Stride * 2), x, y, z, w, b2);
        return TermBlockCached4D128(value, ref Unsafe.Add(ref constants, Stride * 3), x, y, z, w, b3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumHashed4D(
        int list,
        long seed,
        Vector256<double> origin,
        Vector256<ulong> words,
        ulong low,
        ulong high,
        int number,
        uint noteValue,
        ref Region region)
    {
        ref uint note = ref region.Asked4D[number];
        if (note == noteValue)
        {
            return SumHashedAndKeep4D(ref region.Cells4D[number], list, seed, origin, words, low, high);
        }

        note = noteValue;
        return SumHashedOnly4D(list, seed, origin, words, low);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumHashedOnly4D(int list, long seed, Vector256<double> origin, Vector256<ulong> words, ulong low)
    {
        int start = list * ListBlocks4D * Components4D * BlockLanes;
        ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListConstants4D), start);
        ref sbyte offsets = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListOffsets4D), start);
        const int PairStride = Components4D * BlockLanes * 2;
        int firstBlock = list * ListBlocks4D;
        Vector256<ulong> first = FirstProducts(unchecked((uint)low));
        Vector256<double> t0 = PairHashed4D(firstBlock, ref constants, ref offsets, seed, origin, first, words, out _, out _, out Vector256<double> t1);
        double value = AddInOrder(InOrder(t0), t1);
        Vector256<double> t2 = PairHashed4D(firstBlock + 2, ref Unsafe.Add(ref constants, PairStride), ref Unsafe.Add(ref offsets, PairStride), seed, origin, first, words, out _, out _, out Vector256<double> t3);
        return AddInOrder(AddInOrder(value, t2), t3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumHashedAndKeep4D(
        ref Slot4D slot,
        int list,
        long seed,
        Vector256<double> origin,
        Vector256<ulong> words,
        ulong low,
        ulong high)
    {
        int start = list * ListBlocks4D * Components4D * BlockLanes;
        ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListConstants4D), start);
        ref sbyte offsets = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListOffsets4D), start);
        const int PairStride = Components4D * BlockLanes * 2;
        int firstBlock = list * ListBlocks4D;
        Vector256<ulong> first = FirstProducts(unchecked((uint)low));
        Vector256<double> t0 = PairHashed4D(firstBlock, ref constants, ref offsets, seed, origin, first, words, out Vector256<ulong> h0, out Vector256<ulong> h1, out Vector256<double> t1);
        double value = AddInOrder(InOrder(t0), t1);
        Vector256<double> t2 = PairHashed4D(firstBlock + 2, ref Unsafe.Add(ref constants, PairStride), ref Unsafe.Add(ref offsets, PairStride), seed, origin, first, words, out Vector256<ulong> h2, out Vector256<ulong> h3, out Vector256<double> t3);
        value = AddInOrder(AddInOrder(value, t2), t3);
        Keep4D(ref slot, list, seed, low, high, h0, h1, h2, h3);
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumHashed4D128(
        int list,
        long seed,
        Vector128<double> orig01,
        Vector128<double> orig23,
        ulong low,
        ulong high,
        int number,
        uint noteValue,
        ref Region region)
    {
        ref uint note = ref region.Asked4D[number];
        if (note == noteValue)
        {
            return SumHashedAndKeep4D128(ref region.Cells4D[number], list, seed, orig01, orig23, low, high);
        }

        note = noteValue;
        return SumHashedOnly4D128(list, seed, orig01, orig23, low, high);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumHashedOnly4D128(
        int list,
        long seed,
        Vector128<double> orig01,
        Vector128<double> orig23,
        ulong low,
        ulong high)
    {
        int start = list * ListBlocks4D * Components4D * BlockLanes;
        ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListConstants4D), start);
        ref sbyte offsets = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListOffsets4D), start);
        const int PairStride = Components4D * BlockLanes * 2;
        uint cx = unchecked((uint)low);
        uint cy = unchecked((uint)(low >> 32));
        uint cz = unchecked((uint)high);
        uint cw = unchecked((uint)(high >> 32));
        double value = PairHashed4D128(0.0, ref constants, ref offsets, seed, orig01, orig23, cx, cy, cz, cw, out _, out _, out _, out _);
        return PairHashed4D128(value, ref Unsafe.Add(ref constants, PairStride), ref Unsafe.Add(ref offsets, PairStride), seed, orig01, orig23, cx, cy, cz, cw, out _, out _, out _, out _);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumHashedAndKeep4D128(
        ref Slot4D slot,
        int list,
        long seed,
        Vector128<double> orig01,
        Vector128<double> orig23,
        ulong low,
        ulong high)
    {
        int start = list * ListBlocks4D * Components4D * BlockLanes;
        ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListConstants4D), start);
        ref sbyte offsets = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListOffsets4D), start);
        const int PairStride = Components4D * BlockLanes * 2;
        uint cx = unchecked((uint)low);
        uint cy = unchecked((uint)(low >> 32));
        uint cz = unchecked((uint)high);
        uint cw = unchecked((uint)(high >> 32));
        double value = PairHashed4D128(0.0, ref constants, ref offsets, seed, orig01, orig23, cx, cy, cz, cw, out Vector128<ulong> h0, out Vector128<ulong> h1, out Vector128<ulong> h2, out Vector128<ulong> h3);
        Vector128<uint> p0 = PackUInt32(h0, h1);
        Vector128<uint> p1 = PackUInt32(h2, h3);
        value = PairHashed4D128(value, ref Unsafe.Add(ref constants, PairStride), ref Unsafe.Add(ref offsets, PairStride), seed, orig01, orig23, cx, cy, cz, cw, out Vector128<ulong> h4, out Vector128<ulong> h5, out Vector128<ulong> h6, out Vector128<ulong> h7);
        Keep4D128(ref slot, list, seed, low, high, p0, p1, PackUInt32(h4, h5), PackUInt32(h6, h7));
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Keep4D(
        ref Slot4D slot,
        int list,
        long seed,
        ulong low,
        ulong high,
        Vector256<ulong> h0,
        Vector256<ulong> h1,
        Vector256<ulong> h2,
        Vector256<ulong> h3)
    {
        long version = Volatile.Read(ref slot.Version);
        if ((version & 1) == 0 && Interlocked.CompareExchange(ref slot.Version, version | 1, version) == version)
        {
            slot.Seed = seed;
            slot.Low = low;
            slot.High = high;
            slot.B0 = PackGradients4D128(NarrowUInt32(h0));
            slot.B1 = PackGradients4D128(NarrowUInt32(h1));
            slot.B2 = PackGradients4D128(NarrowUInt32(h2));
            slot.B3 = PackGradients4D128(NarrowUInt32(h3));
            Volatile.Write(ref slot.Version, Written(version, list));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Keep4D128(
        ref Slot4D slot,
        int list,
        long seed,
        ulong low,
        ulong high,
        Vector128<uint> h0,
        Vector128<uint> h1,
        Vector128<uint> h2,
        Vector128<uint> h3)
    {
        long version = Volatile.Read(ref slot.Version);
        if ((version & 1) == 0 && Interlocked.CompareExchange(ref slot.Version, version | 1, version) == version)
        {
            slot.Seed = seed;
            slot.Low = low;
            slot.High = high;
            slot.B0 = PackGradients4D128(h0);
            slot.B1 = PackGradients4D128(h1);
            slot.B2 = PackGradients4D128(h2);
            slot.B3 = PackGradients4D128(h3);
            Volatile.Write(ref slot.Version, Written(version, list));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> PackGradients4D128(Vector128<uint> hashes)
    {
        if (Sse41.IsSupported)
        {
            var one = Vector128.Create(0x3FF0u);
            var other = Vector128.Create(0x7FF8u);
            var sign = Vector128.Create(0x8000u);
            Vector128<uint> axis = (hashes >>> 26) & Vector128.Create(3u);
            Vector128<uint> s3 = hashes >>> 16;
            Vector128<uint> s1 = hashes >>> 14;
            Vector128<uint> gx = one ^ (other & Vector128.Equals(axis, Vector128<uint>.Zero)) ^ ((s1 + s1) & sign);
            Vector128<uint> gy = one ^ (other & Vector128.Equals(axis, Vector128<uint>.One)) ^ (s1 & sign);
            Vector128<uint> gz = one ^ (other & Vector128.Equals(axis, Vector128.Create(2u))) ^ ((s3 + s3) & sign);
            Vector128<uint> gw = one ^ (other & Vector128.Equals(axis, Vector128.Create(3u))) ^ (s3 & sign);
            return Vector256.Create(
                Sse41.PackUnsignedSaturate(gx.AsInt32(), gy.AsInt32()),
                Sse41.PackUnsignedSaturate(gz.AsInt32(), gw.AsInt32()));
        }

        uint h0 = hashes.ToScalar();
        uint h1 = hashes.GetElement(1);
        uint h2 = hashes.GetElement(2);
        uint h3 = hashes.GetElement(3);
        var xy = Vector128.Create(
            Top16OfAxis(h0, 0),
            Top16OfAxis(h1, 0),
            Top16OfAxis(h2, 0),
            Top16OfAxis(h3, 0),
            Top16OfAxis(h0, 1),
            Top16OfAxis(h1, 1),
            Top16OfAxis(h2, 1),
            Top16OfAxis(h3, 1));
        var zw = Vector128.Create(
            Top16OfAxis(h0, 2),
            Top16OfAxis(h1, 2),
            Top16OfAxis(h2, 2),
            Top16OfAxis(h3, 2),
            Top16OfAxis(h0, 3),
            Top16OfAxis(h1, 3),
            Top16OfAxis(h2, 3),
            Top16OfAxis(h3, 3));
        return Vector256.Create(xy, zw);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Top16OfAxis(uint hash, int component)
    {
        uint axis = (hash >> 26) & 3u;
        uint mag = axis == (uint)component ? 0x4008u : 0x3FF0u;
        uint sign = ((hash >> (28 + component)) & 1u) << 15;
        return (ushort)(mag ^ sign);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Top16ToDouble256(Vector128<ushort> top16)
    {
        return (Avx2.ConvertToVector256Int64(top16).AsUInt64() << 48).AsDouble();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> Top16ToDouble128(Vector128<ushort> top16)
    {
        if (Sse41.IsSupported)
        {
            return (Sse41.ConvertToVector128Int64(top16).AsUInt64() << 48).AsDouble();
        }

        if (Sse2.IsSupported)
        {
            Vector128<ushort> zero = Vector128<ushort>.Zero;
            return Sse2.UnpackLow(zero.AsUInt32(), Sse2.UnpackLow(zero, top16).AsUInt32()).AsDouble();
        }

        return (Vector128.WidenLower(Vector128.WidenLower(top16)) << 48).AsDouble();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> PairAt(Vector128<ushort> values, int index)
    {
        return Vector128.Create(
            values.GetElement(index),
            values.GetElement(index + 1),
            0,
            0,
            0,
            0,
            0,
            0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> NarrowUInt32(Vector256<ulong> values)
    {
        return Avx2.PermuteVar8x32(values.AsUInt32(), Vector256.Create(0u, 2u, 4u, 6u, 0u, 0u, 0u, 0u)).GetLower();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> PackUInt32(Vector128<ulong> lower, Vector128<ulong> upper)
    {
        return Sse2.IsSupported
            ? Sse2.UnpackLow(Sse2.Shuffle(lower.AsUInt32(), 0x88).AsDouble(), Sse2.Shuffle(upper.AsUInt32(), 0x88).AsDouble()).AsUInt32()
            : Vector128.Create(
                unchecked((uint)lower.ToScalar()),
                unchecked((uint)lower.GetElement(1)),
                unchecked((uint)upper.ToScalar()),
                unchecked((uint)upper.GetElement(1)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumCorner4D(int corner, long seed, Vector256<double> origin, Vector256<ulong> words)
    {
        // Corner lists hold all 21 lattice points within squared distance 2 of the corner, padded to 6 blocks of 4.
        int start = corner * CornerBlocks4D * Components4D * BlockLanes;
        ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(CornerConstants4D), start);
        ref sbyte offsets = ref Unsafe.Add(ref MemoryMarshal.GetReference(CornerOffsets4D), start);
        Vector256<double> x = Avx2.Permute4x64(origin, 0x00);
        Vector256<double> y = Avx2.Permute4x64(origin, 0x55);
        Vector256<double> z = Avx2.Permute4x64(origin, 0xAA);
        Vector256<double> w = Avx2.Permute4x64(origin, 0xFF);
        Vector256<ulong> wx = Avx2.Permute4x64(words, 0x00);
        Vector256<ulong> wy = Avx2.Permute4x64(words, 0x55);
        Vector256<ulong> wz = Avx2.Permute4x64(words, 0xAA);
        Vector256<ulong> ww = Avx2.Permute4x64(words, 0xFF);
        const int PairStride = Components4D * BlockLanes * 2;
        Vector256<double> t0 = Pair4D(ref constants, ref offsets, seed, x, y, z, w, wx, wy, wz, ww, out Vector256<double> t1);
        double value = AddInOrder(InOrder(t0), t1);
        Vector256<double> t2 = Pair4D(ref Unsafe.Add(ref constants, PairStride), ref Unsafe.Add(ref offsets, PairStride), seed, x, y, z, w, wx, wy, wz, ww, out Vector256<double> t3);
        value = AddInOrder(AddInOrder(value, t2), t3);
        Vector256<double> t4 = Pair4D(ref Unsafe.Add(ref constants, PairStride * 2), ref Unsafe.Add(ref offsets, PairStride * 2), seed, x, y, z, w, wx, wy, wz, ww, out Vector256<double> t5);
        return AddInOrder(AddInOrder(value, t4), t5);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumCorner4D128(int corner, long seed, Vector128<double> orig01, Vector128<double> orig23, uint cx, uint cy, uint cz, uint cw)
    {
        // Corner lists hold all 21 lattice points within squared distance 2 of the corner, padded to 6 blocks of 4.
        int start = corner * CornerBlocks4D * Components4D * BlockLanes;
        ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(CornerConstants4D), start);
        ref sbyte offsets = ref Unsafe.Add(ref MemoryMarshal.GetReference(CornerOffsets4D), start);
        const int PairStride = Components4D * BlockLanes * 2;
        double value = PairHashed4D128(0.0, ref constants, ref offsets, seed, orig01, orig23, cx, cy, cz, cw, out _, out _, out _, out _);
        value = PairHashed4D128(value, ref Unsafe.Add(ref constants, PairStride), ref Unsafe.Add(ref offsets, PairStride), seed, orig01, orig23, cx, cy, cz, cw, out _, out _, out _, out _);
        return PairHashed4D128(value, ref Unsafe.Add(ref constants, PairStride * 2), ref Unsafe.Add(ref offsets, PairStride * 2), seed, orig01, orig23, cx, cy, cz, cw, out _, out _, out _, out _);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Pair4D(
        ref double constants,
        ref sbyte offsets,
        long seed,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        Vector256<ulong> wx,
        Vector256<ulong> wy,
        Vector256<ulong> wz,
        Vector256<ulong> ww,
        out Vector256<double> second)
    {
        const int Stride = Components4D * BlockLanes;
        Vector256<ulong> h0 = HashesPair4D(ref offsets, seed, wx, wy, wz, ww, out Vector256<ulong> h1);
        second = TermBlock4D(ref Unsafe.Add(ref constants, Stride), x, y, z, w, h1);
        return TermBlock4D(ref constants, x, y, z, w, h0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> HashesPair4D(
        ref sbyte offsets,
        long seed,
        Vector256<ulong> wx,
        Vector256<ulong> wy,
        Vector256<ulong> wz,
        Vector256<ulong> ww,
        out Vector256<ulong> second)
    {
        const int Stride = Components4D * BlockLanes;
        var startA = Vector256.Create((ulong)HashStartA);
        Vector256<ulong> a0 = (wx + OffsetsOfAxis(ref offsets, 0)) ^ startA;
        Vector256<ulong> a1 = (wx + OffsetsOfAxis(ref offsets, Stride)) ^ startA;
        var b0 = Vector256.Create((ulong)HashStartB);
        Vector256<ulong> b1 = b0;
        Turn(ref a0, ref b0, wy + OffsetsOfAxis(ref offsets, BlockLanes));
        Turn(ref a1, ref b1, wy + OffsetsOfAxis(ref offsets, Stride + BlockLanes));
        Turn(ref a0, ref b0, wz + OffsetsOfAxis(ref offsets, BlockLanes * 2));
        Turn(ref a1, ref b1, wz + OffsetsOfAxis(ref offsets, Stride + (BlockLanes * 2)));
        Turn(ref a0, ref b0, ww + OffsetsOfAxis(ref offsets, BlockLanes * 3));
        Turn(ref a1, ref b1, ww + OffsetsOfAxis(ref offsets, Stride + (BlockLanes * 3)));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashBeforeSeed1));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashBeforeSeed2));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed1 ^ unchecked((uint)seed)));
        var high = Vector256.Create(unchecked((ulong)seed) >> 32);
        b0 ^= high;
        b1 ^= high;
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed2));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed3));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed4));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed5));
        FinishPairHashes4D(a0, b0, a1, b1, out Vector256<ulong> first, out second);
        return first;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FinishPairHashes4D(
        Vector256<ulong> a0,
        Vector256<ulong> b0,
        Vector256<ulong> a1,
        Vector256<ulong> b1,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1)
    {
        Vector256<ulong> last0 = Multiply(a0);
        Vector256<ulong> last1 = Multiply(a1);
        h0 = b0 ^ (last0 >>> 32) ^ last0;
        h1 = b1 ^ (last1 >>> 32) ^ last1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> OffsetsOfAxis(ref sbyte blockOffsets, int offset)
    {
        ref sbyte axis = ref Unsafe.Add(ref blockOffsets, offset);
        // UGG override: UGG4002
        // Why: The reference is into the tables' offsets at a block's four entries for one axis, so four bytes are always present.
        var four = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<int>(ref Unsafe.As<sbyte, byte>(ref axis)));
        return Avx2.ConvertToVector256Int64(four.AsSByte()).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> TermBlockCached4D(
        ref double constants,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        Vector256<ushort> top16)
    {
        // Interleaves each axis with its gradient unpack so dx..dw die early and peak live YMMs stay below 16.
        Vector256<double> dx = x + Vector256.LoadUnsafe(ref constants);
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx);
        Vector128<ushort> lo = top16.GetLower();
        Vector256<double> dot = Top16ToDouble256(lo) * dx;
        Vector256<double> dy = y + Vector256.LoadUnsafe(ref constants, BlockLanes);
        attn -= dy * dy;
        dot += Top16ToDouble256(Sse2.ShiftRightLogical128BitLane(lo.AsByte(), 8).AsUInt16()) * dy;
        Vector128<ushort> hi = top16.GetUpper();
        Vector256<double> dz = z + Vector256.LoadUnsafe(ref constants, BlockLanes * 2);
        attn -= dz * dz;
        dot += Top16ToDouble256(hi) * dz;
        Vector256<double> dw = w + Vector256.LoadUnsafe(ref constants, BlockLanes * 3);
        attn -= dw * dw;
        var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);
        attn *= attn;
        dot += Top16ToDouble256(Sse2.ShiftRightLogical128BitLane(hi.AsByte(), 8).AsUInt16()) * dw;
        attn *= attn;
        return inReach & (attn * dot);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> TermBlock4D(
        ref double constants,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        Vector256<ulong> hashes)
    {
        return Terms4D(
            x + Vector256.LoadUnsafe(ref constants),
            y + Vector256.LoadUnsafe(ref constants, BlockLanes),
            z + Vector256.LoadUnsafe(ref constants, BlockLanes * 2),
            w + Vector256.LoadUnsafe(ref constants, BlockLanes * 3),
            hashes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> TermBlockFromOrigin4D(
        ref double constants,
        Vector256<double> origin,
        Vector256<ulong> hashes)
    {
        return Terms4D(
            Avx2.Permute4x64(origin, 0x00) + Vector256.LoadUnsafe(ref constants),
            Avx2.Permute4x64(origin, 0x55) + Vector256.LoadUnsafe(ref constants, BlockLanes),
            Avx2.Permute4x64(origin, 0xAA) + Vector256.LoadUnsafe(ref constants, BlockLanes * 2),
            Avx2.Permute4x64(origin, 0xFF) + Vector256.LoadUnsafe(ref constants, BlockLanes * 3),
            hashes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Pick4D(int block, Vector256<ulong> first)
    {
        var picks = Vector128.CreateScalarUnsafe(Unsafe.Add(ref MemoryMarshal.GetReference(ListPicks4D), block));
        return Avx2.PermuteVar8x32(first.AsUInt32(), Avx2.ConvertToVector256Int32(picks.AsByte()).AsUInt32()).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> PairHashed4D(
        int block,
        ref double constants,
        ref sbyte offsets,
        long seed,
        Vector256<double> origin,
        Vector256<ulong> first,
        Vector256<ulong> words,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1,
        out Vector256<double> second)
    {
        // Shares round 1 (x) via FirstProducts/ListPicks4D and overlaps block 0's distance/attention setup with the hash rounds.
        // Clamping attn before squaring drops inReach from live YMMs across hashing; post-hash GreaterThan masks padded +Infinity lanes.
        const int Stride = Components4D * BlockLanes;
        Vector256<ulong> p0 = Pick4D(block, first);
        Vector256<ulong> p1 = Pick4D(block + 1, first);
        var startB = Vector256.Create((ulong)HashStartB);
        Vector256<ulong> wy = Avx2.Permute4x64(words, 0x55);
        Vector256<ulong> a0 = startB ^ (wy + OffsetsOfAxis(ref offsets, BlockLanes)) ^ (p0 >>> 32);
        Vector256<ulong> b0 = p0;
        Vector256<ulong> a1 = startB ^ (wy + OffsetsOfAxis(ref offsets, Stride + BlockLanes)) ^ (p1 >>> 32);
        Vector256<ulong> b1 = p1;
        Vector256<ulong> wz = Avx2.Permute4x64(words, 0xAA);
        Turn(ref a0, ref b0, wz + OffsetsOfAxis(ref offsets, BlockLanes * 2));
        Turn(ref a1, ref b1, wz + OffsetsOfAxis(ref offsets, Stride + (BlockLanes * 2)));
        Vector256<ulong> ww = Avx2.Permute4x64(words, 0xFF);
        Turn(ref a0, ref b0, ww + OffsetsOfAxis(ref offsets, BlockLanes * 3));
        Turn(ref a1, ref b1, ww + OffsetsOfAxis(ref offsets, Stride + (BlockLanes * 3)));
        Vector256<double> dx0 = Avx2.Permute4x64(origin, 0x00) + Vector256.LoadUnsafe(ref constants);
        Vector256<double> dy0 = Avx2.Permute4x64(origin, 0x55) + Vector256.LoadUnsafe(ref constants, BlockLanes);
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashBeforeSeed1));
        Vector256<double> dz0 = Avx2.Permute4x64(origin, 0xAA) + Vector256.LoadUnsafe(ref constants, BlockLanes * 2);
        Vector256<double> dw0 = Avx2.Permute4x64(origin, 0xFF) + Vector256.LoadUnsafe(ref constants, BlockLanes * 3);
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashBeforeSeed2));
        Vector256<double> at0 = Vector256.Create(SupportRadiusSquared) - (dx0 * dx0) - (dy0 * dy0) - (dz0 * dz0) - (dw0 * dw0);
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed1 ^ unchecked((uint)seed)));
        var high = Vector256.Create(unchecked((ulong)seed) >> 32);
        b0 ^= high;
        b1 ^= high;
        at0 = Vector256.MaxNative(at0, Vector256<double>.Zero);
        at0 *= at0;
        at0 *= at0;
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed2));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed3));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed4));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed5));
        FinishPairHashes4D(a0, b0, a1, b1, out h0, out h1);
        var in0 = Vector256.GreaterThan(at0, Vector256<double>.Zero);
        Vector256<double> firstTerm = TermsFromPrepared4D(dx0, dy0, dz0, dw0, at0, in0, h0);
        second = TermBlockFromOrigin4D(ref Unsafe.Add(ref constants, Stride), origin, h1);
        return firstTerm;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double PairHashed4D128(
        double value,
        ref double constants,
        ref sbyte offsets,
        long seed,
        Vector128<double> orig01,
        Vector128<double> orig23,
        uint cx,
        uint cy,
        uint cz,
        uint cw,
        out Vector128<ulong> h0,
        out Vector128<ulong> h1,
        out Vector128<ulong> h2,
        out Vector128<ulong> h3)
    {
        const int Stride = Components4D * BlockLanes;
        HashPairBlocks4D128(ref offsets, seed, cx, cy, cz, cw, out h0, out h1, out h2, out h3);
        var x = Vector128.Create(orig01.ToScalar());
        var y = Vector128.Create(orig01.GetElement(1));
        var z = Vector128.Create(orig23.ToScalar());
        var w = Vector128.Create(orig23.GetElement(1));
        value = TermPair4D128(value, ref constants, x, y, z, w, h0, h1);
        return TermPair4D128(value, ref Unsafe.Add(ref constants, Stride), x, y, z, w, h2, h3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HashPairBlocks4D128(
        ref sbyte offsets,
        long seed,
        uint cx,
        uint cy,
        uint cz,
        uint cw,
        out Vector128<ulong> h0,
        out Vector128<ulong> h1,
        out Vector128<ulong> h2,
        out Vector128<ulong> h3)
    {
        // Four Vector128<ulong> pairs hash two 4-entry blocks in parallel, filling the multiplier pipeline without AVX2.
        const int Stride = Components4D * BlockLanes;
        const int HalfBlock = BlockLanes / 2;
        var startA = Vector128.Create((ulong)HashStartA);
        var b0 = Vector128.Create((ulong)HashStartB);
        Vector128<ulong> b1 = b0;
        Vector128<ulong> b2 = b0;
        Vector128<ulong> b3 = b0;
        h0 = AxisWords128(cx, ref offsets, 0) ^ startA;
        h1 = AxisWords128(cx, ref offsets, HalfBlock) ^ startA;
        h2 = AxisWords128(cx, ref offsets, Stride) ^ startA;
        h3 = AxisWords128(cx, ref offsets, Stride + HalfBlock) ^ startA;
        StepPreXor128(ref h0, ref b0, AxisWords128(cy, ref offsets, BlockLanes));
        StepPreXor128(ref h1, ref b1, AxisWords128(cy, ref offsets, BlockLanes + HalfBlock));
        StepPreXor128(ref h2, ref b2, AxisWords128(cy, ref offsets, Stride + BlockLanes));
        StepPreXor128(ref h3, ref b3, AxisWords128(cy, ref offsets, Stride + BlockLanes + HalfBlock));
        StepPreXor128(ref h0, ref b0, AxisWords128(cz, ref offsets, BlockLanes * 2));
        StepPreXor128(ref h1, ref b1, AxisWords128(cz, ref offsets, (BlockLanes * 2) + HalfBlock));
        StepPreXor128(ref h2, ref b2, AxisWords128(cz, ref offsets, Stride + (BlockLanes * 2)));
        StepPreXor128(ref h3, ref b3, AxisWords128(cz, ref offsets, Stride + (BlockLanes * 2) + HalfBlock));
        StepPreXor128(ref h0, ref b0, AxisWords128(cw, ref offsets, BlockLanes * 3));
        StepPreXor128(ref h1, ref b1, AxisWords128(cw, ref offsets, (BlockLanes * 3) + HalfBlock));
        StepPreXor128(ref h2, ref b2, AxisWords128(cw, ref offsets, Stride + (BlockLanes * 3)));
        StepPreXor128(ref h3, ref b3, AxisWords128(cw, ref offsets, Stride + (BlockLanes * 3) + HalfBlock));
        Finish4PreXor128(seed, ref h0, ref h1, ref h2, ref h3, b0, b1, b2, b3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> AxisWords128(uint cell, ref sbyte offsets, int index)
    {
        return Vector128.Create(
            unchecked((ulong)(cell + Unsafe.Add(ref offsets, index))),
            unchecked((ulong)(cell + Unsafe.Add(ref offsets, index + 1))));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double TermBlockCached4D128(
        double value,
        ref double constants,
        Vector128<double> x,
        Vector128<double> y,
        Vector128<double> z,
        Vector128<double> w,
        Vector256<ushort> top16)
    {
        Vector128<ushort> lo = top16.GetLower();
        Vector128<ushort> hi = top16.GetUpper();
        Vector128<ushort> gy01 = Sse2.IsSupported ? Sse2.ShiftRightLogical128BitLane(lo.AsByte(), 8).AsUInt16() : PairAt(lo, 4);
        Vector128<ushort> gw01 = Sse2.IsSupported ? Sse2.ShiftRightLogical128BitLane(hi.AsByte(), 8).AsUInt16() : PairAt(hi, 4);
        Vector128<ushort> gx23 = Sse2.IsSupported ? Sse2.ShiftRightLogical128BitLane(lo.AsByte(), 4).AsUInt16() : PairAt(lo, 2);
        Vector128<ushort> gy23 = Sse2.IsSupported ? Sse2.ShiftRightLogical128BitLane(lo.AsByte(), 12).AsUInt16() : PairAt(lo, 6);
        Vector128<ushort> gz23 = Sse2.IsSupported ? Sse2.ShiftRightLogical128BitLane(hi.AsByte(), 4).AsUInt16() : PairAt(hi, 2);
        Vector128<ushort> gw23 = Sse2.IsSupported ? Sse2.ShiftRightLogical128BitLane(hi.AsByte(), 12).AsUInt16() : PairAt(hi, 6);
        const int HalfBlock = BlockLanes / 2;
        Vector128<double> t0 = TermsCached4D128(
            x + Vector128.LoadUnsafe(ref constants),
            y + Vector128.LoadUnsafe(ref constants, BlockLanes),
            z + Vector128.LoadUnsafe(ref constants, BlockLanes * 2),
            w + Vector128.LoadUnsafe(ref constants, BlockLanes * 3),
            lo,
            gy01,
            hi,
            gw01);
        Vector128<double> t1 = TermsCached4D128(
            x + Vector128.LoadUnsafe(ref constants, HalfBlock),
            y + Vector128.LoadUnsafe(ref constants, BlockLanes + HalfBlock),
            z + Vector128.LoadUnsafe(ref constants, (BlockLanes * 2) + HalfBlock),
            w + Vector128.LoadUnsafe(ref constants, (BlockLanes * 3) + HalfBlock),
            gx23,
            gy23,
            gz23,
            gw23);
        value += t0.ToScalar();
        value += t0.GetElement(1);
        value += t1.ToScalar();
        return value + t1.GetElement(1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> TermsCached4D128(
        Vector128<double> dx,
        Vector128<double> dy,
        Vector128<double> dz,
        Vector128<double> dw,
        Vector128<ushort> gx,
        Vector128<ushort> gy,
        Vector128<ushort> gz,
        Vector128<ushort> gw)
    {
        Vector128<double> attn = Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
        var inReach = Vector128.GreaterThan(attn, Vector128<double>.Zero);
        attn *= attn;
        attn *= attn;
        Vector128<double> dot = (Top16ToDouble128(gx) * dx) + (Top16ToDouble128(gy) * dy) + (Top16ToDouble128(gz) * dz) + (Top16ToDouble128(gw) * dw);
        return inReach & (attn * dot);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double TermPair4D128(
        double value,
        ref double constants,
        Vector128<double> x,
        Vector128<double> y,
        Vector128<double> z,
        Vector128<double> w,
        Vector128<ulong> h0,
        Vector128<ulong> h1)
    {
        const int HalfBlock = BlockLanes / 2;
        Vector128<double> t0 = Terms4D128(
            x + Vector128.LoadUnsafe(ref constants),
            y + Vector128.LoadUnsafe(ref constants, BlockLanes),
            z + Vector128.LoadUnsafe(ref constants, BlockLanes * 2),
            w + Vector128.LoadUnsafe(ref constants, BlockLanes * 3),
            h0);
        Vector128<double> t1 = Terms4D128(
            x + Vector128.LoadUnsafe(ref constants, HalfBlock),
            y + Vector128.LoadUnsafe(ref constants, BlockLanes + HalfBlock),
            z + Vector128.LoadUnsafe(ref constants, (BlockLanes * 2) + HalfBlock),
            w + Vector128.LoadUnsafe(ref constants, (BlockLanes * 3) + HalfBlock),
            h1);
        value += t0.ToScalar();
        value += t0.GetElement(1);
        value += t1.ToScalar();
        return value + t1.GetElement(1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Terms4D(
        Vector256<double> dx,
        Vector256<double> dy,
        Vector256<double> dz,
        Vector256<double> dw,
        Vector256<ulong> hashes)
    {
        // Preserves SecondNoise.cs operation order: (((2 - dx*dx) - dy*dy) - dz*dz) - dw*dw and (((gx*dx + gy*dy) + gz*dz) + gw*dw).
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
        var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);
        attn *= attn;
        attn *= attn;
        return TermsFromPrepared4D(dx, dy, dz, dw, attn, inReach, hashes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> TermsFromPrepared4D(
        Vector256<double> dx,
        Vector256<double> dy,
        Vector256<double> dz,
        Vector256<double> dw,
        Vector256<double> attn4,
        Vector256<double> inReach,
        Vector256<ulong> hashes)
    {
        var sign = Vector256.Create(1UL << 63);
        Vector256<ulong> one = Vector256.Create(1.0).AsUInt64();
        Vector256<ulong> other = one ^ Vector256.Create(3.0).AsUInt64();
        Vector256<ulong> axis = (hashes >>> 26) & Vector256.Create(3UL);
        Vector256<ulong> s3 = hashes << 32;
        Vector256<ulong> s1 = hashes << 34;
        Vector256<double> gx = (one ^ (other & Vector256.Equals(axis, Vector256<ulong>.Zero)) ^ ((s1 + s1) & sign)).AsDouble();
        Vector256<double> gy = (one ^ (other & Vector256.Equals(axis, Vector256<ulong>.One)) ^ (s1 & sign)).AsDouble();
        Vector256<double> gz = (one ^ (other & Vector256.Equals(axis, Vector256.Create(2UL))) ^ ((s3 + s3) & sign)).AsDouble();
        Vector256<double> gw = (one ^ (other & Vector256.Equals(axis, Vector256.Create(3UL))) ^ (s3 & sign)).AsDouble();
        return inReach & (attn4 * ((gx * dx) + (gy * dy) + (gz * dz) + (gw * dw)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> Terms4D128(
        Vector128<double> dx,
        Vector128<double> dy,
        Vector128<double> dz,
        Vector128<double> dw,
        Vector128<ulong> hashes)
    {
        // Preserves SecondNoise.cs operation order: (((2 - dx*dx) - dy*dy) - dz*dz) - dw*dw and (((gx*dx + gy*dy) + gz*dz) + gw*dw).
        Vector128<double> attn = Vector128.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy) - (dz * dz) - (dw * dw);
        var inReach = Vector128.GreaterThan(attn, Vector128<double>.Zero);
        attn *= attn;
        attn *= attn;
        return TermsFromPrepared4D128(dx, dy, dz, dw, attn, inReach, hashes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> TermsFromPrepared4D128(
        Vector128<double> dx,
        Vector128<double> dy,
        Vector128<double> dz,
        Vector128<double> dw,
        Vector128<double> attn4,
        Vector128<double> inReach,
        Vector128<ulong> hashes)
    {
        var sign = Vector128.Create(1UL << 63);
        Vector128<ulong> one = Vector128.Create(1.0).AsUInt64();
        Vector128<ulong> other = one ^ Vector128.Create(3.0).AsUInt64();
        Vector128<ulong> axis = (hashes >>> 26) & Vector128.Create(3UL);
        Vector128<ulong> s3 = hashes << 32;
        Vector128<ulong> s1 = hashes << 34;
        Vector128<double> gx = (one ^ (other & Vector128.Equals(axis, Vector128<ulong>.Zero)) ^ ((s1 + s1) & sign)).AsDouble();
        Vector128<double> gy = (one ^ (other & Vector128.Equals(axis, Vector128<ulong>.One)) ^ (s1 & sign)).AsDouble();
        Vector128<double> gz = (one ^ (other & Vector128.Equals(axis, Vector128.Create(2UL))) ^ ((s3 + s3) & sign)).AsDouble();
        Vector128<double> gw = (one ^ (other & Vector128.Equals(axis, Vector128.Create(3UL))) ^ (s3 & sign)).AsDouble();
        return inReach & (attn4 * ((gx * dx) + (gy * dy) + (gz * dz) + (gw * dw)));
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

    /// <summary>One slot of the 2D memory: the gradients of one cell's one list, ready to be added up.</summary>
    /// <remarks>
    /// The version holds the list's number plus 1 in bits 1 to 16, so a slot never written matches no list, and a count of
    /// writes above them; its bit 0 is set while the slot is being written. A reader takes what it read only if the
    /// version was that of its list both times; a writer takes a slot only at the version it read. So a thread never uses a
    /// half-written slot and never waits for another. The whole key is compared: the cell indices, the seed and the list.
    /// A slot holds only gradients, which the key determines.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    private struct Slot2D
    {
        public long Version;

        public long Seed;

        /// <summary>The cell's x and y indices packed as x | ((ulong)y &lt;&lt; 32).</summary>
        public ulong CellXY;

        private Slot2DPadding pad;

        /// <summary>The x components of the gradients of the list's four entries.</summary>
        public Vector128<float> GradientsX;

        /// <summary>The y components of the gradients of the list's four entries.</summary>
        public Vector128<float> GradientsY;
    }

    [InlineArray(1)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Slot2DPadding
    {
        private ulong first;
    }

    /// <summary>One 128-byte slot of the 3D memory: the 8 ready gradients of one cell's one list.</summary>
    /// <remarks>
    /// Uses the same seqlock version scheme as <see cref="Slot2D"/>: bit 0 is set while writing, bits 1 to 16 hold the
    /// list's tag (list + 1), and the upper bits count writes. Stored as 128-bit float blocks so widening uses a single
    /// vcvtps2pd per block and axis without vextractf128 or port-5 unpack pressure.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    private struct Slot3D
    {
        public long Version;
        public long Seed;

        /// <summary>The cell's x and y indices packed as (uint)x | ((ulong)(uint)y &lt;&lt; 32).</summary>
        public ulong CellXY;

        /// <summary>The cell's z index.</summary>
        public long CellZ;

        /// <summary>The x components of block 0's gradients.</summary>
        public Vector128<float> GradientsX0;

        /// <summary>The y components of block 0's gradients.</summary>
        public Vector128<float> GradientsY0;

        /// <summary>The z components of block 0's gradients.</summary>
        public Vector128<float> GradientsZ0;

        /// <summary>The x components of block 1's gradients.</summary>
        public Vector128<float> GradientsX1;

        /// <summary>The y components of block 1's gradients.</summary>
        public Vector128<float> GradientsY1;

        /// <summary>The z components of block 1's gradients.</summary>
        public Vector128<float> GradientsZ1;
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
    private static long Tag(int list)
    {
        // What a slot's version holds for a list, bit 0 clear.
        return (long)(list + 1) << 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Written(long version, int list)
    {
        // The version after a write: the next count, and the list's tag.
        return (((version >> TagWidth) + 1) << TagWidth) | Tag(list);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Pair(int low, int high)
    {
        return (uint)low | ((ulong)(uint)high << 32);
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
    private struct Slots2D
    {
        private Slot2D first;
    }

    [InlineArray(1 << SlotBits3D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    private struct Slots3D
    {
        private Slot3D first;
    }

    /// <summary>One slot of the 4D memory: the 4 blocks of packed top-16-bit IEEE-754 gradient words of one cell's one list.</summary>
    /// <remarks>
    /// The version holds the list's number plus 1 in bits 1 to 16 (and bit 0 while writing), matching <see cref="Slot2D"/>.
    /// Padded to 192 bytes (three 64-byte x86 cache lines) so slots stay 64-byte aligned and each vector field stays 32-byte aligned.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    private struct Slot4D
    {
        public long Version;
        public long Seed;
        public ulong Low;
        public ulong High;
        public Vector256<ushort> B0;
        public Vector256<ushort> B1;
        public Vector256<ushort> B2;
        public Vector256<ushort> B3;
        private Slot4DPadding pad;
    }

    [InlineArray(4)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Slot4DPadding
    {
        private ulong first;
    }

    [InlineArray(1 << SlotBits4D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    private struct Slots4D
    {
        private Slot4D first;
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
        /// <summary>First, so that each of its slots is one cache line.</summary>
        public Slots2D Cells2D;

        /// <summary>Second, so that each of its 128-byte slots stays aligned to a cache line.</summary>
        public Slots3D Cells3D;

        /// <summary>Third, 128-byte aligned after Cells2D and Cells3D, holding 192-byte 4D slots (1,536 bytes total).</summary>
        public Slots4D Cells4D;

        public Notes2D Asked2D;
        public Notes3D Asked3D;
        public Notes4D Asked4D;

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
        return ref Block.Address[number];
    }

    /// <summary>The memory of all regions: one for the process, not on the managed heap.</summary>
    /// <remarks>
    /// It is in a type of its own, so that the noise's type has no initializer. It is taken at the first evaluation and
    /// is freed with this type.
    /// </remarks>
    private static class Block
    {
        public static readonly unsafe Region* Address = Allocate();

        private static unsafe Region* Allocate()
        {
            int size = sizeof(Region) * RegionCount;
            nint start = RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(Block), size + CacheLine - 1);
            nint aligned = (start + CacheLine - 1) & -CacheLine;

            // All zeros is the empty memory.
            NativeMemory.Clear((void*)aligned, (nuint)size);
            // UGG override: UGG4002
            // Why: This memory is new, and this is where it gets its type.
            return (Region*)aligned;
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
