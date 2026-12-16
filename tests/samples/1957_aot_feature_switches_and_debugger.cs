#:property DebuggerSupport=true
#:property EventSourceSupport=true
#:property UseSizeOptimizedLinq=false
using System;

// Explicit #:property feature switches propagate identically across source and IL runtimeconfigs.
Console.WriteLine($"debugger={AppContext.TryGetSwitch("System.Diagnostics.Debugger.IsSupported", out var dbg)}:{dbg}");
Console.WriteLine($"events={AppContext.TryGetSwitch("System.Diagnostics.Tracing.EventSource.IsSupported", out var evt)}:{evt}");
Console.WriteLine($"linq_size_opt={AppContext.TryGetSwitch("System.Linq.Enumerable.IsSizeOptimized", out var linq)}:{linq}");
Console.WriteLine($"gc_server={AppContext.TryGetSwitch("System.GC.Server", out var gc)}:{gc}");
