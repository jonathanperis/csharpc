// Repository lines and files by responsibility, counted at build time, plus a squarified treemap layout.
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';

export type Leaf = {
  name: string;
  slug: string;
  lines: number;
  files: number;
  repoPath?: string;
};

export type Area = {
  key: string;
  name: string;
  summary: string;
  repoPath: string;
  docId: string;
  docLabel: string;
  leaves: Leaf[];
  lines: number;
  files: number;
};

export type RepoMeta = {
  gitSha: string;
  buildDate: string;
  totalLines: number;
  totalFiles: number;
  areaCount: number;
  leafCount: number;
  samples: number;
  conformance1: number;
  conformance2: number;
  realPrograms: number;
  benchmarkPrograms: number;
};

const repo = path.resolve(process.cwd(), '..');
const skipped = new Set(['bin', 'obj', 'node_modules', 'out', '.astro', '.git']);

export function slugify(text: string): string {
  return text
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-|-$/g, '');
}

function walk(dir: string, accept: (file: string) => boolean, out: string[] = []): string[] {
  if (!fs.existsSync(dir)) return out;
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      if (!skipped.has(entry.name)) walk(full, accept, out);
    } else if (accept(full)) {
      out.push(full);
    }
  }
  return out;
}

const lineCount = (file: string) => {
  const text = fs.readFileSync(file, 'utf8');
  return text.length === 0 ? 0 : text.split('\n').length - (text.endsWith('\n') ? 1 : 0);
};
const ext = (...exts: string[]) => (f: string) => exts.some((e) => f.endsWith(e));
const files = (rel: string, accept: (f: string) => boolean, deep = true) => {
  const dir = path.join(repo, rel);
  if (deep) return walk(dir, accept);
  return fs.existsSync(dir)
    ? fs.readdirSync(dir).map((n) => path.join(dir, n)).filter((f) => fs.statSync(f).isFile() && accept(f))
    : [];
};

/** Files sorted into named groups by the first rule whose pattern matches the file name. */
function classify(list: string[], rules: [string, RegExp][], fallback: string): Leaf[] {
  const groups = new Map<string, Leaf>();
  for (const file of list) {
    const name = path.basename(file);
    const label = rules.find(([, pattern]) => pattern.test(name))?.[0] ?? fallback;
    const leaf = groups.get(label) ?? { name: label, slug: slugify(label), lines: 0, files: 0 };
    leaf.lines += lineCount(file);
    leaf.files += 1;
    groups.set(label, leaf);
  }
  return [...groups.values()];
}

const leaf = (name: string, list: string[], repoPath?: string): Leaf => ({
  name,
  slug: slugify(name),
  lines: list.reduce((s, f) => s + lineCount(f), 0),
  files: list.length,
  ...(repoPath ? { repoPath } : {}),
});

let cachedAreas: Area[] | undefined;

