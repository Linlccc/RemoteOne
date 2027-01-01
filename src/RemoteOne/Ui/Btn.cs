using AwA.Arc;
using AwAUI.Controls.Primitives;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;

namespace RemoteOne.Ui;

/// <summary>程序里统一的按钮：文字按钮、图标按钮，或两者都有。</summary>
public sealed partial class Btn : Component
{
    public string? Id { get; set; }

    /// <summary>primary、danger、ghost 或 icon；不写是普通按钮。</summary>
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    public SvgDocument? Icon { get; set; }
    public string IconSize { get; set; } = "16px";

    /// <summary>悬停时的说明；没有文字的按钮必须有，读屏软件也念它。</summary>
    public string? Tip { get; set; }
    public Side Side { get; set; } = Side.Bottom;

    /// <summary>读屏软件念的内容，和 <see cref="Tip"/> 不同时才写。</summary>
    public string? Label { get; set; }

    /// <summary>它控制的东西正开着。</summary>
    public bool On { get; set; }
    public bool Disabled { get; set; }
    public string? Class { get; set; }
    public Action? OnClick { get; set; }

    protected override Node Build()
    {
        var button = Create(Id, Kind, Text, Icon, IconSize, Label ?? Tip, On, Class);
        button.Disabled = Disabled;
        button.OnClick = _ => OnClick?.Invoke();
        return Tip is null ? button : new Tooltip { Content = Tip, Side = Side, DelayMs = 450, Children = [button] };
    }

    internal static Button Create(string? id, string kind, string text, SvgDocument? icon, string iconSize, string? label, bool on, string? extra)
    {
        var button = new Button { Id = id, Class = $"btn {kind}{(on ? " on" : "")} {extra}".Trim() };
        button.Attributes["type"] = "button"; // 不写的话，在输入框里按回车也会点到它
        if (text.Length == 0 && label is not null) button.Attributes["aria-label"] = label;
        if (icon is not null) button.Children.Add(new Icon { Document = icon, Size = iconSize });
        if (text.Length > 0) button.Children.Add(new Text(text) { Class = "btn-text" });
        return button;
    }
}

/// <summary>点开是一个菜单的按钮。</summary>
public sealed partial class MenuBtn : Component
{
    readonly State<bool> _open = new(false);
    IReadOnlyList<ArcMenuItem> _items = [];
    long _closed;

    public string? Id { get; set; }
    public string Kind { get; set; } = "icon";
    public string Text { get; set; } = "";
    public SvgDocument? Icon { get; set; }
    public string IconSize { get; set; } = "16px";
    public string? Tip { get; set; }
    public PopperAlign Align { get; set; } = PopperAlign.End;
    public string? Class { get; set; }

    /// <summary>打开时才调用。</summary>
    public Func<IReadOnlyList<ArcMenuItem>> Items { get; set; } = () => [];

    public Action<bool>? OpenChanged { get; set; }

    protected override Node Build()
    {
        if (_open.Value) _items = Items(); // 关闭的动画里还要显示原来的内容
        var button = Btn.Create(Id, Kind, Text, Icon, IconSize, Tip, _open.Value, Class);
        button.OnFocus = GiveBack;
        return new DropdownMenu
        {
            Trigger = button,
            Items = _items,
            Align = Align,
            Open = _open.Value,
            OpenChanged = open =>
            {
                _open.Value = open;
                _closed = open ? 0 : Environment.TickCount64;
                OpenChanged?.Invoke(open);
            },
        };
    }

    /// <summary>菜单收起后框架总把焦点放回按钮上。选中的那一项已经把焦点给了别处（远程画面、对话框）时，再还给它。</summary>
    void GiveBack(FocusEvent e)
    {
        if (Environment.TickCount64 - _closed > 1000 || e.RelatedTarget is not Element target) return;
        for (var element = target; element is not null; element = element.Parent)
            if (element.Attributes.Any(a => a.Key == "data-slot" && a.Value == "arc-menu-content")) return;
        _closed = 0;
        Root?.Host?.Dispatcher?.Post(() => { if (target.Root is not null) target.Focus(); });
    }
}
