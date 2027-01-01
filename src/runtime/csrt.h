// csrt — the csharpc native runtime (GC, exception unwinding, threads, async scheduler, OS boundaries).
// See docs/04-runtime.md; library-level BCL code lives in the C# corelib and upstream IL.
//
// Object layout contract with the compiler (see docs/03-lowering.md):
//
//   object : { const csrt_MethodTable* mt; fields... }
//   string : { const csrt_MethodTable* mt; int32_t length; uint16_t chars[length]; }   // UTF-16
//   T[]    : { const csrt_MethodTable* mt; int64_t length; T data[length]; }           // data @ 16
#ifndef CSRT_H
#define CSRT_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>

// The runtime's thread-locals: local-exec (a direct thread-pointer-relative access) in an executable, which is where csrt is
// normally linked; a shared library (NativeLib=Shared, docs/04-runtime.md "Native hosting") is built with
// -DCSRT_TLS_MODEL="global-dynamic", the model that works however the library is loaded (dlopen included).
#ifndef CSRT_TLS_MODEL
#define CSRT_TLS_MODEL "local-exec"
#endif

// Environment.NewLine of the target: .NET puts it in Console.WriteLine, StringBuilder.AppendLine and
// multi-line exception messages.
#ifdef _WIN32
#define CSRT_NEWLINE "\r\n"
#else
#define CSRT_NEWLINE "\n"
#endif

// Functions that throw a managed exception. Where exceptions unwind they never return; on wasm32
// there is no unwinder: throwing records the pending exception and returns, and csharpc's
// ExceptionLowering (src/Csharpc/Wasm) makes every caller test for it (docs/adr/0011-wasm32.md).
#if defined(__wasm__) && !defined(CSRT_WASM_EXNREF)
#define CSRT_THROWS
#else
#define CSRT_THROWS _Noreturn
#endif

/// An unhandled exception was reported: end the process like .NET (SIGABRT on Unix, exit code
/// 0xE0434352 on Windows).
_Noreturn void csrt_fail_unhandled(void);

typedef struct csrt_MethodTable csrt_MethodTable;

// Interface map entry: for each interface a class implements (including inherited ones), the
// interface's identity method table and a table of implementation function pointers in the
// interface's member order. Interface calls look the table up with csrt_interface_slots.
typedef struct {
    const csrt_MethodTable* interface_type;
    void* const* slots;
} csrt_InterfaceMapEntry;

enum { CSRT_MT_ABSTRACT = 1, CSRT_MT_INTERFACE = 2, CSRT_MT_ITERATOR = 4 /* src/runtime/async.c */,
       CSRT_MT_NO_REFERENCES = 8 /* instances hold no heap references: the GC never scans them */,
       CSRT_MT_DISPOSABLE = 16 /* runtime-implemented IDisposable whose Dispose() is a no-op (wait handles, CTS) */,
       CSRT_MT_MDARRAY = 32 /* rectangular array ("System.Int32[,]"): interfaces dispatch like the untyped array tables */,
       CSRT_MT_VALUE_TYPE = 64 /* a boxed value type (`is System.ValueType`) */,
       CSRT_MT_ENUM = 128 /* a boxed enum (`is System.Enum`) */,
       CSRT_MT_DISPOSE_SLOT = 256 /* with CSRT_MT_DISPOSABLE: vtable slot 3 is its IDisposable.Dispose */,
       CSRT_MT_REFERENCE_ELEMENTS = 512 /* an array type whose elements are references (array covariance) */,
       CSRT_MT_DELEGATE = 1024 /* a delegate type (`is System.Delegate`) */,
       CSRT_MT_PRIMITIVE = 2048 /* a boxed primitive; with CSRT_MT_ENUM: `reserved` is the (underlying) CorElementType */,
       CSRT_MT_SYNTHESIZED_INTERFACE = 1 << 16 /* made by csrt from a lazy interface record (type.c) */,
       CSRT_MT_BYREF = 1 << 18 /* a by-ref type ("System.Int32&"), made by csrt for reflection (type.c): no instances */,
       CSRT_MT_SYNTHESIZED_ARRAY = 1 << 19 /* an array type made by csrt for reflection (type.c): SynthesizedArray */,
       CSRT_MT_COMPRESSED_NAME = 1 << 20 /* name holds a pool index into csrt_MtNamePool (ModuleCodeGen.MtNames.cs) */,
       CSRT_MT_TRACKED_REFERENCE = 1 << 17 /* [ObjectiveCTrackedType] (inherited) and a finalizer: ObjectiveCMarshal tracking (gc.c) */,
       CSRT_MT_DYNAMIC_CASTABLE = 1 << 21 /* class/struct implements IDynamicInterfaceCastable, or [DynamicInterfaceCastableImplementation] interface */,
       CSRT_MT_FUNCTION_POINTER = 1 << 22 /* a function pointer type (typeof(delegate*<...>)): no instances */,
       CSRT_MT_UNMANAGED_FUNCTION_POINTER = 1 << 23 /* with CSRT_MT_FUNCTION_POINTER: unmanaged calling convention */,
       CSRT_MT_REF_BITMAP = 1 << 24 /* reserved holds a 32-word GC pointer bitmap for words 1..32 after mt */ };
// Array types of integers and enums: the ECMA-335 reduced element type (4 bits: 1 int8, 2 int16, 3 int32,
// 4 int64, 5 native int), so int[] and uint[] (and an enum's array) are cast-compatible like in the CLR.
#define CSRT_MT_ELEMENT_CLASS_SHIFT 12

struct csrt_MethodTable {
    const csrt_MethodTable* base;   // null for System.Object and interfaces
    const char* name;               // fully qualified type name, UTF-8
    uint32_t instance_size;         // bytes, including the header (CSRT_MT_MDARRAY: element size)
    uint32_t flags;                 // CSRT_MT_*
    const csrt_InterfaceMapEntry* interfaces;  // all implemented interfaces (flattened)
    uint32_t interface_count;
    uint32_t reserved;              // CSRT_MT_MDARRAY: rank | (header_bytes << 16); 1D array: element size; CSRT_MT_REF_BITMAP: 32-word pointer bitmap
    // void* vtable[] follows — the compiler emits it as part of the same global.
};

// CSRT_MT_MDARRAY: low 16 bits of reserved hold the rank (1..32); high 16 bits hold the exact byte
// offset of element 0 (matching LLVM's MdArrayHeader struct layout, including alignment padding for
// over-aligned elements like Int128 / Vector128 on odd ranks).
#define CSRT_MDARRAY_RANK(mt) ((mt)->reserved & 0xFFFFu)
#define CSRT_MDARRAY_HEADER(mt) (((mt)->reserved >> 16) ? (size_t)((mt)->reserved >> 16) \
    : sizeof(csrt_Array) + (size_t)CSRT_MDARRAY_RANK(mt) * sizeof(int64_t))

typedef struct { const csrt_MethodTable* mt; } csrt_Object;
typedef struct { const csrt_MethodTable* mt; int32_t length; uint16_t chars[]; } csrt_String;
// offsetof(csrt_String, chars) is 12 on 64-bit targets (sizeof is padded to 16), so using sizeof would
// over-allocate every string by 4 bytes and push power-of-2 lengths up a GC size class.
static inline size_t csrt_string_bytes(size_t length) {
    size_t n = offsetof(csrt_String, chars) + sizeof(uint16_t) * (length + 1);
    return n < sizeof(csrt_String) ? sizeof(csrt_String) : n;
}
typedef struct { const csrt_MethodTable* mt; int64_t length; uint8_t data[]; } csrt_Array;
// Rectangular arrays (T[,]...): the total element count where csrt_Array has its length, then one
// length per dimension, then the row-major data (FunctionCodeGen.MultiDim.cs).
typedef struct { const csrt_MethodTable* mt; int64_t length; int64_t lengths[]; } csrt_MdArray;
int32_t csrt_array_rank(void* array);                               // Array.Rank of an `Array`
int64_t csrt_array_dimension_length(void* array, int32_t dimension); // Array.GetLength(d) of an `Array`
void* csrt_array_data(void* array);                                 // the first element of an `Array` of any rank

