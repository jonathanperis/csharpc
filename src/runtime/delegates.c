// csrt delegates: Delegate.Combine / Delegate.Remove for multicast delegates and events.
//
// Layout (FunctionCodeGen.Closures.cs): { mt, target, fn, invocation_list }. A single-cast
// delegate has a null list; a multicast delegate's list is a T[]-shaped array of single-cast
// delegates (and its own target/fn mirror the last entry).
#include "csrt.h"

#include <string.h>

typedef struct Delegate {
    const csrt_MethodTable* mt;
    void* target;
    void* fn;
    csrt_Array* list;
} Delegate;
_Static_assert(sizeof(Delegate) == 4 * sizeof(void*), "Delegate size must match ModuleCodeGen.DelegateMethodTable");

static int64_t count_of(const Delegate* d) { return d->list ? d->list->length : 1; }
static Delegate* entry_at(Delegate* d, int64_t i) { return d->list ? ((Delegate**)d->list->data)[i] : d; }

static const csrt_MethodTable mt_argument = { NULL, "System.ArgumentException", 0, 0 };

static CSRT_THROWS void throw_type_mismatch(void) {
    csrt_throw(&mt_argument, csrt_string_from_utf8("Delegates must be of the same type."));
}

static Delegate* make_from_list(const csrt_MethodTable* mt, csrt_Array* list) {
    int64_t n = list->length;
    if (n == 0) return NULL;
    Delegate** entries = (Delegate**)list->data;
    if (n == 1) return entries[0];
    Delegate* d = csrt_alloc(mt, sizeof(Delegate));
    if (!d) return NULL;  // wasm32: OOM throw returns (CSRT_THROWS)
    CSRT_STORE_REF(d->list, list);
    CSRT_STORE_REF(d->target, entries[n - 1]->target);
    d->fn = entries[n - 1]->fn;
    return d;
}

Delegate* csrt_delegate_combine(Delegate* a, Delegate* b) {
    if (!a) return b;
    if (!b) return a;
    if (a->mt != b->mt) { throw_type_mismatch(); return NULL; }
    int64_t na = count_of(a), nb = count_of(b);
    csrt_Array* list = csrt_new_array(sizeof(void*), na + nb);
    if (!list) return NULL;  // wasm32: OOM throw returns (CSRT_THROWS)
    Delegate** entries = (Delegate**)list->data;
    CSRT_DIRTY_BEFORE(entries, sizeof(void*) * (size_t)(na + nb));
    for (int64_t i = 0; i < na; i++) entries[i] = entry_at(a, i);
    for (int64_t i = 0; i < nb; i++) entries[na + i] = entry_at(b, i);
    CSRT_DIRTY_AFTER(entries, sizeof(void*) * (size_t)(na + nb));
    return make_from_list(a->mt, list);
}

static bool same_entry(const Delegate* x, const Delegate* y) { return x->target == y->target && x->fn == y->fn; }

/// The virtual GetHashCode of delegate method tables (ModuleCodeGen.DelegateMethodTable): equal
/// delegates hash alike (the type and methods; .NET's values are unspecified).
/// A single-cast delegate of type `mt` over `fn` closed over `target` (MethodInfo.CreateDelegate).
void* csrt_delegate_create(const csrt_MethodTable* mt, void* target, const void* fn) {
    Delegate* d = csrt_alloc(mt, sizeof(Delegate));
    if (!d) return NULL;
    CSRT_STORE_REF(d->target, target);
    d->fn = (void*)fn;
    return d;
}

int32_t csrt_delegate_get_hash_code(Delegate* self) {
    uint64_t h = (uintptr_t)self->mt;
    int64_t n = count_of(self);
    for (int64_t i = 0; i < n; i++) h = h * 31 + (uintptr_t)entry_at(self, i)->fn;
    return (int32_t)(h ^ (h >> 32));
}

/// Delegate.Equals / operator ==: the same delegate type and the same invocation list (targets and
/// methods), as in .NET; two nulls are equal. Also the virtual Equals of delegate method tables.
bool csrt_delegate_equals(Delegate* a, Delegate* b) {
    if (a == b) return true;
    if (!a || !b || a->mt != b->mt) return false;
    int64_t n = count_of(a);
    if (n != count_of(b)) return false;
    for (int64_t i = 0; i < n; i++)
        if (!same_entry(entry_at(a, i), entry_at(b, i))) return false;
    return true;
}

/// Removes the last occurrence of value's invocation list from source's (Delegate.Remove semantics).
Delegate* csrt_delegate_remove(Delegate* source, Delegate* value) {
    if (!source) return NULL;
    if (!value) return source;
    if (source->mt != value->mt) { throw_type_mismatch(); return NULL; }
    int64_t ns = count_of(source), nv = count_of(value);
    for (int64_t start = ns - nv; start >= 0; start--) {
        bool match = true;
        for (int64_t k = 0; k < nv && match; k++) match = same_entry(entry_at(source, start + k), entry_at(value, k));
        if (!match) continue;
        int64_t remain = ns - nv;
        if (remain == 0) return NULL;
        if (remain == 1) return entry_at(source, start == 0 ? nv : 0);
        csrt_Array* list = csrt_new_array(sizeof(void*), remain);
        if (!list) return NULL;  // wasm32: OOM throw returns (CSRT_THROWS)
        Delegate** entries = (Delegate**)list->data;
        CSRT_DIRTY_BEFORE(entries, sizeof(void*) * (size_t)remain);
        int64_t n = 0;
        for (int64_t i = 0; i < ns; i++)
            if (i < start || i >= start + nv) entries[n++] = entry_at(source, i);
        CSRT_DIRTY_AFTER(entries, sizeof(void*) * (size_t)remain);
        return make_from_list(source->mt, list);
    }
    return source;
}

/// Delegate.HasSingleTarget: the delegate calls exactly one method (a null delegate is a null reference, as an instance member).
bool csrt_delegate_has_single_target(Delegate* d) {
    if (!d) { csrt_throw_null_reference(); return false; }
    return count_of(d) == 1;
}

/// Delegate.GetInvocationList(): a Delegate[] of the single-cast entries, in invocation order.
csrt_Array* csrt_delegate_get_invocation_list(Delegate* d) {
    if (!d) { csrt_throw_null_reference(); return NULL; }
    int64_t n = count_of(d);
    csrt_Array* result = csrt_new_array(sizeof(void*), n);
    if (!result) return NULL;  // wasm32: OOM throw returns (CSRT_THROWS)
    if (n > 0) {
        size_t bytes = sizeof(void*) * (size_t)n;
        CSRT_DIRTY_BEFORE(result->data, bytes);
        for (int64_t i = 0; i < n; i++) ((Delegate**)result->data)[i] = entry_at(d, i);
        CSRT_DIRTY_AFTER(result->data, bytes);
    }
    return result;
}
