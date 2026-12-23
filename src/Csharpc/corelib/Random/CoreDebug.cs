// Helpers for code ported from dotnet/runtime: upstream Debug.Assert/Fail are internal consistency
// checks, compiled out here (the corelib shouldn't pay for them, and users' System.Diagnostics.Debug
// is a different, observable API); plus small stand-ins for internals the ports call.
#nullable disable
using System;

namespace CsharpcCoreLib
{
    internal static unsafe class CoreDebug
    {
        [System.Diagnostics.Conditional("CSHARPC_COREDEBUG")] public static void Assert(bool condition) { }
        [System.Diagnostics.Conditional("CSHARPC_COREDEBUG")] public static void Assert(bool condition, string message) { }
        [System.Diagnostics.Conditional("CSHARPC_COREDEBUG")] public static void Fail(string message) { }

        /// <summary>Interop.GetRandomBytes: OS entropy via csrt_os_random (aborts on CSPRNG failure).</summary>
        public static void RandomBytes(byte* buffer, int count)
        {
            if (count > 0) CoreIntrinsics.csrt_os_random(buffer, (nuint)count);
        }

        /// <summary>Math.BigMul(ulong, ulong, out ulong): the high 64 bits of the 128-bit product.</summary>
        public static ulong BigMul(ulong a, ulong b, out ulong low)
        {
            ulong aLo = (uint)a, aHi = a >> 32, bLo = (uint)b, bHi = b >> 32;
            ulong ll = aLo * bLo, lh = aLo * bHi, hl = aHi * bLo, hh = aHi * bHi;
            ulong mid = (ll >> 32) + (uint)lh + (uint)hl;
            low = (mid << 32) | (uint)ll;
            return hh + (lh >> 32) + (hl >> 32) + (mid >> 32);
        }
    }
}