// Every method table is followed by its vtable. Slots 0..2 are System.Object's virtuals.
enum { CSRT_SLOT_TO_STRING = 0, CSRT_SLOT_EQUALS = 1, CSRT_SLOT_GET_HASH_CODE = 2 };
typedef struct { csrt_MethodTable header; void* vtable[3]; } csrt_BuiltinMethodTable;

extern const csrt_BuiltinMethodTable csrt_Object_MT;
extern const csrt_BuiltinMethodTable csrt_String_MT;
extern const csrt_BuiltinMethodTable csrt_Task_MT;  // async.c; Task<T> tables derive from it
// Array method tables (per element type, ModuleCodeGen.Bcl.cs; synthesized ones, type.c; the untagged
// tables below) end with the element type's method table, the one its instances carry, for array covariance
// (stelem.ref's store check, ldelema's exact-type check, casts between array types). NULL: a value type, or
// a reference type whose instances csharpc can't identify by one method table (no check: never throws).
typedef struct { csrt_MethodTable header; void* vtable[3]; const csrt_MethodTable* element; } csrt_ArrayMethodTable;
extern const csrt_ArrayMethodTable csrt_Array_MT;
extern const csrt_ArrayMethodTable csrt_PrimitiveArray_MT;  // arrays of non-references: never scanned by the GC
// Never instantiated: type-test targets. Boxed value types keep csrt_Object_MT as their base; `is ValueType`
// / `is Enum` test CSRT_MT_VALUE_TYPE / CSRT_MT_ENUM instead (csrt_isinst_class).
extern const csrt_BuiltinMethodTable csrt_ValueType_MT;
extern const csrt_BuiltinMethodTable csrt_Enum_MT;
extern const csrt_BuiltinMethodTable csrt_Delegate_MT;            // a failed cast to Delegate (CSRT_MT_DELEGATE)
extern const csrt_BuiltinMethodTable csrt_MulticastDelegate_MT;

// Lifecycle -------------------------------------------------------------------------------
void csrt_init(int argc, char** argv);
void csrt_init_hosted(int argc, char** argv);  // NativeLib / --splitinit: the host owns stdio (csrt.c, "Hosted runtime")
void csrt_init_once(int32_t* state, void (*body)(int, char**), int argc, char** argv);
void csrt_shutdown(void);
void csrt_shutdown_hosted(void);  // the end of __managed__Main: the host's main goes on (csrt.c)
void csrt_set_args(int argc, char** argv);
csrt_Array* csrt_get_args(void);

// Allocation (conservative mark-sweep GC in gc.c — see docs/adr/0004-memory-management.md) --
void* csrt_alloc(const csrt_MethodTable* mt, int64_t size);
csrt_Array* csrt_new_array(int64_t element_size, int64_t length);
csrt_Array* csrt_new_array_primitive(int64_t element_size, int64_t length);   // element type holds no references
void* csrt_object_memberwise_clone(void* obj);
_Noreturn void csrt_fail_fast(const uint16_t* message);
_Noreturn void csrt_pruned_virtual(void);
// The execution-context flow (threads.c): one GC object per logical flow, captured when a thread starts,
// a work item is queued or an await registers its continuation, and current while that code runs.
// The corelib keeps the current cultures in it (.NET flows them through an AsyncLocal).
extern _Thread_local __attribute__((tls_model(CSRT_TLS_MODEL))) void* csrt_tl_flow;
void* csrt_flow_get(void);
void csrt_flow_set(void* flow);
void* csrt_flow_capture(void);   // the flow work queued now carries: none while ExecutionContext.SuppressFlow is in effect
void csrt_thread_wait_enter(void);
void csrt_thread_wait_leave(void);
void* csrt_alloc_noclear(const csrt_MethodTable* mt, int64_t size);           // caller initializes every byte it reads
csrt_Array* csrt_new_array_primitive_noclear(int64_t element_size, int64_t length);
csrt_Array* csrt_span_to_array_primitive(const void* data, int32_t length, int64_t element_size);
void* csrt_byte_pool_take(int32_t bucket);
void csrt_byte_pool_put(int32_t bucket, void* array);
// Integer formatting into a caller buffer ending at `end`; returns the first character written.
char* csrt_itoa_u64(uint64_t value, char* end);
char* csrt_itoa_i64(int64_t value, char* end);
void csrt_gc_collect(void);                    // System.GC.Collect()
void csrt_gc_collect_gen(int32_t generation);  // System.GC.Collect(int)
int64_t csrt_gc_total_memory(void);  // System.GC.GetTotalMemory(bool)
void csrt_gc_enable_thread_alloc_tracking(void);
int64_t csrt_gc_allocated_bytes_for_current_thread(void);  // System.GC.GetAllocatedBytesForCurrentThread()
int32_t csrt_gc_start_no_gc_region(int64_t total_size, int32_t disallow_full_blocking);
int32_t csrt_gc_end_no_gc_region(void);
int32_t csrt_gc_no_gc_region_state(void);
#if defined(__clang__) && (defined(__x86_64__) || defined(__aarch64__))
#define CSRT_PRESERVE_MOST __attribute__((preserve_most))
#else
#define CSRT_PRESERVE_MOST
#endif
#if defined(CSRT_GC_NURSERY_DEFAULT)
// Heap reference store + card dirty (codegen write barrier; see gc.c / ADR 0004).
CSRT_PRESERVE_MOST void csrt_gc_write(void** slot, void* value);
CSRT_PRESERVE_MOST void csrt_gc_cards_dirty(void* start, size_t n);
void csrt_gc_remember(void* obj);  // scanned by every minor collection while it lives (coroutine frames)
// The runtime's own stores of a heap reference into a heap object go through these, so the nursery
// sees old-to-young edges the C code creates. A store into the object the same code just allocated,
// with no allocation in between, would be safe without (gc.c dirties chunks it hands out as old);
// the barrier is used anyway. Moves within a multi-card array (sorts, reverses) also dirty cards so
// young references moved from a dirty card into a clean card are scanned on minor collections.
// Without the nursery these are plain stores.
#define CSRT_STORE_REF(lvalue, value) csrt_gc_write((void**)&(lvalue), (void*)(value))
#define CSRT_DIRTY(start, bytes) csrt_gc_cards_dirty((void*)(start), (size_t)(bytes))
#define CSRT_DIRTY_BEFORE(start, bytes) CSRT_DIRTY(start, bytes)
#define CSRT_DIRTY_AFTER(start, bytes) ((void)(start), (void)(bytes))
#elif defined(CSRT_GC_CONCURRENT)
// Concurrent marking (--gc-concurrent, docs/adr/0020-concurrent-marking.md): while a cycle marks, a
// reference stored into the heap is logged for the marker (an incremental-update barrier); a range
// copied into the heap is logged for rescanning. Outside a cycle the barrier is the flag test.
extern volatile uint8_t csrt_gc_marking;
void csrt_gc_remember(void* obj);  // coroutine frames: rescanned by every remark while they live
CSRT_PRESERVE_MOST void csrt_gc_frame_enter(void* frame);  // a coroutine frame starts running (gc.c, concurrent marking)
CSRT_PRESERVE_MOST void csrt_gc_frame_exit(void* frame);   // ...and suspends or finishes
CSRT_PRESERVE_MOST void csrt_gc_log(void* value);
CSRT_PRESERVE_MOST void csrt_gc_log_range(void* start, size_t bytes);
CSRT_PRESERVE_MOST void csrt_gc_barrier(void* value);
CSRT_PRESERVE_MOST void csrt_gc_barrier_range(void* start, size_t bytes);
#define CSRT_STORE_REF(lvalue, value)                                          \
    do {                                                                       \
        void* _csrt_v = (void*)(value);                                        \
        if (csrt_gc_marking) csrt_gc_log(_csrt_v);                             \
        (lvalue) = _csrt_v;                                                    \
    } while (0)
