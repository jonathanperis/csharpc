// System.Decimal arithmetic, conversions and parsing in C# (formerly src/runtime/decimal.c; ADR 0008).
//
// Layout (the CLR's): { int flags; uint hi32; ulong lo64 }, flags = scale (0..28) in bits 16-23 and
// the sign in bit 31; value = (-1)^sign * (hi32:lo64) / 10^scale. Every operation computes the exact
// result with BigNum and then fits it into 96 bits / scale <= 28 by dividing by a power of ten with
// round-half-to-even, the contract of the CLR's DecCalc.ScaleResult. Scales follow .NET: a+b keeps
// max(scale), a*b sums them, a/b uses the smallest scale that represents the quotient exactly (up to
// 28 digits). The codegen's decimal operators call these methods (FunctionCodeGen.Bcl.cs); boxed
// decimals' Equals/GetHashCode in the C runtime use the exports.
#nullable disable
using System;

namespace CsharpcCoreLib
{
    internal static class DecimalOps
    {
        private const int Limbs = 16;  // 96-bit operands scaled by 10^28 or multiplied stay far below 512 bits
        private static readonly uint[] PowersOf10 = { 1u, 10u, 100u, 1000u, 10000u, 100000u, 1000000u, 10000000u, 100000000u, 1000000000u };
        private static readonly UInt128 Max96Div10_9 = (((UInt128)1 << 96) - 1) / 1000000000u;
        private static readonly UInt128 Max96Div10_4 = (((UInt128)1 << 96) - 1) / 10000u;
        private static readonly UInt128 TwoTo96Div10Rounded = ((UInt128)0x19999999u << 64) | 0x999999999999999AUL;
        private const ulong SmallDenMax = 18446744073UL;  // ulong.MaxValue / 10^9

        private static UInt128 Magnitude(decimal d) => ((UInt128)CoreIntrinsics.DecimalHi(d) << 64) | CoreIntrinsics.DecimalLo(d);

        private static int Scale(decimal d) => (CoreIntrinsics.DecimalFlags(d) >> 16) & 0xFF;
        private static bool IsNegative(decimal d) => CoreIntrinsics.DecimalFlags(d) < 0;
        private static bool IsZero(decimal d) => CoreIntrinsics.DecimalLo(d) == 0 && CoreIntrinsics.DecimalHi(d) == 0;

        private static void Overflow() => throw new OverflowException("Value was either too large or too small for a Decimal.");

        private static void Load(decimal d, ref BigNum b)
        {
            ulong lo = CoreIntrinsics.DecimalLo(d);
            b.W[0] = (uint)lo;
            b.W[1] = (uint)(lo >> 32);
            b.W[2] = CoreIntrinsics.DecimalHi(d);
            b.Len = 3;
            b.Normalize();
        }

        private static decimal Pack(ref BigNum m, int scale, bool negative)
        {
            ulong lo = m.Len > 0 ? m.W[0] : 0U;
            if (m.Len > 1) lo |= (ulong)m.W[1] << 32;
            uint hi = m.Len > 2 ? m.W[2] : 0U;
            // The sign survives a zero magnitude: .NET has negative zeros (-0.00m, -z, 0m * -1m), which print alike
            // but differ in GetBits, in the constants a front-end folds and in what a sign-aware algorithm sees.
            int flags = (scale << 16) | (negative ? int.MinValue : 0);
            return CoreIntrinsics.MakeDecimal(flags, hi, lo);
        }

        private static bool IsOdd(ref BigNum m) => m.Len > 0 && (m.W[0] & 1) != 0;

