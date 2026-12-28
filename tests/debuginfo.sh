#!/usr/bin/env bash
# Source-level debugging smoke test: compile tests/debuginfo/app.cs and types.cs with -g and drive
# gdb and/or lldb in batch mode — breakpoint by C# file:line, locals/arguments, pretty-printers
# (tools/gdb/csharpc.py, tools/lldb/csharpc.py), fields through `this`, C# names in backtraces
# (also at -O2, through inlined frames), and PDB-backed IL programs. Also runs Python unit tests
# for both pretty-printer modules so formatter logic is checked even where gdb or lldb is absent.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
source "$ROOT/tests/platform.sh"
HAS_GDB=0; command -v gdb > /dev/null && HAS_GDB=1
HAS_LLDB=0; command -v lldb > /dev/null && HAS_LLDB=1
HAS_PYTHON=0; command -v python3 > /dev/null && HAS_PYTHON=1
if [[ $HAS_GDB == 0 && $HAS_LLDB == 0 && $HAS_PYTHON == 0 ]]; then
  echo "SKIP: neither gdb, lldb, nor python3 is installed"
  exit 0
fi
[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -v quiet -nologo > /dev/null || { echo "build failed"; exit 1; }
CSHARPC=("$DOTNET" "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll")
OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT
pass=0; fail=0

check() { # name, output file, expected substring...
  local name="$1" file="$2"; shift 2
  local ok=1
  for want in "$@"; do
    if ! grep -qF -- "$want" "$file"; then echo "FAIL $name: missing '$want'"; ok=0; fi
  done
  if [[ $ok == 1 ]]; then echo "PASS $name"; pass=$((pass + 1)); else fail=$((fail + 1)); sed 's/^/     /' "$file" | head -80; fi
}

run_gdb() { # binary, script → output
  gdb -batch -nx -x "$2" "$1" 2>&1 | grep -v "^\[\|warning: Error disabling\|libthread_db" > "$3"
}

run_lldb() { # binary, script → output
  lldb -b -s "$2" "$1" > "$3" 2>&1
}

if [[ $HAS_PYTHON == 1 ]]; then
  if python3 - "$ROOT" > "$OUT/printers.out" 2>&1 <<'PY'
import importlib.util, os, sys, types

root = sys.argv[1]
def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod

gdb_mod = load("csharpc_gdb", os.path.join(root, "tools", "gdb", "csharpc.py"))
lldb_mod = load("csharpc_lldb", os.path.join(root, "tools", "lldb", "csharpc.py"))

for label, mod in (("gdb", gdb_mod), ("lldb", lldb_mod)):
    assert mod.format_utf16_bytes('a\r\nb\t"c\\'.encode("utf-16-le"), 8) == '"a\\r\\nb\\t\\"c\\\\"', label
    assert mod.format_utf16_bytes(("x" * 4096).encode("utf-16-le"), 4097).endswith('"...'), label
    assert mod.format_decimal_parts(0, 0, 0) == "0", label
    assert mod.format_decimal_parts(131072, 0, 12345) == "123.45", label
    assert mod.format_decimal_parts(0x80020000, 0, 5) == "-0.05", label
    assert mod.format_decimal_parts(0, 1, 0) == "18446744073709551616", label
    assert mod.is_list_name("System.Collections.Generic.List<int>"), label
    assert mod.is_list_name("CsharpcCoreLib.Upstream.System.Collections.Generic.List<int>"), label
    assert not mod.is_list_name("System.String"), label
    assert mod.is_span_name("System.Span<int>"), label
    assert mod.is_span_name("System.ReadOnlySpan<char>"), label
    assert mod.is_char_span_name("System.ReadOnlySpan<char>"), label
    assert mod.is_nullable_name("int?"), label
    assert mod.is_nullable_name("System.Nullable<int>"), label
    assert not mod.is_nullable_name("int"), label

class FakeErr:
    def Success(self): return True
lldb_mod.lldb = types.SimpleNamespace(SBError=FakeErr, LLDB_INVALID_ADDRESS=0xFFFFFFFFFFFFFFFF)
class FakeProc:
    def __init__(self, mem): self.mem = mem
    def ReadMemory(self, addr, size, err): return self.mem[addr][:size]
class FakeType:
    def __init__(self, name="", byte_size=0, elem=None):
        self._name, self._byte_size, self._elem = name, byte_size, elem
    def IsValid(self): return True
    def IsPointerType(self): return self._name.endswith(" *")
    def GetPointeeType(self): return FakeType(self._name[:-2].rstrip(), self._byte_size, self._elem) if self._elem is None else self._elem
    def GetArrayElementType(self): return self._elem
    def GetByteSize(self): return self._byte_size
    def GetName(self): return self._name

class FakeVal:
    def __init__(self, name="", val=0, s=None, children=None, load_addr=0, proc=None, ftype=None):
        self._name, self._val, self._s, self._children, self._addr, self._proc = name, val, s, children or {}, load_addr, proc
        self._type = ftype or FakeType(name)
        self.created = []
    def IsValid(self): return True
    def GetNonSyntheticValue(self): return self
    def GetType(self): return self._type
    def GetValueAsUnsigned(self, d=0): return self._val
    def GetValueAsSigned(self, d=0): return self._val
    def GetValue(self): return self._s
    def GetSummary(self): return None
    def GetLoadAddress(self): return self._addr
    def GetProcess(self): return self._proc
    def Dereference(self): return self._children["*"]
    def GetChildMemberWithName(self, k): return self._children[k]
    def CreateValueFromAddress(self, name, addr, etype):
        entry = (name, addr, etype.GetName())
        self.created.append(entry)
        return entry

utf16 = "hello".encode("utf-16-le")
proc = FakeProc({100: utf16})
int_t = FakeType("int", byte_size=4)
int_arr_t = FakeType("int[]", elem=int_t)
str_val = FakeVal("System.String *", val=1, children={"*": FakeVal(children={"Length": FakeVal(val=5), "chars": FakeVal(load_addr=100)})}, proc=proc)
assert lldb_mod.string_summary(str_val, {}) == '"hello"'
assert lldb_mod.string_summary(FakeVal("System.String *", val=0), {}) == "null"
arr_val = FakeVal("int[] *", val=1, children={"*": FakeVal(children={"Length": FakeVal(val=3), "data": FakeVal(load_addr=200, ftype=int_arr_t)})})
assert lldb_mod.array_summary(arr_val, {}) == "int[], Length = 3"
arr_prov = lldb_mod.ArrayChildrenProvider(arr_val, {})
assert arr_prov.num_children() == 3 and arr_prov.has_children()
assert arr_prov.get_child_index("[2]") == 2 and arr_prov.get_child_index("[3]") == -1
assert arr_prov.get_child_at_index(1) == ("[1]", 204, "int")
int_ptr_t = FakeType("int *", elem=int_t)
int_span_val = FakeVal("System.Span<int>", children={"_length": FakeVal(val=3), "_pointer": FakeVal(val=300, ftype=int_ptr_t)})
span_prov = lldb_mod.SpanChildrenProvider(int_span_val, {})
assert span_prov.num_children() == 3 and span_prov.get_child_at_index(2) == ("[2]", 308, "int")
span_val = FakeVal("System.ReadOnlySpan<char>", children={"_length": FakeVal(val=5), "_pointer": FakeVal(val=100)}, proc=proc)
assert lldb_mod.span_summary(span_val, {}) == 'System.ReadOnlySpan<char>, Length = 5 "hello"'
list_val = FakeVal("CsharpcCoreLib.Upstream.System.Collections.Generic.List<int> *", val=1, children={"*": FakeVal(children={"_size": FakeVal(val=2), "_items": arr_val})})
assert lldb_mod.list_summary(list_val, {}) == "CsharpcCoreLib.Upstream.System.Collections.Generic.List<int>, Count = 2"
list_prov = lldb_mod.ListChildrenProvider(list_val, {})
assert list_prov.num_children() == 2 and list_prov.get_child_at_index(1) == ("[1]", 204, "int")
assert lldb_mod.nullable_summary(FakeVal("int?", children={"HasValue": FakeVal(val=0)}), {}) == "null"
assert lldb_mod.nullable_summary(FakeVal("int?", children={"HasValue": FakeVal(val=1), "Value": FakeVal(s="42")}), {}) == "42"
dec_val = FakeVal("System.Decimal", children={"_flags": FakeVal(val=131072), "_hi": FakeVal(val=0), "_lo": FakeVal(val=12345)})
assert lldb_mod.decimal_summary(dec_val, {}) == "123.45"
bad_addr = 0xFFFFFFFFFFFFFFFF
bad_str = FakeVal("System.String *", val=1, children={"*": FakeVal(children={"Length": FakeVal(val=5), "chars": FakeVal(load_addr=bad_addr)})}, proc=proc)
assert lldb_mod.string_summary(bad_str, {}) == "<unreadable>"
bad_arr = FakeVal("int[] *", val=1, children={"*": FakeVal(children={"Length": FakeVal(val=3), "data": FakeVal(load_addr=bad_addr, ftype=int_arr_t)})})
assert lldb_mod.ArrayChildrenProvider(bad_arr, {}).num_children() == 0
bad_span = FakeVal("System.Span<int>", children={"_length": FakeVal(val=3), "_pointer": FakeVal(val=bad_addr, ftype=int_ptr_t)})
assert lldb_mod.SpanChildrenProvider(bad_span, {}).num_children() == 0
bad_list = FakeVal("System.Collections.Generic.List<int> *", val=1, children={"*": FakeVal(children={"_size": FakeVal(val=2), "_items": bad_arr})})
assert lldb_mod.ListChildrenProvider(bad_list, {}).num_children() == 0
print("printers ok")
PY
  then
    check "GDB and LLDB pretty-printer unit tests" "$OUT/printers.out" "printers ok"
  else
    echo "FAIL GDB and LLDB pretty-printer unit tests"; sed 's/^/     /' "$OUT/printers.out"; fail=$((fail + 1))
  fi
fi

if [[ $HAS_GDB == 0 && $HAS_LLDB == 0 ]]; then
  echo "SKIP: neither gdb nor lldb is installed"
  echo
  echo "$pass passed, $fail failed"
  [[ $fail == 0 ]]
  exit $?
fi

APP="$ROOT/tests/debuginfo/app.cs"
TYPES="$ROOT/tests/debuginfo/types.cs"
"${CSHARPC[@]}" -g -O0 "$APP" -o "$OUT/app0" || { echo "FAIL compile -O0 -g"; exit 1; }
"${CSHARPC[@]}" -g -O2 "$APP" -o "$OUT/app2" || { echo "FAIL compile -O2 -g"; exit 1; }
"${CSHARPC[@]}" -g -O0 "$TYPES" -o "$OUT/types0" || { echo "FAIL compile types.cs -O0 -g"; exit 1; }

if [[ $HAS_GDB == 1 ]]; then
  cat > "$OUT/locals.gdb" <<GDB
set pagination off
source $ROOT/tools/gdb/csharpc.py
break app.cs:10
run
bt
print n
up
info locals
print shape->Radius
delete
break app.cs:6
continue
print label
print total
GDB
  run_gdb "$OUT/app0" "$OUT/locals.gdb" "$OUT/locals.out"
  check "-O0 breakpoint, args, backtrace" "$OUT/locals.out" \
    "Breakpoint 1, Program.<Main>\$.Fib(int) (n=6) at app.cs:10" \
    "in Program.<Main>\$(string [] *)" "\$1 = 6" "i = 1" "total = 0" "\$2 = 2.5"
  check "-O0 strings via pretty-printer" "$OUT/locals.out" '= "fib total"' '= 42'

  cat > "$OUT/this.gdb" <<GDB
set pagination off
break app.cs:17
run
print *this
print this->Radius
next
GDB
  run_gdb "$OUT/app0" "$OUT/this.gdb" "$OUT/this.out"
  check "-O0 instance method and this" "$OUT/this.out" "Circle.Area(void) (this=0x" "Radius = 2.5}" "= 2.5"

  cat > "$OUT/opt.gdb" <<GDB
set pagination off
break app.cs:11
run
bt
GDB
  run_gdb "$OUT/app2" "$OUT/opt.gdb" "$OUT/opt.out"
  check "-O2 line table and inlined frames" "$OUT/opt.out" "Program.<Main>\$.Fib(int) (n=6) at app.cs:11" "Program.<Main>\$ (args=" "app.cs:4"

  cat > "$OUT/types.gdb" <<GDB
set pagination off
source $ROOT/tools/gdb/csharpc.py
break types.cs:25
run
print color
print span
print chars
print maybeNull
print maybeVal
print pair
print price
print list
print /r price
print /r *list
print captured
print *__env
print 'TypesDemo.Counter'
delete
break types.cs:22
run
print captured
print delta
print *__env
GDB
  run_gdb "$OUT/types0" "$OUT/types.gdb" "$OUT/types.out"
  check "-O0 enum, span, nullable, tuple, decimal, list, static field, closure" "$OUT/types.out" \
    "= Green" "System.Span<int>, Length = 3" 'System.ReadOnlySpan<char>, Length = 5 "hello"' \
    "= null" "= 42" '{X = 7, Label = "seven"}' "= 123.45" "List<int>, Count = 3" \
    "{_flags = 131072, _hi = 0, _lo = 12345}" "_size = 3" \
    "= 55" "= 155" "delta=1" "captured = 55"
  cat > "$OUT/lambda.gdb" <<GDB
set pagination off
break types.cs:22
run
print captured
GDB
  run_gdb "$OUT/types0" "$OUT/lambda.gdb" "$OUT/lambda.out"
  check "-O0 lambda captured variable" "$OUT/lambda.out" "\$1 = 55"

  # The program as IL (csharpc app.dll -g): sequence points, parameters and locals from the assemblies' PDBs.
  ILDIR="$OUT/il"
  mkdir -p "$ILDIR"
  cp -r "$ROOT/tests/debuginfo/il/DebugLib" "$ROOT/tests/debuginfo/il/DebugApp" "$ILDIR/"
  if "$DOTNET" build "$ILDIR/DebugApp/DebugApp.csproj" -c Debug -o "$ILDIR/out" -v quiet -nologo > "$OUT/il-build.log" 2>&1 \
     && "${CSHARPC[@]}" -g -O0 "$ILDIR/out/DebugApp.dll" -o "$ILDIR/app0" > "$OUT/il-compile.log" 2>&1 \
     && "${CSHARPC[@]}" -g -O2 "$ILDIR/out/DebugApp.dll" -o "$ILDIR/app2" >> "$OUT/il-compile.log" 2>&1; then
    run_expect_zero_raw "$OUT/il-run.out" "$ILDIR/app0" || true
    check "IL -O0 -g binary runs" "$OUT/il-run.out" "sum=21"

    cat > "$OUT/il-locals.gdb" <<GDB
set pagination off
source $ROOT/tools/gdb/csharpc.py
break Counter.cs:10
run
bt
print i
print times
print *this
up
info locals
print name
print total
GDB
    run_gdb "$ILDIR/app0" "$OUT/il-locals.gdb" "$OUT/il-locals.out"
    check "IL -O0 line breakpoint in an embedded-PDB library, parameters, locals, this" "$OUT/il-locals.out" \
      "Breakpoint 1, DebugLib.Counter.Add(int) (this=0x" "times=3" "Counter.cs:10" \
      "DebugLib.Counter.Describe(" "Counter.cs:16" "Program.cs:9" "Program.cs:4" "\$1 = 0" "\$2 = 3" "step = 7"
    check "IL -O0 strings via pretty-printer" "$OUT/il-locals.out" '= "sum"'

    cat > "$OUT/il-main.gdb" <<GDB
set pagination off
break Program.cs:4
run
info locals
next
next
GDB
    run_gdb "$ILDIR/app0" "$OUT/il-main.gdb" "$OUT/il-main.out"
    check "IL -O0 program lines and top-level locals (portable PDB beside the assembly)" "$OUT/il-main.out" \
      "Program.cs:4" "counter = 0x" "sum=21"

    cat > "$OUT/il-opt.gdb" <<GDB
set pagination off
break Counter.cs:17
run
bt
GDB
    run_gdb "$ILDIR/app2" "$OUT/il-opt.gdb" "$OUT/il-opt.out"
    check "IL -O2 line table and inlined frames" "$OUT/il-opt.out" "DebugLib.Counter.Describe" "Counter.cs:17" "Program.cs:9" "Program.cs:4"

    # An assembly without a PDB still compiles with -g (no lines for it, no crash).
    rm -f "$ILDIR/out/DebugApp.pdb"
    if "${CSHARPC[@]}" -g -O0 "$ILDIR/out/DebugApp.dll" -o "$ILDIR/nopdb" > "$OUT/il-nopdb.log" 2>&1; then
      run_expect_zero_raw "$OUT/il-nopdb.out" "$ILDIR/nopdb" || true
      check "IL -g without the program's PDB" "$OUT/il-nopdb.out" "sum=21"
    else echo "FAIL IL -g without a PDB: compile"; sed 's/^/     /' "$OUT/il-nopdb.log" | head; fail=$((fail + 1)); fi
  else
    echo "FAIL IL -g: build or compile"; sed 's/^/     /' "$OUT/il-build.log" "$OUT/il-compile.log" 2>/dev/null | head -30; fail=$((fail + 1))
  fi
fi

if [[ $HAS_LLDB == 1 ]]; then
  cat > "$OUT/lldb-app.lldb" <<LLDB
command script import $ROOT/tools/lldb/csharpc.py
breakpoint set --file app.cs --line 6
run
thread backtrace
frame variable label
frame variable total
quit
LLDB
  run_lldb "$OUT/app0" "$OUT/lldb-app.lldb" "$OUT/lldb-app.out"
  check "lldb -O0 breakpoint, backtrace, string" "$OUT/lldb-app.out" \
    "app.cs:6" '"fib total"' "total = 42"

  cat > "$OUT/lldb-types.lldb" <<LLDB
command script import $ROOT/tools/lldb/csharpc.py
breakpoint set --file types.cs --line 25
run
frame variable color
frame variable raw
frame variable span
frame variable chars
frame variable maybeNull
frame variable maybeVal
frame variable pair
frame variable price
frame variable list
frame variable captured
target variable -r '^TypesDemo\.Counter$'
quit
LLDB
  run_lldb "$OUT/types0" "$OUT/lldb-types.lldb" "$OUT/lldb-types.out"
  check "lldb -O0 pretty-printers and DWARF types" "$OUT/lldb-types.out" \
    "Green" "int[], Length = 3" "System.Span<int>, Length = 3" \
    'System.ReadOnlySpan<char>, Length = 5 "hello"' \
    "maybeNull = null" "maybeVal = 42" "X = 7" '"seven"' "123.45" \
    "List<int>, Count = 3" "[0] = 1" "[0] = 10" "captured = 55" "155"
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
