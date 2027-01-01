using AwAUI.UI;

namespace RemoteOne.Ui;

/// <summary>窗口底部的提示，过几秒自己消失；鼠标停在上面时不消失。</summary>
internal sealed partial class NoticeBar(Workspace workspace, Notice notice) : Component
{
    static readonly TimeSpan Time = TimeSpan.FromSeconds(6), ErrorTime = TimeSpan.FromSeconds(12);

    Timer? _timer;

    protected override Node Build()
    {
        var bar = new Div
        {
            Class = notice.IsError ? "notice-bar error" : "notice-bar",
            Role = notice.IsError ? Role.Alert : Role.Status,
            OnPointerEnter = _ => _timer?.Change(Timeout.Infinite, Timeout.Infinite),
            OnPointerLeave = _ => Start(),
            Children = [new Text(notice.Text) { Id = "message", Class = "notice-text" }],
        };
        if (notice.Run is { } run)
            bar.Children.Add(new Btn { Id = "message-action", Kind = "inverse", Text = notice.Action, OnClick = () => { workspace.DismissNotice(notice); run(); } });
        bar.Children.Add(new Btn { Id = "message-close", Kind = "inverse icon", Icon = Icons.Close, IconSize = "14px", Label = "关闭提示", OnClick = () => workspace.DismissNotice(notice) });
        return new Div { Class = "notice-place", Children = [bar] };
    }

    protected override void OnMount()
    {
        if (Root?.Host?.Dispatcher is not { } dispatcher) return;
        _timer = new(_ => dispatcher.Post(() => workspace.DismissNotice(notice)), null, Timeout.Infinite, Timeout.Infinite);
        Start();
    }

    protected override void OnUnmount() => _timer?.Dispose();

    void Start() => _timer?.Change(notice.IsError ? ErrorTime : Time, Timeout.InfiniteTimeSpan);
}
