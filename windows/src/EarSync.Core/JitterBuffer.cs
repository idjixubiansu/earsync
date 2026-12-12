namespace EarSync.Core;

/// <summary>
/// 顺序化 + 抖动吸收的播放队列。设计文档 §5.5。
///
/// 只做三件事：按 seq 重排、吸收抖动、缺口按静音补齐。
/// 不做重采样 / 时钟对齐（那是 M3 的 ASRC 的事），所以理论上会缓慢累积漂移——
/// 在 48kHz 两端同源时钟下，一小时漂移 &lt;10ms，M1 可以接受。
/// </summary>
public sealed class JitterBuffer
{
    public readonly record struct Frame(ulong Seq, long ArrivalMs, byte[] Payload);

    private readonly object _lock = new();
    private readonly SortedDictionary<ulong, Frame> _buffer = new();
    private readonly int _targetDepth;
    private readonly int _maxDepth;

    private ulong _nextSeq;
    private bool _primed;
    private readonly int _frameBytes;

    // 统计
    private long _received;
    private long _lateDropped;
    private long _overflows;
    private long _underruns;
    private long _gapFilled;

    public JitterBuffer(int frameBytes, int targetDepth = 3, int maxDepth = 8)
    {
        _frameBytes = frameBytes;
        _targetDepth = targetDepth;
        _maxDepth = maxDepth;
    }

    public JitterStats Snapshot()
    {
        lock (_lock)
        {
            return new JitterStats(_received, _lateDropped, _overflows, _underruns, _gapFilled, _buffer.Count, _primed);
        }
    }

    public void Push(ulong seq, long arrivalMs, byte[] payload)
    {
        lock (_lock)
        {
            _received++;
            if (_primed && seq < _nextSeq)
            {
                _lateDropped++;
                return;
            }

            if (_buffer.Count >= _maxDepth && !_buffer.ContainsKey(seq))
            {
                // 排太深说明下游卡住或上游爆发，丢最旧的一帧
                var oldest = _buffer.Keys.First();
                _buffer.Remove(oldest);
                _overflows++;
            }

            if (!_buffer.ContainsKey(seq))
                _buffer[seq] = new Frame(seq, arrivalMs, payload);

            if (!_primed && _buffer.Count >= _targetDepth)
            {
                _nextSeq = _buffer.Keys.First();
                _primed = true;
            }
        }
    }

    /// <summary>取出下一帧；没有就返回 null 并由调用方补静音。</summary>
    public byte[]? Pop()
    {
        lock (_lock)
        {
            if (!_primed)
            {
                if (_buffer.Count == 0) return null;
                _nextSeq = _buffer.Keys.First();
                _primed = true;
            }

            if (_buffer.TryGetValue(_nextSeq, out var exact))
            {
                _buffer.Remove(_nextSeq);
                _nextSeq++;
                return exact.Payload;
            }

            if (_buffer.Count == 0)
            {
                _underruns++;
                return null;
            }

            // 缺口：如果缓冲区里已经有更后面的帧，说明 mid 丢了，跳过缺口。
            var nextKey = _buffer.Keys.First();
            if (nextKey > _nextSeq)
            {
                _gapFilled += (long)(nextKey - _nextSeq);
                _nextSeq = nextKey;
                return PopLocked();
            }

            _underruns++;
            return null;
        }
    }

    private byte[] PopLocked()
    {
        if (_buffer.TryGetValue(_nextSeq, out var f))
        {
            _buffer.Remove(_nextSeq);
            _nextSeq++;
            return f.Payload;
        }
        return new byte[_frameBytes];
    }

    public void Reset()
    {
        lock (_lock)
        {
            _buffer.Clear();
            _primed = false;
        }
    }
}

public readonly record struct JitterStats(
    long Received,
    long LateDropped,
    long Overflows,
    long Underruns,
    long GapFilled,
    int Buffered,
    bool Primed);
