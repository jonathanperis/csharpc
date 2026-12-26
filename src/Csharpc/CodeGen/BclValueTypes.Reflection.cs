using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>
/// System.Type reflection over the compile-time metadata (ModuleCodeGen.TypeInfo.cs, src/runtime/type.c):
/// predicates, BaseType, generic arguments, assignability, AssemblyQualifiedName, Type.Assembly.
/// Members not listed here stay "not supported by csharpc yet" compile errors (MakeGenericType,
/// GetMethods, GetProperties, ...).
/// </summary>
internal static partial class BclValueTypes
{
    private static void AddReflectionMethods(Dictionary<string, BclHandler> t)
    {
        const string Type = "System.Type";
        LLVMValueRef Table(FunctionCodeGen g) => g.Module.TypeInfoTable();
        LLVMValueRef TypeResult(FunctionCodeGen g, string fn, LLVMValueRef self) =>
            Rt(g, fn, g.Llvm.Ptr, (self, g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));

        foreach (var (property, mask) in ModuleCodeGen.TypeFlagProperties)
            t[$"{Type}.get_{property}()"] = (g, _, self, _, _) => g.KnownTypeFlag(self, mask) ??
                Rt(g, "csrt_type_flag", g.Llvm.I1, (self, g.Llvm.Ptr), (Table(g), g.Llvm.Ptr), (g.Llvm.ConstUInt(g.Llvm.I64, mask), g.Llvm.I64));
        t[$"{Type}.get_IsByRef()"] = (g, _, self, _, _) => Rt(g, "csrt_type_is_byref", g.Llvm.I1, (self, g.Llvm.Ptr));
        t[$"{Type}.get_IsFunctionPointer()"] = (g, _, self, _, _) =>
            Rt(g, "csrt_type_is_function_pointer", g.Llvm.I1, (self, g.Llvm.Ptr));
        t[$"{Type}.get_IsUnmanagedFunctionPointer()"] = (g, _, self, _, _) =>
            Rt(g, "csrt_type_is_unmanaged_function_pointer", g.Llvm.I1, (self, g.Llvm.Ptr));
        t[$"{Type}.GetFunctionPointerReturnType()"] = (g, _, self, _, _) =>
            Rt(g, "csrt_type_fnptr_return_type", g.Llvm.Ptr, (self, g.Llvm.Ptr), (g.Module.FunctionPointerTable(), g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));
        t[$"{Type}.GetFunctionPointerParameterTypes()"] = (g, _, self, _, _) =>
        {
            var array = Rt(g, "csrt_type_fnptr_parameter_types", g.Llvm.Ptr, (self, g.Llvm.Ptr), (g.Module.FunctionPointerTable(), g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));
            g.TagArray(array, g.Module.Compilation.GetTypeByMetadataName(Type)!);
            return array;
        };
        t[$"{Type}.GetFunctionPointerCallingConventions()"] = (g, _, self, _, _) =>
        {
            var array = Rt(g, "csrt_type_fnptr_calling_conventions", g.Llvm.Ptr, (self, g.Llvm.Ptr));
            g.TagArray(array, g.Module.Compilation.GetTypeByMetadataName(Type)!);
            return array;
        };
        // Kinds of types csharpc never creates Type objects for: COM objects, remoting, signature types.
        foreach (var property in new[] { "IsCOMObject", "IsContextful", "IsMarshalByRef", "IsSignatureType" })
            t[$"{Type}.get_{property}()"] = (g, _, self, _, _) => { g.NullCheck(self); return g.Llvm.False; };

        // object.GetHashCode's slot: csrt_type_get_hash_code for csharpc's Type objects, a Type subclass's own override otherwise.
        t[$"{Type}.GetHashCode()"] = (g, _, self, _, _) => { g.NullCheck(self); return g.VirtualCall(g.ObjectGetHashCode, self, [self]); };
        t[$"{Type}.get_Attributes()"] = (g, _, self, _, _) => Rt(g, "csrt_type_attributes", g.Llvm.I32, (self, g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));
        t[$"{Type}.get_BaseType()"] = (g, _, self, _, _) => TypeResult(g, "csrt_type_base", self);
        t[$"{Type}.GetElementType()"] = (g, _, self, _, _) => TypeResult(g, "csrt_type_element", self);
        t[$"{Type}.GetEnumUnderlyingType()"] = (g, _, self, _, _) => TypeResult(g, "csrt_type_enum_underlying", self);
        t[$"{Type}.get_DeclaringType()"] = t["System.Reflection.MemberInfo.get_DeclaringType()"] =
            (g, _, self, _, _) => TypeResult(g, "csrt_type_declaring", self);
        t[$"{Type}.GetGenericTypeDefinition()"] = (g, _, self, _, _) => TypeResult(g, "csrt_type_generic_definition", self);
        t[$"{Type}.get_UnderlyingSystemType()"] = (g, _, self, _, _) => { g.NullCheck(self); return self; };
        // Only the runtime's assembly loader sets it (csharpc loads no assemblies at run time): null.
        t["System.IO.FileNotFoundException.get_FusionLog()"] = (g, _, self, _, _) => { g.NullCheck(self); return LlvmContext.Null(g.Llvm.Ptr); };
        BclHandler arguments(bool constructedOnly) => (g, _, self, _, _) =>
        {
            var array = Rt(g, "csrt_type_generic_arguments", g.Llvm.Ptr, (self, g.Llvm.Ptr), (Table(g), g.Llvm.Ptr),
                (constructedOnly ? g.Llvm.True : g.Llvm.False, g.Llvm.I1));
            g.TagArray(array, g.Module.Compilation.GetTypeByMetadataName(Type)!);
            return array;
        };
        t[$"{Type}.GetGenericArguments()"] = arguments(false);
        t[$"{Type}.get_GenericTypeArguments()"] = arguments(true);
        t[$"{Type}.GetInterfaces()"] = (g, _, self, _, _) =>
        {
            g.Module.NoteGetInterfaces();
            var array = Rt(g, "csrt_type_interfaces", g.Llvm.Ptr, (self, g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));
            g.TagArray(array, g.Module.Compilation.GetTypeByMetadataName(Type)!);
            return array;
        };
        // Type.FindInterfaces: GetInterfaces filtered by the delegate, in its order (RuntimeType's; TraceLogging finds IEnumerable<T> with it).
        t[$"{Type}.FindInterfaces(System.Reflection.TypeFilter, object)"] = (g, _, self, a, _) =>
        {
            g.Module.NoteGetInterfaces();
            return g.CallCoreLib("ReflectionRuntime", "FindInterfaces", [self, .. a]);
        };
        t[$"{Type}.GetInterfaceMap(System.Type)"] = (g, _, self, a, _) =>
        {
            g.Module.NoteGetInterfaces();
            var table = g.Builder.Cast(LLVMOpcode.PtrToInt, g.Module.InterfaceMapTable(), g.Types.NativeInt);
            return g.CallCoreLib("ReflectionRuntime", "GetInterfaceMap", self, a[0], table);
        };
        t[$"{Type}.GetArrayRank()"] = (g, _, self, _, _) =>
            Rt(g, "csrt_type_array_rank", g.Llvm.I32, (self, g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));
        t[$"{Type}.get_GenericParameterPosition()"] = (g, _, self, _, _) =>
            Rt(g, "csrt_type_generic_parameter_position", g.Llvm.I32, (self, g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));

        BclHandler relation(string fn) => (g, _, self, a, _) =>
            Rt(g, fn, g.Llvm.I1, (self, g.Llvm.Ptr), (a[0], g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));
        t[$"{Type}.IsAssignableFrom(System.Type)"] = relation("csrt_type_is_assignable_from");
        t["System.Reflection.TypeInfo.IsAssignableFrom(System.Reflection.TypeInfo)"] = relation("csrt_type_is_assignable_from");
        t[$"{Type}.IsAssignableTo(System.Type)"] = relation("csrt_type_is_assignable_to");
        t[$"{Type}.IsInstanceOfType(object)"] = relation("csrt_type_is_instance_of");
        t[$"{Type}.IsSubclassOf(System.Type)"] = relation("csrt_type_is_subclass_of");
        t["System.Nullable.GetUnderlyingType(System.Type)"] = (g, _, _, a, _) => TypeResult(g, "csrt_type_nullable_underlying", a[0]);

        // Type.FullName differs from ToString() for generic instantiations (assembly-qualified type
        // arguments) and generic parameters (null): a small table of just those types.
        t[$"{Type}.get_FullName()"] = (g, _, self, _, _) =>
            Rt(g, "csrt_type_full_name_of", g.Llvm.Ptr, (self, g.Llvm.Ptr), (g.Module.TypeNameTable(), g.Llvm.Ptr));
        t[$"{Type}.get_AssemblyQualifiedName()"] = (g, _, self, _, _) => Rt(g, "csrt_type_assembly_qualified_name", g.Llvm.Ptr,
            (self, g.Llvm.Ptr), (Table(g), g.Llvm.Ptr), (g.Module.TypeNameTable(), g.Llvm.Ptr));

        // Member reflection over compile-time metadata (ModuleCodeGen.Reflection.cs, corelib/Reflection/Members.cs).
        BclHandler core(string method) => (g, _, self, a, _) => g.CallCoreLib("ReflectionRuntime", method, [self, .. a]);
        t["System.Reflection.TypeInfo.get_GenericTypeParameters()"] = core("GenericTypeParameters");
        t["System.Reflection.TypeInfo.get_ImplementedInterfaces()"] = t[$"{Type}.GetInterfaces()"];
        t["System.Reflection.TypeInfo.GetDeclaredMethods(string)"] = core("GetDeclaredMethods");
        t["System.Reflection.TypeInfo.GetDeclaredMethod(string)"] = core("GetDeclaredMethod");
        t["System.Reflection.TypeInfo.get_DeclaredConstructors()"] = (g, m, self, a, at) =>
        {
            // typeof(X).GetTypeInfo().DeclaredConstructors keeps X's constructors (a property, so the call-site hook doesn't see it).
            if (at is Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation
                { Instance: Microsoft.CodeAnalysis.Operations.IInvocationOperation { TargetMethod.Name: "GetTypeInfo", Arguments: [{ Value: Microsoft.CodeAnalysis.Operations.ITypeOfOperation known }] } })
                g.Module.MarkDynamicallyAccessed(g.S(known.TypeOperand), ModuleCodeGen.DamConstructors);
            return core("DeclaredConstructors")(g, m, self, a, at);
        };
        t[$"{Type}.get_DefaultBinder()"] = (g, _, _, _, _) => g.CallCoreLib("ReflectionRuntime", "GetDefaultBinder");
        t[$"{Type}.GetConstructors()"] = core("GetConstructorsAll");
        t[$"{Type}.GetConstructors(System.Reflection.BindingFlags)"] = core("GetConstructorsFlags");
        t[$"{Type}.GetConstructor(System.Type[])"] = core("GetConstructorTypes");
        t[$"{Type}.GetConstructor(System.Reflection.BindingFlags, System.Type[])"] = core("GetConstructorFlagsTypes");
        t[$"{Type}.GetConstructor(System.Reflection.BindingFlags, System.Reflection.Binder, System.Type[], System.Reflection.ParameterModifier[])"] = core("GetConstructor");
        t[$"{Type}.GetMethods()"] = core("GetMethodsAll");
        t[$"{Type}.GetMethods(System.Reflection.BindingFlags)"] = core("GetMethodsFlags");
        t[$"{Type}.GetMethod(string)"] = core("GetMethodName");
        t[$"{Type}.GetMethod(string, System.Reflection.BindingFlags)"] = core("GetMethodNameFlags");
        t[$"{Type}.GetMethod(string, System.Type[])"] = core("GetMethodNameTypes");
        t[$"{Type}.GetMethod(string, System.Reflection.BindingFlags, System.Type[])"] = core("GetMethodNameFlagsTypes");
        BclHandler propertyLookup(string method) => (g, _, self, a, _) => g.CallCoreLib("PropertyReflection", method, [self, .. a]);
        t[$"{Type}.GetProperties()"] = propertyLookup("GetPropertiesAll");
        t[$"{Type}.GetProperties(System.Reflection.BindingFlags)"] = propertyLookup("GetPropertiesFlags");
        t[$"{Type}.GetProperty(string)"] = propertyLookup("GetPropertyName");
        t[$"{Type}.GetProperty(string, System.Reflection.BindingFlags)"] = propertyLookup("GetPropertyNameFlags");
        t[$"{Type}.GetProperty(string, System.Type)"] = propertyLookup("GetPropertyNameReturn");
        t[$"{Type}.GetProperty(string, System.Type, System.Type[])"] = propertyLookup("GetPropertyNameReturnTypes");
        t[$"{Type}.GetProperty(string, System.Reflection.BindingFlags, System.Reflection.Binder, System.Type, System.Type[], System.Reflection.ParameterModifier[])"] = propertyLookup("GetPropertyFull");
        BclHandler fieldLookup(string method) => (g, _, self, a, _) => g.CallCoreLib("FieldReflection", method, [self, .. a]);
        t[$"{Type}.GetFields()"] = fieldLookup("GetFieldsAll");
        t[$"{Type}.GetFields(System.Reflection.BindingFlags)"] = fieldLookup("GetFieldsFlags");
        t[$"{Type}.GetField(string)"] = fieldLookup("GetFieldName");
        t[$"{Type}.GetField(string, System.Reflection.BindingFlags)"] = fieldLookup("GetFieldNameFlags");
        // Nested types are kept for the types whose nested types reach an annotated location (ModuleCodeGen.NestedTypes.cs).
        BclHandler nestedLookup(string method) => (g, _, self, a, _) => g.CallCoreLib("NestedTypeReflection", method, [self, .. a]);
        t[$"{Type}.GetNestedType(string)"] = nestedLookup("GetNestedTypeName");
        t[$"{Type}.GetNestedType(string, System.Reflection.BindingFlags)"] = nestedLookup("GetNestedTypeNameFlags");
        t[$"{Type}.GetNestedTypes()"] = nestedLookup("GetNestedTypesAll");
        t[$"{Type}.GetNestedTypes(System.Reflection.BindingFlags)"] = nestedLookup("GetNestedTypesFlags");
        // Events are described once the program reads any (ModuleCodeGen.NoteEventsQueried).
        BclHandler eventLookup(string method) => (g, _, self, a, _) =>
        {
            g.Module.NoteEventsQueried();
            return g.CallCoreLib("EventReflection", method, [self, .. a]);
        };
        t[$"{Type}.GetEvents()"] = eventLookup("GetEventsAll");
        t[$"{Type}.GetEvents(System.Reflection.BindingFlags)"] = eventLookup("GetEventsFlags");
        t[$"{Type}.GetEvent(string)"] = eventLookup("GetEventName");
        t[$"{Type}.GetEvent(string, System.Reflection.BindingFlags)"] = eventLookup("GetEventNameFlags");
        // The untyped list of a System.Private.CoreLib type is one csharpc can't reproduce (the attributes CoreLib adds internally:
        // [DebuggerTypeProxy], [NonVersionable]...). The program's own code gets that as an explicit error; the framework's IL
        // (System.Text.Json asks every type for F# attributes) gets the attributes csharpc models: it filters for classes of other
        // assemblies, which a CoreLib type never carries.
        t[$"{Type}.GetCustomAttributes(bool)"] = (g, _, self, a, _) =>
        {
            g.Module.NoteTypeAttributesQueried();
            return g.CallCoreLib("ReflectionRuntime", g.InFrameworkIl ? "TypeAttributesAllFramework" : "TypeAttributesAll", [self, .. a]);
        };
        // The same for the typed queries: the framework's IL asks CoreLib and library types for attribute classes it cannot be sure of.
        BclHandler frameworkTypeAttributes(string method, string frameworkMethod) => (g, _, self, a, _) =>
        {
            g.Module.NoteTypeAttributesQueried();
            return g.CallCoreLib("ReflectionRuntime", g.InFrameworkIl ? frameworkMethod : method, [self, .. a]);
        };
        t[$"{Type}.GetCustomAttributes(System.Type, bool)"] = frameworkTypeAttributes("TypeAttributesOf", "TypeAttributesOfFramework");
        t[$"{Type}.IsDefined(System.Type, bool)"] = frameworkTypeAttributes("IsTypeDefined", "IsTypeDefinedFramework");
        t[$"{Type}.GetCustomAttributesData()"] = frameworkTypeAttributes("GetTypeCustomAttributesData", "GetTypeCustomAttributesDataFramework");
        t[$"{Type}.MakeGenericType(System.Type[])"] = (g, _, self, a, _) =>
            Rt(g, "csrt_type_make_generic", g.Llvm.Ptr, (self, g.Llvm.Ptr), (a[0], g.Llvm.Ptr), (Table(g), g.Llvm.Ptr),
                (g.Module.InvalidGenericTypesTable(), g.Llvm.Ptr));
        t[$"{Type}.MakeArrayType()"] = (g, _, self, _, _) => TypeResult(g, "csrt_type_make_array", self);
        t[$"{Type}.MakeByRefType()"] = core("MakeByRefType");
        // System.Linq.Expressions' interpreter and other reflection users (corelib/Reflection/TypeExtras.cs).
        BclHandler extras(string method) => (g, _, self, a, _) => g.CallCoreLib("TypeExtras", method, [self, .. a]);
        BclHandler staticExtras(string method) => (g, _, _, a, _) => g.CallCoreLib("TypeExtras", method, a);
        t[$"{Type}.GetMethod(string, System.Reflection.BindingFlags, System.Reflection.Binder, System.Type[], System.Reflection.ParameterModifier[])"] = extras("GetMethodBinder");
        t[$"{Type}.GetMethod(string, System.Reflection.BindingFlags, System.Reflection.Binder, System.Reflection.CallingConventions, System.Type[], System.Reflection.ParameterModifier[])"] = extras("GetMethodBinderCallingConvention");
        t[$"{Type}.GetMemberWithSameMetadataDefinitionAs(System.Reflection.MemberInfo)"] = extras("GetMemberWithSameMetadataDefinitionAs");
        t[$"{Type}.HasSameMetadataDefinitionAs(System.Reflection.MemberInfo)"] = extras("HasSameMetadataDefinitionAs");
        // GetMember(s) and TypeInfo's Declared* lookups (corelib/Reflection/MemberLookup.cs).
        BclHandler lookup(string method) => (g, _, self, a, _) => g.CallCoreLib("MemberLookup", method, [self, .. a]);
        t[$"{Type}.GetMember(string)"] = lookup("GetMemberAll");
        t[$"{Type}.GetMember(string, System.Reflection.BindingFlags)"] = lookup("GetMemberFlags");
        t[$"{Type}.GetMember(string, System.Reflection.MemberTypes, System.Reflection.BindingFlags)"] = lookup("GetMemberTypesFlags");
        t[$"{Type}.GetMembers()"] = lookup("GetMembersAll");
        t[$"{Type}.GetMembers(System.Reflection.BindingFlags)"] = lookup("GetMembersFlags");
        t[$"{Type}.GetDefaultMembers()"] = lookup("GetDefaultMembers");
        foreach (var name in new[] { "GetDeclaredProperty", "GetDeclaredField", "GetDeclaredEvent", "GetDeclaredNestedType" })
            t[$"System.Reflection.TypeInfo.{name}(string)"] = lookup(name);
        foreach (var name in new[] { "DeclaredProperties", "DeclaredFields", "DeclaredEvents", "DeclaredMethods", "DeclaredNestedTypes", "DeclaredMembers" })
            t[$"System.Reflection.TypeInfo.get_{name}()"] = lookup(name);
        // Type handles: the handle holds the runtime's Type object (corelib/Reflection/Handles.cs).
        t[$"{Type}.get_TypeHandle()"] = (g, _, self, _, _) => g.CallCoreLib("TypeHandles", "HandleOf", self);
        t[$"{Type}.GetTypeHandle(object)"] = (g, _, _, a, _) => g.CallCoreLib("TypeHandles", "HandleOfObject", a[0]);
        t[$"{Type}.GetTypeFromHandle(System.RuntimeTypeHandle)"] = (g, _, _, a, _) => g.CallCoreLib("TypeHandles", "TypeOf", a[0]);
        t[$"{Type}.MakeArrayType(int)"] = extras("MakeArrayTypeRank");
        t["System.Array.CreateInstance(System.Type, int[])"] = staticExtras("CreateArrayInstance");
        t["System.Runtime.CompilerServices.RuntimeHelpers.GetObjectValue(object)"] = staticExtras("GetObjectValue");
        t["System.Array.SetValue(object, int, int)"] = (g, _, self, a, _) => g.CallCoreLib("TypeExtras", "ArraySetValueRank", self, a[0], LlvmContext.Null(g.Llvm.Ptr));
        t["System.Array.SetValue(object, int, int, int)"] = (g, _, self, a, _) => g.CallCoreLib("TypeExtras", "ArraySetValueRank", self, a[0], LlvmContext.Null(g.Llvm.Ptr));
        // No collectible assemblies (closed world); no COM type equivalence: identity.
        t[$"{Type}.get_IsCollectible()"] = t["System.Reflection.MemberInfo.get_IsCollectible()"] = (g, _, self, _, _) => { g.NullCheck(self); return g.Llvm.False; };
        t[$"{Type}.IsEquivalentTo(System.Type)"] = (g, _, self, a, _) =>
        {
            g.NullCheck(self);
            return g.Builder.ICmp(LLVMIntPredicate.EQ, self, a[0]);
        };
        // Delegate.DynamicInvoke: the delegate type's Invoke through reflection (kept for every delegate type
        // of programs that call it, ModuleCodeGen.ObjectArrayDelegates.cs).
        t["System.Delegate.DynamicInvoke(object[])"] = (g, _, self, a, _) =>
        {
            g.Module.NoteDynamicInvoke();
            return g.CallCoreLib("TypeExtras", "DynamicInvoke", self, a[0]);
        };
        // Exception.Data (corelib/ExceptionData.cs): csrt_Exception has no field for it.
        t["System.Exception.get_Data()"] = (g, _, self, _, _) => g.CallCoreLib("ExceptionData", "Get", self);
        t["System.Exception.get_HelpLink()"] = (g, _, self, _, _) => g.CallCoreLib("ExceptionData", "GetHelpLink", self);
        t["System.Exception.set_HelpLink(string)"] = (g, _, self, a, _) => { g.CallCoreLib("ExceptionData", "SetHelpLink", self, a[0]); return default; };
        // The framework's own IL (System.Text.Json compares it to its rethrow token) gets null for a thrown exception whose Source was never set;
        // the program's own read keeps the explicit error, since it would see the throwing assembly's name.
        t["System.Exception.get_Source()"] = (g, _, self, _, _) => g.CallCoreLib("ExceptionData", g.InFrameworkIl ? "GetSourceFramework" : "GetSource", self);
        t["System.Exception.set_Source(string)"] = (g, _, self, a, _) => { g.CallCoreLib("ExceptionData", "SetSource", self, a[0]); return default; };
        // The base implementation: a call that dispatches virtually to a user override is emitted by FunctionCodeGen.Exceptions.cs.
        t["System.Exception.GetObjectData(System.Runtime.Serialization.SerializationInfo, System.Runtime.Serialization.StreamingContext)"] =
            (g, _, self, a, _) => { g.CallCoreLib("ExceptionData", "GetObjectData", self, a[0]); return default; };
        t[$"{Type}.get_GenericParameterAttributes()"] = (g, _, self, _, _) =>
            Rt(g, "csrt_type_generic_parameter_attributes", g.Llvm.I32, (self, g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));
        t["System.Array.CreateInstance(System.Type, int)"] = (g, _, _, a, _) =>
        {
            // DI/config binders CreateInstance types kept for reflection: ensure T[] (with IList<T>)
            // for those, not every TypeInfo type (that blew compile time on TracingConfiguration).
            g.Module.NoteArrayCreateInstance();
            return g.CallCoreLib("ReflectionRuntime", "CreateInstance", a[0], a[1]);
        };
        // Configuration.Binder and similar: Activator.CreateInstance(Type) via kept public .ctor metadata.
        t["System.Type.GetType(string)"] = (g, _, _, a, _) => g.CallCoreLib("ReflectionRuntime", "GetTypeByName", a[0]);
        t["System.Type.GetType(string, bool)"] = (g, _, _, a, _) => g.CallCoreLib("ReflectionRuntime", "GetTypeByName", a[0], a[1]);
        t["System.Type.GetType(string, bool, bool)"] = (g, _, _, a, _) => g.CallCoreLib("ReflectionRuntime", "GetTypeByName", a[0], a[1], a[2]);
        // Type.GetType with assembly and type resolvers (#104), and Type.InvokeMember: ReflectionRuntime.
        const string AsmResolver = "System.Func<System.Reflection.AssemblyName, System.Reflection.Assembly>";
        const string TypeResolver = "System.Func<System.Reflection.Assembly, string, bool, System.Type>";
        t[$"System.Type.GetType(string, {AsmResolver}, {TypeResolver})"] = (g, _, _, a, _) =>
            g.CallCoreLib("ReflectionRuntime", "GetTypeWithResolvers", a[0], a[1], a[2], g.Llvm.False, g.Llvm.False);
        t[$"System.Type.GetType(string, {AsmResolver}, {TypeResolver}, bool)"] = (g, _, _, a, _) =>
            g.CallCoreLib("ReflectionRuntime", "GetTypeWithResolvers", a[0], a[1], a[2], a[3], g.Llvm.False);
        t[$"System.Type.GetType(string, {AsmResolver}, {TypeResolver}, bool, bool)"] = (g, _, _, a, _) =>
            g.CallCoreLib("ReflectionRuntime", "GetTypeWithResolvers", a[0], a[1], a[2], a[3], a[4]);
        t["System.Type.InvokeMember(string, System.Reflection.BindingFlags, System.Reflection.Binder, object, object[])"] = (g, _, self, a, _) =>
            g.CallCoreLib("ReflectionRuntime", "InvokeMember", self, a[0], a[1], a[2], a[3], a[4]);
        t["System.Type.GetTypeCode(System.Type)"] = (g, _, _, a, _) => g.CallCoreLib("ReflectionRuntime", "GetTypeCode", a[0]);
        t["System.Activator.CreateInstance(System.Type)"] = (g, _, _, a, _) =>
            g.CallCoreLib("ReflectionRuntime", "ActivatorCreateInstance", a[0]);
        t["System.Activator.CreateInstance(System.Type, bool)"] = (g, _, _, a, _) =>
            g.CallCoreLib("ReflectionRuntime", "ActivatorCreateInstance", a[0], a[1]);
        t["System.Activator.CreateInstance(System.Type, System.Reflection.BindingFlags, System.Reflection.Binder, object[], System.Globalization.CultureInfo)"] = (g, _, _, a, _) =>
            g.CallCoreLib("ReflectionRuntime", "ActivatorCreateInstanceWith", a[0], a[1], a[2], a[3], a[4]);
        // Activator.CreateInstance(type, params args): .NET's CreateInstance(type, Instance | Public | CreateInstance, null, args, null).
        t["System.Activator.CreateInstance(System.Type, object[])"] = (g, _, _, a, _) =>
            g.CallCoreLib("ReflectionRuntime", "ActivatorCreateInstanceWith", a[0],
                g.Llvm.ConstInt(g.Llvm.I32, (int)(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.CreateInstance)),
                LlvmContext.Null(g.Llvm.Ptr), a[1], LlvmContext.Null(g.Llvm.Ptr));
        t["System.Array.SetValue(object, int)"] =(g, _, self, a, _) => g.CallCoreLib("ReflectionRuntime", "SetValue", self, a[0], a[1]);
        t["System.Array.Initialize()"] = (g, _, self, _, _) =>
            Rt(g, "csrt_array_initialize", g.Llvm.Void, (self, g.Llvm.Ptr), (g.Module.ArrayInitTable(), g.Llvm.Ptr));
        t["System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(System.ModuleHandle)"] = (g, _, _, a, _) =>
        {
            g.EmitRunModuleConstructor(a[0]);
            return default;
        };
        t["System.Runtime.CompilerServices.RuntimeHelpers.Box(byte, System.RuntimeTypeHandle)"] = (g, _, _, a, at) =>
        {
            if (at is Microsoft.CodeAnalysis.Operations.IInvocationOperation { Arguments: [_, var handleArg] })
            {
                var typeOp = handleArg.Value is Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation { Property.Name: "TypeHandle", Instance: { } inst }
                    ? inst : handleArg.Value;
                if (g.ExactTypeOf(typeOp) is { } boxedType) g.Module.NoteStructBoxed(boxedType);
            }
            return Rt(g, "csrt_runtime_box", g.Llvm.Ptr, (a[0], g.Llvm.Ptr), (g.CallCoreLib("TypeHandles", "TypeOf", a[1]), g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));
        };
        t["System.Enum.ToObject(System.Type, object)"] = (g, _, _, a, _) =>
            Rt(g, "csrt_enum_to_object", g.Llvm.Ptr, (a[0], g.Llvm.Ptr), (a[1], g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));
        foreach (var integral in new[] { "int", "long", "uint", "ulong", "short", "ushort", "byte", "sbyte" })
            t[$"System.Enum.ToObject(System.Type, {integral})"] = (g, m, _, a, at) =>
                Rt(g, "csrt_enum_to_object", g.Llvm.Ptr, (a[0], g.Llvm.Ptr), (g.Box(a[1], m.Parameters[1].Type, at), g.Llvm.Ptr), (Table(g), g.Llvm.Ptr));
        // `GetUninitializedObject(typeof(C))` constructs a C (its vtable slots are kept; for Nullable<T>, a boxed
        // T). With a type only known at run time, a class nothing else allocates has a pruned method table
        // (instance size 0), and csrt reports that explicitly — as NativeAOT does for a type whose MethodTable
        // isn't constructed. .NET's argument checks are corelib C# (ReflectionRuntime.GetUninitializedObject).
        t["System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(System.Type)"] = (g, _, _, a, at) =>
        {
            if (at is Microsoft.CodeAnalysis.Operations.IInvocationOperation { Arguments: [var argument] } && g.ExactTypeOf(argument.Value) is { } created)
                g.NoteConstructedType(created is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [var underlying] } ? underlying : created);
            return g.CallCoreLib("ReflectionRuntime", "GetUninitializedObject", a[0]);
        };
        // Exception.HResult and OperationCanceledException.CancellationToken: fields of csrt_Exception (eh.c).
        t["System.Exception.get_HResult()"] = (g, _, self, _, _) => Rt(g, "csrt_exception_get_hresult", g.Llvm.I32, (self, g.Llvm.Ptr));
        t["System.Exception.set_HResult(int)"] = (g, _, self, a, _) => { Rt(g, "csrt_exception_set_hresult", g.Llvm.Void, (self, g.Llvm.Ptr), (a[0], g.Llvm.I32)); return default; };
        t["System.OperationCanceledException.get_CancellationToken()"] = (g, _, self, _, _) => Rt(g, "csrt_exception_get_token", g.Llvm.Ptr, (self, g.Llvm.Ptr));
        t["System.Delegate.get_Method()"] = (g, _, self, _, at) =>
        {
            g.NoteDelegateMethodCall(at is Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation { Instance: { } inst } ? inst
                : (at as Microsoft.CodeAnalysis.Operations.IInvocationOperation)?.Instance);
            return g.CallCoreLib("ReflectionRuntime", "DelegateMethod", self);
        };
        t["System.Delegate.get_Target()"] = (g, _, self, _, _) => g.CallCoreLib("ReflectionRuntime", "DelegateTarget", self);
        t["System.Reflection.RuntimeReflectionExtensions.GetMethodInfo(System.Delegate)"] = (g, _, _, a, at) =>
        {
            g.NoteDelegateMethodCall(at is Microsoft.CodeAnalysis.Operations.IInvocationOperation { Arguments: [var arg] } ? arg.Value : null);
            return g.CallCoreLib("ReflectionRuntime", "DelegateMethod", a[0]);
        };
        t["System.Reflection.MethodBase.GetCurrentMethod()"] = (g, _, _, _, at) => g.CurrentMethodBase(at);

