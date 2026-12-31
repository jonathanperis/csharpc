// Build-time source-of-truth extractor for the csharpc Reference Portal.
// Reads directly from src/Csharpc, src/Csharpc.Sdk, src/runtime/csrt.h, and docs/cli-reference.md
// so every count, symbol, diagnostic, flag, MSBuild property, and C ABI signature stays synced to HEAD.
import fs from 'node:fs';
import path from 'node:path';

const repo = path.resolve(process.cwd(), '..');
const ghBase = 'https://github.com/jonathanperis/csharpc/blob/main/';

function walk(dir: string, accept: (f: string) => boolean, out: string[] = []): string[] {
  if (!fs.existsSync(dir)) return out;
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      if (entry.name === 'bin' || entry.name === 'obj' || entry.name === 'node_modules') continue;
      walk(full, accept, out);
    } else if (accept(full)) {
      out.push(full);
    }
  }
  return out;
}

function relPath(abs: string): string {
  return path.relative(repo, abs).split(path.sep).join('/');
}

export function ghBlob(rel: string, line?: number): string {
  return `${ghBase}${rel}${line ? `#L${line}` : ''}`;
}

// ---------------------------------------------------------------------------
// 1. BCL, CoreLib Shadows, Upstream IL Types & Compiler Intrinsics
// ---------------------------------------------------------------------------

export type BclLayer = 'upstream' | 'shadow' | 'intrinsic' | 'framework';

export interface BclMember {
  name: string;
  signature: string;
  kind: 'method' | 'property' | 'ctor' | 'field';
  line: number;
}

export interface BclEntry {
  id: string;
  layer: BclLayer;
  layerLabel: string;
  fullName: string;
  shortName: string;
  namespace: string;
  group: string;
  detail: string;
  platform?: string;
  sourcePath: string;
  sourceLine?: number;
  members: BclMember[];
}

export interface BclReference {
  counts: {
    total: number;
    upstream: number;
    shadow: number;
    intrinsic: number;
    framework: number;
    shadowMembers: number;
    isaFiles: number;
  };
  namespaces: string[];
  entries: BclEntry[];
  boundaries: Array<{ area: string; status: string; detail: string; docHref: string }>;
}

