using System;
using System.Collections.Generic;
using System.Threading;

namespace VeryLongNamespaceForCompressedMethodTableNames
{
    public interface ILongNamedGenericInterface<TFirst, TSecond>
    {
        string Describe(TFirst a, TSecond b);
    }

    public class LongNamedGenericBox<TFirst, TSecond> : ILongNamedGenericInterface<TFirst, TSecond>
    {
        public string Describe(TFirst a, TSecond b) => $"{a}:{b}";
    }

    public struct LongNamedValuePayload
    {
        public int Value;
    }

    public enum LongNamedCustomFlagsEnum
    {
        None = 0,
        Alpha = 1,
    }

    public enum OtherLongNamedCustomFlagsEnum
    {
        None = 0,
        Beta = 1,
    }

    public class VeryLongCustomDomainException : Exception
    {
        public VeryLongCustomDomainException() { }
    }

    public struct TagA { }
    public struct TagB { }
    public struct TagC { }
    public struct TagD { }
    public struct TagE { }
    public struct TagF { }
    public struct TagG { }
    public struct TagH { }
}

class Program
{
    static int TouchWarmupTypes()
    {
        // Generate > 4 KiB of long MethodTable names so the compressed MT name pool activates.
        Type[] types =
        [
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagA, VeryLongNamespaceForCompressedMethodTableNames.TagA>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagA, VeryLongNamespaceForCompressedMethodTableNames.TagB>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagA, VeryLongNamespaceForCompressedMethodTableNames.TagC>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagA, VeryLongNamespaceForCompressedMethodTableNames.TagD>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagA, VeryLongNamespaceForCompressedMethodTableNames.TagE>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagA, VeryLongNamespaceForCompressedMethodTableNames.TagF>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagA, VeryLongNamespaceForCompressedMethodTableNames.TagG>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagA, VeryLongNamespaceForCompressedMethodTableNames.TagH>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagB, VeryLongNamespaceForCompressedMethodTableNames.TagA>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagB, VeryLongNamespaceForCompressedMethodTableNames.TagB>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagB, VeryLongNamespaceForCompressedMethodTableNames.TagC>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagB, VeryLongNamespaceForCompressedMethodTableNames.TagD>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagB, VeryLongNamespaceForCompressedMethodTableNames.TagE>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagB, VeryLongNamespaceForCompressedMethodTableNames.TagF>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagB, VeryLongNamespaceForCompressedMethodTableNames.TagG>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagB, VeryLongNamespaceForCompressedMethodTableNames.TagH>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagC, VeryLongNamespaceForCompressedMethodTableNames.TagA>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagC, VeryLongNamespaceForCompressedMethodTableNames.TagB>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagC, VeryLongNamespaceForCompressedMethodTableNames.TagC>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagC, VeryLongNamespaceForCompressedMethodTableNames.TagD>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagC, VeryLongNamespaceForCompressedMethodTableNames.TagE>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagC, VeryLongNamespaceForCompressedMethodTableNames.TagF>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagC, VeryLongNamespaceForCompressedMethodTableNames.TagG>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagC, VeryLongNamespaceForCompressedMethodTableNames.TagH>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagD, VeryLongNamespaceForCompressedMethodTableNames.TagA>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagD, VeryLongNamespaceForCompressedMethodTableNames.TagB>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagD, VeryLongNamespaceForCompressedMethodTableNames.TagC>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagD, VeryLongNamespaceForCompressedMethodTableNames.TagD>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagD, VeryLongNamespaceForCompressedMethodTableNames.TagE>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagD, VeryLongNamespaceForCompressedMethodTableNames.TagF>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagD, VeryLongNamespaceForCompressedMethodTableNames.TagG>),
            typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<VeryLongNamespaceForCompressedMethodTableNames.TagD, VeryLongNamespaceForCompressedMethodTableNames.TagH>),
        ];
        int ok = 0;
        foreach (var t in types)
            if (t.FullName is not null && t.FullName.Contains("LongNamedGenericBox")) ok++;
        return ok;
    }

    static void Main()
    {
        Console.WriteLine($"warmup={TouchWarmupTypes()}");
        var box = new VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<string, int>();
        Console.WriteLine($"tostring={box}");
        Console.WriteLine($"fullname={box.GetType().FullName}");
        Console.WriteLine($"name={box.GetType().Name}");

        var arr = new VeryLongNamespaceForCompressedMethodTableNames.LongNamedValuePayload[2];
        Console.WriteLine($"arr={arr.GetType().FullName}");
        Console.WriteLine($"byref={typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedValuePayload).MakeByRefType().FullName}");
        Console.WriteLine($"mkarr={typeof(VeryLongNamespaceForCompressedMethodTableNames.VeryLongCustomDomainException).MakeArrayType().FullName}");

        // InvalidCastException formats both compressed source and destination MT names.
        try
        {
            object o = box;
            _ = (VeryLongNamespaceForCompressedMethodTableNames.LongNamedValuePayload)o;
        }
        catch (InvalidCastException ex)
        {
            Console.WriteLine($"cast_ok={ex.Message.Contains("LongNamedGenericBox") && ex.Message.Contains("LongNamedValuePayload")}");
        }

        // Custom exception default message and ToString use compressed MT name.
        var cex = new VeryLongNamespaceForCompressedMethodTableNames.VeryLongCustomDomainException();
        Console.WriteLine($"ex_msg_ok={cex.Message.Contains("VeryLongCustomDomainException")}");
        Console.WriteLine($"ex_str_ok={cex.ToString().Contains("VeryLongCustomDomainException")}");

        // Enum.HasFlag mismatch uses compressed MT names.
        try
        {
            Enum e1 = VeryLongNamespaceForCompressedMethodTableNames.LongNamedCustomFlagsEnum.Alpha;
            Enum e2 = VeryLongNamespaceForCompressedMethodTableNames.OtherLongNamedCustomFlagsEnum.Beta;
            _ = e1.HasFlag(e2);
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine($"enum_ok={ex.Message.Contains("LongNamedCustomFlagsEnum") && ex.Message.Contains("OtherLongNamedCustomFlagsEnum")}");
        }

        // Type.GetType lookup by compressed MT name.
        var found = Type.GetType("VeryLongNamespaceForCompressedMethodTableNames.LongNamedValuePayload");
        Console.WriteLine($"gettype={found == typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedValuePayload)}");

        // Concurrent resolution across threads.
        const int ThreadCount = 4;
        var names = new string[ThreadCount];
        if (OperatingSystem.IsWasi())
        {
            for (int t = 0; t < ThreadCount; t++)
                names[t] = typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<string, int>).FullName!;
        }
        else
        {
            var gate = new ManualResetEventSlim(false);
            var threads = new Thread[ThreadCount];
            for (int t = 0; t < ThreadCount; t++)
            {
                int tid = t;
                threads[t] = new Thread(() =>
                {
                    gate.Wait();
                    names[tid] = typeof(VeryLongNamespaceForCompressedMethodTableNames.LongNamedGenericBox<string, int>).FullName!;
                });
                threads[t].Start();
            }
            gate.Set();
            foreach (var th in threads) th.Join();
        }
        bool allSame = true;
        for (int t = 1; t < ThreadCount; t++)
            if (names[t] != names[0]) allSame = false;
        Console.WriteLine($"mt_same={allSame}");
    }
}
