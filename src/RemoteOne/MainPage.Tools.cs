using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>工具栏“更多”里的功能：截图、再开一个、连接信息等。</summary>
public sealed partial class MainPage
{
    internal enum Tool { None, Snippets, Look }

    readonly State<Tool> _tool = new(Tool.None);

    /// <summary>命令行右上角打开着的小面板。</summary>
    internal Tool OpenTool => _tool.Value;

    internal void ShowTool(Tool tool)
    {
        _tool.Value = _tool.Value == tool ? Tool.None : tool;
        _showKeys.Value = false;
        if (_tool.Value == Tool.None) _active.Value?.FocusRemote();
    }

    void ToggleMore()
    {
        _showKeys.Value = !_showKeys.Value;
        _tool.Value = Tool.None;
    }

    /// <summary>做完就收起菜单，把焦点还给远端。</summary>
    internal void FromMenu(SessionTab tab, Action action)
    {
        _showKeys.Value = false;
        action();
        if (_active.Value == tab) tab.FocusRemote();
    }

    /// <summary>用同样的登录方式再连一个，显示在新标签里。</summary>
    internal void Duplicate(SessionTab tab)
    {
        var copy = tab.Duplicate();
        Own(copy);
        _tabs.Value = [.. _tabs.Value, copy];
        Activate(copy);
        Reconnect(copy);
    }

    internal async void SaveScreenshot(SessionTab tab)
    {
        try
        {
            if (tab.Screen is not { } screen || await screen.CaptureAsync() is not { } png) return;
            string name = FileName($"{tab.Profile.DisplayName} {DateTime.Now:yyyy-MM-dd HH.mm.ss}");
            string message = _message.Value;
            bool saved = await SaveFileAsync(name + ".png", "png", () => png, "");
            if (saved) tab.Notify("截图已经保存");
            _message.Value = message; // 那是主页上的提示
        }
        catch (Exception e) { tab.Notify("截图没有保存：" + e.Message); } // async void：不能让程序退出
    }

    static string FileName(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or ':' ? '_' : c));
}
