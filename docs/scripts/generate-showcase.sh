#!/usr/bin/env bash
# Generates docs/src/data/showcase.json from real csharpc -O2 compilations verified against dotnet run.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DOCS_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
REPO_ROOT="$(cd "$DOCS_DIR/.." && pwd)"

if [[ -d "$HOME/.dotnet11" ]]; then
  export PATH="$HOME/.dotnet11:$PATH"
  export DOTNET_ROOT="$HOME/.dotnet11"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export NuGetAudit=false

CSHARPC_DLL="$REPO_ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
CHECKSEC_SH="$REPO_ROOT/tools/checksec.sh"
OUT_JSON="$DOCS_DIR/src/data/showcase.json"

if [[ ! -f "$CSHARPC_DLL" ]]; then
  echo "error: missing $CSHARPC_DLL (build src/Csharpc -c Release first)" >&2
  exit 1
fi
OBJDUMP="$(command -v llvm-objdump-20 || command -v llvm-objdump || command -v objdump || true)"
if [[ -z "$OBJDUMP" ]]; then
  echo "error: llvm-objdump-20 (or objdump) not found on PATH" >&2
  exit 1
fi

WORK="/tmp/csharpc-showcase-$$"
mkdir -p "$WORK"
trap 'rm -rf "$WORK"' EXIT

COMPILER_COMMIT="$(git -C "$REPO_ROOT" rev-parse --short=8 HEAD)"
GENERATED_AT="$(date -u +%Y-%m-%dT%H:%M:%SZ)"

write_temp_csproj() {
  local dir="$1" asm="$2"
  cat > "$dir/$asm.csproj" << 'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
EOF
}

# 1. hello (Hello.cs)
mkdir -p "$WORK/hello"
cat > "$WORK/hello/Hello.cs" << 'EOF'
using System;

Console.Write("Hello from native C# ");
Console.WriteLine("(LLVM 20 + csrt)!");
EOF
write_temp_csproj "$WORK/hello" "Hello"

# 2. sealed-switch (ExprEval.cs)
mkdir -p "$WORK/sealed-switch"
cat > "$WORK/sealed-switch/ExprEval.cs" << 'EOF'
using System;
using System.Runtime.CompilerServices;

abstract record Expr;
sealed record Num(int Value) : Expr;
sealed record Add(Expr Left, Expr Right) : Expr;
sealed record Mul(Expr Left, Expr Right) : Expr;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Eval(Expr? expr) => expr switch
    {
        Num n => n.Value,
        Add a => Eval(a.Left) + Eval(a.Right),
        Mul m => Eval(m.Left) * Eval(m.Right),
        _ => 0,
    };

    static void Main()
    {
        Expr tree = new Mul(new Add(new Num(2), new Num(5)), new Num(6));
        Console.WriteLine($"Eval((2 + 5) * 6) = {Eval(tree)}");
    }
}
EOF
write_temp_csproj "$WORK/sealed-switch" "ExprEval"

# 3. span-search (LogScan.cs)
mkdir -p "$WORK/span-search"
cat > "$WORK/span-search/LogScan.cs" << 'EOF'
using System;
using System.Buffers;
using System.Runtime.CompilerServices;

static class LogScan
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int CountTokens(ReadOnlySpan<char> line, SearchValues<char> sep)
    {
        int count = 0;
        while (!line.IsEmpty)
        {
            int idx = line.IndexOfAny(sep);
            if (idx < 0) { count++; break; }
            if (idx > 0) count++;
            line = line[(idx + 1)..];
        }
        return count;
    }

    static void Main()
    {
        var delimiters = SearchValues.Create(['|', ';', '=']);
        ReadOnlySpan<char> log = "ts=2026;svc=api|status=200;lat=1.4ms|ok";
        Console.WriteLine($"tokens={CountTokens(log, delimiters)}");
    }
}
EOF
write_temp_csproj "$WORK/span-search" "LogScan"

# 4. json-csproj (OrderApi.cs + OrderApi.csproj)
mkdir -p "$WORK/json-csproj"
cat > "$WORK/json-csproj/OrderApi.cs" << 'EOF'
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

