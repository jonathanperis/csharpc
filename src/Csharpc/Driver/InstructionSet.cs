using Csharpc.Llvm;

namespace Csharpc.Driver;

/// <summary>
/// Translates NativeAOT's <c>IlcInstructionSet</c> (comma-separated instruction sets, CPU groups,
/// <c>native</c>, <c>-name</c> exclusions, and <c>-optimistic</c>) into csharpc's LLVM CPU,
/// feature string, and optimistic-ISA flag, failing with an explicit diagnostic on unknown tokens.
/// </summary>
internal static class InstructionSet
{
    public static bool TryResolve(
        string spec,
        string triple,
        out string? cpu,
        out string? features,
        out bool optimistic,
        out string? error) => TryResolve(spec, triple, out cpu, out features, out optimistic, out error, out _);

    public static bool TryResolve(
        string spec,
        string triple,
        out string? cpu,
        out string? features,
        out bool optimistic,
        out string? error,
        out bool explicitCpu)
    {
        cpu = null;
        features = null;
        optimistic = true;
        error = null;
        explicitCpu = false;

        var tokens = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return true;

        var isWasm = TargetMachine.IsWasmTriple(triple);
        var isArm64 = triple.StartsWith("aarch64", StringComparison.Ordinal) || triple.StartsWith("arm64", StringComparison.Ordinal);
        var isX64 = triple.StartsWith("x86_64", StringComparison.Ordinal);

        if (!isWasm && !isArm64 && !isX64)
        {
            error = $"IlcInstructionSet is not supported for target '{triple}'";
            return false;
        }

        List<(string Name, bool Enable)> featureList = [];
        void SetFeature(string name, bool enable)
        {
            var idx = featureList.FindIndex(f => f.Name == name);
            if (idx >= 0) featureList[idx] = (name, enable);
            else featureList.Add((name, enable));
        }

        foreach (var raw in tokens)
        {
            var hasSign = raw[0] is '+' or '-';
            var enable = raw[0] != '-';
            var name = (hasSign ? raw[1..] : raw).ToLowerInvariant();
            if (name.Length == 0 || name[0] is '+' or '-')
            {
                error = $"IlcInstructionSet: unknown or unsupported instruction set '{raw}' for target '{triple}'";
                return false;
            }

            if (name is "vectort128" or "vectort256" or "vectort512") continue;

            if (name == "optimistic")
            {
                optimistic = enable;
                continue;
            }

            if (name == "native")
            {
                if (hasSign || isWasm)
                {
                    error = $"IlcInstructionSet: unknown or unsupported instruction set '{raw}' for target '{triple}'";
                    return false;
                }
                cpu = "native";
                explicitCpu = true;
                continue;
            }

            if (name == "base")
            {
                if (!enable)
                {
                    error = $"IlcInstructionSet: instruction set '{raw}' cannot be disabled";
                    return false;
                }
                cpu = isX64 ? "x86-64-v2" : "generic";
                explicitCpu = true;
                continue;
            }

            if (isX64)
            {
                if (TryResolveX64Cpu(name) is { } x64Cpu)
                {
                    if (hasSign)
                    {
                        error = $"IlcInstructionSet: CPU group '{raw}' cannot be prefixed with '+' or '-'";
                        return false;
                    }
                    cpu = x64Cpu;
                    explicitCpu = true;
                    continue;
                }
                if (TryResolveX64Features(name, enable) is { } x64Features)
                {
                    foreach (var f in x64Features) SetFeature(f, enable);
                    continue;
                }
            }
            else if (isArm64)
            {
                if (TryResolveArm64Cpu(name) is { } armCpu)
                {
                    if (hasSign)
                    {
                        error = $"IlcInstructionSet: CPU group '{raw}' cannot be prefixed with '+' or '-'";
                        return false;
                    }
                    if (armCpu.Feature is { } feat)
                    {
                        cpu ??= armCpu.Cpu;
                        SetFeature(feat, true);
                    }
                    else
                    {
                        cpu = armCpu.Cpu;
                        explicitCpu = true;
                    }
                    continue;
                }
                if (TryResolveArm64Features(name) is { } armFeatures)
                {
                    foreach (var f in armFeatures) SetFeature(f, enable);
                    continue;
                }
            }
            else if (isWasm && name == "simd128")
            {
                SetFeature("simd128", enable);
                continue;
            }

            error = $"IlcInstructionSet: unknown or unsupported instruction set '{raw}' for target '{triple}'";
            return false;
        }

        cpu ??= isX64 ? "x86-64-v2" : "generic";
        features = cpu == "native" && featureList.Count == 0
            ? null
            : string.Join(',', featureList.Select(f => (f.Enable ? "+" : "-") + f.Name));
        return true;
    }

    private static string? TryResolveX64Cpu(string name) => name switch
    {
        "x86-64" or "x86-64-v2" or "x86-64-v3" or "x86-64-v4" => name,
        _ => null,
    };

