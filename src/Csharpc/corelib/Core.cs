// csharpc shadow corelib — infrastructure. See docs/10-corelib.md.
//
// Rules for corelib code:
//  * Declare a shadow with [Shadows("<CLR metadata name>")] (e.g. "System.Collections.Generic.List`1",
//    nested: "System.Collections.Generic.List`1+Enumerator"); same generic arity, same member names
//    and parameter types as the real BCL member. Codegen redirects real -> shadow (CodeGen/CoreLib.cs).
//  * Refer to BCL types by their REAL names (List<T>, KeyValuePair<K,V>, IEnumerable<T>...); codegen
//    maps them. Use the shadow name only inside its own class (or via a cast through object).
//  * Conservative C# (parsed with the user's LangVersion): no primary constructors, no collection
//    expressions, no static field initializers in generic types (use lazy init).
#nullable disable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Delegate, Inherited = false)]
    internal sealed class ShadowsAttribute : Attribute
    {
        public ShadowsAttribute(string name) { }
    }

    /// <summary>Bodies synthesized by codegen per instantiation (FunctionCodeGen.CoreLib.cs).</summary>
    internal static class CoreIntrinsics
    {
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool AreEqual<T>(T a, T b);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int HashOf<T>(T value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int Compare<T>(T a, T b);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool IsValueType<T>();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object Box<T>(T value);
        /// <summary>
        /// value.ToString(format, provider) for library structs whose box isn't IFormattable (Int128...);
        /// null for every other T (format the box instead).
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string FormatValue<T>(T value, string format, IFormatProvider provider);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern T Unbox<T>(object value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern T CastOrThrow<T>(object value);
        /// <summary>csrt_string_compare_with: culture and ordinal comparisons (StringComparison 0..4).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int CompareStringsWith(string a, string b, int comparison);
        /// <summary>A new string of `length` chars whose contents are NOT initialized: write every char before use.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string FastAllocateString(int length);
        /// <summary>A new T[] whose contents are NOT zeroed when T holds no references; reference types and reference-containing structs still zero.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern T[] NewPrimitiveArrayNoClear<T>(int length);
        /// <summary>The singleton zero-length T[] in constant storage (no lazy .cctor or heap allocation).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern T[] EmptyArray<T>();
        /// <summary>Zeroes every element of a tagged 1-D array using the element size stored in its method table.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void ClearTaggedArray(Array a);
        /// <summary>Shallow-clones a tagged 1-D array preserving its exact runtime method table and element size.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object CloneTaggedArray(Array a);
        /// <summary>The chars of a string as a writable span — only for strings that haven't escaped yet.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern Span<char> StringChars(string s);
        /// <summary>The object's address (its method-table header): GCHandle.AddrOfPinnedObject; objects never move.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe byte* ObjectAddress(object o);
        /// <summary>Element <paramref name="index"/> (row-major) of a rectangular array whose element type is T.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern T MdArrayElement<T>(Array array, long index);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern long DoubleToBits(double value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern double BitsToDouble(long bits);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int SingleToBits(float value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern float BitsToSingle(int bits);
        /// <summary>decimal's raw fields: flags (sign bit 31, scale in bits 16-23), high 32 and low 64 bits of the 96-bit integer.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int DecimalFlags(decimal value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern uint DecimalHi(decimal value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern ulong DecimalLo(decimal value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern decimal MakeDecimal(int flags, uint hi, ulong lo);
        /// <summary>DateTime's raw `_dateData`: ticks in bits 0-61, the kind in bits 62-63 (DateTimeOps.cs).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern long DateTimeData(DateTime value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern DateTime MakeDateTime(long data);
        /// <summary>An object reference as an IntPtr and back, for runtime slots that hold managed objects (GC-visible ones only).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern IntPtr ObjectToPointer(object value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object PointerToObject(IntPtr pointer);
        /// <summary>The same reference, typed as T without a type test (Unsafe.As).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern T ReinterpretAs<T>(object o) where T : class;
        /// <summary>
        /// For a concrete (non-generic) delegate type: the address of its pool of reverse P/Invoke thunks
        /// (ModuleCodeGen.ReverseThunks.cs), the thunk that calls a native pointer boxed as a delegate's target,
        /// and its method table. 0 for a generic delegate type, -1 when T isn't a delegate type.
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern IntPtr ReverseThunkTable<TDelegate>();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern IntPtr ReverseThunkTableOf(Delegate d);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern IntPtr NativeInvokeThunk<TDelegate>();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern IntPtr DelegateTypeTable<TDelegate>();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe byte* csrt_pinvoke_string_to_native(string s, int encoding);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe byte* csrt_pinvoke_string_to_cotask(string s, int encoding);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe string csrt_pinvoke_string_from_native(byte* p, int encoding, bool release);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe void csrt_pinvoke_free(byte* p);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe void csrt_pinvoke_free_cotask(byte* p);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe byte* csrt_pinvoke_sb_to_native(string content, int capacity, int encoding, bool isIn);
        /// <summary>sizeof(T) as csharpc lays T out (its storage type).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int SizeOf<T>();
        /// <summary>The address of a span's first element (never moves: the GC doesn't).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint SpanAddress<T>(ReadOnlySpan<T> span);
        /// <summary>A span over a reference and a length, as given: unlike the pointer constructors, a negative length is not rejected.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern Span<T> SpanOf<T>(ref T reference, int length);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern ReadOnlySpan<T> ReadOnlySpanOf<T>(in T reference, int length);
        /// <summary>A memory over a reference and a length (a Memory&lt;T&gt; is { pointer, length } like a span; MemoryManager&lt;T&gt;).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern Memory<T> MemoryOf<T>(ref T reference, int length);
        /// <summary>The address a reference points at.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint RefAddress<T>(in T value);
        /// <summary>
        /// The frames .NET's own library lists for this exception below the program's frames, innermost
        /// first, one per line (a constant): `throw LibraryFrames(new X(...), "System.Ns.Type.Method(Int32 a)")`.
        /// Copy them from .NET 11's output; they only appear when the program records stack traces.
        /// A line "---" is .NET's "--- End of stack trace from previous location ---" (an ExceptionDispatchInfo
        /// rethrow inside the library), a prefix "async " marks an async method's frame (no such line after it).
        /// An exception that is not thrown but faults a task keeps them for the await that rethrows it.
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern Exception LibraryFrames(Exception exception, string frames);
        /// <summary>
        /// LibraryFrames for an exception already in flight, from a `when` filter (which runs before the
        /// program's frames are recorded): appends the frames (a constant) and returns false.
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool AppendLibraryFrames(Exception exception, string frames);
        /// <summary>csrt_exception_capture_trace: the stack-trace frames recorded so far (null: none).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object CaptureStackTrace(Exception exception);
        /// <summary>csrt_exception_throw_captured: throws with the captured frames, .NET's marker line, then new frames.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void ThrowWithStackTrace(Exception exception, object captured);
        /// <summary>csrt_unhandled_exception: prints "Unhandled exception. ..." and ends the process (never returns).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void UnhandledException(Exception exception);
        /// <summary>csrt_is_iterator: an iterator/async iterator compiled from source (an LLVM coroutine object).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool IsCoroutineIterator(object o);
        /// <summary>The string resources of the IL assemblies, encoded (ModuleCodeGen.Resources.cs).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string ResourceStrings();
        /// <summary>runtimeconfig.json configProperties, encoded (ModuleCodeGen.Resources.cs).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string RuntimeConfig();
        /// <summary>Full names of the program's own and IL assemblies, encoded (ModuleCodeGen.Resources.cs).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string LoadableAssemblies();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string MetadataAssemblies();
        /// <summary>(assembly, resource, offset, length) of the IL assemblies' manifest resources, encoded (ModuleCodeGen.Resources.cs).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string ManifestResourceIndex();
        /// <summary>(assembly, module name, MVID) of the IL assemblies, encoded (ModuleCodeGen.Resources.cs).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string ModuleVersionIds();
        /// <summary>(assembly, count, referenced full names...) of the IL assemblies, encoded (ModuleCodeGen.Resources.cs).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string AssemblyReferences();
        /// <summary>(assembly full name, failure or "") of every assembly with a compiled-in type list, encoded (ModuleCodeGen.AssemblyTypes.cs).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string AssemblyTypeNames();
        /// <summary>The type lists AssemblyTypeNames indexes: per assembly {method tables, i32 count, i32 reserved}.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint AssemblyTypeTableAddress();
        /// <summary>The bytes ManifestResourceIndex's offsets point into.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe byte* ManifestResourceData();
        /// <summary>
        /// The program's CsharpcCoreLib.ProgramHooks.ResourceObject(type, text) if it has one: a one-element array holding the
        /// object a resource of that type and TypeConverter string is, or null when the program has no conversion for the
        /// type (Frontend/ResourceConverters.cs generates one for the types its .resources files hold).
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object[] ResourceObjectHook(string type, string text);
        /// <summary>The program's preserialized resources stored as bytes (#300): format 2 through the type's converter, format 4 through its (Stream) constructor.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object[] ResourceObjectFromBytesHook(string type, byte[] data);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object[] ResourceObjectFromStreamHook(string type, System.IO.Stream data);
        /// <summary>Whether the program carries a resource value created with a TypeConverter (ModuleCodeGen.HasConverterResources): a compile-time constant.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool HasConverterResources();
        /// <summary>Whether the program carries any stored non-string resource value (ModuleCodeGen.HasNonStringResources): a compile-time constant.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool HasNonStringResources();
        /// <summary>
        /// Whether the program turns event sources on (EventSourceSupport=true, ModuleCodeGen.DefaultEventSourcesOn): a compile-time constant, so
        /// the task paths' calls that create TplEventSource and AsyncProfilerEventSource (UpstreamTaskEventSources) are not lowered otherwise.
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool EventSourcesOn();
        /// <summary>
        /// EventSourcesOn, for an async method's state machine that is not csharpc's own corelib's (a compile-time constant per instantiation):
        /// csharpc's Timer is an async loop, which .NET's Timer is not, so its suspensions create no event source.
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool EventSourcesOnFor<TStateMachine>();
        /// <summary>csrt_task_try_fault_async: faults a pending task, or cancels it for an OperationCanceledException.</summary>
        /// <summary>csrt_os_random (runtime/strings.c): OS entropy, or the program stops.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe void csrt_os_random(void* buffer, nuint count);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool TryFaultAsyncTask(System.Threading.Tasks.Task task, Exception exception);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern IntPtr NewTypedTask<TResult>(int payloadSize);
        /// <summary>Type.IsInstanceOfType: obj's class, a base class or an implemented interface is `type`.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool IsInstanceOfType(Type type, object obj);
        /// <summary>
        /// The nested types reflection keeps for `type` (ModuleCodeGen.NestedTypes.cs), public (which 0) or not (1): a null-terminated
        /// array of their method tables, or null when they were not kept.
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe void** NestedTypeTable(Type type, int which);
        // Cancellation (runtime/async.c, corelib/Cancellation.cs): a CancellationToken is its source.
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object TokenSource(System.Threading.CancellationToken token);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern System.Threading.CancellationToken SourceToken(object source);
        /// <summary>A ValueTask is its task object (null: default, ValueTask.CompletedTask), read without AsTask's completed-task substitution.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object ValueTaskObject(System.Threading.Tasks.ValueTask task);
        // Reflection (corelib/Reflection/Members.cs, src/runtime/type.c): the compile-time tables' addresses.
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint TypeInfoTableAddress();
        /// <summary>Type attributes are read at run time (Type.GetCustomAttributesData through a MemberInfo): keeps their metadata.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void TypeAttributesQueried();
        /// <summary>Method custom attributes are read at run time: keeps standalone MethodBase record attributes.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void MethodAttributesQueried();
        /// <summary>Delegate.Method is read at run time: the target methods of the program's delegates keep reflection metadata (stack trace metadata alone doesn't).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void DelegateMethodReflected();
        /// <summary>The address of a pointer to the "assembly:reference,reference;..." C string of the framework assemblies the program has types of.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint AssemblyReferencesAddress();
        /// <summary>NullabilityInfoContext is used: the open definitions of the generic types whose members are reflected keep theirs too.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void NullabilityQueried();
        /// <summary>The run-time Enum.Parse table (ModuleCodeGen.Enums.cs, EnumParseTable).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint EnumParseTableAddress();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint ReflectionTableAddress();
        /// <summary>Always true; a program that lowers this call keeps its attributes' CustomAttributeData descriptions (csrt_AttributeData).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool AttributeDataUsed();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint DelegateMethodTableAddress();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint VirtualDelegateMethodTableAddress();
        /// <summary>`obj` is non-null and exactly of class T: one method-table compare, inline (no base-type walk).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool IsExactClass<T>(object obj) where T : class;
        /// <summary>RuntimeHelpers.IsBitwiseEquatable&lt;T&gt;: T's equality is its bits (integers, bool, char, enums, pointers).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool IsBitwiseEquatable<T>();
        /// <summary>The version of the shared framework the program was compiled against ("11.0.0-rc.2.26504.105").</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string FrameworkVersion();
        /// <summary>System.Runtime.InteropServices.Architecture of the target triple (X64 1, Arm64 3, Wasm 5).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int TargetArchitecture();
        /// <summary>
        /// Whether the target has the conversion instruction double/float.ConvertToIntegerNative means for int and long (x64's cvttsd2si /
        /// cvttss2si, Arm64's fcvtzs): a constant per target, so the other path folds away.
        /// </summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool HasNativeIntegerConversion();
        /// <summary>The target's own truncating conversion (HasNativeIntegerConversion): x64 gives the minimum value for NaN and out-of-range values, Arm64 saturates (NaN: 0).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int ConvertToInt32Native(double value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern long ConvertToInt64Native(double value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int ConvertToInt32Native(float value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern long ConvertToInt64Native(float value);
        /// <summary>The delegate types' Invoke signatures (MethodInfo.CreateDelegate): { count, { mt, return, parameters, count, 0 }[] }.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint DelegateSignatureTableAddress();
        /// <summary>Types with [DefaultMember]: { count, { mt, memberName }[] }.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint DefaultMemberTableAddress();
        /// <summary>The object-array thunks of the program's delegate types (ObjectArrayDelegates): { count, { mt, thunk }[] }.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint ObjectArrayThunkTableAddress();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint GenericMethodTableAddress();
        /// <summary>The program keeps every operator method of its types (it uses System.Linq.Expressions).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool OperatorsKept();
        /// <summary>Reflection metadata matches NativeAOT trimming (--ilc / PublishAot): unkept members return empty/null instead of throwing.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool TrimmedReflection();
        /// <summary>System.Resources.UseSystemResourceKeys: returns resource keys instead of full messages for CoreLib/runtime exceptions.</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool UseSystemResourceKeys();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe void* csrt_delegate_create(nint mt, nint target, nint fn);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe void* csrt_gc_object_base(void* p);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe void* ConstantStringsDescriptor();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe void* csrt_find_constant_string(void* descriptor, void* data);
        /// <summary>The function a delegate calls (the last one of a multicast delegate).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint DelegateFunction(Delegate d);
        /// <summary>The object a delegate is bound to (the last one of a multicast delegate).</summary>
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object DelegateTargetObject(Delegate d);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe byte* csrt_reflection_info(Type type, nint table);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe bool csrt_type_flag(Type type, void* table, ulong mask);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe bool csrt_type_has_handle(Type type, void* table);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe byte* csrt_reflection_delegate_method(nint fn, nint table);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe byte* csrt_reflection_virtual_delegate_method(object target, nint fn, nint table);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint csrt_type_handle(Type type);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_object_memberwise_clone(object o);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern unsafe Type csrt_type_from_mt(void* mt);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern Type csrt_type_make_byref(Type element, nint typeInfoTable);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern Array csrt_array_create_instance(Type element, long length, nint table);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern Array csrt_mdarray_create_instance(Type element, int[] lengths, nint table);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_type_uninitialized_object(Type type, nint table);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern Type csrt_type_find(string name, bool ignoreCase, nint table);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_array_set_value(Array array, object value, long index, nint table);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_array_get_value(Array array, long index, nint table);
        // Runtime functions called directly (an extern named csrt_*: FunctionCodeGen.CoreLib.cs).
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_event_kind(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_parallel_for(long from, long to, object body, object context);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_parallel_for_range(long from, long to, object body, object context);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_parallel_invoke(Action[] actions);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_cts_register_node(object token, object node);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_cts_unregister(object token, object node);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_cts_wait_for_callback(object token, object node);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_cts_next_callback(object source);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_cts_callbacks_done(object source);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_cts_entry_kind(object entry);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_cts_cancel_delay(object task);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_cts_transition(object source);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_cts_mark_custom_timer(object source);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_cts_clear_custom_timer(object source);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_cts_has_custom_timer(object source);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_cts_is_disposed(object source);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_cts_cancel(object source);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_cts_init_after(object source, int ms);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern System.Threading.CancellationTokenSource csrt_cts_new();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern System.Threading.CancellationTokenSource csrt_cts_new_after(int ms);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_cts_cancel_after(object source, int ms);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_cts_cancel_after_custom(object source, long ms);
        // Array.CreateInstanceFromArrayType (runtime/csrt.c): 0 one-dimensional array type, 1 not an array type, 2 multi-dimensional.
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_array_type_kind(Type type);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern Array csrt_array_new_of_type(Type type, int length);
        // Array.Copy's element copy between reference arrays, with the CLR's covariance rules (runtime/csrt.c).
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_array_copy_checked(Array source, long sourceIndex, Array destination, long destinationIndex, long length, object destinationType);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_array_copy_untyped(Array source, long sourceIndex, Array destination, long destinationIndex, long length);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_array_box_element(Array array, int index);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_array_unbox_element(Array array, int index, object value);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool ArrayAcceptsValueType<T>(Array array);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_task_try_fault_many(object task, Exception[] exceptions);
        // AppDomain.ProcessExit's first subscription (runtime/csrt.c).
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_process_exit_register();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_unhandled_exception_register();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_event_new(int kind, int count, int max);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_event_set(object e, int n);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_event_reset(object e);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_event_is_set(object e);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_event_wait(object e, int milliseconds);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_event_wait_multi(object[] handles, int count, int milliseconds);
        // System.Threading.Lock's CoreLib-internal condition (runtime/threads.c; Tasks/LockConditions.cs).
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_lock_wait(object lockObject, int milliseconds);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_lock_pulse(object lockObject);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_lock_pulse_all(object lockObject);
        // Mutex handles (runtime/threads.c): an unnamed mutex; a handle onto the named one in `scope` (null: no such mutex and
        // `create` is off), after which csrt_mutex_created_new tells whether the call created it.
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_mutex_new();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_semaphore_new(int initialCount, int maximumCount);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_mutex_open(string name, int scope, bool create, bool initiallyOwned);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_mutex_created_new();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_event_named(object handle);
        // WaitHandle's SafeWaitHandle and classes deriving from WaitHandle (#552, runtime/threads.c; Threading/WaitRegistrations.cs).
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_event_close(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_event_handle(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_event_hold(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_event_hold_handle(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_event_release(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_event_disposing(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_event_migrate(object handle, int holds);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_event_attach_os(object handle, nint osHandle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_event_state(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_event_state_kind(object state);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_event_state_set(object state);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_event_state_restore(object state);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_event_wait_state(object state, int milliseconds, object source);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_event_cancel_wait(object state, object source);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_wait_handle_set(object handle, object safe, object target, bool invalid);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_wait_handle_safe(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern bool csrt_wait_handle_is_alias(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern nint csrt_wait_handle_identity(object handle);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_console_write_string_raw(string s);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_console_newline_raw();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_console_error_write_string_raw(string s);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern string csrt_console_read_line_raw();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int csrt_console_read_raw();
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void csrt_cts_link(System.Threading.CancellationTokenSource linked, System.Threading.CancellationToken token);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern object csrt_cts_token(System.Threading.CancellationTokenSource source);
    }

    /// <summary>
    /// On a static method of a [ShadowMembers("T")] class: implements the library *instance* method of
    /// the same name whose parameters are this method's parameters after the first (the receiver).
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class ShadowInstanceAttribute : Attribute { }

    /// <summary>
    /// On a static method of a [ShadowMembers("T")] class that returns T: implements a constructor of the value type T that the reference
    /// pack doesn't declare, with this method's parameters (CoreLib's internal DateTime(long ticks, DateTimeKind kind, bool isAmbiguousDst),
    /// which the framework's own DateTimeParse IL creates values with). The IL front-end's `newobj` calls it and takes its result as the
    /// new value (Frontend/Il/IlAssemblySet.cs ShadowedMember).
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class ShadowConstructorAttribute : Attribute { }

    /// <summary>
    /// On a class: its methods are compiled for size (LLVM minsize). For code that runs once per culture
    /// or per process (building culture data), not per operation: smaller, and faster to compile.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
    internal sealed class OptimizeForSizeAttribute : Attribute { }

    /// <summary>
    /// On a static method: also emitted as the C symbol `symbol` for the C runtime to call, in programs
    /// that reference the runtime global `trigger` (ModuleCodeGen.RuntimeExports.cs).
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
    internal sealed class RuntimeExportAttribute : Attribute
    {
        public RuntimeExportAttribute(string symbol, string trigger) { }
    }

    internal static class ThrowHelper
    {
        public static void ArgumentOutOfRange(string paramName, string message) => throw new ArgumentOutOfRangeException(paramName, message);
        public static void IndexOutOfRange() =>
            throw new ArgumentOutOfRangeException("index", "Index was out of range. Must be non-negative and less than the size of the collection.");
        public static void IndexOutOfRangeOrEqual() =>
            throw new ArgumentOutOfRangeException("index", "Index was out of range. Must be non-negative and less than or equal to the size of the collection.");
        public static void UnderlyingArrayNull() => throw new InvalidOperationException("The underlying array is null.");
        public static void ArgumentNull(string paramName) => throw new ArgumentNullException(paramName);
        public static void Argument(string message) => throw new ArgumentException(message);
        // IComparable.CompareTo(object) of a boxed enum given another type (ModuleCodeGen.EnumMethodTable).
        public static void EnumCompareMismatch(object other, string source) =>
            throw new ArgumentException("Object must be the same type as the enum. The type passed in was '" + other.GetType().FullName +
                "'; the enum type was '" + source + "'.");

        // Marshal.SizeOf/OffsetOf/PtrToStructure/StructureToPtr argument errors (FunctionCodeGen.MarshalLayout.cs).
        public static void MarshalNotMarshalable(string message) => throw new ArgumentException(message);
        public static void MarshalArgument(string message, string paramName) => throw new ArgumentException(message, paramName);
        public static void MarshalArgumentNull(string paramName) => throw new ArgumentNullException(paramName);
        public static void MarshalNotMember(string typeName) =>
            throw new ArgumentException("Field passed in is not a marshaled member of the type '" + typeName + "'.", "fieldName");
        public static void MarshalDirective(string message) =>
            throw new System.Runtime.InteropServices.MarshalDirectiveException(message);

        // ArgumentOutOfRangeException.ThrowIf* (.NET 8+): exact messages, with the actual value.
        public static void IfNegative(int value, string paramName)
        {
            if (value < 0) throw new ArgumentOutOfRangeException(paramName, value, paramName + " ('" + value + "') must be a non-negative value.");
        }

        public static void IfGreaterThan(int value, int other, string paramName)
        {
            if (value > other)
                throw new ArgumentOutOfRangeException(paramName, value, paramName + " ('" + value + "') must be less than or equal to '" + other + "'.");
        }

        public static void IfGreaterThan(uint value, uint other, string paramName)
        {
            if (value > other)
                throw new ArgumentOutOfRangeException(paramName, value, paramName + " ('" + value + "') must be less than or equal to '" + other + "'.");
        }
    }

    /// <summary>
    /// Throws that reproduce the frames .NET's library lists for them (CoreIntrinsics.LibraryFrames): out of line,
    /// and small (the callers are hot members, inlined everywhere).
    /// </summary>
    [OptimizeForSize]
    internal static class LibraryThrowHelper
    {
        /// <summary>
        /// What a sort throws when its comparison threw `e` (.NET's ArraySortHelper): an IndexOutOfRangeException (a
        /// bogus comparer sends the sort past the array's ends) becomes an ArgumentException naming the comparer,
        /// anything else is wrapped in an InvalidOperationException.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Exception SortFailed(Exception e, object comparer) => e is IndexOutOfRangeException
            ? new ArgumentException("Unable to sort because the IComparer.Compare() method returns inconsistent results. Either a value does not compare equal to itself, or one value repeatedly compared to another value yields different results. IComparer: '"
                + (comparer == null ? "" : comparer.ToString()) + "'.")
            : new InvalidOperationException("Failed to compare two elements in the array.", e);
    }

    // ---------------------------------------------------------------------------------------------
    // Comparers
    // ---------------------------------------------------------------------------------------------

    [Shadows("System.Collections.Generic.EqualityComparer`1")]
    public abstract class EqualityComparerImpl<T> : IEqualityComparer<T>, System.Collections.IEqualityComparer
    {
        private static EqualityComparer<T> s_default;

        public static EqualityComparer<T> Default
        {
            get
            {
                var d = System.Threading.Volatile.Read(ref s_default);
                if (d == null)
                {
                    var created = (EqualityComparer<T>)(object)new DefaultEqualityComparer<T>();
                    d = System.Threading.Interlocked.CompareExchange(ref s_default, created, null) ?? created;
                }
                return d;
            }
        }

        public static EqualityComparer<T> Create(Func<T, T, bool> equals, Func<T, int> getHashCode)
        {
            ArgumentNullException.ThrowIfNull(equals);
            return (EqualityComparer<T>)(object)new DelegateEqualityComparer<T>(equals, getHashCode);
        }

        public abstract bool Equals(T x, T y);
        public abstract int GetHashCode(T obj);

        bool System.Collections.IEqualityComparer.Equals(object x, object y)
        {
            if (x == y) return true;
            if (x == null || y == null) return false;
            if (x is T tx && y is T ty) return Equals(tx, ty);
            throw new ArgumentException("Type of argument is not compatible with the generic comparer.");
        }

        int System.Collections.IEqualityComparer.GetHashCode(object obj)
        {
            if (obj == null) return 0;
            if (obj is T t) return GetHashCode(t);
            throw new ArgumentException("Type of argument is not compatible with the generic comparer.");
        }
    }

    internal sealed class DefaultEqualityComparer<T> : EqualityComparerImpl<T>
    {
        public override bool Equals(T x, T y) => CoreIntrinsics.AreEqual(x, y);
        public override int GetHashCode(T obj) => CoreIntrinsics.HashOf(obj);
    }

    internal sealed class DelegateEqualityComparer<T> : EqualityComparerImpl<T>
    {
        private readonly Func<T, T, bool> _equals;
        private readonly Func<T, int> _hash;
        public DelegateEqualityComparer(Func<T, T, bool> equals, Func<T, int> hash) { _equals = equals; _hash = hash; }
        public override bool Equals(T x, T y) => _equals(x, y);
        public override int GetHashCode(T obj) => _hash == null ? throw new NotSupportedException() : _hash(obj);
    }

    [Shadows("System.Collections.Generic.Comparer`1")]
    public abstract class ComparerImpl<T> : IComparer<T>, System.Collections.IComparer
    {
        private static Comparer<T> s_default;

        public static Comparer<T> Default
        {
            get
            {
                var d = System.Threading.Volatile.Read(ref s_default);
                if (d == null)
                {
                    var created = (Comparer<T>)(object)new DefaultComparer<T>();
                    d = System.Threading.Interlocked.CompareExchange(ref s_default, created, null) ?? created;
                }
                return d;
            }
        }

        public static Comparer<T> Create(Comparison<T> comparison)
        {
            ArgumentNullException.ThrowIfNull(comparison);
            return (Comparer<T>)(object)new ComparisonComparer<T>(comparison);
        }

        public abstract int Compare(T x, T y);

        int System.Collections.IComparer.Compare(object x, object y)
        {
            if (x == null) return y == null ? 0 : -1;
            if (y == null) return 1;
            if (x is T tx && y is T ty) return Compare(tx, ty);
            throw new ArgumentException("Type of argument is not compatible with the generic comparer.");
        }
    }

    internal sealed class DefaultComparer<T> : ComparerImpl<T>
    {
        public override int Compare(T x, T y) => CoreIntrinsics.Compare(x, y);
    }

    /// <summary>
    /// System.Collections.Comparer.Default.Compare, what Comparer&lt;T&gt;.Default does for an object- or
    /// interface-typed T that isn't IComparable&lt;T&gt; (.NET's ObjectComparer&lt;T&gt;).
    /// </summary>
    internal static class ObjectComparison
    {
        public static int Compare(object a, object b)
        {
            if (a == b) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            if (a is string sa && b is string sb) return string.Compare(sa, sb);
            if (a is IComparable ia) return ia.CompareTo(b);
            if (b is IComparable ib) return -ib.CompareTo(a);
            throw new ArgumentException("At least one object must implement IComparable.");
        }
    }

    internal sealed class ComparisonComparer<T> : ComparerImpl<T>
    {
        private readonly Comparison<T> _comparison;
        public ComparisonComparer(Comparison<T> comparison) { _comparison = comparison; }
        public override int Compare(T x, T y) => _comparison(x, y);
    }

    // ---------------------------------------------------------------------------------------------
    // Sorting: a faithful port of .NET's ArraySortHelper<T> introsort, so that the (unstable) order
    // of equal elements matches .NET exactly. One copy uses the default comparer inline
    // (CoreIntrinsics.Compare), the other a Comparison<T>.
    // ---------------------------------------------------------------------------------------------

    internal static class SortHelper<T>
    {
        private const int IntrosortSizeThreshold = 16;

        private static Span<T> ArraySlice(T[] keys, int index, int length) =>
            MemoryMarshal.CreateSpan(ref MemoryMarshal.GetArrayDataReference(keys), keys.Length).Slice(index, length);

        // .NET's ArraySortHelper entry points: whatever the comparison throws surfaces wrapped (LibraryThrowHelper.SortFailed).
        public static void Sort(T[] keys, int index, int length, IComparer<T> comparer) =>
            Sort(ArraySlice(keys, index, length), comparer);

        public static void Sort(Span<T> keys, IComparer<T> comparer)
        {
            if (keys.Length < 2) return;
            try
            {
                if (comparer == null || IsDefault(comparer)) IntroSortDefault(keys, 2 * (Log2(keys.Length) + 1));
                else IntroSortComparer(keys, 2 * (Log2(keys.Length) + 1), comparer);
            }
            catch (Exception e) { throw LibraryThrowHelper.SortFailed(e, comparer); }
        }

        public static void Sort<TComparer>(Span<T> keys, TComparer comparer) where TComparer : IComparer<T>
        {
            if (keys.Length < 2) return;
            try
            {
                if (comparer == null) IntroSortDefault(keys, 2 * (Log2(keys.Length) + 1));
                else IntroSortComparer(keys, 2 * (Log2(keys.Length) + 1), comparer);
            }
            catch (Exception e) { throw LibraryThrowHelper.SortFailed(e, comparer); }
        }

        private static bool IsDefault(IComparer<T> comparer) => (object)comparer == (object)Comparer<T>.Default;

        private static int Log2(int n) => BitOperations.Log2((uint)n);

        // ---- default comparer ----------------------------------------------------------------

        public static void SortDefault(T[] keys, int index, int length) => SortDefault(ArraySlice(keys, index, length));

        public static void SortDefault(Span<T> keys)
        {
            if (keys.Length < 2) return;
            try { IntroSortDefault(keys, 2 * (Log2(keys.Length) + 1)); }
            catch (Exception e) { throw LibraryThrowHelper.SortFailed(e, null); }
        }

        private static void SwapIfGreaterDefault(Span<T> k, int i, int j)
        {
            if (CoreIntrinsics.Compare(k[i], k[j]) > 0) { T t = k[i]; k[i] = k[j]; k[j] = t; }
        }

        private static void IntroSortDefault(Span<T> keys, int depthLimit)
        {
            while (keys.Length > 1)
            {
                int partitionSize = keys.Length;
                if (partitionSize <= IntrosortSizeThreshold)
                {
                    if (partitionSize == 2) { SwapIfGreaterDefault(keys, 0, 1); return; }
                    if (partitionSize == 3)
                    {
                        SwapIfGreaterDefault(keys, 0, 1);
                        SwapIfGreaterDefault(keys, 0, 2);
                        SwapIfGreaterDefault(keys, 1, 2);
                        return;
                    }
                    for (int i = 0; i < partitionSize - 1; i++)
                    {
                        T t = keys[i + 1];
                        int j = i;
                        while (j >= 0 && CoreIntrinsics.Compare(t, keys[j]) < 0) { keys[j + 1] = keys[j]; j--; }
                        keys[j + 1] = t;
                    }
                    return;
                }
                if (depthLimit == 0) { HeapSortDefault(keys); return; }
                depthLimit--;
                int p = PartitionDefault(keys);
                IntroSortDefault(keys.Slice(p + 1), depthLimit);
                keys = keys.Slice(0, p);
            }
        }

        private static int PartitionDefault(Span<T> keys)
        {
            int hi = keys.Length - 1;
            int middle = hi >> 1;
            SwapIfGreaterDefault(keys, 0, middle);
            SwapIfGreaterDefault(keys, 0, hi);
            SwapIfGreaterDefault(keys, middle, hi);
            T pivot = keys[middle];
            T tmp = keys[middle]; keys[middle] = keys[hi - 1]; keys[hi - 1] = tmp;
            int left = 0, right = hi - 1;
            while (left < right)
            {
                while (CoreIntrinsics.Compare(keys[++left], pivot) < 0) { }
                while (CoreIntrinsics.Compare(pivot, keys[--right]) < 0) { }
                if (left >= right) break;
                tmp = keys[left]; keys[left] = keys[right]; keys[right] = tmp;
            }
            if (left != hi - 1) { tmp = keys[left]; keys[left] = keys[hi - 1]; keys[hi - 1] = tmp; }
            return left;
        }

        private static void HeapSortDefault(Span<T> keys)
        {
            int n = keys.Length;
            for (int i = n >> 1; i >= 1; i--) DownHeapDefault(keys, i, n);
            for (int i = n; i > 1; i--)
            {
                T t = keys[0]; keys[0] = keys[i - 1]; keys[i - 1] = t;
                DownHeapDefault(keys, 1, i - 1);
            }
        }

        private static void DownHeapDefault(Span<T> keys, int i, int n)
        {
            T d = keys[i - 1];
            while (i <= n >> 1)
            {
                int child = 2 * i;
                if (child < n && CoreIntrinsics.Compare(keys[child - 1], keys[child]) < 0) child++;
                if (!(CoreIntrinsics.Compare(d, keys[child - 1]) < 0)) break;
                keys[i - 1] = keys[child - 1];
                i = child;
            }
            keys[i - 1] = d;
        }

        // ---- Comparison<T> -------------------------------------------------------------------

        public static void Sort(T[] keys, int index, int length, Comparison<T> comparer) =>
            Sort(ArraySlice(keys, index, length), comparer);

        public static void Sort(Span<T> keys, Comparison<T> comparer)
        {
            if (keys.Length < 2) return;
            try { IntroSort(keys, 2 * (Log2(keys.Length) + 1), comparer); }
            catch (Exception e) { throw LibraryThrowHelper.SortFailed(e, comparer); }
        }

        private static void SwapIfGreater(Span<T> k, int i, int j, Comparison<T> c)
        {
            if (c(k[i], k[j]) > 0) { T t = k[i]; k[i] = k[j]; k[j] = t; }
        }

        private static void IntroSort(Span<T> keys, int depthLimit, Comparison<T> c)
        {
            while (keys.Length > 1)
            {
                int partitionSize = keys.Length;
                if (partitionSize <= IntrosortSizeThreshold)
                {
                    if (partitionSize == 2) { SwapIfGreater(keys, 0, 1, c); return; }
                    if (partitionSize == 3)
                    {
                        SwapIfGreater(keys, 0, 1, c);
                        SwapIfGreater(keys, 0, 2, c);
                        SwapIfGreater(keys, 1, 2, c);
                        return;
                    }
                    for (int i = 0; i < partitionSize - 1; i++)
                    {
                        T t = keys[i + 1];
                        int j = i;
                        while (j >= 0 && c(t, keys[j]) < 0) { keys[j + 1] = keys[j]; j--; }
                        keys[j + 1] = t;
                    }
                    return;
                }
                if (depthLimit == 0) { HeapSort(keys, c); return; }
                depthLimit--;
                int p = Partition(keys, c);
                IntroSort(keys.Slice(p + 1), depthLimit, c);
                keys = keys.Slice(0, p);
            }
        }

        private static int Partition(Span<T> keys, Comparison<T> c)
        {
            int hi = keys.Length - 1;
            int middle = hi >> 1;
            SwapIfGreater(keys, 0, middle, c);
            SwapIfGreater(keys, 0, hi, c);
            SwapIfGreater(keys, middle, hi, c);
            T pivot = keys[middle];
            T tmp = keys[middle]; keys[middle] = keys[hi - 1]; keys[hi - 1] = tmp;
            int left = 0, right = hi - 1;
            while (left < right)
            {
                while (c(keys[++left], pivot) < 0) { }
                while (c(pivot, keys[--right]) < 0) { }
                if (left >= right) break;
                tmp = keys[left]; keys[left] = keys[right]; keys[right] = tmp;
            }
            if (left != hi - 1) { tmp = keys[left]; keys[left] = keys[hi - 1]; keys[hi - 1] = tmp; }
            return left;
        }

        private static void HeapSort(Span<T> keys, Comparison<T> c)
        {
            int n = keys.Length;
            for (int i = n >> 1; i >= 1; i--) DownHeap(keys, i, n, c);
            for (int i = n; i > 1; i--)
            {
                T t = keys[0]; keys[0] = keys[i - 1]; keys[i - 1] = t;
                DownHeap(keys, 1, i - 1, c);
            }
        }

        private static void DownHeap(Span<T> keys, int i, int n, Comparison<T> c)
        {
            T d = keys[i - 1];
            while (i <= n >> 1)
            {
                int child = 2 * i;
                if (child < n && c(keys[child - 1], keys[child]) < 0) child++;
                if (!(c(d, keys[child - 1]) < 0)) break;
                keys[i - 1] = keys[child - 1];
                i = child;
            }
            keys[i - 1] = d;
        }

        // ---- generic IComparer<T> (avoids boxing struct comparers) -----------------------------

        private static void SwapIfGreaterComparer<TComparer>(Span<T> k, int i, int j, TComparer c) where TComparer : IComparer<T>
        {
            if (c.Compare(k[i], k[j]) > 0) { T t = k[i]; k[i] = k[j]; k[j] = t; }
        }

        private static void IntroSortComparer<TComparer>(Span<T> keys, int depthLimit, TComparer c) where TComparer : IComparer<T>
        {
            while (keys.Length > 1)
            {
                int partitionSize = keys.Length;
                if (partitionSize <= IntrosortSizeThreshold)
                {
                    if (partitionSize == 2) { SwapIfGreaterComparer(keys, 0, 1, c); return; }
                    if (partitionSize == 3)
                    {
                        SwapIfGreaterComparer(keys, 0, 1, c);
                        SwapIfGreaterComparer(keys, 0, 2, c);
                        SwapIfGreaterComparer(keys, 1, 2, c);
                        return;
                    }
                    for (int i = 0; i < partitionSize - 1; i++)
                    {
                        T t = keys[i + 1];
                        int j = i;
                        while (j >= 0 && c.Compare(t, keys[j]) < 0) { keys[j + 1] = keys[j]; j--; }
                        keys[j + 1] = t;
                    }
                    return;
                }
                if (depthLimit == 0) { HeapSortComparer(keys, c); return; }
                depthLimit--;
                int p = PartitionComparer(keys, c);
                IntroSortComparer(keys.Slice(p + 1), depthLimit, c);
                keys = keys.Slice(0, p);
            }
        }

        private static int PartitionComparer<TComparer>(Span<T> keys, TComparer c) where TComparer : IComparer<T>
        {
            int hi = keys.Length - 1;
            int middle = hi >> 1;
            SwapIfGreaterComparer(keys, 0, middle, c);
            SwapIfGreaterComparer(keys, 0, hi, c);
            SwapIfGreaterComparer(keys, middle, hi, c);
            T pivot = keys[middle];
            T tmp = keys[middle]; keys[middle] = keys[hi - 1]; keys[hi - 1] = tmp;
            int left = 0, right = hi - 1;
            while (left < right)
            {
                while (c.Compare(keys[++left], pivot) < 0) { }
                while (c.Compare(pivot, keys[--right]) < 0) { }
                if (left >= right) break;
                tmp = keys[left]; keys[left] = keys[right]; keys[right] = tmp;
            }
            if (left != hi - 1) { tmp = keys[left]; keys[left] = keys[hi - 1]; keys[hi - 1] = tmp; }
            return left;
        }

        private static void HeapSortComparer<TComparer>(Span<T> keys, TComparer c) where TComparer : IComparer<T>
        {
            int n = keys.Length;
            for (int i = n >> 1; i >= 1; i--) DownHeapComparer(keys, i, n, c);
            for (int i = n; i > 1; i--)
            {
                T t = keys[0]; keys[0] = keys[i - 1]; keys[i - 1] = t;
                DownHeapComparer(keys, 1, i - 1, c);
            }
        }

        private static void DownHeapComparer<TComparer>(Span<T> keys, int i, int n, TComparer c) where TComparer : IComparer<T>
        {
            T d = keys[i - 1];
            while (i <= n >> 1)
            {
                int child = 2 * i;
                if (child < n && c.Compare(keys[child - 1], keys[child]) < 0) child++;
                if (!(c.Compare(d, keys[child - 1]) < 0)) break;
                keys[i - 1] = keys[child - 1];
                i = child;
            }
            keys[i - 1] = d;
        }

        // ---- in-place paired introsort (keys + items) -----------------------------------------

        public static void SortPairs<TValue>(Span<T> keys, Span<TValue> items, IComparer<T> comparer)
        {
            if (keys.Length < 2) return;
            try
            {
                int depth = 2 * (Log2(keys.Length) + 1);
                if (comparer == null || IsDefault(comparer)) IntroSortDefaultPairs(keys, items, depth);
                else IntroSortPairs(keys, items, depth, comparer);
            }
            catch (Exception e) { throw LibraryThrowHelper.SortFailed(e, comparer); }
        }

        private static void SwapPairs<TValue>(Span<T> k, Span<TValue> v, int i, int j)
        {
            T kt = k[i]; k[i] = k[j]; k[j] = kt;
            TValue vt = v[i]; v[i] = v[j]; v[j] = vt;
        }

        private static void SwapIfGreaterDefaultPairs<TValue>(Span<T> k, Span<TValue> v, int i, int j)
        {
            if (CoreIntrinsics.Compare(k[i], k[j]) > 0) SwapPairs(k, v, i, j);
        }

        private static void IntroSortDefaultPairs<TValue>(Span<T> keys, Span<TValue> items, int depthLimit)
        {
            while (keys.Length > 1)
            {
                int partitionSize = keys.Length;
                if (partitionSize <= IntrosortSizeThreshold)
                {
                    if (partitionSize == 2) { SwapIfGreaterDefaultPairs(keys, items, 0, 1); return; }
                    if (partitionSize == 3)
                    {
                        SwapIfGreaterDefaultPairs(keys, items, 0, 1);
                        SwapIfGreaterDefaultPairs(keys, items, 0, 2);
                        SwapIfGreaterDefaultPairs(keys, items, 1, 2);
                        return;
                    }
                    for (int i = 0; i < partitionSize - 1; i++)
                    {
                        T kt = keys[i + 1];
                        TValue vt = items[i + 1];
                        int j = i;
                        while (j >= 0 && CoreIntrinsics.Compare(kt, keys[j]) < 0)
                        {
                            keys[j + 1] = keys[j];
                            items[j + 1] = items[j];
                            j--;
                        }
                        keys[j + 1] = kt;
                        items[j + 1] = vt;
                    }
                    return;
                }
                if (depthLimit == 0) { HeapSortDefaultPairs(keys, items); return; }
                depthLimit--;
                int p = PartitionDefaultPairs(keys, items);
                IntroSortDefaultPairs(keys.Slice(p + 1), items.Slice(p + 1), depthLimit);
                keys = keys.Slice(0, p);
                items = items.Slice(0, p);
            }
        }

        private static int PartitionDefaultPairs<TValue>(Span<T> keys, Span<TValue> items)
        {
            int hi = keys.Length - 1;
            int middle = hi >> 1;
            SwapIfGreaterDefaultPairs(keys, items, 0, middle);
            SwapIfGreaterDefaultPairs(keys, items, 0, hi);
            SwapIfGreaterDefaultPairs(keys, items, middle, hi);
            T pivot = keys[middle];
            SwapPairs(keys, items, middle, hi - 1);
            int left = 0, right = hi - 1;
            while (left < right)
            {
                while (CoreIntrinsics.Compare(keys[++left], pivot) < 0) { }
                while (CoreIntrinsics.Compare(pivot, keys[--right]) < 0) { }
                if (left >= right) break;
                SwapPairs(keys, items, left, right);
            }
            if (left != hi - 1) SwapPairs(keys, items, left, hi - 1);
            return left;
        }

        private static void HeapSortDefaultPairs<TValue>(Span<T> keys, Span<TValue> items)
        {
            int n = keys.Length;
            for (int i = n >> 1; i >= 1; i--) DownHeapDefaultPairs(keys, items, i, n);
            for (int i = n; i > 1; i--)
            {
                SwapPairs(keys, items, 0, i - 1);
                DownHeapDefaultPairs(keys, items, 1, i - 1);
            }
        }

        private static void DownHeapDefaultPairs<TValue>(Span<T> keys, Span<TValue> items, int i, int n)
        {
            T kd = keys[i - 1];
            TValue vd = items[i - 1];
            while (i <= n >> 1)
            {
                int child = 2 * i;
                if (child < n && CoreIntrinsics.Compare(keys[child - 1], keys[child]) < 0) child++;
                if (!(CoreIntrinsics.Compare(kd, keys[child - 1]) < 0)) break;
                keys[i - 1] = keys[child - 1];
                items[i - 1] = items[child - 1];
                i = child;
            }
            keys[i - 1] = kd;
            items[i - 1] = vd;
        }

        private static void SwapIfGreaterPairs<TValue>(Span<T> k, Span<TValue> v, int i, int j, IComparer<T> c)
        {
            if (c.Compare(k[i], k[j]) > 0) SwapPairs(k, v, i, j);
        }

        private static void IntroSortPairs<TValue>(Span<T> keys, Span<TValue> items, int depthLimit, IComparer<T> c)
        {
            while (keys.Length > 1)
            {
                int partitionSize = keys.Length;
                if (partitionSize <= IntrosortSizeThreshold)
                {
                    if (partitionSize == 2) { SwapIfGreaterPairs(keys, items, 0, 1, c); return; }
                    if (partitionSize == 3)
                    {
                        SwapIfGreaterPairs(keys, items, 0, 1, c);
                        SwapIfGreaterPairs(keys, items, 0, 2, c);
                        SwapIfGreaterPairs(keys, items, 1, 2, c);
                        return;
                    }
                    for (int i = 0; i < partitionSize - 1; i++)
                    {
                        T kt = keys[i + 1];
                        TValue vt = items[i + 1];
                        int j = i;
                        while (j >= 0 && c.Compare(kt, keys[j]) < 0)
                        {
                            keys[j + 1] = keys[j];
                            items[j + 1] = items[j];
                            j--;
                        }
                        keys[j + 1] = kt;
                        items[j + 1] = vt;
                    }
                    return;
                }
                if (depthLimit == 0) { HeapSortPairs(keys, items, c); return; }
                depthLimit--;
                int p = PartitionPairs(keys, items, c);
                IntroSortPairs(keys.Slice(p + 1), items.Slice(p + 1), depthLimit, c);
                keys = keys.Slice(0, p);
                items = items.Slice(0, p);
            }
        }

        private static int PartitionPairs<TValue>(Span<T> keys, Span<TValue> items, IComparer<T> c)
        {
            int hi = keys.Length - 1;
            int middle = hi >> 1;
            SwapIfGreaterPairs(keys, items, 0, middle, c);
            SwapIfGreaterPairs(keys, items, 0, hi, c);
            SwapIfGreaterPairs(keys, items, middle, hi, c);
            T pivot = keys[middle];
            SwapPairs(keys, items, middle, hi - 1);
            int left = 0, right = hi - 1;
            while (left < right)
            {
                while (c.Compare(keys[++left], pivot) < 0) { }
                while (c.Compare(pivot, keys[--right]) < 0) { }
                if (left >= right) break;
                SwapPairs(keys, items, left, right);
            }
            if (left != hi - 1) SwapPairs(keys, items, left, hi - 1);
            return left;
        }

        private static void HeapSortPairs<TValue>(Span<T> keys, Span<TValue> items, IComparer<T> c)
        {
            int n = keys.Length;
            for (int i = n >> 1; i >= 1; i--) DownHeapPairs(keys, items, i, n, c);
            for (int i = n; i > 1; i--)
            {
                SwapPairs(keys, items, 0, i - 1);
                DownHeapPairs(keys, items, 1, i - 1, c);
            }
        }

        private static void DownHeapPairs<TValue>(Span<T> keys, Span<TValue> items, int i, int n, IComparer<T> c)
        {
            T kd = keys[i - 1];
            TValue vd = items[i - 1];
            while (i <= n >> 1)
            {
                int child = 2 * i;
                if (child < n && c.Compare(keys[child - 1], keys[child]) < 0) child++;
                if (!(c.Compare(kd, keys[child - 1]) < 0)) break;
                keys[i - 1] = keys[child - 1];
                items[i - 1] = items[child - 1];
                i = child;
            }
            keys[i - 1] = kd;
            items[i - 1] = vd;
        }

        // ---- binary search (ArraySortHelper.InternalBinarySearch) ------------------------------

        public static int BinarySearch(T[] array, int index, int length, T value, IComparer<T> comparer)
        {
            int lo = index, hi = index + length - 1;
            bool useDefault = comparer == null || IsDefault(comparer);
            // .NET's ArraySortHelper: whatever the comparison throws surfaces wrapped.
            try
            {
                while (lo <= hi)
                {
                    int i = lo + ((hi - lo) >> 1);
                    int order = useDefault ? CoreIntrinsics.Compare(array[i], value) : comparer.Compare(array[i], value);
                    if (order == 0) return i;
                    if (order < 0) lo = i + 1; else hi = i - 1;
                }
            }
            catch (Exception e)
            {
                throw new InvalidOperationException("Failed to compare two elements in the array.", e);
            }
            return ~lo;
        }
    }
}

namespace CsharpcCoreLib
{
    using System.Collections.Generic;

    internal static unsafe class HashCodeSeed
    {
        internal static readonly uint Value = Generate();

        private static uint Generate()
        {
            uint seed;
            CoreIntrinsics.csrt_os_random(&seed, (nuint)sizeof(uint));
            return seed;
        }
    }

    /// <summary>
    /// System.HashCode: .NET's xxHash32-based combiner, seeded once per process from OS entropy
    /// to resist hash-flooding DoS, as in .NET.
    /// </summary>
    [Shadows("System.HashCode")]
    public struct HashCodeImpl
    {
        private const uint Prime1 = 2654435761u, Prime2 = 2246822519u, Prime3 = 3266489917u, Prime4 = 668265263u, Prime5 = 374761393u;
        private static uint Seed => HashCodeSeed.Value;
        private uint _v1, _v2, _v3, _v4, _queue1, _queue2, _queue3, _length;

        private static uint Rol(uint v, int n) => (v << n) | (v >> (32 - n));
        private static uint Round(uint hash, uint input) => Rol(hash + input * Prime2, 13) * Prime1;
        private static uint QueueRound(uint hash, uint queued) => Rol(hash + queued * Prime3, 17) * Prime4;
        private static uint MixFinal(uint hash)
        {
            hash ^= hash >> 15; hash *= Prime2;
            hash ^= hash >> 13; hash *= Prime3;
            hash ^= hash >> 16;
            return hash;
        }
        private static uint Hash<T>(T value) => value is null ? 0u : (uint)CoreIntrinsics.HashOf(value);

        public static int Combine<T1>(T1 value1)
        {
            uint hash = unchecked(Seed + Prime5 + 4);
            hash = QueueRound(hash, Hash(value1));
            return (int)MixFinal(hash);
        }

        public static int Combine<T1, T2>(T1 value1, T2 value2)
        {
            uint hash = unchecked(Seed + Prime5 + 8);
            hash = QueueRound(hash, Hash(value1));
            hash = QueueRound(hash, Hash(value2));
            return (int)MixFinal(hash);
        }

        public static int Combine<T1, T2, T3>(T1 value1, T2 value2, T3 value3)
        {
            uint hash = unchecked(Seed + Prime5 + 12);
            hash = QueueRound(hash, Hash(value1));
            hash = QueueRound(hash, Hash(value2));
            hash = QueueRound(hash, Hash(value3));
            return (int)MixFinal(hash);
        }

        private static void Initialize(out uint v1, out uint v2, out uint v3, out uint v4)
        {
            uint seed = Seed;
            v1 = unchecked(seed + Prime1 + Prime2);
            v2 = unchecked(seed + Prime2);
            v3 = seed;
            v4 = unchecked(seed - Prime1);
        }

        public static int Combine<T1, T2, T3, T4>(T1 value1, T2 value2, T3 value3, T4 value4)
        {
            Initialize(out uint v1, out uint v2, out uint v3, out uint v4);
            v1 = Round(v1, Hash(value1));
            v2 = Round(v2, Hash(value2));
            v3 = Round(v3, Hash(value3));
            v4 = Round(v4, Hash(value4));
            uint hash = Rol(v1, 1) + Rol(v2, 7) + Rol(v3, 12) + Rol(v4, 18) + 16u;
            return (int)MixFinal(hash);
        }

        public static int Combine<T1, T2, T3, T4, T5>(T1 value1, T2 value2, T3 value3, T4 value4, T5 value5)
        {
            Initialize(out uint v1, out uint v2, out uint v3, out uint v4);
            v1 = Round(v1, Hash(value1));
            v2 = Round(v2, Hash(value2));
            v3 = Round(v3, Hash(value3));
            v4 = Round(v4, Hash(value4));
            uint hash = Rol(v1, 1) + Rol(v2, 7) + Rol(v3, 12) + Rol(v4, 18) + 20u;
            hash = QueueRound(hash, Hash(value5));
            return (int)MixFinal(hash);
        }

        public static int Combine<T1, T2, T3, T4, T5, T6>(T1 value1, T2 value2, T3 value3, T4 value4, T5 value5, T6 value6)
        {
            Initialize(out uint v1, out uint v2, out uint v3, out uint v4);
            v1 = Round(v1, Hash(value1));
            v2 = Round(v2, Hash(value2));
            v3 = Round(v3, Hash(value3));
            v4 = Round(v4, Hash(value4));
            uint hash = Rol(v1, 1) + Rol(v2, 7) + Rol(v3, 12) + Rol(v4, 18) + 24u;
            hash = QueueRound(hash, Hash(value5));
            hash = QueueRound(hash, Hash(value6));
            return (int)MixFinal(hash);
        }

        public static int Combine<T1, T2, T3, T4, T5, T6, T7>(T1 value1, T2 value2, T3 value3, T4 value4, T5 value5, T6 value6, T7 value7)
        {
            Initialize(out uint v1, out uint v2, out uint v3, out uint v4);
            v1 = Round(v1, Hash(value1));
            v2 = Round(v2, Hash(value2));
            v3 = Round(v3, Hash(value3));
            v4 = Round(v4, Hash(value4));
            uint hash = Rol(v1, 1) + Rol(v2, 7) + Rol(v3, 12) + Rol(v4, 18) + 28u;
            hash = QueueRound(hash, Hash(value5));
            hash = QueueRound(hash, Hash(value6));
            hash = QueueRound(hash, Hash(value7));
            return (int)MixFinal(hash);
        }

        public static int Combine<T1, T2, T3, T4, T5, T6, T7, T8>(T1 value1, T2 value2, T3 value3, T4 value4, T5 value5, T6 value6, T7 value7, T8 value8)
        {
            Initialize(out uint v1, out uint v2, out uint v3, out uint v4);
            v1 = Round(v1, Hash(value1));
            v2 = Round(v2, Hash(value2));
            v3 = Round(v3, Hash(value3));
            v4 = Round(v4, Hash(value4));
            v1 = Round(v1, Hash(value5));
            v2 = Round(v2, Hash(value6));
            v3 = Round(v3, Hash(value7));
            v4 = Round(v4, Hash(value8));
            uint hash = Rol(v1, 1) + Rol(v2, 7) + Rol(v3, 12) + Rol(v4, 18) + 32u;
            return (int)MixFinal(hash);
        }

        public void Add<T>(T value) => AddHash(Hash(value));

        /// <summary>Four bytes at a time as ints, then the rest byte by byte (.NET's AddBytes).</summary>
        public void AddBytes(ReadOnlySpan<byte> value)
        {
            int i = 0;
            ref byte r = ref MemoryMarshal.GetReference(value);
            for (; value.Length - i >= 4; i += 4)
                AddHash(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref r, i)));
            for (; i < value.Length; i++) AddHash((uint)Unsafe.Add(ref r, i));
        }

        public void Add<T>(T value, IEqualityComparer<T> comparer) =>
            AddHash(value is null ? 0u : comparer != null ? (uint)comparer.GetHashCode(value) : Hash(value));

        private void AddHash(uint hash)
        {
            uint previous = _length++;
            uint position = previous % 4;
            if (position == 0) _queue1 = hash;
            else if (position == 1) _queue2 = hash;
            else if (position == 2) _queue3 = hash;
            else
            {
                if (previous == 3) { _v1 = unchecked(Seed + Prime1 + Prime2); _v2 = unchecked(Seed + Prime2); _v3 = Seed; _v4 = unchecked(Seed - Prime1); }
                _v1 = Round(_v1, _queue1); _v2 = Round(_v2, _queue2); _v3 = Round(_v3, _queue3); _v4 = Round(_v4, hash);
            }
        }

        public int ToHashCode()
        {
            uint length = _length;
            uint position = length % 4;
            uint hash = length < 4 ? unchecked(Seed + Prime5) : Rol(_v1, 1) + Rol(_v2, 7) + Rol(_v3, 12) + Rol(_v4, 18);
            hash += length * 4;
            if (position > 0) { hash = QueueRound(hash, _queue1); if (position > 1) { hash = QueueRound(hash, _queue2); if (position > 2) hash = QueueRound(hash, _queue3); } }
            return (int)MixFinal(hash);
        }
    }
}
