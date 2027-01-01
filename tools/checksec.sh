#!/usr/bin/env bash
# checksec-style report for ELF executables, using readelf, objdump, and python3.
#
#   tools/checksec.sh ./app [./other ...]            one row per binary (Markdown table)
#   tools/checksec.sh --check ./app [./other ...]    exit 1 unless each has csharpc's default hardening
#                                                    (PIE, full RELRO, NX stack, canary, FORTIFY, no RPATH,
#                                                    separate code) and a segment layout that loads with any
#                                                    page size the architecture allows (tests/size.sh runs this)
#   tools/checksec.sh --check-max ./app [./other ...]  same as --check plus CFI (x86-64 CET IBT+SHSTK or
#                                                    AArch64 BTI+PAC) in .note.gnu.property
#
# Columns: PIE, RELRO (partial/full), NX stack, stack canary (reachable stack-guard check calling
# imported __stack_chk_fail), FORTIFY (reachable call to imported *_chk function), CFI (IBT/SHSTK
# or BTI/PAC in .note.gnu.property), RPATH/RUNPATH, separate code (no 4 KiB file page holds both code
# and anything else: ELF headers, constants, data), and the largest page size the PT_LOAD layout is valid for.
set -uo pipefail

# "<offset> <vaddr> <filesz> <memsz> <flags> <align>" per PT_LOAD, in decimal (flags without spaces,
# e.g. "RE"). POSIX awk: no strtonum.
loads() {
  awk 'function hex(s,   v, i) { s = tolower(s); sub(/^0x/, "", s); v = 0
                                 for (i = 1; i <= length(s); i++) v = v * 16 + index("0123456789abcdef", substr(s, i, 1)) - 1
                                 return v }
       $1 == "LOAD" { f = ""; for (i = 7; i < NF; i++) f = f $i
                      printf "%.0f %.0f %.0f %.0f %s %.0f\n", hex($2), hex($3), hex($5), hex($6), f, hex($NF) }' <<<"$1"
}

# Separate code at 4 KiB granularity: the file pages of executable segments overlap neither the
# file pages of other segments nor the ELF and program headers.
separate_code() {
  local seg="$1" hdr_end="$2"
  loads "$seg" | awk -v hdr_end="$hdr_end" '
    { off = $1; size = $3; if (size == 0) next
      n++; lo[n] = int(off / 4096); hi[n] = int((off + size + 4095) / 4096); x[n] = ($5 ~ /E/) }
    END {
      for (i = 1; i <= n; i++) if (x[i]) {
        if (lo[i] < int((hdr_end + 4095) / 4096)) { print "no"; exit }
        for (j = 1; j <= n; j++) if (!x[j] && lo[j] < hi[i] && lo[i] < hi[j]) { print "no"; exit }
      }
      print "yes" }'
}

# Largest page size P (4, 16 or 64 KiB) the kernel and ld.so can map the PT_LOADs with: p_align >= P,
# p_offset congruent to p_vaddr modulo p_align, and no two segments sharing a P-sized page of memory.
max_page() {
  loads "$1" | awk '
    { n++; off[n] = $1; va[n] = $2; mem[n] = $4; al[n] = $6 }
    END {
      best = 0
      for (p = 4096; p <= 65536; p *= 4) {
        ok = 1
        for (i = 1; i <= n; i++) {
          if (al[i] < p || (va[i] - off[i]) % al[i] != 0) ok = 0
          for (j = i + 1; j <= n; j++) {
            if (mem[i] == 0 || mem[j] == 0) continue
            if (int((va[i] + mem[i] - 1) / p) >= int(va[j] / p) && int((va[j] + mem[j] - 1) / p) >= int(va[i] / p)) ok = 0
          }
        }
        if (ok) best = p
      }
      print best ? best / 1024 "K" : "invalid" }'
}

