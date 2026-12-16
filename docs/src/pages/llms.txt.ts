import type { APIRoute } from 'astro';
import { getCollection } from 'astro:content';
import { ilLibraryName, navigation, titleOf } from '../lib/nav';

export const prerender = true;

/**
 * Plain-text summary for language-model crawlers (https://llmstxt.org).
 * Generated from the same content collection and nav structure as the docs site.
 */
export const GET: APIRoute = async ({ site }) => {
  const origin = site ? site.href.replace(/\/$/, '') : 'https://jonathanperis.dev';
  const basePath = import.meta.env.BASE_URL.replace(/\/$/, '');
  const rootUrl = `${origin}${basePath}`;
  const toAbs = (href: string) => `${origin}${href.startsWith('/') ? href : `/${href}`}`;

  const [docs, groups] = await Promise.all([getCollection('docs'), navigation()]);
  const byId = new Map(docs.map((d) => [d.id, d]));
  const ilDocs = docs
    .filter((d) => d.id.startsWith('il-first/'))
    .sort((a, b) => ilLibraryName(a).localeCompare(ilLibraryName(b)));

  const lines: string[] = [
    '# csharpc',
    '',
    '> Compile C# straight to native. Turn C# source, `.csproj` projects, and .NET IL assemblies into small, fast, hardened executables with Roslyn and LLVM 18 — standalone like `rustc`, or behind `PublishAot`.',
    '',
    'csharpc lowers Roslyn ControlFlowGraph (MIR) and .NET IL straight to LLVM 18 IR with whole-program LTO, a compact C runtime (`csrt` for GC, exceptions, threads, and OS boundaries), DWARF `-g` debugging, and `.NET` framework IL support—with zero JIT and zero CoreCLR at runtime.',
    '',
    '## Key Verified Metrics',
    '',
    '- Hello World (stripped ELF): 28 KiB (47x smaller than .NET 11 NativeAOT at 1,302 KiB)',
    '- Cold start (Hello World): 2.8 ms (3.8x faster than NativeAOT, 52x faster than .NET 11 JIT)',
    '- Peak RSS memory (Hello World): 1.6 MiB (2.3x less than NativeAOT, 14.5x less than JIT)',
    '- 20 CI microbenchmarks (x86-64 CPU): beats .NET 11 JIT 20/20; beats or ties NativeAOT 16/20 (11-161 KiB vs 1.3-1.6 MiB)',
    '- TechEmpower ASP.NET Core (456 metrics, M7 done 2026-12-16): 95.6% vs NativeAOT (212 better, 224 ties, 20 worse; 0 errors across 37/37 levels), 631 ms startup (tie vs 669 ms), 15.90 MiB binary, 1.1-5.9x less RAM',
    '- Microsoft compatibility corpus: 247/249 (99.2%) with 0 wrong outputs; 100% pass on 195-program conformance corpus byte-identical to `dotnet run`',
    '- Default ELF hardening (`checksec`): Full RELRO, NX, Canary, and FORTIFY',
    '',
    '## Quick Start',
    '',
    '```bash',
    'curl -fsSL https://raw.githubusercontent.com/jonathanperis/csharpc/main/install.sh | bash',
    'csharpc hello.cs -O2 -o hello && ./hello',
    'csharpc App.csproj -c Release -o app',
    'csharpc --target wasm32-wasip1 hello.cs -o hello.wasm && wasmtime run --dir=. hello.wasm',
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
