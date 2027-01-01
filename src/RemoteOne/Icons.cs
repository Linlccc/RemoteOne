using AwAUI.Icons.Lucide;
using AwAUI.Svg;

namespace RemoteOne;

/// <summary>界面用到的图标。Lucide 包里没有的按同样的画法（24 格、2 像素描边）补上。</summary>
internal static class Icons
{
    public static readonly SvgDocument
        // 和 packaging/logo.svg 同一个样子，按 32 格画，显示成 32 像素时直边正好对齐像素，不发虚
        Logo = SvgDocument.Parse("<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 32 32'><rect width='32' height='32' rx='7.2' fill='#1769D2'/><rect x='6' y='7' width='20' height='14' rx='2.5' fill='#FFFFFF'/><path d='M12.4 12.8L16 10V19' fill='none' stroke='#1769D2' stroke-width='4' stroke-linecap='round' stroke-linejoin='round'/><path d='M14 19H18V21H14Z' fill='#1769D2'/><path d='M14 21H18V25H14Z' fill='#FFFFFF'/><rect x='10' y='24' width='12' height='2' rx='0.6' fill='#FFFFFF'/></svg>"),
        Monitor = Outline("<rect x='2' y='4' width='20' height='13' rx='2'/><path d='M8 21h8M12 17v4'/>"),
        Screen = Outline("<path d='M4 5h16a1 1 0 0 1 1 1v10H3V6a1 1 0 0 1 1-1zM1.5 19.5h21'/>"),
        Command = Outline("<rect x='2' y='4' width='20' height='16' rx='2'/><path d='M6 9l3 3-3 3M12 15h5'/>"),
        Camera = Outline("<path d='M14.5 5h-5L7.5 8H4a2 2 0 0 0-2 2v8a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-8a2 2 0 0 0-2-2h-3.5z'/><circle cx='12' cy='13.5' r='3.2'/>"),
        Broadcast = Outline("<circle cx='12' cy='12' r='2'/><path d='M7.8 16.2a6 6 0 0 1 0-8.4M16.2 7.8a6 6 0 0 1 0 8.4M4.9 19.1a10 10 0 0 1 0-14.2M19.1 4.9a10 10 0 0 1 0 14.2'/>"),
        ActualSize = Outline("<rect x='3' y='5' width='18' height='14' rx='2'/><path d='M8 9.5v5M16 9.5v5M12 10.5h.01M12 13.5h.01'/>"),
        Keyboard = Outline("<rect x='2' y='5' width='20' height='14' rx='2'/><path d='M6 9h.01M10 9h.01M14 9h.01M18 9h.01M6 13h.01M18 13h.01M9 15h6'/>"),
        Transfer = Outline("<path d='M3 16l4 4 4-4M7 20V4M21 8l-4-4-4 4M17 4v16'/>"),
        UploadFolder = Outline("<path d='M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.7-.9L9.6 3.9A2 2 0 0 0 7.9 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2zM12 10v6M9 13l3-3 3 3'/>"),
        StarFilled = SvgDocument.Parse("<svg xmlns='http://www.w3.org/2000/svg' viewBox='2 1.5 20 20' fill='currentColor'><path d='M12 2.5l2.9 6 6.6.9-4.8 4.6 1.2 6.5L12 17.4l-5.9 3.1 1.2-6.5L2.5 9.4l6.6-.9z'/></svg>");

    public static SvgDocument More => LucideIcons.Ellipsis;
    public static SvgDocument Folder => LucideIcons.Folder;
    public static SvgDocument File => LucideIcons.File;
    public static SvgDocument Up => LucideIcons.ArrowUp;
    public static SvgDocument Refresh => LucideIcons.RefreshCw;
    public static SvgDocument Search => LucideIcons.Search;
    public static SvgDocument Key => LucideIcons.Key;
    public static SvgDocument Star => LucideIcons.Star;
    public static SvgDocument Edit => LucideIcons.Pencil;
    public static SvgDocument Add => LucideIcons.Plus;
    public static SvgDocument Import => LucideIcons.Download;
    public static SvgDocument Export => LucideIcons.Upload;
    public static SvgDocument Close => LucideIcons.X;
    public static SvgDocument Return => LucideIcons.Undo2;
    public static SvgDocument Home => LucideIcons.House;
    public static SvgDocument Expanded => LucideIcons.ChevronDown;
    public static SvgDocument Hide => LucideIcons.ChevronUp;
    public static SvgDocument Collapsed => LucideIcons.ChevronRight;
    public static SvgDocument FullScreen => LucideIcons.Maximize2;
    public static SvgDocument ExitFullScreen => LucideIcons.Minimize2;
    public static SvgDocument Disconnect => LucideIcons.Power;
    public static SvgDocument ViewOnly => LucideIcons.Eye;
    public static SvgDocument Warning => LucideIcons.ShieldAlert;
    public static SvgDocument Offline => LucideIcons.WifiOff;

    public static SvgDocument Recent => LucideIcons.Clock;
    public static SvgDocument Settings => LucideIcons.Settings;
    public static SvgDocument List => LucideIcons.List;
    public static SvgDocument Cards => LucideIcons.LayoutGrid;
    public static SvgDocument Info => LucideIcons.Info;
    public static SvgDocument Palette => LucideIcons.Palette;
    public static SvgDocument Snippets => LucideIcons.Zap;
    public static SvgDocument Duplicate => LucideIcons.Copy;
    public static SvgDocument NewWindow => LucideIcons.ExternalLink;
    public static SvgDocument Delete => LucideIcons.Trash2;
    public static SvgDocument NewFolder => LucideIcons.FolderPlus;
    public static SvgDocument Wake => LucideIcons.Power;

    public static SvgDocument Of(Core.RemoteProtocol protocol) => protocol switch
    {
        Core.RemoteProtocol.Rdp => Monitor,
        Core.RemoteProtocol.Vnc => Screen,
        _ => Command,
    };

    static SvgDocument Outline(string shapes) => SvgDocument.Parse(
        "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='currentColor' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'>" + shapes + "</svg>");
}