        /// <summary>q = a / b, r = a % b (b != 0); a is preserved.</summary>
        private static void DivMod(in BigNum a, in BigNum b, ref BigNum q, ref BigNum r)
        {
            if (b.Len == 1)
            {
                q.CopyFrom(in a);
                r.SetUInt64(q.DivRemSmall(b.W[0]));
                return;
            }
            if (a.Len < b.Len)
            {
                q.Len = 0;
                r.CopyFrom(in a);
                return;
            }
            if (a.Len <= 4 && b.Len <= 4)
            {
                UInt128 ua = 0, ub = 0;
                for (int i = a.Len - 1; i >= 0; i--) ua = (ua << 32) | a.W[i];
                for (int i = b.Len - 1; i >= 0; i--) ub = (ub << 32) | b.W[i];
                UInt128 uq = ua / ub;
                UInt128 ur = ua - uq * ub;
                q.W[0] = (uint)uq;
                q.W[1] = (uint)(uq >> 32);
                q.W[2] = (uint)(uq >> 64);
                q.W[3] = (uint)(uq >> 96);
                q.Len = 4;
                q.Normalize();
                r.W[0] = (uint)ur;
                r.W[1] = (uint)(ur >> 32);
                r.W[2] = (uint)(ur >> 64);
                r.W[3] = (uint)(ur >> 96);
                r.Len = 4;
                r.Normalize();
                return;
            }
            // Knuth Algorithm D in base 2^32.
            int n = b.Len;
            int m = a.Len - n;
            int s = System.Numerics.BitOperations.LeadingZeroCount(b.W[n - 1]);
            Span<uint> un = stackalloc uint[Limbs + 2];
            Span<uint> vn = stackalloc uint[Limbs + 1];
            if (s == 0)
            {
                for (int i = 0; i < n; i++) vn[i] = b.W[i];
                for (int i = 0; i < a.Len; i++) un[i] = a.W[i];
                un[a.Len] = 0;
            }
            else
            {
                int rs = 32 - s;
                uint carry = 0;
                for (int i = 0; i < n; i++)
                {
                    uint w = b.W[i];
                    vn[i] = (w << s) | carry;
                    carry = w >> rs;
                }
                carry = 0;
                for (int i = 0; i < a.Len; i++)
                {
                    uint w = a.W[i];
                    un[i] = (w << s) | carry;
                    carry = w >> rs;
                }
                un[a.Len] = carry;
            }
            uint vnTop = vn[n - 1];
            uint vnNext = vn[n - 2];
            for (int j = m; j >= 0; j--)
            {
                ulong numHi = ((ulong)un[j + n] << 32) | un[j + n - 1];
                ulong qhat = numHi / vnTop;
                ulong rhat = numHi - qhat * vnTop;
                while (qhat >= 0x1_0000_0000UL || qhat * vnNext > ((rhat << 32) | un[j + n - 2]))
                {
                    qhat--;
                    rhat += vnTop;
                    if (rhat >= 0x1_0000_0000UL) break;
                }
                long k = 0;
                for (int i = 0; i < n; i++)
                {
                    ulong p = qhat * vn[i];
                    long t = (long)un[j + i] - k - (uint)p;
                    un[j + i] = (uint)t;
                    k = (long)(p >> 32) - (t >> 32);
                }
                long tLast = (long)un[j + n] - k;
                un[j + n] = (uint)tLast;
                if (tLast < 0)
                {
                    qhat--;
                    ulong c = 0;
                    for (int i = 0; i < n; i++)
                    {
                        ulong sum = (ulong)un[j + i] + vn[i] + c;
                        un[j + i] = (uint)sum;
                        c = sum >> 32;
                    }
                    un[j + n] += (uint)c;
                }
                q.W[j] = (uint)qhat;
            }
            q.Len = m + 1;
            q.Normalize();
            if (s == 0)
            {
                for (int i = 0; i < n; i++) r.W[i] = un[i];
            }
            else
            {
                int rs = 32 - s;
                for (int i = 0; i < n - 1; i++)
                    r.W[i] = (un[i] >> s) | (un[i + 1] << rs);
                r.W[n - 1] = un[n - 1] >> s;
            }
            r.Len = n;
            r.Normalize();
        }

        private static void MultiplyMagnitudes(ref BigNum a, ref BigNum b, ref BigNum r)
        {
            int n = a.Len + b.Len;
            for (int i = 0; i < n; i++) r.W[i] = 0;
            for (int i = 0; i < a.Len; i++)
            {
                ulong carry = 0;
                for (int j = 0; j < b.Len; j++)
                {
                    ulong t = (ulong)a.W[i] * b.W[j] + r.W[i + j] + carry;
                    r.W[i + j] = (uint)t;
                    carry = t >> 32;
                }
                r.W[i + b.Len] = (uint)carry;
            }
            r.Len = n;
            r.Normalize();
        }

        private static void AddMagnitudes(ref BigNum a, ref BigNum b)
        {
            int n = a.Len > b.Len ? a.Len : b.Len;
            ulong carry = 0;
            for (int i = 0; i < n; i++)
            {
                ulong t = (ulong)(i < a.Len ? a.W[i] : 0U) + (i < b.Len ? b.W[i] : 0U) + carry;
                a.W[i] = (uint)t;
                carry = t >> 32;
            }
            a.Len = n;
            if (carry != 0) a.W[a.Len++] = (uint)carry;
        }

        private static uint DivRem6Const1e9(ref uint u0, ref uint u1, ref uint u2, ref uint u3, ref uint u4, ref uint u5)
        {
            ulong cur = u5; u5 = (uint)(cur / 1000000000u); ulong rem = cur % 1000000000u;
            cur = (rem << 32) | u4; u4 = (uint)(cur / 1000000000u); rem = cur % 1000000000u;
            cur = (rem << 32) | u3; u3 = (uint)(cur / 1000000000u); rem = cur % 1000000000u;
            cur = (rem << 32) | u2; u2 = (uint)(cur / 1000000000u); rem = cur % 1000000000u;
            cur = (rem << 32) | u1; u1 = (uint)(cur / 1000000000u); rem = cur % 1000000000u;
            cur = (rem << 32) | u0; u0 = (uint)(cur / 1000000000u); rem = cur % 1000000000u;
            return (uint)rem;
        }

        private static uint DivRem6Const10(ref uint u0, ref uint u1, ref uint u2, ref uint u3, ref uint u4, ref uint u5)
        {
            ulong cur = u5; u5 = (uint)(cur / 10u); ulong rem = cur % 10u;
            cur = (rem << 32) | u4; u4 = (uint)(cur / 10u); rem = cur % 10u;
            cur = (rem << 32) | u3; u3 = (uint)(cur / 10u); rem = cur % 10u;
            cur = (rem << 32) | u2; u2 = (uint)(cur / 10u); rem = cur % 10u;
            cur = (rem << 32) | u1; u1 = (uint)(cur / 10u); rem = cur % 10u;
            cur = (rem << 32) | u0; u0 = (uint)(cur / 10u); rem = cur % 10u;
            return (uint)rem;
        }

