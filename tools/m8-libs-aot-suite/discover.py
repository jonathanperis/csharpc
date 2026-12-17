#!/usr/bin/env python3
"""
Discovers dotnet/runtime v11.0.0 src/libraries/**/TrimmingTests/*.proj NativeAOT tests
and generates standalone net11.0 PublishAot=true test projects under WORK/projects/<id>/.

Usage: discover.py <SRC_DIR> <WORK_DIR> <EXCLUDED_TSV> <TFM> <RID>
Writes WORK_DIR/manifest.tsv: <id>\t<src_rel>\t<csproj>\t<bin_name>
"""
import glob
import os
import re
import shutil
import sys
import xml.etree.ElementTree as ET


# Packages needed for out-of-band Microsoft.Extensions.* libraries when built standalone
# outside the dotnet/runtime repo tree (all shipped as .NET 11.0.0 GA packages on NuGet).
EXTENSION_PACKAGES = {
    "Microsoft.Extensions.Caching.Abstractions": [
        "Microsoft.Extensions.Caching.Abstractions",
    ],
    "Microsoft.Extensions.DependencyInjection": [
        "Microsoft.Extensions.DependencyInjection",
    ],
    "Microsoft.Extensions.Hosting": [
        "Microsoft.Extensions.Hosting",
        "Microsoft.Extensions.DependencyInjection",
    ],
    "Microsoft.Extensions.Http": [
        "Microsoft.Extensions.Http",
        "Microsoft.Extensions.DependencyInjection",
    ],
    "Microsoft.Extensions.Logging.Console": [
        "Microsoft.Extensions.Logging.Console",
        "Microsoft.Extensions.Configuration",
        "Microsoft.Extensions.DependencyInjection",
    ],
    "Microsoft.Extensions.Options": [
        "Microsoft.Extensions.Options",
        "Microsoft.Extensions.Options.DataAnnotations",
        "Microsoft.Extensions.DependencyInjection",
    ],
}

PACKAGE_VERSION = "11.0.0"


def load_exclusions(path: str) -> dict[str, str]:
    out: dict[str, str] = {}
    if not os.path.exists(path):
        return out
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if not line or line.startswith("#"):
                continue
            parts = line.split("\t", 1)
            out[parts[0].strip()] = parts[1].strip() if len(parts) > 1 else ""
    return out


def split_semi(val: str) -> list[str]:
    return [x.strip() for x in re.split(r"[;\r\n]+", val or "") if x.strip()]


def rid_skipped(skip_val: str, rid: str) -> bool:
    if not skip_val:
        return False
    tokens = [x.lower() for x in split_semi(skip_val)]
    rid_l = rid.lower()
    if rid_l in tokens:
        return True
    # Also match OS-level skips like linux-x64 when running linux-x64
    return False


def condition_excluded(cond: str, rid: str) -> bool:
    if not cond:
        return False
    c = cond.replace(" ", "")
    # Upstream gates non-NativeAOT trimming tests with '$(RunNativeAotTestApps)' != 'true'
    if "'$(RunNativeAotTestApps)'!='true'" in c or "'$(IsNativeAot)'!='true'" in c:
        return True
    is_win = rid.startswith("win-")
    is_osx = rid.startswith("osx-")
    is_linux = rid.startswith("linux-")
    if "'$(TargetsWindows)'=='true'" in c and not is_win:
        return True
    if "'$(TargetsOSX)'=='true'" in c and not is_osx:
        return True
    if "'$(TargetsLinux)'=='true'" in c and not is_linux:
        return True
    if "'$(TargetsBrowser)'=='true'" in c or "'$(TargetsWasi)'=='true'" in c:
        return True
    if "'$(TargetsMobile)'=='true'" in c or "'$(TargetsAndroid)'=='true'" in c or "'$(TargetsAppleMobile)'=='true'" in c:
        return True
    return False


def xml_escape(s: str) -> str:
    return (
        s.replace("&", "&amp;")
        .replace("<", "&lt;")
        .replace(">", "&gt;")
        .replace('"', "&quot;")
    )


