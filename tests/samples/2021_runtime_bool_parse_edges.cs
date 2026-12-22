// Regression test for csrt_bool_parse stack buffer overflow, full Unicode whitespace trimming,
// null handling, and exact .NET FormatException message parity (including >160-char & non-ASCII).
Console.WriteLine(bool.Parse("\r\n\u00A0True\u2003\t"));
Console.WriteLine(bool.Parse("\v\f\u0085\u3000false\u2028"));
Console.WriteLine(bool.Parse("false\0"));
Console.WriteLine(bool.Parse("\0true"));

foreach (var bad in new[] { new string('a', 112), new string('x', 200), "caf\u00E9" })
{
    try
    {
        bool.Parse(bad);
        Console.WriteLine("UNEXPECTED");
    }
    catch (FormatException e)
    {
        Console.WriteLine($"{e.Message.Length}: {e.Message}");
    }
}

try
{
    bool.Parse(null!);
    Console.WriteLine("UNEXPECTED");
}
catch (ArgumentNullException e)
{
    Console.WriteLine(e.ParamName);
}
