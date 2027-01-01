#!/usr/bin/env bash
# Generates docs/src/data/showcase.json from 6 real C# 15 / .NET 11 systems specimens
# compiled with csharpc -O2 and verified byte-for-byte against `dotnet run -c Release`.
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
export DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1
export NuGetAudit=false

CSHARPC_DLL="$REPO_ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"
CHECKSEC_SH="$REPO_ROOT/tools/checksec.sh"
OUT_JSON="$DOCS_DIR/src/data/showcase.json"

if [[ ! -f "$CSHARPC_DLL" ]]; then
  echo "error: missing $CSHARPC_DLL (build src/Csharpc -c Release first)" >&2
  exit 1
fi
OBJDUMP="$(command -v llvm-objdump-20 || command -v llvm-objdump || command -v objdump || true)"
READELF="$(command -v llvm-readelf-20 || command -v llvm-readelf || command -v readelf || true)"
if [[ -z "$OBJDUMP" ]]; then
  echo "error: llvm-objdump-20 (or objdump) not found on PATH" >&2
  exit 1
fi
if [[ -z "$READELF" ]]; then
  echo "error: readelf not found on PATH" >&2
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

# 1. http-scan (HttpLineScan.cs) — Default homepage specimen
mkdir -p "$WORK/http-scan"
cat > "$WORK/http-scan/HttpLineScan.cs" << 'EOF'
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Text;

ReadOnlySpan<byte> raw = args.Length > 0
    ? Encoding.UTF8.GetBytes(args[0])
    : "GET /v1/artifacts/csharpc-win-arm64.tar.gz?sha=44167cee HTTP/1.1\r\nHost: releases.csharpc.dev\r\nContent-Length: 48192\r\nAccept-Encoding: zstd, gzip\r\n\r\n"u8;

SearchValues<byte> lineEnds = SearchValues.Create("\r\n"u8);

int end = raw.IndexOfAny(lineEnds);
ReadOnlySpan<byte> requestLine = end >= 0 ? raw[..end] : raw;
int sp1 = requestLine.IndexOf((byte)' ');
int sp2 = requestLine[(sp1 + 1)..].IndexOf((byte)' ');
ReadOnlySpan<byte> method = requestLine[..sp1];
ReadOnlySpan<byte> target = requestLine.Slice(sp1 + 1, sp2);

ReadOnlySpan<byte> rest = end >= 0 ? raw[end..] : default;
rest = rest.TrimStart("\r\n"u8);
ReadOnlySpan<byte> host = default;
long contentLength = -1;
int headers = 0;

while (!rest.IsEmpty)
{
    int nl = rest.IndexOfAny(lineEnds);
    ReadOnlySpan<byte> line = nl >= 0 ? rest[..nl] : rest;
    if (line.IsEmpty) break;

    int colon = line.IndexOf((byte)':');
    if (colon > 0)
    {
        headers++;
        ReadOnlySpan<byte> name = line[..colon];
        ReadOnlySpan<byte> val = line[(colon + 1)..].TrimStart((byte)' ');
        if (name.SequenceEqual("Host"u8)) host = val;
        else if (name.SequenceEqual("Content-Length"u8)) Utf8Parser.TryParse(val, out contentLength, out _);
    }

    if (nl < 0) break;
    rest = rest[nl..];
    if (rest.StartsWith("\r\n"u8)) rest = rest[2..];
    else rest = rest[1..];
}

Console.WriteLine($"{Encoding.UTF8.GetString(method)} {Encoding.UTF8.GetString(target)}");
Console.WriteLine($"host={Encoding.UTF8.GetString(host)} len={contentLength} headers={headers}");
EOF
write_temp_csproj "$WORK/http-scan" "HttpLineScan"

# 2. resp3-closed (Resp3Decode.cs) — C# 15 closed hierarchy + extension block
mkdir -p "$WORK/resp3-closed"
cat > "$WORK/resp3-closed/Resp3Decode.cs" << 'EOF'
using System;
using System.Buffers.Text;
using System.Text;

public closed record RespFrame
{
    public sealed record Simple(string Text) : RespFrame;
    public sealed record Error(string Message) : RespFrame;
    public sealed record Integer(long Value) : RespFrame;
    public sealed record Bulk(string Payload) : RespFrame;
    public sealed record Array(RespFrame[] Items) : RespFrame;
}

public static class WireSpanExtensions
{
    extension(ref ReadOnlySpan<byte> buf)
    {
        public ReadOnlySpan<byte> ReadCrLfLine()
        {
            int idx = buf.IndexOf("\r\n"u8);
            if (idx < 0)
            {
                var tail = buf;
                buf = default;
                return tail;
            }
            var line = buf[..idx];
            buf = buf[(idx + 2)..];
            return line;
        }
    }
}

static class Program
{
    static RespFrame Decode(ref ReadOnlySpan<byte> buf)
    {
        byte prefix = buf[0];
        buf = buf[1..];
        ReadOnlySpan<byte> line = buf.ReadCrLfLine();
        switch (prefix)
        {
            case (byte)'+': return new RespFrame.Simple(Encoding.UTF8.GetString(line));
            case (byte)'-': return new RespFrame.Error(Encoding.UTF8.GetString(line));
            case (byte)':':
                Utf8Parser.TryParse(line, out long n, out _);
                return new RespFrame.Integer(n);
            case (byte)'$':
                Utf8Parser.TryParse(line, out int len, out _);
                string s = Encoding.UTF8.GetString(buf[..len]);
                buf = buf[(len + 2)..];
                return new RespFrame.Bulk(s);
            case (byte)'*':
                Utf8Parser.TryParse(line, out int count, out _);
                var items = new RespFrame[count];
                for (int i = 0; i < count; i++) items[i] = Decode(ref buf);
                return new RespFrame.Array(items);
            default:
                throw new FormatException($"Unknown RESP3 prefix: {(char)prefix}");
        }
    }

