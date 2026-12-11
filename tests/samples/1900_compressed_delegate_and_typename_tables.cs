using System;
using System.Reflection;

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Parameter)]
sealed class TagAttribute : Attribute
{
    public string Label { get; }
    public TagAttribute(string label) => Label = label;
}

interface IWork { int Run(int x); }

class BaseWorker : IWork
{
    public virtual int Run(int x) => x + 1;
}

class GenericWorker<T> : BaseWorker
{
    public override int Run(int x) => x + 2;
}

class Box1<T> { }
class Box2<T, U> { }
class LongNamedGenericContainerForCompressionThresholdCheck<TFirst, TSecond, TThird> { }

struct S00 { } struct S01 { } struct S02 { } struct S03 { } struct S04 { }
struct S05 { } struct S06 { } struct S07 { } struct S08 { } struct S09 { }
struct S10 { } struct S11 { } struct S12 { } struct S13 { } struct S14 { }
struct S15 { } struct S16 { } struct S17 { } struct S18 { } struct S19 { }

class Ref00 { } class Ref01 { } class Ref02 { } class Ref03 { } class Ref04 { }
class Ref05 { } class Ref06 { } class Ref07 { } class Ref08 { } class Ref09 { }
class Ref10 { } class Ref11 { } class Ref12 { } class Ref13 { } class Ref14 { }
class Ref15 { } class Ref16 { } class Ref17 { } class Ref18 { } class Ref19 { }
class Ref20 { } class Ref21 { } class Ref22 { } class Ref23 { } class Ref24 { }
class Ref25 { } class Ref26 { } class Ref27 { } class Ref28 { } class Ref29 { }
class Ref30 { } class Ref31 { } class Ref32 { } class Ref33 { } class Ref34 { }
class Ref35 { } class Ref36 { } class Ref37 { } class Ref38 { } class Ref39 { }

class DelegateHost
{
    [Tag("m00")] public static int M00([Tag("p0")] int a, string b = "d0") => a + b.Length;
    public static int M01(int a, string b = "d1") => a + 1;
    public static int M02(int a, string b = "d2") => a + 2;
    public static int M03(int a, string b = "d3") => a + 3;
    public static int M04(int a, string b = "d4") => a + 4;
    public static int M05(int a, string b = "d5") => a + 5;
    public static int M06(int a, string b = "d6") => a + 6;
    public static int M07(int a, string b = "d7") => a + 7;
    public static int M08(int a, string b = "d8") => a + 8;
    public static int M09(int a, string b = "d9") => a + 9;
    public static int M10(int a, string b = "d10") => a + 10;
    public static int M11(int a, string b = "d11") => a + 11;
    public static int M12(int a, string b = "d12") => a + 12;
    public static int M13(int a, string b = "d13") => a + 13;
    public static int M14(int a, string b = "d14") => a + 14;
    public static int M15(int a, string b = "d15") => a + 15;
    public static int M16(int a, string b = "d16") => a + 16;
    public static int M17(int a, string b = "d17") => a + 17;
    public static int M18(int a, string b = "d18") => a + 18;
    public static int M19(int a, string b = "d19") => a + 19;
    public static int M20(int a, string b = "d20") => a + 20;
    public static int M21(int a, string b = "d21") => a + 21;
    public static int M22(int a, string b = "d22") => a + 22;
    public static int M23(int a, string b = "d23") => a + 23;
    public static int M24(int a, string b = "d24") => a + 24;
    public static int M25(int a, string b = "d25") => a + 25;
    public static int M26(int a, string b = "d26") => a + 26;
    public static int M27(int a, string b = "d27") => a + 27;
    public static int M28(int a, string b = "d28") => a + 28;
    public static int M29(int a, string b = "d29") => a + 29;
    public static int M30(int a, string b = "d30") => a + 30;
    public static int M31(int a, string b = "d31") => a + 31;
    public static int M32(int a, string b = "d32") => a + 32;
    public static int M33(int a, string b = "d33") => a + 33;
    public static int M34(int a, string b = "d34") => a + 34;
    public static int M35(int a, string b = "d35") => a + 35;
    public static int M36(int a, string b = "d36") => a + 36;
    public static int M37(int a, string b = "d37") => a + 37;
    public static int M38(int a, string b = "d38") => a + 38;
    public static int M39(int a, string b = "d39") => a + 39;
}

class Program
{
    static Func<int, int> BindVirtual(BaseWorker w) => w.Run;
    static Func<int, int> BindInterface(IWork w) => w.Run;

