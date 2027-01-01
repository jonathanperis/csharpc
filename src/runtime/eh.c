// csrt exception handling: exception classes, throw/rethrow, and the unwinder personality.
//
// Design (docs/adr/0005-exceptions.md):
//  * Exceptions are ordinary GC objects: { mt, message, inner, paramName, actualValue } (csrt_Exception).
//  * `throw` wraps the object in an Itanium-ABI _Unwind_Exception and calls
//    _Unwind_RaiseException (libgcc_s / libunwind). Two-phase unwinding, as in C++ and .NET.
//  * csharpc emits LLVM `invoke` + `landingpad` for calls inside try regions. Catch clauses use
//    the catch type's *method table pointer* as type-info (null = catch-all); every landing pad
//    is also a cleanup. LLVM turns that into the standard LSDA in .gcc_except_table.
//  * csrt_personality (below) parses the LSDA. Search phase: a frame "handles" the exception if
//    one of the call site's clauses names a method table on the thrown object's base chain, or is
//    a `when` clause whose filter accepts it (filters run here, in the first pass, as in .NET; see
//    "Exception filters"). Cleanup phase: every frame with a landing pad is entered; the compiled
//    code re-checks the clause types (and the filters' verdict) and either enters a handler or
//    propagates outward.
//  * If the search phase finds no handler, the exception is unhandled. Like .NET we still run
//    the finally blocks on the way out (a forced unwind), then print
//    "Unhandled exception. <ToString()>" and abort() (exit status 134).
//  * wasm32 has no unwinder (docs/adr/0011-wasm32.md): throwing stores the exception in
//    csrt_pending_exception and returns; csharpc's ExceptionLowering makes every caller test it and
//    branch to its landing-pad code or return. The same handler code runs; see the __wasm__ blocks.
#define _GNU_SOURCE
#include "csrt.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifndef __wasm__
#include <setjmp.h>
#include <unwind.h>
#ifndef _WIN32
#include <dlfcn.h>
#endif
#endif
#ifdef _WIN32
#include <windows.h>
#endif
#ifdef __APPLE__
#include <mach-o/dyld.h>
#endif

// ---------------------------------------------------------------------------------------------
// The BCL exception hierarchy csharpc knows about. User exception classes derive from these;
// csharpc references them by symbol name ("csrt_MT_" + full name with '.' -> '_').
// vtable: [ToString, Equals, GetHashCode, get_Message, get_StackTrace]
// ---------------------------------------------------------------------------------------------
#define EXC_VTABLE { (void*)csrt_exception_to_string, (void*)csrt_object_equals_default, \
                     (void*)csrt_object_get_hash_code_default, (void*)csrt_exception_get_message, \
                     (void*)csrt_exception_default_stack_trace }
#define DEF_EXC(sym, name, base) \
    const csrt_ExceptionMethodTable csrt_MT_##sym = { { base, name, sizeof(csrt_Exception), 0 }, EXC_VTABLE };