#define CSRT_DIRTY(start, bytes) \
    ((void)(csrt_gc_marking ? csrt_gc_log_range((void*)(start), (size_t)(bytes)) : (void)0))
// Range copies under concurrent marking log AFTER the copy so the marker scans the newly written
// references (not the old bytes); nursery card dirtying runs BEFORE the copy (CSRT_DIRTY_BEFORE).
#define CSRT_DIRTY_BEFORE(start, bytes) ((void)(start), (void)(bytes))
#define CSRT_DIRTY_AFTER(start, bytes) CSRT_DIRTY(start, bytes)
#else
#define CSRT_STORE_REF(lvalue, value) ((void)((lvalue) = (value)))
#define CSRT_DIRTY(start, bytes) ((void)(start), (void)(bytes))
#define CSRT_DIRTY_BEFORE(start, bytes) ((void)(start), (void)(bytes))
#define CSRT_DIRTY_AFTER(start, bytes) ((void)(start), (void)(bytes))
#endif
// Weak references and ephemerons (gc.c; corelib/WeakReferences.cs). Handles are slot index + 1.
intptr_t csrt_weak_alloc(void* target, void* value, void* owner, int32_t ephemeron);
void* csrt_weak_target(intptr_t handle);
void* csrt_weak_value(intptr_t handle);
void csrt_weak_set(intptr_t handle, void* target, void* value);
void csrt_weak_free(intptr_t handle);

// Exceptions (eh.c) -----------------------------------------------------------------------------
// Exception objects: { mt, String* message, Exception* inner, String* paramName, String* actualValue,
// int32[] trace, inners, token, hresult, eh_clause, eh_frame, data, remote_trace }. Throwing raises an Itanium-ABI unwind (_Unwind_RaiseException) handled by
// csrt_personality; see eh.c. Mirrored by ModuleCodeGen.GetLibraryExceptionLayout.
typedef struct csrt_Exception {
    const csrt_MethodTable* mt;
    csrt_String* message;
    struct csrt_Exception* inner;
    csrt_String* param_name;
    csrt_String* actual_value;  // ArgumentOutOfRangeException(paramName, actualValue, message), formatted
    csrt_Array* trace;          // stack-trace frames recorded while thrown (eh.c, "Stack traces"); null: none
    csrt_Array* inners;         // AggregateException: InnerExceptions (exception pointers); null otherwise
    void* token;                // OperationCanceledException.CancellationToken (its source; null: None)
    int32_t hresult;            // HResult when set (constructor argument, the HResult setter); 0: the type's default unless hresult_set
#if UINTPTR_MAX > 0xFFFFFFFFu
    uint32_t hresult_set;       // non-zero once HResult was explicitly set (occupies the 4-byte padding before eh_clause on 64-bit)
#endif
    // The first pass's verdict while the exception propagates (eh.c, "Exception filters"): the `when`
    // clause that accepted it and its frame record, CSRT_EH_SEARCHED, or null (no filter has run).
    const void* eh_clause;
    void* eh_frame;
    void* data;                 // TaskCanceledException.Task (the canceled task); null otherwise
    csrt_String* remote_trace;  // ExceptionDispatchInfo.SetRemoteStackTrace's text, which StackTrace starts with; null: none
} csrt_Exception;
typedef struct { csrt_MethodTable header; void* vtable[5]; } csrt_ExceptionMethodTable;
enum { CSRT_SLOT_GET_MESSAGE = 3, CSRT_SLOT_GET_STACK_TRACE = 4 };

CSRT_THROWS void csrt_throw_object(void* exception);
int32_t csrt_exception_get_hresult(void* exception);
void csrt_exception_set_token(void* exception, void* token);
void* csrt_exception_get_token(void* exception);
void csrt_exception_set_hresult(void* exception, int32_t hresult);
int32_t csrt_exception_set_remote_trace(void* exception, csrt_String* text);
CSRT_THROWS void csrt_rethrow(void* exception);
CSRT_THROWS void csrt_propagate(void* exception);
// Exception filters (eh.c): the records of the try regions whose `when` clauses run in the first pass.
typedef struct csrt_EhFrame csrt_EhFrame;
void csrt_eh_push(csrt_EhFrame* frame);
void csrt_eh_enter(csrt_EhFrame* frame);
void csrt_eh_pop(csrt_EhFrame* frame);
int32_t csrt_eh_selected(void* exception, csrt_EhFrame* frame, const void* clause);
// Stack traces (docs/adr/0012-stack-traces.md): compiler-emitted site tables, registered by main.
void csrt_trace_init(const void* tables);
void csrt_trace_frame(void* unwind_exception, const void* site);   // wasm32 only
void csrt_trace_shadow_push(void* node, const void* site, const void* parent); // wasm32 only
void csrt_trace_shadow_pop(void* node);                                        // wasm32 only
void csrt_trace_finally(void* unwind_exception, const void* site, const void* parent);
void csrt_trace_new_stack(void* exception);
void csrt_trace_await(void* exception, int32_t depth);
int32_t csrt_trace_depth(void* exception);
void csrt_trace_preset(void* exception, const void* const* sites, int32_t count);
void csrt_trace_append_library(void* exception, const void* const* sites, int32_t count);
csrt_String* csrt_exception_get_stack_trace(void* exception);
csrt_String* csrt_exception_default_stack_trace(void* exception);
void* csrt_exception_capture_trace(void* exception);
CSRT_THROWS void csrt_exception_throw_captured(void* exception, void* captured);
CSRT_THROWS void csrt_throw(const csrt_MethodTable* exception_type, csrt_String* message);  // by type name
void csrt_first_chance_exception_register(void);
typedef struct csrt_TraceFrame {
    int32_t method_idx;     // index into inflated trace_names()/DMI tables (-1 = stripped or unknown)
    int32_t file_idx;       // index into csrt_TraceTables.files (-1 = none)
    int32_t line;           // 1-based line number (0 = none)
    int32_t native_offset;  // (ip - function_start) or -1
    uint32_t flags;         // TRACE_* flags (bit 8 = boundary marker after this frame)
    uint32_t reserved;
    uintptr_t rva;          // stripped mode: ip - module_base (0 if none)
} csrt_TraceFrame;
int32_t csrt_trace_has_metadata(void);
int32_t csrt_trace_capture(int32_t skip, int32_t need_file_info, int32_t skip_self, int32_t max_frames, csrt_TraceFrame** out_frames);
int32_t csrt_trace_from_exception(void* exception, int32_t skip, int32_t need_file_info, csrt_TraceFrame** out_frames);
void csrt_trace_free_captured(void* frames);
const char* csrt_trace_module_name(void);
const char* csrt_trace_frame_name(int32_t method_idx);
const char* csrt_trace_frame_file(int32_t file_idx);
const char* csrt_trace_frame_dmi(int32_t method_idx, int32_t field);
int32_t csrt_trace_delegate_dmi(const void* method_record, const char** out_name, const char** out_declaring_type, void** out_declaring_mt);
void* csrt_begin_catch(void* unwind_exception);
void csrt_use_system_resource_keys_init(void);
void csrt_exception_init(void* exception, csrt_String* message, void* inner, csrt_String* param_name);
void csrt_exception_set_actual_value(void* exception, csrt_String* actual_value);
csrt_String* csrt_object_disposed_message(csrt_String* message, csrt_String* object_name);
csrt_String* csrt_type_init_message(const char* type_name);
csrt_String* csrt_exception_get_message(void* exception);
csrt_String* csrt_exception_to_string(void* exception);
_Noreturn void csrt_unhandled_exception(void* exception);
/// Calls fn(arg); the exception that escapes it (finally blocks run), or NULL (eh.c).
void* csrt_trap_call(void (*fn)(void*), void* arg);
/// Finalizers (gc.c): an object of a class with a finalizer is allocated with csrt_alloc_finalizable, `fn` runs its
/// finalizers; GC.SuppressFinalize, GC.ReRegisterForFinalize and GC.WaitForPendingFinalizers.
void* csrt_alloc_finalizable(const csrt_MethodTable* mt, int64_t size, void (*fn)(void*));
void csrt_gc_suppress_finalize(void* obj);
void csrt_gc_reregister_finalizer(void* obj);
void csrt_gc_wait_for_pending_finalizers(void);
void* csrt_aggregate_exception_new(void** inners, int64_t count);
void csrt_exception_set_inners(void* exception, csrt_Array* inners);
int32_t csrt_exception_inner_count(void* exception);
void* csrt_exception_inner_at(void* exception, int32_t index);
void* csrt_task_canceled_exception_new(void);
void* csrt_task_canceled_exception_for(void* task);  // TaskCanceledException(Task): Task and its token
bool csrt_is_operation_canceled(void* exception);
void* csrt_operation_canceled_exception_new(void* token);
void* csrt_object_disposed_exception_new(const char* message); // ObjectDisposedException(null, message)
CSRT_THROWS void csrt_throw_invalid_cast_from(const csrt_MethodTable* from, const csrt_MethodTable* to);
csrt_String* csrt_string_from_utf8(const char* text);
csrt_String* csrt_string_from_utf8_n(const char* text, size_t n);  // validating; ill-formed -> U+FFFD
// Exact .NET char.IsWhiteSpace for BMP UTF-16 code units.
static inline bool csrt_char_is_whitespace(uint16_t c) {
    return c == ' ' || (c >= 0x09 && c <= 0x0D) || c == 0x85 || c == 0xA0 || c == 0x1680 ||
           (c >= 0x2000 && c <= 0x200A) || c == 0x2028 || c == 0x2029 || c == 0x202F || c == 0x205F || c == 0x3000;
}
void csrt_stderr_write_string(csrt_String* s);
CSRT_THROWS void csrt_throw_null_reference(void);
CSRT_THROWS void csrt_throw_index_out_of_range(void);
CSRT_THROWS void csrt_throw_rank_out_of_range(void);
CSRT_THROWS void csrt_throw_divide_by_zero(void);
CSRT_THROWS void csrt_throw_overflow(void);
// A method csharpc could not compile was called (IL front-end, docs/adr/0010-il-frontend.md): the
// compiler reported it as a warning; reaching it at run time ends the program with that message.
_Noreturn void csrt_unsupported_method(const char* message);
CSRT_THROWS void csrt_throw_negate_overflow(void);
CSRT_THROWS void csrt_throw_out_of_memory(const char* message);  // NULL: "Insufficient memory to continue..."

