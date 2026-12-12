using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using EarSync.Core;

namespace EarSync.Pc;

/// <summary>
/// 端到端延迟实测工具。
///
/// 两个信号刻意用不同频率，就是为了让麦克风能分开它们：
///   · 1kHz 脉冲：电脑扬声器直接外放 —— 这是"时间基准"，离麦克风只有几十厘米，延迟可忽略
///   · 3kHz 脉冲：只走网络（PC -> 手机 -> 蓝牙耳机 -> 空气）—— 这是被测链路
/// 因为 1kHz 从不进网络、3kHz 也不从扬声器外放，录音里两个频段的峰不会互相污染，
/// 用各自的匹配滤波器取峰，把每个 1kHz 峰和它后面最近的 3kHz 峰配对，时间差就是端到端延迟。
/// 全程只用一只麦克风的时钟，所以不需要两端对时。
/// </summary>
internal static class Measure
{
    private const int Rate = 48000;
    private const int BurstMs = 40;
    private const int PeriodMs = 2000;
    private const double RefHz = 1000;    // 外放基准
    private const double NetHz = 3000;    // 走网络的那一路

    public static int Run(Dictionary<string, string?> opts)
    {
        var ep = Program.ParseEndpoint(opts, "to");
        string? device = opts.TryGetValue("device", out var dv) ? dv : null;
        int rounds = opts.TryGetValue("rounds", out var r) && int.TryParse(r, out var n) ? n : 6;

        var render = FindRender(device) ?? throw new ArgumentException("找不到播放端点");
        string? micMatch = opts.TryGetValue("mic", out var mm) ? mm : null;
        var micDev = FindCapture(micMatch) ?? throw new ArgumentException("找不到麦克风");
        float origVol = render.AudioEndpointVolume.MasterVolumeLevelScalar;
        bool origMute = render.AudioEndpointVolume.Mute;
        render.AudioEndpointVolume.Mute = false;
        render.AudioEndpointVolume.MasterVolumeLevelScalar = 0.85f;
        Console.WriteLine($"[measure] 外放基准: {render.FriendlyName}（音量 {origVol * 100:F0}% -> 85%，静音 {origMute} -> 否）");
        try
        {
            var vol = micDev.AudioEndpointVolume;
            Console.WriteLine($"[measure] 麦克风: 音量 {vol.MasterVolumeLevelScalar * 100:F0}%  静音={vol.Mute}  混音格式={micDev.AudioClient.MixFormat}");
            vol.Mute = false;
            vol.MasterVolumeLevelScalar = 1f;
        }
        catch (Exception ex) { Console.WriteLine($"[measure] 麦克风信息读取失败: {ex.Message}"); }
        Console.WriteLine($"[measure] 录音设备: {micDev.FriendlyName}");
        Console.WriteLine($"[measure] {rounds} 轮 × {PeriodMs}ms：请戴着耳机，别出声，约 {(rounds * PeriodMs) / 1000 + 3} 秒");

        var refClick = BuildBurst(RefHz);
        if (opts.ContainsKey("loopcheck"))
        {
            using var en = new MMDeviceEnumerator();
            var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            Console.WriteLine($"[measure] 系统默认播放设备: {def.FriendlyName}");
            int rc = LoopCheck(def, refClick);
            Console.WriteLine($"[measure] 指定端点(扬声器)也测一遍:");
            return LoopCheck(render, refClick);
        }
        var netClick = BuildBurst(NetHz);

        // 网络推流源：自己按 20ms 节奏发 3kHz 脉冲（不采集系统声音，保证只有 3kHz 走到手机）
        var net = new BurstNetSource(netClick);
        using var udp = new System.Net.Sockets.UdpClient();
        udp.Client.SendBufferSize = 64 * 1024;
        udp.Client.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        var sender = new FrameSender(udp, ep);
        sender.SendHello(net.Hello);

        var stats = new Program.PhoneStats();
        var pingSent = new System.Collections.Concurrent.ConcurrentDictionary<long, long>();
        using var cts = new CancellationTokenSource();
        new Thread(() => Program.ListenReplies(udp, cts.Token, stats, pingSent)) { IsBackground = true }.Start();
        new Thread(() => Program.PingLoop(udp, ep, cts.Token, pingSent)) { IsBackground = true }.Start();
        Thread.Sleep(600);
        Console.WriteLine(stats.Describe());

        int sent = 0;
        net.FrameReady += f => { sender.SendAudio(f); Interlocked.Increment(ref sent); };

        // 先开录音，再同时开"外放基准"和"网络脉冲"
        using var mic = new WasapiCapture(micDev);
        var rec = new List<float>();
        var gate = new object();
        mic.DataAvailable += (_, e) => { lock (gate) AppendMono(rec, e.Buffer, e.BytesRecorded, mic.WaveFormat); };
        mic.StartRecording();
        Thread.Sleep(300);

        var sw = Stopwatch.StartNew();
        net.Start(sw);
        using (var wo = new WasapiOut(render, AudioClientShareMode.Shared, true, 30))
        {
            wo.Init(new RefProvider(refClick, sw, rounds * PeriodMs + 500));
            wo.Play();
            Thread.Sleep(rounds * PeriodMs + 800);
            wo.Stop();
            render.AudioEndpointVolume.MasterVolumeLevelScalar = origVol;
            render.AudioEndpointVolume.Mute = origMute;
        }
        net.Stop();
        Thread.Sleep(600);
        mic.StopRecording();

        float[] samples;
        lock (gate) samples = rec.ToArray();
        float peak = 0;
        foreach (var v in samples) { float a = Math.Abs(v); if (a > peak) peak = a; }
        Console.WriteLine($"[measure] 录音 {(double)samples.Length / mic.WaveFormat.SampleRate:F1}s，发往手机 {sent} 帧，录音峰值 {peak:F4}");
        DumpWav(Path.Combine(AppContext.BaseDirectory, "measure_rec.wav"), samples, mic.WaveFormat.SampleRate);

        var (refs, nets) = Detect(samples, mic.WaveFormat.SampleRate, stats);
        Console.WriteLine($"[measure] 基准峰 {refs.Count} 个，被测峰 {nets.Count} 个");
        Report(refs, nets, mic.WaveFormat.SampleRate);
        return 0;
    }

