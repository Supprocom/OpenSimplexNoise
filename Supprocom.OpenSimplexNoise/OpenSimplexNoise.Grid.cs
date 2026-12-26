using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    // Grids with small steps. Along a row, samples that follow one another in one cell form a run, in which only x
    // changes. A run goes through the cell's lattice points in the order of the sum, and adds each point's term to the
    // samples of the run that it can reach. Hashed gradients are kept on the stack across rows of the call, and values
    // that don't depend on x (or z/w across rows) are worked out once.

    /// <summary>The largest step along a row at which a 2D row is cut into runs.</summary>
    /// <remarks>With a larger step a run is too short to be worth its setup, and the samples go four at a time.</remarks>
    // UGG override: UGG7001
    // Why: This chooses between two ways to the same values, by their measured speed: another number changes speed and no value.
    private const double LargestRunStep2D = 0.09;

    /// <summary>The largest step along a row at which a 3D row is cut into runs.</summary>
    // UGG override: UGG7001
    // Why: This chooses between two ways to the same values, by their measured speed: another number changes speed and no value.
    private const double LargestRunStep3D = 0.09;

    /// <summary>The largest step along a row at which a 4D row is cut into runs.</summary>
    // UGG override: UGG7001
    // Why: This chooses between two ways to the same values, by their measured speed: another number changes speed and no value.
    private const double LargestRunStep4D = 0.09;

    /// <summary>The samples of a row that are cut into runs together, and then written.</summary>
    // UGG override: UGG7001
    // Why: This is the size of a buffer on the stack, so another number changes speed and no value.
    private const int ChunkSamples = 512;

    /// <summary>The cells whose gradient numbers a 2D grid remembers, a power of two.</summary>
    // UGG override: UGG7001
    // Why: This sizes a stack cache: a cell evicted from it is hashed again, so another number changes speed and no value.
    private const int GridCells2D = 128;

    /// <summary>The cells whose gradient numbers a 3D grid remembers, a power of two.</summary>
    // UGG override: UGG7001
    // Why: This sizes a stack cache: a cell evicted from it is hashed again, so another number changes speed and no value.
    private const int GridCells3D = 128;

    /// <summary>The cells whose gradient numbers a 4D grid remembers, a power of two.</summary>
    // UGG override: UGG7001
    // Why: This sizes a stack cache: a cell evicted from it is hashed again, so another number changes speed and no value.
    private const int GridCells4D = 64;

    /// <summary>The number of (cell, z) slices cached across 3D rows, a power of two.</summary>
    // UGG override: UGG7001
    // Why: This sizes a stack cache: a slice evicted from it is recomputed, so another number changes speed and no value.
    private const int SliceCache3D = 16;

    /// <summary>The number of (cell, z, w) slices cached across 4D rows, a power of two.</summary>
    // UGG override: UGG7001
    // Why: This sizes a stack cache: a slice evicted from it is recomputed, so another number changes speed and no value.
    private const int SliceCache4D = 8;

    /// <summary>How many lattice points are named by the 2D row tables.</summary>
    // UGG override: UGG7001
    // Why: Matches the length of RowOffsets2D and RowConstants2D divided by Components2D; changes only with those tables.
    private const int RowPoints2D = 14;

    /// <summary>Padded slot count for 2D cell gradient indices (rounds 14 up to 16 bytes).</summary>
    private const int CellSlots2D = 16;

    /// <summary>How many lattice points are named by the 3D row tables.</summary>
    // UGG override: UGG7001
    // Why: Matches the length of RowOffsets3D and RowConstants3D divided by Components3D; changes only with those tables.
    private const int RowPoints3D = 44;

    /// <summary>Padded slot count for 3D cell gradient indices (rounds 44 up to 48 bytes).</summary>
    private const int CellSlots3D = 48;

    /// <summary>How many lattice points are named by the 4D row tables.</summary>
    // UGG override: UGG7001
    // Why: Matches the length of RowOffsets4D and RowConstants4D divided by Components4D; changes only with those tables.
    private const int RowPoints4D = 128;

    /// <summary>How short a 3D or 4D run may be before skipping per-point window splitting.</summary>
    // UGG override: UGG7001
    // Why: This only chooses between scanning the whole short run and computing tighter windows, changing speed and no value.
    private const int ShortRunLimit = 16;

    /// <summary>How much further than its reach a lattice point's samples are taken along the row.</summary>
    /// <remarks>
    /// Far more than rounding moves a distance, and a sample out of reach gets a zero term. Any small length gives the
    /// same values.
    /// </remarks>
    // UGG override: UGG7001
    // Why: This only widens the samples that a point is tried on, so another small number changes speed and no value.
    private const double ReachSlack = 1.0 / 1024;

    /// <summary>What a cell's numbers hold for a lattice point that hasn't been hashed.</summary>
    private const byte Unknown = 0;

    /// <summary>Lane mask with no bit set.</summary>
    private const uint NoLane = 0;

    /// <summary>First two vector lane indices for constant-lane extraction.</summary>
    private const int Lane0 = 0;
    private const int Lane1 = 1;

    /// <summary>Mixing multipliers for stack cell caches.</summary>
    private const uint HashMixX = 0x9E3779B1u;
    private const uint HashMixY = 0x85EBCA77u;
    private const uint HashMixZ = 0xC2B2AE3Du;
    private const uint HashMixW = 0x27D4EB2Fu;
    private const int AvalancheShift = 16;

    private static void Grid(GridLine line, ref GridShape shape, Span<double> destination)
    {
        if (line.Dimensions == Components2D)
        {
            Grid2D(ref line, ref shape, destination);
        }
        else if (line.Dimensions == Components3D)
        {
            Grid3D(ref line, ref shape, destination);
        }
        else
        {
            Grid4D(ref line, ref shape, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CellBits(double whole)
    {
        return unchecked((int)BitConverter.DoubleToUInt64Bits(whole + IndexInLowBits));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CellSlot2D(int x, int y, int mask)
    {
        uint h = unchecked(((uint)x * HashMixX) ^ ((uint)y * HashMixY));
        return (int)((h ^ (h >> AvalancheShift)) & (uint)mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CellSlot3D(int x, int y, int z, int mask)
    {
        uint h = unchecked(((uint)x * HashMixX) ^ ((uint)y * HashMixY) ^ ((uint)z * HashMixZ));
        return (int)((h ^ (h >> AvalancheShift)) & (uint)mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CellSlot4D(int x, int y, int z, int w, int mask)
    {
        uint h = unchecked(((uint)x * HashMixX) ^ ((uint)y * HashMixY) ^ ((uint)z * HashMixZ) ^ ((uint)w * HashMixW));
        return (int)((h ^ (h >> AvalancheShift)) & (uint)mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Extract(Vector256<double> v, int lane)
    {
        // UGG override: UGG3103
        // Why: Callers pass only lane indices 0..3; the fourth lane is the default arm.
        return lane switch
        {
            Lane0 => v.ToScalar(),
            Lane1 => v.GetElement(Lane1),
            Components2D => v.GetElement(Components2D),
            _ => v.GetElement(Components3D),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Extract(Vector256<ulong> v, int lane)
    {
        // UGG override: UGG3103
        // Why: Callers pass only lane indices 0..3; the fourth lane is the default arm.
        return lane switch
        {
            Lane0 => v.ToScalar(),
            Lane1 => v.GetElement(Lane1),
            Components2D => v.GetElement(Components2D),
            _ => v.GetElement(Components3D),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Extract(Vector128<double> v, int lane)
    {
        return lane == Lane0 ? v.ToScalar() : v.GetElement(Lane1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Extract(Vector128<ulong> v, int lane)
    {
        return lane == Lane0 ? v.ToScalar() : v.GetElement(Lane1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillXs(double origin, double step, int first, int length, Span<double> xsBuffer)
    {
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        if (Avx2.IsSupported)
        {
            FillXs256(origin, step, first, length, ref xsRef);
        }
        else
        {
            FillXs128(origin, step, first, length, ref xsRef);
        }
    }

    private static void FillXs256(double origin, double step, int first, int length, ref double xsRef)
    {
        int width = Vector256<double>.Count;
        var originVec = Vector256.Create(origin);
        var stepVec = Vector256.Create(step);
        Vector256<double> start = Vector256.Create((double)first) + Counting;
        for (int at = 0; at < length; at += width)
        {
            (originVec + ((start + Vector256.Create((double)at)) * stepVec)).StoreUnsafe(ref xsRef, (nuint)at);
        }

        Vector256<double>.Zero.StoreUnsafe(ref xsRef, (nuint)length);
    }

    private static void FillXs128(double origin, double step, int first, int length, ref double xsRef)
    {
        int width = Vector128<double>.Count;
        var originVec = Vector128.Create(origin);
        var stepVec = Vector128.Create(step);
        Vector128<double> start = Vector128.Create((double)first) + Vector128<double>.Indices;
        for (int at = 0; at < length; at += width)
        {
            (originVec + ((start + Vector128.Create((double)at)) * stepVec)).StoreUnsafe(ref xsRef, (nuint)at);
        }

        Vector128<double>.Zero.StoreUnsafe(ref xsRef, (nuint)length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePairUnclamped(
        ref GridLine line,
        int at,
        Vector256<double> s,
        Vector256<double> t,
        Vector256<double> norm,
        Vector256<double> zero,
        ref double destRef,
        Span<double> destination)
    {
        if ((Vector256.Equals(s, zero) | Vector256.Equals(t, zero)) == zero)
        {
            (s * norm).StoreUnsafe(ref destRef, (nuint)at);
            (t * norm).StoreUnsafe(ref destRef, (nuint)(at + Vector256<double>.Count));
        }
        else
        {
            StoreFallback(ref line, at, Vector256<double>.Count, s, destination);
            StoreFallback(ref line, at + Vector256<double>.Count, Vector256<double>.Count, t, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreVectorUnclamped(
        ref GridLine line,
        int at,
        Vector256<double> sum,
        Vector256<double> norm,
        Vector256<double> zero,
        ref double destRef,
        Span<double> destination)
    {
        if (Vector256.Equals(sum, zero) == zero)
        {
            (sum * norm).StoreUnsafe(ref destRef, (nuint)at);
        }
        else
        {
            StoreFallback(ref line, at, Vector256<double>.Count, sum, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTailUnclamped(
        ref GridLine line,
        int at,
        int count,
        Vector256<double> sum,
        Vector256<double> norm,
        Vector256<double> zero,
        ref double destRef,
        Span<double> destination)
    {
        uint used = (1u << count) - 1;
        if ((Vector256.Equals(sum, zero).ExtractMostSignificantBits() & used) == NoLane)
        {
            Vector256<double> values = sum * norm;
            Unsafe.Add(ref destRef, at) = values.ToScalar();
            if (count >= Components2D)
            {
                Unsafe.Add(ref destRef, at + 1) = values.GetElement(1);
            }

            if (count > Components2D)
            {
                Unsafe.Add(ref destRef, at + Components2D) = values.GetElement(Components2D);
            }
        }
        else
        {
            StoreFallback(ref line, at, count, sum, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePairClamped(
        ref GridLine line,
        int at,
        Vector256<double> s,
        Vector256<double> t,
        Vector256<double> norm,
        Vector256<double> zero,
        ref double destRef,
        Span<double> destination)
    {
        if ((Vector256.Equals(s, zero) | Vector256.Equals(t, zero)) == zero)
        {
            // Every value is promised to lie between -1 and 1, and the sum can pass that by a few percent at rare points.
            var one = Vector256.Create(1.0);
            var negOne = Vector256.Create(-1.0);
            Vector256.MaxNative(Vector256.MinNative(s * norm, one), negOne).StoreUnsafe(ref destRef, (nuint)at);
            Vector256.MaxNative(Vector256.MinNative(t * norm, one), negOne).StoreUnsafe(ref destRef, (nuint)(at + Vector256<double>.Count));
        }
        else
        {
            StoreFallback(ref line, at, Vector256<double>.Count, s, destination);
            StoreFallback(ref line, at + Vector256<double>.Count, Vector256<double>.Count, t, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreVectorClamped(
        ref GridLine line,
        int at,
        Vector256<double> sum,
        Vector256<double> norm,
        Vector256<double> zero,
        ref double destRef,
        Span<double> destination)
    {
        if (Vector256.Equals(sum, zero) == zero)
        {
            Vector256.MaxNative(Vector256.MinNative(sum * norm, Vector256.Create(1.0)), Vector256.Create(-1.0)).StoreUnsafe(ref destRef, (nuint)at);
        }
        else
        {
            StoreFallback(ref line, at, Vector256<double>.Count, sum, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTailClamped(
        ref GridLine line,
        int at,
        int count,
        Vector256<double> sum,
        Vector256<double> norm,
        Vector256<double> zero,
        ref double destRef,
        Span<double> destination)
    {
        uint used = (1u << count) - 1;
        if ((Vector256.Equals(sum, zero).ExtractMostSignificantBits() & used) == NoLane)
        {
            var values = Vector256.MaxNative(Vector256.MinNative(sum * norm, Vector256.Create(1.0)), Vector256.Create(-1.0));
            Unsafe.Add(ref destRef, at) = values.ToScalar();
            if (count >= Components2D)
            {
                Unsafe.Add(ref destRef, at + 1) = values.GetElement(1);
            }

            if (count > Components2D)
            {
                Unsafe.Add(ref destRef, at + Components2D) = values.GetElement(Components2D);
            }
        }
        else
        {
            StoreFallback(ref line, at, count, sum, destination);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreFallback(ref GridLine line, int at, int count, Vector256<double> sum, Span<double> destination)
    {
        Vector256<double> values = Scaled(line.Dimensions, sum);
        for (int lane = 0; lane < count; lane++)
        {
            double x = line.X + ((line.First + at + lane) * line.StepX);
            destination[at + lane] = sum[lane] == 0.0 ? Sample(ref line, x) : values[lane];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePair128(ref GridLine line, int at, Vector128<double> s, Vector128<double> t, ref double destRef, Span<double> destination)
    {
        Vector128<double> zero = Vector128<double>.Zero;
        if (Vector128.Equals(s, zero) == zero && Vector128.Equals(t, zero) == zero)
        {
            Scaled128(line.Dimensions, s).StoreUnsafe(ref destRef, (nuint)at);
            Scaled128(line.Dimensions, t).StoreUnsafe(ref destRef, (nuint)(at + Vector128<double>.Count));
        }
        else
        {
            StoreFallback128(ref line, at, Vector128<double>.Count, s, destination);
            StoreFallback128(ref line, at + Vector128<double>.Count, Vector128<double>.Count, t, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreVector128(ref GridLine line, int at, Vector128<double> sum, ref double destRef, Span<double> destination)
    {
        if (Vector128.Equals(sum, Vector128<double>.Zero) == Vector128<double>.Zero)
        {
            Scaled128(line.Dimensions, sum).StoreUnsafe(ref destRef, (nuint)at);
        }
        else
        {
            StoreFallback128(ref line, at, Vector128<double>.Count, sum, destination);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreFallback128(ref GridLine line, int at, int count, Vector128<double> sum, Span<double> destination)
    {
        Vector128<double> values = Scaled128(line.Dimensions, sum);
        for (int lane = 0; lane < count; lane++)
        {
            double x = line.X + ((line.First + at + lane) * line.StepX);
            destination[at + lane] = sum[lane] == 0.0 ? Sample(ref line, x) : values[lane];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> Scaled128(int dimensions, Vector128<double> sum)
    {
        // What the single call does with a sum that isn't zero.
        if (dimensions == Components2D)
        {
            return sum * Vector128.Create(NORM_2D);
        }

        if (dimensions == Components3D)
        {
            return sum * Vector128.Create(NORM_3D);
        }

        // Every value is promised to lie between -1 and 1, and the sum can pass that by a few percent at rare points.
        return Vector128.MaxNative(Vector128.MinNative(sum * Vector128.Create(NORM_4D), Vector128.Create(1.0)), Vector128.Create(-1.0));
    }

    private static double Sample(ref GridLine line, double x)
    {
        return line.Dimensions switch
        {
            Components2D => Noise(line.Seed, x, line.Y),
            Components3D => Noise(line.Seed, x, line.Y, line.Z),
            _ => Noise(line.Seed, x, line.Y, line.Z, line.W),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Scaled(int dimensions, Vector256<double> sum)
    {
        // What the single call does with a sum that isn't zero.
        if (dimensions == Components2D)
        {
            return sum * Vector256.Create(NORM_2D);
        }

        if (dimensions == Components3D)
        {
            return sum * Vector256.Create(NORM_3D);
        }

        // Every value is promised to lie between -1 and 1, and the sum can pass that by a few percent at rare points.
        return Vector256.MaxNative(Vector256.MinNative(sum * Vector256.Create(NORM_4D), Vector256.Create(1.0)), Vector256.Create(-1.0));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ReachesRun(double constantX, double reachSquared, double dLo, double dHi)
    {
        // No-sqrt, no-division test: checks if the closest x in [dLo, dHi] can have attn > 0.
        double dxLo = dLo + constantX;
        double dxHi = dHi + constantX;
        double closest = ClosestToZero(dxLo, dxHi);
        return reachSquared - (closest * closest) > -ReachSlack;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double ClosestToZero(double dxLo, double dxHi)
    {
        // UGG override: UGG3104
        // Why: The closest distance to zero in the run interval [dxLo, dxHi] is clamped between those endpoints.
        return Math.Max(dxLo, Math.Min(dxHi, 0.0));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryRunWindow(
        double cx,
        double left,
        double firstDistance,
        double dLo,
        double dHi,
        double stepX,
        double invStep,
        int length,
        int align,
        out int from,
        out int to,
        ref bool hasPartial)
    {
        from = 0;
        to = length;
        double dxLo = dLo + cx;
        double dxHi = dHi + cx;
        double closest = ClosestToZero(dxLo, dxHi);
        if (left - (closest * closest) > -ReachSlack)
        {
            double far = Math.Max(Math.Abs(dxLo), Math.Abs(dxHi));
            // UGG override: UGG3103
            // Why: A point whose farthest sample stays inside its support radius covers the whole run without a square root.
            if (left > far * far)
            {
                return true;
            }

            bool hit = WindowFastSqrt(cx, left, firstDistance, stepX, invStep, length, align, out from, out to);
            hasPartial |= hit;
            return hit;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WindowFastSqrt(double constantX, double reachSquared, double firstDistance, double step, double invStep, int length, int align, out int from, out int to)
    {
        if (!double.IsFinite(invStep))
        {
            return Window(constantX, reachSquared, firstDistance, step, length, align, out from, out to);
        }

        double reach = Math.Sqrt(reachSquared) + ReachSlack;
        double middle = -constantX - firstDistance;
        double low = (middle - reach) * invStep;
        double high = (middle + reach) * invStep;
        return ClampWindow(low, high, length, align, out from, out to);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Window(double constantX, double reachSquared, double firstDistance, double step, int length, int align, out int from, out int to)
    {
        // Which samples of a run, counted from its first, a lattice point can reach. A quotient of zero by a step of zero
        // is NaN, and then every sample is taken.
        double reach = Math.Sqrt(reachSquared) + ReachSlack;
        double middle = -constantX - firstDistance;
        double low = (middle - reach) / step;
        double high = (middle + reach) / step;
        return ClampWindow(low, high, length, align, out from, out to);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ClampWindow(double low, double high, int length, int align, out int from, out int to)
    {
        if (low > high)
        {
            (low, high) = (high, low);
        }

        // UGG override: UGG3104
        // Why: The samples before the run's first belong to other runs, which have their own cells.
        double first = low > 0 ? low : 0;

        // UGG override: UGG7001
        // Why: The end is one past the last sample in reach, and the samples past the run's last belong to other runs.
        double end = high + 1 < length ? high + 1 : length;

        // UGG override: UGG3102
        // Why: A point that reaches no sample of the run adds nothing to it, and false says so.
        if (!(first < end))
        {
            from = 0;
            to = 0;
            return false;
        }

        // Align segment bounds to full vector pairs so interior segments run paired vectors without tails.
        from = (int)first & -align;
        int alignedTo = ((int)end + (align - 1)) & -align;
        to = alignedTo < length ? alignedTo : length;
        return from < to;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunBounds(ReadOnlySpan<double> xs, double baseX, int runStart, int runEnd, out double firstDistance, out double dLo, out double dHi)
    {
        firstDistance = xs[runStart] - baseX;
        double lastDistance = xs[runEnd - 1] - baseX;
        dLo = firstDistance <= lastDistance ? firstDistance : lastDistance;
        dHi = firstDistance <= lastDistance ? lastDistance : firstDistance;
    }

    /// <summary>One row of a grid, or a chunk of it.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridLine
    {
        public long Seed;
        public int Dimensions;

        /// <summary>The number of the chunk's first sample in its row.</summary>
        public int First;

        public double X;
        public double StepX;
        public double Y;
        public double Z;
        public double W;
    }

    /// <summary>A cell that a grid has met: for each of its lattice points 1 plus its gradient's number, or 0.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridCell
    {
        public double X;
        public double Y;
        public double Z;
        public double W;
        public Numbers256 Numbers;
    }

    /// <summary>A 2D cell with all 14 gradient indices hashed in row-table order.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridCell2D
    {
        public double X;
        public double Y;
        public Numbers16 Numbers;
    }

    /// <summary>A 3D cell with all 44 gradient indices hashed in row-table order.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridCell3D
    {
        public double X;
        public double Y;
        public double Z;
        public Numbers48 Numbers;
    }

    /// <summary>A 4D cell with all 128 gradient indices hashed in row-table order.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridCell4D
    {
        public double X;
        public double Y;
        public double Z;
        public double W;
        public Numbers128 Numbers;
    }

    /// <summary>Cached z-dependent values shared across 3D rows with the same cell and z.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Slice3D
    {
        public double CellX;
        public double CellY;
        public double CellZ;
        public long ZBits;
        public ulong ValidZMask;
        public Doubles44 Dz2;
        public Doubles44 GzDz;
    }

    /// <summary>Cached z- and w-dependent values shared across 4D rows with the same cell, z and w.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Slice4D
    {
        public double CellX;
        public double CellY;
        public double CellZ;
        public double CellW;
        public long ZBits;
        public long WBits;
        public ulong ValidMaskLow;
        public ulong ValidMaskHigh;
        public Doubles128 Dz2;
        public Doubles128 Dw2;
        public Doubles128 GzDz;
        public Doubles128 GwDw;
    }

    /// <summary>Four points' cells and fractions in the cells for 3D grid runs.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridSkew3D
    {
        public Vector256<double> CellX;
        public Vector256<double> CellY;
        public Vector256<double> CellZ;
        public Vector256<double> FractionX;
        public Vector256<double> FractionY;
        public Vector256<double> FractionZ;
    }

    /// <summary>Four points' cells and fractions in the cells for 4D grid runs.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridSkew4D
    {
        public Vector256<double> CellX;
        public Vector256<double> CellY;
        public Vector256<double> CellZ;
        public Vector256<double> CellW;
        public Vector256<double> FractionX;
        public Vector256<double> FractionY;
        public Vector256<double> FractionZ;
        public Vector256<double> FractionW;
    }

    /// <summary>Two points' cells and fractions in the cells for non-AVX2 grid runs.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Skewed128
    {
        public Vector128<double> CellX;
        public Vector128<double> CellY;
        public Vector128<double> CellZ;
        public Vector128<double> CellW;
        public Vector128<double> FractionX;
        public Vector128<double> FractionY;
        public Vector128<double> FractionZ;
        public Vector128<double> FractionW;
    }

    /// <summary>What the rows of a grid are made from.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct GridShape
    {
        public double Y;
        public double StepY;
        public double Z;
        public double StepZ;
        public double W;
        public double StepW;
        public int CountX;
        public int CountY;
        public int CountZ;
    }

    [InlineArray(CellSlots2D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Numbers16
    {
        private byte first;
    }

    [InlineArray(CellSlots3D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Numbers48
    {
        private byte first;
    }

    [InlineArray(RowPoints4D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Numbers128
    {
        private byte first;
    }

    [InlineArray(RowPoints3D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Doubles44
    {
        private double first;
    }

    [InlineArray(RowPoints4D)]
    [SuppressMessage("Redundancy", "RCS1213", Justification = "The one field of an inline array stands for all its elements.")]
    [SuppressMessage("Redundancy", "RCS1169", Justification = "The elements of an inline array are written.")]
    private struct Doubles128
    {
        private double first;
    }
}
