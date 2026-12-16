// Assembly.Load closed-world parity: CoreLib match, FileLoadException on higher version, FileNotFoundException on missing assembly, neutral culture match, ArgumentException on empty name.
using System;
using System.IO;
using System.Reflection;

static void Try(string label, Func<string> f)
{
    try { Console.WriteLine($"{label}: {f()}"); }
    catch (Exception e) { Console.WriteLine($"{label}: {e.GetType().Name}"); }
}

var self = typeof(Marker).Assembly;
var selfName = self.GetName();
Try("missing", () => Assembly.Load("NoSuchAssembly_1981").GetName().Name!);
Try("corelib", () => (Assembly.Load("System.Private.CoreLib") == typeof(object).Assembly).ToString());
Try("corelib-hi-ver", () => Assembly.Load("System.Private.CoreLib, Version=99.0.0.0").GetName().Name!);
Try("self-hi-ver", () => Assembly.Load(new AssemblyName { Name = selfName.Name, Version = new Version(99, 0, 0, 0) }).GetName().Name!);
Try("self-culture-neutral", () => (Assembly.Load($"{selfName.Name}, Culture=neutral") == self).ToString());
Try("self-token", () => (Assembly.Load($"{selfName.Name}, PublicKeyToken=0102030405060708") == self).ToString());
Try("empty", () => Assembly.Load(new AssemblyName()).FullName!);

class Marker { }
