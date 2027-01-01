using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public sealed partial class OpenSimplexNoise
{
    // The single call, one for 2D, 3D and 4D, and the memory of cells it keeps. A point's axes are single numbers; the
    // lanes of a vector are four lattice points. Its value is the sum of the terms of one list of lattice points, or in a
    // corner zone of all of them.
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

    private static double Single<T>(long seed, double x, double y, double z, double w)
        where T : struct, IDimension
    {
        // Every number of an axis that the dimension doesn't have is 0.
        double offset = Sum<T>(x, y, z, w) * T.Stretch;
        double xs = x + offset;
        double ys = y + offset;
        double zs = T.HasZ ? z + offset : 0.0;
        double ws = T.HasW ? w + offset : 0.0;
        double xFloor = Math.Floor(xs);
        double yFloor = Math.Floor(ys);
        double zFloor = Math.Floor(zs);
        double wFloor = Math.Floor(ws);
        if (!(Sum<T>(Math.Abs(xFloor), Math.Abs(yFloor), Math.Abs(zFloor), Math.Abs(wFloor)) < IndexLimit))
        {
            CheckIndices(xFloor, yFloor, zFloor, wFloor);
        }

        // Whole numbers, so their sum is exact. The distances are those from the cell's origin.
        double squish = Sum<T>(xFloor, yFloor, zFloor, wFloor) * T.Squish;
        double dx = x - (xFloor + squish);
        double dy = y - (yFloor + squish);
        double dz = T.HasZ ? z - (zFloor + squish) : 0.0;
        double dw = T.HasW ? w - (wFloor + squish) : 0.0;
        double f0 = xs - xFloor;
        double f1 = ys - yFloor;
        double f2 = zs - zFloor;
        double f3 = ws - wFloor;
        uint cx = unchecked((uint)(long)xFloor);
        uint cy = unchecked((uint)(long)yFloor);
        uint cz = unchecked((uint)(long)zFloor);
        uint cw = unchecked((uint)(long)wFloor);
        if (Beside(f0) && Beside(f1) && (!T.HasZ || Beside(f2)) && (!T.HasW || Beside(f3)))
        {
            return Scaled<T>(Avx2.IsSupported
                ? Corner<T, Whole>(seed, cx, cy, cz, cw, dx, dy, dz, dw)
                : Corner<T, Halves>(seed, cx, cy, cz, cw, dx, dy, dz, dw));
        }

        return Scaled<T>(ListSum<T>(ListFor<T>(f0, f1, f2, f3), seed, cx, cy, cz, cw, dx, dy, dz, dw));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Sum<T>(double x, double y, double z, double w)
        where T : struct, IDimension
    {
        // The numbers of the axes that the dimension has, added in their order.
        double sum = x + y;
        if (T.HasZ)
        {
            sum += z;
        }

        if (T.HasW)
        {
            sum += w;
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Beside(double fraction)
    {
        // The fraction is in a corner zone along this axis.
        return Math.Abs(fraction - 0.5) > CornerZone;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe double ListSum<T>(
        int list, long seed, uint cx, uint cy, uint cz, uint cw, double dx, double dy, double dz, double dw)
        where T : struct, IDimension
    {
        // The sum of a list, with the gradients from the memory if it holds them.
        int number = SlotNumber<T>(cx, cy, cz, cw, list, seed);
        byte* region = Here();
        var slot = At<SlotHeader>((nint)region + T.SlotsStart + (number * T.SlotBytes));
        long version = Volatile.Read(ref slot->Version);
        uint otherCell = (slot->X ^ cx) | (slot->Y ^ cy) | (slot->Z ^ cz) | (slot->W ^ cw);
        if ((((version & TagBits) ^ Tag(list)) | (slot->Seed ^ seed) | otherCell) == 0)
        {
            // Added up straight from the slot, and thrown away if the slot was written meanwhile.
            double kept = Cached<T>(list, At<float>((nint)(slot + 1)), dx, dy, dz, dw);
            Volatile.ReadBarrier();
            if (Volatile.Read(ref slot->Version) == version)
            {
                return kept;
            }
        }

        uint* note = At<uint>((nint)region + NotesStart) + T.FirstNote + number;
        return Avx2.IsSupported
            ? SumHashed<T, Whole>(list, seed, cx, cy, cz, cw, dx, dy, dz, dw, slot, note)
            : SumHashed<T, Halves>(list, seed, cx, cy, cz, cw, dx, dy, dz, dw, slot, note);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe double Coordinate<T>(double* values, int axis, int at)
        where T : struct, IDimension
    {
        // values[at] for an axis that the dimension has, and 0, without a load, for one that it doesn't have.
        return axis < T.Axes ? values[at] : 0.0;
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
    private static void CheckIndices(double xFloor, double yFloor, double zFloor, double wFloor)
    {
        // The cell's indices and their sum have to be 32-bit numbers. NaN and the infinities fail the comparisons too.
        var floors = Vector256.Create(xFloor, yFloor, zFloor, wFloor);
        double sum = xFloor + yFloor + zFloor + wFloor;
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
    private static unsafe int ListFor<T>(double f0, double f1, double f2, double f3)
        where T : struct, IDimension
    {
        // The list of a point from its fractions.
        if (!T.HasZ)
        {
            return ListFor2D(Vector128.Create(f0, f1));
        }

        double q = T.HasW ? f0 + f2 + (f1 + f3) : f0 + f1 + f2;
        double m = Math.Floor(q);
        double last = m + 1.0 - q;

        // In 3D last is the fourth of the numbers that are compared.
        double fourth = T.HasW ? f3 : last;
        var low = Vector128.Create(f0, f1);
        var high = Vector128.Create(f2, fourth);
        var middle = Vector128.Create(f1, f2);
        var around = Vector128.Create(fourth, f0);
        uint bits = Vector128.GreaterThan(low, middle).ExtractMostSignificantBits()
            | (Vector128.GreaterThan(high, around).ExtractMostSignificantBits() << 2)
            | (Vector128.GreaterThan(low, high).ExtractMostSignificantBits() << 4);
        if (T.HasW)
        {
            var above = Vector128.Create(last);
            bits |= (Vector128.GreaterThan(low, above).ExtractMostSignificantBits() << 6)
                | (Vector128.GreaterThan(high, above).ExtractMostSignificantBits() << 8);
        }

        // m is a small whole number, so the processor's own conversion is exact.
        return Lattice<T>.ListOf[(int)bits | double.ConvertToIntegerNative<int>(m * T.KeyPart)];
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
    private static int SlotNumber<T>(uint cx, uint cy, uint cz, uint cw, int list, long seed)
        where T : struct, IDimension
    {
        // A step along one axis or to another list gives another slot.
        uint mixed = cx + (3u * cy);
        if (T.HasZ)
        {
            mixed += 7u * cz;
        }

        if (T.HasW)
        {
            mixed += 11u * cw;
        }

        return (int)(unchecked((mixed * 5u) + (uint)list + Folded(seed)) & (uint)(T.Slots - 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint NoteValue(uint cx, uint cy, uint cz, uint cw, int list, long seed)
    {
        // The cell's indices of axes that the dimension doesn't have are 0.
        return (cx
            ^ BitOperations.RotateLeft(cy, 5)
            ^ BitOperations.RotateLeft(cz, 11)
            ^ BitOperations.RotateLeft(cw, 17)
            ^ ((uint)list << 23)
            ^ Folded(seed)) | 1u;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Folded(long seed)
    {
        return unchecked((uint)seed ^ (uint)(seed >> 32));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe double Cached<T>(int list, float* gradients, double dx, double dy, double dz, double dw)
        where T : struct, IDimension
    {
        // The sum of a list whose gradients the slot holds.
        int width = T.Axes * Vector256<double>.Count;
        double* constants = Lattice<T>.ListConstants + (list * T.ListBlocks * width);
        var x = Vector256.Create(dx);
        var y = Vector256.Create(dy);
        Vector256<double> z = T.HasZ ? Vector256.Create(dz) : default;
        Vector256<double> w = T.HasW ? Vector256.Create(dw) : default;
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

        // Out of reach is masked off after the squares, so that they don't wait for the comparison.
        var inReach = Vector256.GreaterThan(attenuation, Vector256<double>.Zero);
        weight = attenuation * attenuation;
        weight *= weight;
        weight &= inReach;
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
        int list, long seed, uint cx, uint cy, uint cz, uint cw, double dx, double dy, double dz, double dw, SlotHeader* slot, uint* note)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // The sum of a list with its points hashed. A list that is asked for the second time is put into the slot; the first
        // time only notes it: most of scattered points are the only one in their cell.
        int lanes = Vector256<double>.Count;
        int width = T.Axes * lanes;
        double* constants = Lattice<T>.ListConstants + (list * T.ListBlocks * width);
        var x = Vector256.Create(dx);
        var y = Vector256.Create(dy);
        Vector256<double> z = T.HasZ ? Vector256.Create(dz) : default;
        Vector256<double> w = T.HasW ? Vector256.Create(dw) : default;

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

        HashList<T, V>(seed, cx, cy, cz, cw, Lattice<T>.ListOffsets + (list * T.ListBlocks * width), out V h0, out V h1, out V h2, out V h3);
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
        uint noted = NoteValue(cx, cy, cz, cw, list, seed);
        if (*note == noted)
        {
            Keep<T, V>(slot, list, seed, cx, cy, cz, cw, h0, h1, h2, h3);
        }
        else
        {
            *note = noted;
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void HashList<T, V>(
        long seed, uint cx, uint cy, uint cz, uint cw, sbyte* offsets, out V h0, out V h1, out V h2, out V h3)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // The hashes of a list's blocks; those beyond the list's blocks are not used. The list's offsets are
        // [(((block * T.Axes) + axis) * 4) + lane].
        V x = V.Create(cx);
        V y = V.Create(cy);
        V z = T.HasZ ? V.Create(cz) : default;
        V w = T.HasW ? V.Create(cw) : default;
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
        // The hashes of the four lattice points of one block of a list, from the cell's indices.
        int lanes = Vector256<ulong>.Count;
        return Hash<T, V>(
            seed,
            x + V.OffsetsAt(offsets),
            y + V.OffsetsAt(offsets + lanes),
            T.HasZ ? z + V.OffsetsAt(offsets + (2 * lanes)) : default,
            T.HasW ? w + V.OffsetsAt(offsets + (3 * lanes)) : default);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void Keep<T, V>(
        SlotHeader* slot, int list, long seed, uint cx, uint cy, uint cz, uint cw, V h0, V h1, V h2, V h3)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // If another thread is writing the slot, what was found here is simply not kept.
        long version = Volatile.Read(ref slot->Version);
        if ((version & 1) == 0 && Interlocked.CompareExchange(ref slot->Version, version | 1, version) == version)
        {
            slot->Seed = seed;
            slot->X = cx;
            slot->Y = cy;
            slot->Z = cz;
            slot->W = cw;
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
    private static unsafe double Corner<T, V>(
        long seed, uint cx, uint cy, uint cz, uint cw, double dx, double dy, double dz, double dw)
        where T : struct, IDimension
        where V : struct, ILanes<V>
    {
        // The sum in a corner zone, right beside a lattice point, where rounding can bring any neighbour into reach: every
        // lattice point of the cell, in their order. Such points are rare, and nothing of them is kept.
        double* constants = Lattice<T>.PointConstants;
        var x = Vector256.Create(dx);
        var y = Vector256.Create(dy);
        Vector256<double> z = T.HasZ ? Vector256.Create(dz) : default;
        Vector256<double> w = T.HasW ? Vector256.Create(dw) : default;
        double value = 0.0;
        for (int first = 0; first < T.Points; first += Vector256<double>.Count)
        {
            Distances<T>(
                constants + first, T.Points, x, y, z, w,
                out Vector256<double> toX, out Vector256<double> toY, out Vector256<double> toZ, out Vector256<double> toW, out Vector256<double> weight);

            // Points all out of reach would add only zeros, so they are not hashed. Most of a cell's points are such.
            if (weight != Vector256<double>.Zero)
            {
                value = AddInOrder(value, HashedTerms<T, V>(HashPoints<T, V>(seed, cx, cy, cz, cw, first), toX, toY, toZ, toW, weight));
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
        public uint X;
        public uint Y;
        public uint Z;
        public uint W;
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
