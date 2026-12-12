package dev.earsync.receiver;

import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioTrack;
import android.os.SystemClock;
import android.util.Log;

import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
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
    private static final int TARGET_DEPTH = 3;   // 帧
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
    volatile long delayMin = -1;
    volatile long delayNow = -1;
    volatile String remote;

    private long minDelta = Long.MAX_VALUE;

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

        int bufBytes = frameBytes * 4;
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
            if (primed && seq < nextSeq) {      // 迟到帧
                return;
            }
            if (buffer.size() >= MAX_DEPTH && !buffer.containsKey(seq)) {
                Long oldest = buffer.isEmpty() ? null : buffer.firstKey();
                if (oldest != null) buffer.remove(oldest);
                lostTotal++;
            }
            buffer.put(seq, data);

            if (!primed && buffer.size() >= TARGET_DEPTH) {
                nextSeq = buffer.firstKey();
                primed = true;
            }
            lock.notifyAll();
        }
    }

    private byte[] pop() {
        synchronized (lock) {
            if (!primed) return null;
            byte[] exact = buffer.remove(nextSeq);
            if (exact != null) {
                nextSeq++;
                return exact;
            }
            if (buffer.isEmpty()) {
                underruns++;
                return null;
            }
            Long next = buffer.firstKey();
            if (next > nextSeq) {
                lostTotal += next - nextSeq;
                nextSeq = next;
                byte[] f = buffer.remove(next);
                nextSeq++;
                return f;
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
                sleep(20);
                continue;
            }
            byte[] frame = pop();
            if (frame == null) frame = new byte[fb];   // 欠载补静音，保持节奏
            try {
                t.write(frame, 0, frame.length);       // 阻塞写入，天然按实时速率推进
            } catch (Exception e) {
                sleep(10);
            }
            bufferedFrames = bufferSize();
        }
    }

    private int bufferSize() {
        synchronized (lock) { return buffer.size(); }
    }

    private void statsLoop() {
        long last = 0;
        while (running) {
            sleep(1000);
            long now = receivedCount.get();
            packetsPerSec = now - last;
            last = now;
            bufferedFrames = bufferSize();
        }
    }

    private static void sleep(long ms) {
        try { Thread.sleep(ms); } catch (InterruptedException ignored) {}
    }
}
