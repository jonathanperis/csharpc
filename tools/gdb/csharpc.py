# gdb pretty-printers for programs compiled by csharpc -g.
#   (gdb) source tools/gdb/csharpc.py
# or add `add-auto-load-safe-path` + `source` to ~/.gdbinit.
#
# csharpc describes runtime objects as pointers to structs mirroring csrt's layout
# (docs/13-debugging.md): System.String { __mt, Length, chars[] }, T[] { __mt, Length, data[] },
# List<T> { __mt, _items, _size, _version }, Span<T>/ReadOnlySpan<T> { _pointer, _length },
# Nullable<T> { HasValue, Value }, and System.Decimal { _flags, _hi, _lo }.
import importlib.util
import os

try:
    import gdb
except ImportError:
    gdb = None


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


def _struct_of(value):
    t = value.type.strip_typedefs()
    if t.code != gdb.TYPE_CODE_PTR:
        return None
    target = t.target().strip_typedefs()
    return target if target.code == gdb.TYPE_CODE_STRUCT else None


class StringPrinter:
    def __init__(self, value):
        self.value = value

    def to_string(self):
        if int(self.value) == 0:
            return "null"
        obj = self.value.dereference()
        length = int(obj["Length"])
        if length <= 0:
            return '""'
        chars = obj["chars"].address.cast(gdb.lookup_type("char").pointer())
        data = bytes(gdb.selected_inferior().read_memory(int(chars), 2 * min(length, MAX_STRING_CHARS)))
        return format_utf16_bytes(data, length)

    def display_hint(self):
        return None


class ArrayPrinter:
    def __init__(self, value):
        self.value = value

    def to_string(self):
        if int(self.value) == 0:
            return "null"
        length = int(self.value.dereference()["Length"])
        return "%s, Length = %d" % (self.value.type.strip_typedefs().target().name, length)

    def children(self):
        if int(self.value) == 0:
            return
        obj = self.value.dereference()
        length = int(obj["Length"])
        element = obj["data"].type.strip_typedefs().target()
        base = obj["data"].address.cast(element.pointer())
        for i in range(min(max(length, 0), MAX_ELEMENTS)):
            yield "[%d]" % i, (base + i).dereference()

    def display_hint(self):
        return "array"


class SpanPrinter:
    def __init__(self, value, name):
        self.value = value
        self.name = name

    def to_string(self):
        length = int(self.value["_length"])
        if is_char_span_name(self.name):
            if length <= 0:
                return '%s, Length = 0 ""' % self.name
            ptr = int(self.value["_pointer"])
            if ptr != 0:
                data = bytes(gdb.selected_inferior().read_memory(ptr, 2 * min(length, MAX_STRING_CHARS)))
                return "%s, Length = %d %s" % (self.name, length, format_utf16_bytes(data, length))
        return "%s, Length = %d" % (self.name, length)

    def children(self):
        length = int(self.value["_length"])
        ptr = self.value["_pointer"]
        if length <= 0 or int(ptr) == 0:
            return
        for i in range(min(length, MAX_ELEMENTS)):
            yield "[%d]" % i, (ptr + i).dereference()

    def display_hint(self):
        return "array"


class ListPrinter:
    def __init__(self, value, name):
        self.value = value
        self.name = name

    def to_string(self):
        if int(self.value) == 0:
            return "null"
        size = int(self.value.dereference()["_size"])
        return "%s, Count = %d" % (self.name, size)

    def children(self):
        if int(self.value) == 0:
            return
        obj = self.value.dereference()
        size = int(obj["_size"])
        items = obj["_items"]
        if size <= 0 or int(items) == 0:
            return
        arr = items.dereference()
        arr_len = int(arr["Length"])
        element = arr["data"].type.strip_typedefs().target()
        base = arr["data"].address.cast(element.pointer())
        for i in range(min(size, max(arr_len, 0), MAX_ELEMENTS)):
            yield "[%d]" % i, (base + i).dereference()

    def display_hint(self):
        return "array"


class NullablePrinter:
    def __init__(self, value):
        self.value = value

    def to_string(self):
        if not int(self.value["HasValue"]):
            return "null"
        return str(self.value["Value"])


class DecimalPrinter:
    def __init__(self, value):
        self.value = value

    def to_string(self):
        return format_decimal_parts(self.value["_flags"], self.value["_hi"], self.value["_lo"])


def lookup(value):
    target = _struct_of(value)
    if target is not None and target.name is not None:
        if target.name == "System.String":
            return StringPrinter(value)
        if target.name.endswith("[]"):
            return ArrayPrinter(value)
        if is_list_name(target.name):
            return ListPrinter(value, target.name)
        return None
    t = value.type.strip_typedefs()
    if t.code == gdb.TYPE_CODE_STRUCT and t.name is not None:
        if is_span_name(t.name):
            return SpanPrinter(value, t.name)
        if is_nullable_name(t.name):
            return NullablePrinter(value)
        if t.name == "System.Decimal":
            return DecimalPrinter(value)
    return None


if gdb is not None:
    gdb.pretty_printers.append(lookup)
