using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Supprocom.OpenSimplexNoise;

public sealed partial class OpenSimplexNoise
{
    // Four 64-bit numbers side by side, which the hash and the gradients work on. With AVX2 they are one 256-bit vector;
    // without it, two 128-bit ones, because the runtime takes most operations on 256 bits apart in software there.

    private interface ILanes<TSelf>
        where TSelf : struct, ILanes<TSelf>
    {
        static abstract unsafe TSelf Load(ulong* numbers);

        static abstract TSelf Create(ulong number);

        /// <summary>Four offsets, sign-extended.</summary>
        /// <param name="offsets">The first of them.</param>
        static abstract unsafe TSelf OffsetsAt(sbyte* offsets);

        static abstract TSelf operator +(TSelf left, TSelf right);

        static abstract TSelf operator ^(TSelf left, TSelf right);

        static abstract TSelf operator &(TSelf left, TSelf right);

        static abstract TSelf operator <<(TSelf value, int bits);

        static abstract TSelf operator >>>(TSelf value, int bits);

        /// <summary>The bits of left that right doesn't have.</summary>
        /// <param name="left">The first vector.</param>
        /// <param name="right">The second vector.</param>
        static abstract TSelf AndNot(TSelf left, TSelf right);

        /// <summary>All bits of a 64-bit lane in which the two are equal.</summary>
        /// <param name="left">The first vector.</param>
        /// <param name="right">The second vector.</param>
        static abstract TSelf Equal(TSelf left, TSelf right);

        /// <summary>All bits of a 32-bit part in which left is the larger, both taken as signed.</summary>
        /// <param name="left">The first vector.</param>
        /// <param name="right">The second vector.</param>
        static abstract TSelf GreaterParts(TSelf left, TSelf right);

        /// <summary>The 64-bit product of the low 32-bit halves of each pair of lanes.</summary>
        /// <param name="left">The first vector.</param>
        /// <param name="right">The second vector.</param>
        static abstract TSelf Product(TSelf left, TSelf right);

        unsafe void Store(ulong* destination);

        /// <summary>The same bits as doubles.</summary>
        Vector256<double> ToDoubles();
    }

    /// <summary>The four lanes in one vector. Used where there is AVX2.</summary>
    /// <param name="all">The lanes.</param>
    private readonly struct Whole(Vector256<ulong> all) : ILanes<Whole>
    {
        private readonly Vector256<ulong> all = all;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe Whole Load(ulong* numbers)
        {
            return new Whole(Vector256.Load(numbers));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Whole Create(ulong number)
        {
            return new Whole(Vector256.Create(number));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe Whole OffsetsAt(sbyte* offsets)
        {
            return new Whole(Avx2.ConvertToVector256Int64(offsets).AsUInt64());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Whole operator +(Whole left, Whole right)
        {
            return new Whole(left.all + right.all);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Whole operator ^(Whole left, Whole right)
        {
            return new Whole(left.all ^ right.all);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Whole operator &(Whole left, Whole right)
        {
            return new Whole(left.all & right.all);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Whole operator <<(Whole value, int bits)
        {
            return new Whole(value.all << bits);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Whole operator >>>(Whole value, int bits)
        {
            return new Whole(value.all >>> bits);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Whole AndNot(Whole left, Whole right)
        {
            return new Whole(Vector256.AndNot(left.all, right.all));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Whole Equal(Whole left, Whole right)
        {
            return new Whole(Vector256.Equals(left.all, right.all));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Whole GreaterParts(Whole left, Whole right)
        {
            return new Whole(Vector256.GreaterThan(left.all.AsInt32(), right.all.AsInt32()).AsUInt64());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Whole Product(Whole left, Whole right)
        {
            return new Whole(Avx2.Multiply(left.all.AsUInt32(), right.all.AsUInt32()));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe void Store(ulong* destination)
        {
            all.Store(destination);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<double> ToDoubles()
        {
            return all.AsDouble();
        }
    }

    /// <summary>The four lanes in two vectors of two. Used where there is no AVX2, with vector instructions or without.</summary>
    /// <param name="low">The first two lanes.</param>
    /// <param name="high">The last two lanes.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly struct Halves(Vector128<ulong> low, Vector128<ulong> high) : ILanes<Halves>
    {
        private readonly Vector128<ulong> low = low;
        private readonly Vector128<ulong> high = high;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe Halves Load(ulong* numbers)
        {
            return new Halves(Vector128.Load(numbers), Vector128.Load(numbers + Vector128<ulong>.Count));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Halves Create(ulong number)
        {
            return new Halves(Vector128.Create(number), Vector128.Create(number));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe Halves OffsetsAt(sbyte* offsets)
        {
            return Sse41.IsSupported
                ? new Halves(
                    Sse41.ConvertToVector128Int64(offsets).AsUInt64(),
                    Sse41.ConvertToVector128Int64(offsets + Vector128<ulong>.Count).AsUInt64())
                : new Halves(
                    Vector128.Create(offsets[0], offsets[1]).AsUInt64(),
                    Vector128.Create(offsets[2], offsets[3]).AsUInt64());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Halves operator +(Halves left, Halves right)
        {
            return new Halves(left.low + right.low, left.high + right.high);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Halves operator ^(Halves left, Halves right)
        {
            return new Halves(left.low ^ right.low, left.high ^ right.high);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Halves operator &(Halves left, Halves right)
        {
            return new Halves(left.low & right.low, left.high & right.high);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Halves operator <<(Halves value, int bits)
        {
            return new Halves(value.low << bits, value.high << bits);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Halves operator >>>(Halves value, int bits)
        {
            return new Halves(value.low >>> bits, value.high >>> bits);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Halves AndNot(Halves left, Halves right)
        {
            return new Halves(Vector128.AndNot(left.low, right.low), Vector128.AndNot(left.high, right.high));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Halves Equal(Halves left, Halves right)
        {
            return new Halves(Vector128.Equals(left.low, right.low), Vector128.Equals(left.high, right.high));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Halves GreaterParts(Halves left, Halves right)
        {
            return new Halves(
                Vector128.GreaterThan(left.low.AsInt32(), right.low.AsInt32()).AsUInt64(),
                Vector128.GreaterThan(left.high.AsInt32(), right.high.AsInt32()).AsUInt64());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Halves Product(Halves left, Halves right)
        {
            return new Halves(Product(left.low, right.low), Product(left.high, right.high));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe void Store(ulong* destination)
        {
            low.Store(destination);
            high.Store(destination + Vector128<ulong>.Count);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<double> ToDoubles()
        {
            return Vector256.Create(low.AsDouble(), high.AsDouble());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector128<ulong> Product(Vector128<ulong> a, Vector128<ulong> b)
        {
            // The portable vectors have only the much slower full product of two 64-bit numbers.
            if (Sse2.IsSupported)
            {
                return Sse2.Multiply(a.AsUInt32(), b.AsUInt32());
            }

            if (AdvSimd.IsSupported)
            {
                return AdvSimd.MultiplyWideningLower(AdvSimd.ExtractNarrowingLower(a), AdvSimd.ExtractNarrowingLower(b));
            }

            var lowHalf = Vector128.Create((ulong)uint.MaxValue);
            return (a & lowHalf) * (b & lowHalf);
        }
    }
}
