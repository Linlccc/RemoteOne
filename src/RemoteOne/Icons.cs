using AwA.Arc;
using AwAUI.Icons.Lucide;
using AwAUI.Svg;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>界面用到的图标。两个图标库里都没有的，按同样的画法（24 格、2 像素描边）补上。</summary>
internal static class Icons
{
    public static readonly SvgDocument
        Windows = Outline("<path d='M4 6.2l6.5-1v6.3H4zM13 4.8L20 3.7v7.8h-7zM4 14h6.5v6.3L4 19.3zM13 14h7v7.8l-7-1.1z'/>"),
        Mac = ArcIcons.Command,
        Linux = ArcIcons.Terminal,
        ScreenShare = Outline("<path d='M13 4H4a2 2 0 0 0-2 2v9a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-3M8 21h8M12 17v4M17 8l5-5M17 3h5v5'/>"),
        Broadcast = Outline("<circle cx='12' cy='12' r='2'/><path d='M7.8 16.2a6 6 0 0 1 0-8.4M16.2 7.8a6 6 0 0 1 0 8.4M4.9 19.1a10 10 0 0 1 0-14.2M19.1 4.9a10 10 0 0 1 0 14.2'/>"),
        ActualSize = Outline("<rect x='3' y='5' width='18' height='14' rx='2'/><path d='M8 9.5v5M16 9.5v5M12 10.5h.01M12 13.5h.01'/>"),
        Radar = Outline("<path d='M19.1 4.9A10 10 0 1 0 22 12M16.2 7.8A6 6 0 1 0 18 12'/><circle cx='12' cy='12' r='2'/><path d='M13.4 10.6L19 5'/>"),
        WindowPlus = Outline("<rect x='3' y='3' width='18' height='18' rx='3'/><path d='M12 8v8M8 12h8'/>"),
        PinFilled = SvgDocument.Parse("<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='currentColor' stroke='currentColor' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'><path d='M12 17v5M9 10.8a2 2 0 0 1-1.1 1.8l-1.8.9A2 2 0 0 0 5 15.2V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.8a2 2 0 0 0-1.1-1.8l-1.8-.9a2 2 0 0 1-1.1-1.8V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z'/></svg>");

    public static SvgDocument WifiOff => LucideIcons.WifiOff;
    public static SvgDocument Power => LucideIcons.Power;
    public static SvgDocument ShieldAlert => LucideIcons.ShieldAlert;
    public static SvgDocument FolderPlus => LucideIcons.FolderPlus;

    public static SvgDocument Of(Way way) => way switch { Way.Rdp => ArcIcons.Monitor, Way.Vnc => ScreenShare, Way.Shell => ArcIcons.Terminal, _ => ArcIcons.Folder };

    public static SvgDocument Of(SystemKind system) => system switch { SystemKind.Windows => Windows, SystemKind.Mac => Mac, SystemKind.Linux => Linux, _ => ArcIcons.Server };

    static SvgDocument Outline(string shapes) => SvgDocument.Parse(
        "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='currentColor' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'>" + shapes + "</svg>");
}

/// <summary>给人看的各种说法。</summary>
internal static class Say
{
    /// <summary>有两种画面可选时才说明是哪一种。</summary>
    public static string NameOf(Device device, Way way) => way switch
    {
        Way.Rdp => device.Vnc is null ? "桌面" : "桌面 RDP",
        Way.Vnc => device.Rdp is null ? "桌面" : "桌面 VNC",
        Way.Shell => "命令行",
        _ => "文件",
    };

    public static string AddressOf(string host, int port, int usual) => port == usual || port == 0 ? host : host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";

    public static string AddressOf(Device device, Way way) => AddressOf(device.Address, device[way]?.Port ?? 0, Device.DefaultPort(way));

    /// <summary>列表里的地址：只有一种方式、又不是常用端口时带上端口。</summary>
    public static string AddressOf(Device device) => device.Ways is [var way, ..] && device.Ways.All(w => w == way || w == Way.Files) ? AddressOf(device, way) : device.Address;

    public static string Latency(TimeSpan time) => time.TotalMilliseconds < 1 ? "<1 ms" : $"{time.TotalMilliseconds:0} ms";

    public static string Ago(DateTimeOffset at, DateTimeOffset now) => (now - at) switch
    {
        { TotalMinutes: < 1 } => "刚刚",
        { TotalHours: < 1 } gone => $"{(int)gone.TotalMinutes} 分钟前",
        { TotalDays: < 1 } gone => $"{(int)gone.TotalHours} 小时前",
        { TotalDays: < 30 } gone => $"{(int)gone.TotalDays} 天前",
        _ => at.LocalDateTime.ToString("yyyy-MM-dd"),
    };
}