// CLR size limits (Array.MaxLength, string length): checked *before* any size arithmetic so a
// huge request can never wrap into an undersized allocation.
#define CSRT_MAX_ARRAY_LENGTH 0x7FFFFFC7LL
#define CSRT_MAX_STRING_LENGTH 0x3FFFFFDFLL
csrt_String* csrt_string_alloc_checked(int64_t length);  // uninitialized chars; OOM above the limit
csrt_String* csrt_string_alloc_zeroed(int64_t length);   // zero-filled; OOM above the limit
CSRT_THROWS void csrt_throw_array_type_mismatch(void);  // "Attempted to access an element as a type incompatible with the array."
CSRT_THROWS void csrt_throw_array_copy_mismatch(void);  // Array.Copy's "Source array type cannot be assigned to destination array type."
CSRT_THROWS void csrt_throw_invalid_cast_copy(void);    // Array.Copy's "At least one element in the source array could not be cast down to the destination array type."

// Type metadata (System.Type reflection, src/runtime/type.c; emitted by ModuleCodeGen.TypeInfo.cs) ---
// Generated at compile time, only for programs that use a Type member needing it: one entry per
// method table the program has (plus the types those entries refer to). Runtime functions receive
// the table as an argument, so programs that never ask pay nothing.
enum {
    CSRT_TI_CLASS = 1 << 0, CSRT_TI_VALUE_TYPE = 1 << 1, CSRT_TI_ENUM = 1 << 2, CSRT_TI_ARRAY = 1 << 3,
    CSRT_TI_PRIMITIVE = 1 << 4, CSRT_TI_ABSTRACT = 1 << 5, CSRT_TI_SEALED = 1 << 6, CSRT_TI_INTERFACE = 1 << 7,
    CSRT_TI_PUBLIC = 1 << 8, CSRT_TI_NOT_PUBLIC = 1 << 9, CSRT_TI_NESTED = 1 << 10, CSRT_TI_NESTED_PUBLIC = 1 << 11,
    CSRT_TI_NESTED_PRIVATE = 1 << 12, CSRT_TI_NESTED_ASSEMBLY = 1 << 13, CSRT_TI_NESTED_FAMILY = 1 << 14,
    CSRT_TI_NESTED_FAM_OR_ASSEM = 1 << 15, CSRT_TI_NESTED_FAM_AND_ASSEM = 1 << 16, CSRT_TI_VISIBLE = 1 << 17,
    CSRT_TI_GENERIC_TYPE = 1 << 18, CSRT_TI_GENERIC_DEFINITION = 1 << 19, CSRT_TI_CONSTRUCTED_GENERIC = 1 << 20,
    CSRT_TI_GENERIC_PARAMETER = 1 << 21, CSRT_TI_CONTAINS_GENERIC_PARAMETERS = 1 << 22, CSRT_TI_POINTER = 1 << 23,
    CSRT_TI_SZARRAY = 1 << 24, CSRT_TI_VARIABLE_BOUND_ARRAY = 1 << 25, CSRT_TI_TYPE_DEFINITION = 1 << 26,
    CSRT_TI_BYREF_LIKE = 1 << 27, CSRT_TI_NULLABLE = 1 << 28, CSRT_TI_HAS_ELEMENT_TYPE = 1 << 29,
    CSRT_TI_BYREF = 1 << 30, /* CSRT_MT_BYREF types only */
};
// Bits above 31 (uint64_t flags).
#define CSRT_TI_REFERENCE_TYPE (1ull << 32)      /* for variance and array covariance */
#define CSRT_TI_NO_HIERARCHY (1ull << 33)        /* base type not described (open generic types) */
#define CSRT_TI_SERIALIZABLE (1ull << 34)        /* Type.IsSerializable (ModuleCodeGen.TypeInfo.cs) */
#define CSRT_TI_ARRAY_INTERFACE (1ull << 35)     /* IList<T>, ICollection<T>, IEnumerable<T>, IReadOnlyList<T>, IReadOnlyCollection<T> */
#define CSRT_TI_NO_INTERFACES (1ull << 36)       /* implemented interfaces not described (open generic types) */
#define CSRT_TI_INTERFACES_INEXACT (1ull << 37)  /* the list misses interfaces .NET reports: GetInterfaces() can't answer */
#define CSRT_TI_ATTRIBUTES_EMPTY (1ull << 48)    /* type's own custom attribute list is described and empty (omitted from csrt_ReflectionTable) */
#define CSRT_TI_ATTRIBUTES_EMPTY_INHERITED (1ull << 49) /* type's inherited custom attribute list is also exact and empty */
#define CSRT_TI_NO_EETYPE (1ull << 50)            /* metadata-only type: no runtime TypeHandle */
#define CSRT_TI_GENERIC_TYPE_PARAMETER (1ull << 51)
#define CSRT_TI_GENERIC_METHOD_PARAMETER (1ull << 52)
#define CSRT_TI_NOT_BY_NAME (1ull << 53)         /* necessary for cast/isinst only: hidden from Type.GetType/Assembly.GetType */
#define CSRT_TI_RANK_SHIFT 54                    /* csrt_TypeRecord only */
#define CSRT_TI_METADATA_SERIALIZABLE (1ull << 31) /* TypeAttributes.Serializable, which an enum or delegate type need not carry */
#define CSRT_TI_BEFORE_FIELD_INIT (1ull << 38)   /* TypeAttributes.BeforeFieldInit */
#define CSRT_TI_SEQUENTIAL_LAYOUT (1ull << 39)
#define CSRT_TI_EXPLICIT_LAYOUT (1ull << 44)
#define CSRT_TI_STRING_FORMAT_SHIFT 45           /* 2 bits: TypeAttributes.StringFormatMask >> 16 */
#define CSRT_TI_SPECIAL_NAME (1ull << 47)
#define CSRT_TI_ELEMENT_CLASS_SHIFT 40           /* 4 bits: primitives that share array storage (int[] and uint[], E[]) */

