using System;
using System.Runtime.CompilerServices;

// Regression for preinit invalidation when a shared canonical generic method
// accesses a static field on a non-generic class with an explicit .cctor:
// 1. Direct canonical generic method access before any non-generic access (TestInitThisClass pattern).
// 2. Non-generic access preinitializes first, followed by canonical generic access that must
//    forbid preinit, restore runtime .cctor execution, and re-lower the non-generic caller.
class Program
{
    class DirectOnly
    {
        public static readonly string Message;

        static DirectOnly()
        {
            Message = "Hi there";
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string? Get<T>(object o)
        {
            if (o is T[])
                return Message;
            return null;
        }
    }

    class PreThenCanon
    {
        public static readonly string Greeting;

        static PreThenCanon()
        {
            Greeting = "Hello canonical";
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string DirectRead() => Greeting;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string? CanonRead<T>(object o)
        {
            if (o is T[])
                return Greeting;
            return null;
        }
    }

    static int Main()
    {
        Console.WriteLine($"direct={DirectOnly.Get<object>(new object[0])}");
        Console.WriteLine($"first={PreThenCanon.DirectRead()}");
        Console.WriteLine($"canon={PreThenCanon.CanonRead<string>(new string[0])}");
        return 0;
    }
}
