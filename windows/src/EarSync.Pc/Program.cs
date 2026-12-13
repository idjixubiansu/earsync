using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using EarSync.Core;
using NAudio.Wave;

namespace EarSync.Pc;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        var cmd = args[0].ToLowerInvariant();
        var opts = ParseOptions(args.Skip(1));

        try
        {
            return cmd switch
            {
                "list" => Devices(),
            "click" => RunClick(opts),
            "volume" => RunVolume(opts),
                "send" => RunSender(opts),
                "receive" or "recv" => RunReceiver(opts),
                "measure" => Measure.Run(opts),
                _ => Fail($"未知子命令: {cmd}"),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"!! {ex.GetType().Name}: {ex.Message}");
            return 2;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            earsync M1 —— PC 端收发器（裸 PCM，明文，未加密）

              earsync list                          列出音频设备
              earsync send --to 192.168.1.5:5004    采集系统声音并发往手机
              earsync send --to 127.0.0.1:5004 --tone   改发 1kHz 脉冲（测延迟用）
              earsync receive --listen 5004         接收并播放

            选项:
              --to <ip:port>     发送目标
              --listen <port>    接收端口（默认 5004）
              --tone             不采集系统声音，生成 1kHz 脉冲
              --seconds <n>      发送 n 秒后自动退出
            """);
    }

    private static Dictionary<string, string?> ParseOptions(IEnumerable<string> args)
    {
        var d = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var list = args.ToList();
        for (int i = 0; i < list.Count; i++)
        {
            var a = list[i];
            if (!a.StartsWith("--")) continue;
            var key = a[2..];
            if (i + 1 < list.Count && !list[i + 1].StartsWith("--"))
            {
                d[key] = list[i + 1];
                i++;                       // 只吃掉真正的取值，别把下一个开关当值
            }
            else
            {
                d[key] = "1";
            }
        }
        return d;
    }

    private static int Fail(string msg)
    {
        Console.Error.WriteLine(msg);
        return 1;
    }

    /// <summary>
    /// 在默认输出设备上播 1kHz 点击，每 N 毫秒一次。
    /// 加 --record 时同时用默认麦克风录音，自动找"外放声 + 耳机声"这一对，算真实端到端延迟（同一台机器同一个时钟）。
    /// </summary>
    private static int RunClick(Dictionary<string, string?> opts)
    {
        double secs = opts.TryGetValue("seconds", out var s) && double.TryParse(s, out var sv) ? sv : 40;
        int everyMs = opts.TryGetValue("every", out var e) && int.TryParse(e, out var ev) ? ev : 2000;
        bool record = opts.ContainsKey("record");
        const int rate = 48000;
        int total = (int)(secs * rate);
        var pcm = new short[total * 2];
        int burst = rate * 30 / 1000;
        for (long ms = 800; ms < secs * 1000; ms += everyMs)
        {
            int start = (int)(ms * rate / 1000);
            for (int i = 0; i < burst && start + i < total; i++)
            {
                double v = 0.80 * Math.Sin(2 * Math.PI * 1000.0 * i / rate) * (1.0 - (double)i / burst);
                short s16 = (short)(v * 32767);
                pcm[(start + i) * 2] = s16;
                pcm[(start + i) * 2 + 1] = s16;
            }
        }
        var bytes = new byte[pcm.Length * 2];
        Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
        var wp = new NAudio.Wave.BufferedWaveProvider(new NAudio.Wave.WaveFormat(rate, 16, 2))
        {
            DiscardOnBufferOverflow = true,
            BufferDuration = TimeSpan.FromSeconds(secs + 2),
        };
        wp.AddSamples(bytes, 0, bytes.Length);

        using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();

        // 录音（默认麦克风，WaveInEvent 走 WinMM，稳定且不受 WASAPI 端点状态影响）
        var mono = new List<float>();
        int micRate = 16000;
        NAudio.Wave.WaveInEvent? cap = null;
        if (record)
        {
            cap = new NAudio.Wave.WaveInEvent
            {
                WaveFormat = new NAudio.Wave.WaveFormat(16000, 1),
                BufferMilliseconds = 20,
                NumberOfBuffers = 8,
            };
            Console.WriteLine($"[click] 麦克风: 默认设备  {cap.WaveFormat}");
            cap.DataAvailable += (o, a) =>
            {
                int n = a.BytesRecorded / 2;
                for (int i = 0; i < n; i++)
                    mono.Add(BitConverter.ToInt16(a.Buffer, i * 2) / 32768f);
            };
            cap.StartRecording();
        }
        // 默认用 WAVE_MAPPER 可能被虚拟声卡（如 FxSound）劫走，导致声音既听不见、也采不到：
        // 指定 --device 时用 WASAPI 直接推给那个端点
        NAudio.Wave.IWavePlayer wo;
        NAudio.CoreAudioApi.MMDevice? target = null;
        if (opts.TryGetValue("device", out var dsub) && !string.IsNullOrWhiteSpace(dsub))
        {
            foreach (var d in en.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active))
            {
                if (d.FriendlyName.Contains(dsub, StringComparison.OrdinalIgnoreCase)) { target = d; break; }
            }
            if (target == null) { Console.Error.WriteLine($"没找到输出设备: {dsub}"); return 1; }
            Console.WriteLine($"[click] 输出端点: {target.FriendlyName}");
        }
        if (target != null)
        {
            var w2 = new NAudio.Wave.WasapiOut(target, NAudio.CoreAudioApi.AudioClientShareMode.Shared, false, 30);
            w2.Init(wp);
            w2.Play();
            wo = w2;
        }
        else
        {
            var w2 = new NAudio.Wave.WaveOutEvent();
            w2.Init(wp);
            w2.Play();
            wo = w2;
        }
        Console.WriteLine($"[click] 1kHz 点击 每 {everyMs}ms 一次，共 {secs:F0}s，从默认输出设备播放");
        Thread.Sleep((int)(secs * 1000));
        wo.Stop();
        if (!record || cap == null) { target?.Dispose(); return 0; }
        target?.Dispose();

        cap.StopRecording();
        cap.Dispose();

        // 1ms 能量包络
        float[] buf;
        lock (mono) buf = mono.ToArray();
        int step = Math.Max(1, micRate / 1000);
        int cells = buf.Length / step;
        if (cells < 10) { Console.WriteLine("[click] 录音太短"); return 0; }
        var env = new float[cells];
        float peak = 0;
        for (int i = 0; i < cells; i++)
        {
            float m = 0;
            for (int k = 0; k < step; k++) m = Math.Max(m, Math.Abs(buf[i * step + k]));
            env[i] = m;
            peak = Math.Max(peak, m);
        }

        var ons = new List<double>();
        double last = -1;
        for (int i = 0; i < cells; i++)
        {
            if (env[i] > peak * 0.18 && i - last > 120)
            {
                ons.Add(i);
                last = i;
            }
            else if (env[i] > peak * 0.18)
            {
                last = i;   // 同一记声音持续，刷新但不新增
            }
        }

        Console.WriteLine($"[click] 录音 {buf.Length / (double)micRate:F2}s  峰值 {peak:F3}");
        Console.WriteLine($"[click] 检出 {ons.Count} 处声音（ms）: {string.Join(" ", ons.Select(x => x.ToString("F0")))}");
        var gaps = new List<string>();
        for (int i = 1; i < ons.Count; i++) gaps.Add((ons[i] - ons[i - 1]).ToString("F0"));
        Console.WriteLine($"[click] 相邻间隔（ms）: {string.Join(" ", gaps)}");
        return 0;
    }

    /// <summary>设置默认输出设备的主音量（0-100）。</summary>
    private static int RunVolume(Dictionary<string, string?> opts)
    {
        int pct = opts.TryGetValue("value", out var v) && int.TryParse(v, out var pv) ? pv : 40;
        using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        var dev = en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
        dev.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(pct, 0, 100) / 100f;
        Console.WriteLine($"[volume] {dev.FriendlyName} -> {pct}%");
        return 0;
    }
    private static int Devices()
    {
        Console.WriteLine("== 渲染端点（WASAPI） ==");
        using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        var coll = en.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active);
        for (int i = 0; i < coll.Count; i++)
        {
            using var d = coll[i];
            Console.WriteLine($"  [{i}] {d.FriendlyName}");
            Console.WriteLine($"      mix: {d.AudioClient.MixFormat}");
        }

        using var def = en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
        Console.WriteLine($"\n默认端点（loopback 采集源）: {def.FriendlyName}");
        return 0;
    }

    internal static IPEndPoint ParseEndpoint(Dictionary<string, string?> opts, string key)
    {
        var raw = opts.TryGetValue(key, out var v) ? v : null;
        if (string.IsNullOrWhiteSpace(raw)) throw new ArgumentException($"缺少 --{key} <ip:port>");
        var parts = raw.Split(':');
        if (parts.Length != 2) throw new ArgumentException($"地址格式应为 ip:port，收到 {raw}");
        return new IPEndPoint(IPAddress.Parse(parts[0]), int.Parse(parts[1]));
    }

    // ---------------------------------------------------------------- send

    private static int RunSender(Dictionary<string, string?> opts)
    {
        var ep = ParseEndpoint(opts, "to");
        bool tone = opts.ContainsKey("tone");
        int seconds = opts.TryGetValue("seconds", out var s) && int.TryParse(s, out var n) ? n : 0;

        using var udp = new UdpClient();
        udp.Client.SendBufferSize = 64 * 1024;
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));   // 回传统计要走同一个 socket，必须先显式绑定

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var phone = new PhoneStats();
        var pingSent = new System.Collections.Concurrent.ConcurrentDictionary<long, long>();
        var listener = new Thread(() => ListenReplies(udp, cts.Token, phone, pingSent)) { IsBackground = true, Name = "stats" };
        listener.Start();
        var pinger = new Thread(() => PingLoop(udp, ep, cts.Token, pingSent)) { IsBackground = true, Name = "ping" };
        pinger.Start();

        var sender = new FrameSender(udp, ep);

        string? device = opts.TryGetValue("device", out var dv) ? dv : null;
        SourceBase source = tone ? new ToneSource() : new LoopbackSource(device);
        sender.SendHello(source.Hello);

        Console.WriteLine($"[send] -> {ep}  {(tone ? "tone" : "loopback")}  " +
                          $"{source.Hello.SampleRate}Hz/{source.Hello.Channels}ch  20ms/帧");

        long sent = 0;
        long padded = 0;
        int frameBytes = 960 * source.Hello.Channels * 2;
        // 采集是"有多少给多少"的突发节奏，直接发会让线上包率在 48~52 之间抖。
        // 先入队，再由 pacer 线程按固定 20ms 节拍取一帧发出，线上速率锁死 50.0。
        var pending = new System.Collections.Concurrent.BlockingCollection<byte[]>(16);
        source.FrameReady += frame =>
        {
            if (!pending.TryAdd(frame))
            {
                pending.TryTake(out _);            // 真落后了就丢最旧的一帧，宁可丢也不要越积越晚
                pending.TryAdd(frame);
            }
        };
        source.Start();

        var silence = new byte[frameBytes];
        // 发送节拍（微秒）。蓝牙耳机的实际播放速率和标称 20ms/帧有零点几个百分点的偏差，
        // 固定节拍会慢慢把手机端的抖动缓冲抽干，所以按手机回传的欠载/积压做微小闭环调整。
        var periodUs = new int[] { 20000 };
        var pacer = new Thread(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long n = 0;
            while (!cts.IsCancellationRequested)
            {
                long per = Volatile.Read(ref periodUs[0]);
                long dueUs = n * per;
                double nowUs = sw.Elapsed.TotalMilliseconds * 1000.0;
                // 线程被抢走导致落后时，绝不能"快速补发"：那会变成 60帧/s 的突发，
                // 手机端抖动缓冲会被这串突发打穿（buf 冲到 8 再掉到 0）。落后就重新对齐。
                if (nowUs - dueUs > per * 3)
                {
                    n = (long)(nowUs / per);
                    dueUs = n * per;
                }
                double waitUs = dueUs - nowUs;
                if (waitUs > 2000) Thread.Sleep((int)(waitUs / 1000.0) - 1);
                while (sw.Elapsed.TotalMilliseconds * 1000.0 < dueUs && !cts.IsCancellationRequested) Thread.SpinWait(300);
                if (cts.IsCancellationRequested) break;
                if (pending.TryTake(out var frame, 0)) sender.SendAudio(frame);
                else { sender.SendAudio(silence); Interlocked.Increment(ref padded); }
                Interlocked.Increment(ref sent);
                n++;
            }
        }) { IsBackground = true, Name = "pacer" };
        pacer.Start();

        var total = System.Diagnostics.Stopwatch.StartNew();
        var reportTimer = System.Diagnostics.Stopwatch.StartNew();

        while (!cts.IsCancellationRequested)
        {
            Thread.Sleep(100);
            if (seconds > 0 && total.Elapsed.TotalSeconds >= seconds) break;

            if (reportTimer.ElapsedMilliseconds >= 1000)
            {
                double secs = reportTimer.Elapsed.TotalSeconds;
                var frames = Interlocked.Exchange(ref sent, 0);
                reportTimer.Restart();
                // 闭环：欠载在涨说明我们发得偏慢；积压偏多说明发得偏快。每次只动 0.05–0.25%
                int pm = Volatile.Read(ref periodUs[0]);
                if (phone.Buffered > 0)
                {
                    long depth = phone.TargetDepth > 0 ? phone.TargetDepth : 3;
                    if (phone.Buffered >= depth + 2) pm = Math.Min(20100, pm + 25);          // 积压：放慢
                    else if (phone.Buffered <= depth - 1 && phone.UnderrunDelta > 0) pm = Math.Max(19900, pm - 25); // 见底：加快
                    Volatile.Write(ref periodUs[0], pm);
                }
                Console.WriteLine($"[send] {total.Elapsed.TotalSeconds,5:F0}s  {frames / secs,5:F1} 帧/s  补={Interlocked.Read(ref padded)}  节拍={pm / 1000.0:F2}ms" +
                                  phone.Describe());
            }
        }

        source.Stop();
        cts.Cancel();
        pacer.Join(500);
        return 0;
    }

    /// <summary>手机每秒回传一次的数字，让电脑侧就能看到接收端状态。</summary>
    internal sealed class PhoneStats
    {
        public long PacketsPerSec = -1;
        public long Buffered = -1;
        public long Underruns = -1;
        public long Lost = -1;
        public long RttMs = -1;
        public long WrittenPerSec = -1;
        public long WriteBlockedMs = -1;
        public long TargetDepth = -1;
        public long RealUnderruns = -1;
        public long UnderrunDelta = 0;
        public long PrevUnderruns = -1;
        public long UpdatedAtMs;

        public string Describe()
        {
            if (UpdatedAtMs == 0) return "   手机: 无上报";
            if (Environment.TickCount64 - UpdatedAtMs > 3000) return "   手机: 停止上报";
            return $"   手机: {PacketsPerSec,3} pkt/s  buf={Buffered}  深={TargetDepth}  欠载={Underruns}  真欠={RealUnderruns}  丢={Lost}  写={WrittenPerSec}/s 阻塞={WriteBlockedMs}ms RTT={RttMs}ms";
        }
    }

    internal static void PingLoop(UdpClient udp, IPEndPoint ep, CancellationToken token,
                                 System.Collections.Concurrent.ConcurrentDictionary<long, long> sent)
    {
        long seq = 0;
        while (!token.IsCancellationRequested)
        {
            long now = Environment.TickCount64;
            sent[seq] = now;
            FrameSender.SendControl(udp, ep, FrameType.Ping, (ulong)seq, (uint)now, ReadOnlySpan<byte>.Empty);
            if (seq > 100) sent.TryRemove(seq - 100, out _);
            seq++;
            Thread.Sleep(500);
        }
    }

    internal static void ListenReplies(UdpClient udp, CancellationToken token, PhoneStats stats,
                                      System.Collections.Concurrent.ConcurrentDictionary<long, long> pingSent)
    {
        var remote = new IPEndPoint(IPAddress.Any, 0);
        while (!token.IsCancellationRequested)
        {
            byte[] data;
            try { data = udp.Receive(ref remote); }
            catch (SocketException) { Thread.Sleep(30); continue; }
            catch (ObjectDisposedException) { return; }

            if (!FrameHeader.TryRead(data, out var h)) continue;

            if (h.Type == FrameType.Pong)
            {
                if (pingSent.TryRemove((long)h.Seq, out var t0))
                    stats.RttMs = Environment.TickCount64 - t0;
                continue;
            }
            if (h.Type != FrameType.Stats || data.Length < Protocol.HeaderSize + 8) continue;

            var p = data.AsSpan(Protocol.HeaderSize);
            stats.PacketsPerSec = BinaryPrimitives.ReadUInt16LittleEndian(p);
            stats.Buffered = BinaryPrimitives.ReadUInt16LittleEndian(p[2..]);
            stats.Underruns = BinaryPrimitives.ReadUInt16LittleEndian(p[4..]);
            stats.Lost = BinaryPrimitives.ReadUInt16LittleEndian(p[6..]);
            if (stats.PrevUnderruns >= 0 && stats.Underruns >= stats.PrevUnderruns)
                stats.UnderrunDelta = stats.Underruns - stats.PrevUnderruns;
            else
                stats.UnderrunDelta = 0;
            stats.PrevUnderruns = stats.Underruns;
            if (p.Length >= 12)
            {
                stats.WrittenPerSec = BinaryPrimitives.ReadUInt16LittleEndian(p[8..]);
                stats.WriteBlockedMs = BinaryPrimitives.ReadUInt16LittleEndian(p[10..]);
                if (p.Length >= 14) stats.TargetDepth = BinaryPrimitives.ReadUInt16LittleEndian(p[12..]);
            if (p.Length >= 16) stats.RealUnderruns = BinaryPrimitives.ReadUInt16LittleEndian(p[14..]);
            }
            stats.UpdatedAtMs = Environment.TickCount64;
        }
    }

    // ------------------------------------------------------------- receive
    private static int RunReceiver(Dictionary<string, string?> opts)
    {
        int port = opts.TryGetValue("listen", out var p) && int.TryParse(p, out var pv) ? pv : 5004;
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        udp.Client.ReceiveBufferSize = 512 * 1024;

        Console.WriteLine($"[recv] 监听 0.0.0.0:{port}（等待 HELLO）");

        using var playout = new Playout();
        var jb = new JitterBuffer(Protocol.BytesPerPacket);
        bool haveHello = false;

        long prevRecv = 0, prevBad = 0;
        long delayMin = long.MaxValue, delayMax = long.MinValue;
        double delaySum = 0;
        long delayCount = 0;
        var reportAt = Environment.TickCount64 + 1000;

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var rx = new Thread(() =>
        {
            var remote = new IPEndPoint(IPAddress.Any, 0);
            while (!cts.IsCancellationRequested)
            {
                byte[] data;
                try { data = udp.Receive(ref remote); }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }

                if (!FrameHeader.TryRead(data, out var h)) continue;
                var payload = data.AsSpan(Protocol.HeaderSize, h.Length).ToArray();
                var arrival = Environment.TickCount64;

                switch (h.Type)
                {
                    case FrameType.Hello:
                        if (HelloInfo.TryRead(payload, out var info) && info.Magic == Protocol.Magic)
                        {
                            haveHello = true;
                            jb = new JitterBuffer((int)(info.SampleRate / 50 * info.Channels * sizeof(short)));
                            playout.Start((int)info.SampleRate, info.Channels);
                            Console.WriteLine($"[recv] HELLO: {info.SampleRate}Hz/{info.Channels}ch fmt={info.SampleFormat} 来自 {remote}");
                        }
                        break;

                    case FrameType.Audio when haveHello:
                        {
                            var delta = (long)unchecked((uint)(arrival - h.TsMs));
                            delayMin = Math.Min(delayMin, delta);
                            delayMax = Math.Max(delayMax, delta);
                            delaySum += delta;
                            delayCount++;
                            jb.Push(h.Seq, arrival, payload);
                            break;
                        }

                    case FrameType.Ping:
                        FrameSender.SendControl(udp, remote, FrameType.Pong, h.Seq, h.TsMs, ReadOnlySpan<byte>.Empty);
                        break;
                }
            }
        }) { IsBackground = true, Name = "rx" };
        rx.Start();

        while (!cts.IsCancellationRequested)
        {
            Thread.Sleep(50);
            if (!haveHello) continue;
            playout.Feed(jb);

            if (Environment.TickCount64 >= reportAt)
            {
                reportAt += 1000;
                var st = jb.Snapshot();
                var recvRate = st.Received - prevRecv;
                var bad = st.LateDropped + st.GapFilled;
                prevRecv = st.Received;
                var newBad = bad - prevBad;
                prevBad = bad;
                var avg = delayCount > 0 ? delaySum / delayCount : 0;
                Console.WriteLine(
                    $"[recv] {recvRate,4}pkt/s buffered={st.Buffered} 丢={newBad} underrun={st.Underruns} " +
                    $"单程 delay min/avg/max={delayMin}/{avg:F1}/{delayMax}ms");
                delayMin = long.MaxValue; delayMax = long.MinValue; delaySum = 0; delayCount = 0;
            }
        }

        return 0;
    }
}
