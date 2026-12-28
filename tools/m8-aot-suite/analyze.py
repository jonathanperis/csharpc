#!/usr/bin/env python3
"""Aggregate and rank results from a tools/m8-aot-suite/run.sh run.

    python3 -I tools/m8-aot-suite/analyze.py WORK_DIR EXCLUDED_TSV
"""
import collections
import os
import re
import sys

CATEGORIES = [
    "PASS",
    "COMPILE-UNSUPPORTED",
    "COMPILE-ERROR",
    "COMPILE-CRASH",
    "RUNTIME-DIFF",
    "RUNTIME-CRASH",
]
UNSUPPORTED_DIAG = re.compile(r"error (CSLLVM000[125]): (.*)$")
NOT_SUPPORTED_PLAIN = re.compile(r": error : (.*not supported by csharpc yet.*)$")


def read(path, limit=None):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            return f.read() if limit is None else f.read(limit)
    except OSError:
        return ""


def median(xs):
    xs = sorted(xs)
    n = len(xs)
    return (xs[n // 2] if n % 2 else (xs[n // 2 - 1] + xs[n // 2]) / 2) if xs else 0


def kib(n):
    return f"{n / 1024:,.0f} KiB" if n < 10 * 1024 * 1024 else f"{n / 1024 / 1024:.1f} MiB"


def normalize_blocker(line):
    m = UNSUPPORTED_DIAG.search(line)
    if m:
        msg = re.sub(r" \[.*\.csproj\]$", "", m.group(2))
        msg = re.sub(r" \[in '.*$", "", msg)
        msg = re.sub(r"^not supported by csharpc yet: ", "", msg)
        msg = re.sub(r" has no implementation in the csharpc runtime yet$", "", msg)
        return f"{m.group(1)}: {msg}"
    m = NOT_SUPPORTED_PLAIN.search(line)
    if m:
        msg = re.sub(r" \[.*\.csproj\]$", "", m.group(1)).strip()
        if re.match(r"^\d+ construct\(s\) not supported by csharpc yet$", msg):
            return None
        return msg
    return None


def main():
    work = sys.argv[1]
    excluded_tsv = sys.argv[2]

    tests = []
    for line in read(os.path.join(work, "selected.tsv")).splitlines():
        if not line.strip() or line.startswith("#"):
            continue
        tests.append(line.split("\t")[0])

    results = {}
    for tid in tests:
        row = read(os.path.join(work, "results", f"{tid}.tsv")).rstrip("\n").split("\t")
        if len(row) >= 8:
            results[tid] = {
                "cat": row[1],
                "detail": row[2],
                "aot_cat": row[3],
                "aot_detail": row[4],
                "cc_ms": int(row[5]) if row[5].isdigit() else None,
                "aot_ms": int(row[6]) if row[6].isdigit() else None,
                "cc_bytes": int(row[7]) if row[7].isdigit() else None,
                "aot_bytes": int(row[8]) if len(row) > 8 and row[8].isdigit() else None,
            }

    in_scope = [t for t in tests if t in results and results[t]["aot_cat"] == "NATIVEAOT-OK"]
    aot_bad = [t for t in tests if t in results and results[t]["aot_cat"] != "NATIVEAOT-OK"]

    counts = collections.Counter(results[t]["cat"] for t in in_scope)
    n = len(in_scope)
    out = []
    w = out.append

    w(f"## dotnet/runtime NativeAOT SmokeTests Parity ({len(results)} of {len(tests)} finished)\n")
    w(f"**NativeAOT parity: {counts['PASS']} / {n} ({100 * counts['PASS'] / max(n, 1):.1f} %)** "
      f"({len(aot_bad)} NativeAOT-unsupported).\n")
    w("| outcome | tests | share |\n|---|---:|---:|")
    for c in CATEGORIES:
        w(f"| {c} | {counts[c]} | {100 * counts[c] / max(n, 1):.1f} % |")
    w("")

    both = [t for t in in_scope if results[t]["cat"] == "PASS" and results[t]["cc_ms"] is not None and results[t]["aot_ms"] is not None]
    if both:
        cms = [results[t]["cc_ms"] for t in both]
        ams = [results[t]["aot_ms"] for t in both]
        cb = [results[t]["cc_bytes"] for t in both if results[t]["cc_bytes"]]
        ab = [results[t]["aot_bytes"] for t in both if results[t]["aot_bytes"]]
        w(f"### Compile time and binary size ({len(both)} passing tests)\n")
        w("| | csharpc | NativeAOT |\n|---|---:|---:|")
        w(f"| publish time, median | {median(cms) / 1000:.1f} s | {median(ams) / 1000:.1f} s |")
        if cb and ab:
            w(f"| executable size, median | {kib(median(cb))} | {kib(median(ab))} |")
        w("")

    # Rank COMPILE-UNSUPPORTED blockers across all in-scope tests.
    blocker_tests = collections.defaultdict(set)
    test_blockers = {}
    for tid in in_scope:
        if results[tid]["cat"] != "COMPILE-UNSUPPORTED":
            continue
        log = read(os.path.join(work, "logs", tid, "csharpc.log"))
        found = set()
        for line in log.splitlines():
            b = normalize_blocker(line)
            if b:
                blocker_tests[b].add(tid)
                found.add(b)
        if not found and results[tid]["detail"]:
            blocker_tests[results[tid]["detail"]].add(tid)
            found.add(results[tid]["detail"])
        test_blockers[tid] = found

    sole_counts = collections.Counter(next(iter(bs)) for bs in test_blockers.values() if len(bs) == 1)
    if blocker_tests:
        w("### Ranked COMPILE-UNSUPPORTED blockers\n")
        w("| # | blocker | tests blocked | sole blocker | sample tests |\n|---:|---|---:|---:|---|")
        for i, (b, tids) in enumerate(sorted(blocker_tests.items(), key=lambda kv: (-len(kv[1]), -sole_counts[kv[0]], kv[0]))[:40], 1):
            sample = ", ".join(sorted(tids)[:3]) + ("…" if len(tids) > 3 else "")
            w(f"| {i} | `{b}` | {len(tids)} | {sole_counts[b]} | {sample} |")
        w("")

    for cat in ("COMPILE-CRASH", "RUNTIME-CRASH", "RUNTIME-DIFF", "COMPILE-ERROR"):
        items = [t for t in in_scope if results[t]["cat"] == cat]
        if not items:
            continue
        w(f"### {cat} ({len(items)})\n")
        for tid in items:
            w(f"- **{tid}**: {results[tid]['detail']}")
            if cat == "RUNTIME-DIFF":
                diff = read(os.path.join(work, "logs", tid, "diff"), 2000).splitlines()[:10]
                if diff:
                    w("  ```diff\n" + "\n".join("  " + l[:160] for l in diff) + "\n  ```")
            elif cat == "RUNTIME-CRASH":
                err = read(os.path.join(work, "logs", tid, "cc.err"), 2000).splitlines()[:4]
                if err:
                    w("  ```\n" + "\n".join("  " + l[:160] for l in err) + "\n  ```")
        w("")

    if aot_bad:
        w(f"### NativeAOT-unsupported ({len(aot_bad)})\n")
        for tid in aot_bad:
            w(f"- **{tid}**: {results[tid]['aot_detail']}")
        w("")

    w("### Per-test outcomes\n")
    w("| test | NativeAOT | csharpc | detail |\n|---|---|---|---|")
    for tid in tests:
        r = results.get(tid, {})
        w(f"| {tid} | {r.get('aot_cat', '-')} | {r.get('cat', '-')} | {r.get('detail', '')[:120]} |")
    w("")

    excl = []
    for line in read(excluded_tsv).splitlines():
        if line.strip() and not line.startswith("#"):
            excl.append(line.split("\t", 2))
    if excl:
        by_cat = collections.Counter(c for _, c, _ in excl)
        w(f"### Tracked skip list ({len(excl)} excluded .csproj files)\n")
        w("| category | projects |\n|---|---:|")
        for k, v in by_cat.most_common():
            w(f"| {k} | {v} |")
        w("")

    summary = "\n".join(out)
    with open(os.path.join(work, "summary.md"), "w", encoding="utf-8") as f:
        f.write(summary + "\n")
    print(summary)
    missing = [t for t in tests if t not in results]
    failed = [t for t in in_scope if results[t]["cat"] != "PASS"]
    if missing or failed:
        if missing:
            print(f"m8-aot-suite: {len(missing)} selected test(s) missing results: {', '.join(missing)}", file=sys.stderr)
        if failed:
            print(f"m8-aot-suite: {len(failed)} in-scope test(s) failed: {', '.join(failed)}", file=sys.stderr)
        sys.exit(1)


if __name__ == "__main__":
    main()
