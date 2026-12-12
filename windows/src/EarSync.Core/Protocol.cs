using System.Buffers.Binary;

namespace EarSync.Core;

/// <summary>
/// M1 线格式（明文，无加密）。设计文档 §7 的完整版在 M4 才启用 AES-GCM，头部布局保持不变。
///
///  0    1    2..9      10..13     14..15
///  type flags seq(u64) ts_ms(u32) len(u16)
///
/// 全部小端。Payload 紧随其后，长度 = len。
/// </summary>
public static class Protocol
{
    public const byte Version = 1;
    public const int HeaderSize = 16;

    /// <summary>
    /// M1 是裸 PCM：20ms 双声道 16bit = 3840 字节，超过 MTU，会被 IP 分片成 3 个包。
    /// 局域网上可以接受（丢一个分片整帧就废了，但 M1 只验证通路）。M2 换成 Opus 后
    /// 一帧只有 240 字节，这个上限会降回 1200。
    /// </summary>
    public const int MaxPayload = 4000;
    public const int SampleRate = 48000;
    public const byte Channels = 2;
    public const int FrameMs = 20;

    // 48000Hz / 50 = 每帧 960 个采样 = 20ms
    public const int FramesPerPacket = SampleRate / (1000 / FrameMs);
    public const int BytesPerPacket = FramesPerPacket * Channels * sizeof(short);

    public const uint Magic = 0x31595345; // "ESY1" 小端
}

public enum FrameType : byte
{
    Hello = 1,
    Audio = 2,
    Ping = 3,
    Pong = 4,
    Stats = 5,
}

public readonly record struct FrameHeader(FrameType Type, byte Flags, ulong Seq, uint TsMs, ushort Length)
{
    public void Write(Span<byte> dst)
    {
        dst[0] = (byte)Type;
        dst[1] = Flags;
        BinaryPrimitives.WriteUInt64LittleEndian(dst[2..], Seq);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[10..], TsMs);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[14..], Length);
    }

    public static bool TryRead(ReadOnlySpan<byte> src, out FrameHeader header)
    {
        header = default;
        if (src.Length < Protocol.HeaderSize) return false;
        var type = (FrameType)src[0];
        var seq = BinaryPrimitives.ReadUInt64LittleEndian(src[2..]);
        var ts = BinaryPrimitives.ReadUInt32LittleEndian(src[10..]);
        var len = BinaryPrimitives.ReadUInt16LittleEndian(src[14..]);
        if (len > Protocol.MaxPayload) return false;
        header = new FrameHeader(type, src[1], seq, ts, len);
        return true;
    }
}

/// <summary>HELLO 负载：声明发送端的音频格式，接收端据此创建 AudioTrack / 播放器。</summary>
public readonly record struct HelloInfo(uint Magic, uint SampleRate, byte Channels, byte SampleFormat)
{
    public const byte FormatInt16 = 1;
    public const int Size = 10;

    public void Write(Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[4..], SampleRate);
        dst[8] = Channels;
        dst[9] = SampleFormat;
    }

    public static bool TryRead(ReadOnlySpan<byte> src, out HelloInfo info)
    {
        info = default;
        if (src.Length < Size) return false;
        info = new HelloInfo(
            BinaryPrimitives.ReadUInt32LittleEndian(src),
            BinaryPrimitives.ReadUInt32LittleEndian(src[4..]),
            src[8],
            src[9]);
        return info.Magic == Protocol.Magic;
    }
}
