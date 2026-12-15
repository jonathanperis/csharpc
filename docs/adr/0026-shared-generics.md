# ADR 0026 — Shared generics for reference types

- **Status:** Implemented and default-ON (2026-12-10, PR `#664`, `--no-shared-generics` opt-out; `#314`,
  `#422`, `#613` closed)
- **TL;DR:** Generic types and methods over reference-type arguments compile once per canonical `__Canon0..7`
  shape with constant compile-time dictionaries, while value-type instantiations and hot string paths stay exact.
- **Related:** [ADR 0004](0004-memory-management.md), [ADR 0012](0012-stack-traces.md),
  [ADR 0018](0018-reflection-metadata.md), [ADR 0025](0025-optimizer-before-flips.md),
  [03-lowering.md](../03-lowering.md#generics)

## Why

- Full monomorphization multiplied compiled code by `(generic methods) x (distinct reference types)`.
- Self-compiling `csharpc.dll` reached **305,590** generic functions where **75.1 % (229,570)** collapse into
  **76,020** canonical forms (`-O0` hit `14.1 GB` peak RSS on 16 GB CI runners; `json`/`regexoptions` took
  `3x–4x` NativeAOT compile CPU).

## Decision

- **Positional canonical markers (`__Canon0`..`__Canon7`):** Reference arguments (`class`, `interface`,
  `string`, 1D array, `object`) map to abstract, non-sealed positional markers (up to 8 flattened class+method
  parameters; delegates and multi-dimensional arrays stay exact). Distinct positional markers keep
  `Pair<__Canon0, __Canon1>` slots separate and prevent dropping array-store covariance checks (`#362`).
  Value-type arguments remain monomorphized.
- **Constant closed-world dictionaries:** Because the closed world reaches every exact instantiation at
  compile time, dictionaries are flat constant pointer arrays (method tables, static bases + init flags,
  method/GVM addresses, interface MTs, reflection records) assigned deterministically during lowering — zero
  runtime locks or lazy helpers:

```text
Instance method:       this --> MT --> vtable[slot] --> dict[entry]
Static / generic / struct: hidden trailing dict* arg --> dict[entry]
```

- **GC, EH, dispatch & front-ends:** Exact method tables remain 1-per-instantiation (`GetType()`,
  `is List<string>` unchanged). Conservative GC scans pointer slots without frame maps; `catch (T)` uses a
  catch-all clause + dictionary slot check; stack traces print open definition names matching `.NET`; shared
  interface calls use `csrt_interface_slots_cached_shared` (validating interface identity alongside MT). Both
  Roslyn and `Frontend/Il` lower through the same substitution `S(...)` and dictionary helpers.
- **Hot-path opt-out & diagnostics:** Hot exact-type paths (such as `Dictionary`/`HashSet`/comparer string
  methods and `[AggressiveInlining]` helpers) can remain exact (`CSHARPC_GENERIC_REPORT=<file>` logs every
  decision).

**Measured impact (`46d0b194` baseline -> `2facfc3d` default-on + `#675` 4-thread Bootstrap):**

| Program / build | Before | After | Change |
|---|---:|---:|---|
| `regexoptions` (`-O2`, stripped) | `2,045,928 B` / `520 MB` RSS | `944,960 B` / `373 MB` RSS | **-53.8 % size** |
| `jsonwriter` (`-O2`, stripped) | `801,272 B` / `359 MB` RSS | `497,800 B` / `305 MB` RSS | **-37.9 % size** |
| `json` (`-O2`, stripped) | `1,572,032 B` / `457 MB` RSS | `1,278,280 B` / `389 MB` RSS | **-18.7 % size** |
| Self-compile (`-O0` CI runner) | `6:59` (`419 s`) / `14.1 GB` | **`4:25` (`264 s`) / `11.64 GB`** | **-37.0 % wall** |
| Self-compile (`-O2` CI runner) | `45:44` (`2,744 s`) / `9.7 GB` | **`14:49` (`889 s`) / `11.80 GB`** | **3.09x faster** (`3.30x` opt+codegen) |

## Trade-offs & alternatives

- **Rejected — monomorphize + LLVM `mergefunc` / ICF:** Still pays lowering, optimization, and peak memory
  before functions can be merged; fails CI memory limits.
- **Rejected — size-generic value-type sharing:** Different struct sizes/layouts force boxing or dynamic
  offsets on every field access (NativeAOT also keeps value types exact).
- **Rejected — lazy runtime dictionaries:** Unnecessary in a closed world; eager constants eliminate runtime
  locks and helper stubs.
- **Costs accepted:** One extra pointer slot per shared generic MT and indirect dictionary loads for type
  handles in canonical code; virtual delegates bound via `ldvirtftn` (`Delegate.Method`) throw
  `NotSupportedException` when lacking per-slot records, matching existing non-described virtual delegates.
