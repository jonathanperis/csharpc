// Integer to decimal-string conversion in C# (formerly csrt_string_from_i32/i64/u32/u64 and
// csrt_itoa_* in src/runtime/csrt.c). Two digits per step from a constant pair table.
#nullable disable
using System;

namespace CsharpcCoreLib
{
    internal static partial class Number
    {
        internal static int CountDigits(ulong value)
        {
            int digits = 1;
            while (value >= 10000) { value /= 10000; digits += 4; }
            if (value >= 10) digits++;
            if (value >= 100) digits++;
            if (value >= 1000) digits++;
            return digits;
        }

        internal static string UInt64ToDecStr(ulong value) => UpstreamNumber.UInt64ToDecStr(null, value);

        /// <summary>value.ToString() of a signed integer: negative values take the current culture's NegativeSign.</summary>
        internal static string Int64ToDecStr(long value) => UpstreamNumber.Int64ToDecStr(null, value);




        internal static string Int32ToDecStr(int value) => UpstreamNumber.Int32ToDecStr(null, value);
        internal static string UInt32ToDecStr(uint value) => UpstreamNumber.UInt32ToDecStr(null, value);




    }
}
