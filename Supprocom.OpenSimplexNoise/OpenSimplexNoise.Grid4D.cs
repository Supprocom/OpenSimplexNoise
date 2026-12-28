using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public partial class OpenSimplexNoise
{
    private const int SlotShift4D = 3;
    private const ulong NibbleMask4D = 0xFUL;

    /// <summary>Minimum row count along y before precomputing (cell, z, w) slices pays off.</summary>
    // UGG override: UGG7001
    // Why: Chooses between direct evaluation and stack-cached slices by row reuse count; both compute the same values.
    private const int SliceReuseThreshold4D = 32;

    /// <summary>RowConstants4D x offsets in structure-of-arrays layout (128 doubles, multiple of 4).</summary>
    private static ReadOnlySpan<double> RowCx128 =>
    [
        1.309016994374947, 1.0, 0.690983005625053, 1.0,
        0.690983005625053, 0.381966011250106, 0.690983005625053, 0.381966011250106,
        1.0, 0.690983005625053, 0.381966011250106, 0.690983005625053,
        0.381966011250106, 0.07294901687515898, 0.381966011250106, 0.07294901687515898,
        0.690983005625053, 0.381966011250106, 0.381966011250106, 0.07294901687515898,
        0.309016994374947, -0.0, -0.309016994374947, -0.0,
        -0.309016994374947, -0.618033988749894, -0.309016994374947, -0.618033988749894,
        0.309016994374947, -0.0, -0.309016994374947, 0.309016994374947,
        -0.0, -0.309016994374947, -0.618033988749894, -0.0,
        -0.309016994374947, -0.618033988749894, -0.927050983124841, -0.309016994374947,
        -0.618033988749894, -0.927050983124841, -0.0, -0.309016994374947,
        -0.618033988749894, -0.0, -0.309016994374947, -0.618033988749894,
        -0.927050983124841, -0.309016994374947, -0.618033988749894, -0.927050983124841,
        -1.236067977499788, -0.618033988749894, -0.927050983124841, -1.236067977499788,
        -0.309016994374947, -0.618033988749894, -0.309016994374947, -0.618033988749894,
        -0.927050983124841, -0.618033988749894, -0.927050983124841, -1.236067977499788,
        -1.0, -1.309016994374947, -1.618033988749894, -1.309016994374947,
        -1.618033988749894, -1.927050983124841, -1.618033988749894, -1.927050983124841,
        -1.0, -1.309016994374947, -1.618033988749894, -1.0,
        -1.309016994374947, -1.618033988749894, -1.927050983124841, -1.309016994374947,
        -1.618033988749894, -1.927050983124841, -2.236067977499788, -1.618033988749894,
        -1.927050983124841, -2.236067977499788, -1.309016994374947, -1.618033988749894,
        -1.927050983124841, -1.309016994374947, -1.618033988749894, -1.927050983124841,
        -2.236067977499788, -1.618033988749894, -1.927050983124841, -2.236067977499788,
        -2.545084971874735, -1.927050983124841, -2.236067977499788, -2.545084971874735,
        -1.618033988749894, -1.927050983124841, -1.618033988749894, -1.927050983124841,
        -2.236067977499788, -1.927050983124841, -2.236067977499788, -2.545084971874735,
        -2.309016994374947, -2.618033988749894, -2.618033988749894, -2.927050983124841,
        -2.309016994374947, -2.618033988749894, -2.309016994374947, -2.618033988749894,
        -2.927050983124841, -2.618033988749894, -2.927050983124841, -3.236067977499788,
        -2.618033988749894, -2.927050983124841, -2.618033988749894, -2.927050983124841,
        -3.236067977499788, -2.927050983124841, -3.236067977499788, -3.545084971874735,
    ];

    /// <summary>RowConstants4D y offsets in structure-of-arrays layout (128 doubles, multiple of 4).</summary>
    private static ReadOnlySpan<double> RowCy128 =>
    [
        0.309016994374947, -0.0, -0.309016994374947, -0.0,
        -0.309016994374947, -0.618033988749894, -0.309016994374947, -0.618033988749894,
        -1.0, -1.309016994374947, -1.618033988749894, -1.309016994374947,
        -1.618033988749894, -1.927050983124841, -1.618033988749894, -1.927050983124841,
        -2.309016994374947, -2.618033988749894, -2.618033988749894, -2.927050983124841,
        1.309016994374947, 1.0, 0.690983005625053, 1.0,
        0.690983005625053, 0.381966011250106, 0.690983005625053, 0.381966011250106,
        0.309016994374947, -0.0, -0.309016994374947, 0.309016994374947,
        -0.0, -0.309016994374947, -0.618033988749894, -0.0,
        -0.309016994374947, -0.618033988749894, -0.927050983124841, -0.309016994374947,
        -0.618033988749894, -0.927050983124841, -1.0, -1.309016994374947,
        -1.618033988749894, -1.0, -1.309016994374947, -1.618033988749894,
        -1.927050983124841, -1.309016994374947, -1.618033988749894, -1.927050983124841,
        -2.236067977499788, -1.618033988749894, -1.927050983124841, -2.236067977499788,
        -2.309016994374947, -2.618033988749894, -2.309016994374947, -2.618033988749894,
        -2.927050983124841, -2.618033988749894, -2.927050983124841, -3.236067977499788,
        1.0, 0.690983005625053, 0.381966011250106, 0.690983005625053,
        0.381966011250106, 0.07294901687515898, 0.381966011250106, 0.07294901687515898,
        -0.0, -0.309016994374947, -0.618033988749894, -0.0,
        -0.309016994374947, -0.618033988749894, -0.927050983124841, -0.309016994374947,
        -0.618033988749894, -0.927050983124841, -1.236067977499788, -0.618033988749894,
        -0.927050983124841, -1.236067977499788, -1.309016994374947, -1.618033988749894,
        -1.927050983124841, -1.309016994374947, -1.618033988749894, -1.927050983124841,
        -2.236067977499788, -1.618033988749894, -1.927050983124841, -2.236067977499788,
        -2.545084971874735, -1.927050983124841, -2.236067977499788, -2.545084971874735,
        -2.618033988749894, -2.927050983124841, -2.618033988749894, -2.927050983124841,
        -3.236067977499788, -2.927050983124841, -3.236067977499788, -3.545084971874735,
        0.690983005625053, 0.381966011250106, 0.381966011250106, 0.07294901687515898,
        -0.309016994374947, -0.618033988749894, -0.309016994374947, -0.618033988749894,
        -0.927050983124841, -0.618033988749894, -0.927050983124841, -1.236067977499788,
        -1.618033988749894, -1.927050983124841, -1.618033988749894, -1.927050983124841,
        -2.236067977499788, -1.927050983124841, -2.236067977499788, -2.545084971874735,
    ];

    /// <summary>RowConstants4D z offsets in structure-of-arrays layout (128 doubles, multiple of 4).</summary>
    private static ReadOnlySpan<double> RowCz128 =>
    [
        0.309016994374947, -0.0, -0.309016994374947, -1.0,
        -1.309016994374947, -1.618033988749894, -2.309016994374947, -2.618033988749894,
        -0.0, -0.309016994374947, -0.618033988749894, -1.309016994374947,
        -1.618033988749894, -1.927050983124841, -2.618033988749894, -2.927050983124841,
        -0.309016994374947, -0.618033988749894, -1.618033988749894, -1.927050983124841,
        0.309016994374947, -0.0, -0.309016994374947, -1.0,
        -1.309016994374947, -1.618033988749894, -2.309016994374947, -2.618033988749894,
        1.309016994374947, 1.0, 0.690983005625053, 0.309016994374947,
        -0.0, -0.309016994374947, -0.618033988749894, -1.0,
        -1.309016994374947, -1.618033988749894, -1.927050983124841, -2.309016994374947,
        -2.618033988749894, -2.927050983124841, 1.0, 0.690983005625053,
        0.381966011250106, -0.0, -0.309016994374947, -0.618033988749894,
        -0.927050983124841, -1.309016994374947, -1.618033988749894, -1.927050983124841,
        -2.236067977499788, -2.618033988749894, -2.927050983124841, -3.236067977499788,
        0.690983005625053, 0.381966011250106, -0.309016994374947, -0.618033988749894,
        -0.927050983124841, -1.618033988749894, -1.927050983124841, -2.236067977499788,
        -0.0, -0.309016994374947, -0.618033988749894, -1.309016994374947,
        -1.618033988749894, -1.927050983124841, -2.618033988749894, -2.927050983124841,
        1.0, 0.690983005625053, 0.381966011250106, -0.0,
        -0.309016994374947, -0.618033988749894, -0.927050983124841, -1.309016994374947,
        -1.618033988749894, -1.927050983124841, -2.236067977499788, -2.618033988749894,
        -2.927050983124841, -3.236067977499788, 0.690983005625053, 0.381966011250106,
        0.07294901687515898, -0.309016994374947, -0.618033988749894, -0.927050983124841,
        -1.236067977499788, -1.618033988749894, -1.927050983124841, -2.236067977499788,
        -2.545084971874735, -2.927050983124841, -3.236067977499788, -3.545084971874735,
        0.381966011250106, 0.07294901687515898, -0.618033988749894, -0.927050983124841,
        -1.236067977499788, -1.927050983124841, -2.236067977499788, -2.545084971874735,
        -0.309016994374947, -0.618033988749894, -1.618033988749894, -1.927050983124841,
        0.690983005625053, 0.381966011250106, -0.309016994374947, -0.618033988749894,
        -0.927050983124841, -1.618033988749894, -1.927050983124841, -2.236067977499788,
        0.381966011250106, 0.07294901687515898, -0.618033988749894, -0.927050983124841,
        -1.236067977499788, -1.927050983124841, -2.236067977499788, -2.545084971874735,
    ];

    /// <summary>RowConstants4D w offsets in structure-of-arrays layout (128 doubles, multiple of 4).</summary>
    private static ReadOnlySpan<double> RowCw128 =>
    [
        0.309016994374947, -1.0, -2.309016994374947, -0.0,
        -1.309016994374947, -2.618033988749894, -0.309016994374947, -1.618033988749894,
        -0.0, -1.309016994374947, -2.618033988749894, -0.309016994374947,
        -1.618033988749894, -2.927050983124841, -0.618033988749894, -1.927050983124841,
        -0.309016994374947, -1.618033988749894, -0.618033988749894, -1.927050983124841,
        0.309016994374947, -1.0, -2.309016994374947, -0.0,
        -1.309016994374947, -2.618033988749894, -0.309016994374947, -1.618033988749894,
        0.309016994374947, -1.0, -2.309016994374947, 1.309016994374947,
        -0.0, -1.309016994374947, -2.618033988749894, 1.0,
        -0.309016994374947, -1.618033988749894, -2.927050983124841, 0.690983005625053,
        -0.618033988749894, -1.927050983124841, -0.0, -1.309016994374947,
        -2.618033988749894, 1.0, -0.309016994374947, -1.618033988749894,
        -2.927050983124841, 0.690983005625053, -0.618033988749894, -1.927050983124841,
        -3.236067977499788, 0.381966011250106, -0.927050983124841, -2.236067977499788,
        -0.309016994374947, -1.618033988749894, 0.690983005625053, -0.618033988749894,
        -1.927050983124841, 0.381966011250106, -0.927050983124841, -2.236067977499788,
        -0.0, -1.309016994374947, -2.618033988749894, -0.309016994374947,
        -1.618033988749894, -2.927050983124841, -0.618033988749894, -1.927050983124841,
        -0.0, -1.309016994374947, -2.618033988749894, 1.0,
        -0.309016994374947, -1.618033988749894, -2.927050983124841, 0.690983005625053,
        -0.618033988749894, -1.927050983124841, -3.236067977499788, 0.381966011250106,
        -0.927050983124841, -2.236067977499788, -0.309016994374947, -1.618033988749894,
        -2.927050983124841, 0.690983005625053, -0.618033988749894, -1.927050983124841,
        -3.236067977499788, 0.381966011250106, -0.927050983124841, -2.236067977499788,
        -3.545084971874735, 0.07294901687515898, -1.236067977499788, -2.545084971874735,
        -0.618033988749894, -1.927050983124841, 0.381966011250106, -0.927050983124841,
        -2.236067977499788, 0.07294901687515898, -1.236067977499788, -2.545084971874735,
        -0.309016994374947, -1.618033988749894, -0.618033988749894, -1.927050983124841,
        -0.309016994374947, -1.618033988749894, 0.690983005625053, -0.618033988749894,
        -1.927050983124841, 0.381966011250106, -0.927050983124841, -2.236067977499788,
        -0.618033988749894, -1.927050983124841, 0.381966011250106, -0.927050983124841,
        -2.236067977499788, 0.07294901687515898, -1.236067977499788, -2.545084971874735,
    ];

    private static void Grid4D(ref GridLine line, ref GridShape shape, Span<double> destination)
    {
        if (shape.CountY >= SliceReuseThreshold4D)
        {
            Grid4DSliced(ref line, ref shape, destination);
        }
        else
        {
            Grid4DDirect(ref line, ref shape, destination);
        }
    }

    [SkipLocalsInit]
    private static void Grid4DDirect(ref GridLine line, ref GridShape shape, Span<double> destination)
    {
        GridCell last = default;
        last.X = double.NaN;
        Span<GridCell4D> cells = stackalloc GridCell4D[GridCells4D];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i].X = double.NaN;
        }

        var mru = default(CellMru4D);
        if (Avx2.IsSupported)
        {
            mru.X = Vector256.Create(double.NaN);
        }

        Span<double> xsBuffer = stackalloc double[ChunkSamples + Vector256<double>.Count];
        bool useRuns = Math.Abs(line.StepX) <= LargestRunStep4D;
        bool prefilled = useRuns && shape.CountX <= ChunkSamples;
        if (prefilled)
        {
            FillXs(line.X, line.StepX, 0, shape.CountX, xsBuffer);
        }

        int countW = destination.Length / shape.CountX / shape.CountY / shape.CountZ;
        int rowBase = 0;

        for (int l = 0; l < countW; l++)
        {
            line.W = shape.W + (l * shape.StepW);
            for (int k = 0; k < shape.CountZ; k++)
            {
                line.Z = shape.Z + (k * shape.StepZ);
                for (int j = 0; j < shape.CountY; j++)
                {
                    line.Y = shape.Y + (j * shape.StepY);
                    Span<double> values = destination.Slice(rowBase, shape.CountX);
                    rowBase += shape.CountX;
                    RunChunks4DDirect(ref line, useRuns, prefilled, values, cells, ref mru, xsBuffer, ref last);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunChunks4DDirect(
        ref GridLine line,
        bool useRuns,
        bool prefilled,
        Span<double> values,
        Span<GridCell4D> cells,
        ref CellMru4D mru,
        Span<double> xsBuffer,
        ref GridCell last)
    {
        for (int first = 0; first < values.Length; first += ChunkSamples)
        {
            // UGG override: UGG3104
            // Why: The row is taken a chunk at a time, and the next turn of the loop takes what is past this one.
            Span<double> chunk = values.Slice(first, Math.Min(ChunkSamples, values.Length - first));
            line.First = first;
            if (useRuns && !prefilled)
            {
                FillXs(line.X, line.StepX, first, chunk.Length, xsBuffer);
            }

            bool ran = useRuns && (Avx2.IsSupported
                ? Runs4DDirect(ref line, chunk, cells, ref mru, xsBuffer)
                : Runs4DDirect128(ref line, chunk, cells, xsBuffer));
            if (!ran)
            {
                Row(ref line, chunk, ref last);
            }
        }
    }

    private static bool Runs4DDirect(
        ref GridLine line,
        Span<double> destination,
        Span<GridCell4D> cells,
        ref CellMru4D mru,
        ReadOnlySpan<double> xsBuffer)
    {
        int width = Vector256<double>.Count;
        uint all = (1u << width) - 1;
        (Vector256<double> y, Vector256<double> z, Vector256<double> w) = (Vector256.Create(line.Y), Vector256.Create(line.Z), Vector256.Create(line.W));
        (Vector256<double> stretchConst, Vector256<double> limit) = (Vector256.Create(STRETCH_4D), Vector256.Create(LaneLimit));
        var runX = Vector256.Create(double.NaN);
        (Vector256<double> runY, Vector256<double> runZ, Vector256<double> runW) = (runX, runX, runX);
        (ulong maskLow, ulong maskHigh) = (0UL, 0UL);
        int runStart = 0;
        int fullEnd = destination.Length & -width;
        ref ulong boxRef = ref MemoryMarshal.GetReference(BoxPoints4D);
        ref GridCell4D cellsRef = ref MemoryMarshal.GetReference(cells);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        int at = 0;

        if (fullEnd >= width)
        {
            if (!StartFirstVector4D(ref line, y, z, w, stretchConst, limit, all, ref xsRef, ref boxRef, ref runX, ref runY, ref runZ, ref runW, ref maskLow, ref maskHigh, ref runStart, ref cellsRef, ref mru, destination))
            {
                return false;
            }

            at = width;
        }

        for (; at < fullEnd; at += width)
        {
            var xs = Vector256.LoadUnsafe(ref xsRef, (nuint)at);
            SkewAndBoxes4DGrid(xs, y, z, w, stretchConst, limit, out Vector256<double> cellsX, out Vector256<double> cellsY, out Vector256<double> cellsZ, out Vector256<double> cellsW, out Vector128<uint> boxes, out uint taken);
            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if (taken != all)
            {
                return false;
            }

            uint others = all & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY) & Vector256.Equals(cellsZ, runZ) & Vector256.Equals(cellsW, runW)).ExtractMostSignificantBits();
            if (others == NoLane)
            {
                OrAllBoxes4D(ref boxRef, boxes, ref maskLow, ref maskHigh);
            }
            else
            {
                AdvanceRun4DDirect(ref line, at, all, others, cellsX, cellsY, cellsZ, cellsW, boxes, ref boxRef, ref runX, ref runY, ref runZ, ref runW, ref maskLow, ref maskHigh, ref runStart, ref cellsRef, ref mru, ref xsRef, destination);
            }
        }

        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
        if (fullEnd < destination.Length && !Runs4DDirectTail(ref line, fullEnd, y, z, w, stretchConst, limit, ref boxRef, ref runX, ref runY, ref runZ, ref runW, ref maskLow, ref maskHigh, ref runStart, ref cellsRef, ref mru, ref xsRef, destination))
        {
            return false;
        }

        Run4DDirect(ref line, runStart, destination.Length, runX.ToScalar(), runY.ToScalar(), runZ.ToScalar(), runW.ToScalar(), maskLow, maskHigh, ref cellsRef, ref mru, ref xsRef, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Runs4DDirectTail(
        ref GridLine line,
        int fullEnd,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        Vector256<double> stretchConst,
        Vector256<double> limit,
        ref ulong boxRef,
        ref Vector256<double> runX,
        ref Vector256<double> runY,
        ref Vector256<double> runZ,
        ref Vector256<double> runW,
        ref ulong maskLow,
        ref ulong maskHigh,
        ref int runStart,
        ref GridCell4D cellsRef,
        ref CellMru4D mru,
        ref double xsRef,
        Span<double> destination)
    {
        uint used = (1u << (destination.Length - fullEnd)) - 1;
        var xs = Vector256.LoadUnsafe(ref xsRef, (nuint)fullEnd);
        SkewAndBoxes4DGrid(xs, y, z, w, stretchConst, limit, out Vector256<double> cellsX, out Vector256<double> cellsY, out Vector256<double> cellsZ, out Vector256<double> cellsW, out Vector128<uint> boxes, out uint taken);
        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
        if ((taken & used) != used)
        {
            return false;
        }

        uint others = used & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY) & Vector256.Equals(cellsZ, runZ) & Vector256.Equals(cellsW, runW)).ExtractMostSignificantBits();
        AdvanceRun4DDirect(ref line, fullEnd, used, others, cellsX, cellsY, cellsZ, cellsW, boxes, ref boxRef, ref runX, ref runY, ref runZ, ref runW, ref maskLow, ref maskHigh, ref runStart, ref cellsRef, ref mru, ref xsRef, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool StartFirstVector4D(
        ref GridLine line,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        Vector256<double> stretchConst,
        Vector256<double> limit,
        uint all,
        ref double xsRef,
        ref ulong boxRef,
        ref Vector256<double> runX,
        ref Vector256<double> runY,
        ref Vector256<double> runZ,
        ref Vector256<double> runW,
        ref ulong maskLow,
        ref ulong maskHigh,
        ref int runStart,
        ref GridCell4D cellsRef,
        ref CellMru4D mru,
        Span<double> destination)
    {
        var xs = Vector256.LoadUnsafe(ref xsRef);
        SkewAndBoxes4DGrid(xs, y, z, w, stretchConst, limit, out Vector256<double> cellsX, out Vector256<double> cellsY, out Vector256<double> cellsZ, out Vector256<double> cellsW, out Vector128<uint> boxes, out uint taken);
        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
        if (taken != all)
        {
            return false;
        }

        (runX, runY, runZ, runW) = (
            Vector256.Create(cellsX.ToScalar()),
            Vector256.Create(cellsY.ToScalar()),
            Vector256.Create(cellsZ.ToScalar()),
            Vector256.Create(cellsW.ToScalar()));
        int box0 = (int)boxes.ToScalar();
        (maskLow, maskHigh) = (Unsafe.Add(ref boxRef, box0), Unsafe.Add(ref boxRef, box0 + 1));
        uint others = all & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY) & Vector256.Equals(cellsZ, runZ) & Vector256.Equals(cellsW, runW)).ExtractMostSignificantBits();
        if (others == NoLane)
        {
            OrBox4D(ref boxRef, (int)boxes.GetElement(Lane1), ref maskLow, ref maskHigh);
            OrBox4D(ref boxRef, (int)boxes.GetElement(Components2D), ref maskLow, ref maskHigh);
            OrBox4D(ref boxRef, (int)boxes.GetElement(Components3D), ref maskLow, ref maskHigh);
        }
        else
        {
            AdvanceRun4DDirect(ref line, 0, all & ~1u, others, cellsX, cellsY, cellsZ, cellsW, boxes, ref boxRef, ref runX, ref runY, ref runZ, ref runW, ref maskLow, ref maskHigh, ref runStart, ref cellsRef, ref mru, ref xsRef, destination);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AdvanceRun4DDirect(
        ref GridLine line,
        int at,
        uint before,
        uint others,
        Vector256<double> cellsX,
        Vector256<double> cellsY,
        Vector256<double> cellsZ,
        Vector256<double> cellsW,
        Vector128<uint> boxes,
        ref ulong boxRef,
        ref Vector256<double> runX,
        ref Vector256<double> runY,
        ref Vector256<double> runZ,
        ref Vector256<double> runW,
        ref ulong maskLow,
        ref ulong maskHigh,
        ref int runStart,
        ref GridCell4D cellsRef,
        ref CellMru4D mru,
        ref double xsRef,
        Span<double> destination)
    {
        uint used = before;
        while (others != 0)
        {
            int lane = BitOperations.TrailingZeroCount(others);
            OrBoxRange4D(ref boxRef, boxes, before, lane, ref maskLow, ref maskHigh);
            if (at + lane > runStart)
            {
                Run4DDirect(ref line, runStart, at + lane, runX.ToScalar(), runY.ToScalar(), runZ.ToScalar(), runW.ToScalar(), maskLow, maskHigh, ref cellsRef, ref mru, ref xsRef, destination);
            }

            runStart = at + lane;
            int boxOffset = (int)Extract(boxes, lane);
            (maskLow, maskHigh) = (Unsafe.Add(ref boxRef, boxOffset), Unsafe.Add(ref boxRef, boxOffset + 1));
            (runX, runY, runZ, runW) = (
                Vector256.Create(Extract(cellsX, lane)),
                Vector256.Create(Extract(cellsY, lane)),
                Vector256.Create(Extract(cellsZ, lane)),
                Vector256.Create(Extract(cellsW, lane)));
            before = used & ~((2u << lane) - 1);
            others = before & ~(Vector256.Equals(cellsX, runX) & Vector256.Equals(cellsY, runY) & Vector256.Equals(cellsZ, runZ) & Vector256.Equals(cellsW, runW)).ExtractMostSignificantBits();
        }

        OrBoxRange4D(ref boxRef, boxes, before, Vector256<double>.Count, ref maskLow, ref maskHigh);
    }

    private static bool Runs4DDirect128(
        ref GridLine line,
        Span<double> destination,
        Span<GridCell4D> cells,
        ReadOnlySpan<double> xsBuffer)
    {
        int width = Vector128<double>.Count;
        uint all = (1u << width) - 1;
        var runX = Vector128.Create(double.NaN);
        (Vector128<double> runY, Vector128<double> runZ, Vector128<double> runW) = (runX, runX, runX);
        (double cellX, double cellY, double cellZ, double cellW) = (double.NaN, double.NaN, double.NaN, double.NaN);
        (ulong maskLow, ulong maskHigh) = (0UL, 0UL);
        int runStart = 0;
        ref ulong boxRef = ref MemoryMarshal.GetReference(BoxPoints4D);
        ref GridCell4D cellsRef = ref MemoryMarshal.GetReference(cells);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);

        for (int at = 0; at < destination.Length; at += width)
        {
            var xs = Vector128.LoadUnsafe(ref xsRef, (nuint)at);
            Skew4D128(xs, ref line, out Skewed128 skewed, out uint taken);
            uint used = destination.Length - at >= width ? all : (1u << (destination.Length - at)) - 1;

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk with the fallback path, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            Vector128<ulong> boxes = BoxIndices4D128(ref skewed);
            uint others = used & ~(Vector128.Equals(skewed.CellX, runX) & Vector128.Equals(skewed.CellY, runY) & Vector128.Equals(skewed.CellZ, runZ) & Vector128.Equals(skewed.CellW, runW)).ExtractMostSignificantBits();
            uint before = used;
            while (others != 0)
            {
                int lane = BitOperations.TrailingZeroCount(others);
                OrBoxRange4D128(ref boxRef, boxes, before, lane, ref maskLow, ref maskHigh);
                if (at + lane > runStart)
                {
                    Run4DDirect128(ref line, runStart, at + lane, cellX, cellY, cellZ, cellW, maskLow, maskHigh, ref cellsRef, ref xsRef, destination);
                }

                runStart = at + lane;
                int box = (int)Extract(boxes, lane) * BoxWords4D;
                (maskLow, maskHigh) = (Unsafe.Add(ref boxRef, box), Unsafe.Add(ref boxRef, box + 1));
                cellX = Extract(skewed.CellX, lane);
                cellY = Extract(skewed.CellY, lane);
                cellZ = Extract(skewed.CellZ, lane);
                cellW = Extract(skewed.CellW, lane);
                (runX, runY, runZ, runW) = (Vector128.Create(cellX), Vector128.Create(cellY), Vector128.Create(cellZ), Vector128.Create(cellW));
                before = used & ~((2u << lane) - 1);
                others = before & ~(Vector128.Equals(skewed.CellX, runX) & Vector128.Equals(skewed.CellY, runY) & Vector128.Equals(skewed.CellZ, runZ) & Vector128.Equals(skewed.CellW, runW)).ExtractMostSignificantBits();
            }

            OrBoxRange4D128(ref boxRef, boxes, before, width, ref maskLow, ref maskHigh);
        }

        Run4DDirect128(ref line, runStart, destination.Length, cellX, cellY, cellZ, cellW, maskLow, maskHigh, ref cellsRef, ref xsRef, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref GridCell4D LookupCell4D(long seed, double cellX, double cellY, double cellZ, double cellW, ref GridCell4D cellsRef)
    {
        int ix = CellBits(cellX);
        int iy = CellBits(cellY);
        int iz = CellBits(cellZ);
        int iw = CellBits(cellW);
        int cellSlot = CellSlot4D(ix, iy, iz, iw, GridCells4D - 1);
        ref GridCell4D cell = ref Unsafe.Add(ref cellsRef, cellSlot);
        if (cell.X != cellX || cell.Y != cellY || cell.Z != cellZ || cell.W != cellW)
        {
            ref GridCell4D other = ref Unsafe.Add(ref cellsRef, cellSlot ^ 1);
            if (other.X == cellX && other.Y == cellY && other.Z == cellZ && other.W == cellW)
            {
                return ref other;
            }

            cell = ref double.IsNaN(cell.X) ? ref cell : ref other;
            (cell.X, cell.Y, cell.Z, cell.W) = (cellX, cellY, cellZ, cellW);
            FillCell4D(seed, ix, iy, iz, iw, cell.Numbers);
        }

        return ref cell;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref GridCell4D LookupCell4D256(long seed, double cellX, double cellY, double cellZ, double cellW, ref GridCell4D cellsRef, ref CellMru4D mru)
    {
        uint match = (Vector256.Equals(mru.X, Vector256.Create(cellX))
            & Vector256.Equals(mru.Y, Vector256.Create(cellY))
            & Vector256.Equals(mru.Z, Vector256.Create(cellZ))
            & Vector256.Equals(mru.W, Vector256.Create(cellW))).ExtractMostSignificantBits();
        if (match != NoLane)
        {
            int lane = BitOperations.TrailingZeroCount(match);
            int slot = (int)((mru.Slots >> (lane << SlotShift4D)) & byte.MaxValue);
            return ref Unsafe.Add(ref cellsRef, slot);
        }

        return ref LookupCellSlow4D(seed, cellX, cellY, cellZ, cellW, ref cellsRef, ref mru);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ref GridCell4D LookupCellSlow4D(long seed, double cellX, double cellY, double cellZ, double cellW, ref GridCell4D cellsRef, ref CellMru4D mru)
    {
        int ix = CellBits(cellX);
        int iy = CellBits(cellY);
        int iz = CellBits(cellZ);
        int iw = CellBits(cellW);
        int cellSlot = CellSlot4D(ix, iy, iz, iw, GridCells4D - 1);
        ref GridCell4D cell = ref Unsafe.Add(ref cellsRef, cellSlot);
        bool filled = false;
        if (cell.X != cellX || cell.Y != cellY || cell.Z != cellZ || cell.W != cellW)
        {
            int otherSlot = cellSlot ^ 1;
            ref GridCell4D other = ref Unsafe.Add(ref cellsRef, otherSlot);
            if (other.X == cellX && other.Y == cellY && other.Z == cellZ && other.W == cellW)
            {
                cellSlot = otherSlot;
                cell = ref other;
            }
            else
            {
                if (!double.IsNaN(cell.X))
                {
                    cellSlot = otherSlot;
                    cell = ref other;
                }

                (cell.X, cell.Y, cell.Z, cell.W) = (cellX, cellY, cellZ, cellW);
                FillCell4D(seed, ix, iy, iz, iw, cell.Numbers);
                filled = true;
            }
        }

        RecordCellMru4D(cellX, cellY, cellZ, cellW, cellSlot, filled, ref mru);
        return ref cell;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RecordCellMru4D(double cellX, double cellY, double cellZ, double cellW, int cellSlot, bool filled, ref CellMru4D mru)
    {
        if (filled)
        {
            // Invalidate any MRU lane whose cell slot was just overwritten.
            for (int lane = 0; lane < Vector256<double>.Count; lane++)
            {
                if (((mru.Slots >> (lane << SlotShift4D)) & byte.MaxValue) == (uint)cellSlot)
                {
                    mru.X = mru.X.WithElement(lane, double.NaN);
                }
            }
        }

        int mruIndex = mru.Next;
        mru.Next = (mruIndex + 1) & (Vector256<double>.Count - 1);
        mru.X = mru.X.WithElement(mruIndex, cellX);
        mru.Y = mru.Y.WithElement(mruIndex, cellY);
        mru.Z = mru.Z.WithElement(mruIndex, cellZ);
        mru.W = mru.W.WithElement(mruIndex, cellW);
        int shift = mruIndex << SlotShift4D;
        mru.Slots = (mru.Slots & ~((uint)byte.MaxValue << shift)) | ((uint)cellSlot << shift);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run4DDirect(
        ref GridLine line,
        int runStart,
        int runEnd,
        double cellX,
        double cellY,
        double cellZ,
        double cellW,
        ulong maskLow,
        ulong maskHigh,
        ref GridCell4D cellsRef,
        ref CellMru4D mru,
        ref double xsRef,
        Span<double> destination)
    {
        ref GridCell4D cell = ref LookupCell4D256(line.Seed, cellX, cellY, cellZ, cellW, ref cellsRef, ref mru);
        ref byte numRef = ref MemoryMarshal.GetReference((Span<byte>)cell.Numbers);
        double squish = (cellX + cellY + cellZ + cellW + 0.0) * SQUISH_4D;
        double baseX = cellX + squish;
        double dy0 = line.Y - (cellY + squish);
        double dz0 = line.Z - (cellZ + squish);
        double dw0 = line.W - (cellW + squish);
        int width = Vector256<double>.Count;
        int len = runEnd - runStart;

        if (len <= width * Components2D)
        {
            RunBoundsUnsafe(ref xsRef, baseX, runStart, runEnd, out _, out double dLo, out double dHi);
            ulong hitLow = FilterShortMasks4D256(maskLow, maskHigh, dy0, dz0, dw0, dLo, dHi, out ulong hitHigh);
            ref double xsAt = ref Unsafe.Add(ref xsRef, runStart);
            ref double destAt = ref Unsafe.Add(ref MemoryMarshal.GetReference(destination), runStart);
            uint zeroMask = len <= width
                ? Eval1Vec4D(hitLow, hitHigh, len, baseX, dy0, dz0, dw0, ref numRef, ref xsAt, ref destAt)
                : Eval2Vec4D(hitLow, hitHigh, len, baseX, dy0, dz0, dw0, ref numRef, ref xsAt, ref destAt);
            if (zeroMask != NoLane)
            {
                FixZeroRun4D(ref line, runStart, len, destination);
            }
        }
        else if (len <= ShortRunLimit)
        {
            Short4DDirectLong256(ref line, runStart, runEnd, baseX, dy0, dz0, dw0, maskLow, maskHigh, ref numRef, ref xsRef, destination);
        }
        else
        {
            RunLong4DDirect(ref line, runStart, runEnd, maskLow, maskHigh, dy0, dz0, dw0, baseX, ref numRef, ref xsRef, destination);
        }
    }

    private static void Run4DDirect128(
        ref GridLine line,
        int runStart,
        int runEnd,
        double cellX,
        double cellY,
        double cellZ,
        double cellW,
        ulong maskLow,
        ulong maskHigh,
        ref GridCell4D cellsRef,
        ref double xsRef,
        Span<double> destination)
    {
        ref GridCell4D cell = ref LookupCell4D(line.Seed, cellX, cellY, cellZ, cellW, ref cellsRef);
        ref byte numRef = ref MemoryMarshal.GetReference((Span<byte>)cell.Numbers);
        double squish = (cellX + cellY + cellZ + cellW + 0.0) * SQUISH_4D;
        double baseX = cellX + squish;
        double dy0 = line.Y - (cellY + squish);
        double dz0 = line.Z - (cellZ + squish);
        double dw0 = line.W - (cellW + squish);

        if (runEnd - runStart <= ShortRunLimit)
        {
            Short4DDirect128(ref line, runStart, runEnd, baseX, dy0, dz0, dw0, maskLow, maskHigh, ref numRef, ref xsRef, destination);
        }
        else
        {
            RunLong4DDirect(ref line, runStart, runEnd, maskLow, maskHigh, dy0, dz0, dw0, baseX, ref numRef, ref xsRef, destination);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Short4DDirectLong256(
        ref GridLine line,
        int runStart,
        int runEnd,
        double baseX,
        double dy0,
        double dz0,
        double dw0,
        ulong maskLow,
        ulong maskHigh,
        ref byte numRef,
        ref double xsRef,
        Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * Components2D;
        int len = runEnd - runStart;
        int nextStart = runStart + pairWidth;
        RunBoundsUnsafe(ref xsRef, baseX, runStart, nextStart, out _, out double dLo0, out double dHi0);
        RunBoundsUnsafe(ref xsRef, baseX, nextStart, runEnd, out _, out double dLo1, out double dHi1);
        ulong hit0Low = FilterShortMasksSplit4D256(maskLow, maskHigh, dy0, dz0, dw0, dLo0, dHi0, dLo1, dHi1, out ulong hit0High, out ulong hit1Low, out ulong hit1High);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref double xsStart = ref Unsafe.Add(ref xsRef, runStart);
        ref double destStart = ref Unsafe.Add(ref destRef, runStart);
        uint zeroMask = Eval2Vec4D(hit0Low, hit0High, pairWidth, baseX, dy0, dz0, dw0, ref numRef, ref xsStart, ref destStart);
        int remLen = len - pairWidth;
        ref double xsNext = ref Unsafe.Add(ref xsRef, nextStart);
        ref double destNext = ref Unsafe.Add(ref destRef, nextStart);
        zeroMask |= remLen <= width
            ? Eval1Vec4D(hit1Low, hit1High, remLen, baseX, dy0, dz0, dw0, ref numRef, ref xsNext, ref destNext)
            : Eval2Vec4D(hit1Low, hit1High, remLen, baseX, dy0, dz0, dw0, ref numRef, ref xsNext, ref destNext);
        if (zeroMask != NoLane)
        {
            FixZeroRun4D(ref line, runStart, len, destination);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Eval1Vec4D(
        ulong maskLow,
        ulong maskHigh,
        int len,
        double baseX,
        double dy0,
        double dz0,
        double dw0,
        ref byte numRef,
        ref double xsAt,
        ref double destAt)
    {
        const int half = RowPoints4D / BoxWords4D;
        var two = Vector256.Create(SupportRadiusSquared);
        Vector256<double> zero = Vector256<double>.Zero;
        var yzw0 = Vector256.Create(0.0, dy0, dz0, dw0);
        Vector256<double> d0 = Vector256.LoadUnsafe(ref xsAt) - Vector256.Create(baseX);
        Vector256<double> s0 = zero;
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants4D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients4D);
        Direct1VecWord4D(maskLow, yzw0, d0, two, zero, ref constRef, ref gradRef, ref numRef, ref s0);
        Direct1VecWord4D(maskHigh, yzw0, d0, two, zero, ref Unsafe.Add(ref constRef, half * Components4D), ref gradRef, ref Unsafe.Add(ref numRef, half), ref s0);
        var clamped = Vector256.MaxNative(Vector256.MinNative(s0 * Vector256.Create(NORM_4D), Vector256.Create(1.0)), Vector256.Create(-1.0));
        uint zeroMask = Vector256.Equals(s0, zero).ExtractMostSignificantBits();
        if (len == Vector256<double>.Count)
        {
            clamped.StoreUnsafe(ref destAt);
        }
        else
        {
            StoreTailValues4D(len, clamped, ref destAt);
            zeroMask &= (1u << len) - 1;
        }

        return zeroMask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Direct1VecWord4D(
        ulong mask,
        Vector256<double> yzw0,
        Vector256<double> d0,
        Vector256<double> two,
        Vector256<double> zero,
        ref double constRef,
        ref double gradRef,
        ref byte numRef,
        ref Vector256<double> s0)
    {
        while (mask != 0)
        {
            int point = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int ci = point * Components4D;
            int gi = Unsafe.Add(ref numRef, point) * Components4D;
            Vector256<double> dx = d0 + Vector256.Create(Unsafe.Add(ref constRef, ci));
            Vector256<double> attn = two - (dx * dx);
            Vector256<double> dot = Vector256.Create(Unsafe.Add(ref gradRef, gi)) * dx;
            Vector256<double> d = Vector256.LoadUnsafe(ref constRef, (nuint)ci) + yzw0;
            Vector256<double> d2 = d * d;
            Vector256<double> gd = Vector256.LoadUnsafe(ref gradRef, (nuint)gi) * d;
            attn -= Avx2.Permute4x64(d2, 0x55);
            dot += Avx2.Permute4x64(gd, 0x55);
            attn -= Avx2.Permute4x64(d2, 0xAA);
            dot += Avx2.Permute4x64(gd, 0xAA);
            attn = Vector256.MaxNative(attn - Avx2.Permute4x64(d2, 0xFF), zero);
            attn *= attn;
            attn *= attn;
            s0 += attn * (dot + Avx2.Permute4x64(gd, 0xFF));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Eval2Vec4D(
        ulong maskLow,
        ulong maskHigh,
        int len,
        double baseX,
        double dy0,
        double dz0,
        double dw0,
        ref byte numRef,
        ref double xsAt,
        ref double destAt)
    {
        const int half = RowPoints4D / BoxWords4D;
        int width = Vector256<double>.Count;
        var two = Vector256.Create(SupportRadiusSquared);
        Vector256<double> zero = Vector256<double>.Zero;
        var fromX = Vector256.Create(baseX);
        var yzw0 = Vector256.Create(0.0, dy0, dz0, dw0);
        Vector256<double> d0 = Vector256.LoadUnsafe(ref xsAt) - fromX;
        Vector256<double> d1 = Vector256.LoadUnsafe(ref xsAt, (nuint)width) - fromX;
        Vector256<double> s0 = zero;
        Vector256<double> s1 = zero;
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants4D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients4D);
        Direct2VecWord4D(maskLow, yzw0, d0, d1, two, zero, ref constRef, ref gradRef, ref numRef, ref s0, ref s1);
        Direct2VecWord4D(maskHigh, yzw0, d0, d1, two, zero, ref Unsafe.Add(ref constRef, half * Components4D), ref gradRef, ref Unsafe.Add(ref numRef, half), ref s0, ref s1);
        var norm = Vector256.Create(NORM_4D);
        var one = Vector256.Create(1.0);
        var negOne = Vector256.Create(-1.0);
        var c0 = Vector256.MaxNative(Vector256.MinNative(s0 * norm, one), negOne);
        var c1 = Vector256.MaxNative(Vector256.MinNative(s1 * norm, one), negOne);
        c0.StoreUnsafe(ref destAt);
        int tail = len - width;
        if (tail == width)
        {
            c1.StoreUnsafe(ref destAt, (nuint)width);
            return (Vector256.Equals(s0, zero) | Vector256.Equals(s1, zero)).ExtractMostSignificantBits();
        }

        StoreTailValues4D(tail, c1, ref Unsafe.Add(ref destAt, width));
        return Vector256.Equals(s0, zero).ExtractMostSignificantBits()
            | (Vector256.Equals(s1, zero).ExtractMostSignificantBits() & ((1u << tail) - 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Direct2VecPoint4D(
        int point,
        Vector256<double> yzw0,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> two,
        Vector256<double> zero,
        ref double constRef,
        ref double gradRef,
        ref byte numRef,
        ref Vector256<double> s0,
        ref Vector256<double> s1)
    {
        int ci = point * Components4D;
        int gi = Unsafe.Add(ref numRef, point) * Components4D;
        var cx = Vector256.Create(Unsafe.Add(ref constRef, ci));
        Vector256<double> dx0 = d0 + cx;
        Vector256<double> dx1 = d1 + cx;
        Vector256<double> a = two - (dx0 * dx0);
        Vector256<double> b = two - (dx1 * dx1);
        var gx = Vector256.Create(Unsafe.Add(ref gradRef, gi));
        Vector256<double> dot0 = gx * dx0;
        Vector256<double> dot1 = gx * dx1;
        Vector256<double> d = Vector256.LoadUnsafe(ref constRef, (nuint)ci) + yzw0;
        Vector256<double> d2 = d * d;
        Vector256<double> gd = Vector256.LoadUnsafe(ref gradRef, (nuint)gi) * d;
        Vector256<double> dy2 = Avx2.Permute4x64(d2, 0x55);
        a -= dy2;
        b -= dy2;
        Vector256<double> py = Avx2.Permute4x64(gd, 0x55);
        dot0 += py;
        dot1 += py;
        Vector256<double> dz2 = Avx2.Permute4x64(d2, 0xAA);
        a -= dz2;
        b -= dz2;
        Vector256<double> pz = Avx2.Permute4x64(gd, 0xAA);
        dot0 += pz;
        dot1 += pz;
        Vector256<double> dw2 = Avx2.Permute4x64(d2, 0xFF);
        a = Vector256.MaxNative(a - dw2, zero);
        b = Vector256.MaxNative(b - dw2, zero);
        a *= a;
        b *= b;
        a *= a;
        b *= b;
        Vector256<double> pw = Avx2.Permute4x64(gd, 0xFF);
        s0 += a * (dot0 + pw);
        s1 += b * (dot1 + pw);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Direct2VecWord4D(
        ulong mask,
        Vector256<double> yzw0,
        Vector256<double> d0,
        Vector256<double> d1,
        Vector256<double> two,
        Vector256<double> zero,
        ref double constRef,
        ref double gradRef,
        ref byte numRef,
        ref Vector256<double> s0,
        ref Vector256<double> s1)
    {
        while (mask != 0)
        {
            int point = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            Direct2VecPoint4D(point, yzw0, d0, d1, two, zero, ref constRef, ref gradRef, ref numRef, ref s0, ref s1);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong FilterShortMasksSplit4D256(
        ulong maskLow,
        ulong maskHigh,
        double dy0,
        double dz0,
        double dw0,
        double dLo0,
        double dHi0,
        double dLo1,
        double dHi1,
        out ulong hit0High,
        out ulong hit1Low,
        out ulong hit1High)
    {
        const int half = RowPoints4D / BoxWords4D;
        ref double cxRef = ref MemoryMarshal.GetReference(RowCx128);
        ref double cyRef = ref MemoryMarshal.GetReference(RowCy128);
        ref double czRef = ref MemoryMarshal.GetReference(RowCz128);
        ref double cwRef = ref MemoryMarshal.GetReference(RowCw128);
        var vDy0 = Vector256.Create(dy0);
        var vDz0 = Vector256.Create(dz0);
        var vDw0 = Vector256.Create(dw0);
        var vLo0 = Vector256.Create(dLo0);
        var vHi0 = Vector256.Create(dHi0);
        var vLo1 = Vector256.Create(dLo1);
        var vHi1 = Vector256.Create(dHi1);
        var vBound = Vector256.Create(SupportRadiusSquared + ReachSlack);
        Vector256<double> zero = Vector256<double>.Zero;

        ulong hit0Low = FilterWordSplit4D256(maskLow, 0, vDy0, vDz0, vDw0, vLo0, vHi0, vLo1, vHi1, vBound, zero, ref cxRef, ref cyRef, ref czRef, ref cwRef, out hit1Low);
        hit0High = FilterWordSplit4D256(maskHigh, half, vDy0, vDz0, vDw0, vLo0, vHi0, vLo1, vHi1, vBound, zero, ref cxRef, ref cyRef, ref czRef, ref cwRef, out hit1High);
        return hit0Low;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong FilterWordSplit4D256(
        ulong mask,
        int offset,
        Vector256<double> vDy0,
        Vector256<double> vDz0,
        Vector256<double> vDw0,
        Vector256<double> vLo0,
        Vector256<double> vHi0,
        Vector256<double> vLo1,
        Vector256<double> vHi1,
        Vector256<double> vBound,
        Vector256<double> zero,
        ref double cxRef,
        ref double cyRef,
        ref double czRef,
        ref double cwRef,
        out ulong hit1)
    {
        int width = Vector256<double>.Count;
        ulong m = mask;
        ulong h0 = 0;
        ulong h1 = 0;

        while (m != 0)
        {
            int g = BitOperations.TrailingZeroCount(m) & -width;
            m &= ~(NibbleMask4D << g);
            nuint idx = (nuint)(offset + g);
            Vector256<double> dy = vDy0 + Vector256.LoadUnsafe(ref cyRef, idx);
            Vector256<double> dz = vDz0 + Vector256.LoadUnsafe(ref czRef, idx);
            Vector256<double> dw = vDw0 + Vector256.LoadUnsafe(ref cwRef, idx);
            Vector256<double> rem = vBound - (dy * dy) - ((dz * dz) + (dw * dw));
            var cx = Vector256.LoadUnsafe(ref cxRef, idx);
            var cl0 = Vector256.MaxNative(cx + vLo0, Vector256.MinNative(cx + vHi0, zero));
            h0 |= (ulong)Vector256.GreaterThan(rem, cl0 * cl0).ExtractMostSignificantBits() << g;
            var cl1 = Vector256.MaxNative(cx + vLo1, Vector256.MinNative(cx + vHi1, zero));
            h1 |= (ulong)Vector256.GreaterThan(rem, cl1 * cl1).ExtractMostSignificantBits() << g;
        }

        hit1 = h1 & mask;
        return h0 & mask;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong FilterShortMasks4D256(
        ulong maskLow,
        ulong maskHigh,
        double dy0,
        double dz0,
        double dw0,
        double dLo,
        double dHi,
        out ulong hitHigh)
    {
        const int half = RowPoints4D / BoxWords4D;
        ref double cxRef = ref MemoryMarshal.GetReference(RowCx128);
        ref double cyRef = ref MemoryMarshal.GetReference(RowCy128);
        ref double czRef = ref MemoryMarshal.GetReference(RowCz128);
        ref double cwRef = ref MemoryMarshal.GetReference(RowCw128);
        var vDy0 = Vector256.Create(dy0);
        var vDz0 = Vector256.Create(dz0);
        var vDw0 = Vector256.Create(dw0);
        var vLo = Vector256.Create(dLo);
        var vHi = Vector256.Create(dHi);
        var vBound = Vector256.Create(SupportRadiusSquared + ReachSlack);
        Vector256<double> zero = Vector256<double>.Zero;

        ulong hitLow = FilterWord4D256(maskLow, 0, vDy0, vDz0, vDw0, vLo, vHi, vBound, zero, ref cxRef, ref cyRef, ref czRef, ref cwRef);
        hitHigh = FilterWord4D256(maskHigh, half, vDy0, vDz0, vDw0, vLo, vHi, vBound, zero, ref cxRef, ref cyRef, ref czRef, ref cwRef);
        return hitLow;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong FilterWord4D256(
        ulong mask,
        int offset,
        Vector256<double> vDy0,
        Vector256<double> vDz0,
        Vector256<double> vDw0,
        Vector256<double> vLo,
        Vector256<double> vHi,
        Vector256<double> vBound,
        Vector256<double> zero,
        ref double cxRef,
        ref double cyRef,
        ref double czRef,
        ref double cwRef)
    {
        int width = Vector256<double>.Count;
        ulong m = mask;
        ulong hit = 0;

        while (m != 0)
        {
            int g = BitOperations.TrailingZeroCount(m) & -width;
            m &= ~(NibbleMask4D << g);
            nuint idx = (nuint)(offset + g);
            Vector256<double> dy = vDy0 + Vector256.LoadUnsafe(ref cyRef, idx);
            Vector256<double> dz = vDz0 + Vector256.LoadUnsafe(ref czRef, idx);
            Vector256<double> dw = vDw0 + Vector256.LoadUnsafe(ref cwRef, idx);
            Vector256<double> rem = vBound - (dy * dy) - ((dz * dz) + (dw * dw));
            var cx = Vector256.LoadUnsafe(ref cxRef, idx);
            var cl = Vector256.MaxNative(cx + vLo, Vector256.MinNative(cx + vHi, zero));
            hit |= (ulong)Vector256.GreaterThan(rem, cl * cl).ExtractMostSignificantBits() << g;
        }

        return hit & mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong FilterShortMask4D(
        ulong mask,
        int offset,
        double dy0,
        double dz0,
        double dw0,
        double dLo,
        double dHi,
        ref double constRef)
    {
        ulong hit = 0;
        while (mask != 0)
        {
            int bit = BitOperations.TrailingZeroCount(mask);
            ulong lsb = 1UL << bit;
            mask &= mask - 1;
            int ci = (offset + bit) * Components4D;
            double cx = Unsafe.Add(ref constRef, ci);
            double dy = dy0 + Unsafe.Add(ref constRef, ci + 1);
            double dz = dz0 + Unsafe.Add(ref constRef, ci + Components2D);
            double dw = dw0 + Unsafe.Add(ref constRef, ci + Components3D);
            double left = SupportRadiusSquared - (dy * dy) - (dz * dz) - (dw * dw);
            double dxLo = dLo + cx;
            double dxHi = dHi + cx;
            double closest = ClosestToZeroNative(dxLo, dxHi);
            hit |= left - (closest * closest) > -ReachSlack ? lsb : 0UL;
        }

        return hit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double ClosestToZeroNative(double dxLo, double dxHi)
    {
        return Vector128.MaxNative(
            Vector128.CreateScalarUnsafe(dxLo),
            Vector128.MinNative(Vector128.CreateScalarUnsafe(dxHi), Vector128<double>.Zero)).ToScalar();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunBoundsUnsafe(ref double xsRef, double baseX, int runStart, int runEnd, out double firstDistance, out double dLo, out double dHi)
    {
        firstDistance = Unsafe.Add(ref xsRef, runStart) - baseX;
        double lastDistance = Unsafe.Add(ref xsRef, runEnd - 1) - baseX;
        dLo = firstDistance <= lastDistance ? firstDistance : lastDistance;
        dHi = firstDistance <= lastDistance ? lastDistance : firstDistance;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTailValues4D(int count, Vector256<double> values, ref double destAt)
    {
        destAt = values.ToScalar();
        if (count >= Components2D)
        {
            Unsafe.Add(ref destAt, 1) = values.GetElement(1);
        }

        if (count > Components2D)
        {
            Unsafe.Add(ref destAt, Components2D) = values.GetElement(Components2D);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FixZeroRun4D(ref GridLine line, int start, int len, Span<double> destination)
    {
        for (int i = 0; i < len; i++)
        {
            int at = start + i;
            if (destination[at] == 0.0)
            {
                double x = line.X + ((line.First + at) * line.StepX);
                destination[at] = Noise(line.Seed, x, line.Y, line.Z, line.W);
            }
        }
    }

    private static void Short4DDirect128(
        ref GridLine line,
        int runStart,
        int runEnd,
        double baseX,
        double dy0,
        double dz0,
        double dw0,
        ulong maskLow,
        ulong maskHigh,
        ref byte numRef,
        ref double xsRef,
        Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int pairWidth = width * 2;
        int len = runEnd - runStart;
        var two = Vector128.Create(SupportRadiusSquared);
        var fromX = Vector128.Create(baseX);
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants4D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients4D);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        const int half = RowPoints4D / BoxWords4D;

        // UGG override: UGG3105
        // Why: Picks the direct loop matching the run length; all branches produce the same values.
        if (len <= width)
        {
            Vector128<double> d0 = Vector128.LoadUnsafe(ref xsRef, (nuint)runStart) - fromX;
            Vector128<double> s0 = Vector128<double>.Zero;
            Direct1VecWord4D128(maskLow, 0, dy0, dz0, dw0, d0, two, ref constRef, ref gradRef, ref numRef, ref s0);
            Direct1VecWord4D128(maskHigh, half, dy0, dz0, dw0, d0, two, ref constRef, ref gradRef, ref numRef, ref s0);
            if (len == width)
            {
                StoreVector128(ref line, runStart, s0, ref destRef, destination);
            }
            else
            {
                StoreFallback128(ref line, runStart, len, s0, destination);
            }

            return;
        }

        // UGG override: UGG3105
        // Why: Picks the direct loop matching the run length; all branches produce the same values.
        if (len <= pairWidth)
        {
            Vector128<double> d0 = Vector128.LoadUnsafe(ref xsRef, (nuint)runStart) - fromX;
            Vector128<double> d1 = Vector128.LoadUnsafe(ref xsRef, (nuint)(runStart + width)) - fromX;
            Vector128<double> s0 = Vector128<double>.Zero;
            Vector128<double> s1 = Vector128<double>.Zero;
            Direct2VecWord4D128(maskLow, 0, dy0, dz0, dw0, d0, d1, two, ref constRef, ref gradRef, ref numRef, ref s0, ref s1);
            Direct2VecWord4D128(maskHigh, half, dy0, dz0, dw0, d0, d1, two, ref constRef, ref gradRef, ref numRef, ref s0, ref s1);
            if (len == pairWidth)
            {
                StorePair128(ref line, runStart, s0, s1, ref destRef, destination);
            }
            else
            {
                StoreVector128(ref line, runStart, s0, ref destRef, destination);
                StoreFallback128(ref line, runStart + width, len - width, s1, destination);
            }

            return;
        }

        Short4DDirectLong128(ref line, runStart, runEnd, baseX, dy0, dz0, dw0, maskLow, maskHigh, ref constRef, ref gradRef, ref numRef, ref xsRef, ref destRef, destination);
    }

    private static void Short4DDirectLong128(
        ref GridLine line,
        int runStart,
        int runEnd,
        double baseX,
        double dy0,
        double dz0,
        double dw0,
        ulong maskLow,
        ulong maskHigh,
        ref double constRef,
        ref double gradRef,
        ref byte numRef,
        ref double xsRef,
        ref double destRef,
        Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int pairWidth = width * 2;
        const int half = RowPoints4D / BoxWords4D;
        var two = Vector128.Create(SupportRadiusSquared);
        var fromX = Vector128.Create(baseX);
        RunBoundsUnsafe(ref xsRef, baseX, runStart, runEnd, out _, out double dLo, out double dHi);
        ulong hitLow = FilterShortMask4D(maskLow, 0, dy0, dz0, dw0, dLo, dHi, ref constRef);
        ulong hitHigh = FilterShortMask4D(maskHigh, half, dy0, dz0, dw0, dLo, dHi, ref constRef);
        int at = runStart;

        for (; at <= runEnd - pairWidth; at += pairWidth)
        {
            Vector128<double> d0 = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector128<double> d1 = Vector128.LoadUnsafe(ref xsRef, (nuint)(at + width)) - fromX;
            Vector128<double> s0 = Vector128<double>.Zero;
            Vector128<double> s1 = Vector128<double>.Zero;
            Direct2VecWord4D128(hitLow, 0, dy0, dz0, dw0, d0, d1, two, ref constRef, ref gradRef, ref numRef, ref s0, ref s1);
            Direct2VecWord4D128(hitHigh, half, dy0, dz0, dw0, d0, d1, two, ref constRef, ref gradRef, ref numRef, ref s0, ref s1);
            StorePair128(ref line, at, s0, s1, ref destRef, destination);
        }

        if (at <= runEnd - width)
        {
            Vector128<double> d0 = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector128<double> s0 = Vector128<double>.Zero;
            Direct1VecWord4D128(hitLow, 0, dy0, dz0, dw0, d0, two, ref constRef, ref gradRef, ref numRef, ref s0);
            Direct1VecWord4D128(hitHigh, half, dy0, dz0, dw0, d0, two, ref constRef, ref gradRef, ref numRef, ref s0);
            StoreVector128(ref line, at, s0, ref destRef, destination);
            at += width;
        }

        if (at < runEnd)
        {
            Vector128<double> d0 = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector128<double> s0 = Vector128<double>.Zero;
            Direct1VecWord4D128(hitLow, 0, dy0, dz0, dw0, d0, two, ref constRef, ref gradRef, ref numRef, ref s0);
            Direct1VecWord4D128(hitHigh, half, dy0, dz0, dw0, d0, two, ref constRef, ref gradRef, ref numRef, ref s0);
            StoreFallback128(ref line, at, runEnd - at, s0, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Direct1VecWord4D128(
        ulong mask,
        int offset,
        double dy0,
        double dz0,
        double dw0,
        Vector128<double> d0,
        Vector128<double> two,
        ref double constRef,
        ref double gradRef,
        ref byte numRef,
        ref Vector128<double> s0)
    {
        while (mask != 0)
        {
            int point = offset + BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int ci = point * Components4D;
            double dy = dy0 + Unsafe.Add(ref constRef, ci + 1);
            double dz = dz0 + Unsafe.Add(ref constRef, ci + Components2D);
            double dw = dw0 + Unsafe.Add(ref constRef, ci + Components3D);
            Vector128<double> dx = d0 + Vector128.Create(Unsafe.Add(ref constRef, ci));
            Vector128<double> attn = two - (dx * dx);
            attn -= Vector128.Create(dy * dy);
            attn -= Vector128.Create(dz * dz);
            attn = Vector128.MaxNative(attn - Vector128.Create(dw * dw), Vector128<double>.Zero);
            attn *= attn;
            attn *= attn;
            int gi = Unsafe.Add(ref numRef, point) * Components4D;
            Vector128<double> dot = Vector128.Create(Unsafe.Add(ref gradRef, gi)) * dx;
            dot += Vector128.Create(Unsafe.Add(ref gradRef, gi + 1) * dy);
            dot += Vector128.Create(Unsafe.Add(ref gradRef, gi + Components2D) * dz);
            s0 += attn * (dot + Vector128.Create(Unsafe.Add(ref gradRef, gi + Components3D) * dw));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Direct2VecWord4D128(
        ulong mask,
        int offset,
        double dy0,
        double dz0,
        double dw0,
        Vector128<double> d0,
        Vector128<double> d1,
        Vector128<double> two,
        ref double constRef,
        ref double gradRef,
        ref byte numRef,
        ref Vector128<double> s0,
        ref Vector128<double> s1)
    {
        while (mask != 0)
        {
            int point = offset + BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int ci = point * Components4D;
            var cx = Vector128.Create(Unsafe.Add(ref constRef, ci));
            Vector128<double> dx0 = d0 + cx;
            Vector128<double> dx1 = d1 + cx;
            Vector128<double> a = two - (dx0 * dx0);
            Vector128<double> b = two - (dx1 * dx1);
            double dy = dy0 + Unsafe.Add(ref constRef, ci + 1);
            var dy2 = Vector128.Create(dy * dy);
            a -= dy2;
            b -= dy2;
            double dz = dz0 + Unsafe.Add(ref constRef, ci + Components2D);
            var dz2 = Vector128.Create(dz * dz);
            a -= dz2;
            b -= dz2;
            double dw = dw0 + Unsafe.Add(ref constRef, ci + Components3D);
            var dw2 = Vector128.Create(dw * dw);
            a = Vector128.MaxNative(a - dw2, Vector128<double>.Zero);
            b = Vector128.MaxNative(b - dw2, Vector128<double>.Zero);
            a *= a;
            b *= b;
            a *= a;
            b *= b;
            int gi = Unsafe.Add(ref numRef, point) * Components4D;
            var gx = Vector128.Create(Unsafe.Add(ref gradRef, gi));
            Vector128<double> dot0 = gx * dx0;
            Vector128<double> dot1 = gx * dx1;
            var py = Vector128.Create(Unsafe.Add(ref gradRef, gi + 1) * (dy0 + Unsafe.Add(ref constRef, ci + 1)));
            dot0 += py;
            dot1 += py;
            var pz = Vector128.Create(Unsafe.Add(ref gradRef, gi + Components2D) * (dz0 + Unsafe.Add(ref constRef, ci + Components2D)));
            dot0 += pz;
            dot1 += pz;
            var pw = Vector128.Create(Unsafe.Add(ref gradRef, gi + Components3D) * (dw0 + Unsafe.Add(ref constRef, ci + Components3D)));
            s0 += a * (dot0 + pw);
            s1 += b * (dot1 + pw);
        }
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunLong4DDirect(
        ref GridLine line,
        int runStart,
        int runEnd,
        ulong maskLow,
        ulong maskHigh,
        double dy0,
        double dz0,
        double dw0,
        double baseX,
        ref byte numRef,
        ref double xsRef,
        Span<double> destination)
    {
        Span<Prepared4D> prepared = stackalloc Prepared4D[RowPoints4D];
        Span<int> froms = stackalloc int[RowPoints4D];
        Span<int> tos = stackalloc int[RowPoints4D];
        Span<Prepared4D> active = stackalloc Prepared4D[RowPoints4D];
        RunBoundsUnsafe(ref xsRef, baseX, runStart, runEnd, out double firstDistance, out double dLo, out double dHi);
        double invStep = 1.0 / line.StepX;
        int length = runEnd - runStart;
        int align = Avx2.IsSupported ? Vector256<double>.Count * 2 : Vector128<double>.Count * 2;
        const int half = RowPoints4D / BoxWords4D;
        int count = 0;
        bool hasPartial = false;

        CollectLongDirect4D(maskLow, 0, dy0, dz0, dw0, firstDistance, dLo, dHi, line.StepX, invStep, runStart, length, align, ref numRef, prepared, froms, tos, ref count, ref hasPartial);
        CollectLongDirect4D(maskHigh, half, dy0, dz0, dw0, firstDistance, dLo, dHi, line.StepX, invStep, runStart, length, align, ref numRef, prepared, froms, tos, ref count, ref hasPartial);
        ReadOnlySpan<double> xsBuffer = MemoryMarshal.CreateReadOnlySpan(ref xsRef, runEnd + Vector256<double>.Count);
        if (!hasPartial)
        {
            Fused4D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], destination);
            return;
        }

        Segments4D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], froms[..count], tos[..count], active, destination);
    }

    private static void CollectLongDirect4D(
        ulong mask,
        int offset,
        double dy0,
        double dz0,
        double dw0,
        double firstDistance,
        double dLo,
        double dHi,
        double stepX,
        double invStep,
        int runStart,
        int length,
        int align,
        ref byte numRef,
        Span<Prepared4D> prepared,
        Span<int> froms,
        Span<int> tos,
        ref int count,
        ref bool hasPartial)
    {
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants4D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients4D);
        ref Prepared4D prepRef = ref MemoryMarshal.GetReference(prepared);
        ref int fromRef = ref MemoryMarshal.GetReference(froms);
        ref int toRef = ref MemoryMarshal.GetReference(tos);

        while (mask != 0)
        {
            int point = offset + BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int ci = point * Components4D;
            double cx = Unsafe.Add(ref constRef, ci);
            double dy = dy0 + Unsafe.Add(ref constRef, ci + 1);
            double dz = dz0 + Unsafe.Add(ref constRef, ci + Components2D);
            double dw = dw0 + Unsafe.Add(ref constRef, ci + Components3D);
            double dySquared = dy * dy;
            double dzSquared = dz * dz;
            double dwSquared = dw * dw;
            double left = SupportRadiusSquared - dySquared - dzSquared - dwSquared;
            if (left > 0.0 && TryRunWindow(cx, left, firstDistance, dLo, dHi, stepX, invStep, length, align, out int from, out int to, ref hasPartial))
            {
                int gi = Unsafe.Add(ref numRef, point) * Components4D;
                Unsafe.Add(ref prepRef, count) = new Prepared4D(
                    cx,
                    dySquared,
                    dzSquared,
                    dwSquared,
                    Unsafe.Add(ref gradRef, gi),
                    Unsafe.Add(ref gradRef, gi + 1) * dy,
                    Unsafe.Add(ref gradRef, gi + Components2D) * dz,
                    Unsafe.Add(ref gradRef, gi + Components3D) * dw);
                Unsafe.Add(ref fromRef, count) = runStart + from;
                Unsafe.Add(ref toRef, count) = runStart + to;
                count++;
            }
        }
    }

    [SkipLocalsInit]
    private static void Grid4DSliced(ref GridLine line, ref GridShape shape, Span<double> destination)
    {
        GridCell last = default;
        last.X = double.NaN;
        Span<GridCell4D> cells = stackalloc GridCell4D[GridCells4D];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i].X = double.NaN;
        }

        Span<Slice4D> slices = stackalloc Slice4D[SliceCache4D];
        for (int i = 0; i < slices.Length; i++)
        {
            slices[i].CellX = double.NaN;
        }

        Span<double> xsBuffer = stackalloc double[ChunkSamples + Vector256<double>.Count];
        Span<Prepared4D> prepared = stackalloc Prepared4D[RowPoints4D];
        bool useRuns = Math.Abs(line.StepX) <= LargestRunStep4D;
        bool prefilled = useRuns && shape.CountX <= ChunkSamples;
        if (prefilled)
        {
            FillXs(line.X, line.StepX, 0, shape.CountX, xsBuffer);
        }

        double invStep = 1.0 / line.StepX;
        int countW = destination.Length / shape.CountX / shape.CountY / shape.CountZ;
        int rowBase = 0;

        for (int l = 0; l < countW; l++)
        {
            line.W = shape.W + (l * shape.StepW);
            for (int k = 0; k < shape.CountZ; k++)
            {
                line.Z = shape.Z + (k * shape.StepZ);
                for (int j = 0; j < shape.CountY; j++)
                {
                    line.Y = shape.Y + (j * shape.StepY);
                    Span<double> values = destination.Slice(rowBase, shape.CountX);
                    rowBase += shape.CountX;
                    RunChunks4D(ref line, invStep, useRuns, prefilled, values, cells, slices, xsBuffer, prepared, ref last);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RunChunks4D(
        ref GridLine line,
        double invStep,
        bool useRuns,
        bool prefilled,
        Span<double> values,
        Span<GridCell4D> cells,
        Span<Slice4D> slices,
        Span<double> xsBuffer,
        Span<Prepared4D> prepared,
        ref GridCell last)
    {
        for (int first = 0; first < values.Length; first += ChunkSamples)
        {
            // UGG override: UGG3104
            // Why: The row is taken a chunk at a time, and the next turn of the loop takes what is past this one.
            Span<double> chunk = values.Slice(first, Math.Min(ChunkSamples, values.Length - first));
            line.First = first;
            if (useRuns && !prefilled)
            {
                FillXs(line.X, line.StepX, first, chunk.Length, xsBuffer);
            }

            bool ran = useRuns && (Avx2.IsSupported
                ? Runs4D(ref line, invStep, chunk, cells, slices, xsBuffer, prepared)
                : Runs4D128(ref line, invStep, chunk, cells, slices, xsBuffer, prepared));
            if (!ran)
            {
                Row(ref line, chunk, ref last);
            }
        }
    }

    private static bool Runs4D(
        ref GridLine line,
        double invStep,
        Span<double> destination,
        Span<GridCell4D> cells,
        Span<Slice4D> slices,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared4D> prepared)
    {
        int width = Vector256<double>.Count;
        uint all = (1u << width) - 1;
        (Vector256<double> y, Vector256<double> z, Vector256<double> w) = (Vector256.Create(line.Y), Vector256.Create(line.Z), Vector256.Create(line.W));
        (Vector256<double> stretchConst, Vector256<double> limit) = (Vector256.Create(STRETCH_4D), Vector256.Create(LaneLimit));
        var runX = Vector256.Create(double.NaN);
        (Vector256<double> runY, Vector256<double> runZ, Vector256<double> runW) = (runX, runX, runX);
        var cell = default(CellKey4D);
        ulong maskLow = 0;
        ulong maskHigh = 0;
        int runStart = 0;
        int fullEnd = destination.Length & -width;
        ref ulong boxRef = ref MemoryMarshal.GetReference(BoxPoints4D);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);

        for (int at = 0; at < fullEnd; at += width)
        {
            var xs = Vector256.LoadUnsafe(ref xsRef, (nuint)at);
            Skew4DGrid(xs, y, z, w, stretchConst, limit, out GridSkew4D skewed, out uint taken);
            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
            if (taken != all)
            {
                return false;
            }

            Vector128<uint> boxes = BoxIndices4D(ref skewed);
            uint others = all & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ) & Vector256.Equals(skewed.CellW, runW)).ExtractMostSignificantBits();
            if (others == NoLane)
            {
                OrAllBoxes4D(ref boxRef, boxes, ref maskLow, ref maskHigh);
            }
            else
            {
                AdvanceRun4D(ref line, invStep, at, all, others, ref skewed, boxes, ref boxRef, ref runX, ref runY, ref runZ, ref runW, ref cell, ref maskLow, ref maskHigh, ref runStart, cells, slices, xsBuffer, prepared, destination);
            }
        }

        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
        if (fullEnd < destination.Length && !Runs4DTail(ref line, invStep, fullEnd, y, z, w, stretchConst, limit, ref boxRef, ref runX, ref runY, ref runZ, ref runW, ref cell, ref maskLow, ref maskHigh, ref runStart, cells, slices, xsBuffer, prepared, destination))
        {
            return false;
        }

        Run4D(ref line, invStep, runStart, destination.Length, ref cell, maskLow, maskHigh, cells, slices, xsBuffer, prepared, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Runs4DTail(
        ref GridLine line,
        double invStep,
        int fullEnd,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        Vector256<double> stretchConst,
        Vector256<double> limit,
        ref ulong boxRef,
        ref Vector256<double> runX,
        ref Vector256<double> runY,
        ref Vector256<double> runZ,
        ref Vector256<double> runW,
        ref CellKey4D cell,
        ref ulong maskLow,
        ref ulong maskHigh,
        ref int runStart,
        Span<GridCell4D> cells,
        Span<Slice4D> slices,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared4D> prepared,
        Span<double> destination)
    {
        uint used = (1u << (destination.Length - fullEnd)) - 1;
        var xs = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(xsBuffer), (nuint)fullEnd);
        Skew4DGrid(xs, y, z, w, stretchConst, limit, out GridSkew4D skewed, out uint taken);
        // UGG override: UGG3102
        // Why: A false answer makes the caller evaluate the chunk four points at a time, which gives or refuses each.
        if ((taken & used) != used)
        {
            return false;
        }

        Vector128<uint> boxes = BoxIndices4D(ref skewed);
        uint others = used & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ) & Vector256.Equals(skewed.CellW, runW)).ExtractMostSignificantBits();
        AdvanceRun4D(ref line, invStep, fullEnd, used, others, ref skewed, boxes, ref boxRef, ref runX, ref runY, ref runZ, ref runW, ref cell, ref maskLow, ref maskHigh, ref runStart, cells, slices, xsBuffer, prepared, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AdvanceRun4D(
        ref GridLine line,
        double invStep,
        int at,
        uint used,
        uint others,
        ref GridSkew4D skewed,
        Vector128<uint> boxes,
        ref ulong boxRef,
        ref Vector256<double> runX,
        ref Vector256<double> runY,
        ref Vector256<double> runZ,
        ref Vector256<double> runW,
        ref CellKey4D cell,
        ref ulong maskLow,
        ref ulong maskHigh,
        ref int runStart,
        Span<GridCell4D> cells,
        Span<Slice4D> slices,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared4D> prepared,
        Span<double> destination)
    {
        uint before = used;
        while (others != 0)
        {
            int lane = BitOperations.TrailingZeroCount(others);
            OrBoxRange4D(ref boxRef, boxes, before, lane, ref maskLow, ref maskHigh);
            if (at + lane > runStart)
            {
                Run4D(ref line, invStep, runStart, at + lane, ref cell, maskLow, maskHigh, cells, slices, xsBuffer, prepared, destination);
            }

            runStart = at + lane;
            int boxOffset = (int)Extract(boxes, lane);
            (maskLow, maskHigh) = (Unsafe.Add(ref boxRef, boxOffset), Unsafe.Add(ref boxRef, boxOffset + 1));
            cell = new CellKey4D { X = Extract(skewed.CellX, lane), Y = Extract(skewed.CellY, lane), Z = Extract(skewed.CellZ, lane), W = Extract(skewed.CellW, lane) };
            (runX, runY, runZ, runW) = (Vector256.Create(cell.X), Vector256.Create(cell.Y), Vector256.Create(cell.Z), Vector256.Create(cell.W));
            before = used & ~((2u << lane) - 1);
            others = before & ~(Vector256.Equals(skewed.CellX, runX) & Vector256.Equals(skewed.CellY, runY) & Vector256.Equals(skewed.CellZ, runZ) & Vector256.Equals(skewed.CellW, runW)).ExtractMostSignificantBits();
        }

        OrBoxRange4D(ref boxRef, boxes, before, Vector256<double>.Count, ref maskLow, ref maskHigh);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SkewAndBoxes4DGrid(
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        Vector256<double> stretchConst,
        Vector256<double> limit,
        out Vector256<double> cellX,
        out Vector256<double> cellY,
        out Vector256<double> cellZ,
        out Vector256<double> cellW,
        out Vector128<uint> boxes,
        out uint taken)
    {
        Vector256<double> stretch = (x + y + z + w) * stretchConst;
        var parts = Vector256.Create((double)Boxes4D);
        var mostPart = Vector128.Create((uint)(Boxes4D - 1));
        const int wordShift = 1;
        const int axisBits = Components2D;
        Vector256<double> xs = x + stretch;
        cellX = Vector256.Floor(xs);
        boxes = Sse2.ShiftLeftLogical(Sse41.Min(Avx.ConvertToVector128Int32WithTruncation((xs - cellX) * parts).AsUInt32(), mostPart), wordShift);
        Vector256<double> ys = y + stretch;
        cellY = Vector256.Floor(ys);
        boxes |= Sse2.ShiftLeftLogical(Sse41.Min(Avx.ConvertToVector128Int32WithTruncation((ys - cellY) * parts).AsUInt32(), mostPart), wordShift + axisBits);
        Vector256<double> zs = z + stretch;
        cellZ = Vector256.Floor(zs);
        boxes |= Sse2.ShiftLeftLogical(Sse41.Min(Avx.ConvertToVector128Int32WithTruncation((zs - cellZ) * parts).AsUInt32(), mostPart), wordShift + (axisBits * Components2D));
        Vector256<double> ws = w + stretch;
        cellW = Vector256.Floor(ws);
        boxes |= Sse2.ShiftLeftLogical(Sse41.Min(Avx.ConvertToVector128Int32WithTruncation((ws - cellW) * parts).AsUInt32(), mostPart), wordShift + (axisBits * Components3D));
        Vector256<double> sum = cellX + cellY + cellZ + cellW + Vector256<double>.Zero;
        taken = (Vector256.LessThan(Vector256.Abs(sum), limit) &
            Vector256.LessThan(Vector256.Abs(cellX), limit) &
            Vector256.LessThan(Vector256.Abs(cellY), limit) &
            Vector256.LessThan(Vector256.Abs(cellZ), limit) &
            Vector256.LessThan(Vector256.Abs(cellW), limit)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew4DGrid(
        Vector256<double> x,
        Vector256<double> y,
        Vector256<double> z,
        Vector256<double> w,
        Vector256<double> stretchConst,
        Vector256<double> limit,
        out GridSkew4D skewed,
        out uint taken)
    {
        Vector256<double> stretch = (x + y + z + w) * stretchConst;
        Vector256<double> xs = x + stretch;
        Vector256<double> ys = y + stretch;
        Vector256<double> zs = z + stretch;
        Vector256<double> ws = w + stretch;
        skewed = default;
        skewed.CellX = Vector256.Floor(xs);
        skewed.CellY = Vector256.Floor(ys);
        skewed.CellZ = Vector256.Floor(zs);
        skewed.CellW = Vector256.Floor(ws);
        Vector256<double> sum = skewed.CellX + skewed.CellY + skewed.CellZ + skewed.CellW + Vector256<double>.Zero;
        skewed.FractionX = xs - skewed.CellX;
        skewed.FractionY = ys - skewed.CellY;
        skewed.FractionZ = zs - skewed.CellZ;
        skewed.FractionW = ws - skewed.CellW;
        taken = (Vector256.LessThan(Vector256.Abs(sum), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellX), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellY), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellZ), limit) &
            Vector256.LessThan(Vector256.Abs(skewed.CellW), limit)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrAllBoxes4D(ref ulong boxRef, Vector128<uint> boxes, ref ulong maskLow, ref ulong maskHigh)
    {
        OrBox4D(ref boxRef, (int)boxes.ToScalar(), ref maskLow, ref maskHigh);
        OrBox4D(ref boxRef, (int)boxes.GetElement(Lane1), ref maskLow, ref maskHigh);
        OrBox4D(ref boxRef, (int)boxes.GetElement(Components2D), ref maskLow, ref maskHigh);
        OrBox4D(ref boxRef, (int)boxes.GetElement(Components3D), ref maskLow, ref maskHigh);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrBox4D(ref ulong boxRef, int boxOffset, ref ulong maskLow, ref ulong maskHigh)
    {
        maskLow |= Unsafe.Add(ref boxRef, boxOffset);
        maskHigh |= Unsafe.Add(ref boxRef, boxOffset + 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrBoxRange4D(ref ulong boxRef, Vector128<uint> boxes, uint before, int endLane, ref ulong maskLow, ref ulong maskHigh)
    {
        uint slice = before & ((1u << endLane) - 1);
        if ((slice & 1u) != 0)
        {
            OrBox4D(ref boxRef, (int)boxes.ToScalar(), ref maskLow, ref maskHigh);
        }

        if ((slice & (1u << Lane1)) != 0)
        {
            OrBox4D(ref boxRef, (int)boxes.GetElement(Lane1), ref maskLow, ref maskHigh);
        }

        if ((slice & (1u << Components2D)) != 0)
        {
            OrBox4D(ref boxRef, (int)boxes.GetElement(Components2D), ref maskLow, ref maskHigh);
        }

        if ((slice & (1u << Components3D)) != 0)
        {
            OrBox4D(ref boxRef, (int)boxes.GetElement(Components3D), ref maskLow, ref maskHigh);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> BoxIndices4D(ref GridSkew4D skewed)
    {
        var parts = Vector256.Create((double)Boxes4D);
        var mostPart = Vector128.Create((uint)(Boxes4D - 1));
        Vector128<uint> boxX = Sse41.Min(Avx.ConvertToVector128Int32WithTruncation(skewed.FractionX * parts).AsUInt32(), mostPart);
        Vector128<uint> boxY = Sse41.Min(Avx.ConvertToVector128Int32WithTruncation(skewed.FractionY * parts).AsUInt32(), mostPart);
        Vector128<uint> boxZ = Sse41.Min(Avx.ConvertToVector128Int32WithTruncation(skewed.FractionZ * parts).AsUInt32(), mostPart);
        Vector128<uint> boxW = Sse41.Min(Avx.ConvertToVector128Int32WithTruncation(skewed.FractionW * parts).AsUInt32(), mostPart);
        // Shift each 2-bit axis coordinate left by one extra bit so the result indexes BoxPoints4D in ulongs (BoxWords4D = 2).
        const int wordShift = 1;
        const int axisBits = Components2D;
        return Sse2.ShiftLeftLogical(boxX, wordShift)
            | Sse2.ShiftLeftLogical(boxY, wordShift + axisBits)
            | Sse2.ShiftLeftLogical(boxZ, wordShift + (axisBits * Components2D))
            | Sse2.ShiftLeftLogical(boxW, wordShift + (axisBits * Components3D));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref Slice4D LookupSlice4D(long seed, ref CellKey4D key, double z, double w, double squish, Span<GridCell4D> cells, Span<Slice4D> slices, out Span<byte> numbers)
    {
        int ix = CellBits(key.X);
        int iy = CellBits(key.Y);
        int iz = CellBits(key.Z);
        int iw = CellBits(key.W);
        int cellSlot = CellSlot4D(ix, iy, iz, iw, GridCells4D - 1);
        ref GridCell4D cell = ref cells[cellSlot];
        if (cell.X != key.X || cell.Y != key.Y || cell.Z != key.Z || cell.W != key.W)
        {
            ref GridCell4D other = ref cells[cellSlot ^ 1];
            if (other.X == key.X && other.Y == key.Y && other.Z == key.Z && other.W == key.W)
            {
                cell = ref other;
            }
            else
            {
                cell = ref double.IsNaN(cell.X) ? ref cell : ref other;
                (cell.X, cell.Y, cell.Z, cell.W) = (key.X, key.Y, key.Z, key.W);
                FillCell4D(seed, ix, iy, iz, iw, cell.Numbers);
            }
        }

        numbers = cell.Numbers;
        long zBits = BitConverter.DoubleToInt64Bits(z);
        long wBits = BitConverter.DoubleToInt64Bits(w);
        int sliceSlot = cellSlot & (SliceCache4D - 1);
        ref Slice4D slice = ref slices[sliceSlot];
        if (slice.CellX != key.X || slice.CellY != key.Y || slice.CellZ != key.Z || slice.CellW != key.W || slice.ZBits != zBits || slice.WBits != wBits)
        {
            ref Slice4D other = ref slices[sliceSlot ^ 1];
            if (other.CellX == key.X && other.CellY == key.Y && other.CellZ == key.Z && other.CellW == key.W && other.ZBits == zBits && other.WBits == wBits)
            {
                return ref other;
            }

            slice = ref double.IsNaN(slice.CellX) || slice.ZBits != zBits || slice.WBits != wBits ? ref slice : ref other;
            FillSlice4D(ref slice, ref key, z, w, zBits, wBits, squish, numbers);
        }

        return ref slice;
    }

    private static void FillSlice4D(ref Slice4D slice, ref CellKey4D key, double z, double w, long zBits, long wBits, double squish, ReadOnlySpan<byte> numbers)
    {
        (slice.CellX, slice.CellY, slice.CellZ, slice.CellW) = (key.X, key.Y, key.Z, key.W);
        slice.ZBits = zBits;
        slice.WBits = wBits;
        double dz0 = z - (key.Z + squish);
        double dw0 = w - (key.W + squish);
        int half = numbers.Length / BoxWords4D;
        slice.ValidMaskLow = FillSliceWord4D(ref slice, 0, half, dz0, dw0, numbers);
        slice.ValidMaskHigh = FillSliceWord4D(ref slice, half, half, dz0, dw0, numbers);
    }

    private static ulong FillSliceWord4D(ref Slice4D slice, int offset, int count, double dz0, double dw0, ReadOnlySpan<byte> numbers)
    {
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants4D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients4D);
        ref double dz2Ref = ref MemoryMarshal.GetReference((Span<double>)slice.Dz2);
        ref double dw2Ref = ref MemoryMarshal.GetReference((Span<double>)slice.Dw2);
        ref double gzDzRef = ref MemoryMarshal.GetReference((Span<double>)slice.GzDz);
        ref double gwDwRef = ref MemoryMarshal.GetReference((Span<double>)slice.GwDw);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        ulong valid = 0;

        for (int bit = 0; bit < count; bit++)
        {
            int point = offset + bit;
            int ci = point * Components4D;
            double dw = dw0 + Unsafe.Add(ref constRef, ci + Components3D);
            double dwSquared = dw * dw;
            if (dwSquared < SupportRadiusSquared)
            {
                double dz = dz0 + Unsafe.Add(ref constRef, ci + Components2D);
                double dzSquared = dz * dz;
                if (SupportRadiusSquared - dzSquared >= dwSquared)
                {
                    valid |= 1UL << bit;
                    Unsafe.Add(ref dz2Ref, point) = dzSquared;
                    Unsafe.Add(ref dw2Ref, point) = dwSquared;
                    int gi = Unsafe.Add(ref numRef, point) * Components4D;
                    Unsafe.Add(ref gzDzRef, point) = Unsafe.Add(ref gradRef, gi + Components2D) * dz;
                    Unsafe.Add(ref gwDwRef, point) = Unsafe.Add(ref gradRef, gi + Components3D) * dw;
                }
            }
        }

        return valid;
    }

    private static void Run4D(
        ref GridLine line,
        double invStep,
        int runStart,
        int runEnd,
        ref CellKey4D key,
        ulong maskLow,
        ulong maskHigh,
        Span<GridCell4D> cells,
        Span<Slice4D> slices,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared4D> prepared,
        Span<double> destination)
    {
        double squish = (key.X + key.Y + key.Z + key.W + 0.0) * SQUISH_4D;
        ref Slice4D slice = ref LookupSlice4D(line.Seed, ref key, line.Z, line.W, squish, cells, slices, out Span<byte> numbers);
        double baseX = key.X + squish;
        double dy0 = line.Y - (key.Y + squish);
        RunBounds(xsBuffer, baseX, runStart, runEnd, out double firstDistance, out double dLo, out double dHi);
        ulong low = maskLow & slice.ValidMaskLow;
        ulong high = maskHigh & slice.ValidMaskHigh;
        int half = numbers.Length / BoxWords4D;

        if (runEnd - runStart <= ShortRunLimit)
        {
            int count = 0;
            CollectShort4D(low, 0, dy0, dLo, dHi, ref slice, numbers, prepared, ref count);
            CollectShort4D(high, half, dy0, dLo, dHi, ref slice, numbers, prepared, ref count);
            Fused4D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], destination);
        }
        else
        {
            RunLong4D(ref line, invStep, runStart, runEnd, low, high, half, dy0, baseX, firstDistance, dLo, dHi, ref slice, numbers, xsBuffer, prepared, destination);
        }
    }

    private static void CollectShort4D(ulong mask, int offset, double dy0, double dLo, double dHi, ref Slice4D slice, ReadOnlySpan<byte> numbers, Span<Prepared4D> prepared, ref int count)
    {
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants4D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients4D);
        ref double dz2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.Dz2);
        ref double dw2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.Dw2);
        ref double gzDzRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.GzDz);
        ref double gwDwRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.GwDw);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        ref Prepared4D prepRef = ref MemoryMarshal.GetReference(prepared);

        while (mask != 0)
        {
            int point = offset + BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int ci = point * Components4D;
            double cx = Unsafe.Add(ref constRef, ci);
            double dy = dy0 + Unsafe.Add(ref constRef, ci + 1);
            double dySquared = dy * dy;
            double dzSquared = Unsafe.Add(ref dz2Ref, point);
            double dwSquared = Unsafe.Add(ref dw2Ref, point);
            double left = SupportRadiusSquared - dySquared - dzSquared - dwSquared;
            if (left > 0.0 && ReachesRun(cx, left, dLo, dHi))
            {
                int gi = Unsafe.Add(ref numRef, point) * Components4D;
                Unsafe.Add(ref prepRef, count) = new Prepared4D(
                    cx,
                    dySquared,
                    dzSquared,
                    dwSquared,
                    Unsafe.Add(ref gradRef, gi),
                    Unsafe.Add(ref gradRef, gi + 1) * dy,
                    Unsafe.Add(ref gzDzRef, point),
                    Unsafe.Add(ref gwDwRef, point));
                count++;
            }
        }
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunLong4D(
        ref GridLine line,
        double invStep,
        int runStart,
        int runEnd,
        ulong low,
        ulong high,
        int half,
        double dy0,
        double baseX,
        double firstDistance,
        double dLo,
        double dHi,
        ref Slice4D slice,
        ReadOnlySpan<byte> numbers,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared4D> prepared,
        Span<double> destination)
    {
        Span<int> froms = stackalloc int[RowPoints4D];
        Span<int> tos = stackalloc int[RowPoints4D];
        Span<Prepared4D> active = stackalloc Prepared4D[RowPoints4D];
        int length = runEnd - runStart;
        int align = Avx2.IsSupported ? Vector256<double>.Count * 2 : Vector128<double>.Count * 2;
        int count = 0;
        bool hasPartial = false;

        CollectLong4D(low, 0, dy0, firstDistance, dLo, dHi, line.StepX, invStep, runStart, length, align, ref slice, numbers, prepared, froms, tos, ref count, ref hasPartial);
        CollectLong4D(high, half, dy0, firstDistance, dLo, dHi, line.StepX, invStep, runStart, length, align, ref slice, numbers, prepared, froms, tos, ref count, ref hasPartial);
        if (!hasPartial)
        {
            Fused4D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], destination);
            return;
        }

        Segments4D(ref line, xsBuffer, baseX, runStart, runEnd, prepared[..count], froms[..count], tos[..count], active, destination);
    }

    private static void CollectLong4D(
        ulong mask,
        int offset,
        double dy0,
        double firstDistance,
        double dLo,
        double dHi,
        double stepX,
        double invStep,
        int runStart,
        int length,
        int align,
        ref Slice4D slice,
        ReadOnlySpan<byte> numbers,
        Span<Prepared4D> prepared,
        Span<int> froms,
        Span<int> tos,
        ref int count,
        ref bool hasPartial)
    {
        ref double constRef = ref MemoryMarshal.GetReference(RowConstants4D);
        ref double gradRef = ref MemoryMarshal.GetReference(Gradients4D);
        ref double dz2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.Dz2);
        ref double dw2Ref = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.Dw2);
        ref double gzDzRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.GzDz);
        ref double gwDwRef = ref MemoryMarshal.GetReference((ReadOnlySpan<double>)slice.GwDw);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        ref Prepared4D prepRef = ref MemoryMarshal.GetReference(prepared);
        ref int fromRef = ref MemoryMarshal.GetReference(froms);
        ref int toRef = ref MemoryMarshal.GetReference(tos);

        while (mask != 0)
        {
            int point = offset + BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int ci = point * Components4D;
            double cx = Unsafe.Add(ref constRef, ci);
            double dy = dy0 + Unsafe.Add(ref constRef, ci + 1);
            double dySquared = dy * dy;
            double dzSquared = Unsafe.Add(ref dz2Ref, point);
            double dwSquared = Unsafe.Add(ref dw2Ref, point);
            double left = SupportRadiusSquared - dySquared - dzSquared - dwSquared;
            if (left > 0.0 && TryRunWindow(cx, left, firstDistance, dLo, dHi, stepX, invStep, length, align, out int from, out int to, ref hasPartial))
            {
                int gi = Unsafe.Add(ref numRef, point) * Components4D;
                Unsafe.Add(ref prepRef, count) = new Prepared4D(
                    cx,
                    dySquared,
                    dzSquared,
                    dwSquared,
                    Unsafe.Add(ref gradRef, gi),
                    Unsafe.Add(ref gradRef, gi + 1) * dy,
                    Unsafe.Add(ref gzDzRef, point),
                    Unsafe.Add(ref gwDwRef, point));
                Unsafe.Add(ref fromRef, count) = runStart + from;
                Unsafe.Add(ref toRef, count) = runStart + to;
                count++;
            }
        }
    }

    private static void Segments4D(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int runStart,
        int runEnd,
        ReadOnlySpan<Prepared4D> prepared,
        ReadOnlySpan<int> froms,
        ReadOnlySpan<int> tos,
        Span<Prepared4D> active,
        Span<double> destination)
    {
        ref Prepared4D prepRef = ref MemoryMarshal.GetReference(prepared);
        ref int fromRef = ref MemoryMarshal.GetReference(froms);
        ref int toRef = ref MemoryMarshal.GetReference(tos);
        ref Prepared4D activeRef = ref MemoryMarshal.GetReference(active);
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

            Fused4D(ref line, xsBuffer, baseX, segStart, segEnd, active[..activeCount], destination);
            segStart = segEnd;
        }
    }

    private static bool Runs4D128(
        ref GridLine line,
        double invStep,
        Span<double> destination,
        Span<GridCell4D> cells,
        Span<Slice4D> slices,
        ReadOnlySpan<double> xsBuffer,
        Span<Prepared4D> prepared)
    {
        int width = Vector128<double>.Count;
        uint all = (1u << width) - 1;
        var runX = Vector128.Create(double.NaN);
        (Vector128<double> runY, Vector128<double> runZ, Vector128<double> runW) = (runX, runX, runX);
        var cell = default(CellKey4D);
        (ulong maskLow, ulong maskHigh) = (0UL, 0UL);
        int runStart = 0;
        ref ulong boxRef = ref MemoryMarshal.GetReference(BoxPoints4D);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);

        for (int at = 0; at < destination.Length; at += width)
        {
            var xs = Vector128.LoadUnsafe(ref xsRef, (nuint)at);
            Skew4D128(xs, ref line, out Skewed128 skewed, out uint taken);
            uint used = destination.Length - at >= width ? all : (1u << (destination.Length - at)) - 1;

            // UGG override: UGG3102
            // Why: A false answer makes the caller evaluate the chunk with the fallback path, which gives or refuses each.
            if ((taken & used) != used)
            {
                return false;
            }

            Vector128<ulong> boxes = BoxIndices4D128(ref skewed);
            uint others = used & ~(Vector128.Equals(skewed.CellX, runX) & Vector128.Equals(skewed.CellY, runY) & Vector128.Equals(skewed.CellZ, runZ) & Vector128.Equals(skewed.CellW, runW)).ExtractMostSignificantBits();
            uint before = used;
            while (others != 0)
            {
                int lane = BitOperations.TrailingZeroCount(others);
                OrBoxRange4D128(ref boxRef, boxes, before, lane, ref maskLow, ref maskHigh);
                if (at + lane > runStart)
                {
                    Run4D(ref line, invStep, runStart, at + lane, ref cell, maskLow, maskHigh, cells, slices, xsBuffer, prepared, destination);
                }

                runStart = at + lane;
                int box = (int)Extract(boxes, lane) * BoxWords4D;
                (maskLow, maskHigh) = (Unsafe.Add(ref boxRef, box), Unsafe.Add(ref boxRef, box + 1));
                cell = new CellKey4D { X = Extract(skewed.CellX, lane), Y = Extract(skewed.CellY, lane), Z = Extract(skewed.CellZ, lane), W = Extract(skewed.CellW, lane) };
                (runX, runY, runZ, runW) = (Vector128.Create(cell.X), Vector128.Create(cell.Y), Vector128.Create(cell.Z), Vector128.Create(cell.W));
                before = used & ~((2u << lane) - 1);
                others = before & ~(Vector128.Equals(skewed.CellX, runX) & Vector128.Equals(skewed.CellY, runY) & Vector128.Equals(skewed.CellZ, runZ) & Vector128.Equals(skewed.CellW, runW)).ExtractMostSignificantBits();
            }

            OrBoxRange4D128(ref boxRef, boxes, before, width, ref maskLow, ref maskHigh);
        }

        Run4D(ref line, invStep, runStart, destination.Length, ref cell, maskLow, maskHigh, cells, slices, xsBuffer, prepared, destination);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Skew4D128(Vector128<double> x, ref GridLine line, out Skewed128 skewed, out uint taken)
    {
        var y = Vector128.Create(line.Y);
        var z = Vector128.Create(line.Z);
        var w = Vector128.Create(line.W);
        Vector128<double> stretch = (x + y + z + w) * Vector128.Create(STRETCH_4D);
        Vector128<double> xs = x + stretch;
        Vector128<double> ys = y + stretch;
        Vector128<double> zs = z + stretch;
        Vector128<double> ws = w + stretch;
        skewed = default;
        skewed.CellX = Vector128.Floor(xs);
        skewed.CellY = Vector128.Floor(ys);
        skewed.CellZ = Vector128.Floor(zs);
        skewed.CellW = Vector128.Floor(ws);
        Vector128<double> sum = skewed.CellX + skewed.CellY + skewed.CellZ + skewed.CellW + Vector128<double>.Zero;
        skewed.FractionX = xs - skewed.CellX;
        skewed.FractionY = ys - skewed.CellY;
        skewed.FractionZ = zs - skewed.CellZ;
        skewed.FractionW = ws - skewed.CellW;
        var limit = Vector128.Create(LaneLimit);
        taken = (Vector128.LessThan(Vector128.Abs(sum), limit) &
            Vector128.LessThan(Vector128.Abs(skewed.CellX), limit) &
            Vector128.LessThan(Vector128.Abs(skewed.CellY), limit) &
            Vector128.LessThan(Vector128.Abs(skewed.CellZ), limit) &
            Vector128.LessThan(Vector128.Abs(skewed.CellW), limit)).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> BoxIndices4D128(ref Skewed128 skewed)
    {
        var parts = Vector128.Create((double)Boxes4D);
        var mostPart = Vector128.Create(Boxes4D - 1.0);
        var boxX = Vector128.MinNative(Vector128.Floor(skewed.FractionX * parts), mostPart);
        var boxY = Vector128.MinNative(Vector128.Floor(skewed.FractionY * parts), mostPart);
        var boxZ = Vector128.MinNative(Vector128.Floor(skewed.FractionZ * parts), mostPart);
        var boxW = Vector128.MinNative(Vector128.Floor(skewed.FractionW * parts), mostPart);
        return Bits128(boxX + (parts * (boxY + (parts * (boxZ + (parts * boxW)))))) & Vector128.Create((ulong)uint.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void OrBoxRange4D128(ref ulong boxRef, Vector128<ulong> boxes, uint before, int endLane, ref ulong maskLow, ref ulong maskHigh)
    {
        uint slice = before & ((1u << endLane) - 1);
        if ((slice & 1u) != 0)
        {
            OrBox4D(ref boxRef, (int)boxes.ToScalar() * BoxWords4D, ref maskLow, ref maskHigh);
        }

        if ((slice & (1u << 1)) != 0)
        {
            OrBox4D(ref boxRef, (int)boxes.GetElement(1) * BoxWords4D, ref maskLow, ref maskHigh);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused4D(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared4D> active,
        Span<double> destination)
    {
        if (Avx2.IsSupported)
        {
            Fused4D256(ref line, xsBuffer, baseX, segStart, segEnd, active, destination);
        }
        else
        {
            Fused4D128(ref line, xsBuffer, baseX, segStart, segEnd, active, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused4D256(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared4D> active,
        Span<double> destination)
    {
        int width = Vector256<double>.Count;
        int pairWidth = width * 2;
        var two = Vector256.Create(SupportRadiusSquared);
        var norm = Vector256.Create(NORM_4D);
        Vector256<double> zero = Vector256<double>.Zero;
        var fromX = Vector256.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref Prepared4D p = ref MemoryMarshal.GetReference(active);
        int count = active.Length;
        int at = segStart;

        for (; at <= segEnd - pairWidth; at += pairWidth)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> dB = Vector256.LoadUnsafe(ref xsRef, (nuint)(at + width)) - fromX;
            SumPair4D(dA, dB, two, zero, ref p, count, out Vector256<double> s, out Vector256<double> t);
            StorePairClamped(ref line, at, s, t, norm, zero, ref destRef, destination);
        }

        if (at <= segEnd - width)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreVectorClamped(ref line, at, SumSingle4D(dA, two, zero, ref p, count), norm, zero, ref destRef, destination);
            at += width;
        }

        if (at < segEnd)
        {
            Vector256<double> dA = Vector256.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector256<double> s = SumSingle4D(dA, two, zero, ref p, count);
            StoreTailClamped(ref line, at, segEnd - at, s, norm, zero, ref destRef, destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SumPair4D(Vector256<double> dA, Vector256<double> dB, Vector256<double> two, Vector256<double> zero, ref Prepared4D p, int count, out Vector256<double> s, out Vector256<double> t)
    {
        s = zero;
        t = zero;
        int batch = Vector256<double>.Count;
        int i = 0;
        for (; i <= count - batch; i += batch)
        {
            PairTerm4D(dA, dB, in Unsafe.Add(ref p, i), two, zero, ref s, ref t);
            PairTerm4D(dA, dB, in Unsafe.Add(ref p, i + 1), two, zero, ref s, ref t);
            PairTerm4D(dA, dB, in Unsafe.Add(ref p, i + 2), two, zero, ref s, ref t);
            PairTerm4D(dA, dB, in Unsafe.Add(ref p, i + 3), two, zero, ref s, ref t);
        }

        for (; i < count; i++)
        {
            PairTerm4D(dA, dB, in Unsafe.Add(ref p, i), two, zero, ref s, ref t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> SumSingle4D(Vector256<double> dA, Vector256<double> two, Vector256<double> zero, ref Prepared4D p, int count)
    {
        Vector256<double> s = zero;
        int batch = Vector256<double>.Count;
        int i = 0;
        for (; i <= count - batch; i += batch)
        {
            SingleTerm4D(dA, in Unsafe.Add(ref p, i), two, zero, ref s);
            SingleTerm4D(dA, in Unsafe.Add(ref p, i + 1), two, zero, ref s);
            SingleTerm4D(dA, in Unsafe.Add(ref p, i + 2), two, zero, ref s);
            SingleTerm4D(dA, in Unsafe.Add(ref p, i + 3), two, zero, ref s);
        }

        for (; i < count; i++)
        {
            SingleTerm4D(dA, in Unsafe.Add(ref p, i), two, zero, ref s);
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SingleTerm4D(Vector256<double> dA, in Prepared4D p, Vector256<double> two, Vector256<double> zero, ref Vector256<double> s)
    {
        Vector256<double> dx = dA + Vector256.Create(p.ConstantX);
        var attn = Vector256.MaxNative(two - (dx * dx) - Vector256.Create(p.SquaredY) - Vector256.Create(p.SquaredZ) - Vector256.Create(p.SquaredW), zero);
        attn *= attn;
        attn *= attn;
        s += attn * ((Vector256.Create(p.GradientX) * dx) + Vector256.Create(p.PartY) + Vector256.Create(p.PartZ) + Vector256.Create(p.PartW));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairTerm4D(
        Vector256<double> dA,
        Vector256<double> dB,
        in Prepared4D p,
        Vector256<double> two,
        Vector256<double> zero,
        ref Vector256<double> s,
        ref Vector256<double> t)
    {
        var cx = Vector256.Create(p.ConstantX);
        Vector256<double> dxA = dA + cx;
        Vector256<double> dxB = dB + cx;
        Vector256<double> a = two - (dxA * dxA);
        Vector256<double> b = two - (dxB * dxB);
        var dy2 = Vector256.Create(p.SquaredY);
        a -= dy2;
        b -= dy2;
        var dz2 = Vector256.Create(p.SquaredZ);
        a -= dz2;
        b -= dz2;
        var dw2 = Vector256.Create(p.SquaredW);
        a = Vector256.MaxNative(a - dw2, zero);
        b = Vector256.MaxNative(b - dw2, zero);
        a *= a;
        b *= b;
        a *= a;
        b *= b;
        var gx = Vector256.Create(p.GradientX);
        Vector256<double> dotA = gx * dxA;
        Vector256<double> dotB = gx * dxB;
        var gy = Vector256.Create(p.PartY);
        dotA += gy;
        dotB += gy;
        var gz = Vector256.Create(p.PartZ);
        dotA += gz;
        dotB += gz;
        var gw = Vector256.Create(p.PartW);
        s += a * (dotA + gw);
        t += b * (dotB + gw);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fused4D128(
        ref GridLine line,
        ReadOnlySpan<double> xsBuffer,
        double baseX,
        int segStart,
        int segEnd,
        ReadOnlySpan<Prepared4D> active,
        Span<double> destination)
    {
        int width = Vector128<double>.Count;
        int pairWidth = width * 2;
        var two = Vector128.Create(SupportRadiusSquared);
        var fromX = Vector128.Create(baseX);
        ref double xsRef = ref MemoryMarshal.GetReference(xsBuffer);
        ref double destRef = ref MemoryMarshal.GetReference(destination);
        ref Prepared4D p = ref MemoryMarshal.GetReference(active);
        int count = active.Length;
        int at = segStart;

        for (; at <= segEnd - pairWidth; at += pairWidth)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            Vector128<double> dB = Vector128.LoadUnsafe(ref xsRef, (nuint)(at + width)) - fromX;
            SumPair4D128(dA, dB, two, ref p, count, out Vector128<double> s, out Vector128<double> t);
            StorePair128(ref line, at, s, t, ref destRef, destination);
        }

        if (at <= segEnd - width)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreVector128(ref line, at, SumSingle4D128(dA, two, ref p, count), ref destRef, destination);
            at += width;
        }

        if (at < segEnd)
        {
            Vector128<double> dA = Vector128.LoadUnsafe(ref xsRef, (nuint)at) - fromX;
            StoreFallback128(ref line, at, segEnd - at, SumSingle4D128(dA, two, ref p, count), destination);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SumPair4D128(Vector128<double> dA, Vector128<double> dB, Vector128<double> two, ref Prepared4D p, int count, out Vector128<double> s, out Vector128<double> t)
    {
        s = Vector128<double>.Zero;
        t = s;
        for (int i = 0; i < count; i++)
        {
            PairTerm4D128(dA, dB, in Unsafe.Add(ref p, i), two, ref s, ref t);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> SumSingle4D128(Vector128<double> dA, Vector128<double> two, ref Prepared4D p, int count)
    {
        Vector128<double> s = Vector128<double>.Zero;
        for (int i = 0; i < count; i++)
        {
            ref readonly Prepared4D item = ref Unsafe.Add(ref p, i);
            Vector128<double> dx = dA + Vector128.Create(item.ConstantX);
            var attn = Vector128.MaxNative(two - (dx * dx) - Vector128.Create(item.SquaredY) - Vector128.Create(item.SquaredZ) - Vector128.Create(item.SquaredW), Vector128<double>.Zero);
            attn *= attn;
            s += attn * attn * ((Vector128.Create(item.GradientX) * dx) + Vector128.Create(item.PartY) + Vector128.Create(item.PartZ) + Vector128.Create(item.PartW));
        }

        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PairTerm4D128(Vector128<double> dA, Vector128<double> dB, in Prepared4D p, Vector128<double> two, ref Vector128<double> s, ref Vector128<double> t)
    {
        var cx = Vector128.Create(p.ConstantX);
        Vector128<double> dxA = dA + cx;
        Vector128<double> dxB = dB + cx;
        Vector128<double> a = two - (dxA * dxA);
        Vector128<double> b = two - (dxB * dxB);
        var dy2 = Vector128.Create(p.SquaredY);
        a -= dy2;
        b -= dy2;
        var dz2 = Vector128.Create(p.SquaredZ);
        a -= dz2;
        b -= dz2;
        var dw2 = Vector128.Create(p.SquaredW);
        a = Vector128.MaxNative(a - dw2, Vector128<double>.Zero);
        b = Vector128.MaxNative(b - dw2, Vector128<double>.Zero);
        a *= a;
        b *= b;
        a *= a;
        b *= b;
        var gx = Vector128.Create(p.GradientX);
        Vector128<double> dotA = gx * dxA;
        Vector128<double> dotB = gx * dxB;
        var gy = Vector128.Create(p.PartY);
        dotA += gy;
        dotB += gy;
        var gz = Vector128.Create(p.PartZ);
        dotA += gz;
        dotB += gz;
        var gw = Vector128.Create(p.PartW);
        s += a * (dotA + gw);
        t += b * (dotB + gw);
    }

    private static void FillCell4D(long seed, int cellX, int cellY, int cellZ, int cellW, Span<byte> numbers)
    {
        ref int offsetRef = ref MemoryMarshal.GetReference(RowOffsets4D);
        ref byte numRef = ref MemoryMarshal.GetReference(numbers);
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * 2];
        Span<ulong> words = stackalloc ulong[width];
        int sharedX = int.MaxValue;
        int sharedY = int.MaxValue;
        int sharedZ = int.MaxValue;
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < RowPoints4D; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                int ci = (group + lane) * Components4D;
                int offsetX = Unsafe.Add(ref offsetRef, ci);
                int offsetY = Unsafe.Add(ref offsetRef, ci + 1);
                int offsetZ = Unsafe.Add(ref offsetRef, ci + Components2D);
                if (offsetX != sharedX || offsetY != sharedY || offsetZ != sharedZ)
                {
                    sharedX = offsetX;
                    sharedY = offsetY;
                    sharedZ = offsetZ;
                    FirstRound(unchecked((uint)(cellX + offsetX)), out a0, out b0);
                    Round(ref a0, ref b0, unchecked((uint)(cellY + offsetY)));
                    Round(ref a0, ref b0, unchecked((uint)(cellZ + offsetZ)));
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((uint)(cellW + Unsafe.Add(ref offsetRef, ci + Components3D)));
            }

            var a = Vector256.Create<ulong>(states[..width]);
            var b = Vector256.Create<ulong>(states[width..]);
            Mix(ref a, ref b, Vector256.Create<ulong>(words));
            Vector256<ulong> number = (Mixed(a, b, seed) >>> 26) & Vector256.Create(63UL);
            Unsafe.Add(ref numRef, group) = (byte)number.ToScalar();
            Unsafe.Add(ref numRef, group + 1) = (byte)number.GetElement(1);
            Unsafe.Add(ref numRef, group + Components2D) = (byte)number.GetElement(Components2D);
            Unsafe.Add(ref numRef, group + Components3D) = (byte)number.GetElement(Components3D);
        }
    }

    private static void Learn4D(long seed, ref GridCell cell, ReadOnlySpan<int> points, Span<byte> numbers)
    {
        // Hashes the lattice points, four at a time, and puts their numbers into the cell's. The points come in ascending
        // order, so those that share all but the last coordinate follow one another: their first rounds are done once.
        ReadOnlySpan<int> offsets = RowOffsets4D;
        ReadOnlySpan<byte> places = RowPlaces4D;
        int width = Vector256<ulong>.Count;
        Span<ulong> states = stackalloc ulong[width * 2];
        Span<ulong> words = stackalloc ulong[width];
        uint count = (uint)Gradients4D.Length / Components4D;
        ReadOnlySpan<int> shared = [];
        uint a0 = 0;
        uint b0 = 0;

        for (int group = 0; group < points.Length; group += width)
        {
            for (int lane = 0; lane < width; lane++)
            {
                // A short last group repeats its first point, which then gets the same number twice.
                int point = points[group + lane < points.Length ? group + lane : group];
                ReadOnlySpan<int> offset = offsets.Slice(point * Components4D, Components4D);
                if (!offset[..^1].SequenceEqual(shared))
                {
                    shared = offset[..^1];
                    FirstRound(unchecked((uint)((int)cell.X + offset[0])), out a0, out b0);
                    Round(ref a0, ref b0, unchecked((uint)((int)cell.Y + offset[1])));
                    Round(ref a0, ref b0, unchecked((uint)((int)cell.Z + offset[2])));
                }

                states[lane] = a0;
                states[width + lane] = b0;
                words[lane] = unchecked((ulong)((long)cell.W + offset[3]));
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

    /// <summary>Four-entry SIMD MRU index over the 4D stack cell hash cache.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct CellMru4D
    {
        public Vector256<double> X;
        public Vector256<double> Y;
        public Vector256<double> Z;
        public Vector256<double> W;
        public uint Slots;
        public int Next;
    }

    /// <summary>The coordinates of a 4D lattice cell.</summary>
    [StructLayout(LayoutKind.Auto)]
    private struct CellKey4D
    {
        public double X;
        public double Y;
        public double Z;
        public double W;
    }

    /// <summary>A 4D lattice point's x-independent terms for one run.</summary>
    /// <param name="constantX">The x offset constant.</param>
    /// <param name="squaredY">The squared y distance.</param>
    /// <param name="squaredZ">The squared z distance.</param>
    /// <param name="squaredW">The squared w distance.</param>
    /// <param name="gradientX">The x gradient component.</param>
    /// <param name="partY">The y gradient times dy.</param>
    /// <param name="partZ">The z gradient times dz.</param>
    /// <param name="partW">The w gradient times dw.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly struct Prepared4D(
        double constantX,
        double squaredY,
        double squaredZ,
        double squaredW,
        double gradientX,
        double partY,
        double partZ,
        double partW)
    {
        public readonly double ConstantX = constantX;
        public readonly double SquaredY = squaredY;
        public readonly double SquaredZ = squaredZ;
        public readonly double SquaredW = squaredW;
        public readonly double GradientX = gradientX;
        public readonly double PartY = partY;
        public readonly double PartZ = partZ;
        public readonly double PartW = partW;
    }
}