        private static uint DivRem6Small(ref uint u0, ref uint u1, ref uint u2, ref uint u3, ref uint u4, ref uint u5, uint divisor)
        {
            ulong cur = u5; u5 = (uint)(cur / divisor); ulong rem = cur % divisor;
            cur = (rem << 32) | u4; u4 = (uint)(cur / divisor); rem = cur % divisor;
            cur = (rem << 32) | u3; u3 = (uint)(cur / divisor); rem = cur % divisor;
            cur = (rem << 32) | u2; u2 = (uint)(cur / divisor); rem = cur % divisor;
            cur = (rem << 32) | u1; u1 = (uint)(cur / divisor); rem = cur % divisor;
            cur = (rem << 32) | u0; u0 = (uint)(cur / divisor); rem = cur % divisor;
            return (uint)rem;
        }

        /// <summary>Fits an exact 192-bit (w2:w1:w0, scale) into 96 bits and scale &lt;= 28, rounding half to even.</summary>
        private static decimal Fit192(ulong w0, ulong w1, ulong w2, int scale, bool negative)
        {
            int bitLen = w2 != 0 ? 192 - System.Numerics.BitOperations.LeadingZeroCount(w2)
                : w1 != 0 ? 128 - System.Numerics.BitOperations.LeadingZeroCount(w1)
                : w0 != 0 ? 64 - System.Numerics.BitOperations.LeadingZeroCount(w0)
                : 0;
            int k = scale > 28 ? scale - 28 : 0;
            if (bitLen > 96)
            {
                int minK = (bitLen - 96) * 30103 / 100000;
                if (minK > k) k = minK;
            }
            if (k == 0) k = 1;
            if (k > scale) Overflow();

            uint u0 = (uint)w0, u1 = (uint)(w0 >> 32);
            uint u2 = (uint)w1, u3 = (uint)(w1 >> 32);
            uint u4 = (uint)w2, u5 = (uint)(w2 >> 32);
            bool sticky = false;
            int remK = k - 1;
            while (remK >= 9)
            {
                if (DivRem6Const1e9(ref u0, ref u1, ref u2, ref u3, ref u4, ref u5) != 0u) sticky = true;
                remK -= 9;
            }
            if (remK > 0)
            {
                if (DivRem6Small(ref u0, ref u1, ref u2, ref u3, ref u4, ref u5, PowersOf10[remK]) != 0u) sticky = true;
            }
            uint lastDigit = DivRem6Const10(ref u0, ref u1, ref u2, ref u3, ref u4, ref u5);
            while ((u3 | u4 | u5) != 0u)
            {
                if (++k > scale) Overflow();
                if (lastDigit != 0u) sticky = true;
                lastDigit = DivRem6Const10(ref u0, ref u1, ref u2, ref u3, ref u4, ref u5);
            }
            UInt128 q = ((UInt128)u2 << 64) | ((ulong)u1 << 32) | u0;
            if (lastDigit > 5u || (lastDigit == 5u && (sticky || (u0 & 1u) != 0u)))
            {
                q++;
                if ((q >> 96) != 0)
                {
                    if (k >= scale) Overflow();
                    q = TwoTo96Div10Rounded;
                    k++;
                }
            }
            return CoreIntrinsics.MakeDecimal(((scale - k) << 16) | (negative ? int.MinValue : 0), (uint)(q >> 64), (ulong)q);
        }

        /// <summary>Fits an exact (m, scale) into 96 bits and scale &lt;= 28, rounding half to even.</summary>
        private static decimal Fit(ref BigNum m, int scale, bool negative)
        {
            if (scale <= 28 && m.Len <= 3) return Pack(ref m, scale, negative);
            int k = scale > 28 ? scale - 28 : 0;
            int excess = m.BitLength() - 96;  // each decimal digit is ~3.32 bits: skip hopeless tries
            if (excess > 0 && excess * 30103 / 100000 > k) k = excess * 30103 / 100000;
            if (k == 0) k = 1;
            if (k > scale) Overflow();
            bool sticky = false;
            int remK = k - 1;
            while (remK >= 9)
            {
                if (m.DivRemSmall(1000000000u) != 0u) sticky = true;
                remK -= 9;
            }
            if (remK > 0)
            {
                if (m.DivRemSmall(PowersOf10[remK]) != 0u) sticky = true;
            }
            uint lastDigit = m.DivRemSmall(10u);
            while (m.Len > 3)
            {
                if (++k > scale) Overflow();
                if (lastDigit != 0u) sticky = true;
                lastDigit = m.DivRemSmall(10u);
            }
            ulong lo = m.Len > 0 ? m.W[0] : 0U;
            if (m.Len > 1) lo |= (ulong)m.W[1] << 32;
            uint hi = m.Len > 2 ? m.W[2] : 0U;
            UInt128 q = ((UInt128)hi << 64) | lo;
            if (lastDigit > 5u || (lastDigit == 5u && (sticky || ((uint)lo & 1u) != 0u)))
            {
                q++;
                if ((q >> 96) != 0)
                {
                    if (k >= scale) Overflow();
                    q = TwoTo96Div10Rounded;
                    k++;
                }
            }
            return CoreIntrinsics.MakeDecimal(((scale - k) << 16) | (negative ? int.MinValue : 0), (uint)(q >> 64), (ulong)q);
        }

        // ==========================================================================================
        // Arithmetic
        // ==========================================================================================

        private static int Align(decimal a, decimal b, ref BigNum ma, ref BigNum mb)
        {
            int sa = Scale(a), sb = Scale(b);
            Load(a, ref ma);
            Load(b, ref mb);
            if (sa < sb) ma.MulPow10(sb - sa);
            else if (sb < sa) mb.MulPow10(sa - sb);
            return sa > sb ? sa : sb;
        }

