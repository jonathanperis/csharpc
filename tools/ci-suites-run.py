#!/usr/bin/env python3
"""Parallel lane runner for non-differential test suites (.github/actions/run-suites/action.yml).

Runs independent test suites in balanced concurrent lanes while keeping suites that
share mutable process state (such as dotnet-fork.sh and sdk-publish-aot.sh, which
both shut down the fork SDK build server on EXIT) strictly sequential inside one lane.
"""

from __future__ import annotations

import argparse
import concurrent.futures as cf
import os
import shlex
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any


@dataclass(frozen=True)
class SuiteSpec:
    name: str
    args: tuple[str, ...]
    env: dict[str, str] = field(default_factory=dict)
    bash_override: str | None = None


@dataclass
class SuiteResult:
    lane: int
    name: str
    rc: int
    elapsed_s: float
    log_path: Path | None
    note: str = ""


_ACTIVE_PROCS_LOCK = threading.Lock()
_ACTIVE_PROCS: set[subprocess.Popen[Any]] = set()
_SHUTTING_DOWN = threading.Event()
_PRINT_LOCK = threading.Lock()


def find_bash() -> str:
    if os.name == "nt":
        env_bash = os.environ.get("BASH", "")
        candidates = [
            env_bash,
            r"C:\Program Files\Git\bin\bash.exe",
            r"C:\Program Files\Git\usr\bin\bash.exe",
        ]
        for cand in candidates:
            if cand and Path(cand).is_file():
                return cand
        found = shutil.which("bash")
        if found and "system32" not in found.lower():
            return found
        return "bash"
    return shutil.which("bash") or "/bin/bash"


def _kill_proc_tree(proc: subprocess.Popen[Any]) -> None:
    if os.name == "posix":
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
    else:
        try:
            subprocess.run(
                ["taskkill", "/F", "/T", "/PID", str(proc.pid)],
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=10,
            )
        except Exception:
            try:
                proc.kill()
            except OSError:
                pass


def _kill_all_active() -> None:
    with _ACTIVE_PROCS_LOCK:
        procs = [p for p in _ACTIVE_PROCS if p.returncode is None]
    for p in procs:
        if p.poll() is None:
            _kill_proc_tree(p)


