using AwAUI.UI;

namespace RemoteOne.Ui;

/// <summary>带名称的输入框。</summary>
public sealed partial class TextField : Component
{
    public string? Id { get; set; }
    public string Label { get; set; } = "";
    public string Hint { get; set; } = "";
    public string Placeholder { get; set; } = "";
    public string Value { get; set; } = "";
    public Action<string>? Changed { get; set; }

    /// <summary>按回车。</summary>
    public Action? Submit { get; set; }
    public bool IsPassword { get; set; }

    /// <summary>不显示名称，只念给读屏软件。</summary>
    public bool Bare { get; set; }

    /// <summary>附加的类，例如宽度。</summary>
    public string? Class { get; set; }

    /// <summary>跟在输入框右边的按钮。</summary>
    public NodeList Children { get; set; } = [];

    protected override Node Build()
    {
        var input = new Input { Id = Id, Class = Bare ? $"input {Class}" : "input", InputType = IsPassword ? "password" : "text", Placeholder = Placeholder, Value = Value, AriaLabel = Label };
        input.OnInput = e => Changed?.Invoke(e.Value);
        input.OnSubmit = _ => Submit?.Invoke();
        if (Bare) return input;
        var field = new Div { Class = $"field {Class}".Trim(), Children = [new Text(Label) { Class = "label" }] };
        field.Children.Add(Children.Count == 0 ? input : new Div { Class = "field-row", Children = [input, .. Children] });
        if (Hint.Length > 0) field.Children.Add(new Text(Hint) { Class = "hint" });
        return field;
    }
}