// One type's metadata as the runtime reads it, unpacked from its csrt_TypeRecord the first time it is asked for.
typedef struct csrt_TypeInfo {
    const csrt_MethodTable* mt;
    const csrt_MethodTable* base;                 // Type.BaseType
    const csrt_MethodTable* element;              // Type.GetElementType(); enums: the underlying type
    const csrt_MethodTable* definition;           // Type.GetGenericTypeDefinition()
    const csrt_MethodTable* declaring;            // Type.DeclaringType
    const csrt_MethodTable* const* generic_args;  // arguments (constructed types) or parameters (definitions)
    const csrt_MethodTable* const* interfaces;    // all implemented interfaces (tagged: see csrt_TypeInfoTable)
    const char* namespace_name;                   // Type.Namespace (NULL: null)
    const char* assembly;                         // Assembly.FullName (NULL: unknown to csharpc)
    uint64_t flags;                               // CSRT_TI_*
    uint32_t generic_count;
    uint32_t interface_count;
    uint32_t rank;                                // arrays: rank; generic parameters: position; Nullable<T>: payload offset
    uint32_t variance;                            // 2 bits per generic argument: 1 = out, 2 = in
} csrt_TypeInfo;

// Synthesized T[] TypeInfo entry (type.c, Array.CreateInstance / MakeArrayType for a T[] not named at compile time).
typedef struct { csrt_ArrayMethodTable array_mt; csrt_TypeInfo info; char* name; } csrt_SynthesizedArray;

// The same in the executable: no pointers, so it needs no relocation and lives in shared read-only pages (as pointers it was
// 96 bytes a type plus 8 per argument and interface, all relocated). A type reference is 0 (none) or an index into `types` + 1;
// in an interface list, type_count + 1 + k is lazy interface k.
typedef struct csrt_TypeRecord {
    uint32_t flags_low, flags_high;               // CSRT_TI_*, and from CSRT_TI_RANK_SHIFT the rank
    uint32_t base, element, definition, declaring;
    uint32_t generic_args, interfaces;            // where the lists start in `refs`: their length, then their items; the
                                                  // arguments' variance follows them
    uint32_t names;                               // into `names`
} csrt_TypeRecord;
#define CSRT_TYPE_RECORD_FLAGS(r) ((uint64_t)(r)->flags_high << 32 | (r)->flags_low)
typedef struct { const char* namespace_name; const char* assembly; } csrt_TypeNames;

// An interface only Type.GetInterfaces() hands out (IAdditiveIdentity<int, int> on int, IList<T> on an
// array) has no method table of its own: its record (after the types' records) is referenced by number, and csrt
// synthesizes the method table (named lazy_names[k] + "[" + the arguments' names + "]" when generic) and its
// TypeInfo the first time it is needed. In a csrt_TypeInfo's `interfaces`, (k << 1 | 1).
typedef struct {
    uint32_t count;                               // types with a record: types[i] is described by records[i]
    uint32_t type_count;                          // all of `types`; those after `count` are only referred to
    uint32_t lazy_count;
    uint32_t comp_size;                           // 0: uncompressed; >0: records is [refs_count, names_count, string_count, string_bytes] (LE u32) + DEFLATE(SoA records, refs, SoA names, lazy_names, NUL strings)
    const csrt_MethodTable* const* types;
    const csrt_TypeRecord* records;               // `count`, then `lazy_count` of them (or compressed blob when comp_size > 0)
    const uint32_t* refs;                         // NULL when comp_size > 0
    const csrt_TypeNames* names;                  // NULL when comp_size > 0
    const char* const* lazy_names;                // NULL when comp_size > 0
} csrt_TypeInfoTable;

void csrt_typeinfo_enable_compression(void);

typedef struct csrt_FunctionPointerRecord {
    const csrt_MethodTable* mt;
    const csrt_MethodTable* return_mt;
    const csrt_MethodTable* const* param_mts;
    const uint8_t* param_byref;                   // NULL when no parameter is by-ref, else param_count bytes (0/1)
    uint32_t param_count;
    uint8_t return_byref;
    uint8_t is_unmanaged;
    uint16_t reserved;
} csrt_FunctionPointerRecord;

typedef struct csrt_FunctionPointerTable {
    uint32_t count;
    const csrt_FunctionPointerRecord* records;
} csrt_FunctionPointerTable;

typedef struct csrt_ArrayInitRecord {
    const csrt_MethodTable* array_mt;
    void (*ctor)(void*);
    uint32_t element_size;
    uint32_t reserved;
} csrt_ArrayInitRecord;

typedef struct csrt_ArrayInitTable {
    uint32_t count;
    const csrt_ArrayInitRecord* records;
} csrt_ArrayInitTable;

typedef struct csrt_ClassInitPlainRecord {
    const csrt_MethodTable* mt;
    void* state;
    void* body;
} csrt_ClassInitPlainRecord;

typedef struct csrt_ClassInitSharedRecord {
    const csrt_MethodTable* mt;
    void* state;
    void* arg;
} csrt_ClassInitSharedRecord;

typedef struct csrt_ClassInitTable {
    uint32_t plain_count;
    uint32_t shared_count;
    const csrt_ClassInitPlainRecord* plain;
    const csrt_ClassInitSharedRecord* shared;
    const uint16_t* shared_body_index;
    void* const* shared_bodies;
    void (*run)(void* state, void* body, void* arg, const char* type_name);
} csrt_ClassInitTable;

// Member metadata (constructors, methods, parameters, custom attributes): generated at compile time
// by ModuleCodeGen.Reflection.cs for the types the program hands to [DynamicallyAccessedMembers]
// locations (NativeAOT's model, docs/adr/0018-reflection-metadata.md), read by the corelib
// (corelib/Reflection/Members.cs). Only programs that reflect over members carry the table.
// CustomAttributeData of one attribute application: its shape, then one csrt_AttributeValue per constructor argument and per
// named argument. The corelib builds the object (RuntimeCustomAttributeDataImpl.Create). A shape is shared by the applications
// with the same constructor, argument types and named members, so an application costs its values only.
typedef struct csrt_AttributeShape {
    const csrt_MethodTable* type;   // the attribute class
    uint32_t parameter_count, fixed_count, named_count, reserved;
    const void* items[];            // the parameter types, the fixed arguments' types, then per named argument its name
                                    // (a string object, "F:" or "P:" and the member's name) and its type
} csrt_AttributeShape;
// The low two bits tell the kinds apart:
//   0: null, a string object, or a boxed primitive to copy (a constant { method table, 64-bit value }; enums: the underlying value)
//   1: a method table: its Type object    2: an array of values: { uintptr_t count; csrt_AttributeValue items[]; }
//   3: an object[]: the same with each element's method table before its value
typedef uintptr_t csrt_AttributeValue;
typedef struct csrt_AttributeData { const csrt_AttributeShape* shape; csrt_AttributeValue values[]; } csrt_AttributeData;

typedef struct csrt_AttributeRecord {
    const csrt_MethodTable* type;   // the attribute class
    void* (*create)(void);          // a new instance of the attribute, as GetCustomAttributes returns it
    const csrt_AttributeData* data; // its CustomAttributeData; NULL in a program that never asks for one
} csrt_AttributeRecord;

