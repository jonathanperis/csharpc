#!/usr/bin/env bash
# End-to-end browser-wasm tests: hello world (< 100 KiB wasm + mjs) and .NET 11 [JSImport]/[JSExport]
# round-trip executed in both Node.js and headless Chromium (instantiateStreaming).
source "$(dirname "${BASH_SOURCE[0]}")/../tests/require-bash.sh"  # bash >= 4.4 (#198)
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
WORK="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$WORK"' EXIT

pass=0; fail=0
ok()  { echo "PASS $1"; pass=$((pass+1)); }
bad() { echo "FAIL $1"; [[ -n "${2:-}" ]] && head -n 40 "$2" | sed 's/^/     /'; fail=$((fail+1)); }

command -v node >/dev/null 2>&1 || { echo "SKIP browser-wasm: node not found"; exit 0; }
CHROME="$(command -v chromium || command -v google-chrome || true)"

[[ "${CSHARPC_NO_BUILD:-0}" == 1 && -f "$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll" ]] \
  || "$DOTNET" build "$ROOT/src/Csharpc" -c Release -m:1 --disable-build-servers -v quiet -nologo > /dev/null
CSHARPC_DLL="$ROOT/src/Csharpc/bin/Release/net11.0/csharpc.dll"

# 1. Hello world (< 100 KiB stripped .wasm + .mjs)
cat > "$WORK/hello.cs" <<'CS'
System.Console.WriteLine("Hello, Browser Wasm!");
CS
"$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" --target browser-wasm -O2 -o "$WORK/hello.wasm" > "$WORK/hello.build.log" 2>&1 || { bad "compile browser-wasm hello" "$WORK/hello.build.log"; exit 1; }
wasm_bytes=$(stat -c%s "$WORK/hello.wasm")
mjs_bytes=$(stat -c%s "$WORK/hello.mjs")
total_bytes=$((wasm_bytes + mjs_bytes))
echo "     hello.wasm=${wasm_bytes} B + hello.mjs=${mjs_bytes} B = ${total_bytes} B"
if (( total_bytes < 102400 )); then
  ok "browser-wasm hello payload < 100 KiB (${total_bytes} B)"
else
  bad "browser-wasm hello payload >= 100 KiB (${total_bytes} B)"
fi

cat > "$WORK/run_hello.mjs" <<'JS'
import { instantiate } from "./hello.mjs";
const app = await instantiate();
if (app.exitCode !== 0 || app.stdout !== "Hello, Browser Wasm!\n") {
  console.error("BAD:", JSON.stringify({ exitCode: app.exitCode, stdout: app.stdout, stderr: app.stderr }));
  process.exit(1);
}
JS
if node "$WORK/run_hello.mjs" > "$WORK/hello.node.log" 2>&1; then
  ok "browser-wasm hello executes in Node"
else
  bad "browser-wasm hello in Node" "$WORK/hello.node.log"
fi

# 2. [JSImport] + [JSExport] round-trip (ints, UTF-16 strings incl. non-ASCII, and exceptions both ways)
mkdir -p "$WORK/jsapp"
cat > "$WORK/jsapp/jsapp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <NoWarn>CA1416</NoWarn>
  </PropertyGroup>
</Project>
XML
cat > "$WORK/jsapp/Program.cs" <<'CS'
using System;
using System.Runtime.InteropServices.JavaScript;

Console.WriteLine($"add={Interop.Add(19, 23)}");
Console.WriteLine($"greet={Interop.Greet("olá 🌍")}");
try { Interop.Boom(); Console.WriteLine("boom=no"); }
catch (JSException ex) { Console.WriteLine($"boom={ex.Message}"); }

public static partial class Interop
{
    [JSImport("add", "calc")]
    public static partial int Add(int a, int b);

    [JSImport("greet", "calc")]
    public static partial string Greet(string name);

    [JSImport("boom", "calc")]
    public static partial void Boom();
}

public static partial class Exports
{
    [JSExport]
    public static int Mul(int a, int b) => a * b;

    [JSExport]
    public static string Echo(string s) => "echo:" + s;

    [JSExport]
    public static void Fail(string msg) => throw new InvalidOperationException(msg);

    [JSExport]
    public static int Over(int x) => x + 1;

