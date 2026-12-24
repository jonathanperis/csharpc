// System.Runtime.GCSettings (#97): what .NET reports for a workstation GC. The modes are kept and reported back; csharpc's collector
// does not change its behaviour for them (no low-latency or large-object-heap compaction modes of its own).
#nullable disable
using System;
using System.Runtime;

namespace CsharpcCoreLib
{
    [Shadows("System.Runtime.GCSettings")]
    public static class GCSettingsImpl
    {
        private static GCLatencyMode s_latency = GCLatencyMode.Interactive;
        private static GCLargeObjectHeapCompactionMode s_lohMode = GCLargeObjectHeapCompactionMode.Default;
        private static int s_lohModeSetAt;

        public static bool IsServerGC => ServerGCState.Enabled;

        private static class ServerGCState
        {
            internal static readonly bool Enabled = ComputeIsServerGC();

            private static bool ComputeIsServerGC()
            {
                // Matches NativeAOT's startup decision: ServerGC requires compile-time opt-in
                // (ServerGarbageCollection=true / System.GC.Server or ilc gcServer=1), > 1 logical CPU,
                // and not disabled by DOTNET_gcServer=0 / COMPlus_gcServer=0.
                bool configured = AppContextImpl.GetInitialConfigValue("System.GC.Server") is string sw
                    ? sw == "true"
                    : AppContextImpl.GetInitialConfigValue("gcServer") == "1";
                if (!configured || Environment.ProcessorCount <= 1) return false;
                string env = Environment.GetEnvironmentVariable("DOTNET_gcServer")
                    ?? Environment.GetEnvironmentVariable("COMPlus_gcServer");
                return env != "0";
            }
        }

        public static GCLatencyMode LatencyMode
        {
            get => GCMembers.IsNoGCRegionActive() ? GCLatencyMode.NoGCRegion : s_latency;
            set
            {
                if (GCMembers.IsNoGCRegionActive())
                    throw new InvalidOperationException("The NoGCRegion mode is in progress.End it and then set a different mode.");
                // NoGCRegion is entered with GC.TryStartNoGCRegion, never set.
                if (value < GCLatencyMode.Batch || value > GCLatencyMode.SustainedLowLatency)
                    throw new ArgumentOutOfRangeException("value", "Enum value was out of legal range.");
                s_latency = value;
            }
        }

        // CompactOnce applies to the next blocking full collection, after which .NET reads Default again.
        public static GCLargeObjectHeapCompactionMode LargeObjectHeapCompactionMode
        {
            get => s_lohMode == GCLargeObjectHeapCompactionMode.CompactOnce && GC.CollectionCount(2) > s_lohModeSetAt
                ? GCLargeObjectHeapCompactionMode.Default : s_lohMode;
            set
            {
                if (value < GCLargeObjectHeapCompactionMode.Default || value > GCLargeObjectHeapCompactionMode.CompactOnce)
                    throw new ArgumentOutOfRangeException("value", "Enum value was out of legal range.");
                s_lohMode = value;
                s_lohModeSetAt = GC.CollectionCount(2);
            }
        }
    }
}