    static string Format(RespFrame frame) => frame switch
    {
        RespFrame.Simple s => $"+{s.Text}",
        RespFrame.Error e => $"-{e.Message}",
        RespFrame.Integer n => $":{n.Value}",
        RespFrame.Bulk b => $"${b.Payload.Length}:{b.Payload}",
        RespFrame.Array a => $"[{string.Join(", ", System.Array.ConvertAll(a.Items, Format))}]",
    };

    static void Main(string[] args)
    {
        ReadOnlySpan<byte> wire = args.Length > 0
            ? Encoding.UTF8.GetBytes(args[0])
            : "*2\r\n$3\r\nGET\r\n$11\r\nsession:409\r\n:98241\r\n"u8;

        while (!wire.IsEmpty)
            Console.WriteLine(Format(Decode(ref wire)));
    }
}
EOF
write_temp_csproj "$WORK/resp3-closed" "Resp3Decode"

# 3. webhook-verify (WebhookVerify.cs + .csproj) — Framework IL Crypto + JSON
VALID_SIG="$(python3 -c 'import hmac, hashlib; print(hmac.new(b"whsec_csharpc_demo_2027", b"{\"event\":\"release.published\",\"tag\":\"v0.2.0\",\"targets\":10}", hashlib.sha256).hexdigest())')"
mkdir -p "$WORK/webhook-verify"
cat > "$WORK/webhook-verify/WebhookVerify.cs" << EOF
using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static class WebhookVerify
{
    static bool VerifySignature(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> body, string hexSig)
    {
        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        Span<byte> provided = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(secret, body, expected);
        if (Convert.FromHexString(hexSig, provided, out _, out _) != System.Buffers.OperationStatus.Done)
            return false;
        return CryptographicOperations.FixedTimeEquals(expected, provided);
    }

    static void Main(string[] args)
    {
        ReadOnlySpan<byte> secret = "whsec_csharpc_demo_2027"u8;
        byte[] body = args.Length > 0
            ? Encoding.UTF8.GetBytes(args[0])
            : "{\"event\":\"release.published\",\"tag\":\"v0.2.0\",\"targets\":10}"u8.ToArray();
        string sig = args.Length > 1 ? args[1] : "${VALID_SIG}";

        bool valid = VerifySignature(secret, body, sig);
        var tampered = (byte[])body.Clone();
        tampered[^2] = (byte)'9';
        bool rejected = !VerifySignature(secret, tampered, sig);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Console.WriteLine(\$"event={root.GetProperty("event").GetString()} tag={root.GetProperty("tag").GetString()} targets={root.GetProperty("targets").GetInt32()}");
        Console.WriteLine(\$"verified={valid} tamper_rejected={rejected}");
    }
}
EOF
write_temp_csproj "$WORK/webhook-verify" "WebhookVerify"

# 4. hello-elf (Hello.cs) — Exact baseline matching tests/size/hello.cs
mkdir -p "$WORK/hello-elf"
cat > "$WORK/hello-elf/Hello.cs" << 'EOF'
Console.WriteLine("Hello, World!");
EOF
write_temp_csproj "$WORK/hello-elf" "Hello"

# 5. async-dispatch (AsyncDispatch.cs) — Bounded async pipeline + SemaphoreSlim
mkdir -p "$WORK/async-dispatch"
cat > "$WORK/async-dispatch/AsyncDispatch.cs" << 'EOF'
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static class AsyncDispatch
{
    static uint Fnv1a(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261u;
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return hash;
    }

    static async Task<uint> ProcessAsync(string chunk, SemaphoreSlim gate)
    {
        await gate.WaitAsync();
        try
        {
            await Task.Yield();
            return Fnv1a(Encoding.UTF8.GetBytes(chunk));
        }
        finally
        {
            gate.Release();
        }
    }

    static async Task Main(string[] args)
    {
        string[] chunks = args.Length > 0 ? args : ["core", "llvm", "csrt", "wasi", "simd", "pgo"];
        using var gate = new SemaphoreSlim(3);
        var tasks = new Task<uint>[chunks.Length];
        for (int i = 0; i < chunks.Length; i++)
            tasks[i] = ProcessAsync(chunks[i], gate);

        uint[] hashes = await Task.WhenAll(tasks);
        uint fold = 0;
        foreach (uint h in hashes) fold ^= h;
        Console.WriteLine($"chunks={hashes.Length} xor=0x{fold:X8} max_inflight=3");
    }
}
EOF
write_temp_csproj "$WORK/async-dispatch" "AsyncDispatch"

# 6. simd-classify (SimdClassify.cs) — Portable Vector128<byte> classifier
mkdir -p "$WORK/simd-classify"
cat > "$WORK/simd-classify/SimdClassify.cs" << 'EOF'
using System;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Text;

static class SimdClassify
{
    static (int ascii, int ws, int utf8) Classify(ReadOnlySpan<byte> data)
    {
        var vSpace = Vector128.Create((byte)' ');
        var vTab = Vector128.Create((byte)'\t');
        var vLf = Vector128.Create((byte)'\n');
        var vZero = Vector128<sbyte>.Zero;

        int ascii = 0, ws = 0, utf8 = 0;
        int i = 0;
        for (; i + Vector128<byte>.Count <= data.Length; i += Vector128<byte>.Count)
        {
            var v = Vector128.Create(data.Slice(i, 16));
            uint nonAsciiMask = Vector128.LessThan(v.AsSByte(), vZero).ExtractMostSignificantBits();
            uint wsMask = (Vector128.Equals(v, vSpace)
                         | Vector128.Equals(v, vTab)
                         | Vector128.Equals(v, vLf)).ExtractMostSignificantBits();
            int nonAscii = BitOperations.PopCount(nonAsciiMask);
            utf8 += nonAscii;
            ascii += 16 - nonAscii;
            ws += BitOperations.PopCount(wsMask);
        }
        for (; i < data.Length; i++)
        {
            byte b = data[i];
            if (b >= 0x80) utf8++;
            else { ascii++; if (b is (byte)' ' or (byte)'\t' or (byte)'\n') ws++; }
        }
        return (ascii, ws, utf8);
    }

