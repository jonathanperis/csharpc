// Reflection invocation (MethodInfo.Invoke, MethodInvoker, PropertyInfo.GetValue, Type.InvokeMember)
// with unmanaged pointer parameters and returns (Pointer.Box, IntPtr, null, ref-return of pointer,
// default pointer parameter, and CLR pointer-type compatibility checks).
#nullable disable
#:property AllowUnsafeBlocks=true
using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

unsafe class Program
{
    enum Tag : byte { A = 1 }
    struct Cell { public int Value; }
    ref struct SpanHolder { public int X; }

    static int* _ptrField;

    static byte* AddOffset(void* p, int offset) => (byte*)p + offset;
    static int TakeIntPtr(int* p) => (int)(nint)p;
    static byte TakeBytePtr(byte* p) => (byte)(nint)p;
    static int TakeCharPtrPtr(char** p) => (int)(nint)p;
    static int TakeCellPtr(Cell* p) => p->Value;
    static int TakeRefStructPtr(SpanHolder* p) => p->X;
    static int TakeDefaultPtr(void* p = null) => (int)(nint)p;
    static void MutatePtr(ref void* p) => p = (byte*)p + 1;
    static ref int* RefPtrProp => ref _ptrField;
    static ref int* RefPtrMethod() => ref _ptrField;

    static void Keep([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods | DynamicallyAccessedMemberTypes.NonPublicProperties)] Type t) { }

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
        Keep(typeof(Program));

        const BindingFlags S = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        // Pointer returns and IntPtr / Pointer.Box / null arguments
        {
            var add = typeof(Program).GetMethod(nameof(AddOffset), S);
            var r1 = add.Invoke(null, [(IntPtr)8, 42]);
            Console.WriteLine($"IntPtr->void*: {(nint)Pointer.Unbox(r1)} isPtr={r1 is Pointer}");

            var r2 = add.Invoke(null, [Pointer.Box((void*)9, typeof(void*)), 42]);
            Console.WriteLine($"Pointer->void*: {(nint)Pointer.Unbox(r2)}");

            var r3 = add.Invoke(null, [Pointer.Box((void*)12, typeof(int*)), 3]);
            Console.WriteLine($"int*->void*: {(nint)Pointer.Unbox(r3)}");

            var r0 = add.Invoke(null, [null, 0]);
            Console.WriteLine($"ret null ptr: isNull={r0 == null} isPtr={r0 is Pointer} val={(nint)Pointer.Unbox(r0)}");

            // Returned Pointer keeps exact declared return type (byte*): fits void* and sbyte*, not int*.
            Console.WriteLine($"byte* ret->void*: {(nint)Pointer.Unbox(add.Invoke(null, [r1, 1]))}");
            Console.WriteLine($"byte* ret->byte*: {typeof(Program).GetMethod(nameof(TakeBytePtr), S).Invoke(null, [r1])}");
            Expect("byte* ret->int*", () => typeof(Program).GetMethod(nameof(TakeIntPtr), S).Invoke(null, [r1]));
        }

        // Pointer type compatibility & mismatches
        {
            var takeInt = typeof(Program).GetMethod(nameof(TakeIntPtr), S);
            var takeByte = typeof(Program).GetMethod(nameof(TakeBytePtr), S);
            var takeCharPP = typeof(Program).GetMethod(nameof(TakeCharPtrPtr), S);

            Console.WriteLine($"uint*->int*: {takeInt.Invoke(null, [Pointer.Box((void*)17, typeof(uint*))])}");
            Console.WriteLine($"sbyte*->byte*: {takeByte.Invoke(null, [Pointer.Box((void*)19, typeof(sbyte*))])}");
            Console.WriteLine($"Tag*->byte*: {takeByte.Invoke(null, [Pointer.Box((void*)21, typeof(Tag*))])}");
            Console.WriteLine($"char**->char**: {takeCharPP.Invoke(null, [Pointer.Box((void*)85, typeof(char**))])}");
            Console.WriteLine($"char**->void*: {(nint)Pointer.Unbox(typeof(Program).GetMethod(nameof(AddOffset), S).Invoke(null, [Pointer.Box((void*)85, typeof(char**)), 5]))}");

            Expect("void*->int*", () => takeInt.Invoke(null, [Pointer.Box((void*)1, typeof(void*))]));
            Expect("byte*->int*", () => takeInt.Invoke(null, [Pointer.Box((void*)1, typeof(byte*))]));
            Expect("string->int*", () => takeInt.Invoke(null, ["bad"]));
            Expect("int->int*", () => takeInt.Invoke(null, [42]));
        }

        // Struct pointers, ref-like pointers, default pointer arg, MethodInvoker, InvokeMember
        {
            Cell cell = new Cell { Value = 33 };
            SpanHolder holder = new SpanHolder { X = 44 };
            Console.WriteLine($"Cell*: {typeof(Program).GetMethod(nameof(TakeCellPtr), S).Invoke(null, [Pointer.Box(&cell, typeof(Cell*))])}");
            Console.WriteLine($"SpanHolder*: {typeof(Program).GetMethod(nameof(TakeRefStructPtr), S).Invoke(null, [Pointer.Box(&holder, typeof(SpanHolder*))])}");
            Console.WriteLine($"default ptr: {typeof(Program).GetMethod(nameof(TakeDefaultPtr), S).Invoke(null, [Type.Missing])}");

            object arg = Pointer.Box((void*)55, typeof(int*));
            Console.WriteLine($"MethodInvoker Span: {MethodInvoker.Create(typeof(Program).GetMethod(nameof(TakeIntPtr), S)).Invoke(null, new Span<object>(ref arg))}");
            Expect("InvokeMember ptr", () => typeof(Program).InvokeMember(nameof(TakeIntPtr), BindingFlags.InvokeMethod | S, null, null, [Pointer.Box((void*)66, typeof(int*))]));
        }

        // Ref-return of pointer & ref-to-pointer parameter checks
        {
            _ptrField = (int*)1234;
            var propVal = typeof(Program).GetProperty(nameof(RefPtrProp), S).GetValue(null);
            Console.WriteLine($"ref int* prop: {(nint)Pointer.Unbox(propVal)} isPtr={propVal is Pointer}");

            _ptrField = null;
            var nullVal = typeof(Program).GetProperty(nameof(RefPtrProp), S).GetValue(null);
            Console.WriteLine($"ref int* prop null: {(nint)Pointer.Unbox(nullVal)} isPtr={nullVal is Pointer}");

            _ptrField = (int*)5678;
            var methodVal = typeof(Program).GetMethod(nameof(RefPtrMethod), S).Invoke(null, null);
            Console.WriteLine($"ref int* method: {(nint)Pointer.Unbox(methodVal)} isPtr={methodVal is Pointer}");

            var mutatePtr = typeof(Program).GetMethod(nameof(MutatePtr), S);
            Expect("ref void* IntPtr", () => mutatePtr.Invoke(null, [(IntPtr)8]));
            Expect("ref void* Pointer", () => mutatePtr.Invoke(null, [Pointer.Box((void*)8, typeof(void*))]));
        }
    }
}
