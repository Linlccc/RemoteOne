using AwA.Arc.Terminal;

namespace RemoteOne;

/// <summary>命令行的配色。</summary>
internal static class TerminalThemes
{
    /// <summary>名字保存在设置里，不能随便改。默认的名字是空。</summary>
    public static readonly (string Name, string Label, TerminalPalette Palette)[] All =
    [
        ("", "默认（深色）", TerminalPalette.DefaultDark),
        ("light", "浅色", TerminalPalette.DefaultLight),
        ("solarized-dark", "Solarized 深色", Create(0x839496, 0x002b36, 0x93a1a1, 0x073642,
            0x073642, 0xdc322f, 0x859900, 0xb58900, 0x268bd2, 0xd33682, 0x2aa198, 0xeee8d5, 0x586e75, 0xcb4b16, 0x586e75, 0x657b83, 0x839496, 0x6c71c4, 0x93a1a1, 0xfdf6e3)),
        ("solarized-light", "Solarized 浅色", Create(0x657b83, 0xfdf6e3, 0x586e75, 0xeee8d5,
            0x073642, 0xdc322f, 0x859900, 0xb58900, 0x268bd2, 0xd33682, 0x2aa198, 0xeee8d5, 0x002b36, 0xcb4b16, 0x586e75, 0x657b83, 0x839496, 0x6c71c4, 0x93a1a1, 0xfdf6e3)),
        ("dracula", "Dracula", Create(0xf8f8f2, 0x282a36, 0xf8f8f2, 0x44475a,
            0x21222c, 0xff5555, 0x50fa7b, 0xf1fa8c, 0xbd93f9, 0xff79c6, 0x8be9fd, 0xf8f8f2, 0x6272a4, 0xff6e6e, 0x69ff94, 0xffffa5, 0xd6acff, 0xff92df, 0xa4ffff, 0xffffff)),
        ("nord", "Nord", Create(0xd8dee9, 0x2e3440, 0xd8dee9, 0x434c5e,
            0x3b4252, 0xbf616a, 0xa3be8c, 0xebcb8b, 0x81a1c1, 0xb48ead, 0x88c0d0, 0xe5e9f0, 0x4c566a, 0xbf616a, 0xa3be8c, 0xebcb8b, 0x81a1c1, 0xb48ead, 0x8fbcbb, 0xeceff4)),
    ];

    public static TerminalPalette Find(string name) => Array.Find(All, t => t.Name == name) is { Palette: { } palette } ? palette : All[0].Palette;

    static TerminalPalette Create(int foreground, int background, int cursor, int selection, params ReadOnlySpan<int> colors)
    {
        var all = TerminalPalette.CreateDefault256();
        for (int i = 0; i < colors.Length; i++) all[i] = Rgb(colors[i]);
        return new() { Foreground = Rgb(foreground), Background = Rgb(background), Cursor = Rgb(cursor), SelectionBackground = Rgb(selection), Colors = all };

        static TerminalRgb Rgb(int value) => new((byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }
}
