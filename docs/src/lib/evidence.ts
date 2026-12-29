// Build-time loader for the machine-readable benchmarks/latest.json evidence contract.
// Cross-checks tests/size/budgets/hello.txt and arithmetic invariants so builds fail loudly on drift.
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

export type WasmWorkloadRow = {
  name: string;
  csharpcBytes: number;
  aotBytes: number;
  csharpcBuildSec: number;
  aotBuildSec: number;
  csharpcRunMs: number;
  aotRunMs: number;
  wasip1Bytes: number;
  wasip2SimdMs: number;
};

export type WasmData = {
  date: string;
  commit: string;
  baselineLabel: string;
  toolchain: string;
  simdRefreshDate: string;
  simdRefreshCommit: string;
  browserHelloRawBytes: number;
  browserHelloWasmBytes: number;
  browserHelloJsBytes: number;
  workloads: WasmWorkloadRow[];
};

export type RealWorldAppsData = {
  forkSdkSuites: Array<{ suite: string; passed: number; total: number; note: string }>;
  apps: Array<{ name: string; stack: string; result: string; perf: string; size: string; note: string }>;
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
    unhardenedSizeKiB: number;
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
    fixNote: string;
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
    runId: string;
    better: number;
    ties: number;
    worse: number;
    total: number;
    pct: string;
    startup: string;
    idleRss: string;
    exeSize: string;
    containerSize: string;
    peakRss: string;
    buildTime: string;
    publishAot: {
      date: string;
      runId: string;
      better: number;
      ties: number;
      worse: number;
      total: number;
      pct: string;
      exeSize: string;
      containerSize: string;
      startup: string;
      idleRss: string;
      peakRss: string;
      runPeakRss: string;
      buildTime: string;
      reportCaveat?: string;
    };
    publishAotPgo: {
      date: string;
      runId: string;
      better: number;
      ties: number;
      worse: number;
      total: number;
      pct: string;
      exeSize: string;
      containerSize: string;
      startup: string;
      idleRss: string;
      peakRss: string;
      runPeakRss: string;
      buildTime: string;
    };
  };
  wasm: WasmData;
  realWorldApps: RealWorldAppsData;
};

type RawBenchRow = {
  name: string;
  csharpcO2Wall: number;
  csharpcO2Cpu: number;
  jitWall: number;
  jitCpu: number;
  aotWall: number;
  aotCpu: number;
  csharpcSizeKiB: number;
  aotSizeKiB: number;
};

type RawLatestJson = {
  schemaVersion: number;
  helloWorld: EvidenceData['helloWorld'];
  benchmarks: {
    date: string;
    runId: string;
    runUrl: string;
    commit: string;
    x64: RawBenchRow[];
    arm64: RawBenchRow[];
  };
  techempower: {
    cli: Omit<EvidenceData['techempower'], 'publishAot' | 'publishAotPgo'>;
    publishAot: EvidenceData['techempower']['publishAot'];
    publishAotPgo: EvidenceData['techempower']['publishAotPgo'];
  };
  compatibility: EvidenceData['compatibility'];
  security: EvidenceData['security'];
  wasm: WasmData;
  realWorldApps: RealWorldAppsData;
};

function readRepoFile(rel: string): string {
  const full = path.join(repo, rel);
  if (!fs.existsSync(full)) throw new Error(`evidence.ts: missing source file ${rel}`);
  return fs.readFileSync(full, 'utf8');
}

function round2(n: number): number {
  return Number(n.toFixed(2));
}

function enrichBenchRows(rows: RawBenchRow[]): BenchRow[] {
  return rows.map((r) => {
    const relDiff = (r.csharpcO2Cpu - r.aotCpu) / r.aotCpu;
    const vsAot: BenchRow['vsAot'] =
      Math.abs(relDiff) <= 0.02 ? 'tie' : r.csharpcO2Cpu < r.aotCpu ? 'faster' : 'slower';
    return {
      ...r,
      speedupVsJit: round2(r.jitCpu / r.csharpcO2Cpu),
      speedupVsAot: round2(r.aotCpu / r.csharpcO2Cpu),
      sizeRatioVsAot: round2(r.aotSizeKiB / r.csharpcSizeKiB),
      vsAot,
    };
  });
}