        private static decimal AddSigned(decimal a, decimal b, bool negateB)
        {
            int sa0 = Scale(a), sb0 = Scale(b);
            bool na = IsNegative(a), nb = IsNegative(b) ^ negateB;
            if (sa0 == sb0)
            {
                UInt128 ma128 = Magnitude(a), mb128 = Magnitude(b);
                if (na == nb)
                {
                    UInt128 sum = ma128 + mb128;
                    if ((sum >> 96) == 0)
                        return CoreIntrinsics.MakeDecimal((sa0 << 16) | (na ? int.MinValue : 0), (uint)(sum >> 64), (ulong)sum);
                }
                else if (ma128 == mb128)
                {
                    return CoreIntrinsics.MakeDecimal((sa0 << 16) | (na ? int.MinValue : 0), 0, 0);
                }
                else if (ma128 > mb128)
                {
                    UInt128 diff = ma128 - mb128;
                    return CoreIntrinsics.MakeDecimal((sa0 << 16) | (na ? int.MinValue : 0), (uint)(diff >> 64), (ulong)diff);
                }
                else
                {
                    UInt128 diff = mb128 - ma128;
                    return CoreIntrinsics.MakeDecimal((sa0 << 16) | (nb ? int.MinValue : 0), (uint)(diff >> 64), (ulong)diff);
                }
            }
            Span<uint> sa = stackalloc uint[Limbs];
            Span<uint> sb = stackalloc uint[Limbs];
            var ma = new BigNum(sa);
            var mb = new BigNum(sb);
            int scale = Align(a, b, ref ma, ref mb);
            if (na == nb)
            {
                AddMagnitudes(ref ma, ref mb);
                return Fit(ref ma, scale, na);
            }
            int cmp = BigNum.Compare(in ma, in mb);
            if (cmp == 0)
            {
                // Exact cancellation: the sign DecCalc.DecAddSub leaves a zero. The first operand's when the scales are
                // equal, otherwise the smaller-scale operand's (1.0m - 1.00m is 0.00, 1.00m - 1.0m is -0.00), except
                // that a zero sum of two zeros takes the larger scale's sign (0m - 0.00m is -0.00, 0.00m - 0m is 0.00).
                int sca = Scale(a), scb = Scale(b);
                bool zero = ma.IsZero;
                ma.Subtract(in mb);
                return Fit(ref ma, scale, sca == scb ? na : (sca < scb) != zero ? na : nb);
            }
            if (cmp > 0)
            {
                ma.Subtract(in mb);
                return Fit(ref ma, scale, na);
            }
            mb.Subtract(in ma);
            return Fit(ref mb, scale, nb);
        }

        internal static decimal Add(decimal a, decimal b) => AddSigned(a, b, false);
        internal static decimal Subtract(decimal a, decimal b) => AddSigned(a, b, true);

        internal static decimal Multiply(decimal a, decimal b)
        {
            int scale = Scale(a) + Scale(b);
            bool negative = IsNegative(a) != IsNegative(b);
            ulong loA = CoreIntrinsics.DecimalLo(a), loB = CoreIntrinsics.DecimalLo(b);
            uint hiA = CoreIntrinsics.DecimalHi(a), hiB = CoreIntrinsics.DecimalHi(b);
            if ((hiA | hiB) == 0 && (loA >> 32) == 0 && (loB >> 32) == 0)
            {
                // DecCalc.VarDecMul's 32x32 fast path: a 64-bit product with scale > 47 (>19 digits past
                // scale 28) is strictly < 0.2e-28 and underflows to unsigned 0m (scale 0).
                if (scale > 47) return 0m;
                ulong prod64 = loA * loB;
                if (scale <= 28)
                    return CoreIntrinsics.MakeDecimal((scale << 16) | (negative ? int.MinValue : 0), 0, prod64);
                return Fit192(prod64, 0, 0, scale, negative);
            }
            // DecCalc.VarDecMul's general path: a zero product (iHiProd < 0) returns unsigned 0m (scale 0).
            if ((hiA == 0 && loA == 0) || (hiB == 0 && loB == 0)) return 0m;
            if ((hiA | hiB) == 0)
            {
                UInt128 prod = (UInt128)loA * loB;
                if (scale <= 28 && (prod >> 96) == 0)
                    return CoreIntrinsics.MakeDecimal((scale << 16) | (negative ? int.MinValue : 0), (uint)(prod >> 64), (ulong)prod);
                return Fit192((ulong)prod, (ulong)(prod >> 64), 0, scale, negative);
            }
            UInt128 p0 = (UInt128)loA * loB;
            UInt128 p1 = (UInt128)loA * hiB;
            UInt128 p2 = (UInt128)hiA * loB;
            ulong p3 = (ulong)hiA * hiB;
            ulong w0 = (ulong)p0;
            UInt128 mid = (p0 >> 64) + (ulong)p1 + (ulong)p2;
            ulong w1 = (ulong)mid;
            ulong w2 = (ulong)(mid >> 64) + (ulong)(p1 >> 64) + (ulong)(p2 >> 64) + p3;
            if (scale <= 28 && w2 == 0 && (w1 >> 32) == 0)
                return CoreIntrinsics.MakeDecimal((scale << 16) | (negative ? int.MinValue : 0), (uint)w1, w0);
            return Fit192(w0, w1, w2, scale, negative);
        }

