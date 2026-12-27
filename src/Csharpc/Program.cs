using Csharpc.Driver;

try
{
    CompilerOptions? options;
    bool exitEarly;
    try
    {
        options = CompilerOptions.Parse(args, out exitEarly);
    }
    catch (ArgumentException e)
    {
        Console.Error.WriteLine($"csharpc: {e.Message}\n\n{CompilerOptions.Usage}");
        return 2;
    }
    if (exitEarly || options is null) return 0;
    return new Compiler(options).Run();
}
catch (Exception e) when (e is InvalidOperationException or FileNotFoundException or DllNotFoundException or IOException)
{
    Console.Error.WriteLine($"csharpc: {e.Message}");
    return 1;
}
