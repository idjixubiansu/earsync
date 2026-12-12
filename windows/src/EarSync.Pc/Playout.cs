using NAudio.CoreAudioApi;
using NAudio.Wave;
using EarSync.Core;

namespace EarSync.Pc;

/// <summary>
/// 播放侧：JitterBuffer -> BufferedWaveProvider -> WASAPI 共享模式。
/// 维持 60ms 左右的缓冲（就是设计里的 target 3 帧），低于此值立刻补帧。
/// </summary>
internal sealed class Playout : IDisposable
{
    private const double TargetBufferedMs = 60;

    private WasapiOut? _out;
    private BufferedWaveProvider? _buf;
    private int _frameBytes;

    public void Start(int rate, int channels)
    {
        Dispose();

        var fmt = new WaveFormat(rate, 16, channels);
        _frameBytes = rate / 50 * channels * sizeof(short);

        _buf = new BufferedWaveProvider(fmt)
        {
            BufferDuration = TimeSpan.FromMilliseconds(400),
            DiscardOnBufferOverflow = true,
            ReadFully = true,
        };

        _out = new WasapiOut(AudioClientShareMode.Shared, 30);
        _out.Init(_buf);
        _out.Play();
        Console.WriteLine($"[play] {(rate / 1000.0):F1}kHz/{channels}ch 就绪，目标缓冲 {TargetBufferedMs}ms");
    }

    public void Feed(JitterBuffer jb)
    {
        if (_buf is null) return;
        var guard = 0;
        while (_buf.BufferedDuration.TotalMilliseconds < TargetBufferedMs && guard++ < 20)
        {
            var frame = jb.Pop();
            if (frame is null || frame.Length != _frameBytes)
                frame = new byte[_frameBytes];
            _buf.AddSamples(frame, 0, frame.Length);
        }
    }

    public void Dispose()
    {
        try { _out?.Stop(); } catch { }
        _out?.Dispose();
        _out = null;
        _buf = null;
    }
}