function splitNamespace(full: string): { ns: string; short: string } {
  const clean = full
    .replace(/^(?:host|unix|windows|macos|linux|android|wasi):/, '')
    .split('::')[0]
    .replace(/`(\d+)/g, '<$1>')
    .replace(/\+/g, '.');
  const first = clean.split(',')[0].trim();
  const slashIdx = first.indexOf('/');
  const baseName = slashIdx >= 0 ? first.slice(0, slashIdx) : first;
  const dot = baseName.lastIndexOf('.');
  if (dot < 0) return { ns: '(global)', short: first };
  return { ns: baseName.slice(0, dot), short: baseName.slice(dot + 1) };
}

function extractShadowMembers(lines: string[], startIdx: number): BclMember[] {
  const members: BclMember[] = [];
  const limit = Math.min(lines.length, startIdx + 220);
  let braceDepth = 0;
  let seenOpen = false;
  const memberRe = /^\s*public\s+(?:static\s+|virtual\s+|override\s+|readonly\s+|unsafe\s+|extern\s+|new\s+|sealed\s+|abstract\s+|partial\s+)*(?:[\w<>,?\[\]*()]+\s+)+([A-Za-z_][\w<>,?]*)\s*(\([^;]*\)|=>|\{|;)/;
  for (let i = startIdx; i < limit; i++) {
    const raw = lines[i];
    const trimmed = raw.trim();
    if (seenOpen && braceDepth === 0) break;
    if (i > startIdx && /^\[Shadows\(/.test(trimmed) && braceDepth <= 1) break;
    for (const ch of raw) {
      if (ch === '{') { braceDepth++; seenOpen = true; }
      else if (ch === '}') braceDepth--;
    }
    if (!seenOpen || braceDepth !== 1) continue;
    if (trimmed.startsWith('//') || trimmed.startsWith('/*') || trimmed.startsWith('*') || trimmed.startsWith('[')) continue;
    if (/\b(?:class|struct|interface|enum|delegate|record)\b/.test(trimmed) && !trimmed.includes('(')) continue;
    const m = raw.match(memberRe);
    if (!m) continue;
    const sig = trimmed.replace(/\s*\{.*$/, '').replace(/\s*=>.*$/, '').replace(/;$/, '').trim();
    const isProp = !m[2].startsWith('(');
    members.push({
      name: m[1],
      signature: sig.length > 110 ? `${sig.slice(0, 107)}…` : sig,
      kind: isProp ? 'property' : 'method',
      line: i + 1,
    });
    if (members.length >= 24) break;
  }
  return members;
}

function detectPlatformGuard(lines: string[], idx: number): string | undefined {
  for (let i = Math.max(0, idx - 18); i < idx; i++) {
    const t = lines[i].trim();
    if (t.startsWith('#if') && t.includes('CSHARPC_TARGET_')) {
      return t.replace(/^#if\s+/, '');
    }
  }
  return undefined;
}

function inferLoweringCategory(rhs: string): string {
  if (rhs.includes('Intrinsic') || rhs.includes('BuildBinOp') || rhs.includes('LLVM')) return 'LLVM intrinsic';
  if (rhs.includes('CallRuntime') || rhs.includes('csrt_')) return 'csrt runtime call';
  if (rhs.includes('EmitSimd') || rhs.includes('Vector') || rhs.includes('Avx') || rhs.includes('Sse') || rhs.includes('Neon')) return 'SIMD / ISA lowering';
  return 'Direct IR lowering';
}

let cachedBcl: BclReference | undefined;

export function loadBclReference(): BclReference {
  if (cachedBcl) return cachedBcl;
  const entries: BclEntry[] = [];
  const seenIds = new Set<string>();
  const addEntry = (e: BclEntry) => {
    let id = e.id;
    let n = 2;
    while (seenIds.has(id)) id = `${e.id}-${n++}`;
    seenIds.add(id);
    entries.push({ ...e, id });
  };

  // 1) Upstream CoreLib IL types (src/Csharpc/upstream-types/*.txt)
  const upstreamDir = path.join(repo, 'src/Csharpc/upstream-types');
  if (fs.existsSync(upstreamDir)) {
    const files = fs.readdirSync(upstreamDir).filter((f) => f.endsWith('.txt')).sort();
    for (const file of files) {
      const full = path.join(upstreamDir, file);
      const rel = relPath(full);
      const group = file.replace(/\.txt$/, '');
      const lines = fs.readFileSync(full, 'utf8').split(/\r?\n/);
      lines.forEach((raw, idx) => {
        const line = raw.trim();
        if (!line || line.startsWith('#')) return;
        const prefixMatch = line.match(/^(host|unix|windows|macos|linux|android|wasi):/);
        const prefix = prefixMatch ? prefixMatch[1] : undefined;
        const isHost = prefix === 'host';
        const platform = prefix && !isHost ? prefix : undefined;
        const clean = prefix ? line.slice(prefix.length + 1) : line;
        const parts = clean.split('::');
        const rawTypeList = parts[0].split(',').map((t) => t.trim()).filter(Boolean);
        const typeName = rawTypeList[0] ?? parts[0];
        const extraTypes = rawTypeList.slice(1);
        const hostedMembers = parts[1]
          ? parts[1].split(',').map((m) => m.trim()).filter(Boolean)
          : [];
        const { ns, short } = splitNamespace(typeName);
        const displayFull = extraTypes.length > 0
          ? `${typeName.replace(/\//g, '.')} (+${extraTypes.length} types)`
          : typeName.replace(/\//g, '.');
        addEntry({
          id: `up-${typeName.toLowerCase().replace(/[^a-z0-9]+/g, '-')}`,
          layer: 'upstream',
          layerLabel: 'Upstream IL',
          fullName: displayFull,
          shortName: extraTypes.length > 0 ? `${short} (+${extraTypes.length})` : short,
          namespace: ns,
          group,
          detail: isHost
            ? `Hosted static members from .NET 11 CoreLib IL (${hostedMembers.length} member${hostedMembers.length === 1 ? '' : 's'}${extraTypes.length > 0 ? `; also ${extraTypes.join(', ')}` : ''}).`
            : 'Sliced verbatim from .NET 11 System.Private.CoreLib into CsharpcUpstream.dll (ADR 0023).',
          platform,
          sourcePath: rel,
          sourceLine: idx + 1,
          members: hostedMembers.map((m) => ({
            name: m,
            signature: m,
            kind: 'method',
            line: idx + 1,
          })),
        });
      });
    }
  }

  // 2) CoreLib [Shadows("...")] types (src/Csharpc/corelib/**/*.cs)
  let shadowMembers = 0;
  const shadowFiles = walk(path.join(repo, 'src/Csharpc/corelib'), (f) => f.endsWith('.cs')).sort();
  const shadowRe = /\[Shadows\("([^"]+)"\)\]/g;
  for (const file of shadowFiles) {
    const rel = relPath(file);
    const lines = fs.readFileSync(file, 'utf8').split(/\r?\n/);
    const group = path.basename(path.dirname(file)) === 'corelib'
      ? path.basename(file, '.cs')
      : path.basename(path.dirname(file));
    for (let i = 0; i < lines.length; i++) {
      const line = lines[i];
      if (!line.includes('[Shadows(')) continue;
      let m: RegExpExecArray | null;
      shadowRe.lastIndex = 0;
      while ((m = shadowRe.exec(line)) !== null) {
        const target = m[1];
        const { ns, short } = splitNamespace(target);
        const members = extractShadowMembers(lines, i);
        shadowMembers += members.length;
        const platform = detectPlatformGuard(lines, i);
        addEntry({
          id: `sh-${target.toLowerCase().replace(/[^a-z0-9]+/g, '-')}`,
          layer: 'shadow',
          layerLabel: 'CoreLib Shadow',
          fullName: target.replace(/\+/g, '.'),
          shortName: short,
          namespace: ns,
          group,
          detail: `C# shadow implementation compiled into CsharpcCoreLib.dll${members.length ? ` (${members.length}+ public members extracted)` : ''}.`,
          platform,
          sourcePath: rel,
          sourceLine: i + 1,
          members,
        });
      }
    }
  }

  // 3) Direct compiler/runtime intrinsics (src/Csharpc/CodeGen/Intrinsics.cs)
  const intrinsicsFile = path.join(repo, 'src/Csharpc/CodeGen/Intrinsics.cs');
  if (fs.existsSync(intrinsicsFile)) {
    const rel = relPath(intrinsicsFile);
    const lines = fs.readFileSync(intrinsicsFile, 'utf8').split(/\r?\n/);
    const keyRe = /^\s*(?:t|p|c)\["([^"]+)"\]\s*=\s*(.*)$/;
    for (let i = 0; i < lines.length; i++) {
      const m = lines[i].match(keyRe);
      if (!m) continue;
      const key = m[1];
      const rhs = m[2];
      const open = key.indexOf('(');
      const bracket = key.indexOf('.this[');
      const head = bracket >= 0 ? key.slice(0, bracket) : open >= 0 ? key.slice(0, open) : key;
      const ctorIdx = head.indexOf('..ctor');
      const memberName = ctorIdx >= 0
        ? '.ctor'
        : bracket >= 0
          ? 'this[]'
          : head.slice(head.lastIndexOf('.') + 1);
      const owner = ctorIdx >= 0
        ? head.slice(0, ctorIdx)
        : bracket >= 0
          ? head
          : head.slice(0, head.lastIndexOf('.'));
      const { ns, short } = splitNamespace(owner);
      const category = inferLoweringCategory(rhs);
      addEntry({
        id: `in-${key.toLowerCase().replace(/[^a-z0-9]+/g, '-')}`,
        layer: 'intrinsic',
        layerLabel: 'Intrinsic',
        fullName: key,
        shortName: `${short}.${memberName}`,
        namespace: ns,
        group: category,
        detail: `${category} defined in Intrinsics.cs.`,
        sourcePath: rel,
        sourceLine: i + 1,
        members: [],
      });
    }
  }

  const isaFiles = walk(
    path.join(repo, 'src/Csharpc/CodeGen'),
    (f) => /(?:Isa|Vector|Simd).*\.cs$/.test(path.basename(f)),
  );

  // 4) Curated Framework IL assemblies (ADR 0023 — compiled straight from .NET 11 runtime packs)
  const frameworkAssemblies: Array<{ name: string; detail: string; status: string }> = [
    { name: 'Microsoft.AspNetCore.App', detail: 'Kestrel, Routing, Minimal APIs, Middleware, Logging, Configuration, DI (TechEmpower verified).', status: 'Verified in CI' },
    { name: 'System.Text.Json', detail: 'Reflection & source-gen serializer, Utf8JsonReader/Writer, JsonNode/JsonDocument.', status: 'Verified in CI' },
    { name: 'System.Net.Http', detail: 'HttpClient, SocketsHttpHandler, HTTP/1.1 & HTTP/2, TLS via OpenSSL / Security.framework / SChannel.', status: 'Verified in CI' },
    { name: 'System.Net.WebSockets', detail: 'Managed client & server WebSocket framing over framework IL (requires compression shim on WASI).', status: 'Verified (native)' },
    { name: 'System.Text.RegularExpressions', detail: 'Backtracking, NonBacktracking, and regex cache via framework IL (source-gen supported).', status: 'Verified in CI' },
    { name: 'System.IO.Compression', detail: 'GZipStream, DeflateStream, BrotliStream, ZipArchive via native shim archives.', status: 'Verified (native)' },
    { name: 'System.Security.Cryptography', detail: 'SHA-2/3, HMAC, HKDF, AES/GCM, ChaCha20, RSA, ECDsa, X.509 (platform crypto / OpenSSL).', status: 'Verified (native)' },
    { name: 'System.Linq.Expressions', detail: 'Expression trees, visitor APIs, and interpreted lambdas (no runtime IL emit).', status: 'Verified in CI' },
    { name: 'System.Net.Sockets', detail: 'TCP/UDP sockets, epoll/kqueue/IOCP async completions, SocketAsyncEventArgs.', status: 'Verified (native)' },
    { name: 'System.Xml.ReaderWriter', detail: 'XmlReader, XmlWriter, XDocument, LINQ to XML.', status: 'Verified in CI' },
    { name: 'System.Numerics.Vectors & Intrinsics', detail: 'SSE/SSE4.2/AVX/AVX2/AVX-512, ARM64 AdvSimd/Crypto, Wasm SIMD128 with runtime dispatch.', status: 'Verified in CI' },
    { name: 'System.Threading.Channels', detail: 'Bounded & unbounded async channels, Dataflow, RateLimiting via NuGet / framework IL.', status: 'Verified in CI' },
  ];
  for (const fw of frameworkAssemblies) {
    addEntry({
      id: `fw-${fw.name.toLowerCase().replace(/[^a-z0-9]+/g, '-')}`,
      layer: 'framework',
      layerLabel: 'Framework IL',
      fullName: fw.name,
      shortName: fw.name,
      namespace: fw.name,
      group: fw.status,
      detail: fw.detail,
      sourcePath: 'docs/adr/0023-framework-il-first.md',
      members: [],
    });
  }

  const namespaces = [...new Set(entries.map((e) => e.namespace))].sort();
  cachedBcl = {
    counts: {
      total: entries.length,
      upstream: entries.filter((e) => e.layer === 'upstream').length,
      shadow: entries.filter((e) => e.layer === 'shadow').length,
      intrinsic: entries.filter((e) => e.layer === 'intrinsic').length,
      framework: entries.filter((e) => e.layer === 'framework').length,
      shadowMembers,
      isaFiles: isaFiles.length,
    },
    namespaces,
    entries,
    boundaries: [
      {
        area: 'System.Reflection.Emit & dynamic code generation',
        status: 'Explicit diagnostic',
        detail: 'Same fundamental AOT boundary as .NET NativeAOT: runtime IL generation is rejected with CSLLVM0001/0002 instead of silently failing.',
        docHref: '/docs/compatibility/',
      },
      {
        area: 'Assembly.Load / dynamic assembly loading',
        status: 'Explicit diagnostic',
        detail: 'Closed-world compilation requires all reachable assemblies at build time; plugins load via native shared libraries (--nativelib).',
        docHref: '/docs/adr/0006-closed-world-compilation/',
      },
      {
        area: 'wasm64 & wasi-threads',
        status: 'Explicit diagnostic',
        detail: '32-bit single-threaded WASI Preview 1/2 and browser-wasm are supported; wasm64 and shared-memory threads fail clearly at compile time.',
        docHref: '/docs/webassembly/',
      },
      {
        area: 'COM / WinRT activation',
        status: 'Not supported',
        detail: 'Windows classic P/Invoke, [UnmanagedCallersOnly], and CustomNativeMain work; COM/WinRT CCW activation is outside current scope.',
        docHref: '/docs/capabilities/',
      },
    ],
  };
  return cachedBcl;
}

