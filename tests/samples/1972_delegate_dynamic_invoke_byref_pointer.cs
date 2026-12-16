// Delegate.DynamicInvoke with ref/out/in parameters (including write-back, generic delegates,
// lambdas, struct/virtual/interface/multicast targets, no write-back on throw), unmanaged pointers
// (Pointer.Box, IntPtr, null, returned Pointer), and ref returns.
#nullable disable
#:property AllowUnsafeBlocks=true
using System;
using System.Reflection;

unsafe class Program
{
    struct BoxedPair
    {
        public int Sum;
        public void AddAndOut(ref int x, out int doubleSum)
        {
            x += 10;
            Sum += x;
            doubleSum = Sum * 2;
        }
    }

    interface IWorker
    {
        void Process(ref string text, out int length);
    }

    class WorkerBase : IWorker
    {
        public virtual void Process(ref string text, out int length)
        {
            text += ":base";
            length = text.Length;
        }
    }

    class WorkerDerived : WorkerBase
    {
        public override void Process(ref string text, out int length)
        {
            text += ":derived";
            length = text.Length;
        }
    }

    delegate void Mutate<T>(ref T value);
    delegate void OutRefDel(ref int a, out string b, in int c);
    delegate void StructRefOutDel(ref int x, out int doubleSum);
    delegate byte* PtrTransform(void* ptr, int* offset);
    delegate void RefPtrDel(ref void* ptr);
    delegate ref int RefIntReturn(ref int seed);
    delegate ref byte* RefPtrReturn();

    static int _slot = 5;
    static byte* _ptrSlot;

    static void MutateInt(ref int x) => x += 42;
    static void MutateString(ref string s) => s += "Mutated";
    static void Multi1(ref int x) => x += 10;
    static void Multi2(ref int x) => x *= 2;
    static void ThrowRef(ref int x) { x = 999; throw new InvalidOperationException("stop"); }
    static byte* Shift(void* ptr, int* offset) => (byte*)ptr + (nint)offset;
    static void BumpPtr(ref void* ptr) => ptr = (byte*)ptr + 1;
    static ref int GetSlotRef(ref int seed) { _slot += seed; seed = _slot; return ref _slot; }
    static ref byte* GetPtrSlotRef() => ref _ptrSlot;

    static void Expect(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{label}: no exception");
        }
        catch (TargetInvocationException ex)
        {
            Console.WriteLine($"{label}: TIE/{ex.InnerException?.GetType().Name}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{label}: {ex.GetType().Name}");
        }
    }

    static void Main()
    {
        // Generic ref delegates
        {
            Mutate<int> di = MutateInt;
            object[] a1 = [8];
            di.DynamicInvoke(a1);
            Console.WriteLine($"Mutate<int>: {a1[0]}");

            Mutate<string> ds = MutateString;
            object[] a2 = ["Hello"];
            ds.DynamicInvoke(a2);
            Console.WriteLine($"Mutate<string>: {a2[0]}");
        }

        // Multicast ref delegate, lambda ref/out/in delegate, struct & interface targets
        {
            Mutate<int> multi = Multi1;
            multi += Multi2;
            object[] ma = [5];
            multi.DynamicInvoke(ma);
            Console.WriteLine($"multicast ref: {ma[0]}");

            OutRefDel lam = (ref int a, out string b, in int c) =>
            {
                a += c;
                b = "lam=" + a;
            };
            object[] la = [3, null, 7];
            lam.DynamicInvoke(la);
            Console.WriteLine($"lambda ref/out/in: {la[0]} {la[1]} {la[2]}");

            BoxedPair pair = new BoxedPair { Sum = 1 };
            StructRefOutDel structDel = pair.AddAndOut;
            object[] sa = [4, 0];
            structDel.DynamicInvoke(sa);
            Console.WriteLine($"struct method ref/out: {sa[0]} {sa[1]}");

            IWorker worker = new WorkerDerived();
            var ifaceDel = (ActionRefOut)worker.Process;
            object[] ia = ["hi", null];
            ifaceDel.DynamicInvoke(ia);
            Console.WriteLine($"iface ref/out: {ia[0]} len={ia[1]}");
        }

        // Pointer parameters and returns in DynamicInvoke
        {
            PtrTransform pdel = Shift;
            var r1 = pdel.DynamicInvoke((IntPtr)8, (IntPtr)42);
            Console.WriteLine($"ptr IntPtr: {(nint)Pointer.Unbox(r1)}");

            var r2 = pdel.DynamicInvoke(Pointer.Box((void*)9, typeof(void*)), Pointer.Box((void*)42, typeof(int*)));
            Console.WriteLine($"ptr Pointer.Box: {(nint)Pointer.Unbox(r2)}");

            var r3 = pdel.DynamicInvoke(null, null);
            Console.WriteLine($"ptr null: isNull={r3 == null} val={(nint)Pointer.Unbox(r3)}");

            Expect("ptr wrong Pointer type", () => pdel.DynamicInvoke(Pointer.Box((void*)1, typeof(void*)), Pointer.Box((void*)2, typeof(void*))));
        }

        // Ref returns in DynamicInvoke
        {
            RefIntReturn rir = GetSlotRef;
            object[] ra = [3];
            var ret = rir.DynamicInvoke(ra);
            Console.WriteLine($"ref int ret: {ret} arg={ra[0]}");

            _ptrSlot = (byte*)77;
            RefPtrReturn rpr = GetPtrSlotRef;
            var pret = rpr.DynamicInvoke();
            Console.WriteLine($"ref byte* ret: {(nint)Pointer.Unbox(pret)} isPtr={pret is Pointer}");
        }

        // Exception handling & ref-to-pointer checks
        {
            Mutate<int> td = ThrowRef;
            object[] ta = [11];
            Expect("DynamicInvoke throw", () => td.DynamicInvoke(ta));
            Console.WriteLine($"after throw: {ta[0]}");

            RefPtrDel rpd = BumpPtr;
            Expect("ref void* IntPtr", () => rpd.DynamicInvoke([(IntPtr)8]));
            Expect("ref void* Pointer", () => rpd.DynamicInvoke([Pointer.Box((void*)8, typeof(void*))]));
            Expect("wrong arg count", () => td.DynamicInvoke(1, 2));
        }
    }

    delegate void ActionRefOut(ref string text, out int length);
}
