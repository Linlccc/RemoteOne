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
    // 界面本身几乎没有颜色，颜色留给设备：每台设备有自己的一种，见 Tints
    static readonly (string Name, string Light, string Dark)[] Colors =
    [
        ("background", "#F4F4F5", "#0B0B0D"),
        ("surface", "#FFFFFF", "#151518"),
        ("surface-raised", "#FFFFFF", "#1C1C20"),
        ("surface-muted", "#EBEBED", "#26262B"),
        ("foreground", "#111113", "#F5F5F7"),
        ("text-secondary", "#4A4A50", "#B9B9C1"),
        ("text-muted", "#6E6E76", "#8E8E98"),
        ("border", "#DCDCE0", "#2F2F35"),
        ("border-subtle", "#E8E8EB", "#232328"),
        ("border-strong", "#B9B9C0", "#4C4C55"),
        ("control-track", "#CFCFD5", "#44444C"),
        ("success", "#16945A", "#3DD68C"),
        ("warning", "#A66A00", "#F5B84B"),
        ("danger", "#CC2F3C", "#FF7B84"),
        ("danger-subtle", "#FCE8EA", "#3A1E22"),
        ("warning-subtle", "#FBF1DC", "#35291A"),
    ];

    /// <summary>主按钮、焦点和选中的颜色。名字保存在设置里，不能随便改；默认是黑白。</summary>
    public static readonly (string Name, string Label, string Light, string Dark, string OnLight, string OnDark)[] Accents =
    [
        ("", "黑白", "#18181B", "#F5F5F7", "#FFFFFF", "#111113"),
        ("blue", "蓝", "#2563EB", "#6FA2FF", "#FFFFFF", "#071331"),
        ("violet", "紫", "#7C3AED", "#B695FF", "#FFFFFF", "#1B0B3A"),
        ("pink", "粉", "#CF2E74", "#FF8CBC", "#FFFFFF", "#380719"),
        ("orange", "橙", "#BF5209", "#FFA566", "#FFFFFF", "#331300"),
        ("green", "绿", "#157F4B", "#5EDC9A", "#FFFFFF", "#04260F"),
    ];

    /// <summary>程序启动时调用一次。</summary>
    public static void Register()
    {
        ArcTheme.Register();
        Use(dark: true, reducedMotion: false);
        var texts = new LocalizationManager(ArcLocalization.GetCulture("zh-Hans"));
        texts.AddArcLocalization(typeof(Select).Assembly);
        texts.AddArcLocalization(typeof(AwA.Arc.Terminal.TerminalView).Assembly);
        LocalizationManager.Default = texts;
    }

    public static void Use(bool dark, bool reducedMotion, string accent = "") => ArcTheme.Apply(theme =>
    {
        var (_, _, light, bright, onLight, onDark) = Array.Find(Accents, a => a.Name == accent) is { Light: not null } found ? found : Accents[0];
        string main = dark ? bright : light;
        theme.Compact().CornerScale(0.8).Dark(dark).Motion(reducedMotion ? ArcMotionLevel.Off : ArcMotionLevel.Full).ClearCssVariables();
        foreach (var (name, lighter, darker) in Colors) theme.CssVariable("--arc-" + name, dark ? darker : lighter);
        foreach (string name in (ReadOnlySpan<string>)["accent", "accent-strong", "control-on", "focus-ring"]) theme.CssVariable("--arc-" + name, main);
        theme.CssVariable("--arc-accent-foreground", dark ? onDark : onLight);
        theme.CssVariable("--arc-accent-subtle", main + (dark ? "2E" : "1F")); // 同一种颜色，淡一些
        theme.CssVariable("--arc-thumb", dark ? "#4A4A52" : "#FFFFFF");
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
