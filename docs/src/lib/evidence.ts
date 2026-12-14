// Build-time parsers for repo-grounded benchmark, security, and compatibility evidence.
// Assertions fail the static build loudly if upstream Markdown tables change schema.
import fs from 'node:fs';
import path from 'node:path';

const repo = path.resolve(process.cwd(), '..');

export type BenchRow = {
  name: string;
  csharpcO2Cpu: number;
  jitCpu: number;
  aotCpu: number;
  csharpcSizeKiB: number;
  aotSizeKiB: number;
  vsAot: 'faster' | 'tie' | 'slower';
};

export type ChecksecRow = {
  binary: string;
  pie: string;
  relro: string;
  nx: string;
  canary: string;
  fortify: string;
  cet: string;
};

export type EvidenceData = {
  benchmarks: {
    date: string;
    runId: string;
    runUrl: string;
    commit: string;
    total: number;
    beatsJit: number;
    beatsAot: number;
    tiesAot: number;
    slowerNames: string[];
    minSizeKiB: number;
    maxSizeKiB: number;
    minAotSizeKiB: number;
    maxAotSizeKiB: number;
    spotlight: BenchRow[];
  };
  helloWorld: {
    sizeKiB: number;
    budgetKiB: number;
    aotSizeKiB: number;
    startupMs: string;
    aotStartupMs: string;
    jitStartupMs: string;
    peakRssMiB: string;
    aotPeakRssMiB: string;
    jitPeakRssMiB: string;
  };
  security: {
    rows: ChecksecRow[];
  };
  compatibility: {
    date: string;
    passed: number;
    denominator: number;
    pct: string;
    compileErrors: number;
    compileCrashes: number;
    runtimeCrashes: number;
    medianSizeKiB: number;
    aotMedianSizeKiB: number;
    smallerCount: number;
    medianCompileSec: string;
    aotMedianCompileSec: string;
  };
  techempower: {
    date: string;
    better: number;
    ties: number;
    worse: number;
    total: number;
    pct: string;
    startup: string;
    exeSize: string;
    buildTime: string;
  };
};

function readRepoFile(rel: string): string {
  const full = path.join(repo, rel);
  if (!fs.existsSync(full)) throw new Error(`evidence.ts: missing source file ${rel}`);
  return fs.readFileSync(full, 'utf8');
}

function assertMatch(text: string, re: RegExp, label: string): RegExpMatchArray {
  const m = text.match(re);
  if (!m) throw new Error(`evidence.ts: failed to parse ${label}`);
  return m;
}