    private static string[]? TryResolveX64Features(string name, bool enable) => name switch
    {
        "sse" => ["sse"],
        "sse2" => ["sse2"],
        "sse3" => ["sse3"],
        "ssse3" => ["ssse3"],
        "sse41" or "sse4.1" => ["sse4.1"],
        "sse42" or "sse4.2" => ["sse4.2"],
        "popcnt" => ["popcnt"],
        "cx16" => ["cx16"],
        "avx" => ["avx"],
        // In NativeAOT, enabling avx2 enables the AVX2/FMA/BMI/BMI2/LZCNT baseline (x86-64-v3 minus movbe/f16c);
        // disabling -avx2 disables only avx2 (e.g. x86-64-v3,-avx2).
        "avx2" => enable ? ["avx", "avx2", "fma", "bmi", "bmi2", "lzcnt"] : ["avx2"],
        "fma" => ["fma"],
        "bmi" or "bmi1" => ["bmi"],
        "bmi2" => ["bmi2"],
        "lzcnt" => ["lzcnt"],
        "movbe" => ["movbe"],
        "f16c" => ["f16c"],
        "adx" => ["adx"],
        "crc32" => ["crc32"],
        "avx512" => enable
            ? ["avx", "avx2", "fma", "bmi", "bmi2", "lzcnt", "avx512f", "avx512cd", "avx512bw", "avx512dq", "avx512vl", "evex512"]
            : ["avx512f", "avx512cd", "avx512bw", "avx512dq", "avx512vl"],
        "avx512v2" => enable
            ? ["avx", "avx2", "fma", "bmi", "bmi2", "lzcnt", "avx512f", "avx512cd", "avx512bw", "avx512dq", "avx512vl", "evex512",
               "avx512vbmi", "avx512vbmi2", "avx512bitalg", "avx512vpopcntdq", "avx512vnni", "gfni", "vpclmulqdq"]
            : ["avx512vbmi", "avx512vbmi2", "avx512bitalg", "avx512vpopcntdq", "avx512vnni", "gfni", "vpclmulqdq"],
        "avx512v3" => enable
            ? ["avx", "avx2", "fma", "bmi", "bmi2", "lzcnt", "avx512f", "avx512cd", "avx512bw", "avx512dq", "avx512vl", "evex512",
               "avx512vbmi", "avx512vbmi2", "avx512bitalg", "avx512vpopcntdq", "avx512vnni", "gfni", "vpclmulqdq",
               "avx512bf16", "avx512fp16"]
            : ["avx512bf16", "avx512fp16"],
        "avx512f" or "avx512cd" or "avx512bw" or "avx512dq" or "avx512vl"
            or "avx512vbmi" or "avx512vbmi2" or "avx512vnni" or "avx512bitalg"
            or "avx512vpopcntdq" or "avx512bf16" or "avx512fp16" or "avx512ifma"
            or "avx512vp2intersect" => [name],
        "avx10v1" or "avx10v2" => ["avx10.1-256", "avx10.1-512"],
        "avxifma" => ["avxifma"],
        "avxvnni" => ["avxvnni"],
        "avxvnniint" => ["avxvnniint8", "avxvnniint16"],
        "avxvnniint_v512" => ["avxvnniint8", "avxvnniint16", "evex512"],
        "aes" => ["aes"],
        "aes_v256" or "aes_v512" => ["aes", "vaes"],
        "pclmul" or "pclmulqdq" => ["pclmul"],
        "gfni" or "gfni_v256" or "gfni_v512" => ["gfni"],
        "sha" => ["sha"],
        "waitpkg" => ["waitpkg"],
        "x86serialize" or "serialize" => ["serialize"],
        "apx" => ["egpr"],
        "vectort128" or "vectort256" or "vectort512" => [],
        _ => null,
    };

    private static (string Cpu, string? Feature)? TryResolveArm64Cpu(string name) => name switch
    {
        "armv8-a" => ("generic", "v8a"),
        "armv8.1-a" => ("generic", "v8.1a"),
        "armv8.2-a" => ("generic", "v8.2a"),
        "armv8.3-a" => ("generic", "v8.3a"),
        "armv8.4-a" => ("generic", "v8.4a"),
        "armv8.5-a" => ("generic", "v8.5a"),
        "armv8.6-a" => ("generic", "v8.6a"),
        "armv8.7-a" => ("generic", "v8.7a"),
        "armv8.8-a" => ("generic", "v8.8a"),
        "armv8.9-a" => ("generic", "v8.9a"),
        "apple-m1" or "apple-m2" or "apple-m3" => (name, null),
        // LLVM 18's newest Apple Silicon processor target is apple-m3.
        "apple-m4" or "apple-m5" => ("apple-m3", null),
        _ => null,
    };

    private static string[]? TryResolveArm64Features(string name) => name switch
    {
        "neon" => ["neon"],
        "aes" => ["aes"],
        "crypto" => ["crypto", "aes", "sha2"],
        "crc" or "crc32" => ["crc"],
        "dotprod" => ["dotprod"],
        "rdma" or "rdm" => ["rdm"],
        "fp16" => ["fullfp16"],
        "sha1" or "sha2" => ["sha2"],
        "sha3" => ["sha3"],
        "sm4" => ["sm4"],
        "lse" => ["lse"],
        "rcpc" => ["rcpc"],
        "rcpc2" => ["rcpc-immo"],
        "sve" => ["sve"],
        "sve2" => ["sve2"],
        "sve_aes" => ["sve2-aes"],
        "sve_sha3" => ["sve2-sha3"],
        "sve_sm4" => ["sve2-sm4"],
        "cssc" => ["cssc"],
        "vectort128" => [],
        _ => null,
    };
}