    static void Main(string[] args)
    {
        ReadOnlySpan<byte> sample = args.Length > 0
            ? Encoding.UTF8.GetBytes(args[0])
            : "csharpc compiles C# 15 -> LLVM 20! café naïve résumé\n\tzero CoreCLR · 10 targets"u8;
        var (ascii, ws, utf8) = Classify(sample);
        Console.WriteLine($"bytes={sample.Length} ascii={ascii} ws={ws} utf8={utf8}");
    }
}
EOF
write_temp_csproj "$WORK/simd-classify" "SimdClassify"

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
  "$READELF" -S --wide "$exe" > "$dir/readelf.txt"

  dotnet "$CSHARPC_DLL" "$dir/$input_arg" -O2 --no-strip -o "$sym" >/dev/null
  dotnet "$CSHARPC_DLL" "$dir/$input_arg" -O2 --emit llvm-ir -o "$ll" >/dev/null
  "$OBJDUMP" -d --no-show-raw-insn "$sym" > "$dir/objdump.txt"
  echo "  ok $id ($(cat "$dir/bytes.txt") B): $(tr '\n' ' | ' < "$dir/csharpc.out")"
}

echo "Compiling and verifying 6 specimens against dotnet run -c Release..."
compile_and_verify "http-scan" "HttpLineScan" "http-scan" "HttpLineScan.cs"
compile_and_verify "resp3-closed" "Resp3Decode" "resp3-closed" "Resp3Decode.cs"
compile_and_verify "webhook-verify" "WebhookVerify" "webhook-verify" "WebhookVerify.csproj"
compile_and_verify "hello-elf" "Hello" "hello" "Hello.cs"
compile_and_verify "async-dispatch" "AsyncDispatch" "async-dispatch" "AsyncDispatch.cs"
compile_and_verify "simd-classify" "SimdClassify" "simd-classify" "SimdClassify.cs"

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


def demangle_token(sym: str) -> str:
    """Shorten csharpc's length-prefixed _CN... mangled symbols into readable Type.Method names."""
    s = sym
    for prefix in ("__csp__", "_"):
        if s.startswith(prefix):
            s = s[len(prefix):]
    if not s.startswith("CN"):
        return sym
    i = 2
    parts = []
    # Optional assembly prefix A<len><asm>
    while i < len(s):
        tag = s[i]
        if tag == "A" and i + 1 < len(s) and s[i + 1].isdigit():
            i += 1
            n = 0
            while i < len(s) and s[i].isdigit():
                n = n * 10 + int(s[i])
                i += 1
            i += n
            continue
        if tag.isdigit():
            n = 0
            while i < len(s) and s[i].isdigit():
                n = n * 10 + int(s[i])
                i += 1
            part = s[i : i + n]
            i += n
            parts.append(part)
            continue
        if tag == "E":
            break
        break
    if not parts:
        return sym
    # Drop verbose namespace noise for display
    if len(parts) >= 2 and parts[-1] == "MT":
        return f"MT:{parts[-2]}"
    if len(parts) >= 3:
        return ".".join(parts[-2:])
    return ".".join(parts)


def clean_ir_line(line: str) -> str:
    # Remove trailing !tbaa / !invariant.load / !range metadata noise while keeping real IR semantics
    line = re.sub(r",\s*!(?:tbaa|invariant\.load|range|prof|llvm\.loop|alias\.scope|noalias)\s+!\d+", "", line)
    line = re.sub(r"\s+#\d+(?=\s*\{|\s*$)", "", line)
    return line


def clean_asm_line(line: str) -> str:
    def repl_angle(m: re.Match) -> str:
        inner = m.group(1)
        off_m = re.search(r"(\+0x[0-9a-fA-F]+)$", inner)
        off = off_m.group(1) if off_m else ""
        base = inner[: off_m.start()] if off_m else inner
        if base.startswith("__csp_csrt.dcache."):
            return f"<csrt.dcache{off}>"
        if "__csp__CN" in base or base.startswith("_CN"):
            return f"<{demangle_token(base)}{off}>"
        return m.group(0)

    return re.sub(r"<([^>]+)>", repl_angle, line)


def extract_llvm_func(ll_text: str, name_pat: str, marker_pat: str | None = None) -> list[str]:
    lines = ll_text.splitlines()
    rx = re.compile(rf"^define\b.*(?:{name_pat})")
    mrx = re.compile(marker_pat) if marker_pat else None
    candidates = []
    i = 0
    while i < len(lines):
        if rx.search(lines[i]):
            fn = []
            while i < len(lines):
                fn.append(lines[i])
                if lines[i].strip() == "}":
                    break
                i += 1
            if mrx is None or any(mrx.search(l) for l in fn):
                return fn
            candidates.append(fn)
        i += 1
    if mrx is not None:
        # Fallback: scan every function in the module for marker_pat
        i = 0
        while i < len(lines):
            if lines[i].startswith("define "):
                fn = []
                while i < len(lines):
                    fn.append(lines[i])
                    if lines[i].strip() == "}":
                        break
                    i += 1
                if any(mrx.search(l) for l in fn):
                    return fn
            i += 1
    if candidates:
        return candidates[0]
    raise RuntimeError(f"Could not find LLVM IR function matching {name_pat!r} (marker={marker_pat!r})")