        internal static decimal Divide(decimal a, decimal b)
        {
            if (IsZero(b)) throw new DivideByZeroException();
            bool negative = IsNegative(a) != IsNegative(b);
            int scale = Scale(a) - Scale(b);
            UInt128 rem = Magnitude(a);
            if (rem == 0)
                return CoreIntrinsics.MakeDecimal(((scale < 0 ? 0 : scale) << 16) | (negative ? int.MinValue : 0), 0, 0);
            UInt128 den = Magnitude(b);
            bool smallDen = (den >> 64) == 0 && (ulong)den <= SmallDenMax;
            UInt128 q;
            if (((rem | den) >> 64) == 0)
            {
                ulong q64 = (ulong)rem / (ulong)den;
                q = q64;
                rem = (ulong)rem - q64 * (ulong)den;
            }
            else
            {
                q = rem / den;
                rem -= q * den;
            }
            while (scale < 0)
            {
                int step = -scale >= 9 ? 9 : -scale;
                uint p = PowersOf10[step];
                if (rem == 0)
                {
                    q *= p;
                }
                else if (smallDen)
                {
                    ulong num64 = (ulong)rem * p;
                    ulong den64 = (ulong)den;
                    ulong d64 = num64 / den64;
                    rem = num64 - d64 * den64;
                    q = q * p + d64;
                }
                else
                {
                    UInt128 num = rem * p;
                    UInt128 d = num / den;
                    rem = num - d * den;
                    q = q * p + d;
                }
                if ((q >> 96) != 0) Overflow();
                scale += step;
            }
            while (rem != 0 && scale < 28)
            {
                int avail = 28 - scale;
                int step = avail >= 9 && q < Max96Div10_9 ? 9 : avail >= 4 && q < Max96Div10_4 ? 4 : 1;
                uint p = PowersOf10[step];
                uint d;
                UInt128 newRem;
                if (smallDen)
                {
                    ulong num64 = (ulong)rem * p;
                    ulong den64 = (ulong)den;
                    d = (uint)(num64 / den64);
                    newRem = num64 - (ulong)d * den64;
                }
                else
                {
                    UInt128 num = rem * p;
                    UInt128 d128 = num / den;
                    d = (uint)d128;
                    newRem = num - d128 * den;
                }
                if (newRem == 0)
                {
                    while (d % 10u == 0u) { d /= 10u; step--; }
                    UInt128 exactQ = q * PowersOf10[step] + d;
                    if ((exactQ >> 96) != 0) break;
                    q = exactQ;
                    rem = 0;
                    scale += step;
                    break;
                }
                UInt128 nextQ = q * p + d;
                if ((nextQ >> 96) != 0) break;
                q = nextQ;
                rem = newRem;
                scale += step;
            }
            if (rem != 0)
            {
                UInt128 rem2 = rem << 1;
                if (rem2 > den || (rem2 == den && ((uint)q & 1u) != 0u))
                {
                    q++;
                    if ((q >> 96) != 0)
                    {
                        if (scale == 0) Overflow();
                        q = TwoTo96Div10Rounded;
                        scale--;
                    }
                }
                if (q == 0)
                {
                    scale = 0;  // .NET: 1e-28m / 3 == 0 (scale 0)
                }
                else if (scale > 0 && ((uint)q & 1u) == 0u)
                {
                    // .NET DecCalc.VarDecDiv strips trailing zeros after inexact division/rounding.
                    while (scale >= 9 && ((uint)q & 0x1FFu) == 0u && (q % 1000000000u) == 0u)
                    {
                        q /= 1000000000u;
                        scale -= 9;
                    }
                    while (scale > 0 && ((uint)q & 1u) == 0u && (q % 10u) == 0u)
                    {
                        q /= 10u;
                        scale--;
                    }
                }
            }
            return CoreIntrinsics.MakeDecimal((scale << 16) | (negative ? int.MinValue : 0), (uint)(q >> 64), (ulong)q);
        }

        internal static decimal Remainder(decimal a, decimal b)
        {
            if (IsZero(b)) throw new DivideByZeroException();
            if (IsZero(a)) return a;
            // As DecCalc.VarDecMod: |a| < |b| gives a unchanged; |a| == |b| gives a zero with the larger scale.
            int cmp = Compare(Abs(a), Abs(b));
            if (cmp < 0) return a;
            if (cmp == 0)
            {
                int scale0 = Scale(a) > Scale(b) ? Scale(a) : Scale(b);
                return CoreIntrinsics.MakeDecimal((scale0 << 16) | (CoreIntrinsics.DecimalFlags(a) & int.MinValue), 0, 0);
            }
            int sa0 = Scale(a), sb0 = Scale(b);
            uint hiA = CoreIntrinsics.DecimalHi(a), hiB = CoreIntrinsics.DecimalHi(b);
            if (sa0 < sb0 && hiA != 0 && hiB != 0)
            {
                // Match dotnet/runtime DecCalc.VarDecMod / VarDecModFull: scale d1 within 96 bits first,
                // then divide in Buf24 via Div128By96 (which throws OverflowException when a 32-bit quotient digit overflows).
                UInt128 magA = Magnitude(a);
                int diff = sa0 - sb0;
                while (diff < 0)
                {
                    int limit = 28 + diff;
                    if (limit > 9) limit = 9;
                    int k = 0;
                    for (int tryK = limit; tryK >= 1; tryK--)
                    {
                        UInt128 scaled = magA * PowersOf10[tryK];
                        if ((scaled >> 96) == 0) { magA = scaled; k = tryK; break; }
                    }
                    if (k == 0) break;
                    diff += k;
                    if (k < 9) break;
                }
                if (diff < 0 && (uint)(magA >> 64) != 0)
                {
                    UInt128 modRem = VarDecModFull(magA, Magnitude(b), diff);
                    return CoreIntrinsics.MakeDecimal((sb0 << 16) | (CoreIntrinsics.DecimalFlags(a) & int.MinValue), (uint)(modRem >> 64), (ulong)modRem);
                }
            }
            Span<uint> sa = stackalloc uint[Limbs];
            Span<uint> sb = stackalloc uint[Limbs];
            Span<uint> sq = stackalloc uint[Limbs];
            Span<uint> sr = stackalloc uint[Limbs];
            var ma = new BigNum(sa);
            var mb = new BigNum(sb);
            int scale = Align(a, b, ref ma, ref mb);
            if (mb.IsZero) throw new DivideByZeroException();
            var q = new BigNum(sq);
            var rem = new BigNum(sr);
            DivMod(in ma, in mb, ref q, ref rem);
            return Fit(ref rem, scale, IsNegative(a));
        }

