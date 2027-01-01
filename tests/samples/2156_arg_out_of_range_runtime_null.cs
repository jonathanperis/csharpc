using System;

class Program
{
    static void Show(string label, ArgumentOutOfRangeException ex) =>
        Console.WriteLine($"{label}:[{ex.Message.ReplaceLineEndings("\\n")}]");

    static void Main()
    {
        object? nullObj = null;
        string? nullStr = null;
        int? nullInt = null;
        object? boxedInt = 42;
        int? hasInt = 7;

        Show("null_lit", new ArgumentOutOfRangeException("p", null, "msg"));
        Show("null_obj", new ArgumentOutOfRangeException("p", nullObj, "msg"));
        Show("null_str", new ArgumentOutOfRangeException("p", nullStr, "msg"));
        Show("null_int", new ArgumentOutOfRangeException("p", nullInt, "msg"));
        Show("empty_str", new ArgumentOutOfRangeException("p", "", "msg"));
        Show("str", new ArgumentOutOfRangeException("p", "abc", "msg"));
        Show("boxed_int", new ArgumentOutOfRangeException("p", boxedInt, "msg"));
        Show("has_int", new ArgumentOutOfRangeException("p", hasInt, "msg"));
    }
}
