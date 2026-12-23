// Canonical registry of retired / renamed documentation URLs.
// Rendered as static noindex meta-refresh pages in src/pages/docs/[...slug].astro
// and excluded from the sitemap in astro.config.mjs.

const RETIRED_IL_FIRST_SLUGS = [
  'system.collections',
  'system.collections.arraylist',
  'system.collections.concurrent',
  'system.collections.generic.dictionary',
  'system.collections.generic.list',
  'system.collections.generic.queue',
  'system.collections.hashtable',
  'system.collections.objectmodel',
  'system.componentmodel',
  'system.convert',
  'system.diagnostics.process',
  'system.diagnostics.tracing',
  'system.globalization',
  'system.guid',
  'system.half',
  'system.io',
  'system.int128',
  'system.integermembers',
  'system.linq',
  'system.math',
  'system.memory',
  'system.net.primitives',
  'system.net.security',
  'system.net.sockets',
  'system.numerics.ieeetypes',
  'system.numerics.vectors',
  'system.objectmodel',
  'system.private.uri',
  'system.random',
  'system.runtime.numerics',
  'system.security.cryptography',
  'system.string',
  'system.text.ascii',
  'system.text.encoding',
  'system.text.json',
  'system.text.regularexpressions',
  'system.text.rune',
  'system.text.stringbuilder',
  'system.threading',
];

/** @type {Array<{ from: string, to: string, title: string }>} */
export const LEGACY_REDIRECTS = [
  // Renamed numbered core guides
  { from: '02-architecture', to: 'architecture', title: 'Architecture' },
  { from: '03-lowering', to: 'lowering', title: 'Lowering C# to LLVM IR' },
  { from: '04-runtime', to: 'runtime', title: 'Runtime (csrt)' },
  { from: '05-testing', to: 'testing', title: 'Testing & CI' },
  { from: '08-drop-in', to: 'drop-in', title: 'Drop-in .NET & PublishAot' },
  { from: '10-async', to: 'async', title: 'Async, Await & Iterators' },
  { from: '12-corelib', to: 'corelib', title: 'Corelib & Framework IL' },
  { from: '13-debugging', to: 'debugging', title: 'Debugging with GDB, LLDB & Editors' },
  { from: '14-threading', to: 'threading', title: 'Threading & Concurrency' },
  { from: '16-interop-io', to: 'interop-io', title: 'Native Interop, System.IO & Sockets' },
  { from: '17-security', to: 'security', title: 'Security & Hardening' },
  { from: '18-compatibility', to: 'compatibility', title: 'Real-World Compatibility & Parity' },
  { from: '19-globalization', to: 'globalization', title: 'Globalization (Cultures & ICU)' },

  // Previously retired numbered docs
  { from: '00-vision', to: '', title: 'Documentation' },
  { from: '01-prior-art', to: 'architecture', title: 'Architecture' },
  { from: '06-roadmap', to: 'capabilities', title: 'Capabilities & Platform Support' },
  { from: '07-spike-log', to: 'architecture', title: 'Architecture' },
  { from: '09-conformance', to: 'testing', title: 'Testing & CI' },
  { from: '11-bcl-value-types', to: 'corelib', title: 'Corelib & Framework IL' },
  { from: '15-conformance2', to: 'testing', title: 'Testing & CI' },
  { from: '20-status', to: 'benchmarks', title: 'Benchmarks & Performance Tuning' },
  { from: '21-ownership', to: 'corelib', title: 'Corelib & Framework IL' },

  // Retired ADRs
  { from: 'adr/0007-runtime-in-c-first', to: 'adr/0017-runtime-tiers', title: 'ADR 0017 — Runtime boundary between C# and C' },
  { from: 'adr/0008-runtime-in-csharp', to: 'adr/0017-runtime-tiers', title: 'ADR 0017 — Runtime boundary between C# and C' },
  { from: 'adr/0013-framework-il', to: 'adr/0023-framework-il-first', title: 'ADR 0023 — Framework IL first' },
  { from: 'adr/0025-optimizer-before-flips', to: 'adr/0026-shared-generics', title: 'ADR 0026 — Shared generics for reference types' },

  // Retired per-library IL-first notes
  { from: 'il-first', to: 'corelib', title: 'Corelib & Framework IL' },
  ...RETIRED_IL_FIRST_SLUGS.map((slug) => ({
    from: `il-first/${slug}`,
    to: 'corelib',
    title: 'Corelib & Framework IL',
  })),
];

const REDIRECT_FROM_SET = new Set(LEGACY_REDIRECTS.map((r) => r.from));

/** Returns true if the given full URL or pathname matches any legacy redirect under /docs/. */
export function isLegacyRedirectUrl(url) {
  let pathname = url;
  try {
    pathname = new URL(url).pathname;
  } catch {
    // Allow raw pathnames as well as full URLs.
  }
  const match = pathname.match(/\/docs\/(.+?)\/?$/);
  return match ? REDIRECT_FROM_SET.has(match[1]) : false;
}
