namespace Csharpc.Frontend;

/// <summary>
/// The "native TLS" build mode (docs/adr/0022-tls.md, "Windows without OpenSSL" and "macOS without OpenSSL"): always on for macOS and
/// Windows, as in NativeAOT (#144, #143); opt-in on glibc Linux (CSHARPC_LINUX_NATIVE_TLS=1). System.Net.Security and
/// System.Security.Cryptography (and the facades in front of them) are compiled whole from the shared framework's IL on every
/// target but WASI (the corelib's copies are WASI-only, #449); in this mode their own P/Invokes bind SSPI, CNG and crypt32 (Windows),
/// the Apple crypto shim (macOS) or the OpenSSL shim (Linux) and libSystem.Native, linked from the NativeAOT runtime pack, instead of
/// the corelib's C# contracts (Linux's default).
/// </summary>
public static class NativeTls
{
    /// <summary>
    /// Whether the mode is on for a target: always on Windows (SSPI, CNG, crypt32, what NativeAOT calls: no OpenSSL DLLs) and on macOS (the runtime
    /// pack's Apple crypto shim over Security.framework, what NativeAOT links: no Homebrew OpenSSL; docs/adr/0022-tls.md, "macOS without OpenSSL"),
    /// CSHARPC_LINUX_NATIVE_TLS=1 on glibc Linux (the pack's OpenSSL shim, which loads libssl on first use; "Linux over the pack's shims").
    /// </summary>
    public static bool Enabled(bool windows, bool darwin = false, bool linux = false) =>
        windows || darwin
        || linux && Environment.GetEnvironmentVariable("CSHARPC_LINUX_NATIVE_TLS") is "1";

    /// <summary>Set once by the driver from <see cref="Enabled"/>: the mode is on for this compilation (which shims may be linked depends on it).</summary>
    public static bool On { get; set; }

    /// <summary>The two assemblies of the mode: compiled from IL with their native shims linked, whatever else they call.</summary>
    public static readonly string[] Family = ["System.Security.Cryptography", "System.Net.Security"];
}
