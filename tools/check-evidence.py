#!/usr/bin/env python3
"""Validate consistency of benchmarks/latest.json against repo sources and docs."""
from __future__ import annotations

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


def fail(msg: str, errors: list[str]) -> None:
    errors.append(msg)


def main() -> int:
    errors: list[str] = []
    latest_path = ROOT / "benchmarks" / "latest.json"
    if not latest_path.is_file():
        print(f"error: missing {latest_path}", file=sys.stderr)
        return 1

    data = json.loads(latest_path.read_text(encoding="utf-8"))

    # 1. Verify TechEmpower arithmetic & percentages.
    for key in ("cli", "publishAot", "publishAotPgo"):
        entry = data["techempower"][key]
        b, t, w, total = entry["better"], entry["ties"], entry["worse"], entry["total"]
        if b + t + w != total:
            fail(f"techempower.{key}: {b}+{t}+{w} != {total}", errors)
        expected_pct = f"{(b + t) * 100.0 / total:.1f}%"
        if entry["pct"] != expected_pct:
            fail(f"techempower.{key}: pct {entry['pct']!r} != {expected_pct!r}", errors)
        if "interim" in entry:
            im = entry["interim"]
            if im["better"] + im["ties"] + im["worse"] != im["total"]:
                fail(
                    f"techempower.{key}.interim: "
                    f"{im['better']}+{im['ties']}+{im['worse']} != {im['total']}",
                    errors,
                )

    # 2. Verify hello world size budget matches tests/size/budgets/hello.txt.
    budget_file = ROOT / "tests" / "size" / "budgets" / "hello.txt"
    m = re.search(
        r"^linux-x86_64\s+hello\s+(\d+)\s*$",
        budget_file.read_text(encoding="utf-8"),
        re.MULTILINE,
    )
    if not m:
        fail("tests/size/budgets/hello.txt: missing linux-x86_64 hello row", errors)
    else:
        budget_kib = round(int(m.group(1)) / 1024)
        if data["helloWorld"]["budgetKiB"] != budget_kib:
            fail(
                f"helloWorld.budgetKiB {data['helloWorld']['budgetKiB']} != {budget_kib}",
                errors,
            )

    # 3. Verify microbenchmark row counts and unique names.
    for arch in ("x64", "arm64"):
        rows = data["benchmarks"][arch]
        if len(rows) < 20:
            fail(f"benchmarks.{arch}: expected >= 20 rows, got {len(rows)}", errors)
        names = [r["name"] for r in rows]
        if len(names) != len(set(names)):
            fail(f"benchmarks.{arch}: duplicate benchmark names", errors)

    # 4. Verify compatibility arithmetic.
    compat = data["compatibility"]
    expected_compat_pct = f"{compat['passed'] * 100.0 / compat['denominator']:.1f}%"
    if compat["pct"] != expected_compat_pct:
        fail(f"compatibility.pct {compat['pct']!r} != {expected_compat_pct!r}", errors)

    # 5. Verify package versions match .csproj files.
    versions: dict[str, str] = {}
    for rel in ("src/Csharpc/Csharpc.csproj", "src/Csharpc.Sdk/Csharpc.Sdk.csproj"):
        text = (ROOT / rel).read_text(encoding="utf-8")
        vm = re.search(r"<Version>([^<]+)</Version>", text)
        if not vm:
            fail(f"{rel}: missing <Version>", errors)
        else:
            versions[rel] = vm.group(1)
    if len(set(versions.values())) != 1:
        fail(f"package version mismatch across csprojs: {versions}", errors)
    pkg_version = next(iter(versions.values()), "")

    # 5b. Verify WebAssembly benchmark workloads.
    wasm_rows = data.get("wasm", {}).get("workloads", [])
    if len(wasm_rows) < 5:
        fail(f"wasm.workloads: expected >= 5 rows, got {len(wasm_rows)}", errors)
    else:
        for row in wasm_rows:
            if row["csharpcBytes"] <= 0 or row["aotBytes"] <= 0 or row["csharpcRunMs"] <= 0 or row["aotRunMs"] <= 0:
                fail(f"wasm.workloads[{row.get('name')}]: non-positive metric", errors)

    # 6. Guard against known stale hardcoded claims re-entering docs/website.
    stale_checks = [
        ("docs/src/components/home/PerformanceSection.astro", "1.05×–7.23×"),
        ("docs/src/components/home/PerformanceSection.astro", "1.1×–5.9× lower"),
        ("docs/benchmarks.md", "9.16 vs 9.39 MiB"),
        ("docs/adr/0027-pgo-and-layout.md", "9.16 vs 9.39 MiB"),
        ("docs/benchmarks.md", "Loses 24/24 ·"),
        ("README.md", "Loses 24/24 *(0 wins)*"),
        ("docs/capabilities.md", "0.1.0-alpha"),
        ("docs/drop-in.md", "0.1.0-alpha"),
        ("docs/scripts/generate-showcase.sh", "0.1.0-alpha"),
        ("docs/src/data/showcase.json", "0.1.0-alpha"),
        ("benchmarks/techempower/harness.py", "docs/06-roadmap.md"),
        ("benchmarks/techempower/run.sh", "docs/06-roadmap.md"),
        ("docs/src/components/home/HonestLimits.astro", "Four ARM64 workloads currently trail NativeAOT"),
        ("docs/benchmarks.md", "beats AOT **20/24** (4 losses"),
        ("docs/capabilities.md", "4` losses: `asyncfanout`"),
        ("benchmarks/RESULTS.md", "4 narrow losses vs NativeAOT"),
        ("README.md", "51881642354"),
    ]
    for rel, needle in stale_checks:
        p = ROOT / rel
        if p.is_file() and needle in p.read_text(encoding="utf-8"):
            fail(f"{rel}: contains stale string {needle!r}", errors)

    if pkg_version and (ROOT / "docs" / "drop-in.md").is_file():
        dropin_text = (ROOT / "docs" / "drop-in.md").read_text(encoding="utf-8")
        if f'Version="{pkg_version}.*"' not in dropin_text:
            fail(f"docs/drop-in.md: expected Csharpc.Sdk Version=\"{pkg_version}.*\"", errors)

    # 7. Verify differential sample count matches docs/capabilities.md, docs/benchmarks.md, README.md, AGENTS.md.
    sample_count = len(list((ROOT / "tests" / "samples").glob("*.cs")))
    sample_count_str = f"{sample_count:,}"
    for rel in ("docs/capabilities.md", "docs/benchmarks.md", "README.md", "AGENTS.md"):
        p = ROOT / rel
        if p.is_file() and sample_count_str not in p.read_text(encoding="utf-8"):
            fail(f"{rel}: expected differential sample count {sample_count_str}", errors)

    if errors:
        for err in errors:
            print(f"FAIL: {err}", file=sys.stderr)
        return 1

    print(
        f"evidence: ok (x64={len(data['benchmarks']['x64'])}, "
        f"arm64={len(data['benchmarks']['arm64'])}, "
        f"helloBudget={data['helloWorld']['budgetKiB']} KiB, version={pkg_version})"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
