using AwAUI.UI;

namespace RemoteOne.Ui;

/// <summary>和对话框一起出现；等对话框真正从界面上消失、不再占着焦点时执行 <see cref="Run"/>。</summary>
public sealed partial class WhenGone : Component
{
    public Action? Run { get; set; }

    protected override Node Build() => new Div { Style = "display: none" };

    protected override void OnUnmount() => Run?.Invoke();
}