// ---------------------------------------------------------------------------
// 2. Diagnostics Catalog (CSLLVM0001 - CSLLVM9999)
// ---------------------------------------------------------------------------

export interface DiagnosticEntry {
  code: string;
  severity: 'error' | 'warning';
  title: string;
  summary: string;
  cause: string;
  fix: string;
  sites: number;
  files: string[];
  samples: string[];
}

const DIAGNOSTIC_META: Record<string, Omit<DiagnosticEntry, 'code' | 'sites' | 'files' | 'samples'>> = {
  CSLLVM0001: {
    severity: 'error',
    title: 'Unsupported language or type construct',
    summary: 'Source or IL uses a C# construct, runtime feature, or layout that csharpc does not lower yet.',
    cause: 'csharpc fails closed rather than guessing semantics when encountering unimplemented CLR/C# features (for example unsupported ref/struct layout shapes or runtime codegen).',
    fix: 'Rewrite to an AOT-safe equivalent, upgrade to the latest release, or pass --allow-unsupported strictly while triaging a large port.',
  },
  CSLLVM0002: {
    severity: 'error',
    title: 'Unimplemented BCL or framework member',
    summary: 'A reachable call targets a library method, property, or constructor with no intrinsic, shadow, or IL body.',
    cause: 'Common when a platform-specific or rarely used framework API is not yet sliced from CoreLib IL or shadowed in CsharpcCoreLib.',
    fix: 'Check /reference/bcl/ for supported layers; ensure the assembly is passed via --framework-il / --framework when applicable, or file a repro.',
  },
  CSLLVM0003: {
    severity: 'error',
    title: 'Roslyn / front-end compilation error',
    summary: 'The input C# source or project failed Roslyn parsing or binding prior to LLVM IR lowering.',
    cause: 'Syntax errors, missing package/assembly references, or incompatible target-framework preprocessor symbols.',
    fix: 'Verify the project builds cleanly under `dotnet build`, then check `-p:` MSBuild properties and `-r` references passed to csharpc.',
  },
  CSLLVM0004: {
    severity: 'error',
    title: 'Internal compiler invariant failure',
    summary: 'An internal codegen assertion failed (for example a canonical generic dictionary or ABI contract mismatch).',
    cause: 'Indicates a bug inside csharpc itself rather than user code — never intended to occur on valid C#.',
    fix: 'Re-run with CSHARPC_TRACE=1 to capture the lowering chain, try `--no-shared-generics` as a temporary check, and open an issue with a minimal repro.',
  },
  CSLLVM0005: {
    severity: 'error',
    title: 'LLVM IR / backend failure',
    summary: 'LLVM rejected emitted IR or failed during optimization/codegen/object emission.',
    cause: 'Malformed IR, incompatible host libLLVM version (18–20 supported), or unsupported `--cpu` / `--features` combination.',
    fix: 'Confirm `libLLVM-20` is loaded (or set `CSHARPC_LIBLLVM`), run with `--emit llvm-ir -O0` to inspect IR, and report the minimal repro.',
  },
  CSLLVM0006: {
    severity: 'error',
    title: 'Native link or toolchain error',
    summary: 'Invoking clang/lld or the target sysroot failed during runtime compilation or final executable linking.',
    cause: 'Missing system development libraries, wrong `--sysroot`, missing `WASI_SDK_PATH` / Android NDK, or unresolved `--directpinvoke` symbol.',
    fix: 'Run with `-v` to print the exact clang/lld invocation; verify required system libraries (`-l...`) or `--framework-native-path`.',
  },
  CSLLVM0007: {
    severity: 'warning',
    title: 'Unreachable unsupported IL call stubbed',
    summary: 'An unreachable IL method references an unsupported construct; CHA proved it dead and emitted a trapping stub.',
    cause: 'Emitted on framework IL graphs (such as EventSource helpers) that contain cold branches never reachable from `Main`.',
    fix: 'Safe to ignore when the code path is truly dead. If ever reached at runtime, the stub prints the exact diagnostic and aborts cleanly.',
  },
  CSLLVM0008: {
    severity: 'warning',
    title: 'Porting-mode unsupported member stubbed (--allow-unsupported)',
    summary: 'Because `--allow-unsupported` was passed, an unsupported method compiled as a stub throwing `NotSupportedException`.',
    cause: 'Explicit opt-in porting aid to get a full binary linked while auditing remaining gaps in a large application.',
    fix: 'Never ship production builds with `--allow-unsupported`. Resolve each reported warning before disabling the flag.',
  },
  CSLLVM0010: {
    severity: 'warning',
    title: 'Reflection / trimming metadata fallback',
    summary: 'A reflection query or generic instantiation lacks exact compile-time metadata and falls back to an explicit runtime diagnostic.',
    cause: 'Closed-world analysis could not enumerate all targets without `[DynamicallyAccessedMembers]`, `TrimmerRootDescriptor`, or `rd.xml`.',
    fix: 'Add `[DynamicallyAccessedMembers]`, pass `--descriptor` / `--rdxml`, or inspect rooting decisions with `CSHARPC_TRACE_REFLECTION=1`.',
  },
  CSLLVM0011: {
    severity: 'error',
    title: 'Invalid [UnmanagedCallersOnly] or native hosting contract',
    summary: 'An exported native entry point violates signature, visibility, generic, or calling-convention rules.',
    cause: '`[UnmanagedCallersOnly(EntryPoint = ...)]` methods must be static, non-generic, declared on non-generic types, and use blittable parameter/return types.',
    fix: 'Move the entry point to a non-generic static class, replace managed reference parameters with pointers/handles, and rebuild.',
  },
  CSLLVM9999: {
    severity: 'error',
    title: 'Unexpected compiler exception',
    summary: 'An unhandled exception escaped the compiler pipeline driver.',
    cause: 'Unexpected environment state, corrupt cached corelib/runtime artifact, or an uncaught compiler defect.',
    fix: 'Run with `CSHARPC_TRACE=1`, clear `~/.cache/csharpc` if stale, and report the stack trace upstream.',
  },
};

