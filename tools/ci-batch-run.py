#!/usr/bin/env python3
"""Batched differential test runner helper for tests/run.sh (CSHARPC_BATCH=1).

Groups eligible samples by exact #: directive set, merges each group into one
multi-entry source file with tools/batch-merger, compiles once per batch, and
runs every sample in its own fresh OS process (`<batch_exe> <sample_name>`).

Any batch compile failure, runtime mismatch, timeout, or non-batchable sample
transparently falls back to single-file compilation and execution so behavior
matches unbatched tests/run.sh byte-for-byte.
"""

from __future__ import annotations

import concurrent.futures as cf
import difflib
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from typing import Any

DIRECTIVE_RE = re.compile(r"^#:.*$", re.M)
TOP_LEVEL_TYPE_RE = re.compile(
    r"^((?:(?:public|internal|private|protected|sealed|abstract|static|partial|readonly|ref|unsafe|new|file)\s+)*)"
    r"(?:class|struct|record(?:\s+class|\s+struct)?|enum|interface|delegate\s+\S+)\s+([A-Za-z_]\w*)",
    re.M,
)
PLAIN_DIRS: tuple[str, ...] = ()
UNSAFE_DIRS: tuple[str, ...] = ("#:property AllowUnsafeBlocks=true",)
# Fatal POSIX signals that MSYS2/Cygwin encodes as (sig << 8) on Windows (e.g. 2816 = SIGSEGV << 8).
_WINDOWS_MSYS_CRASH_SIGNALS = frozenset({4, 5, 6, 7, 8, 10, 11})
_WINDOWS_BASH_CRASH_MAX_ATTEMPTS = 3


def is_windows_bash_startup_crash(
    host_os: str,
    rc: int | str,
    stdout_text: str,
    stderr_text: str,
) -> bool:
    """True when MSYS2 bash.EXE crashed on startup on Windows before run.sh emitted any output.

    On windows-11-arm (Prism x64 emulation), spawning bash.EXE concurrently intermittently aborts
    with a Windows NTSTATUS exception (0x8xxxxxxx / 0xCxxxxxxx, e.g. 0xC0000005 ACCESS_VIOLATION
    or 0x80000004 SINGLE_STEP) or an MSYS2/Cygwin fatal-signal wait status (sig << 8, e.g. 2816)
    and zero stdout/stderr bytes.
    """
    if host_os != "windows" or not isinstance(rc, int) or rc == 0:
        return False
    if stdout_text.strip() or stderr_text.strip():
        return False
    u32 = rc & 0xFFFFFFFF
    if (u32 & 0xF0000000) in (0x80000000, 0xC0000000):
        return True
    return rc > 0 and (rc & 0xFF) == 0 and (rc >> 8) in _WINDOWS_MSYS_CRASH_SIGNALS


def extract_top_level_types(src_path: Path) -> set[str]:
    types: set[str] = set()
    text = src_path.read_text(encoding="utf-8", errors="replace")
    for match in TOP_LEVEL_TYPE_RE.finditer(text):
        mods = match.group(1).split()
        name = match.group(2)
        if "file" in mods or name == "Program":
            continue
        types.add(name)
    return types


def pack_disjoint_batches(
    names: list[str],
    types_map: dict[str, set[str]],
    max_count: int,
) -> list[list[str]]:
    batches: list[list[str]] = []
    batch_types: list[set[str]] = []
    for n in names:
        tset = types_map.get(n, set())
        placed = False
        for idx, b in enumerate(batches):
            if len(b) < max_count and batch_types[idx].isdisjoint(tset):
                b.append(n)
                batch_types[idx].update(tset)
                placed = True
                break
        if not placed:
            batches.append([n])
            batch_types.append(set(tset))
    return batches


def load_list(path: Path) -> set[str]:
    out: set[str] = set()
    if not path.is_file():
        return out
    for raw in path.read_text(encoding="utf-8", errors="replace").splitlines():
        item = raw.split("#", 1)[0].strip()
        if item:
            out.add(item)
    return out


def load_weights(path: Path) -> dict[str, int]:
    out: dict[str, int] = {}
    if not path.is_file():
        return out
    for raw in path.read_text(encoding="utf-8", errors="replace").splitlines():
        line = raw.split("#", 1)[0].strip()
        if not line:
            continue
        parts = line.split()
        if len(parts) >= 2:
            try:
                out[parts[0]] = int(parts[1])
            except ValueError:
                pass
    return out


