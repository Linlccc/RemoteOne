using System.Runtime.Versioning;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;

namespace RemoteOne;

/// <summary>
/// 在 macOS 上跟随系统的深浅色。AwAUI 0.3.32 自己的实现依赖一个系统里不存在的通知常量，
/// 所以在 Mac 上一直是浅色；框架能提供外观时，这里什么也不做。
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacAppearance
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    /// <summary>在界面线程上调用。返回值释放后停止跟随。</summary>
    public static IDisposable? Follow(UIHost host)
    {
        if (host.Window.GetFeature<IAppearancePreference>() is not null || host.Dispatcher is not { } dispatcher) return null;
        bool? applied = null;
        Refresh();
        return new Timer(_ => dispatcher.Post(Refresh), null, Interval, Interval);

        void Refresh()
        {
            bool dark = IsDark();
            if (applied == dark) return;
            applied = dark;
            FluentTheme.SetVariant(host.Root, dark ? FluentThemeVariant.Dark : FluentThemeVariant.Light);
        }
    }

    /// <summary>深色外观的名称（DarkAqua、VibrantDark、高对比度的深色）都含 Dark。</summary>
    static bool IsDark()
    {
        nint app = ObjC.Send(ObjC.Class("NSApplication"), "sharedApplication");
        nint name = ObjC.Send(ObjC.Send(app, "effectiveAppearance"), "name");
        return ObjC.Text(name)?.Contains("Dark", StringComparison.Ordinal) == true;
    }
}