def build_lanes(
    target_os: str,
    batch: bool,
    il_levels: str,
    windows_oracle: str,
) -> list[list[SuiteSpec]]:
    batch_env = {"CSHARPC_BATCH": "1" if batch else "0"}
    il_env_2: dict[str, str] = {"CSHARPC_JOBS": "2", "CSHARPC_SKIP_PUBLISH_AOT": "1"}
    if il_levels:
        il_env_2["CSHARPC_IL_LEVELS"] = il_levels

    if target_os == "linux":
        # 4 lanes on 4 vCPU / 16 GiB RAM.
        # Csharpc.Sdk is pre-packed into CSHARPC_SDK_FEED before lanes start so projects.sh and
        # publish-aot.sh never publish src/Csharpc concurrently with running suites.
        # dotnet-fork.sh and sdk-publish-aot.sh stay sequential in lane 4 because both invoke
        # `$FORK_DOTNET build-server shutdown` in their EXIT traps.
        return [
            [
                SuiteSpec("projects", ("tests/projects.sh",), {"CSHARPC_JOBS": "2"}),
            ],
            [
                SuiteSpec("il", ("tests/il.sh",), il_env_2),
                SuiteSpec("programs", ("tests/programs.sh",), {"CSHARPC_JOBS": "2"}),
                SuiteSpec("conformance", ("tests/conformance.sh", "-j", "2"), batch_env),
                SuiteSpec("conformance2", ("tests/conformance2.sh", "-j", "2"), batch_env),
            ],
            [
                SuiteSpec("publish-aot", ("tests/publish-aot.sh",)),
                SuiteSpec("hosting", ("tests/hosting.sh",)),
                SuiteSpec("toolchain", ("tests/toolchain.sh",)),
                SuiteSpec("cache", ("tests/cache.sh",)),
                SuiteSpec("framework-native", ("tests/framework-native.sh",)),
                SuiteSpec("debuginfo", ("tests/debuginfo.sh",)),
                SuiteSpec("hashseed", ("tests/hashseed.sh",)),
                SuiteSpec("driver-flags", ("tests/driver-flags.sh",)),
            ],
            [
                SuiteSpec("dotnet-fork", ("tests/dotnet-fork.sh",)),
                SuiteSpec("sdk-publish-aot", ("tests/sdk-publish-aot.sh",)),
                SuiteSpec("reproducible", ("tests/reproducible.sh",)),
                SuiteSpec("pgo", ("tests/pgo.sh",)),
                SuiteSpec("android", ("tests/android.sh",)),
            ],
        ]

    if target_os == "windows":
        # 3 lanes on 4 vCPU / 16 GiB RAM.
        lane3: list[SuiteSpec] = [
            SuiteSpec("publish-aot", ("tests/publish-aot.sh",)),
            SuiteSpec("dotnet-fork", ("tests/dotnet-fork.sh",)),
            SuiteSpec("sdk-publish-aot", ("tests/sdk-publish-aot.sh",)),
            SuiteSpec("reproducible", ("tests/reproducible.sh",)),
        ]
        scope = windows_oracle.strip()
        if scope != "none":
            if not scope or scope == "full":
                lane3.append(SuiteSpec("check-oracle", ("tests/check-oracle.sh", "-j", "2")))
            else:
                lane3.append(SuiteSpec("check-oracle", ("tests/check-oracle.sh", "-j", "2", *scope.split())))
        return [
            [
                SuiteSpec("projects", ("tests/projects.sh",), {"CSHARPC_JOBS": "2"}),
            ],
            [
                SuiteSpec("il", ("tests/il.sh",), il_env_2),
                SuiteSpec("programs", ("tests/programs.sh",), {"CSHARPC_JOBS": "2"}),
                SuiteSpec("conformance", ("tests/conformance.sh", "-j", "2"), batch_env),
                SuiteSpec("hosting", ("tests/hosting.sh",)),
                SuiteSpec("hashseed", ("tests/hashseed.sh",)),
            ],
            lane3,
        ]

    if target_os == "macos":
        # 2 lanes on 3 vCPU / 7 GiB RAM (conservative cap to avoid memory pressure).
        return [
            [
                SuiteSpec("projects", ("tests/projects.sh",), {"CSHARPC_JOBS": "2"}),
                SuiteSpec("il", ("tests/il.sh",), il_env_2),
                SuiteSpec("bin-bash-reexec", ("tests/run.sh", "01_hello"), bash_override="/bin/bash"),
            ],
            [
                SuiteSpec("publish-aot", ("tests/publish-aot.sh",)),
                SuiteSpec("dotnet-fork", ("tests/dotnet-fork.sh",)),
                SuiteSpec("sdk-publish-aot", ("tests/sdk-publish-aot.sh",)),
                SuiteSpec("programs", ("tests/programs.sh",), {"CSHARPC_JOBS": "1"}),
                SuiteSpec("conformance", ("tests/conformance.sh", "-j", "1"), batch_env),
                SuiteSpec("hosting", ("tests/hosting.sh",)),
                SuiteSpec("toolchain", ("tests/toolchain.sh",)),
                SuiteSpec("framework-native", ("tests/framework-native.sh",)),
                SuiteSpec("debuginfo", ("tests/debuginfo.sh",)),
                SuiteSpec("hashseed", ("tests/hashseed.sh",)),
                SuiteSpec("reproducible", ("tests/reproducible.sh",)),
            ],
        ]

    if target_os == "wasm":
        # 2 lanes on 4 vCPU / 16 GiB RAM Linux host.
        return [
            [
                SuiteSpec("conformance", ("tests/conformance.sh", "-j", "2"), batch_env),
                SuiteSpec("conformance2", ("tests/conformance2.sh", "-j", "2"), batch_env),
                SuiteSpec("programs", ("tests/programs.sh",), {"CSHARPC_JOBS": "2"}),
                SuiteSpec("gc-stress", ("tests/run.sh", "--all-opts", "310_gc_roots"), {"CSRT_GC_STRESS": "1"}),
            ],
            [
                SuiteSpec("framework-native", ("tests/framework-native.sh",)),
                SuiteSpec("wasm-reactor", ("tests/wasm-reactor.sh",)),
                SuiteSpec("wasm-wasip2", ("tests/wasm-wasip2.sh",)),
                SuiteSpec("browser-wasm", ("tests/browser-wasm.sh",)),
            ],
        ]

    raise ValueError(f"unsupported --os value: {target_os!r}")


