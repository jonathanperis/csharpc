// Targeted MakeGenericType / MakeGenericMethod closure across shared generics,
// canonical struct templates, GetMemberWithSameMetadataDefinitionAs cast to MethodInfo,
// and bounded recursive generic field reflection.
#nullable disable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

class Program
{
    // 1. Shared-generic MakeGenericType flow (method return + generic interface type arg).
    interface IOption<T> { }
    class Gen<T> { }
    class OptionImpl<T> : IOption<T> { }
    class OptionFactory<T>
    {
        public string Tag => typeof(T).Name;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type GetFirstArg(Type t) => t.GetGenericArguments()[0];

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string BuildOptionFactory<T>()
    {
        Type arg = GetFirstArg(typeof(T));
        Type factory = typeof(OptionFactory<>).MakeGenericType(arg);
        return (string)factory.GetProperty("Tag").GetValue(Activator.CreateInstance(factory));
    }

    // 2. Canonical struct template enabling reference-substituted MakeGenericType.
    struct BoxedPair<T> { public T Value; }
    class Holder<T>
    {
        public string Describe() => typeof(T).GetGenericArguments()[0].Name;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type MakeHolder(Type inner) => typeof(Holder<>).MakeGenericType(typeof(BoxedPair<>).MakeGenericType(inner));

    // 3. GetMemberWithSameMetadataDefinitionAs cast to MethodInfo then MakeGenericMethod.
    class TargetBox<T>
    {
        public string Echo<U>() => $"{typeof(T).Name}:{typeof(U).Name}";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string InvokeSameMetaGeneric(Type tArg, Type mArg)
    {
        Type t = typeof(TargetBox<>).MakeGenericType(tArg);
        object inst = Activator.CreateInstance(t);
        MethodInfo def = typeof(TargetBox<>).GetMethod(nameof(TargetBox<int>.Echo));
        MethodInfo closed = ((MethodInfo)t.GetMemberWithSameMetadataDefinitionAs(def)).MakeGenericMethod(mArg);
        return (string)closed.Invoke(inst, null);
    }

    // 4. Recursive generic field type (Chunk<T> -> Chunk<T[]>) stays bounded.
    class Chunk<T>
    {
        public Chunk<T[]> Next;
    }

    class Atom { }
    class Other { }
    class Third { }
    class Fourth { }
    struct LocalVal { public int X; }
    class PairFactory<T1, T2>
    {
        public string Tag => $"{typeof(T1).Name}+{typeof(T2).Name}";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type ReturnLocalVal() => typeof(LocalVal);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string MixedLocalAndNonLocal(bool useLocal)
    {
        Type vt = ReturnLocalVal();
        if (useLocal) vt = typeof(LocalVal);
        Type made = typeof(PairFactory<,>).MakeGenericType(vt, typeof(Other));
        return (string)made.GetProperty("Tag").GetValue(Activator.CreateInstance(made));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetGenericArgsViaLocal()
    {
        Type[] args = typeof(Gen<Other>).GetGenericArguments();
        Type made = typeof(OptionFactory<>).MakeGenericType(args[0]);
        return (string)made.GetProperty("Tag").GetValue(Activator.CreateInstance(made));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string MergedTypeArrayJoin(bool useGenericArgs)
    {
        Type[] args = useGenericArgs ? typeof(Gen<Other>).GetGenericArguments() : new[] { typeof(Third) };
        Type made = typeof(OptionFactory<>).MakeGenericType(args[0]);
        return (string)made.GetProperty("Tag").GetValue(Activator.CreateInstance(made));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string MergedTypeArrayLocal(bool useGenericArgs)
    {
        Type[] args = new[] { typeof(Third) };
        if (useGenericArgs) args = typeof(Gen<Other>).GetGenericArguments();
        Type made = typeof(OptionFactory<>).MakeGenericType(args[0]);
        return (string)made.GetProperty("Tag").GetValue(Activator.CreateInstance(made));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string LoopBackEdgeLocal()
    {
        Type t = typeof(Atom);
        string last = "";
        for (int i = 0; i < 2; i++)
        {
            Type made = typeof(OptionFactory<>).MakeGenericType(t);
            last = (string)made.GetProperty("Tag").GetValue(Activator.CreateInstance(made));
            t = typeof(Fourth);
        }
        return last;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string GetGenericArgsArrayLocal()
    {
        Type[] args = typeof(PairFactory<Other, Fourth>).GetGenericArguments();
        Type made = typeof(PairFactory<,>).MakeGenericType(args);
        return (string)made.GetProperty("Tag").GetValue(Activator.CreateInstance(made));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string ElementAssignedTypeArrayLocal()
    {
        Type[] arr = new Type[1];
        arr[0] = typeof(Fourth);
        Type made = typeof(OptionFactory<>).MakeGenericType(arr);
        return (string)made.GetProperty("Tag").GetValue(Activator.CreateInstance(made));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string DiamondTypeArrayLocal(bool left)
    {
        Type[] baseArr = new[] { typeof(Third), typeof(Fourth) };
        Type[] a = left ? baseArr : new[] { typeof(Atom), typeof(Other) };
        Type[] b = left ? new[] { typeof(Other), typeof(Atom) } : baseArr;
        Type[] merged = left ? a : b;
        Type made = typeof(PairFactory<,>).MakeGenericType(merged);
        return (string)made.GetProperty("Tag").GetValue(Activator.CreateInstance(made));
    }

    static void Main()
    {
        // Shared generic MakeGenericType flow
        Console.WriteLine(BuildOptionFactory<IOption<Gen<Atom>>>());

        // Canonical struct template: Holder<BoxedPair<string>> instantiated, then queried with object
        var warm = new Holder<BoxedPair<string>>();
        Console.WriteLine(warm.Describe());
        Type dynHolder = MakeHolder(typeof(object));
        Console.WriteLine(dynHolder.GetMethod("Describe").Invoke(Activator.CreateInstance(dynHolder), null));

        // GetMemberWithSameMetadataDefinitionAs -> cast to MethodInfo -> MakeGenericMethod
        Console.WriteLine(new TargetBox<Atom>().Echo<string>());
        Console.WriteLine(InvokeSameMetaGeneric(typeof(Other), typeof(object)));

        // Recursive field reflection (typeof(Chunk<byte>).GetField triggers field metadata on Chunk<T>)
        FieldInfo nextField = typeof(Chunk<byte>).GetField(nameof(Chunk<byte>.Next));
        Console.WriteLine($"{nextField.Name}:{nextField.FieldType.Name}:{nextField.FieldType.GetGenericArguments()[0].Name}");

        // GetGenericArguments() stored in local and merged with another Type[] across joins/locals
        Console.WriteLine(GetGenericArgsViaLocal());
        Console.WriteLine(MergedTypeArrayJoin(false));
        Console.WriteLine(MergedTypeArrayLocal(false));
        Console.WriteLine(LoopBackEdgeLocal());
        Console.WriteLine(GetGenericArgsArrayLocal());
        Console.WriteLine(ElementAssignedTypeArrayLocal());
        Console.WriteLine(DiamondTypeArrayLocal(true));

        // Value type reachable via both local typeof and non-local return stays constructible
        Console.WriteLine(new PairFactory<LocalVal, Atom>().Tag);
        Console.WriteLine(MixedLocalAndNonLocal(true));
    }
}