        private static UInt128 VarDecModFull(UInt128 a, UInt128 b, int scale)
        {
            uint hiB = (uint)(b >> 64);
            int shift = System.Numerics.BitOperations.LeadingZeroCount(hiB);
            UInt128 numShifted = a << shift;
            UInt128 denShifted = b << shift;
            uint den0 = (uint)denShifted;
            uint den1 = (uint)(denShifted >> 32);
            uint den2 = (uint)(denShifted >> 64);
            Span<uint> buf = stackalloc uint[8];
            buf[0] = (uint)numShifted;
            buf[1] = (uint)(numShifted >> 32);
            buf[2] = (uint)(numShifted >> 64);
            buf[3] = (uint)(numShifted >> 96);
            int iTop = 3;
            while (scale < 0)
            {
                uint mul = scale <= -9 ? 1000000000u : PowersOf10[-scale];
                ulong carry = (ulong)buf[0] * mul;
                buf[0] = (uint)carry;
                for (int i = 1; i <= iTop; i++)
                {
                    carry = (carry >> 32) + (ulong)buf[i] * mul;
                    buf[i] = (uint)carry;
                }
                if (carry > int.MaxValue)
                    buf[++iTop] = (uint)(carry >> 32);
                scale += 9;
            }
            for (int j = iTop - 3; j >= 0; j--)
            {
                uint u0 = buf[j], u1 = buf[j + 1], u2 = buf[j + 2], u3 = buf[j + 3];
                ulong high64 = ((ulong)u3 << 32) | u2;
                if (high64 < den2) continue;
                if (u3 >= den2) throw new OverflowException("Arithmetic operation resulted in an overflow.");
                uint q = (uint)(high64 / den2);
                UInt128 win = ((UInt128)u3 << 96) | ((UInt128)u2 << 64) | ((UInt128)u1 << 32) | u0;
                UInt128 prod = denShifted * q;
                while (prod > win) { q--; prod -= denShifted; }
                UInt128 rem = win - prod;
                buf[j] = (uint)rem;
                buf[j + 1] = (uint)(rem >> 32);
                buf[j + 2] = (uint)(rem >> 64);
            }
            UInt128 result = ((UInt128)buf[2] << 64) | ((UInt128)buf[1] << 32) | buf[0];
            return result >> shift;
        }

        internal static int Compare(decimal a, decimal b)
        {
            bool za = IsZero(a), zb = IsZero(b);
            if (za) return zb ? 0 : IsNegative(b) ? 1 : -1;
            if (zb) return IsNegative(a) ? -1 : 1;
            bool na = IsNegative(a), nb = IsNegative(b);
            if (na != nb) return na ? -1 : 1;
            int sa0 = Scale(a), sb0 = Scale(b);
            int diff = sa0 - sb0;
            if (diff == 0)
            {
                uint ha = CoreIntrinsics.DecimalHi(a), hb = CoreIntrinsics.DecimalHi(b);
                int c = ha != hb ? (ha < hb ? -1 : 1) : CoreIntrinsics.DecimalLo(a).CompareTo(CoreIntrinsics.DecimalLo(b));
                return na ? -c : c;
            }
            if (diff >= -9 && diff <= 9)
            {
                UInt128 ma128 = Magnitude(a), mb128 = Magnitude(b);
                if (diff < 0) ma128 *= PowersOf10[-diff];
                else mb128 *= PowersOf10[diff];
                int c = ma128 == mb128 ? 0 : ma128 < mb128 ? -1 : 1;
                return na ? -c : c;
            }
            Span<uint> sa = stackalloc uint[Limbs];
            Span<uint> sb = stackalloc uint[Limbs];
            var ma = new BigNum(sa);
            var mb = new BigNum(sb);
            Align(a, b, ref ma, ref mb);
            int cmp = BigNum.Compare(in ma, in mb);
            return na ? -cmp : cmp;
        }

        [RuntimeExport("csrt_decimal_compare", "csrt_Boxed_Decimal_MT")]
        internal static int CompareAt(ref decimal a, ref decimal b) => Compare(a, b);

        private static decimal Abs(decimal a) =>
            CoreIntrinsics.MakeDecimal(CoreIntrinsics.DecimalFlags(a) & int.MaxValue, CoreIntrinsics.DecimalHi(a), CoreIntrinsics.DecimalLo(a));

