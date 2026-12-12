using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using EarSync.Core;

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
        source.FrameReady += frame =>
        {
            sender.SendAudio(frame);
            Interlocked.Increment(ref sent);
        };
        source.Start();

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
                Console.WriteLine($"[send] {total.Elapsed.TotalSeconds,5:F0}s  {frames / secs,5:F1} 帧/s" +
                                  phone.Describe());
            }
        }

        source.Stop();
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
        public long UpdatedAtMs;

        public string Describe()
        {
            if (UpdatedAtMs == 0) return "   手机: 无上报";
            if (Environment.TickCount64 - UpdatedAtMs > 3000) return "   手机: 停止上报";
            return $"   手机: {PacketsPerSec,3} pkt/s  buf={Buffered}  欠载={Underruns}  丢={Lost}  RTT={RttMs}ms";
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
