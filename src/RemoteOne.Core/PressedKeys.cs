namespace RemoteOne.Core;

/// <summary>
/// 记录按下的键，保证每次按下都有对应的抬起，否则远端会出现“卡住”的键。
/// macOS 在按住 Command 时不上报其他键的抬起，所以 Command 抬起时要补发。
/// </summary>
public sealed class PressedKeys(Action<KeyInput> send)
{
    readonly Dictionary<string, string> _down = [];

    public void Handle(KeyInput input)
    {
        if (input.Down)
        {
            // 重复按下沿用第一次的逻辑键，抬起时才能对上
            _down.TryAdd(input.Code, input.Key);
            send(input with { Key = _down[input.Code] });
            return;
        }
        if (input.Code.StartsWith("Meta", StringComparison.Ordinal))
            foreach (string code in _down.Keys.Where(c => !IsModifier(c)).ToArray())
                Release(code);
        Release(input.Code);
    }

    /// <summary>失去焦点时调用。</summary>
    public void ReleaseAll()
    {
        foreach (string code in _down.Keys.ToArray()) Release(code);
    }

    void Release(string code)
    {
        if (_down.Remove(code, out string? key)) send(new(code, key, false));
    }

    static bool IsModifier(string code) =>
        code is "ShiftLeft" or "ShiftRight" or "ControlLeft" or "ControlRight" or "AltLeft" or "AltRight" or "MetaLeft" or "MetaRight";
}
