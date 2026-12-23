# Shared pure-Python helpers for tools/gdb/csharpc.py and tools/lldb/csharpc.py.
import re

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
