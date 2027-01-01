using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CustomSpanNs
{
    // Must not be hijacked as System.Span<T>'s private _reference/_length fields.
    public struct Span<T>
    {
        public int _length;
        public int _reference;
        public T? Tag;

        public Span(int length, int reference, T? tag)
        {
            _length = length;
            _reference = reference;
            Tag = tag;
        }

        public string Describe() => $"{_length}:{_reference}:{Tag}";
    }
}

namespace IlCorrectness
{
    public interface IMutableBox
    {
        void Inc(int delta);
        int Value { get; }
    }

    public struct MutableBox : IMutableBox
    {
        public int Count;
        public MutableBox(int initial) { Count = initial; }
        public void Inc(int delta) => Count += delta;
        public int Value => Count;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct PackedRecord
    {
        public byte Tag;
        public long Big;
        public int Mid;
    }

    public enum ByteEnum : byte { Low = 1, High = 200 }
    public enum SByteEnum : sbyte { Neg = -5, Pos = 5 }

    public class GenericBase<T, U>
    {
        public T First;
        public U Second;
        public GenericBase(T first, U second) { First = first; Second = second; }
        public string Describe(T a, U b) => $"base:{a}:{b}";
        public string Pick(T x) => $"T:{x}";
        public string Pick(U y, int tag) => $"U:{y}:{tag}";
    }

    public class GenericDerived<A> : GenericBase<int, A>
    {
        public GenericDerived(int first, A second) : base(first, second) { }
    }

    public class ConcreteDerived : GenericBase<int, string>
    {
        public ConcreteDerived(int first, string second) : base(first, second) { }
    }

    public interface IGenericBase<T, U>
    {
        string Format(T a, U b);
    }

    public interface IGenericDerived<A> : IGenericBase<int, A>
    {
        string Own(A a);
    }

    public class DerivedInterfaceImpl : IGenericDerived<string>
    {
        public string Format(int a, string b) => $"iface:{a}:{b}";
        public string Own(string a) => $"own:{a}";
    }

    public sealed class DummyEventSource : EventSource
    {
        public static readonly DummyEventSource Log = new();
    }

    public ref struct RefIntHolder
    {
        public ref int Target;
        public RefIntHolder(ref int target) { Target = ref target; }
    }

    public static class IlCases
    {
        // 1. neg / not with Scaled pointer offset: p + -(i * sizeof(int)) must move backwards.
        public static unsafe int NegatedScaledPointer(int[] data, int start, int step)
        {
            fixed (int* basePtr = data)
            {
                int* p = basePtr + start;
                long byteOffset = (long)step * sizeof(int);
                byte* moved = (byte*)p + (-byteOffset);
                return *(int*)moved;
            }
        }

        public static unsafe int BitNotScaledPointer(int[] data, int start, int step)
        {
            fixed (int* basePtr = data)
            {
                int* p = basePtr + start;
                long byteOffset = (long)step * sizeof(int);
                // ~byteOffset == -(byteOffset + 1); adding 1 gives -byteOffset.
                byte* moved = (byte*)p + (~byteOffset) + 1;
                return *(int*)moved;
            }
        }

        // 2. box T; callvirt IFace::M must mutate heap box in place across aliases/dup/isinst.
        public static (int, int, int) BoxedStructInterfaceMutation()
        {
            var s = new MutableBox(10);
            IMutableBox iface = s;
            iface.Inc(5);
            int afterFirst = iface.Value;
            iface.Inc(7);
            int afterSecond = iface.Value;

            object boxed = s;
            if (boxed is IMutableBox matched)
            {
                matched.Inc(3);
            }
            int afterIsInst = ((IMutableBox)boxed).Value;
            return (afterFirst, afterSecond, afterIsInst);
        }

        // 3. Packed unaligned struct fields, volatile fields/events, ref fields, Unsafe helpers.
        private static volatile int s_volatileField;
        public static event Action<int>? OnPulse;

        public static long PackedAndVolatile(int v)
        {
            var p = new PackedRecord { Tag = 7, Big = 0x1122334455667788L, Mid = v };
            s_volatileField = p.Mid;
            int local = 100;
            var rh = new RefIntHolder(ref local);
            rh.Target += s_volatileField;

            int observed = 0;
            Action<int> handler = x => observed += x;
            OnPulse += handler;
            OnPulse?.Invoke(rh.Target);
            OnPulse -= handler;

            // Unsafe.As / AsRef / AsPointer / ByteOffset
            int[] pair = [11, 22, 33];
            ref int r0 = ref pair[0];
            ref int r2 = ref pair[2];
            nint byteDiff = Unsafe.ByteOffset(ref r0, ref r2);
            ref uint asUint = ref Unsafe.As<int, uint>(ref r2);
            asUint = 44u;
            return p.Big + observed + byteDiff + pair[2];
        }

        // 4. Pointer arithmetic: out-of-object intermediate offset + checked pointer arithmetic.
        public static unsafe int PointerOutOfObjectAndChecked(int[] data)
        {
            fixed (int* p = data)
            {
                int* before = p - 10;
                int* back = before + 12;
                int val = *back;

                checked
                {
                    byte* b = (byte*)p;
                    b = b + 4;
                    val += *(int*)b;
                }
                return val;
            }
        }