    static void Main()
    {
        Func<int, string, int>[] statics =
        [
            DelegateHost.M00, DelegateHost.M01, DelegateHost.M02, DelegateHost.M03, DelegateHost.M04,
            DelegateHost.M05, DelegateHost.M06, DelegateHost.M07, DelegateHost.M08, DelegateHost.M09,
            DelegateHost.M10, DelegateHost.M11, DelegateHost.M12, DelegateHost.M13, DelegateHost.M14,
            DelegateHost.M15, DelegateHost.M16, DelegateHost.M17, DelegateHost.M18, DelegateHost.M19,
            DelegateHost.M20, DelegateHost.M21, DelegateHost.M22, DelegateHost.M23, DelegateHost.M24,
            DelegateHost.M25, DelegateHost.M26, DelegateHost.M27, DelegateHost.M28, DelegateHost.M29,
            DelegateHost.M30, DelegateHost.M31, DelegateHost.M32, DelegateHost.M33, DelegateHost.M34,
            DelegateHost.M35, DelegateHost.M36, DelegateHost.M37, DelegateHost.M38, DelegateHost.M39,
        ];
        var m0 = statics[0].Method;
        var p0 = m0.GetParameters();
        var mAttr = (TagAttribute)m0.GetCustomAttributes(typeof(TagAttribute), false)[0];
        var pAttr = (TagAttribute)p0[0].GetCustomAttributes(typeof(TagAttribute), false)[0];
        Console.WriteLine($"static0: {m0.DeclaringType!.Name}.{m0.Name}({p0[0].Name}:{p0[0].ParameterType.Name},{p0[1].Name}={p0[1].DefaultValue}) attrs={mAttr.Label},{pAttr.Label}");
        var m39 = statics[39].Method;
        Console.WriteLine($"static39: {m39.DeclaringType!.Name}.{m39.Name} ret={m39.ReturnType.Name} static={m39.IsStatic} val={statics[39](3, "x")}");

        BaseWorker[] workers =
        [
            new GenericWorker<Ref00>(), new GenericWorker<Ref01>(), new GenericWorker<Ref02>(), new GenericWorker<Ref03>(), new GenericWorker<Ref04>(),
            new GenericWorker<Ref05>(), new GenericWorker<Ref06>(), new GenericWorker<Ref07>(), new GenericWorker<Ref08>(), new GenericWorker<Ref09>(),
            new GenericWorker<Ref10>(), new GenericWorker<Ref11>(), new GenericWorker<Ref12>(), new GenericWorker<Ref13>(), new GenericWorker<Ref14>(),
            new GenericWorker<Ref15>(), new GenericWorker<Ref16>(), new GenericWorker<Ref17>(), new GenericWorker<Ref18>(), new GenericWorker<Ref19>(),
            new GenericWorker<Ref20>(), new GenericWorker<Ref21>(), new GenericWorker<Ref22>(), new GenericWorker<Ref23>(), new GenericWorker<Ref24>(),
            new GenericWorker<Ref25>(), new GenericWorker<Ref26>(), new GenericWorker<Ref27>(), new GenericWorker<Ref28>(), new GenericWorker<Ref29>(),
            new GenericWorker<Ref30>(), new GenericWorker<Ref31>(), new GenericWorker<Ref32>(), new GenericWorker<Ref33>(), new GenericWorker<Ref34>(),
            new GenericWorker<Ref35>(), new GenericWorker<Ref36>(), new GenericWorker<Ref37>(), new GenericWorker<Ref38>(), new GenericWorker<Ref39>(),
            new GenericWorker<S00>(), new GenericWorker<S01>(), new GenericWorker<S02>(), new GenericWorker<S03>(), new GenericWorker<S04>(),
            new GenericWorker<S05>(), new GenericWorker<S06>(), new GenericWorker<S07>(), new GenericWorker<S08>(), new GenericWorker<S09>(),
        ];
        var vd0 = BindVirtual(workers[0]);
        var vd45 = BindVirtual(workers[45]);
        var id10 = BindInterface(workers[10]);
        Console.WriteLine($"vdel0: {vd0.Method.DeclaringType!.Name}.{vd0.Method.Name}({vd0.Method.GetParameters()[0].Name})");
        Console.WriteLine($"vdel45: {vd45.Method.DeclaringType!.Name}.{vd45.Method.Name}");
        Console.WriteLine($"idel10: {id10.Method.DeclaringType!.Name}.{id10.Method.Name}");

        Type[] genericTypes =
        [
            typeof(Box2<Ref00, S00>), typeof(Box2<Ref01, S01>), typeof(Box2<Ref02, S02>), typeof(Box2<Ref03, S03>), typeof(Box2<Ref04, S04>),
            typeof(Box2<Ref05, S05>), typeof(Box2<Ref06, S06>), typeof(Box2<Ref07, S07>), typeof(Box2<Ref08, S08>), typeof(Box2<Ref09, S09>),
            typeof(Box2<Ref10, S10>), typeof(Box2<Ref11, S11>), typeof(Box2<Ref12, S12>), typeof(Box2<Ref13, S13>), typeof(Box2<Ref14, S14>),
            typeof(Box2<Ref15, S15>), typeof(Box2<Ref16, S16>), typeof(Box2<Ref17, S17>), typeof(Box2<Ref18, S18>), typeof(Box2<Ref19, S19>),
            typeof(Box2<Ref20, Ref00>), typeof(Box2<Ref21, Ref01>), typeof(Box2<Ref22, Ref02>), typeof(Box2<Ref23, Ref03>), typeof(Box2<Ref24, Ref04>),
            typeof(Box2<Ref25, Ref05>), typeof(Box2<Ref26, Ref06>), typeof(Box2<Ref27, Ref07>), typeof(Box2<Ref28, Ref08>), typeof(Box2<Ref29, Ref09>),
            typeof(Box2<Ref30, Ref10>), typeof(Box2<Ref31, Ref11>), typeof(Box2<Ref32, Ref12>), typeof(Box2<Ref33, Ref13>), typeof(Box2<Ref34, Ref14>),
            typeof(Box2<Ref35, Ref15>), typeof(Box2<Ref36, Ref16>), typeof(Box2<Ref37, Ref17>), typeof(Box2<Ref38, Ref18>), typeof(Box2<Ref39, Ref19>),
            typeof(Box1<Box2<Ref00, S00>>), typeof(Box1<Box2<Ref01, S01>>), typeof(Box1<Box2<Ref02, S02>>), typeof(Box1<Box2<Ref03, S03>>),
            typeof(Box1<Box2<Ref04, S04>>), typeof(Box1<Box2<Ref05, S05>>), typeof(Box1<Box2<Ref06, S06>>), typeof(Box1<Box2<Ref07, S07>>),
            typeof(Box1<Box2<Ref08, S08>>), typeof(Box1<Box2<Ref09, S09>>), typeof(Box1<Box2<Ref10, S10>>), typeof(Box1<Box2<Ref11, S11>>),
            typeof(Box1<Box2<Ref12, S12>>), typeof(Box1<Box2<Ref13, S13>>), typeof(Box1<Box2<Ref14, S14>>), typeof(Box1<Box2<Ref15, S15>>),
            typeof(Box1<Box2<Ref16, S16>>), typeof(Box1<Box2<Ref17, S17>>), typeof(Box1<Box2<Ref18, S18>>), typeof(Box1<Box2<Ref19, S19>>),
            typeof(Box1<Box2<Ref20, Ref00>>), typeof(Box1<Box2<Ref21, Ref01>>), typeof(Box1<Box2<Ref22, Ref02>>), typeof(Box1<Box2<Ref23, Ref03>>),
            typeof(Box1<Box2<Ref24, Ref04>>), typeof(Box1<Box2<Ref25, Ref05>>), typeof(Box1<Box2<Ref26, Ref06>>), typeof(Box1<Box2<Ref27, Ref07>>),
            typeof(Box1<Box2<Ref28, Ref08>>), typeof(Box1<Box2<Ref29, Ref09>>), typeof(Box1<Box2<Ref30, Ref10>>), typeof(Box1<Box2<Ref31, Ref11>>),
            typeof(Box1<Box2<Ref32, Ref12>>), typeof(Box1<Box2<Ref33, Ref13>>), typeof(Box1<Box2<Ref34, Ref14>>), typeof(Box1<Box2<Ref35, Ref15>>),
            typeof(Box1<Box2<Ref36, Ref16>>), typeof(Box1<Box2<Ref37, Ref17>>), typeof(Box1<Box2<Ref38, Ref18>>), typeof(Box1<Box2<Ref39, Ref19>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref00, S00, Box1<Ref01>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref01, S01, Box1<Ref02>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref02, S02, Box1<Ref03>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref03, S03, Box1<Ref04>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref04, S04, Box1<Ref05>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref05, S05, Box1<Ref06>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref06, S06, Box1<Ref07>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref07, S07, Box1<Ref08>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref08, S08, Box1<Ref09>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref09, S09, Box1<Ref10>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref10, S10, Box1<Ref11>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref11, S11, Box1<Ref12>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref12, S12, Box1<Ref13>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref13, S13, Box1<Ref14>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref14, S14, Box1<Ref15>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref15, S15, Box1<Ref16>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref16, S16, Box1<Ref17>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref17, S17, Box1<Ref18>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref18, S18, Box1<Ref19>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref19, S19, Box1<Ref20>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref20, S00, Box2<Ref21, S01>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref21, S01, Box2<Ref22, S02>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref22, S02, Box2<Ref23, S03>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref23, S03, Box2<Ref24, S04>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref24, S04, Box2<Ref25, S05>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref25, S05, Box2<Ref26, S06>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref26, S06, Box2<Ref27, S07>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref27, S07, Box2<Ref28, S08>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref28, S08, Box2<Ref29, S09>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref29, S09, Box2<Ref30, S10>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref30, S10, Box2<Ref31, S11>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref31, S11, Box2<Ref32, S12>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref32, S12, Box2<Ref33, S13>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref33, S13, Box2<Ref34, S14>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref34, S14, Box2<Ref35, S15>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref35, S15, Box2<Ref36, S16>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref36, S16, Box2<Ref37, S17>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref37, S17, Box2<Ref38, S18>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref38, S18, Box2<Ref39, S19>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Ref39, S19, Box2<Ref00, S00>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref00>, Box1<Ref01>, Box2<Ref02, S00>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref01>, Box1<Ref02>, Box2<Ref03, S01>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref02>, Box1<Ref03>, Box2<Ref04, S02>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref03>, Box1<Ref04>, Box2<Ref05, S03>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref04>, Box1<Ref05>, Box2<Ref06, S04>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref05>, Box1<Ref06>, Box2<Ref07, S05>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref06>, Box1<Ref07>, Box2<Ref08, S06>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref07>, Box1<Ref08>, Box2<Ref09, S07>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref08>, Box1<Ref09>, Box2<Ref10, S08>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref09>, Box1<Ref10>, Box2<Ref11, S09>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref10>, Box1<Ref11>, Box2<Ref12, S10>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref11>, Box1<Ref12>, Box2<Ref13, S11>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref12>, Box1<Ref13>, Box2<Ref14, S12>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref13>, Box1<Ref14>, Box2<Ref15, S13>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref14>, Box1<Ref15>, Box2<Ref16, S14>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref15>, Box1<Ref16>, Box2<Ref17, S15>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref16>, Box1<Ref17>, Box2<Ref18, S16>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref17>, Box1<Ref18>, Box2<Ref19, S17>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref18>, Box1<Ref19>, Box2<Ref20, S18>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box1<Ref19>, Box1<Ref20>, Box2<Ref21, S19>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref00, S00>, Box2<Ref01, S01>, Box2<Ref02, S02>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref03, S03>, Box2<Ref04, S04>, Box2<Ref05, S05>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref06, S06>, Box2<Ref07, S07>, Box2<Ref08, S08>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref09, S09>, Box2<Ref10, S10>, Box2<Ref11, S11>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref12, S12>, Box2<Ref13, S13>, Box2<Ref14, S14>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref15, S15>, Box2<Ref16, S16>, Box2<Ref17, S17>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref18, S18>, Box2<Ref19, S19>, Box2<Ref20, S00>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref21, S01>, Box2<Ref22, S02>, Box2<Ref23, S03>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref24, S04>, Box2<Ref25, S05>, Box2<Ref26, S06>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref27, S07>, Box2<Ref28, S08>, Box2<Ref29, S09>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref30, S10>, Box2<Ref31, S11>, Box2<Ref32, S12>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref33, S13>, Box2<Ref34, S14>, Box2<Ref35, S15>>),
            typeof(LongNamedGenericContainerForCompressionThresholdCheck<Box2<Ref36, S16>, Box2<Ref37, S17>, Box2<Ref38, S18>>),
        ];
        Console.WriteLine($"tnCount={genericTypes.Length}");
        Console.WriteLine($"tn0={genericTypes[0].FullName!.StartsWith("Box2`2[[Ref00,") && genericTypes[0].FullName!.Contains("[S00,")}");
        Console.WriteLine($"tn40={genericTypes[40].FullName!.StartsWith("Box1`1[[Box2`2[[Ref00,")}");
        Console.WriteLine($"tnLast={genericTypes[^1].FullName!.StartsWith("LongNamedGenericContainerForCompressionThresholdCheck`3[[Box2`2[[Ref36,")}");
        Console.WriteLine($"openParam={typeof(Box1<>).GetGenericArguments()[0].FullName is null}");
    }
}
