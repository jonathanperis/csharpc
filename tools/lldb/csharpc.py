# lldb formatters for programs compiled by csharpc -g.
#   (lldb) command script import tools/lldb/csharpc.py
# or add `command script import <path>/tools/lldb/csharpc.py` to ~/.lldbinit.
#
# Matches tools/gdb/csharpc.py: System.String, T[], Span<T>/ReadOnlySpan<T>,
# List<T>, Nullable<T>, and System.Decimal.
import importlib.util
import os

try:
    import lldb
except ImportError:
    lldb = None


def _load_common():
    path = os.path.join(os.path.dirname(os.path.dirname(os.path.realpath(__file__))), "csharpc_pretty_common.py")
    spec = importlib.util.spec_from_file_location("csharpc_pretty_common", path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


_common = _load_common()
MAX_ELEMENTS = _common.MAX_ELEMENTS
MAX_STRING_CHARS = _common.MAX_STRING_CHARS
is_list_name = _common.is_list_name
is_span_name = _common.is_span_name
is_char_span_name = _common.is_char_span_name
is_nullable_name = _common.is_nullable_name
format_utf16_bytes = _common.format_utf16_bytes
format_decimal_parts = _common.format_decimal_parts

_DEFAULT_INVALID_ADDRESS = 0xFFFFFFFFFFFFFFFF


def _is_valid_addr(addr):
    invalid = getattr(lldb, "LLDB_INVALID_ADDRESS", _DEFAULT_INVALID_ADDRESS)
    return addr not in (0, invalid)


def _non_synth(valobj):
    return valobj.GetNonSyntheticValue() if hasattr(valobj, "GetNonSyntheticValue") else valobj


def _pointee_name(valobj):
    t = valobj.GetType()
    if t.IsPointerType():
        return t.GetPointeeType().GetName()
    return t.GetName()


def _read_utf16(valobj, addr, length):
    if length <= 0:
        return '""'
    if not _is_valid_addr(addr):
        return "<unreadable>"
    error = lldb.SBError()
    data = valobj.GetProcess().ReadMemory(addr, 2 * min(length, MAX_STRING_CHARS), error)
    if not error.Success():
        return "<unreadable>"
    return format_utf16_bytes(bytes(data), length)


def string_summary(valobj, internal_dict):
    raw = _non_synth(valobj)
    if raw.GetValueAsUnsigned(0) == 0:
        return "null"
    obj = raw.Dereference()
    length = int(obj.GetChildMemberWithName("Length").GetValueAsSigned(0))
    if length <= 0:
        return '""'
    chars = obj.GetChildMemberWithName("chars").GetLoadAddress()
    return _read_utf16(raw, chars, length)


def array_summary(valobj, internal_dict):
    raw = _non_synth(valobj)
    if raw.GetValueAsUnsigned(0) == 0:
        return "null"
    length = int(raw.Dereference().GetChildMemberWithName("Length").GetValueAsSigned(0))
    return "%s, Length = %d" % (_pointee_name(raw), length)


def span_summary(valobj, internal_dict):
    raw = _non_synth(valobj)
    name = raw.GetType().GetName()
    length = int(raw.GetChildMemberWithName("_length").GetValueAsSigned(0))
    if is_char_span_name(name):
        if length <= 0:
            return '%s, Length = 0 ""' % name
        ptr = raw.GetChildMemberWithName("_pointer").GetValueAsUnsigned(0)
        if _is_valid_addr(ptr):
            return "%s, Length = %d %s" % (name, length, _read_utf16(raw, ptr, length))
    return "%s, Length = %d" % (name, length)


def list_summary(valobj, internal_dict):
    raw = _non_synth(valobj)
    if raw.GetValueAsUnsigned(0) == 0:
        return "null"
    size = int(raw.Dereference().GetChildMemberWithName("_size").GetValueAsSigned(0))
    return "%s, Count = %d" % (_pointee_name(raw), size)


def nullable_summary(valobj, internal_dict):
    raw = _non_synth(valobj)
    if raw.GetChildMemberWithName("HasValue").GetValueAsUnsigned(0) == 0:
        return "null"
    child = raw.GetChildMemberWithName("Value")
    return child.GetValue() or child.GetSummary() or str(child)


def decimal_summary(valobj, internal_dict):
    raw = _non_synth(valobj)
    flags = raw.GetChildMemberWithName("_flags").GetValueAsUnsigned(0)
    hi = raw.GetChildMemberWithName("_hi").GetValueAsUnsigned(0)
    lo = raw.GetChildMemberWithName("_lo").GetValueAsUnsigned(0)
    return format_decimal_parts(flags, hi, lo)


class _IndexedChildrenBase:
    def __init__(self, valobj, internal_dict):
        self.valobj = valobj
        self._count = 0
        self._base = 0
        self._elem_type = None
        self._stride = 0
        self.update()

    def _reset(self):
        self._count = 0
        self._base = 0
        self._elem_type = None
        self._stride = 0

    def num_children(self):
        return self._count

    def has_children(self):
        return self._count > 0

    def get_child_index(self, name):
        if name.startswith("[") and name.endswith("]"):
            try:
                idx = int(name[1:-1])
                return idx if 0 <= idx < self._count else -1
            except ValueError:
                return -1
        return -1

    def get_child_at_index(self, index):
        if index < 0 or index >= self._count or self._elem_type is None or self._base == 0:
            return None
        return self.valobj.CreateValueFromAddress("[%d]" % index, self._base + index * self._stride, self._elem_type)


class ArrayChildrenProvider(_IndexedChildrenBase):
    def update(self):
        self._reset()
        raw = _non_synth(self.valobj)
        if raw.GetValueAsUnsigned(0) == 0:
            return
        obj = raw.Dereference()
        length = int(obj.GetChildMemberWithName("Length").GetValueAsSigned(0))
        data = obj.GetChildMemberWithName("data")
        if length <= 0 or not data.IsValid():
            return
        elem_type = data.GetType().GetArrayElementType()
        base = data.GetLoadAddress()
        stride = elem_type.GetByteSize()
        if not elem_type.IsValid() or not _is_valid_addr(base) or stride <= 0:
            return
        self._count = min(length, MAX_ELEMENTS)
        self._base = base
        self._elem_type = elem_type
        self._stride = stride


class SpanChildrenProvider(_IndexedChildrenBase):
    def update(self):
        self._reset()
        raw = _non_synth(self.valobj)
        length = int(raw.GetChildMemberWithName("_length").GetValueAsSigned(0))
        ptr_member = raw.GetChildMemberWithName("_pointer")
        if length <= 0 or not ptr_member.IsValid():
            return
        base = ptr_member.GetValueAsUnsigned(0)
        elem_type = ptr_member.GetType().GetPointeeType()
        stride = elem_type.GetByteSize()
        if not elem_type.IsValid() or not _is_valid_addr(base) or stride <= 0:
            return
        self._count = min(length, MAX_ELEMENTS)
        self._base = base
        self._elem_type = elem_type
        self._stride = stride


class ListChildrenProvider(_IndexedChildrenBase):
    def update(self):
        self._reset()
        raw = _non_synth(self.valobj)
        if raw.GetValueAsUnsigned(0) == 0:
            return
        obj = raw.Dereference()
        size = int(obj.GetChildMemberWithName("_size").GetValueAsSigned(0))
        items = obj.GetChildMemberWithName("_items")
        if size <= 0 or not items.IsValid() or items.GetValueAsUnsigned(0) == 0:
            return
        arr = items.Dereference()
        arr_len = int(arr.GetChildMemberWithName("Length").GetValueAsSigned(0))
        data = arr.GetChildMemberWithName("data")
        count = min(size, max(arr_len, 0), MAX_ELEMENTS)
        if count <= 0 or not data.IsValid():
            return
        elem_type = data.GetType().GetArrayElementType()
        base = data.GetLoadAddress()
        stride = elem_type.GetByteSize()
        if not elem_type.IsValid() or not _is_valid_addr(base) or stride <= 0:
            return
        self._count = count
        self._base = base
        self._elem_type = elem_type
        self._stride = stride


def __lldb_init_module(debugger, internal_dict):
    category = debugger.GetDefaultCategory()
    module = __name__

    def add_summary(spec, fn_name, is_regex=False):
        summary = lldb.SBTypeSummary.CreateWithFunctionName(module + "." + fn_name)
        category.AddTypeSummary(lldb.SBTypeNameSpecifier(spec, is_regex), summary)

    def add_synthetic(spec, cls_name, is_regex=False):
        synth = lldb.SBTypeSynthetic.CreateWithClassName(module + "." + cls_name)
        category.AddTypeSynthetic(lldb.SBTypeNameSpecifier(spec, is_regex), synth)

    # LLDB uses POSIX extended regexes (no \s or (?:...) non-capturing groups).
    add_summary("System.String *", "string_summary")
    add_summary("string", "string_summary")
    add_summary(r"^.*\[\][ \t]*\*$", "array_summary", is_regex=True)
    add_synthetic(r"^.*\[\][ \t]*\*$", "ArrayChildrenProvider", is_regex=True)
    add_summary(r"^System\.(ReadOnly)?Span<.*>$", "span_summary", is_regex=True)
    add_synthetic(r"^System\.(ReadOnly)?Span<.*>$", "SpanChildrenProvider", is_regex=True)
    add_summary(r"^(CsharpcCoreLib\.Upstream\.)?System\.Collections\.Generic\.List<.*>[ \t]*\*$", "list_summary", is_regex=True)
    add_synthetic(r"^(CsharpcCoreLib\.Upstream\.)?System\.Collections\.Generic\.List<.*>[ \t]*\*$", "ListChildrenProvider", is_regex=True)
    add_summary(r"^(System\.Nullable<.*>|.+\?)$", "nullable_summary", is_regex=True)
    add_summary("System.Decimal", "decimal_summary")
