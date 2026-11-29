using System.Runtime.InteropServices;

namespace Csharpc.Llvm;

/// <summary>
/// Textual IR parsed into the module's context (llvm-c/IRReader.h): for the few constructs the C API cannot build, such as
/// a <c>swifterror</c> alloca (CodeGen/ModuleCodeGen.SwiftCalls.cs).
/// </summary>
internal static unsafe partial class Native
{
    [LibraryImport(Lib)] public static partial int LLVMContextShouldDiscardValueNames(LLVMContextRef c);
    [LibraryImport(Lib)] public static partial nint LLVMPrintTypeToString(LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial nint LLVMGetTarget(LLVMModuleRef m);
    [LibraryImport(Lib)] public static partial nint LLVMGetDataLayoutStr(LLVMModuleRef m);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMMemoryBufferRef LLVMCreateMemoryBufferWithMemoryRangeCopy(byte* data, nuint length, string name);
    /// <summary>Takes ownership of the buffer, whatever the outcome.</summary>
    [LibraryImport(Lib)]
    public static partial int LLVMParseIRInContext(LLVMContextRef c, LLVMMemoryBufferRef buffer, out LLVMModuleRef module, out nint message);
}