    [JSExport]
    public static string Over(string s) => "s:" + s;
}

namespace Ns1
{
    public static partial class A
    {
        [JSExport]
        public static int SameSig(int a, int b) => a + b;

        [JSExport]
        public static int OtherSameSig(int a, int b) => a - b;
    }

    public static partial class Outer
    {
        public static partial class Inner
        {
            [JSExport]
            public static int Twice(int x) => x * 2;
        }
    }
}

namespace Ns2
{
    public static partial class B
    {
        [JSExport]
        public static int SameSig(int a, int b) => a * b;
    }
}
CS

"$DOTNET" "$CSHARPC_DLL" "$WORK/jsapp/jsapp.csproj" --target browser-wasm -O2 -o "$WORK/jsapp.wasm" > "$WORK/jsapp.build.log" 2>&1 || { bad "compile browser-wasm JSInterop" "$WORK/jsapp.build.log"; echo "$pass passed, $fail failed"; exit 1; }

cat > "$WORK/run_jsapp.mjs" <<'JS'
import { readFile } from "node:fs/promises";
import { instantiate } from "./jsapp.mjs";
const bytes = await readFile(new URL("./jsapp.wasm", import.meta.url));
const app = await instantiate(bytes, {
  imports: {
    calc: {
      add: (a, b) => a + b,
      greet: (name) => `hi ${name}!`,
      boom: () => { throw new Error("js-boom"); },
    },
  },
});
const wantOut = "add=42\ngreet=hi olá 🌍!\nboom=js-boom\n";
if (app.exitCode !== 0 || app.stdout !== wantOut) {
  console.error("STDOUT:", JSON.stringify({ exitCode: app.exitCode, stdout: app.stdout, stderr: app.stderr }));
  process.exit(1);
}
if (app.exports.Mul(6, 7) !== 42) throw new Error("Mul failed");
if (app.exports.Echo("café 🚀") !== "echo:café 🚀") throw new Error("Echo failed");
if (app.exports.SameSig !== undefined) throw new Error("Colliding shortName SameSig should not be exposed flat");
if (app.exports.Ns1.A.SameSig(10, 3) !== 13) throw new Error("Ns1.A.SameSig failed");
if (app.exports.Ns1.A.OtherSameSig(10, 3) !== 7) throw new Error("Ns1.A.OtherSameSig failed");
if (app.exports.Ns2.B.SameSig(10, 3) !== 30) throw new Error("Ns2.B.SameSig failed");
if (app.exports.Ns1.Outer.Inner.Twice(21) !== 42) throw new Error("Ns1.Outer.Inner.Twice failed");
if (app.exports.Over !== undefined || app.exports.Exports.Over !== undefined) throw new Error("Overloaded Over should not expose ambiguous shortcut");
const overKeys = Object.keys(app.exports).filter((k) => k.startsWith("[jsapp]Exports:Over#"));
if (overKeys.length !== 2) throw new Error("Expected 2 Over overload keys, got " + JSON.stringify(overKeys));
const overResults = overKeys.map((k) => {
  try { const r = app.exports[k](10); if (r === 11) return r; } catch {}
  try { const r = app.exports[k]("ok"); if (r === "s:ok") return r; } catch {}
  return undefined;
});
if (!overResults.includes(11) || !overResults.includes("s:ok")) throw new Error("Over results mismatch: " + JSON.stringify(overResults));
let caught = "";
try { app.exports.Fail("cs-boom"); } catch (e) { caught = e.message; }
if (caught !== "cs-boom") throw new Error("Fail caught: " + caught);
console.log("JSINTEROP_OK");
JS
if node "$WORK/run_jsapp.mjs" > "$WORK/jsapp.node.log" 2>&1; then
  ok "browser-wasm JSImport/JSExport round-trip in Node"
else
  bad "browser-wasm JSImport/JSExport in Node" "$WORK/jsapp.node.log"
fi

