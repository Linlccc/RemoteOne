using RemoteOne.Core.Rdp;

namespace RemoteOne.Tests;

public sealed class DisplayLayoutTests
{
    [Fact]
    public void Encodes_the_monitor_layout_message()
    {
        // 按 MS-RDPEDISP 2.2.2.2 逐字段写出：2360×1488，200%
        string expected =
            "02000000" + "38000000" +                         // 类型 2，总长 56
            "28000000" + "01000000" +                         // 每个显示器 40 字节，共 1 个
            "01000000" + "00000000" + "00000000" +            // 主显示器，左上角 (0, 0)
            "38090000" + "D0050000" +                         // 宽，高
            "00000000" + "00000000" + "00000000" +            // 物理宽高未知，横向
            "C8000000" + "B4000000";                          // 桌面缩放 200，设备缩放 180
        Assert.Equal(expected, Convert.ToHexString(DisplayLayout.Create(2360, 1488, 2).Encode()));
    }

    [Theory]
    [InlineData(1181, 744, 1f, 1180, 744, 100)] // 宽度必须是偶数
    [InlineData(100, 9000, 1.5f, 200, 8192, 150)]
    [InlineData(800, 600, 0.5f, 800, 600, 100)]
    public void Keeps_values_in_the_allowed_range(int width, int height, float scale, int w, int h, int percent) =>
        Assert.Equal(new DisplayLayout(w, h, percent), DisplayLayout.Create(width, height, scale));

    [Fact]
    public void Shrinks_to_the_server_area_together_with_the_scale()
    {
        var layout = DisplayLayout.Create(6000, 3000, 2);
        Assert.Equal(layout, layout.FitArea(18_000_000));
        var fitted = layout.FitArea(4_500_000);
        Assert.Equal(new DisplayLayout(3000, 1500, 100), fitted);
    }

    [Fact]
    public void Reads_the_server_limit_only_from_a_capability_message()
    {
        byte[] caps = Convert.FromHexString("05000000" + "14000000" + "01000000" + "000F0000" + "60090000"); // 1 × 3840 × 2400
        Assert.Equal(3840L * 2400, DisplayLayout.ReadMaxArea(caps));
        Assert.Null(DisplayLayout.ReadMaxArea(caps.AsSpan(0, 12)));
        Assert.Null(DisplayLayout.ReadMaxArea(new byte[20]));
        Assert.NotNull(DisplayLayout.ReadMaxArea([5, 0, 0, 0, 20, 0, 0, 0, .. Enumerable.Repeat((byte)0xFF, 12)])); // 不溢出
    }
}
