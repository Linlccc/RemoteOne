using System.Globalization;

namespace RemoteOne;

/// <summary>设备的颜色。卡片、登录画面和轨道上的状态都用它，一眼就能认出是哪台。深浅两种外观下一样，上面的字总是白的。</summary>
internal static class Tints
{
    /// <summary>依次是左上角的光、右下角的光和底色。顺序保存在设备里，不能随便改。</summary>
    static readonly (string First, string Second, string Base)[] s_all =
    [
        ("#3F74F6", "#8350F0", "#101B4A"),
        ("#E8603C", "#D99A2B", "#47161F"),
        ("#13A48D", "#2F74DE", "#062F37"),
        ("#8B47EA", "#DA4B93", "#270F48"),
        ("#D48A12", "#D95A2E", "#43230B"),
        ("#3BA457", "#8FA93A", "#10341F"),
        ("#DE4664", "#DD7A58", "#451222"),
        ("#657A9F", "#8C9DB9", "#1D2536"),
    ];

    public static string Solid(int tint) => Of(tint).First;

    static (string First, string Second, string Base) Of(int tint) => s_all[(tint % s_all.Length + s_all.Length) % s_all.Length];

    public static string Art(int tint)
    {
        var (first, second, ground) = Of(tint);
        return $"background-color:{ground};background-image:radial-gradient(circle at 12% 0%, {first}, transparent 70%), radial-gradient(circle at 100% 100%, {second}, transparent 62%)";
    }

    public static string Css(double value, string unit) => value.ToString("0.###", CultureInfo.InvariantCulture) + unit;
}
