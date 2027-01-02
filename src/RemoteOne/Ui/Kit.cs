using AwA.Arc;
using AwAUI.Controls.Primitives;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Button = AwAUI.UI.Button;

namespace RemoteOne.Ui;

/// <summary>只有图标的按钮，鼠标停一下显示说明。</summary>
public sealed partial class IconButton : Component
{
    public string? Id { get; set; }
    public SvgDocument Icon { get; set; } = null!;
    public string Size { get; set; } = "18px";

    /// <summary>说明，也是读屏软件念的名称。</summary>
    public string Tip { get; set; } = "";
    public Side Side { get; set; } = Side.Bottom;
    public bool IsOn { get; set; }
    public bool Disabled { get; set; }

    /// <summary>附加的样式：small、danger、on-art。</summary>
    public string Kind { get; set; } = "";
    public Action? Run { get; set; }

    protected override Node Build()
    {
        var button = new Button
        {
            Id = Id, AriaLabel = Tip, Disabled = Disabled, Class = $"icon-button {Kind}{(IsOn ? " on" : "")}",
            OnClick = e => { e.StopPropagation(); Run?.Invoke(); },
            Children = [new Icon { Document = Icon, Size = Size }],
        };
        return new Tooltip { Content = Tip, Side = Side, DelayMs = 450, Children = [button] };
    }
}

/// <summary>一个输入框。正在输入的内容先留在这里，离开、按回车或界面关掉时才提交；不合适的内容退回原样。</summary>
public sealed partial class Entry : Component
{
    readonly State<string?> _draft = new(null);

    public string? Id { get; set; }
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
    public string Placeholder { get; set; } = "";
    public string Class { get; set; } = "";
    public bool IsSecret { get; set; }

    /// <summary>名称写在上面；false 时只念给读屏软件。</summary>
    public bool ShowsLabel { get; set; } = true;

    /// <summary>每输入一个字就告诉外面，不等离开；用在马上要按按钮提交的地方。</summary>
    public Action<string>? Typed { get; set; }

    /// <summary>返回 false 表示不接受。</summary>
    public Func<string, bool>? Commit { get; set; }
    public Action? Submit { get; set; }

    protected override Node Build()
    {
        var input = new AwAUI.UI.Input
        {
            Id = Id, AriaLabel = Label, Placeholder = Placeholder, Class = "field-input " + Class, Value = _draft.Value ?? Value,
            OnInput = e => { if (Typed is null) _draft.Value = e.Value; else Typed(e.Value); },
            OnBlur = _ => Finish(),
            OnSubmit = _ => { Finish(); Submit?.Invoke(); },
        };
        if (IsSecret) input.InputType = "password";
        return ShowsLabel ? new Div { Class = "field", Children = [new Text(Label) { Class = "field-label" }, input] } : input;
    }

    protected override void OnUnmount() => Finish();

    void Finish()
    {
        if (_draft.Peek() is not { } text) return;
        if (IsMounted) _draft.Value = null;
        if (text != Value) Commit?.Invoke(text);
    }
}

/// <summary>设置里的一行：左边是名称和说明，右边是控件。</summary>
public sealed partial class Row : Component
{
    public string Label { get; set; } = "";
    public string Hint { get; set; } = "";
    public NodeList Children { get; set; } = [];

    protected override Node Build()
    {
        var text = new Div { Class = "row-text", Children = [new Text(Label) { Class = "row-label" }] };
        if (Hint.Length > 0) text.Children.Add(new Text(Hint) { Class = "hint" });
        return new Div { Class = "row", Children = [text, new Div { Class = "row-control", Children = Children }] };
    }
}

/// <summary>开关，点名称也能切换。</summary>
public sealed partial class Toggle : Component
{
    public string? Id { get; set; }
    public string Label { get; set; } = "";
    public string Hint { get; set; } = "";
    public bool On { get; set; }
    public Action<bool>? Changed { get; set; }

    protected override Node Build()
    {
        var text = new Div { Class = "row-text", OnClick = _ => Changed?.Invoke(!On), Children = [new Text(Label) { Class = "row-label" }] };
        if (Hint.Length > 0) text.Children.Add(new Text(Hint) { Class = "hint" });
        return new Div { Class = "row toggle", Children = [text, new Switch { Id = Id, Checked = On, CheckedChanged = Changed, Rest = new() { ["aria-label"] = Label } }] };
    }
}

/// <summary>按序号选择：三个以内平铺，再多就用下拉框。</summary>
public sealed partial class Pick : Component
{
    const int MaxFlat = 3;

    public string? Id { get; set; }
    public string Label { get; set; } = "";
    public IReadOnlyList<string> Items { get; set; } = [];
    public int Index { get; set; }
    public Action<int>? Changed { get; set; }

    protected override Node Build()
    {
        AttributeDictionary rest = new() { ["id"] = Id, ["aria-label"] = Label };
        void Choose(string value) => Changed?.Invoke(int.Parse(value));
        return Items.Count <= MaxFlat
            ? new SegmentedControl { Options = [.. Items.Select((text, i) => new SegmentedOption(i.ToString(), text))], Value = Index.ToString(), ValueChanged = Choose, Size = ControlSize.Small, Rest = rest }
            : new Select { Options = [.. Items.Select((text, i) => new SelectOption(i.ToString(), text))], Value = Index.ToString(), ValueChanged = Choose, Placeholder = "", Size = ControlSize.Small, Class = "pick", Rest = rest };
    }
}

/// <summary>要用户做决定的卡片，盖在整个窗口上，Esc 关闭。</summary>
public sealed partial class AskCard : Component
{
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public SvgDocument? Icon { get; set; }

    /// <summary>打开后把焦点放在这个元素上。</summary>
    public string Focus { get; set; } = "";
    public string Class { get; set; } = "";
    public Action? OnClose { get; set; }
    public NodeList Children { get; set; } = [];
    public NodeList Footer { get; set; } = [];

    protected override Node Build()
    {
        NodeList titles = [new Text(Title) { Class = "card-title" }];
        if (Detail.Length > 0) titles.Add(new Text(Detail) { Class = "hint" });
        NodeList content = [new Div { Class = "card-head", Children = Icon is null ? [new Div { Class = "row-text", Children = titles }] : [new Icon { Document = Icon, Size = "20px" }, new Div { Class = "row-text", Children = titles }] }];
        if (Children.Count > 0) content.Add(new Div { Class = "card-body", Children = Children });
        if (Footer.Count > 0) content.Add(new Div { Class = "card-foot", Children = Footer });
        return new FocusScope
        {
            Trapped = true, Loop = true, OnMountAutoFocus = e => FocusOn(e, Focus),
            Children =
            [
                new Div
                {
                    Class = "scrim",
                    OnKeyDown = e => { if (e.Key != "Escape") return; e.StopPropagation(); OnClose?.Invoke(); },
                    Children = [new Div { Class = "card-sheet " + Class, Role = Role.Dialog, AriaLabel = Title, Children = content }],
                },
            ],
        };
    }

    internal static void FocusOn(FocusScopeAutoFocusEvent e, string id)
    {
        if (id.Length == 0 || Find(e.Container, id) is not { } field) return;
        e.PreventDefault();
        field.Focus();
    }

    internal static Element? Find(Element parent, string id)
    {
        if (parent.Id == id) return parent;
        foreach (var child in parent.Children)
            if (Find(child, id) is { } found) return found;
        return null;
    }
}