def main() -> int:
    if len(sys.argv) != 6:
        print("usage: discover.py SRC_DIR WORK_DIR EXCLUDED_TSV TFM RID", file=sys.stderr)
        return 2
    src_dir, work_dir, excluded_path, tfm, rid = sys.argv[1:6]
    exclusions = load_exclusions(excluded_path)

    projs = sorted(glob.glob(os.path.join(src_dir, "src/libraries/**/TrimmingTests/*.proj"), recursive=True))
    projects_root = os.path.join(work_dir, "projects")
    os.makedirs(projects_root, exist_ok=True)

    manifest_rows: list[tuple[str, str, str, str]] = []
    skipped_naot = 0
    skipped_platform = 0
    skipped_excluded = 0

    for proj_path in projs:
        proj_dir = os.path.dirname(proj_path)
        rel_lib = os.path.relpath(proj_path, os.path.join(src_dir, "src/libraries"))
        lib = rel_lib.split(os.sep)[0]

        tree = ET.parse(proj_path)
        root = tree.getroot()

        proj_skip_rids = ""
        proj_add_refs: list[str] = []
        for pg in root.findall("PropertyGroup"):
            if condition_excluded(pg.attrib.get("Condition", ""), rid):
                continue
            for ch in pg:
                if ch.tag == "SkipOnTestRuntimes" and ch.text:
                    proj_skip_rids += ";" + ch.text
                elif ch.tag == "AdditionalProjectReferences" and ch.text:
                    proj_add_refs.extend(split_semi(ch.text))

        if rid_skipped(proj_skip_rids, rid):
            skipped_platform += 1
            continue

        # Collect eligible TestConsoleAppSourceFiles in order; handle Update="@(TestConsoleAppSourceFiles)"
        # by applying updates to items collected prior to the Update element.
        items: list[dict] = []
        for ig in root.findall("ItemGroup"):
            ig_cond = ig.attrib.get("Condition", "")
            if condition_excluded(ig_cond, rid):
                for item in ig.findall("TestConsoleAppSourceFiles"):
                    if item.attrib.get("Include"):
                        if "'$(RunNativeAotTestApps)'!='true'" in ig_cond.replace(" ", ""):
                            skipped_naot += 1
                        else:
                            skipped_platform += 1
                continue

            for item in ig.findall("TestConsoleAppSourceFiles"):
                if "Update" in item.attrib:
                    upd_props = split_semi(item.attrib.get("EnabledProperties", ""))
                    upd_dis_props = split_semi(item.attrib.get("DisabledProperties", ""))
                    for ch in item:
                        if ch.tag == "EnabledProperties":
                            upd_props.extend(split_semi(ch.text or ""))
                        elif ch.tag == "DisabledProperties":
                            upd_dis_props.extend(split_semi(ch.text or ""))
                    for existing in items:
                        existing["enabled_props"].extend(upd_props)
                        existing["disabled_props"].extend(upd_dis_props)
                    continue

                inc = item.attrib.get("Include")
                if not inc:
                    continue
                icond = item.attrib.get("Condition", "")
                if condition_excluded(icond, rid):
                    skipped_platform += 1
                    continue

                meta: dict[str, list[str]] = {
                    "enabled_props": [],
                    "disabled_props": [],
                    "enabled_switches": [],
                    "disabled_switches": [],
                    "extra_sources": [],
                    "skip_rids": [],
                    "naot_incompat": [],
                }
                for k, v in item.attrib.items():
                    if k == "EnabledProperties":
                        meta["enabled_props"].extend(split_semi(v))
                    elif k == "DisabledProperties":
                        meta["disabled_props"].extend(split_semi(v))
                    elif k == "EnabledFeatureSwitches":
                        meta["enabled_switches"].extend(split_semi(v))
                    elif k == "DisabledFeatureSwitches":
                        meta["disabled_switches"].extend(split_semi(v))
                    elif k == "AdditionalSourceFiles":
                        meta["extra_sources"].extend(split_semi(v))
                    elif k == "SkipOnTestRuntimes":
                        meta["skip_rids"].extend(split_semi(v))
                    elif k == "NativeAotIncompatible":
                        meta["naot_incompat"].append(v.strip().lower())

                for ch in item:
                    txt = (ch.text or "").strip()
                    if ch.tag == "EnabledProperties":
                        meta["enabled_props"].extend(split_semi(txt))
                    elif ch.tag == "DisabledProperties":
                        meta["disabled_props"].extend(split_semi(txt))
                    elif ch.tag == "EnabledFeatureSwitches":
                        meta["enabled_switches"].extend(split_semi(txt))
                    elif ch.tag == "DisabledFeatureSwitches":
                        meta["disabled_switches"].extend(split_semi(txt))
                    elif ch.tag == "AdditionalSourceFiles":
                        meta["extra_sources"].extend(split_semi(txt))
                    elif ch.tag == "SkipOnTestRuntimes":
                        meta["skip_rids"].extend(split_semi(txt))
                    elif ch.tag == "NativeAotIncompatible":
                        meta["naot_incompat"].append(txt.lower())

                if "true" in meta["naot_incompat"]:
                    skipped_naot += 1
                    continue
                if rid_skipped(";".join(meta["skip_rids"]), rid):
                    skipped_platform += 1
                    continue

                items.append({
                    "include": inc.replace("\\", "/"),
                    "enabled_props": meta["enabled_props"],
                    "disabled_props": meta["disabled_props"],
                    "enabled_switches": meta["enabled_switches"],
                    "disabled_switches": meta["disabled_switches"],
                    "extra_sources": [s.replace("\\", "/") for s in meta["extra_sources"]],
                })

        # Disambiguate duplicate basenames within the same library (e.g. InvariantGlobalizationFalse.cs twice)
        base_counts: dict[str, int] = {}
        for it in items:
            base = os.path.splitext(os.path.basename(it["include"]))[0]
            base_counts[base] = base_counts.get(base, 0) + 1

        seen_base: dict[str, int] = {}
        for it in items:
            base = os.path.splitext(os.path.basename(it["include"]))[0]
            seen_base[base] = seen_base.get(base, 0) + 1
            if base_counts[base] > 1:
                suffix = f"_{seen_base[base]}"
            else:
                suffix = ""
            tid = f"{lib}-{base}{suffix}"

            if tid in exclusions:
                skipped_excluded += 1
                continue

            src_file = os.path.join(proj_dir, it["include"])
            if not os.path.isfile(src_file):
                print(f"warning: missing source file {src_file} for {tid}", file=sys.stderr)
                continue

            out_dir = os.path.join(projects_root, tid)
            if os.path.exists(out_dir):
                shutil.rmtree(out_dir)
            os.makedirs(out_dir, exist_ok=True)

            shutil.copy2(src_file, os.path.join(out_dir, os.path.basename(src_file)))
            for extra in it["extra_sources"]:
                extra_path = os.path.join(proj_dir, extra)
                if os.path.isfile(extra_path):
                    shutil.copy2(extra_path, os.path.join(out_dir, os.path.basename(extra_path)))

            prop_lines: list[str] = []
            for p in it["enabled_props"]:
                prop_lines.append(f"    <{p}>true</{p}>")
            for p in it["disabled_props"]:
                prop_lines.append(f"    <{p}>false</{p}>")

            switch_lines: list[str] = []
            for sw in it["enabled_switches"]:
                switch_lines.append(
                    f'    <RuntimeHostConfigurationOption Include="{xml_escape(sw)}" Value="true" Trim="true" />'
                )
            for sw in it["disabled_switches"]:
                switch_lines.append(
                    f'    <RuntimeHostConfigurationOption Include="{xml_escape(sw)}" Value="false" Trim="true" />'
                )

            pkgs = list(dict.fromkeys(EXTENSION_PACKAGES.get(lib, [])))
            pkg_lines = [
                f'    <PackageReference Include="{xml_escape(pkg)}" Version="{PACKAGE_VERSION}" />'
                for pkg in pkgs
            ]

            bin_name = "project"
            csproj_path = os.path.join(out_dir, f"{bin_name}.csproj")
            csproj = f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>{tfm}</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <PublishAot>true</PublishAot>
    <SuppressTrimAnalysisWarnings>true</SuppressTrimAnalysisWarnings>
    <NoWarn>$(NoWarn);IL2026;IL2057;IL2060;IL2070;IL2072;IL2075;IL2080;IL2090;IL3050;SYSLIB0001;SYSLIB0011;SYSLIB0021;SYSLIB0041;CS0618;CS8600;CS8602;CS8603;CS8604;CS8618;CS8625</NoWarn>
{os.linesep.join(prop_lines)}
  </PropertyGroup>
"""
            if switch_lines:
                csproj += "  <ItemGroup>\n" + "\n".join(switch_lines) + "\n  </ItemGroup>\n"
            if pkg_lines:
                csproj += "  <ItemGroup>\n" + "\n".join(pkg_lines) + "\n  </ItemGroup>\n"
            csproj += "</Project>\n"

            with open(csproj_path, "w", encoding="utf-8") as f:
                f.write(csproj)

            src_rel = os.path.relpath(src_file, src_dir)
            manifest_rows.append((tid, src_rel, csproj_path, bin_name))

    manifest_path = os.path.join(work_dir, "manifest.tsv")
    with open(manifest_path, "w", encoding="utf-8") as f:
        for row in manifest_rows:
            f.write("\t".join(row) + "\n")

    print(
        f"m8-libs-aot-suite: discovered {len(manifest_rows)} NativeAOT library tests "
        f"(excluded={skipped_excluded}, naot_incompat={skipped_naot}, other_platform={skipped_platform})"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