# 2b. IL front-end (.dll) [JSImport] + [JSExport] round-trip in Node
"$DOTNET" build "$WORK/jsapp/jsapp.csproj" -c Release -m:1 --disable-build-servers -v quiet -nologo > "$WORK/jsapp_il.dotnet.log" 2>&1 || { bad "dotnet build JSInterop dll" "$WORK/jsapp_il.dotnet.log"; echo "$pass passed, $fail failed"; exit 1; }
"$DOTNET" "$CSHARPC_DLL" "$WORK/jsapp/bin/Release/net11.0/jsapp.dll" --target browser-wasm -O2 -o "$WORK/jsapp_il.wasm" > "$WORK/jsapp_il.build.log" 2>&1 || { bad "compile browser-wasm JSInterop from IL" "$WORK/jsapp_il.build.log"; echo "$pass passed, $fail failed"; exit 1; }
sed 's/jsapp\.mjs/jsapp_il.mjs/g; s/jsapp\.wasm/jsapp_il.wasm/g' "$WORK/run_jsapp.mjs" > "$WORK/run_jsapp_il.mjs"
if node "$WORK/run_jsapp_il.mjs" > "$WORK/jsapp_il.node.log" 2>&1; then
  ok "browser-wasm IL (.dll) JSImport/JSExport round-trip in Node"
else
  bad "browser-wasm IL (.dll) JSImport/JSExport in Node" "$WORK/jsapp_il.node.log"
fi

# 3. Headless Chromium verification (instantiateStreaming over localhost)
if [[ -n "$CHROME" ]]; then
  cat > "$WORK/index.html" <<'HTML'
<!doctype html><meta charset="utf-8"><pre id="out">PENDING</pre>
<script type="module">
import { instantiate as initHello } from "./hello.mjs";
import { instantiate as initJs } from "./jsapp.mjs";
try {
  const h = await initHello(fetch("./hello.wasm"));
  if (h.exitCode !== 0 || h.stdout !== "Hello, Browser Wasm!\n") throw new Error("hello: " + JSON.stringify(h.stdout));
  const j = await initJs(fetch("./jsapp.wasm"), {
    imports: { calc: { add: (a, b) => a + b, greet: (n) => `hi ${n}!`, boom: () => { throw new Error("js-boom"); } } }
  });
  if (j.exitCode !== 0 || j.stdout !== "add=42\ngreet=hi olá 🌍!\nboom=js-boom\n") throw new Error("js stdout: " + j.stdout);
  if (j.exports.Mul(6, 7) !== 42) throw new Error("Mul");
  if (j.exports.Echo("café 🚀") !== "echo:café 🚀") throw new Error("Echo");
  let caught = "";
  try { j.exports.Fail("cs-boom"); } catch (e) { caught = e.message; }
  if (caught !== "cs-boom") throw new Error("Fail: " + caught);
  document.getElementById("out").textContent = "BROWSER_OK";
} catch (e) {
  document.getElementById("out").textContent = "BROWSER_ERR:" + e;
}
</script>
HTML
  python3 - "$WORK" "$CHROME" > "$WORK/chrome.log" 2>&1 <<'PY'
import functools, http.server, socketserver, subprocess, sys, threading
work, chrome = sys.argv[1], sys.argv[2]
class QuietHandler(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *args): pass
    def guess_type(self, path):
        if path.endswith(".wasm"): return "application/wasm"
        if path.endswith(".mjs"): return "text/javascript"
        return super().guess_type(path)
handler = functools.partial(QuietHandler, directory=work)
with socketserver.TCPServer(("127.0.0.1", 0), handler) as httpd:
    port = httpd.server_address[1]
    t = threading.Thread(target=httpd.serve_forever, daemon=True)
    t.start()
    try:
        out = subprocess.check_output([
            chrome, "--headless=new", "--no-sandbox", "--disable-gpu",
            "--virtual-time-budget=10000", "--dump-dom", f"http://127.0.0.1:{port}/index.html"
        ], stderr=subprocess.DEVNULL, text=True, timeout=60)
        if '<pre id="out">BROWSER_OK</pre>' not in out:
            print(out)
            sys.exit(1)
    finally:
        httpd.shutdown()
PY
  if [[ $? -eq 0 ]]; then
    ok "browser-wasm hello + JSInterop execute in headless Chromium (instantiateStreaming)"
  else
    bad "browser-wasm in headless Chromium" "$WORK/chrome.log"
  fi
else
  echo "SKIP browser-wasm Chromium check: chromium/google-chrome not found"
fi

echo
echo "$pass passed, $fail failed"
[[ $fail == 0 ]]