def _log(msg: str) -> None:
    with _PRINT_LOCK:
        print(msg, flush=True)


def run_suite(
    lane: int,
    spec: SuiteSpec,
    root: Path,
    bash_bin: str,
    log_dir: Path,
) -> SuiteResult:
    if _SHUTTING_DOWN.is_set():
        return SuiteResult(lane=lane, name=spec.name, rc=130, elapsed_s=0.0, log_path=None, note="skipped (shutting down)")

    env = os.environ.copy()
    env.update(spec.env)
    chosen_bash = spec.bash_override or bash_bin
    cmd = [chosen_bash, *spec.args]
    log_path = log_dir / f"lane{lane}_{spec.name}.log"

    _log(f"[start lane={lane}] {spec.name}")
    t0 = time.monotonic()
    popen_kwargs: dict[str, Any] = {
        "cwd": str(root),
        "stdin": subprocess.DEVNULL,
        "env": env,
    }
    if os.name == "posix":
        popen_kwargs["start_new_session"] = True
    elif hasattr(subprocess, "CREATE_NEW_PROCESS_GROUP"):
        popen_kwargs["creationflags"] = subprocess.CREATE_NEW_PROCESS_GROUP

    rc = 1
    try:
        with log_path.open("wb") as log_fh:
            popen_kwargs["stdout"] = log_fh
            popen_kwargs["stderr"] = subprocess.STDOUT
            proc: subprocess.Popen[Any] | None = None
            try:
                with _ACTIVE_PROCS_LOCK:
                    if _SHUTTING_DOWN.is_set():
                        return SuiteResult(
                            lane=lane,
                            name=spec.name,
                            rc=130,
                            elapsed_s=0.0,
                            log_path=log_path,
                            note="skipped (shutting down)",
                        )
                    proc = subprocess.Popen(cmd, **popen_kwargs)
                    _ACTIVE_PROCS.add(proc)
                try:
                    proc.wait()
                    rc = proc.returncode if proc.returncode is not None else 1
                except BaseException:
                    _kill_proc_tree(proc)
                    try:
                        proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        pass
                    raise
            finally:
                if proc is not None:
                    with _ACTIVE_PROCS_LOCK:
                        _ACTIVE_PROCS.discard(proc)
    except OSError as exc:
        log_path.write_text(f"failed to launch {shlex.join(cmd)}: {exc}\n", encoding="utf-8")
        rc = 127

    elapsed = time.monotonic() - t0
    status = "PASS" if rc == 0 else f"FAIL(rc={rc})"
    _log(f"[done  lane={lane}] {spec.name} {status} ({elapsed:.1f}s)")
    return SuiteResult(lane=lane, name=spec.name, rc=rc, elapsed_s=elapsed, log_path=log_path)


def run_lane(
    lane: int,
    specs: list[SuiteSpec],
    root: Path,
    bash_bin: str,
    log_dir: Path,
) -> list[SuiteResult]:
    results: list[SuiteResult] = []
    for spec in specs:
        results.append(run_suite(lane, spec, root, bash_bin, log_dir))
    return results


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Run non-differential test suites in parallel lanes.")
    parser.add_argument("--os", dest="target_os", required=True, choices=("linux", "macos", "windows", "wasm"))
    parser.add_argument("--batch", default="false", choices=("true", "false"))
    parser.add_argument("--il-levels", default="")
    parser.add_argument("--windows-oracle", default="full")
    parser.add_argument("--filter", default="", help="Comma-separated suite names to run (for targeted verification).")
    parser.add_argument("--dry-run", action="store_true", help="Print the lane plan without executing suites.")
    return parser.parse_args(argv)


