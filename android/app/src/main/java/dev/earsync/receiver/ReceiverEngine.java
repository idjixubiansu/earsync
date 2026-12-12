package dev.earsync.receiver;

import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioTrack;
import android.os.SystemClock;
import android.util.Log;

import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.SocketAddress;
import java.util.Map;
import java.util.TreeMap;

/**
 * M1 接收引擎：UDP -> 抖动缓冲 -> AudioTrack。
 *
 * 刻意保持"普通媒体应用"身份：AudioAttributes 用 USAGE_MEDIA / CONTENT_TYPE_MUSIC，
 * 不申请 AudioFocus、不碰通话/提示音串，这样 AudioFlinger 会把它和手机本地音频一起混音，
 * 再统一路由到当前蓝牙耳机。
 */
final class ReceiverEngine {

    interface Listener {
        void onLog(String line);
    }

    private static final String TAG = "EarSync";
    private static final int TARGET_DEPTH = 3;   // 帧（60ms，给时钟漂移留余量）
    private static final int MAX_DEPTH = 8;
    private static final int MAX_PACKET = 4096;

    private final int port;
    private final Listener listener;

    private volatile boolean running;
    private DatagramSocket socket;
    private AudioTrack track;
    private Thread rxThread;
    private Thread playThread;

    private final Object lock = new Object();
    private final java.util.concurrent.atomic.AtomicLong receivedCount = new java.util.concurrent.atomic.AtomicLong();
    private final TreeMap<Long, byte[]> buffer = new TreeMap<>();
    private long nextSeq;
    private boolean primed;
    private int frameBytes;
    private int sampleRate;
    private int channels = 2;

    // 统计（由 UI 线程读取）
    volatile long packetsPerSec;
    volatile int bufferedFrames;
    volatile long lostTotal;
    volatile long underruns;
    volatile long writtenPerSec;
    private int writeErrors;
    volatile long writeBlockedMs;
    private long writtenTotal;
    private long blockedTotal;
    private long lastWritten;
    private long lastBlocked;
    volatile long delayMin = -1;
    volatile long delayNow = -1;
    volatile String remote;

    private long minDelta = Long.MAX_VALUE;

    // 最近一个数据包/控制包的来源，用来把统计回传给 PC 发送端
    private volatile InetAddress peerAddr;
    private volatile int peerPort;

    ReceiverEngine(int port, Listener listener) {
        this.port = port;
        this.listener = listener;
    }

    void start() {
        if (running) return;
        running = true;

        rxThread = new Thread(this::receiveLoop, "rx");
        rxThread.start();

        playThread = new Thread(this::playLoop, "play");
        playThread.start();

        Thread stats = new Thread(this::statsLoop, "stats");
        stats.setDaemon(true);
        stats.start();
    }

    void stop() {
        running = false;
        try { if (socket != null) socket.close(); } catch (Exception ignored) {}
        socket = null;
        synchronized (lock) {
            buffer.clear();
            primed = false;
            lock.notifyAll();
        }
        releaseTrack();
        try { if (rxThread != null) rxThread.join(500); } catch (InterruptedException ignored) {}
        try { if (playThread != null) playThread.join(500); } catch (InterruptedException ignored) {}
        listener.onLog("已停止");
    }

    // ------------------------------------------------------------------ rx

    private void receiveLoop() {
        try {
            DatagramSocket s = new DatagramSocket(null);
            s.setReuseAddress(true);
            s.setReceiveBufferSize(512 * 1024);
            s.bind(new InetSocketAddress(port));
            socket = s;
            listener.onLog("监听 0.0.0.0:" + port + "，等待 PC 发送");

            byte[] buf = new byte[MAX_PACKET];
            DatagramPacket pkt = new DatagramPacket(buf, buf.length);

            while (running && !s.isClosed()) {
                pkt.setLength(buf.length);
                s.receive(pkt);

                Protocol.Header h = Protocol.Header.parse(buf, 0);
                if (h == null) continue;

                long arrival = SystemClock.elapsedRealtime();
                SocketAddress from = pkt.getSocketAddress();
                remote = from.toString();

                switch (h.type) {
                    case Protocol.TYPE_HELLO: {
                        Protocol.Hello hello = Protocol.Hello.parse(buf, Protocol.HEADER_SIZE);
                        if (hello != null && hello.magic == Protocol.MAGIC) {
                            setupAudio(hello.sampleRate, hello.channels);
                            listener.onLog("HELLO: " + hello.sampleRate + "Hz/" + hello.channels + "ch 来自 " + from);
                        }
                        break;
                    }
                    case Protocol.TYPE_AUDIO: {
                        if (frameBytes <= 0 || h.length != frameBytes) break;
                        if (from instanceof InetSocketAddress isa) { peerAddr = isa.getAddress(); peerPort = isa.getPort(); }
                        long delta = arrival - h.tsMs;
                        if (delta < minDelta) minDelta = delta;
                        delayNow = delta - minDelta;
                        if (delayMin < 0 || delayNow < delayMin) delayMin = delayNow;

                        byte[] data = new byte[h.length];
                        System.arraycopy(buf, Protocol.HEADER_SIZE, data, 0, h.length);
                        receivedCount.incrementAndGet();
                        push(h.seq, data);
                        break;
                    }
                    case Protocol.TYPE_PING: {
                        if (from instanceof InetSocketAddress isa) { peerAddr = isa.getAddress(); peerPort = isa.getPort(); }
                        byte[] out = new byte[Protocol.HEADER_SIZE];
                        Protocol.writeHeader(out, Protocol.TYPE_PONG, h.seq, SystemClock.elapsedRealtime());
                        try { s.send(new DatagramPacket(out, out.length, from)); } catch (IOException ignored) {}
                        break;
                    }
                    default:
                        break;
                }
            }
        } catch (IOException e) {
            if (running) listener.onLog("网络错误: " + e.getMessage());
        } catch (Throwable t) {
            Log.e(TAG, "rx crashed", t);
            listener.onLog("接收线程异常: " + t);
        }
    }

