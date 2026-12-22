import { getCollection, type CollectionEntry } from 'astro:content';

export type Doc = CollectionEntry<'docs'>;
export type NavKind = 'core' | 'adr';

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

export const href = (id: string) => `${base}/docs/${id === 'index' ? '' : id + '/'}`;

export function kindOf(id: string): NavKind {
  return id.startsWith('adr/') ? 'adr' : 'core';
}

/** The document's own title: its first "# " heading. */
export function titleOf(doc: Doc): string {
  const heading = doc.body?.match(/^#\s+(.+)$/m)?.[1] ?? doc.id;
  return heading.replace(/`/g, '').trim();
}

/** Estimated reading time in whole minutes (220 wpm). */
export function readingMinutes(doc: Doc): number {
  const words = (doc.body ?? '').trim().split(/\s+/).filter(Boolean).length;
  return Math.max(1, Math.round(words / 220));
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
    description: 'Overview, quick-start CLI setup, drop-in .NET PublishAot integration, capabilities & platforms, debugging, security hardening, and benchmarks.',
    defaultOpen: true,
    entries: [
      { id: 'index', label: 'Overview' },
      { id: 'getting-started', label: 'Quick Start & CLI' },
      { id: '08-drop-in', label: 'Drop-in .NET & PublishAot' },
      { id: 'capabilities', label: 'Capabilities & Platforms' },
      { id: '13-debugging', label: 'Debugging (GDB / LLDB / DAP)' },
      { id: '17-security', label: 'Security & Hardening' },
      { id: 'benchmarks', label: 'Benchmarks & Tuning' },
    ],
  },
  {
    id: 'verification-and-quality',
    label: 'Compatibility & Testing',
    description: 'NativeAOT compatibility and parity, testing and reproducible builds against real .NET, and contributing.',
    defaultOpen: true,
    entries: [
      { id: '18-compatibility', label: 'Compatibility & Parity' },
      { id: '05-testing', label: 'Testing & Reproducible Builds' },
      { id: 'contributing', label: 'Contributing' },
    ],
  },
  {
    id: 'compiler-and-runtime',
    label: 'Internals',
    description: 'Roslyn CFG & IL lowering to LLVM IR, the csrt runtime, async, threading, corelib, I/O, and ICU.',
    defaultOpen: false,
    entries: [
      { id: '02-architecture', label: 'Architecture' },
      { id: '03-lowering', label: 'LLVM IR Lowering' },
      { id: '04-runtime', label: 'Runtime (csrt)' },
      { id: '10-async', label: 'Async & Coroutines' },
      { id: '14-threading', label: 'Threading & Concurrency' },
      { id: '12-corelib', label: 'Corelib & Framework IL' },
      { id: '16-interop-io', label: 'Interop, I/O & Sockets' },
      { id: '19-globalization', label: 'Globalization (ICU)' },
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
  const result: NavGroup[] = coreGroups.map((g) => ({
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
  }));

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
  return (await navigation()).flatMap((g) => g.items);
}
