using System.Buffers.Binary;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// 远端桌面的像素尺寸和缩放百分比，以及显示控制通道（MS-RDPEDISP）的消息格式。
/// IronRDP 自带的改尺寸接口不能带缩放比例，高分屏上 Windows 的界面会小到看不清，所以自己收发。
/// </summary>
internal readonly record struct DisplayLayout(int Width, int Height, int ScalePercent)
{
    public const string ChannelName = "Microsoft::Windows::RDS::DisplayControl";
    const int MinSize = 200, MaxSize = 8192;
    const uint CapsType = 5, MonitorLayoutType = 2, PrimaryMonitor = 1;
    const int HeaderLength = 8, MonitorLength = 40, LayoutLength = HeaderLength + 8 + MonitorLength;

    /// <summary>规整到协议允许的范围：边长 200 到 8192，宽度为偶数，缩放 100% 到 500%。</summary>
    public static DisplayLayout Create(int width, int height, float scale) => new(
        Math.Clamp(width, MinSize, MaxSize) & ~1,
        Math.Clamp(height, MinSize, MaxSize),
        Math.Clamp((int)MathF.Round(scale * 100), 100, 500));

    /// <summary>超出服务器的面积上限时等比缩小，缩放比例一起降，界面看起来仍是同样大小。</summary>
    public DisplayLayout FitArea(long maxArea)
    {
        long area = (long)Width * Height;
        if (area <= maxArea) return this;
        double ratio = Math.Sqrt((double)maxArea / area);
        return new(
            Math.Max((int)(Width * ratio), MinSize) & ~1,
            Math.Max((int)(Height * ratio), MinSize),
            Math.Max((int)(ScalePercent * ratio), 100));
    }

    /// <summary>服务器能力消息里的桌面总面积上限；不是能力消息时返回 null。</summary>
    public static long? ReadMaxArea(ReadOnlySpan<byte> message)
    {
        if (message.Length < HeaderLength + 12 || BinaryPrimitives.ReadUInt32LittleEndian(message) != CapsType) return null;
        ulong area = 1;
        for (int i = 0; i < 3; i++) // 显示器数量 × 两个面积因子，规范上限分别是 1024 和 8192
            area *= Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(message[(HeaderLength + i * 4)..]), MaxSize);
        return (long)area;
    }

    public byte[] Encode()
    {
        // 设备缩放只有 100、140、180 三档，取不超过桌面缩放的最大一档
        uint deviceScale = ScalePercent switch { < 140 => 100, < 180 => 140, _ => 180 };
        ReadOnlySpan<uint> fields =
        [
            MonitorLayoutType, LayoutLength,
            MonitorLength, 1,
            PrimaryMonitor, 0, 0, (uint)Width, (uint)Height,
            0, 0, // 物理尺寸未知，填 0 时服务器忽略
            0, (uint)ScalePercent, deviceScale,
        ];
        var message = new byte[LayoutLength];
        for (int i = 0; i < fields.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(i * 4), fields[i]);
        return message;
    }
}
