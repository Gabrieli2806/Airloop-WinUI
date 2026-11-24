using System.Net.WebSockets;

namespace DysonControl.Windows.Services.Mqtt;

/// <summary>
/// Presents a binary WebSocket as a byte stream. MQTT packets can span or
/// share WebSocket frames, so reads are served from whatever frame is pending.
/// </summary>
public sealed class WebSocketByteStream(ClientWebSocket socket) : Stream
{
    private readonly byte[] _frame = new byte[16 * 1024];
    private int _offset, _count;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (_count == 0)
        {
            var result = await socket.ReceiveAsync(_frame, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return 0;
            _offset = 0;
            _count = result.Count;
        }

        int n = Math.Min(buffer.Length, _count);
        _frame.AsMemory(_offset, n).CopyTo(buffer);
        _offset += n;
        _count -= n;
        return n;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        socket.SendAsync(buffer, WebSocketMessageType.Binary, endOfMessage: true, ct);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use ReadAsync.");
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use WriteAsync.");
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            socket.Dispose();
        base.Dispose(disposing);
    }
}
