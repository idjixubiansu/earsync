package dev.earsync.receiver;

import android.content.ContentResolver;
import android.content.ContentValues;
import android.content.Context;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioRecord;
import android.media.AudioTrack;
import android.media.MediaRecorder;
import android.net.Uri;
import android.os.Build;
import android.os.Environment;
import android.provider.MediaStore;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.util.ArrayList;
import java.util.List;

/**
 * 手机端自测：量"App 把声音交给系统"到"耳机里真的发出声"这段有多长。
 *
 * v5：录到的声音已经能看见（峰值 8611），但 100ms 粗格子看不准。
 *     这一版改成 1kHz 窄带能量（Goertzel，5ms 一格），再对所有"哒声时刻 × 检出峰"做
 *     共识投票（Hough）：真实延迟会在同一处反复对上，噪声不会。最后逐个报 emit→heard。
 */
public final class SelfTest {

    public interface Callback { void onResult(String text); }

    private static final int RATE = 48000;
    private static final int CLICK_MS = 30;
    private static final int[] CLICK_AT_MS = {1200, 1550, 2150, 2900, 3600};
    private static final int TOTAL_MS = 4400;
    private static final int CLICKS = CLICK_AT_MS.length;
    private static final double TONE_HZ = 1000.0;

    public static void run(Context ctx, Callback cb) {
        new Thread(() -> {
            String text;
            try {
                text = measure(ctx);
            } catch (Throwable e) {
                text = "自测失败: " + e;
            }
            cb.onResult(text);
        }, "selftest").start();
    }

    private static String measure(Context ctx) throws Exception {
        int minRec = AudioRecord.getMinBufferSize(RATE, AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT);
        final AudioRecord rec = openRecorder(Math.max(minRec * 4, RATE));

        int minPlay = AudioTrack.getMinBufferSize(RATE, AudioFormat.CHANNEL_OUT_STEREO,
                AudioFormat.ENCODING_PCM_16BIT);
        AudioTrack trk = new AudioTrack.Builder()
                .setAudioAttributes(new AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
                .setAudioFormat(new AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(RATE)
                        .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).build())
                .setBufferSizeInBytes(Math.max(minPlay, RATE / 2))
                .setTransferMode(AudioTrack.MODE_STREAM)
                .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
                .build();

        int totalFrames = TOTAL_MS * RATE / 1000;
        short[] pcm = new short[totalFrames * 2];
        int clickFrames = CLICK_MS * RATE / 1000;
        for (int c = 0; c < CLICKS; c++) {
            long start = (long) CLICK_AT_MS[c] * RATE / 1000;
            for (int i = 0; i < clickFrames && start + i < totalFrames; i++) {
                short v = (short) (Math.sin(2 * Math.PI * TONE_HZ * i / RATE) * 32000);
                pcm[(int) (start + i) * 2] = v;
                pcm[(int) (start + i) * 2 + 1] = v;
            }
        }

        final short[] recordBuf = new short[totalFrames + RATE];
        final int[] recorded = new int[1];

        trk.play();
        rec.startRecording();

        Thread writer = new Thread(() -> {
            int offset = 0;
            while (offset < pcm.length) {
                int n = Math.min(1920, pcm.length - offset);
                trk.write(pcm, offset, n);
                offset += n;
            }
        }, "st-writer");

        Thread reader = new Thread(() -> {
            int chunk = RATE / 50;
            int filled = 0;
            while (filled + chunk <= recordBuf.length) {
                int n = rec.read(recordBuf, filled, chunk);
                if (n <= 0) break;
                filled += n;
            }
            recorded[0] = filled;
        }, "st-reader");

        reader.start();
        writer.start();

        long endAt = System.nanoTime() + (long) (TOTAL_MS + 500) * 1_000_000L;
        while (System.nanoTime() < endAt) Thread.sleep(10);

        writer.join();
        try { rec.stop(); } catch (Throwable ignored) { }
        try { trk.stop(); trk.release(); } catch (Throwable ignored) { }
        try { rec.release(); } catch (Throwable ignored) { }
        reader.join();

        int n = recorded[0];
        if (n < RATE) return "自测失败：录音太短（" + n + " 帧）";

        short[] raw = new short[n];
        System.arraycopy(recordBuf, 0, raw, 0, n);
        float peak = 0;
        for (short s : raw) peak = Math.max(peak, Math.abs(s));

        StringBuilder sb = new StringBuilder("自测 v5：\n");
        sb.append(String.format("录音 %.2f 秒，峰值 %d\n", n / (double) RATE, Math.round(peak)));
        if (peak < 500) return sb + "录音太轻，麦克风没收到（峰值 " + Math.round(peak) + "）";

        // 1kHz 窄带能量，5ms 一格
        int hop = RATE / 200;
        int win = RATE / 100;
        float[] band = new float[Math.max(0, (n - win) / hop)];
        double w = 2 * Math.PI * TONE_HZ / RATE;
        double coeff = 2 * Math.cos(w);
        for (int i = 0; i < band.length; i++) {
            double s1 = 0, s2 = 0;
            int base = i * hop;
            for (int k = 0; k < win; k++) {
                double s0 = raw[base + k] + coeff * s1 - s2;
                s2 = s1;
                s1 = s0;
            }
            band[i] = (float) Math.sqrt(Math.max(0, s1 * s1 + s2 * s2 - coeff * s1 * s2)) / win;
        }
        float bandMax = 0;
        for (float v : band) bandMax = Math.max(bandMax, v);
        if (bandMax < 1) return sb + "1kHz 分量太弱，没听出我们的哒声";

        // 找峰：10ms 内局部最大，间隔 ≥300ms，取前 8 个
        List<Integer> peaksMs = new ArrayList<>();
        List<Float> peakVal = new ArrayList<>();
        int lastMs = -5000;
        for (int i = 1; i < band.length - 1; i++) {
            float v = band[i];
            if (v < bandMax * 0.25f) continue;
            if (v < band[i - 1] || v < band[i + 1]) continue;
            int ms = i * hop * 1000 / RATE;
            if (ms - lastMs < 300) continue;

            peaksMs.add(ms);
            peakVal.add(v);
            lastMs = ms;
            if (peaksMs.size() >= 8) break;
        }
        sb.append("检出 1kHz 峰：");
        for (int p : peaksMs) sb.append(p).append(' ');
        sb.append('\n');

        // 共识投票：真实延迟会让多个"哒声时刻"与多个峰同时对上
        int bestD = -1, bestVotes = 0;
        for (int d = 0; d <= 900; d += 5) {
            int votes = 0;
            for (int c = 0; c < CLICKS; c++) {
                int target = CLICK_AT_MS[c] + d;
                for (int p : peaksMs) {
                    if (Math.abs(p - target) <= 40) { votes++; break; }
                }
            }
            if (votes > bestVotes) { bestVotes = votes; bestD = d; }
        }
        sb.append(String.format("一致延迟 %d ms（%d/%d 个哒声对上）\n", bestD, bestVotes, CLICKS));
        for (int c = 0; c < CLICKS; c++) {
            int target = CLICK_AT_MS[c] + bestD;
            int found = -1;
            for (int p : peaksMs) {
                if (Math.abs(p - target) <= 80) { found = p; break; }
            }
            sb.append(String.format("  第%d下 %dms → %s\n", c + 1, CLICK_AT_MS[c],
                    found < 0 ? "没听到" : (found + "ms（+") + (found - CLICK_AT_MS[c]) + "ms）"));
        }

        sb.append(saveWav(ctx, raw, n));
        return sb.toString();
    }