    private static void Report(List<int> refs, List<int> nets, int rate)
    {
        if (refs.Count == 0 || nets.Count == 0)
        {
            Console.WriteLine("[measure] 缺少一路信号：");
            Console.WriteLine($"          基准(1kHz)={refs.Count} 被测(3kHz)={nets.Count}");
            Console.WriteLine("          基准少 -> 扬声器音量太低或被静音；被测少 -> 耳机没在响/手机没收到。");
            return;
        }

        var deltas = new List<double>();
        int j = 0;
        foreach (var r in refs)
        {
            while (j < nets.Count && nets[j] < r + rate * 10 / 1000) j++;   // 至少 10ms 之后才算被测峰
            if (j >= nets.Count) break;
            double d = (nets[j] - r) * 1000.0 / rate;
            if (d > 10 && d < 1500)
            {
                deltas.Add(d);
                Console.WriteLine($"[measure] 基准 {r,8} -> 被测 {nets[j],8}   = {d,7:F1} ms");
                j++;
            }
        }

        if (deltas.Count == 0)
        {
            Console.WriteLine("[measure] 没有配对成功：被测峰总是落在基准峰之前，可能 3kHz 那条路根本没响。");
            return;
        }
        deltas.Sort();
        double med = deltas[deltas.Count / 2];
        double p10 = deltas[Math.Max(0, (int)(deltas.Count * 0.1))];
        double p90 = deltas[Math.Min(deltas.Count - 1, (int)(deltas.Count * 0.9))];
        Console.WriteLine();
        Console.WriteLine($"[measure] 端到端延迟  中位数 {med:F0} ms   (10%: {p10:F0}  90%: {p90:F0}, 共 {deltas.Count} 组)");
    }

    /// <summary>自检：把同样的脉冲放给扬声器，同时用 WASAPI 环回录这个端点，确认渲染端真的有声音。</summary>
    private static int LoopCheck(MMDevice render, short[] click)
    {
        Console.WriteLine("[measure] 环回自检：录扬声器端点的环回输出（不经过空气和麦克风）");
        using var cap = new WasapiLoopbackCapture(render);
        var rec = new List<float>();
        var gate = new object();
        cap.DataAvailable += (_, e) => { lock (gate) AppendMono(rec, e.Buffer, e.BytesRecorded, cap.WaveFormat); };
        cap.StartRecording();
        Thread.Sleep(200);

        var prov = new RefProvider(click, Stopwatch.StartNew(), 4000);
        Console.WriteLine("[measure] 方式A: WASAPI 直推");
        using (var wo = new WasapiOut(render, AudioClientShareMode.Shared, false, 60))
        {
            wo.Init(prov);
            wo.Play();
            Thread.Sleep(1500);
            Console.WriteLine($"[measure]   PlaybackState={wo.PlaybackState}");
            Thread.Sleep(2500);
            wo.Stop();
        }
        Thread.Sleep(300);
        int mid = rec.Count;
        Console.WriteLine("[measure] 方式B: WaveOutEvent (WinMM)");
        using (var wo2 = new WaveOutEvent())
        {
            wo2.Init(new RefProvider(click, Stopwatch.StartNew(), 3000));
            wo2.Play();
            Thread.Sleep(3000);
            wo2.Stop();
        }
        Thread.Sleep(300);
        cap.StopRecording();
        float[] s;
        lock (gate) s = rec.ToArray();
        float peak = 0; foreach (var v in s) { float a = Math.Abs(v); if (a > peak) peak = a; }
        float peakA = 0, peakB = 0;
        for (int i = 0; i < s.Length; i++) { float a = Math.Abs(s[i]); if (i < mid) { if (a > peakA) peakA = a; } else { if (a > peakB) peakB = a; } }
        Console.WriteLine($"[measure] 环回峰值 A(WASAPI)={peakA:F4}  B(WinMM)={peakB:F4}");
        var (refs, nets) = Detect(s, cap.WaveFormat.SampleRate, new Program.PhoneStats());
        Console.WriteLine($"[measure] 环回录音 {s.Length / (double)cap.WaveFormat.SampleRate:F1}s，峰值 {peak:F4}，1kHz 峰 {refs.Count} 个");
        DumpWav(Path.Combine(AppContext.BaseDirectory, "loopcheck.wav"), s, cap.WaveFormat.SampleRate);
        return 0;
    }
    private static void DumpWav(string path, float[] samples, int rate)
    {
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        int dataBytes = samples.Length * 2;
        w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
        w.Write(36 + dataBytes);
        w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E', (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
        w.Write(dataBytes);
        foreach (var s in samples)
        {
            short v = (short)Math.Clamp(s * 32767, short.MinValue, short.MaxValue);
            w.Write(v);
        }
    }