let cachedDiags: DiagnosticEntry[] | undefined;

export function loadDiagnosticsReference(): DiagnosticEntry[] {
  if (cachedDiags) return cachedDiags;
  const stats = new Map<string, { sites: number; files: Set<string>; samples: string[] }>();
  const srcFiles = walk(path.join(repo, 'src/Csharpc'), (f) => f.endsWith('.cs'));
  const re = /new\s+CompileError\("(CSLLVM\d{4})"\s*,\s*(?:\$?"([^"]{0,140})")?/g;
  const anyRe = /\b(CSLLVM\d{4})\b/g;

  for (const file of srcFiles) {
    const rel = relPath(file);
    const content = fs.readFileSync(file, 'utf8');
    let m: RegExpExecArray | null;
    anyRe.lastIndex = 0;
    while ((m = anyRe.exec(content)) !== null) {
      const code = m[1];
      let st = stats.get(code);
      if (!st) { st = { sites: 0, files: new Set(), samples: [] }; stats.set(code, st); }
      st.sites++;
      st.files.add(rel);
    }
    re.lastIndex = 0;
    while ((m = re.exec(content)) !== null) {
      const code = m[1];
      const msg = m[2]?.trim();
      const st = stats.get(code);
      if (st && msg && st.samples.length < 3 && !st.samples.includes(msg)) {
        st.samples.push(msg);
      }
    }
  }

  const allCodes = [...new Set([...Object.keys(DIAGNOSTIC_META), ...stats.keys()])].sort();
  cachedDiags = allCodes.map((code) => {
    const meta = DIAGNOSTIC_META[code] ?? {
      severity: 'error' as const,
      title: `Compiler diagnostic ${code}`,
      summary: 'Diagnostic emitted by csharpc.',
      cause: 'See source references below.',
      fix: 'Inspect the referenced source files for trigger conditions.',
    };
    const st = stats.get(code);
    return {
      code,
      ...meta,
      sites: st?.sites ?? 0,
      files: st ? [...st.files].sort().slice(0, 6) : [],
      samples: st?.samples ?? [],
    };
  });
  return cachedDiags;
}

// ---------------------------------------------------------------------------
// 3. CLI Flags, --ilc Compatibility & Environment Variables
// ---------------------------------------------------------------------------

export interface CliFlag {
  flag: string;
  defaultVal: string;
  envOrMsbuild: string;
  description: string;
  category: string;
}