def load_platform_skips(path: Path, target_os: str, target_arch: str = "") -> dict[str, str]:
    skips: dict[str, str] = {}
    if not path.is_file():
        return skips
    keys = {target_os}
    if target_arch:
        keys.add(target_arch)
        keys.add(f"{target_os}-{target_arch}")
    for raw in path.read_text(encoding="utf-8", errors="replace").splitlines():
        line = raw.strip()
        if not line or line.startswith("#"):
            continue
        parts = line.split(None, 2)
        if len(parts) == 3 and parts[0] in keys and parts[1] not in skips:
            skips[parts[1]] = parts[2].strip()
    return skips


def extract_leading_directives(src_path: Path) -> tuple[str, ...]:
    dirs: list[str] = []
    with src_path.open(encoding="utf-8", errors="replace") as fh:
        for line in fh:
            s = line.rstrip("\r\n")
            if s.startswith("#:"):
                dirs.append(s)
            elif not s.strip() or s.lstrip().startswith("//"):
                continue
            else:
                break
    return tuple(sorted(dirs))


def normalize_expected(data: bytes, target_os: str) -> bytes:
    if target_os == "windows":
        # Match tests/platform.sh: perl -pe 's/\n/\r\n/g'
        return data.replace(b"\n", b"\r\n")
    return data


def normalize_exit(code: int, target_os: str) -> int:
    if target_os == "windows":
        if (code & 0xC0000000) == 0xC0000000:
            return 127
        return code & 0xFF
    if code < 0:
        return 128 - code
    return code


_ACTIVE_PROCS_LOCK = threading.Lock()
_ACTIVE_PROCS: set[subprocess.Popen[Any]] = set()
_SHUTTING_DOWN = threading.Event()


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


def run_process(
    cmd: list[str],
    timeout_s: int | None,
    stdin_path: Path | None = None,
    extra_env: dict[str, str] | None = None,
    unset_env: tuple[str, ...] = (),
) -> tuple[int | str, bytes, bytes]:
    env = os.environ.copy()
    for key in unset_env:
        env.pop(key, None)
    if extra_env:
        env.update(extra_env)
    stdin_fh = None
    try:
        if stdin_path is not None and stdin_path.is_file():
            stdin_fh = stdin_path.open("rb")
        else:
            stdin_fh = subprocess.DEVNULL  # type: ignore[assignment]
        with tempfile.TemporaryFile() as out_fh, tempfile.TemporaryFile() as err_fh:
            popen_kwargs: dict[str, Any] = {
                "stdin": stdin_fh,
                "stdout": out_fh,
                "stderr": err_fh,
                "env": env,
            }
            if os.name == "posix":
                popen_kwargs["start_new_session"] = True
            with _ACTIVE_PROCS_LOCK:
                if _SHUTTING_DOWN.is_set():
                    raise KeyboardInterrupt
                proc = subprocess.Popen(cmd, **popen_kwargs)
                _ACTIVE_PROCS.add(proc)
            try:
                try:
                    proc.wait(timeout=timeout_s)
                    rc: int | str = proc.returncode
                except subprocess.TimeoutExpired:
                    _kill_proc_tree(proc)
                    try:
                        proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        pass
                    rc = "timeout"
                except BaseException:
                    _kill_proc_tree(proc)
                    try:
                        proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        pass
                    raise
                out_fh.seek(0)
                err_fh.seek(0)
                return rc, out_fh.read(), err_fh.read()
            finally:
                with _ACTIVE_PROCS_LOCK:
                    _ACTIVE_PROCS.discard(proc)
    finally:
        if stdin_fh is not None and stdin_fh is not subprocess.DEVNULL:
            stdin_fh.close()


def format_diff(want: bytes, got: bytes, max_lines: int) -> str:
    w_lines = want.decode("utf-8", errors="replace").splitlines(True)
    g_lines = got.decode("utf-8", errors="replace").splitlines(True)
    lines = list(difflib.unified_diff(w_lines, g_lines, "expected", "actual"))
    return "".join(f"     {ln}" for ln in lines[:max_lines])


