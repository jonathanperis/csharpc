#:property AllowUnsafeBlocks=true
// System.Runtime.InteropServices.Java.JavaMarshal and its cross-reference value structs (#1176).
// Off Android every JavaMarshal method throws PlatformNotSupportedException (matching .NET 11);
// the value structs are served from CoreLib's IL and keep pointer-sized layouts.
#pragma warning disable CA1416
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Java;

static void Show(string name, Action action)
{
    try { action(); Console.WriteLine(name + ": ok"); }
    catch (Exception e) { Console.WriteLine(name + ": " + e.GetType().Name + ": " + e.Message); }
}

unsafe
{
    Console.WriteLine($"sizes={sizeof(ComponentCrossReference) / sizeof(nint)},{sizeof(StronglyConnectedComponent) / sizeof(nint)},{sizeof(MarkCrossReferencesArgs) / sizeof(nint)}");
    void* ctx = (void*)0x1234;
    void** ctxPtr = &ctx;
    var scc = new StronglyConnectedComponent { Count = 1, Contexts = ctxPtr };
    var ccr = new ComponentCrossReference { SourceGroupIndex = 2, DestinationGroupIndex = 3 };
    var margs = new MarkCrossReferencesArgs
    {
        ComponentCount = 1,
        Components = &scc,
        CrossReferenceCount = 1,
        CrossReferences = &ccr,
    };
    Console.WriteLine($"fields={margs.ComponentCount},{margs.Components[0].Count},{(nuint)margs.Components[0].Contexts[0]:x},{margs.CrossReferenceCount},{margs.CrossReferences[0].SourceGroupIndex},{margs.CrossReferences[0].DestinationGroupIndex}");

    Show("Initialize", () => JavaMarshal.Initialize(&OnMark));
    Show("Initialize null", () => JavaMarshal.Initialize(null));
    try { JavaMarshal.CreateReferenceTrackingHandle(new object(), ctx); Console.WriteLine("CreateReferenceTrackingHandle: ok"); }
    catch (Exception e) { Console.WriteLine("CreateReferenceTrackingHandle: " + e.GetType().Name + ": " + e.Message); }
    Show("CreateReferenceTrackingHandle null", () => JavaMarshal.CreateReferenceTrackingHandle(null!, null));
    Show("GetContext", () => JavaMarshal.GetContext(default));
    try { JavaMarshal.FinishCrossReferenceProcessing(&margs, default); Console.WriteLine("FinishCrossReferenceProcessing: ok"); }
    catch (Exception e) { Console.WriteLine("FinishCrossReferenceProcessing: " + e.GetType().Name + ": " + e.Message); }
}

[UnmanagedCallersOnly]
static unsafe void OnMark(MarkCrossReferencesArgs* margs) { }
