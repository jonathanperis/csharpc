import { getCollection, type CollectionEntry } from 'astro:content';

export type Doc = CollectionEntry<'docs'>;
export type NavKind = 'core' | 'adr' | 'il-first';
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

const base = import.meta.env.BASE_URL.replace(/\/$/, '');

export const href = (id: string) => `${base}/docs/${id === 'index' ? '' : id + '/'}`;

export function kindOf(id: string): NavKind {
  if (id.startsWith('adr/')) return 'adr';
  if (id.startsWith('il-first/')) return 'il-first';
  return 'core';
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

/** Compact identifier prefix for sidebar & badges ("02", "0026", or ""). */
function codeOf(id: string): string {
  if (id === 'index') return '';
  if (id.startsWith('adr/')) return id.slice(4, 8);
  const num = /^(\d{2})-/.exec(id);
  return num ? num[1] : '';
}

/** The title without its number or "ADR nnnn —" prefix, for the sidebar. */
function shortTitle(title: string): string {
  return title.replace(/^ADR \d+\s+—\s+/, '').replace(/^\d+\s+—\s+/, '');
}

// The numbered documents by what a reader looks for; anything not listed falls into "Reference".
const coreGroups: { id: string; label: string; description: string; ids: string[] }[] = [
  {
    id: 'start-here',
    label: 'Start here',
    description: 'Overview, project vision, current status, milestone roadmap, and how to contribute.',
    ids: ['index', '00-vision', '20-status', '06-roadmap', 'contributing'],
  },
  {
    id: 'how-it-works',
    label: 'How it works',
    description: 'The Roslyn-to-LLVM pipeline, IR lowering, csrt runtime, shadow corelib, and ownership.',
    ids: ['02-architecture', '03-lowering', '04-runtime', '12-corelib', '21-ownership', '01-prior-art'],
  },
  {
    id: 'features',
    label: 'Features',
    description: 'Drop-in SDK integration, async coroutines, threading, BCL types, I/O, ICU, DWARF, and hardening.',
    ids: ['08-drop-in', '10-async', '14-threading', '11-bcl-value-types', '16-interop-io', '19-globalization', '13-debugging', '17-security'],
  },
  {
    id: 'testing-and-quality',
    label: 'Testing and quality',
    description: 'Differential testing against real .NET, conformance suites, NativeAOT parity, and early spikes.',
    ids: ['05-testing', '09-conformance', '15-conformance2', '18-compatibility', '07-spike-log'],
  },
];

export async function navigation(): Promise<NavGroup[]> {
  const docs = await getCollection('docs');
  const byId = new Map(docs.map((d) => [d.id, d]));
  const item = (d: Doc): NavItem => {
    const title = titleOf(d);
    return {
      id: d.id,
      title,
      short: shortTitle(title),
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
    defaultOpen: true,
    items: g.ids
      .filter((id) => byId.has(id))
      .map((id) => {
        used.add(id);
        return item(byId.get(id)!);
      }),
  }));

  const rest = (prefix: string) =>
    docs.filter((d) => d.id.startsWith(prefix) && !used.has(d.id)).sort((a, b) => a.id.localeCompare(b.id));
  const reference = docs
    .filter((d) => !d.id.includes('/') && !used.has(d.id))
    .sort((a, b) => a.id.localeCompare(b.id));

  if (reference.length) {
    result.push({
      id: 'reference',
      label: 'Reference',
      kind: 'core',
      description: 'Additional standalone documentation notes in docs/.',
      defaultOpen: true,
      items: reference.map(item),
    });
  }

  result.push({
    id: 'adrs',
    label: 'Decisions (ADRs)',
    kind: 'adr',
    description: 'Architecture decision records from Roslyn front-end and GC to IL-first and shared generics.',
    defaultOpen: false,
    items: rest('adr/').map(item),
  });

  result.push({
    id: 'il-first',
    label: 'Framework IL notes',
    kind: 'il-first',
    description: 'Per-library measurements, size/speed trade-offs, and NativeAOT comparisons for framework IL flips.',
    defaultOpen: false,
    items: rest('il-first/').map(item),
  });

  return result;
}

/** The documents in reading order (the sidebar's), for previous/next links. */
export async function readingOrder(): Promise<NavItem[]> {
  return (await navigation()).flatMap((g) => g.items);
}