    /**
     * 双声自测：电脑一边外放、一边把同一段声音推过来，手机录 8 秒。
     * 录音里每次响都会出现"两个声音"——先到的走空气直达，后到的绕了一圈。
     * 两者间隔就是 PC 出声 → 你从耳机听到 的总延迟，不需要任何一端对时。
     */
    public static void runDouble(Context ctx, Callback cb) {
        new Thread(() -> {
            try {
                cb.onResult(recordPairs(ctx));
            } catch (Throwable e) {
                cb.onResult("双声自测失败: " + e);
            }
        }).start();
    }

    private static String recordPairs(Context ctx) throws Exception {
        int minRec = AudioRecord.getMinBufferSize(RATE, AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT);
        AudioRecord rec = openRecorder(Math.max(minRec * 4, RATE));
        int total = 8 * RATE;
        short[] buf = new short[total];
        int got = 0;
        rec.startRecording();
        while (got < total) {
            int n = rec.read(buf, got, total - got);
            if (n <= 0) break;
            got += n;
        }
        rec.stop();
        rec.release();

        int hop = RATE / 1000;
        int win = hop * 2;
        int frames = got / hop;
        double[] env = new double[frames];
        for (int i = 0; i < frames; i++) {
            int s = i * hop;
            int e = Math.min(s + win, got);
            double sum = 0;
            for (int k = s; k < e; k++) sum += (double) buf[k] * buf[k];
            env[i] = Math.sqrt(sum / Math.max(1, e - s));
        }
        double peak = 0;
        for (double v : env) peak = Math.max(peak, v);
        if (peak < 40) {
            return "双声自测：录音太轻（峰值 " + (int) peak + "），把电脑音量调大些再来一次";
        }

        java.util.ArrayList<Integer> on = new java.util.ArrayList<>();
        int last = -1000;
        double th = 0.18 * peak;
        for (int i = 1; i < frames; i++) {
            if (env[i] > th && env[i - 1] <= th && i - last >= 120) { on.add(i); last = i; }
        }

        StringBuilder sb = new StringBuilder();
        sb.append("双声自测：录音 ").append(String.format(java.util.Locale.US, "%.2f", got / (double) RATE))
          .append(" 秒，峰值 ").append((int) peak).append('\n');
        sb.append("检出 ").append(on.size()).append(" 处声音（ms）：");
        for (int i = 0; i < on.size() && i < 24; i++) sb.append(on.get(i)).append(i + 1 < Math.min(on.size(), 24) ? " " : "");
        sb.append('\n');

        java.util.ArrayList<Integer> gaps = new java.util.ArrayList<>();
        for (int i = 0; i + 1 < on.size(); i++) {
            int g = on.get(i + 1) - on.get(i);
            if (g >= 60 && g <= 3000) gaps.add(g);
        }
        if (gaps.isEmpty()) {
            sb.append("没找到成对的「直达声 + 耳机声」，确认电脑和耳机同时出声");
            return sb.toString();
        }
        java.util.Collections.sort(gaps);
        int med = gaps.get(gaps.size() / 2);
        sb.append("两声间隔（ms）：");
        for (int i = 0; i < gaps.size() && i < 12; i++) sb.append(gaps.get(i)).append(' ');
        sb.append("\n中位数 ").append(med).append(" ms ← PC 出声到你从耳机听到的总延迟");
        return sb.toString();
    }
    private static AudioRecord openRecorder(int bufBytes) {
        try {
            AudioRecord r = new AudioRecord(MediaRecorder.AudioSource.MIC, RATE,
                    AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, bufBytes);
            if (r.getState() == AudioRecord.STATE_INITIALIZED) return r;
            r.release();
        } catch (Throwable ignored) { }
        return new AudioRecord(MediaRecorder.AudioSource.VOICE_RECOGNITION, RATE,
                AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT, bufBytes);
    }

