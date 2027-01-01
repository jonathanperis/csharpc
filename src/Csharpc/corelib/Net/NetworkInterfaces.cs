// System.Net.NetworkInformation.NetworkInterface, reduced to what callers need to enumerate local addresses:
// GetAllNetworkInterfaces() and each interface's GetIPProperties().UnicastAddresses. The interfaces come from getifaddrs;
// every other member of these types has no implementation (CSLLVM0002).
// macOS only: on Linux these types are the framework's IL over the libSystem.Native contract
// (corelib/Net/SystemNative.NetworkInformation.cs), on Windows the framework's IL over iphlpapi (docs/il-first/System.Net.Sockets.md).
#if CSHARPC_TARGET_MACOS
#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace CsharpcCoreLib
{
    [Shadows("System.Net.NetworkInformation.NetworkInterface")]
    public abstract class NetworkInterfaceImpl
    {
        public static NetworkInterface[] GetAllNetworkInterfaces()
        {
            var adapters = NetworkInterfaceProvider.Load();
            var result = new NetworkInterface[adapters.Count];
            for (int i = 0; i < result.Length; i++) result[i] = (NetworkInterface)(object)adapters[i];
            return result;
        }

        public abstract IPInterfaceProperties GetIPProperties();
    }

    [Shadows("System.Net.NetworkInformation.IPInterfaceProperties")]
    public abstract class IPInterfacePropertiesImpl
    {
        public abstract UnicastIPAddressInformationCollection UnicastAddresses { get; }
    }

    [Shadows("System.Net.NetworkInformation.IPAddressInformation")]
    public abstract class IPAddressInformationImpl
    {
        public abstract IPAddress Address { get; }
    }

    [Shadows("System.Net.NetworkInformation.UnicastIPAddressInformation")]
    public abstract class UnicastIPAddressInformationImpl : IPAddressInformationImpl
    {
    }

    [Shadows("System.Net.NetworkInformation.UnicastIPAddressInformationCollection")]
    public class UnicastIPAddressInformationCollectionImpl : ICollection<UnicastIPAddressInformation>
    {
        private readonly List<UnicastIPAddressInformation> _addresses = new List<UnicastIPAddressInformation>();

        public virtual int Count => _addresses.Count;
        public virtual bool IsReadOnly => true;

        public virtual UnicastIPAddressInformation this[int index] => _addresses[index];

        internal void AddInternal(UnicastIPAddressInformation address) => _addresses.Add(address);

        public virtual void CopyTo(UnicastIPAddressInformation[] array, int offset) => _addresses.CopyTo(array, offset);
        public virtual void Add(UnicastIPAddressInformation address) => throw new NotSupportedException("This collection is read-only.");
        public virtual void Clear() => throw new NotSupportedException("This collection is read-only.");
        public virtual bool Contains(UnicastIPAddressInformation address) => _addresses.Contains(address);
        public virtual bool Remove(UnicastIPAddressInformation address) => throw new NotSupportedException("This collection is read-only.");
        public virtual IEnumerator<UnicastIPAddressInformation> GetEnumerator() => _addresses.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => _addresses.GetEnumerator();
    }

    internal sealed class AdapterInfo : NetworkInterfaceImpl
    {
        private readonly IPInterfaceProperties _properties;

        public AdapterInfo(IPInterfaceProperties properties) { _properties = properties; }

        public override IPInterfaceProperties GetIPProperties() => _properties;
    }

    internal sealed class AdapterProperties : IPInterfacePropertiesImpl
    {
        private readonly UnicastIPAddressInformationCollection _unicast;

        public AdapterProperties(UnicastIPAddressInformationCollection unicast) { _unicast = unicast; }

        public override UnicastIPAddressInformationCollection UnicastAddresses => _unicast;
    }

    internal sealed class AdapterAddress : UnicastIPAddressInformationImpl
    {
        private readonly IPAddress _address;

        public AdapterAddress(IPAddress address) { _address = address; }

        public override IPAddress Address => _address;
    }

    internal static unsafe class NetworkInterfaceProvider
    {
        public static List<AdapterInfo> Load()
        {
            return LoadUnix();
        }

        // getifaddrs: one `struct ifaddrs` per address (next at 0, name at 8, flags at 16, address at 24); an interface's addresses
        // are grouped by name, in the order they come. A sockaddr is its length byte, the family (8 bits at 1), then sockaddr_in
        // (address at 4) or sockaddr_in6 (address at 8, scope id at 24).
        private static List<AdapterInfo> LoadUnix()
        {
            const int AF_INET6 = 30;
            byte* list;
            if (SystemNative.getifaddrs((void**)&list) != 0) throw new NetworkInformationException(Marshal.GetLastSystemError());
            try
            {
                var byName = new Dictionary<string, UnicastIPAddressInformationCollectionImpl>();
                var collections = new List<UnicastIPAddressInformationCollectionImpl>();
                for (byte* entry = list; entry != null; entry = *(byte**)entry)
                {
                    byte* namePtr = *(byte**)(entry + 8);
                    if (namePtr == null) continue;
                    string name = Marshal.PtrToStringUTF8((IntPtr)namePtr);
                    if (!byName.TryGetValue(name, out var collection))
                    {
                        collection = new UnicastIPAddressInformationCollectionImpl();
                        byName[name] = collection;
                        collections.Add(collection);
                    }
                    byte* sockaddr = *(byte**)(entry + 24);
                    if (sockaddr == null) continue;
                    int saLen = sockaddr[0];
                    int family = sockaddr[1];
                    IPAddress address = null;
                    if (family == 2 && saLen >= 8)
                    {
                        Span<byte> v4 = stackalloc byte[4];
                        v4[0] = sockaddr[4]; v4[1] = sockaddr[5]; v4[2] = sockaddr[6]; v4[3] = sockaddr[7];
                        address = new IPAddress(v4);
                    }
                    else if (family == AF_INET6 && saLen >= 28)
                    {
                        Span<byte> v6 = stackalloc byte[16];
                        for (int i = 0; i < 16; i++) v6[i] = sockaddr[8 + i];
                        uint scopeId = *(uint*)(sockaddr + 24);
                        // BSD/macOS KAME embeds the interface index in bytes 2..3 of link-local and interface/link-local multicast addresses.
                        if ((v6[0] == 0xFE && (v6[1] & 0xC0) == 0x80) || (v6[0] == 0xFF && (v6[1] & 0x0F) <= 2))
                        {
                            uint embedded = ((uint)v6[2] << 8) | v6[3];
                            if (embedded != 0)
                            {
                                if (scopeId == 0) scopeId = embedded;
                                v6[2] = 0;
                                v6[3] = 0;
                            }
                        }
                        address = new IPAddress(v6, scopeId);
                    }
                    if (address != null) collection.AddInternal((UnicastIPAddressInformation)(object)new AdapterAddress(address));
                }
                var adapters = new List<AdapterInfo>();
                foreach (var unicast in collections)
                    adapters.Add(new AdapterInfo((IPInterfaceProperties)(object)new AdapterProperties((UnicastIPAddressInformationCollection)(object)unicast)));
                return adapters;
            }
            finally
            {
                SystemNative.freeifaddrs(list);
            }
        }
    }
}
#endif
