namespace RemoteOne.Core.Rdp;

/// <summary>物理键到 PC/AT 第 1 套扫描码；0xE0xx 是扩展键。</summary>
internal static class Scancodes
{
    static readonly Dictionary<string, ushort> Map = Build();

    public static ushort? Find(string code) => Map.TryGetValue(code, out ushort value) ? value : null;

    static Dictionary<string, ushort> Build()
    {
        var map = new Dictionary<string, ushort>
        {
            ["Escape"] = 0x01, ["Minus"] = 0x0C, ["Equal"] = 0x0D, ["Backspace"] = 0x0E, ["Tab"] = 0x0F,
            ["BracketLeft"] = 0x1A, ["BracketRight"] = 0x1B, ["Enter"] = 0x1C, ["ControlLeft"] = 0x1D,
            ["Semicolon"] = 0x27, ["Quote"] = 0x28, ["Backquote"] = 0x29, ["ShiftLeft"] = 0x2A, ["Backslash"] = 0x2B,
            ["Comma"] = 0x33, ["Period"] = 0x34, ["Slash"] = 0x35, ["ShiftRight"] = 0x36, ["AltLeft"] = 0x38,
            ["Space"] = 0x39, ["CapsLock"] = 0x3A, ["NumLock"] = 0x45, ["ScrollLock"] = 0x46, ["IntlBackslash"] = 0x56,
            ["F11"] = 0x57, ["F12"] = 0x58, ["IntlRo"] = 0x73, ["IntlYen"] = 0x7D,
            ["Numpad7"] = 0x47, ["Numpad8"] = 0x48, ["Numpad9"] = 0x49, ["NumpadSubtract"] = 0x4A,
            ["Numpad4"] = 0x4B, ["Numpad5"] = 0x4C, ["Numpad6"] = 0x4D, ["NumpadAdd"] = 0x4E,
            ["Numpad1"] = 0x4F, ["Numpad2"] = 0x50, ["Numpad3"] = 0x51, ["Numpad0"] = 0x52, ["NumpadDecimal"] = 0x53,
            ["NumpadMultiply"] = 0x37,
            ["NumpadEnter"] = 0xE01C, ["ControlRight"] = 0xE01D, ["NumpadDivide"] = 0xE035, ["PrintScreen"] = 0xE037,
            ["AltRight"] = 0xE038, ["Home"] = 0xE047, ["ArrowUp"] = 0xE048, ["PageUp"] = 0xE049, ["ArrowLeft"] = 0xE04B,
            ["ArrowRight"] = 0xE04D, ["End"] = 0xE04F, ["ArrowDown"] = 0xE050, ["PageDown"] = 0xE051,
            ["Insert"] = 0xE052, ["Delete"] = 0xE053, ["MetaLeft"] = 0xE05B, ["MetaRight"] = 0xE05C, ["ContextMenu"] = 0xE05D,
        };
        Letters(0x10, "QWERTYUIOP");
        Letters(0x1E, "ASDFGHJKL");
        Letters(0x2C, "ZXCVBNM");
        for (int i = 1; i <= 10; i++) map[$"Digit{i % 10}"] = (ushort)(0x01 + i);
        for (int i = 1; i <= 10; i++) map[$"F{i}"] = (ushort)(0x3A + i);
        return map;

        void Letters(int first, string row)
        {
            for (int i = 0; i < row.Length; i++) map[$"Key{row[i]}"] = (ushort)(first + i);
        }
    }
}