enum { CSRT_PARAM_HAS_DEFAULT = 1 << 16, CSRT_PARAM_BYREF = 1 << 17, CSRT_PARAM_MODREQ_IN = 1 << 18,
       CSRT_PARAM_PARAMARRAY = 1 << 19 /* `params` (the binder expands the trailing arguments) */ };  // above ParameterAttributes' 16 bits
typedef struct csrt_ParameterRecord {
    const char* name;               // UTF-8; NULL: unnamed
    const csrt_MethodTable* type;   // the parameter type (the element type for by-ref parameters)
    void* (*default_value)(void);   // CSRT_PARAM_HAS_DEFAULT: the boxed constant (NULL here: a null default)
    const csrt_AttributeRecord* attributes;
    uint32_t attribute_count;
    uint32_t flags;                 // ParameterAttributes | CSRT_PARAM_*
} csrt_ParameterRecord;

enum { CSRT_METHOD_SOURCE_LAMBDA = 1 /* a lambda/local function lowered by csharpc: no .NET name */,
       CSRT_METHOD_NO_INHERITED_ATTRIBUTES = 2 /* an override whose overridden methods have no inheritable attributes */,
       CSRT_METHOD_INIT_ONLY = 16 /* an init accessor: modreq(IsExternalInit) on its return */, CSRT_METHOD_RETURN_MODREQ_IN = 32,
       CSRT_METHOD_RETURN_ROW = 64 /* the return value has a parameter row (its ParameterInfo's name is "", not null) */,
       CSRT_METHOD_BYREF_RETURN = 8 /* return_type is the element type of a by-ref return */,
       CSRT_METHOD_GENERIC_DEFINITION = 4 /* a generic method definition: its signature's method type parameters are not described */ };
typedef struct csrt_MethodRecord {
    const char* name;                          // ".ctor" for constructors
    const csrt_MethodTable* declaring;
    const csrt_MethodTable* return_type;       // NULL: void (and constructors)
    void* (*invoke)(void* target, void* args); // object Invoke(object target, object[] args); NULL: not invokable
    const csrt_ParameterRecord* parameters;
    const csrt_AttributeRecord* attributes;
    uint32_t parameter_count;
    uint32_t attribute_count;
    uint32_t method_attributes;                // MethodAttributes
    uint32_t flags;                            // CSRT_METHOD_*
    const void* function;                      // an instance method's own function (MethodInfo.CreateDelegate); NULL: none
    const void* identity;                      // one address per method: records of the same method (in a type's list,
                                               // a property's accessor, an expression tree's ldtoken) are one MethodInfo
    const void* open_function;                 // (ignored target, this, args...) of an instance method of a class or
                                               // interface (an open instance delegate, MethodInfo.CreateDelegate); NULL: none
    const csrt_AttributeRecord* return_attributes;  // the attributes of the return parameter (MethodInfo.ReturnParameter)
    uint32_t return_attribute_count;
    uint32_t impl_attributes;                  // MethodImplAttributes
} csrt_MethodRecord;

// MethodInfo.CreateDelegate: the Invoke signatures of the delegate types the program names.
typedef struct { const csrt_MethodTable* mt; const csrt_MethodTable* return_type; const csrt_MethodTable* const* parameters;
                 uint32_t parameter_count; uint32_t byRefMask; /* bit i set if parameter i is ref/in/out */ } csrt_DelegateSignature;
void* csrt_delegate_create(const csrt_MethodTable* mt, void* target, const void* fn);
void* csrt_gc_object_base(const void* p);   // the heap object an interior pointer is in, or NULL

// Which member kinds an entry lists (DynamicallyAccessedMemberTypes they were kept for).
enum { CSRT_RI_PUBLIC_CONSTRUCTORS = 1, CSRT_RI_NONPUBLIC_CONSTRUCTORS = 2, CSRT_RI_PUBLIC_METHODS = 4,
       CSRT_RI_NONPUBLIC_METHODS = 8, CSRT_RI_ATTRIBUTES = 16, CSRT_RI_PUBLIC_PROPERTIES = 32, CSRT_RI_NONPUBLIC_PROPERTIES = 64,
       CSRT_RI_ATTRIBUTES_UNKNOWN = 128 /* the type's attributes can't be listed exactly: querying them throws */,
       CSRT_RI_PUBLIC_FIELDS = 256, CSRT_RI_NONPUBLIC_FIELDS = 512,
       CSRT_RI_PUBLIC_EVENTS = 1024, CSRT_RI_NONPUBLIC_EVENTS = 2048,
       CSRT_RI_FIELDS_HIDDEN = 8192 /* a reference-assembly type in the chain hides its non-public fields */ };
enum { CSRT_PROPERTY_PUBLIC = 1 /* an accessor is public */, CSRT_PROPERTY_STATIC = 2, CSRT_PROPERTY_BYREF = 4 /* type is the element type */, CSRT_PROPERTY_MODREQ_IN = 8 };
typedef struct csrt_PropertyRecord {
    const char* name;
    const csrt_MethodTable* type;
    const csrt_MethodRecord* getter;           // NULL: no get accessor
    const csrt_MethodRecord* setter;           // NULL: no set accessor
    const csrt_AttributeRecord* attributes;
    uint32_t attribute_count;
    uint32_t flags;                            // CSRT_PROPERTY_*
} csrt_PropertyRecord;
typedef struct csrt_FieldRecord {
    const char* name;
    const csrt_MethodTable* declaring;
    const csrt_MethodTable* type;
    void* (*get)(void* target);                // object GetValue(object target): boxed; target NULL for static fields
    void (*set)(void* target, void* value);    // SetValue (throws for constants)
    const csrt_AttributeRecord* attributes;
    uint32_t attribute_count;
    uint32_t field_attributes;                 // FieldAttributes | CSRT_FIELD_*
} csrt_FieldRecord;
enum { CSRT_FIELD_VOLATILE = 1 << 29, CSRT_FIELD_ATTRIBUTES_UNKNOWN = 1 << 30 /* the field's attributes can't be listed exactly: querying them throws */ };
enum { CSRT_EVENT_PUBLIC = 1 /* an accessor is public */, CSRT_EVENT_STATIC = 2,
       CSRT_EVENT_ATTRIBUTES_UNKNOWN = 4 /* the event's attributes can't be listed exactly: querying them throws */,
       CSRT_EVENT_HAS_OTHER_METHODS = 8 /* IL `.other` accessors, not described: GetOtherMethods throws */ };
typedef struct csrt_EventRecord {
    const char* name;
    const csrt_MethodTable* declaring;
    const csrt_MethodTable* type;              // the event handler type
    const csrt_MethodRecord* add;              // NULL: no accessor visible from the reflected type
    const csrt_MethodRecord* remove;
    const csrt_MethodRecord* raise;
    const csrt_AttributeRecord* attributes;
    uint32_t attribute_count;
    uint32_t flags;                            // CSRT_EVENT_*
    uint32_t event_attributes;                 // EventAttributes
    uint32_t reserved;
} csrt_EventRecord;
typedef struct csrt_ReflectionInfo {
    const csrt_MethodTable* mt;
    const csrt_MethodRecord* constructors;
    const csrt_MethodRecord* methods;
    const csrt_AttributeRecord* attributes;    // the type's (or generic parameter's) own custom attributes
    const csrt_PropertyRecord* properties;
    uint32_t constructor_count;
    uint32_t method_count;
    uint32_t attribute_count;
    uint32_t described;                        // CSRT_RI_*
    uint32_t property_count;
    uint32_t field_count;
    const csrt_FieldRecord* fields;
    const csrt_EventRecord* events;
    uint32_t event_count;
    const csrt_AttributeRecord* inherited_attributes;  // Type.GetCustomAttributes(inherit: true): own + inherited from the base classes
    uint32_t inherited_attribute_count;
    uint32_t inherited_known;                  // 1: the list above is exact (otherwise the query reports the base types' attributes as unknown)
} csrt_ReflectionInfo;
typedef struct { int64_t count; const csrt_ReflectionInfo* entries; } csrt_ReflectionTable;
// Compressed csrt_ReflectionTable payload (when count < 0, entries points here and entry count is -count).
typedef struct {
    const void* const* ptrs;        // deduplicated pointer pool (MTs, fn pointers, member identities, attribute data)
    const uint8_t* blob;            // DEFLATE-compressed counts header + SoA uint32 record columns + UTF-8 names
    uint32_t comp_size;
    uint32_t raw_size;
    uint32_t ptr_count;
    uint32_t reserved;
} csrt_CompressedReflection;
void csrt_reflection_enable_compression(void);