        // 5. Stack merge: double precision vs float, and null merged with array.
        public static double MergeFloatDouble(bool chooseDouble, float f, double d)
        {
            return chooseDouble ? d : f;
        }

        public static int MergeNullAndArray(bool isNull, int[] arr)
        {
            IList<int>? list = isNull ? null : arr;
            return list is null ? -1 : list.Count + list[0];
        }

        // 6. ldelem / ldind signedness on byte/sbyte/bool/enum/short/ushort/char.
        public static unsafe string SignednessChecks()
        {
            byte[] bytes = [200, 127];
            sbyte[] sbytes = [-56, 127];
            bool[] bools = [true, false];
            ByteEnum[] bEnums = [ByteEnum.High, ByteEnum.Low];
            SByteEnum[] sbEnums = [SByteEnum.Neg, SByteEnum.Pos];
            short[] shorts = [-2, 5];
            ushort[] ushorts = [65534, 5];

            int sb0;
            fixed (byte* bp = bytes)
            {
                sb0 = *(sbyte*)bp; // must sign-extend 200 -> -56
            }
            int u0 = bytes[0];
            int s0 = sbytes[0];
            int be0 = (int)bEnums[0];
            int sbe0 = (int)sbEnums[0];
            int sh0 = shorts[0];
            int ush0 = ushorts[0];
            return $"{sb0},{u0},{s0},{bools[0]},{be0},{sbe0},{sh0},{ush0}";
        }

        // 7. EventSource.IsEnabled() on null receiver must throw NullReferenceException.
        public static string EventSourceNullCheck(EventSource? src)
        {
            try
            {
                bool enabled = src!.IsEnabled();
                return $"ok:{enabled}";
            }
            catch (NullReferenceException)
            {
                return "NRE";
            }
        }

        // 8. Checked generic unary negation in compiled IL.
        public static T CheckedNeg<T>(T x) where T : INumber<T> => checked(-x);

        // 9. Function pointer overload resolution & calling convention modifiers.
        public static unsafe int CallFp(delegate*<int, int> fn, int x) => fn(x) + 100;
        public static unsafe long CallFp(delegate*<long, long> fn, long x) => fn(x) + 200;
        public static unsafe int CallFpUnmanaged(delegate* unmanaged[Cdecl]<int, int> fn, int x) => fn(x) + 300;
        public static unsafe int CallFpUnmanaged(delegate* unmanaged[Stdcall]<int, int> fn, int x) => fn(x) + 400;
        public static unsafe int DistinguishCallConv(delegate* unmanaged[Cdecl]<int, int> fn) => fn == null ? 501 : 502;
        public static unsafe int DistinguishCallConv(delegate* unmanaged[Cdecl, SuppressGCTransition]<int, int> fn) => fn == null ? 601 : 602;

        private static int PlusOneInt(int x) => x + 1;
        private static long PlusOneLong(long x) => x + 1;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int UnmanagedCdecl(int x) => x * 2;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int UnmanagedStdcall(int x) => x * 3;

        public static unsafe string TestFunctionPointers()
        {
            int a = CallFp(&PlusOneInt, 5);
            long b = CallFp(&PlusOneLong, 5L);
            int c = CallFpUnmanaged(&UnmanagedCdecl, 5);
            int d = CallFpUnmanaged(&UnmanagedStdcall, 5);
            int e = DistinguishCallConv((delegate* unmanaged[Cdecl]<int, int>)null);
            int f = DistinguishCallConv((delegate* unmanaged[Cdecl, SuppressGCTransition]<int, int>)null);
            return $"{a},{b},{c},{d},{e},{f}";
        }

        // 10. Custom non-System Span<T> with _length and _reference fields.
        public static string TestCustomSpan()
        {
            var s = new CustomSpanNs.Span<string>(42, 99, "custom");
            s._length += 1;
            s._reference += 2;
            return s.Describe();
        }

        // 11. Inherited generic and interface MemberRef resolution inside compiled IL.
        public static string TestInheritedMemberRefs<A>(GenericDerived<A> gd, ConcreteDerived cd, IGenericDerived<A> id, A value)
            => $"{gd.Describe(11, value)}|{gd.Pick(11)}|{gd.Pick(value, 2)}|{gd.First}:{gd.Second}|{cd.Describe(22, "ok")}|{id.Format(33, value)}|{id.Own(value)}";

        // 12. Double-indirection store in compiled IL (Release folds `pp` into ldind.i + inttoptr).
        public static unsafe uint DoubleIndirectionStoreA()
        {
            int i = unchecked((int)0x7F800001);
            int* p = &i;
            int** pp = &p;
            **pp = 0x3F800000;
            float f = *(float*)&i;
            return BitConverter.SingleToUInt32Bits(f);
        }

        public static unsafe uint DoubleIndirectionStoreB()
        {
            int i = unchecked((int)0x7F800001);
            int* p = &i;
            int** pp = &p;
            int* q = *pp;
            *q = 0x3F800000;
            float f = *(float*)&i;
            return BitConverter.SingleToUInt32Bits(f);
        }

        // 13. conv.r.un; conv.r4 single rounding (IEEE-754).
        public static uint UnsignedLongToFloatBits(ulong v) => BitConverter.SingleToUInt32Bits((float)v);
    }
}
