# gdb pretty-printers for programs compiled by csharpc -g.
#   (gdb) source tools/gdb/csharpc.py
# or add `add-auto-load-safe-path` + `source` to ~/.gdbinit.
#
# csharpc describes runtime objects as pointers to structs mirroring csrt's layout
# (docs/13-debugging.md): System.String { __mt, Length, chars[] }, T[] { __mt, Length, data[] },
# List<T> { __mt, _items, _size, _version }, Span<T>/ReadOnlySpan<T> { _pointer, _length },
# Nullable<T> { HasValue, Value }, and System.Decimal { _flags, _hi, _lo }.
import re

try:
    import gdb
except ImportError:
    gdb = None

MAX_ELEMENTS = 64
MAX_STRING_CHARS = 4096

_LIST_RE = re.compile(r"^(?:CsharpcCoreLib\.Upstream\.)?System\.Collections\.Generic\.List<.*>$")
_SPAN_RE = re.compile(r"^System\.(?:ReadOnly)?Span<.*>$")
_NULLABLE_RE = re.compile(r"^(?:System\.Nullable<.*>|.+\?)$")


def is_list_name(name):
    return bool(name and _LIST_RE.match(name))


def is_span_name(name):
    return bool(name and _SPAN_RE.match(name))


def is_char_span_name(name):
    return name in ("System.Span<char>", "System.ReadOnlySpan<char>")


def is_nullable_name(name):
    return bool(name and _NULLABLE_RE.match(name))


def format_utf16_bytes(data, total_length=None):
    text = data.decode("utf-16-le", errors="replace")
    escaped = (
        text.replace("\\", "\\\\")
        .replace('"', '\\"')
        .replace("\r", "\\r")
        .replace("\n", "\\n")
        .replace("\t", "\\t")
    )
    suffix = "..." if total_length is not None and total_length > MAX_STRING_CHARS else ""
    return '"' + escaped + '"' + suffix


def format_decimal_parts(flags, hi, lo):
    flags = int(flags) & 0xFFFFFFFF
    hi = int(hi) & 0xFFFFFFFF
    lo = int(lo) & 0xFFFFFFFFFFFFFFFF
    neg = (flags & 0x80000000) != 0
    scale = (flags >> 16) & 0xFF
    digits = str((hi << 64) | lo)
    if scale > 0:
        if len(digits) <= scale:
            digits = "0." + ("0" * (scale - len(digits))) + digits
        else:
            digits = digits[:-scale] + "." + digits[-scale:]
    return ("-" if neg else "") + digits


def _struct_of(value):
    t = value.type.strip_typedefs()
    if t.code != gdb.TYPE_CODE_PTR:
        return None
    target = t.target().strip_typedefs()
    return target if target.code == gdb.TYPE_CODE_STRUCT else None


def _utf16(ptr, length):
    data = bytes(gdb.selected_inferior().read_memory(ptr, 2 * length))
    return format_utf16_bytes(data, length)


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