DEF_EXC(System_Exception, "System.Exception", &csrt_Object_MT.header)
DEF_EXC(System_SystemException, "System.SystemException", &csrt_MT_System_Exception.header)
DEF_EXC(System_ArgumentException, "System.ArgumentException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_ArgumentNullException, "System.ArgumentNullException", &csrt_MT_System_ArgumentException.header)
DEF_EXC(System_ArgumentOutOfRangeException, "System.ArgumentOutOfRangeException", &csrt_MT_System_ArgumentException.header)
DEF_EXC(System_InvalidOperationException, "System.InvalidOperationException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_ObjectDisposedException, "System.ObjectDisposedException", &csrt_MT_System_InvalidOperationException.header)
DEF_EXC(System_NotSupportedException, "System.NotSupportedException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_PlatformNotSupportedException, "System.PlatformNotSupportedException", &csrt_MT_System_NotSupportedException.header)
DEF_EXC(System_NotImplementedException, "System.NotImplementedException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_NullReferenceException, "System.NullReferenceException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_IndexOutOfRangeException, "System.IndexOutOfRangeException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_ArithmeticException, "System.ArithmeticException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_DivideByZeroException, "System.DivideByZeroException", &csrt_MT_System_ArithmeticException.header)
DEF_EXC(System_OverflowException, "System.OverflowException", &csrt_MT_System_ArithmeticException.header)
DEF_EXC(System_InvalidCastException, "System.InvalidCastException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_ArrayTypeMismatchException, "System.ArrayTypeMismatchException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_RankException, "System.RankException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_FormatException, "System.FormatException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_Threading_ThreadStateException, "System.Threading.ThreadStateException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_Threading_SynchronizationLockException, "System.Threading.SynchronizationLockException",
        &csrt_MT_System_SystemException.header)
DEF_EXC(System_Threading_ThreadInterruptedException, "System.Threading.ThreadInterruptedException",
        &csrt_MT_System_SystemException.header)
DEF_EXC(System_ApplicationException, "System.ApplicationException", &csrt_MT_System_Exception.header)
DEF_EXC(System_Threading_AbandonedMutexException, "System.Threading.AbandonedMutexException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_Threading_SemaphoreFullException, "System.Threading.SemaphoreFullException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_Threading_WaitHandleCannotBeOpenedException, "System.Threading.WaitHandleCannotBeOpenedException",
        &csrt_MT_System_ApplicationException.header)
DEF_EXC(System_Collections_Generic_KeyNotFoundException, "System.Collections.Generic.KeyNotFoundException",
        &csrt_MT_System_SystemException.header)
DEF_EXC(System_OperationCanceledException, "System.OperationCanceledException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_Threading_Tasks_TaskCanceledException, "System.Threading.Tasks.TaskCanceledException",
        &csrt_MT_System_OperationCanceledException.header)
DEF_EXC(System_AggregateException, "System.AggregateException", &csrt_MT_System_Exception.header)
DEF_EXC(System_OutOfMemoryException, "System.OutOfMemoryException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_TypeLoadException, "System.TypeLoadException", &csrt_MT_System_SystemException.header)
DEF_EXC(System_DllNotFoundException, "System.DllNotFoundException", &csrt_MT_System_TypeLoadException.header)
DEF_EXC(System_EntryPointNotFoundException, "System.EntryPointNotFoundException", &csrt_MT_System_TypeLoadException.header)

// ---------------------------------------------------------------------------------------------
// Exception members
// ---------------------------------------------------------------------------------------------
// Set only by csrt_use_system_resource_keys_init() from main() when UseSystemResourceKeys=true;
// LTO folds it to false in all other builds so none of the key strings stay in normal binaries.
static bool s_use_system_resource_keys = false;
void csrt_use_system_resource_keys_init(void) { s_use_system_resource_keys = true; }
#define CSRT_RESKEY(key, msg) (s_use_system_resource_keys ? (key) : (msg))

void csrt_exception_init(void* exception, csrt_String* message, void* inner, csrt_String* param_name) {
    csrt_Exception* e = exception;
    CSRT_STORE_REF(e->message, message);
    CSRT_STORE_REF(e->inner, inner);
    CSRT_STORE_REF(e->param_name, param_name);
}

// Not inlined: exception formatting is cold, and each inlined copy is two allocations' worth of code.
__attribute__((noinline)) static csrt_String* concat_utf8(csrt_String* a, const char* b) { return csrt_string_concat(a, csrt_string_from_utf8(b)); }

static bool is_exception_of(const csrt_Exception* e, const csrt_MethodTable* type) {
    for (const csrt_MethodTable* mt = e->mt; mt; mt = mt->base)
        if (mt == type) return true;
    return false;
}

/// FileNotFoundException keeps its FileName in the param_name slot (ArgumentException's ParamName).
static bool derives_from(const csrt_Exception* e, const char* name) {
    for (const csrt_MethodTable* mt = e->mt; mt; mt = mt->base) {
        const char* n = csrt_mt_name(mt);
        if (n && strcmp(n, name) == 0) return true;
    }
    return false;
}

static bool is_file_not_found(const csrt_Exception* e) { return derives_from(e, "System.IO.FileNotFoundException"); }

// Exception.Message (+ ArgumentException's " (Parameter 'x')" suffix).
csrt_String* csrt_exception_get_message(void* exception) {
    csrt_Exception* e = exception;
    csrt_String* message = e->message;
    if (!message) {
        const char* name = csrt_mt_name(e->mt);
        char buffer[512];
        snprintf(buffer, sizeof buffer, CSRT_RESKEY("Exception_WasThrown, %s", "Exception of type '%s' was thrown."), name ? name : "?");
        message = csrt_string_from_utf8(buffer);
    }
    if (e->param_name && e->param_name->length > 0 && is_exception_of(e, &csrt_MT_System_ArgumentException.header)) {
        if (s_use_system_resource_keys) {
            message = concat_utf8(message, " Arg_ParamName_Name, ");
            message = csrt_string_concat(message, e->param_name);
        } else {
            message = concat_utf8(message, " (Parameter '");
            message = csrt_string_concat(message, e->param_name);
            message = concat_utf8(message, "')");
        }
    }
    if (e->actual_value) {  // ArgumentOutOfRangeException.Message: "...\nActual value was X."
        if (s_use_system_resource_keys) {
            message = concat_utf8(message, CSRT_NEWLINE "ArgumentOutOfRange_ActualValue, ");
            message = csrt_string_concat(message, e->actual_value);
        } else {
            message = concat_utf8(message, CSRT_NEWLINE "Actual value was ");
            message = csrt_string_concat(message, e->actual_value);
            message = concat_utf8(message, ".");
        }
    }
    return message;
}

_Static_assert(sizeof(csrt_Exception) == 13 * sizeof(void*), "csrt_Exception layout must match ModuleCodeGen.GetLibraryExceptionLayout");

#if UINTPTR_MAX <= 0xFFFFFFFFu
// 32-bit targets (wasm32) have no alignment gap after `hresult`, so an explicit HResult = 0 (S_OK) is tracked
// out of line via weak slots (no owner: dead exceptions are pruned on the next lookup/update).
static bool s_hresult_zero_lock;
static void hresult_zero_lock(void) { while (__atomic_test_and_set(&s_hresult_zero_lock, __ATOMIC_ACQUIRE)) {} }
static void hresult_zero_unlock(void) { __atomic_clear(&s_hresult_zero_lock, __ATOMIC_RELEASE); }
static intptr_t* s_hresult_zero;
static size_t s_hresult_zero_count, s_hresult_zero_capacity;
static bool s_hresult_zero_any;

/// Under hresult_zero_lock: the index of `e`'s handle, or -1 (dead exceptions' handles are freed on the way).
__attribute__((noinline, cold)) static ptrdiff_t hresult_zero_find_locked(const csrt_Exception* e) {
    for (size_t i = 0; i < s_hresult_zero_count;) {
        void* target = csrt_weak_target(s_hresult_zero[i]);
        if (target == e) return (ptrdiff_t)i;
        if (!target) {
            csrt_weak_free(s_hresult_zero[i]);
            s_hresult_zero[i] = s_hresult_zero[--s_hresult_zero_count];
            continue;
        }
        i++;
    }
    return -1;
}

__attribute__((noinline, cold)) static void hresult_zero_mark(csrt_Exception* e, bool zero) {
    if (!zero && !__atomic_load_n(&s_hresult_zero_any, __ATOMIC_ACQUIRE)) return;
    hresult_zero_lock();
    ptrdiff_t at = hresult_zero_find_locked(e);
    if (!zero) {
        if (at >= 0) {
            csrt_weak_free(s_hresult_zero[at]);
            s_hresult_zero[at] = s_hresult_zero[--s_hresult_zero_count];
        }
    } else if (at < 0) {
        if (s_hresult_zero_count == s_hresult_zero_capacity) {
            size_t capacity = s_hresult_zero_capacity ? s_hresult_zero_capacity * 2 : 8;
            intptr_t* grown = realloc(s_hresult_zero, capacity * sizeof *grown);
            if (!grown) { hresult_zero_unlock(); csrt_throw_out_of_memory(NULL); return; }
            s_hresult_zero = grown;
            s_hresult_zero_capacity = capacity;
        }
        s_hresult_zero[s_hresult_zero_count++] = csrt_weak_alloc(e, NULL, NULL, 0);
        __atomic_store_n(&s_hresult_zero_any, true, __ATOMIC_RELEASE);
    }
    hresult_zero_unlock();
}

__attribute__((noinline, cold)) static bool hresult_zero_set(const csrt_Exception* e) {
    if (!__atomic_load_n(&s_hresult_zero_any, __ATOMIC_ACQUIRE)) return false;
    hresult_zero_lock();
    bool found = hresult_zero_find_locked(e) >= 0;
    hresult_zero_unlock();
    return found;
}
#endif

/// Exception.HResult: the value set (0 included), else the default .NET's constructors assign for the nearest type
/// that has one (HResults.cs), walking the method-table chain by name.
int32_t csrt_exception_get_hresult(void* exception) {
    if (!exception) csrt_throw_null_reference();
    csrt_Exception* e = exception;
#if UINTPTR_MAX > 0xFFFFFFFFu
    if (e->hresult || e->hresult_set) return e->hresult;
#else
    if (e->hresult) return e->hresult;
    if (hresult_zero_set(e)) return 0;
#endif
    static const struct { const char* name; uint32_t hresult; } defaults[] = {
        { "System.ArgumentNullException", 0x80004003 }, { "System.ArgumentOutOfRangeException", 0x80131502 },
        { "System.ArgumentException", 0x80070057 }, { "System.DivideByZeroException", 0x80020012 },
        { "System.OverflowException", 0x80131516 }, { "System.ArithmeticException", 0x80070216 },
        { "System.FormatException", 0x80131537 }, { "System.IndexOutOfRangeException", 0x80131508 },
        { "System.InvalidCastException", 0x80004002 }, { "System.ObjectDisposedException", 0x80131622 },
        { "System.InvalidOperationException", 0x80131509 }, { "System.PlatformNotSupportedException", 0x80131539 },
        { "System.NotSupportedException", 0x80131515 }, { "System.NotImplementedException", 0x80004001 },
        { "System.NullReferenceException", 0x80004003 }, { "System.OperationCanceledException", 0x8013153B },
        { "System.TimeoutException", 0x80131505 }, { "System.Collections.Generic.KeyNotFoundException", 0x80131577 },
        { "System.IO.FileNotFoundException", 0x80070002 }, { "System.IO.DirectoryNotFoundException", 0x80070003 },
        { "System.IO.PathTooLongException", 0x800700CE }, { "System.IO.EndOfStreamException", 0x80070026 },
        { "System.IO.FileLoadException", 0x80131621 }, { "System.IO.IOException", 0x80131620 },
        { "System.UnauthorizedAccessException", 0x80070005 }, { "System.OutOfMemoryException", 0x8007000E },
        { "System.ArrayTypeMismatchException", 0x80131503 }, { "System.RankException", 0x80131517 },
        { "System.TypeInitializationException", 0x80131534 }, { "System.Reflection.TargetInvocationException", 0x80131604 },
        { "System.Threading.SemaphoreFullException", 0x8013152B }, { "System.Threading.SynchronizationLockException", 0x80131518 },
        { "System.Threading.ThreadInterruptedException", 0x80131519 }, { "System.Threading.ThreadStateException", 0x80131520 },
        { "System.InsufficientExecutionStackException", 0x80131578 }, { "System.ApplicationException", 0x80131600 },
        { "System.Threading.AbandonedMutexException", 0x8013152D }, { "System.Threading.WaitHandleCannotBeOpenedException", 0x8013152C },
        { "System.SystemException", 0x80131501 }, { "System.Exception", 0x80131500 },
    };
    for (const csrt_MethodTable* mt = e->mt; mt; mt = mt->base) {
        const char* mt_name = csrt_mt_name(mt);
        if (!mt_name) continue;
        for (size_t i = 0; i < sizeof defaults / sizeof defaults[0]; i++)
            if (strcmp(mt_name, defaults[i].name) == 0) return (int32_t)defaults[i].hresult;
    }
    return (int32_t)0x80131500;
}

void csrt_exception_set_hresult(void* exception, int32_t hresult) {
    if (!exception) csrt_throw_null_reference();
    csrt_Exception* e = exception;
    e->hresult = hresult;
#if UINTPTR_MAX > 0xFFFFFFFFu
    e->hresult_set = 1;
#else
    if (hresult == 0 || __atomic_load_n(&s_hresult_zero_any, __ATOMIC_ACQUIRE)) hresult_zero_mark(e, hresult == 0);
#endif
}

void csrt_exception_set_token(void* exception, void* token) { CSRT_STORE_REF(((csrt_Exception*)exception)->token, token); }
void* csrt_exception_get_token(void* exception) {
    if (!exception) csrt_throw_null_reference();
    return ((csrt_Exception*)exception)->token;
}

void csrt_exception_set_data(void* exception, void* data) { CSRT_STORE_REF(((csrt_Exception*)exception)->data, data); }

static int32_t trace_count(const csrt_Array* trace);
static bool trace_thrown(const csrt_Exception* e);

/// ExceptionDispatchInfo.SetRemoteStackTrace: the text Exception.StackTrace starts with, as .NET's _remoteStackTraceString. Only before
/// the exception has been thrown and only once (0 otherwise: the caller throws .NET's InvalidOperationException).
int32_t csrt_exception_set_remote_trace(void* exception, csrt_String* text) {
    csrt_Exception* e = exception;
    if (e->remote_trace || trace_thrown(e) || trace_count(e->trace) > 0) return 0;
    CSRT_STORE_REF(e->remote_trace, text);
    return 1;
}
void* csrt_task_cancellation_token(void* task);
/// new TaskCanceledException(task): the Task, and its cancellation token as CancellationToken.
void csrt_exception_set_task(void* exception, void* task) {
    CSRT_STORE_REF(((csrt_Exception*)exception)->data, task);
    if (task) CSRT_STORE_REF(((csrt_Exception*)exception)->token, csrt_task_cancellation_token(task));
}
/// AbandonedMutexException(location, handle): MutexIndex (kept plus one in `token`, so the default is -1) and Mutex (`data`).
void csrt_exception_set_mutex(void* exception, int32_t index, void* mutex) {
    ((csrt_Exception*)exception)->token = (void*)(intptr_t)(index + 1);
    CSRT_STORE_REF(((csrt_Exception*)exception)->data, mutex);
}
int32_t csrt_exception_get_mutex_index(void* exception) {
    if (!exception) csrt_throw_null_reference();
    return (int32_t)(intptr_t)((csrt_Exception*)exception)->token - 1;
}
void* csrt_exception_get_data(void* exception) {
    if (!exception) csrt_throw_null_reference();
    return ((csrt_Exception*)exception)->data;
}

void csrt_exception_set_actual_value(void* exception, csrt_String* actual_value) {
    CSRT_STORE_REF(((csrt_Exception*)exception)->actual_value, actual_value);
}

// ObjectDisposedException(objectName[, message]): Message is the message (null = the default text)
// plus "\nObject name: 'X'." when the name is not empty. Exceptions are immutable, so it is built once.
csrt_String* csrt_object_disposed_message(csrt_String* message, csrt_String* object_name) {
    if (!message) message = csrt_string_from_utf8(CSRT_RESKEY("ObjectDisposed_Generic", "Cannot access a disposed object."));
    if (!object_name || object_name->length == 0) return message;
    if (s_use_system_resource_keys) {
        message = concat_utf8(message, CSRT_NEWLINE "ObjectDisposed_ObjectName_Name, ");
        return csrt_string_concat(message, object_name);
    }
    message = concat_utf8(message, CSRT_NEWLINE "Object name: '");
    message = csrt_string_concat(message, object_name);
    return concat_utf8(message, "'.");
}

// TypeInitializationException message for a throwing .cctor: built lazily on throw from the UTF-8
// metadata name so every class initializer does not carry an uncompressed UTF-16 string literal.
csrt_String* csrt_type_init_message(const char* type_name) {
    // .NET names the generic type definition (e.g. "Broken`1"), so strip any "[Args]" suffix from mt->name.
    size_t len = 0;
    if (type_name) {
        const char* bracket = strchr(type_name, '[');
        len = bracket ? (size_t)(bracket - type_name) : strlen(type_name);
    }
    if (s_use_system_resource_keys) {
        csrt_String* message = csrt_string_from_utf8("TypeInitialization_Type, ");
        return len ? csrt_string_concat(message, csrt_string_from_utf8_n(type_name, len)) : message;
    }
    csrt_String* message = csrt_string_from_utf8("The type initializer for '");
    if (len) message = csrt_string_concat(message, csrt_string_from_utf8_n(type_name, len));
    return concat_utf8(message, "' threw an exception.");
}

typedef csrt_String* (*csrt_MessageFn)(void*);

static csrt_String* virtual_message(void* exception) {
    const void* const* vtable = (const void* const*)(((csrt_Object*)exception)->mt + 1);
    return ((csrt_MessageFn)vtable[CSRT_SLOT_GET_MESSAGE])(exception);
}

// Exception.ToString(): "Type: Message\n ---> Inner\n   --- End of ... ---\n   at ..." (the stack
// trace only when the exception was thrown and the program records traces).
// The trace formatter, set by csrt_trace_init: only programs that record traces call that, so in the
// others (whose exception vtables still reach ToString) LTO drops the formatter and its tables.
static csrt_String* (*s_trace_text)(void* exception);

static csrt_String* (*s_aggregate_text)(csrt_Exception* e, csrt_String* s);

csrt_String* csrt_exception_default_stack_trace(void* exception) {
    csrt_Exception* e = exception;
    return s_trace_text ? s_trace_text(exception) : e->remote_trace;
}

static csrt_String* virtual_stack_trace(void* exception) {
    const void* const* vtable = (const void* const*)(((csrt_Object*)exception)->mt + 1);
    return ((csrt_MessageFn)vtable[CSRT_SLOT_GET_STACK_TRACE])(exception);
}

csrt_String* csrt_exception_to_string(void* exception) {
    csrt_Exception* e = exception;
    const char* name = csrt_mt_name(e->mt);
    csrt_String* s = csrt_string_from_utf8(name ? name : "?");
    csrt_String* message = virtual_message(exception);
    if (message && message->length > 0) s = csrt_string_concat(concat_utf8(s, ": "), message);
    bool file = is_file_not_found(e);
    if (file || derives_from(e, "System.IO.DirectoryNotFoundException")) {
        // FileNotFoundException.ToString(): "File name: '...'"; DirectoryNotFoundException's (.NET 11):
        // "Directory path: '...'"; both list the inner exception without the end line.
        if (e->param_name && e->param_name->length > 0)
            s = concat_utf8(csrt_string_concat(concat_utf8(s, file ? CSRT_NEWLINE "File name: '" : CSRT_NEWLINE "Directory path: '"), e->param_name), "'");
        if (e->inner) s = csrt_string_concat(concat_utf8(s, CSRT_NEWLINE " ---> "), csrt_object_to_string(e->inner));
    } else if (e->inner) {
        s = csrt_string_concat(concat_utf8(s, CSRT_NEWLINE " ---> "), csrt_object_to_string(e->inner));
        s = concat_utf8(s, CSRT_NEWLINE "   --- End of inner exception stack trace ---");
    }
    csrt_String* trace = virtual_stack_trace(exception);
    if (trace) s = csrt_string_concat(concat_utf8(s, CSRT_NEWLINE), trace);
    if (e->inners && s_aggregate_text) s = s_aggregate_text(e, s);
    return s;
}

// ---------------------------------------------------------------------------------------------
// Stack traces (docs/adr/0012-stack-traces.md)
//
// csharpc gives every call site of the program's own code that may throw a landing pad of its own
// whose first catch clause is the site's descriptor (method, flags, file and line; csrt_TraceSite), a
// compiler-emitted constant the personality tells from a method table by its tag. During
// the search phase the personality walks the frames from the throw point up to the catching frame --
// exactly the frame list .NET records -- and appends each descriptor it meets to the exception;
// inlined code carries its callers' clauses too, so inlined frames are listed. Descriptors never
// select a handler and the pads have no cleanup of their own, so phase 2 doesn't stop in frames that
// only record. Programs that never look at a stack trace have neither the clauses nor the tables.
//
// An exception re-raised from a frame already recorded (finally blocks and non-matching handlers
// rethrow, `throw;`) must not list it again: the trace keeps the highest frame (CFA) recorded, and
// the search records only frames above it. An await, an iterator's MoveNext and
// ExceptionDispatchInfo continue on another part of the stack: csrt_trace_new_stack forgets it.
//
// wasm32 has no unwinder: the landing-pad code itself records (csrt_trace_frame), as
// ExceptionLowering branches to every pad on its way out.
//
// Frames: trace = an array of { count, frame, site*... }; a null site is the "--- End of stack trace
// from previous location ---" line ExceptionDispatchInfo.Throw() adds.
// ---------------------------------------------------------------------------------------------
// A site's word: the tag in bits 63-48 (not a canonical address: no method table starts with it; the
// filters' csrt_EhClause magic has another), the flags in bits 47-44, the method in bits 27-0.
// flags: TRACE_ASYNC, TRACE_HIDDEN, TRACE_TAILCALL (CodeGen/StackTraces.cs, FrameFlags); TRACE_LOCATED: { file, line } follow.
#define CSRT_TRACE_SITE_TAG 0xC5A8u
typedef struct { uint64_t word; } csrt_TraceSite;
typedef struct { csrt_TraceSite site; int32_t file, line; } csrt_TraceSiteLocated;
enum { TRACE_ASYNC = 1, TRACE_HIDDEN = 2, TRACE_LOCATED = 4, TRACE_TAILCALL = 8 };
static bool trace_is_site(const void* type) { return (*(const uint64_t*)type >> 48) == CSRT_TRACE_SITE_TAG; }
static uint32_t trace_flags(const csrt_TraceSite* site) { return (uint32_t)(site->word >> 44) & 0xF; }
static uint32_t trace_method(const csrt_TraceSite* site) { return (uint32_t)site->word & 0xFFFFFFF; }
typedef struct {
    const uint8_t* names;        // the frames' text ("Namespace.Type.Method(Int32 x)", formatted like .NET's
                                 // StackTrace), '\0'-terminated one after the other, DEFLATE-compressed
    uint32_t names_size;         // compressed bytes
    uint32_t names_length;       // inflated bytes
    uint32_t method_count;
    uint32_t inlined_count;
    uint32_t inlined_size;       // compressed bytes of delta-encoded little-endian uint64_t pairs
    const char* const* files;    // document paths, as the PDB records them
    const uint8_t* inlined;      // DEFLATE-compressed deltas of sorted (inlinee << 32 | inliner) pairs: framework
                                 // methods .NET's ReadyToRun code inlined into another (CodeGen/ReadyToRunInlines.cs)
} csrt_TraceTables;

// preset: the frames are library frames set before the throw (csrt_trace_preset), kept by it.
// frame_last: the outermost site recorded in `frame` (see the personality: a rethrow from a handler of code inlined into that frame
// goes on with the frames inlined further out).
typedef struct { int32_t count; int32_t preset; uint64_t frame; const csrt_TraceSite* frame_last; const csrt_TraceSite* sites[]; } TraceData;
enum { TRACE_HEADER = (int32_t)(sizeof(TraceData) / sizeof(void*)) };

static const csrt_TraceTables* s_trace;
#define TRACE_PREVIOUS_LOCATION ((const csrt_TraceSite*)0)

void csrt_trace_init(const void* tables) { s_trace = tables; s_trace_text = csrt_exception_get_stack_trace; }

static TraceData* trace_data(const csrt_Array* trace) { return trace ? (TraceData*)trace->data : NULL; }
static int32_t trace_count(const csrt_Array* trace) { return trace ? trace_data(trace)->count : 0; }

static csrt_Array* trace_copy(const csrt_Array* trace, int32_t capacity) {
    csrt_Array* copy = csrt_new_array_primitive(sizeof(void*), TRACE_HEADER + capacity);
    if (!copy) return NULL;
    if (trace) memcpy(copy->data, trace->data, sizeof(TraceData) + sizeof(void*) * (size_t)trace_count(trace));
    return copy;
}

static void trace_append(csrt_Exception* e, const csrt_TraceSite* site) {
    int32_t count = trace_count(e->trace);
    if (!e->trace || TRACE_HEADER + count >= e->trace->length) {
        csrt_Array* grown = trace_copy(e->trace, 2 * count + 8);
        if (!grown) return;
        CSRT_STORE_REF(e->trace, grown);
    }
    TraceData* data = trace_data(e->trace);
    if (!data) return;
    data->sites[count] = site;
    data->count = count + 1;
}

// Without stack traces (s_trace null) `trace` never holds frames, yet .NET's SetRemoteStackTrace must still fail once
// the exception has been thrown (its _stackTrace is set then). A throw leaves this shared empty trace in it instead:
// outside the heap (the collector ignores it, and the store needs no barrier), read as holding no frame, and never
// written through (nothing appends without s_trace; trace_append would copy it into a new array first).
// (csrt_Array's layout: the method table, the length in pointer-sized elements, then the TraceData.)
static struct { const csrt_MethodTable* mt; int64_t length; uint64_t data[TRACE_HEADER]; } s_thrown_without_trace = { NULL, TRACE_HEADER, { 0 } };
_Static_assert(offsetof(__typeof__(s_thrown_without_trace), data) == offsetof(csrt_Array, data), "csrt_Array layout");

static void trace_mark_thrown(csrt_Exception* e) {
    if (!s_trace && !e->trace) e->trace = (csrt_Array*)&s_thrown_without_trace;
}

static bool trace_thrown(const csrt_Exception* e) { return e->trace == (const csrt_Array*)&s_thrown_without_trace; }

/// `throw e`: a new list of frames (unless library frames were just preset for this throw).
static void trace_reset(csrt_Exception* e) {
    // s_trace is only written by csrt_trace_init: in programs without traces LTO folds it to null and
    // drops this from every throw site (which wasm32 inlines).
    if (!s_trace || !e->trace) return;
    TraceData* data = trace_data(e->trace);
    if (!data->preset) data->count = 0;
    data->preset = 0;
    data->frame = 0;
}

void csrt_trace_new_stack(void* exception) {
    csrt_Exception* e = exception;
    if (e && e->trace) trace_data(e->trace)->frame = 0;
}

/// The number of stack-trace entries of an exception (0 in programs without stack traces).
int32_t csrt_trace_depth(void* exception) {
    if (!s_trace || !exception) return 0;
    return trace_count(((csrt_Exception*)exception)->trace);
}

/// `await` (GetResult) of a faulted task: .NET rethrows the exception the task captured through
/// ExceptionDispatchInfo, so its trace goes on after a "previous location" marker -- which the text
/// leaves out when the frame before it is an async method's (csrt_exception_get_stack_trace).
/// `depth`: the frames the exception had when it faulted the task (csrt_trace_depth). .NET captured
/// them then, so every await of the task starts from those, however often it is awaited.
void csrt_trace_await(void* exception, int32_t depth) {
    csrt_Exception* e = exception;
    if (!s_trace || !e || !e->trace) return;
    TraceData* data = trace_data(e->trace);
    data->frame = 0;
    if (depth > 0 && depth < data->count) data->count = depth;
    // Library frames preset for this rethrow (a socket operation's GetResult, csrt_trace_preset): .NET
    // throws the exception there, on the awaiting stack, so its trace goes straight on.
    if (data->preset) { data->preset = 0; return; }
    if (data->count > 0 && data->sites[data->count - 1] != TRACE_PREVIOUS_LOCATION) trace_append(e, TRACE_PREVIOUS_LOCATION);
}

/// The corelib's stand-in for the frames .NET's own library code lists below the program's (e.g.
/// "System.Collections.Generic.Dictionary`2.get_Item(TKey key)"): the next throw of the exception
/// starts its trace with them (CoreIntrinsics.LibraryFrames).
/// The same for an exception in flight (a corelib `when` filter): append them.
void csrt_trace_append_library(void* exception, const void* const* sites, int32_t count) {
    if (!s_trace || !exception) return;
    for (int32_t i = 0; i < count; i++) trace_append(exception, sites[i]);
}

void csrt_trace_preset(void* exception, const void* const* sites, int32_t count) {
    csrt_Exception* e = exception;
    if (!s_trace || !e || count < 0 || count > INT32_MAX - 8 - TRACE_HEADER) return;
    csrt_Array* trace = trace_copy(NULL, count + 8);
    if (!trace) return;  // out of memory (polling wasm32 returns from the throw): keep the old trace
    CSRT_STORE_REF(e->trace, trace);
    TraceData* data = trace_data(e->trace);
    memcpy(data->sites, sites, sizeof(void*) * (size_t)count);
    data->count = count;
    data->preset = 1;
}

// ---------------------------------------------------------------------------------------------
// The frame names: inflated (RFC 1951 DEFLATE, as the compiler's System.IO.Compression wrote them) the
// first time a trace is formatted. The input is the compiler's own constant, but the decoder still
// checks every bound: a malformed table fails the inflation, never reads or writes out of range.
// ---------------------------------------------------------------------------------------------
typedef struct {
    const uint8_t* in; size_t in_length, in_pos;
    uint32_t bits; int32_t bit_count;
    uint8_t* out; size_t out_length, out_pos;
} Inflater;

typedef struct { int16_t count[16]; int16_t symbol[288]; } Huffman;

static int32_t inflate_bits(Inflater* s, int32_t need) {
    uint32_t value = s->bits;
    while (s->bit_count < need) {
        if (s->in_pos >= s->in_length) return -1;
        value |= (uint32_t)s->in[s->in_pos++] << s->bit_count;
        s->bit_count += 8;
    }
    s->bits = need < 32 ? value >> need : 0;
    s->bit_count -= need;
    return (int32_t)(value & ((1u << need) - 1u));
}

/// Canonical Huffman code from code lengths: false when over-subscribed (incomplete codes are allowed).
static bool huffman_build(Huffman* h, const int16_t* lengths, int32_t n) {
    memset(h->count, 0, sizeof h->count);
    for (int32_t symbol = 0; symbol < n; symbol++) h->count[lengths[symbol]]++;
    int32_t left = 1;
    for (int32_t length = 1; length < 16; length++) {
        left = (left << 1) - h->count[length];
        if (left < 0) return false;
    }
    int16_t offsets[16];
    offsets[1] = 0;
    for (int32_t length = 1; length < 15; length++) offsets[length + 1] = (int16_t)(offsets[length] + h->count[length]);
    for (int32_t symbol = 0; symbol < n; symbol++)
        if (lengths[symbol] != 0) h->symbol[offsets[lengths[symbol]]++] = (int16_t)symbol;
    return true;
}

static int32_t huffman_decode(Inflater* s, const Huffman* h) {
    int32_t code = 0, first = 0, index = 0;
    for (int32_t length = 1; length < 16; length++) {
        int32_t bit = inflate_bits(s, 1);
        if (bit < 0) return -1;
        code |= bit;
        int32_t count = h->count[length];
        if (code - count < first) return h->symbol[index + (code - first)];
        index += count;
        first = (first + count) << 1;
        code <<= 1;
    }
    return -1;
}

static bool inflate_codes(Inflater* s, const Huffman* lengths, const Huffman* distances) {
    static const int16_t length_base[29] = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
    static const int16_t length_extra[29] = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
    static const int16_t distance_base[30] = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577 };
    static const int16_t distance_extra[30] = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13 };
    for (;;) {
        int32_t symbol = huffman_decode(s, lengths);
        if (symbol < 0) return false;
        if (symbol < 256) {
            if (s->out_pos >= s->out_length) return false;
            s->out[s->out_pos++] = (uint8_t)symbol;
            continue;
        }
        if (symbol == 256) return true;
        symbol -= 257;
        if (symbol >= 29) return false;
        int32_t extra = inflate_bits(s, length_extra[symbol]);
        if (extra < 0) return false;
        size_t length = (size_t)(length_base[symbol] + extra);
        int32_t code = huffman_decode(s, distances);
        if (code < 0 || code >= 30) return false;
        extra = inflate_bits(s, distance_extra[code]);
        if (extra < 0) return false;
        size_t distance = (size_t)(distance_base[code] + extra);
        if (distance > s->out_pos || length > s->out_length - s->out_pos) return false;
        for (size_t i = 0; i < length; i++, s->out_pos++) s->out[s->out_pos] = s->out[s->out_pos - distance];
    }
}

static bool inflate_dynamic(Inflater* s, Huffman* lengths, Huffman* distances) {
    static const uint8_t order[19] = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
    int32_t nlen = inflate_bits(s, 5), ndist = inflate_bits(s, 5), ncode = inflate_bits(s, 4);
    if (nlen < 0 || ndist < 0 || ncode < 0) return false;
    nlen += 257; ndist += 1; ncode += 4;
    if (nlen > 286 || ndist > 30) return false;
    int16_t code_lengths[320] = { 0 };
    for (int32_t i = 0; i < ncode; i++) {
        int32_t bits = inflate_bits(s, 3);
        if (bits < 0) return false;
        code_lengths[order[i]] = (int16_t)bits;
    }
    Huffman code;
    if (!huffman_build(&code, code_lengths, 19)) return false;
    memset(code_lengths, 0, sizeof code_lengths);
    for (int32_t i = 0; i < nlen + ndist;) {
        int32_t symbol = huffman_decode(s, &code);
        if (symbol < 0) return false;
        if (symbol < 16) { code_lengths[i++] = (int16_t)symbol; continue; }
        int16_t value = 0;
        int32_t repeat;
        if (symbol == 16) {
            if (i == 0) return false;
            value = code_lengths[i - 1];
            repeat = inflate_bits(s, 2); if (repeat < 0) return false; repeat += 3;
        } else if (symbol == 17) {
            repeat = inflate_bits(s, 3); if (repeat < 0) return false; repeat += 3;
        } else {
            repeat = inflate_bits(s, 7); if (repeat < 0) return false; repeat += 11;
        }
        if (i + repeat > nlen + ndist) return false;
        while (repeat-- > 0) code_lengths[i++] = value;
    }
    if (code_lengths[256] == 0) return false;  // no end-of-block code
    return huffman_build(lengths, code_lengths, nlen) && huffman_build(distances, code_lengths + nlen, ndist);
}

static bool inflate_all(Inflater* s) {
    Huffman* lengths = malloc(sizeof(Huffman) * 2);
    if (!lengths) return false;
    Huffman* distances = lengths + 1;
    bool ok = true;
    for (int32_t last = 0; ok && !last;) {
        last = inflate_bits(s, 1);
        int32_t type = inflate_bits(s, 2);
        if (last < 0 || type < 0) { ok = false; break; }
        if (type == 0) {
            // Stored: byte-aligned length, its complement, the bytes.
            s->bits = 0; s->bit_count = 0;
            if (s->in_length - s->in_pos < 4) { ok = false; break; }
            size_t length = s->in[s->in_pos] | ((size_t)s->in[s->in_pos + 1] << 8);
            size_t complement = s->in[s->in_pos + 2] | ((size_t)s->in[s->in_pos + 3] << 8);
            s->in_pos += 4;
            if (length != (~complement & 0xFFFF) || length > s->in_length - s->in_pos || length > s->out_length - s->out_pos) { ok = false; break; }
            memcpy(s->out + s->out_pos, s->in + s->in_pos, length);
            s->in_pos += length; s->out_pos += length;
        } else if (type == 1) {
            int16_t fixed[288 + 30];
            for (int32_t i = 0; i < 144; i++) fixed[i] = 8;
            for (int32_t i = 144; i < 256; i++) fixed[i] = 9;
            for (int32_t i = 256; i < 280; i++) fixed[i] = 7;
            for (int32_t i = 280; i < 288; i++) fixed[i] = 8;
            for (int32_t i = 0; i < 30; i++) fixed[288 + i] = 5;
            ok = huffman_build(lengths, fixed, 288) && huffman_build(distances, fixed + 288, 30) && inflate_codes(s, lengths, distances);
        } else if (type == 2) {
            ok = inflate_dynamic(s, lengths, distances) && inflate_codes(s, lengths, distances);
        } else ok = false;
    }
    free(lengths);
    return ok && s->out_pos == s->out_length;
}

bool csrt_inflate(const uint8_t* src, size_t src_len, uint8_t* dst, size_t dst_len) {
    if (dst_len == 0) return true;
    if (!src || !dst) return false;
    Inflater s = { .in = src, .in_length = src_len, .out = dst, .out_length = dst_len };
    return inflate_all(&s);
}

static const char* const* s_trace_names;  // 0..method_count-1: frame text; method_count..4*method_count-1: DMI (name, type, assembly)

static bool trace_read_uleb128(const uint8_t* data, uint32_t length, uint32_t* pos, uint64_t* out) {
    uint64_t v = 0;
    unsigned shift = 0;
    while (*pos < length) {
        uint8_t b = data[(*pos)++];
        if (shift >= 64 || (shift == 63 && (b & 0x7eu))) return false;
        v |= (uint64_t)(b & 0x7fu) << shift;
        if ((b & 0x80u) == 0) { *out = v; return true; }
        shift += 7;
    }
    return false;
}

static bool trace_derive_dmi(const char* frame, size_t* type_len, size_t* name_off, size_t* name_len) {
    const char* p = strchr(frame, '(');
    if (!p || p == frame) return false;
    size_t name_end = (size_t)(p - frame);
    if (frame[name_end - 1] == ']') {
        int d = 0;
        size_t j = name_end;
        while (j > 0) {
            j--;
            if (frame[j] == ']') d++;
            else if (frame[j] == '[') { d--; if (d == 0) break; }
        }
        if (j == 0 || d != 0) return false;
        name_end = j;
    }
    int depth = 0;
    size_t dot = 0;
    bool found_dot = false;
    for (size_t j = name_end; j > 0; ) {
        j--;
        char c = frame[j];
        if (c == ']' || c == '>') depth++;
        else if (c == '[' || c == '<') { if (depth > 0) depth--; }
        else if (c == '.' && depth == 0) { dot = j; found_dot = true; break; }
    }
    if (found_dot && dot > 1 && frame[dot - 1] == '.') dot--;
    if (!found_dot || dot == 0 || dot + 1 >= name_end) return false;
    *type_len = dot;
    *name_off = dot + 1;
    *name_len = name_end - (dot + 1);
    return true;
}

static const char* const* trace_names(void) {
    const char* const* names = __atomic_load_n(&s_trace_names, __ATOMIC_ACQUIRE);
    if (names) return names;
    uint32_t count = s_trace->method_count, length = s_trace->names_length;
    char* text = malloc(length ? length : 1);
    if (count > SIZE_MAX / 4) abort();
    const char** index = calloc(count ? (size_t)count * 4 : 1, sizeof(char*));
    char* derived_buf = NULL;
    if (!text || !index) abort();
    Inflater s = { .in = s_trace->names, .in_length = s_trace->names_size, .out = (uint8_t*)text, .out_length = length };
    uint32_t found = 0;
    uint32_t pos = 0;
    bool ok = false;
    if (inflate_all(&s)) {
        ok = true;
        for (; found < count; found++) {
            if (pos >= length) { ok = false; break; }
            index[found] = text + pos;
            while (pos < length && text[pos]) pos++;
            if (pos >= length) { ok = false; break; }
            pos++;
        }
        if (ok && pos < length) {
            uint64_t nt_count_u64 = 0, asm_count_u64 = 0;
            const char** nt_pool = NULL;
            const char** asm_pool = NULL;
            uint8_t* derived_mask = count ? calloc(count, 1) : NULL;
            if (count && !derived_mask) abort();
            if (!trace_read_uleb128((const uint8_t*)text, length, &pos, &nt_count_u64) || nt_count_u64 > length) {
                ok = false;
            } else {
                uint32_t nt_count = (uint32_t)nt_count_u64;
                nt_pool = nt_count ? malloc((size_t)nt_count * sizeof(char*)) : NULL;
                if (nt_count && !nt_pool) abort();
                for (uint32_t p = 0; p < nt_count; p++) {
                    if (pos >= length) { ok = false; break; }
                    nt_pool[p] = text + pos;
                    while (pos < length && text[pos]) pos++;
                    if (pos >= length) { ok = false; break; }
                    pos++;
                }
                if (ok && (!trace_read_uleb128((const uint8_t*)text, length, &pos, &asm_count_u64) || asm_count_u64 > length))
                    ok = false;
                uint32_t asm_count = ok ? (uint32_t)asm_count_u64 : 0;
                if (ok) {
                    asm_pool = asm_count ? malloc((size_t)asm_count * sizeof(char*)) : NULL;
                    if (asm_count && !asm_pool) abort();
                    for (uint32_t p = 0; p < asm_count; p++) {
                        if (pos >= length) { ok = false; break; }
                        asm_pool[p] = text + pos;
                        while (pos < length && text[pos]) pos++;
                        if (pos >= length) { ok = false; break; }
                        pos++;
                    }
                }
                size_t derived_bytes = 0;
                for (uint32_t i = 0; ok && i < count; i++) {
                    uint64_t val = 0;
                    if (!trace_read_uleb128((const uint8_t*)text, length, &pos, &val)) { ok = false; break; }
                    if (val == 0) {
                        size_t tlen, noff, nlen;
                        if (!trace_derive_dmi(index[i], &tlen, &noff, &nlen)) { ok = false; break; }
                        derived_mask[i] |= 1u;
                        derived_bytes += nlen + 1;
                    } else if (val < 4 || val - 4 >= nt_count) {
                        ok = false;
                        break;
                    } else {
                        index[count + i * 3 + 0] = nt_pool[(uint32_t)(val - 4)];
                    }
                }
                for (uint32_t i = 0; ok && i < count; i++) {
                    uint64_t val = 0;
                    if (!trace_read_uleb128((const uint8_t*)text, length, &pos, &val)) { ok = false; break; }
                    if (val <= 3) {
                        size_t tlen, noff, nlen;
                        if (!trace_derive_dmi(index[i], &tlen, &noff, &nlen)) { ok = false; break; }
                        derived_mask[i] |= (uint8_t)((val + 1u) << 1);
                        derived_bytes += tlen + 1;
                    } else if (val - 4 >= nt_count) {
                        ok = false;
                        break;
                    } else {
                        index[count + i * 3 + 1] = nt_pool[(uint32_t)(val - 4)];
                    }
                }
                int64_t prev_asm = 0;
                for (uint32_t i = 0; ok && i < count; i++) {
                    uint64_t zz = 0;
                    if (!trace_read_uleb128((const uint8_t*)text, length, &pos, &zz)) { ok = false; break; }
                    int64_t delta = (int64_t)((zz >> 1) ^ (0ULL - (zz & 1ULL)));
                    uint64_t cur = (uint64_t)prev_asm + (uint64_t)delta;
                    if (cur >= asm_count) { ok = false; break; }
                    index[count + i * 3 + 2] = asm_pool[(uint32_t)cur];
                    prev_asm = (int64_t)cur;
                }
                if (ok && derived_bytes > 0) {
                    derived_buf = malloc(derived_bytes);
                    if (!derived_buf) abort();
                    size_t dst = 0;
                    for (uint32_t i = 0; i < count; i++) {
                        uint8_t mask = derived_mask[i];
                        if (!mask) continue;
                        size_t tlen, noff, nlen;
                        trace_derive_dmi(index[i], &tlen, &noff, &nlen);
                        if (mask & 1u) {
                            memcpy(derived_buf + dst, index[i] + noff, nlen);
                            derived_buf[dst + nlen] = '\0';
                            index[count + i * 3 + 0] = derived_buf + dst;
                            dst += nlen + 1;
                        }
                        uint8_t tc = (uint8_t)((mask >> 1) & 7u);
                        if (tc > 0) {
                            char* out_t = derived_buf + dst;
                            memcpy(out_t, index[i], tlen);
                            out_t[tlen] = '\0';
                            if (tc > 1) {
                                int rem = (int)(tc - 1u);
                                int depth = 0;
                                for (size_t j = tlen; j > 0 && rem > 0; ) {
                                    j--;
                                    char c = out_t[j];
                                    if (c == ']' || c == '>') depth++;
                                    else if (c == '[' || c == '<') { if (depth > 0) depth--; }
                                    else if (c == '.' && depth == 0) { out_t[j] = '+'; rem--; }
                                }
                            }
                            index[count + i * 3 + 1] = out_t;
                            dst += tlen + 1;
                        }
                    }
                }
            }
            free(derived_mask);
            free(asm_pool);
            free(nt_pool);
        }
        if (ok && pos != length) ok = false;
    }
    if (!ok) {
        free(derived_buf);
        fflush(stdout);
        fputs("csharpc: the stack-trace name table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    const char* const* expected = NULL;
    if (!__atomic_compare_exchange_n(&s_trace_names, &expected, (const char* const*)index, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(derived_buf);
        free(text);
        free(index);
        return expected;
    }
    return index;
}

static const char* trace_dmi_get(uint32_t method_idx, int32_t field) {
    if (!s_trace || method_idx >= s_trace->method_count || field < 0 || field > 2) return NULL;
    return trace_names()[s_trace->method_count + method_idx * 3 + (uint32_t)field];
}

typedef struct { char* data; size_t length, capacity; } TraceText;

static void text_append(TraceText* t, const char* s, size_t n) {
    if (t->length + n > t->capacity) {
        size_t capacity = t->capacity ? t->capacity : 256;
        while (capacity < t->length + n) capacity *= 2;
        char* grown = realloc(t->data, capacity);
        if (!grown) abort();
        t->data = grown;
        t->capacity = capacity;
    }
    memcpy(t->data + t->length, s, n);
    t->length += n;
}

static void text_append_str(TraceText* t, const char* s) { text_append(t, s, strlen(s)); }

#ifdef __wasm__
// wasm32 records an exception's frames as it propagates through them (csrt_trace_frame), while
// filters run when it is raised (eh_search). TraceShadowStack sets s_trace_shadow_active via
// csrt_trace_shadow_push so eh_search snapshots active shadow frames before running a filter.
static bool s_trace_shadow_active;
static csrt_Exception* s_first_pass;

static void trace_check_first_pass(csrt_Exception* e) {
    if (!s_trace || s_trace_shadow_active || !e || e != s_first_pass) return;
    fflush(stdout);
    fputs("csharpc: the stack trace of an exception read inside its own exception filter is not supported by csharpc yet on WebAssembly" CSRT_NEWLINE, stderr);
    abort();
}
#else
static void trace_check_first_pass(csrt_Exception* e) { (void)e; }
#endif

static const uint64_t* s_trace_inlined;

static const uint64_t* trace_inlined(void) {
    const uint64_t* pairs = __atomic_load_n(&s_trace_inlined, __ATOMIC_ACQUIRE);
    if (pairs) return pairs;
    uint32_t count = s_trace->inlined_count;
    if ((size_t)count > SIZE_MAX / sizeof(uint64_t)) abort();
    size_t bytes = (size_t)count * sizeof(uint64_t);
    uint64_t* buf = malloc(bytes ? bytes : 1);
    if (!buf) abort();
    if (!csrt_inflate(s_trace->inlined, s_trace->inlined_size, (uint8_t*)buf, bytes)) {
        free(buf);
        fflush(stdout);
        fputs("csharpc: the stack-trace inline table is corrupt" CSRT_NEWLINE, stderr);
        abort();
    }
    uint64_t acc = 0;
    for (uint32_t i = 0; i < count; i++) {
        uint8_t b[8];
        memcpy(b, &buf[i], 8);
        uint64_t delta = (uint64_t)b[0]
            | ((uint64_t)b[1] << 8)
            | ((uint64_t)b[2] << 16)
            | ((uint64_t)b[3] << 24)
            | ((uint64_t)b[4] << 32)
            | ((uint64_t)b[5] << 40)
            | ((uint64_t)b[6] << 48)
            | ((uint64_t)b[7] << 56);
        acc += delta;
        buf[i] = acc;
    }
    const uint64_t* expected = NULL;
    if (!__atomic_compare_exchange_n(&s_trace_inlined, &expected, (const uint64_t*)buf, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        free(buf);
        return expected;
    }
    return buf;
}

/// Whether `inlinee`'s code was inlined into `inliner` in .NET's precompiled framework (csrt_TraceTables.inlined).
static bool trace_inlined_into(uint32_t inlinee, uint32_t inliner) {
    if (s_trace->inlined_count == 0) return false;
    const uint64_t* pairs = trace_inlined();
    uint64_t key = (uint64_t)inlinee << 32 | inliner;
    uint32_t lo = 0, hi = s_trace->inlined_count;
    while (lo < hi) {
        uint32_t mid = lo + (hi - lo) / 2;
        if (pairs[mid] < key) lo = mid + 1;
        else hi = mid;
    }
    return lo < s_trace->inlined_count && pairs[lo] == key;
}

/// Which frames .NET's stack doesn't have (hidden[i]): walking from the outermost frame inward, the nearest frame that is on .NET's
/// stack is the root; a frame whose method the ReadyToRun code inlined into the root's method is part of the root's code (the
/// compiler records each inlinee against the method it compiled, however deep), and otherwise it is on the stack and the new root.
/// A frame on the stack whose call in tail position was made a jump (TRACE_TAILCALL) is gone too, unless the frame it called was
/// inlined into it (then there was no call). An async boundary ("--- End of stack trace ---") starts over.
static void trace_physical(const csrt_TraceSite* const* entries, int32_t last, bool* hidden) {
    int64_t root = -1;
    for (int32_t i = last; i >= 0; i--) {
        hidden[i] = false;
        if (entries[i] == TRACE_PREVIOUS_LOCATION) { root = -1; continue; }
        uint32_t method = trace_method(entries[i]);
        if (root >= 0 && trace_inlined_into(method, (uint32_t)root)) { hidden[i] = true; continue; }
        root = method;
        if ((trace_flags(entries[i]) & TRACE_TAILCALL) && i > 0 && i != last && entries[i - 1] != TRACE_PREVIOUS_LOCATION
            && !trace_inlined_into(trace_method(entries[i - 1]), method))
            hidden[i] = true;
    }
}

/// Exception.StackTrace: null until the exception is thrown (or when no frame was recorded).
/// System.Diagnostics.StackTrace.ToString's rules: hidden frames ([StackTraceHidden], AggressiveInlining)
/// aren't listed, except the last one; the "--- End of stack trace from previous location ---" line
/// follows the last frame of a captured trace only when that frame is listed and not an async method's.
static csrt_String* trace_text(csrt_Exception* e);

csrt_String* csrt_exception_get_stack_trace(void* exception) {
    // .NET: the remote text (ExceptionDispatchInfo.SetRemoteStackTrace) first, then the frames recorded since.
    csrt_Exception* e = exception;
    csrt_String* own = trace_text(e);
    if (!e->remote_trace) return own;
    return own ? csrt_string_concat(e->remote_trace, own) : e->remote_trace;
}

static csrt_String* trace_text(csrt_Exception* e) {
    trace_check_first_pass(e);
    int32_t count = trace_count(e->trace);
    if (count == 0 || !s_trace) return NULL;
    const csrt_TraceSite* const* entries = trace_data(e->trace)->sites;
    int32_t last = count - 1;
    while (last >= 0 && entries[last] == TRACE_PREVIOUS_LOCATION) last--;
    if (last < 0) return NULL;
    TraceText text = { 0 };
    bool first = true;
    // Frames .NET's precompiled framework code doesn't have (inlined, or tail-called away).
    bool* physical_hidden = malloc((size_t)(last + 1) * sizeof(bool));
    if (physical_hidden) trace_physical(entries, last, physical_hidden);
    for (int32_t i = 0; i <= last; i++) {
        const csrt_TraceSite* site = entries[i];
        if (site == TRACE_PREVIOUS_LOCATION) {
            const csrt_TraceSite* before = i > 0 ? entries[i - 1] : TRACE_PREVIOUS_LOCATION;
            if (before != TRACE_PREVIOUS_LOCATION && !(trace_flags(before) & (TRACE_ASYNC | TRACE_HIDDEN)))
                text_append_str(&text, CSRT_NEWLINE "--- End of stack trace from previous location ---");
            continue;
        }
        if ((trace_flags(site) & TRACE_HIDDEN) && i != last) continue;
        if (physical_hidden && physical_hidden[i]) continue;
        if (!first) text_append_str(&text, CSRT_NEWLINE);
        first = false;
        text_append_str(&text, "   at ");
        text_append_str(&text, trace_names()[trace_method(site)]);
        if (trace_flags(site) & TRACE_LOCATED) {
            const csrt_TraceSiteLocated* located = (const csrt_TraceSiteLocated*)site;
            char number[24];
            char* digits = csrt_itoa_i64(located->line, number + sizeof number);
            text_append_str(&text, " in ");
            text_append_str(&text, s_trace->files[located->file]);
            text_append_str(&text, ":line ");
            text_append(&text, digits, (size_t)(number + sizeof number - digits));
        }
    }
    free(physical_hidden);
    csrt_String* result = csrt_string_from_utf8_n(text.data, text.length);
    free(text.data);
    return result;
}

/// ExceptionDispatchInfo.Capture: a copy of the frames recorded so far (null: none).
void* csrt_exception_capture_trace(void* exception) {
    trace_check_first_pass(exception);
    csrt_Array* trace = ((csrt_Exception*)exception)->trace;
    if (trace_count(trace) == 0) return NULL;
    return trace_copy(trace, trace_count(trace));
}

enum { TRACE_BOUNDARY_AFTER = 0x100 };

int32_t csrt_trace_has_metadata(void) { return s_trace != NULL ? 1 : 0; }

void csrt_trace_free_captured(void* frames) { free(frames); }

const char* csrt_trace_frame_file(int32_t file_idx) {
    if (!s_trace || file_idx < 0 || !s_trace->files) return NULL;
    return s_trace->files[file_idx];
}

const char* csrt_trace_frame_dmi(int32_t method_idx, int32_t field) {
    if (!s_trace || method_idx < 0) return NULL;
    return trace_dmi_get((uint32_t)method_idx, field);
}

const char* csrt_trace_frame_name(int32_t method_idx) {
    if (!s_trace || method_idx < 0 || (uint32_t)method_idx >= s_trace->method_count) return NULL;
    return trace_names()[method_idx];
}

int32_t csrt_trace_delegate_dmi(const void* method_record, const char** out_name, const char** out_declaring_type, void** out_declaring_mt) {
    const csrt_MethodRecord* r = method_record;
    if (!r) return 0;
    const char* name = r->name ? r->name : "";
    if (!*name && (r->flags & CSRT_METHOD_SOURCE_LAMBDA)) name = "<lambda>";
    *out_name = name;
    *out_declaring_mt = (void*)r->declaring;
    const char* raw_type = r->declaring ? csrt_mt_name(r->declaring) : "";
    *out_declaring_type = raw_type ? raw_type : "";
    return 1;
}

#ifndef __wasm__
static uintptr_t s_self_base;
static const char* s_self_name;

static void init_self_module(void) {
    if (__atomic_load_n(&s_self_name, __ATOMIC_ACQUIRE)) return;
#ifdef _WIN32
    HMODULE mod = NULL;
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                           (LPCWSTR)(const void*)&csrt_trace_has_metadata, &mod) && mod) {
        __atomic_store_n(&s_self_base, (uintptr_t)mod, __ATOMIC_RELEASE);
        wchar_t wpath[MAX_PATH];
        DWORD wlen = GetModuleFileNameW(mod, wpath, MAX_PATH);
        if (wlen > 0 && wlen < MAX_PATH) {
            int ulen = WideCharToMultiByte(CP_UTF8, 0, wpath, (int)wlen, NULL, 0, NULL, NULL);
            if (ulen > 0) {
                char* utf8 = malloc((size_t)ulen + 1);
                if (utf8) {
                    WideCharToMultiByte(CP_UTF8, 0, wpath, (int)wlen, utf8, ulen, NULL, NULL);
                    utf8[ulen] = '\0';
                    const char* b = utf8;
                    for (const char* q = utf8; *q; q++) if (*q == '/' || *q == '\\') b = q + 1;
                    size_t nlen = strlen(b);
                    if (nlen > 4 && (_stricmp(b + nlen - 4, ".exe") == 0 || _stricmp(b + nlen - 4, ".dll") == 0)) nlen -= 4;
                    char* copy = malloc(nlen + 1);
                    if (copy) { memcpy(copy, b, nlen); copy[nlen] = '\0'; free(utf8); utf8 = copy; }
                    const char* expected = NULL;
                    if (!__atomic_compare_exchange_n(&s_self_name, &expected, utf8, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) free(utf8);
                    return;
                }
            }
        }
    }
#else
    Dl_info dli;
    if (dladdr((const void*)&csrt_trace_has_metadata, &dli) && dli.dli_fbase) {
        __atomic_store_n(&s_self_base, (uintptr_t)dli.dli_fbase, __ATOMIC_RELEASE);
        const char* p = dli.dli_fname ? dli.dli_fname : "";
        const char* slash = strrchr(p, '/');
        const char* b = slash ? slash + 1 : p;
        if (*b) {
            size_t nlen = strlen(b);
            if (nlen > 3 && strcmp(b + nlen - 3, ".so") == 0) nlen -= 3;
            else if (nlen > 6 && strcmp(b + nlen - 6, ".dylib") == 0) nlen -= 6;
            else if (nlen > 4 && (strcmp(b + nlen - 4, ".dll") == 0 || strcmp(b + nlen - 4, ".exe") == 0)) nlen -= 4;
            char* copy = malloc(nlen + 1);
            if (copy) {
                memcpy(copy, b, nlen);
                copy[nlen] = '\0';
                const char* expected = NULL;
                if (!__atomic_compare_exchange_n(&s_self_name, &expected, copy, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) free(copy);
                return;
            }
        }
    }
#endif
    const char* expected = NULL;
    __atomic_compare_exchange_n(&s_self_name, &expected, "app", false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE);
}
#endif

const char* csrt_trace_module_name(void) {
#ifdef __wasm__
    return "app";
#else
    init_self_module();
    return __atomic_load_n(&s_self_name, __ATOMIC_ACQUIRE);
#endif
}

int32_t csrt_trace_from_exception(void* exception, int32_t skip, int32_t need_file_info, csrt_TraceFrame** out_frames) {
    if (!out_frames) abort();
    *out_frames = NULL;
    if (!exception || !s_trace) return 0;
    if (skip < 0) skip = 0;
    csrt_Exception* e = exception;
    trace_check_first_pass(e);
    int32_t count = trace_count(e->trace);
    if (count == 0) return 0;
    const csrt_TraceSite* const* entries = trace_data(e->trace)->sites;
    int32_t last = count - 1;
    while (last >= 0 && entries[last] == TRACE_PREVIOUS_LOCATION) last--;
    if (last < 0) return 0;
    bool* physical_hidden = malloc((size_t)(last + 1) * sizeof(bool));
    if (physical_hidden) trace_physical(entries, last, physical_hidden);
    csrt_TraceFrame* buf = malloc((size_t)(last + 1) * sizeof(csrt_TraceFrame));
    if (!buf) { free(physical_hidden); csrt_throw_out_of_memory(NULL); return 0; }
    int32_t out_n = 0;
    int32_t skipped = 0;
    for (int32_t i = 0; i <= last; i++) {
        const csrt_TraceSite* site = entries[i];
        if (site == TRACE_PREVIOUS_LOCATION) {
            if (out_n > 0) {
                uint32_t prev_flags = buf[out_n - 1].flags;
                if (!(prev_flags & (TRACE_ASYNC | TRACE_HIDDEN))) buf[out_n - 1].flags |= TRACE_BOUNDARY_AFTER;
            }
            continue;
        }
        if (physical_hidden && physical_hidden[i]) continue;
        if (skipped < skip) { skipped++; continue; }
        uint32_t flags = trace_flags(site);
        int32_t file_idx = (need_file_info && (flags & TRACE_LOCATED)) ? ((const csrt_TraceSiteLocated*)site)->file : -1;
        int32_t line = (need_file_info && (flags & TRACE_LOCATED)) ? ((const csrt_TraceSiteLocated*)site)->line : 0;
        buf[out_n++] = (csrt_TraceFrame){
            .method_idx = (int32_t)trace_method(site),
            .file_idx = file_idx,
            .line = line,
            .native_offset = -1,
            .flags = flags,
            .reserved = 0,
            .rva = 0,
        };
    }
    free(physical_hidden);
    if (out_n == 0) { free(buf); return 0; }
    *out_frames = buf;
    return out_n;
}

// ---------------------------------------------------------------------------------------------
// Throwing
// ---------------------------------------------------------------------------------------------

// ---------------------------------------------------------------------------------------------
// Exception filters
//
// .NET dispatches in two passes: the first walks up the stack running `when` filters until one
// accepts (or a catch matches by type), and only then does the second run the finally blocks on the
// way to that handler. A filter therefore sees the stack before any of them ran, and filters further
// out run before inner finally blocks.
//
// csharpc compiles each filter to a function of its own, `int32 filter(csrt_EhFrame*, exception)`,
// that reaches the method's locals through the try's frame record: { prev, try, addresses... },
// filled and linked into tl_eh_frames when the try is entered and unlinked when it is left (also
// around an await). A `when` clause's type-info is a csrt_EhClause rather than a method table:
//  * native: the personality's search phase finds a clause's record (the innermost one of its try
//    not yet passed, eh_find_frame) and calls the filter right there;
//  * wasm32 (no unwinder): raise_exception walks the records before the exception becomes pending.
//    There every try with catch clauses has a record, as do the bodies of coroutines and the C code
//    that catches (barriers), so the walk stops where a catch would take the exception.
// The verdict is kept in the exception (eh_clause, eh_frame): landing pads re-raise the exception
// on their way out (csrt_propagate), and those searches must not run a filter again; the handler's
// dispatch code asks csrt_eh_selected. A new throw of the exception (throw, `throw;`, an await,
// ExceptionDispatchInfo.Throw) starts over. An exception a filter throws is caught by the filter
// itself, which then declines (ECMA-335 II.19).
// ---------------------------------------------------------------------------------------------
#define CSRT_EH_CLAUSE_MAGIC 0xC5A7F117E2C1A05EULL  // not a canonical address: no method table starts with it
typedef struct csrt_EhTry csrt_EhTry;
typedef int32_t (*csrt_FilterFn)(csrt_EhFrame* frame, void* exception);
typedef struct {
    uint64_t magic;
    const csrt_MethodTable* type;  // null: any exception
    csrt_FilterFn filter;          // null: a plain catch (wasm32 records list every handler)
    const csrt_EhTry* owner;
} csrt_EhClause;
struct csrt_EhTry { int64_t count; const csrt_EhClause* clauses[]; };
struct csrt_EhFrame { csrt_EhFrame* prev; const csrt_EhTry* owner; void* values[]; };
#define CSRT_EH_SEARCHED ((const void*)1)  // filters ran and none accepted

#ifdef __wasm__
static csrt_EhFrame* tl_eh_frames;
#else
static _Thread_local __attribute__((tls_model(CSRT_TLS_MODEL))) csrt_EhFrame* tl_eh_frames;
#endif

// wasm32: programs without filters have every call to these deleted (ExceptionLowering), so no
// inlined copy may stay behind to unlink a record that was never linked.
#ifdef __wasm__
#define EH_LINKAGE __attribute__((noinline))
#else
#define EH_LINKAGE
#endif

EH_LINKAGE void csrt_eh_push(csrt_EhFrame* frame) {
    frame->prev = tl_eh_frames;
    tl_eh_frames = frame;
}

/// IL: entering the try at its first instruction, which a branch inside the try may also reach.
EH_LINKAGE void csrt_eh_enter(csrt_EhFrame* frame) {
    if (frame != tl_eh_frames) csrt_eh_push(frame);
}

EH_LINKAGE void csrt_eh_pop(csrt_EhFrame* frame) { tl_eh_frames = frame->prev; }

/// Dispatch code of a `when` clause: did the first pass choose it (in this frame)? Consumes the verdict.
int32_t csrt_eh_selected(void* exception, csrt_EhFrame* frame, const void* clause) {
    csrt_Exception* e = exception;
    if (e->eh_clause != clause || e->eh_frame != frame) return 0;
    e->eh_clause = NULL;
    e->eh_frame = NULL;
    return 1;
}

/// A new dispatch of the exception: filters run again.
static void eh_forget(csrt_Exception* e) {
    e->eh_clause = NULL;
    e->eh_frame = NULL;
}

_Noreturn static void eh_fatal(const char* what) {
    fflush(stdout);
    fprintf(stderr, "csharpc runtime: internal error: %s" CSRT_NEWLINE, what);
    abort();
}

/// A record whose try catches everything and runs no filter: the bodies of async methods (which fault
/// their task) and the C code that catches. Only wasm32's walk needs them; the personality sees the
/// landing pads themselves.
static const csrt_EhClause s_catch_all = { CSRT_EH_CLAUSE_MAGIC, NULL, NULL, NULL };
const csrt_EhTry csrt_eh_barrier = { 1, { &s_catch_all } };

/// A sync iterator's body: its landing pad catches everything to finish the iterator, which MoveNext
/// then rethrows (csrt_propagate), so to the first pass it is no handler. .NET's MoveNext doesn't catch.
const csrt_EhClause csrt_eh_iterator_clause = { CSRT_EH_CLAUSE_MAGIC, NULL, NULL, NULL };

#ifdef __wasm__
static bool eh_is_instance_of(void* exception, const csrt_MethodTable* type) {
    for (const csrt_MethodTable* mt = ((csrt_Object*)exception)->mt; mt; mt = mt->base)
        if (mt == type) return true;
    return false;
}

void csrt_eh_push_barrier(csrt_EhFrame* frame) {
    frame->owner = &csrt_eh_barrier;
    csrt_eh_push(frame);
}

/// The first pass (wasm32): run the filters of the records up to the first try that catches.
typedef struct csrt_TraceShadowFrame {
    struct csrt_TraceShadowFrame* prev;
    const csrt_TraceSite* site;
    const csrt_TraceSite* parent;
    const csrt_EhFrame* eh_top;
} csrt_TraceShadowFrame;
static csrt_TraceShadowFrame* tl_trace_shadow;

void csrt_trace_shadow_push(void* node, const void* site, const void* parent) {
    csrt_TraceShadowFrame* frame = node;
    s_trace_shadow_active = true;
    frame->prev = tl_trace_shadow;
    frame->site = site;
    frame->parent = parent;
    frame->eh_top = tl_eh_frames;
    tl_trace_shadow = frame;
}

void csrt_trace_shadow_pop(void* node) {
    if (node) tl_trace_shadow = ((csrt_TraceShadowFrame*)node)->prev;
}

static bool eh_is_at_or_inner(const csrt_EhFrame* top, const csrt_EhFrame* target) {
    for (const csrt_EhFrame* cur = tl_eh_frames; cur; cur = cur->prev) {
        if (cur == top) return true;
        if (cur == target) return false;
    }
    return false;
}

static int32_t trace_snapshot_for_filter(csrt_Exception* e, const csrt_EhFrame* target) {
    int32_t saved = trace_count(e->trace);
    if (!s_trace || !tl_trace_shadow) return saved;
    for (csrt_TraceShadowFrame* sf = tl_trace_shadow; sf && eh_is_at_or_inner(sf->eh_top, target); sf = sf->prev) {
        if (sf->site) trace_append(e, sf->site);
        if (sf->parent) trace_append(e, sf->parent);
    }
    return saved;
}

/// Drops what trace_snapshot_for_filter appended. The filter may have replaced the trace meanwhile (csrt_trace_preset
/// on the same exception, a smaller array): never restore past what the current array holds.
static void trace_restore_after_filter(csrt_Exception* e, int32_t saved) {
    if (!e->trace) return;
    TraceData* data = trace_data(e->trace);
    int32_t capacity = (int32_t)(e->trace->length - TRACE_HEADER);
    if (saved > data->count) saved = data->count;
    if (saved > capacity) saved = capacity;
    if (saved < 0) saved = 0;
    data->count = saved;
}

static void eh_search(csrt_Exception* e) {
    if (e->eh_clause || !tl_eh_frames) return;
    bool ran = false;
    for (csrt_EhFrame* f = tl_eh_frames; f; f = f->prev)
        for (int64_t i = 0; i < f->owner->count; i++) {
            const csrt_EhClause* c = f->owner->clauses[i];
            if (c->type && !eh_is_instance_of(e, c->type)) continue;
            if (!c->filter) goto done;  // a catch (or a barrier) takes it
            ran = true;
            // An exception thrown in the filter is the filter's own (it catches everything): the walk
            // its throw makes must not look past it.
            csrt_EhFrame barrier = { NULL, &csrt_eh_barrier };
            csrt_eh_push(&barrier);
            int32_t saved_trace = trace_snapshot_for_filter(e, f);
            csrt_Exception* outer = s_first_pass;
            s_first_pass = e;
            int32_t accepted = c->filter(f, e);
            s_first_pass = outer;
            trace_restore_after_filter(e, saved_trace);
            csrt_eh_pop(&barrier);
            if (accepted) {
                e->eh_clause = c;
                e->eh_frame = f;
                return;
            }
        }
done:
    if (ran) e->eh_clause = CSRT_EH_SEARCHED;
}
#endif

#ifndef __wasm__
static const uint64_t CSRT_EXCEPTION_CLASS = 0x43534841524E4554ULL;  // "CSHARNET"

typedef struct {
    void* exception;  // the managed object (also rooted in s_in_flight while unwinding)
    // Exception filters: whether this search runs them (no verdict yet), and the frame record the
    // last `when` clause was matched to (with its frame's CFA).
    bool fresh;
    struct csrt_EhFrame* cursor;
    uintptr_t cursor_cfa;
    struct _Unwind_Exception unwind;
} csrt_Throw;

// GC root for the exception currently being propagated (unwind headers live in malloc memory,
// which the conservative collector doesn't scan). Thread-local: the GC scans every thread's TLS.
static _Thread_local __attribute__((tls_model(CSRT_TLS_MODEL))) void* volatile s_in_flight;

static void throw_cleanup(_Unwind_Reason_Code reason, struct _Unwind_Exception* unwind) {
    (void)reason;
    free((char*)unwind - offsetof(csrt_Throw, unwind));
}
#endif

#ifdef _WIN32
// The NullReferenceException last raised for a null dereference (csrt_throw_null_reference). .NET
// gets those from an access violation, and when one goes unhandled on Windows the process ends with
// the original exception code (0xC0000005) rather than the CLR's 0xE0434352.
static _Thread_local void* volatile s_implicit_null_reference;
static volatile DWORD s_exit_status = 0xE0434352;  // "CCR" | 0xE0000000: the CLR's SEH code
#endif

_Noreturn void csrt_fail_unhandled(void) {
    fflush(stdout);
    fflush(stderr);
#ifdef _WIN32
    TerminateProcess(GetCurrentProcess(), s_exit_status);
#endif
    abort();
}

// AppDomain.FirstChanceException: corelib registers its raiser on first subscription.
__attribute__((weak)) void csrt_first_chance_exception_raise(void* exception) { (void)exception; }
static int s_first_chance_registered;
void csrt_first_chance_exception_register(void) { __atomic_store_n(&s_first_chance_registered, 1, __ATOMIC_RELEASE); }

static void raise_first_chance(void* exception) {
    if (!exception || !__atomic_load_n(&s_first_chance_registered, __ATOMIC_ACQUIRE)) return;
    csrt_first_chance_exception_raise(exception);
}

// AppDomain.UnhandledException (#97): the corelib's AppDomain registers its first handler here and exports
// csrt_unhandled_exception_raise (RuntimeExport, triggered by the register call); programs that never subscribe link the
// empty fallback. Raised once, before the report, as .NET raises it before printing the exception and terminating.
__attribute__((weak)) void csrt_unhandled_exception_raise(void* exception) { (void)exception; }
static int s_unhandled_registered, s_unhandled_raised;
void csrt_unhandled_exception_register(void) { __atomic_store_n(&s_unhandled_registered, 1, __ATOMIC_RELEASE); }

_Noreturn static void unhandled(void* exception) {
    if (__atomic_load_n(&s_unhandled_registered, __ATOMIC_ACQUIRE) && !__atomic_exchange_n(&s_unhandled_raised, 1, __ATOMIC_ACQ_REL))
        csrt_unhandled_exception_raise(exception);
    fflush(stdout);
    fputs("Unhandled exception. ", stderr);
    csrt_stderr_write_string(csrt_object_to_string(exception));
    fputs(CSRT_NEWLINE, stderr);
#ifdef _WIN32
    if (exception && exception == s_implicit_null_reference) s_exit_status = 0xC0000005;  // STATUS_ACCESS_VIOLATION
#endif
    csrt_fail_unhandled();
}

#ifndef __wasm__
static _Unwind_Reason_Code unhandled_stop(int version, _Unwind_Action actions, uint64_t exception_class,
                                          struct _Unwind_Exception* unwind, struct _Unwind_Context* context, void* parameter) {
    (void)version; (void)exception_class; (void)context; (void)parameter;
    if (actions & _UA_END_OF_STACK)
        unhandled(((csrt_Throw*)((char*)unwind - offsetof(csrt_Throw, unwind)))->exception);
    return _URC_NO_REASON;
}
#endif

static void* new_exception(const csrt_ExceptionMethodTable* mt, const char* message) {
    void* e = csrt_alloc(&mt->header, sizeof(csrt_Exception));
    csrt_exception_init(e, message ? csrt_string_from_utf8(message) : NULL, NULL, NULL);
    return e;
}

#if defined(_WIN32) && defined(__aarch64__)
// Windows ARM64 libunwind can return from a forced unwind before reaching
// the worker trap. Catch at the scheduler's ordinary SEH landing pad instead.
void* csrt_call_catching_void(void (*fn)(void*), void* arg);
void* csrt_trap_call(void (*fn)(void*), void* arg) { return csrt_call_catching_void(fn, arg); }
#elif !defined(__wasm__)
// Exception traps (thread-pool workers): an exception no C# handler catches on this thread runs
// its finally blocks (forced unwind) and then returns to the innermost csrt_trap_call instead of
// terminating the process, so Parallel.For can rethrow it on the calling thread.
#if defined(_WIN32) && defined(__x86_64__)
// mingw-w64's longjmp unwinds the stack with RtlUnwindEx, and the trap jumps from inside a forced unwind,
// so it needs a plain register-restoring pair. __builtin_setjmp/__builtin_longjmp are not one on Windows
// x64: LLVM's llvm.frameaddress there is the SEH establisher frame (RBP - the .seh_setframe offset, 128 in
// this function), and __builtin_longjmp loads RBP from that slot. The setjmp receiver then addresses its
// locals through an RBP that is 128 bytes too low, i.e. in the stale stack below RSP: it returned a garbage
// "exception" and stored a garbage tl_trap, or faulted (a finalizer's trap at -O0 every time; a Parallel
// iteration that happens to throw on a pool worker rather than the calling thread). This pair saves the
// callee-saved registers (including RDI, RSI and XMM6-15, which are callee-saved on Windows) as they are.
typedef struct { uint64_t regs[10]; uint8_t xmm[160]; } csrt_JmpBuf;
typedef struct { csrt_JmpBuf env; uintptr_t frame; void* exception; } csrt_Trap;
int csrt_trap_save(csrt_JmpBuf* env) __attribute__((returns_twice));
_Noreturn void csrt_trap_restore(csrt_JmpBuf* env);
#define TRAP_SETJMP(env) csrt_trap_save(&(env))
#define TRAP_LONGJMP(env) csrt_trap_restore(&(env))
__asm__(
    ".text\n"
    ".globl csrt_trap_save\n"
    ".def csrt_trap_save; .scl 2; .type 32; .endef\n"
    ".p2align 4\n"
    "csrt_trap_save:\n"
    ".seh_proc csrt_trap_save\n"
    ".seh_endprologue\n"
    "    movq (%rsp), %rax\n"       // the return address
    "    leaq 8(%rsp), %rdx\n"      // RSP once it has returned
    "    movq %rbx, 0(%rcx)\n"
    "    movq %rbp, 8(%rcx)\n"
    "    movq %rdi, 16(%rcx)\n"
    "    movq %rsi, 24(%rcx)\n"
    "    movq %r12, 32(%rcx)\n"
    "    movq %r13, 40(%rcx)\n"
    "    movq %r14, 48(%rcx)\n"
    "    movq %r15, 56(%rcx)\n"
    "    movq %rdx, 64(%rcx)\n"
    "    movq %rax, 72(%rcx)\n"
    "    movups %xmm6, 80(%rcx)\n"
    "    movups %xmm7, 96(%rcx)\n"
    "    movups %xmm8, 112(%rcx)\n"
    "    movups %xmm9, 128(%rcx)\n"
    "    movups %xmm10, 144(%rcx)\n"
    "    movups %xmm11, 160(%rcx)\n"
    "    movups %xmm12, 176(%rcx)\n"
    "    movups %xmm13, 192(%rcx)\n"
    "    movups %xmm14, 208(%rcx)\n"
    "    movups %xmm15, 224(%rcx)\n"
    "    xorl %eax, %eax\n"
    "    ret\n"
    ".seh_endproc\n"
    ".globl csrt_trap_restore\n"
    ".def csrt_trap_restore; .scl 2; .type 32; .endef\n"
    ".p2align 4\n"
    "csrt_trap_restore:\n"
    ".seh_proc csrt_trap_restore\n"
    ".seh_endprologue\n"
    "    movq 0(%rcx), %rbx\n"
    "    movq 8(%rcx), %rbp\n"
    "    movq 16(%rcx), %rdi\n"
    "    movq 24(%rcx), %rsi\n"
    "    movq 32(%rcx), %r12\n"
    "    movq 40(%rcx), %r13\n"
    "    movq 48(%rcx), %r14\n"
    "    movq 56(%rcx), %r15\n"
    "    movups 80(%rcx), %xmm6\n"
    "    movups 96(%rcx), %xmm7\n"
    "    movups 112(%rcx), %xmm8\n"
    "    movups 128(%rcx), %xmm9\n"
    "    movups 144(%rcx), %xmm10\n"
    "    movups 160(%rcx), %xmm11\n"
    "    movups 176(%rcx), %xmm12\n"
    "    movups 192(%rcx), %xmm13\n"
    "    movups 208(%rcx), %xmm14\n"
    "    movups 224(%rcx), %xmm15\n"
    "    movq 72(%rcx), %rdx\n"
    "    movq 64(%rcx), %rsp\n"
    "    movl $1, %eax\n"           // csrt_trap_save returns again, nonzero
    "    jmpq *%rdx\n"
    ".seh_endproc\n");
#else
typedef struct { jmp_buf env; uintptr_t frame; void* exception; } csrt_Trap;
#define TRAP_SETJMP(env) setjmp(env)
#define TRAP_LONGJMP(env) longjmp(env, 1)
#endif
static _Thread_local __attribute__((tls_model(CSRT_TLS_MODEL))) csrt_Trap* tl_trap;

static _Unwind_Reason_Code trap_stop(int version, _Unwind_Action actions, uint64_t exception_class,
                                     struct _Unwind_Exception* unwind, struct _Unwind_Context* context, void* parameter) {
    (void)version; (void)exception_class;
    csrt_Trap* trap = parameter;
    if ((actions & _UA_END_OF_STACK) || _Unwind_GetCFA(context) > trap->frame) {
        csrt_Throw* t = (csrt_Throw*)((char*)unwind - offsetof(csrt_Throw, unwind));
        trap->exception = t->exception;
        free(t);
        s_in_flight = NULL;
        TRAP_LONGJMP(trap->env);
    }
    return _URC_NO_REASON;
}

/// Runs fn(arg); returns NULL, or the exception it threw that nothing on this thread caught.
__attribute__((noinline)) void* csrt_trap_call(void (*fn)(void*), void* arg) {
    csrt_Trap trap;
    trap.exception = NULL;
    trap.frame = (uintptr_t)__builtin_frame_address(0);
    csrt_Trap* volatile outer = tl_trap;
    if (TRAP_SETJMP(trap.env) == 0) {
        tl_trap = &trap;
        fn(arg);
        tl_trap = outer;
        return NULL;
    }
    tl_trap = outer;
    return trap.exception;
}
#endif

/// An exception that escaped an `async void` method: crash like .NET (the finally blocks already ran).
void csrt_unhandled_exception(void* exception) { unhandled(exception); }

// AggregateException.ToString(): every inner exception other than InnerException (shown above) follows,
// " ---> (Inner Exception #i) <its ToString()><---" and a new line. Installed by whatever creates an
// aggregate with a list (csrt_aggregate_exception_new, csrt_exception_set_inners), so programs without
// one don't link it.
static csrt_String* aggregate_text(csrt_Exception* e, csrt_String* s) {
    if (!is_exception_of(e, &csrt_MT_System_AggregateException.header)) return s;
    void** list = (void**)e->inners->data;
    for (int64_t i = 0; i < e->inners->length; i++) {
        if (list[i] == e->inner) continue;
        char digits[24], *d = digits + sizeof digits; // no printf: it would link stdio's formatter
        *--d = 0;
        int64_t n = i;
        do *--d = (char)('0' + n % 10); while ((n /= 10) != 0);
        s = concat_utf8(concat_utf8(concat_utf8(s, CSRT_NEWLINE " ---> (Inner Exception #"), d), ") ");
        s = csrt_string_concat(s, csrt_object_to_string(list[i]));
        s = concat_utf8(s, "<---" CSRT_NEWLINE);
    }
    return s;
}

/// new AggregateException(inners): "One or more errors occurred. (m1) (m2)", InnerException = first.
void* csrt_aggregate_exception_new(void** inners, int64_t count) {
    csrt_String* message = csrt_string_from_utf8(CSRT_RESKEY("AggregateException_ctor_DefaultMessage", "One or more errors occurred."));
    for (int64_t i = 0; i < count; i++) {
        message = concat_utf8(message, " (");
        message = csrt_string_concat(message, virtual_message(inners[i]));
        message = concat_utf8(message, ")");
    }
    void* e = csrt_alloc(&csrt_MT_System_AggregateException.header, sizeof(csrt_Exception));
    csrt_exception_init(e, message, count > 0 ? inners[0] : NULL, NULL);
    csrt_Array* list = csrt_new_array(sizeof(void*), count);
    if (!list) return NULL;  // wasm32: OOM throw returns (CSRT_THROWS)
    if (count > 0) {
        size_t bytes = sizeof(void*) * (size_t)count;
        CSRT_DIRTY_BEFORE(list->data, bytes);
        memcpy(list->data, inners, bytes);
        CSRT_DIRTY_AFTER(list->data, bytes);
    }
    CSRT_STORE_REF(((csrt_Exception*)e)->inners, list);
    s_aggregate_text = aggregate_text;
    return e;
}

/// new AggregateException(..., innerExceptions) from compiled code: the Exception[] it was given.
void csrt_exception_set_inners(void* exception, csrt_Array* inners) {
    CSRT_STORE_REF(((csrt_Exception*)exception)->inners, inners);
    s_aggregate_text = aggregate_text;
}

/// AggregateException.InnerExceptions (corelib AggregateExceptionSupport): count and elements; an
/// aggregate without a list (none of csharpc's make one) reports its InnerException alone.
int32_t csrt_exception_inner_count(void* exception) {
    csrt_Exception* e = exception;
    return e->inners ? (int32_t)e->inners->length : e->inner ? 1 : 0;
}

void* csrt_exception_inner_at(void* exception, int32_t index) {
    csrt_Exception* e = exception;
    return e->inners ? ((void**)e->inners->data)[index] : e->inner;
}

/// An OperationCanceledException (or a subclass) escaping an async method cancels its task.
bool csrt_is_operation_canceled(void* exception) {
    return csrt_isinst_class(exception, &csrt_MT_System_OperationCanceledException.header) != NULL;
}

void* csrt_task_canceled_exception_new(void) {
    csrt_Exception* e = new_exception(&csrt_MT_System_Threading_Tasks_TaskCanceledException,
        CSRT_RESKEY("TaskCanceledException_ctor_DefaultMessage", "A task was canceled."));
    return e;
}

// TaskCanceledException(Task): .NET's constructor reports the task's own cancellation token
// (csrt_task_cancellation_token, async.c: the token of the exception that canceled it).
void* csrt_task_canceled_exception_for(void* task) {
    csrt_Exception* e = new_exception(&csrt_MT_System_Threading_Tasks_TaskCanceledException,
        CSRT_RESKEY("TaskCanceledException_ctor_DefaultMessage", "A task was canceled."));
    CSRT_STORE_REF(e->data, task);
    if (task) CSRT_STORE_REF(e->token, csrt_task_cancellation_token(task));
    return e;
}

void* csrt_operation_canceled_exception_new(void* token) {
    csrt_Exception* e = new_exception(&csrt_MT_System_OperationCanceledException,
        CSRT_RESKEY("OperationCanceled", "The operation was canceled."));
    CSRT_STORE_REF(e->token, token);
    return e;
}

void* csrt_object_disposed_exception_new(const char* message) {
    return new_exception(&csrt_MT_System_ObjectDisposedException, message);
}

// CSRT_TRACE_THROWS=1 (a debugging aid for porting large programs, #295): every throw is printed to stderr as it happens,
// with the exception's ToString() and the native return addresses on the stack, relative to the executable's load address so
// that a linker map or `nm` of the unstripped binary names them. Useful where the interesting exception is caught and dropped
// (a callback's IAsyncResult nobody ends, an error reporter that fails itself). Off unless set; nothing else changes.
static int s_trace_throws = -1;  // -1: not read yet
#ifdef __wasm__
static int s_trap_on_throw = -1;  // -1: not read yet
#endif
static _Thread_local __attribute__((tls_model(CSRT_TLS_MODEL))) int tl_tracing_throw;  // ToString() may throw itself

#ifndef __wasm__
#ifdef __APPLE__
static uintptr_t image_base(void) { return (uintptr_t)_dyld_get_image_vmaddr_slide(0); }
#elif defined(_WIN32)
static uintptr_t image_base(void) { return (uintptr_t)GetModuleHandleW(NULL); }
#else
extern char __executable_start[];
static uintptr_t image_base(void) { return (uintptr_t)__executable_start; }
#endif

typedef struct { int count; } TraceThrowWalk;
static _Unwind_Reason_Code trace_throw_frame(struct _Unwind_Context* context, void* parameter) {
    TraceThrowWalk* walk = parameter;
    uintptr_t ip = _Unwind_GetIP(context);
    if (ip == 0 || walk->count++ >= 64) return _URC_END_OF_STACK;
    fprintf(stderr, "    at 0x%llx" CSRT_NEWLINE, (unsigned long long)(ip - image_base()));
    return _URC_NO_REASON;
}
#endif

static void trace_throw(void* exception) {
    if (s_trace_throws < 0) {
        const char* env = getenv("CSRT_TRACE_THROWS");
        s_trace_throws = env && *env && strcmp(env, "0") != 0;
    }
    if (!s_trace_throws || tl_tracing_throw) return;
    tl_tracing_throw = 1;
    fflush(stdout);
    fputs("csrt: throw ", stderr);
    csrt_stderr_write_string(csrt_object_to_string(exception));
    fputs(CSRT_NEWLINE, stderr);
#ifndef __wasm__
    TraceThrowWalk walk = { 0 };
    _Unwind_Backtrace(trace_throw_frame, &walk);
#endif
    fflush(stderr);
    tl_tracing_throw = 0;
}

#if defined(__wasm__) && defined(CSRT_WASM_EXNREF)
// Finalized Wasm exception handling (exnref / try_table + throw): defined in LLVM IR by ExnRefLowering.
_Noreturn void csrt_wasm_throw(void* exception);
void* csrt_call_catching_void(void (*fn)(void*), void* arg);

static CSRT_THROWS void raise_exception(void* exception) {
    trace_throw(exception);
    eh_search(exception);
    if (s_trap_on_throw < 0) s_trap_on_throw = getenv("CSRT_TRAP_ON_THROW") != NULL;
    if (s_trap_on_throw) __builtin_trap();
    csrt_wasm_throw(exception);
}

void* csrt_begin_catch(void* unwind_exception) { return unwind_exception; }
void* csrt_trap_call(void (*fn)(void*), void* arg) { return csrt_call_catching_void(fn, arg); }
#elif defined(__wasm__)
/// The exception being propagated (null: none). Every call that may throw is followed by a test of
/// this variable (ExceptionLowering), so it is read far more often than written. A static root.
void* csrt_pending_exception;

static CSRT_THROWS void raise_exception(void* exception) {
    trace_throw(exception);
    eh_search(exception);
    csrt_pending_exception = exception;
    // Debugging aid: wasm has no unwinder to show where an exception came from, but a trap prints
    // the engine's backtrace (wasmtime: with function names unless the module was stripped).
    if (s_trap_on_throw < 0) s_trap_on_throw = getenv("CSRT_TRAP_ON_THROW") != NULL;
    if (s_trap_on_throw) __builtin_trap();
}

/// The landing-pad code (wasm: reached by a branch after the call that threw): take the exception.
void* csrt_begin_catch(void* unused) {
    (void)unused;
    void* exception = csrt_pending_exception;
    csrt_pending_exception = NULL;
    return exception;
}

/// ExceptionLowering leaves the calls in these functions alone: they look at the pending
/// exception themselves (they are the only C code that catches).
void* csrt_trap_call(void (*fn)(void*), void* arg) {
    csrt_EhFrame barrier;
    csrt_eh_push_barrier(&barrier);
    fn(arg);
    csrt_eh_pop(&barrier);
    return csrt_begin_catch(NULL);
}

/// main's propagate block (ExceptionLowering): the exception reached the top of the stack. `used`:
/// nothing references it until that pass runs, after the runtime's dead code is dropped.
__attribute__((used)) _Noreturn void csrt_unhandled_pending(void) { unhandled(csrt_begin_catch(NULL)); }
#else
static CSRT_THROWS void raise_exception(void* exception) {
    trace_throw(exception);
    csrt_Throw* t = calloc(1, sizeof *t);
    if (!t) abort();
    t->exception = exception;
    t->fresh = ((csrt_Exception*)exception)->eh_clause == NULL;
    t->unwind.exception_class = CSRT_EXCEPTION_CLASS;
    t->unwind.exception_cleanup = throw_cleanup;
    s_in_flight = exception;
    _Unwind_RaiseException(&t->unwind);
#if !defined(_WIN32) || !defined(__aarch64__)
    if (tl_trap) _Unwind_ForcedUnwind(&t->unwind, trap_stop, tl_trap);  // never returns
#endif
    // Only returns when the search phase found no handler: the exception is unhandled. Like .NET,
    // still run the finally blocks on the way out (forced unwind), then report at the stack's end.
    _Unwind_ForcedUnwind(&t->unwind, unhandled_stop, NULL);
    unhandled(exception);
}

// Called first thing in a landing pad: unwrap the managed exception object.
void* csrt_begin_catch(void* unwind_exception) {
    struct _Unwind_Exception* unwind = unwind_exception;
    csrt_Throw* t = (csrt_Throw*)((char*)unwind - offsetof(csrt_Throw, unwind));
    void* exception = t->exception;
    free(t);
    s_in_flight = NULL;
    return exception;
}
#endif

// Exception.GetExceptionCount (the System.Runtime counter exception-count, #455): every new dispatch, not a rethrow (`throw;`), as NativeAOT
// counts the first frame of a throw that is not a rethrow.
static uint32_t s_exception_count;
uint32_t csrt_exception_count(void) { return __atomic_load_n(&s_exception_count, __ATOMIC_RELAXED); }

// `throw e`: a new stack trace starts here, even for an exception thrown before (as in .NET).
void csrt_throw_object(void* exception) {
    if (!exception)  // `throw null;` throws a NullReferenceException
        exception = new_exception(&csrt_MT_System_NullReferenceException,
            CSRT_RESKEY("Arg_NullReferenceException", "Object reference not set to an instance of an object."));
    __atomic_fetch_add(&s_exception_count, 1, __ATOMIC_RELAXED);
    trace_reset(exception);
    trace_mark_thrown(exception);
    eh_forget(exception);
    raise_first_chance(exception);
    eh_forget(exception);
    raise_exception(exception);
}

// `throw;`, `await` of a faulted task: a new dispatch, but the frames recorded so far stay, and the
// frames it passes through next are appended.
void csrt_rethrow(void* exception) {
    trace_mark_thrown(exception);
    eh_forget(exception);
    raise_first_chance(exception);
    eh_forget(exception);
    raise_exception(exception);
}

// An exception leaving a landing pad's dispatch (finally blocks run, no handler there): the same
// dispatch goes on, with the first pass's verdict.
void csrt_propagate(void* exception) { raise_exception(exception); }

/// ExceptionDispatchInfo.Throw(): the frames captured by Capture(), then .NET's marker line, then the
/// frames from here on.
void csrt_exception_throw_captured(void* exception, void* captured) {
    csrt_Exception* e = exception;
    csrt_Array* frames = captured;
    if (frames) {
        CSRT_STORE_REF(e->trace, trace_copy(frames, trace_count(frames) + 8));
        trace_append(e, TRACE_PREVIOUS_LOCATION);
        trace_data(e->trace)->frame = 0;  // Throw() runs elsewhere on the stack than the capture
    } else trace_reset(e);
    trace_mark_thrown(e);
    __atomic_fetch_add(&s_exception_count, 1, __ATOMIC_RELAXED);
    eh_forget(e);
    raise_first_chance(exception);
    eh_forget(e);
    raise_exception(exception);
}

#ifdef __wasm__
// wasm32: a site's landing-pad code ran, the exception is passing through (or caught in) this frame.
void csrt_trace_frame(void* unwind_exception, const void* site) {
#ifdef CSRT_WASM_EXNREF
    if (site && s_trace && unwind_exception) trace_append(unwind_exception, site);
#else
    (void)unwind_exception;
    if (site && s_trace && csrt_pending_exception) trace_append(csrt_pending_exception, site);
#endif
}
#endif

// An exception leaves a finally block (or a using's Dispose) at `site`. Run on the normal path
// (parent not null), CoreCLR lists the method a second time, for its own frame below the funclet's.
void csrt_trace_finally(void* unwind_exception, const void* site, const void* parent) {
    if (!s_trace) return;
#ifdef __wasm__
#ifdef CSRT_WASM_EXNREF
    csrt_Exception* e = unwind_exception;
#else
    (void)unwind_exception;
    csrt_Exception* e = csrt_pending_exception;
#endif
    if (!e) return;
    trace_append(e, site);
    if (parent) trace_append(e, parent);
#else
    csrt_Exception* e = ((csrt_Throw*)((char*)unwind_exception - offsetof(csrt_Throw, unwind)))->exception;
    if (!parent) return;
    // The search phase has listed the whole stack by now: the parent goes right after this site.
    trace_append(e, parent);
    TraceData* data = trace_data(e->trace);
    int32_t at = data->count - 2;
    while (at >= 0 && data->sites[at] != site) at--;
    if (at >= 0) {
        memmove(&data->sites[at + 2], &data->sites[at + 1], sizeof(void*) * (size_t)(data->count - 2 - at));
        data->sites[at + 1] = parent;
    }
#endif
}

// Runtime-raised exceptions, with .NET's exact messages.
void csrt_throw_null_reference(void) {
    void* e = new_exception(&csrt_MT_System_NullReferenceException,
        CSRT_RESKEY("Arg_NullReferenceException", "Object reference not set to an instance of an object."));
#ifdef _WIN32
    s_implicit_null_reference = e;
#endif
    csrt_throw_object(e);
}
void csrt_throw_index_out_of_range(void) {
    csrt_throw_object(new_exception(&csrt_MT_System_IndexOutOfRangeException,
        CSRT_RESKEY("Arg_IndexOutOfRangeException", "Index was outside the bounds of the array.")));
}
/// Array.GetLength/GetUpperBound/GetLowerBound with a dimension the array doesn't have.
void csrt_throw_rank_out_of_range(void) {
    csrt_throw_object(new_exception(&csrt_MT_System_IndexOutOfRangeException,
        CSRT_RESKEY("IndexOutOfRange_ArrayRankIndex", "Array does not have that many dimensions.")));
}
void csrt_throw_divide_by_zero(void) {
    csrt_throw_object(new_exception(&csrt_MT_System_DivideByZeroException,
        CSRT_RESKEY("Arg_DivideByZero", "Attempted to divide by zero.")));
}
void csrt_throw_overflow(void) {
    csrt_throw_object(new_exception(&csrt_MT_System_OverflowException,
        CSRT_RESKEY("Arg_OverflowException", "Arithmetic operation resulted in an overflow.")));
}
/// Allocation failed / exceeded a CLR size limit: a catchable OutOfMemoryException (never abort).
void csrt_throw_out_of_memory(const char* message) {
    csrt_throw_object(new_exception(&csrt_MT_System_OutOfMemoryException,
        message ? message : CSRT_RESKEY("Arg_OutOfMemoryException", "Insufficient memory to continue the execution of the program.")));
}
void csrt_throw_negate_overflow(void) {
    csrt_throw_object(new_exception(&csrt_MT_System_OverflowException,
        CSRT_RESKEY("Overflow_NegateTwosCompNum", "Negating the minimum value of a twos complement number is invalid.")));
}
void csrt_throw_array_type_mismatch(void) {
    csrt_throw_object(new_exception(&csrt_MT_System_ArrayTypeMismatchException,
        CSRT_RESKEY("Arg_ArrayTypeMismatchException", "Attempted to access an element as a type incompatible with the array.")));
}
void csrt_throw_array_copy_mismatch(void) {
    csrt_throw_object(new_exception(&csrt_MT_System_ArrayTypeMismatchException,
        CSRT_RESKEY("ArrayTypeMismatch_CantAssignType", "Source array type cannot be assigned to destination array type.")));
}
void csrt_throw_invalid_cast_copy(void) {
    csrt_throw_object(new_exception(&csrt_MT_System_InvalidCastException,
        CSRT_RESKEY("InvalidCast_DownCastArrayElement", "At least one element in the source array could not be cast down to the destination array type.")));
}
void csrt_throw_invalid_cast_from(const csrt_MethodTable* from, const csrt_MethodTable* to) {
    const char* fn = csrt_mt_name(from);
    const char* tn = csrt_mt_name(to);
    char buffer[1024];
    snprintf(buffer, sizeof buffer, "Unable to cast object of type '%s' to type '%s'.", fn ? fn : "?", tn ? tn : "?");
    csrt_throw_object(new_exception(&csrt_MT_System_InvalidCastException, buffer));
}

// Throw by type *name* + message: for runtime code that only has a name-only method table
// (strings.c, format.c). Resolves to the real exception class so `catch (FormatException)` works.
static const csrt_ExceptionMethodTable* const s_by_name[] = {
    &csrt_MT_System_Exception, &csrt_MT_System_SystemException, &csrt_MT_System_ArgumentException,
    &csrt_MT_System_ArgumentNullException, &csrt_MT_System_ArgumentOutOfRangeException,
    &csrt_MT_System_InvalidOperationException, &csrt_MT_System_ObjectDisposedException,
    &csrt_MT_System_NotSupportedException, &csrt_MT_System_PlatformNotSupportedException, &csrt_MT_System_NotImplementedException,
    &csrt_MT_System_NullReferenceException, &csrt_MT_System_IndexOutOfRangeException,
    &csrt_MT_System_ArithmeticException, &csrt_MT_System_DivideByZeroException, &csrt_MT_System_OverflowException,
    &csrt_MT_System_InvalidCastException, &csrt_MT_System_FormatException,
    &csrt_MT_System_Collections_Generic_KeyNotFoundException,
    &csrt_MT_System_Threading_ThreadStateException, &csrt_MT_System_Threading_SynchronizationLockException,
    &csrt_MT_System_Threading_ThreadInterruptedException,
    &csrt_MT_System_ArrayTypeMismatchException, &csrt_MT_System_RankException, &csrt_MT_System_OperationCanceledException,
    &csrt_MT_System_Threading_Tasks_TaskCanceledException, &csrt_MT_System_AggregateException,
    &csrt_MT_System_OutOfMemoryException,
    &csrt_MT_System_TypeLoadException, &csrt_MT_System_DllNotFoundException, &csrt_MT_System_EntryPointNotFoundException,
};

static csrt_String* chars_slice(csrt_String* s, int32_t start, int32_t length) {
    csrt_String* r = csrt_string_alloc_zeroed((int64_t)length);
    memcpy(r->chars, s->chars + start, 2 * (size_t)length);
    return r;
}

/// Throws one of the exceptions threads.c raises for mutexes and semaphores (0 ApplicationException, 1 AbandonedMutexException,
/// 2 SemaphoreFullException). Not in the by-name table above, so a program links their tables only when it uses those objects.
void csrt_throw_sync(int32_t which, csrt_String* message) {
    const csrt_ExceptionMethodTable* mt = which == 0 ? &csrt_MT_System_ApplicationException
        : which == 1 ? &csrt_MT_System_Threading_AbandonedMutexException : &csrt_MT_System_Threading_SemaphoreFullException;
    void* e = csrt_alloc(&mt->header, sizeof(csrt_Exception));
    csrt_exception_init(e, message, NULL, NULL);
    csrt_throw_object(e);
}

void csrt_throw(const csrt_MethodTable* type, csrt_String* message) {
    const csrt_ExceptionMethodTable* mt = &csrt_MT_System_Exception;
    const char* type_name = type ? csrt_mt_name(type) : NULL;
    for (size_t i = 0; type_name && i < sizeof s_by_name / sizeof *s_by_name; i++)
        if (strcmp(s_by_name[i]->header.name, type_name) == 0) mt = s_by_name[i];
    void* e = csrt_alloc(&mt->header, sizeof(csrt_Exception));
    // Runtime helpers spell ArgumentException messages out in full ("... (Parameter 'x')"); split
    // the suffix off into ParamName, which .NET sets and Message re-appends.
    csrt_String* param_name = NULL;
    if (message && (mt == &csrt_MT_System_ArgumentException || mt == &csrt_MT_System_ArgumentNullException
                    || mt == &csrt_MT_System_ArgumentOutOfRangeException)) {
        static const char marker[] = " (Parameter '";
        const int32_t m = (int32_t)sizeof marker - 1, n = message->length;
        const uint16_t* c = message->chars;
        if (n >= m + 2 && c[n - 1] == ')' && c[n - 2] == '\'')
            for (int32_t at = n - 2 - m; at >= 0; at--) {
                int32_t k = 0;
                while (k < m && c[at + k] == (uint16_t)marker[k]) k++;
                if (k < m) continue;
                param_name = chars_slice(message, at + m, n - 2 - (at + m));
                message = chars_slice(message, 0, at);
                break;
            }
    }
    csrt_exception_init(e, message, NULL, param_name);
    csrt_throw_object(e);
}

#ifndef __wasm__
// ---------------------------------------------------------------------------------------------
// Personality routine (Itanium C++ ABI §7, LSDA format as emitted by LLVM)
// ---------------------------------------------------------------------------------------------
enum {
    DW_EH_PE_absptr = 0x00, DW_EH_PE_uleb128 = 0x01, DW_EH_PE_udata2 = 0x02, DW_EH_PE_udata4 = 0x03,
    DW_EH_PE_udata8 = 0x04, DW_EH_PE_sleb128 = 0x09, DW_EH_PE_sdata2 = 0x0A, DW_EH_PE_sdata4 = 0x0B,
    DW_EH_PE_sdata8 = 0x0C, DW_EH_PE_pcrel = 0x10, DW_EH_PE_indirect = 0x80, DW_EH_PE_omit = 0xFF,
};

static uintptr_t read_uleb128(const uint8_t** p) {
    uintptr_t result = 0;
    unsigned shift = 0;
    uint8_t byte;
    do {
        byte = *(*p)++;
        result |= (uintptr_t)(byte & 0x7F) << shift;
        shift += 7;
    } while (byte & 0x80);
    return result;
}

static intptr_t read_sleb128(const uint8_t** p) {
    uintptr_t result = 0;
    unsigned shift = 0;
    uint8_t byte;
    do {
        byte = *(*p)++;
        result |= (uintptr_t)(byte & 0x7F) << shift;
        shift += 7;
    } while (byte & 0x80);
    if ((byte & 0x40) && shift < sizeof(result) * 8) result |= ~(uintptr_t)0 << shift;
    return (intptr_t)result;
}

static size_t encoded_size(uint8_t encoding) {
    switch (encoding & 0x0F) {
        case DW_EH_PE_absptr: return sizeof(uintptr_t);
        case DW_EH_PE_udata2: case DW_EH_PE_sdata2: return 2;
        case DW_EH_PE_udata4: case DW_EH_PE_sdata4: return 4;
        case DW_EH_PE_udata8: case DW_EH_PE_sdata8: return 8;
        default: abort();
    }
}

static uintptr_t read_encoded(const uint8_t** p, uint8_t encoding) {
    if (encoding == DW_EH_PE_omit) return 0;
    const uint8_t* start = *p;
    uintptr_t result;
    switch (encoding & 0x0F) {
        case DW_EH_PE_absptr: memcpy(&result, *p, sizeof result); *p += sizeof result; break;
        case DW_EH_PE_uleb128: result = read_uleb128(p); break;
        case DW_EH_PE_sleb128: result = (uintptr_t)read_sleb128(p); break;
        case DW_EH_PE_udata2: { uint16_t v; memcpy(&v, *p, 2); *p += 2; result = v; break; }
        case DW_EH_PE_udata4: { uint32_t v; memcpy(&v, *p, 4); *p += 4; result = v; break; }
        case DW_EH_PE_udata8: { uint64_t v; memcpy(&v, *p, 8); *p += 8; result = (uintptr_t)v; break; }
        case DW_EH_PE_sdata2: { int16_t v; memcpy(&v, *p, 2); *p += 2; result = (uintptr_t)(intptr_t)v; break; }
        case DW_EH_PE_sdata4: { int32_t v; memcpy(&v, *p, 4); *p += 4; result = (uintptr_t)(intptr_t)v; break; }
        case DW_EH_PE_sdata8: { int64_t v; memcpy(&v, *p, 8); *p += 8; result = (uintptr_t)v; break; }
        default: abort();
    }
    if (result != 0) {
        if ((encoding & 0x70) == DW_EH_PE_pcrel) result += (uintptr_t)start;
        else if ((encoding & 0x70) != 0) abort();  // textrel/datarel/funcrel: not emitted on our targets
        if (encoding & DW_EH_PE_indirect) result = *(const uintptr_t*)result;
    }
    return result;
}

static int is_instance_of(void* exception, const csrt_MethodTable* type) {
    for (const csrt_MethodTable* mt = ((csrt_Object*)exception)->mt; mt; mt = mt->base)
        if (mt == type) return 1;
    return 0;
}

/// The record of the innermost frame of `owner` the search has not passed yet. Records are linked
/// innermost first, the search meets frames innermost first, and within a frame it meets the clauses
/// of inner trys first, so the cursor only moves outward; a clause of the try the cursor is on, in
/// the same frame (CFA), is another handler of that try.
static csrt_EhFrame* eh_find_frame(csrt_Throw* t, const csrt_EhTry* owner, uintptr_t cfa) {
    csrt_EhFrame* f = t->cursor;
    if (!f) f = tl_eh_frames;
    else if (f->owner != owner || t->cursor_cfa != cfa) f = f->prev;
    while (f && f->owner != owner) f = f->prev;
    if (f) {
        t->cursor = f;
        t->cursor_cfa = cfa;
    }
    return f;
}

/// Search phase at a `when` clause whose type matches: run its filter (first search of this dispatch)
/// or look up the verdict of the search that ran them.
static bool eh_filter_accepts(csrt_Throw* t, const csrt_EhClause* c, uintptr_t cfa) {
    csrt_EhFrame* f = eh_find_frame(t, c->owner, cfa);
    if (!f) eh_fatal("exception filter without its frame record");
    csrt_Exception* e = t->exception;
    if (!t->fresh) return e->eh_clause == c && e->eh_frame == f;
    int32_t accepted = c->filter(f, e);
    s_in_flight = e;  // an exception thrown and caught inside the filter took the root
    if (accepted) {
        e->eh_clause = c;
        e->eh_frame = f;
    } else if (!e->eh_clause) e->eh_clause = CSRT_EH_SEARCHED;
    return accepted;
}

typedef struct {
    uintptr_t function_start;
    uintptr_t lp_start;
    uintptr_t raw_ip;
    uintptr_t ip;
    const uint8_t* class_info;
    uint8_t ttype_encoding;
    const uint8_t* action_table;
    uintptr_t landing_pad;
    uintptr_t action;
} LsdaSite;

static bool lsda_find_site(struct _Unwind_Context* context, const uint8_t* lsda, LsdaSite* out) {
    if (!lsda) return false;

    uintptr_t function_start = _Unwind_GetRegionStart(context);
    int ip_before = 0;
    uintptr_t raw_ip = _Unwind_GetIPInfo(context, &ip_before);
    uintptr_t ip = (!ip_before && raw_ip > 0) ? raw_ip - 1 : raw_ip;

    const uint8_t* p = lsda;
    uint8_t lp_start_encoding = *p++;
    uintptr_t lp_start = lp_start_encoding == DW_EH_PE_omit ? function_start : read_encoded(&p, lp_start_encoding);
    uint8_t ttype_encoding = *p++;
    const uint8_t* class_info = NULL;
    if (ttype_encoding != DW_EH_PE_omit) {
        uintptr_t offset = read_uleb128(&p);
        class_info = p + offset;
    }
    uint8_t call_site_encoding = *p++;
    uintptr_t call_site_table_length = read_uleb128(&p);
    const uint8_t* call_site_table_end = p + call_site_table_length;
    const uint8_t* action_table = call_site_table_end;

    uintptr_t landing_pad = 0, action = 0;
    bool found = false;
    while (p < call_site_table_end) {
        uintptr_t start = read_encoded(&p, call_site_encoding);
        uintptr_t length = read_encoded(&p, call_site_encoding);
        uintptr_t pad = read_encoded(&p, call_site_encoding);
        uintptr_t act = read_uleb128(&p);
        if (ip < function_start + start) break;
        if (ip < function_start + start + length) {
            landing_pad = pad;
            action = act;
            found = true;
            break;
        }
    }
    if (!found || landing_pad == 0) return false;
    *out = (LsdaSite){
        .function_start = function_start,
        .lp_start = lp_start,
        .raw_ip = raw_ip,
        .ip = ip,
        .class_info = class_info,
        .ttype_encoding = ttype_encoding,
        .action_table = action_table,
        .landing_pad = landing_pad,
        .action = action,
    };
    return true;
}

static const void* lsda_action_type(const LsdaSite* s, intptr_t type_index) {
    if (type_index <= 0 || !s->class_info) return NULL;
    const uint8_t* entry = s->class_info - (uintptr_t)type_index * encoded_size(s->ttype_encoding);
    return (const void*)read_encoded(&entry, s->ttype_encoding);
}

typedef struct {
    uintptr_t caller_ra;
    uintptr_t self_base;
    bool anchor_found;
    bool skip_self;
    bool need_file_info;
    bool oom;
    int32_t skip;
    int32_t skipped;
    int32_t max_frames;
    int32_t count;
    int32_t capacity;
    csrt_TraceFrame* frames;
} CaptureWalk;

static bool capture_append(CaptureWalk* walk, csrt_TraceFrame frame) {
    if (walk->skipped < walk->skip) { walk->skipped++; return true; }
    if (walk->count >= walk->capacity) {
        int32_t next = walk->capacity ? walk->capacity * 2 : 32;
        csrt_TraceFrame* grown = realloc(walk->frames, (size_t)next * sizeof(csrt_TraceFrame));
        if (!grown) { walk->oom = true; return false; }
        walk->frames = grown;
        walk->capacity = next;
    }
    walk->frames[walk->count++] = frame;
    return walk->max_frames <= 0 || walk->count < walk->max_frames;
}

static bool frame_in_self_module(uintptr_t check_ip, uintptr_t self_base, uintptr_t* out_rva) {
#ifdef _WIN32
    HMODULE fm = NULL;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                           (LPCWSTR)(const void*)check_ip, &fm) || (uintptr_t)fm != self_base)
        return false;
    *out_rva = check_ip - self_base;
    return true;
#else
    Dl_info dli;
    if (!dladdr((const void*)check_ip, &dli) || !dli.dli_fbase || (uintptr_t)dli.dli_fbase != self_base)
        return false;
    if (dli.dli_sname && strcmp(dli.dli_sname, "_start") == 0)
        return false;
    *out_rva = check_ip - self_base;
    return true;
#endif
}

#ifdef _WIN32
EXCEPTION_DISPOSITION csrt_personality(PEXCEPTION_RECORD record, void* frame, PCONTEXT context, PDISPATCHER_CONTEXT dispatch);

// Windows _Unwind_Backtrace walks OS SEH frames (ntdll, libunwind, CRT) whose LSDA slot is a
// PE SCOPE_TABLE rather than an Itanium DWARF LSDA. Verify via .pdata/.xdata that the frame's
// exception handler is csrt_personality before lsda_find_site reads its LSDA bytes.
static const uint8_t* win32_frame_lsda(uintptr_t check_ip, uintptr_t self_base) {
    DWORD64 image_base = 0;
    PRUNTIME_FUNCTION rf = RtlLookupFunctionEntry((DWORD64)check_ip, &image_base, NULL);
    if (!rf || (uintptr_t)image_base != self_base) return NULL;
#if defined(__aarch64__)
    // Packed .pdata has no handler. In full ARM64 .xdata the handler RVA follows
    // the header, optional extended counts, epilog scopes and unwind code words.
    if (!rf->UnwindData || (rf->UnwindData & 3u)) return NULL;
    const uint32_t* data = (const uint32_t*)(self_base + rf->UnwindData);
    uint32_t header = *data++;
    if ((header & (7u << 18)) != (1u << 20)) return NULL;  // version 0, X set
    uint32_t epilogs = (header >> 22) & 31u, words = header >> 27;
    if (!epilogs && !words) {
        uint32_t extended = *data++;
        epilogs = extended & 0xffffu;
        words = (extended >> 16) & 0xffu;
    }
    if (!(header & (1u << 21))) data += epilogs;  // E: single epilog encoded in header
    // libunwind's ARM64 backtrace reports the previous frame's handler data.
    // The current frame's LSDA immediately follows its handler RVA.
    return self_base + data[words] == (uintptr_t)&csrt_personality ? (const uint8_t*)(data + words + 1) : NULL;
#else
    RUNTIME_FUNCTION cur = *rf;
    for (int depth = 0; depth < 16; depth++) {
        if (cur.UnwindData == 0 || (cur.UnwindData & 3u) != 0) return NULL;
        const uint8_t* ui = (const uint8_t*)((uintptr_t)image_base + cur.UnwindData);
        uint8_t version = ui[0] & 7;
        uint8_t flags = (uint8_t)(ui[0] >> 3);
        if (version != 1 && version != 2) return NULL;
        uint8_t count_of_codes = ui[2];
        size_t codes_slots = (size_t)((count_of_codes + 1u) & ~1u);
        const uint8_t* tail = ui + 4 + codes_slots * 2;
        if (flags & UNW_FLAG_CHAININFO) {
            memcpy(&cur, tail, sizeof cur);
            continue;
        }
        if ((flags & (UNW_FLAG_EHANDLER | UNW_FLAG_UHANDLER)) == 0)
            return NULL;
        uint32_t handler_rva = 0;
        memcpy(&handler_rva, tail, sizeof handler_rva);
        return handler_rva && self_base + handler_rva == (uintptr_t)&csrt_personality ? tail + 4 : NULL;
    }
    return NULL;
#endif
}
#endif

#ifndef _WIN32
_Unwind_Reason_Code csrt_personality(int version, _Unwind_Action actions, uint64_t exception_class,
                                     struct _Unwind_Exception* unwind, struct _Unwind_Context* context);

#if defined(__APPLE__)
#include <libunwind.h>
#else
struct csrt_dwarf_eh_bases { uintptr_t tbase, dbase, func; };
// libgcc (libgcc_s, libgcc_eh) and LLVM libunwind both export it: the .eh_frame FDE covering a pc.
void* _Unwind_Find_FDE(const void* pc, struct csrt_dwarf_eh_bases* bases);

/// read_encoded for the CIE's personality pointer, failing (not aborting) on encodings it doesn't expect.
__attribute__((cold)) static bool read_cie_pointer(const uint8_t** p, const uint8_t* end, uint8_t encoding, uintptr_t* out) {
    const uint8_t* start = *p;
    size_t size;
    switch (encoding & 0x0F) {
        case DW_EH_PE_absptr: size = sizeof(uintptr_t); break;
        case DW_EH_PE_udata2: case DW_EH_PE_sdata2: size = 2; break;
        case DW_EH_PE_udata4: case DW_EH_PE_sdata4: size = 4; break;
        case DW_EH_PE_udata8: case DW_EH_PE_sdata8: size = 8; break;
        default: return false;
    }
    if ((encoding & 0x70) != 0 && (encoding & 0x70) != DW_EH_PE_pcrel) return false;
    if ((size_t)(end - start) < size) return false;
    uintptr_t value = read_encoded(p, (uint8_t)(encoding & 0x7F));  // absolute or pc-relative, not yet indirect
    if (value && (encoding & DW_EH_PE_indirect)) value = *(const uintptr_t*)value;
    *out = value;
    return true;
}

/// The personality routine an .eh_frame FDE's CIE names (0: none, or a CIE this can't read).
__attribute__((cold)) static uintptr_t fde_personality(const uint8_t* fde) {
    uint32_t fde_length;
    memcpy(&fde_length, fde, 4);
    if (fde_length == 0 || fde_length == 0xFFFFFFFFu) return 0;  // 64-bit DWARF: not emitted for .eh_frame here
    int32_t cie_offset;
    memcpy(&cie_offset, fde + 4, 4);
    if (cie_offset <= 0) return 0;
    const uint8_t* cie = fde + 4 - cie_offset;
    uint32_t cie_length;
    memcpy(&cie_length, cie, 4);
    if (cie_length < 8 || cie_length == 0xFFFFFFFFu) return 0;
    const uint8_t* end = cie + 4 + cie_length;
    const uint8_t* p = cie + 8;  // length, CIE id
    uint8_t version = *p++;
    const char* augmentation = (const char*)p;
    size_t aug_length = strnlen(augmentation, (size_t)(end - p));
    if (p + aug_length >= end || augmentation[0] != 'z') return 0;  // no augmentation data: no personality
    p += aug_length + 1;
    (void)read_uleb128(&p);  // code alignment
    (void)read_sleb128(&p);  // data alignment
    if (version == 1) p++; else (void)read_uleb128(&p);  // return address register
    (void)read_uleb128(&p);  // augmentation data length
    for (size_t i = 1; i < aug_length && p < end; i++) {
        switch (augmentation[i]) {
            case 'P': {
                uint8_t encoding = *p++;
                uintptr_t personality = 0;
                return read_cie_pointer(&p, end, encoding, &personality) ? personality : 0;
            }
            case 'L': case 'R': p++; break;
            case 'S': case 'B': case 'G': break;
            default: return 0;
        }
    }
    return 0;
}
#endif

/// Is csrt_personality the frame's personality routine? Only then is its LSDA csharpc's, with trace sites as type
/// entries: a function of the same module built by another front-end (statically linked C, C++ or Rust code) has an
/// LSDA of its own whose type entries aren't csharpc's to read. (Windows checks the handler in win32_frame_lsda.)
/// Cached per function start: locating the FDE (and, with LLVM libunwind, a cursor per call) is slow.
__attribute__((cold)) static bool frame_has_csrt_personality(struct _Unwind_Context* context, uintptr_t func_start, uintptr_t check_ip) {
    if (!func_start) return false;
    static uintptr_t cache[256];  // (function start << 1) | verdict; 0: empty
    size_t slot = (size_t)((func_start >> 2) * 0x9E3779B97F4A7C15ull >> 56) & 255;
    uintptr_t entry = __atomic_load_n(&cache[slot], __ATOMIC_RELAXED);
    if (entry >> 1 == func_start) return entry & 1;
    bool ours;
#if defined(__APPLE__)
    (void)check_ip;
    unw_proc_info_t info;
    ours = unw_get_proc_info((unw_cursor_t*)context, &info) == UNW_ESUCCESS && info.handler == (unw_word_t)(uintptr_t)&csrt_personality;
#else
    (void)context;
    struct csrt_dwarf_eh_bases bases;
    const uint8_t* fde = _Unwind_Find_FDE((const void*)check_ip, &bases);
    ours = fde && fde_personality(fde) == (uintptr_t)&csrt_personality;
#endif
    __atomic_store_n(&cache[slot], (func_start << 1) | (ours ? 1u : 0u), __ATOMIC_RELAXED);
    return ours;
}
#endif

static _Unwind_Reason_Code capture_walk_frame(struct _Unwind_Context* context, void* parameter) {
    CaptureWalk* walk = parameter;
    int ip_before = 0;
    uintptr_t raw_ip = _Unwind_GetIPInfo(context, &ip_before);
    if (raw_ip == 0) return _URC_END_OF_STACK;

    if (!walk->anchor_found) {
        if (raw_ip != walk->caller_ra) return _URC_NO_REASON;
        walk->anchor_found = true;
        if (walk->skip_self) return _URC_NO_REASON;
    }

    uintptr_t func_start = _Unwind_GetRegionStart(context);
    uintptr_t diff = (func_start && raw_ip >= func_start) ? (raw_ip - func_start) : 0;
    int32_t nat_off = (func_start && raw_ip >= func_start && diff <= INT32_MAX) ? (int32_t)diff : -1;

    uintptr_t rva = 0;
    uintptr_t check_ip = (!ip_before && raw_ip > 0) ? raw_ip - 1 : raw_ip;
    bool in_self = frame_in_self_module(check_ip, walk->self_base, &rva);

    if (s_trace) {
        if (!in_self) return _URC_NO_REASON;
#ifdef _WIN32
        const uint8_t* data = win32_frame_lsda(check_ip, walk->self_base);
#else
        if (!frame_has_csrt_personality(context, func_start, check_ip)) return _URC_NO_REASON;
        const uint8_t* data = (const uint8_t*)_Unwind_GetLanguageSpecificData(context);
#endif
        LsdaSite lsda;
        if (!lsda_find_site(context, data, &lsda) || lsda.action == 0) return _URC_NO_REASON;
        const uint8_t* record = lsda.action_table + lsda.action - 1;
        for (;;) {
            intptr_t type_index = read_sleb128(&record);
            const uint8_t* displacement_at = record;
            intptr_t displacement = read_sleb128(&record);
            const void* type = lsda_action_type(&lsda, type_index);
            if (type && trace_is_site(type)) {
                uint32_t flags = trace_flags(type);
                int32_t file_idx = (walk->need_file_info && (flags & TRACE_LOCATED)) ? ((const csrt_TraceSiteLocated*)type)->file : -1;
                int32_t line = (walk->need_file_info && (flags & TRACE_LOCATED)) ? ((const csrt_TraceSiteLocated*)type)->line : 0;
                csrt_TraceFrame f = {
                    .method_idx = (int32_t)trace_method(type),
                    .file_idx = file_idx,
                    .line = line,
                    .native_offset = nat_off,
                    .flags = flags,
                    .reserved = 0,
                    .rva = 0,
                };
                if (!capture_append(walk, f)) return _URC_END_OF_STACK;
            }
            if (displacement == 0) break;
            record = displacement_at + displacement;
        }
        return _URC_NO_REASON;
    }

    if (!in_self)
        return walk->count > 0 ? _URC_END_OF_STACK : _URC_NO_REASON;
    csrt_TraceFrame f = {
        .method_idx = -1,
        .file_idx = -1,
        .line = 0,
        .native_offset = nat_off,
        .flags = 0,
        .reserved = 0,
        .rva = rva,
    };
    return capture_append(walk, f) ? _URC_NO_REASON : _URC_END_OF_STACK;
}

__attribute__((noinline))
int32_t csrt_trace_capture(int32_t skip, int32_t need_file_info, int32_t skip_self, int32_t max_frames, csrt_TraceFrame** out_frames) {
    if (!out_frames) abort();
    *out_frames = NULL;
    if (skip < 0) skip = 0;
    init_self_module();
    CaptureWalk walk = {
        .caller_ra = (uintptr_t)__builtin_extract_return_addr(__builtin_return_address(0)),
        .self_base = __atomic_load_n(&s_self_base, __ATOMIC_ACQUIRE),
        .anchor_found = false,
        .skip_self = skip_self != 0,
        .need_file_info = need_file_info != 0,
        .oom = false,
        .skip = skip,
        .skipped = 0,
        .max_frames = max_frames,
        .count = 0,
        .capacity = 0,
        .frames = NULL,
    };
    _Unwind_Backtrace(capture_walk_frame, &walk);
    if (walk.oom) {
        free(walk.frames);
        csrt_throw_out_of_memory(NULL);
        return 0;
    }
    *out_frames = walk.frames;
    return walk.count;
}

#ifdef _WIN32
EXCEPTION_DISPOSITION _GCC_specific_handler(PEXCEPTION_RECORD, void*, PCONTEXT, PDISPATCHER_CONTEXT, _Unwind_Personality_Fn);
static _Unwind_Reason_Code personality(int version, _Unwind_Action actions, uint64_t exception_class,
                                       struct _Unwind_Exception* unwind, struct _Unwind_Context* context);

EXCEPTION_DISPOSITION csrt_personality(PEXCEPTION_RECORD record, void* frame, PCONTEXT context, PDISPATCHER_CONTEXT dispatch) {
    return _GCC_specific_handler(record, frame, context, dispatch, personality);
}

static _Unwind_Reason_Code personality(int version, _Unwind_Action actions, uint64_t exception_class,
                                       struct _Unwind_Exception* unwind, struct _Unwind_Context* context) {
#else
_Unwind_Reason_Code csrt_personality(int version, _Unwind_Action actions, uint64_t exception_class,
                                     struct _Unwind_Exception* unwind, struct _Unwind_Context* context) {
#endif
    if (version != 1) return _URC_FATAL_PHASE1_ERROR;
    if (exception_class != CSRT_EXCEPTION_CLASS) return _URC_CONTINUE_UNWIND;  // foreign (e.g. C++)

    LsdaSite lsda;
    if (!lsda_find_site(context, (const uint8_t*)_Unwind_GetLanguageSpecificData(context), &lsda)) return _URC_CONTINUE_UNWIND;

    uintptr_t lp_start = lsda.lp_start;
    const uint8_t* class_info = lsda.class_info;
    const uint8_t* action_table = lsda.action_table;
    uintptr_t landing_pad = lsda.landing_pad;
    uintptr_t action = lsda.action;

    void* exception = ((csrt_Throw*)((char*)unwind - offsetof(csrt_Throw, unwind)))->exception;

    if (actions & _UA_SEARCH_PHASE) {
        if (action == 0) return _URC_CONTINUE_UNWIND;  // cleanup only
        // Stack traces: site clauses come first; record them unless this frame is listed already.
        csrt_Exception* e = exception;
        uint64_t frame = (uint64_t)_Unwind_GetCFA(context);
        bool record_sites = s_trace && frame > (e->trace ? trace_data(e->trace)->frame : 0);
        // The frame recorded last again: an exception rethrown from a handler in it. Where LLVM inlined the method with the handler
        // (and its callers) into one function, the first search stopped at the handler, in the middle of the frame's site
        // clauses: the sites past it, the inlined callers' frames, are recorded now (the rethrow's pad lists them, after the
        // frames recorded already where it lists those too).
        const csrt_TraceSite* resume_after = !record_sites && s_trace && e->trace && frame == trace_data(e->trace)->frame
            ? trace_data(e->trace)->frame_last : NULL;
        const csrt_TraceSite* last_recorded = NULL;
        if (resume_after) {
            // Recorded already up to the handler's frame if the pad lists it (then the sites after it are new), else the pad starts
            // with the frames past it.
            bool listed = false;
            const uint8_t* scan = action_table + action - 1;
            for (;;) {
                intptr_t type_index = read_sleb128(&scan);
                const uint8_t* displacement_at = scan;
                intptr_t displacement = read_sleb128(&scan);
                const void* type = lsda_action_type(&lsda, type_index);
                if (type && trace_is_site(type) && trace_method(type) == trace_method(resume_after)) { listed = true; break; }
                if (displacement == 0) break;
                scan = displacement_at + displacement;
            }
            if (!listed) last_recorded = resume_after, resume_after = NULL;
        }
        const uint8_t* record = action_table + action - 1;
        _Unwind_Reason_Code result = _URC_CONTINUE_UNWIND;
        for (;;) {
            intptr_t type_index = read_sleb128(&record);
            const uint8_t* displacement_at = record;
            intptr_t displacement = read_sleb128(&record);
            if (type_index > 0 && class_info) {
                const void* type = lsda_action_type(&lsda, type_index);
                if (type && trace_is_site(type)) {
                    if (record_sites) { trace_append(e, type); last_recorded = type; }
                    else if (resume_after) {
                        if (trace_method(type) == trace_method(resume_after)) resume_after = NULL, last_recorded = type;
                    } else if (last_recorded) { trace_append(e, type); last_recorded = type; }
                } else if (type && *(const uint64_t*)type == CSRT_EH_CLAUSE_MAGIC) {
                    const csrt_EhClause* c = type;
                    if (c->filter && (!c->type || is_instance_of(exception, c->type))
                        && eh_filter_accepts((csrt_Throw*)((char*)unwind - offsetof(csrt_Throw, unwind)), c, frame)) {
                        result = _URC_HANDLER_FOUND;
                        break;
                    }
                } else if (!type || is_instance_of(exception, type)) { result = _URC_HANDLER_FOUND; break; }
            }
            if (displacement == 0) break;
            record = displacement_at + displacement;
        }
        if ((record_sites || last_recorded) && e->trace) {
            trace_data(e->trace)->frame = frame;
            if (last_recorded) trace_data(e->trace)->frame_last = last_recorded;
        }
        return result;
    }

    // Cleanup phase: enter the landing pad; the compiled code dispatches on the exception type.
    // Pads whose clauses only record stack-trace sites (no cleanup, no handler here) are skipped.
    if (action != 0 && !(actions & _UA_HANDLER_FRAME)) {
        bool cleanup = false;
        const uint8_t* record = action_table + action - 1;
        for (;;) {
            intptr_t type_index = read_sleb128(&record);
            const uint8_t* displacement_at = record;
            intptr_t displacement = read_sleb128(&record);
            if (type_index == 0) { cleanup = true; break; }
            if (type_index > 0 && class_info) {
                const void* type = lsda_action_type(&lsda, type_index);
                if (!type || !trace_is_site(type)) { cleanup = true; break; }  // a catch: the code re-checks it
            }
            if (displacement == 0) break;
            record = displacement_at + displacement;
        }
        if (!cleanup) return _URC_CONTINUE_UNWIND;
    }
    _Unwind_SetGR(context, __builtin_eh_return_data_regno(0), (uintptr_t)unwind);
    _Unwind_SetGR(context, __builtin_eh_return_data_regno(1), 0);
    _Unwind_SetIP(context, lp_start + landing_pad);
    return _URC_INSTALL_CONTEXT;
}
#else
int32_t csrt_trace_capture(int32_t skip, int32_t need_file_info, int32_t skip_self, int32_t max_frames, csrt_TraceFrame** out_frames) {
    (void)skip;
    (void)need_file_info;
    (void)skip_self;
    (void)max_frames;
    if (out_frames) *out_frames = NULL;
    return -1;
}
#endif
