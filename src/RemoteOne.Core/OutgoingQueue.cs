using System.Diagnostics;

namespace RemoteOne.Core;

/// <summary>
/// 排队等待发送的报文。来不及发的鼠标移动只留最后一个位置：网络慢或鼠标上报很快时，远端不会一直补走过时的路线。
/// 排着的报文一次取走、合起来发，按键和点击不等待。
/// </summary>
internal sealed class OutgoingQueue
{
    /// <summary>两次鼠标移动至少隔这么久，约每秒 120 次；更密的远端也显示不出来。</summary>
    static readonly TimeSpan MoveInterval = TimeSpan.FromMilliseconds(8);

    readonly Lock _gate = new();
    readonly SemaphoreSlim _arrived = new(0, 1), _urgent = new(0, 1);
    readonly List<byte[]> _items = [];
    bool _endsWithMove;
    int _length;
    long _lastMove;

    public void Add(byte[] message)
    {
        lock (_gate)
        {
            Append(message);
            _endsWithMove = false;
            if (_urgent.CurrentCount == 0) _urgent.Release();
        }
    }

    /// <summary>只改变鼠标位置的报文；前一个同样的还没发出去时取代它。</summary>
    public void AddMove(byte[] message)
    {
        lock (_gate)
        {
            if (_endsWithMove)
            {
                _length += message.Length - _items[^1].Length;
                _items[^1] = message;
                return;
            }
            Append(message);
            _endsWithMove = true;
        }
    }

    void Append(byte[] message)
    {
        _items.Add(message);
        _length += message.Length;
        if (_arrived.CurrentCount == 0) _arrived.Release();
    }

    public void Clear()
    {
        lock (_gate) Take();
    }

    /// <summary>取走排着的全部内容，没有时一直等。</summary>
    public async Task<byte[]> TakeAsync(CancellationToken ct)
    {
        while (true)
        {
            await _arrived.WaitAsync(ct);
            bool onlyMove;
            lock (_gate) onlyMove = _items.Count == 1 && _endsWithMove;
            var wait = onlyMove ? MoveInterval - Stopwatch.GetElapsedTime(_lastMove) : TimeSpan.Zero;
            if (wait > TimeSpan.Zero) await _urgent.WaitAsync(wait, ct);
            lock (_gate)
            {
                if (_items.Count == 0) continue; // 等待时被清空
                if (_endsWithMove) _lastMove = Stopwatch.GetTimestamp();
                return Take();
            }
        }
    }

    byte[] Take()
    {
        byte[] all = _items.Count == 1 ? _items[0] : new byte[_length];
        if (_items.Count > 1)
        {
            int at = 0;
            foreach (byte[] item in _items)
            {
                item.CopyTo(all, at);
                at += item.Length;
            }
        }
        _items.Clear();
        (_length, _endsWithMove) = (0, false);
        _urgent.Wait(0);
        _arrived.Wait(0);
        return all;
    }
}
