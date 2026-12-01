// The members of System.Decimal that the framework's IL served for BFloat16 and Decimal32/64/128 calls and the reference pack doesn't
// declare (#405): decimal.IsNegative (public generic-math surface csharpc lacked), the parts High/Low/Mid and DecDivMod1E9 that
// Number.DecimalToNumber reads, and VarBFloat16FromDec and VarHalfFromDec (#410).
//
// decimal -> BFloat16, correctly rounded: the CoreLib-internal decimal.VarBFloat16FromDec that the framework's BFloat16 IL calls for its
// explicit conversion from decimal. CoreLib's own version lives in decimal's private DecCalc, which a slice cannot carry; this is
// the same contract: round the exact value mantissa / 10^scale once, to nearest with ties to even. Going through double would round twice
// (decimal -> 53 bits -> 8 bits), which is wrong when the 53-bit rounding lands exactly on a BFloat16 tie: (BFloat16)(decimal)(2^90 +
// 2^82 + 1) is 2^90 + 2^83, while the double 2^90 + 2^82 then ties down to 2^90.
#nullable disable
using System;
using System.Numerics;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Decimal")]
    internal static class DecimalContractMembers
    {
        public static bool IsNegative(decimal value) => CoreIntrinsics.DecimalFlags(value) < 0;

        [ShadowInstance] public static uint get_High(decimal value) => CoreIntrinsics.DecimalHi(value);
        [ShadowInstance] public static uint get_Low(decimal value) => (uint)CoreIntrinsics.DecimalLo(value);
        [ShadowInstance] public static uint get_Mid(decimal value) => (uint)(CoreIntrinsics.DecimalLo(value) >> 32);

        /// <summary>Divides the 96-bit mantissa by 10^9 in place and returns the remainder; the sign and the scale stay (DecCalc.DecDivMod1E9).</summary>
        public static uint DecDivMod1E9(ref decimal value)
        {
            const uint TenToPowerNine = 1_000_000_000;
            int flags = CoreIntrinsics.DecimalFlags(value);
            ulong lo64 = CoreIntrinsics.DecimalLo(value);
            uint hi = CoreIntrinsics.DecimalHi(value), mid = (uint)(lo64 >> 32), lo = (uint)lo64;
            ulong high64 = ((ulong)hi << 32) + mid;
            ulong div64 = high64 / TenToPowerNine;
            ulong num = ((high64 - (uint)div64 * TenToPowerNine) << 32) + lo;
            uint div = (uint)(num / TenToPowerNine);
            value = new decimal((int)div, (int)(uint)div64, (int)(uint)(div64 >> 32), flags < 0, (byte)((flags >> 16) & 0xFF));
            return (uint)num - div * TenToPowerNine;
        }

        public static BFloat16 VarBFloat16FromDec(in decimal value) =>
            // Every decimal's magnitude (1e-28 .. 7.9e28) is a normal BFloat16 (2^-126 .. 3.4e38). A float with the same top 16 bits
            // converts to BFloat16 exactly (its low 16 bits are zero).
            (BFloat16)BitConverter.Int32BitsToSingle((int)(RoundToBinary(value, 8, 8) << 16));

        // decimal -> Half, the same contract (decimal.VarHalfFromDec): rounded once, to nearest with ties to even, below 2^-14 to a subnormal
        // (a multiple of 2^-24), and from 65520 up to infinity.
        public static Half VarHalfFromDec(in decimal value) => BitConverter.UInt16BitsToHalf((ushort)RoundToBinary(value, 11, 5));

        /// <summary>
        /// The IEEE 754 binary encoding (sign, biased exponent, fraction) of a decimal rounded once to <paramref name="precision"/> significant bits
        /// (the implicit bit included) and <paramref name="exponentBits"/> of biased exponent: subnormal below the smallest normal exponent,
        /// infinity above the largest.
        /// </summary>
        private static uint RoundToBinary(in decimal value, int precision, int exponentBits)
        {
            int maxExponent = (1 << exponentBits - 1) - 1, minExponent = 1 - maxExponent;
            int flags = CoreIntrinsics.DecimalFlags(value);
            uint sign = flags < 0 ? 1u << precision - 1 + exponentBits : 0;
            int scale = (flags >> 16) & 0xFF;
            UInt128 mantissa = ((UInt128)CoreIntrinsics.DecimalHi(value) << 64) | CoreIntrinsics.DecimalLo(value);
            if (mantissa == 0) return sign;

            // value = mantissa / 10^scale (mantissa < 2^96, 10^scale < 2^94). Pick k so that q = mantissa * 2^k / 10^scale has precision + 1 bits
            // (the significand and the rounding bit): estimate from the bit lengths, then adjust by one. N and D stay below 2^128:
            // N ~ q * D < 2^13 * 2^94, D < 2^94 * 2^(96 - 8).
            UInt128 power = UInt128.One;
            for (int i = 0; i < scale; i++) power *= 10;
            int k = precision + 1 - (BitLength(mantissa) - BitLength(power));
            UInt128 q, r;
            while (true)
            {
                (q, r) = Divide(mantissa, power, k);
                if (q >= UInt128.One << precision + 1) { k--; continue; }
                if (q < UInt128.One << precision) { k++; continue; }
                break;
            }
            int exponent = precision - k;              // value ~ (q / 2) * 2^(exponent - (precision - 1)): 1.f * 2^exponent
            // Below the smallest normal the quantum is fixed, 2^(minExponent - (precision - 1)): q is the value over half of it.
            if (exponent < minExponent) (q, r) = Divide(mantissa, power, precision - minExponent);
            // q's last bit is the rounding bit, the remainder the sticky part: to nearest, ties to even.
            UInt128 significand = q >> 1;
            if (((uint)q & 1) != 0 && (r != 0 || ((uint)significand & 1) != 0)) significand++;
            if (exponent < minExponent)                // a subnormal; rounding up to 2^(precision - 1) gives the smallest normal's encoding
                return sign | (uint)significand;
            if (significand == UInt128.One << precision) { significand >>= 1; exponent++; }
            if (exponent > maxExponent) return sign | ((1u << exponentBits) - 1 << precision - 1); // infinity
            return sign | ((uint)(exponent + maxExponent) << precision - 1) | ((uint)significand & ((1u << precision - 1) - 1));
        }

        /// <summary>mantissa * 2^k / power, and its remainder (k may be negative: power * 2^-k is the divisor).</summary>
        private static (UInt128 Quotient, UInt128 Remainder) Divide(UInt128 mantissa, UInt128 power, int k) =>
            UInt128.DivRem(k >= 0 ? mantissa << k : mantissa, k >= 0 ? power : power << -k);

        private static int BitLength(UInt128 x) => 128 - (int)UInt128.LeadingZeroCount(x);
    }
}
