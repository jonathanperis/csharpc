#!/usr/bin/env bash
# End-to-end browser-wasm tests: hello world (< 100 KiB wasm + mjs, < 150 KiB gzipped) and
# .NET 11 [JSImport]/[JSExport] round-trip (primitives, strings, arrays, Span/ArraySegment,
# Task/Task<T> <-> Promise) executed in both Node.js and headless Chromium (instantiateStreaming).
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

# 1. Hello world (< 100 KiB stripped .wasm + .mjs, < 150 KiB gzipped, zero csharpc_js_* exports)
cat > "$WORK/hello.cs" <<'CS'
System.Console.WriteLine("Hello, Browser Wasm!");
CS
"$DOTNET" "$CSHARPC_DLL" "$WORK/hello.cs" --target browser-wasm -O2 -o "$WORK/hello.wasm" > "$WORK/hello.build.log" 2>&1 || { bad "compile browser-wasm hello" "$WORK/hello.build.log"; exit 1; }
wasm_bytes=$(stat -c%s "$WORK/hello.wasm")
mjs_bytes=$(stat -c%s "$WORK/hello.mjs")
total_bytes=$((wasm_bytes + mjs_bytes))
gz_bytes=$(cat "$WORK/hello.wasm" "$WORK/hello.mjs" | gzip -c | wc -c)
echo "     hello.wasm=${wasm_bytes} B + hello.mjs=${mjs_bytes} B = ${total_bytes} B (gzip=${gz_bytes} B)"
if (( total_bytes < 102400 && gz_bytes < 153600 )); then
  ok "browser-wasm hello payload < 100 KiB raw / < 150 KiB gzipped (${total_bytes} B / ${gz_bytes} B)"
else
  bad "browser-wasm hello payload budget exceeded (${total_bytes} B / ${gz_bytes} B)"
fi

cat > "$WORK/run_hello.mjs" <<'JS'
import { instantiate } from "./hello.mjs";
const app = await instantiate();
if (app.exitCode !== 0 || app.stdout !== "Hello, Browser Wasm!\n") {
  console.error("BAD:", JSON.stringify({ exitCode: app.exitCode, stdout: app.stdout, stderr: app.stderr }));
  process.exit(1);
}
const jsExp = Object.keys(app.wasm).filter((k) => k.startsWith("csharpc_js_"));
if (jsExp.length !== 0) {
  console.error("UNEXPECTED csharpc_js_* exports on plain module:", jsExp);
  process.exit(1);
}
JS
if node "$WORK/run_hello.mjs" > "$WORK/hello.node.log" 2>&1; then
  ok "browser-wasm hello executes in Node with zero csharpc_js_* exports"
else
  bad "browser-wasm hello in Node" "$WORK/hello.node.log"
fi

# 2. Sync-only [JSImport] + [JSExport] check (verifies pay-for-play: zero csharpc_js_pump / settle_task)
mkdir -p "$WORK/syncapp"
cat > "$WORK/syncapp/syncapp.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <NoWarn>CA1416</NoWarn>
  </PropertyGroup>
</Project>
XML
cat > "$WORK/syncapp/Program.cs" <<'CS'
using System;
using System.Runtime.InteropServices.JavaScript;

Console.WriteLine(SyncInterop.Add(20, 22));

public static partial class SyncInterop
{
    [JSImport("add", "calc")]
    public static partial int Add(int a, int b);
}
CS
"$DOTNET" "$CSHARPC_DLL" "$WORK/syncapp/syncapp.csproj" --target browser-wasm -O2 -o "$WORK/syncapp.wasm" > "$WORK/syncapp.build.log" 2>&1 || { bad "compile browser-wasm syncapp" "$WORK/syncapp.build.log"; echo "$pass passed, $fail failed"; exit 1; }
cat > "$WORK/run_syncapp.mjs" <<'JS'
import { instantiate } from "./syncapp.mjs";
const app = await instantiate(undefined, { imports: { calc: { add: (a, b) => a + b } } });
if (app.exitCode !== 0 || app.stdout !== "42\n") throw new Error("syncapp bad stdout: " + app.stdout);
if (typeof app.wasm.csharpc_js_pump === "function" || typeof app.wasm.csharpc_js_settle_task === "function")
  throw new Error("unexpected task bridge exports on sync-only module");
JS
if node "$WORK/run_syncapp.mjs" > "$WORK/syncapp.node.log" 2>&1; then
  ok "browser-wasm sync-only JSInterop omits task pump/settle exports"
else
  bad "browser-wasm sync-only JSInterop" "$WORK/syncapp.node.log"
fi

# 3. Full [JSImport] + [JSExport] round-trip (primitives, UTF-16 strings, arrays, Span/ArraySegment, Task/Task<T> <-> Promise)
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
using System.Threading.Tasks;

