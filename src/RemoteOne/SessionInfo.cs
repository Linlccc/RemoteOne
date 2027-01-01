using System.Globalization;
using AwAUI.UI;
using RemoteOne.Core;

namespace RemoteOne;

/// <summary>画面角上的运行情况：帧率、流量、延迟、尺寸和编码，每秒更新。</summary>
internal sealed partial class SessionInfo(DesktopSession session) : Component
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    readonly State<string> _text = new("正在统计…");
    CancellationTokenSource? _stop;

    protected override Node Build() => new Div
    {
        Id = "session-info",
        Style = "position:absolute;left:12px;top:12px;padding:6px 10px;border-radius:6px;background-color:rgba(0,0,0,0.85);color:#ffffff;font-size:12px;pointer-events:none",
        Children = [new TextNode(_text.Value)],
    };

    protected override void OnMount() => Watch((_stop = new()).Token);

    protected override void OnUnmount() => _stop?.Cancel();

    async void Watch(CancellationToken ct)
    {
        var metrics = session.Metrics;
        long frames = metrics.Frames, bytes = metrics.BytesReceived, at = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            await Task.Delay(Interval, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (ct.IsCancellationRequested) return;
            double seconds = System.Diagnostics.Stopwatch.GetElapsedTime(at).TotalSeconds;
            _text.Value = Describe(metrics, (metrics.Frames - frames) / seconds, (metrics.BytesReceived - bytes) * 8 / seconds, session.Framebuffer.Width, session.Framebuffer.Height);
            (frames, bytes, at) = (metrics.Frames, metrics.BytesReceived, System.Diagnostics.Stopwatch.GetTimestamp());
        }
    }

    internal static string Describe(SessionMetrics metrics, double frames, double bits, int width, int height)
    {
        List<string> parts =
        [
            string.Create(CultureInfo.InvariantCulture, $"{frames:0} 帧/秒"),
            bits >= 1e6 ? string.Create(CultureInfo.InvariantCulture, $"{bits / 1e6:0.0} Mbps") : string.Create(CultureInfo.InvariantCulture, $"{bits / 1e3:0} Kbps"),
        ];
        if (metrics.Latency is { } latency) parts.Add(latency.TotalMilliseconds < 1 ? "延迟不到 1 毫秒" : $"延迟 {latency.TotalMilliseconds:0} 毫秒");
        parts.Add($"{width} × {height}");
        if (metrics.Encoding.Length > 0) parts.Add(metrics.Encoding);
        return string.Join(" · ", parts);
    }
}
