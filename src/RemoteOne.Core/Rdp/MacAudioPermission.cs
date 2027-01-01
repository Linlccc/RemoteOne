using System.Runtime.InteropServices;

namespace RemoteOne.Core.Rdp;

/// <summary>
/// macOS 第一次打开声音组件时会问麦克风权限（只播放也会问），打开它的线程要一直等到用户答复。
/// IronRDP 在处理收到的数据时打开，画面也会跟着停，所以在连接之前先问。
/// </summary>
internal static partial class MacAudioPermission
{
    static readonly Lock s_gate = new();
    static Task? s_answered;

    /// <summary>开始问，用户答复后完成；已经答复过时马上完成，不会再问。</summary>
    public static Task AskAsync()
    {
        lock (s_gate) return s_answered ??= Task.Factory.StartNew(OpenOnce, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>在单独的线程上打开一次同样的组件，有了答复才会返回。</summary>
    static void OpenOnce()
    {
        var output = new ComponentDescription { Type = 0x61756F75 /* auou */, SubType = 0x6168616C /* ahal */, Manufacturer = 0x6170706C /* appl */ };
        nint component = AudioComponentFindNext(0, output);
        if (component != 0 && AudioComponentInstanceNew(component, out nint unit) == 0) AudioComponentInstanceDispose(unit);
    }

    const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

    [StructLayout(LayoutKind.Sequential)]
    struct ComponentDescription
    {
        public uint Type, SubType, Manufacturer, Flags, FlagsMask;
    }

    [LibraryImport(AudioToolbox)]
    private static partial nint AudioComponentFindNext(nint after, in ComponentDescription description);

    [LibraryImport(AudioToolbox)]
    private static partial int AudioComponentInstanceNew(nint component, out nint unit);

    [LibraryImport(AudioToolbox)]
    private static partial int AudioComponentInstanceDispose(nint unit);
}
