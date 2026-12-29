using AwAUI.Icons.Lucide;
using AwAUI.Svg;

namespace RemoteOne;

/// <summary>界面用到的图标。Lucide 包里没有的按同样的画法（24 格、2 像素描边）补上。</summary>
internal static class Icons
{
    public static readonly SvgDocument
        Monitor = Outline("<rect x='2' y='4' width='20' height='13' rx='2'/><path d='M8 21h8M12 17v4'/>"),
        Keyboard = Outline("<rect x='2' y='5' width='20' height='14' rx='2'/><path d='M6 9h.01M10 9h.01M14 9h.01M18 9h.01M6 13h.01M18 13h.01M9 15h6'/>"),
        StarFilled = SvgDocument.Parse("<svg xmlns='http://www.w3.org/2000/svg' viewBox='2 1.5 20 20' fill='currentColor'><path d='M12 2.5l2.9 6 6.6.9-4.8 4.6 1.2 6.5L12 17.4l-5.9 3.1 1.2-6.5L2.5 9.4l6.6-.9z'/></svg>");

    public static SvgDocument Key => LucideIcons.Key;
    public static SvgDocument Star => LucideIcons.Star;
    public static SvgDocument Edit => LucideIcons.Pencil;
    public static SvgDocument Add => LucideIcons.Plus;
    public static SvgDocument Import => LucideIcons.Download;
    public static SvgDocument Export => LucideIcons.Upload;
    public static SvgDocument Close => LucideIcons.X;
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