    private void setupAudio(int rate, int ch) {
        if (track != null && rate == sampleRate && ch == channels) return;
        releaseTrack();

        sampleRate = rate;
        channels = ch;
        frameBytes = rate / 50 * ch * 2;

        // 低延迟要点：AudioTrack 自己的缓冲要尽量小，否则会和抖动缓冲叠加成双重延迟
        int minBuf = AudioTrack.getMinBufferSize(rate,
                ch == 2 ? AudioFormat.CHANNEL_OUT_STEREO : AudioFormat.CHANNEL_OUT_MONO,
                AudioFormat.ENCODING_PCM_16BIT);
        int bufBytes = Math.max(minBuf, frameBytes * 2);
        AudioAttributes attrs = new AudioAttributes.Builder()
                .setUsage(AudioAttributes.USAGE_MEDIA)
                .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                .build();
        AudioFormat format = new AudioFormat.Builder()
                .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                .setSampleRate(rate)
                .setChannelMask(ch == 2 ? AudioFormat.CHANNEL_OUT_STEREO : AudioFormat.CHANNEL_OUT_MONO)
                .build();

        track = new AudioTrack.Builder()
                .setAudioAttributes(attrs)
                .setAudioFormat(format)
                .setBufferSizeInBytes(bufBytes)
                .setTransferMode(AudioTrack.MODE_STREAM)
                .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
                .build();
        track.play();

        synchronized (lock) {
            buffer.clear();
            primed = false;
        }
        listener.onLog("AudioTrack 就绪: " + rate + "Hz/" + ch + "ch, buffer=" + bufBytes + "B");
    }

    private void releaseTrack() {
        if (track != null) {
            try { track.pause(); } catch (Exception ignored) {}
            try { track.flush(); } catch (Exception ignored) {}
            try { track.release(); } catch (Exception ignored) {}
            track = null;
        }
        frameBytes = 0;
    }

    // -------------------------------------------------------------- buffer

    private void push(long seq, byte[] data) {
        synchronized (lock) {
            if (primed && seq < nextSeq) {
                if (nextSeq - seq > 100) {
                    // 发送端重启：序号大幅回退。必须重新对齐，否则新序号永远被当成迟到帧丢掉
                    buffer.clear();
                    primed = false;
                    nextSeq = seq;
                    listener.onLog("检测到发送端重启，序号已重新对齐");
                } else {
                    return;                     // 迟到帧
                }
            }
            if (buffer.size() >= MAX_DEPTH && !buffer.containsKey(seq)) {
                Long oldest = buffer.isEmpty() ? null : buffer.firstKey();
                if (oldest != null) buffer.remove(oldest);
                lostTotal++;
            }
            buffer.put(seq, data);

            if (!primed && buffer.size() >= TARGET_DEPTH) {
                trimToTargetLocked();
                primed = true;
            }
            lock.notifyAll();
        }
    }

    /** 阻塞取下一帧；最多等 timeoutMs。返回 null 表示这段时间里真的没有数据。 */
    private byte[] pop(long timeoutMs) {
        synchronized (lock) {
            long deadline = SystemClock.elapsedRealtime() + timeoutMs;
            while (running) {
                if (!primed && buffer.size() >= TARGET_DEPTH) {
                    trimToTargetLocked();
                    primed = true;
                }
                if (primed) {
                    byte[] exact = buffer.remove(nextSeq);
                    if (exact != null) {
                        nextSeq++;
                        return exact;
                    }
                    if (!buffer.isEmpty()) {
                        Long next = buffer.firstKey();
                        if (next != null && next > nextSeq) {
                            long gap = next - nextSeq;
                            if (gap > 100) {
                                nextSeq = next;      // 断流太久：重新对齐，不算丢包
                            } else {
                                lostTotal += gap;
                                nextSeq = next;
                            }
                            nextSeq = next + 1;
                            return buffer.remove(next);
                        }
                    }
                }
                long left = deadline - SystemClock.elapsedRealtime();
                if (left <= 0) return null;
                try {
                    lock.wait(Math.min(20, left));
                } catch (InterruptedException e) {
                    return null;
                }
            }
            return null;
        }
    }

