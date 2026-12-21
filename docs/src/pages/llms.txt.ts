import type { APIRoute } from 'astro';
import { getCollection } from 'astro:content';
import { repoMeta } from '../lib/codebase';
import { loadEvidence } from '../lib/evidence';
import { ilLibraryName, navigation, titleOf } from '../lib/nav';

export const prerender = true;

/**
 * Plain-text summary for language-model crawlers (https://llmstxt.org).
 * Generated from the same content collection, nav structure, and evidence parsers as the docs site.
 */
export const GET: APIRoute = async ({ site }) => {
  const origin = site ? site.href.replace(/\/$/, '') : 'https://jonathanperis.dev';
  const basePath = import.meta.env.BASE_URL.replace(/\/$/, '');
  const rootUrl = `${origin}${basePath}`;
  const toAbs = (href: string) => `${origin}${href.startsWith('/') ? href : `/${href}`}`;

  const [docs, groups] = await Promise.all([getCollection('docs'), navigation()]);
  const ev = loadEvidence();
  const meta = repoMeta();
  const hw = ev.helloWorld;
  const bench = ev.benchmarks;
  const tfb = ev.techempower;
  const pub = tfb.publishAot;
  const compat = ev.compatibility;
  const helloScale = bench.sizeScale[0];
  const helloSizeKiB = helloScale?.csharpcKiB ?? hw.sizeKiB;
  const fmt = (n: number) => n.toLocaleString('en-US');
  const parseNum = (s: string) => Number.parseFloat(s.match(/[\d.]+/)?.[0] ?? '0');
  const startupRatioAot = parseNum(hw.aotStartupMs) / Math.max(parseNum(hw.startupMs), 0.001);
  const startupRatioJit = parseNum(hw.jitStartupMs) / Math.max(parseNum(hw.startupMs), 0.001);
  const rssRatioAot = parseNum(hw.aotPeakRssMiB) / Math.max(parseNum(hw.peakRssMiB), 0.001);
  const rssRatioJit = parseNum(hw.jitPeakRssMiB) / Math.max(parseNum(hw.peakRssMiB), 0.001);

  const byId = new Map(docs.map((d) => [d.id, d]));
  const ilDocs = docs
    .filter((d) => d.id.startsWith('il-first/'))
    .sort((a, b) => ilLibraryName(a).localeCompare(ilLibraryName(b)));

  const lines: string[] = [
    '# csharpc',
    '',
    '> Compile C# straight to native. Turn C# source, `.csproj` projects, and .NET IL assemblies into small, fast, hardened executables with Roslyn and LLVM 18 — standalone like `rustc`, or behind `PublishAot` on a zero-ILCompiler .NET 11 fork SDK.',
    '',
    'csharpc lowers Roslyn ControlFlowGraph (MIR) and .NET IL straight to LLVM 18 IR with whole-program LTO, a compact C runtime (`csrt` for GC, exceptions, threads, and OS boundaries), DWARF 4 (`-g`) debugging with bundled GDB/LLDB pretty-printers and a DAP adapter, reproducible builds, and `.NET` framework IL support—with zero JIT and zero CoreCLR at runtime.',
    '',
    'License: `MIT OR Apache-2.0`.',
    '',
    'Targets (7 target triples): Linux (`x86_64`, `aarch64`), macOS (`arm64`), Windows (`x86_64`), and WebAssembly (`wasm32-wasip1`) runtime-tested in CI, plus Android (`aarch64-linux-android` and `x86_64-linux-android`) cross-compilation.',
    '',
    '## Key Verified Metrics',
    '',
    `- Hello World (stripped hardened ELF): ${helloSizeKiB} KiB (budget <=${hw.budgetKiB} KiB; ~${Math.round(hw.aotSizeKiB / Math.max(helloSizeKiB, 1))}x smaller than .NET 11 NativeAOT at ${fmt(hw.aotSizeKiB)} KiB)`,
    `- Cold start (Hello World): ${hw.startupMs} (${startupRatioAot.toFixed(1)}x faster than NativeAOT at ${hw.aotStartupMs}, ${Math.round(startupRatioJit)}x faster than .NET 11 JIT at ${hw.jitStartupMs})`,
    `- Peak RSS memory (Hello World): ${hw.peakRssMiB} (${rssRatioAot.toFixed(1)}x less than NativeAOT at ${hw.aotPeakRssMiB}, ${rssRatioJit.toFixed(1)}x less than JIT at ${hw.jitPeakRssMiB})`,
    `- ${bench.total} CI microbenchmarks (x86-64 CPU): beats .NET 11 JIT ${bench.beatsJit}/${bench.total}; beats or ties NativeAOT ${bench.beatsAot + bench.tiesAot}/${bench.total} (${bench.minSizeKiB}-${bench.maxSizeKiB} KiB vs ${fmt(bench.minAotSizeKiB)}-${fmt(bench.maxAotSizeKiB)} KiB)`,
    `- TechEmpower ASP.NET Core — standalone CLI (${tfb.date}): ${tfb.pct} vs NativeAOT (${tfb.better} better, ${tfb.ties} ties, ${tfb.worse} worse of ${tfb.total} metrics; 0 errors across 37/37 levels), start-up ${tfb.startup}, binary size ${tfb.exeSize}, build time ${tfb.buildTime}, 1.1x-5.9x lower run peak RSS`,
    `- TechEmpower ASP.NET Core — drop-in PublishAot, zero-ILCompiler .NET 11 fork SDK (${pub.date}): ${pub.pct} vs NativeAOT (${pub.better} better, ${pub.ties} ties, ${pub.worse} worse of ${pub.total} metrics; 0 errors across 37/37 levels), start-up ${pub.startup}, executable ${pub.exeSize}, container image ${pub.containerSize}, build time ${pub.buildTime}, 1.2x-5.7x lower run peak RSS`,
    '- Upstream .NET 11 suites (zero-ILCompiler fork SDK): `dotnet/sdk` `PublishAot` 34/34, `dotnet/runtime` `src/tests/nativeaot/` 32/32, `TrimmingTests` 59/59',
    `- Microsoft compatibility corpus (${compat.date}): ${compat.passed}/${compat.denominator} (${compat.pct}) with ${compat.compileErrors} compile errors and ${compat.compileCrashes + compat.runtimeCrashes} crashes; smaller binaries on ${compat.smallerCount}/${compat.passed}`,
    `- Differential & conformance suites: ${fmt(meta.samples)} differential samples at -O0/-O2 and ${meta.conformance1 + meta.conformance2} conformance tests (100% pass, byte-identical to \`dotnet run\`)`,
    '- Default ELF hardening (`checksec`): PIE, Full RELRO, NX, Canary, and FORTIFY',
    '- Diagnostics & builds: DWARF 4 debug info with bundled GDB/LLDB pretty-printers and DAP debug adapter; reproducible builds',
    '',
    '## Quick Start',
    '',
    '```bash',
    'curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash',
    'csharpc hello.cs -O2 -o hello && ./hello',
    'csharpc App.csproj -c Release -o app',
    'dotnet publish -c Release -r linux-x64 -p:PublishAot=true -p:UseCsharpcPublishAot=true',
    'csharpc --target wasm32-wasip1 hello.cs -o hello.wasm && wasmtime run --dir=. hello.wasm',
    'csharpc --target aarch64-linux-android hello.cs -o hello-android',
    '```',
    '',
    '## Key Links',
    '',
    `- [Website](${rootUrl}/): interactive compiler IR/ASM showcase, benchmark explorer, and quick start`,
    `- [Documentation](${rootUrl}/docs/): architecture guides, CLI reference, testing, and ADRs`,
    `- [Codebase Map](${rootUrl}/codebase/): interactive treemap of compiler, runtime, corelib, and tests`,
    `- [Sitemap](${rootUrl}/sitemap-index.xml): XML sitemap of all documentation pages`,
    '- [GitHub Repository](https://github.com/jonathanperis/csharpc): full C# and C source tree',
    '- [GitHub Releases](https://github.com/jonathanperis/csharpc/releases): prebuilt binaries with bundled libLLVM 18',
    '',
  ];

  for (const group of groups) {
    lines.push(`## ${group.label}`, '');
    for (const item of group.items) {
      if (item.id === 'index') continue;
      if (item.id === 'il-first') {
        lines.push(`- [${item.title}](${toAbs(item.href)}): ${group.description}`);
        continue;
      }
      const doc = byId.get(item.id);
      const label = doc ? titleOf(doc) : item.title;
      lines.push(`- [${label}](${toAbs(item.href)})`);
    }
    lines.push('');
  }

  if (ilDocs.length > 0) {
    lines.push(`## Framework IL Matrix (${ilDocs.length} Libraries)`, '');
    for (const doc of ilDocs) {
      const lib = ilLibraryName(doc);
      const docTitle = titleOf(doc);
      const label = docTitle.toLowerCase().startsWith(lib.toLowerCase()) ? docTitle : `${lib} · ${docTitle}`;
      lines.push(`- [${label}](${toAbs(`${basePath}/docs/${doc.id}/`)})`);
    }
    lines.push('');
  }

  return new Response(lines.join('\n'), {
    headers: { 'Content-Type': 'text/plain; charset=utf-8' },
  });
};