def run_standalone_sample(
    name: str,
    cfg: dict[str, Any],
    work_root: Path,
    extra_env: dict[str, str] | None = None,
    is_heavy: bool = False,
    log_progress: bool = False,
) -> tuple[int, str]:
    """Run one sample via tests/run.sh's exact single-file contract."""
    t0 = time.monotonic()
    root = Path(cfg["root"])
    samples_dir = root / "tests" / "samples"
    src = samples_dir / f"{name}.cs"
    opt = cfg["opt"]
    target_os = cfg["target_os"]
    exe_suffix = cfg["exe_suffix"]
    timeout_s = int(cfg["timeout_s"])
    diff_lines = int(cfg["diff_lines"])
    csharpc_cmd: list[str] = cfg["csharpc_cmd"]
    target_flags: list[str] = cfg["target_flags"]
    culture_pin: list[str] = cfg["culture_pin"]
    run_prefix: list[str] = cfg["run_prefix"]
    skips: dict[str, str] = cfg["skips"]
    label = f"{name} [{opt}]"

    merged_env = dict(extra_env or {})
    if is_heavy and not os.environ.get("CSHARPC_MEMORY_MB"):
        merged_env["CSHARPC_MEMORY_MB"] = str(cfg["heavy_memory_mb"])
    if target_os != "wasm" and not os.environ.get("CSHARPC_CACHE_DIR"):
        merged_env.setdefault("CSHARPC_CACHE_DIR", str(work_root / "obj_cache"))
    if not is_heavy and int(cfg["jobs"]) > 1 and not os.environ.get("CSHARPC_THREADS"):
        merged_env["CSHARPC_THREADS"] = "2"
    elif is_heavy and cfg.get("host_os") == "macos" and not os.environ.get("CSHARPC_THREADS"):
        merged_env["CSHARPC_THREADS"] = str(max(1, int(cfg["jobs"])))

    def _finish(rc: int, text: str) -> tuple[int, str]:
        if log_progress:
            print(f"[standalone {name}] rc={rc} ({time.monotonic() - t0:.1f}s)", file=sys.stderr, flush=True)
        return rc, text

    def _run_via_bash() -> tuple[int, str]:
        run_env = dict(merged_env)
        run_env["CSHARPC_JOBS"] = "1"
        run_env["CSHARPC_BATCH"] = "0"
        bash_bin = cfg.get("bash_bin") or "bash"
        host_os = str(cfg.get("host_os") or "")
        run_sh = (root / "tests" / "run.sh").as_posix() if host_os == "windows" else str(root / "tests" / "run.sh")
        max_attempts = _WINDOWS_BASH_CRASH_MAX_ATTEMPTS if host_os == "windows" else 1
        rc: int | str = 1
        stdout_text = ""
        stderr_text = ""
        for attempt in range(1, max_attempts + 1):
            rc, out_b, err_b = run_process(
                [bash_bin, run_sh, "--exact", "--opt", opt, name],
                timeout_s=None,
                extra_env=run_env,
            )
            stdout_text = out_b.decode("utf-8", errors="replace")
            stderr_text = err_b.decode("utf-8", errors="replace")
            if attempt < max_attempts and is_windows_bash_startup_crash(host_os, rc, stdout_text, stderr_text):
                print(
                    f"[standalone {name}] retrying Windows bash startup crash (attempt {attempt}/{max_attempts}, rc={rc})",
                    file=sys.stderr,
                    flush=True,
                )
                time.sleep(0.25 * attempt)
                continue
            break
        # Filter out trailing summary line so caller prints exact per-sample output.
        out_lines = [
            ln
            for ln in stdout_text.splitlines()
            if ln.startswith(("PASS ", "FAIL ", "SKIP ", "     "))
        ]
        pass_prefix = f"PASS {label}"
        skip_prefix = f"SKIP {label}"
        if rc == 0 and any(ln == pass_prefix or ln.startswith(pass_prefix + " ") for ln in out_lines):
            return _finish(0, "\n".join(out_lines) + "\n")
        if rc == 0 and any(ln == skip_prefix or ln.startswith(skip_prefix + " ") for ln in out_lines):
            return _finish(2, "\n".join(out_lines) + "\n")
        if out_lines:
            return _finish(1, "\n".join(out_lines) + "\n")
        err_lines = [ln for ln in (stderr_text or stdout_text or "").splitlines() if ln.strip()][:6]
        detail = "".join(f"     {ln}\n" for ln in err_lines)
        return _finish(1, f"FAIL {label} (standalone failed rc={rc})\n{detail}")

    # Match tests/run.sh check order: .diagnostics -> .expected -> live/.env/windows .exitcode -> non-live skip.
    if (samples_dir / f"{name}.diagnostics").is_file():
        return _run_via_bash()

    expected_path = samples_dir / f"{name}.expected"
    if not expected_path.is_file():
        return _finish(1, f"FAIL {label} (no .expected — record it with --regen)\n")

    if (
        (samples_dir / f"{name}.env").is_file()
        or skips.get(name, "").startswith("live:")
        or (target_os == "windows" and (samples_dir / f"{name}.exitcode").is_file())
    ):
        return _run_via_bash()

    reason = skips.get(name, "")
    if reason:
        return _finish(2, f"SKIP {label} (platform-dependent on {target_os}: {reason})\n")

    w = Path(tempfile.mkdtemp(prefix=f"s_{name}_", dir=str(work_root)))
    try:
        exe = w / f"{name}{opt}{exe_suffix}"
        extra_flags = os.environ.get("CSHARPC_FLAGS", "").split()
        cmd = [*csharpc_cmd, *target_flags, opt, *extra_flags, str(src), *culture_pin, "-o", str(exe)]
        rc, _out, err = run_process(cmd, timeout_s=None, extra_env=merged_env)
        if rc != 0:
            detail = "\n".join(
                f"     {ln}" for ln in err.decode("utf-8", errors="replace").splitlines()[:8]
            )
            return _finish(1, f"FAIL {label} (compile error)\n{detail}\n" if detail else f"FAIL {label} (compile error)\n")

        want = normalize_expected(expected_path.read_bytes(), target_os)
        ec_path = samples_dir / f"{name}.exitcode"
        want_code = int(ec_path.read_text(encoding="utf-8").strip()) if ec_path.is_file() else 0
        stdin_path = samples_dir / f"{name}.stdin"
        rrc, rout, rerr = run_process(
            [*run_prefix, str(exe)],
            timeout_s=timeout_s,
            stdin_path=stdin_path if stdin_path.is_file() else None,
        )
        got_code = rrc if isinstance(rrc, str) else normalize_exit(rrc, target_os)
        if rout == want and got_code == want_code:
            return _finish(0, f"PASS {label}\n")
        lines = [f"FAIL {label} (exit {got_code}, expected {want_code})\n"]
        diff_txt = format_diff(want, rout, diff_lines)
        if diff_txt:
            lines.append(diff_txt)
        if rerr:
            err_lines = rerr.decode("utf-8", errors="replace").splitlines()[:10]
            lines.extend(f"     stderr: {ln}\n" for ln in err_lines)
        return _finish(1, "".join(lines))
    finally:
        shutil.rmtree(w, ignore_errors=True)