    /// <summary>用 Goertzel 在 1kHz / 3kHz 两个频点上取能量包络，再各自找峰。</summary>
    private static (List<int> refs, List<int> nets) Detect(float[] rec, int rate, Program.PhoneStats stats)
    {
        int win = rate / 20;     // 50ms 窗
        int hop = rate / 200;    // 5ms 步进
        int kRef = (int)Math.Round(RefHz * win / rate);
        int kNet = (int)Math.Round(NetHz * win / rate);
        int hops = Math.Max(0, (rec.Length - win) / hop);
        var envR = new double[hops];
        var envN = new double[hops];
        double maxR = 0, maxN = 0;
        for (int h = 0; h < hops; h++)
        {
            envR[h] = Goertzel(rec, h * hop, win, kRef);
            envN[h] = Goertzel(rec, h * hop, win, kNet);
            if (envR[h] > maxR) maxR = envR[h];
            if (envN[h] > maxN) maxN = envN[h];
        }
        Console.WriteLine(stats.Describe());
        Console.WriteLine($"[measure] 包络峰值 1kHz={maxR:F4} 3kHz={maxN:F4}");
        return (PickPeaks(envR, maxR, hop, rate), PickPeaks(envN, maxN, hop, rate));
    }

    private static double Goertzel(float[] x, int start, int n, int k)
    {
        double w = 2 * Math.PI * k / n;
        double cw = Math.Cos(w), sw = Math.Sin(w), coeff = 2 * cw;
        double s1 = 0, s2 = 0;
        for (int i = 0; i < n; i++)
        {
            double hann = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
            double s0 = x[start + i] * hann + coeff * s1 - s2;
            s2 = s1; s1 = s0;
        }
        double real = s1 - s2 * cw, imag = s2 * sw;
        return Math.Sqrt(real * real + imag * imag) * 2 / n;
    }

    /// <summary>包络找峰：阈值 0.35×峰值，300ms 内只留最强的一个。</summary>
    private static List<int> PickPeaks(double[] env, double max, int hop, int rate)
    {
        var peaks = new List<int>();
        if (env.Length == 0 || max <= 1e-9) return peaks;
        double thr = max * 0.35;
        int minGap = 300 * rate / 1000 / hop;
        int best = -1;
        double bestVal = 0;
        for (int i = 0; i < env.Length; i++)
        {
            bool isPeak = env[i] >= thr
                && (i == 0 || env[i] >= env[i - 1])
                && (i == env.Length - 1 || env[i] >= env[i + 1]);
            if (!isPeak) continue;
            if (best >= 0 && i - best < minGap)
            {
                if (env[i] > bestVal) { best = i; bestVal = env[i]; }
            }
            else
            {
                if (best >= 0) peaks.Add(best * hop);
                best = i; bestVal = env[i];
            }
        }
        if (best >= 0 && (peaks.Count == 0 || peaks[^1] != best * hop)) peaks.Add(best * hop);
        return peaks;
    }
    private static short[] BuildBurst(double hz)
    {
        int n = Rate * BurstMs / 1000;
        var s = new short[n];
        int fade = Rate * 4 / 1000;
        for (int i = 0; i < n; i++)
        {
            double env = Math.Min(1.0, Math.Min(i, n - 1 - i) / (double)fade);
            s[i] = (short)(Math.Sin(2 * Math.PI * hz * i / Rate) * env * 24000);
        }
        return s;
    }