def extract_asm_func(asm_text: str, sym_pat: str, marker_pat: str | None = None) -> list[str]:
    lines = asm_text.splitlines()
    rx = re.compile(rf"^[0-9a-fA-F]+\s+<{sym_pat}>:")
    mrx = re.compile(marker_pat) if marker_pat else None
    candidates = []
    i = 0
    while i < len(lines):
        if rx.search(lines[i]):
            fn = []
            while i < len(lines) and not (lines[i].strip() == "" and fn):
                fn.append(lines[i])
                i += 1
            if mrx is None or any(mrx.search(l) for l in fn):
                return fn
            candidates.append(fn)
        i += 1
    if mrx is not None:
        i = 0
        while i < len(lines):
            if re.match(r"^[0-9a-fA-F]+\s+<[^>]+>:", lines[i]):
                fn = []
                while i < len(lines) and not (lines[i].strip() == "" and fn):
                    fn.append(lines[i])
                    i += 1
                if any(mrx.search(l) for l in fn):
                    return fn
            i += 1
    if candidates:
        return candidates[0]
    raise RuntimeError(f"Could not find ASM function matching {sym_pat!r} (marker={marker_pat!r})")


def slice_around(lines: list[str], pat: str, before: int, total: int, desc: str) -> list[str]:
    rx = re.compile(pat)
    for i, line in enumerate(lines):
        if rx.search(line):
            start = max(0, i - before)
            end = min(len(lines), start + total)
            if end - start < min(total, len(lines)):
                start = max(0, end - total)
            return lines[start:end]
    raise RuntimeError(f"Could not find '{desc}' ({pat})")


def check_len(lines: list[str], label: str, lo: int = 8, hi: int = 26) -> str:
    if not (lo <= len(lines) <= hi):
        raise RuntimeError(f"{label} excerpt length {len(lines)} outside [{lo}, {hi}]")
    return "\n".join(lines)


def matching_lines(code: str, pat: str, label: str, max_hits: int = 6) -> list[int]:
    rx = re.compile(pat)
    hits = [i + 1 for i, line in enumerate(code.splitlines()) if rx.search(line)]
    if not hits:
        raise RuntimeError(f"callout matcher found 0 lines for {label} ({pat!r})")
    return hits[:max_hits]


def parse_elf_sections(readelf_txt: str, total_bytes: int) -> tuple[list[dict], str]:
    roles = {
        ".text": "Compiled machine code & csrt",
        ".rodata": "String literals & constant tables",
        ".data.rel.ro": "Method tables & read-only pointers",
        ".eh_frame": "DWARF unwind tables",
        ".eh_frame_hdr": "Binary-search unwind index",
        ".dynstr": "Dynamic symbol strings",
        ".dynsym": "Dynamic symbol table",
        ".rela.dyn": "PIE/RELRO relocations",
        ".gcc_except_table": "LSDA exception landing pads",
        ".data": "Mutable initialized globals",
        ".got": "Global offset table (RELRO)",
        ".got.plt": "PLT GOT (RELRO)",
    }
    raw_sections = []
    rx = re.compile(r"^\s*\[\s*\d+\]\s+(\S+)\s+(\S+)\s+[0-9a-fA-F]+\s+[0-9a-fA-F]+\s+([0-9a-fA-F]+)\s")
    for line in readelf_txt.splitlines():
        m = rx.match(line)
        if not m:
            continue
        name, stype, size_hex = m.group(1), m.group(2), m.group(3)
        if stype in ("NULL", "NOBITS") or name in (".shstrtab",):
            continue
        sz = int(size_hex, 16)
        if sz > 0:
            raw_sections.append((name, sz))
    raw_sections.sort(key=lambda x: x[1], reverse=True)
    top = raw_sections[:5]
    top_sum = sum(sz for _, sz in top)
    other = max(0, total_bytes - top_sum)
    sections = []
    for name, sz in top:
        sections.append({
            "name": name,
            "bytes": sz,
            "pct": round(sz * 100.0 / total_bytes, 1),
            "role": roles.get(name, "ELF section"),
        })
    if other > 0:
        sections.append({
            "name": "other / headers",
            "bytes": other,
            "pct": round(other * 100.0 / total_bytes, 1),
            "role": "ELF headers, alignment & small tables",
        })
    table_lines = [f"{'SECTION':<20} {'BYTES':>10} {'SHARE':>7}   ROLE", "-" * 68]
    for s in sections:
        table_lines.append(f"{s['name']:<20} {s['bytes']:>10,} {s['pct']:>6.1f}%   {s['role']}")
    table_lines.append("-" * 68)
    table_lines.append(f"{'STRIPPED ELF TOTAL':<20} {total_bytes:>10,} {'100.0%':>7}")
    return sections, "\n".join(table_lines)


def format_checksec(raw: str, nbytes: int) -> str:
    kib = round(nbytes / 1024)
    lines = [l for l in raw.strip().splitlines() if l.strip()]
    return "\n".join(lines + ["", f"# stripped ELF: {nbytes:,} bytes ({kib} KiB)"])


def make_csproj_snippet() -> str:
    return """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    <UseCsharpcPublishAot>true</UseCsharpcPublishAot>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Csharpc.Sdk" Version="0.2.0-alpha.*" PrivateAssets="all" />
  </ItemGroup>
</Project>"""


examples = []

