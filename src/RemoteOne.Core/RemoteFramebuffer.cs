using System.Numerics;
using System.Runtime.InteropServices;

namespace RemoteOne.Core;

public enum PixelOrder { Bgra, Rgba }

public readonly record struct PixelRegion(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public long Area => (long)Width * Height;

    public PixelRegion Union(PixelRegion other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        int x = Math.Min(X, other.X), y = Math.Min(Y, other.Y);
        return new(x, y, Math.Max(X + Width, other.X + other.Width) - x, Math.Max(Y + Height, other.Y + other.Height) - y);
    }
}

/// <summary>
/// 远程画面的 CPU 副本，每像素 4 字节。网络线程写、界面线程读，两边都要持有 <see cref="Gate"/>。
/// </summary>
public sealed class RemoteFramebuffer(PixelOrder order)
{
    /// <summary>远端声称的单边像素上限，防止恶意服务器让客户端分配过多内存。</summary>
    public const int MaxDimension = 16384;
    const long MaxPixels = 64L << 20;

    const int MaxDirty = 32;

    /// <summary>分开记，免得角落里的时钟和光标一起变时，中间整片都要重新复制。</summary>
    readonly List<PixelRegion> _dirty = [];

    public Lock Gate { get; } = new();
    public PixelOrder Order { get; } = order;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public byte[] Pixels { get; private set; } = [];
    public int Stride => Width * 4;

    public void Resize(int width, int height)
    {
        if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension || (long)width * height > MaxPixels)
            throw new RemoteSessionException($"远端报告的画面尺寸无效：{width}×{height}");
        lock (Gate)
        {
            Pixels = new byte[width * height * 4];
            (Width, Height) = (width, height);
            _dirty.Clear();
            _dirty.Add(new(0, 0, width, height));
        }
    }

    /// <summary>把写过的区域并入待显示的脏区。</summary>
    public void MarkDirty(PixelRegion region)
    {
        if (region.IsEmpty) return;
        lock (Gate)
        {
            // 合起来不比分开多复制多少的才合并；合并后的可能又能和别的合
            for (int i = 0; i < _dirty.Count; i++)
            {
                var union = _dirty[i].Union(region);
                if (_dirty.Count < MaxDirty && union.Area > (_dirty[i].Area + region.Area) * 5 / 4) continue;
                _dirty.RemoveAt(i);
                region = union;
                i = -1;
            }
            _dirty.Add(region);
        }
    }

    /// <summary>
    /// 把脏区复制到同尺寸的目标缓冲并清空脏区，Alpha 一律写成不透明（协议里那个字节没有意义）。
    /// 目标尺寸不符时返回 false，调用方应重建目标后用 <paramref name="full"/> 重取。
    /// </summary>
    public unsafe bool CopyDirtyTo(nint destination, int rowBytes, int width, int height, bool full)
    {
        lock (Gate)
        {
            if (width != Width || height != Height) return false;
            if (full)
            {
                _dirty.Clear();
                _dirty.Add(new(0, 0, Width, Height));
            }
            var source = MemoryMarshal.Cast<byte, uint>(Pixels.AsSpan());
            foreach (var r in _dirty)
                for (int y = r.Y; y < r.Y + r.Height; y++)
                {
                    var target = new Span<uint>((byte*)destination + (long)y * rowBytes + r.X * 4L, r.Width);
                    CopyOpaque(source.Slice(y * Width + r.X, r.Width), target);
                }
            _dirty.Clear();
            return true;
        }
    }

    static void CopyOpaque(ReadOnlySpan<uint> source, Span<uint> target)
    {
        const uint alpha = 0xFF000000;
        var mask = new Vector<uint>(alpha);
        int i = 0;
        for (; i <= source.Length - Vector<uint>.Count; i += Vector<uint>.Count)
            (new Vector<uint>(source[i..]) | mask).CopyTo(target[i..]);
        for (; i < source.Length; i++) target[i] = source[i] | alpha;
    }
}
