// Closed-world virtual call stubs (ModuleCodeGen.VirtualStubs.cs): RTA monomorphic dispatch,
// small polymorphic sets (including shared implementations across subclasses), fallback past the
// guard limit, generic base instantiations, exception unwinding from overrides, null checks,
// and MemberwiseClone preservation.
using System;

static class Program
{
    abstract class MonoBase
    {
        public virtual int Compute(int x) => x + 100;
    }

    sealed class UnconstructedMono : MonoBase
    {
        public override int Compute(int x) => x + 9999;
    }

    class ConstructedMono : MonoBase
    {
        public override int Compute(int x) => x * 3 + 7;
        public MonoBase Duplicate() => (MonoBase)MemberwiseClone();
    }

    abstract class Shape
    {
        public abstract int Sides();
        public virtual int Scale(int n) => n * Sides();
    }

    sealed class Circle : Shape { public override int Sides() => 0; }
    sealed class Triangle : Shape { public override int Sides() => 3; }
    class Rectangle : Shape { public override int Sides() => 4; }
    sealed class Square : Rectangle
    {
        public override int Scale(int n)
        {
            if (n < 0) throw new InvalidOperationException("neg-scale");
            return n * 4 + 1;
        }
    }

    class ManyBase
    {
        public virtual int Id() => 0;
    }
    sealed class M1 : ManyBase { public override int Id() => 1; }
    sealed class M2 : ManyBase { public override int Id() => 2; }
    sealed class M3 : ManyBase { public override int Id() => 3; }
    sealed class M4 : ManyBase { public override int Id() => 4; }
    sealed class M5 : ManyBase { public override int Id() => 5; }
    sealed class M6 : ManyBase { public override int Id() => 6; }

    abstract class GenBase<T>
    {
        public virtual string Tag() => "base:" + typeof(T).Name;
    }
    sealed class GenIntOnly : GenBase<int>
    {
        public override string Tag() => "int-only";
    }
    sealed class GenStrA : GenBase<string>
    {
        public override string Tag() => "str-A";
    }
    sealed class GenStrB : GenBase<string>
    {
        public override string Tag() => "str-B";
    }

    static int CallMono(MonoBase m, int x) => m.Compute(x);
    static int CallShape(Shape s, int n) => s.Sides() * 100 + s.Scale(n);
    static int CallMany(ManyBase m) => m.Id();
    static string CallGen<T>(GenBase<T> g) => g.Tag();
    static MonoBase? TryUnconstructed(object o) => o as UnconstructedMono;

    static void Main()
    {
        MonoBase mono = new ConstructedMono();
        // Keep UnconstructedMono referenced in casts/metadata without ever constructing it.
        if (TryUnconstructed(mono) is { } u) Console.WriteLine(u.Compute(1));
        Console.WriteLine("mono=" + CallMono(mono, 5) + "," + CallMono(((ConstructedMono)mono).Duplicate(), 6));

        Shape[] shapes = [new Circle(), new Triangle(), new Rectangle(), new Square()];
        int sum = 0;
        for (int i = 0; i < 64; i++)
            sum += CallShape(shapes[i & 3], (i % 5) + 1);
        Console.WriteLine("shapes=" + sum);

        try
        {
            CallShape(shapes[3], -1);
        }
        catch (InvalidOperationException ex)
        {
            Console.WriteLine("caught=" + ex.Message);
        }

        try
        {
            Shape? missing = null;
            CallShape(missing!, 1);
        }
        catch (NullReferenceException)
        {
            Console.WriteLine("poly-null=NullReferenceException");
        }

        try
        {
            MonoBase? missing = null;
            CallMono(missing!, 1);
        }
        catch (NullReferenceException)
        {
            Console.WriteLine("mono-null=NullReferenceException");
        }

        ManyBase[] many = [new M1(), new M2(), new M3(), new M4(), new M5(), new M6()];
        int manySum = 0;
        foreach (var m in many) manySum += CallMany(m);
        Console.WriteLine("many=" + manySum);

        GenBase<int> gi = new GenIntOnly();
        GenBase<string> gsa = new GenStrA();
        GenBase<string> gsb = new GenStrB();
        Console.WriteLine("gen=" + CallGen(gi) + "|" + CallGen(gsa) + "|" + CallGen(gsb));
    }
}
