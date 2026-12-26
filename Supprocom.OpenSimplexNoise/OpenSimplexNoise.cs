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
    private const int SlotBits3D = 4;

    /// <summary>The bits that number the slots of a region for 4D: 8 slots, 1 KB.</summary>
    // UGG override: UGG7001
    // Why: This sizes a cache: a cell that has lost its place in it is hashed again, so another size changes speed and no value.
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

    /// <summary>The lattice points around a 3D cell that the tables name, each with its byte in the memory.</summary>
    // UGG override: UGG7001
    // Why: There is one byte for each lattice point around a cell that the tables name, so the number changes only with them.
    private const int PlacesAround3D = 64;

    /// <summary>The lattice points around a 4D cell that the tables name, each with its byte in the memory.</summary>
    private const int PlacesAround4D = 256;

    /// <summary>The 64-bit words that fill a region up to a whole number of cache lines.</summary>
    private const int PaddingWords = 4;

    /// <summary>The blocks of four entries in each non-corner 4D list (13 or 16 entries padded to 16).</summary>
    private const int ListBlocks4D = 4;

    /// <summary>The blocks of four entries in each 4D corner list (21 entries padded to 24).</summary>
    // UGG override: UGG7001
    // Why: The 4D corner tables are laid out with this many blocks per corner, so the number changes only with them.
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
        // Both axes in one vector. The floors stay doubles: nothing on the way to the distances turns a number into an
        // index and back.
        double stretchOffset = (x + y) * STRETCH_2D;
        var point = Vector128.Create(x, y);
        Vector128<double> skewed = point + Vector128.Create(stretchOffset);
        var floors = Vector128.Floor(skewed);
        double xfloor = floors.ToScalar();
        double yfloor = floors.GetElement(1);
        if (!(Math.Abs(xfloor) + Math.Abs(yfloor) < IndexLimit))
        {
            CheckIndices(xfloor, yfloor);
        }

        Vector128<double> origin = point - (floors + Vector128.Create((xfloor + yfloor) * SQUISH_2D));

        // The low 32 bits of a floor plus this number are the cell's index, for the hash.
        Vector128<uint> words = (floors + Vector128.Create(IndexInLowBits)).AsUInt32();
        Vector128<ulong> cell = floors.AsUInt64();
        double value = Sum(List2D(skewed - floors), seed, words.ToScalar(), words.GetElement(2), cell, origin.ToScalar(), origin.GetElement(1));

        return value == 0.0 ? 0.0 : value * NORM_2D;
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
        Vector128<double> sums = f + swapped + f;
        uint low = Vector128.LessThan(sums, Vector128<double>.One).ExtractMostSignificantBits();
        uint high = Vector128.GreaterThan(sums, Vector128.Create(2.0)).ExtractMostSignificantBits();
        uint side = Vector128.LessThan(sums, Vector128.Shuffle(sums, Vector128.Create(1L, 0L))).ExtractMostSignificantBits() & 1;
        return Unsafe.Add(ref MemoryMarshal.GetReference(ListOf2D), (nint)(low | (high << 2) | (side << 4)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Sum(int list, long seed, uint x, uint y, Vector128<ulong> cell, double dx0, double dy0)
    {
        // A slot holds the finished gradients of one cell's one list. It is read between two readings of its version, and
        // one comparison says whether all of it is what this call needs: the cell, the seed, the list, and that no thread
        // wrote meanwhile. Nothing is written, so neighbouring points cost a few loads, and a point that is alone in its
        // cell costs this comparison and one note.
        uint mixed = Mix(seed, unchecked((int)x), unchecked((int)y), list, 0);
        ref Region region = ref Here();
        ref Slot2D slot = ref region.Cells2D[(int)(mixed >> (32 - SlotBits2D))];
        long version = Volatile.Read(ref slot.Version);
        Vector128<ulong> otherCell = slot.Cell ^ cell;
        long otherSeed = slot.Seed ^ seed;
        Vector128<float> gx = slot.GradientsX;
        Vector128<float> gy = slot.GradientsY;
        Volatile.ReadBarrier();
        ulong other = otherCell.ToScalar() | otherCell.GetElement(1)
            | unchecked((ulong)(otherSeed | ((version & TagBits) ^ Tag(list)) | (Volatile.Read(ref slot.Version) ^ version)));

        return other == default
            ? Add(ref ConstantsOfBlock2D(list), Widen(gx), Widen(gy), dx0, dy0)
            : SumHashed(list, seed, x, y, cell, dx0, dy0, mixed, ref region);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumHashed(int list, long seed, uint x, uint y, Vector128<ulong> cell, double dx0, double dy0, uint mixed, ref Region region)
    {
        // Every entry of the list is hashed and added, with no branch on reach. A method of its own with no loop, so that
        // it runs the same whatever the runtime has seen it do before.
        if (list >= FirstCornerList2D)
        {
            return SumCorner(list, seed, x, y, dx0, dy0);
        }

        double value = InOrder(TermsHashed2D(list, seed, x, y, FirstProducts(x), dx0, dy0, out Vector256<ulong> hashes));

        // A list that is asked for the second time is put into the memory. The first time only notes it: most of
        // scattered points are the only one in their cell. A thread may overwrite another's note, or two lists may give
        // one number; that costs or saves only time.
        int number = (int)(mixed >> (32 - SlotBits2D));
        ref uint note = ref region.Asked2D[number];
        if (note == mixed)
        {
            Keep(ref region.Cells2D[number], list, seed, cell, hashes);
        }
        else
        {
            note = mixed;
        }

        return value;
    }

    private static double SumCorner(int list, long seed, uint x, uint y, double dx0, double dy0)
    {
        // The list of a corner zone: two blocks. Such points are rare, and their lists are not kept.
        int block = FirstCornerList2D + (2 * (list - FirstCornerList2D));
        Vector256<ulong> first = FirstProducts(x);
        double value = InOrder(TermsHashed2D(block, seed, x, y, first, dx0, dy0, out _));
        Vector256<double> terms = TermsHashed2D(block + 1, seed, x, y, first, dx0, dy0, out _);
        value += terms.GetElement(0);
        value += terms.GetElement(1);
        value += terms.GetElement(2);
        return value + terms.GetElement(3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> TermsHashed2D(int block, long seed, uint x, uint y, Vector256<ulong> first, double dx0, double dy0, out Vector256<ulong> hashes)
    {
        // The terms of a block's four entries for both cases of every choice the hash will make, worked out while it
        // runs, and then the hash's bits pick. A gradient is (5, 2) with its components swapped or not and either sign.
        ref double constants = ref ConstantsOfBlock2D(block);
        Vector256<double> dx = Vector256.Create(dx0) + Vector256.LoadUnsafe(ref constants);
        Vector256<double> dy = Vector256.Create(dy0) + Vector256.LoadUnsafe(ref constants, BlockLanes);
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
    private static void Keep(ref Slot2D slot, int list, long seed, Vector128<ulong> cell, Vector256<ulong> hashes)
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
            var gradients = Vector256.Narrow(gx, gy);
            slot.Cell = cell;
            slot.Seed = seed;
            slot.GradientsX = gradients.GetLower();
            slot.GradientsY = gradients.GetUpper();
            Volatile.Write(ref slot.Version, Written(version, list));
        }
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
    private static double Add(ref double constants, Vector256<double> gx, Vector256<double> gy, double dx0, double dy0)
    {
        // The sum of the terms of the four entries of a block whose gradients are known, in the order of the list.
        Vector256<double> dx = Vector256.Create(dx0) + Vector256.LoadUnsafe(ref constants);
        Vector256<double> dy = Vector256.Create(dy0) + Vector256.LoadUnsafe(ref constants, BlockLanes);
        Vector256<double> attn = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy);
        var inReach = Vector256.GreaterThan(attn, Vector256<double>.Zero);
        attn *= attn;
        attn *= attn;
        return InOrder(inReach & (attn * ((gx * dx) + (gy * dy))));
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
        var point = Vector256.Create(x, y, z, w);
        Vector256<double> skewed = point + Vector256.Create(stretchOffset);
        var floors = Vector256.Floor(skewed);
        double a0 = floors.ToScalar();
        double a1 = floors.GetElement(1);
        double a2 = floors.GetElement(2);
        double a3 = floors.GetElement(3);
        if (!(Math.Abs(a0) + Math.Abs(a1) + Math.Abs(a2) + Math.Abs(a3) < IndexLimit))
        {
            CheckIndices4D(a0, a1, a2, a3);
        }

        double squishOffset = (a0 + a1 + a2 + a3) * SQUISH_4D;
        double dx0 = x - (a0 + squishOffset);
        double dy0 = y - (a1 + squishOffset);
        double dz0 = z - (a2 + squishOffset);
        double dw0 = w - (a3 + squishOffset);
        Vector256<double> fractions = skewed - floors;
        Vector256<ulong> words = (floors + Vector256.Create(IndexInLowBits)).AsUInt64();
        var half = Vector256.Create(0.5);
        uint beside = Vector256.GreaterThan(Vector256.Abs(fractions - half), Vector256.Create(CornerZone4D)).ExtractMostSignificantBits();
        // UGG override: UGG7001
        // Why: All four bits: the point is in a corner zone along all four axes.
        double value = beside == 15
            ? SumCorner4D((int)Vector256.GreaterThan(fractions, half).ExtractMostSignificantBits(), seed, dx0, dy0, dz0, dw0, words)
            : Sum4D(List4D(fractions), seed, dx0, dy0, dz0, dw0, words);

        // UGG override: UGG3104, UGG7001
        // Why: Every value is promised to lie between -1 and 1, and the sum can pass that by a few percent at rare points.
        return value == 0.0 ? 0.0 : Math.Clamp(value * NORM_4D, -1.0, 1.0);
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
        double q = f.ToScalar() + f.GetElement(1) + f.GetElement(2) + f.GetElement(3);
        double m = Math.Floor(q);
        double f4 = m + 1.0 - q;
        uint mask = Avx2.IsSupported
            ? Vector256.GreaterThan(f, Avx2.Permute4x64(f, 0x39)).ExtractMostSignificantBits()
                | ((Vector256.GreaterThan(f, Avx2.Permute4x64(f, 0x4E)).ExtractMostSignificantBits() & 3) << 4)
                | (Vector256.GreaterThan(f, Vector256.Create(f4)).ExtractMostSignificantBits() << 6)
            : OrderMask4D(f, f4);

        return Unsafe.Add(ref MemoryMarshal.GetReference(ListOf4D), (nint)(((int)m << 10) | (int)mask));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint OrderMask4D(Vector256<double> f, double f4)
    {
        double f0 = f.ToScalar();
        double f1 = f.GetElement(1);
        double f2 = f.GetElement(2);
        double f3 = f.GetElement(3);
        return (f0 > f1 ? 1u : 0u)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Sum4D(int list, long seed, double dx0, double dy0, double dz0, double dw0, Vector256<ulong> words)
    {
        // A slot holds the 16 ready 32-bit hash words of one cell's one list, read between two version reads just like Slot2D.
        Vector256<uint> w32 = words.AsUInt32();
        uint cx = w32.ToScalar();
        uint cy = w32.GetElement(2);
        uint cz = w32.GetElement(4);
        uint cw = w32.GetElement(6);
        uint mixed = Mix(seed, unchecked((int)cx), unchecked((int)cy), unchecked((int)cz), unchecked((int)cw));
        int number = (int)(mixed >> (32 - SlotBits4D));
        ref Region region = ref Here();
        ref Slot4D slot = ref region.Cells4D[number];
        ulong low = Pair(unchecked((int)cx), unchecked((int)cy));
        ulong high = Pair(unchecked((int)cz), unchecked((int)cw));
        long version = Volatile.Read(ref slot.Version);
        ulong otherLow = slot.Low ^ low;
        ulong otherHigh = slot.High ^ high;
        long otherSeed = slot.Seed ^ seed;
        Vector128<uint> h0 = slot.H0;
        Vector128<uint> h1 = slot.H1;
        Vector128<uint> h2 = slot.H2;
        Vector128<uint> h3 = slot.H3;
        Volatile.ReadBarrier();
        ulong other = otherLow | otherHigh
            | unchecked((ulong)(otherSeed | ((version & TagBits) ^ Tag(list)) | (Volatile.Read(ref slot.Version) ^ version)));

        if (other == default)
        {
            ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListConstants4D), list * ListBlocks4D * Components4D * BlockLanes);
            return SumHashes4D(ref constants, dx0, dy0, dz0, dw0, h0, h1, h2, h3);
        }

        return SumHashed4D(list, seed, dx0, dy0, dz0, dw0, words, low, high, mixed, ref region);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumHashes4D(
        ref double constants,
        double dx0,
        double dy0,
        double dz0,
        double dw0,
        Vector128<uint> h0,
        Vector128<uint> h1,
        Vector128<uint> h2,
        Vector128<uint> h3)
    {
        var x = Vector256.Create(dx0);
        var y = Vector256.Create(dy0);
        var z = Vector256.Create(dz0);
        var w = Vector256.Create(dw0);
        const int Stride = Components4D * BlockLanes;
        double value = AddInOrder(0.0, TermBlock4D(ref constants, x, y, z, w, WidenUInt32(h0)));
        value = AddInOrder(value, TermBlock4D(ref Unsafe.Add(ref constants, Stride), x, y, z, w, WidenUInt32(h1)));
        value = AddInOrder(value, TermBlock4D(ref Unsafe.Add(ref constants, Stride * 2), x, y, z, w, WidenUInt32(h2)));
        return AddInOrder(value, TermBlock4D(ref Unsafe.Add(ref constants, Stride * 3), x, y, z, w, WidenUInt32(h3)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumHashed4D(
        int list,
        long seed,
        double dx0,
        double dy0,
        double dz0,
        double dw0,
        Vector256<ulong> words,
        ulong low,
        ulong high,
        uint mixed,
        ref Region region)
    {
        int start = list * ListBlocks4D * Components4D * BlockLanes;
        ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListConstants4D), start);
        ref sbyte offsets = ref Unsafe.Add(ref MemoryMarshal.GetReference(ListOffsets4D), start);
        var x = Vector256.Create(dx0);
        var y = Vector256.Create(dy0);
        var z = Vector256.Create(dz0);
        var w = Vector256.Create(dw0);
        Vector256<ulong> h0;
        Vector256<ulong> h1;
        Vector256<ulong> h2;
        Vector256<ulong> h3;
        double value;
        if (Avx2.IsSupported)
        {
            const int PairStride = Components4D * BlockLanes * 2;
            int firstBlock = list * ListBlocks4D;
            Vector256<ulong> first = FirstProducts(unchecked((uint)low));
            Vector256<ulong> wy = Avx2.Permute4x64(words, 0x55);
            Vector256<ulong> wz = Avx2.Permute4x64(words, 0xAA);
            Vector256<ulong> ww = Avx2.Permute4x64(words, 0xFF);
            Vector256<double> t0 = PairHashed4D(firstBlock, ref constants, ref offsets, seed, x, y, z, w, first, wy, wz, ww, out h0, out h1, out Vector256<double> t1);
            Vector256<double> t2 = PairHashed4D(firstBlock + 2, ref Unsafe.Add(ref constants, PairStride), ref Unsafe.Add(ref offsets, PairStride), seed, x, y, z, w, first, wy, wz, ww, out h2, out h3, out Vector256<double> t3);
            value = AddInOrder(AddInOrder(AddInOrder(AddInOrder(0.0, t0), t1), t2), t3);
        }
        else
        {
            value = SumHashedEach4D(ref constants, ref offsets, seed, x, y, z, w, low, high, out h0, out h1, out h2, out h3);
        }

        int number = (int)(mixed >> (32 - SlotBits4D));
        ref uint note = ref region.Asked4D[number];
        if (note == mixed)
        {
            Keep4D(ref region.Cells4D[number], list, seed, low, high, h0, h1, h2, h3);
        }
        else
        {
            note = mixed;
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SumHashedEach4D(
        ref double constants,
        ref sbyte offsets,
        long seed,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        ulong low,
        ulong high,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1,
        out Vector256<ulong> h2,
        out Vector256<ulong> h3)
    {
        uint cx = unchecked((uint)low);
        uint cy = unchecked((uint)(low >> 32));
        uint cz = unchecked((uint)high);
        uint cw = unchecked((uint)(high >> 32));
        Span<ulong> first =
        [
            FirstProductScalar(unchecked(cx - 1)),
            FirstProductScalar(cx),
            FirstProductScalar(unchecked(cx + 1)),
            FirstProductScalar(unchecked(cx + 2)),
        ];
        const int Stride = Components4D * BlockLanes;
        h0 = HashesEachShared4D(ref offsets, seed, first, cy, cz, cw);
        h1 = HashesEachShared4D(ref Unsafe.Add(ref offsets, Stride), seed, first, cy, cz, cw);
        h2 = HashesEachShared4D(ref Unsafe.Add(ref offsets, Stride * 2), seed, first, cy, cz, cw);
        h3 = HashesEachShared4D(ref Unsafe.Add(ref offsets, Stride * 3), seed, first, cy, cz, cw);
        double value = AddInOrder(0.0, TermBlock4D(ref constants, x, y, z, w, h0));
        value = AddInOrder(value, TermBlock4D(ref Unsafe.Add(ref constants, Stride), x, y, z, w, h1));
        value = AddInOrder(value, TermBlock4D(ref Unsafe.Add(ref constants, Stride * 2), x, y, z, w, h2));
        return AddInOrder(value, TermBlock4D(ref Unsafe.Add(ref constants, Stride * 3), x, y, z, w, h3));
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
            slot.H0 = NarrowUInt32(h0);
            slot.H1 = NarrowUInt32(h1);
            slot.H2 = NarrowUInt32(h2);
            slot.H3 = NarrowUInt32(h3);
            Volatile.Write(ref slot.Version, Written(version, list));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> WidenUInt32(Vector128<uint> values)
    {
        return Avx2.IsSupported
            ? Avx2.ConvertToVector256Int64(values).AsUInt64()
            : Vector256.Create(Vector128.WidenLower(values), Vector128.WidenUpper(values));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> NarrowUInt32(Vector256<ulong> values)
    {
        return Avx2.IsSupported
            ? Avx2.PermuteVar8x32(values.AsUInt32(), Vector256.Create(0u, 2u, 4u, 6u, 0u, 0u, 0u, 0u)).GetLower()
            : Vector128.Create(
                unchecked((uint)values.ToScalar()),
                unchecked((uint)values.GetElement(1)),
                unchecked((uint)values.GetElement(2)),
                unchecked((uint)values.GetElement(3)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double SumCorner4D(int corner, long seed, double dx0, double dy0, double dz0, double dw0, Vector256<ulong> words)
    {
        // Corner lists hold all 21 lattice points within squared distance 2 of the corner, padded to 6 blocks of 4.
        int start = corner * CornerBlocks4D * Components4D * BlockLanes;
        ref double constants = ref Unsafe.Add(ref MemoryMarshal.GetReference(CornerConstants4D), start);
        ref sbyte offsets = ref Unsafe.Add(ref MemoryMarshal.GetReference(CornerOffsets4D), start);
        var x = Vector256.Create(dx0);
        var y = Vector256.Create(dy0);
        var z = Vector256.Create(dz0);
        var w = Vector256.Create(dw0);
        double value = 0.0;
        if (Avx2.IsSupported)
        {
            Vector256<ulong> wx = Avx2.Permute4x64(words, 0x00);
            Vector256<ulong> wy = Avx2.Permute4x64(words, 0x55);
            Vector256<ulong> wz = Avx2.Permute4x64(words, 0xAA);
            Vector256<ulong> ww = Avx2.Permute4x64(words, 0xFF);
            const int PairStride = Components4D * BlockLanes * 2;
            Vector256<double> t0 = Pair4D(ref constants, ref offsets, seed, x, y, z, w, wx, wy, wz, ww, out Vector256<double> t1);
            Vector256<double> t2 = Pair4D(ref Unsafe.Add(ref constants, PairStride), ref Unsafe.Add(ref offsets, PairStride), seed, x, y, z, w, wx, wy, wz, ww, out Vector256<double> t3);
            Vector256<double> t4 = Pair4D(ref Unsafe.Add(ref constants, PairStride * 2), ref Unsafe.Add(ref offsets, PairStride * 2), seed, x, y, z, w, wx, wy, wz, ww, out Vector256<double> t5);
            value = AddInOrder(value, t0);
            value = AddInOrder(value, t1);
            value = AddInOrder(value, t2);
            value = AddInOrder(value, t3);
            value = AddInOrder(value, t4);
            return AddInOrder(value, t5);
        }

        uint cx = unchecked((uint)words.ToScalar());
        uint cy = unchecked((uint)words.GetElement(1));
        uint cz = unchecked((uint)words.GetElement(2));
        uint cw = unchecked((uint)words.GetElement(3));
        for (int block = 0; block < CornerBlocks4D; block++)
        {
            int offset = block * Components4D * BlockLanes;
            value = AddInOrder(
                value,
                TermBlock4D(
                    ref Unsafe.Add(ref constants, offset),
                    x,
                    y,
                    z,
                    w,
                    HashesEach4D(ref Unsafe.Add(ref offsets, offset), seed, cx, cy, cz, cw)));
        }

        return value;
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
        Vector256<ulong> last0 = Multiply(a0);
        Vector256<ulong> last1 = Multiply(a1);
        second = b1 ^ (last1 >>> 32) ^ last1;
        return b0 ^ (last0 >>> 32) ^ last0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TurnPair(
        ref Vector256<ulong> a0,
        ref Vector256<ulong> b0,
        ref Vector256<ulong> a1,
        ref Vector256<ulong> b1,
        Vector256<ulong> word)
    {
        Turn(ref a0, ref b0, word);
        Turn(ref a1, ref b1, word);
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
    private static Vector256<ulong> HashesEach4D(ref sbyte offsets, long seed, uint x, uint y, uint z, uint w)
    {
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
        Turn(ref a0, ref b0, unchecked((uint)(z + Unsafe.Add(ref offsets, BlockLanes * 2))));
        Turn(ref a1, ref b1, unchecked((uint)(z + Unsafe.Add(ref offsets, (BlockLanes * 2) + 1))));
        Turn(ref a2, ref b2, unchecked((uint)(z + Unsafe.Add(ref offsets, (BlockLanes * 2) + 2))));
        Turn(ref a3, ref b3, unchecked((uint)(z + Unsafe.Add(ref offsets, (BlockLanes * 2) + 3))));
        Turn(ref a0, ref b0, unchecked((uint)(w + Unsafe.Add(ref offsets, BlockLanes * 3))));
        Turn(ref a1, ref b1, unchecked((uint)(w + Unsafe.Add(ref offsets, (BlockLanes * 3) + 1))));
        Turn(ref a2, ref b2, unchecked((uint)(w + Unsafe.Add(ref offsets, (BlockLanes * 3) + 2))));
        Turn(ref a3, ref b3, unchecked((uint)(w + Unsafe.Add(ref offsets, (BlockLanes * 3) + 3))));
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
    private static Vector256<ulong> Pick4D(int block, Vector256<ulong> first)
    {
        var picks = Vector128.CreateScalarUnsafe(Unsafe.Add(ref MemoryMarshal.GetReference(ListPicks4D), block));
        return Avx2.PermuteVar8x32(first.AsUInt32(), Avx2.ConvertToVector256Int32(picks.AsByte()).AsUInt32()).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong FirstProductScalar(uint x)
    {
        return (ulong)(HashStartA ^ x) * HashMultiplier;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> PairHashed4D(
        int block,
        ref double constants,
        ref sbyte offsets,
        long seed,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        Vector256<ulong> first,
        Vector256<ulong> wy,
        Vector256<ulong> wz,
        Vector256<ulong> ww,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1,
        out Vector256<double> second)
    {
        // Shares round 1 (x) via FirstProducts/ListPicks4D and overlaps block 0's distance/attention setup with the hash rounds.
        const int Stride = Components4D * BlockLanes;
        Vector256<ulong> p0 = Pick4D(block, first);
        Vector256<ulong> p1 = Pick4D(block + 1, first);
        var startB = Vector256.Create((ulong)HashStartB);
        Vector256<ulong> a0 = startB ^ (wy + OffsetsOfAxis(ref offsets, BlockLanes)) ^ (p0 >>> 32);
        Vector256<ulong> b0 = p0;
        Vector256<ulong> a1 = startB ^ (wy + OffsetsOfAxis(ref offsets, Stride + BlockLanes)) ^ (p1 >>> 32);
        Vector256<ulong> b1 = p1;
        Turn(ref a0, ref b0, wz + OffsetsOfAxis(ref offsets, BlockLanes * 2));
        Turn(ref a1, ref b1, wz + OffsetsOfAxis(ref offsets, Stride + (BlockLanes * 2)));
        Turn(ref a0, ref b0, ww + OffsetsOfAxis(ref offsets, BlockLanes * 3));
        Turn(ref a1, ref b1, ww + OffsetsOfAxis(ref offsets, Stride + (BlockLanes * 3)));
        Vector256<double> dx0 = x + Vector256.LoadUnsafe(ref constants);
        Vector256<double> dy0 = y + Vector256.LoadUnsafe(ref constants, BlockLanes);
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashBeforeSeed1));
        Vector256<double> dz0 = z + Vector256.LoadUnsafe(ref constants, BlockLanes * 2);
        Vector256<double> dw0 = w + Vector256.LoadUnsafe(ref constants, BlockLanes * 3);
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashBeforeSeed2));
        Vector256<double> at0 = Vector256.Create(SupportRadiusSquared) - (dx0 * dx0) - (dy0 * dy0) - (dz0 * dz0) - (dw0 * dw0);
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed1 ^ unchecked((uint)seed)));
        var high = Vector256.Create(unchecked((ulong)seed) >> 32);
        b0 ^= high;
        b1 ^= high;
        var in0 = Vector256.GreaterThan(at0, Vector256<double>.Zero);
        at0 *= at0;
        at0 *= at0;
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed2));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed3));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed4));
        TurnPair(ref a0, ref b0, ref a1, ref b1, Vector256.Create((ulong)HashAfterSeed5));
        Vector256<ulong> last0 = Multiply(a0);
        Vector256<ulong> last1 = Multiply(a1);
        h0 = b0 ^ (last0 >>> 32) ^ last0;
        h1 = b1 ^ (last1 >>> 32) ^ last1;
        Vector256<double> firstTerm = TermsFromPrepared4D(dx0, dy0, dz0, dw0, at0, in0, h0);
        second = TermBlock4D(ref Unsafe.Add(ref constants, Stride), x, y, z, w, h1);
        return firstTerm;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> HashesEachShared4D(
        ref sbyte offsets,
        long seed,
        ReadOnlySpan<ulong> first,
        uint y,
        uint z,
        uint w)
    {
        ulong p0 = first[offsets + 1];
        ulong p1 = first[Unsafe.Add(ref offsets, 1) + 1];
        ulong p2 = first[Unsafe.Add(ref offsets, 2) + 1];
        ulong p3 = first[Unsafe.Add(ref offsets, 3) + 1];
        uint a0 = HashStartB ^ unchecked((uint)(y + Unsafe.Add(ref offsets, BlockLanes))) ^ (uint)(p0 >> 32);
        uint a1 = HashStartB ^ unchecked((uint)(y + Unsafe.Add(ref offsets, BlockLanes + 1))) ^ (uint)(p1 >> 32);
        uint a2 = HashStartB ^ unchecked((uint)(y + Unsafe.Add(ref offsets, BlockLanes + 2))) ^ (uint)(p2 >> 32);
        uint a3 = HashStartB ^ unchecked((uint)(y + Unsafe.Add(ref offsets, BlockLanes + 3))) ^ (uint)(p3 >> 32);
        uint b0 = unchecked((uint)p0);
        uint b1 = unchecked((uint)p1);
        uint b2 = unchecked((uint)p2);
        uint b3 = unchecked((uint)p3);
        Turn(ref a0, ref b0, unchecked((uint)(z + Unsafe.Add(ref offsets, BlockLanes * 2))));
        Turn(ref a1, ref b1, unchecked((uint)(z + Unsafe.Add(ref offsets, (BlockLanes * 2) + 1))));
        Turn(ref a2, ref b2, unchecked((uint)(z + Unsafe.Add(ref offsets, (BlockLanes * 2) + 2))));
        Turn(ref a3, ref b3, unchecked((uint)(z + Unsafe.Add(ref offsets, (BlockLanes * 2) + 3))));
        Turn(ref a0, ref b0, unchecked((uint)(w + Unsafe.Add(ref offsets, BlockLanes * 3))));
        Turn(ref a1, ref b1, unchecked((uint)(w + Unsafe.Add(ref offsets, (BlockLanes * 3) + 1))));
        Turn(ref a2, ref b2, unchecked((uint)(w + Unsafe.Add(ref offsets, (BlockLanes * 3) + 2))));
        Turn(ref a3, ref b3, unchecked((uint)(w + Unsafe.Add(ref offsets, (BlockLanes * 3) + 3))));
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
        Vector256<double> gx = (one ^ (other & Vector256.Equals(axis, Vector256<ulong>.Zero)) ^ ((hashes << 35) & sign)).AsDouble();
        Vector256<double> gy = (one ^ (other & Vector256.Equals(axis, Vector256<ulong>.One)) ^ ((hashes << 34) & sign)).AsDouble();
        Vector256<double> gz = (one ^ (other & Vector256.Equals(axis, Vector256.Create(2UL))) ^ ((hashes << 33) & sign)).AsDouble();
        Vector256<double> gw = (one ^ (other & Vector256.Equals(axis, Vector256.Create(3UL))) ^ ((hashes << 32) & sign)).AsDouble();
        return inReach & (attn4 * ((gx * dx) + (gy * dy) + (gz * dz) + (gw * dw)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double AddInOrder(double value, Vector256<double> terms)
    {
        // One lane after another: the order of the sum is part of the noise.
        Vector128<double> low = terms.GetLower();
        Vector128<double> high = terms.GetUpper();
        value += low.ToScalar();
        value += low.GetElement(1);
        value += high.ToScalar();
        return value + high.GetElement(1);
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

        /// <summary>The floors of the skewed coordinates, their bits.</summary>
        public Vector128<ulong> Cell;

        /// <summary>The x components of the gradients of the list's four entries.</summary>
        public Vector128<float> GradientsX;

        /// <summary>The y components.</summary>
        public Vector128<float> GradientsY;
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
    private static int CellIndex(double floor)
    {
        // Through long, an index that does not fit in an integer wraps, as FastFloor's does. ZeroInRange relies on that.
        return unchecked((int)double.ConvertToIntegerNative<long>(floor));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Pair(int low, int high)
    {
        return (uint)low | ((ulong)(uint)high << 32);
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
        private Slot2D first;
    }

    [InlineArray(1 << SlotBits3D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Slots3D
    {
        private Slot<Memory3D> first;
    }

    /// <summary>One slot of the 4D memory: the 16 ready 32-bit hash words of one cell's one list.</summary>
    /// <remarks>
    /// The version holds the list's number plus 1 in bits 1 to 16 (and bit 0 while writing), matching <see cref="Slot2D"/>.
    /// Padded to one 128-byte cache line so slots never share a cache line on x86 or Apple Silicon.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    private struct Slot4D
    {
        public long Version;
        public long Seed;
        public ulong Low;
        public ulong High;
        public Vector128<uint> H0;
        public Vector128<uint> H1;
        public Vector128<uint> H2;
        public Vector128<uint> H3;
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
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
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

        /// <summary>Second (still 128-byte aligned after Cells2D), so that each 4D slot is one cache line.</summary>
        public Slots4D Cells4D;

        public Notes2D Asked2D;
        public Notes3D Asked3D;
        public Notes4D Asked4D;
        public Slots3D Cells3D;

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
