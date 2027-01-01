using AwA.Arc;
using AwAUI.UI;

namespace RemoteOne.Ui;

/// <summary>按序号选择的下拉框。</summary>
public sealed partial class Pick : Component
{
    public string? Id { get; set; }

    /// <summary>读屏软件念的名称。</summary>
    public string Label { get; set; } = "";
    public IReadOnlyList<string> Items { get; set; } = [];
    public int Index { get; set; }
    public Action<int>? IndexChanged { get; set; }

    protected override Node Build() => new Select
    {
        Options = [.. Items.Select((text, i) => new SelectOption(i.ToString(), text))],
        Value = Index >= 0 && Index < Items.Count ? Index.ToString() : null,
        ValueChanged = value => IndexChanged?.Invoke(int.Parse(value)),
        Placeholder = "",
        Rest = new() { ["id"] = Id, ["aria-label"] = Label },
    };
}

/// <summary>设置里的一行：左边是名称和说明，右边是控件。</summary>
public sealed partial class Option : Component
{
    public string Label { get; set; } = "";
    public string Hint { get; set; } = "";

    /// <summary>控件比较宽，放在名称下面。</summary>
    public bool Wide { get; set; }
    public NodeList Children { get; set; } = [];

    protected override Node Build()
    {
        var text = new Div { Class = "option-text", Children = [new Text(Label) { Class = "option-label" }] };
        if (Hint.Length > 0) text.Children.Add(new Text(Hint) { Class = "hint" });
        return new Div { Class = Wide ? "option wide" : "option", Children = [text, new Div { Class = "option-control", Children = Children }] };
    }
}

/// <summary>设置里的开关。点名称也能切换。</summary>
public sealed partial class Toggle : Component
{
    public string? Id { get; set; }
    public string Label { get; set; } = "";
    public string Hint { get; set; } = "";
    public bool On { get; set; }
    public Action<bool>? Changed { get; set; }

    protected override Node Build()
    {
        var text = new Div { Class = "option-text", Children = [new Text(Label) { Class = "option-label" }], OnClick = _ => Changed?.Invoke(!On) };
        if (Hint.Length > 0) text.Children.Add(new Text(Hint) { Class = "hint" });
        return new Div
        {
            Class = "option toggle",
            Children = [text, new Switch { Id = Id, Checked = On, CheckedChanged = Changed, Rest = new() { ["aria-label"] = Label } }],
        };
    }
}
