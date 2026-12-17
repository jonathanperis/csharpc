using System.Text;
using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Driver;

/// <summary>
/// Resolves NativeAOT <c>--order</c> / <c>&lt;IlcOrderFile&gt;</c> symbol-ordering files against
/// csharpc's LLVM module and applies target-appropriate section placement and linker symbol order.
/// </summary>
internal static class SymbolOrder
{
    /// <summary>Reads non-empty, non-comment symbol entries from <paramref name="orderFilePath"/>.</summary>
    public static IReadOnlyList<string> ReadEntries(string orderFilePath)
    {
        if (!File.Exists(orderFilePath))
            throw new FileNotFoundException($"--order: file '{orderFilePath}' not found", orderFilePath);
        var entries = new List<string>();
        foreach (var rawLine in File.ReadLines(orderFilePath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            entries.Add(line);
        }
        return entries;
    }

    /// <summary>
    /// Matches <paramref name="entries"/> against defined functions in <paramref name="module"/>, prepares
    /// section/linkage metadata required by the target linker, and returns ordered linker symbol names
    /// (including <c>__csp_</c>-externalized counterparts for partitioned builds).
    /// </summary>
    public static IReadOnlyList<string> ResolveAndPrepare(
        LlvmModule module,
        TargetMachine target,
        IReadOnlyList<string> entries,
        IEnumerable<string> assemblyNames)
    {
        if (entries.Count == 0 || target.IsWasm) return [];

        var exactFunctions = new Dictionary<string, LLVMValueRef>(StringComparer.Ordinal);
        var byNormalizedKey = new Dictionary<string, List<(string Name, LLVMValueRef Fn)>>(StringComparer.Ordinal);
        var sanitizedAssemblies = assemblyNames
            .Where(a => !string.IsNullOrEmpty(a))
            .Select(SanitizeIdentifier)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(a => a.Length)
            .ThenBy(a => a, StringComparer.Ordinal)
            .ToArray();

        for (var fn = LLVMGetFirstFunction(module.Ref); !fn.IsNull; fn = LLVMGetNextFunction(fn))
        {
            if (LLVMIsDeclaration(fn) != 0) continue;
            var name = TakeName(fn);
            if (name.Length == 0) continue;
            exactFunctions.TryAdd(name, fn);
            if (TryNormalizeMangledMethod(name) is { } key)
                AddLookup(byNormalizedKey, key, (name, fn));
        }

        var matched = new List<(string Name, LLVMValueRef Fn)>();
        var seenFunctions = new HashSet<nint>();
        void AddMatch(string name, LLVMValueRef fn)
        {
            if (seenFunctions.Add(fn.Handle))
                matched.Add((name, fn));
        }

        foreach (var entry in entries)
        {
            if (exactFunctions.TryGetValue(entry, out var exactFn))
            {
                AddMatch(entry, exactFn);
                continue;
            }

            var normalized = NormalizeOrderEntry(entry);
            if (TryMatchNormalized(normalized, sanitizedAssemblies, byNormalizedKey, out var hits))
            {
                foreach (var (name, fn) in hits) AddMatch(name, fn);
                continue;
            }

            // NativeAOT appends `_N` to disambiguate overloaded methods in order files (e.g. `Foo_0`).
            if (StripOverloadSuffix(normalized) is { } withoutOverload
                && TryMatchNormalized(withoutOverload, sanitizedAssemblies, byNormalizedKey, out hits))
            {
                foreach (var (name, fn) in hits) AddMatch(name, fn);
            }
        }

        if (matched.Count == 0) return [];

        var symbols = new List<string>(matched.Count * 2);
        for (var i = 0; i < matched.Count; i++)
        {
            var (name, fn) = matched[i];
            if (target.IsWindows)
            {
                // COFF merges `.text$suffix` subsections in ASCII suffix order; explicit zero-padded
                // ranks preserve the requested relative layout across single and partitioned objects.
                var section = TakeSection(fn);
                if (section.Length == 0)
                    LLVMSetSection(fn, $".text$order.{i:D8}");
            }
            else if (target.IsDarwin && LLVMGetLinkage(fn) == LLVMLinkage.Private)
            {
                // Private LLVM functions become assembler-local `L*` labels invisible to ld64 -order_file.
                LLVMSetLinkage(fn, LLVMLinkage.Internal);
            }
            var linkName = name[0] == '\x01' ? name[1..] : name;
            symbols.Add(linkName);
            if (name[0] != '\x01')
                symbols.Add("__csp_" + linkName);
        }
        return symbols;
    }

    private static bool TryMatchNormalized(
        string normalized,
        string[] sanitizedAssemblies,
        Dictionary<string, List<(string Name, LLVMValueRef Fn)>> byKey,
        out List<(string Name, LLVMValueRef Fn)> hits)
    {
        if (byKey.TryGetValue(normalized, out hits!))
            return true;
        foreach (var asm in sanitizedAssemblies)
        {
            var prefix = asm + "_";
            if (normalized.StartsWith(prefix, StringComparison.Ordinal)
                && byKey.TryGetValue(normalized[prefix.Length..], out hits!))
                return true;
        }
        return false;
    }

    private static void AddLookup(
        Dictionary<string, List<(string Name, LLVMValueRef Fn)>> map,
        string key,
        (string Name, LLVMValueRef Fn) item)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        list.Add(item);
    }