export function measure(): Area[] {
  if (cachedAreas) return cachedAreas;

  const cs = ext('.cs');
  const codegen = classify(
    files('src/Csharpc/CodeGen', cs),
    [
      ['IL front-end lowering', /(^|\.)Il[A-Z]|\.Il\.cs$|DynamicIl|IlOperations/],
      ['Reflection & metadata', /Reflection|TypeInfo|Attributes|AssemblyTypes|MemberRecords|NestedTypes|DynamicDependency/],
      ['C# dynamic', /Dynamic/],
      ['Generics & dispatch', /Generic|Interfaces|VTables|InterfaceStubs|Devirtual|ExactTypes|Dictionar/],
      ['Exceptions & stack traces', /Exception|Filters|StackTrace|DebugInfo/],
      ['Async & threading', /Async|Thread|Coroutine|Concurrent|Task|Barrier|Lock/],
      ['Interop & unsafe code', /PInvoke|NativeCall|Marshal|ReverseThunk|Unsafe|FunctionPointer|Callback/],
      ['Library mapping (intrinsics)', /Intrinsic|BclValueTypes|CoreLib|\.Bcl|Primitives|Simd|Int128|Decimal|Number|String|Console/],
      ['Types & layout', /Struct|TypeMapper|Record|Tuple|Enum|DisplayClass|Closure|Layout|Boxing|Mangler/],
      ['Optimization', /HeapToStack|Escape|Inline|Optimi/],
    ],
    'Core lowering',
  );

  const runtime = classify(
    files('src/runtime', ext('.c', '.h'), false),
    [
      ['Garbage collector', /gc|alloc|heap|memory|nursery|card/],
      ['Exceptions & unwinding', /eh|unwind|except|trace|signal/],
      ['Threads & async', /thread|async|task|sync|monitor|timer/],
      ['Interop & OS', /pinvoke|os|file|env|process|socket|dl/],
      ['Types & objects', /type|reflect|records|object|array|enum|bcl/],
      ['Strings & console', /string|console|format|number|utf|text|span/],
    ],
    'Startup & helpers',
  );
  runtime.push(leaf('ICU shim (from .NET)', files('src/runtime/globalization', ext('.c', '.h')), 'src/runtime/globalization'));

  const corelibDirs: Record<string, string> = {
    Crypto: 'Crypto & TLS',
    Net: 'Networking',
    IO: 'IO & OS contract',
    Reflection: 'Reflection',
    Tasks: 'Tasks & async',
    Globalization: 'Globalization contract',
    Text: 'Text',
    Threading: 'Threading',
    Serialization: 'Serialization',
    Numerics: 'Numerics',
  };
  const corelib: Leaf[] = [];
  const corelibRoot = path.join(repo, 'src/Csharpc/corelib');
  const otherDirs: string[] = [];
  for (const entry of fs.existsSync(corelibRoot) ? fs.readdirSync(corelibRoot, { withFileTypes: true }) : []) {
    if (!entry.isDirectory()) continue;
    const relDir = `src/Csharpc/corelib/${entry.name}`;
    const list = files(relDir, cs);
    if (corelibDirs[entry.name]) corelib.push(leaf(corelibDirs[entry.name], list, relDir));
    else otherDirs.push(...list);
  }
  corelib.push(
    ...classify(
      [...files('src/Csharpc/corelib', cs, false), ...otherDirs],
      [
        ['Collections & LINQ', /List|Dictionary|Collection|Set|Queue|Stack|Array|Linq|Enumerable|Span|Memory|Hashtable/],
        ['Strings & text', /String|Text|Char|Rune|Utf|Encoding|Regex|Interpolat|Format|Parse|Json/],
        ['Numbers, dates & math', /Number|Int|Decimal|Double|Float|Math|Date|Time|Guid|Version|Half|Convert|BigInteger|Random/],
        ['Runtime support', /Reflect|Type|Attribute|Runtime|Core|Upstream|Shadow|Environment|AppContext|GC|Activator|Resource/],
        ['Exceptions & diagnostics', /Exception|Stack|Diagnostic|Trace|Debug|Event/],
        ['Threading & tasks', /Thread|Task|Lock|Monitor|Timer|Cancel|Lazy|Async|Interlocked|Wait|Semaphore|Mutex/],
      ],
      'Other library members',
    ),
  );
  const merged = new Map<string, Leaf>();
  for (const l of corelib) {
    const key = l.name === 'Threading & tasks' ? 'Threading' : l.name;
    const existing = merged.get(key);
    if (existing) {
      existing.lines += l.lines;
      existing.files += l.files;
      if (l.repoPath && !existing.repoPath) existing.repoPath = l.repoPath;
    } else {
      merged.set(key, { ...l, name: key, slug: slugify(key) });
    }
  }

  const rawAreas: Omit<Area, 'lines' | 'files'>[] = [
    {
      key: 'codegen',
      name: 'Code generation',
      summary: 'Roslyn CFG and IL to LLVM IR: one partial per feature area',
      repoPath: 'src/Csharpc/CodeGen',
      docId: '03-lowering',
      docLabel: 'Lowering',
      leaves: codegen,
    },
    {
      key: 'frontend',
      name: 'Front ends & driver',
      summary: 'C# sources, projects and IL in; linking, LLVM and targets out',
      repoPath: 'src/Csharpc/Frontend',
      docId: '02-architecture',
      docLabel: 'Architecture',
      leaves: [
        leaf('Roslyn front end', files('src/Csharpc/Frontend', cs, false), 'src/Csharpc/Frontend'),
        leaf('IL front end', files('src/Csharpc/Frontend/Il', cs), 'src/Csharpc/Frontend/Il'),
        leaf('Driver & toolchain', files('src/Csharpc/Driver', cs), 'src/Csharpc/Driver'),
        leaf('LLVM bindings', files('src/Csharpc/Llvm', cs), 'src/Csharpc/Llvm'),
        leaf('WebAssembly passes', files('src/Csharpc/Wasm', cs), 'src/Csharpc/Wasm'),
        leaf('MSBuild SDK', files('src/Csharpc.Sdk', ext('.cs', '.props', '.targets', '.csproj')), 'src/Csharpc.Sdk'),
        leaf('Types served from .NET IL (lists)', files('src/Csharpc/upstream-types', ext('.txt')), 'src/Csharpc/upstream-types'),
      ],
    },
    {
      key: 'runtime',
      name: 'C runtime (csrt)',
      summary: 'GC, exception dispatch, threads and OS boundaries in C',
      repoPath: 'src/runtime',
      docId: '04-runtime',
      docLabel: 'Runtime',
      leaves: runtime,
    },
    {
      key: 'corelib',
      name: 'Corelib',
      summary: 'Library code in C#: BCL types csharpc provides and the contracts the framework IL calls',
      repoPath: 'src/Csharpc/corelib',
      docId: '12-corelib',
      docLabel: 'Corelib',
      leaves: [...merged.values()],
    },
    {
      key: 'tests',
      name: 'Tests',
      summary: 'Programs whose expected output is recorded from real .NET',
      repoPath: 'tests',
      docId: '05-testing',
      docLabel: 'Testing',
      leaves: [
        leaf('Differential samples', files('tests/samples', cs), 'tests/samples'),
        leaf('Conformance corpora', [...files('tests/conformance', cs), ...files('tests/conformance2', cs)], 'tests/conformance'),
        leaf('Projects & IL', files('tests/projects', cs), 'tests/projects'),
        leaf('Real-world programs', files('tests/programs', cs), 'tests/programs'),
        leaf('Test scripts', files('tests', ext('.sh'), false), 'tests'),
      ],
    },
    {
      key: 'support',
      name: 'Tools, docs & CI',
      summary: 'The slicer, fuzzers, bootstrap, benchmarks, these docs and the workflows',
      repoPath: 'tools',
      docId: '06-roadmap',
      docLabel: 'Roadmap',
      leaves: [
        leaf('Documentation', files('docs', ext('.md')), 'docs'),
        leaf('Tools', files('tools', ext('.cs', '.sh', '.py')), 'tools'),
        leaf('Benchmarks', files('benchmarks', ext('.cs', '.sh')), 'benchmarks'),
        leaf('CI workflows', files('.github', ext('.yml')), '.github/workflows'),
      ],
    },
  ];

  cachedAreas = rawAreas.map((a) => {
    const leaves = a.leaves.filter((l) => l.lines > 0).sort((x, y) => y.lines - x.lines);
    return {
      ...a,
      leaves,
      lines: leaves.reduce((s, l) => s + l.lines, 0),
      files: leaves.reduce((s, l) => s + l.files, 0),
    };
  });
  return cachedAreas;
}