        // Assembly objects are corelib C# (corelib/Reflection/Assembly.cs), one per assembly name.
        t[$"{Type}.get_Assembly()"] = (g, _, self, _, _) =>
            g.CallCoreLib("AssemblyImpl", "ForName", TypeResult(g, "csrt_type_assembly_name", self));
        // A type's module is its assembly's manifest module (assemblies have one module).
        t[$"{Type}.get_Module()"] = (g, _, self, _, _) =>
            g.CallCoreLib("AssemblyImpl", "ModuleOf", g.CallCoreLib("AssemblyImpl", "ForName", TypeResult(g, "csrt_type_assembly_name", self)));
        t["System.Reflection.Assembly.GetExecutingAssembly()"] = (g, _, _, _, at) =>
        {
            var owner = g.CurrentMethod?.ContainingType;
            var name = owner is null ? g.Module.ProgramAssemblyName(null) : g.Module.AssemblyOf(owner);
            return name is null
                ? throw CompileError.Unsupported("Assembly.GetExecutingAssembly() outside the program's own code", at)
                : g.CallCoreLib("AssemblyImpl", "ForName", g.Module.LoadStringLiteral(g.Builder, name, cold: true));
        };
        // NativeAOT walks no stack for GetCallingAssembly(): it is the entry assembly whoever calls it (the JIT returns the real
        // caller's assembly, and System.Private.CoreLib when Main calls it). csharpc matches NativeAOT (#104).
        foreach (var api in new[] { "GetEntryAssembly", "GetCallingAssembly" })
            t[$"System.Reflection.Assembly.{api}()"] = (g, _, _, _, at) =>
                g.Module.ProgramAssemblyName(g.Module.ProgramEntryPoint) is { } name
                    ? g.CallCoreLib("AssemblyImpl", "ForName", g.Module.LoadStringLiteral(g.Builder, name, cold: true))
                    : throw CompileError.Unsupported($"Assembly.{api}() of a signed or wildcard-versioned assembly", at);
    }
}
