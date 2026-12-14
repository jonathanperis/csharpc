using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading;

namespace ReflectionTrimAndUpstream
{
    public class ParamlessOnly
    {
        public string Tag { get; }
        public ParamlessOnly() { Tag = "default"; }
        public ParamlessOnly(int a, string b) { Tag = $"{a}:{b}"; }
    }

    public class NoParamless
    {
        public int Value { get; }
        public NoParamless(int value) { Value = value; }
    }

    public class UpgradedCtors
    {
        public string Label { get; }
        public UpgradedCtors(int x) { Label = "int:" + x; }
        public UpgradedCtors() { Label = "empty"; }
    }

    public interface IWorker
    {
        string Work(int n);
    }

    public class BaseEntity : IWorker
    {
        public int Id { get; set; }
        public virtual string Work(int n) => $"base:{n}";
        public string SharedHelper() => "shared";
        public event Action<int>? Changed;
        public void Raise(int v) => Changed?.Invoke(v);
    }

    public class DerivedA : BaseEntity
    {
        public string Name { get; set; } = "";
        public override string Work(int n) => $"A:{n}";
    }

    public class DerivedB : BaseEntity
    {
        public override string Work(int n) => $"B:{n}";
    }

    public class DerivedC : DerivedA
    {
        public int Extra { get; set; }
    }

    public static class Program
    {
        private static object? CreateParamless([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type t)
        {
            var ctor = t.GetConstructor(Type.EmptyTypes);
            if (ctor is null) return null;
            return Activator.CreateInstance(t);
        }

        private static int CountAllPublicCtors([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type t)
            => t.GetConstructors().Length;

        private static string InspectEntity<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicEvents)] T>()
        {
            var t = typeof(T);
            var props = t.GetProperties();
            Array.Sort(props, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            var ev = t.GetEvent("Changed");
            var m = t.GetMethod("SharedHelper");
            var obj = Activator.CreateInstance(t)!;
            var res = m?.Invoke(obj, null);
            return $"{t.Name}:props={string.Join(",", Array.ConvertAll(props, p => p.Name))}:ev={ev?.Name}:shared={res}";
        }

        public static void Main()
        {
            // 1. PublicParameterlessConstructor (0x1) vs PublicConstructors (0x3)
            var p1 = (ParamlessOnly?)CreateParamless(typeof(ParamlessOnly));
            Console.WriteLine($"paramless:{p1?.Tag}");
            var pNone = CreateParamless(typeof(NoParamless));
            Console.WriteLine($"noparamless:{pNone is null}");

            // Upgrading a type from 0x1 to 0x3 preserves declaration order and all public constructors
            var up0 = (UpgradedCtors?)CreateParamless(typeof(UpgradedCtors));
            int upCount = CountAllPublicCtors(typeof(UpgradedCtors));
            var up1 = (UpgradedCtors?)typeof(UpgradedCtors).GetConstructor(new[] { typeof(int) })?.Invoke(new object[] { 7 });
            Console.WriteLine($"upgraded:{up0?.Label}:{upCount}:{up1?.Label}");

            // 2. Reflection hierarchy + inherited methods/properties/events + Delegate.Method (static + virtual)
            Console.WriteLine(InspectEntity<BaseEntity>());
            Console.WriteLine(InspectEntity<DerivedA>());
            Console.WriteLine(InspectEntity<DerivedB>());
            Console.WriteLine(InspectEntity<DerivedC>());

            IWorker w1 = new DerivedA();
            IWorker w2 = new DerivedB();
            Func<int, string> d1 = w1.Work;
            Func<int, string> d2 = w2.Work;
            Console.WriteLine($"del:{d1.Method.DeclaringType?.Name}.{d1.Method.Name}={d1(3)};{d2.Method.DeclaringType?.Name}.{d2.Method.Name}={d2(4)}");

            // 3. Upstream ArraySegment<T>
            var arr = new[] { 10, 20, 30, 40, 50 };
            var seg = new ArraySegment<int>(arr, 1, 3);
            var sliced = seg.Slice(1, 2);
            var sum = 0;
            foreach (var x in sliced) sum += x;
            Console.WriteLine($"seg:{seg.Count}:{sliced.Count}:{sum}:{ArraySegment<int>.Empty.Count}");

            // 4. Lazy<T> and upstream LazyInitializer
            int calls = 0;
            var lazy = new Lazy<string>(() => { calls++; return "computed"; });
            Console.WriteLine($"lazy-before:{lazy.IsValueCreated}:{lazy}");
            Console.WriteLine($"lazy-after:{lazy.Value}:{lazy.IsValueCreated}:{calls}");
            string? target = null;
            LazyInitializer.EnsureInitialized(ref target, () => "init");
            object? objLock = null;
            bool initialized = false;
            int val = 0;
            LazyInitializer.EnsureInitialized(ref val, ref initialized, ref objLock, () => 42);
            Console.WriteLine($"lazyinit:{target}:{val}:{initialized}");

            // 5. Upstream Tuple, TupleExtensions, and ValueTuple.Create
            var t3 = Tuple.Create(1, "two", true);
            var (i1, s2, b3) = t3;
            var vt = t3.ToValueTuple();
            var vt2 = ValueTuple.Create(10, "ten");
            Console.WriteLine($"tuple:{t3}:{i1}:{s2}:{b3}:{vt == (1, "two", true)}:{vt2.Item1}:{vt2.Item2}");

            // 6. Upstream System.Collections.Comparer
            Console.WriteLine($"cmp:{Math.Sign(Comparer.DefaultInvariant.Compare(1, 2))}:{Math.Sign(Comparer.DefaultInvariant.Compare("b", "a"))}:{Math.Sign(Comparer.DefaultInvariant.Compare(null, 5))}");
        }
    }
}
