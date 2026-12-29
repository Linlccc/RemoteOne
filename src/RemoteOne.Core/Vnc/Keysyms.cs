using System.Text;

namespace RemoteOne.Core.Vnc;

internal static class Keysyms
{
    static readonly Dictionary<string, uint> Named = new()
    {
        ["Backspace"] = 0xff08, ["Tab"] = 0xff09, ["Enter"] = 0xff0d, ["Escape"] = 0xff1b, ["Delete"] = 0xffff,
        ["Pause"] = 0xff13, ["ScrollLock"] = 0xff14, ["PrintScreen"] = 0xff61, ["Insert"] = 0xff63, ["ContextMenu"] = 0xff67,
        ["Home"] = 0xff50, ["ArrowLeft"] = 0xff51, ["ArrowUp"] = 0xff52, ["ArrowRight"] = 0xff53, ["ArrowDown"] = 0xff54,
        ["PageUp"] = 0xff55, ["PageDown"] = 0xff56, ["End"] = 0xff57, ["NumLock"] = 0xff7f, ["CapsLock"] = 0xffe5,
    };

    // 修饰键按物理位置区分左右，逻辑键名分不出来
    static readonly Dictionary<string, uint> ByCode = new()
    {
        ["ShiftLeft"] = 0xffe1, ["ShiftRight"] = 0xffe2, ["ControlLeft"] = 0xffe3, ["ControlRight"] = 0xffe4,
        ["AltLeft"] = 0xffe9, ["AltRight"] = 0xffea, ["MetaLeft"] = 0xffeb, ["MetaRight"] = 0xffec, ["NumpadEnter"] = 0xff8d,
    };

    public static uint? Find(KeyInput input)
    {
        if (ByCode.TryGetValue(input.Code, out uint sym) || Named.TryGetValue(input.Key, out sym)) return sym;
        if (input.Key.Length is 2 or 3 && input.Key[0] == 'F' && int.TryParse(input.Key.AsSpan(1), out int f) && f is >= 1 and <= 24)
            return 0xffbe + (uint)(f - 1);
        if (Rune.DecodeFromUtf16(input.Key, out var rune, out int used) != System.Buffers.OperationStatus.Done
            || used != input.Key.Length || Rune.IsControl(rune)) return null;
        uint value = (uint)rune.Value;
        return value <= 0xff ? value : 0x01000000 | value;
    }
}
