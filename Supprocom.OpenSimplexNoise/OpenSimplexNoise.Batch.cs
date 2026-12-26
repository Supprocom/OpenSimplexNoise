using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    // The calls that evaluate many points at once, and what they share. Every value has the bits of the single call: each
    // point is computed by the same operations in the same order, four points side by side in the lanes of a vector.

    /// <summary>The largest size of a skewed cell coordinate, or of their sum, that the lanes take.</summary>
    /// <remarks>Points beyond it, and NaN, go to the single call, which wraps or refuses them.</remarks>
    private const double LaneLimit = int.MaxValue;

    /// <summary>Added to a whole number below 2^51 in size, this leaves the number in the low bits of the double.</summary>
    private const double IntegerBits = 6755399441055744.0;

    /// <summary>The order of a shuffle that puts each lane's high half into its low half: 3, 3, 1, 1.</summary>
    private const byte HighHalves = 0xF5;

    /// <summary>Bitmask of all four 64-bit vector lanes.</summary>
    private const uint AllFourLanes = 0xFu;

    /// <summary>Bitmask of both 64-bit lanes in a 128-bit vector.</summary>
    private const uint AllTwoLanes = 0x3u;

    /// <summary>Slots in the per-call stack cache used when nearby points share cells.</summary>
    // UGG override: UGG7001
    // Why: This sizes a local cache: a cell evicted from it is hashed again, changing speed and no value.
    private const int SpanCacheSlots = 64;

    /// <summary>Mask for indexing <see cref="SpanCacheSlots"/>.</summary>
    private const int SpanCacheMask = SpanCacheSlots - 1;

    /// <summary>The 2D/3D/4D byte mask that zero-extends byte 0 of each 64-bit lane.</summary>
    private static Vector256<byte> LaneByte0
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector256.Create(
            0, 255, 255, 255, 255, 255, 255, 255,
            8, 255, 255, 255, 255, 255, 255, 255,
            0, 255, 255, 255, 255, 255, 255, 255,
            8, 255, 255, 255, 255, 255, 255, 255);
    }

    /// <summary>The byte mask that zero-extends byte 1 of each 64-bit lane.</summary>
    private static Vector256<byte> LaneByte1
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector256.Create(
            1, 255, 255, 255, 255, 255, 255, 255,
            9, 255, 255, 255, 255, 255, 255, 255,
            1, 255, 255, 255, 255, 255, 255, 255,
            9, 255, 255, 255, 255, 255, 255, 255);
    }

    /// <summary>The byte mask that zero-extends byte 2 of each 64-bit lane.</summary>
    private static Vector256<byte> LaneByte2
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector256.Create(
            2, 255, 255, 255, 255, 255, 255, 255,
            10, 255, 255, 255, 255, 255, 255, 255,
            2, 255, 255, 255, 255, 255, 255, 255,
            10, 255, 255, 255, 255, 255, 255, 255);
    }

    /// <summary>The byte mask that zero-extends byte 0 of four duplicated 32-bit lanes into 64-bit lanes.</summary>
    private static Vector256<byte> QuadByte0
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector256.Create(
            0, 255, 255, 255, 255, 255, 255, 255,
            4, 255, 255, 255, 255, 255, 255, 255,
            8, 255, 255, 255, 255, 255, 255, 255,
            12, 255, 255, 255, 255, 255, 255, 255);
    }

    /// <summary>The byte mask that zero-extends byte 1 of four duplicated 32-bit lanes into 64-bit lanes.</summary>
    private static Vector256<byte> QuadByte1
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector256.Create(
            1, 255, 255, 255, 255, 255, 255, 255,
            5, 255, 255, 255, 255, 255, 255, 255,
            9, 255, 255, 255, 255, 255, 255, 255,
            13, 255, 255, 255, 255, 255, 255, 255);
    }

    /// <summary>The byte mask that zero-extends byte 2 of four duplicated 32-bit lanes into 64-bit lanes.</summary>
    private static Vector256<byte> QuadByte2
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector256.Create(
            2, 255, 255, 255, 255, 255, 255, 255,
            6, 255, 255, 255, 255, 255, 255, 255,
            10, 255, 255, 255, 255, 255, 255, 255,
            14, 255, 255, 255, 255, 255, 255, 255);
    }

    /// <summary>The byte mask that zero-extends byte 3 of four duplicated 32-bit lanes into 64-bit lanes.</summary>
    private static Vector256<byte> QuadByte3
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector256.Create(
            3, 255, 255, 255, 255, 255, 255, 255,
            7, 255, 255, 255, 255, 255, 255, 255,
            11, 255, 255, 255, 255, 255, 255, 255,
            15, 255, 255, 255, 255, 255, 255, 255);
    }

    /// <summary>Evaluates two-dimensional noise at many points.</summary>
    /// <param name="x">The first coordinate of each point.</param>
    /// <param name="y">The second coordinate of each point.</param>
    /// <param name="destination">
    /// Receives one value for each point, the same as <see cref="Evaluate(double, double)"/> gives. It may be the same
    /// memory as a coordinate span, but must not overlap one at another position.
    /// </param>
    /// <exception cref="ArgumentException">
    /// The coordinate spans differ in length, the destination is shorter, or it overlaps a coordinate span at another
    /// position.
    /// </exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void Evaluate(ReadOnlySpan<double> x, ReadOnlySpan<double> y, Span<double> destination)
    {
        CheckPoints(x.Length, destination);
        CheckCoordinates(x, x.Length, destination, nameof(x));
        CheckCoordinates(y, x.Length, destination, nameof(y));
        Points2D(instanceSeed, x, y, destination[..x.Length]);
    }

    /// <summary>Evaluates two-dimensional noise on a grid.</summary>
    /// <param name="x">The first coordinate of the first point.</param>
    /// <param name="y">The second coordinate of the first point.</param>
    /// <param name="stepX">The distance between two points along the first axis.</param>
    /// <param name="stepY">The distance between two points along the second axis.</param>
    /// <param name="countX">The number of points along the first axis.</param>
    /// <param name="countY">The number of points along the second axis.</param>
    /// <param name="destination">
    /// Receives the values, row by row: value number i + countX * j is the one of
    /// Evaluate(x + (i * stepX), y + (j * stepY)).
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">A count is negative.</exception>
    /// <exception cref="ArgumentException">The destination is shorter than the grid.</exception>
    /// <exception cref="IndexOutOfRangeException">
    /// A point is one that the single call refuses. Values before it may already be written.
    /// </exception>
    public void EvaluateGrid(double x, double y, double stepX, double stepY, int countX, int countY, Span<double> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(countX);
        ArgumentOutOfRangeException.ThrowIfNegative(countY);
        CheckPoints((long)countX * countY, destination);
        if (countX != 0 && countY != 0)
        {
            var line = new GridLine { Seed = instanceSeed, Dimensions = Components2D, X = x, StepX = stepX };
            var shape = new GridShape { Y = y, StepY = stepY, CountX = countX, CountY = countY, CountZ = 1 };
            Grid(line, ref shape, destination[..(countX * countY)]);
        }
    }

    private static void CheckPoints(long points, Span<double> destination)
    {
        if (points > destination.Length)
        {
            throw new ArgumentException("The destination is shorter than the number of points.", nameof(destination));
        }
    }

    private static void CheckCoordinates(ReadOnlySpan<double> coordinates, int points, Span<double> destination, string name)
    {
        if (coordinates.Length != points)
        {
            throw new ArgumentException("The coordinate spans must have the same length.", name);
        }

        if (coordinates.Overlaps(destination[..points], out int offset) && offset != 0)
        {
            throw new ArgumentException("The destination must not overlap a coordinate span at another position.", name);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Load(ReadOnlySpan<double> source, int at)
    {
        return Vector256.Create(source.Slice(at, Vector256<double>.Count));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<double> values, Span<double> destination, int at)
    {
        values.CopyTo(destination.Slice(at, Vector256<double>.Count));
    }

    /// <summary>The first four lanes' numbers: 0, 1, 2 and 3.</summary>
    private static Vector256<double> Counting
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector256<double>.Indices;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Bits(Vector256<double> whole)
    {
        // Whole numbers of the int range as integers: the low 32 bits of each lane are the int.
        return (whole + Vector256.Create(IntegerBits)).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Bits128(Vector128<double> whole)
    {
        return (whole + Vector128.Create(IntegerBits)).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Multiply(Vector256<ulong> a, Vector256<ulong> b)
    {
        // The 64-bit products of the low halves of the lanes.
        return Avx2.IsSupported
            ? Avx2.Multiply(a.AsUInt32(), b.AsUInt32())
            : Vector256.Create(MultiplyLow(a.GetLower(), b.GetLower()), MultiplyLow(a.GetUpper(), b.GetUpper()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Mix(ref Vector256<ulong> a, ref Vector256<ulong> b, Vector256<ulong> word)
    {
        // Round, on every processor.
        Vector256<ulong> product = Multiply(a ^ word, Vector256.Create((ulong)HashMultiplier));

        // The high half of each product comes down into the low half, which is all that the next round reads. On x64 a
        // shuffle does it on a part of the processor that the multiplications leave free.
        a = b ^ (Avx2.IsSupported ? Avx2.Shuffle(product.AsUInt32(), HighHalves).AsUInt64() : product >>> 32);
        b = product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> ShiftRight(Vector256<ulong> values, Vector256<ulong> counts)
    {
        // Each lane by its own count, which is below 64.
        if (Avx2.IsSupported)
        {
            return Avx2.ShiftRightLogicalVariable(values, counts);
        }

        if (AdvSimd.IsSupported)
        {
            Vector256<long> down = -counts.AsInt64();
            return Vector256.Create(AdvSimd.ShiftLogical(values.GetLower(), down.GetLower()), AdvSimd.ShiftLogical(values.GetUpper(), down.GetUpper()));
        }

        return Vector256.Create(values[0] >> (int)counts[0], values[1] >> (int)counts[1], values[2] >> (int)counts[2], values[3] >> (int)counts[3]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong OrShifted(Vector256<ulong> values, Vector256<ulong> counts)
    {
        // The lanes, each shifted left by its count, put together.
        if (Avx2.IsSupported)
        {
            Vector256<ulong> placed = Avx2.ShiftLeftLogicalVariable(values, counts);
            Vector128<ulong> half = placed.GetLower() | placed.GetUpper();
            return half.ToScalar() | half.GetElement(1);
        }

        return (values[0] << (int)counts[0]) | (values[1] << (int)counts[1]) | (values[2] << (int)counts[2]) | (values[3] << (int)counts[3]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> MultiplyHash(Vector256<ulong> a)
    {
        return Avx2.Multiply(a.AsUInt32(), Vector256.Create(HashMultiplier));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepPreXor(ref Vector256<ulong> a, ref Vector256<ulong> b, Vector256<ulong> word)
    {
        // Pre-XORs word into the next state while MultiplyHash runs in parallel.
        Vector256<ulong> product = MultiplyHash(a);
        a = b ^ word ^ Avx2.Shuffle(product.AsUInt32(), HighHalves).AsUInt64();
        b = product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Step4PreXor(
        ref Vector256<ulong> a,
        ref Vector256<ulong> b,
        ref Vector256<ulong> c,
        ref Vector256<ulong> d,
        ref Vector256<ulong> b0,
        ref Vector256<ulong> b1,
        ref Vector256<ulong> b2,
        ref Vector256<ulong> b3,
        Vector256<ulong> word)
    {
        StepPreXor(ref a, ref b0, word);
        StepPreXor(ref b, ref b1, word);
        StepPreXor(ref c, ref b2, word);
        StepPreXor(ref d, ref b3, word);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Finish4PreXor(
        long seed,
        ref Vector256<ulong> a,
        ref Vector256<ulong> b,
        ref Vector256<ulong> c,
        ref Vector256<ulong> d,
        Vector256<ulong> b0,
        Vector256<ulong> b1,
        Vector256<ulong> b2,
        Vector256<ulong> b3)
    {
        // On entry a..d already hold the last coordinate word XORed in.
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashBeforeSeed1));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashBeforeSeed2));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)(HashAfterSeed1 ^ unchecked((uint)seed))));
        var seedHigh = Vector256.Create(unchecked((ulong)seed) >> 32);
        b0 ^= seedHigh;
        b1 ^= seedHigh;
        b2 ^= seedHigh;
        b3 ^= seedHigh;
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashAfterSeed2));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashAfterSeed3));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashAfterSeed4));
        Step4PreXor(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector256.Create((ulong)HashAfterSeed5));
        Vector256<ulong> last = MultiplyHash(a);
        a = b0 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
        last = MultiplyHash(b);
        b = b1 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
        last = MultiplyHash(c);
        c = b2 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
        last = MultiplyHash(d);
        d = b3 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Finish2PreXor(
        long seed,
        ref Vector256<ulong> a,
        ref Vector256<ulong> b,
        Vector256<ulong> b0,
        Vector256<ulong> b1)
    {
        // On entry a and b already hold the last coordinate word XORed in.
        var w1 = Vector256.Create((ulong)HashBeforeSeed1);
        StepPreXor(ref a, ref b0, w1);
        StepPreXor(ref b, ref b1, w1);
        var w2 = Vector256.Create((ulong)HashBeforeSeed2);
        StepPreXor(ref a, ref b0, w2);
        StepPreXor(ref b, ref b1, w2);
        var ws = Vector256.Create((ulong)(HashAfterSeed1 ^ unchecked((uint)seed)));
        StepPreXor(ref a, ref b0, ws);
        StepPreXor(ref b, ref b1, ws);
        var seedHigh = Vector256.Create(unchecked((ulong)seed) >> 32);
        b0 ^= seedHigh;
        b1 ^= seedHigh;
        var w3 = Vector256.Create((ulong)HashAfterSeed2);
        StepPreXor(ref a, ref b0, w3);
        StepPreXor(ref b, ref b1, w3);
        var w4 = Vector256.Create((ulong)HashAfterSeed3);
        StepPreXor(ref a, ref b0, w4);
        StepPreXor(ref b, ref b1, w4);
        var w5 = Vector256.Create((ulong)HashAfterSeed4);
        StepPreXor(ref a, ref b0, w5);
        StepPreXor(ref b, ref b1, w5);
        var w6 = Vector256.Create((ulong)HashAfterSeed5);
        StepPreXor(ref a, ref b0, w6);
        StepPreXor(ref b, ref b1, w6);
        Vector256<ulong> last = MultiplyHash(a);
        a = b0 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
        last = MultiplyHash(b);
        b = b1 ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Finish1PreXor(long seed, Vector256<ulong> a, Vector256<ulong> b)
    {
        // On entry a already holds the last coordinate word XORed in.
        StepPreXor(ref a, ref b, Vector256.Create((ulong)HashBeforeSeed1));
        StepPreXor(ref a, ref b, Vector256.Create((ulong)HashBeforeSeed2));
        StepPreXor(ref a, ref b, Vector256.Create((ulong)(HashAfterSeed1 ^ unchecked((uint)seed))));
        b ^= Vector256.Create(unchecked((ulong)seed) >> 32);
        StepPreXor(ref a, ref b, Vector256.Create((ulong)HashAfterSeed2));
        StepPreXor(ref a, ref b, Vector256.Create((ulong)HashAfterSeed3));
        StepPreXor(ref a, ref b, Vector256.Create((ulong)HashAfterSeed4));
        StepPreXor(ref a, ref b, Vector256.Create((ulong)HashAfterSeed5));
        Vector256<ulong> last = MultiplyHash(a);
        return b ^ Avx2.Shuffle(last.AsUInt32(), HighHalves).AsUInt64() ^ last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> MultiplyHash128(Vector128<ulong> a)
    {
        return MultiplyLow(a, Vector128.Create((ulong)HashMultiplier));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> HighHalf128(Vector128<ulong> product)
    {
        return Sse2.IsSupported ? Sse2.Shuffle(product.AsUInt32(), HighHalves).AsUInt64() : product >>> 32;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepPreXor128(ref Vector128<ulong> a, ref Vector128<ulong> b, Vector128<ulong> word)
    {
        Vector128<ulong> product = MultiplyHash128(a);
        a = b ^ word ^ HighHalf128(product);
        b = product;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Step4PreXor128(
        ref Vector128<ulong> a,
        ref Vector128<ulong> b,
        ref Vector128<ulong> c,
        ref Vector128<ulong> d,
        ref Vector128<ulong> b0,
        ref Vector128<ulong> b1,
        ref Vector128<ulong> b2,
        ref Vector128<ulong> b3,
        Vector128<ulong> word)
    {
        StepPreXor128(ref a, ref b0, word);
        StepPreXor128(ref b, ref b1, word);
        StepPreXor128(ref c, ref b2, word);
        StepPreXor128(ref d, ref b3, word);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Finish4PreXor128(
        long seed,
        ref Vector128<ulong> a,
        ref Vector128<ulong> b,
        ref Vector128<ulong> c,
        ref Vector128<ulong> d,
        Vector128<ulong> b0,
        Vector128<ulong> b1,
        Vector128<ulong> b2,
        Vector128<ulong> b3)
    {
        Step4PreXor128(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector128.Create((ulong)HashBeforeSeed1));
        Step4PreXor128(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector128.Create((ulong)HashBeforeSeed2));
        Step4PreXor128(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector128.Create((ulong)(HashAfterSeed1 ^ unchecked((uint)seed))));
        var seedHigh = Vector128.Create(unchecked((ulong)seed) >> 32);
        b0 ^= seedHigh;
        b1 ^= seedHigh;
        b2 ^= seedHigh;
        b3 ^= seedHigh;
        Step4PreXor128(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector128.Create((ulong)HashAfterSeed2));
        Step4PreXor128(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector128.Create((ulong)HashAfterSeed3));
        Step4PreXor128(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector128.Create((ulong)HashAfterSeed4));
        Step4PreXor128(ref a, ref b, ref c, ref d, ref b0, ref b1, ref b2, ref b3, Vector128.Create((ulong)HashAfterSeed5));
        Vector128<ulong> last = MultiplyHash128(a);
        a = b0 ^ HighHalf128(last) ^ last;
        last = MultiplyHash128(b);
        b = b1 ^ HighHalf128(last) ^ last;
        last = MultiplyHash128(c);
        c = b2 ^ HighHalf128(last) ^ last;
        last = MultiplyHash128(d);
        d = b3 ^ HighHalf128(last) ^ last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Finish2PreXor128(
        long seed,
        ref Vector128<ulong> a,
        ref Vector128<ulong> b,
        Vector128<ulong> b0,
        Vector128<ulong> b1)
    {
        var w1 = Vector128.Create((ulong)HashBeforeSeed1);
        StepPreXor128(ref a, ref b0, w1);
        StepPreXor128(ref b, ref b1, w1);
        var w2 = Vector128.Create((ulong)HashBeforeSeed2);
        StepPreXor128(ref a, ref b0, w2);
        StepPreXor128(ref b, ref b1, w2);
        var ws = Vector128.Create((ulong)(HashAfterSeed1 ^ unchecked((uint)seed)));
        StepPreXor128(ref a, ref b0, ws);
        StepPreXor128(ref b, ref b1, ws);
        var seedHigh = Vector128.Create(unchecked((ulong)seed) >> 32);
        b0 ^= seedHigh;
        b1 ^= seedHigh;
        var w3 = Vector128.Create((ulong)HashAfterSeed2);
        StepPreXor128(ref a, ref b0, w3);
        StepPreXor128(ref b, ref b1, w3);
        var w4 = Vector128.Create((ulong)HashAfterSeed3);
        StepPreXor128(ref a, ref b0, w4);
        StepPreXor128(ref b, ref b1, w4);
        var w5 = Vector128.Create((ulong)HashAfterSeed4);
        StepPreXor128(ref a, ref b0, w5);
        StepPreXor128(ref b, ref b1, w5);
        var w6 = Vector128.Create((ulong)HashAfterSeed5);
        StepPreXor128(ref a, ref b0, w6);
        StepPreXor128(ref b, ref b1, w6);
        Vector128<ulong> last = MultiplyHash128(a);
        a = b0 ^ HighHalf128(last) ^ last;
        last = MultiplyHash128(b);
        b = b1 ^ HighHalf128(last) ^ last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Finish1PreXor128(long seed, Vector128<ulong> a, Vector128<ulong> b)
    {
        StepPreXor128(ref a, ref b, Vector128.Create((ulong)HashBeforeSeed1));
        StepPreXor128(ref a, ref b, Vector128.Create((ulong)HashBeforeSeed2));
        StepPreXor128(ref a, ref b, Vector128.Create((ulong)(HashAfterSeed1 ^ unchecked((uint)seed))));
        b ^= Vector128.Create(unchecked((ulong)seed) >> 32);
        StepPreXor128(ref a, ref b, Vector128.Create((ulong)HashAfterSeed2));
        StepPreXor128(ref a, ref b, Vector128.Create((ulong)HashAfterSeed3));
        StepPreXor128(ref a, ref b, Vector128.Create((ulong)HashAfterSeed4));
        StepPreXor128(ref a, ref b, Vector128.Create((ulong)HashAfterSeed5));
        Vector128<ulong> last = MultiplyHash128(a);
        return b ^ HighHalf128(last) ^ last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose128(
        ref ulong start,
        int row0,
        int row1,
        out Vector128<double> column0,
        out Vector128<double> column1,
        out Vector128<ulong> column2,
        out Vector128<ulong> column3)
    {
        Vector128<double> first = Vector128.LoadUnsafe(ref start, (nuint)row0).AsDouble();
        Vector128<double> second = Vector128.LoadUnsafe(ref start, (nuint)row1).AsDouble();
        column0 = UnpackLow(first, second);
        column1 = UnpackHigh(first, second);
        first = Vector128.LoadUnsafe(ref start, (nuint)(row0 + 2)).AsDouble();
        second = Vector128.LoadUnsafe(ref start, (nuint)(row1 + 2)).AsDouble();
        column2 = UnpackLow(first, second).AsUInt64();
        column3 = UnpackHigh(first, second).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose128(
        ref ulong start,
        int row0,
        int row1,
        out Vector128<double> column0,
        out Vector128<double> column1,
        out Vector128<double> column2,
        out Vector128<double> column3)
    {
        Vector128<double> first = Vector128.LoadUnsafe(ref start, (nuint)row0).AsDouble();
        Vector128<double> second = Vector128.LoadUnsafe(ref start, (nuint)row1).AsDouble();
        column0 = UnpackLow(first, second);
        column1 = UnpackHigh(first, second);
        first = Vector128.LoadUnsafe(ref start, (nuint)(row0 + 2)).AsDouble();
        second = Vector128.LoadUnsafe(ref start, (nuint)(row1 + 2)).AsDouble();
        column2 = UnpackLow(first, second);
        column3 = UnpackHigh(first, second);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose3_128(
        ref double start,
        int row0,
        int row1,
        out Vector128<double> column0,
        out Vector128<double> column1,
        out Vector128<double> column2)
    {
        var first = Vector128.LoadUnsafe(ref start, (nuint)row0);
        var second = Vector128.LoadUnsafe(ref start, (nuint)row1);
        column0 = UnpackLow(first, second);
        column1 = UnpackHigh(first, second);
        first = Vector128.LoadUnsafe(ref start, (nuint)(row0 + 2));
        second = Vector128.LoadUnsafe(ref start, (nuint)(row1 + 2));
        column2 = UnpackLow(first, second);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(
        ref ulong start,
        int row0,
        int row1,
        int row2,
        int row3,
        out Vector256<double> column0,
        out Vector256<double> column1,
        out Vector256<ulong> column2,
        out Vector256<ulong> column3)
    {
        Vector256<double> first = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)row0), Vector128.LoadUnsafe(ref start, (nuint)row2)).AsDouble();
        Vector256<double> second = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)row1), Vector128.LoadUnsafe(ref start, (nuint)row3)).AsDouble();
        column0 = UnpackLow(first, second);
        column1 = UnpackHigh(first, second);
        first = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)(row0 + 2)), Vector128.LoadUnsafe(ref start, (nuint)(row2 + 2))).AsDouble();
        second = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)(row1 + 2)), Vector128.LoadUnsafe(ref start, (nuint)(row3 + 2))).AsDouble();
        column2 = UnpackLow(first, second).AsUInt64();
        column3 = UnpackHigh(first, second).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(
        ref ulong start,
        int row0,
        int row1,
        int row2,
        int row3,
        out Vector256<double> column0,
        out Vector256<double> column1,
        out Vector256<double> column2,
        out Vector256<double> column3)
    {
        Vector256<double> first = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)row0), Vector128.LoadUnsafe(ref start, (nuint)row2)).AsDouble();
        Vector256<double> second = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)row1), Vector128.LoadUnsafe(ref start, (nuint)row3)).AsDouble();
        column0 = UnpackLow(first, second);
        column1 = UnpackHigh(first, second);
        first = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)(row0 + 2)), Vector128.LoadUnsafe(ref start, (nuint)(row2 + 2))).AsDouble();
        second = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)(row1 + 2)), Vector128.LoadUnsafe(ref start, (nuint)(row3 + 2))).AsDouble();
        column2 = UnpackLow(first, second);
        column3 = UnpackHigh(first, second);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(
        ReadOnlySpan<double> table,
        int row0,
        int row1,
        int row2,
        int row3,
        out Vector256<double> column0,
        out Vector256<double> column1,
        out Vector256<double> column2,
        out Vector256<double> column3)
    {
        // Four rows of four numbers, one row for each lane, as four vectors: column n holds number n of every row.
        ref double start = ref MemoryMarshal.GetReference(table);
        var first = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)row0), Vector128.LoadUnsafe(ref start, (nuint)row2));
        var second = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)row1), Vector128.LoadUnsafe(ref start, (nuint)row3));
        column0 = UnpackLow(first, second);
        column1 = UnpackHigh(first, second);
        first = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)(row0 + 2)), Vector128.LoadUnsafe(ref start, (nuint)(row2 + 2)));
        second = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)(row1 + 2)), Vector128.LoadUnsafe(ref start, (nuint)(row3 + 2)));
        column2 = UnpackLow(first, second);
        column3 = UnpackHigh(first, second);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose3(
        ref double start,
        int row0,
        int row1,
        int row2,
        int row3,
        out Vector256<double> column0,
        out Vector256<double> column1,
        out Vector256<double> column2)
    {
        var first = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)row0), Vector128.LoadUnsafe(ref start, (nuint)row2));
        var second = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)row1), Vector128.LoadUnsafe(ref start, (nuint)row3));
        column0 = UnpackLow(first, second);
        column1 = UnpackHigh(first, second);
        first = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)(row0 + 2)), Vector128.LoadUnsafe(ref start, (nuint)(row2 + 2)));
        second = Vector256.Create(Vector128.LoadUnsafe(ref start, (nuint)(row1 + 2)), Vector128.LoadUnsafe(ref start, (nuint)(row3 + 2)));
        column2 = UnpackLow(first, second);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> UnpackLow(Vector256<double> a, Vector256<double> b)
    {
        // a0, b0, a2, b2.
        return Avx.IsSupported
            ? Avx.UnpackLow(a, b)
            : Vector256.Create(UnpackLow(a.GetLower(), b.GetLower()), UnpackLow(a.GetUpper(), b.GetUpper()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> UnpackLow(Vector128<double> a, Vector128<double> b)
    {
        if (Sse2.IsSupported)
        {
            return Sse2.UnpackLow(a, b);
        }

        var result = Vector128.Create(a[0], b[0]);
        if (AdvSimd.Arm64.IsSupported)
        {
            result = AdvSimd.Arm64.ZipLow(a, b);
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> UnpackHigh(Vector256<double> a, Vector256<double> b)
    {
        // a1, b1, a3, b3.
        return Avx.IsSupported
            ? Avx.UnpackHigh(a, b)
            : Vector256.Create(UnpackHigh(a.GetLower(), b.GetLower()), UnpackHigh(a.GetUpper(), b.GetUpper()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> UnpackHigh(Vector128<double> a, Vector128<double> b)
    {
        if (Sse2.IsSupported)
        {
            return Sse2.UnpackHigh(a, b);
        }

        var result = Vector128.Create(a[1], b[1]);
        if (AdvSimd.Arm64.IsSupported)
        {
            result = AdvSimd.Arm64.ZipHigh(a, b);
        }

        return result;
    }
}