def _install_signal_handlers() -> None:
    def _on_signal(signum: int, _frame: Any) -> None:
        _SHUTTING_DOWN.set()
        _kill_all_active()
        raise SystemExit(128 + signum)

    signal.signal(signal.SIGINT, _on_signal)
    if hasattr(signal, "SIGTERM"):
        signal.signal(signal.SIGTERM, _on_signal)


def main(argv: list[str] | None = None) -> int:
    _install_signal_handlers()
    args = parse_args(sys.argv[1:] if argv is None else argv)
    root = Path(__file__).resolve().parent.parent
    lanes = build_lanes(
        target_os=args.target_os,
        batch=(args.batch == "true"),
        il_levels=args.il_levels,
        windows_oracle=args.windows_oracle,
    )

    if args.filter:
        wanted = {tok.strip() for tok in args.filter.split(",") if tok.strip()}
        lanes = [[s for s in lane if s.name in wanted] for lane in lanes]
        lanes = [lane for lane in lanes if lane]
        if not lanes:
            print(f"no suites matched --filter={args.filter!r} for --os={args.target_os}", file=sys.stderr)
            return 2

    if args.dry_run:
        total = 0
        for idx, lane in enumerate(lanes, start=1):
            print(f"lane {idx}:")
            for spec in lane:
                total += 1
                env_str = " ".join(f"{k}={v}" for k, v in sorted(spec.env.items()))
                bash_str = spec.bash_override or "bash"
                prefix = f"{env_str} " if env_str else ""
                print(f"  - {spec.name}: {prefix}{bash_str} {' '.join(spec.args)}")
        print(f"total={total} lanes={len(lanes)}")
        return 0

    bash_bin = find_bash()
    t0 = time.monotonic()
    lane_results: dict[int, list[SuiteResult]] = {}

    with tempfile.TemporaryDirectory(prefix="csharpc_suites_") as log_dir_str:
        log_dir = Path(log_dir_str)
        pool = cf.ThreadPoolExecutor(max_workers=max(1, len(lanes)))
        try:
            futures = {
                pool.submit(run_lane, idx, specs, root, bash_bin, log_dir): idx
                for idx, specs in enumerate(lanes, start=1)
            }
            for fut in cf.as_completed(futures):
                idx = futures[fut]
                lane_results[idx] = fut.result()
        except BaseException:
            _SHUTTING_DOWN.set()
            _kill_all_active()
            pool.shutdown(wait=True, cancel_futures=True)
            raise
        else:
            pool.shutdown(wait=True)

        # Print every suite log deterministically by lane order inside GitHub Actions groups.
        all_results: list[SuiteResult] = []
        for idx in sorted(lane_results):
            for res in lane_results[idx]:
                all_results.append(res)
                status = "PASS" if res.rc == 0 else f"FAIL(rc={res.rc})"
                print(f"::group::{res.name} (lane {res.lane}, {status}, {res.elapsed_s:.1f}s)")
                if res.log_path is not None and res.log_path.is_file():
                    data = res.log_path.read_bytes()
                    sys.stdout.write(data.decode("utf-8", errors="replace"))
                    if data and not data.endswith(b"\n"):
                        sys.stdout.write("\n")
                elif res.note:
                    print(res.note)
                print("::endgroup::")

    wall_s = time.monotonic() - t0
    failed = [r for r in all_results if r.rc != 0]
    print("=== Suites summary ===")
    for res in all_results:
        status = "PASS" if res.rc == 0 else f"FAIL(rc={res.rc})"
        print(f"  lane {res.lane}  {res.name:<18}  {status:<12}  {res.elapsed_s:6.1f}s")
    print(f"total={len(all_results)} passed={len(all_results) - len(failed)} failed={len(failed)} wall={wall_s:.1f}s")
    if failed:
        print("failed suites: " + ", ".join(r.name for r in failed))
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