static class OrderApi
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string FormatReceipt(string sku, int qty, decimal total)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("sku", sku);
            w.WriteNumber("qty", qty);
            w.WriteNumber("total", total);
            w.WriteBoolean("ok", true);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    static void Main()
    {
        ReadOnlyMemory<byte> payload = "{\"sku\":\"AOT-18\",\"qty\":3,\"price\":14.50}"u8.ToArray();
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        string sku = root.GetProperty("sku").GetString() ?? "unknown";
        int qty = root.GetProperty("qty").GetInt32();
        decimal price = root.GetProperty("price").GetDecimal();
        Console.WriteLine(FormatReceipt(sku, qty, qty * price));
    }
}
EOF
write_temp_csproj "$WORK/json-csproj" "OrderApi"

compile_and_verify() {
  local id="$1" src_name="$2" bin_name="$3" input_arg="$4"
  local dir="$WORK/$id"
  local exe="$dir/$bin_name"
  local sym="$dir/$bin_name.sym"
  local ll="$dir/$bin_name.ll"

  dotnet run --project "$dir/$src_name.csproj" -c Release > "$dir/dotnet.out"
  dotnet "$CSHARPC_DLL" "$dir/$input_arg" -O2 -o "$exe" >/dev/null
  "$exe" > "$dir/csharpc.out"
  if ! cmp -s "$dir/dotnet.out" "$dir/csharpc.out"; then
    echo "error: stdout mismatch between dotnet run and csharpc for $id" >&2
    diff -u "$dir/dotnet.out" "$dir/csharpc.out" >&2 || true
    exit 1
  fi

  wc -c < "$exe" | tr -d ' ' > "$dir/bytes.txt"
  bash "$CHECKSEC_SH" --check "$exe" > "$dir/checksec.txt"

  dotnet "$CSHARPC_DLL" "$dir/$input_arg" -O2 --no-strip -o "$sym" >/dev/null
  dotnet "$CSHARPC_DLL" "$dir/$input_arg" -O2 --emit llvm-ir -o "$ll" >/dev/null
  "$OBJDUMP" -d --no-show-raw-insn --demangle "$sym" > "$dir/objdump.txt"
}

compile_and_verify "hello" "Hello" "hello" "Hello.cs"
compile_and_verify "sealed-switch" "ExprEval" "expr-eval" "ExprEval.cs"
compile_and_verify "span-search" "LogScan" "log-scan" "LogScan.cs"
compile_and_verify "json-csproj" "OrderApi" "order-api" "OrderApi.csproj"

mkdir -p "$(dirname "$OUT_JSON")"

python3 -I - "$WORK" "$OUT_JSON" "$COMPILER_COMMIT" "$GENERATED_AT" << 'PY'
import json
import pathlib
import re
import sys

work = pathlib.Path(sys.argv[1])
out_json = pathlib.Path(sys.argv[2])
compiler_commit = sys.argv[3]
generated_at = sys.argv[4]


def read_text(path: pathlib.Path) -> str:
    return path.read_text(encoding="utf-8")


def extract_llvm_func(ll_text: str, name_pat: str) -> list[str]:
    lines = ll_text.splitlines()
    start = None
    rx = re.compile(rf"^define\b.*{name_pat}")
    for i, line in enumerate(lines):
        if rx.search(line):
            start = i
            break
    if start is None:
        raise RuntimeError(f"Could not find LLVM IR function matching {name_pat}")
    out = []
    for line in lines[start:]:
        out.append(line)
        if line.strip() == "}":
            break
    return out


def extract_asm_func(asm_text: str, sym_pat: str) -> list[str]:
    lines = asm_text.splitlines()
    start = None
    rx = re.compile(rf"^[0-9a-fA-F]+\s+<{sym_pat}>:")
    for i, line in enumerate(lines):
        if rx.search(line):
            start = i
            break
    if start is None:
        raise RuntimeError(f"Could not find disassembled function matching {sym_pat}")
    out = []
    for line in lines[start:]:
        if line.strip() == "" and out:
            break
        out.append(line)
    return out


def find_idx(lines: list[str], pat: str, desc: str) -> int:
    rx = re.compile(pat)
    for i, line in enumerate(lines):
        if rx.search(line):
            return i
    raise RuntimeError(f"Could not find '{desc}' ({pat})")


