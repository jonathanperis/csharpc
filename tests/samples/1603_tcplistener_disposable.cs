// TcpListener is IDisposable (since .NET 8): a using declaration and a using statement dispose it, a dispose stops it, and it
// converts to IDisposable. Windows' corelib copy of TcpListener lacked the interface, so the using threw InvalidCastException.
using System.Net;
using System.Net.Sockets;

using (var listener = new TcpListener(IPAddress.Loopback, 0))
{
    listener.Start();
    Console.WriteLine($"listening: {((IPEndPoint)listener.LocalEndpoint).Port > 0}");
}
Console.WriteLine("using statement: disposed");

object boxed = new TcpListener(IPAddress.Loopback, 0);
Console.WriteLine($"is IDisposable: {boxed is IDisposable}");
IDisposable disposable = (IDisposable)boxed;
disposable.Dispose();
disposable.Dispose(); // a second dispose is not an error

using var declared = new TcpListener(IPAddress.Loopback, 0);
declared.Start();
using var client = new TcpClient();
client.Connect((IPEndPoint)declared.LocalEndpoint);
using TcpClient accepted = declared.AcceptTcpClient();
Console.WriteLine($"accepted: {accepted.Connected}");
declared.Dispose();
try { declared.AcceptTcpClient(); }
catch (InvalidOperationException e) { Console.WriteLine($"after dispose: {e.GetType().Name}"); }