check() {
  local f="$1" pie relro nx canary fortify cet rpath sepcode page
  local hdr dyn seg notes hdr_end
  hdr=$(readelf -h "$f" 2>/dev/null) || { echo "| $f | not an ELF file |"; return 1; }
  dyn=$(readelf -d "$f" 2>/dev/null)
  seg=$(readelf -lW "$f" 2>/dev/null)
  notes=$(readelf -n "$f" 2>/dev/null)

  if grep -q "Type:.*DYN" <<<"$hdr"; then
    if grep -q "PIE" <<<"$dyn" || grep -q "INTERP" <<<"$seg"; then pie=yes; else pie="DSO"; fi
  else pie=no; fi

  if grep -q "GNU_RELRO" <<<"$seg"; then
    if grep -Eq "BIND_NOW|FLAGS.*NOW" <<<"$dyn"; then relro=full; else relro=partial; fi
  else relro=no; fi

  # Require an explicit non-executable PT_GNU_STACK (a missing GNU_STACK defaults to executable on x86-64).
  nx=$(awk '$1 == "GNU_STACK" { f = ""; for (i = 7; i < NF; i++) f = f $i; found = 1; if (f ~ /E/) exec = 1 }
            END { print (found && !exec) ? "yes" : "no" }' <<<"$seg")

  # Verify stack canary and FORTIFY via imported UND dynamic symbols AND control-flow reachability
  # from entry/init/data-relocation roots, so dead unreachable stubs cannot spoof protection (CI-13).
  local cf_res
  cf_res=$(python3 - "$f" <<'PY'
import collections, re, subprocess, sys

path = sys.argv[1]

def run(cmd):
    return subprocess.run(cmd, capture_output=True, text=True, check=False)

hdr_p = run(["readelf", "-hW", path])
sec_p = run(["readelf", "-SW", path])
dsym_p = run(["readelf", "--dyn-syms", "-W", path])
rel_p = run(["readelf", "-rW", path])
dis_p = run(["objdump", "-d", path])

if hdr_p.returncode != 0 or dis_p.returncode != 0 or not dis_p.stdout.strip():
    print("unknown unknown")
    sys.exit(0)

m_entry = re.search(r"Entry point address:\s+0x([0-9a-fA-F]+)", hdr_p.stdout)
entry = int(m_entry.group(1), 16) if m_entry else 0
is_arm64 = "AArch64" in hdr_p.stdout

# Imported UND FUNC symbols only (locally defined fake __stack_chk_fail/__*_chk do not count).
und_funcs = set()
for line in dsym_p.stdout.splitlines():
    m = re.match(r"\s*\d+:\s+[0-9a-fA-F]+\s+\d+\s+FUNC\s+\S+\s+\S+\s+(\S+)\s+(\S+)", line)
    if m and m.group(1) == "UND":
        und_funcs.add(m.group(2).split("@", 1)[0])

has_und_canary = "__stack_chk_fail" in und_funcs
und_fortify = {n for n in und_funcs if re.fullmatch(r"__[a-z0-9_]+_chk", n)}
if not has_und_canary and not und_fortify:
    print("no no")
    sys.exit(0)

# Executable and data/relro section address ranges.
exec_ranges = []
code_ranges = []
plt_ranges = []
data_rel_ranges = []
got_ranges = []
for line in sec_p.stdout.splitlines():
    m = re.match(r"\s*\[\s*\d+\]\s+(\S+)\s+(\S+)\s+([0-9a-fA-F]+)\s+[0-9a-fA-F]+\s+([0-9a-fA-F]+)\s+\S+\s+(\S*)", line)
    if not m:
        continue
    name, stype, addr_s, size_s, flags = m.groups()
    addr, size = int(addr_s, 16), int(size_s, 16)
    if size == 0 or addr == 0:
        continue
    if "X" in flags:
        exec_ranges.append((addr, addr + size, name))
        if name.startswith(".plt"):
            plt_ranges.append((addr, addr + size))
        else:
            code_ranges.append((addr, addr + size))
    elif name in (".init_array", ".fini_array", ".preinit_array", ".data.rel.ro", ".data"):
        data_rel_ranges.append((addr, addr + size))
    elif name in (".got", ".got.plt"):
        got_ranges.append((addr, addr + size))

def in_ranges(addr, ranges):
    return any(lo <= addr < hi for lo, hi, *_ in ranges)

def parse_imm(s):
    s = s.strip().lstrip("#")
    if s.lower().startswith(("0x", "-0x")):
        return int(s, 16)
    return int(s, 10)

# Relocations: map GOT slots to imported symbol names; collect non-.eh_frame RELATIVE code roots
# and GOT RELATIVE entries (so AArch64 _start loading main via adrp+ldr from .got reaches main).
got_sym = {}
got_rel = {}
roots = []
if entry:
    roots.append(entry)
for lo, hi, name in exec_ranges:
    if name == ".init":
        roots.append(lo)

for line in rel_p.stdout.splitlines():
    m = re.match(r"^\s*([0-9a-fA-F]+)\s+[0-9a-fA-F]+\s+(\S+)\s*(.*)$", line)
    if not m:
        continue
    off = int(m.group(1), 16)
    rtype = m.group(2)
    rest = m.group(3)
    if rtype.endswith("_JUMP_SLOT") or rtype.endswith("_GLOB_DAT"):
        # Prefer the symbol column right after the leading sym-value hex field so trailing `+ 0`
        # never obscures the imported symbol name on AArch64/x86-64.
        sm = re.match(r"^\s*[0-9a-fA-F]+\s+([A-Za-z0-9_.]+)(?:@\S+)?", rest)
        if not sm:
            sm = re.search(r"([A-Za-z0-9_.]+)(?:@\S+)?(?:\s*[+-]\s*[0-9a-fA-F]+)?$", rest.strip())
        if sm:
            got_sym[off] = sm.group(1).split("@", 1)[0]
    elif rtype.endswith("_RELATIVE"):
        am = re.search(r"([0-9a-fA-F]+)\s*$", rest)
        if am:
            tgt = int(am.group(1), 16)
            if in_ranges(tgt, code_ranges):
                if in_ranges(off, data_rel_ranges):
                    roots.append(tgt)
                elif in_ranges(off, got_ranges):
                    got_rel[off] = tgt
    elif rtype.endswith("_ABS64") and in_ranges(off, data_rel_ranges):
        am = re.search(r"\+\s*([0-9a-fA-F]+)\s*$", rest)
        if am and "0000000000000000" in rest:
            tgt = int(am.group(1), 16)
            if in_ranges(tgt, code_ranges):
                roots.append(tgt)

# Disassemble instructions and resolve PLT stub addresses to imported symbol names.
insns = {}
addrs_sorted = []
plt_sym = {}
cur_plt_addr = None
cur_plt_adrp = {}
for line in dis_p.stdout.splitlines():
    sm = re.match(r"^([0-9a-fA-F]+)\s+<([^>]+)>:\s*$", line)
    if sm:
        addr = int(sm.group(1), 16)
        label = sm.group(2)
        if "@plt" in label and "+" not in label and "-" not in label:
            sym = label.split("@", 1)[0]
            plt_sym[addr] = sym
            cur_plt_addr = addr
            cur_plt_adrp = {}
        elif in_ranges(addr, plt_ranges):
            cur_plt_addr = addr
            cur_plt_adrp = {}
        else:
            cur_plt_addr = None
            cur_plt_adrp = {}
        continue
    im = re.match(r"^\s*([0-9a-fA-F]+):\s+[^\t]*\t(.+)$", line)
    if not im:
        continue
    addr = int(im.group(1), 16)
    text = im.group(2).strip()
    if not text:
        continue
    insns[addr] = text
    addrs_sorted.append(addr)
    if in_ranges(addr, plt_ranges):
        if is_arm64:
            parts = text.split(None, 1)
            mnem = parts[0].lower()
            ops = parts[1] if len(parts) > 1 else ""
            if mnem == "adrp":
                am = re.match(r"([wx]\d+),\s*(?:0x)?([0-9a-fA-F]+)", ops)
                if am:
                    # On stripped AArch64 .plt stubs, treat each adrp as starting a stub when no label split it.
                    if cur_plt_addr is None or cur_plt_adrp:
                        cur_plt_addr = addr
                        cur_plt_adrp = {}
                    cur_plt_adrp[am.group(1)] = int(am.group(2), 16)
            elif cur_plt_addr is not None and mnem == "ldr":
                lm = re.match(r"([wx]\d+),\s*\[([wx]\d+)(?:,\s*#(-?(?:0x)?[0-9a-fA-F]+))?\]", ops)
                if lm and lm.group(2) in cur_plt_adrp:
                    slot = cur_plt_adrp[lm.group(2)] + (parse_imm(lm.group(3)) if lm.group(3) else 0)
                    if slot in got_sym:
                        plt_sym[cur_plt_addr] = got_sym[slot]
        elif cur_plt_addr is not None:
            hm = re.search(r"#\s*([0-9a-fA-F]+)", text)
            if hm and int(hm.group(1), 16) in got_sym:
                plt_sym[cur_plt_addr] = got_sym[int(hm.group(1), 16)]

if not insns:
    print("unknown unknown")
    sys.exit(0)

next_addr = {addrs_sorted[i]: addrs_sorted[i + 1] for i in range(len(addrs_sorted) - 1)}

# BFS control-flow reachability from roots, stopping fall-through at unconditional terminators.
seen = set()
queue = collections.deque()
adrp_pages = {}
def enqueue(a):
    if a in insns and a not in seen:
        seen.add(a)
        queue.append(a)

for r in roots:
    enqueue(r)

saw_canary_call = False
saw_stack_guard = False
saw_fortify_call = False

def note_target(tgt):
    global saw_canary_call, saw_fortify_call
    sym = plt_sym.get(tgt) or got_sym.get(tgt)
    if sym == "__stack_chk_fail" and has_und_canary:
        saw_canary_call = True
    elif sym in und_fortify:
        saw_fortify_call = True

def is_uncond_term(mnem, ops):
    if is_arm64:
        return mnem in ("ret", "retaa", "retab", "br", "braa", "brab", "b", "hlt", "udf")
    return mnem in ("ret", "retq", "hlt", "ud2", "jmp", "jmpq")

while queue:
    a = queue.popleft()
    text = insns[a]
    parts = text.split(None, 1)
    mnem = parts[0].lower()
    ops = parts[1] if len(parts) > 1 else ""

    if is_arm64:
        if "__stack_chk_guard" in ops or "tpidr_el0" in ops:
            saw_stack_guard = True
    else:
        if "%fs:0x28" in ops or "fs:0x28" in ops:
            saw_stack_guard = True

    # Direct branch/call target.
    if mnem in ("call", "callq", "jmp", "jmpq", "bl", "b") or (not is_arm64 and mnem.startswith("j")) or (is_arm64 and (mnem.startswith("b.") or mnem in ("cbz", "cbnz", "tbz", "tbnz"))):
        tm = re.search(r"(?:^|[,\s])([0-9a-fA-F]+)\s*(?:<|$)", ops)
        if tm:
            tgt = int(tm.group(1), 16)
            note_target(tgt)
            if in_ranges(tgt, code_ranges):
                enqueue(tgt)

    # On AArch64, track `adrp xN, page` + `add`/`ldr` (hex or decimal immediates) and `adr`
    # so _start -> main (via .got RELATIVE), __stack_chk_guard (via .got GLOB_DAT), and
    # function-pointer loads are followed accurately.
    if is_arm64:
        if mnem == "adrp":
            am = re.match(r"([wx]\d+),\s*(?:0x)?([0-9a-fA-F]+)", ops)
            if am:
                adrp_pages[am.group(1)] = int(am.group(2), 16)
        elif mnem == "adr":
            am = re.match(r"([wx]\d+),\s*(?:0x)?([0-9a-fA-F]+)", ops)
            if am:
                tgt = int(am.group(2), 16)
                if in_ranges(tgt, code_ranges):
                    enqueue(tgt)
                note_target(tgt)
        elif mnem == "add":
            am = re.match(r"([wx]\d+),\s*([wx]\d+),\s*#(-?(?:0x)?[0-9a-fA-F]+)", ops)
            if am and am.group(2) in adrp_pages:
                tgt = adrp_pages[am.group(2)] + parse_imm(am.group(3))
                if got_sym.get(tgt) == "__stack_chk_guard":
                    saw_stack_guard = True
                note_target(tgt)
                if in_ranges(tgt, code_ranges):
                    enqueue(tgt)
        elif mnem == "ldr":
            lm = re.match(r"([wx]\d+),\s*\[([wx]\d+)(?:,\s*#(-?(?:0x)?[0-9a-fA-F]+))?\]", ops)
            if lm and lm.group(2) in adrp_pages:
                slot = adrp_pages[lm.group(2)] + (parse_imm(lm.group(3)) if lm.group(3) else 0)
                if got_sym.get(slot) == "__stack_chk_guard":
                    saw_stack_guard = True
                else:
                    note_target(slot)
                if slot in got_rel:
                    enqueue(got_rel[slot])
    # Comment-resolved address (GOT indirect call/jmp or RIP-relative lea of main/callbacks).
    cm = re.search(r"#\s*([0-9a-fA-F]+)", ops)
    if cm:
        ref = int(cm.group(1), 16)
        note_target(ref)
        if in_ranges(ref, code_ranges) and mnem in ("lea", "leaq", "mov", "movq", "adr", "adrp", "add"):
            enqueue(ref)

    # Also match symbolic `<sym@plt>` when objdump prints it without hex target mismatch.
    sm = re.search(r"<([^>@+]+)@plt>", ops)
    if sm:
        sym = sm.group(1)
        if sym == "__stack_chk_fail" and has_und_canary:
            saw_canary_call = True
        elif sym in und_fortify:
            saw_fortify_call = True

    if not is_uncond_term(mnem, ops):
        nxt = next_addr.get(a)
        if nxt is not None and in_ranges(nxt, exec_ranges):
            enqueue(nxt)

canary = "yes" if (has_und_canary and saw_canary_call and saw_stack_guard) else "no"
fortify = "yes" if (bool(und_fortify) and saw_fortify_call) else "no"
print(f"{canary} {fortify}")
PY
)
  read -r canary fortify <<< "$cf_res"
  canary="${canary:-unknown}"
  fortify="${fortify:-unknown}"

  cet=""
  local prop_x86 prop_arm
  prop_x86=$(grep -i "x86 feature:" <<<"$notes" || true)
  prop_arm=$(grep -i "AArch64 feature:" <<<"$notes" || true)
  grep -q "IBT" <<<"$prop_x86" && cet="IBT"
  grep -q "SHSTK" <<<"$prop_x86" && cet="${cet:+$cet+}SHSTK"
  grep -q "BTI" <<<"$prop_arm" && cet="${cet:+$cet+}BTI"
  grep -q "PAC" <<<"$prop_arm" && cet="${cet:+$cet+}PAC"
  [[ -z "$cet" ]] && cet=no

  if grep -Eq "RPATH|RUNPATH" <<<"$dyn"; then rpath=yes; else rpath=no; fi

  # The ELF header and the program headers that follow it (e_phoff + e_phnum * e_phentsize).
  hdr_end=$(awk -F: '/Start of program headers/ { o = $2 + 0 } /Size of program headers/ { s = $2 + 0 }
                     /Number of program headers/ { n = $2 + 0 } END { print o + s * n }' <<<"$hdr")
  sepcode=$(separate_code "$seg" "$hdr_end")
  page=$(max_page "$seg")

  printf '| %s | %s | %s | %s | %s | %s | %s | %s | %s | %s |\n' "$(basename "$f")" "$pie" "$relro" "$nx" "$canary" "$fortify" "$cet" "$rpath" "$sepcode" "$page"

  if (( CHECK >= 1 )); then
    # AArch64 Linux kernels may use 4, 16 or 64 KiB pages; x86-64 always uses 4 KiB.
    local need=4K
    local is_arm64=0
    grep -q "Machine:.*AArch64" <<<"$hdr" && { need=64K; is_arm64=1; }
    local bad=()
    [[ $pie == yes ]] || bad+=("not PIE")
    [[ $relro == full ]] || bad+=("RELRO $relro")
    [[ $nx == yes ]] || bad+=("executable or missing GNU_STACK")
    [[ $canary == yes ]] || bad+=("no stack canary")
    [[ $fortify == yes ]] || bad+=("no FORTIFY")
    [[ $rpath == no ]] || bad+=("has RPATH/RUNPATH")
    [[ $sepcode == yes ]] || bad+=("code shares file pages with non-code")
    [[ $page == invalid || ${page%K} -lt ${need%K} ]] && bad+=("PT_LOAD layout only valid up to $page pages, $need needed")
    if (( CHECK >= 2 )); then
      if (( is_arm64 )); then
        [[ $cet == *BTI* && $cet == *PAC* ]] || bad+=("missing BTI/PAC ($cet)")
      else
        [[ $cet == *IBT* && $cet == *SHSTK* ]] || bad+=("missing CET ($cet)")
      fi
    fi
    if (( ${#bad[@]} )); then
      echo "FAIL $(basename "$f"): $(IFS=';'; echo "${bad[*]}")"
      echo "$seg" | grep -E "LOAD|RELRO|GNU_STACK"
      return 1
    fi
  fi
}

CHECK=0
case "${1:-}" in
  --check) CHECK=1; shift ;;
  --check-max) CHECK=2; shift ;;
esac
if (( $# == 0 )); then
  echo "usage: checksec.sh [--check|--check-max] <elf-binary> [...]" >&2
  exit 2
fi
echo "| binary | PIE | RELRO | NX | canary | FORTIFY | CET | RPATH | separate code | pages |"
echo "|---|---|---|---|---|---|---|---|---|---|"
status=0
for f in "$@"; do check "$f" || status=1; done
exit $status