function readGitSha(): string {
  try {
    const sha = execFileSync('git', ['rev-parse', '--short', 'HEAD'], {
      cwd: repo,
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'ignore'],
    }).trim();
    if (sha) return sha;
  } catch {
    // Fall back to CI environment or local marker when .git is absent.
  }
  return process.env.GITHUB_SHA?.slice(0, 7) ?? 'local';
}

let cachedMeta: RepoMeta | undefined;

export function repoMeta(): RepoMeta {
  if (cachedMeta) return cachedMeta;
  const areas = measure();
  const cs = ext('.cs');
  cachedMeta = {
    gitSha: readGitSha(),
    buildDate: new Date().toISOString().slice(0, 10),
    totalLines: areas.reduce((s, a) => s + a.lines, 0),
    totalFiles: areas.reduce((s, a) => s + a.files, 0),
    areaCount: areas.length,
    leafCount: areas.reduce((s, a) => s + a.leaves.length, 0),
    samples: files('tests/samples', cs).length,
    conformance1: files('tests/conformance', cs).length,
    conformance2: files('tests/conformance2', cs).length,
    realPrograms: files('tests/programs', cs).length,
    benchmarkPrograms: files('benchmarks/programs', cs).length,
  };
  return cachedMeta;
}

export type Rect = { x: number; y: number; w: number; h: number };

/** Squarified treemap (Bruls, Huizing, van Wijk): values laid out in rows that keep each rectangle close to square. */
export function squarify<T>(items: T[], value: (t: T) => number, rect: Rect): (T & Rect)[] {
  const total = items.reduce((s, t) => s + value(t), 0);
  if (total <= 0) return [];
  const scale = (rect.w * rect.h) / total;
  const queue = items.map((t) => ({ t, area: value(t) * scale })).sort((a, b) => b.area - a.area);
  const out: (T & Rect)[] = [];
  let { x, y, w, h } = rect;
  const worst = (row: number[], side: number) => {
    const sum = row.reduce((s, a) => s + a, 0);
    return Math.max(...row.map((a) => Math.max((side * side * a) / (sum * sum), (sum * sum) / (side * side * a))));
  };
  while (queue.length) {
    const side = Math.min(w, h);
    const row = [queue.shift()!];
    while (queue.length && worst([...row.map((r) => r.area), queue[0].area], side) <= worst(row.map((r) => r.area), side)) {
      row.push(queue.shift()!);
    }
    const sum = row.reduce((s, r) => s + r.area, 0);
    const thickness = sum / side;
    let offset = 0;
    for (const r of row) {
      const length = r.area / thickness;
      out.push(
        w >= h
          ? { ...r.t, x, y: y + offset, w: thickness, h: length }
          : { ...r.t, x: x + offset, y, w: length, h: thickness },
      );
      offset += length;
    }
    if (w >= h) {
      x += thickness;
      w -= thickness;
    } else {
      y += thickness;
      h -= thickness;
    }
  }
  return out;
}
