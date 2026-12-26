// System.Net.WebSockets and System.Net.WebSockets.Client compiled from framework IL (#1266, #1263):
// custom WebSocket subclass, ClientWebSocket inspection, ValueWebSocketReceiveResult, SendAsync, and CloseAsync.
using System;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

var custom = new EchoWebSocket();
WebSocket ws = custom;
byte[] payload = Encoding.UTF8.GetBytes("ping");
await ws.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, WebSocketMessageFlags.EndOfMessage, CancellationToken.None);
var recvBuf = new byte[16];
ValueWebSocketReceiveResult recv = await ws.ReceiveAsync(recvBuf.AsMemory(), CancellationToken.None);
Console.WriteLine($"recv: count={recv.Count} type={recv.MessageType} eom={recv.EndOfMessage} text={Encoding.UTF8.GetString(recvBuf, 0, recv.Count)}");
await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
Console.WriteLine($"state={ws.State} status={ws.CloseStatus} desc={ws.CloseStatusDescription}");

using var client = new ClientWebSocket();
client.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
Console.WriteLine($"client: state={client.State} keepAlive={(int)client.Options.KeepAliveInterval.TotalSeconds}");

sealed class EchoWebSocket : WebSocket
{
    private WebSocketState _state = WebSocketState.Open;
    private WebSocketCloseStatus? _closeStatus;
    private string? _closeDescription;
    private byte[] _last = Array.Empty<byte>();

    public override WebSocketCloseStatus? CloseStatus => _closeStatus;
    public override string? CloseStatusDescription => _closeDescription;
    public override WebSocketState State => _state;
    public override string? SubProtocol => null;

    public override void Abort() => _state = WebSocketState.Aborted;

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        _closeStatus = closeStatus;
        _closeDescription = statusDescription;
        _state = WebSocketState.Closed;
        return Task.CompletedTask;
    }

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        _closeStatus = closeStatus;
        _closeDescription = statusDescription;
        _state = WebSocketState.CloseSent;
        return Task.CompletedTask;
    }

    public override void Dispose() => _state = WebSocketState.Closed;

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        Array.Copy(_last, 0, buffer.Array!, buffer.Offset, _last.Length);
        return Task.FromResult(new WebSocketReceiveResult(_last.Length, WebSocketMessageType.Text, true));
    }

    public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        _last.AsSpan().CopyTo(buffer.Span);
        return ValueTask.FromResult(new ValueWebSocketReceiveResult(_last.Length, WebSocketMessageType.Text, true));
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        _last = buffer.ToArray();
        return Task.CompletedTask;
    }

    public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags, CancellationToken cancellationToken)
    {
        _last = buffer.ToArray();
        return ValueTask.CompletedTask;
    }
}