def run_batch(
    batch_id: str,
    directives: tuple[str, ...],
    names: list[str],
    cfg: dict[str, Any],
    work_root: Path,
    is_heavy: bool = False,
) -> dict[str, tuple[int, str]]:
    """Merge, compile once, execute each sample isolated, fallback standalone on any issue."""
    root = Path(cfg["root"])
    samples_dir = root / "tests" / "samples"
    opt = cfg["opt"]
    target_os = cfg["target_os"]
    exe_suffix = cfg["exe_suffix"]
    timeout_s = int(cfg["timeout_s"])
    csharpc_cmd: list[str] = cfg["csharpc_cmd"]
    target_flags: list[str] = cfg["target_flags"]
    culture_pin: list[str] = cfg["culture_pin"]
    run_prefix: list[str] = cfg["run_prefix"]
    merger_dll = cfg["merger_dll"]
    dotnet = cfg["dotnet"]
    extra_env: dict[str, str] = {}
    if is_heavy and not os.environ.get("CSHARPC_MEMORY_MB"):
        extra_env["CSHARPC_MEMORY_MB"] = str(cfg["heavy_memory_mb"])
    if is_heavy and cfg.get("host_os") == "macos" and not os.environ.get("CSHARPC_THREADS"):
        extra_env["CSHARPC_THREADS"] = str(max(1, int(cfg["jobs"])))
    elif int(cfg["jobs"]) > 1 and not os.environ.get("CSHARPC_THREADS"):
        extra_env["CSHARPC_THREADS"] = "2"

    results: dict[str, tuple[int, str]] = {}
    w = Path(tempfile.mkdtemp(prefix=f"b_{batch_id}_", dir=str(work_root)))
    try:
        manifest_path = w / "manifest.json"
        merged_cs = w / f"{batch_id}.cs"
        manifest = {
            "out_dir": str(w / "src"),
            "directives": list(directives),
            "samples": [{"name": n, "path": str(samples_dir / f"{n}.cs")} for n in names],
        }
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")

        mrc, mout, _merr = run_process(
            [dotnet, merger_dll, "--manifest", str(manifest_path)],
            timeout_s=120,
        )
        if mrc != 0:
            for n in names:
                results[n] = run_standalone_sample(n, cfg, work_root, extra_env, is_heavy=is_heavy)
            return results

        mres = json.loads(mout.decode("utf-8"))
        included: list[str] = mres.get("included", [])
        skipped_by_merger: list[str] = list((mres.get("skipped") or {}).keys())
        source_files: list[str] = mres.get("files") or ([str(merged_cs)] if merged_cs.is_file() else [])
        if included and not all(Path(sf).is_file() for sf in source_files):
            for n in names:
                results[n] = run_standalone_sample(n, cfg, work_root, extra_env, is_heavy=is_heavy)
            return results

        # Compile merged batch once without populating CSHARPC_CACHE_DIR.
        batch_ok = False
        compile_s = 0.0
        err_note = ""
        exe = w / f"{batch_id}{opt}{exe_suffix}"
        if included and source_files:
            extra_flags = os.environ.get("CSHARPC_FLAGS", "").split()
            cmd = [
                *csharpc_cmd,
                *target_flags,
                opt,
                *extra_flags,
                *source_files,
                *culture_pin,
                "-o",
                str(exe),
            ]
            tc0 = time.monotonic()
            crc, cout, cerr = run_process(
                cmd,
                timeout_s=None if is_heavy else max(timeout_s, 300),
                extra_env=extra_env,
                unset_env=("CSHARPC_CACHE_DIR",),
            )
            compile_s = time.monotonic() - tc0
            batch_ok = crc == 0 and exe.is_file()
            if not batch_ok:
                err_text = (cerr or b"").decode("utf-8", errors="replace").splitlines()
                out_text = (cout or b"").decode("utf-8", errors="replace").splitlines()
                cand_lines = [ln.strip() for ln in (err_text or out_text) if ln.strip()]
                first_err = next((ln for ln in cand_lines if "error " in ln), cand_lines[0] if cand_lines else f"rc={crc}")
                err_note = f" err={first_err[:160]}"

        to_fallback = list(skipped_by_merger)
        tr0 = time.monotonic()
        if not batch_ok:
            to_fallback.extend(included)
        else:
            for n in included:
                exp_path = samples_dir / f"{n}.expected"
                if not exp_path.is_file():
                    to_fallback.append(n)
                    continue
                want = normalize_expected(exp_path.read_bytes(), target_os)
                rrc, rout, _rerr = run_process([*run_prefix, str(exe), n], timeout_s=timeout_s)
                got_code = rrc if isinstance(rrc, str) else normalize_exit(rrc, target_os)
                if rout == want and got_code == 0:
                    results[n] = (0, f"PASS {n} [{opt}]\n")
                else:
                    to_fallback.append(n)
        run_s = time.monotonic() - tr0
        print(
            f"[batch {batch_id}] {len(included)} incl, {len(to_fallback)} fb "
            f"(compile={compile_s:.1f}s run={run_s:.1f}s ok={batch_ok}){err_note}",
            file=sys.stderr,
            flush=True,
        )

        for n in to_fallback:
            results[n] = run_standalone_sample(n, cfg, work_root, extra_env, is_heavy=is_heavy, log_progress=is_heavy)
        return results
    finally:
        shutil.rmtree(w, ignore_errors=True)


