#!/usr/bin/env python3
"""Generate standalone repro projects for in-scope dotnet/runtime NativeAOT SmokeTests.

Reads SRC_DIR/src/tests/nativeaot/SmokeTests and tools/m8-aot-suite/excluded.tsv, verifies
that every .csproj in SmokeTests is either explicitly excluded or covered in-scope, generates
self-contained net11.0 repro projects under WORK_DIR/repros/<id>/, and writes WORK_DIR/tests.tsv.

    python3 -I tools/m8-aot-suite/discover.py SRC_DIR WORK_DIR EXCLUDED_TSV TFM RID
"""
import os
import re
import shutil
import subprocess
import sys

# Every in-scope SmokeTests .csproj mapped to either one standalone project or split sub-test runners.
# Splitting multi-runner projects (UnitTests, TrimmingBehaviors) prevents one unsupported sub-test
# from masking passing or individually blocked tests in the same directory.
COVERED_CSPROJS = {
    "AttributeTrimming/AttributeTrimming.csproj",
    "DynamicGenerics/DynamicGenerics.csproj",
    "Exceptions/Exceptions.csproj",
    "FrameworkStrings/Baseline.csproj",
    "FrameworkStrings/UseSystemResourceKeys.csproj",
    "PInvoke/PInvoke.csproj",
    "Reflection/Reflection.csproj",
    "Reflection/Reflection_FromUsage.csproj",
    "StackTraceMetadata/StackTraceMetadata.csproj",
    "StackTraceMetadata/StackTraceMetadata_Stripped.csproj",
    "TrimmingBehaviors/TrimmingBehaviors.csproj",
    "UnitTests/UnitTests.csproj",
}

UNIT_TEST_SUBTESTS = [
    ("BasicThreading", ""),
    ("Delegates", ""),
    ("Devirtualization", ""),
    ("Generics", "<NoWarn>$(NoWarn);IL3050;IL3054</NoWarn>"),
    ("Interfaces", ""),
    ("MiscTests", ""),
    ("Ordering", "<AssemblyName>UnitTests</AssemblyName>\n    <IlcOrderFile>order.txt</IlcOrderFile>"),
    ("StackTraces", "<StackTraceLineNumberSupport>true</StackTraceLineNumberSupport>"),
    ("Threading", ""),
]

TRIMMING_SUBTESTS = [
    "Dataflow",
    "DeadCodeElimination",
    "DependencyInjectionPattern",
    "FeatureSwitches",
    "ILLinkDescriptor",
    "UnmanagedCallersOnlyAssociatedSourceType",
]


def read(path):
    with open(path, encoding="utf-8-sig") as f:
        return f.read()


def write(path, content):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        f.write(content)


def load_excluded(path):
    excluded = {}
    for line in read(path).splitlines():
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        proj, cat, reason = line.split("\t", 2)
        excluded[proj] = (cat, reason)
    return excluded


def make_csproj(tfm, props="", items="", assembly_name=None):
    asm_line = f"    <AssemblyName>{assembly_name}</AssemblyName>\n" if assembly_name else ""
    return (
        '<Project Sdk="Microsoft.NET.Sdk">\n'
        "  <PropertyGroup>\n"
        "    <OutputType>Exe</OutputType>\n"
        f"{asm_line}"
        f"    <TargetFramework>{tfm}</TargetFramework>\n"
        "    <PublishAot>true</PublishAot>\n"
        "    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>\n"
        "    <WarningLevel>0</WarningLevel>\n"
        "    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>\n"
        "    <SuppressTrimAnalysisWarnings>true</SuppressTrimAnalysisWarnings>\n"
        "    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n"
        f"{props}"
        "  </PropertyGroup>\n"
        f"{items}"
        "</Project>\n"
    )


def copy_files(src_dir, dst_dir, files):
    os.makedirs(dst_dir, exist_ok=True)
    for rel in files:
        s = os.path.join(src_dir, rel)
        d = os.path.join(dst_dir, rel)
        os.makedirs(os.path.dirname(d), exist_ok=True)
        shutil.copy2(s, d)