// Delegate.Method: the method a delegate's function pointer stands for.
// When count < 0, entries points to csrt_CompressedReflection and the entry count is -count.
typedef struct { const void* fn; const csrt_MethodRecord* method; } csrt_DelegateMethodEntry;
typedef struct { int64_t count; const csrt_DelegateMethodEntry* entries; } csrt_DelegateMethodTable;
// Virtual / interface delegates: (target_mt, fn) identifies the exact override on the receiver's runtime type
// (under --shared-generics several instantiations share one canonical fn in their vtables/interface maps).
// When count < 0, entries points to csrt_CompressedReflection and the entry count is -count.
typedef struct { const csrt_MethodTable* target_mt; const void* fn; const csrt_MethodRecord* method; } csrt_VirtualDelegateMethodEntry;
typedef struct { int64_t count; const csrt_VirtualDelegateMethodEntry* entries; } csrt_VirtualDelegateMethodTable;

// Type.FullName where it differs from the method table's name (generic instantiations print
// assembly-qualified arguments, generic parameters have none); `unknown`: csharpc can't tell.
// A generic instantiation's name is composed at run time, "Definition[[Arg1FullName, Arg1Assembly],...]" (each argument's
// FullName looked up the same way), instead of storing every instantiation's expanded name (a third of an expression-tree
// program's strings). codes[i] describes types[i]: 0 no FullName (null), 1 unknown, (s << 2 | 2) strings[s], (c << 2 | 3) the
// ULEB128-encoded composition at compositions + c: the definition (a string index), the argument count, then
// (type index, assembly string index) per argument. Only `types` and `strings` hold pointers (relocated); the rest is indices.
enum { CSRT_TYPE_NAME_NULL = 0, CSRT_TYPE_NAME_UNKNOWN = 1, CSRT_TYPE_NAME_STRING = 2, CSRT_TYPE_NAME_COMPOSED = 3 };
enum { CSRT_TYPE_NAME_CODES16 = 1, CSRT_TYPE_NAME_COMPRESSED = 2, CSRT_TYPE_NAME_SHARED_TYPES = 4 };
// Compressed csrt_TypeNameTable header (when CSRT_TYPE_NAME_COMPRESSED is set, `codes` points here,
// `compositions` points to the DEFLATE blob of [optional type_indices][codes][compositions][NUL-terminated strings];
// when CSRT_TYPE_NAME_SHARED_TYPES is also set, `strings` points to the program's csrt_TypeInfoTable
// and `types` holds only the `extra_types_count` MTs not in TypeInfoTable.types).
typedef struct {
    uint32_t comp_size;
    uint32_t raw_size;
    uint32_t string_count;
    uint32_t comp_bytes;
    uint32_t total_types;
    uint32_t extra_types_count;
} csrt_CompressedTypeNames;
typedef struct {
    uint32_t count;                         // types with a code
    uint32_t flags;                         // CSRT_TYPE_NAME_CODES16 | CSRT_TYPE_NAME_COMPRESSED
    const csrt_MethodTable* const* types;   // `count` of them, then those only used as arguments (named by their method tables)
    const void* codes;
    const char* const* strings;
    const uint8_t* compositions;
} csrt_TypeNameTable;

// Type system -------------------------------------------------------------------------------
void* csrt_isinst_class(void* obj, const csrt_MethodTable* type);   // obj if it is a `type`, else null
void* csrt_castclass(void* obj, const csrt_MethodTable* type);      // obj, or InvalidCastException
typedef struct csrt_VariantInterfaceRecord {
    const csrt_MethodTable* itf;
    uint32_t def_and_args;  // bits 0..4: argc (1..21), bits 5..16: def_id (1..4095), bits 17..31: args_offset (0..32767)
    uint32_t mask_or_idx;   // bit 31 = 0: 30-bit inline mask (argc <= 10); bit 31 = 1: index into masks64[] (argc 11..21)
} csrt_VariantInterfaceRecord;

typedef struct csrt_InterfaceBasesRecord {
    const csrt_MethodTable* itf;
    uint32_t bases_offset;
    uint32_t count;
} csrt_InterfaceBasesRecord;

void csrt_register_variant_interfaces_batch(const csrt_VariantInterfaceRecord* records, uint32_t count,
                                            const csrt_MethodTable* const* args_pool, const uint64_t* masks64);
void csrt_register_interface_bases_batch(const csrt_InterfaceBasesRecord* records, uint32_t count,
                                         const csrt_MethodTable* const* bases_pool);
void* const* csrt_interface_slots(void* obj, const csrt_MethodTable* interface_type);  // obj non-null
void* const* csrt_variant_interface_slots(const csrt_MethodTable* mt, const csrt_MethodTable* itf);
bool csrt_dynamic_is_implemented(void* obj, const csrt_MethodTable* interface_type, bool throw_if_not_implemented);
void* const* csrt_dynamic_interface_slots(void* obj, const csrt_MethodTable* interface_type);
void* const* csrt_tagged_array_interface_slots(const csrt_MethodTable* objmt, const csrt_MethodTable* itf);
void csrt_register_tagged_array_interface(const csrt_MethodTable* itf, void* const* slots, int32_t ref_only);
// Array covariance, called when an array's method table isn't the one of its static type (the inline test):
// stelem.ref's check (ArrayTypeMismatchException unless value is null or fits the element type) and
// ldelema's / new Span<T>(T[])'s (the element type must be exactly the static one's).
void csrt_array_store_check(void* array, void* value);
void csrt_array_exact_check(void* array, const csrt_MethodTable* expected);
// Array.Copy between arrays of reference types whose runtime element types may need a cast per element,
// and untyped System.Array copies / value-type assignability checks.
void csrt_array_copy_checked(void* source, int64_t source_index, void* destination, int64_t destination_index, int64_t length,
                             const csrt_MethodTable* destination_type);
bool csrt_array_accepts_value_type(void* array, const csrt_MethodTable* value_mt, bool is_nullable);
int32_t csrt_array_copy_untyped(void* source, int64_t source_index, void* destination, int64_t destination_index, int64_t length);
void* csrt_array_box_element(void* array, int32_t index);
bool csrt_array_unbox_element(void* array, int32_t index, void* value);
// The same through a call site's cache (a zero-initialized uint64_t per site).
void* const* csrt_interface_slots_cached(void* obj, const csrt_MethodTable* interface_type, uint64_t* site);
void* const* csrt_interface_slots_cached_shared(void* obj, const csrt_MethodTable* interface_type, uint64_t* site);
csrt_String* csrt_object_to_string(void* obj);                      // virtual ToString(); null -> ""
csrt_String* csrt_object_to_string_default(void* obj);              // System.Object.ToString()
bool csrt_object_equals_default(void* self, void* other);
int32_t csrt_object_get_hash_code_default(void* self);

