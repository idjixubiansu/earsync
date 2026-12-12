using System.Runtime.InteropServices;
using NAudio.Wave;
using EarSync.Core;

namespace EarSync.Pc;

internal abstract class SourceBase : IDisposable
{
    public event Action<byte[]>? FrameReady;

    public abstract HelloInfo Hello { get; }

    public abstract void Start();

    public abstract void Stop();

    protected void Emit(byte[] frame) => FrameReady?.Invoke(frame);

    public virtual void Dispose() => Stop();
}

/// <summary>
/// WASAPI loopback：抓"正在播放到默认输出设备的声音"。
/// 统一转成 16bit / 双声道 / 设备原生采样率（M1 不做重采样）。
/// </summary>
internal sealed class LoopbackSource : SourceBase
{
    private readonly WasapiLoopbackCapture _cap;
    private readonly object _lock = new();
    private readonly List<short> _acc = new();
    private readonly int _samplesPerFrame;
    private volatile bool _running;

    public override HelloInfo Hello { get; }

    public LoopbackSource(string? deviceMatch = null)
    {
        var device = Resolve(deviceMatch);
        _cap = device is null ? new WasapiLoopbackCapture() : new WasapiLoopbackCapture(device);
        Console.WriteLine($"[cap] 采集端点: {(device is null ? "系统默认" : device.FriendlyName)}");

        var fmt = _cap.WaveFormat;
        _samplesPerFrame = Math.Max(1, fmt.SampleRate / (1000 / Protocol.FrameMs));
        Hello = new HelloInfo(Protocol.Magic, (uint)fmt.SampleRate, 2, HelloInfo.FormatInt16);

        _cap.DataAvailable += OnData;
        _cap.RecordingStopped += (_, e) =>
        {
            if (_running && e.Exception is not null)
                Console.Error.WriteLine($"!! 采集停止: {e.Exception.Message}");
        };
    }

    private static NAudio.CoreAudioApi.MMDevice? Resolve(string? match)
    {
        if (string.IsNullOrWhiteSpace(match)) return null;
        using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        var coll = en.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active);
        for (int i = 0; i < coll.Count; i++)
        {
            var d = coll[i];
            if (d.FriendlyName.Contains(match, StringComparison.OrdinalIgnoreCase)) return d;
            d.Dispose();
        }
        throw new ArgumentException($"找不到名字里包含 \"{match}\" 的播放端点");
    }

    public override void Start()
    {
        _running = true;
        _cap.StartRecording();
    }

    public override void Stop()
    {
        if (!_running) return;
        _running = false;
        try { _cap.StopRecording(); } catch { /* ignore */ }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var bytes = e.Buffer.AsSpan(0, e.BytesRecorded);
        lock (_lock)
        {
            AppendAsStereoShorts(bytes, _cap.WaveFormat);
            Drain();
        }
    }

    private void AppendAsStereoShorts(ReadOnlySpan<byte> bytes, WaveFormat fmt)
    {
        int inCh = fmt.Channels;
        int sampleBytes = fmt.BitsPerSample / 8;

        for (int off = 0; off + sampleBytes * inCh <= bytes.Length; off += sampleBytes * inCh)
        {
            short l = ReadSample(bytes[off..], fmt);
            short r = inCh >= 2 ? ReadSample(bytes[(off + sampleBytes)..], fmt) : l;
            _acc.Add(l);
            _acc.Add(r);
        }
    }

    private static short ReadSample(ReadOnlySpan<byte> p, WaveFormat fmt)
    {
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
        {
            var f = BitConverter.ToSingle(p[..4]);
            f = Math.Clamp(f, -1f, 1f);
            return (short)(f * short.MaxValue);
        }
        if (fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 16)
            return BitConverter.ToInt16(p[..2]);

        throw new NotSupportedException($"不支持的采集格式: {fmt.Encoding} {fmt.BitsPerSample}bit");
    }

    private void Drain()
    {
        int need = _samplesPerFrame * 2; // 双声道交错
        while (_acc.Count >= need)
        {
            var frame = new byte[need * sizeof(short)];
            var span = CollectionsMarshal.AsSpan(_acc).Slice(0, need);
            MemoryMarshal.AsBytes(span).CopyTo(frame);
            _acc.RemoveRange(0, need);
            Emit(frame);
        }

        if (_acc.Count > need * 10) _acc.RemoveRange(0, _acc.Count - need * 2);
    }

    public override void Dispose()
    {
        Stop();
        _cap.Dispose();
    }
}

/// <summary>1kHz 脉冲音源：每秒一次 40ms 的脉冲，用于在录音里数"从播到听"的延迟。</summary>
internal sealed class ToneSource : SourceBase
{
    private readonly int _rate;
    private readonly int _channels;
    private readonly int _samplesPerFrame;
    private readonly Thread _thread;
    private volatile bool _running;

    public override HelloInfo Hello { get; }

    public ToneSource(int rate = 48000, int channels = 2)
    {
        _rate = rate;
        _channels = channels;
        _samplesPerFrame = rate / (1000 / Protocol.FrameMs);
        Hello = new HelloInfo(Protocol.Magic, (uint)rate, (byte)channels, HelloInfo.FormatInt16);
        _thread = new Thread(Loop) { IsBackground = true, Name = "tone" };
    }

    public override void Start()
    {
        _running = true;
        _thread.Start();
    }

    public override void Stop() => _running = false;

    private void Loop()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long idx = 0;
        while (_running)
        {
            long dueMs = idx * Protocol.FrameMs;
            while (_running && sw.ElapsedMilliseconds < dueMs) Thread.Sleep(1);

            // 落后超过 200ms（线程被挂起过）就重新对齐，不追帧
            if (sw.ElapsedMilliseconds - dueMs > 200)
            {
                idx = sw.ElapsedMilliseconds / Protocol.FrameMs;
                continue;
            }

            Emit(Build(idx));
            idx++;
        }
    }

    private byte[] Build(long index)
    {
        var frame = new byte[_samplesPerFrame * _channels * sizeof(short)];
        double baseTime = index * Protocol.FrameMs / 1000.0;

        for (int n = 0; n < _samplesPerFrame; n++)
        {
            double t = baseTime + n / (double)_rate;
            double phase = t - Math.Floor(t);         // 每秒一次 40ms 的 1kHz 脉冲
            double v = phase < 0.04 ? Math.Sin(2 * Math.PI * 1000 * t) * 0.3 : 0.0;
            short s = (short)(v * short.MaxValue);
            for (int c = 0; c < _channels; c++)
                BitConverter.TryWriteBytes(frame.AsSpan((n * _channels + c) * sizeof(short)), s);
        }
        return frame;
    }
}