function parseHelloBudgetKiB(txt: string): number {
  const m = txt.match(/^linux-x86_64\s+hello\s+(\d+)\s*$/m);
  if (!m) throw new Error('evidence.ts: failed to parse hello world linux-x86_64 size budget');
  return Math.round(Number.parseInt(m[1], 10) / 1024);
}

function assertVerdict(label: string, entry: { better: number; ties: number; worse: number; total: number }): void {
  if (entry.better + entry.ties + entry.worse !== entry.total) {
    throw new Error(
      `evidence.ts: ${label} counts ${entry.better}+${entry.ties}+${entry.worse} !== ${entry.total}`,
    );
  }
}

let cachedEvidence: EvidenceData | undefined;

export function loadEvidence(): EvidenceData {
  if (cachedEvidence) return cachedEvidence;

  const raw = JSON.parse(readRepoFile('benchmarks/latest.json')) as RawLatestJson;
  if (raw.schemaVersion !== 1) {
    throw new Error(`evidence.ts: unsupported benchmarks/latest.json schemaVersion ${raw.schemaVersion}`);
  }

  const budgetKiB = parseHelloBudgetKiB(readRepoFile('tests/size/budgets/hello.txt'));
  if (raw.helloWorld.budgetKiB !== budgetKiB) {
    throw new Error(
      `evidence.ts: helloWorld.budgetKiB (${raw.helloWorld.budgetKiB}) != tests/size/budgets/hello.txt (${budgetKiB})`,
    );
  }

  assertVerdict('techempower.cli', raw.techempower.cli);
  assertVerdict('techempower.publishAot', raw.techempower.publishAot);
  assertVerdict('techempower.publishAotPgo', raw.techempower.publishAotPgo);

  const x64 = enrichBenchRows(raw.benchmarks.x64);
  const arm64 = enrichBenchRows(raw.benchmarks.arm64);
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

  const binTrees = x64.find((r) => r.name === 'binarytrees');
  const wordFreq = x64.find((r) => r.name === 'wordfreq');
  if (!binTrees || !wordFreq) {
    throw new Error('evidence.ts: missing binarytrees or wordfreq row for sizeScale');
  }

  const tfbSizeMatch = raw.techempower.cli.exeSize.match(/^([\d.]+)\s+vs\s+([\d.]+)\s+MiB$/);
  if (!tfbSizeMatch) {
    throw new Error(`evidence.ts: failed to parse TechEmpower exeSize "${raw.techempower.cli.exeSize}"`);
  }

  const sizeScale: SizeScaleRow[] = [
    {
      label: 'Hello World',
      context: 'Hardened console ELF',
      csharpcKiB: raw.helloWorld.sizeKiB,
      aotKiB: raw.helloWorld.aotSizeKiB,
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
      label: `Microsoft ${raw.compatibility.passed}-app median`,
      context: 'dotnet/samples + dotnet/docs',
      csharpcKiB: raw.compatibility.medianSizeKiB,
      aotKiB: raw.compatibility.aotMedianSizeKiB,
    },
    {
      label: 'ASP.NET Core TechEmpower',
      context: 'Kestrel + Npgsql + RazorSlices + STJ',
      csharpcKiB: Math.round(Number.parseFloat(tfbSizeMatch[1]) * 1024),
      aotKiB: Math.round(Number.parseFloat(tfbSizeMatch[2]) * 1024),
    },
  ];

  cachedEvidence = {
    benchmarks: {
      date: raw.benchmarks.date,
      runId: raw.benchmarks.runId,
      runUrl: raw.benchmarks.runUrl,
      commit: raw.benchmarks.commit,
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
    helloWorld: raw.helloWorld,
    security: raw.security,
    compatibility: raw.compatibility,
    techempower: {
      ...raw.techempower.cli,
      publishAot: raw.techempower.publishAot,
      publishAotPgo: raw.techempower.publishAotPgo,
    },
    wasm: raw.wasm,
    realWorldApps: raw.realWorldApps,
  };
  return cachedEvidence;
}
