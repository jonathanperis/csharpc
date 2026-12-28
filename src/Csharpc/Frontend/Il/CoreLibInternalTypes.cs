// Single source of truth for internal System.Private.CoreLib string comparer redirects shared
// between the compiler's IL loader (IlAssemblySet) and the CoreLib slicer (tools/il-first/slicer).
#nullable disable
namespace CsharpcCoreLibRedirects;

internal static class CoreLibInternalTypes
{
    public static readonly (string Upstream, string CoreLib)[] StringComparers =
    [
        ("System.Collections.Generic.NonRandomizedStringEqualityComparer", "CsharpcCoreLib.UpstreamNonRandomizedStringEqualityComparer"),
        ("System.Collections.Generic.RandomizedStringEqualityComparer", "CsharpcCoreLib.UpstreamRandomizedStringEqualityComparer"),
        ("System.Collections.Generic.IInternalStringEqualityComparer", "CsharpcCoreLib.UpstreamInternalStringEqualityComparer"),
    ];
}