function stripMd(cell: string): string {
  return cell.replace(/\*\*/g, '').replace(/`/g, '').trim();
}

function parseIntStrict(raw: string, label: string): number {
  const n = Number.parseInt(raw.replace(/,/g, ''), 10);
  if (!Number.isFinite(n)) throw new Error(`evidence.ts: expected integer for ${label}, got "${raw}"`);
  return n;
}

function parseWallCpu(cell: string, label: string): number {
  const parts = stripMd(cell).split('/');
  if (parts.length !== 2) throw new Error(`evidence.ts: expected wall/CPU cell for ${label}, got "${cell}"`);
  return parseIntStrict(parts[1], `${label} CPU`);
}

function extractTableRows(section: string): string[][] {
  const lines = section.split('\n');
  const rows: string[][] = [];
  let inTable = false;
  for (const line of lines) {
    const trimmed = line.trim();
    if (trimmed.startsWith('|') && trimmed.endsWith('|')) {
      const cells = trimmed.slice(1, -1).split('|').map((c) => c.trim());
      if (cells.every((c) => /^:?-+:?$/.test(c))) {
        inTable = true;
        continue;
      }
      if (inTable) rows.push(cells);
    } else if (inTable) {
      break;
    }
  }
  return rows;
}

function parseHelloBudgetKiB(txt: string): number {
  const m = assertMatch(txt, /^linux-x86_64\s+hello\s+(\d+)\s*$/m, 'hello world linux-x86_64 size budget');
  return Math.round(parseIntStrict(m[1], 'hello world size budget bytes') / 1024);
}

function parseBenchmarks(md: string, helloBudgetKiB: number): Pick<EvidenceData, 'benchmarks' | 'helloWorld'> {
  const header = assertMatch(md, /^## CI results \([^,]+,\s*(\d{4}-\d{2}-\d{2})\)/m, 'CI results date');
  const runMeta = assertMatch(
    md,
    /workflow run \[(\d+)\]\((https:\/\/github\.com\/jonathanperis\/csharpc\/actions\/runs\/\d+)\)\s+on `main` at `([0-9a-f]+)`/,
    'CI workflow run metadata',
  );

  const x64Start = md.indexOf('### x86-64');
  const armStart = md.indexOf('### arm64');
  if (x64Start < 0 || armStart <= x64Start) {
    throw new Error('evidence.ts: failed to locate x86-64 CI benchmark section');
  }
  const x64Rows = extractTableRows(md.slice(x64Start, armStart));
  if (x64Rows.length < 10) {
    throw new Error(`evidence.ts: expected >= 10 x86-64 benchmark rows, got ${x64Rows.length}`);
  }

  const parsed: BenchRow[] = x64Rows.map((cells) => {
    const name = stripMd(cells[0]);
    const csharpcO2Cpu = parseWallCpu(cells[1], `${name} csharpc -O2`);
    const jitCpu = parseWallCpu(cells[3], `${name} JIT`);
    const aotCpu = parseWallCpu(cells[4], `${name} NativeAOT`);
    const csharpcSizeKiB = parseIntStrict(stripMd(cells[6]), `${name} csharpc size`);
    const aotSizeKiB = parseIntStrict(stripMd(cells[7]), `${name} NativeAOT size`);
    const relDiff = (csharpcO2Cpu - aotCpu) / aotCpu;
    const vsAot: BenchRow['vsAot'] = Math.abs(relDiff) <= 0.02 ? 'tie' : csharpcO2Cpu < aotCpu ? 'faster' : 'slower';
    return { name, csharpcO2Cpu, jitCpu, aotCpu, csharpcSizeKiB, aotSizeKiB, vsAot };
  });

  const beatsJit = parsed.filter((r) => r.csharpcO2Cpu < r.jitCpu).length;
  const beatsAot = parsed.filter((r) => r.vsAot === 'faster').length;
  const tiesAot = parsed.filter((r) => r.vsAot === 'tie').length;
  const slowerNames = parsed.filter((r) => r.vsAot === 'slower').map((r) => r.name);

  const spotlightOrder = ['fib', 'binarytrees', 'strbuild', 'mandelbrot', 'fileio'];
  const spotlight = spotlightOrder.map((name) => {
    const row = parsed.find((r) => r.name === name);
    if (!row) throw new Error(`evidence.ts: spotlight benchmark "${name}" not found in x86-64 table`);
    return row;
  });

  // Binary size & start-up / memory tables under "## Size, start-up, memory and compile time"
  const sizeSectionIdx = md.indexOf('## Size, start-up, memory and compile time');
  if (sizeSectionIdx < 0) throw new Error('evidence.ts: missing Size, start-up, memory section');
  const sizeSection = md.slice(sizeSectionIdx);

  const sizeRows = extractTableRows(sizeSection.slice(sizeSection.indexOf('**Binary size**')));
  const helloSize = sizeRows.find((r) => stripMd(r[0]) === 'hello world');
  if (!helloSize) throw new Error('evidence.ts: missing hello world row in Binary size table');

  const startupRows = extractTableRows(sizeSection.slice(sizeSection.indexOf('**Start-up and memory:**')));
  const helloStartIdx = startupRows.findIndex((r) => stripMd(r[0]) === 'hello world');
  if (helloStartIdx < 0 || helloStartIdx + 1 >= startupRows.length) {
    throw new Error('evidence.ts: missing hello world rows in Start-up and memory table');
  }
  const startupRow = startupRows[helloStartIdx];
  const rssRow = startupRows[helloStartIdx + 1];

  return {
    benchmarks: {
      date: header[1],
      runId: runMeta[1],
      runUrl: runMeta[2],
      commit: runMeta[3],
      total: parsed.length,
      beatsJit,
      beatsAot,
      tiesAot,
      slowerNames,
      minSizeKiB: Math.min(...parsed.map((r) => r.csharpcSizeKiB)),
      maxSizeKiB: Math.max(...parsed.map((r) => r.csharpcSizeKiB)),
      minAotSizeKiB: Math.min(...parsed.map((r) => r.aotSizeKiB)),
      maxAotSizeKiB: Math.max(...parsed.map((r) => r.aotSizeKiB)),
      spotlight,
    },
    helloWorld: {
      sizeKiB: parseIntStrict(stripMd(helloSize[1]).replace(/\s*KiB$/, ''), 'hello world size'),
      budgetKiB: helloBudgetKiB,
      aotSizeKiB: parseIntStrict(stripMd(helloSize[3]).replace(/\s*KiB$/, ''), 'NativeAOT hello world size'),
      startupMs: stripMd(startupRow[2]),
      aotStartupMs: stripMd(startupRow[3]),
      jitStartupMs: stripMd(startupRow[4]),
      peakRssMiB: stripMd(rssRow[2]),
      aotPeakRssMiB: stripMd(rssRow[3]),
      jitPeakRssMiB: stripMd(rssRow[4]),
    },
  };
}

function parseSecurity(md: string): EvidenceData['security'] {
  const idx = md.indexOf('`tools/checksec.sh` on the same hello world:');
  if (idx < 0) throw new Error('evidence.ts: failed to locate checksec table in docs/17-security.md');
  const rows = extractTableRows(md.slice(idx));
  if (rows.length < 4) throw new Error(`evidence.ts: expected >= 4 checksec rows, got ${rows.length}`);

  const parsed: ChecksecRow[] = rows
    .filter((r) => !stripMd(r[0]).includes('--hardening none'))
    .map((r) => ({
      binary: stripMd(r[0]),
      pie: stripMd(r[1]),
      relro: stripMd(r[2]),
      nx: stripMd(r[3]),
      canary: stripMd(r[4]),
      fortify: stripMd(r[5]),
      cet: stripMd(r[6]),
    }));

  if (parsed.length < 3) throw new Error('evidence.ts: checksec table missing required rows');
  return { rows: parsed };
}

function parseCompatibility(md: string): EvidenceData['compatibility'] {
  const dateMatch = assertMatch(
    md,
    /Latest run \(scheduled `Compatibility` run of (\d{4}-\d{2}-\d{2})/,
    'compatibility run date',
  );
  const denomMatch = assertMatch(
    md,
    /\*\*NativeAOT-working \(the denominator\)\*\*\s*\|\s*\*\*(\d+)\*\*/,
    'compatibility denominator',
  );
  const passMatch = assertMatch(
    md,
    /\*\*parity: csharpc PASS among them\*\*\s*\|\s*\*\*(\d+)\s*\(([\d.]+)\s*%\)\*\*/,
    'compatibility parity pass count',
  );
  const crashMatch = assertMatch(
    md,
    /csharpc COMPILE-ERROR \/ COMPILE-CRASH \/ RUNTIME-CRASH among them\s*\|\s*(\d+)\s*\/\s*(\d+)\s*\/\s*(\d+)/,
    'compatibility error/crash counts',
  );
  const sizeMatch = assertMatch(
    md,
    /executable size median (\d[\d,]*) KiB vs\s*(\d[\d,]*) KiB[^;]*smaller on (\d+) of \d+/,
    'compatibility median executable size',
  );
  const compileMatch = assertMatch(
    md,
    /compile time median ([\d.]+\s*s) vs ([\d.]+\s*s)/,
    'compatibility median compile time',
  );

  return {
    date: dateMatch[1],
    denominator: parseIntStrict(denomMatch[1], 'compatibility denominator'),
    passed: parseIntStrict(passMatch[1], 'compatibility passed'),
    pct: `${passMatch[2]}%`,
    compileErrors: parseIntStrict(crashMatch[1], 'compile errors'),
    compileCrashes: parseIntStrict(crashMatch[2], 'compile crashes'),
    runtimeCrashes: parseIntStrict(crashMatch[3], 'runtime crashes'),
    medianSizeKiB: parseIntStrict(sizeMatch[1], 'median size'),
    aotMedianSizeKiB: parseIntStrict(sizeMatch[2], 'NativeAOT median size'),
    smallerCount: parseIntStrict(sizeMatch[3], 'smaller count'),
    medianCompileSec: compileMatch[1],
    aotMedianCompileSec: compileMatch[2],
  };
}

function parseTechEmpower(md: string): EvidenceData['techempower'] {
  const idx = md.indexOf('## M7 TechEmpower');
  if (idx < 0) throw new Error('evidence.ts: missing M7 TechEmpower section in benchmarks/RESULTS.md');
  const sec = md.slice(idx);
  const dateMatch = assertMatch(sec, /On `main` on (\d{4}-\d{2}-\d{2})/, 'TechEmpower date');
  const verdictMatch = assertMatch(
    sec,
    /\*\*(\d+) better, (\d+) ties, (\d+) worse\*\* of (\d+) metrics vs NativeAOT \(\*\*([\d.]+)\s*%\*\*/,
    'TechEmpower verdict',
  );
  const startupMatch = assertMatch(sec, /start-up \(`([^`]+)`\)/, 'TechEmpower start-up');
  const sizeMatch = assertMatch(sec, /binary size \(`([^`]+)`\)/, 'TechEmpower binary size');
  const buildMatch = assertMatch(sec, /build time \(`([^`]+)`/, 'TechEmpower build time');
  return {
    date: dateMatch[1],
    better: parseIntStrict(verdictMatch[1], 'TechEmpower better'),
    ties: parseIntStrict(verdictMatch[2], 'TechEmpower ties'),
    worse: parseIntStrict(verdictMatch[3], 'TechEmpower worse'),
    total: parseIntStrict(verdictMatch[4], 'TechEmpower total'),
    pct: `${verdictMatch[5]}%`,
    startup: startupMatch[1],
    exeSize: sizeMatch[1],
    buildTime: buildMatch[1],
  };
}

let cachedEvidence: EvidenceData | undefined;

export function loadEvidence(): EvidenceData {
  if (cachedEvidence) return cachedEvidence;
  const benchMd = readRepoFile('benchmarks/RESULTS.md');
  const helloBudgetTxt = readRepoFile('tests/size/budgets/hello.txt');
  const secMd = readRepoFile('docs/17-security.md');
  const compatMd = readRepoFile('docs/18-compatibility.md');

  const { benchmarks, helloWorld } = parseBenchmarks(benchMd, parseHelloBudgetKiB(helloBudgetTxt));
  cachedEvidence = {
    benchmarks,
    helloWorld,
    security: parseSecurity(secMd),
    compatibility: parseCompatibility(compatMd),
    techempower: parseTechEmpower(benchMd),
  };
  return cachedEvidence;
}