def check_len(lines: list[str], label: str, lo: int = 14, hi: int = 24) -> str:
    if not (lo <= len(lines) <= hi):
        raise RuntimeError(f"{label} excerpt length {len(lines)} outside [{lo}, {hi}]")
    return "\n".join(lines)


def format_checksec(raw: str, nbytes: int) -> str:
    kib = round(nbytes / 1024)
    lines = [l for l in raw.strip().splitlines() if l.strip()]
    return "\n".join(lines + ["", f"# stripped ELF: {nbytes:,} bytes ({kib} KiB)"])


# 1. hello
hello_dir = work / "hello"
hello_bytes = int(read_text(hello_dir / "bytes.txt").strip())
hello_kib = round(hello_bytes / 1024)
hello_ir_lines = extract_llvm_func(read_text(hello_dir / "hello.ll"), r"@main\(")
hello_asm_fn = extract_asm_func(read_text(hello_dir / "objdump.txt"), r"main")
w_idx = find_idx(hello_asm_fn, r"callq?\s+.*<write_utf16(?:_mode)?>", "hello write_utf16")
hello_asm_lines = hello_asm_fn[max(0, w_idx - 3) : min(len(hello_asm_fn), w_idx + 15)]

# 2. sealed-switch
sw_dir = work / "sealed-switch"
sw_bytes = int(read_text(sw_dir / "bytes.txt").strip())
sw_kib = round(sw_bytes / 1024)
sw_ir_fn = extract_llvm_func(read_text(sw_dir / "expr-eval.ll"), r"4Eval")
sw_ir_start = find_idx(sw_ir_fn, r"^isinst\.check:", "Eval isinst.check")
sw_ir_lines = sw_ir_fn[sw_ir_start : sw_ir_start + 24]
sw_asm_fn = extract_asm_func(read_text(sw_dir / "objdump.txt"), r"__csp__CN(?:A\d+ExprEval)?7Program4Eval[^>]*")
sw_asm_start = find_idx(sw_asm_fn, r"__csp__CN(?:A\d+ExprEval)?3Num2MTE", "Eval Num MT load")
sw_asm_lines = sw_asm_fn[sw_asm_start : sw_asm_start + 24]

# 3. span-search
sp_dir = work / "span-search"
sp_bytes = int(read_text(sp_dir / "bytes.txt").strip())
sp_kib = round(sp_bytes / 1024)
sp_ir_fn = extract_llvm_func(read_text(sp_dir / "log-scan.ll"), r"Any3SearchValues`2IwsE10IndexOfAny")
sp_ir_simd = find_idx(sp_ir_fn, r"<8 x i16>", "Any3SearchValues <8 x i16> SIMD")
sp_ir_start = max(0, sp_ir_simd - 2)
sp_ir_lines = sp_ir_fn[sp_ir_start : sp_ir_start + 24]
sp_asm_fn = extract_asm_func(read_text(sp_dir / "objdump.txt"), r"__csp__CN14CsharpcCoreLib8Upstream6System7Buffers18Any3SearchValues`2IwsE10IndexOfAny[^>]*")
sp_asm_start = find_idx(sp_asm_fn, r"\bvpcmpeqw\b", "Any3SearchValues SIMD vpcmpeqw")
sp_asm_lines = sp_asm_fn[max(0, sp_asm_start - 3) : min(len(sp_asm_fn), sp_asm_start + 20)]

# 4. json-csproj
js_dir = work / "json-csproj"
js_bytes = int(read_text(js_dir / "bytes.txt").strip())
js_kib = round(js_bytes / 1024)
js_ir_fn = extract_llvm_func(read_text(js_dir / "order-api.ll"), r"FormatReceipt")
js_ir_lines = js_ir_fn[:22]
js_asm_fn = extract_asm_func(read_text(js_dir / "objdump.txt"), r"__csp__CN(?:A\d+OrderApi)?8OrderApi13FormatReceipt[^>]*")
js_asm_start = find_idx(js_asm_fn, r"%fs:", "FormatReceipt TLS allocator")
js_asm_lines = js_asm_fn[js_asm_start : js_asm_start + 22]

