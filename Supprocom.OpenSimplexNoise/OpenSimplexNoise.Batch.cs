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
        return AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b) : Vector128.Create(a[0], b[0]);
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
        return AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b) : Vector128.Create(a[1], b[1]);
    }
}
