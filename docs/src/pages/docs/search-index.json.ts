import type { APIRoute } from 'astro';
import { getCollection, render } from 'astro:content';
import { navigation } from '../../lib/nav';
import {
  loadBclReference,
  loadCliReference,
  loadDiagnosticsReference,
  loadMsbuildReference,
  loadRuntimeAbiReference,
} from '../../lib/reference';
import { loadShowcase } from '../../lib/showcase';

export const prerender = true;

export type SearchKind = 'c' | 'a' | 'api' | 'cli' | 'msb' | 'diag' | 'abi' | 'ex';

export type SearchEntry = {
  id: string;
  t: string;
  s: string;
  g: string;
  k: SearchKind;
  c: string;
  u: string;
  h: [string, string][];
};

export const GET: APIRoute = async () => {
  const base = import.meta.env.BASE_URL.replace(/\/$/, '');
  const [docs, groups] = await Promise.all([getCollection('docs'), navigation()]);
  const byId = new Map(docs.map((d) => [d.id, d]));

  const entries: SearchEntry[] = [];
  for (const group of groups) {
    for (const item of group.items) {
      if (item.id.startsWith('ref:')) {
        entries.push({
          id: item.id,
          t: item.title,
          s: item.short,
          g: group.label,
          k: 'api',
          c: '',
          u: item.href,
          h: [],
        });
        continue;
      }
      if (item.id === 'index') {
        entries.push({
          id: item.id,
          t: 'Documentation',
          s: item.short,
          g: group.label,
          k: 'c',
          c: item.code,
          u: item.href,
          h: [
            ['Reference', 'hub-ref-heading'],
            ['Where to start', 'hub-start-heading'],
          ],
        });
        continue;
      }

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
        k: item.kind === 'adr' ? 'a' : 'c',
        c: item.code,
        u: item.href,
        h,
      });
    }
  }

  // Diagnostics (CSLLVM0001 - CSLLVM9999)
  for (const d of loadDiagnosticsReference()) {
    entries.push({
      id: `diag:${d.code}`,
      t: `${d.code} — ${d.title}`,
      s: `${d.code}: ${d.title}`,
      g: `Diagnostics · ${d.severity}`,
      k: 'diag',
      c: d.code,
      u: `${base}/reference/diagnostics/#${d.code.toLowerCase()}`,
      h: [],
    });
  }

  // CLI flags, --ilc compat flags, and env vars
  const cli = loadCliReference();
  for (const f of cli.flags) {
    entries.push({
      id: `cli:${f.flag}`,
      t: `${f.flag} — ${f.description}`,
      s: f.flag,
      g: `CLI · ${f.category}`,
      k: 'cli',
      c: '',
      u: `${base}/reference/cli/?q=${encodeURIComponent(f.flag.split(',')[0].trim())}`,
      h: [],
    });
  }
  for (const e of cli.envVars) {
    entries.push({
      id: `env:${e.name}`,
      t: `${e.name} — ${e.description}`,
      s: e.name,
      g: `Env · ${e.scope}`,
      k: 'cli',
      c: '',
      u: `${base}/reference/cli/?tab=env&q=${encodeURIComponent(e.name.split('=')[0])}`,
      h: [],
    });
  }

  // MSBuild properties & items
  const msbuild = loadMsbuildReference();
  for (const p of msbuild.entries) {
    entries.push({
      id: `msb:${p.name}`,
      t: `${p.name} — ${p.description}`,
      s: p.name,
      g: `MSBuild ${p.kind} · ${p.category}`,
      k: 'msb',
      c: '',
      u: `${base}/reference/msbuild/?q=${encodeURIComponent(p.name)}`,
      h: [],
    });
  }

  // Targets & csrt.h C runtime ABI functions
  const abi = loadRuntimeAbiReference();
  for (const t of abi.targets) {
    entries.push({
      id: `tgt:${t.triple}`,
      t: `${t.triple} (${t.os} ${t.arch})`,
      s: t.triple,
      g: `Target · ${t.ciStatus}`,
      k: 'abi',
      c: '',
      u: `${base}/reference/runtime-abi/#targets`,
      h: [],
    });
  }
  for (const fn of abi.functions) {
    entries.push({
      id: `csrt:${fn.name}`,
      t: fn.signature,
      s: fn.name,
      g: `csrt ABI · ${fn.subsystem}`,
      k: 'abi',
      c: '',
      u: `${base}/reference/runtime-abi/?q=${encodeURIComponent(fn.name)}#csrt-abi`,
      h: [],
    });
  }

  // BCL / CoreLib Shadows / Upstream IL / Compiler Intrinsics
  const bcl = loadBclReference();
  for (const b of bcl.entries) {
    entries.push({
      id: `bcl:${b.id}`,
      t: `${b.fullName} — ${b.detail}`,
      s: b.shortName,
      g: `BCL · ${b.layerLabel} · ${b.namespace}`,
      k: 'api',
      c: '',
      u: `${base}/reference/bcl/?q=${encodeURIComponent(b.shortName)}`,
      h: [],
    });
  }

  // Real C# 15 & .NET 11 showcase specimens
  const showcase = await loadShowcase();
  for (const ex of showcase.examples) {
    entries.push({
      id: `ex:${ex.id}`,
      t: `${ex.fileName} — ${ex.title}`,
      s: `${ex.label} · ${ex.highlightMetric}`,
      g: `Sample · ${ex.category}`,
      k: 'ex',
      c: `${ex.binaryKiB} KiB`,
      u: `${base}/samples/#sample-${ex.id}`,
      h: [],
    });
  }

  return new Response(JSON.stringify(entries), {
    headers: { 'Content-Type': 'application/json; charset=utf-8' },
  });
};