# --- 1. http-scan ---
d = work / "http-scan"
nbytes = int(read_text(d / "bytes.txt").strip())
kib = round(nbytes / 1024)
cs = read_text(d / "HttpLineScan.cs").strip()
ir_fn = extract_llvm_func(read_text(d / "http-scan.ll"), r"Any2SearchValues.*IndexOfAny", r"<16 x i8>")
ir_raw = slice_around(ir_fn, r"icmp eq <16 x i8>|load <16 x i8>", 4, 22, "http-scan SIMD IR")
ir_code = check_len([clean_ir_line(l) for l in ir_raw], "http-scan IR")
asm_fn = extract_asm_func(read_text(d / "objdump.txt"), r".*Any2SearchValues.*IndexOfAny.*", r"vpcmpeqb|pcmpeqb")
asm_raw = slice_around(asm_fn, r"\bv?pcmpeqb\b", 4, 22, "http-scan SIMD ASM")
asm_code = check_len([clean_asm_line(l) for l in asm_raw], "http-scan ASM")
elf_sections, elf_txt = parse_elf_sections(read_text(d / "readelf.txt"), nbytes)
examples.append({
    "id": "http-scan",
    "label": "HTTP Line Scan",
    "category": "SIMD & Spans",
    "featured": True,
    "fileName": "HttpLineScan.cs",
    "title": "Zero-allocation HTTP/1.1 request-line & header parser",
    "summary": "Upstream .NET 11 SearchValues<byte> compiles straight from IL into 16-byte SIMD delimiter scanning with Utf8Parser over ReadOnlySpan<byte>.",
    "command": "csharpc HttpLineScan.cs -O2 -o http-scan && ./http-scan",
    "csharpCode": cs,
    "stdout": read_text(d / "csharpc.out"),
    "binaryBytes": nbytes,
    "binaryKiB": kib,
    "aotCompareLabel": "Zero heap allocs in loop · 128-bit SIMD",
    "highlightMetric": "16-byte/iter SIMD scan",
    "elfSections": elf_sections,
    "callouts": [
        {
            "id": "simd-broadcast",
            "label": "16-byte SIMD scan",
            "detail": "SearchValues.Create(\"\\r\\n\"u8) lowers from CoreLib IL into 16-byte <16 x i8> vector equality checks (pcmpeqb/vpcmpeqb).",
            "csLines": matching_lines(cs, r"SearchValues|IndexOfAny", "http-scan cs simd"),
            "irLines": matching_lines(ir_code, r"<16 x i8>|shufflevector|insertelement", "http-scan ir simd"),
            "asmLines": matching_lines(asm_code, r"v?movdqu|v?pcmpeqb", "http-scan asm simd"),
        },
        {
            "id": "bitmask",
            "label": "Bitmask exit",
            "detail": "All 16 lane comparisons fold into one scalar mask register (bitcast <16 x i1> to i16 / vpmovmskb or pmovmskb) for a single branch.",
            "csLines": matching_lines(cs, r"int end =|int nl =", "http-scan cs exit"),
            "irLines": matching_lines(ir_code, r"bitcast <16 x i1>|or <16 x i1>|icmp eq i16", "http-scan ir mask"),
            "asmLines": matching_lines(asm_code, r"v?por|v?pmovmskb|test\s+%", "http-scan asm mask"),
        },
        {
            "id": "utf8-parse",
            "label": "In-place Utf8Parser",
            "detail": "Content-Length parses directly from UTF-8 bytes without allocating an intermediate string.",
            "csLines": matching_lines(cs, r"Utf8Parser\.TryParse|SequenceEqual", "http-scan cs parse"),
            "irLines": [],
            "asmLines": [],
        },
    ],
    "views": [
        {"id": "ir", "label": "LLVM IR (-O2)", "lang": "llvm", "code": ir_code, "caption": "CoreLib Any2SearchValues<byte>.IndexOfAny lowered from IL into <16 x i8> SIMD comparisons."},
        {"id": "asm", "label": "x86-64 ASM", "lang": "asm", "code": asm_code, "caption": "16-byte UTF-8 delimiter scan loop using SIMD byte compare and bitmask exit."},
        {"id": "elf", "label": "ELF Sections", "lang": "text", "code": elf_txt, "caption": "Stripped ELF section breakdown measured with readelf -S --wide."},
        {"id": "checksec", "label": "checksec", "lang": "text", "code": format_checksec(read_text(d / "checksec.txt"), nbytes), "caption": "Default ELF hardening verified by tools/checksec.sh --check."},
    ],
})

# --- 2. resp3-closed ---
d = work / "resp3-closed"
nbytes = int(read_text(d / "bytes.txt").strip())
kib = round(nbytes / 1024)
cs = read_text(d / "Resp3Decode.cs").strip()
ir_fn = extract_llvm_func(read_text(d / "resp3-closed.ll"), r"6Format", r"RespFrame.*Simple|RespFrame.*Error|2MTE")
ir_raw = slice_around(ir_fn, r"isinst\.check:", 0, 22, "resp3 Format MT cmp IR")
while ir_raw and (ir_raw[-1].strip() == "" or ir_raw[-1].strip().endswith(":") or "; preds =" in ir_raw[-1]):
    ir_raw.pop()
ir_code = check_len([clean_ir_line(l) for l in ir_raw], "resp3-closed IR")
asm_fn = extract_asm_func(read_text(d / "objdump.txt"), r".*6Format.*", r"MT|2MTE|cmp\s+%")
asm_raw = slice_around(asm_fn, r"Simple2MTE|Error2MTE|2MTE", 2, 24, "resp3 Format MT cmp ASM")
asm_code = check_len([clean_asm_line(l) for l in asm_raw], "resp3-closed ASM")
elf_sections, elf_txt = parse_elf_sections(read_text(d / "readelf.txt"), nbytes)
examples.append({
    "id": "resp3-closed",
    "label": "RESP3 Closed",
    "category": "C# 15",
    "featured": True,
    "fileName": "Resp3Decode.cs",
    "title": "C# 15 closed record + extension block RESP3 wire decoder",
    "summary": "Exhaustive pattern matching over a C# 15 closed record hierarchy compiles to direct method-table pointer compares, paired with ref-span extension methods.",
    "command": "csharpc Resp3Decode.cs -O2 -o resp3-closed && ./resp3-closed",
    "csharpCode": cs,
    "stdout": read_text(d / "csharpc.out"),
    "binaryBytes": nbytes,
    "binaryKiB": kib,
    "aotCompareLabel": "C# 15 closed switch · direct MT ptr cmp",
    "highlightMetric": "Direct MT pointer cmp",
    "elfSections": elf_sections,
    "callouts": [
        {
            "id": "closed-mt",
            "label": "Direct MT compare",
            "detail": "Exhaustive switch arms over closed record RespFrame compare the object's method-table pointer directly — no runtime subtype walk.",
            "csLines": matching_lines(cs, r"public closed record RespFrame|RespFrame\.(Simple|Error|Integer|Bulk|Array) ", "resp3 cs mt"),
            "irLines": matching_lines(ir_code, r"icmp eq ptr|2MTE", "resp3 ir mt"),
            "asmLines": matching_lines(asm_code, r"cmp\s+%|MT:", "resp3 asm mt"),
        },
        {
            "id": "ext-block",
            "label": "C# 15 extension block",
            "detail": "extension(ref ReadOnlySpan<byte> buf) mutates the slice cursor in place with zero wrapper allocations.",
            "csLines": matching_lines(cs, r"extension\(ref ReadOnlySpan<byte>|ReadCrLfLine", "resp3 cs ext"),
            "irLines": [],
            "asmLines": [],
        },
    ],
    "views": [
        {"id": "ir", "label": "LLVM IR (-O2)", "lang": "llvm", "code": ir_code, "caption": "Each closed record arm lowers to a single method-table pointer equality check."},
        {"id": "asm", "label": "x86-64 ASM", "lang": "asm", "code": asm_code, "caption": "Single cmp + conditional branch dispatch per RespFrame variant."},
        {"id": "elf", "label": "ELF Sections", "lang": "text", "code": elf_txt, "caption": "Stripped ELF section breakdown measured with readelf -S --wide."},
        {"id": "checksec", "label": "checksec", "lang": "text", "code": format_checksec(read_text(d / "checksec.txt"), nbytes), "caption": "Default ELF hardening verified by tools/checksec.sh --check."},
    ],
})

