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

    /// <summary>A slot has a header of 32 bytes and its gradients, filled up to a multiple of 64 bytes.</summary>
    private const int SlotBytes2D = 64;
    private const int SlotBytes3D = 128;
    private const int SlotBytes4D = 320;

    private const int Start3D = Slots2D * SlotBytes2D;
    private const int Start4D = Start3D + (Slots3D * SlotBytes3D);
    private const int NotesStart = Start4D + (Slots4D * SlotBytes4D);

    /// <summary>The bytes of a region, a whole number of cache lines.</summary>
    private const int RegionSize = (NotesStart + ((Slots2D + Slots3D + Slots4D) * sizeof(uint)) + CacheLine - 1) & -CacheLine;

    /// <summary>The bits that number the regions. 64 regions: threads that run at once seldom meet in one.</summary>
    private const int RegionBits = 6;

    /// <summary>The regions of the memory, a power of two so that a region's number is made of bits.</summary>
    private const int RegionCount = 1 << RegionBits;

    /// <summary>The bits of a stack address that do not tell threads apart.</summary>
    /// <remarks>
    /// Half a megabyte: less than the distance between two threads' stacks, and far more than the depth of calls within
    /// one thread usually changes by.
    /// </remarks>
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

    private static unsafe double Single<T>(long seed, double x, double y, double z, double w)
        where T : struct, IDimension
    {
        Vector256<double> point = T.HasZ ? Vector256.Create(x, y, z, w) : Vector128.Create(x, y).ToVector256();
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
        uint beside = Vector256.GreaterThan(Vector256.Abs(fractions - Vector256.Create(0.5)), Vector256.Create(CornerZone)).ExtractMostSignificantBits();
        if (beside == EveryLane)
        {
            return Scaled<T>(Avx2.IsSupported ? Corner<T, Whole>(seed, words, origin) : Corner<T, Halves>(seed, words, origin));
        }

        int list = ListFor<T>(fractions);
        Vector128<uint> cell = CellOf(words);
        int number = SlotNumber<T>(cell, list, seed);
        byte* region = Here();
        var slot = At<SlotHeader>((nint)region + T.SlotsStart + (number * T.SlotBytes));
        long version = Volatile.Read(ref slot->Version);
        if ((((version & TagBits) ^ Tag(list)) | (slot->Seed ^ seed)) == 0 && slot->Cell == cell)
        {
            // Added up straight from the slot, and thrown away if the slot was written meanwhile.
            double kept = Cached<T>(list, At<float>((nint)(slot + 1)), origin);
            Volatile.ReadBarrier();
            if (Volatile.Read(ref slot->Version) == version)
            {
                return Scaled<T>(kept);
            }
        }

        uint* note = At<uint>((nint)region + NotesStart) + T.FirstNote + number;
        return Scaled<T>(Avx2.IsSupported
            ? SumHashed<T, Whole>(list, seed, words, origin, slot, note)
            : SumHashed<T, Halves>(list, seed, words, origin, slot, note));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe double Coordinate<T>(double* values, int axis, int at)
        where T : struct, IDimension
    {
        // values[at] for an axis that the dimension has, and 0, without a load, for one that it doesn't have.
        return axis < T.Axes ? values[at] : 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Skewed<T>(Vector256<double> point, double x, double y, double z, double w)
        where T : struct, IDimension
    {
        // The point in lattice coordinates. The lanes of axes that the dimension doesn't have are 0.
        double sum = x + y;
        if (T.HasZ)
        {
            sum += z;
        }

        if (T.HasW)
        {
            sum += w;
        }

        Vector256<double> skewed = point + Vector256.Create(sum * T.Stretch);
        if (!T.HasW)
        {
            skewed &= Vector256.Create(-1L, -1L, T.HasZ ? -1L : 0L, 0L).AsDouble();
        }

        return skewed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Scaled<T>(double value)
        where T : struct, IDimension
    {
        if (!T.HasW)
        {
            return value == 0.0 ? 0.0 : value * T.Norm;
        }

        // UGG override: UGG7001
        // Why: Every value is promised to lie between -1 and 1, and the sum can pass that by a few percent at rare points.
        return value == 0.0 ? 0.0 : Math.Clamp(value * T.Norm, -1.0, 1.0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Scaled<T>(Vector256<double> sums)
        where T : struct, IDimension
    {
        // Four sums scaled. A sum of 0 is the caller's to look at.
        Vector256<double> scaled = sums * Vector256.Create(T.Norm);
        if (T.HasW)
        {
            // UGG override: UGG3104
            // Why: Every value is promised to lie between -1 and 1, and the sum can pass that by a few percent at rare points.
            scaled = Vector256.MaxNative(Vector256.MinNative(scaled, Vector256<double>.One), Vector256.Create(-1.0));
        }

        return scaled;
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
        if (!T.HasZ)
        {
            return ListFor2D(fractions.GetLower());
        }

        Vector128<double> low = fractions.GetLower();
        Vector128<double> high = fractions.GetUpper();
        double q;
        if (T.HasW)
        {
            Vector128<double> pair = low + high;
            q = pair.ToScalar() + pair.GetElement(1);
        }
        else
        {
            q = low.ToScalar() + low.GetElement(1) + high.ToScalar();
        }

        double m = Math.Floor(q);
        double last = m + 1.0 - q;
        if (!T.HasW)
        {
            // last is the fourth of the numbers that are compared.
            fractions = Avx.IsSupported ? Avx.Blend(fractions, Vector256.Create(last), FourthLane) : fractions.WithElement(3, last);
        }

        // m is a small whole number, so the processor's own conversion is exact.
        int key = (int)Comparisons<T>(fractions, last) | double.ConvertToIntegerNative<int>(m * T.KeyPart);
        return Lattice<T>.ListOf[key];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Comparisons<T>(Vector256<double> fractions, double last)
        where T : struct, IDimension
    {
        // The bits of a list's key that compare the fractions with each other and, in 4D, with last.
        uint mask;
        if (Avx2.IsSupported)
        {
            mask = Vector256.GreaterThan(fractions, Avx2.Permute4x64(fractions, 0x39)).ExtractMostSignificantBits()
                | ((Vector256.GreaterThan(fractions, Avx2.Permute4x64(fractions, 0x4E)).ExtractMostSignificantBits() & 3) << 4);
            if (T.HasW)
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
            if (T.HasW)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> CellOf(Vector256<ulong> words)
    {
        // The low halves of the four words: the cell's indices.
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
        if (T.HasZ)
        {
            mixed += 7u * cell.GetElement(2);
        }

        if (T.HasW)
        {
            mixed += 11u * cell.GetElement(3);
        }

        return (int)(unchecked((mixed * 5u) + (uint)list + Folded(seed)) & (uint)(T.Slots - 1));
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
    private static Vector256<double> Spread(Vector256<double> value, int axis)
    {
        // One axis's number in all lanes. Without AVX2 a shuffle of four lanes is taken apart in software.
        return Avx2.IsSupported
            ? Vector256.Shuffle(value, Vector256.Create((long)axis))
            : Vector256.Create(value.GetElement(axis));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe double Cached<T>(int list, float* gradients, Vector256<double> origin)
        where T : struct, IDimension
    {
        // The sum of a list whose gradients the slot holds.
        int width = T.Axes * Vector256<double>.Count;
        double* constants = Lattice<T>.ListConstants + (list * T.ListBlocks * width);
        var x = Spread(origin, 0);
        var y = Spread(origin, 1);
        var z = Spread(origin, 2);
        var w = Spread(origin, 3);
        double value = InOrder(CachedTerms<T>(constants, gradients, x, y, z, w));
        if (T.HasZ)
        {
            value = AddInOrder(value, CachedTerms<T>(constants + width, gradients + width, x, y, z, w));
        }

        if (T.HasW)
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
        Vector256<double> gz = T.HasZ ? Widen(gradients + (2 * lanes)) : default;
        Vector256<double> gw = T.HasW ? Widen(gradients + (3 * lanes)) : default;
        return TermsOf<T>(dx, dy, dz, dw, weight, Widen(gradients), Widen(gradients + lanes), gz, gw);
    }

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
        // What of four lattice points' terms does not depend on their gradients: the distances and the attenuation's fourth
        // power, 0 out of reach. The points' constants along x are at constants; each further axis is a stride on.
        dx = x + Vector256.Load(constants);
        dy = y + Vector256.Load(constants + stride);
        dz = default;
        dw = default;
        Vector256<double> attenuation = Vector256.Create(SupportRadiusSquared) - (dx * dx) - (dy * dy);
        if (T.HasZ)
        {
            dz = z + Vector256.Load(constants + (2 * stride));
            attenuation -= dz * dz;
        }

        if (T.HasW)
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
        if (T.HasZ)
        {
            dot += gz * dz;
        }

        if (T.HasW)
        {
            dot += gw * dw;
        }

        return weight * dot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> HashedTerms<T, V>(
        V hashes, Vector256<double> dx, Vector256<double> dy, Vector256<double> dz, Vector256<double> dw, Vector256<double> weight)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        GradientsOf<T, V>(hashes, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz, out Vector256<double> gw);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe double SumHashed<T, V>(
        int list, long seed, Vector256<ulong> words, Vector256<double> origin, SlotHeader* slot, uint* note)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // The sum of a list with its points hashed. A list that is asked for the second time is put into the slot; the first
        // time only notes it: most of scattered points are the only one in their cell.
        int lanes = Vector256<double>.Count;
        int width = T.Axes * lanes;
        double* constants = Lattice<T>.ListConstants + (list * T.ListBlocks * width);
        var x = Spread(origin, 0);
        var y = Spread(origin, 1);
        var z = Spread(origin, 2);
        var w = Spread(origin, 3);

        // The distances first: they don't wait for the hashes, so the processor does both at once.
        Vector256<double> dx1 = default, dy1 = default, dz1 = default, dw1 = default, weight1 = default;
        Vector256<double> dx2 = default, dy2 = default, dz2 = default, dw2 = default, weight2 = default;
        Vector256<double> dx3 = default, dy3 = default, dz3 = default, dw3 = default, weight3 = default;
        Distances<T>(constants, lanes, x, y, z, w, out Vector256<double> dx0, out Vector256<double> dy0, out Vector256<double> dz0, out Vector256<double> dw0, out Vector256<double> weight0);
        if (T.HasZ)
        {
            Distances<T>(constants + width, lanes, x, y, z, w, out dx1, out dy1, out dz1, out dw1, out weight1);
        }

        if (T.HasW)
        {
            Distances<T>(constants + (2 * width), lanes, x, y, z, w, out dx2, out dy2, out dz2, out dw2, out weight2);
            Distances<T>(constants + (3 * width), lanes, x, y, z, w, out dx3, out dy3, out dz3, out dw3, out weight3);
        }

        HashList<T, V>(seed, words, Lattice<T>.ListOffsets + (list * T.ListBlocks * width), out V h0, out V h1, out V h2, out V h3);
        double value = InOrder(HashedTerms<T, V>(h0, dx0, dy0, dz0, dw0, weight0));
        if (T.HasZ)
        {
            value = AddInOrder(value, HashedTerms<T, V>(h1, dx1, dy1, dz1, dw1, weight1));
        }

        if (T.HasW)
        {
            value = AddInOrder(value, HashedTerms<T, V>(h2, dx2, dy2, dz2, dw2, weight2));
            value = AddInOrder(value, HashedTerms<T, V>(h3, dx3, dy3, dz3, dw3, weight3));
        }

        // A thread may overwrite another's note, or two lists may give one number; that costs or saves only time.
        Vector128<uint> cell = CellOf(words);
        uint noted = NoteValue(cell, list, seed);
        if (*note == noted)
        {
            Keep<T, V>(slot, list, seed, cell, h0, h1, h2, h3);
        }
        else
        {
            *note = noted;
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void HashList<T, V>(long seed, Vector256<ulong> words, sbyte* offsets, out V h0, out V h1, out V h2, out V h3)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // The hashes of a list's blocks; those beyond the list's blocks are not used. The list's offsets are
        // [(((block * T.Axes) + axis) * 4) + lane].
        V x = V.Spread(words, 0);
        V y = V.Spread(words, 1);
        V z = T.HasZ ? V.Spread(words, 2) : default;
        V w = T.HasW ? V.Spread(words, 3) : default;
        int width = T.Axes * Vector256<ulong>.Count;
        h0 = HashEntries<T, V>(seed, x, y, z, w, offsets);
        h1 = T.HasZ ? HashEntries<T, V>(seed, x, y, z, w, offsets + width) : default;
        h2 = T.HasW ? HashEntries<T, V>(seed, x, y, z, w, offsets + (2 * width)) : default;
        h3 = T.HasW ? HashEntries<T, V>(seed, x, y, z, w, offsets + (3 * width)) : default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe V HashEntries<T, V>(long seed, V x, V y, V z, V w, sbyte* offsets)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // The hashes of the four lattice points of one block of a list, from the words of the cell.
        int lanes = Vector256<ulong>.Count;
        return Hash<T, V>(
            seed,
            x + V.OffsetsAt(offsets),
            y + V.OffsetsAt(offsets + lanes),
            T.HasZ ? z + V.OffsetsAt(offsets + (2 * lanes)) : default,
            T.HasW ? w + V.OffsetsAt(offsets + (3 * lanes)) : default);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void Keep<T, V>(SlotHeader* slot, int list, long seed, Vector128<uint> cell, V h0, V h1, V h2, V h3)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // If another thread is writing the slot, what was found here is simply not kept.
        long version = Volatile.Read(ref slot->Version);
        if ((version & 1) == 0 && Interlocked.CompareExchange(ref slot->Version, version | 1, version) == version)
        {
            slot->Seed = seed;
            slot->Cell = cell;
            float* gradients = At<float>((nint)(slot + 1));
            int width = T.Axes * Vector256<double>.Count;
            KeepBlock<T, V>(h0, gradients);
            if (T.HasZ)
            {
                KeepBlock<T, V>(h1, gradients + width);
            }

            if (T.HasW)
            {
                KeepBlock<T, V>(h2, gradients + (2 * width));
                KeepBlock<T, V>(h3, gradients + (3 * width));
            }

            Volatile.Write(ref slot->Version, Written(version, list));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void KeepBlock<T, V>(V hashes, float* gradients)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        int lanes = Vector256<double>.Count;
        GradientsOf<T, V>(hashes, out Vector256<double> gx, out Vector256<double> gy, out Vector256<double> gz, out Vector256<double> gw);
        Narrow(gx, gradients);
        Narrow(gy, gradients + lanes);
        if (T.HasZ)
        {
            Narrow(gz, gradients + (2 * lanes));
        }

        if (T.HasW)
        {
            Narrow(gw, gradients + (3 * lanes));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe double Corner<T, V>(long seed, Vector256<ulong> words, Vector256<double> origin)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // The sum in a corner zone, right beside a lattice point, where rounding can bring any neighbour into reach: every
        // lattice point of the cell, in their order. Such points are rare, and nothing of them is kept.
        double* constants = Lattice<T>.PointConstants;
        var x = Spread(origin, 0);
        var y = Spread(origin, 1);
        var z = Spread(origin, 2);
        var w = Spread(origin, 3);
        double value = 0.0;
        for (int first = 0; first < T.Points; first += Vector256<double>.Count)
        {
            Distances<T>(constants + first, T.Points, x, y, z, w, out Vector256<double> dx, out Vector256<double> dy, out Vector256<double> dz, out Vector256<double> dw, out Vector256<double> weight);
            value = AddInOrder(value, HashedTerms<T, V>(HashPoints<T, V>(seed, words, first), dx, dy, dz, dw, weight));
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
            const int Size = RegionSize * RegionCount;
            nint start = RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(Block), Size + CacheLine - 1);
            nint aligned = (start + CacheLine - 1) & -CacheLine;

            // All zeros is the empty memory.
            NativeMemory.Clear((void*)aligned, Size);
            return (byte*)aligned;
        }
    }
}