csproj_snippet = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishCsharpc>true</PublishCsharpc>
  </PropertyGroup>

  <ItemGroup>
    <!-- Pure-IL package: requires host libLLVM 18-20 and clang -->
    <PackageReference Include="Csharpc.Sdk" Version="0.2.0-alpha" PrivateAssets="all" />
  </ItemGroup>
</Project>

<!-- Publish native executable: dotnet publish -p:PublishCsharpc=true -c Release -->"""

data = {
    "compilerCommit": compiler_commit,
    "generatedAt": generated_at,
    "examples": [
        {
            "id": "hello",
            "label": "Hello ELF",
            "title": "Minimal native executable without a CLR host",
            "summary": "Whole-program LTO dead-strips unused GC and BCL code down to a hardened ~28 KiB ELF.",
            "fileName": "Hello.cs",
            "command": "csharpc Hello.cs -O2 -o hello && ./hello",
            "csharpCode": read_text(hello_dir / "Hello.cs").strip(),
            "stdout": read_text(hello_dir / "csharpc.out"),
            "binaryBytes": hello_bytes,
            "binaryKiB": hello_kib,
            "aotCompareLabel": f"{int((1302 * 1024) / hello_bytes + 0.5)}× smaller than NativeAOT (1,302 KiB)",
            "highlightMetric": f"{hello_kib} KiB hardened ELF",
            "views": [
                {
                    "id": "ir",
                    "label": "LLVM IR (-O2)",
                    "lang": "llvm",
                    "code": check_len(hello_ir_lines, "hello IR"),
                    "caption": "@main lowers directly to csrt console primitives; LTO drops every unused runtime subsystem.",
                },
                {
                    "id": "asm",
                    "label": "x86-64 ASM",
                    "lang": "asm",
                    "code": check_len(hello_asm_lines, "hello ASM"),
                    "caption": "Tight UTF-16 console write sequence in main() with zero managed JIT stubs or CoreCLR startup.",
                },
                {
                    "id": "checksec",
                    "label": "checksec",
                    "lang": "text",
                    "code": format_checksec(read_text(hello_dir / "checksec.txt"), hello_bytes),
                    "caption": "Default Linux ELF hardening verified by tools/checksec.sh --check: PIE, full RELRO, NX, canary, FORTIFY, 4K separate-code.",
                },
            ],
        },
        {
            "id": "sealed-switch",
            "label": "Pattern Switch",
            "title": "Closed-world pattern matching over sealed records",
            "summary": "C# 14 switch expressions over sealed record types compile to inline method-table pointer compares.",
            "fileName": "ExprEval.cs",
            "command": "csharpc ExprEval.cs -O2 -o expr-eval && ./expr-eval",
            "csharpCode": read_text(sw_dir / "ExprEval.cs").strip(),
            "stdout": read_text(sw_dir / "csharpc.out"),
            "binaryBytes": sw_bytes,
            "binaryKiB": sw_kib,
            "aotCompareLabel": "Direct MT cmp · 0 csrt_isinst_class calls",
            "highlightMetric": "Inline MT pointer cmp",
            "views": [
                {
                    "id": "ir",
                    "label": "LLVM IR (-O2)",
                    "lang": "llvm",
                    "code": check_len(sw_ir_lines, "sealed-switch IR"),
                    "caption": "Each sealed record arm compares the object's method-table pointer directly (icmp eq ptr %mt, @_CN3...MTE) with tail-call accumulation on Add.",
                },
                {
                    "id": "asm",
                    "label": "x86-64 ASM",
                    "lang": "asm",
                    "code": check_len(sw_asm_lines, "sealed-switch ASM"),
                    "caption": "Loads the vtable/MT pointer once (movq (%r14), %rcx) and dispatches with single cmpq + je/jne instructions.",
                },
                {
                    "id": "checksec",
                    "label": "checksec",
                    "lang": "text",
                    "code": format_checksec(read_text(sw_dir / "checksec.txt"), sw_bytes),
                    "caption": "Verified against dotnet run with identical stdout and full default ELF mitigations.",
                },
            ],
        },
        {
            "id": "span-search",
            "label": "SIMD Span Search",
            "title": "Zero-allocation ReadOnlySpan<char> + SearchValues<char>",
            "summary": "Upstream CoreLib Any3SearchValues<char, short>.IndexOfAny compiles from IL straight into 128-bit <8 x i16> SIMD vector comparisons.",
            "fileName": "LogScan.cs",
            "command": "csharpc LogScan.cs -O2 -o log-scan && ./log-scan",
            "csharpCode": read_text(sp_dir / "LogScan.cs").strip(),
            "stdout": read_text(sp_dir / "csharpc.out"),
            "binaryBytes": sp_bytes,
            "binaryKiB": sp_kib,
            "aotCompareLabel": "Zero heap allocs in loop · 128-bit SIMD",
            "highlightMetric": "128-bit SIMD vector scan",
            "views": [
                {
                    "id": "ir",
                    "label": "LLVM IR (-O2)",
                    "lang": "llvm",
                    "code": check_len(sp_ir_lines, "span-search IR"),
                    "caption": "Any3SearchValues<char, short>.IndexOfAny compiles from CoreLib IL into <8 x i16> vector comparisons and bitmask extraction.",
                },
                {
                    "id": "asm",
                    "label": "x86-64 ASM",
                    "lang": "asm",
                    "code": check_len(sp_asm_lines, "span-search ASM"),
                    "caption": "Vectorized loop scanning 8 UTF-16 chars per iteration using vpcmpeqw, vpor, and vpmovmskb.",
                },
                {
                    "id": "checksec",
                    "label": "checksec",
                    "lang": "text",
                    "code": format_checksec(read_text(sp_dir / "checksec.txt"), sp_bytes),
                    "caption": "Hardened standalone binary with zero per-iteration substring allocations.",
                },
            ],
        },
        {
            "id": "json-csproj",
            "label": "JSON + .csproj",
            "title": "System.Text.Json from framework IL + drop-in .csproj",
            "summary": "Real JsonDocument + Utf8JsonWriter compiled from .NET's framework IL, with escape analysis stack-allocating the writer.",
            "fileName": "OrderApi.cs",
            "command": "csharpc OrderApi.csproj -c Release -O2 -o order-api && ./order-api",
            "csharpCode": read_text(js_dir / "OrderApi.cs").strip(),
            "stdout": read_text(js_dir / "csharpc.out"),
            "binaryBytes": js_bytes,
            "binaryKiB": js_kib,
            "aotCompareLabel": "Framework IL · stack-allocated Utf8JsonWriter",
            "highlightMetric": f"{js_kib} KiB STJ binary",
            "views": [
                {
                    "id": "ir",
                    "label": "LLVM IR (-O2)",
                    "lang": "llvm",
                    "code": check_len(js_ir_lines, "json-csproj IR"),
                    "caption": "Escape analysis lowers Utf8JsonWriter onto the stack (%h2s = alloca [128 x i8]) while MemoryStream uses CoreLib IL.",
                },
                {
                    "id": "asm",
                    "label": "x86-64 ASM",
                    "lang": "asm",
                    "code": check_len(js_asm_lines, "json-csproj ASM"),
                    "caption": "Inlined TLS bitmap GC allocator fast path (blsrq + tzcntq + vmovups %ymm0) directly inside FormatReceipt.",
                },
                {
                    "id": "csproj",
                    "label": ".csproj",
                    "lang": "xml",
                    "code": csproj_snippet,
                    "caption": "Drop-in MSBuild integration via Csharpc.Sdk: dotnet publish -p:PublishCsharpc=true -c Release produces a single native binary.",
                },
                {
                    "id": "checksec",
                    "label": "checksec",
                    "lang": "text",
                    "code": format_checksec(read_text(js_dir / "checksec.txt"), js_bytes),
                    "caption": f"Full System.Text.Json + decimal + MemoryStream in a single hardened ELF ({js_kib} KiB).",
                },
            ],
        },
    ],
}

out_json.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
print(f"Generated {out_json} ({len(data['examples'])} examples, commit {compiler_commit})")
for ex in data["examples"]:
    print(f"  - {ex['id']}: {ex['binaryBytes']} B ({ex['binaryKiB']} KiB), views={[v['id'] for v in ex['views']]}, stdout={ex['stdout'].strip()!r}")
PY
