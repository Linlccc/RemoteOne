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
        Command = Outline("<rect x='2' y='4' width='20' height='16' rx='2'/><path d='M6 9l3 3-3 3M12 15h5'/>"),
        Keyboard = Outline("<rect x='2' y='5' width='20' height='14' rx='2'/><path d='M6 9h.01M10 9h.01M14 9h.01M18 9h.01M6 13h.01M18 13h.01M9 15h6'/>"),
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

    static SvgDocument Outline(string shapes) => SvgDocument.Parse(
        "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='currentColor' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'>" + shapes + "</svg>");
}