def sanitize_single_csproj(src_csproj, tfm):
    """Add TargetFramework/PublishAot/DisableDefaultCompileItems to a copied SmokeTests .csproj."""
    text = read(src_csproj)
    inject = (
        f"    <TargetFramework>{tfm}</TargetFramework>\n"
        "    <PublishAot>true</PublishAot>\n"
        "    <WarningLevel>0</WarningLevel>\n"
        "    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>\n"
        "    <SuppressTrimAnalysisWarnings>true</SuppressTrimAnalysisWarnings>\n"
        "    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n"
    )
    text = re.sub(r"<ProjectReference\b[^>]*/?>", "", text)
    text = re.sub(r"<CMakeProjectReference\b[^>]*/?>", "", text)
    return text.replace("<OutputType>Exe</OutputType>", f"<OutputType>Exe</OutputType>\n{inject}", 1)


def native_lib_name(rid):
    if rid.startswith("win"):
        return "PInvokeNative.dll"
    if rid.startswith("osx"):
        return "libPInvokeNative.dylib"
    return "libPInvokeNative.so"


def build_pinvoke_native(src_cpp, out_dir, rid):
    os.makedirs(out_dir, exist_ok=True)
    lib_path = os.path.join(out_dir, native_lib_name(rid))
    cc = os.environ.get("CXX", "clang++")
    cmd = [cc, "-shared", "-O2", src_cpp, "-o", lib_path]
    if not rid.startswith("win"):
        cmd.insert(2, "-fPIC")
    subprocess.run(cmd, check=True)
    return out_dir