        // Always flips the sign bit, zero included: -0.00m is a negative zero in .NET (and in Roslyn's constant folding).
        internal static decimal Negate(decimal a) =>
            CoreIntrinsics.MakeDecimal(CoreIntrinsics.DecimalFlags(a) ^ int.MinValue, CoreIntrinsics.DecimalHi(a), CoreIntrinsics.DecimalLo(a));

        internal static int Hash(decimal d)
        {
            // Equal values (1.0m == 1.00m) must hash alike: hash the normalized value.
            UInt128 v = Magnitude(d);
            if (v == 0) return 0;
            int scale = Scale(d);
            while (scale > 0 && ((uint)v & 1u) == 0u && (v % 10u) == 0u)
            {
                v /= 10u;
                scale--;
            }
            uint h = (uint)v ^ (uint)(v >> 32) ^ (uint)(v >> 64) ^ (uint)scale;
            if (IsNegative(d)) h ^= 0x80000000u;
            return (int)h;
        }

        [RuntimeExport("csrt_decimal_get_hash_code", "csrt_Boxed_Decimal_MT")]
        internal static int HashAt(ref decimal d) => Hash(d);

        /// <summary>Math.Round / decimal.Round / Floor / Ceiling / Truncate. mode = MidpointRounding:
        /// ToEven 0, AwayFromZero 1, ToZero 2, ToNegativeInfinity 3, ToPositiveInfinity 4.</summary>
        internal static decimal Round(decimal a, int decimals, int mode)
        {
            int scale = Scale(a);
            if (decimals < 0 || decimals > 28)
                throw new ArgumentOutOfRangeException("decimals", "Decimal can only round to between 0 and 28 digits of precision.");
            if ((uint)mode > 4u)
                throw new ArgumentException("The value '" + mode + "' is not valid for this usage of the type MidpointRounding.", "mode");
            if (scale <= decimals) return a;
            Span<uint> sm = stackalloc uint[Limbs];
            Span<uint> sd = stackalloc uint[Limbs];
            Span<uint> sq = stackalloc uint[Limbs];
            Span<uint> sr = stackalloc uint[Limbs];
            var m = new BigNum(sm);
            var divisor = new BigNum(sd);
            var q = new BigNum(sq);
            var rem = new BigNum(sr);
            Load(a, ref m);
            divisor.SetUInt64(1);
            divisor.MulPow10(scale - decimals);
            DivMod(in m, in divisor, ref q, ref rem);
            bool negative = IsNegative(a);
            bool up = false;
            if (!rem.IsZero)
            {
                rem.ShiftLeft(1);
                int c = BigNum.Compare(in rem, in divisor);
                up = mode switch
                {
                    1 => c >= 0,
                    2 => false,
                    3 => negative,
                    4 => !negative,
                    _ => c > 0 || (c == 0 && IsOdd(ref q)),
                };
            }
            if (up) q.AddSmall(1);
            return Pack(ref q, decimals, negative);
        }

        // ==========================================================================================
        // Conversions
        // ==========================================================================================

        internal static decimal FromInt64(long v)
        {
            ulong magnitude = v < 0 ? 0UL - (ulong)v : (ulong)v;
            return CoreIntrinsics.MakeDecimal(v < 0 ? int.MinValue : 0, 0, magnitude);
        }

        internal static decimal FromUInt64(ulong v) => CoreIntrinsics.MakeDecimal(0, 0, v);

        /// <summary>(decimal)Int128 / (decimal)UInt128: exact up to 96 bits of magnitude, an OverflowException beyond.</summary>
        internal static decimal FromInt128(Int128 v)
        {
            bool negative = v < 0;
            return FromMagnitude128(negative ? (UInt128)0 - (UInt128)v : (UInt128)v, negative);
        }

        internal static decimal FromUInt128(UInt128 v) => FromMagnitude128(v, false);

        private static decimal FromMagnitude128(UInt128 magnitude, bool negative)
        {
            if ((magnitude >> 96) != 0) Overflow();
            return new decimal((int)(uint)magnitude, (int)(uint)(magnitude >> 32), (int)(uint)(magnitude >> 64), negative, 0);
        }

        /// <summary>.NET 11 converts doubles exactly: the binary value's decimal expansion, rounded
        /// (half even) to what fits. (decimal)0.1 == 0.1000000000000000055511151231.</summary>
        internal static decimal FromDouble(double v)
        {
            if (v != v || v >= 7.9228162514264338e28 || v <= -7.9228162514264338e28) Overflow();
            if (v == 0) return CoreIntrinsics.MakeDecimal(0, 0, 0);
            Span<byte> storage = stackalloc byte[800];
            var g = new DigitBuffer(storage);
            Number.ExactDigitsOf(v, ref g);
            Span<uint> sm = stackalloc uint[Limbs];
            Span<uint> st = stackalloc uint[Limbs];
            var m = new BigNum(sm);
            var t = new BigNum(st);
            m.Len = 0;
            for (int i = 0; i < g.Exp10; i++) m.MulAdd10(i < g.N ? (uint)(g.D[i] - '0') : 0U);
            int scale = 0;
            int firstDropped = -1;
            bool droppedNonZero = false;
            for (int pos = g.Exp10; pos < g.N; pos++)
            {
                uint digit = pos < 0 ? 0U : (uint)(g.D[pos] - '0');
                if (firstDropped >= 0) { if (digit != 0) droppedNonZero = true; continue; }
                if (scale < 28)
                {
                    t.CopyFrom(in m);
                    t.MulAdd10(digit);
                    if (t.Len <= 3) { m.CopyFrom(in t); scale++; continue; }
                }
                firstDropped = (int)digit;
            }
            // An inexact result keeps all its digits ((decimal)-1e-20 == -0.0000000000000000000100000000).
            if (firstDropped >= 0 && (firstDropped > 5 || (firstDropped == 5 && (droppedNonZero || IsOdd(ref m))))) m.AddSmall(1);
            if (m.IsZero) return CoreIntrinsics.MakeDecimal(0, 0, 0);  // below 0.5e-28: plain 0
            return Fit(ref m, scale, v < 0);
        }

