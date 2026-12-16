#:property ServerGarbageCollection=false
using System;
using System.Runtime;

// Without ServerGarbageCollection=true, GCSettings.IsServerGC remains false even if
// AppContext.SetSwitch("System.GC.Server", true) is set at run time.
Console.WriteLine($"initial={GCSettings.IsServerGC}");
Console.WriteLine($"switch_found={AppContext.TryGetSwitch("System.GC.Server", out var sw)}:{sw}");

AppContext.SetSwitch("System.GC.Server", true);
Console.WriteLine($"after_setswitch={GCSettings.IsServerGC}");