def chunked(items: list[str], size: int) -> list[list[str]]:
    return [items[i : i + size] for i in range(0, len(items), size)]


def chunked_weighted(items: list[str], weights: dict[str, int], max_count: int, max_weight: int) -> list[list[str]]:
    batches: list[list[str]] = []
    cur: list[str] = []
    cur_w = 0
    for n in items:
        w = weights.get(n, 10)
        if cur and (len(cur) >= max_count or cur_w + w > max_weight):
            batches.append(cur)
            cur = []
            cur_w = 0
        cur.append(n)
        cur_w += w
    if cur:
        batches.append(cur)
    return batches


def classify_candidates(
    dirs: tuple[str, ...],
    names: list[str],
    cfg: dict[str, Any],
    work_root: Path,
) -> tuple[list[str], list[str]]:
    """Pre-filter non-batchable samples via BatchMerger --classify so chunks stay dense and clean."""
    if not names:
        return [], []
    samples_dir = Path(cfg["root"]) / "tests" / "samples"
    manifest_path = work_root / f"classify_{abs(hash((dirs, len(names))))}.json"
    manifest = {
        "classify": True,
        "directives": list(dirs),
        "samples": [{"name": n, "path": str(samples_dir / f"{n}.cs")} for n in names],
    }
    try:
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        rc, out, _err = run_process(
            [cfg["dotnet"], cfg["merger_dll"], "--classify", "--manifest", str(manifest_path)],
            timeout_s=120,
        )
        if rc != 0:
            return names, []
        res = json.loads(out.decode("utf-8"))
        inc = res.get("included") or []
        skp = list((res.get("skipped") or {}).keys())
        return inc, skp
    except Exception:
        return names, []
    finally:
        try:
            manifest_path.unlink()
        except OSError:
            pass


