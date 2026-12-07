using System.Buffers;
using System.IO;
using System.Net.WebSockets;
using System.Text;

namespace PaperTodo.Sync;

/// <summary>
/// Minimal, zero-dependency MQTT v3.1.1 client over WebSocket (<c>wss://</c> / <c>ws://</c>).
/// Supports QoS 0/1 PUBLISH, retained messages, SUBSCRIBE, PINGREQ keepalive, and clean reconnect.
/// </summary>
public sealed class MqttWebSocketClient : IDisposable
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _sessionCts;
    private Task? _readLoopTask;
    private Task? _keepAliveTask;
    private int _nextPacketId = 1;
    private bool _disposed;

    public event Action<string, byte[], bool>? MessageReceived;
    public event Action<string>? Disconnected;

    public bool IsConnected => _socket is { State: WebSocketState.Open };

    public async Task ConnectAsync(string brokerUrl, string clientId, ushort keepAliveSeconds = 30, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await DisconnectInternalAsync(notify: false);

        var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol("mqtt");
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(12));
        await socket.ConnectAsync(new Uri(brokerUrl), connectCts.Token);

        // Send MQTT 3.1.1 CONNECT packet
        var connectPacket = BuildConnectPacket(clientId, keepAliveSeconds);
        await SendRawAsync(socket, connectPacket, connectCts.Token);

        // Wait for CONNACK (0x20, len=2, flags, rc)
        var first = await ReceiveFullMessageAsync(socket, connectCts.Token);
        if (first == null || first.Length < 4 || (first[0] & 0xF0) != 0x20 || first[3] != 0x00)
        {
            var code = first is { Length: >= 4 } ? first[3] : -1;
            socket.Dispose();
            throw new InvalidOperationException($"MQTT CONNACK rejected (code={code}).");
        }

        _socket = socket;
        _sessionCts = new CancellationTokenSource();
        var token = _sessionCts.Token;
        _readLoopTask = Task.Run(() => ReadLoopAsync(socket, token), token);
        _keepAliveTask = Task.Run(() => KeepAliveLoopAsync(socket, keepAliveSeconds, token), token);
    }

    public async Task SubscribeAsync(string topicFilter, byte qos = 1, CancellationToken ct = default)
    {
        var socket = _socket;
        if (socket is not { State: WebSocketState.Open })
        {
            throw new InvalidOperationException("MQTT socket is not connected.");
        }

        var packetId = NextPacketId();
        var topicBytes = Encoding.UTF8.GetBytes(topicFilter);
        using var body = new MemoryStream();
        body.WriteByte((byte)(packetId >> 8));
        body.WriteByte((byte)(packetId & 0xFF));
        WriteUtf8String(body, topicBytes);
        body.WriteByte(qos);

        var packet = FramePacket(0x82, body.ToArray());
        await SendLockedAsync(socket, packet, ct);
    }

    public async Task PublishAsync(string topic, byte[] payload, bool retain = false, byte qos = 1, CancellationToken ct = default)
    {
        var socket = _socket;
        if (socket is not { State: WebSocketState.Open })
        {
            throw new InvalidOperationException("MQTT socket is not connected.");
        }

        var topicBytes = Encoding.UTF8.GetBytes(topic);
        using var body = new MemoryStream(topicBytes.Length + payload.Length + 6);
        WriteUtf8String(body, topicBytes);
        if (qos > 0)
        {
            var packetId = NextPacketId();
            body.WriteByte((byte)(packetId >> 8));
            body.WriteByte((byte)(packetId & 0xFF));
        }

        if (payload.Length > 0)
        {
            body.Write(payload, 0, payload.Length);
        }

        byte flags = (byte)((qos & 0x03) << 1);
        if (retain) flags |= 0x01;
        var packet = FramePacket((byte)(0x30 | flags), body.ToArray());
        await SendLockedAsync(socket, packet, ct);
    }

    public Task DisconnectAsync() => DisconnectInternalAsync(notify: false);

    private async Task DisconnectInternalAsync(bool notify, string? reason = null)
    {
        var cts = Interlocked.Exchange(ref _sessionCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        var socket = Interlocked.Exchange(ref _socket, null);
        if (socket != null)
        {
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await SendLockedAsync(socket, [0xE0, 0x00], closeCts.Token);
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", closeCts.Token);
                }
            }
            catch
            {
            }
            finally
            {
                try { socket.Dispose(); } catch { }
            }
        }

        if (notify && !_disposed)
        {
            Disconnected?.Invoke(reason ?? "closed");
        }
    }

    private async Task KeepAliveLoopAsync(ClientWebSocket socket, ushort keepAliveSeconds, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(10, keepAliveSeconds - 6));
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await Task.Delay(interval, ct);
                if (socket.State != WebSocketState.Open) break;
                await SendLockedAsync(socket, [0xC0, 0x00], ct); // PINGREQ
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_socket, socket))
            {
                await DisconnectInternalAsync(notify: true, reason: ex.Message);
            }
        }
    }

    private async Task ReadLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var streamBuffer = new List<byte>(4096);
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var msg = await ReceiveFullMessageAsync(socket, ct);
                if (msg == null)
                {
                    break;
                }

                streamBuffer.AddRange(msg);
                ProcessBufferedPackets(socket, streamBuffer, ct);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_socket, socket))
            {
                await DisconnectInternalAsync(notify: true, reason: ex.Message);
            }
            return;
        }

        if (ReferenceEquals(_socket, socket))
        {
            await DisconnectInternalAsync(notify: true, reason: "eof");
        }
    }

    private void ProcessBufferedPackets(ClientWebSocket socket, List<byte> buf, CancellationToken ct)
    {
        var offset = 0;
        while (offset + 2 <= buf.Count)
        {
            var header = buf[offset];
            if (!TryDecodeRemainingLength(buf, offset + 1, out var remainingLen, out var lenBytes))
            {
                break;
            }

            var totalPacketLen = 1 + lenBytes + remainingLen;
            if (offset + totalPacketLen > buf.Count)
            {
                break;
            }

            var packetType = (header & 0xF0) >> 4;
            var bodyStart = offset + 1 + lenBytes;
            if (packetType == 3) // PUBLISH
            {
                HandlePublishPacket(socket, header, buf, bodyStart, remainingLen, ct);
            }
            // PUBACK (4), SUBACK (9), PINGRESP (13) acknowledged silently.

            offset += totalPacketLen;
        }

        if (offset > 0)
        {
            buf.RemoveRange(0, offset);
        }
    }

    private void HandlePublishPacket(
        ClientWebSocket socket,
        byte header,
        List<byte> buf,
        int bodyStart,
        int bodyLen,
        CancellationToken ct)
    {
        if (bodyLen < 2) return;
        var qos = (header >> 1) & 0x03;
        var retain = (header & 0x01) != 0;
        var topicLen = (buf[bodyStart] << 8) | buf[bodyStart + 1];
        var cursor = bodyStart + 2;
        if (cursor + topicLen > bodyStart + bodyLen) return;

        var topicBytes = new byte[topicLen];
        buf.CopyTo(cursor, topicBytes, 0, topicLen);
        var topic = Encoding.UTF8.GetString(topicBytes);
        cursor += topicLen;

        if (qos > 0)
        {
            if (cursor + 2 > bodyStart + bodyLen) return;
            var packetIdHi = buf[cursor];
            var packetIdLo = buf[cursor + 1];
            cursor += 2;

            if (qos == 1)
            {
                // Send PUBACK asynchronously without blocking reader
                _ = SendLockedQuietlyAsync(socket, [0x40, 0x02, packetIdHi, packetIdLo], ct);
            }
        }

        var payloadLen = (bodyStart + bodyLen) - cursor;
        var payload = payloadLen > 0 ? new byte[payloadLen] : Array.Empty<byte>();
        if (payloadLen > 0)
        {
            buf.CopyTo(cursor, payload, 0, payloadLen);
        }

        try
        {
            MessageReceived?.Invoke(topic, payload, retain);
        }
        catch
        {
        }
    }

    private async Task SendLockedQuietlyAsync(ClientWebSocket socket, byte[] data, CancellationToken ct)
    {
        try
        {
            await SendLockedAsync(socket, data, ct);
        }
        catch
        {
        }
    }

    private async Task SendLockedAsync(ClientWebSocket socket, byte[] data, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await SendRawAsync(socket, data, ct);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static Task SendRawAsync(ClientWebSocket socket, byte[] data, CancellationToken ct)
    {
        return socket.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, endOfMessage: true, ct);
    }

    private static async Task<byte[]?> ReceiveFullMessageAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var rented = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            using var ms = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(rented), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                if (result.Count > 0)
                {
                    ms.Write(rented, 0, result.Count);
                }

                if (result.EndOfMessage)
                {
                    return ms.ToArray();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static byte[] BuildConnectPacket(string clientId, ushort keepAliveSeconds)
    {
        using var body = new MemoryStream();
        // Protocol Name "MQTT"
        WriteUtf8String(body, "MQTT"u8.ToArray());
        body.WriteByte(0x04); // Protocol Level 4 (MQTT 3.1.1)
        body.WriteByte(0x02); // Connect Flags: Clean Session = 1
        body.WriteByte((byte)(keepAliveSeconds >> 8));
        body.WriteByte((byte)(keepAliveSeconds & 0xFF));
        WriteUtf8String(body, Encoding.UTF8.GetBytes(clientId));
        return FramePacket(0x10, body.ToArray());
    }

    private static void WriteUtf8String(Stream s, byte[] utf8)
    {
        s.WriteByte((byte)((utf8.Length >> 8) & 0xFF));
        s.WriteByte((byte)(utf8.Length & 0xFF));
        s.Write(utf8, 0, utf8.Length);
    }

    private static byte[] FramePacket(byte fixedHeader, byte[] body)
    {
        using var ms = new MemoryStream(body.Length + 5);
        ms.WriteByte(fixedHeader);
        var x = body.Length;
        do
        {
            var encodedByte = x % 128;
            x /= 128;
            if (x > 0) encodedByte |= 0x80;
            ms.WriteByte((byte)encodedByte);
        }
        while (x > 0);
        ms.Write(body, 0, body.Length);
        return ms.ToArray();
    }

    private static bool TryDecodeRemainingLength(List<byte> buf, int start, out int value, out int bytesRead)
    {
        value = 0;
        bytesRead = 0;
        var multiplier = 1;
        for (var i = 0; i < 4; i++)
        {
            if (start + i >= buf.Count)
            {
                return false;
            }

            var b = buf[start + i];
            value += (b & 0x7F) * multiplier;
            bytesRead++;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            multiplier *= 128;
        }

        return false;
    }

    private ushort NextPacketId()
    {
        var next = Interlocked.Increment(ref _nextPacketId);
        var id = (ushort)(next & 0xFFFF);
        return id == 0 ? (ushort)1 : id;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { DisconnectInternalAsync(notify: false).GetAwaiter().GetResult(); } catch { }
        _sendLock.Dispose();
    }
}