        internal static decimal FromSingle(float v) => FromDouble(v);

        /// <summary>(double)decimal, correctly rounded ((double)(1m/3m) == 0.3333333333333333).</summary>
        internal static double ToDouble(decimal d)
        {
            Span<byte> digits = stackalloc byte[32];
            int n = MantissaDigits(d, digits);
            int scale = Scale(d);
            int trimmed = n;
            while (trimmed > 0 && digits[trimmed - 1] == (byte)'0') trimmed--;
            return Number.DigitsToDoubleOf(digits, trimmed, n - scale, IsNegative(d));
        }

        internal static double ToDoubleAt(ref decimal d) => ToDouble(d);
        internal static float ToSingleAt(ref decimal d) => (float)ToDouble(d);

        private static int MantissaDigits(decimal d, Span<byte> digits)
        {
            Span<uint> sm = stackalloc uint[4];
            var m = new BigNum(sm);
            Load(d, ref m);
            if (m.IsZero) return 0;
            Span<byte> tmp = stackalloc byte[32];
            int n = 0;
            while (!m.IsZero)
            {
                uint chunk = m.DivRemSmall(1000000000u);
                if (m.IsZero)
                {
                    while (chunk != 0) { tmp[n++] = (byte)('0' + (chunk % 10u)); chunk /= 10u; }
                }
                else
                {
                    for (int k = 0; k < 9; k++) { tmp[n++] = (byte)('0' + (chunk % 10u)); chunk /= 10u; }
                }
            }
            for (int i = 0; i < n; i++) digits[i] = tmp[n - 1 - i];
            return n;
        }

        private static void DivPow10(ref BigNum m, int scale)
        {
            while (scale >= 9) { m.DivRemSmall(1000000000u); scale -= 9; }
            if (scale > 0) m.DivRemSmall(PowersOf10[scale]);
        }

        /// <summary>Truncating conversion to an integer type; kind: 1 sbyte, 2 byte, 3 short, 4 ushort,
        /// 5 int, 6 uint, 7 long, 8 ulong, 9 char. Out of range throws OverflowException (always checked).</summary>
        internal static long ToIntegerAt(ref decimal d, int kind)
        {
            Span<uint> sm = stackalloc uint[4];
            var m = new BigNum(sm);
            Load(d, ref m);
            DivPow10(ref m, Scale(d));
            bool negative = IsNegative(d) && !m.IsZero;
            long min = kind switch { 1 => -128, 3 => -32768, 5 => int.MinValue, 7 => long.MinValue, _ => 0 };
            ulong max = kind switch { 1 => 127, 2 => 255, 3 => 32767, 4 => 65535, 5 => int.MaxValue, 6 => uint.MaxValue, 7 => long.MaxValue, 8 => ulong.MaxValue, _ => 65535 };
            bool ok = m.Len <= 2;
            ulong magnitude = (m.Len > 0 ? m.W[0] : 0U) | ((ulong)(m.Len > 1 ? m.W[1] : 0U) << 32);
            if (ok) ok = negative ? min < 0 && magnitude <= 0UL - (ulong)min : magnitude <= max;
            if (!ok)
            {
                string name = kind switch
                {
                    1 => "a signed byte", 2 => "an unsigned byte", 3 => "an Int16", 4 => "a UInt16", 5 => "an Int32", 6 => "a UInt32",
                    7 => "an Int64", 8 => "a UInt64", _ => "a character",
                };
                throw new OverflowException("Value was either too large or too small for " + name + ".");
            }
            return negative ? (long)(0UL - magnitude) : (long)magnitude;
        }

        /// <summary>(Int128)decimal / (UInt128)decimal (#182): truncated toward zero; every decimal fits in 96 bits, so only a negative
        /// value to UInt128 overflows (.NET's message is the default one).</summary>
        internal static Int128 ToInt128At(ref decimal d)
        {
            UInt128 magnitude = TruncatedMagnitude(d, out bool negative);
            return negative ? -(Int128)magnitude : (Int128)magnitude;
        }

        internal static UInt128 ToUInt128At(ref decimal d)
        {
            UInt128 magnitude = TruncatedMagnitude(d, out bool negative);
            if (negative) throw new OverflowException("Arithmetic operation resulted in an overflow.");
            return magnitude;
        }

        private static UInt128 TruncatedMagnitude(decimal d, out bool negative)
        {
            Span<uint> sm = stackalloc uint[4];
            var m = new BigNum(sm);
            Load(d, ref m);
            DivPow10(ref m, Scale(d));
            negative = IsNegative(d) && !m.IsZero;
            UInt128 magnitude = 0;
            for (int i = m.Len - 1; i >= 0; i--) magnitude = (magnitude << 32) | m.W[i];
            return magnitude;
        }

        // ==========================================================================================
        // Parsing: NumberStyles.Number (invariant): whitespace, sign, thousands separators, decimal point
        // ==========================================================================================



    }
}
