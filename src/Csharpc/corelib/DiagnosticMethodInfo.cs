// System.Diagnostics.DiagnosticMethodInfo: describes a StackFrame or Delegate target method
// without pulling reflection metadata into the binary, returning null when stack-trace metadata
// is stripped.
#nullable disable
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [Shadows("System.Diagnostics.DiagnosticMethodInfo")]
    public sealed unsafe class DiagnosticMethodInfoImpl
    {
        private readonly string _name;
        private readonly string _declaringTypeName;
        private readonly string _declaringAssemblyName;

        private DiagnosticMethodInfoImpl(string name, string declaringTypeName, string declaringAssemblyName)
        {
            _name = name;
            _declaringTypeName = declaringTypeName;
            _declaringAssemblyName = declaringAssemblyName;
        }

        public string Name => _name;
        public string DeclaringTypeName => _declaringTypeName;
        public string DeclaringAssemblyName => _declaringAssemblyName;

        [DllImport("__Internal", EntryPoint = "csrt_trace_frame_dmi")]
        private static extern nint TraceFrameDmiPtr(int methodIdx, int field);

        [DllImport("__Internal", EntryPoint = "csrt_trace_delegate_dmi")]
        private static extern int TraceDelegateDmi(byte* methodRecord, out nint namePtr, out nint declaringTypePtr, out nint declaringMt);

        internal static string TraceFrameDmi(int methodIdx, int field) =>
            methodIdx < 0 ? null : Marshal.PtrToStringUTF8(TraceFrameDmiPtr(methodIdx, field));

        public static System.Diagnostics.DiagnosticMethodInfo Create(Delegate @delegate)
        {
            if (@delegate == null) throw new ArgumentNullException("delegate");
            if (!StackTraceImpl.IsSupported || !StackFrameImpl.HasTraceMetadata()) return null;

            nint fn = CoreIntrinsics.DelegateFunction(@delegate);
            if (fn == 0) return null;
            byte* record = CoreIntrinsics.csrt_reflection_delegate_method(fn, CoreIntrinsics.DelegateMethodTableAddress());
            if (record == null)
            {
                object target = CoreIntrinsics.DelegateTargetObject(@delegate);
                if (target != null)
                    record = CoreIntrinsics.csrt_reflection_virtual_delegate_method(target, fn, CoreIntrinsics.VirtualDelegateMethodTableAddress());
            }
            if (record == null) return null;
            if (TraceDelegateDmi(record, out nint namePtr, out nint rawTypePtr, out nint declaringMt) == 0) return null;

            string name = Marshal.PtrToStringUTF8(namePtr) ?? "";
            string declaringType = StripGenericArguments(Marshal.PtrToStringUTF8(rawTypePtr) ?? "");
            string assemblyName = declaringMt != 0
                ? (CoreIntrinsics.csrt_type_from_mt((void*)declaringMt)?.Assembly?.FullName ?? "")
                : "";
            return (System.Diagnostics.DiagnosticMethodInfo)(object)new DiagnosticMethodInfoImpl(name, declaringType, assemblyName);
        }

        public static System.Diagnostics.DiagnosticMethodInfo Create(StackFrame frame)
        {
            if (frame == null) throw new ArgumentNullException("frame");
            if (!StackTraceImpl.IsSupported || !StackFrameImpl.HasTraceMetadata()) return null;

            var sf = (StackFrameImpl)(object)frame;
            int idx = sf.MethodIndex;
            if (idx < 0) return null;
            string name = TraceFrameDmi(idx, 0);
            if (name == null) return null;
            string declaringType = TraceFrameDmi(idx, 1) ?? "";
            string assemblyName = TraceFrameDmi(idx, 2) ?? "";
            return (System.Diagnostics.DiagnosticMethodInfo)(object)new DiagnosticMethodInfoImpl(name, declaringType, assemblyName);
        }

        private static string StripGenericArguments(string rawType)
        {
            for (int i = 0; i < rawType.Length; i++)
            {
                if (rawType[i] == '[' && i + 1 < rawType.Length && rawType[i + 1] != ']' && rawType[i + 1] != ',')
                    return rawType.Substring(0, i);
            }
            return rawType;
        }
    }
}
