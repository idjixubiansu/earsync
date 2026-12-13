package dev.earsync.receiver;

/** M1 线格式，与 windows/src/EarSync.Core/Protocol.cs 保持一致。 */
final class Protocol {
    static final int HEADER_SIZE = 16;
    static final int FRAME_MS = 20;
    static final long MAGIC = 0x31595345L; // "ESY1"

    static final int TYPE_HELLO = 1;
    static final int TYPE_AUDIO = 2;
    static final int TYPE_PING = 3;
    static final int TYPE_PONG = 4;
    /** 手机 -> PC 的回传统计：fps(u16) buffered(u16) underrun(u16) gap(u16)，共 8 字节 */
    static final int TYPE_STATS = 5;
    static final int STATS_SIZE = 16;   // fps,buf,underrun,lost,written,blocked,target,realunder

    private Protocol() {}

    static final class Header {
        int type;
        int flags;
        long seq;
        long tsMs;   // 发送端单调时钟，单位 ms
        int length;

        static Header parse(byte[] b, int off) {
            if (off + HEADER_SIZE > b.length) return null;
            Header h = new Header();
            h.type = b[off] & 0xFF;
            h.flags = b[off + 1] & 0xFF;
            h.seq = readLongLE(b, off + 2);
            h.tsMs = readIntLE(b, off + 10) & 0xFFFFFFFFL;
            h.length = readShortLE(b, off + 14);
            if (h.length < 0 || h.length > 4000) return null;
            return h;
        }
    }

    static final class Hello {
        long magic;
        int sampleRate;
        int channels;
        int format;

        static Hello parse(byte[] b, int off) {
            if (off + 10 > b.length) return null;
            Hello h = new Hello();
            h.magic = readIntLE(b, off) & 0xFFFFFFFFL;
            h.sampleRate = readIntLE(b, off + 4);
            h.channels = b[off + 8] & 0xFF;
            h.format = b[off + 9] & 0xFF;
            return h;
        }
    }

    private static long readLongLE(byte[] b, int o) {
        return (b[o] & 0xFFL) | (b[o + 1] & 0xFFL) << 8 | (b[o + 2] & 0xFFL) << 16
                | (b[o + 3] & 0xFFL) << 24 | (b[o + 4] & 0xFFL) << 32 | (b[o + 5] & 0xFFL) << 40
                | (b[o + 6] & 0xFFL) << 48 | (b[o + 7] & 0xFFL) << 56;
    }

    private static int readIntLE(byte[] b, int o) {
        return (b[o] & 0xFF) | (b[o + 1] & 0xFF) << 8 | (b[o + 2] & 0xFF) << 16 | (b[o + 3] & 0xFF) << 24;
    }

    private static int readShortLE(byte[] b, int o) {
        return (b[o] & 0xFF) | (b[o + 1] & 0xFF) << 8;
    }

    static void writeHeader(byte[] b, int type, long seq, long tsMs) {
        b[0] = (byte) type;
        b[1] = 0;
        for (int i = 0; i < 8; i++) b[2 + i] = (byte) (seq >>> (8 * i));
        int ts = (int) tsMs;
        for (int i = 0; i < 4; i++) b[10 + i] = (byte) (ts >>> (8 * i));
        b[14] = 0;
        b[15] = 0;
    }

    static void writeHeader(byte[] b, int type, long seq, long tsMs, int len) {
        writeHeader(b, type, seq, tsMs);
        b[14] = (byte) len;
        b[15] = (byte) (len >>> 8);
    }

    static void writeShortLE(byte[] b, int o, int v) {
        b[o] = (byte) v;
        b[o + 1] = (byte) (v >>> 8);
    }
}
