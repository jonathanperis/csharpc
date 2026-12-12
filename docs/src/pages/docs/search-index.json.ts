import type { APIRoute } from 'astro';
import { getCollection, render } from 'astro:content';
import { navigation } from '../../lib/nav';

export const prerender = true;

export type SearchEntry = {
  /** Doc id */
  id: string;
  /** Full document title */
  t: string;
  /** Short title without numeric/ADR prefix */
  s: string;
  /** Group label */
  g: string;
  /** Kind: c = core, a = adr, i = il-first */
  k: 'c' | 'a' | 'i';
  /** Optional code prefix ("02", "0026") */
  c: string;
  /** Base-aware URL */
  u: string;
  /** [headingText, slug] tuples for H2 and H3 */
  h: [string, string][];
};

export const GET: APIRoute = async () => {
  const [docs, groups] = await Promise.all([getCollection('docs'), navigation()]);
  const byId = new Map(docs.map((d) => [d.id, d]));

  const entries: SearchEntry[] = [];
  for (const group of groups) {
    for (const item of group.items) {
      const doc = byId.get(item.id);
      if (!doc) continue;
      const { headings } = await render(doc);
      const h: [string, string][] = headings
        .filter((heading) => heading.depth === 2 || heading.depth === 3)
        .map((heading) => [heading.text, heading.slug]);
      entries.push({
        id: item.id,
        t: item.title,
        s: item.short,
        g: group.label,
        k: item.kind === 'adr' ? 'a' : item.kind === 'il-first' ? 'i' : 'c',
        c: item.code,
        u: item.href,
        h,
      });
    }
  }

  return new Response(JSON.stringify(entries), {
    headers: { 'Content-Type': 'application/json; charset=utf-8' },
  });
};
