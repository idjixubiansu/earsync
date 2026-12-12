using System.Net;
using System.Net.Sockets;
using EarSync.Core;

namespace EarSync.Pc;

/// <summary>把帧打包成线格式并通过 UDP 发出。序列号与时间戳在这里统一生成。</summary>
internal sealed class FrameSender
{
    private readonly UdpClient _udp;
    private readonly IPEndPoint _ep;
    private ulong _seq;

    public FrameSender(UdpClient udp, IPEndPoint ep)
    {
        _udp = udp;
        _ep = ep;
    }

    public void SendHello(HelloInfo hello)
    {
        Span<byte> payload = stackalloc byte[HelloInfo.Size];
        hello.Write(payload);
        Send(FrameType.Hello, 0, Environment.TickCount64, payload);
    }

    public void SendAudio(ReadOnlySpan<byte> frame)
        => Send(FrameType.Audio, _seq++, Environment.TickCount64, frame);

    private void Send(FrameType type, ulong seq, long tsMs, ReadOnlySpan<byte> payload)
    {
        var len = payload.Length;
        Span<byte> packet = stackalloc byte[Protocol.HeaderSize + len];
        new FrameHeader(type, 0, seq, unchecked((uint)tsMs), (ushort)len).Write(packet);
        payload.CopyTo(packet[Protocol.HeaderSize..]);
        try { _udp.Send(packet, _ep); }
        catch (SocketException) { /* 目标暂不可达时不要打断采集 */ }
    }

    public static void SendControl(UdpClient udp, IPEndPoint ep, FrameType type, ulong seq, uint ts, ReadOnlySpan<byte> payload)
    {
        Span<byte> packet = stackalloc byte[Protocol.HeaderSize + payload.Length];
        new FrameHeader(type, 0, seq, ts, (ushort)payload.Length).Write(packet);
        payload.CopyTo(packet[Protocol.HeaderSize..]);
        try { udp.Send(packet, ep); } catch (SocketException) { }
    }
}
