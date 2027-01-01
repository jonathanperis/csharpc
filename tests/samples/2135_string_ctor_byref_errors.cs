// new string(char[], int, int) validates its arguments like .NET (ArgumentNullException, then
// ArgumentOutOfRangeException with ParamName and ActualValue), and Type.MakeByRefType() on a ByRef type
// throws TypeLoadException.
using System;

static class Program
{
    static void Try(string label, Func<object> action)
    {
        try
        {
            Console.WriteLine($"{label}: {action()}");
        }
        catch (ArgumentOutOfRangeException e)
        {
            Console.WriteLine($"{label}: {e.GetType().Name} [{e.ParamName}]: {e.Message}");
        }
        catch (ArgumentException e)
        {
            Console.WriteLine($"{label}: {e.GetType().Name} [{e.ParamName}]: {e.Message}");
        }
        catch (Exception e)
        {
            Console.WriteLine($"{label}: {e.GetType().Name}: {e.Message}");
        }
    }

    static void Main()
    {
        char[] chars = "hello".ToCharArray();
        char[] none = null;
        Try("ok", () => new string(chars, 1, 3));
        Try("empty", () => new string(chars, 5, 0).Length);
        Try("neg start", () => new string(chars, -1, 2));
        Try("neg length", () => new string(chars, 1, -2));
        Try("past end", () => new string(chars, 3, 3));
        Try("start past end", () => new string(chars, 6, 0));
        Try("null", () => new string(none, 0, 0));

        Type byRef = typeof(int).MakeByRefType();
        Console.WriteLine(byRef.Name);
        Try("byref of byref", () => byRef.MakeByRefType());
    }
}
