using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    private const int MruSlotBits3D = 8;
    private const int SlotShift3D = 3;

    /// <summary>Padding applied to box fraction endpoints when building a 3D skip-run union mask.</summary>
    // UGG override: UGG7001
    // Why: Slightly widens the conservative lattice-point mask near box boundaries; changes speed and no value.
    private const double BoxEdgeEps3D = 1e-8;

    /// <summary>Maximum consecutive scalar skew checks after a 3D skip before handing off to vector scanning.</summary>
    // UGG override: UGG7001
    // Why: Only decides when to switch from scalar boundary stepping to vector skew checks, changing speed and no value.
    private const int MaxScalarTailSteps3D = 3;

    /// <summary>Reciprocal of (1 + STRETCH_3D) for analytic 3D run-skip bounds.</summary>
    // UGG override: UGG7001
    // Why: Derived from STRETCH_3D to bound analytic run skips; another value changes skip distance and no noise value.
    private const double InvStretchFactorX3D = 1.0 / (1.0 + STRETCH_3D);
    /// <summary>Reciprocal of STRETCH_3D for analytic 3D run-skip bounds.</summary>
    // UGG override: UGG7001
    // Why: Derived from STRETCH_3D to bound analytic run skips; another value changes skip distance and no noise value.
    private const double InvStretchFactorYZ3D = 1.0 / STRETCH_3D;
    private const double HalfFactor3D = 0.5;
    private const int BoxRangeShiftY3D = 4;
    private const int BoxRangeShiftZ3D = 6;
    private const ulong NibbleMask3D = 0xFUL;

    /// <summary>RowConstants3D x offsets in structure-of-arrays layout (44 doubles, multiple of 4).</summary>
    private static ReadOnlySpan<double> RowCx44 =>
    [
        1.3333333333333333, 1.0, 0.6666666666666667, 1.0,
        0.6666666666666667, 0.33333333333333337, 0.6666666666666667, 0.33333333333333337,
        0.3333333333333333, -0.0, -0.3333333333333333, 0.3333333333333333,
        -0.0, -0.3333333333333333, -0.6666666666666666, -0.0,
        -0.3333333333333333, -0.6666666666666666, -1.0, -0.3333333333333333,
        -0.6666666666666666, -1.0, -1.0, -1.3333333333333333,
        -1.6666666666666665, -1.0, -1.3333333333333333, -1.6666666666666665,
        -2.0, -1.3333333333333333, -1.6666666666666665, -2.0,
        -2.333333333333333, -1.6666666666666665, -2.0, -2.333333333333333,
        -2.3333333333333335, -2.6666666666666665, -2.3333333333333335, -2.6666666666666665,
        -3.0, -2.6666666666666665, -3.0, -3.333333333333333,
    ];

    /// <summary>RowConstants3D y offsets in structure-of-arrays layout (44 doubles, multiple of 4).</summary>
    private static ReadOnlySpan<double> RowCy44 =>
    [
        0.3333333333333333, -0.0, -0.3333333333333333, -1.0,
        -1.3333333333333333, -1.6666666666666665, -2.3333333333333335, -2.6666666666666665,
        1.3333333333333333, 1.0, 0.6666666666666667, 0.3333333333333333,
        -0.0, -0.3333333333333333, -0.6666666666666666, -1.0,
        -1.3333333333333333, -1.6666666666666665, -2.0, -2.3333333333333335,
        -2.6666666666666665, -3.0, 1.0, 0.6666666666666667,
        0.33333333333333337, -0.0, -0.3333333333333333, -0.6666666666666666,
        -1.0, -1.3333333333333333, -1.6666666666666665, -2.0,
        -2.333333333333333, -2.6666666666666665, -3.0, -3.333333333333333,
        0.6666666666666667, 0.33333333333333337, -0.3333333333333333, -0.6666666666666666,
        -1.0, -1.6666666666666665, -2.0, -2.333333333333333,
    ];

    /// <summary>RowConstants3D z offsets in structure-of-arrays layout (44 doubles, multiple of 4).</summary>
    private static ReadOnlySpan<double> RowCz44 =>
    [
        0.3333333333333333, -1.0, -2.3333333333333335, -0.0,
        -1.3333333333333333, -2.6666666666666665, -0.3333333333333333, -1.6666666666666665,
        0.3333333333333333, -1.0, -2.3333333333333335, 1.3333333333333333,
        -0.0, -1.3333333333333333, -2.6666666666666665, 1.0,
        -0.3333333333333333, -1.6666666666666665, -3.0, 0.6666666666666667,
        -0.6666666666666666, -2.0, -0.0, -1.3333333333333333,
        -2.6666666666666665, 1.0, -0.3333333333333333, -1.6666666666666665,
        -3.0, 0.6666666666666667, -0.6666666666666666, -2.0,
        -3.333333333333333, 0.33333333333333337, -1.0, -2.333333333333333,
        -0.3333333333333333, -1.6666666666666665, 0.6666666666666667, -0.6666666666666666,
        -2.0, 0.33333333333333337, -1.0, -2.333333333333333,
    ];

    /// <summary>Union of BoxPoints3D over x-intervals [x0..x1] indexed by (bz &lt;&lt; 6) | (by &lt;&lt; 4) | (x0 &lt;&lt; 2) | x1.</summary>
    private static ReadOnlySpan<ulong> BoxRangeX3D =>
    [
        0x000000000641BB0BUL, 0x000000006EC1BB0BUL, 0x000000006EC1BB0BUL, 0x000000D06EC1BB0BUL, 0x0000000000000000UL, 0x000000006EC1B200UL, 0x000000006EC1B200UL, 0x000000D06EC1B200UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x000000006EC13000UL, 0x000000D06EC13000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x000000D06EC13000UL,
        0x000000006603B01AUL, 0x000000006E03B01AUL, 0x000000006E03B01AUL, 0x000000806E03B01AUL, 0x0000000000000000UL, 0x000000006E03B000UL, 0x000000006E03B000UL, 0x000000806E03B000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x000000006E033000UL, 0x000000806E033000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x000000806C033000UL,
        0x000000006403B018UL, 0x000000006C03B018UL, 0x000000006C03B018UL, 0x00000080EC03B018UL, 0x0000000000000000UL, 0x000000006C03B000UL, 0x000000006C03B000UL, 0x00000080EC03B000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x000000006C033000UL, 0x00000080EC033000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000080EC032000UL,
        0x00000000641BB058UL, 0x000000006C1BB058UL, 0x00000000EC1BB058UL, 0x00000686EC1BB058UL, 0x0000000000000000UL, 0x000000006C133000UL, 0x00000000EC133000UL, 0x00000686EC133000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x00000000EC132000UL, 0x00000686EC132000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000686EC130000UL,
        0x000000000CC3321AUL, 0x000000004CC3321AUL, 0x000000004CC3321AUL, 0x000000804CC3321AUL, 0x0000000000000000UL, 0x000000004CC33200UL, 0x000000004CC33200UL, 0x000000804CC33200UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x000000004CC33000UL, 0x000000804CC33000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x000000804C833000UL,
        0x000000004C03301AUL, 0x000000004C03301AUL, 0x000000004C03301AUL, 0x00000080CC03301AUL, 0x0000000000000000UL, 0x000000004C033000UL, 0x000000004C033000UL, 0x00000080CC033000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x000000004C033000UL, 0x00000080CC033000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000080CC032000UL,
        0x000000004C033018UL, 0x000000004C033018UL, 0x00000000CC033018UL, 0x00000480CC033018UL, 0x0000000000000000UL, 0x000000004C033000UL, 0x00000000CC033000UL, 0x00000480CC033000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x00000000CC032000UL, 0x00000480CC032000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000480CC032000UL,
        0x000000004C133010UL, 0x00000000CC133010UL, 0x00000004CC133010UL, 0x00000484CC133010UL, 0x0000000000000000UL, 0x00000000CC132000UL, 0x00000004CC132000UL, 0x00000484CC132000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x00000004CC132000UL, 0x00000484CC132000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000484CC130000UL,
        0x000000000C833212UL, 0x000000004C833212UL, 0x000000004C833212UL, 0x00000080CC833212UL, 0x0000000000000000UL, 0x000000004C833200UL, 0x000000004C833200UL, 0x00000080CC833200UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x000000004C833000UL, 0x00000080CC833000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000080CC832000UL,
        0x000000004C033012UL, 0x000000004C033012UL, 0x00000000CC033012UL, 0x00000180CC033012UL, 0x0000000000000000UL, 0x000000004C033000UL, 0x00000000CC033000UL, 0x00000180CC033000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x00000000CC032000UL, 0x00000180CC032000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000180CC032000UL,
        0x000000004C033010UL, 0x00000000CC033010UL, 0x00000000CC033010UL, 0x00000580CC033010UL, 0x0000000000000000UL, 0x00000000CC032000UL, 0x00000000CC032000UL, 0x00000580CC032000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x00000000CC032000UL, 0x00000580CC032000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000580CC032000UL,
        0x00000000CC132010UL, 0x00000000CC332010UL, 0x00000004CC332010UL, 0x00000584CC332010UL, 0x0000000000000000UL, 0x00000000CC332000UL, 0x00000004CC332000UL, 0x00000584CC332000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x00000004CC332000UL, 0x00000584CC332000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000584CC330000UL,
        0x000000000C837616UL, 0x000000004C837616UL, 0x00000000CC837616UL, 0x000001A0DD837616UL, 0x0000000000000000UL, 0x000000004C837000UL, 0x00000000CC837000UL, 0x000001A0DD837000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x00000000CC836000UL, 0x000001A0DD836000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x000001A0DD826000UL,
        0x000000004C037010UL, 0x00000000CC037010UL, 0x00000000DC037010UL, 0x00000180DC037010UL, 0x0000000000000000UL, 0x00000000CC036000UL, 0x00000000DC036000UL, 0x00000180DC036000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x00000000DC036000UL, 0x00000180DC036000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000180DC026000UL,
        0x00000000CC036010UL, 0x00000000CC076010UL, 0x00000000DC076010UL, 0x00000580DC076010UL, 0x0000000000000000UL, 0x00000000CC076000UL, 0x00000000DC076000UL, 0x00000580DC076000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x00000000DC076000UL, 0x00000580DC076000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000580DC066000UL,
        0x00000000C83760B0UL, 0x00000000C83760B0UL, 0x00000004D83760B0UL, 0x00000D0DD83760B0UL, 0x0000000000000000UL, 0x00000000C8376000UL, 0x00000004D8376000UL, 0x00000D0DD8376000UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x00000004D8376000UL, 0x00000D0DD8376000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x00000D0DD8260000UL,
    ];

    [SkipLocalsInit]
    private static void Grid3D(ref GridLine line, ref GridShape shape, Span<double> destination)
    {
        GridCell last = default;
        last.X = double.NaN;
        Span<GridCell3D> cells = stackalloc GridCell3D[GridCells3D];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i].X = double.NaN;
        }

        Span<SliceCacheEntry3D> slices = stackalloc SliceCacheEntry3D[SliceCache3D];
        for (int i = 0; i < slices.Length; i++)
        {
            slices[i].Slice.CellX = double.NaN;
        }

        Span<double> xsBuffer = stackalloc double[ChunkSamples + Vector256<double>.Count];
        bool useRuns = Math.Abs(line.StepX) <= LargestRunStep3D;
        bool prefilled = useRuns && shape.CountX <= ChunkSamples;
        if (prefilled)
        {
            FillXs(line.X, line.StepX, 0, shape.CountX, xsBuffer);
        }

        double invStep = 1.0 / line.StepX;
        double invSlopeX = invStep * InvStretchFactorX3D;
        double invSlopeYZ = invStep * InvStretchFactorYZ3D;
        bool canSkipStep = double.IsFinite(invStep) && double.IsFinite(invSlopeX) && double.IsFinite(invSlopeYZ);
        var ctx = new Grid3DContext(in line, invStep, invSlopeX, invSlopeYZ, canSkipStep, cells, slices, xsBuffer);
        int countZ = destination.Length / shape.CountX / shape.CountY;
        int rowBase = 0;

        for (int k = 0; k < countZ; k++)
        {
            ctx.Line.Z = shape.Z + (k * shape.StepZ);
            ctx.ZBits = BitConverter.DoubleToInt64Bits(ctx.Line.Z);
            bool canSkipZ = ctx.CanSkipStep && Math.Abs(ctx.Line.Z) <= SafeCoordLimit;
            for (int j = 0; j < shape.CountY; j++)
            {
                ctx.Line.Y = shape.Y + (j * shape.StepY);
                ctx.CanSkipRow = canSkipZ && Math.Abs(ctx.Line.Y) <= SafeCoordLimit;
                Span<double> values = destination.Slice(rowBase, shape.CountX);
                rowBase += shape.CountX;
                RunChunks3D(ref ctx, useRuns, prefilled, values, ref last);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunChunks3D(
        ref Grid3DContext ctx,
        bool useRuns,
        bool prefilled,
        Span<double> values,
        ref GridCell last)
    {
        for (int first = 0; first < values.Length; first += ChunkSamples)
        {
            // UGG override: UGG3104
            // Why: The row is taken a chunk at a time, and the next turn of the loop takes what is past this one.
            Span<double> chunk = values.Slice(first, Math.Min(ChunkSamples, values.Length - first));
            ctx.Line.First = first;
            if (useRuns && !prefilled)
            {
                FillXs(ctx.Line.X, ctx.Line.StepX, first, chunk.Length, ctx.Xs);
            }

            bool ran = useRuns && (Avx2.IsSupported
                ? Runs3D(ref ctx, chunk)
                : Runs3D128(ref ctx, chunk));
            if (!ran)
            {
                Row(ref ctx.Line, chunk, ref last);
            }
        }
    }

    private static bool Runs3D(ref Grid3DContext ctx, Span<double> destination)
    {
        return ctx.CanSkipRow
            ? Runs3DFast(ref ctx, destination)
            : Runs3DVector(ref ctx, 0, 0, double.NaN, double.NaN, double.NaN, 0, destination);
    }

    private static bool Runs3DFast(ref Grid3DContext ctx, Span<double> destination)
    {
        int length = destination.Length;
        ref double xsRef = ref MemoryMarshal.GetReference(ctx.Xs);
        ref ulong boxRef = ref MemoryMarshal.GetReference(BoxPoints3D);
        ref ulong rangeRef = ref MemoryMarshal.GetReference(BoxRangeX3D);
        double x0 = Unsafe.Add(ref xsRef, 0);
        if (Math.Abs(x0) > SafeCoordLimit)
        {
            return Runs3DVector(ref ctx, 0, 0, double.NaN, double.NaN, double.NaN, 0, destination);
        }

        SkewScalar3D(x0, ctx.Line.Y, ctx.Line.Z, out double sx, out double sy, out double sz, out double cellX, out double cellY, out double cellZ);
        int runStart = 0;
        ulong runMask = Unsafe.Add(ref boxRef, BoxIndex3DScalar(sx - cellX, sy - cellY, sz - cellZ));

        while (true)
        {
            bool skipped = TrySkipRun3D(ref ctx, ref xsRef, ref rangeRef, runStart, length, cellX, cellY, cellZ, sx, sy, sz, out int pos, out ulong skipMask);
            runMask |= skipMask;
            int tail = ScanScalarTail3D(ref ctx, ref xsRef, ref boxRef, ref rangeRef, length, skipped, ref pos, ref sx, ref sy, ref sz, cellX, cellY, cellZ, ref runMask, out double nextX, out double nextY, out double nextZ);
            // UGG override: UGG3103, UGG7001
            // Why: Return code 0 means the run reached the end of the row; 1 means a cell transition; -1 hands off to Runs3DVector.
            if (tail == 0)
            {
                Run3D256(ref ctx, runStart, length, cellX, cellY, cellZ, runMask, destination);
                return true;
            }

            if (tail < 0)
            {
                return Runs3DVector(ref ctx, pos, runStart, cellX, cellY, cellZ, runMask, destination);
            }

            Run3D256(ref ctx, runStart, pos, cellX, cellY, cellZ, runMask, destination);
            runStart = pos;
            (cellX, cellY, cellZ) = (nextX, nextY, nextZ);
            runMask = Unsafe.Add(ref boxRef, BoxIndex3DScalar(sx - cellX, sy - cellY, sz - cellZ));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ScanScalarTail3D(
        ref Grid3DContext ctx,
        ref double xsRef,
        ref ulong boxRef,
        ref ulong rangeRef,
        int length,
        bool skipped,
        ref int pos,
        ref double sx,
        ref double sy,
        ref double sz,
        double cellX,
        double cellY,
        double cellZ,
        ref ulong runMask,
        out double nextX,
        out double nextY,
        out double nextZ)
    {
        int steps = 0;
        nextX = 0.0;
        nextY = 0.0;
        nextZ = 0.0;

        while (pos < length)
        {
            double xp = Unsafe.Add(ref xsRef, pos);
            // UGG override: UGG3103
            // Why: Outside SafeCoordLimit the loop hands off to Runs3DVector, which checks every sample's range.
            if (Math.Abs(xp) > SafeCoordLimit)
            {
                return -1;
            }

            SkewScalar3D(xp, ctx.Line.Y, ctx.Line.Z, out sx, out sy, out sz, out nextX, out nextY, out nextZ);
            // UGG override: UGG3103
            // Why: Cell boundary detected; caller flushes the completed run and starts the next cell.
            if (nextX != cellX || nextY != cellY || nextZ != cellZ)
            {
                return 1;
            }

            runMask |= Unsafe.Add(ref boxRef, BoxIndex3DScalar(sx - cellX, sy - cellY, sz - cellZ));
            steps++;
            // UGG override: UGG3105, UGG7001
            // Why: Retries one analytic skip after stepping past an integer cell boundary; otherwise continues scalar stepping.
            if (!skipped && steps == 1 && TrySkipRun3D(ref ctx, ref xsRef, ref rangeRef, pos, length, cellX, cellY, cellZ, sx, sy, sz, out int retryEnd, out ulong retryMask))
            {
                skipped = true;
                runMask |= retryMask;
                pos = retryEnd;
                steps = 0;
                continue;
            }

            pos++;
            // UGG override: UGG3103
            // Why: After MaxScalarTailSteps3D consecutive same-cell scalar steps, hand off to Runs3DVector.
            if (pos < length && steps >= MaxScalarTailSteps3D)
            {
                return -1;
            }
        }

        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SkewScalar3D(double x, double y, double z, out double sx, out double sy, out double sz, out double cellX, out double cellY, out double cellZ)
    {
        double stretch = (x + y + z) * STRETCH_3D;
        sx = x + stretch;
        sy = y + stretch;
        sz = z + stretch;
        cellX = Math.Floor(sx);
        cellY = Math.Floor(sy);
        cellZ = Math.Floor(sz);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BoxIndex3DScalar(double fx, double fy, double fz)
    {
        return BoxCoord3D(fx) | (BoxCoord3D(fy) << Components2D) | (BoxCoord3D(fz) << (Components2D + Components2D));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BoxCoord3D(double f)
    {
        int b = (int)(f * Boxes3D);
        // UGG override: UGG7001
        // Why: Clamps the box coordinate into [0, Boxes3D - 1] for table lookup.
        return b switch
        {
            < 0 => 0,
            >= Boxes3D => Boxes3D - 1,
            _ => b,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TrySkipRun3D(
        ref Grid3DContext ctx,
        ref double xsRef,
        ref ulong rangeRef,
        int at,
        int length,
        double cellX,
        double cellY,
        double cellZ,
        double sx0,
        double sy0,
        double sz0,
        out int safeEnd,
        out ulong rangeMask)
    {
        safeEnd = at + 1;
        rangeMask = 0;
        // UGG override: UGG3102
        // Why: A false return simply skips the analytic jump and lets ScanScalarTail3D step sample by sample.
        if (safeEnd >= length)
        {
            return false;
        }

        double loX = cellX + SafeSkewMargin;
        double hiX = cellX + (1.0 - SafeSkewMargin);
        double loY = cellY + SafeSkewMargin;
        double hiY = cellY + (1.0 - SafeSkewMargin);
        double loZ = cellZ + SafeSkewMargin;
        double hiZ = cellZ + (1.0 - SafeSkewMargin);
        if (sx0 >= loX && sx0 <= hiX && sy0 >= loY && sy0 <= hiY && sz0 >= loZ && sz0 <= hiZ)
        {
            bool positive = ctx.Line.StepX > 0.0;
            double dx = (positive ? hiX : loX) - sx0;
            double dy = (positive ? loY : hiY) - sy0;
            double dz = (positive ? loZ : hiZ) - sz0;
            double steps = Math.Min(Math.Min(dx * ctx.InvSlopeX, dy * ctx.InvSlopeYZ), dz * ctx.InvSlopeYZ);
            if (steps >= MinimumSkipSteps)
            {
                int candidate = at + (int)Math.Min(steps, length - at);
                double xEnd = Unsafe.Add(ref xsRef, candidate - 1);
                double stretchEnd = (xEnd + ctx.Line.Y + ctx.Line.Z) * STRETCH_3D;
                double sxe = xEnd + stretchEnd;
                double sye = ctx.Line.Y + stretchEnd;
                double sze = ctx.Line.Z + stretchEnd;
                // UGG override: UGG3103
                // Why: Confirms the candidate end coordinate stays safely within the cell margin before jumping.
                if (Math.Abs(xEnd) <= SafeCoordLimit && sxe >= loX && sxe <= hiX && sye >= loY && sye <= hiY && sze >= loZ && sze <= hiZ)
                {
                    safeEnd = candidate;
                    rangeMask = BoxRangeMask3D(ref rangeRef, sx0 - cellX, sy0 - cellY, sz0 - cellZ, sxe - cellX, sye - cellY, sze - cellZ);
                    return true;
                }
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong BoxRangeMask3D(ref ulong rangeRef, double fx0, double fy0, double fz0, double fxe, double fye, double fze)
    {
        double minFx = fx0 <= fxe ? fx0 : fxe;
        double maxFx = fx0 <= fxe ? fxe : fx0;
        double minFy = fy0 <= fye ? fy0 : fye;
        double maxFy = fy0 <= fye ? fye : fy0;
        double minFz = fz0 <= fze ? fz0 : fze;
        double maxFz = fz0 <= fze ? fze : fz0;
        int x0 = BoxCoord3D(minFx - BoxEdgeEps3D);
        int x1 = BoxCoord3D(maxFx + BoxEdgeEps3D);
        int y0 = BoxCoord3D(minFy - BoxEdgeEps3D);
        int y1 = BoxCoord3D(maxFy + BoxEdgeEps3D);
        int z0 = BoxCoord3D(minFz - BoxEdgeEps3D);
        int z1 = BoxCoord3D(maxFz + BoxEdgeEps3D);
        int xr = (x0 << Components2D) | x1;
        ulong mask = 0;
        for (int bz = z0; bz <= z1; bz++)
        {
            int zb = (bz << BoxRangeShiftZ3D) | xr;
            for (int by = y0; by <= y1; by++)
            {
                mask |= Unsafe.Add(ref rangeRef, zb | (by << BoxRangeShiftY3D));
            }
        }

        return mask;
    }

    private static bool Runs3DVector(ref Grid3DContext ctx, int startAt, int runStart, double cellX, double cellY, double cellZ, ulong runMask, Span<double> destination)
    {
        int width = Vector256<double>.Count;
        uint all = (1u << width) - 1;
        var y = Vector256.Create(ctx.Line.Y);
        var z = Vector256.Create(ctx.Line.Z);
        var runX = Vector256.Create(cellX);
        var runY = Vector256.Create(cellY);
        var runZ = Vector256.Create(cellZ);
        int length = destination.Length;
        ref ulong boxRef = ref MemoryMarshal.GetReference(BoxPoints3D);
        ref double xsRef = ref MemoryMarshal.GetReference(ctx.Xs);
        int at = startAt;

        if (at == 0 && length >= width)
        {
            if (!StartFirstVector3D(ref ctx, all, y, z, ref xsRef, ref boxRef, ref runX, ref runY, ref runZ, ref cellX, ref cellY, ref cellZ, ref runMask, ref runStart, destination))
            {
                return false;
            }

            at = width;
        }

        for (; at <= length - width; at += width)
        {
            var xs = Vector256.LoadUnsafe(ref xsRef, (nuint)at);
            Skew3DGrid(xs, y, z, out GridSkew3D skewed, out uint taken);
            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if (taken != all)
            {
                return false;
            }

            Vector128<uint> boxes = BoxIndices3D(ref skewed);
            uint others = all & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
            if (others == NoLane)
            {
                OrAllBoxes3D(ref boxRef, boxes, ref runMask);
            }
            else
            {
                AdvanceRun3D(ref ctx, at, all, others, ref skewed, boxes, ref boxRef, ref runX, ref runY, ref runZ, ref cellX, ref cellY, ref cellZ, ref runMask, ref runStart, destination);
            }
        }

        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
        if (at < length && !Runs3DTail(ref ctx, at, y, z, ref boxRef, ref runX, ref runY, ref runZ, ref cellX, ref cellY, ref cellZ, ref runMask, ref runStart, destination))
        {
            return false;
        }

        Run3D256(ref ctx, runStart, length, cellX, cellY, cellZ, runMask, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool StartFirstVector3D(
        ref Grid3DContext ctx,
        uint all,
        Vector256<double> y,
        Vector256<double> z,
        ref double xsRef,
        ref ulong boxRef,
        ref Vector256<double> runX,
        ref Vector256<double> runY,
        ref Vector256<double> runZ,
        ref double cellX,
        ref double cellY,
        ref double cellZ,
        ref ulong runMask,
        ref int runStart,
        Span<double> destination)
    {
        var xs = Vector256.LoadUnsafe(ref xsRef);
        Skew3DGrid(xs, y, z, out GridSkew3D skewed, out uint taken);
        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
        if (taken != all)
        {
            return false;
        }

        Vector128<uint> boxes = BoxIndices3D(ref skewed);
        cellX = skewed.CellX.ToScalar();
        cellY = skewed.CellY.ToScalar();
        cellZ = skewed.CellZ.ToScalar();
        (runX, runY, runZ) = (Vector256.Create(cellX), Vector256.Create(cellY), Vector256.Create(cellZ));
        runMask = Unsafe.Add(ref boxRef, (int)boxes.ToScalar());
        uint others = all & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
        if (others == NoLane)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.GetElement(Lane1))
                | Unsafe.Add(ref boxRef, (int)boxes.GetElement(Components2D))
                | Unsafe.Add(ref boxRef, (int)boxes.GetElement(Components3D));
        }
        else
        {
            AdvanceRun3D(ref ctx, 0, all & ~1u, others, ref skewed, boxes, ref boxRef, ref runX, ref runY, ref runZ, ref cellX, ref cellY, ref cellZ, ref runMask, ref runStart, destination);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Runs3DTail(
        ref Grid3DContext ctx,
        int fullEnd,
        Vector256<double> y,
        Vector256<double> z,
        ref ulong boxRef,
        ref Vector256<double> runX,
        ref Vector256<double> runY,
        ref Vector256<double> runZ,
        ref double cellX,
        ref double cellY,
        ref double cellZ,
        ref ulong runMask,
        ref int runStart,
        Span<double> destination)
    {
        uint used = (1u << (destination.Length - fullEnd)) - 1;
        var xs = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(ctx.Xs), (nuint)fullEnd);
        Skew3DGrid(xs, y, z, out GridSkew3D skewed, out uint taken);
        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
        if ((taken & used) != used)
        {
            return false;
        }

        Vector128<uint> boxes = BoxIndices3D(ref skewed);
        uint others = used & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
        AdvanceRun3D(ref ctx, fullEnd, used, others, ref skewed, boxes, ref boxRef, ref runX, ref runY, ref runZ, ref cellX, ref cellY, ref cellZ, ref runMask, ref runStart, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AdvanceRun3D(
        ref Grid3DContext ctx,
        int at,
        uint before,
        uint others,
        ref GridSkew3D skewed,
        Vector128<uint> boxes,
        ref ulong boxRef,
        ref Vector256<double> runX,
        ref Vector256<double> runY,
        ref Vector256<double> runZ,
        ref double cellX,
        ref double cellY,
        ref double cellZ,
        ref ulong runMask,
        ref int runStart,
        Span<double> destination)
    {
        uint used = before;
        while (others != 0)
        {
            int lane = BitOperations.TrailingZeroCount(others);
            OrBoxRange3D(ref boxRef, boxes, before, lane, ref runMask);
            if (at + lane > runStart)
            {
                Run3D256(ref ctx, runStart, at + lane, cellX, cellY, cellZ, runMask, destination);
            }

            runStart = at + lane;
            runMask = Unsafe.Add(ref boxRef, (int)Extract(boxes, lane));
            cellX = Extract(skewed.CellX, lane);
            cellY = Extract(skewed.CellY, lane);
            cellZ = Extract(skewed.CellZ, lane);
            (runX, runY, runZ) = (Vector256.Create(cellX), Vector256.Create(cellY), Vector256.Create(cellZ));
            before = used & ~((2u << lane) - 1);
            others = before & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
        }

        OrBoxRange3D(ref boxRef, boxes, before, Vector256<double>.Count, ref runMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew3DGrid(Vector256<double> x, Vector256<double> y, Vector256<double> z, out GridSkew3D skewed, out uint taken)
    {
        Vector256<double> stretch = (x + y + z) * Vector256.Create(STRETCH_3D);
        Vector256<double> xs = x + stretch;
        Vector256<double> ys = y + stretch;
        Vector256<double> zs = z + stretch;
        skewed = default;
        skewed.CellX = Vector256.Floor(xs);
        skewed.CellY = Vector256.Floor(ys);
        skewed.CellZ = Vector256.Floor(zs);
        Vector256<double> sum = skewed.CellX + skewed.CellY + skewed.CellZ + Vector256<double>.Zero;
        skewed.FractionX = xs - skewed.CellX;
        skewed.FractionY = ys - skewed.CellY;
        skewed.FractionZ = zs - skewed.CellZ;
        var limit = Vector256.Create(LaneLimit);
        taken = (Vector256.LessThan(Vector256.Abs(sum), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellX), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellY), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellZ), limit)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrAllBoxes3D(ref ulong boxRef, Vector128<uint> boxes, ref ulong runMask)
    {
        runMask |= Unsafe.Add(ref boxRef, (int)boxes.ToScalar())
            | Unsafe.Add(ref boxRef, (int)boxes.GetElement(Lane1))
            | Unsafe.Add(ref boxRef, (int)boxes.GetElement(Components2D))
            | Unsafe.Add(ref boxRef, (int)boxes.GetElement(Components3D));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrBoxRange3D(ref ulong boxRef, Vector128<uint> boxes, uint before, int endLane, ref ulong runMask)
    {
        uint slice = before & ((1u << endLane) - 1);
        if ((slice & 1u) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.ToScalar());
        }

        if ((slice & (1u << Lane1)) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.GetElement(Lane1));
        }

        if ((slice & (1u << Components2D)) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.GetElement(Components2D));
        }

        if ((slice & (1u << Components3D)) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.GetElement(Components3D));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Extract(Vector128<uint> v, int lane)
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
    private static Vector128<uint> BoxIndices3D(ref GridSkew3D skewed)
    {
        var parts = Vector256.Create((double)Boxes3D);
        var mostPart = Vector128.Create((uint)(Boxes3D - 1));
        Vector128<uint> boxX = Sse41.Min(Avx.ConvertToVector128Int32WithTruncation(skewed.FractionX * parts).AsUInt32(), mostPart);
        Vector128<uint> boxY = Sse41.Min(Avx.ConvertToVector128Int32WithTruncation(skewed.FractionY * parts).AsUInt32(), mostPart);
        Vector128<uint> boxZ = Sse41.Min(Avx.ConvertToVector128Int32WithTruncation(skewed.FractionZ * parts).AsUInt32(), mostPart);
        return boxX | Sse2.ShiftLeftLogical(boxY, Components2D) | Sse2.ShiftLeftLogical(boxZ, Components2D + Components2D);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref SliceCacheEntry3D LookupSlice3D(ref Grid3DContext ctx, double cellX, double cellY, double cellZ)
    {
        long zBits = ctx.ZBits;
        if (Avx2.IsSupported)
        {
            if (zBits == ctx.MruZBits)
            {
                uint match = (Vector256.Equals(ctx.MruX, Vector256.Create(cellX))
                    & Vector256.Equals(ctx.MruY, Vector256.Create(cellY))
                    & Vector256.Equals(ctx.MruZ, Vector256.Create(cellZ))).ExtractMostSignificantBits();
                if (match != NoLane)
                {
                    int lane = BitOperations.TrailingZeroCount(match);
                    int slot = (int)((ctx.MruSlots >> (lane << SlotShift3D)) & byte.MaxValue);
                    return ref Unsafe.Add(ref MemoryMarshal.GetReference(ctx.Slices), slot);
                }
            }

            return ref LookupSliceSlow3D(ref ctx, cellX, cellY, cellZ, zBits);
        }

        ref SliceCacheEntry3D sliceRef = ref MemoryMarshal.GetReference(ctx.Slices);
        ref SliceCacheEntry3D first = ref Unsafe.Add(ref sliceRef, (int)(ctx.MruSlots & byte.MaxValue));
        if (first.Slice.CellX == cellX && first.Slice.CellY == cellY && first.Slice.CellZ == cellZ && first.Slice.ZBits == zBits)
        {
            return ref first;
        }

        ref SliceCacheEntry3D second = ref Unsafe.Add(ref sliceRef, (int)((ctx.MruSlots >> MruSlotBits3D) & byte.MaxValue));
        return ref second.Slice.CellX == cellX && second.Slice.CellY == cellY && second.Slice.CellZ == cellZ && second.Slice.ZBits == zBits
            ? ref second
            : ref LookupSliceSlow3D(ref ctx, cellX, cellY, cellZ, zBits);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ref SliceCacheEntry3D LookupSliceSlow3D(ref Grid3DContext ctx, double cellX, double cellY, double cellZ, long zBits)
    {
        int ix = CellBits(cellX);
        int iy = CellBits(cellY);
        int iz = CellBits(cellZ);
        int cellSlot = CellSlot3D(ix, iy, iz, GridCells3D - 1);
        ref GridCell3D cell = ref ctx.Cells[cellSlot];
        if (cell.X != cellX || cell.Y != cellY || cell.Z != cellZ)
        {
            ref GridCell3D other = ref ctx.Cells[cellSlot ^ 1];
            if (other.X == cellX && other.Y == cellY && other.Z == cellZ)
            {
                cell = ref other;
            }
            else
            {
                cell = ref double.IsNaN(cell.X) ? ref cell : ref other;
                cell.X = cellX;
                cell.Y = cellY;
                cell.Z = cellZ;
                FillCell3D(ctx.Line.Seed, ix, iy, iz, cell.Numbers);
            }
        }

        int sliceSlot = cellSlot & (SliceCache3D - 1);
        ref SliceCacheEntry3D entry = ref ctx.Slices[sliceSlot];
        bool filled = false;
        if (entry.Slice.CellX != cellX || entry.Slice.CellY != cellY || entry.Slice.CellZ != cellZ || entry.Slice.ZBits != zBits)
        {
            int otherSlot = sliceSlot ^ 1;
            ref SliceCacheEntry3D other = ref ctx.Slices[otherSlot];
            if (other.Slice.CellX == cellX && other.Slice.CellY == cellY && other.Slice.CellZ == cellZ && other.Slice.ZBits == zBits)
            {
                sliceSlot = otherSlot;
                entry = ref other;
            }
            else
            {
                if (!double.IsNaN(entry.Slice.CellX) && entry.Slice.ZBits == zBits)
                {
                    sliceSlot = otherSlot;
                    entry = ref other;
                }

                double squish = (cellX + cellY + cellZ + 0.0) * SQUISH_3D;
                FillSlice3D(ref entry, cellX, cellY, cellZ, ctx.Line.Z, zBits, squish, ref cell.Numbers);
                filled = true;
            }
        }

        RecordSliceMru3D(ref ctx, cellX, cellY, cellZ, zBits, sliceSlot, filled);
        return ref entry;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordSliceMru3D(ref Grid3DContext ctx, double cellX, double cellY, double cellZ, long zBits, int sliceSlot, bool filled)
    {
        if (Avx2.IsSupported)
        {
            if (zBits != ctx.MruZBits)
            {
                ctx.MruZBits = zBits;
                ctx.MruX = Vector256.Create(double.NaN);
                ctx.MruNext = 0;
            }
            else if (filled)
            {
                // Invalidate any MRU lane whose slice slot was just overwritten.
                for (int lane = 0; lane < Vector256<double>.Count; lane++)
                {
                    if (((ctx.MruSlots >> (lane << SlotShift3D)) & byte.MaxValue) == (uint)sliceSlot)
                    {
                        ctx.MruX = ctx.MruX.WithElement(lane, double.NaN);
                    }
                }
            }

            int mruIndex = ctx.MruNext;
            ctx.MruNext = (mruIndex + 1) & (Vector256<double>.Count - 1);
            ctx.MruX = ctx.MruX.WithElement(mruIndex, cellX);
            ctx.MruY = ctx.MruY.WithElement(mruIndex, cellY);
            ctx.MruZ = ctx.MruZ.WithElement(mruIndex, cellZ);
            int shift = mruIndex << SlotShift3D;
            ctx.MruSlots = (ctx.MruSlots & ~((uint)byte.MaxValue << shift)) | ((uint)sliceSlot << shift);
        }
        else if ((int)(ctx.MruSlots & byte.MaxValue) != sliceSlot)
        {
            ctx.MruSlots = (ctx.MruSlots << MruSlotBits3D) | (uint)sliceSlot;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillSlice3D(ref SliceCacheEntry3D entry, double cellX, double cellY, double cellZ, double z, long zBits, double squish, ref Numbers48 numbers)
    {
        entry.Slice.CellX = cellX;
        entry.Slice.CellY = cellY;
        entry.Slice.CellZ = cellZ;
        entry.Slice.ZBits = zBits;
        entry.BaseX = cellX + squish;
        entry.BaseY = cellY + squish;
        double dz0 = z - (cellZ + squish);
        ref double czRef = ref MemoryMarshal.GetReference(RowCz44);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients3DPadded);
        ref double dz2Ref = ref MemoryMarshal.GetReference((Span<double>)entry.Slice.Dz2);
        ref double gzDzRef = ref MemoryMarshal.GetReference((Span<double>)entry.Slice.GzDz);
        ref double gxRef = ref MemoryMarshal.GetReference((Span<double>)entry.Gx);
        ref double gyRef = ref MemoryMarshal.GetReference((Span<double>)entry.Gy);
        ref byte numRef = ref MemoryMarshal.GetReference((ReadOnlySpan<byte>)numbers);
        ulong validMask = 0;

        if (Avx2.IsSupported)
        {
            var two = Vector256.Create(SupportRadiusSquared);
            var dz0Vec = Vector256.Create(dz0);
            int width = Vector256<double>.Count;
            for (int point = 0; point < RowPoints3D; point += width)
            {
                Vector256<double> dz = dz0Vec + Vector256.LoadUnsafe(ref czRef, (nuint)point);
                Vector256<double> dzSquared = dz * dz;
                dzSquared.StoreUnsafe(ref dz2Ref, (nuint)point);
                validMask |= (ulong)Vector256.LessThan(dzSquared, two).ExtractMostSignificantBits() << point;
                int g0 = Unsafe.Add(ref numRef, point) << 2;
                int g1 = Unsafe.Add(ref numRef, point + 1) << 2;
                int g2 = Unsafe.Add(ref numRef, point + Components2D) << 2;
                int g3 = Unsafe.Add(ref numRef, point + Components3D) << 2;
                Vector256.Create(
                    Unsafe.Add(ref gradRef, g0),
                    Unsafe.Add(ref gradRef, g1),
                    Unsafe.Add(ref gradRef, g2),
                    Unsafe.Add(ref gradRef, g3)).StoreUnsafe(ref gxRef, (nuint)point);
                Vector256.Create(
                    Unsafe.Add(ref gradRef, g0 + 1),
                    Unsafe.Add(ref gradRef, g1 + 1),
                    Unsafe.Add(ref gradRef, g2 + 1),
                    Unsafe.Add(ref gradRef, g3 + 1)).StoreUnsafe(ref gyRef, (nuint)point);
                var gz = Vector256.Create(
                    Unsafe.Add(ref gradRef, g0 + Components2D),
                    Unsafe.Add(ref gradRef, g1 + Components2D),
                    Unsafe.Add(ref gradRef, g2 + Components2D),
                    Unsafe.Add(ref gradRef, g3 + Components2D));
                (gz * dz).StoreUnsafe(ref gzDzRef, (nuint)point);
            }
        }
        else
        {
            validMask = FillSlice3DScalar(dz0, ref czRef, ref gradRef, ref numRef, ref dz2Ref, ref gzDzRef, ref gxRef, ref gyRef);
        }

        entry.Slice.ValidZMask = validMask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong FillSlice3DScalar(
        double dz0,
        ref double czRef,
        ref double gradRef,
        ref byte numRef,
        ref double dz2Ref,
        ref double gzDzRef,
        ref double gxRef,
        ref double gyRef)
    {
        ulong validMask = 0;
        for (int point = 0; point < RowPoints3D; point++)
        {
            double dz = dz0 + Unsafe.Add(ref czRef, point);
            double dzSquared = dz * dz;
            Unsafe.Add(ref dz2Ref, point) = dzSquared;
            ulong ok = dzSquared < SupportRadiusSquared ? 1UL : 0UL;
            validMask |= ok << point;
            int gi = Unsafe.Add(ref numRef, point) << 2;
            Unsafe.Add(ref gxRef, point) = Unsafe.Add(ref gradRef, gi);
            Unsafe.Add(ref gyRef, point) = Unsafe.Add(ref gradRef, gi + 1);
            Unsafe.Add(ref gzDzRef, point) = Unsafe.Add(ref gradRef, gi + Components2D) * dz;
        }

        return validMask;
    }

    private static void Run3D256(
        ref Grid3DContext ctx,
        int runStart,
        int runEnd,
        double cellX,
        double cellY,
        double cellZ,
        ulong runMask,
        Span<double> destination)
    {
        ref SliceCacheEntry3D entry = ref LookupSlice3D(ref ctx, cellX, cellY, cellZ);
        ulong mask = runMask & entry.Slice.ValidZMask;
        int length = runEnd - runStart;
        // UGG override: UGG3105
        // Why: Chooses between direct register-fused short runs and RunLong3D; both produce the same values.
        if (length <= ShortRunLimit)
        {
            if (length <= Vector256<double>.Count)
            {
                Short1Vec3D256(ref ctx, ref entry, runStart, length, mask, destination);
            }
            else if (length <= Vector256<double>.Count * Components2D)
            {
                Short2Vec3D256(ref ctx, ref entry, runStart, length, mask, destination);
            }
            else if (length <= Vector256<double>.Count * Components3D)
            {
                Short3Vec3D256(ref ctx, ref entry, runStart, length, mask, destination);
            }
            else
            {
                Short4Vec3D256(ref ctx, ref entry, runStart, length, mask, destination);
            }

            return;
        }

        double baseX = entry.BaseX;
        double dy0 = ctx.Line.Y - entry.BaseY;
        RunBounds(ctx.Xs, baseX, runStart, runEnd, out double firstDistance, out double dLo, out double dHi);
        RunLong3D(ref ctx.Line, ctx.InvStep, runStart, runEnd, mask, dy0, baseX, firstDistance, dLo, dHi, ref entry, ctx.Xs, destination);
    }

    private static void Short1Vec3D256(ref Grid3DContext ctx, ref SliceCacheEntry3D entry, int runStart, int length, ulong mask, Span<double> destination)
    {
        int width = Vector256<double>.Count;
        var two = Vector256.Create(SupportRadiusSquared);
        var norm = Vector256.Create(NORM_3D);
        Vector256<double> zero = Vector256<double>.Zero;
        double dy0 = ctx.Line.Y - entry.BaseY;
        var fromX = Vector256.Create(entry.BaseX);
        ref double xsRef = ref MemoryMarshal.GetReference(ctx.Xs);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref double cxRef = ref MemoryMarshal.GetReference(RowCx44);
        ref double cyRef = ref MemoryMarshal.GetReference(RowCy44);
        ref double dz2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.Dz2);
        ref double gxRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gx);
        ref double gyRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gy);
        ref double gzDzRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.GzDz);
        Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)runStart) - fromX;
        Vector256<double> s0 = SumSingleMask3D(dA, mask, dy0, ref cxRef, ref cyRef, ref dz2Ref, ref gxRef, ref gyRef, ref gzDzRef, two, zero);

        if (length == width)
        {
            StoreVectorUnclamped(ref ctx.Line, runStart, s0, norm, zero, ref destRef, destination);
        }
        else
        {
            StoreTailUnclamped(ref ctx.Line, runStart, length, s0, norm, zero, ref destRef, destination);
        }
    }

    private static void Short2Vec3D256(ref Grid3DContext ctx, ref SliceCacheEntry3D entry, int runStart, int length, ulong mask, Span<double> destination)
    {
        int width = Vector256<double>.Count;
        var two = Vector256.Create(SupportRadiusSquared);
        var norm = Vector256.Create(NORM_3D);
        Vector256<double> zero = Vector256<double>.Zero;
        double baseX = entry.BaseX;
        double dy0 = ctx.Line.Y - entry.BaseY;
        var fromX = Vector256.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(ctx.Xs);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref double cxRef = ref MemoryMarshal.GetReference(RowCx44);
        ref double cyRef = ref MemoryMarshal.GetReference(RowCy44);
        ref double dz2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.Dz2);
        ref double gxRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gx);
        ref double gyRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gy);
        ref double gzDzRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.GzDz);
        ShortRunBounds3D(ref xsRef, baseX, runStart, length, out double dLo, out double dHi);
        ulong hit = FilterMaskSingle3D(mask, dy0, dLo, dHi, ref cxRef, ref cyRef, ref dz2Ref);
        Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)runStart) - fromX;
        Vector256<double> dB = Vector256.LoadUnsafe(ref xsRef, (nuint)(runStart + width)) - fromX;
        SumPairMask3D(dA, dB, hit, dy0, ref cxRef, ref cyRef, ref dz2Ref, ref gxRef, ref gyRef, ref gzDzRef, two, zero, out Vector256<double> s0, out Vector256<double> s1);

        int tail = length - width;
        if (tail == width)
        {
            StorePairUnclamped(ref ctx.Line, runStart, s0, s1, norm, zero, ref destRef, destination);
        }
        else
        {
            StoreVectorUnclamped(ref ctx.Line, runStart, s0, norm, zero, ref destRef, destination);
            StoreTailUnclamped(ref ctx.Line, runStart + width, tail, s1, norm, zero, ref destRef, destination);
        }
    }

    private static void Short3Vec3D256(ref Grid3DContext ctx, ref SliceCacheEntry3D entry, int runStart, int length, ulong mask, Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * Components2D;
        var two = Vector256.Create(SupportRadiusSquared);
        var norm = Vector256.Create(NORM_3D);
        Vector256<double> zero = Vector256<double>.Zero;
        double baseX = entry.BaseX;
        double dy0 = ctx.Line.Y - entry.BaseY;
        var fromX = Vector256.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(ctx.Xs);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref double cxRef = ref MemoryMarshal.GetReference(RowCx44);
        ref double cyRef = ref MemoryMarshal.GetReference(RowCy44);
        ref double dz2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.Dz2);
        ref double gxRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gx);
        ref double gyRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gy);
        ref double gzDzRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.GzDz);
        int second = runStart + pairWidth;
        int tail = length - pairWidth;
        ShortRunBounds3D(ref xsRef, baseX, runStart, pairWidth, out double d0Lo, out double d0Hi);
        ShortRunBounds3D(ref xsRef, baseX, second, tail, out double d1Lo, out double d1Hi);
        FilterMaskPair3D(mask, dy0, d0Lo, d0Hi, d1Lo, d1Hi, ref cxRef, ref cyRef, ref dz2Ref, out ulong hitLo, out ulong hitHi);

        Vector256<double> d0 = Vector256.LoadUnsafe(ref xsRef, (nuint)runStart) - fromX;
        Vector256<double> d1 = Vector256.LoadUnsafe(ref xsRef, (nuint)(runStart + width)) - fromX;
        SumPairMask3D(d0, d1, hitLo, dy0, ref cxRef, ref cyRef, ref dz2Ref, ref gxRef, ref gyRef, ref gzDzRef, two, zero, out Vector256<double> s0, out Vector256<double> s1);
        StorePairUnclamped(ref ctx.Line, runStart, s0, s1, norm, zero, ref destRef, destination);

        Vector256<double> d2 = Vector256.LoadUnsafe(ref xsRef, (nuint)second) - fromX;
        Vector256<double> s2 = SumSingleMask3D(d2, hitHi, dy0, ref cxRef, ref cyRef, ref dz2Ref, ref gxRef, ref gyRef, ref gzDzRef, two, zero);
        if (tail == width)
        {
            StoreVectorUnclamped(ref ctx.Line, second, s2, norm, zero, ref destRef, destination);
        }
        else
        {
            StoreTailUnclamped(ref ctx.Line, second, tail, s2, norm, zero, ref destRef, destination);
        }
    }

    private static void Short4Vec3D256(ref Grid3DContext ctx, ref SliceCacheEntry3D entry, int runStart, int length, ulong mask, Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * Components2D;
        var two = Vector256.Create(SupportRadiusSquared);
        var norm = Vector256.Create(NORM_3D);
        Vector256<double> zero = Vector256<double>.Zero;
        double baseX = entry.BaseX;
        double dy0 = ctx.Line.Y - entry.BaseY;
        var fromX = Vector256.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(ctx.Xs);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref double cxRef = ref MemoryMarshal.GetReference(RowCx44);
        ref double cyRef = ref MemoryMarshal.GetReference(RowCy44);
        ref double dz2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.Dz2);
        ref double gxRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gx);
        ref double gyRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gy);
        ref double gzDzRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.GzDz);
        int second = runStart + pairWidth;
        int secondLength = length - pairWidth;
        ShortRunBounds3D(ref xsRef, baseX, runStart, pairWidth, out double d0Lo, out double d0Hi);
        ShortRunBounds3D(ref xsRef, baseX, second, secondLength, out double d1Lo, out double d1Hi);
        FilterMaskPair3D(mask, dy0, d0Lo, d0Hi, d1Lo, d1Hi, ref cxRef, ref cyRef, ref dz2Ref, out ulong hitLo, out ulong hitHi);

        Vector256<double> d0 = Vector256.LoadUnsafe(ref xsRef, (nuint)runStart) - fromX;
        Vector256<double> d1 = Vector256.LoadUnsafe(ref xsRef, (nuint)(runStart + width)) - fromX;
        SumPairMask3D(d0, d1, hitLo, dy0, ref cxRef, ref cyRef, ref dz2Ref, ref gxRef, ref gyRef, ref gzDzRef, two, zero, out Vector256<double> s0, out Vector256<double> s1);
        StorePairUnclamped(ref ctx.Line, runStart, s0, s1, norm, zero, ref destRef, destination);

        Vector256<double> d2 = Vector256.LoadUnsafe(ref xsRef, (nuint)second) - fromX;
        Vector256<double> d3 = Vector256.LoadUnsafe(ref xsRef, (nuint)(runStart + (width * Components3D))) - fromX;
        SumPairMask3D(d2, d3, hitHi, dy0, ref cxRef, ref cyRef, ref dz2Ref, ref gxRef, ref gyRef, ref gzDzRef, two, zero, out Vector256<double> s2, out Vector256<double> s3);
        int tail = length - (width * Components3D);
        if (tail == width)
        {
            StorePairUnclamped(ref ctx.Line, second, s2, s3, norm, zero, ref destRef, destination);
        }
        else
        {
            StoreVectorUnclamped(ref ctx.Line, second, s2, norm, zero, ref destRef, destination);
            StoreTailUnclamped(ref ctx.Line, runStart + (width * Components3D), tail, s3, norm, zero, ref destRef, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong FilterMaskSingle3D(
        ulong mask,
        double dy0,
        double dLo,
        double dHi,
        ref double cxRef,
        ref double cyRef,
        ref double dz2Ref)
    {
        int width = Vector256<double>.Count;
        var vDy0 = Vector256.Create(dy0);
        var vMid = Vector256.Create((dLo + dHi) * HalfFactor3D);
        var vHalf = Vector256.Create((dHi - dLo) * HalfFactor3D);
        var vTwoPlusSlack = Vector256.Create(SupportRadiusSquared + ReachSlack);
        Vector256<double> zero = Vector256<double>.Zero;
        ulong m = mask;
        ulong hit = 0;

        while (m != 0)
        {
            int g = BitOperations.TrailingZeroCount(m) & -width;
            m &= ~(NibbleMask3D << g);
            var cx = Vector256.LoadUnsafe(ref cxRef, (nuint)g);
            Vector256<double> dy = vDy0 + Vector256.LoadUnsafe(ref cyRef, (nuint)g);
            Vector256<double> leftSlack = vTwoPlusSlack - (dy * dy) - Vector256.LoadUnsafe(ref dz2Ref, (nuint)g);
            var cl = Vector256.MaxNative(Vector256.Abs(cx + vMid) - vHalf, zero);
            hit |= (ulong)Vector256.GreaterThan(leftSlack, cl * cl).ExtractMostSignificantBits() << g;
        }

        return hit & mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FilterMaskPair3D(
        ulong mask,
        double dy0,
        double d0Lo,
        double d0Hi,
        double d1Lo,
        double d1Hi,
        ref double cxRef,
        ref double cyRef,
        ref double dz2Ref,
        out ulong hitLo,
        out ulong hitHi)
    {
        int width = Vector256<double>.Count;
        var vDy0 = Vector256.Create(dy0);
        var vMid0 = Vector256.Create((d0Lo + d0Hi) * HalfFactor3D);
        var vHalf0 = Vector256.Create((d0Hi - d0Lo) * HalfFactor3D);
        var vMid1 = Vector256.Create((d1Lo + d1Hi) * HalfFactor3D);
        var vHalf1 = Vector256.Create((d1Hi - d1Lo) * HalfFactor3D);
        var vTwoPlusSlack = Vector256.Create(SupportRadiusSquared + ReachSlack);
        Vector256<double> zero = Vector256<double>.Zero;
        ulong m = mask;
        ulong h0 = 0;
        ulong h1 = 0;

        while (m != 0)
        {
            int g = BitOperations.TrailingZeroCount(m) & -width;
            m &= ~(NibbleMask3D << g);
            var cx = Vector256.LoadUnsafe(ref cxRef, (nuint)g);
            Vector256<double> dy = vDy0 + Vector256.LoadUnsafe(ref cyRef, (nuint)g);
            Vector256<double> leftSlack = vTwoPlusSlack - (dy * dy) - Vector256.LoadUnsafe(ref dz2Ref, (nuint)g);
            var cl0 = Vector256.MaxNative(Vector256.Abs(cx + vMid0) - vHalf0, zero);
            var cl1 = Vector256.MaxNative(Vector256.Abs(cx + vMid1) - vHalf1, zero);
            h0 |= (ulong)Vector256.GreaterThan(leftSlack, cl0 * cl0).ExtractMostSignificantBits() << g;
            h1 |= (ulong)Vector256.GreaterThan(leftSlack, cl1 * cl1).ExtractMostSignificantBits() << g;
        }

        hitLo = h0 & mask;
        hitHi = h1 & mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShortRunBounds3D(ref double xsRef, double baseX, int runStart, int length, out double dLo, out double dHi)
    {
        double firstDistance = Unsafe.Add(ref xsRef, runStart) - baseX;
        double lastDistance = Unsafe.Add(ref xsRef, runStart + length - 1) - baseX;
        dLo = firstDistance <= lastDistance ? firstDistance : lastDistance;
        dHi = firstDistance <= lastDistance ? lastDistance : firstDistance;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SumPairMask3D(
        Vector256<double> dA,
        Vector256<double> dB,
        ulong mask,
        double dy0,
        ref double cxRef,
        ref double cyRef,
        ref double dz2Ref,
        ref double gxRef,
        ref double gyRef,
        ref double gzDzRef,
        Vector256<double> two,
        Vector256<double> zero,
        out Vector256<double> s0,
        out Vector256<double> s1)
    {
        s0 = zero;
        s1 = zero;
        while (mask != 0)
        {
            int point = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            var cx = Vector256.Create(Unsafe.Add(ref cxRef, point));
            double dy = dy0 + Unsafe.Add(ref cyRef, point);
            Vector256<double> dxA = dA + cx;
            Vector256<double> dxB = dB + cx;
            var dy2 = Vector256.Create(dy * dy);
            var dz2 = Vector256.Create(Unsafe.Add(ref dz2Ref, point));
            var a = Vector256.MaxNative(two - (dxA * dxA) - dy2 - dz2, zero);
            var b = Vector256.MaxNative(two - (dxB * dxB) - dy2 - dz2, zero);
            a *= a;
            b *= b;
            a *= a;
            b *= b;
            var gx = Vector256.Create(Unsafe.Add(ref gxRef, point));
            var gy = Vector256.Create(Unsafe.Add(ref gyRef, point) * dy);
            var gz = Vector256.Create(Unsafe.Add(ref gzDzRef, point));
            s0 += a * ((gx * dxA) + gy + gz);
            s1 += b * ((gx * dxB) + gy + gz);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> SumSingleMask3D(
        Vector256<double> d,
        ulong mask,
        double dy0,
        ref double cxRef,
        ref double cyRef,
        ref double dz2Ref,
        ref double gxRef,
        ref double gyRef,
        ref double gzDzRef,
        Vector256<double> two,
        Vector256<double> zero)
    {
        Vector256<double> s = zero;
        while (mask != 0)
        {
            int point = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            double dy = dy0 + Unsafe.Add(ref cyRef, point);
            Vector256<double> dx = d + Vector256.Create(Unsafe.Add(ref cxRef, point));
            var attn = Vector256.MaxNative(two - (dx * dx) - Vector256.Create(dy * dy) - Vector256.Create(Unsafe.Add(ref dz2Ref, point)), zero);
            attn *= attn;
            attn *= attn;
            s += attn * ((Vector256.Create(Unsafe.Add(ref gxRef, point)) * dx) + Vector256.Create(Unsafe.Add(ref gyRef, point) * dy) + Vector256.Create(Unsafe.Add(ref gzDzRef, point)));
        }

        return s;
    }

    [SkipLocalsInit]
    private static void Run3D128(
        ref Grid3DContext ctx,
        int runStart,
        int runEnd,
        double cellX,
        double cellY,
        double cellZ,
        ulong runMask,
        Span<double> destination)
    {
        ref SliceCacheEntry3D entry = ref LookupSlice3D(ref ctx, cellX, cellY, cellZ);
        double baseX = entry.BaseX;
        double dy0 = ctx.Line.Y - entry.BaseY;
        ulong mask = runMask & entry.Slice.ValidZMask;
        RunBounds(ctx.Xs, baseX, runStart, runEnd, out double firstDistance, out double dLo, out double dHi);
        if (runEnd - runStart <= ShortRunLimit)
        {
            Span<Prepared3D> prepared = stackalloc Prepared3D[RowPoints3D];
            int count = CollectShort3D(mask, dy0, dLo, dHi, ref entry, prepared);
            Fused3D128(ref ctx.Line, ctx.Xs, baseX, runStart, runEnd, prepared[..count], destination);
        }
        else
        {
            RunLong3D(ref ctx.Line, ctx.InvStep, runStart, runEnd, mask, dy0, baseX, firstDistance, dLo, dHi, ref entry, ctx.Xs, destination);
        }
    }

    private static int CollectShort3D(ulong mask, double dy0, double dLo, double dHi, ref SliceCacheEntry3D entry, Span<Prepared3D> prepared)
    {
        ref double cxRef = ref MemoryMarshal.GetReference(RowCx44);
        ref double cyRef = ref MemoryMarshal.GetReference(RowCy44);
        ref double dz2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.Dz2);
        ref double gzDzRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.GzDz);
        ref double gxRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gx);
        ref double gyRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gy);
        ref Prepared3D prepRef = ref MemoryMarshal.GetReference(prepared);
        int count = 0;

        while (mask != 0)
        {
            int point = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            double cx = Unsafe.Add(ref cxRef, point);
            double dy = dy0 + Unsafe.Add(ref cyRef, point);
            double dySquared = dy * dy;
            double dzSquared = Unsafe.Add(ref dz2Ref, point);
            double left = SupportRadiusSquared - dySquared - dzSquared;
            double closest = ClosestToZero(dLo + cx, dHi + cx);
            if (left - (closest * closest) > -ReachSlack)
            {
                Unsafe.Add(ref prepRef, count) = new Prepared3D(cx, dySquared, dzSquared, Unsafe.Add(ref gxRef, point), Unsafe.Add(ref gyRef, point) * dy, Unsafe.Add(ref gzDzRef, point));
                count++;
            }
        }

        return count;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunLong3D(
        ref GridLine line,
        double invStep,
        int runStart,
        int runEnd,
        ulong mask,
        double dy0,
        double baseX,
        double firstDistance,
        double dLo,
        double dHi,
        ref SliceCacheEntry3D entry,
        ReadOnlySpan<double> xsBuffer,
        Span<double> destination)
    {
        Span<Prepared3D> prepared = stackalloc Prepared3D[RowPoints3D];
        Span<int> froms = stackalloc int[RowPoints3D];
        Span<int> tos = stackalloc int[RowPoints3D];
        Span<Prepared3D> active = stackalloc Prepared3D[RowPoints3D];
        int align = Avx2.IsSupported ? Vector256<double>.Count * Components2D : Vector128<double>.Count * Components2D;
        int count = PrepareLong3D(mask, dy0, firstDistance, dLo, dHi, line.StepX, invStep, runStart, runEnd - runStart, align, ref entry, prepared, froms, tos, out bool hasPartial);
        if (!hasPartial)
        {
            Fused3D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], destination);
            return;
        }

        Segments3D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], froms[..count], tos[..count], active, destination);
    }

    private static int PrepareLong3D(
        ulong mask,
        double dy0,
        double firstDistance,
        double dLo,
        double dHi,
        double stepX,
        double invStep,
        int runStart,
        int length,
        int align,
        ref SliceCacheEntry3D entry,
        Span<Prepared3D> prepared,
        Span<int> froms,
        Span<int> tos,
        out bool hasPartial)
    {
        ref double cxRef = ref MemoryMarshal.GetReference(RowCx44);
        ref double cyRef = ref MemoryMarshal.GetReference(RowCy44);
        ref double dz2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.Dz2);
        ref double gzDzRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Slice.GzDz);
        ref double gxRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gx);
        ref double gyRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)entry.Gy);
        ref Prepared3D prepRef = ref MemoryMarshal.GetReference(prepared);
        ref int fromRef = ref MemoryMarshal.GetReference(froms);
        ref int toRef = ref MemoryMarshal.GetReference(tos);
        int count = 0;
        hasPartial = false;

        while (mask != 0)
        {
            int point = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            double cx = Unsafe.Add(ref cxRef, point);
            double dy = dy0 + Unsafe.Add(ref cyRef, point);
            double dySquared = dy * dy;
            double dzSquared = Unsafe.Add(ref dz2Ref, point);
            double left = SupportRadiusSquared - dySquared - dzSquared;
            if (left > 0.0 && TryRunWindow(cx, left, firstDistance, dLo, dHi, stepX, invStep, length, align, out int from, out int to, ref hasPartial))
            {
                Unsafe.Add(ref prepRef, count) = new Prepared3D(cx, dySquared, dzSquared, Unsafe.Add(ref gxRef, point), Unsafe.Add(ref gyRef, point) * dy, Unsafe.Add(ref gzDzRef, point));
                Unsafe.Add(ref fromRef, count) = runStart + from;
                Unsafe.Add(ref toRef, count) = runStart + to;
                count++;
            }
        }

        return count;
    }

    private static void Segments3D(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int runStart,
        int runEnd,
        ReadOnlySpan<Prepared3D> prepared,
        ReadOnlySpan<int> froms,
        ReadOnlySpan<int> tos,
        Span<Prepared3D> active,
        Span<double> destination)
    {
        ref Prepared3D prepRef = ref MemoryMarshal.GetReference(prepared);
        ref int fromRef = ref MemoryMarshal.GetReference(froms);
        ref int toRef = ref MemoryMarshal.GetReference(tos);
        ref Prepared3D activeRef = ref MemoryMarshal.GetReference(active);
        int count = prepared.Length;
        int segStart = runStart;
        while (segStart < runEnd)
        {
            int segEnd = runEnd;
            int activeCount = 0;
            for (int i = 0; i < count; i++)
            {
                int from = Unsafe.Add(ref fromRef, i);
                int to = Unsafe.Add(ref toRef, i);
                if (from <= segStart && segStart < to)
                {
                    Unsafe.Add(ref activeRef, activeCount) = Unsafe.Add(ref prepRef, i);
                    activeCount++;
                    if (to < segEnd)
                    {
                        segEnd = to;
                    }
                }
                else if (from > segStart && from < segEnd)
                {
                    segEnd = from;
                }
            }

            Fused3D(ref line, xsBuffer, baseX, segStart, segEnd, active[..activeCount], destination);
            segStart = segEnd;
        }
    }

    private static bool Runs3D128(ref Grid3DContext ctx, Span<double> destination)
    {
        int width = Vector128<double>.Count;
        uint all = (1u << width) - 1;
        var y = Vector128.Create(ctx.Line.Y);
        var z = Vector128.Create(ctx.Line.Z);
        var runX = Vector128.Create(double.NaN);
        (Vector128<double> runY, Vector128<double> runZ) = (runX, runX);
        (double cellX, double cellY, double cellZ) = (double.NaN, double.NaN, double.NaN);
        ulong runMask = 0;
        int runStart = 0;
        ref ulong boxRef = ref MemoryMarshal.GetReference(BoxPoints3D);
        ref double xsRef = ref MemoryMarshal.GetReference(ctx.Xs);

        for (int at = 0; at < destination.Length; at += width)
        {
            var xs = Vector128.LoadUnsafe(ref xsRef, (nuint)at);
            Skew3D128(xs, y, z, out Skewed128 skewed, out uint taken);
            uint used = destination.Length - at >= width ? all : (1u << (destination.Length - at)) - 1;

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk with the fallback path, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            Vector128<ulong> boxes = BoxIndices3D128(ref skewed);
            uint others = used & ~(Vector128.Equals(skewed.CellX, runX) & Vector128.Equals(skewed.CellY, runY) & Vector128.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
            uint before = used;
            while (others != 0)
            {
                int lane = BitOperations.TrailingZeroCount(others);
                OrBoxRange3D128(ref boxRef, boxes, before, lane, ref runMask);
                if (at + lane > runStart)
                {
                    Run3D128(ref ctx, runStart, at + lane, cellX, cellY, cellZ, runMask, destination);
                }

                runStart = at + lane;
                runMask = Unsafe.Add(ref boxRef, (int)Extract(boxes, lane));
                cellX = Extract(skewed.CellX, lane);
                cellY = Extract(skewed.CellY, lane);
                cellZ = Extract(skewed.CellZ, lane);
                (runX, runY, runZ) = (Vector128.Create(cellX), Vector128.Create(cellY), Vector128.Create(cellZ));
                before = used & ~((2u << lane) - 1);
                others = before & ~(Vector128.Equals(skewed.CellX, runX) & Vector128.Equals(skewed.CellY, runY) & Vector128.Equals(skewed.CellZ, runZ)).ExtractMostSignificantBits();
            }

            OrBoxRange3D128(ref boxRef, boxes, before, width, ref runMask);
        }

        Run3D128(ref ctx, runStart, destination.Length, cellX, cellY, cellZ, runMask, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew3D128(Vector128<double> x, Vector128<double> y, Vector128<double> z, out Skewed128 skewed, out uint taken)
    {
        Vector128<double> stretch = (x + y + z) * Vector128.Create(STRETCH_3D);
        Vector128<double> xs = x + stretch;
        Vector128<double> ys = y + stretch;
        Vector128<double> zs = z + stretch;
        skewed = default;
        skewed.CellX = Vector128.Floor(xs);
        skewed.CellY = Vector128.Floor(ys);
        skewed.CellZ = Vector128.Floor(zs);
        Vector128<double> sum = skewed.CellX + skewed.CellY + skewed.CellZ + Vector128<double>.Zero;
        skewed.FractionX = xs - skewed.CellX;
        skewed.FractionY = ys - skewed.CellY;
        skewed.FractionZ = zs - skewed.CellZ;
        var limit = Vector128.Create(LaneLimit);
        taken = (Vector128.LessThan(Vector128.Abs(sum), limit) &
            Vector128.LessThan(Vector128.Abs(skewed.CellX), limit) &
            Vector128.LessThan(Vector128.Abs(skewed.CellY), limit) &
            Vector128.LessThan(Vector128.Abs(skewed.CellZ), limit)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> BoxIndices3D128(ref Skewed128 skewed)
    {
        var parts = Vector128.Create((double)Boxes3D);
        var mostPart = Vector128.Create(Boxes3D - 1.0);
        var boxX = Vector128.MinNative(Vector128.Floor(skewed.FractionX * parts), mostPart);
        var boxY = Vector128.MinNative(Vector128.Floor(skewed.FractionY * parts), mostPart);
        var boxZ = Vector128.MinNative(Vector128.Floor(skewed.FractionZ * parts), mostPart);
        return Bits128(boxX + (parts * (boxY + (parts * boxZ)))) & Vector128.Create((ulong)uint.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrBoxRange3D128(ref ulong boxRef, Vector128<ulong> boxes, uint before, int endLane, ref ulong runMask)
    {
        uint slice = before & ((1u << endLane) - 1);
        if ((slice & 1u) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.ToScalar());
        }

        if ((slice & (1u << 1)) != 0)
        {
            runMask |= Unsafe.Add(ref boxRef, (int)boxes.GetElement(1));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused3D(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared3D> active,
        Span<double> destination)
    {
        if (Avx2.IsSupported)
        {
            Fused3D256(ref line, xsBuffer, baseX, segStart, segEnd, active, destination);
        }
        else
        {
            Fused3D128(ref line, xsBuffer, baseX, segStart, segEnd, active, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused3D256(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared3D> active,
        Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * 2;
        var two = Vector256.Create(SupportRadiusSquared);
        var norm = Vector256.Create(NORM_3D);
        Vector256<double> zero = Vector256<double>.Zero;
        var fromX = Vector256.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref Prepared3D p = ref MemoryMarshal.GetReference(active);
        int count = active.Length;
        int at = segStart;

        for (; at <= segEnd - pairWidth; at += pairWidth)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> dB = Vector256.LoadUnsafe(ref xsRef, (nuint)(at + width)) - fromX;
            SumPair3D(dA, dB, two, zero, ref p, count, out Vector256<double> s, out Vector256<double> t);
            StorePairUnclamped(ref line, at, s, t, norm, zero, ref destRef, destination);
        }

        if (at <= segEnd - width)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreVectorUnclamped(ref line, at, SumSingle3D(dA, two, zero, ref p, count), norm, zero, ref destRef, destination);
            at += width;
        }

        if (at < segEnd)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> s = SumSingle3D(dA, two, zero, ref p, count);
            StoreTailUnclamped(ref line, at, segEnd - at, s, norm, zero, ref destRef, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SumPair3D(Vector256<double> dA, Vector256<double> dB, Vector256<double> two, Vector256<double> zero, ref Prepared3D p, int count, out Vector256<double> s, out Vector256<double> t)
    {
        s = zero;
        t = zero;
        int batch = Vector256<double>.Count;
        int i = 0;
        for (; i <= count - batch; i += batch)
        {
            PairTerm3D(dA, dB, in Unsafe.Add(ref p, i), two, zero, ref s, ref t);
            PairTerm3D(dA, dB, in Unsafe.Add(ref p, i + 1), two, zero, ref s, ref t);
            PairTerm3D(dA, dB, in Unsafe.Add(ref p, i + 2), two, zero, ref s, ref t);
            PairTerm3D(dA, dB, in Unsafe.Add(ref p, i + 3), two, zero, ref s, ref t);
        }

        for (; i < count; i++)
        {
            PairTerm3D(dA, dB, in Unsafe.Add(ref p, i), two, zero, ref s, ref t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> SumSingle3D(Vector256<double> dA, Vector256<double> two, Vector256<double> zero, ref Prepared3D p, int count)
    {
        Vector256<double> s = zero;
        int batch = Vector256<double>.Count;
        int i = 0;
        for (; i <= count - batch; i += batch)
        {
            SingleTerm3D(dA, in Unsafe.Add(ref p, i), two, zero, ref s);
            SingleTerm3D(dA, in Unsafe.Add(ref p, i + 1), two, zero, ref s);
            SingleTerm3D(dA, in Unsafe.Add(ref p, i + 2), two, zero, ref s);
            SingleTerm3D(dA, in Unsafe.Add(ref p, i + 3), two, zero, ref s);
        }

        for (; i < count; i++)
        {
            SingleTerm3D(dA, in Unsafe.Add(ref p, i), two, zero, ref s);
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SingleTerm3D(Vector256<double> dA, in Prepared3D p, Vector256<double> two, Vector256<double> zero, ref Vector256<double> s)
    {
        Vector256<double> dx = dA + Vector256.Create(p.ConstantX);
        var attn = Vector256.MaxNative(two - (dx * dx) - Vector256.Create(p.SquaredY) - Vector256.Create(p.SquaredZ), zero);
        attn *= attn;
        attn *= attn;
        s += attn * ((Vector256.Create(p.GradientX) * dx) + Vector256.Create(p.PartY) + Vector256.Create(p.PartZ));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairTerm3D(
        Vector256<double> dA,
        Vector256<double> dB,
        in Prepared3D p,
        Vector256<double> two,
        Vector256<double> zero,
        ref Vector256<double> s,
        ref Vector256<double> t)
    {
        var cx = Vector256.Create(p.ConstantX);
        Vector256<double> dxA = dA + cx;
        Vector256<double> dxB = dB + cx;
        var dy2 = Vector256.Create(p.SquaredY);
        var dz2 = Vector256.Create(p.SquaredZ);
        var a = Vector256.MaxNative(two - (dxA * dxA) - dy2 - dz2, zero);
        var b = Vector256.MaxNative(two - (dxB * dxB) - dy2 - dz2, zero);
        a *= a;
        b *= b;
        a *= a;
        b *= b;
        var gx = Vector256.Create(p.GradientX);
        var gy = Vector256.Create(p.PartY);
        var gz = Vector256.Create(p.PartZ);
        s += a * ((gx * dxA) + gy + gz);
        t += b * ((gx * dxB) + gy + gz);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused3D128(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared3D> active,
        Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int pairWidth = width * 2;
        var two = Vector128.Create(SupportRadiusSquared);
        var fromX = Vector128.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref Prepared3D p = ref MemoryMarshal.GetReference(active);
        int count = active.Length;
        int at = segStart;

        for (; at <= segEnd - pairWidth; at += pairWidth)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector128<double> dB = Vector128.LoadUnsafe(ref xsRef, (nuint)(at + width)) - fromX;
            SumPair3D128(dA, dB, two, ref p, count, out Vector128<double> s, out Vector128<double> t);
            StorePair128(ref line, at, s, t, ref destRef, destination);
        }

        if (at <= segEnd - width)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreVector128(ref line, at, SumSingle3D128(dA, two, ref p, count), ref destRef, destination);
            at += width;
        }

        if (at < segEnd)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreFallback128(ref line, at, segEnd - at, SumSingle3D128(dA, two, ref p, count), destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SumPair3D128(Vector128<double> dA, Vector128<double> dB, Vector128<double> two, ref Prepared3D p, int count, out Vector128<double> s, out Vector128<double> t)
    {
        s = Vector128<double>.Zero;
        t = s;
        for (int i = 0; i < count; i++)
        {
            PairTerm3D128(dA, dB, in Unsafe.Add(ref p, i), two, ref s, ref t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> SumSingle3D128(Vector128<double> dA, Vector128<double> two, ref Prepared3D p, int count)
    {
        Vector128<double> s = Vector128<double>.Zero;
        for (int i = 0; i < count; i++)
        {
            ref readonly Prepared3D item = ref Unsafe.Add(ref p, i);
            Vector128<double> dx = dA + Vector128.Create(item.ConstantX);
            var attn = Vector128.MaxNative(two - (dx * dx) - Vector128.Create(item.SquaredY) - Vector128.Create(item.SquaredZ), Vector128<double>.Zero);
            attn *= attn;
            s += attn * attn * ((Vector128.Create(item.GradientX) * dx) + Vector128.Create(item.PartY) + Vector128.Create(item.PartZ));
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairTerm3D128(Vector128<double> dA, Vector128<double> dB, in Prepared3D p, Vector128<double> two, ref Vector128<double> s, ref Vector128<double> t)
    {
        var cx = Vector128.Create(p.ConstantX);
        Vector128<double> dxA = dA + cx;
        Vector128<double> dxB = dB + cx;
        var dy2 = Vector128.Create(p.SquaredY);
        var dz2 = Vector128.Create(p.SquaredZ);
        var a = Vector128.MaxNative(two - (dxA * dxA) - dy2 - dz2, Vector128<double>.Zero);
        var b = Vector128.MaxNative(two - (dxB * dxB) - dy2 - dz2, Vector128<double>.Zero);
        a *= a;
        b *= b;
        var gx = Vector128.Create(p.GradientX);
        var gy = Vector128.Create(p.PartY);
        var gz = Vector128.Create(p.PartZ);
        s += a * a * ((gx * dxA) + gy + gz);
        t += b * b * ((gx * dxB) + gy + gz);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillCell3D(long seed, int cellX, int cellY, int cellZ, Span<byte> numbers)
    {
        ref int offsetRef = ref MemoryMarshal.GetReference(RowOffsets3D);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * 2];
        Span<ulong> words = stackalloc ulong[width];
        uint count = (uint)Gradients3D.Length / Components3D;
        int sharedX = int.MaxValue;
        int sharedY = int.MaxValue;
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < RowPoints3D; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                int ci = (group + lane) * Components3D;
                int offsetX = Unsafe.Add(ref offsetRef, ci);
                int offsetY = Unsafe.Add(ref offsetRef, ci + 1);
                if (offsetX != sharedX || offsetY != sharedY)
                {
                    sharedX = offsetX;
                    sharedY = offsetY;
                    FirstRound(unchecked((uint)(cellX + offsetX)), out a0, out b0);
                    Round(ref a0, ref b0, unchecked((uint)(cellY + offsetY)));
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((uint)(cellZ + Unsafe.Add(ref offsetRef, ci + Components2D)));
            }

            var a = Vector256.Create<ulong>(states[..width]);
            var b = Vector256.Create<ulong>(states[width..]);
            Mix(ref a, ref b, Vector256.Create<ulong>(words));
            Vector256<ulong> number = Number(a, b, seed, count);
            Unsafe.Add(ref numRef, group) = (byte)number.ToScalar();
            Unsafe.Add(ref numRef, group + 1) = (byte)number.GetElement(1);
            Unsafe.Add(ref numRef, group + Components2D) = (byte)number.GetElement(Components2D);
            Unsafe.Add(ref numRef, group + Components3D) = (byte)number.GetElement(Components3D);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Number(Vector256<ulong> a, Vector256<ulong> b, long seed, uint count)
    {
        // Index, on every processor.
        return Multiply((Mixed(a, b, seed).AsUInt32() >>> 8).AsUInt64(), Vector256.Create((ulong)count)) >>> 24;
    }

    private static void Learn3D(long seed, ref GridCell cell, ReadOnlySpan<int> points, Span<byte> numbers)
    {
        // Hashes the lattice points, four at a time, and puts their numbers into the cell's. The points come in ascending
        // order, so those that share all but the last coordinate follow one another: their first rounds are done once.
        ReadOnlySpan<int> offsets = RowOffsets3D;
        ReadOnlySpan<byte> places = RowPlaces3D;
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * 2];
        Span<ulong> words = stackalloc ulong[width];
        uint count = (uint)Gradients3D.Length / Components3D;
        ReadOnlySpan<int> shared = [];
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < points.Length; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                // A short last group repeats its first point, which then gets the same number twice.
                int point = points[group + lane < points.Length ? group + lane : group];
                ReadOnlySpan<int> offset = offsets.Slice(point * Components3D, Components3D);
                if (!offset[..^1].SequenceEqual(shared))
                {
                    shared = offset[..^1];
                    FirstRound(unchecked((uint)((int)cell.X + offset[0])), out a0, out b0);
                    Round(ref a0, ref b0, unchecked((uint)((int)cell.Y + offset[1])));
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((ulong)((long)cell.Z + offset[2]));
            }

            var a = Vector256.Create<ulong>(states[..width]);
            var b = Vector256.Create<ulong>(states[width..]);
            Mix(ref a, ref b, Vector256.Create<ulong>(words));
            Vector256<ulong> number = Number(a, b, seed, count);
            for (int lane = 0; lane < width && group + lane < points.Length; lane++)
            {
                numbers[places[points[group + lane]]] = (byte)(number[lane] + 1);
            }
        }
    }

    /// <summary>A 3D lattice point's x-independent terms for one run.</summary>
    /// <param name="constantX">The x offset constant.</param>
    /// <param name="squaredY">The squared y distance.</param>
    /// <param name="squaredZ">The squared z distance.</param>
    /// <param name="gradientX">The x gradient component.</param>
    /// <param name="partY">The y gradient times dy.</param>
    /// <param name="partZ">The z gradient times dz.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly struct Prepared3D(double constantX, double squaredY, double squaredZ, double gradientX, double partY, double partZ)
    {
        public readonly double ConstantX = constantX;
        public readonly double SquaredY = squaredY;
        public readonly double SquaredZ = squaredZ;
        public readonly double GradientX = gradientX;
        public readonly double PartY = partY;
        public readonly double PartZ = partZ;
    }

    /// <summary>Cached slice data, base coordinates, and copied gradient components for one 3D (cell, z) slice.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct SliceCacheEntry3D
    {
        public Slice3D Slice;
        public double BaseX;
        public double BaseY;
        public Doubles44 Gx;
        public Doubles44 Gy;
    }

    /// <summary>Per-grid state and 4-entry SIMD MRU slice index for 3D grid evaluation.</summary>
    /// <param name="line">The current grid line parameters.</param>
    /// <param name="invStep">The reciprocal of the x step.</param>
    /// <param name="invSlopeX">The reciprocal of the stretched x slope per sample.</param>
    /// <param name="invSlopeYZ">The reciprocal of the stretched y/z slope per sample.</param>
    /// <param name="canSkipStep">Whether analytic skew-boundary skipping is numerically valid for this step.</param>
    /// <param name="cells">The stack-allocated cell hash cache.</param>
    /// <param name="slices">The stack-allocated slice cache.</param>
    /// <param name="xs">The precomputed x coordinates for the current chunk.</param>
    [StructLayout(LayoutKind.Auto)]
    private ref struct Grid3DContext(
        in GridLine line,
        double invStep,
        double invSlopeX,
        double invSlopeYZ,
        bool canSkipStep,
        Span<GridCell3D> cells,
        Span<SliceCacheEntry3D> slices,
        Span<double> xs)
    {
        public GridLine Line = line;
        public readonly double InvStep = invStep;
        public readonly double InvSlopeX = invSlopeX;
        public readonly double InvSlopeYZ = invSlopeYZ;
        public readonly bool CanSkipStep = canSkipStep;
        public readonly Span<GridCell3D> Cells = cells;
        public readonly Span<SliceCacheEntry3D> Slices = slices;
        public readonly Span<double> Xs = xs;
        public Vector256<double> MruX = Vector256.Create(double.NaN);
        public Vector256<double> MruY = Vector256.Create(double.NaN);
        public Vector256<double> MruZ = Vector256.Create(double.NaN);
        public long ZBits;
        public long MruZBits;
        public uint MruSlots = 1u << MruSlotBits3D;
        public int MruNext;
        public bool CanSkipRow;
    }
}
