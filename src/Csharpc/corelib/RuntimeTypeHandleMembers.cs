// RuntimeTypeHandle.CreateInstanceForAnotherGenericParameter, an internal member of System.Private.CoreLib that the framework's IL calls
// (ComparerHelpers.CreateDefaultComparer / CreateDefaultEqualityComparer, ArraySortHelper<T>.CreateArraySortHelper): "make a G<X> over
// this other type". The IL front-end lowers a call whose arguments are typeof constants to the allocation and default constructor of G<T>
// at compile time, as NativeAOT's ILC expands it (FunctionCodeGen.IlGenericInstantiation.cs). This declaration only gives the call a
// target to bind to (RuntimeType is System.Type to csharpc); a call it cannot expand at compile time ends here.
#nullable disable
using System;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.RuntimeTypeHandle")]
    internal static class RuntimeTypeHandleMembers
    {
        public static object CreateInstanceForAnotherGenericParameter(Type type, Type genericParameter) =>
            throw new NotSupportedException("RuntimeTypeHandle.CreateInstanceForAnotherGenericParameter needs typeof constants for both types: csharpc instantiates generics at compile time.");

        public static object CreateInstanceForAnotherGenericParameter(Type type, Type genericParameter1, Type genericParameter2) =>
            throw new NotSupportedException("RuntimeTypeHandle.CreateInstanceForAnotherGenericParameter needs typeof constants for all types: csharpc instantiates generics at compile time.");
    }

    internal static unsafe class DynamicInterfaceCastableRuntime
    {
        [RuntimeExport("csrt_dic_is_implemented", "csrt_dic_enable")]
        internal static bool IsInterfaceImplemented(object obj, nint interfaceMt, bool throwIfNotImplemented)
        {
            Type interfaceType = CoreIntrinsics.csrt_type_from_mt((void*)interfaceMt);
            return ((System.Runtime.InteropServices.IDynamicInterfaceCastable)obj).IsInterfaceImplemented(interfaceType.TypeHandle, throwIfNotImplemented);
        }

        [RuntimeExport("csrt_dic_get_impl", "csrt_dic_enable")]
        internal static nint GetInterfaceImplementation(object obj, nint interfaceMt)
        {
            Type interfaceType = CoreIntrinsics.csrt_type_from_mt((void*)interfaceMt);
            RuntimeTypeHandle implHandle = ((System.Runtime.InteropServices.IDynamicInterfaceCastable)obj).GetInterfaceImplementation(interfaceType.TypeHandle);
            if (implHandle.Equals(default)) return 0;
            Type implType = Type.GetTypeFromHandle(implHandle);
            if (implType == null) return 0;
            return CoreIntrinsics.csrt_type_handle(implType);
        }
    }
}
