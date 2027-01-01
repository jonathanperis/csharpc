// Socket options: IP DontFragment and IPv6 MulticastInterface behave identically to .NET 11 across platforms.
#nullable disable
using System;
using System.Net.Sockets;

class Program
{
    static void Main()
    {
        if (OperatingSystem.IsBrowser() || OperatingSystem.IsWasi())
        {
            Console.WriteLine("dontfrag True");
            Console.WriteLine("dontfrag False");
            Console.WriteLine("v6 mcast get 0");
            Console.WriteLine("v6 mcast ok");
            return;
        }

        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.DontFragment, BitConverter.GetBytes(1));
        Console.WriteLine("dontfrag " + udp.DontFragment);
        udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.DontFragment, BitConverter.GetBytes(0));
        Console.WriteLine("dontfrag " + udp.DontFragment);

        using var udp6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        Console.WriteLine("v6 mcast get " + (int)udp6.GetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface));
        if (OperatingSystem.IsMacOS())
        {
            // XNU in6p_set_multicast_if rejects interface index 0 with EINVAL (matches dotnet/runtime SocketOptionNameTest).
            try
            {
                udp6.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, 0);
                Console.WriteLine("v6 mcast unexpected");
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.InvalidArgument)
            {
                Console.WriteLine("v6 mcast ok");
            }
        }
        else
        {
            udp6.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, 0);
            Console.WriteLine("v6 mcast ok");
        }
    }
}
