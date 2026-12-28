#!/usr/bin/env bun
/**
 * Generates docs/public/og-card.png (1200x630) and matching PNG/ICO brand icons
 * directly from live evidence (benchmarks/RESULTS.md, docs/security.md,
 * docs/compatibility.md) and docs/src/data/showcase.json.
 *
 * Requires headless Chromium (chromium / google-chrome) and Python Pillow.
 */
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { loadEvidence } from '../src/lib/evidence.ts';

const scriptsDir = path.dirname(fileURLToPath(import.meta.url));
const docsDir = path.resolve(scriptsDir, '..');
const publicDir = path.join(docsDir, 'public');

function findChromium() {
  const candidates = ['chromium', 'google-chrome', 'chromium-browser'];
  for (const bin of candidates) {
    try {
      const out = execFileSync('which', [bin], { encoding: 'utf8' }).trim();
      if (out) return out;
    } catch {}
  }
  throw new Error('Could not find Chromium (tried: ' + candidates.join(', ') + ')');
}

function escapeHtml(text) {
  return String(text)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

const ev = loadEvidence();
const showcase = JSON.parse(fs.readFileSync(path.join(docsDir, 'src/data/showcase.json'), 'utf8'));
const helloEx = showcase.examples.find((e) => e.id === 'hello') ?? showcase.examples[0];
const helloKiB = helloEx?.binaryKiB ?? ev.benchmarks.sizeScale[0]?.csharpcKiB ?? ev.helloWorld.sizeKiB;
const helloBytes = helloEx?.binaryBytes?.toLocaleString('en-US') ?? `${helloKiB} KiB`;
const aotKiB = ev.helloWorld.aotSizeKiB.toLocaleString('en-US');
const startupMs = ev.helloWorld.startupMs;
const aotStartupMs = ev.helloWorld.aotStartupMs;
const tfb = ev.techempower;
const compat = ev.compatibility;
const faviconSvg = fs.readFileSync(path.join(publicDir, 'favicon.svg'), 'utf8').trim();
const inlineLogo = faviconSvg.replace('<svg ', '<svg width="30" height="30" aria-hidden="true" ');

const ogHtml = `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8" />
<link rel="preconnect" href="https://fonts.googleapis.com" />
<link rel="preconnect" href="https://fonts.gstatic.com" crossorigin />
<link href="https://fonts.googleapis.com/css2?family=IBM+Plex+Sans:wght@400;500;600&family=JetBrains+Mono:wght@400;500;600&family=Space+Grotesk:wght@600;700&display=swap" rel="stylesheet" />
<style>
  * { box-sizing: border-box; margin: 0; padding: 0; }
  html, body {
    width: 1200px;
    height: 630px;
    overflow: hidden;
    background: #0d0f12;
    color: #eef0f4;
    font-family: 'IBM Plex Sans', 'Liberation Sans', ui-sans-serif, system-ui, sans-serif;
    -webkit-font-smoothing: antialiased;
  }
  .canvas {
    position: relative;
    width: 1200px;
    height: 630px;
    padding: 48px 56px 40px;
    display: flex;
    flex-direction: column;
    justify-content: space-between;
    background:
      radial-gradient(640px 320px at 78% 18%, rgba(34, 197, 94, 0.08), transparent 70%),
      radial-gradient(520px 280px at 14% 0%, rgba(52, 211, 153, 0.05), transparent 68%),
      #0d0f12;
  }
  .grid-bg {
    position: absolute;
    inset: 0;
    background-image:
      linear-gradient(to right, rgba(238, 240, 244, 0.045) 1px, transparent 1px),
      linear-gradient(to bottom, rgba(238, 240, 244, 0.045) 1px, transparent 1px);
    background-size: 48px 48px;
    -webkit-mask-image: radial-gradient(ellipse 85% 78% at 50% 42%, #000 35%, transparent 95%);
    mask-image: radial-gradient(ellipse 85% 78% at 50% 42%, #000 35%, transparent 95%);
    pointer-events: none;
  }
  .top, .main, .ledger { position: relative; z-index: 2; }
  .top {
    display: flex;
    align-items: center;
    justify-content: space-between;
  }
  .brand {
    display: inline-flex;
    align-items: center;
    gap: 11px;
    font-family: 'Space Grotesk', 'Liberation Sans', sans-serif;
    font-size: 24px;
    font-weight: 700;
    letter-spacing: -0.03em;
    color: #eef0f4;
  }
  .eyebrow {
    font-family: 'JetBrains Mono', 'Liberation Mono', monospace;
    font-size: 13px;
    font-weight: 500;
    letter-spacing: 0.09em;
    text-transform: uppercase;
    color: #98a0b0;
  }
  .main {
    display: grid;
    grid-template-columns: 1.04fr 0.96fr;
    gap: 44px;
    align-items: center;
    margin-top: -4px;
  }
  h1 {
    font-family: 'Space Grotesk', 'Liberation Sans', sans-serif;
    font-size: 62px;
    font-weight: 700;
    line-height: 1.02;
    letter-spacing: -0.038em;
    color: #eef0f4;
    margin-bottom: 20px;
  }
  .subtitle {
    font-size: 19px;
    line-height: 1.5;
    color: #98a0b0;
    max-width: 470px;
  }
  .subtitle code {
    font-family: 'JetBrains Mono', 'Liberation Mono', monospace;
    font-size: 0.88em;
    color: #eef0f4;
    background: rgba(238, 240, 244, 0.08);
    border-radius: 4px;
    padding: 2px 6px;
  }
  .workbench {
    background: #0f1218;
    border: 1px solid rgba(238, 240, 244, 0.14);
    border-radius: 10px;
    overflow: hidden;
    box-shadow: 0 24px 54px rgba(0, 0, 0, 0.55);
  }
  .wb-bar {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 11px 16px;
    background: #141923;
    border-bottom: 1px solid rgba(238, 240, 244, 0.09);
    font-family: 'JetBrains Mono', 'Liberation Mono', monospace;
    font-size: 12px;
    color: #98a0b0;
  }
  .wb-file { color: #eef0f4; font-weight: 500; }
  .wb-badge { color: #34d399; font-weight: 500; }
  .wb-body {
    padding: 18px 18px 16px;
    font-family: 'JetBrains Mono', 'Liberation Mono', monospace;
    font-size: 13.2px;
    line-height: 1.68;
    color: #e6e9ef;
  }
  .tok-kw { color: #60a5fa; }
  .tok-ty { color: #67e8f9; }
  .tok-fn { color: #e6e9ef; }
  .tok-str { color: #fbbf24; }
  .tok-dim { color: #6b7385; }
  .tok-green { color: #34d399; }
  .wb-cmd {
    margin-top: 14px;
    padding-top: 12px;
    border-top: 1px solid rgba(238, 240, 244, 0.08);
    font-size: 12.2px;
    line-height: 1.55;
  }
  .wb-status {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 10px 16px;
    background: #12161f;
    border-top: 1px solid rgba(238, 240, 244, 0.09);
    font-family: 'JetBrains Mono', 'Liberation Mono', monospace;
    font-size: 11.2px;
    color: #98a0b0;
  }
  .wb-status strong { color: #34d399; font-weight: 500; }
  .ledger {
    display: grid;
    grid-template-columns: repeat(4, 1fr);
    border-top: 1px solid rgba(238, 240, 244, 0.14);
    border-bottom: 1px solid rgba(238, 240, 244, 0.14);
    background: rgba(18, 21, 27, 0.55);
  }
  .cell {
    padding: 16px 20px;
    border-right: 1px solid rgba(238, 240, 244, 0.10);
  }
  .cell:first-child { padding-left: 0; }
  .cell:last-child { border-right: 0; padding-right: 0; }
  .val {
    font-family: 'Space Grotesk', 'Liberation Sans', sans-serif;
    font-size: 30px;
    font-weight: 700;
    letter-spacing: -0.03em;
    line-height: 1.05;
    color: #eef0f4;
    font-variant-numeric: tabular-nums;
  }
  .val.accent { color: #34d399; }
  .lbl {
    margin-top: 5px;
    font-size: 13px;
    font-weight: 500;
    color: #c5cbd6;
  }
  .sub {
    margin-top: 2px;
    font-family: 'JetBrains Mono', 'Liberation Mono', monospace;
    font-size: 11px;
    color: #7d8698;
    font-variant-numeric: tabular-nums;
  }
</style>
</head>
<body>
  <div class="canvas">
    <div class="grid-bg"></div>

    <div class="top">
      <div class="brand">
        ${inlineLogo}
        <span>csharpc</span>
      </div>
      <div class="eyebrow">C# 14 (15 preview) &middot; .NET 11 &middot; LLVM 20</div>
    </div>

    <div class="main">
      <div>
        <h1>Compile C#<br/>straight to native.</h1>
        <p class="subtitle">
          Roslyn front-end and LLVM 20 backend &mdash; standalone CLI or drop-in <code>PublishAot</code>.
        </p>
      </div>

      <div class="workbench">
        <div class="wb-bar">
          <span class="wb-file">Hello.cs</span>
          <span class="wb-badge">${escapeHtml(helloBytes)} B ELF &middot; ${helloKiB} KiB</span>
        </div>
        <div class="wb-body">
          <div><span class="tok-kw">using</span> <span class="tok-ty">System</span>;</div>
          <div style="height: 6px;"></div>
          <div><span class="tok-ty">Console</span>.<span class="tok-fn">Write</span>(<span class="tok-str">"Hello from native C# "</span>);</div>
          <div><span class="tok-ty">Console</span>.<span class="tok-fn">WriteLine</span>(<span class="tok-str">"(LLVM 20 + csrt)!"</span>);</div>
          <div class="wb-cmd">
            <div><span class="tok-green">$</span> csharpc Hello.cs -O2 -o hello</div>
            <div class="tok-dim"># PIE &middot; Full RELRO &middot; NX &middot; Canary &middot; FORTIFY</div>
          </div>
        </div>
        <div class="wb-status">
          <span>vs NativeAOT (${escapeHtml(aotKiB)} KiB)</span>
          <strong>${Math.round(ev.helloWorld.aotSizeKiB / Math.max(helloKiB, 1))}&times; smaller</strong>
        </div>
      </div>
    </div>

    <div class="ledger">
      <div class="cell">
        <div class="val accent">${helloKiB} KiB</div>
        <div class="lbl">Hello World ELF</div>
        <div class="sub">vs ${escapeHtml(aotKiB)} KiB NativeAOT</div>
      </div>
      <div class="cell">
        <div class="val">${escapeHtml(startupMs)}</div>
        <div class="lbl">Cold start</div>
        <div class="sub">vs ${escapeHtml(aotStartupMs)} NativeAOT</div>
      </div>
      <div class="cell">
        <div class="val accent">${escapeHtml(tfb.pct)}</div>
        <div class="lbl">TechEmpower vs AOT</div>
        <div class="sub">${tfb.better} / ${tfb.ties} / ${tfb.worse} of ${tfb.total}</div>
      </div>
      <div class="cell">
        <div class="val">${escapeHtml(compat.pct)}</div>
        <div class="lbl">NativeAOT parity</div>
        <div class="sub">${compat.passed} / ${compat.denominator} MS corpus</div>
      </div>
    </div>
  </div>
</body>
</html>`;

const iconHtml = `<!doctype html>
<html>
<head>
<meta charset="utf-8" />
<style>
  html, body {
    margin: 0;
    padding: 0;
    width: 512px;
    height: 512px;
    background: transparent;
    overflow: hidden;
    display: flex;
    align-items: center;
    justify-content: center;
  }
  svg { width: 512px; height: 512px; display: block; }
</style>
</head>
<body>${faviconSvg}</body>
</html>`;

const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'csharpc-og-'));
try {
  const chromium = findChromium();
  const ogHtmlPath = path.join(tmpDir, 'og.html');
  const ogRawPath = path.join(tmpDir, 'og-2x.png');
  const iconHtmlPath = path.join(tmpDir, 'icon.html');
  const iconRawPath = path.join(tmpDir, 'icon-512.png');

  fs.writeFileSync(ogHtmlPath, ogHtml);
  fs.writeFileSync(iconHtmlPath, iconHtml);

  execFileSync(
    chromium,
    [
      '--headless=new',
      '--disable-gpu',
      '--no-sandbox',
      '--hide-scrollbars',
      '--window-size=1200,630',
      '--force-device-scale-factor=2',
      '--virtual-time-budget=5000',
      `--screenshot=${ogRawPath}`,
      `file://${ogHtmlPath}`,
    ],
    { stdio: 'pipe' },
  );

  execFileSync(
    chromium,
    [
      '--headless=new',
      '--disable-gpu',
      '--no-sandbox',
      '--hide-scrollbars',
      '--default-background-color=00000000',
      '--window-size=512,512',
      '--force-device-scale-factor=1',
      `--screenshot=${iconRawPath}`,
      `file://${iconHtmlPath}`,
    ],
    { stdio: 'pipe' },
  );

  const pyScript = `
from PIL import Image
import sys

og_raw, icon_raw, public_dir = sys.argv[1], sys.argv[2], sys.argv[3]

og = Image.open(og_raw).convert("RGB")
if og.size != (1200, 630):
    og = og.resize((1200, 630), Image.Resampling.LANCZOS)
og.save(f"{public_dir}/og-card.png", format="PNG", optimize=True)

icon = Image.open(icon_raw).convert("RGBA")
if icon.size != (512, 512):
    icon = icon.resize((512, 512), Image.Resampling.LANCZOS)
icon.save(f"{public_dir}/favicon-512.png", format="PNG", optimize=True)

icon_192 = icon.resize((192, 192), Image.Resampling.LANCZOS)
icon_192.save(f"{public_dir}/favicon-192.png", format="PNG", optimize=True)

icon_32 = icon.resize((32, 32), Image.Resampling.LANCZOS)
icon_32.save(f"{public_dir}/favicon-32.png", format="PNG", optimize=True)

icon.save(f"{public_dir}/favicon.ico", format="ICO", sizes=[(16, 16), (32, 32)])

apple = Image.new("RGBA", (180, 180), (13, 15, 18, 255))
inner = icon.resize((140, 140), Image.Resampling.LANCZOS)
apple.alpha_composite(inner, (20, 20))
apple.convert("RGB").save(f"{public_dir}/apple-touch-icon.png", format="PNG", optimize=True)
print("Generated og-card.png (1200x630), favicon-512/192/32.png, favicon.ico, apple-touch-icon.png (180x180)")
`;
  execFileSync('python3', ['-c', pyScript, ogRawPath, iconRawPath, publicDir], { stdio: 'inherit' });
} finally {
  fs.rmSync(tmpDir, { recursive: true, force: true });
}
