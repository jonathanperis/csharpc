import { getCollection, type CollectionEntry } from 'astro:content';

export type Doc = CollectionEntry<'docs'>;
export type NavKind = 'core' | 'adr' | 'ref';

export type NavItem = {
  id: string;
  title: string;
  short: string;
  href: string;
  kind: NavKind;
  code: string;
};

export type NavGroup = {
  id: string;
  label: string;
  kind: NavKind;
  description: string;
  defaultOpen: boolean;
  items: NavItem[];
};

export type CorpusStats = {
  coreCount: number;
  adrCount: number;
  totalDocs: number;
};

const base = import.meta.env.BASE_URL.replace(/\/$/, '');

export const href = (id: string) => {
  if (id.startsWith('ref:')) {
    const slug = id.slice(4);
    return `${base}/${slug === 'index' ? 'reference/' : slug === 'codebase' ? 'codebase/' : `reference/${slug}/`}`;
  }
  return `${base}/docs/${id === 'index' ? '' : id + '/'}`;
};

export function kindOf(id: string): NavKind {
  if (id.startsWith('ref:')) return 'ref';
  return id.startsWith('adr/') ? 'adr' : 'core';
}

/** The document's own title: its first "# " heading. */
export function titleOf(doc: Doc): string {
  const heading = doc.body?.match(/^#\s+(.+)$/m)?.[1] ?? doc.id;
  return heading.replace(/`/g, '').trim();
}

/** Compact identifier prefix for sidebar & badges (ADRs keep their numeric ID; core guides omit numeric prefixes). */
function codeOf(id: string): string {
  if (id.startsWith('adr/')) return id.slice(4, 8);
  return '';
}

/** The title without its number or "ADR nnnn —" prefix, for fallback labels. */
function shortTitle(title: string): string {
  return title.replace(/^ADR \d+\s+—\s+/, '').replace(/^\d+\s+—\s+/, '');
}

type GroupSpec = {
  id: string;
  label: string;
  description: string;
  defaultOpen: boolean;
  entries: { id: string; label?: string }[];
};

const coreGroups: GroupSpec[] = [
  {
    id: 'start',
    label: 'Guide',
    description: 'Overview, quick-start CLI setup, drop-in .NET PublishAot integration, WebAssembly (WASI & Browser), capabilities & platforms, debugging, security hardening, and benchmarks.',
    defaultOpen: true,
    entries: [
      { id: 'index', label: 'Overview' },
      { id: 'getting-started', label: 'Quick Start' },
      { id: 'cli-reference', label: 'CLI Reference' },
      { id: 'drop-in', label: 'Drop-in .NET & PublishAot' },
      { id: 'webassembly', label: 'WebAssembly (WASI & Browser)' },
      { id: 'capabilities', label: 'Capabilities & Platforms' },
      { id: 'debugging', label: 'Debugging' },
      { id: 'security', label: 'Security & Hardening' },
      { id: 'benchmarks', label: 'Benchmarks & Tuning' },
    ],
  },
  {
    id: 'verification-and-quality',
    label: 'Compatibility & Testing',
    description: 'NativeAOT compatibility and parity, testing and reproducible builds against real .NET, and contributing.',
    defaultOpen: true,
    entries: [
      { id: 'compatibility', label: 'Compatibility & Parity' },
      { id: 'testing', label: 'Testing & Reproducible Builds' },
      { id: 'contributing', label: 'Contributing' },
    ],
  },
  {
    id: 'compiler-and-runtime',
    label: 'Internals',
    description: 'Roslyn CFG & IL lowering to LLVM IR, the csrt runtime, async, threading, corelib, I/O, and ICU.',
    defaultOpen: false,
    entries: [
      { id: 'architecture', label: 'Architecture' },
      { id: 'lowering', label: 'LLVM IR Lowering' },
      { id: 'runtime', label: 'Runtime (csrt)' },
      { id: 'async', label: 'Async & Coroutines' },
      { id: 'threading', label: 'Threading & Concurrency' },
      { id: 'corelib', label: 'Corelib & Framework IL' },
      { id: 'interop-io', label: 'Interop, I/O & Sockets' },
      { id: 'globalization', label: 'Globalization (ICU)' },
    ],
  },
];

export async function corpusStats(): Promise<CorpusStats> {
  const docs = await getCollection('docs');
  let coreCount = 0;
  let adrCount = 0;
  for (const d of docs) {
    if (kindOf(d.id) === 'adr') adrCount++;
    else coreCount++;
  }
  return {
    coreCount,
    adrCount,
    totalDocs: docs.length,
  };
}

const referenceGroup: NavGroup = {
  id: 'reference',
  label: 'Reference',
  kind: 'ref',
  description: 'Source-extracted .NET 11 BCL/CoreLib API coverage, CSLLVM diagnostics, CLI flags, MSBuild properties, target triples, and csrt.h C runtime ABI.',
  defaultOpen: true,
  items: [
    { id: 'ref:index', title: 'Reference Hub', short: 'Overview', href: href('ref:index'), kind: 'ref', code: '' },
    { id: 'ref:bcl', title: 'BCL & Intrinsics API', short: 'BCL & Intrinsics', href: href('ref:bcl'), kind: 'ref', code: '' },
    { id: 'ref:diagnostics', title: 'Diagnostics (CSLLVM)', short: 'Diagnostics (CSLLVM)', href: href('ref:diagnostics'), kind: 'ref', code: '' },
    { id: 'ref:cli', title: 'CLI, ILC & Env Vars', short: 'CLI & Env Vars', href: href('ref:cli'), kind: 'ref', code: '' },
    { id: 'ref:msbuild', title: 'MSBuild & PublishAot', short: 'MSBuild & SDK', href: href('ref:msbuild'), kind: 'ref', code: '' },
    { id: 'ref:runtime-abi', title: 'Targets & csrt ABI', short: 'Targets & csrt ABI', href: href('ref:runtime-abi'), kind: 'ref', code: '' },
    { id: 'ref:codebase', title: 'Codebase Map', short: 'Codebase Map', href: href('ref:codebase'), kind: 'ref', code: '' },
  ],
};

export async function navigation(): Promise<NavGroup[]> {
  const docs = await getCollection('docs');
  const byId = new Map(docs.map((d) => [d.id, d]));

  const makeItem = (d: Doc, labelOverride?: string): NavItem => {
    const title = titleOf(d);
    return {
      id: d.id,
      title,
      short: labelOverride ?? shortTitle(title),
      href: href(d.id),
      kind: kindOf(d.id),
      code: codeOf(d.id),
    };
  };

  const used = new Set<string>();
  const result: NavGroup[] = [
    referenceGroup,
    ...coreGroups.map((g) => ({
      id: g.id,
      label: g.label,
      kind: 'core' as NavKind,
      description: g.description,
      defaultOpen: g.defaultOpen,
      items: g.entries
        .filter((e) => byId.has(e.id))
        .map((e) => {
          used.add(e.id);
          return makeItem(byId.get(e.id)!, e.label);
        }),
    })),
  ];

  const standaloneExtra = docs
    .filter((d) => !d.id.includes('/') && !used.has(d.id))
    .sort((a, b) => a.id.localeCompare(b.id));
  const internalsGroup = result.find((g) => g.id === 'compiler-and-runtime');
  for (const doc of standaloneExtra) {
    used.add(doc.id);
    internalsGroup?.items.push(makeItem(doc));
  }

  const adrs = docs
    .filter((d) => d.id.startsWith('adr/') && !used.has(d.id))
    .sort((a, b) => a.id.localeCompare(b.id));

  result.push({
    id: 'adrs',
    label: 'Decisions (ADRs)',
    kind: 'adr',
    description: 'Current architecture decisions for front-ends, LLVM lowering, runtime, reflection, and PublishAot.',
    defaultOpen: false,
    items: adrs.map((d) => makeItem(d)),
  });

  return result;
}

/** The documents in sidebar reading order, for previous/next links. */
export async function readingOrder(): Promise<NavItem[]> {
  return (await navigation()).flatMap((g) => g.items).filter((i) => !i.id.startsWith('ref:'));
}