    private static String saveWav(Context ctx, short[] data, int n) {
        byte[] pcm = new byte[n * 2];
        for (int i = 0; i < n; i++) {
            pcm[i * 2] = (byte) (data[i] & 0xFF);
            pcm[i * 2 + 1] = (byte) ((data[i] >> 8) & 0xFF);
        }
        byte[] header = wavHeader(n * 2);
        byte[] all = new byte[header.length + pcm.length];
        System.arraycopy(header, 0, all, 0, header.length);
        System.arraycopy(pcm, 0, all, header.length, pcm.length);

        try {
            ContentValues v = new ContentValues();
            v.put(MediaStore.MediaColumns.DISPLAY_NAME, "earsync-selftest.wav");
            v.put(MediaStore.MediaColumns.MIME_TYPE, "audio/wav");
            if (Build.VERSION.SDK_INT >= 29) {
                v.put(MediaStore.MediaColumns.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS);
            }
            ContentResolver cr = ctx.getContentResolver();
            Uri uri = cr.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, v);
            if (uri != null) {
                OutputStream os = cr.openOutputStream(uri);
                if (os != null) {
                    os.write(all);
                    os.close();
                    return "录音已存：下载/earsync-selftest.wav\n";
                }
            }
        } catch (Throwable ignored) { }

        try {
            File dir = ctx.getExternalFilesDir(null);
            File f = new File(dir, "selftest.wav");
            FileOutputStream fos = new FileOutputStream(f);
            fos.write(all);
            fos.close();
            return "录音已存：" + f.getAbsolutePath() + "\n";
        } catch (IOException e) {
            return "存录音失败: " + e + "\n";
        }
    }

    private static byte[] wavHeader(int dataBytes) {
        byte[] h = new byte[44];
        java.nio.ByteBuffer b = java.nio.ByteBuffer.wrap(h).order(java.nio.ByteOrder.LITTLE_ENDIAN);
        b.put("RIFF".getBytes());
        b.putInt(36 + dataBytes);
        b.put("WAVE".getBytes());
        b.put("fmt ".getBytes());
        b.putInt(16);
        b.putShort((short) 1);
        b.putShort((short) 1);
        b.putInt(RATE);
        b.putInt(RATE * 2);
        b.putShort((short) 2);
        b.putShort((short) 16);
        b.put("data".getBytes());
        b.putInt(dataBytes);
        return h;
    }
}
