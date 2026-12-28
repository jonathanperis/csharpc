#!/usr/bin/env bash
# The samples that exercise the framework's CoreLib IL, compiled from slices of it (issue #191 part B, tools/il-first/slicer).
#
#   tests/slicer.sh [-O0|-O2] [sample-name-filter ...]
#
# Exercises the standalone CoreLib slicer (tools/il-first/slicer) and CSHARPC_UPSTREAM_MAP override path:
# 1. Slices System.Number out of the shared framework's System.Private.CoreLib into a standalone slice assembly
#    (System.Number, along with List, Dictionary, HashSet and StringBuilder, is now shipped by default via
#    src/Csharpc/upstream-types/; slicing it standalone still tests the slicer CLI and CSHARPC_UPSTREAM_MAP
#    override path, including internal primitive interfaces such as IUtfChar<T> and
#    IBinaryIntegerParseAndFormatInfo<T>, issue #221).
# 2. Slices System.MemoryExtensions standalone (the full type is not shipped by default; only selected host:
#    members are in upstream-types/) and runs 1301_span_search_vector_paths.
# 3. Synthesizes an IL library calling internal RuntimeTypeHandle.CreateInstanceForAnotherGenericParameter
#    (issue #224) and tests both the working and rejected dynamic-typeof paths.
# Needs the Mono.Cecil of the ILLink tasks package the SDK restores (see slice.sh). Not part of the merge gate.
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ -d "$HOME/.dotnet11" ]]; then
  dotnet_major="$(dotnet --version 2>/dev/null | cut -d. -f1 || true)"
  if [[ ! "$dotnet_major" =~ ^[0-9]+$ ]] || (( dotnet_major < 11 )); then
    export PATH="$HOME/.dotnet11:$PATH"
  fi
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
OPT="-O2"
if [[ "${1:-}" == -O* ]]; then OPT="$1"; shift; fi
SAMPLES=("$@")
[[ ${#SAMPLES[@]} -eq 0 ]] && SAMPLES=(161_stringbuilder 201_integer_append_edges 250_stringbuilder_interpolation 101_dictionary 102_collections 843_dictionary_nongeneric_idictionary 1298_default_comparer_calls)
CSC="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
[[ -f "$CSC" ]] || dotnet build "$ROOT/src/Csharpc" -c Release -m:1 > /dev/null || exit 1
WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT

"$ROOT/tools/il-first/slicer/slice.sh" "$WORK/slice.dll" System.Number > "$WORK/slice.log" 2>&1 \
  || { cat "$WORK/slice.log"; echo "FAIL: slicing"; exit 1; }
export CSHARPC_UPSTREAM_MAP="$WORK/slice.map"

pass=0; fail=0
for name in "${SAMPLES[@]}"; do
  src="$ROOT/tests/samples/$name.cs"
  [[ -f "$src" ]] || { echo "FAIL $name: no such sample"; fail=$((fail + 1)); continue; }
  if ! dotnet "$CSC" "$OPT" -r "$WORK/slice.dll" "$src" -o "$WORK/$name" > "$WORK/$name.log" 2>&1; then
    echo "FAIL $name: does not compile from the slice"; head -3 "$WORK/$name.log" | cut -c1-300 | sed 's/^/     /'; fail=$((fail + 1)); continue
  fi
  input=/dev/null; [[ -f "$ROOT/tests/samples/$name.stdin" ]] && input="$ROOT/tests/samples/$name.stdin"
  timeout 60 "$WORK/$name" < "$input" > "$WORK/$name.out" 2> /dev/null; code=$?  # (a hang fails in a minute instead of burning a core)
  expected=0; [[ -f "$ROOT/tests/samples/$name.exitcode" ]] && expected=$(cat "$ROOT/tests/samples/$name.exitcode")
  if cmp -s "$WORK/$name.out" "$ROOT/tests/samples/$name.expected" && [[ $code == "$expected" ]]; then
    echo "PASS $name [$OPT, slice]"; pass=$((pass + 1))
  else
    echo "FAIL $name: output differs (exit $code, expected $expected)"; diff "$WORK/$name.out" "$ROOT/tests/samples/$name.expected" | head -5 | sed 's/^/     /'; fail=$((fail + 1))
  fi
done
# MemoryExtensions from the framework's IL, on its own (issue #252): its searches (IndexOf, LastIndexOf, Contains, IndexOfAny, SequenceEqual)
# run on Vector128 where the target has it, and must give the recorded answers of the scalar reference. Alone because its wider surface
# (SearchValues, Ascii, Vector256 paths) is not served yet when Guid/StringBuilder code reaches it too.
if "$ROOT/tools/il-first/slicer/slice.sh" "$WORK/memory.dll" System.MemoryExtensions > "$WORK/memory.log" 2>&1 \
   && CSHARPC_UPSTREAM_MAP="$WORK/memory.map" dotnet "$CSC" "$OPT" -r "$WORK/memory.dll" "$ROOT/tests/samples/1301_span_search_vector_paths.cs" -o "$WORK/s1301" > "$WORK/s1301.log" 2>&1 \
   && timeout 120 "$WORK/s1301" > "$WORK/s1301.out" 2> /dev/null && cmp -s "$WORK/s1301.out" "$ROOT/tests/samples/1301_span_search_vector_paths.expected"; then
  echo "PASS 1301_span_search_vector_paths [$OPT, MemoryExtensions slice]"; pass=$((pass + 1))
else
  echo "FAIL 1301_span_search_vector_paths from the MemoryExtensions slice"; head -3 "$WORK/memory.log" "$WORK/s1301.log" 2> /dev/null | cut -c1-300 | sed 's/^/     /'; fail=$((fail + 1))
fi
# RuntimeTypeHandle.CreateInstanceForAnotherGenericParameter (issue #224). The member is internal to CoreLib and the framework's own callers
# are behind feature switches csharpc folds (ArraySortHelper<T>) or need reflection it has not got (ComparerHelpers), so the IL library
# that calls it is written with Cecil (tools/il-first/slicer/Synth.cs). create_instance.expected was recorded on real .NET from the
# same program against a C# Synth that makes the instances with Activator and MakeGenericType.
SLICER_BIN="${SLICER_BIN:-${XDG_CACHE_HOME:-$HOME/.cache}/csharpc/slicer}"
if dotnet "$SLICER_BIN/Slicer.dll" synth-create-instance "$WORK/synth.dll" > "$WORK/synth.log" 2>&1 \
   && env -u CSHARPC_UPSTREAM_MAP dotnet "$CSC" "$OPT" -r "$WORK/synth.dll" "$ROOT/tests/slicer/create_instance.cs" -o "$WORK/create_instance" > "$WORK/create_instance.log" 2>&1 \
   && timeout 60 "$WORK/create_instance" > "$WORK/create_instance.out" 2> /dev/null && cmp -s "$WORK/create_instance.out" "$ROOT/tests/slicer/create_instance.expected"; then
  echo "PASS create_instance [$OPT, IL library]"; pass=$((pass + 1))
else
  echo "FAIL create_instance"; head -3 "$WORK/synth.log" "$WORK/create_instance.log" 2> /dev/null | cut -c1-300 | sed 's/^/     /'
  [[ -f "$WORK/create_instance.out" ]] && diff "$WORK/create_instance.out" "$ROOT/tests/slicer/create_instance.expected" | head -5 | sed 's/^/     /'
  fail=$((fail + 1))
fi
# Arguments that are not typeof constants stay an explicit diagnostic.
echo 'System.Console.WriteLine(Synth.Dynamic(typeof(int)));' > "$WORK/dynamic.cs"
if env -u CSHARPC_UPSTREAM_MAP dotnet "$CSC" "$OPT" -r "$WORK/synth.dll" "$WORK/dynamic.cs" -o "$WORK/dynamic" > "$WORK/dynamic.log" 2>&1 || ! grep -q "not a typeof constant" "$WORK/dynamic.log"; then
  echo "FAIL create_instance_dynamic: expected the explicit diagnostic"; head -3 "$WORK/dynamic.log" | cut -c1-300 | sed 's/^/     /'; fail=$((fail + 1))
else
  echo "PASS create_instance_dynamic [$OPT, explicit diagnostic]"; pass=$((pass + 1))
fi
# Metadata invariants on the shipped 64-bit and 32-bit slices and the standalone slices:
# 0 missing FieldMarshal rows, 0 CoreCLR MethodTable leaks, 0 invalid same-module MemberRefs,
# rewritten typeof(...) in [DynamicDependency] / state-machine attributes, [StackTraceHidden] on hosted members,
# and deterministic COFF timestamps.
for slice_check in \
    "$ROOT/src/Csharpc/bin/Release/net11.0/CsharpcUpstream.dll|--full-slice|shipped64" \
    "$ROOT/src/Csharpc/bin/Release/net11.0/upstream32/CsharpcUpstream.dll|--full-slice|shipped32" \
    "$WORK/slice.dll||standalone-number" \
    "$WORK/memory.dll||standalone-memory"; do
  IFS='|' read -r dll flag label <<< "$slice_check"
  [[ -f "$dll" ]] || { echo "FAIL verify_$label: missing $dll"; fail=$((fail + 1)); continue; }
  if dotnet "$SLICER_BIN/Slicer.dll" verify "$dll" ${flag:+$flag} > "$WORK/verify_$label.log" 2>&1; then
    echo "PASS verify_$label [metadata invariants]"; pass=$((pass + 1))
  else
    echo "FAIL verify_$label: metadata invariant violation"; cat "$WORK/verify_$label.log" | sed 's/^/     /'; fail=$((fail + 1))
  fi
done
# 2-run byte-identical determinism: slicing the same roots twice produces identical DLL and .map bytes.
if "$ROOT/tools/il-first/slicer/slice.sh" "$WORK/slice2.dll" System.Number > "$WORK/slice2.log" 2>&1 \
   && cmp -s "$WORK/slice.dll" "$WORK/slice2.dll" \
   && cmp -s "$WORK/slice.map" "$WORK/slice2.map"; then
  echo "PASS determinism [byte-identical 2-run slice]"; pass=$((pass + 1))
else
  echo "FAIL determinism: two consecutive slice runs differed"; head -3 "$WORK/slice2.log" 2> /dev/null | cut -c1-300 | sed 's/^/     /'; fail=$((fail + 1))
fi
echo; echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]