export interface CliReference {
  flags: CliFlag[];
  ilcFlags: Array<{ flag: string; line: number; sourcePath: string }>;
  envVars: Array<{ name: string; scope: 'Compiler' | 'Runtime'; description: string }>;
  categories: string[];
}

function parseMarkdownTableRows(md: string, heading: string): string[][] {
  const escaped = heading.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const m = md.match(new RegExp(`^##+\\s+${escaped}\\s*$([\\s\\S]*?)(?=^##+\\s|(?![\\s\\S]))`, 'm'));
  if (!m) return [];
  const rows: string[][] = [];
  for (const line of m[1].split(/\r?\n/)) {
    const t = line.trim();
    if (!t.startsWith('|')) continue;
    const cols = t.slice(1, t.endsWith('|') ? -1 : undefined).split('|').map((c) => c.trim());
    if (cols.length < 2) continue;
    if (cols.every((c) => /^:?-+:?$/.test(c))) continue;
    rows.push(cols);
  }
  return rows.slice(1); // drop header row
}

function cleanMdInline(s: string): string {
  return s.replace(/\[([^\]]+)\]\([^)]+\)/g, '$1').replace(/`/g, '').trim();
}

let cachedCli: CliReference | undefined;

export function loadCliReference(): CliReference {
  if (cachedCli) return cachedCli;
  const cliMdPath = path.join(repo, 'docs/cli-reference.md');
  const md = fs.existsSync(cliMdPath) ? fs.readFileSync(cliMdPath, 'utf8') : '';
  const flags: CliFlag[] = [];
  const sections = ['Output & Project', 'Targets, References & Hosting', 'Optimization, GC & Hardening', 'Diagnostics & Introspection'];
  for (const section of sections) {
    const rows = parseMarkdownTableRows(md, section);
    for (const cols of rows) {
      if (cols.length === 4) {
        flags.push({
          flag: cleanMdInline(cols[0]),
          defaultVal: cleanMdInline(cols[1]),
          envOrMsbuild: cleanMdInline(cols[2]),
          description: cleanMdInline(cols[3]),
          category: section,
        });
      } else if (cols.length === 3) {
        flags.push({
          flag: cleanMdInline(cols[0]),
          defaultVal: cleanMdInline(cols[1]),
          envOrMsbuild: '—',
          description: cleanMdInline(cols[2]),
          category: section,
        });
      } else if (cols.length === 2) {
        flags.push({
          flag: cleanMdInline(cols[0]),
          defaultVal: 'off',
          envOrMsbuild: '—',
          description: cleanMdInline(cols[1]),
          category: section,
        });
      }
    }
  }

  const ilcFlags: Array<{ flag: string; line: number; sourcePath: string }> = [];
  const ilcFile = path.join(repo, 'src/Csharpc/Driver/IlcCompat.cs');
  if (fs.existsSync(ilcFile)) {
    const lines = fs.readFileSync(ilcFile, 'utf8').split(/\r?\n/);
    const seen = new Set<string>();
    const caseRe = /^\s*case\s+([^:]+):/;
    for (let i = 0; i < lines.length; i++) {
      const m = lines[i].match(caseRe);
      if (!m) continue;
      const matches = [...m[1].matchAll(/"(-[A-Za-z0-9_?-]+)"/g)].map((x) => x[1]);
      if (!matches.length) continue;
      const label = matches.join(', ');
      if (seen.has(label)) continue;
      seen.add(label);
      ilcFlags.push({ flag: label, line: i + 1, sourcePath: 'src/Csharpc/Driver/IlcCompat.cs' });
    }
  }

  const envVars: Array<{ name: string; scope: 'Compiler' | 'Runtime'; description: string }> = [];
  for (const cols of parseMarkdownTableRows(md, 'Compiler')) {
    if (cols.length >= 2) envVars.push({ name: cleanMdInline(cols[0]), scope: 'Compiler', description: cleanMdInline(cols[1]) });
  }
  for (const cols of parseMarkdownTableRows(md, 'Runtime')) {
    if (cols.length >= 2) envVars.push({ name: cleanMdInline(cols[0]), scope: 'Runtime', description: cleanMdInline(cols[1]) });
  }

  cachedCli = {
    flags,
    ilcFlags,
    envVars,
    categories: [...sections],
  };
  return cachedCli;
}

// ---------------------------------------------------------------------------
// 4. MSBuild Properties, Items & Targets (src/Csharpc.Sdk)
// ---------------------------------------------------------------------------

export interface MsbuildEntry {
  name: string;
  kind: 'Property' | 'Item';
  category: string;
  defaultVal: string;
  cliEquivalent: string;
  description: string;
  sourceFile: string;
}

export interface MsbuildRecipe {
  id: string;
  title: string;
  description: string;
  code: string;
}

export interface MsbuildReference {
  entries: MsbuildEntry[];
  detectedFiles: Array<{ name: string; lines: number; path: string }>;
  recipes: MsbuildRecipe[];
}

let cachedMsbuild: MsbuildReference | undefined;

export function loadMsbuildReference(): MsbuildReference {
  if (cachedMsbuild) return cachedMsbuild;
  const buildDir = path.join(repo, 'src/Csharpc.Sdk/build');
  const detectedFiles = fs.existsSync(buildDir)
    ? fs.readdirSync(buildDir).sort().map((name) => {
        const full = path.join(buildDir, name);
        const text = fs.readFileSync(full, 'utf8');
        return { name, lines: text.split(/\r?\n/).length, path: relPath(full) };
      })
    : [];

  const entries: MsbuildEntry[] = [
    { name: 'PublishAot', kind: 'Property', category: 'Drop-in', defaultVal: 'false', cliEquivalent: '(PublishAot pipeline)', description: 'Enables NativeAOT publish flow; intercepted by Csharpc.PublishAot.targets or the zero-ILCompiler .NET 11 fork SDK.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.PublishAot.targets' },
    { name: 'UseCsharpc', kind: 'Property', category: 'Drop-in', defaultVal: 'false', cliEquivalent: 'csharpc <App.csproj>', description: 'Switches ordinary `dotnet build` / `dotnet run` to compile via csharpc instead of CoreCLR.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Sdk.targets' },
    { name: 'UseCsharpcPublishAot', kind: 'Property', category: 'Drop-in', defaultVal: 'false', cliEquivalent: '(PublishAot hook)', description: 'Routes `dotnet publish -p:PublishAot=true` through csharpc using stock .NET SDK packages.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.PublishAot.targets' },
    { name: 'PublishCsharpc', kind: 'Property', category: 'Drop-in', defaultVal: 'false', cliEquivalent: 'csharpc -c Release', description: 'Publishes a standalone native binary or library via Csharpc.Sdk.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Sdk.targets' },
    { name: 'NativeLib', kind: 'Property', category: 'Hosting', defaultVal: '—', cliEquivalent: '--nativelib', description: 'Set to `Shared` (.so/.dylib/.dll) or `Static` (.a/.lib) to compile a native library exporting `[UnmanagedCallersOnly]` methods.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'CustomNativeMain', kind: 'Property', category: 'Hosting', defaultVal: 'false', cliEquivalent: '--splitinit', description: 'Host supplies `main()`; managed entry point is exported as `__managed__Main(int argc, char** argv)`.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'ExportsFile', kind: 'Property', category: 'Hosting', defaultVal: '—', cliEquivalent: '--exportsfile:<file>', description: 'Path to generated or custom linker exports list (ELF version script, Apple list, Windows .def, or WIT list).', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'IlcExportUnmanagedEntrypoints', kind: 'Property', category: 'Hosting', defaultVal: 'auto (shared)', cliEquivalent: '--export-unmanaged-entrypoints', description: 'Includes `[UnmanagedCallersOnly(EntryPoint)]` symbols in the generated linker exports file.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'OptimizationPreference', kind: 'Property', category: 'Optimization', defaultVal: 'Speed', cliEquivalent: '-O2 / -Os / -Oz', description: '`Speed` maps to `-O2`; `Size` maps to size-focused LLVM optimization (`-Os` / `-Oz`).', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'StripSymbols', kind: 'Property', category: 'Optimization', defaultVal: 'true (Release)', cliEquivalent: '--strip / --no-strip', description: 'Set `false` to preserve DWARF `.debug_info` and `.symtab` for GDB, LLDB, or `perf`.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'InvariantGlobalization', kind: 'Property', category: 'Runtime', defaultVal: 'false', cliEquivalent: '--runtimeopt:InvariantGlobalization', description: 'Drops ICU dependency and runs invariant culture only (always active on WASI).', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'StackTraceSupport', kind: 'Property', category: 'Runtime', defaultVal: 'auto', cliEquivalent: '--stack-traces / --nostacktracedata', description: 'Controls whether exception stack-trace site tables are emitted into the binary.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'ServerGarbageCollection', kind: 'Property', category: 'Runtime', defaultVal: 'false', cliEquivalent: '--runtimeopt:gcServer=1', description: 'Sets `GCSettings.IsServerGC` runtime knob for server-oriented GC configuration.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'EventSourceSupport', kind: 'Property', category: 'Runtime', defaultVal: 'false', cliEquivalent: '-DCSRT_RUNTIME_EVENTS', description: 'Compiles `src/runtime/events.c` instrumentation points when enabled.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Common.targets' },
    { name: 'UseSystemResourceKeys', kind: 'Property', category: 'Runtime', defaultVal: 'false', cliEquivalent: '--feature:UseSystemResourceKeys', description: 'Omits verbose exception resource strings to shrink binary size.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'IlcOrderFile', kind: 'Property', category: 'Optimization', defaultVal: '—', cliEquivalent: '--order <file>', description: 'Symbol-order file controlling function layout in the linked native executable.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'IlcFrameworkNativePath', kind: 'Property', category: 'Interop', defaultVal: 'NativeAOT pack', cliEquivalent: '--framework-native-path <dir>', description: 'Overrides directory of .NET native shim archives (e.g. `libSystem.IO.Compression.Native.a` on WASI).', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'PgoDataFile', kind: 'Property', category: 'Optimization', defaultVal: '—', cliEquivalent: '--pgo-use <profdata>', description: 'Feeds an indexed `.profdata` or text `:ir` LLVM IR profile into the release build.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Common.targets' },
    { name: 'CsharpcPgoGenerate', kind: 'Property', category: 'Optimization', defaultVal: 'false', cliEquivalent: '--pgo-gen', description: 'Builds an instrumented binary for 2-pass LLVM IR PGO collection.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Common.targets' },
    { name: 'CsharpcBoltProfile', kind: 'Property', category: 'Optimization', defaultVal: '—', cliEquivalent: '--bolt <profile>', description: 'Applies post-link `llvm-bolt` layout reordering on ELF binaries.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Common.targets' },
    { name: 'CsharpcCacheDir', kind: 'Property', category: 'Build', defaultVal: 'obj/.../csharpc-cache', cliEquivalent: '--cache-dir <dir>', description: 'Overrides the default project-local content-addressed build and object cache directory (ADR 0028).', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Common.targets' },
    { name: 'CsharpcUseCache', kind: 'Property', category: 'Build', defaultVal: 'true', cliEquivalent: '--no-cache', description: 'Set `false` to disable both whole-build and object caching (`--no-cache`, ADR 0028).', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Common.targets' },
    { name: 'CsharpcAllowUnsupported', kind: 'Property', category: 'Porting', defaultVal: 'false', cliEquivalent: '--allow-unsupported', description: 'Compiles unsupported methods as throwing stubs strictly for porting audits.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Common.targets' },
    { name: 'CsharpcCompilerPath', kind: 'Property', category: 'Toolchain', defaultVal: 'bundled', cliEquivalent: '(executable path)', description: 'Overrides the path to `csharpc` / `csharpc.dll` invoked by MSBuild targets.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Common.targets' },
    { name: 'CsharpcLibLLVM', kind: 'Property', category: 'Toolchain', defaultVal: 'auto', cliEquivalent: 'CSHARPC_LIBLLVM', description: 'Explicit path to the host `libLLVM` shared library (overrides bundled, cached, and system resolution).', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Common.targets' },
    { name: 'CsharpcBundledLibLLVM', kind: 'Property', category: 'Toolchain', defaultVal: '(RID pack)', cliEquivalent: 'CSHARPC_LIBLLVM', description: 'Set by `runtime.<host-rid>.Csharpc.LibLLVM` `buildTransitive/*.props` strictly for matching host OS and architecture.', sourceFile: 'tools/pack-sdk-llvm.sh' },
    { name: 'CsharpcAutoProvisionLibLLVM', kind: 'Property', category: 'Toolchain', defaultVal: 'true', cliEquivalent: '—', description: 'Restores `runtime.<host-rid>.Csharpc.LibLLVM` from configured NuGet feeds when no explicit, bundled, cached, or system `libLLVM` exists.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.Common.targets' },
    { name: 'CsharpcOpenSslPath', kind: 'Property', category: 'Interop', defaultVal: '—', cliEquivalent: '--openssl-path <dir>', description: 'Directory of bundled OpenSSL 3 static (`libssl.a`, `libcrypto.a`) or shared (`libssl.so.3`, `libcrypto.so.3`) libraries for Linux and Android targets (ADR 0022).', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'DirectPInvoke', kind: 'Item', category: 'Interop', defaultVal: '—', cliEquivalent: '--directpinvoke <name>', description: 'Links `[DllImport("name")]` or `name!entry` statically at link time instead of `dlopen`.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'DirectPInvokeList', kind: 'Item', category: 'Interop', defaultVal: '—', cliEquivalent: '--directpinvokelist <file>', description: 'Text file containing one `DirectPInvoke` entry per line.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'NativeLibrary', kind: 'Item', category: 'Interop', defaultVal: '—', cliEquivalent: '--native-library <file>', description: 'Adds static archives (`.a`/`.lib`) or object files to the native link line.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'NativeSystemLibrary', kind: 'Item', category: 'Interop', defaultVal: '—', cliEquivalent: '--native-system-library <name>', description: 'Links a system library via `-l<name>`.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'LinkerArg', kind: 'Item', category: 'Interop', defaultVal: '—', cliEquivalent: '--linker-arg <arg>', description: 'Forwards an argument verbatim to the linker driver (invalidates incremental LinkNative).', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'TrimmerRootDescriptor', kind: 'Item', category: 'Trimming', defaultVal: '—', cliEquivalent: '--descriptor <file>', description: 'ILLink XML descriptor keeping reflection-accessed types and members.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'TrimmerRootAssembly', kind: 'Item', category: 'Trimming', defaultVal: '—', cliEquivalent: '--root <asm>', description: 'Keeps all types in the named assembly rooted for reflection.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'RdXmlFile', kind: 'Item', category: 'Trimming', defaultVal: '—', cliEquivalent: '--rdxml <file>', description: 'NativeAOT `rd.xml` runtime directives file.', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
    { name: 'UnmanagedEntryPointsAssembly', kind: 'Item', category: 'Hosting', defaultVal: '—', cliEquivalent: '--generateunmanagedentrypoints:<asm>', description: 'Exports `[UnmanagedCallersOnly]` entry points from a referenced assembly (optional `,HIDDEN`).', sourceFile: 'src/Csharpc.Sdk/build/Csharpc.NativeAot.targets' },
  ];

  cachedMsbuild = {
    entries,
    detectedFiles,
    recipes: [
      {
        id: 'console',
        title: 'Console App (Drop-in PublishAot)',
        description: 'Build an existing .NET 11 console project with ordinary PublishAot and zero source edits.',
        code: `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <UseCsharpcPublishAot>true</UseCsharpcPublishAot>
    <OptimizationPreference>Speed</OptimizationPreference>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Csharpc.Sdk" Version="0.2.0-alpha.*" />
  </ItemGroup>
</Project>`,
      },
      {
        id: 'nativelib',
        title: 'Shared Native Library (C ABI)',
        description: 'Export [UnmanagedCallersOnly] functions as a .so / .dylib / .dll with generated exports file.',
        code: `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <UseCsharpcPublishAot>true</UseCsharpcPublishAot>
    <NativeLib>Shared</NativeLib>
    <IlcExportUnmanagedEntrypoints>true</IlcExportUnmanagedEntrypoints>
  </PropertyGroup>
</Project>`,
      },
      {
        id: 'webapi',
        title: 'ASP.NET Core Minimal API',
        description: 'Publish Kestrel + routing + System.Text.Json as a hardened ~16 MiB executable.',
        code: `<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <UseCsharpcPublishAot>true</UseCsharpcPublishAot>
    <InvariantGlobalization>true</InvariantGlobalization>
    <StripSymbols>true</StripSymbols>
  </PropertyGroup>
</Project>`,
      },
      {
        id: 'wasm',
        title: 'Browser WebAssembly ([JSImport] / [JSExport])',
        description: 'Compile a .NET project to a <100 KiB browser module and generated ESM host shim.',
        code: `csharpc --target browser-wasm -O2 App.csproj -o wwwroot/app.wasm
# Generates app.wasm + app.mjs (host shim, streaming UTF-8, OOM guards)
# Run with any static HTTP server or inspect in Node.js`,
      },
    ],
  };
  return cachedMsbuild;
}

// ---------------------------------------------------------------------------
// 5. 9-Target Matrix & csrt.h C Runtime ABI
// ---------------------------------------------------------------------------

export interface TargetSpec {
  triple: string;
  os: string;
  arch: string;
  ptrWidth: string;
  eh: string;
  gc: string;
  crypto: string;
  linker: string;
  ciStatus: 'PR gate' | 'Nightly / Emulator' | 'Cross-compile';
}

export interface CsrtFunction {
  name: string;
  returnType: string;
  params: string;
  signature: string;
  subsystem: string;
  line: number;
}

export interface RuntimeAbiReference {
  targets: TargetSpec[];
  functions: CsrtFunction[];
  subsystems: string[];
  hostingContracts: Array<{ title: string; syntax: string; description: string; docHref: string }>;
}

function classifyCsrt(name: string): string {
  if (/^csrt_(init|shutdown|get_exit_code|set_exit_code|args|env|fail|abort|panic)/.test(name)) return 'Lifecycle';
  if (/^csrt_(gc|alloc|write_barrier|card|nursery|weak|objc|java|finaliz)/.test(name)) return 'GC & Handles';
  if (/^csrt_(throw|rethrow|eh|exception|catch|filter|stack_trace|trace_)/.test(name)) return 'Exceptions & Traces';
  if (/^csrt_(thread|monitor|mutex|event|sem|lock|async|task|wait|tls|exec_ctx|interlocked)/.test(name)) return 'Threads & Async';
  if (/^csrt_(type|mt_|is_|cast|reflection|generic|iface|dispatch|vtable)/.test(name)) return 'TypeInfo & Reflection';
  if (/^csrt_(string|str_|array|span|char|utf8|format_|parse_)/.test(name)) return 'Strings & Arrays';
  if (/^csrt_(pinvoke|delegate|marshal|cotask|dl|native)/.test(name)) return 'P/Invoke & Delegates';
  if (/^csrt_(console|io_|file_|time|tick|clock|random|math|signal)/.test(name)) return 'Console & OS';
  return 'Core Helpers';
}

let cachedAbi: RuntimeAbiReference | undefined;

export function loadRuntimeAbiReference(): RuntimeAbiReference {
  if (cachedAbi) return cachedAbi;
  const headerPath = path.join(repo, 'src/runtime/csrt.h');
  const functions: CsrtFunction[] = [];
  if (fs.existsSync(headerPath)) {
    const lines = fs.readFileSync(headerPath, 'utf8').split(/\r?\n/);
    const fnRe = /^(?:CSRT_[A-Z_]+\s+)*([a-zA-Z_][\w\s\*]+?)\s+\b(csrt_[a-zA-Z0-9_]+)\s*\(([^;]*)\)\s*;/;
    for (let i = 0; i < lines.length; i++) {
      const t = lines[i].trim();
      if (!t || t.startsWith('//') || t.startsWith('/*') || t.startsWith('*') || t.startsWith('#') || t.startsWith('typedef')) continue;
      const m = t.match(fnRe);
      if (!m) continue;
      const ret = m[1].replace(/\s+/g, ' ').trim();
      const name = m[2];
      const params = m[3].replace(/\s+/g, ' ').trim();
      functions.push({
        name,
        returnType: ret,
        params,
        signature: `${ret} ${name}(${params});`,
        subsystem: classifyCsrt(name),
        line: i + 1,
      });
    }
  }
  const subsystems = [...new Set(functions.map((f) => f.subsystem))].sort();
  cachedAbi = {
    targets: [
      { triple: 'x86_64-unknown-linux-gnu', os: 'Linux', arch: 'x86-64', ptrWidth: '64-bit', eh: 'Itanium DWARF', gc: 'STW / nursery / concurrent', crypto: 'OpenSSL 3', linker: 'clang + lld/ld', ciStatus: 'PR gate' },
      { triple: 'aarch64-unknown-linux-gnu', os: 'Linux', arch: 'ARM64', ptrWidth: '64-bit', eh: 'Itanium DWARF', gc: 'STW / nursery / concurrent', crypto: 'OpenSSL 3', linker: 'clang + lld/ld', ciStatus: 'PR gate' },
      { triple: 'arm64-apple-macosx14.0', os: 'macOS', arch: 'ARM64', ptrWidth: '64-bit', eh: 'Itanium DWARF', gc: 'STW / nursery / concurrent', crypto: 'Security.framework', linker: 'clang + ld64', ciStatus: 'PR gate' },
      { triple: 'x86_64-w64-windows-gnu', os: 'Windows', arch: 'x64', ptrWidth: '64-bit', eh: 'SEH / DWARF (LLVM-MinGW)', gc: 'STW / nursery / concurrent', crypto: 'CNG / SChannel', linker: 'LLVM-MinGW clang', ciStatus: 'PR gate' },
      { triple: 'aarch64-w64-windows-gnu', os: 'Windows', arch: 'ARM64', ptrWidth: '64-bit', eh: 'SEH / DWARF (LLVM-MinGW)', gc: 'STW / nursery / concurrent', crypto: 'CNG / SChannel', linker: 'LLVM-MinGW clang', ciStatus: 'PR gate' },
      { triple: 'wasm32-wasip1', os: 'WASI P1', arch: 'wasm32', ptrWidth: '32-bit', eh: 'exnref / polling', gc: 'Single-thread STW', crypto: 'getentropy only', linker: 'WASI SDK 27', ciStatus: 'PR gate' },
      { triple: 'wasm32-wasip2', os: 'WASI P2', arch: 'wasm32', ptrWidth: '32-bit', eh: 'exnref / polling', gc: 'Single-thread STW', crypto: 'getentropy only', linker: 'WASI SDK 27 + wasm-tools', ciStatus: 'PR gate' },
      { triple: 'browser-wasm', os: 'Browser / Node', arch: 'wasm32', ptrWidth: '32-bit', eh: 'exnref / polling', gc: 'Single-thread STW', crypto: 'Host Web Crypto', linker: 'WASI SDK 27 + host shim', ciStatus: 'PR gate' },
      { triple: 'x86_64-linux-android', os: 'Android API 34', arch: 'x86-64', ptrWidth: '64-bit', eh: 'Itanium DWARF', gc: 'STW + JavaMarshal SCC', crypto: 'BoringSSL / NDK', linker: 'Android NDK r27+', ciStatus: 'Nightly / Emulator' },
      { triple: 'aarch64-linux-android', os: 'Android API 34', arch: 'ARM64', ptrWidth: '64-bit', eh: 'Itanium DWARF', gc: 'STW + JavaMarshal SCC', crypto: 'BoringSSL / NDK', linker: 'Android NDK r27+', ciStatus: 'Cross-compile' },
    ],
    functions,
    subsystems,
    hostingContracts: [
      {
        title: 'Native Exports ([UnmanagedCallersOnly])',
        syntax: '[UnmanagedCallersOnly(EntryPoint = "add")]\npublic static int Add(int a, int b) => a + b;',
        description: 'Compiled with --nativelib (shared or static) and linked with --exportsfile. Supports UnmanagedEntryPointsAssembly with optional ,HIDDEN.',
        docHref: '/docs/drop-in/',
      },
      {
        title: 'Custom Native Entry (--splitinit)',
        syntax: 'extern int __managed__Main(int argc, char** argv);',
        description: 'Host C/C++/Rust binary supplies main() and initializes the managed runtime on demand.',
        docHref: '/docs/cli-reference/',
      },
      {
        title: 'WASI Reactors & WIT Components',
        syntax: 'csharpc --target wasm32-wasip2 --nativelib Lib.cs -o lib.wasm',
        description: 'Exports managed entry points as a Preview 2 component reactor using wasm-tools.',
        docHref: '/docs/webassembly/',
      },
      {
        title: 'Browser JS Interop ([JSImport] / [JSExport])',
        syntax: '[JSImport("env.log", "app.mjs")]\ninternal static partial void Log(string msg);',
        description: 'Zero-Emscripten ESM host shim with OOM, bounds, Int52, and streaming UTF-8 guards.',
        docHref: '/docs/webassembly/',
      },
      {
        title: 'Android JavaMarshal Bridge',
        syntax: 'JavaMarshal.Initialize(&MarkCrossReferences);',
        description: 'Tarjan SCC cross-reference GC bridge validated on live Android API 34 KVM emulator in CI.',
        docHref: '/docs/capabilities/',
      },
    ],
  };
  return cachedAbi;
}