    /// <summary>外放基准：按共享时钟每 PeriodMs 放一个 1kHz 脉冲。</summary>
    private sealed class RefProvider : IWaveProvider
    {
        private readonly short[] _click;
        private readonly Stopwatch _sw;
        private readonly long _totalSamples;
        private long _pos;

        public RefProvider(short[] click, Stopwatch sw, int totalMs)
        {
            _click = click;
            _sw = sw;
            _totalSamples = (long)Rate * totalMs / 1000;
            WaveFormat = new WaveFormat(Rate, 16, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            int frames = count / 4;
            if (_pos >= _totalSamples) return 0;
            if (frames > _totalSamples - _pos) frames = (int)(_totalSamples - _pos);

            for (int i = 0; i < frames; i++)
            {
                long p = _pos + i;
                short v = 0;
                long inPeriod = p % (Rate * PeriodMs / 1000);
                if (inPeriod < _click.Length) v = _click[inPeriod];
                buffer[offset + i * 4] = (byte)v;
                buffer[offset + i * 4 + 1] = (byte)(v >> 8);
                buffer[offset + i * 4 + 2] = (byte)v;
                buffer[offset + i * 4 + 3] = (byte)(v >> 8);
            }
            _pos += frames;
            return frames * 4;
        }
    }

    /// <summary>网络脉冲源：不采集系统声音，自己按 20ms 帧节奏产生 3kHz 脉冲。</summary>
    private sealed class BurstNetSource : SourceBase
    {
        private readonly short[] _click;
        private readonly List<short> _pending = new();
        private Stopwatch? _sw;
        private Thread? _th;
        private volatile bool _run;

        public BurstNetSource(short[] click) => _click = click;

        public override HelloInfo Hello { get; } = new HelloInfo(Protocol.Magic, Rate, 2, HelloInfo.FormatInt16);

        public void Start(Stopwatch sw)
        {
            _sw = sw;
            _run = true;
            _th = new Thread(Loop) { IsBackground = true, Name = "netburst" };
            _th.Start();
        }

        public override void Start() => Start(Stopwatch.StartNew());
        public override void Stop() => _run = false;

        private void Loop()
        {
            long nextMs = 0;
            int frameSamples = Rate / 50;
            while (_run)
            {
                long now = _sw!.ElapsedMilliseconds;
                if (now < nextMs) { Thread.Sleep(2); continue; }
                nextMs += 20;

                var frame = new byte[frameSamples * 4];
                long inPeriod = nextMs - 20;
                inPeriod %= PeriodMs;
                if (inPeriod < BurstMs)
                {
                    int startSample = (int)(inPeriod * Rate / 1000);
                    for (int i = 0; i < frameSamples; i++)
                    {
                        int idx = startSample + i;
                        short v = idx < _click.Length ? _click[idx] : (short)0;
                        frame[i * 4] = (byte)v;
                        frame[i * 4 + 1] = (byte)(v >> 8);
                        frame[i * 4 + 2] = (byte)v;
                        frame[i * 4 + 3] = (byte)(v >> 8);
                    }
                }
                Emit(frame);
            }
        }
    }

    private static MMDevice? FindRender(string? match)
    {
        using var en = new MMDeviceEnumerator();
        var coll = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        for (int i = 0; i < coll.Count; i++)
        {
            var d = coll[i];
            if (string.IsNullOrWhiteSpace(match) || d.FriendlyName.Contains(match, StringComparison.OrdinalIgnoreCase))
                return d;
            d.Dispose();
        }
        return null;
    }

    private static MMDevice? FindCapture(string? match)
    {
        using var en = new MMDeviceEnumerator();
        var coll = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
        for (int i = 0; i < coll.Count; i++)
            Console.WriteLine($"[measure] 采集设备[{i}] {coll[i].FriendlyName}");
        if (!string.IsNullOrWhiteSpace(match))
        {
            for (int i = 0; i < coll.Count; i++)
                if (coll[i].FriendlyName.Contains(match, StringComparison.OrdinalIgnoreCase)) return coll[i];
            return null;
        }
        return en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
    }

    private static void AppendMono(List<float> dst, byte[] buffer, int bytes, WaveFormat fmt)
    {
        int ch = fmt.Channels;
        int bytesPer = Math.Max(1, fmt.BitsPerSample / 8);
        for (int off = 0; off + bytesPer * ch <= bytes; off += bytesPer * ch)
        {
            float v;
            if (fmt.Encoding == WaveFormatEncoding.IeeeFloat) v = BitConverter.ToSingle(buffer, off);
            else if (bytesPer == 2) v = BitConverter.ToInt16(buffer, off) / 32768f;
            else continue;
            dst.Add(v);
        }
    }
}