Console.WriteLine($"add={Interop.Add(19, 23)}");
Console.WriteLine($"greet={Interop.Greet("olá 🌍")}");
try { Interop.Boom(); Console.WriteLine("boom=no"); }
catch (JSException ex) { Console.WriteLine($"boom={ex.Message}"); }

byte[] b = Interop.XorBytes(new byte[] { 1, 2, 3, 255 });
Console.WriteLine($"bytes={string.Join(",", b)}");
Console.WriteLine($"bytesEmpty={Interop.XorBytes(Array.Empty<byte>()).Length}");
Console.WriteLine($"bytesNull={Interop.XorBytes(null) is null}");
Console.WriteLine($"ints={Interop.SumInts(new int[] { 10, -3, 35 })}");
Console.WriteLine($"doubles={Interop.SumDoubles(new double[] { 1.5, 2.25 })}");
string?[] strs = Interop.EchoStrings(new string?[] { "a", null, "", "café" });
Console.WriteLine($"strs={strs[0]}|{strs[1] is null}|{strs[2]!.Length}|{strs[3]}");
Console.WriteLine($"spanIn={Interop.SumSpan(new byte[] { 4, 5, 6 })}");
Console.WriteLine($"segIn={Interop.SumSeg(new ArraySegment<byte>(new byte[] { 9, 10, 20, 30 }, 1, 2))}");

public static partial class Interop
{
    [JSImport("add", "calc")]
    public static partial int Add(int a, int b);

    [JSImport("greet", "calc")]
    public static partial string Greet(string name);

    [JSImport("boom", "calc")]
    public static partial void Boom();

    [JSImport("xorBytes", "calc")]
    public static partial byte[]? XorBytes(byte[]? data);

    [JSImport("sumInts", "calc")]
    public static partial int SumInts(int[] data);

    [JSImport("sumDoubles", "calc")]
    public static partial double SumDoubles(double[] data);

    [JSImport("echoStrings", "calc")]
    public static partial string?[] EchoStrings(string?[] data);

    [JSImport("sumSpan", "calc")]
    public static partial int SumSpan([JSMarshalAs<JSType.MemoryView>] Span<byte> data);

    [JSImport("sumSeg", "calc")]
    public static partial int SumSeg([JSMarshalAs<JSType.MemoryView>] ArraySegment<byte> data);

    [JSImport("asyncVoid", "calc")]
    public static partial Task AsyncVoid(int ms);

    [JSImport("asyncAdd", "calc")]
    public static partial Task<int> AsyncAdd(int a, int b);

    [JSImport("asyncEcho", "calc")]
    public static partial Task<string> AsyncEcho(string s);

    [JSImport("asyncReject", "calc")]
    public static partial Task<int> AsyncReject();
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

    [JSExport]
    public static byte[]? ReverseBytes(byte[]? data)
    {
        if (data is null) return null;
        var copy = (byte[])data.Clone();
        Array.Reverse(copy);
        return copy;
    }

    [JSExport]
    public static int[] ScaleInts(int[] data, int factor)
    {
        var outArr = new int[data.Length];
        for (int i = 0; i < data.Length; i++) outArr[i] = data[i] * factor;
        return outArr;
    }

    [JSExport]
    public static double[] DoubleAdd(double[] data, double delta)
    {
        var outArr = new double[data.Length];
        for (int i = 0; i < data.Length; i++) outArr[i] = data[i] + delta;
        return outArr;
    }

    [JSExport]
    public static string?[] MapStrings(string?[] items)
    {
        var res = new string?[items.Length];
        for (int i = 0; i < items.Length; i++)
            res[i] = items[i] is null ? null : items[i]!.ToUpperInvariant();
        return res;
    }

    [JSExport]
    public static int MutateSpan([JSMarshalAs<JSType.MemoryView>] Span<byte> data)
    {
        int sum = 0;
        for (int i = 0; i < data.Length; i++)
        {
            sum += data[i];
            data[i] = (byte)(data[i] ^ 0x55);
        }
        return sum;
    }

    [JSExport]
    public static int SumSegment([JSMarshalAs<JSType.MemoryView>] ArraySegment<byte> data)
    {
        int sum = 0;
        for (int i = 0; i < data.Count; i++) sum += data[i];
        return sum;
    }

    [JSExport]
    public static Task SyncTaskVoid() => Task.CompletedTask;

    [JSExport]
    public static Task<int> SyncTaskInt(int x) => Task.FromResult(x * 3);

    [JSExport]
    public static async Task<int> AsyncPipeline(int a, int b)
    {
        await Interop.AsyncVoid(5);
        int sum = await Interop.AsyncAdd(a, b);
        await Task.Delay(15);
        string msg = await Interop.AsyncEcho($"sum={sum}");
        if (msg != $"js:sum={sum}") throw new InvalidOperationException("bad echo: " + msg);
        try
        {
            await Interop.AsyncReject();
            throw new InvalidOperationException("expected rejection");
        }
        catch (JSException ex) when (ex.Message == "async-boom")
        {
            return sum + 100;
        }
    }

