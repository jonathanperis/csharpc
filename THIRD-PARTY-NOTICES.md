# Third-party notices

csharpc includes source code derived from the following projects. Their license terms apply to
those parts of csharpc.

## .NET Runtime (dotnet/runtime)

- **What:** runtime contracts, interop declarations, and ported library code in `src/Csharpc/corelib/` and
  `src/runtime/globalization/`. Following [ADR 0023](docs/adr/0023-framework-il-first.md), most of the BCL
  (collections, LINQ, `StringBuilder`, `System.Globalization`, `System.Number`, `Rune`, `Regex`, JSON, IO,
  networking, TLS/crypto) is compiled directly from the installed .NET 11 framework's IL rather than copied
  into this repository; the files that remain in `src/Csharpc/corelib/` with upstream attribution are:
  - **Globalization & native shim:** `src/Csharpc/corelib/Globalization/` (`CalendarContract.cs`,
    `CultureStrings.cs`, `GlobalizationHelpers.cs`, `GlobalizationMode.cs`, `GlobalizationSupport.cs`,
    `Interop.Globalization.cs`, `Normalization.cs`, and `SR.cs` holding resource strings from
    `System.Private.CoreLib/src/Resources/Strings.resx`) and `src/runtime/globalization/` (the native shim
    `src/native/libs/System.Globalization.Native`, with `pal_compiler.h` from `src/native/libs/Common`).
  - **Crypto, networking & OS interop contracts:** `src/Csharpc/corelib/Crypto/` (`CryptoNative*.cs`,
    `SymmetricCrypto.cs`, `Rsa.cs`, `RandomNumberGenerator.cs`, `KeySizeHelpers.cs`, `HashAlgorithmName.cs`,
    plus `Cryptography.cs`), `src/Csharpc/corelib/Net/` (`SystemNative.Net.cs`,
    `SystemNative.NetworkInformation.cs`, `NetSecurityNative.cs`, `Tls.cs`), and `src/Csharpc/corelib/IO/`
    (`SystemNative.cs`, `SystemNative.Process.cs`, `FileSystemWatcher*.cs`, `MemoryMappedFiles.cs`,
    `SpecialFolders.cs`, `ConsoleColors.cs`).
  - **CoreLib contracts & small types:** `src/Csharpc/corelib/Tasks/` (`ConcurrentExclusiveSchedulerPair.cs`,
    `ParallelState.cs`, `PeriodicTimer.cs`, `TaskFactoryOps.cs`, `TaskScheduling.cs`, `ValueTaskOfT.cs`),
    `src/Csharpc/corelib/Reflection/` (`Assembly.cs`, `AssemblyName.cs`, `AttributeLookup.cs`,
    `CompilerAttributes.cs`, `Members.cs`, `NullabilityInfoContext.cs`, `RuntimeReflectionExtensions.cs`),
    `src/Csharpc/corelib/Text/Utf8Parser.Date.cs`, `Utf8Parser.cs`, `ArraySegment.cs`, `Buffers/MemoryManager.cs`,
    `DateOnlyTimeOnly.cs`, `DateTimeOffset.cs`, `DateTimeOps.cs`, `SafeHandles.cs`, `Lazy.cs`, `MemoryMarshal.cs`,
    `ResourceReader.cs`, `Serialization/SerializationInfo.cs`, `StreamingContext.cs`, `UpstreamSupport.cs`,
    `UpstreamTracing.cs`, `WeakReferences.cs`, and related small runtime-contract helpers.
  Each ported or derived file keeps the upstream license header.
- **Source:** <https://github.com/dotnet/runtime>, release/11.0 (originally imported at commit
  `bc123d0bd173a538addc07e0f8fa38a90f0925c1` and subsequent release/11.0 updates).
- **License:** MIT

```
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## TechEmpower Framework Benchmarks (TechEmpower/FrameworkBenchmarks)

- **What:** `benchmarks/techempower/app/` is TechEmpower's ASP.NET Core [Platform] entry,
  `frameworks/CSharp/aspnetcore/src/Platform` with `appsettings.postgresql.json`, copied for M7's harness
  (net11.0 instead of net10.0, a cleared package source mapping in `NuGet.Config`). Its files keep their
  upstream headers (.NET Foundation, Apache License 2.0). The harness (`benchmarks/techempower/harness.py`)
  runs TechEmpower's toolset (test-type verification, PostgreSQL image, wrk pipeline script) from a
  checkout of the same commit; it is not copied into this repository. None of it is part of the compiler
  or the release bundles.
- **Source:** <https://github.com/TechEmpower/FrameworkBenchmarks>, commit
  `57d92fbec6f8fd7431bc77326dd0484e60c96e20`.
- **License:** BSD 3-Clause (the repository); Apache License 2.0 (the entry's sources, .NET Foundation).

## ICU (International Components for Unicode)

- **What:** csharpc does not include ICU. Programs load the ICU libraries installed on the machine at run
  time (`libicuuc`/`libicui18n` on Linux, `libicucore` on macOS, `icu.dll` on Windows), as .NET does; the
  declarations the shim compiles against (`src/runtime/globalization/pal_icushim_internal_android.h`) come
  from dotnet/runtime (MIT, above), which extracted them from the ICU headers.
- **Source:** <https://icu.unicode.org>
- **License:** Unicode License v3 (ICU), not redistributed by csharpc.

## Redistributed in release bundles

The release archives and `dotnet tool` packages (`tools/pack-release.sh`) also ship binaries of the
following projects. Their full license texts are in [`licenses/`](licenses/) and in the `licenses/`
directory of every bundle.

- **LLVM** — `lib/libLLVM*` (the LLVM 18.1 C API library). Apache License v2.0 with LLVM Exceptions;
  `licenses/LLVM-LICENSE.TXT` (llvm-project `llvmorg-18.1.8`, `llvm/LICENSE.TXT`).
- **.NET reference assemblies** — `ref/net11.0/` (Microsoft.NETCore.App.Ref). MIT;
  `licenses/dotnet-runtime-LICENSE.TXT` and `licenses/dotnet-runtime-THIRD-PARTY-NOTICES.TXT`.
- **Roslyn** (Microsoft.CodeAnalysis) — compiled into the csharpc binary. MIT;
  `licenses/roslyn-LICENSE.TXT`.