def main():
    src_root, work_dir, excluded_tsv, tfm, rid = sys.argv[1:6]
    smoke = os.path.join(src_root, "src", "tests", "nativeaot", "SmokeTests")
    if not os.path.isdir(smoke):
        raise SystemExit(f"missing SmokeTests directory: {smoke}")

    excluded = load_excluded(excluded_tsv)
    discovered_csprojs = set()
    for dirpath, _, filenames in os.walk(smoke):
        for fn in filenames:
            if fn.endswith(".csproj"):
                discovered_csprojs.add(os.path.relpath(os.path.join(dirpath, fn), smoke).replace("\\", "/"))

    unaccounted = sorted(discovered_csprojs - set(excluded) - COVERED_CSPROJS)
    if unaccounted:
        raise SystemExit(f"unaccounted SmokeTests .csproj files (update discover.py or excluded.tsv): {unaccounted}")

    repros = os.path.join(work_dir, "repros")
    shutil.rmtree(repros, ignore_errors=True)
    os.makedirs(repros, exist_ok=True)

    tests = []  # (id, source_rel, repro_csproj, bin_name, native_dir)

    def add_single(test_id, rel_csproj, extra_props="", copy_all=False):
        rel_dir = os.path.dirname(rel_csproj)
        src_dir = os.path.join(smoke, rel_dir)
        dst_dir = os.path.join(repros, test_id)
        if copy_all:
            shutil.copytree(src_dir, dst_dir, ignore=shutil.ignore_patterns("bin", "obj"))
        else:
            os.makedirs(dst_dir, exist_ok=True)
            for fn in sorted(os.listdir(src_dir)):
                p = os.path.join(src_dir, fn)
                if os.path.isfile(p) and (fn.endswith(".cs") or fn.endswith(".xml") or fn == os.path.basename(rel_csproj)):
                    shutil.copy2(p, os.path.join(dst_dir, fn))
        csproj_dst = os.path.join(dst_dir, os.path.basename(rel_csproj))
        content = sanitize_single_csproj(os.path.join(src_dir, os.path.basename(rel_csproj)), tfm)
        if extra_props:
            content = content.replace("</PropertyGroup>", f"{extra_props}</PropertyGroup>", 1)
        write(csproj_dst, content)
        bin_name = os.path.splitext(os.path.basename(rel_csproj))[0]
        tests.append((test_id, rel_csproj, csproj_dst, bin_name, ""))

    add_single("AttributeTrimming", "AttributeTrimming/AttributeTrimming.csproj")
    add_single("DynamicGenerics", "DynamicGenerics/DynamicGenerics.csproj", copy_all=True)
    add_single("Exceptions", "Exceptions/Exceptions.csproj")
    add_single("FrameworkStrings-Baseline", "FrameworkStrings/Baseline.csproj")
    add_single("FrameworkStrings-UseSystemResourceKeys", "FrameworkStrings/UseSystemResourceKeys.csproj")
    add_single("Reflection", "Reflection/Reflection.csproj")
    add_single("Reflection-FromUsage", "Reflection/Reflection_FromUsage.csproj")
    add_single("StackTraceMetadata", "StackTraceMetadata/StackTraceMetadata.csproj")
    add_single("StackTraceMetadata-Stripped", "StackTraceMetadata/StackTraceMetadata_Stripped.csproj")

    # PInvoke: build native shared library PInvokeNative and run alongside the managed executable.
    pinvoke_dir = os.path.join(repros, "PInvoke")
    copy_files(os.path.join(smoke, "PInvoke"), pinvoke_dir, ["PInvoke.cs", "PInvokeNative.cpp"])
    pinvoke_csproj = os.path.join(pinvoke_dir, "PInvoke.csproj")
    write(pinvoke_csproj, sanitize_single_csproj(os.path.join(smoke, "PInvoke", "PInvoke.csproj"), tfm))
    native_dir = build_pinvoke_native(os.path.join(pinvoke_dir, "PInvokeNative.cpp"), os.path.join(pinvoke_dir, "native"), rid)
    tests.append(("PInvoke", "PInvoke/PInvoke.csproj", pinvoke_csproj, "PInvoke", native_dir))

    # UnitTests sub-tests (each .cs file in UnitTests/ is an independent test suite returning 100).
    ut_src = os.path.join(smoke, "UnitTests")
    for name, extra in UNIT_TEST_SUBTESTS:
        tid = f"UnitTests-{name}"
        dst = os.path.join(repros, tid)
        files = [f"{name}.cs"] + (["order.txt"] if name == "Ordering" else [])
        copy_files(ut_src, dst, files)
        write(os.path.join(dst, "Program.cs"), f"return {name}.Run();\n")
        asm_name = "UnitTests" if name == "Ordering" else tid
        props = f"    {extra}\n" if extra else ""
        items = f'  <ItemGroup>\n    <Compile Include="{name}.cs" />\n    <Compile Include="Program.cs" />\n  </ItemGroup>\n'
        csproj = os.path.join(dst, f"{tid}.csproj")
        write(csproj, make_csproj(tfm, props=props, items=items, assembly_name=asm_name))
        tests.append((tid, f"UnitTests/{name}.cs", csproj, asm_name, ""))

    # TrimmingBehaviors sub-tests.
    tb_src = os.path.join(smoke, "TrimmingBehaviors")
    for name in TRIMMING_SUBTESTS:
        tid = f"TrimmingBehaviors-{name}"
        dst = os.path.join(repros, tid)
        copy_files(tb_src, dst, [f"{name}.cs"])
        write(os.path.join(dst, "Program.cs"), f"return {name}.Run();\n")
        compile_files = [f"{name}.cs", "Program.cs"]
        extra_props = ""
        extra_items = ""
        asm_name = tid

        if name == "UnmanagedCallersOnlyAssociatedSourceType":
            extra_props = "    <IlcExportUnmanagedEntrypoints>true</IlcExportUnmanagedEntrypoints>\n"
        elif name == "DependencyInjectionPattern":
            write(
                os.path.join(dst, "Assert.cs"),
                "using System;\nstatic class Assert {\n"
                "  public static void Equal(int expected, int actual) { if (expected != actual) throw new Exception($\"{expected} != {actual}\"); }\n"
                "}\n",
            )
            compile_files.append("Assert.cs")
        elif name == "FeatureSwitches":
            asm_name = "TrimmingBehaviors"
            copy_files(
                tb_src,
                dst,
                [
                    "ILLink.Substitutions.xml",
                    "NonEmbedded.ILLink.Substitutions1.xml",
                    "NonEmbedded.ILLink.Substitutions2.xml",
                    "Dataflow.cs",
                    "DeadCodeElimination.cs",
                ],
            )
            extra_items = (
                "  <ItemGroup>\n"
                '    <EmbeddedResource Include="ILLink.Substitutions.xml"><LogicalName>ILLink.Substitutions.xml</LogicalName></EmbeddedResource>\n'
                '    <EmbeddedResource Include="Dataflow.cs"><LogicalName>RemovedResource1</LogicalName></EmbeddedResource>\n'
                '    <EmbeddedResource Include="DeadCodeElimination.cs"><LogicalName>RemovedResource2</LogicalName></EmbeddedResource>\n'
                '    <EmbeddedResource Include="FeatureSwitches.cs"><LogicalName>RemovedResource3</LogicalName></EmbeddedResource>\n'
                '    <EmbeddedResource Include="Program.cs"><LogicalName>KeptResource</LogicalName></EmbeddedResource>\n'
                "  </ItemGroup>\n"
                "  <ItemGroup>\n"
                '    <IlcArg Include="--substitution:$(MSBuildThisFileDirectory)NonEmbedded.ILLink.Substitutions1.xml" />\n'
                '    <IlcArg Include="--substitution:$(MSBuildThisFileDirectory)NonEmbedded.ILLink.Substitutions2.xml" />\n'
                "  </ItemGroup>\n"
            )
        elif name == "ILLinkDescriptor":
            asm_name = "TrimmingBehaviors"
            copy_files(
                tb_src,
                dst,
                ["ILLink.Descriptors.xml", "NonEmbedded.ILLink.Descriptor.xml"],
            )
            copy_files(tb_src, os.path.join(dst, "Library"), ["Library.cs"])
            copy_files(tb_src, os.path.join(dst, "ShimLibrary"), ["ShimLibrary.cs"])
            write(
                os.path.join(dst, "Library", "Library.csproj"),
                '<Project Sdk="Microsoft.NET.Sdk">\n'
                "  <PropertyGroup>\n"
                "    <OutputType>Library</OutputType>\n"
                f"    <TargetFramework>{tfm}</TargetFramework>\n"
                "    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n"
                "  </PropertyGroup>\n"
                '  <ItemGroup><Compile Include="Library.cs" /></ItemGroup>\n'
                "</Project>\n",
            )
            write(
                os.path.join(dst, "ShimLibrary", "ShimLibrary.csproj"),
                '<Project Sdk="Microsoft.NET.Sdk">\n'
                "  <PropertyGroup>\n"
                "    <OutputType>Library</OutputType>\n"
                f"    <TargetFramework>{tfm}</TargetFramework>\n"
                "    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n"
                "  </PropertyGroup>\n"
                '  <ItemGroup><Compile Include="ShimLibrary.cs" /></ItemGroup>\n'
                '  <ItemGroup><ProjectReference Include="../Library/Library.csproj" GlobalPropertiesToRemove="PublishAot" /></ItemGroup>\n'
                "</Project>\n",
            )
            extra_items = (
                '  <ItemGroup><ProjectReference Include="ShimLibrary/ShimLibrary.csproj" GlobalPropertiesToRemove="PublishAot" /></ItemGroup>\n'
                "  <ItemGroup>\n"
                '    <EmbeddedResource Include="ILLink.Descriptors.xml"><LogicalName>ILLink.Descriptors.xml</LogicalName></EmbeddedResource>\n'
                '    <TrimmerRootDescriptor Include="NonEmbedded.ILLink.Descriptor.xml" />\n'
                "  </ItemGroup>\n"
            )

        compiles = "\n".join(f'    <Compile Include="{c}" />' for c in compile_files)
        items = f"  <ItemGroup>\n{compiles}\n  </ItemGroup>\n{extra_items}"
        csproj = os.path.join(dst, f"{tid}.csproj")
        write(csproj, make_csproj(tfm, props=extra_props, items=items, assembly_name=asm_name))
        tests.append((tid, f"TrimmingBehaviors/{name}.cs", csproj, asm_name, ""))

    out_tsv = os.path.join(work_dir, "tests.tsv")
    with open(out_tsv, "w", encoding="utf-8") as f:
        f.write("# id\tsource\tcsproj\tbin_name\tnative_dir\n")
        for row in tests:
            f.write("\t".join(row) + "\n")

    print(f"discovered {len(tests)} in-scope SmokeTests ({len(excluded)} excluded .csproj entries)")


if __name__ == "__main__":
    main()
