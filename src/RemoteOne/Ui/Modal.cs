using AwA.Arc;
using AwAUI.Controls.Primitives;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Dialog = AwA.Arc.Dialog;

namespace RemoteOne.Ui;

/// <summary>对话框。点外面不会关闭，免得丢掉填到一半的内容；按 Esc 关闭。</summary>
public sealed partial class Modal : Component
{
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public SvgDocument? Icon { get; set; }

    /// <summary>图标用提醒的颜色。</summary>
    public bool Warns { get; set; }

    /// <summary>宽度：默认较窄，wide 是列表，form 是带分类的表单。</summary>
    public string Size { get; set; } = "";

    /// <summary>只盖住所在的那块画面，不挡住其他标签。</summary>
    public bool InPane { get; set; }

    /// <summary>打开后把焦点放在这个元素上。</summary>
    public string Focus { get; set; } = "";

    /// <summary>为 null 时只能用下面的按钮关闭。</summary>
    public Action? OnClose { get; set; }
    public NodeList Children { get; set; } = [];
    public NodeList Footer { get; set; } = [];

    protected override Node Build()
    {
        NodeList content = [];
        if (Title.Length > 0)
        {
            var head = new Div { Class = "modal-head" };
            if (Icon is not null) head.Children.Add(new Div { Class = Warns ? "modal-icon warn" : "modal-icon", Children = [new Icon { Document = Icon, Size = "18px" }] });
            var text = new Div { Class = "modal-titles", Children = [new Text(Title) { Class = "modal-title" }] };
            if (Detail.Length > 0) text.Children.Add(new Text(Detail) { Class = "hint cut" });
            head.Children.Add(text);
            content.Add(head);
        }
        content.Add(new Div { Class = "modal-body", Children = Children });
        if (Footer.Count > 0) content.Add(new Div { Class = "modal-foot", Children = Footer });

        if (InPane)
            return new FocusScope
            {
                Trapped = true,
                Loop = true,
                OnMountAutoFocus = e => FocusOn(e, Focus),
                Children =
                [
                    new Div
                    {
                        Class = "pane-scrim",
                        OnKeyDown = e => { if (e.Key == "Escape") OnClose?.Invoke(); },
                        Children = [new Div { Class = $"modal in-pane {Size}", Role = Role.Dialog, AriaLabel = Title, Children = content }],
                    },
                ],
            };
        return new Dialog
        {
            Open = true,
            OpenChanged = open => { if (!open) OnClose?.Invoke(); },
            Children =
            [
                new DialogContent
                {
                    Class = "modal " + Size,
                    ShowCloseButton = false,
                    OnPointerDownOutside = e => e.PreventDefault(),
                    OnInteractOutside = e => e.PreventDefault(),
                    OnOpenAutoFocus = e => FocusOn(e, Focus),
                    Rest = new() { ["aria-label"] = Title },
                    Children = content,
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