def main() -> int:
    if hasattr(signal, "SIGTERM"):
        def _on_sigterm(signum: int, _frame: Any) -> None:
            raise SystemExit(128 + signum)

        signal.signal(signal.SIGTERM, _on_sigterm)

    if os.name == "posix":
        import resource

        try:
            _soft, hard = resource.getrlimit(resource.RLIMIT_CORE)
            resource.setrlimit(resource.RLIMIT_CORE, (0, hard))
        except Exception:
            pass

    t_start = time.monotonic()
    cfg = json.loads(sys.stdin.read())
    root = Path(cfg["root"])
    samples_dir = root / "tests" / "samples"
    selected: list[str] = cfg["selected"]
    opt: str = cfg["opt"]
    target_os: str = cfg["target_os"]
    target_arch: str = cfg.get("target_arch", "")
    jobs: int = max(1, int(cfg["jobs"]))
    default_batch = 16 if cfg.get("host_os") == "macos" else 24
    batch_size: int = max(2, int(os.environ.get("CSHARPC_BATCH_SIZE", str(default_batch))))

    skips = load_platform_skips(root / "tests" / "platform-skips.txt", target_os, target_arch)
    serial = load_list(root / "tests" / "serial-samples.txt")
    heavy = load_list(root / "tests" / "heavy-samples.txt")
    no_batch = load_list(root / "tests" / "no-batch-samples.txt")
    weights = load_weights(root / "tests" / "sample-weights.txt")
    cfg["skips"] = skips

    results: dict[str, tuple[int, str]] = {}
    light_by_dirs: dict[tuple[str, ...], list[str]] = {}
    medium_by_dirs: dict[tuple[str, ...], list[str]] = {}
    heavy_by_dirs: dict[tuple[str, ...], list[str]] = {}
    heavy_standalone: list[str] = []
    standalone: list[str] = []
    serial_list: list[str] = []

    skip_list_file = os.environ.get("CSHARPC_SKIP_LIST", "")
    external_skips = load_list(Path(skip_list_file)) if skip_list_file else set()

    for name in selected:
        if (samples_dir / f"{name}.diagnostics").is_file():
            if name in serial:
                serial_list.append(name)
            elif name in heavy:
                heavy_standalone.append(name)
            else:
                standalone.append(name)
            continue
        if not (samples_dir / f"{name}.expected").is_file():
            results[name] = (1, f"FAIL {name} [{opt}] (no .expected — record it with --regen)\n")
            continue
        if name in external_skips:
            results[name] = (2, f"SKIP {name} [{opt}] (run by another job: {skip_list_file})\n")
            continue
        if name in skips:
            if skips[name].startswith("live:"):
                if name in serial:
                    serial_list.append(name)
                elif name in heavy:
                    heavy_standalone.append(name)
                else:
                    standalone.append(name)
            else:
                results[name] = (2, f"SKIP {name} [{opt}] (platform-dependent on {target_os}: {skips[name]})\n")
            continue
        if name in serial:
            serial_list.append(name)
            continue
        has_sidecar = any((samples_dir / f"{name}.{ext}").is_file() for ext in ("diagnostics", "stdin", "env", "exitcode", "aot"))
        if name in heavy:
            if name in no_batch or has_sidecar:
                heavy_standalone.append(name)
            else:
                dirs = extract_leading_directives(samples_dir / f"{name}.cs")
                heavy_by_dirs.setdefault(dirs, []).append(name)
            continue
        if name in no_batch or has_sidecar:
            standalone.append(name)
            continue

        dirs = extract_leading_directives(samples_dir / f"{name}.cs")
        if weights.get(name, 10) >= 30:
            medium_by_dirs.setdefault(dirs, []).append(name)
        else:
            light_by_dirs.setdefault(dirs, []).append(name)

    try:
        with tempfile.TemporaryDirectory(prefix="csharpc_batch_") as work_str:
            work_root = Path(work_str)

            # Pre-classify candidate samples per directive group so non-batchable ones go straight to standalone.
            for dirs, names in sorted(list(heavy_by_dirs.items())):
                inc, skp = classify_candidates(dirs, names, cfg, work_root)
                heavy_by_dirs[dirs] = inc
                heavy_standalone.extend(skp)
            for dirs, names in sorted(list(medium_by_dirs.items())):
                inc, skp = classify_candidates(dirs, names, cfg, work_root)
                medium_by_dirs[dirs] = inc
                standalone.extend(skp)
            for dirs, names in sorted(list(light_by_dirs.items())):
                inc, skp = classify_candidates(dirs, names, cfg, work_root)
                light_by_dirs[dirs] = inc
                standalone.extend(skp)

            heavy_batch_max = 2 if (cfg.get("host_os") == "macos" or target_os == "wasm") else 3
            heavy_tasks: list[tuple[str, Any]] = []
            hb_idx = 0
            for dirs, names in sorted(heavy_by_dirs.items()):
                names.sort(key=lambda n: (-weights.get(n, 180), n))
                for ch in chunked(names, heavy_batch_max):
                    if len(ch) == 1:
                        heavy_standalone.append(ch[0])
                    else:
                        heavy_tasks.append(("batch", (f"heavy_{hb_idx}", dirs, ch)))
                        hb_idx += 1
            heavy_standalone.sort(key=lambda n: (-weights.get(n, 180), n))
            for hname in heavy_standalone:
                heavy_tasks.append(("single", hname))

            normal_batches: list[tuple[str, tuple[str, ...], list[str]]] = []
            b_idx = 0
            for dirs, names in sorted(medium_by_dirs.items()):
                names.sort(key=lambda n: (-weights.get(n, 30), n))
                for ch in chunked_weighted(names, weights, 6, 300):
                    if len(ch) == 1:
                        standalone.append(ch[0])
                    else:
                        normal_batches.append((f"med_{b_idx}", dirs, ch))
                        b_idx += 1
            for dirs, names in sorted(light_by_dirs.items()):
                size = min(12, batch_size) if dirs == UNSAFE_DIRS else batch_size
                for ch in chunked(names, size):
                    if len(ch) == 1:
                        standalone.append(ch[0])
                    else:
                        normal_batches.append((f"grp_{b_idx}", dirs, ch))
                        b_idx += 1

            standalone.sort(key=lambda n: (-weights.get(n, 10), n))
            light_cnt = sum(len(v) for v in light_by_dirs.values())
            med_cnt = sum(len(v) for v in medium_by_dirs.values())
            hvy_batch_cnt = sum(len(p[2]) for k, p in heavy_tasks if k == "batch")
            print(
                f"[batch-plan] selected={len(selected)} light={light_cnt} medium={med_cnt} "
                f"heavy_batched={hvy_batch_cnt} heavy_single={len(heavy_standalone)} "
                f"standalone={len(standalone)} serial={len(serial_list)}",
                file=sys.stderr,
                flush=True,
            )

            # Warm ~/.cache/csharpc once with one fast item before parallelizing.
            if standalone and weights.get(standalone[-1], 10) < 30:
                first = standalone.pop()
                results[first] = run_standalone_sample(first, cfg, work_root)
            elif normal_batches:
                bid, bdirs, bnames = normal_batches.pop(0)
                results.update(run_batch(f"warm_{bid}", bdirs, bnames, cfg, work_root))
            elif standalone:
                first = standalone.pop()
                results[first] = run_standalone_sample(first, cfg, work_root, log_progress=(weights.get(first, 10) >= 30))

            # Heavy tasks run standalone or as heavy batches (max 1 active alongside ordinary work; serial on macOS 7 GB RAM).
            serial_heavy_tasks: list[tuple[str, Any]] = []
            if cfg.get("host_os") == "macos":
                serial_heavy_tasks = heavy_tasks
                heavy_tasks = []

            normal_tasks: list[tuple[str, Any]] = [("batch", b) for b in normal_batches]
            for n in standalone:
                normal_tasks.append(("single", n))

            # Keep at most 1 heavy task running concurrently alongside ordinary tasks.
            active_heavy: cf.Future[tuple[str, Any]] | None = None
            active_normals: list[cf.Future[tuple[str, Any]]] = []
            h_idx = 0
            n_idx = 0

            pool = cf.ThreadPoolExecutor(max_workers=jobs)
            try:
                while h_idx < len(heavy_tasks) or n_idx < len(normal_tasks) or active_heavy is not None or active_normals:
                    in_flight = (1 if active_heavy is not None else 0) + len(active_normals)
                    while in_flight < jobs and (h_idx < len(heavy_tasks) or n_idx < len(normal_tasks)):
                        if active_heavy is None and h_idx < len(heavy_tasks):
                            hkind, hpayload = heavy_tasks[h_idx]
                            h_idx += 1
                            if hkind == "batch":
                                bid, bdirs, bnames = hpayload
                                active_heavy = pool.submit(
                                    lambda a=bid, b=bdirs, c=bnames: ("batch", run_batch(a, b, c, cfg, work_root, is_heavy=True))
                                )
                            else:
                                active_heavy = pool.submit(
                                    lambda s=hpayload: ("single", (s, run_standalone_sample(s, cfg, work_root, is_heavy=True, log_progress=True)))
                                )
                            in_flight += 1
                        elif n_idx < len(normal_tasks):
                            kind, payload = normal_tasks[n_idx]
                            n_idx += 1
                            if kind == "batch":
                                bid, bdirs, bnames = payload
                                active_normals.append(
                                    pool.submit(lambda a=bid, b=bdirs, c=bnames: ("batch", run_batch(a, b, c, cfg, work_root)))
                                )
                            else:
                                sname = payload
                                lp = weights.get(sname, 10) >= 30
                                active_normals.append(
                                    pool.submit(lambda s=sname, p=lp: ("single", (s, run_standalone_sample(s, cfg, work_root, log_progress=p))))
                                )
                            in_flight += 1
                        else:
                            break

                    wait_set: list[cf.Future[Any]] = list(active_normals)
                    if active_heavy is not None:
                        wait_set.append(active_heavy)
                    if not wait_set:
                        break
                    done, _ = cf.wait(wait_set, return_when=cf.FIRST_COMPLETED)
                    for fut in done:
                        if fut is active_heavy:
                            hkind, hpayload = fut.result()
                            if hkind == "batch":
                                results.update(hpayload)
                            else:
                                hname, res = hpayload
                                results[hname] = res
                            active_heavy = None
                        else:
                            active_normals.remove(fut)
                            kind, payload = fut.result()
                            if kind == "batch":
                                results.update(payload)
                            else:
                                sname, res = payload
                                results[sname] = res
            except BaseException:
                _SHUTTING_DOWN.set()
                _kill_all_active()
                pool.shutdown(wait=True, cancel_futures=True)
                raise
            else:
                pool.shutdown(wait=True)

            # Heavy tasks on macOS and serial samples run alone at the end.
            for hkind, hpayload in serial_heavy_tasks:
                if hkind == "batch":
                    bid, bdirs, bnames = hpayload
                    results.update(run_batch(bid, bdirs, bnames, cfg, work_root, is_heavy=True))
                else:
                    results[hpayload] = run_standalone_sample(hpayload, cfg, work_root, is_heavy=True, log_progress=True)
            for name in serial_list:
                results[name] = run_standalone_sample(name, cfg, work_root, log_progress=(weights.get(name, 10) >= 30))
    except BaseException:
        _SHUTTING_DOWN.set()
        _kill_all_active()
        raise

    passed = 0
    failed = 0
    skipped = 0
    failed_names: list[str] = []
    for name in selected:
        rc, text = results[name]
        sys.stdout.write(text)
        if rc == 0:
            passed += 1
        elif rc == 1:
            failed += 1
            failed_names.append(f"{name} [{opt}]")
        elif rc == 2:
            skipped += 1
    sys.stdout.flush()
    print(
        f"[batch-summary] total={len(selected)} passed={passed} failed={failed} skipped={skipped} elapsed={time.monotonic() - t_start:.1f}s",
        file=sys.stderr,
        flush=True,
    )

    summary_path = os.environ.get("CSHARPC_BATCH_SUMMARY_OUT", "")
    if summary_path:
        Path(summary_path).write_text(
            json.dumps({"passed": passed, "failed": failed, "skipped": skipped, "failed_names": failed_names}),
            encoding="utf-8",
        )
    return 0 if failed == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