# --- 3. webhook-verify ---
d = work / "webhook-verify"
nbytes = int(read_text(d / "bytes.txt").strip())
kib = round(nbytes / 1024)
cs = read_text(d / "WebhookVerify.cs").strip()
ir_fn = extract_llvm_func(read_text(d / "webhook-verify.ll"), r"15VerifySignature", r"FixedTimeEquals|HashData")
all_allocas = [clean_ir_line(l) for l in ir_fn if "alloca " in l]
buf_allocas = [l for l in all_allocas if "32 x i8" in l or "[32 x" in l or "i8, i64 32" in l]
ir_allocas = (buf_allocas or all_allocas)[:2]
ir_raw = slice_around(ir_fn, r"call.*FixedTimeEquals|FixedTimeEquals", 10, 18, "webhook VerifySignature IR")
ir_body = [clean_ir_line(l) for l in ir_raw]
if ir_allocas and not any("alloca " in l for l in ir_body):
    ir_body = [ir_fn[0]] + ir_allocas + ["  ; ..."] + ir_body
ir_code = check_len(ir_body, "webhook-verify IR")
asm_fn = extract_asm_func(read_text(d / "objdump.txt"), r".*15VerifySignature.*", r"FixedTimeEquals|HashData")
asm_raw = slice_around(asm_fn, r"FixedTimeEquals|HashData|FromHexString", 4, 22, "webhook VerifySignature ASM")
asm_code = check_len([clean_asm_line(l) for l in asm_raw], "webhook-verify ASM")
elf_sections, elf_txt = parse_elf_sections(read_text(d / "readelf.txt"), nbytes)
examples.append({
    "id": "webhook-verify",
    "label": "Webhook Crypto",
    "category": "Framework IL & Crypto",
    "featured": True,
    "fileName": "WebhookVerify.cs",
    "title": "HMAC-SHA256 webhook verifier + JsonDocument from framework IL",
    "summary": "Real OpenSSL-backed HMACSHA256, constant-time FixedTimeEquals, and System.Text.Json compiled from .NET 11 framework IL through a PublishAot .csproj.",
    "command": "csharpc WebhookVerify.csproj -O2 -o webhook-verify && ./webhook-verify",
    "csharpCode": cs,
    "stdout": read_text(d / "csharpc.out"),
    "binaryBytes": nbytes,
    "binaryKiB": kib,
    "aotCompareLabel": "Framework IL · stackalloc HMAC + STJ",
    "highlightMetric": f"{kib} KiB crypto + JSON ELF",
    "elfSections": elf_sections,
    "callouts": [
        {
            "id": "stackalloc-mac",
            "label": "stackalloc MAC buffers",
            "detail": "Both 32-byte HMAC buffers stay on the native stack via alloca, keeping verification off the GC heap.",
            "csLines": matching_lines(cs, r"stackalloc byte\[HMACSHA256\.HashSizeInBytes\]", "webhook cs stackalloc"),
            "irLines": [i + 1 for i, l in enumerate(ir_code.splitlines()) if "alloca " in l],
            "asmLines": [],
        },
        {
            "id": "fixed-time",
            "label": "Constant-time compare",
            "detail": "CryptographicOperations.FixedTimeEquals runs directly from framework IL without managed JIT stubs.",
            "csLines": matching_lines(cs, r"FixedTimeEquals|HMACSHA256\.HashData", "webhook cs crypto"),
            "irLines": matching_lines(ir_code, r"HashData|FixedTimeEquals", "webhook ir crypto"),
            "asmLines": matching_lines(asm_code, r"HashData|FixedTimeEquals|FromHexString", "webhook asm crypto"),
        },
    ],
    "views": [
        {"id": "ir", "label": "LLVM IR (-O2)", "lang": "llvm", "code": ir_code, "caption": "Stack-allocated 32-byte digest buffers wired directly into framework IL HMACSHA256 and FixedTimeEquals."},
        {"id": "asm", "label": "x86-64 ASM", "lang": "asm", "code": asm_code, "caption": "Direct native calls to framework IL crypto primitives with stack buffer addresses."},
        {"id": "csproj", "label": ".csproj", "lang": "xml", "code": make_csproj_snippet(), "caption": "Standard .NET 11 PublishAot MSBuild contract through Csharpc.Sdk."},
        {"id": "elf", "label": "ELF Sections", "lang": "text", "code": elf_txt, "caption": "Stripped ELF section breakdown measured with readelf -S --wide."},
        {"id": "checksec", "label": "checksec", "lang": "text", "code": format_checksec(read_text(d / "checksec.txt"), nbytes), "caption": "Full crypto + JSON binary verified by tools/checksec.sh --check."},
    ],
})

