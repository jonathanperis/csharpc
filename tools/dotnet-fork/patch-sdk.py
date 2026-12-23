#!/usr/bin/env python3
"""Patch a copied .NET 11 SDK directory to route PublishAot=true to csharpc
and strip Microsoft.DotNet.ILCompiler / NativeAOT pack references.
"""

from __future__ import annotations

import pathlib
import sys


SDK_MARKER = "<!-- csharpc:PublishAot -->"
FW_DISABLE_MARKER = "<!-- csharpc:disable-ilcompiler-packs -->"
FW_STRIP_MARKER = "<!-- csharpc:strip-ilcompiler-outputs -->"


def patch_sdk_targets(sdk_targets_dir: pathlib.Path) -> None:
    common_targets = sdk_targets_dir / "Csharpc.Common.targets"
    if not common_targets.is_file():
        raise FileNotFoundError(f"missing {common_targets}; copy Csharpc.Common.targets before patching")
    native_targets = sdk_targets_dir / "Csharpc.NativeAot.targets"
    if not native_targets.is_file():
        raise FileNotFoundError(f"missing {native_targets}; copy Csharpc.NativeAot.targets before patching")

    path = sdk_targets_dir / "Microsoft.NET.Sdk.targets"
    text = path.read_text(encoding="utf-8")
    if SDK_MARKER not in text:
        old = '<Import Project="$(ILCompilerTargetsPath)" Condition="\'$(ILCompilerTargetsPath)\' != \'\' and \'$(PublishAot)\' == \'true\'"/>'
        if old not in text:
            raise RuntimeError(f"expected ILCompilerTargetsPath import not found in {path}")
        new = (
            f"{SDK_MARKER}\n"
            '  <Import Project="$(MSBuildThisFileDirectory)Csharpc.NativeAot.targets" Condition="\'$(PublishAot)\' == \'true\'"/>'
        )
        text = text.replace(old, new, 1)
        path.write_text(text, encoding="utf-8")


def patch_framework_resolution_targets(sdk_targets_dir: pathlib.Path) -> None:
    path = sdk_targets_dir / "Microsoft.NET.Sdk.FrameworkReferenceResolution.targets"
    text = path.read_text(encoding="utf-8")

    if FW_DISABLE_MARKER not in text:
        anchor = "    <ProcessFrameworkReferences FrameworkReferences=\"@(FrameworkReference)\""
        if anchor not in text:
            raise RuntimeError(f"expected ProcessFrameworkReferences invocation not found in {path}")
        inject_before = (
            f"    {FW_DISABLE_MARKER}\n"
            '    <PropertyGroup Condition="\'$(PublishAot)\' == \'true\'">\n'
            "      <PublishAotUsingRuntimePack>false</PublishAotUsingRuntimePack>\n"
            "    </PropertyGroup>\n"
            '    <ItemGroup Condition="\'$(PublishAot)\' == \'true\'">\n'
            '      <FrameworkReference Update="Microsoft.NETCore.App" Condition="\'%(FrameworkReference.RuntimePackLabels)\' == \'NativeAOT\'" RuntimePackLabels="" />\n'
            "    </ItemGroup>\n\n"
        )
        text = text.replace(anchor, inject_before + anchor, 1)

    if FW_STRIP_MARKER not in text:
        close_anchor = "    </ProcessFrameworkReferences>"
        if close_anchor not in text:
            raise RuntimeError(f"expected closing </ProcessFrameworkReferences> tag not found in {path}")
        inject_after = (
            f"{close_anchor}\n\n"
            f"    {FW_STRIP_MARKER}\n"
            '    <ItemGroup Condition="\'$(PublishAot)\' == \'true\'">\n'
            '      <_PackageToDownload Remove="@(_PackageToDownload)" Condition="$([System.String]::Copy(\'%(Identity)\').ToLowerInvariant().Contains(\'ilcompiler\')) Or $([System.String]::Copy(\'%(Identity)\').ToLowerInvariant().Contains(\'runtime.nativeaot\'))" />\n'
            '      <_ImplicitPackageReference Remove="@(_ImplicitPackageReference)" Condition="$([System.String]::Copy(\'%(Identity)\').ToLowerInvariant().Contains(\'ilcompiler\')) Or $([System.String]::Copy(\'%(Identity)\').ToLowerInvariant().Contains(\'runtime.nativeaot\'))" />\n'
            '      <HostILCompilerPack Remove="@(HostILCompilerPack)" />\n'
            '      <TargetILCompilerPack Remove="@(TargetILCompilerPack)" />\n'
            "    </ItemGroup>"
        )
        text = text.replace(close_anchor, inject_after, 1)

    path.write_text(text, encoding="utf-8")


def main() -> int:
    if len(sys.argv) != 2:
        print("usage: patch-sdk.py <sdk-version-dir>", file=sys.stderr)
        return 2
    sdk_version_dir = pathlib.Path(sys.argv[1]).resolve()
    sdk_targets_dir = sdk_version_dir / "Sdks" / "Microsoft.NET.Sdk" / "targets"
    if not sdk_targets_dir.is_dir():
        raise FileNotFoundError(f"missing {sdk_targets_dir}")
    patch_sdk_targets(sdk_targets_dir)
    patch_framework_resolution_targets(sdk_targets_dir)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
