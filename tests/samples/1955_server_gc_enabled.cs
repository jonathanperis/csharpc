#:property ServerGarbageCollection=true
using System;
using System.Runtime;

// GCSettings.IsServerGC follows NativeAOT's compile-time ServerGarbageCollection opt-in
// (> 1 logical CPU) and ignores runtime AppContext.SetSwitch overrides.
bool multiCpu = Environment.ProcessorCount > 1;
Console.WriteLine($"match_initial={GCSettings.IsServerGC == multiCpu}");
Console.WriteLine($"switch_found={AppContext.TryGetSwitch("System.GC.Server", out var sw)}:{sw}");

AppContext.SetSwitch("System.GC.Server", false);
Console.WriteLine($"match_after_setswitch={GCSettings.IsServerGC == multiCpu}");