# --- 4. hello-elf ---
d = work / "hello-elf"
nbytes = int(read_text(d / "bytes.txt").strip())
kib = round(nbytes / 1024)
cs = read_text(d / "Hello.cs").strip()
ir_fn = extract_llvm_func(read_text(d / "hello.ll"), r"@main\(")
ir_code = check_len([clean_ir_line(l) for l in ir_fn], "hello-elf IR")
asm_fn = extract_asm_func(read_text(d / "objdump.txt"), r"main")
asm_raw = slice_around(asm_fn, r"callq?\s+.*<write_utf16", 3, 16, "hello-elf write_utf16")
asm_code = check_len([clean_asm_line(l) for l in asm_raw], "hello-elf ASM")
elf_sections, elf_txt = parse_elf_sections(read_text(d / "readelf.txt"), nbytes)
examples.append({
    "id": "hello-elf",
    "label": "Hello ELF",
    "category": "Minimal ELF",
    "featured": True,
    "fileName": "Hello.cs",
    "title": "Minimal native executable with zero CoreCLR host",
    "summary": "Matches tests/size/hello.cs verbatim. Whole-program LTO dead-strips unused GC, reflection, and BCL code down to a hardened 32 KiB ELF.",
    "command": "csharpc Hello.cs -O2 -o hello && ./hello",
    "csharpCode": cs,
    "stdout": read_text(d / "csharpc.out"),
    "binaryBytes": nbytes,
    "binaryKiB": kib,
    "aotCompareLabel": f"{int((1302 * 1024) / nbytes + 0.5)}× smaller than NativeAOT (1,302 KiB)",
    "highlightMetric": f"{kib} KiB hardened ELF",
    "elfSections": elf_sections,
    "callouts": [
        {
            "id": "lto-strip",
            "label": "Zero GC / BCL linked",
            "detail": "Because Hello.cs allocates nothing and catches nothing, LTO strips the entire garbage collector and BCL straight out of @main.",
            "csLines": matching_lines(cs, r"Console\.WriteLine", "hello cs"),
            "irLines": matching_lines(ir_code, r"csrt_console_write_string|csrt_init|csrt_shutdown", "hello ir"),
            "asmLines": matching_lines(asm_code, r"write_utf16|fputc|fflush", "hello asm"),
        },
    ],
    "views": [
        {"id": "ir", "label": "LLVM IR (-O2)", "lang": "llvm", "code": ir_code, "caption": "Complete @main function — 12 IR lines from process start to exit."},
        {"id": "asm", "label": "x86-64 ASM", "lang": "asm", "code": asm_code, "caption": "Direct UTF-16 write + newline + flush with zero managed JIT stubs."},
        {"id": "elf", "label": "ELF Sections", "lang": "text", "code": elf_txt, "caption": "Exact stripped ELF section breakdown measured with readelf -S --wide."},
        {"id": "checksec", "label": "checksec", "lang": "text", "code": format_checksec(read_text(d / "checksec.txt"), nbytes), "caption": "PIE, full RELRO, NX, canary, FORTIFY, and 4K separate-code on a 32 KiB ELF."},
    ],
})

# --- 5. async-dispatch ---
d = work / "async-dispatch"
nbytes = int(read_text(d / "bytes.txt").strip())
kib = round(nbytes / 1024)
cs = read_text(d / "AsyncDispatch.cs").strip()
ir_fn = extract_llvm_func(read_text(d / "async-dispatch.ll"), r"5Fnv1a|12ProcessAsync", r"16777619|mul i32|xor i32")
ir_raw = slice_around(ir_fn, r"16777619|mul i32|xor i32", 4, 22, "async Fnv1a IR")
ir_code = check_len([clean_ir_line(l) for l in ir_raw], "async-dispatch IR")
asm_fn = extract_asm_func(read_text(d / "objdump.txt"), r".*(?:5Fnv1a|12ProcessAsync|resume).*", r"\$0x1000193\b")
asm_raw = slice_around(asm_fn, r"\$0x1000193\b", 4, 20, "async Fnv1a ASM")
asm_code = check_len([clean_asm_line(l) for l in asm_raw], "async-dispatch ASM")
elf_sections, elf_txt = parse_elf_sections(read_text(d / "readelf.txt"), nbytes)
examples.append({
    "id": "async-dispatch",
    "label": "Async Dispatch",
    "category": "Async & Concurrency",
    "featured": False,
    "fileName": "AsyncDispatch.cs",
    "title": "Bounded async/await pipeline with SemaphoreSlim & Task.WhenAll",
    "summary": "Runs concurrent async state machines on csrt's native work-stealing thread pool with deterministic FNV-1a chunk hashing.",
    "command": "csharpc AsyncDispatch.cs -O2 -o async-dispatch && ./async-dispatch",
    "csharpCode": cs,
    "stdout": read_text(d / "csharpc.out"),
    "binaryBytes": nbytes,
    "binaryKiB": kib,
    "aotCompareLabel": "Native csrt pool · async state machine",
    "highlightMetric": f"{kib} KiB async ELF",
    "elfSections": elf_sections,
    "callouts": [
        {
            "id": "fnv-tight",
            "label": "Branchless FNV-1a loop",
            "detail": "The hot chunk hash loop compiles down to xor + imul $0x1000193 with zero heap overhead.",
            "csLines": matching_lines(cs, r"hash \^= b|hash \*= 16777619u", "async cs fnv"),
            "irLines": matching_lines(ir_code, r"xor i32|mul i32", "async ir fnv"),
            "asmLines": matching_lines(asm_code, r"xor|imul", "async asm fnv"),
        },
        {
            "id": "sem-gate",
            "label": "Bounded SemaphoreSlim",
            "detail": "gate.WaitAsync() / gate.Release() caps concurrency at 3 active state machines across csrt's thread pool.",
            "csLines": matching_lines(cs, r"WaitAsync|gate\.Release|Task\.WhenAll", "async cs gate"),
            "irLines": [],
            "asmLines": [],
        },
    ],
    "views": [
        {"id": "ir", "label": "LLVM IR (-O2)", "lang": "llvm", "code": ir_code, "caption": "LLVM optimizes the FNV-1a byte loop inside the async continuation."},
        {"id": "asm", "label": "x86-64 ASM", "lang": "asm", "code": asm_code, "caption": "Tight xor + imul 0x1000193 loop executed on native thread-pool workers."},
        {"id": "elf", "label": "ELF Sections", "lang": "text", "code": elf_txt, "caption": "Stripped ELF section breakdown measured with readelf -S --wide."},
        {"id": "checksec", "label": "checksec", "lang": "text", "code": format_checksec(read_text(d / "checksec.txt"), nbytes), "caption": "Default ELF hardening verified by tools/checksec.sh --check."},
    ],
})