    // -------------------------------------------------------------- playout

    private void playLoop() {
        while (running) {
            AudioTrack t = track;
            int fb = frameBytes;
            if (t == null || fb <= 0) {
                // 自测时抢过录音设备，AudioTrack 可能被系统收走：能重建就重建
                if (sampleRate > 0) {
                    try {
                        setupAudio(sampleRate, channels);
                        listener.onLog("AudioTrack 掉了，已重建");
                    } catch (Throwable e) {
                        listener.onLog("AudioTrack 重建失败: " + e);
                    }
                }
                sleep(200);
                continue;
            }
            byte[] frame = pop(40);
            if (frame == null) {
                // 真的没数据：计数后直接等下一轮，不要写静音帧——写静音会把
                // AudioTrack 灌满，凭空多出几十毫秒的延迟
                underruns++;
                bufferedFrames = bufferSize();
                continue;
            }
            long w0 = SystemClock.elapsedRealtime();
            try {
                t.write(frame, 0, frame.length);       // 阻塞写入，天然按实时速率推进
                writtenTotal++;
            } catch (Exception e) {
                writeErrors++;
                if (writeErrors == 1) listener.onLog("AudioTrack 写入异常: " + e);
                if (writeErrors >= 10) {
                    writeErrors = 0;
                    listener.onLog("AudioTrack 连续写入失败，重建");
                    releaseTrack();
                }
                sleep(10);
            }
            blockedTotal += SystemClock.elapsedRealtime() - w0;
            bufferedFrames = bufferSize();
        }
    }

    private int bufferSize() {
        synchronized (lock) { return buffer.size(); }
    }

    /** 把积压裁到目标深度，并把 nextSeq 对到新的队首。必须在 lock 内调用。 */
    private void trimToTargetLocked() {
        while (buffer.size() > TARGET_DEPTH) {
            Long oldest = buffer.firstKey();
            if (oldest == null) return;
            buffer.remove(oldest);
            lostTotal++;
        }
        Long head = buffer.isEmpty() ? null : buffer.firstKey();
        if (head != null) nextSeq = head;
    }

    /** 丢一帧把延迟拉回来。必须在 lock 外调用。 */
    private void trimOneLocked() {
        synchronized (lock) {
            if (buffer.size() <= TARGET_DEPTH) return;
            Long oldest = buffer.firstKey();
            if (oldest == null) return;
            buffer.remove(oldest);
            lostTotal++;
            if (nextSeq <= oldest) nextSeq = oldest + 1;
        }
    }

    private void statsLoop() {
        long last = 0;
        while (running) {
            sleep(1000);
            long now = receivedCount.get();
            packetsPerSec = now - last;
            last = now;
            writtenPerSec = writtenTotal - lastWritten;
            lastWritten = writtenTotal;
            writeBlockedMs = blockedTotal - lastBlocked;
            lastBlocked = blockedTotal;
            bufferedFrames = bufferSize();
            if (bufferedFrames > TARGET_DEPTH + 1) trimOneLocked();
            sendStats();
        }
    }

    /** 每秒把本机统计回传给 PC，方便在电脑侧看数字，不用一直盯着手机屏幕。 */
    private void sendStats() {
        DatagramSocket s = socket;
        InetAddress addr = peerAddr;
        if (s == null || s.isClosed() || addr == null) return;
        byte[] out = new byte[Protocol.HEADER_SIZE + Protocol.STATS_SIZE];
        Protocol.writeHeader(out, Protocol.TYPE_STATS, 0, SystemClock.elapsedRealtime(), Protocol.STATS_SIZE);
        Protocol.writeShortLE(out, Protocol.HEADER_SIZE, (int) Math.min(65535, packetsPerSec));
        Protocol.writeShortLE(out, Protocol.HEADER_SIZE + 2, Math.min(65535, bufferedFrames));
        Protocol.writeShortLE(out, Protocol.HEADER_SIZE + 4, (int) Math.min(65535, underruns));
        Protocol.writeShortLE(out, Protocol.HEADER_SIZE + 6, (int) Math.min(65535, lostTotal));
        Protocol.writeShortLE(out, Protocol.HEADER_SIZE + 8, (int) Math.min(65535, writtenPerSec));
        Protocol.writeShortLE(out, Protocol.HEADER_SIZE + 10, (int) Math.min(65535, writeBlockedMs));
        try {
            s.send(new DatagramPacket(out, out.length, addr, peerPort));
        } catch (IOException ignored) {
        }
    }

    private static void sleep(long ms) {
        try { Thread.sleep(ms); } catch (InterruptedException ignored) {}
    }
}
