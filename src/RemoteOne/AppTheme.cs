using System.Runtime.Versioning;
using AwA.Arc;
using AwAUI.Localization;
using AwAUI.Platform;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>颜色和尺寸。控件来自 AwA.Arc，这里换成我们自己的配色，并按设置或系统切换深浅。</summary>
internal static class AppTheme
{
    // 中性色略带一点蓝。强调色只用在主按钮、焦点和选中的东西上
    static readonly (string Name, string Light, string Dark)[] Colors =
    [
        ("background", "#E9EBEE", "#141619"), // 标签栏和侧边栏
        ("surface", "#FCFCFD", "#1C1F23"), // 内容
        ("surface-raised", "#FFFFFF", "#24282D"), // 对话框和菜单
        ("surface-muted", "#F0F2F4", "#2B3036"), // 悬停、输入框的底
        ("foreground", "#15181C", "#E9EBEE"),
        ("text-secondary", "#454C55", "#BCC2CA"),
        ("text-muted", "#626A74", "#949BA5"),
        ("border", "#DCDFE3", "#343940"),
        ("border-subtle", "#E7E9EC", "#292D33"),
        ("border-strong", "#BFC5CC", "#4B525B"),
        ("accent", "#1769D2", "#6BA6F5"),
        ("accent-strong", "#0F55B0", "#8DBBF8"),
        ("accent-subtle", "#E1ECFA", "#1D3350"),
        ("accent-foreground", "#FFFFFF", "#0B1726"),
        ("control-on", "#1769D2", "#3F86E6"),
        ("control-track", "#C9CED5", "#454C55"),
        ("thumb", "#FFFFFF", "#4B525B"), // 分段按钮里选中的那一块
        ("focus-ring", "#1769D2", "#6BA6F5"),
        ("success", "#1C9A55", "#45C27E"),
        ("warning", "#A86B00", "#E0A93C"),
        ("danger", "#C5303A", "#F0767D"),
        ("danger-subtle", "#FBE9EA", "#3F2427"),
        ("warning-subtle", "#FBF2DE", "#3A301B"),
    ];

    /// <summary>程序启动时调用一次。</summary>
    public static void Register()
    {
        ArcTheme.Register();
        Use(dark: false, reducedMotion: false);
        var texts = new LocalizationManager(ArcLocalization.GetCulture("zh-Hans"));
        texts.AddArcLocalization(typeof(Select).Assembly);
        texts.AddArcLocalization(typeof(AwA.Arc.Terminal.TerminalView).Assembly);
        LocalizationManager.Default = texts;
    }

    public static void Use(bool dark, bool reducedMotion) => ArcTheme.Apply(theme =>
    {
        theme.Compact().CornerScale(0.6).Dark(dark).Motion(reducedMotion ? ArcMotionLevel.Off : ArcMotionLevel.Full).ClearCssVariables();
        foreach (var (name, light, darker) in Colors) theme.CssVariable("--arc-" + name, dark ? darker : light);
    });

    public static bool IsDark(AppearanceMode mode, UIHost host) => mode switch
    {
        AppearanceMode.Light => false,
        AppearanceMode.Dark => true,
        _ => host.Platform.Get<IAppearancePreference>() is { } preference ? preference.PrefersDark : OperatingSystem.IsMacOS() && IsMacDark(),
    };

    /// <summary>系统的深浅色变化时调用 <paramref name="changed"/>；返回值释放后停止。</summary>
    public static IDisposable? Follow(UIHost host, Action changed)
    {
        if (host.Platform.Get<IAppearancePreference>() is { } preference)
        {
            void OnChanged(bool _) => changed();
            preference.PrefersDarkChanged += OnChanged;
            return new Stopper(() => preference.PrefersDarkChanged -= OnChanged);
        }
        if (!OperatingSystem.IsMacOS() || host.Dispatcher is not { } dispatcher) return null;
        // 框架在 Mac 上没有提供时自己看，变化不频繁，隔一会儿看一次就够
        bool last = IsMacDark();
        return new Timer(_ => dispatcher.Post(() =>
        {
            if (!OperatingSystem.IsMacOS() || IsMacDark() is var now && now == last) return;
            last = now;
            changed();
        }), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public static bool ReducesMotion(UIHost host) => host.Platform.Get<IReducedMotionPreference>()?.PrefersReducedMotion == true;

    /// <summary>深色外观的名称（DarkAqua、VibrantDark、高对比度的深色）都含 Dark。</summary>
    [SupportedOSPlatform("macos")]
    static bool IsMacDark()
    {
        nint app = ObjC.Send(ObjC.Class("NSApplication"), "sharedApplication");
        nint name = ObjC.Send(ObjC.Send(app, "effectiveAppearance"), "name");
        return ObjC.Text(name)?.Contains("Dark", StringComparison.Ordinal) == true;
    }

    sealed class Stopper(Action stop) : IDisposable
    {
        public void Dispose() => stop();
    }
}
