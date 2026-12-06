#!/usr/bin/env bash
# Compiler A/B over tools/il-first/bench: b = base compiler ($1), c = this tree's; shard $2/$3. Interleaved runs.
set -u
BASE=$1; SH=$2; N=$3; RUNS=${RUNS:-7}
mkdir -p out/ab
i=0
for f in tools/il-first/bench/*.cs; do
  i=$((i+1)); p=$(basename $f .cs)
  if [ -n "${ONLY:-}" ]; then echo " $ONLY " | grep -q " $p " || continue; else [ $(( (i-1) % N )) -eq $SH ] || continue; fi
  timeout 900 dotnet $BASE/src/Csharpc/bin/Release/net11.0/csharpc.dll $f -o out/ab/$p.b >/dev/null 2>&1 || { echo "$p skip-b"; continue; }
  timeout 900 dotnet src/Csharpc/bin/Release/net11.0/csharpc.dll $f -o out/ab/$p.c >/dev/null 2>&1 || { echo "$p skip-c"; continue; }
  if command -v objdump >/dev/null; then echo "$p text b $(size -A out/ab/$p.b 2>/dev/null | awk '$1==".text"{print $2}') c $(size -A out/ab/$p.c 2>/dev/null | awk '$1==".text"{print $2}') same-text $(cmp -s <(objdump -d --no-show-raw-insn out/ab/$p.b | sed 's/^ *[0-9a-f]*://' | grep -v file) <(objdump -d --no-show-raw-insn out/ab/$p.c | sed 's/^ *[0-9a-f]*://' | grep -v file) && echo yes || echo no)"; fi
  python3 - "$p" "$RUNS" <<'PY'
import subprocess, sys, time, statistics, shutil, os
p, runs = sys.argv[1], int(sys.argv[2])
import shutil as sh
sh.copy(f'out/ab/{p}.b', f'out/ab/{p}.d')
t = {'b': [], 'c': [], 'd': []}; outs = {}
for r in range(runs):
    for v in ('b', 'c', 'd') if r % 2 == 0 else ('d', 'c', 'b'):
        s = time.perf_counter()
        try: o = subprocess.run([f'out/ab/{p}.{v}'], capture_output=True, timeout=120).stdout
        except subprocess.TimeoutExpired: o = b'timeout'
        t[v].append(time.perf_counter() - s); outs.setdefault(v, o)
ins = {}
perf = shutil.which('perf') or next(iter(sorted(__import__('glob').glob('/usr/lib/linux-tools/*/perf'))), None)
if perf:
    for v in 'bc':
        r = subprocess.run([perf, 'stat', '-x,', '-e', 'instructions:u', f'out/ab/{p}.{v}'], capture_output=True, text=True)
        for line in r.stderr.splitlines():
            if 'instructions' in line:
                try: ins[v] = int(line.split(',')[0])
                except ValueError: pass
mb, mc = statistics.median(t['b']), statistics.median(t['c'])
ir = f"{ins['c']/ins['b']:.3f}" if len(ins) == 2 and ins['b'] else '-'
same = 'same' if outs.get('b') == outs.get('c') else 'OUTPUT-DIFFERS'
md = statistics.median(t['d'])
print(f"{p:32s} b {mb*1000:8.1f} c {mc*1000:8.1f} ratio {mc/mb:.3f} min {min(t['c'])/min(t['b']):.3f} | A/A d/b {md/mb:.3f} min {min(t['d'])/min(t['b']):.3f} | {same}", flush=True)
PY
done
