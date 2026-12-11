using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Alpha { public override string ToString() => "Alpha"; }
sealed class Beta { public override string ToString() => "Beta"; }

// Generic class with explicit .cctor (shared body across reference instantiations) and static field.
class SharedBox<T>
{
    public static readonly T[] Empty;
    public static int InitCount;
    public static string TypeName;

    static SharedBox()
    {
        Empty = new T[0];
        InitCount++;
        TypeName = typeof(T).Name;
    }

    public static string Describe() => $"{TypeName}:{Empty.Length}:{InitCount}";
}

static class BrokenLog
{
    public static int Attempts;
}

// Generic class whose .cctor throws: verifies TypeInitializationException message (definition name) and caching.
class BrokenBox<T>
{
    public static readonly int Value;

    static BrokenBox()
    {
        BrokenLog.Attempts++;
        throw new InvalidOperationException("boom-" + typeof(T).Name);
    }
}

// Generic class with both static field initializers and an explicit .cctor.
class CombinedInit<T>
{
    public static readonly List<string> Log = new();

    static CombinedInit()
    {
        Log.Add("cctor-" + typeof(T).Name);
    }

    public static string Summary() => string.Join(",", Log);
}

// Re-entrant cycle between two generic .cctors.
class CycleA<T>
{
    public static int Value;
    static CycleA()
    {
        Value = CycleB<T>.Value + 10;
    }
}

class CycleB<T>
{
    public static int Value;
    static CycleB()
    {
        Value = CycleA<T>.Value + 1;
    }
}

class Program
{
    static void TouchShared<T>()
    {
        Console.WriteLine($"shared:{SharedBox<T>.Describe()}");
    }

    static void TouchBroken<T>()
    {
        for (int i = 0; i < 2; i++)
        {
            try
            {
                _ = BrokenBox<T>.Value;
            }
            catch (TypeInitializationException ex)
            {
                Console.WriteLine($"tie[{i}]:{ex.Message}:{ex.InnerException?.Message}:attempts={BrokenLog.Attempts}");
            }
        }
    }

    static void Main()
    {
        // Shared generic .cctor via both direct and shared callers.
        Console.WriteLine($"direct-alpha:{SharedBox<Alpha>.Describe()}");
        TouchShared<Alpha>();
        TouchShared<Beta>();
        Console.WriteLine($"direct-beta:{SharedBox<Beta>.Describe()}");
        Console.WriteLine($"direct-int:{SharedBox<int>.Describe()}");
        Console.WriteLine($"distinct-empty:{!ReferenceEquals(SharedBox<Alpha>.Empty, SharedBox<Beta>.Empty)}");

        // RuntimeHelpers.RunClassConstructor from shared generic code.
        RunCctor<string>();
        Console.WriteLine($"after-rcc:{SharedBox<string>.InitCount}:{SharedBox<string>.TypeName}");

        // Combined field initializer + explicit .cctor.
        Console.WriteLine($"combined-alpha:{CombinedInit<Alpha>.Summary()}");
        Console.WriteLine($"combined-beta:{CombinedInit<Beta>.Summary()}");

        // Re-entrant static initialization cycle.
        Console.WriteLine($"cycle-alpha:A={CycleA<Alpha>.Value},B={CycleB<Alpha>.Value}");
        Console.WriteLine($"cycle-beta:A={CycleA<Beta>.Value},B={CycleB<Beta>.Value}");

        // Throwing .cctor: exact TypeInitializationException message + cached exception on retry.
        TouchBroken<Alpha>();
        TouchBroken<Beta>();
    }

    static void RunCctor<T>()
    {
        RuntimeHelpers.RunClassConstructor(typeof(SharedBox<T>).TypeHandle);
    }
}