    private static string TakeSection(LLVMValueRef value)
    {
        var ptr = LLVMGetSection(value);
        return ptr == 0 ? "" : System.Runtime.InteropServices.Marshal.PtrToStringUTF8(ptr) ?? "";
    }

    /// <summary>
    /// Decodes a csharpc <c>_CN...E...</c> function name into ILC-style <c>Type_Path__Method</c>
    /// (without assembly prefix), returning null for non-mangled or synthetic names.
    /// </summary>
    internal static string? TryNormalizeMangledMethod(string mangled)
    {
        if (!mangled.StartsWith("_CN", StringComparison.Ordinal)) return null;
        var pos = 3;
        if (pos < mangled.Length && mangled[pos] == 'A')
        {
            pos++;
            if (!TryReadLengthPrefixedUtf8(mangled, ref pos, out _)) return null;
        }
        var segments = new List<string>();
        while (pos < mangled.Length)
        {
            var c = mangled[pos];
            if (char.IsAsciiDigit(c))
            {
                if (!TryReadLengthPrefixedUtf8(mangled, ref pos, out var segment)) return null;
                segments.Add(segment);
            }
            else if (c == 'I')
            {
                if (!SkipGenericArguments(mangled, ref pos)) return null;
            }
            else if (c == 'E')
            {
                break;
            }
            else
            {
                return null;
            }
        }
        if (pos >= mangled.Length || mangled[pos] != 'E' || segments.Count < 2) return null;
        // Skip synthetic wrappers (`$opendelegate`, `$gim`, `.fnptr`, `$toodeep`) after the parameter signature.
        for (var k = pos + 1; k < mangled.Length; k++)
            if (mangled[k] is '$' or '.') return null;

        var sb = new StringBuilder();
        for (var i = 0; i < segments.Count - 1; i++)
        {
            if (i > 0) sb.Append('_');
            AppendSanitized(sb, segments[i]);
        }
        sb.Append("__");
        var method = segments[^1] switch
        {
            "ctor" => "_ctor",
            "cctor" => "_cctor",
            var m => m,
        };
        AppendSanitized(sb, method);
        return sb.ToString();
    }

    private static string NormalizeOrderEntry(string entry)
    {
        // Strip generic arguments `<...>` and parameter lists `(...)` if present in an ILC map/order name.
        var sb = new StringBuilder(entry.Length);
        var angleDepth = 0;
        var parenDepth = 0;
        foreach (var ch in entry)
        {
            if (ch == '<') { angleDepth++; continue; }
            if (ch == '>' && angleDepth > 0) { angleDepth--; continue; }
            if (ch == '(') { parenDepth++; continue; }
            if (ch == ')' && parenDepth > 0) { parenDepth--; continue; }
            if (angleDepth == 0 && parenDepth == 0) sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string? StripOverloadSuffix(string name)
    {
        var sep = name.LastIndexOf('_');
        if (sep <= 0 || sep == name.Length - 1) return null;
        // Do not strip the `__` method separator itself.
        if (name[sep - 1] == '_') return null;
        for (var i = sep + 1; i < name.Length; i++)
            if (!char.IsAsciiDigit(name[i])) return null;
        return name[..sep];
    }

    private static string SanitizeIdentifier(string name)
    {
        var sb = new StringBuilder(name.Length);
        AppendSanitized(sb, name);
        return sb.ToString();
    }

    private static void AppendSanitized(StringBuilder sb, string text)
    {
        foreach (var ch in text)
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch == '_' ? ch : '_');
    }

    private static bool TryReadLengthPrefixedUtf8(string s, ref int pos, out string value)
    {
        value = "";
        var len = 0;
        var digits = 0;
        while (pos < s.Length && char.IsAsciiDigit(s[pos]))
        {
            len = len * 10 + (s[pos] - '0');
            pos++;
            digits++;
        }
        if (digits == 0) return false;
        if (len == 0) return true;
        // Scan UTF-8 byte count across characters starting at `pos`.
        var start = pos;
        var bytes = 0;
        while (pos < s.Length && bytes < len)
        {
            if (Rune.TryGetRuneAt(s, pos, out var rune))
            {
                bytes += rune.Utf8SequenceLength;
                pos += rune.Utf16SequenceLength;
            }
            else
            {
                bytes++;
                pos++;
            }
        }
        if (bytes != len) return false;
        value = s[start..pos];
        return true;
    }

    private static bool SkipGenericArguments(string s, ref int pos)
    {
        if (pos >= s.Length || s[pos] != 'I') return false;
        var depth = 1;
        pos++;
        while (pos < s.Length && depth > 0)
        {
            var c = s[pos];
            if (char.IsAsciiDigit(c))
            {
                if (!TryReadLengthPrefixedUtf8(s, ref pos, out _)) return false;
            }
            else if (c == 'I')
            {
                depth++;
                pos++;
            }
            else if (c == 'N')
            {
                depth++;
                pos++;
                if (pos < s.Length && s[pos] == 'A')
                {
                    pos++;
                    if (!TryReadLengthPrefixedUtf8(s, ref pos, out _)) return false;
                }
            }
            else if (c == 'E')
            {
                depth--;
                pos++;
            }
            else
            {
                pos++;
            }
        }
        return depth == 0;
    }
}
