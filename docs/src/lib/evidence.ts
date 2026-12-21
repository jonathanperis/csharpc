// Build-time parsers for repo-grounded benchmark, security, and compatibility evidence.
// Assertions fail the static build loudly if upstream Markdown tables change schema.
import fs from 'node:fs';
import path from 'node:path';

const repo = path.resolve(process.cwd(), '..');

export type BenchRow = {
  name: string;
  csharpcO2Wall: number;
  csharpcO2Cpu: number;
  jitWall: number;
  jitCpu: number;
  aotWall: number;
  aotCpu: number;
  csharpcSizeKiB: number;
  aotSizeKiB: number;
  speedupVsJit: number;
  speedupVsAot: number;
  sizeRatioVsAot: number;
  vsAot: 'faster' | 'tie' | 'slower';
};

export type SizeScaleRow = {
  label: string;
  context: string;
  csharpcKiB: number;
  aotKiB: number;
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
    arm64BeatsJit: number;
    arm64BeatsAot: number;
    arm64TiesAot: number;
    arm64SlowerNames: string[];
    minSizeKiB: number;
    maxSizeKiB: number;
    minAotSizeKiB: number;
    maxAotSizeKiB: number;
    spotlight: BenchRow[];
    x64: BenchRow[];
    arm64: BenchRow[];
    sizeScale: SizeScaleRow[];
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
    publishAot: {
      date: string;
      better: number;
      ties: number;
      worse: number;
      total: number;
      pct: string;
      exeSize: string;
      containerSize: string;
      startup: string;
      buildTime: string;
    };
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

function parseWallCpu(cell: string, label: string): { wall: number; cpu: number } {
  const parts = stripMd(cell).split('/');
  if (parts.length !== 2) throw new Error(`evidence.ts: expected wall/CPU cell for ${label}, got "${cell}"`);
  return {
    wall: parseIntStrict(parts[0], `${label} wall`),
    cpu: parseIntStrict(parts[1], `${label} CPU`),
  };
}

function round2(n: number): number {
  return Number(n.toFixed(2));
}

function parseBenchTable(section: string, archLabel: string): BenchRow[] {
  const rows = extractTableRows(section);
  if (rows.length < 10) {
    throw new Error(`evidence.ts: expected >= 10 ${archLabel} benchmark rows, got ${rows.length}`);
  }

  return rows.map((cells) => {
    const name = stripMd(cells[0]);
    const cO2 = parseWallCpu(cells[1], `${name} (${archLabel}) csharpc -O2`);
    const jit = parseWallCpu(cells[3], `${name} (${archLabel}) JIT`);
    const aot = parseWallCpu(cells[4], `${name} (${archLabel}) NativeAOT`);
    const csharpcSizeKiB = parseIntStrict(stripMd(cells[6]), `${name} (${archLabel}) csharpc size`);
    const aotSizeKiB = parseIntStrict(stripMd(cells[7]), `${name} (${archLabel}) NativeAOT size`);
    const relDiff = (cO2.cpu - aot.cpu) / aot.cpu;
    const vsAot: BenchRow['vsAot'] = Math.abs(relDiff) <= 0.02 ? 'tie' : cO2.cpu < aot.cpu ? 'faster' : 'slower';
    return {
      name,
      csharpcO2Wall: cO2.wall,
      csharpcO2Cpu: cO2.cpu,
      jitWall: jit.wall,
      jitCpu: jit.cpu,
      aotWall: aot.wall,
      aotCpu: aot.cpu,
      csharpcSizeKiB,
      aotSizeKiB,
      speedupVsJit: round2(jit.cpu / cO2.cpu),
      speedupVsAot: round2(aot.cpu / cO2.cpu),
      sizeRatioVsAot: round2(aotSizeKiB / csharpcSizeKiB),
      vsAot,
    };
  });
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

function parseBenchmarks(
  md: string,
  helloBudgetKiB: number,
  compatibility: EvidenceData['compatibility'],
  techempower: EvidenceData['techempower'],
): Pick<EvidenceData, 'benchmarks' | 'helloWorld'> {
  const header = assertMatch(md, /^## CI results \([^,]+,\s*(\d{4}-\d{2}-\d{2})\)/m, 'CI results date');
  const runMeta = assertMatch(
    md,
    /workflow run \[(\d+)\]\((https:\/\/github\.com\/jonathanperis\/csharpc\/actions\/runs\/\d+)\)\s+on `main` at `([0-9a-f]+)`/,
    'CI workflow run metadata',
  );

  const x64Start = md.indexOf('### x86-64');
  const armStart = md.indexOf('### arm64');
  const tfbStart = md.indexOf('## TechEmpower (ASP.NET Core Platform)');
  if (x64Start < 0 || armStart <= x64Start || tfbStart <= armStart) {
    throw new Error('evidence.ts: failed to locate x86-64 / arm64 CI benchmark sections');
  }
  const x64 = parseBenchTable(md.slice(x64Start, armStart), 'x86-64');
  const arm64 = parseBenchTable(md.slice(armStart, tfbStart), 'arm64');

  const beatsJit = x64.filter((r) => r.csharpcO2Cpu < r.jitCpu).length;
  const beatsAot = x64.filter((r) => r.vsAot === 'faster').length;
  const tiesAot = x64.filter((r) => r.vsAot === 'tie').length;
  const slowerNames = x64.filter((r) => r.vsAot === 'slower').map((r) => r.name);

  const arm64BeatsJit = arm64.filter((r) => r.csharpcO2Cpu < r.jitCpu).length;
  const arm64BeatsAot = arm64.filter((r) => r.vsAot === 'faster').length;
  const arm64TiesAot = arm64.filter((r) => r.vsAot === 'tie').length;
  const arm64SlowerNames = arm64.filter((r) => r.vsAot === 'slower').map((r) => r.name);

  const spotlightOrder = ['fib', 'binarytrees', 'strbuild', 'mandelbrot', 'fileio'];
  const spotlight = spotlightOrder.map((name) => {
    const row = x64.find((r) => r.name === name);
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

  const helloWorld: EvidenceData['helloWorld'] = {
    sizeKiB: parseIntStrict(stripMd(helloSize[1]).replace(/\s*KiB$/, ''), 'hello world size'),
    budgetKiB: helloBudgetKiB,
    aotSizeKiB: parseIntStrict(stripMd(helloSize[3]).replace(/\s*KiB$/, ''), 'NativeAOT hello world size'),
    startupMs: stripMd(startupRow[2]),
    aotStartupMs: stripMd(startupRow[3]),
    jitStartupMs: stripMd(startupRow[4]),
    peakRssMiB: stripMd(rssRow[2]),
    aotPeakRssMiB: stripMd(rssRow[3]),
    jitPeakRssMiB: stripMd(rssRow[4]),
  };

  const hardenedHelloMatch = assertMatch(
    md,
    /with default security hardening enabled later, hello world is ~(\d+)\s*KiB/,
    'hardened hello world size',
  );
  const hardenedHelloKiB = parseIntStrict(hardenedHelloMatch[1], 'hardened hello world KiB');

  const binTrees = x64.find((r) => r.name === 'binarytrees');
  const wordFreq = x64.find((r) => r.name === 'wordfreq');
  if (!binTrees || !wordFreq) {
    throw new Error('evidence.ts: missing binarytrees or wordfreq row for sizeScale');
  }
  const tfbSizeMatch = assertMatch(
    techempower.exeSize,
    /^([\d.]+)\s+vs\s+([\d.]+)\s+MiB$/,
    'TechEmpower MiB size comparison',
  );
  const tfbCsharpcKiB = Math.round(Number.parseFloat(tfbSizeMatch[1]) * 1024);
  const tfbAotKiB = Math.round(Number.parseFloat(tfbSizeMatch[2]) * 1024);

  const sizeScale: SizeScaleRow[] = [
    {
      label: 'Hello World',
      context: 'Hardened console ELF',
      csharpcKiB: hardenedHelloKiB,
      aotKiB: helloWorld.aotSizeKiB,
    },
    {
      label: 'Binary Trees',
      context: 'GC-heavy allocation benchmark',
      csharpcKiB: binTrees.csharpcSizeKiB,
      aotKiB: binTrees.aotSizeKiB,
    },
    {
      label: 'Word Frequency',
      context: 'Dictionary + LINQ + file I/O',
      csharpcKiB: wordFreq.csharpcSizeKiB,
      aotKiB: wordFreq.aotSizeKiB,
    },
    {
      label: `Microsoft ${compatibility.passed}-app median`,
      context: 'dotnet/samples + dotnet/docs',
      csharpcKiB: compatibility.medianSizeKiB,
      aotKiB: compatibility.aotMedianSizeKiB,
    },
    {
      label: 'ASP.NET Core TechEmpower',
      context: 'Kestrel + Npgsql + RazorSlices + STJ',
      csharpcKiB: tfbCsharpcKiB,
      aotKiB: tfbAotKiB,
    },
  ];

  return {
    benchmarks: {
      date: header[1],
      runId: runMeta[1],
      runUrl: runMeta[2],
      commit: runMeta[3],
      total: x64.length,
      beatsJit,
      beatsAot,
      tiesAot,
      slowerNames,
      arm64BeatsJit,
      arm64BeatsAot,
      arm64TiesAot,
      arm64SlowerNames,
      minSizeKiB: Math.min(...x64.map((r) => r.csharpcSizeKiB)),
      maxSizeKiB: Math.max(...x64.map((r) => r.csharpcSizeKiB)),
      minAotSizeKiB: Math.min(...x64.map((r) => r.aotSizeKiB)),
      maxAotSizeKiB: Math.max(...x64.map((r) => r.aotSizeKiB)),
      spotlight,
      x64,
      arm64,
      sizeScale,
    },
    helloWorld,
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
  const idx = md.indexOf('## TechEmpower (ASP.NET Core Platform)');
  if (idx < 0) {
    throw new Error('evidence.ts: missing TechEmpower (ASP.NET Core Platform) section in benchmarks/RESULTS.md');
  }
  const sec = md.slice(idx);
  const nextH2 = sec.indexOf('\n## ', 1);
  const boundedSec = nextH2 >= 0 ? sec.slice(0, nextH2) : sec;

  const pubHeading = '### Drop-in PublishAot (zero-ILCompiler .NET 11 SDK)';
  const pubIdx = boundedSec.indexOf(pubHeading);
  if (pubIdx < 0) {
    throw new Error('evidence.ts: missing Drop-in PublishAot subsection in benchmarks/RESULTS.md');
  }
  const cliSec = boundedSec.slice(0, pubIdx);
  const pubSec = boundedSec.slice(pubIdx);

  const dateMatch = assertMatch(cliSec, /On `main` on (\d{4}-\d{2}-\d{2})/, 'TechEmpower date');
  const verdictMatch = assertMatch(
    cliSec,
    /\*\*(\d+) better, (\d+) ties, (\d+) worse\*\* of (\d+) metrics vs NativeAOT \(\*\*([\d.]+)\s*%\*\*/,
    'TechEmpower verdict',
  );
  const startupMatch = assertMatch(cliSec, /start-up\s+\(`([^`]+)`\)/, 'TechEmpower start-up');
  const sizeMatch = assertMatch(cliSec, /binary\s+size\s+\(`([^`]+)`\)/, 'TechEmpower binary size');
  const buildMatch = assertMatch(cliSec, /build\s+time\s+\(`([^`]+)`/, 'TechEmpower build time');

  const better = parseIntStrict(verdictMatch[1], 'TechEmpower better');
  const ties = parseIntStrict(verdictMatch[2], 'TechEmpower ties');
  const worse = parseIntStrict(verdictMatch[3], 'TechEmpower worse');
  const total = parseIntStrict(verdictMatch[4], 'TechEmpower total');
  if (better + ties + worse !== total) {
    throw new Error(`evidence.ts: TechEmpower CLI counts ${better}+${ties}+${worse} !== ${total}`);
  }

  const pubDateMatch = assertMatch(pubSec, /On `main` on (\d{4}-\d{2}-\d{2})/, 'TechEmpower PublishAot date');
  const pubVerdictMatch = assertMatch(
    pubSec,
    /\*\*(\d+) better, (\d+) ties, (\d+) worse\*\* of (\d+) metrics vs NativeAOT \(\*\*([\d.]+)\s*%\*\*/,
    'TechEmpower PublishAot verdict',
  );
  const pubExeMatch = assertMatch(pubSec, /executable\s+\(`([^`]+)`\)/, 'TechEmpower PublishAot executable size');
  const pubContainerMatch = assertMatch(
    pubSec,
    /container\s+image\s+\(`([^`]+)`\)/,
    'TechEmpower PublishAot container image size',
  );
  const pubStartupMatch = assertMatch(pubSec, /start-up\s+\(`([^`]+)`\)/, 'TechEmpower PublishAot start-up');
  const pubBuildMatch = assertMatch(pubSec, /build\s+time\s+\(`([^`]+)`\)/, 'TechEmpower PublishAot build time');

  const pubBetter = parseIntStrict(pubVerdictMatch[1], 'TechEmpower PublishAot better');
  const pubTies = parseIntStrict(pubVerdictMatch[2], 'TechEmpower PublishAot ties');
  const pubWorse = parseIntStrict(pubVerdictMatch[3], 'TechEmpower PublishAot worse');
  const pubTotal = parseIntStrict(pubVerdictMatch[4], 'TechEmpower PublishAot total');
  if (pubBetter + pubTies + pubWorse !== pubTotal) {
    throw new Error(`evidence.ts: TechEmpower PublishAot counts ${pubBetter}+${pubTies}+${pubWorse} !== ${pubTotal}`);
  }

  return {
    date: dateMatch[1],
    better,
    ties,
    worse,
    total,
    pct: `${verdictMatch[5]}%`,
    startup: startupMatch[1],
    exeSize: sizeMatch[1],
    buildTime: buildMatch[1],
    publishAot: {
      date: pubDateMatch[1],
      better: pubBetter,
      ties: pubTies,
      worse: pubWorse,
      total: pubTotal,
      pct: `${pubVerdictMatch[5]}%`,
      exeSize: pubExeMatch[1],
      containerSize: pubContainerMatch[1],
      startup: pubStartupMatch[1],
      buildTime: pubBuildMatch[1],
    },
  };
}

let cachedEvidence: EvidenceData | undefined;

export function loadEvidence(): EvidenceData {
  if (cachedEvidence) return cachedEvidence;
  const benchMd = readRepoFile('benchmarks/RESULTS.md');
  const helloBudgetTxt = readRepoFile('tests/size/budgets/hello.txt');
  const secMd = readRepoFile('docs/17-security.md');
  const compatMd = readRepoFile('docs/18-compatibility.md');

  const compatibility = parseCompatibility(compatMd);
  const techempower = parseTechEmpower(benchMd);
  const { benchmarks, helloWorld } = parseBenchmarks(
    benchMd,
    parseHelloBudgetKiB(helloBudgetTxt),
    compatibility,
    techempower,
  );
  cachedEvidence = {
    benchmarks,
    helloWorld,
    security: parseSecurity(secMd),
    compatibility,
    techempower,
  };
  return cachedEvidence;
}