// Strings -----------------------------------------------------------------------------------
csrt_String* csrt_string_concat(csrt_String* a, csrt_String* b);
csrt_String* csrt_string_concat_net(csrt_String* a, csrt_String* b);  // string.Concat / `+`: .NET's identities (#492)
csrt_String* csrt_string_empty_object(void);                        // string.Empty (csrt_string_empty)
bool csrt_string_equals(csrt_String* a, csrt_String* b);
int32_t csrt_string_get_hash_code(csrt_String* s); // Marvin, seeded per process
int32_t csrt_string_hash_chars(const uint16_t* chars, int32_t length);
uint64_t csrt_string_hash_seed(void);
void csrt_string_hash_init(void);                  // draws the seed (csrt_init)
void csrt_os_random(void* buffer, size_t count);   // OS entropy; stops the program if it fails
// Atomic Task<T> result claim + payload write + completion (CF-P0-13).
bool csrt_task_try_complete_with_result(void* task, const void* payload, int32_t bytes, bool has_refs);
void csrt_task_complete_with_result(void* task, const void* payload, int32_t bytes, bool has_refs);
void csrt_task_complete_unpublished(void* task);
bool csrt_string_is_null_or_empty(csrt_String* s);
csrt_String* csrt_string_from_i32(int32_t v);
csrt_String* csrt_string_from_i64(int64_t v);
csrt_String* csrt_string_from_u32(uint32_t v);
csrt_String* csrt_string_from_u64(uint64_t v);
csrt_String* csrt_string_from_f64(double v);
csrt_String* csrt_string_from_f32(float v);
csrt_String* csrt_string_from_bool(bool v);
csrt_String* csrt_string_from_char(uint16_t v);

// Raw RFC 1951 DEFLATE inflation (eh.c) and compressed string-literal pool (ModuleCodeGen.StringPool.cs).
bool csrt_inflate(const uint8_t* src, size_t src_len, uint8_t* dst, size_t dst_len);

typedef struct {
    uint32_t comp_offset;
    uint32_t comp_size;
    uint32_t uncomp_size;
} csrt_StringPoolChunk;

typedef struct {
    uint32_t packed;  // bits 0..14: byte offset in chunk; bit 15: 1 = UTF-16LE, 0 = ASCII; bits 16..31: chunk index
    uint32_t length;  // UTF-16 code units
} csrt_StringPoolEntry;

typedef struct {
    uint32_t id;
    csrt_String* str;
} csrt_StringPoolOverride;

typedef struct {
    const uint8_t* data;
    const csrt_StringPoolChunk* chunks;
    const csrt_StringPoolEntry* entries;
    const csrt_StringPoolOverride* overrides;
    csrt_String** cache;
    uint8_t** chunk_cache;
    uint32_t entry_count;
    uint32_t chunk_count;
    uint32_t override_count;
} csrt_StringPool;

csrt_String* csrt_str_pool_materialize(const csrt_StringPool* pool, uint32_t id);

// Constant and materialized-pool string registry for MemoryMarshal.TryGetString (#1126).
typedef struct {
    const csrt_String* const* static_strings;
    const csrt_StringPool* string_pool;
    uint32_t static_count;
} csrt_ConstantStrings;

void* csrt_find_constant_string(const csrt_ConstantStrings* desc, const void* data);

// Compressed MethodTable.name UTF-8 pool (ModuleCodeGen.MtNames.cs).
typedef struct {
    const uint8_t* data;
    const csrt_StringPoolChunk* chunks;
    const uint32_t* entries;     // bits 0..14: byte offset in chunk; bits 15..31: chunk index
    uint8_t** chunk_cache;
    uint32_t entry_count;
    uint32_t chunk_count;
} csrt_MtNamePool;

void csrt_mt_name_init(const csrt_MtNamePool* pool);
extern const char* (*csrt_mt_name_resolver)(uint32_t id);

static inline const char* csrt_mt_name(const csrt_MethodTable* mt) {
    if (!mt) return NULL;
    if (mt->flags & CSRT_MT_COMPRESSED_NAME) {
        if (!csrt_mt_name_resolver) abort();
        return csrt_mt_name_resolver((uint32_t)(uintptr_t)mt->name);
    }
    return mt->name;
}

// Console -----------------------------------------------------------------------------------
void csrt_console_write_string(csrt_String* s);
void csrt_console_write_i32(int32_t v);
void csrt_console_write_i64(int64_t v);
void csrt_console_write_u32(uint32_t v);
void csrt_console_write_u64(uint64_t v);
void csrt_console_write_bool(bool v);
void csrt_console_write_char(uint16_t v);
void csrt_console_newline(void);

// Environment / Math ---------------------------------------------------------------------------
int64_t csrt_environment_tick_count64(void);
_Noreturn void csrt_environment_exit(int32_t code);

// x86-64 runtime ISA flags returned by csrt_x86_isa() (bclmisc.c).
// Bits 0..2 match FunctionCodeGen.X86Isa.cs; bit 31 marks the cached result.
enum {
    CSRT_X86_ISA_AES_PCLMUL  = 1 << 0,
    CSRT_X86_ISA_GFNI        = 1 << 1,
    CSRT_X86_ISA_SERIALIZE   = 1 << 2,
    CSRT_X86_ISA_AVX         = 1 << 3,
    CSRT_X86_ISA_AVX2        = 1 << 4,
    CSRT_X86_ISA_FMA         = 1 << 5,
    CSRT_X86_ISA_BMI1        = 1 << 6,
    CSRT_X86_ISA_BMI2        = 1 << 7,
    CSRT_X86_ISA_LZCNT       = 1 << 8,
    CSRT_X86_ISA_AVX512      = 1 << 9,   // F + CD + BW + DQ + VL (+ AVX2 + FMA + F16C + OS ZMM state)
    CSRT_X86_ISA_AVX512_VBMI = 1 << 10,
    CSRT_X86_ISA_SSSE3       = 1 << 11,
};
#if defined(__x86_64__) || defined(_M_X64)
extern int32_t csrt_x86_isa_cache;
int32_t csrt_x86_isa(void);
static inline int32_t csrt_x86_isa_fast(void) {
    int32_t isa = __atomic_load_n(&csrt_x86_isa_cache, __ATOMIC_RELAXED);
    return __builtin_expect(isa != 0, 1) ? isa : csrt_x86_isa();
}
#endif

#ifdef _WIN32
/// The I/O completion port as the thread pool uses it (iocp.c, async.c): `run` runs a packet (true: it moved many bytes), `wait` sleeps
/// until a packet arrives (true: a completion for `run`; false: the pool's own wake-up), `wake` posts a wake-up.
typedef struct {
    bool (*run)(void* key, void* packet);
    bool (*wait)(void** key, void** packet);
    bool (*wake)(void);
} csrt_PoolPort;
#endif

// Boxing -------------------------------------------------------------------------------------
// A boxed primitive is { mt, value } with the value at offset 8. One method table per primitive,
// whose vtable formats / compares the payload (so `object o = 42; o.ToString()` is "42").
#define CSRT_BOXED_TYPES(X) \
    X(Int32, int32_t) X(Int64, int64_t) X(UInt32, uint32_t) X(UInt64, uint64_t) \
    X(Int16, int16_t) X(UInt16, uint16_t) X(Byte, uint8_t) X(SByte, int8_t) \
    X(Double, double) X(Single, float) X(Boolean, bool) X(Char, uint16_t) X(IntPtr, intptr_t) X(UIntPtr, uintptr_t)
#define CSRT_DECLARE_BOXED_MT(Name, CType) extern const csrt_BuiltinMethodTable csrt_Boxed_##Name##_MT;
CSRT_BOXED_TYPES(CSRT_DECLARE_BOXED_MT)
void* csrt_unbox(void* obj, const csrt_MethodTable* type);   // payload address, or NRE / InvalidCast (enums as their underlying type)
void* csrt_unbox_exact(void* obj, const csrt_MethodTable* type);  // the same for Nullable<T>: the exact type only

// Boxed enums: Enum.Equals (same type, same payload bytes). Structs get generated Equals/GetHashCode.
bool csrt_valuetype_equals(void* self, void* other);
// Enum.HasFlag when the boxed enum type isn't known at the call site (IL boxes after a branch merge).
// Throws on wasm return after throw (CSRT_THROWS helpers are void); keep a bool return for the fast path.
bool csrt_enum_has_flag(void* self, void* flag);

#endif
