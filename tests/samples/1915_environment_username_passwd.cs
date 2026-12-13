// Environment.UserName on Unix is the password database's name for the effective user, not $USER (.env sets it to a name no
// account has): .NET reads getpwuid_r and never the variable, so unsetting it changes nothing either. On Windows the name comes
// from GetUserNameW, which ignores USER too.
using System;

static class Program
{
    static void Main()
    {
        string name = Environment.UserName;
        Console.WriteLine(name == Environment.GetEnvironmentVariable("USER"));
        Console.WriteLine(name.IndexOf('\0') < 0);
        Environment.SetEnvironmentVariable("USER", null);
        Console.WriteLine(Environment.UserName == name);
    }
}