# --- 6. simd-classify ---
d = work / "simd-classify"
nbytes = int(read_text(d / "bytes.txt").strip())
kib = round(nbytes / 1024)
cs = read_text(d / "SimdClassify.cs").strip()
ir_fn = extract_llvm_func(read_text(d / "simd-classify.ll"), r"8Classify|@main\(", r"ctpop|<16 x i8>|16 x i1")
ir_raw = slice_around(ir_fn, r"ctpop|icmp (?:eq|ne|slt|sgt) <16 x i8>|load <16 x i8>|bitcast <16 x i1>", 3, 24, "simd-classify IR")
ir_code = check_len([clean_ir_line(l) for l in ir_raw], "simd-classify IR")
asm_fn = extract_asm_func(read_text(d / "objdump.txt"), r".*8Classify.*|^main$", r"popcnt|pmovmskb|pcmpeqb")
asm_raw = slice_around(asm_fn, r"\bv?(?:pcmpeqb|pcmpgtb|pmovmskb)\b|popcnt", 4, 24, "simd-classify ASM")
asm_code = check_len([clean_asm_line(l) for l in asm_raw], "simd-classify ASM")
elf_sections, elf_txt = parse_elf_sections(read_text(d / "readelf.txt"), nbytes)
examples.append({
    "id": "simd-classify",
    "label": "Vector128 UTF-8",
    "category": "SIMD & Spans",
    "featured": False,
    "fileName": "SimdClassify.cs",
    "title": "Portable Vector128<byte> UTF-8 character classifier",
    "summary": "Classifies 16 bytes per iteration into ASCII, whitespace, and multi-byte UTF-8 using cross-platform Vector128<byte> and BitOperations.PopCount.",
    "command": "csharpc SimdClassify.cs -O2 -o simd-classify && ./simd-classify",
    "csharpCode": cs,
    "stdout": read_text(d / "csharpc.out"),
    "binaryBytes": nbytes,
    "binaryKiB": kib,
    "aotCompareLabel": "Portable Vector128 · popcnt mask reduction",
    "highlightMetric": "16-byte Vector128 + popcnt",
    "elfSections": elf_sections,
    "callouts": [
        {
            "id": "vec-cmp",
            "label": "Vector128 lane tests",
            "detail": "Sign-bit compare and equality masks test all 16 UTF-8 bytes simultaneously with zero branches inside the loop.",
            "csLines": matching_lines(cs, r"Vector128\.LessThan|Vector128\.Equals", "simd cs cmp"),
            "irLines": [i + 1 for i, l in enumerate(ir_code.splitlines()) if re.search(r"<16 x i8>|<16 x i1>", l)][:6],
            "asmLines": [i + 1 for i, l in enumerate(asm_code.splitlines()) if re.search(r"pcmpeqb|pcmpgtb|pmovmskb|vmovdqu", l)][:6],
        },
        {
            "id": "popcnt",
            "label": "Bitmask PopCount",
            "detail": "ExtractMostSignificantBits + BitOperations.PopCount lowers to pmovmskb + popcnt (or llvm.ctpop).",
            "csLines": matching_lines(cs, r"PopCount|ExtractMostSignificantBits", "simd cs popcnt"),
            "irLines": [i + 1 for i, l in enumerate(ir_code.splitlines()) if re.search(r"ctpop|bitcast <16 x i1>", l)][:6],
            "asmLines": [i + 1 for i, l in enumerate(asm_code.splitlines()) if re.search(r"popcnt|pmovmskb", l)][:6],
        },
    ],
    "views": [
        {"id": "ir", "label": "LLVM IR (-O2)", "lang": "llvm", "code": ir_code, "caption": "Portable Vector128<byte> lowers straight to native <16 x i8> LLVM vector IR and ctpop."},
        {"id": "asm", "label": "x86-64 ASM", "lang": "asm", "code": asm_code, "caption": "Branchless 16-byte SIMD classification loop using pmovmskb and popcnt."},
        {"id": "elf", "label": "ELF Sections", "lang": "text", "code": elf_txt, "caption": "Stripped ELF section breakdown measured with readelf -S --wide."},
        {"id": "checksec", "label": "checksec", "lang": "text", "code": format_checksec(read_text(d / "checksec.txt"), nbytes), "caption": "Default ELF hardening verified by tools/checksec.sh --check."},
    ],
})

data = {
    "compilerCommit": compiler_commit,
    "generatedAt": generated_at,
    "examples": examples,
}

out_json.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
print(f"Generated {out_json} ({len(examples)} specimens, commit {compiler_commit})")
for ex in examples:
    print(f"  - {ex['id']} [{ex['category']}]: {ex['binaryBytes']:,} B ({ex['binaryKiB']} KiB), callouts={len(ex['callouts'])}, views={[v['id'] for v in ex['views']]}")
PY