    [JSExport]
    public static async Task<string> AsyncTransformString(string input)
    {
        string fromJs = await Interop.AsyncEcho(input);
        return fromJs.ToUpperInvariant();
    }

    [JSExport]
    public static async Task AsyncFail(string msg)
    {
        await Task.Delay(5);
        throw new InvalidOperationException(msg);
    }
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
const delay = (ms) => new Promise((r) => setTimeout(r, ms));
const bytes = await readFile(new URL("./jsapp.wasm", import.meta.url));
const app = await instantiate(bytes, {
  imports: {
    calc: {
      add: (a, b) => a + b,
      greet: (name) => `hi ${name}!`,
      boom: () => { throw new Error("js-boom"); },
      xorBytes: (buf) => buf ? buf.map((v) => v ^ 0xaa) : null,
      sumInts: (arr) => arr.reduce((a, b) => a + b, 0),
      sumDoubles: (arr) => arr.reduce((a, b) => a + b, 0),
      echoStrings: (arr) => arr,
      sumSpan: (view) => view.reduce((a, b) => a + b, 0),
      sumSeg: (view) => view.reduce((a, b) => a + b, 0),
      asyncVoid: async (ms) => { await delay(ms); },
      asyncAdd: async (a, b) => { await delay(5); return a + b; },
      asyncEcho: async (s) => { await delay(5); return `js:${s}`; },
      asyncReject: async () => { await delay(5); throw new Error("async-boom"); },
    },
  },
});
const wantOut =
  "add=42\n" +
  "greet=hi olá 🌍!\n" +
  "boom=js-boom\n" +
  "bytes=171,168,169,85\n" +
  "bytesEmpty=0\n" +
  "bytesNull=True\n" +
  "ints=42\n" +
  "doubles=3.75\n" +
  "strs=a|True|0|café\n" +
  "spanIn=15\n" +
  "segIn=30\n";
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

// Arrays, Span<byte> writeback, ArraySegment<byte>
const rev = app.exports.ReverseBytes(new Uint8Array([1, 2, 3, 4]));
if (!(rev instanceof Uint8Array) || Array.from(rev).join(",") !== "4,3,2,1") throw new Error("ReverseBytes failed: " + rev);
if (app.exports.ReverseBytes(null) !== undefined) throw new Error("ReverseBytes(null) failed");
const scaled = app.exports.ScaleInts(new Int32Array([2, -3, 5]), 10);
if (!(scaled instanceof Int32Array) || Array.from(scaled).join(",") !== "20,-30,50") throw new Error("ScaleInts failed");
const dbls = app.exports.DoubleAdd(new Float64Array([1.5, 2.5]), 0.5);
if (!(dbls instanceof Float64Array) || Array.from(dbls).join(",") !== "2,3") throw new Error("DoubleAdd failed");
const mapped = app.exports.MapStrings(["hi", null, "", "ok"]);
if (JSON.stringify(mapped) !== JSON.stringify(["HI", null, "", "OK"])) throw new Error("MapStrings failed: " + JSON.stringify(mapped));
const spanBuf = new Uint8Array([10, 20, 30]);
const spanSum = app.exports.MutateSpan(spanBuf);
if (spanSum !== 60 || Array.from(spanBuf).join(",") !== `${10 ^ 0x55},${20 ^ 0x55},${30 ^ 0x55}`)
  throw new Error("MutateSpan failed: " + spanSum + " / " + Array.from(spanBuf));
if (app.exports.SumSegment(new Uint8Array([7, 8, 9])) !== 24) throw new Error("SumSegment failed");

// Task / Task<T> <-> Promise
await app.exports.SyncTaskVoid();
if (await app.exports.SyncTaskInt(14) !== 42) throw new Error("SyncTaskInt failed");
if (await app.exports.AsyncPipeline(19, 23) !== 142) throw new Error("AsyncPipeline failed");
const ts = await app.exports.AsyncTransformString("café");
if (ts !== "JS:CAFÉ") throw new Error("AsyncTransformString failed: " + ts);
let asyncCaught = "";
try { await app.exports.AsyncFail("async-cs-boom"); } catch (e) { asyncCaught = e.message; }
if (asyncCaught !== "async-cs-boom") throw new Error("AsyncFail caught: " + asyncCaught);
console.log("JSINTEROP_OK");
JS
if node "$WORK/run_jsapp.mjs" > "$WORK/jsapp.node.log" 2>&1; then
  ok "browser-wasm JSImport/JSExport round-trip (arrays, Span, Task) in Node"
else
  bad "browser-wasm JSImport/JSExport in Node" "$WORK/jsapp.node.log"
fi

# 3b. IL front-end (.dll) [JSImport] + [JSExport] round-trip in Node
"$DOTNET" build "$WORK/jsapp/jsapp.csproj" -c Release -m:1 --disable-build-servers -v quiet -nologo > "$WORK/jsapp_il.dotnet.log" 2>&1 || { bad "dotnet build JSInterop dll" "$WORK/jsapp_il.dotnet.log"; echo "$pass passed, $fail failed"; exit 1; }
"$DOTNET" "$CSHARPC_DLL" "$WORK/jsapp/bin/Release/net11.0/jsapp.dll" --target browser-wasm -O2 -o "$WORK/jsapp_il.wasm" > "$WORK/jsapp_il.build.log" 2>&1 || { bad "compile browser-wasm JSInterop from IL" "$WORK/jsapp_il.build.log"; echo "$pass passed, $fail failed"; exit 1; }
sed 's/jsapp\.mjs/jsapp_il.mjs/g; s/jsapp\.wasm/jsapp_il.wasm/g' "$WORK/run_jsapp.mjs" > "$WORK/run_jsapp_il.mjs"
if node "$WORK/run_jsapp_il.mjs" > "$WORK/jsapp_il.node.log" 2>&1; then
  ok "browser-wasm IL (.dll) JSImport/JSExport round-trip (arrays, Span, Task) in Node"
else
  bad "browser-wasm IL (.dll) JSImport/JSExport in Node" "$WORK/jsapp_il.node.log"
fi

# 4. Headless Chromium verification (instantiateStreaming over localhost)
if [[ -n "$CHROME" ]]; then
  cat > "$WORK/index.html" <<'HTML'
<!doctype html><meta charset="utf-8"><pre id="out">PENDING</pre>
<script type="module">
import { instantiate as initHello } from "./hello.mjs";
import { instantiate as initJs } from "./jsapp.mjs";
const delay = (ms) => new Promise((r) => setTimeout(r, ms));
try {
  const h = await initHello(fetch("./hello.wasm"));
  if (h.exitCode !== 0 || h.stdout !== "Hello, Browser Wasm!\n") throw new Error("hello: " + JSON.stringify(h.stdout));
  const j = await initJs(fetch("./jsapp.wasm"), {
    imports: {
      calc: {
        add: (a, b) => a + b,
        greet: (n) => `hi ${n}!`,
        boom: () => { throw new Error("js-boom"); },
        xorBytes: (buf) => buf ? buf.map((v) => v ^ 0xaa) : null,
        sumInts: (arr) => arr.reduce((a, b) => a + b, 0),
        sumDoubles: (arr) => arr.reduce((a, b) => a + b, 0),
        echoStrings: (arr) => arr,
        sumSpan: (view) => view.reduce((a, b) => a + b, 0),
        sumSeg: (view) => view.reduce((a, b) => a + b, 0),
        asyncVoid: async (ms) => { await delay(ms); },
        asyncAdd: async (a, b) => { await delay(5); return a + b; },
        asyncEcho: async (s) => { await delay(5); return `js:${s}`; },
        asyncReject: async () => { await delay(5); throw new Error("async-boom"); },
      }
    }
  });
  if (j.exports.Mul(6, 7) !== 42) throw new Error("Mul");
  if (j.exports.Echo("café 🚀") !== "echo:café 🚀") throw new Error("Echo");
  const spanBuf = new Uint8Array([10, 20, 30]);
  if (j.exports.MutateSpan(spanBuf) !== 60 || Array.from(spanBuf).join(",") !== `${10 ^ 0x55},${20 ^ 0x55},${30 ^ 0x55}`)
    throw new Error("MutateSpan");
  if (await j.exports.AsyncPipeline(19, 23) !== 142) throw new Error("AsyncPipeline");
  const ts = await j.exports.AsyncTransformString("café");
  if (ts !== "JS:CAFÉ") throw new Error("AsyncTransformString");
  let caught = "";
  try { j.exports.Fail("cs-boom"); } catch (e) { caught = e.message; }
  if (caught !== "cs-boom") throw new Error("Fail: " + caught);
  document.getElementById("out").textContent = "BROWSER_OK";
} catch (e) {
  document.getElementById("out").textContent = "BROWSER_ERR:" + e;
}
</script>
HTML
  if python3 - "$WORK" "$CHROME" > "$WORK/chrome.log" 2>&1 <<'PY'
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
        ], stderr=subprocess.STDOUT, text=True, timeout=60)
        if '<pre id="out">BROWSER_OK</pre>' not in out:
            print(out)
            sys.exit(1)
    finally:
        httpd.shutdown()
PY
  then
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
