using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public sealed partial class OpenSimplexNoise
{
    // The single call, one for 2D, 3D and 4D, and the memory of cells it keeps. A point's axes lie in the lanes of one
    // vector. Its value is the sum of the terms of one list of lattice points, or in a corner zone of all of them.
    //
    // A slot of the memory holds the ready gradients of one cell's one list, as floats, after its header:
    // [(((block * T.Axes) + axis) * 4) + lane]. A region is 64 slots for 2D, 16 for 3D, 8 for 4D, and after them one
    // note for each slot, in the same order. No value depends on any of these sizes.
    //
    // A slot's version holds the list's number plus 1 in bits 1 to 16, so a slot never written matches no list, and a
    // count of writes above them; its bit 0 is set while the slot is being written. A reader takes what it read only if
    // the version was that of its list both times; a writer takes a slot only at the version it read. So a thread never
    // uses a half-written slot and never waits for another.

    private const int Slots2D = 64;
    private const int Slots3D = 16;
    private const int Slots4D = 8;

    // A header of 32 bytes and the gradients, filled up to a multiple of 64 bytes.
    private const int SlotBytes2D = 64;
    private const int SlotBytes3D = 128;
    private const int SlotBytes4D = 320;

    private const int Start3D = Slots2D * SlotBytes2D;
    private const int Start4D = Start3D + (Slots3D * SlotBytes3D);
    private const int NotesStart = Start4D + (Slots4D * SlotBytes4D);

    /// <summary>The bytes of a region, a whole number of cache lines.</summary>
    private const int RegionSize = (NotesStart + ((Slots2D + Slots3D + Slots4D) * sizeof(uint)) + CacheLine - 1) & -CacheLine;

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

    /// <summary>The bit of each of a vector's four lanes.</summary>
    private const uint EveryLane = 0xFu;

    /// <summary>The blend that takes the fourth lane from the second vector.</summary>
    private const byte FourthLane = 0b1000;

    private static double Noise(long seed, double x, double y)
    {
        return Single<Two>(seed, x, y, 0.0, 0.0);
    }

    private static double Noise(long seed, double x, double y, double z)
    {
        return Single<Three>(seed, x, y, z, 0.0);
    }

    private static double Noise(long seed, double x, double y, double z, double w)
    {
        return Single<Four>(seed, x, y, z, w);
    }

    private static unsafe double Single<T>(long seed, double x, double y, double z, double w)
        where T : struct, IDimension
    {
        Vector256<double> point = T.Axes == 2 ? Vector128.Create(x, y).ToVector256() : Vector256.Create(x, y, z, w);
        Vector256<double> skewed = Skewed<T>(point, x, y, z, w);
        var floors = Vector256.Floor(skewed);
        var sizes = Vector256.Abs(floors);
        Vector128<double> pair = sizes.GetLower() + sizes.GetUpper();
        if (!(pair.ToScalar() + pair.GetElement(1) < IndexLimit))
        {
            CheckIndices(floors);
        }

        // Whole numbers, so the order in which they are added up changes nothing.
        pair = floors.GetLower() + floors.GetUpper();
        double total = pair.ToScalar() + pair.GetElement(1);
        Vector256<double> origin = point - (floors + Vector256.Create(total * T.Squish));
        Vector256<double> fractions = skewed - floors;
        Vector256<ulong> words = (floors + Vector256.Create(IndexInLowBits)).AsUInt64();

        // A fraction of 0 counts as beside, so the lanes without an axis don't keep a point out of a corner zone.
        uint beside = Vector256.GreaterThan(Vector256.Abs(fractions - Vector256.Create(0.5)), Vector256.Create(CornerZone3D)).ExtractMostSignificantBits();
        if (beside == EveryLane)
        {
            return Scaled<T>(Corner<T>(seed, words, origin));
        }

        int list = ListFor<T>(fractions);
        Vector128<uint> cell = CellOf(words);
        int number = SlotNumber<T>(cell, list, seed);
        byte* region = Here();
        var slot = (SlotHeader*)(region + SlotStart<T>(number));
        long version = Volatile.Read(ref slot->Version);
        if ((((version & TagBits) ^ Tag(list)) | (slot->Seed ^ seed)) == 0 && slot->Cell == cell)
        {
            // Added up straight from the slot, and thrown away if the slot was written meanwhile.
            double kept = Cached<T>(list, (float*)(slot + 1), origin);
            Volatile.ReadBarrier();
            if (Volatile.Read(ref slot->Version) == version)
            {
                return Scaled<T>(kept);
            }
        }

        uint* note = (uint*)(region + NotesStart) + NoteNumber<T>(number);
        return Scaled<T>(SumHashed<T>(list, seed, words, origin, slot, note));
    }

    /// <summary>The point in lattice coordinates. The lanes of axes that the dimension doesn't have are 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Skewed<T>(Vector256<double> point, double x, double y, double z, double w)
        where T : struct, IDimension
    {
        double sum = x + y;
        if (T.Axes >= 3)
        {
            sum += z;
        }

        if (T.Axes == 4)
        {
            sum += w;
        }

        Vector256<double> skewed = point + Vector256.Create(sum * T.Stretch);
        if (T.Axes < 4)
        {
            skewed &= Vector256.Create(-1L, -1L, T.Axes == 3 ? -1L : 0L, 0L).AsDouble();
        }

        return skewed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Scaled<T>(double value)
        where T : struct, IDimension
    {
        if (T.Axes < 4)
        {
            return value == 0.0 ? 0.0 : value * T.Norm;
        }

        // UGG override: UGG3104, UGG7001
        // Why: Every value is promised to lie between -1 and 1, and the sum can pass that by a few percent at rare points.
        return value == 0.0 ? 0.0 : Math.Clamp(value * T.Norm, -1.0, 1.0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckIndices(Vector256<double> floors)
    {
        // The cell's indices and their sum have to be 32-bit numbers. NaN and the infinities fail the comparisons too.
        double sum = floors.GetElement(0) + floors.GetElement(1) + floors.GetElement(2) + floors.GetElement(3);
        if (!(Vector256.GreaterThanOrEqualAll(floors, Vector256.Create((double)int.MinValue))
            && Vector256.LessThanOrEqualAll(floors, Vector256.Create((double)int.MaxValue))
            && sum >= int.MinValue && sum <= int.MaxValue))
        {
            ThrowOutOfRange();
        }
    }

    [DoesNotReturn]
    private static void ThrowOutOfRange()
    {
        // The documented exception type, which the published dense lookup implementation also produced.
#pragma warning disable CA2201
        throw new IndexOutOfRangeException();
#pragma warning restore CA2201
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int ListFor<T>(Vector256<double> fractions)
        where T : struct, IDimension
    {
        if (T.Axes == 2)
        {
            return ListFor2D(fractions.GetLower());
        }

        Vector128<double> low = fractions.GetLower();
        Vector128<double> high = fractions.GetUpper();
        double q;
        if (T.Axes == 3)
        {
            q = low.ToScalar() + low.GetElement(1) + high.ToScalar();
        }
        else
        {
            Vector128<double> pair = low + high;
            q = pair.ToScalar() + pair.GetElement(1);
        }

        double m = Math.Floor(q);
        double last = m + 1.0 - q;
        if (T.Axes == 3)
        {
            // last is the fourth of the numbers that are compared.
            fractions = Avx.IsSupported ? Avx.Blend(fractions, Vector256.Create(last), FourthLane) : fractions.WithElement(3, last);
        }

        // m is 0 to 3, so the processor's own conversion is exact.
        int key = (int)Comparisons<T>(fractions, last) | (double.ConvertToIntegerNative<int>(m) << (T.Axes == 3 ? 6 : 10));
        return Lattice<T>.ListOf[key];
    }

    /// <summary>The bits of a list's key that compare the fractions with each other and, in 4D, with last.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Comparisons<T>(Vector256<double> fractions, double last)
        where T : struct, IDimension
    {
        uint mask;
        if (Avx2.IsSupported)
        {
            mask = Vector256.GreaterThan(fractions, Avx2.Permute4x64(fractions, 0x39)).ExtractMostSignificantBits()
                | ((Vector256.GreaterThan(fractions, Avx2.Permute4x64(fractions, 0x4E)).ExtractMostSignificantBits() & 3) << 4);
            if (T.Axes == 4)
            {
                mask |= Vector256.GreaterThan(fractions, Vector256.Create(last)).ExtractMostSignificantBits() << 6;
            }
        }
        else
        {
            double f0 = fractions.GetElement(0);
            double f1 = fractions.GetElement(1);
            double f2 = fractions.GetElement(2);
            double f3 = fractions.GetElement(3);
            mask = (f0 > f1 ? 1u : 0u)
                | (f1 > f2 ? 2u : 0u)
                | (f2 > f3 ? 4u : 0u)
                | (f3 > f0 ? 8u : 0u)
                | (f0 > f2 ? 16u : 0u)
                | (f1 > f3 ? 32u : 0u);
            if (T.Axes == 4)
            {
                mask |= (f0 > last ? 64u : 0u)
                    | (f1 > last ? 128u : 0u)
                    | (f2 > last ? 256u : 0u)
                    | (f3 > last ? 512u : 0u);
            }
        }

        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ListFor2D(Vector128<double> f)
    {
        // A point has the three corners of its triangle in reach and at most one more, the corner across its nearest
        // edge. Which edge that is differs from point to point, so nothing branches on it. Twice one fraction plus the
        // other, below 1, is near an edge beside the point's corner; above 2, near one across the cell; the lower of the
        // two says which side.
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

    /// <summary>The low halves of the four words: the cell's indices.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> CellOf(Vector256<ulong> words)
    {
        return Avx2.IsSupported
            ? Avx2.PermuteVar8x32(words.AsUInt32(), Vector256.Create(0u, 2u, 4u, 6u, 0u, 2u, 4u, 6u)).GetLower()
            : Vector128.Narrow(words.GetLower(), words.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SlotNumber<T>(Vector128<uint> cell, int list, long seed)
        where T : struct, IDimension
    {
        // A step along one axis or to another list gives another slot.
        uint mixed = cell.ToScalar() + (3u * cell.GetElement(1));
        if (T.Axes >= 3)
        {
            mixed += 7u * cell.GetElement(2);
        }

        if (T.Axes == 4)
        {
            mixed += 11u * cell.GetElement(3);
        }

        int count = T.Axes == 2 ? Slots2D : T.Axes == 3 ? Slots3D : Slots4D;
        return (int)(unchecked((mixed * 5u) + (uint)list + Folded(seed)) & (uint)(count - 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint NoteValue(Vector128<uint> cell, int list, long seed)
    {
        // The cell's lanes without an axis are 0.
        return (cell.ToScalar()
            ^ BitOperations.RotateLeft(cell.GetElement(1), 5)
            ^ BitOperations.RotateLeft(cell.GetElement(2), 11)
            ^ BitOperations.RotateLeft(cell.GetElement(3), 17)
            ^ ((uint)list << 23)
            ^ Folded(seed)) | 1u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Folded(long seed)
    {
        return unchecked((uint)seed ^ (uint)(seed >> 32));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SlotStart<T>(int number)
        where T : struct, IDimension
    {
        if (T.Axes == 2)
        {
            return number * SlotBytes2D;
        }

        return T.Axes == 3 ? Start3D + (number * SlotBytes3D) : Start4D + (number * SlotBytes4D);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NoteNumber<T>(int number)
        where T : struct, IDimension
    {
        if (T.Axes == 2)
        {
            return number;
        }

        return T.Axes == 3 ? Slots2D + number : Slots2D + Slots3D + number;
    }

    /// <summary>The sum of a list whose gradients the slot holds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe double Cached<T>(int list, float* gradients, Vector256<double> origin)
        where T : struct, IDimension
    {
        int width = T.Axes * Vector256<double>.Count;
        double* constants = Lattice<T>.ListConstants + (list * T.ListBlocks * width);
        var x = Vector256.Shuffle(origin, Vector256.Create(0L));
        var y = Vector256.Shuffle(origin, Vector256.Create(1L));
        var z = Vector256.Shuffle(origin, Vector256.Create(2L));
        var w = Vector256.Shuffle(origin, Vector256.Create(3L));
        double value = InOrder(CachedTerms<T>(constants, gradients, x, y, z, w));
        if (T.ListBlocks >= 2)
        {
            value = AddInOrder(value, CachedTerms<T>(constants + width, gradients + width, x, y, z, w));
        }

        if (T.ListBlocks == 4)
        {
            value = AddInOrder(value, CachedTerms<T>(constants + (2 * width), gradients + (2 * width), x, y, z, w));
            value = AddInOrder(value, CachedTerms<T>(constants + (3 * width), gradients + (3 * width), x, y, z, w));
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<double> CachedTerms<T>(
        double* constants, float* gradients, Vector256<double> x, Vector256<double> y, Vector256<double> z, Vector256<double> w)
        where T : struct, IDimension
    {
        int lanes = Vector256<double>.Count;
        Distances<T>(constants, lanes, x, y, z, w, out Vector256<double> dx, out Vector256<double> dy, out Vector256<double> dz, out Vector256<double> dw, out Vector256<double> weight);
        Vector256<double> gz = T.Axes >= 3 ? Widen(gradients + (2 * lanes)) : default;
        Vector256<double> gw = T.Axes == 4 ? Widen(gradients + (3 * lanes)) : default;
        return TermsOf<T>(dx, dy, dz, dw, weight, Widen(gradients), Widen(gradients + lanes), gz, gw);
    }

    /// <summary>
    /// What of four lattice points' terms does not depend on their gradients: the distances and the attenuation's fourth
    /// power, 0 out of reach.
    /// </summary>
    /// <remarks>The points' constants along x are at constants; each further axis is a stride on.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Distances<T>(
        double* constants,
        int stride,
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        out Vector256<double> dx,
        out Vector256<double> dy,
        out Vector256<double> dz,
        out Vector256<double> dw,
        out Vector256<double> weight)
        where T : struct, IDimension
    {
        dx = x + Vector256.Load(constants);
        dy = y + Vector256.Load(constants + stride);
        dz = default;
        dw = default;
        Vector256<double> attenuation = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy);
        if (T.Axes >= 3)
        {
            dz = z + Vector256.Load(constants + (2 * stride));
            attenuation -= dz * dz;
        }

        if (T.Axes == 4)
        {
            dw = w + Vector256.Load(constants + (3 * stride));
            attenuation -= dw * dw;
        }

        weight = Vector256.MaxNative(attenuation, Vector256<double>.Zero);
        weight *= weight;
        weight *= weight;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> TermsOf<T>(
        Vector256<double> dx,
        Vector256<double> dy,
        Vector256<double> dz,
        Vector256<double> dw,
        Vector256<double> weight,
        Vector256<double> gx,
        Vector256<double> gy,
        Vector256<double> gz,
        Vector256<double> gw)
        where T : struct, IDimension
    {
        Vector256<double> dot = (gx * dx) + (gy * dy);
        if (T.Axes >= 3)
        {
            dot += gz * dz;
        }

        if (T.Axes == 4)
        {
            dot += gw * dw;
        }

        return weight * dot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> HashedTerms<T>(
        Vector256<ulong> hashes, Vector256<double> dx, Vector256<double> dy, Vector256<double> dz, Vector256<double> dw, Vector256<double> weight)
        where T : struct, IDimension
    {
        GradientsOf<T>(hashes, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz, out Vector256<double> gw);
        return TermsOf<T>(dx, dy, dz, dw, weight, gx, gy, gz, gw);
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
    private static unsafe Vector256<double> Widen(float* numbers)
    {
        var four = Vector128.Load(numbers);
        return Avx.IsSupported
            ? Avx.ConvertToVector256Double(four)
            : Vector256.Create(Vector128.WidenLower(four), Vector128.WidenUpper(four));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Narrow(Vector256<double> numbers, float* destination)
    {
        Vector128<float> four = Avx.IsSupported
            ? Avx.ConvertToVector128Single(numbers)
            : Vector128.Narrow(numbers.GetLower(), numbers.GetUpper());
        four.Store(destination);
    }

    /// <summary>
    /// The sum of a list with its points hashed. A list that is asked for the second time is put into the slot; the
    /// first time only notes it: most of scattered points are the only one in their cell.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe double SumHashed<T>(
        int list, long seed, Vector256<ulong> words, Vector256<double> origin, SlotHeader* slot, uint* note)
        where T : struct, IDimension
    {
        int lanes = Vector256<double>.Count;
        int width = T.Axes * lanes;
        double* constants = Lattice<T>.ListConstants + (list * T.ListBlocks * width);
        var x = Vector256.Shuffle(origin, Vector256.Create(0L));
        var y = Vector256.Shuffle(origin, Vector256.Create(1L));
        var z = Vector256.Shuffle(origin, Vector256.Create(2L));
        var w = Vector256.Shuffle(origin, Vector256.Create(3L));

        // The distances first: they don't wait for the hashes, so the processor does both at once.
        Vector256<double> dx1 = default, dy1 = default, dz1 = default, dw1 = default, weight1 = default;
        Vector256<double> dx2 = default, dy2 = default, dz2 = default, dw2 = default, weight2 = default;
        Vector256<double> dx3 = default, dy3 = default, dz3 = default, dw3 = default, weight3 = default;
        Distances<T>(constants, lanes, x, y, z, w, out Vector256<double> dx0, out Vector256<double> dy0, out Vector256<double> dz0, out Vector256<double> dw0, out Vector256<double> weight0);
        if (T.ListBlocks >= 2)
        {
            Distances<T>(constants + width, lanes, x, y, z, w, out dx1, out dy1, out dz1, out dw1, out weight1);
        }

        if (T.ListBlocks == 4)
        {
            Distances<T>(constants + (2 * width), lanes, x, y, z, w, out dx2, out dy2, out dz2, out dw2, out weight2);
            Distances<T>(constants + (3 * width), lanes, x, y, z, w, out dx3, out dy3, out dz3, out dw3, out weight3);
        }

        HashList<T>(seed, words, Lattice<T>.ListOffsets + (list * T.ListBlocks * width), out Vector256<ulong> h0, out Vector256<ulong> h1, out Vector256<ulong> h2, out Vector256<ulong> h3);
        double value = InOrder(HashedTerms<T>(h0, dx0, dy0, dz0, dw0, weight0));
        if (T.ListBlocks >= 2)
        {
            value = AddInOrder(value, HashedTerms<T>(h1, dx1, dy1, dz1, dw1, weight1));
        }

        if (T.ListBlocks == 4)
        {
            value = AddInOrder(value, HashedTerms<T>(h2, dx2, dy2, dz2, dw2, weight2));
            value = AddInOrder(value, HashedTerms<T>(h3, dx3, dy3, dz3, dw3, weight3));
        }

        // A thread may overwrite another's note, or two lists may give one number; that costs or saves only time.
        Vector128<uint> cell = CellOf(words);
        uint noted = NoteValue(cell, list, seed);
        if (*note == noted)
        {
            Keep<T>(slot, list, seed, cell, h0, h1, h2, h3);
        }
        else
        {
            *note = noted;
        }

        return value;
    }

    /// <summary>The hashes of a list's blocks, all at once; those beyond the list's blocks are not used.</summary>
    /// <remarks>The list's offsets are [(((block * T.Axes) + axis) * 4) + lane].</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void HashList<T>(
        long seed,
        Vector256<ulong> words,
        sbyte* offsets,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1,
        out Vector256<ulong> h2,
        out Vector256<ulong> h3)
        where T : struct, IDimension
    {
        var x = Vector256.Shuffle(words, Vector256.Create(0UL));
        var y = Vector256.Shuffle(words, Vector256.Create(1UL));
        var z = Vector256.Shuffle(words, Vector256.Create(2UL));
        var w = Vector256.Shuffle(words, Vector256.Create(3UL));
        int lanes = Vector256<ulong>.Count;
        int width = T.Axes * lanes;
        if (!Avx2.IsSupported)
        {
            HashListEach<T>(seed, x, y, z, w, offsets, out h0, out h1, out h2, out h3);
            return;
        }

        var start = Vector256.Create((ulong)HashStartA);
        Vector256<ulong> a = (x + OffsetWords(offsets)) ^ start;
        Vector256<ulong> b = T.ListBlocks >= 2 ? (x + OffsetWords(offsets + width)) ^ start : default;
        Vector256<ulong> c = T.ListBlocks == 4 ? (x + OffsetWords(offsets + (2 * width))) ^ start : default;
        Vector256<ulong> d = T.ListBlocks == 4 ? (x + OffsetWords(offsets + (3 * width))) ^ start : default;
        var b0 = Vector256.Create((ulong)HashStartB);
        Vector256<ulong> b1 = b0;
        Vector256<ulong> b2 = b0;
        Vector256<ulong> b3 = b0;
        StepAxis<T>(y, offsets + lanes, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3);
        if (T.Axes >= 3)
        {
            StepAxis<T>(z, offsets + (2 * lanes), ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3);
        }

        if (T.Axes == 4)
        {
            StepAxis<T>(w, offsets + (3 * lanes), ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3);
        }

        HashFinish(T.ListBlocks, seed, ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3);
        h0 = a;
        h1 = b;
        h2 = c;
        h3 = d;
    }

    /// <summary>HashList without AVX2, one block after another.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void HashListEach<T>(
        long seed,
        Vector256<ulong> x,
        Vector256<ulong> y,
        Vector256<ulong> z,
        Vector256<ulong> w,
        sbyte* offsets,
        out Vector256<ulong> h0,
        out Vector256<ulong> h1,
        out Vector256<ulong> h2,
        out Vector256<ulong> h3)
        where T : struct, IDimension
    {
        int width = T.Axes * Vector256<ulong>.Count;
        h0 = HashBlock<T>(seed, x, y, z, w, offsets);
        h1 = T.ListBlocks >= 2 ? HashBlock<T>(seed, x, y, z, w, offsets + width) : default;
        h2 = T.ListBlocks == 4 ? HashBlock<T>(seed, x, y, z, w, offsets + (2 * width)) : default;
        h3 = T.ListBlocks == 4 ? HashBlock<T>(seed, x, y, z, w, offsets + (3 * width)) : default;
    }

    /// <summary>The round of one further axis for all blocks of a list.</summary>
    /// <remarks>The offsets are the first block's four along the axis.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StepAxis<T>(
        Vector256<ulong> cell,
        sbyte* offsets,
        ref Vector256<ulong> a,
        ref Vector256<ulong> b,
        ref Vector256<ulong> c,
        ref Vector256<ulong> d,
        ref Vector256<ulong> b0,
        ref Vector256<ulong> b1,
        ref Vector256<ulong> b2,
        ref Vector256<ulong> b3)
        where T : struct, IDimension
    {
        int width = T.Axes * Vector256<ulong>.Count;
        HashStep(
            T.ListBlocks,
            ref a,
            ref b,
            ref c,
            ref d,
            ref b0,
            ref b1,
            ref b2,
            ref b3,
            cell + OffsetWords(offsets),
            T.ListBlocks >= 2 ? cell + OffsetWords(offsets + width) : default,
            T.ListBlocks == 4 ? cell + OffsetWords(offsets + (2 * width)) : default,
            T.ListBlocks == 4 ? cell + OffsetWords(offsets + (3 * width)) : default);
    }

    /// <summary>The hashes of one block's four lattice points without AVX2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<ulong> HashBlock<T>(
        long seed, Vector256<ulong> x, Vector256<ulong> y, Vector256<ulong> z, Vector256<ulong> w, sbyte* offsets)
        where T : struct, IDimension
    {
        int lanes = Vector256<ulong>.Count;
        if (T.Axes >= 3)
        {
            z += OffsetWords(offsets + (2 * lanes));
        }

        if (T.Axes == 4)
        {
            w += OffsetWords(offsets + (3 * lanes));
        }

        return HashEach<T>(seed, x + OffsetWords(offsets), y + OffsetWords(offsets + lanes), z, w);
    }

    /// <summary>Four offsets of a list, sign-extended to 64 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<ulong> OffsetWords(sbyte* offsets)
    {
        return Avx2.IsSupported
            ? Avx2.ConvertToVector256Int64(offsets).AsUInt64()
            : Vector256.Create(offsets[0], offsets[1], offsets[2], offsets[3]).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void Keep<T>(
        SlotHeader* slot, int list, long seed, Vector128<uint> cell, Vector256<ulong> h0, Vector256<ulong> h1, Vector256<ulong> h2, Vector256<ulong> h3)
        where T : struct, IDimension
    {
        // If another thread is writing the slot, what was found here is simply not kept.
        long version = Volatile.Read(ref slot->Version);
        if ((version & 1) == 0 && Interlocked.CompareExchange(ref slot->Version, version | 1, version) == version)
        {
            slot->Seed = seed;
            slot->Cell = cell;
            float* gradients = (float*)(slot + 1);
            int width = T.Axes * Vector256<double>.Count;
            KeepBlock<T>(h0, gradients);
            if (T.ListBlocks >= 2)
            {
                KeepBlock<T>(h1, gradients + width);
            }

            if (T.ListBlocks == 4)
            {
                KeepBlock<T>(h2, gradients + (2 * width));
                KeepBlock<T>(h3, gradients + (3 * width));
            }

            Volatile.Write(ref slot->Version, Written(version, list));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void KeepBlock<T>(Vector256<ulong> hashes, float* gradients)
        where T : struct, IDimension
    {
        int lanes = Vector256<double>.Count;
        GradientsOf<T>(hashes, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz, out Vector256<double> gw);
        Narrow(gx, gradients);
        Narrow(gy, gradients + lanes);
        if (T.Axes >= 3)
        {
            Narrow(gz, gradients + (2 * lanes));
        }

        if (T.Axes == 4)
        {
            Narrow(gw, gradients + (3 * lanes));
        }
    }

    /// <summary>
    /// The sum in a corner zone, right beside a lattice point, where rounding can bring any neighbour into reach: every
    /// lattice point of the cell, in their order. Such points are rare, and nothing of them is kept.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe double Corner<T>(long seed, Vector256<ulong> words, Vector256<double> origin)
        where T : struct, IDimension
    {
        const int Together = 16;
        int lanes = Vector256<ulong>.Count;
        ulong* input = stackalloc ulong[4 * Together];
        ulong* hashes = stackalloc ulong[Together];
        double* constants = Lattice<T>.PointConstants;
        ulong* offsets = (ulong*)Lattice<T>.PointOffsets;
        var x = Vector256.Shuffle(origin, Vector256.Create(0L));
        var y = Vector256.Shuffle(origin, Vector256.Create(1L));
        var z = Vector256.Shuffle(origin, Vector256.Create(2L));
        var w = Vector256.Shuffle(origin, Vector256.Create(3L));
        double value = 0.0;
        for (int first = 0; first < T.Points; first += Together)
        {
            for (int axis = 0; axis < T.Axes; axis++)
            {
                var index = Vector256.Create(words.GetElement(axis));
                for (int at = 0; at < Together; at += lanes)
                {
                    (index + Vector256.Load(offsets + (axis * T.Points) + first + at)).Store(input + (axis * Together) + at);
                }
            }

            HashSixteen<T>(seed, input, hashes);
            for (int at = 0; at < Together; at += lanes)
            {
                Distances<T>(constants + first + at, T.Points, x, y, z, w, out Vector256<double> dx, out Vector256<double> dy, out Vector256<double> dz, out Vector256<double> dw, out Vector256<double> weight);
                value = AddInOrder(value, HashedTerms<T>(Vector256.Load(hashes + at), dx, dy, dz, dw, weight));
            }
        }

        return value;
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
    private static unsafe byte* Here()
    {
        // The region of the calling thread. Every thread has its own stack, so the address of a local variable says which
        // thread this is, well enough: two threads that get one region, or a thread whose calls come from two depths
        // that are far apart, lose time and nothing else.
        byte local = 0;
        uint number = unchecked((uint)((nint)(&local) >> StackShift) * 0x9E3779B1u) >> (32 - RegionBits);
        return Block.Address + (number * RegionSize);
    }

    /// <summary>The start of a slot. Its gradients follow it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SlotHeader
    {
        public long Version;
        public long Seed;

        /// <summary>The cell's indices; 0 for an axis that the dimension doesn't have.</summary>
        public Vector128<uint> Cell;
    }

    /// <summary>The memory of all regions: one for the process, not on the managed heap.</summary>
    /// <remarks>
    /// It is in a type of its own, so that the noise's type has no initializer. It is taken at the first evaluation and
    /// is freed with this type.
    /// </remarks>
    private static class Block
    {
        public static readonly unsafe byte* Address = Allocate();

        private static unsafe byte* Allocate()
        {
            int size = RegionSize * RegionCount;
            nint start = RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(Block), size + CacheLine - 1);
            nint aligned = (start + CacheLine - 1) & -CacheLine;

            // All zeros is the empty memory.
            NativeMemory.Clear((void*)aligned, (nuint)size);

            // UGG override: UGG4002
            // Why: This memory is new, and this is where it gets its type.
            return (byte*)aligned;
        }
    }
}
