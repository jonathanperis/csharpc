#!/usr/bin/env python3
"""Generate standalone repro projects for in-scope dotnet/runtime src/tests/nativeaot suites.

Reads SRC_DIR/src/tests/nativeaot and tools/m8-aot-suite/excluded.tsv, verifies
that every .csproj in src/tests/nativeaot is either explicitly excluded or covered in-scope,
generates self-contained net11.0 repro projects under WORK_DIR/repros/<id>/, and writes WORK_DIR/tests.tsv.

    python3 -I tools/m8-aot-suite/discover.py SRC_DIR WORK_DIR EXCLUDED_TSV TFM RID
"""
import os
import re
import shutil
import subprocess
import sys

# Every in-scope nativeaot .csproj mapped to either one standalone project or split sub-test runners.
# Splitting multi-runner projects (UnitTests, TrimmingBehaviors) prevents one unsupported sub-test
# from masking passing or individually blocked tests in the same directory.
COVERED_CSPROJS = {
    "SmokeTests/AttributeTrimming/AttributeTrimming.csproj",
    "SmokeTests/DynamicGenerics/DynamicGenerics.csproj",
    "SmokeTests/Exceptions/Exceptions.csproj",
    "SmokeTests/FrameworkStrings/Baseline.csproj",
    "SmokeTests/FrameworkStrings/UseSystemResourceKeys.csproj",
    "SmokeTests/PInvoke/PInvoke.csproj",
    "SmokeTests/Reflection/Reflection.csproj",
    "SmokeTests/Reflection/Reflection_FromUsage.csproj",
    "SmokeTests/SharedLibrary/SharedLibrary.csproj",
    "SmokeTests/StackTraceMetadata/StackTraceMetadata.csproj",
    "SmokeTests/StackTraceMetadata/StackTraceMetadata_Stripped.csproj",
    "SmokeTests/TrimmingBehaviors/TrimmingBehaviors.csproj",
    "SmokeTests/UnitTests/UnitTests.csproj",
    "Regressions/Runtime112629/Runtime112629.csproj",
    "GenerateUnmanagedEntryPoints/GenerateUnmanagedEntryPoints.csproj",
    "CustomMain/CustomMain.csproj",
    "CustomMainWithStubExe/CustomMainWithStubExe.csproj",
    "StartupHook/StartupHook.csproj",
    "AggregateExecutableLibrary/AggregateLibrary.csproj",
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

XUNIT_SHIM_CS = """\
namespace Xunit
{
    public static class Assert
    {
        public static void True(bool cond)
        {
            if (!cond) throw new System.Exception("Assert.True failed");
        }

        public static void False(bool cond)
        {
            if (cond) throw new System.Exception("Assert.False failed");
        }

        public static void Equal<T>(T expected, T actual)
        {
            if (!System.Collections.Generic.EqualityComparer<T>.Default.Equals(expected, actual))
                throw new System.Exception($"Assert.Equal failed: expected={expected}, actual={actual}");
        }

        public static void NotEqual<T>(T notExpected, T actual)
        {
            if (System.Collections.Generic.EqualityComparer<T>.Default.Equals(notExpected, actual))
                throw new System.Exception($"Assert.NotEqual failed: {actual}");
        }
    }

    [System.AttributeUsage(System.AttributeTargets.Method)]
    public sealed class FactAttribute : System.Attribute { }
}
"""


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


def sanitize_single_csproj(src_csproj, tfm, strip_project_refs=True, extra_props=""):
    """Add TargetFramework/PublishAot/EnableDefaultCompileItems to a copied nativeaot .csproj."""
    text = read(src_csproj)
    inject = (
        f"    <TargetFramework>{tfm}</TargetFramework>\n"
        "    <PublishAot>true</PublishAot>\n"
        "    <WarningLevel>0</WarningLevel>\n"
        "    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>\n"
        "    <SuppressTrimAnalysisWarnings>true</SuppressTrimAnalysisWarnings>\n"
        "    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n"
        f"{extra_props}"
    )
    if strip_project_refs:
        text = re.sub(r"<ProjectReference\b[^>]*/?>", "", text)
    text = re.sub(r"<CMakeProjectReference\b[^>]*/?>", "", text)
    if "<OutputType>" in text:
        return re.sub(r"(<OutputType>[^<]*</OutputType>)", rf"\1\n{inject.rstrip()}", text, count=1)
    return text.replace("<PropertyGroup>", f"<PropertyGroup>\n{inject}", 1)


def sanitize_lib_csproj(src_csproj, tfm):
    text = read(src_csproj)
    inject = (
        f"    <TargetFramework>{tfm}</TargetFramework>\n"
        "    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>\n"
        "    <WarningLevel>0</WarningLevel>\n"
        "    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>\n"
        "    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n"
    )
    return text.replace("<PropertyGroup>", f"<PropertyGroup>\n{inject}", 1)


def native_lib_name(rid):
    if rid.startswith("win"):
        return "PInvokeNative.dll"
    if rid.startswith("osx"):
        return "libPInvokeNative.dylib"
    return "libPInvokeNative.so"


def exe_name(base, rid):
    return f"{base}.exe" if rid.startswith("win") else base


def build_pinvoke_native(src_cpp, out_dir, rid):
    os.makedirs(out_dir, exist_ok=True)
    lib_path = os.path.join(out_dir, native_lib_name(rid))
    cc = os.environ.get("CXX", "clang++")
    cmd = [cc, "-shared", "-O2", src_cpp, "-o", lib_path]
    if not rid.startswith("win"):
        cmd.insert(2, "-fPIC")
    subprocess.run(cmd, check=True)
    return out_dir


def build_cpp_driver(src_cpp, out_dir, driver_base, rid):
    os.makedirs(out_dir, exist_ok=True)
    drv_path = os.path.join(out_dir, exe_name(driver_base, rid))
    cc = os.environ.get("CXX", "clang++")
    cmd = [cc, "-O2", src_cpp, "-o", drv_path]
    if rid.startswith("win"):
        cmd.insert(2, "-DTARGET_WINDOWS")
    else:
        cmd.append("-ldl")
    subprocess.run(cmd, check=True)
    return out_dir


def build_static_cpp_lib(src_cpp, out_dir, base, rid):
    os.makedirs(out_dir, exist_ok=True)
    obj = os.path.join(out_dir, f"{base}.o")
    cc = os.environ.get("CXX", "clang++")
    compile_cmd = [cc, "-c", "-O2", src_cpp, "-o", obj]
    if not rid.startswith("win"):
        compile_cmd.insert(2, "-fPIC")
    subprocess.run(compile_cmd, check=True)
    if rid.startswith("win"):
        lib_path = os.path.join(out_dir, f"{base}.lib")
        ar = os.environ.get("AR", "llvm-ar")
    else:
        lib_path = os.path.join(out_dir, f"lib{base}.a")
        ar = os.environ.get("AR", "ar")
    subprocess.run([ar, "rcs", lib_path, obj], check=True)
    return lib_path


def main():
    src_root, work_dir, excluded_tsv, tfm, rid = sys.argv[1:6]
    nativeaot_root = os.path.join(src_root, "src", "tests", "nativeaot")
    smoke = os.path.join(nativeaot_root, "SmokeTests")
    if not os.path.isdir(smoke):
        raise SystemExit(f"missing SmokeTests directory: {smoke}")

    excluded = load_excluded(excluded_tsv)
    discovered_csprojs = set()
    for dirpath, _, filenames in os.walk(nativeaot_root):
        for fn in filenames:
            if fn.endswith(".csproj"):
                discovered_csprojs.add(os.path.relpath(os.path.join(dirpath, fn), nativeaot_root).replace("\\", "/"))

    unaccounted = sorted(discovered_csprojs - set(excluded) - COVERED_CSPROJS)
    if unaccounted:
        raise SystemExit(f"unaccounted nativeaot .csproj files (update discover.py or excluded.tsv): {unaccounted}")

    repros = os.path.join(work_dir, "repros")
    shutil.rmtree(repros, ignore_errors=True)
    os.makedirs(repros, exist_ok=True)

    tests = []  # (id, source_rel, repro_csproj, bin_name, native_dir, run_env)

    def add_single(test_id, rel_csproj, extra_props="", copy_all=False, run_env=""):
        rel_dir = os.path.dirname(rel_csproj)
        src_dir = os.path.join(nativeaot_root, rel_dir)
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
        content = sanitize_single_csproj(os.path.join(src_dir, os.path.basename(rel_csproj)), tfm, extra_props=extra_props)
        write(csproj_dst, content)
        bin_name = os.path.splitext(os.path.basename(rel_csproj))[0]
        tests.append((test_id, rel_csproj, csproj_dst, bin_name, "", run_env))

    add_single("AttributeTrimming", "SmokeTests/AttributeTrimming/AttributeTrimming.csproj")
    add_single("DynamicGenerics", "SmokeTests/DynamicGenerics/DynamicGenerics.csproj", copy_all=True)
    add_single("Exceptions", "SmokeTests/Exceptions/Exceptions.csproj")
    add_single("FrameworkStrings-Baseline", "SmokeTests/FrameworkStrings/Baseline.csproj")
    add_single("FrameworkStrings-UseSystemResourceKeys", "SmokeTests/FrameworkStrings/UseSystemResourceKeys.csproj")
    add_single("Reflection", "SmokeTests/Reflection/Reflection.csproj")
    add_single("Reflection-FromUsage", "SmokeTests/Reflection/Reflection_FromUsage.csproj")
    add_single("StackTraceMetadata", "SmokeTests/StackTraceMetadata/StackTraceMetadata.csproj")
    add_single("StackTraceMetadata-Stripped", "SmokeTests/StackTraceMetadata/StackTraceMetadata_Stripped.csproj")

    # PInvoke: build native shared library PInvokeNative and run alongside the managed executable.
    pinvoke_dir = os.path.join(repros, "PInvoke")
    copy_files(os.path.join(smoke, "PInvoke"), pinvoke_dir, ["PInvoke.cs", "PInvokeNative.cpp"])
    pinvoke_csproj = os.path.join(pinvoke_dir, "PInvoke.csproj")
    write(pinvoke_csproj, sanitize_single_csproj(os.path.join(smoke, "PInvoke", "PInvoke.csproj"), tfm))
    native_dir = build_pinvoke_native(os.path.join(pinvoke_dir, "PInvokeNative.cpp"), os.path.join(pinvoke_dir, "native"), rid)
    tests.append(("PInvoke", "SmokeTests/PInvoke/PInvoke.csproj", pinvoke_csproj, "PInvoke", native_dir, ""))

    # SharedLibrary: publish shared lib without lib prefix + compile unmanaged C++ driver.
    shlib_dir = os.path.join(repros, "SharedLibrary")
    copy_files(os.path.join(smoke, "SharedLibrary"), shlib_dir, ["SharedLibrary.cs", "SharedLibrary.cpp"])
    shlib_csproj = os.path.join(shlib_dir, "SharedLibrary.csproj")
    write(shlib_csproj, sanitize_single_csproj(os.path.join(smoke, "SharedLibrary", "SharedLibrary.csproj"), tfm))
    shlib_native = build_cpp_driver(os.path.join(shlib_dir, "SharedLibrary.cpp"), os.path.join(shlib_dir, "native"), "SharedLibrary", rid)
    tests.append(("SharedLibrary", "SmokeTests/SharedLibrary/SharedLibrary.csproj", shlib_csproj, "SharedLibrary", shlib_native, ""))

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
        tests.append((tid, f"SmokeTests/UnitTests/{name}.cs", csproj, asm_name, "", ""))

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
        tests.append((tid, f"SmokeTests/TrimmingBehaviors/{name}.cs", csproj, asm_name, "", ""))

    # Regressions/Runtime112629: extern aliases to A.B and A_B defining identically named types.
    rt_src = os.path.join(nativeaot_root, "Regressions", "Runtime112629")
    rt_dst = os.path.join(repros, "Runtime112629")
    shutil.copytree(rt_src, rt_dst, ignore=shutil.ignore_patterns("bin", "obj"))
    write(os.path.join(rt_dst, "XunitShim.cs"), XUNIT_SHIM_CS)
    for sub in ("AssemblyWithDot/AssemblyWithDot.csproj", "AssemblyWithUnderscore/AssemblyWithUnderscore.csproj"):
        write(os.path.join(rt_dst, sub), sanitize_lib_csproj(os.path.join(rt_src, sub), tfm))
    rt_text = sanitize_single_csproj(os.path.join(rt_src, "Runtime112629.csproj"), tfm, strip_project_refs=False)
    rt_text = rt_text.replace('<Compile Include="Runtime112629.cs" />', '<Compile Include="Runtime112629.cs" />\n    <Compile Include="XunitShim.cs" />')
    rt_text = rt_text.replace('<ProjectReference ', '<ProjectReference GlobalPropertiesToRemove="PublishAot" ')
    rt_csproj = os.path.join(rt_dst, "Runtime112629.csproj")
    write(rt_csproj, rt_text)
    tests.append(("Runtime112629", "Regressions/Runtime112629/Runtime112629.csproj", rt_csproj, "Runtime112629", "", ""))

    # GenerateUnmanagedEntryPoints: IlcExportUnmanagedEntrypoints + UnmanagedEntryPointsAssembly.
    gue_src = os.path.join(nativeaot_root, "GenerateUnmanagedEntryPoints")
    gue_dst = os.path.join(repros, "GenerateUnmanagedEntryPoints")
    shutil.copytree(gue_src, gue_dst, ignore=shutil.ignore_patterns("bin", "obj"))
    write(
        os.path.join(gue_dst, "XunitShim.cs"),
        XUNIT_SHIM_CS
        + "\nclass Runner\n{\n    static int Main()\n    {\n"
        + "        using var t = new GenerateUnmanagedEntryPoints.Tests();\n"
        + "        t.ExportFromMainAssembly_IsExported();\n"
        + "        t.ExportFromUnmanagedEntryPointsAssembly_IsExported();\n"
        + "        t.ExportFromOtherAssembly_IsNotExported();\n"
        + "        return 100;\n    }\n}\n",
    )
    for sub in ("ReferencedAssembly1/ReferencedAssembly1.csproj", "ReferencedAssembly2/ReferencedAssembly2.csproj"):
        write(os.path.join(gue_dst, sub), sanitize_lib_csproj(os.path.join(gue_src, sub), tfm))
    gue_text = sanitize_single_csproj(os.path.join(gue_src, "GenerateUnmanagedEntryPoints.csproj"), tfm, strip_project_refs=False)
    gue_text = gue_text.replace('<Compile Include="GenerateUnmanagedEntryPoints.cs" />', '<Compile Include="GenerateUnmanagedEntryPoints.cs" />\n    <Compile Include="XunitShim.cs" />')
    gue_text = gue_text.replace("<ProjectReference ", '<ProjectReference GlobalPropertiesToRemove="PublishAot" ')
    gue_csproj = os.path.join(gue_dst, "GenerateUnmanagedEntryPoints.csproj")
    write(gue_csproj, gue_text)
    tests.append(("GenerateUnmanagedEntryPoints", "GenerateUnmanagedEntryPoints/GenerateUnmanagedEntryPoints.csproj", gue_csproj, "GenerateUnmanagedEntryPoints", "", ""))

    # CustomMain: C++ main statically linked calling IncrementExitCode and __managed__Main.
    cm_src = os.path.join(nativeaot_root, "CustomMain")
    cm_dst = os.path.join(repros, "CustomMain")
    copy_files(cm_src, cm_dst, ["CustomMain.cs", "CustomMainNative.cpp"])
    cm_lib = build_static_cpp_lib(os.path.join(cm_dst, "CustomMainNative.cpp"), cm_dst, "CustomMainNative", rid)
    cm_text = sanitize_single_csproj(os.path.join(cm_src, "CustomMain.csproj"), tfm)
    cm_text = cm_text.replace("$(OutputPath)$(StaticLibraryPrefix)CustomMainNative$(LibFileExt)", f"$(MSBuildThisFileDirectory){os.path.basename(cm_lib)}")
    cm_csproj = os.path.join(cm_dst, "CustomMain.csproj")
    write(cm_csproj, cm_text)
    tests.append(("CustomMain", "CustomMain/CustomMain.csproj", cm_csproj, "CustomMain", "", ""))

    # CustomMainWithStubExe: shared lib with CustomNativeMain + C++ stub exe dlopen driver.
    cms_src = os.path.join(nativeaot_root, "CustomMainWithStubExe")
    cms_dst = os.path.join(repros, "CustomMainWithStubExe")
    copy_files(cms_src, cms_dst, ["CustomMainWithStubExe.cs", "CustomMainWithStubExeNative.cpp"])
    cms_native = build_cpp_driver(os.path.join(cms_dst, "CustomMainWithStubExeNative.cpp"), os.path.join(cms_dst, "native"), "CustomMainWithStubExe", rid)
    cms_csproj = os.path.join(cms_dst, "CustomMainWithStubExe.csproj")
    write(cms_csproj, sanitize_single_csproj(os.path.join(cms_src, "CustomMainWithStubExe.csproj"), tfm))
    tests.append(("CustomMainWithStubExe", "CustomMainWithStubExe/CustomMainWithStubExe.csproj", cms_csproj, "CustomMainWithStubExe", cms_native, ""))

    # StartupHook: StartupHookSupport=true + DOTNET_STARTUP_HOOKS=StartupHook.
    add_single("StartupHook", "StartupHook/StartupHook.csproj", run_env="DOTNET_STARTUP_HOOKS=StartupHook")

    # AggregateExecutableLibrary: IncludeInAggregateExecutable shim executables (HelloExe, ValidatorExe).
    agg_src = os.path.join(nativeaot_root, "AggregateExecutableLibrary")
    agg_dst = os.path.join(repros, "AggregateExecutableLibrary")
    shutil.copytree(agg_src, agg_dst, ignore=shutil.ignore_patterns("bin", "obj"))
    # Resolve Win32Resources.cs (shared with SmokeTests/Win32Resources) self-contained inside HelloExe/.
    copy_files(os.path.join(smoke, "Win32Resources"), os.path.join(agg_dst, "HelloExe"), ["Win32Resources.cs", "test.res"])
    hello_text = sanitize_lib_csproj(os.path.join(agg_src, "HelloExe", "HelloExe.csproj"), tfm)
    hello_text = hello_text.replace(r'..\..\SmokeTests\Win32Resources\Win32Resources.cs', 'Win32Resources.cs')
    hello_text = hello_text.replace(r'..\..\SmokeTests\Win32Resources\test.res', 'test.res')
    write(os.path.join(agg_dst, "HelloExe", "HelloExe.csproj"), hello_text)
    val_text = sanitize_lib_csproj(os.path.join(agg_src, "ValidatorExe", "ValidatorExe.csproj"), tfm)
    write(os.path.join(agg_dst, "ValidatorExe", "ValidatorExe.csproj"), val_text)
    agg_text = sanitize_single_csproj(os.path.join(agg_src, "AggregateLibrary.csproj"), tfm, strip_project_refs=False)
    agg_text = re.sub(r"\s*<Target Name=\"WriteHelixExtraExecutablesList\"[\s\S]*?</Target>", "", agg_text)
    agg_text = agg_text.replace("<ProjectReference ", '<ProjectReference GlobalPropertiesToRemove="PublishAot" ')
    agg_csproj = os.path.join(agg_dst, "AggregateLibrary.csproj")
    write(agg_csproj, agg_text)
    tests.append(("AggregateExecutableLibrary", "AggregateExecutableLibrary/AggregateLibrary.csproj", agg_csproj, "ValidatorExe", "", ""))

    out_tsv = os.path.join(work_dir, "tests.tsv")
    with open(out_tsv, "w", encoding="utf-8") as f:
        f.write("# id\tsource\tcsproj\tbin_name\tnative_dir\trun_env\n")
        for row in tests:
            f.write("\t".join(col if col else "-" for col in row) + "\n")

    print(f"discovered {len(tests)} in-scope NativeAOT tests ({len(excluded)} excluded .csproj entries)")


if __name__ == "__main__":
    main()
